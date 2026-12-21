#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services.Workspace;

public readonly record struct WorkspaceTabScrollOffsets(
    double AssetListOffset,
    double SceneTreeOffset,
    double ContainerTreeOffset);

public readonly record struct WorkspaceTabDockedEditorMetadata(
    string? Kind,
    string? TargetId,
    bool HasUnsavedChanges);

public readonly record struct WorkspaceTabCameraPose(
    global::System.Numerics.Vector3 Position,
    float Yaw,
    float Pitch);

public readonly record struct WorkspaceTabHierarchyNodeDescriptor(
    string NodeName,
    long PathId,
    string SerializedFileName,
    string SceneName,
    string ViewMode);

public interface IWorkspaceTabHost
{
    bool IsClosingOrClosed { get; }
    bool IsReturningToProjectManager { get; }
    bool IsNavigatingHistory { get; set; }
    MainWindowViewModel ViewModel { get; }
    AssetsManager AssetsManager { get; }
    SQLiteProjectIndexCache SqliteCache { get; }
    ProjectScanResult? CurrentScanResult { get; }
    long LazyIndexingSessionId { get; }
    IReadOnlyList<AssetItem> EagerExportableAssets { get; }
    IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes { get; }

    string GetCurrentProductivityProjectKey();
    string? GetCurrentCacheFolderPath();
    int? GetSelectedLeftTabIndex();
    int? GetSelectedRightTabIndex();
    void SetSelectedLeftTabIndex(int index);
    void SetSelectedRightTabIndex(int index);
    string GetCurrentSearchBoxText();
    void SetSearchBoxText(string text, bool cancelDebounce);

    AssetItem? GetSelectedAssetItem();
    AssetItem? GetNewTabTargetAssetItem();
    bool HasExplicitAssetContextItem { get; }
    GameObjectNode? GetSelectedSceneTreeNode();
    ContainerTreeNode? GetSelectedContainerTreeNode();
    AssetItem? ResolveAssetItemForContainerNode(ContainerTreeNode node);

    void SelectAssetItemInList(AssetItem? item, bool scrollIntoView);
    void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView);
    void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes);
    WorkspaceTabScrollOffsets CaptureScrollOffsets();
    void RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets);
    WorkspaceTabDockedEditorMetadata CaptureDockedEditorMetadata();

    void ResetFormCore();
    void CancelPendingPreview();
    void CancelPendingScene3DPreview();
    void SuspendPreviewForHiddenTab();
    void ResumeGlPreviewAfterHiddenTab();
    void ClearScene3DAndLive2DPreviewState();
    void ClearPreview(string? message = null);
    void QueuePreviewAsset(AssetItem item, bool immediate);
    void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab);
    void RefreshLazySceneHierarchyNow(long expectedSessionId, bool forceFullScan);
    Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode);
    Task FilterAssetListAsync(CancellationToken token);
    Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target);
    Task UpdateDumpForSelectedAssetAsync();
    Task UpdateReferencesForActiveSelectionAsync();
    Task UpdateScriptForActiveSelectionAsync();
    Task PreviewSceneHierarchyNodeIn3DAsync(
        GameObjectNode? selectedNode,
        bool entireScene,
        WorkspaceTabScene3DState? restoreSceneState,
        bool skipWorkspaceTabUpdate);
    Task NavigateBackFallbackAsync();
    Task NavigateForwardFallbackAsync();
    Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory);

    bool TryCaptureScene3DCameraPose(out WorkspaceTabCameraPose pose);
    bool TryRestoreScene3DCameraPose(WorkspaceTabCameraPose pose);
    void SyncScene3DSettingsFromViewModel();
    void ReportStatus(string message);
}

public sealed class WorkspaceTabCoordinator : IDisposable
{
    private const int MaxCapturedExpandedHierarchyNodes = 512;

    private readonly IWorkspaceTabHost _host;
    private readonly Func<WorkspaceScope?>? _workspaceScopeProvider;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Dictionary<string, WorkspaceTabStateSnapshot> _tabSnapshots = new(StringComparer.OrdinalIgnoreCase);

    private bool _initialized;
    private bool _disposed;
    private int _uiSyncDepth;
    private long _activationVersion;
    private Func<SessionRestorePlan, Task>? _baseSessionRestoreHandler;
    private WorkspaceTabScene3DState? _activeScene3DTabState;
    private bool _hasPendingPersistedRestore;
    private bool _userInteractedDuringProjectLoad;
    private bool _isAutoRestoringPersistedProjectTab;
    private bool _savedForTeardown;

    public WorkspaceTabCoordinator(
        IWorkspaceTabHost host,
        Func<WorkspaceScope?>? workspaceScopeProvider = null,
        IUiDispatcher? uiDispatcher = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _workspaceScopeProvider = workspaceScopeProvider;
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
    }

    public bool IsInitialized => _initialized;

    public bool IsSuppressingFeedback => Volatile.Read(ref _uiSyncDepth) > 0;

    public WorkspaceTabScene3DState? ActiveScene3DTabState
    {
        get => _activeScene3DTabState;
        set => _activeScene3DTabState = value;
    }

    public WorkspaceTabScope? ActiveTabScope => _workspaceScopeProvider?.Invoke()?.ActiveTabScope;

    public void Initialize()
    {
        if (_initialized || _disposed)
        {
            return;
        }

        _initialized = true;
        _savedForTeardown = false;

        var viewModel = _host.ViewModel;
        var projectKey = _host.GetCurrentProductivityProjectKey();
        viewModel.WorkspaceTabs.LoadForProject(projectKey, raiseActivatedEvent: false);
        _userInteractedDuringProjectLoad = false;
        _hasPendingPersistedRestore = viewModel.WorkspaceTabs.ActiveTab?.HasContent == true;

        viewModel.WorkspaceTabs.BeforeActiveTabDeactivating += OnBeforeWorkspaceTabDeactivating;
        viewModel.WorkspaceTabs.ActiveTabChanged += OnWorkspaceTabActivated;
        viewModel.WorkspaceTabs.TabsStateChanged += OnWorkspaceTabsStateChanged;

        _baseSessionRestoreHandler = viewModel.SessionRecovery.RestoreWorkspaceHandlerAsync;
        viewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = RestoreWorkspaceSessionAndTabsAsync;

        SynchronizeWorkspaceTabScopes();
        SyncWorkspaceTabsCheckpoint();
    }

    public void SnapshotAndSaveIfReady()
    {
        var viewModel = _host.ViewModel;
        if (!_initialized || _savedForTeardown || _hasPendingPersistedRestore)
        {
            viewModel.WorkspaceTabs.FlushPendingSave();
            return;
        }

        var activeTab = viewModel.WorkspaceTabs.ActiveTab;
        if (activeTab != null)
        {
            SnapshotLightweightContextToTab(activeTab);
            CaptureTabScopeSnapshot(activeTab);
        }

        if (viewModel.WorkspaceTabs.TabCount > 1
            || viewModel.WorkspaceTabs.PinnedTabCount > 0
            || activeTab?.HasContent == true)
        {
            viewModel.WorkspaceTabs.SaveToStore();
        }
        else
        {
            viewModel.WorkspaceTabs.FlushPendingSave();
        }
    }

    public void Teardown()
    {
        var viewModel = _host.ViewModel;
        if (!_initialized)
        {
            viewModel.WorkspaceTabs.FlushPendingSave();
            return;
        }

        SnapshotAndSaveIfReady();
        viewModel.WorkspaceTabs.FlushPendingSave();
        viewModel.SessionRecoveryService.FlushPendingCheckpoint();

        _savedForTeardown = true;
        _initialized = false;
        _hasPendingPersistedRestore = false;
        _activeScene3DTabState = null;
        Interlocked.Increment(ref _activationVersion);

        viewModel.WorkspaceTabs.BeforeActiveTabDeactivating -= OnBeforeWorkspaceTabDeactivating;
        viewModel.WorkspaceTabs.ActiveTabChanged -= OnWorkspaceTabActivated;
        viewModel.WorkspaceTabs.TabsStateChanged -= OnWorkspaceTabsStateChanged;

        if (_baseSessionRestoreHandler != null)
        {
            viewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = _baseSessionRestoreHandler;
            _baseSessionRestoreHandler = null;
        }

        ActiveTabScope?.ClearPreview();
        _tabSnapshots.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Teardown();
        _disposed = true;
    }

    public void ResetFormPreservingWorkspaceTabs()
    {
        SnapshotAndSaveIfReady();
        Interlocked.Increment(ref _activationVersion);
        Interlocked.Increment(ref _uiSyncDepth);
        try
        {
            _host.ResetFormCore();
        }
        finally
        {
            Interlocked.Decrement(ref _uiSyncDepth);
        }
    }

    public void PrepareForLoadedProject()
    {
        if (!_initialized || _host.IsClosingOrClosed)
        {
            return;
        }

        Interlocked.Increment(ref _activationVersion);
        _activeScene3DTabState = null;
        _tabSnapshots.Clear();

        var viewModel = _host.ViewModel;
        var projectKey = _host.GetCurrentProductivityProjectKey();
        Interlocked.Increment(ref _uiSyncDepth);
        try
        {
            viewModel.WorkspaceTabs.LoadForProject(projectKey, raiseActivatedEvent: false);
            _userInteractedDuringProjectLoad = false;

            var activeTab = viewModel.WorkspaceTabs.ActiveTab;
            _hasPendingPersistedRestore = activeTab?.HasContent == true;

            if (activeTab != null && activeTab.HasContent)
            {
                var desiredLeft = activeTab.HasScene3D || activeTab.HasSceneHierarchyNode
                    ? (int)WorkspaceLeftTab.SceneHierarchy
                    : (int)activeTab.ActiveLeftTab;
                if (desiredLeft is >= 0 and <= 2)
                {
                    _host.SetSelectedLeftTabIndex(desiredLeft);
                }

                var desiredRight = activeTab.HasScene3D
                    ? (int)WorkspaceRightTab.Preview
                    : (int)activeTab.ActiveRightTab;
                if (desiredRight is >= 0 and <= 3)
                {
                    _host.SetSelectedRightTabIndex(desiredRight);
                }
            }

            SynchronizeWorkspaceTabScopes();
        }
        finally
        {
            Interlocked.Decrement(ref _uiSyncDepth);
        }

        SyncWorkspaceTabsCheckpoint();
    }

    public void ScheduleRestorePersistedActiveTabAfterProjectLoad()
    {
        if (!_initialized
            || _host.IsClosingOrClosed
            || _host.IsReturningToProjectManager
            || !_hasPendingPersistedRestore
            || _userInteractedDuringProjectLoad)
        {
            return;
        }

        _uiDispatcher.Post(
            () => _ = RestorePersistedActiveTabAfterProjectLoadAsync(),
            UiDispatchPriority.Background);
    }

    public bool HandleTunnelTabCycleShortcut(string? gesture)
    {
        if (_host.IsClosingOrClosed || string.IsNullOrEmpty(gesture))
        {
            return false;
        }

        var viewModel = _host.ViewModel;
        var action = viewModel.KeyboardShortcuts.ResolvePrimaryActionForGesture(gesture);
        if (string.Equals(action, KeyboardShortcutActions.NextWorkspaceTab, StringComparison.OrdinalIgnoreCase)
            && viewModel.ActivateNextWorkspaceTabCommand.CanExecute())
        {
            viewModel.ActivateNextWorkspaceTabCommand.Execute();
            return true;
        }

        if (string.Equals(action, KeyboardShortcutActions.PreviousWorkspaceTab, StringComparison.OrdinalIgnoreCase)
            && viewModel.ActivatePreviousWorkspaceTabCommand.CanExecute())
        {
            viewModel.ActivatePreviousWorkspaceTabCommand.Execute();
            return true;
        }

        return false;
    }

    public void HandleLeftTabSelectionChanged(int selectedIndex)
    {
        if (_host.IsClosingOrClosed || IsSuppressingFeedback || selectedIndex is < 0 or > 2)
        {
            return;
        }

        if (_host.ViewModel.WorkspaceTabs.ActiveTab is { } activeTab)
        {
            activeTab.ActiveLeftTab = (WorkspaceLeftTab)selectedIndex;
            if (TryGetTabScope(activeTab.TabId) is { IsDisposed: false } tabScope)
            {
                tabScope.InspectorState.ActiveLeftTab = activeTab.ActiveLeftTab;
            }
        }
    }

    public void HandleRightTabSelectionChanged(int selectedIndex)
    {
        if (_host.IsClosingOrClosed || IsSuppressingFeedback || selectedIndex is < 0 or > 3)
        {
            return;
        }

        if (_host.ViewModel.WorkspaceTabs.ActiveTab is { } activeTab)
        {
            activeTab.ActiveRightTab = (WorkspaceRightTab)selectedIndex;
            if (TryGetTabScope(activeTab.TabId) is { IsDisposed: false } tabScope)
            {
                tabScope.InspectorState.ActiveRightTab = activeTab.ActiveRightTab;
            }
        }
    }

    public void OnAssetSelected(AssetItem? assetItem)
    {
        if (_host.IsClosingOrClosed || IsSuppressingFeedback || _host.IsNavigatingHistory || assetItem == null)
        {
            return;
        }

        _userInteractedDuringProjectLoad = true;
        _hasPendingPersistedRestore = false;

        var entry = CreateHistoryEntryFromAssetItem(assetItem);
        if (entry == null)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        viewModel.WorkspaceTabs.RecordNavigationOnActiveTab(entry);
        viewModel.SyncPreviewSessionNavigationFromActiveTab();

        if (viewModel.WorkspaceTabs.ActiveTab is { } activeTab
            && EnsureTabScope(activeTab, activate: true) is { IsDisposed: false } tabScope)
        {
            tabScope.SelectedAssetUniqueId = string.IsNullOrWhiteSpace(entry.AssetUniqueId) ? null : entry.AssetUniqueId;
            tabScope.SelectedAssetPathId = entry.PathId;
        }
    }

    public void OnScene3DOpened(WorkspaceTabScene3DState? sceneState, string title)
    {
        if (_host.IsClosingOrClosed || IsSuppressingFeedback || sceneState == null)
        {
            return;
        }

        _userInteractedDuringProjectLoad = true;
        _hasPendingPersistedRestore = false;

        var subtitle = sceneState.EntireScene ? "Scene 3D" : "Subtree 3D";
        var viewModel = _host.ViewModel;
        viewModel.WorkspaceTabs.ApplyScene3DContext(sceneState, title, subtitle, persist: true);
        viewModel.SyncPreviewSessionNavigationFromActiveTab();

        if (viewModel.WorkspaceTabs.ActiveTab is { } activeTab
            && EnsureTabScope(activeTab, activate: true) is { IsDisposed: false } tabScope)
        {
            SyncCameraStateToTabScope(tabScope, sceneState);
        }
    }

    public void OnSceneHierarchyNodeSelected(GameObjectNode? node)
    {
        if (_host.IsClosingOrClosed || IsSuppressingFeedback || node == null || node.IsPlaceholder)
        {
            return;
        }

        _userInteractedDuringProjectLoad = true;
        _hasPendingPersistedRestore = false;

        var info = ExtractSceneHierarchyNodeDescriptor(node);
        var viewModel = _host.ViewModel;
        viewModel.WorkspaceTabs.ApplySceneHierarchyNodeContext(
            info.NodeName,
            info.PathId,
            info.SerializedFileName,
            info.SceneName,
            info.ViewMode,
            persist: true);
        viewModel.SyncPreviewSessionNavigationFromActiveTab();
    }

    public void OpenSelectedAssetInNewTab()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var viewModel = _host.ViewModel;

        if (!_host.HasExplicitAssetContextItem && _host.GetSelectedLeftTabIndex() == 0)
        {
            if (viewModel.SceneHierarchy.IsScenesMode
                && _host.GetSelectedSceneTreeNode() is { IsPlaceholder: false } selectedNode)
            {
                var openIn3D = selectedNode.IsLazySceneRoot || (selectedNode.Parent == null && selectedNode.GameObject == null);
                OpenSelectedSceneInNewTab(selectedNode, openIn3D);
                return;
            }

            if (viewModel.SceneHierarchy.IsContainersMode
                && _host.GetSelectedContainerTreeNode() is { IsAssetLeaf: true } containerNode)
            {
                var containerItem = _host.ResolveAssetItemForContainerNode(containerNode);
                if (containerItem != null)
                {
                    var containerContext = BuildLightweightTabContext(containerItem);
                    var containerTab = viewModel.WorkspaceTabs.OpenNewTab(containerContext);
                    _host.ReportStatus(viewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", containerTab.DisplayTitle));
                    return;
                }
            }
        }

        var targetItem = _host.GetNewTabTargetAssetItem();
        if (targetItem == null)
        {
            var created = viewModel.WorkspaceTabs.OpenNewTab();
            _host.ReportStatus(viewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", created.DisplayTitle));
            return;
        }

        var context = BuildLightweightTabContext(targetItem);
        var tab = viewModel.WorkspaceTabs.OpenNewTab(context);
        _host.ReportStatus(viewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", tab.DisplayTitle));
    }

    public void OpenSelectedSceneInNewTab(GameObjectNode? node = null, bool openIn3D = true)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        var targetNode = node
            ?? _host.GetSelectedSceneTreeNode()
            ?? viewModel.SceneHierarchy.SelectedNode;
        while (targetNode != null && targetNode.IsPlaceholder)
        {
            targetNode = targetNode.Parent;
        }

        if (targetNode == null)
        {
            var created = viewModel.WorkspaceTabs.OpenNewTab();
            _host.ReportStatus(viewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", created.DisplayTitle));
            return;
        }

        WorkspaceTabContext context;
        if (openIn3D)
        {
            var entireScene = targetNode.IsLazySceneRoot || targetNode.Parent == null;
            context = BuildLightweightScene3DTabContext(targetNode, entireScene);
        }
        else
        {
            context = BuildLightweightSceneHierarchyTabContext(targetNode);
        }

        var tab = viewModel.WorkspaceTabs.OpenNewTab(context);
        _host.ReportStatus(viewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", tab.DisplayTitle));
    }

    public async Task NavigateBackAsync()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        if (!viewModel.WorkspaceTabs.TryNavigateBackOnActiveTab(out var tabEntry) || tabEntry == null)
        {
            await _host.NavigateBackFallbackAsync();
            return;
        }

        await NavigateToTabHistoryEntryAsync(tabEntry);
    }

    public async Task NavigateForwardAsync()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        if (!viewModel.WorkspaceTabs.TryNavigateForwardOnActiveTab(out var tabEntry) || tabEntry == null)
        {
            await _host.NavigateForwardFallbackAsync();
            return;
        }

        await NavigateToTabHistoryEntryAsync(tabEntry);
    }

    public WorkspaceTabScene3DState BuildActiveScene3DTabState(
        string title,
        LazySceneDescriptor? descriptor,
        GameObjectNode? previewTargetNode,
        string? sceneCacheKey,
        bool entireScene,
        IReadOnlyList<SerializedFile> loadedFilesSnapshot,
        WorkspaceTabScene3DState? restoreSceneState)
    {
        var state = restoreSceneState != null
            ? restoreSceneState.Clone()
            : new WorkspaceTabScene3DState();

        state.SceneTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (descriptor?.Name ?? state.SceneTitle);

        var serializedFileName = descriptor?.SerializedFileName
            ?? previewTargetNode?.CachedSerializedFileName
            ?? previewTargetNode?.GameObject?.assetsFile?.fileName
            ?? (loadedFilesSnapshot.Count == 1 ? loadedFilesSnapshot[0].fileName : null);
        if (!string.IsNullOrWhiteSpace(serializedFileName))
        {
            state.SceneSerializedFileName = serializedFileName;
        }

        var sourcePath = !string.IsNullOrWhiteSpace(descriptor?.OriginalPath)
            ? descriptor!.OriginalPath
            : (!string.IsNullOrWhiteSpace(descriptor?.ScenePath)
                ? descriptor!.ScenePath
                : (loadedFilesSnapshot.Count == 1 ? loadedFilesSnapshot[0].originalPath : null));
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            state.SceneSourcePath = sourcePath;
        }

        if (!string.IsNullOrWhiteSpace(sceneCacheKey))
        {
            state.SceneCacheKey = sceneCacheKey;
        }

        if (previewTargetNode != null)
        {
            state.TargetNodeName = previewTargetNode.Name ?? string.Empty;
            if (!entireScene)
            {
                var pathId = previewTargetNode.GameObject?.m_PathID ?? previewTargetNode.CachedGameObjectPathId;
                if (pathId != 0)
                {
                    state.TargetNodePathId = pathId;
                }
            }
            else
            {
                state.TargetNodePathId = 0;
            }
        }

        state.EntireScene = entireScene;

        if (restoreSceneState == null)
        {
            _host.ViewModel.CaptureScene3DViewSettingsToState(state);
        }

        return state.Normalize();
    }

    public WorkspaceTabScene3DState CaptureCurrentScene3DState(WorkspaceTabScene3DState baseState)
    {
        ArgumentNullException.ThrowIfNull(baseState);

        var captured = baseState.Clone();
        var viewModel = _host.ViewModel;

        if (viewModel.Scene3DPreview.IsSceneModeActive
            && !viewModel.Scene3DPreview.IsLoading
            && _host.TryCaptureScene3DCameraPose(out var pose))
        {
            captured.HasCameraPose = true;
            captured.CameraPosX = pose.Position.X;
            captured.CameraPosY = pose.Position.Y;
            captured.CameraPosZ = pose.Position.Z;
            captured.CameraYaw = pose.Yaw;
            captured.CameraPitch = pose.Pitch;
        }

        if (viewModel.Scene3DPreview.IsSceneModeActive)
        {
            viewModel.CaptureScene3DViewSettingsToState(captured);
        }

        return captured.Normalize();
    }

    public void ApplyRestoredScene3DCameraPoseAndWalkMode(WorkspaceTabScene3DState restoreSceneState)
    {
        ArgumentNullException.ThrowIfNull(restoreSceneState);

        var scene3D = _host.ViewModel.Scene3DPreview;
        scene3D.CameraMoveSpeed = restoreSceneState.CameraMoveSpeed;

        if (restoreSceneState.HasCameraPose)
        {
            var pose = new WorkspaceTabCameraPose(
                new global::System.Numerics.Vector3(restoreSceneState.CameraPosX, restoreSceneState.CameraPosY, restoreSceneState.CameraPosZ),
                restoreSceneState.CameraYaw,
                restoreSceneState.CameraPitch);
            _host.TryRestoreScene3DCameraPose(pose);
        }

        scene3D.IsThirdPersonWalkCamera = restoreSceneState.IsThirdPersonWalkCamera;
        scene3D.IsWalkModeEnabled = restoreSceneState.IsWalkModeEnabled;

        if (restoreSceneState.IsWalkModeEnabled && restoreSceneState.HasCameraPose)
        {
            var pose = new WorkspaceTabCameraPose(
                new global::System.Numerics.Vector3(restoreSceneState.CameraPosX, restoreSceneState.CameraPosY, restoreSceneState.CameraPosZ),
                restoreSceneState.CameraYaw,
                restoreSceneState.CameraPitch);
            _host.TryRestoreScene3DCameraPose(pose);
        }

        _host.SyncScene3DSettingsFromViewModel();
    }

    public void SyncActiveScene3DTabStateAfterLoad(WorkspaceTabScene3DState baseState, string title, bool persist)
    {
        var captured = CaptureCurrentScene3DState(baseState);
        _activeScene3DTabState = captured;

        var viewModel = _host.ViewModel;
        if (viewModel.WorkspaceTabs.ActiveTab is { } activeTab && activeTab.HasScene3D)
        {
            activeTab.ApplyScene3DContext(captured, title, captured.EntireScene ? "Scene 3D" : "Subtree 3D");
            if (EnsureTabScope(activeTab, activate: true) is { IsDisposed: false } tabScope)
            {
                SyncCameraStateToTabScope(tabScope, captured);
            }

            if (persist)
            {
                viewModel.WorkspaceTabs.ScheduleSaveToStore();
                SyncWorkspaceTabsCheckpoint();
            }
        }
    }

    public WorkspaceTabStateSnapshot? TryGetTabSnapshot(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return null;
        }

        return _tabSnapshots.TryGetValue(tabId.Trim(), out var snapshot) ? snapshot : null;
    }

    public WorkspaceTabScope? EnsureTabScope(WorkspaceTabItemViewModel tab, bool activate)
    {
        ArgumentNullException.ThrowIfNull(tab);

        var scope = _workspaceScopeProvider?.Invoke();
        if (scope == null || scope.IsDisposed)
        {
            return null;
        }

        var existing = scope.GetTabScope(tab.TabId);
        if (existing != null && !existing.IsDisposed)
        {
            if (activate)
            {
                scope.ActivateTabScope(tab.TabId);
            }

            return existing;
        }

        return scope.CreateTabScope(tab.TabId, tab.ToContext(), activate);
    }

    private WorkspaceTabScope? TryGetTabScope(string tabId)
    {
        var scope = _workspaceScopeProvider?.Invoke();
        if (scope == null || scope.IsDisposed)
        {
            return null;
        }

        return scope.GetTabScope(tabId);
    }

    private void SynchronizeWorkspaceTabScopes()
    {
        var tabsVm = _host.ViewModel.WorkspaceTabs;
        var openTabIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < tabsVm.Tabs.Count; i++)
        {
            openTabIds.Add(tabsVm.Tabs[i].TabId);
        }

        if (_tabSnapshots.Count > 0)
        {
            List<string>? staleSnapshots = null;
            foreach (var key in _tabSnapshots.Keys)
            {
                if (!openTabIds.Contains(key))
                {
                    staleSnapshots ??= new List<string>();
                    staleSnapshots.Add(key);
                }
            }

            if (staleSnapshots != null)
            {
                for (var i = 0; i < staleSnapshots.Count; i++)
                {
                    _tabSnapshots.Remove(staleSnapshots[i]);
                }
            }
        }

        var scope = _workspaceScopeProvider?.Invoke();
        if (scope == null || scope.IsDisposed)
        {
            return;
        }

        var existingScopes = scope.OpenTabScopes;
        foreach (var tabScope in existingScopes)
        {
            if (!openTabIds.Contains(tabScope.TabId))
            {
                scope.CloseTabScope(tabScope.TabId);
            }
        }

        var activeTab = tabsVm.ActiveTab;
        for (var i = 0; i < tabsVm.Tabs.Count; i++)
        {
            var tab = tabsVm.Tabs[i];
            if (scope.GetTabScope(tab.TabId) is not { IsDisposed: false })
            {
                scope.CreateTabScope(tab.TabId, tab.ToContext(), activate: ReferenceEquals(tab, activeTab));
            }
        }

        if (activeTab != null)
        {
            scope.ActivateTabScope(activeTab.TabId);
        }
    }

    private async Task RestorePersistedActiveTabAfterProjectLoadAsync()
    {
        if (!_initialized
            || _host.IsClosingOrClosed
            || _host.IsReturningToProjectManager
            || !_hasPendingPersistedRestore
            || _userInteractedDuringProjectLoad)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        var activeTab = viewModel.WorkspaceTabs.ActiveTab;
        if (activeTab == null || !activeTab.HasContent)
        {
            _hasPendingPersistedRestore = false;
            return;
        }

        var assetsManager = _host.AssetsManager;
        if (activeTab.HasAsset
            && assetsManager.ProjectIndex.Count == 0
            && _host.EagerExportableAssets.Count == 0)
        {
            return;
        }

        if ((activeTab.HasScene3D || activeTab.HasSceneHierarchyNode)
            && assetsManager.ProjectIndex.Count == 0
            && assetsManager.assetsFileList.Count == 0
            && viewModel.SceneHierarchy.Nodes.Count == 0
            && _host.FallbackSceneTreeNodes.Count == 0)
        {
            return;
        }

        _hasPendingPersistedRestore = false;
        var activationVersion = Interlocked.Increment(ref _activationVersion);
        _isAutoRestoringPersistedProjectTab = true;
        try
        {
            await ApplyWorkspaceTabContextAsync(activeTab, activationVersion);
        }
        finally
        {
            _isAutoRestoringPersistedProjectTab = false;
        }
    }

    private void OnBeforeWorkspaceTabDeactivating(WorkspaceTabItemViewModel outgoingTab)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        if (!IsSuppressingFeedback)
        {
            SnapshotLightweightContextToTab(outgoingTab);
            CaptureTabScopeSnapshot(outgoingTab);
            _host.ViewModel.WorkspaceTabs.ScheduleSaveToStore();
        }

        var previewSession = _host.ViewModel.PreviewSession;
        _host.CancelPendingPreview();
        _host.CancelPendingScene3DPreview();
        previewSession.DumpCoordinator.CancelCurrent();
        previewSession.ReferencesCoordinator.CancelCurrent();
        previewSession.ScriptCoordinator.CancelCurrent();
        _host.SuspendPreviewForHiddenTab();

        if (TryGetTabScope(outgoingTab.TabId) is { IsDisposed: false } outgoingScope)
        {
            outgoingScope.ClearPreview();
        }
    }

    private void OnWorkspaceTabActivated(WorkspaceTabSwitchEventArgs e)
    {
        if (_host.IsClosingOrClosed || e.CurrentTab == null || IsSuppressingFeedback)
        {
            return;
        }

        if (!_isAutoRestoringPersistedProjectTab)
        {
            _userInteractedDuringProjectLoad = true;
            _hasPendingPersistedRestore = false;
        }

        SynchronizeWorkspaceTabScopes();
        var activationVersion = Interlocked.Increment(ref _activationVersion);
        _ = ApplyWorkspaceTabContextAsync(e.CurrentTab, activationVersion);
    }

    private void OnWorkspaceTabsStateChanged()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        SynchronizeWorkspaceTabScopes();
        SyncWorkspaceTabsCheckpoint();
    }

    private async Task NavigateToTabHistoryEntryAsync(WorkspaceTabHistoryEntry tabEntry)
    {
        var viewModel = _host.ViewModel;
        viewModel.SyncPreviewSessionNavigationFromActiveTab();
        var navEntry = MainWindowViewModel.ToAssetNavigationEntry(tabEntry);
        if (navEntry == null)
        {
            return;
        }

        _host.IsNavigatingHistory = true;
        try
        {
            await _host.NavigateToReferencedAssetAsync(navEntry.ToReferenceItem(), recordHistory: false);
        }
        finally
        {
            _host.IsNavigatingHistory = false;
        }
    }

    private async Task RestoreWorkspaceSessionAndTabsAsync(SessionRestorePlan plan)
    {
        var viewModel = _host.ViewModel;
        var pendingSnapshot = viewModel.SessionRecovery.PendingState?.Clone();
        if (_baseSessionRestoreHandler != null)
        {
            await _baseSessionRestoreHandler(plan);
        }

        if (_host.IsClosingOrClosed || pendingSnapshot == null)
        {
            return;
        }

        if (pendingSnapshot.OpenTabs is { Count: > 0 })
        {
            viewModel.RestoreWorkspaceTabsFromRecoveryState(pendingSnapshot, persist: true);
        }
        else if (!string.IsNullOrWhiteSpace(plan.ProjectKey))
        {
            viewModel.WorkspaceTabs.LoadForProject(plan.ProjectKey, raiseActivatedEvent: true);
        }

        SynchronizeWorkspaceTabScopes();
    }

    private async Task ApplyWorkspaceTabContextAsync(WorkspaceTabItemViewModel tab, long activationVersion)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        WorkspaceTabScene3DState? pendingScene3DToRestore = null;
        GameObjectNode? resolvedScene3DNode = null;
        var tabScope = EnsureTabScope(tab, activate: true);
        var savedSnapshot = TryGetTabSnapshot(tab.TabId);

        Interlocked.Increment(ref _uiSyncDepth);
        try
        {
            ApplyTabPanelIndices(tab);

            var needsFilterRefresh = RestoreInspectorFilterAndSortState(tab, tabScope, savedSnapshot);
            if (needsFilterRefresh)
            {
                await _host.FilterAssetListAsync(CancellationToken.None);
            }

            if (IsActivationSuperseded(activationVersion))
            {
                return;
            }

            if (savedSnapshot != null)
            {
                RestoreAnimationPreferencesFromSnapshot(savedSnapshot.AnimationState);
                RestoreExpandedHierarchyNodes(savedSnapshot.ExpandedHierarchyNodeIds);
                _host.RestoreScrollOffsets(new WorkspaceTabScrollOffsets(
                    savedSnapshot.AssetListScrollOffset,
                    savedSnapshot.SceneTreeScrollOffset,
                    savedSnapshot.ContainerTreeScrollOffset));
            }

            viewModel.SyncPreviewSessionNavigationFromActiveTab();

            if (tab.ContentKind == WorkspaceTabContentKind.Scene3D && tab.Scene3DState is { HasIdentity: true } scene3DState)
            {
                resolvedScene3DNode = await ResolveGameObjectNodeForScene3DStateAsync(scene3DState, activationVersion);
                if (IsActivationSuperseded(activationVersion))
                {
                    return;
                }

                if (resolvedScene3DNode != null && viewModel.SceneHierarchy.VisibleNodes.Contains(resolvedScene3DNode))
                {
                    _host.SelectSceneTreeNode(resolvedScene3DNode, scrollIntoView: false);
                }

                if (resolvedScene3DNode == null
                    && _host.AssetsManager.assetsFileList.Count == 0
                    && string.IsNullOrWhiteSpace(scene3DState.SceneCacheKey))
                {
                    ClearTabScopePreview(tabScope);
                    _host.ClearPreview($"Scene '{tab.DisplayTitle}' is not currently loaded.");
                    return;
                }

                BeginTabScopePreview(tabScope, tab.DisplayTitle, scene3DState.SceneCacheKey, PreviewSurfaceKind.Mesh3D);
                pendingScene3DToRestore = scene3DState.Clone();
            }
            else if (tab.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode && tab.HasSceneHierarchyNode)
            {
                await ApplySceneHierarchyNodeTabAsync(tab, tabScope, activationVersion);
                return;
            }
            else if (tab.HasAsset)
            {
                await ApplyAssetTabAsync(tab, tabScope, activationVersion);
                return;
            }
            else
            {
                _host.SelectAssetItemInList(null, scrollIntoView: false);
                _host.SelectSceneTreeNode(null, scrollIntoView: false);
                ClearTabScopePreview(tabScope);
                _host.ClearPreview();
                return;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _uiSyncDepth);
        }

        if (pendingScene3DToRestore != null && !IsActivationSuperseded(activationVersion))
        {
            await _host.PreviewSceneHierarchyNodeIn3DAsync(
                selectedNode: resolvedScene3DNode,
                entireScene: pendingScene3DToRestore.EntireScene,
                restoreSceneState: pendingScene3DToRestore,
                skipWorkspaceTabUpdate: true);
        }
    }

    private void ApplyTabPanelIndices(WorkspaceTabItemViewModel tab)
    {
        var leftIndex = tab.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode
            ? (int)WorkspaceLeftTab.SceneHierarchy
            : (int)tab.ActiveLeftTab;
        if (leftIndex is >= 0 and <= 2)
        {
            _host.SetSelectedLeftTabIndex(leftIndex);
        }

        var rightIndex = tab.ContentKind == WorkspaceTabContentKind.Scene3D
            ? (int)WorkspaceRightTab.Preview
            : (int)tab.ActiveRightTab;
        if (rightIndex is >= 0 and <= 3)
        {
            _host.SetSelectedRightTabIndex(rightIndex);
        }
    }

    private bool RestoreInspectorFilterAndSortState(
        WorkspaceTabItemViewModel tab,
        WorkspaceTabScope? tabScope,
        WorkspaceTabStateSnapshot? savedSnapshot)
    {
        var viewModel = _host.ViewModel;
        var assetList = viewModel.AssetList;
        var needsFilterRefresh = false;

        if (savedSnapshot != null)
        {
            tabScope?.RestoreSnapshot(savedSnapshot);

            var savedTypes = savedSnapshot.InspectorState.SelectedClassTypes;
            var currentMatchesSavedTypes = savedTypes.Count == 0
                ? assetList.IsAllTypesSelected
                : (!assetList.IsAllTypesSelected
                    && assetList.SelectedClassTypes.Count == savedTypes.Count
                    && assetList.SelectedClassTypes.SetEquals(savedTypes));

            if (!currentMatchesSavedTypes)
            {
                _host.ApplyTypeFilterSelection(savedTypes);
                needsFilterRefresh = true;
            }

            if (!string.Equals(assetList.SortColumn, savedSnapshot.InspectorState.SortColumn, StringComparison.Ordinal)
                || assetList.SortDescending != savedSnapshot.InspectorState.SortDescending)
            {
                assetList.SortColumn = savedSnapshot.InspectorState.SortColumn;
                assetList.SortDescending = savedSnapshot.InspectorState.SortDescending;
                needsFilterRefresh = true;
            }

            viewModel.WorkspaceLayout.SyncFromExternalViewState(
                showPreviewInfoBar: savedSnapshot.InspectorState.IsPreviewInfoExpanded,
                persist: false);
        }

        var desiredSearch = tab.SearchQuery ?? string.Empty;
        var currentSearch = _host.GetCurrentSearchBoxText();
        if (!string.Equals(currentSearch, desiredSearch, StringComparison.Ordinal))
        {
            assetList.SearchText = desiredSearch;
            _host.SetSearchBoxText(desiredSearch, cancelDebounce: true);
            needsFilterRefresh = true;
        }

        return needsFilterRefresh;
    }

    private void RestoreAnimationPreferencesFromSnapshot(WorkspaceTabAnimationState animationState)
    {
        var meshPreview = _host.ViewModel.MeshPreview;
        meshPreview.IsLooping = animationState.IsLooping;
        if (double.IsFinite(animationState.PlaybackSpeed) && animationState.PlaybackSpeed > 0.0)
        {
            meshPreview.SetPlaybackSpeed(animationState.PlaybackSpeed);
        }
    }

    private async Task ApplySceneHierarchyNodeTabAsync(
        WorkspaceTabItemViewModel tab,
        WorkspaceTabScope? tabScope,
        long activationVersion)
    {
        var viewModel = _host.ViewModel;
        if (viewModel.Scene3DPreview.IsSceneModeActive || viewModel.Scene3DPreview.IsLoading)
        {
            _host.ClearScene3DAndLive2DPreviewState();
        }

        if (!string.IsNullOrWhiteSpace(tab.HierarchyViewMode)
            && Enum.TryParse<SceneHierarchyViewMode>(tab.HierarchyViewMode, ignoreCase: true, out var parsedMode))
        {
            viewModel.SceneHierarchy.SetActiveMode(parsedMode);
        }
        else
        {
            viewModel.SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Scenes);
        }

        var resolvedHierarchyNode = await ResolveGameObjectNodeForHierarchyTabAsync(tab, activationVersion);
        if (IsActivationSuperseded(activationVersion))
        {
            return;
        }

        if (resolvedHierarchyNode == null)
        {
            ClearTabScopePreview(tabScope);
            _host.ClearPreview();
            return;
        }

        resolvedHierarchyNode.ExpandAncestors();
        _host.SelectSceneTreeNode(resolvedHierarchyNode, scrollIntoView: true);

        if (viewModel.Options.EnablePreview)
        {
            BeginTabScopePreview(
                tabScope,
                tab.HierarchyNodeName,
                $"{tab.HierarchySceneFileName}#{tab.HierarchyNodePathId.ToString(CultureInfo.InvariantCulture)}",
                PreviewSurfaceKind.Prefab);
            _host.InspectSceneHierarchyNode(resolvedHierarchyNode, updateWorkspaceTab: false);
        }
        else
        {
            ClearTabScopePreview(tabScope);
            _host.ClearPreview("Preview disabled");
        }
    }

    private async Task ApplyAssetTabAsync(
        WorkspaceTabItemViewModel tab,
        WorkspaceTabScope? tabScope,
        long activationVersion)
    {
        var viewModel = _host.ViewModel;
        if (viewModel.Scene3DPreview.IsSceneModeActive || viewModel.Scene3DPreview.IsLoading)
        {
            _host.ClearScene3DAndLive2DPreviewState();
        }

        var targetRef = BuildReferenceItemFromTab(tab);
        if (targetRef == null || !targetRef.IsNavigable)
        {
            ClearTabScopePreview(tabScope);
            _host.ClearPreview();
            return;
        }

        var resolvedItem = await _host.LocateAssetItemInAssetListAsync(targetRef);
        if (IsActivationSuperseded(activationVersion))
        {
            return;
        }

        if (resolvedItem == null)
        {
            ClearTabScopePreview(tabScope);
            _host.ClearPreview();
            return;
        }

        _host.SelectAssetItemInList(resolvedItem, scrollIntoView: true);

        var rightTabIndex = _host.GetSelectedRightTabIndex() ?? (int)tab.ActiveRightTab;
        switch (rightTabIndex)
        {
            case 1:
                await _host.UpdateDumpForSelectedAssetAsync();
                break;
            case 2:
                await _host.UpdateReferencesForActiveSelectionAsync();
                break;
            case 3:
                await _host.UpdateScriptForActiveSelectionAsync();
                break;
            default:
                BeginTabScopePreview(tabScope, tab.DisplayTitle, tab.AssetUniqueId, PreviewSurfaceKind.None);
                _host.ResumeGlPreviewAfterHiddenTab();
                _host.QueuePreviewAsset(resolvedItem, immediate: true);
                break;
        }
    }

    private void SnapshotLightweightContextToTab(WorkspaceTabItemViewModel tab)
    {
        var leftIndex = _host.GetSelectedLeftTabIndex();
        if (leftIndex is >= 0 and <= 2)
        {
            tab.ActiveLeftTab = (WorkspaceLeftTab)leftIndex.Value;
        }

        var rightIndex = _host.GetSelectedRightTabIndex();
        if (rightIndex is >= 0 and <= 3)
        {
            tab.ActiveRightTab = (WorkspaceRightTab)rightIndex.Value;
        }

        tab.SearchQuery = _host.GetCurrentSearchBoxText();

        var viewModel = _host.ViewModel;
        if ((viewModel.Scene3DPreview.IsSceneModeActive || viewModel.Scene3DPreview.IsLoading)
            && _activeScene3DTabState != null)
        {
            var captured = CaptureCurrentScene3DState(_activeScene3DTabState);
            var title = !string.IsNullOrWhiteSpace(captured.SceneTitle)
                ? captured.SceneTitle
                : (!string.IsNullOrWhiteSpace(viewModel.Scene3DPreview.SceneTitle)
                    ? viewModel.Scene3DPreview.SceneTitle
                    : tab.Title);
            var subtitle = captured.EntireScene ? "Scene 3D" : "Subtree 3D";
            tab.ApplyScene3DContext(captured, title, subtitle);
            return;
        }

        if (tab.HasScene3D && _hasPendingPersistedRestore)
        {
            return;
        }

        if (leftIndex == 0
            && _host.GetSelectedSceneTreeNode() is { IsPlaceholder: false } selectedNode
            && (viewModel.PreviewSession.IsGameObjectInspectorVisible
                || tab.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode
                || _host.GetSelectedAssetItem() == null))
        {
            var info = ExtractSceneHierarchyNodeDescriptor(selectedNode);
            tab.ApplySceneHierarchyNodeContext(
                info.NodeName,
                info.PathId,
                info.SerializedFileName,
                info.SceneName,
                info.ViewMode);
            return;
        }

        if (_host.GetSelectedAssetItem() is { } selectedAsset)
        {
            var uniqueId = WorkspaceCoordinator.ResolveCanonicalAssetUniqueId(selectedAsset);
            var sourceFile = WorkspaceCoordinator.ResolveAssetSourceFileName(selectedAsset);
            var typeName = !string.IsNullOrWhiteSpace(selectedAsset.DisplayType)
                ? selectedAsset.DisplayType
                : AssetItem.GetCachedTypeString(selectedAsset.Type);

            tab.ApplyAssetIdentity(
                assetUniqueId: uniqueId,
                pathId: selectedAsset.PathID,
                title: selectedAsset.Name ?? string.Empty,
                assetType: typeName,
                assetTypeId: (int)selectedAsset.Type,
                serializedFileName: sourceFile);
        }
    }

    private void CaptureTabScopeSnapshot(WorkspaceTabItemViewModel tab)
    {
        var viewModel = _host.ViewModel;
        var assetList = viewModel.AssetList;
        var meshPreview = viewModel.MeshPreview;
        var scrollOffsets = _host.CaptureScrollOffsets();
        var dockedEditor = _host.CaptureDockedEditorMetadata();
        var expandedIds = CollectExpandedHierarchyNodeIds();

        var inspectorState = new WorkspaceTabInspectorState
        {
            ActiveLeftTab = tab.ActiveLeftTab,
            ActiveRightTab = tab.ActiveRightTab,
            SearchQuery = tab.SearchQuery,
            SortColumn = assetList.SortColumn,
            SortDescending = assetList.SortDescending,
            IsPreviewInfoExpanded = viewModel.WorkspaceLayout.ShowPreviewInfoBar
        };

        if (!assetList.IsAllTypesSelected)
        {
            foreach (var classType in assetList.SelectedClassTypes)
            {
                inspectorState.SelectedClassTypes.Add(classType);
            }
        }

        var cameraState = new WorkspaceTabCameraState();
        if (tab.Scene3DState is { HasIdentity: true } scene3D)
        {
            PopulateCameraState(cameraState, scene3D);
        }

        var animationState = new WorkspaceTabAnimationState
        {
            ActiveClipUniqueId = ResolveActiveClipIdentifier(meshPreview),
            CurrentTimeSeconds = meshPreview.CurrentTimeSeconds,
            PlaybackSpeed = meshPreview.PlaybackSpeed,
            IsPlaying = meshPreview.IsPlaying,
            IsLooping = meshPreview.IsLooping
        };

        for (var i = 0; i < meshPreview.BlendShapes.Count; i++)
        {
            var channel = meshPreview.BlendShapes[i];
            if (Math.Abs(channel.Weight - channel.DefaultWeight) > 1e-4 && !string.IsNullOrEmpty(channel.ChannelName))
            {
                animationState.BlendShapeWeights[channel.ChannelName] = (float)channel.Weight;
            }
        }

        var selectedAssetUniqueId = string.IsNullOrWhiteSpace(tab.AssetUniqueId) ? null : tab.AssetUniqueId;
        var tabScope = EnsureTabScope(tab, activate: false);
        if (tabScope != null && !tabScope.IsDisposed)
        {
            tabScope.SelectedAssetUniqueId = selectedAssetUniqueId;
            tabScope.SelectedAssetPathId = tab.PathId;
            tabScope.AssetListScrollOffset = scrollOffsets.AssetListOffset;
            tabScope.SceneTreeScrollOffset = scrollOffsets.SceneTreeOffset;
            tabScope.ContainerTreeScrollOffset = scrollOffsets.ContainerTreeOffset;

            tabScope.ExpandedHierarchyNodeIds.Clear();
            for (var i = 0; i < expandedIds.Count; i++)
            {
                tabScope.ExpandedHierarchyNodeIds.Add(expandedIds[i]);
            }

            tabScope.CameraState = cameraState;
            tabScope.AnimationState = animationState;
            tabScope.InspectorState = inspectorState;
            tabScope.ActiveDockedEditorKind = dockedEditor.Kind;
            tabScope.ActiveDockedEditorTargetId = dockedEditor.TargetId;
            tabScope.HasUnsavedDockedEditorChanges = dockedEditor.HasUnsavedChanges;

            _tabSnapshots[tab.TabId] = tabScope.CaptureSnapshot();
            return;
        }

        _tabSnapshots[tab.TabId] = new WorkspaceTabStateSnapshot(
            TabId: tab.TabId,
            SelectedAssetUniqueId: selectedAssetUniqueId,
            SelectedAssetPathId: tab.PathId,
            AssetListScrollOffset: scrollOffsets.AssetListOffset,
            SceneTreeScrollOffset: scrollOffsets.SceneTreeOffset,
            ContainerTreeScrollOffset: scrollOffsets.ContainerTreeOffset,
            ExpandedHierarchyNodeIds: expandedIds,
            CameraState: cameraState,
            AnimationState: animationState,
            InspectorState: inspectorState,
            ActiveDockedEditorKind: dockedEditor.Kind,
            ActiveDockedEditorTargetId: dockedEditor.TargetId,
            HasUnsavedDockedEditorChanges: dockedEditor.HasUnsavedChanges);
    }

    private List<string> CollectExpandedHierarchyNodeIds()
    {
        var roots = GetAllSceneRootNodesSnapshot();
        var expanded = new List<string>();
        if (roots.Count == 0)
        {
            return expanded;
        }

        var stack = new Stack<GameObjectNode>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0 && expanded.Count < MaxCapturedExpandedHierarchyNodes)
        {
            var current = stack.Pop();
            if (current.IsPlaceholder || !current.IsExpanded)
            {
                continue;
            }

            var key = BuildHierarchyNodeKey(current);
            if (!string.IsNullOrEmpty(key))
            {
                expanded.Add(key);
            }

            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                if (children[i].IsExpanded)
                {
                    stack.Push(children[i]);
                }
            }
        }

        return expanded;
    }

    private void RestoreExpandedHierarchyNodes(IReadOnlyList<string> expandedIds)
    {
        if (expandedIds == null || expandedIds.Count == 0)
        {
            return;
        }

        var roots = GetAllSceneRootNodesSnapshot();
        if (roots.Count == 0)
        {
            return;
        }

        var targetSet = new HashSet<string>(expandedIds, StringComparer.Ordinal);
        var stack = new Stack<GameObjectNode>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.IsPlaceholder)
            {
                continue;
            }

            if (current.IsLazySceneRoot && !current.IsSceneLoaded)
            {
                continue;
            }

            var key = BuildHierarchyNodeKey(current);
            if (!string.IsNullOrEmpty(key) && targetSet.Contains(key))
            {
                if (!current.IsExpanded)
                {
                    current.IsExpanded = true;
                }

                var children = current.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }
        }
    }

    private async Task<GameObjectNode?> ResolveGameObjectNodeForScene3DStateAsync(
        WorkspaceTabScene3DState state,
        long activationVersion)
    {
        var sceneRoot = FindMatchingSceneRootNode(
            state.SceneCacheKey,
            state.SceneSerializedFileName,
            state.SceneSourcePath,
            state.SceneTitle);

        var assetsManager = _host.AssetsManager;
        if (sceneRoot == null && assetsManager.LazyLoading)
        {
            var cacheFolder = _host.GetCurrentCacheFolderPath();
            var scanResultSnapshot = _host.CurrentScanResult;
            var projectRoot = !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot;
            var sqliteCache = _host.SqliteCache;

            var matchedDescriptor = await Task.Run(() =>
            {
                List<IndexedSceneRecord>? sqliteScenes = null;
                if (scanResultSnapshot != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
                {
                    var signature = sqliteCache.GetFolderSignature(scanResultSnapshot);
                    sqliteScenes = sqliteCache.GetIndexedScenes(cacheFolder, signature);
                }

                if (sqliteScenes is { Count: > 0 })
                {
                    var quickDescriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                        discoveredScenes: null,
                        sqliteIndexedScenes: sqliteScenes);
                    var quickMatch = FindMatchingLazySceneDescriptor(quickDescriptors, state);
                    if (quickMatch != null)
                    {
                        return quickMatch;
                    }
                }

                if (assetsManager.ProjectIndex.Count > 0 || assetsManager.assetsFileList.Count > 0)
                {
                    var discovered = ProjectLoadingService.DiscoverScenesAndExternals(assetsManager, projectRoot);
                    var fullDescriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                        discovered.Scenes,
                        sqliteScenes,
                        discovered.SceneFileStats,
                        discovered.CompanionStageFilesBySceneSf);
                    return FindMatchingLazySceneDescriptor(fullDescriptors, state);
                }

                return null;
            });

            if (IsActivationSuperseded(activationVersion))
            {
                return null;
            }

            if (matchedDescriptor != null)
            {
                sceneRoot = FindMatchingSceneRootNode(
                    SQLiteProjectIndexCache.BuildSceneCacheKey(matchedDescriptor),
                    matchedDescriptor.SerializedFileName,
                    matchedDescriptor.OriginalPath,
                    matchedDescriptor.Name);

                sceneRoot ??= new GameObjectNode
                {
                    Name = !string.IsNullOrWhiteSpace(matchedDescriptor.Name)
                        ? matchedDescriptor.Name
                        : matchedDescriptor.SerializedFileName,
                    LazyScene = matchedDescriptor,
                    IsLazySceneRoot = true
                };
            }
            else if (!string.IsNullOrWhiteSpace(state.SceneSerializedFileName)
                || !string.IsNullOrWhiteSpace(state.SceneSourcePath))
            {
                var syntheticDescriptor = new LazySceneDescriptor
                {
                    Name = !string.IsNullOrWhiteSpace(state.SceneTitle)
                        ? state.SceneTitle
                        : state.SceneSerializedFileName,
                    SerializedFileName = state.SceneSerializedFileName,
                    OriginalPath = state.SceneSourcePath,
                    ScenePath = state.SceneSourcePath
                };
                sceneRoot = new GameObjectNode
                {
                    Name = syntheticDescriptor.Name,
                    LazyScene = syntheticDescriptor,
                    IsLazySceneRoot = true
                };
            }
        }

        if (sceneRoot == null)
        {
            if (!state.EntireScene && (state.TargetNodePathId != 0 || !string.IsNullOrWhiteSpace(state.TargetNodeName)))
            {
                return FindDescendantGameObjectNode(GetAllSceneRootNodesSnapshot(), state.TargetNodePathId, state.TargetNodeName);
            }

            return null;
        }

        if (state.EntireScene || (state.TargetNodePathId == 0 && string.IsNullOrWhiteSpace(state.TargetNodeName)))
        {
            return sceneRoot;
        }

        if (sceneRoot.IsLazySceneRoot && !sceneRoot.IsSceneLoaded)
        {
            await _host.ExpandLazySceneNodeAsync(sceneRoot);
            if (IsActivationSuperseded(activationVersion))
            {
                return null;
            }
        }

        var targetDescendant = FindDescendantGameObjectNode(new[] { sceneRoot }, state.TargetNodePathId, state.TargetNodeName);
        return targetDescendant ?? sceneRoot;
    }

    private async Task<GameObjectNode?> ResolveGameObjectNodeForHierarchyTabAsync(
        WorkspaceTabItemViewModel tab,
        long activationVersion)
    {
        var sceneHierarchy = _host.ViewModel.SceneHierarchy;
        if (_host.AssetsManager.LazyLoading && sceneHierarchy.Nodes.Count == 0)
        {
            _host.RefreshLazySceneHierarchyNow(_host.LazyIndexingSessionId, forceFullScan: false);
            for (var attempt = 0; attempt < 20 && sceneHierarchy.Nodes.Count == 0; attempt++)
            {
                await Task.Delay(25);
                if (IsActivationSuperseded(activationVersion))
                {
                    return null;
                }
            }
        }

        var roots = GetAllSceneRootNodesSnapshot();
        if (roots.Count == 0)
        {
            return null;
        }

        var matchingSceneRoot = FindMatchingSceneRootNode(
            sceneCacheKey: null,
            serializedFileName: tab.HierarchySceneFileName,
            sourcePath: null,
            sceneTitle: tab.HierarchyNodeName);

        if (matchingSceneRoot != null)
        {
            if (tab.HierarchyNodePathId == 0
                && string.Equals(matchingSceneRoot.Name, tab.HierarchyNodeName, StringComparison.OrdinalIgnoreCase))
            {
                return matchingSceneRoot;
            }

            if (matchingSceneRoot.IsLazySceneRoot && !matchingSceneRoot.IsSceneLoaded && tab.HierarchyNodePathId != 0)
            {
                await _host.ExpandLazySceneNodeAsync(matchingSceneRoot);
                if (IsActivationSuperseded(activationVersion))
                {
                    return null;
                }
            }

            var exactInScene = FindDescendantGameObjectNode(
                new[] { matchingSceneRoot },
                tab.HierarchyNodePathId,
                tab.HierarchyNodeName);
            if (exactInScene != null)
            {
                return exactInScene;
            }

            if (tab.HierarchyNodePathId == 0)
            {
                return matchingSceneRoot;
            }
        }

        return FindDescendantGameObjectNode(roots, tab.HierarchyNodePathId, tab.HierarchyNodeName);
    }

    private List<GameObjectNode> GetAllSceneRootNodesSnapshot()
    {
        var sceneNodes = _host.ViewModel.SceneHierarchy.Nodes;
        if (sceneNodes.Count > 0)
        {
            var list = new List<GameObjectNode>(sceneNodes.Count);
            for (var i = 0; i < sceneNodes.Count; i++)
            {
                list.Add(sceneNodes[i]);
            }

            return list;
        }

        var fallback = _host.FallbackSceneTreeNodes;
        return fallback.Count > 0 ? new List<GameObjectNode>(fallback) : new List<GameObjectNode>();
    }

    private GameObjectNode? FindMatchingSceneRootNode(
        string? sceneCacheKey,
        string? serializedFileName,
        string? sourcePath,
        string? sceneTitle)
    {
        var roots = GetAllSceneRootNodesSnapshot();
        if (roots.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(sceneCacheKey))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (node.LazyScene != null
                    && string.Equals(
                        SQLiteProjectIndexCache.BuildSceneCacheKey(node.LazyScene),
                        sceneCacheKey,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(serializedFileName))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (string.Equals(node.LazyScene?.SerializedFileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.CachedSerializedFileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.GameObject?.assetsFile?.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (string.Equals(node.LazyScene?.OriginalPath, sourcePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.LazyScene?.ScenePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(sceneTitle))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (string.Equals(node.LazyScene?.Name, sceneTitle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.Name, sceneTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        return null;
    }

    public static LazySceneDescriptor? FindMatchingLazySceneDescriptor(
        IReadOnlyList<LazySceneDescriptor> descriptors,
        WorkspaceTabScene3DState state)
    {
        if (descriptors == null || descriptors.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(state.SceneCacheKey))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(
                    SQLiteProjectIndexCache.BuildSceneCacheKey(descriptors[i]),
                    state.SceneCacheKey,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SceneSerializedFileName))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(descriptors[i].SerializedFileName, state.SceneSerializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SceneSourcePath))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(descriptors[i].OriginalPath, state.SceneSourcePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(descriptors[i].ScenePath, state.SceneSourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SceneTitle))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(descriptors[i].Name, state.SceneTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        return null;
    }

    public static GameObjectNode? FindDescendantGameObjectNode(
        IReadOnlyList<GameObjectNode> roots,
        long targetPathId,
        string? targetName)
    {
        if (roots == null || roots.Count == 0)
        {
            return null;
        }

        GameObjectNode? nameFallback = null;
        var stack = new Stack<GameObjectNode>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.IsPlaceholder)
            {
                continue;
            }

            if (targetPathId != 0)
            {
                var nodePathId = current.GameObject?.m_PathID ?? current.CachedGameObjectPathId;
                if (nodePathId == targetPathId)
                {
                    return current;
                }
            }

            if (nameFallback == null
                && !string.IsNullOrWhiteSpace(targetName)
                && string.Equals(current.Name, targetName, StringComparison.OrdinalIgnoreCase))
            {
                nameFallback = current;
                if (targetPathId == 0)
                {
                    return current;
                }
            }

            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }

        return nameFallback;
    }

    public WorkspaceTabHierarchyNodeDescriptor ExtractSceneHierarchyNodeDescriptor(GameObjectNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        var sceneRoot = SceneGlbExportService.FindSceneRootNode(node);
        var pathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId;
        var serializedFileName = node.GameObject?.assetsFile?.fileName
            ?? node.CachedSerializedFileName
            ?? sceneRoot.LazyScene?.SerializedFileName
            ?? sceneRoot.CachedSerializedFileName
            ?? string.Empty;
        var sceneName = sceneRoot.LazyScene?.Name ?? sceneRoot.Name ?? string.Empty;
        var nodeName = !string.IsNullOrWhiteSpace(node.Name) ? node.Name : sceneName;
        return new WorkspaceTabHierarchyNodeDescriptor(
            nodeName,
            pathId,
            serializedFileName,
            sceneName,
            _host.ViewModel.SceneHierarchy.ActiveMode.ToString());
    }

    private WorkspaceTabContext BuildLightweightScene3DTabContext(GameObjectNode targetNode, bool entireScene)
    {
        var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
        var previewTarget = entireScene ? sceneRoot : targetNode;
        var descriptor = sceneRoot.LazyScene;
        var title = !string.IsNullOrWhiteSpace(previewTarget.Name)
            ? previewTarget.Name
            : (descriptor?.Name ?? string.Empty);
        var sceneCacheKey = descriptor != null ? SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor) : string.Empty;
        var state = new WorkspaceTabScene3DState
        {
            SceneTitle = title,
            SceneSerializedFileName = descriptor?.SerializedFileName
                ?? previewTarget.CachedSerializedFileName
                ?? previewTarget.GameObject?.assetsFile?.fileName
                ?? string.Empty,
            SceneSourcePath = !string.IsNullOrWhiteSpace(descriptor?.OriginalPath)
                ? descriptor!.OriginalPath
                : (descriptor?.ScenePath ?? string.Empty),
            SceneCacheKey = sceneCacheKey,
            TargetNodeName = previewTarget.Name ?? string.Empty,
            TargetNodePathId = !entireScene ? (previewTarget.GameObject?.m_PathID ?? previewTarget.CachedGameObjectPathId) : 0L,
            EntireScene = entireScene
        };
        _host.ViewModel.CaptureScene3DViewSettingsToState(state);

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.Scene3D,
            Title = title,
            Subtitle = entireScene ? "Scene 3D" : "Subtree 3D",
            Scene3DState = state,
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = _host.GetCurrentSearchBoxText()
        };
    }

    private WorkspaceTabContext BuildLightweightSceneHierarchyTabContext(GameObjectNode targetNode)
    {
        var info = ExtractSceneHierarchyNodeDescriptor(targetNode);
        var subtitle = !string.IsNullOrWhiteSpace(info.SceneName)
            && !string.Equals(info.SceneName, info.NodeName, StringComparison.OrdinalIgnoreCase)
            ? $"Scene Hierarchy • {info.SceneName}"
            : (!string.IsNullOrWhiteSpace(info.SerializedFileName)
                ? $"Scene Hierarchy • {info.SerializedFileName}"
                : "Scene Hierarchy");

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.SceneHierarchyNode,
            Title = info.NodeName,
            Subtitle = subtitle,
            HierarchyNodeName = info.NodeName,
            HierarchyNodePathId = info.PathId,
            HierarchySceneFileName = info.SerializedFileName,
            HierarchyViewMode = info.ViewMode,
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = _host.GetCurrentSearchBoxText()
        };
    }

    private WorkspaceTabContext BuildLightweightTabContext(AssetItem item)
    {
        var uniqueId = WorkspaceCoordinator.ResolveCanonicalAssetUniqueId(item);
        var sourceFile = WorkspaceCoordinator.ResolveAssetSourceFileName(item);
        var typeName = !string.IsNullOrWhiteSpace(item.DisplayType)
            ? item.DisplayType
            : AssetItem.GetCachedTypeString(item.Type);

        var leftIndex = _host.GetSelectedLeftTabIndex();
        var leftTab = leftIndex is >= 0 and <= 2
            ? (WorkspaceLeftTab)leftIndex.Value
            : _host.ViewModel.WorkspaceLayout.SelectedLeftTab;

        var rightIndex = _host.GetSelectedRightTabIndex();
        var rightTab = rightIndex is >= 0 and <= 3
            ? (WorkspaceRightTab)rightIndex.Value
            : WorkspaceRightTab.Preview;

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.Asset,
            Title = item.Name ?? string.Empty,
            Subtitle = WorkspaceTabItemViewModel.BuildSubtitle(typeName, sourceFile),
            AssetUniqueId = uniqueId,
            PathId = item.PathID,
            AssetType = typeName,
            AssetTypeId = (int)item.Type,
            SerializedFileName = sourceFile,
            ActiveLeftTab = leftTab,
            ActiveRightTab = rightTab,
            SearchQuery = _host.GetCurrentSearchBoxText()
        };
    }

    private void SyncWorkspaceTabsCheckpoint()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        _host.ViewModel.ScheduleSyncWorkspaceTabsToSessionRecovery();
    }

    private bool IsActivationSuperseded(long activationVersion)
        => _host.IsClosingOrClosed || activationVersion != Volatile.Read(ref _activationVersion);

    private static void BeginTabScopePreview(
        WorkspaceTabScope? tabScope,
        string previewIdentity,
        string? assetKey,
        PreviewSurfaceKind surfaceKind)
    {
        if (tabScope == null || tabScope.IsDisposed)
        {
            return;
        }

        tabScope.BeginPreview(previewIdentity, assetKey, surfaceKind);
    }

    private static void ClearTabScopePreview(WorkspaceTabScope? tabScope)
    {
        if (tabScope == null || tabScope.IsDisposed)
        {
            return;
        }

        tabScope.ClearPreview();
    }

    private static void SyncCameraStateToTabScope(WorkspaceTabScope tabScope, WorkspaceTabScene3DState sceneState)
    {
        PopulateCameraState(tabScope.CameraState, sceneState);
    }

    private static void PopulateCameraState(WorkspaceTabCameraState cameraState, WorkspaceTabScene3DState sceneState)
    {
        cameraState.Scene3DState = sceneState.Clone();
        cameraState.HasPose = sceneState.HasCameraPose;
        cameraState.PositionX = sceneState.CameraPosX;
        cameraState.PositionY = sceneState.CameraPosY;
        cameraState.PositionZ = sceneState.CameraPosZ;
        cameraState.Yaw = sceneState.CameraYaw;
        cameraState.Pitch = sceneState.CameraPitch;
        cameraState.MoveSpeed = sceneState.CameraMoveSpeed;
        cameraState.IsFreeCameraEnabled = sceneState.IsFreeCameraEnabled;
    }

    private static string? ResolveActiveClipIdentifier(MeshPreviewViewModel meshPreview)
    {
        var clip = meshPreview.SelectedAnimation?.AnimationClip;
        if (clip != null && clip.assetsFile != null)
        {
            return AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        }

        if (!string.IsNullOrWhiteSpace(meshPreview.ActiveClipName))
        {
            return meshPreview.ActiveClipName;
        }

        return null;
    }

    private static string BuildHierarchyNodeKey(GameObjectNode node)
    {
        if (node.LazyScene != null)
        {
            var cacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(node.LazyScene);
            if (!string.IsNullOrEmpty(cacheKey))
            {
                return "scene:" + cacheKey;
            }
        }

        var pathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId;
        var fileName = node.GameObject?.assetsFile?.fileName ?? node.CachedSerializedFileName ?? string.Empty;
        if (pathId != 0)
        {
            return $"{fileName}#{pathId.ToString(CultureInfo.InvariantCulture)}";
        }

        return string.IsNullOrWhiteSpace(node.Name) ? string.Empty : "node:" + node.Name;
    }

    public static WorkspaceTabHistoryEntry? CreateHistoryEntryFromAssetItem(AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var uniqueId = WorkspaceCoordinator.ResolveCanonicalAssetUniqueId(item);
        if (string.IsNullOrWhiteSpace(uniqueId) && item.PathID == 0)
        {
            return null;
        }

        var sourceFile = WorkspaceCoordinator.ResolveAssetSourceFileName(item);
        var typeName = !string.IsNullOrWhiteSpace(item.DisplayType)
            ? item.DisplayType
            : AssetItem.GetCachedTypeString(item.Type);

        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = uniqueId,
            Name = item.Name ?? string.Empty,
            TypeName = typeName,
            AssetTypeId = (int)item.Type,
            PathId = item.PathID,
            SerializedFileName = sourceFile
        };
    }

    public static AssetReferenceItem? BuildReferenceItemFromTab(WorkspaceTabItemViewModel tab)
    {
        ArgumentNullException.ThrowIfNull(tab);

        if (!tab.HasAsset)
        {
            return null;
        }

        var assetType = Enum.IsDefined(typeof(ClassIDType), tab.AssetTypeId)
            ? (ClassIDType)tab.AssetTypeId
            : ClassIDType.UnknownType;
        var typeName = !string.IsNullOrWhiteSpace(tab.AssetType)
            ? tab.AssetType
            : AssetItem.GetCachedTypeString(assetType);

        return new AssetReferenceItem
        {
            AssetUniqueId = tab.AssetUniqueId,
            Name = tab.Title,
            AssetType = assetType,
            TypeName = typeName,
            Relation = "WorkspaceTab",
            PathId = tab.PathId,
            SerializedFileName = tab.SerializedFileName,
            Direction = AssetReferenceDirection.References
        };
    }
}
