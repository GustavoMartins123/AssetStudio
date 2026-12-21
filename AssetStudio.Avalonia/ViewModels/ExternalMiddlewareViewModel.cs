#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Middleware;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class ExternalKeyValueItemViewModel
    {
        public ExternalKeyValueItemViewModel(string key, string value)
        {
            Key = key;
            Value = value;
        }

        public string Key { get; }
        public string Value { get; }
    }

    public sealed class ExternalEventItemViewModel
    {
        public ExternalEventItemViewModel(ExternalEventDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            Descriptor = descriptor;
            Id = descriptor.Id;
            Name = string.IsNullOrWhiteSpace(descriptor.Name) ? descriptor.Id : descriptor.Name;
            Path = descriptor.Path ?? string.Empty;
            LinkedStreamsText = descriptor.StreamIds.Count > 0
                ? string.Join(", ", descriptor.StreamIds)
                : "-";
        }

        public ExternalEventDescriptor Descriptor { get; }
        public string Id { get; }
        public string Name { get; }
        public string Path { get; }
        public string LinkedStreamsText { get; }
    }

    public sealed class ExternalDiagnosticItemViewModel
    {
        public ExternalDiagnosticItemViewModel(ExternalDiagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            Diagnostic = diagnostic;
            Code = diagnostic.Code;
            Severity = diagnostic.Severity;
            SeverityText = diagnostic.Severity.ToString().ToUpperInvariant();
            Message = diagnostic.Message;
            Context = diagnostic.Context ?? string.Empty;
        }

        public ExternalDiagnostic Diagnostic { get; }
        public string Code { get; }
        public ExternalDiagnosticSeverity Severity { get; }
        public string SeverityText { get; }
        public string Message { get; }
        public string Context { get; }
    }

    public sealed class ExternalModuleMatrixItemViewModel
    {
        public ExternalModuleMatrixItemViewModel(ExternalModuleMatrixEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            Entry = entry;
            ModuleId = entry.ModuleId;
            DisplayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.ModuleId : entry.DisplayName;
            ExtensionsText = entry.SupportedExtensions.Count > 0
                ? string.Join(", ", entry.SupportedExtensions)
                : "(signature / custom)";
            CapabilitiesText = FormatCapabilities(entry.Capabilities);
            LicenseSpdx = string.IsNullOrWhiteSpace(entry.LicenseInfo.LicenseSpdx)
                ? "UNKNOWN"
                : entry.LicenseInfo.LicenseSpdx;
            RedistributableText = entry.LicenseInfo.Redistributable ? "Redistributable" : "Restricted";
            NativeOrSdkText = BuildRuntimeBadge(entry.LicenseInfo);
            LicenseNotes = entry.LicenseInfo.Notes ?? string.Empty;
        }

        public ExternalModuleMatrixEntry Entry { get; }
        public string ModuleId { get; }
        public string DisplayName { get; }
        public string ExtensionsText { get; }
        public string CapabilitiesText { get; }
        public string LicenseSpdx { get; }
        public string RedistributableText { get; }
        public string NativeOrSdkText { get; }
        public string LicenseNotes { get; }

        private static string FormatCapabilities(ExternalModuleCapability capabilities)
        {
            if (capabilities == ExternalModuleCapability.None)
            {
                return "None";
            }

            var flags = new List<string>(7);
            if (capabilities.HasFlag(ExternalModuleCapability.Detection)) flags.Add("Detect");
            if (capabilities.HasFlag(ExternalModuleCapability.ContainerInspection)) flags.Add("Inspect");
            if (capabilities.HasFlag(ExternalModuleCapability.AudioDecoding)) flags.Add("Decode");
            if (capabilities.HasFlag(ExternalModuleCapability.AudioPreview)) flags.Add("Preview");
            if (capabilities.HasFlag(ExternalModuleCapability.AudioExport)) flags.Add("AudioExport");
            if (capabilities.HasFlag(ExternalModuleCapability.MetadataExport)) flags.Add("Metadata");
            if (capabilities.HasFlag(ExternalModuleCapability.ProjectAssociation)) flags.Add("Associations");
            return string.Join(", ", flags);
        }

        private static string BuildRuntimeBadge(ExternalModuleLicenseInfo info)
        {
            string runtime = info.UsesNativeCode ? "Native" : "Managed C#";
            string sdk = info.RequiresExternalSdk ? "Requires External SDK" : "No External SDK";
            return $"{runtime} | {sdk}";
        }
    }

    public sealed class ExternalResourceItemViewModel
    {
        public ExternalResourceItemViewModel(
            ExternalResourceDescriptor descriptor,
            string moduleDisplayName)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            Descriptor = descriptor;
            ModuleDisplayName = string.IsNullOrWhiteSpace(moduleDisplayName)
                ? descriptor.ModuleId
                : moduleDisplayName;
            DisplayName = !string.IsNullOrWhiteSpace(descriptor.DisplayName)
                ? descriptor.DisplayName
                : (!string.IsNullOrWhiteSpace(descriptor.FilePath)
                    ? Path.GetFileName(descriptor.FilePath)
                    : descriptor.ResourceId);
            RelativePath = !string.IsNullOrWhiteSpace(descriptor.RelativePath)
                ? descriptor.RelativePath
                : descriptor.FilePath;
            FormatId = descriptor.FormatId;
            ModuleId = descriptor.ModuleId;
            Kind = descriptor.Kind;
            KindText = descriptor.Kind.ToString();
            StreamCount = descriptor.Streams.Count;
            EventCount = descriptor.Events.Count;
            FileSizeBytes = descriptor.FileSizeBytes;
            FileSizeText = ExternalMiddlewareFormatHelpers.FormatByteSize(descriptor.FileSizeBytes);
            IsProtected = descriptor.IsEncrypted || descriptor.ProtectionStatus != ExternalProtectionStatus.None;
            ProtectionBadge = IsProtected
                ? (descriptor.ProtectionStatus != ExternalProtectionStatus.None
                    ? descriptor.ProtectionStatus.ToString()
                    : "Encrypted")
                : string.Empty;
            DiagnosticCount = descriptor.Diagnostics.Count;
            HasDiagnostics = DiagnosticCount > 0;
            StreamCountText = StreamCount == 1 ? "1 stream" : $"{StreamCount} streams";
            SummarySubtitle = string.Create(
                CultureInfo.InvariantCulture,
                $"{ModuleDisplayName} | {FormatId} | {StreamCountText} | {FileSizeText}");
        }

        public ExternalResourceDescriptor Descriptor { get; }
        public string DisplayName { get; }
        public string RelativePath { get; }
        public string FormatId { get; }
        public string ModuleId { get; }
        public string ModuleDisplayName { get; }
        public ExternalResourceKind Kind { get; }
        public string KindText { get; }
        public int StreamCount { get; }
        public string StreamCountText { get; }
        public int EventCount { get; }
        public long FileSizeBytes { get; }
        public string FileSizeText { get; }
        public bool IsProtected { get; }
        public string ProtectionBadge { get; }
        public bool HasDiagnostics { get; }
        public int DiagnosticCount { get; }
        public string SummarySubtitle { get; }
    }

    public sealed class ExternalStreamItemViewModel
    {
        public ExternalStreamItemViewModel(
            ExternalResourceDescriptor parentResource,
            ExternalStreamDescriptor descriptor,
            bool canAudioPreview,
            bool canVideoPreview)
        {
            ArgumentNullException.ThrowIfNull(parentResource);
            ArgumentNullException.ThrowIfNull(descriptor);

            ParentResource = parentResource;
            Descriptor = descriptor;
            Name = !string.IsNullOrWhiteSpace(descriptor.Name) ? descriptor.Name : descriptor.Id;
            StreamId = descriptor.Id;
            Codec = string.IsNullOrWhiteSpace(descriptor.Codec) ? "Unknown" : descriptor.Codec;
            Channels = descriptor.Channels;
            SampleRate = descriptor.SampleRate;
            DurationSeconds = descriptor.DurationSeconds;
            IsDecodable = descriptor.IsDecodable;
            IsEncrypted = descriptor.IsEncrypted;
            ProtectionStatus = descriptor.ProtectionStatus;
            CanAudioPreview = canAudioPreview;
            CanVideoPreview = canVideoPreview;
            UnsupportedReason = descriptor.UnsupportedReason;

            ChannelsText = Channels > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{Channels} ch")
                : "-";
            SampleRateText = SampleRate > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{SampleRate} Hz")
                : "-";
            DurationText = ExternalMiddlewareFormatHelpers.FormatDuration(DurationSeconds);
            LoopText = FormatLoopText(descriptor);
            SizeText = descriptor.SizeBytes > 0
                ? ExternalMiddlewareFormatHelpers.FormatByteSize(descriptor.SizeBytes)
                : "-";
            DetailsText = BuildDetailsText(descriptor);
            StatusText = BuildStatusText(descriptor, canAudioPreview, canVideoPreview);
        }

        public ExternalResourceDescriptor ParentResource { get; }
        public ExternalStreamDescriptor Descriptor { get; }
        public string Name { get; }
        public string StreamId { get; }
        public string Codec { get; }
        public int Channels { get; }
        public string ChannelsText { get; }
        public int SampleRate { get; }
        public string SampleRateText { get; }
        public double DurationSeconds { get; }
        public string DurationText { get; }
        public string LoopText { get; }
        public bool IsDecodable { get; }
        public bool IsEncrypted { get; }
        public ExternalProtectionStatus ProtectionStatus { get; }
        public bool CanAudioPreview { get; }
        public bool CanVideoPreview { get; }
        public string? UnsupportedReason { get; }
        public string StatusText { get; }
        public string SizeText { get; }
        public string DetailsText { get; }

        private static string FormatLoopText(ExternalStreamDescriptor stream)
        {
            if (!stream.IsLooping)
            {
                return "-";
            }

            if (stream.LoopStart.HasValue && stream.LoopEnd.HasValue)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{stream.LoopStart.Value}..{stream.LoopEnd.Value}");
            }

            return "Loop";
        }

        private static string BuildDetailsText(ExternalStreamDescriptor stream)
        {
            if (stream.Metadata.TryGetValue("width", out var w)
                && stream.Metadata.TryGetValue("height", out var h))
            {
                if (stream.Metadata.TryGetValue("frameRate", out var fps) && !string.IsNullOrWhiteSpace(fps))
                {
                    return $"{w}x{h} @ {fps} fps";
                }

                return $"{w}x{h}";
            }

            if (stream.BitsPerSample > 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{stream.BitsPerSample}-bit");
            }

            if (stream.Metadata.TryGetValue("trackKind", out var trackKind) && !string.IsNullOrWhiteSpace(trackKind))
            {
                return trackKind;
            }

            return "-";
        }

        private static string BuildStatusText(
            ExternalStreamDescriptor stream,
            bool canAudioPreview,
            bool canVideoPreview)
        {
            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                return stream.ProtectionStatus != ExternalProtectionStatus.None
                    ? stream.ProtectionStatus.ToString()
                    : "Encrypted";
            }

            if (canAudioPreview)
            {
                return "Audio Preview";
            }

            if (canVideoPreview)
            {
                return "Video Preview";
            }

            if (stream.IsDecodable)
            {
                return "Decodable";
            }

            return "Metadata Only";
        }
    }

    public sealed class ExternalAudioPreviewPreparationResult
    {
        public bool Success { get; init; }
        public string StreamId { get; init; } = string.Empty;
        public byte[]? WavBytes { get; init; }
        public string SuggestedExtension { get; init; } = ".wav";
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int BitsPerSample { get; init; }
        public double PreviewDurationSeconds { get; init; }
        public double OriginalDurationSeconds { get; init; }
        public bool IsTruncated { get; init; }
        public string SummaryText { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class ExternalVideoPreviewPreparationResult
    {
        public bool Success { get; init; }
        public string? PreviewFilePath { get; init; }
        public bool IsTemporaryFile { get; init; }
        public string? TempDirectory { get; init; }
        public string? TrackId { get; init; }
        public string SummaryText { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class ExternalExportFailure
    {
        public ExternalExportFailure(string resourceName, string filePath, string errorMessage)
        {
            ResourceName = resourceName;
            FilePath = filePath;
            ErrorMessage = errorMessage;
        }

        public string ResourceName { get; }
        public string FilePath { get; }
        public string ErrorMessage { get; }
    }

    public sealed class ExternalBatchExportSummary
    {
        public bool Success { get; init; }
        public string OutputDirectory { get; init; } = string.Empty;
        public int ProcessedResourceCount { get; init; }
        public int SucceededResourceCount { get; init; }
        public int FailedResourceCount { get; init; }
        public int ExportedFileCount { get; init; }
        public int SkippedStreamCount { get; init; }
        public IReadOnlyList<string> ExportedFilePaths { get; init; } = Array.Empty<string>();
        public IReadOnlyList<ExternalExportFailure> Failures { get; init; } = Array.Empty<ExternalExportFailure>();
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string SummaryMessage { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
    }

    public sealed class ExternalSingleStreamExportResult
    {
        public bool Success { get; init; }
        public string StreamId { get; init; } = string.Empty;
        public string? OutputPath { get; init; }
        public long OutputSizeBytes { get; init; }
        public bool LoopChunkWritten { get; init; }
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class ExternalMiddlewareViewModel : ViewModelBase, IDisposable
    {
        public const string FilterAll = ExternalMiddlewareSessionService.FilterAll;
        public const string FilterFmod = ExternalMiddlewareSessionService.FilterFmod;
        public const string FilterWwise = ExternalMiddlewareSessionService.FilterWwise;
        public const string FilterCriwareAudio = ExternalMiddlewareSessionService.FilterCriwareAudio;
        public const string FilterExternalVideo = ExternalMiddlewareSessionService.FilterExternalVideo;
        public const string FilterAuxiliary = ExternalMiddlewareSessionService.FilterAuxiliary;

        private readonly ExternalMiddlewareSessionService _sessionService;
        private readonly bool _ownsSessionService;
        private readonly List<ExternalResourceItemViewModel> _allResources = new();

        private readonly AsyncRelayCommand _browseRootFolderCommand;
        private readonly AsyncRelayCommand _scanCommand;
        private readonly RelayCommand _cancelScanCommand;
        private readonly AsyncRelayCommand _exportSelectedCommand;
        private readonly AsyncRelayCommand _exportSelectedStreamCommand;
        private readonly AsyncRelayCommand _exportAllFilteredCommand;
        private readonly RelayCommand _clearFiltersCommand;
        private readonly RelayCommand _closeCommand;
        private readonly AsyncRelayCommand _audioPlayPauseCommand;
        private readonly RelayCommand _audioStopCommand;
        private readonly AsyncRelayCommand _videoPlayPauseCommand;
        private readonly RelayCommand _videoStopCommand;
        private readonly AsyncRelayCommand _videoPrepareCommand;
        private readonly RelayCommand _applyKeyProfilesCommand;
        private readonly RelayCommand _clearKeyProfilesCommand;

        private CancellationTokenSource? _activeScanCts;
        private ExternalDiscoveryReport? _lastReport;
        private string _scanRootDirectory;
        private string _searchText = string.Empty;
        private string _selectedModuleFilter = FilterAll;
        private string _selectedKindFilter = FilterAll;
        private bool _recursiveScan = true;
        private bool _probeUnknownExtensions;
        private bool _exportRawCopy;
        private bool _exportMetadataSidecar = true;
        private bool _decodeVideoAudioToWav;
        private string _userDecryptionKeyText = string.Empty;
        private string _userDecryptionSubkeyText = string.Empty;
        private string _fmodDecryptionKeyText = string.Empty;
        private string _keyProfilesJsonText = string.Empty;
        private ExternalMiddlewareKeyProfileSet _keyProfiles = ExternalMiddlewareKeyProfileSet.Empty;
        private string _keyProfileStatusText = "No key profiles active.";
        private bool _isScanning;
        private bool _isExporting;
        private string _statusText = "Select a folder and click Scan to discover external middleware resources.";
        private string _summaryBadgeText = "No scan run yet";
        private ExternalResourceItemViewModel? _selectedResource;
        private ExternalStreamItemViewModel? _selectedStream;
        private string _selectedResourceLicenseSummary = "Select a resource to view module and license information.";

        private bool _canPlaySelectedStream;
        private bool _isAudioLoading;
        private bool _isAudioPlaying;
        private bool _isAudioPaused;
        private string _audioPreviewSummary = "Select a decodable audio stream to preview.";
        private double _audioPositionSeconds;
        private double _audioDurationSeconds;
        private int _audioVolume = 80;

        private bool _canPreviewVideo;
        private bool _isVideoLoading;
        private bool _isVideoPlaying;
        private bool _isVideoPaused;
        private string _videoPreviewSummary = "Select an external video resource (.mp4, .webm, .mkv, .mov, .ogv, or .usm) to preview.";
        private string? _activeVideoPreviewPath;
        private bool _activeVideoPreviewIsTemporary;
        private double _videoPositionSeconds;
        private double _videoDurationSeconds;
        private int _videoVolume = 80;

        private bool _disposed;

        public ExternalMiddlewareViewModel(
            ExternalMiddlewareRegistry? registry = null,
            string? initialRootDirectory = null,
            Action<Action>? dispatchToUi = null)
            : this(registry, initialRootDirectory, dispatchToUi, sessionService: null)
        {
        }

        internal ExternalMiddlewareViewModel(
            ExternalMiddlewareRegistry? registry,
            string? initialRootDirectory,
            Action<Action>? dispatchToUi,
            ExternalMiddlewareSessionService? sessionService)
        {
            DispatchToUi = dispatchToUi;
            _ownsSessionService = sessionService == null;
            _sessionService = sessionService ?? new ExternalMiddlewareSessionService(registry);
            _scanRootDirectory = initialRootDirectory?.Trim() ?? string.Empty;

            FilteredResources = new ObservableCollection<ExternalResourceItemViewModel>();
            SelectedResourceStreams = new ObservableCollection<ExternalStreamItemViewModel>();
            SelectedDiagnostics = new ObservableCollection<ExternalDiagnosticItemViewModel>();
            AllDiagnostics = new ObservableCollection<ExternalDiagnosticItemViewModel>();
            ModuleMatrix = new ObservableCollection<ExternalModuleMatrixItemViewModel>();
            SelectedResourceMetadata = new ObservableCollection<ExternalKeyValueItemViewModel>();
            SelectedStreamMetadata = new ObservableCollection<ExternalKeyValueItemViewModel>();
            SelectedResourceEvents = new ObservableCollection<ExternalEventItemViewModel>();
            SelectedResourceAssociations = new ObservableCollection<ExternalKeyValueItemViewModel>();
            SelectedResourceCompanions = new ObservableCollection<string>();
            ActiveKeyProfileEntries = new ObservableCollection<ExternalKeyValueItemViewModel>();

            ModuleFilterOptions = _sessionService.BuildModuleFilterOptions();
            RefreshModuleMatrix();
            foreach (var diag in _sessionService.StartupDiagnostics)
            {
                AllDiagnostics.Add(new ExternalDiagnosticItemViewModel(diag));
            }

            _browseRootFolderCommand = new AsyncRelayCommand(BrowseRootFolderInternalAsync, () => !IsBusy);
            _scanCommand = new AsyncRelayCommand(ct => ScanAsync(ct), () => !IsBusy && !string.IsNullOrWhiteSpace(ScanRootDirectory));
            _cancelScanCommand = new RelayCommand(CancelActiveScan, () => IsScanning);
            _exportSelectedCommand = new AsyncRelayCommand(ExportSelectedInteractiveAsync, () => !IsBusy && SelectedResource != null);
            _exportSelectedStreamCommand = new AsyncRelayCommand(ExportSelectedStreamInteractiveAsync, () => !IsBusy && SelectedResource != null && SelectedStream != null);
            _exportAllFilteredCommand = new AsyncRelayCommand(ExportAllFilteredInteractiveAsync, () => !IsBusy && FilteredResources.Count > 0);
            _clearFiltersCommand = new RelayCommand(ClearFilters, HasActiveFilters);
            _closeCommand = new RelayCommand(Close);
            _audioPlayPauseCommand = new AsyncRelayCommand(ExecuteAudioPlayPauseAsync, () => CanPlaySelectedStream && !IsAudioLoading);
            _audioStopCommand = new RelayCommand(ExecuteAudioStop, () => CanPlaySelectedStream && !IsAudioLoading);
            _videoPlayPauseCommand = new AsyncRelayCommand(ExecuteVideoPlayPauseAsync, () => CanPreviewVideo && !IsVideoLoading);
            _videoStopCommand = new RelayCommand(ExecuteVideoStop, () => CanPreviewVideo && !IsVideoLoading);
            _videoPrepareCommand = new AsyncRelayCommand(ExecuteVideoPrepareAsync, () => CanPreviewVideo && !IsVideoLoading);
            _applyKeyProfilesCommand = new RelayCommand(ExecuteApplyKeyProfilesCommand, CanApplyKeyProfiles);
            _clearKeyProfilesCommand = new RelayCommand(ClearKeyProfiles, () => HasActiveKeyProfiles || !string.IsNullOrWhiteSpace(_keyProfilesJsonText) || !string.IsNullOrWhiteSpace(_userDecryptionKeyText) || !string.IsNullOrWhiteSpace(_userDecryptionSubkeyText) || !string.IsNullOrWhiteSpace(_fmodDecryptionKeyText));
        }

        public event Action? RequestClose;
        public event Action? PreviewSelectionChanged;

        public Func<string, string?, Task<string?>>? PickFolderAsync { get; set; }
        public Func<string, string, Task>? ShowMessageAsync { get; set; }
        public Func<string, string, Task>? ShowErrorAsync { get; set; }
        public Action<string>? OpenFolderInShell { get; set; }
        public Action<Action>? DispatchToUi { get; set; }
        public Func<Task>? ToggleAudioPlayPauseAsync { get; set; }
        public Action? StopAudioPlayback { get; set; }
        public Func<Task>? ToggleVideoPlayPauseAsync { get; set; }
        public Action? StopVideoPlayback { get; set; }
        public Func<Task>? PrepareVideoPreviewInteractiveAsync { get; set; }

        internal ExternalMiddlewareSessionService SessionService => _sessionService;

        public ExternalMiddlewareRegistry Registry => _sessionService.Registry;
        public ExternalDiscoveryReport? LastReport => _lastReport;

        public string DialogTitle => "External Middleware Browser";
        public IReadOnlyList<string> ModuleFilterOptions { get; }
        public IReadOnlyList<string> KindFilterOptions => _sessionService.KindFilterOptions;

        public ObservableCollection<ExternalResourceItemViewModel> FilteredResources { get; }
        public ObservableCollection<ExternalStreamItemViewModel> SelectedResourceStreams { get; }
        public ObservableCollection<ExternalDiagnosticItemViewModel> SelectedDiagnostics { get; }
        public ObservableCollection<ExternalDiagnosticItemViewModel> AllDiagnostics { get; }
        public ObservableCollection<ExternalModuleMatrixItemViewModel> ModuleMatrix { get; }
        public ObservableCollection<ExternalKeyValueItemViewModel> SelectedResourceMetadata { get; }
        public ObservableCollection<ExternalKeyValueItemViewModel> SelectedStreamMetadata { get; }
        public ObservableCollection<ExternalEventItemViewModel> SelectedResourceEvents { get; }
        public ObservableCollection<ExternalKeyValueItemViewModel> SelectedResourceAssociations { get; }
        public ObservableCollection<string> SelectedResourceCompanions { get; }
        public ObservableCollection<ExternalKeyValueItemViewModel> ActiveKeyProfileEntries { get; }

        public AsyncRelayCommand BrowseRootFolderCommand => _browseRootFolderCommand;
        public AsyncRelayCommand ScanCommand => _scanCommand;
        public RelayCommand CancelScanCommand => _cancelScanCommand;
        public AsyncRelayCommand ExportSelectedCommand => _exportSelectedCommand;
        public AsyncRelayCommand ExportSelectedStreamCommand => _exportSelectedStreamCommand;
        public AsyncRelayCommand ExportAllFilteredCommand => _exportAllFilteredCommand;
        public RelayCommand ClearFiltersCommand => _clearFiltersCommand;
        public RelayCommand CloseCommand => _closeCommand;
        public AsyncRelayCommand AudioPlayPauseCommand => _audioPlayPauseCommand;
        public RelayCommand AudioStopCommand => _audioStopCommand;
        public AsyncRelayCommand VideoPlayPauseCommand => _videoPlayPauseCommand;
        public RelayCommand VideoStopCommand => _videoStopCommand;
        public AsyncRelayCommand VideoPrepareCommand => _videoPrepareCommand;
        public RelayCommand ApplyKeyProfilesCommand => _applyKeyProfilesCommand;
        public RelayCommand ClearKeyProfilesCommand => _clearKeyProfilesCommand;

        public string ScanRootDirectory
        {
            get => _scanRootDirectory;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _scanRootDirectory, normalized))
                {
                    _scanCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _searchText, normalized))
                {
                    ApplyFilters();
                    _clearFiltersCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string SelectedModuleFilter
        {
            get => _selectedModuleFilter;
            set
            {
                string normalized = string.IsNullOrWhiteSpace(value) ? FilterAll : value.Trim();
                if (SetProperty(ref _selectedModuleFilter, normalized))
                {
                    ApplyFilters();
                    _clearFiltersCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string SelectedKindFilter
        {
            get => _selectedKindFilter;
            set
            {
                string normalized = string.IsNullOrWhiteSpace(value) ? FilterAll : value.Trim();
                if (SetProperty(ref _selectedKindFilter, normalized))
                {
                    ApplyFilters();
                    _clearFiltersCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool RecursiveScan
        {
            get => _recursiveScan;
            set => SetProperty(ref _recursiveScan, value);
        }

        public bool ProbeUnknownExtensions
        {
            get => _probeUnknownExtensions;
            set => SetProperty(ref _probeUnknownExtensions, value);
        }

        public bool ExportRawCopy
        {
            get => _exportRawCopy;
            set => SetProperty(ref _exportRawCopy, value);
        }

        public bool ExportMetadataSidecar
        {
            get => _exportMetadataSidecar;
            set => SetProperty(ref _exportMetadataSidecar, value);
        }

        public bool DecodeVideoAudioToWav
        {
            get => _decodeVideoAudioToWav;
            set => SetProperty(ref _decodeVideoAudioToWav, value);
        }

        public string UserDecryptionKeyText
        {
            get => _userDecryptionKeyText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _userDecryptionKeyText, normalized))
                {
                    SyncKeyProfilesToModules();
                    OnSelectedResourceChanged();
                    NotifyKeyProfileCommands();
                }
            }
        }

        public string UserDecryptionSubkeyText
        {
            get => _userDecryptionSubkeyText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _userDecryptionSubkeyText, normalized))
                {
                    SyncKeyProfilesToModules();
                    OnSelectedResourceChanged();
                    NotifyKeyProfileCommands();
                }
            }
        }

        public string FmodDecryptionKeyText
        {
            get => _fmodDecryptionKeyText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _fmodDecryptionKeyText, normalized))
                {
                    SyncKeyProfilesToModules();
                    OnSelectedResourceChanged();
                    NotifyKeyProfileCommands();
                }
            }
        }

        public string KeyProfilesJsonText
        {
            get => _keyProfilesJsonText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _keyProfilesJsonText, normalized))
                {
                    NotifyKeyProfileCommands();
                }
            }
        }

        public ExternalMiddlewareKeyProfileSet KeyProfiles => _keyProfiles;

        public bool HasActiveKeyProfiles => BuildEffectiveKeyProfiles().HasAnyKeys;

        public string KeyProfileStatusText
        {
            get => _keyProfileStatusText;
            private set => SetProperty(ref _keyProfileStatusText, value);
        }

        public ulong? TryGetUserDecryptionKey()
            => ExternalMiddlewareSessionService.TryParseUserDecryptionKey(_userDecryptionKeyText);

        public ushort? TryGetUserDecryptionSubkey()
            => ExternalMiddlewareSessionService.TryParseUserDecryptionSubkey(_userDecryptionSubkeyText);

        public string? TryGetFmodDecryptionKey()
            => ExternalMiddlewareSessionService.TryNormalizeFmodDecryptionKey(_fmodDecryptionKeyText);

        public ExternalMiddlewareKeyProfileSet BuildEffectiveKeyProfiles()
            => ExternalMiddlewareSessionService.BuildEffectiveKeyProfiles(
                _keyProfiles,
                _userDecryptionKeyText,
                _userDecryptionSubkeyText,
                _fmodDecryptionKeyText);

        public bool ApplyKeyProfiles(ExternalMiddlewareKeyProfileSet? profileSet, out string? error)
        {
            error = null;
            _keyProfiles = profileSet ?? ExternalMiddlewareKeyProfileSet.Empty;
            SyncKeyProfilesToModules();
            RefreshKeyProfileBindings();
            OnSelectedResourceChanged();
            NotifyKeyProfileCommands();
            return true;
        }

        public bool ApplyKeyProfilesFromJson(string json, out string? error)
        {
            if (!ExternalMiddlewareKeyProfileSet.TryLoadFromJson(json, out var parsed, out error) || parsed == null)
            {
                KeyProfileStatusText = $"Invalid key profiles JSON: {error}";
                StatusText = KeyProfileStatusText;
                return false;
            }

            _keyProfilesJsonText = json;
            OnPropertyChanged(nameof(KeyProfilesJsonText));
            return ApplyKeyProfiles(parsed, out error);
        }

        public bool LoadKeyProfilesFromFile(string filePath, out string? error)
        {
            if (!ExternalMiddlewareKeyProfileSet.TryLoadFromFile(filePath, out var parsed, out error) || parsed == null)
            {
                KeyProfileStatusText = $"Failed to load key profiles: {error}";
                StatusText = KeyProfileStatusText;
                return false;
            }

            _keyProfilesJsonText = parsed.ToJson(indented: true);
            OnPropertyChanged(nameof(KeyProfilesJsonText));
            return ApplyKeyProfiles(parsed, out error);
        }

        public int LoadKeyProfilesFromLoadedDecryptionProfiles()
        {
            var (merged, addedProfiles) = ExternalMiddlewareSessionService.MergeLoadedDecryptionProfileFiles(_keyProfiles);
            if (addedProfiles > 0)
            {
                _keyProfilesJsonText = merged.ToJson(indented: true);
                OnPropertyChanged(nameof(KeyProfilesJsonText));
                ApplyKeyProfiles(merged, out _);
            }

            return addedProfiles;
        }

        public void ClearKeyProfiles()
        {
            _keyProfiles = ExternalMiddlewareKeyProfileSet.Empty;
            _keyProfilesJsonText = string.Empty;
            _userDecryptionKeyText = string.Empty;
            _userDecryptionSubkeyText = string.Empty;
            _fmodDecryptionKeyText = string.Empty;

            OnPropertyChanged(nameof(KeyProfilesJsonText));
            OnPropertyChanged(nameof(UserDecryptionKeyText));
            OnPropertyChanged(nameof(UserDecryptionSubkeyText));
            OnPropertyChanged(nameof(FmodDecryptionKeyText));

            SyncKeyProfilesToModules();
            RefreshKeyProfileBindings();
            OnSelectedResourceChanged();
            NotifyKeyProfileCommands();
            StatusText = "Cleared active middleware decryption key profiles.";
        }

        public bool IsScanning
        {
            get => _isScanning;
            private set
            {
                if (SetProperty(ref _isScanning, value))
                {
                    OnPropertyChanged(nameof(IsBusy));
                    NotifyCommandStates();
                }
            }
        }

        public bool IsExporting
        {
            get => _isExporting;
            private set
            {
                if (SetProperty(ref _isExporting, value))
                {
                    OnPropertyChanged(nameof(IsBusy));
                    NotifyCommandStates();
                }
            }
        }

        public bool IsBusy => _isScanning || _isExporting;

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value ?? string.Empty);
        }

        public string SummaryBadgeText
        {
            get => _summaryBadgeText;
            private set => SetProperty(ref _summaryBadgeText, value ?? string.Empty);
        }

        public string SelectedResourceLicenseSummary
        {
            get => _selectedResourceLicenseSummary;
            private set => SetProperty(ref _selectedResourceLicenseSummary, value ?? string.Empty);
        }

        public bool HasSelectedResource => _selectedResource != null;
        public bool HasNoResources => FilteredResources.Count == 0;
        public bool HasSelectedStream => _selectedStream != null;
        public bool HasNoStreams => SelectedResourceStreams.Count == 0;
        public bool HasSelectedEvents => SelectedResourceEvents.Count > 0;
        public bool HasSelectedAssociations => SelectedResourceAssociations.Count > 0;
        public bool HasSelectedCompanions => SelectedResourceCompanions.Count > 0;
        public bool HasSelectedDiagnostics => SelectedDiagnostics.Count > 0;
        public bool HasAllDiagnostics => AllDiagnostics.Count > 0;
        public bool HasSelectedStreamUnsupportedReason => !string.IsNullOrWhiteSpace(_selectedStream?.UnsupportedReason);
        public string SelectedStreamUnsupportedReason => _selectedStream?.UnsupportedReason ?? string.Empty;

        public ExternalResourceItemViewModel? SelectedResource
        {
            get => _selectedResource;
            set
            {
                if (SetProperty(ref _selectedResource, value))
                {
                    OnSelectedResourceChanged();
                }
            }
        }

        public ExternalStreamItemViewModel? SelectedStream
        {
            get => _selectedStream;
            set
            {
                if (SetProperty(ref _selectedStream, value))
                {
                    OnSelectedStreamChanged();
                }
            }
        }

        public bool CanPlaySelectedStream
        {
            get => _canPlaySelectedStream;
            private set
            {
                if (SetProperty(ref _canPlaySelectedStream, value))
                {
                    NotifyAudioTransportCommandStates();
                }
            }
        }

        public bool IsAudioLoading
        {
            get => _isAudioLoading;
            set
            {
                if (SetProperty(ref _isAudioLoading, value))
                {
                    NotifyAudioTransportCommandStates();
                }
            }
        }

        public bool IsAudioPlaying
        {
            get => _isAudioPlaying;
            private set
            {
                if (SetProperty(ref _isAudioPlaying, value))
                {
                    OnPropertyChanged(nameof(AudioPlayPauseButtonLabel));
                }
            }
        }

        public bool IsAudioPaused
        {
            get => _isAudioPaused;
            private set
            {
                if (SetProperty(ref _isAudioPaused, value))
                {
                    OnPropertyChanged(nameof(AudioPlayPauseButtonLabel));
                }
            }
        }

        public string AudioPlayPauseButtonLabel =>
            IsAudioPlaying ? "Pause" : (IsAudioPaused ? "Resume" : "Play");

        public string AudioPreviewSummary
        {
            get => _audioPreviewSummary;
            private set => SetProperty(ref _audioPreviewSummary, value ?? string.Empty);
        }

        public double AudioPositionSeconds
        {
            get => _audioPositionSeconds;
            set
            {
                double clamped = Math.Max(0d, value);
                if (SetProperty(ref _audioPositionSeconds, clamped))
                {
                    OnPropertyChanged(nameof(AudioTimeDisplay));
                }
            }
        }

        public double AudioDurationSeconds
        {
            get => _audioDurationSeconds;
            set
            {
                double clamped = Math.Max(0d, value);
                if (SetProperty(ref _audioDurationSeconds, clamped))
                {
                    OnPropertyChanged(nameof(AudioTimeDisplay));
                }
            }
        }

        public int AudioVolume
        {
            get => _audioVolume;
            set => SetProperty(ref _audioVolume, Math.Clamp(value, 0, 100));
        }

        public string AudioTimeDisplay =>
            $"{ExternalMiddlewareFormatHelpers.FormatTimestamp(_audioPositionSeconds)} / {ExternalMiddlewareFormatHelpers.FormatTimestamp(_audioDurationSeconds)}";

        public bool CanPreviewVideo
        {
            get => _canPreviewVideo;
            private set
            {
                if (SetProperty(ref _canPreviewVideo, value))
                {
                    NotifyVideoTransportCommandStates();
                }
            }
        }

        public bool IsVideoLoading
        {
            get => _isVideoLoading;
            set
            {
                if (SetProperty(ref _isVideoLoading, value))
                {
                    NotifyVideoTransportCommandStates();
                }
            }
        }

        public bool IsVideoPlaying
        {
            get => _isVideoPlaying;
            private set
            {
                if (SetProperty(ref _isVideoPlaying, value))
                {
                    OnPropertyChanged(nameof(VideoPlayPauseButtonLabel));
                }
            }
        }

        public bool IsVideoPaused
        {
            get => _isVideoPaused;
            private set
            {
                if (SetProperty(ref _isVideoPaused, value))
                {
                    OnPropertyChanged(nameof(VideoPlayPauseButtonLabel));
                }
            }
        }

        public string VideoPlayPauseButtonLabel =>
            IsVideoPlaying ? "Pause" : (IsVideoPaused ? "Resume" : "Play");

        public string VideoPreviewSummary
        {
            get => _videoPreviewSummary;
            private set => SetProperty(ref _videoPreviewSummary, value ?? string.Empty);
        }

        public string? ActiveVideoPreviewPath
        {
            get => _activeVideoPreviewPath;
            private set
            {
                if (SetProperty(ref _activeVideoPreviewPath, value))
                {
                    OnPropertyChanged(nameof(HasActiveVideoPreview));
                    OnPropertyChanged(nameof(HasVideoPlaceholder));
                }
            }
        }

        public bool ActiveVideoPreviewIsTemporary
        {
            get => _activeVideoPreviewIsTemporary;
            private set => SetProperty(ref _activeVideoPreviewIsTemporary, value);
        }

        public bool HasActiveVideoPreview => !string.IsNullOrWhiteSpace(_activeVideoPreviewPath);
        public bool HasVideoPlaceholder => string.IsNullOrWhiteSpace(_activeVideoPreviewPath);

        public double VideoPositionSeconds
        {
            get => _videoPositionSeconds;
            set
            {
                double clamped = Math.Max(0d, value);
                if (SetProperty(ref _videoPositionSeconds, clamped))
                {
                    OnPropertyChanged(nameof(VideoTimeDisplay));
                }
            }
        }

        public double VideoDurationSeconds
        {
            get => _videoDurationSeconds;
            set
            {
                double clamped = Math.Max(0d, value);
                if (SetProperty(ref _videoDurationSeconds, clamped))
                {
                    OnPropertyChanged(nameof(VideoTimeDisplay));
                }
            }
        }

        public int VideoVolume
        {
            get => _videoVolume;
            set => SetProperty(ref _videoVolume, Math.Clamp(value, 0, 100));
        }

        public string VideoTimeDisplay =>
            $"{ExternalMiddlewareFormatHelpers.FormatTimestamp(_videoPositionSeconds)} / {ExternalMiddlewareFormatHelpers.FormatTimestamp(_videoDurationSeconds)}";

        public void UpdateAudioPlaybackState(bool isPlaying, bool isPaused, double positionSeconds, double? durationSeconds = null)
        {
            IsAudioPlaying = isPlaying;
            IsAudioPaused = isPaused;
            AudioPositionSeconds = positionSeconds;
            if (durationSeconds.HasValue && durationSeconds.Value >= 0d)
            {
                AudioDurationSeconds = durationSeconds.Value;
            }
        }

        public void ResetAudioPlaybackState()
        {
            IsAudioPlaying = false;
            IsAudioPaused = false;
            AudioPositionSeconds = 0d;
        }

        public void UpdateVideoPlaybackState(bool isPlaying, bool isPaused, double positionSeconds, double? durationSeconds = null)
        {
            IsVideoPlaying = isPlaying;
            IsVideoPaused = isPaused;
            VideoPositionSeconds = positionSeconds;
            if (durationSeconds.HasValue && durationSeconds.Value >= 0d)
            {
                VideoDurationSeconds = durationSeconds.Value;
            }
        }

        public void ResetVideoPlaybackState(bool clearActivePath = false)
        {
            IsVideoPlaying = false;
            IsVideoPaused = false;
            VideoPositionSeconds = 0d;
            if (clearActivePath)
            {
                ActiveVideoPreviewPath = null;
                ActiveVideoPreviewIsTemporary = false;
                VideoDurationSeconds = 0d;
            }
        }

        public void CancelActiveScan()
        {
            try
            {
                _activeScanCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _scanCommand.Cancel();
        }

        public async Task<ExternalDiscoveryReport?> ScanAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                return null;
            }

            string root = ScanRootDirectory.Trim();
            if (string.IsNullOrWhiteSpace(root))
            {
                StatusText = "Enter or browse to a folder before scanning.";
                return null;
            }

            if (!Directory.Exists(root))
            {
                StatusText = $"Folder does not exist: '{root}'.";
                SummaryBadgeText = "Folder not found";
                return null;
            }

            CancelActiveScan();
            using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeScanCts = scanCts;

            IsScanning = true;
            StatusText = $"Scanning '{root}' for external middleware resources...";
            SummaryBadgeText = "Scanning...";

            try
            {
                ExternalDiscoveryReport report = await _sessionService.ScanDirectoryAsync(
                    root,
                    RecursiveScan,
                    ProbeUnknownExtensions,
                    scanCts.Token);

                if (_disposed)
                {
                    return report;
                }

                ApplyDiscoveryReport(report);
                return report;
            }
            catch (OperationCanceledException)
            {
                StatusText = "Scan cancelled.";
                SummaryBadgeText = _lastReport != null
                    ? ExternalMiddlewareSessionService.BuildSummaryBadge(_lastReport, FilteredResources.Count)
                    : "Scan cancelled";
                return null;
            }
            catch (Exception ex)
            {
                StatusText = $"Scan failed: {ex.Message}";
                SummaryBadgeText = "Scan failed";
                AllDiagnostics.Add(new ExternalDiagnosticItemViewModel(new ExternalDiagnostic(
                    "EXT_UI_SCAN_ERROR",
                    ExternalDiagnosticSeverity.Error,
                    ex.Message,
                    root)));
                OnPropertyChanged(nameof(HasAllDiagnostics));
                return null;
            }
            finally
            {
                if (ReferenceEquals(_activeScanCts, scanCts))
                {
                    _activeScanCts = null;
                }

                IsScanning = false;
            }
        }

        public async Task<ExternalAudioPreviewPreparationResult> PrepareAudioPreviewAsync(
            CancellationToken cancellationToken = default)
        {
            var resourceItem = SelectedResource;
            var streamItem = SelectedStream;
            if (resourceItem == null || streamItem == null)
            {
                const string msg = "Select an external resource and stream first.";
                AudioPreviewSummary = msg;
                return new ExternalAudioPreviewPreparationResult
                {
                    Success = false,
                    SummaryText = msg,
                    ErrorMessage = msg
                };
            }

            var outcome = await _sessionService.PrepareAudioPreviewAsync(
                resourceItem.Descriptor,
                streamItem.Descriptor,
                CreateKeySnapshot(),
                reportSummary: summary => AudioPreviewSummary = summary,
                cancellationToken: cancellationToken);

            if (outcome.UpdateDuration)
            {
                AudioDurationSeconds = outcome.Result.PreviewDurationSeconds;
                AudioPositionSeconds = 0d;
            }

            AudioPreviewSummary = outcome.Result.SummaryText;
            if (outcome.StatusText != null)
            {
                StatusText = outcome.StatusText;
            }

            return outcome.Result;
        }

        public async Task<ExternalVideoPreviewPreparationResult> PrepareVideoPreviewAsync(
            string tempDir,
            CancellationToken cancellationToken = default)
        {
            var resourceItem = SelectedResource;
            if (resourceItem == null)
            {
                const string msg = "Select an external video resource first.";
                VideoPreviewSummary = msg;
                return new ExternalVideoPreviewPreparationResult
                {
                    Success = false,
                    SummaryText = msg,
                    ErrorMessage = msg
                };
            }

            var outcome = await _sessionService.PrepareVideoPreviewAsync(
                resourceItem,
                SelectedStream,
                tempDir,
                TryGetUserDecryptionKey(),
                reportSummary: summary => VideoPreviewSummary = summary,
                cancellationToken: cancellationToken);

            if (outcome.Result.Success)
            {
                ActiveVideoPreviewPath = outcome.Result.PreviewFilePath;
                ActiveVideoPreviewIsTemporary = outcome.Result.IsTemporaryFile;
                VideoDurationSeconds = outcome.DurationSeconds;
                VideoPositionSeconds = 0d;
            }
            else if (outcome.ClearActivePath)
            {
                ActiveVideoPreviewPath = null;
                ActiveVideoPreviewIsTemporary = false;
            }

            VideoPreviewSummary = outcome.Result.SummaryText;
            if (outcome.StatusText != null)
            {
                StatusText = outcome.StatusText;
            }

            return outcome.Result;
        }

        public void ReleaseTempPreviewPath(string? filePath)
            => _sessionService.ReleaseTempPreviewPath(filePath);

        public void CleanupTempVideoPreviews()
        {
            _sessionService.CleanupTempVideoPreviews();
            if (ActiveVideoPreviewIsTemporary)
            {
                ActiveVideoPreviewPath = null;
                ActiveVideoPreviewIsTemporary = false;
            }
        }

        public async Task<ExternalBatchExportSummary> ExportSelectedResourceAsync(
            string outputDir,
            bool exportRaw,
            bool exportMetadata,
            CancellationToken cancellationToken = default)
        {
            var selected = SelectedResource;
            if (selected == null)
            {
                return new ExternalBatchExportSummary
                {
                    Success = false,
                    OutputDirectory = outputDir ?? string.Empty,
                    ErrorMessage = "No external resource is selected.",
                    SummaryMessage = "No external resource is selected."
                };
            }

            return await ExportResourcesCoreAsync(
                new[] { selected },
                outputDir,
                exportRaw,
                exportMetadata,
                createPerResourceSubfolders: false,
                cancellationToken);
        }

        public async Task<ExternalBatchExportSummary> ExportAllFilteredAsync(
            string outputDir,
            bool exportRaw,
            bool exportMetadata,
            CancellationToken cancellationToken = default)
        {
            var snapshot = FilteredResources.ToArray();
            if (snapshot.Length == 0)
            {
                return new ExternalBatchExportSummary
                {
                    Success = false,
                    OutputDirectory = outputDir ?? string.Empty,
                    ErrorMessage = "No filtered resources are available to export.",
                    SummaryMessage = "No filtered resources are available to export."
                };
            }

            return await ExportResourcesCoreAsync(
                snapshot,
                outputDir,
                exportRaw,
                exportMetadata,
                createPerResourceSubfolders: snapshot.Length > 1,
                cancellationToken);
        }

        public async Task<ExternalSingleStreamExportResult> ExportSelectedStreamAsync(
            string outputDir,
            CancellationToken cancellationToken = default)
        {
            var resourceItem = SelectedResource;
            var streamItem = SelectedStream;
            if (resourceItem == null || streamItem == null)
            {
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    ErrorMessage = "Select an external resource and stream first."
                };
            }

            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = streamItem.StreamId,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            var resource = resourceItem.Descriptor;
            var stream = streamItem.Descriptor;

            IsExporting = true;
            StatusText = $"Exporting stream '{stream.Name}'...";
            try
            {
                var result = await _sessionService.ExportSingleStreamAsync(
                    resource,
                    stream,
                    outputDir,
                    DecodeVideoAudioToWav,
                    CreateKeySnapshot(),
                    cancellationToken);

                StatusText = result.Success
                    ? $"Exported stream '{stream.Name}' to '{result.OutputPath}'."
                    : (result.ErrorMessage ?? $"Failed to export stream '{stream.Name}'.");
                return result;
            }
            catch (OperationCanceledException)
            {
                StatusText = "Stream export cancelled.";
                throw;
            }
            catch (Exception ex)
            {
                string msg = $"Failed to export stream '{stream.Name}': {ex.Message}";
                StatusText = msg;
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_UI_STREAM_EXPORT_ERROR", ExternalDiagnosticSeverity.Error, msg, stream.Id)
                    }
                };
            }
            finally
            {
                IsExporting = false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelActiveScan();
            CleanupTempVideoPreviews();
            if (_ownsSessionService)
            {
                _sessionService.Dispose();
            }
        }

        private ExternalMiddlewareKeySnapshot CreateKeySnapshot()
            => ExternalMiddlewareSessionService.CreateKeySnapshot(
                _keyProfiles,
                _userDecryptionKeyText,
                _userDecryptionSubkeyText,
                _fmodDecryptionKeyText);

        private bool CanApplyKeyProfiles()
        {
            return !string.IsNullOrWhiteSpace(_keyProfilesJsonText)
                || TryGetUserDecryptionKey().HasValue
                || !string.IsNullOrWhiteSpace(_fmodDecryptionKeyText);
        }

        private void ExecuteApplyKeyProfilesCommand()
        {
            if (!string.IsNullOrWhiteSpace(_keyProfilesJsonText))
            {
                ApplyKeyProfilesFromJson(_keyProfilesJsonText, out _);
                return;
            }

            SyncKeyProfilesToModules();
            RefreshKeyProfileBindings();
            OnSelectedResourceChanged();
            NotifyKeyProfileCommands();
        }

        private void SyncKeyProfilesToModules()
            => _sessionService.SyncKeyProfilesToModules(BuildEffectiveKeyProfiles());

        private void RefreshKeyProfileBindings()
        {
            var display = ExternalMiddlewareSessionService.BuildKeyProfileDisplayState(BuildEffectiveKeyProfiles());
            ReplaceItems(ActiveKeyProfileEntries, display.Entries);
            KeyProfileStatusText = display.StatusText;
            OnPropertyChanged(nameof(KeyProfiles));
            OnPropertyChanged(nameof(HasActiveKeyProfiles));
        }

        private void NotifyKeyProfileCommands()
        {
            _applyKeyProfilesCommand.NotifyCanExecuteChanged();
            _clearKeyProfilesCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(HasActiveKeyProfiles));
        }

        private async Task<ExternalBatchExportSummary> ExportResourcesCoreAsync(
            IReadOnlyList<ExternalResourceItemViewModel> resources,
            string outputDir,
            bool exportRaw,
            bool exportMetadata,
            bool createPerResourceSubfolders,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                const string err = "Output directory cannot be empty.";
                StatusText = err;
                return new ExternalBatchExportSummary
                {
                    Success = false,
                    OutputDirectory = string.Empty,
                    ErrorMessage = err,
                    SummaryMessage = err
                };
            }

            string fullRoot = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(fullRoot);

            IsExporting = true;
            StatusText = $"Exporting {resources.Count} external resource(s) to '{fullRoot}'...";

            try
            {
                var summary = await _sessionService.ExportResourcesAsync(
                    resources,
                    fullRoot,
                    exportRaw,
                    exportMetadata,
                    DecodeVideoAudioToWav,
                    createPerResourceSubfolders,
                    CreateKeySnapshot(),
                    cancellationToken);

                StatusText = summary.SummaryMessage;
                return summary;
            }
            catch (OperationCanceledException)
            {
                StatusText = "Export cancelled.";
                throw;
            }
            finally
            {
                IsExporting = false;
            }
        }

        private void ApplyDiscoveryReport(ExternalDiscoveryReport report)
        {
            _lastReport = report;
            _allResources.Clear();
            _allResources.AddRange(_sessionService.BuildResourceItems(report));

            AllDiagnostics.Clear();
            foreach (var diag in _sessionService.StartupDiagnostics)
            {
                AllDiagnostics.Add(new ExternalDiagnosticItemViewModel(diag));
            }
            for (int i = 0; i < report.Diagnostics.Count; i++)
            {
                AllDiagnostics.Add(new ExternalDiagnosticItemViewModel(report.Diagnostics[i]));
            }
            OnPropertyChanged(nameof(HasAllDiagnostics));

            RefreshModuleMatrix(report.ModuleMatrix);
            ApplyFilters();

            int totalStreams = _allResources.Sum(r => r.StreamCount);
            SummaryBadgeText = ExternalMiddlewareSessionService.BuildSummaryBadge(report, FilteredResources.Count);
            StatusText = string.Create(
                CultureInfo.InvariantCulture,
                $"Scan complete: {_allResources.Count} resource(s), {totalStreams} stream(s), {report.ScannedFileCount} file(s) probed.");
        }

        private void ApplyFilters()
        {
            string? previousResourceId = SelectedResource?.Descriptor.ResourceId;
            var filtered = ExternalMiddlewareSessionService.FilterResources(
                _allResources,
                SelectedModuleFilter,
                SelectedKindFilter,
                SearchText);

            ReplaceItems(FilteredResources, filtered);
            OnPropertyChanged(nameof(HasNoResources));
            if (_lastReport != null)
            {
                SummaryBadgeText = ExternalMiddlewareSessionService.BuildSummaryBadge(_lastReport, FilteredResources.Count);
            }

            ExternalResourceItemViewModel? restored = null;
            if (!string.IsNullOrWhiteSpace(previousResourceId))
            {
                restored = FilteredResources.FirstOrDefault(r =>
                    string.Equals(r.Descriptor.ResourceId, previousResourceId, StringComparison.OrdinalIgnoreCase));
            }

            SelectedResource = restored ?? FilteredResources.FirstOrDefault();
            NotifyCommandStates();
        }

        private void OnSelectedResourceChanged()
        {
            OnPropertyChanged(nameof(HasSelectedResource));

            var resourceItem = _selectedResource;
            if (resourceItem == null)
            {
                SelectedResourceStreams.Clear();
                SelectedDiagnostics.Clear();
                SelectedResourceMetadata.Clear();
                SelectedResourceEvents.Clear();
                SelectedResourceAssociations.Clear();
                SelectedResourceCompanions.Clear();
                SelectedResourceLicenseSummary = "Select a resource to view module and license information.";
                SelectedStream = null;
                UpdatePreviewAvailability();
                RaiseSelectionMetadataPropertyChanges();
                NotifyCommandStates();
                PreviewSelectionChanged?.Invoke();
                return;
            }

            var inspection = _sessionService.InspectSelectedResource(resourceItem, CreateKeySnapshot());
            ReplaceItems(SelectedResourceStreams, inspection.Streams);
            ReplaceItems(SelectedDiagnostics, inspection.Diagnostics);
            ReplaceItems(SelectedResourceMetadata, inspection.Metadata);
            ReplaceItems(SelectedResourceCompanions, inspection.Companions);
            ReplaceItems(SelectedResourceEvents, inspection.Events);
            ReplaceItems(SelectedResourceAssociations, inspection.Associations);
            SelectedResourceLicenseSummary = inspection.LicenseSummary;

            RaiseSelectionMetadataPropertyChanges();

            var firstStream = SelectedResourceStreams.FirstOrDefault();
            if (!ReferenceEquals(_selectedStream, firstStream))
            {
                SelectedStream = firstStream;
            }
            else
            {
                OnSelectedStreamChanged();
            }

            NotifyCommandStates();
        }

        private void OnSelectedStreamChanged()
        {
            OnPropertyChanged(nameof(HasSelectedStream));
            OnPropertyChanged(nameof(HasSelectedStreamUnsupportedReason));
            OnPropertyChanged(nameof(SelectedStreamUnsupportedReason));

            ReplaceItems(
                SelectedStreamMetadata,
                ExternalMiddlewareSessionService.BuildSelectedStreamMetadata(_selectedStream));

            ResetAudioPlaybackState();
            ResetVideoPlaybackState(clearActivePath: true);
            UpdatePreviewAvailability();
            NotifyCommandStates();
            PreviewSelectionChanged?.Invoke();
        }

        private void UpdatePreviewAvailability()
        {
            var availability = ExternalMiddlewareSessionService.EvaluatePreviewAvailability(
                _selectedResource,
                _selectedStream);

            CanPlaySelectedStream = availability.CanPlaySelectedStream;
            AudioDurationSeconds = availability.AudioDurationSeconds;
            AudioPreviewSummary = availability.AudioPreviewSummary;
            CanPreviewVideo = availability.CanPreviewVideo;
            VideoDurationSeconds = availability.VideoDurationSeconds;
            VideoPreviewSummary = availability.VideoPreviewSummary;
        }

        private void RaiseSelectionMetadataPropertyChanges()
        {
            OnPropertyChanged(nameof(HasNoStreams));
            OnPropertyChanged(nameof(HasSelectedEvents));
            OnPropertyChanged(nameof(HasSelectedAssociations));
            OnPropertyChanged(nameof(HasSelectedCompanions));
            OnPropertyChanged(nameof(HasSelectedDiagnostics));
        }

        private void RefreshModuleMatrix(IReadOnlyList<ExternalModuleMatrixEntry>? entries = null)
        {
            ReplaceItems(ModuleMatrix, _sessionService.BuildModuleMatrix(entries));
        }

        private void NotifyCommandStates()
        {
            _browseRootFolderCommand.NotifyCanExecuteChanged();
            _scanCommand.NotifyCanExecuteChanged();
            _cancelScanCommand.NotifyCanExecuteChanged();
            _exportSelectedCommand.NotifyCanExecuteChanged();
            _exportSelectedStreamCommand.NotifyCanExecuteChanged();
            _exportAllFilteredCommand.NotifyCanExecuteChanged();
            _clearFiltersCommand.NotifyCanExecuteChanged();
            NotifyAudioTransportCommandStates();
            NotifyVideoTransportCommandStates();
        }

        private void NotifyAudioTransportCommandStates()
        {
            _audioPlayPauseCommand.NotifyCanExecuteChanged();
            _audioStopCommand.NotifyCanExecuteChanged();
        }

        private void NotifyVideoTransportCommandStates()
        {
            _videoPlayPauseCommand.NotifyCanExecuteChanged();
            _videoStopCommand.NotifyCanExecuteChanged();
            _videoPrepareCommand.NotifyCanExecuteChanged();
        }

        private async Task ExecuteAudioPlayPauseAsync()
        {
            if (!CanPlaySelectedStream)
            {
                return;
            }

            try
            {
                if (ToggleAudioPlayPauseAsync != null)
                {
                    await ToggleAudioPlayPauseAsync();
                }
                else if (IsAudioPlaying)
                {
                    UpdateAudioPlaybackState(isPlaying: false, isPaused: true, AudioPositionSeconds);
                }
                else if (IsAudioPaused)
                {
                    UpdateAudioPlaybackState(isPlaying: true, isPaused: false, AudioPositionSeconds);
                }
                else
                {
                    var prepared = await PrepareAudioPreviewAsync();
                    if (prepared.Success)
                    {
                        UpdateAudioPlaybackState(isPlaying: true, isPaused: false, 0d, prepared.PreviewDurationSeconds);
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Audio preview error: {ex.Message}";
            }
        }

        private void ExecuteAudioStop()
        {
            if (!CanPlaySelectedStream)
            {
                return;
            }

            if (StopAudioPlayback != null)
            {
                StopAudioPlayback();
            }
            else
            {
                ResetAudioPlaybackState();
            }
        }

        private async Task ExecuteVideoPlayPauseAsync()
        {
            if (!CanPreviewVideo)
            {
                return;
            }

            try
            {
                if (ToggleVideoPlayPauseAsync != null)
                {
                    await ToggleVideoPlayPauseAsync();
                }
                else if (IsVideoPlaying)
                {
                    UpdateVideoPlaybackState(isPlaying: false, isPaused: true, VideoPositionSeconds);
                }
                else
                {
                    UpdateVideoPlaybackState(isPlaying: true, isPaused: false, VideoPositionSeconds);
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Video preview error: {ex.Message}";
            }
        }

        private void ExecuteVideoStop()
        {
            if (!CanPreviewVideo)
            {
                return;
            }

            if (StopVideoPlayback != null)
            {
                StopVideoPlayback();
            }
            else
            {
                ResetVideoPlaybackState(clearActivePath: false);
            }
        }

        private async Task ExecuteVideoPrepareAsync()
        {
            if (!CanPreviewVideo)
            {
                return;
            }

            try
            {
                if (PrepareVideoPreviewInteractiveAsync != null)
                {
                    await PrepareVideoPreviewInteractiveAsync();
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Video preview preparation error: {ex.Message}";
            }
        }

        private bool HasActiveFilters() =>
            !string.IsNullOrWhiteSpace(SearchText)
            || !string.Equals(SelectedModuleFilter, FilterAll, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(SelectedKindFilter, FilterAll, StringComparison.OrdinalIgnoreCase);

        private void ClearFilters()
        {
            _searchText = string.Empty;
            _selectedModuleFilter = FilterAll;
            _selectedKindFilter = FilterAll;
            OnPropertyChanged(nameof(SearchText));
            OnPropertyChanged(nameof(SelectedModuleFilter));
            OnPropertyChanged(nameof(SelectedKindFilter));
            ApplyFilters();
            _clearFiltersCommand.NotifyCanExecuteChanged();
        }

        private void Close()
        {
            RequestClose?.Invoke();
        }

        private async Task BrowseRootFolderInternalAsync()
        {
            if (PickFolderAsync == null)
            {
                return;
            }

            string? picked = await PickFolderAsync("Select Folder to Scan for External Middleware", ScanRootDirectory);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                ScanRootDirectory = picked;
                await ScanAsync();
            }
        }

        private async Task ExportSelectedInteractiveAsync()
        {
            if (SelectedResource == null || PickFolderAsync == null)
            {
                return;
            }

            string? outputDir = await PickFolderAsync("Select Export Output Folder", ScanRootDirectory);
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return;
            }

            var summary = await ExportSelectedResourceAsync(outputDir, ExportRawCopy, ExportMetadataSidecar);
            if (ShowMessageAsync != null && summary.Success)
            {
                await ShowMessageAsync("External Middleware Export", $"{summary.SummaryMessage}\n\nOutput: {summary.OutputDirectory}");
            }
            else if (ShowErrorAsync != null && !summary.Success)
            {
                await ShowErrorAsync("External Middleware Export", ExternalMiddlewareSessionService.BuildFailureReportText(summary));
            }
        }

        private async Task ExportSelectedStreamInteractiveAsync()
        {
            if (SelectedResource == null || SelectedStream == null || PickFolderAsync == null)
            {
                return;
            }

            string? outputDir = await PickFolderAsync("Select Stream Export Folder", ScanRootDirectory);
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return;
            }

            var result = await ExportSelectedStreamAsync(outputDir);
            if (result.Success && ShowMessageAsync != null)
            {
                await ShowMessageAsync(
                    "Export Stream",
                    $"Exported stream '{SelectedStream.Name}' ({ExternalMiddlewareFormatHelpers.FormatByteSize(result.OutputSizeBytes)}).\n\nFile: {result.OutputPath}");
            }
            else if (!result.Success && ShowErrorAsync != null)
            {
                await ShowErrorAsync("Export Stream", result.ErrorMessage ?? "Stream could not be exported.");
            }
        }

        private async Task ExportAllFilteredInteractiveAsync()
        {
            if (FilteredResources.Count == 0 || PickFolderAsync == null)
            {
                return;
            }

            string? outputDir = await PickFolderAsync("Select Batch Export Output Folder", ScanRootDirectory);
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return;
            }

            var summary = await ExportAllFilteredAsync(outputDir, ExportRawCopy, ExportMetadataSidecar);
            if (summary.Success && ShowMessageAsync != null)
            {
                await ShowMessageAsync("Batch Export Complete", $"{summary.SummaryMessage}\n\nOutput: {summary.OutputDirectory}");
            }
            else if (!summary.Success && ShowErrorAsync != null)
            {
                await ShowErrorAsync("Batch Export Completed with Errors", ExternalMiddlewareSessionService.BuildFailureReportText(summary));
            }
        }

        private static void ReplaceItems<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
        {
            target.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                target.Add(items[i]);
            }
        }
    }

    internal static class ExternalMiddlewareFormatHelpers
    {
        public static string FormatByteSize(long bytes)
            => ExternalMiddlewareSessionService.FormatByteSize(bytes);

        public static string FormatDuration(double seconds)
            => ExternalMiddlewareSessionService.FormatDuration(seconds);

        public static string FormatTimestamp(double seconds)
            => ExternalMiddlewareSessionService.FormatTimestamp(seconds);
    }
}
