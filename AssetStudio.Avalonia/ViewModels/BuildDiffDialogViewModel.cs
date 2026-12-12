using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum BuildDiffViewMode
    {
        Assets = 0,
        Files = 1
    }

    public sealed class BuildDiffResultRow
    {
        public string ChangeBadge { get; init; } = string.Empty;
        public string TypeName { get; init; } = string.Empty;
        public string NameOrPath { get; init; } = string.Empty;
        public string SourceFile { get; init; } = string.Empty;
        public string SizeDeltaText { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
    }

    public sealed class BuildDiffDialogViewModel : ViewModelBase, IDisposable
    {
        private static readonly string[] ChangeFilterChoices =
        {
            "All",
            "Added",
            "Removed",
            "Modified",
            "Moved",
            "Renamed",
            "Repackaged"
        };

        private static readonly string[] ViewModeChoices =
        {
            "Assets",
            "Files"
        };

        private readonly Func<string, string, PortableSnapshotOptions, CancellationToken, SnapshotBuildComparisonReport> _diffRunner;
        private readonly AsyncRelayCommand _pickBaselineFolderCommand;
        private readonly AsyncRelayCommand _pickBaselineFileCommand;
        private readonly AsyncRelayCommand _pickTargetFolderCommand;
        private readonly AsyncRelayCommand _pickTargetFileCommand;
        private readonly AsyncRelayCommand _runDiffCommand;
        private readonly RelayCommand _cancelDiffCommand;
        private readonly AsyncRelayCommand _exportJsonCommand;
        private readonly AsyncRelayCommand _exportCsvCommand;
        private readonly RelayCommand _closeCommand;

        private string _baselinePath;
        private string _targetPath;
        private string _searchText = string.Empty;
        private int _selectedChangeFilterIndex;
        private BuildDiffViewMode _viewMode = BuildDiffViewMode.Assets;
        private bool _hideUnchanged;
        private bool _verifyContent;
        private bool _isRunning;
        private string _statusText = "Select the baseline and target builds or snapshots.";
        private string _summaryBadgeText = "No diff run yet";
        private string _diagnosticBannerText = string.Empty;
        private SnapshotBuildComparisonReport? _currentReport;
        private BuildDiffResultRow? _selectedResult;
        private CancellationTokenSource? _activeDiffCts;
        private bool _disposed;

        public BuildDiffDialogViewModel(
            string? initialBaselinePath = null,
            string? initialTargetPath = null,
            Func<string, string, PortableSnapshotOptions, CancellationToken, SnapshotBuildComparisonReport>? diffRunner = null)
        {
            _diffRunner = diffRunner ?? ((baseline, target, options, token) =>
                SnapshotBuildComparator.CompareInputs(baseline, target, options, token));
            _baselinePath = initialBaselinePath?.Trim() ?? string.Empty;
            _targetPath = initialTargetPath?.Trim() ?? string.Empty;

            FilteredResults = new ObservableCollection<BuildDiffResultRow>();

            _pickBaselineFolderCommand = new AsyncRelayCommand(() => PickBaselineAsync(PickFolderAsync), () => !IsRunning);
            _pickBaselineFileCommand = new AsyncRelayCommand(() => PickBaselineAsync(PickInputFileAsync), () => !IsRunning);
            _pickTargetFolderCommand = new AsyncRelayCommand(() => PickTargetAsync(PickFolderAsync), () => !IsRunning);
            _pickTargetFileCommand = new AsyncRelayCommand(() => PickTargetAsync(PickInputFileAsync), () => !IsRunning);
            _runDiffCommand = new AsyncRelayCommand(RunDiffInternalAsync, CanRunDiff);
            _cancelDiffCommand = new RelayCommand(CancelDiff, () => IsRunning);
            _exportJsonCommand = new AsyncRelayCommand(ExportJsonAsync, () => HasReport && !IsRunning);
            _exportCsvCommand = new AsyncRelayCommand(ExportCsvAsync, () => HasReport && !IsRunning);
            _closeCommand = new RelayCommand(Close);
        }

        public event Action? RequestClose;

        public Func<string, string, Task<string?>>? PickFolderAsync { get; set; }
        public Func<string, string, Task<string?>>? PickInputFileAsync { get; set; }
        public Func<string, string, Task<string?>>? PickExportFileAsync { get; set; }

        public string DialogTitle => "Build-to-Build Diff";

        public IReadOnlyList<string> ChangeFilterOptions => ChangeFilterChoices;

        public IReadOnlyList<string> ViewModeOptions => ViewModeChoices;

        public ObservableCollection<BuildDiffResultRow> FilteredResults { get; }

        public SnapshotBuildComparisonReport? CurrentReport => _currentReport;

        public bool HasReport => _currentReport != null;

        public bool HasDiagnosticBanner => !string.IsNullOrWhiteSpace(_diagnosticBannerText);

        public bool HasNoResults => FilteredResults.Count == 0;

        public string BaselinePath
        {
            get => _baselinePath;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _baselinePath, normalized))
                {
                    _runDiffCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string TargetPath
        {
            get => _targetPath;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _targetPath, normalized))
                {
                    _runDiffCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _searchText, normalized))
                {
                    RebuildFilteredResults();
                }
            }
        }

        public int SelectedChangeFilterIndex
        {
            get => _selectedChangeFilterIndex;
            set
            {
                var clamped = Math.Clamp(value, 0, ChangeFilterChoices.Length - 1);
                if (SetProperty(ref _selectedChangeFilterIndex, clamped))
                {
                    OnPropertyChanged(nameof(SelectedChangeFilter));
                    RebuildFilteredResults();
                }
            }
        }

        public string SelectedChangeFilter
        {
            get => ChangeFilterChoices[_selectedChangeFilterIndex];
            set
            {
                var idx = Array.FindIndex(ChangeFilterChoices, c => string.Equals(c, value, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    SelectedChangeFilterIndex = idx;
                }
            }
        }

        public BuildDiffViewMode ViewMode
        {
            get => _viewMode;
            set
            {
                if (SetProperty(ref _viewMode, value))
                {
                    OnPropertyChanged(nameof(SelectedViewModeIndex));
                    OnPropertyChanged(nameof(IsAssetsView));
                    OnPropertyChanged(nameof(IsFilesView));
                    RebuildFilteredResults();
                }
            }
        }

        public int SelectedViewModeIndex
        {
            get => (int)_viewMode;
            set => ViewMode = value == (int)BuildDiffViewMode.Files ? BuildDiffViewMode.Files : BuildDiffViewMode.Assets;
        }

        public bool IsAssetsView => _viewMode == BuildDiffViewMode.Assets;
        public bool IsFilesView => _viewMode == BuildDiffViewMode.Files;

        public bool HideUnchanged
        {
            get => _hideUnchanged;
            set
            {
                if (SetProperty(ref _hideUnchanged, value))
                {
                    RebuildFilteredResults();
                }
            }
        }

        public bool VerifyContent
        {
            get => _verifyContent;
            set => SetProperty(ref _verifyContent, value);
        }

        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    NotifyAllCommands();
                }
            }
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string SummaryBadgeText
        {
            get => _summaryBadgeText;
            private set => SetProperty(ref _summaryBadgeText, value);
        }

        public string DiagnosticBannerText
        {
            get => _diagnosticBannerText;
            private set
            {
                if (SetProperty(ref _diagnosticBannerText, value))
                {
                    OnPropertyChanged(nameof(HasDiagnosticBanner));
                }
            }
        }

        public BuildDiffResultRow? SelectedResult
        {
            get => _selectedResult;
            set => SetProperty(ref _selectedResult, value);
        }

        public AsyncRelayCommand PickBaselineFolderCommand => _pickBaselineFolderCommand;
        public AsyncRelayCommand PickBaselineFileCommand => _pickBaselineFileCommand;
        public AsyncRelayCommand PickTargetFolderCommand => _pickTargetFolderCommand;
        public AsyncRelayCommand PickTargetFileCommand => _pickTargetFileCommand;
        public AsyncRelayCommand RunDiffCommand => _runDiffCommand;
        public RelayCommand CancelDiffCommand => _cancelDiffCommand;
        public AsyncRelayCommand ExportJsonCommand => _exportJsonCommand;
        public AsyncRelayCommand ExportCsvCommand => _exportCsvCommand;
        public RelayCommand CloseCommand => _closeCommand;

        public bool ExportJsonToPath(string outputPath)
        {
            if (_currentReport == null || string.IsNullOrWhiteSpace(outputPath))
            {
                return false;
            }

            BuildDiffService.ExportJson(_currentReport, outputPath);
            StatusText = $"Exported JSON report to: {outputPath}";
            return true;
        }

        public bool ExportCsvToPath(string outputPath)
        {
            if (_currentReport == null || string.IsNullOrWhiteSpace(outputPath))
            {
                return false;
            }

            BuildDiffService.ExportCsv(_currentReport, outputPath);
            StatusText = $"Exported CSV report to: {outputPath}";
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelActiveDiffNoThrow();
        }

        private bool CanRunDiff()
        {
            return !IsRunning
                && !string.IsNullOrWhiteSpace(_baselinePath)
                && !string.IsNullOrWhiteSpace(_targetPath);
        }

        private async Task PickBaselineAsync(Func<string, string, Task<string?>>? picker)
        {
            if (picker == null)
            {
                return;
            }

            var picked = await picker("Baseline", BaselinePath);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                BaselinePath = picked;
            }
        }

        private async Task PickTargetAsync(Func<string, string, Task<string?>>? picker)
        {
            if (picker == null)
            {
                return;
            }

            var picked = await picker("Target", TargetPath);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                TargetPath = picked;
            }
        }

        private async Task RunDiffInternalAsync(CancellationToken commandToken)
        {
            var baseline = _baselinePath.Trim();
            var target = _targetPath.Trim();
            if (string.IsNullOrWhiteSpace(baseline) || string.IsNullOrWhiteSpace(target))
            {
                StatusText = "Both baseline and target paths are required.";
                return;
            }

            CancelActiveDiffNoThrow();
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(commandToken);
            _activeDiffCts = linkedCts;
            IsRunning = true;
            var snapshotOptions = new PortableSnapshotOptions { IncludeContentHashes = _verifyContent };
            SetReport(null);
            StatusText = "Comparing builds...";
            var timer = Stopwatch.StartNew();

            try
            {
                var ct = linkedCts.Token;
                var report = await Task.Run(() => _diffRunner(baseline, target, snapshotOptions, ct), ct);

                if (ct.IsCancellationRequested || _disposed)
                {
                    StatusText = "Build diff cancelled.";
                    return;
                }

                SetReport(report);
                StatusText = $"Diff completed in {timer.ElapsedMilliseconds:N0} ms.";
            }
            catch (OperationCanceledException)
            {
                StatusText = "Build diff cancelled.";
            }
            catch (Exception ex)
            {
                StatusText = $"Build diff failed: {ex.Message}";
            }
            finally
            {
                if (ReferenceEquals(_activeDiffCts, linkedCts))
                {
                    _activeDiffCts = null;
                }

                linkedCts.Dispose();
                IsRunning = false;
            }
        }

        private void CancelDiff()
        {
            CancelActiveDiffNoThrow();
            _runDiffCommand.Cancel();
            StatusText = "Cancelling build diff...";
        }

        private async Task ExportJsonAsync()
        {
            var report = _currentReport;
            if (report == null || PickExportFileAsync == null)
            {
                return;
            }

            try
            {
                var path = await PickExportFileAsync("build-diff-report.json", "json");
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                await Task.Run(() => BuildDiffService.ExportJson(report, path));
                StatusText = $"Exported JSON report to: {path}";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to export JSON report: {ex.Message}";
            }
        }

        private async Task ExportCsvAsync()
        {
            var report = _currentReport;
            if (report == null || PickExportFileAsync == null)
            {
                return;
            }

            try
            {
                var path = await PickExportFileAsync("build-diff-report.csv", "csv");
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                await Task.Run(() => BuildDiffService.ExportCsv(report, path));
                StatusText = $"Exported CSV report to: {path}";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to export CSV report: {ex.Message}";
            }
        }

        private void Close()
        {
            CancelActiveDiffNoThrow();
            RequestClose?.Invoke();
        }

        private void SetReport(SnapshotBuildComparisonReport? report)
        {
            _currentReport = report;
            OnPropertyChanged(nameof(CurrentReport));
            OnPropertyChanged(nameof(HasReport));
            if (report == null)
            {
                DiagnosticBannerText = string.Empty;
                SummaryBadgeText = "No diff run yet";
            }
            else
            {
                DiagnosticBannerText = $"Unchanged assets: {report.UnchangedContentVerifiedCount:N0} verified by hash, "
                    + $"{report.UnchangedMetadataOnlyCount:N0} matched by metadata. File comparisons use SHA-256 where available.";
                var fileSummary = $"Files: +{report.AddedFilesCount:N0} / -{report.RemovedFilesCount:N0} / ~{report.ModifiedFilesCount:N0} / ={report.UnchangedFilesCount:N0}";
                SummaryBadgeText = report.AssetDiffs.Count == 0
                    ? fileSummary
                    : $"Assets: +{report.AddedCount:N0} Added  -{report.RemovedCount:N0} Removed  ~{report.ModifiedCount:N0} Modified  "
                        + $"→{report.MovedCount:N0} Moved  {report.RenamedCount:N0} Renamed  {report.RepackagedCount:N0} Repackaged  |  {fileSummary}";
                if (report.AssetDiffs.Count == 0 && _viewMode == BuildDiffViewMode.Assets)
                {
                    ViewMode = BuildDiffViewMode.Files;
                }
            }
            RebuildFilteredResults();
            NotifyAllCommands();
        }

        private void RebuildFilteredResults()
        {
            FilteredResults.Clear();
            SelectedResult = null;

            if (_currentReport == null)
            {
                OnPropertyChanged(nameof(HasNoResults));
                return;
            }

            var needle = _searchText.Trim();

            if (_viewMode == BuildDiffViewMode.Assets)
            {
                foreach (var diff in _currentReport.AssetDiffs)
                {
                    var kind = diff.ChangeKind.ToString();
                    var unchanged = diff.ChangeKind is SnapshotAssetChangeKind.UnchangedContentVerified
                        or SnapshotAssetChangeKind.UnchangedMetadataOnly;
                    if (!MatchesChangeFilter(kind, unchanged))
                    {
                        continue;
                    }

                    var confidence = diff.Confidence switch
                    {
                        SnapshotMatchConfidence.ExactIdentity => "Exact identity",
                        SnapshotMatchConfidence.ProvenContentHash => "Proven content hash",
                        _ => "Structural fingerprint only"
                    };
                    var detail = $"{confidence}. {diff.Reason}";
                    if (needle.Length > 0 && !Contains(detail, needle)
                        && !MatchesAssetSearch(diff.BaselineAsset, needle)
                        && !MatchesAssetSearch(diff.TargetAsset, needle))
                    {
                        continue;
                    }

                    var asset = (diff.TargetAsset ?? diff.BaselineAsset)!;
                    FilteredResults.Add(new BuildDiffResultRow
                    {
                        ChangeBadge = FormatChangeBadge(kind),
                        TypeName = asset.Type.ToString(),
                        NameOrPath = asset.Name,
                        SourceFile = string.Equals(asset.RelativeFilePath, asset.SerializedFileName, StringComparison.Ordinal)
                            || string.IsNullOrEmpty(asset.SerializedFileName)
                            ? asset.RelativeFilePath
                            : $"{asset.RelativeFilePath} ({asset.SerializedFileName})",
                        SizeDeltaText = FormatSizeDelta((diff.TargetAsset?.ByteSize ?? 0) - (diff.BaselineAsset?.ByteSize ?? 0)),
                        Detail = detail
                    });
                }
            }
            else
            {
                foreach (var diff in _currentReport.FileDiffs)
                {
                    var kind = diff.ChangeKind.ToString();
                    if (!MatchesChangeFilter(kind, diff.ChangeKind == SnapshotFileChangeKind.Unchanged))
                    {
                        continue;
                    }

                    var confidence = diff.Confidence switch
                    {
                        SnapshotFileComparisonConfidence.Sha256 => "SHA-256",
                        SnapshotFileComparisonConfidence.MetadataOnly => "Metadata only",
                        _ => "File presence"
                    };
                    var detail = $"{confidence}. {diff.Reason}";
                    var fileKind = (diff.TargetFile ?? diff.BaselineFile)!.ContainerKind;
                    if (needle.Length > 0 && !Contains(diff.RelativePath, needle)
                        && !Contains(fileKind, needle) && !Contains(detail, needle))
                    {
                        continue;
                    }

                    FilteredResults.Add(new BuildDiffResultRow
                    {
                        ChangeBadge = FormatChangeBadge(kind),
                        TypeName = fileKind,
                        NameOrPath = diff.RelativePath,
                        SourceFile = Path.GetFileName(diff.RelativePath),
                        SizeDeltaText = FormatSizeDelta(diff.SizeDelta),
                        Detail = detail
                    });
                }
            }

            OnPropertyChanged(nameof(HasNoResults));
        }

        private bool MatchesChangeFilter(string changeKind, bool unchanged) => _selectedChangeFilterIndex == 0
            ? !_hideUnchanged || !unchanged
            : string.Equals(changeKind, SelectedChangeFilter, StringComparison.Ordinal);

        private static bool MatchesAssetSearch(PortableSnapshotAssetEntry? asset, string needle) =>
            asset != null
            && (Contains(asset.Name, needle)
                || Contains(asset.Type.ToString(), needle)
                || Contains(asset.RelativeFilePath, needle)
                || Contains(asset.SerializedFileName, needle)
                || Contains(asset.ContainerPath, needle)
                || asset.PathId.ToString(CultureInfo.InvariantCulture).Contains(needle, StringComparison.Ordinal));

        private static bool Contains(string? text, string needle) =>
            text?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true;

        private static string FormatChangeBadge(string kind) => kind switch
        {
            "Added" => "+ Added",
            "Removed" => "- Removed",
            "Modified" => "~ Modified",
            "Moved" => "→ Moved",
            "Renamed" => "Renamed",
            "Repackaged" => "Repackaged",
            "UnchangedContentVerified" => "= Verified",
            "UnchangedMetadataOnly" => "= Metadata",
            _ => "= Unchanged"
        };

        private static string FormatSizeDelta(long delta)
        {
            if (delta == 0) return "0 B";
            return delta > 0 ? $"+{delta:N0} B" : $"{delta:N0} B";
        }

        private void NotifyAllCommands()
        {
            _pickBaselineFolderCommand.NotifyCanExecuteChanged();
            _pickBaselineFileCommand.NotifyCanExecuteChanged();
            _pickTargetFolderCommand.NotifyCanExecuteChanged();
            _pickTargetFileCommand.NotifyCanExecuteChanged();
            _runDiffCommand.NotifyCanExecuteChanged();
            _cancelDiffCommand.NotifyCanExecuteChanged();
            _exportJsonCommand.NotifyCanExecuteChanged();
            _exportCsvCommand.NotifyCanExecuteChanged();
        }

        private void CancelActiveDiffNoThrow()
        {
            var cts = _activeDiffCts;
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
