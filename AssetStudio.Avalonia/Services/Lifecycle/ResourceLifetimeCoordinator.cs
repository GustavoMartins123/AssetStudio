#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Lifecycle;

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
    private readonly object _promptCtsLock = new();
    private CancellationTokenSource _promptShutdownCts = new();
    private int _promptShutdownDisposed;
    private int _teardownExecuted;
    private Task<bool>? _activeTeardownTask;

    public ResourceLifetimeCoordinator(
        IUiDispatcher? uiDispatcher = null,
        Action<string>? onTeardownStage = null)
    {
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        _onTeardownStage = onTeardownStage;
    }

    public OwnedResourceScope OwnedResources => _ownedResources;
    public bool IsTornDown => Volatile.Read(ref _teardownExecuted) != 0;
    public Task<bool>? ActiveTeardownTask => Volatile.Read(ref _activeTeardownTask);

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

    public async Task StopActiveBackgroundWorkForNavigationAsync(IResourceLifetimeNavigationHost host)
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
                await AwaitTaskBoundedAsync(activeIndexingTask, TimeSpan.FromMilliseconds(1500), "navigation-indexing-drain")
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
            indexingAwaitTimeout ?? TimeSpan.FromSeconds(5),
            cancellationToken);
        Volatile.Write(ref _activeTeardownTask, task);
        return task;
    }

    private async Task<bool> ExecuteUnifiedTeardownCoreAsync(
        IResourceLifetimeTeardownHost host,
        TimeSpan indexingAwaitTimeout,
        CancellationToken cancellationToken)
    {
        BeginTeardownCancellationStages(host);

        // Await bounded cancellation boundary for active background indexing before releasing resources.
        _onTeardownStage?.Invoke("await");
        var awaitStopwatch = Stopwatch.StartNew();
        var activeIndexingTask = host.LoadingService.ActiveIndexingTask;
        if (activeIndexingTask != null && !activeIndexingTask.IsCompleted)
        {
            await AwaitTaskBoundedAsync(activeIndexingTask, indexingAwaitTimeout, "teardown-indexing-drain", cancellationToken)
                .ConfigureAwait(false);
        }

        bool deferFinalDispose;
        if (_uiDispatcher.CheckAccess())
        {
            host.FlushAvatarPreviewSettingsSave();
            deferFinalDispose = CompleteTeardownStages4To6(host, useAsyncSessionDispose: true);
        }
        else
        {
            deferFinalDispose = await _uiDispatcher.InvokeAsync(() =>
            {
                host.FlushAvatarPreviewSettingsSave();
                return CompleteTeardownStages4To6(host, useAsyncSessionDispose: true);
            }).ConfigureAwait(false);
        }

        if (deferFinalDispose && host.ProjectSessionScope != null)
        {
            var remainingTimeout = indexingAwaitTimeout - awaitStopwatch.Elapsed;
            if (remainingTimeout < TimeSpan.Zero)
            {
                remainingTimeout = TimeSpan.Zero;
            }

            await host.ProjectSessionScope.TeardownAsync(remainingTimeout).ConfigureAwait(false);
            await host.ProjectSessionScope.DisposeAsync().ConfigureAwait(false);
            host.OwnedCompositionRoot?.Dispose();
            AsyncTaskObserver.Observe(
                ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
                    clearSharedCaches: !ActiveSessionRegistry.HasActiveSessions),
                "post-close-memory-reclaim");
        }

        return true;
    }

    public bool ExecuteUnifiedTeardown(IResourceLifetimeTeardownHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        // Block new operations and guarantee idempotent single teardown execution.
        if (Interlocked.Exchange(ref _teardownExecuted, 1) != 0)
        {
            return false;
        }

        BeginTeardownCancellationStages(host);

        // Wait briefly off the UI thread for active background indexing before releasing resources.
        _onTeardownStage?.Invoke("await");
        var activeIndexingTask = host.LoadingService.ActiveIndexingTask;
        if (activeIndexingTask != null && !activeIndexingTask.IsCompleted)
        {
            if (!_uiDispatcher.CheckAccess())
            {
                try
                {
                    if (!activeIndexingTask.Wait(TimeSpan.FromSeconds(5)))
                    {
                        AsyncTaskObserver.Observe(activeIndexingTask, "teardown-indexing-drain");
                    }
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
        CompleteTeardownStages4To6(host, useAsyncSessionDispose: false);
        return true;
    }

    private void BeginTeardownCancellationStages(IResourceLifetimeTeardownHost host)
    {
        CancelPendingPrompts();
        _onTeardownStage?.Invoke("block-new-ops");

        // Cancel active session, indexing, scans, analysis, preview/request coordinators, and preloaders.
        _onTeardownStage?.Invoke("cancel");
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

    private bool CompleteTeardownStages4To6(IResourceLifetimeTeardownHost host, bool useAsyncSessionDispose)
    {
        // Dispose previews, workspace tabs/UX, native GPU renderers, timers, audio/video, and docked editors.
        _onTeardownStage?.Invoke("dispose-previews");
        host.ClearPreviewAndAnimationCaches();
        host.TeardownWorkspaceAndPreviews();
        host.DetachUiEventHandlersAndTimers();
        host.DisposeMediaAndAudioServices();

        // Clear per-project caches, collections, static auxiliary caches, assembly loader, and runtimes.
        _onTeardownStage?.Invoke("clear-caches");
        host.ClearUiCollectionsAndSessionState();
        host.RestoreStaticHooks();

        host.AssetsManager.ShouldKeepFileCallback = null;
        host.AssetsManager.ConfirmExternalCascadeCallback = null;
        host.AssetsManager.DecompressionCache = null;
        host.AssetsManager.InstanceCacheDirectory = string.Empty;
        host.ProjectSessionScope?.ShaderSceneCache.Clear();

        var canClearProcessWideStaticCaches = !ActiveSessionRegistry.HasOtherActiveSessions(host.ProjectSessionScope);
        if (canClearProcessWideStaticCaches)
        {
            BundleFile.CacheDirectory = string.Empty;
            host.ClearAuxiliaryStaticCaches();
            SpriteHelper.ClearAtlasCache();
            AssetExportHelper.ClearShaderGuidCache();
        }

        lock (host.AssemblyLoader)
        {
            host.AssemblyLoader.Clear();
        }
        host.DisposeAuxiliaryRuntimes();

        // Release file handles, ViewModels, OwnedResourceScope, and composition scopes, then schedule reclaim.
        _onTeardownStage?.Invoke("release-handles");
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

    private static async Task AwaitTaskBoundedAsync(
        Task task,
        TimeSpan timeout,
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
            await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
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
