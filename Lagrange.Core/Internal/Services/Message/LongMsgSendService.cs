using System.IO.Compression;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Services.Message;

[EventSubscribe<LongMsgSendEventReq>(Protocols.All)]
[Service("trpc.group.long_msg_interface.MsgService.SsoSendLongMsg")]
internal class LongMsgSendService : BaseService<LongMsgSendEventReq, LongMsgSendEventResp>
{
    protected override async ValueTask<ReadOnlyMemory<byte>> Build(LongMsgSendEventReq input, BotContext context)
    {
        var logic = context.EventContext.GetLogic<MessagingLogic>();

        var items = new List<PbMultiMsgItem>
        {
            new()
            {
                FileName = "MultiMsg",
                Buffer = new PbMultiMsgNew { Msg = await BuildAll(input.Messages) }
            }
        };
        foreach (var (fileName, messages) in input.Nested)
        {
            items.Add(new PbMultiMsgItem
            {
                FileName = fileName,
                Buffer = new PbMultiMsgNew { Msg = await BuildAll(messages) }
            });
        }

        var content = new PbMultiMsgTransmit { Items = items };
        await using var dest = new MemoryStream();
        await using (var gzip = new GZipStream(dest, CompressionMode.Compress, leaveOpen: true))
            gzip.Write(ProtoHelper.Serialize(content).Span);
        var longMsg = new LongMsgInterfaceReq
        {
            SendReq = new LongMsgSendReq
            {
                MsgType = input.Receiver is not BotGroup ? 1u : 3u, // 4 for wpamsg, 5 for grpmsg temp
                PeerInfo = new LongMsgPeerInfo { PeerUid = input.Receiver.Uid },
                GroupUin = input.Receiver is BotGroup group ? group.Uin : 0,
                Payload = dest.GetBuffer().AsMemory(0, checked((int)dest.Length))
            },
            Attr = new LongMsgAttr
            {
                SubCmd = context.Config.Protocol.IsMobile() ? 3u : 4u, // 1 -> Android 2 -> NTPC 0 -> Undefined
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

        return ProtoHelper.Serialize(longMsg);

        async ValueTask<List<CommonMessage>> BuildAll(List<BotMessage> messages)
        {
            var result = new List<CommonMessage>(messages.Count);
            foreach (var message in messages)
            {
                context.MessageOperationCancellation.ThrowIfCancellationRequested();
                result.Add(await logic.BuildFake(message));
            }
            return result;
        }
    }

    protected override ValueTask<LongMsgSendEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var rsp = ProtoHelper.Deserialize<LongMsgInterfaceRsp>(input.Span);
        return ValueTask.FromResult(new LongMsgSendEventResp(rsp.SendRsp.ResId));
    }
}
