using System.Text;
using CommonFury.Hashing;
using Xunit;

namespace CommonFury.HashColliderTests;

public sealed class ColliderTests
{
    private static HashCollider Open(ColliderAlgorithm algorithm = ColliderAlgorithm.Joaat)
    {
        try
        {
            return new HashCollider(algorithm);
        }
        catch (PlatformNotSupportedException error)
        {
            Assert.Skip(error.Message);
            throw;
        }
    }

    [Fact]
    public async Task CatalogKeepsCollidingNamesAndNormalizesAscii()
    {
        using var gpu = Open();
        var query = new HashQuery
        {
            Targets = [0xB779A091, 0xB779A091, 123],
            Dictionaries = [["ADDER", "d7nm_f", "adder", "other"]]
        };
        var token = TestContext.Current.CancellationToken;
        var hits = await gpu.SearchAsync(query, token).ToListAsync(token);
        Assert.Equal([new HashMatch(0xB779A091, "adder"), new HashMatch(0xB779A091, "d7nm_f")], hits);
    }

    [Fact]
    public async Task MurmurChecksAllBitsAndWordBoundaries()
    {
        using var gpu = Open(ColliderAlgorithm.Murmur64);
        var token = TestContext.Current.CancellationToken;
        var query = new HashQuery
        {
            Targets = [0xCBD8A7B341BD9B02, 0xA2E7C22A053364DD, 0x1122334441BD9B02],
            Dictionaries = [["Hello", "CAFÉ", "none"]]
        };
        Assert.Equal([new HashMatch(0xCBD8A7B341BD9B02, "hello"), new HashMatch(0xA2E7C22A053364DD, "café")],
            await gpu.SearchAsync(query, token).ToListAsync(token));
        string[] words = [.. Enumerable.Range(1, 40).Select(n => new string('b', n))];
        var names = words.Select(s => "first_" + s + "_é").ToArray();
        var hashes = names.Select(s => MurmurHash3.Hash64(Encoding.UTF8.GetBytes(s))).ToArray();
        query = new HashQuery { Targets = hashes, Mask = "?w_?w", Dictionaries = [["first"], words], Suffixes = ["_É"] };
        var results = await gpu.SearchAsync(query, token).ToListAsync(token);
        Assert.Equal(names, results.Select(m => m.Name));
    }

    [Theory]
    [InlineData("abcdefgh", 822)]
    [InlineData("abcdefghi", 30305)]
    public async Task ExhaustiveJoinsMatchReferenceCounts(string original, int count)
    {
        using var gpu = Open();
        var query = new HashQuery
        {
            Targets = [Jenkins.Hash(original)],
            MinLength = original.Length,
            MaxLength = original.Length,
            MaxResults = count + 1
        };
        var token = TestContext.Current.CancellationToken;
        var hits = await gpu.SearchAsync(query, token).ToListAsync(token);
        Assert.Equal(count, hits.Count);
        Assert.Contains(hits, hit => hit.Name == original);
    }

    [Fact]
    public async Task LimitsApplyToWholeName()
    {
        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        var query = new HashQuery { Targets = [0xB779A091], Prefixes = ["add"], MaxLength = 2 };
        Assert.Empty(await gpu.SearchAsync(query, token).ToListAsync(token));
        query = new HashQuery { Targets = [0xB779A091], Mask = "?w", Prefixes = ["add"], Dictionaries = [["er"]], MaxLength = 4 };
        Assert.Empty(await gpu.SearchAsync(query, token).ToListAsync(token));
        query = new HashQuery { Targets = [0xB779A091], Prefixes = ["ad"], Suffixes = ["r"], MinLength = 5, MaxLength = 5 };
        Assert.Equal("adder", (await gpu.SearchAsync(query, token).SingleAsync(token)).Name);
    }

    [Theory]
    [InlineData(ColliderAlgorithm.Joaat)]
    [InlineData(ColliderAlgorithm.Murmur64)]
    public async Task MixedDictionariesAndMaskAgainstCpu(ColliderAlgorithm algorithm)
    {
        using var gpu = Open(algorithm);
        var token = TestContext.Current.CancellationToken;
        string[] a = ["Top", "Left", "Right", "Réar"];
        string[] b = ["worn", "new"];
        var names = new[] { "Top\\worn_0000?", "Réar\\new_9999?", "Left\\new_1337?" };
        ulong Hash(string name) => algorithm == ColliderAlgorithm.Joaat
            ? Jenkins.HashCaseSensitive(name) : MurmurHash3.Hash64(Encoding.UTF8.GetBytes(name));
        var query = new HashQuery
        {
            Targets = [.. names.Select(Hash)],
            Mask = @"?w\?w_?d?d?d?d??",
            Dictionaries = [a, b],
            CaseSensitive = true
        };
        var hits = await gpu.SearchAsync(query, token).ToListAsync(token);
        Assert.Equal(names.Order(), hits.Select(h => h.Name).Order());
    }

    [Fact]
    public async Task BatchBoundariesAndProgress()
    {
        using var gpu = Open(ColliderAlgorithm.Murmur64);
        var token = TestContext.Current.CancellationToken;
        string[] names = ["0000000", "2517902", "9999999"];
        var query = new HashQuery
        {
            Targets = [.. names.Select(n => MurmurHash3.Hash64(Encoding.UTF8.GetBytes(n)))],
            Mask = "?d?d?d?d?d?d?d"
        };
        var progress = new ProgressLog();
        var hits = await gpu.SearchAsync(query, token, progress).ToListAsync(token);
        Assert.Equal(names.Order(), hits.Select(h => h.Name).Order());
        Assert.True(progress.Values.Count > 1);
        Assert.Equal(new HashProgress(0, 10000000, 10000000), progress.Values[^1]);
    }

    [Fact]
    public async Task CappedResultsAndCancellationReleaseSession()
    {
        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        var query = new HashQuery { Targets = [0xB779A091], Dictionaries = [["adder", "d7nm_f"]], MaxResults = 1 };
        var first = await gpu.SearchAsync(query, token).SingleAsync(token);
        Assert.Equal("adder", first.Name);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var many = new HashQuery { Targets = [0xB779A091], Dictionaries = [["adder", "d7nm_f"]] };
        await using (var search = gpu.SearchAsync(many, cancellation.Token).GetAsyncEnumerator(token))
        {
            Assert.True(await search.MoveNextAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await gpu.SearchAsync(query, token).SingleAsync(token));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await search.MoveNextAsync());
        }
        Assert.Equal(first, await gpu.SearchAsync(query, token).SingleAsync(token));
    }

    [Fact]
    public async Task InvalidQueriesDoNotPoisonTheSession()
    {
        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        async Task Run(HashQuery query) => await gpu.SearchAsync(query, token).ToListAsync(token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Run(new() { Targets = [1UL << 32] }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new() { Targets = [1], Mask = "?w" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new() { Targets = [1], Mask = "?z" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new() { Targets = [1], Mask = "?d", Dictionaries = [["item"]] }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new() { Targets = [1], Alphabet = "é" }));
        await Run(new() { Targets = [1], Mask = "a" });
    }

    [Fact]
    public async Task LearnsAffixesAndOnlyExtendsVerifiedSeries()
    {
        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        string[] names = ["tile_moon_b", "beam_02", "beam_04", "unknown_01"];
        var query = new HashQuery
        {
            Targets = [.. names.Select(n => (ulong)Jenkins.Hash(n))],
            Dictionaries = [["tile_sun_a", "tile_sun_b", "tile_moon_a", "beam_00"]],
            PatternRounds = 2
        };
        var hits = await gpu.SearchAsync(query, token).ToListAsync(token);
        Assert.Equal(["beam_02", "beam_04", "tile_moon_b"], hits.Select(m => m.Name).Order());
    }

    [Fact]
    public async Task InstancesCanRunConcurrentlyAndUseIndependentSettings()
    {
        using var first = Open();
        using var second = Open();
        var token = TestContext.Current.CancellationToken;
        var query = new HashQuery { Targets = [0xB779A091], Mask = "?1?1?1?1?1", Alphabet = "ader" };
        var other = new HashQuery { Targets = [0xAFC55086], Mask = "?u?u?u?u?u", CaseSensitive = true };
        var hits = await Task.WhenAll(first.SearchAsync(query, token).SingleAsync(token).AsTask(),
            second.SearchAsync(other, token).SingleAsync(token).AsTask());
        Assert.Equal("adder", hits[0].Name);
        Assert.Equal("ADDER", hits[1].Name);
    }

    [Fact]
    public async Task MatchesBeyondFirstJoinTileAndHonorsUtf8ByteLimit()
    {
        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        const string name = "bbbbbbbbbbbb";
        var query = new HashQuery
        {
            Targets = [Jenkins.Hash(name)],
            Alphabet = "0123456789ab",
            Mask = string.Concat(Enumerable.Repeat("?1", name.Length))
        };
        var results = await gpu.SearchAsync(query, token).ToListAsync(token);
        Assert.Contains(results, hit => hit.Name == name);

        query = new HashQuery { Targets = [Jenkins.Hash("café")], Dictionaries = [["café"]], MaxLength = 4 };
        Assert.Empty(await gpu.SearchAsync(query, token).ToListAsync(token));
    }

    [Fact]
    public async Task PreservesEmptyLiteralAndZeroHash()
    {
        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        var query = new HashQuery { Targets = [0, 1], Mask = "", MinLength = 0 };
        Assert.Equal(new HashMatch(0, ""), await gpu.SearchAsync(query, token).SingleAsync(token));
    }

    [Theory]
    [InlineData(ColliderAlgorithm.Joaat)]
    [InlineData(ColliderAlgorithm.Murmur64)]
    public async Task TriesEveryAffixWithWordsAndGeneratedNames(ColliderAlgorithm algorithm)
    {
        using var gpu = Open(algorithm);
        var token = TestContext.Current.CancellationToken;
        ulong Hash(string name) => algorithm == ColliderAlgorithm.Joaat
            ? Jenkins.HashCaseSensitive(name) : MurmurHash3.Hash64(Encoding.UTF8.GetBytes(name));
        string[] names = ["f_cab", "veh_cab", "cab", "f_cab_é", "veh_cab_é", "cab_é"];
        var words = new HashQuery
        {
            Targets = [.. names.Select(Hash)],
            Mask = "?w",
            Dictionaries = [["cab", "abc"]],
            Prefixes = ["F_", "veh_", "", "f_"],
            Suffixes = ["", "_é"]
        };
        Assert.Equal(names.Order(), (await gpu.SearchAsync(words, token).ToListAsync(token)).Select(hit => hit.Name).Order());

        // The limits leave out the shortest name, "cab", and the longest, "veh_cab_é".
        var letters = new HashQuery
        {
            Targets = words.Targets, Alphabet = "abc", Prefixes = words.Prefixes, Suffixes = words.Suffixes, MinLength = 5, MaxLength = 8
        };
        var progress = new ProgressLog();
        var found = (await gpu.SearchAsync(letters, token, progress).ToListAsync(token)).Select(hit => hit.Name);
        Assert.Equal(["cab_é", "f_cab", "f_cab_é", "veh_cab"], found.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(Enumerable.Range(0, 9), progress.Values.Select(value => value.Generated).Distinct());

        var gap = new HashQuery { Targets = [Hash("longprefix_ab")], Alphabet = "ab", Prefixes = ["longprefix_", ""], MinLength = 13, MaxLength = 13 };
        progress = new ProgressLog();
        Assert.Equal("longprefix_ab", (await gpu.SearchAsync(gap, token, progress).SingleAsync(token)).Name);
        Assert.Equal([2, 13], progress.Values.Select(value => value.Generated).Distinct());
    }

    [Theory]
    [InlineData(ColliderAlgorithm.Joaat)]
    [InlineData(ColliderAlgorithm.Murmur64)]
    public async Task ReachesTheLastAffixInTheFirstBatches(ColliderAlgorithm algorithm)
    {
        using var gpu = Open(algorithm);
        var token = TestContext.Current.CancellationToken;
        string[] words = [.. Enumerable.Range(0, 2048).Select(i => $"w{i:0000}")];
        string name = "c_w0000w0000_z";
        var query = new HashQuery
        {
            Targets = [algorithm == ColliderAlgorithm.Joaat ? Jenkins.Hash(name) : MurmurHash3.Hash64(Encoding.UTF8.GetBytes(name))],
            Mask = "?w?w",
            Dictionaries = [words],
            Prefixes = ["a_", "b_", "c_"],
            Suffixes = ["_x", "_y", "_z"]
        };
        var progress = new ProgressLog();
        await foreach (var hit in gpu.SearchAsync(query, token, progress))
            if (hit.Name == name)
                break;
        // One suffix is 12.6 million names, so finishing them in turn would take a dozen batches first.
        Assert.InRange(progress.Values.Count, 0, 2);
    }

    [Fact]
    public async Task OneListCanFillSeveralPositionsBesideAnother()
    {
        string[] words = ["data", "file", "name"];
        HashQuery Query(params IReadOnlyList<string>[] dictionaries) => new()
        {
            Targets = [Jenkins.HashCaseSensitive("handlingDatafile")], Mask = "?w?w?w", Dictionaries = dictionaries, CaseSensitive = true
        };
        int Size(HashQuery query) => SearchMask.Create(query, 1, true, new Dictionary<string, ulong>(), default).Single().Pack(default).Length;
        var shared = Query(["handling"], words, words);
        // The list goes to the GPU once, however many positions it fills.
        Assert.True(Size(shared) < Size(Query(["handling"], words, [.. words])));

        using var gpu = Open();
        var token = TestContext.Current.CancellationToken;
        var query = new HashQuery { Targets = shared.Targets, Mask = "?w?w?w", Dictionaries = [["handling"], ["Data"], words], CaseSensitive = true };
        Assert.Equal("handlingDatafile", (await gpu.SearchAsync(query, token).SingleAsync(token)).Name);
    }

    private sealed class ProgressLog : IProgress<HashProgress>
    {
        public List<HashProgress> Values { get; } = [];
        public void Report(HashProgress value) => Values.Add(value);
    }
}
