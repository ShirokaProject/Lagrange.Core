using Lagrange.Core.Events;
using Lagrange.Core.Internal.Packets.Message;

namespace Lagrange.Core.Internal.Events.Message;

internal class LongMsgRecvEventReq(bool isGroup, string resId) : ProtocolEvent
{
    public bool IsGroup { get; } = isGroup;

    public string ResId { get; } = resId;
}

internal class LongMsgRecvEventResp(Dictionary<string, List<CommonMessage>> items) : ProtocolEvent
{
    public IReadOnlyDictionary<string, List<CommonMessage>> Items { get; } = items;
}
