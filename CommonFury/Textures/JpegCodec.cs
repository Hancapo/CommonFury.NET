using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using CommonFury.Binary;
using static CommonFury.Binary.BinaryLayout;

namespace CommonFury.Textures;

internal static partial class JpegCodec
{
    private static ReadOnlySpan<byte> Zigzag =>
    [
        0,1,8,16,9,2,3,10,17,24,32,25,18,11,4,5,
        12,19,26,33,40,48,41,34,27,20,13,6,7,14,21,28,
        35,42,49,56,57,50,43,36,29,22,15,23,30,37,44,51,
        58,59,52,45,38,31,39,46,53,60,61,54,47,55,62,63
    ];

    private static readonly double[] Basis = CreateBasis(false), Inverse = CreateBasis(true);

    private static double[] CreateBasis(bool inverse)
    {
        var result = new double[64];
        for (int u = 0; u < 8; u++)
            for (int x = 0; x < 8; x++)
                result[inverse ? 8 * u + x : 8 * x + u] = u == 0 ? Math.Sqrt(.125) : .5 * Math.Cos((2 * x + 1) * u * Math.PI / 16);
        return result;
    }

    // Apply the orthonormal DCT to rows and columns. Its transpose is the inverse.
    private static void Transform(ReadOnlySpan<double> input, Span<double> output, bool inverse)
    {
        var basis = inverse ? Inverse : Basis;
        var matrix = MemoryMarshal.Cast<double, Vector512<double>>(basis);
        Span<Vector512<double>> rows = stackalloc Vector512<double>[8];
        for (int y = 0; y < 8; y++)
        {
            var row = Vector512<double>.Zero;
            for (int k = 0; k < 8; k++)
                row += input[8 * y + k] * matrix[k];
            rows[y] = row;
        }

        var target = MemoryMarshal.Cast<double, Vector512<double>>(output);
        for (int i = 0; i < 8; i++)
        {
            var row = Vector512<double>.Zero;
            for (int k = 0; k < 8; k++)
                row += basis[8 * k + i] * rows[k];
            target[i] = row;
        }
    }

    private sealed class Component(int id, int h, int v, int quantizer)
    {
        internal readonly int Id = id, H = h, V = v, Quantizer = quantizer;
        internal int Columns, Rows, Pitch, Prediction, Dc, Ac;
        internal short[] Blocks = [];
        internal byte[] Samples = [];
        internal readonly int[] Successive = new int[64];
        internal int[]? Table;

        private int length;
        private bool Pooled => length <= 1 << 20;

        internal void Allocate(int size)
        {
            length = size;
            if (Pooled)
            {
                Blocks = ArrayPool<short>.Shared.Rent(size);
                // Coefficients omitted by the entropy stream must start at zero.
                Blocks.AsSpan(0, size).Clear();
            }
            else
                Blocks = new short[size];
        }

        internal void Release()
        {
            if (!Pooled)
                return;
            if (Blocks.Length != 0)
                ArrayPool<short>.Shared.Return(Blocks);
            if (Samples.Length != 0)
                ArrayPool<byte>.Shared.Return(Samples);
        }

        internal void Reconstruct()
        {
            if (Table is null || Successive[0] == 0)
                throw new InvalidDataException("Missing JPEG component.");
            Samples = Pooled ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
            TextureCodec.ForBatches(length / 64, length, new(), (from, to) =>
            {
                Span<double> input = stackalloc double[64], output = stackalloc double[64];
                for (int start = 64 * from; start < 64 * to; start += 64)
                {
                    for (int k = 0; k < 64; k++)
                        input[Zigzag[k]] = (double)Blocks[start + k] * Table[k];
                    Transform(input, output, inverse: true);
                    int x = start / 64 % Pitch * 8, y = start / 64 / Pitch * 8;
                    for (int i = 0; i < 64; i++)
                        Samples[(y + i / 8) * Pitch * 8 + x + i % 8] = Clamp(output[i] + 128);
                }
            });
            if (Pooled)
                ArrayPool<short>.Shared.Return(Blocks);
            Blocks = [];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal double Sample(int x, int y, int maxH, int maxV)
        {
            if (H == maxH && V == maxV)
                return Samples[y * Pitch * 8 + x];
            // 4:2:0 chroma samples fall a quarter pixel from the luma centers.
            if (2 * H == maxH && 2 * V == maxV)
            {
                int center = (y >> 1) * Pitch * 8;
                int adjacent = Math.Clamp((y >> 1) + ((y & 1) * 2 - 1), 0, Rows - 1) * Pitch * 8;
                int col = x >> 1;
                int neighbor = Math.Clamp(col + ((x & 1) * 2 - 1), 0, Columns - 1);
                return (9 * Samples[center + col] + 3 * (Samples[center + neighbor] + Samples[adjacent + col])
                    + Samples[adjacent + neighbor]) / 16d;
            }
            return Interpolate(x, y, maxH, maxV);
        }

        private double Interpolate(int x, int y, int maxH, int maxV)
        {
            double sx = Math.Clamp((x + .5) * H / maxH - .5, 0, Columns - 1);
            double sy = Math.Clamp((y + .5) * V / maxV - .5, 0, Rows - 1);
            int ix = (int)sx, iy = (int)sy;
            int next = Math.Min(ix + 1, Columns - 1);
            int top = iy * Pitch * 8, bottom = Math.Min(iy + 1, Rows - 1) * Pitch * 8;
            double u = sx - ix, v = sy - iy;
            return (1 - v) * ((1 - u) * Samples[top + ix] + u * Samples[top + next])
                + v * ((1 - u) * Samples[bottom + ix] + u * Samples[bottom + next]);
        }
    }

    private static byte Clamp(double x) => (byte)Math.Clamp(x + .5, 0, 255);

    internal static RgbaImage Read(ReadOnlySpan<byte> input, int limit)
    {
        Component[] components = [];
        try
        {
            return ReadFrame(input, limit, ref components);
        }
        finally
        {
            foreach (var component in components)
                component?.Release();
        }
    }

    private static RgbaImage ReadFrame(ReadOnlySpan<byte> input, int limit, ref Component[] components)
    {
        var reader = new BinarySpanReader(input, ByteOrder.Big);
        reader.Seek(2);
        var quantizers = new int[4][];
        var tables = new Huffman?[8];
        int w = 0, h = 0, maxH = 1, maxV = 1, restart = 0, adobe = -1;
        bool progressive = false;
        while (true)
        {
            Require(reader.ReadByte() == 255, "Invalid JPEG marker.");
            int marker;
            do
                marker = reader.ReadByte();
            while (marker == 255);
            if (marker == 217)
                break;
            var payload = reader.ReadBytes(reader.ReadUInt16() - 2);
            var r = new BinarySpanReader(payload, ByteOrder.Big);
            switch (marker)
            {
                case 192 or 193 or 194:
                    Require(components.Length == 0 && r.ReadByte() == 8, "Unsupported JPEG frame.");
                    progressive = marker == 194;
                    h = r.ReadUInt16();
                    w = r.ReadUInt16();
                    ImageCodec.Size(w, h, limit);
                    int count = r.ReadByte();
                    Require(count is 1 or 3 or 4, "Unsupported JPEG component count.");
                    components = new Component[count];
                    for (int i = 0; i < count; i++)
                    {
                        int id = r.ReadByte(), sampling = r.ReadByte(), q = r.ReadByte();
                        int horizontal = sampling >> 4, vertical = sampling & 15;
                        Require(q < 4 && horizontal is >= 1 and <= 4 && vertical is >= 1 and <= 4, "Invalid JPEG sampling.");
                        for (int j = 0; j < i; j++)
                            Require(components[j].Id != id, "Duplicate JPEG component.");
                        components[i] = new(id, horizontal, vertical, q);
                        maxH = Math.Max(maxH, horizontal);
                        maxV = Math.Max(maxV, vertical);
                    }
                    long total = 0;
                    foreach (var c in components)
                    {
                        c.Columns = (w * c.H + maxH - 1) / maxH;
                        c.Rows = (h * c.V + maxV - 1) / maxV;
                        c.Pitch = ((w + maxH * 8 - 1) / (8 * maxH)) * c.H;
                        int rows = ((h + maxV * 8 - 1) / (8 * maxV)) * c.V;
                        int size = checked(c.Pitch * rows * 64);
                        total += size;
                        Require(total <= 4L * limit + 4096 && total <= 256L * 1024 * 1024, "JPEG coefficient limit exceeded.");
                        c.Allocate(size);
                    }
                    break;
                case 219:
                    while (r.Remaining > 0)
                    {
                        int t = r.ReadByte();
                        Require((t & 15) < 4 && t < 32, "Invalid JPEG quantizer.");
                        int[] table = quantizers[t & 15] = new int[64];
                        for (int i = 0; i < 64; i++)
                        {
                            table[i] = t < 16 ? r.ReadByte() : r.ReadUInt16();
                            Require(table[i] > 0, "Zero JPEG quantizer.");
                        }
                    }
                    break;
                case 196:
                    while (r.Remaining > 0)
                    {
                        int t = r.ReadByte();
                        Require((t & 15) < 4 && t < 32, "Invalid JPEG Huffman table.");
                        tables[(t >> 4) * 4 + (t & 15)] = new Huffman(ref r);
                    }
                    break;
                case 221:
                    restart = r.ReadUInt16();
                    break;
                case 218:
                    int consumed = Scan(ref r, input[reader.Position..], components, tables, quantizers,
                        w, h, maxH, maxV, progressive, restart);
                    reader.Seek(reader.Position + consumed);
                    break;
                case 238 when payload.StartsWith("Adobe"u8) && payload.Length >= 12:
                    adobe = payload[11];
                    continue;
                case >= 224 and <= 239 or 254:
                    continue;
                default:
                    throw new InvalidDataException("Unsupported JPEG marker.");
            }
            Require(r.Remaining == 0, "Invalid JPEG segment length.");
        }
        Require(components.Length != 0, "Missing JPEG frame.");
        return Render(components, w, h, maxH, maxV, adobe);
    }

    private static RgbaImage Render(Component[] components, int w, int h, int maxH, int maxV, int adobe)
    {
        foreach (var c in components)
            c.Reconstruct();
        byte[] output = new byte[w * h * 4];
        bool rgb = components.Length == 3 && (adobe == 0 || components[0].Id == 'R' && components[1].Id == 'G' && components[2].Id == 'B');
        TextureCodec.ForBatches(h, (long)w * h, new(), (from, to) =>
        {
            for (int y = from; y < to; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = 4 * (x + y * w);
                    double a = components[0].Sample(x, y, maxH, maxV);
                    double red = a, green = a, blue = a;
                    if (components.Length > 1)
                    {
                        double b = components[1].Sample(x, y, maxH, maxV);
                        double c = components[2].Sample(x, y, maxH, maxV);
                        if (rgb || components.Length == 4 && adobe != 2)
                            (green, blue) = (b, c);
                        else
                        {
                            red = a + 1.402 * (c - 128);
                            green = a - .344136 * (b - 128) - .714136 * (c - 128);
                            blue = a + 1.772 * (b - 128);
                        }
                        if (components.Length == 4)
                        {
                            double k = components[3].Sample(x, y, maxH, maxV) / 255;
                            if (adobe == 2 || adobe < 0)
                                (red, green, blue) = (255 - red, 255 - green, 255 - blue);
                            if (adobe < 0)
                                k = 1 - k;
                            red *= k;
                            green *= k;
                            blue *= k;
                        }
                    }
                    output[i] = Clamp(red);
                    output[i + 1] = Clamp(green);
                    output[i + 2] = Clamp(blue);
                    output[i + 3] = 255;
                }
        });
        return RgbaImage.FromOwned(w, h, output);
    }
}
