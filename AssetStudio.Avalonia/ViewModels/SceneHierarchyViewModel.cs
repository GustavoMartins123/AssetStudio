using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class SceneHierarchyViewModel : ViewModelBase, IDisposable
    {
        private readonly Action<Action> _dispatchToUi;
        private readonly SceneTreeSearchSession _searchSession;
        private readonly bool _ownsSearchSession;
        private readonly object _stateLock = new();
        private bool _disposed;
        private readonly HashSet<GameObjectNode> _observedVisibleNodes = new(ReferenceEqualityComparer.Instance);
        private List<GameObjectNode>? _flatVisibleScratch = new();
        private Stack<GameObjectNode>? _visibleTraversalScratch = new();
        private readonly HashSet<ContainerTreeNode> _observedVisibleContainerNodes = new(ReferenceEqualityComparer.Instance);
        private bool _suppressVisibleRebuild;
        private bool _suppressVisibleContainerRebuild;

        private IReadOnlyList<GameObjectNode> _rootNodesSource = Array.Empty<GameObjectNode>();
        private long _treeStructureVersion;
        private GameObjectNode[]? _appliedMatches;
        private string? _activeOrCachedQuery;

        private VirtualContainerTreeIndex? _containerIndex;
        private CancellationTokenSource? _containerFilterCts;
        private long _containerFilterRequestId;
        private string _activeContainerSearchQuery = string.Empty;
        private int _activeContainerSearchTotalMatches;
        private int _activeContainerSearchDisplayedMatches;
        private ContainerTreeNode? _activeContainerSearchLoadMoreNode;
        private bool _isLoadingMoreContainerSearchMatches;
        private string _loadingMoreContainerSearchQuery = string.Empty;
        private int _loadingMoreContainerSearchLimit;
        private long _containerSearchLoadMoreId;

        private SceneHierarchyViewMode _activeMode = SceneHierarchyViewMode.Scenes;
        private string _searchQuery = string.Empty;
        private bool _isSearching;
        private int _matchCount;
        private int _currentMatchIndex;
        private bool _hasMatches;
        private string _searchStatusText = string.Empty;
        private string _modeSummaryText = string.Empty;
        private bool _isLazyMode;
        private bool _canRefresh;
        private bool _isFilteringContainers;
        private int _totalRootCount;
        private GameObjectNode? _selectedNode;
        private GameObjectNode? _currentMatchNode;
        private ContainerTreeNode? _selectedContainerNode;
        private int _nextMatchZeroBasedIndex;
        private bool _suppressQueryInvalidation;
        private bool _wasLastSearchSuperseded;
        private int _realGeometrySceneCount;

        public SceneHierarchyViewModel(Action<Action>? dispatchToUi = null)
            : this(dispatchToUi, null)
        {
        }

        internal SceneHierarchyViewModel(
            Action<Action>? dispatchToUi,
            SceneTreeSearchSession? searchSession)
        {
            _dispatchToUi = dispatchToUi ?? (static action => action());
            _ownsSearchSession = searchSession == null;
            _searchSession = searchSession ?? new SceneTreeSearchSession();
            Nodes = new BulkObservableCollection<GameObjectNode>();
            VisibleNodes = new BulkObservableCollection<GameObjectNode>();
            ContainerNodes = new BulkObservableCollection<ContainerTreeNode>();
            VisibleContainerNodes = new BulkObservableCollection<ContainerTreeNode>();

            ShowScenesModeCommand = new RelayCommand(() => SetActiveMode(SceneHierarchyViewMode.Scenes));
            ShowContainersModeCommand = new RelayCommand(() => SetActiveMode(SceneHierarchyViewMode.Containers));
            RefreshCurrentModeCommand = new AsyncRelayCommand(ExecuteRefreshAsync, canExecute: () => CanRefresh);
            LoadSelectedSceneCommand = new AsyncRelayCommand(ExecuteLoadSelectedSceneAsync, canExecute: () => CanLoadSelectedScene);
            PreviewSelectedScene3DCommand = new AsyncRelayCommand(ExecutePreviewSelectedScene3DAsync);
            PreviewSelectedSubtree3DCommand = new AsyncRelayCommand(ExecutePreviewSelectedSubtree3DAsync);
            PreviewSelectedUiCommand = new AsyncRelayCommand(ExecutePreviewSelectedUiAsync);
            PreviewSelectedParticlesCommand = new AsyncRelayCommand(ExecutePreviewSelectedParticlesAsync);
            ExportSelectedSceneGlbCommand = new AsyncRelayCommand(ExecuteExportSelectedSceneAsync);
            ExportSelectedSceneUnityProjectCommand = new AsyncRelayCommand(ExecuteExportSelectedSceneUnityProjectAsync);
            ExportSelectedSceneUnityPackageCommand = new AsyncRelayCommand(ExecuteExportSelectedSceneUnityPackageAsync);
            ExpandSelectedSubtreeCommand = new RelayCommand(ExpandSelectedSubtree);
            CollapseSelectedSubtreeCommand = new RelayCommand(CollapseSelectedSubtree);
            ShowSelectedContainerInAssetListCommand = new AsyncRelayCommand(
                ExecuteShowSelectedContainerInAssetListAsync,
                canExecute: () => SelectedContainerNode?.IsAssetLeaf == true);
            CopySelectedContainerPathCommand = new AsyncRelayCommand(
                ExecuteCopySelectedContainerPathAsync,
                canExecute: () => SelectedContainerNode != null && !string.IsNullOrWhiteSpace(SelectedContainerNode.FullPath));
            ExportSelectedContainerAssetCommand = new AsyncRelayCommand(
                ExecuteExportSelectedContainerAssetAsync,
                canExecute: () => SelectedContainerNode?.IsAssetLeaf == true);
        }

        public BulkObservableCollection<GameObjectNode> Nodes { get; }

        public BulkObservableCollection<GameObjectNode> VisibleNodes { get; }

        public BulkObservableCollection<ContainerTreeNode> ContainerNodes { get; }

        public BulkObservableCollection<ContainerTreeNode> VisibleContainerNodes { get; }

        public event Action? VisibleNodesRebuilding;
        public event Action? VisibleNodesRebuilt;
        public event Action? VisibleContainerNodesRebuilding;
        public event Action? VisibleContainerNodesRebuilt;

        public IReadOnlyList<GameObjectNode> RootNodes => _rootNodesSource;

        public IReadOnlyList<GameObjectNode> Matches => _appliedMatches ?? Array.Empty<GameObjectNode>();

        internal GameObjectNode[]? AppliedMatchesArray => _appliedMatches;

        internal SceneTreeSearchSession SearchSession => _searchSession;

        public VirtualContainerTreeIndex? ContainerIndex => _containerIndex;

        public int TraversalCount => _searchSession.TraversalCount;

        internal bool WasLastSearchSuperseded => _wasLastSearchSuperseded;

        public Func<SceneHierarchyViewMode, Task>? ModeActivatedAsync { get; set; }
        public Func<GameObjectNode, Task>? ExpandLazySceneHandlerAsync { get; set; }
        public Func<Task>? RefreshHandlerAsync { get; set; }
        public Func<GameObjectNode?, Task>? ExportSelectedSceneHandlerAsync { get; set; }
        public Func<GameObjectNode?, Task>? ExportSelectedSceneUnityProjectHandlerAsync { get; set; }
        public Func<GameObjectNode?, Task>? ExportSelectedSceneUnityPackageHandlerAsync { get; set; }
        public Func<GameObjectNode?, bool, Task>? PreviewSelectedScene3DHandlerAsync { get; set; }
        public Func<GameObjectNode?, Task>? PreviewSelectedUiHandlerAsync { get; set; }
        public Func<GameObjectNode?, Task>? PreviewSelectedParticlesHandlerAsync { get; set; }
        public Func<ContainerTreeNode?, Task>? ShowContainerAssetInListHandlerAsync { get; set; }
        public Func<ContainerTreeNode?, Task>? CopyContainerPathHandlerAsync { get; set; }
        public Func<ContainerTreeNode?, Task>? ExportContainerAssetHandlerAsync { get; set; }

        public RelayCommand ShowScenesModeCommand { get; }
        public RelayCommand ShowContainersModeCommand { get; }
        public AsyncRelayCommand RefreshCurrentModeCommand { get; }
        public AsyncRelayCommand LoadSelectedSceneCommand { get; }
        public AsyncRelayCommand PreviewSelectedScene3DCommand { get; }
        public AsyncRelayCommand PreviewSelectedSubtree3DCommand { get; }
        public AsyncRelayCommand PreviewSelectedUiCommand { get; }
        public AsyncRelayCommand PreviewSelectedParticlesCommand { get; }
        public AsyncRelayCommand ExportSelectedSceneGlbCommand { get; }
        public AsyncRelayCommand ExportSelectedSceneUnityProjectCommand { get; }
        public AsyncRelayCommand ExportSelectedSceneUnityPackageCommand { get; }
        public RelayCommand ExpandSelectedSubtreeCommand { get; }
        public RelayCommand CollapseSelectedSubtreeCommand { get; }
        public AsyncRelayCommand ShowSelectedContainerInAssetListCommand { get; }
        public AsyncRelayCommand CopySelectedContainerPathCommand { get; }
        public AsyncRelayCommand ExportSelectedContainerAssetCommand { get; }

        public SceneHierarchyViewMode ActiveMode
        {
            get => _activeMode;
            set => SetActiveMode(value);
        }

        public bool IsScenesMode
        {
            get => _activeMode == SceneHierarchyViewMode.Scenes;
            set
            {
                if (value)
                {
                    SetActiveMode(SceneHierarchyViewMode.Scenes);
                }
                else
                {
                    OnPropertyChanged(nameof(IsScenesMode));
                }
            }
        }

        public bool IsContainersMode
        {
            get => _activeMode == SceneHierarchyViewMode.Containers;
            set
            {
                if (value)
                {
                    SetActiveMode(SceneHierarchyViewMode.Containers);
                }
                else
                {
                    OnPropertyChanged(nameof(IsContainersMode));
                }
            }
        }

        public string SearchPlaceholderText => IsContainersMode
            ? " Filter containers & bundles (Enter) "
            : " Search scene hierarchy (Enter) ";

        public string ModeSummaryText
        {
            get => _modeSummaryText;
            private set => SetProperty(ref _modeSummaryText, value ?? string.Empty);
        }

        public bool IsLazyMode
        {
            get => _isLazyMode;
            private set => SetProperty(ref _isLazyMode, value);
        }

        public bool CanRefresh
        {
            get => _canRefresh;
            set
            {
                if (SetProperty(ref _canRefresh, value))
                {
                    RefreshCurrentModeCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsFilteringContainers
        {
            get => _isFilteringContainers;
            private set => SetProperty(ref _isFilteringContainers, value);
        }

        public bool HasMoreContainerSearchMatches
        {
            get
            {
                lock (_stateLock)
                {
                    return HasMoreContainerSearchMatchesLocked();
                }
            }
        }

        private bool HasMoreContainerSearchMatchesLocked() =>
            !string.IsNullOrEmpty(_activeContainerSearchQuery)
            && _activeContainerSearchTotalMatches > _activeContainerSearchDisplayedMatches;

        public bool CanLoadSelectedScene =>
            _selectedNode is { IsLazySceneRoot: true, IsSceneLoaded: false, IsSceneLoading: false };

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _searchQuery, normalized))
                {
                    if (!_suppressQueryInvalidation)
                    {
                        var trimmed = normalized.Trim();
                        if (!string.Equals(trimmed, _activeOrCachedQuery, StringComparison.Ordinal))
                        {
                            InvalidateSearchCache();
                        }
                    }
                }
            }
        }

        public bool IsSearching
        {
            get => _isSearching;
            private set => SetProperty(ref _isSearching, value);
        }

        public int MatchCount
        {
            get => _matchCount;
            private set
            {
                if (SetProperty(ref _matchCount, value))
                {
                    HasMatches = value > 0;
                }
            }
        }

        /// <summary>
        /// 1-based index of the currently active match (<c>1..MatchCount</c>), or <c>0</c> when no match is selected.
        /// </summary>
        public int CurrentMatchIndex
        {
            get => _currentMatchIndex;
            private set => SetProperty(ref _currentMatchIndex, value);
        }

        public bool HasMatches
        {
            get => _hasMatches;
            private set => SetProperty(ref _hasMatches, value);
        }

        public string SearchStatusText
        {
            get => _searchStatusText;
            private set => SetProperty(ref _searchStatusText, value ?? string.Empty);
        }

        public int TotalRootCount
        {
            get => _totalRootCount;
            private set => SetProperty(ref _totalRootCount, value);
        }

        public GameObjectNode? SelectedNode
        {
            get => _selectedNode;
            set
            {
                if (SetProperty(ref _selectedNode, value))
                {
                    NotifySceneNodeStateChanged();
                }
            }
        }

        public GameObjectNode? CurrentMatchNode
        {
            get => _currentMatchNode;
            private set => SetProperty(ref _currentMatchNode, value);
        }

        public ContainerTreeNode? SelectedContainerNode
        {
            get => _selectedContainerNode;
            set
            {
                if (SetProperty(ref _selectedContainerNode, value))
                {
                    ShowSelectedContainerInAssetListCommand.NotifyCanExecuteChanged();
                    CopySelectedContainerPathCommand.NotifyCanExecuteChanged();
                    ExportSelectedContainerAssetCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public void SetActiveMode(SceneHierarchyViewMode mode)
        {
            var changed = SetProperty(ref _activeMode, mode, nameof(ActiveMode));
            if (!changed)
            {
                return;
            }

            OnPropertyChanged(nameof(IsScenesMode));
            OnPropertyChanged(nameof(IsContainersMode));
            OnPropertyChanged(nameof(SearchPlaceholderText));
            UpdateModeSummaryText();

            if (ModeActivatedAsync != null)
            {
                _ = ModeActivatedAsync(mode);
            }
        }

        public void NotifySceneNodeStateChanged()
        {
            OnPropertyChanged(nameof(CanLoadSelectedScene));
            LoadSelectedSceneCommand.NotifyCanExecuteChanged();
        }

        public void SetRootNodes(IReadOnlyList<GameObjectNode>? roots)
        {
            SetSceneRootsInternal(roots, isLazyMode: false, realGeometrySceneCount: -1, updateSummary: false);
        }

        public void SetEagerSceneRoots(IReadOnlyList<GameObjectNode>? roots)
        {
            SetSceneRootsInternal(roots, isLazyMode: false, realGeometrySceneCount: -1, updateSummary: true);
        }

        public void SetLazySceneRoots(IReadOnlyList<GameObjectNode>? roots, int realGeometrySceneCount = -1)
        {
            SetSceneRootsInternal(roots, isLazyMode: true, realGeometrySceneCount: realGeometrySceneCount, updateSummary: true);
        }

        private void SetSceneRootsInternal(
            IReadOnlyList<GameObjectNode>? roots,
            bool isLazyMode,
            int realGeometrySceneCount,
            bool updateSummary)
        {
            var effectiveRoots = roots ?? Array.Empty<GameObjectNode>();
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    _rootNodesSource = effectiveRoots;
                    Interlocked.Increment(ref _treeStructureVersion);
                    _realGeometrySceneCount = realGeometrySceneCount;
                    IsLazyMode = isLazyMode;
                    InvalidateSearchStateLocked(clearStatus: true);
                    if (effectiveRoots.Count == 0)
                    {
                        if (Nodes.Count > 0)
                        {
                            Nodes.Clear();
                        }
                    }
                    else
                    {
                        Nodes.ReplaceAll(effectiveRoots);
                    }

                    TotalRootCount = effectiveRoots.Count;
                    SelectedNode = null;
                    RebuildVisibleNodesInternal();
                    if (updateSummary)
                    {
                        UpdateModeSummaryText();
                    }
                }
            });
        }

        public void RebuildVisibleNodes()
        {
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    RebuildVisibleNodesInternal();
                }
            });
        }

        private void RebuildVisibleNodesInternal()
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            foreach (var oldNode in _observedVisibleNodes)
            {
                oldNode.ExpansionChanged -= OnObservedNodeExpansionChanged;
                oldNode.ChildrenChanged -= OnObservedNodeChildrenChanged;
            }
            _observedVisibleNodes.Clear();

            var flat = _flatVisibleScratch ?? new List<GameObjectNode>(Math.Max(Nodes.Count, 16));
            var stack = _visibleTraversalScratch ?? new Stack<GameObjectNode>();
            _flatVisibleScratch = null;
            _visibleTraversalScratch = null;
            flat.Clear();
            stack.Clear();
            int lastCount = 0;
            try
            {
                if (flat.Capacity < Nodes.Count)
                {
                    flat.Capacity = Nodes.Count;
                }
                for (int i = Nodes.Count - 1; i >= 0; i--)
                {
                    stack.Push(Nodes[i]);
                }

                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    flat.Add(node);
                    if (_observedVisibleNodes.Add(node))
                    {
                        node.ExpansionChanged += OnObservedNodeExpansionChanged;
                        node.ChildrenChanged += OnObservedNodeChildrenChanged;
                    }

                    if (node.IsExpanded && node.ChildCount > 0)
                    {
                        var children = node.Children;
                        for (int c = children.Count - 1; c >= 0; c--)
                        {
                            stack.Push(children[c]);
                        }
                    }
                }

                lastCount = flat.Count;
                VisibleNodesRebuilding?.Invoke();
                if (lastCount == 0)
                {
                    if (VisibleNodes.Count > 0)
                    {
                        VisibleNodes.Clear();
                    }
                }
                else
                {
                    VisibleNodes.ReplaceAll(flat);
                }
                VisibleNodesRebuilt?.Invoke();
            }
            finally
            {
                flat.Clear();
                stack.Clear();
                if (flat.Capacity > 65536 && flat.Capacity > lastCount * 4)
                {
                    flat.TrimExcess();
                    stack.TrimExcess();
                }
                _flatVisibleScratch ??= flat;
                _visibleTraversalScratch ??= stack;
            }
        }

        private void OnObservedNodeExpansionChanged(GameObjectNode _)
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    RebuildVisibleNodesInternal();
                }
            });
        }

        private void OnObservedNodeChildrenChanged(GameObjectNode _)
        {
            Interlocked.Increment(ref _treeStructureVersion);
            _searchSession.NotifyStructureChanged();

            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    InvalidateSearchStateLocked(clearStatus: false);
                    if (!_suppressVisibleRebuild)
                    {
                        RebuildVisibleNodesInternal();
                    }
                }
            });
        }

        public void SetContainerIndex(VirtualContainerTreeIndex? index)
        {
            CancelActiveContainerFilter();
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    _containerIndex = index;
                    ClearActiveContainerSearchStateLocked();
                    IsFilteringContainers = false;
                    SelectedContainerNode = null;

                    if (index == null || index.RootFolderCount == 0)
                    {
                        if (ContainerNodes.Count > 0)
                        {
                            ContainerNodes.Clear();
                        }
                    }
                    else
                    {
                        var roots = index.CreateRootNodes(0, HandleContainerFolderExpanded);
                        ContainerNodes.ReplaceAll(roots);
                    }

                    RebuildVisibleContainerNodesInternal();
                    UpdateModeSummaryText();
                }
            });
        }

        public void HandleContainerFolderExpanded(ContainerTreeNode folderNode)
        {
            if (folderNode == null || !folderNode.IsFolder || _containerIndex == null)
            {
                return;
            }

            _suppressVisibleContainerRebuild = true;
            try
            {
                _containerIndex.MaterializeFolderChildren(folderNode, HandleContainerFolderExpanded);
            }
            finally
            {
                _suppressVisibleContainerRebuild = false;
            }
        }

        private void RebuildVisibleContainerNodesInternal()
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            foreach (var oldNode in _observedVisibleContainerNodes)
            {
                oldNode.ExpansionChanged -= OnObservedContainerNodeStructureChanged;
                oldNode.ChildrenChanged -= OnObservedContainerNodeStructureChanged;
            }
            _observedVisibleContainerNodes.Clear();

            var flat = new List<ContainerTreeNode>(Math.Max(ContainerNodes.Count, 16));
            var stack = new Stack<ContainerTreeNode>();
            for (int i = ContainerNodes.Count - 1; i >= 0; i--)
            {
                stack.Push(ContainerNodes[i]);
            }

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                flat.Add(node);
                if (_observedVisibleContainerNodes.Add(node))
                {
                    node.ExpansionChanged += OnObservedContainerNodeStructureChanged;
                    node.ChildrenChanged += OnObservedContainerNodeStructureChanged;
                }

                if (node.IsExpanded && node.Children.Count > 0)
                {
                    var children = node.Children;
                    for (int c = children.Count - 1; c >= 0; c--)
                    {
                        stack.Push(children[c]);
                    }
                }
            }

            VisibleContainerNodesRebuilding?.Invoke();
            if (flat.Count == 0)
            {
                if (VisibleContainerNodes.Count > 0)
                {
                    VisibleContainerNodes.Clear();
                }
            }
            else
            {
                VisibleContainerNodes.ReplaceAll(flat);
            }
            VisibleContainerNodesRebuilt?.Invoke();
        }

        private void OnObservedContainerNodeStructureChanged(ContainerTreeNode _)
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    RebuildVisibleContainerNodesInternal();
                }
            });
        }

        public bool TryLoadMoreContainerNodes(ContainerTreeNode? loadMoreNode)
        {
            if (loadMoreNode == null || !loadMoreNode.IsLoadMoreNode)
            {
                return false;
            }

            bool isSearchLoadMore;
            bool canLoadMoreSearch;
            VirtualContainerTreeIndex? containerIndex;
            lock (_stateLock)
            {
                containerIndex = _containerIndex;
                isSearchLoadMore = ReferenceEquals(loadMoreNode, _activeContainerSearchLoadMoreNode);
                canLoadMoreSearch = isSearchLoadMore
                    && HasMoreContainerSearchMatchesLocked()
                    && !_isLoadingMoreContainerSearchMatches;
            }

            if (containerIndex == null)
            {
                return false;
            }

            if (isSearchLoadMore)
            {
                if (!canLoadMoreSearch)
                {
                    return false;
                }

                AssetStudio.AsyncTaskObserver.Observe(
                    TryLoadMoreContainerSearchMatchesAsync(),
                    "load-more-container-search-matches");
                return true;
            }

            if (loadMoreNode.Parent == null)
            {
                var nextPage = containerIndex.CreateRootNodes(loadMoreNode.NextPageStartIndex, HandleContainerFolderExpanded);
                if (nextPage.Count == 0)
                {
                    return false;
                }

                var updated = new List<ContainerTreeNode>(ContainerNodes.Count - 1 + nextPage.Count);
                for (var i = 0; i < ContainerNodes.Count; i++)
                {
                    if (!ReferenceEquals(ContainerNodes[i], loadMoreNode))
                    {
                        updated.Add(ContainerNodes[i]);
                    }
                }

                updated.AddRange(nextPage);
                ContainerNodes.ReplaceAll(updated);
                RebuildVisibleContainerNodesInternal();
                return true;
            }

            var parent = loadMoreNode.Parent;
            var nextChildren = containerIndex.LoadNextFolderPage(parent, loadMoreNode.NextPageStartIndex, HandleContainerFolderExpanded);
            if (nextChildren.Count == 0)
            {
                return false;
            }

            var mergedChildren = new List<ContainerTreeNode>(parent.Children.Count - 1 + nextChildren.Count);
            for (var i = 0; i < parent.Children.Count; i++)
            {
                if (!ReferenceEquals(parent.Children[i], loadMoreNode))
                {
                    mergedChildren.Add(parent.Children[i]);
                }
            }

            mergedChildren.AddRange(nextChildren);
            parent.ReplaceChildren(mergedChildren);
            RebuildVisibleContainerNodesInternal();
            return true;
        }

        public async Task<ContainerSearchResult> TryLoadMoreContainerSearchMatchesAsync(
            int additionalMatches = SceneHierarchyBuilderService.DefaultContainerSearchCap)
        {
            string query;
            int nextLimit;
            long loadMoreId;
            lock (_stateLock)
            {
                query = _activeContainerSearchQuery;
                var displayed = _activeContainerSearchDisplayedMatches;
                var total = _activeContainerSearchTotalMatches;
                if (string.IsNullOrEmpty(query) || displayed >= total)
                {
                    return new ContainerSearchResult();
                }

                var increment = additionalMatches > 0 ? additionalMatches : SceneHierarchyBuilderService.DefaultContainerSearchCap;
                nextLimit = (int)Math.Min(int.MaxValue, (long)displayed + increment);
                if (_isLoadingMoreContainerSearchMatches
                    && string.Equals(_loadingMoreContainerSearchQuery, query, StringComparison.Ordinal)
                    && _loadingMoreContainerSearchLimit == nextLimit)
                {
                    return new ContainerSearchResult();
                }

                _isLoadingMoreContainerSearchMatches = true;
                _loadingMoreContainerSearchQuery = query;
                _loadingMoreContainerSearchLimit = nextLimit;
                loadMoreId = ++_containerSearchLoadMoreId;
            }

            try
            {
                return await FilterContainersAsync(query, nextLimit).ConfigureAwait(true);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (loadMoreId == _containerSearchLoadMoreId)
                    {
                        _isLoadingMoreContainerSearchMatches = false;
                        _loadingMoreContainerSearchQuery = string.Empty;
                        _loadingMoreContainerSearchLimit = 0;
                    }
                }
            }
        }

        public async Task<ContainerSearchResult> FilterContainersAsync(
            string? query,
            int maxLeafMatches = SceneHierarchyBuilderService.DefaultContainerSearchCap)
        {
            VirtualContainerTreeIndex? indexSnapshot;
            lock (_stateLock)
            {
                indexSnapshot = _containerIndex;
            }

            var trimmed = query?.Trim() ?? string.Empty;

            CancelActiveContainerFilter();

            if (indexSnapshot == null || indexSnapshot.TotalAssetCount == 0)
            {
                return new ContainerSearchResult();
            }

            if (trimmed.Length == 0)
            {
                ClearContainerFilter();
                return new ContainerSearchResult
                {
                    RootNodes = ContainerNodes,
                    TotalMatchedAssets = indexSnapshot.TotalAssetCount,
                    DisplayedMatchedAssets = indexSnapshot.TotalAssetCount
                };
            }

            var cts = new CancellationTokenSource();
            long requestId;
            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(indexSnapshot, _containerIndex))
                {
                    cts.Dispose();
                    return new ContainerSearchResult();
                }
                _containerFilterCts = cts;
                requestId = ++_containerFilterRequestId;
            }

            ContainerSearchResult result;
            bool isCurrent = false;
            try
            {
                var token = cts.Token;
                _dispatchToUi(() =>
                {
                    lock (_stateLock)
                    {
                        if (_disposed || requestId != _containerFilterRequestId || !ReferenceEquals(indexSnapshot, _containerIndex))
                        {
                            return;
                        }

                        IsFilteringContainers = true;
                        SearchStatusText = $"Filtering containers for '{trimmed}'...";
                    }
                });

                result = await Task.Run(() => indexSnapshot.Search(trimmed, maxLeafMatches, token), token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return new ContainerSearchResult();
            }
            finally
            {
                lock (_stateLock)
                {
                    isCurrent = requestId == _containerFilterRequestId && ReferenceEquals(indexSnapshot, _containerIndex) && !_disposed;
                    if (ReferenceEquals(_containerFilterCts, cts))
                    {
                        _containerFilterCts = null;
                    }
                }
                cts.Dispose();
            }

            if (!isCurrent)
            {
                return new ContainerSearchResult();
            }

            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    if (_disposed || requestId != _containerFilterRequestId || !ReferenceEquals(indexSnapshot, _containerIndex))
                    {
                        return;
                    }

                    IsFilteringContainers = false;
                    if (result.RootNodes.Count == 0)
                    {
                        ClearActiveContainerSearchStateLocked();
                        if (ContainerNodes.Count > 0)
                        {
                            ContainerNodes.Clear();
                        }
                        SearchStatusText = $"No container match for '{trimmed}'.";
                        ModeSummaryText = $"0 matches for '{trimmed}'";
                    }
                    else
                    {
                        var hadMore = HasMoreContainerSearchMatchesLocked();
                        _activeContainerSearchQuery = trimmed;
                        _activeContainerSearchTotalMatches = result.TotalMatchedAssets;
                        _activeContainerSearchDisplayedMatches = result.DisplayedMatchedAssets;
                        if (result.WasTruncated)
                        {
                            var remaining = result.TotalMatchedAssets - result.DisplayedMatchedAssets;
                            var loadMore = new ContainerTreeNode(
                                name: string.Create(CultureInfo.InvariantCulture, $"Load more matches ({remaining:N0} remaining)"),
                                fullPath: string.Empty,
                                isFolder: false,
                                totalAssetCount: remaining,
                                isLoadMoreNode: true,
                                depth: 0,
                                nextPageStartIndex: result.DisplayedMatchedAssets);
                            _activeContainerSearchLoadMoreNode = loadMore;
                            var nodesWithLoadMore = new List<ContainerTreeNode>(result.RootNodes.Count + 1);
                            nodesWithLoadMore.AddRange(result.RootNodes);
                            nodesWithLoadMore.Add(loadMore);
                            ContainerNodes.ReplaceAll(nodesWithLoadMore);
                        }
                        else
                        {
                            _activeContainerSearchLoadMoreNode = null;
                            ContainerNodes.ReplaceAll(result.RootNodes);
                        }

                        if (hadMore != HasMoreContainerSearchMatchesLocked())
                        {
                            OnPropertyChanged(nameof(HasMoreContainerSearchMatches));
                        }

                        SearchStatusText = result.WasTruncated
                            ? string.Create(CultureInfo.InvariantCulture, $"Showing {result.DisplayedMatchedAssets:N0} of {result.TotalMatchedAssets:N0} container matches for '{trimmed}'.")
                            : string.Create(CultureInfo.InvariantCulture, $"Found {result.TotalMatchedAssets:N0} container {(result.TotalMatchedAssets == 1 ? "match" : "matches")} for '{trimmed}'.");
                        ModeSummaryText = result.WasTruncated
                            ? string.Create(CultureInfo.InvariantCulture, $"{result.DisplayedMatchedAssets:N0}/{result.TotalMatchedAssets:N0} matches")
                            : string.Create(CultureInfo.InvariantCulture, $"{result.TotalMatchedAssets:N0} {(result.TotalMatchedAssets == 1 ? "match" : "matches")}");
                    }
                    RebuildVisibleContainerNodesInternal();
                }
            });

            return result;
        }

        public void ClearContainerFilter()
        {
            long requestId;
            VirtualContainerTreeIndex? indexSnapshot;
            lock (_stateLock)
            {
                CancelActiveContainerFilterLocked();
                if (_disposed)
                {
                    return;
                }

                requestId = _containerFilterRequestId;
                indexSnapshot = _containerIndex;
            }

            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    if (_disposed || requestId != _containerFilterRequestId || !ReferenceEquals(indexSnapshot, _containerIndex))
                    {
                        return;
                    }

                    ClearActiveContainerSearchStateLocked();
                    IsFilteringContainers = false;
                    if (indexSnapshot == null || indexSnapshot.RootFolderCount == 0)
                    {
                        if (ContainerNodes.Count > 0)
                        {
                            ContainerNodes.Clear();
                        }
                    }
                    else
                    {
                        ContainerNodes.ReplaceAll(indexSnapshot.CreateRootNodes(0, HandleContainerFolderExpanded));
                    }

                    RebuildVisibleContainerNodesInternal();
                    UpdateModeSummaryText();
                }
            });
        }

        public void UpdateModeSummaryText()
        {
            if (IsContainersMode)
            {
                if (_containerIndex == null || _containerIndex.TotalAssetCount == 0)
                {
                    ModeSummaryText = string.Empty;
                    return;
                }

                var rootLabel = _containerIndex.RootFolderCount == 1 ? "root" : "roots";
                var assetLabel = _containerIndex.TotalAssetCount == 1 ? "asset" : "assets";
                ModeSummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_containerIndex.RootFolderCount:N0} {rootLabel} • {_containerIndex.TotalAssetCount:N0} {assetLabel}");
                return;
            }

            if (_rootNodesSource.Count == 0)
            {
                ModeSummaryText = _isLazyMode ? "No scenes detected — try Containers" : string.Empty;
                return;
            }

            if (_isLazyMode)
            {
                var sceneLabel = _rootNodesSource.Count == 1 ? "scene" : "scenes";
                ModeSummaryText = _realGeometrySceneCount >= 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{_rootNodesSource.Count:N0} {sceneLabel} ({_realGeometrySceneCount:N0} 3D) • Lazy")
                    : string.Create(CultureInfo.InvariantCulture, $"{_rootNodesSource.Count:N0} {sceneLabel} • Lazy");
                return;
            }

            var rootWord = _rootNodesSource.Count == 1 ? "root" : "roots";
            ModeSummaryText = string.Create(CultureInfo.InvariantCulture, $"{_rootNodesSource.Count:N0} {rootWord}");
        }

        /// <summary>
        /// Synchronizes the backing root list reference without rebuilding <see cref="Nodes"/> if unchanged.
        /// Used by <see cref="MainWindow"/> when <c>sceneTreeNodes</c> is managed by code-behind.
        /// </summary>
        internal void BindRootNodesReference(IReadOnlyList<GameObjectNode>? roots)
        {
            var effectiveRoots = roots ?? Array.Empty<GameObjectNode>();
            lock (_stateLock)
            {
                var sameReference = ReferenceEquals(_rootNodesSource, effectiveRoots);
                var sameCount = _totalRootCount == effectiveRoots.Count;
                _rootNodesSource = effectiveRoots;
                TotalRootCount = effectiveRoots.Count;

                if (!sameReference || !sameCount)
                {
                    Interlocked.Increment(ref _treeStructureVersion);
                    _searchSession.NotifyStructureChanged();
                    _appliedMatches = null;
                    _activeOrCachedQuery = null;
                    _nextMatchZeroBasedIndex = 0;
                    MatchCount = 0;
                    CurrentMatchIndex = 0;
                    CurrentMatchNode = null;
                }
            }
        }

        public bool TryGetCachedMatches(string query, out GameObjectNode[] matches)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                matches = Array.Empty<GameObjectNode>();
                return false;
            }

            IReadOnlyList<GameObjectNode> rootsSnapshot;
            long sessionVersionSnapshot;
            lock (_stateLock)
            {
                rootsSnapshot = _rootNodesSource;
                sessionVersionSnapshot = _searchSession.CurrentStructureVersion;
            }

            return _searchSession.TryGetCached(rootsSnapshot, query.Trim(), sessionVersionSnapshot, out matches);
        }

        public Task<GameObjectNode?> SearchNextAsync(string? query = null)
        {
            return SearchAndCycleAsync(query, stepDirection: +1);
        }

        public Task<GameObjectNode?> SearchPreviousAsync(string? query = null)
        {
            return SearchAndCycleAsync(query, stepDirection: -1);
        }

        private async Task<GameObjectNode?> SearchAndCycleAsync(string? query, int stepDirection)
        {
            string trimmedQuery;
            IReadOnlyList<GameObjectNode> rootsSnapshot;
            long structureVersionSnapshot;
            long sessionVersionSnapshot;

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return null;
                }
                _wasLastSearchSuperseded = false;
                if (query != null)
                {
                    var normalized = query;
                    trimmedQuery = normalized.Trim();
                    if (!string.Equals(trimmedQuery, _activeOrCachedQuery, StringComparison.Ordinal))
                    {
                        _appliedMatches = null;
                        _nextMatchZeroBasedIndex = 0;
                        MatchCount = 0;
                        CurrentMatchIndex = 0;
                        CurrentMatchNode = null;
                    }

                    _activeOrCachedQuery = trimmedQuery;
                    _suppressQueryInvalidation = true;
                    try
                    {
                        SearchQuery = normalized;
                    }
                    finally
                    {
                        _suppressQueryInvalidation = false;
                    }
                }
                else
                {
                    trimmedQuery = _searchQuery.Trim();
                    _activeOrCachedQuery = trimmedQuery;
                }

                rootsSnapshot = _rootNodesSource;
                structureVersionSnapshot = Volatile.Read(ref _treeStructureVersion);
                sessionVersionSnapshot = _searchSession.CurrentStructureVersion;
                TotalRootCount = rootsSnapshot.Count;
            }

            if (string.IsNullOrEmpty(trimmedQuery))
            {
                return null;
            }

            if (!_searchSession.TryGetCached(rootsSnapshot, trimmedQuery, sessionVersionSnapshot, out var matches))
            {
                _dispatchToUi(() =>
                {
                    lock (_stateLock)
                    {
                        if (_disposed
                            || structureVersionSnapshot != Volatile.Read(ref _treeStructureVersion)
                            || sessionVersionSnapshot != _searchSession.CurrentStructureVersion
                            || !ReferenceEquals(rootsSnapshot, _rootNodesSource)
                            || !string.Equals(trimmedQuery, _searchQuery.Trim(), StringComparison.Ordinal))
                        {
                            return;
                        }

                        IsSearching = true;
                        SearchStatusText = $"Searching scene hierarchy for '{trimmedQuery}'...";
                    }
                });

                GameObjectNode[]? searched;
                try
                {
                    searched = await _searchSession.SearchAsync(rootsSnapshot, trimmedQuery, sessionVersionSnapshot).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _dispatchToUi(() =>
                    {
                        lock (_stateLock)
                        {
                            if (_disposed)
                            {
                                return;
                            }
                            IsSearching = _searchSession.IsSearching;
                            SearchStatusText = $"Scene hierarchy search failed: {ex.Message}";
                        }
                    });
                    return null;
                }

                var isStillCurrent = false;
                lock (_stateLock)
                {
                    isStillCurrent = searched != null
                        && !_disposed
                        && structureVersionSnapshot == Volatile.Read(ref _treeStructureVersion)
                        && sessionVersionSnapshot == _searchSession.CurrentStructureVersion
                        && ReferenceEquals(rootsSnapshot, _rootNodesSource)
                        && rootsSnapshot.Count == _rootNodesSource.Count
                        && string.Equals(trimmedQuery, _searchQuery.Trim(), StringComparison.Ordinal);

                    if (!isStillCurrent)
                    {
                        _wasLastSearchSuperseded = true;
                        if (!_searchSession.IsSearching)
                        {
                            IsSearching = false;
                        }
                        return null;
                    }
                }

                matches = searched!;
            }

            GameObjectNode? selectedMatch = null;
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    if (_disposed
                        || structureVersionSnapshot != Volatile.Read(ref _treeStructureVersion)
                        || sessionVersionSnapshot != _searchSession.CurrentStructureVersion
                        || !ReferenceEquals(rootsSnapshot, _rootNodesSource)
                        || rootsSnapshot.Count != _rootNodesSource.Count
                        || !string.Equals(trimmedQuery, _searchQuery.Trim(), StringComparison.Ordinal))
                    {
                        _wasLastSearchSuperseded = true;
                        if (!_searchSession.IsSearching)
                        {
                            IsSearching = false;
                        }
                        selectedMatch = null;
                        return;
                    }

                    IsSearching = false;
                    ApplyMatchesLocked(matches, trimmedQuery);

                    if (matches.Length == 0)
                    {
                        SearchStatusText = $"No scene hierarchy match for '{trimmedQuery}'.";
                        selectedMatch = null;
                        return;
                    }

                    int targetIndex;
                    if (stepDirection >= 0)
                    {
                        if (_nextMatchZeroBasedIndex >= matches.Length || _nextMatchZeroBasedIndex < 0)
                        {
                            _nextMatchZeroBasedIndex = 0;
                        }

                        targetIndex = _nextMatchZeroBasedIndex;
                        _nextMatchZeroBasedIndex = targetIndex + 1;
                    }
                    else
                    {
                        if (_currentMatchIndex <= 0)
                        {
                            targetIndex = matches.Length - 1;
                        }
                        else
                        {
                            targetIndex = (_currentMatchIndex - 2 + matches.Length) % matches.Length;
                        }

                        _nextMatchZeroBasedIndex = (targetIndex + 1) % matches.Length;
                    }

                    var node = matches[targetIndex];
                    _suppressVisibleRebuild = true;
                    try
                    {
                        node.ExpandAncestors();
                    }
                    finally
                    {
                        _suppressVisibleRebuild = false;
                    }
                    RebuildVisibleNodesInternal();
                    CurrentMatchNode = node;
                    SelectedNode = node;
                    CurrentMatchIndex = targetIndex + 1;
                    SearchStatusText = $"Scene hierarchy match {CurrentMatchIndex}/{matches.Length}: {node.Name}";
                    selectedMatch = node;
                }
            });

            return selectedMatch;
        }

        private void ApplyMatchesLocked(GameObjectNode[] matches, string query)
        {
            _activeOrCachedQuery = query;
            if (ReferenceEquals(matches, _appliedMatches))
            {
                return;
            }

            _appliedMatches = matches;
            _nextMatchZeroBasedIndex = 0;
            MatchCount = matches.Length;
            if (matches.Length == 0)
            {
                CurrentMatchIndex = 0;
                CurrentMatchNode = null;
            }
        }

        public bool SelectNode(GameObjectNode? node, bool expandAncestors = true)
        {
            if (node == null)
            {
                SelectedNode = null;
                return false;
            }

            if (expandAncestors)
            {
                _suppressVisibleRebuild = true;
                try
                {
                    node.ExpandAncestors();
                }
                finally
                {
                    _suppressVisibleRebuild = false;
                }
                RebuildVisibleNodes();
            }

            SelectedNode = node;
            return true;
        }

        public bool TryNavigateToAssetNode(AssetItem? item)
        {
            if (item?.TreeNode == null)
            {
                SearchStatusText = "Selected asset has no scene hierarchy node.";
                return false;
            }

            _suppressVisibleRebuild = true;
            try
            {
                item.TreeNode.ExpandAncestors();
            }
            finally
            {
                _suppressVisibleRebuild = false;
            }
            RebuildVisibleNodes();
            SelectedNode = item.TreeNode;
            return true;
        }

        public void ExpandSelectedSubtree()
        {
            var root = _selectedNode;
            if (root == null || root.IsPlaceholder)
            {
                return;
            }

            if (root.IsLazySceneRoot && !root.IsSceneLoaded)
            {
                root.IsExpanded = true;
                return;
            }

            const int maxNodesToExpand = 2000;
            var expanded = 0;
            _suppressVisibleRebuild = true;
            try
            {
                var stack = new Stack<GameObjectNode>();
                stack.Push(root);
                while (stack.Count > 0 && expanded < maxNodesToExpand)
                {
                    var current = stack.Pop();
                    if (current.IsPlaceholder)
                    {
                        continue;
                    }

                    if (current.ChildCount > 0)
                    {
                        current.IsExpanded = true;
                        expanded++;
                        var children = current.Children;
                        for (var i = children.Count - 1; i >= 0; i--)
                        {
                            var child = children[i];
                            if (!child.IsPlaceholder && (!child.IsLazySceneRoot || child.IsSceneLoaded))
                            {
                                stack.Push(child);
                            }
                        }
                    }
                }
            }
            finally
            {
                _suppressVisibleRebuild = false;
            }
            RebuildVisibleNodes();
        }

        public void CollapseSelectedSubtree()
        {
            var root = _selectedNode;
            if (root == null || root.IsPlaceholder)
            {
                return;
            }

            _suppressVisibleRebuild = true;
            try
            {
                var stack = new Stack<GameObjectNode>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    current.IsExpanded = false;
                    var children = current.Children;
                    for (var i = 0; i < children.Count; i++)
                    {
                        stack.Push(children[i]);
                    }
                }
            }
            finally
            {
                _suppressVisibleRebuild = false;
            }
            RebuildVisibleNodes();
        }

        public void InvalidateSearchCache()
        {
            lock (_stateLock)
            {
                InvalidateSearchStateLocked(clearStatus: false);
            }
        }

        public void ClearSearch()
        {
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    _suppressQueryInvalidation = true;
                    try
                    {
                        SearchQuery = string.Empty;
                    }
                    finally
                    {
                        _suppressQueryInvalidation = false;
                    }

                    InvalidateSearchStateLocked(clearStatus: true);
                }

                if (IsContainersMode && _containerIndex != null)
                {
                    ClearContainerFilter();
                }
            });
        }

        public void Reset()
        {
            CancelActiveContainerFilter();
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    _suppressQueryInvalidation = true;
                    try
                    {
                        SearchQuery = string.Empty;
                    }
                    finally
                    {
                        _suppressQueryInvalidation = false;
                    }

                    _rootNodesSource = Array.Empty<GameObjectNode>();
                    Interlocked.Increment(ref _treeStructureVersion);
                    _containerIndex = null;
                    ClearActiveContainerSearchStateLocked();
                    _realGeometrySceneCount = 0;
                    InvalidateSearchStateLocked(clearStatus: true);
                    if (Nodes.Count > 0)
                    {
                        Nodes.Clear();
                    }

                    foreach (var oldNode in _observedVisibleNodes)
                    {
                        oldNode.ExpansionChanged -= OnObservedNodeExpansionChanged;
                        oldNode.ChildrenChanged -= OnObservedNodeChildrenChanged;
                    }
                    _observedVisibleNodes.Clear();
                    if (VisibleNodes.Count > 0)
                    {
                        VisibleNodes.Clear();
                    }

                    foreach (var oldContainer in _observedVisibleContainerNodes)
                    {
                        oldContainer.ExpansionChanged -= OnObservedContainerNodeStructureChanged;
                        oldContainer.ChildrenChanged -= OnObservedContainerNodeStructureChanged;
                    }
                    _observedVisibleContainerNodes.Clear();
                    if (VisibleContainerNodes.Count > 0)
                    {
                        VisibleContainerNodes.Clear();
                    }

                    if (ContainerNodes.Count > 0)
                    {
                        ContainerNodes.Clear();
                    }

                    if (SetProperty(ref _activeMode, SceneHierarchyViewMode.Scenes, nameof(ActiveMode)))
                    {
                        OnPropertyChanged(nameof(IsScenesMode));
                        OnPropertyChanged(nameof(IsContainersMode));
                        OnPropertyChanged(nameof(SearchPlaceholderText));
                    }

                    IsLazyMode = false;
                    CanRefresh = false;
                    IsFilteringContainers = false;
                    ModeSummaryText = string.Empty;
                    TotalRootCount = 0;
                    SelectedNode = null;
                    SelectedContainerNode = null;
                }
            });
        }

        public void ClearHandlers()
        {
            ModeActivatedAsync = null;
            ExpandLazySceneHandlerAsync = null;
            RefreshHandlerAsync = null;
            ExportSelectedSceneHandlerAsync = null;
            ExportSelectedSceneUnityProjectHandlerAsync = null;
            ExportSelectedSceneUnityPackageHandlerAsync = null;
            PreviewSelectedScene3DHandlerAsync = null;
            PreviewSelectedUiHandlerAsync = null;
            PreviewSelectedParticlesHandlerAsync = null;
            ShowContainerAssetInListHandlerAsync = null;
            CopyContainerPathHandlerAsync = null;
            ExportContainerAssetHandlerAsync = null;
        }

        private Task ExecuteRefreshAsync()
        {
            return RefreshHandlerAsync != null ? RefreshHandlerAsync() : Task.CompletedTask;
        }

        private Task ExecuteLoadSelectedSceneAsync()
        {
            var target = _selectedNode;
            if (target == null || !target.IsLazySceneRoot || target.IsSceneLoaded || target.IsSceneLoading)
            {
                return Task.CompletedTask;
            }

            if (ExpandLazySceneHandlerAsync != null)
            {
                target.IsExpanded = true;
                return ExpandLazySceneHandlerAsync(target);
            }

            target.IsExpanded = true;
            return Task.CompletedTask;
        }

        private Task ExecuteExportSelectedSceneAsync()
        {
            return ExportSelectedSceneHandlerAsync != null
                ? ExportSelectedSceneHandlerAsync(_selectedNode)
                : Task.CompletedTask;
        }

        private Task ExecuteExportSelectedSceneUnityProjectAsync()
        {
            return ExportSelectedSceneUnityProjectHandlerAsync != null
                ? ExportSelectedSceneUnityProjectHandlerAsync(_selectedNode)
                : Task.CompletedTask;
        }

        private Task ExecuteExportSelectedSceneUnityPackageAsync()
        {
            return ExportSelectedSceneUnityPackageHandlerAsync != null
                ? ExportSelectedSceneUnityPackageHandlerAsync(_selectedNode)
                : Task.CompletedTask;
        }

        private Task ExecutePreviewSelectedScene3DAsync()
        {
            return PreviewSelectedScene3DHandlerAsync != null
                ? PreviewSelectedScene3DHandlerAsync(_selectedNode, true)
                : Task.CompletedTask;
        }

        private Task ExecutePreviewSelectedSubtree3DAsync()
        {
            return PreviewSelectedScene3DHandlerAsync != null
                ? PreviewSelectedScene3DHandlerAsync(_selectedNode, false)
                : Task.CompletedTask;
        }

        private Task ExecutePreviewSelectedUiAsync()
        {
            return PreviewSelectedUiHandlerAsync != null
                ? PreviewSelectedUiHandlerAsync(_selectedNode)
                : Task.CompletedTask;
        }

        private Task ExecutePreviewSelectedParticlesAsync()
        {
            return PreviewSelectedParticlesHandlerAsync != null
                ? PreviewSelectedParticlesHandlerAsync(_selectedNode)
                : Task.CompletedTask;
        }

        private Task ExecuteShowSelectedContainerInAssetListAsync()
        {
            return ShowContainerAssetInListHandlerAsync != null
                ? ShowContainerAssetInListHandlerAsync(_selectedContainerNode)
                : Task.CompletedTask;
        }

        private Task ExecuteCopySelectedContainerPathAsync()
        {
            return CopyContainerPathHandlerAsync != null
                ? CopyContainerPathHandlerAsync(_selectedContainerNode)
                : Task.CompletedTask;
        }

        private Task ExecuteExportSelectedContainerAssetAsync()
        {
            return ExportContainerAssetHandlerAsync != null
                ? ExportContainerAssetHandlerAsync(_selectedContainerNode)
                : Task.CompletedTask;
        }

        public void Dispose()
        {
            bool shouldDisposeSearchSession;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CancelActiveContainerFilterLocked();
                shouldDisposeSearchSession = _ownsSearchSession;
            }

            if (shouldDisposeSearchSession)
            {
                _searchSession.Dispose();
            }
        }

        private void CancelActiveContainerFilter()
        {
            lock (_stateLock)
            {
                CancelActiveContainerFilterLocked();
            }
        }

        private void ClearActiveContainerSearchStateLocked()
        {
            var hadMore = HasMoreContainerSearchMatchesLocked();
            _activeContainerSearchQuery = string.Empty;
            _activeContainerSearchTotalMatches = 0;
            _activeContainerSearchDisplayedMatches = 0;
            _activeContainerSearchLoadMoreNode = null;
            _isLoadingMoreContainerSearchMatches = false;
            _loadingMoreContainerSearchQuery = string.Empty;
            _loadingMoreContainerSearchLimit = 0;
            if (hadMore)
            {
                OnPropertyChanged(nameof(HasMoreContainerSearchMatches));
            }
        }

        private void CancelActiveContainerFilterLocked()
        {
            _containerFilterRequestId++;
            var cts = _containerFilterCts;
            _containerFilterCts = null;
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private void InvalidateSearchStateLocked(bool clearStatus)
        {
            _searchSession.Invalidate();
            _appliedMatches = null;
            _activeOrCachedQuery = null;
            _nextMatchZeroBasedIndex = 0;
            _wasLastSearchSuperseded = false;
            IsSearching = false;
            MatchCount = 0;
            CurrentMatchIndex = 0;
            CurrentMatchNode = null;
            if (clearStatus)
            {
                SearchStatusText = string.Empty;
            }
        }
    }
}
