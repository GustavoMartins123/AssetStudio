#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.BatchExport;
using AssetStudio.Caching;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using AssetStudio.Storage;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MultilevelCacheAndStorageTests
{
    private const long SmallPayloadBytes = 1024L;
    private const ulong IndexSidecarMagic = 0x3130305844495341UL;
    private const int GraphSidecarHeaderLength = 120;
    private const int IndexSidecarHeaderLength = 112;

    [Fact]
    public void CacheCoordinatorRegistry_AggregatesAllEighteenCategoriesAndAllMetrics_WithWeakPruning()
    {
        var registry = new CacheCoordinatorRegistry();
        CacheCategory[] categories = Enum.GetValues<CacheCategory>();
        Assert.Equal(18, categories.Length);

        for (int i = 0; i < categories.Length; i++)
        {
            CacheCategory cat = categories[i];
            string project = i % 2 == 0 ? "proj-alpha" : "proj-beta";

            registry.RecordHit(cat, project, savedMs: 2.5);
            registry.RecordHit(cat, project, savedMs: 1.5);
            registry.RecordMiss(cat, project);
            registry.RecordEviction(cat, project, reclaimedBytes: 64);
            registry.RecordResidentBytesDelta(cat, project, deltaBytes: 256);
            registry.RecordPersistedBytesDelta(cat, project, deltaBytes: 512);
            registry.RecordReclaimedBytes(cat, project, bytes: 36);
            registry.RecordRebuild(cat, project, rebuildMs: 5.0);
            registry.RecordInvalidEntry(cat, project, count: 1);
        }

        using var liveParticipant = new StubCacheParticipant(
            name: "stub-mesh-participant",
            category: CacheCategory.Mesh,
            tier: CacheStorageTier.Memory,
            metrics: new CacheMetricsSnapshot(
                Hits: 3,
                Misses: 1,
                Evictions: 2,
                ResidentBytes: 1000,
                PersistedBytes: 2000,
                ReclaimedBytes: 500,
                EstimatedTimeSavedMs: 10.0,
                TotalRebuildTimeMs: 4.0,
                InvalidEntries: 2),
            projectMetrics: new Dictionary<string, CacheProjectMetricsSnapshot>(StringComparer.Ordinal)
            {
                ["proj-alpha"] = new CacheProjectMetricsSnapshot(
                    ProjectKey: "proj-alpha",
                    Hits: 3,
                    Misses: 1,
                    Evictions: 2,
                    ResidentBytes: 1000,
                    PersistedBytes: 2000,
                    ReclaimedBytes: 500,
                    EstimatedTimeSavedMs: 10.0,
                    TotalRebuildTimeMs: 4.0,
                    InvalidEntries: 2)
            });

        using (IDisposable regHandle = registry.Register(liveParticipant))
        {
            Assert.Equal(1, registry.LiveParticipantCount);

            GlobalCacheTelemetrySnapshot snapshot = registry.CaptureGlobalSnapshot();
            Assert.Equal(18, snapshot.ByCategory.Count);
            foreach (CacheCategory cat in categories)
            {
                Assert.True(snapshot.ByCategory.ContainsKey(cat));
            }

            long expectedHits = 18 * 2 + 3;
            long expectedMisses = 18 + 1;
            Assert.Equal(expectedHits, snapshot.Hits);
            Assert.Equal(expectedMisses, snapshot.Misses);
            Assert.Equal((double)expectedHits / (expectedHits + expectedMisses), snapshot.HitRatio, precision: 6);
            Assert.Equal(18 + 2, snapshot.Evictions);
            Assert.Equal(18 * 256 + 1000, snapshot.ResidentBytes);
            Assert.Equal(18 * 512 + 2000, snapshot.PersistedBytes);
            Assert.Equal(18 * (64 + 36) + 500, snapshot.ReclaimedBytes);
            Assert.Equal(18 * 4.0 + 10.0, snapshot.EstimatedTimeSavedMs, precision: 6);
            Assert.Equal(18 * 5.0 + 4.0, snapshot.TotalRebuildTimeMs, precision: 6);
            Assert.Equal(18 + 2, snapshot.InvalidEntries);

            Assert.Equal(2, snapshot.ByProject.Count);
            CacheProjectMetricsSnapshot alpha = snapshot.ByProject["proj-alpha"];
            Assert.Equal(9 * 2 + 3, alpha.Hits);
            Assert.Equal(9 + 1, alpha.Misses);
            Assert.Equal(9 + 2, alpha.Evictions);
            Assert.Equal(9 * 256 + 1000, alpha.ResidentBytes);
            Assert.Equal(9 * 512 + 2000, alpha.PersistedBytes);
            Assert.Equal(9 * 100 + 500, alpha.ReclaimedBytes);
            Assert.Equal(9 * 4.0 + 10.0, alpha.EstimatedTimeSavedMs, precision: 6);
            Assert.Equal(9 * 5.0 + 4.0, alpha.TotalRebuildTimeMs, precision: 6);
            Assert.Equal(9 + 2, alpha.InvalidEntries);

            CacheProjectMetricsSnapshot beta = snapshot.ByProject["proj-beta"];
            Assert.Equal(9 * 2, beta.Hits);
            Assert.Equal(9, beta.Misses);
            Assert.Equal(9 * 256, beta.ResidentBytes);
            Assert.Equal(9 * 512, beta.PersistedBytes);

            CacheCategoryMetricsSnapshot mesh = snapshot.ByCategory[CacheCategory.Mesh];
            Assert.Equal(2 + 3, mesh.Hits);
            Assert.Equal(1 + 1, mesh.Misses);
            Assert.Equal((double)5 / 7, mesh.HitRatio, precision: 6);
            Assert.Equal(256 + 1000, mesh.ResidentBytes);
            Assert.Equal(512 + 2000, mesh.PersistedBytes);

            Assert.Equal(1, registry.InvalidateBySource("src-1"));
            Assert.Equal(1, registry.InvalidateByProject("proj-alpha"));
            Assert.Equal(123, registry.TrimAllToFraction(0.5));
        }

        Assert.Equal(0, registry.LiveParticipantCount);

        WeakReference<StubCacheParticipant> weakRef = RegisterTransientParticipant(registry);
        ForceGcCollection();
        Assert.False(weakRef.TryGetTarget(out _));
        Assert.Equal(0, registry.LiveParticipantCount);
    }

    [Fact]
    public void ScanResistantCache_PreservesHotWorkingSetAcrossFourXSequentialScan()
    {
        const int capacityEntries = 80;
        const int hotCount = 40;
        const int scanCount = capacityEntries * 4;
        var registry = new CacheCoordinatorRegistry();

        using var cache = new ScanResistantCache<string, byte[]>(
            name: "slru-scan-test",
            category: CacheCategory.Geometry,
            maxBytes: capacityEntries * SmallPayloadBytes,
            maxEntries: capacityEntries,
            probationRatio: 0.25,
            registry: registry);

        var payload = new byte[SmallPayloadBytes];
        for (int i = 0; i < hotCount; i++)
        {
            string key = $"hot-{i}";
            cache.Set(key, payload, new CacheEntryOptions(SizeBytes: SmallPayloadBytes, ProjectKey: "proj-hot"));
            Assert.True(cache.TryGet(key, out _));
        }

        for (int i = 0; i < scanCount; i++)
        {
            cache.Set($"scan-{i}", payload, new CacheEntryOptions(SizeBytes: SmallPayloadBytes, ProjectKey: "proj-scan"));
        }

        for (int i = 0; i < hotCount; i++)
        {
            Assert.True(cache.TryGet($"hot-{i}", out _), $"Hot key 'hot-{i}' should survive a 4x sequential scan.");
        }
    }

    [Fact]
    public void ScanResistantCache_MultiFactorEviction_HonorsPriorityRebuildCostFrequencyAndSize()
    {
        using (var priorityCache = new ScanResistantCache<string, string>("priority-order", CacheCategory.Metadata, maxEntries: 4, probationRatio: 0.75))
        {
            priorityCache.Set("speculative", "v", new CacheEntryOptions(Priority: CachePriority.Speculative));
            priorityCache.Set("normal", "v", new CacheEntryOptions(Priority: CachePriority.Normal));
            priorityCache.Set("high", "v", new CacheEntryOptions(Priority: CachePriority.High));
            priorityCache.Set("pinned", "v", new CacheEntryOptions(Priority: CachePriority.Pinned));

            priorityCache.Set("extra-1", "v", new CacheEntryOptions(Priority: CachePriority.Normal));

            Assert.False(priorityCache.TryGet("speculative", out _));
            Assert.True(priorityCache.TryGet("high", out _));
            Assert.True(priorityCache.TryGet("pinned", out _));
        }

        using (var costCache = new ScanResistantCache<string, string>("cost-order", CacheCategory.Shader, maxEntries: 3, probationRatio: 0.67))
        {
            costCache.Set("expensive", "v", new CacheEntryOptions(SizeBytes: 1024, RebuildCostMs: 500.0));
            costCache.Set("cheap", "v", new CacheEntryOptions(SizeBytes: 1024, RebuildCostMs: 0.5));
            costCache.Set("medium", "v", new CacheEntryOptions(SizeBytes: 1024, RebuildCostMs: 50.0));

            costCache.Set("incoming", "v", new CacheEntryOptions(SizeBytes: 1024, RebuildCostMs: 1.0));

            Assert.False(costCache.TryGet("cheap", out _));
            Assert.True(costCache.TryGet("expensive", out _));
            Assert.True(costCache.TryGet("medium", out _));
        }

        using (var freqCache = new ScanResistantCache<string, string>("freq-order", CacheCategory.Texture, maxEntries: 3, probationRatio: 0.67))
        {
            freqCache.Set("frequent", "v", new CacheEntryOptions(SizeBytes: 1024));
            for (int i = 0; i < 6; i++)
            {
                Assert.True(freqCache.TryGet("frequent", out _));
            }

            freqCache.Set("once", "v", new CacheEntryOptions(SizeBytes: 1024));
            freqCache.Set("newer-once", "v", new CacheEntryOptions(SizeBytes: 1024));

            freqCache.Set("incoming", "v", new CacheEntryOptions(SizeBytes: 1024));

            Assert.True(freqCache.TryGet("frequent", out _));
            Assert.False(freqCache.TryGet("once", out _));
        }

        using (var valuePerByteCache = new ScanResistantCache<string, string>(
            "value-per-byte",
            CacheCategory.Mesh,
            maxBytes: 10240,
            maxEntries: 10,
            probationRatio: 0.60))
        {
            valuePerByteCache.Set("huge-low-value", "v", new CacheEntryOptions(SizeBytes: 5000, RebuildCostMs: 1.0));
            valuePerByteCache.Set("tiny-equal-value", "v", new CacheEntryOptions(SizeBytes: 500, RebuildCostMs: 1.0));
            valuePerByteCache.Set("medium-equal-value", "v", new CacheEntryOptions(SizeBytes: 1000, RebuildCostMs: 1.0));

            valuePerByteCache.Set("trigger", "v", new CacheEntryOptions(SizeBytes: 4500, RebuildCostMs: 1.0));

            Assert.False(valuePerByteCache.TryGet("huge-low-value", out _));
            Assert.True(valuePerByteCache.TryGet("tiny-equal-value", out _));
            Assert.True(valuePerByteCache.TryGet("medium-equal-value", out _));
        }
    }

    [Fact]
    public void ScanResistantCache_PinLease_DefersEvictionAndCallbackUntilUnpinned()
    {
        var evictedKeys = new List<string>();
        using var cache = new ScanResistantCache<string, string>(
            name: "pin-test",
            category: CacheCategory.Texture,
            maxEntries: 2,
            probationRatio: 0.50,
            onEvicted: (k, _) => evictedKeys.Add(k));

        cache.Set("alpha", "v-alpha", new CacheEntryOptions(SizeBytes: 512));
        cache.Set("beta", "v-beta", new CacheEntryOptions(SizeBytes: 512));

        Assert.True(cache.TryPin("alpha", out string pinnedVal, out CachePinLease lease1));
        Assert.Equal("v-alpha", pinnedVal);
        Assert.True(cache.TryPin("alpha", out _, out CachePinLease lease2));

        cache.TrimToFraction(0.0);
        Assert.True(cache.TryGet("alpha", out _));
        Assert.DoesNotContain("alpha", evictedKeys);
        Assert.Contains("beta", evictedKeys);

        cache.Set("gamma", "v-gamma", new CacheEntryOptions(SizeBytes: 512));
        cache.Set("delta", "v-delta", new CacheEntryOptions(SizeBytes: 512));
        Assert.True(cache.TryGet("alpha", out _));
        Assert.DoesNotContain("alpha", evictedKeys);

        Assert.True(cache.InvalidateKey("alpha"));
        Assert.DoesNotContain("alpha", evictedKeys);

        lease1.Dispose();
        lease1.Dispose();
        Assert.DoesNotContain("alpha", evictedKeys);

        lease2.Dispose();
        lease2.Dispose();
        Assert.Equal(1, evictedKeys.Count(k => k == "alpha"));
    }

    [Fact]
    public void ScanResistantCache_OversizedRejection_NeverFiresOnEvictedForCallerValue()
    {
        var evictedKeys = new List<string>();
        using var cache = new ScanResistantCache<string, string>(
            name: "oversized-test",
            category: CacheCategory.DecompressedBundle,
            maxBytes: 1024,
            onEvicted: (k, _) => evictedKeys.Add(k));

        cache.Set("protected-hot", "hot", new CacheEntryOptions(SizeBytes: 512, Priority: CachePriority.High));

        cache.Set("too-large", "big", new CacheEntryOptions(SizeBytes: 2048));
        Assert.False(cache.TryGet("too-large", out _));
        Assert.DoesNotContain("too-large", evictedKeys);

        cache.Set("exact-budget-normal", "eq", new CacheEntryOptions(SizeBytes: 1024, Priority: CachePriority.Normal));
        Assert.True(cache.TryGet("exact-budget-normal", out _));
        Assert.False(cache.TryGet("protected-hot", out _));

        cache.Set("crowds-protected", "crowd", new CacheEntryOptions(SizeBytes: 600, Priority: CachePriority.Normal));
        Assert.True(cache.TryGet("crowds-protected", out _));
        Assert.False(cache.TryGet("exact-budget-normal", out _));

        string returned = cache.GetOrAdd(
            "get-or-add-oversized",
            _ => ("returned-value", new CacheEntryOptions(SizeBytes: 4096)));
        Assert.Equal("returned-value", returned);
        Assert.False(cache.TryGet("get-or-add-oversized", out _));
        Assert.DoesNotContain("get-or-add-oversized", evictedKeys);
    }

    [Fact]
    public async Task ScanResistantCache_EpochInvalidation_RejectsStaleWritebackWithoutPoisoningFreshFlight()
    {
        using var cache = new ScanResistantCache<string, string>(
            name: "epoch-invalidation",
            category: CacheCategory.Metadata,
            maxEntries: 16);

        using var entered = new ManualResetEventSlim(false);
        using var releaseStale = new ManualResetEventSlim(false);

        Task<string> staleFlight = Task.Run(() => cache.GetOrAdd(
            "shared-key",
            _ =>
            {
                entered.Set();
                Assert.True(releaseStale.Wait(TimeSpan.FromSeconds(5)));
                return ("stale-value", new CacheEntryOptions(
                    SizeBytes: 64,
                    ProjectKey: "proj-a",
                    SourceKey: "src-a",
                    Dependencies: ["dep-a"]));
            }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        cache.InvalidateBySource("src-a");

        releaseStale.Set();
        Assert.Equal("stale-value", await staleFlight);
        Assert.False(cache.TryGet("shared-key", out _));

        string fresh = cache.GetOrAdd(
            "shared-key",
            _ => ("fresh-value", new CacheEntryOptions(
                SizeBytes: 64,
                ProjectKey: "proj-a",
                SourceKey: "src-a",
                Dependencies: ["dep-a"])));
        Assert.Equal("fresh-value", fresh);
        Assert.True(cache.TryGet("shared-key", out string? cached));
        Assert.Equal("fresh-value", cached);
    }

    [Fact]
    public void ProductionSlruCaches_PreserveHotWorkingSetAcrossFourXSequentialScan()
    {
        const int capacityEntries = 80;
        const int hotCount = 40;
        const int scanCount = capacityEntries * 4;
        long maxBytes = capacityEntries * SmallPayloadBytes;
        var payload = new byte[SmallPayloadBytes];

        SerializedFile source = CreateSyntheticSerializedFile();
        using (var sharedCache = new SharedExportAssetCache(maxBytes))
        {
            for (int i = 0; i < hotCount; i++)
            {
                var key = new SharedAssetCacheKey(source, i + 1, "hot");
                Assert.True(sharedCache.TryAdd(key, payload, SmallPayloadBytes));
                Assert.True(sharedCache.TryGet<byte[]>(key, out _));
            }

            for (int i = 0; i < scanCount; i++)
            {
                sharedCache.TryAdd(new SharedAssetCacheKey(source, 10_000 + i, "scan"), payload, SmallPayloadBytes);
            }

            for (int i = 0; i < hotCount; i++)
            {
                Assert.True(sharedCache.TryGet<byte[]>(new SharedAssetCacheKey(source, i + 1, "hot"), out _));
            }
        }

        var animCache = new AnimationTargetPreviewCache<byte[]>(
            maxEntries: capacityEntries,
            maxEstimatedBytes: maxBytes,
            sizeEstimator: static b => b.LongLength);

        for (int i = 0; i < hotCount; i++)
        {
            var key = new AnimationTargetCacheKey($"hot-{i}", $"cand-{i}", true, AnimationTargetScopeMode.SingleRootAllParts);
            animCache.TrySet(key, payload, SmallPayloadBytes);
            Assert.True(animCache.TryGet(key, out _));
        }

        for (int i = 0; i < scanCount; i++)
        {
            var key = new AnimationTargetCacheKey($"scan-{i}", $"cand-{i}", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            animCache.TrySet(key, payload, SmallPayloadBytes);
        }

        for (int i = 0; i < hotCount; i++)
        {
            var key = new AnimationTargetCacheKey($"hot-{i}", $"cand-{i}", true, AnimationTargetScopeMode.SingleRootAllParts);
            Assert.True(animCache.TryGet(key, out _));
        }

        var shaderFlightCache = new SingleFlightCache<string, byte[]>(maxApproximateBytes: maxBytes);
        for (int i = 0; i < hotCount; i++)
        {
            string key = $"shader-hot-{i}";
            shaderFlightCache.GetOrAdd(key, _ => payload, static b => b.LongLength);
            Assert.True(shaderFlightCache.TryGet(key, out _));
        }

        for (int i = 0; i < scanCount; i++)
        {
            shaderFlightCache.GetOrAdd($"shader-scan-{i}", _ => payload, static b => b.LongLength);
        }

        for (int i = 0; i < hotCount; i++)
        {
            Assert.True(shaderFlightCache.TryGet($"shader-hot-{i}", out _));
        }
    }

    [Fact]
    public async Task SingleFlightCoalescer_CoalescesMixedSyncAndAsyncCallers_IsolatesCancellationAndFaults()
    {
        const int callerCount = 32;
        var coalescer = new SingleFlightCoalescer<string, string>();
        int invocations = 0;
        using var startBarrier = new Barrier(callerCount);
        var tasks = new Task<string>[callerCount];

        for (int i = 0; i < callerCount; i++)
        {
            bool isAsync = (i % 2) == 0;
            tasks[i] = Task.Run(async () =>
            {
                startBarrier.SignalAndWait();
                if (isAsync)
                {
                    return await coalescer.ExecuteAsync(
                        "cold-key",
                        async (_, token) =>
                        {
                            Interlocked.Increment(ref invocations);
                            await Task.Delay(30, token);
                            return "single-result";
                        });
                }

                return coalescer.Execute(
                    "cold-key",
                    _ =>
                    {
                        Interlocked.Increment(ref invocations);
                        Thread.Sleep(30);
                        return "single-result";
                    });
            });
        }

        string[] results = await Task.WhenAll(tasks);
        Assert.Equal(1, invocations);
        Assert.Equal(1, coalescer.TotalExecutions);
        Assert.Equal(callerCount - 1, coalescer.CoalescedWaiters);
        Assert.All(results, static r => Assert.Equal("single-result", r));

        var cancelCoalescer = new SingleFlightCoalescer<string, string>();
        using var factoryStarted = new ManualResetEventSlim(false);
        using var releaseFactory = new ManualResetEventSlim(false);
        using var waiterCts = new CancellationTokenSource();

        Task<string> leaderTask = cancelCoalescer.ExecuteAsync(
            "cancel-key",
            async (_, sharedCt) =>
            {
                factoryStarted.Set();
                while (!releaseFactory.IsSet)
                {
                    sharedCt.ThrowIfCancellationRequested();
                    await Task.Delay(5, sharedCt);
                }

                return "survived-cancel";
            });

        Assert.True(factoryStarted.Wait(TimeSpan.FromSeconds(5)));
        Task<string> cancelledWaiter = cancelCoalescer.ExecuteAsync(
            "cancel-key",
            (_, _) => Task.FromResult("never-called"),
            waiterCts.Token);

        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledWaiter);

        releaseFactory.Set();
        Assert.Equal("survived-cancel", await leaderTask);

        var faultCoalescer = new SingleFlightCoalescer<string, string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => faultCoalescer.ExecuteAsync(
            "fault-key",
            (_, _) => Task.FromException<string>(new InvalidOperationException("transient"))));

        string recovered = await faultCoalescer.ExecuteAsync(
            "fault-key",
            (_, _) => Task.FromResult("recovered"));
        Assert.Equal("recovered", recovered);
    }

    [Fact]
    public void AnimationTargetPreviewCache_SyncGetOrAdd_CoalescesAndNeverDeadlocksOnErrors()
    {
        const int threadCount = 32;
        var key = new AnimationTargetCacheKey("sync-clip", "sync-cand", true, AnimationTargetScopeMode.SingleRootAllParts);
        var cache = new AnimationTargetPreviewCache<string>(
            maxEntries: 16,
            maxEstimatedBytes: 1024 * 1024,
            sizeEstimator: static s => s.Length * 2L);

        int invocations = 0;
        var results = new string[threadCount];
        using var barrier = new Barrier(threadCount);
        var threads = new Thread[threadCount];

        for (int t = 0; t < threadCount; t++)
        {
            int idx = t;
            threads[t] = new Thread(() =>
            {
                barrier.SignalAndWait();
                results[idx] = cache.GetOrAdd(
                    key,
                    _ =>
                    {
                        Interlocked.Increment(ref invocations);
                        Thread.Sleep(25);
                        return "coalesced-value";
                    },
                    estimatedBytes: 32);
            })
            { IsBackground = true };
            threads[t].Start();
        }

        for (int t = 0; t < threadCount; t++)
        {
            Assert.True(threads[t].Join(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(1, invocations);
        Assert.All(results, static r => Assert.Equal("coalesced-value", r));

        bool throwSizeError = true;
        var estimatorCache = new AnimationTargetPreviewCache<string>(
            maxEntries: 16,
            maxEstimatedBytes: 1024 * 1024,
            sizeEstimator: s =>
            {
                if (throwSizeError)
                {
                    throw new InvalidOperationException("estimator boom");
                }

                return s.Length * 2L;
            });

        var errKey = new AnimationTargetCacheKey("err-clip", "err-cand", true, AnimationTargetScopeMode.SingleRootAllParts);
        var exceptions = new Exception?[threadCount];
        using var errBarrier = new Barrier(threadCount);
        var errThreads = new Thread[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            int idx = t;
            errThreads[t] = new Thread(() =>
            {
                errBarrier.SignalAndWait();
                try
                {
                    estimatorCache.GetOrAdd(errKey, _ =>
                    {
                        Thread.Sleep(20);
                        return "value";
                    });
                }
                catch (Exception ex)
                {
                    exceptions[idx] = ex;
                }
            })
            { IsBackground = true };
            errThreads[t].Start();
        }

        for (int t = 0; t < threadCount; t++)
        {
            Assert.True(errThreads[t].Join(TimeSpan.FromSeconds(10)));
        }

        Assert.All(exceptions, static ex => Assert.IsType<InvalidOperationException>(ex));

        throwSizeError = false;
        string recovered = estimatorCache.GetOrAdd(errKey, _ => "healthy");
        Assert.Equal("healthy", recovered);
    }

    [Fact]
    public void GranularInvalidation_CascadesPreciselyWithoutTouchingUnrelatedEntries()
    {
        using var scanCache = new ScanResistantCache<string, string>("granular-scan", CacheCategory.Scene3D, maxEntries: 32);
        scanCache.Set("a1", "v", new CacheEntryOptions(SourceKey: "src-a", ProjectKey: "proj-1", Dependencies: ["dep-shared"]));
        scanCache.Set("a2", "v", new CacheEntryOptions(SourceKey: "src-a", ProjectKey: "proj-2", Dependencies: ["dep-other"]));
        scanCache.Set("b1", "v", new CacheEntryOptions(SourceKey: "src-b", ProjectKey: "proj-1", Dependencies: ["dep-shared"]));
        scanCache.Set("c1", "v", new CacheEntryOptions(SourceKey: "src-c", ProjectKey: "proj-3", Dependencies: ["dep-keep"]));

        Assert.Equal(2, scanCache.InvalidateBySource("src-a"));
        Assert.False(scanCache.TryGet("a1", out _));
        Assert.False(scanCache.TryGet("a2", out _));
        Assert.True(scanCache.TryGet("b1", out _));
        Assert.True(scanCache.TryGet("c1", out _));

        Assert.Equal(1, scanCache.InvalidateByDependency("dep-shared"));
        Assert.False(scanCache.TryGet("b1", out _));
        Assert.True(scanCache.TryGet("c1", out _));

        scanCache.Set("p3-extra", "v", new CacheEntryOptions(ProjectKey: "proj-3"));
        scanCache.Set("p4-keep", "v", new CacheEntryOptions(ProjectKey: "proj-4"));
        Assert.Equal(2, scanCache.InvalidateByProject("proj-3"));
        Assert.False(scanCache.TryGet("c1", out _));
        Assert.False(scanCache.TryGet("p3-extra", out _));
        Assert.True(scanCache.TryGet("p4-keep", out _));

        var animCache = new AnimationTargetPreviewCache<string>(maxEntries: 32, maxEstimatedBytes: 1024 * 1024);
        var kA1 = new AnimationTargetCacheKey("c1", "t1", true, AnimationTargetScopeMode.SingleRootAllParts);
        var kA2 = new AnimationTargetCacheKey("c2", "t1", true, AnimationTargetScopeMode.SingleRootAllParts);
        var kB1 = new AnimationTargetCacheKey("c3", "t2", true, AnimationTargetScopeMode.SingleRootAllParts);
        animCache.TrySet(kA1, "v1", 64, sourceKey: "src-1", projectKey: "proj-1");
        animCache.TrySet(kA2, "v2", 64, sourceKey: "src-2", projectKey: "proj-1");
        animCache.TrySet(kB1, "v3", 64, sourceKey: "src-2", projectKey: "proj-2");

        Assert.Equal(1, animCache.InvalidateSource("src-1"));
        Assert.False(animCache.TryGet(kA1, out _));
        Assert.True(animCache.TryGet(kA2, out _));
        Assert.True(animCache.TryGet(kB1, out _));

        Assert.Equal(1, animCache.InvalidateProject("proj-1"));
        Assert.False(animCache.TryGet(kA2, out _));
        Assert.True(animCache.TryGet(kB1, out _));

        SerializedFile sf1 = CreateSyntheticSerializedFile();
        SerializedFile sf2 = CreateSyntheticSerializedFile();
        using var sharedCache = new SharedExportAssetCache(1024 * 1024);
        var sk1 = new SharedAssetCacheKey(sf1, 1, "mesh");
        var sk2 = new SharedAssetCacheKey(sf1, 2, "mesh");
        var sk3 = new SharedAssetCacheKey(sf2, 3, "mesh");
        Assert.True(sharedCache.TryAdd(sk1, "v1", 64, sourceKey: "s1", projectKey: "p1"));
        Assert.True(sharedCache.TryAdd(sk2, "v2", 64, sourceKey: "s2", projectKey: "p1"));
        Assert.True(sharedCache.TryAdd(sk3, "v3", 64, sourceKey: "s2", projectKey: "p2"));

        Assert.Equal(1, sharedCache.InvalidateBySource("s1"));
        Assert.False(sharedCache.TryGet<string>(sk1, out _));
        Assert.True(sharedCache.TryGet<string>(sk2, out _));
        Assert.True(sharedCache.TryGet<string>(sk3, out _));

        Assert.Equal(1, sharedCache.InvalidateByProject("p1"));
        Assert.False(sharedCache.TryGet<string>(sk2, out _));
        Assert.True(sharedCache.TryGet<string>(sk3, out _));
    }

    [Fact]
    public void LazyAssetResolutionService_InvalidationClearsNegativeCachedEntries()
    {
        var service = new LazyAssetResolutionService();
        string targetPath = Path.Combine(Path.GetTempPath(), "synthetic_root", "sharedassets0.assets");
        string keepPath = Path.Combine(Path.GetTempPath(), "synthetic_root", "sharedassets1.assets");

        service.LazySourcePathBySerializedFile["sharedassets0.assets"] = targetPath;
        service.LazySourcePathBySerializedFile["sharedassets1.assets"] = keepPath;
        service.LazySourceFileSearchCache["sharedassets0.assets"] = string.Empty;
        service.LazySourceFileSearchCache["sharedassets1.assets"] = keepPath;
        service.ResolvedSourcePathCache[$"sharedassets0.assets|{targetPath}"] = string.Empty;
        service.ResolvedSourcePathCache[$"sharedassets1.assets|{keepPath}"] = keepPath;

        int removedByPath = service.InvalidateSourcePath(targetPath);
        Assert.Equal(3, removedByPath);
        Assert.False(service.LazySourcePathBySerializedFile.ContainsKey("sharedassets0.assets"));
        Assert.False(service.LazySourceFileSearchCache.ContainsKey("sharedassets0.assets"));
        Assert.False(service.ResolvedSourcePathCache.ContainsKey($"sharedassets0.assets|{targetPath}"));
        Assert.True(service.LazySourcePathBySerializedFile.ContainsKey("sharedassets1.assets"));
        Assert.True(service.LazySourceFileSearchCache.ContainsKey("sharedassets1.assets"));
        Assert.True(service.ResolvedSourcePathCache.ContainsKey($"sharedassets1.assets|{keepPath}"));

        service.LazySourcePathBySerializedFile["level2"] = string.Empty;
        service.LazySourceFileSearchCache["level2"] = string.Empty;
        service.ResolvedSourcePathCache["level2|missing/level2"] = string.Empty;

        int removedByFile = service.InvalidateSerializedFile("level2");
        Assert.Equal(3, removedByFile);
        Assert.False(service.LazySourcePathBySerializedFile.ContainsKey("level2"));
        Assert.False(service.LazySourceFileSearchCache.ContainsKey("level2"));
        Assert.False(service.ResolvedSourcePathCache.ContainsKey("level2|missing/level2"));
        Assert.True(service.LazySourcePathBySerializedFile.ContainsKey("sharedassets1.assets"));
    }

    [Fact]
    public void BundleFile_LegacyPersistentCacheKey_ChangesWhenLastWriteTimeChangesWithIdenticalLength()
    {
        string tempRoot = CreateTempDirectory("bundle_legacy_cache_key");
        try
        {
            string bundlePath = Path.Combine(tempRoot, "synthetic.bundle");
            byte[] content = Encoding.ASCII.GetBytes("0123456789ABCDEF0123456789ABCDEF");
            File.WriteAllBytes(bundlePath, content);

            MethodInfo keyMethod = typeof(BundleFile).GetMethod(
                "CreatePersistentBlocksCacheFileName",
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                types: [typeof(string), typeof(long), typeof(long)],
                modifiers: null)
                ?? throw new MissingMemberException(typeof(BundleFile).FullName, "CreatePersistentBlocksCacheFileName");

            var t1 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var t2 = t1.AddSeconds(5);

            string key1 = (string)keyMethod.Invoke(null, [bundlePath, content.LongLength, t1.Ticks])!;
            string key1Repeat = (string)keyMethod.Invoke(null, [bundlePath, content.LongLength, t1.Ticks])!;
            string key2 = (string)keyMethod.Invoke(null, [bundlePath, content.LongLength, t2.Ticks])!;

            Assert.Equal(key1, key1Repeat);
            Assert.NotEqual(key1, key2);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void TempStorageRouter_SelectsHealthyPrimary_SpillsOverOnLowSpace_ThrowsWhenAllFull_AndCleansLease()
    {
        string tempRoot = CreateTempDirectory("temp_router");
        string primaryDir = Path.Combine(tempRoot, "primary");
        string secondaryDir = Path.Combine(tempRoot, "secondary");
        Directory.CreateDirectory(primaryDir);
        Directory.CreateDirectory(secondaryDir);

        string? prevEnvDirs = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS");
        string? prevEnvDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR");
        var router = new TempStorageRouter();

        try
        {
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR", null);
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", null);

            router.Configure(new StorageBudgetOptions
            {
                ConfiguredTempDirectories = [primaryDir, secondaryDir],
                MinFreeSpaceSafetyMarginBytes = 1024 * 1024,
                EnableAutoTempSpillover = false
            });

            using (router.BeginScopedFreeSpaceProbe(path =>
                StoragePathProtection.IsSameOrChildPath(StoragePathProtection.NormalizeFullPath(path), StoragePathProtection.NormalizeFullPath(primaryDir))
                    ? 10L * 1024 * 1024 * 1024
                    : 10L * 1024 * 1024 * 1024))
            {
                string selected = router.ResolveTempDirectory(requiredBytes: 64L * 1024 * 1024);
                Assert.Equal(StoragePathProtection.NormalizeFullPath(primaryDir), StoragePathProtection.NormalizeFullPath(selected));

                Assert.True(router.EnsureSpaceOrSpillover(primaryDir, 64L * 1024 * 1024, null, out string midDir, out bool spilled));
                Assert.False(spilled);
                Assert.Equal(StoragePathProtection.NormalizeFullPath(primaryDir), StoragePathProtection.NormalizeFullPath(midDir));
            }

            using (router.BeginScopedFreeSpaceProbe(path =>
                StoragePathProtection.IsSameOrChildPath(StoragePathProtection.NormalizeFullPath(path), StoragePathProtection.NormalizeFullPath(secondaryDir))
                    ? 10L * 1024 * 1024 * 1024
                    : 1024L))
            {
                string selected = router.ResolveTempDirectory(requiredBytes: 64L * 1024 * 1024);
                Assert.Equal(StoragePathProtection.NormalizeFullPath(secondaryDir), StoragePathProtection.NormalizeFullPath(selected));

                Assert.True(router.EnsureSpaceOrSpillover(primaryDir, 64L * 1024 * 1024, "stage", out string midDir, out bool spilled));
                Assert.True(spilled);
                Assert.True(StoragePathProtection.IsSameOrChildPath(
                    StoragePathProtection.NormalizeFullPath(midDir),
                    StoragePathProtection.NormalizeFullPath(secondaryDir)));
            }

            router.Configure(new StorageBudgetOptions
            {
                ConfiguredTempDirectories = Array.Empty<string>(),
                MinFreeSpaceSafetyMarginBytes = 1024 * 1024,
                EnableAutoTempSpillover = false
            });
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", $"{primaryDir}{Path.PathSeparator}{secondaryDir}");

            using (router.BeginScopedFreeSpaceProbe(path =>
                StoragePathProtection.IsSameOrChildPath(StoragePathProtection.NormalizeFullPath(path), StoragePathProtection.NormalizeFullPath(secondaryDir))
                    ? 10L * 1024 * 1024 * 1024
                    : 0L))
            {
                string selected = router.ResolveTempDirectory(requiredBytes: 64L * 1024 * 1024);
                Assert.Equal(StoragePathProtection.NormalizeFullPath(secondaryDir), StoragePathProtection.NormalizeFullPath(selected));
            }

            using (router.BeginScopedFreeSpaceProbe(_ => 512L))
            {
                IOException ex = Assert.Throws<IOException>(() => router.ResolveTempDirectory(requiredBytes: 64L * 1024 * 1024));
                Assert.Contains(primaryDir, ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(secondaryDir, ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            string leasedDir;
            string leasedLock;
            using (router.BeginScopedFreeSpaceProbe(_ => 10L * 1024 * 1024 * 1024))
            using (TempWorkspaceLease lease = router.CreateTempWorkspace("unit-op", estimatedBytes: 4096))
            {
                leasedDir = lease.DirectoryPath;
                leasedLock = lease.LockFilePath;
                Assert.True(Directory.Exists(leasedDir));
                Assert.True(File.Exists(leasedLock));
                Assert.Equal($".active.{Environment.ProcessId}.lock", Path.GetFileName(leasedLock));
            }

            Assert.False(Directory.Exists(leasedDir));
            Assert.False(File.Exists(leasedLock));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", prevEnvDirs);
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR", prevEnvDir);
            router.Dispose();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void BundleFile_CreateTemporaryStream_FailsOverToSecondaryVolume()
    {
        string tempRoot = CreateTempDirectory("bundle_temp_failover");
        string primaryDir = Path.Combine(tempRoot, "primary");
        string secondaryDir = Path.Combine(tempRoot, "secondary");
        Directory.CreateDirectory(primaryDir);
        Directory.CreateDirectory(secondaryDir);

        string prevTempDirProp = BundleFile.TemporaryDirectory;
        string? prevEnvDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR");
        string? prevEnvDirs = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS");
        Func<string, long?>? prevOverride = BundleFile.AvailableDiskSpaceOverride;
        StorageBudgetOptions prevOptions = TempStorageRouter.Default.GetCurrentOptions();

        try
        {
            TempStorageRouter.Default.Configure(prevOptions with { ConfiguredTempDirectories = Array.Empty<string>() });
            BundleFile.TemporaryDirectory = string.Empty;
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR", primaryDir);
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", $"{primaryDir}{Path.PathSeparator}{secondaryDir}");
            BundleFile.AvailableDiskSpaceOverride = path =>
            {
                string norm = StoragePathProtection.NormalizeFullPath(path);
                if (StoragePathProtection.IsSameOrChildPath(norm, StoragePathProtection.NormalizeFullPath(secondaryDir)))
                {
                    return 10L * 1024 * 1024 * 1024;
                }

                return 1024L;
            };

            using FileStream stream = BundleFile.CreateTemporaryStream("synthetic.ab", "decompress", 64L * 1024 * 1024);
            Assert.True(StoragePathProtection.IsSameOrChildPath(
                StoragePathProtection.NormalizeFullPath(stream.Name),
                StoragePathProtection.NormalizeFullPath(secondaryDir)));
        }
        finally
        {
            BundleFile.AvailableDiskSpaceOverride = prevOverride;
            BundleFile.TemporaryDirectory = prevTempDirProp;
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR", prevEnvDir);
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", prevEnvDirs);
            TempStorageRouter.Default.Configure(prevOptions);
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AppSettings_ToStorageBudgetOptions_RoundTripsAllConfigurableFields()
    {
        var defaultSettings = new AppSettings();
        StorageBudgetOptions defaultBudget = defaultSettings.ToStorageBudgetOptions();
        Assert.Equal(StorageBudgetOptions.Default.MaxTotalDiskCacheBytes, defaultBudget.MaxTotalDiskCacheBytes);
        Assert.Equal(StorageBudgetOptions.Default.DecompressedCacheBytes, defaultBudget.DecompressedCacheBytes);
        Assert.Equal(StorageBudgetOptions.Default.IndexCacheBytes, defaultBudget.IndexCacheBytes);
        Assert.Equal(StorageBudgetOptions.Default.PreviewCacheBytes, defaultBudget.PreviewCacheBytes);
        Assert.Equal(StorageBudgetOptions.Default.ThumbnailCacheBytes, defaultBudget.ThumbnailCacheBytes);
        Assert.Equal(StorageBudgetOptions.Default.ShaderCacheBytes, defaultBudget.ShaderCacheBytes);
        Assert.Equal(StorageBudgetOptions.Default.TempCacheBytes, defaultBudget.TempCacheBytes);

        string tempRoot = CreateTempDirectory("settings_roundtrip");
        try
        {
            string primaryCache = Path.Combine(tempRoot, "cache-primary");
            string tempA = Path.Combine(tempRoot, "temp-a");
            string tempB = Path.Combine(tempRoot, "temp-b");

            var custom = new AppSettings
            {
                DiskCacheBudgetBytes = 2L * 1024 * 1024 * 1024,
                PrimaryCacheDirectory = $"  {primaryCache}  ",
                ConfiguredTempDirectories = [tempA, "   ", tempB],
                EnableAutomaticCacheCleanup = false,
                EnableAutoTempSpillover = false
            };

            StorageBudgetOptions mapped = custom.ToStorageBudgetOptions();
            Assert.Equal(custom.DiskCacheBudgetBytes, mapped.MaxTotalDiskCacheBytes);
            Assert.Equal(primaryCache, mapped.PrimaryCacheRoot);
            Assert.Equal([tempA, tempB], mapped.ConfiguredTempDirectories);
            Assert.False(mapped.EnableAutomaticCleanup);
            Assert.False(mapped.EnableAutoTempSpillover);
            Assert.Equal(
                mapped.MaxTotalDiskCacheBytes,
                mapped.DecompressedCacheBytes
                + mapped.IndexCacheBytes
                + mapped.PreviewCacheBytes
                + mapped.ThumbnailCacheBytes
                + mapped.ShaderCacheBytes
                + mapped.TempCacheBytes);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void SafeStorageCleaner_ReclaimsOnlySafeStaleArtifacts_AndPreservesProtectedAndEscapePaths()
    {
        string tempRoot = CreateTempDirectory("safe_cleaner");
        string ownedRoot = Path.Combine(tempRoot, "OwnedCache");
        string unmarkedForeignRoot = Path.Combine(tempRoot, "ForeignDir");
        string outsideRoot = Path.Combine(tempRoot, "OutsideTarget");
        string sourceProjectRoot = Path.Combine(tempRoot, "SourceAssets");
        string exportOutputRoot = Path.Combine(tempRoot, "Exports");
        string ancestorLink = Path.Combine(tempRoot, "OwnedAncestorLink");
        string escapeLink = Path.Combine(ownedRoot, "escape_link");

        Directory.CreateDirectory(ownedRoot);
        Directory.CreateDirectory(unmarkedForeignRoot);
        Directory.CreateDirectory(outsideRoot);
        Directory.CreateDirectory(sourceProjectRoot);
        Directory.CreateDirectory(exportOutputRoot);

        FileStream? lockedStream = null;
        try
        {
            StoragePathProtection.WriteOwnershipMarker(ownedRoot, "cache");

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            DateTime oldUtc = nowUtc.AddHours(-2).UtcDateTime;
            DateTime expiredCheckpointUtc = nowUtc.AddDays(-10).UtcDateTime;
            byte[] payload = Encoding.UTF8.GetBytes("synthetic-artifact-data");

            string staleOrphan = WriteDatedFile(Path.Combine(ownedRoot, "stale_orphan.tmp"), payload, oldUtc);
            string freshOrphan = WriteDatedFile(Path.Combine(ownedRoot, "fresh_active.tmp"), payload, nowUtc.UtcDateTime);
            string lockedOrphan = Path.Combine(ownedRoot, "locked_stale.tmp");
            File.WriteAllBytes(lockedOrphan, payload);
            File.SetLastWriteTimeUtc(lockedOrphan, oldUtc);
            lockedStream = new FileStream(lockedOrphan, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            int deadPid = FindUnusedPid();
            Assert.False(SafeStorageCleaner.TryCheckPidAlive(deadPid));
            string deadWorkspace = Path.Combine(ownedRoot, $"ws-dead-{deadPid}");
            Directory.CreateDirectory(deadWorkspace);
            WriteDatedFile(Path.Combine(deadWorkspace, $".active.{deadPid}.lock"), payload, oldUtc);
            WriteDatedFile(Path.Combine(deadWorkspace, "payload.bin"), payload, oldUtc);

            DateTime processStartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();
            string recycledWorkspace = Path.Combine(ownedRoot, $"ws-recycled-{Environment.ProcessId}");
            Directory.CreateDirectory(recycledWorkspace);
            WriteDatedFile(Path.Combine(recycledWorkspace, $".active.{Environment.ProcessId}.lock"), payload, processStartUtc.AddHours(-2));
            WriteDatedFile(Path.Combine(recycledWorkspace, "payload.bin"), payload, processStartUtc.AddHours(-2));

            string liveWorkspace = Path.Combine(ownedRoot, $"ws-live-{Environment.ProcessId}");
            Directory.CreateDirectory(liveWorkspace);
            WriteDatedFile(Path.Combine(liveWorkspace, $".active.{Environment.ProcessId}.lock"), payload, nowUtc.UtcDateTime);
            string livePayload = WriteDatedFile(Path.Combine(liveWorkspace, "payload.bin"), payload, nowUtc.UtcDateTime);

            string expiredCheckpoint = WriteDatedFile(Path.Combine(ownedRoot, "old.checkpoint.json"), Encoding.UTF8.GetBytes("{}"), expiredCheckpointUtc);
            string freshCheckpoint = WriteDatedFile(Path.Combine(ownedRoot, "new.checkpoint.json"), Encoding.UTF8.GetBytes("{}"), nowUtc.UtcDateTime);

            string corruptGraph = WriteDatedFile(Path.Combine(ownedRoot, "bad.graph.ascg"), new byte[16], oldUtc);
            string corruptIdx = WriteDatedFile(Path.Combine(ownedRoot, "bad.idx"), new byte[16], oldUtc);
            string corruptUnreadable = WriteDatedFile(Path.Combine(ownedRoot, "bad.unreadable.json"), Encoding.UTF8.GetBytes("{not-json"), oldUtc);

            byte[] validGraphBytes = new byte[GraphSidecarHeaderLength];
            "ASCG"u8.CopyTo(validGraphBytes);
            string validGraph = WriteDatedFile(Path.Combine(ownedRoot, "good.graph.ascg"), validGraphBytes, oldUtc);

            byte[] validIdxBytes = new byte[IndexSidecarHeaderLength];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(validIdxBytes, IndexSidecarMagic);
            string validIdx = WriteDatedFile(Path.Combine(ownedRoot, "good.idx"), validIdxBytes, oldUtc);

            string validUnreadable = WriteDatedFile(Path.Combine(ownedRoot, "good.unreadable.json"), Encoding.UTF8.GetBytes("{\"status\":\"ok\"}"), oldUtc);

            string migrationBackup = WriteDatedFile(Path.Combine(ownedRoot, "IndexCache", "MigrationBackups", "backup.db"), payload, oldUtc);
            string settingsBackup = WriteDatedFile(Path.Combine(ownedRoot, "CorruptSettingsBackups", "old.json"), payload, oldUtc);
            string presetFile = WriteDatedFile(Path.Combine(ownedRoot, "presets", "default.json"), payload, oldUtc);
            string bakFile = WriteDatedFile(Path.Combine(ownedRoot, "archive.bak"), payload, oldUtc);
            string projectManagerFile = WriteDatedFile(Path.Combine(ownedRoot, "ProjectManager", "projects.db"), payload, oldUtc);
            string originalSourceFile = WriteDatedFile(Path.Combine(sourceProjectRoot, "original.tmp"), payload, oldUtc);
            string exportOutputFile = WriteDatedFile(Path.Combine(exportOutputRoot, "exported.tmp"), payload, oldUtc);
            string foreignFile = WriteDatedFile(Path.Combine(unmarkedForeignRoot, "foreign.tmp"), payload, oldUtc);
            string outsideFile = WriteDatedFile(Path.Combine(outsideRoot, "keep_outside.tmp"), payload, oldUtc);

            Assert.True(TryCreateDirectoryLinkOrJunction(escapeLink, outsideRoot));
            Assert.True(TryCreateDirectoryLinkOrJunction(ancestorLink, ownedRoot));

            if (OperatingSystem.IsWindows())
            {
                Assert.True(StoragePathProtection.IsProtectedPath(@"\\?\" + migrationBackup));
                Assert.True(StoragePathProtection.IsProtectedPath(@"\\?\" + settingsBackup));
                Assert.True(StoragePathProtection.IsProtectedPath(@"\\?\" + presetFile));
                Assert.True(StoragePathProtection.IsProtectedPath(@"\\?\" + bakFile));
                Assert.True(StoragePathProtection.IsProtectedPath(@"\\?\" + projectManagerFile));
            }

            StorageCleanupReport foreignReport = SafeStorageCleaner.CleanOwnedDirectory(unmarkedForeignRoot);
            Assert.True(foreignReport.RejectedUnsafe > 0);
            Assert.True(File.Exists(foreignFile));

            StorageCleanupReport ancestorReport = SafeStorageCleaner.CleanOwnedDirectory(ancestorLink);
            Assert.True(ancestorReport.RejectedUnsafe > 0);
            Assert.True(File.Exists(staleOrphan));

            var policy = new StorageCleanupPolicy
            {
                StaleTempMinAge = TimeSpan.FromMinutes(30),
                ExpiredCheckpointMaxAge = TimeSpan.FromDays(7),
                NowUtc = nowUtc
            };

            StorageCleanupReport report = SafeStorageCleaner.CleanOwnedDirectory(
                ownedRoot,
                policy,
                additionalProtectedRoots: [sourceProjectRoot, exportOutputRoot]);

            Assert.True(report.RejectedUnsafe > 0);
            Assert.False(File.Exists(staleOrphan));
            Assert.False(Directory.Exists(deadWorkspace));
            Assert.False(Directory.Exists(recycledWorkspace));
            Assert.False(File.Exists(expiredCheckpoint));
            Assert.False(File.Exists(corruptGraph));
            Assert.False(File.Exists(corruptIdx));
            Assert.False(File.Exists(corruptUnreadable));

            Assert.True(File.Exists(freshOrphan));
            Assert.True(File.Exists(lockedOrphan));
            Assert.True(Directory.Exists(liveWorkspace));
            Assert.True(File.Exists(livePayload));
            Assert.True(File.Exists(freshCheckpoint));
            Assert.True(File.Exists(validGraph));
            Assert.True(File.Exists(validIdx));
            Assert.True(File.Exists(validUnreadable));
            Assert.True(File.Exists(migrationBackup));
            Assert.True(File.Exists(settingsBackup));
            Assert.True(File.Exists(presetFile));
            Assert.True(File.Exists(bakFile));
            Assert.True(File.Exists(projectManagerFile));
            Assert.True(File.Exists(originalSourceFile));
            Assert.True(File.Exists(exportOutputFile));
            Assert.True(File.Exists(outsideFile));

            // Prove live PID liveness protects the workspace even once its lock age exceeds StaleTempMinAge.
            StorageCleanupReport agedLiveReport = SafeStorageCleaner.CleanOwnedDirectory(
                ownedRoot,
                new StorageCleanupPolicy
                {
                    StaleTempMinAge = TimeSpan.FromMinutes(30),
                    CleanOrphanTempFiles = false,
                    CleanExpiredCheckpoints = false,
                    CleanCorruptSidecars = false,
                    CleanAbandonedWorkspaces = true,
                    NowUtc = nowUtc.AddHours(2)
                },
                additionalProtectedRoots: [sourceProjectRoot, exportOutputRoot]);
            Assert.True(Directory.Exists(liveWorkspace));
            Assert.True(File.Exists(livePayload));
            Assert.True(agedLiveReport.SkippedActive > 0);
        }
        finally
        {
            lockedStream?.Dispose();
            TryDeleteLinkOrDirectory(escapeLink);
            TryDeleteLinkOrDirectory(ancestorLink);
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void CacheObservabilityService_SafeClearCache_PreservesMigrationBackups()
    {
        string tempRoot = CreateTempDirectory("observability_backups");
        string indexRoot = Path.Combine(tempRoot, "IndexCache");
        string previewRoot = Path.Combine(tempRoot, "PreviewCache");
        string decompressedRoot = Path.Combine(tempRoot, "DecompressedCache");
        string backupDir = Path.Combine(indexRoot, "MigrationBackups");

        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(previewRoot);
        Directory.CreateDirectory(decompressedRoot);

        try
        {
            string backupFile = Path.Combine(backupDir, "pre_migration.db");
            string indexArtifact = Path.Combine(indexRoot, "index_artifact.tmp");
            string previewArtifact = Path.Combine(previewRoot, "preview_artifact.bin");
            File.WriteAllBytes(backupFile, new byte[4096]);
            File.WriteAllBytes(indexArtifact, new byte[1024]);
            File.WriteAllBytes(previewArtifact, new byte[1024]);

            var observability = new CacheObservabilityService(indexRoot, previewRoot, decompressedRoot);
            SafeCacheClearResult result = observability.SafeClearCache(
                clearIndexCache: true,
                clearPreviewCache: true,
                clearDecompressedCache: true);

            Assert.True(File.Exists(backupFile));
            Assert.False(File.Exists(indexArtifact));
            Assert.False(File.Exists(previewArtifact));
            Assert.True(result.DeletedFileCount >= 2);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void PersistentShaderDiskCache_EnforcesConfiguredDiskCap_AndPreservesActiveTempFiles()
    {
        string cacheDir = CreateTempDirectory("shader_disk_cap");
        try
        {
            string freshTemp = WriteDatedFile(Path.Combine(cacheDir, "active_writer.tmp"), new byte[128], DateTime.UtcNow);
            string staleTemp = WriteDatedFile(Path.Combine(cacheDir, "abandoned_writer.tmp"), new byte[128], DateTime.UtcNow.AddHours(-2));

            var stamp = ShaderContentDigest.ComputeUtf8("stamp-v1");
            const long maxCacheBytes = 16 * 1024;
            byte[] payload = new byte[3 * 1024];

            using (var diskCache = new PersistentShaderDiskCache(new ShaderDiskCacheOptions(
                CacheDirectory: cacheDir,
                Enabled: true,
                MaxCacheBytes: maxCacheBytes,
                HighWaterRatio: 0.75,
                LowWaterRatio: 0.40,
                EnableCleanup: true)))
            {
                for (int i = 0; i < 8; i++)
                {
                    ShaderContentDigest key = ShaderContentDigest.ComputeUtf8($"shader-entry-{i}");
                    Assert.True(diskCache.WriteSynchronous(ShaderDiskArtifactKind.SpirVTranslation, key, stamp, payload));
                }

                diskCache.Flush();
                Assert.True(diskCache.DiskEvictions > 0);
                Assert.True(diskCache.ReclaimedBytes > 0);
            }

            long remainingArtifactBytes = Directory.EnumerateFiles(cacheDir, "*.ascache", SearchOption.AllDirectories)
                .Sum(static f => new FileInfo(f).Length);
            Assert.True(remainingArtifactBytes <= maxCacheBytes, $"Expected persisted shader bytes <= {maxCacheBytes}, got {remainingArtifactBytes}.");
            Assert.True(File.Exists(freshTemp));
            Assert.False(File.Exists(staleTemp));
        }
        finally
        {
            TryDeleteDirectory(cacheDir);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<StubCacheParticipant> RegisterTransientParticipant(CacheCoordinatorRegistry registry)
    {
        var transient = new StubCacheParticipant("transient", CacheCategory.Snapshot, CacheStorageTier.Memory, default, null);
        _ = registry.Register(transient);
        return new WeakReference<StubCacheParticipant>(transient);
    }

    private static void ForceGcCollection()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private static SerializedFile CreateSyntheticSerializedFile()
        => (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));

    private static int FindUnusedPid()
    {
        for (int candidate = 400_000; candidate < 405_000; candidate += 4)
        {
            try
            {
                using Process proc = Process.GetProcessById(candidate);
            }
            catch (ArgumentException)
            {
                return candidate;
            }
        }

        return int.MaxValue - 1;
    }

    private static string WriteDatedFile(string path, byte[] bytes, DateTime lastWriteUtc)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    private static bool TryCreateDirectoryLinkOrJunction(string linkPath, string targetDir)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetDir);
            return true;
        }
        catch
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        try
        {
            using Process? process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (process == null)
            {
                return false;
            }

            process.WaitForExit(5000);
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteLinkOrDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch
        {
        }
    }

    private static string CreateTempDirectory(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"as-mlc-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class StubCacheParticipant : ICacheParticipant, ICacheProjectMetricsProvider, IDisposable
    {
        private readonly CacheMetricsSnapshot _metrics;
        private readonly IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> _projectMetrics;

        public StubCacheParticipant(
            string name,
            CacheCategory category,
            CacheStorageTier tier,
            CacheMetricsSnapshot metrics,
            IReadOnlyDictionary<string, CacheProjectMetricsSnapshot>? projectMetrics)
        {
            Name = name;
            Category = category;
            Tier = tier;
            _metrics = metrics;
            _projectMetrics = projectMetrics ?? new Dictionary<string, CacheProjectMetricsSnapshot>(0, StringComparer.Ordinal);
        }

        public string Name { get; }
        public CacheCategory Category { get; }
        public CacheStorageTier Tier { get; }

        public CacheMetricsSnapshot CaptureMetrics() => _metrics;
        public IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> CaptureProjectMetrics() => _projectMetrics;
        public int InvalidateBySource(string sourceKey) => string.IsNullOrEmpty(sourceKey) ? 0 : 1;
        public int InvalidateByProject(string projectKey) => string.IsNullOrEmpty(projectKey) ? 0 : 1;
        public long TrimToFraction(double retainFraction) => 123;
        public void Dispose() { }
    }
}
