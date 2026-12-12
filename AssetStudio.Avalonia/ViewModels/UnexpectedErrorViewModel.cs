using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;
using AssetStudio.Avalonia.Services;
using AssetStudio.Diagnostics;
using AssetStudio.UseCases;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class UnexpectedErrorViewModel : ViewModelBase
    {
        public const int MaxListedErrors = 20;

        private readonly UnexpectedErrorEnvironment _environment;
        private readonly IReadOnlyList<string> _personalNames;
        private readonly List<UnexpectedErrorEntry> _entries = new();
        private readonly RelayCommand _openLogCommand;
        private readonly AsyncRelayCommand _copyReportCommand;
        private readonly AsyncRelayCommand _saveSanitizedReportCommand;
        private readonly RelayCommand _closeCommand;
        private readonly RelayCommand _showReportCommand;
        private int _errorCount;
        private int _omittedCount;
        private bool _removePersonalPaths = true;
        private string _reportText = string.Empty;
        private string _saveReportStatus = string.Empty;
        private string? _logPath;

        public UnexpectedErrorViewModel(UnexpectedErrorEnvironment environment, IReadOnlyList<string>? personalNames)
        {
            ArgumentNullException.ThrowIfNull(environment);
            _environment = environment;
            _personalNames = personalNames ?? Array.Empty<string>();
            _openLogCommand = new RelayCommand(OpenLog, () => HasLogPath);
            _copyReportCommand = new AsyncRelayCommand(CopyReportAsync);
            _saveSanitizedReportCommand = new AsyncRelayCommand(() => SaveSanitizedReportAsync());
            _closeCommand = new RelayCommand(() => RequestClose?.Invoke());
            _showReportCommand = new RelayCommand(() => ShowReportRequested?.Invoke(), () => HasErrors);
            RebuildReport();
        }

        public event Action? RequestClose;

        public event Action? ShowReportRequested;

        public Func<string, Task>? CopyToClipboardAsync { get; set; }

        public Func<string, Task<string?>>? PickSaveReportPathAsync { get; set; }

        public Action<string>? OpenFile { get; set; }

        public string Title => _errorCount > 1 ? $"Unexpected errors ({_errorCount})" : "Unexpected error";

        public string Summary => HasLogPath
            ? "AssetStudio ran into an unexpected error and kept running, but the last action may not have finished. The details were saved to the crash log."
            : "AssetStudio ran into an unexpected error and kept running, but the last action may not have finished. The crash log could not be written.";

        public int ErrorCount => _errorCount;

        public bool HasErrors => _errorCount > 0;

        public string StatusText => _errorCount == 1 ? "1 unexpected error" : $"{_errorCount} unexpected errors";

        public string OmittedErrorsText => UnexpectedErrorReport.OmittedErrorsNote(_omittedCount);

        public bool HasOmittedErrors => _omittedCount > 0;

        public bool RemovePersonalPaths
        {
            get => _removePersonalPaths;
            set
            {
                if (SetProperty(ref _removePersonalPaths, value))
                {
                    RebuildReport();
                }
            }
        }

        public string ReportText
        {
            get => _reportText;
            private set => SetProperty(ref _reportText, value);
        }

        public string SaveReportStatus
        {
            get => _saveReportStatus;
            private set
            {
                if (SetProperty(ref _saveReportStatus, value))
                {
                    OnPropertyChanged(nameof(HasSaveReportStatus));
                }
            }
        }

        public bool HasSaveReportStatus => !string.IsNullOrEmpty(_saveReportStatus);

        public string? LogPath => _logPath;

        public bool HasLogPath => !string.IsNullOrEmpty(_logPath);

        public ICommand OpenLogCommand => _openLogCommand;

        public ICommand CopyReportCommand => _copyReportCommand;

        public ICommand SaveSanitizedReportCommand => _saveSanitizedReportCommand;

        public ICommand CloseCommand => _closeCommand;

        public ICommand ShowReportCommand => _showReportCommand;

        public string FullReportText => UnexpectedErrorReport.WithOmittedErrorsNote(ReportText, _omittedCount);

        internal IReadOnlyList<UnexpectedErrorEntry> EntriesSnapshot => _entries.ToArray();

        internal int OmittedCount => _omittedCount;

        public void AddError(UnexpectedErrorEntry entry, string? logPath)
        {
            ArgumentNullException.ThrowIfNull(entry);

            _errorCount++;
            var listed = _entries.Count < MaxListedErrors;
            if (listed)
            {
                _entries.Add(entry);
            }
            else
            {
                _omittedCount++;
            }

            if (!string.Equals(_logPath, logPath, StringComparison.Ordinal))
            {
                _logPath = logPath;
                OnPropertyChanged(nameof(LogPath));
                OnPropertyChanged(nameof(HasLogPath));
                OnPropertyChanged(nameof(Summary));
                _openLogCommand.NotifyCanExecuteChanged();
            }

            OnPropertyChanged(nameof(ErrorCount));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(StatusText));
            if (_errorCount == 1)
            {
                OnPropertyChanged(nameof(HasErrors));
                _showReportCommand.NotifyCanExecuteChanged();
            }

            if (listed)
            {
                RebuildReport();
                return;
            }

            OnPropertyChanged(nameof(OmittedErrorsText));
            OnPropertyChanged(nameof(FullReportText));
            if (_omittedCount == 1)
            {
                OnPropertyChanged(nameof(HasOmittedErrors));
            }
        }

        public Task CopyReportAsync()
        {
            var copy = CopyToClipboardAsync;
            return copy == null ? Task.CompletedTask : copy(FullReportText);
        }

        public SanitizedDiagnosticReport BuildSanitizedReport()
        {
            return UnexpectedErrorReport.BuildDiagnosticReport(
                _environment,
                _entries,
                _omittedCount,
                _removePersonalPaths,
                _personalNames,
                _logPath);
        }

        public async Task<DiagnosticReportExportResult?> SaveSanitizedReportAsync(string? explicitOutputPath = null)
        {
            string? targetPath = explicitOutputPath;
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                var picker = PickSaveReportPathAsync;
                if (picker == null)
                {
                    return null;
                }

                string suggestedName = string.Create(
                    CultureInfo.InvariantCulture,
                    $"assetstudio-error-report-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
                targetPath = await picker(suggestedName);
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    return null;
                }
            }

            try
            {
                SanitizedDiagnosticReport report = BuildSanitizedReport();
                bool asJson = !string.Equals(Path.GetExtension(targetPath), ".txt", StringComparison.OrdinalIgnoreCase);
                DiagnosticReportExportResult result = DiagnosticReportUseCases.ExportReportToFile(report, targetPath, asJson);
                string fileName = Path.GetFileName(result.OutputPath);
                SaveReportStatus = result.IsSanitized
                    ? $"Saved sanitized report: {fileName}"
                    : $"Saved report: {fileName}";
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                string message = _removePersonalPaths
                    ? UnexpectedErrorReport.RemovePersonalPaths(ex.Message, _personalNames)
                    : ex.Message;
                SaveReportStatus = $"Could not save report: {message}";
                return null;
            }
        }

        private void OpenLog()
        {
            var path = _logPath;
            if (!string.IsNullOrEmpty(path))
            {
                OpenFile?.Invoke(path);
            }
        }

        private void RebuildReport()
        {
            ReportText = UnexpectedErrorReport.BuildListedErrors(_environment, _entries, _removePersonalPaths, _personalNames);
            OnPropertyChanged(nameof(FullReportText));
        }
    }
}
