using System.IO.Compression;
using Lagrange.Core.Common;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Services.Message;

[EventSubscribe<LongMsgRecvEventReq>(Protocols.All)]
[Service("trpc.group.long_msg_interface.MsgService.SsoRecvLongMsg")]
internal class LongMsgRecvService : BaseService<LongMsgRecvEventReq, LongMsgRecvEventResp>
{
    protected override ValueTask<ReadOnlyMemory<byte>> Build(LongMsgRecvEventReq input, BotContext context)
    {
        var packet = new LongMsgInterfaceReq
        {
            RecvReq = new LongMsgRecvReq
            {
                PeerInfo = new LongMsgPeerInfo { PeerUid = context.Keystore.Uid },
                ResId = input.ResId,
                MsgType = input.IsGroup ? 3u : 1u, // 4 for wpamsg, 5 for grpmsg temp
            },
            Attr = new LongMsgAttr
            {
                SubCmd = context.Config.Protocol.IsMobile() ? 3u : 2u, // 1 -> Android 2 -> NTPC 0 -> Undefined
                ClientType = context.Config.Protocol switch
                {
                    Protocols.Windows or Protocols.MacOs or Protocols.Linux => 1u,
                    Protocols.AndroidPhone or Protocols.Harmony => 2u,
                    // Protocols.IOS => 3u,
                    Protocols.IPad => 4u,
                    Protocols.AndroidPad => 5u,
                    _ => 0u
                },
                Platform = context.Config.Protocol switch
                {
                    Protocols.Windows => 3u,
                    Protocols.Linux => 6u,
                    Protocols.MacOs => 7u,
                    Protocols.IPad => 8u,
                    Protocols.AndroidPad or Protocols.AndroidPhone or Protocols.Harmony => 9u,
                    _ => 0u
                },
                ProxyType = 0
            }
        };

        return ValueTask.FromResult(ProtoHelper.Serialize(packet));
    }

    protected override async ValueTask<LongMsgRecvEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var rsp = ProtoHelper.Deserialize<LongMsgInterfaceRsp>(input.Span);
        await using var src = new MemoryStream(rsp.RecvRsp.Payload);
        await using var dest = new MemoryStream();
        await using var gzip = new GZipStream(src, CompressionMode.Decompress);
        await gzip.CopyToAsync(dest, context.MessageOperationCancellation);

        var content = ProtoHelper.Deserialize<PbMultiMsgTransmit>(dest.GetBuffer().AsSpan(0, checked((int)dest.Length)));

        var items = new Dictionary<string, List<CommonMessage>>();
        foreach (var item in content.Items ?? [])
        {
            if (string.IsNullOrEmpty(item.FileName) || item.Buffer?.Msg is not { } messages) continue;
            items[item.FileName] = messages;
        }

        if (content.Messages is { Count: > 0 }) items.TryAdd("MultiMsg", content.Messages);
        return new LongMsgRecvEventResp(items);
    }
}
