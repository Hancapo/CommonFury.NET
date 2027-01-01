using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using CommonFury.Numerics;

namespace CommonFury.Textures;

internal static partial class BcCodec
{
    // Two bits per texel for the subset, then one bit per texel for shortened anchor indices.
    // The first 64 shapes have two subsets, the rest three. BC6H uses the first 32.
    private static ReadOnlySpan<ulong> Shapes =>
    [
        0x800150505050, 0x800140404040, 0x800154545454, 0x800154505040, 0x800150404000, 0x800155545450,
        0x800155545040, 0x800154504000, 0x800150400000, 0x800155555450, 0x800155544000, 0x800154400000,
        0x800155555440, 0x800155550000, 0x800155555500, 0x800155000000, 0x800155150100, 0x000500004054,
        0x010115010000, 0x000500405054, 0x000500004050, 0x010115050100, 0x010105010000, 0x800140505054,
        0x000500404050, 0x010105010100, 0x000514141414, 0x000505141450, 0x010101155440, 0x010100555500,
        0x000515014054, 0x000505414150, 0x800144444444, 0x800155005500, 0x004111441144, 0x010105055050,
        0x000505500550, 0x010111114444, 0x800141144114, 0x800144111144, 0x000515055054, 0x010101055040,
        0x000505041050, 0x000505455150, 0x000514414114, 0x800150050550, 0x800141411414, 0x004100141400,
        0x004100041504, 0x000500105410, 0x004110541000, 0x010104150400, 0x800150410514, 0x800141051450,
        0x000505415014, 0x000514054150, 0x800141050514, 0x800141505014, 0x800140011554, 0x800154150140,
        0x800150505500, 0x000500555050, 0x000515151010, 0x800154540404, 0x8009aa685050, 0x01096a5a5040,
        0x81015a5a4200, 0x80095450a0a8, 0x8101a5a50000, 0x8009a0a05050, 0x80095555a0a0, 0x81015a5a5050,
        0x8101aa550000, 0x8101aa555500, 0x8041aaaa5500, 0x804190909090, 0x804194949494, 0x8021a4a4a4a4,
        0x8009a9a59450, 0x01092a0a4250, 0x8009a5945040, 0x01090a425054, 0x8101a5a5a500, 0x800955a0a0a0,
        0x8009a8a85454, 0x01096a6a4040, 0x8041a4a45000, 0x05011a1a0500, 0x00290050a4a4, 0x8101aaa59090,
        0x014114696914, 0x044169691400, 0x8101a08585a0, 0x8021aa821414, 0x840150a4a450, 0x81016a5a0200,
        0x8101a9a58000, 0x80095090a0a8, 0x8009a8a09050, 0x042124242424, 0x044100aa5500, 0x050124924924,
        0x030124499224, 0x840150a50a50, 0x8041500aa550, 0x8009aaaa4444, 0x810166660000, 0x8021a5a0a5a0,
        0x800950a050a0, 0x804169286928, 0x804144aaaa44, 0x810166666600, 0x8009aa444444, 0x800954a854a8,
        0x802195809580, 0x802196969600, 0x8021a85454a8, 0x810180959580, 0x8021aa141414, 0x840196960000,
        0x8021aaaa1414, 0x8401a05050a0, 0x8101a0a5a5a0, 0xa00196000000, 0x800940804080, 0x9001a9a8a9a8,
        0x8009aaaaaa44, 0x01092a4a5254,
    ];

    private const ulong SingleSubset = 1UL << 32;
    private static ReadOnlySpan<byte> Weights2 => [0, 21, 43, 64];
    private static ReadOnlySpan<byte> Weights3 => [0, 9, 18, 27, 37, 46, 55, 64];
    private static ReadOnlySpan<byte> Weights4 => [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static int Read(ref UInt128 bits, int count)
    {
        int value = (int)bits & ((1 << count) - 1);
        bits >>= count;
        return value;
    }

    private static int Weight(ref UInt128 bits, int width, ulong shape, int i)
    {
        ReadOnlySpan<byte> weights = width switch
        {
            2 => Weights2,
            3 => Weights3,
            _ => Weights4
        };
        return weights[Read(ref bits, width - (int)((shape >> (32 + i)) & 1))];
    }

    private static int Interpolate(int a, int b, int weight) => (a * (64 - weight) + b * weight + 32) >> 6;

    private static void DecodeBc7(ReadOnlySpan<byte> block, Span<byte> pixels)
    {
        int mode = BitOperations.TrailingZeroCount(block[0]);
        if (mode >= 8)
        {
            pixels.Clear();
            return;
        }
        UInt128 bits = BinaryPrimitives.ReadUInt128LittleEndian(block) >> (mode + 1);
        int subsets = mode switch { 0 or 2 => 3, 1 or 3 or 7 => 2, _ => 1 };
        ulong shape = subsets == 1 ? SingleSubset : Shapes[(subsets - 2) * 64 + Read(ref bits, mode == 0 ? 4 : 6)];
        int rotation = mode is 4 or 5 ? Read(ref bits, 2) : 0;
        bool swap = mode == 4 && Read(ref bits, 1) != 0;
        ReadOnlySpan<byte> rgb = [4, 6, 5, 7, 5, 7, 7, 5], alpha = [0, 0, 0, 0, 6, 8, 7, 5];
        Span<int> endpoints = stackalloc int[24];
        int count = 2 * subsets;
        for (int c = 0; c < 4; c++)
            for (int j = 0; j < count; j++)
                endpoints[4 * j + c] = Read(ref bits, c == 3 ? alpha[mode] : rgb[mode]);

        bool hasP = mode is 0 or 1 or 3 or 6 or 7;
        int p = 0;
        for (int j = 0; j < count; j++)
        {
            if (hasP && (mode != 1 || j % 2 == 0))
                p = Read(ref bits, 1);
            for (int c = 0; c < 4; c++)
            {
                int width = c == 3 ? alpha[mode] : rgb[mode];
                ref int value = ref endpoints[4 * j + c];
                if (width == 0)
                {
                    value = 255;
                    continue;
                }
                if (hasP)
                {
                    value = 2 * value + p;
                    width++;
                }
                value = Expand7(value, width);
            }
        }

        int primary = mode switch { 0 or 1 => 3, 6 => 4, _ => 2 };
        int secondary = mode switch { 4 => 3, 5 => 2, _ => 0 };
        UInt128 second = bits >> (16 * primary - subsets);
        for (int i = 0; i < 16; i++)
        {
            int start = (int)((shape >> (2 * i)) & 3) * 8;
            int color = Weight(ref bits, primary, shape, i);
            int opacity = secondary == 0 ? color : Weight(ref second, secondary, shape, i);
            if (swap)
                (color, opacity) = (opacity, color);
            var pixel = pixels.Slice(i * 4, 4);
            for (int c = 0; c < 4; c++)
                pixel[c] = (byte)Interpolate(endpoints[start + c], endpoints[start + c + 4], c == 3 ? opacity : color);
            if (rotation != 0)
                (pixel[rotation - 1], pixel[3]) = (pixel[3], pixel[rotation - 1]);
        }
    }

    // Each field has three hexadecimal digits: RGB endpoint component, starting bit, bit count.
    private static ReadOnlySpan<ushort> EndpointFields(int mode) => mode switch
    {
        0 => [0x741, 0x841, 0xb41, 0x00a, 0x10a, 0x20a, 0x305, 0xa41, 0x704, 0x405, 0xb01, 0xa04, 0x505, 0xb11, 0x804, 0x605, 0xb21, 0x905, 0xb31],
        1 => [0x751, 0xa41, 0xa51, 0x007, 0xb01, 0xb11, 0x841, 0x107, 0x851, 0xb21, 0x741, 0x207, 0xb31, 0xb51, 0xb41, 0x306, 0x704, 0x406, 0xa04, 0x506, 0x804, 0x606, 0x906],
        2 => [0x00a, 0x10a, 0x20a, 0x305, 0x0a1, 0x704, 0x404, 0x1a1, 0xb01, 0xa04, 0x504, 0x2a1, 0xb11, 0x804, 0x605, 0xb21, 0x905, 0xb31],
        3 => [0x00a, 0x10a, 0x20a, 0x304, 0x0a1, 0xa41, 0x704, 0x405, 0x1a1, 0xa04, 0x504, 0x2a1, 0xb11, 0x804, 0x604, 0xb01, 0xb21, 0x904, 0x741, 0xb31],
        4 => [0x00a, 0x10a, 0x20a, 0x304, 0x0a1, 0x841, 0x704, 0x404, 0x1a1, 0xb01, 0xa04, 0x505, 0x2a1, 0x804, 0x604, 0xb11, 0xb21, 0x904, 0xb41, 0xb31],
        5 => [0x009, 0x841, 0x109, 0x741, 0x209, 0xb41, 0x305, 0xa41, 0x704, 0x405, 0xb01, 0xa04, 0x505, 0xb11, 0x804, 0x605, 0xb21, 0x905, 0xb31],
        6 => [0x008, 0xa41, 0x841, 0x108, 0xb21, 0x741, 0x208, 0xb31, 0xb41, 0x306, 0x704, 0x405, 0xb01, 0xa04, 0x505, 0xb11, 0x804, 0x606, 0x906],
        7 => [0x008, 0xb01, 0x841, 0x108, 0x751, 0x741, 0x208, 0xa51, 0xb41, 0x305, 0xa41, 0x704, 0x406, 0xa04, 0x505, 0xb11, 0x804, 0x605, 0xb21, 0x905, 0xb31],
        8 => [0x008, 0xb11, 0x841, 0x108, 0x851, 0x741, 0x208, 0xb51, 0xb41, 0x305, 0xa41, 0x704, 0x405, 0xb01, 0xa04, 0x506, 0x804, 0x605, 0xb21, 0x905, 0xb31],
        9 => [0x006, 0xa41, 0xb01, 0xb11, 0x841, 0x106, 0x751, 0x851, 0xb21, 0x741, 0x206, 0xa51, 0xb31, 0xb51, 0xb41, 0x306, 0x704, 0x406, 0xa04, 0x506, 0x804, 0x606, 0x906],
        10 => [0x00a, 0x10a, 0x20a, 0x30a, 0x40a, 0x50a],
        11 => [0x00a, 0x10a, 0x20a, 0x309, 0x0a1, 0x409, 0x1a1, 0x509, 0x2a1],
        12 => [0x00a, 0x10a, 0x20a, 0x308, 0x0b1, 0x0a1, 0x408, 0x1b1, 0x1a1, 0x508, 0x2b1, 0x2a1],
        _ => [0x00a, 0x10a, 0x20a, 0x304, 0x0f1, 0x0e1, 0x0d1, 0x0c1, 0x0b1, 0x0a1, 0x404, 0x1f1, 0x1e1, 0x1d1, 0x1c1, 0x1b1, 0x1a1, 0x504, 0x2f1, 0x2e1, 0x2d1, 0x2c1, 0x2b1, 0x2a1],
    };

    private static ReadOnlySpan<byte> BaseWidth => [10, 7, 11, 11, 11, 9, 8, 8, 8, 6, 10, 11, 12, 16];

    private static int SignExtend(int value, int width) => value << (32 - width) >> (32 - width);

    private static int Unquantize(int value, int width, bool signed)
    {
        if (width == 16 || value == 0)
            return value;
        int limit = signed ? 32767 : 65535;
        int magnitude = Math.Abs(value);
        int result = magnitude >= ((1 << (signed ? width - 1 : width)) - 1)
            ? limit : ((magnitude << 16) + 32768) >> width;
        return value < 0 ? -result : result;
    }

    private static float Finish(int value, bool signed)
    {
        int magnitude = Math.Abs(value) * 31 >> (signed ? 5 : 6);
        return (float)BitConverter.UInt16BitsToHalf((ushort)(value < 0 && magnitude != 0 ? magnitude | 0x8000 : magnitude));
    }

    private static void DecodeBc6(ReadOnlySpan<byte> block, Span<byte> pixels, bool signed, bool floatRgb)
    {
        UInt128 bits = BinaryPrimitives.ReadUInt128LittleEndian(block);
        int mode = Read(ref bits, 2);
        if (mode >= 2)
            mode = (mode == 2 ? 2 : 10) + Read(ref bits, 3);
        if (mode >= 14)
        {
            pixels.Clear();
            if (!floatRgb)
                for (int i = 3; i < 64; i += 4)
                    pixels[i] = 255;
            return;
        }
        Span<int> values = stackalloc int[12];
        values.Clear();
        foreach (int field in EndpointFields(mode))
            values[field >> 8] |= Read(ref bits, field & 15) << ((field >> 4) & 15);
        ReadOnlySpan<ushort> delta = [0x555, 0x666, 0x544, 0x454, 0x445, 0x555, 0x655, 0x565, 0x556, 0, 0, 0x999, 0x888, 0x444];
        int width = BaseWidth[mode], count = mode < 10 ? 12 : 6;
        for (int j = 0; j < count; j++)
        {
            if (j >= 3 && delta[mode] != 0)
            {
                int d = (delta[mode] >> ((2 - j % 3) * 4)) & 15;
                values[j] = (values[j % 3] + SignExtend(values[j], d)) & ((1 << width) - 1);
            }
            if (signed)
                values[j] = SignExtend(values[j], width);
        }
        for (int j = 0; j < count; j++)
            values[j] = Unquantize(values[j], width, signed);

        ulong shape = mode < 10 ? Shapes[Read(ref bits, 5)] : SingleSubset;
        var floats = MemoryMarshal.Cast<byte, float>(pixels);
        for (int i = 0; i < 16; i++)
        {
            int start = (int)((shape >> (2 * i)) & 1) * 6;
            int weight = Weight(ref bits, mode < 10 ? 3 : 4, shape, i);
            for (int c = 0; c < 3; c++)
            {
                float value = Finish(Interpolate(values[start + c], values[start + c + 3], weight), signed);
                if (floatRgb)
                    floats[3 * i + c] = value;
                else
                    pixels[4 * i + c] = PixelMath.ToByte(value);
            }
            if (!floatRgb)
                pixels[4 * i + 3] = 255;
        }
    }
}
