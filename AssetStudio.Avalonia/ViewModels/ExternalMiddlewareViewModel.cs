#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;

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
        public const string FilterAll = "All";
        public const string FilterFmod = "FMOD";
        public const string FilterWwise = "Wwise";
        public const string FilterCriwareAudio = "CRIWARE Audio";
        public const string FilterExternalVideo = "External Video";
        public const string FilterAuxiliary = "Auxiliary";

        private static readonly string[] BuiltInModuleFilterNames =
        {
            FilterAll,
            FilterFmod,
            FilterWwise,
            FilterCriwareAudio,
            FilterExternalVideo,
            FilterAuxiliary
        };

        private static readonly string[] KindFilterChoices =
        {
            FilterAll,
            nameof(ExternalResourceKind.AudioBank),
            nameof(ExternalResourceKind.AudioStream),
            nameof(ExternalResourceKind.AudioCueSheet),
            nameof(ExternalResourceKind.AudioArchive),
            nameof(ExternalResourceKind.Container),
            nameof(ExternalResourceKind.Other),
            nameof(ExternalResourceKind.Unknown)
        };

        private static readonly HashSet<string> DirectVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4",
            ".m4v",
            ".mov",
            ".webm",
            ".mkv",
            ".ogv"
        };

        private static readonly HashSet<string> DirectVideoFormatIds = new(StringComparer.OrdinalIgnoreCase)
        {
            ExternalVideoModule.IsoBmffMp4FormatId,
            ExternalVideoModule.IsoBmffMovFormatId,
            ExternalVideoModule.WebmFormatId,
            ExternalVideoModule.MatroskaFormatId,
            ExternalVideoModule.OggVideoFormatId
        };

        private readonly ExternalMiddlewareRegistry _registry;
        private readonly List<ExternalResourceItemViewModel> _allResources = new();
        private readonly List<ExternalDiagnostic> _startupDiagnostics = new();
        private readonly object _tempTrackingGate = new();
        private readonly HashSet<string> _trackedTempDirectories = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _tempFileToDirectory = new(StringComparer.OrdinalIgnoreCase);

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

        // Audio preview state
        private bool _canPlaySelectedStream;
        private bool _isAudioLoading;
        private bool _isAudioPlaying;
        private bool _isAudioPaused;
        private string _audioPreviewSummary = "Select a decodable audio stream to preview.";
        private double _audioPositionSeconds;
        private double _audioDurationSeconds;
        private int _audioVolume = 80;

        // Video preview state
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
        {
            DispatchToUi = dispatchToUi;
            _registry = registry ?? ExternalMiddlewareRegistry.CreateDefault(startupDiagnostics: _startupDiagnostics);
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

            ModuleFilterOptions = BuildModuleFilterOptions(_registry);
            RefreshModuleMatrix();
            foreach (var diag in _startupDiagnostics)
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

        public ExternalMiddlewareRegistry Registry => _registry;
        public ExternalDiscoveryReport? LastReport => _lastReport;

        public string DialogTitle => "External Middleware Browser";
        public IReadOnlyList<string> ModuleFilterOptions { get; }
        public IReadOnlyList<string> KindFilterOptions => KindFilterChoices;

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
        {
            return ExternalMiddlewareKeyProfileSet.TryParseUInt64Key(_userDecryptionKeyText, out ulong parsed)
                ? parsed
                : null;
        }

        public ushort? TryGetUserDecryptionSubkey()
        {
            return ExternalMiddlewareKeyProfileSet.TryParseUInt16Subkey(_userDecryptionSubkeyText, out ushort parsed)
                ? parsed
                : null;
        }

        public string? TryGetFmodDecryptionKey()
        {
            string trimmed = _fmodDecryptionKeyText.Trim();
            return string.IsNullOrEmpty(trimmed) ? null : trimmed;
        }

        public ExternalMiddlewareKeyProfileSet BuildEffectiveKeyProfiles()
        {
            ExternalMiddlewareKeyProfileSet effective = _keyProfiles;
            ulong? inlineHcaKey = TryGetUserDecryptionKey();
            ushort? inlineHcaSubkey = TryGetUserDecryptionSubkey();
            if (inlineHcaKey.HasValue)
            {
                effective = effective.WithCriwareHcaKey(new CriwareHcaKeyProfile
                {
                    Name = "inline_hca_key",
                    Pattern = "*",
                    KeyCode = inlineHcaKey.Value,
                    SubKey = inlineHcaSubkey
                });
            }

            string? inlineFmodKey = TryGetFmodDecryptionKey();
            if (!string.IsNullOrEmpty(inlineFmodKey)
                && ExternalMiddlewareKeyProfileSet.TryParseFmodKeyBytes(inlineFmodKey, out _, out _))
            {
                effective = effective.WithFmodFsbKey(new FmodFsbKeyProfile
                {
                    Name = "inline_fmod_key",
                    Pattern = "*",
                    FsbKey = inlineFmodKey,
                    CipherMode = FmodFsbCipherMode.Auto
                });
            }

            return effective;
        }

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
            var filePaths = DecryptionHelper.GetLoadedProfileFilePaths();
            if (filePaths.Count == 0)
            {
                return 0;
            }

            ExternalMiddlewareKeyProfileSet merged = _keyProfiles;
            int addedProfiles = 0;

            for (int i = 0; i < filePaths.Count; i++)
            {
                string path = filePaths[i];
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    continue;
                }

                if (ExternalMiddlewareKeyProfileSet.TryLoadFromFile(path, out var parsed, out _)
                    && parsed != null
                    && parsed.HasAnyKeys)
                {
                    merged = merged.Merge(parsed);
                    addedProfiles += parsed.TotalProfileCount;
                }
            }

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
        {
            var effective = BuildEffectiveKeyProfiles();
            var moduleProfiles = effective.HasAnyKeys ? effective : null;
            if (_registry.GetModule(CriwareAudioModule.DefaultModuleId) is CriwareAudioModule criModule)
            {
                criModule.KeyProfiles = moduleProfiles;
            }

            if (_registry.GetModule(FmodAudioModule.DefaultModuleId) is FmodAudioModule fmodModule)
            {
                fmodModule.KeyProfiles = moduleProfiles;
            }

            if (_registry.GetModule(WwiseAudioModule.DefaultModuleId) is WwiseAudioModule wwiseModule)
            {
                wwiseModule.KeyProfiles = moduleProfiles;
            }
        }

        private void RefreshKeyProfileBindings()
        {
            var effective = BuildEffectiveKeyProfiles();
            ActiveKeyProfileEntries.Clear();
            for (int i = 0; i < effective.CriwareHcaKeys.Count; i++)
            {
                var p = effective.CriwareHcaKeys[i];
                string sub = p.SubKey.HasValue ? $", subKey=0x{p.SubKey.Value:X4}" : string.Empty;
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                ActiveKeyProfileEntries.Add(new ExternalKeyValueItemViewModel(
                    $"CRIWARE HCA ({p.Name})",
                    $"pattern={scope}, key=0x{p.KeyCode:X16}{sub}"));
            }

            for (int i = 0; i < effective.FmodFsbKeys.Count; i++)
            {
                var p = effective.FmodFsbKeys[i];
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                ActiveKeyProfileEntries.Add(new ExternalKeyValueItemViewModel(
                    $"FMOD FSB5 ({p.Name})",
                    $"pattern={scope}, mode={p.CipherMode}"));
            }

            for (int i = 0; i < effective.SeededFnvXorProfiles.Count; i++)
            {
                var p = effective.SeededFnvXorProfiles[i];
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                ActiveKeyProfileEntries.Add(new ExternalKeyValueItemViewModel(
                    $"Wwise Seeded-FNV-XOR ({p.Name})",
                    $"pattern={scope}, magic={p.MagicHex ?? "-"}"));
            }

            for (int i = 0; i < effective.XxteaTextProfiles.Count; i++)
            {
                var p = effective.XxteaTextProfiles[i];
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                ActiveKeyProfileEntries.Add(new ExternalKeyValueItemViewModel(
                    $"XXTEA Text ({p.Name})",
                    $"pattern={scope}, base64={p.ExpectBase64}"));
            }

            if (effective.HasAnyKeys)
            {
                var parts = new List<string>(4)
                {
                    $"{effective.CriwareHcaKeys.Count} CRIWARE HCA",
                    $"{effective.FmodFsbKeys.Count} FMOD FSB5"
                };
                if (effective.SeededFnvXorProfiles.Count > 0)
                {
                    parts.Add($"{effective.SeededFnvXorProfiles.Count} Wwise PCK");
                }
                if (effective.XxteaTextProfiles.Count > 0)
                {
                    parts.Add($"{effective.XxteaTextProfiles.Count} XXTEA Text");
                }
                KeyProfileStatusText = $"Active key profiles: {string.Join(", ", parts)}.";
            }
            else
            {
                KeyProfileStatusText = "No key profiles active.";
            }

            OnPropertyChanged(nameof(KeyProfiles));
            OnPropertyChanged(nameof(HasActiveKeyProfiles));
        }

        private void NotifyKeyProfileCommands()
        {
            _applyKeyProfilesCommand.NotifyCanExecuteChanged();
            _clearKeyProfilesCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(HasActiveKeyProfiles));
        }

        private bool HasMatchingKeyForResource(ExternalResourceDescriptor resource, ExternalStreamDescriptor stream)
        {
            var effective = BuildEffectiveKeyProfiles();
            string? matchPath = resource.FilePath ?? resource.RelativePath ?? resource.DisplayName;

            if (string.Equals(resource.ModuleId, CriwareAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                bool isHca = stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                    || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);
                return isHca && (TryGetUserDecryptionKey().HasValue || effective.ResolveCriwareHcaKeys(matchPath).Count > 0);
            }

            if (string.Equals(resource.ModuleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrEmpty(TryGetFmodDecryptionKey()) || effective.ResolveFmodFsbKeys(matchPath).Count > 0;
            }

            if (string.Equals(resource.ModuleId, WwiseAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return effective.ResolveSeededFnvXorProfiles(matchPath).Count > 0;
            }

            if (IsCriUsmResource(resource))
            {
                return TryGetUserDecryptionKey().HasValue;
            }

            return TryGetUserDecryptionKey().HasValue;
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

        // Audio preview properties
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

        // Video preview properties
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

            var options = new ExternalScanOptions
            {
                Recursive = RecursiveScan,
                InspectMatchedContainers = true,
                ProbeUnknownExtensions = ProbeUnknownExtensions
            };

            try
            {
                ExternalDiscoveryReport report = await Task.Run(
                    () => _registry.ScanDirectory(root, options, scanCts.Token),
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
                    ? BuildSummaryBadge(_lastReport, FilteredResources.Count)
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

            var resource = resourceItem.Descriptor;
            var stream = streamItem.Descriptor;
            ulong? userKey = TryGetUserDecryptionKey();
            ushort? userSubkey = TryGetUserDecryptionSubkey();
            string? fmodKey = TryGetFmodDecryptionKey();
            var effectiveProfiles = BuildEffectiveKeyProfiles();
            bool hasMatchingKey = HasMatchingKeyForResource(resource, stream);

            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasMatchingKey)
            {
                string msg = $"Stream '{stream.Name}' is protected ({stream.ProtectionStatus}) and cannot be previewed.";
                var diag = new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id);
                AudioPreviewSummary = msg;
                StatusText = msg;
                return new ExternalAudioPreviewPreparationResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    SummaryText = msg,
                    ErrorMessage = msg,
                    Diagnostics = new[] { diag }
                };
            }

            AudioPreviewSummary = $"Preparing audio preview for '{stream.Name}' ({stream.Codec})...";

            var previewOptions = new ExternalPreviewOptions
            {
                DecryptionKey = userKey,
                DecryptionSubkey = userSubkey,
                FsbDecryptionKey = fmodKey,
                KeyProfiles = effectiveProfiles.HasAnyKeys ? effectiveProfiles : null
            };

            ExternalPreviewResult previewResult = await Task.Run(
                () => IsCriUsmResource(resource) && ExternalVideoModule.SupportsUsmAudioPreview(resource, stream)
                    ? CriUsmParser.CreateAudioPreview(resource.FilePath, stream.Id, previewOptions, cancellationToken)
                    : _registry.CreatePreview(resource, stream, previewOptions, cancellationToken),
                cancellationToken);

            if (!previewResult.Success || previewResult.WavBytes == null || previewResult.WavBytes.Length == 0)
            {
                string reason = !string.IsNullOrWhiteSpace(previewResult.ErrorMessage)
                    ? previewResult.ErrorMessage
                    : (!string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                        ? stream.UnsupportedReason
                        : $"Audio preview is not available for stream '{stream.Name}' ({stream.Codec}).");
                AudioPreviewSummary = reason;
                StatusText = reason;
                return new ExternalAudioPreviewPreparationResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = previewResult.OriginalDurationSeconds > 0
                        ? previewResult.OriginalDurationSeconds
                        : stream.DurationSeconds,
                    SummaryText = reason,
                    ErrorMessage = reason,
                    Diagnostics = previewResult.Diagnostics
                };
            }

            string ext = DetectAudioPayloadExtension(previewResult.WavBytes);
            double duration = previewResult.PreviewDurationSeconds > 0d
                ? previewResult.PreviewDurationSeconds
                : (stream.DurationSeconds > 0d ? stream.DurationSeconds : 0d);
            int sampleRate = previewResult.SampleRate > 0 ? previewResult.SampleRate : stream.SampleRate;
            int channels = previewResult.Channels > 0 ? previewResult.Channels : stream.Channels;
            int bits = previewResult.BitsPerSample > 0 ? previewResult.BitsPerSample : stream.BitsPerSample;

            string truncatedTag = previewResult.IsTruncated ? " [Bounded Preview]" : string.Empty;
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{stream.Name} | {stream.Codec} -> {ext.TrimStart('.').ToUpperInvariant()} | {sampleRate} Hz, {channels} ch | {ExternalMiddlewareFormatHelpers.FormatDuration(duration)}{truncatedTag}");

            AudioDurationSeconds = duration;
            AudioPositionSeconds = 0d;
            AudioPreviewSummary = summary;
            StatusText = $"Audio preview ready: {stream.Name}";

            return new ExternalAudioPreviewPreparationResult
            {
                Success = true,
                StreamId = stream.Id,
                WavBytes = previewResult.WavBytes,
                SuggestedExtension = ext,
                SampleRate = sampleRate,
                Channels = channels,
                BitsPerSample = bits,
                PreviewDurationSeconds = duration,
                OriginalDurationSeconds = previewResult.OriginalDurationSeconds > 0d ? previewResult.OriginalDurationSeconds : duration,
                IsTruncated = previewResult.IsTruncated,
                SummaryText = summary,
                Diagnostics = previewResult.Diagnostics
            };
        }

        public async Task<ExternalVideoPreviewPreparationResult> PrepareVideoPreviewAsync(
            string tempDir,
            CancellationToken cancellationToken = default)
        {
            var resourceItem = SelectedResource;
            var streamItem = SelectedStream;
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

            var resource = resourceItem.Descriptor;
            var stream = streamItem?.Descriptor;

            bool isStandardVideo = IsDirectStandardVideoResource(resource);
            bool isCriUsm = IsCriUsmResource(resource);
            if (!isStandardVideo && !isCriUsm)
            {
                string unsupportedMsg = $"Resource '{resourceItem.DisplayName}' ({resource.FormatId}) is not a previewable video container.";
                var unsupportedDiag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_UNSUPPORTED", ExternalDiagnosticSeverity.Info, unsupportedMsg, resource.FilePath);
                ActiveVideoPreviewPath = null;
                ActiveVideoPreviewIsTemporary = false;
                VideoPreviewSummary = unsupportedMsg;
                return new ExternalVideoPreviewPreparationResult
                {
                    Success = false,
                    SummaryText = unsupportedMsg,
                    ErrorMessage = unsupportedMsg,
                    Diagnostics = new[] { unsupportedDiag }
                };
            }

            ulong? userKey = TryGetUserDecryptionKey();
            bool isProtected = resource.IsEncrypted
                || resource.ProtectionStatus != ExternalProtectionStatus.None
                || (stream != null && (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None));
            if (isProtected && !(isCriUsm && userKey.HasValue))
            {
                var protection = stream != null && stream.ProtectionStatus != ExternalProtectionStatus.None
                    ? stream.ProtectionStatus
                    : (resource.ProtectionStatus != ExternalProtectionStatus.None
                        ? resource.ProtectionStatus
                        : ExternalProtectionStatus.Encrypted);
                string msg = $"Video resource '{resourceItem.DisplayName}' is protected ({protection}) and cannot be previewed.";
                var diag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream?.Id ?? resource.FilePath);
                ActiveVideoPreviewPath = null;
                ActiveVideoPreviewIsTemporary = false;
                VideoPreviewSummary = msg;
                StatusText = msg;
                return new ExternalVideoPreviewPreparationResult
                {
                    Success = false,
                    TrackId = stream?.Id,
                    SummaryText = msg,
                    ErrorMessage = msg,
                    Diagnostics = new[] { diag }
                };
            }

            if (string.IsNullOrWhiteSpace(resource.FilePath) || !File.Exists(resource.FilePath))
            {
                string msg = $"Video file does not exist on disk: '{resource.FilePath}'.";
                var diag = new ExternalDiagnostic("EXT_VIDEO_SOURCE_MISSING", ExternalDiagnosticSeverity.Error, msg, resource.FilePath);
                ActiveVideoPreviewPath = null;
                ActiveVideoPreviewIsTemporary = false;
                VideoPreviewSummary = msg;
                StatusText = msg;
                return new ExternalVideoPreviewPreparationResult
                {
                    Success = false,
                    SummaryText = msg,
                    ErrorMessage = msg,
                    Diagnostics = new[] { diag }
                };
            }

            if (isStandardVideo)
            {
                double duration = ResolveVideoDurationSeconds(resource, stream);
                string details = streamItem != null && streamItem.DetailsText != "-"
                    ? $" | {streamItem.DetailsText}"
                    : string.Empty;
                string summary = $"{resourceItem.DisplayName} ({resource.FormatId}){details} | Direct container playback";

                ActiveVideoPreviewPath = resource.FilePath;
                ActiveVideoPreviewIsTemporary = false;
                VideoDurationSeconds = duration;
                VideoPositionSeconds = 0d;
                VideoPreviewSummary = summary;
                StatusText = $"Video preview ready: {resourceItem.DisplayName}";

                return new ExternalVideoPreviewPreparationResult
                {
                    Success = true,
                    PreviewFilePath = resource.FilePath,
                    IsTemporaryFile = false,
                    TrackId = stream?.Id,
                    SummaryText = summary
                };
            }

            if (isCriUsm)
            {
                if (string.IsNullOrWhiteSpace(tempDir))
                {
                    const string msg = "Temporary preview directory cannot be empty for CRIWARE USM demux.";
                    VideoPreviewSummary = msg;
                    return new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        SummaryText = msg,
                        ErrorMessage = msg
                    };
                }

                ExternalStreamDescriptor? targetTrack = ResolveUsmPreviewTrack(resource, stream, allowEncrypted: userKey.HasValue, out string? trackError);
                if (targetTrack == null)
                {
                    string reason = trackError ?? "CRIWARE USM container has no demuxable video or audio elementary track.";
                    var diag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_UNSUPPORTED_TRACK", ExternalDiagnosticSeverity.Warning, reason, stream?.Id ?? resource.FilePath);
                    ActiveVideoPreviewPath = null;
                    ActiveVideoPreviewIsTemporary = false;
                    VideoPreviewSummary = reason;
                    StatusText = reason;
                    return new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = stream?.Id,
                        SummaryText = reason,
                        ErrorMessage = reason,
                        Diagnostics = new[] { diag }
                    };
                }

                VideoPreviewSummary = $"Demuxing USM track '{targetTrack.Id}' ({targetTrack.Codec})...";

                var videoModule = ResolveExternalVideoModule();
                string workSubDir = Path.Combine(Path.GetFullPath(tempDir), "usm_preview_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workSubDir);

                VideoStreamExtractionResult extractResult;
                try
                {
                    extractResult = await Task.Run(
                        () => videoModule.StreamExtractor.ExtractStreams(
                            resource.FilePath,
                            workSubDir,
                            new VideoStreamExtractionOptions
                            {
                                TrackIds = new[] { targetTrack.Id },
                                WriteMetadataSidecar = false,
                                OverwriteExisting = true,
                                DecryptionKey = userKey
                            },
                            cancellationToken),
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    TryDeleteDirectoryQuietly(workSubDir);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDeleteDirectoryQuietly(workSubDir);
                    string msg = $"Failed to demux USM track '{targetTrack.Id}': {ex.Message}";
                    var diag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_DEMUX_ERROR", ExternalDiagnosticSeverity.Error, msg, targetTrack.Id);
                    ActiveVideoPreviewPath = null;
                    ActiveVideoPreviewIsTemporary = false;
                    VideoPreviewSummary = msg;
                    StatusText = msg;
                    return new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = targetTrack.Id,
                        SummaryText = msg,
                        ErrorMessage = msg,
                        Diagnostics = new[] { diag }
                    };
                }

                var extracted = extractResult.Tracks.FirstOrDefault(t =>
                    t.Extracted && !string.IsNullOrWhiteSpace(t.OutputPath) && File.Exists(t.OutputPath));

                if (!extractResult.Success || extracted == null || string.IsNullOrWhiteSpace(extracted.OutputPath))
                {
                    TryDeleteDirectoryQuietly(workSubDir);
                    string? skippedReason = extractResult.Tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.SkippedReason))?.SkippedReason;
                    string reason = !string.IsNullOrWhiteSpace(extractResult.ErrorMessage)
                        ? extractResult.ErrorMessage
                        : (!string.IsNullOrWhiteSpace(skippedReason)
                            ? skippedReason
                            : $"USM track '{targetTrack.Id}' could not be demuxed for preview.");

                    var diags = extractResult.Diagnostics.Count > 0
                        ? extractResult.Diagnostics
                        : new[] { new ExternalDiagnostic("EXT_VIDEO_PREVIEW_DEMUX_EMPTY", ExternalDiagnosticSeverity.Warning, reason, targetTrack.Id) };

                    ActiveVideoPreviewPath = null;
                    ActiveVideoPreviewIsTemporary = false;
                    VideoPreviewSummary = reason;
                    StatusText = reason;
                    return new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = targetTrack.Id,
                        SummaryText = reason,
                        ErrorMessage = reason,
                        Diagnostics = diags
                    };
                }

                TrackTempPreviewFile(extracted.OutputPath, workSubDir);

                double duration = targetTrack.DurationSeconds > 0d
                    ? targetTrack.DurationSeconds
                    : ResolveVideoDurationSeconds(resource, targetTrack);
                string summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{resourceItem.DisplayName} | Demuxed USM track '{targetTrack.Id}' ({targetTrack.Codec}, {ExternalMiddlewareFormatHelpers.FormatByteSize(extracted.OutputSizeBytes)})");

                ActiveVideoPreviewPath = extracted.OutputPath;
                ActiveVideoPreviewIsTemporary = true;
                VideoDurationSeconds = duration;
                VideoPositionSeconds = 0d;
                VideoPreviewSummary = summary;
                StatusText = $"USM track demuxed for preview: {targetTrack.Id}";

                return new ExternalVideoPreviewPreparationResult
                {
                    Success = true,
                    PreviewFilePath = extracted.OutputPath,
                    IsTemporaryFile = true,
                    TempDirectory = workSubDir,
                    TrackId = targetTrack.Id,
                    SummaryText = summary,
                    Diagnostics = extractResult.Diagnostics
                };
            }

            string fallbackMsg = $"Resource '{resourceItem.DisplayName}' ({resource.FormatId}) is not a previewable video container.";
            var fallbackDiag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_UNSUPPORTED", ExternalDiagnosticSeverity.Info, fallbackMsg, resource.FilePath);
            ActiveVideoPreviewPath = null;
            ActiveVideoPreviewIsTemporary = false;
            VideoPreviewSummary = fallbackMsg;
            return new ExternalVideoPreviewPreparationResult
            {
                Success = false,
                SummaryText = fallbackMsg,
                ErrorMessage = fallbackMsg,
                Diagnostics = new[] { fallbackDiag }
            };
        }

        public void ReleaseTempPreviewPath(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            string? dirToDelete = null;
            lock (_tempTrackingGate)
            {
                if (_tempFileToDirectory.Remove(filePath, out string? trackedDir))
                {
                    bool stillReferenced = _tempFileToDirectory.Values.Any(d =>
                        string.Equals(d, trackedDir, StringComparison.OrdinalIgnoreCase));
                    if (!stillReferenced)
                    {
                        _trackedTempDirectories.Remove(trackedDir);
                        dirToDelete = trackedDir;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(dirToDelete))
            {
                TryDeleteDirectoryQuietly(dirToDelete);
            }
        }

        public void CleanupTempVideoPreviews()
        {
            string[] dirs;
            lock (_tempTrackingGate)
            {
                dirs = _trackedTempDirectories.ToArray();
                _trackedTempDirectories.Clear();
                _tempFileToDirectory.Clear();
            }

            for (int i = 0; i < dirs.Length; i++)
            {
                TryDeleteDirectoryQuietly(dirs[i]);
            }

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
                var result = await Task.Run(
                    () => ExportSingleStreamInternal(resource, stream, outputDir, cancellationToken),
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
                var summary = await Task.Run(() =>
                {
                    var exportedPaths = new List<string>();
                    var failures = new List<ExternalExportFailure>();
                    var diagnostics = new List<ExternalDiagnostic>();
                    var reservedSubfolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int succeededResources = 0;
                    int skippedStreams = 0;

                    for (int i = 0; i < resources.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var item = resources[i];
                        var descriptor = item.Descriptor;
                        string targetDir = fullRoot;

                        if (createPerResourceSubfolders)
                        {
                            string folderSegment = DefaultExternalResourceExporter.SanitizeFileNameSegment(
                                !string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : $"resource_{i:D3}");
                            string candidateName = folderSegment;
                            int suffix = 1;
                            while (!reservedSubfolders.Add(candidateName))
                            {
                                candidateName = $"{folderSegment}_{suffix++}";
                            }

                            targetDir = SafePathValidator.ResolveSafeOutputPath(fullRoot, candidateName);
                        }

                        var singleOutcome = ExportSingleResourceIsolated(
                            descriptor,
                            targetDir,
                            exportRaw,
                            exportMetadata,
                            cancellationToken);

                        if (singleOutcome.Diagnostics.Count > 0)
                        {
                            diagnostics.AddRange(singleOutcome.Diagnostics);
                        }

                        if (singleOutcome.ExportedPaths.Count > 0)
                        {
                            exportedPaths.AddRange(singleOutcome.ExportedPaths);
                        }

                        skippedStreams += singleOutcome.SkippedStreams;

                        if (singleOutcome.Success)
                        {
                            succeededResources++;
                        }
                        else
                        {
                            failures.Add(new ExternalExportFailure(
                                item.DisplayName,
                                descriptor.FilePath,
                                singleOutcome.ErrorMessage ?? "Export failed."));
                        }
                    }

                    string message = failures.Count == 0
                        ? $"Exported {exportedPaths.Count} file(s) from {succeededResources}/{resources.Count} resource(s)."
                        : $"Exported {exportedPaths.Count} file(s) from {succeededResources}/{resources.Count} resource(s) with {failures.Count} failure(s).";

                    return new ExternalBatchExportSummary
                    {
                        Success = failures.Count == 0,
                        OutputDirectory = fullRoot,
                        ProcessedResourceCount = resources.Count,
                        SucceededResourceCount = succeededResources,
                        FailedResourceCount = failures.Count,
                        ExportedFileCount = exportedPaths.Count,
                        SkippedStreamCount = skippedStreams,
                        ExportedFilePaths = exportedPaths,
                        Failures = failures,
                        Diagnostics = diagnostics,
                        SummaryMessage = message,
                        ErrorMessage = failures.Count > 0 ? failures[0].ErrorMessage : null
                    };
                }, cancellationToken);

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

        private (bool Success, List<string> ExportedPaths, int SkippedStreams, List<ExternalDiagnostic> Diagnostics, string? ErrorMessage)
            ExportSingleResourceIsolated(
                ExternalResourceDescriptor descriptor,
                string targetDir,
                bool exportRaw,
                bool exportMetadata,
                CancellationToken cancellationToken)
        {
            var exportedPaths = new List<string>();
            var diagnostics = new List<ExternalDiagnostic>();
            int skippedStreams = 0;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(descriptor.FilePath) || !File.Exists(descriptor.FilePath))
                {
                    string missingMsg = $"Source file not found: '{descriptor.FilePath}'.";
                    diagnostics.Add(new ExternalDiagnostic(
                        "EXT_EXPORT_SOURCE_MISSING",
                        ExternalDiagnosticSeverity.Error,
                        missingMsg,
                        descriptor.FilePath));
                    return (false, exportedPaths, skippedStreams, diagnostics, missingMsg);
                }

                Directory.CreateDirectory(targetDir);

                ulong? userKey = TryGetUserDecryptionKey();
                ushort? userSubkey = TryGetUserDecryptionSubkey();
                string? fmodKey = TryGetFmodDecryptionKey();
                var effectiveProfiles = BuildEffectiveKeyProfiles();

                if (IsCriUsmResource(descriptor))
                {
                    var videoModule = ResolveExternalVideoModule();
                    var demuxResult = videoModule.StreamExtractor.ExtractStreams(
                        descriptor.FilePath,
                        targetDir,
                        new VideoStreamExtractionOptions
                        {
                            WriteMetadataSidecar = exportMetadata,
                            OverwriteExisting = false,
                            DecodeAudioToWav = DecodeVideoAudioToWav,
                            DecryptionKey = userKey
                        },
                        cancellationToken);

                    if (demuxResult.Diagnostics.Count > 0)
                    {
                        diagnostics.AddRange(demuxResult.Diagnostics);
                    }

                    if (!demuxResult.Success)
                    {
                        return (false, exportedPaths, skippedStreams, diagnostics, demuxResult.ErrorMessage ?? "USM demux export failed.");
                    }

                    for (int t = 0; t < demuxResult.Tracks.Count; t++)
                    {
                        var track = demuxResult.Tracks[t];
                        if (track.Extracted && !string.IsNullOrWhiteSpace(track.OutputPath) && File.Exists(track.OutputPath))
                        {
                            exportedPaths.Add(track.OutputPath);
                            if (!string.IsNullOrWhiteSpace(track.DecodedAudioOutputPath) && File.Exists(track.DecodedAudioOutputPath))
                            {
                                exportedPaths.Add(track.DecodedAudioOutputPath);
                            }
                        }
                        else if (!track.Extracted)
                        {
                            skippedStreams++;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(demuxResult.MetadataSidecarPath) && File.Exists(demuxResult.MetadataSidecarPath))
                    {
                        exportedPaths.Add(demuxResult.MetadataSidecarPath);
                    }
                }
                else
                {
                    var exportResult = _registry.ExportResource(
                        descriptor,
                        targetDir,
                        new ExternalExportOptions
                        {
                            WriteMetadataSidecar = exportMetadata,
                            InjectWavSmplLoopChunk = true,
                            OverwriteExisting = false,
                            DecryptionKey = userKey,
                            DecryptionSubkey = userSubkey,
                            FsbDecryptionKey = fmodKey,
                            KeyProfiles = effectiveProfiles.HasAnyKeys ? effectiveProfiles : null
                        },
                        cancellationToken);

                    if (exportResult.Diagnostics.Count > 0)
                    {
                        diagnostics.AddRange(exportResult.Diagnostics);
                    }

                    if (!exportResult.Success)
                    {
                        return (false, exportedPaths, skippedStreams, diagnostics, exportResult.ErrorMessage ?? "Resource export failed.");
                    }

                    for (int s = 0; s < exportResult.Streams.Count; s++)
                    {
                        var entry = exportResult.Streams[s];
                        if (entry.Exported && !string.IsNullOrWhiteSpace(entry.OutputPath) && File.Exists(entry.OutputPath))
                        {
                            exportedPaths.Add(entry.OutputPath);
                        }
                        else if (!entry.Exported)
                        {
                            skippedStreams++;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(exportResult.MetadataSidecarPath) && File.Exists(exportResult.MetadataSidecarPath))
                    {
                        exportedPaths.Add(exportResult.MetadataSidecarPath);
                    }
                }

                if (exportRaw)
                {
                    var reserved = SafePathValidator.CreateReservedPathSet();
                    string rawName = Path.GetFileName(descriptor.FilePath);
                    string stem = DefaultExternalResourceExporter.SanitizeFileNameSegment(Path.GetFileNameWithoutExtension(rawName));
                    string ext = Path.GetExtension(rawName);
                    string safeRawName = string.IsNullOrEmpty(ext) ? stem + ".bin" : stem + ext;
                    string rawTarget = SafePathValidator.ReserveUniqueSafeOutputPath(
                        targetDir,
                        safeRawName,
                        reserved,
                        checkExistingOnDisk: true);
                    File.Copy(descriptor.FilePath, rawTarget, overwrite: false);
                    exportedPaths.Add(rawTarget);
                }

                return (true, exportedPaths, skippedStreams, diagnostics, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string err = $"Export failed for '{descriptor.DisplayName}': {ex.Message}";
                diagnostics.Add(new ExternalDiagnostic("EXT_UI_EXPORT_ERROR", ExternalDiagnosticSeverity.Error, err, descriptor.FilePath));
                return (false, exportedPaths, skippedStreams, diagnostics, err);
            }
        }

        private ExternalSingleStreamExportResult ExportSingleStreamInternal(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor stream,
            string outputDir,
            CancellationToken cancellationToken)
        {
            ulong? userKey = TryGetUserDecryptionKey();
            ushort? userSubkey = TryGetUserDecryptionSubkey();
            string? fmodKey = TryGetFmodDecryptionKey();
            var effectiveProfiles = BuildEffectiveKeyProfiles();
            bool hasMatchingKey = HasMatchingKeyForResource(resource, stream);
            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasMatchingKey)
            {
                string msg = $"Protected stream '{stream.Name}' ({stream.ProtectionStatus}) was not decoded or exported.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id)
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(resource.FilePath) || !File.Exists(resource.FilePath))
            {
                string msg = $"Source file not found: '{resource.FilePath}'.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_SOURCE_MISSING", ExternalDiagnosticSeverity.Error, msg, resource.FilePath)
                    }
                };
            }

            string fullRoot = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(fullRoot);

            if (IsCriUsmResource(resource))
            {
                var videoModule = ResolveExternalVideoModule();
                var extract = videoModule.StreamExtractor.ExtractStreams(
                    resource.FilePath,
                    fullRoot,
                    new VideoStreamExtractionOptions
                    {
                        TrackIds = new[] { stream.Id },
                        WriteMetadataSidecar = false,
                        OverwriteExisting = false,
                        DecodeAudioToWav = DecodeVideoAudioToWav,
                        DecryptionKey = userKey
                    },
                    cancellationToken);

                var entry = extract.Tracks.FirstOrDefault(t =>
                    string.Equals(t.TrackId, stream.Id, StringComparison.OrdinalIgnoreCase));

                if (!extract.Success || entry == null || !entry.Extracted || string.IsNullOrWhiteSpace(entry.OutputPath))
                {
                    string reason = !string.IsNullOrWhiteSpace(extract.ErrorMessage)
                        ? extract.ErrorMessage
                        : (!string.IsNullOrWhiteSpace(entry?.SkippedReason)
                            ? entry.SkippedReason
                            : $"USM stream '{stream.Id}' could not be extracted.");
                    return new ExternalSingleStreamExportResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        ErrorMessage = reason,
                        Diagnostics = extract.Diagnostics
                    };
                }

                string chosenPath = DecodeVideoAudioToWav
                    && !string.IsNullOrWhiteSpace(entry.DecodedAudioOutputPath)
                    && File.Exists(entry.DecodedAudioOutputPath)
                    ? entry.DecodedAudioOutputPath
                    : entry.OutputPath;
                long chosenSize = string.Equals(chosenPath, entry.DecodedAudioOutputPath, StringComparison.OrdinalIgnoreCase)
                    ? entry.DecodedAudioSizeBytes
                    : entry.OutputSizeBytes;

                return new ExternalSingleStreamExportResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    OutputPath = chosenPath,
                    OutputSizeBytes = chosenSize,
                    Diagnostics = extract.Diagnostics
                };
            }

            var module = _registry.GetModule(resource.ModuleId);
            if (module == null || module.AudioDecoder == null)
            {
                string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Module '{resource.ModuleId}' does not provide a stream decoder; use 'Export Selected' with Raw Copy to export the container.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = reason,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_NO_STREAM_DECODER", ExternalDiagnosticSeverity.Loss, reason, stream.Id)
                    }
                };
            }

            if ((!stream.IsDecodable && !hasMatchingKey)
                || (!stream.IsEncrypted && !module.AudioDecoder.CanDecodeCodec(stream.Codec)))
            {
                string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Codec '{stream.Codec}' is not decodable by module '{module.ModuleId}'.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = reason,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, reason, stream.Id)
                    }
                };
            }

            var input = ExternalDiscoveryInput.FromFile(resource.FilePath);
            var decoded = module.AudioDecoder.DecodeStream(
                input,
                stream,
                new ExternalDecodeOptions
                {
                    DecryptionKey = userKey,
                    DecryptionSubkey = userSubkey,
                    FsbDecryptionKey = fmodKey,
                    KeyProfiles = effectiveProfiles.HasAnyKeys ? effectiveProfiles : null
                },
                cancellationToken);
            if (!decoded.Success || decoded.WavBytes == null || decoded.WavBytes.Length == 0)
            {
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = decoded.ErrorMessage ?? $"Failed to decode stream '{stream.Name}'.",
                    Diagnostics = decoded.Diagnostics
                };
            }

            byte[] outputBytes = decoded.WavBytes;
            bool loopWritten = false;
            string extension = DetectAudioPayloadExtension(outputBytes);

            if (string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase)
                && stream.IsLooping
                && stream.LoopStart.HasValue
                && stream.LoopEnd.HasValue
                && stream.LoopStart.Value >= 0
                && stream.LoopEnd.Value >= stream.LoopStart.Value
                && stream.LoopEnd.Value <= uint.MaxValue
                && AudioMetadataExporter.TryInspectWav(outputBytes, out var wavInfo)
                && !wavInfo.HasSmplChunk)
            {
                int rate = wavInfo.SampleRate > 0 ? wavInfo.SampleRate : stream.SampleRate;
                outputBytes = AudioMetadataExporter.InjectWavSmplChunk(
                    outputBytes,
                    (uint)stream.LoopStart.Value,
                    (uint)stream.LoopEnd.Value,
                    rate);
                loopWritten = true;
            }

            string rawStem = !string.IsNullOrWhiteSpace(stream.Name) ? stream.Name : stream.Id;
            string safeFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(rawStem) + extension;
            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            string targetPath = SafePathValidator.ReserveUniqueSafeOutputPath(
                fullRoot,
                safeFileName,
                reservedPaths,
                checkExistingOnDisk: true);

            File.WriteAllBytes(targetPath, outputBytes);

            return new ExternalSingleStreamExportResult
            {
                Success = true,
                StreamId = stream.Id,
                OutputPath = targetPath,
                OutputSizeBytes = outputBytes.Length,
                LoopChunkWritten = loopWritten,
                Diagnostics = decoded.Diagnostics
            };
        }

        private void ApplyDiscoveryReport(ExternalDiscoveryReport report)
        {
            _lastReport = report;
            _allResources.Clear();

            var orderedResources = report.Resources
                .OrderBy(r => r.ModuleId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.RelativePath ?? r.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            for (int i = 0; i < orderedResources.Length; i++)
            {
                var res = orderedResources[i];
                string moduleName = MapModuleIdToFilterName(res.ModuleId, _registry);
                _allResources.Add(new ExternalResourceItemViewModel(res, moduleName));
            }

            AllDiagnostics.Clear();
            foreach (var diag in _startupDiagnostics)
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
            SummaryBadgeText = BuildSummaryBadge(report, FilteredResources.Count);
            StatusText = string.Create(
                CultureInfo.InvariantCulture,
                $"Scan complete: {_allResources.Count} resource(s), {totalStreams} stream(s), {report.ScannedFileCount} file(s) probed.");
        }

        private void ApplyFilters()
        {
            string? previousResourceId = SelectedResource?.Descriptor.ResourceId;
            string query = SearchText.Trim();
            string moduleFilter = SelectedModuleFilter;
            string kindFilter = SelectedKindFilter;

            FilteredResources.Clear();
            for (int i = 0; i < _allResources.Count; i++)
            {
                var item = _allResources[i];
                if (!MatchesModuleFilter(item, moduleFilter))
                {
                    continue;
                }

                if (!MatchesKindFilter(item, kindFilter))
                {
                    continue;
                }

                if (!MatchesSearch(item, query))
                {
                    continue;
                }

                FilteredResources.Add(item);
            }

            OnPropertyChanged(nameof(HasNoResources));
            if (_lastReport != null)
            {
                SummaryBadgeText = BuildSummaryBadge(_lastReport, FilteredResources.Count);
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

            SelectedResourceStreams.Clear();
            SelectedDiagnostics.Clear();
            SelectedResourceMetadata.Clear();
            SelectedResourceEvents.Clear();
            SelectedResourceAssociations.Clear();
            SelectedResourceCompanions.Clear();

            var resourceItem = _selectedResource;
            if (resourceItem == null)
            {
                SelectedResourceLicenseSummary = "Select a resource to view module and license information.";
                SelectedStream = null;
                UpdatePreviewAvailability();
                RaiseSelectionMetadataPropertyChanges();
                NotifyCommandStates();
                PreviewSelectionChanged?.Invoke();
                return;
            }

            var descriptor = resourceItem.Descriptor;
            var module = _registry.GetModule(descriptor.ModuleId);
            bool hasUserKey = TryGetUserDecryptionKey().HasValue;
            bool moduleCanPreviewAudio = module != null && (module.Previewer != null || module.AudioDecoder != null);
            bool directVideo = IsDirectStandardVideoResource(descriptor)
                && !descriptor.IsEncrypted
                && descriptor.ProtectionStatus == ExternalProtectionStatus.None;
            bool isUsm = IsCriUsmResource(descriptor)
                && ((!descriptor.IsEncrypted && descriptor.ProtectionStatus == ExternalProtectionStatus.None) || hasUserKey);

            for (int i = 0; i < descriptor.Streams.Count; i++)
            {
                var stream = descriptor.Streams[i];
                bool streamProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
                bool isUsmAudio = IsCriUsmResource(descriptor) && ExternalVideoModule.SupportsUsmAudioPreview(descriptor, stream);
                bool hasKeyForStream = HasMatchingKeyForResource(descriptor, stream);
                bool isFmodEncryptedOpaque = string.Equals(descriptor.ModuleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase)
                    && streamProtected
                    && hasKeyForStream;

                bool canAudio = ((!streamProtected
                        && stream.IsDecodable
                        && moduleCanPreviewAudio
                        && (module!.AudioDecoder == null || module.AudioDecoder.CanDecodeCodec(stream.Codec)))
                    || (hasKeyForStream
                        && streamProtected
                        && moduleCanPreviewAudio
                        && (isFmodEncryptedOpaque || (module!.AudioDecoder != null && module.AudioDecoder.CanDecodeCodec(stream.Codec))))
                    || (isUsmAudio && (!streamProtected || hasUserKey)));

                bool canVideo = (!streamProtected || (isUsm && hasUserKey))
                    && (directVideo || (isUsm && (!IsSubtitleTrack(stream))));

                SelectedResourceStreams.Add(new ExternalStreamItemViewModel(descriptor, stream, canAudio, canVideo));
            }

            for (int i = 0; i < descriptor.Diagnostics.Count; i++)
            {
                SelectedDiagnostics.Add(new ExternalDiagnosticItemViewModel(descriptor.Diagnostics[i]));
            }

            // Populate container metadata
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Display Name", resourceItem.DisplayName));
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Module", $"{resourceItem.ModuleDisplayName} ({descriptor.ModuleId})"));
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Format", descriptor.FormatId));
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Kind", descriptor.Kind.ToString()));
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("File Path", descriptor.FilePath));
            if (!string.IsNullOrWhiteSpace(descriptor.RelativePath))
            {
                SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Relative Path", descriptor.RelativePath));
            }
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("File Size", resourceItem.FileSizeText));
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Protection", descriptor.ProtectionStatus.ToString()));
            SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel("Confidence", descriptor.DetectionConfidence.ToString("0.00", CultureInfo.InvariantCulture)));

            foreach (var kv in descriptor.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                SelectedResourceMetadata.Add(new ExternalKeyValueItemViewModel(kv.Key, kv.Value));
            }

            for (int i = 0; i < descriptor.CompanionPaths.Count; i++)
            {
                SelectedResourceCompanions.Add(descriptor.CompanionPaths[i]);
            }

            for (int i = 0; i < descriptor.Events.Count; i++)
            {
                SelectedResourceEvents.Add(new ExternalEventItemViewModel(descriptor.Events[i]));
            }

            for (int i = 0; i < descriptor.Associations.Count; i++)
            {
                var assoc = descriptor.Associations[i];
                string val = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{assoc.UnityAssetType}: {assoc.UnityAssetName} ({assoc.EvidenceKind}, {assoc.Confidence:0.00})");
                SelectedResourceAssociations.Add(new ExternalKeyValueItemViewModel(assoc.UnityAssetPath, val));
            }

            if (module != null)
            {
                var lic = module.LicenseInfo;
                SelectedResourceLicenseSummary =
                    $"{lic.ModuleName} | License: {lic.LicenseSpdx} | {(lic.Redistributable ? "Redistributable" : "Restricted")} | {(lic.UsesNativeCode ? "Native" : "Pure Managed C#")} | {(lic.RequiresExternalSdk ? "Requires External SDK" : "No External SDK")}{Environment.NewLine}{lic.Notes}";
            }
            else
            {
                SelectedResourceLicenseSummary = $"Module '{descriptor.ModuleId}' is not currently registered.";
            }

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

            SelectedStreamMetadata.Clear();
            var streamItem = _selectedStream;
            if (streamItem != null)
            {
                var s = streamItem.Descriptor;
                SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Stream ID", s.Id));
                SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Name", streamItem.Name));
                SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Codec", streamItem.Codec));
                if (s.Channels > 0) SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Channels", streamItem.ChannelsText));
                if (s.SampleRate > 0) SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Sample Rate", streamItem.SampleRateText));
                if (s.BitsPerSample > 0) SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Bit Depth", $"{s.BitsPerSample}-bit"));
                if (s.DurationSeconds > 0d) SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Duration", streamItem.DurationText));
                if (s.SampleCount > 0) SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Sample Count", s.SampleCount.ToString(CultureInfo.InvariantCulture)));
                if (s.IsLooping) SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Loop Points", streamItem.LoopText));
                SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Protection", s.ProtectionStatus.ToString()));
                SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Decodable", s.IsDecodable ? "Yes" : "No"));
                if (!string.IsNullOrWhiteSpace(s.UnsupportedReason))
                {
                    SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel("Note", s.UnsupportedReason));
                }

                foreach (var kv in s.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    SelectedStreamMetadata.Add(new ExternalKeyValueItemViewModel(kv.Key, kv.Value));
                }
            }

            ResetAudioPlaybackState();
            ResetVideoPlaybackState(clearActivePath: true);
            UpdatePreviewAvailability();
            NotifyCommandStates();
            PreviewSelectionChanged?.Invoke();
        }

        private void UpdatePreviewAvailability()
        {
            var resourceItem = _selectedResource;
            var streamItem = _selectedStream;

            if (resourceItem == null)
            {
                CanPlaySelectedStream = false;
                CanPreviewVideo = false;
                AudioDurationSeconds = 0d;
                VideoDurationSeconds = 0d;
                AudioPreviewSummary = "Select a decodable audio stream to preview.";
                VideoPreviewSummary = "Select an external video resource (.mp4, .webm, .mkv, .mov, .ogv, or .usm) to preview.";
                return;
            }

            var resource = resourceItem.Descriptor;
            if (streamItem != null)
            {
                CanPlaySelectedStream = streamItem.CanAudioPreview;
                AudioDurationSeconds = streamItem.DurationSeconds > 0d ? streamItem.DurationSeconds : 0d;

                if ((streamItem.IsEncrypted || streamItem.ProtectionStatus != ExternalProtectionStatus.None) && !streamItem.CanAudioPreview)
                {
                    AudioPreviewSummary = $"Protected stream ({streamItem.ProtectionStatus}): audio preview unavailable.";
                }
                else if (streamItem.CanAudioPreview)
                {
                    AudioPreviewSummary = $"Ready: {streamItem.Name} ({streamItem.Codec}, {streamItem.SampleRateText}, {streamItem.ChannelsText}, {streamItem.DurationText})";
                }
                else if (!string.IsNullOrWhiteSpace(streamItem.UnsupportedReason))
                {
                    AudioPreviewSummary = streamItem.UnsupportedReason;
                }
                else
                {
                    AudioPreviewSummary = $"Audio preview not supported for codec '{streamItem.Codec}'.";
                }
            }
            else
            {
                CanPlaySelectedStream = false;
                AudioDurationSeconds = 0d;
                AudioPreviewSummary = "No streams in selected resource.";
            }

            bool isVideoContainer = IsDirectStandardVideoResource(resource) || IsCriUsmResource(resource);
            if (!isVideoContainer)
            {
                CanPreviewVideo = false;
                VideoDurationSeconds = 0d;
                VideoPreviewSummary = "Video preview is available for external video containers (.mp4, .m4v, .mov, .webm, .mkv, .ogv, .usm).";
                return;
            }

            bool resourceProtected = resource.IsEncrypted || resource.ProtectionStatus != ExternalProtectionStatus.None;
            if (resourceProtected)
            {
                CanPreviewVideo = false;
                VideoDurationSeconds = 0d;
                VideoPreviewSummary = $"Protected video container ({resource.ProtectionStatus}): video preview unavailable.";
                return;
            }

            if (streamItem != null && streamItem.CanVideoPreview)
            {
                CanPreviewVideo = true;
                VideoDurationSeconds = ResolveVideoDurationSeconds(resource, streamItem.Descriptor);
                VideoPreviewSummary = IsCriUsmResource(resource)
                    ? $"Ready to demux USM track '{streamItem.StreamId}' ({streamItem.Codec}, {streamItem.DetailsText}). Press Play or Prepare."
                    : $"Ready: {resourceItem.DisplayName} ({resource.FormatId}, {streamItem.Codec}, {streamItem.DetailsText}). Press Play.";
            }
            else if (IsDirectStandardVideoResource(resource))
            {
                CanPreviewVideo = true;
                VideoDurationSeconds = ResolveVideoDurationSeconds(resource, streamItem?.Descriptor);
                VideoPreviewSummary = $"Ready: {resourceItem.DisplayName} ({resource.FormatId}). Press Play.";
            }
            else if (IsCriUsmResource(resource))
            {
                bool hasDemuxableTrack = resource.Streams.Any(IsDemuxableUsmMediaTrack);
                CanPreviewVideo = hasDemuxableTrack;
                VideoDurationSeconds = ResolveVideoDurationSeconds(resource, streamItem?.Descriptor);
                VideoPreviewSummary = hasDemuxableTrack
                    ? "Select a video/audio USM track (or press Play to demux primary video track)."
                    : "No demuxable video/audio track found in this USM container.";
            }
            else
            {
                CanPreviewVideo = false;
                VideoDurationSeconds = 0d;
                VideoPreviewSummary = "Video preview is available for external video containers (.mp4, .m4v, .mov, .webm, .mkv, .ogv, .usm).";
            }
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
            var source = entries ?? _registry.GetCapabilityAndLicenseMatrix();
            ModuleMatrix.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                ModuleMatrix.Add(new ExternalModuleMatrixItemViewModel(source[i]));
            }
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
                await ShowErrorAsync("External Middleware Export", BuildFailureReportText(summary));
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
                await ShowErrorAsync("Batch Export Completed with Errors", BuildFailureReportText(summary));
            }
        }

        private static string BuildFailureReportText(ExternalBatchExportSummary summary)
        {
            var sb = new StringBuilder();
            sb.AppendLine(summary.SummaryMessage);
            sb.AppendLine($"Output: {summary.OutputDirectory}");
            if (summary.Failures.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Failures:");
                int maxToShow = Math.Min(10, summary.Failures.Count);
                for (int i = 0; i < maxToShow; i++)
                {
                    var f = summary.Failures[i];
                    sb.AppendLine($"- {f.ResourceName}: {f.ErrorMessage}");
                }

                if (summary.Failures.Count > maxToShow)
                {
                    sb.AppendLine($"... and {summary.Failures.Count - maxToShow} more.");
                }
            }

            return sb.ToString().TrimEnd();
        }

        private void TrackTempPreviewFile(string filePath, string tempSubDirectory)
        {
            lock (_tempTrackingGate)
            {
                _trackedTempDirectories.Add(tempSubDirectory);
                _tempFileToDirectory[filePath] = tempSubDirectory;
            }
        }

        private ExternalVideoModule ResolveExternalVideoModule()
        {
            if (_registry.GetModule(ExternalVideoModule.DefaultModuleId) is ExternalVideoModule registered)
            {
                return registered;
            }

            return new ExternalVideoModule();
        }

        private static ExternalStreamDescriptor? ResolveUsmPreviewTrack(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor? selectedStream,
            bool allowEncrypted,
            out string? error)
        {
            error = null;
            if (selectedStream != null)
            {
                if (IsSubtitleTrack(selectedStream))
                {
                    error = $"Selected USM track '{selectedStream.Id}' is a subtitle track; select a video or audio track to preview.";
                    return null;
                }

                if (!allowEncrypted && (selectedStream.IsEncrypted || selectedStream.ProtectionStatus != ExternalProtectionStatus.None))
                {
                    error = $"Selected USM track '{selectedStream.Id}' is protected ({selectedStream.ProtectionStatus}) and cannot be previewed.";
                    return null;
                }

                return selectedStream;
            }

            var videoTrack = resource.Streams.FirstOrDefault(s =>
                (allowEncrypted || (!s.IsEncrypted && s.ProtectionStatus == ExternalProtectionStatus.None))
                && s.Metadata.TryGetValue("trackKind", out var kind)
                && string.Equals(kind, nameof(VideoTrackKind.Video), StringComparison.OrdinalIgnoreCase));
            if (videoTrack != null)
            {
                return videoTrack;
            }

            return allowEncrypted
                ? resource.Streams.FirstOrDefault(s => !IsSubtitleTrack(s))
                : resource.Streams.FirstOrDefault(IsDemuxableUsmMediaTrack);
        }

        private static bool IsDemuxableUsmMediaTrack(ExternalStreamDescriptor stream)
        {
            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                return false;
            }

            return !IsSubtitleTrack(stream);
        }

        private static bool IsSubtitleTrack(ExternalStreamDescriptor stream)
        {
            return stream.Metadata.TryGetValue("trackKind", out var kind)
                && string.Equals(kind, nameof(VideoTrackKind.Subtitle), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDirectStandardVideoResource(ExternalResourceDescriptor resource)
        {
            if (DirectVideoFormatIds.Contains(resource.FormatId))
            {
                return true;
            }

            string ext = ExternalDiscoveryInput.NormalizeExtension(resource.FilePath);
            return DirectVideoExtensions.Contains(ext);
        }

        private static bool IsCriUsmResource(ExternalResourceDescriptor resource)
        {
            if (string.Equals(resource.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string ext = ExternalDiscoveryInput.NormalizeExtension(resource.FilePath);
            return string.Equals(ext, ".usm", StringComparison.OrdinalIgnoreCase);
        }

        private static double ResolveVideoDurationSeconds(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor? stream)
        {
            if (stream != null && stream.DurationSeconds > 0d)
            {
                return stream.DurationSeconds;
            }

            if (resource.Metadata.TryGetValue("durationSeconds", out var durStr)
                && double.TryParse(durStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                && parsed > 0d)
            {
                return parsed;
            }

            double maxStream = 0d;
            for (int i = 0; i < resource.Streams.Count; i++)
            {
                if (resource.Streams[i].DurationSeconds > maxStream)
                {
                    maxStream = resource.Streams[i].DurationSeconds;
                }
            }

            return maxStream;
        }

        private static string DetectAudioPayloadExtension(byte[] data)
        {
            if (data.Length >= 4
                && data[0] == (byte)'O'
                && data[1] == (byte)'g'
                && data[2] == (byte)'g'
                && data[3] == (byte)'S')
            {
                return ".ogg";
            }

            return ".wav";
        }

        private static IReadOnlyList<string> BuildModuleFilterOptions(ExternalMiddlewareRegistry registry)
        {
            var list = new List<string>(BuiltInModuleFilterNames);
            var seen = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);

            foreach (var module in registry.Modules)
            {
                string label = MapModuleIdToFilterName(module.ModuleId, registry);
                if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
                {
                    list.Add(label);
                }
            }

            return list;
        }

        private static string MapModuleIdToFilterName(string moduleId, ExternalMiddlewareRegistry registry)
        {
            if (string.Equals(moduleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterFmod;
            }

            if (string.Equals(moduleId, WwiseAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterWwise;
            }

            if (string.Equals(moduleId, CriwareAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterCriwareAudio;
            }

            if (string.Equals(moduleId, ExternalVideoModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterExternalVideo;
            }

            if (string.Equals(moduleId, AuxiliaryDataModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterAuxiliary;
            }

            var registered = registry.GetModule(moduleId);
            if (registered != null && !string.IsNullOrWhiteSpace(registered.DisplayName))
            {
                return registered.DisplayName;
            }

            return moduleId;
        }

        private static bool MatchesModuleFilter(ExternalResourceItemViewModel item, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)
                || string.Equals(filter, FilterAll, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(item.ModuleDisplayName, filter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.ModuleId, filter, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesKindFilter(ExternalResourceItemViewModel item, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)
                || string.Equals(filter, FilterAll, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(item.KindText, filter, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesSearch(ExternalResourceItemViewModel item, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            if (item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.FormatId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ModuleId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ModuleDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.KindText.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ProtectionBadge.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var streams = item.Descriptor.Streams;
            for (int i = 0; i < streams.Count; i++)
            {
                var s = streams[i];
                if (s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Codec.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var events = item.Descriptor.Events;
            for (int i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(e.Path) && e.Path.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private static string BuildSummaryBadge(ExternalDiscoveryReport report, int shownCount)
        {
            int totalResources = report.Resources.Count;
            int totalStreams = report.Resources.Sum(r => r.Streams.Count);
            if (shownCount != totalResources)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Showing {shownCount} / {totalResources} resources ({totalStreams} streams) | {report.ScannedFileCount} scanned");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{totalResources} resources ({totalStreams} streams) | {report.ScannedFileCount} scanned | {report.Diagnostics.Count} diagnostics");
        }

        private static void TryDeleteDirectoryQuietly(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    internal static class ExternalMiddlewareFormatHelpers
    {
        public static string FormatByteSize(long bytes)
        {
            if (bytes < 0)
            {
                return "0 B";
            }

            if (bytes < 1024)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
            }

            double kb = bytes / 1024.0;
            if (kb < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{kb:0.0} KB");
            }

            double mb = kb / 1024.0;
            if (mb < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{mb:0.00} MB");
            }

            double gb = mb / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{gb:0.00} GB");
        }

        public static string FormatDuration(double seconds)
        {
            if (seconds <= 0d || double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return "-";
            }

            if (seconds < 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{seconds:0.###} s");
            }

            var ts = TimeSpan.FromSeconds(seconds);
            if (ts.TotalHours >= 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}");
            }

            return string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}");
        }

        public static string FormatTimestamp(double seconds)
        {
            if (seconds <= 0d || double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return "00:00.0";
            }

            var ts = TimeSpan.FromSeconds(seconds);
            if (ts.TotalHours >= 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}");
            }

            return string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}");
        }
    }
}
