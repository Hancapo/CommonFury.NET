namespace CommonFury.Textures;

public static partial class TextureProcessing
{
    private static TextureSurface GenerateVolumeMipmaps(TextureSurface surface, ReadOnlySpan<byte> baseMip, int count,
        TextureEncodingOptions options, bool inferAlpha)
    {
        int depth = surface.Shape.Depth;
        var layout = TextureLayout.CreateSubresources(surface.Width, surface.Height, surface.Format, count, surface.Shape);
        int length = checked(layout[^1].Mip.Offset + layout[^1].Mip.Length);
        if (length > RgbaImage.DefaultMaximumBytes || (long)surface.Width * surface.Height * depth > RgbaImage.DefaultMaximumBytes / 4)
            throw new ArgumentException("Decoded volume or encoded mip chain exceeds the supported allocation limit.", nameof(surface));

        var slices = new RgbaImage[depth];
        for (int z = 0; z < depth; z++)
            slices[z] = TextureCodec.Decode(surface, depthSlice: z);
        if (inferAlpha && Array.Exists(slices, image => SourceBc1Alpha(surface.Format, image) == Bc1AlphaMode.PunchThrough))
            options = options with { Bc1Alpha = Bc1AlphaMode.PunchThrough };

        var data = new byte[length];
        baseMip.CopyTo(data);
        var resize = options.MipResizeOptions;
        foreach (var part in layout.AsSpan(1))
        {
            TextureMip mip = part.Mip;
            int sliceBytes = RgbaImage.ByteCount(mip.Width, mip.Height);
            var planes = new byte[checked(sliceBytes * depth)];
            for (int z = 0; z < depth; z++)
                slices[z].Resize(mip.Width, mip.Height, resize).Pixels.CopyTo(planes.AsSpan(z * sliceBytes));

            // One row per XY plane makes each column a single texel's samples along Z.
            int columns = mip.Width * mip.Height;
            var volume = RgbaImage.FromOwned(columns, depth, planes).Resize(columns, part.Depth, resize);
            for (int z = 0; z < part.Depth; z++)
                TextureCodec.EncodeRows(volume.Pixels.Slice(z * sliceBytes, sliceBytes), mip.Width, mip.Height, options,
                    data.AsSpan(mip.Offset + z * part.SlicePitch, part.SlicePitch));
        }
        return new(surface.Width, surface.Height, surface.Format, count, data, surface.Shape);
    }
}
