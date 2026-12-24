#nullable enable
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Performance;

namespace AssetStudio.Avalonia.ViewModels;

public sealed record PerformanceKeyValueRow(string Label, string Value, string Detail = "");

public sealed record PerformanceBudgetRowViewModel(
    string Category,
    int ActiveLeases,
    string ReservedText,
    string RetainedText,
    string PeakText,
    long BackpressureCount,
    long DeniedCount);

public sealed record PerformanceResidentCategoryRowViewModel(
    string Category,
    string ResidentText,
    string PersistedText);

public sealed record PerformanceQueueLaneRowViewModel(
    string LaneName,
    int ActiveCount,
    int QueuedInteractive,
    int QueuedNormal,
    int QueuedBackground,
    string ObservedLatencyText,
    long TotalAcquired,
    long TotalCancelled);

public sealed record PerformanceCacheRowViewModel(
    string Category,
    long Hits,
    long Misses,
    string HitRatioText,
    long Evictions,
    string ResidentText,
    string PersistedText,
    string ReclaimedText);

public sealed record PerformanceTimingRowViewModel(
    string Stage,
    long Count,
    string MeanText,
    string P50Text,
    string P95Text,
    string P99Text,
    string MaxText,
    string LastText);

public sealed class PerformanceDiagnosticsViewModel : ViewModelBase, IDisposable
{
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly PerformanceDiagnosticsSampler _sampler;
    private readonly LocalizationService _localization;
    private readonly IDialogService? _dialogService;
    private readonly bool _ownsSampler;
    private readonly string _appVersion;
    private readonly Action<Action> _dispatchToUi;

    private IDisposable? _detailedSessionLease;
    private IDisposable? _providerRegistrationLease;
    private IDisposable? _refreshTimerLease;
    private Func<TimeSpan, Action, IDisposable>? _refreshTimerFactory;

    private bool _isActive;
    private bool _isDetailedCollectionEnabled;
    private bool _isAutoRefreshActive;
    private bool _disposed;
    private int _refreshInFlight;
    private int _refreshGeneration;
    private string _statusMessage = string.Empty;
    private string _lastCapturedText = "—";
    private string _ramSummary = "—";
    private string _vramSummary = "—";
    private string _vramBackendText = "—";
    private string _pressureSummary = "—";
    private string _pressureDirectivesText = string.Empty;
    private string _objectsSummary = "—";
    private string _residentSummary = "—";
    private string _handlesSummary = "—";
    private string _ioSummary = "—";
    private string _queuesSummary = "—";
    private string _activeOpsSummary = "—";
    private string _cachesSummary = "—";
    private string _shaderCacheSummary = "—";
    private string _frameTimesSummary = "—";
    private string _exportedItemsText = "0";
    private bool _hasBudgets;
    private bool _hasVramCategories;
    private bool _hasResidentCategories;
    private bool _hasQueueLanes;
    private bool _hasActiveOps;
    private bool _hasCaches;
    private bool _hasLoadTimings;
    private bool _hasExportTimings;
    private bool _hasFrameTimingRows;
    private bool _isIoDetailedActive;
    private bool _isLoadingDetailedActive;
    private bool _isExportDetailedActive;
    private bool _hasFrameTimingData;

    public PerformanceDiagnosticsViewModel(
        PerformanceDiagnosticsSampler sampler,
        LocalizationService? localization = null,
        IDialogService? dialogService = null,
        bool ownsSampler = false,
        string? appVersion = null,
        Action<Action>? dispatchToUi = null)
    {
        _sampler = sampler ?? throw new ArgumentNullException(nameof(sampler));
        _localization = localization ?? new LocalizationService();
        _dialogService = dialogService;
        _ownsSampler = ownsSampler;
        _appVersion = string.IsNullOrWhiteSpace(appVersion) ? AppVersionInfo.FullBuildVersion : appVersion;
        _dispatchToUi = dispatchToUi ?? (static action => action());

        _isDetailedCollectionEnabled = _sampler.MetricsHub.IsDetailedCollectionEnabled;

        RamRows = new ObservableCollection<PerformanceKeyValueRow>();
        VramRows = new ObservableCollection<PerformanceKeyValueRow>();
        VramCategoryRows = new ObservableCollection<PerformanceKeyValueRow>();
        PressureRows = new ObservableCollection<PerformanceKeyValueRow>();
        BudgetRows = new ObservableCollection<PerformanceBudgetRowViewModel>();
        ObjectRows = new ObservableCollection<PerformanceKeyValueRow>();
        ResidentRows = new ObservableCollection<PerformanceKeyValueRow>();
        ResidentCategoryRows = new ObservableCollection<PerformanceResidentCategoryRowViewModel>();
        HandleRows = new ObservableCollection<PerformanceKeyValueRow>();
        IoRows = new ObservableCollection<PerformanceKeyValueRow>();
        QueueRows = new ObservableCollection<PerformanceKeyValueRow>();
        QueueLaneRows = new ObservableCollection<PerformanceQueueLaneRowViewModel>();
        ActiveOperationRows = new ObservableCollection<PerformanceKeyValueRow>();
        CacheRows = new ObservableCollection<PerformanceCacheRowViewModel>();
        LoadingTimingRows = new ObservableCollection<PerformanceTimingRowViewModel>();
        ExportTimingRows = new ObservableCollection<PerformanceTimingRowViewModel>();
        FrameTimingRows = new ObservableCollection<PerformanceTimingRowViewModel>();

        ToggleDetailedCollectionCommand = new RelayCommand(ToggleDetailedCollection, () => !_disposed);
        RefreshCommand = new RelayCommand(() => RefreshSnapshot(includeOsProbes: true), () => !_disposed);
        ResetCountersCommand = new RelayCommand(ResetCounters, () => !_disposed);
        CopySummaryCommand = new AsyncRelayCommand(CopySummaryAsync, () => !_disposed);
        ExportReportCommand = new AsyncRelayCommand(ExportReportAsync, () => !_disposed);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

        _localization.CultureChanged += OnCultureChanged;
    }

    public event Action? RequestClose;

    public Func<string, Task<bool>>? CopyToClipboardAsync { get; set; }

    public RelayCommand ToggleDetailedCollectionCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ResetCountersCommand { get; }
    public AsyncRelayCommand CopySummaryCommand { get; }
    public AsyncRelayCommand ExportReportCommand { get; }
    public RelayCommand CloseCommand { get; }

    public ObservableCollection<PerformanceKeyValueRow> RamRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> VramRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> VramCategoryRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> PressureRows { get; }
    public ObservableCollection<PerformanceBudgetRowViewModel> BudgetRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> ObjectRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> ResidentRows { get; }
    public ObservableCollection<PerformanceResidentCategoryRowViewModel> ResidentCategoryRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> HandleRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> IoRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> QueueRows { get; }
    public ObservableCollection<PerformanceQueueLaneRowViewModel> QueueLaneRows { get; }
    public ObservableCollection<PerformanceKeyValueRow> ActiveOperationRows { get; }
    public ObservableCollection<PerformanceCacheRowViewModel> CacheRows { get; }
    public ObservableCollection<PerformanceTimingRowViewModel> LoadingTimingRows { get; }
    public ObservableCollection<PerformanceTimingRowViewModel> ExportTimingRows { get; }
    public ObservableCollection<PerformanceTimingRowViewModel> FrameTimingRows { get; }

    public PerformanceMetricSnapshot? LastSnapshot { get; private set; }

    public string Title => _localization.GetString("PerfDiag.Title");
    public string Subtitle => _localization.GetString("PerfDiag.Subtitle");
    public string PrivacyNotice => _localization.GetString("PerfDiag.PrivacyNotice");
    public string DetailedToggleLabel => _localization.GetString("PerfDiag.DetailedToggle");
    public string DetailedStateBadge => IsDetailedCollectionEnabled
        ? _localization.GetString("PerfDiag.DetailedActiveBadge")
        : _localization.GetString("PerfDiag.DetailedInactiveBadge");
    public string RefreshLabel => _localization.GetString("PerfDiag.Refresh");
    public string ResetCountersLabel => _localization.GetString("PerfDiag.ResetCounters");
    public string CopySummaryLabel => _localization.GetString("PerfDiag.CopySummary");
    public string ExportReportLabel => _localization.GetString("PerfDiag.ExportReport");
    public string CloseLabel => _localization.GetString("PerfDiag.Close");
    public string TabOverviewLabel => _localization.GetString("PerfDiag.TabOverview");
    public string TabObjectsResourcesLabel => _localization.GetString("PerfDiag.TabObjectsResources");
    public string TabIoHandlesLabel => _localization.GetString("PerfDiag.TabIoHandles");
    public string TabQueuesOpsLabel => _localization.GetString("PerfDiag.TabQueuesOps");
    public string TabCachesLabel => _localization.GetString("PerfDiag.TabCaches");
    public string TabTimingsLabel => _localization.GetString("PerfDiag.TabTimings");
    public string SectionRamLabel => _localization.GetString("PerfDiag.SectionRam");
    public string SectionVramLabel => _localization.GetString("PerfDiag.SectionVram");
    public string SectionPressureLabel => _localization.GetString("PerfDiag.SectionPressure");
    public string SectionBudgetsLabel => _localization.GetString("PerfDiag.SectionBudgets");
    public string SectionObjectsLabel => _localization.GetString("PerfDiag.SectionObjects");
    public string SectionResidentLabel => _localization.GetString("PerfDiag.SectionResident");
    public string SectionResidentBreakdownLabel => _localization.GetString("PerfDiag.SectionResidentBreakdown");
    public string SectionHandlesLabel => _localization.GetString("PerfDiag.SectionHandles");
    public string SectionIoLabel => _localization.GetString("PerfDiag.SectionIo");
    public string SectionQueuesLabel => _localization.GetString("PerfDiag.SectionQueues");
    public string SectionWorkloadLanesLabel => _localization.GetString("PerfDiag.SectionWorkloadLanes");
    public string SectionActiveOpsLabel => _localization.GetString("PerfDiag.SectionActiveOps");
    public string SectionCachesLabel => _localization.GetString("PerfDiag.SectionCaches");
    public string SectionLoadTimesLabel => _localization.GetString("PerfDiag.SectionLoadTimes");
    public string SectionExportTimesLabel => _localization.GetString("PerfDiag.SectionExportTimes");
    public string SectionFrameTimesLabel => _localization.GetString("PerfDiag.SectionFrameTimes");
    public string ColCategoryLabel => _localization.GetString("PerfDiag.ColCategory");
    public string ColLeasesLabel => _localization.GetString("PerfDiag.ColLeases");
    public string ColReservedLabel => _localization.GetString("PerfDiag.ColReserved");
    public string ColRetainedLabel => _localization.GetString("PerfDiag.ColRetained");
    public string ColPeakLabel => _localization.GetString("PerfDiag.ColPeak");
    public string ColWaitsLabel => _localization.GetString("PerfDiag.ColWaits");
    public string ColDeniedLabel => _localization.GetString("PerfDiag.ColDenied");
    public string ColResidentLabel => _localization.GetString("PerfDiag.ColResident");
    public string ColPersistedLabel => _localization.GetString("PerfDiag.ColPersisted");
    public string ColLaneLabel => _localization.GetString("PerfDiag.ColLane");
    public string ColActiveLabel => _localization.GetString("PerfDiag.ColActive");
    public string ColInteractiveLabel => _localization.GetString("PerfDiag.ColInteractive");
    public string ColNormalLabel => _localization.GetString("PerfDiag.ColNormal");
    public string ColBackgroundLabel => _localization.GetString("PerfDiag.ColBackground");
    public string ColLatencyLabel => _localization.GetString("PerfDiag.ColLatency");
    public string ColAcquiredLabel => _localization.GetString("PerfDiag.ColAcquired");
    public string ColCanceledLabel => _localization.GetString("PerfDiag.ColCanceled");
    public string ColHitsLabel => _localization.GetString("PerfDiag.ColHits");
    public string ColMissesLabel => _localization.GetString("PerfDiag.ColMisses");
    public string ColRatioLabel => _localization.GetString("PerfDiag.ColRatio");
    public string ColEvictionsLabel => _localization.GetString("PerfDiag.ColEvictions");
    public string ColReclaimedLabel => _localization.GetString("PerfDiag.ColReclaimed");
    public string ColStageLabel => _localization.GetString("PerfDiag.ColStage");
    public string ColCountLabel => _localization.GetString("PerfDiag.ColCount");
    public string ColMeanLabel => _localization.GetString("PerfDiag.ColMean");
    public string ColP50Label => _localization.GetString("PerfDiag.ColP50");
    public string ColP95Label => _localization.GetString("PerfDiag.ColP95");
    public string ColP99Label => _localization.GetString("PerfDiag.ColP99");
    public string ColMaxLabel => _localization.GetString("PerfDiag.ColMax");
    public string ColLastLabel => _localization.GetString("PerfDiag.ColLast");
    public string InactiveHint => _localization.GetString("PerfDiag.InactiveHint");
    public string NoEntriesText => _localization.GetString("PerfDiag.NoEntries");

    public bool IsDetailedCollectionEnabled
    {
        get => _isDetailedCollectionEnabled;
        set
        {
            if (_disposed)
            {
                return;
            }

            if (value == _isDetailedCollectionEnabled)
            {
                return;
            }

            ApplyDetailedCollectionState(value);
        }
    }

    public bool IsAutoRefreshActive
    {
        get => _isAutoRefreshActive;
        private set => SetProperty(ref _isAutoRefreshActive, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string LastCapturedText
    {
        get => _lastCapturedText;
        private set => SetProperty(ref _lastCapturedText, value);
    }

    public string RamSummary { get => _ramSummary; private set => SetProperty(ref _ramSummary, value); }
    public string VramSummary { get => _vramSummary; private set => SetProperty(ref _vramSummary, value); }
    public string VramBackendText { get => _vramBackendText; private set => SetProperty(ref _vramBackendText, value); }
    public string PressureSummary { get => _pressureSummary; private set => SetProperty(ref _pressureSummary, value); }
    public string PressureDirectivesText { get => _pressureDirectivesText; private set => SetProperty(ref _pressureDirectivesText, value); }
    public string ObjectsSummary { get => _objectsSummary; private set => SetProperty(ref _objectsSummary, value); }
    public string ResidentSummary { get => _residentSummary; private set => SetProperty(ref _residentSummary, value); }
    public string HandlesSummary { get => _handlesSummary; private set => SetProperty(ref _handlesSummary, value); }
    public string IoSummary { get => _ioSummary; private set => SetProperty(ref _ioSummary, value); }
    public string QueuesSummary { get => _queuesSummary; private set => SetProperty(ref _queuesSummary, value); }
    public string ActiveOpsSummary { get => _activeOpsSummary; private set => SetProperty(ref _activeOpsSummary, value); }
    public string CachesSummary { get => _cachesSummary; private set => SetProperty(ref _cachesSummary, value); }
    public string ShaderCacheSummary { get => _shaderCacheSummary; private set => SetProperty(ref _shaderCacheSummary, value); }
    public string FrameTimesSummary { get => _frameTimesSummary; private set => SetProperty(ref _frameTimesSummary, value); }
    public string ExportedItemsText { get => _exportedItemsText; private set => SetProperty(ref _exportedItemsText, value); }
    public bool HasBudgets { get => _hasBudgets; private set => SetProperty(ref _hasBudgets, value); }
    public bool HasVramCategories { get => _hasVramCategories; private set => SetProperty(ref _hasVramCategories, value); }
    public bool HasResidentCategories { get => _hasResidentCategories; private set => SetProperty(ref _hasResidentCategories, value); }
    public bool HasQueueLanes { get => _hasQueueLanes; private set => SetProperty(ref _hasQueueLanes, value); }
    public bool HasActiveOps { get => _hasActiveOps; private set => SetProperty(ref _hasActiveOps, value); }
    public bool HasCaches { get => _hasCaches; private set => SetProperty(ref _hasCaches, value); }
    public bool HasLoadTimings { get => _hasLoadTimings; private set => SetProperty(ref _hasLoadTimings, value); }
    public bool HasExportTimings { get => _hasExportTimings; private set => SetProperty(ref _hasExportTimings, value); }
    public bool HasFrameTimingRows { get => _hasFrameTimingRows; private set => SetProperty(ref _hasFrameTimingRows, value); }
    public bool IsIoDetailedActive { get => _isIoDetailedActive; private set => SetProperty(ref _isIoDetailedActive, value); }
    public bool IsLoadingDetailedActive { get => _isLoadingDetailedActive; private set => SetProperty(ref _isLoadingDetailedActive, value); }
    public bool IsExportDetailedActive { get => _isExportDetailedActive; private set => SetProperty(ref _isExportDetailedActive, value); }
    public bool HasFrameTimingData { get => _hasFrameTimingData; private set => SetProperty(ref _hasFrameTimingData, value); }

    public void Activate(Func<TimeSpan, Action, IDisposable>? refreshTimerFactory = null, bool enableDetailedCollectionOnOpen = false)
    {
        if (_disposed)
        {
            return;
        }

        _isActive = true;
        _refreshTimerFactory = refreshTimerFactory;

        if (enableDetailedCollectionOnOpen)
        {
            ApplyDetailedCollectionState(true);
        }
        else if (_isDetailedCollectionEnabled)
        {
            StartRefreshTimerIfAllowed();
        }

        RefreshSnapshot(includeOsProbes: true);
    }

    public void Deactivate()
    {
        _isActive = false;
        Interlocked.Increment(ref _refreshGeneration);
        _refreshTimerFactory = null;
        StopRefreshTimer();
        ReleaseDetailedLeases();

        if (_isDetailedCollectionEnabled)
        {
            _isDetailedCollectionEnabled = _sampler.MetricsHub.IsDetailedCollectionEnabled;
            OnPropertyChanged(nameof(IsDetailedCollectionEnabled));
            OnPropertyChanged(nameof(DetailedStateBadge));
        }
    }

    public void RefreshSnapshot(bool includeOsProbes = true)
    {
        if (_disposed)
        {
            return;
        }

        var snapshot = _sampler.CaptureSnapshot(includeOsProbes);
        _dispatchToUi(() => ApplySnapshot(snapshot));
    }

    public void TriggerBackgroundRefresh(bool includeOsProbes = true)
    {
        if (_disposed || !_isActive)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0)
        {
            return;
        }

        int captureGeneration = Volatile.Read(ref _refreshGeneration);
        _ = Task.Run(() =>
        {
            try
            {
                if (_disposed || !_isActive || captureGeneration != Volatile.Read(ref _refreshGeneration))
                {
                    return;
                }

                var snapshot = _sampler.CaptureSnapshot(includeOsProbes);
                if (_disposed || !_isActive || captureGeneration != Volatile.Read(ref _refreshGeneration))
                {
                    return;
                }

                _dispatchToUi(() =>
                {
                    if (!_disposed && _isActive && captureGeneration == Volatile.Read(ref _refreshGeneration))
                    {
                        ApplySnapshot(snapshot);
                    }
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
            finally
            {
                Volatile.Write(ref _refreshInFlight, 0);
            }
        });
    }

    public void ResetCounters()
    {
        if (_disposed)
        {
            return;
        }

        _sampler.MetricsHub.ResetCounters();
        RefreshSnapshot(includeOsProbes: true);
        StatusMessage = _localization.GetString("PerfDiag.StatusReset");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _localization.CultureChanged -= OnCultureChanged;
        Deactivate();
        if (_ownsSampler)
        {
            _sampler.Dispose();
        }

        ToggleDetailedCollectionCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
        ResetCountersCommand.NotifyCanExecuteChanged();
        CopySummaryCommand.NotifyCanExecuteChanged();
        ExportReportCommand.NotifyCanExecuteChanged();
    }

    private void ToggleDetailedCollection()
    {
        if (_disposed)
        {
            return;
        }

        ApplyDetailedCollectionState(!_isDetailedCollectionEnabled);
    }

    private void ApplyDetailedCollectionState(bool enable)
    {
        Interlocked.Increment(ref _refreshGeneration);
        if (enable)
        {
            _detailedSessionLease ??= _sampler.MetricsHub.BeginDetailedSession();
            _providerRegistrationLease ??= _sampler.AcquireHubProviderRegistration();
            _isDetailedCollectionEnabled = true;
            OnPropertyChanged(nameof(IsDetailedCollectionEnabled));
            OnPropertyChanged(nameof(DetailedStateBadge));
            StartRefreshTimerIfAllowed();
            RefreshSnapshot(includeOsProbes: true);
            StatusMessage = _localization.GetString("PerfDiag.StatusDetailedEnabled");
            return;
        }

        StopRefreshTimer();
        ReleaseDetailedLeases();
        _isDetailedCollectionEnabled = _sampler.MetricsHub.IsDetailedCollectionEnabled;
        OnPropertyChanged(nameof(IsDetailedCollectionEnabled));
        OnPropertyChanged(nameof(DetailedStateBadge));
        RefreshSnapshot(includeOsProbes: true);
        StatusMessage = _localization.GetString("PerfDiag.StatusDetailedDisabled");
    }

    private void ReleaseDetailedLeases()
    {
        Interlocked.Exchange(ref _providerRegistrationLease, null)?.Dispose();
        Interlocked.Exchange(ref _detailedSessionLease, null)?.Dispose();
    }

    private void StartRefreshTimerIfAllowed()
    {
        StopRefreshTimer();
        if (!_isActive || !_isDetailedCollectionEnabled || _refreshTimerFactory == null || _disposed)
        {
            return;
        }

        _refreshTimerLease = _refreshTimerFactory(DefaultRefreshInterval, () => TriggerBackgroundRefresh(includeOsProbes: true));
        IsAutoRefreshActive = _refreshTimerLease != null;
    }

    private void StopRefreshTimer()
    {
        var timer = Interlocked.Exchange(ref _refreshTimerLease, null);
        timer?.Dispose();
        IsAutoRefreshActive = false;
    }

    private async Task CopySummaryAsync()
    {
        if (_disposed)
        {
            return;
        }

        var snapshot = LastSnapshot ?? await Task.Run(() => _sampler.CaptureSnapshot(includeOsProbes: true)).ConfigureAwait(false);
        var report = PerformanceReportExporter.CreateReport(snapshot, _appVersion);
        var summary = PerformanceReportExporter.FormatPlainTextSummary(report);

        bool copied = false;
        if (CopyToClipboardAsync != null)
        {
            copied = await CopyToClipboardAsync(summary).ConfigureAwait(false);
        }
        else if (_dialogService != null)
        {
            copied = await _dialogService.CopyTextToClipboardAsync(summary).ConfigureAwait(false);
        }

        _dispatchToUi(() =>
        {
            StatusMessage = copied
                ? _localization.GetString("PerfDiag.StatusCopied")
                : _localization.GetString("PerfDiag.StatusCopyUnavailable");
        });
    }

    private async Task ExportReportAsync()
    {
        if (_disposed || _dialogService == null)
        {
            return;
        }

        string suggestedName = string.Create(
            CultureInfo.InvariantCulture,
            $"assetstudio-performance-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json");

        string? outputPath = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: _localization.GetString("PerfDiag.SaveDialogTitle"),
            suggestedFileName: suggestedName,
            defaultExtension: "json",
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec(_localization.GetString("PerfDiag.SaveFilterJson"), "*.json")
            },
            showOverwritePrompt: true));

        if (string.IsNullOrWhiteSpace(outputPath) || _disposed)
        {
            return;
        }

        try
        {
            await Task.Run(() => _sampler.ExportRegressionReport(outputPath, _appVersion, includeOsProbes: true)).ConfigureAwait(false);
            string fileName = Path.GetFileName(outputPath);
            _dispatchToUi(() =>
            {
                StatusMessage = _localization.FormatString("PerfDiag.StatusExported", fileName);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            string safeError = ex.GetType().Name;
            _dispatchToUi(() =>
            {
                StatusMessage = _localization.FormatString("PerfDiag.StatusExportFailed", safeError);
            });
        }
    }

    private void ApplySnapshot(PerformanceMetricSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        LastSnapshot = snapshot;
        _isDetailedCollectionEnabled = snapshot.DetailedCollectionEnabled;
        OnPropertyChanged(nameof(IsDetailedCollectionEnabled));
        OnPropertyChanged(nameof(DetailedStateBadge));

        string capturedText = _localization.FormatDateTime(snapshot.CapturedUtc.LocalDateTime, "T");
        LastCapturedText = capturedText;

        ApplyRam(snapshot.Ram);
        ApplyVram(snapshot.Vram);
        ApplyPressureAndBudgets(snapshot.MemoryPressure, snapshot.BudgetsByCategory);
        ApplyObjects(snapshot.Objects);
        ApplyResidentResources(snapshot.ResidentResources);
        ApplyFileHandles(snapshot.FileHandles);
        ApplyIoActivity(snapshot.IoActivity);
        ApplyQueues(snapshot.Queues);
        ApplyActiveOperations(snapshot.ActiveOperations);
        ApplyCaches(snapshot.Caches);
        ApplyTimings(snapshot.LoadingTimes, snapshot.ExportTimes, snapshot.FrameTimes);

        StatusMessage = _localization.FormatString("PerfDiag.StatusRefreshed", capturedText);
    }

    private void ApplyRam(PerformanceRamSnapshot ram)
    {
        RamRows.Clear();
        if (!ram.IsAvailable)
        {
            RamSummary = _localization.GetString("PerfDiag.Unavailable");
            return;
        }

        RamSummary = $"{_localization.FormatByteSize(ram.WorkingSetBytes)} / {_localization.FormatByteSize(ram.TotalPhysicalBytes)}";
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowWorkingSet"), _localization.FormatByteSize(ram.WorkingSetBytes)));
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPrivateMemory"), _localization.FormatByteSize(ram.PrivateMemoryBytes)));
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowManagedHeap"), _localization.FormatByteSize(ram.ManagedHeapBytes)));
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowAvailablePhysical"), _localization.FormatByteSize(ram.AvailablePhysicalBytes)));
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowTotalPhysical"), _localization.FormatByteSize(ram.TotalPhysicalBytes)));
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowGcCollections"), $"{ram.Gen0Collections} / {ram.Gen1Collections} / {ram.Gen2Collections}"));
        RamRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowGcPauseTime"), $"{ram.GcPauseTimePercentage.ToString("0.00", _localization.CurrentCulture)}%"));
    }

    private void ApplyVram(PerformanceVramSnapshot vram)
    {
        VramRows.Clear();
        VramCategoryRows.Clear();

        if (!vram.IsAvailable)
        {
            VramBackendText = _localization.GetString("PerfDiag.Unavailable");
            VramSummary = _localization.GetString("PerfDiag.Unavailable");
            HasVramCategories = false;
            return;
        }

        VramBackendText = vram.BackendName;
        VramSummary = vram.DedicatedBudgetBytes > 0
            ? $"{_localization.FormatByteSize(vram.DedicatedUsedBytes)} / {_localization.FormatByteSize(vram.DedicatedBudgetBytes)}"
            : _localization.FormatByteSize(vram.DedicatedUsedBytes);

        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowGraphicsEngine"), vram.BackendName));
        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowUsedMemory"), _localization.FormatByteSize(vram.DedicatedUsedBytes)));
        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowAvailableBudget"), vram.DedicatedBudgetBytes > 0 ? _localization.FormatByteSize(vram.DedicatedBudgetBytes) : _localization.GetString("PerfDiag.Unavailable")));
        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowSharedHostMemory"), _localization.FormatByteSize(vram.SharedHostBytes)));
        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowUnifiedOverlapAvoided"), _localization.FormatByteSize(vram.UmaAvoidedDoubleCountBytes)));
        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowActiveGpuDevices"), _localization.FormatNumber(vram.ResidentResourceCount)));
        VramRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowFragmentation"), $"{(vram.FragmentationRatio * 100.0).ToString("0.0", _localization.CurrentCulture)}%"));

        for (int i = 0; i < vram.Categories.Count; i++)
        {
            var cat = vram.Categories[i];
            VramCategoryRows.Add(new PerformanceKeyValueRow(cat.Category, _localization.FormatByteSize(cat.Bytes)));
        }

        HasVramCategories = VramCategoryRows.Count > 0;
    }

    private void ApplyPressureAndBudgets(
        PerformanceMemoryPressureSnapshot pressure,
        System.Collections.Generic.IReadOnlyList<PerformanceCategoryBudgetEntry> budgets)
    {
        PressureRows.Clear();
        if (!pressure.IsAvailable)
        {
            PressureSummary = _localization.GetString("PerfDiag.Unavailable");
            PressureDirectivesText = string.Empty;
        }
        else
        {
            PressureSummary = $"{pressure.Level} ({pressure.MemoryLoadPercent.ToString("0.0", _localization.CurrentCulture)}%)";
            PressureDirectivesText = pressure.ActiveDirectives;
            PressureRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPressureLevel"), pressure.Level));
            PressureRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowSystemMemoryLoad"), $"{pressure.MemoryLoadPercent.ToString("0.0", _localization.CurrentCulture)}%"));
            PressureRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowBudgetUtilization"), $"{(pressure.PressureRatio * 100.0).ToString("0.0", _localization.CurrentCulture)}%"));
            PressureRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowLastRecoveryReclaimed"), _localization.FormatByteSize(pressure.LastRecoveryReclaimedBytes)));
            if (!string.IsNullOrWhiteSpace(pressure.ActiveDirectives))
            {
                PressureRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowActiveActions"), pressure.ActiveDirectives));
            }
        }

        BudgetRows.Clear();
        for (int i = 0; i < budgets.Count; i++)
        {
            var b = budgets[i];
            BudgetRows.Add(new PerformanceBudgetRowViewModel(
                Category: b.Category,
                ActiveLeases: b.ActiveLeases,
                ReservedText: _localization.FormatByteSize(b.ReservedBytes),
                RetainedText: _localization.FormatByteSize(b.RetainedPoolBytes),
                PeakText: _localization.FormatByteSize(b.PeakBytes),
                BackpressureCount: b.BackpressureCount,
                DeniedCount: b.DeniedCount));
        }

        HasBudgets = BudgetRows.Count > 0;
    }

    private void ApplyObjects(PerformanceObjectCountsSnapshot objects)
    {
        ObjectRows.Clear();
        string matText = objects.MaterializedAvailable ? _localization.FormatNumber(objects.ActiveMaterializedObjects) : _localization.GetString("PerfDiag.Unavailable");
        string idxText = objects.IndexedAvailable ? _localization.FormatNumber(objects.IndexedObjects) : _localization.GetString("PerfDiag.Unavailable");
        ObjectsSummary = _localization.FormatString("PerfDiag.SummaryObjects", matText, idxText);

        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowMaterializedObjects"), matText));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowCachedObjects"), objects.MaterializedAvailable ? _localization.FormatNumber(objects.LruCachedObjects) : _localization.GetString("PerfDiag.Unavailable")));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowObjectDecodes"), _localization.FormatNumber(objects.MaterializationDecodeCount)));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowCoalescedLoads"), _localization.FormatNumber(objects.CoalescedMaterializationCount)));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowIndexedObjects"), idxText));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowIndexedOrigins"), objects.IndexedAvailable ? _localization.FormatNumber(objects.OriginCount) : _localization.GetString("PerfDiag.Unavailable")));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowInternedStrings"), _localization.FormatNumber(objects.InternedStringCount)));
        ObjectRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowSemanticLinks"), objects.IndexedAvailable ? _localization.FormatNumber(objects.SemanticEdgeCount) : _localization.GetString("PerfDiag.Unavailable")));
    }

    private void ApplyResidentResources(PerformanceResidentResourcesSnapshot resident)
    {
        ResidentRows.Clear();
        ResidentCategoryRows.Clear();
        ResidentSummary = _localization.FormatString("PerfDiag.SummaryResident", _localization.FormatByteSize(resident.TotalResidentBytes));

        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowTotalResident"), _localization.FormatByteSize(resident.TotalResidentBytes)));
        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowTotalPersisted"), _localization.FormatByteSize(resident.TotalPersistedBytes)));
        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowTrackedResources"), _localization.FormatNumber(resident.TrackedResourceCount)));
        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPinnedResources"), _localization.FormatNumber(resident.PinnedResourceCount)));
        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowBlockStreamCache"), _localization.FormatByteSize(resident.BlockStreamCachedBytes)));
        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowGpuResidentCount"), _localization.FormatNumber(resident.GpuResidentCount)));
        ResidentRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowGpuResidentMemory"), _localization.FormatByteSize(resident.GpuResidentBytes)));

        for (int i = 0; i < resident.ByCategory.Count; i++)
        {
            var cat = resident.ByCategory[i];
            ResidentCategoryRows.Add(new PerformanceResidentCategoryRowViewModel(
                cat.Category,
                _localization.FormatByteSize(cat.ResidentBytes),
                _localization.FormatByteSize(cat.PersistedBytes)));
        }

        HasResidentCategories = ResidentCategoryRows.Count > 0;
    }

    private void ApplyFileHandles(PerformanceFileHandlesSnapshot handles)
    {
        HandleRows.Clear();
        string osHandlesText = handles.IsProcessOsHandleCountAvailable
            ? _localization.FormatNumber(handles.ProcessOsHandleCount)
            : _localization.GetString("PerfDiag.Unavailable");
        HandlesSummary = _localization.FormatString(
            "PerfDiag.SummaryHandles",
            _localization.FormatNumber(handles.PooledOpenHandles),
            _localization.FormatNumber(handles.PooledRegisteredEntries),
            osHandlesText);

        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPooledOpenHandles"), _localization.FormatNumber(handles.PooledOpenHandles)));
        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowRegisteredPoolEntries"), _localization.FormatNumber(handles.PooledRegisteredEntries)));
        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPoolEvictions"), _localization.FormatNumber(handles.PoolEvictionCount)));
        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPoolReopens"), _localization.FormatNumber(handles.PoolReopenCount)));
        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowIndexConnectionsOpened"), _localization.FormatNumber(handles.SqliteReadConnectionsOpened)));
        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowIndexConnectionReuses"), _localization.FormatNumber(handles.SqliteReadPoolHits)));
        HandleRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowSystemOpenHandles"), osHandlesText));
    }

    private void ApplyIoActivity(PerformanceIoActivitySnapshot io)
    {
        IoRows.Clear();
        IsIoDetailedActive = io.IsDetailedActive;
        IoSummary = io.IsDetailedActive
            ? _localization.FormatString("PerfDiag.SummaryIo", _localization.FormatByteSize(io.ReadBytes), _localization.FormatByteSize(io.WriteBytes))
            : _localization.GetString("PerfDiag.DetailedInactiveBadge");

        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowReadOps"), _localization.FormatNumber(io.ReadOps)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowBytesRead"), _localization.FormatByteSize(io.ReadBytes)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowWriteOps"), _localization.FormatNumber(io.WriteOps)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowBytesWritten"), _localization.FormatByteSize(io.WriteBytes)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowSeekOps"), _localization.FormatNumber(io.SeekOps)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowDecompressedBlocks"), _localization.FormatNumber(io.DecompressedBlockReads)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowDecompressedBytes"), _localization.FormatByteSize(io.DecompressedBytes)));
        IoRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowDirectCopyReads"), _localization.FormatByteSize(io.DirectZeroCopyReadBytes)));
    }

    private void ApplyQueues(PerformanceQueuesSnapshot queues)
    {
        QueueRows.Clear();
        QueueLaneRows.Clear();
        QueuesSummary = _localization.FormatString("PerfDiag.SummaryQueues", _localization.FormatNumber(queues.GlobalActiveWorkers));

        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowActiveWorkers"), _localization.FormatNumber(queues.GlobalActiveWorkers)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPendingIndexWrites"), _localization.FormatNumber(queues.SqlitePendingSemanticWrites)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPendingPreviewWrites"), _localization.FormatNumber(queues.SqlitePendingPreviewWrites)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPendingPreviewBytes"), _localization.FormatByteSize(queues.SqlitePendingPreviewBytes)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowPendingThumbnailWrites"), _localization.FormatNumber(queues.ThumbnailPendingWrites)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowExportInFlightBytes"), _localization.FormatByteSize(queues.ExportPipelineInFlightBytes)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowExportPeakInFlightBytes"), _localization.FormatByteSize(queues.ExportPipelinePeakInFlightBytes)));
        QueueRows.Add(new PerformanceKeyValueRow(_localization.GetString("PerfDiag.RowExportQueueWaits"), _localization.FormatNumber(queues.ExportPipelineBackpressureWaits)));

        for (int i = 0; i < queues.Lanes.Count; i++)
        {
            var lane = queues.Lanes[i];
            QueueLaneRows.Add(new PerformanceQueueLaneRowViewModel(
                LaneName: lane.LaneName,
                ActiveCount: lane.ActiveCount,
                QueuedInteractive: lane.QueuedInteractive,
                QueuedNormal: lane.QueuedNormal,
                QueuedBackground: lane.QueuedBackground,
                ObservedLatencyText: FormatMs(lane.ObservedLatencyMs),
                TotalAcquired: lane.TotalAcquired,
                TotalCancelled: lane.TotalCancelled));
        }

        HasQueueLanes = QueueLaneRows.Count > 0;
    }

    private void ApplyActiveOperations(PerformanceActiveOperationsSnapshot ops)
    {
        ActiveOperationRows.Clear();
        ActiveOpsSummary = _localization.FormatNumber(ops.TotalActive);

        for (int i = 0; i < ops.ByKind.Count; i++)
        {
            var op = ops.ByKind[i];
            ActiveOperationRows.Add(new PerformanceKeyValueRow(op.Kind, _localization.FormatNumber(op.ActiveCount)));
        }

        HasActiveOps = ActiveOperationRows.Count > 0;
    }

    private void ApplyCaches(PerformanceCachesSnapshot caches)
    {
        CacheRows.Clear();
        CachesSummary = _localization.FormatString(
            "PerfDiag.SummaryCaches",
            (caches.OverallHitRatio * 100.0).ToString("0.0", _localization.CurrentCulture),
            _localization.FormatNumber(caches.TotalHits),
            _localization.FormatNumber(caches.TotalMisses));
        ShaderCacheSummary = _localization.FormatString(
            "PerfDiag.SummaryShaderCache",
            _localization.FormatNumber(caches.ShaderMemoryHits),
            _localization.FormatNumber(caches.ShaderDiskHits),
            _localization.FormatNumber(caches.ShaderDiskMisses),
            _localization.FormatNumber(caches.ShaderInvalidations));

        for (int i = 0; i < caches.Categories.Count; i++)
        {
            var cat = caches.Categories[i];
            CacheRows.Add(new PerformanceCacheRowViewModel(
                Category: cat.Category,
                Hits: cat.Hits,
                Misses: cat.Misses,
                HitRatioText: $"{(cat.HitRatio * 100.0).ToString("0.0", _localization.CurrentCulture)}%",
                Evictions: cat.Evictions,
                ResidentText: _localization.FormatByteSize(cat.ResidentBytes),
                PersistedText: _localization.FormatByteSize(cat.PersistedBytes),
                ReclaimedText: _localization.FormatByteSize(cat.ReclaimedBytes)));
        }

        HasCaches = CacheRows.Count > 0;
    }

    private void ApplyTimings(
        PerformanceLoadingTimesSnapshot loading,
        PerformanceExportTimesSnapshot export,
        PerformanceFrameTimeSnapshot frames)
    {
        IsLoadingDetailedActive = loading.IsDetailedActive;
        IsExportDetailedActive = export.IsDetailedActive;
        ExportedItemsText = _localization.FormatNumber(export.ExportedItemCount);

        LoadingTimingRows.Clear();
        for (int i = 0; i < loading.Stages.Count; i++)
        {
            var stage = loading.Stages[i];
            LoadingTimingRows.Add(ToTimingRow(stage.Stage, stage.Stats));
        }
        HasLoadTimings = LoadingTimingRows.Count > 0;

        ExportTimingRows.Clear();
        for (int i = 0; i < export.Stages.Count; i++)
        {
            var stage = export.Stages[i];
            ExportTimingRows.Add(ToTimingRow(stage.Stage, stage.Stats));
        }
        HasExportTimings = ExportTimingRows.Count > 0;

        FrameTimingRows.Clear();
        HasFrameTimingData = frames.IsAvailable;
        if (!frames.IsAvailable)
        {
            FrameTimesSummary = _localization.GetString("PerfDiag.Unavailable");
            HasFrameTimingRows = false;
            return;
        }

        FrameTimesSummary = _localization.FormatString(
            "PerfDiag.SummaryFrameTimes",
            frames.BackendName,
            FormatMs(frames.TotalFrameMs.MeanMs),
            FormatMs(frames.TotalFrameMs.P95Ms));
        FrameTimingRows.Add(ToTimingRow(_localization.GetString("PerfDiag.StageTotalFrame"), frames.TotalFrameMs));
        FrameTimingRows.Add(ToTimingRow(_localization.GetString("PerfDiag.StagePreparation"), frames.PreparationMs));
        FrameTimingRows.Add(ToTimingRow(_localization.GetString("PerfDiag.StageDraw"), frames.DrawMs));
        FrameTimingRows.Add(ToTimingRow(_localization.GetString("PerfDiag.StagePostProcessing"), frames.PostProcessingMs));
        FrameTimingRows.Add(ToTimingRow(_localization.GetString("PerfDiag.StageFinalOutput"), frames.FinalCopyMs));
        if (frames.GpuFrameMs != null)
        {
            FrameTimingRows.Add(ToTimingRow(_localization.GetString("PerfDiag.StageGpuFrame"), frames.GpuFrameMs));
        }

        HasFrameTimingRows = FrameTimingRows.Count > 0;
    }

    private PerformanceTimingRowViewModel ToTimingRow(string stage, PerformanceDurationSummary stats)
    {
        return new PerformanceTimingRowViewModel(
            Stage: stage,
            Count: stats.Count,
            MeanText: stats.Count > 0 ? FormatMs(stats.MeanMs) : "—",
            P50Text: stats.Count > 0 ? FormatMs(stats.P50Ms) : "—",
            P95Text: stats.Count > 0 ? FormatMs(stats.P95Ms) : "—",
            P99Text: stats.Count > 0 ? FormatMs(stats.P99Ms) : "—",
            MaxText: stats.Count > 0 ? FormatMs(stats.MaxMs) : "—",
            LastText: stats.Count > 0 ? FormatMs(stats.LastMs) : "—");
    }

    private string FormatMs(double ms)
        => $"{ms.ToString("0.00", _localization.CurrentCulture)} ms";

    private void OnCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        OnPropertyChanged(string.Empty);
        if (LastSnapshot != null)
        {
            ApplySnapshot(LastSnapshot);
        }
    }
}
