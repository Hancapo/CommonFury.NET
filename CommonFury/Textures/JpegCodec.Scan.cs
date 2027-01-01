using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using CommonFury.Binary;
using static CommonFury.Binary.BinaryLayout;

namespace CommonFury.Textures;

internal static partial class JpegCodec
{
    private sealed class Huffman
    {
        private readonly int[] ends = new int[16], offsets = new int[16];
        private readonly byte[] symbols;
        private const int PrefixBits = 11;
        private readonly int[] prefix = new int[1 << PrefixBits];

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
            for (int i = 0; i < PrefixBits; i++)
            {
                int start = i == 0 ? 0 : ends[i - 1] * 2;
                for (int j = start; j < ends[i]; j++)
                {
                    int width = i + 1;
                    int symbol = symbols[j + offsets[i]];
                    int size = symbol & 15;
                    int suffix = PrefixBits - width;
                    var entries = prefix.AsSpan(j << suffix, 1 << suffix);
                    int entry = (symbol << 8) | width;
                    if (size == 0 || size > suffix)
                    {
                        entries.Fill(entry);
                        continue;
                    }
                    // Common codes and their signed magnitude fit in one lookahead.
                    for (int k = 0; k < entries.Length; k++)
                        entries[k] = (entry + size) | (Extend(k >> (suffix - size), size) << 16);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Decode(ref EntropyReader reader, out int magnitude)
        {
            int entry = prefix[reader.Prefix(PrefixBits)];
            magnitude = entry >> 16;
            if (entry != 0 && reader.TrySkip((byte)entry))
                return (byte)(entry >> 8);
            magnitude = 0;
            return DecodeLong(ref reader);
        }

        private int DecodeLong(ref EntropyReader reader)
        {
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
        private readonly ReadOnlySpan<byte> data = input;
        private int offset, pending;
        // Keep the next code at the high end for a fixed-width prefix lookup.
        private ulong bits;
        internal readonly int Position => offset;

        // Stop lookahead at markers. A stuffed FF 00 represents one entropy byte.
        private void Refill()
        {
            while (pending <= 24 && offset < data.Length)
            {
                if (data.Length - offset >= 4)
                {
                    uint word = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
                    uint inverted = ~word;
                    if (((inverted - 0x01010101u) & word & 0x80808080u) == 0)
                    {
                        bits |= (ulong)word << (32 - pending);
                        offset += 4;
                        pending += 32;
                        return;
                    }
                }
                byte b = data[offset];
                if (b == 255)
                {
                    if (offset + 1 == data.Length || data[offset + 1] != 0)
                        break;
                    offset++;
                }
                bits |= (ulong)b << (56 - pending);
                offset++;
                pending += 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Prefix(int width)
        {
            if (pending < width)
                Refill();
            return (int)(bits >> (64 - width));
        }

        internal bool TrySkip(int count)
        {
            if (count > pending)
                return false;
            bits <<= count;
            pending -= count;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Bits(int n)
        {
            if (pending < n)
            {
                Refill();
                Require(pending >= n, "Premature end of JPEG scan.");
            }
            int value = n == 0 ? 0 : (int)(bits >> (64 - n));
            bits <<= n;
            pending -= n;
            return value;
        }

        internal int Signed(int n)
        {
            if (n == 0)
                return 0;
            return Extend(Bits(n), n);
        }

        internal readonly void RequireEnd() => Require(pending < 8, "Unused JPEG entropy bytes.");

        internal void Restart(int index)
        {
            Require(pending < 8, "Unused JPEG entropy bytes before restart.");
            bits = 0;
            pending = 0;
            Require(offset < data.Length && data[offset++] == 255, "Missing JPEG restart marker.");
            int b;
            do
            {
                Require(offset < data.Length, "Truncated JPEG restart marker.");
                b = data[offset++];
            }
            while (b == 255);
            Require(b == 208 + (index & 7), "Unexpected JPEG restart marker.");
        }
    }

    private static int Extend(int value, int n) => value < (1 << (n - 1)) ? value + 1 - (1 << n) : value;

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
                                    int bits = tables[c.Dc]!.Decode(ref reader, out int diff);
                                    Require(bits <= 11, "Invalid JPEG DC size.");
                                    c.Prediction += diff != 0 ? diff : reader.Signed(bits);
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
        reader.RequireEnd();
        return reader.Position;
    }

    private static void DecodeAc(ref EntropyReader reader, Huffman table, Span<short> block, int k, int last,
        int low, bool refine, bool progressive, ref int eob)
    {
        int step = 1 << low;
        while (k <= last && eob == 0)
        {
            int code = table.Decode(ref reader, out int magnitude);
            int zeros = code >> 4, size = code & 15;
            if (size == 0 && zeros < 15)
            {
                Require(progressive || zeros == 0, "Invalid JPEG end of block.");
                eob = (1 << zeros) + reader.Bits(zeros);
                break;
            }
            Require(size <= (refine ? 1 : 10), "Invalid JPEG AC size.");
            int value = (magnitude != 0 ? magnitude : reader.Signed(size)) * step;
            if (!refine)
            {
                k += zeros;
                Require(k <= last, "JPEG coefficient run exceeds block.");
                block[k++] = checked((short)value);
                continue;
            }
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
