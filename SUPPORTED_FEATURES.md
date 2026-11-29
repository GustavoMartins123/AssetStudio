# Feature Support & Roadmap Status

This document gives a plain-language overview of what **AssetStudio** supports today, where partial limits still exist, and which features are still being studied or planned for future updates.

**Where each feature is available:**

- **v0.21.1**: in the latest published release (includes everything from `v0.21.0` plus all features marked `v0.21.1` below).
- **main**: changes added after `v0.21.1`. Build from source (see the [README](README.md#build)) or wait for the next release.

For per-version evidence see [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md). For what each export format keeps and loses see [`docs/EXPORT_FORMATS.md`](docs/EXPORT_FORMATS.md). For the command-line tool see [`docs/CLI.md`](docs/CLI.md).

---

## Currently Supported

### Opening Projects & Managing Large Folders
- **Unity versions** (v0.20.1: 3.4 – 6000.5; v0.21.0–v0.21.1: 7000.0.0a22 & Tuanjie 1.0–1.11.2+): Reads standard asset files and AssetBundles, from both Mono and IL2CPP builds. Unity 6000.5 builds made with extracted TypeTrees (`ContentBuildFlags.ExtractTypeTree`) are read together with their TypeTree data archive when it is opened with the bundles. Unity 7 (`7000.0.0a22`) shared type trees, v9 bundle block offsets, typed assets, DXBC shader disassembly (Windows), dynamic font material previews, and scripting API support (`v0.21.1`) are supported alongside Tuanjie (`2022.3.*t*` / 1.0–1.11.2+) detection, binary layout parsing, ACL animation clip decoding, and Virtual Geometry cluster decoding (`v0.21.1`).
- **Project Manager** (v0.20.0, improved in v0.20.1): Save folders as named projects with remembered settings, icons, fast incremental reopen caches, cache observability, and automatic cache recovery, without modifying or copying the original files.
- **Safe / Lazy Mode** (v0.20.0, block-on-demand streaming in v0.21.1): Opens very large folders in lightweight batches with SQLite scene hierarchy and 3D layout caches (`v0.21.1`) and block-on-demand UnityFS decompression (`UnityFsBlockStream`), so memory use stays low and bundles are streamed ephemerally instead of retained in RAM.
- **Automatic dependency lookup** (v0.20.0): Resolves linked textures, materials, and models across folders using the configured **Project Root** and Unity Addressables catalogs (`catalog.json` / `catalog.bin`).
- **More containers** (v0.20.1): Zstd-compressed bundles, several bundles concatenated in one file, and Unity files read directly from inside `.apk` / `.obb` / `.zip` packages.
- **Decryption profiles & modular variant adapters** (v0.20.0, extended through v0.21.1): Supports user-supplied keys and generic stream decryption profiles (including non-16-byte-aligned stream-cipher bundles in `v0.21.1`), automatic algorithm detection, AES-CTR / ChaCha20 / Rijndael-CBC / header-mask profiles, key capture from a running game on Windows and Linux (with launcher-restart handling and saved project executable reuse in `v0.21.1`), and an isolated modular `IGameVariantAdapter` registry & GUI selector (standard plaintext Unity files bypass adapters automatically, and user secrets are scrubbed from diagnostics).

### Browsing, Inspection & Navigation
- **Asset List & Asset Classes** (v0.20.0): Fast search, sorting, type filters, and class overview.
- **Scene Hierarchy & GameObject Inspector** (v0.20.0, lazy loading in v0.20.1): Browse object trees and click any object to inspect its position, rotation, scale, active state, and attached components. Clickable links jump straight to related meshes, materials, scripts, or assets.
- **MonoBehaviour / ScriptableObject Viewer** (v0.20.0): Inspect script data in a searchable tree view or raw JSON view, with clickable links on asset references.
- **Script Code Viewer, Assembly Explorer & Ghidra Export** (v0.20.1): Open the **Script** tab, click **View C#** on a MonoBehaviour, or select a `MonoScript` to view C# code inside AssetStudio. For Mono builds, the code is real C# decompiled from `Managed/` assemblies. For IL2CPP builds, AssetStudio shows class definitions, field offsets and method addresses read from `dump.cs`, `script.json`, `DummyDll/`, or directly from `global-metadata.dat` + `GameAssembly.dll` (metadata v24–v31, v39 for Unity 6000.3, v107 for Unity 6000.5). IL2CPP method bodies are native code and are not recovered. You can export a symbol table and a ready-to-run Python script for **Ghidra**.
- **References Tab & Navigation History** (v0.20.0): See what uses an asset and what it depends on, and step back or forward through visited assets (`Alt+Left` / `Alt+Right` or header buttons).
- **Global Search** (v0.20.1): Search the whole project index by name, path, PathID, GUID, type, or file, with regular expressions. It can also search inside `TextAsset` contents, up to 500 TextAssets of at most 2 MiB each per search. It does not search MonoBehaviour fields.
- **Build Comparison** (v0.20.1): Compare two builds or updates and list added, removed, modified, and moved files and assets. By default, assets are matched by name, type, size and container, and assets whose metadata is equal are reported as "content not verified". Turn on **Verify content** to compare the real bytes, including the texture, audio, mesh and video data stored in `.resS` / `.resource` files. Export the result as JSON, CSV or Markdown.
- **Animator Graph** (v0.20.1): View the states and transitions of `AnimatorController` assets.
- **Light & Dark Theme** (v0.20.0): Shared interface theme that adapts across cards, inspectors, overlays, and media controls.

### Previews & Playback
- **Images, Sprites & Fonts** (v0.20.0; mipmap selector & `Texture2DArray` preview in v0.20.1): Texture preview with red/green/blue/alpha channel toggles, mipmap level selector, cropped sprites, standard fonts, bitmap font atlases, and TextMeshPro font atlases.
- **3D Models, Full Scenes, Avatars & Animations** (v0.20.0; full-scene memory-less GPU-instanced PBR preview with Hi-Z occlusion culling in v0.21.1): Interactive 3D preview with textures, wireframe/solid modes, skeleton bones and X-ray overlay, multi-part assembly (**Full Object** toggle), material color tinting, synchronized **Play / Pause / Stop / Replay** controls with a frame scrubber, plus **Full-Scene 3D Preview** directly from Scene Hierarchy with 6-DoF WASD/QE free-fly camera, frustum + CPU Hi-Z occlusion culling, full Material Variant PBR shading, and ephemeral block-on-demand bundle streaming.
- **Interactive Live2D Preview** (v0.21.1): Real-time Live2D Cubism 3/4/5 preview inside the GUI with mouse gaze tracking, pan/zoom, and parameter/expression controls.
- **2D Sprite Animations** (v0.20.0): Animated playback with frame scrubbing and pause/stop controls.
- **Audio & Video** (v0.20.0): Built-in audio and video playback with **Play / Pause / Stop**, loop toggle, volume slider, synchronized timers, and seeking.
- **Text & Embedded Media** (v0.20.0): Plain text viewing plus automatic detection and preview of common image, audio, video, and font files stored inside text assets.
- **Shader & Material Preview** (v0.20.0, fallback mode badges in v0.20.1): Visual Direct3D 11 preview on Windows for many classic Built-in Unity shaders and effects, with explicit indicators showing whether `D3D11 Shader`, `PBR Approximation`, `Basic Fallback`, or `ShaderLab Text` mode is active.

### Exporting
- **3D Models & Animations** (v0.20.0): Export to **glTF Binary (`.glb`, default)**, **glTF Separate (`.gltf`)**, **FBX (`.fbx`)**, **OBJ (`.obj`)**, and Unity `.anim` files, including direct export from the 3D preview and **Batch Export Animations**.
- **Full Scene Export to `.glb`** (v0.20.1): Export an entire Unity scene (`levelN` or scene bundle) or a selected GameObject subtree as one `.glb` / `.gltf` file. The full Transform hierarchy is kept, repeated meshes are reused through glTF instancing, and per-material conversion diagnostics are recorded.
- **Unity Project, Prefab & `.unitypackage` Export** (v0.20.1): Rebuild scenes and prefabs as Unity YAML files with deterministic `.meta` GUIDs, exporting all scene/prefab/terrain meshes as binary `.fbx` via the shared `ModelConverter` pipeline (preserving multi-submeshes, UVs, blend shapes, and 1:1 `SkinnedMeshRenderer` bone/bindpose alignment), colliders (with optional auxiliary `.obj` meshes), LOD groups, script-spawn attachments, and full streaming `MonoBehaviour` YAML without silent truncation. Validated by automated roundtrip import tests in Unity Editor `6000.3.18f1` (`UnityEditorRoundtripTests`).
- **C# Project Export** (v0.20.1): Export scripts as a `.sln` / `.csproj` project with assembly selection. Mono builds give decompiled code; IL2CPP builds give stubs with fields, offsets and method addresses.
- **Images & Sprites** (v0.20.0; `webp`, HDR, mipmaps, `Texture2DArray` slices & atlas metadata in v0.20.1; Nintendo Switch block-linear deswizzling in v0.21.0): Export to `png`, `tga`, `jpeg`, `bmp`, and `webp`, plus HDR textures to OpenEXR / TIFF, all mipmap levels, sprite atlas metadata, and Nintendo Switch (`BuildTarget.Switch`) block-linear texture deswizzling with explicit diagnostics for unknown layouts.
- **Live2D Cubism Models** (v0.21.0, GUI & CLI): Export complete Live2D Cubism 3/4/5 models (`.moc3`, `.model3.json`, PNG textures, `.motion3.json`, `.exp3.json`, `.physics3.json`, and optional pose/display-info/userdata files) with structured missing-component and version diagnostics (`Export → Export Live2D Models...` or `AssetStudio.CLI export-live2d`).
- **Verified Asset Copy Editor, UnityFS LZ4/LZ4HC Repacking & Addressables Catalog Updates** (v0.21.0; extended to Texture2D, MonoBehaviour & Mesh GLB reimport in v0.21.1): Create a verified edited copy (plus exact `.bak` backup) of a standalone format-22 serialized file or UnityFS v6–8 bundle (uncompressed, LZ4, or LZ4HC) with replaced `TextAsset`, `Texture2D`, `MonoBehaviour` JSON fields, or reimported `.glb` / `.gltf` `Mesh` payloads and automatic Addressables catalog CRC/size updates without modifying the original file.
- **Scripting V1 API** (v0.21.0; Unity 7000.0 support in v0.21.1): Versioned headless library contract (`AssetStudio.Scripting`) for programmatic inspection, format adapters, and pipeline automation without GUI state.
- **Audio & Video** (v0.20.0): Export audio to `wav`, `ogg`, or the original format (`mp3`, `m4a`, `fsb`, ...), including FSB5 Vorbis decoding, and export video clips directly.
- **Other Assets** (v0.20.0): Export fonts (`ttf`/`otf`), shaders, text files, MonoBehaviour JSON, raw binary data, text dumps, and XML.
- **Bundle Extraction** (v0.20.0; shared CLI `extract-bundle` in v0.21.1): Decompress and extract files from AssetBundles to disk.
- **Command-line tool** (v0.20.1, extended in v0.21.0 and v0.21.1): `AssetStudio.CLI` scans, lists, inspects, captures keys (`capture-keys`), identifies its build revision (`--version`), exports assets (including `Cubemap`, `Material`, `Avatar`, `AnimatorController`, `AnimatorOverrideController`, `export-live2d`, `extract-bundle`, and GUI-parity `export-object` modes for `mipmaps`, `exr`, `tiff`, `atlas`, `raw`, `dump`, `scene-glb`, `merge-glb`, `split-glb`, `prefab`, and `unitypackage`), and performs verified copy edits (`edit-text`, `edit-texture`, `edit-monobehaviour`, `edit-mesh`), with structured JSON export reports (`--report <path>`). Released for Windows/Linux x64 plus portable macOS x64/ARM64 and Linux/Windows ARM64 packages (`v0.21.1`). See [`docs/CLI.md`](docs/CLI.md).

---

## Partial Support or Known Limits (Still Being Improved)

- **Shader & Material Visual Preview**: Classic Built-in shaders render visually via Direct3D 11 on Windows, while URP, HDRP, Shader Graph, and custom materials use a cross-platform OpenGL Cook-Torrance GGX PBR approximation with explicit mode indicators; heavily customized shaders fall back to basic shading or ShaderLab text view.
- **Unity 7000.x & Tuanjie**: Unity `7000.0.0a22` and Tuanjie `1.0–1.11.2` (`2022.3.62t19`) are validated against committed real Editor fixtures (`v0.21.0–v0.21.1`), including Tuanjie ACL clip and Virtual Geometry cluster decoding (`v0.21.1`). Encrypted Tuanjie/UnityCN bundles still require a user-supplied key/adapter, and future Unity 7 alpha serialization changes may require updates.
- **Nintendo Switch Textures**: Standard Tegra X1 block-linear formats (RGBA32, BGRA32, RGBA64/Half/Float, BC1–BC7, ASTC 4x4–12x12) and mip chains are deswizzled and validated; unknown/custom platform blobs fail cleanly with diagnostics instead of outputting corrupted images.
- **Missing External Files**: When a model, texture, or scene depends on optional or missing bundles that are not in the folder, only the files actually on disk can be previewed or exported.
- **Protected or Third-Party Formats**: Files using undocumented encryption without a user profile or variant adapter are not opened. Audio/video stored in external middleware banks (FMOD `.bank`, Wwise, CRIWARE) is not extracted.
- **Stripped Script Metadata**: Viewing fields inside custom `MonoBehaviour` assets works automatically when TypeTrees are present. When they are stripped, the game's assemblies (or dummy assemblies for IL2CPP projects) are still required.
- **Unity Project Export** (v0.20.1): Custom/URP/HDRP shaders fall back to Built-in `Standard` with albedo/normal texture aliasing (custom HLSL/ShaderGraph logic is not translated), and `Terrain` is converted to a mesh `.fbx` + baked splatmap rather than a native `.asset` heightmap. If optional safety limits are configured on `MonoBehaviour` YAML serialization, `ExportManifest.json` marks `status: "Partial"` and lists every truncated field in `truncationDiagnostics`.
- **Platforms**: Windows x64 and Linux x64 GUI + CLI are released, and verified framework-dependent CLI packages for macOS x64/ARM64 and Windows/Linux ARM64 are included directly in GitHub Releases (`v0.21.1`). Native GUI builds for macOS/ARM64 and Windows x86 remain unverified (see [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md#where-assetstudio-runs)).

---

## Under Study & Planned (Not Available Yet)

1. **Modding Phase 2/3 & broader asset editing**: `Material` property/texture-PPtr editing, `AudioClip` / `AnimationClip` replacement, non-destructive mod patch/override packages, and external `.tpk` / JSON TypeTree schema loading.
2. **Additional platforms & validation**: native macOS / ARM64 GUI packaging, real Editor fixtures for older Unity lines (`2019.4`–`6000.0`), and real-game regression corpus expansion.
