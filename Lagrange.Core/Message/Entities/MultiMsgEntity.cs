using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Logic;
using System.Text;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Message.Entities;

public class MultiMsgEntity(string? resId, string? fileName = null) : IMessageEntity
{
    private string? _uniSeq;

    public List<BotMessage> Messages { get; } = [];
    public string? Title { get; init; }
    public IReadOnlyList<string>? Preview { get; init; }
    public string? Summary { get; init; }
    public string? Prompt { get; init; }
    
    private Elem? _originalCard;

    public string? ResId { get; private set; } = resId;

    internal string? FileName { get; private set; } = fileName;

    internal string UniSeq => _uniSeq ??= FileName ?? Guid.NewGuid().ToString("D");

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
        var visited = new HashSet<MultiMsgEntity>(ReferenceEqualityComparer.Instance) { this };
        var pending = new Stack<MultiMsgEntity>();
        pending.Push(this);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            foreach (var msg in node.Messages)
            {
                foreach (var entity in msg.Entities)
                {
                    token.ThrowIfCancellationRequested();
                    switch (entity)
                    {
                        case MultiMsgEntity child when string.IsNullOrEmpty(child.ResId):
                            if (visited.Add(child)) pending.Push(child);
                            break;
                        case MultiMsgEntity:
                            break;
                        case ImageEntity image:
                            images.Add(image);
                            break;
                        default:
                            // Only the enclosing message has the real QQ conversation and recipient.
                            await entity.Preprocess(context, message);
                            break;
                    }
                }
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
        await UploadTreeAsync(async (messages, nested) =>
        {
            var result = await context.EventContext.SendEvent<LongMsgSendEventResp>(
                new LongMsgSendEventReq(message.Receiver, messages, nested));
            return result.ResId;
        }, token).ConfigureAwait(false);
        context.LogDebug(nameof(MultiMsgEntity), "trace={0} QQ forward accepted elapsed_ms={1:F0}",
            trace, Stopwatch.GetElapsedTime(submitting).TotalMilliseconds);
    }

    internal async Task UploadTreeAsync(
        Func<List<BotMessage>, IReadOnlyDictionary<string, List<BotMessage>>, Task<string>> upload,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(ResId)) return;

        // QQ indexes every descendant by filename in the same transmit package.
        var nested = new Dictionary<string, List<BotMessage>>(StringComparer.Ordinal);
        var pending = new Stack<(MultiMsgEntity Entity, bool Expanded)>();
        var visiting = new HashSet<MultiMsgEntity>(ReferenceEqualityComparer.Instance);
        pending.Push((this, false));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (node, expanded) = pending.Pop();
            if (!string.IsNullOrEmpty(node.ResId)) continue;
            if (expanded)
            {
                visiting.Remove(node);
                if (node != this) nested.Add(node.UniSeq, node.Messages);
                continue;
            }
            if (!visiting.Add(node))
                throw new InvalidOperationException("Forwarded messages contain a circular reference.");
            if (node != this)
            {
                node.FileName ??= node.UniSeq;
                if (nested.TryGetValue(node.FileName, out var existing))
                {
                    if (!ReferenceEquals(existing, node.Messages))
                        throw new InvalidOperationException("Duplicate nested forward filename.");
                    visiting.Remove(node);
                    continue;
                }
            }
            pending.Push((node, true));
            foreach (var child in node.Messages.SelectMany(message => message.Entities).OfType<MultiMsgEntity>())
                pending.Push((child, false));
        }
        var id = await upload(Messages, nested).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(id))
            throw new OperationException(-1, "QQ did not return a resource ID for the forwarded messages");
        ResId = id;
    }

    private string? _alternateFileName;

    internal void ResolveNestedId(string outer, IReadOnlyDictionary<string, List<CommonMessage>> items)
    {
        if (!string.IsNullOrEmpty(ResId)) return;
        if (string.IsNullOrEmpty(FileName) || !items.ContainsKey(FileName)) FileName = _alternateFileName;
        if (!string.IsNullOrEmpty(FileName) && items.ContainsKey(FileName)) ResId = $"{outer}:{FileName}";
    }

    public async Task Postprocess(BotContext context, BotMessage message)
    {
        if (string.IsNullOrEmpty(ResId)) return;

        bool isGroup = message.Contact is BotGroupMember;

        var messages = await context.EventContext.GetLogic<MessagingLogic>().ReadForwardAsync(ResId, isGroup);
        Messages.Clear();
        Messages.AddRange(messages);
    }
    
    string IMessageEntity.ToPreviewString() => Prompt ?? "[聊天记录]";

    Elem[] IMessageEntity.Build()
    {
        if (_originalCard is { } card) return [card];
        if (string.IsNullOrEmpty(ResId) && string.IsNullOrEmpty(FileName)) return [];
        
        int count = Math.Clamp(Messages.Count, 0, 4);
        var extra = new JsonObject { { "filename", UniSeq }, { "tsum", Messages.Count } };
        var preview = Preview ?? Messages.Take(count)
            .Select(node => $"{node.Contact.Nickname}: {string.Join(' ', node.Entities.Select(entity => entity.ToPreviewString()))}");
        var news = new JsonArray(preview.Select(text => (JsonNode)new JsonObject { { "text", text } }).ToArray());
        var detail = new JsonObject
        {
            { "news", news },
            { "resid", ResId ?? string.Empty },
            { "source", Title ?? "聊天记录" },
            { "summary", Summary ?? $"查看{Messages.Count}条转发消息" },
            { "uniseq", UniSeq }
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
        if (target.RichMsg is not { ServiceId: 35 } richMsg) return null;

        using var source = new MemoryStream();
        using var inflate = new DeflateStream(source, CompressionMode.Decompress);
        using var dest = new MemoryStream();
        source.Write(richMsg.BytesTemplate1.Span[3..^4]);
        source.Seek(0, SeekOrigin.Begin);
        inflate.CopyTo(dest);

        dest.Seek(0, SeekOrigin.Begin);
        using var xmlReader = XmlReader.Create(dest);
        xmlReader.Read();
        var doc = new XmlDocument();
        doc.Load(xmlReader);

        string? resId = doc["msg"]?.Attributes["m_resid"]?.Value;
        string? fileName = doc["msg"]?.Attributes["m_fileName"]?.Value;
        if (string.IsNullOrEmpty(resId) && !richMsg.BytesMsgResid.IsEmpty)
            resId = Encoding.UTF8.GetString(richMsg.BytesMsgResid.Span);
        var titles = doc.SelectNodes("/msg/item/title")!.Cast<XmlNode>().Select(n => n.InnerText).ToArray();
        return new MultiMsgEntity(resId, fileName)
        {
            _originalCard = target, Title = titles.FirstOrDefault(), Preview = titles.Skip(1).ToArray(),
            Summary = doc.SelectSingleNode("/msg/item/summary")?.InnerText
        };
    }

    internal static MultiMsgEntity? ParseForwardApp(JsonNode json, Elem target)
    {
        if (json["meta"] is not JsonObject meta || meta["detail"] is not JsonObject detail) return null;
        var extra = json["extra"];
        if (extra is JsonValue value && value.TryGetValue<string>(out var encoded))
        {
            try { extra = JsonNode.Parse(encoded); }
            catch (System.Text.Json.JsonException) { extra = null; }
        }
        var filename = (extra as JsonObject)?["filename"]?.ToString();
        var seq = detail["uniseq"]?.ToString();
        return new MultiMsgEntity(detail["resid"]?.ToString(), string.IsNullOrEmpty(filename) ? seq : filename)
        {
            _originalCard = target, _alternateFileName = seq,
            Title = detail["source"]?.ToString(), Summary = detail["summary"]?.ToString(),
            Preview = (detail["news"] as JsonArray)?.OfType<JsonObject>()
                .Select(row => row["text"]?.ToString() ?? "").ToArray()
        };
    }
}
