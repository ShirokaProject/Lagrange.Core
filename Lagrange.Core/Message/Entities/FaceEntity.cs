using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Message.Entities;

public class FaceEntity : IMessageEntity
{
    public FaceEntity() { }

    public FaceEntity(int faceId, bool isLarge = false, string text = "", uint packId = 0, uint stickerId = 0, uint stickerType = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(faceId);
        FaceId = faceId; IsLarge = isLarge; _text = text; _packId = packId; _stickerId = stickerId; _stickerType = stickerType;
    }
    private readonly string _text = "";
    private readonly uint _packId, _stickerId, _stickerType;
    public int FaceId { get; internal init; }

    public bool IsLarge { get; internal init; }

    Elem[] IMessageEntity.Build()
    {
        if (FaceId < 260) return [new Elem { Face = new Face { Index = (uint)FaceId } }];
        return [new Elem { CommonElem = new CommonElem
        {
            ServiceType = IsLarge ? 37u : 33u, BusinessType = _stickerType,
            PbElem = IsLarge ? ProtoHelper.Serialize(new QBigFaceExtra
            {
                FaceId = (uint)FaceId, PackId = _packId.ToString(), StickerId = _stickerId.ToString(),
                Field4 = 1, StickerType = _stickerType, Preview = _text, Field9 = 1
            }) : ProtoHelper.Serialize(new QSmallFaceExtra { FaceId = (uint)FaceId, Text = _text, CompatText = _text })
        } }];
    }

    IMessageEntity? IMessageEntity.Parse(List<Elem> elements, Elem target)
    {
        if (target.Face is { } face) return new FaceEntity { FaceId = (int)face.Index };

        return target.CommonElem switch
        {
            { ServiceType: 33 } small => new FaceEntity { FaceId = (int)ProtoHelper.Deserialize<QSmallFaceExtra>(small.PbElem.Span).FaceId },
            { ServiceType: 37 } large => new FaceEntity { FaceId = (int)ProtoHelper.Deserialize<QBigFaceExtra>(large.PbElem.Span).FaceId, IsLarge = true },
            _ => null
        };
    }

    string IMessageEntity.ToPreviewString() => "[表情]";
}
