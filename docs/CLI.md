# AssetStudio.CLI

`AssetStudio.CLI` reads the same Unity files as the GUI, without a window. Use it to inventory a game folder, look at one asset, or export many assets from a script.

> **Availability:** `AssetStudio.CLI` is packaged in GitHub Releases as self-contained archives for Windows x64 (`AssetStudio.CLI-win-x64-<version>.zip`) and Linux x64 (`AssetStudio.CLI-linux-x64-<version>.tar.gz`), plus framework-dependent .NET 11 archives for macOS (`osx-arm64`, `osx-x64`), Linux ARM64 (`linux-arm64`), and Windows ARM64 (`win-arm64`) starting in `v0.21.1`. You can also build it from source (see below).

## Getting the CLI

### From a release package

Unpack the archive and run `AssetStudio.CLI` (Linux) or `AssetStudio.CLI.exe` (Windows). The package is self-contained, so no .NET runtime is needed. Keep the `x64/` folder next to the executable: it holds the native texture decoder (`Texture2DDecoderNative.dll` or `libTexture2DDecoderNative.so`). Without it, compressed textures can't be converted.

### From source

Build the native texture decoder first (see [Build](../README.md#build) in the README). The CLI build copies it into `x64/` automatically when it exists. Then use either of these:

```bash
dotnet run --project AssetStudio.CLI -c Release -- --help
```

```bash
dotnet publish AssetStudio.CLI/AssetStudio.CLI.csproj -c Release -p:RuntimeIdentifier=linux-x64 --self-contained true -o out/cli
```

Once `Texture2DDecoderNative` is built beforehand, `dotnet publish` copies the matching native decoder automatically with no manual copy step needed: `libTexture2DDecoderNative.so` into `out/cli/x64/` (and `out/cli/`) for `linux-x64`, `Texture2DDecoderNative.dll` into `out/cli/x64/` for `win-x64` (or `out/cli/x86/` for `win-x86`), and `libTexture2DDecoderNative.dylib` into `out/cli/arm64/` or `out/cli/x64/` (and `out/cli/`) for `osx-arm64` / `osx-x64`.

## Commands

The read commands accept a file or folder. The editing command takes a single file. Quote paths that contain spaces.

| Command | What it does |
| --- | --- |
| `scan <path> [--format text\|json\|jsonl\|ndjson\|csv] [--json]` | Lists the files AssetStudio recognizes: bundles, serialized files, resource files, encrypted files. Nothing is decompressed. |
| `list <path> [--type <ClassID>] [--filter <text>] [--file <name or source path>] [--path-id <id>] [--exportable] [--format text\|json\|jsonl\|ndjson\|csv] [--json]` | Lists the assets inside the files. `--type` takes a class name or number (`Texture2D`, `28`). `--filter` matches part of the asset name, container path or serialized file name, ignoring case. `--exportable` restricts output to exportable types; `--json` is shorthand for `--format json`. |
| `inspect <path> --path-id <id> [--file <name or source path>] [--format text\|json] [--json]` | Shows one asset: source file, container path, byte range, Unity version, `serializedFormatVersion` (`FormatVer`), `endianness`, `editCapability` (`supportLevel`, `canWrite`, `reason`), and its TypeTree dump. |
| `export <path> --output <dir> [options]` | Converts and writes assets (see below). |
| `export-scene <input> --output <dir-or-file> [options]` | Unified headless scene, prefab, additive multi-scene, Prefab Variant, UI Canvas, ParticleSystem, `PlayableDirector`/`TimelineAsset`, native/mesh `Terrain`, `.glb`/`.gltf`/`.fbx`/`.unity`/`.prefab`/`.unitypackage` exporter (`--mode`, `--additive-scene`, `--terrain-mode mesh\|native`, `--render-pipeline builtin\|auto\|urp\|hdrp`, `--script-recovery-mode`, `--no-timelines`, `--no-prefab-variants`, `--verify-unity-editor`, `--format text\|json`). |
| `unity-roundtrip <unity-project-dir> [options]` | Verifies an exported Unity project via Unity Editor batchmode or offline integrity audit (`--unity-editor-exe`, `--report`, `--require-editor`, `--format text\|json`). |
| `batch-export <path> --output <dir> [options]` | Deterministic, checksum-resumable batch exporter with shared GUI/CLI v2 presets, path templates, `SpriteAtlas` metadata, GLB/glTF/FBX validation, and USDA/USDZ capability assessment (`--preset`, `--layout`, `--resume`, `--assess-usd`, `--format text\|json`). |
| `export-object <path> <mode> --file <sf> --path-id <id> --output <dir>` | GUI-parity single/hierarchy object export: `mipmaps`, `exr`, `tiff`, `atlas`, `raw`, `dump`, `scene-glb`, `merge-glb`, `split-glb`, `prefab`, `unitypackage`. |
| `extract-bundle <bundle> --output <dir>` | Decompresses and extracts raw bundle entries to disk. |
| `export-live2d <path> --output <dir> [--report <json>]` | Discovers and exports complete Live2D Cubism 3/4/5 models (`.moc3`, `.model3.json`, textures, motions, expressions, physics) with diagnostics. |
| `compute inspect <input> [--name <filter>] [--platform <renderer>] [--kernel <name>] [--disasm] [--format text\|json\|ndjson]` | Inspects compiled Unity `ComputeShader` (ClassID 72) assets across Unity `2017.4–7000.0` (incl. `6000.7` format 26, `7000.0` format 28, and WebGPU): variants, kernels, thread groups, keywords, resource bindings, and optional managed DXBC/SPIR-V/WGSL disassembly. |
| `compute export <input> --output <dir> [--name <filter>] [--platform <renderer>] [--disasm] [--meta] [--format text\|json\|ndjson]` | Reconstructs `.compute` source files (with optional `.compute.meta` and `.disasm.txt` disassembly). |
| `addressables-inspect <catalog.json\|catalog.bin> [--format text\|json]` | Inspects Addressables v1 (`catalog.json`) or v2 binary (`catalog.bin`) catalogs, listing entries, bundle locations, keys, and dependencies. |
| `addressables-verify <catalog.json\|catalog.bin> [--hash <file.hash>] [--format text\|json]` | Verifies Addressables v1/v2 catalog structure and sidecar or explicit `.hash` digest integrity. |
| `addressables-update <catalog.json\|catalog.bin> <modified-bundle> -o <out-catalog> [options]` | Atomically updates bundle CRC32, size, optional MD5 hash (`--update-bundle-hash`), and sidecar `.hash` (`--create-hash`, `--no-sidecar-hash`, `--no-backup`, `--overwrite`) in v1 or v2 catalogs with read-back verification. |
| `middleware-modules [--format text\|json]` | Lists registered pure-C# external middleware modules (`criware-audio`, `external-auxiliary`, `external-video`, `fmod-audio`, `wwise-audio`), supported extensions, and capabilities. |
| `middleware-scan <dir> [--no-recursive] [--probe-unknown] [key options] [--format text\|json\|jsonl\|ndjson]` | Scans a folder for FMOD (`.bank`/`.fsb`), Wwise (`.bnk`/`.wem`), CRIWARE (`.acb`/`.awb`/`.hca`/`.cpk`/`.usm`), and external auxiliary/video files. |
| `middleware-inspect <file> [key options] [--format text\|json]` | Inspects a middleware bank, `.cpk` archive, or `.usm` video container, printing streams, cues/events, Unity project associations, metadata, and diagnostics. |
| `middleware-export <file-or-dir> -o <dir> [--stream <id>] [--raw] [--decode-audio] [key options] [--no-metadata] [--no-recursive] [--format text\|json]` | Exports decoded WAV/OGG audio, raw payloads, CRIWARE `.cpk` archive entries (with CRILAYLA/XOR support and path confinement), or elementary streams. `--decode-audio` decodes Wwise Opus (`0x3039`/`0x3040`/`0x3041`), Wwise XMA/XMA2 (`0x0165`/`0x0166`), and USM `@SFA` audio directly to PCM16 WAV. |
| `middleware-demux <file> -o <dir> [--track <id>] [--decode-audio] [key options] [--no-metadata] [--format text\|json\|ndjson]` | Demuxes elementary video, audio, subtitle, and alpha tracks from CRIWARE Sofdec (`.usm`) containers (with optional encrypted HCA `@SFA` audio decoding to PCM16 WAV). |
| `deps \| impact \| snapshot \| compare\|diff` | Structured dependency graph analysis, change impact analysis, build snapshots, and baseline-vs-target build comparison (`--format summary\|json\|jsonl\|ndjson\|csv`), with semantic diff filtering via `compare\|diff --change-kind modified\|relocated\|repacked\|compression-only\|metadata-only\|unchanged` (plus `added`, `removed`, `renamed`, `moved`, `repackaged`). |
| `plugins <list\|inspect\|verify\|conformance\|enable\|disable\|run\|invoke>` | Manages, verifies, and runs `AssetStudio.Sdk` extensions (in-process or isolated out-of-process worker). |
| `profiles <list\|inspect\|validate\|test>` | Lists, inspects, validates, and tests declarative `DecryptionProfile` JSON files against target files. |
| `recipe <validate\|run> <recipe.json> [options]` | Validates and runs multi-step headless automation recipes with dry-run and resume manifests. |
| `tx-probe \| tx-repack \| tx-edit-field \| tx-edit-transform \| tx-verify \| tx-recover` | Structured 11-dimension container capability probing (`tx-probe <file> [--format text\|json]`), journaled transactional editing (`--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd`), independent round-trip verification (`tx-verify`), and WAL crash recovery (`tx-recover`). |
| `diagnostics-report [--input <logFile>] --output <outFile> [--format json\|text] [--project-root <dir>] [--include-local-paths] [--include-perf] [--stdout]` | Generates redacted diagnostic reports for troubleshooting and bug triage, optionally embedding an aggregated performance snapshot (`--include-perf`). |
| `perf-report [--output <outFile>] [--format json\|text] [--compare <baseline.json>] [--current <current.json>] [--stdout]` | Captures a sanitized performance regression report or compares two reports (`--current` requires `--compare`; format defaults to `json`, or `text` for `.txt`/`.log` output paths). |
| `edit-text <input> [<path-id> \| --path-id <id> \| --name <text-asset-name>] <replacement-file> <new-output-directory> [--entry <serialized-entry>] [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [--catalog <catalog.json\|catalog.bin>] [--bundle-name <name>]` | Writes a verified TextAsset copy and an exact `.bak` of the source across legacy and modern serialized files, `UnityFS v6–v9`, `UnityWeb`/`UnityRaw`, and `.splitN`. `--name` resolves by exact or stem match; `--entry` is auto-resolved when unique. Preserves source codec by default (`preserve`). Reversible decryption profiles support streaming re-encryption. |
| `edit-texture <input> <path-id> <image-file> <new-output-directory> [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [options]` | Creates a verified edited copy replacing a `Texture2D` payload (inline or `.resS`) with source-preserving or explicit bundle repacking and Addressables catalog update (`v0.21.1`). |
| `edit-monobehaviour <input> <path-id> <new-output-directory> --set <fieldPath=value> [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [options]` | Creates a verified edited copy updating TypeTree-backed `MonoBehaviour` fields (supports embedded or external `--type-tree` schemas; `v0.21.1`–`v0.22.0`). |
| `edit-mesh <input> <path-id> <glb-or-gltf-file> <new-output-directory> [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [options]` | Reimports an edited `.glb` / `.gltf` into a verified `Mesh` copy preserving Unity coordinates, versioned vertex layouts (`3.5`–`7000.0`), and submeshes (`v0.21.1`). |
| `edit-material <input> <path-id> <new-output-directory> [--patch-json <file> \| --color \| --float \| --int \| --texture \| ...] [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd]` | Edits `Material` colors, floats, ints, texture PPtrs, shader, render queue, and versioned keywords into a verified copy (`v0.22.0`). |
| `edit-audio <input> <path-id> <replacement-wav-or-fsb5> <new-output-directory> [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [options]` | Replaces an `AudioClip` payload from WAV or FSB5 (inline or streamed `.resource` / legacy `.resS`) into a verified copy (`v0.22.0`). |
| `edit-animation <input> <path-id> <replacement-anim-yaml> <new-output-directory> [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [options]` | Replaces an `AnimationClip` curve set from a Unity `.anim` YAML file into a verified copy (`v0.22.0`). |
| `edit-batch <input> <batch-spec.json> <new-output-directory> [--compression preserve\|none\|lzma\|lz4\|lz4hc\|zstd] [options]` | Applies multiple edits to a verified copy of one bundle or serialized file. A `transform` or `recttransform` operation accepts `localPosition` and `localScale` as three numbers and `localRotation` as a quaternion array in x, y, z, w order. A `gameobject` operation accepts `isActive`, `layer` and `newName`. |
| `update-catalog <catalog> <edited-bundle> <new-output-directory>` | Updates Addressables `catalog.json` / `catalog.bin` CRC and bundle size entries for an edited bundle copy (`v0.21.1`). |
| `mod-pack <original-root> <modified-root> <output.asmod> --id <id> --name <name> [options]` | Packages only changed/added files between original and modified folders into a non-destructive `.asmod` archive with SHA-256 hashes (`v0.22.0`). |
| `mod-validate <package> <target-game-root> [--format text\|json]` | Checks whether a `.asmod` package matches the target game's original SHA-256 hashes before applying (`v0.22.0`). |
| `mod-apply <package> <target-game-root> --backup-dir <dir> [--allow-hash-mismatch]` | Applies a `.asmod` package atomically after creating verified original backups and `restore-manifest.json`, and records the install in `mod-history.json` (`v0.22.0`). |
| `mod-restore <restore-manifest.json> <target-game-root> [--delete-backup]` | Restores original overridden files (SHA-256 verified) and removes mod-added files, updating `mod-history.json` (`v0.22.0`). |
| `mod-conflicts <package1> <package2> [...] [--format text\|json]` | Detects overlapping modified file paths across two or more `.asmod` packages (`v0.22.0`). |
| `mod-history [--verify] [--format text\|json] [--import-backups <dir>]` | Lists tracked asset edits and applied/restored mod packages from `mod-history.json`, with optional live on-disk SHA-256 verification and backup discovery (`v0.22.0`). |
| `capture-keys <game-dir-or-exe> [options]` | Captures runtime decryption keys from a running game on Windows or Linux, probing candidate memory keys and IVs directly against encrypted bundle headers on disk (`v0.22.0`). |
| `update [--check \| --apply] [--status] [--yes] [--prerelease] [--version <tag>] [--repo <owner/name>] [--format text\|json\|ndjson] [--json] [--ndjson]` | Checks GitHub Releases and performs SHA-256-verified, atomic self-updates of portable `AssetStudio.CLI` installations across Windows (`win-x64`, `win-arm64`), Linux (`linux-x64`, `linux-arm64`), and macOS (`osx-arm64`, `osx-x64`). |
| `--type-tree <.tpk\|.json\|dir>` | Global read/inspect/export option loading external TypeTree schemas for stripped Unity files (`v0.22.0`). |
| `--version` | Prints the CLI version and build revision (`release` or `dev+<commit>`). |
| `--help` | Prints the usage. |

### Global options

| Option | Scope | Description |
| --- | --- | --- |
| `--type-tree <.tpk\|.json\|dir>` | Core input commands (`list`, `inspect`, `export`, `export-object`, etc.) | Loads external TypeTree schemas for stripped Unity files. Repeatable. |
| `--profiles <json file\|dir>` | Core input commands | Loads additional `DecryptionProfile` definitions from a JSON file or directory. Repeatable. |
| `--no-local-profiles` | Core input commands | Skips loading profiles and plugins from the user/application folders (override user folder via `ASSETSTUDIO_DATA_DIR`). |
| `--no-decompression-cache` | Core input commands that read bundles | Always decompresses bundles from scratch instead of using the shared disk decompression cache (override folder via `ASSETSTUDIO_DECOMPRESSION_CACHE_DIR`). |
| `--perf-report <json file>` | Any command | Enables detailed performance collection for the duration of the command and writes a sanitized JSON report on completion. May only be specified once; cannot point to an existing directory. |
| `--version` (`-v`) | Standalone | Prints the CLI version and build revision. |
| `--help` (`-h`, `-?`) | Standalone or per-command | Prints top-level or command-specific usage. |

> **Storage, cache, and temp directories:** Paths and budgets such as `ASSETSTUDIO_DATA_DIR`, `ASSETSTUDIO_CACHE_DIR`, `ASSETSTUDIO_DECOMPRESSION_CACHE_DIR`, `ASSETSTUDIO_DISK_CACHE_BUDGET_MB`, `ASSETSTUDIO_TEMP_DIRS`, and `ASSETSTUDIO_TEMP_DIR` are configured via environment variables or `AppSettings` rather than CLI flags. See [`docs/PROJECTS_AND_CACHE.md`](PROJECTS_AND_CACHE.md) for details.

### Examples

To change a TextAsset in a standalone player file or bundle, supply its numeric
PathID (positional or `--path-id <id>`) or its asset name (`--name <name>`), the
replacement file, and a new output directory. When a bundle has multiple
serialized entries, pass `--entry <serialized-entry>` (optional when the target
resolves uniquely).

```text
AssetStudio.CLI edit-text data.assets 42 replacement.txt edited
AssetStudio.CLI edit-text input.bundle --path-id 42 replacement.txt edited-bundle --entry CAB-example
AssetStudio.CLI edit-text input.bundle --name notes replacement.txt edited-by-name --compression preserve
```

The destination must be new. The command stages a byte-for-byte backup and an
edited copy, verifies the replacement and the untouched objects after reopening,
then moves the completed directory into place. The input remains unchanged.
Use `--catalog` for a companion Addressables catalog and `--bundle-name` to
identify its bundle entry.

Specialized editors (`TextAsset`, `Material`, `MonoBehaviour`, `ManagedReference`,
`Transform`/`RectTransform`, `GameObject`, `AnimationClip`, `AudioClip`, `Mesh`,
and `Texture2D`) support both little-endian and big-endian serialized formats
across legacy (`2, 3, 5..21`) and modern (`22, 23, 26`, `28`) builds; big-endian
`Texture2D` pixel replacement allows byte-ordered and block-compressed formats
and fails closed on multi-byte texel formats. All `edit-*` and `tx-*` commands
accept `--compression preserve|none|lzma|lz4|lz4hc|zstd` and default to
`preserve`, keeping the source container's signature, format version, and codec
without silent upgrades (`UnityFS v6–v9` and v6 `UnityWeb`/`UnityRaw` support
all five codecs; `UnityRaw` v1–v4 accepts `none` only; `UnityWeb` v1–v4 accepts
`lzma` only; incompatible requests fail closed). Plain files, bundles, streamed
sidecars (`.resS`/`.resource` via `ExternalResourceStreamPatcher`), transactional
commits (`StagedContainerPatch`), batch operations, and reversible bundle
encryption (`SymmetricBundleEncryptor.TryEncryptStream`) stream end-to-end
through staging files without full-container `byte[]` buffering. Unity stores the
TextAsset byte count as a signed 32-bit integer and the object size as an unsigned
32-bit integer; formats `< 22` and `UnityWeb`/`UnityRaw` v1–v4 enforce checked
32-bit unsigned file/offset limits (`<= 4 GiB - 1`).

To reproduce legacy and modern Editor fixture edits from the repository root,
probe capabilities with `tx-probe`, run `edit-text` with `--name` or `--path-id`,
and compare outputs semantically with `compare`/`diff`:

```text
# Probe container and 11-dimension per-SerializedFile capability matrix (JSON or text)
AssetStudio.CLI tx-probe AssetStudio.Tests/Fixtures/Unity/5.6/fixture/StandaloneWindows64/lzma/fixture --format json
AssetStudio.CLI tx-probe AssetStudio.Tests/Fixtures/Unity/2019.4/player-mono/sharedassets0.assets --format text

# Legacy fixtures (Unity 5.6 UnityFS v6 LZ4/LZMA, 2019.4 UnityFS v7, and standalone sharedassets0.assets)
AssetStudio.CLI edit-text AssetStudio.Tests/Fixtures/Unity/5.6/fixture/StandaloneWindows64/lz4/fixture --name notes replacement.txt edited-56-lz4 --compression preserve
AssetStudio.CLI edit-text AssetStudio.Tests/Fixtures/Unity/5.6/fixture/StandaloneWindows64/lzma/fixture --name notes replacement.txt edited-56-lzma --compression preserve
AssetStudio.CLI edit-text AssetStudio.Tests/Fixtures/Unity/2019.4/fixture/StandaloneWindows64/lz4/fixture --name notes replacement.txt edited-2019 --compression preserve
AssetStudio.CLI edit-text AssetStudio.Tests/Fixtures/Unity/2019.4/player-mono/sharedassets0.assets --name notes replacement.txt edited-2019-standalone

# Modern UnityFS v9 fixtures (Unity 6000.7 format 26 & Unity 7000.0 format 28)
AssetStudio.CLI edit-text AssetStudio.Tests/Fixtures/Unity/6000.7/fixture/StandaloneWindows64/lz4/fixture -3065419377853565065 replacement.txt edited-6000 --entry CAB-5976fa93cd5840156543c9067460ab4e --compression lz4
AssetStudio.CLI edit-text AssetStudio.Tests/Fixtures/Unity/7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture 6303944943797351950 replacement.txt edited-7000 --entry CAB-5976fa93cd5840156543c9067460ab4e --compression lz4hc
AssetStudio.CLI list edited-6000/fixture --json
AssetStudio.CLI list edited-7000/fixture --json

# Semantic comparison filtering real edits vs offset shifts, repacks, codec changes, or metadata changes
AssetStudio.CLI compare --baseline AssetStudio.Tests/Fixtures/Unity/5.6/fixture/StandaloneWindows64/lz4/fixture --target edited-56-lz4/fixture --content-hashes --change-kind modified,relocated --format json
AssetStudio.CLI diff --baseline build-a --target build-b --content-hashes --change-kind modified,relocated,repacked,compression-only,metadata-only,unchanged --format summary
```

`tx-probe --format json` emits the full capability payload: `storageKind`,
`compressionKind`, `supportedOutputCompressions`, `bundleSignature`,
`bundleFormatVersion`, `bundleUnityVersion`, `bundleUnityRevision`,
`isLegacyContainer`, `isMultiLevelLegacyBundle`, `reEncryptProfileId`,
`isWritableContainer`, `canNoOpRepack`, `diagnosticReason`, and
`serializedFiles[]` (each reporting `unityVersion`, `formatVersion`,
`targetPlatform`, `isLittleEndian`, `endianness`, `hasTypeTrees`,
`hasEmbeddedTypeTrees`, `hasExternalOrLearnedSchemas`, `hasExternalResources`,
per-surface support levels, and per-class `classCapabilities[]`).

```text
$ AssetStudio.CLI scan fixture
Root: ...\lz4
Files: 1 | Bytes: 450465 | Bundles: 1 | Serialized: 0 | Resources: 0 | Encrypted: 0 | Other: 0 | Coverage: 100.0%
UnityBundle          450465  ...\lz4\fixture

$ AssetStudio.CLI list fixture --filter tex_rgba --format csv
pathId,type,classId,name,container,sourceFile,byteSize,unityVersion
-8534923478801789395,Texture2D,28,tex_rgba32,assets/fixture/textures/tex_rgba32.png,CAB-5976fa93cd5840156543c9067460ab4e,212,6000.5.10f1

$ AssetStudio.CLI inspect fixture --path-id 6536223139857824099
PathID:       6536223139857824099
Name:         notes
Type:         TextAsset (49)
SourceFile:   CAB-5976fa93cd5840156543c9067460ab4e
Container:    assets/fixture/text/notes.txt
ByteRange:    259744..259820 (76 bytes)
UnityVersion: 6000.5.10f1
FormatVer:    23
Endianness:   LittleEndian
EditSupport:  Supported (...)
HasTypeTree:  True
--- TypeTree Dump ---
...
```

In `--format json`, `inspect` includes `serializedFormatVersion`, `endianness`,
and `editCapability` (`{"supportLevel": ..., "canWrite": ..., "reason": ...}`)
alongside `pathId`, `name`, `type`, `classId`, `sourceFile`, `container`,
`byteStart`, `byteSize`, `unityVersion`, `hasTypeTree`, and `typeTreeDump`.

`--format json` prints one JSON document (`{"count": ..., "assets": [...]}` for `list`). `--format jsonl` prints one JSON object per line. `--format csv` prints a header row and one row per item. The `list` fields are `pathId`, `type`, `classId`, `name`, `container`, `sourceFile`, `byteSize` and `unityVersion`.

## Export

```text
AssetStudio.CLI export <path> --output <dir>
    [--type <type>[,<type>...] | all]
    [--filter <substring>]
    [--file <serialized file name> --path-id <id>]
    [--image-format png|webp|tga|jpeg|bmp]
    [--model-format glb|gltf|fbx]
    [--audio-mode wav|preserve]
    [--assemblies <Managed folder>]
    [--format text|json]
    [--report <json file>]
    [--dry-run]
```

The GUI-parity object exporters accept an exact serialized file and PathID.

```text
AssetStudio.CLI export-object <path> <mipmaps|exr|tiff|atlas|raw|dump|scene-glb|merge-glb|split-glb|prefab|unitypackage>
    --file <serialized file> --path-id <id> --output <directory>
    [--assemblies <Managed folder>] [--root <file> <id>] [--clip <file> <id>]
    [--material <file> <id>] [--texture <file> <id>] [--dependency <serialized file>]
AssetStudio.CLI extract-bundle <bundle> --output <directory>
```

The mipmap, HDR, atlas, raw, dump, scene, prefab and bundle modes call the same core exporters used by the GUI. Scene, prefab and Unity package modes require a selected `GameObject`. For `merge-glb` and `split-glb`, repeat `--root` and `--clip` to include additional roots and animation clips.

All five hierarchy modes accept repeated `--material` and `--texture` pairs. Each output includes the selected assets, even when the hierarchy has no reference to them. Use `--dependency` to add a loaded serialized file to dependency resolution. Supply a folder as the input when the selection spans multiple bundles. The file name is the serialized name shown by `list`.

In Avalonia, select assets in the asset list and choose **Export → Export object with options...**. Choose the primary object, mode, additional assets and serialized dependencies. **File → Extract bundle...** extracts the entries to the chosen directory.

Export defaults to the types shown in the GUI's exportable asset list. Use `--type` to limit the selection or `--type all` to select every supported type. Type names are case-insensitive.

Use `--filter` to match the same names, containers and serialized file names as `list`. To export one object, pass its full serialized file name and signed PathID from `list`, for example `AssetStudio.CLI export fixture --output out --file CAB-5976fa93cd5840156543c9067460ab4e --path-id -7825535138539257437`. Both selectors search all supported types unless narrowed with `--type`. An empty selection or an ambiguous file/PathID pair returns an error.

| Type | Output | Notes |
| --- | --- | --- |
| `Texture2D` | image (`--image-format`, default `png`) and Unity `.meta` | Includes texture importer settings such as normal map detection. |
| `Texture2DArray` | one image per slice, `<name>_slice000.png`, ... | |
| `Cubemap` | one image per face, `<name>_PositiveX.png`, ... | |
| `Sprite` | cropped image and Unity `.meta` | Includes sprite pivot, pixels per unit and borders. |
| `TextAsset` | original bytes with a restored extension | Uses the same extension rules as the GUI. |
| `Mesh` | `.glb` (default), `.gltf`, `.fbx`, or `.obj` | Meshes that share a model hierarchy export together in `--model-format`, with their rig and materials. Standalone meshes export as `.obj`. |
| `Material` | Unity `.mat` | Writes material properties and asset references. |
| `Avatar` | Unity `.asset` | Writes avatar and skeleton data. |
| `AnimatorController` | Unity `.controller` | Writes a controller stub with referenced clip names. |
| `AnimatorOverrideController` | Unity `.overrideController` | Records available controller and clip names as comments. |
| `Animator` | model (`--model-format`, default `glb`) and linked avatar `.asset` | The model uses the GUI's export settings for skins, blend shapes and available animation clips. |
| `AnimationClip` | Unity `.anim` | Bone paths are resolved from the Transforms, Avatars and Meshes found in `<path>`. Point `<path>` at a folder that also holds the model. |
| `AudioClip` | FSB5 decoded as `.wav` by default | `--audio-mode preserve` exports FSB5 Vorbis as `.ogg` without re-encoding and retains other FSB5 clips as `.fsb`. Other supported audio containers retain their original format. Some FSB5 codecs require FFmpeg for WAV export. |
| `Font` | `.ttf` or `.otf` | |
| `Shader` | `.shader` (ShaderLab text) | Named after the shader. |
| `MonoScript` | `.txt` with the assembly, namespace and class | |
| `MonoBehaviour` | `.json` with the serialized fields | Builds without TypeTrees need `--assemblies` pointing to the game's `Managed` folder (or IL2CPP dummy DLLs). Missing TypeTrees are reported as skipped assets. |
| `VideoClip` | the embedded video file (`.mp4`, `.webm`, ...) | |
| `VideoPlayer` | the referenced video file or a `.txt` file containing the configured URL | |
| `MovieTexture` | `.ogv` | |
| `RuntimeAnimatorController` | serialized data in `.dat` | |

These exporters are the same code the GUI export uses (`AssetStudioUtility`): image decoding, sprite cropping, audio decoding, ShaderLab conversion, `.anim` writer, model converter and glTF/FBX writers.

### Output layout

Files go to `<output>/<Type>/<name>.<ext>`. Both the CLI and GUI append the PathID and an asset identity hash to resolve duplicate paths. The CLI replaces files at the resolved paths. Paths are validated against `--output`.

`--dry-run` prints the planned primary paths in text mode without creating asset files. The export counts each primary file once, including each image slice and its associated metadata as one output.

`--report <json file>` writes a structured `ExportReport` JSON file sharing the same schema as GUI exports:

```json
{
  "schemaVersion": 1,
  "operation": "CliExport",
  "status": "Partial",
  "exporterVersion": "0.20.0-dev+4e0dcad",
  "commitHash": "4e0dcad",
  "buildChannel": "dev",
  "exportedCount": 12,
  "skippedCount": 2,
  "failedCount": 1,
  "missingDependencies": [
    "Managed assemblies (--assemblies <Managed folder>)"
  ],
  "diagnostics": [
    {
      "severity": "Warning",
      "outcome": "Skipped",
      "code": "MissingAssembly",
      "assetName": "PlayerConfig",
      "assetType": "MonoBehaviour",
      "pathId": 1024,
      "message": "Skipped MonoBehaviour 1024: no TypeTree in the file (pass --assemblies <Managed folder>)."
    }
  ]
}
```

### Scene reconstruction, ComputeShader, Addressables & Middleware examples

```text
# Export a Unity scene with additive chunks, native Terrain, Prefab Variants, and Timelines
AssetStudio.CLI export-scene level0 --mode unity-project --native-terrain \
    --additive-scene level1 --render-pipeline auto --output out/unity-project --json

# Inspect Unity 6000.7/7000.0 ComputeShader kernels and resource bindings as JSON
AssetStudio.CLI compute inspect fixture --format json

# Verify and atomically update an Addressables v1/v2 catalog and its sidecar .hash
AssetStudio.CLI addressables-verify catalog.bin --format json
AssetStudio.CLI addressables-update catalog.bin edited.bundle -o out/catalog.bin --update-bundle-hash --json

# Inspect and export encrypted CRIWARE (.acb/.awb/.hca/.cpk/.usm), FMOD (.bank/.fsb), or Wwise (.bnk/.wem)
AssetStudio.CLI middleware-inspect sound.acb --key-profile keys.json --format json
AssetStudio.CLI middleware-export sound.bnk -o out/audio --decode-audio --format json
AssetStudio.CLI middleware-demux movie.usm -o out/video --decode-audio --key 0x0123456789ABCDEF --hca-subkey 0x1234
```

Key options shared by `middleware-scan`, `middleware-inspect`, `middleware-export`, and `middleware-demux`:

- `--key-profile <path.json>`: JSON profile file declaring scoped or global `criwareHcaKeys` and `fmodFsbKeys` (see [`docs/DECRYPTION_AND_FORMATS.md`](DECRYPTION_AND_FORMATS.md)).
- `--key <u64-or-hex>` and `--hca-subkey <u16-or-hex>`: inline 64-bit CRIWARE HCA/CPK key code and optional 16-bit HCA subKey.
- `--fmod-key <string-or-hex>` and `--fmod-xor-mode <auto|plain|bitreverse>`: inline FMOD FSB5/`.bank` XOR key and cipher mode.

### Interface-specific workflows

Use the GUI for interactive 3D/shader/UI/media previews, visual gallery browsing, live visual material/transform editing, C# project export, and global cross-project search. Both the GUI and CLI share the same `AssetStudioUtility` exporters — including full Unity scene/project reconstruction (`export-scene --mode unity-project`), `ComputeShader` inspection/export, Addressables v1/v2 catalog management, and external middleware inspection/extraction. The CLI additionally exposes build comparison (`compare`/`diff`), dependency/impact analysis (`deps`/`impact`), snapshot verification, transactional recipes, and automated `unity-roundtrip` checks. Opening an individual file with `list`, `inspect`, `export`, or `export-object` follows its external asset and Addressables catalog dependencies. Passing a folder selects that folder's contents.

### Performance diagnostics & regression reports

Detailed performance metric collection is disabled by default (zero-overhead fast path). Enable it per invocation, capture a standalone snapshot, compare two reports, or embed metrics inside a diagnostic bundle:

```text
# Capture a sanitized performance report during any command
AssetStudio.CLI export fixture --output out --perf-report out/perf.json

# Capture a standalone performance snapshot
AssetStudio.CLI perf-report --output out/perf.json

# Compare a baseline report against a current report as plain text on stdout
AssetStudio.CLI perf-report --compare base.json --current head.json --format text --stdout

# Embed an aggregated performance snapshot inside a diagnostic report
AssetStudio.CLI diagnostics-report --output out/diag.json --include-perf
```

Reports are sanitized by default: local paths, usernames, and asset contents are omitted (secrets are always redacted even if `--include-local-paths` is passed to `diagnostics-report`). Zero external telemetry is ever sent.

## Self-update

Packaged portable installations of `AssetStudio.CLI` can check for and apply updates directly from GitHub Releases:

```text
AssetStudio.CLI update [--check | --apply] [--status] [--yes]
    [--prerelease] [--version <tag>] [--repo <owner/name>]
    [--format text|json|ndjson] [--json] [--ndjson]
```

- `--check` queries GitHub Releases without downloading or modifying local files (`exit 0` even when running from a local dev/read-only install, reporting `canSelfUpdate: false` with guidance).
- `--status` inspects the local installation kind, runtime identifier, pending staged update, and last apply status completely offline (zero network calls).
- Running `AssetStudio.CLI update` (or with `--apply` / `--yes`) downloads the matching archive for the current OS and CPU architecture (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`), verifies its SHA-256 digest against `SHA256SUMS.txt`, extracts with strict path confinement, and launches a detached applier script that swaps the directory atomically after the CLI exits and rolls back automatically on failure.
- `--prerelease` includes prerelease tags when resolving the latest release; `--version <tag>` targets a specific tag (downgrades in place are refused); `--repo <owner/name>` overrides the default repository.
- Local development builds (`bin/Debug`, `bin/Release`, or repository source trees) and read-only/macOS App Translocation paths refuse in-place replacement to protect your workspace.
- `--json` emits one structured JSON object (`schemaVersion: 1`) on `stdout`; `--ndjson` streams `progress` records followed by a `summary` record on `stdout`.

## Exit codes and stream separation

`AssetStudio.CLI` defines two exit-code tables depending on the command family. In both cases, interruption via `Ctrl+C` / `SIGINT` (`Console.CancelKeyPress`) or `SIGTERM` (`PosixSignal.SIGTERM`) cancels cooperatively and returns `130`. Note that exit code `3` has different meanings between the two tables.

### Export, editing, and general commands (`CliRunner`)

Used by all commands outside the structured `CliExitCode` group below — including `scan`, `list`, `inspect`, `export`, `batch-export`, `export-scene`, `export-object`, `extract-bundle`, `export-live2d`, `unity-roundtrip`, `compute`, `addressables-*`, `update-catalog`, `middleware-*`, `edit-*`, `mod-*`, `tx-*`, `diagnostics-report`, `perf-report`, `plugins`, `plugin-worker`, `capture-keys`, and `update`:

| Code | Constant | Meaning |
| --- | --- | --- |
| `0` | `ExitSuccess` | Completed cleanly (no asset failures). |
| `1` | `ExitRuntimeError` | Fatal runtime error (missing path, unreadable file) or a batch where all attempted exports failed (`status: "Failed"`). |
| `2` | `ExitInvalidArguments` | Invalid arguments: unknown command, option or type, or a missing value. |
| `3` | `ExitPartialFailure` | Partial success: at least one asset exported while one or more failed (`status: "Partial"`). |
| `130` | `ExitCancelled` | Cancelled by interrupt (`SIGINT` / `SIGTERM`, `status: "Cancelled"`). |

### Structured automation and analysis commands (`CliExitCode`)

Used by `deps`, `impact`, `snapshot`, `compare`/`diff`, `profiles`, and `recipe`:

| Code | Enum value | Meaning |
| --- | --- | --- |
| `0` | `Success` | Completed cleanly. |
| `1` | `RuntimeError` | Runtime error or unrecoverable failure. |
| `2` | `InvalidArguments` | Invalid command-line arguments or options. |
| `3` | `InputNotFound` | Required input file or directory was not found. |
| `4` | `PartialFailure` | Completed with partial failures across inputs or recipe steps. |
| `5` | `OverwriteOrPolicyBlocked` | Refused to overwrite an existing output without `--allow-overwrite` / `--force`, target is an existing directory, or blocked by policy. |
| `130` | `Cancelled` | Cancelled by interrupt (`SIGINT` / `SIGTERM`). |

### Stream separation (`stdout` vs. `stderr`)

- **Structured output (`--format json`, `jsonl`, `csv`):** `stdout` contains **only** the structured data payload (for `export --format json`, `stdout` emits the `ExportReport` JSON document directly without progress lines).
- **Text output (`--format text`, default):** `export` prints exported paths (`Exported: <path>`) and the final summary (`Export complete: <n> exported, <n> skipped[, <n> failed].`) on `stdout`.
- **Logs and errors (`stderr`):** all warnings, skip reasons, per-asset failures (`Failed: <Type> <PathID> (<name>): <reason>`), and cancellation summaries go strictly to `stderr` so automated pipelines can safely parse `stdout` or `--report <json>`.
