#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class PreviewSessionViewModel
{
    private const int SyncReferenceFilterThreshold = 500;
    private const int MediumReferenceFilterThreshold = 10_000;
    private const int SmallReferenceFilterDebounceMs = 80;
    private const int MediumReferenceFilterDebounceMs = 150;
    private const int LargeReferenceFilterDebounceMs = 250;

    private readonly AsyncPreviewRequestCoordinator _referencePageCoordinator = new();
    private readonly AsyncPreviewRequestCoordinator _fallbackReferenceFilterCoordinator = new();
    private AssetReferenceBrowser? _referenceBrowser;
    private AssetReferencePages? _referencePages;
    private int? _pendingIncomingOffset;
    private int? _pendingOutgoingOffset;
    private AsyncRelayCommand? _previousIncomingPageCommand;
    private AsyncRelayCommand? _nextIncomingPageCommand;
    private AsyncRelayCommand? _previousOutgoingPageCommand;
    private AsyncRelayCommand? _nextOutgoingPageCommand;

    public bool HasIncomingPages => _referencePages?.Incoming.MatchCount > AssetReferenceBrowser.PageSize;
    public bool HasOutgoingPages => _referencePages?.Outgoing.MatchCount > AssetReferenceBrowser.PageSize;
    public bool CanPreviousIncoming => CanMoveReferencePage(_referencePages?.Incoming, _pendingIncomingOffset, forward: false);
    public bool CanNextIncoming => CanMoveReferencePage(_referencePages?.Incoming, _pendingIncomingOffset, forward: true);
    public bool CanPreviousOutgoing => CanMoveReferencePage(_referencePages?.Outgoing, _pendingOutgoingOffset, forward: false);
    public bool CanNextOutgoing => CanMoveReferencePage(_referencePages?.Outgoing, _pendingOutgoingOffset, forward: true);

    public AsyncRelayCommand PreviousIncomingPageCommand => _previousIncomingPageCommand ??= new AsyncRelayCommand(
        () => MoveReferencePageAsync(AssetReferenceDirection.ReferencedBy, forward: false),
        () => CanPreviousIncoming);
    public AsyncRelayCommand NextIncomingPageCommand => _nextIncomingPageCommand ??= new AsyncRelayCommand(
        () => MoveReferencePageAsync(AssetReferenceDirection.ReferencedBy, forward: true),
        () => CanNextIncoming);
    public AsyncRelayCommand PreviousOutgoingPageCommand => _previousOutgoingPageCommand ??= new AsyncRelayCommand(
        () => MoveReferencePageAsync(AssetReferenceDirection.References, forward: false),
        () => CanPreviousOutgoing);
    public AsyncRelayCommand NextOutgoingPageCommand => _nextOutgoingPageCommand ??= new AsyncRelayCommand(
        () => MoveReferencePageAsync(AssetReferenceDirection.References, forward: true),
        () => CanNextOutgoing);

    private static int ComputeReferenceFilterDebounceMs(long totalReferenceCount)
    {
        if (totalReferenceCount <= SyncReferenceFilterThreshold)
        {
            return SmallReferenceFilterDebounceMs;
        }

        return totalReferenceCount <= MediumReferenceFilterThreshold
            ? MediumReferenceFilterDebounceMs
            : LargeReferenceFilterDebounceMs;
    }

    private bool CanMoveReferencePage(AssetReferencePage? page, int? pendingOffset, bool forward)
    {
        if (_referenceBrowser == null || page == null || page.MatchCount <= 0)
        {
            return false;
        }

        int currentOffset = pendingOffset ?? page.Offset;
        return forward
            ? currentOffset + AssetReferenceBrowser.PageSize < page.MatchCount
            : currentOffset > 0;
    }

    private void NotifyPageState()
    {
        OnPropertyChanged(nameof(HasIncomingPages));
        OnPropertyChanged(nameof(HasOutgoingPages));
        OnPropertyChanged(nameof(CanPreviousIncoming));
        OnPropertyChanged(nameof(CanNextIncoming));
        OnPropertyChanged(nameof(CanPreviousOutgoing));
        OnPropertyChanged(nameof(CanNextOutgoing));
        OnPropertyChanged(nameof(TotalReferencedByCount));
        OnPropertyChanged(nameof(TotalReferencesCount));
        _previousIncomingPageCommand?.NotifyCanExecuteChanged();
        _nextIncomingPageCommand?.NotifyCanExecuteChanged();
        _previousOutgoingPageCommand?.NotifyCanExecuteChanged();
        _nextOutgoingPageCommand?.NotifyCanExecuteChanged();
    }

    private void CloseReferenceBrowser()
    {
        CancelCoordinatorSafely(_referencePageCoordinator);
        _pendingIncomingOffset = null;
        _pendingOutgoingOffset = null;
        var hadState = _referenceBrowser != null || _referencePages != null;
        _referenceBrowser?.Dispose();
        _referenceBrowser = null;
        _referencePages = null;
        if (hadState)
            NotifyPageState();
    }

    // Called on the UI thread once the new graph and its first pages are ready.
    internal bool CompleteReferenceBrowserRequest(long requestId, AssetReferenceBrowser browser,
        AssetReferencePages pages, string initialFilter, ReferencesTypeFilter initialType)
    {
        if (!_referencesCoordinator.IsCurrent(requestId))
            return false;
        CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
        _referenceBrowser = browser;
        if (initialFilter != ReferencesFilterText || initialType != ActiveReferencesTypeFilter)
            AsyncTaskObserver.Observe(LoadReferencePagesAsync(0, 0), "load-reference-pages");
        else
            ShowReferencePages(pages);
        return true;
    }

    internal Task MoveReferencePageAsync(AssetReferenceDirection direction, bool forward)
    {
        var pages = _referencePages;
        if (pages == null || _referenceBrowser == null)
            return Task.CompletedTask;
        bool incoming = direction == AssetReferenceDirection.ReferencedBy;
        var page = incoming ? pages.Incoming : pages.Outgoing;
        int currentOffset = incoming
            ? (_pendingIncomingOffset ?? pages.Incoming.Offset)
            : (_pendingOutgoingOffset ?? pages.Outgoing.Offset);
        int maxOffset = page.MatchCount <= 0
            ? 0
            : ((page.MatchCount - 1) / AssetReferenceBrowser.PageSize) * AssetReferenceBrowser.PageSize;
        int targetOffset = Math.Clamp(
            currentOffset + (forward ? AssetReferenceBrowser.PageSize : -AssetReferenceBrowser.PageSize),
            0,
            maxOffset);
        if (targetOffset == currentOffset)
            return Task.CompletedTask;
        int incomingOffset = incoming ? targetOffset : (_pendingIncomingOffset ?? pages.Incoming.Offset);
        int outgoingOffset = incoming ? (_pendingOutgoingOffset ?? pages.Outgoing.Offset) : targetOffset;
        return LoadReferencePagesAsync(incomingOffset, outgoingOffset, debounce: false, trackPendingOffsets: true);
    }

    private async Task LoadReferencePagesAsync(
        int incomingOffset,
        int outgoingOffset,
        bool debounce = false,
        bool trackPendingOffsets = false)
    {
        var browser = _referenceBrowser;
        if (browser == null || IsDisposed) return;
        var token = TryBeginRequest(_referencePageCoordinator, out var pageId);
        if (pageId == 0) return;
        var requestId = _referencesCoordinator.CurrentRequestId;
        var filter = ReferencesFilterText;
        var type = ActiveReferencesTypeFilter;
        var delayMs = debounce
            ? ComputeReferenceFilterDebounceMs((long)TotalReferencedByCount + TotalReferencesCount)
            : 0;

        if (trackPendingOffsets)
        {
            _pendingIncomingOffset = incomingOffset;
            _pendingOutgoingOffset = outgoingOffset;
        }
        else
        {
            _pendingIncomingOffset = null;
            _pendingOutgoingOffset = null;
        }

        try
        {
            if (debounce)
            {
                await Task.Delay(delayMs, token);
                if (!IsCoordinatorCurrent(_referencePageCoordinator, pageId, token)
                    || !IsCoordinatorCurrent(_referencesCoordinator, requestId)
                    || !ReferenceEquals(browser, _referenceBrowser))
                    return;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencePageCoordinator, pageId, token)
                    || !IsCoordinatorCurrent(_referencesCoordinator, requestId)
                    || !ReferenceEquals(browser, _referenceBrowser))
                    return;
                IsReferencesLoading = true;
                SelectedReferenceItem = null;
                NotifyPageState();
            });

            var pages = await Task.Run(() => browser.ReadPages(
                incomingOffset,
                outgoingOffset,
                filter,
                type == ReferencesTypeFilter.All ? null : t => AssetVisualReferencesService.MatchesTypeFilter(t, type),
                token), token);

            DispatchIfAlive(() =>
            {
                if (IsCoordinatorCurrent(_referencePageCoordinator, pageId, token)
                    && IsCoordinatorCurrent(_referencesCoordinator, requestId)
                    && ReferenceEquals(browser, _referenceBrowser))
                    ShowReferencePages(pages);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCoordinatorCurrent(_referencePageCoordinator, pageId) && !token.IsCancellationRequested)
            {
                _pendingIncomingOffset = null;
                _pendingOutgoingOffset = null;
                FailReferencesRequest(requestId, ex.Message);
            }
            else
            {
                Logger.Warning($"Reference page load failed: {ex.Message}");
            }
        }
    }

    private void ScheduleFallbackReferencesFilter(bool debounce)
    {
        var incoming = _allReferencedBy;
        var outgoing = _allReferences;
        long totalCount = (long)incoming.Count + outgoing.Count;
        if (totalCount <= SyncReferenceFilterThreshold)
        {
            CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
            ApplyReferencesFilterCore();
            return;
        }

        var token = TryBeginRequest(_fallbackReferenceFilterCoordinator, out var filterId);
        if (filterId == 0)
        {
            return;
        }

        var requestId = _referencesCoordinator.CurrentRequestId;
        var filterText = _referencesFilterText;
        var typeFilter = _activeReferencesTypeFilter;
        var delayMs = debounce ? ComputeReferenceFilterDebounceMs(totalCount) : 0;

        AsyncTaskObserver.Observe(
            RunFallbackReferencesFilterAsync(
                filterId,
                requestId,
                incoming,
                outgoing,
                filterText,
                typeFilter,
                delayMs,
                token),
            "filter-fallback-references");
    }

    private async Task RunFallbackReferencesFilterAsync(
        long filterId,
        long requestId,
        IReadOnlyList<AssetReferenceItem> incoming,
        IReadOnlyList<AssetReferenceItem> outgoing,
        string filterText,
        ReferencesTypeFilter typeFilter,
        int delayMs,
        CancellationToken token)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, token);
                if (!IsFallbackFilterCurrent(filterId, requestId, incoming, outgoing, token))
                    return;
            }

            DispatchIfAlive(() =>
            {
                if (!IsFallbackFilterCurrent(filterId, requestId, incoming, outgoing, token))
                    return;
                IsReferencesLoading = true;
                SelectedReferenceItem = null;
            });

            var projection = await Task.Run(
                () => PreviewSessionFormattingService.BuildReferencesProjection(
                    incoming,
                    outgoing,
                    filterText,
                    typeFilter,
                    isLoading: false),
                token);

            DispatchIfAlive(() =>
            {
                if (!IsFallbackFilterCurrent(filterId, requestId, incoming, outgoing, token))
                    return;
                ApplyReferencesProjectionCore(projection);
                IsReferencesLoading = false;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsFallbackFilterCurrent(filterId, requestId, incoming, outgoing, default) && !token.IsCancellationRequested)
            {
                DispatchIfAlive(() =>
                {
                    if (IsFallbackFilterCurrent(filterId, requestId, incoming, outgoing, default))
                        IsReferencesLoading = false;
                });
            }

            Logger.Warning($"Fallback reference filter failed: {ex.Message}");
        }
    }

    private bool IsFallbackFilterCurrent(
        long filterId,
        long requestId,
        IReadOnlyList<AssetReferenceItem> incoming,
        IReadOnlyList<AssetReferenceItem> outgoing,
        CancellationToken token)
    {
        return _referenceBrowser == null
            && IsCoordinatorCurrent(_fallbackReferenceFilterCoordinator, filterId, token)
            && requestId == _referencesCoordinator.CurrentRequestId
            && ReferenceEquals(incoming, _allReferencedBy)
            && ReferenceEquals(outgoing, _allReferences);
    }

    private void ShowReferencePages(AssetReferencePages pages)
    {
        _pendingIncomingOffset = null;
        _pendingOutgoingOffset = null;
        _referencePages = pages;
        var incoming = pages.Incoming;
        var outgoing = pages.Outgoing;
        var projection = PreviewSessionFormattingService.BuildPagedReferencesProjection(pages);
        SelectedReferenceItem = null;
        FilteredReferencedByItems.ReplaceAll(incoming.Items);
        FilteredReferencesItems.ReplaceAll(outgoing.Items);
        HasReferencedByItems = incoming.Items.Count != 0;
        HasReferencesItems = outgoing.Items.Count != 0;
        HasNoReferences = projection.HasNoReferences;
        IsReferencesLoading = false;
        ReferencedBySectionHeader = projection.ReferencedByHeader;
        ReferencesSectionHeader = projection.ReferencesHeader;
        ReferencesHeaderSummary = projection.HeaderSummary;
        ApplyReferenceChipLabelsCore(projection.ChipLabels);
        NotifyPageState();
    }
}
