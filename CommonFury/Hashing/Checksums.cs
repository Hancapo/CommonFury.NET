using System.Buffers.Binary;

namespace CommonFury.Hashing;

/// <summary>Calculates checksums over binary payloads without interpreting their asset format.</summary>
public static class Checksums
{
    /// <summary>Fletcher-32 over little-endian 16-bit words; requires an even length. Zero is represented as all ones.</summary>
    public static uint Fletcher32(ReadOnlySpan<byte> data)
    {
        if (data.Length % 2 != 0)
            throw new ArgumentException("Fletcher32 requires complete UInt16 words.", nameof(data));
        uint first = 0xFFFF, second = 0xFFFF;
        while (!data.IsEmpty)
        {
            int count = Math.Min(data.Length, 720);
            for (int i = 0; i < count; i += 2)
            {
                first += BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
                second += first;
            }
            first = (first & 0xFFFF) + (first >> 16);
            second = (second & 0xFFFF) + (second >> 16);
            data = data[count..];
        }
        first = (first & 0xFFFF) + (first >> 16);
        second = (second & 0xFFFF) + (second >> 16);
        return (second << 16) | first;
    }

    /// <summary>CRC-32 with the reflected polynomial 0xEDB88320 and an initial and final XOR of all ones, as in zlib and PNG.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        // Each slice includes the contribution of the zero bytes following that byte.
        var table = Crc32Table;
        while (data.Length >= 8)
        {
            uint a = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data);
            uint b = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = table[1792 + (byte)a] ^ table[1536 + (byte)(a >> 8)] ^
                table[1280 + (byte)(a >> 16)] ^ table[1024 + (a >> 24)] ^
                table[768 + (byte)b] ^ table[512 + (byte)(b >> 8)] ^
                table[256 + (byte)(b >> 16)] ^ table[b >> 24];
            data = data[8..];
        }
        foreach (byte value in data)
            crc = table[(byte)crc ^ value] ^ (crc >> 8);
        return ~crc;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }
        for (int i = 256; i < table.Length; i++)
        {
            uint previous = table[i - 256];
            table[i] = table[(byte)previous] ^ (previous >> 8);
        }
        return table;
    }

    /// <summary>RFC 1950 Adler-32, the checksum that ends a zlib stream.</summary>
    /// <param name="data">Bytes to add.</param>
    /// <param name="adler">The checksum so far: a previous result to continue over data that arrives in pieces, or 1 to start.</param>
    public static uint Adler32(ReadOnlySpan<byte> data, uint adler = 1)
    {
        // 5,552 bytes is the longest run whose sums cannot overflow before the modulo, even from a 16-bit starting value.
        const uint Modulus = 65521;
        uint first = adler & 0xFFFF, second = adler >> 16;
        while (!data.IsEmpty)
        {
            int count = Math.Min(data.Length, 5552);
            foreach (byte value in data[..count])
            {
                first += value;
                second += first;
            }
            first %= Modulus;
            second %= Modulus;
            data = data[count..];
        }
        return ((second % Modulus) << 16) | (first % Modulus);
    }
}
