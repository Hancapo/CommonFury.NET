using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using CommonFury.Numerics;

namespace CommonFury.Textures;

internal static partial class BcCodec
{
    internal static void Decode(ReadOnlySpan<byte> input, int width, int height, TextureFormat format,
        Span<byte> output, bool floatRgb = false)
    {
        format = TextureFormats.Linear(format);
        TextureFormats.TryUnit(format, out int size, out _);
        int stride = floatRgb ? 12 : 4;
        Span<byte> tile = stackalloc byte[16 * 12];
        for (int y = 0; y < height; y += 4)
            for (int x = 0; x < width; x += 4)
            {
                ReadOnlySpan<byte> block = input[..size];
                input = input[size..];
                if (format == TextureFormat.BC7Unorm)
                    DecodeBc7(block, tile[..64]);
                else if (TextureFormats.IsBc6H(format))
                    DecodeBc6(block, tile, format == TextureFormat.BC6HSf16, floatRgb);
                else
                    DecodeClassic(block, tile[..64], format);

                int count = Math.Min(4, width - x) * stride;
                for (int row = 0; row < 4 && y + row < height; row++)
                    tile.Slice(row * 4 * stride, count).CopyTo(output[(((y + row) * width + x) * stride)..]);
            }
    }

    internal static void EncodeMip(ReadOnlySpan<byte> input, int width, int height, TextureEncodingOptions options, Span<byte> output)
    {
        var format = TextureFormats.Linear(options.Format);
        TextureFormats.TryUnit(format, out int size, out _);
        bool hdr = TextureFormats.IsBc6H(format);
        int stride = hdr ? 12 : 4;
        Span<byte> tile = stackalloc byte[16 * 12];
        for (int y = 0; y < height; y += 4)
            for (int x = 0; x < width; x += 4)
            {
                if (!hdr && x + 4 <= width && y + 4 <= height)
                {
                    int offset = (y * width + x) * 4, pitch = width * 4;
                    input.Slice(offset, 16).CopyTo(tile);
                    input.Slice(offset + pitch, 16).CopyTo(tile[16..]);
                    input.Slice(offset + pitch * 2, 16).CopyTo(tile[32..]);
                    input.Slice(offset + pitch * 3, 16).CopyTo(tile[48..]);
                }
                else
                {
                    int count = Math.Min(4, width - x) * stride;
                    for (int row = 0; row < 4; row++)
                    {
                        int offset = (Math.Min(height - 1, y + row) * width + x) * stride;
                        var line = tile.Slice(row * 4 * stride, 4 * stride);
                        input.Slice(offset, count).CopyTo(line);
                        for (int i = count; i < line.Length; i += stride)
                            line.Slice(count - stride, stride).CopyTo(line[i..]);
                    }
                }
                var block = output[..size];
                if (hdr)
                    EncodeBc6(tile, block, format == TextureFormat.BC6HSf16);
                else if (format == TextureFormat.BC7Unorm)
                    EncodeBc7(tile[..64], block, options.Quality);
                else
                    EncodeClassic(tile[..64], block, format, options);
                output = output[size..];
            }
    }

    private static void DecodeClassic(ReadOnlySpan<byte> block, Span<byte> tile, TextureFormat format)
    {
        if (format is TextureFormat.BC4Unorm or TextureFormat.BC5Unorm)
        {
            DecodeChannel(block, tile, true);
            if (format == TextureFormat.BC5Unorm)
                DecodeChannel(block[8..], tile[1..], true);
            for (int i = 0; i < 64; i += 4)
            {
                if (format == TextureFormat.BC4Unorm)
                    tile[i + 1] = tile[i + 2] = tile[i];
                else
                    tile[i + 2] = 0;
                tile[i + 3] = 255;
            }
            return;
        }

        var color = block[^8..];
        int a = BinaryPrimitives.ReadUInt16LittleEndian(color), b = BinaryPrimitives.ReadUInt16LittleEndian(color[2..]);
        Span<byte> palette = stackalloc byte[16];
        ColorPalette(a, b, format == TextureFormat.BC1Unorm && a <= b, palette);
        uint indices = BinaryPrimitives.ReadUInt32LittleEndian(color[4..]);
        for (int i = 0; i < 16; i++, indices >>= 2)
        {
            palette.Slice((int)(indices & 3) * 4, 4).CopyTo(tile[(i * 4)..]);
            if (format == TextureFormat.BC2Unorm)
                tile[i * 4 + 3] = (byte)(((block[i / 2] >> ((i & 1) * 4)) & 15) * 17);
        }
        if (format == TextureFormat.BC3Unorm)
            DecodeChannel(block, tile[3..], false);
    }

    private static void ColorPalette(int a, int b, bool transparent, Span<byte> palette)
    {
        // Keep the 565 divisors constant for each channel.
        Fill(a >> 11, b >> 11, 31, transparent, palette);
        Fill(a >> 5, b >> 5, 63, transparent, palette[1..]);
        Fill(a, b, 31, transparent, palette[2..]);
        palette[3] = palette[7] = palette[11] = 255;
        palette[15] = transparent ? (byte)0 : (byte)255;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Fill(int a, int b, uint max, bool transparent, Span<byte> channel)
        {
            uint x = (uint)a & max, y = (uint)b & max;
            channel[0] = PixelMath.Expand(x, max);
            channel[4] = PixelMath.Expand(y, max);
            channel[8] = transparent ? PixelMath.Expand(x + y, 2 * max) : PixelMath.Expand(2 * x + y, 3 * max);
            channel[12] = transparent ? (byte)0 : PixelMath.Expand(x + 2 * y, 3 * max);
        }
    }

    private static void ChannelPalette(byte a, byte b, bool precise, Span<byte> palette)
    {
        palette[0] = a;
        palette[1] = b;
        palette[6] = 0;
        palette[7] = 255;
        if (a > b)
        {
            for (int i = 1; i < 7; i++)
                palette[i + 1] = (byte)(((7 - i) * a + i * b + (precise ? 3 : 0)) / 7);
        }
        else
        {
            for (int i = 1; i < 5; i++)
                palette[i + 1] = (byte)(((5 - i) * a + i * b + (precise ? 2 : 0)) / 5);
        }
    }

    private static void DecodeChannel(ReadOnlySpan<byte> block, Span<byte> output, bool precise)
    {
        Span<byte> palette = stackalloc byte[8];
        ChannelPalette(block[0], block[1], precise, palette);
        ulong indices = BinaryPrimitives.ReadUInt64LittleEndian(block) >> 16;
        for (int i = 0; i < 16; i++, indices >>= 3)
            output[4 * i] = palette[(int)(indices & 7)];
    }
}
