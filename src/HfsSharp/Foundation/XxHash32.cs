using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace HfsSharp.Foundation;

/// <summary>Streaming xxHash32 compatible with XXH.h32() used by the reference backend.</summary>
public sealed class XxHash32
{
    private const uint Prime1 = 2654435761u;
    private const uint Prime2 = 2246822519u;
    private const uint Prime3 = 3266489917u;
    private const uint Prime4 = 668265263u;
    private const uint Prime5 = 374761393u;

    private readonly uint _seed;
    private readonly byte[] _memory = new byte[16];
    private uint _v1;
    private uint _v2;
    private uint _v3;
    private uint _v4;
    private int _memorySize;
    private long _totalLength;

    public XxHash32(uint seed = 0)
    {
        _seed = seed;
        Reset();
    }

    public void Reset()
    {
        _v1 = unchecked(_seed + Prime1 + Prime2);
        _v2 = unchecked(_seed + Prime2);
        _v3 = _seed;
        _v4 = unchecked(_seed - Prime1);
        _memorySize = 0;
        _totalLength = 0;
    }

    public void Update(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;

        _totalLength += data.Length;
        var offset = 0;

        if (_memorySize + data.Length < 16)
        {
            data.CopyTo(_memory.AsSpan(_memorySize));
            _memorySize += data.Length;
            return;
        }

        if (_memorySize > 0)
        {
            var fill = 16 - _memorySize;
            data[..fill].CopyTo(_memory.AsSpan(_memorySize));
            var block = BinaryPrimitives.ReadUInt32LittleEndian(_memory.AsSpan(0, 4));
            _v1 = Round(_v1, block);
            block = BinaryPrimitives.ReadUInt32LittleEndian(_memory.AsSpan(4, 4));
            _v2 = Round(_v2, block);
            block = BinaryPrimitives.ReadUInt32LittleEndian(_memory.AsSpan(8, 4));
            _v3 = Round(_v3, block);
            block = BinaryPrimitives.ReadUInt32LittleEndian(_memory.AsSpan(12, 4));
            _v4 = Round(_v4, block);
            offset = fill;
            _memorySize = 0;
        }

        while (offset + 16 <= data.Length)
        {
            _v1 = Round(_v1, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            _v2 = Round(_v2, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4)));
            _v3 = Round(_v3, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 8, 4)));
            _v4 = Round(_v4, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 12, 4)));
            offset += 16;
        }

        if (offset < data.Length)
        {
            data[offset..].CopyTo(_memory);
            _memorySize = data.Length - offset;
        }
    }

    public void Update(Stream stream)
    {
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            Update(buffer.AsSpan(0, read));
    }

    public uint Digest()
    {
        uint hash;
        if (_totalLength >= 16)
            hash = unchecked(
                BitOperations.RotateLeft(_v1, 1) +
                BitOperations.RotateLeft(_v2, 7) +
                BitOperations.RotateLeft(_v3, 12) +
                BitOperations.RotateLeft(_v4, 18));
        else
            hash = unchecked(_seed + Prime5);

        hash = unchecked(hash + (uint)_totalLength);

        var offset = 0;
        while (offset + 4 <= _memorySize)
        {
            hash = unchecked(hash + BinaryPrimitives.ReadUInt32LittleEndian(_memory.AsSpan(offset, 4)) * Prime3);
            hash = unchecked(BitOperations.RotateLeft(hash, 17) * Prime4);
            offset += 4;
        }

        while (offset < _memorySize)
        {
            hash = unchecked(hash + _memory[offset] * Prime5);
            hash = unchecked(BitOperations.RotateLeft(hash, 11) * Prime1);
            offset++;
        }

        hash ^= hash >> 15;
        hash = unchecked(hash * Prime2);
        hash ^= hash >> 13;
        hash = unchecked(hash * Prime3);
        hash ^= hash >> 16;
        return hash;
    }

    /// <summary>Lowercase hexadecimal like XXH.h32().digest().toString(16): no zero padding.</summary>
    public string DigestHex() => Digest().ToString("x", CultureInfo.InvariantCulture);

    public static string HashHex(ReadOnlySpan<byte> data)
    {
        var hash = new XxHash32();
        hash.Update(data);
        return hash.DigestHex();
    }

    private static uint Round(uint accumulator, uint input)
    {
        accumulator = unchecked(accumulator + input * Prime2);
        accumulator = BitOperations.RotateLeft(accumulator, 13);
        return unchecked(accumulator * Prime1);
    }
}
