using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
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
            EncodeChannel(tile, 0, block, true, options.Quality);
            if (format == TextureFormat.BC5Unorm)
                EncodeChannel(tile, 1, block[8..], true, options.Quality);
            return;
        }
        if (format == TextureFormat.BC2Unorm)
            for (int i = 0; i < 8; i++)
                block[i] = (byte)(PixelMath.Quantize(tile[i * 8 + 3], 15) | PixelMath.Quantize(tile[i * 8 + 7], 15) << 4);
        if (format == TextureFormat.BC3Unorm)
            EncodeChannel(tile, 3, block, false, options.Quality);

        Span<Vector4> colors = stackalloc Vector4[16];
        int mask = 0;
        block = block[^8..];
        if (IsFlat(tile, options.Bc1Alpha))
        {
            EncodeFlatColor(tile, block);
            return;
        }
        Vector4 a, b;
        // On AVX2 the JIT splits each 16-texel vector into two eight-texel halves.
        bool wide = Vector256.IsHardwareAccelerated && BitConverter.IsLittleEndian && options.Bc1Alpha == Bc1AlphaMode.Opaque;
        Vector4 sum = default;
        if (wide)
            FitOpaque(tile, out a, out b, out sum);
        else
        {
            for (int i = 0; i < 16; i++)
            {
                colors[i] = new(tile[i * 4], tile[i * 4 + 1], tile[i * 4 + 2], 0);
                if (options.Bc1Alpha == Bc1AlphaMode.PunchThrough && tile[4 * i + 3] < 128)
                    mask |= 1 << i;
            }
            if (mask == 65535)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(block, 0xffffffff00000000);
                return;
            }
            Fit(colors, mask, out a, out b, rgb8: true);
        }
        Span<byte> bytes = stackalloc byte[16];
        Span<Vector4> palette = stackalloc Vector4[4];
        float best = float.MaxValue;
        int lastPass = 1 + (int)(options.Quality * 3);
        for (int pass = 0; pass <= lastPass; pass++)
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
            var fit = new LeastSquares();
            float error = 0;
            uint indices = 0;
            if (wide)
            {
                indices = SelectColors(tile, bytes, sum, out error, ref fit, pass < lastPass);
            }
            else
            {
                for (int j = 0; j < 4; j++)
                    palette[j] = new(bytes[4 * j], bytes[4 * j + 1], bytes[4 * j + 2], 0);
                for (int i = 0; i < 16; i++)
                {
                    int index = 3;
                    if ((mask & (1 << i)) == 0)
                    {
                        index = Nearest(colors[i], palette[..(mask == 0 ? 4 : 3)], ref error);
                        int steps = mask == 0 ? 3 : 2;
                        int weight = index == 1 ? steps : Math.Max(0, index - 1);
                        fit.AddScaled(colors[i], steps - weight, weight, steps);
                    }
                    indices |= (uint)index << (2 * i);
                }
            }
            if (error >= best)
                break;
            best = error;
            BinaryPrimitives.WriteUInt64LittleEndian(block, (uint)(x | y << 16) | (ulong)indices << 32);
            if (pass == lastPass || !fit.Solve(out a, out b))
                break;
        }
    }

    /// <summary>Whether all 16 texels have one color and none has to be transparent.</summary>
    private static bool IsFlat(ReadOnlySpan<byte> tile, Bc1AlphaMode alpha)
    {
        for (int i = 4; i < 64; i += 4)
            if (tile[i] != tile[0] || tile[i + 1] != tile[1] || tile[i + 2] != tile[2])
                return false;
        if (alpha == Bc1AlphaMode.PunchThrough)
            for (int i = 3; i < 64; i += 4)
                if (tile[i] < 128)
                    return false;
        return true;
    }

    // A fitted line has no length here, and rounding the color to 565 is off by up to four levels.
    // The palette entry a third of the way between two nearby endpoints comes within one.
    private static void EncodeFlatColor(ReadOnlySpan<byte> color, Span<byte> block)
    {
        var (r0, r1) = FlatEndpoints.Five[color[0]];
        var (g0, g1) = FlatEndpoints.Six[color[1]];
        var (b0, b1) = FlatEndpoints.Five[color[2]];
        int x = r0 << 11 | g0 << 5 | b0, y = r1 << 11 | g1 << 5 | b1;
        // Four-color mode needs the larger endpoint first, which turns entry 2 into entry 3.
        uint indices = x > y ? 0xaaaaaaaa : x < y ? 0xffffffff : 0;
        if (x < y)
            (x, y) = (y, x);
        BinaryPrimitives.WriteUInt64LittleEndian(block, (uint)(x | y << 16) | (ulong)indices << 32);
    }

    private static class FlatEndpoints
    {
        internal static readonly (byte, byte)[] Five = Build(31), Six = Build(63);

        private static (byte, byte)[] Build(uint max)
        {
            var table = new (byte, byte)[256];
            var costs = new int[256];
            Array.Fill(costs, int.MaxValue);
            for (uint a = 0; a <= max; a++)
                for (uint b = 0; b <= max; b++)
                {
                    int value = PixelMath.Expand(2 * a + b, 3 * max);
                    // GPUs may interpolate slightly differently, so prefer close endpoints.
                    int spread = 3 * Math.Abs(PixelMath.Expand(a, max) - PixelMath.Expand(b, max));
                    for (int i = 0; i < 256; i++)
                    {
                        int cost = 100 * Math.Abs(value - i) + spread;
                        if (cost < costs[i])
                            (costs[i], table[i]) = (cost, ((byte)a, (byte)b));
                    }
                }
            return table;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FitOpaque(ReadOnlySpan<byte> tile, out Vector4 a, out Vector4 b, out Vector4 sum)
    {
        var pixels = Vector512.Create<byte>(tile).AsInt32();
        var mask = Vector512.Create(255);
        var x = Vector512.ConvertToSingle(pixels & mask);
        var y = Vector512.ConvertToSingle((pixels >>> 8) & mask);
        var z = Vector512.ConvertToSingle((pixels >>> 16) & mask);
        sum = SumRgb(pixels & Vector512.Create(0xff00ff), (pixels >>> 8) & mask);
        var mean = sum / 16;
        x -= Vector512.Create(mean.X);
        y -= Vector512.Create(mean.Y);
        z -= Vector512.Create(mean.Z);
        var lengths = x * x + y * y + z * z;
        int i = Vector512.IndexOf(lengths, Maximum(lengths));
        Vector4 axis = new Vector4(tile[i * 4], tile[i * 4 + 1], tile[i * 4 + 2], 0) - mean;
        Vector4 r = new(Dot(x, x), Dot(x, y), Dot(x, z), 0);
        Vector4 g = new(r.Y, Dot(y, y), Dot(y, z), 0);
        Vector4 blue = new(r.Z, g.Z, Dot(z, z), 0);
        axis = ColorAxis(axis, r, g, blue);
        var projections = x * axis.X + y * axis.Y + z * axis.Z;
        a = mean - Maximum(-projections) * axis;
        b = mean + Maximum(projections) * axis;
    }

    // Fold the two halves before doing a single horizontal reduction.
    private static int Sum(Vector512<int> v) => Vector256.Sum(v.GetLower() + v.GetUpper());

    // Red and blue share one sum. Even with weights of three, 16 × 255 × 3 fits in each half.
    private static Vector4 SumRgb(Vector512<int> redBlue, Vector512<int> green)
    {
        int rb = Sum(redBlue);
        return new(rb & 65535, Sum(green), rb >> 16, 0);
    }

    private static float Dot(Vector512<float> a, Vector512<float> b)
    {
        var product = a * b;
        return Vector256.Sum(product.GetLower() + product.GetUpper());
    }

    private static float Maximum(Vector512<float> v)
    {
        var halves = Vector256.MaxNative(v.GetLower(), v.GetUpper());
        var pairs = Vector128.MaxNative(halves.GetLower(), halves.GetUpper());
        pairs = Vector128.MaxNative(pairs, Vector128.Shuffle(pairs, Vector128.Create(2, 3, 0, 1)));
        return float.MaxNative(pairs[0], pairs[1]);
    }

    private static Vector4 ColorAxis(Vector4 axis, Vector4 r, Vector4 g, Vector4 blue)
    {
        for (int i = 0; i < 4; i++)
            axis = (r * axis.X + g * axis.Y + blue * axis.Z) * (1f / 1024);
        return axis.LengthSquared() > 0 ? Vector4.Normalize(axis) : default;
    }

    // Compare all 16 texels together. Packing the index below the error keeps
    // the first palette entry on ties, just like the scalar search.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static uint SelectColors(ReadOnlySpan<byte> tile, ReadOnlySpan<byte> palette, Vector4 sum, out float error, ref LeastSquares fit, bool refine)
    {
        var pixels = Vector512.Create<byte>(tile).AsInt32();
        var mask = Vector512.Create(255);
        var r = pixels & mask;
        var g = (pixels >>> 8) & mask;
        var b = (pixels >>> 16) & mask;
        var best = Vector512.Create(int.MaxValue);
        for (int j = 0; j < 4; j++)
        {
            var dr = r - Vector512.Create((int)palette[j * 4]);
            var dg = g - Vector512.Create((int)palette[j * 4 + 1]);
            var db = b - Vector512.Create((int)palette[j * 4 + 2]);
            var distance = dr * dr + dg * dg + db * db;
            best = Vector512.Min(best, (distance << 2) | Vector512.Create(j));
        }
        error = Sum(best >>> 2);
        if (refine)
            fit = LeastSquares.FourColors(pixels & Vector512.Create(0xff00ff), g, sum, best & Vector512.Create(3));
        var place = Vector512.Create(1, 4, 16, 64, 256, 1024, 4096, 16384,
            65536, 262144, 1048576, 4194304, 16777216, 67108864, 268435456, 1073741824);
        return (uint)Sum((best & Vector512.Create(3)) * place);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pack565(Vector4 v)
    {
        v = Vector4.ClampNative(v + new Vector4(.5f), Vector4.Zero, new Vector4(255));
        var rgb = Vector128.ConvertToInt32Native(v.AsVector128());
        return (int)(PixelMath.Quantize((byte)rgb[0], 31) << 11 | PixelMath.Quantize((byte)rgb[1], 63) << 5
            | PixelMath.Quantize((byte)rgb[2], 31));
    }

    private static void EncodeChannel(ReadOnlySpan<byte> samples, int component, Span<byte> block, bool precise, float quality)
    {
        Span<byte> channel = stackalloc byte[16];
        var pixels = Vector512.Create<byte>(samples).AsUInt32();
        var shifted = pixels >>> (BitConverter.IsLittleEndian ? component * 8 : 24 - component * 8);
        var words = Vector256.Narrow(shifted.GetLower(), shifted.GetUpper());
        var values = Vector128.Narrow(words.GetLower(), words.GetUpper());
        values.CopyTo(channel);
        // Reduce the 16 channel values to a minimum and maximum in lane zero.
        var low = values;
        var high = values;
        low = Vector128.Min(low, Vector128.Shuffle(low, Vector128.Create((byte)8) + Vector128<byte>.Indices));
        high = Vector128.Max(high, Vector128.Shuffle(high, Vector128.Create((byte)8) + Vector128<byte>.Indices));
        low = Vector128.Min(low, Vector128.Shuffle(low, Vector128.Create((byte)4) + Vector128<byte>.Indices));
        high = Vector128.Max(high, Vector128.Shuffle(high, Vector128.Create((byte)4) + Vector128<byte>.Indices));
        low = Vector128.Min(low, Vector128.Shuffle(low, Vector128.Create((byte)2) + Vector128<byte>.Indices));
        high = Vector128.Max(high, Vector128.Shuffle(high, Vector128.Create((byte)2) + Vector128<byte>.Indices));
        low = Vector128.Min(low, Vector128.Shuffle(low, Vector128.Create((byte)1) + Vector128<byte>.Indices));
        high = Vector128.Max(high, Vector128.Shuffle(high, Vector128.Create((byte)1) + Vector128<byte>.Indices));
        byte min = low[0], max = high[0];
        if (min == max)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(block, (uint)(min * 257));
            return;
        }
        byte innerMin = min, innerMax = max;
        if (min == 0 || max == 255)
        {
            innerMin = 255;
            innerMax = 0;
            foreach (byte v in channel)
            {
                if (v != 0)
                    innerMin = Math.Min(innerMin, v);
                if (v != 255)
                    innerMax = Math.Max(innerMax, v);
            }
        }
        Span<byte> palette = stackalloc byte[8];
        int best = int.MaxValue;
        int lastPass = (int)(quality * 4);
        if (precise && min != 0 && max != 255 && max - min > 8 && lastPass > 0)
        {
            // Away from 0 and 255, translating the whole block only translates
            // its palette. All five errors depend solely on range and offset.
            int range = max - min;
            var errors = ChannelErrors.Table.AsSpan(range * (range + 1) / 2, range + 1);
            var scores = Vector128<ushort>.Zero;
            foreach (byte value in channel)
                scores += errors[value - min];
            int bestPass = 0;
            for (int p = 1; p <= lastPass; p++)
                if (scores[p] < scores[bestPass])
                    bestPass = p;
            var (a, b) = ChannelEndpoints(min, max, innerMin, innerMax, bestPass);
            ulong encoded = (uint)(a | b << 8);
            for (int i = 0; i < 16; i++)
            {
                int index = (errors[channel[i] - min][5] >> (3 * bestPass)) & 7;
                encoded |= (ulong)index << (16 + 3 * i);
            }
            BinaryPrimitives.WriteUInt64LittleEndian(block, encoded);
            return;
        }
        for (int pass = 0; pass <= lastPass; pass++)
        {
            var (a, b) = ChannelEndpoints(min, max, innerMin, innerMax, pass);
            ChannelPalette(a, b, precise, palette);
            var closest = Distance(values, palette[0]);
            var indices = Vector128<byte>.Zero;
            for (byte j = 1; j < 8; j++)
            {
                var d = Distance(values, palette[j]);
                indices = Vector128.ConditionalSelect(Vector128.LessThan(d, closest), Vector128.Create(j), indices);
                closest = Vector128.Min(closest, d);
            }
            if (lastPass > 0)
            {
                var (lo, hi) = Vector128.Widen(closest);
                // Inputs lie between the fitted extrema or are explicit 0/255.
                // Even the five-step ramp is within 26 of each sample.
                int error = Vector128.Sum(lo * lo + hi * hi);
                if (error >= best)
                    continue;
                best = error;
            }
            ulong bits = (uint)(a | b << 8);
            bits |= PackIndices(indices.AsUInt64()[0]) << 16 | PackIndices(indices.AsUInt64()[1]) << 40;
            BinaryPrimitives.WriteUInt64LittleEndian(block, bits);
            if (best == 0)
                break;
        }
    }

    private static (byte, byte) ChannelEndpoints(byte min, byte max, byte innerMin, byte innerMax, int pass) =>
        pass == 1 ? (innerMin, innerMax) : ((byte)Math.Max(min, max - pass), (byte)Math.Min(max, min + pass));

    private static class ChannelErrors
    {
        // One entry for each (range, sample) pair. Lanes 0–4 hold squared
        // errors and lane 5 packs all five three-bit indices.
        internal static readonly Vector128<ushort>[] Table = Build();

        private static Vector128<ushort>[] Build()
        {
            var table = new Vector128<ushort>[254 * 255 / 2];
            Span<byte> palette = stackalloc byte[8];
            for (int range = 0; range <= 253; range++)
                for (int pass = 0; pass <= 4; pass++)
                {
                    var (a, b) = ChannelEndpoints(0, (byte)range, 0, (byte)range, pass);
                    ChannelPalette(a, b, true, palette);
                    for (int sample = 0; sample <= range; sample++)
                    {
                        int d = 256, index = 0;
                        for (int j = 0; j < 8; j++)
                        {
                            int delta = Math.Abs(palette[j] - sample);
                            if (delta < d)
                                (d, index) = (delta, j);
                        }
                        ref var entry = ref table[range * (range + 1) / 2 + sample];
                        entry = entry.WithElement(pass, (ushort)(d * d));
                        entry = entry.WithElement(5, (ushort)(entry[5] | index << (3 * pass)));
                    }
                }
            return table;
        }
    }

    private static Vector128<byte> Distance(Vector128<byte> samples, byte value)
    {
        var p = Vector128.Create(value);
        return Vector128.Max(samples, p) - Vector128.Min(samples, p);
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
    private static void Fit(ReadOnlySpan<Vector4> colors, int mask, out Vector4 a, out Vector4 b, bool rgb8 = false)
    {
        Vector4 mean = default;
        for (int i = 0; i < 16; i++)
            if ((mask & (1 << i)) == 0)
                mean += colors[i];
        mean /= 16 - BitOperations.PopCount((uint)mask);
        Vector4 axis = default, r = default, g = default, blue = default, alpha = default;
        float maxLength = 0;
        for (int i = 0; i < 16; i++)
        {
            if ((mask & (1 << i)) != 0)
                continue;
            var d = colors[i] - mean;
            float squared = d.LengthSquared();
            if (squared > maxLength)
            {
                axis = d;
                maxLength = squared;
            }
            r += d * d.X;
            g += d * d.Y;
            blue += d * d.Z;
            alpha += d * d.W;
        }
        // With byte inputs, scaling by a power of two keeps all four
        // covariance products in range, so only the final axis needs a square root.
        if (rgb8)
            axis = ColorAxis(axis, r, g, blue);
        else
        {
            for (int i = 0; i < 4; i++)
            {
                var next = r * axis.X + g * axis.Y + blue * axis.Z + alpha * axis.W;
                if (next.LengthSquared() == 0)
                    break;
                axis = Vector4.Normalize(next);
            }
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

        // In units of thirds, BC1 palette indices 0,1,2,3 have weights 0,3,1,2.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static LeastSquares FourColors(Vector512<int> rb, Vector512<int> g, Vector4 sum, Vector512<int> indices)
        {
            var weights = Vector256.Create(0, 3, 1, 2, 0, 0, 0, 0);
            var t = Vector512.IsHardwareAccelerated
                ? Vector512.Shuffle(Vector512.Create(weights, weights), indices)
                : Vector512.Create(Vector256.Shuffle(weights, indices.GetLower()), Vector256.Shuffle(weights, indices.GetUpper()));
            // The other weight is 3 - t, so reuse the channel sums from the fit.
            int total = Sum(t), squared = Sum(t * t);
            var weighted = SumRgb(t * rb, t * g);
            return new LeastSquares
            {
                aa = 16 * 9 - 6 * total + squared,
                ab = 3 * total - squared,
                bb = squared,
                left = (3 * sum - weighted) * 3,
                right = weighted * 3
            };
        }

        internal void Add(Vector4 value, float t) => AddScaled(value, 1 - t, t, 1);

        internal void AddScaled(Vector4 value, float s, float t, int scale)
        {
            value *= scale;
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
