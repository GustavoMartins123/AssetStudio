#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class PreviewSessionViewModel
{
    private readonly AsyncPreviewRequestCoordinator _referencePageCoordinator = new();
    private AssetReferenceBrowser? _referenceBrowser;
    private AssetReferencePages? _referencePages;
    private AsyncRelayCommand? _previousIncomingPageCommand;
    private AsyncRelayCommand? _nextIncomingPageCommand;
    private AsyncRelayCommand? _previousOutgoingPageCommand;
    private AsyncRelayCommand? _nextOutgoingPageCommand;

    public bool HasIncomingPages => _referencePages?.Incoming.MatchCount > AssetReferenceBrowser.PageSize;
    public bool HasOutgoingPages => _referencePages?.Outgoing.MatchCount > AssetReferenceBrowser.PageSize;
    public bool CanPreviousIncoming => !IsReferencesLoading && _referencePages?.Incoming.HasPrevious == true;
    public bool CanNextIncoming => !IsReferencesLoading && _referencePages?.Incoming.HasNext == true;
    public bool CanPreviousOutgoing => !IsReferencesLoading && _referencePages?.Outgoing.HasPrevious == true;
    public bool CanNextOutgoing => !IsReferencesLoading && _referencePages?.Outgoing.HasNext == true;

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
        _referencePageCoordinator.CancelCurrent();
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
        _referenceBrowser = browser;
        if (initialFilter != ReferencesFilterText || initialType != ActiveReferencesTypeFilter)
            _ = LoadReferencePagesAsync(0, 0);
        else
            ShowReferencePages(pages);
        return true;
    }

    internal Task MoveReferencePageAsync(AssetReferenceDirection direction, bool forward)
    {
        var pages = _referencePages;
        if (pages == null || IsReferencesLoading)
            return Task.CompletedTask;
        bool incoming = direction == AssetReferenceDirection.ReferencedBy;
        var page = incoming ? pages.Incoming : pages.Outgoing;
        if (!(forward ? page.HasNext : page.HasPrevious))
            return Task.CompletedTask;
        int offset = page.Offset + (forward ? AssetReferenceBrowser.PageSize : -AssetReferenceBrowser.PageSize);
        return LoadReferencePagesAsync(incoming ? offset : pages.Incoming.Offset, incoming ? pages.Outgoing.Offset : offset);
    }

    private async Task LoadReferencePagesAsync(int incomingOffset, int outgoingOffset, bool debounce = false)
    {
        var browser = _referenceBrowser;
        if (browser == null) return;
        var token = _referencePageCoordinator.BeginNewRequest(out var pageId);
        var requestId = _referencesCoordinator.CurrentRequestId;
        var filter = ReferencesFilterText;
        var type = ActiveReferencesTypeFilter;
        IsReferencesLoading = true;
        SelectedReferenceItem = null;
        NotifyPageState();
        try
        {
            if (debounce) await Task.Delay(150, token);
            var pages = await Task.Run(() => browser.ReadPages(incomingOffset, outgoingOffset, filter,
                type == ReferencesTypeFilter.All ? null : t => AssetVisualReferencesService.MatchesTypeFilter(t, type), token), token);
            _dispatchToUi(() =>
            {
                if (_referencePageCoordinator.IsCurrent(pageId) && _referencesCoordinator.IsCurrent(requestId)
                    && ReferenceEquals(browser, _referenceBrowser))
                    ShowReferencePages(pages);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_referencePageCoordinator.IsCurrent(pageId) && !token.IsCancellationRequested)
                FailReferencesRequest(requestId, ex.Message);
        }
    }

    private void ShowReferencePages(AssetReferencePages pages)
    {
        _referencePages = pages;
        var incoming = pages.Incoming;
        var outgoing = pages.Outgoing;
        SelectedReferenceItem = null;
        FilteredReferencedByItems.ReplaceAll(incoming.Items);
        FilteredReferencesItems.ReplaceAll(outgoing.Items);
        HasReferencedByItems = incoming.Items.Count != 0;
        HasReferencesItems = outgoing.Items.Count != 0;
        HasNoReferences = incoming.TotalCount == 0 && outgoing.TotalCount == 0;
        IsReferencesLoading = false;
        ReferencedBySectionHeader = PageHeader("Referenced By / Used By", incoming);
        ReferencesSectionHeader = PageHeader("References / Uses", outgoing);
        ReferencesHeaderSummary = HasNoReferences
            ? "No references found."
            : $"Used by {incoming.TotalCount:N0} asset(s) • Uses {outgoing.TotalCount:N0} asset(s)";
        int Count(ReferencesTypeFilter filter)
        {
            var total = 0;
            foreach (var (kind, count) in pages.TypeCounts)
                if (AssetVisualReferencesService.MatchesTypeFilter(kind, filter)) total += count;
            return total;
        }
        RefFilterAllLabel = $"All ({incoming.TotalCount + outgoing.TotalCount})";
        RefFilterTexturesLabel = $"Textures ({Count(ReferencesTypeFilter.Textures)})";
        RefFilterMaterialsLabel = $"Materials ({Count(ReferencesTypeFilter.Materials)})";
        RefFilterMeshesLabel = $"Meshes ({Count(ReferencesTypeFilter.Meshes)})";
        RefFilterAnimationsLabel = $"Animations ({Count(ReferencesTypeFilter.Animations)})";
        RefFilterObjectsLabel = $"Objects ({Count(ReferencesTypeFilter.Objects)})";
        NotifyPageState();
    }

    private static string PageHeader(string label, AssetReferencePage page)
    {
        string range = page.MatchCount > AssetReferenceBrowser.PageSize
            ? $"{page.Offset + 1:N0}–{page.Offset + page.Items.Count:N0} of {page.MatchCount:N0}"
            : $"{page.MatchCount:N0}";
        if (page.MatchCount != page.TotalCount)
            range += $" matches / {page.TotalCount:N0} total";
        return $"{label} ({range})";
    }
}
