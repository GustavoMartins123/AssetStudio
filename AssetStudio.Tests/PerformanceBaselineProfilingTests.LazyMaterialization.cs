#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Indexing;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Tests;

public sealed partial class PerformanceBaselineProfilingTests
{
    private static void MeasureLazyMaterializationBenchmarks(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        string lazyDir = Path.Combine(workRoot, "lazy_mat_bench");
        string dupDir = Path.Combine(workRoot, "lazy_dup_bench");
        string persistDataDir = Path.Combine(workRoot, "lazy_persist_data");
        string persistCacheDir = Path.Combine(workRoot, "lazy_persist_cache");
        Directory.CreateDirectory(lazyDir);
        Directory.CreateDirectory(dupDir);
        Directory.CreateDirectory(persistDataDir);
        Directory.CreateDirectory(persistCacheDir);

        try
        {
            int headerAssets = config.IsFull ? 2000 : 250;
            string probeFilePath = Path.Combine(lazyDir, "probe_table.assets");
            var probeAssets = new (long PathId, string Name, string Script)[headerAssets];
            for (int i = 0; i < headerAssets; i++)
            {
                probeAssets[i] = (1000L + i, $"ProbeItem_{i:D4}", $"payload-{i}");
            }
            File.WriteAllBytes(probeFilePath, SyntheticSerializedFile.BuildTextAssets(probeAssets, out _));

            using (var probeManager = new AssetsManager { LazyLoading = true })
            {
                probeManager.LoadFiles(probeFilePath);
                var sf = probeManager.assetsFileList[0];

                report.Scenarios.Add(MeasureScenario(
                    scenarioId: "lazy_header_and_metadata_probe",
                    category: "LazyMaterialization",
                    displayName: "Header-only probe and compact descriptor table scan",
                    dataset: $"Synthetic {headerAssets} TextAssets",
                    parameters: "TryReadFileHeaderOnly + TryGetCompactDescriptor loop",
                    executionMode: "InProcess",
                    cacheState: "Warm",
                    backendName: "CoreParser",
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    operation: _ =>
                    {
                        bool headerOk;
                        using (var fr = new FileReader(probeFilePath))
                        {
                            headerOk = SerializedFile.TryReadFileHeaderOnly(fr, out SerializedFileHeader _, out string _, out BuildTarget _);
                        }

                        int matched = 0;
                        for (int i = 0; i < sf.m_Objects.Count; i++)
                        {
                            if (sf.TryGetCompactDescriptor(sf.m_Objects[i].m_PathID, out var desc)
                                && desc.CurrentLevel == AssetMaterializationLevel.Location)
                            {
                                matched++;
                            }
                        }

                        bool ok = headerOk && matched == headerAssets && sf.Objects.Count == 0;
                        return (ok, $"headerOk={headerOk}, descriptors={matched}, materialized={sf.Objects.Count}", new Dictionary<string, object?>
                        {
                            ["descriptorsScanned"] = matched,
                            ["materializedObjects"] = sf.Objects.Count
                        });
                    }));
            }

            int arenaCount = config.IsFull ? 100_000 : 8_000;
            var arena = PopulateSyntheticArena(arenaCount, bundleCount: config.IsFull ? 64 : 12);
            var queryIndex = new ProjectIndex();
            for (int i = 0; i < arenaCount; i++)
            {
                queryIndex.AddRecord(
                    arena.GetSerializedFileName(i),
                    arena.GetOriginalPath(i),
                    arena.GetPathId(i),
                    arena.GetName(i),
                    arena.GetType(i),
                    arena.GetContainer(i),
                    arena.GetByteStart(i),
                    arena.GetByteSize(i));
            }
            queryIndex.Arena.CompleteIndexing();

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "lazy_arena_utf8_query_filter",
                category: "LazyMaterialization",
                displayName: "UTF-8 arena global search and class histogram",
                dataset: $"Synthetic Arena ({arenaCount} rows)",
                parameters: "SearchAssets + CountAllClasses",
                executionMode: "InProcess",
                cacheState: "Warm",
                backendName: "ArenaUtf8",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    var counts = queryIndex.Arena.CountAllClasses();
                    int totalCounted = counts.Values.Sum();
                    var search = GlobalProjectQueryService.SearchAssets(
                        new GlobalSearchQuery { QueryText = "hero_0", MaxResults = 250 },
                        queryIndex,
                        assetsManager: null);
                    bool ok = totalCounted == arenaCount && search.Hits.Count > 0;
                    return (ok, $"total={totalCounted}, hits={search.Hits.Count}, classes={counts.Count}", new Dictionary<string, object?>
                    {
                        ["arenaRows"] = totalCounted,
                        ["searchHits"] = search.Hits.Count
                    });
                }));

            int persistFiles = config.IsFull ? 6 : 2;
            int persistAssetsPerFile = config.IsFull ? 1000 : 150;
            int persistTotal = CreateSyntheticTextAssetDataset(persistDataDir, persistFiles, persistAssetsPerFile, payloadBytes: 128);
            var persistScan = ProjectScanner.ScanFolder(persistDataDir);
            using var persistManager = new AssetsManager { LazyLoading = true, ProjectRoot = persistDataDir };
            persistManager.LoadFolder(persistDataDir);
            var persistArena = persistManager.ProjectIndex.Arena;

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "lazy_arena_zero_handle_save_reload",
                category: "LazyMaterialization",
                displayName: "Arena-streaming sidecar/SQLite save and direct UTF-8 reload",
                dataset: $"{persistFiles} files x {persistAssetsPerFile} TextAssets",
                parameters: "SaveIndexCache(arena) + LoadIndexCacheIntoProjectIndex",
                executionMode: "Integration",
                cacheState: "Cold",
                backendName: "SQLite+Mmap",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: round =>
                {
                    string roundCache = Path.Combine(persistCacheDir, $"round_{round}");
                    Directory.CreateDirectory(roundCache);
                    try
                    {
                        using var cache = new SQLiteProjectIndexCache(roundCache);
                        string sig = cache.GetFolderSignature(persistScan);
                        bool saved = cache.SaveIndexCache(persistDataDir, sig, persistScan, "2022.3.20f1", persistArena, preserveSemanticRelations: false, markIndexingCompleted: true);
                        var reloaded = new ProjectIndex();
                        bool loaded = saved && cache.LoadIndexCacheIntoProjectIndex(persistDataDir, sig, reloaded, out _);
                        int materialized = persistManager.assetsFileList.Sum(static f => f.Objects.Count);
                        bool ok = saved && loaded && reloaded.Count == persistTotal && materialized == 0;
                        return (ok, $"saved={saved}, loaded={loaded}, rows={reloaded.Count}/{persistTotal}, materialized={materialized}", new Dictionary<string, object?>
                        {
                            ["rowsRoundtripped"] = reloaded.Count,
                            ["materializedObjects"] = materialized
                        });
                    }
                    finally
                    {
                        SqliteConnection.ClearAllPools();
                        TryDeleteDirectory(roundCache);
                    }
                }));

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "lazy_single_flight_materialize_concurrent",
                category: "LazyMaterialization",
                displayName: "8-thread concurrent single-flight materialization deduplication",
                dataset: "Synthetic TextAsset",
                parameters: "8 distinct AssetHandle wrappers on same (SerializedFile, PathID)",
                executionMode: "InProcess",
                cacheState: "Cold",
                backendName: "Materializer",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    using var manager = new AssetsManager { LazyLoading = true };
                    manager.LoadFiles(probeFilePath);
                    var sf = manager.assetsFileList[0];
                    var info = sf.m_Objects[0];
                    var origin = AssetHandleOrigin.Intern(sf);
                    var handles = Enumerable.Range(0, 8)
                        .Select(_ => AssetHandle.CreateCanonical(origin, info.m_PathID, "ProbeItem_0000", ClassIDType.TextAsset, null, info.byteStart, info.byteSize, sf))
                        .ToArray();
                    using var barrier = new Barrier(8);
                    var results = new Object?[8];
                    var tasks = Enumerable.Range(0, 8).Select(slot => Task.Run(() =>
                    {
                        barrier.SignalAndWait();
                        results[slot] = manager.ResolveHandle(handles[slot]);
                    })).ToArray();
                    Task.WaitAll(tasks);

                    bool sameRef = results[0] != null && results.All(r => ReferenceEquals(r, results[0]));
                    long decodes = manager.MaterializationDecodeCount;
                    long coalesced = manager.CoalescedMaterializationCount;
                    bool ok = sameRef && decodes == 1;
                    return (ok, $"sameRef={sameRef}, decodes={decodes}, coalesced={coalesced}", new Dictionary<string, object?>
                    {
                        ["decodeCount"] = decodes,
                        ["coalescedCount"] = coalesced
                    });
                }));

            using (var evictManager = new AssetsManager { LazyLoading = true })
            {
                evictManager.LoadFiles(probeFilePath);
                var sf = evictManager.assetsFileList[0];
                int sampleCount = Math.Min(config.IsFull ? 100 : 25, sf.m_Objects.Count);
                var sampleHandles = sf.m_Objects.Take(sampleCount)
                    .Select(o => evictManager.ProjectIndex.GetHandle(sf, o.m_PathID)!)
                    .ToArray();

                report.Scenarios.Add(MeasureScenario(
                    scenarioId: "lazy_evict_and_rematerialize",
                    category: "LazyMaterialization",
                    displayName: "Materialize, evict, and re-materialize cycle",
                    dataset: $"{sampleCount} TextAssets",
                    parameters: "ResolveHandle -> EvictCount -> ResolveHandle",
                    executionMode: "InProcess",
                    cacheState: "Cold",
                    backendName: "LruCache",
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    operation: _ =>
                    {
                        int firstOk = 0;
                        foreach (var h in sampleHandles)
                        {
                            if (evictManager.ResolveHandle(h) != null) firstOk++;
                        }
                        evictManager.LruCache.EvictCount(sampleCount + 16);
                        int afterEvict = sf.Objects.Count;
                        int secondOk = 0;
                        foreach (var h in sampleHandles)
                        {
                            if (evictManager.ResolveHandle(h) != null) secondOk++;
                        }
                        evictManager.LruCache.EvictCount(sampleCount + 16);
                        bool ok = firstOk == sampleCount && afterEvict == 0 && secondOk == sampleCount;
                        return (ok, $"first={firstOk}, afterEvict={afterEvict}, remat={secondOk}", new Dictionary<string, object?>
                        {
                            ["sampleCount"] = sampleCount,
                            ["afterEvictCount"] = afterEvict
                        });
                    }));
            }

            int dupFiles = config.IsFull ? 4 : 2;
            int dupAssetsPerFile = config.IsFull ? 500 : 80;
            for (int f = 0; f < dupFiles; f++)
            {
                var assets = new (long PathId, string Name, string Script)[dupAssetsPerFile];
                for (int i = 0; i < dupAssetsPerFile; i++)
                {
                    bool isDup = i % 10 == 0;
                    string assetName = isDup ? $"DupBench_Shared_{i / 10:D4}" : $"DupBench_{f}_{i:D4}";
                    string payload = isDup
                        ? $"dup-group-{i / 10}-shared-body"
                        : $"uniq-{f}-{i}-" + new string('u', (f * 13 + i * 7) % 197 + 16);
                    assets[i] = ((f + 1) * 100_000L + i + 1, assetName, payload);
                }
                File.WriteAllBytes(Path.Combine(dupDir, $"dup_{f}.assets"), SyntheticSerializedFile.BuildTextAssets(assets, out _));
            }

            using (var dupManager = new AssetsManager { LazyLoading = true, ProjectRoot = dupDir })
            {
                dupManager.LoadFolder(dupDir);
                int expectedDupGroups = dupAssetsPerFile / 10;

                report.Scenarios.Add(MeasureScenario(
                    scenarioId: "lazy_duplicate_metadata_prefilter",
                    category: "LazyMaterialization",
                    displayName: "Two-pass metadata-first duplicate pre-filter",
                    dataset: $"{dupFiles} files x {dupAssetsPerFile} TextAssets (mixed unique + duplicates)",
                    parameters: "DetectFromSerializedFiles (DetectStructuralDuplicates=false)",
                    executionMode: "InProcess",
                    cacheState: "Warm",
                    backendName: "DuplicateDetector",
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    operation: _ =>
                    {
                        var dupReport = AssetDuplicateDetector.DetectFromSerializedFiles(
                            dupManager.assetsFileList,
                            baseDirectory: dupDir,
                            options: new DuplicateDetectionOptions
                            {
                                DetectExactDuplicates = true,
                                DetectStructuralDuplicates = false
                            },
                            sourceLabel: "bench-dup");
                        int materialized = dupManager.assetsFileList.Sum(static f => f.Objects.Count);
                        bool ok = dupReport.ExactDuplicateGroupCount == expectedDupGroups && materialized == 0;
                        return (ok, $"groups={dupReport.ExactDuplicateGroupCount}/{expectedDupGroups}, inspected={dupReport.TotalAssetsInspected}, materialized={materialized}", new Dictionary<string, object?>
                        {
                            ["duplicateGroups"] = dupReport.ExactDuplicateGroupCount,
                            ["totalInspected"] = dupReport.TotalAssetsInspected,
                            ["materializedObjects"] = materialized
                        });
                    }));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(persistCacheDir);
            TryDeleteDirectory(persistDataDir);
            TryDeleteDirectory(dupDir);
            TryDeleteDirectory(lazyDir);
        }
    }
}
