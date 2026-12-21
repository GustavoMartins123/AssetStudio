#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IWorkspaceTabHost
{
    private WorkspaceTabCoordinator? _workspaceTabCoordinator;
    private bool _workspaceTabsUiEventsAttached;

    private WorkspaceTabCoordinator WorkspaceTabsCoordinator =>
        _workspaceTabCoordinator ??= new WorkspaceTabCoordinator(
            this,
            workspaceScopeProvider: () => ActiveWorkspaceScope,
            uiDispatcher: CompositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance);

    private WorkspaceTabScene3DState? _activeScene3DTabState
    {
        get => WorkspaceTabsCoordinator.ActiveScene3DTabState;
        set => WorkspaceTabsCoordinator.ActiveScene3DTabState = value;
    }

    private bool IsSuppressingWorkspaceTabFeedback => WorkspaceTabsCoordinator.IsSuppressingFeedback;

    private void InitializeWorkspaceTabs()
    {
        if (WorkspaceTabsCoordinator.IsInitialized)
        {
            return;
        }

        WorkspaceTabsCoordinator.Initialize();
        if (!_workspaceTabsUiEventsAttached)
        {
            _workspaceTabsUiEventsAttached = true;
            if (LeftTabControl != null) LeftTabControl.SelectionChanged += OnWorkspaceTabsLeftTabChanged;
            if (RightTabControl != null) RightTabControl.SelectionChanged += OnWorkspaceTabsRightTabChanged;
            AddHandler(KeyDownEvent, OnWorkspaceTabsTunnelKeyDown, RoutingStrategies.Tunnel);
        }
    }

    private void SnapshotAndSaveWorkspaceTabsIfReady() => WorkspaceTabsCoordinator.SnapshotAndSaveIfReady();

    private void TeardownWorkspaceTabs()
    {
        if (_workspaceTabCoordinator != null)
        {
            _workspaceTabCoordinator.Dispose();
        }
        else
        {
            ViewModel.WorkspaceTabs.FlushPendingSave();
        }
        if (_workspaceTabsUiEventsAttached)
        {
            _workspaceTabsUiEventsAttached = false;
            RemoveHandler(KeyDownEvent, OnWorkspaceTabsTunnelKeyDown);
            if (LeftTabControl != null) LeftTabControl.SelectionChanged -= OnWorkspaceTabsLeftTabChanged;
            if (RightTabControl != null) RightTabControl.SelectionChanged -= OnWorkspaceTabsRightTabChanged;
        }
    }

    private void ResetFormPreservingWorkspaceTabs() => WorkspaceTabsCoordinator.ResetFormPreservingWorkspaceTabs();
    private void PrepareWorkspaceTabsForLoadedProject() => WorkspaceTabsCoordinator.PrepareForLoadedProject();
    private void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() => WorkspaceTabsCoordinator.ScheduleRestorePersistedActiveTabAfterProjectLoad();
    private void OnWorkspaceTabsAssetSelected(AssetItem assetItem) => WorkspaceTabsCoordinator.OnAssetSelected(assetItem);
    private void OnWorkspaceTabsScene3DOpened(WorkspaceTabScene3DState sceneState, string title) => WorkspaceTabsCoordinator.OnScene3DOpened(sceneState, title);
    private void OnWorkspaceTabsSceneHierarchyNodeSelected(GameObjectNode node) => WorkspaceTabsCoordinator.OnSceneHierarchyNodeSelected(node);
    private void OpenSelectedAssetInNewTabCommandHandler() => WorkspaceTabsCoordinator.OpenSelectedAssetInNewTab();
    internal void OpenSelectedSceneInNewTab(GameObjectNode? node = null, bool openIn3D = true) => WorkspaceTabsCoordinator.OpenSelectedSceneInNewTab(node, openIn3D);
    private Task NavigateBackForActiveWorkspaceTabAsync() => WorkspaceTabsCoordinator.NavigateBackAsync();
    private Task NavigateForwardForActiveWorkspaceTabAsync() => WorkspaceTabsCoordinator.NavigateForwardAsync();

    private WorkspaceTabScene3DState BuildActiveScene3DTabState(
        string title,
        LazySceneDescriptor? descriptor,
        GameObjectNode? previewTargetNode,
        string? sceneCacheKey,
        bool entireScene,
        IReadOnlyList<SerializedFile> loadedFilesSnapshot,
        WorkspaceTabScene3DState? restoreSceneState)
        => WorkspaceTabsCoordinator.BuildActiveScene3DTabState(
            title, descriptor, previewTargetNode, sceneCacheKey, entireScene, loadedFilesSnapshot, restoreSceneState);

    private void ApplyRestoredScene3DCameraPoseAndWalkMode(WorkspaceTabScene3DState restoreSceneState)
        => WorkspaceTabsCoordinator.ApplyRestoredScene3DCameraPoseAndWalkMode(restoreSceneState);

    private void SyncActiveScene3DTabStateAfterLoad(WorkspaceTabScene3DState baseState, string title, bool persist)
        => WorkspaceTabsCoordinator.SyncActiveScene3DTabStateAfterLoad(baseState, title, persist);

    private void OnWorkspaceTabsTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsWindowClosingOrClosed || e.Handled || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        if (WorkspaceTabsCoordinator.HandleTunnelTabCycleShortcut(FormatKeyEventGesture(e.Key, e.KeyModifiers)))
        {
            e.Handled = true;
        }
    }

    private void OnWorkspaceTabsLeftTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (LeftTabControl != null) WorkspaceTabsCoordinator.HandleLeftTabSelectionChanged(LeftTabControl.SelectedIndex);
    }

    private void OnWorkspaceTabsRightTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (RightTabControl != null) WorkspaceTabsCoordinator.HandleRightTabSelectionChanged(RightTabControl.SelectedIndex);
    }

    bool IWorkspaceTabHost.IsClosingOrClosed => IsWindowClosingOrClosed;
    bool IWorkspaceTabHost.IsReturningToProjectManager => _isReturningToProjectManager;
    bool IWorkspaceTabHost.IsNavigatingHistory
    {
        get => _isNavigatingHistory;
        set => _isNavigatingHistory = value;
    }
    MainWindowViewModel IWorkspaceTabHost.ViewModel => ViewModel;
    AssetsManager IWorkspaceTabHost.AssetsManager => assetsManager;
    SQLiteProjectIndexCache IWorkspaceTabHost.SqliteCache => _sqliteCache;
    ProjectScanResult? IWorkspaceTabHost.CurrentScanResult => currentScanResult;
    long IWorkspaceTabHost.LazyIndexingSessionId => lazyIndexingSessionId;
    IReadOnlyList<AssetItem> IWorkspaceTabHost.EagerExportableAssets => _eagerExportableAssets;
    IReadOnlyList<GameObjectNode> IWorkspaceTabHost.FallbackSceneTreeNodes => sceneTreeNodes;
    bool IWorkspaceTabHost.HasExplicitAssetContextItem => assetContextItem != null;

    string IWorkspaceTabHost.GetCurrentProductivityProjectKey() => GetCurrentProductivityProjectKey();
    string? IWorkspaceTabHost.GetCurrentCacheFolderPath() => GetCurrentCacheFolderPath();
    int? IWorkspaceTabHost.GetSelectedLeftTabIndex() => LeftTabControl?.SelectedIndex;
    int? IWorkspaceTabHost.GetSelectedRightTabIndex() => RightTabControl?.SelectedIndex;

    void IWorkspaceTabHost.SetSelectedLeftTabIndex(int index)
    {
        if (LeftTabControl != null && LeftTabControl.SelectedIndex != index) LeftTabControl.SelectedIndex = index;
    }

    void IWorkspaceTabHost.SetSelectedRightTabIndex(int index)
    {
        if (RightTabControl != null && RightTabControl.SelectedIndex != index) RightTabControl.SelectedIndex = index;
    }

    string IWorkspaceTabHost.GetCurrentSearchBoxText() => listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty;

    void IWorkspaceTabHost.SetSearchBoxText(string text, bool cancelDebounce)
    {
        if (cancelDebounce) listSearchDebounce?.Cancel();
        if (listSearch != null && !string.Equals(listSearch.Text ?? string.Empty, text, StringComparison.Ordinal))
        {
            listSearch.Text = text;
            if (cancelDebounce) listSearchDebounce?.Cancel();
        }
    }

    AssetItem? IWorkspaceTabHost.GetSelectedAssetItem() => AssetListDataGrid?.SelectedItem as AssetItem;
    AssetItem? IWorkspaceTabHost.GetNewTabTargetAssetItem() => assetContextItem ?? AssetListDataGrid?.SelectedItem as AssetItem;
    GameObjectNode? IWorkspaceTabHost.GetSelectedSceneTreeNode() => SceneTreeView?.SelectedItem as GameObjectNode;
    ContainerTreeNode? IWorkspaceTabHost.GetSelectedContainerTreeNode() => ContainersTreeView?.SelectedItem as ContainerTreeNode;
    AssetItem? IWorkspaceTabHost.ResolveAssetItemForContainerNode(ContainerTreeNode node)
        => TryLocateExistingAssetItemForContainerNode(node) ?? MaterializeAssetItemForContainerNode(node);

    void IWorkspaceTabHost.SelectAssetItemInList(AssetItem? item, bool scrollIntoView)
    {
        if (AssetListDataGrid == null) return;
        AssetListDataGrid.SelectedItem = item;
        if (scrollIntoView && item != null) AssetListDataGrid.ScrollIntoView(item, null);
    }

    void IWorkspaceTabHost.SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView)
    {
        if (SceneTreeView == null) return;
        _suppressSceneTreeSelectionChanged = true;
        try
        {
            SceneTreeView.SelectedItem = node;
            SceneHierarchy.SelectedNode = node;
            if (scrollIntoView && node != null) SceneTreeView.ScrollIntoView(node);
        }
        finally
        {
            _suppressSceneTreeSelectionChanged = false;
        }
    }

    void IWorkspaceTabHost.ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) => ApplyTypeFilterSelectionToUi(selectedTypes);

    WorkspaceTabScrollOffsets IWorkspaceTabHost.CaptureScrollOffsets()
    {
        return new WorkspaceTabScrollOffsets(
            FindVisualChild<ScrollViewer>(AssetListDataGrid)?.Offset.Y ?? 0.0,
            FindVisualChild<ScrollViewer>(SceneTreeView)?.Offset.Y ?? 0.0,
            FindVisualChild<ScrollViewer>(ContainersTreeView)?.Offset.Y ?? 0.0);
    }

    void IWorkspaceTabHost.RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets)
    {
        RestoreScrollViewerVerticalOffset(FindVisualChild<ScrollViewer>(AssetListDataGrid), offsets.AssetListOffset);
        RestoreScrollViewerVerticalOffset(FindVisualChild<ScrollViewer>(SceneTreeView), offsets.SceneTreeOffset);
        RestoreScrollViewerVerticalOffset(FindVisualChild<ScrollViewer>(ContainersTreeView), offsets.ContainerTreeOffset);
    }

    WorkspaceTabDockedEditorMetadata IWorkspaceTabHost.CaptureDockedEditorMetadata()
    {
        if (_dockedEditorSessions.ActiveMaterialEditorVm is { } matVm)
        {
            var targetId = _dockedEditorSessions.ActiveMaterialEditorItem is { } matItem
                ? ResolveCanonicalAssetUniqueId(matItem)
                : _dockedEditorSessions.ActiveMaterialEditorDisplayName;
            return new WorkspaceTabDockedEditorMetadata("Material", targetId, matVm.PendingChangeCount > 0);
        }

        if (_dockedEditorSessions.ActiveMonoBehaviourEditorVm is { } mbVm)
        {
            var targetId = _dockedEditorSessions.ActiveMonoBehaviourEditorItem is { } mbItem ? ResolveCanonicalAssetUniqueId(mbItem) : null;
            return new WorkspaceTabDockedEditorMetadata("MonoBehaviour", targetId, mbVm.PendingChangeCount > 0);
        }

        if (_dockedEditorSessions.ActiveTexture2DEditorVm is { } texVm)
        {
            var targetId = _dockedEditorSessions.ActiveTexture2DEditorItem is { } texItem ? ResolveCanonicalAssetUniqueId(texItem) : null;
            return new WorkspaceTabDockedEditorMetadata("Texture2D", targetId, texVm.CanSave);
        }

        if (_dockedEditorSessions.ActiveMeshEditorVm is { } meshVm)
        {
            var targetId = _dockedEditorSessions.ActiveMeshEditorItem is { } meshItem ? ResolveCanonicalAssetUniqueId(meshItem) : null;
            return new WorkspaceTabDockedEditorMetadata("Mesh", targetId, meshVm.CanSave);
        }

        if (_dockedEditorSessions.ActiveTransformEditorVm is { } trVm)
        {
            var targetId = _dockedEditorSessions.ActiveTransformEditorSerializedEntryName ?? _dockedEditorSessions.ActiveTransformEditorSourcePath;
            return new WorkspaceTabDockedEditorMetadata("SceneTransform", targetId, trVm.PendingChangeCount > 0);
        }

        return default;
    }

    void IWorkspaceTabHost.ResetFormCore() => ResetForm();
    void IWorkspaceTabHost.CancelPendingPreview() => CancelPendingPreview();
    void IWorkspaceTabHost.CancelPendingScene3DPreview() => CancelPendingScene3DPreview();
    void IWorkspaceTabHost.SuspendPreviewForHiddenTab() => SuspendPreviewForHiddenTab();
    void IWorkspaceTabHost.ResumeGlPreviewAfterHiddenTab() => GLPreviewControl?.ResumeAfterHiddenTab();
    void IWorkspaceTabHost.ClearScene3DAndLive2DPreviewState() => ClearScene3DAndLive2DPreviewState();

    void IWorkspaceTabHost.ClearPreview(string? message)
    {
        if (message == null) ClearPreview();
        else ClearPreview(message);
    }

    void IWorkspaceTabHost.QueuePreviewAsset(AssetItem item, bool immediate) => QueuePreviewAsset(item, immediate);
    void IWorkspaceTabHost.InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab) => InspectSceneHierarchyNode(node, updateWorkspaceTab);
    void IWorkspaceTabHost.RefreshLazySceneHierarchyNow(long expectedSessionId, bool forceFullScan) => RefreshLazySceneHierarchyNowAsync(expectedSessionId, forceFullScan);
    Task IWorkspaceTabHost.ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode) => ExpandLazySceneNodeAsync(sceneRootNode);
    Task IWorkspaceTabHost.FilterAssetListAsync(CancellationToken token) => FilterAssetListAsync(token);
    Task<AssetItem?> IWorkspaceTabHost.LocateAssetItemInAssetListAsync(AssetReferenceItem target) => LocateAssetItemInAssetListAsync(target);
    Task IWorkspaceTabHost.UpdateDumpForSelectedAssetAsync() => UpdateDumpForSelectedAsset();
    Task IWorkspaceTabHost.UpdateReferencesForActiveSelectionAsync() => UpdateReferencesForActiveSelectionAsync();
    Task IWorkspaceTabHost.UpdateScriptForActiveSelectionAsync() => UpdateScriptForActiveSelectionAsync();
    Task IWorkspaceTabHost.PreviewSceneHierarchyNodeIn3DAsync(
        GameObjectNode? selectedNode,
        bool entireScene,
        WorkspaceTabScene3DState? restoreSceneState,
        bool skipWorkspaceTabUpdate)
        => PreviewSceneHierarchyNodeIn3DAsync(selectedNode, entireScene, restoreSceneState, skipWorkspaceTabUpdate);
    Task IWorkspaceTabHost.NavigateBackFallbackAsync() => NavigateBackCommandHandlerAsync();
    Task IWorkspaceTabHost.NavigateForwardFallbackAsync() => NavigateForwardCommandHandlerAsync();
    Task IWorkspaceTabHost.NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => NavigateToReferencedAssetCoreAsync(target, recordHistory);

    bool IWorkspaceTabHost.TryCaptureScene3DCameraPose(out WorkspaceTabCameraPose pose)
    {
        if (GLPreviewControl != null
            && GLPreviewControl.TryCaptureScene3DCameraPose(out var position, out var yaw, out var pitch))
        {
            pose = new WorkspaceTabCameraPose(position, yaw, pitch);
            return true;
        }

        pose = default;
        return false;
    }

    bool IWorkspaceTabHost.TryRestoreScene3DCameraPose(WorkspaceTabCameraPose pose)
        => GLPreviewControl != null && GLPreviewControl.TryRestoreScene3DCameraPose(pose.Position, pose.Yaw, pose.Pitch);

    void IWorkspaceTabHost.SyncScene3DSettingsFromViewModel() => GLPreviewControl?.SyncScene3DSettingsFromViewModel();
    void IWorkspaceTabHost.ReportStatus(string message) => StatusStripUpdate(message);

    private static void RestoreScrollViewerVerticalOffset(ScrollViewer? scrollViewer, double verticalOffset)
    {
        if (scrollViewer != null && double.IsFinite(verticalOffset) && verticalOffset >= 0.0)
        {
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, verticalOffset);
        }
    }
}
