#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public enum TeardownStage
{
    BlockNewOperations,
    RequestCancellation,
    AwaitInFlightOperations,
    StopStreaming,
    SuspendRendering,
    SynchronizeGraphics,
    ReleasePreviews,
    UnregisterEvents,
    ReleaseNativeResources,
    ReleaseSessionCaches,
    CloseConnections,
    ReleaseFiles,
    DisposeProjectContext
}

public interface IResourceLifetimeNavigationHost
{
    AssetLoadingService LoadingService { get; }
    void SnapshotAndSaveWorkspaceTabsIfReady();
    void TeardownActiveProjectSession();
    void CancelLazySceneHierarchyOperations();
    void CancelProgressiveScan();
    void CancelProjectAnalysis();
    void CancelPendingArenaCoalescedSort();
    void CancelPendingPreview();
    void CancelRequestCoordinators();
    void CancelPreloader();
    void StopMediaAndTimersForNavigation();
    void FlushAvatarPreviewSettingsSave();
}

public interface IResourceLifetimeTeardownHost : IResourceLifetimeNavigationHost
{
    MainWindowViewModel ViewModel { get; }
    AssetsManager AssetsManager { get; }
    AssemblyLoader AssemblyLoader { get; }
    SQLiteProjectIndexCache SqliteCache { get; }
    ProjectSessionCoordinatorService ProjectSessionCoordinatorService { get; }
    PreviewResolutionCoordinatorService PreviewResolutionCoordinatorService { get; }
    ProjectSessionScope? ProjectSessionScope { get; }
    WorkspaceScope? WorkspaceScope { get; }
    RenderDeviceScope? RenderDeviceScope { get; }
    ApplicationCompositionRoot? OwnedCompositionRoot { get; }

    bool UsesExplicitTeardownStages => false;
    IReadOnlyList<Task> GetInFlightTasks() => Array.Empty<Task>();
    void StopStreamingForTeardown() { }
    Task DrainStreamingForTeardownAsync(TimeSpan timeout) => Task.CompletedTask;
    void SuspendRenderingForTeardown() { }
    Task<bool> SynchronizeGraphicsAsync(TimeSpan timeout) => Task.FromResult(true);
    void SynchronizeGraphics() { }
    ValueTask ReleasePreviewsForTeardownAsync() => ValueTask.CompletedTask;
    void ReleasePreviewsForTeardown() { }
    void UnregisterEventsForTeardown() { }
    void ReleaseNativeResourcesForTeardown(bool graphicsSynchronized) { }
    void CloseConnectionsForTeardown() { }
    Task CloseConnectionsForTeardownAsync()
    {
        CloseConnectionsForTeardown();
        return Task.CompletedTask;
    }
    Task ReleaseFilesForTeardownAsync() => Task.CompletedTask;
    void ReleaseFilesForTeardown() { }
    void DisposeProjectContextForTeardown() { }

    void CancelAdditionalTeardownWork();
    void ClearPreviewAndAnimationCaches();
    void TeardownWorkspaceAndPreviews();
    void DetachUiEventHandlersAndTimers();
    void DisposeMediaAndAudioServices();
    void ClearUiCollectionsAndSessionState();
    void RestoreStaticHooks();
    void ClearAuxiliaryStaticCaches();
    void DisposeAuxiliaryRuntimes();
    void DetachDataContext();
}

public sealed class ResourceLifetimeCoordinator : IDisposable
{
    private readonly OwnedResourceScope _ownedResources = new();
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Action<string>? _onTeardownStage;
    private readonly Action<TeardownStage>? _onStageReached;
    private readonly object _stagesLock = new();
    private readonly List<TeardownStage> _recordedStages = new(13);
    private readonly object _promptCtsLock = new();
    private CancellationTokenSource _promptShutdownCts = new();
    private int _promptShutdownDisposed;
    private int _teardownExecuted;
    private Task<bool>? _activeTeardownTask;

    public ResourceLifetimeCoordinator(
        IUiDispatcher? uiDispatcher = null,
        Action<string>? onTeardownStage = null)
        : this(uiDispatcher, onTeardownStage, onStageReached: null)
    {
    }

    public ResourceLifetimeCoordinator(
        IUiDispatcher? uiDispatcher,
        Action<string>? onTeardownStage,
        Action<TeardownStage>? onStageReached)
    {
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        _onTeardownStage = onTeardownStage;
        _onStageReached = onStageReached;
    }

    public OwnedResourceScope OwnedResources => _ownedResources;
    public bool IsTornDown => Volatile.Read(ref _teardownExecuted) != 0;
    public Task<bool>? ActiveTeardownTask => Volatile.Read(ref _activeTeardownTask);

    public IReadOnlyList<TeardownStage> RecordedTeardownStages
    {
        get
        {
            lock (_stagesLock)
            {
                return _recordedStages.ToArray();
            }
        }
    }

    private void RecordTeardownStage(TeardownStage stage, string? legacyStageName = null)
    {
        lock (_stagesLock)
        {
            _recordedStages.Add(stage);
        }

        _onStageReached?.Invoke(stage);
        if (legacyStageName != null)
        {
            _onTeardownStage?.Invoke(legacyStageName);
        }
    }

    public T TrackResource<T>(T resource) where T : class, IDisposable
        => _ownedResources.Track(resource);

    public void TrackCleanup(Action cleanup)
        => _ownedResources.TrackCleanup(cleanup);

    public void CancelPendingPrompts()
    {
        lock (_promptCtsLock)
        {
            if (_promptShutdownDisposed != 0)
            {
                return;
            }

            try
            {
                _promptShutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    internal void ResetPendingPrompts()
    {
        CancellationTokenSource? previous = null;
        lock (_promptCtsLock)
        {
            if (_promptShutdownDisposed != 0 || IsTornDown || !_promptShutdownCts.IsCancellationRequested)
            {
                return;
            }

            previous = _promptShutdownCts;
            _promptShutdownCts = new CancellationTokenSource();
        }

        try
        {
            previous.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task StopActiveBackgroundWorkForNavigationAsync(IResourceLifetimeNavigationHost host)
        => StopActiveBackgroundWorkForNavigationAsync(host, CancellationToken.None);

    public async Task StopActiveBackgroundWorkForNavigationAsync(
        IResourceLifetimeNavigationHost host,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);

        CancelPendingPrompts();
        host.SnapshotAndSaveWorkspaceTabsIfReady();
        host.TeardownActiveProjectSession();
        host.CancelLazySceneHierarchyOperations();
        host.CancelProgressiveScan();
        host.LoadingService.StopIndexing();
        host.CancelProjectAnalysis();
        host.CancelPendingArenaCoalescedSort();
        host.CancelPendingPreview();
        host.CancelRequestCoordinators();
        host.CancelPreloader();
        host.StopMediaAndTimersForNavigation();
        host.FlushAvatarPreviewSettingsSave();

        var activeIndexingTask = host.LoadingService.ActiveIndexingTask;
        if (activeIndexingTask != null && !activeIndexingTask.IsCompleted)
        {
            try
            {
                await AwaitTaskBoundedAsync(activeIndexingTask, timeout: null, "navigation-indexing-drain", cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Error while waiting for active indexing during navigation: {ex.Message}");
            }
        }
    }

    public Task<bool> ExecuteUnifiedTeardownAsync(
        IResourceLifetimeTeardownHost host,
        TimeSpan? indexingAwaitTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);

        // Block new operations and guarantee idempotent single teardown execution.
        if (Interlocked.Exchange(ref _teardownExecuted, 1) != 0)
        {
            return Volatile.Read(ref _activeTeardownTask) ?? Task.FromResult(false);
        }

        var task = ExecuteUnifiedTeardownCoreAsync(
            host,
            indexingAwaitTimeout,
            cancellationToken);
        Volatile.Write(ref _activeTeardownTask, task);
        return task;
    }

    private async Task<bool> ExecuteUnifiedTeardownCoreAsync(
        IResourceLifetimeTeardownHost host,
        TimeSpan? indexingAwaitTimeout,
        CancellationToken cancellationToken)
    {
        if (host.UsesExplicitTeardownStages)
        {
            return await ExecuteOrderedTeardownAsync(host, indexingAwaitTimeout, cancellationToken).ConfigureAwait(false);
        }

        BeginTeardownCancellationStages(host);

        RecordTeardownStage(TeardownStage.AwaitInFlightOperations, "await");
        var awaitStopwatch = indexingAwaitTimeout.HasValue ? Stopwatch.StartNew() : null;
        var activeIndexingTask = host.LoadingService.ActiveIndexingTask;
        if (activeIndexingTask != null && !activeIndexingTask.IsCompleted)
        {
            await AwaitTaskBoundedAsync(activeIndexingTask, indexingAwaitTimeout, "teardown-indexing-drain", cancellationToken)
                .ConfigureAwait(false);
        }

        var extraInFlight = host.GetInFlightTasks();
        if (extraInFlight.Count > 0)
        {
            var remaining = ComputeRemainingTimeout(indexingAwaitTimeout, awaitStopwatch?.Elapsed ?? TimeSpan.Zero);
            await AwaitTaskBoundedAsync(Task.WhenAll(extraInFlight), remaining, "teardown-inflight-drain", cancellationToken)
                .ConfigureAwait(false);
        }

        bool deferFinalDispose;
        if (_uiDispatcher.CheckAccess())
        {
            host.FlushAvatarPreviewSettingsSave();
            deferFinalDispose = CompleteTeardownStagesForLegacyHost(host, useAsyncSessionDispose: true);
        }
        else
        {
            deferFinalDispose = await _uiDispatcher.InvokeAsync(() =>
            {
                host.FlushAvatarPreviewSettingsSave();
                return CompleteTeardownStagesForLegacyHost(host, useAsyncSessionDispose: true);
            }).ConfigureAwait(false);
        }

        if (deferFinalDispose && host.ProjectSessionScope != null)
        {
            var remainingTimeout = ComputeRemainingTimeout(indexingAwaitTimeout, awaitStopwatch?.Elapsed ?? TimeSpan.Zero);
            await RunOffUiThreadAsync(async () =>
            {
                await host.ProjectSessionScope.TeardownAsync(remainingTimeout).ConfigureAwait(false);
                await host.ProjectSessionScope.DisposeAsync().ConfigureAwait(false);
                host.OwnedCompositionRoot?.Dispose();
                AsyncTaskObserver.Observe(
                    ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
                        clearSharedCaches: !ActiveSessionRegistry.HasActiveSessions),
                    "post-close-memory-reclaim");
            }).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> ExecuteOrderedTeardownAsync(
        IResourceLifetimeTeardownHost host,
        TimeSpan? awaitTimeout,
        CancellationToken cancellationToken)
    {
        var awaitStopwatch = awaitTimeout.HasValue ? Stopwatch.StartNew() : null;
        TimeSpan HostTimeout(TimeSpan? remaining) => remaining ?? MaxCooperativeTimerWait;

        CancelPendingPrompts();
        RecordTeardownStage(TeardownStage.BlockNewOperations, "block-new-ops");
        host.ProjectSessionScope?.BlockNewOperationsForTeardown();

        RecordTeardownStage(TeardownStage.RequestCancellation, "cancel");
        host.SnapshotAndSaveWorkspaceTabsIfReady();
        host.ProjectSessionScope?.CancelPendingOperationsForTeardown();
        host.CancelLazySceneHierarchyOperations();
        host.CancelProgressiveScan();
        host.LoadingService.StopIndexing();
        host.CancelProjectAnalysis();
        host.CancelPendingArenaCoalescedSort();
        host.CancelPendingPreview();
        host.CancelPreloader();
        host.CancelAdditionalTeardownWork();
        host.CancelRequestCoordinators();

        RecordTeardownStage(TeardownStage.AwaitInFlightOperations, "await");
        var activeIndexingTask = host.LoadingService.ActiveIndexingTask;
        if (activeIndexingTask != null && !activeIndexingTask.IsCompleted)
        {
            await AwaitTaskBoundedAsync(activeIndexingTask, awaitTimeout, "teardown-indexing-drain", cancellationToken)
                .ConfigureAwait(false);
        }

        var inFlightTasks = host.GetInFlightTasks();
        if (inFlightTasks.Count > 0)
        {
            var remaining = ComputeRemainingTimeout(awaitTimeout, awaitStopwatch?.Elapsed ?? TimeSpan.Zero);
            await AwaitTaskBoundedAsync(Task.WhenAll(inFlightTasks), remaining, "teardown-inflight-drain", cancellationToken)
                .ConfigureAwait(false);
        }

        if (host.ProjectSessionScope != null)
        {
            var remaining = ComputeRemainingTimeout(awaitTimeout, awaitStopwatch?.Elapsed ?? TimeSpan.Zero);
            await host.ProjectSessionScope.AwaitInFlightTasksForTeardownAsync(remaining).ConfigureAwait(false);
        }

        RecordTeardownStage(TeardownStage.StopStreaming);
        await RunOnUiThreadAsync(host.StopStreamingForTeardown).ConfigureAwait(false);
        await host.DrainStreamingForTeardownAsync(
            HostTimeout(ComputeRemainingTimeout(awaitTimeout, awaitStopwatch?.Elapsed ?? TimeSpan.Zero))).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.SuspendRendering);
        await RunOnUiThreadAsync(() =>
        {
            host.FlushAvatarPreviewSettingsSave();
            host.SuspendRenderingForTeardown();
        }).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.SynchronizeGraphics);
        bool graphicsSynchronized = await host.SynchronizeGraphicsAsync(HostTimeout(awaitTimeout)).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.ReleasePreviews, "dispose-previews");
        await RunOnUiThreadAsync(() => host.ClearPreviewAndAnimationCaches()).ConfigureAwait(false);
        if (host.ProjectSessionScope != null)
        {
            await host.ProjectSessionScope.DisposePreviewsAndOperationsForTeardownAsync(disposeWorkspaces: false).ConfigureAwait(false);
        }
        await host.ReleasePreviewsForTeardownAsync().ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.UnregisterEvents);
        await RunOnUiThreadAsync(host.UnregisterEventsForTeardown).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.ReleaseNativeResources);
        await RunOnUiThreadAsync(() => host.ReleaseNativeResourcesForTeardown(graphicsSynchronized)).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.ReleaseSessionCaches, "clear-caches");
        await RunOnUiThreadAsync(() =>
        {
            host.TeardownActiveProjectSession();
            host.ClearUiCollectionsAndSessionState();
            host.RestoreStaticHooks();
        }).ConfigureAwait(false);

        await RunOffUiThreadAsync(() =>
        {
            host.AssetsManager.ShouldKeepFileCallback = null;
            host.AssetsManager.ConfirmExternalCascadeCallback = null;
            host.AssetsManager.DecompressionCache = null;
            host.AssetsManager.InstanceCacheDirectory = string.Empty;
            host.ProjectSessionScope?.ClearSessionCachesForTeardown();

            var canClearProcessWideStaticCaches = !ActiveSessionRegistry.HasOtherActiveSessions(host.ProjectSessionScope);
            if (canClearProcessWideStaticCaches)
            {
                BundleFile.CacheDirectory = string.Empty;
                host.ClearAuxiliaryStaticCaches();
                SpriteHelper.ClearAtlasCache();
                AssetExportHelper.ClearShaderGuidCache();
                TryClearSharedBitmapCachesAndTempArtifacts();
            }

            lock (host.AssemblyLoader)
            {
                host.AssemblyLoader.Clear();
            }
        }).ConfigureAwait(false);
        await RunOnUiThreadAsync(host.DisposeAuxiliaryRuntimes).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.CloseConnections);
        await RunOffUiThreadAsync(async () =>
        {
            await host.CloseConnectionsForTeardownAsync().ConfigureAwait(false);
            if (host.ProjectSessionScope != null)
            {
                host.ProjectSessionScope.CloseConnectionsForTeardown();
            }
            else
            {
                host.SqliteCache.Dispose();
                if (!ActiveSessionRegistry.HasActiveSessions)
                {
                    try { SqliteConnection.ClearAllPools(); } catch (Exception ex) { Logger.Warning($"Failed to clear SQLite pools: {ex.Message}"); }
                }
            }
        }).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.ReleaseFiles);
        await RunOffUiThreadAsync(async () =>
        {
            host.ReleaseFilesForTeardown();
            await host.ReleaseFilesForTeardownAsync().ConfigureAwait(false);
            if (host.ProjectSessionScope != null)
            {
                host.ProjectSessionScope.ReleaseFilesAndDisposeContextForTeardown();
            }
            else
            {
                host.PreviewResolutionCoordinatorService.Dispose();
                host.ProjectSessionCoordinatorService.Dispose();
                host.AssetsManager.Dispose(resetSharedState: !ActiveSessionRegistry.HasActiveSessions);
            }
        }).ConfigureAwait(false);

        RecordTeardownStage(TeardownStage.DisposeProjectContext, "release-handles");
        await RunOnUiThreadAsync(() =>
        {
            host.ViewModel.ResetSession();
            host.ViewModel.Dispose();
            host.DetachDataContext();
            host.DisposeProjectContextForTeardown();
        }).ConfigureAwait(false);

        await RunOffUiThreadAsync(async () =>
        {
            _ownedResources.Dispose();
            if (graphicsSynchronized)
            {
                host.RenderDeviceScope?.Dispose();
            }
            if (host.ProjectSessionScope != null)
            {
                await host.ProjectSessionScope.DisposeWorkspacesForTeardownAsync().ConfigureAwait(false);
                await host.ProjectSessionScope.DisposeAsync().ConfigureAwait(false);
            }
            else if (host.WorkspaceScope != null)
            {
                await host.WorkspaceScope.DisposeAsync().ConfigureAwait(false);
            }

            host.OwnedCompositionRoot?.Dispose();
            AsyncTaskObserver.Observe(
                ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
                    clearSharedCaches: !ActiveSessionRegistry.HasActiveSessions),
                "post-close-memory-reclaim");
        }).ConfigureAwait(false);
        return true;
    }

    public bool ExecuteUnifiedTeardown(IResourceLifetimeTeardownHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        if (Interlocked.Exchange(ref _teardownExecuted, 1) != 0)
        {
            return false;
        }

        BeginTeardownCancellationStages(host);

        RecordTeardownStage(TeardownStage.AwaitInFlightOperations, "await");
        var activeIndexingTask = host.LoadingService.ActiveIndexingTask;
        if (activeIndexingTask != null && !activeIndexingTask.IsCompleted)
        {
            if (!_uiDispatcher.CheckAccess())
            {
                try
                {
                    activeIndexingTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Background indexing faulted during teardown: {ex.Message}");
                }
            }
            else
            {
                AsyncTaskObserver.Observe(activeIndexingTask, "teardown-indexing-drain");
            }
        }

        host.FlushAvatarPreviewSettingsSave();
        CompleteTeardownStagesForLegacyHost(host, useAsyncSessionDispose: false);
        return true;
    }

    private void BeginTeardownCancellationStages(IResourceLifetimeTeardownHost host)
    {
        CancelPendingPrompts();
        RecordTeardownStage(TeardownStage.BlockNewOperations, "block-new-ops");

        RecordTeardownStage(TeardownStage.RequestCancellation, "cancel");
        host.TeardownActiveProjectSession();
        host.CancelLazySceneHierarchyOperations();
        host.CancelProgressiveScan();
        host.LoadingService.StopIndexing();
        host.CancelProjectAnalysis();
        host.CancelPendingArenaCoalescedSort();
        host.CancelPreloader();
        host.CancelAdditionalTeardownWork();
        host.CancelRequestCoordinators();
    }

    private bool CompleteTeardownStagesForLegacyHost(IResourceLifetimeTeardownHost host, bool useAsyncSessionDispose)
    {
        RecordTeardownStage(TeardownStage.StopStreaming);
        host.StopStreamingForTeardown();
        RecordTeardownStage(TeardownStage.SuspendRendering);
        host.SuspendRenderingForTeardown();
        RecordTeardownStage(TeardownStage.SynchronizeGraphics);
        host.SynchronizeGraphics();

        RecordTeardownStage(TeardownStage.ReleasePreviews, "dispose-previews");
        host.ClearPreviewAndAnimationCaches();
        host.TeardownWorkspaceAndPreviews();

        RecordTeardownStage(TeardownStage.UnregisterEvents);
        host.DetachUiEventHandlersAndTimers();

        RecordTeardownStage(TeardownStage.ReleaseNativeResources);
        host.DisposeMediaAndAudioServices();

        RecordTeardownStage(TeardownStage.ReleaseSessionCaches, "clear-caches");
        host.ClearUiCollectionsAndSessionState();
        host.RestoreStaticHooks();

        host.AssetsManager.ShouldKeepFileCallback = null;
        host.AssetsManager.ConfirmExternalCascadeCallback = null;
        host.AssetsManager.DecompressionCache = null;
        host.AssetsManager.InstanceCacheDirectory = string.Empty;
        var canClearProcessWideStaticCaches = !ActiveSessionRegistry.HasOtherActiveSessions(host.ProjectSessionScope);
        host.ProjectSessionScope?.ShaderSceneCache.Clear(clearSharedSegmentCache: canClearProcessWideStaticCaches);

        if (canClearProcessWideStaticCaches)
        {
            BundleFile.CacheDirectory = string.Empty;
            host.ClearAuxiliaryStaticCaches();
            SpriteHelper.ClearAtlasCache();
            AssetExportHelper.ClearShaderGuidCache();
            TryClearSharedBitmapCachesAndTempArtifacts();
        }

        lock (host.AssemblyLoader)
        {
            host.AssemblyLoader.Clear();
        }
        host.DisposeAuxiliaryRuntimes();

        RecordTeardownStage(TeardownStage.CloseConnections);
        RecordTeardownStage(TeardownStage.ReleaseFiles);
        RecordTeardownStage(TeardownStage.DisposeProjectContext, "release-handles");
        host.ViewModel.ResetSession();
        host.ViewModel.Dispose();
        host.DetachDataContext();

        _ownedResources.Dispose();
        host.RenderDeviceScope?.Dispose();
        host.WorkspaceScope?.Dispose();

        if (host.ProjectSessionScope != null)
        {
            if (useAsyncSessionDispose)
            {
                return true;
            }

            host.ProjectSessionScope.Dispose();
        }
        else
        {
            host.PreviewResolutionCoordinatorService.Dispose();
            host.ProjectSessionCoordinatorService.Dispose();
            host.SqliteCache.Dispose();
            host.AssetsManager.Dispose(resetSharedState: !ActiveSessionRegistry.HasActiveSessions);
        }

        host.OwnedCompositionRoot?.Dispose();
        AsyncTaskObserver.Observe(
            ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
                clearSharedCaches: !ActiveSessionRegistry.HasActiveSessions),
            "post-close-memory-reclaim");
        return false;
    }

    public static void FlushViewModelPersistence(MainWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        try { viewModel.WorkspaceTabs.FlushPendingSave(); }
        catch (Exception ex) { Logger.Warning($"Failed to flush workspace tabs during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"); }
        try { viewModel.SessionRecoveryService.FlushPendingCheckpoint(); }
        catch (Exception ex) { Logger.Warning($"Failed to flush session recovery checkpoint during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"); }
    }

    public static async Task FlushViewModelPersistenceAsync(MainWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        try { await viewModel.WorkspaceTabs.FlushPendingSaveAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.Warning($"Failed to flush workspace tabs during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"); }
        try { await viewModel.SessionRecoveryService.FlushPendingCheckpointAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.Warning($"Failed to flush session recovery checkpoint during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"); }
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        if (_uiDispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return _uiDispatcher.InvokeAsync(action);
    }

    private Task RunOffUiThreadAsync(Action action)
    {
        if (!_uiDispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Task.Run(action);
    }

    private Task RunOffUiThreadAsync(Func<Task> action)
    {
        if (!_uiDispatcher.CheckAccess())
        {
            return action();
        }

        return Task.Run(action);
    }

    // Maximum non-infinite TimeSpan accepted by Task.WaitAsync/Task.Delay (.NET Timer physical limit).
    private static readonly TimeSpan MaxCooperativeTimerWait = TimeSpan.FromMilliseconds(int.MaxValue);

    private static TimeSpan? ComputeRemainingTimeout(TimeSpan? totalTimeout, TimeSpan elapsed)
    {
        if (!totalTimeout.HasValue)
        {
            return null;
        }

        var remaining = totalTimeout.Value - elapsed;
        return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }

    private static void TryClearSharedBitmapCachesAndTempArtifacts()
    {
        try { PngBytesToBitmapConverter.ClearDecodedBitmapCache(); } catch { }
        try { MaterialEditorPanel.ClearDecodedThumbnailCache(); } catch { }
        try { ImportHelper.CleanupSessionTempArtifacts(); } catch { }
    }

    private static async Task AwaitTaskBoundedAsync(
        Task task,
        TimeSpan? timeout,
        string operationName,
        CancellationToken cancellationToken = default)
    {
        if (task.IsCompleted)
        {
            AsyncTaskObserver.Observe(task, operationName);
            return;
        }

        try
        {
            if (timeout.HasValue)
            {
                await task.WaitAsync(timeout.Value, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            AsyncTaskObserver.Observe(task, operationName);
        }
        catch (OperationCanceledException)
        {
            AsyncTaskObserver.Observe(task, operationName);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Background task '{operationName}' faulted during wait: {ex.Message}");
        }
    }

    public MemoryPressureResult HandleMemoryPressureCallback(
        Func<bool> isWindowClosingOrClosed,
        Func<string, Task<MemoryPressureResult>> showMemoryPressureWarningDialogAsync,
        string operation,
        int loadPercent,
        int limitPercent)
        => HandleMemoryPressureCallback(
            isWindowClosingOrClosed,
            showMemoryPressureWarningDialogAsync,
            operation,
            loadPercent,
            limitPercent,
            CancellationToken.None);

    public MemoryPressureResult HandleMemoryPressureCallback(
        Func<bool> isWindowClosingOrClosed,
        Func<string, Task<MemoryPressureResult>> showMemoryPressureWarningDialogAsync,
        string operation,
        int loadPercent,
        int limitPercent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isWindowClosingOrClosed);
        ArgumentNullException.ThrowIfNull(showMemoryPressureWarningDialogAsync);

        if (isWindowClosingOrClosed() || cancellationToken.IsCancellationRequested || IsTornDown)
        {
            return MemoryPressureResult.StopAndKeep;
        }

        if (_uiDispatcher.CheckAccess())
        {
            return MemoryPressureResult.Continue;
        }

        using var linkedCts = TryCreateLinkedPromptCts(cancellationToken);
        if (linkedCts == null || linkedCts.IsCancellationRequested)
        {
            return MemoryPressureResult.StopAndKeep;
        }

        var linkedToken = linkedCts.Token;
        var message = BuildMemoryPressurePromptMessage(operation, loadPercent, limitPercent);
        Task<MemoryPressureResult> dialogTask;
        try
        {
            dialogTask = _uiDispatcher.InvokeAsync(async () =>
            {
                if (isWindowClosingOrClosed() || linkedToken.IsCancellationRequested)
                {
                    return MemoryPressureResult.StopAndKeep;
                }

                return await showMemoryPressureWarningDialogAsync(message);
            });
        }
        catch (OperationCanceledException)
        {
            return MemoryPressureResult.StopAndKeep;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to dispatch memory pressure prompt during '{operation}': {ex.Message}");
            return MemoryPressureResult.StopAndKeep;
        }

        return WaitForDialogResultOrCancellation(
            dialogTask,
            () => isWindowClosingOrClosed() || IsTornDown,
            linkedToken,
            MemoryPressureResult.StopAndKeep,
            $"memory-pressure-dialog:{operation}");
    }

    internal static T WaitForDialogResultOrCancellation<T>(
        Task<T> dialogTask,
        Func<bool> isClosing,
        CancellationToken cancellationToken,
        T fallbackResult,
        string operationName)
    {
        if (dialogTask.IsCompleted)
        {
            return UnwrapDialogTask(dialogTask, operationName, fallbackResult);
        }

        if (isClosing() || cancellationToken.IsCancellationRequested)
        {
            AsyncTaskObserver.Observe(dialogTask, operationName);
            return fallbackResult;
        }

        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelTcs)
            : default)
        {
            var completed = Task.WhenAny(dialogTask, cancelTcs.Task).GetAwaiter().GetResult();
            if (!ReferenceEquals(completed, dialogTask) || isClosing() || cancellationToken.IsCancellationRequested)
            {
                AsyncTaskObserver.Observe(dialogTask, operationName);
                return fallbackResult;
            }
        }

        return UnwrapDialogTask(dialogTask, operationName, fallbackResult);
    }

    private static T UnwrapDialogTask<T>(Task<T> dialogTask, string operationName, T fallbackResult)
    {
        try
        {
            return dialogTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return fallbackResult;
        }
        catch (Exception ex)
        {
            Logger.Warning($"UI dialog callback '{operationName}' failed: {ex.Message}");
            return fallbackResult;
        }
    }

    private CancellationTokenSource? TryCreateLinkedPromptCts(CancellationToken externalToken)
    {
        lock (_promptCtsLock)
        {
            if (_promptShutdownDisposed != 0)
            {
                return null;
            }

            return externalToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_promptShutdownCts.Token, externalToken)
                : CancellationTokenSource.CreateLinkedTokenSource(_promptShutdownCts.Token);
        }
    }

    public static string BuildMemoryPressurePromptMessage(string operation, int loadPercent, int limitPercent)
        => $"Memory usage has reached {loadPercent}% (limit: {limitPercent}%) during {operation}.\n\n" +
           "Continuing may slow down your system or cause it to run out of memory.\n\n" +
           "What would you like to do?";

    public static string BuildMemoryPressureErrorMessage(MemoryPressureException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return $"Loading was stopped because system memory usage reached {ex.MemoryLoadPercent}% (limit: {ex.LimitPercent}%).\n\n" +
               $"Operation: {ex.Operation}\n\n" +
               "Options:\n" +
               "• Load fewer bundles at a time\n" +
               "• Close other applications to free RAM\n" +
               "• Raise the limit with ASSETSTUDIO_MEMORY_LIMIT_PERCENT (current: " + ex.LimitPercent + ")";
    }

    public void Dispose()
    {
        lock (_promptCtsLock)
        {
            if (_promptShutdownDisposed == 0)
            {
                _promptShutdownDisposed = 1;
                try
                {
                    _promptShutdownCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                _promptShutdownCts.Dispose();
            }
        }

        _ownedResources.Dispose();
    }
}
