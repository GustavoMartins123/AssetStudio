# AssetStudio Architecture Map

This document describes the module boundaries, shared GUI/CLI pipelines, lifecycle and disposal contracts, and core pipeline partitions across the AssetStudio solution.

## Scripting from .NET

Reference the `AssetStudio` project from a .NET 11 (`net11.0`, C# 15, Runtime Async)
application and import `AssetStudio.Scripting.V1`. The built-in adapter opens one
serialized file or Unity bundle (`UnityFS`, `UnityWeb`, or `UnityRaw`) per
document. Object identity includes the serialized file name and PathID.
Enumeration reads metadata. Inspection also decodes the embedded TypeTree when
available.

```csharp
using AssetStudio.Scripting.V1;

using var document = AssetSource.Open(inputPath);
foreach (var asset in document.List())
{
    Console.WriteLine($"{asset.Id.SerializedFile} {asset.Id.PathId} {asset.ClassId} {asset.ByteSize}");
}
```

`document.Export(id, AssetExportFormat.SerializedBytes, destination)` streams
the serialized object. Use `TextAssetContent` to extract the original text asset
payload, including binary data. Both operations return the number of bytes
written. The caller owns the destination stream and must discard partial output
if writing fails or is cancelled. Dispose the document after enumeration and
exports have finished.

For a custom format, implement `IAssetFormatAdapter` and pass the desired
adapters to `AssetSource.Open(path, adapters)`. Each probe receives at most
256 header bytes and the full file length. Exactly one adapter must match.
Include `AssetSource.Unity` explicitly to allow standard Unity input in that
set. Adapters execute in the calling process and own the source stream after
successfully opening a document. Unknown formats and ambiguous matches raise
exceptions. The built-in reader requires a recognized engine version and
serialized file format. Tuanjie and Unity 7000.x have no built-in adapter.

## Solution Layer Boundaries

All managed projects target `.NET 11` (`net11.0`, C# 15, Runtime Async enabled via `Directory.Build.props`). Dependencies flow strictly downward from hosts through shared use cases and domain services to conversion utilities, core Unity readers, and native decoders:

```mermaid
flowchart TD
    GUI["AssetStudio.Avalonia<br/>Pure-MVVM Views, ViewModels, UI Services"]
    CLI["AssetStudio.CLI<br/>Headless Runner, Batch & Modding CLI"]
    UC["AssetStudio.UseCases<br/>Shared GUI/CLI Use Cases & Self-Update"]
    MOD["AssetStudio.Modding<br/>Edited Copies, Batch Queue, Project Load & Semantic Graph"]
    PS["AssetStudio.ProjectStorage<br/>Settings, Project Manager & Workspace State"]
    SCR["AssetStudio.Scripting<br/>Mono/IL2CPP Decompilation, Metadata Audit & Ghidra"]
    ANA["AssetStudio.Analysis<br/>Dependency/Impact Graph, Snapshots & Semantic Diff"]
    IDX["AssetStudio.Indexing<br/>SQLite Incremental Index, Checkpoints & Mmap Sidecar"]
    MDL["AssetStudio.Models<br/>Shared View-Agnostic Models"]
    UTIL["AssetStudioUtility<br/>Shared Converters, Exporters, Validators & Lifecycle"]
    SDK["AssetStudio.Sdk<br/>Public Extension & Plugin Contracts"]
    CORE["AssetStudio<br/>Core Unity Parsers, Versioned Editing & Repacking, Decryption"]
    NATIVE["Texture2DDecoderWrapper / Native<br/>BC/ETC/ASTC/Crunch Texture Decoding"]

    GUI --> UC
    GUI --> UTIL
    GUI --> CORE
    CLI --> UC
    CLI --> ANA
    CLI --> UTIL
    CLI --> CORE
    UC --> MOD
    UC --> PS
    UC --> SCR
    UC --> ANA
    UC --> IDX
    UC --> MDL
    UC --> UTIL
    UC --> CORE
    MOD --> PS
    MOD --> SCR
    MOD --> ANA
    MOD --> IDX
    MOD --> MDL
    MOD --> UTIL
    MOD --> CORE
    PS --> SCR
    PS --> ANA
    PS --> IDX
    PS --> MDL
    PS --> CORE
    SCR --> ANA
    SCR --> IDX
    SCR --> MDL
    SCR --> UTIL
    SCR --> CORE
    ANA --> IDX
    ANA --> MDL
    ANA --> UTIL
    ANA --> CORE
    IDX --> MDL
    IDX --> UTIL
    IDX --> CORE
    MDL --> UTIL
    MDL --> CORE
    UTIL --> CORE
    UTIL --> SDK
    UTIL --> NATIVE
```

### Layer Responsibilities

1. **`AssetStudio` (Core Reader, Versioned Editing & Decryption Layer)**
   - Binary Unity parsers (`AssetsManager`, `SerializedFile`, `BundleFile`, `WebFile`, `ResourceReader`, `TypeTreeHelper`, `TuanjieDetector`, `UnityHeaderProbe`).
   - Lazy indexing arenas (`ProjectIndex`, `AssetIndexArena`, `AssetHandle`, `ProjectScanner`), disk decompression caching (`DecompressedBundleCache`, `UnityFsBlockStream`), stream ownership (`SharedFileHandle`, `SubStream`), Addressables catalog resolution (`AddressablesCatalogDependencyResolver`), decryption profiles & streaming reversible encryption, and the embedded `AssetStudio.Scripting.V1` document API.
   - Centralized versioned editing, capability gating, repacking, verification, and WAL transaction engine (`AssetStudio/Editing/`).
   - Zero UI dependencies.

2. **`AssetStudio.Sdk` (Public Extension Contract Package)**
   - Standalone NuGet-facing contract layer (`ExtensionSdkContracts`, `ExtensionManifestContracts`) shared by external analyzer/exporter plugins and the out-of-process worker host.

3. **`AssetStudioUtility` (Shared Conversion, Export, Validation & Lifecycle Layer)**
   - Reusable across **both** `AssetStudio.Avalonia` and `AssetStudio.CLI`, with zero UI framework imports.
   - Intermediate 3D graph conversion (`ModelConverter` partials, `TerrainMeshConverter`, `HumanoidMuscleDecoder`).
   - Exporters and validators (`GltfExporter` partials, `Gltf2Validator`, `FbxSharpieExporter`, `ModelExporter`, `AssetExportHelper`, `Texture2DConverter`, `Texture2DArrayConverter`, `TextureMipmapService`, `HdrTextureExporter`, `AudioClipConverter`, `UnityAudioDecoder`, `Fsb5VorbisReconstructor`, `SpriteHelper`, `SpriteAtlasMetadataExporter`, `ShaderConverter`, `MonoBehaviourConverter`).
   - Shared structured reporting and lifecycle contracts (`ExportReport`, `ExportOutcomeStatus`, `ExportDiagnostic`, `OperationLifecycle`).

4. **`AssetStudio.Models` & `AssetStudio.Indexing` (View-Agnostic Models & Persistent SQLite Index)**
   - **`AssetStudio.Models`**: shared data contracts (`AssetItem`, `AssetClassItem`, `AssetListQuery`, `GameObjectNode`, `ExportOptionsState`, `Scene3DSnapshotModels`) with zero UI dependencies.
   - **`AssetStudio.Indexing`**: deterministic incremental SQLite index (`SQLiteProjectIndexCache` partials, `SqliteAtomicMigrationRunner`), `FolderManifest`, `IndexingCheckpoint`, `MmapProjectIndexSidecar`, `AssetReferenceBrowser`, and cache observability/lifecycle management.

5. **`AssetStudio.Analysis`, `AssetStudio.Scripting` & `AssetStudio.ProjectStorage` (Domain Services)**
   - **`AssetStudio.Analysis`**: dependency & impact graphs (`AssetDependencyGraph`, `AssetImpactAnalyzer`), portable build snapshots (`PortableBuildSnapshot`, `SnapshotBuildComparator`), 6-class semantic build diffing (`BuildDiffService`, `AssetSemanticDiffService`, `BuildDiffContentVerifier`), duplicate detection, provenance explanation, and SRP player probing.
   - **`AssetStudio.Scripting`**: Mono decompilation (`MonoDecompilerService`), IL2CPP metadata reading & audit (`Il2CppMetadataReader`, `Il2CppBinaryReader`, `Il2CppMetadataAuditService`), Assembly Explorer, C# `.sln`/`.csproj` export (`CSharpProjectExporterService`), and Ghidra symbol/script export (`GhidraExportService`).
   - **`AssetStudio.ProjectStorage`**: persistent user settings (`AppSettings`), Project Manager SQLite store (`ProjectManagerStore`), workspace layouts, keyboard shortcuts, and session recovery state.

6. **`AssetStudio.Modding` & `AssetStudio.UseCases` (Modding & Shared Application Orchestration)**
   - **`AssetStudio.Modding`**: edited-copy orchestration (`EditedCopyEngine`), staged batch queue (`ModBatchQueueService`), project loading (`ProjectLoadingService`), lazy asset resolution (`LazyAssetResolutionService`), semantic cross-file graph discovery (`SemanticGraphService` partials), and contextual export services.
   - **`AssetStudio.UseCases`**: shared headless use cases consumed by both GUI and CLI (`AssetEditUseCases`, `TransactionalEditUseCases`, `ModPackageUseCases`, `BatchExportUseCases`, `ExternalMiddlewareUseCases`, `Live2DExportUseCases`, `TypeTreeSchemaUseCases`, `DiagnosticReportUseCases`, and `Updates/AppUpdateCoordinator`).

7. **`AssetStudio.CLI` (Headless Host)**
   - Command-line runner (`CliRunner`, `CliAssetExporter`, `CliTextEditing`, `CliAssetEditing`, `CliBatchEditing`, `CliModdingCommands`, `CliTransactionalEditCommands`, `CliAnalysisCommands`, `CliCaching`, `CliDecryption`, `CliKeyCapture`, `CliPluginWorkerHost`) consuming `AssetStudio.UseCases`, `AssetStudio.Analysis`, `AssetStudioUtility`, and `AssetStudio`.
   - Emits deterministic structured JSON/NDJSON/CSV/text outputs and `ExportReport` artifacts with explicit `Completed`, `Partial`, `Failed`, and `Cancelled` outcomes.

8. **`AssetStudio.Avalonia` (Desktop GUI Host — Pure MVVM)**
   - **`Services/`**: Pure, UI-independent services with **zero `using Avalonia`** imports (except `AvaloniaDialogService`, which implements `IDialogService` as the thin UI dialog adapter). Includes Unity project/package export, scene GLB export, cross-platform audio output services (`Services/Audio/`: `IAudioOutputBackend`, `PlatformAudioBackendFactory`, WinMM, OpenAL, PulseAudio/PipeWire, ALSA, CoreAudio), backend-agnostic shader preview orchestration (`ShaderPreviewRenderer`, `ShaderPreviewRendererFactory`, `IShaderPreviewDevice` with Direct3D 11 on Windows, Vulkan SPIR-V/DXIL SM 6.x translation, and `Services/OpenGl/` native offscreen OpenGL Core 4.1+ backend on Linux/macOS), structured inspector provenance (`StructuredInspectorService`), video preview services, and session/preview lifecycle coordinators.
   - **`ViewModels/`**: Headlessly testable ViewModels (`MainWindowViewModel`, `ProjectSessionViewModel`, `PreviewSessionViewModel`, `AssetListViewModel`, `SceneHierarchyViewModel`, `MeshPreviewViewModel`, `ExportViewModel`, `IndexingProgressViewModel`, `MediaPlaybackViewModel`, `WindowOptionsViewModel`, `StructuredEditWorkbenchViewModel`, `ModdingHubViewModel`, `BuildDiffDialogViewModel`) with **zero `using Avalonia`** imports.
   - **`Views/` & `MainWindow.*.cs`**: Avalonia AXAML views using compiled bindings (`x:CompileBindings="True"`, zero `Click=` handlers) and thin code-behind partials delegating domain orchestration and lifecycle control to ViewModels and Services.

---

## Centralized Versioned Editing & Repacking Architecture

All legacy (`SerializedFile` formats `2, 3, 5..21`; `UnityWeb`/`UnityRaw` v1–v4 & v6; `UnityFS v6–v7`) and modern (`SerializedFile` formats `22, 23, 26, 28`; `UnityFS v8–v9`) editing flows pass through a single version-preserving pipeline in `AssetStudio/Editing/` shared by the GUI Workbench, Modding Hub, and CLI:

| Component | Location | Responsibility |
| --- | --- | --- |
| `UnityFormatProfile` | `AssetStudio/Editing/UnityFormatProfile.cs` | Zero-allocation resolver for versioned `SerializedFile` container rules (16B/20B/48B headers, metadata-at-end `< 9`, 32-bit/64-bit offsets and PathIDs, recursive vs blob TypeTrees) and engine-version binary layouts across `TextAsset`, `Texture2D`, `AudioClip`, `Material`, `AnimationClip`, `Mesh`, and `GameObject` (`Unity 1.x–7000.0` & Tuanjie). |
| `TypeTreeSerializer` | `AssetStudio/Editing/TypeTreeSerializer.cs` | Little-endian and big-endian reader and bit-exact writer for recursive legacy TypeTrees (formats `2, 3, 5..9, 11`) and flat blob TypeTrees (formats `10, 12..22`), preserving `CommonString` bit-31 references and local string buffers verbatim. |
| `EditFormatCapabilities` | `AssetStudio/Editing/EditFormatCapabilities.cs` | Low-level container, serialized format, endianness, and engine-version compatibility gates (`UnityFS v6–v9`, `UnityWeb`/`UnityRaw` v1–v4 & v6, `SerializedFile` formats `2, 3, 5..23, 26, 28`, stripped `0.0.0`, Tuanjie). |
| `AssetEditCapabilityRegistry` | `AssetStudio/Editing/StructuredEditModel.cs` | Centralized **11-dimension capability matrix** (`ContainerEditCapabilityMatrix`) evaluating Unity version, serialized format, container signature/version, platform, endianness, asset class, embedded TypeTree, external/learned schema, external resource availability/limits, source & supported output codecs, and per-operation `Supported`/`Experimental`/`ReadOnly` diagnostics before any byte is written. |
| `SerializedFileObjectPatcher` | `AssetStudio/Editing/SerializedFileObjectPatcher*.cs` | Streaming and in-memory verified object splicer for formats `2, 3, 5..23, 26, 28` (LE & BE). Preserves leading or trailing metadata, alignment, TypeTrees/`tthm`/shared definitions, enforces checked 32-bit bounds for `< 22`, updates `m_FileSize` and offsets, and verifies byte-for-byte SHA-256 identity of every unaffected object. |
| `BundleRepackDispatcher` | `AssetStudio/Editing/BundleRepackDispatcher.cs` | Unified repacking entry point preserving container signature, format version, and source codec by default (`ResolveDefaultCompression`), dispatching `UnityFS v6–v9` and v6 `UnityWeb`/`UnityRaw`/`TuanjieWeb` to `UnityFsBundleRepacker` and legacy `UnityWeb`/`UnityRaw` v1–v4 to `LegacyBundleRepacker`. |
| `UnityFsBundleRepacker` | `AssetStudio/Editing/UnityFsBundleRepacker*.cs` | Streaming pooled-buffer repacker for `UnityFS v6–v9` (and v6 legacy signatures) supporting `None`, `LZMA`, `LZ4`, `LZ4HC`, and native `.NET 11` `Zstd` blocks, `> 4 GiB` 64-bit offsets, table placement/padding preservation, and streaming reversible re-encryption (`SymmetricBundleEncryptor.TryEncryptStream`). |
| `LegacyBundleRepacker` | `AssetStudio/Editing/LegacyBundleRepacker.cs` | Streaming pooled-buffer repacker for single-level `UnityRaw` v1–v4 (`None`) and `UnityWeb` v1–v4 (`LZMA`-alone + v4 MD5/CRC32) with checked 32-bit bounds, fail-closed refusal on incompatible codecs or multi-level bundles (`levelCount > 1`), and full read-back verification. |
| `EditRoundTripVerifier` | `AssetStudio/Editing/EditRoundTripVerifier.cs` | Independent post-write verifier opening original and written containers in brand-new isolated `AssetsManager` instances to verify container structure, untouched object SHA-256 identity, `PPtr` preservation, and edited object expectations. |
| `AssetEditTransaction` | `AssetStudio/Editing/AssetEditTransaction.cs` | Crash-safe multi-file write-ahead transaction engine (`TransactionalWriteJournal`) providing sibling temp staging, independent pre-commit verification, optimistic SHA-256 concurrency checks, verified backups, atomic replacement, automatic rollback, and explicit recovery (`tx-recover`). |

---

## Shared Lifecycle, Cancellation & Resource Ownership Contracts

Shared primitives live in `AssetStudioUtility/OperationLifecycle.cs` so GUI and CLI operations share uniform progress, outcome, cancellation, and disposal semantics:

| Type | Location | Contract |
| --- | --- | --- |
| `OperationProgressSnapshot` | `AssetStudioUtility/OperationLifecycle.cs` | Immutable progress value (`Completed`, `Total`, `Percent`, `Stage`, `Detail`, `ElapsedMs`) with clamped percentage calculation. |
| `IOperationProgressSink` | `AssetStudioUtility/OperationLifecycle.cs` | UI-free progress callback abstraction with `NullOperationProgressSink` and `DelegateOperationProgressSink`. |
| `OperationExecutionResult<T>` | `AssetStudioUtility/OperationLifecycle.cs` | Structured execution outcome explicitly distinguishing `ExportOutcomeStatus` (`Completed`, `Partial`, `Failed`, `Cancelled`), optional `Value`, `Diagnostics`, `Summary`, and `ElapsedMs`. |
| `OwnedResourceScope` | `AssetStudioUtility/OperationLifecycle.cs` | Thread-safe deterministic ownership container for streams, file handles, native wrappers, `IDisposable` objects, and cleanup callbacks. Disposes in strict LIFO order, is idempotent, never holds locks during `Dispose()`, and captures disposal errors without masking primary exceptions or leaking remaining handles. |
| `GenerationCancellationGate` | `AssetStudioUtility/OperationLifecycle.cs` | Thread-safe generation-numbered cancellation gate. `BeginNext(out long generation)` atomically advances the generation and cancels/disposes the prior `CancellationTokenSource` outside the lock; `IsCurrent(long)` rejects stale work; `CancelAll()` and `Dispose()` cleanly release active tokens. |

### Decoupled MainWindow Coordinators

Two pure, Avalonia-free services in `AssetStudio.Avalonia/Services/` coordinate stateful transitions without requiring a `MainWindow` instance:

- **`ProjectSessionCoordinatorService`** (`AssetStudio.Avalonia/Services/ProjectSessionCoordinatorService.cs`)
  - Owns the active project session's `GenerationCancellationGate` and per-session `OwnedResourceScope`.
  - Rapid project switches, form resets, navigation back to Project Manager, and window shutdown cancel prior session tokens immediately and dispose all resources owned by the superseded session deterministically.
  - Exposes `RunSessionLoadAsync<T>` for headless execution with structured progress snapshots and `OperationExecutionResult<T>` outcomes (`Completed`, `Cancelled`, `Failed`), tearing down partially acquired resources automatically on cancellation or failure.

- **`PreviewResolutionCoordinatorService`** (`AssetStudio.Avalonia/Services/PreviewResolutionCoordinatorService.cs`)
  - Owns the preview resolution `GenerationCancellationGate` and active preview `OwnedResourceScope`.
  - Rapid asset selection changes cancel in-flight debouncing/resolution work immediately and dispose superseded preview resources as soon as a newer selection arrives or the preview is cleared.
  - Wired into `MainWindow.PreviewRouting.cs` (replacing manual debounce CTS fields) and `MainWindow.WindowSettings.cs` / `MainWindow.axaml.cs` teardown paths.
  - `AsyncPreviewRequestCoordinator` delegates directly to `GenerationCancellationGate`, eliminating duplicated CTS/lock management across preview, dump, references, inspector, and script tabs.

---

## Core Pipeline Modularization Map

Large conversion, export, and graph-indexing engines are split into cohesive `partial class` modules along clear domain boundaries while preserving identical public/internal APIs:

### 1. `GltfExporter` (`AssetStudioUtility`)
Pure-C# glTF 2.0 / GLB v2 exporter consuming `IImported`:

| File | Responsibility |
| --- | --- |
| `GltfExporter.cs` | `GltfExportStatistics`, exporter state, `Export()` pipeline entry, node hierarchy & coordinate transforms, math and filename sanitization helpers. |
| `GltfExporter.Materials.cs` | PBR metallic-roughness material conversion, texture lookup/deduplication, and SkiaSharp channel packing (metallic/roughness/occlusion/normal/baseColor). |
| `GltfExporter.Meshes.cs` | Mesh geometry, instancing/shared geometry deduplication, skinning/skeleton grouping, and morph target (blend shape) generation. |
| `GltfExporter.Animations.cs` | Keyframed TRS tracks, shortest-arc quaternion normalization, and combined morph weight animation channels. |
| `GltfExporter.Serialization.cs` | JSON serialization (`Utf8JsonWriter`), KHR extension emission, separate `.gltf` + `.bin` writer, and binary GLB v2 container writer. |
| `GltfExporter.Buffers.cs` | Vertex color accessor helpers, internal glTF model records, and binary `BufferBuilder` (buffer views & accessors). |

### 2. `ModelConverter` (`AssetStudioUtility`)
Unity asset-to-`IImported` intermediate graph builder:

| File | Responsibility |
| --- | --- |
| `ModelConverter.cs` | Conversion options/types (`SceneConversionOptions`, `LodGroupExclusionResult`), scene & hierarchy conversion, LOD group filtering, renderer/mesh conversion, terrain conversion, cameras/lights, and model-group/mesh factories. |
| `ModelConverter.Materials.cs` | Material conversion (`ConvertMaterial`), parsed shader/keyword/tag inspection, auxiliary/shadow-only renderer visibility heuristics, and texture resolution & slot priority mapping. |
| `ModelConverter.Animations.cs` | AnimationClip conversion, streamed/dense/constant curve decoding, bone path CRC hashing, optimized transform hierarchy reconstruction, avatar matching, and humanoid muscle decoding. |
| `ModelConverter.MeshCombining.cs` | Multi-mesh combining (`CombineMeshes`, `CreateCombinedView`), combined morph merging, blendshape track remapping, and relative frame/matrix math. |

### 3. `UnityProjectExporterService` (`AssetStudio.Avalonia/Services`)
Openable Unity project (`.unity`, `.prefab`, `.mat`, `.fbx`, `.png`, `.meta`, `ProjectSettings`, manifest) exporter:

| File | Responsibility |
| --- | --- |
| `UnityProjectExporterService.cs` | Export options, statistics, manifest & result models, deterministic GUID delegation, main scene/prefab entrypoints, Pass 1 scene graph collection, Pass 2 binary/asset writers (ProjectSettings, textures, meshes, materials, terrains), manifest & unified `ExportReport` building, and asset resolution helpers. |
| `UnityProjectExporterService.Yaml.cs` | Streaming Unity YAML 1.1 scene and prefab writers, component YAML emitters, incremental MonoBehaviour TypeTree YAML serializer with depth/collection/byte-array bounds and truncation diagnostics, path confinement checks, and YAML scalar/dictionary conversion helpers. |

### 4. `SemanticGraphService` (`AssetStudio.Modding`)
Cross-file asset relationship discovery and lazy SQLite connection staging:

| File | Responsibility |
| --- | --- |
| `SemanticGraphService.cs` | Core reference index orchestration, cross-file `PPtr` semantic origin resolution, model-group discovery and assembly, lazy connection pass & batched SQLite staging, and internal lookup/binding types. |
| `SemanticGraphService.Materials.cs` | Renderer-to-material slot bindings, material texture slot scoring/selection, preview material matching, and container-based material heuristics. |
| `SemanticGraphService.Animations.cs` | Animator/Avatar/Mesh/AnimationClip relationship extraction, rig & clip bone hash indexing, and animation candidate resolution. |
| `SemanticGraphService.AnimationHierarchy.cs` | Transform hierarchy path resolution and animation clip bone-binding reconciliation. |
