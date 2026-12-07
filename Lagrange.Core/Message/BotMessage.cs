using Lagrange.Core.Common.Entity;
using Lagrange.Core.Message.Entities;

namespace Lagrange.Core.Message;

public partial class BotMessage
{
    internal BotMessage(BotContact contact, BotContact receiver, long time)
    {
        Contact = contact;
        Receiver = receiver;
        Time = time;
    }

    internal BotMessage(MessageChain chain, BotContact contact, BotContact receiver, long time)
    {
        Entities = chain;
        Contact = contact;
        Receiver = receiver;
        Time = time;
    }

    public BotContact Contact { get; }

    public BotContact Receiver { get; }

    public MessageType Type => Contact switch
    {
        BotGroupMember _ => MessageType.Group,
        BotFriend _ => MessageType.Private,
        BotStranger _ => MessageType.Temp,
        _ => throw new ArgumentOutOfRangeException(nameof(Contact))
    };

    public long Time { get; set; }

    public MessageChain Entities { get; } = [];

    internal ulong MessageId { get; set; }

    internal uint Random { get; init; }

    public ulong Sequence { get; set; }

    /// <summary>Exact received CommonMessage/NT Msg bytes; empty for locally constructed messages.</summary>
    public ReadOnlyMemory<byte> RawData { get; internal set; }

    public ulong ClientSequence { get; init; } = (ulong)new Random().NextInt64(10000, 99999);

    /// <summary>Retains message identity and reusable protocol metadata for recent-message caches.</summary>
    public BotMessage CreateCacheSnapshot()
    {
        MessageChain? snapshot = null;
        for (var index = 0; index < Entities.Count; index++)
        {
            var entity = Entities[index];
            var cached = entity switch
            {
                RichMediaEntityBase media => media.SnapshotWithoutSource(),
                MultiMsgEntity forward => forward.SnapshotWithoutMessages(),
                _ => entity
            };
            if (ReferenceEquals(cached, entity)) continue;
            snapshot ??= [.. Entities];
            snapshot[index] = cached;
        }

        return snapshot is null ? this : new BotMessage(snapshot, Contact, Receiver, Time)
        {
            MessageId = MessageId,
            Random = Random,
            Sequence = Sequence,
            RawData = RawData,
            ClientSequence = ClientSequence
        };
    }
}
