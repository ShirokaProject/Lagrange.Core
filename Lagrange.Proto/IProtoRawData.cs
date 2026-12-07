namespace Lagrange.Proto;

/// <summary>Opt-in capture of the exact input bytes, including unknown and repeated fields.</summary>
public interface IProtoRawData
{
    ReadOnlyMemory<byte> RawData { get; set; }
}
