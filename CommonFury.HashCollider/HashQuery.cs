namespace CommonFury.Hashing;

/// <summary>Asset name hash and width used for the whole search.</summary>
public enum ColliderAlgorithm { Joaat, Murmur64 }

/// <summary>A verified spelling. A matching hash alone does not establish the original name.</summary>
public readonly record struct HashMatch(ulong Hash, string Name);

/// <summary>Candidate slots covered in the current mask, before length filtering and deduplication.
/// Without a mask or dictionary, Generated is how many characters are being generated, without the affixes.</summary>
public readonly record struct HashProgress(int MaskIndex, System.Numerics.BigInteger Completed, System.Numerics.BigInteger Total, int Generated = 0);

/// <summary>Search inputs borrowed through enumeration. Keep the targets and dictionaries unchanged until it ends.</summary>
public sealed class HashQuery
{
    private readonly int? maximum;
    public required IReadOnlyList<ulong> Targets { get; init; }

    /// <summary>Use ?w for a word, ?l/?u for letters, ?d for digits, ?h for hex, ?a for identifiers, ?1 for Alphabet and ?? for a question mark.
    /// Without a mask, searches a supplied dictionary or generates names from Alphabet, one more character at a time.</summary>
    public string? Mask { get; init; }

    /// <summary>One shared dictionary or one per ?w, in order. Supply complete names to search a catalog.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Dictionaries { get; init; } = [];
    public string Alphabet { get; init; } = Identifiers;

    /// <summary>Alternatives to put before each name, searched together. Include "" to also try names without one.</summary>
    public IReadOnlyList<string> Prefixes { get; init; } = [];

    /// <summary>Alternatives to put after each name, searched together. Include "" to also try names without one.</summary>
    public IReadOnlyList<string> Suffixes { get; init; } = [];

    /// <summary>Inclusive UTF-8 byte limits on the complete normalized name, including fixed text and words.</summary>
    public int MinLength { get; init; } = 1;

    /// <summary>Defaults to seven bytes for free generation and 4096 for masks or dictionaries.</summary>
    public int MaxLength
    {
        get => maximum ?? (Mask is null && Dictionaries.Count == 0 ? 7 : 4096);
        init => maximum = value;
    }

    /// <summary>With one dictionary and no mask or affixes, learn substitutions and numeric series.
    /// Zero searches the dictionary as supplied. Use 1 to 64 rounds to propose new spellings only.</summary>
    public int PatternRounds { get; init; }

    /// <summary>Maximum number of generated candidates per pattern round, including repeats.</summary>
    public int PatternBudget { get; init; } = 1_000_000;

    public int MaxResults { get; init; } = 4096;

    /// <summary>Otherwise fold ASCII A-Z for JOAAT or use invariant lowercase for Murmur64. Slashes and quotes are literal.</summary>
    public bool CaseSensitive { get; init; }

    internal const string Letters = "abcdefghijklmnopqrstuvwxyz";
    internal const string Digits = "0123456789";
    internal const string Identifiers = Letters + Digits + "_";
}
