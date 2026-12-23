using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Decryption;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum DecryptionDialogAction
    {
        Close = 0,
        ContinueWithoutKey = 1,
        ApplyAndReanalyze = 2
    }

    public sealed record DecryptionKeyDialogResult(
        DecryptionDialogAction Action,
        bool ProfilesModified);

    public sealed record DecryptionDialogContext(
        bool IsInitialLoadPrompt,
        string? ProjectRoot,
        int ReadableAssetFileCount,
        int EncryptedFileCount,
        double CoveragePercent,
        IReadOnlyList<StreamEncryptionBarrier> DetectedBarriers,
        IReadOnlyList<DecryptionHintEntry>? CatalogHints = null,
        string? KnownGameExecutablePath = null,
        Action<string>? OnGameExecutableSelected = null);

    public sealed class DecryptionBarrierSampleItem
    {
        public DecryptionBarrierSampleItem(StreamEncryptionBarrier barrier)
        {
            FileName = Path.GetFileName(barrier.FilePath);
            ProviderId = barrier.ProviderId;
            HeaderPrefixHex = barrier.HeaderPrefixHex;
            Reason = barrier.Reason;
        }

        public string FileName { get; }
        public string ProviderId { get; }
        public string HeaderPrefixHex { get; }
        public string Reason { get; }
        public string DisplayLine => string.IsNullOrWhiteSpace(HeaderPrefixHex)
            ? $"{FileName} ({ProviderId})"
            : $"{FileName} ({ProviderId}) — {HeaderPrefixHex}";
    }

    public sealed class DetectedAlgorithmCandidateItem : ViewModelBase
    {
        private bool _isSelected;
        private bool _isChecked = true;

        public DetectedAlgorithmCandidateItem(
            string schemeId,
            int algorithmIndex,
            string displayName,
            double confidence,
            int matchedFileCount,
            string filePattern,
            string evidenceSummary,
            long suggestedSkipBytes,
            long suggestedRangeStart,
            long suggestedRangeLength,
            int suggestedPaddingIndex,
            int suggestedIvModeIndex,
            bool suggestedIvFromPrefix,
            string? suggestedCatalogPath,
            Action<DetectedAlgorithmCandidateItem> onSelect)
        {
            SchemeId = schemeId;
            AlgorithmIndex = algorithmIndex;
            DisplayName = displayName;
            Confidence = confidence;
            MatchedFileCount = matchedFileCount;
            FilePattern = filePattern;
            EvidenceSummary = evidenceSummary;
            SuggestedSkipBytes = suggestedSkipBytes;
            SuggestedRangeStart = suggestedRangeStart;
            SuggestedRangeLength = suggestedRangeLength;
            SuggestedPaddingIndex = suggestedPaddingIndex;
            SuggestedIvModeIndex = suggestedIvModeIndex;
            SuggestedIvFromPrefix = suggestedIvFromPrefix;
            SuggestedCatalogPath = suggestedCatalogPath;
            SelectCommand = new RelayCommand(() => onSelect(this));
        }

        public string SchemeId { get; }
        public int AlgorithmIndex { get; }
        public string DisplayName { get; }
        public double Confidence { get; }
        public string ConfidencePercentText => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(Confidence * 100.0):0}%");
        public int MatchedFileCount { get; }
        public string FilePattern { get; }
        public string EvidenceSummary { get; }
        public long SuggestedSkipBytes { get; }
        public long SuggestedRangeStart { get; }
        public long SuggestedRangeLength { get; }
        public int SuggestedPaddingIndex { get; }
        public int SuggestedIvModeIndex { get; }
        public bool SuggestedIvFromPrefix { get; }
        public string? SuggestedCatalogPath { get; }
        public bool IsDetected => true;

        public bool IsChecked
        {
            get => _isChecked;
            set => SetProperty(ref _isChecked, value);
        }

        public bool IsSelected
        {
            get => _isSelected;
            internal set
            {
                if (SetProperty(ref _isSelected, value))
                {
                    OnPropertyChanged(nameof(ChipLabel));
                }
            }
        }

        public string ChipLabel
        {
            get
            {
                var marker = IsSelected ? "\u25CF " : string.Empty;
                var scope = !string.IsNullOrWhiteSpace(FilePattern) ? $" \u00B7 {FilePattern}" : string.Empty;
                var skip = SuggestedSkipBytes > 0 ? $" \u00B7 +{SuggestedSkipBytes}B" : string.Empty;
                var range = SuggestedRangeLength > 0 ? $" \u00B7 0x{SuggestedRangeLength:X}B" : string.Empty;
                return $"{marker}{DisplayName} ({ConfidencePercentText}){scope}{skip}{range}";
            }
        }

        public RelayCommand SelectCommand { get; }
    }

    public sealed class VariantAdapterOptionViewModel
    {
        public VariantAdapterOptionViewModel(string? adapterId, string displayLabel, string detailText)
        {
            AdapterId = adapterId;
            DisplayLabel = displayLabel;
            DetailText = detailText;
        }

        public string? AdapterId { get; }
        public string DisplayLabel { get; }
        public string DetailText { get; }
        public override string ToString() => DisplayLabel;
    }

    public sealed class DecryptionProfileListItemViewModel : ViewModelBase
    {
        public DecryptionProfileListItemViewModel(DecryptionProfile profile)
        {
            Profile = profile.Clone();
        }

        public DecryptionProfile Profile { get; }
        public string Id => Profile.Id;
        public string AlgorithmLabel => string.IsNullOrWhiteSpace(Profile.Algorithm)
            ? (!string.IsNullOrWhiteSpace(Profile.CatalogPath) || !string.IsNullOrWhiteSpace(Profile.Block512Token)
                ? "block512"
                : (!string.IsNullOrWhiteSpace(Profile.XorKeyHex) ? "xor" : "none"))
            : Profile.Algorithm!;
        public string PatternLabel => string.IsNullOrWhiteSpace(Profile.FileNamePattern)
            ? (string.IsNullOrWhiteSpace(Profile.PathPattern) ? "*" : Profile.PathPattern!)
            : Profile.FileNamePattern!;
        public string SummaryText
        {
            get
            {
                var status = Profile.Enabled ? string.Empty : " [disabled]";
                var range = Profile.RangeLength > 0 ? $", range {Profile.RangeStart}..{Profile.RangeStart + Profile.RangeLength}" : string.Empty;
                var skip = Profile.SkipBytes > 0 ? $", skip {Profile.SkipBytes}B" : string.Empty;
                return $"{AlgorithmLabel.ToUpperInvariant()} | {PatternLabel}{skip}{range}{status}";
            }
        }
    }

    public sealed class DecryptionKeyDialogViewModel : ViewModelBase
    {
        private readonly DecryptionDialogContext _context;
        private readonly IDialogService? _dialogService;
        private readonly string? _userProfilesDirectoryOverride;
        private readonly DecryptionKeyWorkflowService _workflowService;
        private readonly BulkObservableCollection<DecryptionProfileListItemViewModel> _profiles = new();
        private readonly BulkObservableCollection<DecryptionBarrierSampleItem> _barrierSamples = new();
        private readonly BulkObservableCollection<DetectedAlgorithmCandidateItem> _detectedAlgorithms = new();
        private readonly BulkObservableCollection<VariantAdapterOptionViewModel> _variantAdapterOptions = new();
        private bool _profilesModified;
        private bool _isBusy;

        private DecryptionProfileListItemViewModel? _selectedProfile;
        private string _profileId = string.Empty;
        private int _selectedAlgorithmIndex;
        private string _keyInput = string.Empty;
        private int _selectedKeyFormatIndex;
        private string _ivInput = string.Empty;
        private int _selectedIvModeIndex;
        private int _selectedPaddingIndex;
        private string _fileNamePattern = "*.bundle;*.enc";
        private string _pathPattern = string.Empty;
        private bool _validateUnityHeader = true;
        private string _skipBytesText = "0";
        private string _rangeStartText = "0";
        private string _rangeLengthText = "-1";
        private string _magicHex = string.Empty;
        private string _magicOffsetText = "0";
        private int _selectedKdfIndex;
        private string _saltInput = string.Empty;
        private int _selectedSaltFormatIndex;
        private string _kdfIterationsText = "1000";
        private int _selectedDerivedKeyLengthIndex;
        private string _counterStartText = "0";
        private bool _counterLittleEndian;
        private string _block512CatalogPath = string.Empty;
        private string _block512Token = string.Empty;
        private bool _isAdvancedOptionsExpanded;
        private string _validationError = string.Empty;
        private string _statusMessage = string.Empty;
        private string _pluginsSummaryText = string.Empty;
        private VariantAdapterOptionViewModel? _selectedVariantAdapter;
        private string _variantAdaptersSummaryText = string.Empty;
        private bool _isRefreshingVariantAdapters;
        private readonly List<string> _captureCandidateFiles = new();
        private string? _captureSourceFile;
        private string? _selectedExecutablePath;
        private GameCaptureTarget? _captureTarget;
        private bool _isCapturing;
        private string _captureStatusText = string.Empty;
        private string _captureAntiCheatText = string.Empty;
        private double _captureProgressPercent;

        public DecryptionKeyDialogViewModel(
            DecryptionDialogContext context,
            IDialogService? dialogService = null,
            string? userProfilesDirectoryOverride = null)
            : this(context, dialogService, userProfilesDirectoryOverride, workflowService: null)
        {
        }

        internal DecryptionKeyDialogViewModel(
            DecryptionDialogContext context,
            IDialogService? dialogService,
            string? userProfilesDirectoryOverride,
            DecryptionKeyWorkflowService? workflowService)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _dialogService = dialogService;
            _userProfilesDirectoryOverride = userProfilesDirectoryOverride;
            _workflowService = workflowService ?? new DecryptionKeyWorkflowService();

            AlgorithmOptions = DecryptionKeyWorkflowService.DefaultAlgorithmOptions;
            KeyFormatOptions = DecryptionKeyWorkflowService.DefaultKeyFormatOptions;
            IvModeOptions = DecryptionKeyWorkflowService.DefaultIvModeOptions;
            PaddingOptions = DecryptionKeyWorkflowService.DefaultPaddingOptions;
            KdfOptions = DecryptionKeyWorkflowService.DefaultKdfOptions;
            SaltFormatOptions = DecryptionKeyWorkflowService.DefaultSaltFormatOptions;
            DerivedKeyLengthOptions = DecryptionKeyWorkflowService.DefaultDerivedKeyLengthOptions;

            var defaultPattern = _workflowService.DeriveDefaultFilePattern(_context.DetectedBarriers);
            if (!string.IsNullOrWhiteSpace(defaultPattern))
            {
                _fileNamePattern = defaultPattern;
            }

            if (_context.DetectedBarriers != null && _context.DetectedBarriers.Count > 0)
            {
                var samples = _context.DetectedBarriers.Take(6).Select(static b => new DecryptionBarrierSampleItem(b)).ToArray();
                _barrierSamples.ReplaceAll(samples);
            }

            _captureCandidateFiles.AddRange(_workflowService.CollectInitialCaptureCandidates(
                _context.DetectedBarriers,
                _context.EncryptedFileCount,
                _context.ProjectRoot));
            (_captureTarget, _selectedExecutablePath) = _workflowService.ResolveInitialCaptureTarget(
                _context.KnownGameExecutablePath,
                _context.ProjectRoot,
                _captureCandidateFiles,
                ref _captureSourceFile);

            NewProfileCommand = new RelayCommand(ResetEditorForm);
            LoadSelectedProfileCommand = new RelayCommand(LoadSelectedProfileIntoEditor, () => SelectedProfile != null);
            SaveProfileCommand = new RelayCommand(ExecuteSaveProfile);
            TestKeyCommand = new RelayCommand(ExecuteTestKey, () => !IsBusy);
            BrowseBlock512CatalogCommand = new AsyncRelayCommand(ExecuteBrowseBlock512CatalogAsync);
            DeleteSelectedProfileCommand = new RelayCommand(ExecuteDeleteSelectedProfile, () => SelectedProfile != null);
            ImportJsonCommand = new AsyncRelayCommand(ExecuteImportJsonAsync);
            OpenProfilesFolderCommand = new AsyncRelayCommand(ExecuteOpenProfilesFolderAsync);
            OpenPluginsFolderCommand = new AsyncRelayCommand(ExecuteOpenPluginsFolderAsync);
            ReloadPluginsCommand = new RelayCommand(ExecuteReloadPlugins);
            ApplyAndReanalyzeCommand = new RelayCommand(ExecuteApplyAndReanalyze, () => !IsCapturing);
            SecondaryCloseCommand = new RelayCommand(ExecuteSecondaryClose, () => !IsCapturing);
            CaptureFromGameCommand = new AsyncRelayCommand(ExecuteCaptureFromGameAsync, () => _workflowService.IsGameKeyCaptureSupported && !IsCapturing && _captureTarget != null, onException: ex => ValidationError = ex.Message);
            CancelCaptureCommand = new RelayCommand(() => CaptureFromGameCommand.Cancel(), () => IsCapturing);
            ChooseCaptureExecutableCommand = new AsyncRelayCommand(ExecuteChooseCaptureExecutableAsync, () => _workflowService.IsGameKeyCaptureSupported && !IsCapturing && (_captureSourceFile != null || _context.EncryptedFileCount > 0), onException: ex => ValidationError = ex.Message);

            PopulateDetectedAlgorithmCandidates(defaultPattern);
            if (DetectedAlgorithms.Count > 0)
            {
                ApplyDetectedCandidate(DetectedAlgorithms[0], preserveUserInputs: false);
            }

            RefreshProfilesAndPluginsList();
            TryHighlightMatchingExistingProfile();
        }

        public event Action<DecryptionKeyDialogResult>? RequestClose;

        public IReadOnlyList<string> AlgorithmOptions { get; }
        public IReadOnlyList<string> KeyFormatOptions { get; }
        public IReadOnlyList<string> IvModeOptions { get; }
        public IReadOnlyList<string> PaddingOptions { get; }
        public IReadOnlyList<string> KdfOptions { get; }
        public IReadOnlyList<string> SaltFormatOptions { get; }
        public IReadOnlyList<string> DerivedKeyLengthOptions { get; }

        public ObservableCollection<DecryptionProfileListItemViewModel> Profiles => _profiles;
        public ObservableCollection<DecryptionBarrierSampleItem> BarrierSamples => _barrierSamples;
        public ObservableCollection<DetectedAlgorithmCandidateItem> DetectedAlgorithms => _detectedAlgorithms;
        public ObservableCollection<VariantAdapterOptionViewModel> VariantAdapterOptions => _variantAdapterOptions;

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    TestKeyCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsInitialLoadPrompt => _context.IsInitialLoadPrompt;
        public bool HasEncryptedFiles => _context.EncryptedFileCount > 0;
        public bool HasBarrierSamples => BarrierSamples.Count > 0;
        public bool HasDetectedAlgorithms => DetectedAlgorithms.Count > 0;
        public bool HasMultipleDetectedAlgorithms => DetectedAlgorithms.Count > 1;
        public bool HasProfiles => Profiles.Count > 0;
        public bool HasRegisteredVariantAdapters => VariantAdapterOptions.Count > 1;

        public bool IsSelectedAlgorithmAutoDetected =>
            DetectedAlgorithms.Any(c => c.AlgorithmIndex == _selectedAlgorithmIndex);

        public string DetectedAlgorithmsBannerText
        {
            get
            {
                if (DetectedAlgorithms.Count == 0)
                {
                    return string.Empty;
                }

                if (DetectedAlgorithms.Count == 1)
                {
                    var only = DetectedAlgorithms[0];
                    return $"Auto-detected 1 candidate: {only.DisplayName} ({only.ConfidencePercentText}) — pre-selected below";
                }

                var active = DetectedAlgorithms.FirstOrDefault(static c => c.IsSelected) ?? DetectedAlgorithms[0];
                return $"Auto-detected {DetectedAlgorithms.Count} candidates ({active.DisplayName} pre-selected; click any chip to switch or use Test Key to auto-match)";
            }
        }

        public string DialogTitle => _context.IsInitialLoadPrompt && HasEncryptedFiles
            ? "Decryption Key Optional — Encrypted Files Detected"
            : "Decryption Keys & Plugins";

        public string EncryptedSummaryTitle
        {
            get
            {
                if (!HasEncryptedFiles)
                {
                    return "Configure local decryption profiles or plugins for encrypted Unity assets.";
                }

                var total = Math.Max(0, _context.ReadableAssetFileCount) + Math.Max(0, _context.EncryptedFileCount);
                var pct = ProjectScanResult.ComputeCoveragePercent(_context.ReadableAssetFileCount, _context.EncryptedFileCount);
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_context.EncryptedFileCount:N0} encrypted file(s) detected — {_context.ReadableAssetFileCount:N0}/{total:N0} readable ({pct:0.#}%)");
            }
        }

        public string EncryptedSummaryDetail => _context.IsInitialLoadPrompt && HasEncryptedFiles
            ? "Enter a decryption key below to unlock encrypted files, or choose \"Continue Without Key\" to load only readable assets. You can enter or change keys at any time later to re-analyze."
            : "Profiles are saved locally in your user folder (never inside the project or repository). You can apply a key or load a custom IStreamTransformProvider plugin DLL and re-analyze immediately.";

        public string PrimaryButtonText => HasEncryptedFiles || !string.IsNullOrWhiteSpace(_context.ProjectRoot)
            ? "Apply & Re-analyze"
            : "Save & Close";

        public string SecondaryButtonText => _context.IsInitialLoadPrompt
            ? "Continue Without Key"
            : "Close";

        public string PluginsSummaryText
        {
            get => _pluginsSummaryText;
            private set => SetProperty(ref _pluginsSummaryText, value ?? string.Empty);
        }

        public VariantAdapterOptionViewModel? SelectedVariantAdapter
        {
            get => _selectedVariantAdapter;
            set
            {
                if (SetProperty(ref _selectedVariantAdapter, value))
                {
                    if (!_isRefreshingVariantAdapters && _workflowService.TrySetSelectedVariantAdapter(value?.AdapterId))
                    {
                        _profilesModified = true;
                    }
                    OnPropertyChanged(nameof(SelectedVariantAdapterDetailText));
                }
            }
        }

        public string SelectedVariantAdapterDetailText =>
            SelectedVariantAdapter?.DetailText
            ?? "Auto mode: standard plaintext Unity files always bypass modular adapters.";

        public string VariantAdaptersSummaryText
        {
            get => _variantAdaptersSummaryText;
            private set => SetProperty(ref _variantAdaptersSummaryText, value ?? string.Empty);
        }

        public DecryptionProfileListItemViewModel? SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                if (SetProperty(ref _selectedProfile, value))
                {
                    LoadSelectedProfileCommand.NotifyCanExecuteChanged();
                    DeleteSelectedProfileCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string ProfileId
        {
            get => _profileId;
            set => SetProperty(ref _profileId, value ?? string.Empty);
        }

        public int SelectedAlgorithmIndex
        {
            get => _selectedAlgorithmIndex;
            set
            {
                if (SetProperty(ref _selectedAlgorithmIndex, value))
                {
                    SyncSelectedCandidateHighlight();
                    OnPropertyChanged(nameof(IsBlock512Selected));
                    OnPropertyChanged(nameof(IsKeySectionVisible));
                    OnPropertyChanged(nameof(IsIvSectionVisible));
                    OnPropertyChanged(nameof(IsIvTextInputEnabled));
                    OnPropertyChanged(nameof(IsPaddingVisible));
                    OnPropertyChanged(nameof(IsCtrOptionsVisible));
                    OnPropertyChanged(nameof(IsKdfSaltVisible));
                    OnPropertyChanged(nameof(IsKdfLengthVisible));
                    OnPropertyChanged(nameof(IsSelectedAlgorithmAutoDetected));
                    OnPropertyChanged(nameof(DetectedAlgorithmsBannerText));
                    ClearFeedback();
                }
            }
        }

        public string KeyInput
        {
            get => _keyInput;
            set
            {
                if (SetProperty(ref _keyInput, value ?? string.Empty))
                {
                    ClearFeedback();
                }
            }
        }

        public int SelectedKeyFormatIndex
        {
            get => _selectedKeyFormatIndex;
            set
            {
                if (SetProperty(ref _selectedKeyFormatIndex, value))
                {
                    ClearFeedback();
                }
            }
        }

        public string IvInput
        {
            get => _ivInput;
            set
            {
                if (SetProperty(ref _ivInput, value ?? string.Empty))
                {
                    ClearFeedback();
                }
            }
        }

        public int SelectedIvModeIndex
        {
            get => _selectedIvModeIndex;
            set
            {
                if (SetProperty(ref _selectedIvModeIndex, value))
                {
                    OnPropertyChanged(nameof(IsIvTextInputEnabled));
                    ClearFeedback();
                }
            }
        }

        public int SelectedPaddingIndex
        {
            get => _selectedPaddingIndex;
            set => SetProperty(ref _selectedPaddingIndex, value);
        }

        public string FileNamePattern
        {
            get => _fileNamePattern;
            set => SetProperty(ref _fileNamePattern, value ?? string.Empty);
        }

        public string PathPattern
        {
            get => _pathPattern;
            set => SetProperty(ref _pathPattern, value ?? string.Empty);
        }

        public bool ValidateUnityHeader
        {
            get => _validateUnityHeader;
            set => SetProperty(ref _validateUnityHeader, value);
        }

        public string SkipBytesText
        {
            get => _skipBytesText;
            set => SetProperty(ref _skipBytesText, value ?? string.Empty);
        }

        public string RangeStartText
        {
            get => _rangeStartText;
            set => SetProperty(ref _rangeStartText, value ?? string.Empty);
        }

        public string RangeLengthText
        {
            get => _rangeLengthText;
            set => SetProperty(ref _rangeLengthText, value ?? string.Empty);
        }

        public string MagicHex
        {
            get => _magicHex;
            set => SetProperty(ref _magicHex, value ?? string.Empty);
        }

        public string MagicOffsetText
        {
            get => _magicOffsetText;
            set => SetProperty(ref _magicOffsetText, value ?? string.Empty);
        }

        public int SelectedKdfIndex
        {
            get => _selectedKdfIndex;
            set
            {
                if (SetProperty(ref _selectedKdfIndex, value))
                {
                    OnPropertyChanged(nameof(IsKdfSaltVisible));
                    OnPropertyChanged(nameof(IsKdfLengthVisible));
                    ClearFeedback();
                }
            }
        }

        public string SaltInput
        {
            get => _saltInput;
            set => SetProperty(ref _saltInput, value ?? string.Empty);
        }

        public int SelectedSaltFormatIndex
        {
            get => _selectedSaltFormatIndex;
            set => SetProperty(ref _selectedSaltFormatIndex, value);
        }

        public string KdfIterationsText
        {
            get => _kdfIterationsText;
            set => SetProperty(ref _kdfIterationsText, value ?? string.Empty);
        }

        public int SelectedDerivedKeyLengthIndex
        {
            get => _selectedDerivedKeyLengthIndex;
            set => SetProperty(ref _selectedDerivedKeyLengthIndex, value);
        }

        public string CounterStartText
        {
            get => _counterStartText;
            set => SetProperty(ref _counterStartText, value ?? string.Empty);
        }

        public bool CounterLittleEndian
        {
            get => _counterLittleEndian;
            set => SetProperty(ref _counterLittleEndian, value);
        }

        public string Block512CatalogPath
        {
            get => _block512CatalogPath;
            set
            {
                if (SetProperty(ref _block512CatalogPath, value ?? string.Empty))
                {
                    ClearFeedback();
                }
            }
        }

        public string Block512Token
        {
            get => _block512Token;
            set
            {
                if (SetProperty(ref _block512Token, value ?? string.Empty))
                {
                    ClearFeedback();
                }
            }
        }

        public bool IsAdvancedOptionsExpanded
        {
            get => _isAdvancedOptionsExpanded;
            set => SetProperty(ref _isAdvancedOptionsExpanded, value);
        }

        public string ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrWhiteSpace(_validationError);

        public string StatusMessage
        {
            get => _statusMessage;
            private set
            {
                if (SetProperty(ref _statusMessage, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasStatusMessage));
                }
            }
        }

        public bool HasStatusMessage => !string.IsNullOrWhiteSpace(_statusMessage);

        public bool IsBlock512Selected => SelectedAlgorithmIndex == 6;
        public bool IsKeySectionVisible => SelectedAlgorithmIndex != 5 && !IsBlock512Selected;
        public bool IsIvSectionVisible => SelectedAlgorithmIndex is 0 or 1 or 3 or 7;
        public bool IsIvTextInputEnabled => IsIvSectionVisible && SelectedIvModeIndex is 0 or 1;
        public bool IsPaddingVisible => SelectedAlgorithmIndex is 0 or 2 or 7;
        public bool IsCtrOptionsVisible => SelectedAlgorithmIndex is 1 or 3;
        public bool IsKdfSaltVisible => IsKeySectionVisible && SelectedKdfIndex is 3 or 4 or 5;
        public bool IsKdfLengthVisible => IsKeySectionVisible && SelectedKdfIndex > 0;

        public RelayCommand NewProfileCommand { get; }
        public RelayCommand LoadSelectedProfileCommand { get; }
        public RelayCommand SaveProfileCommand { get; }
        public RelayCommand TestKeyCommand { get; }
        public AsyncRelayCommand BrowseBlock512CatalogCommand { get; }
        public RelayCommand DeleteSelectedProfileCommand { get; }
        public AsyncRelayCommand ImportJsonCommand { get; }
        public AsyncRelayCommand OpenProfilesFolderCommand { get; }
        public AsyncRelayCommand OpenPluginsFolderCommand { get; }
        public RelayCommand ReloadPluginsCommand { get; }
        public RelayCommand ApplyAndReanalyzeCommand { get; }
        public RelayCommand SecondaryCloseCommand { get; }
        public AsyncRelayCommand CaptureFromGameCommand { get; }
        public RelayCommand CancelCaptureCommand { get; }
        public AsyncRelayCommand ChooseCaptureExecutableCommand { get; }

        public bool ShowGameCaptureSection => _workflowService.IsGameKeyCaptureSupported && (_captureSourceFile != null || _context.EncryptedFileCount > 0);

        public bool HasCaptureTarget => _captureTarget != null;

        public string CaptureGameSummaryText => _captureTarget != null
            ? $"Detected game: {_captureTarget.GameName}. AssetStudio launches it, reads the key while it starts up, and closes it again. The game folder is never modified."
            : "No game was found next to the encrypted files. Choose the game executable: AssetStudio launches it, reads the key while it starts up, and closes it again. The game folder is never modified.";

        public bool IsCapturing
        {
            get => _isCapturing;
            private set
            {
                if (SetProperty(ref _isCapturing, value))
                {
                    OnPropertyChanged(nameof(HasCaptureStatusText));
                    OnPropertyChanged(nameof(HasCaptureAntiCheatText));
                    ApplyAndReanalyzeCommand.NotifyCanExecuteChanged();
                    SecondaryCloseCommand.NotifyCanExecuteChanged();
                    CaptureFromGameCommand.NotifyCanExecuteChanged();
                    CancelCaptureCommand.NotifyCanExecuteChanged();
                    ChooseCaptureExecutableCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string CaptureStatusText
        {
            get => _captureStatusText;
            private set
            {
                if (SetProperty(ref _captureStatusText, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasCaptureStatusText));
                }
            }
        }

        public bool HasCaptureStatusText => !string.IsNullOrWhiteSpace(_captureStatusText);

        public string CaptureAntiCheatText
        {
            get => _captureAntiCheatText;
            private set
            {
                if (SetProperty(ref _captureAntiCheatText, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasCaptureAntiCheatText));
                }
            }
        }

        public bool HasCaptureAntiCheatText => !string.IsNullOrWhiteSpace(_captureAntiCheatText);

        public double CaptureProgressPercent
        {
            get => _captureProgressPercent;
            private set => SetProperty(ref _captureProgressPercent, value);
        }

        public void SetCaptureExecutable(string? executablePath)
        {
            ClearFeedback();
            GameCaptureTarget? target = _workflowService.TryBuildCaptureTargetForExecutable(
                executablePath,
                _context.ProjectRoot,
                _captureCandidateFiles,
                ref _captureSourceFile,
                out var failureReason);
            if (target == null)
            {
                ValidationError = failureReason;
                CaptureStatusText = failureReason;
                return;
            }

            _captureTarget = target;
            _selectedExecutablePath = target.ExecutablePath;
            CaptureStatusText = $"Selected executable: {target.ExecutablePath}";
            _context.OnGameExecutableSelected?.Invoke(target.ExecutablePath);
            OnPropertyChanged(nameof(HasCaptureTarget));
            OnPropertyChanged(nameof(CaptureGameSummaryText));
            CaptureFromGameCommand.NotifyCanExecuteChanged();
        }

        public bool HasPendingEditorInput()
        {
            return _workflowService.HasPendingEditorInput(CreateEditorInput());
        }

        public bool TryBuildProfileFromEditor(out DecryptionProfile? profile, out string? error)
        {
            return _workflowService.TryBuildProfile(CreateEditorInput(), out profile, out error);
        }

        private DecryptionProfileEditorInput CreateEditorInput()
        {
            return new DecryptionProfileEditorInput(
                ProfileId: ProfileId,
                AlgorithmIndex: SelectedAlgorithmIndex,
                KeyInput: KeyInput,
                KeyFormatIndex: SelectedKeyFormatIndex,
                IvInput: IvInput,
                IvModeIndex: SelectedIvModeIndex,
                PaddingIndex: SelectedPaddingIndex,
                FileNamePattern: FileNamePattern,
                PathPattern: PathPattern,
                ValidateUnityHeader: ValidateUnityHeader,
                SkipBytesText: SkipBytesText,
                RangeStartText: RangeStartText,
                RangeLengthText: RangeLengthText,
                MagicHex: MagicHex,
                MagicOffsetText: MagicOffsetText,
                KdfIndex: SelectedKdfIndex,
                SaltInput: SaltInput,
                SaltFormatIndex: SelectedSaltFormatIndex,
                KdfIterationsText: KdfIterationsText,
                DerivedKeyLengthIndex: SelectedDerivedKeyLengthIndex,
                CounterStartText: CounterStartText,
                CounterLittleEndian: CounterLittleEndian,
                Block512CatalogPath: Block512CatalogPath,
                Block512Token: Block512Token);
        }

        private async Task ExecuteChooseCaptureExecutableAsync(CancellationToken cancellationToken)
        {
            if (_dialogService == null || IsCapturing)
            {
                return;
            }

            string? startDirectory = _workflowService.ResolveExecutablePickerStartDirectory(
                _captureTarget,
                _selectedExecutablePath,
                _context.KnownGameExecutablePath,
                _context.ProjectRoot,
                _captureSourceFile);

            IReadOnlyList<string> files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: "Choose the game executable",
                allowMultiple: false,
                suggestedStartDirectory: startDirectory,
                fileTypeFilters: OperatingSystem.IsWindows()
                    ? new[]
                    {
                        new FileTypeFilterSpec("Game executable", new[] { "*.exe" }),
                        new FileTypeFilterSpec("All files", new[] { "*.*" })
                    }
                    : null));
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count == 0)
            {
                return;
            }

            SetCaptureExecutable(files[0]);
        }

        private async Task ExecuteCaptureFromGameAsync(CancellationToken cancellationToken)
        {
            if (_captureTarget == null || IsCapturing)
            {
                return;
            }

            ClearFeedback();
            CaptureAntiCheatText = string.Empty;
            CaptureStatusText = "Preparing…";
            CaptureProgressPercent = 0;
            IsCapturing = true;
            try
            {
                var progress = new Progress<GameCaptureProgress>(UpdateCaptureProgress);
                GameKeyCaptureWorkflowResult result = await _workflowService.RunGameKeyCaptureAsync(
                    _captureTarget,
                    progress,
                    _userProfilesDirectoryOverride,
                    cancellationToken);
                if (result.Status == GameCaptureStatus.Succeeded)
                {
                    CaptureProgressPercent = 100;
                }

                if (result.ProfileSaved)
                {
                    CaptureStatusText = string.Empty;
                    _profilesModified = true;
                    RefreshProfilesAndPluginsList();
                    StatusMessage = result.StatusMessage;
                }
                else if (!string.IsNullOrWhiteSpace(result.ValidationError))
                {
                    CaptureStatusText = string.Empty;
                    ValidationError = result.ValidationError;
                }
                else if (result.Status == GameCaptureStatus.AntiCheatDetected)
                {
                    CaptureAntiCheatText = result.CaptureAntiCheatText;
                    CaptureStatusText = result.CaptureStatusText;
                }
                else
                {
                    CaptureStatusText = result.CaptureStatusText;
                }
            }
            finally
            {
                IsCapturing = false;
            }
        }

        private void UpdateCaptureProgress(GameCaptureProgress value)
        {
            if (!IsCapturing)
            {
                return;
            }

            CaptureStatusText = value.Message;
            CaptureProgressPercent = value.Percent;
        }

        private void RefreshProfilesAndPluginsList()
        {
            var snapshot = _workflowService.GetProfilesAndPluginsSnapshot();

            var profileItems = new DecryptionProfileListItemViewModel[snapshot.Profiles.Count];
            for (int i = 0; i < snapshot.Profiles.Count; i++)
            {
                profileItems[i] = new DecryptionProfileListItemViewModel(snapshot.Profiles[i]);
            }

            _profiles.ReplaceAll(profileItems);

            OnPropertyChanged(nameof(HasProfiles));
            PluginsSummaryText = snapshot.PluginsSummaryText;

            _isRefreshingVariantAdapters = true;
            try
            {
                var adapterItems = new VariantAdapterOptionViewModel[snapshot.VariantAdapterOptions.Count];
                for (int i = 0; i < snapshot.VariantAdapterOptions.Count; i++)
                {
                    var spec = snapshot.VariantAdapterOptions[i];
                    adapterItems[i] = new VariantAdapterOptionViewModel(spec.AdapterId, spec.DisplayLabel, spec.DetailText);
                }

                _variantAdapterOptions.ReplaceAll(adapterItems);

                var autoOption = _variantAdapterOptions.FirstOrDefault();
                string? activeId = snapshot.SelectedVariantAdapterId;
                SelectedVariantAdapter = string.IsNullOrWhiteSpace(activeId)
                    ? autoOption
                    : _variantAdapterOptions.FirstOrDefault(o => string.Equals(o.AdapterId, activeId, StringComparison.OrdinalIgnoreCase)) ?? autoOption;

                VariantAdaptersSummaryText = snapshot.VariantAdaptersSummaryText;
                OnPropertyChanged(nameof(HasRegisteredVariantAdapters));
            }
            finally
            {
                _isRefreshingVariantAdapters = false;
            }
        }

        private void ResetEditorForm()
        {
            ProfileId = string.Empty;
            SelectedAlgorithmIndex = 0;
            KeyInput = string.Empty;
            SelectedKeyFormatIndex = 0;
            IvInput = string.Empty;
            SelectedIvModeIndex = 0;
            SelectedPaddingIndex = 0;
            PathPattern = string.Empty;
            ValidateUnityHeader = true;
            SkipBytesText = "0";
            RangeStartText = "0";
            RangeLengthText = "-1";
            MagicHex = string.Empty;
            MagicOffsetText = "0";
            SelectedKdfIndex = 0;
            SaltInput = string.Empty;
            SelectedSaltFormatIndex = 0;
            KdfIterationsText = "1000";
            SelectedDerivedKeyLengthIndex = 0;
            CounterStartText = "0";
            CounterLittleEndian = false;
            Block512CatalogPath = string.Empty;
            Block512Token = string.Empty;
            IsAdvancedOptionsExpanded = false;
            SyncSelectedCandidateHighlight();
            OnPropertyChanged(nameof(IsSelectedAlgorithmAutoDetected));
            OnPropertyChanged(nameof(DetectedAlgorithmsBannerText));
            ClearFeedback();
        }

        private void LoadSelectedProfileIntoEditor()
        {
            if (SelectedProfile == null)
            {
                return;
            }

            var state = _workflowService.ProjectProfileToEditorState(SelectedProfile.Profile);
            ProfileId = state.ProfileId;
            SelectedAlgorithmIndex = state.AlgorithmIndex;
            Block512CatalogPath = state.Block512CatalogPath;
            Block512Token = state.Block512Token;
            SelectedKeyFormatIndex = state.KeyFormatIndex;
            KeyInput = state.KeyInput;
            SelectedIvModeIndex = state.IvModeIndex;
            IvInput = state.IvInput;
            SelectedPaddingIndex = state.PaddingIndex;
            FileNamePattern = state.FileNamePattern;
            PathPattern = state.PathPattern;
            ValidateUnityHeader = state.ValidateUnityHeader;
            SkipBytesText = state.SkipBytesText;
            RangeStartText = state.RangeStartText;
            RangeLengthText = state.RangeLengthText;
            MagicHex = state.MagicHex;
            MagicOffsetText = state.MagicOffsetText;
            CounterStartText = state.CounterStartText;
            CounterLittleEndian = state.CounterLittleEndian;
            SelectedKdfIndex = state.KdfIndex;
            SelectedSaltFormatIndex = state.SaltFormatIndex;
            SaltInput = state.SaltInput;
            KdfIterationsText = state.KdfIterationsText;
            SelectedDerivedKeyLengthIndex = state.DerivedKeyLengthIndex;

            ClearFeedback();
            StatusMessage = $"Loaded profile '{state.ProfileId}' for editing.";
        }

        private void ExecuteSaveProfile()
        {
            ClearFeedback();
            if (!TryBuildProfileFromEditor(out var profile, out var error) || profile == null)
            {
                ValidationError = error ?? "Invalid decryption profile.";
                return;
            }

            try
            {
                _workflowService.SaveProfile(profile, _userProfilesDirectoryOverride);
                _profilesModified = true;
                RefreshProfilesAndPluginsList();
                StatusMessage = $"Saved local profile '{profile.Id}'.";
            }
            catch (Exception ex)
            {
                ValidationError = $"Failed to save profile: {ex.Message}";
            }
        }

        private void ExecuteDeleteSelectedProfile()
        {
            if (SelectedProfile == null)
            {
                return;
            }

            ClearFeedback();
            var id = SelectedProfile.Id;
            if (_workflowService.DeleteProfile(id, _userProfilesDirectoryOverride))
            {
                _profilesModified = true;
                RefreshProfilesAndPluginsList();
                StatusMessage = $"Removed profile '{id}'.";
            }
        }

        private async Task ExecuteImportJsonAsync()
        {
            if (_dialogService == null)
            {
                return;
            }

            ClearFeedback();
            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: "Import Decryption Profiles JSON",
                allowMultiple: true,
                fileTypeFilters: new[] { new FileTypeFilterSpec("JSON profiles", "*.json") }));
            if (files.Count == 0)
            {
                return;
            }

            int totalImported = _workflowService.ImportProfilesFromFiles(files, _userProfilesDirectoryOverride);
            if (totalImported > 0)
            {
                _profilesModified = true;
                RefreshProfilesAndPluginsList();
                StatusMessage = $"Imported {totalImported} decryption profile(s).";
            }
            else
            {
                ValidationError = "No valid decryption profiles were found in the selected JSON file(s).";
            }
        }

        private async Task ExecuteOpenProfilesFolderAsync()
        {
            var dir = _workflowService.EnsureUserProfilesDirectory(_userProfilesDirectoryOverride);
            if (_dialogService != null)
            {
                await _dialogService.OpenPathInExplorerAsync(dir);
            }
        }

        private async Task ExecuteOpenPluginsFolderAsync()
        {
            var dir = _workflowService.EnsureUserPluginsDirectory();
            if (_dialogService != null)
            {
                await _dialogService.OpenPathInExplorerAsync(dir);
            }
        }

        private void ExecuteReloadPlugins()
        {
            ClearFeedback();
            var (profilesCount, pluginsCount) = _workflowService.ReloadLocalProfilesAndPlugins(_context.ProjectRoot);
            _profilesModified = true;
            RefreshProfilesAndPluginsList();
            StatusMessage = $"Reloaded {profilesCount} profile(s) and {pluginsCount} plugin provider(s).";
        }

        private void ExecuteApplyAndReanalyze()
        {
            ClearFeedback();
            if (HasPendingEditorInput())
            {
                if (!TryBuildProfileFromEditor(out var profile, out var error) || profile == null)
                {
                    ValidationError = error ?? "Please fix the decryption key parameters before applying.";
                    return;
                }

                try
                {
                    _workflowService.SaveProfile(profile, _userProfilesDirectoryOverride);
                    _profilesModified = true;
                    RefreshProfilesAndPluginsList();
                }
                catch (Exception ex)
                {
                    ValidationError = $"Failed to save profile: {ex.Message}";
                    return;
                }
            }

            RequestClose?.Invoke(new DecryptionKeyDialogResult(
                DecryptionDialogAction.ApplyAndReanalyze,
                _profilesModified));
        }

        private void ExecuteSecondaryClose()
        {
            var action = _context.IsInitialLoadPrompt
                ? DecryptionDialogAction.ContinueWithoutKey
                : DecryptionDialogAction.Close;
            RequestClose?.Invoke(new DecryptionKeyDialogResult(action, _profilesModified));
        }

        private void ClearFeedback()
        {
            ValidationError = string.Empty;
            StatusMessage = string.Empty;
        }

        private void PopulateDetectedAlgorithmCandidates(string defaultBarrierPattern)
        {
            var candidateSpecs = _workflowService.DiscoverAlgorithmCandidates(
                _context.DetectedBarriers,
                _context.CatalogHints,
                defaultBarrierPattern);

            var candidates = new DetectedAlgorithmCandidateItem[candidateSpecs.Count];
            for (int i = 0; i < candidateSpecs.Count; i++)
            {
                var spec = candidateSpecs[i];
                candidates[i] = new DetectedAlgorithmCandidateItem(
                    schemeId: spec.SchemeId,
                    algorithmIndex: spec.AlgorithmIndex,
                    displayName: spec.DisplayName,
                    confidence: spec.Confidence,
                    matchedFileCount: spec.MatchedFileCount,
                    filePattern: spec.FilePattern,
                    evidenceSummary: spec.EvidenceSummary,
                    suggestedSkipBytes: spec.SuggestedSkipBytes,
                    suggestedRangeStart: spec.SuggestedRangeStart,
                    suggestedRangeLength: spec.SuggestedRangeLength,
                    suggestedPaddingIndex: spec.SuggestedPaddingIndex,
                    suggestedIvModeIndex: spec.SuggestedIvModeIndex,
                    suggestedIvFromPrefix: spec.SuggestedIvFromPrefix,
                    suggestedCatalogPath: spec.SuggestedCatalogPath,
                    onSelect: selected => ApplyDetectedCandidate(selected, preserveUserInputs: true));
            }

            _detectedAlgorithms.ReplaceAll(candidates);

            OnPropertyChanged(nameof(HasDetectedAlgorithms));
            OnPropertyChanged(nameof(HasMultipleDetectedAlgorithms));
            OnPropertyChanged(nameof(IsSelectedAlgorithmAutoDetected));
            OnPropertyChanged(nameof(DetectedAlgorithmsBannerText));
        }

        private void ApplyDetectedCandidate(DetectedAlgorithmCandidateItem candidate, bool preserveUserInputs)
        {
            if (candidate == null)
            {
                return;
            }

            SelectedAlgorithmIndex = candidate.AlgorithmIndex;
            if (!string.IsNullOrWhiteSpace(candidate.FilePattern))
            {
                FileNamePattern = candidate.FilePattern;
            }

            SkipBytesText = candidate.SuggestedSkipBytes.ToString(CultureInfo.InvariantCulture);
            RangeStartText = candidate.SuggestedRangeStart.ToString(CultureInfo.InvariantCulture);
            RangeLengthText = candidate.SuggestedRangeLength.ToString(CultureInfo.InvariantCulture);

            if (candidate.SuggestedPaddingIndex >= 0)
            {
                SelectedPaddingIndex = candidate.SuggestedPaddingIndex;
            }
            else if (!preserveUserInputs)
            {
                SelectedPaddingIndex = 0;
            }

            if (candidate.SuggestedIvModeIndex >= 0)
            {
                SelectedIvModeIndex = candidate.SuggestedIvModeIndex;
            }
            else if (!preserveUserInputs)
            {
                SelectedIvModeIndex = 0;
            }

            if (candidate.AlgorithmIndex == 6
                && !string.IsNullOrWhiteSpace(candidate.SuggestedCatalogPath)
                && string.IsNullOrWhiteSpace(Block512CatalogPath))
            {
                Block512CatalogPath = candidate.SuggestedCatalogPath;
            }

            if ((candidate.AlgorithmIndex != 6 && candidate.SuggestedSkipBytes > 0)
                || candidate.SuggestedRangeStart > 0
                || candidate.SuggestedRangeLength > 0)
            {
                IsAdvancedOptionsExpanded = true;
            }

            SyncSelectedCandidateHighlight(candidate);
            OnPropertyChanged(nameof(IsSelectedAlgorithmAutoDetected));
            OnPropertyChanged(nameof(DetectedAlgorithmsBannerText));
        }

        private void SyncSelectedCandidateHighlight(DetectedAlgorithmCandidateItem? explicitSelected = null)
        {
            for (int i = 0; i < DetectedAlgorithms.Count; i++)
            {
                var item = DetectedAlgorithms[i];
                item.IsSelected = explicitSelected != null
                    ? ReferenceEquals(item, explicitSelected)
                    : item.AlgorithmIndex == _selectedAlgorithmIndex;
            }
        }

        private void TryHighlightMatchingExistingProfile()
        {
            if (Profiles.Count == 0 || DetectedAlgorithms.Count == 0)
            {
                return;
            }

            int matchIndex = _workflowService.FindMatchingProfileIndex(
                Profiles.Select(static p => p.Profile).ToArray(),
                DetectedAlgorithms[0].AlgorithmIndex);
            if (matchIndex >= 0 && matchIndex < Profiles.Count)
            {
                SelectedProfile = Profiles[matchIndex];
            }
        }

        private async Task ExecuteBrowseBlock512CatalogAsync()
        {
            if (_dialogService == null)
            {
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: "Select Addressables Catalog (JSON or BIN)",
                allowMultiple: false,
                suggestedStartDirectory: _context.ProjectRoot,
                fileTypeFilters: new[]
                {
                    new FileTypeFilterSpec("Addressables Catalogs", "*.json", "*.bin")
                }));

            if (files.Count > 0 && !string.IsNullOrWhiteSpace(files[0]))
            {
                Block512CatalogPath = files[0];
            }
        }

        public async Task<bool> TestKeyAsync(CancellationToken cancellationToken = default)
        {
            if (IsBusy)
            {
                return false;
            }

            ClearFeedback();
            var input = CreateEditorInput();
            var checkedOtherCandidates = BuildCheckedOtherCandidates();
            IsBusy = true;
            StatusMessage = "Testing decryption key...";
            try
            {
                var result = await Task.Run(
                    () => _workflowService.TestKey(_context.DetectedBarriers, input, checkedOtherCandidates),
                    cancellationToken);
                return ApplyTestKeyResult(result);
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Key test cancelled.";
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ExecuteTestKey()
        {
            if (IsBusy)
            {
                return;
            }

            ClearFeedback();
            var result = _workflowService.TestKey(_context.DetectedBarriers, CreateEditorInput(), BuildCheckedOtherCandidates());
            ApplyTestKeyResult(result);
        }

        private List<TestKeyCandidateOption> BuildCheckedOtherCandidates()
        {
            var checkedOtherCandidates = new List<TestKeyCandidateOption>();
            for (int i = 0; i < DetectedAlgorithms.Count; i++)
            {
                var candidate = DetectedAlgorithms[i];
                if (candidate.IsChecked && candidate.AlgorithmIndex != SelectedAlgorithmIndex)
                {
                    checkedOtherCandidates.Add(new TestKeyCandidateOption(
                        CandidateIndex: i,
                        SchemeId: candidate.SchemeId,
                        AlgorithmIndex: candidate.AlgorithmIndex,
                        DisplayName: candidate.DisplayName,
                        FilePattern: candidate.FilePattern,
                        SuggestedSkipBytes: candidate.SuggestedSkipBytes,
                        SuggestedRangeStart: candidate.SuggestedRangeStart,
                        SuggestedRangeLength: candidate.SuggestedRangeLength,
                        SuggestedPaddingIndex: candidate.SuggestedPaddingIndex,
                        SuggestedIvModeIndex: candidate.SuggestedIvModeIndex));
                }
            }

            return checkedOtherCandidates;
        }

        private bool ApplyTestKeyResult(TestKeyWorkflowResult result)
        {
            if (!result.Succeeded)
            {
                ValidationError = result.ValidationError;
                return false;
            }

            if (result.AutoEnabledStreamPrefixIv)
            {
                SelectedIvModeIndex = 2;
            }
            else if (result.MatchedCandidateWin is { } win
                && win.CandidateIndex >= 0
                && win.CandidateIndex < DetectedAlgorithms.Count)
            {
                ApplyVerifiedCandidateWin(
                    DetectedAlgorithms[win.CandidateIndex],
                    win.MatchedFilePath,
                    win.SkipBytes,
                    win.RangeStart,
                    win.RangeLength,
                    win.PaddingIndex,
                    win.IvModeIndex);
            }

            StatusMessage = result.StatusMessage;
            return true;
        }

        private void ApplyVerifiedCandidateWin(
            DetectedAlgorithmCandidateItem candidate,
            string matchedFilePath,
            long skipBytes,
            long rangeStart,
            long rangeLength,
            int paddingIndex,
            int ivModeIndex)
        {
            ApplyDetectedCandidate(candidate, preserveUserInputs: true);
            var matchedPattern = _workflowService.DeriveFilePatternFromPaths(new[] { matchedFilePath });
            if (!string.IsNullOrWhiteSpace(matchedPattern))
            {
                FileNamePattern = matchedPattern;
            }

            SkipBytesText = skipBytes.ToString(CultureInfo.InvariantCulture);
            RangeStartText = rangeStart.ToString(CultureInfo.InvariantCulture);
            RangeLengthText = rangeLength.ToString(CultureInfo.InvariantCulture);
            if (paddingIndex >= 0)
            {
                SelectedPaddingIndex = paddingIndex;
            }

            if (ivModeIndex >= 0)
            {
                SelectedIvModeIndex = ivModeIndex;
            }

            IsAdvancedOptionsExpanded = (candidate.AlgorithmIndex != 6 && skipBytes > 0) || rangeStart > 0 || rangeLength > 0;
        }
    }
}
