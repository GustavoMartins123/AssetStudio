# AssetStudio.Fuzzing

Continuous, structure-aware fuzzing harness for the AssetStudio parsers, TypeTrees and containers
(`AssetStudio`, `AssetStudioUtility`, `AssetStudio.Scripting`, plus compiled shader translator sources `AssetStudio.Avalonia/Services/SpirV/*.cs` and `AssetStudio.Avalonia/Services/Dxil/**/*.cs`).

The project is **not** part of `AssetStudio.sln`. It has its own `packages.lock.json`, so solution-wide
locked restores are unaffected.

```bash
# native texture decoder (optional; enables the native BCn/ETC/ASTC/Crunch decode paths)
cmake -S Texture2DDecoderNative -B Texture2DDecoderNative/build -DCMAKE_BUILD_TYPE=Release
cmake --build Texture2DDecoderNative/build --parallel

dotnet restore tools/AssetStudio.Fuzzing --locked-mode
dotnet build   tools/AssetStudio.Fuzzing -c Release
```

## Targets

| Target | What it exercises |
|---|---|
| `containers` | UnityFS v6/v7/v8 (None/LZ4/LZ4HC/LZMA/Zstd blocks, blocks-info at start/end, padding), UnityWeb/UnityRaw v2–v4, `UnityWebData1.0`, gzip/brotli wrappers, nested bundles, split/appended bundles, lazy + serialized-files-only decode paths, `.asmod` mod packages (inspection, manifest, apply simulation), Addressables JSON/binary catalogs, raw LZMA-alone. |
| `serialized-file` | SerializedFile formats 5–23, little- and big-endian, header/metadata/type table/object table (incl. the bulk fast path and big IDs), externals, script types, reference types, `ObjectReader`, per-class object construction and deep processing. |
| `typetrees` | Embedded TypeTrees (legacy recursive, blob, format-23 `tthm`), deep/multi-root/level-jumping trees, `TypeTreeHelper` read/dump/try-read/skip, `ManagedReferencesRegistry`, schema diff, script reconstruction, JSON schema round-trip, external `.tpk` (None/LZ4/Brotli) and JSON schemas applied to stripped objects. |
| `assets` | `ASF1` envelope (class id + Unity version + platform + payload) driving Texture2D (+ native/managed decoders), Mesh, AudioClip, Shader, Sprite, Material, AnimationClip, VideoClip, Font… plus raw decoders: FSB5/audio, SMOL-V, SPIR-V, IL2CPP `global-metadata.dat`, TextAsset binary detection (RIFF/OggS/…), FMOD banks. |
| `compute-shader` | `CSFZ` envelope (profile index + mode flags + payload) exercising `ComputeShaderInspector` across serialized formats `22`, `23`, `26`, `28`, legacy Unity 5.x/2018/2019.4/2020 and 6000.0 layouts, TypeTree fallback, `ComputeShaderExporter`, `SerializedComputeShaderPreview`, and WebGPU GWCS/WGSL, DXBC, DXIL, SPIR-V, SMOL-V, GLSL, and Metal MSL disassembly paths. |
| `dxil-sm6` | DXIL Shader Model `6.0–6.6` container parser, LLVM 3.7 bitcode reader, program/reflection analysis, and SPIR-V translator (`DefaultVulkan11` and SM 6.6 bindless profiles). |
| `external-middleware` | CRIWARE HCA (cipher + decoder), CPK (+ CRILAYLA + XOR UTF), and USM (inspect + cipher + demux); FMOD Bank/FSB5 (plain + XOR encrypted); and Wwise WEM, Opus, and XMA2 parsers and bounded decoders. |
| `archive-security` | `SafePathGuard`, `ModPatchPackage` (`.asmod`), ZIP/APK/OBB/AAB container readers (`ArchiveContainerReader`, `ZipStoredEntryIndex`), Addressables v1 JSON / v2 binary catalogs, and `BundleExtractor` path containment against path traversal, symlinks/reparse points, zip-slip, mixed slashes, drive letters, UNC/device paths, NUL/control bytes, reserved device names, and zip-bomb compression ratios. |

Inputs for `containers`, `serialized-file` and `typetrees` are raw files exactly as they appear on disk.
`assets` uses an 8-byte envelope: `"ASF1" | u16 LE class id | u8 platform index | u8 version length | version | payload`
(class ids `0xFF01..0xFF06` select the raw decoders).

## Campaigns

```bash
F="dotnet run --project tools/AssetStudio.Fuzzing -c Release --no-build --"

$F --target all --seconds 600 --seed 0x1234 --artifacts fuzz-artifacts --max-memory-mb 2048
$F --target typetrees,assets --seconds 120 --corpus tools/AssetStudio.Fuzzing/Corpus --grow-corpus my-corpus
$F --target all --iterations 20000 --seconds 0 --seed 0x5EED0001     # deterministic (CI smoke)
```

* **Supervisor (default)** – the campaign runs in a child worker with `DOTNET_GCHeapHardLimit = --max-memory-mb`.
  The worker records the in-flight input before every execution, so stack overflows, fail-fast, native faults and
  RSS blowups are captured as reproducers and the worker is restarted with a derived seed until the budget is spent.
  `--in-process` runs the loop directly (faster startup, but a stack overflow takes the process down).
* **Mutators** – bit/byte/arith/interesting 8/16/32/64-bit values (LE/BE), length/count boundary flips (detects
  plausible length/offset fields), endianness flips, chunk delete/insert/duplicate/overwrite, nested depth bombs,
  dictionary tokens, splicing, truncation, stacked havoc; header-preserving by default (`ProtectedPrefix`).
  12% of iterations use the targets' structure-aware generators (random formats, endianness, TypeTrees, bundles).
* **Feedback** – each execution returns a behavioural trace (which parsers/branches/exception sites it reached);
  inputs producing a new trace join the in-memory corpus (and `--grow-corpus` on disk).
* **Oracles** – an iteration is a *finding* when it throws anything other than the controlled malformed-input types accepted by `ExceptionPolicy.IsControlled` (`InvalidDataException`, `IOException` incl. `EndOfStreamException`, `FormatException`, `NotSupportedException`, `CryptographicException`, `UnauthorizedAccessException`, exact `ArgumentException` excluding subclasses such as `ArgumentOutOfRangeException`/`ArgumentNullException`, `JsonException`, `MemoryPressureException`, `OverflowException` strictly from `AssetStudio.BinaryReaderExtensions`/`AssetStudio.EndianSpanReader` `"Invalid array length"` guards, and `OperationCanceledException`), runs out of memory, exceeds `--timeout-ms` (watchdog), allocates more than `max(--alloc-budget-mb, 4096 × input length)`, or kills the worker.
* **Artifacts** – deduplicated by exception type + top AssetStudio frames: `artifacts/<target>/<kind>-<bucket>.bin`,
  a `.json` sidecar (stack, seed, iteration, mutation) and an automatically minimized `.min.bin`.
  `summary.json` / `summary.md` describe the campaign (executions, throughput, behaviours, findings).
* **Determinism** – the same `--seed` (and `--iterations`) replays the identical sequence of inputs.

Exit codes: `0` no findings · `1` findings · `2` usage error · `70` internal error.

## Replay, minimize, single execution

```bash
$F --replay fuzz-artifacts                         # every reproducer (target inferred from folder / sidecar)
$F --replay tools/AssetStudio.Fuzzing/Corpus      # the seed corpus must parse or reject cleanly
$F --replay tools/AssetStudio.Fuzzing/Regressions # fixed bugs must stay fixed
$F --minimize fuzz-artifacts/assets/crash-abc123.bin --target assets
$F --exec containers some.bundle                   # AFL/libFuzzer style: crash => non-zero exit
cat input | $F --exec typetrees -
```

## External coverage-guided fuzzers

* Corpus layout: `Corpus/<target>/*.bin`, dictionaries in `Corpus/dictionaries/<target>.dict` (libFuzzer/AFL format).
* `--exec <target> [file|-]` gives AFL (`afl-fuzz … -- AssetStudio.Fuzzing --exec containers @@`) and libFuzzer fork
  mode a process entrypoint with the standard crash contract.
* `FuzzEntryPoints.Containers/SerializedFile/TypeTrees/Assets/ComputeShader/DxilSm6/ExternalMiddleware/ArchiveSecurity(ReadOnlySpan<byte>)` follow the libFuzzer
  `void(ReadOnlySpan<byte>)` contract for in-process drivers.
* SharpFuzz/libFuzzer: build with `-p:EnableSharpFuzz=true` (needs a network restore; not part of the locked CI build),
  instrument with `sharpfuzz AssetStudio.dll AssetStudioUtility.dll`, then
  `libfuzzer-dotnet --target_path=AssetStudio.Fuzzing --target_arg="--sharpfuzz containers" -dict=Corpus/dictionaries/containers.dict Corpus/containers`.

## Corpus

`--generate-corpus tools/AssetStudio.Fuzzing/Corpus` rebuilds the seeds from the structure-aware builders plus small
slices of `AssetStudio.Tests/Fixtures/Unity` (real bundles ≤ 96 KiB, SerializedFiles with/without TypeTrees, and one
object payload per class per Unity version). `Regressions/<target>/` holds the reproducers of fixed bugs; they are
replayed in CI and covered by `AssetStudio.Tests/ContinuousFuzzingRegressionTests.cs`.

## CI

`.github/workflows/fuzzing.yml`: deterministic smoke + corpus/regression replay + regression tests on push/PR,
a nightly time-boxed campaign across all targets, and `workflow_dispatch` with target/duration/seed/memory inputs.
Reproducers and the summary are uploaded as artifacts when a run fails.
