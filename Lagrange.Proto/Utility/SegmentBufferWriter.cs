using System.Buffers;
using System.Runtime.CompilerServices;

namespace Lagrange.Proto.Utility;

/// <summary>
/// The cache-friendly buffer writer that can be used to write data to a buffer and then return it to the pool, please reuse this class instead of creating new instances.
/// </summary>
internal sealed class SegmentBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int DefaultSegmentSize = 2048;
    private const int MaxPooledSegmentSize = 64 * 1024;
    
    private int _position;
    private int _bytesWritten;
    private byte[] _currentSegment;

    private readonly List<CompletedBuffer> _completedBuffers = [];

    public SegmentBufferWriter()
    {
        _currentSegment = ArrayPool<byte>.Shared.Rent(DefaultSegmentSize);
    }
    
    public SegmentBufferWriter(int initialSize)
    {
        _currentSegment = AllocateSegment(initialSize);
    }

    public void Advance(int count)
    {
        _position += count;
        _bytesWritten += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (sizeHint != 0 && _currentSegment.Length - _position < sizeHint) RentSegment(sizeHint);

        return _currentSegment.AsMemory(_position);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        if (sizeHint != 0 && _currentSegment.Length - _position < sizeHint) RentSegment(sizeHint);
        
        return _currentSegment.AsSpan(_position);
    }

    public void Dispose()
    {
        ReleaseCompletedSegments();
        ReturnSegment(_currentSegment);
        _currentSegment = [];
    }
    
    public void Clear()
    {
        _position = 0;
        _bytesWritten = 0;

        ReleaseCompletedSegments();
        if (_currentSegment.Length > DefaultSegmentSize)
        {
            ReturnSegment(_currentSegment);
            _currentSegment = ArrayPool<byte>.Shared.Rent(DefaultSegmentSize);
        }
    }
    
    public ReadOnlyMemory<byte> CreateReadOnlyMemory()
    {
        var result = GC.AllocateUninitializedArray<byte>(_bytesWritten);
        var span = result.AsSpan();
        
        foreach (var buffer in _completedBuffers)
        {
            buffer.Span.CopyTo(span);
            span = span[buffer.Length..];
        }
        
        _currentSegment.AsSpan(0, _position).CopyTo(span);

        return new ReadOnlyMemory<byte>(result);
    }

    public byte[] ToArray()
    {
        var result = GC.AllocateUninitializedArray<byte>(_bytesWritten);
        var span = result.AsSpan();
        
        foreach (var buffer in _completedBuffers)
        {
            buffer.Span.CopyTo(span);
            span = span[buffer.Length..];
        }
        
        _currentSegment.AsSpan(0, _position).CopyTo(span);

        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RentSegment(int sizeHint)
    {
        _completedBuffers.Add(new CompletedBuffer(_currentSegment, _position));
        
        _currentSegment = AllocateSegment(sizeHint);
        _position = 0;
    }

    private static byte[] AllocateSegment(int size) => size <= MaxPooledSegmentSize
        ? ArrayPool<byte>.Shared.Rent(size)
        : GC.AllocateUninitializedArray<byte>(size);

    private static void ReturnSegment(byte[] buffer)
    {
        if (buffer.Length is > 0 and <= MaxPooledSegmentSize) ArrayPool<byte>.Shared.Return(buffer);
    }

    private void ReleaseCompletedSegments()
    {
        foreach (var buffer in _completedBuffers) ReturnSegment(buffer.Buffer);
        _completedBuffers.Clear();
        if (_completedBuffers.Capacity > 64) _completedBuffers.TrimExcess();
    }
    
    /// <summary>
    /// Holds a completed segment and the amount of data written to it.
    /// </summary>
    private readonly struct CompletedBuffer(byte[] buffer, int length)
    {
        public byte[] Buffer { get; } = buffer;
        public int Length { get; } = length;

        public ReadOnlySpan<byte> Span => Buffer.AsSpan(0, Length);

    }

    public void InitializeEmptyInstance(int size)
    {
        _position = 0;
        _bytesWritten = 0;

        if (size > _currentSegment.Length) RentSegment(size);
    }
}
