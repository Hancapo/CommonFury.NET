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
                                for (int k = 0; k < n; k++)
                                    lineBuffer[k] = Load(source[((j * line + k * step) * stride)..], floatChannels, srgb);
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
                                    var value = lineBuffer != null ? lineBuffer[index]
                                        : Load(source[((j * line + index * step) * stride)..], floatChannels, srgb);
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
                TextureCodec.ForBatches(v, (long)count * Math.Max(v, m), parallel, (from, to) =>
                {
                    Span<float> weights = stackalloc float[256];
                    for (int j = from; j < to; j++)
                    {
                        var kernel = new Kernel(m, v, j, options.Filter);
                        int taps = kernel.Last - kernel.First + 1;
                        if (taps <= weights.Length)
                            for (int k = 0; k < taps; k++)
                                weights[k] = kernel.Weight(kernel.First + k);
                        for (int i = 0; i < count; i++)
                        {
                            Vector4 sum = default;
                            float total = 0;
                            for (int k = kernel.First; k <= kernel.Last; k++)
                            {
                                float weight = taps <= weights.Length ? weights[k - kernel.First] : kernel.Weight(k);
                                if (weight == 0)
                                    continue;
                                sum += temp[Math.Clamp(k, 0, m - 1) * pitch + i] * weight;
                                total += weight;
                            }
                            int index = vertical ? (start + i) * w + j : j * w + start + i;
                            Store(result.AsSpan(index * stride), sum / total, floatChannels, srgb);
                        }
                    }
                });
            }
        }
        finally { ArrayPool<Vector4>.Shared.Return(temp); }
        return result;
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
