using System.Globalization;

namespace CommonFury.Hashing;

internal static class NamePatterns
{
    private const string Separators = "_./\\-";

    // A pair such as wood_a and wood_b teaches _a -> _b for other stems.
    // Keep unrelated names with a very common stem from forming a quadratic family.
    private static Dictionary<string, string[]> Learn(string[] examples, bool prefix, CancellationToken token)
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string name in examples)
        {
            token.ThrowIfCancellationRequested();
            foreach (var (stem, affix) in Cuts(name, prefix))
            {
                if (!groups.TryGetValue(stem, out var group))
                    groups.Add(stem, group = []);
                if (group.Count <= 24)
                    group.Add(affix);
            }
        }

        var votes = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var group in groups.Values)
        {
            token.ThrowIfCancellationRequested();
            if (group.Count is < 2 or > 24)
                continue;
            foreach (string from in group)
            {
                if (!votes.TryGetValue(from, out var options))
                    votes.Add(from, options = new(StringComparer.Ordinal));
                foreach (string to in group)
                    if (from != to)
                        options[to] = options.GetValueOrDefault(to) + 1;
            }
        }
        var rules = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (from, counts) in votes)
            rules[from] = [.. counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(32).Select(p => p.Key)];
        return rules;
    }

    private static IEnumerable<(string Stem, string Affix)> Cuts(string name, bool prefix)
    {
        int remaining = prefix ? 2 : 3;
        for (int i = 1; i < Math.Min(40, name.Length - 1) && remaining > 0; i++)
        {
            int pos = prefix ? i : name.Length - 1 - i;
            if (!Separators.Contains(name[pos]))
                continue;
            remaining--;
            yield return prefix ? (name[(pos + 1)..], name[..(pos + 1)]) : (name[..pos], name[pos..]);
        }
    }

    private static IEnumerable<string> Candidates(string name, Dictionary<string, string[]> prefixes, Dictionary<string, string[]> suffixes)
    {
        foreach (var (stem, affix) in Cuts(name, false))
            if (suffixes.TryGetValue(affix, out var endings))
                foreach (string ending in endings)
                    yield return stem + ending;

        foreach (var (stem, affix) in Cuts(name, true))
            if (prefixes.TryGetValue(affix, out var starts))
                foreach (string start in starts)
                    yield return start + stem;

        for (int i = 0; i < name.Length;)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                i++;
                continue;
            }
            int first = i;
            while (i < name.Length && char.IsAsciiDigit(name[i]))
                i++;
            int width = i - first;
            if (width > 3)
                continue;
            int number = int.Parse(name.AsSpan(first, width), CultureInfo.InvariantCulture);
            for (int delta = -2; delta <= 2; delta++)
            {
                int n = number + delta;
                if (delta == 0 || n is < 0 or > 999)
                    continue;
                string value = n.ToString("D" + width, CultureInfo.InvariantCulture);
                if (value.Length == width || name[first] != '0')
                    yield return name[..first] + value + name[i..];
            }
        }
    }

    // The caller feeds verified hits back between batches. Reuse only unambiguous
    // spellings after a complete round, never arbitrary hash collisions.
    internal static IEnumerable<string[]> Batches(string[] examples, IReadOnlyDictionary<string, ulong> matches,
        HashQuery query, CancellationToken token)
    {
        var prefixes = Learn(examples, true, token);
        var suffixes = Learn(examples, false, token);
        var used = new HashSet<string>(examples, StringComparer.Ordinal);
        var seeds = examples;
        for (int round = 0; round < query.PatternRounds && seeds.Length != 0; round++)
        {
            var batch = new HashSet<string>(StringComparer.Ordinal);
            int budget = query.PatternBudget;
            foreach (string seed in seeds)
            {
                token.ThrowIfCancellationRequested();
                foreach (string candidate in Candidates(seed, prefixes, suffixes))
                {
                    if (!used.Contains(candidate) && SearchMask.Utf8.GetByteCount(candidate) <= query.MaxLength)
                        batch.Add(candidate);
                    if (batch.Count == 16384)
                    {
                        yield return [.. batch];
                        batch.Clear();
                    }
                    if (--budget == 0)
                        break;
                }
                if (budget == 0)
                    break;
            }
            if (batch.Count != 0)
                yield return [.. batch];
            if (round + 1 == query.PatternRounds)
                yield break;
            var counts = new Dictionary<ulong, int>();
            foreach (ulong value in matches.Values)
                counts[value] = counts.GetValueOrDefault(value) + 1;
            var next = new List<string>();
            foreach (var (name, hash) in matches)
                if (counts[hash] == 1 && used.Add(name))
                    next.Add(name);
            seeds = [.. next];
        }
    }
}
