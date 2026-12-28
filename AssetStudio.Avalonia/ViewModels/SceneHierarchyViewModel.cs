using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels
{
    internal sealed class SceneProjectGroup(string directory) : GameObjectNode
    {
        public string Directory { get; } = directory;
    }

    public sealed class SceneHierarchyViewModel : ViewModelBase, IDisposable
    {
        private IReadOnlyList<GameObjectNode>? _projectGroups;
        private readonly Action<Action> _dispatchToUi;
        private readonly SceneTreeSearchSession _searchSession;
        private readonly bool _ownsSearchSession;
        private readonly object _stateLock = new();
        private bool _disposed;
        private readonly HashSet<GameObjectNode> _observedVisibleNodes = new(ReferenceEqualityComparer.Instance);
        private List<GameObjectNode>? _flatVisibleScratch = new();
        private Stack<GameObjectNode>? _visibleTraversalScratch = new();
        private readonly HashSet<ContainerTreeNode> _observedVisibleContainerNodes = new(ReferenceEqualityComparer.Instance);
        private List<ContainerTreeNode>? _flatVisibleContainerScratch = new();
        private Stack<ContainerTreeNode>? _visibleContainerTraversalScratch = new();
        private volatile bool _suppressVisibleRebuild;
        private volatile bool _suppressVisibleContainerRebuild;
        private bool _lastVisibleNodesUpdateWasIncremental;
        private bool _lastVisibleContainerNodesUpdateWasIncremental;
        private bool _preferAsyncContainerMaterialization;
        private CancellationTokenSource? _containerMaterializationCts;
        private long _containerMaterializationGeneration;
        private CancellationTokenSource? _subtreeExpandCts;
        private long _subtreeExpandGeneration;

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
        private int _suppressSearchInvalidationDepth;
        private long _matchNavigationGeneration;
        private CancellationTokenSource? _matchHydrationCts;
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

        public bool LastVisibleNodesUpdateWasIncremental => _lastVisibleNodesUpdateWasIncremental;
        public bool LastVisibleContainerNodesUpdateWasIncremental => _lastVisibleContainerNodesUpdateWasIncremental;

        public bool PreferAsyncContainerMaterialization
        {
            get => _preferAsyncContainerMaterialization;
            set => _preferAsyncContainerMaterialization = value;
        }

        public bool ContainsVisibleNode(GameObjectNode? node)
        {
            if (node == null)
            {
                return false;
            }

            lock (_stateLock)
            {
                return _observedVisibleNodes.Contains(node);
            }
        }

        public bool ContainsVisibleContainerNode(ContainerTreeNode? node)
        {
            if (node == null)
            {
                return false;
            }

            lock (_stateLock)
            {
                return _observedVisibleContainerNodes.Contains(node);
            }
        }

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
        internal Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>>? NonResidentSceneSearchResolver
        {
            get => _searchSession.NonResidentSceneResolver;
            set => _searchSession.SetNonResidentSceneResolver(value);
        }
        internal Func<NonResidentSceneSearchMatch, CancellationToken, Task<GameObjectNode?>>? ResolveNonResidentMatchForSelectionAsync { get; set; }
        internal Action<GameObjectNode, NonResidentSceneSearchMatch>? NonResidentMatchSelectedHandler { get; set; }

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
                CancellationTokenSource? canceledExpand;
                CancellationTokenSource? canceledHydration;
                lock (_stateLock)
                {
                    canceledExpand = DetachSubtreeExpandCtsLocked();
                    canceledHydration = DetachMatchHydrationCtsLocked();
                    _rootNodesSource = effectiveRoots;
                    Interlocked.Increment(ref _treeStructureVersion);
                    _realGeometrySceneCount = realGeometrySceneCount;
                    InvalidateSearchStateLocked(clearStatus: true);
                }

                CancelAndDisposeCts(canceledExpand);
                CancelCtsOnly(canceledHydration);
                IsLazyMode = isLazyMode;
                bool prevSuppress = _suppressVisibleRebuild;
                _suppressVisibleRebuild = true;
                try
                {
                    _projectGroups = GroupSceneRoots(effectiveRoots, _projectGroups);
                }
                finally
                {
                    _suppressVisibleRebuild = prevSuppress;
                }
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
            });
        }

        private static IReadOnlyList<GameObjectNode>? GroupSceneRoots(
            IReadOnlyList<GameObjectNode> roots, IReadOnlyList<GameObjectNode>? previous)
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var previousState = new Dictionary<string, bool>(comparer);
            if (previous != null)
            {
                for (int i = 0; i < previous.Count; i++)
                {
                    if (previous[i] is SceneProjectGroup header)
                    {
                        previousState[header.Directory] = header.IsExpanded;
                        header.ReplaceChildren(Array.Empty<GameObjectNode>());
                    }
                }
            }

            for (int i = 0; i < roots.Count; i++)
            {
                if (roots[i].Parent is SceneProjectGroup foreignGroup)
                {
                    foreignGroup.ReplaceChildren(Array.Empty<GameObjectNode>());
                }
            }

            if (roots.Count < 2) return null;
            var groups = new Dictionary<string, List<GameObjectNode>>(comparer);
            foreach (var root in roots)
            {
                string? source = root.LazyScene?.OriginalPath ?? root.GameObject?.assetsFile?.originalPath
                    ?? (root.ChildCount > 0 ? root.Children[0].GameObject?.assetsFile?.originalPath : null);
                string key = UnityPlayerScope.GetDataDirectory(source) ?? string.Empty;
                if (!groups.TryGetValue(key, out var list))
                    groups.Add(key, list = new());
                list.Add(root);
            }

            if (groups.Count < 2) return null;
            var result = new List<GameObjectNode>(groups.Count);
            var keys = new List<string>(groups.Keys);
            var names = new HashSet<string>(comparer);
            var duplicates = new HashSet<string>(comparer);
            foreach (var key in keys)
            {
                string name = System.IO.Path.GetFileName(key);
                if (!names.Add(name)) duplicates.Add(name);
            }
            keys.Sort(comparer);
            foreach (var key in keys)
            {
                var scenes = groups[key];
                var group = new SceneProjectGroup(key)
                {
                    IsExpanded = !previousState.TryGetValue(key, out bool expanded) || expanded,
                    IsPlaceholder = true,
                    Name = key.Length == 0 ? "Other files" : (duplicates.Contains(System.IO.Path.GetFileName(key)) ? key : System.IO.Path.GetFileName(key)),
                    Subtitle = scenes.Count == 1 ? "(1 scene)" : $"({scenes.Count} scenes)"
                };
                foreach (var scene in scenes) group.AddChild(scene);
                result.Add(group);
            }
            return result;
        }

        public void RebuildVisibleNodes()
        {
            _dispatchToUi(RebuildVisibleNodesInternal);
        }

        private void RebuildVisibleNodesInternal()
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            GameObjectNode[] oldObservedSnapshot;
            List<GameObjectNode> flat;
            Stack<GameObjectNode> stack;
            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleRebuild)
                {
                    return;
                }

                oldObservedSnapshot = _observedVisibleNodes.Count > 0
                    ? SnapshotNodes(_observedVisibleNodes)
                    : Array.Empty<GameObjectNode>();
                _observedVisibleNodes.Clear();

                flat = _flatVisibleScratch ?? new List<GameObjectNode>(Math.Max(Nodes.Count, 16));
                stack = _visibleTraversalScratch ?? new Stack<GameObjectNode>();
                _flatVisibleScratch = null;
                _visibleTraversalScratch = null;
            }

            for (var i = 0; i < oldObservedSnapshot.Length; i++)
            {
                var oldNode = oldObservedSnapshot[i];
                oldNode.ExpansionChanged -= OnObservedNodeExpansionChanged;
                oldNode.ChildrenChanged -= OnObservedNodeChildrenChanged;
            }

            flat.Clear();
            stack.Clear();
            var lastCount = 0;
            try
            {
                var seen = new HashSet<GameObjectNode>(Math.Max(Nodes.Count, 16), ReferenceEqualityComparer.Instance);
                if (flat.Capacity < Nodes.Count)
                {
                    flat.Capacity = Nodes.Count;
                }

                IReadOnlyList<GameObjectNode> displayedRoots = _projectGroups ?? Nodes;
                for (var i = displayedRoots.Count - 1; i >= 0; i--)
                {
                    stack.Push(displayedRoots[i]);
                }

                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    if (!seen.Add(node))
                    {
                        continue;
                    }

                    flat.Add(node);
                    if (node.IsExpanded && node.ChildCount > 0)
                    {
                        var children = node.Children;
                        for (var c = children.Count - 1; c >= 0; c--)
                        {
                            stack.Push(children[c]);
                        }
                    }
                }

                lastCount = flat.Count;
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    for (var i = 0; i < flat.Count; i++)
                    {
                        _observedVisibleNodes.Add(flat[i]);
                    }
                }

                _lastVisibleNodesUpdateWasIncremental = false;
                VisibleNodesRebuilding?.Invoke();
                try
                {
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

                    for (var i = 0; i < flat.Count; i++)
                    {
                        var node = flat[i];
                        node.ExpansionChanged += OnObservedNodeExpansionChanged;
                        node.ChildrenChanged += OnObservedNodeChildrenChanged;
                    }
                }
                finally
                {
                    VisibleNodesRebuilt?.Invoke();
                }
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

                lock (_stateLock)
                {
                    _flatVisibleScratch ??= flat;
                    _visibleTraversalScratch ??= stack;
                }
            }
        }

        private void ApplyIncrementalNodeExpansion(GameObjectNode node)
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleRebuild || !_observedVisibleNodes.Contains(node))
                {
                    return;
                }
            }

            var nodeIndex = FindVisibleNodeIndex(node);
            if (nodeIndex < 0 || !node.IsExpanded || node.ChildCount == 0)
            {
                return;
            }

            if (nodeIndex + 1 < VisibleNodes.Count && VisibleNodes[nodeIndex + 1].Depth > node.Depth)
            {
                return;
            }

            List<GameObjectNode> added;
            Stack<GameObjectNode> stack;
            lock (_stateLock)
            {
                added = _flatVisibleScratch ?? new List<GameObjectNode>(node.ChildCount);
                stack = _visibleTraversalScratch ?? new Stack<GameObjectNode>(node.ChildCount);
                _flatVisibleScratch = null;
                _visibleTraversalScratch = null;
            }

            added.Clear();
            stack.Clear();
            var lastCount = 0;
            try
            {
                CollectVisibleDescendants(node, added, stack);
                if (added.Count == 0)
                {
                    return;
                }

                lock (_stateLock)
                {
                    if (_disposed || !_observedVisibleNodes.Contains(node))
                    {
                        return;
                    }

                    var write = 0;
                    for (var i = 0; i < added.Count; i++)
                    {
                        var candidate = added[i];
                        if (_observedVisibleNodes.Add(candidate))
                        {
                            added[write++] = candidate;
                        }
                    }

                    if (write < added.Count)
                    {
                        added.RemoveRange(write, added.Count - write);
                    }
                }

                lastCount = added.Count;
                if (lastCount == 0)
                {
                    return;
                }

                _lastVisibleNodesUpdateWasIncremental = true;
                VisibleNodesRebuilding?.Invoke();
                try
                {
                    VisibleNodes.InsertRange(nodeIndex + 1, added);
                    for (var i = 0; i < added.Count; i++)
                    {
                        var addedNode = added[i];
                        addedNode.ExpansionChanged += OnObservedNodeExpansionChanged;
                        addedNode.ChildrenChanged += OnObservedNodeChildrenChanged;
                    }
                }
                finally
                {
                    VisibleNodesRebuilt?.Invoke();
                }
            }
            finally
            {
                added.Clear();
                stack.Clear();
                if (added.Capacity > 65536 && added.Capacity > lastCount * 4)
                {
                    added.TrimExcess();
                    stack.TrimExcess();
                }

                lock (_stateLock)
                {
                    _flatVisibleScratch ??= added;
                    _visibleTraversalScratch ??= stack;
                }
            }
        }

        private void ApplyIncrementalNodeCollapse(GameObjectNode node)
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleRebuild)
                {
                    return;
                }
            }

            var nodeIndex = FindVisibleNodeIndex(node);
            if (nodeIndex < 0)
            {
                return;
            }

            var endIndex = FindSubtreeEndIndex(VisibleNodes, nodeIndex, node.Depth);
            var removeCount = endIndex - (nodeIndex + 1);
            if (removeCount <= 0)
            {
                return;
            }

            var removed = new GameObjectNode[removeCount];
            for (var i = 0; i < removeCount; i++)
            {
                removed[i] = VisibleNodes[nodeIndex + 1 + i];
            }

            lock (_stateLock)
            {
                for (var i = 0; i < removed.Length; i++)
                {
                    _observedVisibleNodes.Remove(removed[i]);
                }
            }

            for (var i = 0; i < removed.Length; i++)
            {
                var removedNode = removed[i];
                removedNode.ExpansionChanged -= OnObservedNodeExpansionChanged;
                removedNode.ChildrenChanged -= OnObservedNodeChildrenChanged;
            }

            _lastVisibleNodesUpdateWasIncremental = true;
            VisibleNodesRebuilding?.Invoke();
            try
            {
                VisibleNodes.RemoveRange(nodeIndex + 1, removeCount);
            }
            finally
            {
                VisibleNodesRebuilt?.Invoke();
            }
        }

        private void ApplyIncrementalNodeSubtreeReplace(GameObjectNode node)
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleRebuild || !_observedVisibleNodes.Contains(node))
                {
                    return;
                }
            }

            var nodeIndex = FindVisibleNodeIndex(node);
            if (nodeIndex < 0)
            {
                return;
            }

            var endIndex = FindSubtreeEndIndex(VisibleNodes, nodeIndex, node.Depth);
            var removeCount = endIndex - (nodeIndex + 1);
            var removed = removeCount > 0 ? new GameObjectNode[removeCount] : Array.Empty<GameObjectNode>();
            for (var i = 0; i < removeCount; i++)
            {
                removed[i] = VisibleNodes[nodeIndex + 1 + i];
            }

            List<GameObjectNode> added;
            Stack<GameObjectNode> stack;
            lock (_stateLock)
            {
                added = _flatVisibleScratch ?? new List<GameObjectNode>(Math.Max(node.ChildCount, 16));
                stack = _visibleTraversalScratch ?? new Stack<GameObjectNode>(Math.Max(node.ChildCount, 16));
                _flatVisibleScratch = null;
                _visibleTraversalScratch = null;
            }

            added.Clear();
            stack.Clear();
            var lastCount = 0;
            try
            {
                if (node.IsExpanded && node.ChildCount > 0)
                {
                    CollectVisibleDescendants(node, added, stack);
                }

                if (removeCount == 0 && added.Count == 0)
                {
                    return;
                }

                lock (_stateLock)
                {
                    for (var i = 0; i < removed.Length; i++)
                    {
                        _observedVisibleNodes.Remove(removed[i]);
                    }

                    var write = 0;
                    for (var i = 0; i < added.Count; i++)
                    {
                        var candidate = added[i];
                        if (_observedVisibleNodes.Add(candidate))
                        {
                            added[write++] = candidate;
                        }
                    }

                    if (write < added.Count)
                    {
                        added.RemoveRange(write, added.Count - write);
                    }
                }

                for (var i = 0; i < removed.Length; i++)
                {
                    var removedNode = removed[i];
                    removedNode.ExpansionChanged -= OnObservedNodeExpansionChanged;
                    removedNode.ChildrenChanged -= OnObservedNodeChildrenChanged;
                }

                lastCount = added.Count;
                _lastVisibleNodesUpdateWasIncremental = true;
                VisibleNodesRebuilding?.Invoke();
                try
                {
                    if (removeCount > 0)
                    {
                        VisibleNodes.RemoveRange(nodeIndex + 1, removeCount);
                    }

                    if (lastCount > 0)
                    {
                        VisibleNodes.InsertRange(nodeIndex + 1, added);
                        for (var i = 0; i < added.Count; i++)
                        {
                            var addedNode = added[i];
                            addedNode.ExpansionChanged += OnObservedNodeExpansionChanged;
                            addedNode.ChildrenChanged += OnObservedNodeChildrenChanged;
                        }
                    }
                }
                finally
                {
                    VisibleNodesRebuilt?.Invoke();
                }
            }
            finally
            {
                added.Clear();
                stack.Clear();
                if (added.Capacity > 65536 && added.Capacity > lastCount * 4)
                {
                    added.TrimExcess();
                    stack.TrimExcess();
                }

                lock (_stateLock)
                {
                    _flatVisibleScratch ??= added;
                    _visibleTraversalScratch ??= stack;
                }
            }
        }

        private static void CollectVisibleDescendants(
            GameObjectNode parent,
            List<GameObjectNode> output,
            Stack<GameObjectNode> stack)
        {
            var rootChildren = parent.Children;
            if (rootChildren.Count == 0)
            {
                return;
            }

            var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance) { parent };
            for (var c = rootChildren.Count - 1; c >= 0; c--)
            {
                stack.Push(rootChildren[c]);
            }

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!visited.Add(current))
                {
                    continue;
                }

                output.Add(current);
                if (current.IsExpanded && current.ChildCount > 0)
                {
                    var children = current.Children;
                    for (var c = children.Count - 1; c >= 0; c--)
                    {
                        stack.Push(children[c]);
                    }
                }
            }
        }

        private int FindVisibleNodeIndex(GameObjectNode target)
        {
            for (var i = 0; i < VisibleNodes.Count; i++)
            {
                if (ReferenceEquals(VisibleNodes[i], target))
                {
                    return i;
                }
            }

            return -1;
        }

        private static int FindSubtreeEndIndex(IReadOnlyList<GameObjectNode> list, int nodeIndex, int targetDepth)
        {
            var end = nodeIndex + 1;
            while (end < list.Count && list[end].Depth > targetDepth)
            {
                end++;
            }

            return end;
        }

        private static GameObjectNode[] SnapshotNodes(HashSet<GameObjectNode> set)
        {
            var arr = new GameObjectNode[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        private void OnObservedNodeExpansionChanged(GameObjectNode node)
        {
            if (_suppressVisibleRebuild)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                if (node.IsExpanded)
                {
                    ApplyIncrementalNodeExpansion(node);
                }
                else
                {
                    ApplyIncrementalNodeCollapse(node);
                }
            });
        }

        private void OnObservedNodeChildrenChanged(GameObjectNode node)
        {
            var suppressSearchInvalidation = Volatile.Read(ref _suppressSearchInvalidationDepth) > 0;
            if (!suppressSearchInvalidation)
            {
                Interlocked.Increment(ref _treeStructureVersion);
                _searchSession.NotifyStructureChanged();
            }

            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (!suppressSearchInvalidation)
                    {
                        InvalidateSearchStateLocked(clearStatus: false);
                    }
                }

                if (!_suppressVisibleRebuild && node.IsExpanded)
                {
                    ApplyIncrementalNodeSubtreeReplace(node);
                }
            });
        }

        internal IDisposable SuppressSearchInvalidationScope()
        {
            Interlocked.Increment(ref _suppressSearchInvalidationDepth);
            return new SearchInvalidationSuppressionScope(this);
        }

        internal void RemapMatchesForHydratedScene(
            GameObjectNode sceneRoot,
            IReadOnlyDictionary<(string FileName, long PathId), GameObjectNode> liveNodesByKey)
        {
            if (sceneRoot == null || liveNodesByKey.Count == 0)
            {
                return;
            }

            lock (_stateLock)
            {
                var matches = _appliedMatches;
                if (matches == null || matches.Length == 0)
                {
                    return;
                }

                GameObjectNode[]? updated = null;
                for (var i = 0; i < matches.Length; i++)
                {
                    var candidate = matches[i];
                    if (!_searchSession.TryGetNonResidentMatchInfo(candidate, out var info)
                        || info == null
                        || !ReferenceEquals(info.SceneRoot, sceneRoot))
                    {
                        continue;
                    }

                    var pathId = candidate.GameObject?.m_PathID ?? candidate.CachedGameObjectPathId;
                    if (pathId == 0)
                    {
                        continue;
                    }

                    var fileName = candidate.GameObject?.assetsFile?.fileName
                        ?? candidate.CachedSerializedFileName
                        ?? sceneRoot.LazyScene?.SerializedFileName
                        ?? string.Empty;
                    if (!liveNodesByKey.TryGetValue((fileName, pathId), out var liveNode))
                    {
                        continue;
                    }

                    updated ??= (GameObjectNode[])matches.Clone();
                    updated[i] = liveNode;
                }

                if (updated != null)
                {
                    _appliedMatches = updated;
                    _searchSession.UpdateCachedMatches(matches, updated);
                }
            }
        }

        internal void PrepareLazySceneDehydration(GameObjectNode sceneRoot)
        {
            if (sceneRoot == null || Volatile.Read(ref _suppressSearchInvalidationDepth) <= 0)
            {
                return;
            }

            GameObjectNode? updatedCurrentMatch = null;
            GameObjectNode? updatedSelectedNode = null;
            lock (_stateLock)
            {
                var matches = _appliedMatches;
                if (matches == null || matches.Length == 0)
                {
                    return;
                }

                GameObjectNode[]? updated = null;
                for (var i = 0; i < matches.Length; i++)
                {
                    var candidate = matches[i];
                    if (candidate == null || ReferenceEquals(candidate, sceneRoot))
                    {
                        continue;
                    }

                    if (!ReferenceEquals(SceneGlbExportService.FindSceneRootNode(candidate), sceneRoot))
                    {
                        continue;
                    }

                    var detached = new GameObjectNode
                    {
                        Name = candidate.Name,
                        Subtitle = !string.IsNullOrEmpty(candidate.Subtitle)
                            ? candidate.Subtitle
                            : $"[{sceneRoot.Name} • cached]",
                        LazyScene = sceneRoot.LazyScene,
                        CachedGameObjectPathId = candidate.GameObject?.m_PathID ?? candidate.CachedGameObjectPathId,
                        CachedSerializedFileName = candidate.GameObject?.assetsFile?.fileName
                            ?? candidate.CachedSerializedFileName
                            ?? sceneRoot.LazyScene?.SerializedFileName,
                        IsCachedInactive = candidate.IsInactiveGameObject,
                        HasCachedRenderer = candidate.GameObject != null
                            ? (candidate.GameObject.m_MeshRenderer != null || candidate.GameObject.m_SkinnedMeshRenderer != null)
                            : candidate.HasCachedRenderer
                    };

                    var info = new NonResidentSceneSearchMatch(
                        sceneRoot,
                        detached,
                        GameObjectInspectorService.BuildHierarchyPath(candidate),
                        FromSqliteCache: true);
                    _searchSession.RememberNonResidentMatchOwner(detached, info);

                    if (ReferenceEquals(_currentMatchNode, candidate))
                    {
                        updatedCurrentMatch = detached;
                    }
                    if (ReferenceEquals(_selectedNode, candidate))
                    {
                        updatedSelectedNode = detached;
                    }

                    updated ??= (GameObjectNode[])matches.Clone();
                    updated[i] = detached;
                }

                if (updated != null)
                {
                    _appliedMatches = updated;
                    _searchSession.UpdateCachedMatches(matches, updated);
                }
            }

            if (updatedCurrentMatch != null || updatedSelectedNode != null)
            {
                _dispatchToUi(() =>
                {
                    if (updatedCurrentMatch != null)
                    {
                        CurrentMatchNode = updatedCurrentMatch;
                    }
                    if (updatedSelectedNode != null)
                    {
                        SelectedNode = updatedSelectedNode;
                    }
                });
            }
        }

        internal void NotifyLazySceneDehydrated(GameObjectNode sceneRoot)
        {
            if (sceneRoot == null)
            {
                return;
            }

            if (Volatile.Read(ref _suppressSearchInvalidationDepth) <= 0)
            {
                InvalidateSearchCache();
            }
        }

        private sealed class SearchInvalidationSuppressionScope(SceneHierarchyViewModel owner) : IDisposable
        {
            private SceneHierarchyViewModel? _owner = owner;

            public void Dispose()
            {
                var target = Interlocked.Exchange(ref _owner, null);
                if (target != null)
                {
                    Interlocked.Decrement(ref target._suppressSearchInvalidationDepth);
                }
            }
        }

        public void SetContainerIndex(VirtualContainerTreeIndex? index)
        {
            CancelActiveContainerFilter();
            _dispatchToUi(() =>
            {
                CancellationTokenSource? canceledMat;
                bool hadMoreChanged;
                lock (_stateLock)
                {
                    canceledMat = RotateContainerMaterializationCtsLocked();
                    _containerIndex = index;
                    hadMoreChanged = ClearActiveContainerSearchStateLocked();
                }

                CancelAndDisposeCts(canceledMat);
                if (hadMoreChanged)
                {
                    OnPropertyChanged(nameof(HasMoreContainerSearchMatches));
                }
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
            });
        }

        public void HandleContainerFolderExpanded(ContainerTreeNode folderNode)
        {
            if (folderNode == null || !folderNode.IsFolder)
            {
                return;
            }

            if (_preferAsyncContainerMaterialization)
            {
                AssetStudio.AsyncTaskObserver.Observe(
                    HandleContainerFolderExpandedAsync(folderNode),
                    "materialize-container-folder");
                return;
            }

            VirtualContainerTreeIndex? containerIndex;
            lock (_stateLock)
            {
                containerIndex = _containerIndex;
            }

            if (containerIndex == null)
            {
                return;
            }

            _suppressVisibleContainerRebuild = true;
            try
            {
                containerIndex.MaterializeFolderChildren(folderNode, HandleContainerFolderExpanded);
            }
            finally
            {
                _suppressVisibleContainerRebuild = false;
            }
        }

        public async Task HandleContainerFolderExpandedAsync(
            ContainerTreeNode folderNode,
            CancellationToken externalToken = default)
        {
            if (folderNode == null || !folderNode.IsFolder || folderNode.ChildrenMaterialized || folderNode.ChildrenLoading)
            {
                return;
            }

            VirtualContainerTreeIndex? indexSnapshot;
            long generation;
            CancellationToken baseToken;
            lock (_stateLock)
            {
                if (_disposed || _containerIndex == null)
                {
                    return;
                }

                indexSnapshot = _containerIndex;
                generation = _containerMaterializationGeneration;
                _containerMaterializationCts ??= new CancellationTokenSource();
                baseToken = _containerMaterializationCts.Token;
            }

            folderNode.ChildrenLoading = true;
            CancellationTokenSource? linked = null;
            try
            {
                var token = baseToken;
                if (externalToken.CanBeCanceled)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(baseToken, externalToken);
                    token = linked.Token;
                }

                var children = await indexSnapshot
                    .ComputeFolderChildrenAsync(folderNode, HandleContainerFolderExpanded, token)
                    .ConfigureAwait(false);

                _dispatchToUi(() =>
                {
                    lock (_stateLock)
                    {
                        if (_disposed
                            || generation != _containerMaterializationGeneration
                            || !ReferenceEquals(indexSnapshot, _containerIndex)
                            || token.IsCancellationRequested)
                        {
                            folderNode.ChildrenLoading = false;
                            return;
                        }
                    }

                    folderNode.ChildrenMaterialized = true;
                    folderNode.ChildrenLoading = false;
                    folderNode.ReplaceChildren(children);
                });
            }
            catch (OperationCanceledException)
            {
                _dispatchToUi(() => folderNode.ChildrenLoading = false);
            }
            catch
            {
                _dispatchToUi(() => folderNode.ChildrenLoading = false);
                throw;
            }
            finally
            {
                linked?.Dispose();
            }
        }

        private void RebuildVisibleContainerNodesInternal()
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            ContainerTreeNode[] oldObservedSnapshot;
            List<ContainerTreeNode> flat;
            Stack<ContainerTreeNode> stack;
            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleContainerRebuild)
                {
                    return;
                }

                oldObservedSnapshot = _observedVisibleContainerNodes.Count > 0
                    ? SnapshotContainerNodes(_observedVisibleContainerNodes)
                    : Array.Empty<ContainerTreeNode>();
                _observedVisibleContainerNodes.Clear();

                flat = _flatVisibleContainerScratch ?? new List<ContainerTreeNode>(Math.Max(ContainerNodes.Count, 16));
                stack = _visibleContainerTraversalScratch ?? new Stack<ContainerTreeNode>();
                _flatVisibleContainerScratch = null;
                _visibleContainerTraversalScratch = null;
            }

            for (var i = 0; i < oldObservedSnapshot.Length; i++)
            {
                var oldNode = oldObservedSnapshot[i];
                oldNode.ExpansionChanged -= OnObservedContainerNodeExpansionChanged;
                oldNode.ChildrenChanged -= OnObservedContainerNodeChildrenChanged;
            }

            flat.Clear();
            stack.Clear();
            var lastCount = 0;
            try
            {
                var seen = new HashSet<ContainerTreeNode>(Math.Max(ContainerNodes.Count, 16), ReferenceEqualityComparer.Instance);
                if (flat.Capacity < ContainerNodes.Count)
                {
                    flat.Capacity = ContainerNodes.Count;
                }

                for (var i = ContainerNodes.Count - 1; i >= 0; i--)
                {
                    stack.Push(ContainerNodes[i]);
                }

                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    if (!seen.Add(node))
                    {
                        continue;
                    }

                    flat.Add(node);
                    if (node.IsExpanded && node.Children.Count > 0)
                    {
                        var children = node.Children;
                        for (var c = children.Count - 1; c >= 0; c--)
                        {
                            stack.Push(children[c]);
                        }
                    }
                }

                lastCount = flat.Count;
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    for (var i = 0; i < flat.Count; i++)
                    {
                        _observedVisibleContainerNodes.Add(flat[i]);
                    }
                }

                _lastVisibleContainerNodesUpdateWasIncremental = false;
                VisibleContainerNodesRebuilding?.Invoke();
                try
                {
                    if (lastCount == 0)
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

                    for (var i = 0; i < flat.Count; i++)
                    {
                        var node = flat[i];
                        node.ExpansionChanged += OnObservedContainerNodeExpansionChanged;
                        node.ChildrenChanged += OnObservedContainerNodeChildrenChanged;
                    }
                }
                finally
                {
                    VisibleContainerNodesRebuilt?.Invoke();
                }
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

                lock (_stateLock)
                {
                    _flatVisibleContainerScratch ??= flat;
                    _visibleContainerTraversalScratch ??= stack;
                }
            }
        }

        private void ApplyIncrementalContainerExpansion(ContainerTreeNode node)
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleContainerRebuild || !_observedVisibleContainerNodes.Contains(node))
                {
                    return;
                }
            }

            var nodeIndex = FindVisibleContainerNodeIndex(node);
            if (nodeIndex < 0 || !node.IsExpanded || node.Children.Count == 0)
            {
                return;
            }

            if (nodeIndex + 1 < VisibleContainerNodes.Count && VisibleContainerNodes[nodeIndex + 1].Depth > node.Depth)
            {
                return;
            }

            List<ContainerTreeNode> added;
            Stack<ContainerTreeNode> stack;
            lock (_stateLock)
            {
                added = _flatVisibleContainerScratch ?? new List<ContainerTreeNode>(node.Children.Count);
                stack = _visibleContainerTraversalScratch ?? new Stack<ContainerTreeNode>(node.Children.Count);
                _flatVisibleContainerScratch = null;
                _visibleContainerTraversalScratch = null;
            }

            added.Clear();
            stack.Clear();
            var lastCount = 0;
            try
            {
                CollectVisibleContainerDescendants(node, added, stack);
                if (added.Count == 0)
                {
                    return;
                }

                lock (_stateLock)
                {
                    if (_disposed || !_observedVisibleContainerNodes.Contains(node))
                    {
                        return;
                    }

                    var write = 0;
                    for (var i = 0; i < added.Count; i++)
                    {
                        var candidate = added[i];
                        if (_observedVisibleContainerNodes.Add(candidate))
                        {
                            added[write++] = candidate;
                        }
                    }

                    if (write < added.Count)
                    {
                        added.RemoveRange(write, added.Count - write);
                    }
                }

                lastCount = added.Count;
                if (lastCount == 0)
                {
                    return;
                }

                _lastVisibleContainerNodesUpdateWasIncremental = true;
                VisibleContainerNodesRebuilding?.Invoke();
                try
                {
                    VisibleContainerNodes.InsertRange(nodeIndex + 1, added);
                    for (var i = 0; i < added.Count; i++)
                    {
                        var addedNode = added[i];
                        addedNode.ExpansionChanged += OnObservedContainerNodeExpansionChanged;
                        addedNode.ChildrenChanged += OnObservedContainerNodeChildrenChanged;
                    }
                }
                finally
                {
                    VisibleContainerNodesRebuilt?.Invoke();
                }
            }
            finally
            {
                added.Clear();
                stack.Clear();
                if (added.Capacity > 65536 && added.Capacity > lastCount * 4)
                {
                    added.TrimExcess();
                    stack.TrimExcess();
                }

                lock (_stateLock)
                {
                    _flatVisibleContainerScratch ??= added;
                    _visibleContainerTraversalScratch ??= stack;
                }
            }
        }

        private void ApplyIncrementalContainerCollapse(ContainerTreeNode node)
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleContainerRebuild)
                {
                    return;
                }
            }

            var nodeIndex = FindVisibleContainerNodeIndex(node);
            if (nodeIndex < 0)
            {
                return;
            }

            var endIndex = FindContainerSubtreeEndIndex(VisibleContainerNodes, nodeIndex, node.Depth);
            var removeCount = endIndex - (nodeIndex + 1);
            if (removeCount <= 0)
            {
                return;
            }

            var removed = new ContainerTreeNode[removeCount];
            for (var i = 0; i < removeCount; i++)
            {
                removed[i] = VisibleContainerNodes[nodeIndex + 1 + i];
            }

            lock (_stateLock)
            {
                for (var i = 0; i < removed.Length; i++)
                {
                    _observedVisibleContainerNodes.Remove(removed[i]);
                }
            }

            for (var i = 0; i < removed.Length; i++)
            {
                var removedNode = removed[i];
                removedNode.ExpansionChanged -= OnObservedContainerNodeExpansionChanged;
                removedNode.ChildrenChanged -= OnObservedContainerNodeChildrenChanged;
            }

            _lastVisibleContainerNodesUpdateWasIncremental = true;
            VisibleContainerNodesRebuilding?.Invoke();
            try
            {
                VisibleContainerNodes.RemoveRange(nodeIndex + 1, removeCount);
            }
            finally
            {
                VisibleContainerNodesRebuilt?.Invoke();
            }
        }

        private void ApplyIncrementalContainerSubtreeReplace(ContainerTreeNode node)
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _suppressVisibleContainerRebuild || !_observedVisibleContainerNodes.Contains(node))
                {
                    return;
                }
            }

            var nodeIndex = FindVisibleContainerNodeIndex(node);
            if (nodeIndex < 0)
            {
                return;
            }

            var endIndex = FindContainerSubtreeEndIndex(VisibleContainerNodes, nodeIndex, node.Depth);
            var removeCount = endIndex - (nodeIndex + 1);
            var removed = removeCount > 0 ? new ContainerTreeNode[removeCount] : Array.Empty<ContainerTreeNode>();
            for (var i = 0; i < removeCount; i++)
            {
                removed[i] = VisibleContainerNodes[nodeIndex + 1 + i];
            }

            List<ContainerTreeNode> added;
            Stack<ContainerTreeNode> stack;
            lock (_stateLock)
            {
                added = _flatVisibleContainerScratch ?? new List<ContainerTreeNode>(Math.Max(node.Children.Count, 16));
                stack = _visibleContainerTraversalScratch ?? new Stack<ContainerTreeNode>(Math.Max(node.Children.Count, 16));
                _flatVisibleContainerScratch = null;
                _visibleContainerTraversalScratch = null;
            }

            added.Clear();
            stack.Clear();
            var lastCount = 0;
            try
            {
                if (node.IsExpanded && node.Children.Count > 0)
                {
                    CollectVisibleContainerDescendants(node, added, stack);
                }

                if (removeCount == 0 && added.Count == 0)
                {
                    return;
                }

                lock (_stateLock)
                {
                    for (var i = 0; i < removed.Length; i++)
                    {
                        _observedVisibleContainerNodes.Remove(removed[i]);
                    }

                    var write = 0;
                    for (var i = 0; i < added.Count; i++)
                    {
                        var candidate = added[i];
                        if (_observedVisibleContainerNodes.Add(candidate))
                        {
                            added[write++] = candidate;
                        }
                    }

                    if (write < added.Count)
                    {
                        added.RemoveRange(write, added.Count - write);
                    }
                }

                for (var i = 0; i < removed.Length; i++)
                {
                    var removedNode = removed[i];
                    removedNode.ExpansionChanged -= OnObservedContainerNodeExpansionChanged;
                    removedNode.ChildrenChanged -= OnObservedContainerNodeChildrenChanged;
                }

                lastCount = added.Count;
                _lastVisibleContainerNodesUpdateWasIncremental = true;
                VisibleContainerNodesRebuilding?.Invoke();
                try
                {
                    if (removeCount > 0)
                    {
                        VisibleContainerNodes.RemoveRange(nodeIndex + 1, removeCount);
                    }

                    if (lastCount > 0)
                    {
                        VisibleContainerNodes.InsertRange(nodeIndex + 1, added);
                        for (var i = 0; i < added.Count; i++)
                        {
                            var addedNode = added[i];
                            addedNode.ExpansionChanged += OnObservedContainerNodeExpansionChanged;
                            addedNode.ChildrenChanged += OnObservedContainerNodeChildrenChanged;
                        }
                    }
                }
                finally
                {
                    VisibleContainerNodesRebuilt?.Invoke();
                }
            }
            finally
            {
                added.Clear();
                stack.Clear();
                if (added.Capacity > 65536 && added.Capacity > lastCount * 4)
                {
                    added.TrimExcess();
                    stack.TrimExcess();
                }

                lock (_stateLock)
                {
                    _flatVisibleContainerScratch ??= added;
                    _visibleContainerTraversalScratch ??= stack;
                }
            }
        }

        private void ReplaceVisibleLoadMoreContainerNode(ContainerTreeNode loadMoreNode, IReadOnlyList<ContainerTreeNode> nextPage)
        {
            var idx = FindVisibleContainerNodeIndex(loadMoreNode);
            if (idx < 0)
            {
                RebuildVisibleContainerNodesInternal();
                return;
            }

            lock (_stateLock)
            {
                _observedVisibleContainerNodes.Remove(loadMoreNode);
                for (var i = 0; i < nextPage.Count; i++)
                {
                    _observedVisibleContainerNodes.Add(nextPage[i]);
                }
            }

            loadMoreNode.ExpansionChanged -= OnObservedContainerNodeExpansionChanged;
            loadMoreNode.ChildrenChanged -= OnObservedContainerNodeChildrenChanged;

            _lastVisibleContainerNodesUpdateWasIncremental = true;
            VisibleContainerNodesRebuilding?.Invoke();
            try
            {
                VisibleContainerNodes.RemoveRange(idx, 1);
                if (nextPage.Count > 0)
                {
                    VisibleContainerNodes.InsertRange(idx, nextPage);
                    for (var i = 0; i < nextPage.Count; i++)
                    {
                        var addedNode = nextPage[i];
                        addedNode.ExpansionChanged += OnObservedContainerNodeExpansionChanged;
                        addedNode.ChildrenChanged += OnObservedContainerNodeChildrenChanged;
                    }
                }
            }
            finally
            {
                VisibleContainerNodesRebuilt?.Invoke();
            }
        }

        private static void CollectVisibleContainerDescendants(
            ContainerTreeNode parent,
            List<ContainerTreeNode> output,
            Stack<ContainerTreeNode> stack)
        {
            var rootChildren = parent.Children;
            if (rootChildren.Count == 0)
            {
                return;
            }

            var visited = new HashSet<ContainerTreeNode>(ReferenceEqualityComparer.Instance) { parent };
            for (var c = rootChildren.Count - 1; c >= 0; c--)
            {
                stack.Push(rootChildren[c]);
            }

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!visited.Add(current))
                {
                    continue;
                }

                output.Add(current);
                if (current.IsExpanded && current.Children.Count > 0)
                {
                    var children = current.Children;
                    for (var c = children.Count - 1; c >= 0; c--)
                    {
                        stack.Push(children[c]);
                    }
                }
            }
        }

        private int FindVisibleContainerNodeIndex(ContainerTreeNode target)
        {
            for (var i = 0; i < VisibleContainerNodes.Count; i++)
            {
                if (ReferenceEquals(VisibleContainerNodes[i], target))
                {
                    return i;
                }
            }

            return -1;
        }

        private static int FindContainerSubtreeEndIndex(IReadOnlyList<ContainerTreeNode> list, int nodeIndex, int targetDepth)
        {
            var end = nodeIndex + 1;
            while (end < list.Count && list[end].Depth > targetDepth)
            {
                end++;
            }

            return end;
        }

        private static ContainerTreeNode[] SnapshotContainerNodes(HashSet<ContainerTreeNode> set)
        {
            var arr = new ContainerTreeNode[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        private void OnObservedContainerNodeExpansionChanged(ContainerTreeNode node)
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                if (node.IsExpanded)
                {
                    ApplyIncrementalContainerExpansion(node);
                }
                else
                {
                    ApplyIncrementalContainerCollapse(node);
                }
            });
        }

        private void OnObservedContainerNodeChildrenChanged(ContainerTreeNode node)
        {
            if (_suppressVisibleContainerRebuild)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                if (!_suppressVisibleContainerRebuild && node.IsExpanded)
                {
                    ApplyIncrementalContainerSubtreeReplace(node);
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

            if (_preferAsyncContainerMaterialization)
            {
                AssetStudio.AsyncTaskObserver.Observe(
                    TryLoadMoreContainerNodesAsync(loadMoreNode),
                    "load-more-container-nodes");
                return true;
            }

            if (loadMoreNode.Parent == null)
            {
                var nextPage = containerIndex.CreateRootNodes(loadMoreNode.NextPageStartIndex, HandleContainerFolderExpanded);
                if (nextPage.Count == 0)
                {
                    return false;
                }

                ApplyLoadedMoreRootContainerPage(loadMoreNode, nextPage);
                return true;
            }

            var parent = loadMoreNode.Parent;
            var nextChildren = containerIndex.LoadNextFolderPage(parent, loadMoreNode.NextPageStartIndex, HandleContainerFolderExpanded);
            if (nextChildren.Count == 0)
            {
                return false;
            }

            ApplyLoadedMoreFolderContainerPage(parent, loadMoreNode, nextChildren);
            return true;
        }

        public async Task<bool> TryLoadMoreContainerNodesAsync(
            ContainerTreeNode? loadMoreNode,
            CancellationToken externalToken = default)
        {
            if (loadMoreNode == null || !loadMoreNode.IsLoadMoreNode || loadMoreNode.ChildrenLoading)
            {
                return false;
            }

            bool isSearchLoadMore;
            bool canLoadMoreSearch;
            VirtualContainerTreeIndex? containerIndex;
            long generation;
            CancellationToken baseToken;
            lock (_stateLock)
            {
                if (_disposed || _containerIndex == null)
                {
                    return false;
                }

                containerIndex = _containerIndex;
                generation = _containerMaterializationGeneration;
                _containerMaterializationCts ??= new CancellationTokenSource();
                baseToken = _containerMaterializationCts.Token;
                isSearchLoadMore = ReferenceEquals(loadMoreNode, _activeContainerSearchLoadMoreNode);
                canLoadMoreSearch = isSearchLoadMore
                    && HasMoreContainerSearchMatchesLocked()
                    && !_isLoadingMoreContainerSearchMatches;
            }

            if (isSearchLoadMore)
            {
                if (!canLoadMoreSearch)
                {
                    return false;
                }

                await TryLoadMoreContainerSearchMatchesAsync().ConfigureAwait(false);
                return true;
            }

            loadMoreNode.ChildrenLoading = true;
            CancellationTokenSource? linked = null;
            try
            {
                var token = baseToken;
                if (externalToken.CanBeCanceled)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(baseToken, externalToken);
                    token = linked.Token;
                }

                var parent = loadMoreNode.Parent;
                var startIndex = loadMoreNode.NextPageStartIndex;
                List<ContainerTreeNode> nextPage;
                if (parent == null)
                {
                    nextPage = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        return containerIndex.CreateRootNodes(startIndex, HandleContainerFolderExpanded);
                    }, token).ConfigureAwait(false);
                }
                else
                {
                    nextPage = await containerIndex
                        .LoadNextFolderPageAsync(parent, startIndex, HandleContainerFolderExpanded, token)
                        .ConfigureAwait(false);
                }

                if (nextPage.Count == 0)
                {
                    _dispatchToUi(() => loadMoreNode.ChildrenLoading = false);
                    return false;
                }

                var applied = false;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancelReg = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), tcs);
                _dispatchToUi(() =>
                {
                    try
                    {
                        loadMoreNode.ChildrenLoading = false;
                        lock (_stateLock)
                        {
                            if (_disposed
                                || generation != _containerMaterializationGeneration
                                || !ReferenceEquals(containerIndex, _containerIndex))
                            {
                                return;
                            }
                        }

                        if (parent == null)
                        {
                            ApplyLoadedMoreRootContainerPage(loadMoreNode, nextPage);
                        }
                        else
                        {
                            ApplyLoadedMoreFolderContainerPage(parent, loadMoreNode, nextPage);
                        }

                        applied = true;
                    }
                    finally
                    {
                        tcs.TrySetResult();
                    }
                });

                await tcs.Task.ConfigureAwait(false);
                return applied;
            }
            catch (OperationCanceledException)
            {
                _dispatchToUi(() => loadMoreNode.ChildrenLoading = false);
                return false;
            }
            catch
            {
                _dispatchToUi(() => loadMoreNode.ChildrenLoading = false);
                throw;
            }
            finally
            {
                linked?.Dispose();
            }
        }

        private void ApplyLoadedMoreRootContainerPage(ContainerTreeNode loadMoreNode, List<ContainerTreeNode> nextPage)
        {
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
            ReplaceVisibleLoadMoreContainerNode(loadMoreNode, nextPage);
        }

        private void ApplyLoadedMoreFolderContainerPage(
            ContainerTreeNode parent,
            ContainerTreeNode loadMoreNode,
            List<ContainerTreeNode> nextChildren)
        {
            var mergedChildren = new List<ContainerTreeNode>(parent.Children.Count - 1 + nextChildren.Count);
            for (var i = 0; i < parent.Children.Count; i++)
            {
                if (!ReferenceEquals(parent.Children[i], loadMoreNode))
                {
                    mergedChildren.Add(parent.Children[i]);
                }
            }

            mergedChildren.AddRange(nextChildren);
            _suppressVisibleContainerRebuild = true;
            try
            {
                parent.ReplaceChildren(mergedChildren);
            }
            finally
            {
                _suppressVisibleContainerRebuild = false;
            }

            ReplaceVisibleLoadMoreContainerNode(loadMoreNode, nextChildren);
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

        public Task<ContainerSearchResult> LoadContainerSearchPageAsync(
            string? query,
            int startIndex,
            int pageSize = SceneHierarchyBuilderService.DefaultContainerSearchCap,
            CancellationToken cancellationToken = default)
        {
            VirtualContainerTreeIndex? indexSnapshot;
            lock (_stateLock)
            {
                indexSnapshot = _containerIndex;
            }

            if (indexSnapshot == null || indexSnapshot.TotalAssetCount == 0)
            {
                return Task.FromResult(new ContainerSearchResult());
            }

            var trimmed = query?.Trim() ?? string.Empty;
            var safeStart = Math.Max(0, startIndex);
            return Task.Run(() => indexSnapshot.SearchPage(trimmed, safeStart, pageSize, cancellationToken), cancellationToken);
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
                var hadMoreChanged = false;
                string? statusText = null;
                string? summaryText = null;
                List<ContainerTreeNode>? nodesToReplace = null;
                var shouldClear = false;
                lock (_stateLock)
                {
                    if (_disposed || requestId != _containerFilterRequestId || !ReferenceEquals(indexSnapshot, _containerIndex))
                    {
                        return;
                    }

                    if (result.RootNodes.Count == 0)
                    {
                        hadMoreChanged = ClearActiveContainerSearchStateLocked();
                        shouldClear = true;
                        statusText = $"No container match for '{trimmed}'.";
                        summaryText = $"0 matches for '{trimmed}'";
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
                            nodesToReplace = nodesWithLoadMore;
                        }
                        else
                        {
                            _activeContainerSearchLoadMoreNode = null;
                            nodesToReplace = result.RootNodes as List<ContainerTreeNode> ?? new List<ContainerTreeNode>(result.RootNodes);
                        }

                        hadMoreChanged = hadMore != HasMoreContainerSearchMatchesLocked();
                        statusText = result.WasTruncated
                            ? string.Create(CultureInfo.InvariantCulture, $"Showing {result.DisplayedMatchedAssets:N0} of {result.TotalMatchedAssets:N0} container matches for '{trimmed}'.")
                            : string.Create(CultureInfo.InvariantCulture, $"Found {result.TotalMatchedAssets:N0} container {(result.TotalMatchedAssets == 1 ? "match" : "matches")} for '{trimmed}'.");
                        summaryText = result.WasTruncated
                            ? string.Create(CultureInfo.InvariantCulture, $"{result.DisplayedMatchedAssets:N0}/{result.TotalMatchedAssets:N0} matches")
                            : string.Create(CultureInfo.InvariantCulture, $"{result.TotalMatchedAssets:N0} {(result.TotalMatchedAssets == 1 ? "match" : "matches")}");
                    }
                }

                IsFilteringContainers = false;
                if (shouldClear)
                {
                    if (ContainerNodes.Count > 0)
                    {
                        ContainerNodes.Clear();
                    }
                }
                else if (nodesToReplace != null)
                {
                    ContainerNodes.ReplaceAll(nodesToReplace);
                }

                if (hadMoreChanged)
                {
                    OnPropertyChanged(nameof(HasMoreContainerSearchMatches));
                }

                if (statusText != null)
                {
                    SearchStatusText = statusText;
                }

                if (summaryText != null)
                {
                    ModeSummaryText = summaryText;
                }

                RebuildVisibleContainerNodesInternal();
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
                bool hadMoreChanged;
                lock (_stateLock)
                {
                    if (_disposed || requestId != _containerFilterRequestId || !ReferenceEquals(indexSnapshot, _containerIndex))
                    {
                        return;
                    }

                    hadMoreChanged = ClearActiveContainerSearchStateLocked();
                }

                if (hadMoreChanged)
                {
                    OnPropertyChanged(nameof(HasMoreContainerSearchMatches));
                }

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

            long navGeneration;
            CancellationTokenSource? canceledHydration;

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return null;
                }
                canceledHydration = DetachMatchHydrationCtsLocked();
                navGeneration = _matchNavigationGeneration;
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

            CancelCtsOnly(canceledHydration);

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
                        && navGeneration == _matchNavigationGeneration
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
            var capturedTargetIndex = -1;
            _dispatchToUi(() =>
            {
                GameObjectNode? nodeToReveal = null;
                NonResidentSceneSearchMatch? nonResidentMatchInfo = null;
                var matchTotal = 0;
                var matchDisplayIndex = 0;
                var targetIndex = -1;
                var superseded = false;
                var noMatches = false;
                lock (_stateLock)
                {
                    if (_disposed
                        || navGeneration != _matchNavigationGeneration
                        || structureVersionSnapshot != Volatile.Read(ref _treeStructureVersion)
                        || sessionVersionSnapshot != _searchSession.CurrentStructureVersion
                        || !ReferenceEquals(rootsSnapshot, _rootNodesSource)
                        || rootsSnapshot.Count != _rootNodesSource.Count
                        || !string.Equals(trimmedQuery, _searchQuery.Trim(), StringComparison.Ordinal))
                    {
                        _wasLastSearchSuperseded = true;
                        superseded = true;
                    }
                    else
                    {
                        ApplyMatchesLocked(matches, trimmedQuery);
                        var activeMatches = _appliedMatches ?? matches;
                        matchTotal = activeMatches.Length;
                        if (activeMatches.Length == 0)
                        {
                            noMatches = true;
                        }
                        else
                        {
                            if (stepDirection >= 0)
                            {
                                if (_nextMatchZeroBasedIndex >= activeMatches.Length || _nextMatchZeroBasedIndex < 0)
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
                                    targetIndex = activeMatches.Length - 1;
                                }
                                else
                                {
                                    targetIndex = (_currentMatchIndex - 2 + activeMatches.Length) % activeMatches.Length;
                                }

                                _nextMatchZeroBasedIndex = (targetIndex + 1) % activeMatches.Length;
                            }

                            capturedTargetIndex = targetIndex;
                            nodeToReveal = activeMatches[targetIndex];
                            matchDisplayIndex = targetIndex + 1;
                            _searchSession.TryGetNonResidentMatchInfo(nodeToReveal, out nonResidentMatchInfo);
                        }
                    }
                }

                if (superseded)
                {
                    if (!_searchSession.IsSearching)
                    {
                        IsSearching = false;
                    }
                    selectedMatch = null;
                    return;
                }

                if (noMatches)
                {
                    IsSearching = false;
                    SearchStatusText = $"No scene hierarchy match for '{trimmedQuery}'.";
                    selectedMatch = null;
                    return;
                }

                var node = nodeToReveal!;
                if (nonResidentMatchInfo != null && node.Parent is null or SceneProjectGroup)
                {
                    IsSearching = false;
                    _suppressVisibleRebuild = true;
                    try
                    {
                        nonResidentMatchInfo.SceneRoot.ExpandAncestors();
                    }
                    finally
                    {
                        _suppressVisibleRebuild = false;
                    }

                    RebuildVisibleNodesInternal();
                    CurrentMatchNode = node;
                    SelectedNode = node;
                    CurrentMatchIndex = matchDisplayIndex;
                    SearchStatusText = $"Scene hierarchy match {matchDisplayIndex}/{matchTotal}: {node.Name} [non-resident in '{nonResidentMatchInfo.SceneRoot.Name}']";
                    selectedMatch = node;
                    return;
                }

                IsSearching = false;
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
                CurrentMatchIndex = matchDisplayIndex;
                SearchStatusText = $"Scene hierarchy match {matchDisplayIndex}/{matchTotal}: {node.Name}";
                selectedMatch = node;
            });

            if (selectedMatch != null
                && _searchSession.TryGetNonResidentMatchInfo(selectedMatch, out var pendingNonResident)
                && pendingNonResident != null
                && selectedMatch.Parent is null or SceneProjectGroup)
            {
                if (pendingNonResident.FromSqliteCache && ResolveNonResidentMatchForSelectionAsync != null)
                {
                    CancellationTokenSource? hydrationCts = null;
                    CancellationTokenSource? previousHydrationCts = null;
                    CancellationToken hydrationToken;
                    lock (_stateLock)
                    {
                        if (_disposed || navGeneration != _matchNavigationGeneration)
                        {
                            _wasLastSearchSuperseded = true;
                            return null;
                        }

                        previousHydrationCts = _matchHydrationCts;
                        hydrationCts = new CancellationTokenSource();
                        _matchHydrationCts = hydrationCts;
                        hydrationToken = hydrationCts.Token;
                    }

                    CancelCtsOnly(previousHydrationCts);

                    GameObjectNode? hydratedNode = null;
                    try
                    {
                        hydratedNode = await ResolveNonResidentMatchForSelectionAsync(pendingNonResident, hydrationToken).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (hydrationToken.IsCancellationRequested)
                    {
                        return null;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Failed to hydrate cached scene hierarchy for search match '{pendingNonResident.MatchNode.Name}': {ex.Message}");
                        hydratedNode = null;
                    }
                    finally
                    {
                        lock (_stateLock)
                        {
                            if (ReferenceEquals(_matchHydrationCts, hydrationCts))
                            {
                                _matchHydrationCts = null;
                            }
                        }

                        hydrationCts.Dispose();
                    }

                    var stillCurrent = false;
                    lock (_stateLock)
                    {
                        stillCurrent = !_disposed
                            && navGeneration == _matchNavigationGeneration
                            && structureVersionSnapshot == Volatile.Read(ref _treeStructureVersion)
                            && sessionVersionSnapshot == _searchSession.CurrentStructureVersion
                            && ReferenceEquals(rootsSnapshot, _rootNodesSource)
                            && rootsSnapshot.Count == _rootNodesSource.Count
                            && string.Equals(trimmedQuery, _searchQuery.Trim(), StringComparison.Ordinal);
                        if (!stillCurrent)
                        {
                            _wasLastSearchSuperseded = true;
                        }
                    }

                    if (!stillCurrent)
                    {
                        return null;
                    }

                    if (hydratedNode != null)
                    {
                        _dispatchToUi(() =>
                        {
                            var matchTotal = 0;
                            var matchDisplayIndex = 0;
                            lock (_stateLock)
                            {
                                if (_disposed || navGeneration != _matchNavigationGeneration)
                                {
                                    return;
                                }

                                var currentArr = _appliedMatches;
                                if (currentArr != null)
                                {
                                    if (capturedTargetIndex >= 0
                                        && capturedTargetIndex < currentArr.Length
                                        && (ReferenceEquals(currentArr[capturedTargetIndex], selectedMatch)
                                            || ReferenceEquals(currentArr[capturedTargetIndex], hydratedNode)))
                                    {
                                        if (!ReferenceEquals(currentArr[capturedTargetIndex], hydratedNode))
                                        {
                                            var cloned = (GameObjectNode[])currentArr.Clone();
                                            cloned[capturedTargetIndex] = hydratedNode;
                                            _appliedMatches = cloned;
                                            _searchSession.UpdateCachedMatches(currentArr, cloned);
                                        }

                                        matchDisplayIndex = capturedTargetIndex + 1;
                                    }
                                    else
                                    {
                                        for (var i = 0; i < currentArr.Length; i++)
                                        {
                                            if (ReferenceEquals(currentArr[i], selectedMatch)
                                                || ReferenceEquals(currentArr[i], hydratedNode))
                                            {
                                                if (!ReferenceEquals(currentArr[i], hydratedNode))
                                                {
                                                    var cloned = (GameObjectNode[])currentArr.Clone();
                                                    cloned[i] = hydratedNode;
                                                    _appliedMatches = cloned;
                                                    _searchSession.UpdateCachedMatches(currentArr, cloned);
                                                }

                                                matchDisplayIndex = i + 1;
                                                break;
                                            }
                                        }
                                    }

                                    matchTotal = _appliedMatches!.Length;
                                }
                            }

                            _suppressVisibleRebuild = true;
                            try
                            {
                                hydratedNode.ExpandAncestors();
                            }
                            finally
                            {
                                _suppressVisibleRebuild = false;
                            }

                            RebuildVisibleNodesInternal();
                            CurrentMatchNode = hydratedNode;
                            SelectedNode = hydratedNode;
                            if (matchDisplayIndex > 0)
                            {
                                CurrentMatchIndex = matchDisplayIndex;
                                SearchStatusText = $"Scene hierarchy match {matchDisplayIndex}/{matchTotal}: {hydratedNode.Name} ({pendingNonResident.SceneRoot.Name})";
                            }
                            else
                            {
                                SearchStatusText = $"Scene hierarchy match: {hydratedNode.Name} ({pendingNonResident.SceneRoot.Name})";
                            }
                        });

                        return hydratedNode;
                    }

                    // Keep SQLite-backed matches metadata-only when cached hierarchy load fails or misses.
                    return selectedMatch;
                }

                NonResidentMatchSelectedHandler?.Invoke(selectedMatch, pendingNonResident);
            }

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

        public void CancelSubtreeExpansion()
        {
            CancellationTokenSource? canceled;
            lock (_stateLock)
            {
                canceled = DetachSubtreeExpandCtsLocked();
            }

            CancelAndDisposeCts(canceled);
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

            AssetStudio.AsyncTaskObserver.Observe(
                ExpandSelectedSubtreeAsync(),
                "expand-selected-subtree");
        }

        public async Task ExpandSelectedSubtreeAsync(CancellationToken externalToken = default)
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

            CancellationTokenSource? previous;
            CancellationTokenSource cts;
            long generation;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                previous = _subtreeExpandCts;
                cts = externalToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                    : new CancellationTokenSource();
                _subtreeExpandCts = cts;
                generation = ++_subtreeExpandGeneration;
            }

            CancelAndDisposeCts(previous);

            const int chunkSize = 256;
            var stack = new Stack<GameObjectNode>();
            stack.Push(root);
            var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);
            var anchors = new List<GameObjectNode>(chunkSize);
            var uiContext = SynchronizationContext.Current;
            var token = cts.Token;

            try
            {
                while (stack.Count > 0 && !token.IsCancellationRequested)
                {
                    var shouldContinue = false;
                    await RunOnUiThreadAsync(uiContext, token, () =>
                    {
                        lock (_stateLock)
                        {
                            if (_disposed || generation != _subtreeExpandGeneration)
                            {
                                return;
                            }
                        }

                        anchors.Clear();
                        var expandedInChunk = 0;
                        _suppressVisibleRebuild = true;
                        try
                        {
                            while (stack.Count > 0 && expandedInChunk < chunkSize && !token.IsCancellationRequested)
                            {
                                var current = stack.Pop();
                                if (current.IsPlaceholder || !visited.Add(current))
                                {
                                    continue;
                                }

                                if (current.ChildCount > 0)
                                {
                                    var wasCollapsed = !current.IsExpanded;
                                    var wasVisible = wasCollapsed && ContainsVisibleNode(current);
                                    if (wasCollapsed)
                                    {
                                        current.IsExpanded = true;
                                        expandedInChunk++;
                                        if (wasVisible)
                                        {
                                            anchors.Add(current);
                                        }
                                    }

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

                        for (var i = 0; i < anchors.Count; i++)
                        {
                            ApplyIncrementalNodeExpansion(anchors[i]);
                        }

                        shouldContinue = stack.Count > 0;
                    }).ConfigureAwait(false);

                    if (shouldContinue && !token.IsCancellationRequested)
                    {
                        await Task.Yield();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_subtreeExpandCts, cts))
                    {
                        _subtreeExpandCts = null;
                    }
                }

                cts.Dispose();
            }
        }

        private Task RunOnUiThreadAsync(
            SynchronizationContext? uiContext,
            CancellationToken token,
            Action action)
        {
            if (uiContext == null || ReferenceEquals(SynchronizationContext.Current, uiContext))
            {
                if (token.IsCancellationRequested)
                {
                    return Task.FromCanceled(token);
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var cancelReg = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), tcs);
                _dispatchToUi(() =>
                {
                    try
                    {
                        if (!tcs.Task.IsCanceled)
                        {
                            action();
                        }
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                        return;
                    }
                    finally
                    {
                        cancelReg.Dispose();
                    }

                    tcs.TrySetResult();
                });
                return tcs.Task;
            }

            var postedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var postedCancelReg = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), postedTcs);
            uiContext.Post(_ =>
            {
                try
                {
                    if (!postedTcs.Task.IsCanceled)
                    {
                        action();
                    }
                }
                catch (Exception ex)
                {
                    postedTcs.TrySetException(ex);
                    return;
                }
                finally
                {
                    postedCancelReg.Dispose();
                }

                postedTcs.TrySetResult();
            }, null);
            return postedTcs.Task;
        }

        public void CollapseSelectedSubtree()
        {
            CancelSubtreeExpansion();
            var root = _selectedNode;
            if (root == null || root.IsPlaceholder)
            {
                return;
            }

            _suppressVisibleRebuild = true;
            try
            {
                var stack = new Stack<GameObjectNode>();
                var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    if (!visited.Add(current))
                    {
                        continue;
                    }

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

            _dispatchToUi(() => ApplyIncrementalNodeCollapse(root));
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
                CancellationTokenSource? canceledMat;
                CancellationTokenSource? canceledExpand;
                bool hadMoreChanged;
                GameObjectNode[] oldNodes;
                ContainerTreeNode[] oldContainers;
                lock (_stateLock)
                {
                    canceledMat = RotateContainerMaterializationCtsLocked();
                    canceledExpand = DetachSubtreeExpandCtsLocked();
                    _rootNodesSource = Array.Empty<GameObjectNode>();
                    Interlocked.Increment(ref _treeStructureVersion);
                    _containerIndex = null;
                    hadMoreChanged = ClearActiveContainerSearchStateLocked();
                    _realGeometrySceneCount = 0;
                    InvalidateSearchStateLocked(clearStatus: true);
                    oldNodes = _observedVisibleNodes.Count > 0
                        ? SnapshotNodes(_observedVisibleNodes)
                        : Array.Empty<GameObjectNode>();
                    _observedVisibleNodes.Clear();
                    oldContainers = _observedVisibleContainerNodes.Count > 0
                        ? SnapshotContainerNodes(_observedVisibleContainerNodes)
                        : Array.Empty<ContainerTreeNode>();
                    _observedVisibleContainerNodes.Clear();
                }

                CancelAndDisposeCts(canceledMat);
                CancelAndDisposeCts(canceledExpand);

                _suppressQueryInvalidation = true;
                try
                {
                    SearchQuery = string.Empty;
                }
                finally
                {
                    _suppressQueryInvalidation = false;
                }

                if (hadMoreChanged)
                {
                    OnPropertyChanged(nameof(HasMoreContainerSearchMatches));
                }

                if (_projectGroups != null)
                {
                    for (var i = 0; i < _projectGroups.Count; i++)
                    {
                        if (_projectGroups[i] is SceneProjectGroup header)
                        {
                            header.ReplaceChildren(Array.Empty<GameObjectNode>());
                        }
                    }
                    _projectGroups = null;
                }
                if (Nodes.Count > 0)
                {
                    Nodes.Clear();
                }

                for (var i = 0; i < oldNodes.Length; i++)
                {
                    var oldNode = oldNodes[i];
                    oldNode.ExpansionChanged -= OnObservedNodeExpansionChanged;
                    oldNode.ChildrenChanged -= OnObservedNodeChildrenChanged;
                }

                if (VisibleNodes.Count > 0)
                {
                    VisibleNodes.Clear();
                }

                for (var i = 0; i < oldContainers.Length; i++)
                {
                    var oldContainer = oldContainers[i];
                    oldContainer.ExpansionChanged -= OnObservedContainerNodeExpansionChanged;
                    oldContainer.ChildrenChanged -= OnObservedContainerNodeChildrenChanged;
                }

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
            NonResidentSceneSearchResolver = null;
            ResolveNonResidentMatchForSelectionAsync = null;
            NonResidentMatchSelectedHandler = null;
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
            CancellationTokenSource? canceledMat;
            CancellationTokenSource? canceledExpand;
            CancellationTokenSource? canceledHydration;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CancelActiveContainerFilterLocked();
                canceledMat = _containerMaterializationCts;
                _containerMaterializationCts = null;
                _containerMaterializationGeneration++;
                canceledExpand = DetachSubtreeExpandCtsLocked();
                canceledHydration = DetachMatchHydrationCtsLocked();
                shouldDisposeSearchSession = _ownsSearchSession;
            }

            CancelAndDisposeCts(canceledMat);
            CancelAndDisposeCts(canceledExpand);
            CancelCtsOnly(canceledHydration);
            ResolveNonResidentMatchForSelectionAsync = null;
            NonResidentMatchSelectedHandler = null;
            NonResidentSceneSearchResolver = null;

            if (shouldDisposeSearchSession)
            {
                _searchSession.Dispose();
            }
        }

        private CancellationTokenSource? DetachMatchHydrationCtsLocked()
        {
            var previous = _matchHydrationCts;
            _matchHydrationCts = null;
            _matchNavigationGeneration++;
            return previous;
        }

        private static void CancelCtsOnly(CancellationTokenSource? cts)
        {
            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private CancellationTokenSource? RotateContainerMaterializationCtsLocked()
        {
            var previous = _containerMaterializationCts;
            _containerMaterializationCts = _disposed ? null : new CancellationTokenSource();
            _containerMaterializationGeneration++;
            return previous;
        }

        private CancellationTokenSource? DetachSubtreeExpandCtsLocked()
        {
            var previous = _subtreeExpandCts;
            _subtreeExpandCts = null;
            _subtreeExpandGeneration++;
            return previous;
        }

        private static void CancelAndDisposeCts(CancellationTokenSource? cts)
        {
            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }

        private void CancelActiveContainerFilter()
        {
            lock (_stateLock)
            {
                CancelActiveContainerFilterLocked();
            }
        }

        private bool ClearActiveContainerSearchStateLocked()
        {
            var hadMore = HasMoreContainerSearchMatchesLocked();
            _activeContainerSearchQuery = string.Empty;
            _activeContainerSearchTotalMatches = 0;
            _activeContainerSearchDisplayedMatches = 0;
            _activeContainerSearchLoadMoreNode = null;
            _isLoadingMoreContainerSearchMatches = false;
            _loadingMoreContainerSearchQuery = string.Empty;
            _loadingMoreContainerSearchLimit = 0;
            return hadMore;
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
            CancelCtsOnly(DetachMatchHydrationCtsLocked());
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
