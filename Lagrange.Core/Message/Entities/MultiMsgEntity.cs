using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Message.Entities;

public class MultiMsgEntity(string? resId) : IMessageEntity
{
    public List<BotMessage> Messages { get; } = [];
    public string? Title { get; init; }
    public IReadOnlyList<string>? Preview { get; init; }
    public string? Summary { get; init; }
    public string? Prompt { get; init; }
    
    private Elem? _originalCard;

    public string? ResId { get; private set; } = resId;
    
    public MultiMsgEntity(List<BotMessage> messages) : this(default(string))
    {
        Messages = messages;
    }
    
    public MultiMsgEntity() : this(default(string)) { }

    internal MultiMsgEntity SnapshotWithoutMessages() =>
        Messages.Count == 0 || string.IsNullOrEmpty(ResId)
            ? this
            : new MultiMsgEntity(ResId)
            {
                Prompt = Prompt,
                _originalCard = _originalCard ?? ((IMessageEntity)this).Build()[0]
            };

    public async Task Preprocess(BotContext context, BotMessage message)
    {
        if (!string.IsNullOrEmpty(ResId)) return;

        var token = context.MessageOperationCancellation;
        var trace = Activity.Current?.TraceId.ToString() ?? "-";
        var started = Stopwatch.GetTimestamp();
        var images = new HashSet<ImageEntity>(ReferenceEqualityComparer.Instance);
        // Only the enclosing message has the real QQ conversation and recipient.
        foreach (var node in Messages)
        {
            foreach (var entity in node.Entities)
            {
                token.ThrowIfCancellationRequested();
                if (entity is ImageEntity image)
                {
                    images.Add(image);
                    continue;
                }
                await entity.Preprocess(context, message);
            }
        }

        var slots = context.HighwayContext.ForwardImageSlots;
        await Parallel.ForEachAsync(images,
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
            async (image, workerToken) =>
            {
                await slots.WaitAsync(workerToken).ConfigureAwait(false);
                try
                {
                    await context.RunMessageOperationAsync(async () =>
                    {
                        await image.Preprocess(context, message).ConfigureAwait(false);
                        return true;
                    }, workerToken).ConfigureAwait(false);
                }
                finally
                {
                    slots.Release();
                }
            }).ConfigureAwait(false);
        context.LogDebug(nameof(MultiMsgEntity), "trace={0} forward media ready nodes={1} images={2} elapsed_ms={3:F0}",
            trace, Messages.Count, images.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        var submitting = Stopwatch.GetTimestamp();
        var result = await context.EventContext.SendEvent<LongMsgSendEventResp>(
            new LongMsgSendEventReq(message.Receiver, Messages));
        if (string.IsNullOrWhiteSpace(result.ResId))
            throw new OperationException(-1, "QQ did not return a resource ID for the forwarded messages");
        ResId = result.ResId;
        context.LogDebug(nameof(MultiMsgEntity), "trace={0} QQ forward accepted elapsed_ms={1:F0}",
            trace, Stopwatch.GetElapsedTime(submitting).TotalMilliseconds);
    }

    public async Task Postprocess(BotContext context, BotMessage message)
    {
        if (string.IsNullOrEmpty(ResId)) return;

        bool isGroup = message.Contact is BotGroupMember;
        var result = await context.EventContext.SendEvent<LongMsgRecvEventResp>(new LongMsgRecvEventReq(isGroup, ResId));
        Messages.Clear();
        Messages.AddRange(result.Messages);
    }
    
    string IMessageEntity.ToPreviewString() => Prompt ?? "[聊天记录]";

    Elem[] IMessageEntity.Build()
    {
        if (_originalCard is { } card) return [card];
        if (string.IsNullOrEmpty(ResId)) return [];
        
        int count = Math.Clamp(Messages.Count, 0, 4);
        string guid = Guid.NewGuid().ToString();
        var extra = new JsonObject { { "filename", guid }, { "tsum", count } };
        var preview = Preview ?? Messages.Take(count)
            .Select(node => $"{node.Contact.Nickname}: {string.Join(' ', node.Entities.Select(entity => entity.ToPreviewString()))}");
        var news = new JsonArray(preview.Select(text => (JsonNode)new JsonObject { { "text", text } }).ToArray());
        var detail = new JsonObject
        {
            { "news", news },
            { "resid", ResId },
            { "source", Title ?? "聊天记录" },
            { "summary", Summary ?? $"查看{count}条转发消息" },
            { "uniseq", guid }
        };

        var lightApp = new LightApp
        {
            App = "com.tencent.multimsg",
            Config = new Config
            {
                Autosize = 1,
                Forward = 1,
                Round = 1,
                Type = "normal",
                Width = 300
            },
            Meta = new JsonObject { { "detail", detail } },
            Desc = "[聊天记录]",
            Extra = JsonHelper.Serialize(extra),
            Prompt = Prompt ?? "[聊天记录]",
            Ver = "0.0.0.5",
            View = "contact"
        };
        
        var data = JsonHelper.SerializeToUtf8Bytes(lightApp).Span;
        using var dest = new MemoryStream();
        dest.WriteByte(0x01);
        using var zlib = new ZLibStream(dest, CompressionLevel.Optimal, true);
        zlib.Write(data);
        zlib.Close();

        return [new Elem { LightAppElem = new LightAppElem { BytesData = dest.ToArray() } }];
    }

    IMessageEntity? IMessageEntity.Parse(List<Elem> elements, Elem target)
    {
        if (target.RichMsg is { ServiceId: 35 } richMsg)
        {
            using var source = new MemoryStream();
            using var dest = new MemoryStream();
            using var inflate = new DeflateStream(source, CompressionMode.Decompress);
            source.Write(richMsg.BytesTemplate1.Span[3..^4]);
            source.Seek(0, SeekOrigin.Begin);
            
            inflate.CopyTo(dest);
            dest.Seek(0, SeekOrigin.Begin);
            
            using var xmlReader = XmlReader.Create(dest);
            xmlReader.Read();
            
            var doc = new XmlDocument();
            doc.Load(xmlReader);
            return new MultiMsgEntity(doc["msg"]?.Attributes["m_resid"]?.Value ?? string.Empty) { _originalCard = target };
        }

        return null;
    }

    private static byte[] Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        foreach (byte t in data)
        {
            a = (a + t) % 65521;
            b = (b + a) % 65521;
        }
        return BitConverter.GetBytes((a << 16) | b);
    }
}
