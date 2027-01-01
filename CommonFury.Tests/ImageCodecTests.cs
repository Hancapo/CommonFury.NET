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
    public void PngAverageAndPaethReconstructEachChannelAndCheckTheZlibTrailer()
    {
        // Three RGBA rows, filtered with None, Average and Paeth in a stored deflate block.
        const string header = "89504E470D0A1A0A0000000D49484452000000030000000308060000005628B5BF";
        const string end = "0000000049454E44AE426082";
        const string single = "00000032494441547801012700D8FF00325A0FC84115AAF0BEA4069B03EAC5C1DEF7F2A4E68F92333B0427CEB71DE6B208772E4E5B9C788E1301CF77851F";
        const string split = "00000013494441547801012700D8FF00325A0FC84115AAF0BEA4069AA1FA0A"
            + "0000001F494441549B03EAC5C1DEF7F2A4E68F92333B0427CEB71DE6B208772E4E5B9C788E1301B14F4417";
        byte[] expected =
        [
            50, 90, 15, 200, 65, 21, 170, 240, 190, 164, 6, 155,
            3, 242, 200, 66, 25, 117, 93, 127, 250, 30, 100, 200,
            42, 192, 127, 95, 16, 39, 101, 246, 40, 108, 192, 146
        ];
        foreach (string data in new[] { single, split })
            Assert.Equal(expected, RgbaImage.Read(Convert.FromHexString(header + data + end)).Pixels.ToArray());

        // A bad Adler-32 with a valid outer chunk CRC.
        const string bad = "00000032494441547801012700D8FF00325A0FC84115AAF0BEA4069B03EAC5C1DEF7F2A4E68F92333B0427CEB71DE6B208772E4E5B9C788E1300B870B589";
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(Convert.FromHexString(header + bad + end)));
    }

    [Fact]
    public void JpegDcPredictionContinuesAcrossTransformBatches()
    {
        // 65 × 65 blocks, including a partial last row and column.
        byte[] pixels = new byte[513 * 513 * 4];
        pixels.AsSpan().Fill(64);
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        var image = new RgbaImage(513, 513, pixels);
        var encoded = image.Write(ImageFileFormat.Jpeg, quality: 100);
        Assert.True(RgbaImage.Read(encoded).Pixels.SequenceEqual(pixels));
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
