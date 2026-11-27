using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Logic;

namespace Lagrange.Core.Common.Interface;

public static class BotExt
{
    public static Task RefreshSession(this BotContext context, CancellationToken token = default) =>
        context.EventContext.GetLogic<WtExchangeLogic>().RefreshSession(token);
    public static Task<bool> Login(this BotContext context, long uin, string password, CancellationToken token = default) =>
        context.EventContext.GetLogic<WtExchangeLogic>().Login(uin, password, token);
    
    public static Task<bool> Login(this BotContext context, CancellationToken token = default) =>
        context.EventContext.GetLogic<WtExchangeLogic>().Login(0, null, token);

    /// <summary>Start Android SMS login without supplying the QQ password.</summary>
    public static Task<bool> LoginWithSms(this BotContext context, long uin, CancellationToken token = default) =>
        context.EventContext.GetLogic<WtExchangeLogic>().LoginWithSms(uin, token);

    /// <summary>Restore saved session tickets without falling back to password or QR login.</summary>
    public static Task<bool> LoginWithSession(this BotContext context, CancellationToken token = default) =>
        context.EventContext.GetLogic<WtExchangeLogic>().Login(0, null, token, sessionOnly: true);

    public static Task<bool> Logout(this BotContext context) =>
        context.EventContext.GetLogic<WtExchangeLogic>().Logout();
    
    public static Task<long> ResolveUinByQid(this BotContext context, string qid) =>
        context.EventContext.GetLogic<WtExchangeLogic>().ResolveUinByQid(qid);

    public static bool SubmitCaptcha(this BotContext context, string ticket, string randStr) =>
        context.EventContext.GetLogic<WtExchangeLogic>().SubmitCaptcha(ticket, randStr);

    public static bool SubmitSMSCode(this BotContext context, string code) =>
        context.EventContext.GetLogic<WtExchangeLogic>().SubmitSMSCode(code);

    public static ValueTask<BotSsoPacket> SendPacket(this BotContext context, BotSsoPacket packet, RequestType requestType = RequestType.D2Auth, EncryptType encryptType = EncryptType.EncryptD2Key)
        => context.EventContext.GetLogic<OperationLogic>().SendPacket(packet, requestType, encryptType);
}
