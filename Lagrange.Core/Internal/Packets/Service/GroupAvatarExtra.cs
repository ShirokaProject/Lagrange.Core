using Lagrange.Proto;

namespace Lagrange.Core.Internal.Packets.Service;

[ProtoPackable]
internal partial class GroupAvatarExtra
{
    [ProtoMember(1)] public uint Type { get; set; }
    [ProtoMember(2)] public ulong Group { get; set; }
    [ProtoMember(3)] public GroupAvatarExtraInfo Info { get; set; } = new();
    [ProtoMember(5)] public uint Flag5 { get; set; }
    [ProtoMember(6)] public uint Flag6 { get; set; }
}

[ProtoPackable]
internal partial class GroupAvatarExtraInfo
{
    [ProtoMember(1)] public uint Value { get; set; }
}
