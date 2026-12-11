using System.Text.Json;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Logic.Processors;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Internal.Packets.Notify;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Binary;

namespace Lagrange.Core.Test.Logic;

public class PushMessageProcessorTest
{
    [TestCase("72070A055469746C65", true)]
    [TestCase("180272070A055469746C65", false)]
    [TestCase("7207", false)]
    [TestCase("1001", false)]
    public void TextElementPreservesUrlWithLinkPreview(string reserveHex, bool expected)
    {
        const string url = "https://www.bilibili.com/opus/1042049071356837893";
        var element = new Elem { Text = new Text { TextMsg = url, PbReserve = Convert.FromHexString(reserveHex) } };

        var parsed = ((IMessageEntity)new TextEntity()).Parse([element], element);

        Assert.That((parsed as TextEntity)?.Text, Is.EqualTo(expected ? url : null));
    }

    [Test]
    public async Task MusicShareRemainsAMessage()
    {
        const string payload = """
            {"app":"com.tencent.tuwen.lua","bizsrc":"qqconnect.sdkshare","meta":{"news":{"title":"Come Back To Me","tag":"网易云音乐","jumpUrl":"https://y.music.163.com/m/song?id=1361336636"}}}
            """;
        using var bot = BotFactory.Create(new BotConfig());

        var received = await DeliverCardAsync(bot, payload);

        AssertCardPreserved(received, payload);
    }

    [TestCase("""{"app":"com.tencent.tuwen.lua"}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":null}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":[]}}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":{"jumpUrl":null}}}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":{"jumpUrl":123}}}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":{"jumpUrl":"relative-url"}}}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":{"jumpUrl":"https://qm.qq.com/?groupcode=100"}}}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":{"jumpUrl":"https://qm.qq.com/?groupcode=invalid&msgseq=42"}}}""")]
    [TestCase("""{"app":"com.tencent.tuwen.lua","meta":{"news":{"jumpUrl":"https://qm.qq.com/?groupcode=100&msgseq=18446744073709551616"}}}""")]
    [TestCase("""{"app":"com.tencent.qun.invite","bizsrc":"other","meta":{"news":{"jumpUrl":"https://qm.qq.com/?groupcode=100&msgseq=42"}}}""")]
    public async Task IncompleteInviteCardRemainsAMessage(string payload)
    {
        using var bot = BotFactory.Create(new BotConfig());

        var received = await DeliverCardAsync(bot, payload);

        AssertCardPreserved(received, payload);
    }

    [TestCase("com.tencent.qun.invite", "qun.invite")]
    [TestCase("com.tencent.tuwen.lua", "qqconnect.sdkshare")]
    public async Task ValidInviteStillPublishesNotification(string app, string source)
    {
        var payload = JsonSerializer.Serialize(new
        {
            app, bizsrc = source,
            meta = new { news = new { jumpUrl = "https://qm.qq.com/?groupcode=795874649&msgseq=7716552070747634163" } }
        });
        using var bot = BotFactory.Create(new BotConfig());
        bot.Keystore.Uin = 999;
        var invited = new TaskCompletionSource<BotGroupInviteNotificationEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        bot.EventInvoker.RegisterEvent<BotGroupInviteNotificationEvent>((_, e) => { invited.TrySetResult(e); });

        var received = await DeliverCardAsync(bot, payload);
        var notification = (await invited.Task.WaitAsync(TimeSpan.FromSeconds(5))).Notification;

        Assert.Multiple(() =>
        {
            Assert.That(notification.GroupUin, Is.EqualTo(795874649));
            Assert.That(notification.Sequence, Is.EqualTo(7716552070747634163UL));
            Assert.That(notification.TargetUin, Is.EqualTo(999));
            Assert.That(notification.InviterUin, Is.EqualTo(123));
            Assert.That(notification.InviterUid, Is.EqualTo("sender"));
        });
        AssertCardPreserved(received, payload);
    }

    [TestCase("missing-tip")]
    [TestCase("other-business")]
    [TestCase("missing-params")]
    [TestCase("missing-target")]
    [TestCase("invalid-operator")]
    [TestCase("overflow-target")]
    public async Task IncompleteOrUnrelatedNudgeIsIgnored(string scenario)
    {
        using var bot = BotFactory.Create(new BotConfig());
        var tip = scenario switch
        {
            "missing-tip" => null,
            "other-business" => new GeneralGrayTipInfo { BusiType = 13 },
            "missing-params" => new GeneralGrayTipInfo { BusiType = 12 },
            "missing-target" => new GeneralGrayTipInfo { BusiType = 12, MsgTemplParam = [Param("uin_str1", "123")] },
            "invalid-operator" => new GeneralGrayTipInfo
                { BusiType = 12, MsgTemplParam = [Param("uin_str1", "invalid"), Param("uin_str2", "456")] },
            "overflow-target" => new GeneralGrayTipInfo
                { BusiType = 12, MsgTemplParam = [Param("uin_str1", "123"), Param("uin_str2", "9223372036854775808")] },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var handled = await new GroupNudgeProcessor().Handle(bot, MsgType.Event0x2DC, 20,
            new PushMessageEvent(new MsgPush(), ReadOnlyMemory<byte>.Empty), BuildNudge(tip));

        Assert.That(handled, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ValidNudgePreservesParticipantsAndOptionalText(bool fullTemplate)
    {
        using var bot = BotFactory.Create(new BotConfig());
        var received = new TaskCompletionSource<BotGroupNudgeEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        bot.EventInvoker.RegisterEvent<BotGroupNudgeEvent>((_, e) => { received.TrySetResult(e); });
        var parameters = new List<TemplParam>
        {
            Param("uin_str1", "123"), Param("uin_str2", "456"), Param("alt_str1", "戳了戳")
        };
        if (fullTemplate)
            parameters.AddRange([Param("action_str", "old action"), Param("action_str", "拍了拍"),
                Param("action_img_url", "https://example.test/poke.png"), Param("suffix_str", "的肩膀")]);

        var handled = await new GroupNudgeProcessor().Handle(bot, MsgType.Event0x2DC, 20,
            new PushMessageEvent(new MsgPush(), ReadOnlyMemory<byte>.Empty),
            BuildNudge(new GeneralGrayTipInfo { BusiType = 12, MsgTemplParam = parameters }));
        var nudge = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.True);
            Assert.That(nudge.GroupUin, Is.EqualTo(795874649));
            Assert.That(nudge.OperatorUin, Is.EqualTo(123));
            Assert.That(nudge.TargetUin, Is.EqualTo(456));
            Assert.That(nudge.Action, Is.EqualTo(fullTemplate ? "拍了拍" : "戳了戳"));
            Assert.That(nudge.ActionImageUrl, Is.EqualTo(fullTemplate ? "https://example.test/poke.png" : string.Empty));
            Assert.That(nudge.Suffix, Is.EqualTo(fullTemplate ? "的肩膀" : string.Empty));
        });
    }

    private static async Task<BotMessageEvent> DeliverCardAsync(BotContext bot, string payload)
    {
        var received = new TaskCompletionSource<BotMessageEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        bot.EventInvoker.RegisterEvent<BotMessageEvent>((_, e) => { received.TrySetResult(e); });
        var message = new CommonMessage
        {
            RoutingHead = new RoutingHead { FromUin = 123, FromUid = "sender", ToUin = 999, ToUid = "receiver" },
            ContentHead = new ContentHead { Type = 166, Sequence = 42, Time = 1796649786 },
            MessageBody = new MessageBody
            {
                RichText = new RichText
                {
                    Elems = [.. ((IMessageEntity)new LightAppEntity(payload)).Build()!,
                        .. ((IMessageEntity)new TextEntity("adjacent text")).Build()!]
                }
            }
        };
        var handled = await new RichTextMsgProcessor().Handle(bot, MsgType.PrivateMessage, 0,
            new PushMessageEvent(new MsgPush { CommonMessage = message }, new byte[] { 1, 2, 3 }), null);
        Assert.That(handled, Is.True);
        return await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static void AssertCardPreserved(BotMessageEvent received, string payload)
    {
        Assert.Multiple(() =>
        {
            Assert.That(received.Message.Entities.OfType<LightAppEntity>().Single().Payload, Is.EqualTo(payload));
            Assert.That(received.Message.Entities.OfType<TextEntity>().Single().Text, Is.EqualTo("adjacent text"));
            Assert.That(received.Message.Contact.Uin, Is.EqualTo(123));
            Assert.That(received.Message.Sequence, Is.EqualTo(42));
            Assert.That(received.RawMessage.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
        });
    }

    private static TemplParam Param(string name, string value) => new() { Name = name, Value = value };

    private static byte[] BuildNudge(GeneralGrayTipInfo? tip)
    {
        var body = ProtoHelper.Serialize(new NotifyMessageBody { SubType = 19, GeneralGrayTip = tip! });
        using var packet = new BinaryPacket();
        packet.Write(795874649);
        packet.Write<byte>(0);
        packet.Write(body.Span, Prefix.Int16 | Prefix.LengthOnly);
        return packet.ToArray();
    }
}
