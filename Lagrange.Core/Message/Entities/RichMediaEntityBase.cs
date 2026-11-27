using System.Diagnostics;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Internal.Packets.Service;

namespace Lagrange.Core.Message.Entities;

public abstract class RichMediaEntityBase : IMessageEntity
{
    private MsgInfo? _msgInfo;

    protected byte[]? _compat;

    private protected bool IsGroup;

    internal MsgInfo? MsgInfo
    {
        get => _msgInfo;
        set
        {
            Debug.Assert(value != null);

            var fileInfo = value.MsgInfoBody[0].Index.Info;
            FileUuid = value.MsgInfoBody[0].Index.FileUuid;
            FileMd5 = fileInfo.FileHash;
            FileSha1 = fileInfo.FileSha1;
            FileSize = fileInfo.FileSize;
            FileName = fileInfo.FileName;
            _msgInfo = value;
        }
    }

    private protected bool DisposeOnCompletion;

    internal Lazy<Stream>? Stream { get; private protected set; }

    private protected async ValueTask DisposeSourceAsync()
    {
        if (!DisposeOnCompletion || Stream is not { } source) return;
        Stream = null;
        await source.Value.DisposeAsync().ConfigureAwait(false);
    }

    internal RichMediaEntityBase SnapshotWithoutSource()
    {
        if (Stream is null && this is not VideoEntity { ThumbnailStream: not null }) return this;
        var snapshot = (RichMediaEntityBase)MemberwiseClone();
        snapshot.Stream = null;
        if (snapshot is VideoEntity video) video.ClearThumbnailSource();
        return snapshot;
    }

    public string FileUuid { get; internal set; } = string.Empty;

    public string FileUrl { get; internal set; } = string.Empty;

    public string FileName { get; internal set; } = string.Empty;

    public string FileSha1 { get; internal set; } = string.Empty;

    public uint FileSize { get; internal set; }

    public string FileMd5 { get; internal set; } = string.Empty;

    public abstract Task Preprocess(BotContext context, BotMessage message);

    public abstract Task Postprocess(BotContext context, BotMessage message);

    internal abstract Elem[] Build();

    internal abstract IMessageEntity? Parse(List<Elem> elements, Elem target);

    public abstract string ToPreviewString();

    Elem[] IMessageEntity.Build() => Build();

    IMessageEntity? IMessageEntity.Parse(List<Elem> elements, Elem target) => Parse(elements, target);

    string IMessageEntity.ToPreviewString() => ToPreviewString();
}
