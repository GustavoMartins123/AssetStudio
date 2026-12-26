#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IWorkspaceTabHost
{
    private WorkspaceTabCoordinator? _workspaceTabCoordinator;
    private bool _workspaceTabsUiEventsAttached;

    private static ScrollViewer? GetCachedControlScrollViewer(Control? control, ref ScrollViewer? cache)
    {
        if (control == null)
        {
            cache = null;
            return null;
        }

        if (cache != null && cache.IsAttachedToVisualTree())
        {
            return cache;
        }

        cache = FindVisualChild<ScrollViewer>(control);
        return cache;
    }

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

    private bool TryApplyPendingWorkspaceTabPostLoadState()
    {
        if (_workspaceTabCoordinator == null || IsWindowClosingOrClosed)
        {
            return false;
        }

        return _workspaceTabCoordinator.ApplyPendingPostLoadStateForActiveTab(CaptureCurrentExecutionToken());
    }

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
        var coordinator = Interlocked.Exchange(ref _workspaceTabCoordinator, null);
        if (coordinator != null)
        {
            coordinator.Dispose();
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
        _uiVirtualizationState.ClearWorkspaceTabScrollViewerCaches();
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
        if (cancelDebounce) _assetSelectionCoordinator?.CancelSearchDebounce();
        if (listSearch != null && !string.Equals(listSearch.Text ?? string.Empty, text, StringComparison.Ordinal))
        {
            listSearch.Text = text;
            if (cancelDebounce) _assetSelectionCoordinator?.CancelSearchDebounce();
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
            GetCachedAssetListScrollViewer()?.Offset.Y ?? 0.0,
            GetCachedScrollViewer(SceneTreeView, ref _uiVirtualizationState.SceneTreeScrollViewer)?.Offset.Y ?? 0.0,
            GetCachedScrollViewer(ContainersTreeView, ref _uiVirtualizationState.ContainersTreeScrollViewer)?.Offset.Y ?? 0.0);
    }

    void IWorkspaceTabHost.RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets)
    {
        RestoreScrollViewerVerticalOffset(GetCachedAssetListScrollViewer(), offsets.AssetListOffset);
        RestoreScrollViewerVerticalOffset(GetCachedScrollViewer(SceneTreeView, ref _uiVirtualizationState.SceneTreeScrollViewer), offsets.SceneTreeOffset);
        RestoreScrollViewerVerticalOffset(GetCachedScrollViewer(ContainersTreeView, ref _uiVirtualizationState.ContainersTreeScrollViewer), offsets.ContainerTreeOffset);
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
    void IWorkspaceTabHost.ResumePreviewAfterHiddenTab()
    {
        _previewLifecycle.ResumeActiveSession();
        _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
        if (RightTabControl == null || RightTabControl.SelectedIndex == 0)
        {
            PreviewSession.ShaderPreview.SetSuspended(false);
        }
    }
    void IWorkspaceTabHost.ClearTabSuspensionSnapshot(string tabId) => _tabSuspensionCoordinator.ClearSnapshot(tabId);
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

    WorkspaceTabExtendedScrollOffsets IWorkspaceTabHost.CaptureExtendedScrollOffsets()
    {
        return new WorkspaceTabExtendedScrollOffsets(
            AssetListY: GetCachedAssetListScrollViewer()?.Offset.Y ?? 0.0,
            SceneTreeY: GetCachedScrollViewer(SceneTreeView, ref _uiVirtualizationState.SceneTreeScrollViewer)?.Offset.Y ?? 0.0,
            ContainerTreeY: GetCachedScrollViewer(ContainersTreeView, ref _uiVirtualizationState.ContainersTreeScrollViewer)?.Offset.Y ?? 0.0,
            AssetClassesY: GetCachedAssetClassesScrollViewer()?.Offset.Y ?? 0.0,
            GalleryY: GetCachedGalleryScrollViewer()?.Offset.Y ?? 0.0,
            TextDumpY: GetCachedControlScrollViewer(DumpTextBox, ref _uiVirtualizationState.CachedDumpTextScrollViewer)?.Offset.Y
                ?? GetCachedControlScrollViewer(TextPreviewBox, ref _uiVirtualizationState.CachedTextPreviewScrollViewer)?.Offset.Y
                ?? 0.0,
            ScriptY: GetCachedControlScrollViewer(ScriptCodeTextBox, ref _uiVirtualizationState.CachedScriptCodeScrollViewer)?.Offset.Y ?? 0.0,
            ReferencesY: GetCachedControlScrollViewer(ReferencesListBox, ref _uiVirtualizationState.CachedReferencesListScrollViewer)?.Offset.Y
                ?? GetCachedControlScrollViewer(ReferencedByListBox, ref _uiVirtualizationState.CachedReferencedByListScrollViewer)?.Offset.Y
                ?? 0.0);
    }

    void IWorkspaceTabHost.RestoreExtendedScrollOffsets(WorkspaceTabExtendedScrollOffsets offsets)
    {
        RestoreScrollViewerVerticalOffset(GetCachedAssetListScrollViewer(), offsets.AssetListY);
        RestoreScrollViewerVerticalOffset(GetCachedScrollViewer(SceneTreeView, ref _uiVirtualizationState.SceneTreeScrollViewer), offsets.SceneTreeY);
        RestoreScrollViewerVerticalOffset(GetCachedScrollViewer(ContainersTreeView, ref _uiVirtualizationState.ContainersTreeScrollViewer), offsets.ContainerTreeY);
        RestoreScrollViewerVerticalOffset(GetCachedAssetClassesScrollViewer(), offsets.AssetClassesY);
        RestoreScrollViewerVerticalOffset(GetCachedGalleryScrollViewer(), offsets.GalleryY);
        RestoreScrollViewerVerticalOffset(
            GetCachedControlScrollViewer(DumpTextBox, ref _uiVirtualizationState.CachedDumpTextScrollViewer)
                ?? GetCachedControlScrollViewer(TextPreviewBox, ref _uiVirtualizationState.CachedTextPreviewScrollViewer),
            offsets.TextDumpY);
        RestoreScrollViewerVerticalOffset(GetCachedControlScrollViewer(ScriptCodeTextBox, ref _uiVirtualizationState.CachedScriptCodeScrollViewer), offsets.ScriptY);
        RestoreScrollViewerVerticalOffset(
            GetCachedControlScrollViewer(ReferencesListBox, ref _uiVirtualizationState.CachedReferencesListScrollViewer)
                ?? GetCachedControlScrollViewer(ReferencedByListBox, ref _uiVirtualizationState.CachedReferencedByListScrollViewer),
            offsets.ReferencesY);
    }

    IReadOnlyList<string> IWorkspaceTabHost.CaptureMultiSelectedAssetKeys()
    {
        var selected = AssetListDataGrid?.SelectedItems;
        if (selected == null || selected.Count == 0)
        {
            return Array.Empty<string>();
        }

        var keys = new List<string>(selected.Count);
        foreach (var entry in selected)
        {
            if (entry is AssetItem item)
            {
                var key = ResolveCanonicalAssetUniqueId(item);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    keys.Add(key);
                }
            }
        }

        return keys;
    }

    void IWorkspaceTabHost.RestoreMultiSelectedAssetKeys(IReadOnlyList<string> assetKeys)
    {
        if (AssetListDataGrid?.SelectedItems is not { } selectedItems || assetKeys == null || assetKeys.Count == 0)
        {
            return;
        }

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matched = new List<AssetItem>(assetKeys.Count);
        for (var i = 0; i < assetKeys.Count; i++)
        {
            var key = assetKeys[i];
            if (string.IsNullOrWhiteSpace(key) || !seenKeys.Add(key))
            {
                continue;
            }

            var rowIndex = ViewModel.AssetList.LocateVisibleRowIndexByUniqueId(key);
            if (rowIndex < 0 || rowIndex >= visibleAssetItems.Count)
            {
                continue;
            }

            var candidate = visibleAssetItems[rowIndex];
            if (candidate != null)
            {
                matched.Add(candidate);
            }
        }

        if (matched.Count == 0)
        {
            return;
        }

        var previousRefreshing = isRefreshingFilterList;
        isRefreshingFilterList = true;
        try
        {
            selectedItems.Clear();
            for (var i = 0; i < matched.Count; i++)
            {
                selectedItems.Add(matched[i]);
            }
        }
        finally
        {
            isRefreshingFilterList = previousRefreshing;
        }

        CaptureDataGridSelectionToViewModel();
        SyncAssetGallerySelection();
    }

    string? IWorkspaceTabHost.GetSelectedAssetClassKey()
        => WorkspaceTabStateCapturer.BuildAssetClassKey(AssetClassesDataGrid?.SelectedItem as AssetClassItem);

    void IWorkspaceTabHost.RestoreSelectedAssetClassKey(string? assetClassKey)
    {
        if (AssetClassesDataGrid == null || string.IsNullOrWhiteSpace(assetClassKey))
        {
            return;
        }

        for (var i = 0; i < visibleAssetClassItems.Count; i++)
        {
            var candidate = visibleAssetClassItems[i];
            if (string.Equals(WorkspaceTabStateCapturer.BuildAssetClassKey(candidate), assetClassKey, StringComparison.Ordinal))
            {
                AssetClassesDataGrid.SelectedItem = candidate;
                return;
            }
        }
    }

    void IWorkspaceTabHost.SelectContainerTreeNode(ContainerTreeNode? node, bool scrollIntoView)
    {
        if (ContainersTreeView == null)
        {
            return;
        }

        _suppressContainerTreeSelectionChanged = true;
        try
        {
            ContainersTreeView.SelectedItem = node;
            SceneHierarchy.SelectedContainerNode = node;
            if (scrollIntoView && node != null)
            {
                ContainersTreeView.ScrollIntoView(node);
            }
        }
        finally
        {
            _suppressContainerTreeSelectionChanged = false;
        }
    }

    int IWorkspaceTabHost.GetSceneTreeNextSearchMatchIndex() => nextGameObjectSearchIndex;

    void IWorkspaceTabHost.RestoreSceneTreeSearchState(string searchQuery, int nextMatchIndex)
    {
        var query = searchQuery ?? string.Empty;
        if (treeSearch != null && !string.Equals(treeSearch.Text ?? string.Empty, query, StringComparison.Ordinal))
        {
            treeSearch.Text = query;
        }

        SceneHierarchy.SearchQuery = query;
        nextGameObjectSearchIndex = Math.Max(0, nextMatchIndex);
    }

    IReadOnlyList<string> IWorkspaceTabHost.CaptureExpandedInspectorSections()
    {
        var expanded = new List<string>(5);
        if (PreviewSession.IsInfoExpanded) expanded.Add("PreviewInfo");
        if (MeshPreview.IsControlsExpanded) expanded.Add("MeshControls");
        if (MeshPreview.IsBlendShapesExpanded) expanded.Add("BlendShapes");
        if (PreviewSession.IsVisualReferencesExpanded) expanded.Add("VisualReferences");
        if (PreviewSession.IsAssemblyExplorerVisible) expanded.Add("AssemblyExplorer");
        return expanded;
    }

    void IWorkspaceTabHost.RestoreExpandedInspectorSections(IReadOnlyList<string> sectionKeys)
    {
        var set = sectionKeys is { Count: > 0 }
            ? new HashSet<string>(sectionKeys, StringComparer.OrdinalIgnoreCase)
            : null;
        if (set == null)
        {
            return;
        }

        PreviewSession.IsInfoExpanded = set.Contains("PreviewInfo");
        MeshPreview.IsControlsExpanded = set.Contains("MeshControls");
        MeshPreview.IsBlendShapesExpanded = set.Contains("BlendShapes");
        PreviewSession.IsVisualReferencesExpanded = set.Contains("VisualReferences");
        PreviewSession.IsAssemblyExplorerVisible = set.Contains("AssemblyExplorer");
    }

    bool IWorkspaceTabHost.TryCaptureAssetCameraState(out WorkspaceTabAssetCameraCapture camera)
    {
        if (GLPreviewControl != null
            && GLPreviewControl.TryCaptureAssetCameraState(
                out var yaw,
                out var pitch,
                out var distance,
                out var targetX,
                out var targetY,
                out var targetZ,
                out var fovDegrees,
                out var viewMatrix16,
                out var modelMatrix16))
        {
            camera = new WorkspaceTabAssetCameraCapture(
                HasOrbit: true,
                Yaw: yaw,
                Pitch: pitch,
                Distance: distance,
                TargetX: targetX,
                TargetY: targetY,
                TargetZ: targetZ,
                FieldOfViewDegrees: fovDegrees,
                HasLegacyMatrices: viewMatrix16 != null || modelMatrix16 != null,
                ViewMatrix16: viewMatrix16,
                ModelMatrix16: modelMatrix16);
            return true;
        }

        camera = default;
        return false;
    }

    bool IWorkspaceTabHost.TryRestoreAssetCameraState(WorkspaceTabAssetCameraCapture camera)
        => GLPreviewControl != null
            && GLPreviewControl.TryRestoreAssetCameraState(
                camera.Yaw,
                camera.Pitch,
                camera.Distance,
                camera.TargetX,
                camera.TargetY,
                camera.TargetZ,
                camera.FieldOfViewDegrees,
                camera.ViewMatrix16,
                camera.ModelMatrix16);

    bool IWorkspaceTabHost.TryCaptureShaderPreviewCamera(
        out float yaw,
        out float pitch,
        out float distance,
        out float panX,
        out float panY)
    {
        if (PreviewSession.ShaderPreview.IsActive && _lastMaterialShaderCamera is { } cam)
        {
            yaw = cam.Yaw;
            pitch = cam.Pitch;
            distance = cam.Distance;
            panX = cam.Pan.X;
            panY = cam.Pan.Y;
            return true;
        }

        yaw = 0f;
        pitch = 0f;
        distance = 4f;
        panX = 0f;
        panY = 0f;
        return false;
    }

    bool IWorkspaceTabHost.TryRestoreShaderPreviewCamera(float yaw, float pitch, float distance, float panX, float panY)
    {
        if (!PreviewSession.ShaderPreview.IsActive)
        {
            return false;
        }

        var camera = new ShaderPreviewCamera(yaw, pitch, distance, new global::System.Numerics.Vector2(panX, panY));
        _lastMaterialShaderCamera = camera;
        PreviewSession.ShaderPreview.UpdateCamera(camera);
        return true;
    }

    bool IWorkspaceTabHost.TryCaptureTextureViewport(out WorkspaceTab2DViewportCapture viewport)
    {
        if (TextureGLPreview != null
            && TextureGLPreview.TryCaptureViewport(out var panX, out var panY, out var zoom))
        {
            viewport = new WorkspaceTab2DViewportCapture(
                HasViewport: true,
                PanX: panX,
                PanY: panY,
                Zoom: zoom);
            return true;
        }

        viewport = default;
        return false;
    }

    bool IWorkspaceTabHost.TryRestoreTextureViewport(WorkspaceTab2DViewportCapture viewport)
    {
        if (TextureGLPreview == null || !viewport.HasViewport)
        {
            return false;
        }

        return TextureGLPreview.TryRestoreViewport((float)viewport.PanX, (float)viewport.PanY, (float)viewport.Zoom);
    }

    bool IWorkspaceTabHost.TryCaptureLive2DViewport(out WorkspaceTab2DViewportCapture viewport)
    {
        if (ViewModel.Live2DPreview.IsActive)
        {
            viewport = new WorkspaceTab2DViewportCapture(
                HasViewport: true,
                PanX: ViewModel.Live2DPreview.PanX,
                PanY: ViewModel.Live2DPreview.PanY,
                Zoom: ViewModel.Live2DPreview.Zoom);
            return true;
        }

        viewport = default;
        return false;
    }

    bool IWorkspaceTabHost.TryRestoreLive2DViewport(WorkspaceTab2DViewportCapture viewport)
    {
        if (!ViewModel.Live2DPreview.IsActive || !viewport.HasViewport)
        {
            return false;
        }

        ViewModel.Live2DPreview.SetViewport((float)viewport.PanX, (float)viewport.PanY, viewport.Zoom);
        RenderLive2DPreviewFrame();
        return true;
    }

    WorkspaceTabTransformCapture IWorkspaceTabHost.CaptureTransformState()
    {
        var focusedSubMesh = GLPreviewControl?.FocusedSubMeshIndex ?? -1;
        var activeTransformVm = _dockedEditorSessions.ActiveTransformEditorVm;
        var gizmoMode = (activeTransformVm?.GizmoMode ?? _dockedEditorSessions.PreferredGizmoMode).ToString();
        var gizmoSpace = (activeTransformVm?.GizmoSpace ?? _dockedEditorSessions.PreferredGizmoSpace).ToString();
        var overrides = _scene3DSessionEdits.Transforms.Count > 0
            ? _scene3DSessionEdits.Transforms
                .Where(static t => t.IsModified)
                .Select(static t => $"{t.SourceFileName}#{t.GameObjectPathId}")
                .ToArray()
            : Array.Empty<string>();

        return new WorkspaceTabTransformCapture(
            FocusedSubMeshIndex: focusedSubMesh,
            GizmoMode: gizmoMode,
            GizmoSpace: gizmoSpace,
            PendingTransformOverrideKeys: overrides);
    }

    void IWorkspaceTabHost.RestoreTransformState(WorkspaceTabTransformCapture transform)
    {
        if (transform.FocusedSubMeshIndex >= 0 && GLPreviewControl != null)
        {
            GLPreviewControl.FocusSubMesh(transform.FocusedSubMeshIndex);
        }

        if (!string.IsNullOrWhiteSpace(transform.GizmoMode)
            && Enum.TryParse<Scene3DGizmoMode>(transform.GizmoMode, ignoreCase: true, out var parsedMode))
        {
            _dockedEditorSessions.PreferredGizmoMode = parsedMode;
            if (_dockedEditorSessions.ActiveTransformEditorVm != null)
            {
                _dockedEditorSessions.SetGizmoMode(parsedMode);
            }
        }

        if (!string.IsNullOrWhiteSpace(transform.GizmoSpace)
            && Enum.TryParse<Scene3DGizmoSpace>(transform.GizmoSpace, ignoreCase: true, out var parsedSpace))
        {
            _dockedEditorSessions.PreferredGizmoSpace = parsedSpace;
            if (_dockedEditorSessions.ActiveTransformEditorVm != null)
            {
                _dockedEditorSessions.SetGizmoSpace(parsedSpace);
            }
        }
    }

    bool IWorkspaceTabHost.TryRestorePreviewCandidate(string candidateKey)
    {
        if (string.IsNullOrWhiteSpace(candidateKey) || previewCandidateItems.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < previewCandidateItems.Count; i++)
        {
            var candidate = previewCandidateItems[i];
            if (string.Equals(WorkspaceTabStateCapturer.BuildPreviewCandidateKey(candidate), candidateKey, StringComparison.Ordinal))
            {
                if (!ReferenceEquals(SelectedPreviewCandidate, candidate))
                {
                    QueuePreviewCandidateSelection(candidate);
                }

                return true;
            }
        }

        return false;
    }

    bool IWorkspaceTabHost.TryRestoreActiveAnimationState(WorkspaceTabAnimationSnapshotState animationState)
    {
        ArgumentNullException.ThrowIfNull(animationState);

        var applied = false;
        if (!string.IsNullOrWhiteSpace(animationState.ActiveClipUniqueId) && MeshPreview.AvailableAnimations.Count > 0)
        {
            for (var i = 0; i < MeshPreview.AvailableAnimations.Count; i++)
            {
                var candidate = MeshPreview.AvailableAnimations[i];
                var clip = candidate.AnimationClip;
                var candidateId = clip != null && clip.assetsFile != null
                    ? AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID)
                    : candidate.Label;
                if (string.Equals(candidateId, animationState.ActiveClipUniqueId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.Label, animationState.ActiveClipUniqueId, StringComparison.OrdinalIgnoreCase))
                {
                    MeshPreview.SelectedAnimation = candidate;
                    applied = true;
                    break;
                }
            }
        }

        MeshPreview.IsLooping = animationState.IsLooping;
        if (double.IsFinite(animationState.PlaybackSpeed) && animationState.PlaybackSpeed > 0.0)
        {
            MeshPreview.SetPlaybackSpeed(animationState.PlaybackSpeed);
        }

        SyncActiveAnimationLoopAndSpeed();

        if (_is2dAnimationPreviewActive)
        {
            var seeked2D = _2dAnimClock.SeekTime(Math.Max(0.0, animationState.CurrentTimeSeconds));
            Render2DAnimationFrame(seeked2D.CurrentTimeSeconds, forceUpdate: true);
            if (animationState.IsPlaying)
            {
                _2dAnimClock.Resume();
                _2dAnimTimer?.Start();
                SetAnimationPlaybackPaused(false);
            }
            else
            {
                _2dAnimClock.Pause();
                _2dAnimTimer?.Stop();
                SetAnimationPlaybackPaused(true);
            }

            return true;
        }

        if (_scene3DAnimationPlayback != null)
        {
            var seekedScene = _scene3DAnimationClock.SeekTime(Math.Max(0.0, animationState.CurrentTimeSeconds));
            if (animationState.IsPlaying)
            {
                ApplyScene3DAnimationTime(_scene3DAnimationClock.Play(), render: true);
            }
            else
            {
                _scene3DAnimationClock.Pause();
                ApplyScene3DAnimationTime(seekedScene with { IsPlaying = false }, render: true);
            }

            return true;
        }

        if (GLPreviewControl != null && GLPreviewControl.IsVisible && GLPreviewControl.AnimTotalFrames > 0)
        {
            var fps = GLPreviewControl.AnimFps > 0f ? GLPreviewControl.AnimFps : 30f;
            var targetFrame = Math.Clamp(
                (int)Math.Round(Math.Max(0.0, animationState.CurrentTimeSeconds) * fps),
                0,
                Math.Max(0, GLPreviewControl.AnimTotalFrames - 1));
            GLPreviewControl.SeekAnimationFrame(targetFrame);
            if (animationState.IsPlaying)
            {
                GLPreviewControl.PlayAnimation();
                SetAnimationPlaybackPaused(false);
            }
            else
            {
                GLPreviewControl.PauseAnimation();
                SetAnimationPlaybackPaused(true);
            }

            return true;
        }

        return applied;
    }

    void IWorkspaceTabHost.ApplyRestoredBlendShapeWeights(IReadOnlyDictionary<string, float> weights)
    {
        ControlsCoordinator.SetPendingTabBlendShapeWeights(weights);
        ControlsCoordinator.RestoreBlendShapeWeights(weights);
    }

    bool IWorkspaceTabHost.TryRestoreMediaPosition(double positionSeconds)
    {
        if (!double.IsFinite(positionSeconds) || positionSeconds < 0.0)
        {
            return false;
        }

        if (MediaPlayback.IsVideoActive && FfmpegVideoPlayer is { HasMediaLoaded: true, Duration: > 0 })
        {
            var ratio = (float)Math.Clamp((positionSeconds * 1000.0) / FfmpegVideoPlayer.Duration, 0.0, 1.0);
            FfmpegVideoPlayer.Seek(ratio);
            MediaPlayback.UpdatePosition(positionSeconds);
            return true;
        }

        if (MediaPlayback.IsAudioActive && _audioPlaybackService is { HasActiveBackend: true })
        {
            var positionMs = (long)Math.Round(positionSeconds * 1000.0);
            _audioPlaybackService.Seek(positionMs);
            MediaPlayback.UpdatePosition(positionSeconds);
            return true;
        }

        return false;
    }

    void IWorkspaceTabHost.ApplyTabVisualizationState(WorkspaceTabVisualizationState visualization)
    {
        ArgumentNullException.ThrowIfNull(visualization);

        var preset = (MeshPreviewViewPreset)visualization.ViewPreset;
        if (!Enum.IsDefined(preset))
        {
            preset = MeshPreviewViewPreset.Auto;
        }

        ControlsCoordinator.RestoreTabVisualizationState(new TabPreviewVisualizationSnapshot(
            WireframeMode: visualization.WireframeMode,
            ShadeMode: visualization.ShadeMode,
            NormalMode: visualization.NormalMode,
            ShowMesh: visualization.ShowMesh,
            UseTextures: visualization.UseTextures,
            ShowSkeleton: visualization.ShowSkeleton,
            SkeletonXRay: visualization.SkeletonXRay,
            ViewPreset: preset,
            BoneScale: visualization.BoneScale,
            MeshDensityPercent: visualization.MeshDensityPercent,
            ShowFullModelGroup: visualization.ShowFullModelGroup,
            IncludeInactiveFullObjectParts: visualization.IncludeInactiveFullObjectParts,
            MaterialSlotTintOverrides: visualization.MaterialSlotTintOverrides));

        PreviewSession.CopyChannelsTo(textureChannels);
        if (useGpuTexturePreview && TextureGLPreview?.IsVisible == true)
        {
            TextureGLPreview.SetChannels(textureChannels);
            UpdateGpuTextureInfo();
        }

        var textureChanged = false;
        if (currentPreviewTexture != null && _mediaPreview.TrySelectTextureMipLevel(true, visualization.TextureMipIndex))
        {
            textureChanged = true;
        }

        if (_mediaPreview.CurrentTextureArray != null && _mediaPreview.TrySelectTextureArraySlice(visualization.TextureArraySliceIndex))
        {
            textureChanged = true;
        }

        if (textureChanged)
        {
            UpdateImagePreview();
        }

        if (ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            GLPreviewControl?.SyncScene3DSettingsFromViewModel();
        }
    }

    void IWorkspaceTabHost.ApplyRestoredMaterialSlotTints(IReadOnlyDictionary<int, float[]> slotTints)
    {
        if (slotTints == null || slotTints.Count == 0 || meshMaterialPreviewSlots.Count == 0)
        {
            return;
        }

        var updated = false;
        for (var i = 0; i < meshMaterialPreviewSlots.Count; i++)
        {
            var slot = meshMaterialPreviewSlots[i];
            if (slotTints.TryGetValue(slot.SlotIndex, out var rgba) && rgba is { Length: >= 4 })
            {
                slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(
                    ClampPreviewColor(rgba[0]),
                    ClampPreviewColor(rgba[1]),
                    ClampPreviewColor(rgba[2]),
                    ClampPreviewColor(rgba[3]));
                updated = true;
            }
        }

        if (updated)
        {
            UpdateMeshMaterialControlValues();
            ControlsCoordinator.ApplyMaterialOverrides();
        }
    }

    void IWorkspaceTabHost.ApplyTabPanelState(WorkspaceTabPanelState panelState)
    {
        ArgumentNullException.ThrowIfNull(panelState);
        ApplyWorkspaceSplitColumns(WorkspaceCoordinator.ComputeSplitLayout(panelState.ShowLeftPane, panelState.LeftPaneWidthRatio));
    }

    bool IWorkspaceTabHost.TryRestoreDockedEditor(WorkspaceTabDockedEditorMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata.Kind))
        {
            return false;
        }

        var current = ((IWorkspaceTabHost)this).CaptureDockedEditorMetadata();
        if (string.Equals(current.Kind, metadata.Kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(current.TargetId ?? string.Empty, metadata.TargetId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            UpdateDockedEditorHostVisibility();
            return true;
        }

        return false;
    }

    ExecutionContextToken IWorkspaceTabHost.CaptureCurrentExecutionToken() => CaptureCurrentExecutionToken();

    private static void RestoreScrollViewerVerticalOffset(ScrollViewer? scrollViewer, double verticalOffset)
    {
        if (scrollViewer != null && double.IsFinite(verticalOffset) && verticalOffset >= 0.0)
        {
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, verticalOffset);
        }
    }
}
