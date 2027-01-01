using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using CommonFury.Binary;
using CommonFury.Hashing;

namespace CommonFury.Compression;

/// <summary>Strictly framed raw DEFLATE (RFC 1951, no zlib or gzip header). Decoding rejects truncation, bytes after the
/// final block and output beyond the stated size. Input spans are borrowed only for the call.</summary>
/// <remarks><para>The one exception to the framing: exactly four bytes after the final block are accepted when they equal the
/// big-endian Adler-32 of the decoded output, the zlib trailer some exporters append to resources. Any other trailing bytes,
/// including a trailer that doesn't match, are rejected.</para>
/// <para><c>zeroHistory</c> seeds a 32 KiB window of zeros, so back-references before the first byte decode as zeros instead
/// of failing. RSC7 resources need it; RSC8 resources do not. Streams valid without it decode identically.</para></remarks>
public static partial class RawDeflate
{
    private const int HistorySize = 32 * 1024;
    private const int TrailerSize = sizeof(uint);
    // A non-final stored block seeds the raw decoder's window without changing the resource bytes.
    private static readonly byte[] HistoryBlock = [0x00, 0x00, 0x80, 0xFF, 0x7F, .. new byte[HistorySize]];

    /// <summary>Decodes at most <paramref name="maximumLength"/> bytes.</summary>
    public static byte[] Decompress(ReadOnlySpan<byte> compressed, int maximumLength, bool zeroHistory = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumLength);
        BinaryLayout.Require(!compressed.IsEmpty, "Missing DEFLATE stream.");
        if (CompressionCache.Recall(compressed) is { } remembered && remembered.Length <= maximumLength)
            return remembered;
        ArraySegment<byte> decoded = DecompressPooled(compressed, maximumLength, zeroHistory);
        byte[] result = decoded.AsSpan().ToArray();
        Return(decoded.Array!);
        return result;
    }

    /// <summary>Decodes at most <paramref name="maximumLength"/> bytes into an array rented from <see cref="ArrayPool{T}.Shared"/>,
    /// for callers that only need the output briefly. The segment starts at offset 0; return its array to the shared pool once
    /// done with it, and don't use it afterwards. Nothing is rented when decoding fails.</summary>
    public static ArraySegment<byte> DecompressPooled(ReadOnlySpan<byte> compressed, int maximumLength, bool zeroHistory = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumLength);
        BinaryLayout.Require(!compressed.IsEmpty, "Missing DEFLATE stream.");
        if (CompressionCache.Recall(compressed) is { } remembered && remembered.Length <= maximumLength)
        {
            byte[] copy = ArrayPool<byte>.Shared.Rent(remembered.Length);
            remembered.CopyTo(copy, 0);
            return new(copy, 0, remembered.Length);
        }
        using var inflater = new Inflater(compressed, zeroHistory);
        // Grows from a guess rather than the stated size, so a declared length far beyond the real data does not rent it up
        // front. Rented buffers can be longer than asked for; the limit, not the buffer, bounds the output.
        byte[] output = ArrayPool<byte>.Shared.Rent((int)Math.Min(maximumLength, Math.Max(64 * 1024, 4L * compressed.Length)));
        try
        {
            int length = 0;
            Span<byte> probe = stackalloc byte[1];
            while (true)
            {
                int capacity = Math.Min(output.Length, maximumLength);
                if (length == capacity)
                {
                    // A full buffer grows only once another byte exists, so output that exactly fills it needs no copy.
                    if (inflater.Read(probe) == 0)
                        break;
                    BinaryLayout.Require(length < maximumLength, "Decoded DEFLATE output exceeds its size limit.");
                    byte[] grown = ArrayPool<byte>.Shared.Rent((int)Math.Min(maximumLength, 2L * Math.Max(output.Length, 1)));
                    output.AsSpan(0, length).CopyTo(grown);
                    Return(output);
                    output = grown;
                    output[length++] = probe[0];
                    // The probe byte can fill the grown buffer; probe again rather than read into an empty span.
                    continue;
                }
                int count = inflater.Read(output.AsSpan(length, capacity - length));
                if (count == 0)
                    break;
                length += count;
            }
            RequireEnd(inflater.Remaining, output.AsSpan(0, length));
            return new(output, 0, length);
        }
        catch
        {
            Return(output);
            throw;
        }
    }

    private static void Return(byte[] array)
    {
        if (array.Length != 0)
            ArrayPool<byte>.Shared.Return(array);
    }

    /// <summary>Decodes the first <paramref name="length"/> bytes, or fewer when the stream ends first. The stream after
    /// them is neither decoded nor validated, so trailing data, truncation or corruption past that point is not reported.</summary>
    public static byte[] DecompressPrefix(ReadOnlySpan<byte> compressed, int length, bool zeroHistory = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        BinaryLayout.Require(!compressed.IsEmpty, "Missing DEFLATE stream.");
        using var inflater = new Inflater(compressed, zeroHistory);
        // Grows like Decompress, so a declared length far beyond the real data does not allocate it up front.
        var output = new byte[Math.Min(length, 64 * 1024)];
        int count = 0;
        while (count < length)
        {
            if (count == output.Length)
                Array.Resize(ref output, (int)Math.Min(length, 2L * count));
            int read = inflater.Read(output.AsSpan(count));
            if (read == 0)
                break;
            count += read;
        }
        return count == output.Length ? output : output[..count];
    }

    /// <summary>Decodes exactly <paramref name="length"/> bytes.</summary>
    public static byte[] DecompressExact(ReadOnlySpan<byte> compressed, int length, bool zeroHistory = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (CompressionCache.Recall(compressed) is { } remembered && remembered.Length == length)
            return remembered;
        var output = new byte[length];
        DecompressExact(compressed, output, zeroHistory);
        return output;
    }

    /// <summary>Decodes exactly enough bytes to fill <paramref name="destination"/>.</summary>
    public static void DecompressExact(ReadOnlySpan<byte> compressed, Span<byte> destination, bool zeroHistory = false)
    {
        BinaryLayout.Require(!compressed.IsEmpty, "Missing DEFLATE stream.");
        if (compressed.Overlaps(destination))
            compressed = compressed.ToArray();
        using var inflater = new Inflater(compressed, zeroHistory);
        int count = 0;
        while (count < destination.Length && inflater.Read(destination[count..]) is var read and > 0)
            count += read;
        BinaryLayout.Require(count == destination.Length, "DEFLATE output is shorter than its declared size.");
        Span<byte> probe = stackalloc byte[1];
        BinaryLayout.Require(inflater.Read(probe) == 0, "DEFLATE output exceeds its declared size.");
        RequireEnd(inflater.Remaining, destination);
    }

    private static void RequireEnd(ReadOnlySpan<byte> remaining, ReadOnlySpan<byte> output) =>
        BinaryLayout.Require(remaining.IsEmpty || remaining.Length == TrailerSize && BinaryPrimitives.ReadUInt32BigEndian(remaining) == Checksums.Adler32(output),
            "Trailing data after the DEFLATE stream.");

    /// <summary>Empty input produces the two-byte empty final block resource readers require.
    /// <see cref="CompressionLevel.Optimal"/> output may come from <see cref="CompressionCache"/>.</summary>
    public static void Compress(Stream destination, ReadOnlySpan<byte> data, CompressionLevel level = CompressionLevel.Optimal)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (data.IsEmpty)
        {
            // DeflateStream may emit no bytes for an empty input.
            destination.Write([0x03, 0x00]);
            return;
        }
        if (level == CompressionLevel.Optimal && CompressionCache.IsEnabled)
        {
            byte[] input = data.ToArray();
            destination.Write(CompressionCache.Deflate(input, () =>
            {
                using var buffer = new MemoryStream();
                Deflate(buffer, input, level);
                return buffer.ToArray();
            }));
            return;
        }
        Deflate(destination, data, level);
    }

    /// <inheritdoc cref="Compress(Stream, ReadOnlySpan{byte}, CompressionLevel)"/>
    public static byte[] Compress(ReadOnlySpan<byte> data, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var output = new MemoryStream();
        Compress(output, data, level);
        return output.ToArray();
    }

    private static void Deflate(Stream destination, ReadOnlySpan<byte> data, CompressionLevel level)
    {
        using var deflater = new DeflateStream(destination, level, leaveOpen: true);
        deflater.Write(data);
    }

#if NET11_0_OR_GREATER
    private ref struct Inflater
    {
        private readonly DeflateDecoder decoder = new();
        private ReadOnlySpan<byte> remaining;
        private long length;
        private OperationStatus status = OperationStatus.DestinationTooSmall;

        internal Inflater(ReadOnlySpan<byte> compressed, bool zeroHistory)
        {
            remaining = compressed;
            if (!zeroHistory)
                return;

            byte[] history = ArrayPool<byte>.Shared.Rent(HistorySize);
            try
            {
                decoder.Decompress(HistoryBlock, history.AsSpan(0, HistorySize), out int consumed, out int written);
                BinaryLayout.Require(consumed == HistoryBlock.Length && written == HistorySize, "Failed to initialize the DEFLATE history.");
            }
            finally
            {
                Return(history);
            }
        }

        internal readonly ReadOnlySpan<byte> Remaining => remaining;

        internal int Read(scoped Span<byte> buffer)
        {
            if (status == OperationStatus.Done)
                return 0;

            // A prefix read can stop exactly before an error in the next block.
            if (status == OperationStatus.DestinationTooSmall)
            {
                status = decoder.Decompress(remaining, buffer, out int consumed, out int written);
                remaining = remaining[consumed..];
                length += written;
                if (written == buffer.Length || status is OperationStatus.Done or OperationStatus.DestinationTooSmall)
                    return written;
            }
            if (status == OperationStatus.NeedMoreData)
                throw new InvalidDataException("Truncated DEFLATE stream.");
            throw new InvalidDataException($"Corrupt DEFLATE stream: decoding fails after {length} output bytes.");
        }

        public readonly void Dispose() => decoder.Dispose();
    }
#endif
}
