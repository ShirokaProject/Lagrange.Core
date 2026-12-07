using System.Text.Json;
using System.Web;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;

namespace Lagrange.Core.Internal.Logic.Processors;

[MsgPushProcessor(MsgType.GroupMessage)]
[MsgPushProcessor(MsgType.PrivateMessage)]
[MsgPushProcessor((MsgType)208)]
[MsgPushProcessor((MsgType)529)]
[MsgPushProcessor(MsgType.TempMessage)]
internal class RichTextMsgProcessor : MsgPushProcessorBase
{
    internal override async ValueTask<bool> Handle(BotContext context, MsgType msgType, int subType, PushMessageEvent msgEvt, ReadOnlyMemory<byte>? content)
    {
        var message = await context.EventContext.GetLogic<MessagingLogic>().ParsePushAsync(msgEvt.MsgPush.CommonMessage);

        if (message.Entities.Count > 0 && message.Entities[0] is LightAppEntity app) TryHandleLightApp(context, message, app);

        context.EventInvoker.PostEvent(new BotMessageEvent(message, msgEvt.Raw));
        return true;
    }

    private bool TryHandleLightApp(BotContext context, BotMessage message, LightAppEntity app)
    {
        if ((app.AppName == "com.tencent.qun.invite" || app.AppName == "com.tencent.tuwen.lua") && TryHandleQunInvite(context, message, app)) return true;

        return false;
    }

    private bool TryHandleQunInvite(BotContext context, BotMessage message, LightAppEntity app)
    {
        using var document = JsonDocument.Parse(app.Payload);
        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object) return false;

        string? bizsrc = root.TryGetProperty("bizsrc", out var source) && source.ValueKind == JsonValueKind.String
            ? source.GetString()
            : null;
        if (app.AppName == "com.tencent.qun.invite" && bizsrc != "qun.invite") return false;

        if (!root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
            !meta.TryGetProperty("news", out var news) || news.ValueKind != JsonValueKind.Object ||
            !news.TryGetProperty("jumpUrl", out var url) || url.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)) return false;

        // tuwen.lua also carries ordinary shares, including music cards.
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (!uint.TryParse(query["groupcode"], out var uin) || uin == 0 ||
            !ulong.TryParse(query["msgseq"], out var sequence)) return false;

        context.EventInvoker.PostEvent(new BotGroupInviteNotificationEvent(new BotGroupInviteNotification(
            uin,
            sequence,
            context.BotUin,
            context.CacheContext.ResolveCachedUid(context.BotUin) ?? string.Empty,
            BotGroupNotificationState.Wait,
            null,
            null,
            message.Contact.Uin,
            message.Contact.Uid,
            false
        )));

        return true;
    }
}
