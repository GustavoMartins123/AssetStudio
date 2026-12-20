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
using AssetStudio.Editing;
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
            || BitConverter.SingleToInt32Bits(parsed.R) != BitConverter.SingleToInt32Bits(OriginalColor.R)
            || BitConverter.SingleToInt32Bits(parsed.G) != BitConverter.SingleToInt32Bits(OriginalColor.G)
            || BitConverter.SingleToInt32Bits(parsed.B) != BitConverter.SingleToInt32Bits(OriginalColor.B)
            || BitConverter.SingleToInt32Bits(parsed.A) != BitConverter.SingleToInt32Bits(OriginalColor.A);

        public string ModifiedBadgeText => IsModified ? "Modified" : string.Empty;

        public bool TryParseColor(out Color color)
        {
            if (float.TryParse(_rText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
                && float.TryParse(_gText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
                && float.TryParse(_bText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float b)
                && float.TryParse(_aText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float a)
                && float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a))
            {
                color = new Color(r, g, b, a);
                return true;
            }

            color = default;
            return false;
        }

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
            || BitConverter.SingleToInt32Bits(parsed) != BitConverter.SingleToInt32Bits(OriginalValue);

        public string ModifiedBadgeText => IsModified ? "Modified" : string.Empty;

        public bool TryParseFloat(out float value)
        {
            if (float.TryParse(_valueText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && float.IsFinite(value))
            {
                return true;
            }

            value = 0f;
            return false;
        }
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

        private readonly AssetEditCapabilityRegistry _capabilityRegistry;
        private readonly long? _initialTargetPathId;
        private readonly string? _initialSerializedFileName;

        private bool _disposed;
        private int _selectedTabIndex;
        private bool _isBusy;
        private string _statusMessage = "Select a Unity SerializedFile (.assets), UnityFS, legacy UnityWeb/UnityRaw bundle, or .split0 archive and click Probe Container.";

        // Container & Capability Probe state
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

        // Object & Field / Transform / TextAsset Editor state
        private string _objectFilterText = string.Empty;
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
        private Vector3 _originalPosition;
        private Quaternion _originalRotation = new(0f, 0f, 0f, 1f);
        private Vector3 _originalScale = new(1f, 1f, 1f);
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

        // Staged edits queue
        private readonly AssetEditCommandHistory _stagedEditHistory = new();
        private readonly ObservableCollection<StagedEditCommandRow> _stagedEdits = new();
        private StagedEditCommandRow? _selectedStagedEdit;

        // Commit options & impact preview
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

        // Post-write verification & transaction results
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

        // Journals & recovery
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
        {
            _capabilityRegistry = capabilityRegistry ?? AssetEditCapabilityRegistry.Default;
            _initialTargetPathId = initialTargetPathId;
            _initialSerializedFileName = string.IsNullOrWhiteSpace(initialSerializedFileName)
                ? null
                : initialSerializedFileName.Trim();

            _journalDirectoryPath = string.IsNullOrWhiteSpace(journalDirectoryPath)
                ? Path.Combine(DecryptionHelper.GetUserDataDirectory(), "EditTransactions")
                : journalDirectoryPath.Trim();

            if (!string.IsNullOrWhiteSpace(initialContainerFilePath))
            {
                _containerFilePath = initialContainerFilePath.Trim();
            }

            EditableObjects = new ObservableCollection<EditableObjectEntry>();
            FilteredEditableObjects = new ObservableCollection<EditableObjectEntry>();
            ClassCapabilities = new ObservableCollection<CapabilityMatrixRowViewModel>();
            EditableFields = new ObservableCollection<EditableFieldRow>();
            MaterialColors = new ObservableCollection<EditableMaterialColorRow>();
            MaterialFloats = new ObservableCollection<EditableMaterialFloatRow>();
            ValidationIssues = new ObservableCollection<AssetEditValidationIssue>();
            ValidationIssueMessages = new ObservableCollection<string>();
            StagedEdits = new ReadOnlyObservableCollection<StagedEditCommandRow>(_stagedEdits);
            PreviewSidecarFiles = new ObservableCollection<string>();
            PreviewValidationIssues = new ObservableCollection<string>();
            VerificationIssues = new ObservableCollection<string>();
            Journals = new ObservableCollection<TransactionJournalRowViewModel>();
            RecoveryLogEntries = new ObservableCollection<string>();

            BrowseContainerCommand = new AsyncRelayCommand(BrowseContainerAsync, () => !IsBusy);
            ProbeContainerCommand = new RelayCommand(() => ProbeContainer(), () => !IsBusy && !string.IsNullOrWhiteSpace(ContainerFilePath));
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

            PreviewImpactCommand = new AsyncRelayCommand(ct => PreviewImpactAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());
            ExecuteCommitCommand = new AsyncRelayCommand(ct => ExecuteCommitAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());
            RunEndToEndVerificationCommand = new AsyncRelayCommand(ct => RunEndToEndVerificationAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());
            ExecuteNoOpRepackCommand = new AsyncRelayCommand(ct => ExecuteNoOpRepackAsync(ct), () => !IsBusy && IsProbed && CanRepackOrCommitCurrentContainer());

            RefreshJournalsCommand = new RelayCommand(RefreshJournals, () => !IsBusy);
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

        public AsyncRelayCommand PreviewImpactCommand { get; }

        public AsyncRelayCommand ExecuteCommitCommand { get; }

        public AsyncRelayCommand RunEndToEndVerificationCommand { get; }

        public AsyncRelayCommand ExecuteNoOpRepackCommand { get; }

        public RelayCommand RefreshJournalsCommand { get; }

        public AsyncRelayCommand RecoverIncompleteJournalsCommand { get; }

        public RelayCommand OpenJournalFolderCommand { get; }

        public RelayCommand CloseCommand { get; }

        public int SelectedTabIndex
        {
            get => _selectedTabIndex;
            set
            {
                if (SetProperty(ref _selectedTabIndex, value) && value == 2)
                {
                    RefreshJournals();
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
                if (SetProperty(ref _objectFilterText, value ?? string.Empty))
                {
                    ApplyObjectFilter();
                }
            }
        }

        public EditableObjectEntry? SelectedObject
        {
            get => _selectedObject;
            set
            {
                if (SetProperty(ref _selectedObject, value))
                {
                    OnPropertyChanged(nameof(HasSelectedObject));
                    OnPropertyChanged(nameof(SelectedObjectHeaderText));
                    LoadSelectedObjectDetails();
                    NotifyCommandStates();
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

        public string PreviewByteDeltaText => _previewByteSizeDelta >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"+{_previewByteSizeDelta:N0} B")
            : string.Create(CultureInfo.InvariantCulture, $"{_previewByteSizeDelta:N0} B");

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
            StatusMessage = $"Probing '{Path.GetFileName(candidatePath)}' in background...";
            AssetsManager? preloaded = null;
            UnitySplitArchive? split = null;
            try
            {
                preloaded = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string full = Path.GetFullPath(candidatePath);
                    if (!File.Exists(full))
                    {
                        return null;
                    }

                    var mgr = CreateIsolatedAssetsManager();
                    if (UnitySplitArchive.IsFragment(full)) split = UnitySplitArchive.Open(full);
                    mgr.LoadFiles(split?.LogicalPath ?? full);
                    return mgr;
                }, cancellationToken).ConfigureAwait(true);

                return ProbeContainer(preloaded, preserveVerificationState: false, split);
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
                preloaded?.Dispose();
                split?.Dispose();
                IsBusy = false;
            }
        }

        private bool ProbeContainer(AssetsManager? preloadedManager, bool preserveVerificationState, UnitySplitArchive? preloadedSplit = null)
        {
            EditableObjects.Clear();
            FilteredEditableObjects.Clear();
            ClassCapabilities.Clear();
            CapabilityMatrices = Array.Empty<ContainerEditCapabilityMatrix>();
            ClearSelectedObjectEditorState();
            ClearValidationIssues();

            if (!preserveVerificationState)
            {
                ClearStagedEditsInternal();
            }

            if (string.IsNullOrWhiteSpace(ContainerFilePath))
            {
                SetUnprobedState("Container file path is empty.");
                StatusMessage = ProbeDiagnostics;
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(ContainerFilePath.Trim());
            }
            catch (Exception ex)
            {
                SetUnprobedState($"Invalid container path: {ex.Message}");
                StatusMessage = ProbeDiagnostics;
                return false;
            }

            if (!File.Exists(fullPath))
            {
                SetUnprobedState($"Container file does not exist on disk: '{fullPath}'.");
                StatusMessage = ProbeDiagnostics;
                return false;
            }

            using var ownedSplit = preloadedSplit == null && UnitySplitArchive.IsFragment(fullPath)
                ? UnitySplitArchive.Open(fullPath) : null;
            var split = preloadedSplit ?? ownedSplit;
            if (split != null) fullPath = split.FirstPart;
            ContainerFilePath = fullPath;
            var probe = split == null ? AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullPath) : split.Probe();
            _lastContainerProbe = probe;
            _probedCanRepack = probe.CanRepack;
            ProbedStorageKind = probe.StorageKind;
            ProbedCompressionKind = probe.CompressionKind;
            StorageKindText = probe.StorageKind.ToString();
            CompressionKindText = probe.CompressionKind.ToString();
            SupportedOutputCompressions = probe.SupportedOutputCompressions;
            SupportedOutputCompressionsText = probe.SupportedOutputCompressions.Count > 0
                ? string.Join(", ", probe.SupportedOutputCompressions)
                : "None (ReadOnly)";

            if (split != null)
            {
                SourceSha256 = split.Sha256;
                SourceByteLength = split.Length;
            }
            else
            {
                var fingerprint = AssetEditTransaction.CaptureFileFingerprint(fullPath);
                SourceSha256 = fingerprint.Sha256 ?? string.Empty;
                SourceByteLength = fingerprint.Length;
            }

            if (string.IsNullOrWhiteSpace(OutputCopyPath) || string.Equals(Path.GetFullPath(OutputCopyPath), fullPath, SafePathValidator.PathComparison))
            {
                OutputCopyPath = BuildDefaultOutputCopyPath(fullPath);
            }

            bool storageWritable = probe.CanRepack;

            var diagnostics = new List<string> { probe.DiagnosticReason };
            if (!string.IsNullOrWhiteSpace(probe.ReEncryptProfileId))
            {
                diagnostics.Add($"Reversible encryption profile: {probe.ReEncryptProfileId}.");
            }

            AssetsManager? ownedManager = null;
            try
            {
                AssetsManager activeManager;
                if (preloadedManager != null && preloadedManager.assetsFileList.Count > 0)
                {
                    activeManager = preloadedManager;
                }
                else
                {
                    ownedManager = CreateIsolatedAssetsManager();
                    LoadWorkbenchFile(ownedManager, split?.LogicalPath ?? fullPath);
                    activeManager = ownedManager;
                }

                var matchingFiles = ResolveSerializedFilesForContainer(activeManager, split?.LogicalPath ?? fullPath);
                if (matchingFiles.Count == 0)
                {
                    PopulateFallbackCapabilityMatrix(probe);
                    ProbedSupportLevel = EditSupportLevel.ReadOnly;
                    SupportLevelText = EditSupportLevel.ReadOnly.ToString();
                    IsEditable = false;
                    IsProbed = true;
                    RefreshCompressionCompatibility();
                    diagnostics.Add("No SerializedFiles could be loaded from the container.");
                    ProbeDiagnostics = string.Join(" ", diagnostics);
                    StatusMessage = ProbeDiagnostics;
                    RefreshJournals();
                    return false;
                }

                bool anySupported = false;
                bool anyExperimental = false;
                string? firstReadOnlyReason = null;
                var builtMatrices = new List<ContainerEditCapabilityMatrix>(matchingFiles.Count);

                foreach (var sf in matchingFiles)
                {
                    string sfName = sf.fileName ?? Path.GetFileName(fullPath);
                    ContainerEditCapabilityMatrix matrix = _capabilityRegistry.BuildContainerMatrix(sf, probe);
                    builtMatrices.Add(matrix);
                    foreach (AssetClassCapabilityEntry classCap in matrix.ClassCapabilities)
                    {
                        ClassCapabilities.Add(new CapabilityMatrixRowViewModel(sfName, classCap));
                    }

                    foreach (var objInfo in sf.m_Objects)
                    {
                        var assessment = _capabilityRegistry.AssessSerializedFileObject(
                            sf,
                            objInfo,
                            commandKind: null,
                            compressionKind: probe.CompressionKind,
                            storageKind: probe.StorageKind);

                        if (assessment.SupportLevel == EditSupportLevel.Supported)
                        {
                            anySupported = true;
                        }
                        else if (assessment.SupportLevel == EditSupportLevel.Experimental)
                        {
                            anyExperimental = true;
                        }
                        else if (firstReadOnlyReason == null)
                        {
                            firstReadOnlyReason = assessment.Reason;
                        }

                        string assetName = ResolveObjectDisplayName(sf, objInfo);
                        bool hasTypeTree = objInfo.serializedType?.m_Type is { m_Nodes.Count: > 0 };

                        EditableObjects.Add(new EditableObjectEntry(
                            serializedFileName: sfName,
                            pathId: objInfo.m_PathID,
                            classId: (ClassIDType)objInfo.classID,
                            assetName: assetName,
                            byteSize: objInfo.byteSize,
                            hasTypeTree: hasTypeTree,
                            supportLevel: assessment.SupportLevel,
                            supportReason: assessment.Reason));
                    }
                }

                CapabilityMatrices = builtMatrices.AsReadOnly();
                UpdateCapabilityMatrixSummary(builtMatrices);

                if (!storageWritable)
                {
                    ProbedSupportLevel = EditSupportLevel.ReadOnly;
                    IsEditable = false;
                }
                else if (anySupported)
                {
                    ProbedSupportLevel = EditSupportLevel.Supported;
                    IsEditable = true;
                }
                else if (anyExperimental)
                {
                    ProbedSupportLevel = EditSupportLevel.Experimental;
                    IsEditable = true;
                }
                else
                {
                    ProbedSupportLevel = EditSupportLevel.ReadOnly;
                    IsEditable = false;
                    if (!string.IsNullOrWhiteSpace(firstReadOnlyReason))
                    {
                        diagnostics.Add(firstReadOnlyReason);
                    }
                }

                SupportLevelText = ProbedSupportLevel.ToString();
                IsProbed = true;
                RefreshCompressionCompatibility();
                diagnostics.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Loaded {matchingFiles.Count} SerializedFile(s), {EditableObjects.Count} object(s)."));
                ProbeDiagnostics = string.Join(" ", diagnostics);
                ApplyObjectFilter();

                EditableObjectEntry? targetSelection = null;
                if (_initialTargetPathId.HasValue)
                {
                    targetSelection = EditableObjects.FirstOrDefault(o =>
                        o.PathId == _initialTargetPathId.Value
                        && (string.IsNullOrWhiteSpace(_initialSerializedFileName)
                            || string.Equals(o.SerializedFileName, _initialSerializedFileName, StringComparison.OrdinalIgnoreCase)));
                }

                SelectedObject = targetSelection ?? FilteredEditableObjects.FirstOrDefault();
                StatusMessage = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Probed '{Path.GetFileName(fullPath)}': {StorageKindText} ({CompressionKindText}), {SupportLevelText}, {EditableObjects.Count} object(s).");
                RefreshJournals();
                NotifyCommandStates();
                return true;
            }
            catch (Exception ex)
            {
                PopulateFallbackCapabilityMatrix(probe);
                ProbedSupportLevel = EditSupportLevel.ReadOnly;
                SupportLevelText = EditSupportLevel.ReadOnly.ToString();
                IsEditable = false;
                IsProbed = true;
                RefreshCompressionCompatibility();
                diagnostics.Add($"Failed to inspect container: {ex.Message}");
                ProbeDiagnostics = string.Join(" ", diagnostics);
                StatusMessage = ProbeDiagnostics;
                NotifyCommandStates();
                return false;
            }
            finally
            {
                ownedManager?.Dispose();
            }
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
            return WithIsolatedSelectedObject(entry, (sf, _, obj) =>
            {
                if (obj is not MonoBehaviour mono) throw new InvalidDataException("A MonoBehaviour is required.");
                var command = AssetEditCommand.CreateModifyManagedReferences(mono, spec, ContainerFilePath);
                return ValidateAndEnqueueCommand(command, mono, sf);
            });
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

            var parseIssues = new List<AssetEditValidationIssue>();
            bool posXOk = TryParseTransformFloat(PositionX, "m_LocalPosition.x", parseIssues, out float px);
            bool posYOk = TryParseTransformFloat(PositionY, "m_LocalPosition.y", parseIssues, out float py);
            bool posZOk = TryParseTransformFloat(PositionZ, "m_LocalPosition.z", parseIssues, out float pz);

            bool rotXOk = TryParseTransformFloat(RotationX, "m_LocalRotation.x", parseIssues, out float rx);
            bool rotYOk = TryParseTransformFloat(RotationY, "m_LocalRotation.y", parseIssues, out float ry);
            bool rotZOk = TryParseTransformFloat(RotationZ, "m_LocalRotation.z", parseIssues, out float rz);
            bool rotWOk = TryParseTransformFloat(RotationW, "m_LocalRotation.w", parseIssues, out float rw);

            bool sclXOk = TryParseTransformFloat(ScaleX, "m_LocalScale.x", parseIssues, out float sx);
            bool sclYOk = TryParseTransformFloat(ScaleY, "m_LocalScale.y", parseIssues, out float sy);
            bool sclZOk = TryParseTransformFloat(ScaleZ, "m_LocalScale.z", parseIssues, out float sz);

            if (parseIssues.Count > 0 || !posXOk || !posYOk || !posZOk || !rotXOk || !rotYOk || !rotZOk || !rotWOk || !sclXOk || !sclYOk || !sclZOk)
            {
                ApplyValidationIssues(parseIssues, "Transform validation failed.");
                return false;
            }

            var newPos = new Vector3(px, py, pz);
            var newRot = new Quaternion(rx, ry, rz, rw);
            var newScale = new Vector3(sx, sy, sz);

            bool posChanged = !Vector3BitEqual(newPos, _originalPosition);
            bool rotChanged = !QuaternionBitEqual(newRot, _originalRotation);
            bool scaleChanged = !Vector3BitEqual(newScale, _originalScale);

            var spec = new TransformEditSpec
            {
                LocalPosition = posChanged ? newPos : (!rotChanged && !scaleChanged ? newPos : null),
                LocalRotation = rotChanged ? newRot : null,
                LocalScale = scaleChanged ? newScale : null
            };

            return WithIsolatedSelectedObject(SelectedObject, (sf, _, obj) =>
            {
                if (obj is not Transform transform)
                {
                    SetValidationFailure("TYPE_MISMATCH", $"Expected Transform object at PathID {SelectedObject.PathId}, found {obj.type}.");
                    return false;
                }

                var command = AssetEditCommand.CreateModifyTransform(
                    transform,
                    spec,
                    containerFilePath: ContainerFilePath);

                return ValidateAndEnqueueCommand(command, transform, sf);
            });
        }

        public bool StageTextAssetEdit()
        {
            ClearValidationIssues();

            if (SelectedObject == null || !IsTextAssetSelected)
            {
                SetValidationFailure("TEXTASSET_NOT_SELECTED", "Select a TextAsset object to stage text edits.");
                return false;
            }

            return WithIsolatedSelectedObject(SelectedObject, (sf, _, obj) =>
            {
                if (obj is not TextAsset textAsset)
                {
                    SetValidationFailure("TYPE_MISMATCH", $"Expected TextAsset object at PathID {SelectedObject.PathId}, found {obj.type}.");
                    return false;
                }

                var command = AssetEditCommand.CreateReplaceTextAsset(
                    textAsset,
                    TextAssetContent ?? string.Empty,
                    containerFilePath: ContainerFilePath);

                return ValidateAndEnqueueCommand(command, textAsset, sf);
            });
        }

        public bool StageMaterialEdit()
        {
            ClearValidationIssues();

            if (SelectedObject == null || !IsMaterialSelected)
            {
                SetValidationFailure("MATERIAL_NOT_SELECTED", "Select a Material object to stage Material property edits.");
                return false;
            }

            var parseIssues = new List<AssetEditValidationIssue>();
            Dictionary<string, Color>? colors = null;
            foreach (var row in MaterialColors)
            {
                if (!row.IsModified)
                {
                    continue;
                }

                if (!row.TryParseColor(out var color))
                {
                    parseIssues.Add(new AssetEditValidationIssue(
                        "INVALID_MATERIAL_COLOR",
                        AssetEditValidationSeverity.Error,
                        $"Invalid RGBA values for Material color '{row.PropertyName}'.",
                        $"m_SavedProperties.m_Colors.{row.PropertyName}"));
                    continue;
                }

                colors ??= new Dictionary<string, Color>(StringComparer.Ordinal);
                colors[row.PropertyName] = color;
            }

            Dictionary<string, float>? floats = null;
            foreach (var row in MaterialFloats)
            {
                if (!row.IsModified)
                {
                    continue;
                }

                if (!row.TryParseFloat(out float value))
                {
                    parseIssues.Add(new AssetEditValidationIssue(
                        "INVALID_MATERIAL_FLOAT",
                        AssetEditValidationSeverity.Error,
                        $"Invalid floating-point value '{row.ValueText}' for Material float '{row.PropertyName}'.",
                        $"m_SavedProperties.m_Floats.{row.PropertyName}"));
                    continue;
                }

                floats ??= new Dictionary<string, float>(StringComparer.Ordinal);
                floats[row.PropertyName] = value;
            }

            int? customRenderQueue = null;
            if (!int.TryParse((MaterialRenderQueueText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedQueue))
            {
                parseIssues.Add(new AssetEditValidationIssue(
                    "INVALID_RENDER_QUEUE",
                    AssetEditValidationSeverity.Error,
                    $"CustomRenderQueue '{MaterialRenderQueueText}' is not a valid 32-bit integer.",
                    "m_CustomRenderQueue"));
            }
            else if (parsedQueue != _originalMaterialRenderQueue)
            {
                customRenderQueue = parsedQueue;
            }

            bool? enableInstancing = MaterialEnableInstancing != _originalMaterialEnableInstancing
                ? MaterialEnableInstancing
                : null;
            bool? doubleSidedGI = MaterialDoubleSidedGI != _originalMaterialDoubleSidedGI
                ? MaterialDoubleSidedGI
                : null;

            if (parseIssues.Count > 0)
            {
                ApplyValidationIssues(parseIssues, "Material property validation failed.");
                return false;
            }

            var spec = new MaterialEditSpec
            {
                Colors = colors,
                Floats = floats,
                CustomRenderQueue = customRenderQueue,
                EnableInstancingVariants = enableInstancing,
                DoubleSidedGI = doubleSidedGI
            };

            if ((colors == null || colors.Count == 0)
                && (floats == null || floats.Count == 0)
                && !customRenderQueue.HasValue
                && !enableInstancing.HasValue
                && !doubleSidedGI.HasValue)
            {
                SetValidationFailure("NO_MATERIAL_CHANGES", "Modify at least one Material color, float, render queue, or flag before staging.");
                return false;
            }

            return StageMaterialEdit(spec);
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

            return WithIsolatedSelectedObject(SelectedObject, (sf, _, obj) =>
            {
                if (obj is not Material material)
                {
                    SetValidationFailure("TYPE_MISMATCH", $"Expected Material object at PathID {SelectedObject.PathId}, found {obj.type}.");
                    return false;
                }

                var command = AssetEditCommand.CreateModifyMaterialProperty(
                    material,
                    spec,
                    containerFilePath: ContainerFilePath);

                return ValidateAndEnqueueCommand(command, material, sf);
            });
        }

        public void RemoveStagedEdit(StagedEditCommandRow row)
        {
            int index = _stagedEdits.IndexOf(row);
            if (index < 0)
            {
                return;
            }

            // Removing a row discards it permanently. Restage the remaining rows in their original order.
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
            if (!IsProbed || string.IsNullOrWhiteSpace(ContainerFilePath) || !File.Exists(ContainerFilePath))
            {
                PreviewSummaryText = "Probe an existing container before previewing impact.";
                StatusMessage = PreviewSummaryText;
                return false;
            }

            if (!ValidateSelectedCompressionForContainer(out string compressionError))
            {
                HasImpactPreview = false;
                PreviewValidationIssues.Clear();
                PreviewValidationIssues.Add(compressionError);
                PreviewSummaryText = compressionError;
                StatusMessage = compressionError;
                return false;
            }

            IsBusy = true;
            PreviewSidecarFiles.Clear();
            PreviewValidationIssues.Clear();

            try
            {
                string sourcePath = Path.GetFullPath(ContainerFilePath);
                var coalesced = GetCoalescedCommands();
                UnityFsCompressionMode? targetCompression = ResolveTargetBundleCompression();

                var patchResult = await Task.Run(
                    () => EditRoundTripVerifier.BuildPatchedContainerBytes(
                        sourcePath,
                        coalesced,
                        targetCompression,
                        _capabilityRegistry),
                    cancellationToken).ConfigureAwait(true);

                long sourceLen = SourceByteLength;
                long patchedLen = patchResult.ContainerBytes.LongLength;
                long delta = patchedLen - sourceLen;

                int affectedObjects = coalesced
                    .Select(static c => (c.Target.SerializedFileName, c.Target.PathId))
                    .Distinct()
                    .Count();

                PreviewSourceByteLength = sourceLen;
                PreviewPatchedByteLength = patchedLen;
                PreviewByteSizeDelta = delta;
                PreviewAffectedObjectCount = affectedObjects;

                foreach (string sidecar in patchResult.UpdatedSidecarFiles.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
                {
                    PreviewSidecarFiles.Add(sidecar);
                }

                foreach (var validation in patchResult.ValidationResults)
                {
                    foreach (var issue in validation.Issues)
                    {
                        PreviewValidationIssues.Add(FormatValidationIssue(issue));
                    }
                }

                string compressionNote = patchResult.AppliedBundleCompression.HasValue
                    ? patchResult.AppliedBundleCompression.Value.ToString()
                    : "Standalone";
                string modeLabel = coalesced.Count == 0
                    ? "No-Op Repack"
                    : string.Create(CultureInfo.InvariantCulture, $"{StagedEdits.Count} staged ({coalesced.Count} coalesced) across {affectedObjects} object(s)");

                PreviewSummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Impact Preview Ready — {modeLabel}. Size: {sourceLen:N0} -> {patchedLen:N0} bytes ({PreviewByteDeltaText}), Sidecars: {PreviewSidecarFiles.Count}, Compression: {compressionNote}.");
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
                PreviewValidationIssues.Add(ex.Message);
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
            if (!IsProbed || string.IsNullOrWhiteSpace(ContainerFilePath) || !File.Exists(ContainerFilePath))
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
            if (!IsProbed || string.IsNullOrWhiteSpace(ContainerFilePath) || !File.Exists(ContainerFilePath))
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

            string sourcePath = Path.GetFullPath(ContainerFilePath.Trim());
            if (string.IsNullOrWhiteSpace(OutputCopyPath))
            {
                OutputCopyPath = BuildDefaultOutputCopyPath(sourcePath);
            }

            string outputPath = Path.GetFullPath(OutputCopyPath.Trim());
            if (string.Equals(sourcePath, outputPath, SafePathValidator.PathComparison))
            {
                VisualVerificationSummary = "Verified copy output path must differ from source container path.";
                StatusMessage = VisualVerificationSummary;
                return null;
            }

            IsBusy = true;
            try
            {
                var coalesced = GetCoalescedCommands();
                UnityFsCompressionMode? targetCompression = ResolveTargetBundleCompression();
                string? outputDir = Path.GetDirectoryName(outputPath);
                string stem = Path.GetFileNameWithoutExtension(outputPath);
                string backupPath = Path.Combine(outputDir ?? ".", stem + ".backup" + Path.GetExtension(sourcePath));
                string manifestPath = Path.Combine(outputDir ?? ".", stem + ".rollback.json");
                string packagePath = Path.Combine(outputDir ?? ".", stem + ".asmod");

                var options = new StructuredEndToEndVerificationOptions(
                    SourceContainerPath: sourcePath,
                    OutputCopyPath: outputPath,
                    StagedCommands: coalesced,
                    PreviewFrameSize: 64,
                    BundleCompression: targetCompression,
                    BackupFilePath: backupPath,
                    RollbackManifestPath: manifestPath,
                    PatchPackagePath: packagePath,
                    CapabilityRegistry: _capabilityRegistry);

                var report = await Task.Run(
                    () => StructuredLiveVisualVerificationService.RunEndToEndVerification(options, cancellationToken),
                    cancellationToken).ConfigureAwait(true);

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
            Journals.Clear();
            SelectedJournal = null;

            if (string.IsNullOrWhiteSpace(JournalDirectoryPath) || !Directory.Exists(JournalDirectoryPath))
            {
                IncompleteJournalCount = 0;
                OnPropertyChanged(nameof(HasNoJournals));
                OnPropertyChanged(nameof(JournalsSummaryText));
                return;
            }

            int incompleteCount = 0;
            string[] files;
            try
            {
                files = Directory.EnumerateFiles(JournalDirectoryPath, "*" + AssetEditTransaction.JournalFileSuffix)
                    .OrderByDescending(static p => Path.GetFileName(p), StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception ex)
            {
                RecoverySummaryText = $"Failed to scan journal directory: {ex.Message}";
                IncompleteJournalCount = 0;
                OnPropertyChanged(nameof(HasNoJournals));
                OnPropertyChanged(nameof(JournalsSummaryText));
                return;
            }

            foreach (string filePath in files)
            {
                try
                {
                    AssetEditTransactionJournal journal = AssetEditTransaction.ReadJournal(filePath);
                    bool needsRecovery = journal.State is not (TransactionJournalState.Committed or TransactionJournalState.RolledBack);
                    if (needsRecovery)
                    {
                        incompleteCount++;
                    }

                    Journals.Add(new TransactionJournalRowViewModel(
                        transactionId: journal.TransactionId,
                        state: journal.State,
                        createdUtc: journal.CreatedUtc,
                        fileCount: journal.Entries.Count,
                        needsRecovery: needsRecovery,
                        journalPath: filePath,
                        failureReason: journal.FailureReason,
                        isCorruptedOrUnreadable: false));
                }
                catch (Exception ex)
                {
                    incompleteCount++;
                    string stem = Path.GetFileName(filePath);
                    if (stem.EndsWith(AssetEditTransaction.JournalFileSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        stem = stem[..^AssetEditTransaction.JournalFileSuffix.Length];
                    }

                    Journals.Add(new TransactionJournalRowViewModel(
                        transactionId: stem,
                        state: TransactionJournalState.RecoveryRequired,
                        createdUtc: default,
                        fileCount: 0,
                        needsRecovery: true,
                        journalPath: filePath,
                        failureReason: ex.Message,
                        isCorruptedOrUnreadable: true));
                }
            }

            IncompleteJournalCount = incompleteCount;
            SelectedJournal = Journals.FirstOrDefault();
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
            RecoveryLogEntries.Clear();

            try
            {
                string journalDir = Path.GetFullPath(JournalDirectoryPath.Trim());
                TransactionRecoveryReport report = await Task.Run(
                    () => AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir, options: null, cancellationToken),
                    cancellationToken).ConfigureAwait(true);

                LastRecoveryReport = report;
                RecoverySummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Recovery scan complete: {report.ScannedJournalCount} journal(s) scanned, {report.RecoveredCount} recovered/rolled back, {report.SkippedTerminalCount} already terminal, {report.RecoveryRequiredCount} requiring manual recovery, {report.CleanedOrphanJournalTempFileCount} orphan temp file(s) cleaned.");

                foreach (var entry in report.Entries)
                {
                    string initial = entry.InitialState?.ToString() ?? "Unreadable";
                    RecoveryLogEntries.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{entry.TransactionId}] {initial} -> {entry.FinalState} (restored={entry.RestoredFileCount}, deletedNew={entry.DeletedNewFileCount}, cleanedTemp={entry.CleanedTempFileCount}): {entry.Summary}"));

                    foreach (string instruction in entry.ManualRecoveryInstructions)
                    {
                        RecoveryLogEntries.Add($"  Manual Action: {instruction}");
                    }
                }

                if (report.Entries.Count == 0)
                {
                    RecoveryLogEntries.Add("No incomplete journals required recovery.");
                }

                RefreshJournals();
                StatusMessage = RecoverySummaryText;
                return report;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Journal recovery canceled.";
                return null;
            }
            catch (Exception ex)
            {
                RecoverySummaryText = $"Journal recovery failed: {ex.Message}";
                RecoveryLogEntries.Add(RecoverySummaryText);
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
            PickContainerFileAsync = null;
            PickOutputCopyFileAsync = null;
            PickJournalDirectoryAsync = null;
            OpenFolderInShell = null;
        }

        private async Task<bool> ExecuteVerifiedCopyCommitAsync(CancellationToken cancellationToken)
        {
            string sourcePath = Path.GetFullPath(ContainerFilePath.Trim());
            if (string.IsNullOrWhiteSpace(OutputCopyPath))
            {
                OutputCopyPath = BuildDefaultOutputCopyPath(sourcePath);
            }

            string outputPath;
            try
            {
                outputPath = Path.GetFullPath(OutputCopyPath.Trim());
            }
            catch (Exception ex)
            {
                SetVerificationFailure($"Invalid output copy path: {ex.Message}");
                return false;
            }

            if (string.Equals(sourcePath, outputPath, SafePathValidator.PathComparison))
            {
                SetVerificationFailure("Verified Copy output path cannot match the source container path. Choose a new file path or switch to Transactional In-Place.");
                return false;
            }

            if (File.Exists(outputPath))
            {
                SetVerificationFailure($"Verified Copy output file already exists: '{outputPath}'. Choose a new output path so existing files are never overwritten.");
                return false;
            }

            IsBusy = true;
            LastTransactionStatus = null;
            LastTransactionId = string.Empty;
            LastJournalPath = string.Empty;
            LastBackupDirectory = string.Empty;
            LastWrittenOutputPath = string.Empty;

            try
            {
                var coalesced = GetCoalescedCommands();
                var expectations = BuildExpectations(coalesced);
                UnityFsCompressionMode? targetCompression = ResolveTargetBundleCompression();

                var (patchResult, report) = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var patch = EditRoundTripVerifier.WritePatchedContainerCopy(
                        sourcePath,
                        outputPath,
                        coalesced,
                        targetCompression,
                        _capabilityRegistry);

                    cancellationToken.ThrowIfCancellationRequested();
                    var verification = coalesced.Count == 0
                        ? EditRoundTripVerifier.VerifyNoOpRoundTrip(sourcePath, outputPath)
                        : EditRoundTripVerifier.VerifyRoundTrip(sourcePath, outputPath, expectations);

                    return (patch, verification);
                }, cancellationToken).ConfigureAwait(true);

                LastWrittenOutputPath = outputPath;
                ApplyVerificationReport(report);

                if (report.Passed)
                {
                    StatusMessage = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Verified Copy succeeded ({patchResult.AppliedCommandCount} edit(s)): '{Path.GetFileName(outputPath)}' — {report.TotalObjectsVerified} object(s) verified ({report.UntouchedObjectsVerified} untouched bit-identical).");
                    return true;
                }

                StatusMessage = $"Verified Copy wrote '{Path.GetFileName(outputPath)}' but independent round-trip verification FAILED ({report.Issues.Count} issue(s)).";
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

            string sourcePath = Path.GetFullPath(ContainerFilePath.Trim());
            string journalDir = Path.GetFullPath(JournalDirectoryPath.Trim());
            string expectedSourceSha = SourceSha256;

            if (string.IsNullOrWhiteSpace(expectedSourceSha))
            {
                SetVerificationFailure("Source SHA-256 fingerprint is missing; probe the container before committing in-place.");
                return false;
            }

            IsBusy = true;
            LastTransactionStatus = null;
            LastTransactionId = string.Empty;
            LastJournalPath = string.Empty;
            LastBackupDirectory = string.Empty;
            LastWrittenOutputPath = string.Empty;

            try
            {
                var coalesced = GetCoalescedCommands();
                var expectations = BuildExpectations(coalesced);
                UnityFsCompressionMode? targetCompression = ResolveTargetBundleCompression();
                TransactionBackupPolicy backupPolicy = new() { Mode = SelectedBackupMode };

                EditRoundTripVerificationReport? capturedReport = null;

                TransactionResult txResult = await Task.Run(async () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (UnitySplitArchive.IsFragment(sourcePath))
                    {
                        using var split = UnitySplitArchive.Open(sourcePath);
                        if (!string.Equals(split.Sha256, expectedSourceSha, StringComparison.OrdinalIgnoreCase))
                            return new TransactionResult
                            {
                                Status = TransactionStatus.ConcurrentModificationBlocked,
                                FailureReason = "Split archive changed since the last probe."
                            };
                        return await split.CommitAsync(coalesced, sourcePath, new AssetEditTransactionOptions
                        {
                            JournalDirectory = journalDir,
                            BackupPolicy = backupPolicy
                        }, true, targetCompression, _capabilityRegistry, report => capturedReport = report,
                            cancellationToken).ConfigureAwait(false);
                    }

                    // Check live fingerprint BEFORE building patched bytes so external modifications
                    // always flow cleanly into AssetEditTransaction's ConcurrentModificationBlocked outcome.
                    FileFingerprint liveFp = AssetEditTransaction.CaptureFileFingerprint(sourcePath);
                    if (!liveFp.Exists || !string.Equals(liveFp.Sha256, expectedSourceSha, StringComparison.OrdinalIgnoreCase))
                    {
                        var concurrencyCheckOptions = new AssetEditTransactionOptions
                        {
                            JournalDirectory = journalDir,
                            BackupPolicy = backupPolicy
                        };
                        var checkOp = FileEditOperation.FromBytes(
                            sourcePath,
                            Array.Empty<byte>(),
                            expectedOriginalSha256: expectedSourceSha,
                            allowCreateNew: false,
                            label: Path.GetFileName(sourcePath));
                        return await AssetEditTransaction.ExecuteAsync(new[] { checkOp }, concurrencyCheckOptions, cancellationToken).ConfigureAwait(false);
                    }

                    ContainerPatchResult patch = EditRoundTripVerifier.BuildPatchedContainerBytes(
                        sourcePath,
                        coalesced,
                        targetCompression,
                        _capabilityRegistry);

                    var operations = new List<FileEditOperation>(1 + patch.UpdatedSidecarFiles.Count)
                    {
                        FileEditOperation.FromBytes(
                            sourcePath,
                            patch.ContainerBytes,
                            expectedOriginalSha256: expectedSourceSha,
                            allowCreateNew: false,
                            label: Path.GetFileName(sourcePath))
                    };

                    string sourceDir = Path.GetDirectoryName(sourcePath)
                        ?? throw new InvalidOperationException($"Source path '{sourcePath}' has no parent directory.");

                    foreach (var kv in patch.UpdatedSidecarFiles)
                    {
                        string sidecarFileName = Path.GetFileName(kv.Key);
                        string sidecarTargetPath = Path.Combine(sourceDir, sidecarFileName);
                        FileFingerprint sidecarFp = AssetEditTransaction.CaptureFileFingerprint(sidecarTargetPath);
                        operations.Add(FileEditOperation.FromBytes(
                            sidecarTargetPath,
                            kv.Value,
                            expectedOriginalSha256: sidecarFp.Exists ? sidecarFp.Sha256 : null,
                            allowCreateNew: !sidecarFp.Exists,
                            label: sidecarFileName));
                    }

                    var txOptions = new AssetEditTransactionOptions
                    {
                        JournalDirectory = journalDir,
                        BackupPolicy = backupPolicy,
                        StagedFileVerifier = async (ctx, ct) =>
                        {
                            StagedFileVerificationResult containerCheck = await AssetEditTransaction
                                .VerifyStagedUnityContainer(ctx, ct)
                                .ConfigureAwait(false);
                            if (!containerCheck.IsValid)
                            {
                                return containerCheck;
                            }

                            if (ctx.OperationIndex != 0)
                            {
                                return containerCheck;
                            }

                            EditRoundTripVerificationReport report = VerifyStagedContainerAgainstOriginal(
                                sourcePath,
                                ctx,
                                coalesced.Count == 0,
                                expectations,
                                patch.UpdatedSidecarFiles.Count > 0);
                            capturedReport = report;

                            if (!report.Passed)
                            {
                                string[] diagIssues = report.Issues
                                    .Select(static i => $"[{i.Code}] {i.Message}")
                                    .ToArray();
                                return StagedFileVerificationResult.Failed(report.ToSummaryString(), diagIssues);
                            }

                            return StagedFileVerificationResult.Passed(
                                loadedSerializedFileCount: report.WrittenSerializedFileCount,
                                loadedObjectCount: report.TotalObjectsVerified,
                                diagnostics: new[] { report.ToSummaryString() });
                        }
                    };

                    return await AssetEditTransaction.ExecuteAsync(operations, txOptions, cancellationToken).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(true);

                LastTransactionStatus = txResult.Status;
                LastTransactionId = txResult.TransactionId;
                LastJournalPath = txResult.JournalPath ?? string.Empty;
                LastBackupDirectory = txResult.BackupTransactionDirectory ?? string.Empty;

                if (capturedReport != null)
                {
                    ApplyVerificationReport(capturedReport);
                }
                else
                {
                    VerificationIssues.Clear();
                    HasVerificationReport = true;
                    VerificationPassed = false;
                    TotalObjectsVerified = 0;
                    UntouchedObjectsVerified = 0;
                    EditedObjectsVerified = 0;
                    UntouchedPPtrsVerified = 0;
                    BundleNodesVerified = 0;
                    VerificationSummary = txResult.FailureReason ?? $"Transaction ended with status {txResult.Status}.";
                    if (!string.IsNullOrWhiteSpace(txResult.FailureReason))
                    {
                        VerificationIssues.Add(txResult.FailureReason);
                    }
                    OnPropertyChanged(nameof(HasVerificationIssues));
                }

                if (txResult.Status == TransactionStatus.Committed)
                {
                    LastWrittenOutputPath = sourcePath;
                    ClearStagedEditsInternal();
                    ProbeContainer(preloadedManager: null, preserveVerificationState: true);
                    StatusMessage = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Transactional In-Place commit succeeded (Tx {txResult.TransactionId}): {TotalObjectsVerified} object(s) verified, {UntouchedObjectsVerified} untouched bit-identical.");
                    return true;
                }

                RefreshJournals();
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

        private static EditRoundTripVerificationReport VerifyStagedContainerAgainstOriginal(
            string originalContainerPath,
            StagedFileVerificationContext ctx,
            bool isNoOp,
            IReadOnlyCollection<EditedObjectExpectation> expectations,
            bool hasUpdatedSidecars)
        {
            if (!hasUpdatedSidecars)
            {
                return isNoOp
                    ? EditRoundTripVerifier.VerifyNoOpRoundTrip(originalContainerPath, ctx.StagedFilePath)
                    : EditRoundTripVerifier.VerifyRoundTrip(originalContainerPath, ctx.StagedFilePath, expectations);
            }

            string verifyDir = Path.Combine(
                Path.GetTempPath(),
                "as-tx-verify-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(verifyDir);
            try
            {
                string canonicalMain = Path.Combine(verifyDir, Path.GetFileName(originalContainerPath));
                foreach (var staged in ctx.AllStagedFiles)
                {
                    string dest = Path.Combine(verifyDir, Path.GetFileName(staged.TargetPath));
                    File.Copy(staged.StagedFilePath, dest, overwrite: true);
                }

                return isNoOp
                    ? EditRoundTripVerifier.VerifyNoOpRoundTrip(originalContainerPath, canonicalMain)
                    : EditRoundTripVerifier.VerifyRoundTrip(originalContainerPath, canonicalMain, expectations);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(verifyDir))
                    {
                        Directory.Delete(verifyDir, recursive: true);
                    }
                }
                catch
                {
                }
            }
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
                RefreshJournals();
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
                Directory.CreateDirectory(JournalDirectoryPath);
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

            return WithIsolatedSelectedObject(entry, (sf, _, obj) =>
            {
                var command = AssetEditCommand.CreateGenericSerializedField(
                    obj,
                    patches,
                    containerFilePath: ContainerFilePath);

                return ValidateAndEnqueueCommand(command, obj, sf);
            });
        }

        private bool ValidateAndEnqueueCommand(AssetEditCommand command, UnityObject obj, SerializedFile sf)
        {
            var validation = command.Validate(
                obj,
                sf,
                _capabilityRegistry,
                ProbedCompressionKind,
                ProbedStorageKind);

            if (!validation.IsValid)
            {
                ApplyValidationIssues(validation.Issues, validation.ToSummaryString());
                StatusMessage = $"Validation blocked staging: {validation.ToSummaryString()}";
                return false;
            }

            _stagedEditHistory.Stage(command);
            var row = AddStagedEditRow(command);
            NotifyStagedQueueChanged();
            StatusMessage = $"Staged {command.Kind} on {row.TargetSummary} ({row.FieldPath}).";
            return true;
        }

        private bool WithIsolatedSelectedObject(
            EditableObjectEntry entry,
            Func<SerializedFile, ObjectInfo, UnityObject, bool> action)
        {
            if (string.IsNullOrWhiteSpace(ContainerFilePath) || !File.Exists(ContainerFilePath))
            {
                SetValidationFailure("CONTAINER_MISSING", "Container file is no longer accessible on disk.");
                return false;
            }

            using var split = UnitySplitArchive.IsFragment(ContainerFilePath) ? UnitySplitArchive.Open(ContainerFilePath) : null;
            using var isolated = CreateIsolatedAssetsManager();
            try
            {
                LoadWorkbenchFile(isolated, split?.LogicalPath ?? ContainerFilePath);
            }
            catch (Exception ex)
            {
                SetValidationFailure("CONTAINER_LOAD_FAILED", $"Failed to read container: {ex.Message}");
                return false;
            }

            var sf = FindSerializedFile(isolated, entry.SerializedFileName);
            if (sf == null)
            {
                SetValidationFailure("SERIALIZED_FILE_NOT_FOUND", $"SerializedFile '{entry.SerializedFileName}' was not found in container.");
                return false;
            }

            if (!sf.ObjectInfoDic.TryGetValue(entry.PathId, out var objInfo))
            {
                SetValidationFailure("OBJECT_NOT_FOUND", $"Object PathID {entry.PathId} was not found in '{entry.SerializedFileName}'.");
                return false;
            }

            if (!sf.TryGetObject(entry.PathId, out var obj) || obj == null)
            {
                SetValidationFailure("OBJECT_PARSE_FAILED", $"Object PathID {entry.PathId} ({entry.ClassId}) could not be instantiated.");
                return false;
            }

            return action(sf, objInfo, obj);
        }

        private void LoadSelectedObjectDetails()
        {
            ClearSelectedObjectEditorState();
            ClearValidationIssues();

            var entry = _selectedObject;
            if (entry == null || string.IsNullOrWhiteSpace(ContainerFilePath) || !File.Exists(ContainerFilePath))
            {
                return;
            }

            using var split = UnitySplitArchive.IsFragment(ContainerFilePath) ? UnitySplitArchive.Open(ContainerFilePath) : null;
            using var isolated = CreateIsolatedAssetsManager();
            try
            {
                LoadWorkbenchFile(isolated, split?.LogicalPath ?? ContainerFilePath);
            }
            catch (Exception ex)
            {
                EditorValidationSummary = $"Failed to inspect selected object: {ex.Message}";
                return;
            }

            var sf = FindSerializedFile(isolated, entry.SerializedFileName);
            if (sf == null || !sf.ObjectInfoDic.TryGetValue(entry.PathId, out var objInfo))
            {
                return;
            }

            if (sf.TryGetObject(entry.PathId, out var obj) && obj != null)
            {
                if (obj is Transform tr)
                {
                    _originalPosition = tr.m_LocalPosition;
                    _originalRotation = tr.m_LocalRotation;
                    _originalScale = tr.m_LocalScale;

                    PositionX = FormatFloat(tr.m_LocalPosition.X);
                    PositionY = FormatFloat(tr.m_LocalPosition.Y);
                    PositionZ = FormatFloat(tr.m_LocalPosition.Z);

                    RotationX = FormatFloat(tr.m_LocalRotation.X);
                    RotationY = FormatFloat(tr.m_LocalRotation.Y);
                    RotationZ = FormatFloat(tr.m_LocalRotation.Z);
                    RotationW = FormatFloat(tr.m_LocalRotation.W);

                    ScaleX = FormatFloat(tr.m_LocalScale.X);
                    ScaleY = FormatFloat(tr.m_LocalScale.Y);
                    ScaleZ = FormatFloat(tr.m_LocalScale.Z);

                    IsTransformSelected = true;
                }
                else if (obj is TextAsset ta)
                {
                    string text = ta.m_Script != null ? Encoding.UTF8.GetString(ta.m_Script) : string.Empty;
                    _originalTextAssetContent = text;
                    TextAssetContent = text;
                    IsTextAssetSelected = true;
                }
                else if (obj is Material mat)
                {
                    _originalMaterialRenderQueue = mat.m_CustomRenderQueue;
                    MaterialRenderQueueText = mat.m_CustomRenderQueue.ToString(CultureInfo.InvariantCulture);
                    _originalMaterialEnableInstancing = mat.m_EnableInstancingVariants;
                    MaterialEnableInstancing = mat.m_EnableInstancingVariants;
                    _originalMaterialDoubleSidedGI = mat.m_DoubleSidedGI;
                    MaterialDoubleSidedGI = mat.m_DoubleSidedGI;

                    if (mat.m_SavedProperties?.m_Colors != null)
                    {
                        foreach (var kv in mat.m_SavedProperties.m_Colors)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key))
                            {
                                MaterialColors.Add(new EditableMaterialColorRow(kv.Key, kv.Value, onChanged: OnFieldValueChanged));
                            }
                        }
                    }

                    if (mat.m_SavedProperties?.m_Floats != null)
                    {
                        foreach (var kv in mat.m_SavedProperties.m_Floats)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key))
                            {
                                MaterialFloats.Add(new EditableMaterialFloatRow(kv.Key, kv.Value, onChanged: OnFieldValueChanged));
                            }
                        }
                    }

                    IsMaterialSelected = true;
                    OnPropertyChanged(nameof(HasMaterialColors));
                    OnPropertyChanged(nameof(HasMaterialFloats));
                }
            }

            var typeTree = objInfo.serializedType?.m_Type;
            if (typeTree is { m_Nodes.Count: > 0 })
            {
                try
                {
                    using var clonedReader = sf.reader.Clone();
                    var objReader = new ObjectReader(clonedReader, sf, objInfo);
                    objReader.Reset();
                    var parsed = TypeTreeHelper.ReadType(typeTree, objReader);
                    var extracted = ExtractEditableFields(typeTree, parsed);
                    var managed = ManagedReferenceEditLayout.Resolve(sf, typeTree, parsed);
                    if (managed != null)
                    {
                        if (obj is MonoBehaviour)
                        {
                            var pending = LatestSelectedCommand(AssetEditCommandKind.ModifyManagedReferences)
                                ?.AfterState.TypedValue as ManagedReferenceEditSpec;
                            var preview = pending == null ? managed : ManagedReferenceEditor.Preview(sf, typeTree, parsed, pending);
                            ManagedGraph = new ManagedReferenceGraphViewModel(preview, managed, pending);
                            OnPropertyChanged(nameof(ManagedGraph));
                            OnPropertyChanged(nameof(HasManagedGraph));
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
                                ExtractNode(members, ends, ref idx, payload.Path, payload.Data, extracted, 0);
                            }
                        }
                    }
                    foreach (var field in extracted)
                    {
                        EditableFields.Add(new EditableFieldRow(
                            field.FieldPath,
                            field.TypeName,
                            field.ValueText,
                            onChanged: OnFieldValueChanged));
                    }

                    SelectedField = EditableFields.FirstOrDefault();
                }
                catch (Exception ex)
                {
                    EditorValidationSummary = $"Could not extract TypeTree fields: {ex.Message}";
                }
            }

            OnPropertyChanged(nameof(HasEditableFields));
            OnPropertyChanged(nameof(HasModifiedFields));
            NotifyCommandStates();
        }

        private void ClearSelectedObjectEditorState()
        {
            ManagedGraph = null;
            OnPropertyChanged(nameof(ManagedGraph));
            OnPropertyChanged(nameof(HasManagedGraph));
            EditableFields.Clear();
            MaterialColors.Clear();
            MaterialFloats.Clear();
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
            _originalPosition = default;
            _originalRotation = new Quaternion(0f, 0f, 0f, 1f);
            _originalScale = new Vector3(1f, 1f, 1f);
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
            FilteredEditableObjects.Clear();
            string filter = (_objectFilterText ?? string.Empty).Trim();

            foreach (var item in EditableObjects)
            {
                if (filter.Length == 0
                    || item.DisplayLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || item.SerializedFileName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || item.PathIdText.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || item.ClassName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    FilteredEditableObjects.Add(item);
                }
            }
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
                    ManagedGraph.Selected = ManagedGraph.Nodes.FirstOrDefault(n => n.Rid == selected)
                        ?? ManagedGraph.Nodes.FirstOrDefault();
            }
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
            PreviewSidecarFiles.Clear();
            PreviewValidationIssues.Clear();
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
            ClassCapabilities.Clear();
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

        private void PopulateFallbackCapabilityMatrix(ContainerCapabilityProbeResult probe)
        {
            ClassCapabilities.Clear();
            ContainerEditCapabilityMatrix fallback = _capabilityRegistry.BuildContainerMatrix(
                probe,
                unityVersion: probe.BundleUnityRevision ?? probe.BundleUnityVersion ?? string.Empty,
                formatVersion: SerializedFileFormatVersion.Unsupported,
                targetPlatform: BuildTarget.UnknownPlatform,
                isLittleEndian: true,
                hasEmbeddedTypeTrees: false,
                hasExternalOrLearnedSchemas: false,
                hasExternalResources: false,
                serializedFileName: Path.GetFileName(probe.FilePath));
            CapabilityMatrices = new[] { fallback };
            foreach (AssetClassCapabilityEntry classCap in fallback.ClassCapabilities)
            {
                ClassCapabilities.Add(new CapabilityMatrixRowViewModel(fallback.SerializedFileName, classCap));
            }
            UpdateCapabilityMatrixSummary(CapabilityMatrices);
        }

        private void UpdateCapabilityMatrixSummary(IReadOnlyList<ContainerEditCapabilityMatrix> matrices)
        {
            OnPropertyChanged(nameof(HasClassCapabilities));
            if (matrices.Count == 0)
            {
                CapabilityMatrixSummaryText = "No capability matrix entries available.";
                return;
            }

            int writable = ClassCapabilities.Count(static c => c.CanWrite);
            int readOnly = ClassCapabilities.Count - writable;
            ContainerEditCapabilityMatrix primary = matrices[0];
            string endian = primary.IsLittleEndian ? "LittleEndian" : "BigEndian";
            string verPart = string.IsNullOrWhiteSpace(primary.UnityVersion) ? "unknown" : primary.UnityVersion;
            CapabilityMatrixSummaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"{writable} writable, {readOnly} read-only class(es) | Unity {verPart} (fmt {(uint)primary.FormatVersion}, {primary.TargetPlatform}, {endian}, TypeTrees={primary.HasEmbeddedTypeTrees}, Outputs={SupportedOutputCompressionsText})");
        }

        private bool ValidateSelectedCompressionForContainer(out string errorMessage)
        {
            errorMessage = string.Empty;
            UnityFsCompressionMode? requested = ResolveTargetBundleCompression();
            if (!requested.HasValue || _lastContainerProbe == null)
            {
                return true;
            }

            IReadOnlyList<UnityFsCompressionMode> supported = _lastContainerProbe.SupportedOutputCompressions;
            if (supported.Count == 0)
            {
                errorMessage = $"Container '{Path.GetFileName(_lastContainerProbe.FilePath)}' is ReadOnly and does not support repacking with '{requested.Value}': {_lastContainerProbe.DiagnosticReason}";
                return false;
            }

            if (!supported.Contains(requested.Value))
            {
                string containerLabel = !string.IsNullOrWhiteSpace(_lastContainerProbe.BundleSignature)
                    ? $"{_lastContainerProbe.BundleSignature} v{_lastContainerProbe.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                    : _lastContainerProbe.StorageKind.ToString();
                errorMessage = $"Compression '{requested.Value}' is not supported for {containerLabel}. Supported output compression(s): {string.Join(", ", supported)}. Select 'Preserve Source Compression' or a supported codec.";
                return false;
            }

            return true;
        }

        private void RefreshCompressionCompatibility()
        {
            bool valid = ValidateSelectedCompressionForContainer(out string error);
            IsSelectedCompressionSupported = valid;
            CompressionCompatibilityMessage = valid ? string.Empty : error;
            OnPropertyChanged(nameof(HasCompressionWarning));
        }

        private void ClearValidationIssues()
        {
            ValidationIssues.Clear();
            ValidationIssueMessages.Clear();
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
            ValidationIssues.Clear();
            ValidationIssueMessages.Clear();

            foreach (var issue in issues)
            {
                ValidationIssues.Add(issue);
                ValidationIssueMessages.Add(FormatValidationIssue(issue));
            }

            EditorValidationSummary = summary ?? string.Empty;
            OnPropertyChanged(nameof(HasValidationIssues));
        }

        private void SetVerificationFailure(string message)
        {
            VerificationIssues.Clear();
            VerificationIssues.Add(message);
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
            VerificationIssues.Clear();
            foreach (var issue in report.Issues)
            {
                string location = issue.SerializedFileName != null
                    ? (issue.PathId.HasValue ? $"{issue.SerializedFileName}#{issue.PathId.Value}" : issue.SerializedFileName)
                    : (issue.PathId.HasValue ? $"#{issue.PathId.Value}" : "container");
                VerificationIssues.Add($"[{issue.Code}] ({location}) {issue.Message}");
            }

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

        private static IReadOnlyList<EditedObjectExpectation> BuildExpectations(IReadOnlyList<AssetEditCommand> commands)
        {
            if (commands.Count == 0)
            {
                return Array.Empty<EditedObjectExpectation>();
            }

            var grouped = new List<List<AssetEditCommand>>();
            var indexByKey = new Dictionary<(string SerializedFileName, long PathId), int>();

            foreach (var cmd in commands)
            {
                var key = (cmd.Target.SerializedFileName ?? string.Empty, cmd.Target.PathId);
                if (!indexByKey.TryGetValue(key, out int idx))
                {
                    idx = grouped.Count;
                    indexByKey[key] = idx;
                    grouped.Add(new List<AssetEditCommand>());
                }

                grouped[idx].Add(cmd);
            }

            var expectations = new List<EditedObjectExpectation>(grouped.Count);
            foreach (var group in grouped)
            {
                AssetEditCommand finalCmd = group[^1];
                expectations.Add(new EditedObjectExpectation
                {
                    SerializedFileName = finalCmd.Target.SerializedFileName,
                    PathId = finalCmd.Target.PathId,
                    ExpectedClassId = finalCmd.Target.ClassId,
                    Description = finalCmd.Description,
                    AssertEditedObject = (writtenObj, writtenSf) => AssertCommandReadBack(finalCmd, writtenObj, writtenSf)
                });
            }

            return expectations;
        }

        private static void AssertCommandReadBack(AssetEditCommand command, UnityObject writtenObj, SerializedFile writtenSf)
        {
            var profile = UnityFormatProfile.FromSerializedFile(writtenSf);

            if (command.Kind == AssetEditCommandKind.ModifyManagedReferences)
            {
                if (writtenObj is not MonoBehaviour mono || command.AfterState.TypedValue is not ManagedReferenceEditSpec spec)
                    throw new InvalidDataException("Missing managed graph after re-opening the edited container.");
                ManagedReferenceEditor.VerifyReadBack(mono, spec);
            }
            else if (command.Kind == AssetEditCommandKind.ModifyTransform
                && command.AfterState.TypedValue is TransformEditSpec tSpec
                && writtenObj is Transform tr)
            {
                if (tSpec.LocalPosition.HasValue && !Vector3BitEqual(tr.m_LocalPosition, tSpec.LocalPosition.Value))
                {
                    throw new InvalidDataException($"Transform PathID {command.Target.PathId} LocalPosition read-back mismatch.");
                }

                if (tSpec.LocalRotation.HasValue)
                {
                    Quaternion expectedRot = NormalizeQuaternionIfNonZero(tSpec.LocalRotation.Value);
                    if (!QuaternionBitEqual(tr.m_LocalRotation, expectedRot))
                    {
                        throw new InvalidDataException($"Transform PathID {command.Target.PathId} LocalRotation read-back mismatch.");
                    }
                }

                if (tSpec.LocalScale.HasValue && !Vector3BitEqual(tr.m_LocalScale, tSpec.LocalScale.Value))
                {
                    throw new InvalidDataException($"Transform PathID {command.Target.PathId} LocalScale read-back mismatch.");
                }
            }
            else if (command.Kind == AssetEditCommandKind.ReplaceTextAsset
                     && writtenObj is TextAsset ta)
            {
                byte[]? expectedBytes = command.AfterState.TypedValue as byte[] ?? command.AfterState.GetRawBytesCopy();
                if (expectedBytes != null && !ta.m_Script.AsSpan().SequenceEqual(expectedBytes))
                {
                    throw new InvalidDataException($"TextAsset PathID {command.Target.PathId} m_Script read-back mismatch.");
                }
            }
            else if (command.Kind == AssetEditCommandKind.ReplaceTexture2D
                     && command.AfterState.TypedValue is Texture2DReplacementSpec texSpec
                     && writtenObj is Texture2D tex)
            {
                bool mipMismatch = profile.HasTextureMipCount
                    ? tex.m_MipCount != texSpec.MipCount
                    : (texSpec.MipCount > 1
                        ? (tex.m_Width > 1 || tex.m_Height > 1) && tex.m_MipCount <= 1
                        : tex.m_MipCount != 1);

                if (tex.m_Width != texSpec.Width
                    || tex.m_Height != texSpec.Height
                    || tex.m_TextureFormat != texSpec.Format
                    || mipMismatch)
                {
                    throw new InvalidDataException($"Texture2D PathID {command.Target.PathId} header read-back mismatch.");
                }
            }
            else if (command.Kind == AssetEditCommandKind.ReplaceAudioClip
                     && command.AfterState.TypedValue is AudioClipReplacementSpec audioSpec
                     && writtenObj is AudioClip clip)
            {
                if (profile.HasAudioClipV5)
                {
                    if (clip.m_Channels != audioSpec.Channels || clip.m_Frequency != audioSpec.Frequency)
                    {
                        throw new InvalidDataException($"AudioClip PathID {command.Target.PathId} metadata read-back mismatch.");
                    }
                }
                else
                {
                    byte[]? actualAudio = clip.m_AudioData?.GetData();
                    if (actualAudio == null || actualAudio.LongLength != audioSpec.LegacyPayloadLength)
                    {
                        throw new InvalidDataException($"Legacy AudioClip PathID {command.Target.PathId} payload length read-back mismatch.");
                    }
                }
            }
            else if (command.Kind == AssetEditCommandKind.ModifyMaterialProperty
                     && command.AfterState.TypedValue is MaterialEditSpec mSpec
                     && writtenObj is Material mat)
            {
                if (profile.HasMaterialCustomRenderQueue
                    && mSpec.CustomRenderQueue.HasValue
                    && mat.m_CustomRenderQueue != mSpec.CustomRenderQueue.Value)
                {
                    throw new InvalidDataException($"Material PathID {command.Target.PathId} CustomRenderQueue mismatch: expected {mSpec.CustomRenderQueue.Value}, read {mat.m_CustomRenderQueue}.");
                }
                if (profile.HasMaterialInstancingAndDisabledPasses
                    && mSpec.EnableInstancingVariants.HasValue
                    && mat.m_EnableInstancingVariants != mSpec.EnableInstancingVariants.Value)
                {
                    throw new InvalidDataException($"Material PathID {command.Target.PathId} EnableInstancingVariants mismatch.");
                }
                if (profile.HasMaterialDoubleSidedGI
                    && mSpec.DoubleSidedGI.HasValue
                    && mat.m_DoubleSidedGI != mSpec.DoubleSidedGI.Value)
                {
                    throw new InvalidDataException($"Material PathID {command.Target.PathId} DoubleSidedGI mismatch.");
                }
                if (mSpec.Colors != null && mat.m_SavedProperties?.m_Colors != null)
                {
                    var colorMap = mat.m_SavedProperties.m_Colors.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
                    foreach (var (k, expected) in mSpec.Colors)
                    {
                        if (!colorMap.TryGetValue(k, out var actual)
                            || !FloatBitEqual(actual.R, expected.R)
                            || !FloatBitEqual(actual.G, expected.G)
                            || !FloatBitEqual(actual.B, expected.B)
                            || !FloatBitEqual(actual.A, expected.A))
                        {
                            throw new InvalidDataException($"Material PathID {command.Target.PathId} color '{k}' read-back mismatch.");
                        }
                    }
                }
                if (mSpec.Floats != null && mat.m_SavedProperties?.m_Floats != null)
                {
                    var floatMap = mat.m_SavedProperties.m_Floats.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
                    foreach (var (k, expected) in mSpec.Floats)
                    {
                        if (!floatMap.TryGetValue(k, out float actual) || !FloatBitEqual(actual, expected))
                        {
                            throw new InvalidDataException($"Material PathID {command.Target.PathId} float '{k}' read-back mismatch.");
                        }
                    }
                }
            }
        }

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

        private bool HasTransformInputChanges()
        {
            if (!float.TryParse(PositionX, NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
                || !float.TryParse(PositionY, NumberStyles.Float, CultureInfo.InvariantCulture, out float py)
                || !float.TryParse(PositionZ, NumberStyles.Float, CultureInfo.InvariantCulture, out float pz)
                || !float.TryParse(RotationX, NumberStyles.Float, CultureInfo.InvariantCulture, out float rx)
                || !float.TryParse(RotationY, NumberStyles.Float, CultureInfo.InvariantCulture, out float ry)
                || !float.TryParse(RotationZ, NumberStyles.Float, CultureInfo.InvariantCulture, out float rz)
                || !float.TryParse(RotationW, NumberStyles.Float, CultureInfo.InvariantCulture, out float rw)
                || !float.TryParse(ScaleX, NumberStyles.Float, CultureInfo.InvariantCulture, out float sx)
                || !float.TryParse(ScaleY, NumberStyles.Float, CultureInfo.InvariantCulture, out float sy)
                || !float.TryParse(ScaleZ, NumberStyles.Float, CultureInfo.InvariantCulture, out float sz))
            {
                return true;
            }

            return !Vector3BitEqual(new Vector3(px, py, pz), _originalPosition)
                || !QuaternionBitEqual(new Quaternion(rx, ry, rz, rw), _originalRotation)
                || !Vector3BitEqual(new Vector3(sx, sy, sz), _originalScale);
        }

        private void NotifyCommandStates()
        {
            BrowseContainerCommand.NotifyCanExecuteChanged();
            ProbeContainerCommand.NotifyCanExecuteChanged();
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
            PreviewImpactCommand.NotifyCanExecuteChanged();
            ExecuteCommitCommand.NotifyCanExecuteChanged();
            RunEndToEndVerificationCommand.NotifyCanExecuteChanged();
            ExecuteNoOpRepackCommand.NotifyCanExecuteChanged();
            RefreshJournalsCommand.NotifyCanExecuteChanged();
            RecoverIncompleteJournalsCommand.NotifyCanExecuteChanged();
            OpenJournalFolderCommand.NotifyCanExecuteChanged();

            foreach (var row in StagedEdits)
            {
                row.RemoveCommand.NotifyCanExecuteChanged();
            }
        }

        // Selection and staging have synchronous callers on the Avalonia thread.
        // LoadFilesAsync must not post its continuations back to the waiting dispatcher.
        private static void LoadWorkbenchFile(AssetsManager manager, string path) =>
            Task.Run(() => manager.LoadFilesAsync(new[] { path })).GetAwaiter().GetResult();

        private static AssetsManager CreateIsolatedAssetsManager() => new()
        {
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false,
            ReportInputFailures = true,
            LazyLoading = false
        };

        private static List<SerializedFile> ResolveSerializedFilesForContainer(AssetsManager manager, string fullContainerPath)
        {
            var matched = new List<SerializedFile>();
            foreach (var sf in manager.assetsFileList)
            {
                string? candidate = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : sf.fullName;
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    try
                    {
                        if (string.Equals(Path.GetFullPath(candidate), fullContainerPath, SafePathValidator.PathComparison))
                        {
                            matched.Add(sf);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            return matched.Count > 0 ? matched : manager.assetsFileList.ToList();
        }

        private static SerializedFile? FindSerializedFile(AssetsManager manager, string serializedFileName)
        {
            var exact = manager.assetsFileList.FirstOrDefault(sf =>
                string.Equals(sf.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }

            return manager.assetsFileList.Count == 1 ? manager.assetsFileList[0] : null;
        }

        private static string ResolveObjectDisplayName(SerializedFile sf, ObjectInfo objInfo)
        {
            if (sf.TryGetObject(objInfo.m_PathID, out var obj) && obj != null)
            {
                string direct = AssetEditTarget.ExtractAssetName(obj);
                if (!string.IsNullOrWhiteSpace(direct))
                {
                    return direct;
                }

                if (obj is Component component && component.m_GameObject != null && component.m_GameObject.TryGet(out var go) && !string.IsNullOrWhiteSpace(go.m_Name))
                {
                    return go.m_Name;
                }
            }

            return string.Empty;
        }

        private static string BuildDefaultOutputCopyPath(string sourceFullPath)
        {
            string dir = Path.GetDirectoryName(sourceFullPath) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(sourceFullPath);
            string ext = Path.GetExtension(sourceFullPath);
            string candidate = Path.Combine(dir, $"{name}_edited{ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }

            for (int suffix = 2; suffix < 1000; suffix++)
            {
                string next = Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"{name}_edited_{suffix}{ext}"));
                if (!File.Exists(next))
                {
                    return next;
                }
            }

            return Path.Combine(dir, $"{name}_edited_{Guid.NewGuid():N}{ext}");
        }

        private static string FormatValidationIssue(AssetEditValidationIssue issue)
        {
            string fieldSuffix = string.IsNullOrWhiteSpace(issue.FieldPath) ? string.Empty : $" ({issue.FieldPath})";
            return $"[{issue.Severity}] [{issue.Code}]{fieldSuffix} {issue.Message}";
        }

        private static bool TryParseTransformFloat(
            string text,
            string fieldPath,
            List<AssetEditValidationIssue> issues,
            out float value)
        {
            if (float.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            issues.Add(new AssetEditValidationIssue(
                "INVALID_FLOAT_INPUT",
                AssetEditValidationSeverity.Error,
                $"Value '{text}' is not a valid floating-point number for '{fieldPath}'.",
                fieldPath));
            return false;
        }

        private static string FormatFloat(float value) => value.ToString("G9", CultureInfo.InvariantCulture);

        private static bool FloatBitEqual(float a, float b) =>
            BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

        private static bool Vector3BitEqual(Vector3 a, Vector3 b) =>
            FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z);

        private static bool QuaternionBitEqual(Quaternion a, Quaternion b) =>
            FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z) && FloatBitEqual(a.W, b.W);

        private static Quaternion NormalizeQuaternionIfNonZero(Quaternion q)
        {
            float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (lenSq > 1e-12f)
            {
                float inv = 1.0f / MathF.Sqrt(lenSq);
                return new Quaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
            }

            return q;
        }

        private readonly record struct ExtractedScalarField(string FieldPath, string TypeName, string ValueText);

        private static List<ExtractedScalarField> ExtractEditableFields(TypeTree typeTree, OrderedDictionary root)
        {
            var output = new List<ExtractedScalarField>();
            var nodes = typeTree.m_Nodes;
            if (nodes.Count <= 1 || root == null)
            {
                return output;
            }

            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            for (int i = 1; i < nodes.Count; i++)
            {
                ExtractNode(nodes, nextSibling, ref i, string.Empty, root, output, depth: 0);
            }

            return output;
        }

        private static void ExtractNode(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ref int i,
            string parentPath,
            OrderedDictionary container,
            List<ExtractedScalarField> output,
            int depth)
        {
            if (depth > 64)
            {
                i = nextSibling[i] - 1;
                return;
            }

            var node = nodes[i];
            int nodeEnd = nextSibling[i];
            string currentPath = string.IsNullOrEmpty(parentPath)
                ? node.m_Name
                : $"{parentPath}.{node.m_Name}";

            if (IsPPtrType(node.m_Type))
            {
                if (container.Contains(node.m_Name))
                {
                    string valueText = FormatPPtrValue(container[node.m_Name]);
                    if (!string.IsNullOrWhiteSpace(valueText))
                    {
                        output.Add(new ExtractedScalarField(currentPath, node.m_Type, valueText));
                    }
                }

                i = nodeEnd - 1;
                return;
            }

            if (IsScalarOrStringType(node.m_Type))
            {
                if (container.Contains(node.m_Name))
                {
                    output.Add(new ExtractedScalarField(
                        currentPath,
                        node.m_Type,
                        FormatScalarValue(node.m_Type, container[node.m_Name])));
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

            // Emit atomic structured contract row when explicitly verified (FlatFloatComposite, CompositeStruct, or TypedArray)
            if (container.Contains(node.m_Name)
                && StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, i, currentPath, out var atomicContract, out _)
                && atomicContract != null
                && atomicContract.Kind is StructuredContractKind.FlatFloatComposite or StructuredContractKind.CompositeStruct or StructuredContractKind.TypedArray
                && StructuredContractValueCodec.TryFormat(container[node.m_Name], atomicContract, out string atomicText))
            {
                output.Add(new ExtractedScalarField(currentPath, node.m_Type, atomicText));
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
                        ExtractArrayElement(nodes, nextSibling, elemNodeIdx, elemPath, list[elem], output, depth + 1);
                    }
                }

                i = nodeEnd - 1;
                return;
            }

            if (container.Contains(node.m_Name) && container[node.m_Name] is OrderedDictionary childDict)
            {
                for (int child = i + 1; child < nodeEnd; child++)
                {
                    ExtractNode(nodes, nextSibling, ref child, currentPath, childDict, output, depth + 1);
                }
            }

            i = nodeEnd - 1;
        }

        private static void ExtractArrayElement(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int elemNodeIdx,
            string elemPath,
            object? elemValue,
            List<ExtractedScalarField> output,
            int depth)
        {
            if (depth > 64)
            {
                return;
            }

            var elemNode = nodes[elemNodeIdx];
            int elemEnd = nextSibling[elemNodeIdx];

            if (IsPPtrType(elemNode.m_Type))
            {
                string valueText = FormatPPtrValue(elemValue);
                if (!string.IsNullOrWhiteSpace(valueText))
                {
                    output.Add(new ExtractedScalarField(elemPath, elemNode.m_Type, valueText));
                }

                return;
            }

            if (IsScalarOrStringType(elemNode.m_Type))
            {
                output.Add(new ExtractedScalarField(
                    elemPath,
                    elemNode.m_Type,
                    FormatScalarValue(elemNode.m_Type, elemValue)));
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
                output.Add(new ExtractedScalarField(elemPath, elemNode.m_Type, atomicText));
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
                        ExtractArrayElement(nodes, nextSibling, nestedElemIdx, nestedPath, nestedList[idx], output, depth + 1);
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
                    ExtractArrayElement(nodes, nextSibling, firstIdx, $"{elemPath}.first", kvp.Key, output, depth + 1);
                }
                if (secondIdx < elemEnd && string.Equals(nodes[secondIdx].m_Name, "second", StringComparison.Ordinal))
                {
                    ExtractArrayElement(nodes, nextSibling, secondIdx, $"{elemPath}.second", kvp.Value, output, depth + 1);
                }
                return;
            }

            if (elemValue is OrderedDictionary elemDict)
            {
                for (int child = elemNodeIdx + 1; child < elemEnd; child++)
                {
                    ExtractNode(nodes, nextSibling, ref child, elemPath, elemDict, output, depth + 1);
                }
            }
        }

        private static bool IsPPtrType(string? typeName) =>
            !string.IsNullOrWhiteSpace(typeName)
            && typeName.StartsWith("PPtr<", StringComparison.Ordinal)
            && typeName.EndsWith('>');

        private static string FormatPPtrValue(object? value)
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

        private static bool IsScalarOrStringType(string typeName) => typeName is
            "SInt8" or "UInt8" or "char" or
            "short" or "SInt16" or "UInt16" or "unsigned short" or
            "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
            "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
            "float" or "double" or "bool" or "string";

        private static string FormatScalarValue(string fieldType, object? value)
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
    }
}
