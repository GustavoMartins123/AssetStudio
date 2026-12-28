#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Editing;
using AssetStudio.Models;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum StructuredEditCommitMode
    {
        VerifiedCopy = 0,
        TransactionalInPlace = 1
    }

    public enum BundleRepackCompressionChoice
    {
        Preserve = 0,
        Lz4 = 1,
        Lz4HC = 2,
        None = 3,
        Lzma = 4,
        Zstd = 5
    }

    public sealed class CapabilityMatrixRowViewModel
    {
        public CapabilityMatrixRowViewModel(string serializedFileName, AssetClassCapabilityEntry entry)
        {
            SerializedFileName = serializedFileName ?? string.Empty;
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        }

        public string SerializedFileName { get; }
        public AssetClassCapabilityEntry Entry { get; }
        public ClassIDType ClassId => Entry.ClassId;
        public string ClassName => Entry.DisplayName;
        public EditSupportLevel SupportLevel => Entry.SupportLevel;
        public string SupportLevelText => Entry.SupportLevel.ToString();
        public bool CanWrite => Entry.CanWrite;
        public bool RequiresTypeTree => Entry.RequiresTypeTree;
        public bool HasRequiredSchema => Entry.HasRequiredSchema;
        public string SchemaStatusText => !RequiresTypeTree
            ? "Binary / Optional"
            : (HasRequiredSchema ? "Schema Ready" : "Schema Missing");
        public string Reason => Entry.Reason;
    }

    public sealed class EditableObjectEntry
    {
        public EditableObjectEntry(
            string serializedFileName,
            long pathId,
            ClassIDType classId,
            string assetName,
            uint byteSize,
            bool hasTypeTree,
            EditSupportLevel supportLevel,
            string supportReason)
        {
            SerializedFileName = serializedFileName ?? string.Empty;
            PathId = pathId;
            ClassId = classId;
            AssetName = assetName ?? string.Empty;
            ByteSize = byteSize;
            HasTypeTree = hasTypeTree;
            SupportLevel = supportLevel;
            SupportReason = supportReason ?? string.Empty;
        }

        public string SerializedFileName { get; }

        public long PathId { get; }

        public ClassIDType ClassId { get; }

        public string ClassName => ClassId.ToString();

        public string AssetName { get; }

        public uint ByteSize { get; }

        public bool HasTypeTree { get; }

        public EditSupportLevel SupportLevel { get; }

        public string SupportLevelText => SupportLevel.ToString();

        public string SupportReason { get; }

        public string PathIdText => PathId.ToString(CultureInfo.InvariantCulture);

        public string ByteSizeText => string.Create(CultureInfo.InvariantCulture, $"{ByteSize:N0} B");

        public string DisplayName => string.IsNullOrWhiteSpace(AssetName)
            ? $"#{PathIdText}"
            : AssetName;

        public string DisplayLabel => string.IsNullOrWhiteSpace(AssetName)
            ? $"{ClassName} (#{PathIdText})"
            : $"{ClassName} | {AssetName} (#{PathIdText})";

        public string TypeTreeBadgeText => HasTypeTree ? "TypeTree" : "Binary";
    }

    public sealed class EditableFieldRow : ViewModelBase
    {
        private readonly Action? _onChanged;
        private string _currentValueText;

        public EditableFieldRow(
            string fieldPath,
            string typeName,
            string originalValueText,
            Action? onChanged = null)
        {
            FieldPath = fieldPath ?? string.Empty;
            TypeName = typeName ?? string.Empty;
            OriginalValueText = originalValueText ?? string.Empty;
            _currentValueText = OriginalValueText;
            _onChanged = onChanged;
        }

        public string FieldPath { get; }

        public string TypeName { get; }

        public string OriginalValueText { get; }

        public string CurrentValueText
        {
            get => _currentValueText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _currentValueText, next))
                {
                    return;
                }

                OnPropertyChanged(nameof(IsModified));
                OnPropertyChanged(nameof(ModifiedBadgeText));
                _onChanged?.Invoke();
            }
        }

        public bool IsModified => !string.Equals(_currentValueText, OriginalValueText, StringComparison.Ordinal);

        public string ModifiedBadgeText => IsModified ? "Modified" : string.Empty;

        public void ResetToOriginal()
        {
            CurrentValueText = OriginalValueText;
        }
    }

    public sealed class EditableMaterialColorRow : ViewModelBase
    {
        private readonly Action? _onChanged;
        private string _rText;
        private string _gText;
        private string _bText;
        private string _aText;

        public EditableMaterialColorRow(string propertyName, Color originalColor, Action? onChanged = null)
        {
            PropertyName = propertyName ?? string.Empty;
            OriginalColor = originalColor;
            _rText = originalColor.R.ToString("G7", CultureInfo.InvariantCulture);
            _gText = originalColor.G.ToString("G7", CultureInfo.InvariantCulture);
            _bText = originalColor.B.ToString("G7", CultureInfo.InvariantCulture);
            _aText = originalColor.A.ToString("G7", CultureInfo.InvariantCulture);
            _onChanged = onChanged;
        }

        public string PropertyName { get; }
        public Color OriginalColor { get; }

        public string RText
        {
            get => _rText;
            set { if (SetProperty(ref _rText, value ?? string.Empty)) NotifyModified(); }
        }

        public string GText
        {
            get => _gText;
            set { if (SetProperty(ref _gText, value ?? string.Empty)) NotifyModified(); }
        }

        public string BText
        {
            get => _bText;
            set { if (SetProperty(ref _bText, value ?? string.Empty)) NotifyModified(); }
        }

        public string AText
        {
            get => _aText;
            set { if (SetProperty(ref _aText, value ?? string.Empty)) NotifyModified(); }
        }

        public bool IsModified => !TryParseColor(out var parsed)
            || !StructuredEditWorkbenchService.FloatBitEqual(parsed.R, OriginalColor.R)
            || !StructuredEditWorkbenchService.FloatBitEqual(parsed.G, OriginalColor.G)
            || !StructuredEditWorkbenchService.FloatBitEqual(parsed.B, OriginalColor.B)
            || !StructuredEditWorkbenchService.FloatBitEqual(parsed.A, OriginalColor.A);

        public string ModifiedBadgeText => IsModified ? "Modified" : string.Empty;

        public bool TryParseColor(out Color color) =>
            StructuredEditWorkbenchService.TryParseColor(_rText, _gText, _bText, _aText, out color);

        private void NotifyModified()
        {
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(ModifiedBadgeText));
            _onChanged?.Invoke();
        }
    }

    public sealed class EditableMaterialFloatRow : ViewModelBase
    {
        private readonly Action? _onChanged;
        private string _valueText;

        public EditableMaterialFloatRow(string propertyName, float originalValue, Action? onChanged = null)
        {
            PropertyName = propertyName ?? string.Empty;
            OriginalValue = originalValue;
            _valueText = originalValue.ToString("G7", CultureInfo.InvariantCulture);
            _onChanged = onChanged;
        }

        public string PropertyName { get; }
        public float OriginalValue { get; }

        public string ValueText
        {
            get => _valueText;
            set
            {
                if (!SetProperty(ref _valueText, value ?? string.Empty))
                {
                    return;
                }

                OnPropertyChanged(nameof(IsModified));
                OnPropertyChanged(nameof(ModifiedBadgeText));
                _onChanged?.Invoke();
            }
        }

        public bool IsModified => !TryParseFloat(out float parsed)
            || !StructuredEditWorkbenchService.FloatBitEqual(parsed, OriginalValue);

        public string ModifiedBadgeText => IsModified ? "Modified" : string.Empty;

        public bool TryParseFloat(out float value) =>
            StructuredEditWorkbenchService.TryParseFiniteFloat(_valueText, out value);
    }

    public sealed class StagedEditCommandRow
    {
        public StagedEditCommandRow(
            AssetEditCommand command,
            Action<StagedEditCommandRow> removeAction,
            Func<bool> canRemove)
        {
            Command = command ?? throw new ArgumentNullException(nameof(command));
            ArgumentNullException.ThrowIfNull(removeAction);
            ArgumentNullException.ThrowIfNull(canRemove);

            RemoveCommand = new RelayCommand(() => removeAction(this), canRemove);
        }

        public AssetEditCommand Command { get; }

        public string CommandId => Command.CommandId;

        public AssetEditCommandKind Kind => Command.Kind;

        public string KindText => Command.Kind.ToString();

        public string SerializedFileName => Command.Target.SerializedFileName;

        public long PathId => Command.Target.PathId;

        public string PathIdText => Command.Target.PathId.ToString(CultureInfo.InvariantCulture);

        public string TargetSummary => string.IsNullOrWhiteSpace(Command.Target.AssetName)
            ? $"{Command.Target.ClassId} (#{PathIdText})"
            : $"{Command.Target.ClassId} '{Command.Target.AssetName}' (#{PathIdText})";

        public string FieldPath => string.IsNullOrWhiteSpace(Command.FieldPath) ? "—" : Command.FieldPath;

        public string Summary => Command.Description;

        internal AssetEditValidationResult Validation => Command.ValidationResult
            ?? throw new InvalidOperationException("Staged edit is missing its validation result.");

        public string SupportLevelText => Validation.SupportLevel.ToString();

        public RelayCommand RemoveCommand { get; }
    }

    public sealed class TransactionJournalRowViewModel
    {
        public TransactionJournalRowViewModel(
            string transactionId,
            TransactionJournalState state,
            DateTimeOffset createdUtc,
            int fileCount,
            bool needsRecovery,
            string journalPath,
            string? failureReason = null,
            bool isCorruptedOrUnreadable = false)
        {
            TransactionId = transactionId ?? string.Empty;
            State = state;
            CreatedUtc = createdUtc;
            FileCount = fileCount;
            NeedsRecovery = needsRecovery;
            JournalPath = journalPath ?? string.Empty;
            FailureReason = failureReason;
            IsCorruptedOrUnreadable = isCorruptedOrUnreadable;
        }

        public string TransactionId { get; }

        public TransactionJournalState State { get; }

        public string StateText => IsCorruptedOrUnreadable ? "Corrupted / RecoveryRequired" : State.ToString();

        public DateTimeOffset CreatedUtc { get; }

        public string CreatedUtcText => CreatedUtc == default
            ? "—"
            : CreatedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

        public int FileCount { get; }

        public string FileCountText => string.Create(CultureInfo.InvariantCulture, $"{FileCount} file(s)");

        public bool NeedsRecovery { get; }

        public string NeedsRecoveryText => NeedsRecovery ? "NEEDS RECOVERY" : "Terminal";

        public string JournalPath { get; }

        public string? FailureReason { get; }

        public bool IsCorruptedOrUnreadable { get; }

        public string DetailSummary => string.IsNullOrWhiteSpace(FailureReason)
            ? $"{StateText} — {FileCountText}"
            : $"{StateText} — {FailureReason}";
    }

    public sealed class StructuredEditWorkbenchViewModel : ViewModelBase, IDisposable
    {
        private static readonly string[] CompressionOptionLabels =
        {
            "Preserve Source Compression",
            "LZ4 (Fast Chunked)",
            "LZ4HC (High Compression)",
            "None (Uncompressed)",
            "LZMA (Legacy / High Ratio)",
            "Zstd (Modern)"
        };

        private static readonly string[] BackupPolicyOptionLabels =
        {
            "Required (Retain Verified Backup)",
            "Optional (Retain Verified Backup)",
            "Disabled (Transient Rollback Snapshot Only)"
        };

        private static readonly string[] CommitModeOptionLabels =
        {
            "Verified Copy (Non-Destructive Output File)",
            "Transactional In-Place (WAL Journal + SHA-256 Guard + Backup)"
        };

        private const int FilterDebounceMilliseconds = 120;
        private const int OffUiFilterThreshold = 256;

        private readonly StructuredEditWorkbenchService _workbenchService;
        private readonly long? _initialTargetPathId;
        private readonly string? _initialSerializedFileName;
        private readonly SynchronizationContext? _uiContext;
        private readonly object _readerCacheLock = new();
        private string _cachedContainerPath = string.Empty;
        private long _cachedContainerLength = -1;
        private DateTime _cachedContainerLastWriteUtc;
        private UnitySplitArchive? _cachedSplitArchive;
        private AssetsManager? _cachedAssetsManager;
        private CancellationTokenSource? _inspectCts;
        private CancellationTokenSource? _filterCts;
        private CancellationTokenSource? _journalCts;
        private long _inspectGeneration;
        private long _filterGeneration;
        private long _journalGeneration;

        private readonly BulkObservableCollection<EditableObjectEntry> _editableObjects = new();
        private readonly BulkObservableCollection<EditableObjectEntry> _filteredEditableObjects = new();
        private readonly BulkObservableCollection<CapabilityMatrixRowViewModel> _classCapabilities = new();
        private readonly BulkObservableCollection<EditableFieldRow> _editableFields = new();
        private readonly BulkObservableCollection<EditableMaterialColorRow> _materialColors = new();
        private readonly BulkObservableCollection<EditableMaterialFloatRow> _materialFloats = new();
        private readonly BulkObservableCollection<AssetEditValidationIssue> _validationIssues = new();
        private readonly BulkObservableCollection<string> _validationIssueMessages = new();
        private readonly BulkObservableCollection<string> _previewSidecarFiles = new();
        private readonly BulkObservableCollection<string> _previewValidationIssues = new();
        private readonly BulkObservableCollection<string> _verificationIssues = new();
        private readonly BulkObservableCollection<TransactionJournalRowViewModel> _journals = new();
        private readonly BulkObservableCollection<string> _recoveryLogEntries = new();

        private bool _disposed;
        private int _selectedTabIndex;
        private bool _isBusy;
        private string _statusMessage = "Select a Unity SerializedFile (.assets), UnityFS, legacy UnityWeb/UnityRaw bundle, or .split0 archive and click Probe Container.";

        private string _containerFilePath = string.Empty;
        private string _journalDirectoryPath;
        private string _outputCopyPath = string.Empty;
        private string _storageKindText = "Not Probed";
        private string _compressionKindText = "—";
        private string _supportLevelText = "—";
        private bool _isEditable;
        private bool _isProbed;
        private bool _probedCanRepack;
        private string _sourceSha256 = string.Empty;
        private long _sourceByteLength;
        private string _probeDiagnostics = "No container probed yet.";
        private ContainerStorageKind _probedStorageKind = ContainerStorageKind.Unknown;
        private ContainerCompressionKind _probedCompressionKind = ContainerCompressionKind.Unknown;
        private EditSupportLevel _probedSupportLevel = EditSupportLevel.ReadOnly;
        private ContainerCapabilityProbeResult? _lastContainerProbe;
        private IReadOnlyList<ContainerEditCapabilityMatrix> _capabilityMatrices = Array.Empty<ContainerEditCapabilityMatrix>();
        private IReadOnlyList<UnityFsCompressionMode> _supportedOutputCompressions = Array.Empty<UnityFsCompressionMode>();
        private string _supportedOutputCompressionsText = "—";
        private bool _isSelectedCompressionSupported = true;
        private string _compressionCompatibilityMessage = string.Empty;
        private string _capabilityMatrixSummaryText = "Probe a container to inspect the 11-dimension per-asset-class edit capability matrix.";

        private string _objectFilterText = string.Empty;
        private string _objectFilterTextInput = string.Empty;
        private EditableObjectEntry? _selectedObject;
        private EditableFieldRow? _selectedField;
        private bool _isTransformSelected;
        private string _positionX = "0";
        private string _positionY = "0";
        private string _positionZ = "0";
        private string _rotationX = "0";
        private string _rotationY = "0";
        private string _rotationZ = "0";
        private string _rotationW = "1";
        private string _scaleX = "1";
        private string _scaleY = "1";
        private string _scaleZ = "1";
        private StructuredTransformSnapshot _originalTransform = new(default, new Quaternion(0f, 0f, 0f, 1f), new Vector3(1f, 1f, 1f));
        private bool _isTextAssetSelected;
        private string _textAssetContent = string.Empty;
        private string _originalTextAssetContent = string.Empty;
        private bool _isMaterialSelected;
        private string _materialRenderQueueText = "0";
        private int _originalMaterialRenderQueue;
        private bool _materialEnableInstancing;
        private bool _originalMaterialEnableInstancing;
        private bool _materialDoubleSidedGI;
        private bool _originalMaterialDoubleSidedGI;
        private string _editorValidationSummary = string.Empty;

        private readonly AssetEditCommandHistory _stagedEditHistory = new();
        private readonly ObservableCollection<StagedEditCommandRow> _stagedEdits = new();
        private StagedEditCommandRow? _selectedStagedEdit;

        private BundleRepackCompressionChoice _selectedCompression = BundleRepackCompressionChoice.Preserve;
        private TransactionBackupMode _selectedBackupMode = TransactionBackupMode.Required;
        private StructuredEditCommitMode _commitMode = StructuredEditCommitMode.VerifiedCopy;
        private bool _confirmInPlaceTransaction;
        private bool _hasImpactPreview;
        private long _previewSourceByteLength;
        private long _previewPatchedByteLength;
        private long _previewByteSizeDelta;
        private int _previewAffectedObjectCount;
        private string _previewSummaryText = "Run Preview Impact to build staged container bytes and inspect byte-size delta and validation results without touching disk.";

        private bool _hasVerificationReport;
        private bool _verificationPassed;
        private string _verificationSummary = "No commit or verification has been executed yet.";
        private int _totalObjectsVerified;
        private int _untouchedObjectsVerified;
        private int _editedObjectsVerified;
        private int _untouchedPPtrsVerified;
        private int _bundleNodesVerified;
        private TransactionStatus? _lastTransactionStatus;
        private string _lastTransactionId = string.Empty;
        private string _lastJournalPath = string.Empty;
        private string _lastBackupDirectory = string.Empty;
        private string _lastWrittenOutputPath = string.Empty;
        private StructuredEndToEndVerificationReport? _lastVisualVerificationReport;
        private string _visualVerificationSummary = "Run End-to-End Verification to capture live preview, write a verified copy, and check post-reopen visual parity.";

        private TransactionJournalRowViewModel? _selectedJournal;
        private int _incompleteJournalCount;
        private string _recoverySummaryText = "Click Refresh Journals to scan write-ahead transaction journals.";
        private TransactionRecoveryReport? _lastRecoveryReport;

        public StructuredEditWorkbenchViewModel(
            string? initialContainerFilePath = null,
            long? initialTargetPathId = null,
            string? initialSerializedFileName = null,
            string? journalDirectoryPath = null,
            AssetEditCapabilityRegistry? capabilityRegistry = null)
            : this(
                initialContainerFilePath,
                initialTargetPathId,
                initialSerializedFileName,
                journalDirectoryPath,
                capabilityRegistry,
                workbenchService: null)
        {
        }

        internal StructuredEditWorkbenchViewModel(
            string? initialContainerFilePath,
            long? initialTargetPathId,
            string? initialSerializedFileName,
            string? journalDirectoryPath,
            AssetEditCapabilityRegistry? capabilityRegistry,
            StructuredEditWorkbenchService? workbenchService)
        {
            _workbenchService = workbenchService ?? new StructuredEditWorkbenchService(capabilityRegistry);
            _uiContext = SynchronizationContext.Current;
            _initialTargetPathId = initialTargetPathId;
            _initialSerializedFileName = string.IsNullOrWhiteSpace(initialSerializedFileName)
                ? null
                : initialSerializedFileName.Trim();

            _journalDirectoryPath = string.IsNullOrWhiteSpace(journalDirectoryPath)
                ? _workbenchService.GetDefaultJournalDirectoryPath()
                : journalDirectoryPath.Trim();

            if (!string.IsNullOrWhiteSpace(initialContainerFilePath))
            {
                _containerFilePath = initialContainerFilePath.Trim();
            }

            EditableObjects = _editableObjects;
            FilteredEditableObjects = _filteredEditableObjects;
            ClassCapabilities = _classCapabilities;
            EditableFields = _editableFields;
            MaterialColors = _materialColors;
            MaterialFloats = _materialFloats;
            ValidationIssues = _validationIssues;
            ValidationIssueMessages = _validationIssueMessages;
            StagedEdits = new ReadOnlyObservableCollection<StagedEditCommandRow>(_stagedEdits);
            PreviewSidecarFiles = _previewSidecarFiles;
            PreviewValidationIssues = _previewValidationIssues;
            VerificationIssues = _verificationIssues;
            Journals = _journals;
            RecoveryLogEntries = _recoveryLogEntries;

            BrowseContainerCommand = new AsyncRelayCommand(BrowseContainerAsync, () => !IsBusy);
            ProbeContainerCommand = new RelayCommand(() => ProbeContainer(), () => !IsBusy && !string.IsNullOrWhiteSpace(ContainerFilePath));
            ProbeContainerAsyncCommand = new AsyncRelayCommand(ct => ProbeContainerAsync(ct), () => !IsBusy && !string.IsNullOrWhiteSpace(ContainerFilePath));
            BrowseOutputCopyCommand = new AsyncRelayCommand(BrowseOutputCopyAsync, () => !IsBusy);
            BrowseJournalDirectoryCommand = new AsyncRelayCommand(BrowseJournalDirectoryAsync, () => !IsBusy);

            StageEditCommand = new RelayCommand(() => StageEdit(), () => !IsBusy && IsProbed && IsEditable && SelectedObject != null);
            StageGraphCommand = new RelayCommand(() => StageManagedGraph(), () => !IsBusy && IsProbed && IsEditable && ManagedGraph != null);
            StageFieldEditCommand = new RelayCommand(() => StageFieldEdit(), () => !IsBusy && IsProbed && IsEditable && SelectedObject != null && HasEditableFields);
            StageTransformEditCommand = new RelayCommand(() => StageTransformEdit(), () => !IsBusy && IsProbed && IsEditable && IsTransformSelected);
            StageTextAssetEditCommand = new RelayCommand(() => StageTextAssetEdit(), () => !IsBusy && IsProbed && IsEditable && IsTextAssetSelected);
            StageMaterialEditCommand = new RelayCommand(() => StageMaterialEdit(), () => !IsBusy && IsProbed && IsEditable && IsMaterialSelected);
            RemoveSelectedStagedEditCommand = new RelayCommand(RemoveSelectedStagedEdit, () => !IsBusy && SelectedStagedEdit != null);
            ClearStagedEditsCommand = new RelayCommand(ClearStagedEdits, () => !IsBusy && (_stagedEditHistory.CanUndo || _stagedEditHistory.CanRedo));
            UndoStagedEditCommand = new RelayCommand(() => UndoStagedEdit(), () => !IsBusy && _stagedEditHistory.CanUndo);
            RedoStagedEditCommand = new RelayCommand(() => RedoStagedEdit(), () => !IsBusy && _stagedEditHistory.CanRedo);
            UndoStagedEditAsyncCommand = new AsyncRelayCommand(ct => UndoStagedEditAsync(ct), () => !IsBusy && _stagedEditHistory.CanUndo);
            RedoStagedEditAsyncCommand = new AsyncRelayCommand(ct => RedoStagedEditAsync(ct), () => !IsBusy && _stagedEditHistory.CanRedo);

            PreviewImpactCommand = new AsyncRelayCommand(ct => PreviewImpactAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());
            ExecuteCommitCommand = new AsyncRelayCommand(ct => ExecuteCommitAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());
            RunEndToEndVerificationCommand = new AsyncRelayCommand(ct => RunEndToEndVerificationAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());
            ExecuteNoOpRepackCommand = new AsyncRelayCommand(ct => ExecuteNoOpRepackAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());

            RefreshJournalsCommand = new RelayCommand(RefreshJournals, () => !IsBusy);
            RefreshJournalsAsyncCommand = new AsyncRelayCommand(ct => RefreshJournalsAsync(ct), () => !IsBusy);
            RecoverIncompleteJournalsCommand = new AsyncRelayCommand(ct => RecoverIncompleteJournalsAsync(ct), () => !IsBusy && !string.IsNullOrWhiteSpace(JournalDirectoryPath));
            OpenJournalFolderCommand = new RelayCommand(OpenJournalFolder, () => !string.IsNullOrWhiteSpace(JournalDirectoryPath));
            CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        }

        public event Action? RequestClose;

        public event Action<IReadOnlyList<AssetEditCommand>>? LivePreviewCommandsChanged;

        public IReadOnlyList<AssetEditCommand> GetCurrentStagedCommands() => GetCoalescedCommands();

        public Func<Task<string?>>? PickContainerFileAsync { get; set; }

        public Func<string?, Task<string?>>? PickOutputCopyFileAsync { get; set; }

        public Func<string?, Task<string?>>? PickJournalDirectoryAsync { get; set; }

        public Action<string>? OpenFolderInShell { get; set; }

        public string DialogTitle => "Structured Edit & Transactional Repack Workbench";

        public IReadOnlyList<string> CompressionOptions => CompressionOptionLabels;

        public IReadOnlyList<string> BackupPolicyOptions => BackupPolicyOptionLabels;

        public IReadOnlyList<string> CommitModeOptions => CommitModeOptionLabels;

        public ObservableCollection<EditableObjectEntry> EditableObjects { get; }

        public ObservableCollection<EditableObjectEntry> FilteredEditableObjects { get; }

        public ObservableCollection<CapabilityMatrixRowViewModel> ClassCapabilities { get; }

        public IReadOnlyList<ContainerEditCapabilityMatrix> CapabilityMatrices
        {
            get => _capabilityMatrices;
            private set => SetProperty(ref _capabilityMatrices, value);
        }

        public bool HasClassCapabilities => ClassCapabilities.Count > 0;

        public string CapabilityMatrixSummaryText
        {
            get => _capabilityMatrixSummaryText;
            private set => SetProperty(ref _capabilityMatrixSummaryText, value);
        }

        public IReadOnlyList<UnityFsCompressionMode> SupportedOutputCompressions
        {
            get => _supportedOutputCompressions;
            private set => SetProperty(ref _supportedOutputCompressions, value);
        }

        public string SupportedOutputCompressionsText
        {
            get => _supportedOutputCompressionsText;
            private set => SetProperty(ref _supportedOutputCompressionsText, value);
        }

        public bool IsSelectedCompressionSupported
        {
            get => _isSelectedCompressionSupported;
            private set
            {
                if (SetProperty(ref _isSelectedCompressionSupported, value))
                {
                    OnPropertyChanged(nameof(HasCompressionWarning));
                }
            }
        }

        public bool HasCompressionWarning => IsProbed && !IsSelectedCompressionSupported;

        public string CompressionCompatibilityMessage
        {
            get => _compressionCompatibilityMessage;
            private set => SetProperty(ref _compressionCompatibilityMessage, value);
        }

        public ObservableCollection<EditableFieldRow> EditableFields { get; }

        public ObservableCollection<EditableMaterialColorRow> MaterialColors { get; }

        public ObservableCollection<EditableMaterialFloatRow> MaterialFloats { get; }

        public ObservableCollection<AssetEditValidationIssue> ValidationIssues { get; }

        public ObservableCollection<string> ValidationIssueMessages { get; }

        public ReadOnlyObservableCollection<StagedEditCommandRow> StagedEdits { get; }

        public ObservableCollection<string> PreviewSidecarFiles { get; }

        public ObservableCollection<string> PreviewValidationIssues { get; }

        public ObservableCollection<string> VerificationIssues { get; }

        public ObservableCollection<TransactionJournalRowViewModel> Journals { get; }

        public ObservableCollection<string> RecoveryLogEntries { get; }

        public AsyncRelayCommand BrowseContainerCommand { get; }

        public RelayCommand ProbeContainerCommand { get; }

        public AsyncRelayCommand ProbeContainerAsyncCommand { get; }

        public AsyncRelayCommand BrowseOutputCopyCommand { get; }

        public AsyncRelayCommand BrowseJournalDirectoryCommand { get; }

        public RelayCommand StageEditCommand { get; }
        public RelayCommand StageGraphCommand { get; }
        public ManagedReferenceGraphViewModel? ManagedGraph { get; private set; }
        public bool HasManagedGraph => ManagedGraph != null;

        public RelayCommand StageFieldEditCommand { get; }

        public RelayCommand StageTransformEditCommand { get; }

        public RelayCommand StageTextAssetEditCommand { get; }

        public RelayCommand StageMaterialEditCommand { get; }

        public RelayCommand RemoveSelectedStagedEditCommand { get; }

        public RelayCommand ClearStagedEditsCommand { get; }

        public RelayCommand UndoStagedEditCommand { get; }

        public RelayCommand RedoStagedEditCommand { get; }

        public AsyncRelayCommand UndoStagedEditAsyncCommand { get; }

        public AsyncRelayCommand RedoStagedEditAsyncCommand { get; }

        public AsyncRelayCommand PreviewImpactCommand { get; }

        public AsyncRelayCommand ExecuteCommitCommand { get; }

        public AsyncRelayCommand RunEndToEndVerificationCommand { get; }

        public AsyncRelayCommand ExecuteNoOpRepackCommand { get; }

        public RelayCommand RefreshJournalsCommand { get; }

        public AsyncRelayCommand RefreshJournalsAsyncCommand { get; }

        public AsyncRelayCommand RecoverIncompleteJournalsCommand { get; }

        public RelayCommand OpenJournalFolderCommand { get; }

        public RelayCommand CloseCommand { get; }

        public int SelectedTabIndex
        {
            get => _selectedTabIndex;
            set
            {
                if (SetProperty(ref _selectedTabIndex, value))
                {
                    OnPropertyChanged(nameof(SelectedTabIndexInput));
                    if (value == 2)
                    {
                        RefreshJournals();
                    }
                }
            }
        }

        public int SelectedTabIndexInput
        {
            get => _selectedTabIndex;
            set
            {
                if (SetProperty(ref _selectedTabIndex, value, nameof(SelectedTabIndex)))
                {
                    OnPropertyChanged(nameof(SelectedTabIndexInput));
                    if (value == 2)
                    {
                        _ = RefreshJournalsAsync();
                    }
                }
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public string ContainerFilePath
        {
            get => _containerFilePath;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _containerFilePath, next))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string JournalDirectoryPath
        {
            get => _journalDirectoryPath;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _journalDirectoryPath, next))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string OutputCopyPath
        {
            get => _outputCopyPath;
            set => SetProperty(ref _outputCopyPath, value ?? string.Empty);
        }

        public string StorageKindText
        {
            get => _storageKindText;
            private set => SetProperty(ref _storageKindText, value);
        }

        public string CompressionKindText
        {
            get => _compressionKindText;
            private set => SetProperty(ref _compressionKindText, value);
        }

        public string SupportLevelText
        {
            get => _supportLevelText;
            private set => SetProperty(ref _supportLevelText, value);
        }

        public bool IsEditable
        {
            get => _isEditable;
            private set
            {
                if (SetProperty(ref _isEditable, value))
                {
                    NotifyCommandStates();
                }
            }
        }

        public bool IsProbed
        {
            get => _isProbed;
            private set
            {
                if (SetProperty(ref _isProbed, value))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string SourceSha256
        {
            get => _sourceSha256;
            private set
            {
                if (SetProperty(ref _sourceSha256, value))
                {
                    OnPropertyChanged(nameof(SourceSha256Short));
                }
            }
        }

        public string SourceSha256Short => string.IsNullOrWhiteSpace(_sourceSha256)
            ? "—"
            : (_sourceSha256.Length <= 16 ? _sourceSha256 : _sourceSha256[..16] + "...");

        public long SourceByteLength
        {
            get => _sourceByteLength;
            private set
            {
                if (SetProperty(ref _sourceByteLength, value))
                {
                    OnPropertyChanged(nameof(SourceByteLengthText));
                }
            }
        }

        public string SourceByteLengthText => _sourceByteLength > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{_sourceByteLength:N0} bytes")
            : "—";

        public string ProbeDiagnostics
        {
            get => _probeDiagnostics;
            private set => SetProperty(ref _probeDiagnostics, value);
        }

        public ContainerStorageKind ProbedStorageKind
        {
            get => _probedStorageKind;
            private set => SetProperty(ref _probedStorageKind, value);
        }

        public ContainerCompressionKind ProbedCompressionKind
        {
            get => _probedCompressionKind;
            private set => SetProperty(ref _probedCompressionKind, value);
        }

        public EditSupportLevel ProbedSupportLevel
        {
            get => _probedSupportLevel;
            private set => SetProperty(ref _probedSupportLevel, value);
        }

        public string ObjectFilterText
        {
            get => _objectFilterText;
            set
            {
                string next = value ?? string.Empty;
                CancelPendingObjectFilter();
                bool inputChanged = SetProperty(ref _objectFilterTextInput, next, nameof(ObjectFilterTextInput));
                if (SetProperty(ref _objectFilterText, next) || inputChanged)
                {
                    ApplyObjectFilter();
                }
            }
        }

        public string ObjectFilterTextInput
        {
            get => _objectFilterTextInput;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _objectFilterTextInput, next))
                {
                    return;
                }

                ScheduleDebouncedObjectFilter(next);
            }
        }

        public void FlushPendingObjectFilter()
        {
            CancelPendingObjectFilter();
            if (!string.Equals(_objectFilterText, _objectFilterTextInput, StringComparison.Ordinal))
            {
                _objectFilterText = _objectFilterTextInput;
                OnPropertyChanged(nameof(ObjectFilterText));
            }

            ApplyObjectFilter();
        }

        public EditableObjectEntry? SelectedObject
        {
            get => _selectedObject;
            set
            {
                CancelPendingInspect();
                if (SetProperty(ref _selectedObject, value))
                {
                    OnPropertyChanged(nameof(SelectedObjectAsyncInput));
                    OnPropertyChanged(nameof(HasSelectedObject));
                    OnPropertyChanged(nameof(SelectedObjectHeaderText));
                    LoadSelectedObjectDetails();
                    NotifyCommandStates();
                }
            }
        }

        public EditableObjectEntry? SelectedObjectAsyncInput
        {
            get => _selectedObject;
            set
            {
                if (SetProperty(ref _selectedObject, value, nameof(SelectedObject)))
                {
                    OnPropertyChanged(nameof(SelectedObjectAsyncInput));
                    OnPropertyChanged(nameof(HasSelectedObject));
                    OnPropertyChanged(nameof(SelectedObjectHeaderText));
                    NotifyCommandStates();
                    _ = LoadSelectedObjectDetailsAsync();
                }
            }
        }

        public bool HasSelectedObject => _selectedObject != null;

        public string SelectedObjectHeaderText => _selectedObject == null
            ? "Select an object from the container to inspect and stage structured edits."
            : $"{_selectedObject.DisplayLabel}  [{_selectedObject.SerializedFileName}]  ({_selectedObject.SupportLevelText}, {_selectedObject.TypeTreeBadgeText}, {_selectedObject.ByteSizeText})";

        public EditableFieldRow? SelectedField
        {
            get => _selectedField;
            set => SetProperty(ref _selectedField, value);
        }

        public bool HasEditableFields => EditableFields.Count > 0;

        public bool HasModifiedFields => EditableFields.Any(static f => f.IsModified);

        public bool IsTransformSelected
        {
            get => _isTransformSelected;
            private set
            {
                if (SetProperty(ref _isTransformSelected, value))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string PositionX
        {
            get => _positionX;
            set => SetProperty(ref _positionX, value ?? string.Empty);
        }

        public string PositionY
        {
            get => _positionY;
            set => SetProperty(ref _positionY, value ?? string.Empty);
        }

        public string PositionZ
        {
            get => _positionZ;
            set => SetProperty(ref _positionZ, value ?? string.Empty);
        }

        public string RotationX
        {
            get => _rotationX;
            set => SetProperty(ref _rotationX, value ?? string.Empty);
        }

        public string RotationY
        {
            get => _rotationY;
            set => SetProperty(ref _rotationY, value ?? string.Empty);
        }

        public string RotationZ
        {
            get => _rotationZ;
            set => SetProperty(ref _rotationZ, value ?? string.Empty);
        }

        public string RotationW
        {
            get => _rotationW;
            set => SetProperty(ref _rotationW, value ?? string.Empty);
        }

        public string ScaleX
        {
            get => _scaleX;
            set => SetProperty(ref _scaleX, value ?? string.Empty);
        }

        public string ScaleY
        {
            get => _scaleY;
            set => SetProperty(ref _scaleY, value ?? string.Empty);
        }

        public string ScaleZ
        {
            get => _scaleZ;
            set => SetProperty(ref _scaleZ, value ?? string.Empty);
        }

        public bool IsTextAssetSelected
        {
            get => _isTextAssetSelected;
            private set
            {
                if (SetProperty(ref _isTextAssetSelected, value))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string TextAssetContent
        {
            get => _textAssetContent;
            set => SetProperty(ref _textAssetContent, value ?? string.Empty);
        }

        public bool IsMaterialSelected
        {
            get => _isMaterialSelected;
            private set
            {
                if (SetProperty(ref _isMaterialSelected, value))
                {
                    NotifyCommandStates();
                }
            }
        }

        public string MaterialRenderQueueText
        {
            get => _materialRenderQueueText;
            set => SetProperty(ref _materialRenderQueueText, value ?? string.Empty);
        }

        public bool MaterialEnableInstancing
        {
            get => _materialEnableInstancing;
            set => SetProperty(ref _materialEnableInstancing, value);
        }

        public bool MaterialDoubleSidedGI
        {
            get => _materialDoubleSidedGI;
            set => SetProperty(ref _materialDoubleSidedGI, value);
        }

        public bool HasMaterialColors => MaterialColors.Count > 0;

        public bool HasMaterialFloats => MaterialFloats.Count > 0;

        public bool HasValidationIssues => ValidationIssues.Count > 0;

        public string EditorValidationSummary
        {
            get => _editorValidationSummary;
            private set => SetProperty(ref _editorValidationSummary, value);
        }

        public StagedEditCommandRow? SelectedStagedEdit
        {
            get => _selectedStagedEdit;
            set
            {
                if (SetProperty(ref _selectedStagedEdit, value))
                {
                    RemoveSelectedStagedEditCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public int StagedEditCount => StagedEdits.Count;

        public bool HasStagedEdits => StagedEdits.Count > 0;

        public bool HasNoStagedEdits => StagedEdits.Count == 0;

        public bool IsNoOpRepackMode => StagedEdits.Count == 0;

        public string StagedQueueSummaryText => StagedEdits.Count == 0
            ? "0 staged edit(s) — committing now performs a verified No-Op Repack (re-compresses/verifies container bit-for-bit)."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{StagedEdits.Count} staged edit(s) queued across {GetCoalescedCommands().Select(static c => (c.Target.SerializedFileName, c.Target.PathId)).Distinct().Count()} object(s).");

        public BundleRepackCompressionChoice SelectedCompression
        {
            get => _selectedCompression;
            set
            {
                if (SetProperty(ref _selectedCompression, value))
                {
                    OnPropertyChanged(nameof(SelectedCompressionIndex));
                    RefreshCompressionCompatibility();
                }
            }
        }

        public int SelectedCompressionIndex
        {
            get => (int)_selectedCompression;
            set
            {
                int clamped = Math.Clamp(value, 0, CompressionOptionLabels.Length - 1);
                SelectedCompression = (BundleRepackCompressionChoice)clamped;
            }
        }

        public TransactionBackupMode SelectedBackupMode
        {
            get => _selectedBackupMode;
            set
            {
                if (SetProperty(ref _selectedBackupMode, value))
                {
                    OnPropertyChanged(nameof(SelectedBackupModeIndex));
                }
            }
        }

        public int SelectedBackupModeIndex
        {
            get => (int)_selectedBackupMode;
            set
            {
                int clamped = Math.Clamp(value, 0, 2);
                SelectedBackupMode = (TransactionBackupMode)clamped;
            }
        }

        public StructuredEditCommitMode CommitMode
        {
            get => _commitMode;
            set
            {
                if (SetProperty(ref _commitMode, value))
                {
                    OnPropertyChanged(nameof(SelectedCommitModeIndex));
                    OnPropertyChanged(nameof(IsVerifiedCopyMode));
                    OnPropertyChanged(nameof(IsTransactionalInPlaceMode));
                    OnPropertyChanged(nameof(CommitButtonText));
                }
            }
        }

        public int SelectedCommitModeIndex
        {
            get => (int)_commitMode;
            set
            {
                int clamped = Math.Clamp(value, 0, 1);
                CommitMode = (StructuredEditCommitMode)clamped;
            }
        }

        public bool IsVerifiedCopyMode => _commitMode == StructuredEditCommitMode.VerifiedCopy;

        public bool IsTransactionalInPlaceMode => _commitMode == StructuredEditCommitMode.TransactionalInPlace;

        public string CommitButtonText => _commitMode == StructuredEditCommitMode.VerifiedCopy
            ? (StagedEdits.Count == 0 ? "Write Verified No-Op Copy" : "Write Verified Copy")
            : (StagedEdits.Count == 0 ? "Commit Transactional No-Op In-Place" : "Commit Transactional In-Place");

        public bool ConfirmInPlaceTransaction
        {
            get => _confirmInPlaceTransaction;
            set => SetProperty(ref _confirmInPlaceTransaction, value);
        }

        public bool HasImpactPreview
        {
            get => _hasImpactPreview;
            private set => SetProperty(ref _hasImpactPreview, value);
        }

        public long PreviewSourceByteLength
        {
            get => _previewSourceByteLength;
            private set => SetProperty(ref _previewSourceByteLength, value);
        }

        public long PreviewPatchedByteLength
        {
            get => _previewPatchedByteLength;
            private set => SetProperty(ref _previewPatchedByteLength, value);
        }

        public long PreviewByteSizeDelta
        {
            get => _previewByteSizeDelta;
            private set
            {
                if (SetProperty(ref _previewByteSizeDelta, value))
                {
                    OnPropertyChanged(nameof(PreviewByteDeltaText));
                }
            }
        }

        public string PreviewByteDeltaText => StructuredEditWorkbenchService.FormatByteDelta(_previewByteSizeDelta);

        public int PreviewAffectedObjectCount
        {
            get => _previewAffectedObjectCount;
            private set => SetProperty(ref _previewAffectedObjectCount, value);
        }

        public string PreviewSummaryText
        {
            get => _previewSummaryText;
            private set => SetProperty(ref _previewSummaryText, value);
        }

        public bool HasVerificationReport
        {
            get => _hasVerificationReport;
            private set => SetProperty(ref _hasVerificationReport, value);
        }

        public bool VerificationPassed
        {
            get => _verificationPassed;
            private set
            {
                if (SetProperty(ref _verificationPassed, value))
                {
                    OnPropertyChanged(nameof(VerificationBadgeText));
                }
            }
        }

        public string VerificationBadgeText => !HasVerificationReport
            ? "NOT RUN"
            : (VerificationPassed ? "VERIFIED PASS" : "FAILED");

        public string VerificationSummary
        {
            get => _verificationSummary;
            private set => SetProperty(ref _verificationSummary, value);
        }

        public int TotalObjectsVerified
        {
            get => _totalObjectsVerified;
            private set => SetProperty(ref _totalObjectsVerified, value);
        }

        public int UntouchedObjectsVerified
        {
            get => _untouchedObjectsVerified;
            private set => SetProperty(ref _untouchedObjectsVerified, value);
        }

        public int EditedObjectsVerified
        {
            get => _editedObjectsVerified;
            private set => SetProperty(ref _editedObjectsVerified, value);
        }

        public int UntouchedPPtrsVerified
        {
            get => _untouchedPPtrsVerified;
            private set => SetProperty(ref _untouchedPPtrsVerified, value);
        }

        public int BundleNodesVerified
        {
            get => _bundleNodesVerified;
            private set => SetProperty(ref _bundleNodesVerified, value);
        }

        public bool HasVerificationIssues => VerificationIssues.Count > 0;

        public TransactionStatus? LastTransactionStatus
        {
            get => _lastTransactionStatus;
            private set
            {
                if (SetProperty(ref _lastTransactionStatus, value))
                {
                    OnPropertyChanged(nameof(LastTransactionStatusText));
                }
            }
        }

        public string LastTransactionStatusText => _lastTransactionStatus.HasValue
            ? _lastTransactionStatus.Value.ToString()
            : "—";

        public string LastTransactionId
        {
            get => _lastTransactionId;
            private set => SetProperty(ref _lastTransactionId, value);
        }

        public string LastJournalPath
        {
            get => _lastJournalPath;
            private set => SetProperty(ref _lastJournalPath, value);
        }

        public string LastBackupDirectory
        {
            get => _lastBackupDirectory;
            private set => SetProperty(ref _lastBackupDirectory, value);
        }

        public string LastWrittenOutputPath
        {
            get => _lastWrittenOutputPath;
            private set => SetProperty(ref _lastWrittenOutputPath, value);
        }

        public StructuredEndToEndVerificationReport? LastVisualVerificationReport
        {
            get => _lastVisualVerificationReport;
            private set
            {
                if (SetProperty(ref _lastVisualVerificationReport, value))
                {
                    OnPropertyChanged(nameof(HasVisualVerificationReport));
                    OnPropertyChanged(nameof(VisualVerificationBadgeText));
                }
            }
        }

        public bool HasVisualVerificationReport => _lastVisualVerificationReport != null;

        public string VisualVerificationBadgeText => _lastVisualVerificationReport == null
            ? "NOT RUN"
            : (_lastVisualVerificationReport.Passed ? "PARITY OK" : "DIVERGENCE");

        public string VisualVerificationSummary
        {
            get => _visualVerificationSummary;
            private set => SetProperty(ref _visualVerificationSummary, value);
        }

        public TransactionJournalRowViewModel? SelectedJournal
        {
            get => _selectedJournal;
            set => SetProperty(ref _selectedJournal, value);
        }

        public bool HasNoJournals => Journals.Count == 0;

        public int IncompleteJournalCount
        {
            get => _incompleteJournalCount;
            private set
            {
                if (SetProperty(ref _incompleteJournalCount, value))
                {
                    OnPropertyChanged(nameof(JournalsSummaryText));
                }
            }
        }

        public string JournalsSummaryText => Journals.Count == 0
            ? "No transaction journals found in the journal directory."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{Journals.Count} journal(s) scanned ({IncompleteJournalCount} requiring recovery).");

        public string RecoverySummaryText
        {
            get => _recoverySummaryText;
            private set => SetProperty(ref _recoverySummaryText, value);
        }

        public TransactionRecoveryReport? LastRecoveryReport
        {
            get => _lastRecoveryReport;
            private set => SetProperty(ref _lastRecoveryReport, value);
        }

        public bool ProbeContainer() => ProbeContainer(preloadedManager: null, preserveVerificationState: false);

        public bool ProbeContainer(AssetsManager? preloadedManager) => ProbeContainer(preloadedManager, preserveVerificationState: false);

        public async Task<bool> ProbeContainerAsync(CancellationToken cancellationToken = default)
        {
            if (IsBusy)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(ContainerFilePath))
            {
                return ProbeContainer();
            }

            string candidatePath = ContainerFilePath.Trim();
            IsBusy = true;
            StatusMessage = $"Probing '{StructuredEditWorkbenchService.GetContainerFileName(candidatePath)}' in background...";
            try
            {
                StructuredWorkbenchProbeResult result = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string fullPath = Path.GetFullPath(candidatePath);
                    lock (_readerCacheLock)
                    {
                        var cachedManager = EnsureCachedManagerLocked(fullPath, forceReload: true);
                        cancellationToken.ThrowIfCancellationRequested();
                        return _workbenchService.ProbeContainer(fullPath, OutputCopyPath, cachedManager);
                    }
                }, cancellationToken).ConfigureAwait(true);

                if (_disposed)
                {
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                bool applied = ApplyProbeResult(result, preserveVerificationState: false, useAsyncSelection: true);
                if (applied)
                {
                    await LoadSelectedObjectDetailsAsync(cancellationToken).ConfigureAwait(true);
                    cancellationToken.ThrowIfCancellationRequested();
                    await RefreshJournalsAsync(cancellationToken).ConfigureAwait(true);
                    cancellationToken.ThrowIfCancellationRequested();
                    NotifyCommandStates();
                }

                return applied;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Container probe canceled.";
                return false;
            }
            catch (Exception ex)
            {
                SetUnprobedState($"Failed to probe container: {ex.Message}");
                StatusMessage = ProbeDiagnostics;
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private bool ProbeContainer(AssetsManager? preloadedManager, bool preserveVerificationState)
        {
            StructuredWorkbenchProbeResult result;
            if (preloadedManager == null && !string.IsNullOrWhiteSpace(ContainerFilePath) && File.Exists(ContainerFilePath))
            {
                string fullPath = Path.GetFullPath(ContainerFilePath.Trim());
                lock (_readerCacheLock)
                {
                    AssetsManager? managerToUse = null;
                    try
                    {
                        managerToUse = EnsureCachedManagerLocked(fullPath, forceReload: true);
                    }
                    catch
                    {
                        InvalidateCachedReaderLocked();
                        managerToUse = null;
                    }

                    result = _workbenchService.ProbeContainer(
                        ContainerFilePath,
                        OutputCopyPath,
                        managerToUse);
                }
            }
            else
            {
                result = _workbenchService.ProbeContainer(
                    ContainerFilePath,
                    OutputCopyPath,
                    preloadedManager);
            }

            return ApplyProbeResult(result, preserveVerificationState, useAsyncSelection: false);
        }

        private bool ApplyProbeResult(StructuredWorkbenchProbeResult result, bool preserveVerificationState, bool useAsyncSelection)
        {
            CancelPendingInspect();
            CancelPendingObjectFilter();
            _editableObjects.ReplaceAll(Array.Empty<EditableObjectEntry>());
            _filteredEditableObjects.ReplaceAll(Array.Empty<EditableObjectEntry>());
            _classCapabilities.ReplaceAll(Array.Empty<CapabilityMatrixRowViewModel>());
            CapabilityMatrices = Array.Empty<ContainerEditCapabilityMatrix>();
            ClearSelectedObjectEditorState();
            ClearValidationIssues();

            if (!preserveVerificationState)
            {
                ClearStagedEditsInternal();
            }

            if (result.IsUnprobedError)
            {
                InvalidateCachedReader();
                SetUnprobedState(result.Diagnostics);
                StatusMessage = result.StatusMessage;
                return false;
            }

            ContainerFilePath = result.ResolvedContainerPath;
            OutputCopyPath = result.SuggestedOutputCopyPath;
            _lastContainerProbe = result.ContainerProbe;
            _probedCanRepack = result.CanRepack;
            ProbedStorageKind = result.StorageKind;
            ProbedCompressionKind = result.CompressionKind;
            StorageKindText = result.StorageKind.ToString();
            CompressionKindText = result.CompressionKind.ToString();
            SupportedOutputCompressions = result.SupportedOutputCompressions;
            SupportedOutputCompressionsText = result.SupportedOutputCompressionsText;
            SourceSha256 = result.SourceSha256;
            SourceByteLength = result.SourceByteLength;

            var capRows = new List<CapabilityMatrixRowViewModel>(result.ClassCapabilities.Count);
            foreach (var cap in result.ClassCapabilities)
            {
                capRows.Add(new CapabilityMatrixRowViewModel(cap.SerializedFileName, cap.Entry));
            }
            _classCapabilities.ReplaceAll(capRows);

            CapabilityMatrices = result.CapabilityMatrices;
            CapabilityMatrixSummaryText = result.CapabilityMatrixSummaryText;
            OnPropertyChanged(nameof(HasClassCapabilities));

            var objRows = new List<EditableObjectEntry>(result.Objects.Count);
            foreach (var obj in result.Objects)
            {
                objRows.Add(new EditableObjectEntry(
                    serializedFileName: obj.SerializedFileName,
                    pathId: obj.PathId,
                    classId: obj.ClassId,
                    assetName: obj.AssetName,
                    byteSize: obj.ByteSize,
                    hasTypeTree: obj.HasTypeTree,
                    supportLevel: obj.SupportLevel,
                    supportReason: obj.SupportReason));
            }
            _editableObjects.ReplaceAll(objRows);

            ProbedSupportLevel = result.SupportLevel;
            SupportLevelText = result.SupportLevel.ToString();
            IsEditable = result.IsEditable;
            IsProbed = true;
            RefreshCompressionCompatibility();
            ProbeDiagnostics = result.Diagnostics;

            if (result.Success)
            {
                ApplyObjectFilter();
                EditableObjectEntry? targetSelection = null;
                if (_initialTargetPathId.HasValue)
                {
                    targetSelection = _editableObjects.FirstOrDefault(o =>
                        o.PathId == _initialTargetPathId.Value
                        && (string.IsNullOrWhiteSpace(_initialSerializedFileName)
                            || string.Equals(o.SerializedFileName, _initialSerializedFileName, StringComparison.OrdinalIgnoreCase)));
                }

                var initial = targetSelection ?? _filteredEditableObjects.FirstOrDefault();
                if (useAsyncSelection)
                {
                    if (!ReferenceEquals(_selectedObject, initial))
                    {
                        _selectedObject = initial;
                        OnPropertyChanged(nameof(SelectedObject));
                        OnPropertyChanged(nameof(SelectedObjectAsyncInput));
                        OnPropertyChanged(nameof(HasSelectedObject));
                        OnPropertyChanged(nameof(SelectedObjectHeaderText));
                    }
                }
                else
                {
                    SelectedObject = initial;
                }
            }

            StatusMessage = result.StatusMessage;
            if (!useAsyncSelection)
            {
                RefreshJournals();
            }

            NotifyCommandStates();
            return result.Success;
        }

        public bool StageEdit()
        {
            if (SelectedObject == null)
            {
                SetValidationFailure("NO_OBJECT_SELECTED", "Select an object before staging an edit.");
                return false;
            }

            if (ManagedGraph?.Modified == true) return StageManagedGraph();
            if (IsTransformSelected && HasTransformInputChanges())
            {
                return StageTransformEdit();
            }

            if (IsMaterialSelected && HasMaterialInputChanges())
            {
                return StageMaterialEdit();
            }

            if (IsTextAssetSelected && !string.Equals(_textAssetContent, _originalTextAssetContent, StringComparison.Ordinal))
            {
                return StageTextAssetEdit();
            }

            if (EditableFields.Any(static f => f.IsModified) || SelectedField != null)
            {
                return StageFieldEdit();
            }

            if (IsTransformSelected)
            {
                return StageTransformEdit();
            }

            if (IsMaterialSelected)
            {
                return StageMaterialEdit();
            }

            if (IsTextAssetSelected)
            {
                return StageTextAssetEdit();
            }

            SetValidationFailure("NO_CHANGES", "Modify a field, Transform component, Material property, or TextAsset content before clicking Stage Edit.");
            return false;
        }

        public bool StageManagedGraph()
        {
            ClearValidationIssues();
            if (SelectedObject == null || ManagedGraph?.Modified != true)
            {
                SetValidationFailure("NO_CHANGES", "Edit a node, select another type or rewire a link first.");
                return false;
            }

            if (HasModifiedFields || HasStagedForSelection(AssetEditCommandKind.GenericSerializedField))
            {
                SetValidationFailure("MIXED_GRAPH_EDITS", "Finish or undo field edits on this object before staging its graph.");
                return false;
            }

            try
            {
                return StageManagedGraphCore(SelectedObject, ManagedGraph.Changes());
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException
                or OverflowException or NotSupportedException)
            {
                SetValidationFailure("INVALID_MANAGED_GRAPH", ex.Message);
                return false;
            }
        }

        internal bool StageManagedGraph(ManagedReferenceEditSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ClearValidationIssues();
            if (SelectedObject == null || ManagedGraph == null)
            {
                SetValidationFailure("NO_OBJECT_SELECTED", "Select a managed-reference MonoBehaviour before staging graph edits.");
                return false;
            }

            if (HasModifiedFields || HasStagedForSelection(AssetEditCommandKind.GenericSerializedField))
            {
                SetValidationFailure("MIXED_GRAPH_EDITS", "Finish or undo field edits on this object before staging its graph.");
                return false;
            }

            try
            {
                return StageManagedGraphCore(SelectedObject, spec);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException
                or OverflowException or NotSupportedException)
            {
                SetValidationFailure("INVALID_MANAGED_GRAPH", ex.Message);
                return false;
            }
        }

        private bool StageManagedGraphCore(EditableObjectEntry entry, ManagedReferenceEditSpec spec)
        {
            StructuredCommandStagingResult result = _workbenchService.StageManagedGraph(
                ContainerFilePath,
                entry.SerializedFileName,
                entry.PathId,
                entry.ClassId,
                spec,
                ProbedCompressionKind,
                ProbedStorageKind);

            return EnqueueStagingResult(result);
        }

        private AssetEditCommand? LatestSelectedCommand(AssetEditCommandKind kind) =>
            _stagedEdits.LastOrDefault(row => row.Kind == kind && row.Command.Target.PathId == SelectedObject?.PathId
                && string.Equals(row.Command.Target.SerializedFileName, SelectedObject.SerializedFileName,
                    StringComparison.OrdinalIgnoreCase))?.Command;

        private bool HasStagedForSelection(AssetEditCommandKind kind) => LatestSelectedCommand(kind) != null;

        public bool StageFieldEdit()
        {
            if (SelectedObject == null)
            {
                SetValidationFailure("NO_OBJECT_SELECTED", "Select an object before staging a field edit.");
                return false;
            }

            var modifiedRows = EditableFields.Where(static f => f.IsModified).ToList();
            if (modifiedRows.Count == 0)
            {
                if (SelectedField != null)
                {
                    modifiedRows.Add(SelectedField);
                }
                else
                {
                    SetValidationFailure("NO_FIELD_CHANGES", "Modify at least one TypeTree field before staging.");
                    return false;
                }
            }

            var patches = modifiedRows
                .Select(static r => new GenericSerializedFieldPatch(r.FieldPath, r.CurrentValueText, r.TypeName))
                .ToArray();

            return StageGenericFieldPatchesCore(SelectedObject, patches);
        }

        public bool StageFieldEdit(string fieldPath, string newValueText)
        {
            if (SelectedObject == null)
            {
                SetValidationFailure("NO_OBJECT_SELECTED", "Select an object before staging a field edit.");
                return false;
            }

            var existingRow = EditableFields.FirstOrDefault(f =>
                string.Equals(f.FieldPath, fieldPath?.Trim(), StringComparison.Ordinal));
            if (existingRow != null)
            {
                existingRow.CurrentValueText = newValueText ?? string.Empty;
                SelectedField = existingRow;
            }

            var patch = new GenericSerializedFieldPatch(
                fieldPath ?? string.Empty,
                newValueText ?? string.Empty,
                existingRow?.TypeName);

            return StageGenericFieldPatchesCore(SelectedObject, new[] { patch });
        }

        public bool StageTransformEdit()
        {
            ClearValidationIssues();

            if (SelectedObject == null || !IsTransformSelected)
            {
                SetValidationFailure("TRANSFORM_NOT_SELECTED", "Select a Transform or RectTransform object to stage Transform edits.");
                return false;
            }

            StructuredCommandStagingResult result = _workbenchService.StageTransform(
                ContainerFilePath,
                SelectedObject.SerializedFileName,
                SelectedObject.PathId,
                SelectedObject.ClassId,
                CaptureTransformInput(),
                _originalTransform,
                ProbedCompressionKind,
                ProbedStorageKind);

            return EnqueueStagingResult(result);
        }

        public bool StageTextAssetEdit()
        {
            ClearValidationIssues();

            if (SelectedObject == null || !IsTextAssetSelected)
            {
                SetValidationFailure("TEXTASSET_NOT_SELECTED", "Select a TextAsset object to stage text edits.");
                return false;
            }

            StructuredCommandStagingResult result = _workbenchService.StageTextAsset(
                ContainerFilePath,
                SelectedObject.SerializedFileName,
                SelectedObject.PathId,
                SelectedObject.ClassId,
                TextAssetContent ?? string.Empty,
                ProbedCompressionKind,
                ProbedStorageKind);

            return EnqueueStagingResult(result);
        }

        public bool StageMaterialEdit()
        {
            ClearValidationIssues();

            if (SelectedObject == null || !IsMaterialSelected)
            {
                SetValidationFailure("MATERIAL_NOT_SELECTED", "Select a Material object to stage Material property edits.");
                return false;
            }

            var colorInputs = MaterialColors
                .Select(static r => new StructuredMaterialColorInput(r.PropertyName, r.OriginalColor, r.RText, r.GText, r.BText, r.AText, r.IsModified))
                .ToArray();
            var floatInputs = MaterialFloats
                .Select(static r => new StructuredMaterialFloatInput(r.PropertyName, r.OriginalValue, r.ValueText, r.IsModified))
                .ToArray();

            var input = new StructuredMaterialInput(
                Colors: colorInputs,
                Floats: floatInputs,
                RenderQueueText: MaterialRenderQueueText,
                OriginalRenderQueue: _originalMaterialRenderQueue,
                EnableInstancing: MaterialEnableInstancing,
                OriginalEnableInstancing: _originalMaterialEnableInstancing,
                DoubleSidedGI: MaterialDoubleSidedGI,
                OriginalDoubleSidedGI: _originalMaterialDoubleSidedGI);

            StructuredCommandStagingResult result = _workbenchService.StageMaterialFromInputs(
                ContainerFilePath,
                SelectedObject.SerializedFileName,
                SelectedObject.PathId,
                SelectedObject.ClassId,
                input,
                ProbedCompressionKind,
                ProbedStorageKind);

            return EnqueueStagingResult(result);
        }

        public bool StageMaterialEdit(MaterialEditSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ClearValidationIssues();

            if (SelectedObject == null || !IsMaterialSelected)
            {
                SetValidationFailure("MATERIAL_NOT_SELECTED", "Select a Material object to stage Material property edits.");
                return false;
            }

            StructuredCommandStagingResult result = _workbenchService.StageMaterial(
                ContainerFilePath,
                SelectedObject.SerializedFileName,
                SelectedObject.PathId,
                SelectedObject.ClassId,
                spec,
                ProbedCompressionKind,
                ProbedStorageKind);

            return EnqueueStagingResult(result);
        }

        public void RemoveStagedEdit(StagedEditCommandRow row)
        {
            int index = _stagedEdits.IndexOf(row);
            if (index < 0)
            {
                return;
            }

            _stagedEditHistory.Clear();
            for (int i = 0; i < _stagedEdits.Count; i++)
            {
                if (i != index)
                {
                    _stagedEditHistory.Stage(_stagedEdits[i].Command);
                }
            }

            RemoveStagedEditRow(index);
            NotifyStagedQueueChanged();
            StatusMessage = $"Removed staged edit ({row.KindText} on {row.TargetSummary}).";
        }

        public bool UndoStagedEdit()
        {
            if (IsBusy)
            {
                StatusMessage = "Wait for the current operation to finish before undoing a staged edit.";
                return false;
            }

            if (_stagedEditHistory.Undo() is null)
            {
                StatusMessage = "No staged edit to undo.";
                return false;
            }

            var row = RemoveStagedEditRow(_stagedEdits.Count - 1);
            NotifyStagedQueueChanged();
            StatusMessage = $"Undid staged edit ({row.KindText} on {row.TargetSummary}).";
            return true;
        }

        public bool RedoStagedEdit()
        {
            if (IsBusy)
            {
                StatusMessage = "Wait for the current operation to finish before redoing a staged edit.";
                return false;
            }

            if (_stagedEditHistory.Redo() is not { } command)
            {
                StatusMessage = "No staged edit to redo.";
                return false;
            }

            var row = AddStagedEditRow(command);
            NotifyStagedQueueChanged();
            StatusMessage = $"Restored staged edit ({row.KindText} on {row.TargetSummary}).";
            return true;
        }

        public async Task<bool> UndoStagedEditAsync(CancellationToken cancellationToken = default)
        {
            if (IsBusy)
            {
                StatusMessage = "Wait for the current operation to finish before undoing a staged edit.";
                return false;
            }

            if (_stagedEditHistory.Undo() is null)
            {
                StatusMessage = "No staged edit to undo.";
                return false;
            }

            var row = RemoveStagedEditRow(_stagedEdits.Count - 1);
            await NotifyStagedQueueChangedAsync(cancellationToken).ConfigureAwait(true);
            StatusMessage = $"Undid staged edit ({row.KindText} on {row.TargetSummary}).";
            return true;
        }

        public async Task<bool> RedoStagedEditAsync(CancellationToken cancellationToken = default)
        {
            if (IsBusy)
            {
                StatusMessage = "Wait for the current operation to finish before redoing a staged edit.";
                return false;
            }

            if (_stagedEditHistory.Redo() is not { } command)
            {
                StatusMessage = "No staged edit to redo.";
                return false;
            }

            var row = AddStagedEditRow(command);
            await NotifyStagedQueueChangedAsync(cancellationToken).ConfigureAwait(true);
            StatusMessage = $"Restored staged edit ({row.KindText} on {row.TargetSummary}).";
            return true;
        }

        public void ClearStagedEdits()
        {
            if (!_stagedEditHistory.CanUndo && !_stagedEditHistory.CanRedo)
            {
                return;
            }

            ClearStagedEditsInternal();
            StatusMessage = "Cleared all staged edits.";
        }

        public async Task<bool> PreviewImpactAsync(CancellationToken cancellationToken = default)
        {
            if (!IsProbed || !_workbenchService.TryResolveExistingContainerPath(ContainerFilePath, out string sourcePath))
            {
                PreviewSummaryText = "Probe an existing container before previewing impact.";
                StatusMessage = PreviewSummaryText;
                return false;
            }

            if (!ValidateSelectedCompressionForContainer(out string compressionError))
            {
                HasImpactPreview = false;
                _previewValidationIssues.ReplaceAll(new[] { compressionError });
                PreviewSummaryText = compressionError;
                StatusMessage = compressionError;
                return false;
            }

            IsBusy = true;
            _previewSidecarFiles.ReplaceAll(Array.Empty<string>());
            _previewValidationIssues.ReplaceAll(Array.Empty<string>());

            try
            {
                var coalesced = GetCoalescedCommands();
                UnityFsCompressionMode? targetCompression = ResolveTargetBundleCompression();

                StructuredImpactPreviewResult result = await _workbenchService
                    .PreviewImpactAsync(sourcePath, SourceByteLength, coalesced, StagedEdits.Count, targetCompression, cancellationToken)
                    .ConfigureAwait(true);

                PreviewSourceByteLength = result.SourceByteLength;
                PreviewPatchedByteLength = result.PatchedByteLength;
                PreviewByteSizeDelta = result.ByteSizeDelta;
                PreviewAffectedObjectCount = result.AffectedObjectCount;

                _previewSidecarFiles.ReplaceAll(result.SidecarFiles);
                _previewValidationIssues.ReplaceAll(result.ValidationIssues);

                PreviewSummaryText = result.SummaryText;
                HasImpactPreview = true;
                StatusMessage = PreviewSummaryText;
                return true;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Impact preview canceled.";
                return false;
            }
            catch (Exception ex)
            {
                HasImpactPreview = false;
                _previewValidationIssues.ReplaceAll(new[] { ex.Message });
                PreviewSummaryText = $"Impact preview failed: {ex.Message}";
                StatusMessage = PreviewSummaryText;
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> ExecuteCommitAsync(CancellationToken cancellationToken = default)
        {
            if (!IsProbed || !_workbenchService.TryResolveExistingContainerPath(ContainerFilePath, out _))
            {
                VerificationPassed = false;
                HasVerificationReport = true;
                VerificationSummary = "Cannot commit: probe a valid container first.";
                StatusMessage = VerificationSummary;
                return false;
            }

            if (!ValidateSelectedCompressionForContainer(out string compressionError))
            {
                SetVerificationFailure(compressionError);
                return false;
            }

            if (CommitMode == StructuredEditCommitMode.TransactionalInPlace)
            {
                return await ExecuteTransactionalInPlaceCommitAsync(cancellationToken).ConfigureAwait(true);
            }

            return await ExecuteVerifiedCopyCommitAsync(cancellationToken).ConfigureAwait(true);
        }

        public async Task<StructuredEndToEndVerificationReport?> RunEndToEndVerificationAsync(
            CancellationToken cancellationToken = default)
        {
            if (!IsProbed || !_workbenchService.TryResolveExistingContainerPath(ContainerFilePath, out _))
            {
                VisualVerificationSummary = "Probe a valid container before running end-to-end verification.";
                StatusMessage = VisualVerificationSummary;
                return null;
            }

            if (!ValidateSelectedCompressionForContainer(out string compressionError))
            {
                VisualVerificationSummary = compressionError;
                StatusMessage = compressionError;
                return null;
            }

            bool pathsReady = _workbenchService.TryPrepareEndToEndVerificationPaths(
                ContainerFilePath,
                OutputCopyPath,
                out string sourcePath,
                out string outputPath,
                out string updatedOutputCopyPath,
                out string pathError);
            OutputCopyPath = updatedOutputCopyPath;
            if (!pathsReady)
            {
                VisualVerificationSummary = pathError;
                StatusMessage = VisualVerificationSummary;
                return null;
            }

            IsBusy = true;
            try
            {
                var report = await _workbenchService
                    .RunEndToEndVerificationAsync(sourcePath, outputPath, GetCoalescedCommands(), ResolveTargetBundleCompression(), cancellationToken)
                    .ConfigureAwait(true);

                LastVisualVerificationReport = report;
                VisualVerificationSummary = report.Summary;
                LastWrittenOutputPath = report.OutputCopyPath;
                if (report.RoundTripReport != null)
                {
                    ApplyVerificationReport(report.RoundTripReport);
                }

                StatusMessage = report.Summary;
                return report;
            }
            catch (OperationCanceledException)
            {
                VisualVerificationSummary = "End-to-end verification canceled.";
                StatusMessage = VisualVerificationSummary;
                return null;
            }
            catch (Exception ex)
            {
                LastVisualVerificationReport = null;
                VisualVerificationSummary = $"End-to-end verification failed: {ex.Message}";
                StatusMessage = VisualVerificationSummary;
                return null;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void RefreshJournals()
        {
            CancelPendingJournalRefresh();
            StructuredJournalScanResult scan = _workbenchService.ScanJournals(JournalDirectoryPath);
            ApplyJournalScan(scan);
        }

        public async Task RefreshJournalsAsync(CancellationToken cancellationToken = default)
        {
            CancelPendingJournalRefresh();
            if (_disposed)
            {
                return;
            }

            long generation = Interlocked.Increment(ref _journalGeneration);
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _journalCts = linkedCts;
            var ct = linkedCts.Token;
            string journalDir = JournalDirectoryPath;

            try
            {
                StructuredJournalScanResult scan = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return _workbenchService.ScanJournals(journalDir);
                }, ct).ConfigureAwait(false);

                if (_disposed || generation != Volatile.Read(ref _journalGeneration))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (_disposed || generation != Volatile.Read(ref _journalGeneration))
                    {
                        return;
                    }

                    ApplyJournalScan(scan);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _journalCts, null, linkedCts), linkedCts))
                {
                    linkedCts.Dispose();
                }
            }
        }

        private void ApplyJournalScan(StructuredJournalScanResult scan)
        {
            SelectedJournal = null;
            if (!string.IsNullOrWhiteSpace(scan.ErrorMessage))
            {
                RecoverySummaryText = scan.ErrorMessage;
            }

            var rows = new List<TransactionJournalRowViewModel>(scan.Entries.Count);
            foreach (var entry in scan.Entries)
            {
                rows.Add(new TransactionJournalRowViewModel(
                    transactionId: entry.TransactionId,
                    state: entry.State,
                    createdUtc: entry.CreatedUtc,
                    fileCount: entry.FileCount,
                    needsRecovery: entry.NeedsRecovery,
                    journalPath: entry.JournalPath,
                    failureReason: entry.FailureReason,
                    isCorruptedOrUnreadable: entry.IsCorruptedOrUnreadable));
            }

            _journals.ReplaceAll(rows);
            IncompleteJournalCount = scan.IncompleteCount;
            SelectedJournal = _journals.FirstOrDefault();
            OnPropertyChanged(nameof(HasNoJournals));
            OnPropertyChanged(nameof(JournalsSummaryText));
        }

        public async Task<TransactionRecoveryReport?> RecoverIncompleteJournalsAsync(CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(JournalDirectoryPath))
            {
                RecoverySummaryText = "Journal directory path is empty.";
                StatusMessage = RecoverySummaryText;
                return null;
            }

            IsBusy = true;
            _recoveryLogEntries.ReplaceAll(Array.Empty<string>());

            try
            {
                StructuredJournalRecoveryResult result = await _workbenchService
                    .RecoverIncompleteJournalsAsync(JournalDirectoryPath, cancellationToken)
                    .ConfigureAwait(true);

                LastRecoveryReport = result.Report;
                RecoverySummaryText = result.SummaryText;
                _recoveryLogEntries.ReplaceAll(result.LogEntries);

                await RefreshJournalsAsync(cancellationToken).ConfigureAwait(true);
                StatusMessage = RecoverySummaryText;
                return result.Report;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Journal recovery canceled.";
                return null;
            }
            catch (Exception ex)
            {
                RecoverySummaryText = $"Journal recovery failed: {ex.Message}";
                _recoveryLogEntries.ReplaceAll(new[] { RecoverySummaryText });
                StatusMessage = RecoverySummaryText;
                return null;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelPendingInspect();
            CancelPendingObjectFilter();
            CancelPendingJournalRefresh();
            ManagedGraph?.Dispose();
            ManagedGraph = null;
            InvalidateCachedReader();
            BrowseContainerCommand.Cancel();
            ProbeContainerAsyncCommand.Cancel();
            BrowseOutputCopyCommand.Cancel();
            BrowseJournalDirectoryCommand.Cancel();
            UndoStagedEditAsyncCommand.Cancel();
            RedoStagedEditAsyncCommand.Cancel();
            PreviewImpactCommand.Cancel();
            ExecuteCommitCommand.Cancel();
            RunEndToEndVerificationCommand.Cancel();
            ExecuteNoOpRepackCommand.Cancel();
            RefreshJournalsAsyncCommand.Cancel();
            RecoverIncompleteJournalsCommand.Cancel();
            PickContainerFileAsync = null;
            PickOutputCopyFileAsync = null;
            PickJournalDirectoryAsync = null;
            OpenFolderInShell = null;
        }

        private async Task<bool> ExecuteVerifiedCopyCommitAsync(CancellationToken cancellationToken)
        {
            bool pathsReady = _workbenchService.TryPrepareVerifiedCopyPaths(
                ContainerFilePath,
                OutputCopyPath,
                out string sourcePath,
                out string outputPath,
                out string updatedOutputCopyPath,
                out string pathError);
            OutputCopyPath = updatedOutputCopyPath;
            if (!pathsReady)
            {
                SetVerificationFailure(pathError);
                return false;
            }

            IsBusy = true;
            ResetTransactionResultMetadata();

            try
            {
                StructuredVerifiedCopyResult result = await _workbenchService
                    .ExecuteVerifiedCopyAsync(sourcePath, outputPath, GetCoalescedCommands(), ResolveTargetBundleCompression(), cancellationToken)
                    .ConfigureAwait(true);

                LastWrittenOutputPath = result.OutputPath;
                ApplyVerificationReport(result.Report);
                string outputFileName = StructuredEditWorkbenchService.GetContainerFileName(outputPath);

                if (result.Report.Passed)
                {
                    StatusMessage = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Verified Copy succeeded ({result.AppliedCommandCount} edit(s)): '{outputFileName}' — {result.Report.TotalObjectsVerified} object(s) verified ({result.Report.UntouchedObjectsVerified} untouched bit-identical).");
                    return true;
                }

                StatusMessage = $"Verified Copy wrote '{outputFileName}' but independent round-trip verification FAILED ({result.Report.Issues.Count} issue(s)).";
                return false;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Verified Copy canceled.";
                return false;
            }
            catch (Exception ex)
            {
                SetVerificationFailure($"Verified Copy failed: {ex.Message}");
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task<bool> ExecuteTransactionalInPlaceCommitAsync(CancellationToken cancellationToken)
        {
            if (!ConfirmInPlaceTransaction)
            {
                LastTransactionStatus = null;
                LastJournalPath = string.Empty;
                SetVerificationFailure("Transactional In-Place write blocked: check the explicit confirmation checkbox to allow atomic in-place replacement.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(JournalDirectoryPath))
            {
                SetVerificationFailure("Transactional In-Place write requires a valid Journal Directory path.");
                return false;
            }

            _workbenchService.TryPrepareTransactionalPaths(
                ContainerFilePath,
                JournalDirectoryPath,
                out string sourcePath,
                out string journalDir);
            string expectedSourceSha = SourceSha256;

            if (string.IsNullOrWhiteSpace(expectedSourceSha))
            {
                SetVerificationFailure("Source SHA-256 fingerprint is missing; probe the container before committing in-place.");
                return false;
            }

            IsBusy = true;
            ResetTransactionResultMetadata();

            try
            {
                StructuredTransactionalCommitResult commitResult = await _workbenchService
                    .ExecuteTransactionalInPlaceAsync(
                        sourcePath,
                        journalDir,
                        expectedSourceSha,
                        GetCoalescedCommands(),
                        ResolveTargetBundleCompression(),
                        SelectedBackupMode,
                        cancellationToken)
                    .ConfigureAwait(true);

                TransactionResult txResult = commitResult.TransactionResult;
                LastTransactionStatus = txResult.Status;
                LastTransactionId = txResult.TransactionId;
                LastJournalPath = txResult.JournalPath ?? string.Empty;
                LastBackupDirectory = txResult.BackupTransactionDirectory ?? string.Empty;

                if (commitResult.VerificationReport != null)
                {
                    ApplyVerificationReport(commitResult.VerificationReport);
                }
                else
                {
                    HasVerificationReport = true;
                    VerificationPassed = false;
                    TotalObjectsVerified = 0;
                    UntouchedObjectsVerified = 0;
                    EditedObjectsVerified = 0;
                    UntouchedPPtrsVerified = 0;
                    BundleNodesVerified = 0;
                    VerificationSummary = txResult.FailureReason ?? $"Transaction ended with status {txResult.Status}.";
                    _verificationIssues.ReplaceAll(
                        !string.IsNullOrWhiteSpace(txResult.FailureReason)
                            ? new[] { txResult.FailureReason }
                            : Array.Empty<string>());
                    OnPropertyChanged(nameof(HasVerificationIssues));
                }

                if (txResult.Status == TransactionStatus.Committed)
                {
                    LastWrittenOutputPath = sourcePath;
                    ClearStagedEditsInternal();
                    InvalidateCachedReader();
                    ProbeContainer(preloadedManager: null, preserveVerificationState: true);
                    StatusMessage = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Transactional In-Place commit succeeded (Tx {txResult.TransactionId}): {TotalObjectsVerified} object(s) verified, {UntouchedObjectsVerified} untouched bit-identical.");
                    return true;
                }

                await RefreshJournalsAsync(cancellationToken).ConfigureAwait(true);
                StatusMessage = $"Transaction {txResult.Status}: {txResult.FailureReason}";
                return false;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Transactional In-Place commit canceled.";
                return false;
            }
            catch (Exception ex)
            {
                SetVerificationFailure($"Transactional In-Place commit failed: {ex.Message}");
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ExecuteNoOpRepackAsync(CancellationToken cancellationToken)
        {
            ClearStagedEditsInternal();
            await ExecuteCommitAsync(cancellationToken).ConfigureAwait(true);
        }

        private void ResetTransactionResultMetadata()
        {
            LastTransactionStatus = null;
            LastTransactionId = string.Empty;
            LastJournalPath = string.Empty;
            LastBackupDirectory = string.Empty;
            LastWrittenOutputPath = string.Empty;
        }

        private async Task BrowseContainerAsync()
        {
            if (PickContainerFileAsync == null)
            {
                return;
            }

            string? picked = await PickContainerFileAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                ContainerFilePath = picked;
                await ProbeContainerAsync().ConfigureAwait(true);
            }
        }

        private async Task BrowseOutputCopyAsync()
        {
            if (PickOutputCopyFileAsync == null)
            {
                return;
            }

            string? picked = await PickOutputCopyFileAsync(OutputCopyPath).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                OutputCopyPath = picked;
            }
        }

        private async Task BrowseJournalDirectoryAsync()
        {
            if (PickJournalDirectoryAsync == null)
            {
                return;
            }

            string? picked = await PickJournalDirectoryAsync(JournalDirectoryPath).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                JournalDirectoryPath = picked;
                await RefreshJournalsAsync().ConfigureAwait(true);
            }
        }

        private void OpenJournalFolder()
        {
            if (OpenFolderInShell == null || string.IsNullOrWhiteSpace(JournalDirectoryPath))
            {
                return;
            }

            try
            {
                _workbenchService.EnsureDirectoryExists(JournalDirectoryPath);
                OpenFolderInShell(JournalDirectoryPath);
            }
            catch
            {
            }
        }

        private bool StageGenericFieldPatchesCore(
            EditableObjectEntry entry,
            IReadOnlyList<GenericSerializedFieldPatch> patches)
        {
            ClearValidationIssues();

            if (ManagedGraph?.Modified == true || HasStagedForSelection(AssetEditCommandKind.ModifyManagedReferences))
            {
                SetValidationFailure("MIXED_GRAPH_EDITS", "Finish or undo graph edits on this object before staging fields.");
                return false;
            }

            StructuredCommandStagingResult result = _workbenchService.StageGenericFields(
                ContainerFilePath,
                entry.SerializedFileName,
                entry.PathId,
                entry.ClassId,
                patches,
                ProbedCompressionKind,
                ProbedStorageKind);

            return EnqueueStagingResult(result);
        }

        private bool EnqueueStagingResult(StructuredCommandStagingResult result)
        {
            if (!result.IsValid || result.Command == null)
            {
                ApplyValidationIssues(result.Issues, result.ValidationSummary);
                if (!string.IsNullOrWhiteSpace(result.StatusMessage))
                {
                    StatusMessage = result.StatusMessage;
                }

                return false;
            }

            _stagedEditHistory.Stage(result.Command);
            var row = AddStagedEditRow(result.Command);
            NotifyStagedQueueChanged();
            StatusMessage = $"Staged {result.Command.Kind} on {row.TargetSummary} ({row.FieldPath}).";
            return true;
        }

        private void LoadSelectedObjectDetails()
        {
            ClearSelectedObjectEditorState();
            ClearValidationIssues();

            var entry = _selectedObject;
            if (entry == null)
            {
                return;
            }

            var pending = LatestSelectedCommand(AssetEditCommandKind.ModifyManagedReferences)
                ?.AfterState.TypedValue as ManagedReferenceEditSpec;

            StructuredObjectDetailsResult details = InspectObjectWithCache(
                ContainerFilePath,
                entry.SerializedFileName,
                entry.PathId,
                pending);

            ApplyObjectDetails(details, pending, loadManagedFieldsAsync: false);
        }

        public async Task LoadSelectedObjectDetailsAsync(CancellationToken cancellationToken = default)
        {
            CancelPendingInspect();
            ClearSelectedObjectEditorState();
            ClearValidationIssues();

            var entry = _selectedObject;
            if (_disposed || entry == null)
            {
                return;
            }

            long generation = Interlocked.Increment(ref _inspectGeneration);
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _inspectCts = linkedCts;
            var ct = linkedCts.Token;
            string containerPath = ContainerFilePath;
            var pending = LatestSelectedCommand(AssetEditCommandKind.ModifyManagedReferences)
                ?.AfterState.TypedValue as ManagedReferenceEditSpec;

            try
            {
                StructuredObjectDetailsResult details = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return InspectObjectWithCache(containerPath, entry.SerializedFileName, entry.PathId, pending);
                }, ct).ConfigureAwait(false);

                if (_disposed || generation != Volatile.Read(ref _inspectGeneration))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (_disposed
                        || generation != Volatile.Read(ref _inspectGeneration)
                        || !ReferenceEquals(_selectedObject, entry))
                    {
                        return;
                    }

                    ApplyObjectDetails(details, pending, loadManagedFieldsAsync: true);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _inspectCts, null, linkedCts), linkedCts))
                {
                    linkedCts.Dispose();
                }
            }
        }

        private void ApplyObjectDetails(
            StructuredObjectDetailsResult details,
            ManagedReferenceEditSpec? pending,
            bool loadManagedFieldsAsync)
        {
            if (details.Transform.HasValue)
            {
                _originalTransform = details.Transform.Value;
                PositionX = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Position.X);
                PositionY = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Position.Y);
                PositionZ = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Position.Z);

                RotationX = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Rotation.X);
                RotationY = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Rotation.Y);
                RotationZ = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Rotation.Z);
                RotationW = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Rotation.W);

                ScaleX = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Scale.X);
                ScaleY = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Scale.Y);
                ScaleZ = StructuredEditWorkbenchService.FormatFloat(_originalTransform.Scale.Z);
                IsTransformSelected = true;
            }
            else if (details.TextAssetContent != null)
            {
                _originalTextAssetContent = details.TextAssetContent;
                TextAssetContent = details.TextAssetContent;
                IsTextAssetSelected = true;
            }
            else if (details.Material != null)
            {
                var mat = details.Material;
                _originalMaterialRenderQueue = mat.CustomRenderQueue;
                MaterialRenderQueueText = mat.CustomRenderQueue.ToString(CultureInfo.InvariantCulture);
                _originalMaterialEnableInstancing = mat.EnableInstancingVariants;
                MaterialEnableInstancing = mat.EnableInstancingVariants;
                _originalMaterialDoubleSidedGI = mat.DoubleSidedGI;
                MaterialDoubleSidedGI = mat.DoubleSidedGI;

                var colorRows = new List<EditableMaterialColorRow>(mat.Colors.Count);
                foreach (var kv in mat.Colors)
                {
                    colorRows.Add(new EditableMaterialColorRow(kv.Key, kv.Value, onChanged: OnFieldValueChanged));
                }
                _materialColors.ReplaceAll(colorRows);

                var floatRows = new List<EditableMaterialFloatRow>(mat.Floats.Count);
                foreach (var kv in mat.Floats)
                {
                    floatRows.Add(new EditableMaterialFloatRow(kv.Key, kv.Value, onChanged: OnFieldValueChanged));
                }
                _materialFloats.ReplaceAll(floatRows);

                IsMaterialSelected = true;
                OnPropertyChanged(nameof(HasMaterialColors));
                OnPropertyChanged(nameof(HasMaterialFloats));
            }

            if (details.HasManagedGraph && details.BaseManagedLayout != null && details.PreviewManagedLayout != null)
            {
                ManagedGraph?.Dispose();
                var graph = new ManagedReferenceGraphViewModel(details.PreviewManagedLayout, details.BaseManagedLayout, pending);
                ManagedGraph = graph;
                OnPropertyChanged(nameof(ManagedGraph));
                OnPropertyChanged(nameof(HasManagedGraph));
                if (loadManagedFieldsAsync)
                {
                    _ = graph.BeginLoadSelectedFieldsAsync();
                }
            }

            var fieldRows = new List<EditableFieldRow>(details.Fields.Count);
            foreach (var field in details.Fields)
            {
                fieldRows.Add(new EditableFieldRow(
                    field.FieldPath,
                    field.TypeName,
                    field.ValueText,
                    onChanged: OnFieldValueChanged));
            }
            _editableFields.ReplaceAll(fieldRows);

            SelectedField = _editableFields.FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(details.ErrorMessage))
            {
                EditorValidationSummary = details.ErrorMessage;
            }

            OnPropertyChanged(nameof(HasEditableFields));
            OnPropertyChanged(nameof(HasModifiedFields));
            NotifyCommandStates();
        }

        private void ClearSelectedObjectEditorState()
        {
            ManagedGraph?.Dispose();
            ManagedGraph = null;
            OnPropertyChanged(nameof(ManagedGraph));
            OnPropertyChanged(nameof(HasManagedGraph));
            _editableFields.ReplaceAll(Array.Empty<EditableFieldRow>());
            _materialColors.ReplaceAll(Array.Empty<EditableMaterialColorRow>());
            _materialFloats.ReplaceAll(Array.Empty<EditableMaterialFloatRow>());
            SelectedField = null;
            IsTransformSelected = false;
            IsTextAssetSelected = false;
            IsMaterialSelected = false;
            _originalMaterialRenderQueue = 0;
            MaterialRenderQueueText = "0";
            _originalMaterialEnableInstancing = false;
            MaterialEnableInstancing = false;
            _originalMaterialDoubleSidedGI = false;
            MaterialDoubleSidedGI = false;
            _originalTransform = new StructuredTransformSnapshot(default, new Quaternion(0f, 0f, 0f, 1f), new Vector3(1f, 1f, 1f));
            PositionX = "0";
            PositionY = "0";
            PositionZ = "0";
            RotationX = "0";
            RotationY = "0";
            RotationZ = "0";
            RotationW = "1";
            ScaleX = "1";
            ScaleY = "1";
            ScaleZ = "1";
            _originalTextAssetContent = string.Empty;
            TextAssetContent = string.Empty;
            OnPropertyChanged(nameof(HasEditableFields));
            OnPropertyChanged(nameof(HasModifiedFields));
            OnPropertyChanged(nameof(HasMaterialColors));
            OnPropertyChanged(nameof(HasMaterialFloats));
        }

        private void OnFieldValueChanged()
        {
            OnPropertyChanged(nameof(HasModifiedFields));
            NotifyCommandStates();
        }

        private void ApplyObjectFilter()
        {
            var matched = ComputeFilteredObjects(_editableObjects.ToArray(), _objectFilterText, CancellationToken.None);
            _filteredEditableObjects.ReplaceAll(matched);
        }

        private void ScheduleDebouncedObjectFilter(string filter)
        {
            CancelPendingObjectFilter();
            if (_disposed)
            {
                return;
            }

            long generation = Interlocked.Increment(ref _filterGeneration);
            var cts = new CancellationTokenSource();
            _filterCts = cts;
            var snapshot = _editableObjects.ToArray();
            _ = RunDebouncedObjectFilterAsync(snapshot, filter, generation, cts);
        }

        private async Task RunDebouncedObjectFilterAsync(
            EditableObjectEntry[] snapshot,
            string filter,
            long generation,
            CancellationTokenSource cts)
        {
            var ct = cts.Token;
            try
            {
                await Task.Delay(FilterDebounceMilliseconds, ct).ConfigureAwait(false);
                List<EditableObjectEntry> matched = snapshot.Length >= OffUiFilterThreshold
                    ? await Task.Run(() => ComputeFilteredObjects(snapshot, filter, ct), ct).ConfigureAwait(false)
                    : ComputeFilteredObjects(snapshot, filter, ct);

                if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                    {
                        return;
                    }

                    _objectFilterText = filter;
                    OnPropertyChanged(nameof(ObjectFilterText));
                    _filteredEditableObjects.ReplaceAll(matched);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _filterCts, null, cts), cts))
                {
                    cts.Dispose();
                }
            }
        }

        private static List<EditableObjectEntry> ComputeFilteredObjects(
            IReadOnlyList<EditableObjectEntry> source,
            string rawFilter,
            CancellationToken cancellationToken)
        {
            string filter = (rawFilter ?? string.Empty).Trim();
            var matched = new List<EditableObjectEntry>(filter.Length == 0 ? source.Count : Math.Min(source.Count, 64));
            for (int i = 0; i < source.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = source[i];
                if (filter.Length == 0
                    || item.DisplayLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || item.SerializedFileName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || item.PathIdText.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || item.ClassName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(item);
                }
            }

            return matched;
        }

        private AssetsManager? EnsureCachedManagerLocked(string fullPath, bool forceReload)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            {
                InvalidateCachedReaderLocked();
                return null;
            }

            var info = new FileInfo(fullPath);
            if (!forceReload
                && _cachedAssetsManager != null
                && string.Equals(_cachedContainerPath, fullPath, StringComparison.OrdinalIgnoreCase)
                && _cachedContainerLength == info.Length
                && _cachedContainerLastWriteUtc == info.LastWriteTimeUtc)
            {
                return _cachedAssetsManager;
            }

            InvalidateCachedReaderLocked();

            UnitySplitArchive? split = UnitySplitArchive.IsFragment(fullPath)
                ? UnitySplitArchive.Open(fullPath)
                : null;
            var manager = new AssetsManager
            {
                AutoLoadExternalDependencies = false,
                AutoLoadCatalogDependencies = false,
                ReportInputFailures = true,
                InstanceLogger = new DummyLogger(),
                LazyLoading = false
            };

            try
            {
                string loadPath = split?.LogicalPath ?? fullPath;
                if (SynchronizationContext.Current != null)
                {
                    Task.Run(() => manager.LoadFilesAsync(new[] { loadPath })).GetAwaiter().GetResult();
                }
                else
                {
                    manager.LoadFilesAsync(new[] { loadPath }).GetAwaiter().GetResult();
                }

                _cachedSplitArchive = split;
                _cachedAssetsManager = manager;
                _cachedContainerPath = fullPath;
                _cachedContainerLength = info.Length;
                _cachedContainerLastWriteUtc = info.LastWriteTimeUtc;
                return manager;
            }
            catch
            {
                manager.Dispose();
                split?.Dispose();
                throw;
            }
        }

        private void InvalidateCachedReader()
        {
            lock (_readerCacheLock)
            {
                InvalidateCachedReaderLocked();
            }
        }

        private void InvalidateCachedReaderLocked()
        {
            _cachedAssetsManager?.Dispose();
            _cachedAssetsManager = null;
            _cachedSplitArchive?.Dispose();
            _cachedSplitArchive = null;
            _cachedContainerPath = string.Empty;
            _cachedContainerLength = -1;
            _cachedContainerLastWriteUtc = default;
        }

        private StructuredObjectDetailsResult InspectObjectWithCache(
            string containerFilePath,
            string serializedFileName,
            long pathId,
            ManagedReferenceEditSpec? pendingManagedGraphSpec)
        {
            if (string.IsNullOrWhiteSpace(containerFilePath) || !File.Exists(containerFilePath))
            {
                return new StructuredObjectDetailsResult(
                    ErrorMessage: null,
                    Transform: null,
                    TextAssetContent: null,
                    Material: null,
                    Fields: Array.Empty<StructuredExtractedScalarField>(),
                    BaseManagedLayout: null,
                    PreviewManagedLayout: null,
                    HasManagedGraph: false);
            }

            string fullPath = Path.GetFullPath(containerFilePath);
            lock (_readerCacheLock)
            {
                AssetsManager? manager;
                try
                {
                    manager = EnsureCachedManagerLocked(fullPath, forceReload: false);
                }
                catch (Exception ex)
                {
                    return new StructuredObjectDetailsResult(
                        ErrorMessage: $"Failed to inspect selected object: {ex.Message}",
                        Transform: null,
                        TextAssetContent: null,
                        Material: null,
                        Fields: Array.Empty<StructuredExtractedScalarField>(),
                        BaseManagedLayout: null,
                        PreviewManagedLayout: null,
                        HasManagedGraph: false);
                }

                if (manager == null)
                {
                    return _workbenchService.InspectObject(fullPath, serializedFileName, pathId, pendingManagedGraphSpec);
                }

                SerializedFile? sf = manager.assetsFileList.FirstOrDefault(f =>
                    string.Equals(f.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                    ?? (manager.assetsFileList.Count == 1 ? manager.assetsFileList[0] : null);
                return BuildObjectDetailsFromSerializedFile(sf, pathId, pendingManagedGraphSpec);
            }
        }

        private static StructuredObjectDetailsResult BuildObjectDetailsFromSerializedFile(
            SerializedFile? sf,
            long pathId,
            ManagedReferenceEditSpec? pendingManagedGraphSpec)
        {
            if (sf == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
            {
                return new StructuredObjectDetailsResult(
                    ErrorMessage: null,
                    Transform: null,
                    TextAssetContent: null,
                    Material: null,
                    Fields: Array.Empty<StructuredExtractedScalarField>(),
                    BaseManagedLayout: null,
                    PreviewManagedLayout: null,
                    HasManagedGraph: false);
            }

            StructuredTransformSnapshot? transformSnapshot = null;
            string? textAssetContent = null;
            StructuredMaterialSnapshot? materialSnapshot = null;
            UnityObject? resolvedObj = null;

            if (sf.TryGetObject(pathId, out var obj) && obj != null)
            {
                resolvedObj = obj;
                if (obj is Transform tr)
                {
                    transformSnapshot = new StructuredTransformSnapshot(
                        tr.m_LocalPosition,
                        tr.m_LocalRotation,
                        tr.m_LocalScale);
                }
                else if (obj is TextAsset ta)
                {
                    textAssetContent = ta.m_Script != null ? Encoding.UTF8.GetString(ta.m_Script) : string.Empty;
                }
                else if (obj is Material mat)
                {
                    var colors = new List<KeyValuePair<string, Color>>();
                    if (mat.m_SavedProperties?.m_Colors != null)
                    {
                        foreach (var kv in mat.m_SavedProperties.m_Colors)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key))
                            {
                                colors.Add(new KeyValuePair<string, Color>(kv.Key, kv.Value));
                            }
                        }
                    }

                    var floats = new List<KeyValuePair<string, float>>();
                    if (mat.m_SavedProperties?.m_Floats != null)
                    {
                        foreach (var kv in mat.m_SavedProperties.m_Floats)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key))
                            {
                                floats.Add(new KeyValuePair<string, float>(kv.Key, kv.Value));
                            }
                        }
                    }

                    materialSnapshot = new StructuredMaterialSnapshot(
                        mat.m_CustomRenderQueue,
                        mat.m_EnableInstancingVariants,
                        mat.m_DoubleSidedGI,
                        colors,
                        floats);
                }
            }

            string? errorMessage = null;
            var extracted = new List<StructuredExtractedScalarField>();
            ManagedReferenceEditLayout? baseManagedLayout = null;
            ManagedReferenceEditLayout? previewManagedLayout = null;
            bool hasManagedGraph = false;

            var typeTree = objInfo.serializedType?.m_Type;
            if (typeTree is { m_Nodes.Count: > 0 })
            {
                try
                {
                    using var clonedReader = sf.reader.Clone();
                    var objReader = new ObjectReader(clonedReader, sf, objInfo);
                    objReader.Reset();
                    var parsed = TypeTreeHelper.ReadType(typeTree, objReader);
                    ExtractEditableFields(typeTree, parsed, extracted);
                    var managed = ManagedReferenceEditLayout.Resolve(sf, typeTree, parsed);
                    if (managed != null)
                    {
                        if (resolvedObj is MonoBehaviour)
                        {
                            baseManagedLayout = managed;
                            previewManagedLayout = pendingManagedGraphSpec == null
                                ? managed
                                : ManagedReferenceEditor.Preview(sf, typeTree, parsed, pendingManagedGraphSpec);
                            hasManagedGraph = true;
                        }

                        foreach (var payload in managed.Entries)
                        {
                            var members = payload.Schema.m_Nodes;
                            var ends = TypeTreeHelper.GetNextSiblingTable(members);
                            for (int idx = 1; idx < members.Count; idx++)
                            {
                                if (members[idx].m_Type == "ManagedReferencesRegistry")
                                {
                                    idx = ends[idx] - 1;
                                    continue;
                                }

                                ExtractFieldNode(members, ends, ref idx, payload.Path, payload.Data, extracted, 0);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    errorMessage = $"Could not extract TypeTree fields: {ex.Message}";
                }
            }

            return new StructuredObjectDetailsResult(
                ErrorMessage: errorMessage,
                Transform: transformSnapshot,
                TextAssetContent: textAssetContent,
                Material: materialSnapshot,
                Fields: extracted,
                BaseManagedLayout: baseManagedLayout,
                PreviewManagedLayout: previewManagedLayout,
                HasManagedGraph: hasManagedGraph);
        }

        private static void ExtractEditableFields(TypeTree typeTree, OrderedDictionary root, List<StructuredExtractedScalarField> output)
        {
            var nodes = typeTree.m_Nodes;
            if (nodes.Count <= 1 || root == null)
            {
                return;
            }

            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            for (int i = 1; i < nodes.Count; i++)
            {
                ExtractFieldNode(nodes, nextSibling, ref i, string.Empty, root, output, depth: 0);
            }
        }

        private static void ExtractFieldNode(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ref int i,
            string parentPath,
            OrderedDictionary container,
            List<StructuredExtractedScalarField> output,
            int depth)
        {
            if (depth > 64)
            {
                i = nextSibling[i] - 1;
                return;
            }

            var node = nodes[i];
            int nodeEnd = nextSibling[i];
            string currentPath = string.IsNullOrEmpty(parentPath) ? node.m_Name : $"{parentPath}.{node.m_Name}";

            if (IsPPtrTypeName(node.m_Type))
            {
                if (container.Contains(node.m_Name))
                {
                    string valueText = FormatPPtrFieldValue(container[node.m_Name]);
                    if (!string.IsNullOrWhiteSpace(valueText))
                    {
                        output.Add(new StructuredExtractedScalarField(currentPath, node.m_Type, valueText));
                    }
                }

                i = nodeEnd - 1;
                return;
            }

            if (IsScalarFieldTypeName(node.m_Type))
            {
                if (container.Contains(node.m_Name))
                {
                    output.Add(new StructuredExtractedScalarField(currentPath, node.m_Type, FormatScalarFieldValue(node.m_Type, container[node.m_Name])));
                }

                i = nodeEnd - 1;
                return;
            }

            if (StructuredTypeContractBuilder.IsUnsupportedContainerType(node.m_Type)
                || (StructuredTypeContractBuilder.IsManagedReferenceType(node.m_Type)
                    && !ManagedReferenceEditLayout.IsLink(node.m_Type)))
            {
                i = nodeEnd - 1;
                return;
            }

            if (container.Contains(node.m_Name)
                && StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, i, currentPath, out var atomicContract, out _)
                && atomicContract != null
                && atomicContract.Kind is StructuredContractKind.FlatFloatComposite or StructuredContractKind.CompositeStruct or StructuredContractKind.TypedArray
                && StructuredContractValueCodec.TryFormat(container[node.m_Name], atomicContract, out string atomicText))
            {
                output.Add(new StructuredExtractedScalarField(currentPath, node.m_Type, atomicText));
            }

            if (i + 1 < nodeEnd && nodes[i + 1].m_Type == "Array")
            {
                int arrayEnd = nextSibling[i + 1];
                int elemNodeIdx = i + 3;
                if (elemNodeIdx < arrayEnd && container.Contains(node.m_Name) && container[node.m_Name] is IList list)
                {
                    for (int elem = 0; elem < list.Count; elem++)
                    {
                        string elemPath = string.Create(CultureInfo.InvariantCulture, $"{currentPath}[{elem}]");
                        ExtractFieldArrayElement(nodes, nextSibling, elemNodeIdx, elemPath, list[elem], output, depth + 1);
                    }
                }

                i = nodeEnd - 1;
                return;
            }

            if (container.Contains(node.m_Name) && container[node.m_Name] is OrderedDictionary childDict)
            {
                for (int child = i + 1; child < nodeEnd; child++)
                {
                    ExtractFieldNode(nodes, nextSibling, ref child, currentPath, childDict, output, depth + 1);
                }
            }

            i = nodeEnd - 1;
        }

        private static void ExtractFieldArrayElement(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int elemNodeIdx,
            string elemPath,
            object? elemValue,
            List<StructuredExtractedScalarField> output,
            int depth)
        {
            if (depth > 64)
            {
                return;
            }

            var elemNode = nodes[elemNodeIdx];
            int elemEnd = nextSibling[elemNodeIdx];

            if (IsPPtrTypeName(elemNode.m_Type))
            {
                string valueText = FormatPPtrFieldValue(elemValue);
                if (!string.IsNullOrWhiteSpace(valueText))
                {
                    output.Add(new StructuredExtractedScalarField(elemPath, elemNode.m_Type, valueText));
                }

                return;
            }

            if (IsScalarFieldTypeName(elemNode.m_Type))
            {
                output.Add(new StructuredExtractedScalarField(elemPath, elemNode.m_Type, FormatScalarFieldValue(elemNode.m_Type, elemValue)));
                return;
            }

            if (StructuredTypeContractBuilder.IsUnsupportedContainerType(elemNode.m_Type)
                || (StructuredTypeContractBuilder.IsManagedReferenceType(elemNode.m_Type)
                    && !ManagedReferenceEditLayout.IsLink(elemNode.m_Type)))
            {
                return;
            }

            if (StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, elemNodeIdx, elemPath, out var atomicContract, out _)
                && atomicContract != null
                && atomicContract.Kind is StructuredContractKind.FlatFloatComposite or StructuredContractKind.CompositeStruct or StructuredContractKind.TypedArray
                && StructuredContractValueCodec.TryFormat(elemValue, atomicContract, out string atomicText))
            {
                output.Add(new StructuredExtractedScalarField(elemPath, elemNode.m_Type, atomicText));
            }

            if (elemNodeIdx + 1 < elemEnd && nodes[elemNodeIdx + 1].m_Type == "Array")
            {
                int nestedArrayEnd = nextSibling[elemNodeIdx + 1];
                int nestedElemIdx = elemNodeIdx + 3;
                if (nestedElemIdx < nestedArrayEnd && elemValue is IList nestedList)
                {
                    for (int idx = 0; idx < nestedList.Count; idx++)
                    {
                        string nestedPath = string.Create(CultureInfo.InvariantCulture, $"{elemPath}[{idx}]");
                        ExtractFieldArrayElement(nodes, nextSibling, nestedElemIdx, nestedPath, nestedList[idx], output, depth + 1);
                    }
                }

                return;
            }

            if (elemValue is KeyValuePair<object, object> kvp
                && elemNode.m_Type == "pair"
                && elemNodeIdx + 1 < elemEnd)
            {
                int firstIdx = elemNodeIdx + 1;
                int secondIdx = firstIdx < elemEnd ? nextSibling[firstIdx] : elemEnd;
                if (firstIdx < elemEnd && string.Equals(nodes[firstIdx].m_Name, "first", StringComparison.Ordinal))
                {
                    ExtractFieldArrayElement(nodes, nextSibling, firstIdx, $"{elemPath}.first", kvp.Key, output, depth + 1);
                }

                if (secondIdx < elemEnd && string.Equals(nodes[secondIdx].m_Name, "second", StringComparison.Ordinal))
                {
                    ExtractFieldArrayElement(nodes, nextSibling, secondIdx, $"{elemPath}.second", kvp.Value, output, depth + 1);
                }

                return;
            }

            if (elemValue is OrderedDictionary elemDict)
            {
                for (int child = elemNodeIdx + 1; child < elemEnd; child++)
                {
                    ExtractFieldNode(nodes, nextSibling, ref child, elemPath, elemDict, output, depth + 1);
                }
            }
        }

        private static bool IsPPtrTypeName(string? typeName) =>
            !string.IsNullOrWhiteSpace(typeName)
            && typeName.StartsWith("PPtr<", StringComparison.Ordinal)
            && typeName.EndsWith('>');

        private static string FormatPPtrFieldValue(object? value)
        {
            if (value is not IDictionary dict
                || dict.Count != 2
                || !dict.Contains("m_FileID")
                || !dict.Contains("m_PathID"))
            {
                return string.Empty;
            }

            try
            {
                int fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
                long pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
                return string.Create(CultureInfo.InvariantCulture, $"fileID={fileId},pathID={pathId}");
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsScalarFieldTypeName(string typeName) => typeName is
            "SInt8" or "UInt8" or "char" or
            "short" or "SInt16" or "UInt16" or "unsigned short" or
            "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
            "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
            "float" or "double" or "bool" or "string";

        private static string FormatScalarFieldValue(string fieldType, object? value)
        {
            if (value == null)
            {
                return fieldType == "bool" ? "false" : string.Empty;
            }

            return value switch
            {
                bool b => b ? "true" : "false",
                string s => s,
                char c => c.ToString(),
                float f => f.ToString("G9", CultureInfo.InvariantCulture),
                double d => d.ToString("G17", CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            };
        }

        private void CancelPendingInspect()
        {
            Interlocked.Increment(ref _inspectGeneration);
            CancelAndDisposeCts(ref _inspectCts);
        }

        private void CancelPendingObjectFilter()
        {
            Interlocked.Increment(ref _filterGeneration);
            CancelAndDisposeCts(ref _filterCts);
        }

        private void CancelPendingJournalRefresh()
        {
            Interlocked.Increment(ref _journalGeneration);
            CancelAndDisposeCts(ref _journalCts);
        }

        private static void CancelAndDisposeCts(ref CancellationTokenSource? slot)
        {
            var prev = Interlocked.Exchange(ref slot, null);
            if (prev != null)
            {
                try
                {
                    prev.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    prev.Dispose();
                }
            }
        }

        private Task RunOnUiAsync(Action action)
        {
            if (_uiContext == null || SynchronizationContext.Current == _uiContext)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiContext.Post(_ =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        private void RemoveSelectedStagedEdit()
        {
            if (SelectedStagedEdit != null)
            {
                RemoveStagedEdit(SelectedStagedEdit);
            }
        }

        private StagedEditCommandRow AddStagedEditRow(AssetEditCommand command)
        {
            var row = new StagedEditCommandRow(command, RemoveStagedEdit, () => !IsBusy);
            _stagedEdits.Add(row);
            SelectedStagedEdit = row;
            return row;
        }

        private StagedEditCommandRow RemoveStagedEditRow(int index)
        {
            var row = _stagedEdits[index];
            _stagedEdits.RemoveAt(index);
            if (ReferenceEquals(SelectedStagedEdit, row))
            {
                SelectedStagedEdit = null;
            }

            return row;
        }

        private void ClearStagedEditsInternal()
        {
            _stagedEditHistory.Clear();
            _stagedEdits.Clear();
            SelectedStagedEdit = null;
            NotifyStagedQueueChanged();
        }

        private void NotifyStagedQueueChanged()
        {
            if (ManagedGraph != null && ManagedGraph.Pending !=
                LatestSelectedCommand(AssetEditCommandKind.ModifyManagedReferences)?.AfterState.TypedValue as ManagedReferenceEditSpec)
            {
                long? selected = ManagedGraph.Selected?.Rid;
                LoadSelectedObjectDetails();
                if (ManagedGraph != null)
                {
                    ManagedGraph.Selected = ManagedGraph.Nodes.FirstOrDefault(n => n.Rid == selected)
                        ?? ManagedGraph.Nodes.FirstOrDefault();
                }
            }

            FinalizeStagedQueueChanged();
        }

        private async Task NotifyStagedQueueChangedAsync(CancellationToken cancellationToken)
        {
            if (ManagedGraph != null && ManagedGraph.Pending !=
                LatestSelectedCommand(AssetEditCommandKind.ModifyManagedReferences)?.AfterState.TypedValue as ManagedReferenceEditSpec)
            {
                long? selected = ManagedGraph.Selected?.Rid;
                await LoadSelectedObjectDetailsAsync(cancellationToken).ConfigureAwait(true);
                if (ManagedGraph != null)
                {
                    ManagedGraph.SelectedAsyncInput = ManagedGraph.Nodes.FirstOrDefault(n => n.Rid == selected)
                        ?? ManagedGraph.Nodes.FirstOrDefault();
                }
            }

            FinalizeStagedQueueChanged();
        }

        private void FinalizeStagedQueueChanged()
        {
            if (_stagedEdits.Count == 0)
            {
                ClearValidationIssues();
            }
            else
            {
                var validation = _stagedEdits[^1].Validation;
                ApplyValidationIssues(validation.Issues, validation.ToSummaryString());
            }

            ResetImpactPreview();
            OnPropertyChanged(nameof(StagedEditCount));
            OnPropertyChanged(nameof(HasStagedEdits));
            OnPropertyChanged(nameof(HasNoStagedEdits));
            OnPropertyChanged(nameof(IsNoOpRepackMode));
            OnPropertyChanged(nameof(StagedQueueSummaryText));
            OnPropertyChanged(nameof(CommitButtonText));
            NotifyCommandStates();
            LivePreviewCommandsChanged?.Invoke(GetCoalescedCommands());
        }

        private void ResetImpactPreview()
        {
            HasImpactPreview = false;
            PreviewSourceByteLength = 0;
            PreviewPatchedByteLength = 0;
            PreviewByteSizeDelta = 0;
            PreviewAffectedObjectCount = 0;
            _previewSidecarFiles.ReplaceAll(Array.Empty<string>());
            _previewValidationIssues.ReplaceAll(Array.Empty<string>());
            PreviewSummaryText = "Run Preview Impact to build staged container bytes and inspect byte-size delta and validation results without touching disk.";
        }

        private void SetUnprobedState(string message)
        {
            _lastContainerProbe = null;
            _probedCanRepack = false;
            ProbedStorageKind = ContainerStorageKind.Unknown;
            ProbedCompressionKind = ContainerCompressionKind.Unknown;
            ProbedSupportLevel = EditSupportLevel.ReadOnly;
            StorageKindText = "Not Probed";
            CompressionKindText = "—";
            SupportLevelText = "ReadOnly";
            SupportedOutputCompressions = Array.Empty<UnityFsCompressionMode>();
            SupportedOutputCompressionsText = "—";
            _classCapabilities.ReplaceAll(Array.Empty<CapabilityMatrixRowViewModel>());
            CapabilityMatrices = Array.Empty<ContainerEditCapabilityMatrix>();
            CapabilityMatrixSummaryText = message;
            OnPropertyChanged(nameof(HasClassCapabilities));
            IsEditable = false;
            IsProbed = false;
            SourceSha256 = string.Empty;
            SourceByteLength = 0;
            ProbeDiagnostics = message;
            RefreshCompressionCompatibility();
            NotifyCommandStates();
        }

        private bool ValidateSelectedCompressionForContainer(out string errorMessage) =>
            _workbenchService.ValidateCompressionForContainer(
                _lastContainerProbe,
                ResolveTargetBundleCompression(),
                out errorMessage);

        private void RefreshCompressionCompatibility()
        {
            bool valid = ValidateSelectedCompressionForContainer(out string error);
            IsSelectedCompressionSupported = valid;
            CompressionCompatibilityMessage = valid ? string.Empty : error;
            OnPropertyChanged(nameof(HasCompressionWarning));
        }

        private void ClearValidationIssues()
        {
            _validationIssues.ReplaceAll(Array.Empty<AssetEditValidationIssue>());
            _validationIssueMessages.ReplaceAll(Array.Empty<string>());
            EditorValidationSummary = string.Empty;
            OnPropertyChanged(nameof(HasValidationIssues));
        }

        private void SetValidationFailure(string code, string message, string? fieldPath = null)
        {
            var issue = new AssetEditValidationIssue(code, AssetEditValidationSeverity.Error, message, fieldPath);
            ApplyValidationIssues(new[] { issue }, message);
            StatusMessage = message;
        }

        private void ApplyValidationIssues(IReadOnlyList<AssetEditValidationIssue> issues, string summary)
        {
            _validationIssues.ReplaceAll(issues);
            var messages = new List<string>(issues.Count);
            for (int i = 0; i < issues.Count; i++)
            {
                messages.Add(StructuredEditWorkbenchService.FormatValidationIssue(issues[i]));
            }
            _validationIssueMessages.ReplaceAll(messages);

            EditorValidationSummary = summary ?? string.Empty;
            OnPropertyChanged(nameof(HasValidationIssues));
        }

        private void SetVerificationFailure(string message)
        {
            _verificationIssues.ReplaceAll(new[] { message });
            HasVerificationReport = true;
            VerificationPassed = false;
            TotalObjectsVerified = 0;
            UntouchedObjectsVerified = 0;
            EditedObjectsVerified = 0;
            UntouchedPPtrsVerified = 0;
            BundleNodesVerified = 0;
            VerificationSummary = message;
            StatusMessage = message;
            OnPropertyChanged(nameof(HasVerificationIssues));
        }

        private void ApplyVerificationReport(EditRoundTripVerificationReport report)
        {
            var issues = new List<string>(report.Issues.Count);
            foreach (var issue in report.Issues)
            {
                issues.Add(StructuredEditWorkbenchService.FormatVerificationIssue(issue));
            }
            _verificationIssues.ReplaceAll(issues);

            HasVerificationReport = true;
            VerificationPassed = report.Passed;
            VerificationSummary = report.ToSummaryString();
            TotalObjectsVerified = report.TotalObjectsVerified;
            UntouchedObjectsVerified = report.UntouchedObjectsVerified;
            EditedObjectsVerified = report.EditedObjectsVerified;
            UntouchedPPtrsVerified = report.UntouchedPPtrReferencesVerified;
            BundleNodesVerified = report.BundleDirectoryNodesVerified;
            OnPropertyChanged(nameof(HasVerificationIssues));
        }

        private bool CanRepackOrCommitCurrentContainer() =>
            _probedCanRepack
            && (StagedEdits.Count == 0 || IsEditable);

        private IReadOnlyList<AssetEditCommand> GetCoalescedCommands() => _stagedEditHistory.GetCoalescedCommands();

        private UnityFsCompressionMode? ResolveTargetBundleCompression() => SelectedCompression switch
        {
            BundleRepackCompressionChoice.Preserve => null,
            BundleRepackCompressionChoice.Lz4 => UnityFsCompressionMode.Lz4,
            BundleRepackCompressionChoice.Lz4HC => UnityFsCompressionMode.Lz4HC,
            BundleRepackCompressionChoice.None => UnityFsCompressionMode.None,
            BundleRepackCompressionChoice.Lzma => UnityFsCompressionMode.Lzma,
            BundleRepackCompressionChoice.Zstd => UnityFsCompressionMode.Zstd,
            _ => null
        };

        private StructuredTransformInput CaptureTransformInput() =>
            new(PositionX, PositionY, PositionZ, RotationX, RotationY, RotationZ, RotationW, ScaleX, ScaleY, ScaleZ);

        private bool HasMaterialInputChanges()
        {
            if (MaterialColors.Any(static c => c.IsModified) || MaterialFloats.Any(static f => f.IsModified))
            {
                return true;
            }

            if (MaterialEnableInstancing != _originalMaterialEnableInstancing
                || MaterialDoubleSidedGI != _originalMaterialDoubleSidedGI)
            {
                return true;
            }

            return !int.TryParse((MaterialRenderQueueText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int q)
                || q != _originalMaterialRenderQueue;
        }

        private bool HasTransformInputChanges() =>
            StructuredEditWorkbenchService.HasTransformInputChanges(CaptureTransformInput(), _originalTransform);

        private void NotifyCommandStates()
        {
            BrowseContainerCommand.NotifyCanExecuteChanged();
            ProbeContainerCommand.NotifyCanExecuteChanged();
            ProbeContainerAsyncCommand.NotifyCanExecuteChanged();
            BrowseOutputCopyCommand.NotifyCanExecuteChanged();
            BrowseJournalDirectoryCommand.NotifyCanExecuteChanged();
            StageEditCommand.NotifyCanExecuteChanged();
            StageGraphCommand.NotifyCanExecuteChanged();
            StageFieldEditCommand.NotifyCanExecuteChanged();
            StageTransformEditCommand.NotifyCanExecuteChanged();
            StageTextAssetEditCommand.NotifyCanExecuteChanged();
            StageMaterialEditCommand.NotifyCanExecuteChanged();
            RemoveSelectedStagedEditCommand.NotifyCanExecuteChanged();
            ClearStagedEditsCommand.NotifyCanExecuteChanged();
            UndoStagedEditCommand.NotifyCanExecuteChanged();
            RedoStagedEditCommand.NotifyCanExecuteChanged();
            UndoStagedEditAsyncCommand.NotifyCanExecuteChanged();
            RedoStagedEditAsyncCommand.NotifyCanExecuteChanged();
            PreviewImpactCommand.NotifyCanExecuteChanged();
            ExecuteCommitCommand.NotifyCanExecuteChanged();
            RunEndToEndVerificationCommand.NotifyCanExecuteChanged();
            ExecuteNoOpRepackCommand.NotifyCanExecuteChanged();
            RefreshJournalsCommand.NotifyCanExecuteChanged();
            RefreshJournalsAsyncCommand.NotifyCanExecuteChanged();
            RecoverIncompleteJournalsCommand.NotifyCanExecuteChanged();
            OpenJournalFolderCommand.NotifyCanExecuteChanged();

            foreach (var row in StagedEdits)
            {
                row.RemoveCommand.NotifyCanExecuteChanged();
            }
        }
    }
}
