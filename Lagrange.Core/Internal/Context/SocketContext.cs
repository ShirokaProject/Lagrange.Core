using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lagrange.Core.Common;
using Lagrange.Core.Internal.Network;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Events.EventArgs;

namespace Lagrange.Core.Internal.Context;

internal class SocketContext : IClientListener, IDisposable
{
    private const string Tag = nameof(SocketContext);
    
    public uint HeaderSize => 4;
    
    public bool Connected => _client.Connected;
    
    private readonly ClientListener _client;
    
    private readonly BotConfig _config;
    
    private readonly BotContext _context;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _intentionalDisconnect;
    private int _reconnecting;
    
    public SocketContext(BotContext context)
    {
        _client = new CallbackClientListener(this);
        _config = context.Config;
        _context = context;
    }

    public uint GetPacketLength(ReadOnlySpan<byte> header) => BinaryPrimitives.ReadUInt32BigEndian(header);

    public void OnRecvPacket(ReadOnlySpan<byte> packet) => _context.PacketContext.DispatchPacket(packet);

    public void OnDisconnect()
    {
        _context.PacketContext.FailPending(new IOException("QQ socket disconnected."));
        var wasOnline = _context.IsOnline;
        _context.IsOnline = false;
        if (_intentionalDisconnect || _lifetime.IsCancellationRequested || !wasOnline) return;
        _context.EventInvoker.PostEvent(new BotOfflineEvent(BotOfflineEvent.Reasons.Disconnected, null));
        if (!_config.AutoReconnect || Interlocked.CompareExchange(ref _reconnecting, 1, 0) != 0) return;
        _ = Reconnect();
    }

    private async Task Reconnect()
    {
        try
        {
            for (var attempt = 0; attempt < 6 && !_lifetime.IsCancellationRequested; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << attempt)), _lifetime.Token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(40));
                    if (await _context.LoginWithSession(timeout.Token)) return;
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
                catch (Exception e) { _context.LogWarning(Tag, "Session reconnect attempt {0} failed: {1}", null, attempt + 1, e.GetType().Name); }
                _client.Disconnect();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { Interlocked.Exchange(ref _reconnecting, 0); }
    }

    public void OnSocketError(Exception e, ReadOnlyMemory<byte> data)
    {
        if (!_intentionalDisconnect && !_lifetime.IsCancellationRequested)
            _context.LogWarning(Tag, "Socket error: {0}", null, e.GetType().Name);
    }
    
    public async Task<bool> Connect()
    {
        _lifetime.Token.ThrowIfCancellationRequested();
        if (_client.Connected) return true;
        _intentionalDisconnect = false;
        
        var servers = await ResolveDns();
        _lifetime.Token.ThrowIfCancellationRequested();
        if (_config.GetOptimumServer) await SortServers(servers);
        _lifetime.Token.ThrowIfCancellationRequested();
        bool connected = await _client.Connect(servers[0]);
        if (_lifetime.IsCancellationRequested)
        {
            _client.Disconnect();
            _lifetime.Token.ThrowIfCancellationRequested();
        }
        
        if (connected) _context.LogInfo(Tag, "Connected to the server {0}", servers[0]);
        else _context.LogError(Tag, "Failed to connect to the server {0}", null,servers[0]);
        
        return connected;
    }
    
    public void Disconnect() { _intentionalDisconnect = true; _client.Disconnect(); }
    
    public ValueTask<int> Send(ReadOnlyMemory<byte> packet) => _client.Send(packet);
    
    private async Task SortServers(string[] servers)
    {
        using var ping = new Ping();
        var sorted = new List<(long, string)>(servers.Length);
        
        foreach (var server in servers)
        {
            var latency = await ping.SendPingAsync(server, TimeSpan.FromSeconds(60), cancellationToken: _lifetime.Token);
            if (latency.Status == IPStatus.Success)
            {
                sorted.Add((latency.RoundtripTime, server));
                _context.LogDebug(Tag, "Server: {0} Latency: {1}ms", server, latency.RoundtripTime);
            }
        }
        
        sorted.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        for (int i = 0; i < sorted.Count; i++) servers[i] = sorted[i].Item2;
    }
    
    private async Task<string[]> ResolveDns()
    {
        string host = _config.UseIPv6Network ? "msfwifiv6.3g.qq.com" : "msfwifi.3g.qq.com";
        var entry = await Dns.GetHostEntryAsync(host, _config.UseIPv6Network ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
        var result = new string[entry.AddressList.Length];

        for (int i = 0; i < entry.AddressList.Length; i++) result[i] = entry.AddressList[i].ToString();

        return result;
    }
    
    public void Dispose()
    {
        _intentionalDisconnect = true;
        _lifetime.Cancel();
        _context.PacketContext.FailPending(new ObjectDisposedException(nameof(SocketContext)));
        _client.Disconnect();
    }
}
