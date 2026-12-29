namespace CommonFury.Textures;

public static partial class TextureProcessing
{
    private static TextureSurface GenerateFilteredMipmaps(TextureSurface surface, ReadOnlySpan<byte> baseMip, int count,
        TextureEncodingOptions options, bool inferAlpha, int floatChannels)
    {
        int depth = surface.Shape.Depth;
        int pixelBytes = floatChannels == 0 ? 4 : floatChannels * sizeof(float);
        var layout = TextureLayout.CreateSubresources(surface.Width, surface.Height, surface.Format, count, surface.Shape);
        int length = checked(layout[^1].Mip.Offset + layout[^1].Mip.Length);
        if (length > RgbaImage.DefaultMaximumBytes || (long)surface.Width * surface.Height * depth > RgbaImage.DefaultMaximumBytes / pixelBytes)
            throw new ArgumentException("Decoded base or encoded mip chain exceeds the supported allocation limit.", nameof(surface));

        var slices = new ReadOnlyMemory<byte>[depth];
        for (int z = 0; z < depth; z++)
        {
            if (floatChannels != 0)
            {
                slices[z] = PixelCodec.DecodeFloat(surface.GetEncodedSlice(depthSlice: z), surface.Format);
                continue;
            }
            var image = TextureCodec.Decode(surface, depthSlice: z);
            slices[z] = image.PixelMemory;
            if (inferAlpha && options.Bc1Alpha == Bc1AlphaMode.Opaque && SourceBc1Alpha(surface.Format, image) == Bc1AlphaMode.PunchThrough)
                options = options with { Bc1Alpha = Bc1AlphaMode.PunchThrough };
        }

        var data = new byte[length];
        baseMip.CopyTo(data);
        var resize = options.MipResizeOptions;
        foreach (var part in layout.AsSpan(1))
        {
            TextureMip mip = part.Mip;
            byte[] pixels = FilterLevel(surface, slices, part, resize, floatChannels, pixelBytes);
            var output = data.AsSpan(mip.Offset, mip.Length);
            if (floatChannels != 0)
                PixelCodec.EncodeFloat(pixels, surface.Format, output);
            else
            {
                int sliceBytes = RgbaImage.ByteCount(mip.Width, mip.Height);
                for (int z = 0; z < part.Depth; z++)
                    TextureCodec.EncodeRows(pixels.AsSpan(z * sliceBytes, sliceBytes), mip.Width, mip.Height, options,
                        output.Slice(z * part.SlicePitch, part.SlicePitch));
            }
        }
        return new(surface.Width, surface.Height, surface.Format, count, data, surface.Shape);
    }

    private static byte[] FilterLevel(TextureSurface surface, ReadOnlyMemory<byte>[] slices, TextureSubresource part,
        ImageResizeOptions resize, int floatChannels, int pixelBytes)
    {
        TextureMip mip = part.Mip;
        if (slices.Length == 1)
            return ResizePlane(slices[0]);

        // One row per XY plane makes each column a single texel's samples along Z.
        int columns = checked(mip.Width * mip.Height);
        int sliceBytes = checked(columns * pixelBytes);
        var planes = new byte[checked(sliceBytes * slices.Length)];
        for (int z = 0; z < slices.Length; z++)
        {
            ReadOnlySpan<byte> plane = surface.Width == mip.Width && surface.Height == mip.Height
                ? slices[z].Span : ResizePlane(slices[z]);
            plane.CopyTo(planes.AsSpan(z * sliceBytes, sliceBytes));
        }
        return TextureNative.ResizeImage(planes, columns, slices.Length, columns, part.Depth, resize, floatChannels);

        byte[] ResizePlane(ReadOnlyMemory<byte> plane) =>
            TextureNative.ResizeImage(plane.Span, surface.Width, surface.Height, mip.Width, mip.Height, resize, floatChannels);
    }
}
