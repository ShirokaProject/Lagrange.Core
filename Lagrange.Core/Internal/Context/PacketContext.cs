using System.Collections.Concurrent;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Packets.Struct;
using Lagrange.Core.Services;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Context;

internal class PacketContext
{
    private readonly ConcurrentDictionary<int, PendingRequest> _pendingTasks = new();

    private readonly BotKeystore _keystore;
    private readonly SsoPacker _ssoPacker;
    private readonly ServicePacker _servicePacker;

    internal readonly BotSignProvider SignProvider;

    private readonly BotContext _context;

    public PacketContext(BotContext context)
    {
        _context = context;
        _keystore = context.Keystore;
        _ssoPacker = new SsoPacker(context);
        _servicePacker = new ServicePacker(context);

        SignProvider = context.Config.SignProvider ?? context.Config.Protocol switch
        {
            Protocols.Linux or Protocols.Windows or Protocols.MacOs => new DefaultBotSignProvider(),
            Protocols.AndroidPhone or Protocols.AndroidPad or Protocols.IPad or Protocols.Harmony => new DefaultAndroidBotSignProvider(),
            _ => throw new ArgumentOutOfRangeException(nameof(context.Config.Protocol))
        };

        SignProvider.Context = context; // Initialize the sign provider with the context
    }

    public ValueTask<BotSsoPacket> SendPacket(BotSsoPacket packet, ServiceAttribute options)
    {
        var token = _context.MessageOperationCancellation;
        token.ThrowIfCancellationRequested();
        var pending = new PendingRequest(this, packet.Sequence);
        if (!_pendingTasks.TryAdd(packet.Sequence, pending))
        {
            pending.Dispose();
            throw new InvalidOperationException("Duplicate QQ request sequence.");
        }
        pending.Start();

        Task.Run(async () => // Schedule the task to the ThreadPool
        {
            try
            {
                token.ThrowIfCancellationRequested();
                ReadOnlyMemory<byte> frame;

                switch (options.RequestType)
                {
                    case RequestType.D2Auth:
                    {
                        var protocol = (_context.Config.Protocol.IsAndroid() || _context.Config.Protocol.IsHarmony()) &&
                                       packet.Command.StartsWith("wtlogin.", StringComparison.Ordinal)
                            ? _context.AppInfo.WtLoginSsoProtocol : 12;
                        if (SignProvider.IsWhiteListCommand(packet.Command))
                        {
                            var secInfo = await SignProvider.GetSecSign(_keystore.Uin, packet.Command, packet.Sequence, packet.Data);
                            var sso = _ssoPacker.BuildProtocol12(packet, secInfo);
                            frame = _servicePacker.BuildProtocol12(sso, options, protocol);
                        }
                        else
                        {
                            var sso = _ssoPacker.BuildProtocol12(packet, null);
                            frame = _servicePacker.BuildProtocol12(sso, options, protocol);
                        }

                        break;
                    }
                    case RequestType.Simple:
                    {
                        if (SignProvider.IsWhiteListCommand(packet.Command))
                        {
                            var secInfo = await SignProvider.GetSecSign(_keystore.Uin, packet.Command, packet.Sequence, packet.Data);
                            var sso = _ssoPacker.BuildProtocol13(packet, secInfo);
                            frame = _servicePacker.BuildProtocol13(packet, sso, options);
                        }
                        else
                        {
                            var sso = _ssoPacker.BuildProtocol13(packet, null);
                            frame = _servicePacker.BuildProtocol13(packet, sso, options);
                        }
                        break;
                    }
                    default:
                    {
                        throw new InvalidOperationException($"Unknown RequestType: {options.RequestType}");
                    }
                }

                token.ThrowIfCancellationRequested();
                if (await _context.SocketContext.Send(frame) <= 0) throw new IOException("QQ socket is disconnected.");
            }
            catch (Exception e)
            {
                if (_pendingTasks.TryRemove(packet.Sequence, out var tcs))
                {
                    tcs.Dispose();
                    tcs.Source.SetException(e);
                }
            }
        });

        return new ValueTask<BotSsoPacket>(pending.Source, 0);
    }

    private sealed class PendingRequest : IDisposable
    {
        internal readonly SsoPacketValueTaskSource Source = new();
        private readonly Timer _expiry;
        private readonly object _gate = new();
        private bool _completed;

        internal PendingRequest(PacketContext owner, int sequence)
        {
            _expiry = new Timer(_ =>
            {
                if (owner._pendingTasks.TryRemove(new KeyValuePair<int, PendingRequest>(sequence, this)))
                {
                    Dispose();
                    Source.SetException(new TimeoutException($"QQ request timed out (sequence {sequence})."));
                }
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        internal void Start()
        {
            lock (_gate)
                if (!_completed) _expiry.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _completed = true;
                _expiry.Dispose();
            }
        }
    }

    internal void FailPending(Exception error)
    {
        foreach (var (sequence, _) in _pendingTasks)
            if (_pendingTasks.TryRemove(sequence, out var pending))
            {
                pending.Dispose();
                pending.Source.SetException(error);
            }
    }

    public void DispatchPacket(ReadOnlySpan<byte> buffer)
    {
        var service = _servicePacker.Parse(buffer);
        var sso = _ssoPacker.Parse(service);

        if (_pendingTasks.TryRemove(sso.Sequence, out var tcs))
        {
            tcs.Dispose();
            if (sso is { RetCode: not 0, Extra: var extra })
            {
                string msg = $"Packet '{sso.Command}' returns {sso.RetCode} with seq: {sso.Sequence}, extra: {extra}";
                tcs.Source.SetException(new InvalidOperationException(msg));
            }
            else
            {
                tcs.Source.SetResult(sso);
            }
        }
        else
        {
            Task.Run(() => _context.EventContext.HandleServerPacket(sso));
        }
    }
}
