# Reproducible Synthetic Benchmarks

AssetStudio includes a self-contained, 100% synthetic benchmark suite designed to track indexing, cache reopen, preview extraction, batch export throughput, memory footprint, and cache disk usage across commits and machines without requiring any proprietary or external game assets.

## Design Goals

- **100% synthetic and portable:** Every Unity serialized file (Format 22) and test mesh is generated deterministically in temporary storage at runtime and removed automatically after the run.
- **Cold vs. warm cache comparison:** Each iteration explicitly clears the temporary cache before cold indexing and reopens from disk with fresh SQLite and `ProjectIndex` instances to measure genuine warm-start performance.
- **Statistical dispersion:** Every stage runs configurable warm-up rounds followed by multiple measured iterations, reporting **median**, **min**, **p95**, **p99**, **max**, **interquartile range (IQR)**, and per-operation managed allocation bytes when measured.
- **Strict output integrity verification:** Every batch export iteration parses the structured CLI `ExportReport` JSON and verifies exact exported file counts, zero failures, and **byte-exact equality** for every exported asset.

## What Is Measured

| Stage | Description |
| --- | --- |
| **Cold scan + index + cache write** | `ProjectScanner.ScanFolder` + lazy `AssetsManager.LoadFolder` + `SQLiteProjectIndexCache.SaveIndexCache` (SQLite database + verified mmap `.idx` sidecar). |
| **Warm reopen (scan + cache load)** | Fresh `ProjectScanner.ScanFolder` + deterministic folder signature + `SQLiteProjectIndexCache.LoadIndexCacheIntoProjectIndex` using a fresh cache instance and empty `ProjectIndex`. |
| **Warm cache load only** | Isolated timing of `LoadIndexCacheIntoProjectIndex` from the warm on-disk SQLite and `.idx` sidecar cache. |
| **First preview geometry extraction** | Synthetic mesh geometry extraction via `MeshPreviewControl.BuildPreviewGeometrySnapshot` plus binary `MeshPreviewGeometryCacheSerializer` round-trip validation. |
| **Batch export (CLI `export --report`)** | End-to-end `AssetStudio.CLI export` over the synthetic dataset with `--report`, followed by byte-exact validation of every exported file. |
| **Memory & disk usage** | Process peak working set, max observed working set, private memory, managed heap delta across warm open, LOH size and fragmentation, process handle count, allocated bytes per operation, OS video memory usage/budget when available, and exact disk breakdown (SQLite `.db` + WAL/SHM, `.idx` sidecar, total cache bytes, exported bytes) via `CacheObservabilityService`. |

## How to Run

### Using the PowerShell script (Windows, Linux, macOS with `pwsh`)

```powershell
pwsh ./scripts/run-benchmarks.ps1
```

Custom dataset scale and iteration counts:

```powershell
pwsh ./scripts/run-benchmarks.ps1 `
    -Configuration Release `
    -Files 16 `
    -AssetsPerFile 50 `
    -MeshCount 16 `
    -WarmupIterations 2 `
    -Iterations 7 `
    -OutputDir ./benchmark-results
```

If the test assembly is already built in `Release` mode, pass `-NoBuild` to skip compilation:

```powershell
pwsh ./scripts/run-benchmarks.ps1 -NoBuild
```

### Using `dotnet test` directly

```bash
dotnet test AssetStudio.Tests/AssetStudio.Tests.csproj -c Release \
  --filter "FullyQualifiedName~SyntheticBenchmarkHarness_RunsEndToEndAndVerifiesIntegrity"
```

Optional environment variables supported by the harness:

| Environment Variable | Default (test) | Script Default | Description |
| --- | ---: | ---: | --- |
| `ASSETSTUDIO_BENCHMARK_FILES` | `4` | `12` | Number of synthetic Unity serialized files generated. |
| `ASSETSTUDIO_BENCHMARK_ASSETS_PER_FILE` | `10` | `40` | Number of `TextAsset` entries per serialized file. |
| `ASSETSTUDIO_BENCHMARK_PAYLOAD_BYTES` | `256` | `256` | Byte length of each synthetic `TextAsset` payload. |
| `ASSETSTUDIO_BENCHMARK_MESHES` | `4` | `12` | Number of procedural grid meshes benchmarked for preview extraction. |
| `ASSETSTUDIO_BENCHMARK_MESH_SUBDIV` | `12` | `16` | Grid subdivisions per axis (`(N+1)^2` vertices, `2*N^2` triangles). |
| `ASSETSTUDIO_BENCHMARK_WARMUP` | `1` | `1` | Warm-up iterations excluded from summary statistics. |
| `ASSETSTUDIO_BENCHMARK_ITERATIONS` | `3` | `5` | Measured iterations included in median / p95 / IQR stats. |
| `ASSETSTUDIO_BENCHMARK_OUTPUT_DIR` | *(unset)* | `./benchmark-results` | When set, writes `benchmark-report.json` and `benchmark-summary.md`. |

## Output Artifacts

When an output directory is configured, each run produces two files:

1. **`benchmark-report.json`** — Machine-readable report containing:
   - `environment`: OS description, CPU architecture, logical processor count, .NET runtime, and build identity (`appVersion`, `displayVersion`, `buildChannel`, `commitHash` via `ExportBuildIdentity`).
   - `dataset`: Exact synthetic file, asset, mesh, vertex, triangle, and iteration specifications.
   - `coldScanAndIndex`, `warmReopenEndToEnd`, `warmCacheLoadOnly`, `firstPreviewGeometry`, `batchExportCli`: Latency and allocation metrics (`BenchmarkMetricStats`: `minMs`, `medianMs`, `meanMs`, `p95Ms`, `p99Ms`, `maxMs`, `iqrMs`, `samplesMs`, plus optional `allocatedBytesPerOperation`, `allocatedBytesMean`, and `allocatedBytesSamples`).
   - `coldToWarmSpeedup`: Ratio of cold median time to warm reopen median time.
   - `resources`: `BenchmarkResourceUsage` telemetry (`peakWorkingSetBytes`, `maxObservedWorkingSetBytes`, `privateMemoryBytes`, `managedHeapBytesBeforeWarmOpen`, `managedHeapBytesAfterWarmOpen`, `managedHeapDeltaBytes`, `largeObjectHeapBytes`, `largeObjectHeapFragmentationBytes`, `processHandleCount`, `allocatedBytesPerOperation`, optional `videoMemoryUsageBytes` and `videoMemoryBudgetBytes`, `sqliteDatabaseBytes`, `mmapSidecarBytes`, `totalCacheBytes`, and `exportedOutputBytes`).
   - `integrity`: Verification pass/fail flag, indexed asset counts, preview mesh verification count, exported file count, byte-exact verified file count, and failed export count.
2. **`benchmark-summary.md`** — Ready-to-share Markdown summary tables (including `P99 (ms)` and `Alloc/op` latency columns) for release notes, pull requests, and regression comparisons.

## Extended Component Benchmark Suite

`RefactoredComponentBenchmarksTests` (`AssetStudio.Tests/RefactoredComponentBenchmarksTests.cs`) complements the core harness with a 13-scenario cold/warm component benchmark covering startup, project open and warm reopen, first preview, Scene3D first frame and per-frame time, shader preparation, single and batch export, and project close teardown:

```bash
ASSETSTUDIO_EXTENDED_BENCH_OUT=./benchmark-results \
  dotnet test AssetStudio.Tests/AssetStudio.Tests.csproj -c Release \
  --filter "FullyQualifiedName~ExtendedBenchmarkSuite_RunsAllRefactoredComponentScenariosWithColdWarmSeparation"
```

Scenarios recorded in exact order:

| Scenario ID | Cache State | What It Measures |
| --- | --- | --- |
| `startup_cold` | Cold | `ApplicationCompositionRoot`, `ProjectSessionScope`, `WorkspaceScope`, `RenderDeviceScope`, and `MainWindowViewModel` initialization. |
| `project_open_cold_index` | Cold | `ProjectScanner.ScanFolder`, lazy `AssetsManager.LoadFolder`, and `SQLiteProjectIndexCache.SaveIndexCache` after clearing cache pools. |
| `project_reopen_warm_cache` | Warm | `ProjectScanner.ScanFolder` and `SQLiteProjectIndexCache.LoadIndexCacheIntoProjectIndex` into a fresh `ProjectIndex`. |
| `first_preview_cold` | Cold | Cold `PreviewPipelineRunner` resolution across synthetic `Texture2D`, `Mesh`, and `Material` assets. |
| `first_preview_warm` | Warm | Warm repeat resolution hitting the populated preview pipeline caches. |
| `scene3d_first_frame_cold` | Cold | Scene3D assembly, fresh graphics device initialization, and first 256×256 frame render. |
| `scene3d_first_frame_warm` | Warm | First frame on a reused initialized renderer with geometry and materials already uploaded. |
| `scene3d_frame_time` | Warm | Steady-state 256×256 frame latency (`P50`/`P95`/`P99`) and `allocatedBytesPerFrame`. |
| `shader_prepare_cold` | Cold | Cold shader preparation and transpilation pass. |
| `shader_prepare_warm` | Warm | Warm shader preparation reusing cached shader artifacts. |
| `export_single` | — | Single-asset `AssetStudio.CLI export` execution. |
| `export_batch` | — | Batch `AssetStudio.CLI export` execution with report verification. |
| `project_close_teardown` | — | 13-stage project close teardown (`ResourceLifetimeCoordinator`) and handle/memory release. |

Optional environment variables: `ASSETSTUDIO_BENCH_WARMUP` (default `1`), `ASSETSTUDIO_BENCH_ITERATIONS` (default `3`), and `ASSETSTUDIO_EXTENDED_BENCH_OUT` (when set, writes `extended-benchmarks.json` and `extended-benchmarks.md` with cold/warm speedups, per-scenario allocations, handles, LOH, and optional OS VRAM / logical GPU buffer, texture, and staging telemetry).

Each report and scenario entry explicitly records its execution mode flags (`Headless`, `SoftwareRendering`, and/or `PhysicalGpu`, combined with `Unit`, `Synthetic`, or `Integration`) alongside `detectedGraphicsBackend` / `backendName` so headless or software-rendered runs are clearly distinguished from physical-GPU measurements.

## Large-Scale Synthetic Profiles

`scripts/run-benchmarks.ps1` runs configurable scale profiles via `LargeScaleBenchmarkProfile_RunsConfiguredProfileAndWritesReport` (`AssetStudio.Tests/LargeScaleBenchmarks/LargeScaleBenchmarkTests.cs`):

```powershell
pwsh ./scripts/run-benchmarks.ps1 `
    -Profile Medium `
    -AssetCount 50000 `
    -LogicalSize 5GB `
    -Layout ResSAndResourceFiles `
    -StorageMode SparseFiles `
    -Seed 0x51A7E5ED00012026 `
    -MaxParallelThreads 1 `
    -OutputDir ./benchmark-results
```

For endurance scale runs, pass `-EnduranceSeconds <seconds>` to override the profile default duration.

| Script Parameter | Environment Variable | Values / Notes |
| --- | --- | --- |
| `-Profile` | `ASSETSTUDIO_SCALE_PROFILE` | `Smoke`, `Small`, `Medium`, `Large`, `Extreme`, `Stress`, or `Endurance` (script default `Legacy` runs the core harness). |
| `-AssetCount` | `ASSETSTUDIO_SCALE_ASSET_COUNT` | Positive integer overriding the profile's asset count tiers (underscores accepted in env var). |
| `-LogicalSize` | `ASSETSTUDIO_SCALE_LOGICAL_SIZE` | Size string with `B`, `K`/`KB`/`KiB`, `M`/`MB`/`MiB`, `G`/`GB`/`GiB`, or `T`/`TB`/`TiB` (binary `1024`-based units). |
| `-Layout` | `ASSETSTUDIO_SCALE_LAYOUT` | One of the 13 `PhysicalLayoutScenario` values below. |
| `-StorageMode` | `ASSETSTUDIO_SCALE_STORAGE_MODE` | `AddressingCapacity`, `SparseFiles`, or `MaterializedThroughput`. |
| `-Seed` | `ASSETSTUDIO_SCALE_SEED` | Unsigned 64-bit decimal or `0x`-prefixed hex seed (default `0x51A7_E5ED_0001_2026`). |
| `-EnduranceSeconds` | `ASSETSTUDIO_SCALE_ENDURANCE_SECONDS` | Non-negative duration override in seconds for the `Endurance` profile. |
| `-OutputDir` | `ASSETSTUDIO_SCALE_OUTPUT_DIR` | Output directory (`scripts/run-benchmarks.ps1` defaults to `./benchmark-results`; direct `dotnet test` falls back from `ASSETSTUDIO_SCALE_OUTPUT_DIR` to `ASSETSTUDIO_BENCHMARK_OUTPUT_DIR`, then `%TEMP%/assetstudio-large-scale-benchmarks`). |
| `-WarmupIterations` / `-Iterations` | `ASSETSTUDIO_BENCHMARK_WARMUP` / `ASSETSTUDIO_BENCHMARK_ITERATIONS` | Override profile warm-up and measured iteration counts when explicitly passed. |
| `-MaxParallelThreads` | *(runner arg)* | Passed to xUnit as `xunit.maxParallelThreads=<n>` (script default `1`). |

### Profile Defaults

| Profile | Asset Count Tiers | Physical Layouts | Logical Size Tiers | Graph Topologies | Storage Mode | Warm-up / Measured |
| --- | --- | --- | --- | --- | --- | ---: |
| `Smoke` | `1K` | `FewFilesManyObjects` | `100 MiB` | `SharedDependencies` | `SparseFiles` | `1 / 1` |
| `Small` | `1K`, `10K` | `FewFilesManyObjects`, `ManyFilesFewObjects`, `ResSAndResourceFiles`, `SplitNFiles` | `100 MiB`, `1 GiB` | `DeepChains`, `CircularDependencies`, `SharedDependencies` | `MaterializedThroughput` | `1 / 3` |
| `Medium` | `10K`, `50K`, `100K` | All 13 | `100 MiB`, `1 GiB`, `5 GiB`, `10 GiB` | All 10 | `SparseFiles` | `1 / 3` |
| `Large` | `100K`, `250K`, `500K`, `1M` | All 13 | `10 GiB`, `25 GiB`, `50 GiB`, `100 GiB` | All 10 | `SparseFiles` | `1 / 2` |
| `Extreme` | `1M`, `2M`, `5M`, `10M` | All 13 | `100 GiB`, `250 GiB`, `500 GiB`, `1 TiB` | All 10 | `AddressingCapacity` | `0 / 1` |
| `Stress` | All 10 (`1K`–`10M`) | All 13 | `1 GiB`, `10 GiB`, `100 GiB`, `1 TiB` | All 10 | `SparseFiles` | `1 / 2` |
| `Endurance` | `50K`, `100K`, `250K` | `FewFilesManyObjects`, `ThousandsOfSmallBundles`, `MultiFolderDistributed`, `ResSAndResourceFiles` | `1 GiB`, `10 GiB` | `SharedDependencies`, `CircularDependencies`, `HighlyReusedSubgraphs` | `SparseFiles` | `1 / 5` (`300s`) |

### Coverage Matrix

- **10 asset count tiers (`AssetCountPreset`):** `1K`, `10K`, `50K`, `100K`, `250K`, `500K`, `1M`, `2M`, `5M`, `10M`.
- **13 physical layouts (`PhysicalLayoutScenario`):** `FewFilesManyObjects`, `ManyFilesFewObjects`, `ThousandsOfSmallBundles`, `GiantIndividualBundles`, `DeeplyNestedDirectories`, `RepeatedFileNames`, `RepeatedContainers`, `DuplicateCabs`, `MultiFolderDistributed`, `SharedExternalFiles`, `ResSAndResourceFiles`, `SplitNFiles`, `NestedArchives`.
- **10 logical size tiers (`LogicalSizePreset`):** `100MB`, `1GB`, `5GB`, `10GB`, `25GB`, `50GB`, `100GB`, `250GB`, `500GB`, `1TB` (binary `1024`-based multiples).
- **10 graph topologies (`ReferenceGraphTopology`):** `DeepChains`, `CircularDependencies`, `SharedDependencies`, `OrphanObjects`, `BrokenReferences`, `ExternalReferences`, `DenseGraphs`, `SparseGraphs`, `MillionsOfRelations`, `HighlyReusedSubgraphs`.

Before running each scenario, `HostCapacityVerifier` checks 64-bit process status, sparse-file support on the target filesystem, available RAM, and free disk space. Scenarios that exceed host capacity are never faked or silently dropped: they are recorded with status `NotExecutedInsufficientCapacity` and an explicit `unavailableReason`. Large-scale runs write **`large-scale-report.json`** and **`large-scale-summary.md`** (with a dedicated *Scenarios Not Executed (Insufficient Capacity)* section when applicable).

## Subsystem & Architecture Benchmark Suites

- **Core baseline profiling (`PerformanceBaselineProfilingTests`):** Runs `ComprehensivePerformanceBaseline_CollectsAllSubsystemMetricsAndVerifiesIntegrity` across startup probes, discovery/headers, indexing/warm reopen, hierarchy/semantic references, search/filter/sort, preview pipelines, decompression, lazy materialization, GPU backend matrix, export/editing, and session close teardown. Configure with `ASSETSTUDIO_PERF_BASELINE_OUT` (writes `baseline-core.json` and `baseline-core.md`), `ASSETSTUDIO_PERF_SCALE=full|compact` (defaults to `full` with `1` warm-up / `5` measured iterations when `ASSETSTUDIO_PERF_BASELINE_OUT` is set, or `compact` with `1` / `3` otherwise), and `ASSETSTUDIO_PERF_INCLUDE_GUI_PROCESS` (optional Windows interactive GUI startup probe).
- **Vulkan zero-copy presentation (`VulkanZeroCopyPresentationTests`):** `VulkanZeroCopy_BeforeVsAfterBenchmark_MeasuresLatencyFpsBandwidthMemoryAndParity` compares CPU readback (`ReadPixels` staging + upload) against external-memory zero-copy presentation with pixel-exact parity checks. Set `ASSETSTUDIO_RUN_VK_ZEROCOPY_BENCH=1` to run the full resolution matrix (`640×360`, `1280×720`, `1920×1080`, `2560×1440`; `10` warm-up + `100` timed frames plus `500` handle-leak stress cycles) and `ASSETSTUDIO_VK_ZEROCOPY_BENCH_OUT=<dir>` to write `baseline.json` / `after.json` (or `baseline-wsl.json` / `after-wsl.json` on non-Windows).
- **Architecture and complexity metrics (`ComplexityMetricsAndBaselineTests`):** `LiveBaselineComplexityReport_ComputesAcrossAllShippedAssembliesAndMeetsNonRegressionGuards` scans shipped projects and compiled IL (via `Mono.Cecil`) against the recorded baseline. Set `ASSETSTUDIO_ARCH_METRICS_DIR=<dir>` to write `architecture-metrics.json` and `architecture-metrics.md`.

## Stress, Fault-Recovery & Long-Duration Endurance Suite

`AssetStudio.Tests/Endurance/*` verifies long-running memory, handle, concurrency, and disk stability across 16 stress scenarios, 8 fault-recovery checks, and a configurable multi-hour soak test.

### 16 Stress Scenarios & Default Counts

| Scenario Name | Default Count | Override Env Var |
| --- | ---: | --- |
| `project-open-close` | `100` | `ASSETSTUDIO_ENDURANCE_PROJECT_OPEN_CLOSE_CYCLES` |
| `tab-switch` | `1,000` | `ASSETSTUDIO_ENDURANCE_TAB_SWITCH_CYCLES` |
| `asset-selection` | `10,000` | `ASSETSTUDIO_ENDURANCE_ASSET_SELECTION_CYCLES` |
| `filter-change` | `10,000` | `ASSETSTUDIO_ENDURANCE_FILTER_CHANGE_CYCLES` |
| `gallery-navigation` | `250` | `ASSETSTUDIO_ENDURANCE_GALLERY_NAVIGATION_CYCLES` |
| `hierarchy-expand-collapse` | `200` | `ASSETSTUDIO_ENDURANCE_HIERARCHY_EXPAND_COLLAPSE_CYCLES` |
| `animation-playback` | `600` ticks | `ASSETSTUDIO_ENDURANCE_ANIMATION_PLAYBACK_TICKS` |
| `model-switching` | `60` | `ASSETSTUDIO_ENDURANCE_MODEL_SWITCH_CYCLES` |
| `material-switching` | `120` | `ASSETSTUDIO_ENDURANCE_MATERIAL_SWITCH_CYCLES` |
| `scene-switching` | `40` | `ASSETSTUDIO_ENDURANCE_SCENE_SWITCH_CYCLES` |
| `audio-playback` | `80` | `ASSETSTUDIO_ENDURANCE_AUDIO_SWITCH_CYCLES` |
| `video-playback` | `60` | `ASSETSTUDIO_ENDURANCE_VIDEO_SWITCH_CYCLES` |
| `cancellation` | `100` | `ASSETSTUDIO_ENDURANCE_CANCELLATION_CYCLES` |
| `consecutive-exports` | `25` | `ASSETSTUDIO_ENDURANCE_CONSECUTIVE_EXPORT_CYCLES` |
| `consecutive-edits` | `40` | `ASSETSTUDIO_ENDURANCE_CONSECUTIVE_EDIT_CYCLES` |
| `index-rebuild-reopen` | `25` | `ASSETSTUDIO_ENDURANCE_INDEX_REBUILD_CYCLES` |

### 8 Fault-Recovery Tests

`FaultRecoveryAndStabilityTests` (`AssetStudio.Tests/Endurance/FaultRecoveryAndStabilityTests.cs`) exercises recovery across cancellation, IO failure, invalid/corrupt files, insufficient disk space, memory pressure, decode failure, graphics device failure, and unexpected worker termination:

- `Recovery_AfterCancellation_ReleasesHandlesLocksAndSucceedsOnRetry`
- `Recovery_AfterIoFailure_IsolatesErrorAndRecoversOnceAccessible`
- `Recovery_AfterInvalidOrCorruptFiles_LeavesNoPartialArtifactsAndRecovers`
- `Recovery_AfterInsufficientDiskSpace_SpillsOverOrFailsCleanlyAndRecovers`
- `Recovery_AfterMemoryPressure_TrimsCachesAndResumesNormalOperation`
- `Recovery_AfterDecodeFailure_IsolatesCorruptAssetsWithoutLeakingBuffers`
- `Recovery_AfterGraphicsDeviceFailure_DiscardsFaultedLeaseAndRecreatesCleanly`
- `Recovery_AfterUnexpectedWorkerTermination_KillsProcessTreeAndRecovers`

### 13 Monitored Resource Dimensions

Each `EnduranceResourceSample` (`AssetStudio.Tests/Endurance/EnduranceResourceMonitor.cs`) records:

1. **Managed heap & GC:** `ManagedHeapBytes`, `GcCommittedBytes`, `GcFragmentedBytes`, `Gen0`/`Gen1`/`Gen2` collection counts.
2. **Native / private memory:** `PrivateMemoryBytes`, `NativeHeapEstimateBytes`.
3. **Working set:** `WorkingSetBytes`.
4. **VRAM:** `VramAvailable`, `VramUsedBytes`, `VramResidentCount`.
5. **Pooled & OS file handles:** `PooledFileHandles`, `OsFileHandles`.
6. **Process & thread-pool threads:** `ProcessThreadCount`, `ThreadPoolThreadCount`.
7. **Active timers:** `ActiveTimerCount`.
8. **Pending work, queues & child processes:** `PendingWorkItemCount`, `CoordinatorQueuedTasks`, `ActiveOperationCount`, `TrackedChildProcessCount`.
9. **Event subscriptions:** `EventSubscriptionCount`.
10. **Graphics device leases & pools:** `GraphicsActiveLeases`, `GraphicsPooledDevices`, `GraphicsDeviceDiscards`.
11. **Shader cache textures:** `ShaderCacheTextureCount`, `ShaderCacheTextureBytes`.
12. **Pooled buffers:** `BufferRetainedBytes`.
13. **Temp files, SQLite & tracked caches:** `TempFileCount`, `TempFileBytes`, `SqliteReadConnectionsOpened`, `SqliteResidualWalShmFiles`, `SqlitePendingWrites`, `TrackedCacheBytes`.

### Duration Profiles, CI Workflow & Local Execution

Supported duration profiles (`EnduranceDurationProfile`): `15m`, `1h`, `4h`, `8h`, `12h`, and `custom` (defaults to a short soak unless `ASSETSTUDIO_ENDURANCE_DURATION_SECONDS` is set). Fast CI excludes this category with `--filter "Category!=Endurance"`. `.github/workflows/endurance.yml` runs on `workflow_dispatch` (default `15m` on `windows-latest`) and on a weekly Sunday schedule (`17 2 * * 0`, default `1h` on `ubuntu-latest`), splitting `8h` into `2×4h` (`14400s`) and `12h` into `3×4h` (`14400s`) checkpointed segments to stay within hosted runner timeouts (`330` minutes per job).

Run locally:

```bash
ASSETSTUDIO_ENDURANCE_PROFILE=15m \
ASSETSTUDIO_ENDURANCE_SEED=42 \
ASSETSTUDIO_ENDURANCE_SCENARIOS=all \
ASSETSTUDIO_ENDURANCE_REPORT_DIR=./endurance-reports \
ASSETSTUDIO_ENDURANCE_CHECKPOINT_PATH=./endurance-reports/endurance-checkpoint.json \
  dotnet test AssetStudio.Tests/AssetStudio.Tests.csproj -c Release \
  --filter "Category=Endurance"
```

| Environment Variable | Purpose |
| --- | --- |
| `ASSETSTUDIO_ENDURANCE_PROFILE` | `15m`, `1h`, `4h`, `8h`, `12h`, or `custom`. |
| `ASSETSTUDIO_ENDURANCE_DURATION_SECONDS` | Explicit positive duration override in seconds. |
| `ASSETSTUDIO_ENDURANCE_SEED` | Deterministic seed (decimal or `0x`-prefixed hex; default `42`). |
| `ASSETSTUDIO_ENDURANCE_SCENARIOS` | `all` or comma/semicolon-separated scenario names from the 16-scenario table above. |
| `ASSETSTUDIO_ENDURANCE_REPORT_DIR` | Output directory for `endurance-report.json` and `endurance-summary.md` (and default checkpoint location when `ASSETSTUDIO_ENDURANCE_CHECKPOINT_PATH` is unset). |
| `ASSETSTUDIO_ENDURANCE_CHECKPOINT_PATH` | Explicit checkpoint JSON path; when set and an existing checkpoint is found, the run resumes from it. |
| `ASSETSTUDIO_ENDURANCE_SEGMENT_SECONDS` | Maximum runtime in seconds for a single checkpointed segment. |

Per-scenario iteration overrides are listed in the 16-scenario table above. Outputs are **`endurance-report.json`**, **`endurance-summary.md`**, and the checkpoint JSON (`endurance-checkpoint.json` by default inside the report directory).

## Reproduction Conditions (Per Benchmark)

- **SDK & build configuration:** Use the `.NET 11` SDK in **`Release`** configuration (`-NoBuild` on `scripts/run-benchmarks.ps1` only when the test assembly is already built in `Release`).
- **Native decoder & media libraries:** Build `Texture2DDecoderNative` for the host architecture (`x64`/`arm64`) before running benchmarks. For media/video scenarios, ensure FFmpeg shared libraries are available via `ASSETSTUDIO_FFMPEG_DIR` (or the bundled Linux `AssetStudio.Avalonia/Libraries/x64/ffmpeg/` directory).
- **Optional external tools:**
  - Blender roundtrip checks: `ASSETSTUDIO_BLENDER_EXE` or `BLENDER_PATH` (or `blender` on `PATH`).
  - SPIR-V validation: `ASSETSTUDIO_SPIRV_VAL_EXE`, `spirv-val` on `PATH`, or `VULKAN_SDK/Bin`.
  - Unity Editor roundtrip checks: `UNITY_EDITOR_EXE`.
- **Sequential execution & warm-up hygiene:** Run latency benchmarks sequentially (`-MaxParallelThreads 1` or `-- xunit.maxParallelThreads=1`) with warm-up iterations excluded from summary statistics. Keep dataset sizes, iteration counts, and deterministic seeds (`-Seed` / `ASSETSTUDIO_SCALE_SEED` / `ASSETSTUDIO_ENDURANCE_SEED`) identical across comparisons.
- **Cold vs. warm cache isolation & disk space:** Cold runs clear SQLite connection pools and on-disk index/preview/decompression caches before timing; ensure sufficient free space on the configured cache and temporary volumes (`ASSETSTUDIO_CACHE_DIR`, `ASSETSTUDIO_TEMP_DIRS` / `ASSETSTUDIO_TEMP_DIR`).
- **Explicit graphics backend control:** Pin backends explicitly when comparing rendering runs (`ASSETSTUDIO_SHADER_BACKEND=vulkan|d3d11|opengl|d3d12|metal`, `ASSETSTUDIO_VULKAN_SOFTWARE=1`, `ASSETSTUDIO_OPENGL_SOFTWARE=1` or `LIBGL_ALWAYS_SOFTWARE=1`) and never mix `Headless` or `SoftwareRendering` numbers against `PhysicalGpu` baselines.

## Interpreting Results & Comparing Runs

### Latency, Allocation & Memory Metrics

1. Run `scripts/run-benchmarks.ps1` on a baseline commit with `-OutputDir ./bench-base` using `Release` configuration and identical dataset parameters, seeds, and iteration counts.
2. Run again on your candidate branch with `-OutputDir ./bench-head`.
3. Evaluate **median (`p50`)**, **`p95`**, and **`p99`** latencies alongside **IQR** so regressions or improvements are only called when deltas exceed run-to-run noise.
4. Check **`coldToWarmSpeedup`** (ratio of cold median to warm median), **`allocatedBytesPerOperation`** (and `allocatedBytesPerFrame` for `scene3d_frame_time`), **managed heap vs. native/private memory vs. working set**, **LOH size and fragmentation**, **process handle count**, optional **OS VRAM usage/budget**, cache disk totals, and **`integrity.integrityVerified == true`**.

### Endurance Leak Classification (`EnduranceLeakClassifier`)

Each monitored metric is classified into one of four states:

- **`Stable`** — Returned within baseline tolerance after cleanup with no unbounded climb.
- **`LegitimateCacheGrowth`** — Peak grew proportionally with tracked cache bytes and returned to baseline after cleanup (or plateaued cleanly without an explicit post-cleanup step).
- **`RuntimeRetainedMemory`** — Elevated warm-up plateau with a flat late window while managed heap, native heap, and weak references recovered cleanly. Flat OS handle plateaus explained by retained runtime/thread-pool threads (up to `+5` kernel handles per retained thread within `ThreadCountTolerance`, with zero file, SQLite, temp, child-process, or `WeakReference` leaks — designed for Windows thread-pool handle retention and evaluated cross-platform) also classify as `RuntimeRetainedMemory`.
- **`EffectiveLeak`** — Unrecovered memory/handle/subscription growth, sustained monotonic climb without recovery, any surviving `WeakReference` target after compacting GC, or any violation of strict zero-tolerance post-cleanup residuals (`TempFileCount`, `TempFileBytes`, `SqliteResidualWalShmFiles`, `SqlitePendingWrites`, `CoordinatorQueuedTasks`, `TrackedChildProcessCount`, `GraphicsActiveLeases`, `VramResidentCount`, `EventSubscriptionCount` delta, and `ShaderCacheTextureCount` / `ShaderCacheTextureBytes` delta).

### Comparing Runtime Performance Snapshots

For runtime diagnostics captured via `AssetStudio.CLI` (rather than synthetic test suites), compare two sanitized performance JSON snapshots directly:

```bash
AssetStudio.CLI perf-report --compare baseline.json --current current.json --format text --stdout
```

### Known Measurement Limitations

- **OS/driver-dependent VRAM telemetry:** Per-process VRAM usage/budget reporting depends on OS and driver support (for example, `VideoMemoryUsageBytes` / `VideoMemoryBudgetBytes` are unavailable outside Windows in the core harness).
- **Synthetic vs. real-project storage contention:** Synthetic and sparse-file runs isolate engine overhead from real-game directory fragmentation, AV scanning, and physical disk bandwidth contention.
- **Software vs. physical GPU variance:** Headless and software-rendered runs (`SoftwareRendering`) measure CPU rasterization paths and are not comparable to discrete/integrated `PhysicalGpu` timings.
- **Segmented hosted CI endurance runs:** `8h` and `12h` GitHub Actions endurance runs execute as checkpointed 4-hour runner segments, so per-segment process restarts reset transient OS-level warmup state across boundaries.
