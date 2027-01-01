using System.Runtime.InteropServices;

namespace CommonFury.Textures;

public static partial class TextureCodec
{
    // BC6H has no alpha. Drop it before filtering so transparent RGB still contributes.
    private static byte[] FloatRgb(RgbaImage image)
    {
        var pixels = new byte[FloatByteCount(image.Width, image.Height, 3)];
        var rgb = MemoryMarshal.Cast<byte, float>(pixels.AsSpan());
        var rgba = image.Pixels;
        for (int i = 0, j = 0; i < rgba.Length; i += 4, j += 3)
        {
            rgb[j] = rgba[i] / 255f;
            rgb[j + 1] = rgba[i + 1] / 255f;
            rgb[j + 2] = rgba[i + 2] / 255f;
        }
        return pixels;
    }

    internal static int FloatByteCount(int width, int height, int channels)
    {
        if ((long)width * height > RgbaImage.DefaultMaximumBytes / (channels * sizeof(float)))
            throw new ArgumentException("Float image exceeds the supported allocation limit.");
        return width * height * channels * sizeof(float);
    }

    internal static ReadOnlyMemory<byte> DecodeFloat(TextureSurface surface, int targetChannels,
        int level = 0, int array = 0, int face = 0, int z = 0)
    {
        var mip = surface.GetSubresource(level, array, face).Mip;
        var encoded = surface.GetEncodedSlice(level, array, face, z);
        int channels = PixelCodec.FloatChannels(surface.Format);
        int length = FloatByteCount(mip.Width, mip.Height, channels);
        ReadOnlyMemory<byte> pixels;
        if (TextureFormats.IsBc6H(surface.Format))
        {
            var rgb = new byte[length];
            DecodeBlocks(encoded, mip, surface.Format, rgb, floatRgb: true);
            pixels = rgb;
        }
        else
            pixels = PixelCodec.DecodeFloat(encoded, surface.Format);
        if (channels == targetChannels)
            return pixels;

        var converted = new byte[FloatByteCount(mip.Width, mip.Height, targetChannels)];
        var source = MemoryMarshal.Cast<byte, float>(pixels.Span);
        var target = MemoryMarshal.Cast<byte, float>(converted.AsSpan());
        for (int i = 0, j = 0; i < source.Length; i += channels, j += targetChannels)
        {
            target[j] = source[i];
            if (targetChannels >= 2)
                target[j + 1] = channels == 1 ? source[i] : source[i + 1];
            if (targetChannels >= 3)
                target[j + 2] = channels == 1 ? source[i] : channels == 2 ? 0 : source[i + 2];
            if (targetChannels == 4)
                target[j + 3] = 1;
        }
        return converted;
    }

    internal static void EncodeFloat(ReadOnlyMemory<byte> pixels, int width, int height,
        TextureEncodingOptions options, Memory<byte> output)
    {
        if (!TextureFormats.IsBc6H(options.Format))
        {
            PixelCodec.EncodeFloat(pixels.Span, options.Format, output.Span);
            return;
        }

        int blockRows = (height + 3) / 4, pitch = TextureLayout.RowPitch(width, options.Format);
        int step = RowsPerStrip(width, options.Format);
        if (blockRows <= step || options.MaxDegreeOfParallelism == 1)
        {
            BcCodec.EncodeMip(pixels.Span, width, height, options, output.Span);
            return;
        }
        For(0, (blockRows + step - 1) / step, new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism }, index =>
        {
            int row = index * step, rows = Math.Min(step, blockRows - row);
            int y = row * 4, h = Math.Min(rows * 4, height - y), stride = width * 3 * sizeof(float);
            BcCodec.EncodeMip(pixels.Span.Slice(y * stride, h * stride), width, h, options, output.Span.Slice(row * pitch, rows * pitch));
        });
    }

    internal static TextureSurface EncodeFloatChain(ReadOnlyMemory<byte> pixels, int width, int height,
        TextureEncodingOptions options, TextureMip[] layout, ReadOnlySpan<byte> firstMip = default)
    {
        int length = checked(layout[^1].Offset + layout[^1].Length);
        if (length > RgbaImage.DefaultMaximumBytes)
            throw new ArgumentException("Encoded mip chain exceeds the supported allocation limit.");
        var data = new byte[length];
        firstMip.CopyTo(data);
        int channels = PixelCodec.FloatChannels(options.Format);
        var resize = options.MipResizeOptions;
        for (int level = firstMip.IsEmpty ? 0 : 1; level < layout.Length; level++)
        {
            var mip = layout[level];
            ReadOnlyMemory<byte> plane = level == 0 ? pixels
                : ImageResampler.Resize(pixels, width, height, mip.Width, mip.Height, resize, channels, options.MaxDegreeOfParallelism);
            EncodeFloat(plane, mip.Width, mip.Height, options, data.AsMemory(mip.Offset, mip.Length));
        }
        return new(width, height, options.Format, layout.Length, data);
    }
}
