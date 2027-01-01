using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using CommonFury.Binary;
using CommonFury.Hashing;
using CommonFury.Numerics;
using static CommonFury.Binary.BinaryLayout;

namespace CommonFury.Textures;

internal static class PngCodec
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static byte[] Write(RgbaImage image)
    {
        using var output = new MemoryStream();
        output.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], image.Height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR"u8, header);
        using var data = new MemoryStream();
        using (var compressor = new ZLibStream(data, CompressionLevel.Optimal, leaveOpen: true))
        {
            int pitch = image.Width * 4;
            var row = new byte[pitch + 1];
            row[0] = 1;
            for (int y = 0; y < image.Height; y++)
            {
                var source = image.Pixels.Slice(y * pitch, pitch);
                source[..4].CopyTo(row.AsSpan(1));
                for (int i = 4; i < pitch; i++)
                    row[i + 1] = (byte)(source[i] - source[i - 4]);
                compressor.Write(row);
            }
        }
        Chunk(output, "IDAT"u8, data.GetBuffer().AsSpan(0, (int)data.Length));
        Chunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void Chunk(MemoryStream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> bytes)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, bytes.Length);
        output.Write(word);
        int start = (int)output.Position;
        output.Write(type);
        output.Write(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(word, Checksums.Crc32(output.GetBuffer().AsSpan(start, bytes.Length + 4)));
        output.Write(word);
    }

    internal static RgbaImage Read(ReadOnlySpan<byte> input, int limit)
    {
        var r = new BinarySpanReader(input, ByteOrder.Big);
        r.Seek(8);
        ReadOnlySpan<byte> palette = default, transparency = default;
        int width = 0, height = 0, depth = 0, type = 0, channels = 0, interlace = 0, length = 0;
        using var data = new MemoryStream();
        ReadOnlySpan<byte> singleChunk = default;
        bool ended = false;
        while (true)
        {
            int size = r.ReadInt32();
            var tag = r.ReadBytes(4);
            var bytes = r.ReadBytes(size);
            uint checksum = Checksums.Crc32(input.Slice(r.Position - size - 4, size + 4));
            Require(checksum == r.ReadUInt32(), "Invalid PNG chunk CRC.");
            if (length == 0)
            {
                Require(tag.SequenceEqual("IHDR"u8) && size == 13, "Missing PNG header.");
                width = BinaryPrimitives.ReadInt32BigEndian(bytes);
                height = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
                length = ImageCodec.Size(width, height, limit);
                depth = bytes[8];
                type = bytes[9];
                channels = type switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                interlace = bytes[12];
                Require(channels != 0 && (depth == 8 || depth == 16 && type != 3 || type is 0 or 3 && depth is 1 or 2 or 4)
                    && bytes[10] == 0 && bytes[11] == 0 && interlace <= 1, "Invalid PNG image format.");
            }
            else if (tag.SequenceEqual("IDAT"u8))
            {
                Require(!ended && (type != 3 || !palette.IsEmpty), "Invalid PNG data order.");
                if (data.Length == 0 && singleChunk.IsEmpty)
                    singleChunk = bytes;
                else
                {
                    if (!singleChunk.IsEmpty)
                    {
                        data.Write(singleChunk);
                        singleChunk = default;
                    }
                    data.Write(bytes);
                }
            }
            else if (tag.SequenceEqual("IEND"u8))
            {
                Require(size == 0 && (data.Length >= 6 || singleChunk.Length >= 6), "Missing PNG data.");
                break;
            }
            else
            {
                ended |= data.Length != 0 || !singleChunk.IsEmpty;
                if (tag.SequenceEqual("PLTE"u8))
                {
                    Require(!ended && palette.IsEmpty && size is > 0 and <= 768 && size % 3 == 0, "Invalid PNG palette.");
                    palette = bytes;
                }
                else if (tag.SequenceEqual("tRNS"u8))
                {
                    Require(!ended && transparency.IsEmpty && (type == 0 && size == 2 || type == 2 && size == 6 ||
                        type == 3 && size > 0 && size <= palette.Length / 3), "Invalid PNG transparency.");
                    transparency = bytes;
                }
                else
                    Require((tag[0] & 32) != 0, "Unknown critical PNG chunk.");
            }
        }
#if NET11_0_OR_GREATER
        // ZLibDecoder verifies Adler-32 and reports the exact end of the frame.
        using var z = new ZLibDecoder();
        ReadOnlySpan<byte> remaining = singleChunk.IsEmpty ? data.GetBuffer().AsSpan(0, (int)data.Length) : singleChunk;
        OperationStatus status = OperationStatus.DestinationTooSmall;
#else
        if (!singleChunk.IsEmpty) data.Write(singleChunk);
        data.Position = 0;
        using var z = new ZLibStream(data, CompressionMode.Decompress);
        uint adler = 1;
#endif
        var output = new byte[length];
        ReadOnlySpan<byte> passes = [0, 0, 8, 8, 4, 0, 8, 8, 0, 4, 4, 8, 2, 0, 4, 4, 0, 2, 2, 4, 1, 0, 2, 2, 0, 1, 1, 2, 0, 0, 1, 1];
        Span<ushort> samples = stackalloc ushort[4];
        int bits = channels * depth;
        for (int pass = interlace == 0 ? 28 : 0; pass < (interlace == 0 ? 32 : 28); pass += 4)
        {
            int left = passes[pass], top = passes[pass + 1], dx = passes[pass + 2], dy = passes[pass + 3];
            if (left >= width || top >= height)
                continue;
            int columns = (width - left + dx - 1) / dx;
            int pitch = checked((int)(((long)columns * bits + 7) / 8));
            Require(pitch <= limit, "PNG row exceeds the byte limit.");
            var row = new byte[pitch + 1];
            var previous = new byte[pitch + 1];
            for (int y = top; y < height; y += dy)
            {
#if NET11_0_OR_GREATER
                Require(status == OperationStatus.DestinationTooSmall, "Missing PNG scanline.");
                status = z.Decompress(remaining, row, out int consumed, out int written);
                Require(written == row.Length, "Truncated PNG scanline.");
                remaining = remaining[consumed..];
#else
                z.ReadExactly(row);
                adler = Checksums.Adler32(row, adler);
#endif
                Unfilter(row.AsSpan(1), previous.AsSpan(1), (bits + 7) / 8, row[0]);
                if (type == 6 && depth == 8 && dx == 1)
                {
                    row.AsSpan(1).CopyTo(output.AsSpan(y * pitch, pitch));
                    (row, previous) = (previous, row);
                    continue;
                }
                int sample = 0;
                for (int x = left; x < width; x += dx)
                {
                    for (int c = 0; c < channels; c++, sample++)
                    {
                        samples[c] = depth switch
                        {
                            16 => BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(1 + sample * 2)),
                            8 => row[sample + 1],
                            _ => (ushort)(row[1 + sample * depth / 8] >> (8 - depth - sample * depth % 8) & ((1 << depth) - 1))
                        };
                    }
                    var p = output.AsSpan((y * width + x) * 4, 4);
                    int index = samples[0];
                    if (type == 3)
                    {
                        Require(index * 3 < palette.Length, "Invalid PNG palette index.");
                        palette.Slice(index * 3, 3).CopyTo(p);
                        p[3] = index < transparency.Length ? transparency[index] : (byte)255;
                    }
                    else
                    {
                        bool transparent = !transparency.IsEmpty;
                        for (int c = 0; c < channels; c++)
                        {
                            if (transparent)
                                transparent = samples[c] == BinaryPrimitives.ReadUInt16BigEndian(transparency[(2 * c)..]);
                            p[c] = depth == 16 ? (byte)(samples[c] >> 8) : PixelMath.Expand(samples[c], (1u << depth) - 1);
                        }
                        p[3] = type == 4 ? p[1] : type == 6 ? p[3] : transparent ? (byte)0 : (byte)255;
                        if (type is 0 or 4)
                            p[1] = p[2] = p[0];
                    }
                }
                (row, previous) = (previous, row);
            }
        }
#if NET11_0_OR_GREATER
        if (status == OperationStatus.DestinationTooSmall)
        {
            status = z.Decompress(remaining, stackalloc byte[1], out int consumed, out int written);
            Require(written == 0, "Extra PNG scanlines.");
            remaining = remaining[consumed..];
        }
        Require(status == OperationStatus.Done && remaining.IsEmpty, "Invalid PNG compressed size or checksum.");
#else
        Require(z.ReadByte() == -1 && adler == BinaryPrimitives.ReadUInt32BigEndian(data.GetBuffer().AsSpan((int)data.Length - 4)),
            "Invalid PNG decompressed size or checksum.");
#endif
        return RgbaImage.FromOwned(width, height, output);
    }

    private static void Unfilter(Span<byte> row, ReadOnlySpan<byte> previous, int stride, int filter)
    {
        Require(filter <= 4, "Invalid PNG row filter.");
        if (filter == 0)
            return;
        if (filter == 1)
        {
            for (int i = stride; i < row.Length; i++)
                row[i] += row[i - stride];
            return;
        }
        if (filter == 2)
        {
            for (int i = 0; i < row.Length; i++)
                row[i] += previous[i];
            return;
        }
        if (stride == 4 && Vector128.IsHardwareAccelerated)
        {
            // Reconstruct RGBA in parallel, carrying only the previous pixel.
            var pixels = MemoryMarshal.Cast<byte, uint>(row);
            var above = MemoryMarshal.Cast<byte, uint>(previous);
            var left = Vector128<short>.Zero;
            var corner = left;
            for (int i = 0; i < pixels.Length; i++)
            {
                var up = Vector128.WidenLower(Vector128.CreateScalar(above[i]).AsByte()).AsInt16();
                var residual = Vector128.WidenLower(Vector128.CreateScalar(pixels[i]).AsByte()).AsInt16();
                var sum = left + up;
                var prediction = sum >> 1;
                if (filter == 4)
                {
                    var lo = Vector128.Min(left, up);
                    var hi = Vector128.Max(left, up);
                    var limit = corner + corner + corner - sum;
                    prediction = Vector128.ConditionalSelect(Vector128.LessThanOrEqual(limit, lo), hi,
                        Vector128.ConditionalSelect(Vector128.GreaterThanOrEqual(limit, hi), lo, corner));
                }
                left = (prediction + residual) & Vector128.Create((short)255);
                pixels[i] = Vector128.Narrow(left, Vector128<short>.Zero).AsUInt32()[0];
                corner = up;
            }
            return;
        }
        for (int i = 0; i < row.Length; i++)
        {
            int a = i < stride ? 0 : row[i - stride], b = previous[i], c = i < stride ? 0 : previous[i - stride];
            int prediction = filter == 3 ? (a + b) / 2 : Paeth(a, b, c);
            row[i] = (byte)(row[i] + prediction);
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        // The diagonal wins only in the middle third of the interval between left and up.
        int lo = Math.Min(a, b), hi = Math.Max(a, b);
        int threshold = 3 * c - a - b;
        return threshold <= lo ? hi : threshold >= hi ? lo : c;
    }
}
