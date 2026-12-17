# AssetStudio.CLI

`AssetStudio.CLI` reads the same Unity files as the GUI, without a window. Use it to inventory a game folder, look at one asset, or export many assets from a script.

> **Availability:** `AssetStudio.CLI` is packaged in GitHub Releases as self-contained archives for Windows x64 (`AssetStudio.CLI-win-x64-<version>.zip`) and Linux x64 (`AssetStudio.CLI-linux-x64-<version>.tar.gz`), plus framework-dependent .NET 10 archives for macOS (`osx-arm64`, `osx-x64`), Linux ARM64 (`linux-arm64`), and Windows ARM64 (`win-arm64`) starting in `v0.21.1`. You can also build it from source (see below).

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
mkdir -p out/cli/x64 && cp Texture2DDecoderNative/build/libTexture2DDecoderNative.so out/cli/x64/
```

On Windows, use `-p:RuntimeIdentifier=win-x64` and copy `Texture2DDecoderNative/bin/x64/Release/Texture2DDecoderNative.dll` into `out/cli/x64/`.

## Commands

The read commands accept a file or folder. The editing command takes a single file. Quote paths that contain spaces.

| Command | What it does |
| --- | --- |
| `scan <path> [--format text\|json\|jsonl\|csv]` | Lists the files AssetStudio recognizes: bundles, serialized files, resource files, encrypted files. Nothing is decompressed. |
| `list <path> [--type <ClassID>] [--filter <text>] [--format text\|json\|jsonl\|csv]` | Lists the assets inside the files. `--type` takes a class name or number (`Texture2D`, `28`). `--filter` matches part of the asset name, container path or serialized file name, ignoring case. |
| `inspect <path> --path-id <id> [--file <serialized file name>] [--format text\|json]` | Shows one asset: source file, container path, byte range, Unity version and its TypeTree dump. |
| `export <path> --output <dir> [options]` | Converts and writes assets (see below). |
| `export-object <path> <mode> --file <sf> --path-id <id> --output <dir>` | GUI-parity single/hierarchy object export: `mipmaps`, `exr`, `tiff`, `atlas`, `raw`, `dump`, `scene-glb`, `merge-glb`, `split-glb`, `prefab`, `unitypackage` (from `v0.21.1`). |
| `extract-bundle <bundle> --output <dir>` | Decompresses and extracts raw bundle entries to disk (from `v0.21.1`). |
| `export-live2d <path> --output <dir> [--report <json>]` | Discovers and exports complete Live2D Cubism 3/4/5 models (`.moc3`, `.model3.json`, textures, motions, expressions, physics) with diagnostics (from `v0.21.0`). |
| `edit-text <input> <path-id> <replacement-file> <new-output-directory> [--entry <serialized-entry>]` | Creates a verified edited standalone file or UnityFS bundle (uncompressed, LZ4, or LZ4HC; re-encrypted automatically when matched by a reversible `DecryptionProfile`) and an exact `.bak` of its source (`v0.21.0`–`v0.22.0`). |
| `edit-texture <input> <path-id> <image-file> <new-output-directory> [options]` | Creates a verified edited copy replacing a `Texture2D` payload (inline or `.resS`) with optional UnityFS LZ4/LZ4HC repacking and Addressables catalog update (`v0.21.1`). |
| `edit-monobehaviour <input> <path-id> <new-output-directory> --set <fieldPath=value> [options]` | Creates a verified edited copy updating TypeTree-backed `MonoBehaviour` fields (supports embedded or external `--type-tree` schemas; `v0.21.1`–`v0.22.0`). |
| `edit-mesh <input> <path-id> <glb-or-gltf-file> <new-output-directory> [options]` | Reimports an edited `.glb` / `.gltf` into a verified `Mesh` copy preserving Unity coordinates and submeshes (`v0.21.1`). |
| `edit-material <input> <path-id> <new-output-directory> [--patch-json <file> \| --color \| --float \| --int \| --texture \| ...]` | Edits `Material` colors, floats, ints, texture PPtrs, shader, render queue, and keywords into a verified copy (`v0.22.0`). |
| `edit-audio <input> <path-id> <replacement-wav-or-fsb5> <new-output-directory> [options]` | Replaces an `AudioClip` payload from WAV or FSB5 (inline or streamed `.resource`) into a verified copy (`v0.22.0`). |
| `edit-animation <input> <path-id> <replacement-anim-yaml> <new-output-directory> [options]` | Replaces an `AnimationClip` curve set from a Unity `.anim` YAML file into a verified copy (`v0.22.0`). |
| `edit-batch <input> <batch-spec.json> <new-output-directory> [options]` | Applies multiple edits to a verified copy of one bundle or serialized file. A `transform` or `recttransform` operation accepts `localPosition` and `localScale` as three numbers and `localRotation` as a quaternion array in x, y, z, w order. A `gameobject` operation accepts `isActive`, `layer` and `newName`. |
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

### Examples

To change a TextAsset in a standalone player file, supply its numeric PathID,
the file containing the replacement bytes, and a new output directory. For a
UnityFS bundle, also supply the exact directory entry containing the serialized
file.

```text
AssetStudio.CLI edit-text data.assets 42 replacement.txt edited
AssetStudio.CLI edit-text input.bundle 42 replacement.txt edited-bundle --entry CAB-example
```

The command stages a byte-for-byte backup and an edited copy, reopens the
edited data, verifies the replacement and neighboring objects, then moves the
completed directory into place. The destination must be new. Standalone edits
require little-endian player format 22 and standard TextAsset layout. The
128 MiB limit applies to input, output and decompressed data. Bundle input can
use uncompressed or LZ4/LZ4HC blocks in UnityFS versions 6 through 8. Output
uses uncompressed blocks. Use these files independently of Addressables.
Catalog hashes, CRCs, texture payloads and script fields are outside the scope
of this command.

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
HasTypeTree:  True
--- TypeTree Dump ---
...
```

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

In Avalonia, select assets in the asset list and choose **Export ? Export object with options...**. Choose the primary object, mode, additional assets and serialized dependencies. **File ? Extract bundle...** extracts the entries to the chosen directory.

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

### Interface-specific workflows

Use the GUI for full Unity scene project export, C# project export, global search and interactive previews. The CLI provides build comparison through `compare`. Opening an individual file with `list`, `inspect`, `export` or `export-object` follows its external asset and Addressables catalog dependencies. Passing a folder selects that folder's contents.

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

| Code | Meaning |
| --- | --- |
| `0` | Completed cleanly (no asset failures). |
| `1` | Fatal runtime error (missing path, unreadable file) or a batch where all attempted exports failed (`status: "Failed"`). |
| `2` | Invalid arguments: unknown command, option or type, or a missing value. |
| `3` | Partial success: at least one asset exported while one or more failed (`status: "Partial"`). |
| `130` | Cancelled by interrupt (`Ctrl+C` / `SIGINT`, `status: "Cancelled"`). |

### Stream separation (`stdout` vs. `stderr`)

- **Structured output (`--format json`, `jsonl`, `csv`):** `stdout` contains **only** the structured data payload (for `export --format json`, `stdout` emits the `ExportReport` JSON document directly without progress lines).
- **Text output (`--format text`, default):** `export` prints exported paths (`Exported: <path>`) and the final summary (`Export complete: <n> exported, <n> skipped[, <n> failed].`) on `stdout`.
- **Logs and errors (`stderr`):** all warnings, skip reasons, per-asset failures (`Failed: <Type> <PathID> (<name>): <reason>`), and cancellation summaries go strictly to `stderr` so automated pipelines can safely parse `stdout` or `--report <json>`.
