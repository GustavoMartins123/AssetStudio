#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using AssetStudio.Updates;
using FFmpegVideoPlayer.Core;
using Xunit;

namespace AssetStudio.Tests;

[CollectionDefinition("GlobalLoggerMutation", DisableParallelization = true)]
public sealed class GlobalLoggerMutationCollection
{
}

[Collection("GlobalLoggerMutation")]
public sealed class AsyncConcurrencyAndHazardRegressionTests
{
    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }

        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<(LoggerEvent Level, string Message)> Entries { get; } = new();
        public Action<LoggerEvent, string>? OnEntry { get; set; }

        public void Log(LoggerEvent loggerEvent, string message)
        {
            Entries.Enqueue((loggerEvent, message));
            OnEntry?.Invoke(loggerEvent, message);
        }
    }

    private sealed class BlockingSingleThreadedSynchronizationContext : SynchronizationContext
    {
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            // Intentionally never pumps queued continuations while the caller thread is blocked,
            // so any missing ConfigureAwait(false) deadlocks deterministically.
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            d(state);
        }
    }

    private sealed class RecordingTeardownHost : IResourceLifetimeTeardownHost
    {
        private readonly List<string> _events;
        private readonly ProjectSessionScope? _projectSessionScope;
        public RecordingTeardownHost(
            List<string> events,
            AssetLoadingService loadingService,
            MainWindowViewModel vm,
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            ProjectSessionScope? projectSessionScope = null)
        {
            _events = events;
            _projectSessionScope = projectSessionScope;
            LoadingService = loadingService;
            ViewModel = vm;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            AssemblyLoader = new AssemblyLoader();
            ProjectSessionCoordinatorService = new ProjectSessionCoordinatorService();
            PreviewResolutionCoordinatorService = new PreviewResolutionCoordinatorService();
        }

        public AssetLoadingService LoadingService { get; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public AssemblyLoader AssemblyLoader { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public ProjectSessionCoordinatorService ProjectSessionCoordinatorService { get; }
        public PreviewResolutionCoordinatorService PreviewResolutionCoordinatorService { get; }
        public ProjectSessionScope? ProjectSessionScope => _projectSessionScope;
        public WorkspaceScope? WorkspaceScope => null;
        public RenderDeviceScope? RenderDeviceScope => null;
        public ApplicationCompositionRoot? OwnedCompositionRoot => null;

        public void SnapshotAndSaveWorkspaceTabsIfReady() => _events.Add("snapshot-tabs");
        public void TeardownActiveProjectSession() => _events.Add("teardown-session");
        public void CancelLazySceneHierarchyOperations() => _events.Add("cancel-hierarchy");
        public void CancelProgressiveScan() => _events.Add("cancel-scan");
        public void CancelProjectAnalysis() => _events.Add("cancel-analysis");
        public void CancelPendingArenaCoalescedSort() => _events.Add("cancel-sort");
        public void CancelPendingPreview() => _events.Add("cancel-preview");
        public void CancelRequestCoordinators() => _events.Add("cancel-requests");
        public void CancelPreloader() => _events.Add("cancel-preloader");
        public void StopMediaAndTimersForNavigation() => _events.Add("stop-media");
        public void FlushAvatarPreviewSettingsSave() => _events.Add("flush-avatar-settings");
        public void CancelAdditionalTeardownWork() => _events.Add("cancel-additional");
        public void ClearPreviewAndAnimationCaches() => _events.Add("clear-preview-caches");
        public void TeardownWorkspaceAndPreviews() => _events.Add("teardown-workspace");
        public void DetachUiEventHandlersAndTimers() => _events.Add("detach-ui");
        public void DisposeMediaAndAudioServices() => _events.Add("dispose-media");
        public void ClearUiCollectionsAndSessionState() => _events.Add("clear-ui-state");
        public void RestoreStaticHooks() => _events.Add("restore-hooks");
        public void ClearAuxiliaryStaticCaches() => _events.Add("clear-static-caches");
        public void DisposeAuxiliaryRuntimes() => _events.Add("dispose-runtimes");
        public void DetachDataContext() => _events.Add("detach-datacontext");
    }

    private sealed class FakeAudioPreviewBackend : IAudioPreviewBackend
    {
        public string BackendName => "Fake";
        public string PlaybackFailureMessage => "Failed";
        public bool CanSeek => true;
        public bool IsPlaying { get; private set; }
        public bool IsEnded => false;
        public double PositionSeconds { get; private set; }
        public double DurationSeconds => 1.0;
        public event EventHandler? EndReached { add { } remove { } }
        public int LoadCount { get; private set; }

        public Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken)
        {
            LoadCount++;
            return Task.FromResult(true);
        }

        public Task<bool> PlayFromStartAsync(CancellationToken cancellationToken)
        {
            IsPlaying = true;
            return Task.FromResult(true);
        }

        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Stop() { IsPlaying = false; PositionSeconds = 0; }
        public void Restart() { IsPlaying = true; PositionSeconds = 0; }
        public void Seek(double seconds) => PositionSeconds = seconds;
        public void SetVolume(int volume) { }
        public void Dispose() { }
    }

    private static string LocateRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private static string FixtureBundlePath =>
        Path.Combine(LocateRepoRoot(), "AssetStudio.Tests", "Fixtures", "Unity", "2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");

    private static string FixtureAssetsPath =>
        Path.Combine(LocateRepoRoot(), "AssetStudio.Tests", "Fixtures", "Unity", "2022.3", "player-mono", "sharedassets0.assets");

    private static SemanticAssetRelations CreateSampleSemanticDelta(string prefix)
    {
        var delta = new SemanticAssetRelations();
        delta.MeshMaterials.Add(new SemanticMeshMaterialRelation(
            meshAssetId: $"{prefix}.assets#100",
            materialAssetId: $"{prefix}.assets#200",
            rendererAssetId: $"{prefix}.assets#300",
            rendererType: "MeshRenderer",
            subMeshIndex: 0,
            materialSlotIndex: 0,
            materialScore: 100));
        return delta;
    }

    [Fact]
    public async Task ResourceAccessCoordinator_SharedReadsParallel_WriteExclusive_IndependentKeysParallel_AndZeroIdleEntries()
    {
        var coordinator = new ResourceAccessCoordinator();
        const string keyA = "file:alpha";
        const string keyB = "file:beta";

        // Concurrent shared reads on the same key must proceed in parallel.
        using (var readersEntered = new CountdownEvent(4))
        {
            var readTasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                using var lease = await coordinator.AcquireReadAsync(keyA);
                readersEntered.Signal();
                Assert.True(readersEntered.Wait(TimeSpan.FromSeconds(5)));
            })).ToArray();
            await Task.WhenAll(readTasks);
        }
        Assert.Equal(0, coordinator.TrackedKeyCount);

        // Exclusive write lease blocks both readers and writers until released.
        using (var writeLease = await coordinator.AcquireWriteAsync(keyA))
        {
            var blockedReader = coordinator.AcquireReadAsync(keyA).AsTask();
            var blockedWriter = coordinator.AcquireWriteAsync(keyA).AsTask();
            await Task.Delay(40);
            Assert.False(blockedReader.IsCompleted);
            Assert.False(blockedWriter.IsCompleted);

            // Independent key B proceeds concurrently without global serialization.
            using (await coordinator.AcquireWriteAsync(keyB))
            {
                Assert.Equal(2, coordinator.TrackedKeyCount);
            }

            writeLease.Dispose();
            using (await blockedReader.WaitAsync(TimeSpan.FromSeconds(5))) { }
            using (await blockedWriter.WaitAsync(TimeSpan.FromSeconds(5))) { }
        }
        Assert.Equal(0, coordinator.TrackedKeyCount);

        // Reversed-order multi-key acquisition under high contention never deadlocks.
        var workers = Enumerable.Range(0, 16).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
            {
                var keys = ((worker + i) & 1) == 0
                    ? new[] { (keyA, true), (keyB, true) }
                    : new[] { (keyB, true), (keyA, true) };
                using var lease = await coordinator.AcquireManyAsync(keys);
                await Task.Yield();
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, coordinator.TrackedKeyCount);

        // Cooperative cancellation while waiting on a contended write lease cleans up cleanly.
        using (var holder = await coordinator.AcquireWriteAsync(keyA))
        {
            using var waitCts = new CancellationTokenSource();
            var cancelledWaiter = coordinator.AcquireWriteAsync(keyA, waitCts.Token).AsTask();
            await Task.Delay(25);
            waitCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter.WaitAsync(TimeSpan.FromSeconds(5)));

            using var syncCts = new CancellationTokenSource();
            var syncWaiter = Task.Run(() =>
            {
                Assert.ThrowsAny<OperationCanceledException>(() => coordinator.AcquireWrite(keyA, syncCts.Token));
            });
            await Task.Delay(25);
            syncCts.Cancel();
            await syncWaiter.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // Subsequent acquisition succeeds cleanly and zero idle entries remain.
        using (await coordinator.AcquireWriteAsync(keyA))
        {
            Assert.Equal(1, coordinator.TrackedKeyCount);
        }
        Assert.Equal(0, coordinator.TrackedKeyCount);

        // Path normalization maps equivalent Windows paths to the same key.
        using var temp = new TempTestDir("key-norm");
        var raw = Path.Combine(temp.Root, "sub", "..", "file.assets");
        var full = Path.GetFullPath(Path.Combine(temp.Root, "file.assets"));
        Assert.Equal(ResourceAccessCoordinator.FileKey(raw), ResourceAccessCoordinator.FileKey(full), ResourceAccessCoordinator.KeyComparer);
        Assert.Equal(ResourceAccessCoordinator.ExportDirectoryKey(temp.Root + Path.DirectorySeparatorChar), ResourceAccessCoordinator.ExportDirectoryKey(temp.Root), ResourceAccessCoordinator.KeyComparer);
    }

    [Fact]
    public async Task AssetsManager_SynchronousLoadsUnderNonPumpingSynchronizationContextNeverDeadlock()
    {
        using var temp = new TempTestDir("sync-ctx-load");
        var copiedBundle = Path.Combine(temp.Root, "sample.bundle");
        File.Copy(FixtureBundlePath, copiedBundle);

        var nonPumping = new BlockingSingleThreadedSynchronizationContext();
        var runner = Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(nonPumping);
            try
            {
                using var am1 = new AssetsManager();
                am1.LoadFiles(copiedBundle);
                Assert.NotEmpty(am1.assetsFileList);

                using var am2 = new AssetsManager();
                var res2 = am2.LoadFilesWithResult(new[] { copiedBundle });
                Assert.Equal(AssetOperationStatus.Succeeded, res2.Status);

                using var am3 = new AssetsManager();
                am3.LoadFolder(temp.Root);
                Assert.NotEmpty(am3.assetsFileList);

                using var am4 = new AssetsManager();
                var res4 = am4.LoadFolderWithResult(temp.Root);
                Assert.Equal(AssetOperationStatus.Succeeded, res4.Status);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        });

        await runner.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task SerializedFile_ConcurrentAddClearSnapshotAndReferenceLinkingNeverThrows()
    {
        using var am = new AssetsManager();
        using var stream = new MemoryStream(SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Seed", "seed") }, out _));
        using var reader = new FileReader("concurrent.assets", stream);
        var sf = new SerializedFile(reader, am);
        am.assetsFileList.Add(sf);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.2));
        var linker = new AssetReferenceLinker(am);
        var linkContext = new LoadContext(totalCount: 1);
        var nextId = 100L;

        var writers = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var id = Interlocked.Increment(ref nextId);
                var obj = (Object)RuntimeHelpers.GetUninitializedObject(typeof(Object));
                obj.m_PathID = id;
                obj.assetsFile = sf;
                obj.type = ClassIDType.GameObject;
                sf.AddObject(obj);
                if (id % 25 == 0)
                {
                    sf.ClearMaterializedObjects();
                }
            }
        });

        var readers = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var snapshot = sf.SnapshotObjects();
                foreach (var item in snapshot)
                {
                    _ = item.m_PathID;
                }
            }
        });

        var linkWorker = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                linker.ProcessAssets(linkContext);
            }
        });

        await Task.WhenAll(writers, readers, linkWorker);
    }

    [Fact]
    public async Task SQLiteProjectIndexCache_TwoIndependentDatabasesCommitConcurrentlyWithoutStaticWriteGateAndDisposeSafely()
    {
        using var temp = new TempTestDir("sqlite-concurrency");
        var cacheDirA = Path.Combine(temp.Root, "cache-a");
        var cacheDirB = Path.Combine(temp.Root, "cache-b");
        var projA = Path.Combine(temp.Root, "proj-a");
        var projB = Path.Combine(temp.Root, "proj-b");
        Directory.CreateDirectory(cacheDirA);
        Directory.CreateDirectory(cacheDirB);
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);

        var writeGateField = typeof(SQLiteProjectIndexCache).GetField("WriteGate", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(writeGateField);
        var writeGate = writeGateField!.GetValue(null)!;

        // Holding the legacy static WriteGate must not block per-database commits on independent DB files.
        using (var cacheA = new SQLiteProjectIndexCache(cacheDirA))
        using (var cacheB = new SQLiteProjectIndexCache(cacheDirB))
        {
            cacheA.EnsureInitialized(projA);
            cacheB.EnsureInitialized(projB);
            Assert.True(cacheA.SaveIndexCache(projA, "sig-a", new ProjectScanResult(), "2022.3.20f1", Array.Empty<AssetHandle>()));
            Assert.True(cacheB.SaveIndexCache(projB, "sig-b", new ProjectScanResult(), "2022.3.20f1", Array.Empty<AssetHandle>()));

            var gateHeld = new ManualResetEventSlim(false);
            var releaseGate = new ManualResetEventSlim(false);
            var gateHolder = Task.Run(() =>
            {
                lock (writeGate)
                {
                    gateHeld.Set();
                    releaseGate.Wait();
                }
            });

            Assert.True(gateHeld.Wait(TimeSpan.FromSeconds(5)));
            try
            {
                var commitA = Task.Run(() =>
                {
                    using var staging = cacheA.BeginSemanticStagingSession(projA, "sig-a");
                    staging.FlushBatch(CreateSampleSemanticDelta("a"));
                    return staging.Commit();
                });
                var commitB = Task.Run(() =>
                {
                    using var staging = cacheB.BeginSemanticStagingSession(projB, "sig-b");
                    staging.FlushBatch(CreateSampleSemanticDelta("b"));
                    return staging.Commit();
                });

                var results = await Task.WhenAll(commitA, commitB).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(results[0]);
                Assert.True(results[1]);
            }
            finally
            {
                releaseGate.Set();
                await gateHolder;
            }
        }

        // Concurrent Dispose while background semantic writes are actively queued must never throw ObjectDisposedException.
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var iterDir = Path.Combine(temp.Root, $"dispose-race-{iteration}");
            var iterProj = Path.Combine(temp.Root, $"dispose-proj-{iteration}");
            Directory.CreateDirectory(iterDir);
            Directory.CreateDirectory(iterProj);

            var cache = new SQLiteProjectIndexCache(iterDir);
            cache.EnsureInitialized(iterProj);

            var writerTask = Task.Run(() =>
            {
                for (var i = 0; i < 40; i++)
                {
                    cache.EnqueueLazySemanticUpsert(iterProj, $"sig-{i}", CreateSampleSemanticDelta($"item-{i}"));
                }
            });

            await Task.Delay(5);
            cache.Dispose();
            await writerTask;
        }
    }

    private static int GetPreloadWindowActiveWorkerCount(object preloaderLock)
    {
        var statesField = typeof(ProjectPreloadWindow).GetField("States", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(statesField);
        var states = statesField!.GetValue(null)!;
        var tryGet = states.GetType().GetMethod("TryGetValue", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(tryGet);
        var args = new object?[] { preloaderLock, null };
        if (!(bool)tryGet!.Invoke(states, args)! || args[1] == null)
        {
            return 0;
        }

        var workersField = args[1]!.GetType().GetField("ActiveWorkers", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(workersField);
        var workers = workersField!.GetValue(args[1]) as System.Collections.ICollection;
        Assert.NotNull(workers);
        lock (preloaderLock)
        {
            return workers!.Count;
        }
    }

    private sealed class GatedReleaseClient : IGitHubReleaseClient
    {
        private readonly GitHubReleaseInfo _release;
        private Func<CancellationToken, Task>? _onGetLatest;
        private int _downloadTextCallCount;
        private int _downloadFileCallCount;

        public GatedReleaseClient(GitHubReleaseInfo release)
        {
            _release = release;
        }

        public int DownloadTextCallCount => Volatile.Read(ref _downloadTextCallCount);
        public int DownloadFileCallCount => Volatile.Read(ref _downloadFileCallCount);

        public void SetGetLatestHook(Func<CancellationToken, Task>? hook)
        {
            _onGetLatest = hook;
        }

        public async Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
        {
            var hook = _onGetLatest;
            if (hook != null)
            {
                await hook(cancellationToken);
            }

            return _release;
        }

        public Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
            => Task.FromResult<GitHubReleaseInfo?>(null);

        public Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadTextCallCount);
            return Task.FromResult(string.Empty);
        }

        public Task DownloadFileAsync(
            string url,
            string destinationFilePath,
            IProgress<AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadFileCallCount);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AnimationTargetPreviewCache_DisposesSharedCtsObservesAbandonedFaultsAndInvokesOnEvict()
    {
        var evicted = new ConcurrentBag<string>();
        var evictedKey3 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new AnimationTargetPreviewCache<string>(
            maxEntries: 8,
            maxEstimatedBytes: 1024 * 1024,
            onEvict: value =>
            {
                evicted.Add(value);
                if (value == "orphaned-entry-3")
                {
                    evictedKey3.TrySetResult(value);
                }
            });

        var key1 = new AnimationTargetCacheKey("clip-1", "cand-1", false, AnimationTargetScopeMode.SingleRootAllParts);
        var key2 = new AnimationTargetCacheKey("clip-2", "cand-2", false, AnimationTargetScopeMode.SingleRootAllParts);
        var key3 = new AnimationTargetCacheKey("clip-3", "cand-3", false, AnimationTargetScopeMode.SingleRootAllParts);

        // Normal completion disposes SharedCts.
        CancellationToken capturedToken = default;
        var val = await cache.GetOrAddAsync(key1, (_, ct) =>
        {
            capturedToken = ct;
            return Task.FromResult("entry-1");
        });
        Assert.Equal("entry-1", val);
        Assert.Throws<ObjectDisposedException>(() => _ = capturedToken.WaitHandle);

        // Invalidating invokes _onEvict on cached entries.
        cache.InvalidateProject();
        Assert.Contains("entry-1", evicted);

        // Cancelled abandoned in-flight entry cancels and disposes SharedCts.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowThrow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken abandonedToken = default;
        using var waiterCts = new CancellationTokenSource();
        var abandonedTask = cache.GetOrAddAsync(
            key2,
            async (_, ct) =>
            {
                abandonedToken = ct;
                started.TrySetResult();
                await allowThrow.Task;
                throw new InvalidOperationException("Late background fault");
            },
            waiterCts.Token);

        await started.Task;
        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandonedTask);

        // Track unobserved exceptions while letting the faulted task finalize cleanly.
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            allowThrow.TrySetResult();
            await Task.Delay(50);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            Assert.Empty(unobserved);
            Assert.Throws<ObjectDisposedException>(() => _ = abandonedToken.WaitHandle);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        // Clearing while an in-flight factory succeeds cancels the shared token and evicts the orphaned result.
        var inflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeInflight = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken key3FactoryToken = default;
        using var key3Cts = new CancellationTokenSource();
        var key3Task = cache.GetOrAddAsync(
            key3,
            async (_, ct) =>
            {
                key3FactoryToken = ct;
                inflightStarted.TrySetResult();
                return await completeInflight.Task;
            },
            key3Cts.Token);
        await inflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cache.Clear();
        Assert.True(key3FactoryToken.IsCancellationRequested);
        key3Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => key3Task.WaitAsync(TimeSpan.FromSeconds(5)));
        completeInflight.TrySetResult("orphaned-entry-3");
        Assert.Equal("orphaned-entry-3", await evictedKey3.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("orphaned-entry-3", evicted);
    }

    [Fact]
    public async Task ProjectPreloadWindow_StressConcurrentUpdateCancelAndResolveWithoutLeaksOrExceptions()
    {
        using var am = new AssetsManager();
        var preloaderLock = new object();
        var preloadedIds = new HashSet<string>(StringComparer.Ordinal);
        CancellationTokenSource? preloaderCts = null;

        var items = Enumerable.Range(0, 20).Select(i =>
        {
            var handle = new AssetHandle
            {
                UniqueID = $"uid-{i}",
                Name = $"Tex_{i}",
                Type = ClassIDType.Texture2D,
                PathID = i + 1
            };
            return new AssetItem(handle) { TypeString = "Texture2D" };
        }).ToList();

        am.LazyLoading = true;
        for (var round = 0; round < 40; round++)
        {
            var current = items[round % items.Count];
            ProjectPreloadWindow.UpdatePreloadWindow(
                assetsManager: am,
                isProgressiveIndexingActive: false,
                visibleAssetItems: items,
                currentItem: current,
                preloaderLock: preloaderLock,
                preloadedUniqueIds: preloadedIds,
                preloaderCts: ref preloaderCts,
                ensureLazyAssetReadyForPreview: _ => Thread.SpinWait(500),
                maxWindowSize: 5,
                delayMilliseconds: 1);

            if (round % 4 == 0)
            {
                // Passing paused=true cancels and clears the active CTS via ProjectPreloadWindow's own lease path.
                ProjectPreloadWindow.UpdatePreloadWindow(
                    assetsManager: am,
                    isProgressiveIndexingActive: false,
                    visibleAssetItems: items,
                    currentItem: current,
                    preloaderLock: preloaderLock,
                    preloadedUniqueIds: preloadedIds,
                    preloaderCts: ref preloaderCts,
                    ensureLazyAssetReadyForPreview: _ => { },
                    maxWindowSize: 5,
                    delayMilliseconds: 1,
                    shouldPausePreload: static () => true);
            }
        }

        ProjectPreloadWindow.UpdatePreloadWindow(
            assetsManager: am,
            isProgressiveIndexingActive: false,
            visibleAssetItems: items,
            currentItem: items[0],
            preloaderLock: preloaderLock,
            preloadedUniqueIds: preloadedIds,
            preloaderCts: ref preloaderCts,
            ensureLazyAssetReadyForPreview: _ => { },
            maxWindowSize: 5,
            delayMilliseconds: 1,
            shouldPausePreload: static () => true);
        await ProjectPreloadWindow.WaitForIdleAsync(preloaderLock).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(preloaderCts);
        Assert.Equal(0, GetPreloadWindowActiveWorkerCount(preloaderLock));
    }

    [Fact]
    public async Task ProjectPreloadWindow_FastCompletionsDrainActiveWorkersToZeroWithoutLeaks()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var preloaderLock = new object();
        var preloadedIds = new HashSet<string>(StringComparer.Ordinal);
        CancellationTokenSource? preloaderCts = null;

        var items = Enumerable.Range(0, 6).Select(i =>
        {
            var handle = new AssetHandle
            {
                UniqueID = $"fast-uid-{i}",
                Name = $"FastTex_{i}",
                Type = ClassIDType.Texture2D,
                PathID = i + 1
            };
            return new AssetItem(handle) { TypeString = "Texture2D" };
        }).ToList();

        for (var round = 0; round < 200; round++)
        {
            ProjectPreloadWindow.UpdatePreloadWindow(
                assetsManager: am,
                isProgressiveIndexingActive: false,
                visibleAssetItems: items,
                currentItem: items[round % items.Count],
                preloaderLock: preloaderLock,
                preloadedUniqueIds: preloadedIds,
                preloaderCts: ref preloaderCts,
                ensureLazyAssetReadyForPreview: static _ => { },
                maxWindowSize: 3,
                delayMilliseconds: 0);
            await ProjectPreloadWindow.WaitForIdleAsync(preloaderLock).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(0, GetPreloadWindowActiveWorkerCount(preloaderLock));
        ProjectPreloadWindow.UpdatePreloadWindow(
            assetsManager: am,
            isProgressiveIndexingActive: false,
            visibleAssetItems: items,
            currentItem: items[0],
            preloaderLock: preloaderLock,
            preloadedUniqueIds: preloadedIds,
            preloaderCts: ref preloaderCts,
            ensureLazyAssetReadyForPreview: static _ => { },
            maxWindowSize: 3,
            delayMilliseconds: 0,
            shouldPausePreload: static () => true);
        await ProjectPreloadWindow.WaitForIdleAsync(preloaderLock).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(preloaderCts);
        Assert.Equal(0, GetPreloadWindowActiveWorkerCount(preloaderLock));
    }

    private sealed class DelegateNavigationHost : IResourceLifetimeNavigationHost
    {
        private readonly Action _onCancelPreloader;

        public DelegateNavigationHost(AssetLoadingService loadingService, Action onCancelPreloader)
        {
            LoadingService = loadingService;
            _onCancelPreloader = onCancelPreloader;
        }

        public AssetLoadingService LoadingService { get; }
        public void SnapshotAndSaveWorkspaceTabsIfReady() { }
        public void TeardownActiveProjectSession() { }
        public void CancelLazySceneHierarchyOperations() { }
        public void CancelProgressiveScan() { }
        public void CancelProjectAnalysis() { }
        public void CancelPendingArenaCoalescedSort() { }
        public void CancelPendingPreview() { }
        public void CancelRequestCoordinators() { }
        public void CancelPreloader() => _onCancelPreloader();
        public void StopMediaAndTimersForNavigation() { }
        public void FlushAvatarPreviewSettingsSave() { }
    }

    [Fact]
    public async Task ReturnToProjects_AfterPreloadWorkerCompletesAndDisposesCts_NavigatesCleanlyWithoutObjectDisposedException()
    {
        using var temp = new TempTestDir("return-to-projects-disposed-cts");
        using var am = new AssetsManager { LazyLoading = true };
        var preloaderLock = new object();
        var preloadedIds = new HashSet<string>(StringComparer.Ordinal) { "nav-uid-0" };
        CancellationTokenSource? preloaderCts = null;

        var items = Enumerable.Range(0, 6).Select(i =>
        {
            var handle = new AssetHandle
            {
                UniqueID = $"nav-uid-{i}",
                Name = $"NavTex_{i}",
                Type = ClassIDType.Texture2D,
                PathID = i + 1
            };
            return new AssetItem(handle) { TypeString = "Texture2D" };
        }).ToList();

        ProjectLoadingService.UpdatePreloadWindow(
            assetsManager: am,
            isProgressiveIndexingActive: false,
            visibleAssetItems: items,
            currentItem: items[0],
            preloaderLock: preloaderLock,
            preloadedUniqueIds: preloadedIds,
            preloaderCts: ref preloaderCts,
            ensureLazyAssetReadyForPreview: static _ => { },
            maxWindowSize: 3,
            delayMilliseconds: 0);

        await ProjectPreloadWindow.WaitForIdleAsync(preloaderLock).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(preloaderCts);
        Assert.Throws<ObjectDisposedException>(() => _ = preloaderCts!.Token);

        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(temp.Root, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(temp.Root, "mod-history.json")),
            ProjectAnalysis = new AssetStudio.Analysis.ProjectAnalysisService(Path.Combine(temp.Root, "analysis"))
        });
        using var lifecycle = new ApplicationLifecycleCoordinator(root.Scope);
        using var lifetime = new ResourceLifetimeCoordinator(ImmediateUiDispatcher.Instance);
        using var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: root.ProductivityStore,
            sessionRecoveryService: root.SessionRecovery);

        var navHost = new DelegateNavigationHost(
            vm.LoadingService,
            () => ProjectLoadingService.CancelPreloadWindow(preloaderLock, ref preloaderCts, preloadedIds, clearPreloadedIds: true));

        var navigatedToProjects = false;
        vm.CommandHandlers.OpenProjectManagerAsync = async () =>
        {
            navigatedToProjects = await lifecycle.ExecuteReturnToProjectManagerAsync(
                isWindowClosingOrClosed: static () => false,
                confirmLeaveScene3DSessionAsync: static () => Task.FromResult(true),
                stopBackgroundWorkForNavigationAsync: () => lifetime.StopActiveBackgroundWorkForNavigationAsync(navHost),
                resolveCurrentProjectId: static () => "project-1",
                navigateToProjectManager: static _ => true);
        };

        await vm.OpenProjectManagerCommand.ExecuteAsync();

        Assert.True(navigatedToProjects);
        Assert.Null(preloaderCts);
        Assert.Empty(preloadedIds);
        Assert.DoesNotContain("Error:", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectPreloadWindow_CancelWhileWorkerActive_ClearsReferenceWithoutPrematureDispose()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var preloaderLock = new object();
        var preloadedIds = new HashSet<string>(StringComparer.Ordinal) { "active-preload-id" };
        CancellationTokenSource? preloaderCts = null;
        using var workerStarted = new ManualResetEventSlim(false);
        using var releaseWorker = new ManualResetEventSlim(false);

        var items = Enumerable.Range(0, 4).Select(i =>
        {
            var handle = new AssetHandle
            {
                UniqueID = $"active-uid-{i}",
                Name = $"ActiveTex_{i}",
                Type = ClassIDType.Texture2D,
                PathID = i + 1
            };
            return new AssetItem(handle) { TypeString = "Texture2D" };
        }).ToList();

        try
        {
            ProjectLoadingService.UpdatePreloadWindow(
                assetsManager: am,
                isProgressiveIndexingActive: false,
                visibleAssetItems: items,
                currentItem: items[0],
                preloaderLock: preloaderLock,
                preloadedUniqueIds: preloadedIds,
                preloaderCts: ref preloaderCts,
                ensureLazyAssetReadyForPreview: _ =>
                {
                    workerStarted.Set();
                    releaseWorker.Wait(TimeSpan.FromSeconds(10));
                },
                maxWindowSize: 2,
                delayMilliseconds: 0);

            Assert.True(workerStarted.Wait(TimeSpan.FromSeconds(10)));
            var activeCts = preloaderCts;
            Assert.NotNull(activeCts);

            ProjectLoadingService.CancelPreloadWindow(preloaderLock, ref preloaderCts, preloadedIds, clearPreloadedIds: true);

            Assert.Null(preloaderCts);
            Assert.Empty(preloadedIds);
            Assert.True(activeCts!.IsCancellationRequested);
            _ = activeCts.Token;

            releaseWorker.Set();
            await ProjectPreloadWindow.WaitForIdleAsync(preloaderLock).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, GetPreloadWindowActiveWorkerCount(preloaderLock));
            Assert.Throws<ObjectDisposedException>(() => _ = activeCts.Token);
        }
        finally
        {
            releaseWorker.Set();
        }
    }

    [Fact]
    public async Task Scene3DShaderViewSessionState_ConcurrentPrepTokenAccessAndTeardown_NeverThrowsObjectDisposedException()
    {
        using var state = new Scene3DShaderViewSessionState();
        var tasks = new List<Task>(4);
        for (var worker = 0; worker < 4; worker++)
        {
            var id = worker;
            tasks.Add(Task.Run(() =>
            {
                for (var i = 0; i < 500; i++)
                {
                    if ((i + id) % 3 == 0)
                    {
                        state.ReplacePrepCts(null);
                    }
                    else if ((i + id) % 3 == 1)
                    {
                        _ = state.ResetPrepToken();
                    }
                    else
                    {
                        _ = state.GetOrCreatePrepToken();
                    }
                }
            }));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        state.Dispose();

        Assert.True(state.GetOrCreatePrepToken().IsCancellationRequested);
        Assert.True(state.ResetPrepToken().IsCancellationRequested);
        Assert.Null(state.ReplacePrepCts(new CancellationTokenSource()));
    }

    [Fact]
    public void AssetFileRegistry_ClearLoadedFilesKeepIndexPreservesRetainedEventsReadersAndStreams()
    {
        using var am = new AssetsManager();
        var keptStream = new MemoryStream(SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Keep", "keep") }, out _));
        var dropStream = new MemoryStream(SyntheticSerializedFile.BuildTextAssets(new[] { (2L, "Drop", "drop") }, out _));
        var keptReader = new FileReader("kept.assets", keptStream);
        var dropReader = new FileReader("drop.assets", dropStream);
        var keptSf = new SerializedFile(keptReader, am);
        var dropSf = new SerializedFile(dropReader, am);
        var sharedBundleStream = new MemoryStream(new byte[] { 1, 2, 3, 4 });

        var context = new LoadContext(totalCount: 2);
        var keptEvent = am.Files.Reserve(keptSf.fullName, context);
        var dropEvent = am.Files.Reserve(dropSf.fullName, context);
        Assert.NotNull(keptEvent);
        Assert.NotNull(dropEvent);
        am.Files.Publish(keptSf, context);
        am.Files.EndRegistration(keptSf.fullName, keptEvent, published: true);
        am.Files.Publish(dropSf, context);
        am.Files.EndRegistration(dropSf.fullName, dropEvent, published: true);
        am.bundleStreams.Add(sharedBundleStream);

        am.ShouldKeepFileCallback = name => string.Equals(name, "kept.assets", StringComparison.OrdinalIgnoreCase);
        am.Files.ClearLoadedFilesKeepIndex();

        // Retained file keeps its reader, bundle stream, and non-disposed load event.
        Assert.Single(am.assetsFileList);
        Assert.Same(keptSf, am.assetsFileList[0]);
        Assert.True(keptStream.CanRead);
        Assert.True(sharedBundleStream.CanRead);
        Assert.True(keptEvent!.Wait(0));

        // Removed file had its reader closed and its event disposed.
        Assert.False(dropStream.CanRead);
        Assert.Throws<ObjectDisposedException>(() => _ = dropEvent!.WaitHandle);
        Assert.NotNull(keptEvent!.WaitHandle);

        am.ShouldKeepFileCallback = null;
        am.Files.ClearLoadedFilesKeepIndex();
        Assert.Empty(am.assetsFileList);
        Assert.False(keptStream.CanRead);
        Assert.False(sharedBundleStream.CanRead);
    }

    [Fact]
    public async Task WorkspaceProductivityStore_ConcurrentReadsAndSavesPreserveLatestMonotonicStateWithoutTmpLeftovers()
    {
        using var temp = new TempTestDir("prod-store-concurrency");
        var storePath = Path.Combine(temp.Root, "workspace-productivity.json");
        var store = new WorkspaceProductivityStore(storePath);

        const int totalWrites = 120;
        var writer = Task.Run(() =>
        {
            for (var i = 1; i <= totalWrites; i++)
            {
                store.SaveWorkspaceLayoutPreset("proj-concurrent", new WorkspaceLayoutPreset
                {
                    Activity = WorkspaceActivityKind.Inspection,
                    PreferredSearchFilter = $"seq-{i}",
                    LeftPaneWidthRatio = 0.25 + (i % 40) * 0.01
                }, setAsActive: true);
            }
        });

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < totalWrites; i++)
            {
                var preset = store.GetWorkspaceLayoutPreset("proj-concurrent", WorkspaceActivityKind.Inspection);
                Assert.NotNull(preset);
            }
        })).ToArray();

        await Task.WhenAll(readers.Append(writer));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp"));

        var reloaded = new WorkspaceProductivityStore(storePath);
        Assert.Equal($"seq-{totalWrites}", reloaded.GetWorkspaceLayoutPreset("proj-concurrent", WorkspaceActivityKind.Inspection).PreferredSearchFilter);
    }

    [Fact]
    public async Task AsyncTaskObserver_LogsRealFaultsAndIgnoresCancellationAndObjectDisposed()
    {
        var previousLogger = Logger.Default;
        var logger = new CapturingLogger();
        Logger.Default = logger;
        try
        {
            var observedErrors = new ConcurrentBag<Exception>();
            var boom = new InvalidDataException("Observed background fault");
            AsyncTaskObserver.Observe(Task.FromException(boom), "test-fault", ex => observedErrors.Add(ex));
            AsyncTaskObserver.Observe(Task.FromCanceled(new CancellationToken(true)), "test-cancel", ex => observedErrors.Add(ex));
            AsyncTaskObserver.Observe(Task.FromException(new ObjectDisposedException("x")), "test-disposed", ex => observedErrors.Add(ex));

            await AsyncTaskObserver.RunGuardedUiEventAsync(
                () => Task.FromException(new InvalidOperationException("Guarded UI boom")),
                "ui-click",
                ex => observedErrors.Add(ex));
            await AsyncTaskObserver.RunGuardedUiEventAsync(
                () => Task.FromCanceled(new CancellationToken(true)),
                "ui-cancel",
                ex => observedErrors.Add(ex));

            Assert.Equal(2, observedErrors.Count);
            Assert.Contains(logger.Entries, e => e.Message.Contains("test-fault", StringComparison.Ordinal));
            Assert.Contains(logger.Entries, e => e.Message.Contains("ui-click", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("test-cancel", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("test-disposed", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("ui-cancel", StringComparison.Ordinal));
        }
        finally
        {
            Logger.Default = previousLogger;
        }
    }

    [Fact]
    public async Task AsyncRelayCommand_LogsWhenOnExceptionNullAndRaisesEventsOutsideSyncRoot()
    {
        var previousLogger = Logger.Default;
        var logger = new CapturingLogger();
        Logger.Default = logger;
        try
        {
            var errorLoggedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notRunningTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            logger.OnEntry = (_, msg) =>
            {
                if (msg.Contains("Command unhandled error", StringComparison.Ordinal))
                {
                    errorLoggedTcs.TrySetResult();
                }
            };

            var cmd = new AsyncRelayCommand(async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("Command unhandled error");
            });

            cmd.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AsyncRelayCommand.IsRunning))
                {
                    // Calling CanExecute and Cancel inside PropertyChanged must never deadlock on _syncRoot.
                    _ = cmd.CanExecute();
                    cmd.Cancel();
                    if (!cmd.IsRunning)
                    {
                        notRunningTcs.TrySetResult();
                    }
                }
            };

            cmd.CanExecuteChanged += (_, _) =>
            {
                _ = cmd.CanExecute();
            };

            cmd.Execute();
            await errorLoggedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await notRunningTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains(logger.Entries, e => e.Level == LoggerEvent.Error && e.Message.Contains("AsyncRelayCommand.Execute", StringComparison.Ordinal));
            Assert.False(cmd.IsRunning);
        }
        finally
        {
            Logger.Default = previousLogger;
        }
    }

    [Fact]
    public async Task DockedEditorSessionCoordinator_CancelBeforeRunCleansLiveTextureDecodeInFlight()
    {
        using var coordinator = new DockedEditorSessionCoordinator();
        var ctsField = typeof(DockedEditorSessionCoordinator).GetField("_materialThumbCts", BindingFlags.Instance | BindingFlags.NonPublic);
        var inFlightField = typeof(DockedEditorSessionCoordinator).GetField("_liveTextureDecodeInFlight", BindingFlags.Instance | BindingFlags.NonPublic);
        var startMethod = typeof(DockedEditorSessionCoordinator).GetMethod("StartAsyncLiveLocalTextureDecode", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(ctsField);
        Assert.NotNull(inFlightField);
        Assert.NotNull(startMethod);

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        ctsField!.SetValue(coordinator, cancelledCts);

        var vm = new MaterialEditorViewModel(new MaterialEditorSnapshot(
            "TestMat",
            1,
            Array.Empty<KeyValuePair<string, Color>>(),
            Array.Empty<KeyValuePair<string, float>>(),
            Array.Empty<KeyValuePair<string, int>>(),
            Array.Empty<MaterialEditorTextureSnapshot>(),
            Array.Empty<string>(),
            0,
            0,
            2000,
            false,
            false));

        startMethod!.Invoke(coordinator, new object?[]
        {
            vm,
            "file:cancelled-test.png",
            "missing-cancelled-test.png",
            (Func<bool>)(() => false),
            (Action<Action>)(a => a()),
            (Action<MaterialEditorViewModel>)(_ => { })
        });

        var inFlight = (HashSet<string>)inFlightField!.GetValue(coordinator)!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var lockField = typeof(DockedEditorSessionCoordinator).GetField("_liveTextureDecodeLock", BindingFlags.Instance | BindingFlags.NonPublic)!;
            lock (lockField.GetValue(coordinator)!)
            {
                if (inFlight.Count == 0)
                {
                    break;
                }
            }

            await Task.Delay(10);
        }

        Assert.Empty(inFlight);
    }

    [Fact]
    public async Task AssetSelectionCoordinator_RapidSearchDebounceDisposesPriorCtsAndRunsFinalCallbackOnly()
    {
        var listVm = new AssetListViewModel(static a => a());
        using var am = new AssetsManager();
        var host = new AssetSelectionHostContext
        {
            GetAssetsManager = () => am,
            GetAssetListViewModel = () => listVm,
            IsClosingOrClosed = () => false,
            GetPrimarySelectedAsset = () => null,
            GetGalleryAvailableWidth = () => 420,
            PrioritizeUserInteraction = static () => { },
            UpdateStatus = static _ => { },
            LogError = static (_, _) => { },
            EnsureAssetListItemsSource = static () => { },
            SyncFilterInputsToViewModel = static () => { },
            CaptureSelectionToViewModel = static () => { },
            RestoreSelectionFromViewModel = static () => { },
            UpdateSortHeaderIndicators = static () => { },
            CopyTextToClipboardAsync = static _ => Task.FromResult(true),
            ShowOriginalFile = static _ => { }
        };

        using var coordinator = new AssetSelectionCoordinator(host);
        var executed = new ConcurrentQueue<string>();

        var t1 = coordinator.ScheduleSearchDebounceAsync(_ => { executed.Enqueue("first"); return Task.CompletedTask; }, 120);
        await Task.Delay(10);
        var t2 = coordinator.ScheduleSearchDebounceAsync(_ => { executed.Enqueue("second"); return Task.CompletedTask; }, 120);
        await Task.Delay(10);
        var t3 = coordinator.ScheduleSearchDebounceAsync(_ => { executed.Enqueue("final"); return Task.CompletedTask; }, 40);

        await Task.WhenAll(t1, t2, t3);
        Assert.Equal(new[] { "final" }, executed.ToArray());
        Assert.Null(coordinator.ListSearchDebounce);
    }

    [Fact]
    public async Task WorkspaceTabPersistenceService_FlushPendingSaveAsyncCompletesWithoutBlockingCallerThread()
    {
        using var temp = new TempTestDir("tab-flush-async");
        var store = new WorkspaceProductivityStore(Path.Combine(temp.Root, "tabs.json"));
        using var service = new WorkspaceTabPersistenceService(store)
        {
            SaveDebounceDelay = TimeSpan.FromSeconds(5)
        };

        var tabs = new List<WorkspaceTabContext>
        {
            new() { TabId = "tab-1", Title = "Main" }
        };
        service.ScheduleSave("proj-async", tabs, "tab-1", shouldPersistState: true);
        Assert.True(service.HasPendingBackgroundSave);

        await service.FlushPendingSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(service.HasPendingBackgroundSave);
        Assert.Equal("tab-1", store.GetProjectWorkspaceTabsState("proj-async").ActiveTabId);
    }

    [Fact]
    public async Task ResourceLifetimeCoordinator_ExecuteUnifiedTeardownAsyncDrainsIndexingBeforeReleasingResources()
    {
        using var temp = new TempTestDir("teardown-drain");
        var events = new List<string>();
        var loadingService = new AssetLoadingService();
        var indexingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var indexingTask = Task.Run(async () =>
        {
            await indexingGate.Task;
            events.Add("indexing-finished");
        });

        var indexingTaskField = typeof(AssetLoadingService).GetField("_indexingTask", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(indexingTaskField);
        indexingTaskField!.SetValue(loadingService, indexingTask);

        var store = new WorkspaceProductivityStore(Path.Combine(temp.Root, "prod.json"));
        var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "rec.json"));
        var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: store,
            sessionRecoveryService: recovery);
        var am = new AssetsManager();
        var cache = new SQLiteProjectIndexCache(Path.Combine(temp.Root, "sqlite"));
        var host = new RecordingTeardownHost(events, loadingService, vm, am, cache);
        using var coordinator = new ResourceLifetimeCoordinator();

        var teardownTask = coordinator.ExecuteUnifiedTeardownAsync(host, indexingAwaitTimeout: TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.False(teardownTask.IsCompleted);
        Assert.DoesNotContain("clear-ui-state", events);
        Assert.DoesNotContain("detach-datacontext", events);

        indexingGate.TrySetResult();
        Assert.True(await teardownTask.WaitAsync(TimeSpan.FromSeconds(5)));

        var finishedIdx = events.IndexOf("indexing-finished");
        var clearUiIdx = events.IndexOf("clear-ui-state");
        var detachIdx = events.IndexOf("detach-datacontext");
        Assert.True(finishedIdx >= 0 && clearUiIdx > finishedIdx && detachIdx > finishedIdx);
    }

    [Fact]
    public async Task PreviewCoordinator_EnsureAssemblyLoaderReadyAsyncDoesNotHoldGateDuringFolderPicker()
    {
        var coordinator = new PreviewCoordinator();
        var loader = new AssemblyLoader();
        using var gate = new SemaphoreSlim(1, 1);
        var pickerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pickerRelease = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pickerCalls = 0;

        var firstCall = coordinator.EnsureAssemblyLoaderReadyAsync(
            loader,
            gate,
            backupManagedDirectory: null,
            cacheFolderPath: null,
            projectRoot: null,
            pickFolderAsync: () =>
            {
                Interlocked.Increment(ref pickerCalls);
                pickerEntered.TrySetResult();
                return pickerRelease.Task;
            },
            onAutoDiscoveredDirectory: static _ => { });

        await pickerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Gate must remain free while the interactive folder picker dialog is pending.
        Assert.Equal(1, gate.CurrentCount);

        using var cancelledWaiterCts = new CancellationTokenSource();
        var secondCall = coordinator.EnsureAssemblyLoaderReadyAsync(
            loader,
            gate,
            backupManagedDirectory: null,
            cacheFolderPath: null,
            projectRoot: null,
            pickFolderAsync: () =>
            {
                Interlocked.Increment(ref pickerCalls);
                return pickerRelease.Task;
            },
            onAutoDiscoveredDirectory: static _ => { },
            cancellationToken: cancelledWaiterCts.Token);

        await Task.Delay(25);
        Assert.Equal(1, pickerCalls);
        cancelledWaiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondCall.WaitAsync(TimeSpan.FromSeconds(5)));

        pickerRelease.TrySetResult(null);
        await firstCall.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task SceneShaderUploadQueue_ConcurrentRegisterFlushAndDisposeNeverThrows()
    {
        using var state = new Scene3DShaderViewSessionState();
        var results = new SceneShaderWaveResults(initialIndex: null, startIndex: 0);
        var queue = new SceneShaderUploadQueue(
            state,
            logWarning: static (_, _, _) => { },
            generation: 1,
            worker: null!,
            snapshot: null!,
            retainCpuOccluders: false,
            acc: results,
            prepToken: CancellationToken.None);

        var registerMethod = typeof(SceneShaderUploadQueue).GetMethod("RegisterUploadTask", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(registerMethod);

        var producers = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var j = 0; j < 25; j++)
            {
                registerMethod!.Invoke(queue, new object[] { Task.Delay(1) });
            }
        })).ToArray();

        var flushers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var j = 0; j < 10; j++)
            {
                await queue.FlushAndAwaitAllAsync();
            }
        })).ToArray();

        await Task.WhenAll(producers.Concat(flushers));
        await queue.DisposeAsync();
    }

    [Fact]
    public void Scene3DMaterialBatchExecutor_MultiWorkerCancellationUnwrapsOperationCanceledException()
    {
        using var am = new AssetsManager();
        var diskResolver = new AssetDiskPathResolver(am, static _ => null);
        var outcomes = new Scene3DShaderOutcomeTracker();
        using var bundleStore = new EphemeralBundleStore(am, diskResolver, outcomes, maxOpenBundles: 4, maxOpenBundleBytes: 1024 * 1024, onActiveManagerChanged: static _ => { });
        var materializer = new EphemeralObjectMaterializer(am, diskResolver, bundleStore, outcomes);
        var preloader = new Scene3DDependencyPreloader(bundleStore, materializer);
        var terrainLoader = new Scene3DTerrainMaterialLoader(am, diskResolver, bundleStore, materializer);
        var preparer = new Scene3DMaterialPreparer(am, diskResolver, bundleStore, materializer, preloader, terrainLoader, outcomes);
        var executor = new Scene3DMaterialBatchExecutor(diskResolver, bundleStore, preparer);

        using var cts = new CancellationTokenSource();
        var snapshot = new Scene3DPreviewSnapshot();
        var cache = (ShaderPreviewSceneCache)RuntimeHelpers.GetUninitializedObject(typeof(ShaderPreviewSceneCache));
        var requests = Enumerable.Range(0, 8).Select(i =>
            new Scene3DShaderMaterialBatchRequest(
                RequestIndex: i,
                Item: new Scene3DRenderItem
                {
                    Index = i,
                    MeshIndex = -1,
                    MaterialPathId = i + 1,
                    MaterialSourceFileName = $"file_{i}.assets",
                    SourceFileName = $"file_{i}.assets"
                },
                PrepareOptions: null)).ToArray();

        // Cancel from shouldStop once Parallel.For has entered so multi-worker cancellation unwraps cleanly.
        var entered = 0;
        var ex = Record.Exception(() => executor.Execute(
            snapshot,
            requests,
            cache,
            onMaterialCompleted: static (_, _, _) => { },
            cts.Token,
            maxDegreeOfParallelism: 4,
            shouldStop: () =>
            {
                if (Interlocked.Increment(ref entered) >= 2)
                {
                    cts.Cancel();
                }
                return false;
            }));
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task MediaCoordinators_RejectStaleExecutionContextTokensAndVideoCommandQueueCoalescesSeeks()
    {
        using var temp = new TempTestDir("media-concurrency");
        var currentContext = new ExecutionContextToken("sess-1", 1, "tab-1", 1, 1, "op-1");

        // VideoPreviewSessionCoordinator rejects stale execution context token.
        using (var videoCoordinator = new VideoPreviewSessionCoordinator(temp.Root, maxCachedTempFiles: 2))
        {
            var sessionId = videoCoordinator.BeginSession("vid-1");
            var staleContext = currentContext with { SessionGeneration = 0 };
            var staleResult = await videoCoordinator.PrepareOrReuseFileAsync(
                "vid-1",
                sessionId,
                _ => new VideoPreviewPreparedFile("vid-1", Path.Combine(temp.Root, "unused.mp4"), 10, true, false),
                staleContext,
                () => currentContext);
            Assert.Null(staleResult);

            var tempVideoPath = Path.Combine(temp.Root, "fresh.mp4");
            await File.WriteAllBytesAsync(tempVideoPath, new byte[] { 1, 2, 3, 4, 5 });
            var supersededResult = await videoCoordinator.PrepareOrReuseFileAsync(
                "vid-1",
                sessionId,
                _ =>
                {
                    currentContext = currentContext with { TabGeneration = 2 };
                    return new VideoPreviewPreparedFile("vid-1", tempVideoPath, 5, true, false);
                },
                new ExecutionContextToken("sess-1", 1, "tab-1", 1, 1, "op-1"),
                () => currentContext);
            Assert.Null(supersededResult);
        }

        // AudioPlaybackService rejects stale execution context token before invoking backend.
        var backend = new FakeAudioPreviewBackend();
        var factory = new DelegateAudioPreviewBackendFactory("Fake", "fail", _ => true, () => backend);
        using (var audioService = new AudioPlaybackService(new[] { factory }, tempDirectory: temp.Root))
        {
            var staleAudioContext = new ExecutionContextToken("sess-1", 99, "tab-1", 1, 1, "op-audio");
            var result = await audioService.LoadAsync(
                "aud-1",
                _ => new AudioPreviewSource(new byte[] { 1, 2, 3, 4 }, ".wav", 1000, "test"),
                staleAudioContext,
                () => new ExecutionContextToken("sess-1", 100, "tab-1", 1, 1, "op-audio"));
            Assert.Equal(AudioPreviewResult.Cancelled, result);
            Assert.Equal(0, backend.LoadCount);
        }

        // VideoPlayerControl command queue coalesces consecutive seeks while preserving Play/Pause ordering.
        var control = (VideoPlayerControl)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayerControl));
        var commandLockField = typeof(VideoPlayerControl).GetField("_commandLock", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var commandQueueField = typeof(VideoPlayerControl).GetField("_commandQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pumpRunningField = typeof(VideoPlayerControl).GetField("_commandPumpRunning", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var enqueueMethod = typeof(VideoPlayerControl).GetMethod("EnqueueCommand", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var commandType = typeof(VideoPlayerControl).GetNestedType("PlayerCommand", BindingFlags.NonPublic)!;
        var kindType = typeof(VideoPlayerControl).GetNestedType("PlayerCommandKind", BindingFlags.NonPublic)!;
        var handleType = typeof(VideoPlayerControl).GetNestedType("PlayerHandle", BindingFlags.NonPublic)!;

        commandLockField.SetValue(control, new object());
        var queueType = typeof(Queue<>).MakeGenericType(commandType);
        var queueInstance = Activator.CreateInstance(queueType)!;
        commandQueueField.SetValue(control, queueInstance);
        // Keep pump marked running so queued items can be inspected deterministically in FIFO order.
        pumpRunningField.SetValue(control, 1);

        var handle = RuntimeHelpers.GetUninitializedObject(handleType);
        object MakeCmd(string kindName, long seq) =>
            Activator.CreateInstance(commandType, Enum.Parse(kindType, kindName), handle, seq, null)!;

        enqueueMethod.Invoke(control, new[] { MakeCmd("Play", 1) });
        enqueueMethod.Invoke(control, new[] { MakeCmd("Seek", 2) });
        enqueueMethod.Invoke(control, new[] { MakeCmd("Seek", 3) });
        enqueueMethod.Invoke(control, new[] { MakeCmd("Seek", 4) });
        enqueueMethod.Invoke(control, new[] { MakeCmd("Pause", 5) });
        enqueueMethod.Invoke(control, new[] { MakeCmd("Seek", 6) });

        var countProp = queueType.GetProperty("Count")!;
        Assert.Equal(4, (int)countProp.GetValue(queueInstance)!);
        var kinds = new List<string>();
        foreach (var item in (System.Collections.IEnumerable)queueInstance)
        {
            kinds.Add(commandType.GetProperty("Kind")!.GetValue(item)!.ToString()!);
        }
        Assert.Equal(new[] { "Play", "Seek", "Pause", "Seek" }, kinds);
    }

    [Fact]
    public async Task ExportAndModdingCoordination_ParallelDistinctPathsSerializeSamePathAndRefuseGlobalFallbackWithMultipleSessions()
    {
        using var temp = new TempTestDir("export-modding-coord");
        var pathA = Path.Combine(temp.Root, "out-a.assets");
        var pathB = Path.Combine(temp.Root, "out-b.assets");
        File.Copy(FixtureAssetsPath, pathA);
        File.Copy(FixtureAssetsPath, pathB);

        var coordinator = ResourceAccessCoordinator.Shared;

        // Distinct canonical export targets proceed concurrently.
        using (var bothEntered = new CountdownEvent(2))
        {
            var exportA = Task.Run(async () =>
            {
                using var lease = await coordinator.AcquireWriteAsync(ResourceAccessCoordinator.ExportFileKey(pathA));
                bothEntered.Signal();
                Assert.True(bothEntered.Wait(TimeSpan.FromSeconds(5)));
            });
            var exportB = Task.Run(async () =>
            {
                using var lease = await coordinator.AcquireWriteAsync(ResourceAccessCoordinator.ExportFileKey(pathB));
                bothEntered.Signal();
                Assert.True(bothEntered.Wait(TimeSpan.FromSeconds(5)));
            });
            await Task.WhenAll(exportA, exportB);
        }

        // Conflicting operations on the same canonical path serialize cleanly via ResourceAccessCoordinator.
        var activeCount = 0;
        var maxOverlap = 0;
        var samePathTasks = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            var aliasPath = i % 2 == 0
                ? pathA
                : Path.Combine(temp.Root, "nested", "..", "out-a.assets");
            using var lease = await coordinator.AcquireWriteAsync(ResourceAccessCoordinator.FileKey(aliasPath));
            var nowActive = Interlocked.Increment(ref activeCount);
            lock (temp)
            {
                if (nowActive > maxOverlap)
                {
                    maxOverlap = nowActive;
                }
            }
            await Task.Delay(15);
            Interlocked.Decrement(ref activeCount);
        })).ToArray();
        await Task.WhenAll(samePathTasks);
        Assert.Equal(1, maxOverlap);

        // ExportCoordinator lock builder maps canonical output and shared source keys deterministically.
        var buildLocksMethod = typeof(ExportCoordinator).GetMethod("BuildExportResourceLocks", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(buildLocksMethod);
        var sourceItem = new AssetItem(new AssetHandle { OriginalPath = pathA, Name = "Hero", PathID = 1, Type = ClassIDType.TextAsset });
        var buildLocksArgs = new object?[] { pathB, temp.Root, new[] { sourceItem }, false, null };
        var builtLocks = (List<(string Key, bool Exclusive)>)buildLocksMethod!.Invoke(
            null,
            buildLocksArgs)!;
        Assert.True((bool)buildLocksArgs[3]!);
        Assert.Contains(builtLocks, l => l.Exclusive && ResourceAccessCoordinator.KeyComparer.Equals(l.Key, ResourceAccessCoordinator.ExportFileKey(pathB)));
        Assert.Contains(builtLocks, l => l.Exclusive && ResourceAccessCoordinator.KeyComparer.Equals(l.Key, ResourceAccessCoordinator.ExportDirectoryKey(temp.Root)));
        Assert.Contains(builtLocks, l => !l.Exclusive && ResourceAccessCoordinator.KeyComparer.Equals(l.Key, ResourceAccessCoordinator.FileKey(pathA)));

        // ModBatchQueueService blocks on an external exclusive write lease for the target source file.
        var batchQueue = new ModBatchQueueService();
        batchQueue.Enqueue(ModBatchQueuedItem.Create(
            sourceFilePath: pathA,
            serializedEntryName: "sharedassets0.assets",
            assetType: "TextAsset",
            assetName: "Doc",
            pathId: 1,
            summary: "Test edit",
            operation: new BatchTextAssetEdit("sharedassets0.assets", 1, System.Text.Encoding.UTF8.GetBytes("updated"))));
        using (await coordinator.AcquireWriteAsync(ResourceAccessCoordinator.FileKey(pathA)))
        {
            using var blockedCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var blockedEx = await Task.Run(() => Record.Exception(() =>
                batchQueue.ExecuteQueue(Path.Combine(temp.Root, "batch-out"), cancellationToken: blockedCts.Token)));
            Assert.IsAssignableFrom<OperationCanceledException>(blockedEx);
        }

        Assert.Equal(0, coordinator.TrackedKeyCount);

        // ModdingCoordinator refuses silent global ModBatchQueueService.Default fallback when multiple sessions are active.
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(temp.Root, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(temp.Root, "mod-history.json")),
            ProjectAnalysis = new AssetStudio.Analysis.ProjectAnalysisService(Path.Combine(temp.Root, "analysis"))
        });

        using var sessionA = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "multi-a",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx-a")
        }, activate: true);
        using var sessionB = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "multi-b",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx-b")
        }, activate: false);

        var moddingCoordinator = new ModdingCoordinator();
        Assert.Throws<InvalidOperationException>(() => moddingCoordinator.ResolveBatchQueue());
        Assert.Same(sessionA.ProjectSession.ModBatchQueue, moddingCoordinator.ResolveBatchQueue(explicitQueue: sessionA.ProjectSession.ModBatchQueue));
    }

    [Fact]
    public async Task ResourceAccessCoordinator_OwnedKeyScope_PreventsNestedReadDeadlockWhileStayingNonReentrantAndBlockingExternalCallers()
    {
        var coordinator = new ResourceAccessCoordinator();
        const string key = "file:owned-scope-test";

        // Direct AcquireRead/AcquireWrite remain strictly non-reentrant even inside an owned-key scope.
        var writeLease = await coordinator.AcquireWriteAsync(key);
        Task<IDisposable> reentrantRead;
        Task<IDisposable> reentrantWrite;
        Task externalAcquire;
        var staleFlowReadOk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task capturedFlowTask;

        using (var scope = coordinator.PushOwnedKeyScope(new[] { key }))
        {
            Assert.True(coordinator.IsKeyOwnedInCurrentFlow(key));

            // Nested AcquireReadIfNotOwnedInFlow succeeds in the same flow and child Task.Run.
            using (coordinator.AcquireReadIfNotOwnedInFlow(key))
            {
            }

            await Task.Run(() =>
            {
                using (coordinator.AcquireReadIfNotOwnedInFlow(key))
                {
                }
            }).WaitAsync(TimeSpan.FromSeconds(5));

            capturedFlowTask = Task.Run(async () =>
            {
                scopeReady.SetResult();
                await scopeDisposed.Task;
                staleFlowReadOk.SetResult(coordinator.IsKeyOwnedInCurrentFlow(key));
            });

            await scopeReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

            reentrantRead = coordinator.AcquireReadAsync(key).AsTask();
            reentrantWrite = coordinator.AcquireWriteAsync(key).AsTask();

            // An external flow without the ambient scope still blocks on AcquireReadIfNotOwnedInFlow.
            using (ExecutionContext.SuppressFlow())
            {
                externalAcquire = Task.Run(() =>
                {
                    Assert.False(coordinator.IsKeyOwnedInCurrentFlow(key));
                    using (coordinator.AcquireReadIfNotOwnedInFlow(key))
                    {
                    }
                });
            }

            await Task.Delay(40);
            Assert.False(reentrantRead.IsCompleted);
            Assert.False(reentrantWrite.IsCompleted);
            Assert.False(externalAcquire.IsCompleted);

            // Dispose the scope before releasing the write lease; a captured child flow must not see Released nodes as owned.
            scope.Dispose();
            scopeDisposed.SetResult();
            Assert.False(coordinator.IsKeyOwnedInCurrentFlow(key));
            Assert.False(await staleFlowReadOk.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await capturedFlowTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        writeLease.Dispose();
        using (await reentrantRead.WaitAsync(TimeSpan.FromSeconds(5))) { }
        using (await reentrantWrite.WaitAsync(TimeSpan.FromSeconds(5))) { }
        await externalAcquire.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, coordinator.TrackedKeyCount);
    }

    [Fact]
    public async Task EditingCoordinator_And_ModBatchQueueService_CompleteRealBundleEditsWithoutSelfDeadlock()
    {
        using var temp = new TempTestDir("bundle-edit-no-deadlock");
        var bundleCopy = Path.Combine(temp.Root, "fixture");
        File.Copy(FixtureBundlePath, bundleCopy);

        string entryName;
        long textAssetPathId;
        string textAssetName;
        using (var manager = new AssetsManager())
        {
            manager.LoadFiles(bundleCopy);
            var sf = Assert.Single(manager.assetsFileList);
            entryName = sf.fileName;
            var textAsset = sf.Objects.OfType<TextAsset>().First();
            textAssetPathId = textAsset.m_PathID;
            textAssetName = textAsset.m_Name;
        }

        var coordinator = ResourceAccessCoordinator.Shared;
        var fileKey = ResourceAccessCoordinator.FileKey(bundleCopy);

        // Single-asset bundle edit via EditingCoordinator must complete without self-deadlock.
        var replacementFile = Path.Combine(temp.Root, "replacement.txt");
        await File.WriteAllTextAsync(replacementFile, "edited-single-asset-payload");
        var editingCoordinator = new EditingCoordinator();
        var singleReport = await editingCoordinator.ExecuteTextAssetEditAsync(
            bundleCopy,
            entryName,
            textAssetPathId,
            textAssetName,
            replacementFile,
            Path.Combine(temp.Root, "single-out"),
            catalogPath: null,
            projectRoot: temp.Root).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains("verified", singleReport.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Queued bundle batch edit via ModBatchQueueService must complete without self-deadlock.
        var batchQueue = new ModBatchQueueService();
        batchQueue.Enqueue(ModBatchQueuedItem.Create(
            sourceFilePath: bundleCopy,
            serializedEntryName: entryName,
            assetType: "TextAsset",
            assetName: textAssetName,
            pathId: textAssetPathId,
            summary: "Batch TextAsset edit",
            operation: new BatchTextAssetEdit(entryName, textAssetPathId, System.Text.Encoding.UTF8.GetBytes("edited-batch-payload")),
            projectRoot: temp.Root));
        var batchResult = await Task.Run(() =>
            batchQueue.ExecuteQueue(Path.Combine(temp.Root, "batch-out"))).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, batchResult.TotalOperationsApplied);
        var editedBundlePath = Assert.Single(batchResult.Files).EditedFilePath;
        using (var reopened = new AssetsManager())
        {
            reopened.LoadFiles(editedBundlePath);
            var sf = Assert.Single(reopened.assetsFileList);
            Assert.Equal("edited-batch-payload", System.Text.Encoding.UTF8.GetString(Assert.IsType<TextAsset>(sf.ObjectsDic[textAssetPathId]).m_Script));
        }

        // Direct BundleRepackDispatcher call inside an exclusive write lease + owned-key scope completes while blocking an external reader.
        Task<IDisposable>? blockedExternalRead = null;
        using (await coordinator.AcquireWriteAsync(fileKey))
        using (coordinator.PushOwnedKeyScope(fileKey))
        {
            var directOut = Path.Combine(temp.Root, "direct-repack.bundle");
            await Task.Run(() => BundleRepackDispatcher.RepackBundleStreaming(
                bundleCopy,
                directOut,
                bundle =>
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        blockedExternalRead = Task.Run(async () => await coordinator.AcquireReadAsync(fileKey).ConfigureAwait(false));
                    }
                    Assert.False(blockedExternalRead.Wait(40));
                    var firstEntry = bundle.fileList.First(e => string.Equals(e.path, entryName, StringComparison.OrdinalIgnoreCase));
                    using var copy = new MemoryStream();
                    firstEntry.stream.Position = 0;
                    firstEntry.stream.CopyTo(copy);
                    return new[] { UnityFsStreamEntryMutation.FromBytes(firstEntry.path, copy.ToArray()) };
                },
                compression: UnityFsCompressionMode.Lz4,
                overwriteOutput: true)).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(blockedExternalRead);
            Assert.False(blockedExternalRead!.IsCompleted);
        }

        using (await blockedExternalRead!.WaitAsync(TimeSpan.FromSeconds(5))) { }
        Assert.Equal(0, coordinator.TrackedKeyCount);
    }

    [Fact]
    public async Task ExportNestedRead_WithQueuedWriter_CompletesWithoutFifoDeadlock()
    {
        using var temp = new TempTestDir("export-fifo-no-deadlock");
        var sourcePath = Path.Combine(temp.Root, "sharedassets0.assets");
        File.Copy(FixtureAssetsPath, sourcePath);

        using var manager = new AssetsManager();
        manager.LoadFiles(sourcePath);
        var sf = Assert.Single(manager.assetsFileList);
        var obj = sf.Objects.First();
        var item = new AssetItem(obj);

        var coordinator = ResourceAccessCoordinator.Shared;
        var fileKey = ResourceAccessCoordinator.FileKey(sourcePath);
        var exportService = new AssetExportService();

        foreach (var useSourceFilesLockedFlag in new[] { true, false })
        {
            using var outerRead = await coordinator.AcquireReadAsync(fileKey);
            var writerTask = Task.Run(async () =>
            {
                using var writeLease = await coordinator.AcquireWriteAsync(fileKey);
            });

            // Wait until the writer is queued behind outerRead so a non-skipped nested AcquireRead hits the FIFO barrier.
            await Task.Delay(50);
            Assert.False(writerTask.IsCompleted);

            var outDir = Path.Combine(temp.Root, useSourceFilesLockedFlag ? "out-flag" : "out-scope");
            using var ownedScope = useSourceFilesLockedFlag ? null : coordinator.PushOwnedKeyScope(fileKey);
            var summary = await Task.Run(() => exportService.ExportAssetsBatch(
                new[] { item },
                ExportMode.Raw,
                outDir,
                new AssetBatchExportOptions
                {
                    AssetsFiles = manager.assetsFileList,
                    MaxDegreeOfParallelism = 1,
                    SourceFilesLocked = useSourceFilesLockedFlag
                })).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, summary.Failed);
            Assert.Equal(1, summary.Exported);
            Assert.False(writerTask.IsCompleted);

            ownedScope?.Dispose();
            outerRead.Dispose();
            await writerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(0, coordinator.TrackedKeyCount);
    }

    [Fact]
    public async Task VideoPlayerTeardownQueue_ConcurrentPostDisposeActions_AllCompleteAndExitCleanlyWithoutSiblingCancellation()
    {
        var queue = new VideoPlayerTeardownQueue("PostDisposeConcurrencyTest");
        queue.Dispose();

        const int concurrentCount = 4;
        var executed = 0;
        var completed = 0;
        var active = 0;
        var maxConcurrency = 0;

        var tasks = Enumerable.Range(0, concurrentCount).Select(_ =>
            queue.EnqueueTeardownAsync(
                () =>
                {
                    var nowActive = Interlocked.Increment(ref active);
                    while (true)
                    {
                        var observedMax = Volatile.Read(ref maxConcurrency);
                        if (nowActive <= observedMax || Interlocked.CompareExchange(ref maxConcurrency, nowActive, observedMax) == observedMax)
                        {
                            break;
                        }
                    }

                    Thread.Sleep(15);
                    Interlocked.Increment(ref executed);
                    Interlocked.Decrement(ref active);
                },
                () => Interlocked.Increment(ref completed),
                timeoutMs: 3000)).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(concurrentCount, executed);
        Assert.Equal(concurrentCount, completed);
        Assert.Equal(1, maxConcurrency);

        // A slow post-dispose action timing out must not interrupt or stall a queued healthy post-dispose action.
        using var releaseSlow = new ManualResetEventSlim(false);
        var healthyRan = 0;
        var slowTask = queue.EnqueueTeardownAsync(
            () => releaseSlow.Wait(TimeSpan.FromSeconds(5)),
            timeoutMs: 120);
        var healthyTask = queue.EnqueueTeardownAsync(
            () => Interlocked.Increment(ref healthyRan),
            timeoutMs: 2000);

        await Task.WhenAll(slowTask, healthyTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, healthyRan);
        releaseSlow.Set();
    }

    [Fact]
    public async Task TaskCenterViewModel_DisposeFromBackgroundThread_DispatchesCollectionClearToUi()
    {
        var pendingUiActions = new ConcurrentQueue<Action>();
        var uiThreadId = Environment.CurrentManagedThreadId;
        var dispatchedThreadIds = new ConcurrentQueue<int>();

        using var service = new TaskCenterService();
        var vm = new TaskCenterViewModel(
            service: service,
            dispatchToUi: action =>
            {
                dispatchedThreadIds.Enqueue(Environment.CurrentManagedThreadId);
                if (Environment.CurrentManagedThreadId == uiThreadId)
                {
                    action();
                }
                else
                {
                    pendingUiActions.Enqueue(action);
                }
            },
            throttleMs: 0);

        using var handle = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.General,
            OperationKind = "test.dispose-affinity",
            Title = "Pending task"
        });

        Assert.NotEmpty(vm.Tasks);
        Assert.NotEmpty(vm.ActiveTasks);

        await Task.Run(() => vm.Dispose()).WaitAsync(TimeSpan.FromSeconds(5));

        // Off-UI Dispose must queue collection clearing onto _dispatchToUi instead of mutating immediately on the worker thread.
        Assert.NotEmpty(vm.Tasks);
        Assert.NotEmpty(pendingUiActions);

        while (pendingUiActions.TryDequeue(out var action))
        {
            action();
        }

        Assert.Empty(vm.Tasks);
        Assert.Empty(vm.ActiveTasks);
        Assert.Empty(vm.HistoryTasks);
        Assert.False(vm.CopyDiagnosticsCommand.CanExecute(null));
    }

    [Fact]
    public async Task ResourceLifetimeCoordinator_ExecuteUnifiedTeardownAsync_DisposesProjectSessionScopeAsync()
    {
        using var temp = new TempTestDir("teardown-session-async");
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(temp.Root, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(temp.Root, "mod-history.json")),
            ProjectAnalysis = new AssetStudio.Analysis.ProjectAnalysisService(Path.Combine(temp.Root, "analysis"))
        });

        var managedSession = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "async-dispose-test",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx")
        }, activate: true);
        var sessionScope = managedSession.ProjectSession;

        var events = new List<string>();
        var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: root.ProductivityStore,
            sessionRecoveryService: root.SessionRecovery);
        var host = new RecordingTeardownHost(
            events,
            sessionScope.AssetLoadingService,
            vm,
            sessionScope.AssetsManager,
            sessionScope.SqliteIndexCache,
            sessionScope);
        using var coordinator = new ResourceLifetimeCoordinator(ImmediateUiDispatcher.Instance);

        var result = await coordinator.ExecuteUnifiedTeardownAsync(host, indexingAwaitTimeout: TimeSpan.FromSeconds(5))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result);
        Assert.True(sessionScope.IsDisposed);
        Assert.True(coordinator.IsTornDown);
    }

    [Fact]
    public async Task ResourceAccessCoordinator_TryAcquireAndSQLiteZeroTimeout_RespectFairnessAndNeverAbandonLock()
    {
        var local = new ResourceAccessCoordinator();
        const string key = "file:try-acquire-fairness";

        Assert.True(local.TryAcquireRead(key, out var read1));
        Assert.True(local.TryAcquireRead(key, out var read2));
        Assert.False(local.TryAcquireWrite(key, out var blockedWrite));
        Assert.Null(blockedWrite);

        var queuedWriter = local.AcquireWriteAsync(key).AsTask();
        Assert.False(queuedWriter.IsCompleted);
        // Queued writer must block non-blocking readers from cutting in line.
        Assert.False(local.TryAcquireRead(key, out var bargingRead));
        Assert.Null(bargingRead);
        Assert.False(local.TryAcquireWrite(key, out var bargingWrite));
        Assert.Null(bargingWrite);

        read1!.Dispose();
        read2!.Dispose();
        using (var grantedWriter = await queuedWriter.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.False(local.TryAcquireRead(key, out var readDuringWrite));
            Assert.Null(readDuringWrite);
            Assert.False(local.TryAcquireWrite(key, out var writeDuringWrite));
            Assert.Null(writeDuringWrite);
        }

        Assert.True(local.TryAcquireWrite(key, out var finalWrite));
        finalWrite!.Dispose();
        Assert.Equal(0, local.TrackedKeyCount);

        using var temp = new TempTestDir("sqlite-try-acquire-zero");
        var dbPath = Path.Combine(temp.Root, "index.db");
        var tryAcquireMethod = typeof(SQLiteProjectIndexCache).GetMethod("TryAcquireDbWriteLock", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(tryAcquireMethod);

        var shared = ResourceAccessCoordinator.Shared;
        var dbKey = ResourceAccessCoordinator.ProjectIndexKey(dbPath);
        using (await shared.AcquireWriteAsync(dbKey))
        {
            var probe = (IDisposable?)tryAcquireMethod!.Invoke(null, new object[] { dbPath, TimeSpan.Zero });
            Assert.Null(probe);
        }

        // Uncontended zero-timeout probe succeeds and holds the exclusive lock until disposed.
        using (var acquired = (IDisposable?)tryAcquireMethod!.Invoke(null, new object[] { dbPath, TimeSpan.Zero }))
        {
            Assert.NotNull(acquired);
            Assert.False(shared.TryAcquireWrite(dbKey, out var concurrentWrite));
            Assert.Null(concurrentWrite);
        }

        // Contended reader with a queued writer must also cause zero-timeout probe to return null without stealing the lock.
        using (var reader = await shared.AcquireReadAsync(dbKey))
        {
            var pendingWriter = shared.AcquireWriteAsync(dbKey).AsTask();
            var probe = (IDisposable?)tryAcquireMethod!.Invoke(null, new object[] { dbPath, TimeSpan.Zero });
            Assert.Null(probe);
            Assert.False(pendingWriter.IsCompleted);
            reader.Dispose();
            using (await pendingWriter.WaitAsync(TimeSpan.FromSeconds(5))) { }
        }

        Assert.Equal(0, shared.TrackedKeyCount);
    }

    [Fact]
    public async Task AppUpdateCoordinator_DisposeRacingWithDownload_NeverStartsDownloadOrSetsError()
    {
        using var temp = new TempTestDir("update-dispose-race");
        var installDir = Path.Combine(temp.Root, "app");
        Directory.CreateDirectory(installDir);
        var liveExe = Path.Combine(installDir, "AssetStudio.Avalonia.exe");
        await File.WriteAllTextAsync(liveExe, "stub");

        var env = AppUpdateEnvironmentDetector.Detect(
            SemanticVersion.Parse("0.24.0"),
            installDir,
            liveExe,
            appImagePath: null,
            Path.Combine(temp.Root, "Updates"),
            isWindows: true,
            isLinux: false,
            isDevelopmentBuildOverride: false,
            isWritableOverride: true);

        var release = new GitHubReleaseInfo(
            TagName: "v0.25.0",
            Version: SemanticVersion.Parse("0.25.0"),
            Name: "AssetStudio v0.25.0",
            Body: "notes",
            HtmlUrl: "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.25.0",
            IsPrerelease: false,
            IsDraft: false,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Assets: new[]
            {
                new GitHubReleaseAsset(
                    "AssetStudio-win-x64-0.25.0.zip",
                    "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.25.0/AssetStudio-win-x64-0.25.0.zip",
                    1024,
                    "application/zip"),
                new GitHubReleaseAsset(
                    "SHA256SUMS.txt",
                    "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.25.0/SHA256SUMS.txt",
                    128,
                    "text/plain")
            });

        var client = new GatedReleaseClient(release);
        var settings = new AppSettings();
        var coordinator = new AppUpdateCoordinator(client, env, () => settings, s => settings = s);

        // Prime _latestRelease so DownloadAndStageCurrentUpdateAsync proceeds past the null-release check.
        var initialCheck = await coordinator.CheckManuallyAsync();
        Assert.Equal(AppUpdateCheckStatus.UpdateAvailable, initialCheck.Status);

        var secondCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SetGetLatestHook(async _ =>
        {
            secondCheckStarted.TrySetResult();
            await releaseSecondCheck.Task;
        });

        var secondCheckTask = coordinator.CheckManuallyAsync();
        await secondCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // DownloadAndStageCurrentUpdateAsync passes TryEnterOperation and waits on _operationGate synchronously.
        var downloadTask = coordinator.DownloadAndStageCurrentUpdateAsync();
        coordinator.Dispose();
        releaseSecondCheck.TrySetResult();

        await secondCheckTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => downloadTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, client.DownloadTextCallCount);
        Assert.Equal(0, client.DownloadFileCallCount);
        Assert.NotEqual(AppUpdateSessionStage.Error, coordinator.GetSnapshot().Stage);

        var downloadCtsField = typeof(AppUpdateCoordinator).GetField("_downloadCts", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(downloadCtsField);
        Assert.Null(downloadCtsField!.GetValue(coordinator));
    }

    [Fact]
    public async Task AssetExportService_PhysicalPathWithBangAcquiresReadLock_AndVirtualArchivePathDoesNot()
    {
        using var temp = new TempTestDir("export-bang-path");
        var bangDir = Path.Combine(temp.Root, "MyGame!");
        Directory.CreateDirectory(bangDir);
        var sourcePath = Path.Combine(bangDir, "sharedassets0.assets");
        File.Copy(FixtureAssetsPath, sourcePath);

        var isPhysicalMethod = typeof(AssetExportService).GetMethod("IsPhysicalFilePath", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(isPhysicalMethod);
        Assert.True((bool)isPhysicalMethod!.Invoke(null, new object?[] { sourcePath })!);
        Assert.False((bool)isPhysicalMethod.Invoke(null, new object?[] { Path.Combine(temp.Root, "pack.zip") + "!assets/sharedassets0.assets" })!);
        Assert.False((bool)isPhysicalMethod.Invoke(null, new object?[] { "archive:/CAB-123/sharedassets0.assets" })!);

        using var manager = new AssetsManager();
        manager.LoadFiles(sourcePath);
        var sf = Assert.Single(manager.assetsFileList);
        var item = new AssetItem(sf.Objects.First());
        var exportService = new AssetExportService();
        var coordinator = ResourceAccessCoordinator.Shared;
        var fileKey = ResourceAccessCoordinator.FileKey(sourcePath);

        using (await coordinator.AcquireWriteAsync(fileKey))
        {
            using var blockedCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var outDir = Path.Combine(temp.Root, "out-blocked");
            var ex = await Task.Run(() => Record.Exception(() => exportService.ExportAssetsBatch(
                new[] { item },
                ExportMode.Raw,
                outDir,
                new AssetBatchExportOptions
                {
                    AssetsFiles = manager.assetsFileList,
                    MaxDegreeOfParallelism = 1,
                    SourceFilesLocked = false,
                    ThrowOnCancellation = true
                },
                blockedCts.Token)));
            Assert.IsAssignableFrom<OperationCanceledException>(ex);
        }

        Assert.Equal(0, coordinator.TrackedKeyCount);
    }
}
