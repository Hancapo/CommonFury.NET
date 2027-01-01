using System.Numerics;
using System.Runtime.CompilerServices;

namespace CommonFury.Hashing;

/// <summary>One DirectCompute search session. Use separate instances for simultaneous searches.</summary>
/// <remarks>Requires Windows and a hardware D3D12 adapter with Shader Model 6.0. Murmur64 additionally requires
/// 64-bit integer shader arithmetic. Dispose the enumerator before disposing the session.</remarks>
public sealed class HashCollider : IDisposable
{
    private readonly ComputeDevice gpu;
    private readonly ColliderAlgorithm algorithm;
    private int state;

    /// <summary>Zero selects the first hardware adapter in DXGI high-performance order.</summary>
    public HashCollider(ColliderAlgorithm algorithm = ColliderAlgorithm.Joaat, int adapterIndex = 0)
    {
        if (!Enum.IsDefined(algorithm))
            throw new ArgumentOutOfRangeException(nameof(algorithm));
        this.algorithm = algorithm;
        gpu = new ComputeDevice(algorithm, adapterIndex);
    }

    public string AdapterName => gpu.Name;

    /// <summary>Streams distinct matches in batches. Cancellation waits for the current GPU submission.
    /// Stops after MaxResults matches or when all candidates have been checked.</summary>
    public async IAsyncEnumerable<HashMatch> SearchAsync(HashQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default, IProgress<HashProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Targets);
        ArgumentNullException.ThrowIfNull(query.Dictionaries);
        if (query.MinLength < 0 || query.MaxLength < query.MinLength || query.MaxLength > 4096)
            throw new ArgumentOutOfRangeException(nameof(query), "Require 0 <= MinLength <= MaxLength <= 4096.");
        if (query.MaxResults < 1 || query.Targets.Count is < 1 or > 1048576)
            throw new ArgumentOutOfRangeException(nameof(query), "Specify a positive result limit and 1 to 1048576 targets.");
        cancellationToken.ThrowIfCancellationRequested();
        int previous = Interlocked.CompareExchange(ref state, 1, 0);
        ObjectDisposedException.ThrowIf(previous == 2, this);
        if (previous == 1)
            throw new InvalidOperationException("This collider already has an active search.");
        try
        {
            bool joaat = algorithm == ColliderAlgorithm.Joaat;
            ulong[] targets = [.. query.Targets.Distinct().Order()];
            uint[] keys = new uint[targets.Length * 2];
            for (int i = 0; i < targets.Length; i++)
            {
                if (joaat && targets[i] > uint.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(query), "JOAAT targets must fit in 32 bits.");
                keys[i * 2] = (uint)targets[i];
                keys[i * 2 + 1] = joaat ? Unfinish((uint)targets[i]) : (uint)(targets[i] >> 32);
            }

            using var targetBuffer = await gpu.UploadAsync(keys).ConfigureAwait(false);
            var seen = new Dictionary<string, ulong>(StringComparer.Ordinal);
            int maskIndex = 0;
            foreach (SearchMask mask in SearchMask.Create(query, targets.Length, joaat, seen, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var data = await gpu.UploadAsync(mask.Pack(cancellationToken)).ConfigureAwait(false);
                using var bases = gpu.UploadBuffer(mask.Width + 256);
                int lanes = Math.Min(1 << 21, (1 << 27) / Math.Max(1, mask.Longest));
                int leftSize = (int)BigInteger.Min(lanes, mask.Left);
                int rightSize = Math.Max(1, lanes / targets.Length);
                uint bucketMask = mask.Join ? BitOperations.RoundUpToPowerOf2((uint)leftSize * 2) - 1 : 0;
                using var table = gpu.Table(mask.Join ? leftSize : 0, bucketMask);
                BigInteger done = 0, builtAt = -1;
                int builtCount = 0;
                var pending = new Stack<Tile>();
                foreach (Tile tile in Tiles(mask, leftSize, rightSize))
                {
                    // Split overflowing output and replay both halves. Never let a race for slots
                    // decide which matches survive, even with many aliases of the same hash.
                    pending.Push(tile);
                    while (pending.TryPop(out Tile batch))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        uint[] digits = mask.Bases(batch.Left, batch.Right);
                        bases.SetData<uint>(digits);
                        bool rebuild = mask.Join && (builtAt != batch.Left || builtCount != batch.Rows);
                        var parameters = new DispatchParameters(
                            (uint)mask.Width, (uint)mask.Split, (uint)targets.Length, bucketMask,
                            (uint)batch.Rows, (uint)batch.Columns, ComputeDevice.Capacity, (uint)query.MaxLength,
                            (uint)query.MinLength, mask.Middle ? 1u : 0, rebuild ? 1u : 0);
                        Hit[]? hits = await gpu.RunAsync(data, targetBuffer, bases, table, parameters).ConfigureAwait(false);
                        builtAt = batch.Left;
                        builtCount = batch.Rows;
                        cancellationToken.ThrowIfCancellationRequested();
                        if (hits == null)
                        {
                            batch.Split(pending);
                            continue;
                        }
                        Array.Sort(hits);
                        foreach (Hit hit in hits)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            uint id = mask.Join ? hit.Right % (uint)targets.Length : hit.Right;
                            string name = mask.Decode(digits, hit.Left, hit.Right / (uint)targets.Length, hit.Center);
                            int bytes = SearchMask.Utf8.GetByteCount(name);
                            if (bytes < query.MinLength || bytes > query.MaxLength || !seen.TryAdd(name, targets[id]))
                                continue;
                            ulong hash = joaat ? Jenkins.HashCaseSensitive(name) : MurmurHash3.Hash64(SearchMask.Utf8.GetBytes(name));
                            if (hash != targets[id])
                                throw new InvalidDataException("The GPU match failed CPU verification.");
                            yield return new HashMatch(hash, name);
                            if (seen.Count == query.MaxResults)
                                yield break;
                        }
                        if (progress != null)
                        {
                            done += (BigInteger)batch.Rows * batch.Columns * (mask.Total / (mask.Left * mask.Right));
                            progress.Report(new(maskIndex, done, mask.Total, mask.Generated));
                        }
                    }
                }
                maskIndex++;
            }
        }
        finally
        {
            Volatile.Write(ref state, 0);
        }
    }

    // Inverse of Jenkins.Finalize in wrapping 32-bit arithmetic.
    private static uint Unfinish(uint hash)
    {
        uint h = unchecked(hash * 0x3fff8001u);
        return unchecked((h ^ (h >> 11) ^ (h >> 22)) * 0x38e38e39u);
    }

    private static IEnumerable<Tile> Tiles(SearchMask mask, int rows, int columns)
    {
        // Runs that fit in one tile are over soon enough one after another.
        int runs = mask.Left / mask.Runs > rows ? mask.Runs : 1;
        BigInteger length = mask.Left / runs;
        for (BigInteger left = 0; left < length; left += rows)
            for (int run = 0; run < runs; run++)
                for (BigInteger right = 0; right < mask.Right; right += columns)
                    yield return new(run * length + left, right, (int)BigInteger.Min(rows, length - left), (int)BigInteger.Min(columns, mask.Right - right));
    }

    private readonly record struct Tile(BigInteger Left, BigInteger Right, int Rows, int Columns)
    {
        internal void Split(Stack<Tile> pending)
        {
            if (Columns > 1)
            {
                int half = Columns / 2;
                pending.Push(this with { Right = Right + half, Columns = Columns - half });
                pending.Push(this with { Columns = half });
            }
            else if (Rows > 1)
            {
                int half = Rows / 2;
                pending.Push(this with { Left = Left + half, Rows = Rows - half });
                pending.Push(this with { Rows = half });
            }
            else
                throw new InvalidDataException("Invalid match count for one candidate.");
        }
    }

    public void Dispose()
    {
        int previous = Interlocked.CompareExchange(ref state, 2, 0);
        if (previous == 1)
            throw new InvalidOperationException("Finish or dispose the active search first.");
        if (previous == 0)
            gpu.Dispose();
    }
}
