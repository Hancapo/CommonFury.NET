using CommonFury.Binary;

namespace CommonFury.Compression;

/// <summary>Decompression of raw LZ4 blocks: sequences only, without the LZ4 frame header or checksums. The format stores
/// no decoded size, so the caller supplies it. Inputs are not retained.</summary>
/// <remarks>Decoding rejects truncated input, matches that start before the output and output that doesn't fill the
/// destination exactly.</remarks>
public static class Lz4
{
    private const int MinimumMatch = 4;

    /// <summary>Decodes a block that must produce exactly <paramref name="length"/> bytes.</summary>
    /// <exception cref="InvalidDataException">The block is malformed or its decoded size differs.</exception>
    public static byte[] DecompressExact(ReadOnlySpan<byte> block, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        // No sequence yields more than 255 bytes per byte read, so a declared size beyond that is refused before it is allocated.
        BinaryLayout.Require(length <= block.Length * 255L, "LZ4 declared size exceeds what its block can hold.");
        var result = new byte[length];
        DecompressExact(block, result);
        return result;
    }

    /// <summary>Decodes a block that must fill <paramref name="destination"/> exactly; on failure its content is undefined.</summary>
    /// <inheritdoc cref="DecompressExact(ReadOnlySpan{byte}, int)"/>
    public static void DecompressExact(ReadOnlySpan<byte> block, Span<byte> destination)
    {
        int read = 0, written = 0;
        while (true)
        {
            BinaryLayout.Require(read < block.Length, "Truncated LZ4 block.");
            int token = block[read++];
            int literals = token >> 4;
            if (literals == 15)
                literals = ExtendLength(block, ref read, literals);
            BinaryLayout.Require(literals <= block.Length - read, "Truncated LZ4 literals.");
            BinaryLayout.Require(literals <= destination.Length - written, "LZ4 output exceeds its declared size.");
            block.Slice(read, literals).CopyTo(destination[written..]);
            read += literals;
            written += literals;
            // The last sequence ends after its literals.
            if (read == block.Length)
                break;
            BinaryLayout.Require(block.Length - read >= 2, "Truncated LZ4 match offset.");
            int offset = block[read] | block[read + 1] << 8;
            read += 2;
            int match = token & 15;
            if (match == 15)
                match = ExtendLength(block, ref read, match);
            BinaryLayout.Require(offset != 0 && offset <= written, "LZ4 match starts outside the decoded output.");
            BinaryLayout.Require(match <= destination.Length - written - MinimumMatch, "LZ4 output exceeds its declared size.");
            match += MinimumMatch;
            CopyMatch(destination, written, offset, match);
            written += match;
        }
        BinaryLayout.Require(written == destination.Length, "LZ4 output is shorter than its declared size.");
    }

    private static int ExtendLength(ReadOnlySpan<byte> block, ref int read, int length)
    {
        byte next;
        do
        {
            BinaryLayout.Require(read < block.Length, "Truncated LZ4 length.");
            next = block[read++];
            length = checked(length + next);
        }
        while (next == 255);
        return length;
    }

    // A match may overlap the bytes it produces, repeating its first offset bytes; each copy doubles what can be copied next.
    private static void CopyMatch(Span<byte> destination, int position, int offset, int length)
    {
        int source = position - offset;
        while (length > 0)
        {
            int count = Math.Min(length, position - source);
            destination.Slice(source, count).CopyTo(destination[position..]);
            position += count;
            length -= count;
        }
    }
}
