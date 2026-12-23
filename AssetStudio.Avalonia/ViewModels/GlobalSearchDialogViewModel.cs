using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum GlobalSearchDialogMode
    {
        GlobalAssetSearch = 0,
        SemanticUsageGraph = 1
    }

    public sealed class GlobalSearchResultItem
    {
        public string AssetUniqueId { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Container { get; init; } = string.Empty;
        public string SourceFile { get; init; } = string.Empty;
        public string OriginalPath { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public string MatchReason { get; init; } = string.Empty;
        public long PathId { get; init; }
        public long ByteSize { get; init; }
        public long MatchByteOffset { get; init; } = -1;

        public string PathIdText => PathId != 0
            ? PathId.ToString(CultureInfo.InvariantCulture)
            : "-";

        public bool IsNavigable => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;
    }

    public sealed class GlobalSearchDialogViewModel : ViewModelBase, IDisposable
    {
        private static readonly string[] TypeFilterChoices =
        {
            "All Types",
            "Texture2D",
            "Sprite",
            "Material",
            "Shader",
            "Mesh",
            "GameObject",
            "AnimationClip",
            "Avatar",
            "Animator",
            "AudioClip",
            "TextAsset",
            "MonoBehaviour",
            "MonoScript",
            "Font",
            "VideoClip",
            "TerrainData"
        };

        private static readonly string[] GraphQueryKindChoices =
        {
            "Auto (by Asset Type)",
            "Shader -> Materials",
            "Texture -> Materials & Models",
            "Material -> Meshes & Models",
            "Avatar / Rig -> AnimationClips"
        };

        private readonly ProjectIndex? _projectIndex;
        private readonly AssetsManager? _assetsManager;
        private readonly SQLiteProjectIndexCache? _sqliteCache;
        private readonly string? _folderPath;
        private readonly string? _signature;
        private readonly Func<GlobalSearchQuery, CancellationToken, GlobalSearchResult>? _searchRunner;
        private readonly BulkObservableCollection<GlobalSearchResultItem> _results;
        private readonly AsyncRelayCommand _executeQueryCommand;
        private readonly AsyncRelayCommand _loadMoreCommand;
        private readonly RelayCommand _cancelQueryCommand;
        private readonly RelayCommand _clearCommand;
        private readonly RelayCommand _goToSelectedCommand;
        private readonly AsyncRelayCommand _inspectSelectedUsageCommand;
        private readonly RelayCommand _switchToSearchModeCommand;
        private readonly RelayCommand _switchToGraphModeCommand;
        private readonly RelayCommand _closeCommand;

        private GlobalSearchDialogMode _selectedMode = GlobalSearchDialogMode.GlobalAssetSearch;
        private string _queryText = string.Empty;
        private bool _useRegex;
        private bool _searchTextAssetContents;
        private int _selectedTypeFilterIndex;
        private string _graphQueryInput = string.Empty;
        private ClassIDType _graphTargetType = ClassIDType.UnknownType;
        private string _graphTargetName = string.Empty;
        private int _selectedGraphQueryKindIndex;
        private bool _isBusy;
        private string _statusText = "Enter a query (text, pathid:123, guid:hex, type:Material, file:bundle, -exclude).";
        private string _errorText = string.Empty;
        private GlobalSearchCoverage _lastSearchCoverage = GlobalSearchCoverage.Empty;
        private string _coverageBadgeText = string.Empty;
        private string _coverageDetailsText = string.Empty;
        private string _notExaminedText = string.Empty;
        private GlobalSearchResultItem? _selectedResult;
        private CancellationTokenSource? _activeQueryCts;
        private long _queryGeneration;
        private int _currentMaxResults = GlobalSearchQuery.DefaultMaxResults;
        private bool _canLoadMore;
        private bool _disposed;

        // Context preservation when toggling between Global Asset Search and Semantic Usage Graph
        private List<GlobalSearchResultItem>? _savedSearchResults;
        private GlobalSearchResultItem? _savedSearchSelectedResult;
        private string? _savedSearchStatusText;
        private GlobalSearchCoverage? _savedSearchCoverage;
        private bool _savedCanLoadMore;
        private int _savedCurrentMaxResults = GlobalSearchQuery.DefaultMaxResults;

        public GlobalSearchDialogViewModel()
            : this(projectIndex: null, assetsManager: null, sqliteCache: null, folderPath: null, signature: null)
        {
        }

        public GlobalSearchDialogViewModel(
            ProjectIndex? projectIndex,
            AssetsManager? assetsManager = null,
            SQLiteProjectIndexCache? sqliteCache = null,
            string? folderPath = null,
            string? signature = null,
            Func<GlobalSearchQuery, CancellationToken, GlobalSearchResult>? searchRunner = null)
        {
            _projectIndex = projectIndex;
            _assetsManager = assetsManager;
            _sqliteCache = sqliteCache;
            _folderPath = folderPath;
            _signature = signature;
            _searchRunner = searchRunner;

            _results = new BulkObservableCollection<GlobalSearchResultItem>();

            _executeQueryCommand = new AsyncRelayCommand(ExecuteQueryInternalAsync, allowConcurrentExecutions: true);
            _loadMoreCommand = new AsyncRelayCommand(LoadMoreResultsAsync, () => IsSearchMode && CanLoadMore && !IsBusy);
            _cancelQueryCommand = new RelayCommand(CancelQuery, () => IsBusy);
            _clearCommand = new RelayCommand(Clear);
            _goToSelectedCommand = new RelayCommand(GoToSelected, () => SelectedResult?.IsNavigable == true);
            _inspectSelectedUsageCommand = new AsyncRelayCommand(InspectSelectedUsageAsync, () => SelectedResult != null && !string.IsNullOrWhiteSpace(SelectedResult.AssetUniqueId));
            _switchToSearchModeCommand = new RelayCommand(() => SelectedMode = GlobalSearchDialogMode.GlobalAssetSearch);
            _switchToGraphModeCommand = new RelayCommand(() => SelectedMode = GlobalSearchDialogMode.SemanticUsageGraph);
            _closeCommand = new RelayCommand(Close);
        }

        public event Action<string>? NavigateToAssetRequested;
        public event Action<GlobalSearchResultItem>? NavigateToResultRequested;
        public event Action? RequestClose;

        public string DialogTitle => "Global Project Search & Usage Graph";

        public string QuerySyntaxHint => "Syntax: text, pathid:123, guid:abc123, type:Material, file:sharedassets, -exclude";

        public IReadOnlyList<string> TypeFilterOptions => TypeFilterChoices;

        public IReadOnlyList<string> GraphQueryKindOptions => GraphQueryKindChoices;

        public ObservableCollection<GlobalSearchResultItem> Results => _results;

        public GlobalSearchDialogMode SelectedMode
        {
            get => _selectedMode;
            set
            {
                var previous = _selectedMode;
                if (SetProperty(ref _selectedMode, value))
                {
                    Interlocked.Increment(ref _queryGeneration);
                    CancelActiveQueryNoThrow();
                    IsBusy = false;

                    if (previous == GlobalSearchDialogMode.GlobalAssetSearch
                        && value == GlobalSearchDialogMode.SemanticUsageGraph)
                    {
                        SaveSearchContextSnapshot();
                        CanLoadMore = false;
                    }
                    else if (previous == GlobalSearchDialogMode.SemanticUsageGraph
                        && value == GlobalSearchDialogMode.GlobalAssetSearch)
                    {
                        RestoreSearchContextSnapshot();
                    }

                    OnPropertyChanged(nameof(SelectedModeIndex));
                    OnPropertyChanged(nameof(IsSearchMode));
                    OnPropertyChanged(nameof(IsGraphMode));
                    OnPropertyChanged(nameof(ExecuteButtonText));
                    OnPropertyChanged(nameof(IsSearchCoverageVisible));
                    _loadMoreCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public int SelectedModeIndex
        {
            get => (int)_selectedMode;
            set => SelectedMode = value == (int)GlobalSearchDialogMode.SemanticUsageGraph
                ? GlobalSearchDialogMode.SemanticUsageGraph
                : GlobalSearchDialogMode.GlobalAssetSearch;
        }

        public bool IsSearchMode => _selectedMode == GlobalSearchDialogMode.GlobalAssetSearch;
        public bool IsGraphMode => _selectedMode == GlobalSearchDialogMode.SemanticUsageGraph;

        public string ExecuteButtonText => IsGraphMode ? "Query Graph" : "Search";

        public string QueryText
        {
            get => _queryText;
            set => SetProperty(ref _queryText, value ?? string.Empty);
        }

        public bool UseRegex
        {
            get => _useRegex;
            set => SetProperty(ref _useRegex, value);
        }

        public bool SearchTextAssetContents
        {
            get => _searchTextAssetContents;
            set => SetProperty(ref _searchTextAssetContents, value);
        }

        public int SelectedTypeFilterIndex
        {
            get => _selectedTypeFilterIndex;
            set
            {
                var clamped = Math.Clamp(value, 0, TypeFilterChoices.Length - 1);
                if (SetProperty(ref _selectedTypeFilterIndex, clamped))
                {
                    OnPropertyChanged(nameof(SelectedTypeFilter));
                }
            }
        }

        public ClassIDType? SelectedTypeFilter
        {
            get
            {
                if (_selectedTypeFilterIndex <= 0 || _selectedTypeFilterIndex >= TypeFilterChoices.Length)
                {
                    return null;
                }

                return Enum.TryParse<ClassIDType>(TypeFilterChoices[_selectedTypeFilterIndex], ignoreCase: true, out var parsed)
                    ? parsed
                    : null;
            }
        }

        public string GraphQueryInput
        {
            get => _graphQueryInput;
            set => SetProperty(ref _graphQueryInput, value ?? string.Empty);
        }

        public ClassIDType GraphTargetType
        {
            get => _graphTargetType;
            set => SetProperty(ref _graphTargetType, value);
        }

        public string GraphTargetName
        {
            get => _graphTargetName;
            set => SetProperty(ref _graphTargetName, value ?? string.Empty);
        }

        public int SelectedGraphQueryKindIndex
        {
            get => _selectedGraphQueryKindIndex;
            set => SetProperty(ref _selectedGraphQueryKindIndex, Math.Clamp(value, 0, GraphQueryKindChoices.Length - 1));
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    _cancelQueryCommand.NotifyCanExecuteChanged();
                    _loadMoreCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public GlobalSearchCoverage LastSearchCoverage
        {
            get => _lastSearchCoverage;
            private set
            {
                if (SetProperty(ref _lastSearchCoverage, value ?? GlobalSearchCoverage.Empty))
                {
                    CoverageBadgeText = _lastSearchCoverage.BadgeText;
                    CoverageDetailsText = _lastSearchCoverage.DetailsText;
                    NotExaminedText = _lastSearchCoverage.NotExaminedScopes.Count > 0
                        ? "Not examined: " + string.Join("; ", _lastSearchCoverage.NotExaminedScopes)
                        : string.Empty;
                    OnPropertyChanged(nameof(HasCoverageInfo));
                    OnPropertyChanged(nameof(IsSearchCoverageVisible));
                    OnPropertyChanged(nameof(IsPartialCoverage));
                }
            }
        }

        public string CoverageBadgeText
        {
            get => _coverageBadgeText;
            private set => SetProperty(ref _coverageBadgeText, value ?? string.Empty);
        }

        public string CoverageDetailsText
        {
            get => _coverageDetailsText;
            private set => SetProperty(ref _coverageDetailsText, value ?? string.Empty);
        }

        public string NotExaminedText
        {
            get => _notExaminedText;
            private set => SetProperty(ref _notExaminedText, value ?? string.Empty);
        }

        public bool HasCoverageInfo => !string.IsNullOrWhiteSpace(_coverageBadgeText);
        public bool IsSearchCoverageVisible => IsSearchMode && HasCoverageInfo;
        public bool IsPartialCoverage => _lastSearchCoverage.IsPartial;

        public string ErrorText
        {
            get => _errorText;
            private set
            {
                if (SetProperty(ref _errorText, value))
                {
                    OnPropertyChanged(nameof(HasError));
                }
            }
        }

        public bool HasError => !string.IsNullOrWhiteSpace(_errorText);

        public bool HasNoResults => _results.Count == 0;

        public bool CanLoadMore
        {
            get => _canLoadMore;
            private set
            {
                if (SetProperty(ref _canLoadMore, value))
                {
                    _loadMoreCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public GlobalSearchResultItem? SelectedResult
        {
            get => _selectedResult;
            set
            {
                if (SetProperty(ref _selectedResult, value))
                {
                    _goToSelectedCommand.NotifyCanExecuteChanged();
                    _inspectSelectedUsageCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public AsyncRelayCommand ExecuteQueryCommand => _executeQueryCommand;
        public AsyncRelayCommand LoadMoreCommand => _loadMoreCommand;
        public RelayCommand CancelQueryCommand => _cancelQueryCommand;
        public RelayCommand ClearCommand => _clearCommand;
        public RelayCommand GoToSelectedCommand => _goToSelectedCommand;
        public AsyncRelayCommand InspectSelectedUsageCommand => _inspectSelectedUsageCommand;
        public RelayCommand SwitchToSearchModeCommand => _switchToSearchModeCommand;
        public RelayCommand SwitchToGraphModeCommand => _switchToGraphModeCommand;
        public RelayCommand CloseCommand => _closeCommand;

        public void ConfigureGraphUsageForAsset(string assetUniqueId, ClassIDType assetType, string? assetName)
        {
            SelectedMode = GlobalSearchDialogMode.SemanticUsageGraph;
            GraphQueryInput = assetUniqueId?.Trim() ?? string.Empty;
            GraphTargetType = assetType;
            GraphTargetName = string.IsNullOrWhiteSpace(assetName) ? GraphQueryInput : assetName.Trim();
            SelectedGraphQueryKindIndex = 0; // Auto by Asset Type
            ErrorText = string.Empty;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _queryGeneration);
            CancelActiveQueryNoThrow();
        }

        private Task ExecuteQueryInternalAsync(CancellationToken commandToken)
        {
            return RunQueryAsync(commandToken, GlobalSearchQuery.DefaultMaxResults);
        }

        private Task LoadMoreResultsAsync(CancellationToken commandToken)
        {
            if (!IsSearchMode || !CanLoadMore)
            {
                return Task.CompletedTask;
            }

            var nextLimit = _currentMaxResults <= int.MaxValue - GlobalSearchQuery.DefaultMaxResults
                ? _currentMaxResults + GlobalSearchQuery.DefaultMaxResults
                : int.MaxValue;
            return RunQueryAsync(commandToken, nextLimit);
        }

        private async Task RunQueryAsync(CancellationToken commandToken, int maxResults)
        {
            if (_disposed)
            {
                return;
            }

            var startedMode = SelectedMode;
            var generation = Interlocked.Increment(ref _queryGeneration);
            CancelActiveQueryNoThrow();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(commandToken);
            _activeQueryCts = cts;
            IsBusy = true;
            ErrorText = string.Empty;
            CanLoadMore = false;

            try
            {
                if (startedMode == GlobalSearchDialogMode.GlobalAssetSearch)
                {
                    await ExecuteGlobalSearchAsync(cts, cts.Token, generation, startedMode, maxResults);
                }
                else
                {
                    await ExecuteGraphUsageAsync(cts, cts.Token, generation, startedMode);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_disposed
                    && startedMode == SelectedMode
                    && generation == Volatile.Read(ref _queryGeneration)
                    && ReferenceEquals(_activeQueryCts, cts))
                {
                    StatusText = "Query cancelled.";
                    if (startedMode == GlobalSearchDialogMode.GlobalAssetSearch)
                    {
                        LastSearchCoverage = new GlobalSearchCoverage
                        {
                            Status = GlobalSearchCoverageStatus.Cancelled,
                            WasCancelled = true,
                            IndexedAssetsCount = _projectIndex?.Count ?? 0,
                            BadgeText = "Coverage: Cancelled (Partial)",
                            NotExaminedScopes = new[] { "Search cancelled before completion" },
                            DetailsText = "Status: Cancelled before search finished."
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_disposed
                    && startedMode == SelectedMode
                    && generation == Volatile.Read(ref _queryGeneration)
                    && ReferenceEquals(_activeQueryCts, cts))
                {
                    ErrorText = ex.Message;
                    StatusText = $"Query failed: {ex.Message}";
                }
            }
            finally
            {
                if (ReferenceEquals(_activeQueryCts, cts))
                {
                    _activeQueryCts = null;
                    IsBusy = false;
                }

                cts.Dispose();
            }
        }

        private async Task ExecuteGlobalSearchAsync(
            CancellationTokenSource cts,
            CancellationToken ct,
            long generation,
            GlobalSearchDialogMode startedMode,
            int maxResults)
        {
            var query = new GlobalSearchQuery
            {
                QueryText = _queryText,
                TypeFilter = SelectedTypeFilter,
                UseRegex = _useRegex,
                SearchTextAssetContents = _searchTextAssetContents,
                MaxResults = maxResults,
                UnlimitedResults = maxResults == int.MaxValue,
                ReturnPartialOnCancellation = true
            };

            StatusText = "Searching project assets...";
            var (result, items) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var searchResult = _searchRunner != null
                    ? _searchRunner(query, ct)
                    : GlobalProjectQueryService.SearchAssets(
                        query,
                        _projectIndex,
                        _assetsManager,
                        _sqliteCache,
                        _folderPath,
                        _signature,
                        ct);

                if (!string.IsNullOrWhiteSpace(searchResult.ErrorMessage) || searchResult.Hits.Count == 0)
                {
                    return (searchResult, (IReadOnlyList<GlobalSearchResultItem>)Array.Empty<GlobalSearchResultItem>());
                }

                var list = new List<GlobalSearchResultItem>(searchResult.Hits.Count);
                for (var i = 0; i < searchResult.Hits.Count; i++)
                {
                    var hit = searchResult.Hits[i];
                    list.Add(new GlobalSearchResultItem
                    {
                        AssetUniqueId = hit.AssetUniqueId,
                        AssetType = hit.AssetType,
                        TypeName = hit.TypeName,
                        Name = hit.Name,
                        Container = hit.Container,
                        SourceFile = hit.SerializedFileName,
                        OriginalPath = hit.OriginalPath,
                        Detail = hit.Detail,
                        MatchReason = hit.MatchReason,
                        PathId = hit.PathId,
                        ByteSize = hit.ByteSize,
                        MatchByteOffset = hit.MatchByteOffset
                    });
                }

                return (searchResult, (IReadOnlyList<GlobalSearchResultItem>)list);
            }, ct);

            if (_disposed
                || startedMode != SelectedMode
                || generation != Volatile.Read(ref _queryGeneration)
                || !ReferenceEquals(_activeQueryCts, cts))
            {
                return;
            }

            if (ct.IsCancellationRequested && !result.WasCancelled)
            {
                StatusText = "Query cancelled.";
                return;
            }

            SelectedResult = null;

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                _results.ReplaceAll(Array.Empty<GlobalSearchResultItem>());
                ErrorText = result.ErrorMessage;
                StatusText = result.ErrorMessage;
                LastSearchCoverage = GlobalSearchCoverage.Empty;
                CanLoadMore = false;
                OnPropertyChanged(nameof(HasNoResults));
                return;
            }

            if (!result.WasCancelled)
            {
                _currentMaxResults = maxResults;
            }

            _results.ReplaceAll(items);
            LastSearchCoverage = result.Coverage;
            CanLoadMore = result.IsTruncated && !result.WasCancelled;
            StatusText = result.Summary;
            OnPropertyChanged(nameof(HasNoResults));
        }

        private async Task ExecuteGraphUsageAsync(
            CancellationTokenSource cts,
            CancellationToken ct,
            long generation,
            GlobalSearchDialogMode startedMode)
        {
            var input = _graphQueryInput.Trim();
            if (string.IsNullOrWhiteSpace(input))
            {
                _results.ReplaceAll(Array.Empty<GlobalSearchResultItem>());
                SelectedResult = null;
                CanLoadMore = false;
                StatusText = "Enter an Asset UniqueID or Shader name to query the Semantic Usage Graph.";
                OnPropertyChanged(nameof(HasNoResults));
                return;
            }

            var modeIdx = _selectedGraphQueryKindIndex;
            var targetType = _graphTargetType;
            var targetName = _graphTargetName;

            StatusText = "Querying semantic usage graph...";
            var (usage, items) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var graphResult = (_sqliteCache == null || string.IsNullOrWhiteSpace(_folderPath) || string.IsNullOrWhiteSpace(_signature))
                    ? GlobalProjectQueryService.FindWhoUsesAsset(_sqliteCache, _folderPath, _signature, input, targetType, targetName)
                    : modeIdx switch
                    {
                        1 => _sqliteCache.FindMaterialsUsingShader(_folderPath, _signature, input, ct),
                        2 => _sqliteCache.FindUsagesOfTexture(_folderPath, _signature, input, ct),
                        3 => _sqliteCache.FindModelsUsingMaterial(_folderPath, _signature, input, ct),
                        4 => _sqliteCache.FindAnimationsForAvatarOrRig(_folderPath, _signature, input, ct),
                        _ => _sqliteCache.GetAssetUsageSummary(_folderPath, _signature, input, targetType, targetName, ct)
                    };

                ct.ThrowIfCancellationRequested();
                if (graphResult.Items.Count == 0)
                {
                    return (graphResult, (IReadOnlyList<GlobalSearchResultItem>)Array.Empty<GlobalSearchResultItem>());
                }

                var list = new List<GlobalSearchResultItem>(graphResult.Items.Count);
                for (var i = 0; i < graphResult.Items.Count; i++)
                {
                    var item = graphResult.Items[i];
                    var detailText = string.IsNullOrWhiteSpace(item.Detail)
                        ? item.Relation
                        : $"{item.Relation} — {item.Detail}";
                    list.Add(new GlobalSearchResultItem
                    {
                        AssetUniqueId = item.AssetUniqueId,
                        AssetType = item.AssetType,
                        TypeName = item.TypeName,
                        Name = item.Name,
                        Container = item.Relation,
                        SourceFile = item.SerializedFileName,
                        OriginalPath = item.OriginalPath,
                        Detail = detailText,
                        MatchReason = graphResult.QueryKind,
                        PathId = item.PathId
                    });
                }

                return (graphResult, (IReadOnlyList<GlobalSearchResultItem>)list);
            }, ct);

            if (_disposed
                || startedMode != SelectedMode
                || ct.IsCancellationRequested
                || generation != Volatile.Read(ref _queryGeneration)
                || !ReferenceEquals(_activeQueryCts, cts))
            {
                return;
            }

            SelectedResult = null;
            _results.ReplaceAll(items);
            CanLoadMore = false;
            StatusText = usage.Summary;
            OnPropertyChanged(nameof(HasNoResults));
        }

        private async Task InspectSelectedUsageAsync()
        {
            var selected = SelectedResult;
            if (selected == null || string.IsNullOrWhiteSpace(selected.AssetUniqueId))
            {
                return;
            }

            ConfigureGraphUsageForAsset(selected.AssetUniqueId, selected.AssetType, selected.Name);
            await ExecuteQueryCommand.ExecuteAsync();
        }

        private void Clear()
        {
            Interlocked.Increment(ref _queryGeneration);
            CancelActiveQueryNoThrow();
            IsBusy = false;
            CanLoadMore = false;
            _currentMaxResults = GlobalSearchQuery.DefaultMaxResults;
            if (IsSearchMode)
            {
                QueryText = string.Empty;
                SelectedTypeFilterIndex = 0;
                LastSearchCoverage = GlobalSearchCoverage.Empty;
                _savedSearchResults = null;
                _savedSearchSelectedResult = null;
                _savedSearchStatusText = null;
                _savedSearchCoverage = null;
                _savedCanLoadMore = false;
                _savedCurrentMaxResults = GlobalSearchQuery.DefaultMaxResults;
            }
            else
            {
                GraphQueryInput = string.Empty;
                GraphTargetType = ClassIDType.UnknownType;
                GraphTargetName = string.Empty;
                SelectedGraphQueryKindIndex = 0;
            }

            ErrorText = string.Empty;
            _results.ReplaceAll(Array.Empty<GlobalSearchResultItem>());
            SelectedResult = null;
            StatusText = "Cleared.";
            OnPropertyChanged(nameof(HasNoResults));
        }

        private void CancelQuery()
        {
            CancelActiveQueryNoThrow();
            StatusText = "Cancelling query...";
        }

        private void SaveSearchContextSnapshot()
        {
            _savedSearchResults = new List<GlobalSearchResultItem>(_results);
            _savedSearchSelectedResult = SelectedResult;
            _savedSearchStatusText = StatusText;
            _savedSearchCoverage = LastSearchCoverage;
            _savedCanLoadMore = CanLoadMore;
            _savedCurrentMaxResults = _currentMaxResults;
        }

        private void RestoreSearchContextSnapshot()
        {
            if (_savedSearchResults == null)
            {
                return;
            }

            _results.ReplaceAll(_savedSearchResults);
            SelectedResult = _savedSearchSelectedResult;
            StatusText = _savedSearchStatusText ?? StatusText;
            LastSearchCoverage = _savedSearchCoverage ?? GlobalSearchCoverage.Empty;
            CanLoadMore = _savedCanLoadMore;
            _currentMaxResults = _savedCurrentMaxResults;
            ErrorText = string.Empty;
            OnPropertyChanged(nameof(HasNoResults));
        }

        private void GoToSelected()
        {
            var selected = SelectedResult;
            if (selected == null || !selected.IsNavigable)
            {
                return;
            }

            NavigateToResultRequested?.Invoke(selected);
            if (!string.IsNullOrWhiteSpace(selected.AssetUniqueId))
            {
                NavigateToAssetRequested?.Invoke(selected.AssetUniqueId);
            }
        }

        private void Close()
        {
            Interlocked.Increment(ref _queryGeneration);
            CancelActiveQueryNoThrow();
            RequestClose?.Invoke();
        }

        private void CancelActiveQueryNoThrow()
        {
            var cts = _activeQueryCts;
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
    }
}
