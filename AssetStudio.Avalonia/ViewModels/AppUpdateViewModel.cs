#nullable enable
using System;
using System.Globalization;
using System.Threading.Tasks;
using AssetStudio.ProjectStorage;
using AssetStudio.Updates;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class AppUpdateViewModel : ViewModelBase, IDisposable
    {
        private readonly AppUpdateCoordinator? _coordinator;
        private readonly Func<AppSettings>? _loadSettings;
        private readonly Action<Action>? _dispatchToUi;

        private AppUpdateSessionStage _stage = AppUpdateSessionStage.Idle;
        private string _currentVersionDisplay;
        private string _availableVersionDisplay = string.Empty;
        private string _installKindDisplay = string.Empty;
        private string _headlineText = "Check for AssetStudio updates";
        private string _detailText = "Check GitHub Releases for the latest version.";
        private string _releaseTitle = string.Empty;
        private string _releaseNotes = string.Empty;
        private string _releaseUrl = string.Empty;
        private string _manualGuidanceText = string.Empty;
        private string _errorMessage = string.Empty;
        private string _downloadStatusText = string.Empty;
        private double _downloadProgressPercent;
        private bool _isDownloadIndeterminate = true;
        private bool _canSelfUpdate;
        private bool _hasStartupNotice;
        private bool _isStartupNoticeWarning;
        private string _startupNoticeText = string.Empty;
        private bool _checkForUpdatesOnStartup = true;
        private bool _autoDownloadUpdates;
        private bool _includePrereleaseUpdates;
        private bool _suppressPreferencePersistence;
        private bool _disposed;

        public AppUpdateViewModel()
            : this(coordinator: null, loadSettings: null, dispatchToUi: null)
        {
        }

        public AppUpdateViewModel(
            AppUpdateCoordinator? coordinator,
            Func<AppSettings>? loadSettings = null,
            Action<Action>? dispatchToUi = null)
        {
            _coordinator = coordinator;
            _loadSettings = loadSettings;
            _dispatchToUi = dispatchToUi;
            _currentVersionDisplay = coordinator != null
                ? coordinator.Environment.CurrentVersion.PrefixedString
                : AppVersionInfo.PrefixedDisplayVersion;
            _installKindDisplay = coordinator != null
                ? coordinator.Environment.InstallKindDisplayName
                : string.Empty;

            CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync, () => !IsChecking && !IsDownloading && !IsApplyingRestart);
            DownloadUpdateCommand = new AsyncRelayCommand(DownloadUpdateAsync, () => CanDownloadUpdate);
            CancelDownloadCommand = new RelayCommand(CancelDownload, () => IsDownloading);
            RestartToApplyCommand = new AsyncRelayCommand(RestartToApplyAsync, () => IsUpdateStaged && !IsApplyingRestart);
            SkipVersionCommand = new RelayCommand(SkipVersion, () => HasUpdateAvailable && !IsUpdateStaged && !IsDownloading);
            DismissDialogCommand = new RelayCommand(() => RequestCloseDialog?.Invoke());
            DismissStartupNoticeCommand = new RelayCommand(DismissStartupNotice, () => HasStartupNotice);
            OpenReleasePageCommand = new AsyncRelayCommand(OpenReleasePageAsync, () => HasReleaseUrl);
            OpenUpdateDialogCommand = new AsyncRelayCommand(OpenUpdateDialogAsync);

            LoadPreferencesFromSettings();

            if (_coordinator != null)
            {
                _coordinator.StateChanged += OnCoordinatorStateChanged;
                ApplySnapshot(_coordinator.GetSnapshot());
            }
        }

        public event Action? RequestCloseDialog;

        public Func<Task>? ShowUpdateDialogAsync { get; set; }
        public Func<string, Task>? OpenUrlAsync { get; set; }
        public Func<Task>? PrepareForShutdownAsync { get; set; }
        public Action? ShutdownApplication { get; set; }

        public AsyncRelayCommand CheckForUpdatesCommand { get; }
        public AsyncRelayCommand DownloadUpdateCommand { get; }
        public RelayCommand CancelDownloadCommand { get; }
        public AsyncRelayCommand RestartToApplyCommand { get; }
        public RelayCommand SkipVersionCommand { get; }
        public RelayCommand DismissDialogCommand { get; }
        public RelayCommand DismissStartupNoticeCommand { get; }
        public AsyncRelayCommand OpenReleasePageCommand { get; }
        public AsyncRelayCommand OpenUpdateDialogCommand { get; }

        public AppUpdateSessionStage Stage
        {
            get => _stage;
            private set
            {
                if (SetProperty(ref _stage, value))
                {
                    RaiseComputedStateChanges();
                }
            }
        }

        public string CurrentVersionDisplay
        {
            get => _currentVersionDisplay;
            private set => SetProperty(ref _currentVersionDisplay, value);
        }

        public string AvailableVersionDisplay
        {
            get => _availableVersionDisplay;
            private set
            {
                if (SetProperty(ref _availableVersionDisplay, value))
                {
                    OnPropertyChanged(nameof(HasAvailableVersion));
                    OnPropertyChanged(nameof(RestartBannerText));
                    OnPropertyChanged(nameof(UpdateButtonLabel));
                }
            }
        }

        public bool HasAvailableVersion => !string.IsNullOrWhiteSpace(_availableVersionDisplay);

        public string InstallKindDisplay
        {
            get => _installKindDisplay;
            private set
            {
                if (SetProperty(ref _installKindDisplay, value))
                {
                    OnPropertyChanged(nameof(HasInstallKind));
                }
            }
        }

        public bool HasInstallKind => !string.IsNullOrWhiteSpace(_installKindDisplay);

        public string HeadlineText
        {
            get => _headlineText;
            private set => SetProperty(ref _headlineText, value);
        }

        public string DetailText
        {
            get => _detailText;
            private set => SetProperty(ref _detailText, value);
        }

        public string ReleaseTitle
        {
            get => _releaseTitle;
            private set => SetProperty(ref _releaseTitle, value);
        }

        public string ReleaseNotes
        {
            get => _releaseNotes;
            private set
            {
                if (SetProperty(ref _releaseNotes, value))
                {
                    OnPropertyChanged(nameof(HasReleaseNotes));
                }
            }
        }

        public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(_releaseNotes);

        public string ReleaseUrl
        {
            get => _releaseUrl;
            private set
            {
                if (SetProperty(ref _releaseUrl, value))
                {
                    OnPropertyChanged(nameof(HasReleaseUrl));
                    OpenReleasePageCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool HasReleaseUrl => !string.IsNullOrWhiteSpace(_releaseUrl);

        public string ManualGuidanceText
        {
            get => _manualGuidanceText;
            private set
            {
                if (SetProperty(ref _manualGuidanceText, value))
                {
                    OnPropertyChanged(nameof(HasManualGuidance));
                }
            }
        }

        public bool HasManualGuidance => !string.IsNullOrWhiteSpace(_manualGuidanceText);

        public string ErrorMessage
        {
            get => _errorMessage;
            private set
            {
                if (SetProperty(ref _errorMessage, value))
                {
                    OnPropertyChanged(nameof(HasError));
                }
            }
        }

        public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

        public string DownloadStatusText
        {
            get => _downloadStatusText;
            private set => SetProperty(ref _downloadStatusText, value);
        }

        public double DownloadProgressPercent
        {
            get => _downloadProgressPercent;
            private set => SetProperty(ref _downloadProgressPercent, value);
        }

        public bool IsDownloadIndeterminate
        {
            get => _isDownloadIndeterminate;
            private set => SetProperty(ref _isDownloadIndeterminate, value);
        }

        public bool CanSelfUpdate
        {
            get => _canSelfUpdate;
            private set
            {
                if (SetProperty(ref _canSelfUpdate, value))
                {
                    OnPropertyChanged(nameof(CanDownloadUpdate));
                    DownloadUpdateCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool HasStartupNotice
        {
            get => _hasStartupNotice;
            private set
            {
                if (SetProperty(ref _hasStartupNotice, value))
                {
                    DismissStartupNoticeCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsStartupNoticeWarning
        {
            get => _isStartupNoticeWarning;
            private set => SetProperty(ref _isStartupNoticeWarning, value);
        }

        public string StartupNoticeText
        {
            get => _startupNoticeText;
            private set => SetProperty(ref _startupNoticeText, value);
        }

        public bool CheckForUpdatesOnStartup
        {
            get => _checkForUpdatesOnStartup;
            set
            {
                if (SetProperty(ref _checkForUpdatesOnStartup, value) && !_suppressPreferencePersistence)
                {
                    _coordinator?.UpdatePreferences(checkOnStartup: value);
                }
            }
        }

        public bool AutoDownloadUpdates
        {
            get => _autoDownloadUpdates;
            set
            {
                if (SetProperty(ref _autoDownloadUpdates, value) && !_suppressPreferencePersistence)
                {
                    _coordinator?.UpdatePreferences(autoDownloadUpdates: value);
                }
            }
        }

        public bool IncludePrereleaseUpdates
        {
            get => _includePrereleaseUpdates;
            set
            {
                if (SetProperty(ref _includePrereleaseUpdates, value) && !_suppressPreferencePersistence)
                {
                    _coordinator?.UpdatePreferences(includePrereleases: value);
                }
            }
        }

        public bool IsChecking => _stage == AppUpdateSessionStage.Checking;
        public bool IsDownloading => _stage == AppUpdateSessionStage.Downloading;
        public bool IsProgressVisible => IsChecking || IsDownloading || IsApplyingRestart;
        public bool HasUpdateAvailable => _stage is AppUpdateSessionStage.UpdateAvailable or AppUpdateSessionStage.Downloading or AppUpdateSessionStage.StagedPendingRestart;
        public bool CanDownloadUpdate => _stage == AppUpdateSessionStage.UpdateAvailable && _canSelfUpdate;
        public bool IsUpdateStaged => _stage == AppUpdateSessionStage.StagedPendingRestart;
        public bool IsApplyingRestart => _stage == AppUpdateSessionStage.ApplyingRestart;
        public bool IsRestartBannerVisible => IsUpdateStaged;
        public bool CanSkipVersion => _stage == AppUpdateSessionStage.UpdateAvailable;
        public bool CanCheckAgain => !IsChecking && !IsDownloading && !IsApplyingRestart;

        public string RestartBannerText => HasAvailableVersion
            ? $"AssetStudio {AvailableVersionDisplay} is downloaded and verified. Restart when ready to finish updating."
            : "An AssetStudio update is downloaded and verified. Restart when ready to finish updating.";

        public string UpdateButtonLabel => _stage switch
        {
            AppUpdateSessionStage.StagedPendingRestart => HasAvailableVersion ? $"Restart to update ({AvailableVersionDisplay})" : "Restart to update",
            AppUpdateSessionStage.Downloading => "Downloading update...",
            AppUpdateSessionStage.UpdateAvailable => HasAvailableVersion ? $"Update {AvailableVersionDisplay}" : "Update available",
            _ => $"Updates ({CurrentVersionDisplay})"
        };

        public void LoadPreferencesFromSettings()
        {
            if (_loadSettings == null)
            {
                return;
            }

            try
            {
                var settings = _loadSettings();
                _suppressPreferencePersistence = true;
                CheckForUpdatesOnStartup = settings.CheckForUpdatesOnStartup;
                AutoDownloadUpdates = settings.AutoDownloadUpdates;
                IncludePrereleaseUpdates = settings.IncludePrereleaseUpdates;
            }
            catch
            {
            }
            finally
            {
                _suppressPreferencePersistence = false;
            }
        }

        public async Task CheckForUpdatesAsync()
        {
            if (_coordinator == null)
            {
                return;
            }

            await _coordinator.CheckManuallyAsync().ConfigureAwait(false);
        }

        public async Task DownloadUpdateAsync()
        {
            if (_coordinator == null)
            {
                return;
            }

            await _coordinator.DownloadAndStageCurrentUpdateAsync().ConfigureAwait(false);
        }

        public void CancelDownload()
        {
            _coordinator?.CancelDownload();
        }

        public async Task RestartToApplyAsync()
        {
            if (_coordinator == null)
            {
                return;
            }

            try
            {
                await _coordinator.RequestRestartAndApplyAsync(
                    prepareForShutdownAsync: PrepareForShutdownAsync,
                    shutdownApplication: ShutdownApplication).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Dispatch(() => ErrorMessage = ex.Message);
            }
        }

        public void SkipVersion()
        {
            _coordinator?.SkipAvailableVersion();
            RequestCloseDialog?.Invoke();
        }

        public void DismissStartupNotice()
        {
            HasStartupNotice = false;
            StartupNoticeText = string.Empty;
        }

        private async Task OpenReleasePageAsync()
        {
            if (!HasReleaseUrl || OpenUrlAsync == null)
            {
                return;
            }

            await OpenUrlAsync(_releaseUrl).ConfigureAwait(false);
        }

        private async Task OpenUpdateDialogAsync()
        {
            if (ShowUpdateDialogAsync != null)
            {
                await ShowUpdateDialogAsync().ConfigureAwait(false);
            }
        }

        private void OnCoordinatorStateChanged(AppUpdateSnapshot snapshot)
        {
            Dispatch(() => ApplySnapshot(snapshot));
        }

        internal void ApplySnapshot(AppUpdateSnapshot snapshot)
        {
            CurrentVersionDisplay = snapshot.Environment.CurrentVersion.PrefixedString;
            InstallKindDisplay = snapshot.Environment.InstallKindDisplayName;

            if (snapshot.StartupReconciliation != null
                && !string.IsNullOrWhiteSpace(snapshot.StartupReconciliation.NoticeMessage)
                && !_hasStartupNotice
                && (snapshot.StartupReconciliation.JustUpdated || snapshot.StartupReconciliation.PreviousUpdateFailedOrRolledBack))
            {
                IsStartupNoticeWarning = snapshot.StartupReconciliation.PreviousUpdateFailedOrRolledBack;
                StartupNoticeText = snapshot.StartupReconciliation.NoticeMessage;
                HasStartupNotice = true;
            }

            if (snapshot.StagedManifest != null)
            {
                AvailableVersionDisplay = $"v{snapshot.StagedManifest.TargetVersion}";
                ReleaseTitle = string.IsNullOrWhiteSpace(snapshot.StagedManifest.ReleaseTitle)
                    ? AvailableVersionDisplay
                    : snapshot.StagedManifest.ReleaseTitle;
                ReleaseNotes = snapshot.StagedManifest.ReleaseNotes ?? string.Empty;
                ReleaseUrl = snapshot.StagedManifest.ReleaseUrl ?? string.Empty;
                CanSelfUpdate = true;
                ManualGuidanceText = string.Empty;
            }
            else if (snapshot.LatestRelease != null)
            {
                AvailableVersionDisplay = snapshot.LatestRelease.Version.PrefixedString;
                ReleaseTitle = snapshot.LatestRelease.Name;
                ReleaseNotes = snapshot.LatestRelease.Body ?? string.Empty;
                ReleaseUrl = snapshot.LatestRelease.HtmlUrl ?? string.Empty;
                CanSelfUpdate = snapshot.AssetSelection?.CanSelfUpdateInPlace ?? false;
                ManualGuidanceText = snapshot.AssetSelection != null && !snapshot.AssetSelection.CanSelfUpdateInPlace
                    ? snapshot.AssetSelection.GuidanceMessage
                    : string.Empty;
            }
            else
            {
                AvailableVersionDisplay = string.Empty;
                ReleaseTitle = string.Empty;
                ReleaseNotes = string.Empty;
                ReleaseUrl = string.Empty;
                CanSelfUpdate = false;
                ManualGuidanceText = string.Empty;
            }

            ErrorMessage = snapshot.ErrorMessage ?? string.Empty;

            switch (snapshot.Stage)
            {
                case AppUpdateSessionStage.Checking:
                    HeadlineText = "Checking GitHub Releases...";
                    DetailText = $"Current version: {CurrentVersionDisplay}";
                    IsDownloadIndeterminate = true;
                    DownloadProgressPercent = 0;
                    DownloadStatusText = "Contacting GitHub Releases...";
                    break;

                case AppUpdateSessionStage.UpToDate:
                    HeadlineText = $"AssetStudio is up to date ({CurrentVersionDisplay})";
                    DetailText = "You are already running the latest release.";
                    DownloadStatusText = string.Empty;
                    break;

                case AppUpdateSessionStage.UpdateAvailable:
                    HeadlineText = $"AssetStudio {AvailableVersionDisplay} is available";
                    DetailText = CanSelfUpdate
                        ? $"Upgrade from {CurrentVersionDisplay} to {AvailableVersionDisplay}. Your running instance will not be modified until you click Restart & Update."
                        : $"Upgrade from {CurrentVersionDisplay} to {AvailableVersionDisplay}.";
                    DownloadStatusText = string.Empty;
                    break;

                case AppUpdateSessionStage.Downloading:
                    HeadlineText = $"Downloading AssetStudio {AvailableVersionDisplay}...";
                    DetailText = "Downloading and verifying SHA-256 checksum in an isolated staging folder. Your running instance stays untouched.";
                    if (snapshot.DownloadProgress != null)
                    {
                        var pct = snapshot.DownloadProgress.PercentComplete;
                        IsDownloadIndeterminate = !pct.HasValue;
                        DownloadProgressPercent = pct ?? 0;
                        DownloadStatusText = FormatDownloadProgress(snapshot.DownloadProgress);
                    }
                    else
                    {
                        IsDownloadIndeterminate = true;
                        DownloadProgressPercent = 0;
                        DownloadStatusText = "Downloading update package...";
                    }
                    break;

                case AppUpdateSessionStage.StagedPendingRestart:
                    HeadlineText = $"AssetStudio {AvailableVersionDisplay} is ready to install";
                    DetailText = "Package downloaded, SHA-256 verified, and staged safely. The running instance has not been overwritten. Restart AssetStudio to finish installing the update and run any database migrations safely.";
                    IsDownloadIndeterminate = false;
                    DownloadProgressPercent = 100;
                    DownloadStatusText = "Verified & staged. Waiting for restart.";
                    break;

                case AppUpdateSessionStage.ApplyingRestart:
                    HeadlineText = $"Restarting to apply {AvailableVersionDisplay}...";
                    DetailText = "Flushing SQLite databases and launching the updater...";
                    IsDownloadIndeterminate = true;
                    DownloadStatusText = "Closing databases and preparing update swap...";
                    break;

                case AppUpdateSessionStage.Error:
                    HeadlineText = "Update check or download failed";
                    DetailText = string.IsNullOrWhiteSpace(ErrorMessage)
                        ? "Could not complete update operation."
                        : ErrorMessage;
                    DownloadStatusText = string.Empty;
                    break;

                default:
                    HeadlineText = $"AssetStudio {CurrentVersionDisplay}";
                    DetailText = "Check GitHub Releases for updates or configure automatic background downloads below.";
                    DownloadStatusText = string.Empty;
                    break;
            }

            Stage = snapshot.Stage;
            RaiseComputedStateChanges();
        }

        private void RaiseComputedStateChanges()
        {
            OnPropertyChanged(nameof(IsChecking));
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(IsProgressVisible));
            OnPropertyChanged(nameof(HasUpdateAvailable));
            OnPropertyChanged(nameof(CanDownloadUpdate));
            OnPropertyChanged(nameof(IsUpdateStaged));
            OnPropertyChanged(nameof(IsApplyingRestart));
            OnPropertyChanged(nameof(IsRestartBannerVisible));
            OnPropertyChanged(nameof(CanSkipVersion));
            OnPropertyChanged(nameof(CanCheckAgain));
            OnPropertyChanged(nameof(RestartBannerText));
            OnPropertyChanged(nameof(UpdateButtonLabel));

            CheckForUpdatesCommand.NotifyCanExecuteChanged();
            DownloadUpdateCommand.NotifyCanExecuteChanged();
            CancelDownloadCommand.NotifyCanExecuteChanged();
            RestartToApplyCommand.NotifyCanExecuteChanged();
            SkipVersionCommand.NotifyCanExecuteChanged();
        }

        private static string FormatDownloadProgress(AppUpdateDownloadProgress progress)
        {
            if (progress.TotalBytes.HasValue && progress.TotalBytes.Value > 0)
            {
                var receivedMb = progress.BytesReceived / (1024.0 * 1024.0);
                var totalMb = progress.TotalBytes.Value / (1024.0 * 1024.0);
                var pct = progress.PercentComplete ?? 0;
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} ({1:0.0}% — {2:0.0} / {3:0.0} MB)",
                    progress.StageDescription,
                    pct,
                    receivedMb,
                    totalMb);
            }

            if (progress.BytesReceived > 0)
            {
                var receivedMb = progress.BytesReceived / (1024.0 * 1024.0);
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} ({1:0.0} MB)",
                    progress.StageDescription,
                    receivedMb);
            }

            return progress.StageDescription;
        }

        private void Dispatch(Action action)
        {
            if (_dispatchToUi != null)
            {
                _dispatchToUi(action);
            }
            else
            {
                action();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_coordinator != null)
            {
                _coordinator.StateChanged -= OnCoordinatorStateChanged;
            }
        }
    }
}
