using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using CommonFury.Numerics;

namespace CommonFury.Textures;

internal static partial class BcCodec
{
    private static void EncodeClassic(ReadOnlySpan<byte> tile, Span<byte> block, TextureFormat format, TextureEncodingOptions options)
    {
        if (format is TextureFormat.BC4Unorm or TextureFormat.BC5Unorm)
        {
            EncodeChannel(tile, block, true, options.Quality);
            if (format == TextureFormat.BC5Unorm)
                EncodeChannel(tile[1..], block[8..], true, options.Quality);
            return;
        }
        if (format == TextureFormat.BC2Unorm)
            for (int i = 0; i < 8; i++)
                block[i] = (byte)(PixelMath.Quantize(tile[i * 8 + 3], 15) | PixelMath.Quantize(tile[i * 8 + 7], 15) << 4);
        if (format == TextureFormat.BC3Unorm)
            EncodeChannel(tile[3..], block, false, options.Quality);

        Span<Vector4> colors = stackalloc Vector4[16];
        int mask = 0;
        for (int i = 0; i < 16; i++)
        {
            colors[i] = new(tile[i * 4], tile[i * 4 + 1], tile[i * 4 + 2], 0);
            if (options.Bc1Alpha == Bc1AlphaMode.PunchThrough && tile[4 * i + 3] < 128)
                mask |= 1 << i;
        }
        block = block[^8..];
        if (mask == 65535)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(block, 0xffffffff00000000);
            return;
        }
        Fit(colors, mask, out var a, out var b);
        Span<byte> bytes = stackalloc byte[16];
        Span<Vector4> palette = stackalloc Vector4[4];
        float best = float.MaxValue;
        for (int pass = 0; pass <= 1 + (int)(options.Quality * 3); pass++)
        {
            int x = Pack565(a), y = Pack565(b);
            if (x == y && mask == 0)
            {
                if (x == 65535)
                    y--;
                else
                    x++;
            }
            if (mask == 0 ? x < y : x > y)
                (x, y) = (y, x);
            ColorPalette(x, y, mask != 0, bytes);
            for (int j = 0; j < 4; j++)
                palette[j] = new(bytes[4 * j], bytes[4 * j + 1], bytes[4 * j + 2], 0);

            var fit = new LeastSquares();
            float error = 0;
            uint indices = 0;
            for (int i = 0; i < 16; i++)
            {
                int index = 3;
                if ((mask & (1 << i)) == 0)
                {
                    index = Nearest(colors[i], palette[..(mask == 0 ? 4 : 3)], ref error);
                    float t = index < 2 ? index : mask != 0 ? .5f : (index - 1) / 3f;
                    fit.Add(colors[i], t);
                }
                indices |= (uint)index << (2 * i);
            }
            if (error >= best)
                break;
            best = error;
            BinaryPrimitives.WriteUInt64LittleEndian(block, (uint)(x | y << 16) | (ulong)indices << 32);
            if (!fit.Solve(out a, out b))
                break;
        }
    }

    private static int Pack565(Vector4 v) =>
        (int)(PixelMath.Quantize(Byte(v.X), 31) << 11 | PixelMath.Quantize(Byte(v.Y), 63) << 5 | PixelMath.Quantize(Byte(v.Z), 31));

    private static byte Byte(float value) => (byte)Math.Clamp(value + .5f, 0, 255);

    private static void EncodeChannel(ReadOnlySpan<byte> samples, Span<byte> block, bool precise, float quality)
    {
        Span<byte> channel = stackalloc byte[16];
        byte min = 255, max = 0, innerMin = 255, innerMax = 0;
        for (int i = 0; i < 16; i++)
        {
            byte v = channel[i] = samples[4 * i];
            min = Math.Min(min, v);
            max = Math.Max(max, v);
            if (v != 0)
                innerMin = Math.Min(innerMin, v);
            if (v != 255)
                innerMax = Math.Max(innerMax, v);
        }
        Span<byte> palette = stackalloc byte[8];
        var values = Vector128.Create<byte>(channel);
        int best = int.MaxValue;
        for (int pass = 0; pass <= (int)(quality * 4); pass++)
        {
            byte a = pass == 1 ? innerMin : (byte)Math.Max(min, max - pass);
            byte b = pass == 1 ? innerMax : (byte)Math.Min(max, min + pass);
            ChannelPalette(a, b, precise, palette);
            var closest = Distance(values, palette[0]);
            var indices = Vector128<byte>.Zero;
            for (byte j = 1; j < 8; j++)
            {
                var d = Distance(values, palette[j]);
                indices = Vector128.ConditionalSelect(Vector128.LessThan(d, closest), Vector128.Create(j), indices);
                closest = Vector128.Min(closest, d);
            }
            var (lo, hi) = Vector128.Widen(closest);
            int error = SumSquares(lo) + SumSquares(hi);
            if (error >= best)
                continue;
            best = error;
            ulong bits = (uint)(a | b << 8);
            bits |= PackIndices(indices.AsUInt64()[0]) << 16 | PackIndices(indices.AsUInt64()[1]) << 40;
            BinaryPrimitives.WriteUInt64LittleEndian(block, bits);
            if (best == 0)
                break;
        }
    }

    private static Vector128<byte> Distance(Vector128<byte> samples, byte value)
    {
        var p = Vector128.Create(value);
        return Vector128.Max(samples, p) - Vector128.Min(samples, p);
    }

    private static int SumSquares(Vector128<ushort> values)
    {
        var (lo, hi) = Vector128.Widen(values * values);
        return (int)Vector128.Sum(lo + hi);
    }

    // Compact eight three-bit indices from byte lanes into the low 24 bits.
    private static ulong PackIndices(ulong lanes)
    {
        if (!BitConverter.IsLittleEndian)
            lanes = BinaryPrimitives.ReverseEndianness(lanes);
        lanes = (lanes | (lanes >> 5)) & 0x003f003f003f003f;
        lanes = (lanes | (lanes >> 10)) & 0x00000fff00000fff;
        return (lanes | (lanes >> 20)) & 0xffffff;
    }

    // Power iteration on the covariance matrix gives the initial color line.
    private static void Fit(ReadOnlySpan<Vector4> colors, int mask, out Vector4 a, out Vector4 b)
    {
        Vector4 mean = default;
        for (int i = 0; i < 16; i++)
            if ((mask & (1 << i)) == 0)
                mean += colors[i];
        mean /= 16 - BitOperations.PopCount((uint)mask);
        Vector4 axis = default, r = default, g = default, blue = default, alpha = default;
        for (int i = 0; i < 16; i++)
        {
            if ((mask & (1 << i)) != 0)
                continue;
            var d = colors[i] - mean;
            if (d.LengthSquared() > axis.LengthSquared())
                axis = d;
            r += d * d.X;
            g += d * d.Y;
            blue += d * d.Z;
            alpha += d * d.W;
        }
        for (int i = 0; i < 4; i++)
        {
            var next = r * axis.X + g * axis.Y + blue * axis.Z + alpha * axis.W;
            if (next.LengthSquared() == 0)
                break;
            axis = Vector4.Normalize(next);
        }
        float low = 0, high = 0;
        for (int i = 0; i < 16; i++)
        {
            if ((mask & (1 << i)) != 0)
                continue;
            float projection = Vector4.Dot(colors[i] - mean, axis);
            low = Math.Min(low, projection);
            high = Math.Max(high, projection);
        }
        a = mean + low * axis;
        b = mean + high * axis;
    }

    private static int Nearest(Vector4 color, ReadOnlySpan<Vector4> palette, ref float error)
    {
        int index = 0;
        float best = float.MaxValue;
        for (int j = 0; j < palette.Length; j++)
        {
            float d = Vector4.DistanceSquared(color, palette[j]);
            if (d < best)
                (index, best) = (j, d);
        }
        error += best;
        return index;
    }

    private struct LeastSquares
    {
        private float aa, ab, bb;
        private Vector4 left, right;

        internal void Add(Vector4 value, float t)
        {
            float s = 1 - t;
            aa += s * s;
            ab += s * t;
            bb += t * t;
            left += value * s;
            right += value * t;
        }

        internal readonly bool Solve(out Vector4 a, out Vector4 b)
        {
            float det = aa * bb - ab * ab;
            a = b = default;
            if (det < .0001f)
                return false;
            a = (left * bb - right * ab) / det;
            b = (right * aa - left * ab) / det;
            return true;
        }
    }

    // BC6H single-subset blocks and BC7 mode 6 both omit the high bit of the first index.
    private static void WriteFourBitIndices(Span<byte> block, UInt128 bits, ulong indices)
    {
        bits |= (UInt128)(indices & 7) << 65 | (UInt128)(indices >> 4) << 68;
        BinaryPrimitives.WriteUInt128LittleEndian(block, bits);
    }

    private static void EncodeBc7(ReadOnlySpan<byte> tile, Span<byte> block, float quality)
    {
        Span<Vector4> colors = stackalloc Vector4[16];
        bool opaque = true;
        for (int i = 0; i < 16; i++)
        {
            colors[i] = new(tile[i * 4], tile[i * 4 + 1], tile[i * 4 + 2], tile[i * 4 + 3]);
            opaque &= colors[i].W == 255;
        }
        Fit(colors, 0, out var a, out var b);
        Span<Vector4> palette = stackalloc Vector4[16];
        float best = float.MaxValue;
        for (int pass = 0; pass <= (int)(quality * 4); pass++)
        {
            var x = Quantize7(a, opaque);
            var y = Quantize7(b, opaque);
            var axis = y - x;
            var projection = axis * (15 / Math.Max(1, axis.LengthSquared()));
            for (int j = 0; j < 16; j++)
                palette[j] = Vector4.Truncate((x * (64 - Weights4[j]) + y * Weights4[j] + new Vector4(32)) / 64);
            var fit = new LeastSquares();
            float error = 0;
            ulong indices = 0;
            for (int i = 0; i < 16; i++)
            {
                int center = Math.Clamp((int)(Vector4.Dot(colors[i] - x, projection) + .5f), 1, 14);
                int index = center - 1 + Nearest(colors[i], palette.Slice(center - 1, 3), ref error);
                indices |= (ulong)index << (i * 4);
                fit.Add(colors[i], Weights4[index] / 64f);
            }
            if (error >= best)
                break;
            best = error;
            // Mode 6, with a shared low bit per endpoint and one omitted anchor bit.
            if ((indices & 8) != 0)
            {
                (x, y) = (y, x);
                indices = ~indices;
            }
            UInt128 bits = 64;
            for (int c = 0; c < 4; c++)
            {
                bits |= (UInt128)((int)x[c] >> 1) << (7 + 14 * c);
                bits |= (UInt128)((int)y[c] >> 1) << (14 + 14 * c);
            }
            bits |= (UInt128)((int)x.X & 1) << 63 | (UInt128)((int)y.X & 1) << 64;
            WriteFourBitIndices(block, bits, indices);
            if (!fit.Solve(out a, out b))
                break;
        }
        if (quality >= .25f && best > 0)
            TryPartition(colors, block, opaque, quality, ref best);
        if (!opaque && best > 0)
            TrySeparateAlpha(colors, block, quality, best);
    }

    private static Vector4 Quantize7(Vector4 value, bool opaque, bool partitioned = false)
    {
        int max = partitioned && !opaque ? 63 : 255;
        var v = value * (max / 255f);
        var even = Vector4.Clamp(Vector4.Round(v / 2) * 2, Vector4.Zero, new Vector4(max - 1));
        var odd = Vector4.Clamp(Vector4.Round((v - Vector4.One) / 2) * 2 + Vector4.One, Vector4.One, new Vector4(max));
        if (opaque)
        {
            if (!partitioned)
                return odd;
            even.W = odd.W = 255;
        }
        return Vector4.DistanceSquared(v, odd) < Vector4.DistanceSquared(v, even) ? odd : even;
    }

    private static readonly ushort[] PartitionMasks = BuildMasks();

    private static ushort[] BuildMasks()
    {
        var masks = new ushort[64];
        for (int j = 0; j < masks.Length; j++)
            for (int i = 0; i < 16; i++)
                masks[j] |= (ushort)(((Shapes[j] >> (2 * i)) & 1) << i);
        return masks;
    }

    private static int SplitMask(ReadOnlySpan<Vector4> colors)
    {
        static Vector4 Farthest(ReadOnlySpan<Vector4> samples, Vector4 origin)
        {
            float farthest = -1;
            var result = origin;
            foreach (var color in samples)
            {
                float d = Vector4.DistanceSquared(origin, color);
                if (d > farthest)
                    (result, farthest) = (color, d);
            }
            return result;
        }
        var a = Farthest(colors, colors[0]);
        var b = Farthest(colors, a);
        int mask = 0;
        for (int i = 0; i < 16; i++)
            if (Vector4.DistanceSquared(colors[i], a) < Vector4.DistanceSquared(colors[i], b))
                mask |= 1 << i;
        return mask;
    }

    // Mode 3 (RGB) and mode 7 (RGBA) have independent color lines for two subsets.
    private static void TryPartition(ReadOnlySpan<Vector4> colors, Span<byte> block, bool opaque, float quality, ref float best)
    {
        Span<Vector4> endpoints = stackalloc Vector4[4];
        Span<Vector4> palette = stackalloc Vector4[4];
        var weights = Weights2;
        int width = opaque ? 7 : 5;
        // Always try the horizontal and vertical splits. Match the other shapes to
        // the two sides of the most widely separated color pair in the block.
        int target = SplitMask(colors);
        int attempts = 2 + (int)(quality * 4);
        ulong remaining = ulong.MaxValue ^ 1UL ^ (1UL << 13);
        for (int pass = 0; pass < attempts; pass++)
        {
            int partition = pass == 0 ? 0 : 13;
            if (pass >= 2)
            {
                int distance = 17;
                for (ulong choices = remaining; choices != 0; choices &= choices - 1)
                {
                    int candidate = BitOperations.TrailingZeroCount(choices);
                    int cost = BitOperations.PopCount((uint)(PartitionMasks[candidate] ^ target));
                    cost = Math.Min(cost, 16 - cost);
                    if (cost < distance)
                        (partition, distance) = (candidate, cost);
                }
                remaining &= ~(1UL << partition);
            }
            ulong shape = Shapes[partition];
            int mask = PartitionMasks[partition];
            float error = 0;
            uint indices = 0;
            int parity = 0;
            for (int subset = 0; subset < 2; subset++)
            {
                int skip = subset == 0 ? mask : 65535 ^ mask;
                Fit(colors, skip, out var a, out var b);
                a = Quantize7(a, opaque, partitioned: true);
                b = Quantize7(b, opaque, partitioned: true);
                for (int c = 0; c < 4; c++)
                {
                    int x = (int)a[c], y = (int)b[c];
                    if (!opaque)
                    {
                        x = x * 4 + (x >> 4);
                        y = y * 4 + (y >> 4);
                    }
                    for (int j = 0; j < 4; j++)
                        palette[j][c] = Interpolate(x, y, weights[j]);
                }
                uint invert = 0;
                for (int i = 0; i < 16; i++)
                {
                    if ((skip & (1 << i)) != 0)
                        continue;
                    int index = Nearest(colors[i], palette, ref error);
                    indices |= (uint)index << (2 * i);
                    if ((shape & (1UL << (32 + i))) != 0 && index >= 2)
                        invert = 3;
                }
                if (invert != 0)
                {
                    (a, b) = (b, a);
                    for (int i = 0; i < 16; i++)
                        if ((skip & (1 << i)) == 0)
                            indices ^= invert << (2 * i);
                }
                endpoints[subset * 2] = a;
                endpoints[subset * 2 + 1] = b;
                parity |= (((int)a.X & 1) | ((int)b.X & 1) << 1) << (subset * 2);
                if (error >= best)
                    break;
            }
            if (error >= best)
                continue;
            best = error;
            int pos = opaque ? 4 : 8;
            UInt128 bits = (UInt128)((1 << (pos - 1)) | partition << pos);
            pos += 6;
            for (int c = 0; c < (opaque ? 3 : 4); c++)
                for (int j = 0; j < 4; j++, pos += width)
                    bits |= (UInt128)((int)endpoints[j][c] >> 1) << pos;
            bits |= (UInt128)parity << pos;
            pos += 4;
            for (int i = 0; i < 16; i++)
            {
                bits |= (UInt128)((indices >> (2 * i)) & 3) << pos;
                pos += 2 - (int)((shape >> (32 + i)) & 1);
            }
            BinaryPrimitives.WriteUInt128LittleEndian(block, bits);
        }
    }

    // Modes 4 and 5 have independent RGB and alpha indices. Mode 4 gives
    // one of the two planes an extra index bit at the cost of endpoint precision.
    private static void TrySeparateAlpha(Span<Vector4> colors, Span<byte> block, float quality, float best)
    {
        int lo = 255, hi = 0;
        Span<int> alphas = stackalloc int[16];
        for (int i = 0; i < 16; i++)
        {
            alphas[i] = (int)colors[i].W;
            lo = Math.Min(lo, alphas[i]);
            hi = Math.Max(hi, alphas[i]);
            colors[i].W = 0;
        }
        Fit(colors, 0, out var left, out var right);
        Span<Vector4> palette = stackalloc Vector4[8];
        for (int variant = 0; variant <= (int)(quality * 2); variant++)
        {
            bool mode5 = variant == 0, extraAlpha = variant == 1;
            int colorBits = mode5 ? 7 : 5, alphaBits = mode5 ? 8 : 6;
            int colorWidth = variant == 2 ? 3 : 2, alphaWidth = extraAlpha ? 3 : 2;
            var weights = colorWidth == 2 ? Weights2 : Weights3;
            var alphaWeights = extraAlpha ? Weights3 : Weights2;
            int u = mode5 ? lo : (int)PixelMath.Quantize((byte)lo, 63);
            int v = mode5 ? hi : (int)PixelMath.Quantize((byte)hi, 63);
            int low = Expand7(u, alphaBits), high = Expand7(v, alphaBits);
            float alphaError = 0;
            ulong alpha = 0;
            for (int i = 0; i < 16; i++)
            {
                int j = hi == lo ? 0 : ((alphas[i] - lo) * (alphaWeights.Length - 1) + (hi - lo) / 2) / (hi - lo);
                int d = alphas[i] - Interpolate(low, high, alphaWeights[j]);
                alphaError += d * d;
                alpha |= (ulong)j << (alphaWidth * i);
            }
            if (alphaError >= best)
                continue;
            if (FlipAnchor(ref alpha, alphaWidth))
                (u, v) = (v, u);

            var a = left;
            var b = right;
            float scale = ((1 << colorBits) - 1) / 255f;
            for (int pass = 0; pass <= 1 + (int)(quality * 2); pass++)
            {
                var x = Vector4.Round(Vector4.Clamp(a, Vector4.Zero, new Vector4(255)) * scale);
                var y = Vector4.Round(Vector4.Clamp(b, Vector4.Zero, new Vector4(255)) * scale);
                for (int c = 0; c < 3; c++)
                {
                    int start = Expand7((int)x[c], colorBits), end = Expand7((int)y[c], colorBits);
                    for (int j = 0; j < weights.Length; j++)
                    {
                        palette[j][c] = Interpolate(start, end, weights[j]);
                        palette[j].W = 0;
                    }
                }
                float error = alphaError;
                ulong rgb = 0;
                var fit = new LeastSquares();
                for (int i = 0; i < 16; i++)
                {
                    int j = Nearest(colors[i], palette[..weights.Length], ref error);
                    rgb |= (ulong)j << (colorWidth * i);
                    fit.Add(colors[i], weights[j] / 64f);
                }
                if (error < best)
                {
                    best = error;
                    if (FlipAnchor(ref rgb, colorWidth))
                        (x, y) = (y, x);
                    UInt128 bits = mode5 ? 32u : extraAlpha ? 16u : 144u;
                    int pos = 8;
                    for (int c = 0; c < 3; c++, pos += colorBits * 2)
                        bits |= (UInt128)((int)x[c] | (int)y[c] << colorBits) << pos;
                    bits |= (UInt128)(u | v << alphaBits) << pos;
                    pos += alphaBits * 2;
                    bits |= (UInt128)(colorWidth == 2 ? rgb : alpha) << pos;
                    bits |= (UInt128)(colorWidth == 2 ? alpha : rgb) << (pos + 31);
                    BinaryPrimitives.WriteUInt128LittleEndian(block, bits);
                }
                if (!fit.Solve(out a, out b))
                    break;
            }
        }
    }

    private static int Expand7(int value, int width)
    {
        value <<= 8 - width;
        return value | (value >> width);
    }

    private static bool FlipAnchor(ref ulong indices, int width)
    {
        ulong anchor = 1UL << (width - 1);
        bool flip = (indices & anchor) != 0;
        if (flip)
            indices ^= (1UL << (16 * width)) - 1;
        indices = (indices & (anchor - 1)) | ((indices >> 1) & ~(anchor - 1));
        return flip;
    }

    // Single-subset BC6H modes trade delta range for higher endpoint precision.
    private static void EncodeBc6(ReadOnlySpan<byte> tile, Span<byte> block, bool signed)
    {
        var input = MemoryMarshal.Cast<byte, float>(tile);
        Span<Vector4> colors = stackalloc Vector4[16], codes = stackalloc Vector4[16];
        Vector4 min = new(float.MaxValue), max = new(float.MinValue);
        for (int i = 0; i < 16; i++)
        {
            Vector4 color = default;
            for (int c = 0; c < 3; c++)
            {
                float v = input[i * 3 + c];
                color[c] = float.IsNaN(v) ? 0 : Math.Clamp(v, signed ? -65504 : 0, 65504);
            }
            colors[i] = color;
            codes[i] = HalfCodes(color);
            min = Vector4.Min(min, codes[i]);
            max = Vector4.Max(max, codes[i]);
        }

        // BC6H interpolates half codes. A fit across zero can extrapolate far outside the
        // source exponents. Bound each channel and score the actual decoded radiance.
        Fit(colors, 0, out var a, out var b);
        float best = float.MaxValue;
        FitBc6(colors, codes, HalfCodes(a), HalfCodes(b), min, max, signed, block, ref best);
        if (best > 0)
        {
            Fit(codes, 0, out a, out b);
            FitBc6(colors, codes, a, b, min, max, signed, block, ref best);
        }
    }

    private static Vector4 HalfCodes(Vector4 color)
    {
        Vector4 result = default;
        for (int c = 0; c < 3; c++)
            result[c] = Math.Sign(color[c]) * BitConverter.HalfToUInt16Bits((Half)Math.Abs(color[c]));
        return result;
    }

    private static void FitBc6(ReadOnlySpan<Vector4> colors, ReadOnlySpan<Vector4> codes, Vector4 a, Vector4 b,
        Vector4 min, Vector4 max, bool signed, Span<byte> block, ref float best)
    {
        Span<Vector4> palette = stackalloc Vector4[16];
        Span<int> endpoints = stackalloc int[6];
        float previous = float.MaxValue;
        for (int pass = 0; pass < 4; pass++)
        {
            a = Vector4.Clamp(a, min, max);
            b = Vector4.Clamp(b, min, max);
            int mode = 13;
            while (!Quantize6(a, b, signed, mode, endpoints))
                mode--;
            int width = BaseWidth[mode];
            for (int c = 0; c < 3; c++)
            {
                int u = Unquantize(endpoints[c], width, signed);
                int v = Unquantize(endpoints[c + 3], width, signed);
                for (int j = 0; j < 16; j++)
                {
                    int code = Interpolate(u, v, Weights4[j]);
                    palette[j][c] = Finish(code, signed);
                    palette[j].W = 0;
                }
            }
            float error = 0;
            ulong indices = 0;
            var fit = new LeastSquares();
            for (int i = 0; i < 16; i++)
            {
                int j = Nearest(colors[i], palette, ref error);
                indices |= (ulong)j << (4 * i);
                fit.Add(codes[i], Weights4[j] / 64f);
            }
            if (error >= previous)
                break;
            previous = error;
            bool refine = fit.Solve(out a, out b);
            if (error >= best)
            {
                if (!refine)
                    break;
                continue;
            }
            best = error;
            if ((indices & 8) != 0)
            {
                indices = ~indices;
                for (int c = 0; c < 3; c++)
                    (endpoints[c], endpoints[c + 3]) = (endpoints[c + 3], endpoints[c]);
            }
            if (mode != 10)
                for (int c = 0; c < 3; c++)
                    endpoints[c + 3] -= endpoints[c];
            UInt128 bits = (uint)(3 + 4 * (mode - 10));
            int pos = 5;
            foreach (int field in EndpointFields(mode))
            {
                int count = field & 15;
                int value = endpoints[field >> 8] >> ((field >> 4) & 15);
                bits |= (UInt128)(value & ((1 << count) - 1)) << pos;
                pos += count;
            }
            WriteFourBitIndices(block, bits, indices);
            if (!refine || best == 0)
                break;
        }
    }

    private static bool Quantize6(Vector4 a, Vector4 b, bool signed, int mode, Span<int> endpoints)
    {
        int width = BaseWidth[mode];
        int max = (1 << (signed ? width - 1 : width)) - 1;
        float scale = (1 << width) / (signed ? 63488f : 31744f);
        for (int i = 0; i < 6; i++)
        {
            float v = (i < 3 ? a[i] : b[i - 3]) * scale;
            endpoints[i] = Math.Clamp(width == 16 ? (int)MathF.Round(v) : (int)v, signed ? -max : 0, max);
            if (i >= 3 && mode != 10 && Math.Abs(endpoints[i] - endpoints[i - 3]) >= (1 << (19 - width)))
                return false;
        }
        return true;
    }
}
