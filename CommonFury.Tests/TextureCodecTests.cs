using System.Buffers.Binary;
using CommonFury.Textures;
using Xunit;

namespace CommonFury.Tests;

public sealed class TextureCodecTests
{
    // Digests from an independent block decoder. Rotate BC7 prefixes to exercise all eight modes equally.
    [Theory]
    [InlineData(TextureFormat.BC1Unorm, "950492253AEF691EF049B303B25B2A58CAA6DD3A41790625DC49F47248B28F92")]
    [InlineData(TextureFormat.BC2Unorm, "89F5BBA623C020039B8F7EDCEEB7A206B7BC79825F282A2E565F69035D30A8CA")]
    [InlineData(TextureFormat.BC3Unorm, "4A73DFB6D47C52864E903EBCD5F05764F2F7423EB71CE0AAB09B2A630EDDFA88")]
    [InlineData(TextureFormat.BC4Unorm, "74AC65F4BEC162D8767CE0B42233A9DC39D0A99CB5060BCB11EF735BEFA4B48C")]
    [InlineData(TextureFormat.BC5Unorm, "90C34701F79301D56C1B068CD9057EB82EEF1D63F7858B5641FC186314080B50")]
    [InlineData(TextureFormat.BC6HUf16, "10ACA444A8473A16FB46AA6605245A7C888007874D07FF4211ACD71C8B78ABDA")]
    [InlineData(TextureFormat.BC6HSf16, "583B687622931ABF415C186191E1082BD307DD58F02F9FD3296D4629985B3A9B")]
    [InlineData(TextureFormat.BC7Unorm, "9E0E23D78498148CB3CA8AD756F3DF69DB17FACD73E8B1E3953C32CF39788A0D")]
    public void DecodesSyntheticBlocksToReferencePixels(TextureFormat format, string expected)
    {
        var data = new byte[TextureLayout.SurfaceSize(256, 256, format)];
        new Random((int)format).NextBytes(data);
        if (format == TextureFormat.BC7Unorm)
            for (int i = 0; i < 4096; i++)
                data[16 * i] = (byte)((data[16 * i] | 1) << (i % 8));
        var surface = new TextureSurface(256, 256, format, 1, data);
        ReadOnlySpan<byte> pixels = TextureFormats.IsBc6H(format)
            ? TextureProcessing.ConvertFormat(surface, TextureFormat.R32G32B32A32Float).Data.Span
            : TextureCodec.Decode(surface).Pixels;
        Assert.Equal(expected, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels)));
    }

    [Theory]
    [InlineData(TextureFormat.BC4Unorm)]
    [InlineData(TextureFormat.BC5Unorm)]
    public void ChannelIndicesPackInTexelOrderAcrossBothHalves(TextureFormat format)
    {
        // Exact 8-entry ramp from 252 to 0, with the green channel running in reverse.
        byte[] rgba = new byte[64];
        for (int i = 0; i < 16; i++)
        {
            rgba[4 * i] = (byte)((i * 3 % 8) * 36);
            rgba[4 * i + 1] = (byte)(252 - rgba[4 * i]);
        }
        var surface = TextureCodec.Encode(new RgbaImage(4, 4, rgba), new() { Format = format, GenerateMipmaps = false });
        var pixels = TextureCodec.Decode(surface).Pixels;
        for (int i = 0; i < 64; i += 4)
        {
            Assert.Equal(rgba[i], pixels[i]);
            Assert.Equal(format == TextureFormat.BC4Unorm ? rgba[i] : rgba[i + 1], pixels[i + 1]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndependentColorAndAlphaRampsKeepTheExtraIndexBit(bool alpha)
    {
        byte[] rgba = new byte[64];
        byte[] four = [255, 171, 84, 0], eight = [255, 219, 183, 147, 108, 72, 36, 0];
        for (int i = 0; i < 16; i++)
        {
            byte coarse = four[i / 4], fine = eight[i % 8];
            rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = alpha ? coarse : fine;
            rgba[i * 4 + 3] = alpha ? fine : coarse;
        }
        var surface = TextureCodec.Encode(new RgbaImage(4, 4, rgba), new() { Format = TextureFormat.BC7Unorm, GenerateMipmaps = false });
        Assert.Equal(rgba, TextureCodec.Decode(surface).Pixels.ToArray());
    }

    [Theory]
    [InlineData(257, 257, ImageFilter.Mitchell)]
    [InlineData(128, 64, ImageFilter.Mitchell)]
    [InlineData(65, 128, ImageFilter.Mitchell)]
    [InlineData(256, 256, ImageFilter.Point)]
    public void MipsMatchIndependentResizesOfTheOriginal(int width, int height, ImageFilter filter)
    {
        var pixels = new byte[width * height * 4];
        new Random(41).NextBytes(pixels);
        var image = new RgbaImage(width, height, pixels);
        foreach (var format in new[] { TextureFormat.R8G8B8A8Unorm, TextureFormat.R8G8B8A8UnormSrgb })
        {
            var options = new TextureEncodingOptions { Format = format, MipFilter = filter };
            var surface = TextureCodec.Encode(image, options);
            for (int level = 1; level < surface.MipCount; level++)
            {
                TextureMip mip = surface.Mips[level];
                var expected = image.Resize(mip.Width, mip.Height, options.MipResizeOptions);
                Assert.True(expected.Pixels.SequenceEqual(surface.GetEncodedSlice(level).Span));
            }
        }
    }

    [Fact]
    public void ChannelSearchMatchesScalarPaletteScoringAtEveryRange()
    {
        // One block for each possible nonzero range with both endpoints inside (0, 255).
        var pixels = new byte[253 * 64];
        var random = new Random(52);
        for (int range = 1; range <= 253; range++)
        {
            int min = random.Next(1, 255 - range);
            for (int i = 0; i < 16; i++)
            {
                int offset = (i / 4 * 253 + range - 1) * 16 + i % 4 * 4;
                pixels[offset] = (byte)(min + (i == 0 ? 0 : i == 1 ? range : random.Next(range + 1)));
            }
        }
        var image = new RgbaImage(253 * 4, 4, pixels);
        for (int effort = 0; effort <= 4; effort++)
        {
            var surface = TextureCodec.Encode(image, new() { Format = TextureFormat.BC4Unorm, GenerateMipmaps = false, Quality = effort / 4f });
            for (int n = 0; n < 253; n++)
            {
                int min = pixels[n * 16], max = pixels[n * 16 + 4];
                int best = int.MaxValue;
                ulong expected = 0;
                for (int pass = 0; pass <= effort; pass++)
                {
                    int a = pass == 1 ? min : Math.Max(min, max - pass);
                    int b = pass == 1 ? max : Math.Min(max, min + pass);
                    int[] palette = [a, b, 0, 0, 0, 0, 0, 255];
                    int steps = a > b ? 7 : 5;
                    for (int k = 1; k < steps; k++)
                        palette[k + 1] = ((steps - k) * a + k * b + steps / 2) / steps;
                    int error = 0;
                    ulong bits = (uint)(a | b << 8);
                    for (int i = 0; i < 16; i++)
                    {
                        int sample = pixels[(i / 4 * 253 + n) * 16 + i % 4 * 4];
                        int index = 0;
                        for (int k = 1; k < 8; k++)
                            if (Math.Abs(sample - palette[k]) < Math.Abs(sample - palette[index]))
                                index = k;
                        int delta = palette[index] - sample;
                        error += delta * delta;
                        bits |= (ulong)index << (16 + i * 3);
                    }
                    if (error < best)
                        (best, expected) = (error, bits);
                }
                Assert.Equal(expected, BinaryPrimitives.ReadUInt64LittleEndian(surface.Data.Span[(8 * n)..]));
            }
        }
    }

    [Fact]
    public void FastBc1PacksFourColorRampAndClampsPartialBlocks()
    {
        // Black and white endpoints give an exact four-color ramp. The last
        // column and row are repeated to fill the second block.
        byte[] ramp = [255, 0, 170, 85, 0, 255, 85];
        var pixels = new byte[7 * 3 * 4];
        for (int i = 0; i < 21; i++)
            pixels.AsSpan(i * 4, 3).Fill(ramp[i % 7]);
        var options = new TextureEncodingOptions { Format = TextureFormat.BC1Unorm, Quality = 0, GenerateMipmaps = false };
        var surface = TextureCodec.Encode(new RgbaImage(7, 3, pixels), options);
        Assert.Equal([255, 255, 0, 0, 0xe4, 0xe4, 0xe4, 0xe4,
                      255, 255, 0, 0, 0xf1, 0xf1, 0xf1, 0xf1], surface.Data.ToArray());
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void OpaqueBc1MatchesPunchThroughWithNoTransparentTexels(float quality)
    {
        var pixels = new byte[127 * 93 * 4];
        new Random(88).NextBytes(pixels);
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        var image = new RgbaImage(127, 93, pixels);
        var options = new TextureEncodingOptions { Format = TextureFormat.BC1UnormSrgb, Quality = quality, GenerateMipmaps = false };
        var opaque = TextureCodec.Encode(image, options);
        var cutout = TextureCodec.Encode(image, options with { Bc1Alpha = Bc1AlphaMode.PunchThrough });
        Assert.True(opaque.Data.Span.SequenceEqual(cutout.Data.Span));
    }

    public static TheoryData<TextureFormat, Bc1AlphaMode, float> ParallelCases()
    {
        var cases = new TheoryData<TextureFormat, Bc1AlphaMode, float>();
        TextureFormat[] formats =
        [
            TextureFormat.BC1Unorm, TextureFormat.BC1UnormSrgb, TextureFormat.BC2Unorm, TextureFormat.BC3Unorm,
            TextureFormat.BC3UnormSrgb, TextureFormat.BC4Unorm, TextureFormat.BC5Unorm, TextureFormat.BC7Unorm, TextureFormat.BC7UnormSrgb,
        ];
        foreach (float quality in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
        {
            foreach (TextureFormat format in formats)
                cases.Add(format, Bc1AlphaMode.Opaque, quality);
            cases.Add(TextureFormat.BC1Unorm, Bc1AlphaMode.PunchThrough, quality);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(ParallelCases))]
    public void ParallelEncodeMatchesSerialEncodeByteForByte(TextureFormat format, Bc1AlphaMode alpha, float quality)
    {
        // 66 x 1030: the first two mips split into several strips of block rows, with partial edge blocks in both directions.
        const int width = 66, height = 1030;
        var rgba = new byte[width * height * 4];
        new Random(11).NextBytes(rgba);
        var image = new RgbaImage(width, height, rgba);
        var options = new TextureEncodingOptions { Format = format, Bc1Alpha = alpha, Quality = quality, MinimumMipDimension = 4 };

        TextureSurface serial = TextureCodec.Encode(image, options with { MaxDegreeOfParallelism = 1 });
        TextureSurface parallel = TextureCodec.Encode(image, options);
        TextureSurface capped = TextureCodec.Encode(image, options with { MaxDegreeOfParallelism = 3 });

        Assert.Equal(serial.MipCount, parallel.MipCount);
        Assert.True(serial.Data.Span.SequenceEqual(parallel.Data.Span));
        Assert.True(serial.Data.Span.SequenceEqual(capped.Data.Span));
    }

    [Theory]
    [InlineData(TextureFormat.BC1Unorm, 8)]
    [InlineData(TextureFormat.BC3Unorm, 16)]
    [InlineData(TextureFormat.BC5Unorm, 16)]
    [InlineData(TextureFormat.BC7Unorm, 16)]
    public void LargeBlockCompressedMipsDecodeExactlyLikeTheirBlockRowsAlone(TextureFormat format, int blockBytes)
    {
        // 600 x 1030: strip-decoded (>= 512 x 512), with a partial last block row.
        const int width = 600, height = 1030;
        var rgba = new byte[width * height * 4];
        new Random(7).NextBytes(rgba);
        TextureSurface surface = TextureCodec.Encode(new RgbaImage(width, height, rgba), new() { Format = format, GenerateMipmaps = false, Quality = 0 });
        byte[] whole = TextureCodec.Decode(surface).Pixels.ToArray();

        // Each run of 16 block rows, decoded as its own small surface (serial path), must match the same rows.
        ReadOnlyMemory<byte> encoded = surface.GetEncodedSlice();
        int pitch = (width + 3) / 4 * blockBytes, blockRows = (height + 3) / 4;
        Assert.Equal(pitch * blockRows, encoded.Length);
        for (int first = 0; first < blockRows; first += 16)
        {
            int rows = Math.Min(16, blockRows - first), y = first * 4, h = Math.Min(rows * 4, height - y);
            var part = new TextureSurface(width, h, format, 1, encoded.Slice(first * pitch, rows * pitch));
            Assert.True(TextureCodec.Decode(part).Pixels.SequenceEqual(whole.AsSpan(y * width * 4, h * width * 4)), $"rows {y}..{y + h}");
        }
    }

    [Theory]
    [InlineData(TextureFormat.BC1Unorm)]
    [InlineData(TextureFormat.BC2Unorm)]
    [InlineData(TextureFormat.BC3Unorm)]
    [InlineData(TextureFormat.BC4Unorm)]
    [InlineData(TextureFormat.BC5Unorm)]
    [InlineData(TextureFormat.BC7UnormSrgb)]
    public void EncodedImagesRoundtripThroughDds(TextureFormat format)
    {
        byte[] pixels = new byte[8 * 8 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        { pixels[i] = 192; pixels[i + 1] = 64; pixels[i + 2] = 32; pixels[i + 3] = 255; }
        var image = new RgbaImage(8, 8, pixels);
        Array.Clear(pixels);
        TextureSurface surface = TextureCodec.Encode(image, new() { Format = format });
        Assert.Equal(4, surface.MipCount);
        Assert.Equal(format, surface.Format);
        TextureSurface reread = DdsCodec.Read(DdsCodec.Write(surface));
        Assert.Equal(surface.Data.ToArray(), reread.Data.ToArray());
        RgbaImage decoded = TextureCodec.Decode(reread);
        Assert.Equal(8, decoded.Width);
        Assert.Equal(8, decoded.Height);
        Assert.InRange(decoded.Pixels[0], (byte)180, (byte)204);
        Assert.Equal(1, TextureCodec.Decode(reread, 3).Width);
        Assert.False(decoded.HasTransparency);
    }

    [Fact]
    public void FirstMipIsKeptAndTheRestAreGenerated()
    {
        var rgba = new byte[16 * 16 * 4];
        new Random(3).NextBytes(rgba);
        var image = new RgbaImage(16, 16, rgba);
        var options = new TextureEncodingOptions { Format = TextureFormat.BC3Unorm, Quality = 0.5f };
        TextureSurface full = TextureCodec.Encode(image, options);
        byte[] firstMip = Enumerable.Range(0, full.Mips[0].Length).Select(i => (byte)i).ToArray();

        TextureSurface kept = TextureCodec.Encode(image, options, firstMip);

        Assert.Equal(full.MipCount, kept.MipCount);
        Assert.Equal(firstMip, kept.Data.Span[..full.Mips[0].Length].ToArray());
        Assert.Equal(full.Data.Span[full.Mips[0].Length..].ToArray(), kept.Data.Span[full.Mips[0].Length..].ToArray());
        Assert.Throws<ArgumentException>(() => TextureCodec.Encode(image, options, firstMip.AsSpan(1)));
        Assert.Throws<ArgumentException>(() => TextureCodec.Encode(image, options, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Bc1DecodesKnownPalettesAndTransparentTexelsToZero()
    {
        // Red/blue four-colour block: indices 0,1,2,3 repeated per row.
        var opaque = new TextureSurface(4, 4, TextureFormat.BC1Unorm, 1, new byte[] { 0x00, 0xF8, 0x1F, 0x00, 0xE4, 0xE4, 0xE4, 0xE4 });
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 0, 255, 255, 170, 0, 85, 255, 85, 0, 170, 255 }, TextureCodec.Decode(opaque).Pixels[..16].ToArray());
        // c0 <= c1 selects three-colour mode with transparent index 3.
        var transparent = new TextureSurface(4, 4, TextureFormat.BC1Unorm, 1, new byte[] { 0x1F, 0x00, 0x00, 0xF8, 0xFF, 0xFF, 0xFF, 0xFF });
        Assert.All(TextureCodec.Decode(transparent).Pixels.ToArray().Chunk(4), pixel => Assert.Equal(new byte[4], pixel));
    }

    [Fact]
    public void PunchThroughKeepsOpaqueBlocksFourColourAndClearsTransparentTexels()
    {
        // Left block opaque gradient, right block with one transparent texel.
        const int width = 8, height = 4;
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        { rgba[i * 4] = (byte)(i * 8); rgba[i * 4 + 1] = (byte)(255 - i * 8); rgba[i * 4 + 2] = 90; rgba[i * 4 + 3] = 255; }
        rgba[(0 * width + 4) * 4 + 3] = 0;
        var options = new TextureEncodingOptions { Format = TextureFormat.BC1Unorm, GenerateMipmaps = false, Bc1Alpha = Bc1AlphaMode.PunchThrough };
        TextureSurface surface = TextureCodec.Encode(new RgbaImage(width, height, rgba), options);
        ReadOnlySpan<byte> blocks = surface.Data.Span;
        Assert.True(BinaryPrimitives.ReadUInt16LittleEndian(blocks) > BinaryPrimitives.ReadUInt16LittleEndian(blocks[2..]), "Opaque blocks use four-colour mode.");
        Assert.True(BinaryPrimitives.ReadUInt16LittleEndian(blocks[8..]) <= BinaryPrimitives.ReadUInt16LittleEndian(blocks[10..]), "Transparent texels require three-colour mode.");
        RgbaImage decoded = TextureCodec.Decode(surface);
        Assert.Equal(new byte[4], decoded.Pixels.Slice(4 * 4, 4).ToArray());
        Assert.Equal(255, decoded.Pixels[3]);
    }

    [Fact]
    public void ImageIoAndUncompressedConversionsHaveOwnedStorageAndCheckedLimits()
    {
        var image = new RgbaImage(2, 2, [255, 0, 0, 255, 0, 255, 0, 0, 0, 0, 255, 128, 255, 255, 255, 255]);
        byte[] png = image.Write(ImageFileFormat.Png);
        RgbaImage decoded = RgbaImage.Read(png);
        Assert.Equal(image.Pixels.ToArray(), decoded.Pixels.ToArray());
        Assert.True(decoded.HasTransparency);
        foreach (TextureFormat format in new[] { TextureFormat.R8G8B8A8Unorm, TextureFormat.B8G8R8A8Unorm, TextureFormat.R16G16B16A16Float, TextureFormat.R32G32B32A32Float })
        {
            TextureSurface surface = TextureCodec.Encode(image, new() { Format = format, GenerateMipmaps = false });
            Assert.Equal(image.Pixels.ToArray(), TextureCodec.Decode(surface).Pixels.ToArray());
        }
        Assert.Equal(1, image.Resize(1, 1).Width);
        Assert.Same(image, image.Resize(2, 2));
        Assert.Throws<ArgumentException>(() => new RgbaImage(2, 2, [1, 2, 3]));
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read(png, maximumBytes: 4));
        Assert.Throws<InvalidDataException>(() => RgbaImage.Read("invalid image"u8));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Write(quality: 0));
    }

    // Made with one pixel at a time: resizing them in groups must not change a byte.
    [Theory]
    [InlineData(ImageColorSpace.Linear, "72B1BCE8346C1B7B54D6C9AE05EF9AC9")]
    [InlineData(ImageColorSpace.Srgb, "6975CC6287B09568A88F30CC36ADA9AB")]
    public void ResizesToTheSameBytesWhateverTheShape(ImageColorSpace space, string expected)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var random = new Random(5);
        foreach (var (width, height) in new[] { (1, 1), (3, 5), (17, 64), (128, 128), (300, 7), (57, 130) })
            foreach (int alpha in new[] { 255, 0, -1 })
            {
                var pixels = new byte[width * height * 4];
                random.NextBytes(pixels);
                for (int i = 3; alpha >= 0 && i < pixels.Length; i += 4)
                    pixels[i] = (byte)alpha;
                var image = new RgbaImage(width, height, pixels);
                foreach (var (w, h) in new[] { (1, 1), (4, 4), (96, 96), (width, 31), (40, height), (5, 260) })
                    foreach (var filter in Enum.GetValues<ImageFilter>())
                        hash.AppendData(image.Resize(w, h, new ImageResizeOptions(filter, space)).Pixels);
            }
        Assert.Equal(expected, Convert.ToHexString(hash.GetHashAndReset())[..32]);
    }

    [Fact]
    public void SaveWritesAReadableFile()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var image = new RgbaImage(3, 2, Enumerable.Range(0, 24).Select(i => (byte)(i * 10)).ToArray());
            string path = Path.Combine(directory, "image.png");
            image.Save(path);
            Assert.Equal(image.Pixels.ToArray(), RgbaImage.Read(path).Pixels.ToArray());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(TextureFormat.BC1Unorm, Bc1AlphaMode.Opaque)]
    [InlineData(TextureFormat.BC1Unorm, Bc1AlphaMode.PunchThrough)]
    [InlineData(TextureFormat.BC2Unorm, Bc1AlphaMode.Opaque)]
    [InlineData(TextureFormat.BC3Unorm, Bc1AlphaMode.Opaque)]
    public void FlatColorsStayWithinOneLevel(TextureFormat format, Bc1AlphaMode alpha)
    {
        // One block per level, each channel at a different one.
        var pixels = new byte[256 * 64];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int level = i / 4 % 1024 / 4;
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)level, (byte)(level * 7 + 40), (byte)(255 - level), 255);
        }
        foreach (float quality in new[] { 0f, 1f })
        {
            var surface = TextureCodec.Encode(new RgbaImage(1024, 4, pixels),
                new() { Format = format, Bc1Alpha = alpha, Quality = quality, GenerateMipmaps = false });
            var decoded = TextureCodec.Decode(surface).Pixels;
            for (int i = 0; i < pixels.Length; i++)
                Assert.InRange(decoded[i] - pixels[i], i % 4 == 3 ? 0 : -1, i % 4 == 3 ? 0 : 1);
        }
    }

    [Fact]
    public void OptionsAreValidatedBeforeEncoding()
    {
        var image = new RgbaImage(4, 4, new byte[64]);
        Assert.Throws<ArgumentOutOfRangeException>(() => TextureCodec.Encode(image, new() { Quality = float.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextureCodec.Encode(image, new() { Quality = 1.5f }));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextureCodec.Encode(image, new() { MinimumMipDimension = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextureCodec.Encode(image, new() { MipFilter = (ImageFilter)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextureCodec.Encode(image, new() { Bc1Alpha = (Bc1AlphaMode)7 }));
        Assert.Throws<ArgumentException>(() => TextureCodec.Encode(image, new() { Format = TextureFormat.BC3Unorm, Bc1Alpha = Bc1AlphaMode.PunchThrough }));
        Assert.Throws<NotSupportedException>(() => TextureCodec.Encode(image, new() { Format = TextureFormat.BC4Snorm }));
        Assert.False(TextureCodec.CanEncode(TextureFormat.BC4Snorm));
        Assert.True(TextureCodec.CanDecode(TextureFormat.BC6HUf16));
        Assert.False(TextureCodec.CanDecode(TextureFormat.BC4Snorm));

        new TextureEncodingOptions { Format = TextureFormat.BC4Snorm }.ThrowIfInvalid(requireEncoder: false);
        Assert.Throws<NotSupportedException>(() => new TextureEncodingOptions { Format = TextureFormat.BC4Snorm }.ThrowIfInvalid());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageResizeOptions((ImageFilter)99).ThrowIfInvalid());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageResizeOptions(ColorSpace: (ImageColorSpace)2).ThrowIfInvalid());
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(2, 2, new ImageResizeOptions((ImageFilter)99)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void MaxDegreeOfParallelismRejectsZeroAndValuesBelowMinusOne(int value)
    {
        var image = new RgbaImage(4, 4, new byte[64]);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TextureCodec.Encode(image, new() { Format = TextureFormat.BC1Unorm, MaxDegreeOfParallelism = value }));
    }
}
