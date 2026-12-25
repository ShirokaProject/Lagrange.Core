using System.Text;
using Lagrange.Core.Common;
using Lagrange.Core.Internal.Packets.Login;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Cryptography;
using Lagrange.Proto;

namespace Lagrange.Core.Internal.Services.Login;

internal static class NTLoginCommon
{
    private const string Tag = nameof(NTLoginCommon);
    
    public static ReadOnlyMemory<byte> Encode<T>(BotContext context, T body) where T : IProtoSerializable<T>
    {
        if (context.Keystore.State.KeyExchangeSession is not { } session)
        {
            context.LogError(Tag, "Key exchange session is not initialized.");
            throw new InvalidOperationException("Key exchange session is not initialized.");
        }

        var login = BuildCommon(context, body);
        var forward = new NTLoginForwardRequest
        {
            SessionTicket = session.SessionTicket,
            Buffer = AesGcmProvider.Encrypt(ProtoHelper.Serialize(login).Span, session.SessionKey),
            Type = 1
        };

        return ProtoHelper.Serialize(forward);
    }
    
    public static ReadOnlyMemory<byte> EncodeAndroid<T>(BotContext context, T body) where T : IProtoSerializable<T>
    {
        if (context.Keystore.State.KeyExchangeSession is not { } session)
        {
            context.LogError(Tag, "Key exchange session is not initialized.");
            throw new InvalidOperationException("Key exchange session is not initialized.");
        }

        var login = new NTLoginAndroidCommon
        {
            Common = BuildCommon(context, body),
            Ext = new NTLoginAndroidExt { Field1 = 0, Uin = context.Keystore.Uin.ToString() }
        };
        var forward = new NTLoginForwardRequest
        {
            SessionTicket = session.SessionTicket,
            Type = 1,
            SecBuffer = AesGcmProvider.Encrypt(ProtoHelper.Serialize(login).Span, session.SessionKey),
        };

        return ProtoHelper.Serialize(forward);
    }

    public static NTLoginRetCode Decode<T>(BotContext context, ReadOnlyMemory<byte> payload, out NTLoginErrorInfo? info, out T resp) where T : IProtoSerializable<T>
    {
        if (context.Keystore.State.KeyExchangeSession is not { } session)
        {
            context.LogError(Tag, "Key exchange session is not initialized.");
            throw new InvalidOperationException("Key exchange session is not initialized.");
        }
        
        var forward = ProtoHelper.Deserialize<NTLoginForwardRequest>(payload.Span);
        var buffer = AesGcmProvider.Decrypt(forward.Buffer, session.SessionKey);

        var login = ProtoHelper.Deserialize<Packets.Login.NTLoginCommon>(buffer);
        if (login.Head.Cookie is { CookieContent.Length: > 0 }) context.Keystore.State.Cookie = login.Head.Cookie.CookieContent;
        if (login.Head.ErrorInfo is { ErrCode: not 0 })
        {
            info = login.Head.ErrorInfo;
            resp = login.Body.IsEmpty ? default! : ProtoHelper.Deserialize<T>(login.Body.Span);
            return (NTLoginRetCode)login.Head.ErrorInfo.ErrCode;
        }

        info = null;
        resp = login.Body.IsEmpty ? default! : ProtoHelper.Deserialize<T>(login.Body.Span);
        return NTLoginRetCode.LOGIN_SUCCESS;
    }
    
    public static NTLoginRetCode DecodeAndroid<T>(BotContext context, ReadOnlyMemory<byte> payload, out NTLoginHead? head, out T resp) where T : IProtoSerializable<T>
    {
        if (context.Keystore.State.KeyExchangeSession is not { } session)
        {
            context.LogError(Tag, "Key exchange session is not initialized.");
            throw new InvalidOperationException("Key exchange session is not initialized.");
        }
        
        var forward = ProtoHelper.Deserialize<NTLoginForwardRequest>(payload.Span);
        var buffer = AesGcmProvider.Decrypt(forward.SecBuffer, session.SessionKey);
        var login = ProtoHelper.Deserialize<NTLoginAndroidCommon>(buffer).Common;

        if (login.Head.Cookie != null) context.Keystore.State.Cookie = login.Head.Cookie.CookieContent;
        
        if (login.Head.ErrorInfo.ErrCode != 0)
        {
            head = login.Head;
            resp = ProtoHelper.Deserialize<T>(login.Body.Span);
            return (NTLoginRetCode)login.Head.ErrorInfo.ErrCode;
        }

        head = null;
        resp = ProtoHelper.Deserialize<T>(login.Body.Span);
        return NTLoginRetCode.LOGIN_SUCCESS;
    }
    
    private static Packets.Login.NTLoginCommon BuildCommon<T>(BotContext context, T body) where T : IProtoSerializable<T> => new()
    {
        Head = new NTLoginHead
        {
            UserInfo = new NTLoginUserInfo { Account = context.Keystore.Uin.ToString() },
            ClientInfo = new NTLoginClientInfo
            {
                DeviceType = context.Config.Protocol switch
                {
                    Protocols.IPad => context.AppInfo.DeviceModel ?? "iPad13,16",
                    Protocols.Harmony => context.AppInfo.DeviceModel ?? "ALN-AL00",
                    _ => context.AppInfo.Os
                },
                DeviceName = context.Keystore.DeviceName,
                Platform = context.Config.Protocol switch
                {
                    Protocols.Windows => NTLoginPlatform.PLATFORM_WINDOWS,
                    Protocols.MacOs => NTLoginPlatform.PLATFORM_MAC,
                    Protocols.Linux => NTLoginPlatform.PLATFORM_LINUX,
                    Protocols.AndroidPad or Protocols.AndroidPhone => NTLoginPlatform.PLATFORM_ANDROID,
                    // NTLoginWrapper.loginConfig uses the native iOS platform enum (1) on QQ iPad 9.3.86.
                    Protocols.IPad => NTLoginPlatform.PLATFORM_IOS,
                    Protocols.Harmony => NTLoginPlatform.PLATFORM_HARMONY,
                    _ => NTLoginPlatform.PLATFORM_UNKNOWN
                },
                Guid = context.Keystore.Guid
            },
            AppInfo = new NTLoginAppInfo
            {
                Version = context.Config.Protocol is Protocols.IPad or Protocols.Harmony
                    ? context.AppInfo.PtVersion
                    : context.AppInfo.Kernel,
                AppId = context.AppInfo.AppId,
                AppName = context.AppInfo.PackageName,
                Qua = context.AppInfo.Qua,
            },
            SdkInfo = new NTLoginSdkInfo { Version = 1 },
            Cookie = context.Keystore.State.Cookie is { } cookie ? new NTLoginCookie { CookieContent = cookie } : new NTLoginCookie(),
        },
        Body = ProtoHelper.Serialize(body)
    };
    
    public static void SaveTicket(BotContext context, NTLoginTickets tickets)
    {
        var sigs = context.Keystore.WLoginSigs;
        
        sigs.A1 = tickets.A1;
        sigs.A2 = tickets.A2;
        sigs.D2 = tickets.D2;
        sigs.D2Key = tickets.D2Key;
    }

    public static void SaveAccountInfo(BotContext context, NTLoginAccoutInfo? account)
    {
        if (account is null) return;
        if (!string.IsNullOrEmpty(account.Uid))
            context.Keystore.Uid = account.Uid;
        if (account.UserProfile?.NickName is { Length: > 0 } nickBytes)
        {
            var nickname = Encoding.UTF8.GetString(nickBytes);
            if (!string.IsNullOrWhiteSpace(nickname))
            {
                var existing = context.Keystore.BotInfo;
                context.Keystore.BotInfo = new BotInfo(existing?.Age ?? 0, existing?.Gender ?? 0, nickname);
            }
        }
    }
}