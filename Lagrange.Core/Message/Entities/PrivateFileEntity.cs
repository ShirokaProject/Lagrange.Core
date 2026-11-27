using Lagrange.Core.Internal.Packets.Message;

namespace Lagrange.Core.Message.Entities;

public sealed class PrivateFileEntity : IMessageEntity
{
    public string FileId { get; init; } = "";
    public string FileName { get; init; } = "";
    public long FileSize { get; init; }
    public string FileHash { get; init; } = "";
    Elem[] IMessageEntity.Build() => throw new NotSupportedException("Upload private files through SendFriendFile.");
    IMessageEntity? IMessageEntity.Parse(List<Elem> elements, Elem target) => null;
    string IMessageEntity.ToPreviewString() => $"[文件 {FileName}]";
}
