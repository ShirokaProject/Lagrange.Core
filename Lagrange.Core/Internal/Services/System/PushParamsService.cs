using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Services.System;

[EventSubscribe<PushParamsEvent>(Protocols.All)]
[Service("trpc.msg.register_proxy.RegisterProxy.PushParams")]
internal class PushParamsService : BaseService<PushParamsEvent, PushParamsEvent>
{
    protected override ValueTask<PushParamsEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var @params = ProtoHelper.Deserialize<PushParams>(input.Span);
        // QQ can include explanatory text alongside an otherwise valid device list.
        if (@params.OnlineDevices.Count > 0 || string.IsNullOrEmpty(@params.ErrMsg))
            context.SetOnlineDevices(Array.AsReadOnly(@params.OnlineDevices
                .Select(device => new BotOnlineDevice(device.InstId, device.DeviceName, device.PlatType)).ToArray()));

        return ValueTask.FromResult(new PushParamsEvent());
    }
}