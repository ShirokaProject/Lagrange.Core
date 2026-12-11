using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Message.Entities;

public class TextEntity(string text) : IMessageEntity
{
    public string Text { get; } = text;

    public TextEntity() : this(string.Empty) { }
    
    Elem[] IMessageEntity.Build()
    {
        return
        [
            new Elem { Text = new Text { TextMsg = Text } }
        ];
    }
    
    string IMessageEntity.ToPreviewString() => Text;
    
    IMessageEntity? IMessageEntity.Parse(List<Elem> elements, Elem target)
    {
        // The market face description is already present in MarketFaceEntity.
        if (target.Text is not ({ Attr6Buf: null } or { Attr6Buf.Length: 0 }) ||
            elements.Any(element => element.MarketFace != null)) return null;

        var text = target.Text;
        return text.PbReserve.IsEmpty || HasLinkPreview(text.PbReserve.Span)
            ? new TextEntity(text.TextMsg)
            : null;
    }

    private static bool HasLinkPreview(ReadOnlySpan<byte> reserve)
    {
        try
        {
            var attributes = ProtoHelper.Deserialize<TextResvAttr>(reserve);
            return attributes.AtType == 0 && !attributes.LinkPreview.IsEmpty;
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
