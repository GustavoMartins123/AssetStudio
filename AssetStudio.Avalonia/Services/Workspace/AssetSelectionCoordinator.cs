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
}

public sealed class AssetSelectionCoordinator : IDisposable
{
    public const int DefaultSearchDebounceMilliseconds = 800;
    public const double DefaultGalleryAvailableWidth = 420.0;
    public const double GalleryCardSpacing = 8.0;
    public const double GalleryScrollbarMargin = 26.0;

    private readonly AssetSelectionHostContext _host;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly AssetGalleryThumbnailCache _galleryThumbnailCache = new();
    private IDisposable? _thumbnailRecoveryRegistration;
    private readonly SemaphoreSlim _galleryDecodeSemaphore;
    private readonly ConcurrentDictionary<string, long> _galleryInFlightKeys = new(StringComparer.Ordinal);
    private readonly object _gallerySessionLock = new();
    private readonly object _galleryCtsLock = new();
    private readonly object _sortCtsLock = new();
    private static readonly object s_loopOwnedSearchDebounceMarker = new();
    private readonly ConditionalWeakTable<CancellationTokenSource, object> _loopOwnedSearchDebounces = new();
    private CancellationTokenSource? _listSearchDebounce;
    private CancellationTokenSource? _galleryDecodeCts = new();
    private CancellationTokenSource? _activeSortCts;
    private VirtualAssetGalleryRowList? _galleryRowList;
    private long _galleryDecodeGeneration;
    private long _sortGeneration;
    private string _lastGallerySessionId = string.Empty;
    private long _lastGallerySessionGeneration;
    private int _activeGalleryDecodeCount;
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

    public VirtualAssetGalleryRowList InitializeGallery(bool isAssetListTabActive)
    {
        _isAssetListTabActive = isAssetListTabActive;
        var assetList = _host.GetAssetListViewModel();

        _galleryRowList?.Detach();
        _galleryRowList = new VirtualAssetGalleryRowList(
            assetList.VisibleItems,
            keySelector: BuildGalleryItemKey,
            isSelectedSelector: IsGalleryItemSelected,
            onCardCreated: OnGalleryCardCreated);

        assetList.PropertyChanged -= OnAssetListGalleryPropertyChanged;
        assetList.PropertyChanged += OnAssetListGalleryPropertyChanged;
        UpdateGalleryLayout();
        return _galleryRowList;
    }

    public void DisposeGallery()
    {
        _isAssetListTabActive = false;
        CancelPendingGalleryDecodes();

        var assetList = _host.GetAssetListViewModel();
        assetList.PropertyChanged -= OnAssetListGalleryPropertyChanged;

        _galleryRowList?.Detach();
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
        lock (_galleryCtsLock)
        {
            Interlocked.Increment(ref _galleryDecodeGeneration);
            _galleryInFlightKeys.Clear();
            previous = _galleryDecodeCts;
            _galleryDecodeCts = IsDisposed ? null : new CancellationTokenSource();
            if (previous != null)
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        if (previous != null)
        {
            try { previous.Dispose(); } catch (ObjectDisposedException) { }
        }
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
        if (IsGalleryActivelyVisible)
        {
            UpdateGalleryLayout();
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
        _galleryRowList.UpdateLayout(columns, cardWidth, thumbHeight);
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

        for (int i = 0; i < row.Cards.Count; i++)
        {
            HydrateOrQueueGalleryCard(row.Cards[i]);
        }
    }

    public void HydrateMaterializedGalleryCards()
    {
        if (!IsGalleryActivelyVisible || _galleryRowList == null)
        {
            return;
        }

        _galleryRowList.ForEachMaterializedCard(card =>
        {
            if (!card.HasThumbnail && !card.HasSwatch)
            {
                HydrateOrQueueGalleryCard(card);
            }
        });
    }

    public bool IsGalleryItemSelected(AssetItem item)
    {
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
        if (!IsGalleryActivelyVisible)
        {
            return;
        }

        HydrateOrQueueGalleryCard(card);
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

    private void HydrateOrQueueGalleryCard(AssetGalleryCardViewModel card)
    {
        if (!IsGalleryActivelyVisible || !AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
        {
            return;
        }

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        EnsureGalleryCacheBoundToSession(capturedToken);
        var cacheKey = BuildSessionScopedThumbnailCacheKey(capturedToken, card.UniqueKey);

        if (_galleryThumbnailCache.TryGet(cacheKey, out var cached))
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

        var assetItem = card.Item;

        var decodeTask = Task.Run(async () =>
        {
            var acquired = false;
            ConcurrencyLease? budgetCpuLease = null;
            Interlocked.Increment(ref _activeGalleryDecodeCount);
            try
            {
                if (IsDisposed || decodeCt.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, decodeCt))
                {
                    return;
                }

                var budgetTracker = _host.GetMemoryBudgetTracker?.Invoke();
                if (budgetTracker != null)
                {
                    budgetCpuLease = await budgetTracker.AcquireCpuSlotAsync(WorkPriority.Batch, decodeCt).ConfigureAwait(false);
                }
                else
                {
                    await _galleryDecodeSemaphore.WaitAsync(decodeCt).ConfigureAwait(false);
                    acquired = true;
                }

                if (IsDisposed || !IsGalleryDecodeCurrent(capturedToken, generation, decodeCt))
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

                if (obj == null || IsDisposed || !IsGalleryDecodeCurrent(capturedToken, generation, decodeCt))
                {
                    return;
                }

                var decoded = AssetGalleryThumbnailCache.DecodeForObject(obj, AssetGalleryThumbnailCache.DefaultThumbnailSide);
                if (IsDisposed || !IsGalleryDecodeCurrent(capturedToken, generation, decodeCt))
                {
                    return;
                }

                _galleryThumbnailCache.Put(cacheKey, decoded);
                if (IsDisposed || !IsGalleryDecodeCurrent(capturedToken, generation, decodeCt))
                {
                    return;
                }

                _uiDispatcher.Post(() =>
                {
                    if (IsDisposed || !IsGalleryDecodeCurrent(capturedToken, generation, decodeCt))
                    {
                        return;
                    }

                    card.ApplyHydratedThumbnail(decoded.PngBytes, decoded.Subtitle, decoded.SwatchHex);
                }, UiDispatchPriority.Background);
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
        AssetClassSelectionKey? selectedKey = selectedItem != null
            ? AssetClassSelectionKey.From(selectedItem)
            : null;

        var rawText = classSearchText ?? string.Empty;
        var trimmed = rawText.Trim();
        var assetList = _host.GetAssetListViewModel();
        if (!string.Equals(assetList.ClassSearchText, rawText, StringComparison.Ordinal))
        {
            assetList.ClassSearchText = rawText;
        }

        if (!assetList.HasAppliedClassSearchFilter(trimmed))
        {
            assetList.FilterAssetClasses();
        }

        return FindMatchingAssetClass(assetList.AssetClasses, selectedKey);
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
            collection.Clear();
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
