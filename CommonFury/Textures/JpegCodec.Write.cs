using System.Buffers;
using System.Numerics;

namespace CommonFury.Textures;

internal static partial class JpegCodec
{
    private static ReadOnlySpan<byte> Luma => [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55,
        14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];
    private static ReadOnlySpan<byte> Chroma => [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];
    private static ReadOnlySpan<byte> DcTable => [
        0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
    ];
    private static ReadOnlySpan<byte> AcTable => [
        0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125,
        1, 2, 3, 0, 4, 17, 5, 18, 33, 49, 65, 6, 19, 81, 97, 7,
        34, 113, 20, 50, 129, 145, 161, 8, 35, 66, 177, 193, 21, 82, 209, 240,
        36, 51, 98, 114, 130, 9, 10, 22, 23, 24, 25, 26, 37, 38, 39, 40,
        41, 42, 52, 53, 54, 55, 56, 57, 58, 67, 68, 69, 70, 71, 72, 73,
        74, 83, 84, 85, 86, 87, 88, 89, 90, 99, 100, 101, 102, 103, 104, 105,
        106, 115, 116, 117, 118, 119, 120, 121, 122, 131, 132, 133, 134, 135, 136, 137,
        138, 146, 147, 148, 149, 150, 151, 152, 153, 154, 162, 163, 164, 165, 166, 167,
        168, 169, 170, 178, 179, 180, 181, 182, 183, 184, 185, 186, 194, 195, 196, 197,
        198, 199, 200, 201, 202, 210, 211, 212, 213, 214, 215, 216, 217, 218, 225, 226,
        227, 228, 229, 230, 231, 232, 233, 234, 241, 242, 243, 244, 245, 246, 247, 248,
        249, 250,
    ];

    internal static byte[] Write(RgbaImage image, int quality)
    {
        using var stream = new MemoryStream();
        stream.Write([255, 216, 255, 224, 0, 16, 74, 70, 73, 70, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        int scale = quality < 50 ? 5000 / quality : 200 - 2 * quality;
        var quant = new byte[128];
        stream.Write([255, 219, 0, 132]);
        for (int t = 0; t < 2; t++)
        {
            stream.WriteByte((byte)t);
            var table = t == 0 ? Luma : Chroma;
            for (int i = 0; i < 64; i++)
            {
                int q = Math.Clamp((table[Zigzag[i]] * scale + 50) / 100, 1, 255);
                quant[t * 64 + i] = (byte)q;
                stream.WriteByte((byte)q);
            }
        }
        int w = image.Width, h = image.Height;
        stream.Write([255, 192, 0, 17, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 3, 1, 17, 0, 2, 17, 1, 3, 17, 1]);
        stream.Write([255, 196, 0, 210, 0]);
        stream.Write(DcTable);
        stream.WriteByte(16);
        stream.Write(AcTable);
        stream.Write([255, 218, 0, 12, 3, 1, 0, 2, 0, 3, 0, 0, 63, 0]);
        var writer = new EntropyWriter(stream);
        // Transform independent MCUs in parallel. Only the entropy pass depends on
        // the preceding DC predictor. Bound the staging buffer to 1.5 MiB.
        const int mcuSize = 3 * 64;
        int columns = (w + 7) / 8;
        int count = checked(columns * ((h + 7) / 8));
        int batch = Math.Min(count, 4096);
        var blocks = ArrayPool<short>.Shared.Rent(batch * mcuSize);
        Span<int> previous = stackalloc int[3];
        previous.Clear();
        try
        {
            for (int start = 0; start < count; start += batch)
            {
                int length = Math.Min(batch, count - start);
                TextureCodec.ForBatches(length, (long)length * mcuSize, new(), (from, to) =>
                {
                    Span<double> samples = stackalloc double[mcuSize];
                    Span<double> coefficients = stackalloc double[64];
                    for (int m = from; m < to; m++)
                    {
                        int x = (start + m) % columns * 8, y = (start + m) / columns * 8;
                        for (int i = 0; i < 64; i++)
                        {
                            int offset = 4 * (Math.Min(h - 1, y + i / 8) * w + Math.Min(w - 1, x + i % 8));
                            var rgb = image.Pixels[offset..];
                            samples[i] = .299 * rgb[0] + .587 * rgb[1] + .114 * rgb[2] - 128;
                            samples[64 + i] = -.168736 * rgb[0] - .331264 * rgb[1] + .5 * rgb[2];
                            samples[128 + i] = .5 * rgb[0] - .418688 * rgb[1] - .081312 * rgb[2];
                        }
                        for (int c = 0; c < 3; c++)
                        {
                            Transform(samples[(64 * c)..], coefficients, inverse: false);
                            var block = blocks.AsSpan(m * mcuSize + c * 64, 64);
                            for (int k = 0; k < 64; k++)
                                block[k] = (short)Math.Round(coefficients[Zigzag[k]] / quant[(c == 0 ? 0 : 64) + k]);
                        }
                    }
                });
                for (int m = 0; m < length; m++)
                    for (int c = 0; c < 3; c++)
                    {
                        var block = blocks.AsSpan(m * mcuSize + c * 64, 64);
                        writer.Value(DcCodes, 0, block[0] - previous[c]);
                        previous[c] = block[0];
                        int run = 0;
                        for (int k = 1; k < 64; k++)
                        {
                            if (block[k] == 0)
                            {
                                run++;
                                continue;
                            }
                            while (run >= 16)
                            {
                                writer.Symbol(AcCodes[240]);
                                run -= 16;
                            }
                            writer.Value(AcCodes, run, block[k]);
                            run = 0;
                        }
                        if (run != 0)
                            writer.Symbol(AcCodes[0]);
                    }
            }
        }
        finally { ArrayPool<short>.Shared.Return(blocks); }
        writer.Finish();
        stream.Write([255, 217]);
        return stream.ToArray();
    }

    private static readonly int[] DcCodes = Codes(DcTable), AcCodes = Codes(AcTable);

    private static int[] Codes(ReadOnlySpan<byte> table)
    {
        var codes = new int[256];
        int symbol = 16, code = 0;
        for (int n = 1; n <= 16; n++, code <<= 1)
            for (int i = 0; i < table[n - 1]; i++)
                codes[table[symbol++]] = (code++ << 5) | n;
        return codes;
    }

    private sealed class EntropyWriter(Stream stream)
    {
        private uint bits;
        private int pending;

        internal void Value(int[] codes, int run, int value)
        {
            int width = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(value));
            Symbol(codes[run * 16 + width]);
            Put(value < 0 ? value + (1 << width) - 1 : value, width);
        }

        internal void Symbol(int code) => Put(code >> 5, code & 31);
        internal void Finish() => Put(127, 7);

        private void Put(int value, int width)
        {
            bits = (bits << width) | (uint)value;
            pending += width;
            while (pending >= 8)
            {
                pending -= 8;
                byte b = (byte)(bits >> pending);
                stream.WriteByte(b);
                if (b == 255)
                    stream.WriteByte(0);
            }
        }
    }
}
