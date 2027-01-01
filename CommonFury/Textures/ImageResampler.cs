using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using CommonFury.Numerics;

namespace CommonFury.Textures;

internal static class ImageResampler
{
    private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i =>
    {
        float v = i / 255f;
        return v <= .04045f ? v / 12.92f : MathF.Pow((v + .055f) / 1.055f, 2.4f);
    }).ToArray();

    private static byte EncodeSrgb(float v) => PixelMath.ToByte(v <= .0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - .055f);

    // The smallest value that encodes to each level.
    private static readonly float[] SrgbThresholds = Enumerable.Range(0, 257).Select(level =>
    {
        if (level is 0 or 256)
            return level == 0 ? 0 : float.PositiveInfinity;
        int low = 0, high = BitConverter.SingleToInt32Bits(1);
        while (high - low > 1)
        {
            int middle = (low + high) / 2;
            if (EncodeSrgb(BitConverter.Int32BitsToSingle(middle)) >= level)
                high = middle;
            else
                low = middle;
        }
        return BitConverter.Int32BitsToSingle(high);
    }).ToArray();

    // The level at the start of each 4096th, and at 1.
    private static readonly byte[] SrgbSlots = Enumerable.Range(0, 4097).Select(i => EncodeSrgb(i / 4096f)).ToArray();

    internal static byte[] Resize(ReadOnlyMemory<byte> input, int width, int height, int w, int h,
        ImageResizeOptions options, int floatChannels = 0, int maxThreads = -1)
    {
        int stride = Math.Max(1, floatChannels) * 4;
        // Every byte is written below.
        var result = GC.AllocateUninitializedArray<byte>(checked(w * h * stride));
        if (options.Filter == ImageFilter.Point)
        {
            for (int y = 0; y < h; y++)
            {
                int sy = (int)((2L * y + 1) * height / (2L * h));
                for (int x = 0; x < w; x++)
                {
                    int sx = (int)((2L * x + 1) * width / (2L * w));
                    input.Span.Slice((sy * width + sx) * stride, stride).CopyTo(result.AsSpan((y * w + x) * stride));
                }
            }
            return result;
        }
        bool srgb = options.ColorSpace == ImageColorSpace.Srgb;
        // Filter along the more reduced axis first. Bound scratch space even for very wide volume slices.
        bool vertical = (long)width * h < (long)height * w;
        if ((vertical ? width : height) > (1 << 20))
            vertical = !vertical;
        int n = vertical ? height : width, m = vertical ? width : height;
        int u = vertical ? h : w, v = vertical ? w : h;
        int step = vertical ? width : 1, line = vertical ? 1 : width;
        int pitch = Math.Min(u, Math.Max(1, (1 << 20) / m));
        var temp = ArrayPool<Vector4>.Shared.Rent(checked(pitch * m));
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
        try
        {
            for (int start = 0; start < u; start += pitch)
            {
                int count = Math.Min(pitch, u - start);
                using var first = new Filter(n, u, start, count, options.Filter);
                TextureCodec.ForBatches(m, (long)n * m, parallel, (from, to) =>
                {
                    var source = input.Span;
                    // Decode each sample once even when adjacent filter footprints overlap.
                    var lineBuffer = n <= 65536 && count == u ? ArrayPool<Vector4>.Shared.Rent(4 * n) : null;
                    try
                    {
                        if (lineBuffer != null)
                        {
                            for (int j = from; j < to; j += 4)
                            {
                                int lines = Math.Min(4, to - j);
                                for (int k = 0; k < lines; k++)
                                    LoadLine(source[((j + k) * line * stride)..], step, lineBuffer.AsSpan(k * n, n), floatChannels, srgb);
                                first.Apply(lineBuffer, lines, temp.AsSpan(j * pitch), pitch, count);
                            }
                            return;
                        }
                        for (int j = from; j < to; j++)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                var kernel = first.At(i);
                                Vector4 sum = default;
                                float total = 0;
                                var weights = first.Weights(i);
                                for (int k = kernel.First; k <= kernel.Last; k++)
                                {
                                    float weight = weights.IsEmpty ? kernel.Weight(k) : weights[k - kernel.First];
                                    if (weight == 0)
                                        continue;
                                    int index = Math.Clamp(k, 0, n - 1);
                                    var value = Load(source[((j * line + index * step) * stride)..], floatChannels, srgb);
                                    sum += value * weight;
                                    total += weight;
                                }
                                temp[j * pitch + i] = sum / total;
                            }
                        }
                    }
                    finally
                    {
                        if (lineBuffer != null)
                            ArrayPool<Vector4>.Shared.Return(lineBuffer);
                    }
                });
                Finish(temp, 0, result, m, v, count, pitch, start, vertical, w, options, floatChannels, parallel);
            }
        }
        finally { ArrayPool<Vector4>.Shared.Return(temp); }
        return result;
    }

    // Share each decoded row across mip levels when all the horizontal passes
    // fit in the same scratch budget as one resize. Keep the original pass order.
    internal static void ResizeChain(RgbaImage image, RgbaImage[] images, TextureMip[] layout,
        ImageResizeOptions options, ParallelOptions parallel)
    {
        images[0] = image;
        if (images.Length == 1)
            return;
        int width = image.Width, height = image.Height;
        long size = 0;
        bool share = images.Length > 2 && width <= 65536 && options.Filter != ImageFilter.Point;
        for (int i = 1; i < images.Length; i++)
        {
            size += (long)layout[i].Width * height;
            share &= (long)width * layout[i].Height >= (long)height * layout[i].Width;
        }
        if (!share || size > 1 << 20)
        {
            for (int i = 1; i < images.Length; i++)
                images[i] = image.Resize(layout[i].Width, layout[i].Height, options, parallel.MaxDegreeOfParallelism);
            return;
        }

        var filters = new Filter[images.Length - 1];
        var temp = ArrayPool<Vector4>.Shared.Rent((int)size);
        try
        {
            for (int i = 1; i < images.Length; i++)
                filters[i - 1] = new Filter(width, layout[i].Width, 0, layout[i].Width, options.Filter);
            TextureCodec.ForBatches(height, size, parallel, (from, to) =>
            {
                var rows = ArrayPool<Vector4>.Shared.Rent(4 * width);
                try
                {
                    for (int y = from; y < to; y += 4)
                    {
                        int lines = Math.Min(4, to - y);
                        for (int k = 0; k < lines; k++)
                            LoadLine(image.Pixels[((y + k) * width * 4)..], 1, rows.AsSpan(k * width, width), 0, options.ColorSpace == ImageColorSpace.Srgb);
                        int offset = 0;
                        for (int i = 1; i < images.Length; i++)
                        {
                            int w = layout[i].Width;
                            filters[i - 1].Apply(rows, lines, temp.AsSpan(offset + y * w), w, w);
                            offset += height * w;
                        }
                    }
                }
                finally { ArrayPool<Vector4>.Shared.Return(rows); }
            });
            int start = 0;
            for (int i = 1; i < images.Length; i++)
            {
                int w = layout[i].Width, h = layout[i].Height;
                var result = new byte[RgbaImage.ByteCount(w, h)];
                Finish(temp, start, result, height, h, w, w, 0, false, w, options, 0, parallel);
                images[i] = RgbaImage.FromOwned(w, h, result);
                start += height * w;
            }
        }
        finally
        {
            foreach (var filter in filters)
                filter?.Dispose();
            ArrayPool<Vector4>.Shared.Return(temp);
        }
    }

    private static void Finish(Vector4[] temp, int offset, byte[] result, int m, int v, int count, int pitch,
        int start, bool vertical, int w, ImageResizeOptions options, int floatChannels, ParallelOptions parallel)
    {
        int stride = Math.Max(1, floatChannels) * 4;
        bool srgb = options.ColorSpace == ImageColorSpace.Srgb;
        TextureCodec.ForBatches(v, (long)count * Math.Max(v, m), parallel, (from, to) =>
        {
            // Work across contiguous rows so each tap and its clamped offset
            // are calculated once for a whole group of output pixels.
            Span<Vector4> sums = stackalloc Vector4[256];
            Span<int> rows = stackalloc int[4];
            for (int j = from; j < to; j++)
            {
                var kernel = new Kernel(m, v, j, options.Filter);
                for (int first = 0; first < count; first += sums.Length)
                {
                    var group = sums[..Math.Min(sums.Length, count - first)];
                    group.Clear();
                    float total = 0;
                    // Up to four rows at a time, so the sums stay in registers between them.
                    int taps = 0;
                    Vector4 weights = default;
                    for (int k = kernel.First; k <= kernel.Last; k++)
                    {
                        float weight = kernel.Weight(k);
                        if (weight == 0)
                            continue;
                        rows[taps] = offset + Math.Clamp(k, 0, m - 1) * pitch + first;
                        weights[taps++] = weight;
                        total += weight;
                        if (taps == 4)
                        {
                            AddRows(temp, rows, weights, taps, group);
                            taps = 0;
                        }
                    }
                    AddRows(temp, rows, weights, taps, group);
                    int index = vertical ? (start + first) * w + j : j * w + start + first;
                    StoreLine(result.AsSpan(index * stride), vertical ? w : 1, group, total, floatChannels, srgb);
                }
            }
        });
    }

    private static void AddRows(Vector4[] temp, ReadOnlySpan<int> rows, Vector4 weights, int taps, Span<Vector4> sums)
    {
        if (taps == 0)
            return;
        ref Vector4 a = ref MemoryMarshal.GetReference(temp.AsSpan(rows[0], sums.Length));
        ref Vector4 b = ref taps > 1 ? ref MemoryMarshal.GetReference(temp.AsSpan(rows[1], sums.Length)) : ref a;
        ref Vector4 c = ref taps > 2 ? ref MemoryMarshal.GetReference(temp.AsSpan(rows[2], sums.Length)) : ref a;
        ref Vector4 d = ref taps > 3 ? ref MemoryMarshal.GetReference(temp.AsSpan(rows[3], sums.Length)) : ref a;
        float wa = weights.X, wb = weights.Y, wc = weights.Z, wd = weights.W;
        if (taps == 4)
            for (int i = 0; i < sums.Length; i++)
                sums[i] = sums[i] + Unsafe.Add(ref a, i) * wa + Unsafe.Add(ref b, i) * wb + Unsafe.Add(ref c, i) * wc + Unsafe.Add(ref d, i) * wd;
        else if (taps == 3)
            for (int i = 0; i < sums.Length; i++)
                sums[i] = sums[i] + Unsafe.Add(ref a, i) * wa + Unsafe.Add(ref b, i) * wb + Unsafe.Add(ref c, i) * wc;
        else if (taps == 2)
            for (int i = 0; i < sums.Length; i++)
                sums[i] = sums[i] + Unsafe.Add(ref a, i) * wa + Unsafe.Add(ref b, i) * wb;
        else
            for (int i = 0; i < sums.Length; i++)
                sums[i] += Unsafe.Add(ref a, i) * wa;
    }

    private sealed class Filter : IDisposable
    {
        private readonly Kernel[]? kernels;
        private readonly float[]? weights;
        // Each output's sum of weights, or 0 when it needs the careful loop: samples to clamp or weights to skip.
        private readonly float[]? totals;
        private readonly int size, target, start, pitch;
        private readonly ImageFilter filter;

        internal Filter(int size, int target, int start, int count, ImageFilter filter)
        {
            (this.size, this.target, this.start, this.filter) = (size, target, start, filter);
            pitch = checked((int)Math.Ceiling(4 * Math.Max(1, (double)size / target)) + 1);
            if ((long)pitch * count > 1 << 20)
                return;
            kernels = ArrayPool<Kernel>.Shared.Rent(count);
            weights = ArrayPool<float>.Shared.Rent(count * pitch);
            totals = ArrayPool<float>.Shared.Rent(count);
            for (int i = 0; i < count; i++)
            {
                var kernel = kernels[i] = new Kernel(size, target, start + i, filter);
                bool simple = kernel.First >= 0 && kernel.Last < size;
                float total = 0;
                for (int k = kernel.First; k <= kernel.Last; k++)
                {
                    float weight = weights[i * pitch + k - kernel.First] = kernel.Weight(k);
                    simple &= weight != 0;
                    total += weight;
                }
                totals[i] = simple ? total : 0;
            }
        }

        /// <summary>Filters one to four lines, which follow each other in <paramref name="samples"/>.</summary>
        internal void Apply(ReadOnlySpan<Vector4> samples, int lines, Span<Vector4> output, int outputPitch, int count)
        {
            for (int i = 0; i < count; i++)
            {
                float total = totals == null ? 0 : totals[i];
                // Four lines side by side, as each sum has to wait for the one before it.
                if (total != 0 && lines == 4)
                {
                    ref readonly Kernel taps = ref kernels![i];
                    int length = taps.Last - taps.First + 1;
                    ref float factors = ref MemoryMarshal.GetReference(weights.AsSpan(i * pitch, length));
                    ref Vector4 a = ref MemoryMarshal.GetReference(samples.Slice(taps.First, 3 * size + length));
                    ref Vector4 b = ref Unsafe.Add(ref a, size);
                    ref Vector4 c = ref Unsafe.Add(ref b, size);
                    ref Vector4 d = ref Unsafe.Add(ref c, size);
                    Vector4 sumA = default, sumB = default, sumC = default, sumD = default;
                    for (int k = 0; k < length; k++)
                    {
                        var weight = new Vector4(Unsafe.Add(ref factors, k));
                        sumA += Unsafe.Add(ref a, k) * weight;
                        sumB += Unsafe.Add(ref b, k) * weight;
                        sumC += Unsafe.Add(ref c, k) * weight;
                        sumD += Unsafe.Add(ref d, k) * weight;
                    }
                    output[i] = sumA / total;
                    output[outputPitch + i] = sumB / total;
                    output[2 * outputPitch + i] = sumC / total;
                    output[3 * outputPitch + i] = sumD / total;
                    continue;
                }
                var kernel = At(i);
                for (int line = 0; line < lines; line++)
                    output[line * outputPitch + i] = ApplyOne(samples.Slice(line * size, size), kernel, Weights(i));
            }
        }

        private static Vector4 ApplyOne(ReadOnlySpan<Vector4> row, Kernel kernel, ReadOnlySpan<float> weights)
        {
            float total = 0;
            Vector4 sum = default;
            for (int k = kernel.First; k <= kernel.Last; k++)
            {
                float weight = weights.IsEmpty ? kernel.Weight(k) : weights[k - kernel.First];
                if (weight == 0)
                    continue;
                sum += row[Math.Clamp(k, 0, row.Length - 1)] * weight;
                total += weight;
            }
            return sum / total;
        }

        internal Kernel At(int i) => kernels == null ? new Kernel(size, target, start + i, filter) : kernels[i];
        internal ReadOnlySpan<float> Weights(int i) => weights == null ? default : weights.AsSpan(i * pitch, pitch);

        public void Dispose()
        {
            if (kernels != null)
                ArrayPool<Kernel>.Shared.Return(kernels);
            if (weights != null)
                ArrayPool<float>.Shared.Return(weights);
            if (totals != null)
                ArrayPool<float>.Shared.Return(totals);
        }
    }

    /// <summary>Loads every <paramref name="step"/>th pixel, as <see cref="Load"/> does one.</summary>
    private static void LoadLine(ReadOnlySpan<byte> input, int step, Span<Vector4> line, int channels, bool srgb)
    {
        if (channels != 0)
        {
            for (int i = 0; i < line.Length; i++)
                line[i] = Load(input[(i * channels * 4 * step)..], channels, srgb);
            return;
        }
        ref byte source = ref MemoryMarshal.GetReference(input[..(((line.Length - 1) * step + 1) * 4)]);
        ref Vector4 output = ref MemoryMarshal.GetReference(line);
        int k = 0;
        if (srgb)
        {
            ref float linear = ref MemoryMarshal.GetArrayDataReference(Linear);
            for (; k < line.Length; k++)
            {
                uint pixel = BinaryPrimitives.ReadUInt32LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref source, (nint)k * step * 4), 4));
                float alpha = pixel < 1 << 24 ? 1e-20f : (pixel >> 24) / 255f;
                Unsafe.Add(ref output, k) = new Vector4(Unsafe.Add(ref linear, pixel & 255), Unsafe.Add(ref linear, (pixel >> 8) & 255),
                    Unsafe.Add(ref linear, (pixel >> 16) & 255), alpha) * new Vector4(alpha, alpha, alpha, 1);
            }
            return;
        }
        if (step == 1)
            for (; k + 4 <= line.Length; k += 4)
            {
                var bytes = Vector128.LoadUnsafe(ref source, (nuint)k * 4);
                var low = Vector128.WidenLower(bytes);
                var high = Vector128.WidenUpper(bytes);
                var a = Vector128.WidenLower(low);
                var b = Vector128.WidenUpper(low);
                var c = Vector128.WidenLower(high);
                var d = Vector128.WidenUpper(high);
                // Most images are opaque, and weighting by an alpha of one changes nothing.
                if (Vector128.EqualsAll(bytes.AsUInt32() | Vector128.Create(0xffffffu), Vector128<uint>.AllBitsSet))
                {
                    Unsafe.Add(ref output, k) = Normalize(a).AsVector4();
                    Unsafe.Add(ref output, k + 1) = Normalize(b).AsVector4();
                    Unsafe.Add(ref output, k + 2) = Normalize(c).AsVector4();
                    Unsafe.Add(ref output, k + 3) = Normalize(d).AsVector4();
                    continue;
                }
                Unsafe.Add(ref output, k) = Premultiply(a);
                Unsafe.Add(ref output, k + 1) = Premultiply(b);
                Unsafe.Add(ref output, k + 2) = Premultiply(c);
                Unsafe.Add(ref output, k + 3) = Premultiply(d);
            }
        for (; k < line.Length; k++)
        {
            var pixel = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, (nint)k * step * 4))).AsByte();
            Unsafe.Add(ref output, k) = Premultiply(Vector128.WidenLower(Vector128.WidenLower(pixel)));
        }
    }

    // x / 256 + x / 65280 rounds to exactly x / 255 for every byte, without a division.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Normalize(Vector128<uint> pixel)
    {
        var bytes = Vector128.ConvertToSingle(pixel.AsInt32());
        return bytes * (1f / 256) + bytes * (1f / 65280);
    }

    // What Load does to an RGBA8 pixel in linear space.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Premultiply(Vector128<uint> pixel)
    {
        // Only a zero alpha is below this.
        var p = Vector128.MaxNative(Normalize(pixel), Vector128.Create(0, 0, 0, 1e-20f));
        var alpha = Vector128.Shuffle(p, Vector128.Create(3, 3, 3, 3));
        return (p * Vector128.ConditionalSelect(Vector128.Create(-1, -1, -1, 0).AsSingle(), alpha, Vector128<float>.One)).AsVector4();
    }

    private static Vector4 Load(ReadOnlySpan<byte> input, int channels, bool srgb)
    {
        Vector4 p;
        if (channels == 0)
            p = srgb ? new(Linear[input[0]], Linear[input[1]], Linear[input[2]], input[3] / 255f)
                : new Vector4(input[0], input[1], input[2], input[3]) / 255;
        else
        {
            var f = MemoryMarshal.Cast<byte, float>(input);
            p = new(f[0], channels >= 2 ? f[1] : 0, channels >= 3 ? f[2] : 0, channels == 4 ? f[3] : 1);
        }
        // Keep hidden RGB when the whole footprint is transparent. This weight rounds to zero in RGBA8.
        if (channels == 0 && p.W == 0)
            p.W = 1e-20f;
        return p * new Vector4(p.W, p.W, p.W, 1);
    }

    /// <summary>Stores a line of weighted sums at every <paramref name="step"/>th pixel, as <see cref="Store"/> does one.</summary>
    private static void StoreLine(Span<byte> output, int step, ReadOnlySpan<Vector4> sums, float total, int channels, bool srgb)
    {
        if (channels != 0)
        {
            for (int k = 0; k < sums.Length; k++)
                Store(output[(k * channels * 4 * step)..], sums[k] / total, channels);
            return;
        }
        int i = 0;
        ref byte target = ref MemoryMarshal.GetReference(output[..(((sums.Length - 1) * step + 1) * 4)]);
        if (srgb)
        {
            ref byte slots = ref MemoryMarshal.GetArrayDataReference(SrgbSlots);
            ref float thresholds = ref MemoryMarshal.GetArrayDataReference(SrgbThresholds);
            for (; i < sums.Length; i++)
            {
                var p = Saturate(sums[i] / total);
                var slot = Vector128.ConvertToInt32Native(p * 4096);
                ref byte pixel = ref Unsafe.Add(ref target, (nint)i * step * 4);
                for (int c = 0; c < 3; c++)
                {
                    // Levels are more than a slot apart, so there is at most one to step up to.
                    int level = Unsafe.Add(ref slots, slot[c]);
                    Unsafe.Add(ref pixel, c) = (byte)(p[c] >= Unsafe.Add(ref thresholds, level + 1) ? level + 1 : level);
                }
                Unsafe.Add(ref pixel, 3) = PixelMath.ToByte(p[3]);
            }
            return;
        }
        if (step == 1)
            for (; i + 4 <= sums.Length; i += 4)
            {
                var low = Vector128.Narrow(Quantize(sums[i] / total), Quantize(sums[i + 1] / total));
                var high = Vector128.Narrow(Quantize(sums[i + 2] / total), Quantize(sums[i + 3] / total));
                Vector128.Narrow(low, high).AsByte().StoreUnsafe(ref target, (nuint)i * 4);
            }
        for (; i < sums.Length; i++)
        {
            var half = Vector128.Narrow(Quantize(sums[i] / total), default);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, (nint)i * step * 4), Vector128.Narrow(half, default).AsUInt32()[0]);
        }
    }

    // PixelMath.ToByte on each channel of a straight-alpha pixel.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Quantize(Vector4 p) => Vector128.ConvertToInt32Native(Saturate(p) * 255 + Vector128.Create(.5f));

    /// <summary>Undoes the alpha weight and clamps to 0..1; NaN becomes zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Saturate(Vector4 p)
    {
        if (p.W is not (0 or 1))
            p /= new Vector4(p.W, p.W, p.W, 1);
        var v = p.AsVector128();
        v = Vector128.ConditionalSelect(Vector128.GreaterThan(v, Vector128<float>.Zero), v, Vector128<float>.Zero);
        return Vector128.ConditionalSelect(Vector128.LessThan(v, Vector128<float>.One), v, Vector128<float>.One);
    }

    private static void Store(Span<byte> output, Vector4 p, int channels)
    {
        if (p.W != 0)
            p = new(p.X / p.W, p.Y / p.W, p.Z / p.W, p.W);
        var f = MemoryMarshal.Cast<byte, float>(output);
        for (int c = 0; c < channels; c++)
            f[c] = p[c];
    }

    private readonly struct Kernel
    {
        internal readonly int First, Last;
        private readonly double center, scale;
        private readonly ImageFilter filter;

        internal Kernel(int size, int target, int index, ImageFilter filter)
        {
            this.filter = filter;
            scale = (double)size / target;
            center = (index + .5) * scale - .5;
            if (size == target)
                First = Last = (int)(center + .5);
            else
            {
                double radius = filter switch
                {
                    ImageFilter.Box => (scale + 1) / 2,
                    ImageFilter.Triangle => Math.Max(1, scale),
                    _ => Math.Max(1, scale) * 2
                };
                First = (int)Math.Ceiling(center - radius);
                Last = (int)Math.Floor(center + radius);
            }
        }

        internal float Weight(int i)
        {
            if (First == Last)
                return 1;
            double d = Math.Abs(i - center);
            if (filter == ImageFilter.Box)
                return (float)Math.Clamp((scale + 1) / 2 - d, 0, Math.Min(1, scale));
            double x = d / Math.Max(1, scale);
            if (filter == ImageFilter.Triangle)
                return (float)(1 - x);
            // Mitchell-Netravali family, parameterized by B and C.
            double b = filter switch { ImageFilter.CubicBSpline => 1, ImageFilter.Mitchell => 1d / 3, _ => 0 };
            double c = (1 - b) / 2;
            return (float)((x < 1
                ? ((12 - 9 * b - 6 * c) * x + (-18 + 12 * b + 6 * c)) * x * x + 6 - 2 * b
                : (((-b - 6 * c) * x + 6 * b + 30 * c) * x - 12 * b - 48 * c) * x + 8 * b + 24 * c) / 6);
        }
    }
}
