using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace CommonFury.Hashing;

internal sealed class SearchMask
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string[][] columns;
    internal int Width => columns.Length;
    internal int Split { get; }
    internal bool Middle { get; }
    internal bool Join => Split < Width;
    internal BigInteger Left { get; }
    internal BigInteger Right { get; }
    internal BigInteger Total { get; }
    internal int Longest { get; }
    internal int Generated { get; private init; }

    /// <summary>How many equal runs of Left to advance together. A forward scan would otherwise finish one suffix before the next.</summary>
    internal int Runs { get; }

    private SearchMask(string[][] columns, int targets, bool joaat, int suffixes = 1)
    {
        this.columns = columns;
        Runs = suffixes;
        Total = BigInteger.One;
        var sizes = new Dictionary<string[], int>();
        foreach (string[] column in columns)
        {
            Total *= column.Length;
            if (!sizes.TryGetValue(column, out int longest))
            {
                foreach (string word in column)
                    longest = Math.Max(longest, Utf8.GetByteCount(word));
                sizes.Add(column, longest);
            }
            Longest = checked(Longest + longest);
        }

        // A forward scan is cheaper for small masks and a single list of complete names.
        Split = Width;
        Left = Total;
        Right = BigInteger.One;
        if (!joaat || Total <= 65536 || Width < 2)
            return;

        BigInteger best = Total, left = 1, right = Total;
        for (int i = 0; i < Width; i++)
        {
            string[] column = columns[i];
            BigInteger next = right / column.Length;
            bool center = column.Length is > 1 and <= 128 && column.All(s => s.Length == 1 && char.IsAscii(s[0]));
            BigInteger cost = left + right * targets;
            if (center && (left + next * targets) * 2 < cost)
                cost = (left + next * targets) * 2;
            else
                center = false;
            if (cost < best)
            {
                Split = i;
                Middle = center;
                Left = left;
                Right = center ? next : right;
                best = cost;
            }
            left *= column.Length;
            right = next;
        }
        // The right side of a join already changes suffix with every candidate.
        if (Join)
            Runs = 1;
    }

    internal static IEnumerable<SearchMask> Create(HashQuery query, int targetCount, bool joaat,
        IReadOnlyDictionary<string, ulong> matches, CancellationToken token)
    {
        string Normalize(string s)
        {
            ArgumentNullException.ThrowIfNull(s);
            if (s.Contains('\0') || s.Length > 4096 || Utf8.GetByteCount(s) > 4096)
                throw new ArgumentException("Tokens must be NUL-free and fit in 4096 UTF-8 bytes.");
            if (query.CaseSensitive)
                return s;
            if (!joaat)
                return s.ToLowerInvariant();
            if (s.AsSpan().IndexOfAnyInRange('A', 'Z') < 0)
                return s;
            return string.Create(s.Length, s, static (dest, value) =>
            {
                for (int i = 0; i < value.Length; ++i)
                    dest[i] = value[i] is >= 'A' and <= 'Z' ? (char)(value[i] + 32) : value[i];
            });
        }

        var alphabets = new Dictionary<string, string[]>();
        string[] Alphabet(string text)
        {
            ArgumentException.ThrowIfNullOrEmpty(text);
            if (!alphabets.TryGetValue(text, out string[]? values))
            {
                if (!text.All(char.IsAscii))
                    throw new ArgumentException("Generated alphabets must be ASCII. Use dictionaries for UTF-8 words.");
                values = [.. Normalize(text).Distinct().Select(c => c.ToString())];
                alphabets.Add(text, values);
            }
            return values;
        }

        string[] Affixes(IReadOnlyList<string> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return values.Count == 0 ? [""] : [.. values.Select(Normalize).Distinct(StringComparer.Ordinal)];
        }

        // The alternatives are a column of the mask, so each batch tries all of them.
        static void AddAffixes(List<string[]> columns, string[] values)
        {
            if (values is not [""])
                columns.Add(values);
        }

        string[] prefixes = Affixes(query.Prefixes), suffixes = Affixes(query.Suffixes);
        var parts = new List<string[]>();
        if (query.PatternRounds == 0 && query.Mask is null && query.Dictionaries.Count == 0)
        {
            string[] chars = Alphabet(query.Alphabet);
            int shortest = prefixes.Min(Utf8.GetByteCount) + suffixes.Min(Utf8.GetByteCount);
            int longest = prefixes.Max(Utf8.GetByteCount) + suffixes.Max(Utf8.GetByteCount);
            for (int n = Math.Max(0, query.MinLength - longest); n <= query.MaxLength - shortest; n++)
            {
                token.ThrowIfCancellationRequested();
                // Leave out the affixes that can't give a name of an allowed length with this many characters.
                string[] Fitting(string[] values, string[] others) => [.. values.Where(value => others.Any(other =>
                {
                    int bytes = n + Utf8.GetByteCount(value) + Utf8.GetByteCount(other);
                    return bytes >= query.MinLength && bytes <= query.MaxLength;
                }))];
                string[] before = Fitting(prefixes, suffixes), after = Fitting(suffixes, prefixes);
                if (before.Length == 0)
                    continue;
                var range = new List<string[]>();
                AddAffixes(range, before);
                for (int i = 0; i < n; i++)
                    range.Add(chars);
                AddAffixes(range, after);
                yield return new SearchMask([.. range], targetCount, joaat, after.Length) { Generated = n };
            }
            yield break;
        }
        AddAffixes(parts, prefixes);

        string mask = query.Mask ?? "?w";
        if (mask.Length > 8192)
            throw new ArgumentException("Mask exceeds 8192 characters.");
        // By reference: one list in several positions is normalized once and takes one range on the GPU.
        var dictionaries = new Dictionary<IReadOnlyList<string>, string[]>(ReferenceEqualityComparer.Instance);
        int words = 0;
        string[] Dictionary()
        {
            int slot = query.Dictionaries.Count == 1 ? 0 : words;
            words++;
            if (slot >= query.Dictionaries.Count)
                throw new ArgumentException("Supply a dictionary for each ?w or one shared dictionary.");
            var source = query.Dictionaries[slot];
            ArgumentNullException.ThrowIfNull(source);
            if (!dictionaries.TryGetValue(source, out string[]? values))
            {
                var unique = new HashSet<string>(StringComparer.Ordinal);
                var list = new List<string>();
                foreach (string word in source)
                {
                    token.ThrowIfCancellationRequested();
                    string name = Normalize(word);
                    if (name.Length != 0 && unique.Add(name))
                        list.Add(name);
                }
                if (list.Count == 0)
                    throw new ArgumentException("Each dictionary needs at least one nonempty word.");
                values = [.. list];
                dictionaries.Add(source, values);
            }
            return values;
        }

        if (query.PatternRounds != 0)
        {
            if (query.PatternRounds is < 1 or > 64 || query.PatternBudget < 1 || query.Mask != null ||
                query.Dictionaries.Count != 1 || prefixes is not [""] || suffixes is not [""])
                throw new ArgumentException("Pattern search requires one dictionary, 1 to 64 rounds, a positive budget and no mask or affixes.");

            foreach (string[] batch in NamePatterns.Batches(Dictionary(), matches, query, token))
                yield return new SearchMask([batch], targetCount, joaat);
            yield break;
        }

        for (int i = 0; i < mask.Length;)
        {
            int start = i;
            while (i < mask.Length && mask[i] != '?')
                i++;
            if (i > start)
                parts.Add([Normalize(mask[start..i])]);
            if (i == mask.Length)
                break;
            if (++i == mask.Length)
                throw new ArgumentException("Unfinished mask token.");
            parts.Add(mask[i++] switch
            {
                'w' => Dictionary(),
                'l' => Alphabet(HashQuery.Letters),
                'u' => Alphabet("ABCDEFGHIJKLMNOPQRSTUVWXYZ"),
                'd' => Alphabet(HashQuery.Digits),
                'h' => Alphabet("0123456789abcdef"),
                'a' => Alphabet(HashQuery.Identifiers),
                '1' => Alphabet(query.Alphabet),
                '?' => ["?"],
                _ => throw new ArgumentException("Unknown mask token.")
            });
        }
        if (query.Dictionaries.Count != words && !(query.Dictionaries.Count == 1 && words > 0))
            throw new ArgumentException("Unused dictionary.");
        AddAffixes(parts, suffixes);
        if (parts.Count > 4096)
            throw new ArgumentException("A mask may contain at most 4096 positions.");
        yield return new SearchMask([.. parts], targetCount, joaat, suffixes.Length);
    }

    // Shared dictionaries occupy one range regardless of how many times they appear.
    internal uint[] Pack(CancellationToken token)
    {
        var starts = new Dictionary<string[], int>();
        int slots = 2 * Width, bytes = 0;
        foreach (string[] column in columns)
        {
            if (!starts.TryAdd(column, slots))
                continue;
            slots = checked(slots + column.Length + 1);
            foreach (string word in column)
                bytes = checked(bytes + Utf8.GetByteCount(word));
        }
        if ((long)slots * 4 + bytes > 256 * 1024 * 1024)
            throw new ArgumentException("Packed dictionary exceeds 256 MiB.");
        var data = new uint[Math.Max(1, slots + (bytes + 3) / 4)];
        for (int i = 0; i < Width; i++)
        {
            data[2 * i] = (uint)columns[i].Length;
            data[2 * i + 1] = (uint)starts[columns[i]];
        }
        int cursor = slots * 4;
        Span<byte> output = MemoryMarshal.AsBytes(data.AsSpan());
        foreach (var (column, start) in starts)
        {
            int entry = start;
            data[entry++] = (uint)cursor;
            foreach (string word in column)
            {
                token.ThrowIfCancellationRequested();
                cursor += Utf8.GetBytes(word, output[cursor..]);
                data[entry++] = (uint)cursor;
            }
        }
        return data;
    }

    internal uint[] Bases(BigInteger left, BigInteger right)
    {
        var digits = new uint[Width + 256];
        for (int i = 0; i < Split && left > 0; i++)
        {
            left = BigInteger.DivRem(left, columns[i].Length, out var digit);
            digits[i] = (uint)digit;
        }
        for (int i = Width - 1; i >= Split + (Middle ? 1 : 0) && right > 0; i--)
        {
            right = BigInteger.DivRem(right, columns[i].Length, out var digit);
            digits[i] = (uint)digit;
        }
        if (Middle)
            foreach (string s in columns[Split])
                digits[Width + s[0]] = 1;
        return digits;
    }

    internal string Decode(uint[] bases, uint left, uint right, uint center)
    {
        var parts = new string[Width];
        for (int j = 0; j < Split; j++)
            parts[j] = Part(j, ref left);
        for (int j = Width - 1; j >= Split + (Middle ? 1 : 0); j--)
            parts[j] = Part(j, ref right);
        if (Middle)
            parts[Split] = ((char)center).ToString();
        return string.Concat(parts);

        string Part(int j, ref uint ordinal)
        {
            uint count = (uint)columns[j].Length;
            uint digit = ordinal % count + bases[j];
            ordinal /= count;
            if (digit >= count)
            {
                digit -= count;
                ordinal++;
            }
            return columns[j][digit];
        }
    }
}
