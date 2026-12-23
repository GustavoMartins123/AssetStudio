#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Indexing;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class MemoryScalabilityAndBenchmarkTests
    {
        private readonly ITestOutputHelper _output;

        public MemoryScalabilityAndBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        // =========================================================================
        // 1. Memory Budget Enforcement, Backpressure & Cancellation Safety
        // =========================================================================

        [Fact]
        public async Task MemoryBudgetTracker_EnforcesBudgetsBackpressureCancellationAndIdempotentDispose()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxDecompressionMemoryBytes = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxReadBufferPoolBytes = -1 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxPreviewMemoryBytes = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxExportMemoryBytes = -5 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxCpuConcurrency = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxIoConcurrency = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxMemoryConcurrentLeases = 0 });

            var policy = new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 1024,
                MaxReadBufferPoolBytes = 2048,
                MaxPreviewMemoryBytes = 1024,
                MaxExportMemoryBytes = 1024,
                MaxTotalMemoryBytes = 2048,
                MaxCpuConcurrency = 2,
                MaxIoConcurrency = 1,
                MaxMemoryConcurrentLeases = 3
            };

            using var tracker = new MemoryBudgetTracker(policy);

            // Oversized request fails immediately instead of deadlocking.
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await tracker.AcquireAsync(2048, MemoryBudgetCategory.Decompression, CancellationToken.None));

            // Acquire 768 bytes -> fits inside 1024 Decompression budget.
            Assert.True(tracker.TryAcquire(768, MemoryBudgetCategory.Decompression, out var lease1));
            Assert.NotNull(lease1);

            // Next 512 bytes cannot fit synchronously -> TryAcquire returns false and increments DeniedLeases.
            Assert.False(tracker.TryAcquire(512, MemoryBudgetCategory.Decompression, out var denied));
            Assert.Null(denied);

            // Async acquire waits under backpressure.
            var waitingTask = tracker.AcquireAsync(512, MemoryBudgetCategory.Decompression, WorkPriority.Batch).AsTask();
            Assert.False(waitingTask.IsCompleted);

            // A second waiter canceled while waiting must not leak memory or block the first waiter.
            using var cts = new CancellationTokenSource();
            var canceledTask = tracker.AcquireAsync(512, MemoryBudgetCategory.Decompression, WorkPriority.Batch, cts.Token).AsTask();
            Assert.False(canceledTask.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceledTask);

            // Releasing lease1 wakes waitingTask immediately.
            lease1!.Dispose();
            lease1.Dispose(); // Idempotent double-dispose must never underflow counters.

            using var lease2 = await waitingTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(512, lease2.ReservedBytes);
            Assert.Equal(MemoryBudgetCategory.Decompression, lease2.Category);

            // Verify telemetry snapshot while lease2 is active.
            var midSnapshot = tracker.GetSnapshot();
            Assert.Equal(512, midSnapshot.CurrentReservedBytes);
            Assert.Equal(768, midSnapshot.PeakReservedBytes);
            Assert.Equal(1, midSnapshot.ActiveLeases);
            Assert.Equal(2, midSnapshot.TotalLeases);
            Assert.True(midSnapshot.BackpressureWaits >= 2);
            Assert.True(midSnapshot.DeniedLeases >= 2);

            lease2.Dispose();

            var finalSnapshot = tracker.GetSnapshot();
            Assert.Equal(0, finalSnapshot.CurrentReservedBytes);
            Assert.Equal(0, finalSnapshot.ActiveLeases);
            Assert.Equal(0, finalSnapshot.CategoryUsage[MemoryBudgetCategory.Decompression].CurrentReservedBytes);
        }

        // =========================================================================
        // 2. Interactive-Over-Batch Prioritization & Anti-Starvation Fairness
        // =========================================================================

        [Fact]
        public async Task MemoryBudgetTracker_PrioritizesInteractiveOverBatchWithoutStarvingBatch()
        {
            var policy = new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 1024,
                MaxCpuConcurrency = 1,
                MaxIoConcurrency = 1,
                MaxMemoryConcurrentLeases = 1,
                InteractiveBurstFairnessLimit = 3
            };

            using var tracker = new MemoryBudgetTracker(policy);

            // Saturate the single memory slot.
            var blocker = await tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Batch);

            var completionOrder = new ConcurrentQueue<string>();

            // Queue batch work FIRST, then interactive work SECOND.
            var batch1 = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Batch).AsTask();
            var batch2 = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Batch).AsTask();
            var interactive1 = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Interactive).AsTask();
            var interactive2 = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Interactive).AsTask();
            var interactive3 = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Interactive).AsTask();
            var interactive4 = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Interactive).AsTask();

            async Task DrainAsync(Task<MemoryLease> task, string label)
            {
                using var lease = await task.WaitAsync(TimeSpan.FromSeconds(5));
                completionOrder.Enqueue(label);
            }

            // Release blocker; each consumer releases sequentially via WaitAsync so order is strictly observable.
            blocker.Dispose();

            // First 3 grants MUST go to interactive1, interactive2, interactive3 (interactive priority).
            await DrainAsync(interactive1, "I1");
            await DrainAsync(interactive2, "I2");
            await DrainAsync(interactive3, "I3");

            // After 3 consecutive interactive grants (InteractiveBurstFairnessLimit == 3), batch1 MUST be admitted next!
            var nextTask = await Task.WhenAny(batch1, interactive4).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(batch1, nextTask);
            await DrainAsync(batch1, "B1");
            await DrainAsync(interactive4, "I4");
            await DrainAsync(batch2, "B2");

            var order = completionOrder.ToArray();
            Assert.Equal(new[] { "I1", "I2", "I3", "B1", "I4", "B2" }, order);

            // Verify independent CPU & I/O concurrency lanes also prioritize Interactive over Batch.
            var cpuBlocker = await tracker.AcquireCpuSlotAsync(WorkPriority.Batch);
            var cpuBatch = tracker.AcquireCpuSlotAsync(WorkPriority.Batch).AsTask();
            var cpuInteractive = tracker.AcquireCpuSlotAsync(WorkPriority.Interactive).AsTask();
            Assert.False(cpuBatch.IsCompleted);
            Assert.False(cpuInteractive.IsCompleted);

            cpuBlocker.Dispose();
            var firstCpu = await Task.WhenAny(cpuBatch, cpuInteractive).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(cpuInteractive, firstCpu);
            (await cpuInteractive).Dispose();
            (await cpuBatch.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();

            var snap = tracker.GetSnapshot();
            Assert.Equal(0, snap.ActiveLeases);
            Assert.Equal(0, snap.ActiveCpuWork);
            Assert.Equal(0, snap.ActiveIoWork);
        }

        // =========================================================================
        // 3. PooledByteBuffer Reuse, Zero-Regression Allocation & Core Loader Integration
        // =========================================================================

        [Fact]
        public void PooledByteBufferAndResourceReader_ReuseBuffersAndBoundAllocations()
        {
            var policy = new MemoryBudgetPolicy
            {
                MaxReadBufferPoolBytes = 256 * 1024,
                MaxDecompressionMemoryBytes = 256 * 1024,
                MaxExportMemoryBytes = 256 * 1024
            };
            using var tracker = new MemoryBudgetTracker(policy);

            var payload = new byte[64 * 1024];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)((i * 31 + 17) & 0xFF);
            }

            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream);
            var resourceReader = new ResourceReader(reader, 0, payload.Length);

            // First rental populates the bucket; subsequent rentals reuse the exact pooled array.
            using (var first = resourceReader.GetDataPooled(tracker))
            {
                Assert.True(first.IsPooled);
                Assert.False(first.WasReused);
                Assert.Equal(payload.Length, first.Length);
                Assert.True(first.Span.SequenceEqual(payload));
                first.Dispose();
                first.Dispose(); // Double-dispose safe!
            }

            // Measure managed allocations across 200 pooled reads (64 KiB each = 12.8 MiB payload traffic).
            // Keep xUnit Assert calls outside the measured loop so only runtime allocations are counted.
            int pooledChecksumMismatch = 0;
            int pooledNotReused = 0;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                using var pooled = resourceReader.GetDataPooled(tracker);
                if (!pooled.WasReused)
                {
                    pooledNotReused++;
                }
                if (pooled.Span[0] != payload[0] || pooled.Span[^1] != payload[^1])
                {
                    pooledChecksumMismatch++;
                }
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            long totalManagedAlloc = allocAfter - allocBefore;
            Assert.Equal(0, pooledNotReused);
            Assert.Equal(0, pooledChecksumMismatch);

            // Without pooling, 200 x 64 KiB = 13,107,200 B. With pooling, allocated bytes must be tiny (< 64 KiB).
            Assert.True(totalManagedAlloc < 64 * 1024, $"Expected pooled reads to avoid 64 KiB payload allocations, but allocated {totalManagedAlloc:N0} bytes.");

            // Span-direct ReadData allocates strictly 0 bytes after warmup.
            var reusedSpanTarget = new byte[payload.Length];
            Assert.Equal(payload.Length, resourceReader.ReadData(reusedSpanTarget)); // warmup
            int spanReadMismatch = 0;
            long spanAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
            {
                int read = resourceReader.ReadData(reusedSpanTarget);
                if (read != payload.Length)
                {
                    spanReadMismatch++;
                }
            }
            long spanAllocDelta = GC.GetAllocatedBytesForCurrentThread() - spanAllocBefore;
            Assert.Equal(0, spanReadMismatch);
            Assert.Equal(0L, spanAllocDelta);
            Assert.True(reusedSpanTarget.AsSpan().SequenceEqual(payload));

            var snap = tracker.GetSnapshot();
            Assert.Equal(201, snap.PooledBufferRentals);
            Assert.Equal(200, snap.PooledBufferReuses);
            Assert.Equal(0, snap.PooledBufferActiveBytes);
            Assert.True(snap.PooledBufferRetainedBytes <= policy.MaxReadBufferPoolBytes);

            _output.WriteLine($"Pooled 200x64KiB reads (12.8 MiB traffic): managed alloc = {totalManagedAlloc:N0} B, ReadData(Span) 50x alloc = {spanAllocDelta:N0} B, reuses = {snap.PooledBufferReuses}, retained = {snap.PooledBufferRetainedBytes:N0} B");
        }

        [Fact]
        public void BundleFileAndAssetsManager_WithTightMemoryBudget_SpillsToDiskAndProducesIdenticalAssets()
        {
            var fixture6000 = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var fixtureLzma = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture");

            // Reference unbounded load.
            int expectedObjectsLz4;
            int expectedObjectsLzma;
            using (var baseline = new AssetsManager())
            {
                baseline.LoadFiles(fixture6000);
                expectedObjectsLz4 = baseline.assetsFileList.Sum(static f => f.Objects.Count);
            }
            using (var baselineLzma = new AssetsManager())
            {
                baselineLzma.LoadFiles(fixtureLzma);
                expectedObjectsLzma = baselineLzma.assetsFileList.Sum(static f => f.Objects.Count);
            }

            // Tight 32 KiB decompression budget forces disk-backed temporary stream spillover on both LZ4 and LZMA bundles.
            var tightPolicy = new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 32 * 1024,
                MaxReadBufferPoolBytes = 64 * 1024,
                MaxCpuConcurrency = 2,
                MaxIoConcurrency = 2
            };
            using var tracker = new MemoryBudgetTracker(tightPolicy);

            using (var constrained = new AssetsManager { MemoryBudget = tracker })
            {
                constrained.LoadFiles(fixture6000);
                int actualObjects = constrained.assetsFileList.Sum(static f => f.Objects.Count);
                Assert.Equal(expectedObjectsLz4, actualObjects);
                Assert.True(constrained.bundleStreams.Count > 0, "Tight decompression budget should spill bundle payload to disk-backed stream.");
            }

            using (var constrainedLzma = new AssetsManager { MemoryBudget = tracker })
            {
                constrainedLzma.LoadFiles(fixtureLzma);
                int actualObjects = constrainedLzma.assetsFileList.Sum(static f => f.Objects.Count);
                Assert.Equal(expectedObjectsLzma, actualObjects);
            }

            var snap = tracker.GetSnapshot();
            Assert.Equal(0, snap.CurrentReservedBytes);
            Assert.Equal(0, snap.ActiveLeases);
            Assert.Equal(0, snap.ActiveCpuWork);
            Assert.Equal(0, snap.ActiveIoWork);
            Assert.True(snap.PeakReservedBytes <= tightPolicy.EffectiveMaxTotalMemoryBytes);
            Assert.True(snap.CategoryUsage[MemoryBudgetCategory.Decompression].PeakReservedBytes <= tightPolicy.MaxDecompressionMemoryBytes);
        }

        [Fact]
        public async Task BundleFileAndAssetsManager_WithSingleConcurrentLeaseAndTightTotalBudget_NeverDeadlocks()
        {
            var fixture6000 = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            int expectedObjects;
            using (var baseline = new AssetsManager())
            {
                baseline.LoadFiles(fixture6000);
                expectedObjects = baseline.assetsFileList.Sum(static f => f.Objects.Count);
            }

            // 1. Single concurrent memory lease (MaxMemoryConcurrentLeases = 1) + tight MaxTotalMemoryBytes
            // previously deadlocked on nested blocks-info buffers; must complete promptly.
            var singleLeasePolicy = new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 16 * 1024,
                MaxReadBufferPoolBytes = 16 * 1024,
                MaxTotalMemoryBytes = 16 * 1024,
                MaxCpuConcurrency = 1,
                MaxIoConcurrency = 1,
                MaxMemoryConcurrentLeases = 1
            };
            using (var singleTracker = new MemoryBudgetTracker(singleLeasePolicy))
            {
                await Task.Run(() =>
                {
                    using var manager = new AssetsManager { MemoryBudget = singleTracker };
                    manager.LoadFiles(fixture6000);
                    Assert.Equal(expectedObjects, manager.assetsFileList.Sum(static f => f.Objects.Count));
                }).WaitAsync(TimeSpan.FromSeconds(15));

                var singleSnap = singleTracker.GetSnapshot();
                Assert.Equal(0, singleSnap.CurrentReservedBytes);
                Assert.Equal(0, singleSnap.ActiveLeases);
            }

            // 2. Multi-bundle parallel load across 4 distinct-named real Unity LZ4 bundles inside one AssetsManager
            // plus 6 concurrent AssetsManager workers sharing the same tight tracker (MaxIoConcurrency > MaxMemoryConcurrentLeases)
            // must complete without hold-and-wait deadlock.
            var singleManagerBundles = new[]
            {
                UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"),
                UnityFixtureCorpus.File("6000.5/StandaloneWindows64/sprites"),
                UnityFixtureCorpus.File("6000.0/StandaloneWindows64/hdr-terrain"),
                UnityFixtureCorpus.File("6000.0/StandaloneWindows64/video")
            };

            var concurrentPolicy = new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 24 * 1024,
                MaxReadBufferPoolBytes = 24 * 1024,
                MaxTotalMemoryBytes = 32 * 1024,
                MaxCpuConcurrency = 4,
                MaxIoConcurrency = 4,
                MaxMemoryConcurrentLeases = 2
            };
            using var concurrentTracker = new MemoryBudgetTracker(concurrentPolicy);

            await Task.Run(() =>
            {
                using var manager = new AssetsManager { MemoryBudget = concurrentTracker };
                manager.LoadFiles(singleManagerBundles);
                Assert.Equal(singleManagerBundles.Length, manager.assetsFileList.Count);
                Assert.True(manager.assetsFileList.Sum(static f => f.Objects.Count) > expectedObjects);
            }).WaitAsync(TimeSpan.FromSeconds(20));

            var sharedTrackerBundles = new[]
            {
                UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"),
                UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture"),
                UnityFixtureCorpus.File("6000.0/fixture/StandaloneWindows64/lz4/fixture"),
                UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"),
                UnityFixtureCorpus.File("2021.3/fixture/StandaloneWindows64/lz4/fixture"),
                UnityFixtureCorpus.File("2020.3/fixture/StandaloneWindows64/lz4/fixture")
            };

            var parallelLoads = sharedTrackerBundles.Select(path => Task.Run(() =>
            {
                using var manager = new AssetsManager { MemoryBudget = concurrentTracker };
                manager.LoadFiles(path);
                return manager.assetsFileList.Sum(static f => f.Objects.Count);
            })).ToArray();

            var counts = await Task.WhenAll(parallelLoads).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.All(counts, c => Assert.True(c > 0));

            var snap = concurrentTracker.GetSnapshot();
            Assert.Equal(0, snap.CurrentReservedBytes);
            Assert.Equal(0, snap.ActiveLeases);
            Assert.Equal(0, snap.ActiveCpuWork);
            Assert.Equal(0, snap.ActiveIoWork);
        }

        [Fact]
        public async Task MemoryBudgetTracker_ConcurrentGrantAndCancellationRace_NeverLeaksLeasesOrHangs()
        {
            var policy = new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 1024,
                MaxTotalMemoryBytes = 1024,
                MaxCpuConcurrency = 1,
                MaxIoConcurrency = 1,
                MaxMemoryConcurrentLeases = 1
            };

            using var tracker = new MemoryBudgetTracker(policy);

            for (int iter = 0; iter < 100; iter++)
            {
                var holder = await tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression);
                using var cts = new CancellationTokenSource();
                var contender = tracker.AcquireAsync(1024, MemoryBudgetCategory.Decompression, WorkPriority.Interactive, cts.Token).AsTask();

                // Race lease release against cancellation concurrently.
                var releaseTask = Task.Run(() => holder.Dispose());
                var cancelTask = Task.Run(() => cts.Cancel());
                await Task.WhenAll(releaseTask, cancelTask).WaitAsync(TimeSpan.FromSeconds(5));

                try
                {
                    using var won = await contender.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException)
                {
                    // Expected on iterations where cancellation won the race.
                }

                // Same race on CPU concurrency lane.
                var cpuHolder = await tracker.AcquireCpuSlotAsync();
                using var cpuCts = new CancellationTokenSource();
                var cpuContender = tracker.AcquireCpuSlotAsync(WorkPriority.Interactive, cpuCts.Token).AsTask();
                await Task.WhenAll(
                    Task.Run(() => cpuHolder.Dispose()),
                    Task.Run(() => cpuCts.Cancel())).WaitAsync(TimeSpan.FromSeconds(5));

                try
                {
                    using var wonCpu = await cpuContender.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException)
                {
                }
            }

            var finalSnap = tracker.GetSnapshot();
            Assert.Equal(0, finalSnap.CurrentReservedBytes);
            Assert.Equal(0, finalSnap.ActiveLeases);
            Assert.Equal(0, finalSnap.ActiveCpuWork);
            Assert.Equal(0, finalSnap.ActiveIoWork);
        }

        [Fact]
        public void OperationResumeCheckpoint_SavesLoadsAndValidatesResumablePartialProgress()
        {
            var tempRoot = CreateTempDirectory("resume_checkpoint");
            try
            {
                var cpPath = Path.Combine(tempRoot, "checkpoint.json");
                var cp = new OperationResumeCheckpoint
                {
                    OperationId = "batch-index",
                    InputFingerprint = "sha256:abc123",
                    SchemaOrDecoderVersion = "s16-d1.0",
                    TotalItems = 3,
                    CompletedItemDigests = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["bundle_a.unity3d"] = "hash_a",
                        ["bundle_b.unity3d"] = "hash_b"
                    }
                };
                cp.SaveAtomic(cpPath);

                Assert.True(OperationResumeCheckpoint.TryLoad(cpPath, out var loaded));
                Assert.NotNull(loaded);
                Assert.True(loaded!.CanResumeFor("batch-index", "sha256:abc123", "s16-d1.0"));
                Assert.False(loaded.CanResumeFor("batch-index", "sha256:changed", "s16-d1.0"));
                Assert.False(loaded.CanResumeFor("batch-index", "sha256:abc123", "s16-d2.0"));
                Assert.True(loaded.IsItemCompleted("bundle_a.unity3d", "hash_a"));
                Assert.False(loaded.IsItemCompleted("bundle_a.unity3d", "hash_modified"));
                Assert.False(loaded.IsItemCompleted("bundle_c.unity3d", "hash_c"));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        // =========================================================================
        // 4. Composite Cache Keys, Selective Invalidation & Incremental Session Diffing
        // =========================================================================

        [Fact]
        public void CompositeCacheKey_ChangesAcrossFileIdentityContentSchemaAndDecoderVersions()
        {
            var v1 = new CacheKeyVersion(indexSchemaVersion: 16, decoderVersion: "1.0");
            var v1DecoderBump = new CacheKeyVersion(indexSchemaVersion: 16, decoderVersion: "2.0");
            var v2SchemaBump = new CacheKeyVersion(indexSchemaVersion: 17, decoderVersion: "1.0");

            var baseKey = CacheLifecycleManager.ComputeCompositeKey("data/bundle_a.unity3d", "len:100|sha256:aaaa", v1, CacheArtifactKind.Preview, "thumb:128");
            var sameKey = CacheLifecycleManager.ComputeCompositeKey("data/bundle_a.unity3d", "len:100|sha256:aaaa", v1, CacheArtifactKind.Preview, "thumb:128");
            var pathChanged = CacheLifecycleManager.ComputeCompositeKey("data/bundle_b.unity3d", "len:100|sha256:aaaa", v1, CacheArtifactKind.Preview, "thumb:128");
            var contentChanged = CacheLifecycleManager.ComputeCompositeKey("data/bundle_a.unity3d", "len:100|sha256:bbbb", v1, CacheArtifactKind.Preview, "thumb:128");
            var decoderChanged = CacheLifecycleManager.ComputeCompositeKey("data/bundle_a.unity3d", "len:100|sha256:aaaa", v1DecoderBump, CacheArtifactKind.Preview, "thumb:128");
            var schemaChanged = CacheLifecycleManager.ComputeCompositeKey("data/bundle_a.unity3d", "len:100|sha256:aaaa", v2SchemaBump, CacheArtifactKind.Preview, "thumb:128");
            var kindChanged = CacheLifecycleManager.ComputeCompositeKey("data/bundle_a.unity3d", "len:100|sha256:aaaa", v1, CacheArtifactKind.Index, "thumb:128");

            Assert.Equal(baseKey.Digest, sameKey.Digest);
            Assert.NotEqual(baseKey.Digest, pathChanged.Digest);
            Assert.NotEqual(baseKey.Digest, contentChanged.Digest);
            Assert.NotEqual(baseKey.Digest, decoderChanged.Digest);
            Assert.NotEqual(baseKey.Digest, schemaChanged.Digest);
            Assert.NotEqual(baseKey.Digest, kindChanged.Digest);
        }

        [Fact]
        public void IncrementalSessionDiffingAndSelectiveInvalidation_HandlesEditAddRemoveMoveDuplicateAndVersionBump()
        {
            var tempRoot = CreateTempDirectory("incremental_diff_invalidation");
            try
            {
                var projectDir = Path.Combine(tempRoot, "ProjectA");
                var relocatedDir = Path.Combine(tempRoot, "ProjectA_Relocated");
                var cacheDir = Path.Combine(tempRoot, "IndexCache");
                Directory.CreateDirectory(projectDir);
                Directory.CreateDirectory(cacheDir);

                var bytesAlpha = SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (1, "alpha", "alpha-v1") }, out _);
                var bytesBeta = SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (2, "beta", "beta-v1") }, out _);
                var bytesGamma = SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (3, "gamma", "gamma-v1") }, out _);
                var bytesDelta = SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (4, "delta", "delta-v1") }, out _);

                var alphaPath = Path.Combine(projectDir, "alpha.assets");
                var betaPath = Path.Combine(projectDir, "beta.assets");
                var gammaPath = Path.Combine(projectDir, "gamma.assets");
                var deltaPath = Path.Combine(projectDir, "delta.assets");
                File.WriteAllBytes(alphaPath, bytesAlpha);
                File.WriteAllBytes(betaPath, bytesBeta);
                File.WriteAllBytes(gammaPath, bytesGamma);
                File.WriteAllBytes(deltaPath, bytesDelta);

                // Session 1 snapshot + index + cached artifacts (Index + Preview) for all 4 files.
                var session1Files = CacheLifecycleManager.CaptureDirectoryFileStates(projectDir, computeFullSha256: true);
                Assert.Equal(4, session1Files.Count);

                var scan1 = ProjectScanner.ScanFolder(projectDir);
                using var cache = new SQLiteProjectIndexCache(cacheDir);
                var sig1 = cache.GetFolderSignature(scan1);

                var handles1 = new List<AssetHandle>
                {
                    CreateHandle("alpha.assets", alphaPath, 1, "alpha"),
                    CreateHandle("beta.assets", betaPath, 2, "beta"),
                    CreateHandle("gamma.assets", gammaPath, 3, "gamma"),
                    CreateHandle("delta.assets", deltaPath, 4, "delta")
                };
                Assert.True(cache.SaveIndexCache(projectDir, sig1, scan1, "6000.5.10f1", handles1, markIndexingCompleted: true));

                var ver1 = new CacheKeyVersion(SQLiteProjectIndexCache.SemanticSchemaVersion, "1.0");
                var keysByName = new Dictionary<string, (CompositeCacheKey IndexKey, CompositeCacheKey PreviewKey)>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in session1Files)
                {
                    var fp = CacheLifecycleManager.ComputeContentFingerprint(f.FileSize, f.LastWriteUtcTicks, f.ContentSha256);
                    var idxKey = CacheLifecycleManager.ComputeCompositeKey(f.RelativePath, fp, ver1, CacheArtifactKind.Index);
                    var prevKey = CacheLifecycleManager.ComputeCompositeKey(f.RelativePath, fp, ver1, CacheArtifactKind.Preview, "thumb");
                    keysByName[f.RelativePath] = (idxKey, prevKey);
                    Assert.True(CacheLifecycleManager.UpsertArtifactEntry(cache, projectDir, sig1, idxKey, Encoding.UTF8.GetBytes("idx:" + f.RelativePath)));
                    Assert.True(CacheLifecycleManager.UpsertArtifactEntry(cache, projectDir, sig1, prevKey, Encoding.UTF8.GetBytes("prev:" + f.RelativePath)));
                }

                // Verify project relocation detection before mutating files.
                Directory.CreateDirectory(relocatedDir);
                foreach (var f in session1Files)
                {
                    File.Copy(f.FullPath, Path.Combine(relocatedDir, f.RelativePath));
                }
                var relocatedFiles = CacheLifecycleManager.CaptureDirectoryFileStates(relocatedDir, computeFullSha256: true);
                var relocationPlan = CacheLifecycleManager.ComputeIncrementalFilePlan(session1Files, relocatedFiles, projectDir, relocatedDir);
                Assert.True(relocationPlan.ProjectRelocated);
                Assert.Equal(4, relocationPlan.UntouchedFilesSkippedCount);
                Assert.False(relocationPlan.RequiresAnyWork);

                // Now mutate Session 2:
                // - alpha.assets: UNTOUCHED
                // - beta.assets: MODIFIED
                // - gamma.assets: MOVED/RENAMED -> moved/gamma_renamed.assets
                // - delta.assets: REMOVED
                // - epsilon.assets: ADDED
                // - alpha_copy.assets: DUPLICATE of alpha.assets
                var bytesBetaV2 = SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (2, "beta", "beta-v2-modified-content") }, out _);
                var bytesEpsilon = SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (5, "epsilon", "epsilon-brand-new") }, out _);
                File.WriteAllBytes(betaPath, bytesBetaV2);
                Directory.CreateDirectory(Path.Combine(projectDir, "moved"));
                File.Move(gammaPath, Path.Combine(projectDir, "moved", "gamma_renamed.assets"));
                File.Delete(deltaPath);
                File.WriteAllBytes(Path.Combine(projectDir, "epsilon.assets"), bytesEpsilon);
                File.Copy(alphaPath, Path.Combine(projectDir, "alpha_copy.assets"));

                var session2Files = CacheLifecycleManager.CaptureDirectoryFileStates(projectDir, computeFullSha256: true);
                var plan = CacheLifecycleManager.ComputeIncrementalFilePlan(session1Files, session2Files, projectDir, projectDir);

                Assert.Single(plan.UnchangedFiles);
                Assert.Equal("alpha.assets", plan.UnchangedFiles[0].RelativePath, ignoreCase: true);

                Assert.Single(plan.ModifiedFiles);
                Assert.Equal("beta.assets", plan.ModifiedFiles[0].RelativePath, ignoreCase: true);

                Assert.Single(plan.RemovedFiles);
                Assert.Equal("delta.assets", plan.RemovedFiles[0].RelativePath, ignoreCase: true);

                Assert.Single(plan.MovedFiles);
                Assert.Equal("gamma.assets", plan.MovedFiles[0].PreviousRelativePath, ignoreCase: true);
                Assert.Equal("moved/gamma_renamed.assets", plan.MovedFiles[0].CurrentRelativePath, ignoreCase: true);

                // Added contains epsilon.assets and alpha_copy.assets (duplicate of untouched alpha).
                Assert.Equal(2, plan.AddedFiles.Count);
                Assert.Contains(plan.AddedFiles, f => f.RelativePath.Equals("epsilon.assets", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(plan.AddedFiles, f => f.RelativePath.Equals("alpha_copy.assets", StringComparison.OrdinalIgnoreCase));

                // Duplicate group detects alpha.assets + alpha_copy.assets!
                Assert.Single(plan.DuplicateGroups);
                Assert.Equal(2, plan.DuplicateGroups[0].RelativePaths.Count);

                // Untouched alpha.assets is NOT in FilesRequiringReindex.
                Assert.DoesNotContain(plan.FilesRequiringReindex, f => f.RelativePath.Equals("alpha.assets", StringComparison.OrdinalIgnoreCase));

                // Apply selective file invalidation against SQLite cache.
                var invResult = CacheLifecycleManager.InvalidateSelectively(cache, projectDir, sig1, filePlan: plan);
                Assert.Equal(4, invResult.RemovedArtifactEntries); // beta (2) + delta (2)
                Assert.Equal(2, invResult.RemappedMovedEntries);   // gamma -> moved/gamma_renamed (Index + Preview)
                Assert.Equal(4, invResult.RetainedArtifactEntries); // alpha (2) + moved/gamma (2)

                // Untouched alpha.assets artifacts remain valid hits; beta & delta are misses; moved gamma resolves under new path!
                Assert.True(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig1, keysByName["alpha.assets"].IndexKey, out var alphaHit));
                Assert.NotNull(alphaHit);
                Assert.False(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig1, keysByName["beta.assets"].IndexKey, out _));
                Assert.False(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig1, keysByName["delta.assets"].IndexKey, out _));

                var gammaNewState = session2Files.Single(f => f.RelativePath.Equals("moved/gamma_renamed.assets", StringComparison.OrdinalIgnoreCase));
                var gammaFp = CacheLifecycleManager.ComputeContentFingerprint(gammaNewState.FileSize, gammaNewState.LastWriteUtcTicks, gammaNewState.ContentSha256);
                var gammaMovedKey = CacheLifecycleManager.ComputeCompositeKey(gammaNewState.RelativePath, gammaFp, ver1, CacheArtifactKind.Index);
                Assert.True(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig1, gammaMovedKey, out var gammaHit));
                Assert.NotNull(gammaHit);

                // Decoder version bump scoped ONLY to Preview invalidates Preview entries while preserving Index entries!
                var verDecoderBump = new CacheKeyVersion(SQLiteProjectIndexCache.SemanticSchemaVersion, "2.0");
                var previewOnlyInv = CacheLifecycleManager.InvalidateSelectively(
                    cache,
                    projectDir,
                    sig1,
                    currentVersion: verDecoderBump,
                    artifactKindFilter: CacheArtifactKind.Preview);
                Assert.Equal(2, previewOnlyInv.RemovedArtifactEntries); // alpha preview + gamma preview
                Assert.Equal(2, previewOnlyInv.RetainedArtifactEntries); // alpha index + gamma index kept intact!
                Assert.True(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig1, keysByName["alpha.assets"].IndexKey, out _));
                Assert.False(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig1, keysByName["alpha.assets"].PreviewKey, out _));

                // Schema version bump across all artifacts invalidates remaining v16 entries cleanly.
                var verSchemaBump = new CacheKeyVersion(SQLiteProjectIndexCache.SemanticSchemaVersion + 1, "2.0");
                var schemaInv = CacheLifecycleManager.InvalidateSelectively(cache, projectDir, sig1, currentVersion: verSchemaBump);
                Assert.Equal(2, schemaInv.RemovedArtifactEntries);
                Assert.Equal(0, schemaInv.RetainedArtifactEntries);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        // =========================================================================
        // 5. Transactional Schema Migration & Corrupt SQLite Index Recovery
        // =========================================================================

        [Fact]
        public void TransactionalSchemaMigration_CommitsOnSuccessAndRollsBackAtomicallyOnFailure()
        {
            var tempRoot = CreateTempDirectory("tx_schema_migration");
            try
            {
                var dbPath = Path.Combine(tempRoot, "migration_test.db");

                // Failing migration 0 -> 1 -> 2 where step 2 throws must roll back step 1 atomically!
                var failingSteps = new[]
                {
                    new CacheSchemaMigrationStep(0, 1, "Create CustomMeta table", (conn, tx) =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "CREATE TABLE CustomMeta (Id INTEGER PRIMARY KEY, Label TEXT NOT NULL); INSERT INTO CustomMeta (Id, Label) VALUES (1, 'v1');";
                        cmd.ExecuteNonQuery();
                    }),
                    new CacheSchemaMigrationStep(1, 2, "Simulated crash during v2 migration", (_, _) =>
                    {
                        throw new InvalidOperationException("Simulated I/O failure mid-migration.");
                    })
                };

                var failedResult = CacheLifecycleManager.RunTransactionalMigration(dbPath, targetVersion: 2, failingSteps);
                Assert.False(failedResult.Migrated);
                Assert.True(failedResult.RolledBackOnError);
                Assert.Equal(0, failedResult.InitialVersion);
                Assert.Equal(0, failedResult.FinalVersion);
                Assert.Contains("Simulated I/O failure", failedResult.ErrorMessage);

                // Verify CustomMeta table was rolled back completely (does NOT exist).
                using (var checkConn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath))
                using (var checkCmd = checkConn.CreateCommand())
                {
                    checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'CustomMeta';";
                    Assert.Equal(0L, Convert.ToInt64(checkCmd.ExecuteScalar()));
                }

                // Now run a valid 0 -> 1 -> 2 migration -> succeeds atomically!
                var validSteps = new[]
                {
                    failingSteps[0],
                    new CacheSchemaMigrationStep(1, 2, "Add Revision column", (conn, tx) =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "ALTER TABLE CustomMeta ADD COLUMN Revision INTEGER NOT NULL DEFAULT 2;";
                        cmd.ExecuteNonQuery();
                    })
                };

                var okResult = CacheLifecycleManager.RunTransactionalMigration(dbPath, targetVersion: 2, validSteps);
                Assert.True(okResult.Migrated);
                Assert.False(okResult.RolledBackOnError);
                Assert.Equal(0, okResult.InitialVersion);
                Assert.Equal(2, okResult.FinalVersion);
                Assert.Equal(2, okResult.AppliedStepCount);

                // Re-running at target version is an idempotent no-op.
                var noopResult = CacheLifecycleManager.RunTransactionalMigration(dbPath, targetVersion: 2, validSteps);
                Assert.False(noopResult.Migrated);
                Assert.Equal(2, noopResult.FinalVersion);
                Assert.Equal(0, noopResult.AppliedStepCount);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void VerifyAndRecoverDatabase_DetectsTruncatedCorruptAndSchemaMismatchedDbsAndRebuildsCleanly()
        {
            var tempRoot = CreateTempDirectory("corrupt_db_recovery");
            try
            {
                var projectDir = Path.Combine(tempRoot, "Project");
                var cacheDir = Path.Combine(tempRoot, "IndexCache");
                Directory.CreateDirectory(projectDir);
                Directory.CreateDirectory(cacheDir);

                using var cache = new SQLiteProjectIndexCache(cacheDir);
                cache.EnsureInitialized(projectDir);
                var dbPath = cache.GetDbPath(projectDir);

                // 1. Healthy DB passes integrity_check & schema check.
                var healthy = CacheLifecycleManager.VerifyAndRecoverDatabase(cache, projectDir);
                Assert.True(healthy.WasHealthy);
                Assert.False(healthy.WasRecovered);
                Assert.True(healthy.IntegrityCheckPassed);
                Assert.True(healthy.SchemaConsistent);
                Assert.Equal("ok", healthy.IntegrityCheckDetail);

                // 2. Truncated DB -> quarantined & cleanly rebuilt.
                cache.ReleaseReadConnections();
                SqliteConnection.ClearAllPools();
                File.WriteAllBytes(dbPath, Encoding.ASCII.GetBytes("SQLite format 3\0TRUNCATED"));

                var truncatedRecovery = CacheLifecycleManager.VerifyAndRecoverDatabase(cache, projectDir, quarantineCorruptFiles: true);
                Assert.False(truncatedRecovery.WasHealthy);
                Assert.True(truncatedRecovery.WasRecovered);
                Assert.True(truncatedRecovery.RebuiltSuccessfully);
                Assert.NotEmpty(truncatedRecovery.QuarantinedFiles);
                Assert.All(truncatedRecovery.QuarantinedFiles, q => Assert.True(File.Exists(q)));

                // Verify rebuilt DB is now healthy!
                var postTruncHealthy = CacheLifecycleManager.VerifyAndRecoverDatabase(cache, projectDir);
                Assert.True(postTruncHealthy.WasHealthy);

                // 3. Schema mismatch (corrupted CacheSchema version + dropped required table) -> detected & rebuilt!
                using (var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath))
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE CacheSchema SET Value = '999' WHERE Key = 'SemanticSchemaVersion';";
                    cmd.ExecuteNonQuery();
                }
                cache.ReleaseReadConnections();
                SqliteConnection.ClearAllPools();

                var schemaRecovery = CacheLifecycleManager.VerifyAndRecoverDatabase(cache, projectDir, quarantineCorruptFiles: true);
                Assert.False(schemaRecovery.WasHealthy);
                Assert.False(schemaRecovery.SchemaConsistent);
                Assert.True(schemaRecovery.WasRecovered);
                Assert.True(schemaRecovery.RebuiltSuccessfully);

                // 4. Boundary escape attempt outside cacheRoot is refused without modifying the outside file.
                var outsideDb = Path.Combine(tempRoot, "outside.db");
                File.WriteAllText(outsideDb, "do-not-touch");
                var refused = CacheLifecycleManager.VerifyAndRecoverDatabaseByPath(outsideDb, cacheDir, cache);
                Assert.False(refused.WasHealthy);
                Assert.False(refused.WasRecovered);
                Assert.Equal("do-not-touch", File.ReadAllText(outsideDb));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        // =========================================================================
        // 6. Automatic Disk-Budget & Retention Cleanup
        // =========================================================================

        [Fact]
        public void EnforceDiskBudget_PrunesExpiredAndLruEntriesAndVacuumsSqliteToMeetBudget()
        {
            var tempRoot = CreateTempDirectory("disk_budget_cleanup");
            try
            {
                var projectDir = Path.Combine(tempRoot, "Project");
                var indexCacheDir = Path.Combine(tempRoot, "IndexCache");
                var previewCacheDir = Path.Combine(tempRoot, "PreviewCache");
                var decompressedDir = Path.Combine(tempRoot, "DecompressedCache");
                Directory.CreateDirectory(projectDir);
                Directory.CreateDirectory(indexCacheDir);
                Directory.CreateDirectory(previewCacheDir);
                Directory.CreateDirectory(decompressedDir);

                var srcPath = Path.Combine(projectDir, "level0");
                File.WriteAllBytes(srcPath, SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (10, "a", "data") }, out _));
                var scan = ProjectScanner.ScanFolder(projectDir);

                using var cache = new SQLiteProjectIndexCache(indexCacheDir);
                var sig = cache.GetFolderSignature(scan);
                Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "6000.5.10f1", new[] { CreateHandle("level0", srcPath, 10, "a") }, markIndexingCompleted: true));

                var baseNow = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
                var ver = new CacheKeyVersion(SQLiteProjectIndexCache.SemanticSchemaVersion, "1.0");

                // Insert 10 large artifact entries (incompressible pseudo-random 64 KiB each = ~640 KiB in SQLite):
                // - 3 expired (45 days old)
                // - 7 recent (1..7 days old)
                var rng = new Random(1337);
                for (int i = 0; i < 10; i++)
                {
                    var blob = new byte[64 * 1024];
                    rng.NextBytes(blob);
                    var key = CacheLifecycleManager.ComputeCompositeKey($"file_{i:D2}.bundle", $"len:65536|sha256:{i:X64}", ver, CacheArtifactKind.Preview, "thumb");
                    var ts = i < 3 ? baseNow.AddDays(-45 + i) : baseNow.AddDays(-(10 - i));
                    Assert.True(CacheLifecycleManager.UpsertArtifactEntry(cache, projectDir, sig, key, blob, utcNow: ts));
                }

                // Also add an expired decompressed bundle directory + orphan temp file.
                var oldBundleDir = Path.Combine(decompressedDir, "scope", "old_bundle");
                Directory.CreateDirectory(oldBundleDir);
                var oldBlocksPath = Path.Combine(oldBundleDir, "blocks.bin");
                File.WriteAllBytes(oldBlocksPath, new byte[128 * 1024]);
                File.SetLastWriteTimeUtc(oldBlocksPath, baseNow.AddDays(-40));
                Directory.SetLastWriteTimeUtc(oldBundleDir, baseNow.AddDays(-40));

                var orphanTmp = Path.Combine(indexCacheDir, "leftover.tmp");
                File.WriteAllBytes(orphanTmp, new byte[4096]);

                var policy = new CacheDiskBudgetPolicy
                {
                    MaxDiskCacheBytes = 960 * 1024, // 960 KiB budget (room for newest entries above ~632 KiB post-VACUUM schema floor with secondary indexes, well below 1.42 MiB initial size)
                    MaxRetentionAge = TimeSpan.FromDays(30),
                    HighWaterRatio = 0.85,
                    RunVacuumOnReclaim = true,
                    UtcNowProvider = () => baseNow
                };

                var cleanup = CacheLifecycleManager.EnforceDiskBudget(
                    cache,
                    policy,
                    indexCacheRoot: indexCacheDir,
                    previewCacheRoot: previewCacheDir,
                    decompressedCacheRoot: decompressedDir);

                Assert.True(cleanup.BytesBefore > policy.MaxDiskCacheBytes);
                Assert.Equal(3, cleanup.ExpiredArtifactEntriesRemoved);
                Assert.True(cleanup.LruArtifactEntriesRemoved > 0);
                Assert.True(cleanup.LruArtifactEntriesRemoved < 7, "LRU eviction should keep the most recent entries once within disk budget.");
                Assert.Equal(1, cleanup.RemovedDecompressedBundleDirs);
                Assert.Equal(1, cleanup.RemovedOrphanTempFiles);
                Assert.True(cleanup.VacuumedDatabases >= 1);
                Assert.True(cleanup.ReclaimedBytes > 0);
                Assert.True(cleanup.BytesAfter <= policy.MaxDiskCacheBytes, $"Expected post-cleanup cache bytes ({cleanup.BytesAfter}) <= budget ({policy.MaxDiskCacheBytes}).");
                Assert.True(cleanup.WithinBudget);
                Assert.False(File.Exists(orphanTmp));
                Assert.False(Directory.Exists(oldBundleDir));

                // Newest entry (file_09) survives while expired entry (file_00) was pruned.
                var expiredKey = CacheLifecycleManager.ComputeCompositeKey("file_00.bundle", $"len:65536|sha256:{0:X64}", ver, CacheArtifactKind.Preview, "thumb");
                var newestKey = CacheLifecycleManager.ComputeCompositeKey("file_09.bundle", $"len:65536|sha256:{9:X64}", ver, CacheArtifactKind.Preview, "thumb");
                Assert.False(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig, expiredKey, out _, utcNow: baseNow));
                Assert.True(CacheLifecycleManager.TryLoadArtifactEntry(cache, projectDir, sig, newestKey, out _, utcNow: baseNow));

                _output.WriteLine(cleanup.Summary);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        // =========================================================================
        // 7. Reproducible Benchmark & Memory-Regression Suite on Real Unity Fixtures
        // =========================================================================

        [Fact]
        public void PerformanceBenchmarkSuite_RunsEndToEndOnRealUnityFixturesVerifiesIntegrityAndComparesBaseline()
        {
            var tempRoot = CreateTempDirectory("perf_benchmark_e2e");
            try
            {
                var fixture6000Dir = Path.GetDirectoryName(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"))!;
                var fixture2022Dir = Path.GetDirectoryName(UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"))!;

                var report6000 = PerformanceBenchmarkSuite.Run(new BenchmarkScenarioOptions
                {
                    ScenarioName = "unity-6000.5-lz4",
                    Scale = BenchmarkScalePreset.Small,
                    DatasetDirectory = fixture6000Dir,
                    WarmupIterations = 1,
                    MeasuredIterations = 2,
                    IncludeBatchExport = true,
                    MaxBatchExportAssets = 32,
                    MemoryBudgetPolicy = MemoryBudgetPolicy.Default,
                    WorkingDirectory = tempRoot
                });

                Assert.True(report6000.IsValid, report6000.Integrity.FailureReason);
                Assert.True(report6000.PerformanceRecorded);
                Assert.True(report6000.Integrity.Passed);
                Assert.True(report6000.Integrity.VerifiedBeforeRecording);
                Assert.True(report6000.Integrity.ColdIndexedAssetCount > 0);
                Assert.Equal(report6000.Integrity.ColdIndexedAssetCount, report6000.Integrity.WarmIndexedAssetCount);
                Assert.True(report6000.Integrity.ExportedFileCount > 0);
                Assert.True(report6000.Integrity.DecodedTextureCount > 0);
                Assert.False(string.IsNullOrWhiteSpace(report6000.Integrity.ExportedFilesChecksumSha256));

                // Environment & manifest metadata are populated and deterministic.
                Assert.False(string.IsNullOrWhiteSpace(report6000.Environment.OperatingSystem));
                Assert.False(string.IsNullOrWhiteSpace(report6000.Environment.DotNetRuntime));
                Assert.True(report6000.Environment.ProcessorCount >= 1);
                Assert.Equal(64, report6000.DatasetManifest.ManifestSha256.Length);
                Assert.True(report6000.DatasetManifest.FileCount >= 1);

                // Stage timings & memory telemetry are populated.
                Assert.NotNull(report6000.ColdOpenAndIndex);
                Assert.NotNull(report6000.WarmReopenFromCache);
                Assert.NotNull(report6000.QuerySearch);
                Assert.NotNull(report6000.BatchExport);
                Assert.NotNull(report6000.Memory);
                Assert.True(report6000.Memory!.PeakWorkingSetBytes > 0);
                Assert.True(report6000.Memory.TotalAllocatedBytes > 0);
                Assert.True(report6000.Memory.DiskCacheBytes > 0);

                // JSON export + roundtrip preserves full report faithfully.
                var reportPath = Path.Combine(tempRoot, "report_6000_5.json");
                report6000.WriteJson(reportPath);
                var roundtripped = BenchmarkRunReport.ReadJson(reportPath);
                Assert.Equal(report6000.DatasetManifest.ManifestSha256, roundtripped.DatasetManifest.ManifestSha256);
                Assert.Equal(report6000.Integrity.ExportedFilesChecksumSha256, roundtripped.Integrity.ExportedFilesChecksumSha256);
                Assert.Equal(report6000.ColdOpenAndIndex!.MedianMs, roundtripped.ColdOpenAndIndex!.MedianMs);

                // Baseline self-comparison passes with zero regressions.
                var tolerance = new BenchmarkRegressionTolerance
                {
                    MaxLatencyRatio = 1.25,
                    MinLatencyFloorMs = 5.0,
                    MaxAllocationRatio = 1.20,
                    MaxPeakWorkingSetRatio = 1.20,
                    MaxDiskCacheRatio = 1.20
                };
                var sameCompare = PerformanceBenchmarkSuite.CompareWithBaseline(report6000, roundtripped, tolerance);
                Assert.True(sameCompare.Passed, sameCompare.FailureReason);
                Assert.True(sameCompare.ManifestMatched);
                Assert.Empty(sameCompare.Regressions);

                // Simulated regression (2x latency + 2x memory allocation) is flagged cleanly.
                var regressedCandidate = new BenchmarkRunReport
                {
                    ScenarioName = report6000.ScenarioName,
                    IsValid = true,
                    PerformanceRecorded = true,
                    Environment = report6000.Environment,
                    DatasetManifest = report6000.DatasetManifest,
                    Integrity = report6000.Integrity,
                    ColdOpenAndIndex = new BenchmarkStageMetrics
                    {
                        StageName = report6000.ColdOpenAndIndex.StageName,
                        Iterations = report6000.ColdOpenAndIndex.Iterations,
                        MedianMs = Math.Max(report6000.ColdOpenAndIndex.MedianMs, 10.0) * 2.5,
                        AllocatedBytesMedian = Math.Max(report6000.ColdOpenAndIndex.AllocatedBytesMedian, 256 * 1024) * 2
                    },
                    WarmReopenFromCache = report6000.WarmReopenFromCache,
                    QuerySearch = report6000.QuerySearch,
                    BatchExport = report6000.BatchExport,
                    Memory = new BenchmarkMemoryMetrics
                    {
                        PeakWorkingSetBytes = report6000.Memory.PeakWorkingSetBytes * 2,
                        TotalAllocatedBytes = report6000.Memory.TotalAllocatedBytes * 2,
                        DiskCacheBytes = report6000.Memory.DiskCacheBytes
                    }
                };
                var regressionResult = PerformanceBenchmarkSuite.CompareWithBaseline(report6000, regressedCandidate, tolerance);
                Assert.False(regressionResult.Passed);
                Assert.Contains(regressionResult.Regressions, r => r.MetricName == "ColdOpenAndIndex.MedianMs");
                Assert.Contains(regressionResult.Regressions, r => r.MetricName == "Memory.PeakWorkingSetBytes");
                Assert.Contains(regressionResult.Regressions, r => r.MetricName == "Memory.TotalAllocatedBytes");

                // Second fixture (2022.3) produces a distinct manifest and is rejected when manifest match is required.
                var report2022 = PerformanceBenchmarkSuite.Run(new BenchmarkScenarioOptions
                {
                    ScenarioName = "unity-2022.3-lz4",
                    Scale = BenchmarkScalePreset.Small,
                    DatasetDirectory = fixture2022Dir,
                    WarmupIterations = 0,
                    MeasuredIterations = 1,
                    IncludeBatchExport = true,
                    MaxBatchExportAssets = 32,
                    WorkingDirectory = tempRoot
                });
                Assert.True(report2022.IsValid, report2022.Integrity.FailureReason);
                Assert.NotEqual(report6000.DatasetManifest.ManifestSha256, report2022.DatasetManifest.ManifestSha256);

                var mismatchCompare = PerformanceBenchmarkSuite.CompareWithBaseline(report6000, report2022, tolerance);
                Assert.False(mismatchCompare.Passed);
                Assert.False(mismatchCompare.ManifestMatched);

                // Integrity verification gate blocks recording performance when integrity fails.
                var failedIntegrityReport = PerformanceBenchmarkSuite.Run(new BenchmarkScenarioOptions
                {
                    ScenarioName = "unity-6000.5-integrity-fail",
                    DatasetDirectory = fixture6000Dir,
                    WarmupIterations = 0,
                    MeasuredIterations = 1,
                    IncludeBatchExport = false,
                    WorkingDirectory = tempRoot,
                    CustomIntegrityVerifier = _ => "Simulated decoded asset checksum mismatch"
                });
                Assert.False(failedIntegrityReport.IsValid);
                Assert.False(failedIntegrityReport.PerformanceRecorded);
                Assert.False(failedIntegrityReport.Integrity.Passed);
                Assert.True(failedIntegrityReport.Integrity.VerifiedBeforeRecording);
                Assert.Null(failedIntegrityReport.ColdOpenAndIndex);
                Assert.Null(failedIntegrityReport.Memory);

                var unverifiedCompare = PerformanceBenchmarkSuite.CompareWithBaseline(report6000, failedIntegrityReport, tolerance);
                Assert.False(unverifiedCompare.Passed);

                _output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unity 6000.5 benchmark: cold={report6000.ColdOpenAndIndex.MedianMs:0.##}ms, warm={report6000.WarmReopenFromCache!.MedianMs:0.##}ms ({report6000.ColdToWarmSpeedup:0.##}x), query={report6000.QuerySearch!.MedianMs:0.##}ms, export={report6000.BatchExport!.MedianMs:0.##}ms, peakWS={CacheObservabilityService.FormatBytes(report6000.Memory.PeakWorkingSetBytes)}, alloc={CacheObservabilityService.FormatBytes(report6000.Memory.TotalAllocatedBytes)}, cacheDisk={CacheObservabilityService.FormatBytes(report6000.Memory.DiskCacheBytes)}, pooledReuses={report6000.Memory.MemoryBudgetPooledReuses}"));
                _output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unity 2022.3 benchmark: cold={report2022.ColdOpenAndIndex!.MedianMs:0.##}ms, warm={report2022.WarmReopenFromCache!.MedianMs:0.##}ms, query={report2022.QuerySearch!.MedianMs:0.##}ms, export={report2022.BatchExport!.MedianMs:0.##}ms, assets={report2022.Integrity.ColdIndexedAssetCount}, textures={report2022.Integrity.DecodedTextureCount}"));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        // =========================================================================
        // Helpers
        // =========================================================================

        private static AssetHandle CreateHandle(string fileName, string originalPath, long pathId, string name)
        {
            var origin = AssetHandleOrigin.Intern(fileName, originalPath);
            return AssetHandle.CreateWithOrigin(
                origin,
                $"{fileName}#{pathId}",
                pathId,
                name,
                ClassIDType.TextAsset,
                container: string.Empty,
                byteStart: 0,
                byteSize: 64);
        }

        private static string CreateTempDirectory(string label)
        {
            var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_MemScale_{label}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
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
    }
}
