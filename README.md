<img src="assets/icon.svg" width="64" height="64" alt="">

# CommonFury

A .NET 11 library of building blocks for 3D and 2D asset work, including binary I/O, hashing, DEFLATE, Zstandard, LZX and LZ4, math and geometry,
collision hierarchies, textures (DDS, DXGI pixel formats, BC1–BC7 encoding and decoding, ASTC decoding, block-linear layouts),
vertex data, skinning, animation sequences, height maps and PCM audio, plus readers and writers for RAGE formats such as PSO, RBF
and data XML.
The core library is managed and supports Native AOT. It has no native codec or third-party package dependencies.

Nothing here is tied to a particular game. Where formats vary between uses (pointer widths, name tables, limits, codecs, memory
layouts), the caller passes the choice in. Readers treat input as untrusted: sizes are checked, decompression is capped and
malformed data fails with `InvalidDataException` or a diagnostic.

## Contents

| Namespace | What it covers | Callers supply |
|---|---|---|
| `CommonFury` | Validation results: `Diagnostic`, `ValidationReport`, `ValidationException` and their severity, scope and purpose enums | |
| `CommonFury.Binary` | Bounded span readers and writers (`BinarySpanReader`/`Writer`), `BinaryStreamWriter`, primitive arrays (`BinaryArrays`), LSB- and MSB-first bit readers and writers, `BitField32`, range and alignment checks (`BinaryLayout`) | byte order |
| `CommonFury.Hashing` | Jenkins one-at-a-time and lookup3 (`Jenkins`), name hashes with optional spellings (`Hash32`, `PartialHash32`, `HashText`, `HashResolver`), `ElfHash`, FNV-1 (`Fnv1`), CRC-32, Adler-32 and Fletcher-32 (`Checksums`), `XxHash64`, `MurmurHash3.Hash64` (low lane of x64_128) | |
| `CommonFury.Compression` | Raw DEFLATE compression and decompression (`RawDeflate`, with optional output reuse through `CompressionCache`); Zstandard decompression from spans or streams, with dictionaries and content checksums (`Zstandard`, `ZstandardDictionary`, `ZstandardFrameHeader`); LZX decompression of XMemCompress streams, including E8 call translation (`XMemCompress`); LZ4 block decompression (`Lz4`). There are no Zstandard, LZX or LZ4 encoders | output size limit; zero-history window when the format needs it; Zstandard dictionary; decoded size for LZ4 |
| `CommonFury.IO` | Atomic file writes (`AtomicFile`), logical asset and device paths (`AssetPaths`, `VirtualPaths`), asset names (`AssetNames`), deterministic directory walks (`FileTree`) | |
| `CommonFury.Archives` | Positional random-access reads (`ByteSource`, `StreamByteSource`, `FileByteSource`), range streams (`ByteSliceStream`), an LRU of open archives (`ArchiveHandleCache<T>`) | archive open and size callbacks |
| `CommonFury.Numerics` | Vector, quaternion, matrix and transform helpers; bounds (`Aabb2`, `Aabb3`, `Sphere3`), `Matrix3x4`, `Vector3D`; quantization, bounds quantization and packed GPU vectors; CPU skinning (`SkinningMath`, `SkinningBatch`); curves, joint frames, exact integer grids, pixel channel math (`PixelMath`) | grid steps, bounds and bit widths; influence counts |
| `CommonFury.Geometry` | Mesh validation, normals and tangents (`MeshMath`); strip and fan conversion and splitting by vertex count (`MeshPartitioning`); attribute- and seam-aware edge-collapse simplification onto source vertices (`MeshSimplification`); ray and nearest-point queries (`TriangleBvh`); non-overlapping chart atlases for baking (`UvAtlas`); closed outer shells of triangle soups by sparse voxel dual contouring (`VoxelRemeshing`); polygons, plane fitting, height fields, rasterization and grid filters, `SpatialGrid2`, shape areas and bounds, mass properties | vertex limits for splitting; up and fallback axes for plane fits; simplification targets, attribute weights and locks; atlas size, padding and chart angle; voxel size and shell offset |
| `CommonFury.Collisions` | Median-split BVH building (`BvhBuilder`, `BvhBuild`) and 16-bit quantized nodes (`BvhQuantization`, `QuantizedBvhNode`); polygon record kinds (`BoundPolygonKind`) | split rule, leaf ids, quantization rounding |
| `CommonFury.Textures` | DXGI format identities and tightly packed layouts (`TextureFormat(s)`, `TextureLayout`, `TextureShape`, `TextureSurface`); DDS reading and writing (`DdsCodec`); uncompressed pixel conversion (`PixelCodec`); RGBA8 images with PNG, JPEG, BMP and TGA reading and writing and resizing (`RgbaImage`); encoding RGBA8 to BC1–BC7 and uncompressed formats with generated mip chains, and decoding them back to RGBA8 (`TextureCodec`, `TextureEncodingOptions`), converting signed and unsigned BC6H to and from floating-point textures (`TextureProcessing.ConvertFormat`), regenerating 2D and volume mip chains with float32 filtering for HDR and exact preservation of the encoded base level (`TextureProcessing.GenerateMipmaps`); decoding of every 2D ASTC footprint to RGBA8 or half floats (`Astc`, `AstcFormat`); block-linear swizzling, mip chains and layer padding (`BlockLinear`, `BlockLinearSurface`, `BlockLinearLayout`, `TextureElement`); baking surface data from one mesh into another mesh's atlas through a caller sampler (`TextureBaker`) | encoding format, quality, mip filter and BC1 alpha mode; ASTC profile; GOB layout and block height for block-linear data; bake channels, search distance and sampler |
| `CommonFury.Audio` | Owned PCM16 audio (`PcmAudio`): WAV reading and writing, sample-rate and channel conversion, float input, peak data; `IAudioDecoder` for compressed formats | a decoder for compressed formats |
| `CommonFury.Vertices` | Vertex element formats and their codec (`VertexElementFormat(s)`, `VertexElementCodec`), declaration semantics (`VertexSemantic`), gen9 vertex declarations (`Gen9VertexDeclaration`) | DXGI 24 range (`Rgb10A2Range`) |
| `CommonFury.Animations` | Animation sequence blocks read, written and validated in uncompressed or compact storage: static, raw, quantized, indirect, linear and quaternion-operation channels, `SequenceTrack`, `AnimationSequence`, `AnimationSequenceFormat`, `AnimationChannelGroupTable` | group table, linear encoding, hash policy, compact codec |
| `CommonFury.HeightMaps` | Minimum and maximum height grids (`HeightMap<T>`) read and written with any cell type, layout, byte order and water mask (`HeightMapCodec`), validated against export limits | target export limits |
| `CommonFury.Resources` | Tagged resource pointers (`ResourcePointer`, `ResourceSection`) | whether pointer upper bits carry metadata |
| `CommonFury.Pso` | PSO containers that rewrite byte for byte (`PsoFile`); decoded graphs with typed values (`PsoDocument`, `PsoNode`, `PsoValue`s, `PsoMap`); schemas (`PsoSchema`); building and graph writing (`PsoBuilder`, `PsoGraphWriter`); name tables (`PsoNameTable`, `PsoHashStrings`) | name resolver; pointer layout when not detected; read limits |
| `CommonFury.Rbf` | RBF documents read, written and validated (`RbfDocument`), with nodes, values, `RbfLimits`, `RbfDescriptor` and `RbfRecordType` | |
| `CommonFury.Xml` | Bounded XML loading and canonical writing (`XmlDocumentCodec`), strict element reading and building (`XmlElementReader`, `XmlElements`), `platform="…"` selectors (`XmlPlatformSelection`) | platform names |
| `CommonFury.Dlc` | Pack-type, content-group, data-file type and contents tokens that keep unrecognized values (`DlcPackType`, `DlcContentGroup`, `DlcDataFileType`, `DlcDataFileContents`) | additional token values as C# extension members |
| `CommonFury.Assets` | `DrawableLod`, `BoneChannelFlags` (bits 0–10), `YmapFlags`, `YmapContentFlags` | |

Each namespace with diagnostics has its own stable codes (`PsoDiagnosticCodes`, `RbfDiagnosticCodes`, `XmlDiagnosticCodes`,
`HeightMapDiagnosticCodes`, `AnimationDiagnosticCodes`).

## Native library

`CommonFury.Native` publishes `commonfury_native.dll`, a Native AOT C ABI (1.8 MB on win-x64) over a subset of the library: hashing,
DEFLATE, DDS, pixel and BC1 conversion, RBF and PSO validation and rewriting, height maps, vertex elements and BVH building. See
[CommonFury.Native/README.md](CommonFury.Native/README.md) for the exports and what stays .NET-only.

## Textures

`RgbaImage` reads and writes PNG, JPEG, BMP and TGA in managed code. JPEG input supports 8-bit baseline and
progressive Huffman scans. JPEG output is baseline 4:4:4 and discards alpha. PNG, BMP and TGA output preserves RGBA8.
Resizing uses separable filters with linear alpha and optional sRGB conversion. HDR mip generation uses float32.

`TextureCodec` decodes every BC6H and BC7 mode. The encoder fits color endpoints and indices per block.
BC6H uses single-subset modes 11–14. BC7 uses modes 3–7. Quality sets search effort for LDR blocks.
Encoding is lossy and compressed bytes can differ between encoder versions. To keep an encoded base mip unchanged,
use `TextureProcessing.GenerateMipmaps`.

The [texture notices](CommonFury/Textures/LICENSES) cover bcdec and stb material used in the codecs.

## DirectCompute name searches

Reference the optional `CommonFury.HashCollider` project for GPU searches. It uses a D3D12 compute queue on Windows
with Shader Model 6.0. Build on Windows to embed the compiled shaders. DXC is only needed at build time.
`ColliderAlgorithm.Murmur64` also requires 64-bit integer shader operations. Adapter indices use DXGI high-performance
order, skipping software adapters and devices without D3D12. Use a separate instance per concurrent search.

```csharp
using CommonFury.Hashing;

using var collider = new HashCollider(ColliderAlgorithm.Joaat);
var query = new HashQuery
{
    Targets = [Jenkins.Hash("panel_blue_07")],
    Mask = "panel_?w_?d?d",
    Dictionaries = [["red", "blue"]],
    MaxLength = 16
};
await foreach (var match in collider.SearchAsync(query, cancellationToken))
    Console.WriteLine($"{match.Hash:X8}  {match.Name}");
```

- Supply one list of complete names without a mask to scan a catalog. A mask can reuse one dictionary for
  all `?w` positions or take one list per position. Use `?l`, `?u`, `?d`, `?h`, `?a`, `?1` or `??` for lowercase,
  uppercase, digits, lowercase hex, identifier characters, a custom ASCII alphabet or a literal question mark.
- With neither a mask nor a dictionary, the search enumerates the alphabet, one more character at a time. Limits count
  UTF-8 bytes of the whole name, including prefix and suffix. `MaxResults` caps distinct matches across all targets.
  Large searches can be expensive. Pass a cancellation token and optionally an `IProgress<HashProgress>` for
  per-mask or per-batch updates. Searches stop at a batch boundary or between results.
- `Prefixes` and `Suffixes` are alternatives that every batch tries together, so none waits for another to finish.
  Include `""` to also try names without one.
- Set `PatternRounds` with one list of related examples to try learned prefixes, suffixes and adjacent numbers.
  Later rounds extend only matches with one spelling so far. `PatternBudget` bounds generation per round.
- Names are literal UTF-8 with ASCII A-Z folded for JOAAT or invariant lowercase for Murmur64, unless
  `CaseSensitive` is set. Unlike `Jenkins.Hash`, the collider preserves slashes and quotes. The CPU verifies
  each returned candidate. A matching name may be an alias. Searches never modify the supplied lists or `HashResolver`.

## Audio decoder

`CommonFury.Miniaudio` adds `MiniaudioDecoder`, an `IAudioDecoder` for WAV, FLAC, MP3 and Ogg Vorbis backed by a native
miniaudio build (`commonfury_audio.dll`, 385 KB on win-x64). The core audio APIs stay fully managed. On Windows x64 the
project builds the DLL with CMake and the Visual Studio C++ tools; see
[CommonFury.Miniaudio/native/THIRD_PARTY.md](CommonFury.Miniaudio/native/THIRD_PARTY.md) for sources, licenses and other
platforms.

## Build and test

Use the stable .NET 11 SDK (11.0.101 or later in the 11.0 series). The solution targets `net11.0` with C# 15.
Building the core project requires only the SDK. The full solution includes the optional Miniaudio adapter,
which needs the Visual Studio 2022 C++ tools and CMake on Windows x64.

```
dotnet build CommonFury.slnx
dotnet test --solution CommonFury.slnx
```

Projects that build CommonFury from source under a pinned .NET 10 SDK still target `net10.0`.
On .NET 11, `RawDeflate` uses `DeflateDecoder` to read spans directly and locate the end of the compressed data.
Both builds enforce the same output limits and Adler-32 trailer checks.

## License

Dual-licensed under the [MIT License](LICENSE-MIT) or the [Unlicense](UNLICENSE), at your option.
