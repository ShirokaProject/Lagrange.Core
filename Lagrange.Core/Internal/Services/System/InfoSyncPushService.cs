using Lagrange.Core.Common;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Services;
using Lagrange.Proto.Nodes;

namespace Lagrange.Core.Internal.Services.System;

[EventSubscribe<InfoSyncPushEvent>(Protocols.All)]
[Service("trpc.msg.register_proxy.RegisterProxy.InfoSyncPush")]
internal class InfoSyncPushService : BaseService<InfoSyncPushEvent, InfoSyncPushEvent>
{
    protected override ValueTask<InfoSyncPushEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        // This event carries no notification data. Validate the envelope without
        // decoding nested notifications that the service does not consume.
        _ = ProtoObject.Parse(input.Span);

        return ValueTask.FromResult(new InfoSyncPushEvent());
    }
}
