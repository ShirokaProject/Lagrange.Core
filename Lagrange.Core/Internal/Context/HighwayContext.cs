using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Context;

internal sealed class HighwayContext : IDisposable
{
    private const string Tag = nameof(HighwayContext);
    private const int Attempts = 3;
    private const int FrameOverhead = 10;
    private static readonly TimeSpan FastFailoverTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);
    private static readonly long EndpointCooldownTicks = 60 * Stopwatch.Frequency;
    private readonly HttpClient _client = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = RequestTimeout,
        MaxResponseContentBufferSize = 1024 * 1024
    };

    private readonly BotContext _context;
    private readonly int _chunkSize;
    private readonly SemaphoreSlim _uploads;
    internal SemaphoreSlim ForwardImageSlots { get; }
    private readonly SemaphoreSlim _sessionLock = new(1);
    private int _sequence;
    private readonly UploadLifetime _lifetime = new();
    private UploadSession? _session;

    private sealed class UploadSession(byte[] ticket, string[] urls, DateTimeOffset expires)
    {
        private readonly object _routingLock = new();
        private readonly long[] _retryAfter = new long[urls.Length];
        private int _preferredEndpoint;

        internal byte[] Ticket { get; } = ticket;
        internal string[] Urls { get; } = urls;
        internal DateTimeOffset Expires { get; } = expires;

        internal (int Endpoint, bool HasAlternative, long RetryAfter) SelectEndpoint(int start = -1)
        {
            lock (_routingLock)
            {
                if (start < 0) start = _preferredEndpoint;
                var now = Stopwatch.GetTimestamp();
                var ready = -1;
                var earliest = start;
                for (var offset = 0; offset < _retryAfter.Length; offset++)
                {
                    var endpoint = (start + offset) % _retryAfter.Length;
                    if (_retryAfter[endpoint] <= now)
                    {
                        if (ready >= 0) return (ready, true, _retryAfter[ready]);
                        ready = endpoint;
                    }
                    if (_retryAfter[endpoint] < _retryAfter[earliest]) earliest = endpoint;
                }

                // If every endpoint is cooling down, try the one closest to recovery.
                var chosen = ready >= 0 ? ready : earliest;
                return (chosen, false, _retryAfter[chosen]);
            }
        }

        internal void CoolDown(int endpoint)
        {
            lock (_routingLock)
                _retryAfter[endpoint] = Stopwatch.GetTimestamp() + EndpointCooldownTicks;
        }

        internal void Acknowledge(int endpoint, long priorRetryAfter)
        {
            lock (_routingLock)
            {
                // A concurrent failure may have put this endpoint back into cooldown.
                if (_retryAfter[endpoint] != priorRetryAfter) return;
                _retryAfter[endpoint] = 0;
                _preferredEndpoint = endpoint;
            }
        }
    }

    public HighwayContext(BotContext context)
    {
        _context = context;
        _chunkSize = checked((int)context.Config.HighwayChunkSize);
        var concurrent = checked((int)context.Config.HighwayConcurrent);
        _uploads = new SemaphoreSlim(concurrent, concurrent);
        ForwardImageSlots = new SemaphoreSlim(Math.Max(1, concurrent - 1), Math.Max(1, concurrent - 1));
    }

    public async Task UploadRequiredAsync(Stream stream, int commandId, ReadOnlyMemory<byte> extendInfo)
    {
        if (!await UploadFile(stream, commandId, extendInfo).ConfigureAwait(false))
            throw new OperationException(-1, $"Highway upload failed (command {commandId})");
    }

    public Task<bool> UploadFile(Stream stream, int commandId, ReadOnlyMemory<byte> extendInfo) =>
        _lifetime.RunAsync(token => UploadFileAsync(stream, commandId, extendInfo, token), _context.MessageOperationCancellation);

    private async Task<bool> UploadFileAsync(Stream stream, int commandId, ReadOnlyMemory<byte> extendInfo, CancellationToken token)
    {
        // Keep offsets ordered within each file and bound concurrent files per bot.
        var started = Stopwatch.GetTimestamp();
        var trace = Activity.Current?.TraceId.ToString() ?? "-";
        await _uploads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var session = await GetSessionAsync(token).ConfigureAwait(false);
            var endpoint = session.SelectEndpoint().Endpoint;
            var fileSize = stream.Length;
            var authority = new Uri($"http://{session.Urls[endpoint]}").Authority;
            _context.LogDebug(Tag, "trace={0} upload start command={1} bytes={2} endpoint={3} setup_ms={4:F0}",
                trace, commandId, fileSize, authority, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            stream.Position = 0;
            var fileMd5 = await MD5.HashDataAsync(stream, token).ConfigureAwait(false);
            stream.Position = 0;

            var payload = ArrayPool<byte>.Shared.Rent(_chunkSize);
            try
            {
                for (long offset = 0; offset < fileSize;)
                {
                    var length = (int)Math.Min(_chunkSize, fileSize - offset);
                    var block = payload.AsMemory(0, length);
                    await stream.ReadExactlyAsync(block, token).ConfigureAwait(false);
                    endpoint = await SendBlockAsync(session, endpoint, trace, commandId, extendInfo,
                        fileMd5, fileSize, offset, block, token).ConfigureAwait(false);
                    if (endpoint < 0)
                        return false;
                    offset += length;
                }
                _context.LogDebug(Tag, "trace={0} upload complete command={1} bytes={2} elapsed_ms={3:F0}",
                    trace, commandId, fileSize, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(payload);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _context.LogDebug(Tag, "trace={0} upload cancelled command={1} elapsed_ms={2:F0}",
                trace, commandId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        finally
        {
            _uploads.Release();
        }
    }

    private async Task<UploadSession> GetSessionAsync(CancellationToken token)
    {
        await _sessionLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_session is { } session && session.Expires > DateTimeOffset.UtcNow)
                return session;

            var response = await _context.EventContext.SendEvent<HighwaySessionEventResp>(new HighwaySessionEventReq())
                .AsTask().WaitAsync(token).ConfigureAwait(false);
            if (!response.HighwayUrls.TryGetValue(1, out var urls) || urls.Count == 0)
                throw new OperationException(-1, "Highway session returned no upload endpoint");

            session = new UploadSession(response.SigSession, urls.Distinct(StringComparer.Ordinal).ToArray(),
                DateTimeOffset.UtcNow.AddHours(12));
            _session = session;
            return session;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task<int> SendBlockAsync(UploadSession session, int endpoint, string trace, int commandId, ReadOnlyMemory<byte> extendInfo,
        byte[] fileMd5, long fileSize, long offset, ReadOnlyMemory<byte> block, CancellationToken token)
    {
        var appId = (uint)_context.AppInfo.AppId;
        var header = ProtoHelper.Serialize(new ReqDataHighwayHead
        {
            MsgBaseHead = new DataHighwayHead
            {
                Version = 1,
                Uin = _context.Keystore.Uin.ToString(),
                Command = "PicUp.DataUp",
                Seq = (uint)(Interlocked.Increment(ref _sequence) - 1) % 100000 + 1,
                AppId = appId,
                DataFlag = 16,
                CommandId = (uint)commandId
            },
            MsgSegHead = new SegHead
            {
                Filesize = (ulong)fileSize,
                DataOffset = (ulong)offset,
                DataLength = (uint)block.Length,
                ServiceTicket = session.Ticket,
                Md5 = MD5.HashData(block.Span),
                FileMd5 = fileMd5
            },
            BytesReqExtendInfo = extendInfo,
            MsgLoginSigHead = new LoginSigHead
            {
                Uint32LoginSigType = 8,
                BytesLoginSig = _context.Keystore.WLoginSigs.A2,
                AppId = appId
            }
        });
        var prefix = new byte[9 + header.Length];
        prefix[0] = 0x28;
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(1), (uint)header.Length);
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(5), (uint)block.Length);
        header.Span.CopyTo(prefix.AsSpan(9));

        var route = session.SelectEndpoint(endpoint);
        for (var attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var target = new Uri($"http://{session.Urls[route.Endpoint]}");
            var fastFailover = commandId is 1003 or 1004 && route.HasAlternative && attempt < Attempts;
            using var deadline = fastFailover ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            deadline?.CancelAfter(FastFailoverTimeout);
            var attemptToken = deadline?.Token ?? token;
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, target)
                {
                    Content = new BlockContent(prefix, block)
                };
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; MSIE 10.0; Windows NT 6.2)");
                request.Headers.ConnectionClose = attempt > 1 || offset + block.Length == fileSize;
                using var response = await _client.SendAsync(request, attemptToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(attemptToken).ConfigureAwait(false);
                var result = ParseResponse(bytes);
                var segmentCode = result.MsgSegHead?.RetCode ?? 0;
                if (result.ErrorCode == 0 && segmentCode == 0)
                {
                    session.Acknowledge(route.Endpoint, route.RetryAfter);
                    return route.Endpoint;
                }

                _context.LogWarning(Tag, "trace={0} Highway rejected command {1} at offset {2}: {3}/{4} endpoint={5}",
                    null, trace, commandId, offset, result.ErrorCode, segmentCode, target.Authority);
                return -1;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (ex is HttpRequestException or IOException or OperationCanceledException))
            {
                var transient = ex is OperationCanceledException or HttpIOException ||
                    ex is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout
                        or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
                        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout };
                if (transient) session.CoolDown(route.Endpoint);
                if (!transient || attempt == Attempts)
                {
                    _context.LogError(Tag,
                        "trace={0} Highway request failed command={1} offset={2} attempt={3} endpoint={4} elapsed_ms={5:F0} error={6}",
                        null, trace, commandId, offset, attempt, target.Authority,
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.GetType().Name);
                    return -1;
                }
                var nextRoute = session.SelectEndpoint((route.Endpoint + 1) % session.Urls.Length);
                _context.LogWarning(Tag,
                    "trace={0} Highway retry command={1} offset={2} attempt={3} endpoint={4} next={5} elapsed_ms={6:F0} timeout_ms={7:F0} error={8}",
                    null, trace, commandId, offset, attempt, target.Authority,
                    new Uri($"http://{session.Urls[nextRoute.Endpoint]}").Authority,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    (fastFailover ? FastFailoverTimeout : RequestTimeout).TotalMilliseconds, ex.GetType().Name);
                route = nextRoute;
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), token).ConfigureAwait(false);
            }
        }
    }

    private sealed class BlockContent(byte[] prefix, ReadOnlyMemory<byte> block) : HttpContent
    {
        private static readonly byte[] Suffix = [0x29];

        protected override bool TryComputeLength(out long length)
        {
            length = (long)prefix.Length + block.Length + Suffix.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            await stream.WriteAsync(prefix, cancellationToken);
            await stream.WriteAsync(block, cancellationToken);
            await stream.WriteAsync(Suffix, cancellationToken);
        }
    }

    public Task StopAsync() => _lifetime.StopAsync(_client.Dispose);

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    private static RespDataHighwayHead ParseResponse(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < FrameOverhead || frame[0] != 0x28 || frame[^1] != 0x29)
            throw new InvalidDataException("Invalid Highway response frame");

        var headerSize = BinaryPrimitives.ReadUInt32BigEndian(frame[1..]);
        var bodySize = BinaryPrimitives.ReadUInt32BigEndian(frame[5..]);
        if (headerSize == 0 || (ulong)headerSize + bodySize != (ulong)(frame.Length - FrameOverhead))
            throw new InvalidDataException("Invalid Highway response length");

        return ProtoHelper.Deserialize<RespDataHighwayHead>(frame.Slice(9, (int)headerSize));
    }
}
