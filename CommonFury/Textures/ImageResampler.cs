using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using CommonFury.Numerics;

namespace CommonFury.Textures;

internal static class ImageResampler
{
    private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i =>
    {
        float v = i / 255f;
        return v <= .04045f ? v / 12.92f : MathF.Pow((v + .055f) / 1.055f, 2.4f);
    }).ToArray();

    private static byte Srgb(float v) => PixelMath.ToByte(v <= .0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - .055f);

    internal static byte[] Resize(ReadOnlyMemory<byte> input, int width, int height, int w, int h,
        ImageResizeOptions options, int floatChannels = 0, int maxThreads = -1)
    {
        int stride = Math.Max(1, floatChannels) * 4;
        var result = new byte[checked(w * h * stride)];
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
                    var lineBuffer = n <= 65536 && count == u ? ArrayPool<Vector4>.Shared.Rent(n) : null;
                    try
                    {
                        for (int j = from; j < to; j++)
                        {
                            if (lineBuffer != null)
                            {
                                for (int k = 0; k < n; k++)
                                    lineBuffer[k] = Load(source[((j * line + k * step) * stride)..], floatChannels, srgb);
                                first.Apply(lineBuffer.AsSpan(0, n), temp.AsSpan(j * pitch, count));
                                continue;
                            }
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
                var row = ArrayPool<Vector4>.Shared.Rent(width);
                try
                {
                    for (int y = from; y < to; y++)
                    {
                        var source = image.Pixels[(y * width * 4)..];
                        for (int x = 0; x < width; x++)
                            row[x] = Load(source[(4 * x)..], 0, options.ColorSpace == ImageColorSpace.Srgb);
                        int offset = 0;
                        for (int i = 1; i < images.Length; i++)
                        {
                            int w = layout[i].Width;
                            filters[i - 1].Apply(row.AsSpan(0, width), temp.AsSpan(offset + y * w, w));
                            offset += height * w;
                        }
                    }
                }
                finally { ArrayPool<Vector4>.Shared.Return(row); }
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
            for (int j = from; j < to; j++)
            {
                var kernel = new Kernel(m, v, j, options.Filter);
                for (int first = 0; first < count; first += sums.Length)
                {
                    var group = sums[..Math.Min(sums.Length, count - first)];
                    group.Clear();
                    float total = 0;
                    for (int k = kernel.First; k <= kernel.Last; k++)
                    {
                        float weight = kernel.Weight(k);
                        if (weight == 0)
                            continue;
                        var row = temp.AsSpan(offset + Math.Clamp(k, 0, m - 1) * pitch + first, group.Length);
                        for (int i = 0; i < group.Length; i++)
                            group[i] += row[i] * weight;
                        total += weight;
                    }
                    for (int i = 0; i < group.Length; i++)
                    {
                        int index = vertical ? (start + first + i) * w + j : j * w + start + first + i;
                        Store(result.AsSpan(index * stride), group[i] / total, floatChannels, srgb);
                    }
                }
            }
        });
    }

    private sealed class Filter : IDisposable
    {
        private readonly Kernel[]? kernels;
        private readonly float[]? weights;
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
            for (int i = 0; i < count; i++)
            {
                var kernel = kernels[i] = new Kernel(size, target, start + i, filter);
                for (int k = kernel.First; k <= kernel.Last; k++)
                    weights[i * pitch + k - kernel.First] = kernel.Weight(k);
            }
        }

        internal void Apply(ReadOnlySpan<Vector4> row, Span<Vector4> output)
        {
            for (int i = 0; i < output.Length; i++)
            {
                var kernel = At(i);
                var weights = Weights(i);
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
                output[i] = sum / total;
            }
        }

        internal Kernel At(int i) => kernels == null ? new Kernel(size, target, start + i, filter) : kernels[i];
        internal ReadOnlySpan<float> Weights(int i) => weights == null ? default : weights.AsSpan(i * pitch, pitch);

        public void Dispose()
        {
            if (kernels != null)
                ArrayPool<Kernel>.Shared.Return(kernels);
            if (weights != null)
                ArrayPool<float>.Shared.Return(weights);
        }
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
        return new(p.X * p.W, p.Y * p.W, p.Z * p.W, p.W);
    }

    private static void Store(Span<byte> output, Vector4 p, int channels, bool srgb)
    {
        if (p.W != 0)
            p = new(p.X / p.W, p.Y / p.W, p.Z / p.W, p.W);
        if (channels != 0)
        {
            var f = MemoryMarshal.Cast<byte, float>(output);
            for (int c = 0; c < channels; c++)
                f[c] = p[c];
            return;
        }
        for (int c = 0; c < 3; c++)
            output[c] = srgb ? Srgb(p[c]) : PixelMath.ToByte(p[c]);
        output[3] = PixelMath.ToByte(p.W);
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
