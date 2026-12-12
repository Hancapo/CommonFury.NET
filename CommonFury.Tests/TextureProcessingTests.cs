using CommonFury.Textures;
using Xunit;

namespace CommonFury.Tests;

public sealed class TextureProcessingTests
{
    [Fact]
    public void TransformsKeepMipZeroWhenBuildingLowerMips()
    {
        TextureSurface original = Surface(TextureFormat.R8G8B8A8Unorm, Foliage(padded: true));
        Assert.Same(original, TextureProcessing.ConvertFormat(original, original.Format));
        Assert.Same(original, TextureProcessing.Resize(original, 16, 16));
        var decodeOnly = new TextureSurface(4, 4, TextureFormat.BC6HUf16, 1, new byte[16]);
        Assert.Same(decodeOnly, TextureProcessing.ConvertFormat(decodeOnly, decodeOnly.Format));
        TextureSurface retagged = TextureProcessing.ConvertFormat(original, TextureFormat.R8G8B8A8UnormSrgb);
        Assert.Equal(original.Data.ToArray(), retagged.Data.ToArray());
        TextureSurface mipped = TextureProcessing.GenerateMipmaps(original);
        Assert.Equal(5, mipped.MipCount);
        Assert.Equal(original.Data.ToArray(), mipped.Data[..original.Data.Length].ToArray());
        Assert.Equal(original.Data.ToArray(), TextureProcessing.GenerateMipmaps(mipped, minimumMipDimension: 16).Data.ToArray());
        TextureSurface converted = TextureProcessing.ConvertFormat(mipped, TextureFormat.B8G8R8A8Unorm);
        Assert.Equal(mipped.MipCount, converted.MipCount);
        Assert.Equal(TextureCodec.Decode(original).Pixels.ToArray(), TextureCodec.Decode(converted).Pixels.ToArray());
        TextureSurface resized = TextureProcessing.Resize(mipped, 8, 4);
        Assert.Equal((8, 4, original.Format), (resized.Width, resized.Height, resized.Format));
        Assert.Equal(4, resized.MipCount);
        Assert.Equal(1, original.MipCount);

        TextureSurface cutout = TextureCodec.Encode(new RgbaImage(16, 16, Foliage(padded: true)),
            new() { Format = TextureFormat.BC1Unorm, GenerateMipmaps = false, Bc1Alpha = Bc1AlphaMode.PunchThrough });
        Assert.True(TextureCodec.Decode(cutout).HasTransparency);
        Assert.Same(cutout, TextureProcessing.Resize(cutout, 16, 16));
        TextureSurface cutoutMips = TextureProcessing.GenerateMipmaps(cutout);
        Assert.Equal(cutout.Data.ToArray(), cutoutMips.Data[..cutout.Data.Length].ToArray());
        Assert.Equal(0, TextureCodec.Decode(cutoutMips, 1).Pixels[3]);
        Assert.Equal(0, TextureCodec.Decode(TextureProcessing.Resize(cutout, 8, 8)).Pixels[3]);
        TextureSurface opaqueMips = TextureProcessing.GenerateMipmaps(cutout, bc1Alpha: Bc1AlphaMode.Opaque);
        Assert.False(TextureCodec.Decode(opaqueMips, 1).HasTransparency);
        TextureSurface opaqueResize = TextureProcessing.Resize(cutout, 8, 8,
            new() { Format = cutout.Format, GenerateMipmaps = false, Bc1Alpha = Bc1AlphaMode.Opaque });
        Assert.False(TextureCodec.Decode(opaqueResize).HasTransparency);

        var cube = new TextureSurface(4, 4, TextureFormat.R8G8B8A8Unorm, 1, new byte[4 * 4 * 4 * 6], new TextureShape(TextureDimension.Cube));
        Assert.Throws<NotSupportedException>(() => TextureProcessing.Resize(cube, 2, 2));
    }

    [Fact]
    public void AlphaRepairChangesEdgeRgbAndKeepsACleanSurface()
    {
        TextureSurface clean = Surface(TextureFormat.R8G8B8A8Unorm, Foliage(padded: true));
        Assert.False(TextureProcessing.InspectAlphaEdges(clean).NeedsPixelRepair);
        Assert.Same(clean, TextureProcessing.RepairAlphaEdges(clean).Surface);
        byte[] original = Foliage(padded: false);
        TextureSurface surface = Surface(TextureFormat.R8G8B8A8Unorm, original);
        AlphaEdgeReport report = TextureProcessing.InspectAlphaEdges(surface);
        Assert.True(report.NeedsPixelRepair);
        Assert.Equal(1, report.Levels[0].DarkLowAlphaFraction);
        AlphaEdgeRepairResult result = TextureProcessing.RepairAlphaEdges(surface);
        Assert.NotSame(surface, result.Surface);
        Assert.True(result.ChangedPixels > 0);
        Assert.Equal(1, result.ChangedMips);
        Assert.True(result.AlphaPreserved);
        Assert.Equal(Alpha(original), Alpha(result.Surface.Data.ToArray()));
        Assert.False(TextureProcessing.InspectAlphaEdges(result.Surface).NeedsPixelRepair);
        Assert.Equal(original, surface.Data.ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => TextureProcessing.RepairAlphaEdges(surface, radius: 0));
    }

    [Theory]
    [InlineData(TextureFormat.BC2Unorm)]
    [InlineData(TextureFormat.BC3UnormSrgb)]
    public void AlphaRepairKeepsEncodedAlphaAndUntouchedBlocks(TextureFormat format)
    {
        // 51 is exactly representable by BC2's four-bit alpha and remains within the low-alpha threshold.
        TextureSurface original = TextureCodec.Encode(new RgbaImage(16, 16, Foliage(padded: false, edgeAlpha: 51)),
            new() { Format = format, GenerateMipmaps = false });
        AlphaEdgeRepairResult result = TextureProcessing.RepairAlphaEdges(original);
        Assert.NotSame(original, result.Surface);
        Assert.True(result.AlphaPreserved);
        for (int offset = 0; offset < original.Data.Length; offset += 16)
            Assert.Equal(original.Data.Slice(offset, 8).ToArray(), result.Surface.Data.Slice(offset, 8).ToArray());
        // Block (1, 1) is wholly opaque and must never be recompressed by an edge repair.
        Assert.Equal(original.Data.Slice(5 * 16, 16).ToArray(), result.Surface.Data.Slice(5 * 16, 16).ToArray());
        Assert.Equal(Alpha(TextureCodec.Decode(original).Pixels.ToArray()), Alpha(TextureCodec.Decode(result.Surface).Pixels.ToArray()));
    }

    [Fact]
    public void JointColorAlphaRepairReportsMeasuredAlphaPreservation()
    {
        TextureSurface original = TextureCodec.Encode(new RgbaImage(16, 16, Foliage(padded: false)),
            new() { Format = TextureFormat.BC7Unorm, GenerateMipmaps = false });
        AlphaEdgeRepairResult result = TextureProcessing.RepairAlphaEdges(original);
        byte[] before = Alpha(TextureCodec.Decode(original).Pixels.ToArray());
        byte[] after = Alpha(TextureCodec.Decode(result.Surface).Pixels.ToArray());
        Assert.Equal(before.AsSpan().SequenceEqual(after), result.AlphaPreserved);
    }

    [Fact]
    public void QualityComparisonDistinguishesRgbAlphaAndExactMatches()
    {
        var original = new RgbaImage(1, 1, [255, 255, 255, 255]);
        TextureQualityMetrics identical = TextureProcessing.Compare(original, original);
        Assert.True(double.IsPositiveInfinity(identical.PsnrRgb));
        Assert.True(double.IsPositiveInfinity(identical.PsnrRgba));
        Assert.Equal(1, identical.Ssim);
        TextureQualityMetrics alphaOnly = TextureProcessing.Compare(original, new RgbaImage(1, 1, [255, 255, 255, 0]));
        Assert.True(double.IsPositiveInfinity(alphaOnly.PsnrRgb));
        Assert.Equal(6.020599913279624, alphaOnly.PsnrRgba, precision: 10);
        Assert.Equal(1, alphaOnly.Ssim);
        TextureQualityMetrics inverted = TextureProcessing.Compare(original, new RgbaImage(1, 1, [0, 0, 0, 0]));
        Assert.Equal(0, inverted.PsnrRgb);
        Assert.Equal(0, inverted.PsnrRgba);
        Assert.Equal(6.5025 / (65025 + 6.5025), inverted.Ssim, precision: 10);
        Assert.Throws<ArgumentException>(() => TextureProcessing.Compare(original, new RgbaImage(2, 1, new byte[8])));
        Assert.True(double.IsPositiveInfinity(TextureProcessing.Compare(original, new TextureSurface(1, 1, TextureFormat.R8G8B8A8Unorm, 1, new byte[] { 255, 255, 255, 255 })).PsnrRgba));
    }

    private static TextureSurface Surface(TextureFormat format, byte[] pixels) => new(16, 16, format, 1, pixels);
    private static byte[] Alpha(byte[] rgba) => rgba.Where((_, index) => index % 4 == 3).ToArray();

    // Adapted from TexFury's synthetic foliage alpha-edge scenario.
    private static byte[] Foliage(bool padded, byte edgeAlpha = 64)
    {
        var pixels = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
            {
                bool inside = x is >= 4 and < 12 && y is >= 4 and < 12;
                bool partial = x is >= 3 and < 13 && y is >= 3 and < 13 && !inside;
                int offset = (y * 16 + x) * 4;
                if (inside || padded)
                {
                    pixels[offset] = 32;
                    pixels[offset + 1] = 180;
                    pixels[offset + 2] = 48;
                }
                pixels[offset + 3] = inside ? (byte)255 : partial ? edgeAlpha : (byte)0;
            }
        return pixels;
    }
}
