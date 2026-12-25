using System.Collections.Concurrent;
using System.Text;
using System.Web;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Response;
using Lagrange.Core.Events;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.Login;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Login;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Binary;
using Lagrange.Core.Utility.Cryptography;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Logic;

[EventSubscribe<KickEvent>(Protocols.All)]
internal class WtExchangeLogic : ILogic, IDisposable
{
    private const string Tag = nameof(WtExchangeLogic);

    private const string HeartBeatTag = "HeartBeat";
    private const string SsoHeartBeatTag = "SsoHeartBeat";
    private const string ExchangeEmpTag = "ExchangeEmp";

    private readonly BotContext _context;

    private CancellationToken? _token;

    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private readonly CancellationTokenSource _qrLifetime = new();

    private readonly ConcurrentDictionary<string, Timer> _timers = new();

    private TaskCompletionSource<(string, string)>? _captchaSource;

    private TaskCompletionSource<string>? _smsSource;

    private HttpClient? _client;

    public WtExchangeLogic(BotContext context)
    {
        _context = context;

        _timers[HeartBeatTag] = new Timer(OnHeartBeat);
        _timers[SsoHeartBeatTag] = new Timer(OnSsoHeartBeat);
        _timers[ExchangeEmpTag] = new Timer(OnExchangeEmp);
    }

    public async ValueTask Incoming(ProtocolEvent e)
    {
        switch (e)
        {
            case KickEvent kick:
            {
                _context.LogError(Tag, "Kicked by server: {0} | {1}", null, kick.TipsTitle, kick.TipsInfo);
                _context.EventInvoker.PostEvent(new BotOfflineEvent(BotOfflineEvent.Reasons.Kicked, (kick.TipsTitle, kick.TipsInfo)));
                _context.IsOnline = false;
                _timers[SsoHeartBeatTag].Change(Timeout.Infinite, Timeout.Infinite);

                await _context.EventContext.SendEvent<SsoUnregisterEventResp>(new SsoUnregisterEventReq());
                break;
            }
        }
    }

    public async Task<bool> Login(long uin, string? password, CancellationToken token, bool sessionOnly = false)
    {
        await _loginGate.WaitAsync(token);
        try
        {
            return await _context.RunMessageOperationAsync(() => LoginCore(uin, password, token, sessionOnly), token);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<bool> LoginCore(long uin, string? password, CancellationToken token, bool sessionOnly)
    {
        _token = token;

        using var registration = token.UnsafeRegister(_ =>
        {
            _captchaSource?.TrySetCanceled();
            _smsSource?.TrySetCanceled();
        }, null);

        if (!_context.SocketContext.Connected)
        {
            await _context.SocketContext.Connect().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            _timers[HeartBeatTag].Change(0, 2000);
        }

        if (_context.Keystore.WLoginSigs is { D2.Length: not 0, A2.Length: not 0 })
        {
            _context.LogInfo(Tag, "Valid session detected, doing online task");

            if (await Online()) return true;
        }

        return !sessionOnly && await ManualLogin(uin, password);
    }

    public async Task<bool> Logout()
    {
        if (_context.IsOnline)
        {
            var result = await _context.EventContext.SendEvent<SsoUnregisterEventResp>(new SsoUnregisterEventReq());
            if (result.Message == "unregister success")
            {
                _context.LogInfo(Tag, "Logout success");
                _context.IsOnline = false;
                _context.EventInvoker.PostEvent(new BotOfflineEvent(BotOfflineEvent.Reasons.Logout, null));
            }
            else
            {
                _context.LogError(Tag, "Logout failed, directly offline {0}", null, result.Message);
            }
        }

        _context.SocketContext.Disconnect();
        return true;
    }

    private async Task<bool> CompleteAndroidLogin(LoginEventResp result)
    {
    if (result.State == LoginEventResp.States.PreventByHighRiskOfEnvironment && result.Tlvs.TryGetValue(0x543, out var verification))
    {
        var url = ProtoHelper.Deserialize<AndroidVerificationInfo>(verification).Buttons.Actions.Select(x => x.Url)
            .FirstOrDefault(x => Uri.TryCreate(x, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http");
        if (url is not null) _context.EventInvoker.PostEvent(new BotNewDeviceVerifyEvent(url));
    }
    if (result.State == LoginEventResp.States.CaptchaVerify)
    {
        if (result.Tlvs.TryGetValue(0x104, out var tlv104))
        {
            _context.Keystore.State.Tlv104 = tlv104;
            _context.LogDebug(Tag, "Tlv104 received, length: {0}", tlv104.Length);
        }

        if (result.Tlvs.TryGetValue(0x546, out var tlv546))
        {
            _context.Keystore.State.Tlv547 = PowProvider.GenerateTlv547(tlv546);
            _context.LogDebug(Tag, "Tlv546 received, calculated Tlv547 with length {0}", _context.Keystore.State.Tlv547.Length);
        }

        string captchaUrl = Encoding.UTF8.GetString(result.Tlvs[0x192]);
        _context.LogInfo(Tag, "Captcha required, URL: {0}", captchaUrl);
        var captcha = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _captchaSource = captcha;
        _context.EventInvoker.PostEvent(new BotCaptchaEvent(captchaUrl));
        var (ticket, _) = await captcha.Task.WaitAsync(_token ?? default);
        _context.LogInfo(Tag, "Captcha submitted, try to login");

        _token?.ThrowIfCancellationRequested();
        result = await _context.EventContext.SendEvent<LoginEventResp>(new LoginEventReq(LoginEventReq.Command.Captcha) { Ticket = ticket });
    }

    if (result.State == LoginEventResp.States.DeviceLockViaSmsNewArea)
    {
        SaveSmsTokens(result);
        var challenge = result;
        _token?.ThrowIfCancellationRequested();
        result = await _context.EventContext.SendEvent<LoginEventResp>(new LoginEventReq(LoginEventReq.Command.FetchSMSCode));
        // FetchSMSCode may return only changed TLVs. Preserve the
        // original phone/URL/session tokens without losing updates.
        PreserveSmsChallenge(result, challenge);
    }

    // State 160 can also be returned directly by password/captcha.
    if (result.State == LoginEventResp.States.SmsRequired)
    {
        SaveSmsTokens(result);
        string? url = result.Tlvs.TryGetValue(0x204, out var tlv204) ? Encoding.UTF8.GetString(tlv204) : null;
        string phone = "";
        if (result.Tlvs.TryGetValue(0x178, out var tlv178Bytes))
        {
            var tlv178 = new BinaryPacket(tlv178Bytes.AsSpan());
            string countryCode = tlv178.ReadString(Prefix.Int16 | Prefix.LengthOnly);
            phone = countryCode + "-" + tlv178.ReadString(Prefix.Int16 | Prefix.LengthOnly);
        }

        var sms = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _smsSource = sms;
        _context.EventInvoker.PostEvent(new BotSMSEvent(url, phone));
        string code = await sms.Task.WaitAsync(_token ?? default);
        result = await _context.EventContext.SendEvent<LoginEventResp>(new LoginEventReq(LoginEventReq.Command.SubmitSMSCode) { Code = code });
    }

    void SaveSmsTokens(LoginEventResp challenge)
    {
        if (challenge.Tlvs.TryGetValue(0x104, out var tlv104)) _context.Keystore.State.Tlv104 = tlv104;
        if (challenge.Tlvs.TryGetValue(0x174, out var tlv174)) _context.Keystore.State.Tlv174 = tlv174;
    }

    if (result.State == LoginEventResp.States.Success)
    {
        ReadWLoginSigs(result.Tlvs);

        _context.EventInvoker.PostEvent(new BotLoginEvent(0, null));
        _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));

        return await Online();
    }
    else
    {
        _context.LogError(Tag, "Login failed: {0} | Message: {1}", null, result.RetCode, result.Error);
        _context.EventInvoker.PostEvent(new BotLoginEvent(result.RetCode, result.Error));
    }
        return false;
    }

    public async Task<bool> LoginWithSms(long uin, CancellationToken token)
    {
        if (_context.Config.Protocol is not (Protocols.AndroidPhone or Protocols.AndroidPad))
            throw new NotSupportedException("Independent SMS login requires AndroidPhone or AndroidPad.");
        token.ThrowIfCancellationRequested();
        using var session = new SmsLoginSession(uin);
        _token = token;
        _context.Keystore.Uin = 0; // Account identity is resolved by the verified SMS response.
        _context.Keystore.WLoginSigs.TgtgtKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        if (!_context.SocketContext.Connected)
        {
            await _context.SocketContext.Connect();
            token.ThrowIfCancellationRequested();
            _timers[HeartBeatTag].Change(0, 2000);
        }
        var result = await SmsLoginFlow.Run(session,
            async request =>
            {
                if (request.Cmd == LoginEventReq.Command.Tgtgt) _context.Keystore.Uin = session.Uin;
                return await _context.EventContext.SendEvent<LoginEventResp>(request);
            }, AskCode, token);
        return await CompleteAndroidLogin(result);

        async Task<string> AskCode(string? url, string phone)
        {
            var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _smsSource = pending;
            _context.EventInvoker.PostEvent(new BotSMSEvent(url, phone));
            try { return await pending.Task.WaitAsync(token); }
            finally { if (ReferenceEquals(_smsSource, pending)) _smsSource = null; }
        }
    }

    private async Task<bool> ManualLogin(long uin, string? password)
    {
        if (string.IsNullOrEmpty(password) && _context.Config.Protocol.IsMobile())
        {
            _context.LogCritical(Tag, "{0} Platform can not use QRLogin, Please fill in password", null, _context.Config.Protocol);
            return false;
        }

        if (_context.Config.Protocol.IsPC() && _context.Keystore.WLoginSigs is { A1.Length: not 0 })
        {
            if (!await KeyExchange()) return false;

            var result = await _context.EventContext.SendEvent<EasyLoginEventResp>(new EasyLoginEventReq());
            _token?.ThrowIfCancellationRequested();

            switch (result.State)
            {
                case NTLoginRetCode.LOGIN_SUCCESS:
                    _context.EventInvoker.PostEvent(new BotLoginEvent(0, null));
                    _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));
                    return await Online();
                case NTLoginRetCode.LOGIN_ERROR_UNUSUAL_DEVICE when result.UnusualSigs is { } sig:
                    _context.LogInfo(Tag, "Unusual device detected, waiting for confirmation");

                    var transEmp31 = await _context.EventContext.SendEvent<TransEmp31EventResp>(new TransEmp31EventReq(sig));

                    _context.Keystore.State.QrSig = transEmp31.QrSig;
                    if (await QueryQrCodeLogin(true)) return await Online();
                    break;
                default:
                    _context.LogError(Tag, "Login failed: {0} | Message: {1}", null, result.State, result.Tips);
                    _context.EventInvoker.PostEvent(new BotLoginEvent((int)result.State, result.Tips));
                    break;
            }
        }

        if (string.IsNullOrEmpty(password))
        {
            _context.LogInfo(Tag, "Password is empty or null, use QRCode Login");
            ResetQrCodeLogin();

            var transEmp31 = await _context.EventContext.SendEvent<TransEmp31EventResp>(new TransEmp31EventReq(null));

            _context.Keystore.State.QrSig = transEmp31.QrSig;
            await _context.EventInvoker.PostEventAsync(new BotQrCodeEvent(transEmp31.Url, transEmp31.Image));

            if (await QueryQrCodeLogin(false)) return await Online();
        }
        else
        {
            _context.LogInfo(Tag, "Password is filled, try to login");

            if (_context.Config.Protocol.IsAndroid() || _context.Config.Protocol.IsHarmony())
            {
                _context.Keystore.Uin = uin;
                _context.Keystore.WLoginSigs.TgtgtKey = new byte[16];
                Random.Shared.NextBytes(_context.Keystore.WLoginSigs.TgtgtKey);

                var result = await _context.EventContext.SendEvent<LoginEventResp>(new LoginEventReq(LoginEventReq.Command.Tgtgt, password));

                return await CompleteAndroidLogin(result);
            }
            else
            {
                _context.Keystore.Uin = uin;
                if (_context.Keystore.WLoginSigs.TgtgtKey.Length != 16)
                    _context.Keystore.WLoginSigs.TgtgtKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                if (_context.Keystore.State.KeyExchangeSession is null && !await KeyExchange()) return false;

                var result = await _context.EventContext.SendEvent<PasswordLoginEventResp>(new PasswordLoginEventReq(password, null));
                while (true)
                {
                    _token?.ThrowIfCancellationRequested();

                    switch (result.State)
                    {
                        case NTLoginRetCode.LOGIN_SUCCESS:
                            _context.EventInvoker.PostEvent(new BotLoginEvent(0, null));
                            _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));
                            return await Online();
                        case NTLoginRetCode.LOGIN_ERROR_PROOF_WATER:
                            _context.LogInfo(Tag, "Captcha required, URL: {0}", result.JumpingUrl);

                            var captcha = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _captchaSource = captcha;
                            _context.EventInvoker.PostEvent(new BotCaptchaEvent(result.JumpingUrl));

                            string sid = HttpUtility.ParseQueryString(new Uri(result.JumpingUrl).Query)["sid"]
                                ?? throw new InvalidDataException("Captcha URL has no sid");
                            var (ticket, randStr) = await captcha.Task.WaitAsync(_token ?? default);
                            result = await _context.EventContext.SendEvent<PasswordLoginEventResp>(new PasswordLoginEventReq(password, (ticket, randStr, sid)));
                            break;
                        case NTLoginRetCode.LOGIN_ERROR_NEW_DEVICE:
                            _context.LogInfo(Tag, "New device login required");

                            var parsed = HttpUtility.ParseQueryString(result.JumpingUrl);
                            string interfaceUrl = $"https://oidb.tim.qq.com/v3/oidbinterface/oidb_0xc9e_8?uid={uin}&getqrcode=1&sdkappid=39998&actype=2";
                            string request = JsonHelper.Serialize(new NTNewDeviceQrCodeRequest
                            {
                                Uint32Flag = 1,
                                Uint32UrlType = 0,
                                StrDevAuthToken = parsed["sig"] ?? "",
                                StrUinToken = parsed["uin-token"] ?? "",
                                StrDevType = _context.Config.Protocol.IsIPad()
                                    ? _context.AppInfo.DeviceModel ?? _context.AppInfo.Os
                                    : _context.AppInfo.Os,
                                StrDevName = _context.Keystore.DeviceName
                            });
                            var httpClient = _client ??= new HttpClient();
                            var ct = _token ?? default;
                            using (var response = await httpClient.PostAsync(interfaceUrl, new StringContent(request, Encoding.UTF8, "application/json"), ct))
                            {
                                var json = JsonHelper.Deserialize<NTNewDeviceQrCodeResponse>(await response.Content.ReadAsStringAsync(ct));
                                if (json is null || json.ActionStatus != "OK" || string.IsNullOrEmpty(json.StrUrl))
                                {
                                    var errCode = json?.ErrorCode ?? -1;
                                    var errInfo = json?.ErrorInfo ?? json?.ActionStatus ?? "Failed to request new device verification URL";
                                    _context.LogError(Tag, "New device verification init failed: {0} | Message: {1}", null, errCode, errInfo);
                                    _context.EventInvoker.PostEvent(new BotLoginEvent((int)errCode, ("NewDeviceVerify", errInfo)));
                                    return false;
                                }

                                _context.EventInvoker.PostEvent(new BotNewDeviceVerifyEvent(json.StrUrl));

                                var queryIndex = json.StrUrl.IndexOf('?');
                                string url = queryIndex >= 0
                                    ? HttpUtility.ParseQueryString(json.StrUrl[(queryIndex + 1)..])["str_url"] ?? throw new InvalidOperationException("New device verification URL has no str_url")
                                    : throw new InvalidOperationException("New device verification URL has no query string");
                                request = JsonHelper.Serialize(new NTNewDeviceQrCodeQuery { Uint32Flag = 0, Token = Convert.ToBase64String(Encoding.UTF8.GetBytes(url.Replace('*', '+').Replace('-', '/').Replace("==", ""))) });
                            }

                            var verified = await NewDeviceVerifyFlow.Run(
                                async pollToken =>
                                {
                                    using var pollResponse = await httpClient.PostAsync(interfaceUrl, new StringContent(request, Encoding.UTF8, "application/json"), pollToken);
                                    if (!pollResponse.IsSuccessStatusCode) return null;
                                    return JsonHelper.Deserialize<NTNewDeviceQrCodeResponse>(await pollResponse.Content.ReadAsStringAsync(pollToken));
                                },
                                async (succToken, confirmToken) =>
                                {
                                    var sig = Encoding.UTF8.GetBytes(succToken);
                                    var loginResult = await _context.EventContext.SendEvent<NewDeviceLoginEventResp>(new NewDeviceLoginEventReq(sig)).AsTask().WaitAsync(confirmToken);
                                    _context.EventInvoker.PostEvent(new BotLoginEvent((int)loginResult.State, loginResult.Tips));

                                    if (loginResult.State == NTLoginRetCode.LOGIN_SUCCESS)
                                    {
                                        _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));
                                        return true;
                                    }

                                    _context.LogError(Tag, "Login failed: {0} | Message: {1}", null, loginResult.State, loginResult.Tips);
                                    return false;
                                },
                                (errCode, errInfo) =>
                                {
                                    _context.LogError(Tag, "New device verification failed: {0} | Message: {1}", null, errCode, errInfo);
                                    _context.EventInvoker.PostEvent(new BotLoginEvent((int)errCode, ("NewDeviceVerify", errInfo)));
                                },
                                ct);
                            return verified && await Online();
                        default:
                            _context.LogError(Tag, "Login failed: {0} | Message: {1}", null, result.State, result.Tips);
                            _context.EventInvoker.PostEvent(new BotLoginEvent((int)result.State, result.Tips));
                            return false;
                    }
                }
            }
        }

        return false;
    }

    public async Task<long> ResolveUinByQid(string qid)
    {
        if (!_context.SocketContext.Connected)
        {
            await _context.SocketContext.Connect();
            _timers[HeartBeatTag].Change(0, 2000);
        }

        var result = await _context.EventContext.SendEvent<UinResolveEventResp>(new UinResolveEventReq(qid));
        if (result is { State: 0, Info: { } info })
        {
            _context.Keystore.Uin = info.Item1;
            _context.Keystore.State.Tlv104 = result.Tlv104;
            _context.LogInfo(Tag, "Uin resolved: {0}, Qid: {1}", info.Item1, info.Item2);
            return info.Item1;
        }
        else if (result is { Error: { } error })
        {
            _context.LogError(Tag, "Failed to resolve uin: {0} | {1}", null, error.Item1, error.Item2);
        }

        return 0;
    }

    public async Task<BotQrCodeInfo?> FetchQrCodeInfo(byte[] k)
    {
        var result = await _context.EventContext.SendEvent<VerifyCodeEventResp>(new VerifyCodeEventReq(k));
        return new BotQrCodeInfo(result.Message, result.Platform, result.Location, result.Device);
    }

    public async Task<(bool, string)> CloseQrCode(byte[] k, bool confirm)
    {
        var result = await _context.EventContext.SendEvent<CloseCodeEventResp>(new CloseCodeEventReq(k, confirm));
        bool success = !confirm || result.State == 0;
        return (success, result.Message);
    }

    private static void PreserveSmsChallenge(LoginEventResp result, LoginEventResp challenge)
    {
        foreach (ushort key in new ushort[] { 0x104, 0x174, 0x178, 0x204 })
            if (!result.Tlvs.ContainsKey(key) && challenge.Tlvs.TryGetValue(key, out var value))
                result.Tlvs[key] = value;
    }

    public bool SubmitCaptcha(string ticket, string randStr)
    {
        if (_captchaSource == null) return false;

        bool success = _captchaSource.TrySetResult((ticket, randStr));
        _captchaSource = null;
        return success;
    }

    public bool SubmitSMSCode(string code)
    {
        if (_smsSource == null) return false;

        bool success = _smsSource.TrySetResult(code);
        _smsSource = null;
        return success;
    }

    private async Task<bool> Online()
    {
        try
        {
            _context.SetOnlineDevices(null);
            var infoSync = await _context.EventContext.SendEvent<InfoSyncEventResp>(new InfoSyncEventReq());
            _token?.ThrowIfCancellationRequested();
            if (infoSync.Message == "register success")
            {
                _context.EventInvoker.PostEvent(new BotOnlineEvent(BotOnlineEvent.Reasons.Login));
                _context.IsOnline = true;

                _timers[SsoHeartBeatTag].Change(0, 270 * 1000);
                if ((_context.Config.Protocol.IsAndroid() || _context.Config.Protocol.IsHarmony()) && _context.Config.AutoReLogin)
                    _timers[ExchangeEmpTag].Change(TimeSpan.FromDays(1), TimeSpan.FromDays(1));
                return true;
            }
        }
        catch (LagrangeException e) when (e.InnerException is InvalidOperationException invalid)
        {
            _context.LogError(Tag, "Failed to send InfoSyncEvent: {0}", null, invalid.Message);
        }

        return false;
    }

    private async Task<bool> KeyExchange()
    {
        var keyExchangeResult = await _context.EventContext.SendEvent<KeyExchangeEventResp>(new KeyExchangeEventReq());
        _context.Keystore.State.KeyExchangeSession = (keyExchangeResult.SessionTicket, keyExchangeResult.SessionKey);
        return true;
    }

    private void OnHeartBeat(object? state) => Task.Run(async () =>
    {
        await _context.EventContext.SendEvent<AliveEvent>(new AliveEvent());
    });

    private void OnSsoHeartBeat(object? state) => Task.Run(async () =>
    {
        await _context.EventContext.SendEvent<SsoHeartBeatEventResp>(new SsoHeartBeatEventReq());
    });

    private async Task<bool> QueryQrCodeLogin(bool isUnusual)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_token ?? default, _qrLifetime.Token);
        return await _context.RunMessageOperationAsync(() => QrLoginFlow.Run(
            () => _context.EventContext.SendEvent<TransEmp12EventResp>(new TransEmp12EventReq()).AsTask(),
            response => CompleteQrCodeLogin(response, isUnusual),
            state => _context.EventInvoker.PostEventAsync(new BotQrCodeQueryEvent((BotQrCodeQueryEvent.TransEmpState)state)),
            cancellation.Token), cancellation.Token);
    }

    private void ResetQrCodeLogin()
    {
        // Failed session/easy login tickets must not authenticate a new QR exchange.
        var keystore = _context.Keystore;
        keystore.WLoginSigs = new WLoginSigs();
        keystore.WLoginSigs.Clear();
        keystore.Uin = 0;
        keystore.Uid = string.Empty;
        keystore.BotInfo = null;
        keystore.State.QrSig = null;
        keystore.State.KeyExchangeSession = null;
        keystore.State.Cookie = null;
    }

    private async Task<bool> CompleteQrCodeLogin(TransEmp12EventResp response, bool isUnusual)
    {
        _token?.ThrowIfCancellationRequested();
        var data = response.Data!.Value;
        _context.Keystore.WLoginSigs.TgtgtKey = data.TgtgtKey;
        _context.Keystore.WLoginSigs.NoPicSig = data.NoPicSig;
        _context.Keystore.WLoginSigs.A1 = data.TempPassword;
        _context.Keystore.Uin = response.Uin;

        return await ExchangeQrCodeTickets(isUnusual);
    }

    private async Task<bool> ExchangeQrCodeTickets(bool isUnusual)
    {
        if (isUnusual)
        {
            var result = await _context.EventContext.SendEvent<UnusualEasyLoginEventResp>(new UnusualEasyLoginEventReq());
            await _context.EventInvoker.PostEventAsync(new BotLoginEvent((int)result.State, result.Tips));
            if (result.State != NTLoginRetCode.LOGIN_SUCCESS)
            {
                _context.LogError(Tag, "Login failed: {0} | Message: {1}", null, result.State, result.Tips);
                return false;
            }
        }
        else
        {
            var result = await _context.EventContext.SendEvent<LoginEventResp>(new LoginEventReq(LoginEventReq.Command.Tgtgt));
            await _context.EventInvoker.PostEventAsync(new BotLoginEvent(result.RetCode, result.Error));
            if (result.RetCode != 0)
            {
                _context.LogError(Tag, "Login failed: {0} | Message: {1}", null, result.RetCode, result.Error);
                return false;
            }
            ReadWLoginSigs(result.Tlvs);
        }

        _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));
        return true;
    }

    private void OnExchangeEmp(object? state) => Task.Run(async () =>
    {
        try
        {
            await RefreshSession(_token ?? default);
        }
        catch (Exception e)
        {
            _context.LogWarning(Tag, "refresh by a1 failed", e);
        }
    });

    public async Task RefreshSession(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_context.Config.Protocol.IsAndroid() && !_context.Config.Protocol.IsHarmony())
            throw new NotSupportedException("此续期入口仅用于 Android / Harmony。");
        var result = await _context.EventContext.SendEvent<ExchangeEmpEventResp>(new ExchangeEmpEventReq(ExchangeEmpEventReq.Command.RefreshByA1)).AsTask().WaitAsync(token);
        if (result.RetCode != 0) throw new InvalidOperationException($"Android 凭据续期失败: {result.RetCode}");
        ReadWLoginSigs(result.Tlvs);
        if (!_context.IsOnline && !await Online()) throw new InvalidOperationException("续期后注册上线失败。");
        _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));
    }

    private static readonly Dictionary<ushort, Action<byte[], BotContext>> WLoginSigDelegates = new()
    {
        { 0x103, (value, context) => context.Keystore.WLoginSigs.StWeb = value },
        { 0x143, (value, context) => context.Keystore.WLoginSigs.D2 = value },
        { 0x108, (value, context) => context.Keystore.WLoginSigs.Ksid = value },
        { 0x10A, (value, context) => context.Keystore.WLoginSigs.A2 = value },
        { 0x10C, (value, context) => context.Keystore.WLoginSigs.A1Key = value },
        { 0x10D, (value, context) => context.Keystore.WLoginSigs.A2Key = value },
        { 0x10E, (value, context) => context.Keystore.WLoginSigs.StKey = value },
        { 0x114, (value, context) => context.Keystore.WLoginSigs.St = value },
        { 0x11A, (value, context) => {
            var reader = new BinaryPacket(value.AsSpan());
            reader.Read<ushort>(); // FaceId
            byte age = reader.Read<byte>();
            byte gender = reader.Read<byte>();
            string nickname = reader.ReadString(Prefix.Int8 | Prefix.LengthOnly);
            context.Keystore.BotInfo = new BotInfo(age, gender, nickname);
        }},
        { 0x120, (value, context) => context.Keystore.WLoginSigs.SKey = value },
        { 0x133, (value, context) => context.Keystore.WLoginSigs.WtSessionTicket = value },
        { 0x134, (value, context) => context.Keystore.WLoginSigs.WtSessionTicketKey = value },
        { 0x305, (value, context) => context.Keystore.WLoginSigs.D2Key = value },
        { 0x106, (value, context) => context.Keystore.WLoginSigs.A1 = value },
        { 0x16A, (value, context) => context.Keystore.WLoginSigs.NoPicSig = value },
        { 0x16D, (value, context) => context.Keystore.WLoginSigs.SuperKey = value },
        { 0x512, (value, context) => {
            context.Keystore.WLoginSigs.PsKey.Clear();

            var reader = new BinaryPacket(value.AsSpan());
            short domainCount = reader.Read<short>();
            for (int i = 0; i < domainCount; i++)
            {
                string domain = reader.ReadString(Prefix.Int16 | Prefix.LengthOnly);
                string key = reader.ReadString(Prefix.Int16 | Prefix.LengthOnly);
                string pt4Token = reader.ReadString(Prefix.Int16 | Prefix.LengthOnly);
                context.Keystore.WLoginSigs.PsKey[domain] = key;
            }
        }},
        { 0x543, (value, context) => {
            var resp = ProtoHelper.Deserialize<ThirdPartyLoginResponse>(value);
            context.Keystore.Uid = resp.CommonInfo.RspNT.Uid;
        }}
    };

    private void ReadWLoginSigs(Dictionary<ushort, byte[]> tlvs)
    {
        foreach (var (tag, value) in tlvs)
        {
            if (WLoginSigDelegates.TryGetValue(tag, out var handler))
            {
                handler(value, _context);
            }
            else
            {
                _context.LogTrace(Tag, "Unknown TLV: {0:X}", tag);
            }
        }
    }

    public void Dispose()
    {
        _qrLifetime.Cancel();
        _captchaSource?.TrySetCanceled();
        _smsSource?.TrySetCanceled();

        foreach (var timer in _timers) timer.Value.Dispose();

        _client?.Dispose();
    }
}
