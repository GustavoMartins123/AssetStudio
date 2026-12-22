#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Updates;

public enum AppUpdateSessionStage
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    StagedPendingRestart,
    ApplyingRestart,
    Error
}

public sealed record AppUpdateSnapshot(
    AppUpdateSessionStage Stage,
    AppUpdateEnvironment Environment,
    GitHubReleaseInfo? LatestRelease,
    AppUpdateAssetSelection? AssetSelection,
    StagedUpdateManifest? StagedManifest,
    AppUpdateDownloadProgress? DownloadProgress,
    AppUpdateStartupReconciliation? StartupReconciliation,
    string? ErrorMessage);

/// <summary>
/// Thread-safe, UI-agnostic session coordinator for GitHub Release update checks, optional
/// background auto-staging, manual prompts, and explicit restart-time update installation.
/// Guarantees that a running instance is NEVER overwritten while open.
/// </summary>
public sealed class AppUpdateCoordinator : IDisposable
{
    // Externally owned; callers manage the lifetime of _releaseClient.
    private readonly IGitHubReleaseClient _releaseClient;
    private readonly AppUpdateEnvironment _environment;
    private readonly Func<AppSettings> _loadSettings;
    private readonly Action<AppSettings> _saveSettings;
    private readonly IAtomicUpdateProcessLauncher _processLauncher;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _stateLock = new();

    private AppUpdateSessionStage _stage = AppUpdateSessionStage.Idle;
    private GitHubReleaseInfo? _latestRelease;
    private AppUpdateAssetSelection? _assetSelection;
    private StagedUpdateManifest? _stagedManifest;
    private AppUpdateDownloadProgress? _downloadProgress;
    private AppUpdateStartupReconciliation? _startupReconciliation;
    private string? _errorMessage;
    private CancellationTokenSource? _downloadCts;
    private int _startupCheckStarted;
    private int _activeOperations;
    private int _gateDisposed;
    private int _disposed;

    public AppUpdateCoordinator(
        IGitHubReleaseClient releaseClient,
        AppUpdateEnvironment environment,
        Func<AppSettings> loadSettings,
        Action<AppSettings> saveSettings,
        IAtomicUpdateProcessLauncher? processLauncher = null)
    {
        _releaseClient = releaseClient ?? throw new ArgumentNullException(nameof(releaseClient));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _loadSettings = loadSettings ?? throw new ArgumentNullException(nameof(loadSettings));
        _saveSettings = saveSettings ?? throw new ArgumentNullException(nameof(saveSettings));
        _processLauncher = processLauncher ?? DefaultAtomicUpdateProcessLauncher.Shared;
    }

    public event Action<AppUpdateSnapshot>? StateChanged;

    /// <summary>
    /// Raised when a startup check discovers an update in manual/notify mode (auto-download disabled)
    /// and the UI should display the update popup.
    /// </summary>
    public event Action<AppUpdateSnapshot>? StartupUpdatePromptRequested;

    public AppUpdateEnvironment Environment => _environment;

    public AppUpdateSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return BuildSnapshotLocked();
        }
    }

    public AppUpdateStartupReconciliation ReconcileOnStartup()
    {
        var reconciliation = AtomicUpdateApplier.ReconcileStartupState(_environment);
        AppUpdateSnapshot snapshot;
        lock (_stateLock)
        {
            _startupReconciliation = reconciliation;
            if (reconciliation.PendingStagedUpdate != null)
            {
                _stagedManifest = reconciliation.PendingStagedUpdate;
                _stage = AppUpdateSessionStage.StagedPendingRestart;
            }

            snapshot = BuildSnapshotLocked();
        }

        RaiseStateChanged(snapshot);
        return reconciliation;
    }

    public async Task<AppUpdateCheckResult?> RunStartupCheckOnceAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _startupCheckStarted, 1, 0) != 0)
        {
            return null;
        }

        ReconcileOnStartup();

        var settings = SafeLoadSettings();
        if (!settings.CheckForUpdatesOnStartup)
        {
            return null;
        }

        var result = await CheckForUpdatesInternalAsync(
            isManualCheck: false,
            includePrereleases: settings.IncludePrereleaseUpdates,
            skippedVersion: settings.SkippedUpdateVersion,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.Status == AppUpdateCheckStatus.UpdateAvailable
            && result.LatestRelease != null)
        {
            if (settings.AutoDownloadUpdates
                && result.AssetSelection != null
                && result.AssetSelection.CanSelfUpdateInPlace)
            {
                // Auto-update mode: silently download & stage in background, NEVER overwrite live instance!
                // When staged, StateChanged fires with Stage == StagedPendingRestart so the UI shows
                // the non-intrusive "Restart to finish updating" prompt/banner.
                await DownloadAndStageCurrentUpdateAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Manual / notify mode (or non-self-updatable install): notify UI to show the update popup.
                StartupUpdatePromptRequested?.Invoke(GetSnapshot());
            }
        }

        return result;
    }

    public async Task<AppUpdateCheckResult> CheckManuallyAsync(CancellationToken cancellationToken = default)
    {
        var settings = SafeLoadSettings();
        return await CheckForUpdatesInternalAsync(
            isManualCheck: true,
            includePrereleases: settings.IncludePrereleaseUpdates,
            skippedVersion: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<StagedUpdateManifest?> DownloadAndStageCurrentUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
        {
            throw new ObjectDisposedException(nameof(AppUpdateCoordinator));
        }

        bool gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;
            GitHubReleaseInfo? release;
            lock (_stateLock)
            {
                if (_stagedManifest != null
                    && _latestRelease != null
                    && string.Equals(_stagedManifest.TargetVersion, _latestRelease.Version.NormalizedString, StringComparison.OrdinalIgnoreCase))
                {
                    _stage = AppUpdateSessionStage.StagedPendingRestart;
                    return _stagedManifest;
                }

                release = _latestRelease;
            }

            if (release == null)
            {
                throw new InvalidOperationException("No available update release is loaded.");
            }

            CancellationTokenSource linkedCts;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(AppUpdateCoordinator));
                }

                _downloadCts?.Dispose();
                _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linkedCts = _downloadCts;
                _stage = AppUpdateSessionStage.Downloading;
                _errorMessage = null;
                _downloadProgress = new AppUpdateDownloadProgress(0, null, "Starting download...");
            }

            RaiseStateChanged(GetSnapshot());

            var progress = new Progress<AppUpdateDownloadProgress>(p =>
            {
                AppUpdateSnapshot snap;
                lock (_stateLock)
                {
                    if (_stage != AppUpdateSessionStage.Downloading)
                    {
                        return;
                    }

                    _downloadProgress = p;
                    snap = BuildSnapshotLocked();
                }

                RaiseStateChanged(snap);
            });

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(
                _releaseClient,
                release,
                _environment,
                progress,
                linkedCts.Token).ConfigureAwait(false);

            AppUpdateSnapshot stagedSnap;
            lock (_stateLock)
            {
                _stagedManifest = manifest;
                _downloadProgress = null;
                _errorMessage = null;
                _stage = AppUpdateSessionStage.StagedPendingRestart;
                stagedSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(stagedSnap);
            return manifest;
        }
        catch (OperationCanceledException)
        {
            AppUpdateSnapshot cancelSnap;
            lock (_stateLock)
            {
                _downloadProgress = null;
                _stage = _stagedManifest != null
                    ? AppUpdateSessionStage.StagedPendingRestart
                    : (_latestRelease != null ? AppUpdateSessionStage.UpdateAvailable : AppUpdateSessionStage.Idle);
                cancelSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(cancelSnap);
            return null;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw;
        }
        catch (Exception ex)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read);
            AppUpdateSnapshot errSnap;
            lock (_stateLock)
            {
                _downloadProgress = null;
                _errorMessage = $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                _stage = AppUpdateSessionStage.Error;
                errSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(errSnap);
            return null;
        }
        finally
        {
            lock (_stateLock)
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
            }

            ReleaseOperationGate(gateAcquired);
        }
    }

    public void CancelDownload()
    {
        lock (_stateLock)
        {
            try
            {
                _downloadCts?.Cancel();
            }
            catch
            {
            }
        }
    }

    public void SkipAvailableVersion()
    {
        string? versionToSkip;
        lock (_stateLock)
        {
            versionToSkip = _latestRelease?.Version.NormalizedString;
        }

        if (string.IsNullOrWhiteSpace(versionToSkip))
        {
            return;
        }

        var settings = SafeLoadSettings();
        settings.SkippedUpdateVersion = versionToSkip;
        SafeSaveSettings(settings);
    }

    public void UpdatePreferences(bool? checkOnStartup = null, bool? autoDownloadUpdates = null, bool? includePrereleases = null)
    {
        var settings = SafeLoadSettings();
        if (checkOnStartup.HasValue)
        {
            settings.CheckForUpdatesOnStartup = checkOnStartup.Value;
        }

        if (autoDownloadUpdates.HasValue)
        {
            settings.AutoDownloadUpdates = autoDownloadUpdates.Value;
        }

        if (includePrereleases.HasValue)
        {
            settings.IncludePrereleaseUpdates = includePrereleases.Value;
        }

        SafeSaveSettings(settings);
    }

    /// <summary>
    /// Explicitly triggered ONLY when the user clicks "Restart &amp; Update".
    /// Gracefully flushes/closes databases and sessions, launches the out-of-process updater script
    /// waiting on the current PID, and invokes <paramref name="shutdownApplication"/>.
    /// </summary>
    public async Task<AtomicUpdateLaunchPlan> RequestRestartAndApplyAsync(
        Func<Task>? prepareForShutdownAsync = null,
        Action? shutdownApplication = null,
        bool relaunchAfterApply = true,
        CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
        {
            throw new ObjectDisposedException(nameof(AppUpdateCoordinator));
        }

        bool gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;
            StagedUpdateManifest? manifest;
            lock (_stateLock)
            {
                manifest = _stagedManifest ?? AppUpdatePackageManager.TryLoadValidStagedManifest(_environment);
                if (manifest == null)
                {
                    throw new InvalidOperationException("No verified staged update is ready to apply.");
                }

                _stagedManifest = manifest;
                _stage = AppUpdateSessionStage.ApplyingRestart;
                _errorMessage = null;
            }

            RaiseStateChanged(GetSnapshot());

            if (prepareForShutdownAsync != null)
            {
                await prepareForShutdownAsync().ConfigureAwait(false);
            }

            var plan = AtomicUpdateApplier.LaunchAtomicApply(
                manifest,
                _environment,
                _processLauncher,
                relaunchAfterApply: relaunchAfterApply);

            shutdownApplication?.Invoke();
            return plan;
        }
        catch (OperationCanceledException)
        {
            AppUpdateSnapshot cancelSnap;
            lock (_stateLock)
            {
                _errorMessage = null;
                _stage = _stagedManifest != null ? AppUpdateSessionStage.StagedPendingRestart : AppUpdateSessionStage.Idle;
                cancelSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(cancelSnap);
            throw;
        }
        catch (Exception ex)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
            AppUpdateSnapshot errSnap;
            lock (_stateLock)
            {
                _errorMessage = $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                _stage = _stagedManifest != null ? AppUpdateSessionStage.StagedPendingRestart : AppUpdateSessionStage.Error;
                errSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(errSnap);
            throw;
        }
        finally
        {
            ReleaseOperationGate(gateAcquired);
        }
    }

    private async Task<AppUpdateCheckResult> CheckForUpdatesInternalAsync(
        bool isManualCheck,
        bool includePrereleases,
        string? skippedVersion,
        CancellationToken cancellationToken)
    {
        if (!TryEnterOperation())
        {
            throw new ObjectDisposedException(nameof(AppUpdateCoordinator));
        }

        bool gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;
            lock (_stateLock)
            {
                _stage = AppUpdateSessionStage.Checking;
                _errorMessage = null;
            }

            RaiseStateChanged(GetSnapshot());

            var latest = await _releaseClient.GetLatestReleaseAsync(includePrereleases, cancellationToken).ConfigureAwait(false);

            try
            {
                var settings = SafeLoadSettings();
                settings.LastUpdateCheckUtc = DateTime.UtcNow;
                SafeSaveSettings(settings);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
                Logger.Warning(
                    $"[{classified.Code}] Failed to persist last update check timestamp: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            if (latest == null || latest.Version <= _environment.CurrentVersion)
            {
                AppUpdateSnapshot upToDateSnap;
                StagedUpdateManifest? stagedSnapshot;
                lock (_stateLock)
                {
                    _latestRelease = latest;
                    _assetSelection = null;
                    stagedSnapshot = _stagedManifest;
                    _stage = stagedSnapshot != null ? AppUpdateSessionStage.StagedPendingRestart : AppUpdateSessionStage.UpToDate;
                    upToDateSnap = BuildSnapshotLocked();
                }

                RaiseStateChanged(upToDateSnap);
                return new AppUpdateCheckResult(
                    Status: stagedSnapshot != null ? AppUpdateCheckStatus.UpdateStagedPendingRestart : AppUpdateCheckStatus.UpToDate,
                    CurrentVersion: _environment.CurrentVersion,
                    LatestRelease: latest,
                    AssetSelection: null,
                    StagedManifest: stagedSnapshot);
            }

            var selection = AppUpdatePackageManager.SelectAssetForEnvironment(latest, _environment);
            var existingStaged = AppUpdatePackageManager.TryLoadValidStagedManifest(_environment);
            if (existingStaged != null
                && string.Equals(existingStaged.TargetVersion, latest.Version.NormalizedString, StringComparison.OrdinalIgnoreCase))
            {
                AppUpdateSnapshot stagedSnap;
                lock (_stateLock)
                {
                    _latestRelease = latest;
                    _assetSelection = selection;
                    _stagedManifest = existingStaged;
                    _stage = AppUpdateSessionStage.StagedPendingRestart;
                    stagedSnap = BuildSnapshotLocked();
                }

                RaiseStateChanged(stagedSnap);
                return new AppUpdateCheckResult(
                    Status: AppUpdateCheckStatus.UpdateStagedPendingRestart,
                    CurrentVersion: _environment.CurrentVersion,
                    LatestRelease: latest,
                    AssetSelection: selection,
                    StagedManifest: existingStaged);
            }

            var isSkipped = !isManualCheck
                && !string.IsNullOrWhiteSpace(skippedVersion)
                && SemanticVersion.TryParse(skippedVersion, out var parsedSkipped)
                && parsedSkipped != null
                && parsedSkipped == latest.Version;

            AppUpdateSnapshot availSnap;
            lock (_stateLock)
            {
                _latestRelease = latest;
                _assetSelection = selection;
                _stage = isSkipped ? AppUpdateSessionStage.Idle : AppUpdateSessionStage.UpdateAvailable;
                availSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(availSnap);
            return new AppUpdateCheckResult(
                Status: isSkipped ? AppUpdateCheckStatus.UpdateAvailableSkipped : AppUpdateCheckStatus.UpdateAvailable,
                CurrentVersion: _environment.CurrentVersion,
                LatestRelease: latest,
                AssetSelection: selection,
                StagedManifest: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read);
            var errorMessage = $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
            AppUpdateSnapshot errSnap;
            lock (_stateLock)
            {
                _errorMessage = errorMessage;
                _stage = _stagedManifest != null ? AppUpdateSessionStage.StagedPendingRestart : AppUpdateSessionStage.Error;
                errSnap = BuildSnapshotLocked();
            }

            RaiseStateChanged(errSnap);
            return new AppUpdateCheckResult(
                Status: AppUpdateCheckStatus.Error,
                CurrentVersion: _environment.CurrentVersion,
                LatestRelease: null,
                AssetSelection: null,
                StagedManifest: _stagedManifest,
                ErrorMessage: errorMessage);
        }
        finally
        {
            ReleaseOperationGate(gateAcquired);
        }
    }

    private bool TryEnterOperation()
    {
        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var current = Volatile.Read(ref _activeOperations);
            if (Interlocked.CompareExchange(ref _activeOperations, current + 1, current) == current)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ExitOperation();
                    return false;
                }

                return true;
            }
        }
    }

    private void ReleaseOperationGate(bool gateAcquired)
    {
        if (gateAcquired)
        {
            try
            {
                _operationGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        ExitOperation();
    }

    private void ExitOperation()
    {
        if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) != 0)
        {
            TryDisposeGate();
        }
    }

    private void TryDisposeGate()
    {
        if (Interlocked.Exchange(ref _gateDisposed, 1) == 0)
        {
            _operationGate.Dispose();
        }
    }

    private AppUpdateSnapshot BuildSnapshotLocked()
    {
        return new AppUpdateSnapshot(
            Stage: _stage,
            Environment: _environment,
            LatestRelease: _latestRelease,
            AssetSelection: _assetSelection,
            StagedManifest: _stagedManifest,
            DownloadProgress: _downloadProgress,
            StartupReconciliation: _startupReconciliation,
            ErrorMessage: _errorMessage);
    }

    private void RaiseStateChanged(AppUpdateSnapshot snapshot)
    {
        StateChanged?.Invoke(snapshot);
    }

    private AppSettings SafeLoadSettings()
    {
        try
        {
            return _loadSettings() ?? new AppSettings();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read);
            Logger.Warning(
                $"[{classified.Code}] Failed to load app settings for update coordinator; using defaults: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return new AppSettings();
        }
    }

    private void SafeSaveSettings(AppSettings settings)
    {
        try
        {
            _saveSettings(settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
            Logger.Warning(
                $"[{classified.Code}] Failed to save app settings for update coordinator: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StateChanged = null;
        StartupUpdatePromptRequested = null;
        CancelDownload();
        if (Volatile.Read(ref _activeOperations) == 0)
        {
            TryDisposeGate();
        }
    }
}
