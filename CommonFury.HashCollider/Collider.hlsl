// Columns are (radix, first offset index). Adjacent offsets delimit UTF-8 tokens.
// Each ordinal is relative to a CPU-supplied mixed-radix base for this tile.
cbuffer Tile : register(b0)
{
    uint width, split, targetCount, bucketMask;
    uint leftCount, rightCount, capacity, maxBytes;
    uint minBytes, middle, clearTable;
}
ByteAddressBuffer data : register(t0);
StructuredBuffer<uint2> targets : register(t1);
StructuredBuffer<uint> bases : register(t2);
RWStructuredBuffer<uint> table : register(u0);
RWByteAddressBuffer matches : register(u1);

uint readByte(uint address)
{
    return (data.Load(address & ~3u) >> ((address & 3) * 8)) & 255;
}

uint2 token(uint column, inout uint ordinal)
{
    uint2 spec = data.Load2(column * 8);
    uint digit = ordinal % spec.x + bases[column];
    ordinal /= spec.x;
    if (digit >= spec.x)
    {
        digit -= spec.x;
        ++ordinal;
    }
    return data.Load2((spec.y + digit) * 4);
}

void emit(uint left, uint right, uint center)
{
    uint slot;
    matches.InterlockedAdd(0, 1, slot);
    if (slot < capacity)
        matches.Store3(8 + 12 * slot, uint3(left, right, center));
    else
        matches.InterlockedOr(4, 1);
}

[numthreads(256, 1, 1)]
void Clear(uint i : SV_DispatchThreadID)
{
    if (i == 0)
        matches.Store2(0, uint2(0, 0));
    if (clearTable && i <= bucketMask)
        table[i] = 0;
}

uint forward(uint h, uint value)
{
    h = (h + value) * 1025u;
    return h ^ (h >> 6);
}

uint backward(uint h, uint value)
{
    h ^= h >> 6;
    h ^= h >> 12;
    h ^= h >> 24;
    return h * 0xc00ffc01u - value;
}

uint bucket(uint state)
{
    return (middle ? state >> 8 : state ^ (state >> 16)) & bucketMask;
}

// A bucket stores the one-based index of its newest entry. Keep all ties.
[numthreads(256, 1, 1)]
void Build(uint i : SV_DispatchThreadID)
{
    if (i >= leftCount)
        return;
    uint id = i, h = 0;
    for (uint j = 0; j < split; ++j)
    {
        uint2 t = token(j, id);
        for (uint k = t.x; k < t.y; ++k)
            h = forward(h, readByte(k));
    }
    uint prev;
    InterlockedExchange(table[bucket(h)], i + 1, prev);
    uint address = bucketMask + 1 + 2 * i;
    table[address] = h;
    table[address + 1] = prev;
}

[numthreads(256, 1, 1)]
void Join(uint i : SV_DispatchThreadID)
{
    if (i >= rightCount * targetCount)
        return;
    uint id = i / targetCount, h = targets[i % targetCount].y;
    for (uint j = width; j > split + middle; --j)
    {
        uint2 t = token(j - 1, id);
        for (uint k = t.y; k > t.x; --k)
            h = backward(h, readByte(k - 1));
    }
    // A one-byte middle token can span at most two adjacent buckets.
    if (middle)
        h = backward(h, 0);
    for (uint b = 0; b <= middle; ++b)
    {
        uint entry = table[(bucket(h) - b) & bucketMask];
        [loop] while (entry)
        {
            uint address = bucketMask + 1 + 2 * (entry - 1);
            uint c = h - table[address];
            if (middle ? (c < 256 && bases[width + (c & 255)] != 0) : c == 0)
                emit(entry - 1, i, c);
            entry = table[address + 1];
        }
    }
}

void lookup(uint id, uint lo, uint hi, bool wide)
{
    uint first = 0, last = targetCount;
    while (first < last)
    {
        uint p = (first + last) >> 1;
        uint2 key = targets[p];
        if (!wide)
            key.y = 0;
        if (key.y == hi && key.x == lo)
        {
            emit(id, p, 0);
            return;
        }
        if (key.y < hi || (key.y == hi && key.x < lo))
            first = p + 1;
        else
            last = p;
    }
}

[numthreads(256, 1, 1)]
void Scan(uint i : SV_DispatchThreadID)
{
    if (i >= leftCount)
        return;
    uint id = i, h = 0, length = 0;
    for (uint j = 0; j < width; ++j)
    {
        uint2 t = token(j, id);
        length += t.y - t.x;
        if (length > maxBytes)
            return;
        for (uint k = t.x; k < t.y; ++k)
            h = forward(h, readByte(k));
    }
    h *= 9u;
    h = (h ^ (h >> 11)) * 32769u;
    if (length >= minBytes)
        lookup(i, h, 0, false);
}

#define U64 uint64_t
U64 rotate(U64 v, uint r) { return (v << r) | (v >> (64 - r)); }
U64 mix1(U64 v) { return rotate(v * 0x87c37b91114253d5ULL, 31) * 0x4cf5ad432745937fULL; }
U64 mix2(U64 v) { return rotate(v * 0x4cf5ad432745937fULL, 33) * 0x87c37b91114253d5ULL; }
U64 avalanche(U64 v)
{
    v = (v ^ (v >> 33)) * 0xff51afd7ed558ccdULL;
    v = (v ^ (v >> 33)) * 0xc4ceb9fe1a85ec53ULL;
    return v ^ (v >> 33);
}

[numthreads(256, 1, 1)]
void Murmur(uint i : SV_DispatchThreadID)
{
    if (i >= leftCount)
        return;
    uint id = i, length = 0;
    U64 x = 0, y = 0, a = 0, b = 0;
    for (uint j = 0; j < width; ++j)
    {
        uint2 t = token(j, id);
        if (length + t.y - t.x > maxBytes)
            return;
        for (uint k = t.x; k < t.y; ++k)
        {
            uint pos = length++ & 15;
            U64 v = U64(readByte(k)) << ((pos & 7) * 8);
            if (pos < 8)
                a |= v;
            else
                b |= v;
            if (pos == 15)
            {
                x = (rotate(x ^ mix1(a), 27) + y) * 5 + 0x52dce729u;
                y = (rotate(y ^ mix2(b), 31) + x) * 5 + 0x38495ab5u;
                a = b = 0;
            }
        }
    }
    x ^= mix1(a) ^ U64(length);
    y ^= mix2(b) ^ U64(length);
    U64 hash = avalanche(x + y) + avalanche(x + y + y);
    if (length >= minBytes)
        lookup(i, uint(hash), uint(hash >> 32), true);
}
