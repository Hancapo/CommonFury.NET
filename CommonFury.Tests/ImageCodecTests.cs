using System.Buffers.Binary;
using CommonFury.Textures;
using Xunit;

namespace CommonFury.Tests;

public sealed class ImageCodecTests
{
    [Theory]
    [InlineData(ImageFileFormat.Png)]
    [InlineData(ImageFileFormat.Bmp)]
    [InlineData(ImageFileFormat.Tga)]
    [InlineData(ImageFileFormat.Jpeg)]
    public void OddSizesRoundtripAndRejectTruncationAndOversizedOutput(ImageFileFormat format)
    {
        var pixels = new byte[37 * 19 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int x = i / 4 % 37, y = i / 4 / 37;
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)(6 * x), (byte)(12 * y), (byte)(x + y), (byte)i);
        }
        var source = new RgbaImage(37, 19, pixels);
        byte[] encoded = source.Write(format, quality: 98);
        var result = RgbaImage.Read(encoded);
        Assert.Equal((37, 19), (result.Width, result.Height));
        if (format == ImageFileFormat.Jpeg)
        {
            Assert.True(encoded.AsSpan().StartsWith((ReadOnlySpan<byte>)[255, 216]));
            Assert.False(result.HasTransparency);
            Assert.True(TextureProcessing.Compare(source, result).PsnrRgb > 40);
        }
        else
            Assert.Equal(pixels, result.Pixels.ToArray());
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(encoded.AsSpan(0, encoded.Length - 1)));
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(encoded, pixels.Length - 1));
    }

    [Fact]
    public void ReadsProgressiveSubsampledJpegWithRestarts()
    {
        var image = RgbaImage.Read(Path.Combine(AppContext.BaseDirectory, "ReferenceData", "textures", "progressive.jpg"));
        Assert.Equal((19, 17), (image.Width, image.Height));
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var p = image.Pixels.Slice((y * 19 + x) * 4, 4);
                Assert.InRange(Math.Abs(p[0] - 12 * x), 0, 12);
                Assert.InRange(Math.Abs(p[1] - 14 * y), 0, 12);
                Assert.InRange(Math.Abs(p[2] - 7 * (x + y)), 0, 12);
                Assert.Equal(255, p[3]);
            }
    }

    [Fact]
    public void TgaRunsHonorOriginAndCannotOverrunTheImage()
    {
        byte[] data = [0,0,10, 0,0,0,0,0, 0,0,0,0, 2,0,2,0,24,16,
            129, 255,0,0, 1, 0,0,255, 0,255,0];
        Assert.Equal([0, 255, 0, 255, 255, 0, 0, 255, 0, 0, 255, 255, 0, 0, 255, 255], RgbaImage.Read(data).Pixels.ToArray());
        data[18] = 132;
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(data));
    }

    [Fact]
    public void BmpWritesBottomUpAndReadsBothOrientations()
    {
        byte[] pixels = [1, 2, 3, 4, 5, 6, 7, 8];
        var bmp = new RgbaImage(1, 2, pixels).Write(ImageFileFormat.Bmp);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22)));
        Assert.Equal([7, 6, 5, 8, 3, 2, 1, 4], bmp[^8..]);
        Assert.Equal(pixels, RgbaImage.Read(bmp).Pixels.ToArray());
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), -2);
        Assert.Equal([5, 6, 7, 8, 1, 2, 3, 4], RgbaImage.Read(bmp).Pixels.ToArray());
    }

    [Theory]
    [InlineData(513, 257, 175, 141)]
    [InlineData(257, 513, 141, 175)]
    [InlineData(17, 257, 33, 513)]
    public void ResamplingIsIndependentOfWorkerCount(int width, int height, int w, int h)
    {
        byte[] input = new byte[width * height * 4];
        new Random(13).NextBytes(input);
        foreach (ImageFilter filter in Enum.GetValues<ImageFilter>())
        {
            var options = new ImageResizeOptions(filter);
            var expected = ImageResampler.Resize(input, width, height, w, h, options, maxThreads: 1);
            Assert.Equal(expected, ImageResampler.Resize(input, width, height, w, h, options, maxThreads: 3));
        }
    }

    [Fact]
    public void RejectsBadChecksumsAndOverflowingBmpDimensions()
    {
        var image = new RgbaImage(4, 4, new byte[64]);
        byte[] png = image.Write();
        png[30] ^= 1;
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(png));
        byte[] bmp = image.Write(ImageFileFormat.Bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), int.MinValue);
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(bmp));
    }

    [Fact]
    public void ResamplingPreservesHiddenColorAndWeightsVisibleColorsByAlpha()
    {
        var image = new RgbaImage(2, 1, [255, 0, 0, 0, 0, 255, 0, 255]);
        Assert.Equal([255, 0, 0, 0], image.Resize(4, 1, new(ImageFilter.Point)).Pixels[..4].ToArray());
        Assert.Equal([0, 255, 0, 128], image.Resize(1, 1, new(ImageFilter.Box)).Pixels.ToArray());
        var transparent = new RgbaImage(1, 2, [123, 45, 67, 0, 123, 45, 67, 0]);
        Assert.Equal([123, 45, 67, 0], transparent.Resize(1, 1).Pixels.ToArray());
    }
}
