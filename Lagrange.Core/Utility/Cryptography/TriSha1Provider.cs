using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Lagrange.Core.Utility.Cryptography;

internal static class TriSha1Provider
{
    private const int SingleSampleSize = 10 * 1024 * 1024;
    private const int Sha1SampleSize = 3 * SingleSampleSize;
    private const int BufferSize = 64 * 1024;

    public static byte[] CalculateTriSha1(Stream stream) => CalculateTriSha1(stream, CancellationToken.None);

    public static byte[] CalculateTriSha1(Stream stream, CancellationToken cancellationToken)
    {
        if (!stream.CanSeek) throw new ArgumentException("Stream must support seeking/Length.", nameof(stream));

        long length = stream.Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (length <= Sha1SampleSize)
            {
                AppendSample(0, (int)length);
            }
            else
            {
                AppendSample(0, SingleSampleSize);
                AppendSample(length / 2 - SingleSampleSize / 2, SingleSampleSize);
                AppendSample(length - SingleSampleSize, SingleSampleSize);
            }

            return FinalizeHash(hash, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            stream.Position = 0;
        }

        void AppendSample(long offset, int remaining)
        {
            stream.Position = offset;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = Math.Min(BufferSize, remaining);
                stream.ReadExactly(buffer.AsSpan(0, size));
                hash.AppendData(buffer.AsSpan(0, size));
                remaining -= size;
            }
        }
    }

    public static byte[] CalculateTriSha1(ReadOnlySpan<byte> data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        if (data.Length <= Sha1SampleSize)
        {
            hash.AppendData(data);
        }
        else
        {
            hash.AppendData(data[..SingleSampleSize]);
            hash.AppendData(data.Slice(data.Length / 2 - SingleSampleSize / 2, SingleSampleSize));
            hash.AppendData(data[^SingleSampleSize..]);
        }

        return FinalizeHash(hash, data.Length);
    }

    private static byte[] FinalizeHash(IncrementalHash hash, long length)
    {
        Span<byte> suffix = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(suffix, length);
        hash.AppendData(suffix);
        return hash.GetHashAndReset();
    }
}
