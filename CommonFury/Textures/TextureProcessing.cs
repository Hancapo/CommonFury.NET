using CommonFury.Numerics;

namespace CommonFury.Textures;

/// <summary>Pixel operations on encoded surfaces. The source is never modified and no container is written.</summary>
/// <remarks>A result may reference the source's payload, as <see cref="TextureSurface"/> does.</remarks>
public static partial class TextureProcessing
{
    /// <summary>Converts every stored mip, keeping the mip count. Floating-point formats, including BC6H,
    /// convert between each other through linear float32. Other conversions use RGBA8.</summary>
    /// <remarks>The same format returns the same surface, and changing only the sRGB tag keeps the bytes without recompression.
    /// BC6H compresses RGB with fixed effort and drops alpha. NaN becomes zero. Finite range is limited to
    /// ±65504 for signed BC6H and 0..65504 for unsigned. Conversions through RGBA8 clip HDR to [0,1].</remarks>
    public static TextureSurface ConvertFormat(TextureSurface surface, TextureFormat format, float quality = 1,
        Bc1AlphaMode bc1Alpha = Bc1AlphaMode.Opaque)
    {
        ArgumentNullException.ThrowIfNull(surface);
        var options = new TextureEncodingOptions { Format = format, Quality = quality, GenerateMipmaps = false, Bc1Alpha = bc1Alpha };
        options.ThrowIfInvalid(requireEncoder: surface.Format != format);
        if (surface.Format == format)
            return surface;
        if (TextureFormats.Linear(surface.Format) == TextureFormats.Linear(format))
            return new(surface.Width, surface.Height, format, surface.MipCount, surface.Data, surface.Shape);

        TextureSubresource[] layout = TextureLayout.CreateSubresources(surface.Width, surface.Height, format, surface.MipCount, surface.Shape);
        int length = checked(layout[^1].Mip.Offset + layout[^1].Mip.Length);
        if (length > RgbaImage.DefaultMaximumBytes)
            throw new ArgumentException("Converted mip chain exceeds the supported allocation limit.", nameof(surface));
        var data = new byte[length];
        int channels = PixelCodec.FloatChannels(format);
        bool useFloat = channels != 0 && PixelCodec.FloatChannels(surface.Format) != 0;
        foreach (var part in layout)
        {
            for (int z = 0; z < part.Depth; z++)
            {
                var output = data.AsMemory(part.Mip.Offset + z * part.SlicePitch, part.SlicePitch);
                if (useFloat)
                {
                    var pixels = TextureCodec.DecodeFloat(surface, channels, part.MipLevel, part.ArrayIndex, part.Face, z);
                    TextureCodec.EncodeFloat(pixels, part.Mip.Width, part.Mip.Height, options, output);
                }
                else
                {
                    var image = TextureCodec.Decode(surface, part.MipLevel, part.ArrayIndex, part.Face, z);
                    TextureCodec.Encode(image, options).Data.CopyTo(output);
                }
            }
        }
        return new(surface.Width, surface.Height, format, surface.MipCount, data, surface.Shape);
    }

    /// <summary>Returns a resized surface; filtering uses the source color space by default.</summary>
    /// <remarks>Without <paramref name="options"/>, keeps the source format, regenerates a full mip chain only when the source had
    /// lower mips, infers BC1 punch-through from source alpha, and returns the source when the size is unchanged.
    /// Given options select the whole output format, alpha and mip policy.</remarks>
    public static TextureSurface Resize(TextureSurface surface, int width, int height, TextureEncodingOptions? options = null,
        ImageResizeOptions? resizeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        RequireSingleImage(surface);
        bool inferEncoding = options is null;
        bool unchanged = inferEncoding && width == surface.Width && height == surface.Height;
        options ??= new() { Format = surface.Format, GenerateMipmaps = surface.MipCount > 1 };
        options.ThrowIfInvalid(requireEncoder: !unchanged);
        resizeOptions ??= new(options.MipFilter, TextureFormats.IsSrgb(surface.Format) ? ImageColorSpace.Srgb : ImageColorSpace.Linear);
        resizeOptions.ThrowIfInvalid();
        if (unchanged)
            return surface;
        int channels = PixelCodec.FloatChannels(options.Format);
        if (channels != 0 && PixelCodec.FloatChannels(surface.Format) != 0)
        {
            if (resizeOptions.ColorSpace != ImageColorSpace.Linear)
                throw new ArgumentException("HDR resizing requires linear filtering.", nameof(resizeOptions));
            TextureCodec.FloatByteCount(width, height, channels);
            var pixels = TextureCodec.DecodeFloat(surface, channels);
            if (surface.Width != width || surface.Height != height)
                pixels = ImageResampler.Resize(pixels, surface.Width, surface.Height, width, height, resizeOptions, channels, options.MaxDegreeOfParallelism);
            int levels = options.GenerateMipmaps ? TextureLayout.CalculateMipCount(width, height, options.MinimumMipDimension) : 1;
            return TextureCodec.EncodeFloatChain(pixels, width, height, options, TextureLayout.CreateMips(width, height, options.Format, levels));
        }
        RgbaImage image = TextureCodec.Decode(surface);
        if (inferEncoding)
            options = options with { Bc1Alpha = SourceBc1Alpha(surface.Format, image) };
        return TextureCodec.Encode(image.Resize(width, height, resizeOptions, options.MaxDegreeOfParallelism), options);
    }

    /// <summary>Regenerates lower mips of a 2D image or volume from mip 0, keeping its exact bytes, format and shape.</summary>
    /// <remarks>Each level filters mip 0 along all spatial axes. Floating-point formats including BC6H use linear
    /// float32 channels until the final write to the original format. Other formats use RGBA8 and the format's
    /// linear/sRGB interpretation. A null <paramref name="bc1Alpha"/> is inferred across all base slices.</remarks>
    public static TextureSurface GenerateMipmaps(TextureSurface surface, int minimumMipDimension = 1,
        ImageFilter filter = ImageFilter.Mitchell, float quality = 1, Bc1AlphaMode? bc1Alpha = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        int count = TextureLayout.CalculateMipCount(surface.Width, surface.Height, surface.Shape, minimumMipDimension);
        if (surface.Shape.LayerCount != 1)
            throw new NotSupportedException("Mip generation requires a single 2D texture or volume.");
        var options = new TextureEncodingOptions
        {
            Format = surface.Format,
            Quality = quality,
            GenerateMipmaps = true,
            MinimumMipDimension = minimumMipDimension,
            MipFilter = filter,
            Bc1Alpha = bc1Alpha ?? Bc1AlphaMode.Opaque
        };
        options.ThrowIfInvalid(requireEncoder: count > 1);
        if (count == 1 && surface.MipCount == 1)
            return surface;
        ReadOnlyMemory<byte> baseMip = surface.Data.Slice(surface.Mips[0].Offset, surface.Mips[0].Length);
        if (count == 1)
            return new(surface.Width, surface.Height, surface.Format, 1, baseMip, surface.Shape);
        int floatChannels = PixelCodec.FloatChannels(surface.Format);
        if (surface.Shape.Dimension == TextureDimension.Volume)
            return GenerateVolumeMipmaps(surface, baseMip.Span, count, options, bc1Alpha is null, floatChannels);
        if (floatChannels != 0)
        {
            var layout = TextureLayout.CreateMips(surface.Width, surface.Height, surface.Format, count);
            var pixels = TextureCodec.DecodeFloat(surface, floatChannels);
            return TextureCodec.EncodeFloatChain(pixels, surface.Width, surface.Height, options, layout, baseMip.Span);
        }
        RgbaImage image = TextureCodec.Decode(surface);
        if (bc1Alpha is null)
            options = options with { Bc1Alpha = SourceBc1Alpha(surface.Format, image) };
        return TextureCodec.Encode(image, options, baseMip.Span);
    }

    /// <summary>Compares equal-size images by byte values: PSNR over RGB and RGBA, and a single-window luminance SSIM that
    /// ignores alpha. No gamma conversion is applied.</summary>
    public static TextureQualityMetrics Compare(RgbaImage original, RgbaImage candidate)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(candidate);
        if (original.Width != candidate.Width || original.Height != candidate.Height)
            throw new ArgumentException("Images must have the same dimensions.", nameof(candidate));
        return ImageMath.Compare(original.Pixels, candidate.Pixels);
    }

    /// <summary>Decodes <paramref name="mipLevel"/> first; HDR data is preview-converted, so this does not measure HDR fidelity.</summary>
    public static TextureQualityMetrics Compare(RgbaImage original, TextureSurface candidate, int mipLevel = 0) =>
        Compare(original, TextureCodec.Decode(candidate, mipLevel));

    private static Bc1AlphaMode SourceBc1Alpha(TextureFormat format, RgbaImage image) =>
        (format is TextureFormat.BC1Unorm or TextureFormat.BC1UnormSrgb) && image.HasTransparency
            ? Bc1AlphaMode.PunchThrough : Bc1AlphaMode.Opaque;

    private static void RequireSingleImage(TextureSurface surface)
    {
        if (!surface.Shape.IsSingleImage)
            throw new NotSupportedException("This image operation requires a single 2D texture. Select and process its slices explicitly.");
    }
}

/// <summary>Byte-domain PSNR in decibels and global luminance SSIM.</summary>
/// <remarks>PSNR is positive infinity for identical channels. SSIM is 1 for identical RGB and ignores alpha.</remarks>
public readonly record struct TextureQualityMetrics(double PsnrRgb, double PsnrRgba, double Ssim);
