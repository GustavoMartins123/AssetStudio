#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Models;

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
    public Func<AssetHandle, string?>? ResolveLazyHandleSourcePath { get; init; }
    public Func<ExecutionContextToken>? CaptureExecutionContextToken { get; init; }
    public Func<ProjectSelectionState?>? GetProjectSelectionState { get; init; }
    public Func<MemoryBudgetTracker?>? GetMemoryBudgetTracker { get; init; }
    public Func<AdaptiveMemoryCoordinator?>? GetAdaptiveMemoryCoordinator { get; init; }
    public Func<byte[]?, object?>? DecodeThumbnailBitmap { get; init; }
    public Action<object?>? DisposeThumbnailBitmap { get; init; }
    public Func<byte[]?, int, int, object?>? CreateBitmapFromBgra { get; init; }
    public Action<IReadOnlyList<object>>? DisposeBitmapsBatch { get; init; }
    public Func<double>? GetGalleryRenderScaling { get; init; }
    public Func<string?>? GetProjectCacheFolderPath { get; init; }
    public Func<bool>? ShouldPauseBackgroundWork { get; init; }
    public Func<MemoryAdaptiveDirectives?>? EvaluateAdaptiveMemoryPressure { get; init; }
    public Func<MultiLevelThumbnailStore, Action<MemoryAdaptiveDirectives>?, IDisposable>? RegisterThumbnailStore { get; init; }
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

    private readonly record struct CardSubscriptionKey(int RowIndex, string CardUniqueKey);

    private sealed record CoalescedThumbnailResult(
        ThumbnailCacheKey Key,
        ThumbnailMetadataEntry? Metadata,
        bool HasBitmap,
        bool ApplyMetadataOnly,
        byte[]? CompressedPngBytes,
        long EstimatedResidentBytes);

    private readonly record struct PendingGalleryCommit(
        AssetGalleryCardViewModel Card,
        ThumbnailCacheKey ResidencyKey,
        ThumbnailMetadataEntry? Metadata,
        ThumbnailBitmapLease? Lease,
        ExecutionContextToken CapturedToken,
        long Generation,
        bool ApplyMetadataOnly);

    private readonly AssetSelectionHostContext _host;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly AssetGalleryThumbnailCache _galleryThumbnailCache = new();
    private readonly MultiLevelThumbnailStore _multiLevelStore;
    private readonly GalleryThumbnailScheduler _galleryScheduler;
    private readonly AdaptiveMemoryCoordinator? _adaptiveMemoryCoordinator;
    private IDisposable? _thumbnailStoreMemoryRegistration;
    private IDisposable? _reclaimerRegistration;
    private readonly SemaphoreSlim _galleryDecodeSemaphore;
    private readonly ConcurrentQueue<PendingGalleryCommit> _pendingGalleryCommits = new();
    private readonly Dictionary<CardSubscriptionKey, ThumbnailJobSubscription> _rowSubscriptions = new();
    private readonly Dictionary<CardSubscriptionKey, ThumbnailJobSubscription> _prefetchSubscriptions = new();
    private readonly Dictionary<int, AssetGalleryRowViewModel> _activeGalleryRows = new();
    private readonly HashSet<string> _cancelledVisibleCardKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sourceFileFingerprints = new(StringComparer.Ordinal);
    private readonly object _gallerySessionLock = new();
    private readonly object _gallerySettingsLock = new();
    private readonly object _galleryCtsLock = new();
    private readonly object _sortCtsLock = new();
    private static readonly object s_loopOwnedSearchDebounceMarker = new();
    private readonly ConditionalWeakTable<CancellationTokenSource, object> _loopOwnedSearchDebounces = new();
    private CancellationTokenSource? _listSearchDebounce;
    private CancellationTokenSource? _galleryResizeDebounceCts;
    private CancellationTokenSource? _galleryDecodeCts = new();
    private CancellationTokenSource? _activeSortCts;
    private VirtualAssetGalleryRowList? _galleryRowList;
    private ThumbnailFitMode _thumbnailFitMode = ThumbnailFitMode.Contain;
    private ThumbnailColorFlags _thumbnailColorFlags = ThumbnailColorFlags.Default;
    private ThumbnailTransformFlags? _thumbnailTransformOverride;
    private int _currentTargetSideBucket = ThumbnailDisplaySettings.BucketSide(AssetGalleryThumbnailCache.DefaultThumbnailSide);
    private string _attachedCacheRoot = string.Empty;
    private string _currentProjectKey = string.Empty;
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

        var budgetTracker = _host.GetMemoryBudgetTracker?.Invoke();
        var adaptiveCoordinator = _host.GetAdaptiveMemoryCoordinator?.Invoke();
        Action<IReadOnlyList<object>>? disposeBatch = _host.DisposeBitmapsBatch
            ?? (_host.DisposeThumbnailBitmap != null
                ? bitmaps =>
                {
                    for (int i = 0; i < bitmaps.Count; i++)
                    {
                        _host.DisposeThumbnailBitmap(bitmaps[i]);
                    }
                }
                : null);

        _multiLevelStore = new MultiLevelThumbnailStore(
            disposeBitmapBatch: disposeBatch,
            ledger: adaptiveCoordinator?.Ledger,
            budgetTracker: budgetTracker,
            ledgerScope: $"AssetGallery:{RuntimeHelpers.GetHashCode(this)}");
        _reclaimerRegistration = ProjectSessionMemoryReclaimer.RegisterThumbnailStore(_multiLevelStore);

        _galleryScheduler = new GalleryThumbnailScheduler(
            maxConcurrency: decodeConcurrency,
            memoryCoordinator: adaptiveCoordinator,
            shouldPauseBackgroundWork: _host.ShouldPauseBackgroundWork,
            onScrollSettled: OnGalleryScrollSettled);

        if (_host.RegisterThumbnailStore != null)
        {
            _thumbnailStoreMemoryRegistration = _host.RegisterThumbnailStore(
                _multiLevelStore,
                directives =>
                {
                    if (!IsDisposed)
                    {
                        _galleryScheduler.ApplyAdaptiveDirectives(directives);
                    }
                });
        }
        else if (adaptiveCoordinator != null)
        {
            _thumbnailStoreMemoryRegistration = adaptiveCoordinator.RegisterRecoveryParticipant(
                _multiLevelStore.CreateRecoveryParticipant());
        }

        if (adaptiveCoordinator != null)
        {
            _adaptiveMemoryCoordinator = adaptiveCoordinator;
            adaptiveCoordinator.PressureLevelChanged += OnAdaptiveMemoryPressureLevelChanged;
        }
    }

    public MultiLevelThumbnailStore ThumbnailStore => _multiLevelStore;
    public GalleryThumbnailScheduler ThumbnailScheduler => _galleryScheduler;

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

    public void CancelSearchDebounce()
        => CancelQuietly(Volatile.Read(ref _listSearchDebounce));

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
        Math.Max(Volatile.Read(ref _activeGalleryDecodeCount), _galleryScheduler.InFlightCount);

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

    public static string ResolveAssetPath(
        AssetItem item,
        Func<AssetHandle, string?>? resolveLazyHandleSourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        string? candidate = !string.IsNullOrWhiteSpace(item.SourceFile?.originalPath)
            ? item.SourceFile.originalPath
            : item.SourceFile?.fullName;

        if (item.Handle != null && (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate)))
        {
            var resolved = resolveLazyHandleSourcePath?.Invoke(item.Handle);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                candidate = resolved;
            }
            else if (string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(item.Handle.OriginalPath))
            {
                candidate = item.Handle.OriginalPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        if (!string.IsNullOrWhiteSpace(item.Container))
        {
            return item.Container;
        }

        if (!string.IsNullOrWhiteSpace(item.Handle?.SerializedFileName))
        {
            return item.Handle.SerializedFileName;
        }

        return item.Name ?? string.Empty;
    }

    public static string FormatAssetPathsForClipboard(
        AssetItem? contextItem,
        IReadOnlyList<AssetItem>? selectedItems,
        AssetItem? fallbackSelectedItem,
        Func<AssetHandle, string?>? resolveLazyHandleSourcePath,
        out int pathCount)
    {
        if (selectedItems is { Count: > 1 })
        {
            var paths = new List<string>(selectedItems.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selectedItems.Count; i++)
            {
                var path = ResolveAssetPath(selectedItems[i], resolveLazyHandleSourcePath);
                if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                {
                    paths.Add(path);
                }
            }

            pathCount = paths.Count;
            return paths.Count > 0 ? string.Join(Environment.NewLine, paths) : string.Empty;
        }

        var target = contextItem
            ?? (selectedItems is { Count: 1 } ? selectedItems[0] : fallbackSelectedItem);
        if (target == null)
        {
            pathCount = 0;
            return string.Empty;
        }

        var single = ResolveAssetPath(target, resolveLazyHandleSourcePath);
        if (string.IsNullOrWhiteSpace(single))
        {
            pathCount = 0;
            return string.Empty;
        }

        pathCount = 1;
        return single;
    }

    public async Task CopyAssetPathAsync(
        AssetItem? contextItem,
        IReadOnlyList<AssetItem>? selectedItems,
        AssetItem? fallbackSelectedItem = null)
    {
        var text = FormatAssetPathsForClipboard(
            contextItem,
            selectedItems,
            fallbackSelectedItem,
            _host.ResolveLazyHandleSourcePath,
            out int pathCount);

        if (pathCount == 0 || string.IsNullOrWhiteSpace(text))
        {
            _host.UpdateStatus("Asset path is unavailable.");
            return;
        }

        if (await _host.CopyTextToClipboardAsync(text))
        {
            _host.UpdateStatus(pathCount == 1
                ? $"Copied asset path: {text}"
                : $"Copied {pathCount} asset paths.");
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
        lock (_galleryCtsLock)
        {
            _activeGalleryRows.Clear();
            _cancelledVisibleCardKeys.Clear();
        }
        _galleryThumbnailCache.Clear();
        _multiLevelStore.ClearCaches(clearDisk: false, resetRevisionsAndDependencies: false);
        _sourceFileFingerprints.Clear();
    }

    public void ResetGalleryThumbnails()
    {
        CancelPendingGalleryDecodes();
        lock (_galleryCtsLock)
        {
            _activeGalleryRows.Clear();
            _cancelledVisibleCardKeys.Clear();
        }
        _galleryThumbnailCache.Clear();
        _multiLevelStore.ClearCaches(clearDisk: false, resetRevisionsAndDependencies: false);
        _sourceFileFingerprints.Clear();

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

    public void InvalidateAllGalleryThumbnails()
    {
        CancelPendingGalleryDecodes();
        lock (_galleryCtsLock)
        {
            _activeGalleryRows.Clear();
            _cancelledVisibleCardKeys.Clear();
        }
        _galleryThumbnailCache.Clear();
        _multiLevelStore.InvalidateAll();
        _sourceFileFingerprints.Clear();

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

    public ThumbnailDisplaySettings GetCurrentGalleryThumbnailSettings()
    {
        lock (_gallerySettingsLock)
        {
            return new ThumbnailDisplaySettings(
                _currentTargetSideBucket,
                _thumbnailFitMode,
                _thumbnailTransformOverride ?? ThumbnailTransformFlags.DefaultTexture,
                _thumbnailColorFlags);
        }
    }

    public void UpdateGalleryThumbnailSettings(
        ThumbnailTransformFlags? transformFlags = null,
        ThumbnailColorFlags? colorFlags = null,
        ThumbnailFitMode? fitMode = null)
    {
        bool changed = false;
        lock (_gallerySettingsLock)
        {
            if (transformFlags.HasValue && _thumbnailTransformOverride != transformFlags)
            {
                _thumbnailTransformOverride = transformFlags;
                changed = true;
            }

            if (colorFlags.HasValue && _thumbnailColorFlags != colorFlags.Value)
            {
                _thumbnailColorFlags = colorFlags.Value;
                changed = true;
            }

            if (fitMode.HasValue && _thumbnailFitMode != fitMode.Value)
            {
                _thumbnailFitMode = fitMode.Value;
                changed = true;
            }
        }

        if (!changed || IsDisposed)
        {
            return;
        }

        CancelPendingGalleryDecodes();
        PostRehydrateMaterializedCards();
    }

    public void AttachPersistentThumbnailCache(string? projectFolderPath)
    {
        if (IsDisposed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(projectFolderPath))
        {
            DetachPersistentThumbnailCache();
            return;
        }

        string cacheRoot;
        string projectKey;
        try
        {
            cacheRoot = PersistentThumbnailCache.GetDefaultCacheRoot(projectFolderPath);
            projectKey = SQLiteProjectIndexCache.GetFolderCacheKey(projectFolderPath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Failed to resolve persistent thumbnail cache root for '{projectFolderPath}': {ex.Message}");
            return;
        }

        var pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        lock (_gallerySessionLock)
        {
            if (string.Equals(_attachedCacheRoot, cacheRoot, pathComparison) && _multiLevelStore.HasDiskCache)
            {
                _currentProjectKey = projectKey;
                return;
            }

            _attachedCacheRoot = cacheRoot;
            _currentProjectKey = projectKey;
        }

        try
        {
            var diskCache = new PersistentThumbnailCache(cacheRoot);
            _multiLevelStore.AttachDiskCache(diskCache, ownsDiskCache: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Failed to attach persistent thumbnail cache at '{cacheRoot}': {ex.Message}");
            lock (_gallerySessionLock)
            {
                _attachedCacheRoot = string.Empty;
            }

            _multiLevelStore.AttachDiskCache(null, ownsDiskCache: false);
        }
    }

    public void DetachPersistentThumbnailCache()
    {
        lock (_gallerySessionLock)
        {
            _attachedCacheRoot = string.Empty;
            _currentProjectKey = string.Empty;
        }

        _multiLevelStore.AttachDiskCache(null, ownsDiskCache: false);
    }

    public Task FlushPersistentThumbnailCacheAsync(CancellationToken cancellationToken = default)
        => _multiLevelStore.FlushDiskAsync(cancellationToken);

    public void InvalidateAssetThumbnail(string assetUniqueId)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(assetUniqueId))
        {
            return;
        }

        var affected = CollectAffectedAssetsForRehydration(assetUniqueId);
        _multiLevelStore.BumpAssetRevision(assetUniqueId);

        Action refreshAction = () =>
        {
            if (!IsGalleryActivelyVisible || _galleryRowList == null)
            {
                return;
            }

            var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
            _galleryRowList.ForEachMaterializedCard(card =>
            {
                if (!affected.Contains(card.UniqueKey) || !AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
                {
                    return;
                }

                DisposeCardSubscriptionsByUniqueKey(card.UniqueKey);
                card.ReleaseDecodedBitmap();
                var key = BuildThumbnailCacheKey(card, capturedToken);
                HydrateOrQueueGalleryCard(card, rowIndex: -1, capturedToken, key);
            });
        };

        if (_uiDispatcher.CheckAccess())
        {
            refreshAction();
        }
        else if (!_host.IsClosingOrClosed())
        {
            _uiDispatcher.Post(refreshAction, UiDispatchPriority.Normal);
        }
    }

    public void InvalidateSourceFileThumbnails(string sourceFileKey)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(sourceFileKey))
        {
            return;
        }

        _multiLevelStore.InvalidateBySourceFile(sourceFileKey);
        _sourceFileFingerprints.TryRemove(sourceFileKey, out _);

        Action refreshAction = () =>
        {
            if (!IsGalleryActivelyVisible || _galleryRowList == null)
            {
                return;
            }

            var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
            _galleryRowList.ForEachMaterializedCard(card =>
            {
                if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
                {
                    return;
                }

                if (!string.Equals(GetSourceFileKey(card.Item), sourceFileKey, StringComparison.Ordinal))
                {
                    return;
                }

                DisposeCardSubscriptionsByUniqueKey(card.UniqueKey);
                card.ReleaseDecodedBitmap();
                var key = BuildThumbnailCacheKey(card, capturedToken);
                HydrateOrQueueGalleryCard(card, rowIndex: -1, capturedToken, key);
            });
        };

        if (_uiDispatcher.CheckAccess())
        {
            refreshAction();
        }
        else if (!_host.IsClosingOrClosed())
        {
            _uiDispatcher.Post(refreshAction, UiDispatchPriority.Normal);
        }
    }

    public void TrimThumbnailCachesForPressure(MemoryPressureLevel level, double retentionFactor)
    {
        if (IsDisposed)
        {
            return;
        }

        double clamped = double.IsFinite(retentionFactor) ? Math.Clamp(retentionFactor, 0.0, 1.0) : 1.0;
        _multiLevelStore.ResidencyPool.TrimOffViewportDetailed(clamped);
        _multiLevelStore.TrimCompressedToFraction(clamped);
        _multiLevelStore.TrimMetadataToFraction(clamped);
        _galleryThumbnailCache.TrimToFraction(clamped);

        if (level is MemoryPressureLevel.Elevated or MemoryPressureLevel.Critical && clamped <= 0.5)
        {
            SpriteHelper.ClearAtlasCache();
        }

        if (_adaptiveMemoryCoordinator != null)
        {
            _galleryScheduler.ApplyAdaptiveDirectives(_adaptiveMemoryCoordinator.CurrentDirectives);
        }
        else
        {
            double parallelismScale = level switch
            {
                MemoryPressureLevel.Critical => 0.25,
                MemoryPressureLevel.Elevated => 0.5,
                MemoryPressureLevel.Moderate => 0.75,
                _ => 1.0
            };
            double prefetchScale = level switch
            {
                MemoryPressureLevel.Critical => 0.0,
                MemoryPressureLevel.Elevated => 0.25,
                MemoryPressureLevel.Moderate => 0.5,
                _ => 1.0
            };
            _galleryScheduler.SetParallelismScale(parallelismScale);
            _galleryScheduler.SetPrefetchScale(prefetchScale);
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
        if (_adaptiveMemoryCoordinator != null)
        {
            _adaptiveMemoryCoordinator.PressureLevelChanged -= OnAdaptiveMemoryPressureLevelChanged;
        }

        Interlocked.Exchange(ref _thumbnailStoreMemoryRegistration, null)?.Dispose();
        Interlocked.Exchange(ref _reclaimerRegistration, null)?.Dispose();
        _galleryScheduler.Dispose();
        _multiLevelStore.Dispose();

        try { _galleryDecodeSemaphore.Dispose(); } catch (ObjectDisposedException) { }
    }

    public void CancelPendingGalleryDecodes()
    {
        CancellationTokenSource? previous;
        List<ThumbnailJobSubscription>? subsToDispose = null;
        lock (_galleryCtsLock)
        {
            Interlocked.Increment(ref _galleryDecodeGeneration);
            if (_rowSubscriptions.Count > 0 || _prefetchSubscriptions.Count > 0)
            {
                subsToDispose = new List<ThumbnailJobSubscription>(_rowSubscriptions.Count + _prefetchSubscriptions.Count);
                foreach (var sub in _rowSubscriptions.Values)
                {
                    subsToDispose.Add(sub);
                }

                foreach (var sub in _prefetchSubscriptions.Values)
                {
                    subsToDispose.Add(sub);
                }

                _rowSubscriptions.Clear();
                _prefetchSubscriptions.Clear();
            }

            previous = _galleryDecodeCts;
            _galleryDecodeCts = IsDisposed ? null : new CancellationTokenSource();
            if (previous != null)
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        if (subsToDispose != null)
        {
            for (int i = 0; i < subsToDispose.Count; i++)
            {
                subsToDispose[i].Dispose();
            }
        }

        _galleryScheduler.CancelAll();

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
            ReleasePendingCommitBitmap(commit);
        }
    }

    private void ReleasePendingCommitBitmap(PendingGalleryCommit commit)
    {
        commit.Lease?.Dispose();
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

    private void TrackRowSubscription(CardSubscriptionKey key, ThumbnailJobSubscription subscription)
    {
        ThumbnailJobSubscription? previous = null;
        lock (_galleryCtsLock)
        {
            if (IsDisposed)
            {
                previous = subscription;
            }
            else
            {
                _rowSubscriptions.TryGetValue(key, out previous);
                _rowSubscriptions[key] = subscription;
            }
        }

        previous?.Dispose();
    }

    private void TrackPrefetchSubscription(CardSubscriptionKey key, ThumbnailJobSubscription subscription)
    {
        ThumbnailJobSubscription? previous = null;
        lock (_galleryCtsLock)
        {
            if (IsDisposed)
            {
                previous = subscription;
            }
            else
            {
                _prefetchSubscriptions.TryGetValue(key, out previous);
                _prefetchSubscriptions[key] = subscription;
            }
        }

        previous?.Dispose();
    }

    private void DisposeCardSubscriptionsByUniqueKey(string cardUniqueKey)
    {
        List<ThumbnailJobSubscription>? toDispose = null;
        lock (_galleryCtsLock)
        {
            RemoveSubscriptionsMatchingLocked(_rowSubscriptions, cardUniqueKey, ref toDispose);
            RemoveSubscriptionsMatchingLocked(_prefetchSubscriptions, cardUniqueKey, ref toDispose);
        }

        if (toDispose != null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
        }
    }

    private static void RemoveSubscriptionsMatchingLocked(
        Dictionary<CardSubscriptionKey, ThumbnailJobSubscription> map,
        string cardUniqueKey,
        ref List<ThumbnailJobSubscription>? toDispose)
    {
        if (map.Count == 0)
        {
            return;
        }

        List<CardSubscriptionKey>? keys = null;
        foreach (var kv in map)
        {
            if (string.Equals(kv.Key.CardUniqueKey, cardUniqueKey, StringComparison.Ordinal))
            {
                keys ??= new List<CardSubscriptionKey>();
                keys.Add(kv.Key);
            }
        }

        if (keys == null)
        {
            return;
        }

        for (int i = 0; i < keys.Count; i++)
        {
            if (map.Remove(keys[i], out var sub))
            {
                toDispose ??= new List<ThumbnailJobSubscription>();
                toDispose.Add(sub);
            }
        }
    }

    private void PrunePrefetchSubscriptions(int prefetchStartRow, int prefetchEndRow)
    {
        List<ThumbnailJobSubscription>? toDispose = null;
        lock (_galleryCtsLock)
        {
            if (_prefetchSubscriptions.Count == 0)
            {
                return;
            }

            List<CardSubscriptionKey>? staleKeys = null;
            foreach (var kv in _prefetchSubscriptions)
            {
                bool inRange = prefetchEndRow >= prefetchStartRow
                    && kv.Key.RowIndex >= prefetchStartRow
                    && kv.Key.RowIndex <= prefetchEndRow;
                if (!inRange)
                {
                    staleKeys ??= new List<CardSubscriptionKey>();
                    staleKeys.Add(kv.Key);
                }
            }

            if (staleKeys != null)
            {
                for (int i = 0; i < staleKeys.Count; i++)
                {
                    if (_prefetchSubscriptions.Remove(staleKeys[i], out var sub))
                    {
                        toDispose ??= new List<ThumbnailJobSubscription>();
                        toDispose.Add(sub);
                    }
                }
            }
        }

        if (toDispose != null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
        }
    }

    private void OnAdaptiveMemoryPressureLevelChanged(object? sender, MemoryPressureChangedEventArgs e)
    {
        if (!IsDisposed)
        {
            _galleryScheduler.ApplyAdaptiveDirectives(e.Directives);
        }
    }

    private void OnGalleryScrollSettled(GalleryScrollTelemetry telemetry)
    {
        if (IsDisposed || _host.IsClosingOrClosed())
        {
            return;
        }

        _uiDispatcher.Post(() =>
        {
            if (!IsGalleryActivelyVisible || _galleryRowList == null)
            {
                return;
            }

            HydrateMaterializedGalleryCards();
            if (!telemetry.IsFastFlinging
                && telemetry.PrefetchStartRow >= 0
                && telemetry.PrefetchEndRow >= telemetry.PrefetchStartRow)
            {
                EnqueueDirectionalPrefetchRows(telemetry.PrefetchStartRow, telemetry.PrefetchEndRow);
            }
        }, UiDispatchPriority.Normal);
    }

    private void PostRehydrateMaterializedCards()
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        _uiDispatcher.Post(() =>
        {
            if (IsGalleryActivelyVisible)
            {
                HydrateMaterializedGalleryCards();
            }
        }, UiDispatchPriority.Background);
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
        int targetSideBucket = ComputeCurrentTargetSideBucket();
        lock (_gallerySettingsLock)
        {
            _currentTargetSideBucket = targetSideBucket;
        }

        long thumbnailBudgetBytes = _host.GetMemoryBudgetTracker?.Invoke()?.Policy.GetCategoryBudgetBytes(MemoryBudgetCategory.Thumbnails) ?? 0L;

        _galleryRowList.ConfigureCacheCapacity(Math.Max(16, visibleRows * 3));
        _galleryThumbnailCache.SetCapacity(AssetGalleryThumbnailCache.ComputeAdaptiveCapacity(visibleRows, columns, thumbnailBudgetBytes, targetSideBucket));
        _multiLevelStore.UpdateAdaptiveBudgetFromViewport(visibleRows, columns, targetSideBucket, thumbnailBudgetBytes);

        bool layoutChanged = _galleryRowList.ColumnsPerRow != columns
            || Math.Abs(_galleryRowList.CardWidth - cardWidth) >= 0.5
            || Math.Abs(_galleryRowList.ThumbHeight - thumbHeight) >= 0.5;
        if (layoutChanged)
        {
            lock (_galleryCtsLock)
            {
                _activeGalleryRows.Clear();
                _cancelledVisibleCardKeys.Clear();
            }
        }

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

    public void HandleGalleryScrollChanged(
        int firstVisibleRow,
        int lastVisibleRow,
        double verticalOffset,
        double viewportHeight,
        double rowHeight)
    {
        if (!IsGalleryActivelyVisible || _galleryRowList == null)
        {
            return;
        }

        int totalRows = _galleryRowList.Count;
        if (totalRows <= 0)
        {
            PrunePrefetchSubscriptions(0, -1);
            return;
        }

        var telemetry = _galleryScheduler.ReportScroll(
            firstVisibleRow,
            lastVisibleRow,
            verticalOffset,
            viewportHeight,
            rowHeight,
            Stopwatch.GetTimestamp(),
            totalRows);

        _galleryScheduler.UpdateActiveWindows(
            telemetry.FirstVisibleRow,
            telemetry.LastVisibleRow,
            telemetry.PrefetchStartRow,
            telemetry.PrefetchEndRow);

        PrunePrefetchSubscriptions(telemetry.PrefetchStartRow, telemetry.PrefetchEndRow);

        if (!telemetry.IsFastFlinging)
        {
            RehydrateCancelledOrMissingVisibleRows(telemetry.FirstVisibleRow, telemetry.LastVisibleRow);

            if (telemetry.PrefetchStartRow >= 0
                && telemetry.PrefetchEndRow >= telemetry.PrefetchStartRow)
            {
                EnqueueDirectionalPrefetchRows(telemetry.PrefetchStartRow, telemetry.PrefetchEndRow);
            }
        }
    }

    private void RehydrateCancelledOrMissingVisibleRows(int firstVisibleRow, int lastVisibleRow)
    {
        if (!IsGalleryActivelyVisible || lastVisibleRow < firstVisibleRow)
        {
            return;
        }

        List<(AssetGalleryCardViewModel Card, int RowIndex)>? toRehydrate = null;
        lock (_galleryCtsLock)
        {
            if (_activeGalleryRows.Count == 0)
            {
                return;
            }

            foreach (var kv in _activeGalleryRows)
            {
                int rowIndex = kv.Key;
                if (rowIndex < firstVisibleRow || rowIndex > lastVisibleRow)
                {
                    continue;
                }

                var cards = kv.Value.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    var card = cards[i];
                    if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
                    {
                        continue;
                    }

                    bool wasCancelled = _cancelledVisibleCardKeys.Contains(card.UniqueKey);
                    bool missingUnstarted = card.DecodedBitmap == null
                        && !card.IsHydrated
                        && !_rowSubscriptions.ContainsKey(new CardSubscriptionKey(rowIndex, card.UniqueKey));
                    if (!wasCancelled && !missingUnstarted)
                    {
                        continue;
                    }

                    _cancelledVisibleCardKeys.Remove(card.UniqueKey);
                    toRehydrate ??= new List<(AssetGalleryCardViewModel, int)>();
                    toRehydrate.Add((card, rowIndex));
                }
            }
        }

        if (toRehydrate == null)
        {
            return;
        }

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        EnsureGalleryCacheBoundToSession(capturedToken);
        int targetSideBucket = ComputeCurrentTargetSideBucket();
        lock (_gallerySettingsLock)
        {
            _currentTargetSideBucket = targetSideBucket;
        }

        for (int i = 0; i < toRehydrate.Count; i++)
        {
            var (card, rowIndex) = toRehydrate[i];
            var key = BuildThumbnailCacheKey(card, capturedToken, targetSideBucket);
            if (card.DecodedBitmap != null && card.ResidencyKey.HasValue && card.ResidencyKey.Value.Equals(key))
            {
                continue;
            }

            HydrateOrQueueGalleryCard(card, rowIndex, capturedToken, key);
        }
    }

    private void EnqueueDirectionalPrefetchRows(int prefetchStartRow, int prefetchEndRow)
    {
        var rowList = _galleryRowList;
        if (!IsGalleryActivelyVisible || rowList == null)
        {
            return;
        }

        int totalRows = rowList.Count;
        if (totalRows <= 0 || prefetchEndRow < prefetchStartRow)
        {
            return;
        }

        int clampedStart = Math.Clamp(prefetchStartRow, 0, totalRows - 1);
        int clampedEnd = Math.Clamp(prefetchEndRow, clampedStart, totalRows - 1);
        int cols = Math.Max(1, rowList.ColumnsPerRow);
        var visibleItems = _host.GetAssetListViewModel().VisibleItems;
        int totalItems = visibleItems.Count;
        if (totalItems <= 0)
        {
            return;
        }

        int startItem = clampedStart * cols;
        if (startItem >= totalItems)
        {
            return;
        }

        int prefetchItemCount = Math.Min(totalItems - startItem, (clampedEnd - clampedStart + 1) * cols);
        visibleItems.PrefetchRange(startItem, prefetchItemCount);

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        EnsureGalleryCacheBoundToSession(capturedToken);
        if (!TryBeginGalleryDecode(out var generation, out _))
        {
            return;
        }

        int endItemExclusive = startItem + prefetchItemCount;
        for (int i = startItem; i < endItemExclusive; i++)
        {
            var item = visibleItems[i];
            if (item == null || !AssetGalleryThumbnailCache.SupportsVisualThumbnail(item.Type))
            {
                continue;
            }

            string uniqueKey = BuildGalleryItemKey(item);
            var key = BuildThumbnailCacheKey(item, uniqueKey, capturedToken);
            if (_multiLevelStore.ResidencyPool.TryPeek(key, out var existingBitmap) && existingBitmap != null)
            {
                continue;
            }

            int rowIndex = i / cols;
            var sub = _galleryScheduler.Enqueue(
                key,
                rowIndex,
                ThumbnailWorkPriority.Prefetch,
                ct => ExecuteThumbnailDecodeWorkAsync(item, key, capturedToken, generation, ct, ThumbnailWorkPriority.Prefetch),
                onCompleted: null,
                onFailed: null,
                onCancelled: null,
                subscriberId: $"prefetch:{rowIndex}:{uniqueKey}",
                estimatedBytes: EstimateCardDecodeBytes(key));
            TrackPrefetchSubscription(new CardSubscriptionKey(rowIndex, uniqueKey), sub);
        }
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
        int targetSideBucket = ComputeCurrentTargetSideBucket();
        lock (_gallerySettingsLock)
        {
            _currentTargetSideBucket = targetSideBucket;
        }

        lock (_galleryCtsLock)
        {
            _activeGalleryRows[row.RowIndex] = row;
            for (int i = 0; i < row.Cards.Count; i++)
            {
                _cancelledVisibleCardKeys.Remove(row.Cards[i].UniqueKey);
            }
        }

        for (int i = 0; i < row.Cards.Count; i++)
        {
            var card = row.Cards[i];
            if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
            {
                continue;
            }

            var key = BuildThumbnailCacheKey(card, capturedToken, targetSideBucket);
            if (card.DecodedBitmap != null && card.ResidencyKey.HasValue && card.ResidencyKey.Value.Equals(key))
            {
                continue;
            }

            HydrateOrQueueGalleryCard(card, row.RowIndex, capturedToken, key);
        }
    }

    public void HandleGalleryRowCleared(AssetGalleryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        List<ThumbnailJobSubscription>? toDispose = null;
        lock (_galleryCtsLock)
        {
            _activeGalleryRows.Remove(row.RowIndex);
            if (_rowSubscriptions.Count > 0)
            {
                for (int i = 0; i < row.Cards.Count; i++)
                {
                    var card = row.Cards[i];
                    var subKey = new CardSubscriptionKey(row.RowIndex, card.UniqueKey);
                    if (_rowSubscriptions.Remove(subKey, out var sub))
                    {
                        toDispose ??= new List<ThumbnailJobSubscription>(row.Cards.Count);
                        toDispose.Add(sub);
                    }

                    var unwindowedKey = new CardSubscriptionKey(-1, card.UniqueKey);
                    if (_rowSubscriptions.Remove(unwindowedKey, out var unwindowedSub))
                    {
                        toDispose ??= new List<ThumbnailJobSubscription>(row.Cards.Count);
                        toDispose.Add(unwindowedSub);
                    }
                }
            }
        }

        if (toDispose != null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
        }

        lock (_galleryCtsLock)
        {
            for (int i = 0; i < row.Cards.Count; i++)
            {
                _cancelledVisibleCardKeys.Remove(row.Cards[i].UniqueKey);
            }
        }

        for (int i = 0; i < row.Cards.Count; i++)
        {
            row.Cards[i].ReleaseDecodedBitmap();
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
        int targetSideBucket = ComputeCurrentTargetSideBucket();
        lock (_gallerySettingsLock)
        {
            _currentTargetSideBucket = targetSideBucket;
        }

        _galleryRowList.ForEachMaterializedCard(card =>
        {
            if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
            {
                return;
            }

            var key = BuildThumbnailCacheKey(card, capturedToken, targetSideBucket);
            if (card.DecodedBitmap != null && card.ResidencyKey.HasValue && card.ResidencyKey.Value.Equals(key))
            {
                return;
            }

            HydrateOrQueueGalleryCard(card, rowIndex: -1, capturedToken, key);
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
                PostRehydrateMaterializedCards();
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
        var projectFolder = _host.GetProjectCacheFolderPath?.Invoke();
        if (!string.IsNullOrWhiteSpace(projectFolder))
        {
            AttachPersistentThumbnailCache(projectFolder);
        }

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
            _multiLevelStore.ClearCaches(clearDisk: false, resetRevisionsAndDependencies: false);
            _sourceFileFingerprints.Clear();
        }
    }

    private int ComputeCurrentTargetSideBucket()
    {
        var assetList = _host.GetAssetListViewModel();
        double renderScaling = _host.GetGalleryRenderScaling?.Invoke() ?? 1.0;
        if (!double.IsFinite(renderScaling) || renderScaling <= 0.0)
        {
            renderScaling = 1.0;
        }

        double maxLogicalSide = Math.Max(assetList.GalleryCardWidth, assetList.GalleryThumbHeight);
        int desiredPixelSide = (int)Math.Round(Math.Max(1.0, maxLogicalSide * renderScaling));
        return ThumbnailDisplaySettings.BucketSide(desiredPixelSide);
    }

    private ThumbnailCacheKey BuildThumbnailCacheKey(
        AssetGalleryCardViewModel card,
        ExecutionContextToken capturedToken,
        int? targetSideBucketOverride = null)
        => BuildThumbnailCacheKey(card.Item, card.UniqueKey, capturedToken, targetSideBucketOverride);

    private ThumbnailCacheKey BuildThumbnailCacheKey(
        AssetItem item,
        string uniqueKey,
        ExecutionContextToken capturedToken,
        int? targetSideBucketOverride = null)
    {
        string projectKey;
        lock (_gallerySessionLock)
        {
            projectKey = !string.IsNullOrEmpty(_currentProjectKey)
                ? _currentProjectKey
                : (capturedToken.SessionId ?? string.Empty);
        }

        string sourceFileKey = GetSourceFileKey(item);
        string sourceFingerprint = BuildSourceFingerprint(item, sourceFileKey);
        long revision = _multiLevelStore.GetAssetRevision(uniqueKey);

        int sideBucket;
        ThumbnailFitMode fitMode;
        ThumbnailColorFlags colorFlags;
        ThumbnailTransformFlags transformFlags;
        lock (_gallerySettingsLock)
        {
            sideBucket = targetSideBucketOverride ?? _currentTargetSideBucket;
            fitMode = _thumbnailFitMode;
            colorFlags = _thumbnailColorFlags;
            transformFlags = _thumbnailTransformOverride
                ?? (item.Type == ClassIDType.Sprite
                    ? ThumbnailTransformFlags.DefaultSprite
                    : ThumbnailTransformFlags.DefaultTexture);
        }

        return new ThumbnailCacheKey(
            projectKey,
            sourceFileKey,
            sourceFingerprint,
            uniqueKey,
            revision,
            sideBucket,
            fitMode,
            ThumbnailDecoderVersions.ForClassId(item.Type),
            transformFlags,
            colorFlags);
    }

    private static string GetSourceFileKey(AssetItem item)
    {
        if (item.SourceFile != null)
        {
            if (!string.IsNullOrEmpty(item.SourceFile.originalPath))
            {
                return item.SourceFile.originalPath;
            }

            if (!string.IsNullOrEmpty(item.SourceFile.fullName))
            {
                return item.SourceFile.fullName;
            }

            if (!string.IsNullOrEmpty(item.SourceFile.fileName))
            {
                return item.SourceFile.fileName;
            }
        }

        if (item.Handle != null)
        {
            if (!string.IsNullOrEmpty(item.Handle.OriginalPath))
            {
                return item.Handle.OriginalPath;
            }

            if (!string.IsNullOrEmpty(item.Handle.SerializedFileName))
            {
                return item.Handle.SerializedFileName;
            }
        }

        return string.Empty;
    }

    private string BuildSourceFingerprint(AssetItem item, string sourceFileKey)
    {
        if (!string.IsNullOrEmpty(sourceFileKey) && _sourceFileFingerprints.TryGetValue(sourceFileKey, out var cached))
        {
            return cached;
        }

        string fingerprint;
        if (item.SourceFile is { } sf)
        {
            fingerprint = BuildSourceFingerprintForSerializedFile(sf, item.Handle?.Origin.SourceHash);
        }
        else if (item.Handle is { } handle)
        {
            fingerprint = $"{handle.Origin.SourceHash}:{handle.UnityVersion}";
        }
        else
        {
            fingerprint = string.Empty;
        }

        if (!string.IsNullOrEmpty(sourceFileKey) && !string.IsNullOrEmpty(fingerprint))
        {
            _sourceFileFingerprints.TryAdd(sourceFileKey, fingerprint);
        }

        return fingerprint;
    }

    private string BuildSourceFingerprintForSerializedFile(SerializedFile? sf)
        => BuildSourceFingerprintForSerializedFile(sf, handleSourceHash: null);

    private string BuildSourceFingerprintForSerializedFile(SerializedFile? sf, string? handleSourceHash)
    {
        if (sf == null)
        {
            return string.Empty;
        }

        string sourceFileKey = !string.IsNullOrEmpty(sf.originalPath)
            ? sf.originalPath
            : (!string.IsNullOrEmpty(sf.fullName) ? sf.fullName : (sf.fileName ?? string.Empty));
        if (!string.IsNullOrEmpty(sourceFileKey) && _sourceFileFingerprints.TryGetValue(sourceFileKey, out var cached))
        {
            return cached;
        }

        long fileSize = sf.header?.m_FileSize ?? 0L;
        long dataOffset = sf.header?.m_DataOffset ?? 0L;
        string sourcePath = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : sf.fullName;
        string sourceHash = !string.IsNullOrEmpty(handleSourceHash)
            ? handleSourceHash
            : AssetHandle.BuildSourceHash(sf.fileName ?? string.Empty, sourcePath);
        string fingerprint = string.Create(
            CultureInfo.InvariantCulture,
            $"{fileSize}:{dataOffset}:{sf.unityVersion}:{sourceHash}");

        if (!string.IsNullOrEmpty(sourceFileKey))
        {
            _sourceFileFingerprints.TryAdd(sourceFileKey, fingerprint);
        }

        return fingerprint;
    }

    private HashSet<string> CollectAffectedAssetsForRehydration(string rootUniqueId)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal) { rootUniqueId };
        var queue = new Queue<string>();
        queue.Enqueue(rootUniqueId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var dependents = _multiLevelStore.GetDependentAssets(current);
            foreach (var dependent in dependents)
            {
                if (affected.Add(dependent))
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        return affected;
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
        int rowIndex,
        ExecutionContextToken capturedToken,
        ThumbnailCacheKey key)
    {
        if (!IsGalleryActivelyVisible || !AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
        {
            return;
        }

        if (_multiLevelStore.TryGetMetadata(key, out var l1Meta) && l1Meta != null)
        {
            card.ApplyMetadata(l1Meta);
        }

        var residentLease = _multiLevelStore.TryAcquireResidentLease(key);
        if (residentLease?.Bitmap != null)
        {
            lock (_galleryCtsLock)
            {
                _cancelledVisibleCardKeys.Remove(card.UniqueKey);
            }

            card.ApplyResidentBitmap(
                residentLease.Bitmap,
                l1Meta?.Subtitle,
                l1Meta?.SwatchHex,
                residentLease);
            return;
        }
        residentLease?.Dispose();

        if (!TryBeginGalleryDecode(out var generation, out _))
        {
            return;
        }

        var assetItem = card.Item;
        var cardUniqueKey = card.UniqueKey;
        var sub = _galleryScheduler.Enqueue(
            key,
            rowIndex,
            ThumbnailWorkPriority.Visible,
            ct => ExecuteThumbnailDecodeWorkAsync(assetItem, key, capturedToken, generation, ct, ThumbnailWorkPriority.Visible),
            onCompleted: raw => OnVisibleThumbnailDecodeCompleted(card, raw, capturedToken, generation),
            onFailed: ex => Logger.Warning($"Gallery thumbnail decode failed for '{key.AssetUniqueId}': {ex.Message}"),
            onCancelled: () =>
            {
                if (!IsDisposed)
                {
                    lock (_galleryCtsLock)
                    {
                        if (rowIndex < 0 || _activeGalleryRows.ContainsKey(rowIndex))
                        {
                            _cancelledVisibleCardKeys.Add(cardUniqueKey);
                        }
                    }
                }
            },
            subscriberId: cardUniqueKey,
            estimatedBytes: EstimateCardDecodeBytes(key));

        TrackRowSubscription(new CardSubscriptionKey(rowIndex, cardUniqueKey), sub);
    }

    private async Task<object?> ExecuteThumbnailDecodeWorkAsync(
        AssetItem assetItem,
        ThumbnailCacheKey key,
        ExecutionContextToken capturedToken,
        long generation,
        CancellationToken ct,
        ThumbnailWorkPriority priority = ThumbnailWorkPriority.Visible)
    {
        var acquired = false;
        ConcurrencyLease? budgetCpuLease = null;
        Interlocked.Increment(ref _activeGalleryDecodeCount);
        try
        {
            if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
            {
                return null;
            }

            if (_multiLevelStore.ResidencyPool.TryPeek(key, out var peekedBitmap) && peekedBitmap != null)
            {
                _multiLevelStore.TryGetMetadata(key, out var meta);
                return new CoalescedThumbnailResult(
                    key,
                    meta,
                    HasBitmap: true,
                    ApplyMetadataOnly: false,
                    CompressedPngBytes: null,
                    EstimatedResidentBytes: EstimateResidentBytes(meta, key));
            }

            if (_multiLevelStore.TryGetCompressed(key, out var l3Meta, out var l3Bytes) && l3Bytes is { Length: > 0 })
            {
                var l3Bitmap = _host.DecodeThumbnailBitmap?.Invoke(l3Bytes);
                if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
                {
                    DisposeDecodedBitmapQuietly(l3Bitmap);
                    return null;
                }

                long l3ResidentBytes = EstimateResidentBytes(l3Meta, key);
                if (l3Bitmap != null)
                {
                    using var tempLease = _multiLevelStore.StoreAndAcquireResidentLease(key, l3Bitmap, l3ResidentBytes);
                }

                return new CoalescedThumbnailResult(
                    key,
                    l3Meta,
                    HasBitmap: l3Bitmap != null,
                    ApplyMetadataOnly: l3Bitmap == null && IsEmptyMetadata(l3Meta),
                    CompressedPngBytes: l3Bytes,
                    EstimatedResidentBytes: l3ResidentBytes);
            }

            var diskRecord = await _multiLevelStore.TryReadDiskAsync(key, ct).ConfigureAwait(false);
            if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
            {
                return null;
            }

            if (diskRecord != null && diskRecord.CompressedBytes is { Length: > 0 })
            {
                var l2Bitmap = _host.DecodeThumbnailBitmap?.Invoke(diskRecord.CompressedBytes);
                if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
                {
                    DisposeDecodedBitmapQuietly(l2Bitmap);
                    return null;
                }

                long l2ResidentBytes = EstimateResidentBytes(diskRecord.Metadata, key);
                if (l2Bitmap != null)
                {
                    using var tempLease = _multiLevelStore.StoreAndAcquireResidentLease(key, l2Bitmap, l2ResidentBytes);
                }

                return new CoalescedThumbnailResult(
                    key,
                    diskRecord.Metadata,
                    HasBitmap: l2Bitmap != null,
                    ApplyMetadataOnly: l2Bitmap == null && IsEmptyMetadata(diskRecord.Metadata),
                    CompressedPngBytes: diskRecord.CompressedBytes,
                    EstimatedResidentBytes: l2ResidentBytes);
            }

            var budgetTracker = _host.GetMemoryBudgetTracker?.Invoke();
            if (budgetTracker != null)
            {
                var budgetPriority = priority == ThumbnailWorkPriority.Visible
                    ? WorkPriority.Interactive
                    : WorkPriority.Batch;
                budgetCpuLease = await budgetTracker.AcquireCpuSlotAsync(budgetPriority, ct).ConfigureAwait(false);
            }
            else
            {
                await _galleryDecodeSemaphore.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
            }

            if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
            {
                return null;
            }

            var obj = ResolveAssetObjectForDecode(assetItem);
            if (obj == null || IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
            {
                return null;
            }

            var payload = AssetGalleryThumbnailCache.DecodeThumbnailPayload(
                obj,
                key,
                _multiLevelStore,
                ct,
                BuildSourceFingerprintForSerializedFile);
            if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
            {
                return null;
            }

            object? liveBitmap = null;
            byte[]? encodedPngBytes = payload.CompressedPngBytes;
            if (payload.BgraPixels is { Length: > 0 } && payload.Width > 0 && payload.Height > 0)
            {
                if (_host.CreateBitmapFromBgra != null)
                {
                    liveBitmap = _host.CreateBitmapFromBgra(payload.BgraPixels, payload.Width, payload.Height);
                }
                else if (_host.DecodeThumbnailBitmap != null)
                {
                    encodedPngBytes ??= AssetGalleryThumbnailCache.EncodeBgraToFastPng(payload.BgraPixels, payload.Width, payload.Height);
                    if (encodedPngBytes is { Length: > 0 })
                    {
                        liveBitmap = _host.DecodeThumbnailBitmap(encodedPngBytes);
                    }
                }
            }
            else if (encodedPngBytes is { Length: > 0 } && _host.DecodeThumbnailBitmap != null)
            {
                liveBitmap = _host.DecodeThumbnailBitmap(encodedPngBytes);
            }

            if (IsDisposed || ct.IsCancellationRequested || !IsGalleryDecodeCurrent(capturedToken, generation, ct))
            {
                DisposeDecodedBitmapQuietly(liveBitmap);
                return null;
            }

            long residentBytes = payload.Width > 0 && payload.Height > 0
                ? ThumbnailResidencyPool.EstimateResidentBytes(payload.Width, payload.Height)
                : EstimateResidentBytes(payload.Metadata, key);
            if (liveBitmap != null)
            {
                using var tempLease = _multiLevelStore.StoreAndAcquireResidentLease(key, liveBitmap, residentBytes);
            }

            if (encodedPngBytes is { Length: > 0 })
            {
                _multiLevelStore.PutDecodedPayload(key, payload, encodedPngBytes, writeToDisk: true);
            }
            else if (payload.BgraPixels is { Length: > 0 } && payload.Width > 0 && payload.Height > 0 && !ct.IsCancellationRequested)
            {
                encodedPngBytes = AssetGalleryThumbnailCache.EncodeBgraToFastPng(payload.BgraPixels, payload.Width, payload.Height);
                _multiLevelStore.PutDecodedPayload(key, payload, encodedPngBytes, writeToDisk: true);
            }
            else
            {
                _multiLevelStore.PutMetadata(key, payload.Metadata);
            }

            var updatedDirectives = _host.EvaluateAdaptiveMemoryPressure?.Invoke();
            if (updatedDirectives != null && !IsDisposed)
            {
                _galleryScheduler.ApplyAdaptiveDirectives(updatedDirectives);
            }

            return new CoalescedThumbnailResult(
                key,
                payload.Metadata,
                HasBitmap: liveBitmap != null,
                ApplyMetadataOnly: liveBitmap == null && IsEmptyMetadata(payload.Metadata),
                CompressedPngBytes: encodedPngBytes,
                EstimatedResidentBytes: residentBytes);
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
        }
    }

    private void OnVisibleThumbnailDecodeCompleted(
        AssetGalleryCardViewModel card,
        object? rawResult,
        ExecutionContextToken capturedToken,
        long generation)
    {
        if (rawResult is not CoalescedThumbnailResult result
            || IsDisposed
            || !IsGalleryDecodeCurrent(capturedToken, generation, CancellationToken.None))
        {
            return;
        }

        if (result.Key.AssetRevision < _multiLevelStore.GetAssetRevision(card.UniqueKey))
        {
            return;
        }

        ThumbnailBitmapLease? residentLease = null;
        if (result.HasBitmap)
        {
            residentLease = _multiLevelStore.TryAcquireResidentLease(result.Key);
            if (residentLease?.Bitmap == null)
            {
                residentLease?.Dispose();
                residentLease = null;

                byte[]? fallbackPng = null;
                if (_multiLevelStore.TryGetCompressed(result.Key, out _, out var cachedPng) && cachedPng is { Length: > 0 })
                {
                    fallbackPng = cachedPng;
                }
                else if (result.CompressedPngBytes is { Length: > 0 })
                {
                    fallbackPng = result.CompressedPngBytes;
                }

                if (fallbackPng is { Length: > 0 } && _host.DecodeThumbnailBitmap != null)
                {
                    var redecoded = _host.DecodeThumbnailBitmap(fallbackPng);
                    if (redecoded != null)
                    {
                        if (IsDisposed
                            || !IsGalleryDecodeCurrent(capturedToken, generation, CancellationToken.None)
                            || result.Key.AssetRevision < _multiLevelStore.GetAssetRevision(card.UniqueKey))
                        {
                            DisposeDecodedBitmapQuietly(redecoded);
                            return;
                        }

                        residentLease = _multiLevelStore.StoreAndAcquireResidentLease(
                            result.Key,
                            redecoded,
                            result.EstimatedResidentBytes);
                        if (residentLease?.Bitmap == null)
                        {
                            residentLease?.Dispose();
                            residentLease = null;
                        }
                    }
                }
            }
        }

        lock (_galleryCtsLock)
        {
            _cancelledVisibleCardKeys.Remove(card.UniqueKey);
        }

        bool applyMetadataOnly = residentLease?.Bitmap == null && (result.ApplyMetadataOnly || IsEmptyMetadata(result.Metadata));
        _pendingGalleryCommits.Enqueue(new PendingGalleryCommit(
            card,
            result.Key,
            result.Metadata,
            residentLease,
            capturedToken,
            generation,
            applyMetadataOnly));
        ScheduleGalleryCommitFlush();
    }

    private AssetStudio.Object? ResolveAssetObjectForDecode(AssetItem assetItem)
    {
        if (assetItem.Handle != null)
        {
            if (assetItem.Handle.RealObject != null)
            {
                return assetItem.Handle.RealObject;
            }

            if (assetItem.Handle.SourceFile != null)
            {
                return _host.GetAssetsManager().ResolveHandle(assetItem.Handle);
            }
        }

        return assetItem.Asset;
    }

    private static long EstimateCardDecodeBytes(ThumbnailCacheKey key)
        => ThumbnailResidencyPool.EstimateResidentBytes(key.TargetSideBucket, key.TargetSideBucket);

    private static long EstimateResidentBytes(ThumbnailMetadataEntry? metadata, ThumbnailCacheKey key)
    {
        if (metadata != null && metadata.DecodedWidth > 0 && metadata.DecodedHeight > 0)
        {
            return ThumbnailResidencyPool.EstimateResidentBytes(metadata.DecodedWidth, metadata.DecodedHeight);
        }

        return EstimateCardDecodeBytes(key);
    }

    private static bool IsEmptyMetadata(ThumbnailMetadataEntry? metadata)
        => metadata == null
            || (string.IsNullOrWhiteSpace(metadata.SwatchHex) && string.IsNullOrWhiteSpace(metadata.Subtitle));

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
        var startTicks = Stopwatch.GetTimestamp();
        var ticksPerMs = Stopwatch.Frequency / 1000.0;

        try
        {
            while (_pendingGalleryCommits.TryDequeue(out var commit))
            {
                if (IsDisposed
                    || !IsGalleryDecodeCurrent(commit.CapturedToken, commit.Generation, CancellationToken.None)
                    || commit.ResidencyKey.AssetRevision < _multiLevelStore.GetAssetRevision(commit.Card.UniqueKey))
                {
                    ReleasePendingCommitBitmap(commit);
                    continue;
                }

                if (commit.Lease?.Bitmap != null)
                {
                    commit.Card.ApplyResidentBitmap(
                        commit.Lease.Bitmap,
                        commit.Metadata?.Subtitle,
                        commit.Metadata?.SwatchHex,
                        commit.Lease);
                }
                else
                {
                    ReleasePendingCommitBitmap(commit);
                    if (commit.Metadata != null && !commit.ApplyMetadataOnly)
                    {
                        commit.Card.ApplyMetadata(commit.Metadata);
                    }

                    commit.Card.MarkHydrated();
                }

                if ((Stopwatch.GetTimestamp() - startTicks) / ticksPerMs >= GalleryCommitFrameBudgetMilliseconds)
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
