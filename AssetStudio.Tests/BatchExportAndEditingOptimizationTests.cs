#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.BatchExport;
using AssetStudio.Editing;
using AssetStudio.Interchange;
using AssetStudio.Modding;
using SkiaSharp;
using UkooLabs.FbxSharpie;
using UkooLabs.FbxSharpie.Tokens.Value;
using UkooLabs.FbxSharpie.Tokens.ValueArray;
using Xunit;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class BatchExportAndEditingOptimizationTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";

    private static string Fixture60005Bundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture60005PlayerAssets =>
        UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");

    private sealed class SyntheticImported : IImported
    {
        public ImportedFrame RootFrame { get; set; } = new();
        public List<ImportedMesh> MeshList { get; set; } = new();
        public List<ImportedMaterial> MaterialList { get; set; } = new();
        public List<ImportedTexture> TextureList { get; set; } = new();
        public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
        public List<ImportedMorph> MorphList { get; set; } = new();
        public List<ImportedCamera> CameraList { get; set; } = new();
        public List<ImportedLight> LightList { get; set; } = new();
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir(string prefix)
        {
            Path = Directory.CreateTempSubdirectory(prefix).FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ByteBackpressureGate_EnforcesBudgetWaits_AndAllowsOversizedSingleItem()
    {
        const long maxPendingBytes = 2048;
        using var gate = new ByteBackpressureGate(maxPendingBytes);
        var items = Enumerable.Range(0, 8).ToArray();
        var concurrency = new PipelineStageConcurrency(
            DiscoveryAndResolve: 1,
            ReadAndLoad: 1,
            DecodeAndConvert: 4,
            Encode: 1,
            Write: 1,
            Validate: 1,
            BoundedQueueCapacity: 8,
            MaxPendingWriteBytes: maxPendingBytes,
            InputStorageKind: StorageMediaKind.NvmeSsd,
            OutputStorageKind: StorageMediaKind.NvmeSsd);

        int writtenCount = 0;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await BoundedStagedPipeline.RunAsync(
            items,
            concurrency,
            prepareStage: (item, _, _) => ValueTask.FromResult((Item: item, Payload: new byte[1024])),
            estimatePendingBytes: static prepared => prepared.Payload.LongLength,
            writeStage: async (prepared, ct) =>
            {
                await Task.Delay(15, ct).ConfigureAwait(false);
                Interlocked.Increment(ref writtenCount);
                return prepared.Item;
            },
            backpressureGate: gate,
            cancellationToken: timeoutCts.Token);

        Assert.Equal(items.Length, writtenCount);
        Assert.True(gate.BackpressureWaitCount > 0);
        Assert.True(gate.PeakInFlightBytes <= maxPendingBytes);
        Assert.Equal(0L, gate.InFlightBytes);

        using var oversizedGate = new ByteBackpressureGate(1024);
        await BoundedStagedPipeline.RunAsync(
            new[] { 0 },
            concurrency,
            prepareStage: (item, _, _) => ValueTask.FromResult(new byte[4096]),
            estimatePendingBytes: static payload => payload.LongLength,
            writeStage: static (_, _) => ValueTask.FromResult(true),
            backpressureGate: oversizedGate,
            cancellationToken: timeoutCts.Token);

        Assert.Equal(4096L, oversizedGate.PeakInFlightBytes);
        Assert.Equal(0L, oversizedGate.InFlightBytes);
    }

    [Fact]
    public async Task ByteBackpressureGate_CancellationDuringWait_ReleasesInFlightBytesCleanly()
    {
        using var gate = new ByteBackpressureGate(100);

        for (int iteration = 0; iteration < 25; iteration++)
        {
            var initialLease = await gate.AcquireAsync(100);
            using var waiterCts = new CancellationTokenSource();
            var waiters = new Task<ByteBackpressureLease?>[4];

            for (int w = 0; w < waiters.Length; w++)
            {
                waiters[w] = AcquireAllowCancelAsync(gate, 60, waiterCts.Token);
            }

            long waitsBeforeCancel = gate.BackpressureWaitCount;
            Assert.True(waitsBeforeCancel >= 4);

            var releaseTask = Task.Run(() => initialLease.Dispose());
            var cancelTask = Task.Run(() => waiterCts.Cancel());
            await Task.WhenAll(releaseTask, cancelTask);

            ByteBackpressureLease?[] leases = await Task.WhenAll(waiters);
            for (int w = 0; w < leases.Length; w++)
            {
                leases[w]?.Dispose();
            }

            Assert.Equal(0L, gate.InFlightBytes);
        }

        using var finalLease = gate.Acquire(100);
        Assert.Equal(100L, gate.InFlightBytes);
        finalLease.Dispose();
        Assert.Equal(0L, gate.InFlightBytes);
    }

    private static async Task<ByteBackpressureLease?> AcquireAllowCancelAsync(
        ByteBackpressureGate gate,
        long bytes,
        CancellationToken ct)
    {
        try
        {
            return await gate.AcquireAsync(bytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    [Fact]
    public async Task BoundedStagedPipeline_ErrorIsolation_DrainsRemainingIndicesStrictlyInOrder()
    {
        var items = Enumerable.Range(0, 12).ToArray();
        var concurrency = new PipelineStageConcurrency(
            DiscoveryAndResolve: 1,
            ReadAndLoad: 3,
            DecodeAndConvert: 3,
            Encode: 1,
            Write: 3,
            Validate: 1,
            BoundedQueueCapacity: 6,
            MaxPendingWriteBytes: 64 * 1024,
            InputStorageKind: StorageMediaKind.NvmeSsd,
            OutputStorageKind: StorageMediaKind.NvmeSsd);

        var twoStageErrors = new List<int>();
        var twoStageAttemptedOrder = new List<int>();
        var twoStageFinalizedOrder = new List<int>();

        await BoundedStagedPipeline.RunAsync(
            items,
            concurrency,
            prepareStage: async (item, idx, ct) =>
            {
                await Task.Delay((items.Length - idx) * 2, ct).ConfigureAwait(false);
                if (idx == 2)
                {
                    throw new InvalidOperationException("prepare failed");
                }
                return item;
            },
            estimatePendingBytes: static _ => 64,
            writeStage: async (prepared, ct) =>
            {
                await Task.Delay(1, ct).ConfigureAwait(false);
                if (prepared == 5)
                {
                    throw new InvalidOperationException("write failed");
                }
                return prepared;
            },
            finalizeInOrder: (written, idx) =>
            {
                twoStageAttemptedOrder.Add(idx);
                if (idx == 9)
                {
                    throw new InvalidOperationException("finalize failed");
                }
                twoStageFinalizedOrder.Add(written);
            },
            onError: (_, idx, _) => twoStageErrors.Add(idx));

        Assert.Equal(new[] { 2, 5, 9 }, twoStageErrors.OrderBy(static x => x).ToArray());
        Assert.Equal(new[] { 0, 1, 3, 4, 6, 7, 8, 9, 10, 11 }, twoStageAttemptedOrder);
        Assert.Equal(new[] { 0, 1, 3, 4, 6, 7, 8, 10, 11 }, twoStageFinalizedOrder);

        var threeStageErrors = new List<int>();
        var threeStageAttemptedOrder = new List<int>();
        var threeStageFinalizedOrder = new List<int>();

        await BoundedStagedPipeline.RunAsync(
            items,
            concurrency,
            loadStage: (item, idx, _) =>
            {
                if (idx == 2)
                {
                    throw new InvalidOperationException("load failed");
                }
                return ValueTask.FromResult(item);
            },
            processStage: async (loaded, idx, ct) =>
            {
                await Task.Delay((items.Length - idx) * 2, ct).ConfigureAwait(false);
                if (idx == 5)
                {
                    throw new InvalidOperationException("process failed");
                }
                return loaded;
            },
            estimatePendingBytes: static _ => 64,
            writeStage: (prepared, _) =>
            {
                if (prepared == 9)
                {
                    throw new InvalidOperationException("write failed");
                }
                return ValueTask.FromResult(prepared);
            },
            finalizeInOrder: (written, idx) =>
            {
                threeStageAttemptedOrder.Add(idx);
                threeStageFinalizedOrder.Add(written);
            },
            onError: (_, idx, _) => threeStageErrors.Add(idx));

        Assert.Equal(new[] { 2, 5, 9 }, threeStageErrors.OrderBy(static x => x).ToArray());
        Assert.Equal(new[] { 0, 1, 3, 4, 6, 7, 8, 10, 11 }, threeStageAttemptedOrder);
        Assert.Equal(new[] { 0, 1, 3, 4, 6, 7, 8, 10, 11 }, threeStageFinalizedOrder);
    }

    [Fact]
    public async Task BoundedStagedPipeline_FaultInsideOnError_CancelsUpstreamProducersWithoutHanging()
    {
        var items = Enumerable.Range(0, 64).ToArray();
        var concurrency = new PipelineStageConcurrency(
            DiscoveryAndResolve: 1,
            ReadAndLoad: 2,
            DecodeAndConvert: 2,
            Encode: 1,
            Write: 2,
            Validate: 1,
            BoundedQueueCapacity: 2,
            MaxPendingWriteBytes: 4096,
            InputStorageKind: StorageMediaKind.NvmeSsd,
            OutputStorageKind: StorageMediaKind.NvmeSsd);

        using (var gate = new ByteBackpressureGate(4096))
        using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var thrown = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                await BoundedStagedPipeline.RunAsync(
                    items,
                    concurrency,
                    prepareStage: async (item, idx, ct) =>
                    {
                        if (idx > 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                        }
                        return item;
                    },
                    estimatePendingBytes: static _ => 128,
                    writeStage: static (prepared, _) =>
                    {
                        if (prepared == 0)
                        {
                            throw new InvalidOperationException("trigger downstream fault");
                        }
                        return ValueTask.FromResult(prepared);
                    },
                    onError: static (_, _, _) => throw new InvalidDataException("onError-fault"),
                    backpressureGate: gate,
                    cancellationToken: timeoutCts.Token);
            });

            Assert.Equal("onError-fault", thrown.Message);
            Assert.Equal(0L, gate.InFlightBytes);
        }

        using (var gate3 = new ByteBackpressureGate(4096))
        using (var timeoutCts3 = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var thrown3 = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                await BoundedStagedPipeline.RunAsync(
                    items,
                    concurrency,
                    loadStage: async (item, idx, ct) =>
                    {
                        if (idx > 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                        }
                        return item;
                    },
                    processStage: static (loaded, _, _) => ValueTask.FromResult(loaded),
                    estimatePendingBytes: static _ => 128,
                    writeStage: static (prepared, _) =>
                    {
                        if (prepared == 0)
                        {
                            throw new InvalidOperationException("trigger downstream fault");
                        }
                        return ValueTask.FromResult(prepared);
                    },
                    onError: static (_, _, _) => throw new InvalidDataException("onError-fault-3"),
                    backpressureGate: gate3,
                    cancellationToken: timeoutCts3.Token);
            });

            Assert.Equal("onError-fault-3", thrown3.Message);
            Assert.Equal(0L, gate3.InFlightBytes);
        }
    }

    [Fact]
    public void AdaptivePipelineConcurrency_CalculatesValidBudgets_ScalesForItemSize_AndOrdersBySourceLocality()
    {
        using var temp = new TempDir("as-adaptive-");
        PipelineStageConcurrency runtimePlan = AdaptivePipelineConcurrency.Calculate(
            temp.Path,
            temp.Path,
            estimatedBytesPerItem: 2L * 1024 * 1024,
            maxDegreeOfParallelism: 8);

        Assert.True(runtimePlan.DiscoveryAndResolve >= 1);
        Assert.True(runtimePlan.ReadAndLoad >= 1);
        Assert.True(runtimePlan.DecodeAndConvert >= 1);
        Assert.True(runtimePlan.Encode >= 1);
        Assert.True(runtimePlan.Write >= 1);
        Assert.True(runtimePlan.Validate >= 1);
        Assert.True(runtimePlan.BoundedQueueCapacity >= 2);
        Assert.True(runtimePlan.MaxPendingWriteBytes > 0);

        PipelineStageConcurrency hddPlan = AdaptivePipelineConcurrency.CalculateForMedia(
            StorageMediaKind.Hdd,
            StorageMediaKind.Hdd,
            availableMemoryBytes: 512L * 1024 * 1024,
            estimatedBytesPerItem: 1L * 1024 * 1024,
            processorCount: 16);

        Assert.Equal(1, hddPlan.ReadAndLoad);
        Assert.Equal(1, hddPlan.Write);

        PipelineStageConcurrency nvmePlan = AdaptivePipelineConcurrency.CalculateForMedia(
            StorageMediaKind.NvmeSsd,
            StorageMediaKind.NvmeSsd,
            availableMemoryBytes: 512L * 1024 * 1024,
            estimatedBytesPerItem: 1L * 1024 * 1024,
            processorCount: 16);

        Assert.True(nvmePlan.ReadAndLoad > hddPlan.ReadAndLoad);
        Assert.True(nvmePlan.Write > hddPlan.Write);

        PipelineStageConcurrency smallItemPlan = AdaptivePipelineConcurrency.CalculateForMedia(
            StorageMediaKind.NvmeSsd,
            StorageMediaKind.NvmeSsd,
            availableMemoryBytes: 128L * 1024 * 1024,
            estimatedBytesPerItem: 1L * 1024 * 1024,
            processorCount: 16);

        PipelineStageConcurrency largeItemPlan = AdaptivePipelineConcurrency.CalculateForMedia(
            StorageMediaKind.NvmeSsd,
            StorageMediaKind.NvmeSsd,
            availableMemoryBytes: 128L * 1024 * 1024,
            estimatedBytesPerItem: 64L * 1024 * 1024,
            processorCount: 16);

        Assert.True(largeItemPlan.DecodeAndConvert < smallItemPlan.DecodeAndConvert);
        Assert.True(largeItemPlan.Encode < smallItemPlan.Encode);
        Assert.True(largeItemPlan.DecodeAndConvert >= 1);
        Assert.True(largeItemPlan.Encode >= 1);

        using var amA = new AssetsManager();
        amA.LoadFiles(Fixture60005Bundle);
        SerializedFile fileA = Assert.Single(amA.assetsFileList);

        using var amB = new AssetsManager();
        amB.LoadFiles(Fixture60005PlayerAssets);
        SerializedFile fileB = Assert.Single(amB.assetsFileList);

        var items = new (string Label, SerializedFile? Source, long ByteStart)[]
        {
            ("a-late", fileA, 500),
            ("null-item", null, 10),
            ("b-mid", fileB, 300),
            ("a-early-tie-1", fileA, 100),
            ("b-early", fileB, 50),
            ("a-early-tie-2", fileA, 100)
        };

        IReadOnlyList<LocalityOrderedItem<(string Label, SerializedFile? Source, long ByteStart)>> ordered =
            AdaptivePipelineConcurrency.OrderBySourceLocality(
                items,
                static x => x.Source,
                static x => x.ByteStart);

        Assert.Equal(items.Length, ordered.Count);
        Assert.Equal(
            new[] { "a-early-tie-1", "a-early-tie-2", "a-late", "b-early", "b-mid", "null-item" },
            ordered.Select(static x => x.Item.Label).ToArray());
        Assert.Equal(
            new[] { 3, 5, 0, 4, 2, 1 },
            ordered.Select(static x => x.CanonicalIndex).ToArray());
    }

    [Fact]
    public async Task SharedExportAssetCache_DeduplicatesInFlight_SkipsFaults_EvictsLru_AndTracksNormalMaps()
    {
        using var cache = new SharedExportAssetCache(250);
        using var amA = new AssetsManager();
        amA.LoadFiles(Fixture60005Bundle);
        SerializedFile fileA = Assert.Single(amA.assetsFileList);

        using var amB = new AssetsManager();
        amB.LoadFiles(Fixture60005PlayerAssets);
        SerializedFile fileB = Assert.Single(amB.assetsFileList);

        var asyncKey = new SharedAssetCacheKey(fileA, 1001, "async_item");
        int asyncFactoryCalls = 0;
        Task<byte[]>[] asyncTasks = Enumerable.Range(0, 16)
            .Select(_ => cache.GetOrAddAsync(
                asyncKey,
                async ct =>
                {
                    Interlocked.Increment(ref asyncFactoryCalls);
                    await Task.Delay(25, ct).ConfigureAwait(false);
                    return new byte[50];
                },
                static bytes => bytes.LongLength))
            .ToArray();

        byte[][] asyncResults = await Task.WhenAll(asyncTasks);
        Assert.Equal(1, asyncFactoryCalls);
        Assert.All(asyncResults, r => Assert.Same(asyncResults[0], r));
        Assert.Equal(1L, cache.Misses);
        Assert.Equal(15L, cache.Hits);

        var syncKey = new SharedAssetCacheKey(fileA, 1002, "sync_item");
        int syncFactoryCalls = 0;
        using var startGate = new ManualResetEventSlim(false);
        Task<byte[]>[] syncTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                startGate.Wait();
                return cache.GetOrAdd(
                    syncKey,
                    () =>
                    {
                        Interlocked.Increment(ref syncFactoryCalls);
                        Thread.Sleep(25);
                        return new byte[50];
                    },
                    static bytes => bytes.LongLength);
            }))
            .ToArray();
        startGate.Set();

        byte[][] syncResults = await Task.WhenAll(syncTasks);
        Assert.Equal(1, syncFactoryCalls);
        Assert.All(syncResults, r => Assert.Same(syncResults[0], r));

        var faultSyncKey = new SharedAssetCacheKey(fileA, 1003, "fault_sync");
        int faultSyncCalls = 0;
        Assert.Throws<InvalidOperationException>(() =>
            cache.GetOrAdd<byte[]>(
                faultSyncKey,
                () =>
                {
                    faultSyncCalls++;
                    throw new InvalidOperationException("sync-boom");
                },
                static b => b.LongLength));
        Assert.False(cache.TryGet<byte[]>(faultSyncKey, out _));
        byte[] recoveredSync = cache.GetOrAdd(
            faultSyncKey,
            () =>
            {
                faultSyncCalls++;
                return new byte[10];
            },
            static b => b.LongLength);
        Assert.Equal(2, faultSyncCalls);
        Assert.Equal(10, recoveredSync.Length);

        var faultAsyncKey = new SharedAssetCacheKey(fileA, 1004, "fault_async");
        int faultAsyncCalls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrAddAsync<byte[]>(
                faultAsyncKey,
                _ =>
                {
                    faultAsyncCalls++;
                    return Task.FromException<byte[]>(new InvalidOperationException("async-boom"));
                },
                static b => b.LongLength));
        Assert.False(cache.TryGet<byte[]>(faultAsyncKey, out _));
        byte[] recoveredAsync = await cache.GetOrAddAsync(
            faultAsyncKey,
            _ =>
            {
                faultAsyncCalls++;
                return Task.FromResult(new byte[10]);
            },
            static b => b.LongLength);
        Assert.Equal(2, faultAsyncCalls);
        Assert.Equal(10, recoveredAsync.Length);

        using var lruCache = new SharedExportAssetCache(250);
        var keyA = new SharedAssetCacheKey(fileA, 1, "lru");
        var keyB = new SharedAssetCacheKey(fileA, 2, "lru");
        var keyC = new SharedAssetCacheKey(fileA, 3, "lru");
        var keyTooLarge = new SharedAssetCacheKey(fileA, 4, "lru");

        Assert.True(lruCache.TryAdd(keyA, new byte[100], 100));
        Assert.True(lruCache.TryAdd(keyB, new byte[100], 100));
        Assert.True(lruCache.TryGet<byte[]>(keyA, out _));
        Assert.True(lruCache.TryAdd(keyC, new byte[100], 100));

        Assert.Equal(1L, lruCache.Evictions);
        Assert.Equal(200L, lruCache.CurrentEstimatedBytes);
        Assert.Equal(2, lruCache.EntryCount);
        Assert.True(lruCache.TryGet<byte[]>(keyA, out _));
        Assert.False(lruCache.TryGet<byte[]>(keyB, out _));
        Assert.True(lruCache.TryGet<byte[]>(keyC, out _));
        Assert.False(lruCache.TryAdd(keyTooLarge, new byte[300], 300));
        Assert.Equal(2, lruCache.EntryCount);

        cache.MarkNormalMap(fileA, 777);
        cache.MarkNormalMap(null, 888);
        Assert.True(cache.IsKnownNormalMap(fileA, 777));
        Assert.False(cache.IsKnownNormalMap(fileB, 777));
        Assert.False(cache.IsKnownNormalMap(null, 888));
    }

    [Fact]
    public void ModelConverter_PushSharedCache_ReusesConvertedFlatMeshAcrossInstances()
    {
        using var am = new AssetsManager();
        am.LoadFiles(Fixture60005Bundle);
        SerializedFile sf = Assert.Single(am.assetsFileList);

        GameObject? staticMeshGo = sf.Objects
            .OfType<GameObject>()
            .FirstOrDefault(go =>
                go.m_MeshRenderer != null
                && go.m_SkinnedMeshRenderer == null
                && go.m_MeshFilter != null
                && go.m_MeshFilter.m_Mesh.TryGet(out Mesh? mesh)
                && mesh != null
                && mesh.m_VertexCount > 0);

        Assert.NotNull(staticMeshGo);

        using var sharedCache = new SharedExportAssetCache(64L * 1024 * 1024);
        ImportedFlatMeshData firstFlat;
        ImportedFlatMeshData secondFlat;
        long missesAfterFirst;
        long hitsAfterFirst;

        using (ModelConverter.PushSharedCache(sharedCache))
        {
            using (var first = ModelConverter.CreateForScene("SceneOne", new[] { staticMeshGo! }, ImageFormat.Png))
            {
                Assert.Same(sharedCache, first.SharedCache);
                Assert.NotEmpty(first.MeshList);
                firstFlat = Assert.IsType<ImportedFlatMeshData>(first.MeshList[0].FlatData);
                missesAfterFirst = sharedCache.Misses;
                hitsAfterFirst = sharedCache.Hits;
                Assert.True(missesAfterFirst >= 1);
            }

            using (var second = ModelConverter.CreateForScene("SceneTwo", new[] { staticMeshGo! }, ImageFormat.Png))
            {
                Assert.Same(sharedCache, second.SharedCache);
                Assert.NotEmpty(second.MeshList);
                secondFlat = Assert.IsType<ImportedFlatMeshData>(second.MeshList[0].FlatData);
                Assert.True(sharedCache.Hits >= hitsAfterFirst + 1);
                Assert.Equal(missesAfterFirst, sharedCache.Misses);
            }
        }

        Assert.Equal(firstFlat.VertexCount, secondFlat.VertexCount);
        Assert.Same(firstFlat.Positions, secondFlat.Positions);

        using var uncached = ModelConverter.CreateForScene("SceneOutside", new[] { staticMeshGo! }, ImageFormat.Png);
        Assert.Null(uncached.SharedCache);
    }

    [Fact]
    public void BatchExportManifestJournal_RecoversFirstRunCrashTail_RejectsMismatchedFingerprint_AndCompactsAtomically()
    {
        using var temp = new TempDir("as-manifest-journal-");
        string manifestPath = Path.Combine(temp.Path, "export.manifest.json");
        const string expectedFingerprint = "fp-matching-001";

        BatchExportManifestEntry entry1 = CreateManifestEntry(1, "asset_one.png");
        BatchExportManifestEntry entry2 = CreateManifestEntry(2, "asset_two.png");
        BatchExportManifestEntry entry3 = CreateManifestEntry(3, "asset_three.png");

        using (var journal = new BatchExportManifestJournal(manifestPath, expectedFingerprint, resetExistingJournal: true))
        {
            journal.Append(entry1);
            journal.Append(entry2);
            Assert.Equal(2, journal.FlushDelta());
            Assert.Equal(2L, journal.FlushedEntryCount);
        }

        string journalPath = BatchExportManifestJournal.GetJournalPath(manifestPath);
        Assert.False(File.Exists(manifestPath));
        Assert.True(File.Exists(journalPath));

        File.AppendAllText(journalPath, "{\"recordType\":\"entry\",\"entry\":{\"pathId\":99", new UTF8Encoding(false));

        BatchExportManifest? recovered = BatchExportManifest.TryLoadFromFile(manifestPath);
        Assert.NotNull(recovered);
        Assert.Equal(BatchExportManifest.CurrentSchemaVersion, recovered!.SchemaVersion);
        Assert.Equal(expectedFingerprint, recovered.OptionsFingerprint);
        Assert.Equal(2, recovered.Entries.Count);
        Assert.Equal(new[] { 1L, 2L }, recovered.Entries.Select(static e => e.PathId).ToArray());

        var compacted = new BatchExportManifest
        {
            SchemaVersion = BatchExportManifest.CurrentSchemaVersion,
            OptionsFingerprint = expectedFingerprint,
            Entries = new List<BatchExportManifestEntry> { entry1, entry2, entry3 }
        };

        using (var journal = new BatchExportManifestJournal(manifestPath, expectedFingerprint))
        {
            journal.Append(entry3);
            Assert.Equal(1, journal.FlushDelta());
            journal.CompactToManifest(compacted);
        }

        Assert.True(File.Exists(manifestPath));
        Assert.False(File.Exists(journalPath));

        BatchExportManifest? loadedCompacted = BatchExportManifest.TryLoadFromFile(manifestPath);
        Assert.NotNull(loadedCompacted);
        Assert.Equal(BatchExportManifest.CurrentSchemaVersion, loadedCompacted!.SchemaVersion);
        Assert.Equal(expectedFingerprint, loadedCompacted.OptionsFingerprint);
        Assert.Equal(new[] { 1L, 2L, 3L }, loadedCompacted.Entries.Select(static e => e.PathId).ToArray());

        BatchExportManifestEntry mismatchedEntry = CreateManifestEntry(42, "stale_fp.png");
        using (var staleJournal = new BatchExportManifestJournal(manifestPath, "fp-different-999", resetExistingJournal: true))
        {
            staleJournal.Append(mismatchedEntry);
            Assert.Equal(1, staleJournal.FlushDelta());
        }

        BatchExportManifest? afterMismatch = BatchExportManifest.TryLoadFromFile(manifestPath);
        Assert.NotNull(afterMismatch);
        Assert.Equal(new[] { 1L, 2L, 3L }, afterMismatch!.Entries.Select(static e => e.PathId).ToArray());
        Assert.DoesNotContain(afterMismatch.Entries, static e => e.PathId == 42L);
    }

    private static BatchExportManifestEntry CreateManifestEntry(long pathId, string outputRelativePath) => new()
    {
        SourceKey = "fixture_source",
        SerializedFileName = FixtureEntry,
        OriginalPath = "fixture.bundle",
        PathId = pathId,
        AssetType = "Texture2D",
        AssetName = "Asset_" + pathId.ToString(CultureInfo.InvariantCulture),
        OutputRelativePath = outputRelativePath,
        Status = BatchEntryStatus.Exported,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(BitConverter.GetBytes(pathId))),
        OutputByteSize = 128
    };

    [Fact]
    public async Task HashingWriteStream_MatchesSha256AcrossAllWritePaths_AndWriteAtomicWithHashCleansTempFile()
    {
        byte[] chunkArray = Encoding.UTF8.GetBytes("array-chunk-");
        byte[] chunkSpan = Encoding.UTF8.GetBytes("span-chunk-");
        const byte singleByte = (byte)'X';
        byte[] chunkAsyncArray = Encoding.UTF8.GetBytes("-async-array-");
        byte[] chunkAsyncMemory = Encoding.UTF8.GetBytes("async-memory");

        using var expectedMs = new MemoryStream();
        expectedMs.Write(chunkArray, 0, chunkArray.Length);
        expectedMs.Write(chunkSpan);
        expectedMs.WriteByte(singleByte);
        expectedMs.Write(chunkAsyncArray, 0, chunkAsyncArray.Length);
        expectedMs.Write(chunkAsyncMemory);
        byte[] expectedBytes = expectedMs.ToArray();
        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(expectedBytes));

        using var targetMs = new MemoryStream();
        await using (var hashing = new HashingWriteStream(targetMs, leaveOpen: true))
        {
            hashing.Write(chunkArray, 0, chunkArray.Length);
            hashing.Write(chunkSpan.AsSpan());
            hashing.WriteByte(singleByte);
            await hashing.WriteAsync(chunkAsyncArray, 0, chunkAsyncArray.Length, CancellationToken.None);
            await hashing.WriteAsync(chunkAsyncMemory.AsMemory(), CancellationToken.None);

            Assert.Equal(expectedBytes.LongLength, hashing.BytesWritten);
            string firstHash = hashing.CompleteHashHex();
            string secondHash = hashing.CompleteHashHex();
            Assert.Equal(expectedHash, firstHash);
            Assert.Equal(firstHash, secondHash);
            Assert.Throws<InvalidOperationException>(() => hashing.WriteByte((byte)'!'));
        }

        Assert.Equal(expectedBytes, targetMs.ToArray());

        using var temp = new TempDir("as-hashing-atomic-");
        string goodPath = Path.Combine(temp.Path, "good.bin");
        var (byteSize, sha256Hex) = HashingWriteStream.WriteAtomicWithHash(
            goodPath,
            stream => stream.Write(expectedBytes));

        Assert.Equal(expectedBytes.LongLength, byteSize);
        Assert.Equal(expectedHash, sha256Hex);
        Assert.Equal(expectedBytes, File.ReadAllBytes(goodPath));

        string failingPath = Path.Combine(temp.Path, "failing.bin");
        Assert.Throws<IOException>(() =>
            HashingWriteStream.WriteAtomicWithHash(
                failingPath,
                stream =>
                {
                    stream.Write(chunkArray, 0, chunkArray.Length);
                    throw new IOException("simulated write failure");
                }));

        Assert.False(File.Exists(failingPath));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp.*"));
    }

    [Fact]
    public void TypeTreeHelper_ReadTypeStringTo_AndDumpAssetToWriter_MatchStringOutputsIdentically()
    {
        using var am = new AssetsManager();
        am.LoadFiles(Fixture60005Bundle);
        SerializedFile sf = Assert.Single(am.assetsFileList);

        AssetStudio.Object[] typedObjects = sf.Objects
            .Where(o => o.serializedType?.m_Type != null)
            .GroupBy(static o => o.type)
            .Select(static g => g.First())
            .Take(10)
            .ToArray();

        Assert.True(typedObjects.Length >= 5);

        foreach (AssetStudio.Object asset in typedObjects)
        {
            TypeTree tree = asset.serializedType!.m_Type!;
            ObjectInfo info = sf.m_Objects.Single(o => o.m_PathID == asset.m_PathID);
            using var source = sf.reader.Clone();
            var objReader = new ObjectReader(source, sf, info);
            string fromString = TypeTreeHelper.ReadTypeString(tree, objReader);
            using var typeWriter = new StringWriter(CultureInfo.InvariantCulture);
            TypeTreeHelper.ReadTypeStringTo(typeWriter, tree, objReader);
            Assert.Equal(fromString, typeWriter.ToString());

            string dumpString = AssetExportHelper.DumpAsset(asset);
            using var dumpWriter = new StringWriter(CultureInfo.InvariantCulture);
            AssetExportHelper.DumpAssetToWriter(asset, dumpWriter);
            Assert.Equal(dumpString, dumpWriter.ToString());
        }
    }

    [Fact]
    public void ImageExtensions_WriteToStream_PngJpegWebp_RoundTripDecodesCleanly()
    {
        const int width = 8;
        const int height = 8;
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var source = new SKBitmap(info);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte r = (byte)(x * 32);
                byte g = (byte)(y * 32);
                byte b = (byte)(200 - x * 20);
                source.SetPixel(x, y, new SKColor(r, g, b, 255));
            }
        }

        using (var pngMs = new MemoryStream())
        {
            source.WriteToStream(pngMs, ImageFormat.Png);
            using var decodedPng = SKBitmap.Decode(pngMs.ToArray());
            Assert.NotNull(decodedPng);
            Assert.Equal(width, decodedPng!.Width);
            Assert.Equal(height, decodedPng.Height);
            AssertPixelsWithinTolerance(source, decodedPng, maxChannelDelta: 0);
        }

        using (var jpegMs = new MemoryStream())
        {
            source.WriteToStream(jpegMs, ImageFormat.Jpeg);
            using var decodedJpeg = SKBitmap.Decode(jpegMs.ToArray());
            Assert.NotNull(decodedJpeg);
            Assert.Equal(width, decodedJpeg!.Width);
            Assert.Equal(height, decodedJpeg.Height);
            AssertPixelsWithinTolerance(source, decodedJpeg, maxChannelDelta: 24);
        }

        using (var webpLosslessMs = new MemoryStream())
        {
            source.WriteToStream(webpLosslessMs, ImageFormat.Webp, webpQuality: 100, webpLossless: true);
            using var decodedWebpLossless = SKBitmap.Decode(webpLosslessMs.ToArray());
            Assert.NotNull(decodedWebpLossless);
            Assert.Equal(width, decodedWebpLossless!.Width);
            Assert.Equal(height, decodedWebpLossless.Height);
            AssertPixelsWithinTolerance(source, decodedWebpLossless, maxChannelDelta: 0);
        }

        using (var webpLossyMs = new MemoryStream())
        {
            source.WriteToStream(webpLossyMs, ImageFormat.Webp, webpQuality: 95, webpLossless: false);
            using var decodedWebpLossy = SKBitmap.Decode(webpLossyMs.ToArray());
            Assert.NotNull(decodedWebpLossy);
            Assert.Equal(width, decodedWebpLossy!.Width);
            Assert.Equal(height, decodedWebpLossy.Height);
            AssertPixelsWithinTolerance(source, decodedWebpLossy, maxChannelDelta: 24);
        }
    }

    private static void AssertPixelsWithinTolerance(SKBitmap expected, SKBitmap actual, int maxChannelDelta)
    {
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                SKColor e = expected.GetPixel(x, y);
                SKColor a = actual.GetPixel(x, y);
                Assert.True(
                    Math.Abs(e.Red - a.Red) <= maxChannelDelta
                    && Math.Abs(e.Green - a.Green) <= maxChannelDelta
                    && Math.Abs(e.Blue - a.Blue) <= maxChannelDelta
                    && Math.Abs(e.Alpha - a.Alpha) <= maxChannelDelta,
                    $"Pixel ({x},{y}) mismatch: expected {e}, actual {a}, maxDelta={maxChannelDelta}.");
            }
        }
    }

    [Fact]
    public void UsdzPackageWriter_SinglePassStreaming_PassesValidatorAndMatchesReferenceCrc32()
    {
        using var temp = new TempDir("as-usdz-streaming-");
        SyntheticImported scene = BuildMinimalTexturedScene();
        string usdzPath = Path.Combine(temp.Path, "sample_scene.usdz");

        UsdWriteStatistics stats = UsdzPackageWriter.ExportFile(
            scene,
            usdzPath,
            new UsdExportOptions
            {
                IncludeMaterials = true,
                EmbedTexturesInUsdz = true
            });

        Assert.Single(stats.WrittenTextureFiles);
        UsdValidationResult validation = UsdFormatValidator.ValidateUsdzFile(usdzPath);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.True(validation.IsUsdzPackage);
        Assert.True(validation.AllEntriesUncompressed);
        Assert.True(validation.AllEntries64ByteAligned);
        Assert.EndsWith(".usda", validation.FirstEntryName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, validation.EntryCount);
        Assert.Equal(1, validation.TextureEntryCount);

        byte[] archiveBytes = File.ReadAllBytes(usdzPath);
        foreach (UsdzEntryValidationInfo entry in validation.Entries)
        {
            Assert.Equal(0, entry.CompressionMethod);
            Assert.True(entry.Is64ByteAligned);
            Assert.Equal(0L, entry.DataPayloadOffset % 64L);
            Assert.True(entry.Crc32Valid);

            uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(
                archiveBytes.AsSpan(checked((int)entry.LocalHeaderOffset + 14), 4));
            ReadOnlySpan<byte> payload = archiveBytes.AsSpan(
                checked((int)entry.DataPayloadOffset),
                checked((int)entry.UncompressedSize));
            uint slicingCrc = ~UsdzPackageWriter.UpdateCrc32(0xFFFFFFFFu, payload);
            uint referenceCrc = ComputeReferenceCrc32(payload);
            Assert.Equal(referenceCrc, slicingCrc);
            Assert.Equal(referenceCrc, storedCrc);
        }
    }

    private static uint ComputeReferenceCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0u ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    [Fact]
    public void FbxFormatValidator_StreamingValidator_AcceptsValidAndRejectsTruncatedAndNanArrays()
    {
        using var temp = new TempDir("as-fbx-validator-");
        SyntheticImported scene = BuildMinimalTexturedScene();
        string validFbxPath = Path.Combine(temp.Path, "valid_scene.fbx");

        var exporter = new FbxSharpieExporter(
            Path.GetFileName(validFbxPath),
            scaleFactor: 1f,
            versionIndex: 4,
            isAscii: false,
            is60Fps: false,
            exportSkins: true,
            exportAnimations: false,
            exportBlendShape: true,
            castToBone: false,
            boneSize: 10f,
            exportMeshes: true,
            writeExportReport: false,
            axisMetadata: null,
            deterministicTimestamps: true,
            useRelativeTexturePaths: true);
        exporter.Export(scene, validFbxPath);

        FbxValidationResult validResult = FbxFormatValidator.ValidateFile(validFbxPath);
        Assert.True(validResult.IsValid, string.Join("; ", validResult.Errors));
        Assert.True(validResult.IsBinary);
        Assert.Equal(1, validResult.GeometryCount);

        byte[] validBytes = File.ReadAllBytes(validFbxPath);
        string truncatedPath = Path.Combine(temp.Path, "truncated_scene.fbx");
        File.WriteAllBytes(truncatedPath, validBytes.AsSpan(0, (int)(validBytes.Length * 0.6)).ToArray());

        FbxValidationResult truncatedResult = FbxFormatValidator.ValidateFile(truncatedPath);
        Assert.False(truncatedResult.IsValid);
        Assert.NotEmpty(truncatedResult.Errors);

        FbxDocument doc = FbxIO.ReadBinary(validFbxPath);
        FbxNode objectsNode = doc.Nodes.Single(n => n != null && n.Identifier?.Value == "Objects");
        FbxNode geometryNode = objectsNode.Nodes.Single(n => n != null && n.Identifier?.Value == "Geometry");
        FbxNode verticesNode = geometryNode.Nodes.Single(n => n != null && n.Identifier?.Value == "Vertices");
        var vertexTokens = Assert.IsType<DoubleArrayToken>(verticesNode.Properties[0]);
        vertexTokens.Values[0] = double.NaN;

        string nanPath = Path.Combine(temp.Path, "nan_vertices_scene.fbx");
        AutodeskBinaryWriter.Write(doc, nanPath);

        FbxValidationResult nanResult = FbxFormatValidator.ValidateFile(nanPath);
        Assert.False(nanResult.IsValid);
        Assert.Contains(nanResult.Errors, e => e.Contains("non-finite", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SerializedFileObjectPatcher_PatchMultipleObjectsFile_HandlesGrowShrinkSameSizeAndRejectsDuplicates()
    {
        using var temp = new TempDir("as-multi-patch-");
        string cabPath = ExtractFirstSerializedEntry(Fixture60005Bundle, temp.Path);

        var patches = new List<SerializedFileMultiObjectPatchItem>();
        var expectedGameObjectNames = new Dictionary<long, string>();
        var expectedTextBytes = new Dictionary<long, byte[]>();
        int growCount = 0;
        int shrinkCount = 0;
        int sameSizeCount = 0;

        using (var am = new AssetsManager())
        {
            am.LoadFiles(cabPath);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            Assert.True(sf.m_Objects.Count >= 12);

            foreach (GameObject go in sf.Objects.OfType<GameObject>())
            {
                if (patches.Count >= 12)
                {
                    break;
                }

                ObjectInfo info = sf.ObjectInfoDic[go.m_PathID];
                sf.reader.Position = info.byteStart;
                byte[] originalBytes = sf.reader.ReadBytes(checked((int)info.byteSize));
                string newName;

                if (growCount < 4)
                {
                    newName = go.m_Name + "_grown_payload_" + new string('G', 24);
                    growCount++;
                }
                else if (shrinkCount < 2 && go.m_Name.Length >= 5)
                {
                    newName = "s";
                    shrinkCount++;
                }
                else
                {
                    int targetLen = Math.Max(1, Encoding.UTF8.GetByteCount(go.m_Name));
                    newName = new string('M', targetLen);
                    sameSizeCount++;
                }

                byte[] patchedGoBytes = RewriteGameObjectName60005(originalBytes, go.m_Name, newName);
                expectedGameObjectNames[go.m_PathID] = newName;
                patches.Add(new SerializedFileMultiObjectPatchItem(
                    go.m_PathID,
                    ClassIDType.GameObject,
                    () => new MemoryStream(patchedGoBytes, writable: false)));
            }

            foreach (TextAsset textAsset in sf.Objects.OfType<TextAsset>())
            {
                if (patches.Count >= 12)
                {
                    break;
                }

                ObjectInfo info = sf.ObjectInfoDic[textAsset.m_PathID];
                sf.reader.Position = info.byteStart;
                byte[] originalBytes = sf.reader.ReadBytes(checked((int)info.byteSize));

                if (shrinkCount < 2 && textAsset.m_Script.Length > 4)
                {
                    byte[] shrunkScript = Encoding.UTF8.GetBytes("ok");
                    byte[] rewrittenBytes = BuildTextAssetBytes60005(textAsset.m_Name, shrunkScript);
                    expectedTextBytes[textAsset.m_PathID] = shrunkScript;
                    shrinkCount++;
                    patches.Add(new SerializedFileMultiObjectPatchItem(
                        textAsset.m_PathID,
                        ClassIDType.TextAsset,
                        () => new MemoryStream(rewrittenBytes, writable: false)));
                }
                else
                {
                    byte[] grownScript = Encoding.UTF8.GetBytes("MultiPatchText_" + new string('T', 64));
                    byte[] rewrittenBytes = BuildTextAssetBytes60005(textAsset.m_Name, grownScript);
                    expectedTextBytes[textAsset.m_PathID] = grownScript;
                    growCount++;
                    patches.Add(new SerializedFileMultiObjectPatchItem(
                        textAsset.m_PathID,
                        ClassIDType.TextAsset,
                        () => new MemoryStream(rewrittenBytes, writable: false)));
                }
            }

            var usedIds = new HashSet<long>(patches.Select(static p => p.PathId));
            foreach (ObjectInfo info in sf.m_Objects)
            {
                if (patches.Count >= 12)
                {
                    break;
                }

                if (!usedIds.Add(info.m_PathID))
                {
                    continue;
                }

                sf.reader.Position = info.byteStart;
                byte[] rawCopy = sf.reader.ReadBytes(checked((int)info.byteSize));
                sameSizeCount++;
                patches.Add(new SerializedFileMultiObjectPatchItem(
                    info.m_PathID,
                    (ClassIDType)info.classID,
                    () => new MemoryStream(rawCopy, writable: false)));
            }
        }

        Assert.True(patches.Count >= 10);
        Assert.True(growCount >= 1);
        Assert.True(shrinkCount >= 1);
        Assert.True(sameSizeCount >= 1);

        string duplicateOutPath = Path.Combine(temp.Path, "duplicate_should_fail.cab");
        Assert.Throws<ArgumentException>(() =>
            SerializedFileObjectPatcher.PatchMultipleObjectsFile(
                cabPath,
                duplicateOutPath,
                new[] { patches[0], patches[0] }));

        string patchedPath = Path.Combine(temp.Path, "patched_multi.cab");
        SerializedFileMultiObjectPatchResult result = SerializedFileObjectPatcher.PatchMultipleObjectsFile(
            cabPath,
            patchedPath,
            patches);

        Assert.Equal(patches.Count, result.EditedObjectCount);
        Assert.Equal(result.VerifiedObjectCount, result.VerifiedUnaffectedObjectCount + result.EditedObjectCount);
        Assert.Equal(BatchExportManifest.ComputeFileSha256(patchedPath), result.OutputFileSha256);

        var editedIds = new HashSet<long>(patches.Select(static p => p.PathId));
        UnaffectedObjectsVerificationResult unaffected =
            SerializedFileObjectPatcher.VerifyUnaffectedObjectsIdentical(cabPath, patchedPath, editedIds);
        Assert.True(unaffected.Passed, unaffected.FailureReason);
        Assert.Equal(patches.Count, unaffected.EditedObjectCount);

        using var verifyAm = new AssetsManager();
        verifyAm.LoadFiles(patchedPath);
        SerializedFile verifySf = Assert.Single(verifyAm.assetsFileList);

        foreach ((long pathId, string expectedName) in expectedGameObjectNames)
        {
            Assert.Equal(expectedName, verifySf.Objects.OfType<GameObject>().Single(g => g.m_PathID == pathId).m_Name);
        }

        foreach ((long pathId, byte[] expectedScript) in expectedTextBytes)
        {
            Assert.Equal(expectedScript, verifySf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == pathId).m_Script);
        }
    }

    private static string ExtractFirstSerializedEntry(string bundlePath, string outputDir)
    {
        using var fs = File.OpenRead(bundlePath);
        using var reader = new FileReader(bundlePath, fs);
        var bundle = new BundleFile(reader);
        StreamFile cab = bundle.fileList.First(f =>
            !f.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
            && !f.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase));

        string outPath = Path.Combine(outputDir, Path.GetFileName(cab.path));
        cab.stream.Position = 0;
        using var outFs = File.Create(outPath);
        cab.stream.CopyTo(outFs);
        return outPath;
    }

    private static byte[] BuildTextAssetBytes60005(string name, byte[] script)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        int namePad = (4 - (nameBytes.Length & 3)) & 3;
        int scriptPad = (4 - (script.Length & 3)) & 3;
        byte[] result = new byte[4 + nameBytes.Length + namePad + 4 + script.Length + scriptPad];
        int offset = 0;
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offset, 4), nameBytes.Length);
        offset += 4;
        nameBytes.CopyTo(result.AsSpan(offset));
        offset += nameBytes.Length + namePad;
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offset, 4), script.Length);
        offset += 4;
        script.CopyTo(result.AsSpan(offset));
        return result;
    }

    private static byte[] RewriteGameObjectName60005(byte[] originalBytes, string oldName, string newName)
    {
        int componentCount = BinaryPrimitives.ReadInt32LittleEndian(originalBytes.AsSpan(0, 4));
        int nameOffset = 4 + componentCount * 12 + 4;
        int oldLen = BinaryPrimitives.ReadInt32LittleEndian(originalBytes.AsSpan(nameOffset, 4));
        byte[] oldUtf8 = Encoding.UTF8.GetBytes(oldName);
        Assert.Equal(oldUtf8.Length, oldLen);

        int oldAlignedLen = (oldLen + 3) & ~3;
        int tailStart = nameOffset + 4 + oldAlignedLen;
        int tailLength = originalBytes.Length - tailStart;

        byte[] newUtf8 = Encoding.UTF8.GetBytes(newName);
        int newAlignedLen = (newUtf8.Length + 3) & ~3;

        byte[] result = new byte[nameOffset + 4 + newAlignedLen + tailLength];
        originalBytes.AsSpan(0, nameOffset).CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(nameOffset, 4), newUtf8.Length);
        newUtf8.CopyTo(result.AsSpan(nameOffset + 4));
        originalBytes.AsSpan(tailStart, tailLength).CopyTo(result.AsSpan(nameOffset + 4 + newAlignedLen));
        return result;
    }

    [Fact]
    public void BatchAssetEditor_ChainsDisjointSamePathIdEdits_AndPreservesUntouchedStandaloneAndBundleObjects()
    {
        using var temp = new TempDir("as-batch-chaining-");

        long textPathId;
        long matPathId;
        long mbPathId;
        long texPathId;
        Dictionary<long, byte[]> originalBundleRaw = ReadAllRawObjects(Fixture60005Bundle);
        var untouchedTexturePixels = new Dictionary<long, byte[]>();

        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005Bundle);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
            mbPathId = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == 2257676177298787208L).m_PathID;
            var textures = sf.Objects.OfType<Texture2D>().ToArray();
            texPathId = textures[0].m_PathID;
            for (int i = 1; i < textures.Length; i++)
            {
                untouchedTexturePixels[textures[i].m_PathID] = textures[i].image_data.GetData();
            }
        }

        byte[] newText = Encoding.UTF8.GetBytes("Chained bundle text payload");
        var matOp1 = new BatchMaterialEdit(
            FixtureEntry,
            matPathId,
            new MaterialEditSpec
            {
                Colors = new Dictionary<string, UnityColor> { ["_Color"] = new UnityColor(0.1f, 0.7f, 0.3f, 1.0f) },
                CustomRenderQueue = 2811
            });
        var matOp2 = new BatchMaterialEdit(
            FixtureEntry,
            matPathId,
            new MaterialEditSpec
            {
                Floats = new Dictionary<string, float> { ["_Metallic"] = 0.42f }
            });
        var mbOp1 = new BatchMonoBehaviourEdit(
            FixtureEntry,
            mbPathId,
            new[] { new MonoBehaviourFieldPatch("intValue", "9191") });
        var mbOp2 = new BatchMonoBehaviourEdit(
            FixtureEntry,
            mbPathId,
            new[] { new MonoBehaviourFieldPatch("text", "chained_mb_text") });
        var texSpec = Texture2DReplacementSpec.FromRgba32(
            4,
            4,
            CreateSolidRgbaPixels(4, 4, 240, 120, 45, 255),
            generateMipmaps: false,
            writeToStreamedResS: true);

        string outBundle = Path.Combine(temp.Path, "chained_out.bundle");
        BatchEditResult bundleResult = BatchAssetEditor.WriteBundleBatchEditedCopy(
            Fixture60005Bundle,
            new BatchEditOperation[]
            {
                new BatchTextAssetEdit(FixtureEntry, textPathId, newText),
                matOp1,
                matOp2,
                mbOp1,
                mbOp2,
                new BatchTexture2DEdit(FixtureEntry, texPathId, texSpec)
            },
            outBundle,
            UnityFsCompressionMode.Lz4HC);

        Assert.Equal(6, bundleResult.AppliedOperationCount);

        var editedBundleIds = new HashSet<long> { textPathId, matPathId, mbPathId, texPathId };
        Dictionary<long, byte[]> editedBundleRaw = ReadAllRawObjects(outBundle);
        using (var verifyBundleAm = new AssetsManager())
        {
            verifyBundleAm.LoadFiles(outBundle);
            SerializedFile sf = Assert.Single(verifyBundleAm.assetsFileList);

            Assert.Equal(newText, sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);

            Material mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
            Assert.Equal(2811, mat.m_CustomRenderQueue);
            Assert.Equal(new UnityColor(0.1f, 0.7f, 0.3f, 1.0f), mat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Color").Value);
            Assert.Equal(0.42f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);

            OrderedDictionary mbTree = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == mbPathId).ToType()!;
            Assert.Equal(9191, Convert.ToInt32(mbTree["intValue"], CultureInfo.InvariantCulture));
            Assert.Equal("chained_mb_text", mbTree["text"]);

            Assert.Equal(texSpec.ImageData, sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId).image_data.GetData());

            foreach ((long pathId, byte[] origBytes) in originalBundleRaw)
            {
                if (!editedBundleIds.Contains(pathId))
                {
                    if (untouchedTexturePixels.TryGetValue(pathId, out byte[]? expectedPixels))
                    {
                        Texture2D untouchedTex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == pathId);
                        Assert.Equal(expectedPixels, untouchedTex.image_data.GetData());
                        continue;
                    }
                    Assert.Equal(origBytes, editedBundleRaw[pathId]);
                }
            }
        }

        long standaloneTexId;
        long? standaloneMatId;
        Dictionary<long, byte[]> originalStandaloneRaw = ReadAllRawObjects(Fixture60005PlayerAssets);
        using (var origStandalone = new AssetsManager())
        {
            origStandalone.LoadFiles(Fixture60005PlayerAssets);
            SerializedFile sf = Assert.Single(origStandalone.assetsFileList);
            standaloneTexId = sf.Objects.OfType<Texture2D>().First().m_PathID;
            standaloneMatId = sf.Objects.OfType<Material>().FirstOrDefault()?.m_PathID;
        }

        var standaloneOps = new List<BatchEditOperation>
        {
            new BatchTexture2DEdit(null, standaloneTexId, texSpec)
        };
        var editedStandaloneIds = new HashSet<long> { standaloneTexId };
        if (standaloneMatId.HasValue)
        {
            standaloneOps.Add(new BatchMaterialEdit(
                null,
                standaloneMatId.Value,
                new MaterialEditSpec { CustomRenderQueue = 2929 }));
            editedStandaloneIds.Add(standaloneMatId.Value);
        }

        string standaloneOutDir = Path.Combine(temp.Path, "standalone_out");
        Directory.CreateDirectory(standaloneOutDir);
        string standaloneOut = Path.Combine(standaloneOutDir, "sharedassets0.assets");
        BatchEditResult standaloneResult = BatchAssetEditor.WriteStandaloneBatchEditedCopy(
            Fixture60005PlayerAssets,
            standaloneOps,
            standaloneOut);

        Assert.Equal(standaloneOps.Count, standaloneResult.AppliedOperationCount);
        UnaffectedObjectsVerificationResult standaloneUnaffected =
            SerializedFileObjectPatcher.VerifyUnaffectedObjectsIdentical(
                Fixture60005PlayerAssets,
                standaloneOut,
                editedStandaloneIds);
        Assert.True(standaloneUnaffected.Passed, standaloneUnaffected.FailureReason);

        using var verifyStandalone = new AssetsManager();
        verifyStandalone.LoadFiles(standaloneOut);
        SerializedFile verifyStandaloneSf = Assert.Single(verifyStandalone.assetsFileList);
        Assert.Equal(texSpec.ImageData, verifyStandaloneSf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == standaloneTexId).image_data.GetData());
        if (standaloneMatId.HasValue)
        {
            Assert.Equal(2929, verifyStandaloneSf.Objects.OfType<Material>().Single(m => m.m_PathID == standaloneMatId.Value).m_CustomRenderQueue);
        }
        Assert.Equal(originalStandaloneRaw.Count, verifyStandaloneSf.m_Objects.Count);
    }

    [Fact]
    public void ModBatchQueueService_CorruptCatalogFailure_ExcludesBundleFromResultsAndModPackage()
    {
        using var temp = new TempDir("as-queue-corrupt-catalog-");
        string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "SampleGame")).FullName;
        string goodBundle = Path.Combine(gameRoot, "Data", "sibling_good.bundle");
        string failingBundle = Path.Combine(gameRoot, "Data", "corrupt_target.bundle");
        Directory.CreateDirectory(Path.GetDirectoryName(goodBundle)!);
        File.Copy(Fixture60005Bundle, goodBundle);
        File.Copy(Fixture60005Bundle, failingBundle);

        string corruptCatalogPath = Path.Combine(gameRoot, "Data", "corrupt_catalog.json");
        File.WriteAllText(corruptCatalogPath, "{ invalid json payload", new UTF8Encoding(false));

        long textPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005Bundle);
            textPathId = Assert.Single(am.assetsFileList).Objects.OfType<TextAsset>().First().m_PathID;
        }

        var queue = new ModBatchQueueService();
        ModBatchQueuedItem goodItem = queue.Enqueue(ModBatchQueuedItem.Create(
            goodBundle,
            FixtureEntry,
            "TextAsset",
            "good_text",
            textPathId,
            "good edit",
            new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("good payload")),
            projectRoot: gameRoot));

        ModBatchQueuedItem failingItem = queue.Enqueue(ModBatchQueuedItem.Create(
            failingBundle,
            FixtureEntry,
            "TextAsset",
            "failing_text",
            textPathId,
            "failing edit",
            new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("failing payload")),
            projectRoot: gameRoot,
            catalogPath: corruptCatalogPath));

        string outRoot = Path.Combine(temp.Path, "queue_out");
        string packagePath = Path.Combine(outRoot, "partial.asmod");
        var metadata = new ModPatchMetadata("sample.partial.mod", "Sample Partial Mod", "1.0.0", Author: "Tester");

        ModBatchQueueExecutionResult result = queue.ExecuteQueue(
            outRoot,
            compression: UnityFsCompressionMode.Lz4HC,
            clearQueueOnSuccess: true,
            alsoBuildModPackage: true,
            gameRootForModPackage: gameRoot,
            modPackageMetadata: metadata,
            modPackageOutputPath: packagePath);

        Assert.Equal(1, result.TotalFilesRepacked);
        Assert.Equal(1, result.TotalOperationsApplied);
        ModBatchQueueExecutionFileResult succeededFile = Assert.Single(result.Files);
        Assert.Equal(Path.GetFullPath(goodBundle), succeededFile.SourceFilePath);

        ModBatchQueueGroupFailure failure = Assert.Single(result.FailedFiles);
        Assert.Contains(failingItem.Id, failure.ItemIds);

        ModBatchQueuedItem[] remaining = queue.GetSnapshot().ToArray();
        Assert.Single(remaining);
        Assert.Equal(failingItem.Id, remaining[0].Id);
        Assert.DoesNotContain(remaining, r => r.Id == goodItem.Id);

        Assert.NotNull(result.CreatedModPackagePath);
        Assert.True(File.Exists(result.CreatedModPackagePath!));
        AssertPackageContainsOnlyExpectedBundle(result.CreatedModPackagePath!, "sibling_good.bundle", "corrupt_target.bundle");
    }

    [Fact]
    public void ModBatchQueueService_DuplicateCatalogBundleBasename_ExcludesFailedBundlesFromResultsAndModPackage()
    {
        using var temp = new TempDir("as-queue-dup-catalog-");
        string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "SampleGame")).FullName;
        string goodBundle = Path.Combine(gameRoot, "Data", "sibling_good.bundle");
        string dupBundleA = Path.Combine(gameRoot, "Data", "DirA", "shared_name.bundle");
        string dupBundleB = Path.Combine(gameRoot, "Data", "DirB", "shared_name.bundle");
        Directory.CreateDirectory(Path.GetDirectoryName(goodBundle)!);
        Directory.CreateDirectory(Path.GetDirectoryName(dupBundleA)!);
        Directory.CreateDirectory(Path.GetDirectoryName(dupBundleB)!);
        File.Copy(Fixture60005Bundle, goodBundle);
        File.Copy(Fixture60005Bundle, dupBundleA);
        File.Copy(Fixture60005Bundle, dupBundleB);

        string catalogPath = Path.Combine(gameRoot, "Data", "catalog.json");
        File.WriteAllText(catalogPath, BuildCatalogJsonForTest(("shared_name.bundle", "cab_shared", 111u, 222L)), new UTF8Encoding(false));

        long textPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005Bundle);
            textPathId = Assert.Single(am.assetsFileList).Objects.OfType<TextAsset>().First().m_PathID;
        }

        var queue = new ModBatchQueueService();
        queue.Enqueue(ModBatchQueuedItem.Create(
            goodBundle,
            FixtureEntry,
            "TextAsset",
            "good_text",
            textPathId,
            "good edit",
            new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("good payload")),
            projectRoot: gameRoot));

        ModBatchQueuedItem dupItemA = queue.Enqueue(ModBatchQueuedItem.Create(
            dupBundleA,
            FixtureEntry,
            "TextAsset",
            "dup_a",
            textPathId,
            "dup edit a",
            new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("dup payload a")),
            projectRoot: gameRoot,
            catalogPath: catalogPath));

        ModBatchQueuedItem dupItemB = queue.Enqueue(ModBatchQueuedItem.Create(
            dupBundleB,
            FixtureEntry,
            "TextAsset",
            "dup_b",
            textPathId,
            "dup edit b",
            new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("dup payload b")),
            projectRoot: gameRoot,
            catalogPath: catalogPath));

        string outRoot = Path.Combine(temp.Path, "dup_queue_out");
        string packagePath = Path.Combine(outRoot, "dup_partial.asmod");
        var metadata = new ModPatchMetadata("sample.dup.mod", "Sample Dup Mod", "1.0.0", Author: "Tester");

        ModBatchQueueExecutionResult result = queue.ExecuteQueue(
            outRoot,
            compression: UnityFsCompressionMode.Lz4HC,
            clearQueueOnSuccess: true,
            alsoBuildModPackage: true,
            gameRootForModPackage: gameRoot,
            modPackageMetadata: metadata,
            modPackageOutputPath: packagePath);

        Assert.Equal(1, result.TotalFilesRepacked);
        Assert.Equal(1, result.TotalOperationsApplied);
        Assert.Equal(Path.GetFullPath(goodBundle), Assert.Single(result.Files).SourceFilePath);
        Assert.Equal(2, result.FailedFiles.Count);

        var remainingIds = queue.GetSnapshot().Select(static x => x.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(2, remainingIds.Count);
        Assert.Contains(dupItemA.Id, remainingIds);
        Assert.Contains(dupItemB.Id, remainingIds);

        Assert.NotNull(result.CreatedModPackagePath);
        Assert.True(File.Exists(result.CreatedModPackagePath!));
        AssertPackageContainsOnlyExpectedBundle(result.CreatedModPackagePath!, "sibling_good.bundle", "shared_name.bundle");
    }

    private static void AssertPackageContainsOnlyExpectedBundle(string packagePath, string expectedName, string excludedName)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        var manifestText = new StringBuilder();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            manifestText.AppendLine(entry.FullName);
            if (entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                manifestText.AppendLine(reader.ReadToEnd());
            }
        }

        string combined = manifestText.ToString();
        Assert.Contains(expectedName, combined, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(excludedName, combined, StringComparison.OrdinalIgnoreCase);
    }

    private static SyntheticImported BuildMinimalTexturedScene()
    {
        var root = new ImportedFrame
        {
            Name = "SceneRoot",
            LocalPosition = Vector3.Zero,
            LocalRotation = Vector3.Zero,
            LocalScale = Vector3.One
        };
        var meshFrame = new ImportedFrame
        {
            Name = "Prop",
            LocalPosition = Vector3.Zero,
            LocalRotation = Vector3.Zero,
            LocalScale = Vector3.One
        };
        root.AddChild(meshFrame);

        var mesh = new ImportedMesh
        {
            Path = meshFrame.Path,
            SourceMeshName = "PropMesh",
            GeometryKey = "prop_geo",
            TargetFrame = meshFrame,
            hasNormal = true,
            hasUV = new[] { true, false, false, false, false, false, false, false },
            VertexList = new List<ImportedVertex>
            {
                new()
                {
                    Vertex = new Vector3(0f, 0f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    UV = new[] { new[] { 0f, 0f } }
                },
                new()
                {
                    Vertex = new Vector3(1f, 0f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    UV = new[] { new[] { 1f, 0f } }
                },
                new()
                {
                    Vertex = new Vector3(0.5f, 1f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    UV = new[] { new[] { 0.5f, 1f } }
                }
            },
            SubmeshList = new List<ImportedSubmesh>
            {
                new()
                {
                    Material = "PropMat",
                    FaceList = new List<ImportedFace>
                    {
                        new() { VertexIndices = new[] { 0, 1, 2 } }
                    }
                }
            }
        };

        var mat = new ImportedMaterial
        {
            Name = "PropMat",
            Diffuse = new UnityColor(0.8f, 0.7f, 0.6f, 1f),
            Metallic = 0.2f,
            Roughness = 0.5f,
            Textures = new List<ImportedMaterialTexture>
            {
                new() { Name = "PropAlbedo.png", Dest = 0, Scale = new Vector2(1f, 1f) }
            }
        };

        return new SyntheticImported
        {
            RootFrame = root,
            MeshList = new List<ImportedMesh> { mesh },
            MaterialList = new List<ImportedMaterial> { mat },
            TextureList = new List<ImportedTexture>
            {
                new(CreateTinyPngBytes(180, 120, 60, 255), "PropAlbedo.png")
            }
        };
    }

    private static byte[] CreateTinyPngBytes(byte r, byte g, byte b, byte a)
    {
        using var bmp = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(new SKColor(r, g, b, a));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] CreateSolidRgbaPixels(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i + 0] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }
        return data;
    }

    private static Dictionary<long, byte[]> ReadAllRawObjects(string path)
    {
        using var am = new AssetsManager();
        am.LoadFiles(path);
        SerializedFile sf = Assert.Single(am.assetsFileList);
        var result = new Dictionary<long, byte[]>(sf.m_Objects.Count);
        foreach (ObjectInfo info in sf.m_Objects)
        {
            sf.reader.Position = info.byteStart;
            result[info.m_PathID] = sf.reader.ReadBytes(checked((int)info.byteSize));
        }
        return result;
    }

    private static string BuildCatalogJsonForTest(params (string fileName, string bundleName, uint crc, long size)[] bundles)
    {
        using var entryMs = new MemoryStream();
        using var extraMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(bundles.Length);
            for (int i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                int dataIdx = (int)extraMs.Position;
                string optionsJson = JsonSerializer.Serialize(new
                {
                    m_Hash = "0123456789abcdef0123456789abcdef",
                    m_Crc = b.crc,
                    m_Timeout = 0,
                    m_ChunkedTransfer = false,
                    m_RedirectLimit = -1,
                    m_RetryCount = 0,
                    m_BundleName = b.bundleName,
                    m_AssetLoadMode = 0,
                    m_BundleSize = b.size,
                    m_UseCrcForCachedBundles = true,
                    m_UseUWRForLocalBundles = false,
                    m_ClearOtherCachedVersionsWhenLoaded = false
                });
                xbw.Write((byte)7);
                byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                byte[] jsonBytes = Encoding.Unicode.GetBytes(optionsJson);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);
                xbw.Flush();

                ebw.Write(i);
                ebw.Write(0);
                ebw.Write(-1);
                ebw.Write(0);
                ebw.Write(dataIdx);
                ebw.Write(0);
                ebw.Write(0);
            }
        }

        var root = new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[] { "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider" },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = bundles.Select(b => $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}").ToArray(),
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(new byte[] { 0, 0, 0, 0 }),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray()),
            m_resourceTypes = new[] { new { m_AssemblyName = "Unity.ResourceManager", m_ClassName = "UnityEngine.ResourceManagement.ResourceProviders.IAssetBundleResource" } }
        };
        return JsonSerializer.Serialize(root);
    }
}
