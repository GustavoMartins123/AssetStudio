#nullable enable
using System;
using System.Collections.Generic;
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
    private int _teardownExecuted;

    public ResourceLifetimeCoordinator(
        IUiDispatcher? uiDispatcher = null,
        Action<string>? onTeardownStage = null)
    {
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        _onTeardownStage = onTeardownStage;
    }

    public OwnedResourceScope OwnedResources => _ownedResources;
    public bool IsTornDown => Volatile.Read(ref _teardownExecuted) != 0;

    public T TrackResource<T>(T resource) where T : class, IDisposable
        => _ownedResources.Track(resource);

    public void TrackCleanup(Action cleanup)
        => _ownedResources.TrackCleanup(cleanup);

    public async Task StopActiveBackgroundWorkForNavigationAsync(IResourceLifetimeNavigationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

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
                await Task.WhenAny(activeIndexingTask, Task.Delay(TimeSpan.FromMilliseconds(1500)));
            }
            catch
            {
            }
        }
    }

    public bool ExecuteUnifiedTeardown(IResourceLifetimeTeardownHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        // Stage 1: Block new operations and guarantee idempotent single teardown execution.
        if (Interlocked.Exchange(ref _teardownExecuted, 1) != 0)
        {
            return false;
        }

        _onTeardownStage?.Invoke("block-new-ops");

        // Stage 2: Cancel active session, indexing, scans, analysis, preview/request coordinators, and preloaders.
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

        // Stage 3: Await bounded cancellation boundary for active background indexing if still finishing.
        _onTeardownStage?.Invoke("await");
        host.FlushAvatarPreviewSettingsSave();

        // Stage 4: Dispose previews, workspace tabs/UX, native GPU renderers, timers, audio/video, and docked editors.
        _onTeardownStage?.Invoke("dispose-previews");
        host.ClearPreviewAndAnimationCaches();
        host.TeardownWorkspaceAndPreviews();
        host.DetachUiEventHandlersAndTimers();
        host.DisposeMediaAndAudioServices();

        // Stage 5: Clear per-project caches, collections, static auxiliary caches, assembly loader, and runtimes.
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

        // Stage 6: Release file handles, ViewModels, OwnedResourceScope, and composition scopes, then schedule reclaim.
        _onTeardownStage?.Invoke("release-handles");
        host.ViewModel.ResetSession();
        host.ViewModel.Dispose();
        host.DetachDataContext();

        _ownedResources.Dispose();
        host.RenderDeviceScope?.Dispose();
        host.WorkspaceScope?.Dispose();

        if (host.ProjectSessionScope != null)
        {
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
        _ = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
            clearSharedCaches: !ActiveSessionRegistry.HasActiveSessions);
        return true;
    }

    public MemoryPressureResult HandleMemoryPressureCallback(
        Func<bool> isWindowClosingOrClosed,
        Func<string, Task<MemoryPressureResult>> showMemoryPressureWarningDialogAsync,
        string operation,
        int loadPercent,
        int limitPercent)
    {
        ArgumentNullException.ThrowIfNull(isWindowClosingOrClosed);
        ArgumentNullException.ThrowIfNull(showMemoryPressureWarningDialogAsync);

        if (isWindowClosingOrClosed())
        {
            return MemoryPressureResult.StopAndKeep;
        }

        if (_uiDispatcher.CheckAccess())
        {
            return MemoryPressureResult.Continue;
        }

        return _uiDispatcher.InvokeAsync(async () =>
        {
            if (isWindowClosingOrClosed())
            {
                return MemoryPressureResult.StopAndKeep;
            }

            var message = BuildMemoryPressurePromptMessage(operation, loadPercent, limitPercent);
            return await showMemoryPressureWarningDialogAsync(message);
        }).GetAwaiter().GetResult();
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
        _ownedResources.Dispose();
    }
}
