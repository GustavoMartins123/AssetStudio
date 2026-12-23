#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class FlatMonoBehaviourNodeViewModel : ViewModelBase
    {
        private readonly Action<FlatMonoBehaviourNodeViewModel>? _onExpansionToggled;
        private bool _isExpanded;
        private bool _suppressCallback;
        private bool _loadMoreConsumed;

        public FlatMonoBehaviourNodeViewModel(
            AssetPropertyNode node,
            int depth,
            Action<FlatMonoBehaviourNodeViewModel>? onExpansionToggled = null)
        {
            Node = node ?? throw new ArgumentNullException(nameof(node));
            Depth = Math.Max(0, depth);
            _isExpanded = node.IsExpanded;
            _onExpansionToggled = onExpansionToggled;
        }

        public AssetPropertyNode Node { get; }
        public int Depth { get; }
        public double IndentWidth => Depth * 14.0;
        public string Name => Node.Name;
        public string ValueText => Node.ValueText;
        public string TypeHint => Node.TypeHint;
        public string Path => Node.Path;
        public AssetReferenceItem? PPtrTarget => Node.PPtrTarget;
        public bool IsPPtr => Node.IsPPtr;
        public bool IsNavigablePPtr => Node.IsNavigablePPtr;
        public bool HasScalarOrSummaryValue => Node.HasScalarOrSummaryValue;
        public bool HasTypeHint => Node.HasTypeHint;
        public bool HasChildren => Node.HasChildren;
        public bool HasExpandableChildren => Node.HasChildren && !Node.IsLoadMoreNode;
        public bool ShowExpanderSpacer => !HasExpandableChildren;
        public bool IsLoadMoreNode => Node.IsLoadMoreNode;
        public bool CanLoadMore => Node.CanLoadMore && !_loadMoreConsumed;

        internal bool TryConsumeLoadMore()
        {
            if (!IsLoadMoreNode || _loadMoreConsumed || !Node.CanLoadMore)
            {
                return false;
            }

            _loadMoreConsumed = true;
            return true;
        }
        public string PPtrDisplayLabel => Node.PPtrDisplayLabel;
        public string PPtrTooltip => Node.PPtrTooltip;
        public string ExpandGlyph => _isExpanded ? "▾" : "▸";

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value)
                {
                    return;
                }

                _isExpanded = value;
                Node.IsExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ExpandGlyph));
                if (!_suppressCallback)
                {
                    _onExpansionToggled?.Invoke(this);
                }
            }
        }

        internal void SetExpandedSilently(bool value)
        {
            _suppressCallback = true;
            try
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    Node.IsExpanded = value;
                    OnPropertyChanged(nameof(IsExpanded));
                    OnPropertyChanged(nameof(ExpandGlyph));
                }
                else if (Node.IsExpanded != value)
                {
                    Node.IsExpanded = value;
                }
            }
            finally
            {
                _suppressCallback = false;
            }
        }
    }

    public sealed partial class PreviewSessionViewModel
    {
        private BulkObservableCollection<FlatMonoBehaviourNodeViewModel>? _flatMonoBehaviourNodes;
        private IReadOnlyList<AssetPropertyNode> _flatMonoBehaviourSourceRoots = Array.Empty<AssetPropertyNode>();
        private FlatMonoBehaviourNodeViewModel? _selectedFlatMonoBehaviourNode;
        private string? _lastSelectedMonoBehaviourPath;
        private bool _isMonoBehaviourFiltering;
        private bool _isMonoBehaviourJsonLoading;
        private Func<CancellationToken, (string FullText, string DisplayText)>? _deferredMonoBehaviourJsonFactory;
        private bool _monoBehaviourJsonMaterialized;
        private CancellationTokenSource? _monoBehaviourFilterCts;
        private long _monoBehaviourFilterRequestId;
        private CancellationTokenSource? _monoBehaviourJsonCts;
        private long _monoBehaviourJsonRequestId;
        private readonly object _monoBehaviourVirtualizationLock = new();
        private List<FlatMonoBehaviourNodeViewModel>? _flatMbInsertScratch = new();
        private Stack<(AssetPropertyNode Node, int Depth)>? _flatMbStackScratch = new();
        private bool _suppressFlatMbToggle;
        private int _monoBehaviourFilterDebounceMs = 150;

        public BulkObservableCollection<FlatMonoBehaviourNodeViewModel> FlatMonoBehaviourNodes =>
            _flatMonoBehaviourNodes ??= new BulkObservableCollection<FlatMonoBehaviourNodeViewModel>();

        public FlatMonoBehaviourNodeViewModel? SelectedFlatMonoBehaviourNode
        {
            get => _selectedFlatMonoBehaviourNode;
            set
            {
                if (SetProperty(ref _selectedFlatMonoBehaviourNode, value) && value != null && !string.IsNullOrEmpty(value.Path))
                {
                    Volatile.Write(ref _lastSelectedMonoBehaviourPath, value.Path);
                }
            }
        }

        public bool IsMonoBehaviourFiltering
        {
            get => _isMonoBehaviourFiltering;
            private set => SetProperty(ref _isMonoBehaviourFiltering, value);
        }

        public bool IsMonoBehaviourJsonLoading
        {
            get => _isMonoBehaviourJsonLoading;
            private set => SetProperty(ref _isMonoBehaviourJsonLoading, value);
        }

        public bool HasDeferredMonoBehaviourJson =>
            Volatile.Read(ref _deferredMonoBehaviourJsonFactory) != null && !Volatile.Read(ref _monoBehaviourJsonMaterialized);

        public int MonoBehaviourFilterDebounceMs
        {
            get => _monoBehaviourFilterDebounceMs;
            set => _monoBehaviourFilterDebounceMs = Math.Max(0, value);
        }

        public void ShowMonoBehaviourTreeDeferredJson(
            AssetItem? asset,
            MonoBehaviourTreeBuildResult treeResult,
            Func<CancellationToken, (string FullText, string DisplayText)>? deferredJsonFactory,
            string? precomputedFullJson = null,
            string? precomputedDisplayJson = null)
        {
            ArgumentNullException.ThrowIfNull(treeResult);
            if (IsDisposed)
            {
                return;
            }

            var hasPrecomputed = precomputedFullJson != null || deferredJsonFactory == null;
            var fullJson = hasPrecomputed ? (precomputedFullJson ?? string.Empty) : string.Empty;
            var displayJson = hasPrecomputed ? (precomputedDisplayJson ?? TruncatePreviewText(fullJson)) : string.Empty;

            DispatchIfAlive(() =>
            {
                CancelMonoBehaviourVirtualizationWork();
                Volatile.Write(ref _lastSelectedMonoBehaviourPath, null);
                SelectedFlatMonoBehaviourNode = null;

                ClearGameObjectInspectorCore();
                ClearComputeShaderPreviewCore();
                ActiveKind = PreviewSurfaceKind.MonoBehaviour;
                if (asset != null)
                {
                    ActiveAsset = asset;
                }

                var title = !string.IsNullOrWhiteSpace(treeResult.ScriptTitle)
                    ? treeResult.ScriptTitle
                    : (asset?.Name ?? "MonoBehaviour");
                PreviewTitle = title;
                MonoBehaviourScriptTitle = title;
                MonoBehaviourSummaryText = treeResult.SummaryText ?? string.Empty;
                MonoBehaviourPPtrCount = treeResult.PPtrCount;

                var hadDeferred = HasDeferredMonoBehaviourJson;
                if (hasPrecomputed)
                {
                    Volatile.Write(ref _deferredMonoBehaviourJsonFactory, null);
                    Volatile.Write(ref _monoBehaviourJsonMaterialized, true);
                }
                else
                {
                    Volatile.Write(ref _deferredMonoBehaviourJsonFactory, deferredJsonFactory);
                    Volatile.Write(ref _monoBehaviourJsonMaterialized, false);
                }
                if (hadDeferred != HasDeferredMonoBehaviourJson)
                {
                    OnPropertyChanged(nameof(HasDeferredMonoBehaviourJson));
                }

                MonoBehaviourFullJsonText = fullJson;
                MonoBehaviourJsonText = displayJson;
                HasDialoguePreview = false;
                IsDialogueCardsVisible = false;
                TextContent = displayJson;

                _allMonoBehaviourTreeRoots = treeResult.Roots ?? Array.Empty<AssetPropertyNode>();
                SetProperty(ref _monoBehaviourFilterText, string.Empty, nameof(MonoBehaviourFilterText));
                IsMonoBehaviourJsonMode = false;
                HasMonoBehaviourTree = true;
                MonoBehaviourTreeRoots.ReplaceAll(_allMonoBehaviourTreeRoots);
                RebuildFlatMonoBehaviourNodesCore(_allMonoBehaviourTreeRoots, preserveSelection: false);
                IsLoading = false;
            });
        }

        public void SyncFlatMonoBehaviourNodesFromRoots(IReadOnlyList<AssetPropertyNode>? roots, bool preserveSelection = true)
        {
            var effectiveRoots = roots ?? Array.Empty<AssetPropertyNode>();
            DispatchIfAlive(() =>
            {
                RebuildFlatMonoBehaviourNodesCore(effectiveRoots, preserveSelection);
            });
        }

        public void ClearFlatMonoBehaviourNodes()
        {
            DispatchIfAlive(ClearMonoBehaviourVirtualizationCore);
        }

        public void ClearMonoBehaviourVirtualizationCore()
        {
            CancelMonoBehaviourVirtualizationWork();
            var hadDeferred = HasDeferredMonoBehaviourJson;
            Volatile.Write(ref _deferredMonoBehaviourJsonFactory, null);
            Volatile.Write(ref _monoBehaviourJsonMaterialized, false);
            if (hadDeferred != HasDeferredMonoBehaviourJson)
            {
                OnPropertyChanged(nameof(HasDeferredMonoBehaviourJson));
            }
            _flatMonoBehaviourSourceRoots = Array.Empty<AssetPropertyNode>();
            Volatile.Write(ref _lastSelectedMonoBehaviourPath, null);
            SelectedFlatMonoBehaviourNode = null;
            if (_flatMonoBehaviourNodes is { Count: > 0 })
            {
                _flatMonoBehaviourNodes.Clear();
            }
            IsMonoBehaviourFiltering = false;
            IsMonoBehaviourJsonLoading = false;
        }

        public void OnMonoBehaviourViewModeChanged(bool jsonMode)
        {
            if (!jsonMode || !HasDeferredMonoBehaviourJson || IsDisposed)
            {
                return;
            }

            AssetStudio.AsyncTaskObserver.Observe(
                EnsureMonoBehaviourJsonMaterializedAsync(),
                "materialize-monobehaviour-json");
        }

        public async Task<(string FullText, string DisplayText)> EnsureMonoBehaviourJsonMaterializedAsync(
            CancellationToken externalToken = default)
        {
            if (IsDisposed)
            {
                return (string.Empty, string.Empty);
            }

            var factory = Volatile.Read(ref _deferredMonoBehaviourJsonFactory);
            if (factory == null || Volatile.Read(ref _monoBehaviourJsonMaterialized))
            {
                return (MonoBehaviourFullJsonText, MonoBehaviourJsonText);
            }

            CancellationTokenSource linkedCts;
            long requestId;
            lock (_monoBehaviourVirtualizationLock)
            {
                if (IsDisposed)
                {
                    return (string.Empty, string.Empty);
                }

                CancelJsonCtsLocked();
                linkedCts = externalToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                    : new CancellationTokenSource();
                _monoBehaviourJsonCts = linkedCts;
                requestId = ++_monoBehaviourJsonRequestId;
            }

            DispatchIfAlive(() =>
            {
                if (IsJsonRequestCurrent(requestId))
                {
                    IsMonoBehaviourJsonLoading = true;
                }
            });

            try
            {
                var token = linkedCts.Token;
                var result = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return factory(token);
                }, token).ConfigureAwait(false);

                if (!IsJsonRequestCurrent(requestId) || token.IsCancellationRequested)
                {
                    return (string.Empty, string.Empty);
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancelReg = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), tcs);
                if (IsDisposed)
                {
                    tcs.TrySetCanceled();
                    return (string.Empty, string.Empty);
                }

                DispatchIfAlive(() =>
                {
                    try
                    {
                        if (IsJsonRequestCurrent(requestId))
                        {
                            var hadDeferred = HasDeferredMonoBehaviourJson;
                            Volatile.Write(ref _deferredMonoBehaviourJsonFactory, null);
                            Volatile.Write(ref _monoBehaviourJsonMaterialized, true);
                            MonoBehaviourFullJsonText = result.FullText;
                            MonoBehaviourJsonText = result.DisplayText;
                            TextContent = result.DisplayText;
                            IsMonoBehaviourJsonLoading = false;
                            if (hadDeferred != HasDeferredMonoBehaviourJson)
                            {
                                OnPropertyChanged(nameof(HasDeferredMonoBehaviourJson));
                            }
                        }
                    }
                    finally
                    {
                        tcs.TrySetResult();
                    }
                });

                if (IsDisposed)
                {
                    tcs.TrySetCanceled();
                    return (string.Empty, string.Empty);
                }

                await tcs.Task.ConfigureAwait(false);
                return IsJsonRequestCurrent(requestId) ? result : (string.Empty, string.Empty);
            }
            catch (OperationCanceledException)
            {
                return (string.Empty, string.Empty);
            }
            finally
            {
                var shouldClearLoading = false;
                lock (_monoBehaviourVirtualizationLock)
                {
                    if (requestId == _monoBehaviourJsonRequestId)
                    {
                        shouldClearLoading = true;
                    }
                    if (ReferenceEquals(_monoBehaviourJsonCts, linkedCts))
                    {
                        _monoBehaviourJsonCts = null;
                    }
                }

                linkedCts.Dispose();
                if (shouldClearLoading && !IsDisposed)
                {
                    DispatchIfAlive(() =>
                    {
                        if (IsJsonRequestCurrent(requestId))
                        {
                            IsMonoBehaviourJsonLoading = false;
                        }
                    });
                }
            }
        }

        public void ExpandAllFlatMonoBehaviourNodes()
        {
            DispatchIfAlive(() =>
            {
                var roots = _flatMonoBehaviourSourceRoots.Count > 0 ? _flatMonoBehaviourSourceRoots : _allMonoBehaviourTreeRoots;
                if (roots.Count == 0)
                {
                    return;
                }

                var previousSelectionPath = Volatile.Read(ref _lastSelectedMonoBehaviourPath);
                _suppressFlatMbToggle = true;
                try
                {
                    var stack = new Stack<AssetPropertyNode>(roots.Count);
                    var visited = new HashSet<AssetPropertyNode>(ReferenceEqualityComparer.Instance);
                    for (var i = roots.Count - 1; i >= 0; i--)
                    {
                        stack.Push(roots[i]);
                    }

                    while (stack.Count > 0)
                    {
                        var current = stack.Pop();
                        if (current.IsLoadMoreNode || !visited.Add(current))
                        {
                            continue;
                        }

                        if (current.HasDeferredChildren)
                        {
                            current.EnsureChildrenMaterialized();
                        }

                        var children = current.Children;
                        if (children.Count > 0)
                        {
                            current.IsExpanded = true;
                            for (var i = children.Count - 1; i >= 0; i--)
                            {
                                var child = children[i];
                                if (!child.IsLoadMoreNode && child.HasChildren)
                                {
                                    stack.Push(child);
                                }
                            }
                        }
                    }

                    var flat = BuildFlatList(roots, OnFlatMonoBehaviourNodeExpansionToggled, CancellationToken.None);
                    FlatMonoBehaviourNodes.ReplaceAll(flat);
                    RestoreFlatSelectionByPath(flat, previousSelectionPath);
                }
                finally
                {
                    _suppressFlatMbToggle = false;
                }
            });
        }

        public void CollapseAllFlatMonoBehaviourNodes()
        {
            DispatchIfAlive(() =>
            {
                var roots = _flatMonoBehaviourSourceRoots.Count > 0 ? _flatMonoBehaviourSourceRoots : _allMonoBehaviourTreeRoots;
                if (roots.Count == 0)
                {
                    return;
                }

                var selectedRootPath = GetRootPathForSelection();
                _suppressFlatMbToggle = true;
                try
                {
                    MonoBehaviourTreeBuilder.SetExpandedRecursive(roots, isExpanded: false);
                    var flat = new List<FlatMonoBehaviourNodeViewModel>(roots.Count);
                    for (var i = 0; i < roots.Count; i++)
                    {
                        flat.Add(new FlatMonoBehaviourNodeViewModel(roots[i], depth: 0, OnFlatMonoBehaviourNodeExpansionToggled));
                    }

                    FlatMonoBehaviourNodes.ReplaceAll(flat);
                    RestoreFlatSelectionByPath(flat, selectedRootPath);
                }
                finally
                {
                    _suppressFlatMbToggle = false;
                }
            });
        }

        public void LoadMoreMonoBehaviourItems(FlatMonoBehaviourNodeViewModel? loadMoreRow)
        {
            if (loadMoreRow == null || !loadMoreRow.IsLoadMoreNode || !loadMoreRow.CanLoadMore || IsDisposed)
            {
                return;
            }

            DispatchIfAlive(() =>
            {
                var collection = FlatMonoBehaviourNodes;
                var idx = FindFlatRowIndex(collection, loadMoreRow);
                if (idx < 0)
                {
                    return;
                }

                if (!loadMoreRow.TryConsumeLoadMore())
                {
                    return;
                }

                var nextNodes = loadMoreRow.Node.PeekLoadMoreItems();
                if (nextNodes.Count == 0)
                {
                    collection.RemoveRange(idx, 1);
                    return;
                }

                var wasSelected = ReferenceEquals(_selectedFlatMonoBehaviourNode, loadMoreRow);
                var inserted = new List<FlatMonoBehaviourNodeViewModel>(nextNodes.Count);
                for (var i = 0; i < nextNodes.Count; i++)
                {
                    CollectVisibleFlatSubtree(nextNodes[i], loadMoreRow.Depth, inserted);
                }

                collection.RemoveRange(idx, 1);
                collection.InsertRange(idx, inserted);
                if (wasSelected && inserted.Count > 0)
                {
                    SelectedFlatMonoBehaviourNode = inserted[0];
                }
            });
        }

        public void ScheduleFilterFlatMonoBehaviourNodes(string? query)
        {
            if (IsDisposed)
            {
                return;
            }

            AssetStudio.AsyncTaskObserver.Observe(
                FilterFlatMonoBehaviourNodesAsync(query),
                "filter-monobehaviour-tree");
        }

        public async Task FilterFlatMonoBehaviourNodesAsync(
            string? query,
            int? debounceMs = null,
            CancellationToken externalToken = default)
        {
            if (IsDisposed)
            {
                return;
            }

            var sourceRoots = _allMonoBehaviourTreeRoots;
            var normalizedQuery = query ?? string.Empty;
            var effectiveDebounce = debounceMs.HasValue
                ? Math.Max(0, debounceMs.Value)
                : (string.IsNullOrWhiteSpace(normalizedQuery) ? 0 : _monoBehaviourFilterDebounceMs);

            CancellationTokenSource cts;
            long requestId;
            lock (_monoBehaviourVirtualizationLock)
            {
                if (IsDisposed)
                {
                    return;
                }

                CancelFilterCtsLocked();
                cts = externalToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                    : new CancellationTokenSource();
                _monoBehaviourFilterCts = cts;
                requestId = ++_monoBehaviourFilterRequestId;
            }

            try
            {
                var token = cts.Token;
                if (sourceRoots.Count == 0)
                {
                    DispatchIfAlive(() =>
                    {
                        if (IsFilterRequestCurrent(requestId))
                        {
                            _flatMonoBehaviourSourceRoots = Array.Empty<AssetPropertyNode>();
                            if (_flatMonoBehaviourNodes is { Count: > 0 })
                            {
                                _flatMonoBehaviourNodes.Clear();
                            }
                            IsMonoBehaviourFiltering = false;
                        }
                    });
                    return;
                }

                if (effectiveDebounce > 0)
                {
                    await Task.Delay(effectiveDebounce, token).ConfigureAwait(false);
                }

                if (!IsFilterRequestCurrent(requestId) || token.IsCancellationRequested)
                {
                    return;
                }

                DispatchIfAlive(() =>
                {
                    if (IsFilterRequestCurrent(requestId))
                    {
                        IsMonoBehaviourFiltering = true;
                    }
                });

                var selectedPathSnapshot = Volatile.Read(ref _lastSelectedMonoBehaviourPath);
                var (filteredRoots, flatRows) = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var filtered = MonoBehaviourTreeBuilder.FilterTree(sourceRoots, normalizedQuery, token);
                    var flattened = BuildFlatList(filtered, OnFlatMonoBehaviourNodeExpansionToggled, token);
                    return (filtered, flattened);
                }, token).ConfigureAwait(false);

                if (!IsFilterRequestCurrent(requestId) || token.IsCancellationRequested)
                {
                    return;
                }

                DispatchIfAlive(() =>
                {
                    if (!IsFilterRequestCurrent(requestId) || token.IsCancellationRequested)
                    {
                        return;
                    }

                    _flatMonoBehaviourSourceRoots = filteredRoots;
                    MonoBehaviourTreeRoots.ReplaceAll(filteredRoots);
                    FlatMonoBehaviourNodes.ReplaceAll(flatRows);
                    RestoreFlatSelectionByPath(flatRows, selectedPathSnapshot);
                    IsMonoBehaviourFiltering = false;
                });
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                var shouldClear = false;
                lock (_monoBehaviourVirtualizationLock)
                {
                    if (requestId == _monoBehaviourFilterRequestId)
                    {
                        shouldClear = true;
                    }
                    if (ReferenceEquals(_monoBehaviourFilterCts, cts))
                    {
                        _monoBehaviourFilterCts = null;
                    }
                }

                cts.Dispose();
                if (shouldClear && !IsDisposed)
                {
                    DispatchIfAlive(() =>
                    {
                        if (IsFilterRequestCurrent(requestId))
                        {
                            IsMonoBehaviourFiltering = false;
                        }
                    });
                }
            }
        }

        internal void DisposeMonoBehaviourVirtualization()
        {
            CancelMonoBehaviourVirtualizationWork();
            Volatile.Write(ref _deferredMonoBehaviourJsonFactory, null);
            _flatMonoBehaviourSourceRoots = Array.Empty<AssetPropertyNode>();
            _selectedFlatMonoBehaviourNode = null;
            _flatMbInsertScratch = null;
            _flatMbStackScratch = null;
        }

        private void RebuildFlatMonoBehaviourNodesCore(IReadOnlyList<AssetPropertyNode> roots, bool preserveSelection)
        {
            var previousPath = preserveSelection ? Volatile.Read(ref _lastSelectedMonoBehaviourPath) : null;
            if (!preserveSelection)
            {
                Volatile.Write(ref _lastSelectedMonoBehaviourPath, null);
            }
            _flatMonoBehaviourSourceRoots = roots;
            var flat = BuildFlatList(roots, OnFlatMonoBehaviourNodeExpansionToggled, CancellationToken.None);
            FlatMonoBehaviourNodes.ReplaceAll(flat);
            if (preserveSelection)
            {
                RestoreFlatSelectionByPath(flat, previousPath);
            }
            else
            {
                SelectedFlatMonoBehaviourNode = null;
            }
        }

        private void OnFlatMonoBehaviourNodeExpansionToggled(FlatMonoBehaviourNodeViewModel row)
        {
            if (_suppressFlatMbToggle || IsDisposed)
            {
                return;
            }

            DispatchIfAlive(() =>
            {
                if (_suppressFlatMbToggle || IsDisposed)
                {
                    return;
                }

                var collection = FlatMonoBehaviourNodes;
                var idx = FindFlatRowIndex(collection, row);
                if (idx < 0)
                {
                    return;
                }

                if (row.IsExpanded)
                {
                    if (idx + 1 < collection.Count && collection[idx + 1].Depth > row.Depth)
                    {
                        return;
                    }

                    row.Node.EnsureChildrenMaterialized();
                    var children = row.Node.Children;
                    if (children.Count == 0)
                    {
                        return;
                    }

                    var scratch = _flatMbInsertScratch ?? new List<FlatMonoBehaviourNodeViewModel>();
                    _flatMbInsertScratch = null;
                    scratch.Clear();
                    var lastCount = 0;
                    try
                    {
                        for (var i = 0; i < children.Count; i++)
                        {
                            CollectVisibleFlatSubtree(children[i], row.Depth + 1, scratch);
                        }

                        lastCount = scratch.Count;
                        if (lastCount > 0)
                        {
                            collection.InsertRange(idx + 1, scratch);
                        }
                    }
                    finally
                    {
                        scratch.Clear();
                        if (scratch.Capacity > 65536 && scratch.Capacity > lastCount * 4)
                        {
                            scratch.TrimExcess();
                        }
                        _flatMbInsertScratch ??= scratch;
                    }
                }
                else
                {
                    var end = idx + 1;
                    var targetDepth = row.Depth;
                    var selectionInsideRemoved = false;
                    var currentSelection = _selectedFlatMonoBehaviourNode;
                    while (end < collection.Count && collection[end].Depth > targetDepth)
                    {
                        if (!selectionInsideRemoved && ReferenceEquals(collection[end], currentSelection))
                        {
                            selectionInsideRemoved = true;
                        }
                        end++;
                    }

                    var removeCount = end - (idx + 1);
                    if (removeCount > 0)
                    {
                        collection.RemoveRange(idx + 1, removeCount);
                        if (selectionInsideRemoved)
                        {
                            SelectedFlatMonoBehaviourNode = row;
                        }
                    }
                }
            });
        }

        private void CollectVisibleFlatSubtree(
            AssetPropertyNode root,
            int rootDepth,
            List<FlatMonoBehaviourNodeViewModel> output)
        {
            var stack = _flatMbStackScratch ?? new Stack<(AssetPropertyNode Node, int Depth)>();
            _flatMbStackScratch = null;
            stack.Clear();
            try
            {
                stack.Push((root, rootDepth));
                while (stack.Count > 0)
                {
                    var (node, depth) = stack.Pop();
                    var row = new FlatMonoBehaviourNodeViewModel(node, depth, OnFlatMonoBehaviourNodeExpansionToggled);
                    output.Add(row);

                    if (node.IsExpanded && !node.IsLoadMoreNode)
                    {
                        var children = node.Children;
                        for (var i = children.Count - 1; i >= 0; i--)
                        {
                            stack.Push((children[i], depth + 1));
                        }
                    }
                }
            }
            finally
            {
                stack.Clear();
                if (stack.Capacity > 65536)
                {
                    stack.TrimExcess();
                }
                _flatMbStackScratch ??= stack;
            }
        }

        private static List<FlatMonoBehaviourNodeViewModel> BuildFlatList(
            IReadOnlyList<AssetPropertyNode> roots,
            Action<FlatMonoBehaviourNodeViewModel> onExpansionToggled,
            CancellationToken cancellationToken)
        {
            var result = new List<FlatMonoBehaviourNodeViewModel>(Math.Max(roots.Count, 16));
            var stack = new Stack<(AssetPropertyNode Node, int Depth)>(Math.Max(roots.Count, 16));
            var visited = new HashSet<AssetPropertyNode>(ReferenceEqualityComparer.Instance);
            for (var i = roots.Count - 1; i >= 0; i--)
            {
                stack.Push((roots[i], 0));
            }

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (node, depth) = stack.Pop();
                if (!visited.Add(node))
                {
                    continue;
                }
                result.Add(new FlatMonoBehaviourNodeViewModel(node, depth, onExpansionToggled));
                if (node.IsExpanded && !node.IsLoadMoreNode)
                {
                    var children = node.Children;
                    for (var i = children.Count - 1; i >= 0; i--)
                    {
                        stack.Push((children[i], depth + 1));
                    }
                }
            }

            return result;
        }

        private static int FindFlatRowIndex(
            IReadOnlyList<FlatMonoBehaviourNodeViewModel> collection,
            FlatMonoBehaviourNodeViewModel target)
        {
            for (var i = 0; i < collection.Count; i++)
            {
                if (ReferenceEquals(collection[i], target))
                {
                    return i;
                }
            }

            return -1;
        }

        private void RestoreFlatSelectionByPath(
            IReadOnlyList<FlatMonoBehaviourNodeViewModel> flatRows,
            string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                SelectedFlatMonoBehaviourNode = null;
                return;
            }

            for (var i = 0; i < flatRows.Count; i++)
            {
                if (string.Equals(flatRows[i].Path, path, StringComparison.Ordinal))
                {
                    SelectedFlatMonoBehaviourNode = flatRows[i];
                    return;
                }
            }

            SelectedFlatMonoBehaviourNode = null;
        }

        private string? GetRootPathForSelection()
        {
            var selected = _selectedFlatMonoBehaviourNode;
            if (selected == null)
            {
                return null;
            }

            var collection = FlatMonoBehaviourNodes;
            var idx = FindFlatRowIndex(collection, selected);
            if (idx < 0)
            {
                return null;
            }

            for (var i = idx; i >= 0; i--)
            {
                if (collection[i].Depth == 0)
                {
                    return collection[i].Path;
                }
            }

            return null;
        }

        private void CancelMonoBehaviourVirtualizationWork()
        {
            lock (_monoBehaviourVirtualizationLock)
            {
                CancelFilterCtsLocked();
                CancelJsonCtsLocked();
            }
        }

        private void CancelFilterCtsLocked()
        {
            _monoBehaviourFilterRequestId++;
            var cts = _monoBehaviourFilterCts;
            _monoBehaviourFilterCts = null;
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

        private void CancelJsonCtsLocked()
        {
            _monoBehaviourJsonRequestId++;
            var cts = _monoBehaviourJsonCts;
            _monoBehaviourJsonCts = null;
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

        private bool IsFilterRequestCurrent(long requestId)
        {
            lock (_monoBehaviourVirtualizationLock)
            {
                return !IsDisposed && requestId == _monoBehaviourFilterRequestId;
            }
        }

        private bool IsJsonRequestCurrent(long requestId)
        {
            lock (_monoBehaviourVirtualizationLock)
            {
                return !IsDisposed && requestId == _monoBehaviourJsonRequestId;
            }
        }
    }
}
