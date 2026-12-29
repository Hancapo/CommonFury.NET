using System.Buffers.Binary;
using System.Numerics;

namespace CommonFury.Hashing;

/// <summary>MurmurHash3 x64 128-bit hashes of byte sequences.</summary>
public static class MurmurHash3
{
    /// <summary>Returns the first 64-bit lane, with little-endian block order and no text normalization.</summary>
    public static ulong Hash64(ReadOnlySpan<byte> bytes, uint seed = 0)
    {
        const ulong c1 = 0x87C37B91114253D5, c2 = 0x4CF5AD432745937F;
        static ulong First(ulong word) => BitOperations.RotateLeft(word * c1, 31) * c2;
        static ulong Second(ulong word) => BitOperations.RotateLeft(word * c2, 33) * c1;

        ulong x = seed, y = seed, length = (ulong)bytes.Length;
        while (bytes.Length >= 16)
        {
            x ^= First(BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            x = (BitOperations.RotateLeft(x, 27) + y) * 5 + 0x52DCE729;
            y ^= Second(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));
            y = (BitOperations.RotateLeft(y, 31) + x) * 5 + 0x38495AB5;
            bytes = bytes[16..];
        }

        Span<byte> tail = stackalloc byte[16];
        tail.Clear();
        bytes.CopyTo(tail);
        x ^= First(BinaryPrimitives.ReadUInt64LittleEndian(tail)) ^ length;
        y ^= Second(BinaryPrimitives.ReadUInt64LittleEndian(tail[8..])) ^ length;
        x += y;
        return Avalanche(x) + Avalanche(x + y);
    }

    private static ulong Avalanche(ulong value)
    {
        value = (value ^ (value >> 33)) * 0xFF51AFD7ED558CCD;
        value = (value ^ (value >> 33)) * 0xC4CEB9FE1A85EC53;
        return value ^ (value >> 33);
    }
}
