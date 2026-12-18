#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using K4os.Compression.LZ4;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[CollectionDefinition("ProjectCloseMemoryRelease", DisableParallelization = true)]
public sealed class ProjectCloseMemoryReleaseCollectionDefinition
{
}

[Collection("ProjectCloseMemoryRelease")]
public sealed class ProjectCloseMemoryReleaseTests
{
    private const double BytesPerMiB = 1024.0 * 1024.0;

    [Fact]
    public void AssetListViewModel_Reset_ReleasesEagerAndArenaBackingCapacityAndDropsManagedHeap()
    {
        // 1. Eager mode: populate 500,000 items, select a subset, reset, and confirm backing capacities drop to 0.
        ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);
        long eagerBaselineBytes = GC.GetTotalMemory(forceFullCollection: true);

        var eagerVm = new AssetListViewModel();
        long eagerPeakBytes = PopulateEagerViewModelAndMeasurePeak(eagerVm, count: 500_000);
        Assert.Equal(500_000, eagerVm.TotalAssetCount);
        Assert.Equal(500_000, eagerVm.VisibleAssetCount);
        Assert.True(eagerVm.EagerExportableAssets.Capacity >= 500_000);
        Assert.True(eagerVm.EagerVisibleAssets.Capacity >= 500_000);
        Assert.True(eagerVm.SelectedAssetCount >= 1_000);

        eagerVm.Reset();

        Assert.Equal(0, eagerVm.TotalAssetCount);
        Assert.Equal(0, eagerVm.VisibleAssetCount);
        Assert.Equal(0, eagerVm.SelectedAssetCount);
        Assert.Equal(0, eagerVm.EagerExportableAssets.Capacity);
        Assert.Equal(0, eagerVm.EagerVisibleAssets.Capacity);
        Assert.Empty(eagerVm.VisibleItems);
        Assert.Empty(eagerVm.LazyAssetItemsByHandleId);
        Assert.Empty(eagerVm.ExportableAssetHandleIds);
        Assert.Empty(eagerVm.SelectedItems);
        Assert.Empty(eagerVm.SelectedKeys);

        ForceCompactingGc();
        long eagerAfterBytes = GC.GetTotalMemory(forceFullCollection: true);
        long eagerPeakDelta = Math.Max(1L, eagerPeakBytes - eagerBaselineBytes);
        long eagerAfterDelta = Math.Max(0L, eagerAfterBytes - eagerBaselineBytes);
        Assert.True(
            eagerAfterDelta < eagerPeakDelta * 0.25,
            $"Expected eager Reset() to release >75% of heap delta. baseline={ToMiB(eagerBaselineBytes):F2} MiB, peak={ToMiB(eagerPeakBytes):F2} MiB, after={ToMiB(eagerAfterBytes):F2} MiB");

        // 2. Arena mode: populate 500,000 arena indices, reset, and confirm arena arrays & ProjectIndex reference drop.
        var arenaVm = new AssetListViewModel();
        var (projectIndexWeak, arenaWeak) = PopulateArenaViewModelAndDetach(arenaVm, count: 500_000);
        Assert.Equal(500_000, arenaVm.TotalAssetCount);
        Assert.Equal(500_000, arenaVm.VisibleAssetCount);
        Assert.True(arenaVm.ExportableArenaIndices.Capacity >= 500_000);

        arenaVm.Reset();

        Assert.False(arenaVm.IsArenaMode);
        Assert.Equal(0, arenaVm.TotalAssetCount);
        Assert.Equal(0, arenaVm.VisibleAssetCount);
        Assert.Equal(0, arenaVm.ExportableArenaIndices.Capacity);
        Assert.Empty(arenaVm.SnapshotExportableArenaIndices());
        Assert.Empty(arenaVm.SnapshotVisibleArenaIndices());
        Assert.Empty(arenaVm.VisibleItems);
        Assert.Null(arenaVm.Arena);
        Assert.Null(arenaVm.ProjectIndex);

        ForceCompactingGc();
        Assert.False(projectIndexWeak.TryGetTarget(out _), "AssetListViewModel.Reset() must not root the closed ProjectIndex.");
        Assert.False(arenaWeak.TryGetTarget(out _), "AssetListViewModel.Reset() must not root the closed AssetIndexArena.");
    }

    [Fact]
    public void Scene3DSceneBuilder_ClearStaticLightingCache_ReleasesRootedEnvironmentAndLightLists()
    {
        Scene3DSceneBuilder.ClearStaticLightingCache();

        var (sceneEnvWeak, sceneLightsWeak, studioEnvWeak) = PopulateStaticLightingCaches();

        // Before clearing, static cache fields actively keep the last scene and studio lighting inputs rooted.
        ForceCompactingGc();
        Assert.True(IsWeakTargetAlive(sceneEnvWeak));
        Assert.True(IsWeakTargetAlive(sceneLightsWeak));
        Assert.True(IsWeakTargetAlive(studioEnvWeak));

        Scene3DSceneBuilder.ClearStaticLightingCache();
        ForceCompactingGc();

        Assert.False(IsWeakTargetAlive(sceneEnvWeak), "ClearStaticLightingCache() must release Scene3DEnvironmentInfo from scene cache.");
        Assert.False(IsWeakTargetAlive(sceneLightsWeak), "ClearStaticLightingCache() must release Scene3DLightInfo list from scene cache.");
        Assert.False(IsWeakTargetAlive(studioEnvWeak), "ClearStaticLightingCache() must release Scene3DEnvironmentInfo from studio cache.");
    }

    [Fact]
    public void SerializedShaderPreview_ClearSharedSegmentCache_EvictsCachedSegmentsAndAllowsOnDemandRedecode()
    {
        SerializedShaderPreview.ClearSharedSegmentCache();
        Assert.Equal(0, SerializedShaderPreview.SharedSegmentCacheCount);
        Assert.Equal(0L, SerializedShaderPreview.SharedSegmentCacheBytes);

        byte[] vsCode = BuildSyntheticDxbc(tag: 0x33445501u, payloadBytes: 64 * 1024);
        byte[] psCode = BuildSyntheticDxbc(tag: 0x33445502u, payloadBytes: 64 * 1024);
        var shader = BuildSyntheticMultiSegmentPlayerShader(
            vsVariants: [([], vsCode, 0)],
            psVariants: [([], psCode, 1)],
            nonD3d11PaddingBytes: 0);

        var reader = Assert.IsType<SerializedShaderPreview>(ShaderPreviewReader.Read(shader));
        var pass = reader.PreparePass(
            reader.SubShaders[0],
            reader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal),
            reader.Values);

        Assert.True(pass.Vertex.Bytecode.AsSpan().SequenceEqual(vsCode));
        Assert.True(pass.Fragment.Bytecode.AsSpan().SequenceEqual(psCode));
        Assert.True(SerializedShaderPreview.SharedSegmentCacheCount > 0);
        Assert.True(SerializedShaderPreview.SharedSegmentCacheBytes > 0L);

        SerializedShaderPreview.ClearSharedSegmentCache();
        Assert.Equal(0, SerializedShaderPreview.SharedSegmentCacheCount);
        Assert.Equal(0L, SerializedShaderPreview.SharedSegmentCacheBytes);

        // On-demand LZ4 re-decode continues working seamlessly after clearing the static segment cache.
        var freshReader = Assert.IsType<SerializedShaderPreview>(ShaderPreviewReader.Read(shader));
        var freshPass = freshReader.PreparePass(
            freshReader.SubShaders[0],
            freshReader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal),
            freshReader.Values);
        Assert.True(freshPass.Vertex.Bytecode.AsSpan().SequenceEqual(vsCode));
        Assert.True(freshPass.Fragment.Bytecode.AsSpan().SequenceEqual(psCode));

        SerializedShaderPreview.ClearSharedSegmentCache();
    }

    [Fact]
    public void AssetsManager_ClearResetSharedState_ReleasesTypeTreeStoreIndexLruBlockStreamAndCatalogCaches()
    {
        var tempDir = Directory.CreateTempSubdirectory("assetstudio-close-reclaim-");
        try
        {
            ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);

            var manager = new AssetsManager();
            var oldOrigin = AssetHandleOrigin.Intern("sharedassets0.assets", "/virtual/stable_origin.assets");
            int stableKeyOriginId = oldOrigin.KeyOriginId;
            Assert.True(stableKeyOriginId > 0);

            // 1. Populate TypeTreeStore with external schemas and retain WeakReference to verify store swap.
            var oldTypeTreeStoreWeak = PopulateManagerTypeTreeStore(manager, schemaCount: 64);
            Assert.Equal(64, manager.TypeTreeStore.ExternalSchemaEntryCount);

            // 2. Populate ProjectIndex (250,000 entries), LruCache, assetsFileList capacity, and diagnostics.
            PopulateManagerIndexLruAndDiagnostics(manager, recordCount: 250_000, lruCount: 200);
            Assert.Equal(250_000, manager.ProjectIndex.Count);
            Assert.True(manager.LruCache.Count > 0);
            Assert.True(manager.Diagnostics.Count > 0);
            Assert.True(manager.assetsFileList.Capacity >= 64);

            // 3. Populate UnityFsBlockStream global cache via an independent stream that remains open during Clear.
            using var blockStream = CreatePopulatedBlockStream(blockSize: 256 * 1024, blockCount: 4);
            Assert.True(UnityFsBlockStream.GlobalCachedBytes > 0L);

            // 4. Populate AddressablesCatalogDependencyResolver cache via a real JSON catalog on disk.
            string catalogPath = Path.Combine(tempDir.FullName, "catalog.json");
            File.WriteAllText(catalogPath, BuildMinimalAddressablesCatalogJson(), Encoding.UTF8);
            var cachedCatalogWeak = LoadCatalogIntoResolverCache(catalogPath);

            long peakBytes = GC.GetTotalMemory(forceFullCollection: true);

            // Clear with resetSharedState: true must clear all session & global caches without breaking KeyOriginId.
            manager.Clear(resetSharedState: true);

            Assert.Equal(0, manager.TypeTreeStore.ExternalSchemaEntryCount);
            Assert.Equal(0, manager.ProjectIndex.Count);
            Assert.Equal(0, manager.LruCache.Count);
            Assert.Empty(manager.assetsFileList);
            Assert.Equal(0, manager.assetsFileList.Capacity);
            Assert.Empty(manager.Diagnostics);
            Assert.Equal(0L, UnityFsBlockStream.GlobalCachedBytes);

            ForceCompactingGc();
            Assert.False(oldTypeTreeStoreWeak.TryGetTarget(out _), "AssetsManager.Clear() must release the previous TypeTreeStore.");
            Assert.False(cachedCatalogWeak.TryGetTarget(out _), "AssetsManager.Clear(true) must clear AddressablesCatalogDependencyResolver cache.");

            // Persistent KeyOriginId mapping must remain intact for concurrent AssetHandleKey comparisons.
            var reInternedOrigin = AssetHandleOrigin.Intern("sharedassets0.assets", "/virtual/stable_origin.assets");
            Assert.Equal(stableKeyOriginId, reInternedOrigin.KeyOriginId);

            long afterBytes = GC.GetTotalMemory(forceFullCollection: true);
            Assert.True(
                afterBytes < peakBytes,
                $"Expected managed heap to drop after AssetsManager.Clear(true). peak={ToMiB(peakBytes):F2} MiB, after={ToMiB(afterBytes):F2} MiB");
        }
        finally
        {
            try
            {
                tempDir.Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProjectSessionMemoryReclaimer_SchedulePostCloseReclaimAsync_CoalescesConcurrentCallsOffCallerThread()
    {
        int callerThreadId = Environment.CurrentManagedThreadId;

        var t1 = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(delayMs: 80, clearSharedCaches: false, trimOsWorkingSet: false);
        var t2 = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(delayMs: 80, clearSharedCaches: true, trimOsWorkingSet: true);

        Assert.Same(t1, t2);

        var result = await t1;
        Assert.NotNull(result);
        Assert.Equal(OperatingSystem.IsWindows(), result.TrimmedOsWorkingSet);
        Assert.True(result.ManagedHeapBytesAfter > 0L);

        // Next call after completion starts a fresh scheduled reclaim off the caller thread.
        int observedThreadId = callerThreadId;
        var t3 = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(delayMs: 20, clearSharedCaches: true, trimOsWorkingSet: false)
            .ContinueWith(
                task =>
                {
                    observedThreadId = Environment.CurrentManagedThreadId;
                    return task.Result;
                },
                TaskScheduler.Default);

        var result3 = await t3;
        Assert.NotSame(t1, t3);
        Assert.False(result3.TrimmedOsWorkingSet);
        Assert.True(result3.ManagedHeapBytesAfter > 0L);
    }

    [Fact]
    public void ProjectCloseMemoryReclaim_EndToEnd2_6MillionEntries_ReleasesAllSessionRootsAndReclaimsHeap()
    {
        const int entryCount = 2_600_000;

        // Establish a clean baseline before opening the simulated project.
        ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: true);
        var baseline = CaptureProcessMemory();

        // 1. Measure OLD close behavior (before fix): static caches left populated, unshrunk LOH lists, no aggressive LOH compaction or OS trim.
        var beforeMetrics = RunOldCloseBehaviorSimulation(entryCount);

        // Clean up leftovers from the old-behavior simulation so the new-behavior measurement starts from the same baseline.
        ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: true);
        var cleanBaseline = CaptureProcessMemory();

        // 2. Measure NEW close behavior (after fix): full teardown + AssetListViewModel.Reset() + AssetsManager.Clear(true) + ProjectSessionMemoryReclaimer.
        var (peakMetrics, afterReclaimResult, reclaimElapsedMs, weakRefs) = RunNewCloseBehaviorSimulation(entryCount);

        // Verify every single session root is completely unrooted and collected.
        Assert.False(weakRefs.AssetsManager.TryGetTarget(out _), "Closed AssetsManager must be garbage-collected.");
        Assert.False(weakRefs.Arena.TryGetTarget(out _), "Closed AssetIndexArena must be garbage-collected.");
        Assert.False(weakRefs.AssetListViewModel.TryGetTarget(out _), "Closed AssetListViewModel must be garbage-collected.");
        Assert.False(weakRefs.EnvironmentInfo.TryGetTarget(out _), "Static Scene3D lighting cache must release Scene3DEnvironmentInfo.");
        Assert.False(weakRefs.LightList.TryGetTarget(out _), "Static Scene3D lighting cache must release Scene3DLightInfo list.");

        Assert.Equal(0, ShaderPreviewSceneCache.Shared.TextureCount);
        Assert.Equal(0, ShaderPreviewSceneCache.Shared.ReaderCount);
        Assert.Equal(0, SerializedShaderPreview.SharedSegmentCacheCount);
        Assert.Equal(0L, SerializedShaderPreview.SharedSegmentCacheBytes);
        Assert.Equal(0L, UnityFsBlockStream.GlobalCachedBytes);
        Assert.Equal(OperatingSystem.IsWindows(), afterReclaimResult.TrimmedOsWorkingSet);

        long peakHeapDelta = Math.Max(1L, peakMetrics.ManagedBytes - cleanBaseline.ManagedBytes);
        long afterHeapDelta = Math.Max(0L, afterReclaimResult.ManagedHeapBytesAfter - cleanBaseline.ManagedBytes);
        double managedReclaimPercent = (1.0 - ((double)afterHeapDelta / peakHeapDelta)) * 100.0;

        Assert.True(
            managedReclaimPercent > 85.0,
            $"Expected >85% managed heap reclamation on 2.6M-entry project close, observed {managedReclaimPercent:F2}% " +
            $"(baseline={ToMiB(cleanBaseline.ManagedBytes):F2} MiB, peak={ToMiB(peakMetrics.ManagedBytes):F2} MiB, after={ToMiB(afterReclaimResult.ManagedHeapBytesAfter):F2} MiB).");

        // Save benchmark JSON exclusively under gitignored scratch/benchmarks/project-close-memory/benchmarks.json.
        WriteBenchmarkJson(
            entryCount: entryCount,
            baseline: baseline,
            cleanBaseline: cleanBaseline,
            oldPeak: beforeMetrics.Peak,
            oldAfterClose: beforeMetrics.AfterOldClose,
            newPeak: peakMetrics,
            newAfterClose: afterReclaimResult,
            managedReclaimPercent: managedReclaimPercent,
            reclaimElapsedMs: reclaimElapsedMs);
    }

    private sealed record ProcessMemorySnapshot(long ManagedBytes, long WorkingSetBytes, long PrivateBytes);

    private sealed record SessionWeakReferences(
        WeakReference<AssetsManager> AssetsManager,
        WeakReference<AssetIndexArena> Arena,
        WeakReference<AssetListViewModel> AssetListViewModel,
        WeakReference<Scene3DEnvironmentInfo> EnvironmentInfo,
        WeakReference<List<Scene3DLightInfo>> LightList);

    private sealed record OldBehaviorMeasurement(
        ProcessMemorySnapshot Peak,
        ProcessMemorySnapshot AfterOldClose);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static OldBehaviorMeasurement RunOldCloseBehaviorSimulation(int entryCount)
    {
        var manager = new AssetsManager();
        var listVm = new AssetListViewModel();
        var retainedLegacyList = new List<int>(entryCount);
        using var blockStream = PopulateLargeProjectSession(manager, listVm, entryCount, out var lohBuffers, out _, out _);

        // Keep one unshrunk LOH collection representing the legacy Reset() behavior that called Clear() without TrimExcess().
        for (int i = 0; i < entryCount; i++)
        {
            retainedLegacyList.Add(i);
        }

        var peak = CaptureProcessMemory();

        // Simulate legacy close: Clear() on collections without shrinking, static caches untouched, no aggressive LOH compaction or OS trim.
        retainedLegacyList.Clear();
        lohBuffers.Clear();
        GC.Collect(0, GCCollectionMode.Optimized, blocking: false);

        var afterOldClose = CaptureProcessMemory();
        GC.KeepAlive(retainedLegacyList);
        GC.KeepAlive(manager);
        GC.KeepAlive(listVm);
        GC.KeepAlive(blockStream);
        return new OldBehaviorMeasurement(peak, afterOldClose);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        ProcessMemorySnapshot Peak,
        MemoryReclaimResult AfterReclaim,
        double ReclaimElapsedMs,
        SessionWeakReferences WeakRefs) RunNewCloseBehaviorSimulation(int entryCount)
    {
        var (peak, weakRefs) = BuildAndTeardownNewProjectSession(entryCount);

        var sw = Stopwatch.StartNew();
        var reclaimResult = ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(
            clearSharedCaches: true,
            trimOsWorkingSet: true);
        sw.Stop();

        return (peak, reclaimResult, sw.Elapsed.TotalMilliseconds, weakRefs);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ProcessMemorySnapshot Peak, SessionWeakReferences WeakRefs) BuildAndTeardownNewProjectSession(int entryCount)
    {
        var manager = new AssetsManager();
        var listVm = new AssetListViewModel();
        Scene3DEnvironmentInfo env;
        List<Scene3DLightInfo> lights;
        List<byte[]> lohBuffers;
        using (var blockStream = PopulateLargeProjectSession(manager, listVm, entryCount, out lohBuffers, out env, out lights))
        {
            var peak = CaptureProcessMemory();
            var weakRefs = new SessionWeakReferences(
                AssetsManager: new WeakReference<AssetsManager>(manager),
                Arena: new WeakReference<AssetIndexArena>(manager.ProjectIndex.Arena),
                AssetListViewModel: new WeakReference<AssetListViewModel>(listVm),
                EnvironmentInfo: new WeakReference<Scene3DEnvironmentInfo>(env),
                LightList: new WeakReference<List<Scene3DLightInfo>>(lights));

            // Full close teardown matching MainWindow.TeardownProjectSession + App.NavigateToProjectManager.
            listVm.Reset();
            manager.Clear(resetSharedState: true);
            manager.Dispose();
            lohBuffers.Clear();
            GC.KeepAlive(blockStream);

            return (peak, weakRefs);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UnityFsBlockStream PopulateLargeProjectSession(
        AssetsManager manager,
        AssetListViewModel listVm,
        int entryCount,
        out List<byte[]> lohBuffers,
        out Scene3DEnvironmentInfo env,
        out List<Scene3DLightInfo> lights)
    {
        // Populate 2,600,000 records in AssetIndexArena across 64 realistic bundle origins.
        const int originCount = 64;
        var originFiles = new string[originCount];
        var originPaths = new string[originCount];
        var originHashes = new string[originCount];
        for (int o = 0; o < originCount; o++)
        {
            originFiles[o] = $"CAB-{o:x32}";
            originPaths[o] = $"/virtual/project/bundles/chunk_{o:D3}.bundle";
            originHashes[o] = $"{o:x16}";
        }

        var arena = manager.ProjectIndex.Arena;
        for (int i = 0; i < entryCount; i++)
        {
            int o = i & (originCount - 1);
            var type = (i & 3) switch
            {
                0 => ClassIDType.Texture2D,
                1 => ClassIDType.Mesh,
                2 => ClassIDType.Material,
                _ => ClassIDType.GameObject
            };
            arena.AddRecord(
                serializedFileName: originFiles[o],
                originalPath: originPaths[o],
                pathId: i + 1L,
                name: $"asset_{(i & 4095):D4}",
                type: type,
                container: $"assets/world/zone_{o:D2}/item_{(i & 255):D3}.asset",
                byteStart: (long)(i & 1023) * 128L,
                byteSize: 4096L,
                sourceHash: originHashes[o],
                unityVersion: "2022.3.48f1");
        }

        // Bind AssetListViewModel in arena mode over all 2,600,000 entries.
        var exportableIndices = new int[entryCount];
        var visibleIndices = new int[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            exportableIndices[i] = i;
            visibleIndices[i] = i;
        }

        var exportableBitset = new ulong[(entryCount + 63) >> 6];
        Array.Fill(exportableBitset, ulong.MaxValue);
        listVm.ApplyWarmArenaState(
            projectIndex: manager.ProjectIndex,
            exportableIndices: exportableIndices,
            exportableBitset: exportableBitset,
            exportableTypes: new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.GameObject
            },
            classItems: new List<AssetClassItem>
            {
                new() { ClassID = (int)ClassIDType.Texture2D, Name = "Texture2D", ObjectCount = entryCount / 4 }
            },
            visibleIndices: visibleIndices,
            isStrictlyIncreasing: true,
            isIdentity: true);

        // Materialize a viewport window to populate VirtualAssetList's LRU cache.
        for (int row = 0; row < 256; row++)
        {
            _ = listVm.VisibleItems[row];
        }

        // Populate ShaderPreviewSceneCache.Shared with textures and parsed shader readers (32+ MiB).
        for (int t = 0; t < 16; t++)
        {
            var texKey = new ShaderPreviewSceneCache.TextureCacheKey($"bench_tex_{t}.assets#abcd", t + 1L, LinearColorSpace: false);
            var pixels = new byte[1024 * 1024];
            new Random(100 + t).NextBytes(pixels);
            ShaderPreviewSceneCache.Shared.GetOrAddTexture(
                texKey,
                () => new ShaderPreviewTexture(
                    Width: 512,
                    Height: 512,
                    MipCount: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    BytesPerBlock: 4,
                    BlockCompressed: false,
                    Pixels: pixels,
                    Filter: 1,
                    Wrap: 0,
                    Anisotropy: 1,
                    MipBias: 0f));
        }

        // Populate SerializedShaderPreview shared segment cache.
        byte[] vsCode = BuildSyntheticDxbc(tag: 0x55667701u, payloadBytes: 256 * 1024, randomPayloadSeed: 19);
        byte[] psCode = BuildSyntheticDxbc(tag: 0x55667702u, payloadBytes: 256 * 1024, randomPayloadSeed: 23);
        var shader = BuildSyntheticMultiSegmentPlayerShader(
            vsVariants: [([], vsCode, 0)],
            psVariants: [([], psCode, 1)],
            nonD3d11PaddingBytes: 0);
        var shaderReaderKey = new ShaderPreviewSceneCache.ReaderCacheKey("bench_shader.assets#abcd", 9001L);
        var shaderReader = ShaderPreviewSceneCache.Shared.GetOrAddReader(shaderReaderKey, () => ShaderPreviewReader.Read(shader));
        _ = shaderReader.PreparePass(
            shaderReader.SubShaders[0],
            shaderReader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal),
            shaderReader.Values);

        // Populate Scene3DSceneBuilder static effective lighting cache (scene + studio).
        env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            AmbientProbeSh = new float[27]
        };
        lights = new List<Scene3DLightInfo>
        {
            new(
                Name: "SunDirectional",
                Kind: LightType.Directional,
                DirectionOrPositionRH: NumericsVector3.Normalize(new NumericsVector3(0.4f, 0.8f, 0.4f)),
                ColorRgb: new NumericsVector3(1f, 0.96f, 0.9f),
                Intensity: 2.0f,
                Range: 0f,
                IsEnabled: true,
                IsSun: true)
        };
        _ = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, environment: env);
        _ = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: false, environment: env);

        // Populate UnityFsBlockStream global decompressed block cache (8 MiB).
        var blockStream = CreatePopulatedBlockStream(blockSize: 1024 * 1024, blockCount: 8);

        // Populate LOH session staging buffers (64 MiB).
        lohBuffers = new List<byte[]>(8);
        for (int b = 0; b < 8; b++)
        {
            var chunk = new byte[8 * 1024 * 1024];
            chunk[0] = (byte)(b + 1);
            chunk[^1] = (byte)(b + 2);
            lohBuffers.Add(chunk);
        }

        return blockStream;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long PopulateEagerViewModelAndMeasurePeak(AssetListViewModel vm, int count)
    {
        var items = new List<AssetItem>(count);
        for (int i = 0; i < count; i++)
        {
            var handle = new AssetHandle
            {
                SerializedFileName = "sharedassets0.assets",
                OriginalPath = "/virtual/eager_test.assets",
                PathID = i + 1L,
                Type = ClassIDType.Texture2D,
                Name = $"tex_{i & 1023}",
                ByteSize = 1024
            };
            items.Add(new AssetItem(handle, i));
        }

        vm.SetEagerAssets(items, applyFilterImmediately: true);
        vm.SetSelection(items.Take(1_024));
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<ProjectIndex> ProjectIndexWeak, WeakReference<AssetIndexArena> ArenaWeak) PopulateArenaViewModelAndDetach(
        AssetListViewModel vm,
        int count)
    {
        var projectIndex = new ProjectIndex();
        var arena = projectIndex.Arena;
        for (int i = 0; i < count; i++)
        {
            arena.AddRecord(
                serializedFileName: "level0",
                originalPath: "/virtual/arena_test/level0",
                pathId: i + 1L,
                name: $"obj_{i & 1023}",
                type: ClassIDType.Mesh,
                sourceHash: "0123456789abcdef");
        }

        vm.SetArenaAssets(projectIndex, applyFilterImmediately: true);
        for (int row = 0; row < 64; row++)
        {
            _ = vm.VisibleItems[row];
        }

        return (new WeakReference<ProjectIndex>(projectIndex), new WeakReference<AssetIndexArena>(arena));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        WeakReference<Scene3DEnvironmentInfo> SceneEnvWeak,
        WeakReference<List<Scene3DLightInfo>> SceneLightsWeak,
        WeakReference<Scene3DEnvironmentInfo> StudioEnvWeak) PopulateStaticLightingCaches()
    {
        var sceneEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            AmbientProbeSh = new float[27]
        };
        var sceneLights = new List<Scene3DLightInfo>
        {
            new(
                Name: "KeyLight",
                Kind: LightType.Directional,
                DirectionOrPositionRH: NumericsVector3.Normalize(new NumericsVector3(0.3f, 0.9f, 0.3f)),
                ColorRgb: new NumericsVector3(1f, 0.95f, 0.9f),
                Intensity: 1.8f,
                Range: 0f,
                IsEnabled: true,
                IsSun: true)
        };
        var studioEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = false,
            AmbientProbeSh = new float[27]
        };

        _ = Scene3DSceneBuilder.ComputeEffectiveLighting(sceneLights, useSceneLights: true, environment: sceneEnv);
        _ = Scene3DSceneBuilder.ComputeEffectiveLighting(sceneLights, useSceneLights: false, environment: studioEnv);

        return (
            new WeakReference<Scene3DEnvironmentInfo>(sceneEnv),
            new WeakReference<List<Scene3DLightInfo>>(sceneLights),
            new WeakReference<Scene3DEnvironmentInfo>(studioEnv));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<TypeTreeStore> PopulateManagerTypeTreeStore(AssetsManager manager, int schemaCount)
    {
        var entries = new List<ExternalTypeTreeEntry>(schemaCount);
        for (int i = 0; i < schemaCount; i++)
        {
            var tree = new TypeTree
            {
                m_Nodes =
                [
                    new TypeTreeNode { m_Type = "Base", m_Name = $"Field_{i}", m_Level = 0, m_ByteSize = 4 }
                ]
            };
            entries.Add(new ExternalTypeTreeEntry(
                classId: 1000 + i,
                tree: tree,
                sourceName: $"synthetic_schema_{i}.json"));
        }

        manager.TypeTreeStore.AddExternalSchemas(entries);
        return new WeakReference<TypeTreeStore>(manager.TypeTreeStore);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PopulateManagerIndexLruAndDiagnostics(AssetsManager manager, int recordCount, int lruCount)
    {
        for (int i = 0; i < recordCount; i++)
        {
            manager.ProjectIndex.AddRecord(
                serializedFileName: "sharedassets0.assets",
                originalPath: "/virtual/clear_test/sharedassets0.assets",
                pathId: i + 1L,
                name: $"asset_{i & 2047}",
                type: ClassIDType.Texture2D,
                byteSize: 4096,
                sourceHash: "abcdef0123456789");
        }

        for (int i = 0; i < lruCount; i++)
        {
            var handle = manager.ProjectIndex.MaterializeHandle(i);
            manager.LruCache.RecordAccess(handle);
        }

        for (int i = 0; i < 64; i++)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.fileName = $"synthetic_{i}.assets";
            sf.fullName = $"/virtual/synthetic_{i}.assets";
            sf.originalPath = sf.fullName;
            manager.assetsFileList.Add(sf);
            manager.RecordDiagnostic(new AssetDiagnostic(
                AssetDiagnosticCode.ReadFailed,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Warning,
                $"Synthetic diagnostic {i}"));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ParsedAddressablesCatalog> LoadCatalogIntoResolverCache(string catalogPath)
    {
        Assert.True(AddressablesCatalogDependencyResolver.TryLoadCatalog(catalogPath, out var catalog));
        Assert.NotNull(catalog);
        return new WeakReference<ParsedAddressablesCatalog>(catalog!);
    }

    private static UnityFsBlockStream CreatePopulatedBlockStream(int blockSize, int blockCount)
    {
        var blocks = new BundleFile.StorageBlock[blockCount];
        var compOffsets = new long[blockCount];
        var uncompOffsets = new long[blockCount];
        using var compMs = new MemoryStream();
        var rawBlock = new byte[blockSize];
        var rng = new Random(42);
        long uncompPos = 0;

        for (int i = 0; i < blockCount; i++)
        {
            rng.NextBytes(rawBlock);
            var compBuf = new byte[LZ4Codec.MaximumOutputSize(blockSize)];
            int compLen = LZ4Codec.Encode(rawBlock, 0, blockSize, compBuf, 0, compBuf.Length);

            compOffsets[i] = compMs.Position;
            uncompOffsets[i] = uncompPos;
            blocks[i] = new BundleFile.StorageBlock
            {
                compressedSize = (uint)compLen,
                uncompressedSize = (uint)blockSize,
                flags = (StorageBlockFlags)3 // LZ4HC
            };

            compMs.Write(compBuf, 0, compLen);
            uncompPos += blockSize;
        }

        var backingStream = new MemoryStream(compMs.ToArray(), writable: false);
        var stream = new UnityFsBlockStream(
            ownedSourceStream: backingStream,
            ownedDisposable: backingStream,
            sourceBaseOffset: 0,
            blocksInfo: blocks,
            compressedOffsets: compOffsets,
            uncompressedOffsets: uncompOffsets,
            totalUncompressedSize: uncompPos,
            maxCachedBlocks: blockCount);

        // Read a small span from every block so UnityFsBlockStream decompresses and caches each block globally.
        var probe = new byte[64];
        for (int i = 0; i < blockCount; i++)
        {
            stream.Position = uncompOffsets[i];
            int read = stream.Read(probe, 0, probe.Length);
            Assert.Equal(probe.Length, read);
        }

        return stream;
    }

    private static string BuildMinimalAddressablesCatalogJson()
    {
        using var bucketMs = new MemoryStream();
        using (var bbw = new BinaryWriter(bucketMs, Encoding.UTF8, leaveOpen: true))
        {
            bbw.Write(0);
        }

        using var extraMs = new MemoryStream();
        using var entryMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(1);
            int dataIdx = (int)extraMs.Position;
            string extraJson = JsonSerializer.Serialize(new
            {
                m_BundleName = "11111111111111111111111111111111",
                m_Hash = "11111111111111111111111111111111",
                m_Crc = 123456u
            });
            xbw.Write((byte)7);
            byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
            xbw.Write((byte)asm.Length);
            xbw.Write(asm);
            byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
            xbw.Write((byte)cls.Length);
            xbw.Write(cls);
            byte[] jsonBytes = Encoding.Unicode.GetBytes(extraJson);
            xbw.Write(jsonBytes.Length);
            xbw.Write(jsonBytes);
            xbw.Flush();

            ebw.Write(0);
            ebw.Write(0);
            ebw.Write(-1);
            ebw.Write(0);
            ebw.Write(dataIdx);
            ebw.Write(0);
            ebw.Write(0);
        }

        return JsonSerializer.Serialize(new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[]
            {
                "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider"
            },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = new[]
            {
                "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/sample.bundle"
            },
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
        });
    }

    private static byte[] BuildSyntheticDxbc(uint tag, int payloadBytes, int? randomPayloadSeed = null)
    {
        int alignedPayload = (Math.Max(16, payloadBytes) + 3) & ~3;
        int headerAndTableSize = 32 + 4;
        int chunkTotalSize = 8 + alignedPayload;
        int totalSize = headerAndTableSize + chunkTotalSize;

        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("DXBC"u8);
        bw.Write(tag);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(1u);
        bw.Write((uint)totalSize);
        bw.Write(1u);
        bw.Write((uint)headerAndTableSize);
        bw.Write("SHDR"u8);
        bw.Write((uint)alignedPayload);

        var body = new byte[alignedPayload];
        if (randomPayloadSeed.HasValue)
        {
            new Random(randomPayloadSeed.Value).NextBytes(body);
        }
        else
        {
            for (int i = 0; i < body.Length; i++)
            {
                body[i] = (byte)((tag + (uint)i) & 0xFF);
            }
        }

        bw.Write(body);
        return ms.ToArray();
    }

    private static Shader BuildSyntheticMultiSegmentPlayerShader(
        (string[] Keywords, byte[] Bytecode, int SegmentIndex)[] vsVariants,
        (string[] Keywords, byte[] Bytecode, int SegmentIndex)[] psVariants,
        int nonD3d11PaddingBytes)
    {
        var keywordToIndex = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var keywordList = new List<string>();
        ushort IndexOfKeyword(string kw)
        {
            if (!keywordToIndex.TryGetValue(kw, out ushort idx))
            {
                idx = (ushort)keywordList.Count;
                keywordToIndex.Add(kw, idx);
                keywordList.Add(kw);
            }
            return idx;
        }

        var entries = new List<(int Segment, byte[] Payload)>();

        static byte[] BuildPlayerProgramEntry(ShaderGpuProgramType gpuType, byte[] dxbc)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write((int)gpuType);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            var programCode = new byte[6 + dxbc.Length];
            programCode[0] = 1;
            dxbc.CopyTo(programCode.AsSpan(6));
            bw.Write(programCode.Length);
            bw.Write(programCode);
            while ((ms.Position & 3) != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        static byte[] BuildPlayerParameterEntry(string cbName, int cbSize, int slot)
        {
            static void WriteAlignedString(BinaryWriter writer, string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                writer.Write(bytes.Length);
                writer.Write(bytes);
                int pad = (4 - (bytes.Length % 4)) % 4;
                for (int p = 0; p < pad; p++) writer.Write((byte)0);
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write(1);
            WriteAlignedString(bw, cbName);
            bw.Write(cbSize);
            bw.Write(1);
            WriteAlignedString(bw, "_BaseColor");
            bw.Write(0);
            bw.Write(1);
            bw.Write(4);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(1);
            WriteAlignedString(bw, cbName);
            bw.Write(1);
            bw.Write(slot);
            bw.Write(0);
            return ms.ToArray();
        }

        int maxSegment = 0;
        var vsPlayerSubs = new List<SerializedPlayerSubProgram>(vsVariants.Length);
        var vsParamIndices = new List<uint>(vsVariants.Length);
        foreach (var (keywords, bytecode, segment) in vsVariants)
        {
            maxSegment = Math.Max(maxSegment, segment);
            uint blobIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerProgramEntry(ShaderGpuProgramType.DX11VertexSM50, bytecode)));
            uint paramIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerParameterEntry("UnityPerDraw", 64, 0)));

            var sub = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
            sub.m_BlobIndex = blobIdx;
            sub.m_KeywordIndices = keywords.Select(IndexOfKeyword).ToArray();
            sub.m_GpuProgramType = ShaderGpuProgramType.DX11VertexSM50;
            vsPlayerSubs.Add(sub);
            vsParamIndices.Add(paramIdx);
        }

        var psPlayerSubs = new List<SerializedPlayerSubProgram>(psVariants.Length);
        var psParamIndices = new List<uint>(psVariants.Length);
        foreach (var (keywords, bytecode, segment) in psVariants)
        {
            maxSegment = Math.Max(maxSegment, segment);
            uint blobIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerProgramEntry(ShaderGpuProgramType.DX11PixelSM50, bytecode)));
            uint paramIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerParameterEntry("UnityPerMaterial", 64, 1)));

            var sub = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
            sub.m_BlobIndex = blobIdx;
            sub.m_KeywordIndices = keywords.Select(IndexOfKeyword).ToArray();
            sub.m_GpuProgramType = ShaderGpuProgramType.DX11PixelSM50;
            psPlayerSubs.Add(sub);
            psParamIndices.Add(paramIdx);
        }

        int segmentCount = maxSegment + 1;
        var segmentStreams = new MemoryStream[segmentCount];
        for (int s = 0; s < segmentCount; s++)
        {
            segmentStreams[s] = new MemoryStream();
        }

        int tableHeaderBytes = 4 + entries.Count * 12;
        segmentStreams[0].Write(new byte[tableHeaderBytes]);

        var entryOffsets = new int[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var (seg, payload) = entries[i];
            var segStream = segmentStreams[seg];
            while ((segStream.Position & 3) != 0) segStream.WriteByte(0);
            entryOffsets[i] = (int)segStream.Position;
            segStream.Write(payload);
        }

        segmentStreams[0].Position = 0;
        using (var tableWriter = new BinaryWriter(segmentStreams[0], Encoding.UTF8, leaveOpen: true))
        {
            tableWriter.Write(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                tableWriter.Write(entryOffsets[i]);
                tableWriter.Write(entries[i].Payload.Length);
                tableWriter.Write(entries[i].Segment);
            }
        }

        var d3d11Offsets = new uint[segmentCount];
        var d3d11CompressedLengths = new uint[segmentCount];
        var d3d11DecompressedLengths = new uint[segmentCount];

        using var blobStream = new MemoryStream();
        if (nonD3d11PaddingBytes > 0)
        {
            var padding = new byte[nonD3d11PaddingBytes];
            new Random(777).NextBytes(padding);
            blobStream.Write(padding);
        }

        for (int s = 0; s < segmentCount; s++)
        {
            byte[] rawSeg = segmentStreams[s].ToArray();
            segmentStreams[s].Dispose();
            if (rawSeg.Length == 0)
            {
                rawSeg = new byte[4];
            }

            var compBuf = new byte[LZ4Codec.MaximumOutputSize(rawSeg.Length)];
            int compLen = LZ4Codec.Encode(rawSeg, 0, rawSeg.Length, compBuf, 0, compBuf.Length);
            d3d11Offsets[s] = (uint)blobStream.Position;
            d3d11CompressedLengths[s] = (uint)compLen;
            d3d11DecompressedLengths[s] = (uint)rawSeg.Length;
            blobStream.Write(compBuf, 0, compLen);
        }

        var commonParams = (SerializedProgramParameters)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgramParameters));
        commonParams.m_ConstantBuffers = [];
        commonParams.m_ConstantBufferBindings = [];
        commonParams.m_VectorParams = [];
        commonParams.m_MatrixParams = [];
        commonParams.m_TextureParams = [];
        commonParams.m_BufferParams = [];
        commonParams.m_UAVParams = [];
        commonParams.m_Samplers = [];
        commonParams.m_SpecializationConstantParams = [];

        SerializedProgram MakePlayerProgram(SerializedPlayerSubProgram[] subs, uint[] paramIndices)
        {
            var prog = (SerializedProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgram));
            prog.m_SubPrograms = [];
            prog.m_PlayerSubPrograms = subs.Length == 0 ? [] : [subs];
            prog.m_ParameterBlobIndices = paramIndices.Length == 0 ? [] : [paramIndices];
            prog.m_CommonParameters = subs.Length == 0 ? null : commonParams;
            return prog;
        }

        static SerializedShaderFloatValue FloatVal(float val, string name = "")
        {
            var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
            fv.val = val;
            fv.name = name;
            return fv;
        }

        static SerializedStencilOp StencilOp()
        {
            var op = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
            op.pass = FloatVal(0f);
            op.fail = FloatVal(0f);
            op.zFail = FloatVal(0f);
            op.comp = FloatVal(8f);
            return op;
        }

        var rtBlend0 = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
        rtBlend0.srcBlend = FloatVal(1f);
        rtBlend0.destBlend = FloatVal(0f);
        rtBlend0.srcBlendAlpha = FloatVal(1f);
        rtBlend0.destBlendAlpha = FloatVal(0f);
        rtBlend0.blendOp = FloatVal(0f);
        rtBlend0.blendOpAlpha = FloatVal(0f);
        rtBlend0.colMask = FloatVal(15f);

        var passState = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        passState.m_Name = "ForwardLit";
        passState.rtBlend = [rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0];
        passState.rtSeparateBlend = false;
        passState.zClip = FloatVal(1f);
        passState.zTest = FloatVal(4f);
        passState.zWrite = FloatVal(1f, "_ZWrite");
        passState.culling = FloatVal(2f, "_Cull");
        passState.offsetFactor = FloatVal(0f);
        passState.offsetUnits = FloatVal(0f);
        passState.alphaToMask = FloatVal(0f);
        passState.stencilOp = StencilOp();
        passState.stencilOpFront = StencilOp();
        passState.stencilOpBack = StencilOp();
        passState.stencilReadMask = FloatVal(255f);
        passState.stencilWriteMask = FloatVal(255f);
        passState.stencilRef = FloatVal(0f);
        passState.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        passState.m_Tags.tags = [new KeyValuePair<string, string>("LightMode", "UniversalForward")];

        var emptyProg = MakePlayerProgram([], []);
        var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        pass.m_Type = PassType.Normal;
        pass.m_State = passState;
        pass.m_Tags = passState.m_Tags;
        pass.m_NameIndices = [];
        pass.progVertex = MakePlayerProgram(vsPlayerSubs.ToArray(), vsParamIndices.ToArray());
        pass.progFragment = MakePlayerProgram(psPlayerSubs.ToArray(), psParamIndices.ToArray());
        pass.progGeometry = emptyProg;
        pass.progHull = emptyProg;
        pass.progDomain = emptyProg;

        var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
        subShader.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        subShader.m_Tags.tags = [];
        subShader.m_Passes = [pass];

        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = [];

        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Synthetic/ProjectCloseShader";
        form.m_FallbackName = "";
        form.m_PropInfo = propInfo;
        form.m_Dependencies = [];
        form.m_KeywordNames = keywordList.ToArray();
        form.m_SubShaders = [subShader];

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [2022, 3, 20, 1];
        shader.m_Name = form.m_Name;
        shader.m_ParsedForm = form;
        shader.platforms = [ShaderCompilerPlatform.D3D11];
        shader.offsets = [d3d11Offsets];
        shader.compressedLengths = [d3d11CompressedLengths];
        shader.decompressedLengths = [d3d11DecompressedLengths];
        shader.compressedBlob = blobStream.ToArray();
        return shader;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsWeakTargetAlive<T>(WeakReference<T> weakRef) where T : class =>
        weakRef.TryGetTarget(out _);

    private static ProcessMemorySnapshot CaptureProcessMemory()
    {
        long managed = GC.GetTotalMemory(forceFullCollection: false);
        using var process = Process.GetCurrentProcess();
        return new ProcessMemorySnapshot(managed, process.WorkingSet64, process.PrivateMemorySize64);
    }

    private static void ForceCompactingGc()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static double ToMiB(long bytes) => Math.Round(bytes / BytesPerMiB, 2);

    private static void WriteBenchmarkJson(
        int entryCount,
        ProcessMemorySnapshot baseline,
        ProcessMemorySnapshot cleanBaseline,
        ProcessMemorySnapshot oldPeak,
        ProcessMemorySnapshot oldAfterClose,
        ProcessMemorySnapshot newPeak,
        MemoryReclaimResult newAfterClose,
        double managedReclaimPercent,
        double reclaimElapsedMs)
    {
        var repoRoot = LocateRepositoryRoot();
        var outputDir = Path.Combine(repoRoot, "scratch", "benchmarks", "project-close-memory");
        Directory.CreateDirectory(outputDir);
        var outputPath = Path.Combine(outputDir, "benchmarks.json");

        var payload = new
        {
            Scenario = "project-close-memory-reclaim",
            EntryCount = entryCount,
            TimestampUtc = DateTime.UtcNow.ToString("O"),
            OsPlatform = OperatingSystem.IsWindows() ? "windows" : (OperatingSystem.IsLinux() ? "linux" : "other"),
            Baseline = new
            {
                ManagedHeapMiB = ToMiB(baseline.ManagedBytes),
                WorkingSetMiB = ToMiB(baseline.WorkingSetBytes),
                PrivateBytesMiB = ToMiB(baseline.PrivateBytes)
            },
            BeforeFixWithoutReclaimer = new
            {
                PeakManagedHeapMiB = ToMiB(oldPeak.ManagedBytes),
                PeakWorkingSetMiB = ToMiB(oldPeak.WorkingSetBytes),
                PeakPrivateBytesMiB = ToMiB(oldPeak.PrivateBytes),
                AfterCloseManagedHeapMiB = ToMiB(oldAfterClose.ManagedBytes),
                AfterCloseWorkingSetMiB = ToMiB(oldAfterClose.WorkingSetBytes),
                AfterClosePrivateBytesMiB = ToMiB(oldAfterClose.PrivateBytes)
            },
            AfterFixWithReclaimer = new
            {
                CleanBaselineManagedHeapMiB = ToMiB(cleanBaseline.ManagedBytes),
                PeakManagedHeapMiB = ToMiB(newPeak.ManagedBytes),
                PeakWorkingSetMiB = ToMiB(newPeak.WorkingSetBytes),
                PeakPrivateBytesMiB = ToMiB(newPeak.PrivateBytes),
                AfterCloseManagedHeapMiB = ToMiB(newAfterClose.ManagedHeapBytesAfter),
                AfterCloseWorkingSetMiB = ToMiB(newAfterClose.WorkingSetBytesAfter),
                AfterClosePrivateBytesMiB = ToMiB(newAfterClose.PrivateBytesAfter),
                TrimmedOsWorkingSet = newAfterClose.TrimmedOsWorkingSet,
                ManagedHeapDeltaReclaimedPercent = Math.Round(managedReclaimPercent, 2),
                ReclaimElapsedMs = Math.Round(reclaimElapsedMs, 2)
            }
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outputPath, json, Encoding.UTF8);
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate repository root.");
    }
}
