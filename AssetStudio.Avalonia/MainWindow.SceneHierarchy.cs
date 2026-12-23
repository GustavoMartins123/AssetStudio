using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly HydratedLazySceneLru _hydratedLazySceneLru = new(HydratedLazySceneLru.DefaultMaxHydratedScenes);
    private AssetNavigationCoordinator? _assetNavigationCoordinator;
    private AssetSearchCoordinator? _assetSearchCoordinator;
    private Vector? _savedSceneTreeScrollOffset;
    private GameObjectNode? _savedSceneTreeSelectedNode;
    private bool _suppressSceneTreeSelectionChanged;
    private Vector? _savedContainerTreeScrollOffset;
    private ContainerTreeNode? _savedContainerTreeSelectedNode;
    private bool _suppressContainerTreeSelectionChanged;

    private AssetNavigationCoordinator AssetNavigation =>
        Volatile.Read(ref _assetNavigationCoordinator)
        ?? Interlocked.CompareExchange(
            ref _assetNavigationCoordinator,
            new AssetNavigationCoordinator(new NavigationHost(this), _hydratedLazySceneLru, CompositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance),
            null)
        ?? _assetNavigationCoordinator!;

    private AssetSearchCoordinator AssetSearch =>
        Volatile.Read(ref _assetSearchCoordinator)
        ?? Interlocked.CompareExchange(
            ref _assetSearchCoordinator,
            new AssetSearchCoordinator(new SearchHost(this)),
            null)
        ?? _assetSearchCoordinator!;

    internal SceneHierarchyViewModel SceneHierarchy => ViewModel.SceneHierarchy;
    private SceneTreeSearchSession treeSearchSession => AssetSearch.SearchSession;

    private GameObjectNode[]? appliedTreeSearchMatches
    {
        get => AssetSearch.AppliedMatches;
        set => AssetSearch.AppliedMatches = value;
    }

    private void LeftTabControl_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || LeftTabControl == null)
        {
            return;
        }

        var selectedIndex = LeftTabControl.SelectedIndex;
        if (SceneHierarchyTabContent != null)
        {
            SceneHierarchyTabContent.IsVisible = selectedIndex == 0;
        }
        if (AssetListTabContent != null)
        {
            AssetListTabContent.IsVisible = selectedIndex == 1;
        }
        if (AssetClassesTabContent != null)
        {
            AssetClassesTabContent.IsVisible = selectedIndex == 2;
        }

        AssetNavigation.HandleLeftTabSelected(selectedIndex);
    }

    private bool _sceneHierarchyHandlersWired;

    private void WireSceneHierarchyViewModelHandlers()
    {
        if (_sceneHierarchyHandlersWired)
        {
            return;
        }

        _sceneHierarchyHandlersWired = true;
        SceneHierarchy.PreferAsyncContainerMaterialization = true;
        SceneHierarchy.ModeActivatedAsync = mode => AssetNavigation.OnSceneHierarchyModeActivatedAsync(mode, treeSearch?.Text);
        SceneHierarchy.ExpandLazySceneHandlerAsync = ExpandLazySceneNodeAsync;
        SceneHierarchy.RefreshHandlerAsync = () => AssetNavigation.RefreshActiveSceneHierarchyModeAsync(treeSearch?.Text);
        SceneHierarchy.ExportSelectedSceneHandlerAsync = ExportSelectedSceneFromHierarchyAsync;
        SceneHierarchy.ExportSelectedSceneUnityProjectHandlerAsync = ExportSelectedSceneUnityProjectFromHierarchyAsync;
        SceneHierarchy.ExportSelectedSceneUnityPackageHandlerAsync = ExportSelectedSceneUnityPackageFromHierarchyAsync;
        SceneHierarchy.PreviewSelectedScene3DHandlerAsync = PreviewSceneHierarchyNodeIn3DAsync;
        SceneHierarchy.PreviewSelectedUiHandlerAsync = PreviewSceneHierarchyNodeUiAsync;
        SceneHierarchy.PreviewSelectedParticlesHandlerAsync = PreviewSceneHierarchyNodeParticlesAsync;
        SceneHierarchy.ShowContainerAssetInListHandlerAsync = AssetNavigation.ShowContainerLeafInAssetListAsync;
        SceneHierarchy.CopyContainerPathHandlerAsync = AssetNavigation.CopyContainerNodePathAsync;
        SceneHierarchy.ExportContainerAssetHandlerAsync = AssetNavigation.ExportContainerLeafAssetAsync;
        SceneHierarchy.VisibleNodesRebuilding += OnSceneHierarchyVisibleNodesRebuilding;
        SceneHierarchy.VisibleNodesRebuilt += OnSceneHierarchyVisibleNodesRebuilt;
        SceneHierarchy.VisibleContainerNodesRebuilding += OnContainerHierarchyVisibleNodesRebuilding;
        SceneHierarchy.VisibleContainerNodesRebuilt += OnContainerHierarchyVisibleNodesRebuilt;
        SceneTreeView?.AddHandler(InputElement.PointerPressedEvent, OnSceneTreeViewPointerPressed, handledEventsToo: true);
        ContainersTreeView?.AddHandler(InputElement.PointerPressedEvent, OnContainersTreeViewPointerPressed, handledEventsToo: true);
    }

    private void UnwireSceneHierarchyViewModelHandlers()
    {
        if (!_sceneHierarchyHandlersWired)
        {
            return;
        }

        _sceneHierarchyHandlersWired = false;
        SceneHierarchy.PreferAsyncContainerMaterialization = false;
        SceneTreeView?.RemoveHandler(InputElement.PointerPressedEvent, OnSceneTreeViewPointerPressed);
        ContainersTreeView?.RemoveHandler(InputElement.PointerPressedEvent, OnContainersTreeViewPointerPressed);
        SceneHierarchy.VisibleNodesRebuilding -= OnSceneHierarchyVisibleNodesRebuilding;
        SceneHierarchy.VisibleNodesRebuilt -= OnSceneHierarchyVisibleNodesRebuilt;
        SceneHierarchy.VisibleContainerNodesRebuilding -= OnContainerHierarchyVisibleNodesRebuilding;
        SceneHierarchy.VisibleContainerNodesRebuilt -= OnContainerHierarchyVisibleNodesRebuilt;
        SceneHierarchy.ClearHandlers();
        _uiVirtualizationState.SceneTreeScrollViewer = null;
        _uiVirtualizationState.ContainersTreeScrollViewer = null;
    }

    private void OnSceneTreeViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsWindowClosingOrClosed || SceneTreeView == null)
        {
            return;
        }

        if (!e.GetCurrentPoint(SceneTreeView).Properties.IsRightButtonPressed)
        {
            return;
        }

        if (e.Source is Visual visual)
        {
            var item = visual.FindAncestorOfType<ListBoxItem>();
            if (item?.DataContext is GameObjectNode node)
            {
                if (!ReferenceEquals(SceneTreeView.SelectedItem, node))
                {
                    SceneTreeView.SelectedItem = node;
                }

                SceneHierarchy.SelectedNode = node;
            }
        }
    }

    private void OnContainersTreeViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsWindowClosingOrClosed || ContainersTreeView == null)
        {
            return;
        }

        if (!e.GetCurrentPoint(ContainersTreeView).Properties.IsRightButtonPressed)
        {
            return;
        }

        if (e.Source is Visual visual)
        {
            var item = visual.FindAncestorOfType<ListBoxItem>();
            if (item?.DataContext is ContainerTreeNode node)
            {
                if (!ReferenceEquals(ContainersTreeView.SelectedItem, node))
                {
                    ContainersTreeView.SelectedItem = node;
                }

                SceneHierarchy.SelectedContainerNode = node;
            }
        }
    }

    private ScrollViewer? GetCachedScrollViewer(ListBox? listBox, ref ScrollViewer? cache)
    {
        if (listBox == null)
        {
            cache = null;
            return null;
        }

        if (cache != null && cache.IsAttachedToVisualTree())
        {
            return cache;
        }

        cache = listBox.FindDescendantOfType<ScrollViewer>();
        return cache;
    }

    private void OnSceneHierarchyVisibleNodesRebuilding()
    {
        if (IsWindowClosingOrClosed || SceneTreeView == null)
        {
            return;
        }

        _uiVirtualizationState.LastSceneTreeRebuildWasIncremental = SceneHierarchy.LastVisibleNodesUpdateWasIncremental;
        _savedSceneTreeSelectedNode = SceneTreeView.SelectedItem as GameObjectNode;
        _savedSceneTreeScrollOffset = _uiVirtualizationState.LastSceneTreeRebuildWasIncremental
            ? null
            : GetCachedScrollViewer(SceneTreeView, ref _uiVirtualizationState.SceneTreeScrollViewer)?.Offset;
        _suppressSceneTreeSelectionChanged = true;
    }

    private void OnSceneHierarchyVisibleNodesRebuilt()
    {
        if (IsWindowClosingOrClosed || SceneTreeView == null)
        {
            _suppressSceneTreeSelectionChanged = false;
            return;
        }

        var wasIncremental = _uiVirtualizationState.LastSceneTreeRebuildWasIncremental;
        var savedOffset = _savedSceneTreeScrollOffset;
        var savedSelection = _savedSceneTreeSelectedNode;
        _uiVirtualizationState.LastSceneTreeRebuildWasIncremental = false;
        _savedSceneTreeScrollOffset = null;
        _savedSceneTreeSelectedNode = null;

        try
        {
            if (savedSelection != null && SceneHierarchy.ContainsVisibleNode(savedSelection))
            {
                if (!ReferenceEquals(SceneTreeView.SelectedItem, savedSelection))
                {
                    SceneTreeView.SelectedItem = savedSelection;
                }
            }
        }
        finally
        {
            _suppressSceneTreeSelectionChanged = false;
        }

        if (!wasIncremental)
        {
            RestoreListBoxScrollOffset(SceneTreeView, savedOffset, isSceneTree: true);
        }
    }

    private void OnContainerHierarchyVisibleNodesRebuilding()
    {
        if (IsWindowClosingOrClosed || ContainersTreeView == null)
        {
            return;
        }

        _uiVirtualizationState.LastContainerTreeRebuildWasIncremental = SceneHierarchy.LastVisibleContainerNodesUpdateWasIncremental;
        _savedContainerTreeSelectedNode = ContainersTreeView.SelectedItem as ContainerTreeNode;
        _savedContainerTreeScrollOffset = _uiVirtualizationState.LastContainerTreeRebuildWasIncremental
            ? null
            : GetCachedScrollViewer(ContainersTreeView, ref _uiVirtualizationState.ContainersTreeScrollViewer)?.Offset;
        _suppressContainerTreeSelectionChanged = true;
    }

    private void OnContainerHierarchyVisibleNodesRebuilt()
    {
        if (IsWindowClosingOrClosed || ContainersTreeView == null)
        {
            _suppressContainerTreeSelectionChanged = false;
            return;
        }

        var wasIncremental = _uiVirtualizationState.LastContainerTreeRebuildWasIncremental;
        var savedOffset = _savedContainerTreeScrollOffset;
        var savedSelection = _savedContainerTreeSelectedNode;
        _uiVirtualizationState.LastContainerTreeRebuildWasIncremental = false;
        _savedContainerTreeScrollOffset = null;
        _savedContainerTreeSelectedNode = null;

        try
        {
            if (savedSelection != null && SceneHierarchy.ContainsVisibleContainerNode(savedSelection))
            {
                if (!ReferenceEquals(ContainersTreeView.SelectedItem, savedSelection))
                {
                    ContainersTreeView.SelectedItem = savedSelection;
                }
            }
        }
        finally
        {
            _suppressContainerTreeSelectionChanged = false;
        }

        if (!wasIncremental)
        {
            RestoreListBoxScrollOffset(ContainersTreeView, savedOffset, isSceneTree: false);
        }
    }

    private void RestoreListBoxScrollOffset(ListBox? listBox, Vector? savedOffset, bool isSceneTree)
    {
        if (!savedOffset.HasValue || listBox == null)
        {
            return;
        }

        var targetOffset = savedOffset.Value;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed)
            {
                return;
            }

            var sv = isSceneTree
                ? GetCachedScrollViewer(listBox, ref _uiVirtualizationState.SceneTreeScrollViewer)
                : GetCachedScrollViewer(listBox, ref _uiVirtualizationState.ContainersTreeScrollViewer);
            if (sv != null)
            {
                sv.Offset = new Vector(targetOffset.X, Math.Min(targetOffset.Y, sv.ScrollBarMaximum.Y));
            }
        }, DispatcherPriority.Render);
    }

    private void CancelLazySceneHierarchyOperations() =>
        AssetNavigation.CancelLazySceneHierarchyOperations();

    internal void ResetSceneTreeSearchState() =>
        AssetSearch.ResetSceneTreeSearchState();

    private void ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots) =>
        AssetNavigation.ApplyEagerSceneHierarchy(eagerRoots);

    private void RefreshLazySceneHierarchyAsync(long expectedSessionId) =>
        AssetNavigation.RefreshLazySceneHierarchyAsync(expectedSessionId);

    private void RefreshLazySceneHierarchyNowAsync(long expectedSessionId, bool forceFullScan) =>
        AssetNavigation.RefreshLazySceneHierarchyNowAsync(expectedSessionId, forceFullScan);

    private Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode) =>
        AssetNavigation.ExpandLazySceneNodeAsync(sceneRootNode);

    internal Task ExportSelectedSceneFromHierarchyAsync(GameObjectNode? selectedNode) =>
        AssetNavigation.ExportSelectedSceneFromHierarchyAsync(selectedNode);

    internal Task ExportSelectedSceneUnityProjectFromHierarchyAsync(GameObjectNode? selectedNode) =>
        AssetNavigation.ExportSelectedSceneUnityProjectFromHierarchyAsync(selectedNode);

    internal Task ExportSelectedSceneUnityPackageFromHierarchyAsync(GameObjectNode? selectedNode) =>
        AssetNavigation.ExportSelectedSceneUnityPackageFromHierarchyAsync(selectedNode);

    private Task ExportSelectedSubtreeGlbWithLazySupportAsync() =>
        AssetNavigation.ExportSelectedSubtreeGlbWithLazySupportAsync();

    private void TreeSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        AssetSearch.HandleSearchTextChanged(treeSearch?.Text);
    }

    private async void TreeSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (IsWindowClosingOrClosed || e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        var query = treeSearch?.Text;
        await AsyncTaskObserver.RunGuardedUiEventAsync(
            () => AssetSearch.ExecuteSearchAsync(query),
            "MainWindow.TreeSearch_KeyDown");
    }

    private void SceneTreeView_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || _suppressSceneTreeSelectionChanged)
        {
            return;
        }

        AssetNavigation.HandleSceneTreeSelectionChanged(SceneTreeView?.SelectedItem as GameObjectNode);
    }

    private void ContainersTreeView_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || _suppressContainerTreeSelectionChanged)
        {
            return;
        }

        AssetNavigation.HandleContainersTreeSelectionChanged(ContainersTreeView?.SelectedItem as ContainerTreeNode);
    }

    private AssetItem? TryLocateExistingAssetItemForContainerNode(ContainerTreeNode node) =>
        AssetNavigation.TryLocateExistingAssetItemForContainerNode(node);

    private AssetItem? MaterializeAssetItemForContainerNode(ContainerTreeNode node) =>
        AssetNavigation.MaterializeAssetItemForContainerNode(node);

    private void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab = true)
    {
        if (DeferUntilScene3DSessionResolved(() => InspectSceneHierarchyNode(node, updateWorkspaceTab)))
        {
            return;
        }

        AssetNavigation.StartInspectSceneHierarchyNode(node, (requestId, snapshot) =>
        {
            _lastPreviewedAssetUniqueId = null;
            _2dAnimWasPlayingBeforeTabSwitch = false;
            if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
            {
                _suppressNextRightTabSelectionPreview = true;
                RightTabControl.SelectedIndex = 0;
            }
            PreviewSession.ActiveRightTab = RightPanelTab.Preview;

            CancelPendingPreview();
            CloseAllDockedEditors(restoreLivePreview: false);
            ClearScene3DAndLive2DPreviewState();
            ClearUiAndParticlePreviewState();
            VideoReset();
            AudioReset();
            Stop2DAnimation();
            HideAnimationPlayback();
            ClearTextAssetPreview();
            PreviewSession.ClearMonoBehaviourTree();
            ClearPreviewOverlaysAndControls();
            ClearCurrentPreviewAssetPins();

            TextPreviewBox.Text = string.Empty;
            TextPreviewBox.IsVisible = false;
            if (ImagePreviewBox != null)
            {
                ClearImagePreviewBitmap();
            }
            if (GLPreviewControl != null)
            {
                GLPreviewControl.StopAnimation();
                GLPreviewControl.IsVisible = false;
            }
            if (TextureGLPreview != null)
            {
                TextureGLPreview.IsVisible = false;
            }
            PreviewLabel.IsVisible = false;
            PreviewSession.ActivateSurface(PreviewSurfaceKind.None, asset: null, isLoading: false);

            PreviewSession.CompleteGameObjectInspectorRequest(requestId, snapshot);
            if (updateWorkspaceTab)
            {
                OnWorkspaceTabsSceneHierarchyNodeSelected(node);
            }
            var compCount = snapshot.Components.Count;
            StatusStripUpdate($"Inspecting GameObject: {snapshot.Name} ({compCount} {(compCount == 1 ? "component" : "components")})");
        });
    }

    private void ExecuteGoToSceneHierarchy() =>
        AssetNavigation.ExecuteGoToSceneHierarchy(assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem);

    private void LinkAssetItemsToSceneNodes(
        Dictionary<GameObject, GameObjectNode> treeNodeDictionary,
        Dictionary<Object, AssetItem> objectAssetItemDic) =>
        LinkAssetItemsToSceneNodesBackground(assetsManager.assetsFileList, treeNodeDictionary, objectAssetItemDic);

    private sealed class NavigationHost(MainWindow window) : IAssetNavigationHost
    {
        public bool IsClosingOrClosed => window.IsWindowClosingOrClosed;
        public bool IsReturningToProjectManager => window._isReturningToProjectManager;
        public AssetsManager AssetsManager => window.assetsManager;
        public SQLiteProjectIndexCache SqliteCache => window._sqliteCache;
        public AssemblyLoader AssemblyLoader => window.assemblyLoader;
        public SceneHierarchyViewModel SceneHierarchy => window.SceneHierarchy;
        public PreviewSessionViewModel PreviewSession => window.PreviewSession;
        public Scene3DPreviewViewModel Scene3DPreview => window.ViewModel.Scene3DPreview;
        public AssetListViewModel AssetList => window.ViewModel.AssetList;
        public IDialogService DialogService => window.ViewModel.DialogService;
        public long LazyIndexingSessionId => window.lazyIndexingSessionId;
        public ProjectScanResult? CurrentScanResult => window.currentScanResult;
        public bool DisplayAllOption => window.ViewModel.Options.DisplayAll;
        public bool EnablePreviewOption => window.ViewModel.Options.EnablePreview;
        public bool IsArenaAssetListMode => window._isArenaAssetListMode;
        public List<AssetItem> EagerExportableAssets => window._eagerExportableAssets;
        public List<AssetItem> EagerVisibleAssets => window._eagerVisibleAssets;
        public VirtualAssetList VisibleAssetItems => window.visibleAssetItems;
        public List<GameObjectNode> SceneTreeNodes => window.sceneTreeNodes;
        public bool IsLeftTabSceneHierarchySelected => window.LeftTabControl == null || window.LeftTabControl.SelectedIndex == 0;
        public GameObjectNode? SelectedSceneTreeNode => window.SceneTreeView?.SelectedItem as GameObjectNode;
        public ContainerTreeNode? SelectedContainerTreeNode => window.ContainersTreeView?.SelectedItem as ContainerTreeNode;
        public string? CurrentlySelectedUniqueId
        {
            get => window._currentlySelectedUniqueID;
            set => window._currentlySelectedUniqueID = value;
        }
        public Scene3DPreviewSnapshot? Scene3DShaderSnapshot => window._scene3DShaderSnapshot;

        public string? GetCurrentCacheFolderPath() => window.GetCurrentCacheFolderPath();

        public bool IsFilePinnedByCurrentPreview(SerializedFile sf) =>
            ReferenceEquals(sf, window.currentPreviewTexture?.assetsFile)
            || ReferenceEquals(sf, window.currentPreviewSprite?.assetsFile)
            || ReferenceEquals(sf, window.currentPreviewMesh?.assetsFile)
            || ReferenceEquals(sf, window.currentPreviewAvatar?.assetsFile)
            || ReferenceEquals(sf, window.currentPreviewAnimationClip?.assetsFile)
            || ReferenceEquals(sf, window.currentPreviewVideoClip?.assetsFile);

        public void SetSceneTreeItemsSourceToVisibleNodes(bool onlyIfChanged)
        {
            if (!onlyIfChanged || !ReferenceEquals(window.SceneTreeView.ItemsSource, window.SceneHierarchy.VisibleNodes))
            {
                window.SceneTreeView.ItemsSource = window.SceneHierarchy.VisibleNodes;
            }
        }

        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView = false, bool focus = false)
        {
            if (window.SceneTreeView == null)
            {
                return;
            }

            window.SceneTreeView.SelectedItem = node;
            if (scrollIntoView && node != null)
            {
                window.SceneTreeView.ScrollIntoView(node);
            }
            if (focus)
            {
                window.SceneTreeView.Focus();
            }
        }

        public void ActivateLeftSceneHierarchyTab() => window.LeftTabControl.SelectedIndex = 0;

        public void ActivateRightPreviewTabSuppressingSelectionPreview()
        {
            if (window.RightTabControl != null && window.RightTabControl.SelectedIndex != 0)
            {
                window._suppressNextRightTabSelectionPreview = true;
                window.RightTabControl.SelectedIndex = 0;
            }
        }

        public void SelectAssetListItemAndEnsurePreview(AssetItem item)
        {
            var alreadySelected = ReferenceEquals(window.AssetListDataGrid.SelectedItem, item);
            window.AssetListDataGrid.SelectedItem = item;
            if (alreadySelected)
            {
                window.QueuePreviewAsset(item, immediate: true);
            }
        }

        public void CancelPendingPreview() => window.CancelPendingPreview();
        public void PrioritizeUserInteraction() => window.PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        public void IncrementForegroundLazyLoadCount() => Interlocked.Increment(ref window.foregroundLazyLoadCount);
        public void DecrementForegroundLazyLoadCount() => Interlocked.Decrement(ref window.foregroundLazyLoadCount);
        public void StatusStripUpdate(string text) => window.StatusStripUpdate(text);
        public void LogWarning(string message) => window.logger.Log(LoggerEvent.Warning, message);
        public string? ResolveSceneDependencyDiskPath(string serializedFileName) => window.ResolveSceneDependencyDiskPath(serializedFileName);
        public void RemovePendingFileFromProgressiveQueue(string sourcePath) => window.RemovePendingFileFromProgressiveQueue(sourcePath);
        public bool IsLazyExportableType(ClassIDType type) => MainWindow.IsLazyExportableType(type);
        public void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() => window.ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
        public List<GameObjectNode> GetSelectedParentNodes() => window.GetSelectedParentNodes();
        public List<GameObject> HydrateSelectedGameObjectNodesForExport(IReadOnlyList<GameObjectNode> selectedNodes) => window.HydrateSelectedGameObjectNodesForExport(selectedNodes);
        public List<GameObject> HydrateSceneNodeForExport(GameObjectNode? targetNode) => window.HydrateSceneNodeForExport(targetNode);
        public bool NodeSubtreeHasUnhydratedCachedNodes(GameObjectNode? node) => MainWindow.NodeSubtreeHasUnhydratedCachedNodes(node);
        public Task ExportSceneGlbAsync(GameObjectNode? preselectedSceneNode) => window.ExportSceneGlbCommandHandlerAsync(preselectedSceneNode);
        public Task ExportSceneToUnityProjectAsync(GameObjectNode? preselectedSceneNode) => window.ExportSceneToUnityProjectCommandHandlerAsync(preselectedSceneNode);
        public Task ExportSceneToUnityPackageAsync(GameObjectNode? preselectedSceneNode) => window.ExportSceneToUnityPackageCommandHandlerAsync(preselectedSceneNode);
        public Task ExportSelectedSubtreeGlbAsync(List<GameObject>? preResolvedRoots, GameObjectNode? explicitTargetNode) => window.ExportSelectedSubtreeGlbCommandHandlerAsync(preResolvedRoots, explicitTargetNode);
        public Task ExportAssetsConvertAsync(List<AssetItem> items) => window.ExportAssets(items, ExportMode.Convert);
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem reference) => window.NavigateToReferencedAssetCommandHandlerAsync(reference);
        public Object? ResolveAssetForPreview(AssetItem item) => window.ResolveAssetForPreview(item);
        public void PreviewResolvedAsset(AssetItem item, Object? resolvedAsset) => window.PreviewAsset(item, resolvedAsset, assetResolutionAttempted: true);
        public void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab = true) => window.InspectSceneHierarchyNode(node, updateWorkspaceTab);
        public void OnWorkspaceTabsSceneHierarchyNodeSelected(GameObjectNode node) => window.OnWorkspaceTabsSceneHierarchyNodeSelected(node);
        public Dictionary<string, AssetReferenceItem>? BuildSemanticOutgoingLookupBackground(
            SerializedFile? sourceFile,
            long pathId,
            ProjectScanResult? scanResultSnapshot,
            string? folderPath) =>
            window.BuildSemanticOutgoingLookupBackground(sourceFile, pathId, scanResultSnapshot, folderPath);
        public AssetReferenceItem? ResolvePPtrMetadataForInspector(
            SerializedFile? sourceFile,
            int fileId,
            long pathId,
            ClassIDType fallbackType,
            string relation,
            Dictionary<string, AssetReferenceItem>? semanticLookup) =>
            window.ResolvePPtrMetadataForInspector(sourceFile, fileId, pathId, fallbackType, relation, semanticLookup);
    }

    private sealed class SearchHost(MainWindow window) : IAssetSearchHost
    {
        public SceneHierarchyViewModel SceneHierarchy => window.SceneHierarchy;
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes => window.sceneTreeNodes;
        public List<GameObjectNode> TreeSearchResults => window.treeSearchResults;
        public int NextGameObjectSearchIndex
        {
            get => window.nextGameObjectSearchIndex;
            set => window.nextGameObjectSearchIndex = value;
        }
        public string? GetCurrentSearchQueryText() => window.treeSearch.Text;
        public Task EnsureContainersIndexBuiltAsync(bool forceRebuild) => window.AssetNavigation.EnsureContainersIndexBuiltAsync(forceRebuild);
        public void StatusStripUpdate(string text) => window.StatusStripUpdate(text);
        public void SelectAndScrollToSceneNode(GameObjectNode node)
        {
            window.SceneTreeView.SelectedItem = node;
            window.SceneTreeView.ScrollIntoView(node);
        }
    }
}
