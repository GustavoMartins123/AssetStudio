#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Workspace;

public sealed record AssetListContextMenuState(
    bool ShowGoToSceneHierarchy,
    bool ShowOriginalFile,
    bool ShowEditTextAssetCopy,
    bool ShowEditTexture2DCopy,
    bool ShowEditMonoBehaviourCopy,
    bool ShowEditMeshCopy,
    bool ShowExportAnimatorWithSelectedAnimationClip,
    bool ShowExportModelGroupFbx);

public readonly record struct AssetClassSelectionKey(
    int ClassID,
    string Name,
    string Namespace,
    string Assembly,
    string UnityVersion,
    string SourceFile,
    string SourceKind)
{
    public static AssetClassSelectionKey From(AssetClassItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new AssetClassSelectionKey(
            item.ClassID,
            item.Name,
            item.Namespace,
            item.Assembly,
            item.UnityVersion,
            item.SourceFile,
            item.SourceKind);
    }

    public bool Matches(AssetClassItem item)
    {
        return item.ClassID == ClassID
            && item.Name == Name
            && item.Namespace == Namespace
            && item.Assembly == Assembly
            && item.UnityVersion == UnityVersion
            && item.SourceFile == SourceFile
            && item.SourceKind == SourceKind;
    }
}

public sealed record AssetClassPreviewContent(
    string FormattedText,
    string Title,
    string StatusText);

public sealed class AssetSelectionHostContext
{
    public required Func<AssetsManager> GetAssetsManager { get; init; }
    public required Func<AssetListViewModel> GetAssetListViewModel { get; init; }
    public required Func<bool> IsClosingOrClosed { get; init; }
    public required Func<AssetItem?> GetPrimarySelectedAsset { get; init; }
    public required Func<double> GetGalleryAvailableWidth { get; init; }
    public required Action PrioritizeUserInteraction { get; init; }
    public required Action<string> UpdateStatus { get; init; }
    public required Action<string, Exception> LogError { get; init; }
    public required Action EnsureAssetListItemsSource { get; init; }
    public required Action SyncFilterInputsToViewModel { get; init; }
    public required Action CaptureSelectionToViewModel { get; init; }
    public required Action RestoreSelectionFromViewModel { get; init; }
    public required Action UpdateSortHeaderIndicators { get; init; }
    public required Func<string, Task<bool>> CopyTextToClipboardAsync { get; init; }
    public required Action<AssetItem> ShowOriginalFile { get; init; }
    public Func<ExecutionContextToken>? CaptureExecutionContextToken { get; init; }
    public Func<ProjectSelectionState?>? GetProjectSelectionState { get; init; }
    public Func<MemoryBudgetTracker?>? GetMemoryBudgetTracker { get; init; }
    public Func<AdaptiveMemoryCoordinator?>? GetAdaptiveMemoryCoordinator { get; init; }
    public Func<byte[]?, object?>? DecodeThumbnailBitmap { get; init; }
    public Action<object?>? DisposeThumbnailBitmap { get; init; }
    public Func<int>? GetGalleryVisibleRowCount { get; init; }
}

public sealed class AssetSelectionCoordinator : IDisposable
{
    public const int DefaultSearchDebounceMilliseconds = 800;
    public const int DefaultGalleryResizeDebounceMilliseconds = 75;
    public const double DefaultGalleryAvailableWidth = 420.0;
    public const double GalleryCardSpacing = 8.0;
    public const double GalleryScrollbarMargin = 26.0;
    private const double GalleryCommitFrameBudgetMilliseconds = 6.0;

    private sealed class CardHydrationGate : IDisposable
    {
        public CancellationTokenSource Cts = new();
        public int RefCount = 1;

        public void Dispose()
        {
            try { Cts.Cancel(); } catch (ObjectDisposedException) { }
            try { Cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private readonly record struct PendingGalleryCommit(
        AssetGalleryCardViewModel Card,
        AssetGalleryThumbnailResult Result,
        object? DecodedBitmap,
        ExecutionContextToken CapturedToken,
        long Generation,
        CancellationToken CardToken,
        bool ApplyMetadataOnly);

    private readonly AssetSelectionHostContext _host;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly AssetGalleryThumbnailCache _galleryThumbnailCache = new();
    private IDisposable? _thumbnailRecoveryRegistration;
    private readonly SemaphoreSlim _galleryDecodeSemaphore;
    private readonly ConcurrentDictionary<string, long> _galleryInFlightKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<PendingGalleryCommit> _pendingGalleryCommits = new();
    private readonly Dictionary<string, CardHydrationGate> _galleryCardGates = new(StringComparer.Ordinal);
    private readonly object _gallerySessionLock = new();
    private readonly object _galleryCtsLock = new();
    private readonly object _sortCtsLock = new();
    private static readonly object s_loopOwnedSearchDebounceMarker = new();
    private readonly ConditionalWeakTable<CancellationTokenSource, object> _loopOwnedSearchDebounces = new();
    private CancellationTokenSource? _listSearchDebounce;
    private CancellationTokenSource? _galleryResizeDebounceCts;
    private CancellationTokenSource? _galleryDecodeCts = new();
    private CancellationTokenSource? _activeSortCts;
    private VirtualAssetGalleryRowList? _galleryRowList;
    private long _galleryDecodeGeneration;
    private long _sortGeneration;
    private string _lastGallerySessionId = string.Empty;
    private long _lastGallerySessionGeneration;
    private int _activeGalleryDecodeCount;
    private int _galleryFlushScheduled;
    private int _disposed;
    private volatile bool _isAssetListTabActive;
    private volatile bool _isGallerySuspendedForHiddenTab;

    public AssetSelectionCoordinator(
        AssetSelectionHostContext host,
        IUiDispatcher? uiDispatcher = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        var decodeConcurrency = Math.Max(2, Environment.ProcessorCount / 2);
        _galleryDecodeSemaphore = new SemaphoreSlim(decodeConcurrency, decodeConcurrency);
        var adaptiveCoordinator = _host.GetAdaptiveMemoryCoordinator?.Invoke();
        if (adaptiveCoordinator != null)
        {
            _thumbnailRecoveryRegistration = adaptiveCoordinator.RegisterRecoveryParticipant(
                _galleryThumbnailCache.CreateRecoveryParticipant());
        }
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public CancellationTokenSource? ListSearchDebounce
    {
        get => Volatile.Read(ref _listSearchDebounce);
        set
        {
            var previous = Interlocked.Exchange(ref _listSearchDebounce, value);
            if (previous != null && !ReferenceEquals(previous, value))
            {
                CancelOrDisposePreviousSearchDebounce(previous);
            }
        }
    }

    public void CancelAndDisposeSearchDebounce()
    {
        var previous = Interlocked.Exchange(ref _listSearchDebounce, null);
        if (previous != null)
        {
            CancelOrDisposePreviousSearchDebounce(previous);
        }
    }

    private void CancelOrDisposePreviousSearchDebounce(CancellationTokenSource previous)
    {
        if (_loopOwnedSearchDebounces.TryGetValue(previous, out _))
        {
            CancelQuietly(previous);
        }
        else
        {
            CancelAndDisposeQuietly(previous);
        }
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static void CancelAndDisposeQuietly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    public bool IsGallerySuspendedForHiddenTab => _isGallerySuspendedForHiddenTab;

    public int ActiveBackgroundDecodeCount =>
        Math.Max(Volatile.Read(ref _activeGalleryDecodeCount), _galleryInFlightKeys.Count);

    public bool IsGalleryActivelyVisible =>
        !IsDisposed
        && !_host.IsClosingOrClosed()
        && !_isGallerySuspendedForHiddenTab
        && _isAssetListTabActive
        && _host.GetAssetListViewModel().IsGalleryViewMode;

    public static int ComputeAdaptiveSearchDebounceMilliseconds(int itemCount)
    {
        if (itemCount <= 25_000)
        {
            return 60;
        }

        if (itemCount <= 250_000)
        {
            return 140;
        }

        if (itemCount <= 2_000_000)
        {
            return 250;
        }

        return 360;
    }

    public Task ScheduleAdaptiveSearchDebounceAsync(Func<CancellationToken, Task> filterAsync)
    {
        var delay = ComputeAdaptiveSearchDebounceMilliseconds(_host.GetAssetListViewModel().TotalAssetCount);
        return ScheduleSearchDebounceAsync(filterAsync, delay);
    }

    public async Task ScheduleSearchDebounceAsync(
        Func<CancellationToken, Task> filterAsync,
        int delayMilliseconds = DefaultSearchDebounceMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(filterAsync);

        _host.PrioritizeUserInteraction();
        var debounce = new CancellationTokenSource();
        var token = debounce.Token;
        _loopOwnedSearchDebounces.Add(debounce, s_loopOwnedSearchDebounceMarker);
        var previous = Interlocked.Exchange(ref _listSearchDebounce, debounce);
        if (previous != null)
        {
            CancelOrDisposePreviousSearchDebounce(previous);
        }
        try
        {
            await Task.Delay(delayMilliseconds, token);
            if (!token.IsCancellationRequested)
            {
                _host.PrioritizeUserInteraction();
                await filterAsync(token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.CompareExchange(ref _listSearchDebounce, null, debounce);
            _loopOwnedSearchDebounces.Remove(debounce);
            try { debounce.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task SortByColumnAsync(string? sortMember)
    {
        if (string.IsNullOrEmpty(sortMember) || IsDisposed)
        {
            return;
        }

        _host.PrioritizeUserInteraction();

        CancellationTokenSource cts;
        CancellationTokenSource? previous;
        long generation;
        lock (_sortCtsLock)
        {
            if (IsDisposed)
            {
                return;
            }

            generation = Interlocked.Increment(ref _sortGeneration);
            previous = _activeSortCts;
            cts = new CancellationTokenSource();
            _activeSortCts = cts;
        }

        CancelQuietly(previous);

        try
        {
            var assetList = _host.GetAssetListViewModel();
            if (assetList.SortColumn == sortMember)
            {
                assetList.SortDescending = !assetList.SortDescending;
            }
            else
            {
                assetList.SortColumn = sortMember;
                assetList.SortDescending = false;
            }

            var applied = await ApplyAssetListSortCoreAsync(cts.Token, generation);
            if (applied && !cts.IsCancellationRequested && generation == Volatile.Read(ref _sortGeneration))
            {
                _host.UpdateSortHeaderIndicators();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && generation == Volatile.Read(ref _sortGeneration))
            {
                _host.LogError("Error sorting asset list", ex);
                _host.UpdateStatus("Error sorting asset list. See error log.");
            }
        }
        finally
        {
            lock (_sortCtsLock)
            {
                if (ReferenceEquals(_activeSortCts, cts))
                {
                    _activeSortCts = null;
                }
            }

            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task ApplyAssetListSortAsync()
    {
        _ = await ApplyAssetListSortCoreAsync(CancellationToken.None, expectedGeneration: null);
    }

    private async Task<bool> ApplyAssetListSortCoreAsync(CancellationToken cancellationToken, long? expectedGeneration)
    {
        _host.CaptureSelectionToViewModel();

        try
        {
            var assetList = _host.GetAssetListViewModel();
            var applied = await assetList.ApplySortAsync(cancellationToken);
            if (!applied
                || cancellationToken.IsCancellationRequested
                || (expectedGeneration.HasValue && expectedGeneration.Value != Volatile.Read(ref _sortGeneration)))
            {
                return false;
            }

            assetList.IsRefreshing = true;
            try
            {
                _host.EnsureAssetListItemsSource();
                _host.RestoreSelectionFromViewModel();
                _host.UpdateStatus(assetList.StatusSummary);
                SyncSelectionStateToSession();
                return true;
            }
            finally
            {
                assetList.IsRefreshing = false;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested
                && (!expectedGeneration.HasValue || expectedGeneration.Value == Volatile.Read(ref _sortGeneration)))
            {
                _host.LogError("Error sorting asset list", ex);
                _host.UpdateStatus("Error sorting asset list. See error log.");
            }

            return false;
        }
    }

    public static string FormatSortColumnHeader(
        string? sortMember,
        string? currentHeader,
        string? activeSortMember,
        bool sortDescending)
    {
        var baseHeader = sortMember switch
        {
            "Name" => "Name",
            "Container" => "Container",
            "DisplayType" or "Type" => "Type",
            "PathID" => "PathID",
            "FullSize" or "Size" => "Size",
            _ => currentHeader ?? string.Empty
        };

        return sortMember == activeSortMember
            ? $"{baseHeader} {(sortDescending ? "(desc)" : "(asc)")}"
            : baseHeader;
    }

    public static string GetAssetCellText(AssetItem item, string? member)
    {
        ArgumentNullException.ThrowIfNull(item);

        return member switch
        {
            "Container" => item.Container ?? string.Empty,
            "DisplayType" or "Type" => item.DisplayType ?? string.Empty,
            "PathID" => item.PathIDString ?? string.Empty,
            "FullSize" or "Size" => item.FullSize.ToString(CultureInfo.InvariantCulture),
            _ => item.Name ?? string.Empty
        };
    }

    public static AssetListContextMenuState ComputeContextMenuState(IReadOnlyList<AssetItem> selectedAssets)
    {
        ArgumentNullException.ThrowIfNull(selectedAssets);

        var singleSelected = selectedAssets.Count == 1;
        var hasModelWithClips = BatchAnimationExportHelper.CanExportSelectionWithAnimationClips(selectedAssets);
        var hasModelGroupTarget = selectedAssets.Any(x => x.Type is ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar);

        return new AssetListContextMenuState(
            ShowGoToSceneHierarchy: singleSelected && selectedAssets[0].TreeNode != null,
            ShowOriginalFile: singleSelected,
            ShowEditTextAssetCopy: singleSelected && selectedAssets[0].Type == ClassIDType.TextAsset,
            ShowEditTexture2DCopy: singleSelected && selectedAssets[0].Type == ClassIDType.Texture2D,
            ShowEditMonoBehaviourCopy: singleSelected && selectedAssets[0].Type == ClassIDType.MonoBehaviour,
            ShowEditMeshCopy: singleSelected && selectedAssets[0].Type == ClassIDType.Mesh,
            ShowExportAnimatorWithSelectedAnimationClip: hasModelWithClips,
            ShowExportModelGroupFbx: hasModelGroupTarget);
    }

    public async Task CopyAssetCellTextAsync(string? contextCellText, AssetItem? selectedItem)
    {
        var text = contextCellText ?? string.Empty;
        if (string.IsNullOrEmpty(text) && selectedItem != null)
        {
            text = selectedItem.Name ?? string.Empty;
        }

        if (await _host.CopyTextToClipboardAsync(text))
        {
            _host.UpdateStatus("Copied asset cell text.");
        }
    }

    public bool TryShowOriginalFile(AssetItem? contextItem, AssetItem? selectedItem)
    {
        var item = contextItem ?? selectedItem;
        if (item == null)
        {
            return false;
        }

        _host.ShowOriginalFile(item);
        return true;
    }

    public void SyncFilterInputs(
        string? searchText,
        bool allTypesChecked,
        IEnumerable<ClassIDType> selectedClassTypes)
    {
        var assetList = _host.GetAssetListViewModel();
        assetList.SearchText = searchText?.Trim() ?? string.Empty;
        if (allTypesChecked)
        {
            assetList.SelectAllClassTypes();
        }
        else
        {
            assetList.SetSelectedClassTypes(selectedClassTypes);
        }

        SyncSelectionStateToSession();
    }

    public void SyncSelectionStateToSession(AssetItem? primarySelected = null)
    {
        var selectionState = _host.GetProjectSelectionState?.Invoke();
        if (selectionState == null)
        {
            return;
        }

        var assetList = _host.GetAssetListViewModel();
        var resolvedPrimary = primarySelected ?? assetList.PrimarySelectedItem ?? _host.GetPrimarySelectedAsset();
        selectionState.SelectedAssetUniqueId = resolvedPrimary != null ? BuildGalleryItemKey(resolvedPrimary) : null;
        selectionState.SelectedAssetPathId = resolvedPrimary?.PathID ?? 0L;
        selectionState.ActiveSearchQuery = assetList.SearchText ?? string.Empty;
        selectionState.SortColumn = assetList.SortColumn;
        selectionState.SortDescending = assetList.SortDescending;
        selectionState.SelectedClassTypes.Clear();
        if (!assetList.IsAllTypesSelected)
        {
            foreach (var classType in assetList.SelectedClassTypes)
            {
                selectionState.SelectedClassTypes.Add(classType);
            }
        }
    }

    public AssetSelectionKey CaptureSelectionAndSyncSession(
        IEnumerable<AssetItem>? selectedItems,
        AssetItem? primarySelected)
    {
        var key = CaptureSelectionToViewModel(_host.GetAssetListViewModel(), selectedItems, primarySelected);
        SyncSelectionStateToSession(primarySelected);
        return key;
    }

    public static AssetSelectionKey CaptureSelectionToViewModel(
        AssetListViewModel assetList,
        IEnumerable<AssetItem>? selectedItems,
        AssetItem? primarySelected)
    {
        ArgumentNullException.ThrowIfNull(assetList);

        AssetSelectionKey oldSelectedKey = default;
        if (selectedItems != null)
        {
            AssetListViewModel.TryGetAssetSelectionKey(primarySelected, out oldSelectedKey);
            assetList.SetSelection(selectedItems, primarySelected);
        }
        else
        {
            assetList.ClearSelection();
        }

        return oldSelectedKey;
    }

    public static bool ShouldRestoreSelection(
        AssetListViewModel assetList,
        int currentUiSelectionCount,
        IEnumerable<AssetItem> currentUiSelectedItems,
        bool isArenaMode)
    {
        ArgumentNullException.ThrowIfNull(assetList);
        ArgumentNullException.ThrowIfNull(currentUiSelectedItems);

        var vmSelected = assetList.SelectedItems;
        var vmKeys = assetList.SelectedKeys;
        if (vmKeys.Count == 0)
        {
            return false;
        }

        if (currentUiSelectionCount > 0 && !isArenaMode)
        {
            var preservedCount = 0;
            foreach (var item in currentUiSelectedItems)
            {
                if (AssetListViewModel.TryGetAssetSelectionKey(item, out var key) && vmKeys.Contains(key))
                {
                    preservedCount++;
                }
            }

            if (preservedCount == vmKeys.Count || preservedCount == currentUiSelectionCount)
            {
                return false;
            }
        }

        return vmSelected.Count > 0 || currentUiSelectionCount > 0;
    }

    public void SetArenaMode(bool enabled)
    {
        var assetList = _host.GetAssetListViewModel();
        if (enabled)
        {
            assetList.BeginArenaMode(_host.GetAssetsManager().ProjectIndex);
        }
        else
        {
            assetList.ResetArenaState();
        }
    }

    public void ApplyVisibleArenaIndices(int[] indices, int count, bool isStrictlyIncreasing, bool isIdentity)
    {
        _host.EnsureAssetListItemsSource();
        _host.GetAssetListViewModel().ApplyVisibleArenaIndices(indices, count, isStrictlyIncreasing, isIdentity);
    }

    public void ReplaceVisibleAssetsOwned(List<AssetItem> ownedItems)
    {
        _host.EnsureAssetListItemsSource();
        _host.GetAssetListViewModel().ReplaceVisibleEagerAssetsOwned(ownedItems);
    }

    public void ApplyExportableAssetIndexes(
        Dictionary<AssetHandleKey, AssetItem>? lazyAssetItemsByHandleId,
        HashSet<AssetHandleKey>? exportableAssetHandleIds,
        HashSet<ClassIDType>? exportableAssetTypes)
    {
        var assetList = _host.GetAssetListViewModel();
        assetList.LazyAssetItemsByHandleId = lazyAssetItemsByHandleId ?? new Dictionary<AssetHandleKey, AssetItem>();
        assetList.ExportableAssetHandleIds = exportableAssetHandleIds ?? new HashSet<AssetHandleKey>();
        assetList.ExportableAssetTypes = exportableAssetTypes ?? new HashSet<ClassIDType>();
    }

    public void AppendFilteredAssetsToVisible(List<AssetItem>? newItems)
    {
        if (newItems == null || newItems.Count == 0)
        {
            return;
        }

        _host.EnsureAssetListItemsSource();
        _host.SyncFilterInputsToViewModel();
        var assetList = _host.GetAssetListViewModel();
        assetList.AppendFilteredEagerAssetsToVisible(newItems);
        _host.UpdateStatus(assetList.StatusSummary);
    }

    public void AppendFilteredArenaIndicesToVisible(List<int>? newArenaIndices)
    {
        if (newArenaIndices == null || newArenaIndices.Count == 0)
        {
            return;
        }

        _host.EnsureAssetListItemsSource();
        _host.SyncFilterInputsToViewModel();
        var assetList = _host.GetAssetListViewModel();
        assetList.AppendFilteredArenaIndicesToVisible(newArenaIndices);
        _host.UpdateStatus(assetList.StatusSummary);
    }

    public void CancelPendingArenaCoalescedSort() => _host.GetAssetListViewModel().CancelPendingArenaCoalescedSort();

    public int[] SnapshotExportableArenaIndices() => _host.GetAssetListViewModel().SnapshotExportableArenaIndices();

    public int[] SnapshotVisibleArenaIndices() => _host.GetAssetListViewModel().SnapshotVisibleArenaIndices();

    public static bool IsIdentityArenaIndices(int[] indices, int count) => AssetListViewModel.IsIdentityArenaIndices(indices, count);

    public static bool IsStrictlyIncreasingIndices(int[] indices, int count) => AssetListViewModel.IsStrictlyIncreasingIndices(indices, count);

    public VirtualAssetGalleryRowList? GalleryRowList => _galleryRowList;

    public VirtualAssetGalleryRowList InitializeGallery(bool isAssetListTabActive)
    {
        _isAssetListTabActive = isAssetListTabActive;
        var assetList = _host.GetAssetListViewModel();

        _galleryRowList?.Dispose();
        _galleryRowList = new VirtualAssetGalleryRowList(
            assetList.VisibleItems,
            keySelector: BuildGalleryItemKey,
            isSelectedSelector: IsGalleryItemSelected,
            onCardCreated: OnGalleryCardCreated,
            onCardEvicted: null,
            bitmapDisposer: _host.DisposeThumbnailBitmap);

        assetList.PropertyChanged -= OnAssetListGalleryPropertyChanged;
        assetList.PropertyChanged += OnAssetListGalleryPropertyChanged;
        UpdateGalleryLayout();
        return _galleryRowList;
    }

    public void DisposeGallery()
    {
        _isAssetListTabActive = false;
        CancelGalleryResizeDebounce();
        CancelPendingGalleryDecodes();

        var assetList = _host.GetAssetListViewModel();
        assetList.PropertyChanged -= OnAssetListGalleryPropertyChanged;

        _galleryRowList?.Dispose();
        _galleryRowList = null;
        _galleryInFlightKeys.Clear();
        _galleryThumbnailCache.Clear();
    }

    public void ResetGalleryThumbnails()
    {
        CancelPendingGalleryDecodes();
        _galleryThumbnailCache.Clear();

        if (_uiDispatcher.CheckAccess())
        {
            _galleryRowList?.ResetRows();
        }
        else if (!_host.IsClosingOrClosed())
        {
            _uiDispatcher.Post(() =>
            {
                if (!_host.IsClosingOrClosed())
                {
                    _galleryRowList?.ResetRows();
                }
            }, UiDispatchPriority.Normal);
        }
    }

    public void SuspendGalleryDecodes()
    {
        _isGallerySuspendedForHiddenTab = true;
        CancelPendingGalleryDecodes();
    }

    public void ResumeGalleryDecodes()
    {
        _isGallerySuspendedForHiddenTab = false;
        if (IsGalleryActivelyVisible)
        {
            UpdateGalleryLayout();
            _galleryRowList?.SyncSelectionStates();
            HydrateMaterializedGalleryCards();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isGallerySuspendedForHiddenTab = true;
        try
        {
            DisposeGallery();
        }
        catch
        {
        }

        CancellationTokenSource? ctsToDispose;
        lock (_galleryCtsLock)
        {
            Interlocked.Increment(ref _galleryDecodeGeneration);
            _galleryInFlightKeys.Clear();
            ctsToDispose = _galleryDecodeCts;
            _galleryDecodeCts = null;
            if (ctsToDispose != null)
            {
                try { ctsToDispose.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        if (ctsToDispose != null)
        {
            try { ctsToDispose.Dispose(); } catch (ObjectDisposedException) { }
        }

        CancellationTokenSource? sortCtsToCancel;
        lock (_sortCtsLock)
        {
            Interlocked.Increment(ref _sortGeneration);
            sortCtsToCancel = _activeSortCts;
            _activeSortCts = null;
        }

        CancelQuietly(sortCtsToCancel);
        CancelAndDisposeSearchDebounce();
        Interlocked.Exchange(ref _thumbnailRecoveryRegistration, null)?.Dispose();

        try { _galleryDecodeSemaphore.Dispose(); } catch (ObjectDisposedException) { }
    }

    public void CancelPendingGalleryDecodes()
    {
        CancellationTokenSource? previous;
        List<CancellationTokenSource>? cardCtsToDispose = null;
        lock (_galleryCtsLock)
        {
            Interlocked.Increment(ref _galleryDecodeGeneration);
            _galleryInFlightKeys.Clear();
            if (_galleryCardGates.Count > 0)
            {
                cardCtsToDispose = new List<CancellationTokenSource>(_galleryCardGates.Count);
                foreach (var gate in _galleryCardGates.Values)
                {
                    cardCtsToDispose.Add(gate.Cts);
                }
                _galleryCardGates.Clear();
            }

            previous = _galleryDecodeCts;
            _galleryDecodeCts = IsDisposed ? null : new CancellationTokenSource();
            if (previous != null)
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        if (cardCtsToDispose != null)
        {
            for (int i = 0; i < cardCtsToDispose.Count; i++)
            {
                CancelAndDisposeQuietly(cardCtsToDispose[i]);
            }
        }

        if (previous != null)
        {
            try { previous.Dispose(); } catch (ObjectDisposedException) { }
        }

        DrainAndDisposePendingGalleryCommits();
    }

    private void CancelGalleryResizeDebounce()
    {
        CancellationTokenSource? cts;
        lock (_galleryCtsLock)
        {
            cts = _galleryResizeDebounceCts;
            _galleryResizeDebounceCts = null;
        }

        CancelAndDisposeQuietly(cts);
    }

    private void DrainAndDisposePendingGalleryCommits()
    {
        while (_pendingGalleryCommits.TryDequeue(out var commit))
        {
            DisposeDecodedBitmapQuietly(commit.DecodedBitmap);
        }
    }

    private void DisposeDecodedBitmapQuietly(object? bitmap)
    {
        if (bitmap == null)
        {
            return;
        }

        if (_host.DisposeThumbnailBitmap != null)
        {
            _host.DisposeThumbnailBitmap(bitmap);
        }
        else if (bitmap is IDisposable disposable)
        {
            try { disposable.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private bool TryCreateLinkedGalleryToken(
        string cacheKey,
        CancellationToken decodeCt,
        out CancellationTokenSource? linkedCts,
        out CancellationToken effectiveCt)
    {
        lock (_galleryCtsLock)
        {
            if (IsDisposed || decodeCt.IsCancellationRequested)
            {
                linkedCts = null;
                effectiveCt = default;
                return false;
            }

            if (_galleryCardGates.TryGetValue(cacheKey, out var gate))
            {
                if (gate.Cts.IsCancellationRequested)
                {
                    linkedCts = null;
                    effectiveCt = default;
                    return false;
                }

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(decodeCt, gate.Cts.Token);
                effectiveCt = linkedCts.Token;
                return true;
            }

            linkedCts = null;
            effectiveCt = decodeCt;
            return true;
        }
    }

    private CancellationToken RegisterGalleryCardVisibility(string cacheKey)
    {
        lock (_galleryCtsLock)
        {
            if (_galleryCardGates.TryGetValue(cacheKey, out var existing))
            {
                existing.RefCount++;
                return existing.Cts.Token;
            }

            var gate = new CardHydrationGate();
            _galleryCardGates[cacheKey] = gate;
            return gate.Cts.Token;
        }
    }

    private void UnregisterGalleryCardVisibility(string cacheKey)
    {
        CancellationTokenSource? ctsToCancel = null;
        lock (_galleryCtsLock)
        {
            if (!_galleryCardGates.TryGetValue(cacheKey, out var gate))
            {
                return;
            }

            gate.RefCount--;
            if (gate.RefCount <= 0)
            {
                _galleryCardGates.Remove(cacheKey);
                ctsToCancel = gate.Cts;
            }
        }

        CancelAndDisposeQuietly(ctsToCancel);
    }

    private bool TryBeginGalleryDecode(out long generation, out CancellationToken token)
    {
        lock (_galleryCtsLock)
        {
            if (IsDisposed || _galleryDecodeCts == null)
            {
                generation = 0;
                token = default;
                return false;
            }

            try
            {
                token = _galleryDecodeCts.Token;
                if (token.IsCancellationRequested)
                {
                    generation = 0;
                    return false;
                }

                generation = Volatile.Read(ref _galleryDecodeGeneration);
                return true;
            }
            catch (ObjectDisposedException)
            {
                generation = 0;
                token = default;
                return false;
            }
        }
    }

    public void SyncGallerySelection()
    {
        SyncSelectionStateToSession();
        if (_host.GetAssetListViewModel().IsGalleryViewMode)
        {
            _galleryRowList?.SyncSelectionStates();
        }
    }

    public void HandleAssetListTabActiveChanged(bool isAssetListActive)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        bool wasActive = _isAssetListTabActive;
        _isAssetListTabActive = isAssetListActive;

        if (!isAssetListActive)
        {
            CancelPendingGalleryDecodes();
            return;
        }

        if (!wasActive && _host.GetAssetListViewModel().IsGalleryViewMode)
        {
            UpdateGalleryLayout();
            _galleryRowList?.SyncSelectionStates();
            HydrateMaterializedGalleryCards();
        }
    }

    public void HandleGalleryViewportResized()
    {
        if (!IsGalleryActivelyVisible)
        {
            return;
        }

        CancellationTokenSource cts;
        CancellationTokenSource? previous;
        lock (_galleryCtsLock)
        {
            if (IsDisposed)
            {
                return;
            }

            previous = _galleryResizeDebounceCts;
            cts = new CancellationTokenSource();
            _galleryResizeDebounceCts = cts;
        }

        CancelQuietly(previous);
        var token = cts.Token;
        AsyncTaskObserver.Observe(RunDebouncedGalleryResizeAsync(cts, token), "gallery-viewport-resize-debounce");
    }

    private async Task RunDebouncedGalleryResizeAsync(CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            await Task.Delay(DefaultGalleryResizeDebounceMilliseconds, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || !IsGalleryActivelyVisible)
            {
                return;
            }

            _uiDispatcher.Post(() =>
            {
                if (!token.IsCancellationRequested && IsGalleryActivelyVisible)
                {
                    UpdateGalleryLayout();
                }
            }, UiDispatchPriority.Normal);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            lock (_galleryCtsLock)
            {
                if (ReferenceEquals(_galleryResizeDebounceCts, cts))
                {
                    _galleryResizeDebounceCts = null;
                }
            }

            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    public void UpdateGalleryLayout(double? availableWidthOverride = null)
    {
        if (_galleryRowList == null)
        {
            return;
        }

        var assetList = _host.GetAssetListViewModel();
        double cardWidth = assetList.GalleryCardWidth;
        double thumbHeight = assetList.GalleryThumbHeight;
        double availableWidth = availableWidthOverride ?? _host.GetGalleryAvailableWidth();
        if (availableWidth <= 10.0)
        {
            availableWidth = DefaultGalleryAvailableWidth;
        }

        int columns = CalculateGalleryColumns(availableWidth, cardWidth);
        int visibleRows = _host.GetGalleryVisibleRowCount?.Invoke()
            ?? Math.Max(4, (int)Math.Ceiling(480.0 / Math.Max(48.0, thumbHeight + 48.0)));
        long thumbnailBudgetBytes = _host.GetMemoryBudgetTracker?.Invoke()?.Policy.GetCategoryBudgetBytes(MemoryBudgetCategory.Thumbnails) ?? 0L;

        _galleryRowList.ConfigureCacheCapacity(Math.Max(16, visibleRows * 3));
        _galleryThumbnailCache.SetCapacity(AssetGalleryThumbnailCache.ComputeAdaptiveCapacity(visibleRows, columns, thumbnailBudgetBytes));

        _galleryRowList.UpdateLayout(columns, cardWidth, thumbHeight);

        _uiDispatcher.Post(() =>
        {
            if (!IsDisposed)
            {
                _galleryRowList?.TrimReusePool();
            }
        }, UiDispatchPriority.Background);
    }

    public static int CalculateGalleryColumns(double availableWidth, double cardWidth)
    {
        if (availableWidth <= 10.0)
        {
            availableWidth = DefaultGalleryAvailableWidth;
        }

        return Math.Max(1, (int)Math.Floor((availableWidth - GalleryScrollbarMargin) / (cardWidth + GalleryCardSpacing)));
    }

    public void HandleGalleryRowPrepared(AssetGalleryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (!IsGalleryActivelyVisible)
        {
            return;
        }

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        EnsureGalleryCacheBoundToSession(capturedToken);

        for (int i = 0; i < row.Cards.Count; i++)
        {
            var card = row.Cards[i];
            if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
            {
                continue;
            }

            if (card.IsHydrated && (card.DecodedBitmap != null || _host.DecodeThumbnailBitmap == null || card.ThumbnailPngBytes is not { Length: > 0 }))
            {
                continue;
            }

            var cacheKey = BuildSessionScopedThumbnailCacheKey(capturedToken, card.UniqueKey);
            var cardToken = RegisterGalleryCardVisibility(cacheKey);
            HydrateOrQueueGalleryCard(card, capturedToken, cacheKey, cardToken);
        }
    }

    public void HandleGalleryRowCleared(AssetGalleryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        for (int i = 0; i < row.Cards.Count; i++)
        {
            var card = row.Cards[i];
            if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
            {
                continue;
            }

            var cacheKey = BuildSessionScopedThumbnailCacheKey(capturedToken, card.UniqueKey);
            UnregisterGalleryCardVisibility(cacheKey);
        }
    }

    public void HydrateMaterializedGalleryCards()
    {
        if (!IsGalleryActivelyVisible || _galleryRowList == null)
        {
            return;
        }

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        EnsureGalleryCacheBoundToSession(capturedToken);

        _galleryRowList.ForEachMaterializedCard(card =>
        {
            if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
            {
                return;
            }

            if (card.IsHydrated && (card.DecodedBitmap != null || _host.DecodeThumbnailBitmap == null || card.ThumbnailPngBytes is not { Length: > 0 }))
            {
                return;
            }

            var cacheKey = BuildSessionScopedThumbnailCacheKey(capturedToken, card.UniqueKey);
            HydrateOrQueueGalleryCard(card, capturedToken, cacheKey, CancellationToken.None);
        });
    }

    public bool IsGalleryItemSelected(AssetItem item)
    {
        var assetList = _host.GetAssetListViewModel();
        var selectedKeys = assetList.SelectedKeys;
        if (selectedKeys.Count > 0)
        {
            if (AssetListViewModel.TryGetAssetSelectionKey(item, out var key) && selectedKeys.Contains(key))
            {
                return true;
            }

            return false;
        }

        var selected = _host.GetPrimarySelectedAsset();
        if (selected == null)
        {
            return false;
        }

        if (ReferenceEquals(selected, item))
        {
            return true;
        }

        return selected.PathID == item.PathID
            && selected.Type == item.Type
            && string.Equals(BuildGalleryItemKey(selected), BuildGalleryItemKey(item), StringComparison.Ordinal);
    }

    public static string BuildGalleryItemKey(AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.Handle != null && !string.IsNullOrWhiteSpace(item.Handle.UniqueID))
        {
            return item.Handle.UniqueID;
        }

        if (!string.IsNullOrWhiteSpace(item.UniqueID))
        {
            return item.UniqueID;
        }

        if (item.SourceFile != null)
        {
            return AssetHandle.BuildUniqueID(item.SourceFile, item.PathID);
        }

        return $"{item.Type}:{item.PathID}:{item.Name}";
    }

    private void OnAssetListGalleryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var assetList = _host.GetAssetListViewModel();
        if (e.PropertyName == nameof(AssetListViewModel.ViewMode))
        {
            if (!assetList.IsGalleryViewMode)
            {
                CancelPendingGalleryDecodes();
            }
            else
            {
                UpdateGalleryLayout();
                _galleryRowList?.SyncSelectionStates();
                HydrateMaterializedGalleryCards();
            }
        }
        else if (e.PropertyName == nameof(AssetListViewModel.GalleryTileSize))
        {
            CancelPendingGalleryDecodes();
            UpdateGalleryLayout();
            if (assetList.IsGalleryViewMode)
            {
                _galleryRowList?.SyncSelectionStates();
                HydrateMaterializedGalleryCards();
            }
        }
    }

    private void OnGalleryCardCreated(AssetGalleryCardViewModel card)
    {
        if (_host.DisposeThumbnailBitmap != null)
        {
            card.SetBitmapDisposer(_host.DisposeThumbnailBitmap);
        }
    }

    private void EnsureGalleryCacheBoundToSession(ExecutionContextToken token)
    {
        if (token.IsEmpty)
        {
            return;
        }

        var sessionChanged = false;
        lock (_gallerySessionLock)
        {
            if (!string.Equals(_lastGallerySessionId, token.SessionId, StringComparison.Ordinal)
                || _lastGallerySessionGeneration != token.SessionGeneration)
            {
                _lastGallerySessionId = token.SessionId ?? string.Empty;
                _lastGallerySessionGeneration = token.SessionGeneration;
                sessionChanged = true;
            }
        }

        if (sessionChanged)
        {
            CancelPendingGalleryDecodes();
            _galleryThumbnailCache.Clear();
        }
    }

    private static string BuildSessionScopedThumbnailCacheKey(ExecutionContextToken token, string cardKey)
    {
        if (token.IsEmpty)
        {
            return cardKey;
        }

        return $"{token.SessionId}:{token.SessionGeneration}:{cardKey}";
    }

    private bool IsGalleryDecodeCurrent(
        ExecutionContextToken capturedToken,
        long expectedGeneration,
        CancellationToken ct)
    {
        if (!IsGalleryActivelyVisible
            || ct.IsCancellationRequested
            || Volatile.Read(ref _galleryDecodeGeneration) != expectedGeneration)
        {
            return false;
        }

        if (!capturedToken.IsEmpty && _host.CaptureExecutionContextToken != null)
        {
            var current = _host.CaptureExecutionContextToken();
            if (capturedToken.HasTab)
            {
                if (!ExecutionContextValidator.IsTabCurrent(capturedToken, current, ct))
                {
                    return false;
                }
            }
            else if (!ExecutionContextValidator.IsSessionCurrent(capturedToken, current, ct))
            {
                return false;
            }
        }

        return true;
    }

    private void HydrateOrQueueGalleryCard(
        AssetGalleryCardViewModel card,
        ExecutionContextToken capturedToken,
        string cacheKey,
        CancellationToken cardToken)
    {
        if (!IsGalleryActivelyVisible || cardToken.IsCancellationRequested || !AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
        {
            return;
        }

        var hasCached = _galleryThumbnailCache.TryGet(cacheKey, out var cached);
        if (hasCached && (cached.PngBytes is not { Length: > 0 } || _host.DecodeThumbnailBitmap == null || card.DecodedBitmap != null))
        {
            card.ApplyHydratedThumbnail(cached.PngBytes, cached.Subtitle, cached.SwatchHex);
            return;
        }

        if (!TryBeginGalleryDecode(out var generation, out var decodeCt))
        {
            return;
        }

        if (!_galleryInFlightKeys.TryAdd(cacheKey, generation))
        {
            return;
        }

        if (!TryCreateLinkedGalleryToken(cacheKey, decodeCt, out var linkedCts, out var effectiveCt))
        {
            _galleryInFlightKeys.TryRemove(new KeyValuePair<string, long>(cacheKey, generation));
            return;
        }

        var assetItem = card.Item;

        var decodeTask = Task.Run(async () =>
        {
            var acquired = false;
            ConcurrencyLease? budgetCpuLease = null;
            Interlocked.Increment(ref _activeGalleryDecodeCount);
            try
            {
                if (IsDisposed || effectiveCt.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, effectiveCt))
                {
                    return;
                }

                AssetGalleryThumbnailResult decoded;
                if (hasCached)
                {
                    decoded = cached;
                }
                else
                {
                    var budgetTracker = _host.GetMemoryBudgetTracker?.Invoke();
                    if (budgetTracker != null)
                    {
                        budgetCpuLease = await budgetTracker.AcquireCpuSlotAsync(WorkPriority.Batch, effectiveCt).ConfigureAwait(false);
                    }
                    else
                    {
                        await _galleryDecodeSemaphore.WaitAsync(effectiveCt).ConfigureAwait(false);
                        acquired = true;
                    }

                    if (IsDisposed || effectiveCt.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, effectiveCt))
                    {
                        return;
                    }

                    AssetStudio.Object? obj = assetItem.Asset;
                    if (obj == null && assetItem.Handle != null)
                    {
                        if (assetItem.Handle.RealObject != null)
                        {
                            obj = assetItem.Handle.RealObject;
                        }
                        else if (assetItem.Handle.SourceFile != null)
                        {
                            obj = _host.GetAssetsManager().ResolveHandle(assetItem.Handle);
                        }
                    }

                    if (obj == null || IsDisposed || effectiveCt.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, effectiveCt))
                    {
                        return;
                    }

                    decoded = AssetGalleryThumbnailCache.DecodeForObject(obj, AssetGalleryThumbnailCache.DefaultThumbnailSide, effectiveCt);
                    if (IsDisposed || effectiveCt.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, effectiveCt))
                    {
                        return;
                    }

                    _galleryThumbnailCache.Put(cacheKey, decoded);
                }

                object? decodedBitmap = null;
                if (decoded.PngBytes is { Length: > 0 } && _host.DecodeThumbnailBitmap != null)
                {
                    decodedBitmap = _host.DecodeThumbnailBitmap(decoded.PngBytes);
                }

                if (IsDisposed || effectiveCt.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, effectiveCt))
                {
                    DisposeDecodedBitmapQuietly(decodedBitmap);
                    return;
                }

                var applyMetadataOnly = decoded.PngBytes is not { Length: > 0 } && string.IsNullOrWhiteSpace(decoded.SwatchHex) && string.IsNullOrWhiteSpace(decoded.Subtitle);
                _pendingGalleryCommits.Enqueue(new PendingGalleryCommit(
                    card,
                    decoded,
                    decodedBitmap,
                    capturedToken,
                    generation,
                    effectiveCt,
                    applyMetadataOnly));
                ScheduleGalleryCommitFlush();
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Gallery thumbnail decode failed for '{cacheKey}': {ex.Message}");
            }
            finally
            {
                linkedCts?.Dispose();
                budgetCpuLease?.Dispose();
                if (acquired)
                {
                    try
                    {
                        _galleryDecodeSemaphore.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                Interlocked.Decrement(ref _activeGalleryDecodeCount);
                _galleryInFlightKeys.TryRemove(new KeyValuePair<string, long>(cacheKey, generation));
            }
        }, CancellationToken.None);
        AsyncTaskObserver.Observe(decodeTask, "gallery-thumbnail-decode");
    }

    private void ScheduleGalleryCommitFlush()
    {
        if (IsDisposed)
        {
            DrainAndDisposePendingGalleryCommits();
            return;
        }

        if (Interlocked.CompareExchange(ref _galleryFlushScheduled, 1, 0) != 0)
        {
            return;
        }

        _uiDispatcher.Post(FlushPendingGalleryCommits, UiDispatchPriority.Background);
    }

    private void FlushPendingGalleryCommits()
    {
        var startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        var ticksPerMs = System.Diagnostics.Stopwatch.Frequency / 1000.0;

        try
        {
            while (_pendingGalleryCommits.TryDequeue(out var commit))
            {
                if (IsDisposed
                    || commit.CardToken.IsCancellationRequested
                    || !IsGalleryDecodeCurrent(commit.CapturedToken, commit.Generation, commit.CardToken))
                {
                    DisposeDecodedBitmapQuietly(commit.DecodedBitmap);
                    continue;
                }

                if (commit.ApplyMetadataOnly)
                {
                    DisposeDecodedBitmapQuietly(commit.DecodedBitmap);
                    commit.Card.MarkHydrated();
                }
                else
                {
                    commit.Card.ApplyHydratedThumbnail(
                        commit.Result.PngBytes,
                        commit.Result.Subtitle,
                        commit.Result.SwatchHex,
                        commit.DecodedBitmap);
                }

                if ((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) / ticksPerMs >= GalleryCommitFrameBudgetMilliseconds)
                {
                    break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _galleryFlushScheduled, 0);
            if (!_pendingGalleryCommits.IsEmpty)
            {
                if (IsDisposed)
                {
                    DrainAndDisposePendingGalleryCommits();
                }
                else
                {
                    ScheduleGalleryCommitFlush();
                }
            }
        }
    }

    public static List<AssetClassItem> BuildAssetClassItems(AssetsManager assetsManager)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);

        var items = new List<AssetClassItem>();
        var objectCounts = assetsManager.assetsFileList
            .SelectMany(file => file.SnapshotObjects().Select(obj => new { file.unityVersion, ClassID = (int)obj.type }))
            .GroupBy(x => (x.unityVersion, x.ClassID))
            .ToDictionary(x => x.Key, x => x.Count());

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assetsFile in assetsManager.assetsFileList)
        {
            AddSerializedTypes(assetsFile, assetsFile.m_Types, "Native", objectCounts, seen, items);
            AddSerializedTypes(assetsFile, assetsFile.m_RefTypes, "Reference", objectCounts, seen, items);
        }

        return items
            .OrderBy(x => x.UnityVersion, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ClassID)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void AddSerializedTypes(
        SerializedFile assetsFile,
        IEnumerable<SerializedType>? types,
        string sourceKind,
        Dictionary<(string UnityVersion, int ClassID), int> objectCounts,
        HashSet<string> seen,
        List<AssetClassItem> targetList)
    {
        if (types == null)
        {
            return;
        }

        foreach (var type in types)
        {
            var name = GetSerializedTypeName(type);
            var ns = type.m_NameSpace ?? string.Empty;
            var asm = type.m_AsmName ?? string.Empty;
            var key = string.Join("\u001f", assetsFile.unityVersion, type.classID.ToString(CultureInfo.InvariantCulture), name, ns, asm, sourceKind);
            if (!seen.Add(key))
            {
                continue;
            }

            objectCounts.TryGetValue((assetsFile.unityVersion, type.classID), out var objectCount);
            targetList.Add(new AssetClassItem
            {
                ClassID = type.classID,
                Name = name,
                Namespace = ns,
                Assembly = asm,
                UnityVersion = assetsFile.unityVersion,
                SourceFile = assetsFile.fileName,
                ObjectCount = objectCount,
                SourceKind = type.m_IsStrippedType ? $"{sourceKind} stripped" : sourceKind,
                SerializedType = type
            });
        }
    }

    public static string GetSerializedTypeName(SerializedType type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (!string.IsNullOrEmpty(type.m_KlassName))
        {
            return type.m_KlassName;
        }

        var rootNode = type.m_Type?.m_Nodes?.FirstOrDefault();
        if (!string.IsNullOrEmpty(rootNode?.m_Type))
        {
            return rootNode.m_Type;
        }

        return ClassIDTypeHelper.IsDefined(type.classID)
            ? ClassIDTypeHelper.FromClassId(type.classID).ToString()
            : $"Class {type.classID}";
    }

    public AssetClassItem? FilterAssetClasses(string? classSearchText, AssetClassItem? selectedItem)
    {
        var assetList = _host.GetAssetListViewModel();
        var effectiveSelected = selectedItem ?? assetList.SelectedAssetClass;
        AssetClassSelectionKey? selectedKey = effectiveSelected != null
            ? AssetClassSelectionKey.From(effectiveSelected)
            : null;

        var rawText = classSearchText ?? string.Empty;
        var trimmed = rawText.Trim();
        if (!string.Equals(assetList.ClassSearchText, rawText, StringComparison.Ordinal))
        {
            assetList.ClassSearchText = rawText;
        }

        if (!assetList.HasAppliedClassSearchFilter(trimmed))
        {
            assetList.FilterAssetClasses();
        }

        var match = FindMatchingAssetClass(assetList.AssetClasses, selectedKey);
        if (!ReferenceEquals(assetList.SelectedAssetClass, match))
        {
            assetList.SelectedAssetClass = match;
        }

        return match;
    }

    public static AssetClassItem? FindMatchingAssetClass(
        IReadOnlyList<AssetClassItem> visibleClasses,
        AssetClassSelectionKey? selectedKey)
    {
        if (selectedKey == null)
        {
            return null;
        }

        var key = selectedKey.Value;
        for (int i = 0; i < visibleClasses.Count; i++)
        {
            if (key.Matches(visibleClasses[i]))
            {
                return visibleClasses[i];
            }
        }

        return null;
    }

    public static AssetClassPreviewContent PrepareAssetClassPreview(AssetClassItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        return new AssetClassPreviewContent(
            FormattedText: FormatAssetClass(item),
            Title: $"{item.Name} (ClassID {item.ClassID})",
            StatusText: $"Asset class {item.ClassID}: {item.Name} ({item.ObjectCount} objects)");
    }

    public static string FormatAssetClass(AssetClassItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var sb = new StringBuilder();
        sb.AppendLine($"ClassID: {item.ClassID}");
        sb.AppendLine($"Name: {item.Name}");
        if (!string.IsNullOrEmpty(item.Namespace))
            sb.AppendLine($"Namespace: {item.Namespace}");
        if (!string.IsNullOrEmpty(item.Assembly))
            sb.AppendLine($"Assembly: {item.Assembly}");
        sb.AppendLine($"Unity version: {item.UnityVersion}");
        sb.AppendLine($"Source file: {item.SourceFile}");
        sb.AppendLine($"Source kind: {item.SourceKind}");
        sb.AppendLine($"Loaded objects: {item.ObjectCount}");
        sb.AppendLine();

        sb.AppendLine("──────────────────────────────────────────────────");
        sb.AppendLine("NOTE: Serialization Class vs Composite Asset");
        sb.AppendLine("- Serialization Class: Defines the raw binary layout structure (TypeTree)");
        sb.AppendLine("  for a Unity ClassIDType. It represents how objects are serialized in files.");
        sb.AppendLine("- Composite Asset (e.g. Prefab, FBX): These are logical assemblies of multiple");
        sb.AppendLine("  assets/GameObjects. A Prefab contains references (PPtrs) to other components");
        sb.AppendLine("  and structures; it is not a simple asset (like a Mesh or Texture) but a graph.");
        sb.AppendLine("──────────────────────────────────────────────────");
        sb.AppendLine();

        var nodes = item.SerializedType?.m_Type?.m_Nodes;
        if (nodes == null || nodes.Count == 0)
        {
            sb.AppendLine("No TypeTree available for this class.");
            return sb.ToString();
        }

        sb.AppendLine($"TypeTree nodes: {nodes.Count}");
        sb.AppendLine("Level  Type  Name  ByteSize  Index  Version  MetaFlag");
        foreach (var node in nodes)
        {
            var indent = new string(' ', Math.Max(0, node.m_Level) * 2);
            sb.Append(indent);
            sb.Append(node.m_Type);
            if (!string.IsNullOrEmpty(node.m_Name))
            {
                sb.Append(' ');
                sb.Append(node.m_Name);
            }
            sb.Append("  [");
            sb.Append("size=");
            sb.Append(node.m_ByteSize.ToString(CultureInfo.InvariantCulture));
            sb.Append(", index=");
            sb.Append(node.m_Index.ToString(CultureInfo.InvariantCulture));
            sb.Append(", version=");
            sb.Append(node.m_Version.ToString(CultureInfo.InvariantCulture));
            sb.Append(", meta=0x");
            sb.Append(node.m_MetaFlag.ToString("X", CultureInfo.InvariantCulture));
            sb.AppendLine("]");
        }

        return sb.ToString();
    }

    public static void SyncAssetClassCollection(
        ObservableCollection<AssetClassItem>? collection,
        IReadOnlyList<AssetClassItem>? targetList)
    {
        if (collection == null)
        {
            return;
        }

        if (targetList == null || targetList.Count == 0)
        {
            if (collection.Count > 0)
            {
                collection.Clear();
            }
            return;
        }

        if (collection is BulkObservableCollection<AssetClassItem> bulk)
        {
            var existingByItem = new Dictionary<AssetClassItem, AssetClassItem>(collection.Count);
            for (int i = 0; i < collection.Count; i++)
            {
                existingByItem.TryAdd(collection[i], collection[i]);
            }

            var reconciled = new List<AssetClassItem>(targetList.Count);
            var copyPairs = new List<(AssetClassItem Target, AssetClassItem Source)>();
            var structureChanged = collection.Count != targetList.Count;
            for (int i = 0; i < targetList.Count; i++)
            {
                var targetItem = targetList[i];
                if (existingByItem.TryGetValue(targetItem, out var existing))
                {
                    copyPairs.Add((existing, targetItem));
                    reconciled.Add(existing);
                    if (!structureChanged && !ReferenceEquals(collection[i], existing))
                    {
                        structureChanged = true;
                    }
                }
                else
                {
                    reconciled.Add(targetItem);
                    structureChanged = true;
                }
            }

            if (structureChanged)
            {
                bulk.ReplaceAll(reconciled);
            }

            for (int i = 0; i < copyPairs.Count; i++)
            {
                copyPairs[i].Target.CopyFrom(copyPairs[i].Source);
            }

            return;
        }

        if (collection.Count == 0)
        {
            foreach (var item in targetList)
            {
                collection.Add(item);
            }
            return;
        }

        var targetSet = new HashSet<AssetClassItem>(targetList);
        for (int i = collection.Count - 1; i >= 0; i--)
        {
            if (!targetSet.Contains(collection[i]))
            {
                collection.RemoveAt(i);
            }
        }

        for (int i = 0; i < targetList.Count; i++)
        {
            var targetItem = targetList[i];
            if (i < collection.Count)
            {
                if (EqualityComparer<AssetClassItem>.Default.Equals(collection[i], targetItem))
                {
                    collection[i].CopyFrom(targetItem);
                    continue;
                }

                int indexInCollection = -1;
                for (int j = i + 1; j < collection.Count; j++)
                {
                    if (EqualityComparer<AssetClassItem>.Default.Equals(collection[j], targetItem))
                    {
                        indexInCollection = j;
                        break;
                    }
                }

                if (indexInCollection != -1)
                {
                    collection[indexInCollection].CopyFrom(targetItem);
                    collection.Move(indexInCollection, i);
                }
                else
                {
                    collection.Insert(i, targetItem);
                }
            }
            else
            {
                collection.Add(targetItem);
            }
        }

        while (collection.Count > targetList.Count)
        {
            collection.RemoveAt(collection.Count - 1);
        }
    }

    public void UpdateAssetClassesIncremental(string? classSearchText, List<AssetClassItem>? updatedClassItems)
    {
        if (updatedClassItems == null)
        {
            return;
        }

        var assetList = _host.GetAssetListViewModel();
        assetList.ClassSearchText = classSearchText?.Trim() ?? string.Empty;
        assetList.UpdateAssetClassesIncremental(updatedClassItems);
    }

    public void ApplyShowClassInstances(AssetClassItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        _host.PrioritizeUserInteraction();
        _host.GetAssetListViewModel().SetClassFilterOverride(item);
    }

    public void ClearClassFilterOverride()
    {
        _host.PrioritizeUserInteraction();
        _host.GetAssetListViewModel().ClearClassFilterOverride();
    }
}
