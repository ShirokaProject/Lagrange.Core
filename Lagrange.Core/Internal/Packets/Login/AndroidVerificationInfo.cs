using Lagrange.Proto;

namespace Lagrange.Core.Internal.Packets.Login;

[ProtoPackable]
internal partial class AndroidVerificationInfo
{
    [ProtoMember(60)] public AndroidVerificationButtons Buttons { get; set; } = new();
}
[ProtoPackable]
internal partial class AndroidVerificationButtons
{
    [ProtoMember(9)] public List<AndroidVerificationAction> Actions { get; set; } = [];
}
[ProtoPackable]
internal partial class AndroidVerificationAction
{
    [ProtoMember(3)] public string Url { get; set; } = "";
}
