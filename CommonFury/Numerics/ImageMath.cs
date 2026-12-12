using CommonFury.Textures;

namespace CommonFury.Numerics;

// Channel comparisons use stored byte values, without a transfer-function conversion.
internal static class ImageMath
{
    public static TextureQualityMetrics Compare(ReadOnlySpan<byte> original, ReadOnlySpan<byte> candidate)
    {
        RequirePair(original, candidate);
        double rgbError = 0, alphaError = 0, meanX = 0, meanY = 0, varianceX = 0, varianceY = 0, covariance = 0;
        int count = original.Length / 4;
        for (int pixel = 0; pixel < count; pixel++)
        {
            int offset = pixel * 4;
            for (int channel = 0; channel < 4; channel++)
            {
                double difference = original[offset + channel] - candidate[offset + channel];
                if (channel == 3)
                    alphaError += difference * difference;
                else
                    rgbError += difference * difference;
            }
            double x = Luminance(original.Slice(offset, 3)), y = Luminance(candidate.Slice(offset, 3));
            double dx = x - meanX, dy = y - meanY;
            meanX += dx / (pixel + 1);
            meanY += dy / (pixel + 1);
            varianceX += dx * (x - meanX);
            varianceY += dy * (y - meanY);
            covariance += dx * (y - meanY);
        }
        varianceX /= count;
        varianceY /= count;
        covariance /= count;
        const double c1 = 6.5025, c2 = 58.5225;
        double ssim = ((2 * meanX * meanY + c1) * (2 * covariance + c2))
            / ((meanX * meanX + meanY * meanY + c1) * (varianceX + varianceY + c2));
        return new(PeakSignalToNoise(rgbError, count * 3), PeakSignalToNoise(rgbError + alphaError, original.Length), ssim);
    }

    public static bool AlphaEquals(ReadOnlySpan<byte> original, ReadOnlySpan<byte> candidate)
    {
        RequirePair(original, candidate);
        for (int offset = 3; offset < original.Length; offset += 4)
            if (original[offset] != candidate[offset])
                return false;
        return true;
    }

    public static AlphaEdgeMipReport InspectAlphaEdges(ReadOnlySpan<byte> rgba, int width, int height, int level)
    {
        RequireDimensions(rgba, width, height);
        int transparent = 0, darkTransparent = 0, lowAlpha = 0, darkLowAlpha = 0;
        Span<int> neighbors = stackalloc int[4];
        for (int pixel = 0; pixel < rgba.Length / 4; pixel++)
        {
            int offset = pixel * 4, alpha = rgba[offset + 3];
            if (alpha > 64)
                continue;
            bool visibleNeighbor = false;
            int luminanceSum = 0, opaqueCount = 0;
            int neighborCount = Neighbors(pixel, width, height, neighbors);
            foreach (int neighbor in neighbors[..neighborCount])
            {
                int neighborOffset = neighbor * 4, neighborAlpha = rgba[neighborOffset + 3];
                if (neighborAlpha >= 128)
                    visibleNeighbor = true;
                if (neighborAlpha >= 240)
                {
                    opaqueCount++;
                    luminanceSum += EdgeLuminance(rgba.Slice(neighborOffset, 3));
                }
            }
            int luminance = EdgeLuminance(rgba.Slice(offset, 3));
            if (alpha == 0 && visibleNeighbor)
            {
                transparent++;
                if (luminance <= 8)
                    darkTransparent++;
            }
            else if (alpha > 0 && opaqueCount != 0)
            {
                lowAlpha++;
                if (luminanceSum > 0 && luminance < (double)luminanceSum / opaqueCount * 0.7)
                    darkLowAlpha++;
            }
        }
        return new(level, width, height, transparent, darkTransparent, lowAlpha, darkLowAlpha);
    }

    // A null result means no RGB bytes changed. The caller retains ownership of the original span.
    public static byte[]? RepairAlphaEdges(ReadOnlySpan<byte> rgba, int width, int height, int radius, out int changedPixels)
    {
        RequireDimensions(rgba, width, height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        int count = rgba.Length / 4;
        var distance = new int[count];
        Array.Fill(distance, -1);
        var nearest = new int[count];
        var pending = new Queue<int>();
        for (int pixel = 0; pixel < count; pixel++)
        {
            if (rgba[pixel * 4 + 3] < 240)
                continue;
            distance[pixel] = 0;
            nearest[pixel] = pixel;
            pending.Enqueue(pixel);
        }
        Span<int> neighbors = stackalloc int[4];
        while (pending.TryDequeue(out int pixel))
        {
            if (distance[pixel] >= radius)
                continue;
            int neighborCount = Neighbors(pixel, width, height, neighbors);
            foreach (int neighbor in neighbors[..neighborCount])
            {
                if (distance[neighbor] >= 0)
                    continue;
                distance[neighbor] = distance[pixel] + 1;
                nearest[neighbor] = nearest[pixel];
                pending.Enqueue(neighbor);
            }
        }

        byte[]? repaired = null;
        changedPixels = 0;
        for (int pixel = 0; pixel < count; pixel++)
        {
            int offset = pixel * 4, alpha = rgba[offset + 3];
            if (alpha >= 240 || distance[pixel] < 0)
                continue;
            ReadOnlySpan<byte> sourceRgb = rgba.Slice(nearest[pixel] * 4, 3);
            ReadOnlySpan<byte> currentRgb = rgba.Slice(offset, 3);
            bool replace = alpha == 0;
            if (alpha is > 0 and <= 192)
            {
                int sourceLuminance = EdgeLuminance(sourceRgb);
                replace = sourceLuminance > 0 && EdgeLuminance(currentRgb) < sourceLuminance * 0.75;
            }
            if (!replace || currentRgb.SequenceEqual(sourceRgb))
                continue;
            repaired ??= rgba.ToArray();
            sourceRgb.CopyTo(repaired.AsSpan(offset, 3));
            changedPixels++;
        }
        return repaired;
    }

    private static double PeakSignalToNoise(double squaredError, int sampleCount) => squaredError == 0
        ? double.PositiveInfinity : 10 * Math.Log10(255 * 255 / (squaredError / sampleCount));
    private static double Luminance(ReadOnlySpan<byte> rgb) => 0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2];
    private static int EdgeLuminance(ReadOnlySpan<byte> rgb) => (54 * rgb[0] + 183 * rgb[1] + 19 * rgb[2]) / 256;

    private static int Neighbors(int pixel, int width, int height, Span<int> neighbors)
    {
        int x = pixel % width, y = pixel / width, count = 0;
        if (x > 0)
            neighbors[count++] = pixel - 1;
        if (x + 1 < width)
            neighbors[count++] = pixel + 1;
        if (y > 0)
            neighbors[count++] = pixel - width;
        if (y + 1 < height)
            neighbors[count++] = pixel + width;
        return count;
    }

    private static void RequireDimensions(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length != (long)width * height * 4)
            throw new ArgumentException("RGBA data must match its dimensions.", nameof(rgba));
    }

    private static void RequirePair(ReadOnlySpan<byte> original, ReadOnlySpan<byte> candidate)
    {
        if (original.IsEmpty || original.Length % 4 != 0 || original.Length != candidate.Length)
            throw new ArgumentException("Comparisons require equal, nonempty RGBA pixel buffers.", nameof(candidate));
    }
}
