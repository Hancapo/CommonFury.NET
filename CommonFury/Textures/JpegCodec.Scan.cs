using CommonFury.Binary;
using static CommonFury.Binary.BinaryLayout;

namespace CommonFury.Textures;

internal static partial class JpegCodec
{
    private sealed class Huffman
    {
        private readonly int[] ends = new int[16], offsets = new int[16];
        private readonly byte[] symbols;
        private readonly ushort[] prefix = new ushort[256];

        internal Huffman(ref BinarySpanReader r)
        {
            int total = 0, code = 0;
            for (int i = 0; i < 16; i++, code <<= 1)
            {
                int count = r.ReadByte();
                offsets[i] = total - code;
                total += count;
                ends[i] = code += count;
                Require(code < (2 << i) && total <= 256, "Invalid JPEG Huffman code lengths.");
            }
            symbols = r.ReadBytes(total).ToArray();
            for (int i = 0; i < 8; i++)
            {
                int start = i == 0 ? 0 : ends[i - 1] * 2;
                for (int j = start; j < ends[i]; j++)
                    prefix.AsSpan(j << (7 - i), 1 << (7 - i)).Fill((ushort)((symbols[j + offsets[i]] << 8) | (i + 1)));
            }
        }

        internal int Decode(ref EntropyReader reader)
        {
            int entry = prefix[reader.Prefix()];
            if (entry != 0 && reader.TrySkip(entry & 255))
                return entry >> 8;
            int code = 0;
            for (int i = 0; i < 16; i++)
            {
                code = code * 2 + reader.Bits(1);
                if (code < ends[i])
                    return symbols[code + offsets[i]];
            }
            throw new InvalidDataException("Invalid JPEG Huffman code.");
        }
    }

    private ref struct EntropyReader(ReadOnlySpan<byte> input)
    {
        private BinarySpanReader reader = new(input);
        private int bits, pending;
        internal int Position => reader.Position;

        // Pad short prefixes without consuming a marker or a stuffed 0xff.
        internal int Prefix()
        {
            if (pending < 8 && reader.Remaining > 0)
            {
                int value = reader.ReadByte();
                if (value == 255)
                    reader.Seek(reader.Position - 1);
                else
                {
                    bits = (bits << 8) | value;
                    pending += 8;
                }
            }
            return (pending >= 8 ? bits >> (pending - 8) : bits << (8 - pending)) & 255;
        }

        internal bool TrySkip(int count)
        {
            if (count > pending)
                return false;
            pending -= count;
            return true;
        }

        internal int Bits(int n)
        {
            while (pending < n)
            {
                int b = reader.ReadByte();
                if (b == 255)
                    Require(reader.ReadByte() == 0, "Premature end of JPEG scan.");
                bits = (bits << 8) | b;
                pending += 8;
            }
            pending -= n;
            return (bits >> pending) & ((1 << n) - 1);
        }

        internal int Signed(int n)
        {
            if (n == 0)
                return 0;
            int value = Bits(n);
            return value < (1 << (n - 1)) ? value + 1 - (1 << n) : value;
        }

        internal void Restart(int index)
        {
            pending = 0;
            Require(reader.ReadByte() == 255, "Missing JPEG restart marker.");
            int b;
            do
                b = reader.ReadByte();
            while (b == 255);
            Require(b == 208 + (index & 7), "Unexpected JPEG restart marker.");
        }
    }

    private static int Scan(ref BinarySpanReader r, ReadOnlySpan<byte> input, Component[] components,
        Huffman?[] tables, int[][] quantizers, int width, int height, int maxH, int maxV, bool progressive, int restart)
    {
        int count = r.ReadByte();
        Require(count > 0 && count <= components.Length, "Invalid JPEG scan component count.");
        var scan = new Component[count];
        for (int i = 0; i < count; i++)
        {
            int id = r.ReadByte(), selectors = r.ReadByte();
            Component? selected = null;
            foreach (var c in components)
                if (c.Id == id)
                    selected = c;
            if (selected is null || (selectors >> 4) > 3 || (selectors & 15) > 3)
                throw new InvalidDataException("Invalid JPEG scan selector.");
            scan[i] = selected;
            selected.Prediction = 0;
            selected.Dc = selectors >> 4;
            selected.Ac = 4 + (selectors & 15);
            selected.Table ??= quantizers[selected.Quantizer] ?? throw new InvalidDataException("Missing JPEG quantizer.");
        }
        int first = r.ReadByte(), last = r.ReadByte(), shift = r.ReadByte();
        int high = shift >> 4, low = shift & 15;
        Require(progressive ? first <= last && last <= 63 && (first == 0 ? last == 0 : count == 1)
            && low <= 13 && (high == 0 || high == low + 1) : first == 0 && last == 63 && shift == 0, "Invalid JPEG scan range.");
        foreach (var c in scan)
        {
            Require((first != 0 || high != 0 || tables[c.Dc] != null) && (last == 0 || tables[c.Ac] != null), "Missing JPEG Huffman table.");
            for (int k = first; k <= last; k++)
            {
                Require(c.Successive[k] == (high == 0 ? 0 : high + 1), "Invalid JPEG refinement order.");
                c.Successive[k] = low + 1;
            }
        }
        int columns = count == 1 ? (scan[0].Columns + 7) / 8 : (width + maxH * 8 - 1) / (maxH * 8);
        int rows = count == 1 ? (scan[0].Rows + 7) / 8 : (height + maxV * 8 - 1) / (maxV * 8);
        var reader = new EntropyReader(input);
        int eob = 0, mcu = 0, marker = 0;
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++, mcu++)
            {
                if (restart != 0 && mcu != 0 && mcu % restart == 0)
                {
                    Require(eob == 0, "JPEG run exceeds restart interval.");
                    reader.Restart(marker++);
                    foreach (var c in scan)
                        c.Prediction = 0;
                }
                foreach (var c in scan)
                {
                    int nx = count == 1 ? 1 : c.H, ny = count == 1 ? 1 : c.V;
                    for (int j = 0; j < ny; j++)
                        for (int i = 0; i < nx; i++)
                        {
                            var block = c.Blocks.AsSpan(((y * ny + j) * c.Pitch + x * nx + i) * 64, 64);
                            if (first == 0)
                            {
                                if (high == 0)
                                {
                                    int bits = tables[c.Dc]!.Decode(ref reader);
                                    Require(bits <= 11, "Invalid JPEG DC size.");
                                    c.Prediction += reader.Signed(bits);
                                    block[0] = checked((short)(c.Prediction << low));
                                }
                                else
                                    block[0] |= (short)(reader.Bits(1) << low);
                            }
                            if (last != 0)
                                DecodeAc(ref reader, tables[c.Ac]!, block, Math.Max(1, first), last, low, high != 0, progressive, ref eob);
                        }
                }
            }
        Require(eob == 0, "JPEG run exceeds scan length.");
        return reader.Position;
    }

    private static void DecodeAc(ref EntropyReader reader, Huffman table, Span<short> block, int k, int last,
        int low, bool refine, bool progressive, ref int eob)
    {
        int step = 1 << low;
        while (k <= last && eob == 0)
        {
            int code = table.Decode(ref reader);
            int zeros = code >> 4, size = code & 15;
            if (size == 0 && zeros < 15)
            {
                Require(progressive || zeros == 0, "Invalid JPEG end of block.");
                eob = (1 << zeros) + reader.Bits(zeros);
                break;
            }
            Require(size <= (refine ? 1 : 10), "Invalid JPEG AC size.");
            int value = reader.Signed(size) * step;
            // Existing nonzero coefficients take refinement bits but don't consume the zero run.
            while (k <= last)
            {
                if (block[k] != 0)
                    Refine(ref reader, ref block[k], step);
                else if (zeros-- == 0)
                    break;
                k++;
            }
            Require(k <= last, "JPEG coefficient run exceeds block.");
            block[k++] = checked((short)value);
        }
        if (eob > 0)
        {
            eob--;
            if (refine)
                for (; k <= last; k++)
                    if (block[k] != 0)
                        Refine(ref reader, ref block[k], step);
        }
    }

    private static void Refine(ref EntropyReader reader, ref short value, int step)
    {
        if (reader.Bits(1) != 0 && (value & step) == 0)
            value = checked((short)(value + (value > 0 ? step : -step)));
    }
}
