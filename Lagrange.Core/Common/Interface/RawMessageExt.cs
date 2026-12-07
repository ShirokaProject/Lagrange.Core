using Lagrange.Core.Internal.Logic;

namespace Lagrange.Core.Common.Interface;

public static class RawMessageExt
{
    /// <summary>Fetch exact NT Msg bytes from history without converting or enriching message entities.</summary>
    public static Task<ReadOnlyMemory<byte>?> GetRawMessage(this BotContext context, long peerUin, ulong sequence, bool group) =>
        context.EventContext.GetLogic<MessagingLogic>().GetRawMessage(peerUin, sequence, group);
}
