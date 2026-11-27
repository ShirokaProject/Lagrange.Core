using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Cryptography;
using Lagrange.Proto.Serialization;

namespace Lagrange.Core.Internal.Context;

public sealed class FlashTransferContext : IDisposable
{
    private const string Tag = nameof(FlashTransferContext);
    private const int ChunkSize = 1024 * 1024;
    private const int Attempts = 3;
    private readonly BotContext _context;
    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly SemaphoreSlim _uploads;
    private readonly UploadLifetime _lifetime = new();

    internal FlashTransferContext(BotContext context)
        : this(context, new Uri("https://multimedia.qfile.qq.com/sliceupload")) { }

    internal FlashTransferContext(BotContext context, Uri endpoint)
    {
        _context = context;
        _endpoint = endpoint;
        _client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip,
            Expect100ContinueTimeout = TimeSpan.FromMilliseconds(200)
        })
        {
            Timeout = TimeSpan.FromSeconds(45),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        var concurrent = checked((int)context.Config.HighwayConcurrent);
        _uploads = new SemaphoreSlim(concurrent, concurrent);
    }

    internal const uint GeneralFileAppId = 14901;

    public Task<bool> UploadFile(string uKey, uint appId, Stream bodyStream, Func<long, Task>? onProgress = null) =>
        _lifetime.RunAsync(token => UploadFileAsync(uKey, appId, bodyStream, onProgress, token), _context.MessageOperationCancellation);

    private async Task<bool> UploadFileAsync(string uKey, uint appId, Stream bodyStream, Func<long, Task>? onProgress, CancellationToken stopping)
    {
        var fileSize = bodyStream.Length;
        if (fileSize == 0) return true;
        if (fileSize > (long)uint.MaxValue + 1)
            throw new ArgumentOutOfRangeException(nameof(bodyStream), "FlashTransfer offsets exceed 32 bits");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        await _uploads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
            try
            {
                var states = await BuildSha1StatesAsync(bodyStream, fileSize, buffer, appId == GeneralFileAppId, token).ConfigureAwait(false);
                var writer = new ArrayBufferWriter<byte>(ChunkSize);
                var body = new FlashTransferUploadBody { FieId1 = [], UKey = uKey, Sha1StateV = states };
                var request = new FlashTransferUploadReq { AppId = appId, FileId3 = 2, Body = body };
                for (long offset = 0; offset < fileSize;)
                {
                    int length = (int)Math.Min(ChunkSize, fileSize - offset);
                    var chunk = buffer.AsMemory(0, length);
                    await bodyStream.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                    body.Start = checked((uint)offset);
                    body.End = checked((uint)(offset + length - 1));
                    body.Sha1 = SHA1.HashData(chunk.Span);
                    body.Body = chunk;
                    writer.ResetWrittenCount();
                    ProtoSerializer.SerializeProtoPackable(writer, request);
                    if (!await UploadChunkAsync(appId, offset, writer.WrittenMemory, token).ConfigureAwait(false))
                        return false;
                    offset += length;
                    if (onProgress is not null) await onProgress(offset).ConfigureAwait(false);
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            _uploads.Release();
        }
    }

    private static async Task<FlashTransferSha1StateV> BuildSha1StatesAsync(
        Stream stream, long size, byte[] buffer, bool finalizedPrefixes, CancellationToken token)
    {
        var sha1 = finalizedPrefixes ? null : new Sha1Stream();
        // General files use finalized prefix digests, while video uses intermediate SHA-1 states.
        using var prefix = finalizedPrefixes ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
        var states = new FlashTransferSha1StateV { State = [] };
        stream.Position = 0;
        try
        {
            for (long remaining = size; remaining > 0;)
            {
                int length = (int)Math.Min(ChunkSize, remaining);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                remaining -= length;
                if (prefix is not null)
                {
                    prefix.AppendData(buffer.AsSpan(0, length));
                    states.State.Add(prefix.GetCurrentHash());
                }
                else
                {
                    sha1!.Update(buffer, length);
                    var digest = new byte[Sha1Stream.Sha1DigestSize];
                    if (remaining == 0) sha1.Final(digest);
                    else sha1.Hash(digest, false);
                    states.State.Add(digest);
                }
            }
            return states;
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private async Task<bool> UploadChunkAsync(uint appId, long offset, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
                {
                    Content = new ReadOnlyMemoryContent(payload)
                };
                request.Headers.Accept.ParseAdd("*/*");
                request.Headers.ExpectContinue = true;
                request.Headers.ConnectionClose = attempt > 1;
                using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                var status = ProtoHelper.Deserialize<FlashTransferUploadResp>(bytes).Status;
                if (status == "success") return true;

                _context.LogWarning(Tag, "FlashTransfer rejected app {0} at offset {1}: {2}", null, appId, offset, status);
                return false;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (ex is HttpRequestException or HttpIOException or OperationCanceledException))
            {
                var retry = ex is HttpIOException or OperationCanceledException ||
                    ex is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout
                        or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
                        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout };
                if (!retry || attempt == Attempts)
                {
                    _context.LogError(Tag, "FlashTransfer request failed for app {0} at offset {1} after {2} attempt(s)",
                        ex, appId, offset, attempt);
                    return false;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), token).ConfigureAwait(false);
            }
        }
    }

    internal Task StopAsync() => _lifetime.StopAsync(_client.Dispose);

    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
