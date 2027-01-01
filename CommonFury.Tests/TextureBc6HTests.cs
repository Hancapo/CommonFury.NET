using System.Runtime.InteropServices;
using CommonFury.Textures;
using Xunit;

namespace CommonFury.Tests;

public sealed class TextureBc6HTests
{
    [Theory]
    [InlineData(TextureFormat.BC6HUf16, 0f)]
    [InlineData(TextureFormat.BC6HSf16, -8f)]
    public void FloatConversionPreservesRangeAndPadsPartialBlocks(TextureFormat format, float red)
    {
        Assert.True(TextureCodec.CanEncode(format));
        var source = Plane(7, 5, -8, 4, .125f);
        var compressed = TextureProcessing.ConvertFormat(source, format);
        Assert.Equal(64, compressed.Data.Length);
        Assert.Equal(format, compressed.Format);
        var decoded = TextureProcessing.ConvertFormat(compressed, source.Format);
        CheckColor(decoded, red, 4, .125f);
        var resized = TextureProcessing.Resize(compressed, 3, 2);
        CheckColor(TextureProcessing.ConvertFormat(resized, source.Format), red, 4, .125f);
        var mipped = TextureProcessing.GenerateMipmaps(compressed);
        Assert.Equal(3, mipped.MipCount);
        Assert.Equal(compressed.Data.ToArray(), mipped.GetEncodedSlice().ToArray());
        CheckColor(TextureProcessing.ConvertFormat(mipped, source.Format), red, 4, .125f);
        Assert.Equal([0, 255, 32, 255], TextureCodec.Decode(compressed).Pixels[..4].ToArray());
    }

    [Fact]
    public void MixedSignsDoNotExtrapolateIntoLargerExponents()
    {
        // A zero crossing in red and blue previously drove the second blue sample to -16152.
        float[] values =
        [
            .4985733f, 4.640567f, -.8820913f, 1, -1.107277f, 3.178957f, -1.964524f, 1,
            .5630186f, 4.139843f, -1.026681f, 1, 1.131268f, 4.18875f, -.82552f, 1,
            .4970403f, 4.626298f, -1.032314f, 1, 1.317604f, 4.878695f, -.6766074f, 1,
            .4292727f, 3.995538f, -1.155734f, 1, 2.225522f, 4.908343f, -.2134062f, 1,
            .9512976f, 4.908696f, -.8751938f, 1, 1.595012f, 4.997705f, -.5316707f, 1,
            2.136556f, 5.160605f, -.361571f, 1, 2.458387f, 5.007826f, -.2124532f, 1,
            1.701311f, 5.482001f, -.415876f, 1, 2.007592f, 5.3888f, -.3874301f, 1,
            2.907354f, 5.651374f, .0326669f, 1, 2.926208f, 5.339575f, .03016709f, 1
        ];
        var source = new TextureSurface(4, 4, TextureFormat.R32G32B32A32Float, 1, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var encoded = TextureProcessing.ConvertFormat(source, TextureFormat.BC6HSf16);
        var decoded = TextureProcessing.ConvertFormat(encoded, source.Format);
        var pixels = MemoryMarshal.Cast<byte, float>(decoded.Data.Span);
        Assert.InRange(pixels[6], -2.1f, -1.8f);
        for (int i = 0; i < 64; i += 4)
        {
            Assert.InRange(pixels[i], -1.2f, 3.1f);
            Assert.InRange(pixels[i + 1], 3f, 6f);
            Assert.InRange(pixels[i + 2], -2.1f, .04f);
        }
    }

    [Theory]
    [InlineData(TextureFormat.BC6HUf16)]
    [InlineData(TextureFormat.BC6HSf16)]
    public void HdrNoiseStaysWithinTheInputRangePlusEndpointQuantization(TextureFormat format)
    {
        var random = new Random(24);
        float lower = format == TextureFormat.BC6HSf16 ? -32 : 0;
        var values = new float[67 * 65 * 4];
        for (int i = 0; i < values.Length; i++)
            values[i] = lower + (32 - lower) * random.NextSingle();
        var source = new TextureSurface(67, 65, TextureFormat.R32G32B32A32Float, 1, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var encoded = TextureProcessing.ConvertFormat(source, format);
        var decoded = TextureProcessing.ConvertFormat(encoded, source.Format);
        foreach (float value in MemoryMarshal.Cast<byte, float>(decoded.Data.Span))
            Assert.InRange(value, lower * 1.05f, 34f);
    }

    [Fact]
    public void VolumeFiltersSignedFloatSlicesBeforeReencoding()
    {
        var a = Plane(2, 2, -8, -2, 2);
        var b = Plane(2, 2, 2, 6, 4);
        var volume = new TextureSurface(2, 2, a.Format, 1, a.Data.ToArray().Concat(b.Data.ToArray()).ToArray(),
            new TextureShape(TextureDimension.Volume, 2));
        var encoded = TextureProcessing.ConvertFormat(volume, TextureFormat.BC6HSf16);
        var result = TextureProcessing.GenerateMipmaps(encoded, filter: ImageFilter.Box);
        Assert.Equal(volume.Shape, result.Shape);
        Assert.Equal(encoded.Data.ToArray(), result.Data[..32].ToArray());
        var decoded = TextureProcessing.ConvertFormat(result, a.Format);
        var last = new TextureSurface(1, 1, a.Format, 1, decoded.GetEncodedSlice(1));
        CheckColor(last, -3, 2, 3);
    }

    [Fact]
    public void RgbaInputIgnoresAlphaAndSerialAndParallelResultsMatch()
    {
        const int width = 37, height = 33;
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
            (rgba[i], rgba[i + 1], rgba[i + 2]) = (64, 128, 255);
        var options = new TextureEncodingOptions { Format = TextureFormat.BC6HUf16, MaxDegreeOfParallelism = 1 };
        var serial = TextureCodec.Encode(new RgbaImage(width, height, rgba), options);
        for (int i = 3; i < rgba.Length; i += 4)
            rgba[i] = (byte)i;
        var parallel = TextureCodec.Encode(new RgbaImage(width, height, rgba), options with { MaxDegreeOfParallelism = 4 });
        Assert.Equal(serial.Data.ToArray(), parallel.Data.ToArray());
        CheckColor(TextureProcessing.ConvertFormat(serial, TextureFormat.R32G32B32A32Float), 64 / 255f, 128 / 255f, 1);
    }

    [Fact]
    public void UnsignedEncodingSanitizesNonFiniteInputsAndDiscardsAlpha()
    {
        var source = Plane(4, 4, float.NegativeInfinity, float.PositiveInfinity, float.NaN);
        var blocks = TextureProcessing.ConvertFormat(source, TextureFormat.BC6HUf16);
        CheckColor(TextureProcessing.ConvertFormat(blocks, source.Format), 0, 65504, 0);
    }

    [Fact]
    public void HalfGradientRetainsSpatialVariationAndChannelOrder()
    {
        var values = new Half[4 * 4 * 2];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                values[(y * 4 + x) * 2] = (Half)(2 + x * .5f + y * .125f);
                values[(y * 4 + x) * 2 + 1] = (Half)8;
            }
        var source = new TextureSurface(4, 4, TextureFormat.R16G16Float, 1, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var encoded = TextureProcessing.ConvertFormat(source, TextureFormat.BC6HUf16);
        var decoded = TextureProcessing.ConvertFormat(encoded, source.Format);
        var result = MemoryMarshal.Cast<byte, Half>(decoded.Data.Span);
        for (int i = 0; i < result.Length; i++)
            Assert.InRange(Math.Abs((float)result[i] - (float)values[i]), 0, .15f);
    }

    private static TextureSurface Plane(int width, int height, float r, float g, float b)
    {
        var values = new float[width * height * 4];
        for (int i = 0; i < values.Length; i += 4)
            (values[i], values[i + 1], values[i + 2], values[i + 3]) = (r, g, b, 0);
        return new(width, height, TextureFormat.R32G32B32A32Float, 1, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }

    private static void CheckColor(TextureSurface surface, float r, float g, float b)
    {
        var values = MemoryMarshal.Cast<byte, float>(surface.Data.Span);
        float[] expected = [r, g, b, 1];
        for (int i = 0; i < values.Length; i++)
        {
            float channel = expected[i % 4];
            Assert.InRange(Math.Abs(values[i] - channel), 0, .001f + .02f * Math.Abs(channel));
        }
    }
}
