using CommonFury.Numerics;

namespace CommonFury.Textures;

public static partial class TextureProcessing
{
    /// <summary>Finds dark transparent or low-alpha boundaries in every stored mip. This RGBA8 heuristic changes nothing.</summary>
    public static AlphaEdgeReport InspectAlphaEdges(TextureSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        RequireSingleImage(surface);
        var levels = new AlphaEdgeMipReport[surface.MipCount];
        for (int level = 0; level < levels.Length; level++)
        {
            RgbaImage image = TextureCodec.Decode(surface, level);
            levels[level] = ImageMath.InspectAlphaEdges(image.Pixels, image.Width, image.Height, level);
        }
        return new(levels);
    }

    /// <summary>Replaces dark edge RGB with nearby opaque RGB; a clean surface is returned unchanged.</summary>
    /// <remarks>Unchanged pixels and blocks, and BC2/BC3 alpha blocks, keep their bytes. Formats with joint color/alpha may change
    /// alpha when recompressed; see <see cref="AlphaEdgeRepairResult.AlphaPreserved"/>.</remarks>
    public static AlphaEdgeRepairResult RepairAlphaEdges(TextureSurface surface, int radius = 4, float quality = 1)
    {
        ArgumentNullException.ThrowIfNull(surface);
        RequireSingleImage(surface);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        var options = new TextureEncodingOptions { Format = surface.Format, Quality = quality, GenerateMipmaps = false };
        options.ThrowIfInvalid(requireEncoder: false);
        var images = new RgbaImage[surface.MipCount];
        bool suspicious = false;
        for (int level = 0; level < images.Length; level++)
        {
            RgbaImage image = images[level] = TextureCodec.Decode(surface, level);
            suspicious |= ImageMath.InspectAlphaEdges(image.Pixels, image.Width, image.Height, level).IsSuspicious;
        }
        if (!suspicious)
            return new(surface, 0, 0, true);
        options.ThrowIfInvalid();

        byte[]? output = null;
        int changedPixels = 0, changedMips = 0;
        bool alphaPreserved = true;
        for (int level = 0; level < images.Length; level++)
        {
            RgbaImage before = images[level];
            byte[]? repaired = ImageMath.RepairAlphaEdges(before.Pixels, before.Width, before.Height, radius, out int changed);
            if (repaired is null)
                continue;
            TextureMip mip = surface.Mips[level];
            ReadOnlySpan<byte> original = surface.Data.Span.Slice(mip.Offset, mip.Length);
            // DXGI has no separate BC1A identity. Preserve the decoded binary-alpha intent during this repair.
            TextureEncodingOptions mipOptions = (surface.Format is TextureFormat.BC1Unorm or TextureFormat.BC1UnormSrgb) && before.HasTransparency
                ? options with { Bc1Alpha = Bc1AlphaMode.PunchThrough } : options;
            TextureSurface encoded = TextureCodec.Encode(new RgbaImage(before.Width, before.Height, repaired), mipOptions);
            byte[] merged = MergeRepairedMip(surface.Format, mip, original, encoded.Data.Span, before.Pixels, repaired);
            if (original.SequenceEqual(merged))
                continue;
            output ??= surface.Data.ToArray();
            merged.CopyTo(output.AsSpan(mip.Offset, mip.Length));
            changedPixels += changed;
            changedMips++;
            var repairedMip = new TextureSurface(mip.Width, mip.Height, surface.Format, 1, merged);
            alphaPreserved &= ImageMath.AlphaEquals(before.Pixels, TextureCodec.Decode(repairedMip).Pixels);
        }
        if (output is null)
            return new(surface, 0, 0, true);
        return new(new(surface.Width, surface.Height, surface.Format, surface.MipCount, output), changedPixels, changedMips, alphaPreserved);
    }

    private static byte[] MergeRepairedMip(TextureFormat format, TextureMip mip, ReadOnlySpan<byte> original,
        ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        if (original.Length != mip.Length || encoded.Length != mip.Length)
            throw new InvalidOperationException("Alpha repair changed the encoded mip layout.");
        TextureFormats.TryUnit(format, out int unitSize, out int unitWidth);
        int unitsWide = mip.RowPitch / unitSize;
        var changedUnits = new bool[mip.Length / unitSize];
        for (int y = 0; y < mip.Height; y++)
            for (int x = 0; x < mip.Width; x++)
            {
                int pixel = (y * mip.Width + x) * 4;
                if (!before.Slice(pixel, 3).SequenceEqual(after.Slice(pixel, 3)))
                    changedUnits[(y / unitWidth) * unitsWide + x / unitWidth] = true;
            }
        byte[] result = original.ToArray();
        bool separateAlpha = format is TextureFormat.BC2Unorm or TextureFormat.BC2UnormSrgb or TextureFormat.BC3Unorm or TextureFormat.BC3UnormSrgb;
        for (int unit = 0; unit < changedUnits.Length; unit++)
        {
            if (!changedUnits[unit])
                continue;
            int colorOffset = unit * unitSize + (separateAlpha ? 8 : 0);
            int colorLength = separateAlpha ? 8 : unitSize;
            encoded.Slice(colorOffset, colorLength).CopyTo(result.AsSpan(colorOffset, colorLength));
        }
        return result;
    }
}

/// <summary>Per-mip counts from the RGBA8 four-neighbor edge heuristic; a dark boundary is a hint, not proof of a bad texture.</summary>
public readonly record struct AlphaEdgeMipReport(int Level, int Width, int Height, int TransparentBoundaryPixels,
    int DarkTransparentBoundaryPixels, int LowAlphaBoundaryPixels, int DarkLowAlphaBoundaryPixels)
{
    public double DarkTransparentFraction => TransparentBoundaryPixels == 0 ? 0 : (double)DarkTransparentBoundaryPixels / TransparentBoundaryPixels;
    public double DarkLowAlphaFraction => LowAlphaBoundaryPixels == 0 ? 0 : (double)DarkLowAlphaBoundaryPixels / LowAlphaBoundaryPixels;
    public bool IsSuspicious => TransparentBoundaryPixels >= 8 && DarkTransparentFraction >= 0.5
        || LowAlphaBoundaryPixels >= 8 && DarkLowAlphaFraction >= 0.5;
}

/// <summary>Alpha edge inspection results for every stored mip.</summary>
public sealed class AlphaEdgeReport
{
    internal AlphaEdgeReport(AlphaEdgeMipReport[] ownedLevels) => Levels = Array.AsReadOnly(ownedLevels);
    public IReadOnlyList<AlphaEdgeMipReport> Levels { get; }
    public bool NeedsPixelRepair => Levels.Any(level => level.IsSuspicious);
}

/// <summary>Result of <see cref="TextureProcessing.RepairAlphaEdges"/>.</summary>
/// <remarks><c>Surface</c> may be the unchanged source. <c>ChangedPixels</c> counts RGB edits in mips whose encoded bytes changed,
/// and <c>ChangedMips</c> counts changed encoded mips. <c>AlphaPreserved</c> is true when decoded RGBA8 alpha is exactly equal;
/// false reports alpha drift from joint color/alpha recompression.</remarks>
public readonly record struct AlphaEdgeRepairResult(TextureSurface Surface, int ChangedPixels, int ChangedMips, bool AlphaPreserved);
