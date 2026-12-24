#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed class ProjectSessionCoordinator
{
    public const int DefaultUserInteractionPriorityMilliseconds = 1200;
    public const int DefaultUserInteractionYieldDelayMilliseconds = 40;

    private readonly ApplicationScope? _applicationScope;
    private readonly ProjectSessionScope? _sessionScope;
    private readonly WorkspaceScope? _workspaceScope;
    private readonly ProjectSessionCoordinatorService _sessionService;
    private readonly PreviewResolutionCoordinatorService _previewResolutionService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Func<TaskCenterCategory, string, string?, bool, CancellationToken, OperationScope?>? _operationScopeFactory;
    private long _userInteractionPriorityUntilTimestamp;
    private long _lazyIndexingSessionId;
    private int _projectAutoIndexStarted;
    private string? _pendingStatusText;
    private int _statusUpdatePending;
    private int _pendingProgressBarValue;
    private int _progressBarUpdatePending;
    private readonly object _indexingPanelLock = new();
    private PendingIndexingSnapshot? _pendingIndexingSnapshot;
    private int _indexingSnapshotUpdatePending;
    private PendingHidePanel? _pendingHidePanel;
    private int _hidePanelUpdatePending;
    private long _indexingPanelSequence;

    private sealed class PendingHidePanel
    {
        public readonly long Sequence;
        public readonly Action Hide;

        public PendingHidePanel(long sequence, Action hide)
        {
            Sequence = sequence;
            Hide = hide;
        }
    }

    private sealed class PendingIndexingSnapshot
    {
        public readonly long Sequence;
        public readonly IndexingProgressSnapshot Snapshot;
        public readonly Action<IndexingProgressSnapshot> Apply;

        public PendingIndexingSnapshot(long sequence, IndexingProgressSnapshot snapshot, Action<IndexingProgressSnapshot> apply)
        {
            Sequence = sequence;
            Snapshot = snapshot;
            Apply = apply;
        }
    }

    public ProjectSessionCoordinator(
        ApplicationScope? applicationScope,
        ProjectSessionScope? sessionScope,
        WorkspaceScope? workspaceScope,
        ProjectSessionCoordinatorService sessionService,
        PreviewResolutionCoordinatorService previewResolutionService,
        IUiDispatcher? uiDispatcher = null,
        Func<TaskCenterCategory, string, string?, bool, CancellationToken, OperationScope?>? operationScopeFactory = null)
    {
        _applicationScope = applicationScope;
        _sessionScope = sessionScope;
        _workspaceScope = workspaceScope;
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _previewResolutionService = previewResolutionService ?? throw new ArgumentNullException(nameof(previewResolutionService));
        _uiDispatcher = uiDispatcher ?? applicationScope?.UiDispatcher ?? ImmediateUiDispatcher.Instance;
        _operationScopeFactory = operationScopeFactory;
    }

    public ApplicationScope? ApplicationScope => _applicationScope;
    public ProjectSessionScope? SessionScope => _sessionScope;
    public WorkspaceScope? WorkspaceScope => _workspaceScope;
    public ProjectSessionCoordinatorService SessionService => _sessionService;
    public PreviewResolutionCoordinatorService PreviewResolutionService => _previewResolutionService;
    public long LazyIndexingSessionId
    {
        get => Volatile.Read(ref _lazyIndexingSessionId);
        set => Volatile.Write(ref _lazyIndexingSessionId, value);
    }

    public bool IsProjectAutoIndexStarted => Volatile.Read(ref _projectAutoIndexStarted) != 0;

    public Action? DetachGalleryThumbnailCache { get; set; }

    public ProjectSessionActivation BeginSessionTransition(string? projectKey = null)
    {
        var activation = _sessionService.BeginSessionTransition(projectKey);
        Volatile.Write(ref _lazyIndexingSessionId, activation.Generation);
        if (_sessionScope != null && !_sessionScope.IsTearingDownOrDisposed)
        {
            _sessionScope.AdvanceSessionGeneration();
        }

        return activation;
    }

    public void TeardownActiveSession()
    {
        _sessionService.TeardownCurrentSession();
        Volatile.Write(ref _lazyIndexingSessionId, _sessionService.ActiveGeneration);
        try
        {
            DetachGalleryThumbnailCache?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to detach gallery thumbnail cache during session teardown: {ex.Message}");
        }

        var hasOtherSessions = ActiveSessionRegistry.HasOtherActiveSessions(_sessionScope);
        _sessionScope?.ShaderSceneCache.Clear(clearSharedSegmentCache: !hasOtherSessions);
        if (!hasOtherSessions)
        {
            ShaderPreviewSceneCache.Shared.Clear();
        }
    }

    public ExecutionContextToken CaptureCurrentExecutionToken(
        long requestGeneration = 0L,
        string operationId = "",
        bool includeActiveTab = true)
    {
        if (includeActiveTab)
        {
            var activeTab = _workspaceScope?.ActiveTabScope;
            if (activeTab != null && !activeTab.IsDisposed)
            {
                var tabToken = activeTab.CreateExecutionToken(requestGeneration, operationId);
                if (tabToken.HasSession || _sessionScope == null)
                {
                    return tabToken;
                }

                return _sessionScope.CreateExecutionToken(
                    tabId: activeTab.TabId,
                    tabGeneration: activeTab.TabGeneration,
                    requestGeneration: requestGeneration,
                    operationId: operationId);
            }
        }

        if (_sessionScope != null && !_sessionScope.IsTearingDownOrDisposed)
        {
            return _sessionScope.CreateExecutionToken(
                tabId: string.Empty,
                tabGeneration: 0L,
                requestGeneration: requestGeneration,
                operationId: operationId);
        }

        var activeGen = Volatile.Read(ref _lazyIndexingSessionId);
        if (activeGen == 0L)
        {
            activeGen = _sessionService.ActiveGeneration;
        }

        return new ExecutionContextToken(
            SessionId: _sessionScope?.SessionId ?? string.Empty,
            SessionGeneration: activeGen,
            TabId: string.Empty,
            TabGeneration: 0L,
            RequestGeneration: requestGeneration,
            OperationId: operationId ?? string.Empty);
    }

    public PreviewScope? BeginScopedPreview(
        string previewIdentity,
        string? assetKey = null,
        PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None)
    {
        var activeTab = _workspaceScope?.ActiveTabScope;
        if (activeTab != null && !activeTab.IsDisposed)
        {
            return activeTab.BeginPreview(previewIdentity, assetKey, surfaceKind);
        }

        if (_sessionScope != null && !_sessionScope.IsTearingDownOrDisposed)
        {
            return _sessionScope.CreatePreviewScope(previewIdentity, assetKey, surfaceKind);
        }

        return null;
    }

    public OperationScope? BeginScopedOperation(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        if (_sessionScope != null && !_sessionScope.IsTearingDownOrDisposed)
        {
            return _sessionScope.CreateOperationScope(category, title, detail, canCancel, externalCancellationToken);
        }

        return _operationScopeFactory?.Invoke(category, title, detail, canCancel, externalCancellationToken);
    }

    public void ScheduleProjectIndexingOnOpen(
        ProjectLaunchContext? projectContext,
        Func<bool> isClosingOrReturning,
        Func<Task> startOnOpenAsync)
    {
        ArgumentNullException.ThrowIfNull(isClosingOrReturning);
        ArgumentNullException.ThrowIfNull(startOnOpenAsync);

        if (projectContext == null || isClosingOrReturning())
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _projectAutoIndexStarted, 1, 0) != 0)
        {
            return;
        }

        _uiDispatcher.Post(
            () => AsyncTaskObserver.Observe(startOnOpenAsync(), "project-indexing-on-open"),
            UiDispatchPriority.Background);
    }

    public async Task StartProjectIndexingOnOpenAsync(
        ProjectLaunchContext? projectContext,
        AssetsManager assetsManager,
        AppSettings appSettings,
        Func<bool> isClosingOrReturning,
        Action<string> updateStatus,
        Action saveAppSettings,
        Func<string[], string, Task> beginProgressiveLoadAsync)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(appSettings);
        ArgumentNullException.ThrowIfNull(isClosingOrReturning);
        ArgumentNullException.ThrowIfNull(updateStatus);
        ArgumentNullException.ThrowIfNull(saveAppSettings);
        ArgumentNullException.ThrowIfNull(beginProgressiveLoadAsync);

        if (isClosingOrReturning())
        {
            return;
        }

        var root = projectContext?.Project.ProjectRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            updateStatus("Project opened. Set a project root to index assets.");
            return;
        }

        if (!Directory.Exists(root))
        {
            updateStatus($"Project root not found: {root}");
            return;
        }

        assetsManager.ProjectRoot = root;
        appSettings.ProjectRoot = root;
        saveAppSettings();

        await beginProgressiveLoadAsync(new[] { root }, "Opening project");
    }

    public static void SaveCurrentProjectAfterLoad(
        ProjectLaunchContext? projectContext,
        SQLiteProjectIndexCache sqliteCache,
        ProjectScanResult? scanResult,
        string? productName,
        int assetCount,
        int exportableAssetCount)
    {
        if (projectContext == null)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(sqliteCache);

        try
        {
            var scanSignature = scanResult == null ? null : sqliteCache.GetFolderSignature(scanResult);
            projectContext.Store.UpdateProjectAfterLoad(
                projectContext.Project.Id,
                scanResult,
                scanSignature,
                productName,
                assetCount,
                exportableAssetCount);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to update project metadata: {ex.Message}");
        }
    }

    public static bool ShouldKeepFile(
        string fileName,
        object preloaderLock,
        HashSet<string> preloadedUniqueIds,
        Func<string?> getCurrentlySelectedUniqueId,
        HashSet<string> activePreviewDependencyFileNames)
    {
        ArgumentNullException.ThrowIfNull(preloaderLock);
        ArgumentNullException.ThrowIfNull(preloadedUniqueIds);
        ArgumentNullException.ThrowIfNull(getCurrentlySelectedUniqueId);
        ArgumentNullException.ThrowIfNull(activePreviewDependencyFileNames);

        lock (preloaderLock)
        {
            var selectedUniqueId = getCurrentlySelectedUniqueId();
            return preloadedUniqueIds.Any(uid => uid.StartsWith(fileName + "#", StringComparison.Ordinal))
                || (selectedUniqueId != null && selectedUniqueId.StartsWith(fileName + "#", StringComparison.Ordinal))
                || activePreviewDependencyFileNames.Contains(fileName);
        }
    }

    public void PostStatusUpdate(string text, Action<string> applyStatusOnUi)
    {
        ArgumentNullException.ThrowIfNull(applyStatusOnUi);

        Volatile.Write(ref _pendingStatusText, text);
        if (Interlocked.CompareExchange(ref _statusUpdatePending, 1, 0) == 0)
        {
            _uiDispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _statusUpdatePending, 0);
                applyStatusOnUi(Volatile.Read(ref _pendingStatusText) ?? string.Empty);
            }, UiDispatchPriority.Background);
        }
    }

    public void PostProgressBarValue(
        int value,
        Func<bool> isExporting,
        Func<double, double> computeEffectiveProgress,
        Action<double> applyProgressOnUi)
    {
        ArgumentNullException.ThrowIfNull(isExporting);
        ArgumentNullException.ThrowIfNull(computeEffectiveProgress);
        ArgumentNullException.ThrowIfNull(applyProgressOnUi);

        Volatile.Write(ref _pendingProgressBarValue, value);
        var isTerminal = value >= 100 || value <= 0;
        if (isTerminal || Interlocked.CompareExchange(ref _progressBarUpdatePending, 1, 0) == 0)
        {
            if (isTerminal)
            {
                Interlocked.Exchange(ref _progressBarUpdatePending, 1);
            }

            _uiDispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _progressBarUpdatePending, 0);
                var latestValue = Volatile.Read(ref _pendingProgressBarValue);
                applyProgressOnUi(isExporting() ? latestValue : computeEffectiveProgress(latestValue));
            }, isTerminal ? UiDispatchPriority.Normal : UiDispatchPriority.Background);
        }
    }

    public void PostIndexingProgressSnapshot(
        IndexingProgressSnapshot snapshot,
        Action<IndexingProgressSnapshot> applySnapshotOnUi)
    {
        ArgumentNullException.ThrowIfNull(applySnapshotOnUi);

        var isTerminal = snapshot.Status is IndexingStatus.Completed
            or IndexingStatus.Cancelled
            or IndexingStatus.Failed
            or IndexingStatus.Idle;

        if (_uiDispatcher.CheckAccess())
        {
            lock (_indexingPanelLock)
            {
                _indexingPanelSequence++;
                _pendingHidePanel = null;
                _pendingIndexingSnapshot = null;
            }

            applySnapshotOnUi(snapshot);
            return;
        }

        bool shouldPost;
        lock (_indexingPanelLock)
        {
            var sequence = ++_indexingPanelSequence;
            _pendingHidePanel = null;
            _pendingIndexingSnapshot = new PendingIndexingSnapshot(sequence, snapshot, applySnapshotOnUi);
            if (isTerminal || _indexingSnapshotUpdatePending == 0)
            {
                _indexingSnapshotUpdatePending = 1;
                shouldPost = true;
            }
            else
            {
                shouldPost = false;
            }
        }

        if (shouldPost)
        {
            _uiDispatcher.Post(() =>
            {
                PendingIndexingSnapshot? pending;
                lock (_indexingPanelLock)
                {
                    _indexingSnapshotUpdatePending = 0;
                    pending = _pendingIndexingSnapshot;
                    _pendingIndexingSnapshot = null;
                    if (pending != null && pending.Sequence < _indexingPanelSequence)
                    {
                        pending = null;
                    }
                }

                pending?.Apply(pending.Snapshot);
            }, isTerminal ? UiDispatchPriority.Normal : UiDispatchPriority.Background);
        }
    }

    public void PostHideIndexingProgressPanel(Action hidePanelOnUi)
    {
        ArgumentNullException.ThrowIfNull(hidePanelOnUi);

        if (_uiDispatcher.CheckAccess())
        {
            lock (_indexingPanelLock)
            {
                _indexingPanelSequence++;
                _pendingIndexingSnapshot = null;
                _pendingHidePanel = null;
            }

            hidePanelOnUi();
            return;
        }

        bool shouldPost;
        lock (_indexingPanelLock)
        {
            var sequence = ++_indexingPanelSequence;
            _pendingIndexingSnapshot = null;
            _pendingHidePanel = new PendingHidePanel(sequence, hidePanelOnUi);
            if (_hidePanelUpdatePending == 0)
            {
                _hidePanelUpdatePending = 1;
                shouldPost = true;
            }
            else
            {
                shouldPost = false;
            }
        }

        if (shouldPost)
        {
            _uiDispatcher.Post(() =>
            {
                PendingHidePanel? pending;
                lock (_indexingPanelLock)
                {
                    _hidePanelUpdatePending = 0;
                    pending = _pendingHidePanel;
                    _pendingHidePanel = null;
                    if (pending != null && pending.Sequence < _indexingPanelSequence)
                    {
                        pending = null;
                    }
                }

                pending?.Hide();
            }, UiDispatchPriority.Background);
        }
    }

    public void PrioritizeUserInteraction(int milliseconds = DefaultUserInteractionPriorityMilliseconds)
    {
        var now = Stopwatch.GetTimestamp();
        var extensionTicks = (long)(milliseconds / 1000.0 * Stopwatch.Frequency);
        var until = now + Math.Max(extensionTicks, 1);

        while (true)
        {
            var current = Interlocked.Read(ref _userInteractionPriorityUntilTimestamp);
            if (current >= until)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _userInteractionPriorityUntilTimestamp, until, current) == current)
            {
                return;
            }
        }
    }

    public bool IsUserInteractionPriorityActive()
        => Interlocked.Read(ref _userInteractionPriorityUntilTimestamp) > Stopwatch.GetTimestamp();

    public bool ShouldPauseBackgroundWork(int foregroundLazyLoadCount)
        => IsUserInteractionPriorityActive() || foregroundLazyLoadCount > 0;

    public async Task WaitForUserInteractionPriorityToClearAsync(
        bool isLazyLoading,
        Func<int> getForegroundLazyLoadCount,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(getForegroundLazyLoadCount);

        if (!isLazyLoading)
        {
            return;
        }

        while (!token.IsCancellationRequested && ShouldPauseBackgroundWork(getForegroundLazyLoadCount()))
        {
            await Task.Delay(DefaultUserInteractionYieldDelayMilliseconds, token).ConfigureAwait(false);
        }
    }

    public void YieldBackgroundWorkForUserInteraction(
        bool isLazyLoading,
        Func<int> getForegroundLazyLoadCount)
        => YieldBackgroundWorkForUserInteraction(isLazyLoading, getForegroundLazyLoadCount, CancellationToken.None);

    public void YieldBackgroundWorkForUserInteraction(
        bool isLazyLoading,
        Func<int> getForegroundLazyLoadCount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(getForegroundLazyLoadCount);

        if (!isLazyLoading)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested && ShouldPauseBackgroundWork(getForegroundLazyLoadCount()))
        {
            try
            {
                Task.Delay(DefaultUserInteractionYieldDelayMilliseconds, cancellationToken).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
