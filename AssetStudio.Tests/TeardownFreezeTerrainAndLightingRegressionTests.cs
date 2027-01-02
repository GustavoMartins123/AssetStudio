#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using Avalonia.Platform;
using Microsoft.Data.Sqlite;
using Xunit;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class TeardownFreezeTerrainAndLightingRegressionTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; }

        public TempDirectory(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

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

    private sealed class DedicatedUiThreadDispatcher : IUiDispatcher, IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        private int _disposed;

        public DedicatedUiThreadDispatcher()
        {
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "TestDedicatedUiThread"
            };
            _thread.Start();
        }

        public int UiThreadId => _thread.ManagedThreadId;

        public bool CheckAccess() => Thread.CurrentThread.ManagedThreadId == _thread.ManagedThreadId;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (Volatile.Read(ref _disposed) != 0) return;
            _queue.Add(action);
        }

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }

            // Use default TaskCompletionSource (RunContinuationsAsynchronously NOT set) to match
            // Avalonia DispatcherOperation completing synchronously on the UI thread.
            var tcs = new TaskCompletionSource();
            _queue.Add(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            ArgumentNullException.ThrowIfNull(func);
            if (CheckAccess())
            {
                return Task.FromResult(func());
            }

            var tcs = new TaskCompletionSource<T>();
            _queue.Add(() =>
            {
                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public Task InvokeAsync(Func<Task> asyncAction, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            ArgumentNullException.ThrowIfNull(asyncAction);
            if (CheckAccess())
            {
                return asyncAction();
            }

            var tcs = new TaskCompletionSource();
            _queue.Add(async () =>
            {
                try
                {
                    await asyncAction().ConfigureAwait(false);
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            ArgumentNullException.ThrowIfNull(asyncFunc);
            if (CheckAccess())
            {
                return asyncFunc();
            }

            var tcs = new TaskCompletionSource<T>();
            _queue.Add(async () =>
            {
                try
                {
                    var result = await asyncFunc().ConfigureAwait(false);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        private void RunLoop()
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                action();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _queue.CompleteAdding();
            if (Thread.CurrentThread.ManagedThreadId != _thread.ManagedThreadId)
            {
                _thread.Join(TimeSpan.FromSeconds(5));
            }
            _queue.Dispose();
        }
    }

    private sealed class ThreadTrackingTeardownHost : IResourceLifetimeTeardownHost, IDisposable
    {
        private readonly DedicatedUiThreadDispatcher _ui;
        public readonly ConcurrentDictionary<string, bool> RanOnUiThread = new(StringComparer.Ordinal);

        public ThreadTrackingTeardownHost(
            DedicatedUiThreadDispatcher ui,
            AssetLoadingService loadingService,
            MainWindowViewModel viewModel,
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            ProjectSessionScope sessionScope,
            WorkspaceScope workspaceScope,
            RenderDeviceScope renderDeviceScope)
        {
            _ui = ui;
            LoadingService = loadingService;
            ViewModel = viewModel;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            ProjectSessionScope = sessionScope;
            WorkspaceScope = workspaceScope;
            RenderDeviceScope = renderDeviceScope;
        }

        public AssetLoadingService LoadingService { get; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public AssemblyLoader AssemblyLoader { get; } = new();
        public SQLiteProjectIndexCache SqliteCache { get; }
        public ProjectSessionCoordinatorService ProjectSessionCoordinatorService { get; } = new();
        public PreviewResolutionCoordinatorService PreviewResolutionCoordinatorService { get; } = new();
        public ProjectSessionScope? ProjectSessionScope { get; }
        public WorkspaceScope? WorkspaceScope { get; }
        public RenderDeviceScope? RenderDeviceScope { get; }
        public ApplicationCompositionRoot? OwnedCompositionRoot => null;
        public bool UsesExplicitTeardownStages => true;

        private void Record(string name) => RanOnUiThread[name] = _ui.CheckAccess();

        public void SnapshotAndSaveWorkspaceTabsIfReady() => Record(nameof(SnapshotAndSaveWorkspaceTabsIfReady));
        public void TeardownActiveProjectSession() => Record(nameof(TeardownActiveProjectSession));
        public void CancelLazySceneHierarchyOperations() { }
        public void CancelProgressiveScan() { }
        public void CancelProjectAnalysis() { }
        public void CancelPendingArenaCoalescedSort() { }
        public void CancelPendingPreview() { }
        public void CancelRequestCoordinators() { }
        public void CancelPreloader() { }
        public void StopMediaAndTimersForNavigation() { }
        public void FlushAvatarPreviewSettingsSave() => Record(nameof(FlushAvatarPreviewSettingsSave));
        public void CancelAdditionalTeardownWork() { }
        public void ClearPreviewAndAnimationCaches() => Record(nameof(ClearPreviewAndAnimationCaches));
        public void TeardownWorkspaceAndPreviews() { }
        public void DetachUiEventHandlersAndTimers() { }
        public void DisposeMediaAndAudioServices() { }
        public void ClearUiCollectionsAndSessionState() => Record(nameof(ClearUiCollectionsAndSessionState));
        public void RestoreStaticHooks() { }
        public void ClearAuxiliaryStaticCaches() => Record(nameof(ClearAuxiliaryStaticCaches));
        public void DisposeAuxiliaryRuntimes() => Record(nameof(DisposeAuxiliaryRuntimes));
        public void DetachDataContext() => Record(nameof(DetachDataContext));
        public void CloseConnectionsForTeardown() => Record(nameof(CloseConnectionsForTeardown));
        public Task CloseConnectionsForTeardownAsync()
        {
            Record(nameof(CloseConnectionsForTeardownAsync));
            return Task.CompletedTask;
        }
        public void ReleaseFilesForTeardown() => Record(nameof(ReleaseFilesForTeardown));
        public Task ReleaseFilesForTeardownAsync()
        {
            Record(nameof(ReleaseFilesForTeardownAsync));
            return Task.CompletedTask;
        }
        public void DisposeProjectContextForTeardown() => Record(nameof(DisposeProjectContextForTeardown));

        public void Dispose()
        {
            ProjectSessionCoordinatorService.Dispose();
            PreviewResolutionCoordinatorService.Dispose();
        }
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    [Fact]
    public async Task ResourceLifetimeCoordinator_ExecuteOrderedTeardownAsync_RunsNonUiStagesOffUiThread()
    {
        using var temp = new TempDirectory("rlc-off-ui-");
        using var ui = new DedicatedUiThreadDispatcher();
        using var appRoot = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ui,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(temp.Path, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(temp.Path, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(temp.Path, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(temp.Path, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(temp.Path, "analysis"))
        });
        var sessionScope = appRoot.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "off-ui-session",
            ProjectRootPath = temp.Path,
            IndexCacheDirectory = Path.Combine(temp.Path, "idx")
        });
        var workspaceScope = appRoot.CreateWorkspaceScope(projectSession: sessionScope);
        var renderDeviceScope = appRoot.RenderDeviceScopeFactory.Create("off-ui-render-device");
        bool? renderDeviceDisposeOnUi = null;
        renderDeviceScope.AttachDevice(
            new CallbackDisposable(() => renderDeviceDisposeOnUi = ui.CheckAccess()),
            ShaderPreviewBackendKind.OpenGL,
            "TestDevice");

        using var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: appRoot.ProductivityStore,
            sessionRecoveryService: appRoot.SessionRecovery);

        using var host = new ThreadTrackingTeardownHost(
            ui,
            sessionScope.AssetLoadingService,
            vm,
            sessionScope.AssetsManager,
            sessionScope.SqliteIndexCache,
            sessionScope,
            workspaceScope,
            renderDeviceScope);

        using var coordinator = new ResourceLifetimeCoordinator(ui);
        bool completed = await ui.InvokeAsync(() => coordinator.ExecuteUnifiedTeardownAsync(host, WaitTimeout)).WaitAsync(WaitTimeout);
        Assert.True(completed);

        Assert.True(host.RanOnUiThread[nameof(ThreadTrackingTeardownHost.ClearUiCollectionsAndSessionState)]);
        Assert.True(host.RanOnUiThread[nameof(ThreadTrackingTeardownHost.DisposeAuxiliaryRuntimes)]);
        Assert.True(host.RanOnUiThread[nameof(ThreadTrackingTeardownHost.DisposeProjectContextForTeardown)]);

        Assert.False(host.RanOnUiThread[nameof(ThreadTrackingTeardownHost.CloseConnectionsForTeardownAsync)]);
        Assert.False(host.RanOnUiThread[nameof(ThreadTrackingTeardownHost.ReleaseFilesForTeardown)]);
        Assert.False(host.RanOnUiThread[nameof(ThreadTrackingTeardownHost.ReleaseFilesForTeardownAsync)]);
        Assert.Equal(false, renderDeviceDisposeOnUi);
    }

    [Fact]
    public async Task SQLiteProjectIndexCache_Dispose_WithActiveConcurrentReader_CompletesWithoutStalling()
    {
        using var temp = new TempDirectory("sqlite-wal-reader-");
        string projectRoot = Path.Combine(temp.Path, "proj");
        string cacheRoot = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(cacheRoot);

        string dummyFile = Path.Combine(projectRoot, "level0");
        await File.WriteAllBytesAsync(dummyFile, [1, 2, 3, 4]);
        var scan = new ProjectScanResult(
            projectRoot,
            [new ScannedFileInfo(dummyFile, 4, ProjectFileKind.SerializedFile, File.GetLastWriteTimeUtc(dummyFile).Ticks)]);

        var cache = new SQLiteProjectIndexCache(cacheRoot);
        var signature = cache.GetFolderSignature(scan);
        cache.SaveIndexingProgress(
            projectRoot,
            signature,
            scan,
            new IndexingProgressUpdate
            {
                Status = "completed",
                TotalFiles = 1,
                ProcessedFiles = 1,
                PendingFiles = 0,
                PercentComplete = 100.0
            });

        string dbPath = Directory.GetFiles(cacheRoot, "*.db").Single();
        var readCsb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        using var concurrentReader = new SqliteConnection(readCsb.ToString());
        concurrentReader.Open();
        using var readTx = concurrentReader.BeginTransaction();
        using (var cmd = concurrentReader.CreateCommand())
        {
            cmd.Transaction = readTx;
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            _ = cmd.ExecuteScalar();
        }

        // Dispose must not deadlock or stall when a concurrent reader pins the WAL.
        var disposeTask = Task.Run(() => cache.Dispose());
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class TrackedResource : IImportedGpuResource
    {
        public bool IsDisposed { get; private set; }
        public Task ImportCompleted => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StuckCompositorBackend : ID3D11PreviewSurfaceBackend
    {
        public bool IsReady { get; set; } = true;
        public long? AdapterLuid => 0x1234L;
        public List<TrackedResource> Imported { get; } = new();
        public TaskCompletionSource? UpdateGate { get; set; }

        public Task<bool> InitializeAsync(nint ownerHandle) => Task.FromResult(true);
        public IImportedGpuResource ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties)
        {
            var r = new TrackedResource();
            Imported.Add(r);
            return r;
        }

        public Task UpdateWithKeyedMutexAsync(IImportedGpuResource image, uint acquireIndex, uint releaseIndex)
            => UpdateGate?.Task ?? Task.CompletedTask;

        public void SetVisualSize(double width, double height) { }
        public void SetVisualBounds(double offsetX, double offsetY, double width, double height) { }
        public void SetVisualOpacity(float opacity) { }
        public void DisposeSurface() => IsReady = false;
    }

    [Fact]
    public async Task PreviewGpuSurface_ResetAsync_BoundsStuckOperationWithoutPrematureDisposal()
    {
        var backend = new StuckCompositorBackend();
        var stuckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.UpdateGate = stuckGate;

        await using var surface = new PreviewGpuSurface(
            backend,
            boundsProvider: static () => (320, 180),
            operationTimeout: TimeSpan.FromMilliseconds(30),
            resetDrainTimeout: TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAsync<PreviewGpuSurface.PreviewPresentDeferredTimeoutException>(() =>
            surface.PresentSharedHandleAsync((nint)0x4001, 320, 180, slot: 0));
        var imported = Assert.Single(backend.Imported);
        Assert.False(imported.IsDisposed);

        // ResetAsync must return boundedly instead of hanging forever, AND must keep the in-flight
        // resource pinned until the compositor operation actually finishes.
        await surface.ResetAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(imported.IsDisposed);
        Assert.True(surface.HasInFlightTimedOutOperation);

        // Once the straggler compositor operation finally finishes, the resource retires asynchronously.
        stuckGate.SetResult();
        Assert.True(SpinWait.SpinUntil(() => imported.IsDisposed && !surface.HasInFlightTimedOutOperation, TimeSpan.FromSeconds(2)));
    }

    private sealed class ManualSyncContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));

        public void PumpAll()
        {
            while (_posted.TryDequeue(out var item))
            {
                item.Callback(item.State);
            }
        }
    }

    [Fact]
    public async Task TransitionGate_DrainSynchronous_WithActiveSyncContext_DoesNotDeadlockUiThread()
    {
        var manualCtx = new ManualSyncContext();
        var prevCtx = SynchronizationContext.Current;
        using var state = new Scene3DShaderViewSessionState();
        var completionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var teardownTask = state.TransitionGate.EnqueueTeardown(
            clearPending: null,
            disposeResources: null,
            awaitCompletion: () => completionGate.Task,
            requestLohCompaction: false);

        SynchronizationContext.SetSynchronizationContext(manualCtx);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            state.TransitionGate.DrainSynchronous(TimeSpan.FromSeconds(5));
        }
        finally
        {
            sw.Stop();
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"DrainSynchronous blocked active SynchronizationContext for {sw.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.False(teardownTask.IsCompleted);

        completionGate.SetResult();
        await teardownTask.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task EphemeralBundleStore_TrimToCapacity_SkipsWriteLockWhenUnderCapacity()
    {
        using var am = new AssetsManager();
        using var store = new EphemeralBundleStore(
            am,
            new AssetDiskPathResolver(am, static _ => null),
            new Scene3DShaderOutcomeTracker(),
            maxOpenBundles: 4,
            maxOpenBundleBytes: 64L * 1024 * 1024,
            onActiveManagerChanged: _ => { });

        using var readerEntered = new ManualResetEventSlim(false);
        using var releaseReader = new ManualResetEventSlim(false);
        var readerTask = Task.Run(() =>
        {
            store.ExecuteUnderReadLock(() =>
            {
                readerEntered.Set();
                releaseReader.Wait(WaitTimeout);
            });
        });

        Assert.True(readerEntered.Wait(WaitTimeout));
        try
        {
            var trimTask = Task.Run(() =>
            {
                store.TrimToCapacity();
                store.TryTrimToCapacityNonBlocking();
            });
            await trimTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseReader.Set();
            await readerTask.WaitAsync(WaitTimeout);
        }
    }

    private sealed class FakeClock
    {
        public const long Frequency = 1_000_000;
        private long _ticks = 10_000;
        public long Now() => Volatile.Read(ref _ticks);
        public void AdvanceMs(double ms) => Interlocked.Add(ref _ticks, (long)Math.Round(ms * Frequency / 1000.0));
    }

    private sealed class MinimalStallHost : ISceneRenderingHost, IDisposable
    {
        public bool IsClosingOrClosed { get; set; }
        public bool IsWindowMinimized { get; set; }
        public bool IsRenderingPaused { get; set; }
        public bool IsViewportAvailable { get; set; } = true;
        public bool IsSceneModeActive { get; set; } = true;
        public bool IsShaderViewEnabled { get; set; } = true;
        public bool IsShaderViewAvailable { get; set; } = true;
        public bool IsMeshDebugModeActive { get; set; }
        public bool ShowInactiveObjects { get; set; }
        public bool Uses2DRenderer { get; set; }
        public bool EnableShadows { get; set; } = true;
        public bool EnableSkybox { get; set; } = true;
        public bool EnableSceneFog { get; set; } = true;
        public bool IsWalkModeActive { get; set; }
        public bool IsAssetStreamingActive { get; set; }
        public bool IsMeshStreamingActive { get; set; }
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot { get; set; }
        public AssetsManager AssetsManager { get; } = new();
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => null;
        public bool SupportsZeroCopyD3D11Interop => false;
        public long? PreferredD3D11AdapterLuid => null;
        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => 1;
        public (int Width, int Height) GetPendingTargetPixelSize() => (640, 480);
        public Scene3DShaderViewRequest? CaptureViewRequest() => null;
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => true;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() { }
        public void StopFrameLoop() { }
        public void SetShaderFrame(Scene3DShaderFrame? frame, Mat4? renderedViewProj = null) { }
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) { }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() { }
        public void ResumeAfterHiddenTab() { }
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        public void SetShaderViewStatusText(string text) { }
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync() => Task.CompletedTask;
        public Task ResetGpuSurfaceAsync() => Task.CompletedTask;
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => Task.CompletedTask;
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) => Task.CompletedTask;
        public void StreamTexturesForFallbackEdits(
            Scene3DPreviewSnapshot snapshot,
            Func<bool> shouldCancel,
            Func<int, bool> textureIndexFilter,
            Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
            Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
            CancellationToken cancellationToken) { }

        public void Dispose() => AssetsManager.Dispose();
    }

    [Fact]
    public void SceneRenderingCoordinator_DoesNotArmStallMonitor_WhileDrawableContentNotReady()
    {
        var clock = new FakeClock();
        using var host = new MinimalStallHost();
        using var idleWorker = new Scene3DShaderViewWorker(static () => throw new InvalidOperationException("renderer should not be created"));
        using var state = new Scene3DShaderViewSessionState
        {
            Generation = 1,
            Worker = idleWorker,
            Snapshot = new Scene3DPreviewSnapshot { SceneTitle = "EmptyPrepScene" }
        };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        var recordMethod = typeof(SceneRenderingCoordinator).GetMethod(
            "RecordCapturedFrameState",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var req = new Scene3DShaderViewRequest(
            Mat4.Identity,
            Mat4.Identity,
            Vec3.Zero,
            640,
            480,
            state.Snapshot,
            Array.Empty<Scene3DShaderViewItem>(),
            OverrideVersion: 1);

        _ = recordMethod.Invoke(coordinator, [req, 1L, true, true, idleWorker]);
        clock.AdvanceMs(3000.0);
        Assert.Null(coordinator.StallMonitor.EvaluateNow());

        // Once skybox or drawable content is ready, new input arms the stall monitor normally.
        state.HasSkybox = true;
        _ = recordMethod.Invoke(coordinator, [req with { OverrideVersion = 2 }, 2L, false, true, idleWorker]);
        clock.AdvanceMs(2100.0);
        var stall = coordinator.StallMonitor.EvaluateNow();
        Assert.NotNull(stall);
        Assert.Equal(SceneStallLevel.Critical2000Ms, stall!.Value.Level);

        state.Worker = null;
    }

    [Fact]
    public void LightProbes_StreamingTypeTree_ParsesCanonicalEmptyAndSupportsCancellation()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-lp-stream", "2022.3.39f1");
        var nodes = BuildCanonicalLightProbesTypeTree();

        byte[] payload = BuildCanonicalLightProbesPayload(
            name: "SyntheticProbes",
            tetCount: 3,
            hullRayCount: 2,
            probeSetCount: 1,
            probeCount: 4,
            nonTetCount: 1,
            occlusionCount: 2);

        var probes = CreateLightProbesWithTypeTree(sf, 1001L, nodes, payload, CancellationToken.None);
        Assert.False(probes.IsTruncated);
        Assert.Equal("SyntheticProbes", probes.m_Name);
        Assert.Equal(3, probes.m_Tetrahedra.Length);
        Assert.Equal(new[] { 0, 1, 2, 3 }, probes.m_Tetrahedra[1].indices);
        Assert.Equal(new[] { -1, 0, 2, -1 }, probes.m_Tetrahedra[1].neighbors);
        Assert.Equal(1.25f, probes.m_Tetrahedra[1].matrix[5], precision: 5);
        Assert.Equal(2, probes.m_HullRays.Length);
        Assert.Equal(new Vector3(1f, 2f, 3f), probes.m_HullRays[1]);
        Assert.Single(probes.m_ProbeSets);
        Assert.Equal(4, probes.m_ProbeSets[0].m_Size);
        Assert.Equal(4, probes.m_Positions.Length);
        Assert.Equal(new Vector3(3f, 6f, 9f), probes.m_Positions[3]);
        Assert.Single(probes.m_NonTetrahedralizedProbeSetIndexMap);
        Assert.Equal(7, probes.m_NonTetrahedralizedProbeSetIndexMap[0].m_Index);
        Assert.Equal(4, probes.m_BakedCoefficients.Length);
        Assert.Equal(0.75f, probes.m_BakedCoefficients[2][0], precision: 5);
        Assert.Equal(2, probes.m_BakedLightOcclusion.Length);
        Assert.Equal(new[] { 0, 1, -1, -1 }, probes.m_BakedLightOcclusion[1].m_ProbeOcclusionLightIndex);
        Assert.Equal(new sbyte[] { 0, 1, -1, -1 }, probes.m_BakedLightOcclusion[1].m_OcclusionMaskChannel);

        // Valid empty LightProbes parses cleanly with !IsTruncated and 0 probes.
        byte[] emptyPayload = BuildCanonicalLightProbesPayload("(Clone)", 0, 0, 0, 0, 0, 0);
        var emptyProbes = CreateLightProbesWithTypeTree(sf, 1002L, nodes, emptyPayload, CancellationToken.None);
        Assert.False(emptyProbes.IsTruncated);
        Assert.Empty(emptyProbes.m_Positions);
        Assert.Empty(emptyProbes.m_BakedCoefficients);

        // Cancelled token propagates OperationCanceledException immediately.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            CreateLightProbesWithTypeTree(sf, 1003L, nodes, payload, cts.Token));
    }

    [Fact]
    public void LightProbes_BinaryTruncated_SetsIsTruncatedAndValidEmptyStaysNonTruncated()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-lp-bin", "2022.3.39f1");

        // Stripped binary truncated immediately after m_Name must be flagged IsTruncated.
        byte[] truncatedPayload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, "TruncatedBinaryProbes");
            bw.Flush();
            truncatedPayload = ms.ToArray();
        }
        var truncated = CreateLightProbesBinary(sf, 1101L, truncatedPayload);
        Assert.True(truncated.IsTruncated);
        Assert.Empty(truncated.m_Positions);
        Assert.Empty(truncated.m_BakedCoefficients);

        // Valid empty stripped binary payload (all zero counts present) must stay !IsTruncated.
        byte[] validEmptyPayload = BuildCanonicalLightProbesPayload("ValidEmptyBinaryProbes", 0, 0, 0, 0, 0, 0);
        var validEmpty = CreateLightProbesBinary(sf, 1102L, validEmptyPayload);
        Assert.False(validEmpty.IsTruncated);
        Assert.Equal("ValidEmptyBinaryProbes", validEmpty.m_Name);
        Assert.Empty(validEmpty.m_Positions);
        Assert.Empty(validEmpty.m_BakedCoefficients);
    }

    [Fact]
    public void LightProbes_NonCanonicalSmallerTypeTreeSchema_FallsBackWithoutDoubleSkip()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-lp-noncanon", "2022.3.39f1");

        // Non-canonical schema:
        // - Tetrahedron has indices[0] as string (forces TryReadInt32 -> false without double-skipping indices[1]).
        // - SphericalHarmonicsL2 has sh[ 0] as string (forces TryReadSingle -> false without double-skipping sh[ 1]).
        // - LightProbeOcclusion omits m_OcclusionMaskChannel (8 bytes per element, smaller than canonical 12 bytes).
        List<TypeTreeNode> nodes =
        [
            Node("LightProbes", "Base", 0),
            Node("string", "m_Name", 1),
            Node("Array", "Array", 2, align: true),
            Node("int", "size", 3),
            Node("char", "data", 3),
            Node("LightProbeData", "m_Data", 1),
            Node("ProbeSetTetrahedralization", "m_Tetrahedralization", 2),
            Node("vector", "m_Tetrahedra", 3),
            Node("Array", "Array", 4),
            Node("int", "size", 5),
            Node("Tetrahedron", "data", 5),
            Node("string", "indices[0]", 6),
            Node("Array", "Array", 7, align: true),
            Node("int", "size", 8),
            Node("char", "data", 8),
            Node("int", "indices[1]", 6),
            Node("int", "neighbors[0]", 6),
            Node("vector", "m_Positions", 2),
            Node("Array", "Array", 3),
            Node("int", "size", 4),
            Node("Vector3f", "data", 4),
            Node("float", "x", 5), Node("float", "y", 5), Node("float", "z", 5),
            Node("vector", "m_BakedCoefficients", 1),
            Node("Array", "Array", 2),
            Node("int", "size", 3),
            Node("SphericalHarmonicsL2", "data", 3),
            Node("string", "sh[ 0]", 4),
            Node("Array", "Array", 5, align: true),
            Node("int", "size", 6),
            Node("char", "data", 6),
            Node("float", "sh[ 1]", 4),
            Node("vector", "m_BakedLightOcclusion", 1),
            Node("Array", "Array", 2),
            Node("int", "size", 3),
            Node("LightProbeOcclusion", "data", 3),
            Node("vector", "m_ProbeOcclusionLightIndex", 4),
            Node("Array", "Array", 5),
            Node("int", "size", 6),
            Node("int", "data", 6),
            Node("vector", "m_Occlusion", 4),
            Node("Array", "Array", 5),
            Node("int", "size", 6),
            Node("float", "data", 6)
        ];

        byte[] payload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, "NonCanonicalProbes");
            // 1 tetrahedron: string indices[0] = "skip", int indices[1] = 42, int neighbors[0] = 9
            bw.Write(1);
            WriteAlignedString(bw, "skip");
            bw.Write(42);
            bw.Write(9);
            // 1 position
            bw.Write(1);
            bw.Write(1f); bw.Write(2f); bw.Write(3f);
            // 1 SH: string sh[ 0] = "bad", float sh[ 1] = 0.5f
            bw.Write(1);
            WriteAlignedString(bw, "bad");
            bw.Write(0.5f);
            // 2 compact occlusion entries (each only 8 bytes: two empty vectors)
            bw.Write(2);
            bw.Write(0); bw.Write(0);
            bw.Write(0); bw.Write(0);
            bw.Flush();
            payload = ms.ToArray();
        }

        var probes = CreateLightProbesWithTypeTree(sf, 1103L, nodes, payload, CancellationToken.None);
        Assert.False(probes.IsTruncated);
        Assert.Single(probes.m_Tetrahedra);
        Assert.Equal(42, probes.m_Tetrahedra[0].indices[1]);
        Assert.Equal(9, probes.m_Tetrahedra[0].neighbors[0]);
        Assert.Single(probes.m_Positions);
        Assert.Equal(new Vector3(1f, 2f, 3f), probes.m_Positions[0]);
        Assert.Single(probes.m_BakedCoefficients);
        Assert.Equal(0.5f, probes.m_BakedCoefficients[0][1], precision: 5);
        Assert.Equal(2, probes.m_BakedLightOcclusion.Length);
    }

    private static LightProbes CreateLightProbesBinary(SerializedFile sf, long pathId, byte[] payload)
    {
        using var fr = new FileReader(sf.fileName, new MemoryStream(payload, writable: false)) { Endian = EndianType.LittleEndian };
        var reader = new ObjectReader(
            fr,
            sf,
            new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = 0,
                byteSize = (uint)payload.Length,
                classID = (int)ClassIDType.LightProbes,
                serializedType = new SerializedType { classID = (int)ClassIDType.LightProbes }
            });
        return new LightProbes(reader, CancellationToken.None);
    }

    [Fact]
    public void TerrainData_StreamingTypeTree_ReadsOpaqueUInt32Color32And2022Aliases_AndIsolatesCorruptTile()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-td-color32", "2022.3.39f1");
        var nodes = BuildTerrainDataTypeTreeWithTreeColor32(rgbaType: "unsigned int", use2022Aliases: true);

        const uint opaqueColor = 0xFFA8A8A8u;
        const uint opaqueLightmapColor = 0xFFC1C1C1u;
        byte[] payload = BuildTerrainDataTypeTreePayload(
            name: "SyntheticOpaqueTreeTerrain",
            treeColorRgba: opaqueColor,
            treeLightmapColorRgba: opaqueLightmapColor,
            coverageBytes: [3, 7, 11, 15],
            holeTestRadius: 0.35f,
            resolution: 5,
            scale: new Vector3(1.953125f, 800f, 1.953125f));

        var td = CreateTerrainDataWithTypeTree(sf, 2001L, nodes, payload);
        Assert.False(td.IsTruncated);
        Assert.True(td.HasValidHeightmap);
        Assert.Equal("SyntheticOpaqueTreeTerrain", td.m_Name);
        Assert.Single(td.m_DetailDatabase.m_TreeInstances);
        Assert.Equal(opaqueColor, td.m_DetailDatabase.m_TreeInstances[0].color);
        Assert.Equal(opaqueLightmapColor, td.m_DetailDatabase.m_TreeInstances[0].lightmapColor);
        Assert.Single(td.m_DetailDatabase.m_Patches);
        Assert.Equal(new byte[] { 3, 7, 11, 15 }, td.m_DetailDatabase.m_Patches[0].numberOfObjects);
        Assert.Single(td.m_DetailDatabase.m_DetailPrototypes);
        Assert.Equal(0.35f, td.m_DetailDatabase.m_DetailPrototypes[0].holeEdgePadding, precision: 5);
        Assert.Equal(5, td.m_Heightmap.m_Resolution);
        Assert.Equal(25, td.m_Heightmap.m_Heights.Length);
        Assert.Equal(800f, td.m_Heightmap.m_Scale.Y, precision: 4);

        // Legacy signed Int32 ColorRGBA node with high bit set must also succeed cleanly.
        var signedNodes = BuildTerrainDataTypeTreeWithTreeColor32(rgbaType: "int", use2022Aliases: false);
        var tdSigned = CreateTerrainDataWithTypeTree(sf, 2002L, signedNodes, payload);
        Assert.False(tdSigned.IsTruncated);
        Assert.True(tdSigned.HasValidHeightmap);
        Assert.Equal(opaqueColor, tdSigned.m_DetailDatabase.m_TreeInstances[0].color);
    }

    [Fact]
    public void Scene3DPreviewService_CorruptTerrainData_IsIsolatedWithoutAbortingValidTerrainTile()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-td-fault-iso", "2022.3.39f1");

        var validNodes = BuildTerrainDataTypeTreeWithTreeColor32("unsigned int", use2022Aliases: true);
        byte[] validPayload = BuildTerrainDataTypeTreePayload("ValidTile", 0xFFA8A8A8u, 0xFFFFFFFFu, [1], 0.1f, 5, new Vector3(2f, 50f, 2f));
        var validTd = CreateTerrainDataWithTypeTree(sf, 3001L, validNodes, validPayload);

        // Truncated/unreadable terrain data (empty heights, HasValidHeightmap == false).
        var corruptTd = CreateTerrainDataWithTypeTree(sf, 3002L, validNodes, [0, 0, 0, 0]);
        Assert.False(corruptTd.HasValidHeightmap);

        var go1 = CreateSyntheticGameObject(sf, 4001L, "CorruptTerrainGO");
        var tr1 = CreateSyntheticTransform(sf, 4002L, go1);
        var ter1 = CreateSyntheticTerrain(sf, 4003L, go1, 3002L);
        AttachComponents(sf, go1, tr1, ter1);

        var go2 = CreateSyntheticGameObject(sf, 4011L, "ValidTerrainGO");
        var tr2 = CreateSyntheticTransform(sf, 4012L, go2);
        var ter2 = CreateSyntheticTerrain(sf, 4013L, go2, 3001L);
        AttachComponents(sf, go2, tr2, ter2);

        sf.Objects.AddRange([validTd, corruptTd, go1, tr1, ter1, go2, tr2, ter2]);
        foreach (var obj in sf.Objects)
        {
            sf.ObjectsDic[obj.m_PathID] = obj;
        }

        var snapshot = Scene3DSceneBuilder.BuildFromGameObjects(
            [go1, go2],
            sceneTitle: "FaultIsolationScene",
            cancellationToken: CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.NotEmpty(snapshot.Items);
        Assert.Contains(snapshot.Items, i => i.HierarchyPath.Contains("ValidTerrainGO", StringComparison.Ordinal));
    }

    [Fact]
    public void TerrainGeometry_AppendFailureMidTerrain_RollsBackMeshesItemsBoundsAndPatchCache()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-td-rollback", "2022.3.39f1");
        var nodes = BuildTerrainDataTypeTreeWithTreeColor32("unsigned int", use2022Aliases: true);
        byte[] payload = BuildTerrainDataTypeTreePayload("RollbackTile", 0xFFA8A8A8u, 0xFFFFFFFFu, [1], 0.1f, 5, new Vector3(2f, 50f, 2f));
        var td = CreateTerrainDataWithTypeTree(sf, 3101L, nodes, payload);

        var placement = new Scene3DTerrainPlacement(
            Data: new Scene3DStreamingSceneAssembler.AssetRefKey(sf.fileName, 3101L, sf.originalPath),
            Material: default,
            Name: "RollbackTerrain",
            Path: "/RollbackTerrain",
            SourceFile: sf.fileName,
            GameObjectId: 5001L,
            Layer: 0,
            Active: true,
            World: System.Numerics.Matrix4x4.Identity,
            Shadows: 1,
            ProbeUsage: 1,
            Lightmap: -1,
            LightmapST: default,
            DynamicLightmap: -1,
            DynamicLightmapST: default);
        var surface = new Scene3DResolvedSurface(
            MaterialAssetId: "mat-1",
            MaterialName: "Mat",
            ShaderName: "Standard",
            TextureAssetId: "tex-1",
            PreserveAlpha: false,
            DirectTexture: null,
            NormalTextureAssetId: string.Empty,
            DirectNormalTexture: null,
            MaskTextureAssetId: string.Empty,
            DirectMaskTexture: null,
            EmissionTextureAssetId: string.Empty,
            DirectEmissionTexture: null,
            MaskPackingKind: 0,
            NormalScale: 1f,
            Metallic: 0f,
            Roughness: 1f,
            EmissionColor: Vec3.Zero,
            IsUnlit: false,
            IsToon: false,
            ShadingMode: Scene3DShadingMode.PbrApproximation,
            BaseColor: Vec4.One,
            UvScaleOffset: new Vec4(1f, 1f, 0f, 0f));

        var geometry = new Scene3DTerrainGeometry();
        var meshes = new List<Scene3DUniqueMesh>();
        var items = new List<Scene3DRenderItem>();
        var textures = new List<Scene3DTextureRef>();
        var sceneMin = new Vec3(10f, 10f, 10f);
        var sceneMax = new Vec3(20f, 20f, 20f);
        bool hasBounds = true;

        Assert.Throws<InvalidOperationException>(() =>
            geometry.Append(
                placement,
                td,
                surface,
                retainSource: false,
                meshes,
                items,
                textures,
                (_, _, _, _) => throw new InvalidOperationException("Simulated texture intern failure"),
                ref sceneMin,
                ref sceneMax,
                ref hasBounds,
                CancellationToken.None));

        Assert.Empty(meshes);
        Assert.Empty(items);
        Assert.Equal(new Vec3(10f, 10f, 10f), sceneMin);
        Assert.Equal(new Vec3(20f, 20f, 20f), sceneMax);
        Assert.True(hasBounds);

        // Patch cache must not have been poisoned; a clean retry must append meshes and items normally.
        int added = geometry.Append(
            placement,
            td,
            surface,
            retainSource: false,
            meshes,
            items,
            textures,
            (_, _, _, _) => -1,
            ref sceneMin,
            ref sceneMax,
            ref hasBounds,
            CancellationToken.None);

        Assert.True(added > 0);
        Assert.Equal(added, meshes.Count);
        Assert.Equal(added, items.Count);
    }

    [Fact]
    public void SceneCameraReader_HdrpStrippedBinaryFog12Plus_ReadsColorAndTintLinearly()
    {
        using var am = new AssetsManager();
        var file = CreateSyntheticSerializedFile(am, "level0", "2022.3.39f1");
        file.originalPath = Path.Combine(Path.GetTempPath(), $"hdrp-fog-bin12-{Guid.NewGuid():N}", "level0");
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 12, "Volume", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 14, "Fog", "UnityEngine.Rendering.HighDefinition");

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        AddTypedObject(file, bw, 2, ClassIDType.GraphicsSettings,
        [
            Node("GraphicsSettings", "Base", 0),
            ..NodePPtr("m_CustomRenderPipeline", 1)
        ], w => WritePPtr(w, 0, 100));

        AddTypedMonoBehaviour(file, bw, 100, 0, 1, 10, "HdrpAsset",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("RenderPipelineSettings", "m_RenderPipelineSettings", 1),
            Node("UInt8", "supportDecals", 2, true),
            Node("UInt8", "supportLightLayers", 2, true)
        ], w =>
        {
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
        });

        AddTypedMonoBehaviour(file, bw, 101, 0, 1, 11, "HdrpGlobals",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader()
        ], _ => { });

        var volGo = CreateSyntheticGameObject(file, 200, "StrippedFogVolGO", layer: 0);
        var volTr = CreateSyntheticTransform(file, 201, volGo);
        volGo.m_Components = [new PPtr<Component>(0, 201, file), new PPtr<Component>(0, 202, file)];
        file.Objects.AddRange([volGo, volTr]);
        file.ObjectsDic[200] = volGo;
        file.ObjectsDic[201] = volTr;

        AddTypedMonoBehaviour(file, bw, 202, 200, 1, 12, "StrippedFogVol",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "isGlobal", 1, true),
            Node("float", "priority", 1),
            Node("float", "blendDistance", 1),
            Node("float", "weight", 1),
            ..NodePPtr("sharedProfile", 1)
        ], w =>
        {
            WriteAlignedBool(w, true);
            w.Write(10f);
            w.Write(0f);
            w.Write(1f);
            WritePPtr(w, 0, 210);
        });

        AddTypedMonoBehaviour(file, bw, 210, 0, 1, 13, "StrippedFogProfile",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("vector", "components", 1), Node("Array", "Array", 2), Node("int", "size", 3), ..NodePPtr("data", 3)
        ], w =>
        {
            w.Write(1);
            WritePPtr(w, 0, 211);
        });

        // Stripped binary HDRP 12+ Fog (no TypeTree nodes): verify BOTH color and tint stay linear HDR.
        long fogStart = bw.BaseStream.Position;
        WritePPtr(bw, 0, 0);
        bw.Write(1);
        WritePPtr(bw, 0, 14);
        WriteAlignedString(bw, "Fog");
        WriteAlignedBool(bw, true); // active
        WriteAlignedBool(bw, false); bw.Write(1); // quality
        WriteAlignedBool(bw, true); WriteAlignedBool(bw, true); // enabled
        WriteAlignedBool(bw, true); bw.Write(1); // colorMode = SkyColor
        WriteAlignedBool(bw, true); bw.Write(12f); bw.Write(8f); bw.Write(4f); bw.Write(1f); // color (linear HDR)
        WriteAlignedBool(bw, true); bw.Write(5f); bw.Write(3f); bw.Write(2f); bw.Write(1f); // tint (linear HDR)
        WriteAlignedBool(bw, true); bw.Write(5000f); // maxFogDistance
        WriteAlignedBool(bw, false); bw.Write(0.5f); // mipFogMaxMip
        WriteAlignedBool(bw, false); bw.Write(0f); // mipFogNear
        WriteAlignedBool(bw, false); bw.Write(1000f); // mipFogFar
        WriteAlignedBool(bw, false); bw.Write(0f); // baseHeight
        WriteAlignedBool(bw, false); bw.Write(50f); // maximumHeight
        WriteAlignedBool(bw, true); bw.Write(400f); // meanFreePath
        WriteAlignedBool(bw, false); WriteAlignedBool(bw, false); // enableVolumetricFog
        uint fogSize = checked((uint)(bw.BaseStream.Position - fogStart));
        var fogSt = new SerializedType { classID = (int)ClassIDType.MonoBehaviour, HasEmbeddedTypeTree = false };
        file.m_Types.Add(fogSt);
        var fogInfo = new ObjectInfo { m_PathID = 211, byteStart = fogStart, byteSize = fogSize, classID = (int)ClassIDType.MonoBehaviour, serializedType = fogSt };
        file.m_Objects.Add(fogInfo);
        file.ObjectInfoDic[211] = fogInfo;

        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        _ = CloneAsManagersFile(am, file);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, am.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.NotNull(data.HdrpVolumes);
        var evaluated = HdrpVolumeSettings.Evaluate(data.HdrpVolumes!, Vec3.Zero);
        Assert.True(evaluated.Fog.Enabled);
        Assert.Equal(1, evaluated.Fog.ColorMode);
        Assert.Equal(12f, evaluated.Fog.ColorLinear.X, precision: 3);
        Assert.Equal(8f, evaluated.Fog.ColorLinear.Y, precision: 3);
        Assert.Equal(4f, evaluated.Fog.ColorLinear.Z, precision: 3);
        Assert.Equal(5f, evaluated.Fog.TintLinear.X, precision: 3);
        Assert.Equal(3f, evaluated.Fog.TintLinear.Y, precision: 3);
        Assert.Equal(2f, evaluated.Fog.TintLinear.Z, precision: 3);
    }

    [Fact]
    public void SceneCameraReader_HdrpFogColorIsLinearAndNoCameraSceneActivatesLayer26Volume()
    {
        using var am = new AssetsManager();
        var file = CreateSyntheticSerializedFile(am, "level0", "2022.3.39f1");
        file.originalPath = Path.Combine(Path.GetTempPath(), $"hdrp-fog-cams0-{Guid.NewGuid():N}", "level0");
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 12, "Volume", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 14, "Fog", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "Tonemapping", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 16, "Exposure", "UnityEngine.Rendering.HighDefinition");

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        AddTypedObject(file, bw, 2, ClassIDType.GraphicsSettings,
        [
            Node("GraphicsSettings", "Base", 0),
            ..NodePPtr("m_CustomRenderPipeline", 1),
            ..NodePPtr("m_CurrentRenderPipelineGlobalSettings", 1)
        ], w =>
        {
            WritePPtr(w, 0, 100);
            WritePPtr(w, 0, 101);
        });

        AddTypedMonoBehaviour(file, bw, 100, 0, 1, 10, "HdrpAsset",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("int", "m_Version", 1),
            Node("RenderPipelineSettings", "m_RenderPipelineSettings", 1),
            Node("UInt8", "supportDecals", 2, true),
            Node("UInt8", "supportLightLayers", 2, true)
        ], w =>
        {
            w.Write(14);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, true);
        });
        AddTypedMonoBehaviour(file, bw, 101, 0, 1, 11, "HdrpGlobals",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("int", "m_Version", 1),
            ..NodePPtr("m_DefaultVolumeProfile", 1)
        ], w =>
        {
            w.Write(7);
            WritePPtr(w, 0, 0);
        });

        // GameObject on Layer 26 with Volume component, 0 cameras in the scene.
        var volGo = CreateSyntheticGameObject(file, 300, "Layer26VolumeGO", layer: 26);
        var volTr = CreateSyntheticTransform(file, 301, volGo);
        volGo.m_Components = [new PPtr<Component>(0, 301, file), new PPtr<Component>(0, 302, file)];
        file.Objects.AddRange([volGo, volTr]);
        file.ObjectsDic[300] = volGo;
        file.ObjectsDic[301] = volTr;

        AddTypedMonoBehaviour(file, bw, 302, 300, 1, 12, "GlobalVol26",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "isGlobal", 1, true),
            Node("float", "priority", 1),
            Node("float", "blendDistance", 1),
            Node("float", "weight", 1),
            ..NodePPtr("sharedProfile", 1)
        ], w =>
        {
            WriteAlignedBool(w, true);
            w.Write(1000f);
            w.Write(0f);
            w.Write(1f);
            WritePPtr(w, 0, 310);
        });

        AddTypedMonoBehaviour(file, bw, 310, 0, 1, 13, "Profile26",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("vector", "components", 1), Node("Array", "Array", 2), Node("int", "size", 3), ..NodePPtr("data", 3)
        ], w =>
        {
            w.Write(3);
            WritePPtr(w, 0, 311);
            WritePPtr(w, 0, 312);
            WritePPtr(w, 0, 313);
        });

        // Fog with linear HDR color (76, 52, 37) and NO Pow(2.4) explosion!
        AddTypedMonoBehaviour(file, bw, 311, 0, 1, 14, "Fog",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeBoolOverride("enabled", 1, "m_OverrideState", "m_Value"),
            ..NodeIntOverride("colorMode", 1, "m_OverrideState", "m_Value"),
            ..NodeColorOverride("color", 1, "m_OverrideState", "m_Value"),
            ..NodeColorOverride("tint", 1, "m_OverrideState", "m_Value"),
            ..NodeColorOverride("albedo", 1, "m_OverrideState", "m_Value"),
            ..NodeFloatOverride("meanFreePath", 1, "m_OverrideState", "m_Value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(0);
            WriteAlignedBool(w, true); w.Write(76f); w.Write(52f); w.Write(37f); w.Write(1f);
            WriteAlignedBool(w, true); w.Write(4f); w.Write(2f); w.Write(1f); w.Write(1f);
            WriteAlignedBool(w, true); w.Write(0.5f); w.Write(0.5f); w.Write(0.5f); w.Write(1f);
            WriteAlignedBool(w, true); w.Write(1500f);
        });

        // Tonemapping = Aces (2)
        AddTypedMonoBehaviour(file, bw, 312, 0, 1, 15, "Tonemapping",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeIntOverride("mode", 1, "m_OverrideState", "m_Value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write((int)Scene3DHdrpTonemappingMode.Aces);
        });

        // Exposure = Fixed, fixedExposure = -1.5
        AddTypedMonoBehaviour(file, bw, 313, 0, 1, 16, "Exposure",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeIntOverride("mode", 1, "m_OverrideState", "m_Value"),
            ..NodeFloatOverride("fixedExposure", 1, "m_OverrideState", "m_Value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write((int)Scene3DHdrpExposureMode.Fixed);
            WriteAlignedBool(w, true); w.Write(-1.5f);
        });

        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        var managers = CloneAsManagersFile(am, file);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, am.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.NotNull(data.HdrpVolumes);
        Assert.Equal(uint.MaxValue, data.HdrpVolumes!.DefaultVolumeLayerMask);

        var evaluated = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, Vec3.Zero);
        Assert.True(evaluated.Fog.Enabled);
        Assert.Equal(76f, evaluated.Fog.ColorLinear.X, precision: 3);
        Assert.Equal(52f, evaluated.Fog.ColorLinear.Y, precision: 3);
        Assert.Equal(37f, evaluated.Fog.ColorLinear.Z, precision: 3);
        Assert.Equal(4f, evaluated.Fog.TintLinear.X, precision: 3);
        Assert.Equal(2f, evaluated.Fog.TintLinear.Y, precision: 3);
        Assert.Equal(1f, evaluated.Fog.TintLinear.Z, precision: 3);
        var evalFog = evaluated.Fog;
        var fogParams = HdrpRenderPipelineProvider.ComputeHdrpFogShaderParams(in evalFog, fogEnabled: true, eyeY: 0f);
        Assert.True(fogParams.HeightFogBaseScattering.X < fogParams.HeightFogBaseExtinction);
        Assert.Equal(fogParams.HeightFogBaseExtinction * evaluated.Fog.AlbedoLinear.X, fogParams.HeightFogBaseScattering.X, precision: 5);
        Assert.Equal(Scene3DHdrpTonemappingMode.Aces, evaluated.TonemappingMode);
        Assert.Equal(-1.5f, evaluated.Exposure.EffectiveEv100, precision: 4);
        _ = managers;
    }

    [Fact]
    public void SceneCameraReader_UrpNoCameraScene_CollectsVolumesEnablesHdrAndSetsDefaultInspectionGrading()
    {
        using var am = new AssetsManager();
        var file = CreateSyntheticSerializedFile(am, "level0", "2022.3.39f1");
        file.originalPath = Path.Combine(Path.GetTempPath(), $"urp-cams0-{Guid.NewGuid():N}", "level0");
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);

        AddMonoScript(file, 10, "UniversalRenderPipelineAsset", "UnityEngine.Rendering.Universal");
        AddMonoScript(file, 11, "UniversalRendererData", "UnityEngine.Rendering.Universal");
        AddMonoScript(file, 12, "Volume", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 14, "Tonemapping", "UnityEngine.Rendering.Universal");
        AddMonoScript(file, 15, "ColorAdjustments", "UnityEngine.Rendering.Universal");

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        AddTypedObject(file, bw, 2, ClassIDType.GraphicsSettings,
        [
            Node("GraphicsSettings", "Base", 0),
            ..NodePPtr("m_CustomRenderPipeline", 1)
        ], w => WritePPtr(w, 0, 100));

        AddTypedMonoBehaviour(file, bw, 100, 0, 1, 10, "UrpAsset",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("int", "m_DefaultRendererIndex", 1),
            Node("vector", "m_RendererDataList", 1), Node("Array", "Array", 2), Node("int", "size", 3), ..NodePPtr("data", 3),
            Node("UInt8", "m_SupportsHDR", 1, true),
            Node("int", "m_ColorGradingMode", 1)
        ], w =>
        {
            w.Write(0);
            w.Write(1); WritePPtr(w, 0, 101);
            WriteAlignedBool(w, true);
            w.Write(1); // HighDynamicRange
        });

        AddTypedMonoBehaviour(file, bw, 101, 0, 1, 11, "UrpRenderer",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("int", "m_RenderingMode", 1)
        ], w => w.Write(0));

        var volGo = CreateSyntheticGameObject(file, 200, "UrpVolGO", layer: 0);
        var volTr = CreateSyntheticTransform(file, 201, volGo);
        volGo.m_Components = [new PPtr<Component>(0, 201, file), new PPtr<Component>(0, 202, file)];
        file.Objects.AddRange([volGo, volTr]);
        file.ObjectsDic[200] = volGo;
        file.ObjectsDic[201] = volTr;

        AddTypedMonoBehaviour(file, bw, 202, 200, 1, 12, "GlobalUrpVolume",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "isGlobal", 1, true),
            Node("float", "priority", 1),
            Node("float", "blendDistance", 1),
            Node("float", "weight", 1),
            ..NodePPtr("sharedProfile", 1)
        ], w =>
        {
            WriteAlignedBool(w, true);
            w.Write(1f);
            w.Write(0f);
            w.Write(1f);
            WritePPtr(w, 0, 210);
        });

        AddTypedMonoBehaviour(file, bw, 210, 0, 1, 13, "UrpProfile",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("vector", "components", 1), Node("Array", "Array", 2), Node("int", "size", 3), ..NodePPtr("data", 3)
        ], w =>
        {
            w.Write(2);
            WritePPtr(w, 0, 211);
            WritePPtr(w, 0, 212);
        });

        AddTypedMonoBehaviour(file, bw, 211, 0, 1, 14, "Tonemapping",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeIntOverride("mode", 1, "m_OverrideState", "m_Value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write((int)Scene3DTonemapping.Aces);
        });

        AddTypedMonoBehaviour(file, bw, 212, 0, 1, 15, "ColorAdjustments",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeFloatOverride("postExposure", 1, "m_OverrideState", "m_Value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(-0.75f);
        });

        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        _ = CloneAsManagersFile(am, file);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, am.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Universal, data.ActiveRenderPipeline);
        Assert.NotNull(data.Volumes);
        Assert.True(data.Volumes!.HdrGrading);
        Assert.Equal(new Scene3DCameraGrading(uint.MaxValue, null), data.Volumes.InspectionGrading);
        var volume = Assert.Single(data.Volumes.Volumes);
        Assert.Equal(Scene3DTonemapping.Aces, volume.Tonemapping);
        Assert.Equal(-0.75f, volume.PostExposure);

        var evaluatedInspection = data.Volumes.Evaluate(Vec3.Zero);
        Assert.Equal(Scene3DTonemapping.Aces, evaluatedInspection.Tonemapping);
        Assert.Equal(-0.75f, evaluatedInspection.PostExposure, precision: 4);

        var studioCam = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "Studio", Vec3.Zero, Vec3.UnitZ, Vec3.UnitY,
            0.1f, 1000f, 60f, null, uint.MaxValue, true, true, false, null, null);
        Assert.Equal(default(Scene3DCameraColor), data.Volumes.Evaluate(Vec3.Zero, default, studioCam));

        var captureEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = data.ActiveRenderPipeline,
            CameraVolumes = data.Volumes
        };
        var captureStudioCam = Scene3DVisualCaptureService.ApplyCaptureGrading(
            studioCam,
            captureEnv,
            new VisualCaptureRequest(ShaderPreviewBackendKind.Direct3D11));
        Assert.Equal(data.Volumes.InspectionGrading, captureStudioCam.Grading);
        var evaluatedStudio = data.Volumes.Evaluate(Vec3.Zero, default, captureStudioCam);
        Assert.Equal(Scene3DTonemapping.Aces, evaluatedStudio.Tonemapping);
        Assert.Equal(-0.75f, evaluatedStudio.PostExposure, precision: 4);
    }

    [Fact]
    public void SceneCameraReader_BuiltInPpv2_ReadsOverrideStateAndValueFieldNames()
    {
        using var am = new AssetsManager();
        var file = CreateSyntheticSerializedFile(am, "level0", "2022.3.62f2");
        file.originalPath = Path.Combine(Path.GetTempPath(), $"builtin-ppv2-{Guid.NewGuid():N}", "level0");
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);

        AddMonoScript(file, 10, "PostProcessVolume", "UnityEngine.Rendering.PostProcessing");
        AddMonoScript(file, 11, "PostProcessProfile", "UnityEngine.Rendering.PostProcessing");
        AddMonoScript(file, 12, "ColorGrading", "UnityEngine.Rendering.PostProcessing");
        AddMonoScript(file, 13, "Bloom", "UnityEngine.Rendering.PostProcessing");
        AddMonoScript(file, 14, "AmbientOcclusion", "UnityEngine.Rendering.PostProcessing");
        AddMonoScript(file, 15, "Vignette", "UnityEngine.Rendering.PostProcessing");

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        AddTypedObject(file, bw, 2, ClassIDType.GraphicsSettings, [Node("GraphicsSettings", "Base", 0), ..NodePPtr("m_CustomRenderPipeline", 1)], w => WritePPtr(w, 0, 0));

        var volGo = CreateSyntheticGameObject(file, 200, "Ppv2VolumeGO", layer: 0);
        var volTr = CreateSyntheticTransform(file, 201, volGo);
        volGo.m_Components = [new PPtr<Component>(0, 201, file), new PPtr<Component>(0, 202, file)];
        file.Objects.AddRange([volGo, volTr]);
        file.ObjectsDic[200] = volGo;
        file.ObjectsDic[201] = volTr;

        AddTypedMonoBehaviour(file, bw, 202, 200, 1, 10, "Ppv2Vol",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            ..NodePPtr("sharedProfile", 1),
            Node("UInt8", "isGlobal", 1, true),
            Node("float", "blendDistance", 1),
            Node("float", "weight", 1),
            Node("float", "priority", 1)
        ], w =>
        {
            WritePPtr(w, 0, 210);
            WriteAlignedBool(w, true);
            w.Write(0f);
            w.Write(1f);
            w.Write(5f);
        });

        AddTypedMonoBehaviour(file, bw, 210, 0, 1, 11, "Ppv2Profile",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("vector", "settings", 1), Node("Array", "Array", 2), Node("int", "size", 3), ..NodePPtr("data", 3)
        ], w =>
        {
            w.Write(4);
            WritePPtr(w, 0, 211);
            WritePPtr(w, 0, 212);
            WritePPtr(w, 0, 213);
            WritePPtr(w, 0, 214);
        });

        // Built-in PPv2 ParameterOverride<T> uses overrideState / value (no m_ prefix).
        AddTypedMonoBehaviour(file, bw, 211, 0, 1, 12, "ColorGrading",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeIntOverride("gradingMode", 1, "overrideState", "value"),
            ..NodeFloatOverride("postExposure", 1, "overrideState", "value"),
            ..NodeFloatOverride("contrast", 1, "overrideState", "value"),
            ..NodeFloatOverride("saturation", 1, "overrideState", "value"),
            ..NodeIntOverride("tonemapper", 1, "overrideState", "value"),
            ..NodeVec4Override("lift", 1, "overrideState", "value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(1); // HighDefinitionRange
            WriteAlignedBool(w, true); w.Write(0.85f);
            WriteAlignedBool(w, true); w.Write(12f);
            WriteAlignedBool(w, true); w.Write(-5f);
            WriteAlignedBool(w, true); w.Write(2); // ACES
            WriteAlignedBool(w, true); w.Write(1f); w.Write(1f); w.Write(1f); w.Write(0.1f);
        });

        AddTypedMonoBehaviour(file, bw, 212, 0, 1, 13, "Bloom",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeFloatOverride("intensity", 1, "overrideState", "value"),
            ..NodeFloatOverride("threshold", 1, "overrideState", "value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(2.5f);
            WriteAlignedBool(w, true); w.Write(1.1f);
        });

        AddTypedMonoBehaviour(file, bw, 213, 0, 1, 14, "AmbientOcclusion",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeFloatOverride("intensity", 1, "overrideState", "value"),
            ..NodeFloatOverride("radius", 1, "overrideState", "value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(0.6f);
            WriteAlignedBool(w, true); w.Write(0.35f);
        });

        AddTypedMonoBehaviour(file, bw, 214, 0, 1, 15, "Vignette",
        [
            Node("MonoBehaviour", "Base", 0), ..NodeMonoHeader(),
            Node("UInt8", "active", 1, true),
            ..NodeFloatOverride("intensity", 1, "overrideState", "value"),
            ..NodeFloatOverride("smoothness", 1, "overrideState", "value")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(0.45f);
            WriteAlignedBool(w, true); w.Write(0.3f);
        });

        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        _ = CloneAsManagersFile(am, file);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, am.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.NotNull(data.Volumes);
        Assert.True(data.Volumes!.HdrGrading);
        var vol = Assert.Single(data.Volumes.Volumes);
        Assert.Equal(0.85f, vol.PostExposure);
        Assert.Equal(12f, vol.Contrast);
        Assert.Equal(-5f, vol.Saturation);
        Assert.Equal(Scene3DTonemapping.Aces, vol.Tonemapping);
        Assert.Equal(new Vec4(1f, 1f, 1f, 0.1f), vol.LiftGammaGain?.Lift);
        Assert.Equal(2.5f, vol.Bloom?.Intensity);
        Assert.Equal(1.1f, vol.Bloom?.Threshold);
        Assert.Equal(0.6f, vol.AmbientOcclusion?.Intensity);
        Assert.Equal(0.35f, vol.AmbientOcclusion?.Radius);
        Assert.Equal(0.45f, vol.Vignette?.Intensity);
        Assert.Equal(0.3f, vol.Vignette?.Smoothness);
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion(unityVersion);
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        typeof(SerializedFile)
            .GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, true);
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static SerializedFile CloneAsManagersFile(AssetsManager manager, SerializedFile source)
    {
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers", "2022.3.39f1");
        managers.version = source.version;
        managers.originalPath = source.originalPath;
        managers.m_Types = source.m_Types;
        managers.m_Objects = source.m_Objects;
        managers.Objects = source.Objects;
        managers.ObjectsDic = source.ObjectsDic;
        managers.ObjectInfoDic = source.ObjectInfoDic;
        managers.reader = source.reader.Clone();
        return managers;
    }

    private static TypeTreeNode Node(string type, string name, int level, bool align = false) => new()
    {
        m_Type = type,
        m_Name = name,
        m_Level = level,
        m_MetaFlag = align ? 0x4000 : 0
    };

    private static List<TypeTreeNode> NodeString(string name, int level) =>
    [
        Node("string", name, level),
        Node("Array", "Array", level + 1, align: true),
        Node("int", "size", level + 2),
        Node("char", "data", level + 2)
    ];

    private static List<TypeTreeNode> NodePPtr(string name, int level) =>
    [
        Node("PPtr<Object>", name, level),
        Node("int", "m_FileID", level + 1),
        Node("SInt64", "m_PathID", level + 1)
    ];

    private static List<TypeTreeNode> NodeMonoHeader() =>
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, align: true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1)
    ];

    private static List<TypeTreeNode> NodeBoolOverride(string name, int level, string ovKey, string valKey) =>
    [
        Node("BoolParameter", name, level),
        Node("UInt8", ovKey, level + 1, align: true),
        Node("UInt8", valKey, level + 1, align: true)
    ];

    private static List<TypeTreeNode> NodeIntOverride(string name, int level, string ovKey, string valKey) =>
    [
        Node("IntParameter", name, level),
        Node("UInt8", ovKey, level + 1, align: true),
        Node("int", valKey, level + 1)
    ];

    private static List<TypeTreeNode> NodeFloatOverride(string name, int level, string ovKey, string valKey) =>
    [
        Node("FloatParameter", name, level),
        Node("UInt8", ovKey, level + 1, align: true),
        Node("float", valKey, level + 1)
    ];

    private static List<TypeTreeNode> NodeColorOverride(string name, int level, string ovKey, string valKey) =>
    [
        Node("ColorParameter", name, level),
        Node("UInt8", ovKey, level + 1, align: true),
        Node("ColorRGBA", valKey, level + 1),
        Node("float", "r", level + 2),
        Node("float", "g", level + 2),
        Node("float", "b", level + 2),
        Node("float", "a", level + 2)
    ];

    private static List<TypeTreeNode> NodeVec4Override(string name, int level, string ovKey, string valKey) =>
    [
        Node("Vector4Parameter", name, level),
        Node("UInt8", ovKey, level + 1, align: true),
        Node("Vector4f", valKey, level + 1),
        Node("float", "x", level + 2),
        Node("float", "y", level + 2),
        Node("float", "z", level + 2),
        Node("float", "w", level + 2)
    ];

    private static void WriteAlignedBool(BinaryWriter w, bool value)
    {
        w.Write(value ? (byte)1 : (byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_Name = className;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Assembly-CSharp.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddTypedObject(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        ClassIDType classId,
        List<TypeTreeNode> nodes,
        Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        uint size = checked((uint)(bw.BaseStream.Position - start));
        var st = new SerializedType { classID = (int)classId, m_Type = new TypeTree { m_Nodes = nodes }, HasEmbeddedTypeTree = true };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
            file.m_Types.Add(new SerializedType { classID = (int)id });
    }

    private static void AddTypedMonoBehaviour(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        long goPathId,
        byte enabled,
        long scriptPathId,
        string name,
        List<TypeTreeNode> nodes,
        Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        uint size = checked((uint)(bw.BaseStream.Position - start));
        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_Type = new TypeTree { m_Nodes = nodes },
            HasEmbeddedTypeTree = true
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = size, classID = (int)ClassIDType.MonoBehaviour, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, int layer = 0)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = pathId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = layer;
        go.m_Components = [];
        return go;
    }

    private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go)
    {
        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = pathId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Children = [];
        tr.m_Father = new PPtr<Transform>(0, 0, sf);
        go.m_Transform = tr;
        return tr;
    }

    private static Terrain CreateSyntheticTerrain(SerializedFile sf, long pathId, GameObject go, long terrainDataPathId)
    {
        var ter = (Terrain)RuntimeHelpers.GetUninitializedObject(typeof(Terrain));
        ter.assetsFile = sf;
        ter.m_PathID = pathId;
        ter.type = ClassIDType.Terrain;
        ter.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        ter.m_Enabled = 1;
        ter.m_DrawHeightmap = true;
        ter.m_TerrainData = new PPtr<TerrainData>(0, terrainDataPathId, sf);
        ter.m_MaterialTemplate = new PPtr<Material>(0, 0, sf);
        ter.m_HeightmapPixelError = 5f;
        ter.m_DrawTreesAndFoliage = false;
        return ter;
    }

    private static void AttachComponents(SerializedFile sf, GameObject go, params Component[] components)
    {
        go.m_Components = components.Select(c => new PPtr<Component>(0, c.m_PathID, sf)).ToArray();
    }

    private static List<TypeTreeNode> BuildCanonicalLightProbesTypeTree()
    {
        List<TypeTreeNode> nodes =
        [
            Node("LightProbes", "Base", 0),
            ..NodeString("m_Name", 1),
            Node("LightProbeData", "m_Data", 1),
            Node("Tetrahedralization", "m_Tetrahedralization", 2),
            Node("vector", "m_Tetrahedra", 3),
            Node("Array", "Array", 4),
            Node("int", "size", 5),
            Node("Tetrahedron", "data", 5),
            Node("int", "indices[0]", 6),
            Node("int", "indices[1]", 6),
            Node("int", "indices[2]", 6),
            Node("int", "indices[3]", 6),
            Node("int", "neighbors[0]", 6),
            Node("int", "neighbors[1]", 6),
            Node("int", "neighbors[2]", 6),
            Node("int", "neighbors[3]", 6),
            Node("Matrix3x4f", "matrix", 6),
            Node("float", "e00", 7), Node("float", "e01", 7), Node("float", "e02", 7), Node("float", "e03", 7),
            Node("float", "e10", 7), Node("float", "e11", 7), Node("float", "e12", 7), Node("float", "e13", 7),
            Node("float", "e20", 7), Node("float", "e21", 7), Node("float", "e22", 7), Node("float", "e23", 7),
            Node("vector", "m_HullRays", 3),
            Node("Array", "Array", 4),
            Node("int", "size", 5),
            Node("Vector3f", "data", 5),
            Node("float", "x", 6), Node("float", "y", 6), Node("float", "z", 6),
            Node("vector", "m_ProbeSets", 2),
            Node("Array", "Array", 3),
            Node("int", "size", 4),
            Node("ProbeSetIndex", "data", 4),
            Node("Hash128", "m_Hash", 5)
        ];
        for (int b = 0; b < 16; b++) nodes.Add(Node("UInt8", $"bytes[{b}]", 6));
        nodes.Add(Node("int", "m_Offset", 5));
        nodes.Add(Node("int", "m_Size", 5));
        nodes.AddRange([
            Node("vector", "m_Positions", 2),
            Node("Array", "Array", 3),
            Node("int", "size", 4),
            Node("Vector3f", "data", 4),
            Node("float", "x", 5), Node("float", "y", 5), Node("float", "z", 5),
            Node("map", "m_NonTetrahedralizedProbeSetIndexMap", 2),
            Node("Array", "Array", 3),
            Node("int", "size", 4),
            Node("pair", "data", 4),
            Node("Hash128", "first", 5)
        ]);
        for (int b = 0; b < 16; b++) nodes.Add(Node("UInt8", $"bytes[{b}]", 6));
        nodes.Add(Node("int", "second", 5));
        nodes.AddRange([
            Node("vector", "m_BakedCoefficients", 1),
            Node("Array", "Array", 2),
            Node("int", "size", 3),
            Node("SphericalHarmonicsL2", "data", 3)
        ]);
        for (int c = 0; c < 27; c++) nodes.Add(Node("float", c < 10 ? $"sh[ {c}]" : $"sh[{c}]", 4));
        nodes.AddRange([
            Node("vector", "m_BakedLightOcclusion", 1),
            Node("Array", "Array", 2),
            Node("int", "size", 3),
            Node("LightProbeOcclusion", "data", 3),
            Node("vector", "m_ProbeOcclusionLightIndex", 4),
            Node("Array", "Array", 5),
            Node("int", "size", 6),
            Node("int", "data", 6),
            Node("vector", "m_Occlusion", 4),
            Node("Array", "Array", 5),
            Node("int", "size", 6),
            Node("float", "data", 6),
            Node("vector", "m_OcclusionMaskChannel", 4),
            Node("Array", "Array", 5, align: true),
            Node("int", "size", 6),
            Node("SInt8", "data", 6)
        ]);
        return nodes;
    }

    private static byte[] BuildCanonicalLightProbesPayload(
        string name,
        int tetCount,
        int hullRayCount,
        int probeSetCount,
        int probeCount,
        int nonTetCount,
        int occlusionCount)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, name);

        bw.Write(tetCount);
        for (int i = 0; i < tetCount; i++)
        {
            bw.Write(0); bw.Write(1); bw.Write(2); bw.Write(3);
            bw.Write(-1); bw.Write(0); bw.Write(2); bw.Write(-1);
            for (int m = 0; m < 12; m++) bw.Write(m == 5 ? 1.25f : (float)m);
        }

        bw.Write(hullRayCount);
        for (int i = 0; i < hullRayCount; i++)
        {
            bw.Write((float)i); bw.Write((float)(i * 2)); bw.Write((float)(i * 3));
        }

        bw.Write(probeSetCount);
        for (int i = 0; i < probeSetCount; i++)
        {
            for (int b = 0; b < 16; b++) bw.Write((byte)b);
            bw.Write(0);
            bw.Write(probeCount);
        }

        bw.Write(probeCount);
        for (int i = 0; i < probeCount; i++)
        {
            bw.Write((float)i); bw.Write((float)(i * 2)); bw.Write((float)(i * 3));
        }

        bw.Write(nonTetCount);
        for (int i = 0; i < nonTetCount; i++)
        {
            for (int b = 0; b < 16; b++) bw.Write((byte)(255 - b));
            bw.Write(7);
        }

        bw.Write(probeCount);
        for (int i = 0; i < probeCount; i++)
        {
            for (int c = 0; c < 27; c++) bw.Write(c == 0 ? 0.75f : 0.01f * c);
        }

        bw.Write(occlusionCount);
        for (int i = 0; i < occlusionCount; i++)
        {
            bw.Write(4); bw.Write(0); bw.Write(1); bw.Write(-1); bw.Write(-1);
            bw.Write(4); bw.Write(1f); bw.Write(0.5f); bw.Write(0f); bw.Write(0f);
            bw.Write(4); bw.Write((sbyte)0); bw.Write((sbyte)1); bw.Write((sbyte)-1); bw.Write((sbyte)-1);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static LightProbes CreateLightProbesWithTypeTree(
        SerializedFile sf,
        long pathId,
        List<TypeTreeNode> nodes,
        byte[] payload,
        CancellationToken ct)
    {
        var st = new SerializedType { classID = (int)ClassIDType.LightProbes, m_Type = new TypeTree { m_Nodes = nodes } };
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = 0,
            byteSize = (uint)payload.Length,
            classID = (int)ClassIDType.LightProbes,
            serializedType = st
        };
        using var fr = new FileReader(sf.fileName, new MemoryStream(payload, writable: false)) { Endian = EndianType.LittleEndian };
        var or = new ObjectReader(fr, sf, info);
        return new LightProbes(or, ct);
    }

    private static List<TypeTreeNode> BuildTerrainDataTypeTreeWithTreeColor32(string rgbaType, bool use2022Aliases) =>
    [
        Node("TerrainData", "Base", 0),
        ..NodeString("m_Name", 1),
        Node("DetailDatabase", "m_DetailDatabase", 1),
        Node("vector", "m_Patches", 2),
        Node("Array", "Array", 3),
        Node("int", "size", 4),
        Node("DetailPatch", "data", 4),
        Node("vector", "layerIndices", 5),
        Node("Array", "Array", 6, align: true),
        Node("int", "size", 7),
        Node("UInt8", "data", 7),
        Node("vector", use2022Aliases ? "coverage" : "numberOfObjects", 5),
        Node("Array", "Array", 6, align: true),
        Node("int", "size", 7),
        Node("UInt8", "data", 7),
        Node("vector", "m_DetailPrototypes", 2),
        Node("Array", "Array", 3),
        Node("int", "size", 4),
        Node("DetailPrototype", "data", 4),
        Node("float", use2022Aliases ? "holeTestRadius" : "holeEdgePadding", 5),
        Node("vector", "m_TreeInstances", 2),
        Node("Array", "Array", 3),
        Node("int", "size", 4),
        Node("TreeInstance", "data", 4),
        Node("Vector3f", "position", 5),
        Node("float", "x", 6), Node("float", "y", 6), Node("float", "z", 6),
        Node("float", "widthScale", 5),
        Node("float", "heightScale", 5),
        Node("float", "rotation", 5),
        Node("ColorRGBA", "color", 5),
        Node(rgbaType, "rgba", 6),
        Node("ColorRGBA", "lightmapColor", 5),
        Node(rgbaType, "rgba", 6),
        Node("int", "index", 5),
        Node("Heightmap", "m_Heightmap", 1),
        Node("vector", "m_Heights", 2),
        Node("Array", "Array", 3, align: true),
        Node("int", "size", 4),
        Node("SInt16", "data", 4),
        Node("int", "m_Resolution", 2),
        Node("Vector3f", "m_Scale", 2),
        Node("float", "x", 3), Node("float", "y", 3), Node("float", "z", 3)
    ];

    private static byte[] BuildTerrainDataTypeTreePayload(
        string name,
        uint treeColorRgba,
        uint treeLightmapColorRgba,
        byte[] coverageBytes,
        float holeTestRadius,
        int resolution,
        Vector3 scale)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, name);

        // m_Patches (1 patch)
        bw.Write(1);
        bw.Write(1); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // layerIndices aligned
        bw.Write(coverageBytes.Length);
        bw.Write(coverageBytes);
        int covPad = (4 - (coverageBytes.Length & 3)) & 3;
        for (int p = 0; p < covPad; p++) bw.Write((byte)0);

        // m_DetailPrototypes (1 prototype)
        bw.Write(1);
        bw.Write(holeTestRadius);

        // m_TreeInstances (1 tree with opaque RGBA > int.MaxValue)
        bw.Write(1);
        bw.Write(0.25f); bw.Write(0.5f); bw.Write(0.75f);
        bw.Write(1f); bw.Write(1f); bw.Write(0f);
        bw.Write(treeColorRgba);
        bw.Write(treeLightmapColorRgba);
        bw.Write(0);

        // m_Heightmap
        int count = resolution * resolution;
        bw.Write(count);
        for (int i = 0; i < count; i++) bw.Write((short)(i * 100));
        if (((count * 2) & 3) != 0) bw.Write((short)0);
        bw.Write(resolution);
        bw.Write(scale.X); bw.Write(scale.Y); bw.Write(scale.Z);

        bw.Flush();
        return ms.ToArray();
    }

    private static TerrainData CreateTerrainDataWithTypeTree(
        SerializedFile sf,
        long pathId,
        List<TypeTreeNode> nodes,
        byte[] payload)
    {
        var st = new SerializedType { classID = (int)ClassIDType.TerrainData, m_Type = new TypeTree { m_Nodes = nodes } };
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = 0,
            byteSize = (uint)payload.Length,
            classID = (int)ClassIDType.TerrainData,
            serializedType = st
        };
        using var fr = new FileReader(sf.fileName, new MemoryStream(payload, writable: false)) { Endian = EndianType.LittleEndian };
        var or = new ObjectReader(fr, sf, info);
        return new TerrainData(or);
    }
}
