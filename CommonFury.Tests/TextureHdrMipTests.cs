using System.Buffers.Binary;
using CommonFury.Textures;
using Xunit;

namespace CommonFury.Tests;

public sealed class TextureHdrMipTests
{
    [Theory]
    [InlineData(TextureFormat.R16Float, 1, true)]
    [InlineData(TextureFormat.R16G16Float, 2, true)]
    [InlineData(TextureFormat.R16G16B16A16Float, 4, true)]
    [InlineData(TextureFormat.R32Float, 1, false)]
    [InlineData(TextureFormat.R32G32Float, 2, false)]
    [InlineData(TextureFormat.R32G32B32A32Float, 4, false)]
    public void LinearFloatMipsKeepSignedRangeAndSmallDifferences(TextureFormat format, int channels, bool half)
    {
        float step = half ? 1f / 1024 : 1f / 8388608;
        float[] first = [-12, 1, 8, 1], second = [4, 1 + 2 * step, 32, 1];
        float[] average = [-4, 1 + step, 20, 1];
        byte[] pixels = [.. Encode(first), .. Encode(second)];
        foreach (bool depthOnly in new[] { false, true })
        {
            var shape = depthOnly ? new TextureShape(TextureDimension.Volume, 2) : TextureShape.TwoD;
            var source = new TextureSurface(depthOnly ? 1 : 2, 1, format, 1, pixels, shape);
            var result = TextureProcessing.GenerateMipmaps(source, filter: ImageFilter.Box);
            Assert.Equal(shape, result.Shape);
            Assert.Equal(format, result.Format);
            Assert.Equal(pixels, result.Data[..pixels.Length].ToArray());
            Assert.Equal(Encode(average), result.GetEncodedSlice(1).ToArray());
        }

        byte[] Encode(float[] values)
        {
            byte[] bytes = new byte[channels * (half ? 2 : 4)];
            for (int i = 0; i < channels; i++)
                if (half)
                    BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(i * 2), (Half)values[i]);
                else
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), values[i]);
            return bytes;
        }
    }

    [Fact]
    public void HalfVolumeRoundsOnlyAfterFilteringDepth()
    {
        // The two planes average to 1 + 0.5 ulp and 1 + 1 ulp. Rounding the first
        // plane to half before filtering Z would give a final value of 1.
        byte[] pixels = [0, 0x3c, 1, 0x3c, 1, 0x3c, 1, 0x3c];
        var volume = new TextureSurface(2, 1, TextureFormat.R16Float, 1, pixels, new TextureShape(TextureDimension.Volume, 2));
        var result = TextureProcessing.GenerateMipmaps(volume, filter: ImageFilter.Box);
        Assert.Equal([1, 0x3c], result.GetEncodedSlice(1).ToArray());
    }

    [Fact]
    public void PackedFloatMipsUseAllThreeUnsignedChannels()
    {
        // R = 2 and 4, G = 8 and 16, B = 1/1024 and 3/1024.
        byte[] pixels = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(pixels, 0x400u | 0x480u << 11 | 0xa0u << 22);
        BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(4), 0x440u | 0x4c0u << 11 | 0xd0u << 22);
        var source = new TextureSurface(2, 1, TextureFormat.R11G11B10Float, 1, pixels);
        var result = TextureProcessing.GenerateMipmaps(source, filter: ImageFilter.Box);
        Assert.Equal(0x420u | 0x4a0u << 11 | 0xc0u << 22, BinaryPrimitives.ReadUInt32LittleEndian(result.GetEncodedSlice(1).Span));
    }

    [Fact]
    public void OddVolumeRebuildsEveryLevelFromFloatSamples()
    {
        var shape = new TextureShape(TextureDimension.Volume, 9);
        const TextureFormat format = TextureFormat.R32Float;
        byte[] data = new byte[TextureLayout.DataSize(5, 3, format, 2, shape)];
        for (int i = 0; i < 5 * 3 * 9; i++)
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4), -2.125f);
        var source = new TextureSurface(5, 3, format, 2, data, shape);
        foreach (ImageFilter filter in Enum.GetValues<ImageFilter>())
        {
            var chain = TextureProcessing.GenerateMipmaps(source, filter: filter);
            Assert.Equal([9, 4, 2, 1], chain.Subresources.Select(p => p.Depth));
            for (int i = chain.Mips[1].Offset; i < chain.Data.Length; i += 4)
                Assert.Equal(-2.125f, BinaryPrimitives.ReadSingleLittleEndian(chain.Data.Span[i..]), 5);
        }
    }

    [Fact]
    public void FloatAlphaWeightsColorsWithoutClampingHdr()
    {
        float[] values = [16, 0, -4, 0.25f, 0, 8, 0, 0.75f];
        byte[] pixels = values.SelectMany(BitConverter.GetBytes).ToArray();
        var source = new TextureSurface(2, 1, TextureFormat.R32G32B32A32Float, 1, pixels);
        var result = TextureProcessing.GenerateMipmaps(source, filter: ImageFilter.Box);
        float[] expected = [4, 6, -1, 0.5f];
        Assert.Equal(expected.SelectMany(BitConverter.GetBytes).ToArray(), result.GetEncodedSlice(1).ToArray());
    }
}
