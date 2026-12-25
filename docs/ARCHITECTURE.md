# AssetStudio Architecture Map

This document describes the solution layout, dependency rules, composition root, lifecycle and ownership contracts, processing pipelines, recovery semantics, and extension model implemented in AssetStudio.

Every managed `.csproj` targets `.NET 11` (`net11.0`), while `Directory.Build.props` configures `LangVersion=latest`, `Features=$(Features);runtime-async=on`, and `TreatWarningsAsErrors=true`.

## 1. Project Responsibilities

The solution ships 13 managed `.csproj` projects plus the native decoder project (`Texture2DDecoderNative.vcxproj`), alongside `AssetStudio.Tests` and the standalone fuzzing harness:

| Project | Role |
| --- | --- |
| `AssetStudio` | Core Unity binary parsers (`AssetsManager`, `SerializedFile`, `BundleFile`, `WebFile`, `ResourceReader`, `TypeTreeHelper`, `TuanjieDetector`, `UnityHeaderProbe`), loading pipeline (`AssetStudio/Loading/`), lazy arenas (`AssetIndexArena`, `ProjectScanner`), stream/cache primitives (`SharedFileHandle`, `SubStream`, `DecompressedBundleCache`), memory management (`AssetStudio/Memory/`), multi-level caching (`AssetStudio/Caching/`), storage routing and cleanup (`AssetStudio/Storage/`), adaptive scheduling (`AssetStudio/Scheduling/`), performance metrics (`AssetStudio/Performance/`), Addressables resolution, versioned editing/repacking/WAL transactions (`AssetStudio/Editing/`), diagnostic classification, `AsyncTaskObserver`, and `AssetStudio.Scripting.V1`. Zero UI dependencies. |
| `AssetStudio.Sdk` | Zero-dependency public extension contract package shared by external plugins, conformance tests, and the out-of-process worker host. |
| `Texture2DDecoderWrapper` | Managed P/Invoke wrapper for native texture block decoders (`BC`, `ETC`, `ASTC`, `Crunch`). Zero project dependencies. |
| `Texture2DDecoderNative` | Native C/C++ project (`Texture2DDecoderNative/Texture2DDecoderNative.vcxproj`) providing decoded pixel output consumed through `Texture2DDecoderWrapper`. |
| `AssetStudioUtility` | Shared UI-free conversion, export, validation, lifecycle, and plugin-host layer used by both GUI and CLI. Houses `ModelConverter`, `GltfExporter`, `Gltf2StructuralValidator`, `FbxSharpieExporter`, `HdrTextureExporter`, `FFmpegAudioTranscoder`, `SceneExport/` (`SceneGlbExporter`, `UnityProjectExporterService`, `UnityPackageExporterService`, `UnityProjectGuidUtility`), `BatchExport/` (`BatchExportEngine`, `ExportPresetLibrary`), `ExportReport`, `OperationLifecycle`, `Extensions/`, and 51 `[assembly: TypeForwardedTo]` forwarders for `AssetStudio.Sdk`. |
| `AssetStudio.Models` | View-agnostic shared models (`AssetItem`, `AssetClassItem`, `AssetListQuery`, `GameObjectNode`, `ExportOptionsState`, scene snapshot models). |
| `AssetStudio.Indexing` | Persistent incremental SQLite index (`SQLiteProjectIndexCache`, `SqliteAtomicMigrationRunner`), `CacheLifecycleManager`, `FolderManifest`, `IndexingCheckpoint`, `MmapProjectIndexSidecar`, and reference-browser queries. |
| `AssetStudio.Analysis` | Dependency/impact graphs, portable build snapshots, semantic build diffing, duplicate detection, provenance explanation, and SRP probing. |
| `AssetStudio.Scripting` | Mono decompilation (`ICSharpCode.Decompiler`), IL2CPP metadata reading and audit, Assembly Explorer, C# `.sln`/`.csproj` export, and Ghidra symbol export. |
| `AssetStudio.ProjectStorage` | Persistent user settings (`AppSettings`), `ProjectManagerStore`, `WorkspaceProductivityStore`, workspace layouts, keyboard shortcuts, and extended tab/session recovery models (`WorkspaceTabModels.cs`, `WorkspaceTabExtendedState.cs`). |
| `AssetStudio.Modding` | Edited-copy orchestration (`EditedCopyEngine`), staged batch queue (`ModBatchQueueService`), `ProjectLoadingService`, `AssetExportService`, lazy asset resolution, and cross-file `SemanticGraphService`. |
| `AssetStudio.UseCases` | Headless application orchestration shared by GUI and CLI (editing, transactional editing, modding packages, batch export, middleware, Live2D, TypeTree schemas, diagnostics, self-update). |
| `AssetStudio.CLI` | Headless command-line host (`CliRunner`, `CliTransactionalEditCommands`, `CliPluginWorkerHost`, automation/analysis/modding/export commands) emitting deterministic structured outputs and `ExportReport` payloads. |
| `AssetStudio.Avalonia` | Desktop GUI host (`OutputType=WinExe`, `AllowUnsafeBlocks=true`). Uses `MainWindow` split across 61 C# files (`MainWindow.axaml.cs` plus 60 `MainWindow.*.cs` feature partials), compiled bindings (`x:CompileBindings="True"` across windows, controls, and templates), and 0 `Click=` AXAML handlers. `ViewModels/` has zero `using Avalonia` imports, and `Services/` has zero `using Avalonia` imports except `AvaloniaDialogService.cs`. |
| `AssetStudio.Tests` | xUnit verification suite referencing all 13 shipped managed projects, including architectural guards, lifecycle/ownership checks, and SDK conformance tests. |
| `tools/AssetStudio.Fuzzing` | Standalone `net11.0` fuzzing harness intentionally excluded from `AssetStudio.sln`. References `AssetStudio`, `AssetStudioUtility`, and `AssetStudio.Scripting`, and compiles linked shader translator sources (`AssetStudio.Avalonia/Services/SpirV/*.cs` and `AssetStudio.Avalonia/Services/Dxil/**/*.cs`). |

## 2. Dependency Direction

Managed `.csproj` `<ProjectReference>` edges (solid arrows; 64 edges across the 15 managed projects) form a strict acyclic directed graph with zero circular dependencies, while the dashed arrow represents dynamic runtime P/Invoke loading (`NativeLibrary.SetDllImportResolver` / `[LibraryImport]`). Domain libraries never reference `AssetStudio.Avalonia` or `AssetStudio.CLI`, `AssetStudio.Sdk` has zero project dependencies, and `AssetStudio.Avalonia` never depends on CLI-exclusive internals.

```mermaid
flowchart TD
    GUI["AssetStudio.Avalonia"]
    CLI["AssetStudio.CLI"]
    UC["AssetStudio.UseCases"]
    MOD["AssetStudio.Modding"]
    PS["AssetStudio.ProjectStorage"]
    SCR["AssetStudio.Scripting"]
    ANA["AssetStudio.Analysis"]
    IDX["AssetStudio.Indexing"]
    MDL["AssetStudio.Models"]
    UTIL["AssetStudioUtility"]
    SDK["AssetStudio.Sdk"]
    CORE["AssetStudio"]
    WRAP["Texture2DDecoderWrapper"]
    NAT["Texture2DDecoderNative (native)"]
    TESTS["AssetStudio.Tests"]
    FUZZ["tools/AssetStudio.Fuzzing"]

    WRAP -. "P/Invoke" .-> NAT
    UTIL --> CORE
    UTIL --> SDK
    UTIL --> WRAP

    MDL --> CORE
    MDL --> UTIL

    IDX --> CORE
    IDX --> UTIL
    IDX --> MDL

    ANA --> CORE
    ANA --> UTIL
    ANA --> MDL
    ANA --> IDX

    SCR --> CORE
    SCR --> UTIL
    SCR --> MDL
    SCR --> IDX
    SCR --> ANA

    PS --> CORE
    PS --> UTIL
    PS --> MDL
    PS --> IDX
    PS --> ANA

    MOD --> CORE
    MOD --> UTIL
    MOD --> MDL
    MOD --> IDX

    UC --> CORE
    UC --> UTIL
    UC --> PS
    UC --> MOD

    CLI --> CORE
    CLI --> SDK
    CLI --> UTIL
    CLI --> MDL
    CLI --> ANA
    CLI --> MOD
    CLI --> UC

    GUI --> CORE
    GUI --> SDK
    GUI --> WRAP
    GUI --> UTIL
    GUI --> MDL
    GUI --> IDX
    GUI --> ANA
    GUI --> SCR
    GUI --> PS
    GUI --> MOD
    GUI --> UC

    TESTS --> CORE
    TESTS --> SDK
    TESTS --> WRAP
    TESTS --> UTIL
    TESTS --> MDL
    TESTS --> IDX
    TESTS --> ANA
    TESTS --> SCR
    TESTS --> PS
    TESTS --> MOD
    TESTS --> UC
    TESTS --> CLI
    TESTS --> GUI
    FUZZ --> CORE
    FUZZ --> UTIL
    FUZZ --> SCR
```

Exact architectural edges are enforced automatically by `SolutionArchitectureAndSdkParityTests` (`SolutionProjects_FormAcyclicDag_WithRequiredLayerBoundaries`, `DomainLibraries_HaveNoUiReferences_AndSdkHasNoDependencies`), `ArchitecturalGovernanceAndLifecycleTests` (compiled IL and metadata inspection via `Mono.Cecil` for domain/CLI/GUI isolation, zero project cycles, zero namespace cycles in `AcyclicNonAvaloniaAssemblies`, bidirectional regression allowlists (`AllowedAssetStudioCyclicNamespaces`, `AllowedAssetStudioUtilityCyclicNamespaces`, `AllowedAvaloniaCyclicNamespaces`) preventing any new same-assembly namespace cycles in `AssetStudio`, `AssetStudioUtility`, and `AssetStudio.Avalonia`, mutable static-state allowlists, and `IDisposable` ownership), `CoreLayerBoundaryTests`, `MainWindowPureMvvmTests`, and reflection/source regex audits in `AnalysisAndBuildDiffTests`.

## 3. Composition Root

`AssetStudio.Avalonia/Composition/` isolates application wiring, scope hierarchies, platform abstractions, and stale-request validation from window code-behind:

| File | Key Types |
| --- | --- |
| `ApplicationCompositionRoot.cs` | `ApplicationCompositionRoot`, `ApplicationCompositionOptions`, `SettingsService`, `ProjectSessionScopeFactory`, `RenderDeviceScopeFactory`. |
| `CompositionScopes.cs` | `ICompositionScope`, `CompositionScopeBase`, `ApplicationScope`, `ProjectSessionScope` (plus state sub-objects `ProjectSelectionState`, `ProjectLoadState`, `ProjectExportState`, `ProjectRelationCaches`, `ProjectSceneHierarchyState`), `WorkspaceScope`, `WorkspaceTabScope`, `PreviewScope`, `RenderDeviceScope`, `OperationScope`, `WorkspaceTabStateSnapshot`, `TabLifecycleState`. |
| `ExecutionContextToken.cs` | `ExecutionContextToken` (immutable `SessionId`, `SessionGeneration`, `TabId`, `TabGeneration`, `RequestGeneration`, `OperationId`), `ExecutionContextValidator`, `ScopedAsyncGate` (monotonic linked CTS generator that cancels/disposes superseded tokens outside its lock). |
| `PlatformContracts.cs` | `IUiDispatcher` (`AvaloniaUiDispatcher`, `ImmediateUiDispatcher`), `IClipboardService`, `IProcessLauncher`, `IClock`, `IFileSystemService`, `INotificationService`, `IPlatformCapabilitiesService`, `IWindowInteractionHost`, `ITaskCenterService`, `ITaskCenterOperationService`, `TaskCenterServiceAdapter`, `ISessionLogStore`, `IUnexpectedErrorPresenter`. |
| `SharedResourceLease.cs` | `RefCountedSharedResource<T>`, `SharedResourceLease<T>` (idempotent reference-counted lease wrapper), `ActiveSessionRegistry` (tracks live `ProjectSessionScope` instances per `ApplicationScope` and across the process via weak references so shared caches are cleared only when no other live session exists). |

```mermaid
flowchart TD
    OPT["ApplicationCompositionOptions"] --> ROOT["ApplicationCompositionRoot"]
    ROOT --> APP["ApplicationScope"]
    APP --> PL["Platform Contracts (PlatformContracts.cs)"]
    APP --> SET["SettingsService & ProjectManagerStore"]
    APP --> ACT["ActiveSessionRegistry"]
    APP --> LEASE["RefCountedSharedResource / SharedResourceLease"]
    APP --> PSF["ProjectSessionScopeFactory"]
    APP --> RDSF["RenderDeviceScopeFactory"]
    PSF --> PS["ProjectSessionScope (+ 5 State Sub-Objects)"]
    RDSF --> RDS["RenderDeviceScope"]
    PS --> WS["WorkspaceScope"]
    WS --> WTS["WorkspaceTabScope"]
    WTS --> PVS["PreviewScope"]
    PS --> OPS["OperationScope"]
    APP --> OPS
    WS --> VMS["ViewModels (zero Avalonia imports)"]
    ROOT --> DLG["AvaloniaDialogService (UI boundary)"]
    ROOT --> MW["MainWindow (61 partial files)"]
```

## 4. Lifecycles

Each scope links its cancellation token to its parent scope, owns an `OwnedResourceScope`, tracks async cleanups, and disposes children in reverse order (`Dispose` and `DisposeAsync`).

- **`ApplicationScope`**: Lives for the application process; owns `TaskCenter`, `MemoryBudgetTracker`, `ActiveSessionRegistry`, shared `RenderDeviceScope` lease management, and child scopes.
- **`ProjectSessionScope`**: Owns per-project `AssetsManager`, `SQLiteProjectIndexCache`, `AssemblyLoader`, `AssetLoadingService`, `ProjectSessionCoordinatorService`, `PreviewResolutionCoordinatorService`, `AssetNavigationHistory`, `ModBatchQueueService`, `ShaderPreviewSceneCache`, and state sub-objects.
- **`WorkspaceScope` / `WorkspaceTabScope`**: Track open tabs with explicit `TabLifecycleState` (`Active`, `Suspending`, `Suspended`, `Resuming`, `Disposed`), tab generation counters, local undo/redo history, and attached shared leases.
- **`PreviewScope` / `RenderDeviceScope` / `OperationScope`**: Bound preview resources, GPU device epochs with deferred destruction queues, and Task Center tracked operations with owned temp-file cleanup.

Two UI-free coordinators handle transitions without a `MainWindow` dependency:

- `ProjectSessionCoordinatorService` (`AssetStudio.Avalonia/Services/ProjectSessionCoordinatorService.cs`) owns the active session's `GenerationCancellationGate` and `OwnedResourceScope`, ensuring rapid project switches or shutdowns immediately cancel superseded session work and release partial resources.
- `PreviewResolutionCoordinatorService` (`AssetStudio.Avalonia/Services/PreviewResolutionCoordinatorService.cs`) owns the preview `GenerationCancellationGate` and active `OwnedResourceScope`, cancelling stale debouncing/resolution work when selection changes.

`ResourceLifetimeCoordinator` (`AssetStudio.Avalonia/Services/Lifecycle/ResourceLifetimeCoordinator.cs`) executes deterministic, idempotent teardown in the exact 13-stage `TeardownStage` sequence:

```mermaid
flowchart TD
    S1["BlockNewOperations"] --> S2["RequestCancellation"]
    S2 --> S3["AwaitInFlightOperations"]
    S3 --> S4["StopStreaming"]
    S4 --> S5["SuspendRendering"]
    S5 --> S6["SynchronizeGraphics"]
    S6 --> S7["ReleasePreviews"]
    S7 --> S8["UnregisterEvents"]
    S8 --> S9["ReleaseNativeResources"]
    S9 --> S10["ReleaseSessionCaches"]
    S10 --> S11["CloseConnections"]
    S11 --> S12["ReleaseFiles"]
    S12 --> S13["DisposeProjectContext"]
```

When `ActiveSessionRegistry.HasOtherActiveSessions(...)` is `false`, `ReleaseSessionCaches` also clears process-wide static caches (bundle cache directory, sprite atlas cache, shader GUID cache, decoded bitmap caches, and temp artifacts), and `CloseConnections` clears SQLite pools and drains deferred plugin managers.

## 5. Resource Ownership

- **`OwnedResourceScope`** (`AssetStudioUtility/OperationLifecycle.cs`): Thread-safe ownership container disposing tracked `IDisposable` objects and cleanup delegates in strict LIFO order. Disposal is idempotent, releases internal locks before invoking `Dispose()`, and records cleanup faults without masking primary exceptions or halting remaining releases.
- **`GenerationCancellationGate`** (`AssetStudioUtility/OperationLifecycle.cs`): Monotonic generation-numbered gate whose `BeginNext` cancels and disposes the prior `CancellationTokenSource` outside its lock while `IsCurrent` rejects stale completions.
- **`SharedPreviewDevicePool` / `SharedPreviewDeviceKey`** (`AssetStudio.Avalonia/Services/Preview/Pipeline/SharedPreviewDeviceLease.cs`): Pools idle `IShaderPreviewDevice` instances keyed by preferred backend, adapter LUID, and single-threaded flag for reuse across preview sessions.
- **`NativeMeshPresentationGate`** (`AssetStudio.Avalonia/NativeMeshPresentationGate.cs`): UI-owned `SemaphoreSlim` gate held from render acquisition through the final compositor callback so closing yields cleanly on the UI thread before releasing native presentation state.
- **`SharedFileHandle` / `SubStream`** (`AssetStudio/SharedFileHandle.cs`, `AssetStudio/SubStream.cs`): Reference-counted shared OS file handles and bounded substream views preventing premature descriptor closure and duplicate opens.
- **`DecompressedBundleCache`** (`AssetStudio/DecompressedBundleCache.cs`): Disk-backed cache for decompressed bundle payloads attached to the active session's `AssetsManager`.
- **Pooled buffers & memory-mapped sidecars**: `BigArrayPool<T>` (`AssetStudio/BigArrayPool.cs`) delegates buffers `<= 1 MiB` to `ArrayPool<T>.Shared` and retains buffers `> 1 MiB` via weak references (capped at 3 retained buffers / 32 MiB) so Gen2 GC reclaims them promptly. `SegmentedBufferStream` (`AssetStudio/IO/SegmentedBufferStream.cs`) allocates lazy 64 KiB pooled segments with `SpillToStream` returning segments immediately. `MmapProjectIndexSidecar` (`AssetStudio.Indexing/MmapProjectIndexSidecar.cs`) uses `ArrayPool<byte>.Shared` for transient buffers and `MemoryMappedFile` / `MemoryMappedViewAccessor` for read-only indexed lookups.
- **Deduplicated memory accounting & file-handle pooling**: `ConsolidatedMemoryLedger` (`AssetStudio/Memory/ConsolidatedMemoryLedger.cs`) tracks shared resources by `ResourceAccountingKey` with `ResourcePinLease` pins and unified-memory GPU overlap avoidance (`UmaAvoidedDoubleCountBytes`). `CentralFileHandlePool` and `RandomAccessFileStream` (`AssetStudio/IO/CentralFileHandlePool.cs`) manage a process-wide LRU pool of OS `SafeFileHandle` instances sized by `StorageVolumeProfiler.GetAdaptiveMaxOpenFileHandles()`, retaining zero idle handles.
- **GPU, media, and child-process ownership**: `GpuMemoryTelemetryHub` (`AssetStudio.Avalonia/Services/GpuMemoryTelemetryHub.cs`) and `GpuResidencyManager` (`AssetStudio/Memory/GpuResidencyManager.cs`) govern VRAM tracking and pinned-safe eviction. `VulkanResourceRetirement` (`AssetStudio.Avalonia/Services/Vulkan/VulkanResourceRetirement.cs`) defers Vulkan object destruction until command-batch fences retire. `VideoPlayerTeardownQueue` (`AssetStudio.Avalonia/Services/VideoPreviewService.cs`) isolates blocking native video teardown off the UI thread, and `ManagedChildProcessRegistry` (`AssetStudio/Processes/ManagedChildProcessRegistry.cs`) tracks and terminates managed child processes on exit.
- **SQLite file-unlock discipline**: `SQLiteProjectIndexCache` opens read and write connections with `Pooling = false` by default and calls `ClearPooledConnectionsIfTracked` / `SqliteConnection.ClearPool` on close, deletion, or maintenance (alongside `ProjectManagerStore.CheckpointWalAndClearPoolForDb`) so Windows releases `.db`, `-wal`, and `-shm` handles immediately.
- **Native and subsystem ownership boundaries**:
  - **SkiaSharp**: Owned by CPU thumbnail/channel-packing scopes (`using var bitmap` / `SKCanvas`) and by 2D viewport controls (`UiCanvasPreviewControl`, `ParticlePreviewCanvasControl`) via transient `ISkiaSharpApiLeaseFeature` leases.
  - **FFmpeg**: Native decode/transcode contexts stay inside `FFmpegAudioTranscoder` and video preview player lifecycles, disposed deterministically on preview clear or teardown.
  - **OpenAL / OS audio**: `OpenAlContextManager` issues ref-counted `OpenAlContextLease` handles to `OpenAlPcmAudioPlayer` and `OpenAlStreamingAudioPlayer`; WinMM, PulseAudio, ALSA, and CoreAudio sinks dispose native handles deterministically when playback stops or switches.
  - **Direct3D 11 / Vulkan / OpenGL**: Owned by `D3D11PreviewDevice`, `VulkanPreviewDevice` (with `VulkanResourceRetirement` and `VulkanZeroCopyHandleTracker`), and `OpenGlPreviewDevice` (`OpenGlOffscreenContext` / `OpenGlResourceTable`), leased through `RenderDeviceScope` or `SharedPreviewDevicePool`.
  - **Plugin handles**: In-process collectible `PluginAssemblyLoadContext` instances are unloaded through `PluginAssemblyLoader` / `PluginRuntimeManager`; out-of-process worker handles are owned and terminated by `ProcessJsonRpcExtensionRunner` and drained only when no live session remains.

## 6. Session Management

- **`ProjectSessionRegistry` & `ManagedProjectSession`** (`AssetStudio.Avalonia/Services/Lifecycle/ProjectSessionRegistry.cs`): Registers, tracks, activates, switches, and tears down concurrent project sessions created through `ApplicationCompositionRoot`.
- **`ProjectSessionCoordinator`** (`AssetStudio.Avalonia/Services/Lifecycle/ProjectSessionCoordinator.cs`): Coordinates active session state, user-interaction priority windows, lazy indexing IDs, and delegation to `ProjectSessionCoordinatorService` and `PreviewResolutionCoordinatorService`.
- **`ProjectSessionMemoryReclaimer`** (`AssetStudio.Avalonia/Services/ProjectSessionMemoryReclaimer.cs`): Schedules cancellable post-close memory reclamation (cancelled immediately when a new `ProjectSessionScope` opens).
- **`SessionRecoveryService` & `SessionRestorePlan`** (`AssetStudio.Avalonia/Services/SessionRecoveryService.cs`): Persists and reconstructs open session/tab restore state across unexpected exits or restarts.
- **`ApplicationLifecycleCoordinator`** (`AssetStudio.Avalonia/Services/Lifecycle/ApplicationLifecycleCoordinator.cs`): Manages startup thread culture, GPU texture-preview capability detection, startup update scheduling, and return-to-Project-Manager transitions.
- **`ActiveSessionRegistry`** (`AssetStudio.Avalonia/Composition/SharedResourceLease.cs`): Weak-reference guard coordinating process-wide shared cache clearing across multi-session lifetimes.

```mermaid
stateDiagram-v2
    [*] --> Opening
    Opening --> Indexing : AssetLoadPipeline & SQLiteProjectIndexCache
    Indexing --> Active : ManagedProjectSession registered
    Active --> SwitchedOut : Switch active session
    SwitchedOut --> Active : Reactivate session
    Active --> Recovering : SessionRecoveryService / SessionRestorePlan
    Recovering --> Active : Restored
    Active --> Teardown : Close / Switch / Shutdown
    SwitchedOut --> Teardown : Evict / Shutdown
    Teardown --> Reclaimed : ResourceLifetimeCoordinator (13 stages)
    Reclaimed --> [*] : ProjectSessionMemoryReclaimer
```

## 7. Tab Management

- **`WorkspaceTabCoordinator`** (`AssetStudio.Avalonia/Services/Workspace/WorkspaceTabCoordinator.cs`): Coordinates tab creation, activation, switching, and closure against `IWorkspaceTabHost` and `WorkspaceScope`.
- **`WorkspaceTabStateCapturer`** (`AssetStudio.Avalonia/Services/Workspace/WorkspaceTabStateCapturer.cs`): Captures and restores tab UI state, including deferred scroll restoration (`PendingDeferredScrollRestore`, `PendingPostLoadTabRestore`).
- **`TabSuspensionCoordinator`** (`AssetStudio.Avalonia/Services/Workspace/TabSuspensionCoordinator.cs`): Snapshots and suspends inactive tabs via `ITabSuspensionTarget` / `TabSuspensionSnapshot`, pausing active preview loops and releasing transient resources until resumed.
- **`WorkspaceProductivityStore`** (`AssetStudio.ProjectStorage/WorkspaceProductivityStore.cs`): Persists normalized project keys, tab contexts, layouts, and productivity metadata.

`WorkspaceTabStateSnapshot` (`AssetStudio.Avalonia/Composition/CompositionScopes.cs`) stores exactly 13 fields:

1. `TabId` (`string`)
2. `SelectedAssetUniqueId` (`string?`)
3. `SelectedAssetPathId` (`long`)
4. `AssetListScrollOffset` (`double`)
5. `SceneTreeScrollOffset` (`double`)
6. `ContainerTreeScrollOffset` (`double`)
7. `ExpandedHierarchyNodeIds` (`IReadOnlyList<string>`)
8. `CameraState` (`WorkspaceTabCameraState`)
9. `AnimationState` (`WorkspaceTabAnimationState`)
10. `InspectorState` (`WorkspaceTabInspectorState`)
11. `ActiveDockedEditorKind` (`string?`)
12. `ActiveDockedEditorTargetId` (`string?`)
13. `HasUnsavedDockedEditorChanges` (`bool`)

Extended persisted per-tab state is modeled in `WorkspaceTabExtendedState` (`AssetStudio.ProjectStorage/WorkspaceTabExtendedState.cs`) across 8 sub-objects: `Scroll`, `OrbitCamera`, `Transform`, `Animation`, `Visualization`, `Inspector`, `Panels`, and `PreviewSpecific`.

## 8. Loading Pipeline

- **`AssetLoadPipeline`** (`AssetStudio/Loading/AssetLoadPipeline.cs`): Orchestrates container discovery (`AssetInputDiscovery`), streaming extraction (`ContainerStreamExtraction`), bundle/web/zip/serialized-file loaders, external resource resolution, and unity version detection (`UnityVersionResolver`, `PeVersionResource`).
- **`IsolatedAssetIndexWorker`** (`AssetStudio/Loading/IsolatedAssetIndexWorker.cs`): Executes isolated indexing work with bounded error scope so malformed files produce diagnostics without aborting healthy containers.
- **`ProjectScanner`** (`AssetStudio/ProjectScanner.cs`) & **`AssetIndexArena`** (`AssetStudio/AssetIndexArena.cs`): Scan project roots and store compact SoA columnar lazy metadata entries with lock-free seqlock read snapshots (`ArenaReadSnapshot`, `ArenaSortSnapshot`) and lazy secondary indices for on-demand materialization (`AssetHandleMaterializer`). Session-scoped string and schema deduplication live in `SessionStringPool` (`AssetStudio/SessionStringPool.cs`) and `TypeTreeCanonicalPool` (`AssetStudio/TypeTreeCanonicalPool.cs`).
- **`UnityFsBlockStream` & `BundleBlockCacheEngine`** (`AssetStudio/UnityFsBlockStream.cs`, `AssetStudio/IO/BundleBlockCacheEngine.cs`): Provide lazy block-on-demand streaming for `UnityFS` bundles with in-flight request coalescing, direct zero-copy read bypass for plaintext uncompressed blocks, and adaptive sequential prefetch (`MaxPrefetchDepth = 2`, skipped under contention or error).
- **Compact CSR dependency & graph analysis**: `AssetStudio.Indexing/Graph/` stores directed relations in CSR format via `CompactDirectedGraph`, 24-byte `CompactEdgeRecord` structs (encoding evidence kind, resolution status, flags, and confidence), `CompactBitSet`/`PooledBitSet`, `CompactGraphBinaryIndex` (`ASCG` binary sidecar), and `CompactGraphAlgorithms` (iterative Tarjan SCC and paginated transitive queries with zero deep recursion). `AssetStudio.Analysis/` builds on this layer with `AssetDependencyGraph`, `AssetImpactAnalyzer`, progressive multi-stage `AssetDuplicateDetector` (size filter, partial hash, streaming SHA-256, optional exact byte confirmation), `AssetProvenanceExplainer`, `AssetSemanticDiffService`, streaming `Utf8JsonWriter`-based `PortableBuildSnapshot` and `SnapshotBuildComparator`, and `GlobalProjectQueryService`; `AssetReferencesService` (`AssetStudio.Modding/AssetReferencesService.cs`) exposes paginated reference browsing via explicit stack traversal.
- **`ProjectLoadingService`** (`AssetStudio.Modding/ProjectLoadingService.cs`) & **`ProjectLoadingCoordinator`** (`AssetStudio.Avalonia/Services/Lifecycle/ProjectLoadingCoordinator.cs`): Bridge core loading into GUI/CLI progress reporting, background lazy-connection passes, and project structure building.
- **`SQLiteProjectIndexCache`** (`AssetStudio.Indexing/`, 14 partials): Persists incremental indexes per project in `project_index_<folderKey>.db` with WAL journaling (`PRAGMA journal_mode = WAL`, `PRAGMA synchronous = NORMAL`, `PRAGMA wal_autocheckpoint = 1000` managed with `CacheLifecycleManager`) and versioned schema updates through `SqliteAtomicMigrationRunner`.
- **`MmapProjectIndexSidecar`** (`AssetStudio.Indexing/MmapProjectIndexSidecar.cs`): Memory-mapped read-only sidecar accelerating large index lookups using `MemoryMappedFile` and `ArrayPool<byte>.Shared`.
- **`AddressablesCatalogDependencyResolver`** (`AssetStudio/AddressablesCatalogDependencyResolver.cs`): Resolves external Addressables catalog entries and cross-bundle dependencies.

### Scripting from .NET

Reference `AssetStudio` from a `.NET 11` (`net11.0`, C# 15, Runtime Async) application and import `AssetStudio.Scripting.V1`. The built-in adapter opens a single serialized file or Unity bundle (`UnityFS`, `UnityWeb`, or `UnityRaw`) per document. Object identity combines the serialized file name and PathID; enumeration reads metadata, while inspection also decodes embedded TypeTrees when available.

```csharp
using AssetStudio.Scripting.V1;

using var document = AssetSource.Open(inputPath);
foreach (var asset in document.List())
{
    Console.WriteLine($"{asset.Id.SerializedFile} {asset.Id.PathId} {asset.ClassId} {asset.ByteSize}");
}
```

`document.Export(id, AssetExportFormat.SerializedBytes, destination)` streams serialized bytes, and `TextAssetContent` extracts the raw text asset payload including binary data; both return the bytes written, and the caller owns the destination stream. For custom formats, implement `IAssetFormatAdapter` (`AssetStudio/Scripting/AssetSource.cs`) and pass adapters to `AssetSource.Open(path, adapters)`. Probes receive at most 256 header bytes plus the full file length, exactly one adapter must match (pass `AssetSource.Unity` explicitly to include standard Unity formats), and adapters execute in-process and assume ownership of the source stream on open.

## 9. Preview Pipeline

- **`PreviewPipelineRunner`** (`AssetStudio.Avalonia/Services/Preview/Pipeline/PreviewPipelineRunner.cs`): Runs preview resolution through `TotalPipelineSteps = 9` explicit stages:
  1. `Resolving`
  2. `VerifyingCapabilities`
  3. `LoadingDependencies` (acquires shared read leases from `ResourceAccessCoordinator`)
  4. `Decoding`
  5. `PreparingData`
  6. `BuildingPresentation`
  7. `InitializingResources`
  8. `Active` (or `DegradedFallback`, optionally transitioning to `Updating` for `IIncrementalPreviewProvider`)
  9. `Completed`
  When `request.AllowFallback` is `true` and fallback is permitted, failures attempt `TryRecoverAsync` on the active provider before moving to the next eligible candidate.
- **`PreviewProviderRegistry`** (`AssetStudio.Avalonia/Services/Preview/Pipeline/PreviewProviderRegistry.cs`): Immutable-snapshot registry ordering candidates by pin state, descriptor priority, specificity, and `ProviderId`.
- **`BuiltInPreviewProviderRegistration`** (`AssetStudio.Avalonia/Services/Preview/Providers/BuiltInPreviewProviderRegistration.cs`): Registers 30 built-in preview providers spanning textures/sprites/atlases, fonts/text/TMP, audio/video, structured assets/UI Toolkit/dump fallback, terrain/skinned mesh/3D mesh/hierarchy/animation/avatar, materials/shaders/compute shaders, interactive surfaces (UI Canvas, ParticleSystem, Live2D, Scene3D), and external middleware.
- **`SdkExtensionPreviewProviderAdapter`** (`AssetStudio.Avalonia/Services/Preview/Providers/SdkExtensionPreviewProviderAdapter.cs`): Adapts SDK previewer extensions into `IPreviewProvider` entries under `sdk.previewer.` synchronized by `SdkExtensionPreviewRegistrySynchronizer`.
- **`PreviewSession` & `PreviewSessionState`** (`AssetStudio.Avalonia/Services/Preview/Pipeline/PreviewSession.cs`, `PreviewContracts.cs`): Tracks 15 lifecycle states (`Idle`, `Resolving`, `VerifyingCapabilities`, `LoadingDependencies`, `Decoding`, `PreparingData`, `BuildingPresentation`, `InitializingResources`, `Active`, `Updating`, `Suspended`, `Cancelling`, `DegradedFallback`, `Failed`, `Disposed`), memory metrics, diagnostics, owned resources, and completion tasks.
- **`PreviewSessionViewModel` & `PreviewSurfaceKind`** (`AssetStudio.Avalonia/ViewModels/PreviewSessionViewModel.cs`): Exposes 26 surface kinds: `None`, `Text`, `Texture`, `Sprite`, `Font`, `Mesh3D`, `Animation3D`, `Animation2D`, `Avatar`, `Material`, `Audio`, `Video`, `Shader`, `MonoBehaviour`, `AnimatorGraph`, `Prefab`, `UiCanvas`, `ParticleSystem`, `ComputeShader`, `SpriteAtlas`, `Terrain`, `UiToolkit`, `Live2D`, `Scene3D`, `ExternalMiddleware`, and `ExtensionPlugin`.
- **`AsyncPreviewRequestCoordinator` & `PreviewLifecycleCoordinator`** (`AssetStudio.Avalonia/Services/Preview/PreviewLifecycleCoordinator.cs`): Delegate cancellation to `GenerationCancellationGate` and coalesce single-flight preview sessions by `PreviewAssetIdentity`.
- **Platform audio backends**: `PlatformAudioBackendFactory` (`AssetStudio.Avalonia/Services/Audio/PlatformAudioBackendFactory.cs`) selects OS-appropriate PCM and streaming audio backends with graceful null fallback in headless environments:
  - Windows: `WinMM` -> `OpenAL`
  - Linux: `OpenAL` -> `PulseAudio` (`PulseAudioPcmSink`, which also serves PipeWire desktops via `pipewire-pulse`) -> `ALSA` (`AlsaPcmSink`)
  - macOS: `CoreAudio` (`CoreAudioPcmSink`) -> `OpenAL`
- **Streaming audio/video & immediate teardown**: `IAudioPcmStream` (`FFmpegAudioPcmStream` in `AssetStudioUtility/Multimedia/FFmpegAudioPcmStream.cs` and `WavPcmStream`) feeds `PcmRingBuffer` (`AssetStudioUtility/Multimedia/PcmRingBuffer.cs`) and `BufferedPcmAudioPlayer` (`AssetStudio.Avalonia/Services/Audio/BufferedPcmAudioPlayer.cs`), streaming ~20 ms pooled chunks directly to the active sink without duplicating full PCM buffers (`LoadStream` clears `_pcmData`). `MultiresolutionWaveform` (`AssetStudioUtility/Multimedia/MultiresolutionWaveform.cs`) builds hierarchical `WaveformBucket` levels incrementally via `BuildFromPcmStream`. `VideoFrameBufferPool` (`AssetStudioUtility/Multimedia/VideoFrameBufferPool.cs`) reuses decoded thumbnail frames, while `FFmpegVideoStreamDecoder` (`AssetStudioUtility/Multimedia/FFmpegVideoStreamDecoder.cs`) and `FFmpegHardwareAccelProbe` (`AssetStudioUtility/Multimedia/FFmpegHardwareAccel.cs`) attempt hardware-accelerated decode, cache failed codec/device pairs, and fall back to software decode. `AudioPlaybackService`, `AudioVideoPreviewCoordinator`, and `VideoPlayerTeardownQueue` cancel stale loads and tear down native players off the UI thread; `VideoPlayerControl.ShutdownSharedTeardownQueueAsync` drains the shared queue on application exit.

```mermaid
sequenceDiagram
    participant Host as "Host / ViewModel"
    participant Coord as "PreviewLifecycleCoordinator / GenerationCancellationGate"
    participant Runner as "PreviewPipelineRunner (9 stages)"
    participant Pool as "SharedPreviewDevicePool"
    participant Sess as "PreviewSession"

    Host->>Coord: Request preview (PreviewAssetIdentity)
    Coord->>Sess: Cancel & dispose superseded session
    Coord->>Sess: Begin or coalesce PreviewSession
    Coord->>Runner: ExecuteAsync(request, capabilities, surfaceHost)
    Runner->>Sess: Resolving .. BuildingPresentation
    Runner->>Pool: Acquire shared device lease (if GPU)
    Runner->>Sess: InitializingResources .. Active / Updating
    Runner->>Sess: Completed (PreviewExecutionResult)
    Host->>Coord: Supersede / Clear / Close
    Coord->>Sess: Cancel, release device lease & dispose OwnedResourceScope
```

## 10. Rendering Pipeline

- **Backend selection**: `ShaderPreviewRendererFactory` (`AssetStudio.Avalonia/Services/ShaderPreviewRendererFactory.cs`) honors `ASSETSTUDIO_SHADER_BACKEND` (`d3d11`, `vulkan`, `opengl`, `d3d12`, `metal`) and selects `IShaderPreviewDevice` (`ShaderPreviewGpuContracts.cs`) using `ShaderPreviewBackendSupport` (`Unavailable`, `Software`, `OffscreenOnly`, `HardwarePresentation`). `ShaderPreviewBackendKind` defines `Direct3D11`, `OpenGL`, `Vulkan`, `Direct3D12`, and `Metal`; the built-in registered backends are **Direct3D 11** (`D3D11PreviewDevice`), **Vulkan** (`VulkanPreviewDevice`), and **OpenGL Core** (`OpenGlPreviewDevice`), with partial extension hooks (`RegisterDirect3D12Backend`, `RegisterMetalBackend`) for future backends. Native SPIR-V programs require Vulkan. Default selection prefers hardware `Direct3D11 -> Vulkan -> Direct3D12 -> OpenGL` on Windows and `Vulkan -> Metal -> OpenGL` elsewhere, falling back to software `OpenGL` when available.
- **Viewport host**: `MeshPreviewControl : OpenGlControlBase` (`AssetStudio.Avalonia/MeshPreviewControl*.cs`) renders meshes, native shader previews, Scene 3D overlays, gizmos, picking, and walk-mode character interaction.
- **Scene assembly & rendering**: `Scene3DSceneBuilder` (`AssetStudio.Avalonia/Services/Scene3DPreviewService.cs`), `Scene3DStreamingSceneAssembler` (`AssetStudio.Avalonia/Services/Scene3DStreamingSceneAssembler.cs`), `SceneRenderingCoordinator` (`AssetStudio.Avalonia/Services/Scene3D/SceneRenderingCoordinator.cs`), and `SceneRendererBuiltinShaders` (`AssetStudio.Avalonia/Services/SceneRendererBuiltinShaders.cs`) assemble streaming geometry, materials, lighting, and queued shader uploads.
- **RenderGraph**: `AssetStudio.Avalonia/Services/RenderGraph/` contains `RenderGraphPassAnalysis`, `RenderGraphBarrierPlanner`, and `RenderGraphResourcePool` for pass ordering, transition planning, and transient resource reuse.
- **Walk Mode**: Controlled via `Scene3DPreviewViewModel.IsWalkModeEnabled` / `CanUseWalkMode`, `MeshPreviewControl.IsWalkModeActive`, and persisted camera toggle `WorkspaceTabScene3DState.IsThirdPersonWalkCamera` (`AssetStudio.ProjectStorage/WorkspaceTabModels.cs`).
- **SRP providers** (`AssetStudio.Avalonia/Services/Pipelines/`): `IRenderPipelineProvider` implemented by `BuiltInRenderPipelineProvider`, `UrpRenderPipelineProvider`, `HdrpRenderPipelineProvider`, and `CustomSrpFallbackProvider` (plus deferred lighting, LTC LUT, frame/volume settings, and post-FX helpers).
- **Shader translation & SPIR-V**: `DxbcToGlslTranslator` (`Services/Dxbc/`), `DxilToSpirVTranslator` (`Services/Dxil/`), `VulkanDxbcToSpirVTranslator`, `VulkanShaderTranslator` (`Services/Vulkan/`), and `Services/SpirV/` (`SpirVModuleBuilder`, `SpirVConstants`, `SpirVDescriptorBindings`, `SpirVBinaryValidator`, `SpirVExternalValidator`, `SpirVTranslationDiagnostics`).
- **Shader caching & background compilation**: `ShaderArtifactShareHub` (`AssetStudio.Avalonia/Services/Shaders/Caching/ShaderArtifactShareHub.cs`) coordinates `SingleFlightCache` slots for immutable SPIR-V, GLSL graphics/compute, DXIL module, validation, and reflection artifacts. `PersistentShaderDiskCache` (`AssetStudio.Avalonia/Services/Shaders/Caching/PersistentShaderDiskCache.cs`) persists translated shader/pipeline artifacts in a checksummed v1 envelope (magic `0x43535341u`) with 16 write-lock stripes, a single-reader unbounded background `Channel` writer, and atomic temp + `Flush(flushToDisk: false)` + `File.Move` writes. Key contracts in `ShaderCacheKeyContracts.cs` (`ShaderCacheCodeFingerprint`, `ShaderCacheHardwareFingerprint`, `ShaderCacheCapabilityFingerprint`, `ShaderCacheInvalidationStamp`, `ShaderVariantCacheKey`, `ShaderTranslationCacheKey`, and stage-specific keys) cover content, backend, translator version, shader model, entry point, keywords, defines, pipeline, pass, render state, extensions, hardware, and driver versions. Vulkan driver pipeline caches persist atomically with `flushToDisk: true` via `VulkanPipelineCacheStorage` (`AssetStudio.Avalonia/Services/Vulkan/VulkanPipelineCacheStorage.cs`). `Scene3DShaderViewWorker` (`AssetStudio.Avalonia/Services/Scene3DShaderViewWorker.cs`) runs a dedicated GPU thread with four lanes (`_presentLifecycleQueue`, `_interactiveQueue`, `_uploadQueue`, `_backgroundCompileQueue`) to keep shader compilation off the UI thread.
- **Zero-copy Vulkan & software/Skia paths**: On compatible OpenGL viewports, `MeshPreviewControl.VulkanInterop.cs` bridges Vulkan output via `VulkanGlZeroCopyInterop` (external memory and semaphore interop, falling back deterministically after `VulkanZeroCopyMaxConsecutiveFailures = 3`). Software GPU paths are supported by `OpenGlOffscreenContext` (`LIBGL_ALWAYS_SOFTWARE` / `ASSETSTUDIO_OPENGL_SOFTWARE`) and `VulkanPreviewDevice` (`forceSoftware` when probed as `Software`). Interactive 2D viewports (`UiCanvasPreviewControl`, `ParticlePreviewCanvasControl`) render directly with SkiaSharp via `ISkiaSharpApiLeaseFeature`, alongside CPU SkiaSharp thumbnail/channel-packing utilities.

```mermaid
flowchart LR
    PREP["Scene3DSceneBuilder / StreamingSceneAssembler"] --> SRP["IRenderPipelineProvider (Built-In / URP / HDRP / CustomFallback)"]
    SRP --> TRANS["Shader Translators (DXBC-GLSL / DXIL-SPIR-V / Vulkan)"]
    TRANS --> RG["RenderGraph (PassAnalysis / BarrierPlanner / ResourcePool)"]
    RG --> COORD["SceneRenderingCoordinator"]
    COORD --> D3D["Direct3D 11"]
    COORD --> VK["Vulkan (incl. VulkanGlZeroCopyInterop)"]
    COORD --> GL["OpenGL Core (hardware / software)"]
    PREP --> SKIA["SkiaSharp 2D Viewports & CPU Paths"]
```

## 11. Export Pipeline

- **Orchestration**: `AssetExportService` (`AssetStudio.Modding/AssetExportService.cs`), `ExportCoordinator` (`AssetStudio.Avalonia/Services/Export/ExportCoordinator.cs`), `BatchExportEngine` & `ExportPresetLibrary` (`AssetStudioUtility/BatchExport/`), and `AssetStudio.CLI` (`CliRunner`, `CliAssetExporter`) share unified reporting via `ExportReport`, `IExportReportSummary`, `ExportOutcomeStatus`, `ExportItemOutcome`, and `ExportDiagnostic` (`AssetStudioUtility/ExportReport.cs`). Single-asset failures are isolated as diagnostics so batch exports continue exporting remaining items.
- **Streaming batch pipeline & locality**: `BatchExportEngine` runs `BoundedStagedPipeline.RunAsync` backed by `ByteBackpressureGate` (FIFO byte accounting that still grants admission when `_inFlightBytes == 0` to avoid oversized-item deadlock), computes storage-media-aware stage concurrency via `AdaptivePipelineConcurrency` (consulting `StorageVolumeProfiler`, `GlobalWorkloadCoordinator`, and `MemoryBudgetTracker`), and groups reads via `OrderBySourceLocality` (by `SerializedFile` reference and ascending `ByteStart`). `SharedExportAssetCache` (`AssetStudioUtility/BatchExport/SharedExportAssetCache.cs`) shares decoded dependencies across related exports using a 25%/75% SLRU with in-flight coalescing. `BatchExportManifestJournal` (`AssetStudioUtility/BatchExport/BatchExportManifestJournal.cs`) appends incremental `.journal.ndjson` deltas and atomically compacts to the v1 manifest; JSON and UnityYAML outputs stream incrementally via `Utf8JsonWriter` and `StreamWriter`.
- **`ModelConverter` (`AssetStudioUtility/`, 11 partials)**: `ModelConverter.cs`, `.Animations.cs`, `.MaterialInputs.cs`, `.MaterialParameters.cs`, `.Materials.cs`, `.MaterialSurface.cs`, `.MaterialTextureBindings.cs`, `.MeshCombining.cs`, `.SceneMeshPlan.cs`, `.Skeleton.cs`, and `.StaticMeshBuilder.cs`.
- **`GltfExporter` (`AssetStudioUtility/`, 8 partials)**: `GltfExporter.cs`, `.Animations.cs`, `.Buffers.cs`, `.Materials.cs`, `.Meshes.cs`, `.Serialization.cs`, `.Skinning.cs`, and `.VertexAttributes.cs`. `GltfExporter` itself writes glTF 2.0 / GLB v2 output directly without calling validation internally, while `Gltf2StructuralValidator` (`AssetStudioUtility/Gltf2Validator.cs`) is invoked both in automated tests and post-export during runtime interchange/batch exports via `ModelOutputValidation.Inspect` (`ModelInterchangeExporter.Export` and `BatchExportEngine` when `ModelExportProfile.ValidateOutput` is `true`, the default).
- **Other exporters**: `FbxSharpieExporter` (`AssetStudioUtility/FbxSharpieExporter.cs`), `HdrTextureExporter` (`AssetStudioUtility/HdrTextureExporter.cs`), and `FFmpegAudioTranscoder` (`AssetStudioUtility/FFmpegAudioTranscoder.cs`).
- **Scene & Unity project export (`AssetStudioUtility/SceneExport/`)**:
  - `SceneGlbExporter` (2 partials: `SceneGlbExporter.cs`, `SceneGlbExporter.Session.cs`).
  - `UnityProjectExporterService` (11 partials: `.cs`, `.AdditiveAndTimeline.cs`, `.Animator.cs`, `.ComponentRegistration.cs`, `.ComputeShaders.cs`, `.PrefabsAndComponents.cs`, `.ProjectWriter.cs`, `.SrpMaterials.cs`, `.TerrainNative.cs`, `.UiAndParticles.cs`, `.Yaml.cs`, alongside `UnityProjectGuidUtility.cs`).

```mermaid
flowchart TD
    GUI["GUI (MainWindow.Export.cs / ExportCoordinator)"] --> ENGINE["BatchExportEngine & AssetExportService"]
    CLI["CLI (CliRunner / CliAssetExporter)"] --> ENGINE
    PRESET["ExportPresetLibrary"] --> ENGINE
    ENGINE --> MC["ModelConverter (11 partials)"]
    ENGINE --> OTHER["HdrTextureExporter / FFmpegAudioTranscoder"]
    MC --> GLTF["GltfExporter (8 partials)"]
    MC --> FBX["FbxSharpieExporter"]
    MC --> SGLB["SceneGlbExporter (SceneExport/)"]
    MC --> UPE["UnityProjectExporterService (11 partials, SceneExport/)"]
    GLTF --> REP["ExportReport / IExportReportSummary + ExportDiagnostic"]
    FBX --> REP
    SGLB --> REP
    UPE --> REP
    OTHER --> REP
```

## 12. Editing Pipeline

All legacy and modern container editing flows share a single version-preserving pipeline in `AssetStudio/Editing/`:

| Component | File | Responsibility |
| --- | --- | --- |
| `UnityFormatProfile` | `AssetStudio/Editing/UnityFormatProfile.cs` | Resolves versioned `SerializedFile` header/offset/PathID/TypeTree rules and asset binary layouts. |
| `TypeTreeSerializer` | `AssetStudio/Editing/TypeTreeSerializer.cs` | Reads and bit-exact writes recursive legacy and flat blob TypeTrees (LE and BE). |
| `EditFormatCapabilities` | `AssetStudio/Editing/EditFormatCapabilities.cs` | Low-level container signature, version, endianness, and format compatibility gates. |
| `AssetEditCapabilityRegistry` / `ContainerEditCapabilityMatrix` | `AssetStudio/Editing/StructuredEditModel.cs` | Evaluates per-class read/write capability diagnostics prior to mutation. |
| `SerializedFileObjectPatcher` | `AssetStudio/Editing/SerializedFileObjectPatcher*.cs` | Splices objects while preserving metadata placement, TypeTrees, alignment, and SHA-256 identity of unaffected objects. |
| `BundleRepackDispatcher` | `AssetStudio/Editing/BundleRepackDispatcher.cs` | Preserves container signature, version, and compression codec across `UnityFsBundleRepacker` and `LegacyBundleRepacker`. |
| `UnityFsBundleRepacker` | `AssetStudio/Editing/UnityFsBundleRepacker*.cs` | Streaming repacker for `UnityFS` (`v6-v9`) and `v6` `UnityWeb`/`UnityRaw`/`TuanjieWeb` signatures supporting `None`, `LZMA`, `LZ4`, `LZ4HC`, `Zstd`, 64-bit offsets (including explicit 64-bit block offsets), and reversible re-encryption. |
| `LegacyBundleRepacker` | `AssetStudio/Editing/LegacyBundleRepacker.cs` | Streaming repacker for single-level `UnityRaw`/`UnityWeb` v1–v4 bundles with fail-closed validation on unsupported layouts. |
| `EditRoundTripVerifier` | `AssetStudio/Editing/EditRoundTripVerifier.cs` | Reopens original and patched containers in fresh `AssetsManager` instances to verify integrity and untouched object identity. |
| `AssetEditTransaction` / `TransactionalWriteJournal` | `AssetStudio/Editing/AssetEditTransaction.cs`, `TransactionalWriteJournal.cs` | Crash-safe multi-file write-ahead journal with sibling temp staging, pre-commit verification, optimistic SHA-256 checks, backups, atomic replacement, rollback, and recovery. |
| `ModPatchManager` / `ModHistoryStore` | `AssetStudio/Editing/ModPatchManager.cs`, `ModHistoryStore.cs` | Patch package management and persistent editing history. |

Higher-level orchestration lives in `EditedCopyEngine` (`AssetStudio.Modding/EditedCopyEngine.cs`), `ModBatchQueueService` (`AssetStudio.Modding/ModBatchQueueService.cs`), `SemanticGraphService` (`AssetStudio.Modding/`, 4 partials: `.cs`, `.Materials.cs`, `.Animations.cs`, `.AnimationHierarchy.cs`), `EditingCoordinator` (`AssetStudio.Avalonia/Services/Editing/EditingCoordinator.cs`), and `ModdingCoordinator` (`AssetStudio.Avalonia/Services/Editing/ModdingCoordinator.cs`). For multi-asset edits, `BatchAssetEditor` (`AssetStudio/Editing/BatchAssetEditor.cs`) and `ModBatchQueueService` (`GroupBySourceFile()`) apply heterogeneous edits per container in a single repack/re-encryption pass, followed by reopen verification and rollback on failure.

## 13. Async Operations Management

- **`TaskCenterService`** (`AssetStudio.Avalonia/Services/TaskCenterService.cs`): Tracks queued/running/terminal work using `TaskCenterCategory` (`Loading`, `Indexing`, `Preview`, `Export`, `Patching`, `Reconstruction`, `Analysis`, `General`), `TaskCenterState` (`Queued`, `Running`, `Cancelling`, `Completed`, `Cancelled`, `Failed`), `OperationCompletionStrategy` (`CommitIfCurrent`, `DiscardIfStale`, `LatestWinsSupersede`, `PreservePartialOnCancel`), `OperationOutcomeKind` (14 values from `None` through `RecoveryFailed`), and disposable `TaskCenterTaskHandle`.
- **`OperationCoordinator`** (`AssetStudio.Avalonia/Services/Lifecycle/`, 6 partials: `.cs`, `.AnalysisAndAudit.cs`, `.Decryption.cs`, `.DiagnosticsReport.cs`, `.Plugins.cs`, `.ProjectAnalysis.cs`): Coordinates long-running GUI operations with Task Center handles and deferred plugin cleanup.
- **`AsyncTaskObserver`** (`AssetStudio/AsyncTaskObserver.cs`): Observes fire-and-forget or timed-out tasks so exceptions are never silently dropped as unobserved faults.
- **`GUILogger.SuppressInteractivePresentation()`** (`AssetStudio.Avalonia/GUILogger.cs`): Scoped `AsyncLocal<int>` guard suppressing interactive modal/toast presentation inside non-interactive background or test flows.
- **Shared progress/result contracts** (`AssetStudioUtility/OperationLifecycle.cs`): `OperationProgressSnapshot`, `IOperationProgressSink`, and `OperationExecutionResult<T>`.

## 14. Cancellation

- **In-process cooperative cancellation**: `GenerationCancellationGate` (`AssetStudioUtility/OperationLifecycle.cs`) and `ScopedAsyncGate` / `ExecutionContextToken` (`AssetStudio.Avalonia/Composition/ExecutionContextToken.cs`) advance generations atomically, cancel and dispose previous `CancellationTokenSource` instances outside locks, and reject stale completions.
- **Task Center cancellation**: Cancels individual tasks, active sessions (`CancelSessionTasks`), projects (`CancelProjectTasks`), or all active work (`CancelAllActive`), linking into `OperationScope.CancellationToken`.
- **CLI cancellation & exit codes**: `Program.cs` hooks both `Console.CancelKeyPress` and `PosixSignal.SIGTERM` to cancel the shared `CancellationTokenSource` and return exit code `130`. Two exit-code schemes exist in `AssetStudio.CLI`:
  - `CliRunner` export/editing constants (`AssetStudio.CLI/CliRunner.cs`): `0` (Success), `1` (RuntimeError), `2` (InvalidArguments), `3` (PartialFailure), `130` (Cancelled).
  - `CliExitCode` structured automation commands (`AssetStudio.CLI/CliAutomationContracts.cs`): `0` (`Success`), `1` (`RuntimeError`), `2` (`InvalidArguments`), `3` (`InputNotFound`), `4` (`PartialFailure`), `5` (`OverwriteOrPolicyBlocked`), `130` (`Cancelled`). Note that exit code `3` carries different meanings between legacy `CliRunner` exports (`PartialFailure`) and structured commands (`InputNotFound`).
- **Exception normalization**: `DiagnosticExceptionClassifier.IsCancellationException` (`AssetStudio/DiagnosticExceptionClassifier.cs`) identifies cancellation across wrapped exceptions, and `AsyncTaskObserver.HandleAggregateFault` (`AssetStudio/AsyncTaskObserver.cs`) separates cancellation/disposal noise from actionable aggregate faults.

## 15. Failure Recovery

- **Classification & diagnostics** (`AssetStudio/OperationDiagnostics.cs`, `DiagnosticExceptionClassifier.cs`):
  - **12 `AssetOutcomeKind` values**: `Succeeded`, `Partial`, `Canceled`, `Skipped`, `UnsupportedFormat`, `MissingDependency`, `UnavailableResource`, `InvalidData`, `ProcessingFailed`, `DeviceFailed`, `IoFailed`, `RecoveryFailed`.
  - **27 `AS_*` `AssetDiagnosticCode` constants**: `AS_READ_TRUNCATED`, `AS_READ_FAILED`, `AS_DECOMPRESS_LIMIT_EXCEEDED`, `AS_DECOMPRESS_CORRUPT`, `AS_FORMAT_UNSUPPORTED`, `AS_VERSION_INCOMPATIBLE`, `AS_NESTING_DEPTH_EXCEEDED`, `AS_NESTED_VOLUME_EXCEEDED`, `AS_OBJECT_BOUNDS_EXCEEDED`, `AS_TYPETREE_DEPTH_EXCEEDED`, `AS_TYPETREE_MISSING`, `AS_REFERENCE_UNRESOLVED`, `AS_DECODE_FAILED`, `AS_OPERATION_CANCELED`, `AS_WRITE_FAILED`, `AS_LIMIT_EXCEEDED`, `AS_DISK_SPACE_INSUFFICIENT`, `AS_OPERATION_SKIPPED`, `AS_DEPENDENCY_MISSING`, `AS_RESOURCE_UNAVAILABLE`, `AS_PERMISSION_DENIED`, `AS_INVALID_DATA`, `AS_DEVICE_FAILED`, `AS_DEVICE_LOST`, `AS_RECOVERY_FAILED`, `AS_MEMORY_PRESSURE`, `AS_TIMED_OUT`.
- **Failure isolation**: Missing assets, unreadable containers, or single-item conversion failures emit scoped diagnostics and skip/mark only the affected item rather than aborting batches or invalidating healthy project sessions.
- **Session recovery**: `SessionRecoveryService` and `SessionRestorePlan` restore persisted project/tab state after crashes or restarts.
- **Catalog backups**: `AddressablesCatalogUpdater` (`AssetStudio/Editing/AddressablesCatalogUpdater.cs`) creates `.bak` backups by default (`CreateBackup = true`) before overwriting catalogs and companion hashes.
- **Transactional write recovery**: `TransactionBackupMode` (`Required`, `Optional`, `Disabled`) and `TransactionBackupPolicy` (`Default`, `OptionalDefault`, `DisabledTransientOnly`) govern backup retention while protecting backups referenced by incomplete or unreadable journals. `AssetEditTransaction.RecoverIncompleteTransactionsAsync` returns a `TransactionRecoveryReport` and is exposed directly via `AssetStudio.CLI tx-recover --journal-dir <dir> [--apply] [--format text|json]`.

## 16. Extensibility

- **`AssetStudio.Sdk` & type forwarding**: Defines public plugin contracts (`IAssetStudioExtension`, `IExtensionAnalyzer`, `IExtensionAssetExporter`, `IExtensionContainerReader`, manifest/permission/API version records, buffer/stream leases). `AssetStudioUtility` preserves binary compatibility with 51 `[assembly: TypeForwardedTo]` forwarders pointing to `AssetStudio.Sdk`.
- **In-process loading & runtime management**: `PluginAssemblyLoader` and collectible `PluginAssemblyLoadContext` (`AssetStudioUtility/Extensions/PluginAssemblyLoader.cs`) share the host `AssetStudio.Sdk` identity across isolated contexts. `PluginRuntimeManager` (`AssetStudioUtility/Extensions/PluginRuntimeManager.cs`) and `ExtensionRegistry` (`AssetStudioUtility/Extensions/ExtensionHostAndRegistry.cs`) manage discovery, verification, lifecycle, and active registrations.
- **Out-of-process JSON-RPC worker**: `ProcessJsonRpcExtensionRunner` (`AssetStudioUtility/Extensions/ExtensionHostAndRegistry.cs`) spawns `AssetStudio.CLI plugin-worker --jsonrpc-stdio` (`CliPluginWorkerHost`). Wire messages use the typed JSON-RPC 2.0 contract in `ExtensionWorkerProtocol` (`AssetStudioUtility/Extensions/ExtensionWorkerProtocol.cs`, `CurrentProtocolVersion = 1`, accepting omitted `protocolVersion` for backward compatibility and rejecting versions `< 1` or `> 1`).
- **Preview & format adapters**: GUI previewer plugins register into `PreviewProviderRegistry` via `SdkExtensionPreviewProviderAdapter` (`sdk.previewer.` prefix). Host applications embedding `AssetStudio` can supply custom container/format adapters implementing `AssetStudio.Scripting.V1.IAssetFormatAdapter`.

## 17. Memory Management, Budgets & VRAM Residency

- **OS & container sensing**: `SystemMemorySensor` (`AssetStudio/Memory/SystemMemorySensor.cs`) collects host and container memory signals from Windows `GlobalMemoryStatusEx` and Job Object limits, Linux `/proc/meminfo`, cgroup v1/v2 (`memory.max`, `memory.high`, `memory.current`), and `/proc/pressure/memory` PSI, alongside `GC.GetGCMemoryInfo()`, `Process.WorkingSet64`, temp-disk free space, and optional GPU telemetry with UMA overlap avoidance.
- **Adaptive pressure coordination**: `AdaptiveMemoryCoordinator` (`AssetStudio/Memory/AdaptiveMemoryCoordinator.cs`, `AdaptiveMemoryModels.cs`) classifies state across `Normal`, `Moderate`, `Elevated`, `Critical`, and `Recovery` using `MemoryPressurePolicy.Default` hysteresis (`Moderate` 0.65/0.55, `Elevated` 0.78/0.68, `Critical` 0.90/0.80, 5 s de-escalation stabilization, 8 s recovery cooldown). It emits `MemoryAdaptiveDirectives` for parallelism scaling, prefetch scaling, and temp-disk spill, and pushes pressure updates to `GlobalWorkloadCoordinator`.
- **Category budgets & legacy OS guard**: `MemoryBudgetPolicy` / `MemoryBudgetTracker` (`AssetStudio/MemoryBudgetPolicy.cs`) account across 23 distinct `MemoryBudgetCategory` buckets (`MemoryBudgetCategories.DistinctCount = 23`), granting `WorkPriority.Interactive` priority over `Batch` with fairness quantum `8`. `AssetMemoryPressure` (`AssetStudio/Loading/AssetMemoryPressure.cs`) honors `ASSETSTUDIO_MEMORY_LIMIT_PERCENT` (default `90`) and trims caches or runs compacting GC only under real OS memory pressure.
- **Post-close reclamation**: `ProjectSessionMemoryReclaimer` (`AssetStudio.Avalonia/Services/ProjectSessionMemoryReclaimer.cs`) clears shared process-wide caches only when no active `ProjectSessionScope` remains, calls `SqliteConnection.ClearAllPools()`, runs two compacting Gen2 collections with `GCLargeObjectHeapCompactionMode.CompactOnce`, and invokes Windows `SetProcessWorkingSetSizeEx` (no-op on non-Windows).
- **VRAM telemetry & residency**: `GpuMemoryTelemetryHub` (`AssetStudio.Avalonia/Services/GpuMemoryTelemetryHub.cs`) tracks live devices via `WeakReference`, deduplicates shared adapter heaps by `AdapterLuid` to avoid UMA double-counting, and dispatches `TrimAllDevices`. Backend probes use D3D11 `IDXGIAdapter3.QueryVideoMemoryInfo` + `TrimDxgiDevice`, Vulkan `VK_EXT_memory_budget` + `VulkanPreviewDevice.TrimUnusedMemory`, and OpenGL `GL_NVX_gpu_memory_info` / `GL_ATI_meminfo` + `OpenGlResourceTable.TrimUnusedMemory`. `GpuResidencyManager` (`AssetStudio/Memory/GpuResidencyManager.cs`) evicts resources progressively by visibility, selection, camera distance, and age while protecting pinned entries. `SharedPreviewDevicePool` reuses idle GPU devices, `RenderGraphResourcePool` shrinks oversized buffers with `DefaultOversizedShrinkHysteresisFrames = 30`, and `VulkanResourceRetirement` destroys retired objects after fence completion.

## 18. Multi-Level Caching & Storage Management

- **Unified registry**: `CacheCoordinatorRegistry.Default` (`AssetStudio/Caching/CacheCoordinatorRegistry.cs`, `CacheContracts.cs`) coordinates all 18 `CacheCategory` buckets (`Metadata`, `Sqlite`, `Sidecar`, `TypeTree`, `DecompressedBundle`, `MaterializedObject`, `Texture`, `Thumbnail`, `Mesh`, `Geometry`, `Shader`, `Pipeline`, `Animation`, `Audio`, `Video`, `Scene3D`, `Reference`, `Snapshot`) using 192-byte padded thread-id-sharded counters, weak `ICacheParticipant` registrations, and granular `InvalidateBySource`, `InvalidateByProject`, and `TrimAllToFraction` operations.
- **Scan-resistant SLRU & stampede protection**: `ScanResistantCache` (`AssetStudio/Caching/ScanResistantCache.cs`) partitions capacity into 25% probation and 75% protected segments, promotes on `>= 2` accesses or `CachePriority.High`, inspects an 8-entry victim tail skipping pinned entries, scores recency/frequency/size/rebuild cost/priority, maintains reverse source/project/dependency indices, and uses invalidation epochs to prevent stale repopulation (unbounded when budget is `0`). `SingleFlightCoalescer` (`AssetStudio/Caching/SingleFlightCoalescer.cs`) coalesces concurrent misses, cancels shared CTS instances only when the last waiter cancels, and never poisons the cache on fault.
- **Persistent tiers**: `MultiLevelThumbnailStore` (`AssetStudio.Avalonia/Services/AssetGalleryThumbnailService.cs`) layers L1 metadata, L2 `PersistentThumbnailCache` (`thumbnails.db` + `blobs/`), L3 compressed RAM SLRU, and L4/L5 `ThumbnailResidencyPool`. `DecompressedBundleCache` (`AssetStudio/DecompressedBundleCache.cs`) uses a 64-stripe lock and atomic `.tmp` + `manifest.json` + `.ready` commits. `SQLiteProjectIndexCache` (`AssetStudio.Indexing/SQLiteProjectIndexCache.cs`) configures WAL mode with `page_size = 8192`, `journal_size_limit = 67108864` (64 MiB), `mmap_size = 268435456` (256 MiB), and `PRAGMA wal_checkpoint(TRUNCATE)` on close.
- **Storage routing, budgets & safe cleanup**: `TempStorageRouter` (`AssetStudio/Storage/TempStorageRouter.cs`) resolves configured cache/temp roots and performs automatic spillover across ready fixed drives sorted by descending free space. `StorageBudgetOptions` (`AssetStudio/Storage/StorageConfiguration.cs`) defaults all byte quotas to `0` (unset/adaptive). `SafeStorageCleaner` (`AssetStudio/Storage/SafeStorageCleaner.cs`) enforces `.assetstudio-storage-owner.json` ownership markers, canonical path confinement, reparse-point rejection, PID liveness checks, and strict protection of user data, backups, presets, and active workspaces.

## 19. Adaptive Concurrency & Scheduling

- **Global workload coordinator**: `GlobalWorkloadCoordinator` (`AssetStudio/Scheduling/GlobalWorkloadCoordinator.cs`, `WorkloadContracts.cs`) schedules across 6 `WorkloadKind` lanes (`CpuBound`, `IoBound`, `MemoryBound`, `GpuBound`, `LatencySensitive`, `Background`) and 5 `WorkloadPriority` levels (`Speculative`, `Background`, `Normal`, `High`, `Interactive`), honoring OS processor affinity via `DetectEffectiveCpuCores()`.
- **UI priority without starving throughput**: Interactive UI priority relies on queue ordering and dynamic headroom reserved only while interactive waiters are pending (`min(queuedInteractive, cores - 1)`), with anti-starvation fairness quantum `8` and no permanently reserved idle cores. Memory-pressure scaling reduces non-interactive admission while allowing interactive work to bypass scale-down.
- **Storage-aware IO & nesting control**: `StorageVolumeProfiler` (`AssetStudio/IO/StorageVolumeProfiler.cs`) detects underlying media and registers per-volume `IoBound` concurrency (`NvmeSsd` 4..16, `SataSsd` 2..8, `Hdd` 1, `ExternalRemovable` 2, `Network` 2..4). Nesting collapse prevents oversubscription across nested parallel loops while still exposing spare capacity.
- **Lock partitioning & queues**: `PriorityWorkQueue` (`AssetStudio/Scheduling/PriorityWorkQueue.cs`) provides optional bounded or unbounded (`capacity = 0`) 5-level priority queuing. `StripedLock` and `PartitionedConcurrentCache` (`AssetStudio/Scheduling/StripedLock.cs`) use 64 power-of-two stripes/shards with ascending lock acquisition. `ResourceAccessCoordinator` (`AssetStudio/ResourceAccessCoordinator.cs`) provides 64-shard keyed sync/async reader-writer locks, and `AssetLoadConcurrency` (`AssetStudio/Loading/AssetLoadConcurrency.cs`) caches env-configured lazy load/read thread budgets.

## 20. Lazy Startup, Deterministic Shutdown & Performance Observability

- **Lazy wiring & CLI isolation**: `ApplicationCompositionRoot` wraps major services in `Lazy<T>` singletons, startup update checks are deferred by 900 ms, GPU devices are created on demand, and `FFmpegRuntime`, `SkiaGraphicsLifecycle`, and `PluginRuntimeManager` initialize only on first use. `AssetStudio.CLI` holds zero direct GUI, GPU, FFmpeg, or audio package references and zero Avalonia/OpenTK/Vulkan/OpenAL dependencies (transitive `AssetStudioUtility` references such as `SkiaSharp` and `FFmpegVideoPlayer.Core` remain uninitialized unless explicitly used).
- **Progressive restore & deterministic shutdown**: `SessionRecoveryCoordinator` (`AssetStudio.Avalonia/Services/Settings/SessionRecoveryCoordinator.cs`) restores the active session and active tab first, deferring inactive tabs and sessions until selected. `TabSuspensionCoordinator` tracks quiescence status across timers, render loops, streams, and media players. On exit, `App.OnDesktopExit` invokes the 13-stage `ResourceLifetimeCoordinator` teardown (`GpuPresentationShutdownTimeout = 5 s`), drains `VideoPlayerControl.ShutdownSharedTeardownQueueAsync()`, disposes composition scopes, and calls `ManagedChildProcessRegistry.KillAll()`.
- **Build & runtime configuration**: Projects target `.NET 11` (`net11.0`) with `LangVersion=latest`, `runtime-async=on`, `TreatWarningsAsErrors=true`, and `Nullable=enable`. `AssetStudio.Avalonia` and `AssetStudio.CLI` use default .NET GC, tiered compilation, dynamic PGO, and ThreadPool settings without custom `.csproj` overrides; only `tools/AssetStudio.Fuzzing` sets `ServerGarbageCollection=false`, `ConcurrentGarbageCollection=false`, and `InvariantGlobalization=true`.
- **Performance observability**: `AssetStudio/Performance/` houses `PerformanceMetricsHub` (disabled by default with an immediate-return fast path, ref-counted `BeginDetailedSession()` leases, 64-byte padded IO shards, and `StreamingDurationAccumulator` log2 histograms). `PerformanceMetricSnapshot` captures 14 structured domains (`Ram`, `Vram`, `MemoryPressure`, `BudgetsByCategory`, `Objects`, `ResidentResources`, `FileHandles`, `IoActivity`, `Queues`, `ActiveOperations`, `Caches`, `LoadingTimes`, `ExportTimes`, `FrameTimes`). `PerformanceRegressionReport` (schema v1, `IsSanitized = true`) powers `PerformanceDiagnosticsWindow` (Debug menu, Task Center, and Command Palette) as well as CLI `perf-report`, `--perf-report`, and `diagnostics-report --include-perf`, with zero external telemetry.
