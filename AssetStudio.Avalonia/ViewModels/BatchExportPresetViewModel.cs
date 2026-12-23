#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.BatchExport;
using AssetStudio.Interchange;
using AssetStudio.Models;
using AssetStudio.UseCases;

namespace AssetStudio.Avalonia.ViewModels
{
    /// <summary>
    /// Pure-MVVM ViewModel for managing versioned batch export presets shared with AssetStudio.CLI,
    /// inspecting USD/USDZ capability assessments, and executing/resuming/cancelling batch exports.
    /// </summary>
    public sealed class BatchExportPresetViewModel : ViewModelBase, IDisposable
    {
        private const int ProgressThrottleMs = 50;

        private readonly string? _presetDirectory;
        private readonly Func<AssetsManager?> _assetsManagerProvider;
        private readonly Func<IBatchDependencyResolver?>? _dependencyResolverProvider;
        private readonly SynchronizationContext? _uiSyncContext;
        private readonly BulkObservableCollection<ExportPresetLibraryEntry> _presets;
        private readonly BulkObservableCollection<string> _validationErrors;
        private readonly object _cancelLock = new();
        private readonly object _progressTimerLock = new();

        private ExportPreset _workingPreset = ExportPreset.CreateDefault();
        private ExportPresetLibraryEntry? _selectedPresetEntry;
        private bool _isLoadingSelection;
        private bool _isBusy;
        private string _inputPath = string.Empty;
        private string _outputDirectory = string.Empty;
        private string _manifestPath = string.Empty;
        private string _optionsFingerprint = string.Empty;
        private string _statusText = "Ready.";
        private string _progressMessage = string.Empty;
        private double _progressPercent;
        private int _processedCount;
        private int _totalCount;
        private BatchExportResult? _lastResult;
        private string _lastSummaryText = string.Empty;
        private UsdCapabilityAssessment? _usdAssessment;
        private string _usdAssessmentSummary = string.Empty;
        private CancellationTokenSource? _activeRunCts;
        private CancellationTokenSource? _usdAssessmentCts;
        private long _activeRunGeneration;
        private long _usdAssessmentGeneration;
        private Timer? _progressFlushTimer;
        private ProgressSnapshot? _pendingProgress;
        private SynchronizationContext? _activeProgressSyncContext;
        private int _progressFlushQueued;
        private long _lastProgressDispatchTicks;
        private int _disposed;

        private sealed class ProgressSnapshot
        {
            public readonly long Generation;
            public readonly int ProcessedCount;
            public readonly int TotalCount;
            public readonly double ProgressPercent;
            public readonly string Message;

            public ProgressSnapshot(long generation, int processedCount, int totalCount, double progressPercent, string message)
            {
                Generation = generation;
                ProcessedCount = processedCount;
                TotalCount = totalCount;
                ProgressPercent = progressPercent;
                Message = message;
            }
        }

        public BatchExportPresetViewModel(
            Func<AssetsManager?>? assetsManagerProvider = null,
            string? presetDirectory = null,
            Func<IBatchDependencyResolver?>? dependencyResolverProvider = null)
        {
            _assetsManagerProvider = assetsManagerProvider ?? (static () => null);
            _presetDirectory = presetDirectory;
            _dependencyResolverProvider = dependencyResolverProvider;
            _uiSyncContext = SynchronizationContext.Current;

            _presets = new BulkObservableCollection<ExportPresetLibraryEntry>();
            _validationErrors = new BulkObservableCollection<string>();
            AvailableModelProfiles = new ReadOnlyCollection<string>(
                BatchExportUseCases.GetBuiltInModelProfiles().Select(static p => p.Name).ToList());
            AvailableModelFormats = new ReadOnlyCollection<ModelExportFormat>(Enum.GetValues<ModelExportFormat>());
            AvailableImageFormats = new ReadOnlyCollection<ImageFormat>(Enum.GetValues<ImageFormat>());
            AvailableLayouts = new ReadOnlyCollection<ExportDirectoryLayout>(Enum.GetValues<ExportDirectoryLayout>());
            AvailableCollisionPolicies = new ReadOnlyCollection<ExportCollisionPolicy>(Enum.GetValues<ExportCollisionPolicy>());
            AvailableOverwritePolicies = new ReadOnlyCollection<ExportOverwritePolicy>(Enum.GetValues<ExportOverwritePolicy>());

            RefreshPresetsCommand = new RelayCommand(RefreshPresets);
            SelectPresetCommand = new RelayCommand<string>(SelectPresetByName, static name => !string.IsNullOrWhiteSpace(name));
            CreateNewPresetCommand = new RelayCommand<string>(CreateNewPreset);
            CloneSelectedPresetCommand = new RelayCommand(CloneSelectedPreset, () => !IsBusy);
            SavePresetCommand = new RelayCommand(SaveCurrentPreset, () => CanSaveCurrentPreset);
            DeleteSelectedPresetCommand = new RelayCommand(DeleteSelectedPreset, () => CanDeleteSelectedPreset);
            ImportPresetCommand = new AsyncRelayCommand(ImportPresetAsync, () => !IsBusy);
            ExportPresetCommand = new AsyncRelayCommand(ExportPresetAsync, () => !IsBusy && IsPresetValid);
            AssessUsdCapabilitiesCommand = new AsyncRelayCommand(AssessUsdCapabilitiesAsync, () => !IsBusy);
            ExecuteBatchExportCommand = new AsyncRelayCommand(
                ct => RunBatchExportInternalAsync(forceResume: false, ct),
                () => CanExecuteBatchExport);
            ResumeBatchExportCommand = new AsyncRelayCommand(
                ct => RunBatchExportInternalAsync(forceResume: true, ct),
                () => CanExecuteBatchExport);
            CancelBatchExportCommand = new RelayCommand(CancelBatchExport, () => IsBusy);

            RefreshPresets();
            if (Presets.Count > 0)
            {
                SelectedPresetEntry = Presets[0];
            }
            else
            {
                LoadWorkingPreset(ExportPreset.CreateDefault());
            }
        }

        public Func<string, Task<string?>>? PickImportPresetFileAsync { get; set; }
        public Func<string, string, Task<string?>>? PickExportPresetFileAsync { get; set; }

        public string PresetLibraryDirectory =>
            BatchExportUseCases.CreatePresetLibrary(_presetDirectory).LibraryDirectory;

        public ObservableCollection<ExportPresetLibraryEntry> Presets => _presets;
        public ObservableCollection<string> ValidationErrors => _validationErrors;
        public IReadOnlyList<string> AvailableModelProfiles { get; }
        public IReadOnlyList<ModelExportFormat> AvailableModelFormats { get; }
        public IReadOnlyList<ImageFormat> AvailableImageFormats { get; }
        public IReadOnlyList<ExportDirectoryLayout> AvailableLayouts { get; }
        public IReadOnlyList<ExportCollisionPolicy> AvailableCollisionPolicies { get; }
        public IReadOnlyList<ExportOverwritePolicy> AvailableOverwritePolicies { get; }

        public RelayCommand RefreshPresetsCommand { get; }
        public RelayCommand<string> SelectPresetCommand { get; }
        public RelayCommand<string> CreateNewPresetCommand { get; }
        public RelayCommand CloneSelectedPresetCommand { get; }
        public RelayCommand SavePresetCommand { get; }
        public RelayCommand DeleteSelectedPresetCommand { get; }
        public AsyncRelayCommand ImportPresetCommand { get; }
        public AsyncRelayCommand ExportPresetCommand { get; }
        public AsyncRelayCommand AssessUsdCapabilitiesCommand { get; }
        public AsyncRelayCommand ExecuteBatchExportCommand { get; }
        public AsyncRelayCommand ResumeBatchExportCommand { get; }
        public RelayCommand CancelBatchExportCommand { get; }

        public ExportPresetLibraryEntry? SelectedPresetEntry
        {
            get => _selectedPresetEntry;
            set
            {
                if (SetProperty(ref _selectedPresetEntry, value))
                {
                    if (value != null)
                    {
                        LoadWorkingPreset(value.Preset.Clone());
                    }

                    OnPropertyChanged(nameof(IsSelectedPresetBuiltIn));
                    OnPropertyChanged(nameof(CanSaveCurrentPreset));
                    OnPropertyChanged(nameof(CanDeleteSelectedPreset));
                    NotifyCommandStates();
                }
            }
        }

        public bool IsSelectedPresetBuiltIn =>
            _selectedPresetEntry?.IsBuiltIn == true || BatchExportUseCases.IsBuiltInPresetName(PresetName);

        public bool IsPresetValid => ValidationErrors.Count == 0;

        public bool CanSaveCurrentPreset =>
            !IsBusy
            && IsPresetValid
            && !string.IsNullOrWhiteSpace(PresetName)
            && !BatchExportUseCases.IsBuiltInPresetName(PresetName);

        public bool CanDeleteSelectedPreset =>
            !IsBusy
            && _selectedPresetEntry != null
            && !_selectedPresetEntry.IsBuiltIn;

        public bool CanExecuteBatchExport =>
            !IsBusy
            && IsPresetValid
            && !string.IsNullOrWhiteSpace(OutputDirectory)
            && _assetsManagerProvider() != null;

        public string PresetName
        {
            get => _workingPreset.Name;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_workingPreset.Name, next, StringComparison.Ordinal))
                {
                    _workingPreset.Name = next;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsSelectedPresetBuiltIn));
                    RefreshDerivedPresetState();
                }
            }
        }

        public string PresetDescription
        {
            get => _workingPreset.Description;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_workingPreset.Description, next, StringComparison.Ordinal))
                {
                    _workingPreset.Description = next;
                    OnPropertyChanged();
                }
            }
        }

        public int SchemaVersion => _workingPreset.SchemaVersion;

        public ImageFormat ImageFormat
        {
            get => _workingPreset.Format.ImageFormat;
            set
            {
                if (_workingPreset.Format.ImageFormat != value)
                {
                    _workingPreset.Format.ImageFormat = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public int WebpQuality
        {
            get => _workingPreset.Format.WebpQuality;
            set
            {
                if (_workingPreset.Format.WebpQuality != value)
                {
                    _workingPreset.Format.WebpQuality = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool WebpLossless
        {
            get => _workingPreset.Format.WebpLossless;
            set
            {
                if (_workingPreset.Format.WebpLossless != value)
                {
                    _workingPreset.Format.WebpLossless = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public ModelExportFormat ModelFormat
        {
            get => _workingPreset.Format.ModelFormat;
            set
            {
                if (_workingPreset.Format.ModelFormat != value)
                {
                    _workingPreset.Format.ModelFormat = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public string? ModelProfileName
        {
            get => _workingPreset.Format.ModelProfileName;
            set
            {
                string? normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                if (!string.Equals(_workingPreset.Format.ModelProfileName, normalized, StringComparison.Ordinal))
                {
                    _workingPreset.Format.ModelProfileName = normalized;
                    if (!string.IsNullOrEmpty(normalized)
                        && ModelExportProfile.TryGetByName(normalized, out var profile)
                        && profile != null)
                    {
                        _workingPreset.Format.ModelFormat = profile.Format;
                        OnPropertyChanged(nameof(ModelFormat));
                    }
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool ValidateModels
        {
            get => _workingPreset.Format.ValidateModels;
            set
            {
                if (_workingPreset.Format.ValidateModels != value)
                {
                    _workingPreset.Format.ValidateModels = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool FailOnModelValidationError
        {
            get => _workingPreset.Execution.FailOnModelValidationError;
            set
            {
                if (_workingPreset.Execution.FailOnModelValidationError != value)
                {
                    _workingPreset.Execution.FailOnModelValidationError = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool ExportSpriteAtlasMetadata
        {
            get => _workingPreset.Format.ExportSpriteAtlasMetadata;
            set
            {
                if (_workingPreset.Format.ExportSpriteAtlasMetadata != value)
                {
                    _workingPreset.Format.ExportSpriteAtlasMetadata = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool ExportSpriteAtlasImages
        {
            get => _workingPreset.Format.ExportSpriteAtlasImages;
            set
            {
                if (_workingPreset.Format.ExportSpriteAtlasImages != value)
                {
                    _workingPreset.Format.ExportSpriteAtlasImages = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool ExportSpriteMetadataJson
        {
            get => HasSpriteFormat(SpriteMetadataFormat.Json);
            set => SetSpriteFormat(SpriteMetadataFormat.Json, value, nameof(ExportSpriteMetadataJson));
        }

        public bool ExportSpriteMetadataCsv
        {
            get => HasSpriteFormat(SpriteMetadataFormat.Csv);
            set => SetSpriteFormat(SpriteMetadataFormat.Csv, value, nameof(ExportSpriteMetadataCsv));
        }

        public bool ExportSpriteMetadataTexturePacker
        {
            get => HasSpriteFormat(SpriteMetadataFormat.TexturePackerJson);
            set => SetSpriteFormat(SpriteMetadataFormat.TexturePackerJson, value, nameof(ExportSpriteMetadataTexturePacker));
        }

        public bool UsdUpAxisZ
        {
            get => _workingPreset.Format.UsdOptions?.UpAxisZ ?? false;
            set
            {
                EnsureUsdOptions().UpAxisZ = value;
                OnPropertyChanged();
                RefreshDerivedPresetState();
            }
        }

        public float UsdMetersPerUnit
        {
            get => _workingPreset.Format.UsdOptions?.MetersPerUnit ?? 1.0f;
            set
            {
                EnsureUsdOptions().MetersPerUnit = value;
                OnPropertyChanged();
                RefreshDerivedPresetState();
            }
        }

        public bool UsdEmbedTextures
        {
            get => _workingPreset.Format.UsdOptions?.EmbedTextures ?? true;
            set
            {
                EnsureUsdOptions().EmbedTextures = value;
                OnPropertyChanged();
                RefreshDerivedPresetState();
            }
        }

        public bool UsdIncludeMaterials
        {
            get => _workingPreset.Format.UsdOptions?.IncludeMaterials ?? true;
            set
            {
                EnsureUsdOptions().IncludeMaterials = value;
                OnPropertyChanged();
                RefreshDerivedPresetState();
            }
        }

        public bool UsdValidateOutput
        {
            get => _workingPreset.Format.UsdOptions?.ValidateOutput ?? true;
            set
            {
                EnsureUsdOptions().ValidateOutput = value;
                OnPropertyChanged();
                RefreshDerivedPresetState();
            }
        }

        public ExportDirectoryLayout DirectoryLayout
        {
            get => _workingPreset.PathLayout.Layout;
            set
            {
                if (_workingPreset.PathLayout.Layout != value)
                {
                    _workingPreset.PathLayout.Layout = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public string? PathTemplate
        {
            get => _workingPreset.PathLayout.Template;
            set
            {
                if (!string.Equals(_workingPreset.PathLayout.Template, value, StringComparison.Ordinal))
                {
                    _workingPreset.PathLayout.Template = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool IncludePathIdInName
        {
            get => _workingPreset.PathLayout.IncludePathIdInName;
            set
            {
                if (_workingPreset.PathLayout.IncludePathIdInName != value)
                {
                    _workingPreset.PathLayout.IncludePathIdInName = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public ExportCollisionPolicy CollisionPolicy
        {
            get => _workingPreset.PathLayout.CollisionPolicy;
            set
            {
                if (_workingPreset.PathLayout.CollisionPolicy != value)
                {
                    _workingPreset.PathLayout.CollisionPolicy = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public ExportOverwritePolicy OverwritePolicy
        {
            get => _workingPreset.Execution.OverwritePolicy;
            set
            {
                if (_workingPreset.Execution.OverwritePolicy != value)
                {
                    _workingPreset.Execution.OverwritePolicy = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool ResumeEnabled
        {
            get => _workingPreset.Execution.ResumeEnabled;
            set
            {
                if (_workingPreset.Execution.ResumeEnabled != value)
                {
                    _workingPreset.Execution.ResumeEnabled = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool VerifyChecksumsOnResume
        {
            get => _workingPreset.Execution.VerifyChecksumsOnResume;
            set
            {
                if (_workingPreset.Execution.VerifyChecksumsOnResume != value)
                {
                    _workingPreset.Execution.VerifyChecksumsOnResume = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool ComputeSourceChecksums
        {
            get => _workingPreset.Execution.ComputeSourceChecksums;
            set
            {
                if (_workingPreset.Execution.ComputeSourceChecksums != value)
                {
                    _workingPreset.Execution.ComputeSourceChecksums = value;
                    OnPropertyChanged();
                }
            }
        }

        public int ManifestCheckpointInterval
        {
            get => _workingPreset.Execution.ManifestCheckpointInterval;
            set
            {
                if (_workingPreset.Execution.ManifestCheckpointInterval != value)
                {
                    _workingPreset.Execution.ManifestCheckpointInterval = value;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public bool DryRun
        {
            get => _workingPreset.Execution.DryRun;
            set
            {
                if (_workingPreset.Execution.DryRun != value)
                {
                    _workingPreset.Execution.DryRun = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool ContinueOnError
        {
            get => _workingPreset.Execution.ContinueOnError;
            set
            {
                if (_workingPreset.Execution.ContinueOnError != value)
                {
                    _workingPreset.Execution.ContinueOnError = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ManifestFileName
        {
            get => _workingPreset.Execution.ManifestFileName;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_workingPreset.Execution.ManifestFileName, next, StringComparison.Ordinal))
                {
                    _workingPreset.Execution.ManifestFileName = next;
                    OnPropertyChanged();
                    RefreshDerivedPresetState();
                }
            }
        }

        public string InputPath
        {
            get => _inputPath;
            set => SetProperty(ref _inputPath, value ?? string.Empty);
        }

        public string OutputDirectory
        {
            get => _outputDirectory;
            set
            {
                if (SetProperty(ref _outputDirectory, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(CanExecuteBatchExport));
                    NotifyCommandStates();
                }
            }
        }

        public string ManifestPath
        {
            get => _manifestPath;
            set => SetProperty(ref _manifestPath, value ?? string.Empty);
        }

        public string OptionsFingerprint
        {
            get => _optionsFingerprint;
            private set => SetProperty(ref _optionsFingerprint, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanSaveCurrentPreset));
                    OnPropertyChanged(nameof(CanDeleteSelectedPreset));
                    OnPropertyChanged(nameof(CanExecuteBatchExport));
                    NotifyCommandStates();
                }
            }
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string ProgressMessage
        {
            get => _progressMessage;
            private set => SetProperty(ref _progressMessage, value);
        }

        public double ProgressPercent
        {
            get => _progressPercent;
            private set => SetProperty(ref _progressPercent, value);
        }

        public int ProcessedCount
        {
            get => _processedCount;
            private set => SetProperty(ref _processedCount, value);
        }

        public int TotalCount
        {
            get => _totalCount;
            private set => SetProperty(ref _totalCount, value);
        }

        public BatchExportResult? LastResult
        {
            get => _lastResult;
            private set => SetProperty(ref _lastResult, value);
        }

        public string LastSummaryText
        {
            get => _lastSummaryText;
            private set => SetProperty(ref _lastSummaryText, value);
        }

        public UsdCapabilityAssessment? UsdAssessment
        {
            get => _usdAssessment;
            private set => SetProperty(ref _usdAssessment, value);
        }

        public string UsdAssessmentSummary
        {
            get => _usdAssessmentSummary;
            private set => SetProperty(ref _usdAssessmentSummary, value);
        }

        public ExportPreset BuildCurrentPresetSnapshot() => _workingPreset.Clone();

        public void SetIncludeTypes(IEnumerable<ClassIDType>? types)
        {
            _workingPreset.Filter.IncludeTypes.Clear();
            if (types != null)
            {
                foreach (var t in types.Distinct())
                {
                    _workingPreset.Filter.IncludeTypes.Add(t);
                }
            }
            RefreshDerivedPresetState();
        }

        public void RefreshPresets()
        {
            string? previouslySelectedName = _selectedPresetEntry?.Name;
            var entries = BatchExportUseCases.ListPresets(_presetDirectory);

            _presets.ReplaceAll(entries);

            if (!string.IsNullOrEmpty(previouslySelectedName))
            {
                var match = Presets.FirstOrDefault(p =>
                    string.Equals(p.Name, previouslySelectedName, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    _selectedPresetEntry = match;
                    OnPropertyChanged(nameof(SelectedPresetEntry));
                }
            }

            StatusText = $"Loaded {Presets.Count} preset(s) from shared library.";
            NotifyCommandStates();
        }

        public void SelectPresetByName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var match = Presets.FirstOrDefault(p =>
                string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                SelectedPresetEntry = match;
                StatusText = $"Selected preset '{match.Name}'.";
            }
        }

        public void CreateNewPreset(string? name = null)
        {
            var fresh = ExportPreset.CreateDefault();
            fresh.Name = string.IsNullOrWhiteSpace(name) ? GenerateUniqueCustomName("custom-preset") : name.Trim();
            fresh.Description = "Custom batch export preset.";
            _selectedPresetEntry = null;
            OnPropertyChanged(nameof(SelectedPresetEntry));
            LoadWorkingPreset(fresh);
            StatusText = $"Created draft preset '{fresh.Name}'.";
        }

        public void CloneSelectedPreset()
        {
            var cloned = _workingPreset.Clone();
            cloned.Name = GenerateUniqueCustomName($"{_workingPreset.Name}-copy");
            _selectedPresetEntry = null;
            OnPropertyChanged(nameof(SelectedPresetEntry));
            LoadWorkingPreset(cloned);
            StatusText = $"Cloned preset as '{cloned.Name}'.";
        }

        public void SaveCurrentPreset()
        {
            if (!CanSaveCurrentPreset)
            {
                return;
            }

            try
            {
                string savedPath = BatchExportUseCases.SaveUserPreset(_workingPreset, _presetDirectory, overwrite: true);
                string savedName = _workingPreset.Name.Trim();
                RefreshPresets();
                SelectPresetByName(savedName);
                StatusText = $"Saved preset '{savedName}' to '{Path.GetFileName(savedPath)}'.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to save preset: {ex.Message}";
            }
        }

        public void DeleteSelectedPreset()
        {
            if (!CanDeleteSelectedPreset || _selectedPresetEntry == null)
            {
                return;
            }

            string name = _selectedPresetEntry.Name;
            try
            {
                bool deleted = BatchExportUseCases.DeleteUserPreset(name, _presetDirectory);
                RefreshPresets();
                if (Presets.Count > 0)
                {
                    SelectedPresetEntry = Presets[0];
                }
                StatusText = deleted ? $"Deleted preset '{name}'." : $"Preset '{name}' was not found.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to delete preset '{name}': {ex.Message}";
            }
        }

        public async Task ImportPresetAsync()
        {
            if (PickImportPresetFileAsync == null)
            {
                StatusText = "No file picker configured for preset import.";
                return;
            }

            string? path = await PickImportPresetFileAsync("Import Batch Export Preset JSON");
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            ImportPresetFromPath(path, saveToLibrary: true);
        }

        public void ImportPresetFromPath(string filePath, bool saveToLibrary = true, string? overrideName = null)
        {
            try
            {
                var imported = BatchExportUseCases.ImportPresetFromFile(filePath, _presetDirectory, overrideName, saveToLibrary);
                if (saveToLibrary)
                {
                    RefreshPresets();
                    SelectPresetByName(imported.Name);
                }
                else
                {
                    LoadWorkingPreset(imported);
                }

                string migrationNote = imported.MigratedFromSchemaVersion.HasValue
                    ? $" (migrated from schema v{imported.MigratedFromSchemaVersion.Value} to v{imported.SchemaVersion})"
                    : string.Empty;
                StatusText = $"Imported preset '{imported.Name}'{migrationNote}.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to import preset: {ex.Message}";
            }
        }

        public async Task ExportPresetAsync()
        {
            if (PickExportPresetFileAsync == null)
            {
                StatusText = "No file picker configured for preset export.";
                return;
            }

            string suggested = ExportPresetLibrary.SanitizePresetFileSlug(PresetName) + ".json";
            string? destPath = await PickExportPresetFileAsync("Export Batch Export Preset JSON", suggested);
            if (string.IsNullOrWhiteSpace(destPath))
            {
                return;
            }

            ExportPresetToPath(destPath);
        }

        public void ExportPresetToPath(string destinationPath)
        {
            try
            {
                string fullPath = BatchExportUseCases.ExportPresetToFile(_workingPreset, destinationPath);
                StatusText = $"Exported preset '{_workingPreset.Name}' to '{Path.GetFileName(fullPath)}'.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to export preset: {ex.Message}";
            }
        }

        public async Task AssessUsdCapabilitiesAsync()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            string targetFormat = ModelFormat == ModelExportFormat.Usda ? "USDA" : "USDZ";
            var manager = _assetsManagerProvider();
            var generation = Interlocked.Increment(ref _usdAssessmentGeneration);

            CancellationTokenSource? previous;
            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            lock (_cancelLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    cts.Dispose();
                    return;
                }

                previous = _usdAssessmentCts;
                _usdAssessmentCts = cts;
            }

            CancelAndDisposeQuietly(previous);

            try
            {
                var assessment = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return manager != null
                        ? BatchExportUseCases.AssessUsdCapabilities(manager, targetFormat)
                        : BatchExportUseCases.GetUsdBaselineCapabilities(targetFormat);
                }, ct);

                if (Volatile.Read(ref _disposed) != 0
                    || ct.IsCancellationRequested
                    || generation != Volatile.Read(ref _usdAssessmentGeneration))
                {
                    return;
                }

                UsdAssessment = assessment;
                UsdAssessmentSummary = assessment.Summary;
                StatusText = assessment.Summary;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                var shouldDispose = false;
                lock (_cancelLock)
                {
                    if (ReferenceEquals(_usdAssessmentCts, cts))
                    {
                        _usdAssessmentCts = null;
                        shouldDispose = true;
                    }
                }

                if (shouldDispose)
                {
                    cts.Dispose();
                }
            }
        }

        public void CancelBatchExport()
        {
            lock (_cancelLock)
            {
                try
                {
                    _activeRunCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            StatusText = "Cancelling batch export...";
        }

        public void NotifyAssetsChanged()
        {
            OnPropertyChanged(nameof(CanExecuteBatchExport));
            NotifyCommandStates();
        }

        private async Task RunBatchExportInternalAsync(bool forceResume, CancellationToken externalToken)
        {
            var manager = _assetsManagerProvider();
            if (manager == null)
            {
                StatusText = "No assets loaded to export.";
                return;
            }

            if (string.IsNullOrWhiteSpace(OutputDirectory))
            {
                StatusText = "Output directory is required.";
                return;
            }

            var presetSnapshot = _workingPreset.Clone();
            if (forceResume)
            {
                presetSnapshot.Execution.ResumeEnabled = true;
                if (presetSnapshot.Execution.OverwritePolicy == ExportOverwritePolicy.OverwriteAll)
                {
                    presetSnapshot.Execution.OverwritePolicy = ExportOverwritePolicy.SkipValidResume;
                }
            }

            var errors = BatchExportUseCases.ValidatePreset(presetSnapshot);
            if (errors.Count > 0)
            {
                StatusText = "Preset is invalid: " + string.Join("; ", errors);
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            lock (_cancelLock)
            {
                _activeRunCts = linkedCts;
            }

            var runGeneration = Interlocked.Increment(ref _activeRunGeneration);
            var syncContext = SynchronizationContext.Current ?? _uiSyncContext;
            Volatile.Write(ref _activeProgressSyncContext, syncContext);
            Interlocked.Exchange(ref _pendingProgress, null);
            Interlocked.Exchange(ref _progressFlushQueued, 0);
            Interlocked.Exchange(ref _lastProgressDispatchTicks, Environment.TickCount64 - ProgressThrottleMs - 1);

            IsBusy = true;
            ProcessedCount = 0;
            TotalCount = 0;
            ProgressPercent = 0;
            ProgressMessage = forceResume ? "Resuming batch export..." : "Starting batch export...";
            StatusText = ProgressMessage;

            try
            {
                var request = new BatchExportRequest
                {
                    InputPath = InputPath,
                    OutputDirectory = OutputDirectory,
                    ManifestPath = string.IsNullOrWhiteSpace(ManifestPath) ? null : ManifestPath,
                    DependencyResolver = _dependencyResolverProvider?.Invoke(),
                    CancellationToken = linkedCts.Token,
                    ProgressCallback = progress =>
                    {
                        var percent = progress.TotalCount > 0
                            ? Math.Clamp((double)progress.ProcessedCount * 100.0 / progress.TotalCount, 0.0, 100.0)
                            : 0.0;
                        var message = $"{progress.ProcessedCount}/{progress.TotalCount} [{progress.CurrentAssetType}] {progress.CurrentAssetName}";
                        var isFinal = progress.TotalCount > 0 && progress.ProcessedCount >= progress.TotalCount;
                        EnqueueProgressSnapshot(new ProgressSnapshot(runGeneration, progress.ProcessedCount, progress.TotalCount, percent, message), isFinal);
                    }
                };

                var result = await BatchExportUseCases.ExecuteBatchExportAsync(manager, presetSnapshot, request);
                FlushPendingProgressOnUi(runGeneration);
                LastResult = result;

                var s = result.Manifest.Summary;
                LastSummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{result.OutcomeStatus}: {s.ExportedCount} exported, {s.ResumedSkippedCount} resumed-skipped, {s.SkippedCount} skipped, {s.FailedCount} failed ({result.ElapsedMs} ms)");
                StatusText = LastSummaryText;
                if (s.TotalMatched > 0 && !result.WasCancelled)
                {
                    ProgressPercent = 100.0;
                }
            }
            catch (OperationCanceledException)
            {
                StatusText = "Batch export cancelled.";
            }
            catch (Exception ex)
            {
                StatusText = $"Batch export failed: {ex.Message}";
            }
            finally
            {
                FlushPendingProgressOnUi(runGeneration);
                lock (_cancelLock)
                {
                    if (ReferenceEquals(_activeRunCts, linkedCts))
                    {
                        _activeRunCts = null;
                    }
                }
                IsBusy = false;
            }
        }

        private void EnqueueProgressSnapshot(ProgressSnapshot snapshot, bool isFinal)
        {
            if (Volatile.Read(ref _disposed) != 0 || snapshot.Generation != Volatile.Read(ref _activeRunGeneration))
            {
                return;
            }

            Interlocked.Exchange(ref _pendingProgress, snapshot);
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastProgressDispatchTicks);
            var elapsed = now - prev;

            if (isFinal || elapsed >= ProgressThrottleMs)
            {
                if (Interlocked.CompareExchange(ref _progressFlushQueued, 1, 0) == 0)
                {
                    Interlocked.Exchange(ref _lastProgressDispatchTicks, now);
                    DispatchProgressFlush(snapshot.Generation);
                }

                return;
            }

            var remainingMs = Math.Max(1, ProgressThrottleMs - (int)Math.Max(0, elapsed));
            lock (_progressTimerLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (_progressFlushTimer == null)
                {
                    _progressFlushTimer = new Timer(OnProgressTimerElapsed, null, remainingMs, Timeout.Infinite);
                }
                else
                {
                    _progressFlushTimer.Change(remainingMs, Timeout.Infinite);
                }
            }
        }

        private void OnProgressTimerElapsed(object? state)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var snapshot = Volatile.Read(ref _pendingProgress);
            if (snapshot == null)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _progressFlushQueued, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _lastProgressDispatchTicks, Environment.TickCount64);
                DispatchProgressFlush(snapshot.Generation);
            }
        }

        private void DispatchProgressFlush(long expectedGeneration)
        {
            var syncContext = Volatile.Read(ref _activeProgressSyncContext);
            if (syncContext != null)
            {
                syncContext.Post(_ =>
                {
                    Interlocked.Exchange(ref _progressFlushQueued, 0);
                    FlushPendingProgressOnUi(expectedGeneration);
                }, null);
                return;
            }

            Interlocked.Exchange(ref _progressFlushQueued, 0);
            FlushPendingProgressOnUi(expectedGeneration);
        }

        private void FlushPendingProgressOnUi(long expectedGeneration)
        {
            if (Volatile.Read(ref _disposed) != 0 || expectedGeneration != Volatile.Read(ref _activeRunGeneration))
            {
                return;
            }

            var snapshot = Interlocked.Exchange(ref _pendingProgress, null);
            if (snapshot == null || snapshot.Generation != expectedGeneration)
            {
                return;
            }

            ProcessedCount = snapshot.ProcessedCount;
            TotalCount = snapshot.TotalCount;
            ProgressPercent = snapshot.ProgressPercent;
            ProgressMessage = snapshot.Message;
        }

        private void LoadWorkingPreset(ExportPreset preset)
        {
            _isLoadingSelection = true;
            try
            {
                _workingPreset = preset.Clone();
                OnPropertyChanged(nameof(PresetName));
                OnPropertyChanged(nameof(PresetDescription));
                OnPropertyChanged(nameof(SchemaVersion));
                OnPropertyChanged(nameof(ImageFormat));
                OnPropertyChanged(nameof(WebpQuality));
                OnPropertyChanged(nameof(WebpLossless));
                OnPropertyChanged(nameof(ModelFormat));
                OnPropertyChanged(nameof(ModelProfileName));
                OnPropertyChanged(nameof(ValidateModels));
                OnPropertyChanged(nameof(FailOnModelValidationError));
                OnPropertyChanged(nameof(ExportSpriteAtlasMetadata));
                OnPropertyChanged(nameof(ExportSpriteAtlasImages));
                OnPropertyChanged(nameof(ExportSpriteMetadataJson));
                OnPropertyChanged(nameof(ExportSpriteMetadataCsv));
                OnPropertyChanged(nameof(ExportSpriteMetadataTexturePacker));
                OnPropertyChanged(nameof(UsdUpAxisZ));
                OnPropertyChanged(nameof(UsdMetersPerUnit));
                OnPropertyChanged(nameof(UsdEmbedTextures));
                OnPropertyChanged(nameof(UsdIncludeMaterials));
                OnPropertyChanged(nameof(UsdValidateOutput));
                OnPropertyChanged(nameof(DirectoryLayout));
                OnPropertyChanged(nameof(PathTemplate));
                OnPropertyChanged(nameof(IncludePathIdInName));
                OnPropertyChanged(nameof(CollisionPolicy));
                OnPropertyChanged(nameof(OverwritePolicy));
                OnPropertyChanged(nameof(ResumeEnabled));
                OnPropertyChanged(nameof(VerifyChecksumsOnResume));
                OnPropertyChanged(nameof(ComputeSourceChecksums));
                OnPropertyChanged(nameof(ManifestCheckpointInterval));
                OnPropertyChanged(nameof(DryRun));
                OnPropertyChanged(nameof(ContinueOnError));
                OnPropertyChanged(nameof(ManifestFileName));
            }
            finally
            {
                _isLoadingSelection = false;
            }

            RefreshDerivedPresetState();
        }

        private void RefreshDerivedPresetState()
        {
            if (_isLoadingSelection)
            {
                return;
            }

            var errs = BatchExportUseCases.ValidatePreset(_workingPreset);
            if (!AreStringListsEqual(_validationErrors, errs))
            {
                _validationErrors.ReplaceAll(errs);
            }

            OptionsFingerprint = BatchExportUseCases.ComputeOptionsFingerprint(_workingPreset);
            OnPropertyChanged(nameof(IsPresetValid));
            OnPropertyChanged(nameof(CanSaveCurrentPreset));
            OnPropertyChanged(nameof(CanDeleteSelectedPreset));
            OnPropertyChanged(nameof(CanExecuteBatchExport));
            NotifyCommandStates();
        }

        private bool HasSpriteFormat(SpriteMetadataFormat fmt) =>
            _workingPreset.Format.SpriteMetadataFormats != null
            && _workingPreset.Format.SpriteMetadataFormats.Contains(fmt);

        private void SetSpriteFormat(SpriteMetadataFormat fmt, bool enabled, string propertyName)
        {
            _workingPreset.Format.SpriteMetadataFormats ??= new List<SpriteMetadataFormat>();
            bool exists = _workingPreset.Format.SpriteMetadataFormats.Contains(fmt);
            if (enabled && !exists)
            {
                _workingPreset.Format.SpriteMetadataFormats.Add(fmt);
                OnPropertyChanged(propertyName);
                RefreshDerivedPresetState();
            }
            else if (!enabled && exists)
            {
                _workingPreset.Format.SpriteMetadataFormats.Remove(fmt);
                OnPropertyChanged(propertyName);
                RefreshDerivedPresetState();
            }
        }

        private UsdExportPresetOptions EnsureUsdOptions()
        {
            _workingPreset.Format.UsdOptions ??= new UsdExportPresetOptions();
            return _workingPreset.Format.UsdOptions;
        }

        private string GenerateUniqueCustomName(string baseName)
        {
            var existing = new HashSet<string>(Presets.Select(static p => p.Name), StringComparer.OrdinalIgnoreCase);
            if (!existing.Contains(baseName) && !BatchExportUseCases.IsBuiltInPresetName(baseName))
            {
                return baseName;
            }

            for (int suffix = 2; suffix < 10_000; suffix++)
            {
                string candidate = $"{baseName}-{suffix.ToString(CultureInfo.InvariantCulture)}";
                if (!existing.Contains(candidate) && !BatchExportUseCases.IsBuiltInPresetName(candidate))
                {
                    return candidate;
                }
            }

            return $"{baseName}-{Guid.NewGuid():N}";
        }

        private void NotifyCommandStates()
        {
            CloneSelectedPresetCommand.NotifyCanExecuteChanged();
            SavePresetCommand.NotifyCanExecuteChanged();
            DeleteSelectedPresetCommand.NotifyCanExecuteChanged();
            ImportPresetCommand.NotifyCanExecuteChanged();
            ExportPresetCommand.NotifyCanExecuteChanged();
            AssessUsdCapabilitiesCommand.NotifyCanExecuteChanged();
            ExecuteBatchExportCommand.NotifyCanExecuteChanged();
            ResumeBatchExportCommand.NotifyCanExecuteChanged();
            CancelBatchExportCommand.NotifyCanExecuteChanged();
        }

        private static bool AreStringListsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
        {
            if (left.Count != right.Count)
            {
                return false;
            }

            for (int i = 0; i < left.Count; i++)
            {
                if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static void CancelAndDisposeQuietly(CancellationTokenSource? cts)
        {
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

            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CancellationTokenSource? assessmentCts;
            lock (_cancelLock)
            {
                assessmentCts = _usdAssessmentCts;
                _usdAssessmentCts = null;
            }

            CancelAndDisposeQuietly(assessmentCts);
            CancelBatchExport();

            lock (_progressTimerLock)
            {
                _progressFlushTimer?.Dispose();
                _progressFlushTimer = null;
            }

            Interlocked.Exchange(ref _pendingProgress, null);
            Volatile.Write(ref _activeProgressSyncContext, null);
        }
    }
}
