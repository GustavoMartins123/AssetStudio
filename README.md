# AssetStudio

AssetStudio is a cross-platform (Windows x64, Linux x64, and macOS x64/ARM64) desktop and command-line tool for exploring, inspecting, and exporting Unity assets and AssetBundles — featuring a persistent SQLite project index, lazy/low-memory loading, semantic asset references and global search, integrated 3D/shader/media previews, glTF/GLB/FBX/Unity export, and a headless CLI for batch automation.

- **Downloads:** prebuilt self-contained packages are published on [GitHub Releases](https://github.com/GustavoMartins123/AssetStudio/releases) (Windows x64 `.zip`; Linux x64 `.AppImage`, `.deb`, `.tar.gz`; macOS `osx-arm64` / `osx-x64` GUI `.app.tar.gz` and portable `.tar.gz`; plus `AssetStudio.CLI` archives for Windows/Linux x64 and portable macOS/ARM64 targets with `SHA256SUMS.txt`).
- See the [v0.27.0 release notes](docs/release-notes/v0.27.0.md) for changes since v0.26.1 and the [feature guide](SUPPORTED_FEATURES.md) for supported features and known limits.

### Documentation

* [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md): Unity versions, asset families, build variants, and platform support matrix with evidence levels.
* [`docs/EXPORT_FORMATS.md`](docs/EXPORT_FORMATS.md): what each export format preserves, approximates, or drops, plus verification steps and report contracts.
* [`docs/CLI.md`](docs/CLI.md): headless `AssetStudio.CLI` commands, export options, JSON and performance regression reports, stream separation, and exit codes.
* [`docs/PROJECTS_AND_CACHE.md`](docs/PROJECTS_AND_CACHE.md): installation layouts, native dependencies (`Texture2DDecoderNative`, FFmpeg), Project Root vs. caches, storage/temp configuration, environment variables, recovery, and troubleshooting.
* [`docs/DECRYPTION_AND_FORMATS.md`](docs/DECRYPTION_AND_FORMATS.md): declarative decryption profile format, supported cipher modes, diagnostic categories, and out-of-scope middleware banks.
* [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md): codebase layer map, shared GUI/CLI pipelines, memory/VRAM/cache/concurrency architecture, performance diagnostics, and lifecycle/disposal contracts.
* [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md): reproducible synthetic, large-scale, and endurance benchmark methodology, reproduction conditions, and runners.
* [`CONTRIBUTING.md`](CONTRIBUTING.md): build setup, test policy, Pure-MVVM rules, and release checklist.

## Attribution and maintenance note

This project is based on [Perfare/AssetStudio](https://github.com/Perfare/AssetStudio), originally created and maintained by Perfare. The original repository was archived by its owner on January 21, 2023 and remains the upstream source and credit for AssetStudio.

This fork is an independent community maintenance effort. It is not an official continuation by Perfare, and it does not claim ownership of the original project.

**None of the repo, the tool, nor the repo owner is affiliated with, or sponsored or authorized by, Unity Technologies or its affiliates.**

## Features

* Supported Unity versions:
  * 3.4 – 6000.7 (`6000.7.1f1`, format 26, `tthm` v33, UnityFS v9), Unity `7000.0.0a22` (format 28, SharedTypeTrees, UnityFS v9), and Tuanjie 1.0–1.11.2+ (`2022.3.*t*`, including ACL clips and Virtual Geometry decoding), plus built-in IL2CPP metadata reading (`v24–v112`, including `6000.7` and `7000.0`) and external TypeTree schema loading (`.tpk` and per-version JSON) for stripped builds. See [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md) for what is verified per version.
* Supported asset types:
  * **Texture2D & Texture2DArray / Cubemap**: convert to `png`, `tga`, `jpeg`, `bmp`, `webp`, and HDR EXR/TIFF, with preview, mipmap selector, color channel toggles, Nintendo Switch block-linear deswizzling, and verified copy editing + bundle repacking (`None`, `LZMA`, `LZ4`, `LZ4HC`, `Zstd`).
  * **Sprite & SpriteAtlas**: crop `Texture2D` / `SpriteAtlas` to `png`, `tga`, `jpeg`, `bmp`, `webp`, with atlas JSON metadata export.
  * **Live2D Cubism 3/4/5**: interactive GUI preview (gaze, pan/zoom, expression & parameter sliders) and full model export (`.moc3`, `.model3.json`, PNG textures, `.motion3.json`, `.exp3.json`, `.physics3.json`) from both GUI and CLI (`export-live2d`).
  * **AudioClip**: export to `wav`, `ogg`, `mp3`, `m4a`, `fsb` (including FSB5 Vorbis decoding), audio playback preview, and verified WAV/FSB5 copy replacement (inline or streamed `.resource`).
  * **Font**: export `ttf`, `otf`; preview embedded fonts, dynamic font materials, bitmap font atlases, and TextMeshPro font atlases.
  * **Mesh, Avatar, Animator, Prefab & AnimationClip**: export to `glb`, `gltf`, `fbx`, `obj`, and Unity `.anim` / `.meta`; unified 3D OpenGL PBR preview across single meshes, multi-part model groups, `PrefabInstance`/`GameObject` hierarchies, skinned `Avatar`/`AnimationClip` models, and full scenes (memory-less GPU-instanced PBR with normal/mask/emission/double-sided/toon shading, real scene lights, diagnostic display modes including cross-platform GLES/Desktop wireframe, Hi-Z occlusion culling, click-to-select picking, direct `Export Selected`, live Transform/visibility editing, and persistent 3D state across right-panel tab switches); skeleton overlay, synchronized animation playback with frame scrubber, batch animation export, verified `.glb` / `.gltf` reimport into `Mesh` copies with live preview, and verified Unity `.anim` YAML replacement into `AnimationClip` copies.
  * **TextAsset**: text viewer plus detection, preview, export for common embedded video/audio/image/font/binary formats, and verified copy editing across legacy and modern serialized formats (`2, 3, 5..23, 26, 28`, little-endian and big-endian) and containers (`UnityFS v6–v9`, `UnityWeb`/`UnityRaw`, `.splitN`) with `None`/`LZMA`/`LZ4`/`LZ4HC`/`Zstd` repacking & Addressables catalog updates (GUI & CLI).
  * **Shader, ComputeShader & Material**: previews support compiled Built-in, URP (including Deferred GBuffer/ForwardOnly routing and Volume post-FX), and HDRP passes on Direct3D 11, DXBC-to-GLSL on OpenGL, and native SPIR-V/DXIL SM 6.x translation on Vulkan. `ComputeShader` (ClassID 72) inspection, managed DXBC/SPIR-V/WGSL disassembly, and `.compute` reconstruction cover Unity `2017.4–7000.0` (including `6000.7` format 26, `7000.0` format 28, and WebGPU). The docked **Live Material Editor** provides before/after previews, external texture thumbnails, PNG/JPG replacement and editing of colors, floats, integers, shader state and keywords. Edits can be written to verified copies or staged in the Batch Queue.
  * **Graphics settings**: choose a renderer, verify it with a test image, and inspect the shader path. The new Windows **Direct3D 12** preview is experimental and requires explicit selection. It is not ready for general use.
  * **External Audio/Video/Archive Middleware**: pure-C# streaming discovery, inspection, preview, and extraction for **FMOD Studio** (`.bank`/`.fsb`, with user-supplied XOR key profiles), **Wwise** (`.bnk`/`.wem`, including direct PCM16 WAV decoding for Opus and XMA/XMA2), and **CRIWARE** (`.acb`/`.awb`/`.hca` with user-supplied Type 1/56 + subKey profiles, `.cpk` CRILAYLA/XOR archives, and `.usm` Sofdec video/audio demux), linked to Unity `MonoBehaviour`/scene references across GUI and CLI.
  * **Unity Scene & Project Reconstruction**: GUI and CLI (`export-scene`) export single and additive multi-scenes (`EditorBuildSettings.asset`), Prefab Variants with overrides, converted-mesh or native `TerrainData` (heightmaps, holes, trees, details, neighbor tile linking), `PlayableDirector`/`TimelineAsset` tracks, UI Canvas/TMP, ParticleSystems, and `.unitypackage` archives, verified with Unity Editor roundtrip checks (`2022.3`–`6000.7`).
  * **MovieTexture & VideoClip**: video playback preview and export.
  * **MonoBehaviour, Transform & GameObject**: searchable tree and JSON viewer with clickable asset links, Scene Hierarchy GameObject component inspector, docked **MonoBehaviour Field Editor** and **Scene 3D Transform & Visibility Editor** (Position/Rotation/Scale/Active/Layer with live 3D feedback and interactive X/Y/Z viewport gizmos for Move, Rotate, and Scale), and export to `json` or Unity YAML/prefabs/packages.
* Safe Modding Workflow (`v0.22.0`–`v0.27.0`):
  * Scene 3D keeps edits visible as you select other objects. Undo or redo individual changes and send pending edits to the Batch Queue together.
  * **Legacy & Modern Format Editing**: edits standalone `.assets`, `UnityFS v6–v9`, `UnityWeb`/`UnityRaw` (v1–v4 & v6), and `.splitN` archives across SerializedFile formats `2, 3, 5..21` and `22, 23, 26, 28` (little-endian and big-endian), preserving original container signature, format version, and codec (`None`, `LZMA`, `LZ4`, `LZ4HC`, or native `.NET 11` `Zstd`) by default without silent upgrades.
  * **11-Dimension Capability Diagnostics & Semantic Diffs**: centralized pre-write capability probing (`tx-probe`, `inspect`, Workbench, and Modding Hub) reports support levels, allowed output codecs, and fail-closed refusal reasons before touching disk; Build Comparison (GUI and CLI `compare`/`diff`) classifies changes into `Modified`, `Relocated`, `Repacked`, `Unchanged`, `CompressionOnly`, and `MetadataOnly`.
  * **GUI Batch Queue & Modding Hub** (`Modding → Modding Hub & History...`, `Ctrl+Shift+M`): docked side-panel editors with live before/after viewport preview for `Material`, `Texture2D`, `Mesh` (including skinned/blendshape `.glb`/`.gltf` reimport), `MonoBehaviour` (including verified `[SerializeReference]` registry editing via `ManagedReferenceEditor`), and `Transform`/`GameObject`, an **Add to Batch Queue** workflow across all editors to stage multiple edits into one single repack/re-encryption pass or generate `.asmod` packages directly, plus centralized history tracking with live on-disk SHA-256 verification, conflict detection, backup import, and 1-click restore to original files.
  * **Multi-Asset Batch Editing & Reversible Re-encryption**: patch multiple assets (including `Transform` and `GameObject` visibility/layer) across the same bundle or multi-part `.splitN` archive (including transactional shrink) in a single repack pass (`BatchAssetEditor` / GUI Batch Queue / CLI `edit-batch`), and seamlessly edit & re-encrypt encrypted bundles matched by a reversible `DecryptionProfile` with full read-back verification.
* Cross-Platform Support (Windows, Linux & macOS):
  * **AssetStudio.Avalonia**
  * Pure-MVVM Avalonia UI frontend on .NET 11 (`net11.0`, C# 15, Runtime Async) with Light/Dark theme, `en-US`/`pt-BR` localization, multi-tab workspace contexts with Scene 3D/hierarchy persistence and background suspension, per-project activity layouts, Task Center, crash recovery, configurable keyboard shortcuts, Project Manager, Scene Hierarchy search & GameObject inspector, Asset List sorting & filters, Asset Classes explorer, Preview / Dump / References tabs with Back/Forward navigation, Modding Hub & visual editors, Log Viewer, and saved settings.

## Requirements

* **AssetStudio.Avalonia** (Windows / Linux)
  * [.NET 11 Runtime](https://dotnet.microsoft.com/download/dotnet/11.0) (only required for framework-dependent builds; default publish scripts and releases produce self-contained builds)
  * Tested on Windows (x64) and Ubuntu 24.04 LTS (x64)

## Usage

### Load Assets/AssetBundles

Use **File → Load file** or **File → Load folder**.

When AssetStudio loads AssetBundles directly in memory, large projects can use a significant amount of RAM. For large folders, use **Safe/Lazy Mode** from the Project Manager, or use **File → Extract file** / **File → Extract folder** to decompress AssetBundles to disk first.

### Project Root

Use **Options → Set project root...** to choose the root folder used for dependency lookup.

The project root is different from the loaded file or folder:

* **Loaded file/folder** is the subset of assets you want to inspect or export.
* **Project root** is an optional wider search root used when resolving external dependencies, such as streamed texture or mesh data referenced by loaded assets.

For example, you can load only `path/to/MyProject/Assets/scene_objects`, while setting the project root to `path/to/MyProject`. AssetStudio will load only the selected folder, but can still search the project root when exported models need external texture or mesh resources.

### Project Manager

AssetStudio.Avalonia starts in the **Project Manager** window, and you can return to it at any time using the **← Projects** button. A project is a profile for a game or Unity folder that stores the project name/icon, project root, last load/export paths, per-project settings, and scan statistics. It does not copy or modify the original game files.

Project Manager data is stored in the user local application data folder:

```text
%LOCALAPPDATA%\AssetStudio\ProjectManager\projects.db
%LOCALAPPDATA%\AssetStudio\ProjectManager\Icons\
```

On Linux this maps to:

```text
~/.local/share/AssetStudio/ProjectManager/projects.db
~/.local/share/AssetStudio/ProjectManager/Icons/
```

Opening a project sets its project root and starts background indexing. If the selected root is large, AssetStudio scans the folder first and may offer **Safe/Lazy Mode**. A project is considered risky when it has at least 1,000 Unity bundles, or when the estimated decompressed load size exceeds available RAM.

Safe/Lazy Mode indexes files in batches and keeps lightweight entries in the project index instead of holding every bundle in memory. When an asset is previewed or exported later, AssetStudio reloads only the files needed for that asset.

There are two project-related caches:

* **Index cache**: stored per project folder in SQLite (with `-wal`/`-shm` and paired `.idx` mmap sidecars) at:

```text
%LOCALAPPDATA%\AssetStudio\IndexCache\project_index_<folderKey>.db
~/.local/share/AssetStudio/IndexCache/project_index_<folderKey>.db
```

  Stores the indexed asset list and asset relationships (materials, textures, model groups, animation targets, and references) keyed by folder path and folder signature so repeat opens skip full re-indexing.

* **Decompressed cache**: stored per project folder under:

```text
%LOCALAPPDATA%\AssetStudio\DecompressedCache\<folder-hash>\
~/.local/share/AssetStudio/DecompressedCache/<folder-hash>/
```

  Stores decompressed bundle block data on disk as `.blocks` files when lazy or low-memory loading is active, so unchanged bundles do not need to be decompressed again.

Translated shaders and pipeline caches are also stored under `ShaderCache` (in the primary cache root or `ASSETSTUDIO_SHADER_CACHE_DIR`). Cache location, multi-volume temp spillover directories, and disk cache budgets can be configured with `ASSETSTUDIO_CACHE_DIR`, `ASSETSTUDIO_TEMP_DIRS`, and `ASSETSTUDIO_DISK_CACHE_BUDGET_MB`; see [`docs/PROJECTS_AND_CACHE.md`](docs/PROJECTS_AND_CACHE.md).

Deleting a project from Project Manager removes only AssetStudio's project entry, saved settings, copied icons, index cache, and decompressed cache folder for that project root. The original game or Unity project folder is not deleted.

### Preview, Dump & References

* The right panel provides **Preview**, **Dump**, and **References** tabs.
* In **3D Preview** (`Mesh`, `Avatar`, `AnimationClip`), *Model Controls* lets you toggle mesh visibility, textures, bones, X-ray bones, full multi-part object vs single mesh, vertex density, material tint, and **Export Model...** directly from the preview.
* The **References** tab lists assets that use the selected asset and assets it depends on, with click-to-jump navigation.

### Extract/Decompress AssetBundles

Use **File → Extract file** or **File → Extract folder**.

### Export Assets

Use the **Export** menu.

### Export Model

Choose the model format (**glTF Binary (`.glb`)** by default, **glTF Separate (`.gltf`)**, or **FBX**) and options under **Options → Export options...**.

* Export from **Scene Hierarchy** using the **Model** menu.
* Export an `Animator` or model group from **Asset List** using the **Export** menu.
* Export the active 3D preview target directly using **Export Model...** in *Model Controls*.

#### With AnimationClip

* Select a model in **Scene Hierarchy**, then select an `AnimationClip` in **Asset List** and use **Model → Export selected objects with AnimationClip**.
* Or select an `Animator` and an `AnimationClip` in **Asset List** and use **Export → Export Animator with selected AnimationClip**.
* Or preview an `AnimationClip` and use **Export Model...** in *Model Controls*.

### Export MonoBehaviour

When you select an asset of the `MonoBehaviour` type for the first time, AssetStudio asks for the assembly directory, such as the `Managed` folder.

#### For IL2CPP

AssetStudio includes a built-in IL2CPP metadata reader and C# stub exporter supporting metadata `v24–v112` (including Unity `6000.3`, `6000.5`, `6000.7`, and `7000.0`) directly from `global-metadata.dat` + `GameAssembly.dll` / `libil2cpp.so`. You can also supply pre-generated dummy DLLs (for example from [Il2CppDumper by Perfare](https://github.com/Perfare/Il2CppDumper)) when prompted for the assembly directory.

### Command line

`AssetStudio.CLI` (included in releases from `v0.20.1` onward) scans, lists, inspects, captures keys, and exports assets without the GUI:

```bash
AssetStudio.CLI list "path/to/My Project/App_Data" --type Texture2D --format csv
AssetStudio.CLI export "path/to/My Project/App_Data" --output out --type all --report out/report.json
```

See [`docs/CLI.md`](docs/CLI.md) for every command, export type, option and exit code.

### Limitations

* Games using undocumented encrypted `.assets` headers, proprietary anti-tamper containers, or modified engine formats without TypeTrees require a matching user-supplied decryption profile, plugin, or external TypeTree schema.
* Encrypted third-party middleware banks/archives (CRIWARE HCA/CPK/USM and FMOD `.bank`/`.fsb`) require user-supplied key profiles (`--key-profile` / `--key` / `--hca-subkey` / `--fmod-key`); proprietary or unrecognized keys/codecs fail closed cleanly without guessing.
* What each export format keeps and loses is listed in [`docs/EXPORT_FORMATS.md`](docs/EXPORT_FORMATS.md).

## Build

* Windows: .NET 11.0 SDK (`net11.0`, C# 15, Runtime Async) and Visual Studio 2022 or newer (with C++ desktop workload for the native texture decoder)
* Linux: .NET 11.0 SDK (`net11.0`), CMake, and GCC/G++

### One-command Windows publish

Use the publish script to build the managed GUI, build the native DLLs, and copy the native dependencies into the runtime folder expected by AssetStudio. The default publish is self-contained, so the target machine does not need the .NET SDK or runtime installed.

```powershell
.\scripts\publish-windows.ps1 -Configuration Release -Platform x64
```

Output folder:

```text
AssetStudio.Avalonia\bin\Release\net11.0\win-x64\publish\AssetStudio.Avalonia.exe
```

Run the executable from inside `publish` (not from `AssetStudio.Avalonia\bin\Release\net11.0\win-x64`, which does not receive native dependencies).

Use `-SelfContained $false` for a framework-dependent build, `-SkipNative` to skip building the native texture decoder, and `-OutputDir <path>` for a custom output folder.

### One-command Linux publish

Use the publish script to build the native C++ decoder library, publish the Avalonia GUI application, and bundle `libTexture2DDecoderNative.so` into the target publish folder. The default publish is self-contained.

```bash
./scripts/publish-linux.sh -c Release
```

Output folder:

```text
AssetStudio.Avalonia/bin/Release/net11.0/linux-x64/publish/AssetStudio.Avalonia
```

Use `--self-contained false` for a framework-dependent Linux build, or `./scripts/package-linux.sh` to create `.AppImage` and `.deb` packages.

## Native Dependencies

Compressed texture conversion depends on the native texture decoder library. Audio and video previewing in the Avalonia UI use FFmpeg.

### Windows Layout

```text
AssetStudio.Avalonia.exe
x64\Texture2DDecoderNative.dll
```

### Linux Layout

```text
AssetStudio.Avalonia
x64/libTexture2DDecoderNative.so
x64/ffmpeg/
```

## Open source libraries used

See [`NOTICE.md`](NOTICE.md) for third-party license notices.

### Texture2DDecoder
* [Ishotihadus/mikunyan](https://github.com/Ishotihadus/mikunyan)
* [BinomialLLC/crunch](https://github.com/BinomialLLC/crunch)
* [Unity-Technologies/crunch](https://github.com/Unity-Technologies/crunch/tree/unity)
