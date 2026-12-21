#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MediaPreviewAndScene3DConcurrencyTests : IDisposable
{
    private readonly string _tempDir;

    public MediaPreviewAndScene3DConcurrencyTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "AssetStudio_MediaPreviewScene3DTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task EphemeralBundleStore_AttachException_WakesConcurrentWaitersAndDisposesOpenedEntry()
    {
        var assetsPath = Path.Combine(_tempDir, "attach_fail.assets");
        await File.WriteAllBytesAsync(assetsPath, BuildMinimalAssetsFileBytes("2019.4.0f1"));

        using var mainAssetsManager = new AssetsManager();
        var diskResolver = new AssetDiskPathResolver(mainAssetsManager, static _ => null);
        var outcomes = new Scene3DShaderOutcomeTracker();
        AssetsManager? capturedManager = null;

        using var store = new EphemeralBundleStore(
            mainAssetsManager,
            diskResolver,
            outcomes,
            maxOpenBundles: 4,
            maxOpenBundleBytes: 4 * 1024 * 1024,
            onActiveManagerChanged: manager =>
            {
                if (manager != null)
                {
                    capturedManager = manager;
                    manager.assetsFileList = null!;
                }
            });

        try
        {
            var tableLock = typeof(EphemeralBundleStore).GetField("_bundleTableLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(store)!;
            var inFlightOpens = typeof(EphemeralBundleStore).GetField("_inFlightOpens", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(store)!;
            var countProperty = inFlightOpens.GetType().GetProperty("Count")!;

            Exception? firstEx = null;
            Exception? waiterEx = null;
            EphemeralBundleStore.CachedBundleEntry? firstResult = null;
            EphemeralBundleStore.CachedBundleEntry? waiterResult = null;

            var firstTask = Task.Run(() =>
            {
                try { firstResult = store.EnsureDiskFileLoaded(assetsPath, CancellationToken.None); }
                catch (Exception ex) { firstEx = ex; }
            });
            var waiterTask = Task.Run(() =>
            {
                try { waiterResult = store.EnsureDiskFileLoaded(assetsPath, CancellationToken.None); }
                catch (Exception ex) { waiterEx = ex; }
            });

            await Task.WhenAll(firstTask, waiterTask).WaitAsync(TimeSpan.FromSeconds(5));

            var exceptions = new[] { firstEx, waiterEx }.Where(static e => e != null).ToArray();
            Assert.NotEmpty(exceptions);
            Assert.All(exceptions, static e => Assert.IsType<NullReferenceException>(e));
            Assert.Null(firstResult);
            Assert.Null(waiterResult);

            lock (tableLock)
            {
                Assert.Equal(0, (int)countProperty.GetValue(inFlightOpens)!);
            }

            // Verify the underlying FileStream on the opened entry was released immediately.
            using var exclusiveStream = File.Open(assetsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(exclusiveStream.CanRead);

            // Also verify repeated concurrent waiter contention never hangs on a seeded in-flight gate.
            var failedPaths = (HashSet<string>)typeof(EphemeralBundleStore).GetField("_failedDiskPaths", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(store)!;
            lock (tableLock)
            {
                failedPaths.Clear();
            }

            var retryPath = Path.Combine(_tempDir, "attach_fail_retry.assets");
            await File.WriteAllBytesAsync(retryPath, BuildMinimalAssetsFileBytes("2019.4.0f1"));
            var seededGate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var addMethod = inFlightOpens.GetType().GetMethod("Add", new[] { typeof(string), typeof(TaskCompletionSource<object?>) })!;
            lock (tableLock)
            {
                addMethod.Invoke(inFlightOpens, new object[] { Path.GetFullPath(retryPath), seededGate });
            }

            var blockedWaiter = Task.Run(() => store.EnsureDiskFileLoaded(retryPath, CancellationToken.None));
            await Task.Delay(30);
            Assert.False(blockedWaiter.IsCompleted);

            lock (tableLock)
            {
                inFlightOpens.GetType().GetMethod("Remove", new[] { typeof(string) })!.Invoke(inFlightOpens, new object[] { Path.GetFullPath(retryPath) });
            }

            seededGate.TrySetResult(null);
            var retryEx = await Record.ExceptionAsync(() => blockedWaiter.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(retryEx is NullReferenceException or null);
        }
        finally
        {
            if (capturedManager != null)
            {
                capturedManager.assetsFileList = new List<SerializedFile>();
            }
        }
    }

    [Fact]
    public async Task Scene3DShaderTransitionGate_RunsOffCallerThreadOutsideSyncLockInFifoOrder()
    {
        var gate = new Scene3DShaderTransitionGate(static () => { });
        var callerThreadId = Environment.CurrentManagedThreadId;
        var enteredFirst = new ManualResetEventSlim(false);
        var releaseFirst = new ManualResetEventSlim(false);
        var orderLock = new object();
        var order = new List<int>();
        var activeCount = 0;
        var maxActiveCount = 0;
        int firstWorkerThreadId = -1;
        var canReadCurrentTaskInsideFirst = false;

        var first = gate.EnqueueTeardown(
            clearPending: null,
            disposeResources: () =>
            {
                firstWorkerThreadId = Environment.CurrentManagedThreadId;
                var current = gate.CurrentTeardownTask;
                canReadCurrentTaskInsideFirst = current != null;

                var activeNow = Interlocked.Increment(ref activeCount);
                UpdateMax(ref maxActiveCount, activeNow);
                enteredFirst.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(5));
                lock (orderLock)
                {
                    order.Add(1);
                }

                Interlocked.Decrement(ref activeCount);
            },
            awaitCompletion: null,
            requestLohCompaction: false);

        Assert.True(enteredFirst.Wait(TimeSpan.FromSeconds(5)));
        Assert.NotEqual(callerThreadId, firstWorkerThreadId);
        Assert.True(canReadCurrentTaskInsideFirst);

        // Verify _sync is not held while teardown #1 is executing.
        var syncObj = typeof(Scene3DShaderTransitionGate).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(gate)!;
        Assert.True(Monitor.TryEnter(syncObj, TimeSpan.FromMilliseconds(200)));
        Monitor.Exit(syncObj);

        var second = gate.EnqueueTeardown(
            clearPending: null,
            disposeResources: () =>
            {
                var activeNow = Interlocked.Increment(ref activeCount);
                UpdateMax(ref maxActiveCount, activeNow);
                Thread.Sleep(15);
                lock (orderLock)
                {
                    order.Add(2);
                }

                Interlocked.Decrement(ref activeCount);
            },
            awaitCompletion: null,
            requestLohCompaction: false);

        var third = gate.EnqueueTeardown(
            clearPending: null,
            disposeResources: () =>
            {
                var activeNow = Interlocked.Increment(ref activeCount);
                UpdateMax(ref maxActiveCount, activeNow);
                lock (orderLock)
                {
                    order.Add(3);
                }

                Interlocked.Decrement(ref activeCount);
            },
            awaitCompletion: null,
            requestLohCompaction: false);

        releaseFirst.Set();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { 1, 2, 3 }, order);
        Assert.Equal(1, maxActiveCount);

        // A cancelled waitTask must still run onReady when the caller token is not cancelled.
        var canceledTeardown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitSchedule = gate.ScheduleAfterTeardownAsync(
            canceledTeardown.Task,
            CancellationToken.None,
            () => readyCalled.TrySetResult(true));
        canceledTeardown.TrySetCanceled();
        await waitSchedule.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await readyCalled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task VideoPreviewSessionCoordinator_CoalescedCaller1Cancel_DoesNotAbortCaller2()
    {
        using var coordinator = new VideoPreviewSessionCoordinator(_tempDir, maxCachedTempFiles: 2);
        var sessionId = coordinator.BeginSession("clip_shared");

        var workerStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var caller1 = coordinator.PrepareOrReuseFileAsync(
            "clip_shared",
            sessionId,
            ct =>
            {
                Interlocked.Increment(ref invocations);
                workerStarted.TrySetResult(ct);
                allowFinish.Task.Wait(TimeSpan.FromSeconds(5));
                ct.ThrowIfCancellationRequested();
                var outPath = Path.Combine(_tempDir, "shared_video.webm");
                File.WriteAllBytes(outPath, new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x01, 0x02 });
                return new VideoPreviewPreparedFile("clip_shared", outPath, 6, isOwnedTempFile: true);
            },
            ExecutionContextToken.Empty,
            readCurrentContext: null,
            sourceFilePath: null,
            operationScope: null,
            externalCancellationToken: cts1.Token);

        var workerToken = await workerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var caller2 = coordinator.PrepareOrReuseFileAsync(
            "clip_shared",
            sessionId,
            _ => throw new InvalidOperationException("Coalesced caller must not launch a second worker."),
            ExecutionContextToken.Empty,
            readCurrentContext: null,
            sourceFilePath: null,
            operationScope: null,
            externalCancellationToken: cts2.Token);

        // Give caller #2 time to coalesce onto the active in-flight slot before canceling caller #1.
        await Task.Delay(50);
        cts1.Cancel();

        var result1 = await caller1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result1);
        Assert.False(workerToken.IsCancellationRequested);

        allowFinish.TrySetResult();
        var result2 = await caller2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result2);
        Assert.Equal("clip_shared", result2!.AssetIdKey);
        Assert.True(File.Exists(result2.FilePath));
        Assert.Equal(1, invocations);

        // When all coalesced waiters cancel, the shared worker token must be canceled.
        var session2 = coordinator.BeginSession("clip_all_cancel");
        var worker2Started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker2Canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cA = new CancellationTokenSource();
        using var cB = new CancellationTokenSource();

        var wA = coordinator.PrepareOrReuseFileAsync(
            "clip_all_cancel",
            session2,
            ct =>
            {
                worker2Started.TrySetResult(ct);
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                {
                    worker2Canceled.TrySetResult(true);
                    ct.ThrowIfCancellationRequested();
                }

                return null;
            },
            ExecutionContextToken.Empty,
            readCurrentContext: null,
            sourceFilePath: null,
            operationScope: null,
            externalCancellationToken: cA.Token);

        var token2 = await worker2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var wB = coordinator.PrepareOrReuseFileAsync(
            "clip_all_cancel",
            session2,
            _ => null,
            ExecutionContextToken.Empty,
            readCurrentContext: null,
            sourceFilePath: null,
            operationScope: null,
            externalCancellationToken: cB.Token);

        await Task.Delay(50);
        cA.Cancel();
        Assert.Null(await wA.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(token2.IsCancellationRequested);

        cB.Cancel();
        Assert.Null(await wB.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await worker2Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AudioPlaybackService_ConcurrentDisposeDuringLoadAsync_NeverLeavesLiveBackendOrLeaksTempFiles()
    {
        var enteredLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeControlledAudioPreviewBackend(enteredLoad, allowFinish);
        var factory = new DelegateAudioPreviewBackendFactory("Fake", "fail", static _ => true, () => backend);

        var service = new AudioPlaybackService(new[] { factory }, tempDirectory: _tempDir);
        var loadTask = service.LoadAsync(
            "clip-dispose",
            _ => new AudioPreviewSource(new byte[] { 0x52, 0x49, 0x46, 0x46, 0x01, 0x02, 0x03, 0x04 }, ".wav", 500, "test"));

        await enteredLoad.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.Dispose();
        allowFinish.TrySetResult();

        var result = await loadTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AudioPreviewResult.Cancelled, result);
        Assert.Null(service.ActiveBackend);
        Assert.True(backend.DisposeCount >= 1);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        string[] leftovers;
        do
        {
            leftovers = Directory.GetFiles(_tempDir, AudioPlaybackService.TempFilePrefix + "*");
            if (leftovers.Length == 0)
            {
                break;
            }

            await Task.Delay(25);
        }
        while (DateTime.UtcNow < deadline);

        Assert.Empty(leftovers);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.LoadAsync(
            "clip-after-dispose",
            _ => new AudioPreviewSource(new byte[] { 1, 2, 3, 4 }, ".wav", 100, "test")));
        Assert.Empty(Directory.GetFiles(_tempDir, AudioPlaybackService.TempFilePrefix + "*"));
    }

    [Fact]
    public async Task StructuredAssetPreviewCoordinator_PostDisposeDoesNotInstallCts_AndConcurrentReplaceNeverThrowsOde()
    {
        using var previewSession = new PreviewSessionViewModel();
        var callbacks = new StructuredAssetPreviewHostCallbacks
        {
            GetAssetsManager = () => new AssetsManager(),
            GetSqliteCache = () => null!,
            GetCurrentScanResult = () => null,
            GetCurrentCacheFolderPath = () => _tempDir,
            GetCurrentProjectAnalysisReport = () => null,
            GetProjectContextRoot = () => null,
            GetProjectContextName = () => null,
            GetPreviewSession = () => previewSession,
            GetDialogService = () => null!,
            IsClosingOrClosed = () => false,
            GetLoadedFilesSnapshot = () => new List<SerializedFile>(),
            EnsureLazyAssetReadyForPreview = static _ => { },
            ResolveAssetForPreview = static _ => null,
            MonoBehaviourToTypeTreeAsync = static (_, _) => Task.FromResult(new TypeTree()),
            SetActivePreviewDependencyFiles = static _ => { },
            LoadTexturePreviewThumbnail = static (_, _) => null,
            MaxInlinePreviewTextureDimension = 256,
            ResolveTexturePPtrForOwnerPreview = static (_, _) => null,
            FindTextureForMaterial = static _ => null,
            EnhanceFontAtlasVisibility = static _ => { },
            ResolveSceneDependencyDiskPath = static _ => null,
            RemovePendingFileFromProgressiveQueue = static _ => { },
            AttachHydratedLazySceneFile = static (_, _) => { },
            PrioritizeUserInteraction = static () => { },
            IncrementForegroundLazyLoad = static () => { },
            DecrementForegroundLazyLoad = static () => { },
            UpdateStatus = static _ => { },
            Log = static (_, _) => { },
            ExecuteSelectAssemblyExplorerTypeCommand = static _ => { },
            IsScriptTabSelected = static () => false,
            GetSelectedAssetItem = static () => null,
            PreviewSelectedAssetImmediately = static () => { }
        };

        var coordinator = new StructuredAssetPreviewCoordinator(callbacks);
        var tasks = Enumerable.Range(0, 8).Select(workerIdx => Task.Run(() =>
        {
            _ = workerIdx;
            for (int i = 0; i < 200; i++)
            {
                var token = coordinator.BeginStructuredInspectorLoad();
                _ = token.IsCancellationRequested;
                var current = coordinator.GetCurrentStructuredInspectorToken();
                _ = current.IsCancellationRequested;
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.Dispose();

        var postDisposeToken = coordinator.BeginStructuredInspectorLoad();
        Assert.True(postDisposeToken.IsCancellationRequested);
        Assert.True(coordinator.GetCurrentStructuredInspectorToken().IsCancellationRequested);

        var holderField = typeof(StructuredAssetPreviewCoordinator)
            .GetField("_structuredInspectorLoadHolder", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(holderField.GetValue(coordinator));

        var doc = await coordinator.PrepareStructuredInspectorDocumentAsync(
            new StructuredInspectorSelection(null, null, null));
        Assert.Null(doc);
        Assert.Null(holderField.GetValue(coordinator));
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }

    private static byte[] BuildMinimalAssetsFileBytes(string unityVersion)
    {
        byte[] metadata;
        using (var metaMs = new MemoryStream())
        using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            metaBw.Write(Encoding.UTF8.GetBytes(unityVersion));
            metaBw.Write((byte)0);
            metaBw.Write((int)BuildTarget.StandaloneWindows64);
            metaBw.Write(false);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write((byte)0);
            metaBw.Flush();
            metadata = metaMs.ToArray();
        }

        const int headerSize = 20;
        uint totalSize = (uint)(headerSize + metadata.Length);
        var fullBytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), totalSize);
        fullBytes[16] = 0;
        Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);
        return fullBytes;
    }

    private sealed class FakeControlledAudioPreviewBackend : IAudioPreviewBackend
    {
        private readonly TaskCompletionSource _enteredLoad;
        private readonly TaskCompletionSource _allowFinish;
        private int _disposeCount;

        public FakeControlledAudioPreviewBackend(TaskCompletionSource enteredLoad, TaskCompletionSource allowFinish)
        {
            _enteredLoad = enteredLoad;
            _allowFinish = allowFinish;
        }

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string BackendName => "Fake";
        public string PlaybackFailureMessage => "fail";
        public bool CanSeek => false;
        public bool IsPlaying => false;
        public bool IsEnded => false;
        public double PositionSeconds => 0;
        public double DurationSeconds => 0.5;

        public event EventHandler? EndReached
        {
            add { }
            remove { }
        }

        public async Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken)
        {
            _enteredLoad.TrySetResult();
            await _allowFinish.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return true;
        }

        public Task<bool> PlayFromStartAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void Restart() { }
        public void Seek(double seconds) { }
        public void SetVolume(int volume) { }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }
    }
}
