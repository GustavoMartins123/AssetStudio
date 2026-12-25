# Projects, Caches, Installation & Troubleshooting

This guide explains how AssetStudio binaries are packaged, where native dependencies belong, how loaded folders differ from Project Root and caches, and how to recover from common operational issues.

## 1. Self-Contained vs. Framework-Dependent Builds

| Package type | .NET 11 Runtime required? | Native libraries included? | When to use |
| --- | --- | --- | --- |
| **Release archive / default publish script** (`self-contained`) | No | Yes (`x64/Texture2DDecoderNative.*`, plus Linux `x64/ffmpeg/`) | Recommended for end users and CI automation (`AssetStudio-*.zip`, `.tar.gz`, `.AppImage`, `.deb`, `AssetStudio.CLI-*`). |
| **Framework-dependent build** (`-SelfContained $false` / `--self-contained false` / `dotnet run`) | Yes (`.NET 11 Desktop/Runtime`) | Must be built and placed in `x64/` next to the executable | Local development and debugging from source. |

Always launch published binaries from the `publish/` folder (or extracted release archive), not from the raw `bin/Release/net11.0/<rid>/` build output folder which may not contain the bundled native libraries.

## 2. Expected Native Dependency Layout

Compressed Unity textures (`DXT`, `BCn`, `ETC2`, `ASTC`, `Crunch`) require `Texture2DDecoderNative`. Audio transcoding and video preview/playback require FFmpeg.

### Windows (`win-x64`)

```text
AssetStudio.Avalonia.exe   (or AssetStudio.CLI.exe)
x64/
  Texture2DDecoderNative.dll
```

### Linux (`linux-x64`)

```text
AssetStudio.Avalonia       (or AssetStudio.CLI)
x64/
  libTexture2DDecoderNative.so
  ffmpeg/
    libavcodec.so.62
    libavformat.so.62
    libavutil.so.60
    libswresample.so.6
    libswscale.so.9
```

### Diagnosing missing native dependencies

- **Compressed textures fail to decode or export (`DecodeFailed`):** confirm `x64/Texture2DDecoderNative.dll` (Windows) or `x64/libTexture2DDecoderNative.so` (Linux) sits directly inside the `x64/` subdirectory next to the executable and matches your CPU architecture (`x64`).
- **Audio/video playback unavailable on Linux:** verify `x64/ffmpeg/libavcodec.so.62` is present in the extracted package or install system FFmpeg shared libraries matching your build.

## 3. Loaded Folder vs. Project Root vs. Cache Directories

AssetStudio keeps three directory roles strictly separate and **never modifies or deletes your source project files**:

| Role | What it is | Modified by AssetStudio? |
| --- | --- | --- |
| **Loaded File / Folder** | The specific file(s) or subfolder you open to inspect or export. | Never (read-only). |
| **Project Root** | Optional parent root (**Options -> Set project root...**) used when resolving external references (`.resS`, `.resource`, shared `.assets`, Addressables catalogs). | Never (read-only). |
| **Project Manager & Caches** | AssetStudio's own local application data storing project profiles, SQLite indexes, mmap sidecars, preview thumbnails, and decompressed bundle blocks. | Yes (managed exclusively inside AssetStudio's data folder). |

### Local application data locations

By default, AssetStudio stores its own data under:

- **Windows:** `%LOCALAPPDATA%\AssetStudio\`
- **Linux:** `~/.local/share/AssetStudio/`

You can override the user data root with `ASSETSTUDIO_DATA_DIR`, and the decompression cache root specifically with `ASSETSTUDIO_DECOMPRESSION_CACHE_DIR`.

Subdirectories inside the AssetStudio data folder:

- `ProjectManager/projects.db` and `ProjectManager/Icons/`: saved project entries, roots, and copied icons.
- `IndexCache/`: per-project SQLite databases (`*.db`, `-wal`, `-shm`) and fast memory-mapped sidecar indexes (`*.idx`), plus cached preview entries.
- `DecompressedCache/<folder-hash>/`: decompressed UnityFS block data cached on disk for lazy/low-memory loading and shared with `AssetStudio.CLI` (disable per CLI call with `--no-decompression-cache`).
- `ShaderCache/`: persistent translated SPIR-V/GLSL artifacts, Vulkan pipeline caches, OpenGL program binaries, and shader reflection metadata (override with `ASSETSTUDIO_SHADER_CACHE_DIR`).
- `Thumbnails/`: persistent thumbnail metadata (`thumbnails.db`) and content-addressed image blobs (`blobs/`).
- `Temp/`: active scratch workspaces guarded by `.active.<pid>.lock` files.
- `DecryptionProfiles/` and `Plugins/Decryption/`: user-supplied decryption profiles and optional stream-transform plugins.
- `.assetstudio-storage-owner.json`: ownership marker written atomically inside AssetStudio-managed cache and temp roots so automatic cleanup never touches unrelated directories.

### Primary cache root & temp spillover routing

`TempStorageRouter` resolves the primary cache root in order: persisted `PrimaryCacheDirectory` -> `ASSETSTUDIO_CACHE_DIR` -> `%LOCALAPPDATA%\AssetStudio` (Windows) or `~/.local/share/AssetStudio` (Linux). Temporary workspaces follow: `ConfiguredTempDirectories` -> `ASSETSTUDIO_TEMP_DIRS` -> `ASSETSTUDIO_TEMP_DIR` -> AppData `Temp` -> OS temp (`AssetStudio/Temp`). When `EnableAutoTempSpillover` is enabled and the active volume runs low on space, `TempStorageRouter` automatically routes new temp workspaces to ready fixed drives sorted by descending free space.

## 4. Cache Policies, Invalidation, Recovery & Safe Cleanup

### Multi-level cache policies
- `CacheCoordinatorRegistry.Default` coordinates 18 cache categories (`Metadata`, `Sqlite`, `Sidecar`, `TypeTree`, `DecompressedBundle`, `MaterializedObject`, `Texture`, `Thumbnail`, `Mesh`, `Geometry`, `Shader`, `Pipeline`, `Animation`, `Audio`, `Video`, `Scene3D`, `Reference`, `Snapshot`).
- `ScanResistantCache` uses two-segment SLRU eviction (25% probation / 75% protected), scoring recency, frequency, entry size, rebuild cost, and priority while skipping pinned entries. When its byte budget is `0`, it remains unbounded unless OS memory pressure requires trimming.
- `SingleFlightCoalescer` prevents cache stampedes on concurrent misses, cancels shared work only when the last waiter cancels, and never poisons the cache on fault.
- Invalidation is tracked granularly by source file, project, and dependency with epoch guards so stale in-flight builds cannot repopulate invalidated entries.

### Automatic invalidation
- Each project index and preview cache is keyed by a deterministic folder signature incorporating file paths, sizes, timestamps, and header fingerprints.
- When a bundle is replaced, modified, or removed, stale index records, `.idx` sidecars, and `PreviewCacheEntries` for changed bundles are invalidated automatically so outdated previews are not served silently.
- Persistent shader and pipeline disk caches invalidate automatically whenever code fingerprints (assembly MVIDs and schema version), driver/hardware UUID, backend, translator version, shader model, entry point, keywords, defines, pipeline/pass/render state, or GPU capabilities/extensions change.

### Automatic recovery from corruption or interrupted indexing
- If an indexing session was interrupted (process crash, power loss, or forced cancellation leaving indexing status as `running`), AssetStudio refuses to serve partial index/preview snapshots and triggers a clean recovery/reindex.
- If a SQLite cache database fails integrity validation (`PRAGMA quick_check`) or an `.idx` sidecar is truncated/corrupted, AssetStudio automatically removes the damaged cache file and rebuilds it cleanly on the next open.
- Disk-full errors (`ENOSPC` / `0x80070070`) and read/permission failures are classified separately from corruption so valid caches are not blindly deleted when storage is temporarily full or locked.

### Safe cache cleanup
- **Clear Current Project Cache** (in GUI), deleting a project in Project Manager, or automatic maintenance via `SafeStorageCleaner` requires a valid `.assetstudio-storage-owner.json` marker (or legacy LocalAppData cache subdirectories), enforces strict canonical path confinement, rejects symlinks/reparse points, and checks active PID liveness before removing files.
- Automatic maintenance removes stale orphan temps (`>= 30 min`), expired checkpoints (`>= 7 d`), and corrupt `.graph.ascg`/`.idx`/`.unreadable.json` sidecars.
- Protected data is never deleted by cleanup: `projects.db*`, `MigrationBackups`, `CorruptSettingsBackups`, `EditTransactions`, `*.bak`, `*.wal.json`, `presets`, `Decryption`, `Updates/backups`, `Updates/apply`, source projects, and export outputs.

## 5. Configuration & Environment Variables

### Persisted `AppSettings`

User settings are stored via `ProjectManagerStore.Shared` (with legacy fallback `avalonia-settings.json`):

| Setting | Default | Notes |
| --- | --- | --- |
| `DiskCacheBudgetBytes` | `0` | `0` leaves disk budgets unset/adaptive. Positive values split automatically across caches: `3/8` decompressed, `3/16` index, `1/8` preview, `1/8` thumbnail, `1/8` shader, and the remaining `1/16` temp. |
| `PrimaryCacheDirectory` | `null` | Overrides the primary cache root (falls back to `ASSETSTUDIO_CACHE_DIR`, then OS LocalAppData). |
| `ConfiguredTempDirectories` | `[]` | Ordered temp workspace roots checked before `ASSETSTUDIO_TEMP_DIRS` / `ASSETSTUDIO_TEMP_DIR`. |
| `UseDiskDecompressionCache` | `true` | Enables disk-backed UnityFS block decompression caching. |
| `EnableAutomaticCacheCleanup` | `true` | Enables safe startup/maintenance cleanup of stale temps, expired checkpoints, and corrupt sidecars. |
| `EnableAutoTempSpillover` | `true` | Enables automatic routing to fixed drives with more free space when primary temp space runs low. |
| `AutoLoadCatalogDependencies` | `true` | Automatically resolves Addressables catalog dependencies when loading. |
| `AutoLoadExternalDependencies` | `true` | Automatically resolves external `.assets` and streamed companion files. |
| `SelectedTheme` | `"Default"` | Active GUI theme name. |
| `PreferredCulture` | `"en-US"` | Active UI culture. |
| `ExportOptions` | `ExportOptionsState` | Default texture, audio, animation, model (`Glb`/FBX), and Unity export settings. |

There are no separate persisted `AppSettings` fields for thread counts, VRAM limits, or always-on performance diagnostics; concurrency overrides use environment variables and detailed diagnostics are opt-in per session or CLI invocation.

### Runtime environment variables

| Group | Variable | Default / Behavior | Notes |
| --- | --- | --- | --- |
| Storage & Cache | `ASSETSTUDIO_DATA_DIR` | `%LOCALAPPDATA%\AssetStudio` / `~/.local/share/AssetStudio` | Overrides the user data root. |
| Storage & Cache | `ASSETSTUDIO_CACHE_DIR` | Unset | Overrides `PrimaryCacheRoot` when `PrimaryCacheDirectory` is unset. |
| Storage & Cache | `ASSETSTUDIO_DECOMPRESSION_CACHE_DIR` | `<PrimaryCacheRoot>/DecompressedCache` | Overrides the disk decompression cache directory in CLI. |
| Storage & Cache | `ASSETSTUDIO_DISK_CACHE_BUDGET_MB` | `0` (falls back to `4 GiB` in `DecompressedBundleCache`) | Positive integer MiB; CLI allocates `3/8` to the decompression cache when `StorageBudgetOptions` is default. |
| Storage & Cache | `ASSETSTUDIO_SHADER_CACHE_DIR` | `<PrimaryCacheRoot>/ShaderCache` | Overrides the persistent shader/pipeline disk cache directory. |
| Storage & Cache | `ASSETSTUDIO_TEMP_DIRS` | Unset | `Path.PathSeparator`-delimited list of preferred temp roots (checked before `ASSETSTUDIO_TEMP_DIR`). |
| Storage & Cache | `ASSETSTUDIO_TEMP_DIR` | Unset | Single preferred temp directory override. |
| Memory | `ASSETSTUDIO_MEMORY_LIMIT_PERCENT` | `90` (clamped `<= 100`) | Percent threshold checked by `AssetMemoryPressure` under real OS pressure. |
| Concurrency | `ASSETSTUDIO_SCAN_THREADS` | `floor(CPU * 0.6)`, min `2` (`1` on 1-CPU), max `16` | Overrides scanner parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_LOAD_THREADS` | `floor(CPU * 0.75)`, min `2` (`1` on 1-CPU), max `16` | Overrides eager container-load parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_LAZY_LOAD_THREADS` | `floor(CPU * 0.75)`, min `2` (`1` on 1-CPU), max `16` | Overrides lazy container-load parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_READ_THREADS` | `floor(CPU * 0.75)`, min `2` (`1` on 1-CPU), max `16` | Overrides eager object-read parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_LAZY_READ_THREADS` | `floor(CPU * 0.75)`, min `2` (`1` on 1-CPU), max `16` | Overrides lazy object-read parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_PROCESS_THREADS` | `floor(CPU * 0.75)`, min `2` (`1` on 1-CPU), max `16` | Overrides reference-linking parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_STRUCTURE_THREADS` | `floor(CPU * 0.4)` (`ProjectAssetItems`) / `ceil(CPU * 0.75)` (`SemanticGraphService`), min `2` (`1` on 1-CPU), max `16` | Overrides asset tree/structure and semantic graph parallelism (unclamped positive integer). |
| Concurrency | `ASSETSTUDIO_EXPORT_THREADS` | `min(16, max(2, CPU))` (`1` on 1-CPU) | Overrides export worker parallelism (clamped to `1..16`). |
| Concurrency | `ASSETSTUDIO_EXTRACT_THREADS` | `min(16, max(2, CPU))` (`1` on 1-CPU) | Overrides bundle extraction parallelism (clamped to `1..16`). |
| Codecs | `ASSETSTUDIO_ZSTD_LIB` | Built-in `ZstandardDecoder` | Optional custom native Zstd library path. |
| Codecs | `ASSETSTUDIO_OODLE_LIB` | Unset | Optional user-supplied native Oodle library path. |
| Graphics & Shaders | `ASSETSTUDIO_SHADER_BACKEND` | Auto | `d3d11`, `vulkan`, `opengl`, `d3d12`, or `metal` (plus short aliases). |
| Graphics & Shaders | `ASSETSTUDIO_VULKAN_SOFTWARE` | `false` | Forces software Vulkan selection when truthy (`1`/`true`/`yes`/`on`). |
| Graphics & Shaders | `ASSETSTUDIO_OPENGL_SOFTWARE` / `LIBGL_ALWAYS_SOFTWARE` | `false` | Forces software OpenGL offscreen rendering when enabled. |
| Graphics & Shaders | `ASSETSTUDIO_SPIRV_VAL_EXE` / `VULKAN_SDK` | Probed on `PATH` and `VULKAN_SDK/Bin` | Path to `spirv-val` executable or Vulkan SDK root. |
| Audio & Video | `ASSETSTUDIO_OPENAL_PATH` | OS default OpenAL library | Overrides OpenAL dynamic library path. |
| Audio & Video | `ASSETSTUDIO_PREFER_TRANSCODE_PREVIEW` | `false` | Set to `1` to prefer transcoded preview audio/video playback. |
| Audio & Video | `ASSETSTUDIO_FFMPEG_DIR` / `FFMPEG_LINUX_DIR` / `ASSETSTUDIO_FFMPEG_SOURCE_DIR` | Bundled/system probe | Overrides FFmpeg native library search directory. |
| Extensions & Tooling | `ASSETSTUDIO_PLUGIN_WORKER_HOST` | Auto-resolved host | Overrides the out-of-process JSON-RPC plugin worker executable path. |
| Extensions & Tooling | `UNITY_EDITOR_EXE` / `UNITY_EDITORS` | Auto-discovered | Unity Editor executable or install root for roundtrip automation. |

*Note: `ASSETSTUDIO_EXT_ID`, `ASSETSTUDIO_EXT_MAX_MEMORY_BYTES`, `ASSETSTUDIO_EXT_MAX_OUTPUT_BYTES`, `ASSETSTUDIO_EXT_MAX_OPEN_FILES`, and `ASSETSTUDIO_EXT_OUTPUT_ROOT` are injected internally by the host for out-of-process plugin workers; `APPIMAGE` is provided by the AppImage runtime.*

## 6. Troubleshooting Common Issues

| Symptom | Likely cause | What to check |
| --- | --- | --- |
| `MonoBehaviour` skipped or shows empty fields | File was built with stripped TypeTrees | Pass `--assemblies <Managed folder>` in CLI, or select the `Managed` / IL2CPP `DummyDll` folder when prompted in GUI. |
| `Texture2D` / `AudioClip` / `VideoClip` skipped with `MissingStreamedResource` | Companion `.resS` or `.resource` file is not adjacent or outside Project Root | Set **Project Root** to the top-level data folder containing both the serialized file and its `.resS`/`.resource` companions. |
| Material or Shader shows `PBR Approximation`, `Basic Fallback`, or `ShaderLab Text` | Asset uses URP/HDRP/custom shader, a Unity version using PBR fallback (such as 2021–6000.x), or OpenGL 4.1+ offscreen rendering / Direct3D 11 is unavailable on this host | Expected behavior; hover the preview mode badge for the exact reason and export alignment note. |
| High RAM usage when opening a large folder | Eager loading all bundles into memory | Open via Project Manager using **Safe/Lazy Mode**, or extract bundles first via **File -> Extract folder**. |
| Cache error mentioning disk space or access denied | Low free space on the local AppData drive or locked DB file | Free disk space or redirect `ASSETSTUDIO_DECOMPRESSION_CACHE_DIR` / `ASSETSTUDIO_DATA_DIR` to a drive with more space; close duplicate AssetStudio instances holding the DB lock. |
| Unclear export outcome in batch runs | Partial failure or missing dependencies | Inspect `--report <file.json>` (CLI), `ExportManifest.json` (Unity export), or `errors.txt` (GUI bulk export); check `status`, `missingDependencies`, and `diagnostics`. |
| Temp directory fills up or spillover engages | Active temp volume lacks free space | Configure `ConfiguredTempDirectories` or `ASSETSTUDIO_TEMP_DIRS` pointing to a drive with more free space; verify `EnableAutoTempSpillover` is enabled so `TempStorageRouter` can fall back to other ready fixed drives. |
| Shaders recompile unexpectedly after restart | Code MVID, driver, backend, or capability fingerprint changed, or cache entry failed checksum | Expected safe invalidation; verify `ASSETSTUDIO_SHADER_CACHE_DIR` (or `<PrimaryCacheRoot>/ShaderCache`) is writable and not cleared between runs. |
| Need a runtime performance or memory report | Slow loading, high memory/VRAM, or cache thrashing | Open **Debug -> Performance Diagnostics** (or Task Center / Command Palette) in the GUI, or run `AssetStudio.CLI perf-report` / pass `--perf-report <file.json>` to any CLI command. |
