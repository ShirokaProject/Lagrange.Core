namespace Lagrange.Core.Events.EventArgs;

/// <summary>Additional server notices, retaining their original protobuf content.</summary>
public sealed class BotExtendedNoticeEvent(int type, int subType, long sender, byte[] content) : EventBase
{
    public int Type { get; } = type;
    public int SubType { get; } = subType;
    public long Sender { get; } = sender;
    public byte[] Content { get; } = content;
    public override string ToEventMessage() => $"Extended notice {Type}/{SubType}";
}
