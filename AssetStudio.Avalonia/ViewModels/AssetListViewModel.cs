using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;

namespace AssetStudio.Avalonia.ViewModels
{
    public readonly record struct AssetSelectionKey(AssetHandleKey HandleKey, string? FallbackUniqueId)
    {
        public bool IsEmpty => HandleKey.IsEmpty && string.IsNullOrEmpty(FallbackUniqueId);
    }

    public sealed class AssetListViewModel : ViewModelBase, IDisposable
    {
        public const int ArenaViewportLruCapacity = 512;
        public const int ArenaInlineSortedMergeThreshold = 8192;

        private readonly Action<Action> _dispatchToUi;
        private readonly object _uiApplyLock = new();
        private long _visibleApplyVersion;
        private int _arenaViewportLruCapacity = ArenaViewportLruCapacity;

        private string _searchText = string.Empty;
        private string _classSearchText = string.Empty;
        private string _lastAppliedClassFilterTrimmed = string.Empty;
        private AssetClassItem? _selectedAssetClass;
        private string? _sortColumn;
        private bool _sortAscending = true;
        private bool _isArenaMode;
        private int _totalAssetCount;
        private int _visibleAssetCount;
        private int _selectedAssetCount;
        private string _statusSummary = "Ready";
        private bool _isAllTypesSelected = true;
        private AssetClassItem? _classFilterOverride;
        private bool _isRefreshing;
        private bool _isRefreshingClasses;
        private AssetListViewMode _viewMode = AssetListViewMode.Table;
        private AssetGalleryTileSize _galleryTileSize = AssetGalleryTileSize.Medium;

        private readonly HashSet<ClassIDType> _selectedClassTypes = new();
        private HashSet<ClassIDType> _exportableAssetTypes = new();
        private Dictionary<AssetHandleKey, AssetItem> _lazyAssetItemsByHandleId = new();
        private HashSet<AssetHandleKey> _exportableAssetHandleIds = new();

        private List<AssetItem> _eagerExportableAssets = new();
        private List<AssetItem> _eagerVisibleAssets = new();
        private List<AssetClassItem> _allAssetClasses = new();

        private ProjectIndex? _projectIndex;
        private AssetIndexArena? _arena;
        private Func<int, AssetItem>? _customArenaMaterializer;
        private readonly List<int> _exportableArenaIndices = new();
        private ulong[] _exportableArenaBitset = Array.Empty<ulong>();
        private int[]? _cachedExportableSubsetSnapshot;
        private int _cachedExportableSnapshotCount = -1;
        private long _exportableVersion;
        private bool _exportableIsFullIdentity;
        private int[] _visibleArenaIndices = Array.Empty<int>();
        private int _visibleArenaCount;
        private bool _visibleArenaIsIdentity;
        private bool _visibleArenaIsStrictlyIncreasing;
        private WeakReference<Dictionary<int, int>>? _visibleArenaRowByArenaIndex;
        private AssetIndexArena? _lastFilteredArena;
        private long _lastFilteredArenaMutationVersion;
        private long _lastFilteredExportableVersion;
        private int _lastFilteredArenaCount;
        private string _lastFilteredTextTrimmed = string.Empty;
        private AssetClassItem? _lastFilteredClassOverride;
        private bool _lastFilteredAllTypes = true;
        private ClassIDType[] _lastFilteredSelectedTypes = Array.Empty<ClassIDType>();
        private int[] _lastFilteredIndices = Array.Empty<int>();
        private int _lastFilteredCount;
        private string? _lastFilteredSortColumn;
        private bool _lastFilteredSortDescending;
        private bool _hasLastFilterState;

        private readonly List<AssetItem> _selectedItems = new();
        private readonly HashSet<AssetSelectionKey> _selectedKeys = new();
        private AssetItem? _primarySelectedItem;
        private AssetSelectionKey _primarySelectedKey;

        private CancellationTokenSource? _activeQueryCts;
        private int _queryVersion;
        private CancellationTokenSource? _arenaCoalescedSortCts;
        private int _arenaCoalescedSortVersion;
        private bool _disposed;

        public AssetListViewModel(Action<Action>? dispatchToUi = null)
        {
            _dispatchToUi = dispatchToUi ?? (static action => action());
            VisibleItems = new VirtualAssetList();
            VisibleItems.ReplaceBacking(_eagerVisibleAssets);
            AssetClasses = new BulkObservableCollection<AssetClassItem>();
        }

        public VirtualAssetList VisibleItems { get; }

        public BulkObservableCollection<AssetClassItem> AssetClasses { get; }

        public IReadOnlyList<AssetClassItem> AllAssetClasses => _allAssetClasses;

        public string SearchText
        {
            get => _searchText;
            set => SetProperty(ref _searchText, value ?? string.Empty);
        }

        public AssetListViewMode ViewMode
        {
            get => _viewMode;
            set
            {
                if (SetProperty(ref _viewMode, value))
                {
                    OnPropertyChanged(nameof(IsTableViewMode));
                    OnPropertyChanged(nameof(IsGalleryViewMode));
                }
            }
        }

        public bool IsTableViewMode => _viewMode == AssetListViewMode.Table;
        public bool IsGalleryViewMode => _viewMode == AssetListViewMode.Gallery;

        public AssetGalleryTileSize GalleryTileSize
        {
            get => _galleryTileSize;
            set
            {
                if (SetProperty(ref _galleryTileSize, value))
                {
                    OnPropertyChanged(nameof(IsGalleryTileSmall));
                    OnPropertyChanged(nameof(IsGalleryTileMedium));
                    OnPropertyChanged(nameof(IsGalleryTileLarge));
                    OnPropertyChanged(nameof(GalleryCardWidth));
                    OnPropertyChanged(nameof(GalleryThumbHeight));
                }
            }
        }

        public bool IsGalleryTileSmall => _galleryTileSize == AssetGalleryTileSize.Small;
        public bool IsGalleryTileMedium => _galleryTileSize == AssetGalleryTileSize.Medium;
        public bool IsGalleryTileLarge => _galleryTileSize == AssetGalleryTileSize.Large;
        public double GalleryCardWidth => (double)_galleryTileSize;
        public double GalleryThumbHeight => _galleryTileSize switch
        {
            AssetGalleryTileSize.Small => 64.0,
            AssetGalleryTileSize.Large => 112.0,
            _ => 84.0
        };

        public void SetViewMode(AssetListViewMode mode) => ViewMode = mode;

        public void SetGalleryTileSize(AssetGalleryTileSize size) => GalleryTileSize = size;

        public string ClassSearchText
        {
            get => _classSearchText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _classSearchText, normalized))
                {
                    var trimmed = normalized.Trim();
                    PendingClassApply? pending = null;
                    lock (_uiApplyLock)
                    {
                        if (!string.Equals(trimmed, _lastAppliedClassFilterTrimmed, StringComparison.Ordinal))
                        {
                            pending = PrepareFilterAssetClassesLocked();
                        }
                    }

                    if (pending != null)
                    {
                        EmitPendingClassApply(pending);
                    }
                }
            }
        }

        public AssetClassItem? SelectedAssetClass
        {
            get => _selectedAssetClass;
            set => SetProperty(ref _selectedAssetClass, value);
        }

        public void SetClassSearchTextWithoutFiltering(string? text)
        {
            var normalized = text ?? string.Empty;
            SetProperty(ref _classSearchText, normalized, nameof(ClassSearchText));
        }

        public void ConfigureViewportLruCapacity(int capacity)
        {
            var nextCapacity = Math.Max(1, capacity);
            bool isArena;
            lock (_uiApplyLock)
            {
                _arenaViewportLruCapacity = nextCapacity;
                isArena = _isArenaMode;
            }

            if (isArena)
            {
                VisibleItems.ConfigureCacheCapacity(nextCapacity);
            }
        }

        public string? SortColumn
        {
            get => _sortColumn;
            set => SetProperty(ref _sortColumn, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        public bool SortAscending
        {
            get => _sortAscending;
            set
            {
                if (SetProperty(ref _sortAscending, value))
                {
                    OnPropertyChanged(nameof(SortDescending));
                }
            }
        }

        public bool SortDescending
        {
            get => !_sortAscending;
            set => SortAscending = !value;
        }

        public bool IsArenaMode
        {
            get => _isArenaMode;
            private set => SetProperty(ref _isArenaMode, value);
        }

        public int TotalAssetCount
        {
            get => _totalAssetCount;
            private set
            {
                if (SetProperty(ref _totalAssetCount, value))
                {
                    OnPropertyChanged(nameof(ExportableAssetCount));
                }
            }
        }

        public int ExportableAssetCount => _totalAssetCount;

        public int VisibleAssetCount
        {
            get => _visibleAssetCount;
            private set => SetProperty(ref _visibleAssetCount, value);
        }

        public int SelectedAssetCount
        {
            get => _selectedAssetCount;
            private set => SetProperty(ref _selectedAssetCount, value);
        }

        public string StatusSummary
        {
            get => _statusSummary;
            private set => SetProperty(ref _statusSummary, value ?? string.Empty);
        }

        public bool IsAllTypesSelected
        {
            get => _isAllTypesSelected;
            private set => SetProperty(ref _isAllTypesSelected, value);
        }

        public IReadOnlySet<ClassIDType> SelectedClassTypes => _selectedClassTypes;

        public IReadOnlySet<ClassIDType> AvailableClassTypes => _exportableAssetTypes;

        public AssetClassItem? ClassFilterOverride
        {
            get => _classFilterOverride;
            set
            {
                if (SetProperty(ref _classFilterOverride, value))
                {
                    OnPropertyChanged(nameof(HasClassFilterOverride));
                    OnPropertyChanged(nameof(ClassFilterButtonText));
                }
            }
        }

        public bool HasClassFilterOverride => _classFilterOverride != null;

        public string ClassFilterButtonText => _classFilterOverride != null
            ? $"Clear Class Filter ({_classFilterOverride.Name} v{_classFilterOverride.UnityVersion})"
            : "Clear Class Filter";

        public bool IsRefreshing
        {
            get => _isRefreshing;
            internal set => SetProperty(ref _isRefreshing, value);
        }

        public bool IsRefreshingClasses
        {
            get => _isRefreshingClasses;
            internal set => SetProperty(ref _isRefreshingClasses, value);
        }

        public IReadOnlyList<AssetItem> SelectedItems => _selectedItems;

        public IReadOnlySet<AssetSelectionKey> SelectedKeys => _selectedKeys;

        public AssetItem? PrimarySelectedItem => _primarySelectedItem;

        public AssetSelectionKey PrimarySelectedKey => _primarySelectedKey;

        internal List<AssetItem> EagerExportableAssets
        {
            get => _eagerExportableAssets;
            set
            {
                _eagerExportableAssets = value ?? new List<AssetItem>();
                UpdateCountsAndSummary();
            }
        }

        internal List<AssetItem> EagerVisibleAssets => _eagerVisibleAssets;

        internal List<int> ExportableArenaIndices => _exportableArenaIndices;

        internal int VisibleArenaCount => _visibleArenaCount;

        internal bool HasPendingArenaCoalescedSort => _arenaCoalescedSortCts != null;

        internal int CurrentQueryVersion => Volatile.Read(ref _queryVersion);

        internal bool IsQueryVersionCurrent(int queryVersion) => Volatile.Read(ref _queryVersion) == queryVersion;

        internal bool HasAppliedClassSearchFilter(string trimmedFilter)
        {
            lock (_uiApplyLock)
            {
                return string.Equals(_lastAppliedClassFilterTrimmed, trimmedFilter, StringComparison.Ordinal);
            }
        }

        internal Dictionary<AssetHandleKey, AssetItem> LazyAssetItemsByHandleId
        {
            get => _lazyAssetItemsByHandleId;
            set => _lazyAssetItemsByHandleId = value ?? new Dictionary<AssetHandleKey, AssetItem>();
        }

        internal HashSet<AssetHandleKey> ExportableAssetHandleIds
        {
            get => _exportableAssetHandleIds;
            set => _exportableAssetHandleIds = value ?? new HashSet<AssetHandleKey>();
        }

        internal HashSet<ClassIDType> ExportableAssetTypes
        {
            get => _exportableAssetTypes;
            set
            {
                _exportableAssetTypes = value ?? new HashSet<ClassIDType>();
                OnPropertyChanged(nameof(AvailableClassTypes));
            }
        }

        public AssetIndexArena? Arena => _arena ?? _projectIndex?.Arena;

        public ProjectIndex? ProjectIndex => _projectIndex;

        public static bool TryGetAssetSelectionKey(AssetItem? item, out AssetSelectionKey key)
        {
            if (item == null)
            {
                key = default;
                return false;
            }

            if (item.Handle != null && item.Handle.TryGetKey(out var handleKey))
            {
                key = new AssetSelectionKey(handleKey, null);
                return true;
            }

            var uid = item.Handle != null ? item.Handle.UniqueID : item.UniqueID;
            if (!string.IsNullOrEmpty(uid))
            {
                key = new AssetSelectionKey(default, uid);
                return true;
            }

            key = default;
            return false;
        }

        public static string? GetAssetUniqueKey(AssetItem? item)
        {
            if (item == null)
            {
                return null;
            }

            return item.Handle != null ? item.Handle.UniqueID : item.UniqueID;
        }

        public void SelectAllClassTypes()
        {
            bool allTypesChanged;
            lock (_uiApplyLock)
            {
                _selectedClassTypes.Clear();
                allTypesChanged = !_isAllTypesSelected;
                _isAllTypesSelected = true;
            }

            if (allTypesChanged)
            {
                OnPropertyChanged(nameof(IsAllTypesSelected));
            }
            OnPropertyChanged(nameof(SelectedClassTypes));
        }

        public void SetSelectedClassTypes(IEnumerable<ClassIDType>? types)
        {
            bool allTypesChanged;
            lock (_uiApplyLock)
            {
                _selectedClassTypes.Clear();
                var nextAll = types == null;
                if (types != null)
                {
                    foreach (var t in types)
                    {
                        _selectedClassTypes.Add(t);
                    }
                }

                allTypesChanged = _isAllTypesSelected != nextAll;
                _isAllTypesSelected = nextAll;
            }

            if (allTypesChanged)
            {
                OnPropertyChanged(nameof(IsAllTypesSelected));
            }
            OnPropertyChanged(nameof(SelectedClassTypes));
        }

        public void SetClassTypeSelected(ClassIDType type, bool isSelected)
        {
            bool allTypesChanged;
            lock (_uiApplyLock)
            {
                allTypesChanged = SetClassTypeSelectedLocked(type, isSelected);
            }

            if (allTypesChanged)
            {
                OnPropertyChanged(nameof(IsAllTypesSelected));
            }
            OnPropertyChanged(nameof(SelectedClassTypes));
        }

        public void ToggleClassType(ClassIDType type)
        {
            bool allTypesChanged;
            lock (_uiApplyLock)
            {
                var currentlySelected = !_isAllTypesSelected && _selectedClassTypes.Contains(type);
                allTypesChanged = SetClassTypeSelectedLocked(type, !currentlySelected);
            }

            if (allTypesChanged)
            {
                OnPropertyChanged(nameof(IsAllTypesSelected));
            }
            OnPropertyChanged(nameof(SelectedClassTypes));
        }

        private bool SetClassTypeSelectedLocked(ClassIDType type, bool isSelected)
        {
            var prevAll = _isAllTypesSelected;
            if (isSelected)
            {
                _selectedClassTypes.Add(type);
                _isAllTypesSelected = false;
            }
            else
            {
                _selectedClassTypes.Remove(type);
                if (_selectedClassTypes.Count == 0)
                {
                    _isAllTypesSelected = true;
                }
            }

            return prevAll != _isAllTypesSelected;
        }

        public void SetClassFilterOverride(AssetClassItem? classFilter)
        {
            ClassFilterOverride = classFilter;
        }

        public void ClearClassFilterOverride()
        {
            ClassFilterOverride = null;
        }

        public void SetSelection(IEnumerable<AssetItem>? items, AssetItem? primaryItem = null)
        {
            bool countChanged;
            bool isArena;
            int[]? pinnedRows;
            lock (_uiApplyLock)
            {
                _selectedItems.Clear();
                _selectedKeys.Clear();
                _primarySelectedItem = null;
                _primarySelectedKey = default;

                if (items != null)
                {
                    foreach (var item in items)
                    {
                        if (item == null)
                        {
                            continue;
                        }

                        if (TryGetAssetSelectionKey(item, out var key))
                        {
                            if (_selectedKeys.Add(key))
                            {
                                _selectedItems.Add(item);
                            }
                        }
                        else if (!_selectedItems.Contains(item))
                        {
                            _selectedItems.Add(item);
                        }
                    }
                }

                var effectivePrimary = primaryItem ?? (_selectedItems.Count > 0 ? _selectedItems[0] : null);
                if (effectivePrimary != null)
                {
                    _primarySelectedItem = effectivePrimary;
                    if (TryGetAssetSelectionKey(effectivePrimary, out var pKey))
                    {
                        _primarySelectedKey = pKey;
                        if (_selectedKeys.Add(pKey))
                        {
                            _selectedItems.Add(effectivePrimary);
                        }
                    }
                }

                var nextCount = _selectedItems.Count;
                countChanged = _selectedAssetCount != nextCount;
                _selectedAssetCount = nextCount;
                isArena = _isArenaMode;
                pinnedRows = isArena ? ComputePinnedVisibleRowIndicesLocked(_selectedItems) : null;
            }

            if (isArena)
            {
                if (pinnedRows is { Length: > 0 })
                {
                    VisibleItems.SetPinnedRows(pinnedRows);
                }
                else
                {
                    VisibleItems.ClearPinnedRows();
                }
            }

            if (countChanged)
            {
                OnPropertyChanged(nameof(SelectedAssetCount));
            }
            OnPropertyChanged(nameof(SelectedItems));
            OnPropertyChanged(nameof(SelectedKeys));
            OnPropertyChanged(nameof(PrimarySelectedItem));
            OnPropertyChanged(nameof(PrimarySelectedKey));
        }

        public void SelectItem(AssetItem? item)
        {
            if (item == null)
            {
                ClearSelection();
                return;
            }

            SetSelection(new[] { item }, item);
        }

        public void ClearSelection()
        {
            SetSelection(null, null);
        }

        public void SetEagerAssets(
            IReadOnlyList<AssetItem>? exportableAssets,
            IReadOnlyList<AssetClassItem>? classItems = null,
            Dictionary<AssetHandleKey, AssetItem>? lazyItemsByHandleId = null,
            HashSet<AssetHandleKey>? exportableHandleIds = null,
            HashSet<ClassIDType>? exportableTypes = null,
            bool applyFilterImmediately = true)
        {
            bool arenaModeChanged;
            PendingClassApply classApply;
            PendingVisibleApply? visibleApply = null;
            PendingCountsApply? countsApply = null;
            lock (_uiApplyLock)
            {
                CancelPendingOperationsCore();
                ResetArenaStateCore();
                arenaModeChanged = _isArenaMode;
                _isArenaMode = false;

                _eagerExportableAssets = exportableAssets is { Count: > 0 }
                    ? exportableAssets.Where(static x => x != null).ToList()
                    : new List<AssetItem>();

                if (lazyItemsByHandleId != null && exportableHandleIds != null && exportableTypes != null)
                {
                    _lazyAssetItemsByHandleId = lazyItemsByHandleId;
                    _exportableAssetHandleIds = exportableHandleIds;
                    _exportableAssetTypes = exportableTypes;
                }
                else
                {
                    SyncExportableAssetHandleIdsCore();
                }

                var effectiveClasses = classItems ?? BuildEagerAssetClassItems(_eagerExportableAssets);
                classApply = PrepareSetAssetClassesLocked(effectiveClasses);

                if (applyFilterImmediately)
                {
                    var selectedTypes = GetEffectiveSelectedClassTypesSnapshot();
                    var filtered = AssetListQuery.Filter(_eagerExportableAssets, _classFilterOverride, selectedTypes, _searchText?.Trim(), CancellationToken.None);
                    var sorted = AssetListQuery.SortInPlace(filtered, _sortColumn, SortDescending);
                    visibleApply = PrepareReplaceVisibleEagerAssetsOwnedLocked(sorted);
                }
                else
                {
                    countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands: true);
                }
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            OnPropertyChanged(nameof(AvailableClassTypes));
            EmitPendingClassApply(classApply);
            if (visibleApply != null)
            {
                EmitPendingVisibleApply(visibleApply);
            }
            else if (countsApply is { } pendingCounts)
            {
                EmitPendingCountsApply(pendingCounts);
            }
        }

        public void ReplaceVisibleEagerAssets(IReadOnlyList<AssetItem>? items)
        {
            bool arenaModeChanged;
            PendingVisibleApply visibleApply;
            lock (_uiApplyLock)
            {
                arenaModeChanged = _isArenaMode;
                _isArenaMode = false;
                var list = items is { Count: > 0 }
                    ? items.Where(static x => x != null).ToList()
                    : new List<AssetItem>();
                visibleApply = PrepareReplaceVisibleEagerAssetsOwnedLocked(list);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            EmitPendingVisibleApply(visibleApply);
        }

        public void ReplaceVisibleEagerAssetsOwned(List<AssetItem> ownedItems)
        {
            ArgumentNullException.ThrowIfNull(ownedItems);
            bool arenaModeChanged;
            PendingVisibleApply visibleApply;
            lock (_uiApplyLock)
            {
                arenaModeChanged = _isArenaMode;
                _isArenaMode = false;
                visibleApply = PrepareReplaceVisibleEagerAssetsOwnedLocked(ownedItems);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            EmitPendingVisibleApply(visibleApply);
        }

        private PendingVisibleApply PrepareReplaceVisibleEagerAssetsOwnedLocked(List<AssetItem> ownedItems)
        {
            var capturedKeys = _selectedKeys.Count > 0 ? new HashSet<AssetSelectionKey>(_selectedKeys) : null;
            var capturedPrimaryKey = _primarySelectedKey;

            _eagerVisibleAssets = ownedItems;
            var applyVersion = Interlocked.Increment(ref _visibleApplyVersion);
            var selectionApply = capturedKeys != null
                ? (PendingSelectionApply?)PrepareRestoreEagerSelectionLocked(capturedKeys, capturedPrimaryKey)
                : null;
            var countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands: false);
            return PendingVisibleApply.ForEager(applyVersion, ownedItems, selectionApply, countsApply);
        }

        public void SyncExportableAssetHandleIds()
        {
            lock (_uiApplyLock)
            {
                SyncExportableAssetHandleIdsCore();
            }

            OnPropertyChanged(nameof(AvailableClassTypes));
        }

        private void SyncExportableAssetHandleIdsCore()
        {
            _lazyAssetItemsByHandleId.Clear();
            _exportableAssetHandleIds.Clear();
            _exportableAssetTypes.Clear();
            foreach (var item in _eagerExportableAssets)
            {
                if (item.Handle != null && item.Handle.TryGetKey(out var handleKey))
                {
                    _lazyAssetItemsByHandleId[handleKey] = item;
                    _exportableAssetHandleIds.Add(handleKey);
                }
                _exportableAssetTypes.Add(item.Type);
            }
        }

        public void BeginArenaMode(
            ProjectIndex? projectIndex = null,
            AssetIndexArena? arena = null,
            Func<int, AssetItem>? materializer = null)
        {
            bool arenaModeChanged;
            PendingCountsApply countsApply;
            lock (_uiApplyLock)
            {
                CancelPendingArenaCoalescedSort();
                _projectIndex = projectIndex;
                _arena = arena ?? projectIndex?.Arena;
                _customArenaMaterializer = materializer;
                arenaModeChanged = !_isArenaMode;
                _isArenaMode = true;
                countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands: true);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            EmitPendingCountsApply(countsApply);
        }

        public void SetArenaAssets(
            ProjectIndex projectIndex,
            IReadOnlyList<int>? exportableIndices = null,
            ulong[]? exportableBitset = null,
            HashSet<ClassIDType>? exportableTypes = null,
            IReadOnlyList<AssetClassItem>? classItems = null,
            Func<int, AssetItem>? materializer = null,
            bool applyFilterImmediately = true)
        {
            ArgumentNullException.ThrowIfNull(projectIndex);
            SetArenaAssetsCore(
                projectIndex,
                projectIndex.Arena,
                exportableIndices,
                exportableBitset,
                exportableTypes,
                classItems,
                materializer,
                applyFilterImmediately);
        }

        public void SetArenaAssets(
            AssetIndexArena arena,
            IReadOnlyList<int>? exportableIndices = null,
            Func<int, AssetItem>? materializer = null,
            IReadOnlyList<AssetClassItem>? classItems = null,
            bool applyFilterImmediately = true)
        {
            ArgumentNullException.ThrowIfNull(arena);
            SetArenaAssetsCore(
                projectIndex: null,
                arena: arena,
                exportableIndices: exportableIndices,
                exportableBitset: null,
                exportableTypes: null,
                classItems: classItems,
                materializer: materializer,
                applyFilterImmediately: applyFilterImmediately);
        }

        private void SetArenaAssetsCore(
            ProjectIndex? projectIndex,
            AssetIndexArena arena,
            IReadOnlyList<int>? exportableIndices,
            ulong[]? exportableBitset,
            HashSet<ClassIDType>? exportableTypes,
            IReadOnlyList<AssetClassItem>? classItems,
            Func<int, AssetItem>? materializer,
            bool applyFilterImmediately)
        {
            bool arenaModeChanged;
            PendingClassApply classApply;
            PendingVisibleApply? visibleApply = null;
            PendingCountsApply? countsApply = null;
            lock (_uiApplyLock)
            {
                CancelPendingOperationsCore();
                _projectIndex = projectIndex;
                _arena = arena;
                _customArenaMaterializer = materializer;
                arenaModeChanged = !_isArenaMode;
                _isArenaMode = true;

                _eagerExportableAssets.Clear();
                _eagerExportableAssets.TrimExcess();
                _eagerExportableAssets = new List<AssetItem>();
                _eagerVisibleAssets.Clear();
                _eagerVisibleAssets.TrimExcess();
                _eagerVisibleAssets = new List<AssetItem>();
                _lazyAssetItemsByHandleId.Clear();
                _lazyAssetItemsByHandleId.TrimExcess();
                _lazyAssetItemsByHandleId = new Dictionary<AssetHandleKey, AssetItem>();
                _exportableAssetHandleIds.Clear();
                _exportableAssetHandleIds.TrimExcess();
                _exportableAssetHandleIds = new HashSet<AssetHandleKey>();

                _exportableArenaIndices.Clear();
                InvalidateExportableSnapshotCacheCore();
                InvalidateLastArenaFilterStateCore();
                var arenaCount = arena.Count;
                if (exportableIndices != null)
                {
                    _exportableArenaIndices.EnsureCapacity(exportableIndices.Count);
                    for (var i = 0; i < exportableIndices.Count; i++)
                    {
                        var idx = exportableIndices[i];
                        if ((uint)idx < (uint)arenaCount)
                        {
                            _exportableArenaIndices.Add(idx);
                        }
                    }

                    _exportableIsFullIdentity = IsIdentityExportableList(_exportableArenaIndices, arenaCount);
                }
                else
                {
                    _exportableArenaIndices.EnsureCapacity(arenaCount);
                    for (var i = 0; i < arenaCount; i++)
                    {
                        _exportableArenaIndices.Add(i);
                    }

                    _exportableIsFullIdentity = true;
                }

                if (exportableBitset != null)
                {
                    _exportableArenaBitset = exportableBitset;
                }
                else
                {
                    _exportableArenaBitset = new ulong[(arenaCount + 63) >> 6];
                    for (var i = 0; i < _exportableArenaIndices.Count; i++)
                    {
                        var idx = _exportableArenaIndices[i];
                        _exportableArenaBitset[idx >> 6] |= 1UL << (idx & 63);
                    }
                }

                if (exportableTypes != null)
                {
                    _exportableAssetTypes = exportableTypes;
                }
                else
                {
                    _exportableAssetTypes = new HashSet<ClassIDType>();
                    for (var i = 0; i < _exportableArenaIndices.Count; i++)
                    {
                        _exportableAssetTypes.Add(arena.GetType(_exportableArenaIndices[i]));
                    }
                }

                var effectiveClasses = classItems ?? BuildArenaAssetClassItemsForIndices(arena, _exportableArenaIndices);
                classApply = PrepareSetAssetClassesLocked(effectiveClasses);

                if (applyFilterImmediately)
                {
                    var selectedTypes = GetEffectiveSelectedClassTypesSnapshot();
                    var trimmedFilter = _searchText?.Trim() ?? string.Empty;
                    var mutationVersion = arena.MutationVersion;
                    var sourceSnapshot = _exportableArenaIndices.ToArray();
                    var visible = AssetListQuery.FilterArena(
                        arena,
                        sourceSnapshot,
                        sourceSnapshot.Length,
                        _classFilterOverride,
                        selectedTypes,
                        trimmedFilter,
                        CancellationToken.None);
                    AssetListQuery.SortArenaInPlace(arena, visible, visible.Length, _sortColumn, SortDescending);

                    var isSorted = !string.IsNullOrEmpty(_sortColumn);
                    var isIdentity = !isSorted && IsIdentityArenaIndices(visible, visible.Length);
                    var isStrictlyIncreasing = !isSorted && (isIdentity || IsStrictlyIncreasingIndices(visible, visible.Length));
                    visibleApply = PrepareApplyVisibleArenaIndicesLocked(visible, visible.Length, isStrictlyIncreasing, isIdentity);
                    RecordLastArenaFilterStateCore(
                        arena,
                        mutationVersion,
                        _exportableVersion,
                        arenaCount,
                        trimmedFilter,
                        _classFilterOverride,
                        selectedTypes,
                        visible,
                        visible.Length,
                        _sortColumn,
                        SortDescending);
                }
                else
                {
                    countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands: true);
                }
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            OnPropertyChanged(nameof(AvailableClassTypes));
            EmitPendingClassApply(classApply);
            if (visibleApply != null)
            {
                EmitPendingVisibleApply(visibleApply);
            }
            else if (countsApply is { } pendingCounts)
            {
                EmitPendingCountsApply(pendingCounts);
            }
        }

        public void ApplyWarmArenaState(
            ProjectIndex projectIndex,
            IReadOnlyList<int> exportableIndices,
            ulong[]? exportableBitset,
            HashSet<ClassIDType>? exportableTypes,
            IReadOnlyList<AssetClassItem>? classItems,
            int[] visibleIndices,
            bool isStrictlyIncreasing,
            bool isIdentity)
        {
            ArgumentNullException.ThrowIfNull(projectIndex);
            ArgumentNullException.ThrowIfNull(exportableIndices);
            ArgumentNullException.ThrowIfNull(visibleIndices);

            bool arenaModeChanged;
            PendingClassApply classApply;
            PendingVisibleApply visibleApply;
            lock (_uiApplyLock)
            {
                CancelPendingOperationsCore();
                _projectIndex = projectIndex;
                _arena = projectIndex.Arena;
                arenaModeChanged = !_isArenaMode;
                _isArenaMode = true;

                _exportableArenaIndices.Clear();
                _exportableArenaIndices.AddRange(exportableIndices);
                InvalidateExportableSnapshotCacheCore();
                InvalidateLastArenaFilterStateCore();
                _exportableIsFullIdentity = IsIdentityExportableList(_exportableArenaIndices, projectIndex.Arena.Count);
                _exportableArenaBitset = exportableBitset ?? Array.Empty<ulong>();
                _exportableAssetTypes = exportableTypes ?? new HashSet<ClassIDType>();

                classApply = PrepareSetAssetClassesLocked(classItems ?? new List<AssetClassItem>());
                visibleApply = PrepareApplyVisibleArenaIndicesLocked(visibleIndices, visibleIndices.Length, isStrictlyIncreasing, isIdentity);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            OnPropertyChanged(nameof(AvailableClassTypes));
            EmitPendingClassApply(classApply);
            EmitPendingVisibleApply(visibleApply);
        }

        public void ApplyVisibleArenaIndices(int[] indices, int count, bool isStrictlyIncreasing, bool isIdentity)
        {
            ArgumentNullException.ThrowIfNull(indices);
            PendingVisibleApply visibleApply;
            lock (_uiApplyLock)
            {
                InvalidateLastArenaFilterStateCore();
                visibleApply = PrepareApplyVisibleArenaIndicesLocked(indices, count, isStrictlyIncreasing, isIdentity);
            }

            EmitPendingVisibleApply(visibleApply);
        }

        private PendingVisibleApply PrepareApplyVisibleArenaIndicesLocked(int[] indices, int count, bool isStrictlyIncreasing, bool isIdentity)
        {
            var capturedKeys = _selectedKeys.Count > 0 ? new HashSet<AssetSelectionKey>(_selectedKeys) : null;
            var capturedPrimaryKey = _primarySelectedKey;

            _visibleArenaIndices = indices;
            _visibleArenaCount = count;
            _visibleArenaIsStrictlyIncreasing = isStrictlyIncreasing;
            _visibleArenaIsIdentity = isIdentity;
            _visibleArenaRowByArenaIndex = null;

            var capturedIndices = indices;
            var capturedArena = Arena;
            var capturedCustomMaterializer = _customArenaMaterializer;
            var capturedCapacity = _arenaViewportLruCapacity;
            var applyVersion = Interlocked.Increment(ref _visibleApplyVersion);

            Func<int, AssetItem> materializer = row =>
            {
                var arenaIndex = capturedIndices[row];
                if (capturedCustomMaterializer != null)
                {
                    return capturedCustomMaterializer(arenaIndex);
                }

                var arena = capturedArena ?? throw new InvalidOperationException("Arena is not configured on AssetListViewModel.");
                return new AssetItem(arena.MaterializeHandle(arenaIndex), arenaIndex);
            };

            var resolvedRows = capturedKeys != null
                ? ResolveArenaVisibleRowsForKeysLocked(capturedKeys, capturedPrimaryKey)
                : null;
            var countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands: true);

            return PendingVisibleApply.ForArena(
                applyVersion,
                count,
                materializer,
                capturedCapacity,
                LocateVisibleArenaRowIndex,
                resolvedRows,
                countsApply);
        }

        public bool TryMarkExportableArenaIndex(int arenaIndex)
        {
            if (arenaIndex < 0)
            {
                return false;
            }

            var wordIndex = arenaIndex >> 6;
            if (wordIndex >= _exportableArenaBitset.Length)
            {
                var newLen = Math.Max(wordIndex + 1, _exportableArenaBitset.Length == 0 ? 16 : _exportableArenaBitset.Length * 2);
                Array.Resize(ref _exportableArenaBitset, newLen);
            }

            var mask = 1UL << (arenaIndex & 63);
            if ((_exportableArenaBitset[wordIndex] & mask) != 0)
            {
                return false;
            }

            _exportableArenaBitset[wordIndex] |= mask;
            return true;
        }

        public int[] SnapshotExportableArenaIndices()
        {
            lock (_uiApplyLock)
            {
                return _exportableArenaIndices.Count == 0
                    ? Array.Empty<int>()
                    : _exportableArenaIndices.ToArray();
            }
        }

        internal bool TryGetExportableArenaIndicesForPalette(
            AssetIndexArena arena,
            out int[]? subsetSnapshot,
            out bool isFullArenaIdentity)
        {
            lock (_uiApplyLock)
            {
                if (!_isArenaMode || !ReferenceEquals(Arena, arena) || _exportableArenaIndices.Count == 0)
                {
                    subsetSnapshot = null;
                    isFullArenaIdentity = false;
                    return false;
                }

                var arenaCount = arena.Count;
                if (_exportableIsFullIdentity && _exportableArenaIndices.Count == arenaCount)
                {
                    subsetSnapshot = null;
                    isFullArenaIdentity = true;
                    return true;
                }

                if (_cachedExportableSubsetSnapshot == null || _cachedExportableSnapshotCount != _exportableArenaIndices.Count)
                {
                    if (IsIdentityExportableList(_exportableArenaIndices, arenaCount))
                    {
                        _exportableIsFullIdentity = true;
                        _cachedExportableSubsetSnapshot = null;
                        _cachedExportableSnapshotCount = arenaCount;
                        subsetSnapshot = null;
                        isFullArenaIdentity = true;
                        return true;
                    }

                    _cachedExportableSubsetSnapshot = _exportableArenaIndices.ToArray();
                    _cachedExportableSnapshotCount = _exportableArenaIndices.Count;
                }

                subsetSnapshot = _cachedExportableSubsetSnapshot;
                isFullArenaIdentity = false;
                return true;
            }
        }

        public int[] SnapshotVisibleArenaIndices()
        {
            lock (_uiApplyLock)
            {
                var count = _visibleArenaCount;
                if (count <= 0)
                {
                    return Array.Empty<int>();
                }

                var copy = new int[count];
                Array.Copy(_visibleArenaIndices, copy, count);
                return copy;
            }
        }

        public AssetItem MaterializeArenaAssetItem(int arenaIndex)
        {
            if (_customArenaMaterializer != null)
            {
                return _customArenaMaterializer(arenaIndex);
            }

            var arena = Arena ?? throw new InvalidOperationException("Arena is not configured on AssetListViewModel.");
            var handle = arena.MaterializeHandle(arenaIndex);
            return new AssetItem(handle, arenaIndex);
        }

        public List<AssetItem> MaterializeArenaAssetItems(IReadOnlyList<int> indices)
        {
            ArgumentNullException.ThrowIfNull(indices);
            var arena = Arena;
            if (arena == null)
            {
                return new List<AssetItem>();
            }

            var count = indices.Count;
            var list = new List<AssetItem>(count);
            var arenaCount = arena.Count;
            for (var i = 0; i < count; i++)
            {
                var arenaIndex = indices[i];
                if ((uint)arenaIndex < (uint)arenaCount)
                {
                    list.Add(MaterializeArenaAssetItem(arenaIndex));
                }
            }

            return list;
        }

        public List<AssetItem> GetExportableAssetsSnapshot()
        {
            lock (_uiApplyLock)
            {
                return _isArenaMode
                    ? MaterializeArenaAssetItems(_exportableArenaIndices)
                    : _eagerExportableAssets;
            }
        }

        public IReadOnlyList<AssetItem> GetVisibleAssetsView()
        {
            return _isArenaMode ? VisibleItems : _eagerVisibleAssets;
        }

        public int LocateVisibleArenaRowIndex(AssetItem item)
        {
            if (item?.Handle == null)
            {
                return -1;
            }

            var arenaIndex = item.Handle.ArenaIndex;
            if (arenaIndex < 0 && item.Handle.TryGetKey(out var key))
            {
                if (_projectIndex == null || !_projectIndex.TryGetIndex(key, out arenaIndex))
                {
                    return -1;
                }
            }

            return LocateVisibleArenaRowByArenaIndex(arenaIndex);
        }

        public int LocateVisibleArenaRowByArenaIndex(int arenaIndex)
        {
            if (arenaIndex < 0 || _visibleArenaCount <= 0)
            {
                return -1;
            }

            if (_visibleArenaIsIdentity)
            {
                return (uint)arenaIndex < (uint)_visibleArenaCount ? arenaIndex : -1;
            }

            if (_visibleArenaIsStrictlyIncreasing)
            {
                var found = Array.BinarySearch(_visibleArenaIndices, 0, _visibleArenaCount, arenaIndex);
                return found >= 0 ? found : -1;
            }

            Dictionary<int, int>? map = null;
            var weakMap = _visibleArenaRowByArenaIndex;
            if (weakMap == null || !weakMap.TryGetTarget(out map))
            {
                map = new Dictionary<int, int>(_visibleArenaCount);
                for (var i = 0; i < _visibleArenaCount; i++)
                {
                    map[_visibleArenaIndices[i]] = i;
                }
                _visibleArenaRowByArenaIndex = new WeakReference<Dictionary<int, int>>(map);
            }

            return map.TryGetValue(arenaIndex, out var row) ? row : -1;
        }

        public int LocateVisibleRowIndexByUniqueId(string? uniqueId)
        {
            if (string.IsNullOrEmpty(uniqueId))
            {
                return -1;
            }

            bool isArena;
            ProjectIndex? projectIndex;
            AssetIndexArena? arena;
            List<AssetItem> eagerVisible;
            lock (_uiApplyLock)
            {
                isArena = _isArenaMode;
                projectIndex = _projectIndex;
                arena = Arena;
                eagerVisible = _eagerVisibleAssets;

                if (isArena)
                {
                    if (projectIndex != null && projectIndex.TryGetIndexByUniqueId(uniqueId, out var arenaIndex))
                    {
                        return LocateVisibleArenaRowByArenaIndex(arenaIndex);
                    }

                    if (uniqueId.StartsWith(" #", StringComparison.Ordinal)
                        && int.TryParse(uniqueId.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordinalIndex)
                        && arena != null
                        && (uint)ordinalIndex < (uint)arena.Count)
                    {
                        return LocateVisibleArenaRowByArenaIndex(ordinalIndex);
                    }

                    return -1;
                }
            }

            for (var i = 0; i < eagerVisible.Count; i++)
            {
                var candidate = eagerVisible[i];
                if (candidate == null)
                {
                    continue;
                }

                var candidateId = candidate.Handle?.UniqueID
                    ?? (candidate.SourceFile != null
                        ? AssetHandle.BuildUniqueID(candidate.SourceFile, candidate.PathID)
                        : candidate.UniqueID);
                if (string.Equals(candidateId, uniqueId, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        public static bool IsIdentityArenaIndices(int[] indices, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (indices[i] != i)
                {
                    return false;
                }
            }

            return true;
        }

        public static bool IsStrictlyIncreasingIndices(int[] indices, int count)
        {
            for (var i = 1; i < count; i++)
            {
                if (indices[i] <= indices[i - 1])
                {
                    return false;
                }
            }

            return true;
        }

        public void AppendFilteredEagerAssetsToVisible(IReadOnlyList<AssetItem>? newItems, bool addToExportable = false)
        {
            if (newItems == null || newItems.Count == 0)
            {
                return;
            }

            bool arenaModeChanged;
            bool typesChanged = false;
            PendingClassApply? classApply = null;
            List<AssetItem>? mergedEagerList = null;
            bool needsReplaceBacking = false;
            bool hasMergedItems = false;
            PendingCountsApply countsApply;

            lock (_uiApplyLock)
            {
                arenaModeChanged = _isArenaMode;
                _isArenaMode = false;
                var filterText = _searchText?.Trim();
                var textFilter = AssetListQuery.TextFilter.Create(filterText);
                var classFilter = _classFilterOverride;
                var selectedTypes = GetEffectiveSelectedClassTypesSnapshot();

                var matchingBatch = new List<AssetItem>(newItems.Count);
                for (var i = 0; i < newItems.Count; i++)
                {
                    var x = newItems[i];
                    if (x == null)
                    {
                        continue;
                    }

                    if (addToExportable)
                    {
                        _eagerExportableAssets.Add(x);
                        if (x.Handle != null && x.Handle.TryGetKey(out var handleKey))
                        {
                            _lazyAssetItemsByHandleId[handleKey] = x;
                            _exportableAssetHandleIds.Add(handleKey);
                        }
                        if (_exportableAssetTypes.Add(x.Type))
                        {
                            typesChanged = true;
                        }
                    }

                    if (classFilter != null)
                    {
                        if (!AssetListQuery.MatchesClassFilter(x, classFilter))
                        {
                            continue;
                        }
                    }
                    else if (selectedTypes != null)
                    {
                        if (selectedTypes.Count == 0 || !selectedTypes.Contains(x.Type))
                        {
                            continue;
                        }
                    }

                    if (textFilter != null && !textFilter.Matches(x))
                    {
                        continue;
                    }

                    matchingBatch.Add(x);
                }

                if (addToExportable)
                {
                    classApply = PrepareSetAssetClassesLocked(BuildEagerAssetClassItems(_eagerExportableAssets));
                }

                if (matchingBatch.Count > 0)
                {
                    AssetListQuery.MergeSortedBatch(_eagerVisibleAssets, matchingBatch, _sortColumn, SortDescending);
                    mergedEagerList = _eagerVisibleAssets;
                    needsReplaceBacking = !VisibleItems.IsBackedBy(_eagerVisibleAssets);
                    hasMergedItems = true;
                }

                countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands: false);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            if (typesChanged)
            {
                OnPropertyChanged(nameof(AvailableClassTypes));
            }
            if (classApply != null)
            {
                EmitPendingClassApply(classApply);
            }
            if (hasMergedItems && mergedEagerList != null)
            {
                VisibleItems.BeginUpdate();
                try
                {
                    if (needsReplaceBacking)
                    {
                        VisibleItems.ReplaceBacking(mergedEagerList);
                    }
                    else
                    {
                        VisibleItems.Refresh();
                    }
                }
                finally
                {
                    VisibleItems.EndUpdate();
                }
            }

            EmitPendingCountsApply(countsApply);
        }

        public int AppendLazyArenaIndices(
            ReadOnlySpan<int> pendingIndices,
            bool displayAllChecked,
            Func<ClassIDType, bool> isLazyExportableType,
            Action<string, string>? rememberOriginPaths,
            out bool filterTypesChanged)
        {
            filterTypesChanged = false;
            var arena = Arena;
            if (arena == null || pendingIndices.IsEmpty)
            {
                return 0;
            }

            bool arenaModeChanged;
            int addedCount;
            PendingArenaAppendResult appendResult;
            lock (_uiApplyLock)
            {
                arenaModeChanged = !_isArenaMode;
                _isArenaMode = true;
                var newExportableIndices = new List<int>(pendingIndices.Length);
                var batchTypes = new ClassIDType[pendingIndices.Length];
                var batchOriginIds = rememberOriginPaths != null ? new int[pendingIndices.Length] : Array.Empty<int>();
                var batchValid = new bool[pendingIndices.Length];
                var pendingCopy = pendingIndices.ToArray();

                arena.ExecuteReadLocked(
                    (Pending: pendingCopy, Types: batchTypes, OriginIds: batchOriginIds, Valid: batchValid, CaptureOrigins: rememberOriginPaths != null),
                    static (view, state) =>
                    {
                        var count = view.Count;
                        for (var i = 0; i < state.Pending.Length; i++)
                        {
                            var idx = state.Pending[i];
                            if ((uint)idx >= (uint)count)
                            {
                                continue;
                            }

                            state.Valid[i] = true;
                            state.Types[i] = view.GetType(idx);
                            if (state.CaptureOrigins)
                            {
                                state.OriginIds[i] = view.GetOriginId(idx);
                            }
                        }
                    });

                var lastOriginId = -1;
                string? lastRememberedOriginalPath = null;
                string? lastRememberedSerializedFile = null;

                for (var i = 0; i < pendingCopy.Length; i++)
                {
                    if (!batchValid[i])
                    {
                        continue;
                    }

                    var idx = pendingCopy[i];
                    if (rememberOriginPaths != null)
                    {
                        var originId = batchOriginIds[i];
                        if (originId != lastOriginId)
                        {
                            lastOriginId = originId;
                            var origin = arena.GetOrigin(idx);
                            var originalPath = origin.OriginalPath;
                            var serializedFileName = origin.SerializedFileName;
                            if (!string.IsNullOrWhiteSpace(originalPath)
                                && (!string.Equals(originalPath, lastRememberedOriginalPath, StringComparison.Ordinal)
                                    || !string.Equals(serializedFileName, lastRememberedSerializedFile, StringComparison.Ordinal)))
                            {
                                rememberOriginPaths(serializedFileName, originalPath);
                                lastRememberedOriginalPath = originalPath;
                                lastRememberedSerializedFile = serializedFileName;
                            }
                        }
                    }

                    var type = batchTypes[i];
                    if (!displayAllChecked && !isLazyExportableType(type))
                    {
                        continue;
                    }

                    if (!TryMarkExportableArenaIndex(idx))
                    {
                        continue;
                    }

                    _exportableArenaIndices.Add(idx);
                    InvalidateExportableSnapshotCacheCore();
                    newExportableIndices.Add(idx);
                    if (_exportableAssetTypes.Add(type))
                    {
                        filterTypesChanged = true;
                    }
                }

                addedCount = newExportableIndices.Count;
                appendResult = PrepareAppendFilteredArenaIndicesLocked(newExportableIndices, updateClasses: false);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            if (filterTypesChanged)
            {
                OnPropertyChanged(nameof(AvailableClassTypes));
            }
            EmitPendingArenaAppend(appendResult);
            return addedCount;
        }

        public void AppendFilteredArenaIndicesToVisible(IReadOnlyList<int>? newArenaIndices, bool addToExportable = false)
        {
            if (newArenaIndices == null || newArenaIndices.Count == 0)
            {
                return;
            }

            var arena = Arena;
            if (arena == null)
            {
                return;
            }

            bool arenaModeChanged;
            bool typesChanged = false;
            PendingArenaAppendResult appendResult;
            lock (_uiApplyLock)
            {
                arenaModeChanged = !_isArenaMode;
                _isArenaMode = true;
                IReadOnlyList<int> effectiveNewIndices = newArenaIndices;
                if (addToExportable)
                {
                    var added = new List<int>(newArenaIndices.Count);
                    var arenaCount = arena.Count;
                    for (var i = 0; i < newArenaIndices.Count; i++)
                    {
                        var idx = newArenaIndices[i];
                        if ((uint)idx >= (uint)arenaCount || !TryMarkExportableArenaIndex(idx))
                        {
                            continue;
                        }

                        _exportableArenaIndices.Add(idx);
                        InvalidateExportableSnapshotCacheCore();
                        added.Add(idx);
                        if (_exportableAssetTypes.Add(arena.GetType(idx)))
                        {
                            typesChanged = true;
                        }
                    }

                    effectiveNewIndices = added;
                }

                appendResult = PrepareAppendFilteredArenaIndicesLocked(effectiveNewIndices, updateClasses: addToExportable);
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            if (typesChanged)
            {
                OnPropertyChanged(nameof(AvailableClassTypes));
            }
            EmitPendingArenaAppend(appendResult);
        }

        private PendingArenaAppendResult PrepareAppendFilteredArenaIndicesLocked(IReadOnlyList<int> newArenaIndices, bool updateClasses)
        {
            InvalidateLastArenaFilterStateCore();
            var arena = Arena;
            if (arena == null)
            {
                return default;
            }

            PendingClassApply? classApply = updateClasses
                ? PrepareSetAssetClassesLocked(BuildArenaAssetClassItemsForIndices(arena, _exportableArenaIndices))
                : null;

            if (newArenaIndices.Count == 0)
            {
                return new PendingArenaAppendResult(classApply, null, PrepareCountsAndSummaryLocked(useFormattedThousands: true), QueueSort: false);
            }

            var filterText = _searchText?.Trim();
            var textFilter = AssetListQuery.TextFilter.Create(filterText);
            var classFilter = _classFilterOverride;
            var selectedTypes = GetEffectiveSelectedClassTypesSnapshot();

            var matchingIndices = new List<int>(newArenaIndices.Count);
            for (var i = 0; i < newArenaIndices.Count; i++)
            {
                var idx = newArenaIndices[i];
                if (AssetListQuery.AcceptsArena(arena, idx, classFilter, selectedTypes, textFilter))
                {
                    matchingIndices.Add(idx);
                }
            }

            if (matchingIndices.Count == 0)
            {
                return new PendingArenaAppendResult(classApply, null, PrepareCountsAndSummaryLocked(useFormattedThousands: true), QueueSort: false);
            }

            var sortMember = _sortColumn;
            var sortDescending = SortDescending;

            if (string.IsNullOrEmpty(sortMember))
            {
                var oldCount = _visibleArenaCount;
                var newCount = oldCount + matchingIndices.Count;
                if (_visibleArenaIndices.Length < newCount)
                {
                    var nextCap = Math.Max(newCount, _visibleArenaIndices.Length == 0 ? 1024 : _visibleArenaIndices.Length * 2);
                    Array.Resize(ref _visibleArenaIndices, nextCap);
                }

                var strictlyIncreasing = oldCount == 0 || _visibleArenaIsStrictlyIncreasing;
                var identity = oldCount == 0 || _visibleArenaIsIdentity;
                var prev = oldCount > 0 ? _visibleArenaIndices[oldCount - 1] : -1;

                for (var i = 0; i < matchingIndices.Count; i++)
                {
                    var idx = matchingIndices[i];
                    var pos = oldCount + i;
                    _visibleArenaIndices[pos] = idx;
                    if (strictlyIncreasing && idx <= prev)
                    {
                        strictlyIncreasing = false;
                    }
                    if (identity && idx != pos)
                    {
                        identity = false;
                    }
                    prev = idx;
                }

                var visibleApply = PrepareApplyVisibleArenaIndicesLocked(_visibleArenaIndices, newCount, strictlyIncreasing, identity);
                return new PendingArenaAppendResult(classApply, visibleApply, null, QueueSort: false);
            }
            else if (_visibleArenaCount < ArenaInlineSortedMergeThreshold)
            {
                var incomingArray = matchingIndices.ToArray();
                var merged = AssetListQuery.MergeSortedArenaBatch(
                    arena,
                    _visibleArenaIndices,
                    _visibleArenaCount,
                    incomingArray,
                    incomingArray.Length,
                    sortMember,
                    sortDescending);
                var visibleApply = PrepareApplyVisibleArenaIndicesLocked(merged, merged.Length, isStrictlyIncreasing: false, isIdentity: false);
                return new PendingArenaAppendResult(classApply, visibleApply, null, QueueSort: false);
            }
            else
            {
                var oldCount = _visibleArenaCount;
                var newCount = oldCount + matchingIndices.Count;
                if (_visibleArenaIndices.Length < newCount)
                {
                    var nextCap = Math.Max(newCount, _visibleArenaIndices.Length * 2);
                    Array.Resize(ref _visibleArenaIndices, nextCap);
                }

                matchingIndices.CopyTo(_visibleArenaIndices, oldCount);
                var visibleApply = PrepareApplyVisibleArenaIndicesLocked(_visibleArenaIndices, newCount, isStrictlyIncreasing: false, isIdentity: false);
                return new PendingArenaAppendResult(classApply, visibleApply, null, QueueSort: true);
            }
        }

        private void EmitPendingArenaAppend(PendingArenaAppendResult result)
        {
            if (result.ClassApply != null)
            {
                EmitPendingClassApply(result.ClassApply);
            }

            if (result.VisibleApply != null)
            {
                EmitPendingVisibleApply(result.VisibleApply);
            }
            else if (result.CountsApply is { } pendingCounts)
            {
                EmitPendingCountsApply(pendingCounts);
            }

            if (result.QueueSort)
            {
                QueueCoalescedArenaSort();
            }
        }

        private void QueueCoalescedArenaSort()
        {
            var arena = Arena;
            if (!_isArenaMode || arena == null || string.IsNullOrEmpty(_sortColumn) || _visibleArenaCount <= 1)
            {
                return;
            }

            CancellationTokenSource? previousCts;
            CancellationTokenSource cts;
            CancellationToken token;
            long sortVersion;
            int queryVersion;
            string sortMember;
            bool sortDescending;
            int expectedCount;
            int[] snapshot;

            lock (_uiApplyLock)
            {
                if (_disposed)
                {
                    return;
                }
                sortVersion = Interlocked.Increment(ref _arenaCoalescedSortVersion);
                previousCts = _arenaCoalescedSortCts;
                cts = new CancellationTokenSource();
                token = cts.Token;
                _arenaCoalescedSortCts = cts;
                queryVersion = Volatile.Read(ref _queryVersion);
                sortMember = _sortColumn;
                sortDescending = SortDescending;
                expectedCount = _visibleArenaCount;
                snapshot = new int[expectedCount];
                Array.Copy(_visibleArenaIndices, snapshot, expectedCount);
            }

            CancelCtsQuietly(previousCts);

            AsyncTaskObserver.Observe(
                RunCoalescedArenaSortAsync(arena, snapshot, sortVersion, queryVersion, sortMember, sortDescending, expectedCount, cts, token),
                "coalesced-arena-sort");
        }

        private async Task RunCoalescedArenaSortAsync(
            AssetIndexArena arena,
            int[] snapshot,
            long sortVersion,
            int queryVersion,
            string sortMember,
            bool sortDescending,
            int expectedCount,
            CancellationTokenSource cts,
            CancellationToken token)
        {
            try
            {
                await Task.Delay(60, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    AssetListQuery.SortArenaInPlace(arena, snapshot, snapshot.Length, sortMember, sortDescending);
                }, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                _dispatchToUi(() =>
                {
                    PendingVisibleApply? visibleApply = null;
                    lock (_uiApplyLock)
                    {
                        if (token.IsCancellationRequested
                            || sortVersion != Volatile.Read(ref _arenaCoalescedSortVersion)
                            || queryVersion != Volatile.Read(ref _queryVersion)
                            || !_isArenaMode
                            || _visibleArenaCount != expectedCount
                            || !string.Equals(_sortColumn, sortMember, StringComparison.Ordinal)
                            || SortDescending != sortDescending)
                        {
                            return;
                        }

                        visibleApply = PrepareApplyVisibleArenaIndicesLocked(snapshot, snapshot.Length, isStrictlyIncreasing: false, isIdentity: false);
                    }

                    if (visibleApply != null)
                    {
                        IsRefreshing = true;
                        try
                        {
                            EmitPendingVisibleApply(visibleApply);
                        }
                        finally
                        {
                            IsRefreshing = false;
                        }
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Coalesced arena sort failed: {ex.Message}");
            }
            finally
            {
                lock (_uiApplyLock)
                {
                    if (ReferenceEquals(_arenaCoalescedSortCts, cts))
                    {
                        _arenaCoalescedSortCts = null;
                    }
                }

                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        public Task<bool> FilterAsync(string? searchText, CancellationToken cancellationToken = default)
        {
            SearchText = searchText ?? string.Empty;
            return FilterAsync(cancellationToken);
        }

        public async Task<bool> FilterAsync(CancellationToken cancellationToken = default)
        {
            CancellationTokenSource localCts;
            CancellationToken localToken;
            int queryVersion;
            bool isArena;
            AssetIndexArena? arena;
            long arenaMutationVersion = 0;
            long exportableVersion = 0;
            int arenaCount = 0;
            int[]? arenaSourceSnapshot = null;
            int arenaSourceCount = 0;
            bool skipSortAfterNarrow = false;
            AssetItem[]? eagerSourceSnapshot = null;
            string filterText;
            AssetClassItem? classFilter;
            HashSet<ClassIDType>? selectedTypes;
            string? sortMember;
            bool sortDescending;

            lock (_uiApplyLock)
            {
                if (_disposed)
                {
                    return false;
                }
                CancelPendingOperationsCore();
                queryVersion = Volatile.Read(ref _queryVersion);
                localCts = cancellationToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : new CancellationTokenSource();
                _activeQueryCts = localCts;
                localToken = localCts.Token;

                isArena = _isArenaMode;
                arena = Arena;
                filterText = _searchText?.Trim() ?? string.Empty;
                classFilter = _classFilterOverride;
                selectedTypes = GetEffectiveSelectedClassTypesSnapshot();
                sortMember = _sortColumn;
                sortDescending = SortDescending;

                if (isArena)
                {
                    if (arena != null)
                    {
                        arenaMutationVersion = arena.MutationVersion;
                        exportableVersion = _exportableVersion;
                        arenaCount = arena.Count;
                        if (CanSafelyNarrowArenaFilterCore(
                            arena,
                            arenaMutationVersion,
                            exportableVersion,
                            arenaCount,
                            classFilter,
                            selectedTypes,
                            filterText))
                        {
                            arenaSourceSnapshot = _lastFilteredIndices;
                            arenaSourceCount = _lastFilteredCount;
                            skipSortAfterNarrow = string.IsNullOrEmpty(sortMember)
                                || (string.Equals(_lastFilteredSortColumn, sortMember, StringComparison.Ordinal)
                                    && _lastFilteredSortDescending == sortDescending);
                        }
                        else
                        {
                            arenaSourceSnapshot = _exportableArenaIndices.ToArray();
                            arenaSourceCount = arenaSourceSnapshot.Length;
                        }
                    }
                }
                else
                {
                    eagerSourceSnapshot = _eagerExportableAssets.ToArray();
                }
            }

            try
            {
                if (isArena)
                {
                    if (arena == null || arenaSourceSnapshot == null)
                    {
                        return false;
                    }

                    var arenaResult = await Task.Run(() =>
                    {
                        localToken.ThrowIfCancellationRequested();
                        var matches = AssetListQuery.FilterArena(
                            arena,
                            arenaSourceSnapshot.AsSpan(0, arenaSourceCount),
                            classFilter,
                            selectedTypes,
                            filterText,
                            localToken);
                        localToken.ThrowIfCancellationRequested();
                        if (!skipSortAfterNarrow)
                        {
                            AssetListQuery.SortArenaInPlace(arena, matches, matches.Length, sortMember, sortDescending);
                            localToken.ThrowIfCancellationRequested();
                        }
                        return matches;
                    }, localToken);

                    var applied = false;
                    _dispatchToUi(() =>
                    {
                        PendingVisibleApply? visibleApply = null;
                        lock (_uiApplyLock)
                        {
                            if (localToken.IsCancellationRequested
                                || queryVersion != Volatile.Read(ref _queryVersion)
                                || exportableVersion != _exportableVersion
                                || !_isArenaMode)
                            {
                                return;
                            }

                            var isSorted = !string.IsNullOrEmpty(sortMember);
                            var isIdentity = !isSorted && IsIdentityArenaIndices(arenaResult, arenaResult.Length);
                            var isStrictlyIncreasing = !isSorted && (isIdentity || IsStrictlyIncreasingIndices(arenaResult, arenaResult.Length));

                            visibleApply = PrepareApplyVisibleArenaIndicesLocked(arenaResult, arenaResult.Length, isStrictlyIncreasing, isIdentity);
                            RecordLastArenaFilterStateCore(
                                arena,
                                arenaMutationVersion,
                                exportableVersion,
                                arenaCount,
                                filterText,
                                classFilter,
                                selectedTypes,
                                arenaResult,
                                arenaResult.Length,
                                sortMember,
                                sortDescending);
                            applied = true;
                        }

                        if (visibleApply != null)
                        {
                            IsRefreshing = true;
                            try
                            {
                                EmitPendingVisibleApply(visibleApply);
                            }
                            finally
                            {
                                IsRefreshing = false;
                            }
                        }
                    });

                    return applied;
                }
                else
                {
                    if (eagerSourceSnapshot == null)
                    {
                        return false;
                    }

                    var result = await Task.Run(() =>
                    {
                        localToken.ThrowIfCancellationRequested();
                        var matches = AssetListQuery.Filter(eagerSourceSnapshot, classFilter, selectedTypes, filterText, localToken);
                        localToken.ThrowIfCancellationRequested();
                        var sorted = AssetListQuery.SortInPlace(matches, sortMember, sortDescending);
                        localToken.ThrowIfCancellationRequested();
                        return sorted;
                    }, localToken);

                    var applied = false;
                    _dispatchToUi(() =>
                    {
                        PendingVisibleApply? visibleApply = null;
                        lock (_uiApplyLock)
                        {
                            if (localToken.IsCancellationRequested || queryVersion != Volatile.Read(ref _queryVersion) || _isArenaMode)
                            {
                                return;
                            }

                            visibleApply = PrepareReplaceVisibleEagerAssetsOwnedLocked(result);
                            applied = true;
                        }

                        if (visibleApply != null)
                        {
                            IsRefreshing = true;
                            try
                            {
                                EmitPendingVisibleApply(visibleApply);
                            }
                            finally
                            {
                                IsRefreshing = false;
                            }
                        }
                    });

                    return applied;
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                lock (_uiApplyLock)
                {
                    if (ReferenceEquals(_activeQueryCts, localCts))
                    {
                        _activeQueryCts = null;
                    }
                }

                try { localCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        public Task<bool> SortByColumnAsync(string? sortColumn, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(sortColumn))
            {
                return Task.FromResult(false);
            }

            bool sortColumnChanged;
            bool sortAscendingChanged;
            lock (_uiApplyLock)
            {
                if (string.Equals(_sortColumn, sortColumn, StringComparison.Ordinal))
                {
                    _sortAscending = !_sortAscending;
                    sortColumnChanged = false;
                    sortAscendingChanged = true;
                }
                else
                {
                    var normalized = string.IsNullOrWhiteSpace(sortColumn) ? null : sortColumn;
                    sortColumnChanged = !string.Equals(_sortColumn, normalized, StringComparison.Ordinal);
                    _sortColumn = normalized;
                    sortAscendingChanged = !_sortAscending;
                    _sortAscending = true;
                }
            }

            if (sortColumnChanged)
            {
                OnPropertyChanged(nameof(SortColumn));
            }
            if (sortAscendingChanged)
            {
                OnPropertyChanged(nameof(SortAscending));
                OnPropertyChanged(nameof(SortDescending));
            }

            return ApplySortAsync(cancellationToken);
        }

        public Task<bool> SortByColumnAsync(string? sortColumn, bool ascending, CancellationToken cancellationToken = default)
        {
            bool sortColumnChanged;
            bool sortAscendingChanged;
            lock (_uiApplyLock)
            {
                var normalized = string.IsNullOrWhiteSpace(sortColumn) ? null : sortColumn;
                sortColumnChanged = !string.Equals(_sortColumn, normalized, StringComparison.Ordinal);
                _sortColumn = normalized;
                sortAscendingChanged = _sortAscending != ascending;
                _sortAscending = ascending;
            }

            if (sortColumnChanged)
            {
                OnPropertyChanged(nameof(SortColumn));
            }
            if (sortAscendingChanged)
            {
                OnPropertyChanged(nameof(SortAscending));
                OnPropertyChanged(nameof(SortDescending));
            }

            return ApplySortAsync(cancellationToken);
        }

        public async Task<bool> ApplySortAsync(CancellationToken cancellationToken = default)
        {
            CancellationTokenSource localCts;
            CancellationToken localToken;
            int queryVersion;
            bool isArena;
            AssetIndexArena? arena;
            int[]? currentArenaIndices = null;
            List<AssetItem>? currentEagerAssets = null;
            string? sortMember;
            bool sortDescending;

            lock (_uiApplyLock)
            {
                if (_disposed)
                {
                    return false;
                }
                CancelPendingOperationsCore();
                queryVersion = Volatile.Read(ref _queryVersion);
                localCts = cancellationToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : new CancellationTokenSource();
                _activeQueryCts = localCts;
                localToken = localCts.Token;

                isArena = _isArenaMode;
                arena = Arena;
                sortMember = _sortColumn;
                sortDescending = SortDescending;

                if (isArena)
                {
                    currentArenaIndices = new int[_visibleArenaCount];
                    if (_visibleArenaCount > 0)
                    {
                        Array.Copy(_visibleArenaIndices, currentArenaIndices, _visibleArenaCount);
                    }
                }
                else
                {
                    currentEagerAssets = new List<AssetItem>(_eagerVisibleAssets);
                }
            }

            try
            {
                if (isArena)
                {
                    if (arena == null || currentArenaIndices == null)
                    {
                        return false;
                    }

                    await Task.Run(() =>
                    {
                        localToken.ThrowIfCancellationRequested();
                        AssetListQuery.SortArenaInPlace(arena, currentArenaIndices, currentArenaIndices.Length, sortMember, sortDescending);
                        localToken.ThrowIfCancellationRequested();
                    }, localToken);

                    var applied = false;
                    _dispatchToUi(() =>
                    {
                        PendingVisibleApply? visibleApply = null;
                        lock (_uiApplyLock)
                        {
                            if (localToken.IsCancellationRequested || queryVersion != Volatile.Read(ref _queryVersion) || !_isArenaMode)
                            {
                                return;
                            }

                            var isSorted = !string.IsNullOrEmpty(sortMember);
                            var isIdentity = !isSorted && IsIdentityArenaIndices(currentArenaIndices, currentArenaIndices.Length);
                            var isStrictlyIncreasing = !isSorted && (isIdentity || IsStrictlyIncreasingIndices(currentArenaIndices, currentArenaIndices.Length));

                            visibleApply = PrepareApplyVisibleArenaIndicesLocked(currentArenaIndices, currentArenaIndices.Length, isStrictlyIncreasing, isIdentity);
                            if (_hasLastFilterState
                                && ReferenceEquals(_lastFilteredArena, arena)
                                && _lastFilteredArenaMutationVersion == arena.MutationVersion
                                && _lastFilteredExportableVersion == _exportableVersion
                                && _lastFilteredArenaCount == arena.Count
                                && _lastFilteredCount == currentArenaIndices.Length)
                            {
                                _lastFilteredIndices = currentArenaIndices;
                                _lastFilteredSortColumn = sortMember;
                                _lastFilteredSortDescending = sortDescending;
                            }
                            else
                            {
                                InvalidateLastArenaFilterStateCore();
                            }
                            applied = true;
                        }

                        if (visibleApply != null)
                        {
                            IsRefreshing = true;
                            try
                            {
                                EmitPendingVisibleApply(visibleApply);
                            }
                            finally
                            {
                                IsRefreshing = false;
                            }
                        }
                    });

                    return applied;
                }
                else
                {
                    if (currentEagerAssets == null)
                    {
                        return false;
                    }

                    var sorted = await Task.Run(() =>
                    {
                        localToken.ThrowIfCancellationRequested();
                        var res = AssetListQuery.SortInPlace(currentEagerAssets, sortMember, sortDescending);
                        localToken.ThrowIfCancellationRequested();
                        return res;
                    }, localToken);

                    var applied = false;
                    _dispatchToUi(() =>
                    {
                        PendingVisibleApply? visibleApply = null;
                        lock (_uiApplyLock)
                        {
                            if (localToken.IsCancellationRequested || queryVersion != Volatile.Read(ref _queryVersion) || _isArenaMode)
                            {
                                return;
                            }

                            visibleApply = PrepareReplaceVisibleEagerAssetsOwnedLocked(sorted);
                            applied = true;
                        }

                        if (visibleApply != null)
                        {
                            IsRefreshing = true;
                            try
                            {
                                EmitPendingVisibleApply(visibleApply);
                            }
                            finally
                            {
                                IsRefreshing = false;
                            }
                        }
                    });

                    return applied;
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                lock (_uiApplyLock)
                {
                    if (ReferenceEquals(_activeQueryCts, localCts))
                    {
                        _activeQueryCts = null;
                    }
                }

                try { localCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        public void SetAssetClasses(IReadOnlyList<AssetClassItem>? classItems)
        {
            PendingClassApply pending;
            lock (_uiApplyLock)
            {
                pending = PrepareSetAssetClassesLocked(classItems);
            }

            EmitPendingClassApply(pending);
        }

        private PendingClassApply PrepareSetAssetClassesLocked(IReadOnlyList<AssetClassItem>? classItems)
        {
            _allAssetClasses = classItems is { Count: > 0 }
                ? classItems.Where(static x => x != null).ToList()
                : new List<AssetClassItem>();
            var filterApply = PrepareFilterAssetClassesLocked();
            return filterApply with { NotifyAllAssetClasses = true };
        }

        public void FilterAssetClasses()
        {
            PendingClassApply pending;
            lock (_uiApplyLock)
            {
                pending = PrepareFilterAssetClassesLocked();
            }

            EmitPendingClassApply(pending);
        }

        private PendingClassApply PrepareFilterAssetClassesLocked()
        {
            var filter = _classSearchText?.Trim() ?? string.Empty;
            _lastAppliedClassFilterTrimmed = filter;
            IReadOnlyList<AssetClassItem> filtered;
            if (filter.Length == 0)
            {
                filtered = _allAssetClasses;
            }
            else
            {
                var list = new List<AssetClassItem>();
                for (var i = 0; i < _allAssetClasses.Count; i++)
                {
                    var x = _allAssetClasses[i];
                    if (MatchesClassSearchFilter(x, filter))
                    {
                        list.Add(x);
                    }
                }
                filtered = list;
            }

            AssetClassItem? preservedSelection = null;
            if (_selectedAssetClass != null)
            {
                for (var i = 0; i < filtered.Count; i++)
                {
                    if (_selectedAssetClass.Equals(filtered[i]))
                    {
                        preservedSelection = filtered[i];
                        break;
                    }
                }
            }

            return new PendingClassApply(
                NotifyAllAssetClasses: false,
                FilteredClasses: filtered,
                CopyPairs: null,
                StructureChanged: true,
                UpdateSelectedClass: _selectedAssetClass != null,
                NextSelectedClass: preservedSelection);
        }

        public void UpdateAssetClassesIncremental(IReadOnlyList<AssetClassItem>? updatedClassItems)
        {
            if (updatedClassItems == null)
            {
                return;
            }

            PendingClassApply pending;
            lock (_uiApplyLock)
            {
                _allAssetClasses = updatedClassItems.Where(static x => x != null).ToList();

                var updatedLookup = new Dictionary<AssetClassIdentityKey, AssetClassItem>(_allAssetClasses.Count);
                for (var i = 0; i < _allAssetClasses.Count; i++)
                {
                    var item = _allAssetClasses[i];
                    updatedLookup[AssetClassIdentityKey.From(item)] = item;
                }

                var filter = _classSearchText?.Trim() ?? string.Empty;
                var reconciled = new List<AssetClassItem>(Math.Max(AssetClasses.Count, _allAssetClasses.Count));
                var copyPairs = new List<(AssetClassItem Target, AssetClassItem Source)>();
                var structureChanged = false;

                for (var i = 0; i < AssetClasses.Count; i++)
                {
                    var existing = AssetClasses[i];
                    var key = AssetClassIdentityKey.From(existing);
                    if (updatedLookup.TryGetValue(key, out var updated))
                    {
                        updatedLookup.Remove(key);
                        if (filter.Length == 0 || MatchesClassSearchFilter(updated, filter))
                        {
                            copyPairs.Add((existing, updated));
                            reconciled.Add(existing);
                        }
                        else
                        {
                            structureChanged = true;
                        }
                    }
                    else
                    {
                        structureChanged = true;
                    }
                }

                if (updatedLookup.Count > 0)
                {
                    for (var i = 0; i < _allAssetClasses.Count; i++)
                    {
                        var candidate = _allAssetClasses[i];
                        var key = AssetClassIdentityKey.From(candidate);
                        if (!updatedLookup.Remove(key))
                        {
                            continue;
                        }

                        if (filter.Length > 0 && !MatchesClassSearchFilter(candidate, filter))
                        {
                            continue;
                        }

                        reconciled.Add(candidate);
                        structureChanged = true;
                    }
                }

                if (reconciled.Count != AssetClasses.Count)
                {
                    structureChanged = true;
                }

                AssetClassItem? nextSelected = null;
                var updateSelected = false;
                if (_selectedAssetClass != null)
                {
                    var selectedKey = AssetClassIdentityKey.From(_selectedAssetClass);
                    for (var i = 0; i < reconciled.Count; i++)
                    {
                        if (AssetClassIdentityKey.From(reconciled[i]) == selectedKey)
                        {
                            nextSelected = reconciled[i];
                            break;
                        }
                    }

                    updateSelected = !ReferenceEquals(_selectedAssetClass, nextSelected);
                }

                pending = new PendingClassApply(
                    NotifyAllAssetClasses: true,
                    FilteredClasses: reconciled,
                    CopyPairs: copyPairs,
                    StructureChanged: structureChanged,
                    UpdateSelectedClass: updateSelected,
                    NextSelectedClass: nextSelected);
            }

            EmitPendingClassApply(pending);
        }

        private void EmitPendingClassApply(PendingClassApply pending)
        {
            if (pending.NotifyAllAssetClasses)
            {
                OnPropertyChanged(nameof(AllAssetClasses));
            }

            if (pending.StructureChanged && pending.FilteredClasses != null)
            {
                IsRefreshingClasses = true;
                try
                {
                    AssetClasses.ReplaceAll(pending.FilteredClasses);
                }
                finally
                {
                    IsRefreshingClasses = false;
                }
            }

            if (pending.CopyPairs != null)
            {
                for (var i = 0; i < pending.CopyPairs.Count; i++)
                {
                    var pair = pending.CopyPairs[i];
                    pair.Target.CopyFrom(pair.Source);
                }
            }

            if (pending.UpdateSelectedClass)
            {
                SelectedAssetClass = pending.NextSelectedClass;
            }
        }

        private static bool MatchesClassSearchFilter(AssetClassItem x, string filter)
        {
            return x.ClassID.ToString(CultureInfo.InvariantCulture).Contains(filter, StringComparison.OrdinalIgnoreCase)
                || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || x.Namespace.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || x.Assembly.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || x.SourceKind.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        public static List<AssetClassItem> BuildEagerAssetClassItems(IReadOnlyList<AssetItem>? items)
        {
            if (items == null || items.Count == 0)
            {
                return new List<AssetClassItem>();
            }

            var countsByTypeAndVersion = new Dictionary<(ClassIDType Type, string UnityVersion), int>();
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null)
                {
                    continue;
                }

                var version = item.SourceFile?.unityVersion ?? string.Empty;
                var key = (item.Type, version);
                ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(countsByTypeAndVersion, key, out _);
                count++;
            }

            var classItems = new List<AssetClassItem>(countsByTypeAndVersion.Count);
            foreach (var kvp in countsByTypeAndVersion)
            {
                var classId = (int)kvp.Key.Type;
                var name = AssetItem.GetCachedTypeString(kvp.Key.Type);
                classItems.Add(new AssetClassItem
                {
                    ClassID = classId,
                    Name = name,
                    Namespace = string.Empty,
                    Assembly = string.Empty,
                    UnityVersion = kvp.Key.UnityVersion,
                    SourceFile = "Loaded Assets",
                    ObjectCount = kvp.Value,
                    SourceKind = "Native",
                    SerializedType = new SerializedType
                    {
                        classID = classId,
                        m_KlassName = name,
                    },
                });
            }

            classItems.Sort(static (a, b) =>
            {
                var cmp = string.Compare(a.UnityVersion, b.UnityVersion, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
                cmp = a.ClassID.CompareTo(b.ClassID);
                if (cmp != 0) return cmp;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return classItems;
        }

        private static List<AssetClassItem> BuildArenaAssetClassItemsForIndices(AssetIndexArena arena, List<int> exportableIndices)
        {
            if (exportableIndices.Count == arena.Count)
            {
                return AssetListQuery.BuildArenaAssetClassItems(arena);
            }

            if (exportableIndices.Count == 0)
            {
                return new List<AssetClassItem>();
            }

            var countsByType = new Dictionary<ClassIDType, int>(64);
            arena.ExecuteReadLocked(
                (Indices: exportableIndices, Counts: countsByType),
                static (view, state) =>
                {
                    var arenaCount = view.Count;
                    for (var i = 0; i < state.Indices.Count; i++)
                    {
                        var idx = state.Indices[i];
                        if ((uint)idx >= (uint)arenaCount)
                        {
                            continue;
                        }

                        var type = view.GetType(idx);
                        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(state.Counts, type, out _);
                        entry++;
                    }
                });

            var items = new List<AssetClassItem>(countsByType.Count);
            foreach (var kvp in countsByType)
            {
                var classId = (int)kvp.Key;
                var name = AssetItem.GetCachedTypeString(kvp.Key);
                items.Add(new AssetClassItem
                {
                    ClassID = classId,
                    Name = name,
                    Namespace = string.Empty,
                    Assembly = string.Empty,
                    UnityVersion = string.Empty,
                    SourceFile = "Project Index",
                    ObjectCount = kvp.Value,
                    SourceKind = "Indexed",
                    SerializedType = new SerializedType
                    {
                        classID = classId,
                        m_KlassName = name,
                    },
                });
            }

            items.Sort(static (a, b) =>
            {
                var cmp = string.Compare(a.UnityVersion, b.UnityVersion, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
                cmp = a.ClassID.CompareTo(b.ClassID);
                if (cmp != 0) return cmp;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return items;
        }

        private HashSet<ClassIDType>? GetEffectiveSelectedClassTypesSnapshot()
        {
            if (_isAllTypesSelected)
            {
                return null;
            }

            return new HashSet<ClassIDType>(_selectedClassTypes);
        }

        private PendingSelectionApply PrepareRestoreEagerSelectionLocked(HashSet<AssetSelectionKey> selectedKeys, AssetSelectionKey primaryKey)
        {
            _selectedItems.Clear();
            _selectedKeys.Clear();
            _primarySelectedItem = null;
            _primarySelectedKey = default;

            for (var i = 0; i < _eagerVisibleAssets.Count; i++)
            {
                var item = _eagerVisibleAssets[i];
                if (TryGetAssetSelectionKey(item, out var key) && selectedKeys.Contains(key))
                {
                    if (_selectedKeys.Add(key))
                    {
                        _selectedItems.Add(item);
                    }

                    if (!primaryKey.IsEmpty && key == primaryKey)
                    {
                        _primarySelectedItem = item;
                        _primarySelectedKey = key;
                    }
                }
            }

            if (_primarySelectedItem == null && _selectedItems.Count > 0)
            {
                _primarySelectedItem = _selectedItems[0];
                TryGetAssetSelectionKey(_primarySelectedItem, out _primarySelectedKey);
            }

            var nextCount = _selectedItems.Count;
            var countChanged = _selectedAssetCount != nextCount;
            _selectedAssetCount = nextCount;
            return new PendingSelectionApply(countChanged, PinnedRows: null);
        }

        private List<(AssetSelectionKey Key, int VisibleRow, bool IsPrimary)> ResolveArenaVisibleRowsForKeysLocked(
            HashSet<AssetSelectionKey> selectedKeys,
            AssetSelectionKey primaryKey)
        {
            var resolved = new List<(AssetSelectionKey Key, int VisibleRow, bool IsPrimary)>(selectedKeys.Count);
            Dictionary<AssetHandleKey, List<AssetSelectionKey>>? unresolvedByHandleKey = null;
            Dictionary<string, List<AssetSelectionKey>>? unresolvedByUniqueId = null;

            foreach (var key in selectedKeys)
            {
                var arenaIdx = -1;
                if (_projectIndex != null)
                {
                    if (!key.HandleKey.IsEmpty && _projectIndex.TryGetIndex(key.HandleKey, out var byKey))
                    {
                        arenaIdx = byKey;
                    }
                    else if (!string.IsNullOrEmpty(key.FallbackUniqueId) && _projectIndex.TryGetIndexByUniqueId(key.FallbackUniqueId, out var byUid))
                    {
                        arenaIdx = byUid;
                    }
                }

                if (arenaIdx >= 0)
                {
                    var visibleRow = LocateVisibleArenaRowByArenaIndex(arenaIdx);
                    if ((uint)visibleRow < (uint)_visibleArenaCount)
                    {
                        resolved.Add((key, visibleRow, !primaryKey.IsEmpty && key == primaryKey));
                    }
                    continue;
                }

                if (!key.HandleKey.IsEmpty)
                {
                    unresolvedByHandleKey ??= new Dictionary<AssetHandleKey, List<AssetSelectionKey>>();
                    if (!unresolvedByHandleKey.TryGetValue(key.HandleKey, out var list))
                    {
                        list = new List<AssetSelectionKey>(1);
                        unresolvedByHandleKey[key.HandleKey] = list;
                    }
                    list.Add(key);
                }
                else if (!string.IsNullOrEmpty(key.FallbackUniqueId))
                {
                    unresolvedByUniqueId ??= new Dictionary<string, List<AssetSelectionKey>>(StringComparer.Ordinal);
                    if (!unresolvedByUniqueId.TryGetValue(key.FallbackUniqueId, out var list))
                    {
                        list = new List<AssetSelectionKey>(1);
                        unresolvedByUniqueId[key.FallbackUniqueId] = list;
                    }
                    list.Add(key);
                }
            }

            var arena = Arena;
            if (arena != null && (unresolvedByHandleKey != null || unresolvedByUniqueId != null))
            {
                var remaining = (unresolvedByHandleKey?.Count ?? 0) + (unresolvedByUniqueId?.Count ?? 0);
                var needUid = unresolvedByUniqueId != null && unresolvedByUniqueId.Count > 0;
                for (var row = 0; row < _visibleArenaCount && remaining > 0; row++)
                {
                    var candidateIdx = _visibleArenaIndices[row];
                    if (unresolvedByHandleKey != null && unresolvedByHandleKey.Count > 0)
                    {
                        var candidateKey = arena.GetKey(candidateIdx);
                        if (unresolvedByHandleKey.Remove(candidateKey, out var matchedKeys))
                        {
                            remaining--;
                            for (var k = 0; k < matchedKeys.Count; k++)
                            {
                                var mk = matchedKeys[k];
                                resolved.Add((mk, row, !primaryKey.IsEmpty && mk == primaryKey));
                            }
                        }
                    }

                    if (needUid && unresolvedByUniqueId != null && unresolvedByUniqueId.Count > 0)
                    {
                        var uid = arena.GetUniqueId(candidateIdx);
                        if (!string.IsNullOrEmpty(uid) && unresolvedByUniqueId.Remove(uid, out var matchedUidKeys))
                        {
                            remaining--;
                            for (var k = 0; k < matchedUidKeys.Count; k++)
                            {
                                var mk = matchedUidKeys[k];
                                resolved.Add((mk, row, !primaryKey.IsEmpty && mk == primaryKey));
                            }
                        }

                        if (unresolvedByUniqueId.Count > 0)
                        {
                            var ordinalUid = " #" + candidateIdx.ToString(CultureInfo.InvariantCulture);
                            if (unresolvedByUniqueId.Remove(ordinalUid, out var matchedOrdKeys))
                            {
                                remaining--;
                                for (var k = 0; k < matchedOrdKeys.Count; k++)
                                {
                                    var mk = matchedOrdKeys[k];
                                    resolved.Add((mk, row, !primaryKey.IsEmpty && mk == primaryKey));
                                }
                            }
                        }
                    }
                }
            }

            return resolved;
        }

        private int[]? ComputePinnedVisibleRowIndicesLocked(IReadOnlyList<AssetItem> selectedItems)
        {
            if (selectedItems.Count == 0 || _visibleArenaCount <= 0)
            {
                return null;
            }

            var pinned = new List<int>(selectedItems.Count);
            HashSet<AssetSelectionKey>? unresolvedKeys = null;
            for (var i = 0; i < selectedItems.Count; i++)
            {
                var item = selectedItems[i];
                var row = LocateVisibleArenaRowIndex(item);
                if ((uint)row < (uint)_visibleArenaCount)
                {
                    pinned.Add(row);
                }
                else if (TryGetAssetSelectionKey(item, out var key))
                {
                    unresolvedKeys ??= new HashSet<AssetSelectionKey>();
                    unresolvedKeys.Add(key);
                }
            }

            if (unresolvedKeys != null)
            {
                var resolved = ResolveArenaVisibleRowsForKeysLocked(unresolvedKeys, default);
                for (var i = 0; i < resolved.Count; i++)
                {
                    pinned.Add(resolved[i].VisibleRow);
                }
            }

            return pinned.Count > 0 ? pinned.ToArray() : null;
        }

        private PendingCountsApply PrepareCountsAndSummaryLocked(bool useFormattedThousands = true)
        {
            var total = _isArenaMode ? _exportableArenaIndices.Count : _eagerExportableAssets.Count;
            var visible = _isArenaMode ? _visibleArenaCount : _eagerVisibleAssets.Count;
            var summary = useFormattedThousands || _isArenaMode
                ? $"Showing {visible:N0} assets"
                : $"Showing {visible} assets";

            var totalChanged = _totalAssetCount != total;
            var visibleChanged = _visibleAssetCount != visible;
            var summaryChanged = !string.Equals(_statusSummary, summary, StringComparison.Ordinal);

            _totalAssetCount = total;
            _visibleAssetCount = visible;
            _statusSummary = summary;
            return new PendingCountsApply(totalChanged, visibleChanged, summaryChanged);
        }

        private void EmitPendingCountsApply(PendingCountsApply apply)
        {
            if (apply.TotalChanged)
            {
                OnPropertyChanged(nameof(TotalAssetCount));
                OnPropertyChanged(nameof(ExportableAssetCount));
            }
            if (apply.VisibleChanged)
            {
                OnPropertyChanged(nameof(VisibleAssetCount));
            }
            if (apply.SummaryChanged)
            {
                OnPropertyChanged(nameof(StatusSummary));
            }
        }

        private void EmitPendingVisibleApply(PendingVisibleApply apply)
        {
            if (Volatile.Read(ref _visibleApplyVersion) == apply.ApplyVersion)
            {
                if (apply.IsArena)
                {
                    VisibleItems.ReplaceWithProvider(
                        apply.ArenaCount,
                        apply.ArenaMaterializer!,
                        apply.ArenaLruCapacity,
                        apply.ArenaIndexLocator);

                    if (apply.ResolvedArenaSelection != null)
                    {
                        var pinned = apply.ResolvedArenaSelection.Count > 0
                            ? new int[apply.ResolvedArenaSelection.Count]
                            : Array.Empty<int>();
                        for (var i = 0; i < apply.ResolvedArenaSelection.Count; i++)
                        {
                            pinned[i] = apply.ResolvedArenaSelection[i].VisibleRow;
                        }

                        if (pinned.Length > 0)
                        {
                            VisibleItems.SetPinnedRows(pinned);
                        }
                        else
                        {
                            VisibleItems.ClearPinnedRows();
                        }

                        var materialized = new List<(AssetSelectionKey Key, AssetItem Item, bool IsPrimary)>(apply.ResolvedArenaSelection.Count);
                        for (var i = 0; i < apply.ResolvedArenaSelection.Count; i++)
                        {
                            var entry = apply.ResolvedArenaSelection[i];
                            if ((uint)entry.VisibleRow < (uint)VisibleItems.Count)
                            {
                                materialized.Add((entry.Key, VisibleItems[entry.VisibleRow], entry.IsPrimary));
                            }
                        }

                        bool countChanged;
                        lock (_uiApplyLock)
                        {
                            _selectedItems.Clear();
                            _selectedKeys.Clear();
                            _primarySelectedItem = null;
                            _primarySelectedKey = default;
                            for (var i = 0; i < materialized.Count; i++)
                            {
                                var entry = materialized[i];
                                if (_selectedKeys.Add(entry.Key))
                                {
                                    _selectedItems.Add(entry.Item);
                                }
                                if (entry.IsPrimary)
                                {
                                    _primarySelectedItem = entry.Item;
                                    _primarySelectedKey = entry.Key;
                                }
                            }

                            if (_primarySelectedItem == null && _selectedItems.Count > 0)
                            {
                                _primarySelectedItem = _selectedItems[0];
                                TryGetAssetSelectionKey(_primarySelectedItem, out _primarySelectedKey);
                            }

                            var nextCount = _selectedItems.Count;
                            countChanged = _selectedAssetCount != nextCount;
                            _selectedAssetCount = nextCount;
                        }

                        if (countChanged)
                        {
                            OnPropertyChanged(nameof(SelectedAssetCount));
                        }
                        OnPropertyChanged(nameof(SelectedItems));
                        OnPropertyChanged(nameof(SelectedKeys));
                        OnPropertyChanged(nameof(PrimarySelectedItem));
                        OnPropertyChanged(nameof(PrimarySelectedKey));
                    }
                }
                else
                {
                    VisibleItems.ClearPinnedRows();
                    VisibleItems.ReplaceBacking(apply.EagerItems!);
                    if (apply.EagerSelection is { } eagerSelection)
                    {
                        if (eagerSelection.CountChanged)
                        {
                            OnPropertyChanged(nameof(SelectedAssetCount));
                        }
                        OnPropertyChanged(nameof(SelectedItems));
                        OnPropertyChanged(nameof(SelectedKeys));
                        OnPropertyChanged(nameof(PrimarySelectedItem));
                        OnPropertyChanged(nameof(PrimarySelectedKey));
                    }
                }
            }

            EmitPendingCountsApply(apply.Counts);
        }

        private void UpdateCountsAndSummary(bool useFormattedThousands = true)
        {
            PendingCountsApply countsApply;
            lock (_uiApplyLock)
            {
                countsApply = PrepareCountsAndSummaryLocked(useFormattedThousands);
            }

            EmitPendingCountsApply(countsApply);
        }

        private readonly record struct AssetClassIdentityKey(
            int ClassID,
            string Name,
            string Namespace,
            string Assembly,
            string UnityVersion,
            string SourceFile,
            string SourceKind)
        {
            public static AssetClassIdentityKey From(AssetClassItem item)
                => new(item.ClassID, item.Name, item.Namespace, item.Assembly, item.UnityVersion, item.SourceFile, item.SourceKind);
        }

        private readonly record struct PendingCountsApply(bool TotalChanged, bool VisibleChanged, bool SummaryChanged);

        private readonly record struct PendingSelectionApply(bool CountChanged, int[]? PinnedRows);

        private sealed record PendingClassApply(
            bool NotifyAllAssetClasses,
            IReadOnlyList<AssetClassItem>? FilteredClasses,
            List<(AssetClassItem Target, AssetClassItem Source)>? CopyPairs,
            bool StructureChanged,
            bool UpdateSelectedClass,
            AssetClassItem? NextSelectedClass);

        private readonly record struct PendingArenaAppendResult(
            PendingClassApply? ClassApply,
            PendingVisibleApply? VisibleApply,
            PendingCountsApply? CountsApply,
            bool QueueSort);

        private sealed record PendingVisibleApply(
            long ApplyVersion,
            bool IsArena,
            List<AssetItem>? EagerItems,
            PendingSelectionApply? EagerSelection,
            int ArenaCount,
            Func<int, AssetItem>? ArenaMaterializer,
            int ArenaLruCapacity,
            Func<AssetItem, int>? ArenaIndexLocator,
            List<(AssetSelectionKey Key, int VisibleRow, bool IsPrimary)>? ResolvedArenaSelection,
            PendingCountsApply Counts)
        {
            public static PendingVisibleApply ForEager(
                long applyVersion,
                List<AssetItem> eagerItems,
                PendingSelectionApply? selection,
                PendingCountsApply counts)
                => new(applyVersion, false, eagerItems, selection, 0, null, 0, null, null, counts);

            public static PendingVisibleApply ForArena(
                long applyVersion,
                int count,
                Func<int, AssetItem> materializer,
                int lruCapacity,
                Func<AssetItem, int> indexLocator,
                List<(AssetSelectionKey Key, int VisibleRow, bool IsPrimary)>? resolvedSelection,
                PendingCountsApply counts)
                => new(applyVersion, true, null, null, count, materializer, lruCapacity, indexLocator, resolvedSelection, counts);
        }

        public void Dispose()
        {
            lock (_uiApplyLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CancelPendingOperationsCore();
            }
        }

        public void CancelPendingOperations()
        {
            lock (_uiApplyLock)
            {
                CancelPendingOperationsCore();
            }
        }

        public void CancelPendingArenaCoalescedSort()
        {
            CancellationTokenSource? cts;
            lock (_uiApplyLock)
            {
                Interlocked.Increment(ref _arenaCoalescedSortVersion);
                cts = _arenaCoalescedSortCts;
                _arenaCoalescedSortCts = null;
            }

            CancelCtsQuietly(cts);
        }

        private static void CancelCtsQuietly(CancellationTokenSource? cts)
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

        private void CancelPendingOperationsCore()
        {
            Interlocked.Increment(ref _queryVersion);
            Interlocked.Increment(ref _arenaCoalescedSortVersion);
            var sortCts = _arenaCoalescedSortCts;
            _arenaCoalescedSortCts = null;
            var queryCts = _activeQueryCts;
            _activeQueryCts = null;

            CancelCtsQuietly(sortCts);
            CancelCtsQuietly(queryCts);
        }

        public void ResetArenaState()
        {
            bool arenaModeChanged;
            PendingCountsApply countsApply;
            lock (_uiApplyLock)
            {
                ResetArenaStateCore();
                arenaModeChanged = _isArenaMode;
                _isArenaMode = false;
                countsApply = PrepareCountsAndSummaryLocked();
            }

            if (arenaModeChanged)
            {
                OnPropertyChanged(nameof(IsArenaMode));
            }
            EmitPendingCountsApply(countsApply);
        }

        private void ResetArenaStateCore()
        {
            CancelPendingArenaCoalescedSort();
            InvalidateExportableSnapshotCacheCore();
            InvalidateLastArenaFilterStateCore();
            _projectIndex = null;
            _arena = null;
            _customArenaMaterializer = null;
            _exportableArenaIndices.Clear();
            _exportableArenaIndices.TrimExcess();
            _exportableArenaBitset = Array.Empty<ulong>();
            _visibleArenaIndices = Array.Empty<int>();
            _visibleArenaCount = 0;
            _visibleArenaIsIdentity = false;
            _visibleArenaIsStrictlyIncreasing = false;
            _visibleArenaRowByArenaIndex = null;
        }

        private void InvalidateExportableSnapshotCacheCore()
        {
            _exportableVersion++;
            _cachedExportableSubsetSnapshot = null;
            _cachedExportableSnapshotCount = -1;
            _exportableIsFullIdentity = false;
            var queryCts = _activeQueryCts;
            _activeQueryCts = null;
            CancelCtsQuietly(queryCts);
        }

        private void InvalidateLastArenaFilterStateCore()
        {
            _hasLastFilterState = false;
            _lastFilteredArena = null;
            _lastFilteredArenaMutationVersion = 0;
            _lastFilteredExportableVersion = 0;
            _lastFilteredArenaCount = 0;
            _lastFilteredTextTrimmed = string.Empty;
            _lastFilteredClassOverride = null;
            _lastFilteredAllTypes = true;
            _lastFilteredSelectedTypes = Array.Empty<ClassIDType>();
            _lastFilteredIndices = Array.Empty<int>();
            _lastFilteredCount = 0;
            _lastFilteredSortColumn = null;
            _lastFilteredSortDescending = false;
        }

        private void RecordLastArenaFilterStateCore(
            AssetIndexArena arena,
            long mutationVersion,
            long exportableVersion,
            int arenaCount,
            string filterTextTrimmed,
            AssetClassItem? classFilter,
            HashSet<ClassIDType>? selectedTypes,
            int[] indices,
            int count,
            string? sortColumn,
            bool sortDescending)
        {
            _hasLastFilterState = true;
            _lastFilteredArena = arena;
            _lastFilteredArenaMutationVersion = mutationVersion;
            _lastFilteredExportableVersion = exportableVersion;
            _lastFilteredArenaCount = arenaCount;
            _lastFilteredTextTrimmed = filterTextTrimmed;
            _lastFilteredClassOverride = classFilter;
            if (selectedTypes == null)
            {
                _lastFilteredAllTypes = true;
                _lastFilteredSelectedTypes = Array.Empty<ClassIDType>();
            }
            else
            {
                _lastFilteredAllTypes = false;
                _lastFilteredSelectedTypes = selectedTypes.Count == 0
                    ? Array.Empty<ClassIDType>()
                    : selectedTypes.ToArray();
            }

            _lastFilteredIndices = indices;
            _lastFilteredCount = count;
            _lastFilteredSortColumn = sortColumn;
            _lastFilteredSortDescending = sortDescending;
        }

        private bool CanSafelyNarrowArenaFilterCore(
            AssetIndexArena arena,
            long mutationVersion,
            long exportableVersion,
            int arenaCount,
            AssetClassItem? nextClassFilter,
            HashSet<ClassIDType>? nextSelectedTypes,
            string nextFilterTextTrimmed)
        {
            if (!_hasLastFilterState
                || !ReferenceEquals(_lastFilteredArena, arena)
                || _lastFilteredArenaMutationVersion != mutationVersion
                || _lastFilteredExportableVersion != exportableVersion
                || _lastFilteredArenaCount != arenaCount
                || _lastFilteredCount < 0
                || _lastFilteredIndices.Length < _lastFilteredCount)
            {
                return false;
            }

            var prevSelectedTypes = _lastFilteredAllTypes
                ? null
                : new HashSet<ClassIDType>(_lastFilteredSelectedTypes);

            return AssetListQuery.CanNarrowFilterQuery(
                _lastFilteredClassOverride,
                prevSelectedTypes,
                _lastFilteredTextTrimmed,
                nextClassFilter,
                nextSelectedTypes,
                nextFilterTextTrimmed);
        }

        private static bool IsIdentityExportableList(List<int> list, int arenaCount)
        {
            if (list.Count != arenaCount)
            {
                return false;
            }

            for (var i = 0; i < arenaCount; i++)
            {
                if (list[i] != i)
                {
                    return false;
                }
            }

            return true;
        }

        public void Clear()
        {
            Reset();
        }

        public void Reset()
        {
            List<AssetItem> emptyVisible;
            long applyVersion;
            bool arenaModeChanged;
            bool allTypesChanged;
            bool hadClassFilterOverride;
            bool searchChanged;
            bool classSearchChanged;
            bool sortColumnChanged;
            bool sortAscendingChanged;
            bool selectedAssetClassChanged;
            bool selectedCountChanged;
            bool refreshingChanged;
            bool refreshingClassesChanged;
            bool totalChanged;
            bool visibleChanged;
            bool summaryChanged;

            lock (_uiApplyLock)
            {
                CancelPendingOperationsCore();
                ResetArenaStateCore();
                arenaModeChanged = _isArenaMode;
                _isArenaMode = false;

                _eagerExportableAssets.Clear();
                _eagerExportableAssets.TrimExcess();
                _eagerExportableAssets = new List<AssetItem>();
                _eagerVisibleAssets.Clear();
                _eagerVisibleAssets.TrimExcess();
                _eagerVisibleAssets = new List<AssetItem>();
                emptyVisible = _eagerVisibleAssets;
                applyVersion = Interlocked.Increment(ref _visibleApplyVersion);

                _lazyAssetItemsByHandleId.Clear();
                _lazyAssetItemsByHandleId.TrimExcess();
                _lazyAssetItemsByHandleId = new Dictionary<AssetHandleKey, AssetItem>();
                _exportableAssetHandleIds.Clear();
                _exportableAssetHandleIds.TrimExcess();
                _exportableAssetHandleIds = new HashSet<AssetHandleKey>();
                _exportableAssetTypes.Clear();
                _exportableAssetTypes.TrimExcess();
                _exportableAssetTypes = new HashSet<ClassIDType>();

                _allAssetClasses.Clear();
                _allAssetClasses.TrimExcess();
                _allAssetClasses = new List<AssetClassItem>();
                _lastAppliedClassFilterTrimmed = string.Empty;
                selectedAssetClassChanged = _selectedAssetClass != null;
                _selectedAssetClass = null;

                _selectedClassTypes.Clear();
                _selectedClassTypes.TrimExcess();
                allTypesChanged = !_isAllTypesSelected;
                _isAllTypesSelected = true;

                hadClassFilterOverride = _classFilterOverride != null;
                _classFilterOverride = null;
                searchChanged = _searchText.Length != 0;
                _searchText = string.Empty;
                classSearchChanged = _classSearchText.Length != 0;
                _classSearchText = string.Empty;
                sortColumnChanged = _sortColumn != null;
                _sortColumn = null;
                sortAscendingChanged = !_sortAscending;
                _sortAscending = true;

                _selectedItems.Clear();
                _selectedItems.TrimExcess();
                _selectedKeys.Clear();
                _selectedKeys.TrimExcess();
                _primarySelectedItem = null;
                _primarySelectedKey = default;
                selectedCountChanged = _selectedAssetCount != 0;
                _selectedAssetCount = 0;

                refreshingChanged = _isRefreshing;
                _isRefreshing = false;
                refreshingClassesChanged = _isRefreshingClasses;
                _isRefreshingClasses = false;
                totalChanged = _totalAssetCount != 0;
                _totalAssetCount = 0;
                visibleChanged = _visibleAssetCount != 0;
                _visibleAssetCount = 0;
                summaryChanged = !string.Equals(_statusSummary, "Ready", StringComparison.Ordinal);
                _statusSummary = "Ready";
            }

            if (Volatile.Read(ref _visibleApplyVersion) == applyVersion)
            {
                VisibleItems.BeginUpdate();
                try
                {
                    VisibleItems.Clear();
                    VisibleItems.ReplaceBacking(emptyVisible);
                }
                finally
                {
                    VisibleItems.EndUpdate();
                }
            }

            if (arenaModeChanged) OnPropertyChanged(nameof(IsArenaMode));
            OnPropertyChanged(nameof(AvailableClassTypes));
            OnPropertyChanged(nameof(AllAssetClasses));
            if (AssetClasses.Count > 0) AssetClasses.Clear();
            if (selectedAssetClassChanged) OnPropertyChanged(nameof(SelectedAssetClass));
            if (allTypesChanged) OnPropertyChanged(nameof(IsAllTypesSelected));
            OnPropertyChanged(nameof(SelectedClassTypes));
            if (hadClassFilterOverride)
            {
                OnPropertyChanged(nameof(ClassFilterOverride));
                OnPropertyChanged(nameof(HasClassFilterOverride));
                OnPropertyChanged(nameof(ClassFilterButtonText));
            }
            if (searchChanged) OnPropertyChanged(nameof(SearchText));
            if (classSearchChanged) OnPropertyChanged(nameof(ClassSearchText));
            if (sortColumnChanged) OnPropertyChanged(nameof(SortColumn));
            if (sortAscendingChanged)
            {
                OnPropertyChanged(nameof(SortAscending));
                OnPropertyChanged(nameof(SortDescending));
            }
            if (selectedCountChanged) OnPropertyChanged(nameof(SelectedAssetCount));
            OnPropertyChanged(nameof(SelectedItems));
            OnPropertyChanged(nameof(SelectedKeys));
            OnPropertyChanged(nameof(PrimarySelectedItem));
            OnPropertyChanged(nameof(PrimarySelectedKey));
            if (refreshingChanged) OnPropertyChanged(nameof(IsRefreshing));
            if (refreshingClassesChanged) OnPropertyChanged(nameof(IsRefreshingClasses));
            if (totalChanged)
            {
                OnPropertyChanged(nameof(TotalAssetCount));
                OnPropertyChanged(nameof(ExportableAssetCount));
            }
            if (visibleChanged) OnPropertyChanged(nameof(VisibleAssetCount));
            if (summaryChanged) OnPropertyChanged(nameof(StatusSummary));
        }
    }
}
