using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CommonFury.Textures;

public static partial class PixelCodec
{
    internal static int FloatChannels(TextureFormat format) => format switch
    {
        TextureFormat.R16Float or TextureFormat.R32Float => 1,
        TextureFormat.R16G16Float or TextureFormat.R32G32Float => 2,
        TextureFormat.R11G11B10Float or TextureFormat.BC6HUf16 or TextureFormat.BC6HSf16 => 3,
        TextureFormat.R16G16B16A16Float or TextureFormat.R32G32B32A32Float => 4,
        _ => 0
    };

    // The resize kernel consumes native float32 channels. Encoded texture storage is little-endian.
    internal static ReadOnlyMemory<byte> DecodeFloat(ReadOnlyMemory<byte> encoded, TextureFormat format)
    {
        var source = encoded.Span;
        if (format == TextureFormat.R11G11B10Float)
        {
            var rgb = new byte[checked(source.Length * 3)];
            var values = MemoryMarshal.Cast<byte, float>(rgb.AsSpan());
            for (int i = 0, offset = 0; i < values.Length; i += 3, offset += 4)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(source[offset..]);
                values[i] = UnpackUnsignedFloat(word & 0x7ff, 6);
                values[i + 1] = UnpackUnsignedFloat(word >> 11 & 0x7ff, 6);
                values[i + 2] = UnpackUnsignedFloat(word >> 22, 5);
            }
            return rgb;
        }

        bool half = IsHalf(format);
        if (!half && BitConverter.IsLittleEndian)
            return encoded;
        var pixels = new byte[half ? checked(source.Length * 2) : source.Length];
        var channels = MemoryMarshal.Cast<byte, float>(pixels.AsSpan());
        for (int i = 0; i < channels.Length; i++)
            channels[i] = half ? (float)BinaryPrimitives.ReadHalfLittleEndian(source[(i * 2)..])
                : BinaryPrimitives.ReadSingleLittleEndian(source[(i * 4)..]);
        return pixels;
    }

    internal static void EncodeFloat(ReadOnlySpan<byte> pixels, TextureFormat format, Span<byte> destination)
    {
        var channels = MemoryMarshal.Cast<byte, float>(pixels);
        if (format == TextureFormat.R11G11B10Float)
        {
            for (int i = 0, offset = 0; i < channels.Length; i += 3, offset += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(destination[offset..], PackR11G11B10(channels[i], channels[i + 1], channels[i + 2]));
        }
        else if (IsHalf(format))
        {
            for (int i = 0; i < channels.Length; i++)
                BinaryPrimitives.WriteHalfLittleEndian(destination[(i * 2)..], (Half)channels[i]);
        }
        else if (BitConverter.IsLittleEndian)
            pixels.CopyTo(destination);
        else
            for (int i = 0; i < channels.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(destination[(i * 4)..], channels[i]);
    }

    private static bool IsHalf(TextureFormat format) =>
        format is TextureFormat.R16Float or TextureFormat.R16G16Float or TextureFormat.R16G16B16A16Float;

    private static uint PackR11G11B10(float r, float g, float b) =>
        PackUnsignedFloat(r, 6) | PackUnsignedFloat(g, 6) << 11 | PackUnsignedFloat(b, 5) << 22;
}
