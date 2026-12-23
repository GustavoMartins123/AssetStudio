#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.ViewModels;

public enum CommandPaletteScope
{
    All = 0,
    Assets = 1,
    Favorites = 2,
    Recent = 3,
    Commands = 4,
    SavedFilters = 5
}

public enum CommandPaletteItemKind
{
    Command = 0,
    Asset = 1,
    Favorite = 2,
    Recent = 3,
    SavedFilter = 4
}

public enum CommandPaletteResultKind
{
    Cancelled = 0,
    ExecutedCommand = 1,
    NavigateToAsset = 2,
    ApplySavedFilter = 3
}

public sealed class CommandPaletteCommandDescriptor
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Category { get; init; } = "General";
    public string Description { get; init; } = string.Empty;
    public string ShortcutHint { get; init; } = string.Empty;
    public string Keywords { get; init; } = string.Empty;
    public Func<Task>? ExecuteAsync { get; init; }
    public Func<bool>? CanExecute { get; init; }
}

public sealed class CommandPaletteAssetDescriptor
{
    public string UniqueId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string TypeName { get; init; } = string.Empty;
    public ClassIDType AssetType { get; init; } = ClassIDType.UnknownType;
    public string SourceFile { get; init; } = string.Empty;
    public string Container { get; init; } = string.Empty;
    public long PathId { get; init; }
    public long ByteSize { get; init; }
    public bool IsModified { get; init; }
}

public interface ICommandPaletteAssetSource
{
    int Count { get; }
    string GetName(int index);
    string GetTypeName(int index);
    string GetSourceFile(int index);
    string GetContainer(int index);
    long GetPathId(int index);
    long GetByteSize(int index);
    string GetUniqueId(int index);
    bool GetIsModified(int index);
    CommandPaletteAssetDescriptor Materialize(int index);
}

internal interface IArenaCommandPaletteScanSource : ICommandPaletteAssetSource
{
    int ScanMatches(
        string rankingQuery,
        string[] queryTokens,
        bool queryHasDigits,
        bool hasExactPathIdQuery,
        long exactPathId,
        AssetAdvancedFilterSpec? advancedSpec,
        ParsedAssetFilterQuery? parsedAdvanced,
        CommandPaletteScope scope,
        HashSet<string> bookmarkedUniqueIds,
        HashSet<string>? emittedAssetIds,
        int maxResults,
        List<(int AssetIndex, int Score, int Sequence, bool IsBookmarked)> results,
        ref int nextSequence,
        CancellationToken cancellationToken);
}

public sealed class ListCommandPaletteAssetSource : ICommandPaletteAssetSource
{
    private readonly IReadOnlyList<CommandPaletteAssetDescriptor> _items;

    public ListCommandPaletteAssetSource(IReadOnlyList<CommandPaletteAssetDescriptor>? items)
    {
        _items = items ?? Array.Empty<CommandPaletteAssetDescriptor>();
    }

    public int Count => _items.Count;
    public string GetName(int index) => _items[index].Name ?? string.Empty;
    public string GetTypeName(int index) => _items[index].TypeName ?? string.Empty;
    public string GetSourceFile(int index) => _items[index].SourceFile ?? string.Empty;
    public string GetContainer(int index) => _items[index].Container ?? string.Empty;
    public long GetPathId(int index) => _items[index].PathId;
    public long GetByteSize(int index) => _items[index].ByteSize;
    public string GetUniqueId(int index) => _items[index].UniqueId ?? string.Empty;
    public bool GetIsModified(int index) => _items[index].IsModified;
    public CommandPaletteAssetDescriptor Materialize(int index) => _items[index];
}

public sealed class CommandPaletteSelectionResult
{
    public CommandPaletteResultKind Kind { get; init; }
    public string? CommandId { get; init; }
    public CommandPaletteCommandDescriptor? Command { get; init; }
    public CommandPaletteAssetDescriptor? Asset { get; init; }
    public SavedFilterQueryEntry? SavedFilter { get; init; }

    public static CommandPaletteSelectionResult Cancelled()
        => new() { Kind = CommandPaletteResultKind.Cancelled };

    public static CommandPaletteSelectionResult FromCommand(CommandPaletteCommandDescriptor command)
        => new()
        {
            Kind = CommandPaletteResultKind.ExecutedCommand,
            CommandId = command.Id,
            Command = command
        };

    public static CommandPaletteSelectionResult FromAsset(CommandPaletteAssetDescriptor asset)
        => new()
        {
            Kind = CommandPaletteResultKind.NavigateToAsset,
            Asset = asset
        };

    public static CommandPaletteSelectionResult FromSavedFilter(SavedFilterQueryEntry filter)
        => new()
        {
            Kind = CommandPaletteResultKind.ApplySavedFilter,
            SavedFilter = filter
        };
}

public sealed class CommandPaletteItemViewModel : ViewModelBase
{
    private bool _isBookmarked;

    public CommandPaletteItemKind Kind { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string BadgeText { get; init; } = string.Empty;
    public string RightHintText { get; init; } = string.Empty;
    public int Score { get; init; }

    public CommandPaletteCommandDescriptor? CommandDescriptor { get; init; }
    public CommandPaletteAssetDescriptor? AssetDescriptor { get; init; }
    public SavedFilterQueryEntry? SavedFilterEntry { get; init; }

    public bool IsBookmarked
    {
        get => _isBookmarked;
        set
        {
            if (SetProperty(ref _isBookmarked, value))
            {
                OnPropertyChanged(nameof(BookmarkGlyph));
                OnPropertyChanged(nameof(BookmarkActionLabel));
            }
        }
    }

    public bool CanToggleBookmark => AssetDescriptor != null && !string.IsNullOrWhiteSpace(AssetDescriptor.UniqueId);

    public bool CanDeleteSavedFilter => Kind == CommandPaletteItemKind.SavedFilter && SavedFilterEntry != null;

    public string BookmarkGlyph => IsBookmarked ? "★" : "☆";

    public string BookmarkActionLabel => IsBookmarked ? "Remove Favorite" : "Add Favorite";

    public string PrimaryActionLabel => Kind switch
    {
        CommandPaletteItemKind.Command => "Run",
        CommandPaletteItemKind.SavedFilter => "Apply Filter",
        _ => "Jump"
    };

    public RelayCommand? ToggleBookmarkCommand { get; init; }

    public RelayCommand? DeleteSavedFilterCommand { get; init; }
}

public sealed class CommandPaletteViewModel : ViewModelBase, IDisposable
{
    public const int MaxResultCount = 80;
    private const int AsyncRefreshAssetThreshold = 2_000;

    private const int FavoritePriorityBoost = 420;
    private const int RecentPriorityBoost = 240;
    private const int SavedFilterPriorityBoost = 160;
    private const int CommandPriorityBoost = 140;

    private readonly WorkspaceProductivityStore? _store;
    private readonly KeyboardShortcutRegistry? _shortcutRegistry;
    private readonly LocalizationService? _localization;
    private readonly SynchronizationContext? _uiSyncContext;
    private readonly string _projectKey;
    private readonly IReadOnlyList<CommandPaletteCommandDescriptor> _commands;
    private readonly ICommandPaletteAssetSource _assetSource;
    private readonly List<AssetBookmarkEntry> _bookmarks;
    private readonly List<RecentAssetEntry> _recentAssets;
    private readonly List<SavedFilterQueryEntry> _savedFilters;
    private readonly HashSet<string> _bookmarkedUniqueIds;
    private readonly Dictionary<string, int> _recentOrderByUniqueId;
    private readonly BulkObservableCollection<CommandPaletteItemViewModel> _results;
    private readonly object _refreshCtsLock = new();

    private readonly RelayCommand _executeSelectedCommand;
    private readonly RelayCommand _toggleSelectedBookmarkCommand;
    private readonly RelayCommand _deleteSelectedSavedFilterCommand;
    private readonly RelayCommand<CommandPaletteItemViewModel> _toggleItemBookmarkCommand;
    private readonly RelayCommand<CommandPaletteItemViewModel> _deleteSavedFilterItemCommand;
    private readonly RelayCommand _cancelCommand;
    private readonly RelayCommand _clearQueryCommand;
    private readonly RelayCommand _cycleScopeCommand;
    private readonly RelayCommand<string> _selectScopeCommand;

    private string _queryText = string.Empty;
    private CommandPaletteScope _selectedScope = CommandPaletteScope.All;
    private CommandPaletteScope _effectiveScope = CommandPaletteScope.All;
    private CommandPaletteItemViewModel? _selectedItem;
    private string _statusText = string.Empty;
    private string _filterDiagnosticText = string.Empty;
    private bool _isSearching;
    private CancellationTokenSource? _activeRefreshCts;
    private long _refreshGeneration;
    private bool _disposed;
    private CommandPaletteSelectionResult _result = CommandPaletteSelectionResult.Cancelled();

    public CommandPaletteViewModel()
        : this(commands: null, assets: null)
    {
    }

    public CommandPaletteViewModel(
        IReadOnlyList<CommandPaletteCommandDescriptor>? commands = null,
        IReadOnlyList<CommandPaletteAssetDescriptor>? assets = null,
        WorkspaceProductivityStore? store = null,
        string projectKey = "",
        IReadOnlyList<AssetBookmarkEntry>? bookmarks = null,
        IReadOnlyList<RecentAssetEntry>? recentAssets = null,
        IReadOnlyList<SavedFilterQueryEntry>? savedFilters = null,
        ICommandPaletteAssetSource? assetSource = null,
        string initialQuery = "",
        KeyboardShortcutRegistry? shortcutRegistry = null,
        LocalizationService? localization = null)
    {
        _store = store;
        _shortcutRegistry = shortcutRegistry;
        _localization = localization;
        _uiSyncContext = SynchronizationContext.Current;
        _projectKey = projectKey ?? string.Empty;
        _commands = commands ?? Array.Empty<CommandPaletteCommandDescriptor>();
        _assetSource = assetSource ?? new ListCommandPaletteAssetSource(assets);

        _bookmarks = bookmarks != null
            ? bookmarks.ToList()
            : (store != null ? store.GetBookmarks(_projectKey).ToList() : new List<AssetBookmarkEntry>());

        _recentAssets = recentAssets != null
            ? recentAssets.ToList()
            : (store != null ? store.GetRecentAssets(_projectKey, WorkspaceProductivityStore.MaxRecentAssetsPerProject).ToList() : new List<RecentAssetEntry>());

        _savedFilters = savedFilters != null
            ? savedFilters.ToList()
            : (store != null ? store.GetSavedFilterQueries(_projectKey).ToList() : new List<SavedFilterQueryEntry>());

        _bookmarkedUniqueIds = new HashSet<string>(StringComparer.Ordinal);
        _recentOrderByUniqueId = new Dictionary<string, int>(StringComparer.Ordinal);
        RebuildLookupTables();

        _results = new BulkObservableCollection<CommandPaletteItemViewModel>();

        _executeSelectedCommand = new RelayCommand(() => ExecuteSelected(), () => SelectedItem != null);
        _toggleSelectedBookmarkCommand = new RelayCommand(ToggleSelectedBookmark, () => SelectedItem?.CanToggleBookmark == true);
        _deleteSelectedSavedFilterCommand = new RelayCommand(DeleteSelectedSavedFilter, () => SelectedItem?.CanDeleteSavedFilter == true);
        _toggleItemBookmarkCommand = new RelayCommand<CommandPaletteItemViewModel>(item => ToggleBookmarkForItem(item), item => item?.CanToggleBookmark == true);
        _deleteSavedFilterItemCommand = new RelayCommand<CommandPaletteItemViewModel>(item => DeleteSavedFilterForItem(item), item => item?.CanDeleteSavedFilter == true);
        _cancelCommand = new RelayCommand(Cancel);
        _clearQueryCommand = new RelayCommand(() => QueryText = string.Empty, () => !string.IsNullOrEmpty(QueryText));
        _cycleScopeCommand = new RelayCommand(() => CycleScope(reverse: false));
        _selectScopeCommand = new RelayCommand<string>(SelectScopeByName);

        _queryText = initialQuery ?? string.Empty;
        RefreshResults();
    }

    public event Action<CommandPaletteSelectionResult>? SelectionCompleted;
    public event Action? RequestClose;
    public event Action? RequestFocusSearchBox;

    public string DialogTitle => "Quick Search & Command Palette";

    public ObservableCollection<CommandPaletteItemViewModel> Results => _results;

    public bool IsSearching
    {
        get => _isSearching;
        private set => SetProperty(ref _isSearching, value);
    }

    public CommandPaletteSelectionResult Result => _result;

    public string QueryText
    {
        get => _queryText;
        set
        {
            var normalized = value ?? string.Empty;
            if (SetProperty(ref _queryText, normalized))
            {
                _clearQueryCommand.NotifyCanExecuteChanged();
                RefreshResults();
            }
        }
    }

    public CommandPaletteScope SelectedScope
    {
        get => _selectedScope;
        set
        {
            if (SetProperty(ref _selectedScope, value))
            {
                RefreshResults();
            }
        }
    }

    public CommandPaletteScope EffectiveScope
    {
        get => _effectiveScope;
        private set
        {
            if (SetProperty(ref _effectiveScope, value))
            {
                OnPropertyChanged(nameof(IsScopeAll));
                OnPropertyChanged(nameof(IsScopeAssets));
                OnPropertyChanged(nameof(IsScopeFavorites));
                OnPropertyChanged(nameof(IsScopeRecent));
                OnPropertyChanged(nameof(IsScopeCommands));
                OnPropertyChanged(nameof(IsScopeSavedFilters));
                OnPropertyChanged(nameof(ScopeHintText));
            }
        }
    }

    public bool IsScopeAll => EffectiveScope == CommandPaletteScope.All;
    public bool IsScopeAssets => EffectiveScope == CommandPaletteScope.Assets;
    public bool IsScopeFavorites => EffectiveScope == CommandPaletteScope.Favorites;
    public bool IsScopeRecent => EffectiveScope == CommandPaletteScope.Recent;
    public bool IsScopeCommands => EffectiveScope == CommandPaletteScope.Commands;
    public bool IsScopeSavedFilters => EffectiveScope == CommandPaletteScope.SavedFilters;

    public string ScopeHintText => EffectiveScope switch
    {
        CommandPaletteScope.Assets => "Scope: Project Assets (supports type:, file:, container:, pathid:, minsize:, maxsize:, -exclude)",
        CommandPaletteScope.Favorites => "Scope: Favorites (* prefix)",
        CommandPaletteScope.Recent => "Scope: Recent Assets (# prefix)",
        CommandPaletteScope.Commands => "Scope: Commands (> prefix)",
        CommandPaletteScope.SavedFilters => "Scope: Saved Filters (@ prefix)",
        _ => "Prefixes: > Commands  •  * Favorites  •  # Recent  •  @ Saved Filters  •  Tab cycles scope"
    };

    public CommandPaletteItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                _executeSelectedCommand.NotifyCanExecuteChanged();
                _toggleSelectedBookmarkCommand.NotifyCanExecuteChanged();
                _deleteSelectedSavedFilterCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(HasSelectedItem));
                OnPropertyChanged(nameof(CanToggleSelectedBookmark));
                OnPropertyChanged(nameof(CanDeleteSelectedSavedFilter));
                OnPropertyChanged(nameof(SelectedPrimaryActionLabel));
                OnPropertyChanged(nameof(SelectedBookmarkActionLabel));
            }
        }
    }

    public bool HasSelectedItem => SelectedItem != null;
    public bool CanToggleSelectedBookmark => SelectedItem?.CanToggleBookmark == true;
    public bool CanDeleteSelectedSavedFilter => SelectedItem?.CanDeleteSavedFilter == true;
    public string SelectedPrimaryActionLabel => SelectedItem?.PrimaryActionLabel ?? "Open";
    public string SelectedBookmarkActionLabel => SelectedItem?.BookmarkActionLabel ?? "Add Favorite";

    public bool HasNoResults => Results.Count == 0;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string FilterDiagnosticText
    {
        get => _filterDiagnosticText;
        private set
        {
            if (SetProperty(ref _filterDiagnosticText, value))
            {
                OnPropertyChanged(nameof(HasFilterDiagnostic));
            }
        }
    }

    public bool HasFilterDiagnostic => !string.IsNullOrEmpty(FilterDiagnosticText);

    public RelayCommand ExecuteSelectedCommand => _executeSelectedCommand;
    public RelayCommand ToggleSelectedBookmarkCommand => _toggleSelectedBookmarkCommand;
    public RelayCommand DeleteSelectedSavedFilterCommand => _deleteSelectedSavedFilterCommand;
    public RelayCommand<CommandPaletteItemViewModel> ToggleItemBookmarkCommand => _toggleItemBookmarkCommand;
    public RelayCommand<CommandPaletteItemViewModel> DeleteSavedFilterItemCommand => _deleteSavedFilterItemCommand;
    public RelayCommand CancelCommand => _cancelCommand;
    public RelayCommand ClearQueryCommand => _clearQueryCommand;
    public RelayCommand CycleScopeCommand => _cycleScopeCommand;
    public RelayCommand<string> SelectScopeCommand => _selectScopeCommand;

    public void SelectScope(CommandPaletteScope scope)
    {
        var stripped = StripScopePrefix(_queryText);
        if (!string.Equals(stripped, _queryText, StringComparison.Ordinal))
        {
            _queryText = stripped;
            OnPropertyChanged(nameof(QueryText));
            _clearQueryCommand.NotifyCanExecuteChanged();
        }

        _selectedScope = scope;
        OnPropertyChanged(nameof(SelectedScope));
        RefreshResults();
    }

    public void CycleScope(bool reverse = false)
    {
        const int scopeCount = 6;
        var current = (int)EffectiveScope;
        var next = reverse
            ? (current + scopeCount - 1) % scopeCount
            : (current + 1) % scopeCount;
        SelectScope((CommandPaletteScope)next);
    }

    public void MoveSelectionDown()
    {
        if (Results.Count == 0)
        {
            return;
        }

        if (SelectedItem == null)
        {
            SelectedItem = Results[0];
            return;
        }

        var index = Results.IndexOf(SelectedItem);
        var next = index < 0 ? 0 : (index + 1) % Results.Count;
        SelectedItem = Results[next];
    }

    public void MoveSelectionUp()
    {
        if (Results.Count == 0)
        {
            return;
        }

        if (SelectedItem == null)
        {
            SelectedItem = Results[^1];
            return;
        }

        var index = Results.IndexOf(SelectedItem);
        var prev = index <= 0 ? Results.Count - 1 : index - 1;
        SelectedItem = Results[prev];
    }

    public CommandPaletteSelectionResult ExecuteSelected()
    {
        return ExecuteItem(SelectedItem);
    }

    public CommandPaletteSelectionResult ExecuteItem(CommandPaletteItemViewModel? item)
    {
        if (item == null)
        {
            return _result;
        }

        CommandPaletteSelectionResult selection;
        switch (item.Kind)
        {
            case CommandPaletteItemKind.Command when item.CommandDescriptor != null:
                if (item.CommandDescriptor.CanExecute != null && !item.CommandDescriptor.CanExecute())
                {
                    StatusText = $"Command unavailable right now: {item.CommandDescriptor.Title}";
                    return CommandPaletteSelectionResult.Cancelled();
                }

                selection = CommandPaletteSelectionResult.FromCommand(item.CommandDescriptor);
                break;

            case CommandPaletteItemKind.SavedFilter when item.SavedFilterEntry != null:
                selection = CommandPaletteSelectionResult.FromSavedFilter(item.SavedFilterEntry);
                break;

            case CommandPaletteItemKind.Asset:
            case CommandPaletteItemKind.Favorite:
            case CommandPaletteItemKind.Recent:
                if (item.AssetDescriptor == null)
                {
                    return CommandPaletteSelectionResult.Cancelled();
                }

                selection = CommandPaletteSelectionResult.FromAsset(item.AssetDescriptor);
                break;

            default:
                return CommandPaletteSelectionResult.Cancelled();
        }

        _result = selection;
        CancelPendingRefresh();
        SelectionCompleted?.Invoke(selection);
        RequestClose?.Invoke();
        return selection;
    }

    public void Cancel()
    {
        CancelPendingRefresh();
        _result = CommandPaletteSelectionResult.Cancelled();
        SelectionCompleted?.Invoke(_result);
        RequestClose?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingRefresh();
    }

    public void ToggleSelectedBookmark()
    {
        ToggleBookmarkForItem(SelectedItem);
    }

    public bool ToggleBookmarkForItem(CommandPaletteItemViewModel? item)
    {
        if (item?.AssetDescriptor == null || string.IsNullOrWhiteSpace(item.AssetDescriptor.UniqueId))
        {
            return false;
        }

        var asset = item.AssetDescriptor;
        bool nowBookmarked;

        if (_store != null)
        {
            nowBookmarked = _store.ToggleBookmark(
                _projectKey,
                asset.UniqueId,
                asset.Name,
                asset.TypeName,
                asset.SourceFile,
                asset.PathId,
                asset.Container);

            _bookmarks.Clear();
            _bookmarks.AddRange(_store.GetBookmarks(_projectKey));
        }
        else
        {
            var existingIdx = _bookmarks.FindIndex(b => string.Equals(b.UniqueId, asset.UniqueId, StringComparison.Ordinal));
            if (existingIdx >= 0)
            {
                _bookmarks.RemoveAt(existingIdx);
                nowBookmarked = false;
            }
            else
            {
                _bookmarks.Insert(0, new AssetBookmarkEntry
                {
                    ProjectKey = _projectKey,
                    UniqueId = asset.UniqueId,
                    Name = asset.Name,
                    TypeName = asset.TypeName,
                    SourceFile = asset.SourceFile,
                    PathId = asset.PathId,
                    Container = asset.Container,
                    CreatedUtc = DateTime.UtcNow
                });
                nowBookmarked = true;
            }
        }

        RebuildLookupTables();

        var previousUniqueId = asset.UniqueId;
        var previousIndex = Results.IndexOf(item);
        item.IsBookmarked = nowBookmarked;
        OnPropertyChanged(nameof(SelectedBookmarkActionLabel));

        if (EffectiveScope is CommandPaletteScope.Favorites or CommandPaletteScope.All)
        {
            RefreshResults(preserveUniqueId: previousUniqueId, fallbackIndex: previousIndex);
        }

        StatusText = nowBookmarked
            ? $"Added favorite: {asset.Name}"
            : $"Removed favorite: {asset.Name}";

        RequestFocusSearchBox?.Invoke();
        return nowBookmarked;
    }

    public void DeleteSelectedSavedFilter()
    {
        DeleteSavedFilterForItem(SelectedItem);
    }

    public bool DeleteSavedFilterForItem(CommandPaletteItemViewModel? item)
    {
        if (item?.SavedFilterEntry == null || string.IsNullOrWhiteSpace(item.SavedFilterEntry.Id))
        {
            return false;
        }

        var filterId = item.SavedFilterEntry.Id;
        var filterName = item.SavedFilterEntry.Name;
        var removed = _store != null
            ? _store.DeleteFilterQuery(filterId)
            : _savedFilters.RemoveAll(q => string.Equals(q.Id, filterId, StringComparison.OrdinalIgnoreCase)) > 0;

        if (_store != null)
        {
            _savedFilters.Clear();
            _savedFilters.AddRange(_store.GetSavedFilterQueries(_projectKey));
        }

        if (!removed)
        {
            return false;
        }

        var previousIndex = Results.IndexOf(item);
        if (previousIndex >= 0)
        {
            _results.RemoveAt(previousIndex);
            OnPropertyChanged(nameof(HasNoResults));
            if (ReferenceEquals(SelectedItem, item))
            {
                SelectedItem = _results.Count > 0
                    ? _results[Math.Clamp(previousIndex, 0, _results.Count - 1)]
                    : null;
            }
        }
        else
        {
            RefreshResults(preserveUniqueId: null, fallbackIndex: 0);
        }

        StatusText = $"Deleted saved filter: {filterName}";
        RequestFocusSearchBox?.Invoke();
        return true;
    }

    public void RefreshResults()
    {
        RefreshResults(preserveUniqueId: null, fallbackIndex: 0);
    }

    public static int ComputeAdaptiveDebounceMilliseconds(int assetCount)
    {
        if (assetCount <= 25_000)
        {
            return 40;
        }

        if (assetCount <= 250_000)
        {
            return 90;
        }

        if (assetCount <= 2_000_000)
        {
            return 160;
        }

        return 240;
    }

    /// <summary>
    /// Fast, allocation-free fuzzy/subsequence + prefix + word-boundary text scorer.
    /// Returns 0 when <paramref name="query"/> does not match <paramref name="candidate"/>.
    /// </summary>
    public static int ScoreText(ReadOnlySpan<char> query, ReadOnlySpan<char> candidate)
    {
        query = query.Trim();
        if (query.IsEmpty)
        {
            return 1;
        }

        if (candidate.IsEmpty || query.Length > candidate.Length)
        {
            return 0;
        }

        if (candidate.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 820 - Math.Min(120, candidate.Length - query.Length);
        }

        var substringIndex = candidate.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (substringIndex >= 0)
        {
            var isBoundary = IsWordBoundary(candidate, substringIndex);
            var baseScore = isBoundary ? 680 : 520;
            return Math.Max(320, baseScore - Math.Min(140, substringIndex * 2));
        }

        // Fast O(N) subsequence gate before detailed boundary-aware scoring.
        if (!IsSubsequenceIgnoreCase(query, candidate))
        {
            return 0;
        }

        return ScoreSubsequenceBoundaryAware(query, candidate);
    }

    public static int ScoreText(string? query, string? candidate)
    {
        return ScoreText(
            string.IsNullOrEmpty(query) ? ReadOnlySpan<char>.Empty : query.AsSpan(),
            string.IsNullOrEmpty(candidate) ? ReadOnlySpan<char>.Empty : candidate.AsSpan());
    }

    public static IReadOnlyList<CommandPaletteCommandDescriptor> BuildWorkspaceCommands(
        WorkspaceLayoutViewModel workspaceLayout,
        TaskCenterViewModel taskCenter,
        SessionRecoveryViewModel sessionRecovery,
        LocalizationViewModel localization,
        KeyboardShortcutRegistry shortcuts,
        Action? onShortcutsReset = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceLayout);
        ArgumentNullException.ThrowIfNull(taskCenter);
        ArgumentNullException.ThrowIfNull(sessionRecovery);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(shortcuts);

        var loc = localization.Service;
        var workspaceCategory = loc.GetString("Shortcuts.Category.Workspace");
        var tasksCategory = loc.GetString("Shortcuts.Category.Tasks");
        var generalCategory = loc.GetString("Shortcuts.Category.General");

        var commands = new List<CommandPaletteCommandDescriptor>
        {
            new()
            {
                Id = KeyboardShortcutActions.SwitchWorkspaceInspection,
                Title = $"{loc.GetString("Workspace.BarLabel")} {loc.GetString("Workspace.Inspection")}",
                Category = workspaceCategory,
                Description = loc.GetString("Workspace.Inspection.Description"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.SwitchWorkspaceInspection),
                Keywords = "workspace layout inspection preview default",
                ExecuteAsync = () =>
                {
                    workspaceLayout.SwitchActivity(WorkspaceActivityKind.Inspection);
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = KeyboardShortcutActions.SwitchWorkspaceEditing,
                Title = $"{loc.GetString("Workspace.BarLabel")} {loc.GetString("Workspace.Editing")}",
                Category = workspaceCategory,
                Description = loc.GetString("Workspace.Editing.Description"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.SwitchWorkspaceEditing),
                Keywords = "workspace layout editing inspector mod",
                ExecuteAsync = () =>
                {
                    workspaceLayout.SwitchActivity(WorkspaceActivityKind.Editing);
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = KeyboardShortcutActions.SwitchWorkspaceComparison,
                Title = $"{loc.GetString("Workspace.BarLabel")} {loc.GetString("Workspace.Comparison")}",
                Category = workspaceCategory,
                Description = loc.GetString("Workspace.Comparison.Description"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.SwitchWorkspaceComparison),
                Keywords = "workspace layout comparison diff references filter",
                ExecuteAsync = () =>
                {
                    workspaceLayout.SwitchActivity(WorkspaceActivityKind.Comparison);
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = KeyboardShortcutActions.SwitchWorkspaceReconstruction,
                Title = $"{loc.GetString("Workspace.BarLabel")} {loc.GetString("Workspace.Reconstruction")}",
                Category = workspaceCategory,
                Description = loc.GetString("Workspace.Reconstruction.Description"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.SwitchWorkspaceReconstruction),
                Keywords = "workspace layout reconstruction scene script assembly",
                ExecuteAsync = () =>
                {
                    workspaceLayout.SwitchActivity(WorkspaceActivityKind.Reconstruction);
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = KeyboardShortcutActions.ResetWorkspaceLayout,
                Title = loc.GetString("Workspace.ResetCurrent"),
                Category = workspaceCategory,
                Description = loc.GetString("Action.ResetLayout"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.ResetWorkspaceLayout),
                Keywords = "workspace reset default layout split",
                ExecuteAsync = () =>
                {
                    workspaceLayout.ResetCurrentLayoutToDefault();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "workspace.toggle-left-pane",
                Title = loc.GetString("Action.ShowLeftPane"),
                Category = workspaceCategory,
                Description = loc.GetString("A11y.LeftNavigationPane"),
                Keywords = "sidebar navigation pane hide show toggle",
                ExecuteAsync = () =>
                {
                    workspaceLayout.ToggleLeftPaneCommand.Execute();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = KeyboardShortcutActions.ToggleTaskCenter,
                Title = loc.GetString("Action.ToggleTaskCenter"),
                Category = tasksCategory,
                Description = loc.GetString("A11y.TaskCenterPanel"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.ToggleTaskCenter),
                Keywords = "tasks queue progress background jobs cancel history",
                ExecuteAsync = () =>
                {
                    taskCenter.TogglePanelCommand.Execute();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = KeyboardShortcutActions.CancelActiveTask,
                Title = loc.GetString("Action.CancelAll"),
                Category = tasksCategory,
                Description = loc.GetString("TaskCenter.Title"),
                ShortcutHint = shortcuts.GetGesture(KeyboardShortcutActions.CancelActiveTask),
                Keywords = "tasks cancel stop abort background",
                CanExecute = () => taskCenter.CancelAllActiveCommand.CanExecute(),
                ExecuteAsync = () =>
                {
                    taskCenter.CancelAllActiveCommand.Execute();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "tasks.clear-history",
                Title = $"{loc.GetString("TaskCenter.Title")}: {loc.GetString("Action.ClearCompleted")}",
                Category = tasksCategory,
                Description = loc.GetString("Action.ClearCompleted"),
                Keywords = "tasks history clear completed failed",
                CanExecute = () => taskCenter.ClearCompletedHistoryCommand.CanExecute(),
                ExecuteAsync = () =>
                {
                    taskCenter.ClearCompletedHistoryCommand.Execute();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "language.en-us",
                Title = $"{loc.GetString("Menu.Language")}: {loc.GetString("Language.EnUs")}",
                Category = generalCategory,
                Description = "Switch interface language to English (US)",
                Keywords = "language i18n english locale en-us",
                ExecuteAsync = () =>
                {
                    localization.CurrentCultureName = LocalizationService.DefaultCultureName;
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "language.pt-br",
                Title = $"{loc.GetString("Menu.Language")}: {loc.GetString("Language.PtBr")}",
                Category = generalCategory,
                Description = "Alternar idioma da interface para Português (Brasil)",
                Keywords = "language idioma i18n portugues pt-br locale",
                ExecuteAsync = () =>
                {
                    localization.CurrentCultureName = LocalizationService.PortugueseBrazilCultureName;
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "shortcuts.reset-defaults",
                Title = loc.GetString("Action.ResetShortcuts"),
                Category = generalCategory,
                Description = loc.GetString("Shortcuts.ResetStatus"),
                Keywords = "keyboard shortcuts keybindings reset default",
                ExecuteAsync = () =>
                {
                    shortcuts.ResetToDefaults();
                    onShortcutsReset?.Invoke();
                    return Task.CompletedTask;
                }
            }
        };

        if (sessionRecovery.HasPendingRecovery)
        {
            commands.Add(new CommandPaletteCommandDescriptor
            {
                Id = "recovery.restore",
                Title = loc.GetString("Action.RestoreWorkspace"),
                Category = workspaceCategory,
                Description = sessionRecovery.BannerSummary,
                Keywords = "recovery restore session crash previous",
                CanExecute = () => sessionRecovery.RestoreWorkspaceSessionCommand.CanExecute(),
                ExecuteAsync = () => sessionRecovery.RestoreWorkspaceSessionCommand.ExecuteAsync()
            });
            commands.Add(new CommandPaletteCommandDescriptor
            {
                Id = "recovery.dismiss",
                Title = $"{loc.GetString("Action.Dismiss")} ({loc.GetString("Recovery.BannerTitle")})",
                Category = workspaceCategory,
                Description = loc.GetString("Recovery.DismissedStatus"),
                Keywords = "recovery dismiss ignore crash banner",
                CanExecute = () => sessionRecovery.DismissRecoveryCommand.CanExecute(),
                ExecuteAsync = () =>
                {
                    sessionRecovery.DismissRecoveryCommand.Execute();
                    return Task.CompletedTask;
                }
            });
        }

        return commands;
    }

    private string ResolveShortcutHint(CommandPaletteCommandDescriptor cmd)
    {
        if (_shortcutRegistry != null && !string.IsNullOrWhiteSpace(cmd.Id))
        {
            var resolved = _shortcutRegistry.GetGestureForCommandPaletteId(cmd.Id);
            if (!string.IsNullOrEmpty(resolved))
            {
                return resolved;
            }

            var direct = _shortcutRegistry.GetGesture(cmd.Id);
            if (!string.IsNullOrEmpty(direct))
            {
                return direct;
            }
        }

        return cmd.ShortcutHint ?? string.Empty;
    }

    private void SelectScopeByName(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name)
            && Enum.TryParse<CommandPaletteScope>(name, ignoreCase: true, out var parsed))
        {
            SelectScope(parsed);
        }
    }

    private void RebuildLookupTables()
    {
        _bookmarkedUniqueIds.Clear();
        for (var i = 0; i < _bookmarks.Count; i++)
        {
            var uid = _bookmarks[i].UniqueId;
            if (!string.IsNullOrEmpty(uid))
            {
                _bookmarkedUniqueIds.Add(uid);
            }
        }

        _recentOrderByUniqueId.Clear();
        for (var i = 0; i < _recentAssets.Count; i++)
        {
            var uid = _recentAssets[i].UniqueId;
            if (!string.IsNullOrEmpty(uid) && !_recentOrderByUniqueId.ContainsKey(uid))
            {
                _recentOrderByUniqueId[uid] = i;
            }
        }
    }

    private void CancelPendingRefresh()
    {
        CancellationTokenSource? previous;
        long generation;
        lock (_refreshCtsLock)
        {
            generation = Interlocked.Increment(ref _refreshGeneration);
            previous = _activeRefreshCts;
            _activeRefreshCts = null;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (_uiSyncContext != null && !ReferenceEquals(SynchronizationContext.Current, _uiSyncContext))
        {
            _uiSyncContext.Post(_ =>
            {
                if (generation == Volatile.Read(ref _refreshGeneration))
                {
                    IsSearching = false;
                }
            }, null);
        }
        else
        {
            IsSearching = false;
        }
    }

    private void RefreshResults(string? preserveUniqueId, int fallbackIndex)
    {
        if (_disposed)
        {
            return;
        }

        var (scope, term) = ResolveScopeAndTerm(_queryText, _selectedScope);
        EffectiveScope = scope;

        var trimmedTerm = term.Trim();
        var hasTerm = trimmedTerm.Length > 0;
        var shouldRunAsync = _uiSyncContext != null
            && _assetSource is not ListCommandPaletteAssetSource
            && _assetSource.Count > AsyncRefreshAssetThreshold
            && scope is CommandPaletteScope.All or CommandPaletteScope.Assets
            && hasTerm;

        if (!shouldRunAsync)
        {
            CancelPendingRefresh();
            var generation = Volatile.Read(ref _refreshGeneration);
            var syncResult = ExecuteRefreshComputation(
                scope,
                trimmedTerm,
                hasTerm,
                _bookmarks,
                _recentAssets,
                _savedFilters,
                _commands,
                _bookmarkedUniqueIds,
                _recentOrderByUniqueId,
                CancellationToken.None);
            ApplyRefreshResult(syncResult, scope, hasTerm, preserveUniqueId, fallbackIndex, generation);
            return;
        }

        CancellationTokenSource cts;
        CancellationTokenSource? previous;
        long asyncGeneration;
        lock (_refreshCtsLock)
        {
            if (_disposed)
            {
                return;
            }

            asyncGeneration = Interlocked.Increment(ref _refreshGeneration);
            previous = _activeRefreshCts;
            cts = new CancellationTokenSource();
            _activeRefreshCts = cts;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }

        var ct = cts.Token;
        var debounceMs = ComputeAdaptiveDebounceMilliseconds(_assetSource.Count);
        var bookmarksSnapshot = _bookmarks.ToArray();
        var recentSnapshot = _recentAssets.ToArray();
        var savedFiltersSnapshot = _savedFilters.ToArray();
        var commandsSnapshot = _commands.ToArray();
        var bookmarkedIdsSnapshot = new HashSet<string>(_bookmarkedUniqueIds, StringComparer.Ordinal);
        var recentOrderSnapshot = new Dictionary<string, int>(_recentOrderByUniqueId, StringComparer.Ordinal);
        var syncCtx = _uiSyncContext!;

        IsSearching = true;
        StatusText = "Searching project assets...";

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(debounceMs, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var computed = ExecuteRefreshComputation(
                    scope,
                    trimmedTerm,
                    hasTerm,
                    bookmarksSnapshot,
                    recentSnapshot,
                    savedFiltersSnapshot,
                    commandsSnapshot,
                    bookmarkedIdsSnapshot,
                    recentOrderSnapshot,
                    ct);
                ct.ThrowIfCancellationRequested();

                syncCtx.Post(_ =>
                {
                    if (_disposed || ct.IsCancellationRequested || asyncGeneration != Volatile.Read(ref _refreshGeneration))
                    {
                        return;
                    }

                    ApplyRefreshResult(computed, scope, hasTerm, preserveUniqueId, fallbackIndex, asyncGeneration);
                }, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                syncCtx.Post(_ =>
                {
                    if (_disposed || ct.IsCancellationRequested || asyncGeneration != Volatile.Read(ref _refreshGeneration))
                    {
                        return;
                    }

                    IsSearching = false;
                    FilterDiagnosticText = ex.Message;
                    StatusText = $"Search failed: {ex.Message}";
                }, null);
            }
            finally
            {
                lock (_refreshCtsLock)
                {
                    if (ReferenceEquals(_activeRefreshCts, cts))
                    {
                        _activeRefreshCts = null;
                    }
                }

                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        });
    }

    private readonly record struct RefreshComputationResult(
        string DiagnosticText,
        List<ScoredCandidate> Ranked,
        int MatchedTotal);

    private RefreshComputationResult ExecuteRefreshComputation(
        CommandPaletteScope scope,
        string trimmedTerm,
        bool hasTerm,
        IReadOnlyList<AssetBookmarkEntry> bookmarks,
        IReadOnlyList<RecentAssetEntry> recentAssets,
        IReadOnlyList<SavedFilterQueryEntry> savedFilters,
        IReadOnlyList<CommandPaletteCommandDescriptor> commands,
        HashSet<string> bookmarkedUniqueIds,
        Dictionary<string, int> recentOrderByUniqueId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var hasAdvancedSyntax = hasTerm
            && (scope is CommandPaletteScope.All or CommandPaletteScope.Assets or CommandPaletteScope.Favorites or CommandPaletteScope.Recent)
            && LooksLikeAdvancedAssetFilter(trimmedTerm);

        AssetAdvancedFilterSpec? advancedSpec = null;
        ParsedAssetFilterQuery? parsedAdvanced = null;
        var rankingQuery = trimmedTerm;
        var diagnosticText = string.Empty;

        if (hasAdvancedSyntax)
        {
            advancedSpec = new AssetAdvancedFilterSpec { QueryText = trimmedTerm };
            parsedAdvanced = advancedSpec.GetParsed();
            diagnosticText = parsedAdvanced.DiagnosticError ?? string.Empty;
            rankingQuery = parsedAdvanced.IncludeTerms.Count > 0
                ? string.Join(' ', parsedAdvanced.IncludeTerms)
                : string.Empty;
        }

        var queryTokens = SplitQueryTokens(rankingQuery);
        var queryHasDigits = ContainsAsciiDigit(rankingQuery.AsSpan());
        var hasExactPathIdQuery = long.TryParse(rankingQuery, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exactPathId);

        var topHeap = new PriorityQueue<ScoredCandidate, HeapKey>(MaxResultCount + 1);
        var sequence = 0;
        var matchedTotal = 0;
        var emittedAssetIds = scope == CommandPaletteScope.All
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;

        if (scope is CommandPaletteScope.All or CommandPaletteScope.Favorites)
        {
            for (var i = 0; i < bookmarks.Count; i++)
            {
                var bookmark = bookmarks[i];
                if (advancedSpec != null && !MatchesAdvancedFilter(advancedSpec, bookmark.UniqueId, bookmark.Name, bookmark.TypeName, bookmark.SourceFile, bookmark.Container, bookmark.PathId, 0, isBookmarked: true, isModified: false))
                {
                    continue;
                }

                var score = ScoreBookmark(bookmark, rankingQuery, queryTokens, queryHasDigits, hasExactPathIdQuery, exactPathId, i);
                if (score <= 0)
                {
                    continue;
                }

                if (scope == CommandPaletteScope.All)
                {
                    score += FavoritePriorityBoost;
                    if (recentOrderByUniqueId.ContainsKey(bookmark.UniqueId))
                    {
                        score += 40;
                    }

                    emittedAssetIds?.Add(bookmark.UniqueId);
                }

                matchedTotal++;
                PushBounded(
                    topHeap,
                    ScoredCandidate.FromBookmark(bookmark, score, sequence++),
                    MaxResultCount);
            }
        }

        if (scope is CommandPaletteScope.All or CommandPaletteScope.Recent)
        {
            for (var i = 0; i < recentAssets.Count; i++)
            {
                var recent = recentAssets[i];
                if (emittedAssetIds != null && emittedAssetIds.Contains(recent.UniqueId))
                {
                    continue;
                }

                var isBookmarked = bookmarkedUniqueIds.Contains(recent.UniqueId);
                if (advancedSpec != null && !MatchesAdvancedFilter(advancedSpec, recent.UniqueId, recent.Name, recent.TypeName, recent.SourceFile, recent.Container, recent.PathId, 0, isBookmarked, isModified: false))
                {
                    continue;
                }

                var score = ScoreRecent(recent, rankingQuery, queryTokens, queryHasDigits, hasExactPathIdQuery, exactPathId, i);
                if (score <= 0)
                {
                    continue;
                }

                if (scope == CommandPaletteScope.All)
                {
                    score += RecentPriorityBoost;
                    emittedAssetIds?.Add(recent.UniqueId);
                }

                matchedTotal++;
                PushBounded(
                    topHeap,
                    ScoredCandidate.FromRecent(recent, isBookmarked, score, sequence++),
                    MaxResultCount);
            }
        }

        if (scope is CommandPaletteScope.All or CommandPaletteScope.SavedFilters)
        {
            if (advancedSpec == null || scope == CommandPaletteScope.SavedFilters)
            {
                for (var i = 0; i < savedFilters.Count; i++)
                {
                    var filter = savedFilters[i];
                    var score = ScoreSavedFilter(filter, rankingQuery, queryTokens, i);
                    if (score <= 0)
                    {
                        continue;
                    }

                    if (scope == CommandPaletteScope.All)
                    {
                        score += SavedFilterPriorityBoost;
                    }

                    matchedTotal++;
                    PushBounded(
                        topHeap,
                        ScoredCandidate.FromSavedFilter(filter, score, sequence++),
                        MaxResultCount);
                }
            }
        }

        if (scope is CommandPaletteScope.All or CommandPaletteScope.Commands)
        {
            if (advancedSpec == null || scope == CommandPaletteScope.Commands)
            {
                for (var i = 0; i < commands.Count; i++)
                {
                    var command = commands[i];
                    var score = ScoreCommand(command, rankingQuery, queryTokens, i);
                    if (score <= 0)
                    {
                        continue;
                    }

                    if (scope == CommandPaletteScope.All)
                    {
                        score += CommandPriorityBoost;
                    }

                    matchedTotal++;
                    PushBounded(
                        topHeap,
                        ScoredCandidate.FromCommand(command, score, sequence++),
                        MaxResultCount);
                }
            }
        }

        if (scope is CommandPaletteScope.All or CommandPaletteScope.Assets)
        {
            var assetCount = _assetSource.Count;
            if (!hasTerm)
            {
                var emptyTakeLimit = scope == CommandPaletteScope.Assets
                    ? Math.Min(assetCount, MaxResultCount)
                    : Math.Min(assetCount, Math.Max(0, MaxResultCount - topHeap.Count));

                for (var i = 0; i < assetCount && emptyTakeLimit > 0; i++)
                {
                    var uid = _assetSource.GetUniqueId(i);
                    if (emittedAssetIds != null && emittedAssetIds.Contains(uid))
                    {
                        continue;
                    }

                    matchedTotal++;
                    emptyTakeLimit--;
                    var baseScore = Math.Max(1, 100 - i);
                    PushBounded(
                        topHeap,
                        ScoredCandidate.FromAssetIndex(i, bookmarkedUniqueIds.Contains(uid), baseScore, sequence++),
                        MaxResultCount);
                }
            }
            else if (parsedAdvanced == null || !parsedAdvanced.HasError)
            {
                if (_assetSource is IArenaCommandPaletteScanSource scanSource)
                {
                    var scanned = new List<(int AssetIndex, int Score, int Sequence, bool IsBookmarked)>(MaxResultCount);
                    var arenaMatches = scanSource.ScanMatches(
                        rankingQuery,
                        queryTokens,
                        queryHasDigits,
                        hasExactPathIdQuery,
                        exactPathId,
                        advancedSpec,
                        parsedAdvanced,
                        scope,
                        bookmarkedUniqueIds,
                        emittedAssetIds,
                        MaxResultCount,
                        scanned,
                        ref sequence,
                        cancellationToken);
                    matchedTotal += arenaMatches;
                    for (var i = 0; i < scanned.Count; i++)
                    {
                        var match = scanned[i];
                        PushBounded(
                            topHeap,
                            ScoredCandidate.FromAssetIndex(match.AssetIndex, match.IsBookmarked, match.Score, match.Sequence),
                            MaxResultCount);
                    }
                }
                else
                {
                    var querySpan = rankingQuery.AsSpan();
                    var pathIdNeedle = queryHasDigits ? rankingQuery : string.Empty;

                    for (var i = 0; i < assetCount; i++)
                    {
                        if ((i & 1023) == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        var name = _assetSource.GetName(i);
                        var typeName = _assetSource.GetTypeName(i);
                        var pathId = _assetSource.GetPathId(i);

                        int score;
                        if (advancedSpec != null)
                        {
                            var sourceFile = _assetSource.GetSourceFile(i);
                            var container = _assetSource.GetContainer(i);
                            var uid = _assetSource.GetUniqueId(i);
                            if (emittedAssetIds != null && emittedAssetIds.Contains(uid))
                            {
                                continue;
                            }

                            var isBookmarked = bookmarkedUniqueIds.Contains(uid);
                            var isModified = _assetSource.GetIsModified(i);
                            var byteSize = _assetSource.GetByteSize(i);

                            if (!MatchesAdvancedFilter(advancedSpec, uid, name, typeName, sourceFile, container, pathId, byteSize, isBookmarked, isModified))
                            {
                                continue;
                            }

                            score = querySpan.IsEmpty
                                ? 500
                                : ScoreAssetFields(name, typeName, sourceFile, container, pathId, querySpan, queryTokens, queryHasDigits, hasExactPathIdQuery, exactPathId, pathIdNeedle);
                            if (score <= 0)
                            {
                                score = 450;
                            }

                            if (scope == CommandPaletteScope.Assets && isBookmarked)
                            {
                                score += 80;
                            }

                            matchedTotal++;
                            PushBounded(
                                topHeap,
                                ScoredCandidate.FromAssetIndex(i, isBookmarked, score, sequence++),
                                MaxResultCount);
                        }
                        else
                        {
                            score = ScoreAssetFast(
                                i,
                                name,
                                typeName,
                                pathId,
                                querySpan,
                                queryTokens,
                                queryHasDigits,
                                hasExactPathIdQuery,
                                exactPathId,
                                pathIdNeedle);
                            if (score <= 0)
                            {
                                continue;
                            }

                            var uid = _assetSource.GetUniqueId(i);
                            if (emittedAssetIds != null && emittedAssetIds.Contains(uid))
                            {
                                continue;
                            }

                            var isBookmarked = bookmarkedUniqueIds.Contains(uid);
                            if (scope == CommandPaletteScope.Assets && isBookmarked)
                            {
                                score += 80;
                            }

                            matchedTotal++;
                            PushBounded(
                                topHeap,
                                ScoredCandidate.FromAssetIndex(i, isBookmarked, score, sequence++),
                                MaxResultCount);
                        }
                    }
                }
            }
        }

        var ranked = new List<ScoredCandidate>(topHeap.Count);
        while (topHeap.Count > 0)
        {
            ranked.Add(topHeap.Dequeue());
        }

        ranked.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });

        return new RefreshComputationResult(diagnosticText, ranked, matchedTotal);
    }

    private void ApplyRefreshResult(
        RefreshComputationResult computation,
        CommandPaletteScope scope,
        bool hasTerm,
        string? preserveUniqueId,
        int fallbackIndex,
        long expectedGeneration)
    {
        if (_disposed || expectedGeneration != Volatile.Read(ref _refreshGeneration))
        {
            return;
        }

        FilterDiagnosticText = computation.DiagnosticText;
        var ranked = computation.Ranked;
        var materialized = new List<CommandPaletteItemViewModel>(ranked.Count);
        for (var i = 0; i < ranked.Count; i++)
        {
            materialized.Add(MaterializeViewModel(ranked[i]));
        }

        _results.ReplaceAll(materialized);
        OnPropertyChanged(nameof(HasNoResults));

        CommandPaletteItemViewModel? nextSelection = null;
        if (!string.IsNullOrEmpty(preserveUniqueId))
        {
            nextSelection = _results.FirstOrDefault(r =>
                r.AssetDescriptor != null
                && string.Equals(r.AssetDescriptor.UniqueId, preserveUniqueId, StringComparison.Ordinal));
        }

        if (nextSelection == null && _results.Count > 0)
        {
            var clamped = Math.Clamp(fallbackIndex, 0, _results.Count - 1);
            nextSelection = _results[clamped];
        }

        SelectedItem = nextSelection;
        StatusText = BuildStatusSummary(scope, _results.Count, computation.MatchedTotal, hasTerm);
        IsSearching = false;
    }

    private CommandPaletteItemViewModel MaterializeViewModel(ScoredCandidate candidate)
    {
        switch (candidate.Kind)
        {
            case CommandPaletteItemKind.Command:
            {
                var cmd = candidate.Command!;
                var subtitle = string.IsNullOrWhiteSpace(cmd.Description)
                    ? cmd.Category
                    : $"{cmd.Category} • {cmd.Description}";
                var shortcutHint = ResolveShortcutHint(cmd);
                return new CommandPaletteItemViewModel
                {
                    Kind = CommandPaletteItemKind.Command,
                    Title = cmd.Title,
                    Subtitle = subtitle,
                    BadgeText = "CMD",
                    RightHintText = shortcutHint,
                    Score = candidate.Score,
                    CommandDescriptor = cmd
                };
            }

            case CommandPaletteItemKind.SavedFilter:
            {
                var filter = candidate.SavedFilter!;
                var subtitle = BuildSavedFilterSubtitle(filter);
                var scopeBadge = string.IsNullOrWhiteSpace(filter.ProjectKey) ? "Global" : "Project";
                CommandPaletteItemViewModel item = null!;
                item = new CommandPaletteItemViewModel
                {
                    Kind = CommandPaletteItemKind.SavedFilter,
                    Title = filter.Name,
                    Subtitle = subtitle,
                    BadgeText = "FILTER",
                    RightHintText = scopeBadge,
                    Score = candidate.Score,
                    SavedFilterEntry = filter,
                    DeleteSavedFilterCommand = new RelayCommand(() => DeleteSavedFilterForItem(item), () => item.CanDeleteSavedFilter)
                };
                return item;
            }

            case CommandPaletteItemKind.Favorite:
            {
                var fav = candidate.Bookmark!;
                var descriptor = new CommandPaletteAssetDescriptor
                {
                    UniqueId = fav.UniqueId,
                    Name = fav.Name,
                    TypeName = fav.TypeName,
                    AssetType = TryParseClassId(fav.TypeName),
                    SourceFile = fav.SourceFile,
                    Container = fav.Container,
                    PathId = fav.PathId
                };
                var subtitle = BuildAssetSubtitle(fav.TypeName, fav.SourceFile, fav.Container, fav.Note);
                CommandPaletteItemViewModel item = null!;
                item = new CommandPaletteItemViewModel
                {
                    Kind = CommandPaletteItemKind.Favorite,
                    Title = string.IsNullOrWhiteSpace(fav.Name) ? $"PathID {fav.PathId}" : fav.Name,
                    Subtitle = subtitle,
                    BadgeText = "FAV",
                    RightHintText = fav.PathId != 0 ? $"#{fav.PathId.ToString(CultureInfo.InvariantCulture)}" : fav.TypeName,
                    Score = candidate.Score,
                    IsBookmarked = true,
                    AssetDescriptor = descriptor,
                    ToggleBookmarkCommand = new RelayCommand(() => ToggleBookmarkForItem(item), () => item.CanToggleBookmark)
                };
                return item;
            }

            case CommandPaletteItemKind.Recent:
            {
                var recent = candidate.Recent!;
                var descriptor = new CommandPaletteAssetDescriptor
                {
                    UniqueId = recent.UniqueId,
                    Name = recent.Name,
                    TypeName = recent.TypeName,
                    AssetType = TryParseClassId(recent.TypeName),
                    SourceFile = recent.SourceFile,
                    Container = recent.Container,
                    PathId = recent.PathId
                };
                var subtitle = BuildAssetSubtitle(recent.TypeName, recent.SourceFile, recent.Container, note: null);
                CommandPaletteItemViewModel item = null!;
                item = new CommandPaletteItemViewModel
                {
                    Kind = CommandPaletteItemKind.Recent,
                    Title = string.IsNullOrWhiteSpace(recent.Name) ? $"PathID {recent.PathId}" : recent.Name,
                    Subtitle = subtitle,
                    BadgeText = "RECENT",
                    RightHintText = recent.PathId != 0 ? $"#{recent.PathId.ToString(CultureInfo.InvariantCulture)}" : recent.TypeName,
                    Score = candidate.Score,
                    IsBookmarked = candidate.IsBookmarked,
                    AssetDescriptor = descriptor,
                    ToggleBookmarkCommand = new RelayCommand(() => ToggleBookmarkForItem(item), () => item.CanToggleBookmark)
                };
                return item;
            }

            default:
            {
                var asset = _assetSource.Materialize(candidate.AssetIndex);
                var subtitle = BuildAssetSubtitle(asset.TypeName, asset.SourceFile, asset.Container, note: null);
                CommandPaletteItemViewModel item = null!;
                item = new CommandPaletteItemViewModel
                {
                    Kind = CommandPaletteItemKind.Asset,
                    Title = string.IsNullOrWhiteSpace(asset.Name) ? $"PathID {asset.PathId}" : asset.Name,
                    Subtitle = subtitle,
                    BadgeText = "ASSET",
                    RightHintText = asset.PathId != 0 ? $"#{asset.PathId.ToString(CultureInfo.InvariantCulture)}" : asset.TypeName,
                    Score = candidate.Score,
                    IsBookmarked = candidate.IsBookmarked,
                    AssetDescriptor = asset,
                    ToggleBookmarkCommand = new RelayCommand(() => ToggleBookmarkForItem(item), () => item.CanToggleBookmark)
                };
                return item;
            }
        }
    }

    private int ScoreCommand(CommandPaletteCommandDescriptor cmd, string query, string[] tokens, int index)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Math.Max(1, 200 - index);
        }

        if (tokens.Length <= 1)
        {
            var titleScore = ScoreText(query.AsSpan(), (cmd.Title ?? string.Empty).AsSpan());
            var catScore = ScoreText(query.AsSpan(), (cmd.Category ?? string.Empty).AsSpan()) * 7 / 10;
            var kwScore = ScoreText(query.AsSpan(), (cmd.Keywords ?? string.Empty).AsSpan()) * 6 / 10;
            var descScore = ScoreText(query.AsSpan(), (cmd.Description ?? string.Empty).AsSpan()) * 5 / 10;
            return Math.Max(Math.Max(titleScore, catScore), Math.Max(kwScore, descScore));
        }

        var total = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var tokenSpan = tokens[i].AsSpan();
            var best = Math.Max(
                Math.Max(
                    ScoreText(tokenSpan, (cmd.Title ?? string.Empty).AsSpan()),
                    ScoreText(tokenSpan, (cmd.Category ?? string.Empty).AsSpan()) * 7 / 10),
                Math.Max(
                    ScoreText(tokenSpan, (cmd.Keywords ?? string.Empty).AsSpan()) * 6 / 10,
                    ScoreText(tokenSpan, (cmd.Description ?? string.Empty).AsSpan()) * 5 / 10));
            if (best <= 0)
            {
                return 0;
            }

            total += best;
        }

        return total / tokens.Length;
    }

    private int ScoreSavedFilter(SavedFilterQueryEntry filter, string query, string[] tokens, int index)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Math.Max(1, 220 - index);
        }

        if (tokens.Length <= 1)
        {
            var nameScore = ScoreText(query.AsSpan(), (filter.Name ?? string.Empty).AsSpan());
            var qScore = ScoreText(query.AsSpan(), (filter.QueryText ?? string.Empty).AsSpan()) * 7 / 10;
            var typeScore = ScoreText(query.AsSpan(), (filter.TypeFilter ?? string.Empty).AsSpan()) * 6 / 10;
            var contScore = ScoreText(query.AsSpan(), (filter.ContainerFilter ?? string.Empty).AsSpan()) * 6 / 10;
            return Math.Max(Math.Max(nameScore, qScore), Math.Max(typeScore, contScore));
        }

        var total = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var tokenSpan = tokens[i].AsSpan();
            var best = Math.Max(
                Math.Max(
                    ScoreText(tokenSpan, (filter.Name ?? string.Empty).AsSpan()),
                    ScoreText(tokenSpan, (filter.QueryText ?? string.Empty).AsSpan()) * 7 / 10),
                Math.Max(
                    ScoreText(tokenSpan, (filter.TypeFilter ?? string.Empty).AsSpan()) * 6 / 10,
                    ScoreText(tokenSpan, (filter.ContainerFilter ?? string.Empty).AsSpan()) * 6 / 10));
            if (best <= 0)
            {
                return 0;
            }

            total += best;
        }

        return total / tokens.Length;
    }

    private int ScoreBookmark(
        AssetBookmarkEntry bookmark,
        string query,
        string[] tokens,
        bool queryHasDigits,
        bool hasExactPathIdQuery,
        long exactPathId,
        int index)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Math.Max(1, 300 - index);
        }

        var baseScore = ScoreAssetFields(
            bookmark.Name,
            bookmark.TypeName,
            bookmark.SourceFile,
            bookmark.Container,
            bookmark.PathId,
            query.AsSpan(),
            tokens,
            queryHasDigits,
            hasExactPathIdQuery,
            exactPathId,
            queryHasDigits ? query : string.Empty);

        if (baseScore > 0)
        {
            return baseScore;
        }

        // Also match bookmark note and tags
        var noteScore = ScoreText(query.AsSpan(), (bookmark.Note ?? string.Empty).AsSpan()) * 6 / 10;
        var tagScore = 0;
        if (bookmark.Tags != null)
        {
            for (var i = 0; i < bookmark.Tags.Count; i++)
            {
                var candidate = ScoreText(query.AsSpan(), bookmark.Tags[i].AsSpan()) * 7 / 10;
                if (candidate > tagScore)
                {
                    tagScore = candidate;
                }
            }
        }

        return Math.Max(noteScore, tagScore);
    }

    private int ScoreRecent(
        RecentAssetEntry recent,
        string query,
        string[] tokens,
        bool queryHasDigits,
        bool hasExactPathIdQuery,
        long exactPathId,
        int index)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Math.Max(1, 260 - index);
        }

        var score = ScoreAssetFields(
            recent.Name,
            recent.TypeName,
            recent.SourceFile,
            recent.Container,
            recent.PathId,
            query.AsSpan(),
            tokens,
            queryHasDigits,
            hasExactPathIdQuery,
            exactPathId,
            queryHasDigits ? query : string.Empty);

        return score > 0 ? score + Math.Max(0, 50 - index) : 0;
    }

    private int ScoreAssetFast(
        int index,
        string name,
        string typeName,
        long pathId,
        ReadOnlySpan<char> querySpan,
        string[] tokens,
        bool queryHasDigits,
        bool hasExactPathIdQuery,
        long exactPathId,
        string pathIdNeedle)
    {
        if (tokens.Length <= 1)
        {
            var best = 0;
            if (hasExactPathIdQuery && pathId == exactPathId)
            {
                best = 1350;
            }
            else if (queryHasDigits && pathId != 0)
            {
                var pathScore = ScorePathId(pathId, pathIdNeedle);
                if (pathScore > best)
                {
                    best = pathScore;
                }
            }

            var nameScore = ScoreText(querySpan, name.AsSpan());
            if (nameScore > best)
            {
                best = nameScore;
            }

            if (best >= 800)
            {
                return best;
            }

            var typeScore = ScoreText(querySpan, typeName.AsSpan()) * 65 / 100;
            if (typeScore > best)
            {
                best = typeScore;
            }

            var container = _assetSource.GetContainer(index);
            if (!string.IsNullOrEmpty(container))
            {
                var contScore = ScoreText(querySpan, container.AsSpan()) * 65 / 100;
                if (contScore > best)
                {
                    best = contScore;
                }
            }

            var sourceFile = _assetSource.GetSourceFile(index);
            if (!string.IsNullOrEmpty(sourceFile))
            {
                var fileScore = ScoreText(querySpan, sourceFile.AsSpan()) * 55 / 100;
                if (fileScore > best)
                {
                    best = fileScore;
                }
            }

            return best;
        }

        return ScoreAssetFields(
            name,
            typeName,
            _assetSource.GetSourceFile(index),
            _assetSource.GetContainer(index),
            pathId,
            querySpan,
            tokens,
            queryHasDigits,
            hasExactPathIdQuery,
            exactPathId,
            pathIdNeedle);
    }

    private static int ScoreAssetFields(
        string? name,
        string? typeName,
        string? sourceFile,
        string? container,
        long pathId,
        ReadOnlySpan<char> querySpan,
        string[] tokens,
        bool queryHasDigits,
        bool hasExactPathIdQuery,
        long exactPathId,
        string pathIdNeedle)
    {
        if (tokens.Length <= 1)
        {
            var best = 0;
            if (hasExactPathIdQuery && pathId == exactPathId)
            {
                best = 1350;
            }
            else if (queryHasDigits && pathId != 0)
            {
                best = ScorePathId(pathId, pathIdNeedle);
            }

            var nameScore = ScoreText(querySpan, (name ?? string.Empty).AsSpan());
            if (nameScore > best)
            {
                best = nameScore;
            }

            var typeScore = ScoreText(querySpan, (typeName ?? string.Empty).AsSpan()) * 65 / 100;
            if (typeScore > best)
            {
                best = typeScore;
            }

            var contScore = ScoreText(querySpan, (container ?? string.Empty).AsSpan()) * 65 / 100;
            if (contScore > best)
            {
                best = contScore;
            }

            var fileScore = ScoreText(querySpan, (sourceFile ?? string.Empty).AsSpan()) * 55 / 100;
            if (fileScore > best)
            {
                best = fileScore;
            }

            return best;
        }

        var total = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var tokenSpan = token.AsSpan();
            var best = ScoreText(tokenSpan, (name ?? string.Empty).AsSpan());

            var typeScore = ScoreText(tokenSpan, (typeName ?? string.Empty).AsSpan()) * 7 / 10;
            if (typeScore > best)
            {
                best = typeScore;
            }

            var contScore = ScoreText(tokenSpan, (container ?? string.Empty).AsSpan()) * 65 / 100;
            if (contScore > best)
            {
                best = contScore;
            }

            var fileScore = ScoreText(tokenSpan, (sourceFile ?? string.Empty).AsSpan()) * 55 / 100;
            if (fileScore > best)
            {
                best = fileScore;
            }

            if (ContainsAsciiDigit(tokenSpan) && pathId != 0)
            {
                var pathScore = ScorePathId(pathId, token);
                if (pathScore > best)
                {
                    best = pathScore;
                }
            }

            if (best <= 0)
            {
                return 0;
            }

            total += best;
        }

        return total / tokens.Length;
    }

    internal static int ScorePathId(long pathId, string needle)
    {
        if (string.IsNullOrEmpty(needle))
        {
            return 0;
        }

        return ScorePathId(pathId, needle.AsSpan());
    }

    internal static int ScorePathId(long pathId, ReadOnlySpan<char> needle)
    {
        if (needle.IsEmpty)
        {
            return 0;
        }

        Span<char> buffer = stackalloc char[32];
        if (!pathId.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture))
        {
            return 0;
        }

        var text = buffer.Slice(0, written);
        if (text.Equals(needle, StringComparison.Ordinal))
        {
            return 1350;
        }

        if (text.StartsWith(needle, StringComparison.Ordinal))
        {
            return 850;
        }

        if (text.IndexOf(needle, StringComparison.Ordinal) >= 0)
        {
            return 600;
        }

        return 0;
    }

    internal static int ScoreAssetFieldsForScan(
        string? name,
        string? typeName,
        string? sourceFile,
        string? container,
        long pathId,
        ReadOnlySpan<char> querySpan,
        string[] tokens,
        bool queryHasDigits,
        bool hasExactPathIdQuery,
        long exactPathId,
        string pathIdNeedle)
        => ScoreAssetFields(name, typeName, sourceFile, container, pathId, querySpan, tokens, queryHasDigits, hasExactPathIdQuery, exactPathId, pathIdNeedle);

    private static bool MatchesAdvancedFilter(
        AssetAdvancedFilterSpec spec,
        string uniqueId,
        string name,
        string typeName,
        string sourceFile,
        string container,
        long pathId,
        long byteSize,
        bool isBookmarked,
        bool isModified)
    {
        var target = new AssetFilterTarget(
            uniqueId,
            name,
            typeName,
            sourceFile,
            container,
            pathId,
            byteSize,
            isBookmarked,
            isModified);

        return AssetAdvancedFilterEngine.Matches(spec, target);
    }

    private static bool LooksLikeAdvancedAssetFilter(string trimmed)
    {
        if (trimmed.Contains('"')
            || ContainsFilterPrefix(trimmed, "type:")
            || ContainsFilterPrefix(trimmed, "t:")
            || ContainsFilterPrefix(trimmed, "file:")
            || ContainsFilterPrefix(trimmed, "source:")
            || ContainsFilterPrefix(trimmed, "f:")
            || ContainsFilterPrefix(trimmed, "container:")
            || ContainsFilterPrefix(trimmed, "path:")
            || ContainsFilterPrefix(trimmed, "c:")
            || ContainsFilterPrefix(trimmed, "pathid:")
            || ContainsFilterPrefix(trimmed, "pid:")
            || ContainsFilterPrefix(trimmed, "minsize:")
            || ContainsFilterPrefix(trimmed, "min:")
            || ContainsFilterPrefix(trimmed, "maxsize:")
            || ContainsFilterPrefix(trimmed, "max:")
            || ContainsFilterPrefix(trimmed, "fav:")
            || ContainsFilterPrefix(trimmed, "favorite:")
            || ContainsFilterPrefix(trimmed, "bookmarked:")
            || ContainsFilterPrefix(trimmed, "bookmark:")
            || ContainsFilterPrefix(trimmed, "mod:")
            || ContainsFilterPrefix(trimmed, "modified:")
            || ContainsFilterPrefix(trimmed, "edited:"))
        {
            return true;
        }

        if (trimmed.StartsWith('-') && trimmed.Length > 1 && !char.IsWhiteSpace(trimmed[1]))
        {
            return true;
        }

        return trimmed.Contains(" -", StringComparison.Ordinal);
    }

    private static bool ContainsFilterPrefix(string text, string prefix)
    {
        var span = text.AsSpan();
        var prefixSpan = prefix.AsSpan();
        var searchStart = 0;

        while (searchStart < span.Length)
        {
            var found = span.Slice(searchStart).IndexOf(prefixSpan, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var index = searchStart + found;
            if (index == 0)
            {
                return true;
            }

            var prev = span[index - 1];
            if (char.IsWhiteSpace(prev))
            {
                return true;
            }

            if (prev == '-' && (index == 1 || char.IsWhiteSpace(span[index - 2])))
            {
                return true;
            }

            searchStart = index + 1;
        }

        return false;
    }

    private static (CommandPaletteScope Scope, string Term) ResolveScopeAndTerm(string? rawQuery, CommandPaletteScope selectedScope)
    {
        if (string.IsNullOrEmpty(rawQuery))
        {
            return (selectedScope, string.Empty);
        }

        var trimmedStart = rawQuery.TrimStart();
        if (trimmedStart.Length == 0)
        {
            return (selectedScope, string.Empty);
        }

        return trimmedStart[0] switch
        {
            '>' => (CommandPaletteScope.Commands, trimmedStart[1..].TrimStart()),
            '*' => (CommandPaletteScope.Favorites, trimmedStart[1..].TrimStart()),
            '#' => (CommandPaletteScope.Recent, trimmedStart[1..].TrimStart()),
            '@' => (CommandPaletteScope.SavedFilters, trimmedStart[1..].TrimStart()),
            _ => (selectedScope, trimmedStart)
        };
    }

    private static string StripScopePrefix(string? rawQuery)
    {
        if (string.IsNullOrEmpty(rawQuery))
        {
            return string.Empty;
        }

        var trimmedStart = rawQuery.TrimStart();
        if (trimmedStart.Length > 0 && trimmedStart[0] is '>' or '*' or '#' or '@')
        {
            return trimmedStart[1..].TrimStart();
        }

        return rawQuery;
    }

    private static string[] SplitQueryTokens(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool ContainsAsciiDigit(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (ch >= '0' && ch <= '9')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSubsequenceIgnoreCase(ReadOnlySpan<char> query, ReadOnlySpan<char> candidate)
    {
        var qi = 0;
        var qChar = ToLowerFast(query[0]);

        for (var ci = 0; ci < candidate.Length; ci++)
        {
            if (ToLowerFast(candidate[ci]) == qChar)
            {
                qi++;
                if (qi == query.Length)
                {
                    return true;
                }

                qChar = ToLowerFast(query[qi]);
            }
        }

        return false;
    }

    private static int ScoreSubsequenceBoundaryAware(ReadOnlySpan<char> query, ReadOnlySpan<char> candidate)
    {
        var score = 180;
        var prevMatchIndex = -1;
        var consecutiveRun = 0;
        var ci = 0;

        for (var qi = 0; qi < query.Length; qi++)
        {
            var target = ToLowerFast(query[qi]);
            var remainingNeeded = query.Length - qi - 1;
            var maxSearchIndex = candidate.Length - remainingNeeded - 1;

            var matchedIndex = -1;
            var fallbackIndex = -1;

            for (var probe = ci; probe <= maxSearchIndex; probe++)
            {
                if (ToLowerFast(candidate[probe]) != target)
                {
                    continue;
                }

                if (fallbackIndex < 0)
                {
                    fallbackIndex = probe;
                }

                // Prefer immediate consecutive match or a word-boundary match.
                if (probe == prevMatchIndex + 1 || IsWordBoundary(candidate, probe))
                {
                    // Ensure remaining query characters still fit after probe.
                    if (remainingNeeded == 0 || IsSubsequenceIgnoreCase(query[(qi + 1)..], candidate[(probe + 1)..]))
                    {
                        matchedIndex = probe;
                        break;
                    }
                }
            }

            if (matchedIndex < 0)
            {
                matchedIndex = fallbackIndex;
            }

            if (matchedIndex < 0)
            {
                return 0;
            }

            if (matchedIndex == prevMatchIndex + 1)
            {
                consecutiveRun++;
                score += 24 + Math.Min(20, consecutiveRun * 4);
            }
            else
            {
                consecutiveRun = 0;
                if (prevMatchIndex >= 0)
                {
                    var gap = matchedIndex - prevMatchIndex - 1;
                    score -= Math.Min(24, gap * 2);
                }
            }

            if (IsWordBoundary(candidate, matchedIndex))
            {
                score += 36;
            }

            if (matchedIndex == 0)
            {
                score += 25;
            }

            prevMatchIndex = matchedIndex;
            ci = matchedIndex + 1;
        }

        // Slight preference for shorter candidates on equal subsequence match quality.
        score -= Math.Min(45, (candidate.Length - query.Length) / 2);
        return Math.Max(40, Math.Min(490, score));
    }

    private static bool IsWordBoundary(ReadOnlySpan<char> text, int index)
    {
        if (index <= 0)
        {
            return true;
        }

        var prev = text[index - 1];
        if (prev is ' ' or '_' or '-' or '/' or '\\' or '.' or ':' or '(' or '[')
        {
            return true;
        }

        var curr = text[index];
        return char.IsLower(prev) && char.IsUpper(curr);
    }

    private static char ToLowerFast(char ch)
    {
        if (ch >= 'A' && ch <= 'Z')
        {
            return (char)(ch + ('a' - 'A'));
        }

        return ch < 128 ? ch : char.ToLowerInvariant(ch);
    }

    private static void PushBounded(
        PriorityQueue<ScoredCandidate, HeapKey> heap,
        ScoredCandidate candidate,
        int limit)
    {
        var key = new HeapKey(candidate.Score, candidate.Sequence);
        if (heap.Count < limit)
        {
            heap.Enqueue(candidate, key);
            return;
        }

        if (heap.TryPeek(out _, out var worst) && key.CompareTo(worst) > 0)
        {
            heap.DequeueEnqueue(candidate, key);
        }
    }

    private static string BuildAssetSubtitle(string? typeName, string? sourceFile, string? container, string? note)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            parts.Add(typeName.Trim());
        }

        if (!string.IsNullOrWhiteSpace(sourceFile))
        {
            parts.Add(sourceFile.Trim());
        }

        if (!string.IsNullOrWhiteSpace(container))
        {
            parts.Add(container.Trim());
        }

        if (!string.IsNullOrWhiteSpace(note))
        {
            parts.Add($"Note: {note.Trim()}");
        }

        return parts.Count > 0 ? string.Join(" • ", parts) : "Asset";
    }

    private static string BuildSavedFilterSubtitle(SavedFilterQueryEntry filter)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(filter.QueryText))
        {
            parts.Add($"Query: {filter.QueryText}");
        }

        if (!string.IsNullOrWhiteSpace(filter.TypeFilter))
        {
            parts.Add($"Type: {filter.TypeFilter}");
        }

        if (!string.IsNullOrWhiteSpace(filter.ContainerFilter))
        {
            parts.Add($"Container: {filter.ContainerFilter}");
        }

        if (filter.FavoritesOnly)
        {
            parts.Add("Favorites");
        }

        if (filter.ModifiedOnly)
        {
            parts.Add("Modified");
        }

        if (filter.UseRegex)
        {
            parts.Add("Regex");
        }

        return parts.Count > 0 ? string.Join(" • ", parts) : "Saved asset filter";
    }

    private static string BuildStatusSummary(CommandPaletteScope scope, int shown, int matchedTotal, bool hasTerm)
    {
        if (shown == 0)
        {
            return hasTerm
                ? $"No matches in {scope} for current query."
                : $"No items available in {scope}.";
        }

        if (matchedTotal > shown)
        {
            return $"Showing top {shown} of {matchedTotal.ToString("N0", CultureInfo.InvariantCulture)} matches ({scope}).";
        }

        return $"{shown} item(s) in {scope}.";
    }

    private static ClassIDType TryParseClassId(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return ClassIDType.UnknownType;
        }

        var trimmed = typeName.Trim();
        var spaceIndex = trimmed.IndexOf(' ');
        if (spaceIndex > 0)
        {
            trimmed = trimmed[..spaceIndex];
        }

        return Enum.TryParse<ClassIDType>(trimmed, ignoreCase: true, out var parsed)
            ? parsed
            : ClassIDType.UnknownType;
    }

    private readonly struct HeapKey : IComparable<HeapKey>
    {
        public readonly int Score;
        public readonly int Sequence;

        public HeapKey(int score, int sequence)
        {
            Score = score;
            Sequence = sequence;
        }

        // Smaller score is worse (dequeued first from min-heap); on equal score, larger sequence is worse.
        public int CompareTo(HeapKey other)
        {
            var cmp = Score.CompareTo(other.Score);
            return cmp != 0 ? cmp : other.Sequence.CompareTo(Sequence);
        }
    }

    private readonly struct ScoredCandidate
    {
        public CommandPaletteItemKind Kind { get; init; }
        public int Score { get; init; }
        public int Sequence { get; init; }
        public int AssetIndex { get; init; }
        public bool IsBookmarked { get; init; }
        public CommandPaletteCommandDescriptor? Command { get; init; }
        public AssetBookmarkEntry? Bookmark { get; init; }
        public RecentAssetEntry? Recent { get; init; }
        public SavedFilterQueryEntry? SavedFilter { get; init; }

        public static ScoredCandidate FromCommand(CommandPaletteCommandDescriptor command, int score, int sequence)
            => new() { Kind = CommandPaletteItemKind.Command, Command = command, Score = score, Sequence = sequence };

        public static ScoredCandidate FromBookmark(AssetBookmarkEntry bookmark, int score, int sequence)
            => new() { Kind = CommandPaletteItemKind.Favorite, Bookmark = bookmark, IsBookmarked = true, Score = score, Sequence = sequence };

        public static ScoredCandidate FromRecent(RecentAssetEntry recent, bool isBookmarked, int score, int sequence)
            => new() { Kind = CommandPaletteItemKind.Recent, Recent = recent, IsBookmarked = isBookmarked, Score = score, Sequence = sequence };

        public static ScoredCandidate FromSavedFilter(SavedFilterQueryEntry filter, int score, int sequence)
            => new() { Kind = CommandPaletteItemKind.SavedFilter, SavedFilter = filter, Score = score, Sequence = sequence };

        public static ScoredCandidate FromAssetIndex(int assetIndex, bool isBookmarked, int score, int sequence)
            => new() { Kind = CommandPaletteItemKind.Asset, AssetIndex = assetIndex, IsBookmarked = isBookmarked, Score = score, Sequence = sequence };
    }
}
