using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Packets.Notify;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Binary;

namespace Lagrange.Core.Internal.Logic.Processors;

[MsgPushProcessor(MsgType.Event0x2DC, 20, true)] // GroupGreyTipNotice20
internal class GroupNudgeProcessor : MsgPushProcessorBase
{
    internal override ValueTask<bool> Handle(BotContext context, MsgType msgType, int subType, PushMessageEvent msgEvt, ReadOnlyMemory<byte>? content)
    {
        var packet = new BinaryPacket(content!.Value.Span);
        long groupUin = packet.Read<int>(); // group uin
        _ = packet.Read<byte>(); // unknown byte
        var proto = packet.ReadBytes(Prefix.Int16 | Prefix.LengthOnly);
        var greyTip = ProtoHelper.Deserialize<NotifyMessageBody>(proto);

        if (greyTip.SubType != 19 || // GroupNudgeNotice
            greyTip.GeneralGrayTip is not { BusiType: 12, MsgTemplParam: { } templateParams })
            return ValueTask.FromResult(false);

        var @params = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in templateParams)
        {
            if (parameter is { Name: { } name, Value: { } value }) @params[name] = value;
        }

        if (!@params.TryGetValue("uin_str1", out var operatorValue) || !long.TryParse(operatorValue, out var operatorUin) ||
            !@params.TryGetValue("uin_str2", out var targetValue) || !long.TryParse(targetValue, out var targetUin))
            return ValueTask.FromResult(false);

        context.EventInvoker.PostEvent(new BotGroupNudgeEvent(
            groupUin,
            operatorUin,
            @params.GetValueOrDefault("action_str") ?? @params.GetValueOrDefault("alt_str1") ?? string.Empty,
            @params.GetValueOrDefault("action_img_url") ?? string.Empty,
            targetUin,
            @params.GetValueOrDefault("suffix_str") ?? string.Empty
        ));
        return ValueTask.FromResult(true);
    }
}
