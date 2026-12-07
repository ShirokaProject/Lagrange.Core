using System.Buffers.Binary;

namespace Lagrange.Core.Utility;

public enum AudioFormat
{
    Unknown,
    Wav,
    Mp3,
    SilkV3,
    TenSilkV3,
    Amr,
    Ogg,
}

internal static class AudioHelper
{
    // WAV
    //  R  I  F  F              W  A  V  E  f  m  t
    // +--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+
    // |52|49|46|46|  |  |  |  |57|41|56|45|66|6D|74|
    // +--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+
    // 0           4           8           12       15
    private const ulong WAV_HEAD_LOWER = 0x5249464600000000UL;
    private const ulong WAV_HEAD_UPPER = 0x57415645666D7400UL;

    // TENSILKV3
    //     #  !  S  I  L  K
    // +--+--+--+--+--+--+--+
    // |02|23|21|53|49|4C|4B|
    // +--+--+--+--+--+--+--+
    // 0           4        7
    private const ulong TENSILKV3_HEAD_LOWER = 0x02232153494C4B00UL;

    // AMR
    //  #  !  A  M  R
    // +--+--+--+--+--+
    // |23|21|41|4D|52|
    // +--+--+--+--+--+
    // 0           4  5
    private const ulong AMR_HEAD_LOWER = 0x2321414D52000000UL;

    // SILKV3
    //  #  !  S  I  L  K
    // +--+--+--+--+--+--+
    // |23|21|53|49|4C|4B|
    // +--+--+--+--+--+--+
    // 0           4     6
    private const ulong SILKV3_HEAD_LOWER = 0x232153494C4B0000UL;

    // Ogg
    //  O  g  g  S
    // +--+--+--+--+
    // |4F|67|67|53|
    // +--+--+--+--+
    // 0           4
    private const ulong OGG_HEAD_LOWER = 0x4F67675300000000UL;

    /// <summary>
    /// Detect audio type
    /// </summary>
    /// <param name="data"></param>
    public static AudioFormat DetectAudio(scoped ReadOnlySpan<byte> data)
    {
        ulong lower = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(0, sizeof(ulong)));
        ulong upper = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(8, sizeof(ulong)));

        if (data.StartsWith("ID3"u8) || HasMp3FrameHeader(data)) return AudioFormat.Mp3;

        if ((lower & WAV_HEAD_LOWER) == WAV_HEAD_LOWER && (upper & WAV_HEAD_UPPER) == WAV_HEAD_UPPER) return AudioFormat.Wav;

        if ((lower & TENSILKV3_HEAD_LOWER) == TENSILKV3_HEAD_LOWER) return AudioFormat.TenSilkV3;

        if ((lower & AMR_HEAD_LOWER) == AMR_HEAD_LOWER) return AudioFormat.Amr;

        if ((lower & SILKV3_HEAD_LOWER) == SILKV3_HEAD_LOWER) return AudioFormat.SilkV3;

        if ((lower & OGG_HEAD_LOWER) == OGG_HEAD_LOWER) return AudioFormat.Ogg;

        return AudioFormat.Unknown;
    }

    private static bool HasMp3FrameHeader(ReadOnlySpan<byte> data) =>
        data[0] == 0xff && (data[1] & 0xe6) == 0xe2 && (data[1] & 0x18) != 0x08
        && (data[2] >> 4) != 15 && (data[2] & 0x0c) != 0x0c;

    private const int SilkHeaderLength = 9;
    
    private const ushort SilkEnd = 0xFFFF;

    public static float GetSilkTime(Stream stream, bool tencent)
    {
        long count = 0;
        long length = stream.Length;
        Span<byte> frameHeader = stackalloc byte[sizeof(ushort)];
        stream.Position = SilkHeaderLength + (tencent ? 1 : 0);
        while (stream.Position < length)
        {
            stream.ReadExactly(frameHeader);
            var frameSize = BinaryPrimitives.ReadUInt16LittleEndian(frameHeader);
            if (!tencent && frameSize == SilkEnd) break;
            stream.Seek(frameSize, SeekOrigin.Current);
            count++;
        }
        return count * 0.02f;
    }
}
