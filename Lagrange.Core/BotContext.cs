using System.Diagnostics.CodeAnalysis;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Events;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Internal.Context;

namespace Lagrange.Core;

public class BotContext : IDisposable, IAsyncDisposable
{
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    internal BotContext(BotConfig config, BotKeystore keystore, BotAppInfo appInfo)
    {
        Config = config;
        AppInfo = appInfo;
        Keystore = keystore;
        
        EventInvoker = new EventInvoker(this);
        
        CacheContext = new CacheContext(this);
        PacketContext = new PacketContext(this);
        ServiceContext = new ServiceContext(this);
        SocketContext = new SocketContext(this);
        EventContext = new EventContext(this);
        HighwayContext = new HighwayContext(this);
        FlashTransferContext = new FlashTransferContext(this);
    }

    public BotConfig Config { get; }
    public BotAppInfo AppInfo { get; }
    public BotKeystore Keystore { get; }
    public long BotUin => Keystore.Uin;
    public BotInfo? BotInfo => Keystore.BotInfo;
    
    public bool IsOnline { get; internal set; }
    public EventInvoker EventInvoker { get; }

    /// <summary>
    /// Sends a protocol event and parses its typed response.
    /// </summary>
    public ValueTask<TResponse> SendEvent<TResponse>(ProtocolEvent request) where TResponse : ProtocolEvent =>
        EventContext.SendEvent<TResponse>(request);
    
    internal CacheContext CacheContext { get; }
    internal PacketContext PacketContext { get; }
    internal ServiceContext ServiceContext { get; }
    internal SocketContext SocketContext { get; }
    internal EventContext EventContext { get; }
    
    internal HighwayContext HighwayContext { get; }
    internal FlashTransferContext FlashTransferContext { get; }

    private readonly object _onlineDeviceGate = new();
    private IReadOnlyList<BotOnlineDevice>? _onlineDevices;
    private TaskCompletionSource<IReadOnlyList<BotOnlineDevice>> _nextOnlineDevices =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<IReadOnlyList<BotOnlineDevice>>? _onlineDeviceRefresh;

    internal void SetOnlineDevices(IReadOnlyList<BotOnlineDevice>? devices)
    {
        lock (_onlineDeviceGate)
        {
            _onlineDevices = devices;
            if (devices is null) return;

            _nextOnlineDevices.TrySetResult(devices);
            _nextOnlineDevices = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public Task<IReadOnlyList<BotOnlineDevice>> GetOnlineDevicesAsync(bool noCache, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsOnline) throw new InvalidOperationException("QQ is offline.");
        lock (_onlineDeviceGate)
        {
            if (!noCache && _onlineDevices is { } devices)
                return Task.FromResult(devices);

            if (noCache)
            {
                if (_onlineDeviceRefresh is not { IsCompleted: false })
                    _onlineDeviceRefresh = RefreshOnlineDevicesAsync(_nextOnlineDevices.Task);
                return _onlineDeviceRefresh.WaitAsync(cancellationToken);
            }

            return _nextOnlineDevices.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    private async Task<IReadOnlyList<BotOnlineDevice>> RefreshOnlineDevicesAsync(Task<IReadOnlyList<BotOnlineDevice>> next)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var result = await SendEvent<InfoSyncEventResp>(new InfoSyncEventReq(refresh: true)).AsTask()
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            if (result.Message != "register success")
                throw new InvalidOperationException($"QQ online device refresh failed: {result.Message}");
            return await next.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("QQ did not return a fresh online device list.");
        }
    }

    public Task<bool> UploadFlashFileContentAsync(string uploadKey, Stream stream, Func<long, Task>? onProgress,
        CancellationToken cancellationToken) =>
        RunMessageOperationAsync(() => FlashTransferContext.UploadFile(
            uploadKey, FlashTransferContext.GeneralFileAppId, stream, onProgress), cancellationToken);

    private readonly AsyncLocal<CancellationToken> _messageCancellation = new();

    public CancellationToken MessageOperationCancellation => _messageCancellation.Value;

    public async Task<T> RunMessageOperationAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previous = _messageCancellation.Value;
        _messageCancellation.Value = cancellationToken;
        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _messageCancellation.Value = previous;
        }
    }

    #region Shortcut Methods
    
    public void LogCritical(string tag, [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string text, Exception? exception = null, params object?[] args)
    {
        EventInvoker.PostEvent(new BotLogEvent(tag, LogLevel.Critical, string.Format(text, args), exception));
    }

    public void LogError(string tag, [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string text, Exception? exception = null, params object?[] args)
    {
        if (Config.LogLevel > LogLevel.Error) return;
        
        EventInvoker.PostEvent(new BotLogEvent(tag, LogLevel.Error, string.Format(text, args), exception));
    }

    public void LogWarning(string tag, [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string text, Exception? exception = null, params object?[] args)
    {
        if (Config.LogLevel > LogLevel.Warning) return;
        
        EventInvoker.PostEvent(new BotLogEvent(tag, LogLevel.Warning, string.Format(text, args), exception));
    }

    public void LogInfo(string tag, [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string text, params object?[] args)
    {
        if (Config.LogLevel > LogLevel.Information) return;
        
        EventInvoker.PostEvent(new BotLogEvent(tag, LogLevel.Information, string.Format(text, args), null));
    }

    public void LogDebug(string tag, [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string text, params object?[] args)
    {
        if (Config.LogLevel > LogLevel.Debug) return;
        
        EventInvoker.PostEvent(new BotLogEvent(tag, LogLevel.Debug, string.Format(text, args), null));
    }

    public void LogTrace(string tag, [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string text, params object?[] args)
    {
        if (Config.LogLevel > LogLevel.Trace) return;
        
        EventInvoker.PostEvent(new BotLogEvent(tag, LogLevel.Trace, string.Format(text, args), null));
    }

    #endregion

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await Task.WhenAll(HighwayContext.StopAsync(), FlashTransferContext.StopAsync()).ConfigureAwait(false);
        }
        finally
        {
            EventInvoker.Dispose();
            SocketContext.Dispose();
            EventContext.Dispose();
        }
    }
}
