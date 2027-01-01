using System.Buffers.Binary;
using System.Numerics;
using CommonFury.Binary;
using CommonFury.Numerics;
using static CommonFury.Binary.BinaryLayout;

namespace CommonFury.Textures;

internal static class ImageCodec
{
    internal static RgbaImage Read(ReadOnlySpan<byte> input, int limit)
    {
        try
        {
            if (input.StartsWith(PngCodec.Signature))
                return PngCodec.Read(input, limit);
            if (input.StartsWith("BM"u8))
                return ReadBmp(input, limit);
            if (input.Length >= 2 && input[0] == 255 && input[1] == 216)
                return JpegCodec.Read(input, limit);
            return ReadTga(input, limit);
        }
        catch (OverflowException ex) { throw new InvalidDataException("Invalid image dimensions or offset.", ex); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated image.", ex); }
    }

    internal static int Size(int width, int height, int limit)
    {
        Require(width > 0 && height > 0 && (long)width * height <= Math.Min(limit, Array.MaxLength) / 4,
            "Invalid dimensions or decoded image exceeds the byte limit.");
        return width * height * 4;
    }

    internal static byte[] Write(RgbaImage image, ImageFileFormat format, int quality)
    {
        if (format == ImageFileFormat.Png)
            return PngCodec.Write(image);
        if (format is ImageFileFormat.Tga or ImageFileFormat.Jpeg && Math.Max(image.Width, image.Height) > ushort.MaxValue)
            throw new InvalidOperationException("JPEG and TGA dimensions cannot exceed 65535.");
        if (format == ImageFileFormat.Jpeg)
            return JpegCodec.Write(image, quality);
        bool bmp = format == ImageFileFormat.Bmp;
        int offset = bmp ? 122 : 18;
        var bytes = new byte[checked(offset + image.Pixels.Length)];
        var w = new BinarySpanWriter(bytes);
        if (bmp)
        {
            w.WriteBytes("BM"u8);
            w.WriteInt32(bytes.Length);
            w.WriteInt32(0);
            w.WriteInt32(offset);
            w.WriteInt32(108);
            w.WriteInt32(image.Width);
            w.WriteInt32(image.Height);
            w.WriteUInt16(1);
            w.WriteUInt16(32);
            w.WriteInt32(3);
            w.WriteInt32(image.Pixels.Length);
            w.Seek(54);
            w.WriteUInt32(0xff0000);
            w.WriteUInt32(0xff00);
            w.WriteUInt32(0xff);
            w.WriteUInt32(0xff000000);
            w.WriteUInt32(0x73524742);
        }
        else
        {
            bytes[2] = 2;
            w.Seek(12);
            w.WriteUInt16((ushort)image.Width);
            w.WriteUInt16((ushort)image.Height);
            w.WriteByte(32);
            w.WriteByte(0x28);
        }
        int pitch = image.Width * 4;
        for (int y = 0; y < image.Height; y++)
        {
            int source = (bmp ? image.Height - 1 - y : y) * pitch;
            PixelCodec.Encode(image.Pixels.Slice(source, pitch), TextureFormat.B8G8R8A8Unorm, bytes.AsSpan(offset + y * pitch, pitch));
        }
        return bytes;
    }

    private static RgbaImage ReadBmp(ReadOnlySpan<byte> input, int limit)
    {
        var r = new BinarySpanReader(input);
        r.Seek(10);
        int offset = r.ReadInt32(), header = r.ReadInt32();
        Require(header is 12 or 40 or 52 or 56 or 108 or 124, "Unsupported BMP header.");
        int width = header == 12 ? r.ReadUInt16() : r.ReadInt32();
        int signedHeight = header == 12 ? r.ReadUInt16() : r.ReadInt32();
        int height = Math.Abs(signedHeight), length = Size(width, height, limit);
        Require(r.ReadUInt16() == 1, "Invalid BMP plane count.");
        int depth = r.ReadUInt16(), compression = header == 12 ? 0 : r.ReadInt32();
        Require(depth is 1 or 4 or 8 or 16 or 24 or 32 && (compression == 0 || compression == 3 && depth is 16 or 32),
            "Unsupported BMP pixel encoding.");
        r.Seek(14 + header);
        ReadOnlySpan<byte> palette = default;
        int entry = header == 12 ? 3 : 4;
        Span<uint> masks = stackalloc uint[4];
        masks.Clear();
        if (depth <= 8)
        {
            int count = header == 12 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(input[46..]);
            if (count == 0)
                count = 1 << depth;
            Require(count > 0 && count <= 1 << depth, "Invalid BMP palette size.");
            palette = r.ReadBytes(count * entry);
        }
        else if (compression == 3)
        {
            r.Seek(54);
            uint used = 0;
            for (int c = 0; c < (header >= 56 ? 4 : 3); c++)
            {
                uint mask = masks[c] = r.ReadUInt32();
                uint range = mask >> BitOperations.TrailingZeroCount(mask);
                Require((c == 3 || mask != 0) && (mask & used) == 0 && ((ulong)mask >> depth) == 0 &&
                    (range & (range + 1)) == 0 && range <= 65535, "Invalid BMP channel mask.");
                used |= mask;
            }
        }
        else if (depth == 16)
        {
            masks[0] = 0x7c00;
            masks[1] = 0x3e0;
            masks[2] = 31;
        }

        int pitch = checked((int)(((long)width * depth + 31) / 32 * 4));
        Require(offset >= Math.Max(14 + header, r.Position) && (long)pitch * height <= input.Length - (long)offset, "Truncated BMP.");
        var output = new byte[length];
        bool anyAlpha = false;
        for (int y = 0; y < height; y++)
        {
            var row = input.Slice(offset + pitch * (signedHeight < 0 ? y : height - 1 - y), pitch);
            if (depth == 32 && masks.SequenceEqual([0xff0000u, 0xff00u, 0xffu, 0xff000000u]))
            {
                PixelCodec.Decode(row, TextureFormat.B8G8R8A8Unorm, output.AsSpan(y * pitch, pitch));
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                var p = output.AsSpan((y * width + x) * 4, 4);
                if (depth <= 8)
                {
                    int index = row[x * depth / 8] >> (8 - depth - (x * depth % 8)) & ((1 << depth) - 1);
                    Require(index * entry < palette.Length, "Invalid BMP palette index.");
                    Bgr(palette.Slice(index * entry, 3), p);
                }
                else if (masks[0] != 0)
                {
                    uint word = depth == 16 ? BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 2)..]) : BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 4)..]);
                    for (int c = 0; c < 4; c++)
                    {
                        int shift = BitOperations.TrailingZeroCount(masks[c]);
                        p[c] = masks[c] == 0 ? (byte)255 : PixelMath.Expand((word & masks[c]) >> shift, masks[c] >> shift);
                    }
                }
                else
                {
                    Bgr(row.Slice(x * (depth / 8), depth / 8), p);
                    anyAlpha |= p[3] != 0;
                }
            }
        }
        if (depth == 32 && compression == 0 && !anyAlpha)
            for (int i = 3; i < length; i += 4)
                output[i] = 255;
        return RgbaImage.FromOwned(width, height, output);
    }

    private static RgbaImage ReadTga(ReadOnlySpan<byte> input, int limit)
    {
        var r = new BinarySpanReader(input);
        int id = r.ReadByte(), map = r.ReadByte(), type = r.ReadByte();
        int first = r.ReadUInt16(), colors = r.ReadUInt16(), paletteDepth = r.ReadByte();
        r.Seek(12);
        int width = r.ReadUInt16(), height = r.ReadUInt16(), depth = r.ReadByte(), flags = r.ReadByte();
        int length = Size(width, height, limit);
        bool indexed = type is 1 or 9, gray = type is 3 or 11;
        Require((flags & 192) == 0 && (indexed ? map == 1 && colors > 0 && depth is 8 or 16 && paletteDepth is 15 or 16 or 24 or 32
            : map == 0 && (gray ? depth is 8 or 16 : type is 2 or 10 && depth is 15 or 16 or 24 or 32)), "Invalid TGA header.");
        int stride = (depth + 7) / 8, entry = (paletteDepth + 7) / 8;
        r.ReadBytes(id);
        var palette = indexed ? r.ReadBytes(colors * entry) : default;
        int count = length / 4;
        Require((type < 8 ? (long)count * stride : ((count + 127L) / 128) * (1 + stride)) <= r.Remaining, "Truncated TGA.");
        var output = new byte[length];
        int i = 0;
        while (i < count)
        {
            int packet = type < 8 ? 0 : r.ReadByte();
            int end = i + (packet & 127) + 1;
            Require(end <= count, "Invalid TGA packet length.");
            var sample = r.ReadBytes(stride);
            for (; i < end; i++)
            {
                int x = i % width, y = i / width;
                if ((flags & 16) != 0)
                    x = width - 1 - x;
                if ((flags & 32) == 0)
                    y = height - 1 - y;
                var p = output.AsSpan((y * width + x) * 4, 4);
                var data = sample;
                if (indexed)
                {
                    int index = (stride == 1 ? sample[0] : BinaryPrimitives.ReadUInt16LittleEndian(sample)) - first;
                    Require((uint)index < colors, "Invalid TGA palette index.");
                    data = palette.Slice(index * entry, entry);
                }
                if (gray)
                {
                    p.Fill(data[0]);
                    p[3] = stride == 1 ? (byte)255 : data[1];
                }
                else if (data.Length == 2)
                {
                    PixelCodec.Decode(data, TextureFormat.B5G5R5A1Unorm, p);
                    if ((flags & 15) == 0)
                        p[3] = 255;
                }
                else
                    Bgr(data, p);
                if (packet < 128 && i + 1 < end)
                    sample = r.ReadBytes(stride);
            }
        }
        return RgbaImage.FromOwned(width, height, output);
    }

    private static void Bgr(ReadOnlySpan<byte> bgr, Span<byte> pixel)
    {
        pixel[0] = bgr[2];
        pixel[1] = bgr[1];
        pixel[2] = bgr[0];
        pixel[3] = bgr.Length == 4 ? bgr[3] : (byte)255;
    }
}
