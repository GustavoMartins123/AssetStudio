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
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class ModInstallFileRowViewModel
    {
        public ModInstallFileRowViewModel(ModHistoryFileChange change)
        {
            ArgumentNullException.ThrowIfNull(change);
            Operation = string.IsNullOrWhiteSpace(change.Operation) ? "Override" : change.Operation;
            RelativePath = change.RelativePath;
            OriginalSha256Short = ShortenHash(change.OriginalSha256);
            PatchedSha256Short = ShortenHash(change.PatchedSha256);
            BackupRelativePath = change.BackupRelativePath ?? string.Empty;
            HashTransitionText = string.IsNullOrWhiteSpace(change.OriginalSha256)
                ? $"(new file) -> {PatchedSha256Short}"
                : $"{OriginalSha256Short} -> {PatchedSha256Short}";
        }

        public string Operation { get; }
        public string RelativePath { get; }
        public string OriginalSha256Short { get; }
        public string PatchedSha256Short { get; }
        public string HashTransitionText { get; }
        public string BackupRelativePath { get; }

        private static string ShortenHash(string? hash)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                return "—";
            }

            string trimmed = hash.Trim();
            return trimmed.Length <= 12 ? trimmed : trimmed[..12];
        }
    }

    public sealed class ModInstallRowViewModel : ViewModelBase
    {
        private string _liveStatus;
        private string _statusBadgeText;
        private string _liveVerificationDetail;
        private bool _canRestoreOneClick;
        private ModInstallLiveVerification? _lastVerification;

        public ModInstallRowViewModel(ModInstallHistoryEntry entry)
            : this(entry, hasRestoreManifest: !string.IsNullOrWhiteSpace(entry?.RestoreManifestPath))
        {
        }

        internal ModInstallRowViewModel(ModInstallHistoryEntry entry, bool hasRestoreManifest)
        {
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
            NormalizedTargetGameRoot = ModdingHubViewModel.NormalizeFolderPath(entry.TargetGameRoot);
            Files = (entry.Files ?? new List<ModHistoryFileChange>())
                .Select(static f => new ModInstallFileRowViewModel(f))
                .ToArray();

            bool isRestored = string.Equals(entry.Status, ModHistoryStore.StatusRestored, StringComparison.OrdinalIgnoreCase);

            if (isRestored)
            {
                _liveStatus = ModHistoryStore.StatusRestored;
                _canRestoreOneClick = false;
                _liveVerificationDetail = entry.RestoredUtc.HasValue
                    ? $"Marked restored on {entry.RestoredUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}. Click Verify Integrity to re-check files on disk."
                    : "Marked restored. Click Verify Integrity to re-check files on disk.";
            }
            else if (!hasRestoreManifest)
            {
                _liveStatus = ModHistoryStore.LiveStatusMissingBackup;
                _canRestoreOneClick = false;
                _liveVerificationDetail = "Restore manifest was not found on disk at the recorded backup path.";
            }
            else
            {
                _liveStatus = ModHistoryStore.StatusApplied;
                _canRestoreOneClick = true;
                _liveVerificationDetail = "Recorded as applied with restore manifest present. Click Verify Integrity to verify file SHA-256 hashes on disk.";
            }

            _statusBadgeText = FormatStatusBadge(_liveStatus);
        }

        internal string NormalizedTargetGameRoot { get; }

        public ModInstallHistoryEntry Entry { get; }

        public string Id => Entry.Id;

        public string InstallId => Entry.InstallId;

        public string ModId => Entry.ModId;

        public string ModName => Entry.ModName;

        public string ModVersion => Entry.ModVersion;

        public string ModNameAndVersion => $"{Entry.ModName} v{Entry.ModVersion}";

        public string AuthorDisplay => string.IsNullOrWhiteSpace(Entry.Author) ? "—" : Entry.Author!;

        public string TargetGameRoot => Entry.TargetGameRoot;

        public string PackagePathDisplay => string.IsNullOrWhiteSpace(Entry.PackagePath) ? "(not recorded)" : Entry.PackagePath!;

        public string BackupDirectory => Entry.BackupDirectory;

        public string RestoreManifestPath => Entry.RestoreManifestPath;

        public string FilesCountText => $"{Files.Count} file(s)";

        public string TimestampText => Entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        public string RestoredTimestampText => Entry.RestoredUtc.HasValue
            ? Entry.RestoredUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : "—";

        public IReadOnlyList<ModInstallFileRowViewModel> Files { get; }

        public ModInstallLiveVerification? LastVerification
        {
            get => _lastVerification;
            private set => SetProperty(ref _lastVerification, value);
        }

        public string LiveStatus
        {
            get => _liveStatus;
            private set
            {
                if (SetProperty(ref _liveStatus, value))
                {
                    StatusBadgeText = FormatStatusBadge(value);
                    OnPropertyChanged(nameof(IsRestoredOnDisk));
                    OnPropertyChanged(nameof(IsActiveOnDisk));
                }
            }
        }

        public string StatusBadgeText
        {
            get => _statusBadgeText;
            private set => SetProperty(ref _statusBadgeText, value);
        }

        public string LiveVerificationDetail
        {
            get => _liveVerificationDetail;
            private set => SetProperty(ref _liveVerificationDetail, value);
        }

        public bool CanRestoreOneClick
        {
            get => _canRestoreOneClick;
            private set => SetProperty(ref _canRestoreOneClick, value);
        }

        public bool IsRestoredOnDisk =>
            string.Equals(_liveStatus, ModHistoryStore.StatusRestored, StringComparison.OrdinalIgnoreCase);

        public bool IsActiveOnDisk => !IsRestoredOnDisk;

        public void ApplyVerification(ModInstallLiveVerification verification)
        {
            ArgumentNullException.ThrowIfNull(verification);
            LastVerification = verification;
            LiveStatus = verification.LiveStatus;
            LiveVerificationDetail = verification.Detail;
            CanRestoreOneClick = verification.CanRestoreOneClick;
        }

        public static string FormatStatusBadge(string? liveStatus) => (liveStatus ?? string.Empty).Trim() switch
        {
            ModHistoryStore.StatusApplied => "APPLIED",
            ModHistoryStore.StatusRestored => "RESTORED",
            ModHistoryStore.LiveStatusModifiedExternally => "MODIFIED",
            ModHistoryStore.LiveStatusMissingBackup => "MISSING BACKUP",
            ModHistoryStore.LiveStatusPartiallyRestored => "PARTIAL",
            _ => string.IsNullOrWhiteSpace(liveStatus) ? "UNKNOWN" : liveStatus.ToUpperInvariant()
        };
    }

    public sealed class ModAssetEditRowViewModel
    {
        public ModAssetEditRowViewModel(ModAssetEditHistoryEntry entry)
        {
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
            NormalizedProjectRoot = ModdingHubViewModel.NormalizeFolderPath(entry.ProjectRoot);
            NormalizedSourceFilePath = ModdingHubViewModel.NormalizeFolderPath(entry.SourceFilePath);
        }

        internal string NormalizedProjectRoot { get; }
        internal string NormalizedSourceFilePath { get; }

        public ModAssetEditHistoryEntry Entry { get; }

        public string Id => Entry.Id;

        public string TimestampText => Entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        public string AssetType => Entry.AssetType;

        public string AssetName => string.IsNullOrWhiteSpace(Entry.AssetName) ? $"#{Entry.PathId}" : Entry.AssetName;

        public long PathId => Entry.PathId;

        public string PathIdText => Entry.PathId.ToString(CultureInfo.InvariantCulture);

        public string AssetNameAndPathId => $"{AssetName} (#{PathIdText})";

        public string ProjectRoot => Entry.ProjectRoot;

        public string SourceFileName => string.IsNullOrWhiteSpace(Entry.SourceFilePath)
            ? "—"
            : Path.GetFileName(Entry.SourceFilePath);

        public string SourceFilePath => Entry.SourceFilePath;

        public string OutputFilePath => Entry.OutputFilePath;

        public string BackupFilePath => string.IsNullOrWhiteSpace(Entry.BackupFilePath) ? "—" : Entry.BackupFilePath!;

        public string OutputDirectory => Entry.OutputDirectory;

        public string ReEncryptedBadge => string.IsNullOrWhiteSpace(Entry.ReEncryptedProfileId)
            ? "Plain"
            : $"Re-encrypted: {Entry.ReEncryptedProfileId}";

        public string CatalogUpdatedText => Entry.CatalogUpdated ? "Yes" : "—";

        public string ContainerBadge
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Entry.ContainerSignature))
                {
                    return string.IsNullOrWhiteSpace(Entry.ContainerStorageKind) ? "—" : Entry.ContainerStorageKind!;
                }

                string verPart = Entry.ContainerFormatVersion.HasValue
                    ? $" v{Entry.ContainerFormatVersion.Value.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;
                string compPart = !string.IsNullOrWhiteSpace(Entry.CompressionMode)
                    ? $" ({Entry.CompressionMode})"
                    : string.Empty;
                return $"{Entry.ContainerSignature}{verPart}{compPart}";
            }
        }

        public string Summary => Entry.Summary;
    }

    public sealed class ModBatchQueueRowViewModel
    {
        public ModBatchQueueRowViewModel(ModBatchQueuedItem item, Action<string> removeAction, Func<bool> canRemove)
        {
            Item = item ?? throw new ArgumentNullException(nameof(item));
            ArgumentNullException.ThrowIfNull(removeAction);
            ArgumentNullException.ThrowIfNull(canRemove);

            NormalizedProjectRoot = ModdingHubViewModel.NormalizeFolderPath(item.ProjectRoot);
            NormalizedSourceFilePath = ModdingHubViewModel.NormalizeFolderPath(item.SourceFilePath);
            RemoveCommand = new RelayCommand(() => removeAction(Item.Id), canRemove);
        }

        internal string NormalizedProjectRoot { get; }
        internal string NormalizedSourceFilePath { get; }

        public ModBatchQueuedItem Item { get; }

        public string Id => Item.Id;

        public string TimestampText => Item.QueuedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        public string AssetType => Item.AssetType;

        public string AssetName => string.IsNullOrWhiteSpace(Item.AssetName) ? $"#{Item.PathId}" : Item.AssetName;

        public long PathId => Item.PathId;

        public string PathIdText => Item.PathId.ToString(CultureInfo.InvariantCulture);

        public string AssetNameAndPathId => $"{AssetName} (#{PathIdText})";

        public string SourceFilePath => Item.SourceFilePath;

        public string SourceFileName => string.IsNullOrWhiteSpace(Item.SourceFilePath)
            ? "—"
            : Path.GetFileName(Item.SourceFilePath);

        public string SerializedEntryName => string.IsNullOrWhiteSpace(Item.SerializedEntryName)
            ? "(auto / standalone)"
            : Item.SerializedEntryName!;

        public string ProjectRoot => Item.ProjectRoot ?? string.Empty;

        public string CatalogPath => Item.CatalogPath ?? string.Empty;

        public string Summary => Item.Summary;

        public RelayCommand RemoveCommand { get; }
    }

    public sealed class ModdingHubViewModel : ViewModelBase, IDisposable
    {
        private readonly ModHistoryStore _store;
        private readonly ModBatchQueueService _batchQueue;
        private readonly string _defaultBackupDirectory;
        private readonly List<ModInstallRowViewModel> _allModInstalls = new();
        private readonly List<ModAssetEditRowViewModel> _allAssetEdits = new();
        private readonly List<ModBatchQueueRowViewModel> _allBatchQueueItems = new();
        private readonly BulkObservableCollection<ModInstallRowViewModel> _filteredModInstalls = new();
        private readonly BulkObservableCollection<ModAssetEditRowViewModel> _filteredAssetEdits = new();
        private readonly BulkObservableCollection<ModBatchQueueRowViewModel> _filteredBatchQueueItems = new();
        private readonly BulkObservableCollection<ModInstallFileRowViewModel> _selectedInstallFiles = new();

        private CancellationTokenSource? _reloadCts;
        private int _reloadVersion;
        private int _batchQueueFileCount;
        private string _searchText = string.Empty;
        private bool _filterToCurrentProject;
        private int _selectedTabIndex;
        private int _selectedCompressionModeIndex;
        private bool _isSafetyGuideExpanded = true;
        private bool _isBusy;
        private bool _disposed;
        private string _summaryBadgeText = "0 active mod(s) · 0 restored · 0 verified asset edit(s)";
        private string _statusText = "Ready.";
        private ModInstallRowViewModel? _selectedModInstall;
        private ModAssetEditRowViewModel? _selectedAssetEdit;
        private ModBatchQueueRowViewModel? _selectedBatchQueueItem;

        public ModdingHubViewModel(
            ModHistoryStore? historyStore = null,
            string? currentProjectRoot = null,
            string? defaultBackupDirectory = null,
            ModBatchQueueService? batchQueue = null)
        {
            _store = historyStore ?? ModHistoryStore.Default;
            _batchQueue = batchQueue ?? ModBatchQueueService.Default;
            CurrentProjectRoot = NormalizeFolderPath(currentProjectRoot);
            _defaultBackupDirectory = string.IsNullOrWhiteSpace(defaultBackupDirectory)
                ? Path.Combine(DecryptionHelper.GetUserDataDirectory(), "ModBackups")
                : Path.GetFullPath(defaultBackupDirectory);

            ApplyModCommand = new AsyncRelayCommand(ApplyModAsync, () => !IsBusy);
            RestoreSelectedModCommand = new AsyncRelayCommand(
                RestoreSelectedModAsync,
                () => !IsBusy && SelectedModInstall?.CanRestoreOneClick == true);
            VerifyAllInstallsCommand = new AsyncRelayCommand(
                VerifyAllInstallsAsync,
                () => !IsBusy && _allModInstalls.Count > 0);
            CreateModPackageCommand = new AsyncRelayCommand(CreateModPackageAsync, () => !IsBusy);
            CheckConflictsCommand = new AsyncRelayCommand(CheckConflictsAsync, () => !IsBusy);
            ImportBackupsCommand = new AsyncRelayCommand(ImportBackupsAsync, () => !IsBusy);
            OpenSelectedBackupFolderCommand = new RelayCommand(
                OpenSelectedBackupFolder,
                () => SelectedModInstall != null && !string.IsNullOrWhiteSpace(SelectedModInstall.BackupDirectory));
            OpenSelectedGameFolderCommand = new RelayCommand(
                OpenSelectedGameFolder,
                () => SelectedModInstall != null && !string.IsNullOrWhiteSpace(SelectedModInstall.TargetGameRoot));
            RemoveSelectedInstallFromHistoryCommand = new AsyncRelayCommand(
                RemoveSelectedInstallFromHistoryAsync,
                () => !IsBusy && SelectedModInstall != null);

            OpenSelectedEditOutputFolderCommand = new RelayCommand(
                OpenSelectedEditOutputFolder,
                () => SelectedAssetEdit != null && !string.IsNullOrWhiteSpace(SelectedAssetEdit.OutputDirectory));
            RemoveSelectedEditFromHistoryCommand = new AsyncRelayCommand(
                RemoveSelectedEditFromHistoryAsync,
                () => !IsBusy && SelectedAssetEdit != null);

            ExecuteBatchQueueCommand = new AsyncRelayCommand(
                ExecuteBatchQueueAsync,
                () => !IsBusy && _allBatchQueueItems.Count > 0);
            ExecuteBatchAndPackModCommand = new AsyncRelayCommand(
                ExecuteBatchAndPackModAsync,
                () => !IsBusy && _allBatchQueueItems.Count > 0);
            RemoveSelectedQueueItemCommand = new RelayCommand(
                RemoveSelectedQueueItem,
                () => !IsBusy && SelectedBatchQueueItem != null);
            ClearBatchQueueCommand = new AsyncRelayCommand(
                ClearBatchQueueAsync,
                () => !IsBusy && _allBatchQueueItems.Count > 0);

            RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
            CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

            _batchQueue.QueueChanged += OnBatchQueueChanged;
            ReloadFromStore(preserveSelectedInstallId: null, preserveSelectedEditId: null);
        }

        public event Action? RequestClose;

        public Func<Task<string?>>? PickModPackageAsync { get; set; }
        public Func<Task<IReadOnlyList<string>>>? PickMultipleModPackagesAsync { get; set; }
        public Func<string, string?, Task<string?>>? PickFolderAsync { get; set; }
        public Func<string, string, Task<bool>>? ConfirmActionAsync { get; set; }
        public Func<string, string, Task>? ShowMessageAsync { get; set; }
        public Func<string, string, Task>? ShowErrorAsync { get; set; }
        public Action<string>? OpenFolderInShell { get; set; }
        public Action<Action>? DispatchToUi { get; set; }

        public string DialogTitle => "Modding Hub & History";

        public string CurrentProjectRoot { get; }

        public bool HasCurrentProject => !string.IsNullOrWhiteSpace(CurrentProjectRoot);

        public string DefaultBackupDirectory => _defaultBackupDirectory;

        public ObservableCollection<ModInstallRowViewModel> FilteredModInstalls => _filteredModInstalls;

        public ObservableCollection<ModAssetEditRowViewModel> FilteredAssetEdits => _filteredAssetEdits;

        public ObservableCollection<ModBatchQueueRowViewModel> FilteredBatchQueueItems => _filteredBatchQueueItems;

        public ObservableCollection<ModInstallFileRowViewModel> SelectedInstallFiles => _selectedInstallFiles;

        public IReadOnlyList<string> CompressionModeOptions { get; } = new[]
        {
            "LZ4HC (Recommended)",
            "LZ4 (Fast)",
            "None (Uncompressed)",
            "LZMA (Legacy / High Ratio)",
            "Zstd (Modern)",
            "Preserve Source Compression"
        };

        public int SelectedCompressionModeIndex
        {
            get => _selectedCompressionModeIndex;
            set
            {
                int clamped = Math.Clamp(value, 0, CompressionModeOptions.Count - 1);
                if (SetProperty(ref _selectedCompressionModeIndex, clamped))
                {
                    OnPropertyChanged(nameof(SelectedCompressionMode));
                    OnPropertyChanged(nameof(SelectedCompressionOverride));
                    OnPropertyChanged(nameof(BatchQueueGroupSummaryText));
                }
            }
        }

        public UnityFsCompressionMode SelectedCompressionMode => _selectedCompressionModeIndex switch
        {
            1 => UnityFsCompressionMode.Lz4,
            2 => UnityFsCompressionMode.None,
            3 => UnityFsCompressionMode.Lzma,
            4 => UnityFsCompressionMode.Zstd,
            _ => UnityFsCompressionMode.Lz4HC
        };

        public UnityFsCompressionMode? SelectedCompressionOverride => _selectedCompressionModeIndex switch
        {
            0 => UnityFsCompressionMode.Lz4HC,
            1 => UnityFsCompressionMode.Lz4,
            2 => UnityFsCompressionMode.None,
            3 => UnityFsCompressionMode.Lzma,
            4 => UnityFsCompressionMode.Zstd,
            5 => null,
            _ => null
        };

        public IReadOnlyList<string> PrecheckBatchQueueCapabilities()
            => PrecheckBatchQueueCapabilities(SelectedCompressionOverride);

        public IReadOnlyList<string> PrecheckBatchQueueCapabilities(UnityFsCompressionMode? requestedCompression)
        {
            var issues = new List<string>();
            var groups = _batchQueue.GroupBySourceFile();
            foreach (var group in groups)
            {
                string sourcePath = group.Key;
                string fileName = Path.GetFileName(sourcePath);
                if (!File.Exists(sourcePath))
                {
                    issues.Add($"- {fileName}: source file does not exist on disk ('{sourcePath}').");
                    continue;
                }

                try
                {
                    DecryptionHelper.LoadLocalProfilesAndPlugins(Path.GetDirectoryName(sourcePath));
                }
                catch
                {
                }

                ContainerCapabilityProbeResult probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourcePath);
                if (!probe.CanRepack)
                {
                    issues.Add($"- {fileName} ({probe.StorageKind}, {probe.CompressionKind}): ReadOnly — {probe.DiagnosticReason}");
                    continue;
                }

                bool isBundle = EditedCopyFiles.IsBundleContainer(probe)
                    || (probe.StorageKind == ContainerStorageKind.Unknown && EditedCopyFiles.ProbeIsUnityBundle(sourcePath));
                if (isBundle
                    && requestedCompression.HasValue
                    && probe.SupportedOutputCompressions.Count > 0
                    && !probe.SupportedOutputCompressions.Contains(requestedCompression.Value))
                {
                    string containerLabel = !string.IsNullOrWhiteSpace(probe.BundleSignature)
                        ? $"{probe.BundleSignature} v{probe.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                        : probe.StorageKind.ToString();
                    string supported = string.Join(", ", probe.SupportedOutputCompressions);
                    issues.Add($"- {fileName} ({containerLabel}): compression '{requestedCompression.Value}' is unsupported (supported: {supported}). Select 'Preserve Source Compression' or a compatible codec.");
                }
            }

            return issues;
        }

        public bool HasSelectedModInstall => _selectedModInstall != null;

        public bool HasSelectedAssetEdit => _selectedAssetEdit != null;

        public bool HasSelectedBatchQueueItem => _selectedBatchQueueItem != null;

        public bool HasNoModInstalls => FilteredModInstalls.Count == 0;

        public bool HasNoAssetEdits => FilteredAssetEdits.Count == 0;

        public bool HasNoBatchQueueItems => FilteredBatchQueueItems.Count == 0;

        public int BatchQueueCount => _allBatchQueueItems.Count;

        public int BatchQueueFileCount => _batchQueueFileCount;

        public string BatchQueueTabHeader => BatchQueueCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Batch Queue ({BatchQueueCount})")
            : "Batch Queue";

        public string BatchQueueGroupSummaryText => BatchQueueCount == 0
            ? "Batch Queue is empty — use 'Add to Batch Queue' in any asset editor (Material, MonoBehaviour, Texture2D, Mesh, AudioClip, AnimationClip, TextAsset) to stage edits for single-pass repacking."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{BatchQueueCount} queued edit(s) across {BatchQueueFileCount} bundle/asset file(s) — each file will be repacked & verified once.");

        public bool IsSafetyGuideExpanded
        {
            get => _isSafetyGuideExpanded;
            set => SetProperty(ref _isSafetyGuideExpanded, value);
        }

        public int SelectedTabIndex
        {
            get => _selectedTabIndex;
            set
            {
                int clamped = Math.Clamp(value, 0, 2);
                if (SetProperty(ref _selectedTabIndex, clamped))
                {
                    OnPropertyChanged(nameof(IsInstalledModsTab));
                    OnPropertyChanged(nameof(IsAssetEditsTab));
                    OnPropertyChanged(nameof(IsBatchQueueTab));
                }
            }
        }

        public bool IsInstalledModsTab => _selectedTabIndex == 0;

        public bool IsAssetEditsTab => _selectedTabIndex == 1;

        public bool IsBatchQueueTab => _selectedTabIndex == 2;

        public string SearchText
        {
            get => _searchText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _searchText, normalized))
                {
                    RebuildFilteredCollections();
                }
            }
        }

        public bool FilterToCurrentProject
        {
            get => _filterToCurrentProject;
            set
            {
                if (SetProperty(ref _filterToCurrentProject, value))
                {
                    RebuildFilteredCollections();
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
                    NotifyAllCommands(includeRowRemoveCommands: true);
                }
            }
        }

        public string SummaryBadgeText
        {
            get => _summaryBadgeText;
            private set => SetProperty(ref _summaryBadgeText, value);
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public ModInstallRowViewModel? SelectedModInstall
        {
            get => _selectedModInstall;
            set
            {
                if (SetProperty(ref _selectedModInstall, value))
                {
                    OnPropertyChanged(nameof(HasSelectedModInstall));
                    RebuildSelectedInstallFiles();
                    NotifyAllCommands();
                }
            }
        }

        public ModAssetEditRowViewModel? SelectedAssetEdit
        {
            get => _selectedAssetEdit;
            set
            {
                if (SetProperty(ref _selectedAssetEdit, value))
                {
                    OnPropertyChanged(nameof(HasSelectedAssetEdit));
                    NotifyAllCommands();
                }
            }
        }

        public ModBatchQueueRowViewModel? SelectedBatchQueueItem
        {
            get => _selectedBatchQueueItem;
            set
            {
                if (SetProperty(ref _selectedBatchQueueItem, value))
                {
                    OnPropertyChanged(nameof(HasSelectedBatchQueueItem));
                    NotifyAllCommands();
                }
            }
        }

        public AsyncRelayCommand ApplyModCommand { get; }
        public AsyncRelayCommand RestoreSelectedModCommand { get; }
        public AsyncRelayCommand VerifyAllInstallsCommand { get; }
        public AsyncRelayCommand CreateModPackageCommand { get; }
        public AsyncRelayCommand CheckConflictsCommand { get; }
        public AsyncRelayCommand ImportBackupsCommand { get; }
        public RelayCommand OpenSelectedBackupFolderCommand { get; }
        public RelayCommand OpenSelectedGameFolderCommand { get; }
        public AsyncRelayCommand RemoveSelectedInstallFromHistoryCommand { get; }
        public RelayCommand OpenSelectedEditOutputFolderCommand { get; }
        public AsyncRelayCommand RemoveSelectedEditFromHistoryCommand { get; }
        public AsyncRelayCommand ExecuteBatchQueueCommand { get; }
        public AsyncRelayCommand ExecuteBatchAndPackModCommand { get; }
        public RelayCommand RemoveSelectedQueueItemCommand { get; }
        public AsyncRelayCommand ClearBatchQueueCommand { get; }
        public AsyncRelayCommand RefreshCommand { get; }
        public RelayCommand CloseCommand { get; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _batchQueue.QueueChanged -= OnBatchQueueChanged;
            CancelPendingReload();
        }

        public void ReloadFromStore(string? preserveSelectedInstallId = null, string? preserveSelectedEditId = null)
        {
            var snapshot = ModPackageUseCases.LoadModHistory(_store);
            var manifestFlags = new bool[snapshot.ModInstalls.Count];
            for (int i = 0; i < snapshot.ModInstalls.Count; i++)
            {
                string? manifestPath = snapshot.ModInstalls[i].RestoreManifestPath;
                manifestFlags[i] = !string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath);
            }

            ApplyStoreSnapshot(snapshot, manifestFlags, preserveSelectedInstallId, preserveSelectedEditId);
        }

        public async Task ReloadFromStoreAsync(
            string? preserveSelectedInstallId = null,
            string? preserveSelectedEditId = null,
            CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                return;
            }

            CancelPendingReload();
            var nextCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _reloadCts = nextCts;
            int version = ++_reloadVersion;

            try
            {
                var ct = nextCts.Token;
                var (snapshot, manifestFlags) = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var loaded = ModPackageUseCases.LoadModHistory(_store);
                    var flags = new bool[loaded.ModInstalls.Count];
                    for (int i = 0; i < loaded.ModInstalls.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string? manifestPath = loaded.ModInstalls[i].RestoreManifestPath;
                        flags[i] = !string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath);
                    }

                    return (loaded, flags);
                }, ct);

                if (_disposed || version != _reloadVersion || ct.IsCancellationRequested)
                {
                    return;
                }

                ApplyStoreSnapshot(snapshot, manifestFlags, preserveSelectedInstallId, preserveSelectedEditId);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(_reloadCts, nextCts))
                {
                    _reloadCts = null;
                }

                nextCts.Dispose();
            }
        }

        private void ApplyStoreSnapshot(
            ModHistoryDocument snapshot,
            bool[] manifestFlags,
            string? preserveSelectedInstallId,
            string? preserveSelectedEditId)
        {
            var previousVerifications = _allModInstalls
                .Where(static r => r.LastVerification != null)
                .ToDictionary(static r => r.InstallId, static r => r.LastVerification!, StringComparer.OrdinalIgnoreCase);

            _allModInstalls.Clear();
            _allModInstalls.EnsureCapacity(snapshot.ModInstalls.Count);
            for (int i = 0; i < snapshot.ModInstalls.Count; i++)
            {
                var entry = snapshot.ModInstalls[i];
                var row = new ModInstallRowViewModel(entry, manifestFlags[i]);
                if (previousVerifications.TryGetValue(entry.InstallId, out var prevVerif))
                {
                    row.ApplyVerification(prevVerif);
                }

                _allModInstalls.Add(row);
            }

            _allAssetEdits.Clear();
            _allAssetEdits.EnsureCapacity(snapshot.AssetEdits.Count);
            for (int i = 0; i < snapshot.AssetEdits.Count; i++)
            {
                _allAssetEdits.Add(new ModAssetEditRowViewModel(snapshot.AssetEdits[i]));
            }

            RefreshBatchQueueBackingList();
            RebuildFilteredCollections(preserveSelectedInstallId, preserveSelectedEditId, SelectedBatchQueueItem?.Id);
            NotifyBatchQueueSummaryProperties();
            UpdateSummaryBadge();
            NotifyAllCommands();
        }

        private void CancelPendingReload()
        {
            var cts = _reloadCts;
            _reloadCts = null;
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
        }

        private async Task RefreshAsync()
        {
            string? selectedInstallId = SelectedModInstall?.InstallId;
            string? selectedEditId = SelectedAssetEdit?.Id;
            await ReloadFromStoreAsync(selectedInstallId, selectedEditId);

            if (_allModInstalls.Count > 0)
            {
                await VerifyAllInstallsAsync();
            }
            else
            {
                StatusText = $"Loaded {_allAssetEdits.Count} verified asset edit(s) and 0 tracked mod install(s).";
            }
        }

        private async Task VerifyAllInstallsAsync()
        {
            if (_allModInstalls.Count == 0)
            {
                StatusText = "No tracked mod installs to verify.";
                return;
            }

            IsBusy = true;
            StatusText = $"Verifying {_allModInstalls.Count} tracked mod install(s) on disk...";
            try
            {
                var snapshot = _allModInstalls.ToArray();
                var results = await Task.Run(() =>
                {
                    var list = new List<(ModInstallRowViewModel Row, ModInstallLiveVerification Verification)>(snapshot.Length);
                    foreach (var row in snapshot)
                    {
                        var verification = ModPackageUseCases.VerifyModInstallOnDisk(row.Entry, _store);
                        list.Add((row, verification));
                    }
                    return list;
                });

                foreach (var (row, verification) in results)
                {
                    row.ApplyVerification(verification);
                }

                UpdateSummaryBadge();
                NotifyAllCommands();
                StatusText = $"Verified {results.Count} mod install(s) on disk.";
            }
            catch (Exception ex)
            {
                StatusText = $"Integrity verification failed: {ex.Message}";
                await ShowErrorSafeAsync("Verify Integrity Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ApplyModAsync()
        {
            if (PickModPackageAsync == null)
            {
                return;
            }

            string? packagePath = await PickModPackageAsync();
            if (string.IsNullOrWhiteSpace(packagePath))
            {
                return;
            }

            string? targetGameRoot = HasCurrentProject ? CurrentProjectRoot : null;
            if (PickFolderAsync != null)
            {
                targetGameRoot = await PickFolderAsync(
                    "Step 1/2: Select target game folder to apply mod",
                    HasCurrentProject ? CurrentProjectRoot : null);
            }

            if (string.IsNullOrWhiteSpace(targetGameRoot))
            {
                return;
            }

            await Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(_defaultBackupDirectory);
                }
                catch
                {
                }
            });

            string? backupRoot = _defaultBackupDirectory;
            if (PickFolderAsync != null)
            {
                backupRoot = await PickFolderAsync(
                    "Step 2/2: Select backup folder for original files & restore manifest",
                    _defaultBackupDirectory);
            }

            if (string.IsNullOrWhiteSpace(backupRoot))
            {
                return;
            }

            IsBusy = true;
            StatusText = "Validating mod package compatibility...";
            try
            {
                var compatibility = await Task.Run(() =>
                    ModPackageUseCases.ValidateModPatchPackage(packagePath, targetGameRoot));

                if (compatibility.IsAlreadyApplied)
                {
                    StatusText = $"Mod '{compatibility.ModName}' is already applied to '{targetGameRoot}'.";
                    await ShowMessageSafeAsync(
                        "Apply Mod Patch Package",
                        $"Mod '{compatibility.ModName}' (v{compatibility.ModVersion}) is already applied to:\n{targetGameRoot}");
                    return;
                }

                bool allowHashMismatch = false;
                if (!compatibility.IsCompatible)
                {
                    var blocking = compatibility.FileStatuses
                        .Where(static s => s.Status is not ModFileCompatibilityState.Match
                            and not ModFileCompatibilityState.AlreadyApplied
                            and not ModFileCompatibilityState.OriginalHashMismatch)
                        .ToList();

                    var mismatches = compatibility.FileStatuses
                        .Where(static s => s.Status == ModFileCompatibilityState.OriginalHashMismatch)
                        .ToList();

                    if (blocking.Count > 0 || mismatches.Count == 0)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine($"Mod '{compatibility.ModName}' (v{compatibility.ModVersion}) is not compatible with '{targetGameRoot}':");
                        sb.AppendLine();
                        foreach (var issue in compatibility.FileStatuses.Where(static s => s.Status != ModFileCompatibilityState.Match).Take(12))
                        {
                            sb.AppendLine($"- [{issue.Status}] {issue.RelativePath}: {issue.Message}");
                        }
                        StatusText = "Mod compatibility check failed.";
                        await ShowErrorSafeAsync("Incompatible Mod Package", sb.ToString().TrimEnd());
                        return;
                    }

                    string mismatchPrompt =
                        $"{mismatches.Count} target file(s) do not match the expected original SHA-256 hash recorded in '{compatibility.ModName}'.\n\n" +
                        "Apply anyway and still back up the current target files for 1-click restore?";
                    bool proceed = ConfirmActionAsync != null && await ConfirmActionAsync("Original Hash Mismatch", mismatchPrompt);
                    if (!proceed)
                    {
                        StatusText = "Mod apply cancelled due to hash mismatch.";
                        return;
                    }
                    allowHashMismatch = true;
                }

                StatusText = $"Applying mod '{compatibility.ModName}' with verified backup...";
                var result = await Task.Run(() =>
                    ModPackageUseCases.ApplyModPatchPackage(
                        packagePath,
                        targetGameRoot,
                        backupRoot,
                        allowOriginalHashMismatch: allowHashMismatch,
                        historyStore: _store));

                await ReloadFromStoreAsync(preserveSelectedInstallId: result.Manifest.InstallId, preserveSelectedEditId: SelectedAssetEdit?.Id);

                var appliedRow = _allModInstalls.FirstOrDefault(r =>
                    string.Equals(r.InstallId, result.Manifest.InstallId, StringComparison.OrdinalIgnoreCase));
                if (appliedRow != null)
                {
                    var live = await Task.Run(() => ModPackageUseCases.VerifyModInstallOnDisk(appliedRow.Entry, _store));
                    appliedRow.ApplyVerification(live);
                    SelectedModInstall = FilteredModInstalls.FirstOrDefault(r =>
                        string.Equals(r.InstallId, appliedRow.InstallId, StringComparison.OrdinalIgnoreCase)) ?? SelectedModInstall;
                    UpdateSummaryBadge();
                    NotifyAllCommands();
                }

                StatusText = $"Applied mod '{result.Manifest.ModName}' ({result.Manifest.Entries.Count} file(s)).";
                await ShowMessageSafeAsync(
                    "Mod Applied Safely",
                    $"Mod '{result.Manifest.ModName}' (v{result.Manifest.ModVersion}) applied safely.\n\n" +
                    $"Changed files: {result.Manifest.Entries.Count}\n" +
                    $"Backup folder: {result.BackupDirectory}\n" +
                    $"Restore manifest: {result.RestoreManifestPath}\n\n" +
                    "Use 'Restore Original (1-Click)' anytime to revert back to your original game files.");
            }
            catch (Exception ex)
            {
                StatusText = $"Mod apply failed: {ex.Message}";
                await ShowErrorSafeAsync("Apply Mod Patch Package Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task RestoreSelectedModAsync()
        {
            var row = SelectedModInstall;
            if (row == null || !row.CanRestoreOneClick)
            {
                return;
            }

            if (ConfirmActionAsync != null)
            {
                string prompt =
                    $"Restore original files for '{row.ModNameAndVersion}'?\n\n" +
                    $"Target game folder: {row.TargetGameRoot}\n" +
                    $"Restore manifest: {row.RestoreManifestPath}\n\n" +
                    "AssetStudio will verify backup SHA-256 hashes, restore every overridden file, and remove mod-added files. Your backup files will be preserved.";
                if (!await ConfirmActionAsync("Restore Original Files (1-Click)", prompt))
                {
                    return;
                }
            }

            IsBusy = true;
            StatusText = $"Restoring original files for '{row.ModNameAndVersion}'...";
            try
            {
                string installId = row.InstallId;
                var result = await Task.Run(() =>
                    ModPackageUseCases.RestoreModPatchPackage(
                        row.RestoreManifestPath,
                        row.TargetGameRoot,
                        deleteBackupAfterRestore: false,
                        historyStore: _store));

                await ReloadFromStoreAsync(preserveSelectedInstallId: installId, preserveSelectedEditId: SelectedAssetEdit?.Id);

                var restoredRow = _allModInstalls.FirstOrDefault(r =>
                    string.Equals(r.InstallId, installId, StringComparison.OrdinalIgnoreCase));
                if (restoredRow != null)
                {
                    var live = await Task.Run(() => ModPackageUseCases.VerifyModInstallOnDisk(restoredRow.Entry, _store));
                    restoredRow.ApplyVerification(live);
                    SelectedModInstall = FilteredModInstalls.FirstOrDefault(r =>
                        string.Equals(r.InstallId, installId, StringComparison.OrdinalIgnoreCase)) ?? SelectedModInstall;
                    UpdateSummaryBadge();
                    NotifyAllCommands();
                }

                StatusText = $"Restored {result.RestoredFileCount} original file(s) and removed {result.RemovedAddedFileCount} added file(s).";
                await ShowMessageSafeAsync(
                    "Original Files Restored",
                    $"Game folder restored successfully for '{row.ModNameAndVersion}'.\n\n" +
                    $"Original files restored: {result.RestoredFileCount}\n" +
                    $"Mod-added files removed: {result.RemovedAddedFileCount}");
            }
            catch (Exception ex)
            {
                StatusText = $"Restore failed: {ex.Message}";
                await ShowErrorSafeAsync("Restore Original Files Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task CreateModPackageAsync()
        {
            if (PickFolderAsync == null)
            {
                return;
            }

            string? originalDir = await PickFolderAsync(
                "Step 1/3: Select ORIGINAL (unmodified) game folder",
                HasCurrentProject ? CurrentProjectRoot : null);
            if (string.IsNullOrWhiteSpace(originalDir))
            {
                return;
            }

            string? modifiedDir = await PickFolderAsync("Step 2/3: Select MODIFIED folder containing edited files", null);
            if (string.IsNullOrWhiteSpace(modifiedDir))
            {
                return;
            }

            string? outputDir = await PickFolderAsync("Step 3/3: Select output folder for the .asmod patch package", null);
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return;
            }

            IsBusy = true;
            StatusText = "Building non-destructive .asmod patch package...";
            try
            {
                string modBaseName = Path.GetFileName(Path.TrimEndingDirectorySeparator(modifiedDir));
                if (string.IsNullOrWhiteSpace(modBaseName))
                {
                    modBaseName = "mod_patch";
                }

                string modId = AssetExportHelper.FixFileName(modBaseName).ToLowerInvariant().Replace(' ', '-');
                string packagePath = Path.Combine(
                    outputDir,
                    $"{modId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{ModPatchPackage.DefaultPackageExtension}");
                var metadata = new ModPatchMetadata(modId, modBaseName, "1.0.0");

                var manifest = await Task.Run(() =>
                    ModPackageUseCases.CreateModPatchPackageFromDiff(
                        originalDir,
                        modifiedDir,
                        metadata,
                        packagePath,
                        asZipArchive: true));

                StatusText = $"Created mod patch package ({manifest.Entries.Count} file(s)): {packagePath}";
                await ShowMessageSafeAsync(
                    "Mod Patch Package Created",
                    $"Created .asmod package successfully.\n\n" +
                    $"Package: {packagePath}\n" +
                    $"Mod ID: {manifest.Id} v{manifest.Version}\n" +
                    $"Files included: {manifest.Entries.Count}");
            }
            catch (Exception ex)
            {
                StatusText = $"Create .asmod package failed: {ex.Message}";
                await ShowErrorSafeAsync("Create .asmod Package Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task CheckConflictsAsync()
        {
            if (PickMultipleModPackagesAsync == null)
            {
                return;
            }

            var packages = await PickMultipleModPackagesAsync();
            if (packages == null || packages.Count < 2)
            {
                if (packages != null && packages.Count == 1)
                {
                    StatusText = "Select at least two .asmod packages to check for file conflicts.";
                    await ShowMessageSafeAsync("Check Mod Conflicts", "Select at least two .asmod packages to check for conflicts.");
                }
                return;
            }

            IsBusy = true;
            StatusText = $"Checking {packages.Count} mod package(s) for overlapping files...";
            try
            {
                var conflicts = await Task.Run(() => ModPackageUseCases.DetectModPackageConflicts(packages));
                if (conflicts.Count == 0)
                {
                    StatusText = $"No conflicts detected across {packages.Count} mod package(s).";
                    await ShowMessageSafeAsync(
                        "Mod Conflict Check",
                        $"No conflicts detected across the {packages.Count} selected mod package(s).");
                }
                else
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"Detected {conflicts.Count} conflicting relative path(s):");
                    sb.AppendLine();
                    foreach (var conflict in conflicts)
                    {
                        string participants = string.Join(", ", conflict.Packages.Select(static p => $"{p.ModName} ({p.ModId}, {p.Operation})"));
                        sb.AppendLine($"- {conflict.RelativePath}: {participants}");
                    }

                    StatusText = $"Detected {conflicts.Count} conflicting file path(s).";
                    await ShowMessageSafeAsync("Mod Conflicts Detected", sb.ToString().TrimEnd());
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Conflict check failed: {ex.Message}";
                await ShowErrorSafeAsync("Check Mod Conflicts Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ImportBackupsAsync()
        {
            if (PickFolderAsync == null)
            {
                return;
            }

            string? folder = await PickFolderAsync(
                "Select folder to scan for mod backups (restore-manifest.json)",
                _defaultBackupDirectory);
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            IsBusy = true;
            StatusText = $"Scanning '{folder}' for mod backup manifests...";
            try
            {
                int imported = await Task.Run(() => ModPackageUseCases.ImportModBackupsFromDirectory(folder, _store));
                await ReloadFromStoreAsync(SelectedModInstall?.InstallId, SelectedAssetEdit?.Id);

                if (_allModInstalls.Count > 0 && imported > 0)
                {
                    var snapshot = _allModInstalls.ToArray();
                    var verifications = await Task.Run(() =>
                        snapshot.Select(r => (Row: r, Verification: ModPackageUseCases.VerifyModInstallOnDisk(r.Entry, _store))).ToList());
                    foreach (var (row, verification) in verifications)
                    {
                        row.ApplyVerification(verification);
                    }
                    UpdateSummaryBadge();
                    NotifyAllCommands();
                }

                StatusText = imported > 0
                    ? $"Imported {imported} mod backup manifest(s) from '{folder}'."
                    : $"No new mod backup manifests found in '{folder}'.";
                await ShowMessageSafeAsync("Import Mod Backups", StatusText);
            }
            catch (Exception ex)
            {
                StatusText = $"Import backups failed: {ex.Message}";
                await ShowErrorSafeAsync("Import Mod Backups Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OpenSelectedBackupFolder()
        {
            var path = SelectedModInstall?.BackupDirectory;
            OpenFolderSafe(path, "backup folder");
        }

        private void OpenSelectedGameFolder()
        {
            var path = SelectedModInstall?.TargetGameRoot;
            OpenFolderSafe(path, "target game folder");
        }

        private void OpenSelectedEditOutputFolder()
        {
            var path = SelectedAssetEdit?.OutputDirectory;
            OpenFolderSafe(path, "output folder");
        }

        private void OpenFolderSafe(string? folderPath, string label)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            if (!Directory.Exists(folderPath))
            {
                StatusText = $"The {label} does not exist on disk: {folderPath}";
                return;
            }

            OpenFolderInShell?.Invoke(folderPath);
            StatusText = $"Opened {label}: {folderPath}";
        }

        private async Task RemoveSelectedInstallFromHistoryAsync()
        {
            var row = SelectedModInstall;
            if (row == null)
            {
                return;
            }

            if (ConfirmActionAsync != null)
            {
                string prompt =
                    $"Remove '{row.ModNameAndVersion}' from Modding History?\n\n" +
                    "Only the history entry will be removed. No game files or backup files on disk will be deleted.";
                if (!await ConfirmActionAsync("Remove from History", prompt))
                {
                    return;
                }
            }

            bool removed = _store.RemoveModInstall(row.Id);
            await ReloadFromStoreAsync(preserveSelectedInstallId: null, preserveSelectedEditId: SelectedAssetEdit?.Id);
            StatusText = removed
                ? $"Removed '{row.ModNameAndVersion}' from history (no game or backup files were deleted)."
                : "History entry was already removed.";
        }

        private async Task RemoveSelectedEditFromHistoryAsync()
        {
            var row = SelectedAssetEdit;
            if (row == null)
            {
                return;
            }

            if (ConfirmActionAsync != null)
            {
                string prompt =
                    $"Remove '{row.AssetType} {row.AssetNameAndPathId}' from Asset Edit History?\n\n" +
                    "Only the history entry will be removed. No files on disk will be deleted.";
                if (!await ConfirmActionAsync("Remove from History", prompt))
                {
                    return;
                }
            }

            bool removed = _store.RemoveAssetEdit(row.Id);
            await ReloadFromStoreAsync(preserveSelectedInstallId: SelectedModInstall?.InstallId, preserveSelectedEditId: null);
            StatusText = removed
                ? "Removed asset edit entry from history (no files on disk were deleted)."
                : "History entry was already removed.";
        }

        private void OnBatchQueueChanged()
        {
            if (_disposed)
            {
                return;
            }

            void Apply()
            {
                if (_disposed)
                {
                    return;
                }

                string? selectedQueueId = _selectedBatchQueueItem?.Id;
                RefreshBatchQueueBackingList();
                RebuildFilteredBatchQueue(selectedQueueId);
                NotifyBatchQueueSummaryProperties();
                UpdateSummaryBadge();
                NotifyAllCommands();
            }

            var dispatch = DispatchToUi;
            if (dispatch != null)
            {
                dispatch(Apply);
            }
            else
            {
                Apply();
            }
        }

        private void RefreshBatchQueueBackingList()
        {
            var snapshot = _batchQueue.GetSnapshot();
            _allBatchQueueItems.Clear();
            _allBatchQueueItems.EnsureCapacity(snapshot.Count);
            var distinctFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < snapshot.Count; i++)
            {
                var queued = snapshot[i];
                _allBatchQueueItems.Add(new ModBatchQueueRowViewModel(queued, RemoveQueueItemById, () => !IsBusy));
                distinctFiles.Add(queued.SourceFilePath);
            }

            _batchQueueFileCount = distinctFiles.Count;
        }

        private void RemoveQueueItemById(string id)
        {
            if (IsBusy || string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            if (_batchQueue.Remove(id))
            {
                StatusText = $"Removed queued edit. {_batchQueue.Count} item(s) remaining in Batch Queue.";
            }
        }

        private void RemoveSelectedQueueItem()
        {
            var selected = SelectedBatchQueueItem;
            if (selected == null)
            {
                return;
            }

            RemoveQueueItemById(selected.Id);
        }

        private async Task ClearBatchQueueAsync()
        {
            int count = _batchQueue.Count;
            if (count == 0)
            {
                return;
            }

            if (ConfirmActionAsync != null)
            {
                bool confirmed = await ConfirmActionAsync(
                    "Clear Batch Queue",
                    $"Remove all {count} staged edit(s) from the Batch Queue?\n\nNo files on disk will be modified or deleted.");
                if (!confirmed)
                {
                    return;
                }
            }

            _batchQueue.Clear();
            StatusText = "Cleared all staged edits from the Batch Queue.";
        }

        private async Task ExecuteBatchQueueAsync()
        {
            if (_batchQueue.Count == 0 || PickFolderAsync == null)
            {
                return;
            }

            UnityFsCompressionMode? compression = SelectedCompressionOverride;
            IReadOnlyList<string> precheckIssues = await Task.Run(() => PrecheckBatchQueueCapabilities(compression));
            if (precheckIssues.Count > 0)
            {
                string detail = "One or more queued containers cannot be repacked with the selected settings:\n\n"
                    + string.Join("\n", precheckIssues);
                StatusText = $"Batch capability pre-check blocked execution ({precheckIssues.Count} issue(s)).";
                await ShowErrorSafeAsync("Batch Capability Pre-Check Failed", detail);
                return;
            }

            string? outputRoot = await PickFolderAsync(
                "Select destination folder for batch-repacked verified copies (original files are never modified)",
                null);
            if (string.IsNullOrWhiteSpace(outputRoot))
            {
                return;
            }

            IsBusy = true;
            StatusText = $"Executing {_batchQueue.Count} queued edit(s) across {BatchQueueFileCount} file(s)...";
            try
            {
                var result = await Task.Run(() => _batchQueue.ExecuteQueue(
                    outputRootDirectory: outputRoot,
                    compression: compression,
                    clearQueueOnSuccess: true,
                    alsoBuildModPackage: false,
                    historyStore: _store));

                await ReloadFromStoreAsync(SelectedModInstall?.InstallId, SelectedAssetEdit?.Id);

                var sb = new StringBuilder();
                sb.AppendLine($"Batch execution completed safely (original source files were not modified).");
                sb.AppendLine();
                sb.AppendLine($"Total edits applied: {result.TotalOperationsApplied}");
                sb.AppendLine($"Files repacked (single pass per file): {result.TotalFilesRepacked}");
                sb.AppendLine($"Output root: {result.OutputRootDirectory}");
                sb.AppendLine();
                foreach (var file in result.Files)
                {
                    string containerName = !string.IsNullOrWhiteSpace(file.ContainerSignature)
                        ? $"{file.ContainerSignature} ({file.CompressionMode})"
                        : (file.IsUnityFsBundle ? $"UnityFS ({file.CompressionMode})" : "Standalone");
                    string encNote = !string.IsNullOrWhiteSpace(file.ReEncryptedProfileId)
                        ? $" [Re-encrypted: {file.ReEncryptedProfileId}]"
                        : string.Empty;
                    string catNote = file.CatalogUpdate != null
                        ? $" [Catalog CRC 0x{file.CatalogUpdate.NewCrc32:X8}]"
                        : string.Empty;
                    sb.AppendLine($"- {Path.GetFileName(file.SourceFilePath)} ({containerName}, {file.OperationCount} edit(s)){encNote}{catNote}");
                    sb.AppendLine($"    Edited: {file.EditedFilePath}");
                }

                StatusText = $"Batch complete: applied {result.TotalOperationsApplied} edit(s) across {result.TotalFilesRepacked} file(s).";
                await ShowMessageSafeAsync("Batch Queue Executed", sb.ToString().TrimEnd());
            }
            catch (Exception ex)
            {
                StatusText = $"Batch execution failed: {ex.Message}";
                await ShowErrorSafeAsync("Batch Queue Execution Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ExecuteBatchAndPackModAsync()
        {
            if (_batchQueue.Count == 0 || PickFolderAsync == null)
            {
                return;
            }

            UnityFsCompressionMode? compression = SelectedCompressionOverride;
            IReadOnlyList<string> precheckIssues = await Task.Run(() => PrecheckBatchQueueCapabilities(compression));
            if (precheckIssues.Count > 0)
            {
                string detail = "One or more queued containers cannot be repacked with the selected settings:\n\n"
                    + string.Join("\n", precheckIssues);
                StatusText = $"Batch capability pre-check blocked execution ({precheckIssues.Count} issue(s)).";
                await ShowErrorSafeAsync("Batch Capability Pre-Check Failed", detail);
                return;
            }

            string? suggestedGameRoot = HasCurrentProject
                ? CurrentProjectRoot
                : _allBatchQueueItems.Select(static x => x.ProjectRoot).FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));

            string? gameRoot = await PickFolderAsync(
                "Step 1/2: Select ORIGINAL game folder (all queued source files must be inside this folder)",
                suggestedGameRoot);
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                return;
            }

            string? outputRoot = await PickFolderAsync(
                "Step 2/2: Select output folder for verified copies and .asmod package",
                null);
            if (string.IsNullOrWhiteSpace(outputRoot))
            {
                return;
            }

            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(gameRoot));
            if (string.IsNullOrWhiteSpace(folderName))
            {
                folderName = "batch_mod";
            }

            string modId = AssetExportHelper.FixFileName(folderName).ToLowerInvariant().Replace(' ', '-');
            if (string.IsNullOrWhiteSpace(modId))
            {
                modId = "batch-mod";
            }

            var metadata = new ModPatchMetadata(
                Id: $"{modId}-batch",
                Name: $"{folderName} Batch Mod",
                Version: "1.0.0",
                Description: string.Create(CultureInfo.InvariantCulture, $"Generated from {_batchQueue.Count} batch-queued edit(s)."));

            IsBusy = true;
            StatusText = "Executing batch queue and building .asmod patch package...";
            try
            {
                var result = await Task.Run(() => _batchQueue.ExecuteQueue(
                    outputRootDirectory: outputRoot,
                    compression: compression,
                    clearQueueOnSuccess: true,
                    alsoBuildModPackage: true,
                    gameRootForModPackage: gameRoot,
                    modPackageMetadata: metadata,
                    historyStore: _store));

                await ReloadFromStoreAsync(SelectedModInstall?.InstallId, SelectedAssetEdit?.Id);

                var sb = new StringBuilder();
                sb.AppendLine("Batch execution and .asmod packaging completed safely (original game files were not modified).");
                sb.AppendLine();
                sb.AppendLine($"Package: {result.CreatedModPackagePath}");
                sb.AppendLine($"Total edits applied: {result.TotalOperationsApplied}");
                sb.AppendLine($"Files repacked (single pass per file): {result.TotalFilesRepacked}");
                sb.AppendLine($"Verified copies folder: {result.OutputRootDirectory}");

                StatusText = $"Batch complete & created .asmod package: {result.CreatedModPackagePath}";
                await ShowMessageSafeAsync("Batch Queue & .asmod Package Created", sb.ToString().TrimEnd());
            }
            catch (Exception ex)
            {
                StatusText = $"Batch & package failed: {ex.Message}";
                await ShowErrorSafeAsync("Batch Queue & .asmod Package Failed", ex.Message);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void RebuildFilteredCollections(
            string? preserveSelectedInstallId = null,
            string? preserveSelectedEditId = null,
            string? preserveSelectedQueueItemId = null)
        {
            string? targetInstallId = preserveSelectedInstallId ?? _selectedModInstall?.InstallId;
            string? targetEditId = preserveSelectedEditId ?? _selectedAssetEdit?.Id;
            string needle = _searchText.Trim();
            bool restrictToProject = _filterToCurrentProject && HasCurrentProject;

            var matchingInstalls = new List<ModInstallRowViewModel>(_allModInstalls.Count);
            for (int i = 0; i < _allModInstalls.Count; i++)
            {
                var row = _allModInstalls[i];
                if (restrictToProject && !IsUnderOrEqualNormalizedProjectRoot(row.NormalizedTargetGameRoot, CurrentProjectRoot))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(needle) && !MatchesInstallSearch(row, needle))
                {
                    continue;
                }

                matchingInstalls.Add(row);
            }

            _filteredModInstalls.ReplaceAll(matchingInstalls);

            var matchingEdits = new List<ModAssetEditRowViewModel>(_allAssetEdits.Count);
            for (int i = 0; i < _allAssetEdits.Count; i++)
            {
                var edit = _allAssetEdits[i];
                if (restrictToProject
                    && !IsUnderOrEqualNormalizedProjectRoot(edit.NormalizedProjectRoot, CurrentProjectRoot)
                    && !IsUnderOrEqualNormalizedProjectRoot(edit.NormalizedSourceFilePath, CurrentProjectRoot))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(needle) && !MatchesEditSearch(edit, needle))
                {
                    continue;
                }

                matchingEdits.Add(edit);
            }

            _filteredAssetEdits.ReplaceAll(matchingEdits);

            SelectedModInstall = !string.IsNullOrEmpty(targetInstallId)
                ? FilteredModInstalls.FirstOrDefault(r => string.Equals(r.InstallId, targetInstallId, StringComparison.OrdinalIgnoreCase))
                    ?? FilteredModInstalls.FirstOrDefault()
                : FilteredModInstalls.FirstOrDefault();

            SelectedAssetEdit = !string.IsNullOrEmpty(targetEditId)
                ? FilteredAssetEdits.FirstOrDefault(e => string.Equals(e.Id, targetEditId, StringComparison.OrdinalIgnoreCase))
                    ?? FilteredAssetEdits.FirstOrDefault()
                : FilteredAssetEdits.FirstOrDefault();

            RebuildFilteredBatchQueue(preserveSelectedQueueItemId);

            OnPropertyChanged(nameof(HasNoModInstalls));
            OnPropertyChanged(nameof(HasNoAssetEdits));
        }

        private void RebuildFilteredBatchQueue(string? preserveSelectedQueueItemId = null)
        {
            string? targetQueueId = preserveSelectedQueueItemId ?? _selectedBatchQueueItem?.Id;
            string needle = _searchText.Trim();
            bool restrictToProject = _filterToCurrentProject && HasCurrentProject;

            var matchingQueue = new List<ModBatchQueueRowViewModel>(_allBatchQueueItems.Count);
            for (int i = 0; i < _allBatchQueueItems.Count; i++)
            {
                var item = _allBatchQueueItems[i];
                if (restrictToProject
                    && !IsUnderOrEqualNormalizedProjectRoot(item.NormalizedProjectRoot, CurrentProjectRoot)
                    && !IsUnderOrEqualNormalizedProjectRoot(item.NormalizedSourceFilePath, CurrentProjectRoot))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(needle) && !MatchesQueueSearch(item, needle))
                {
                    continue;
                }

                matchingQueue.Add(item);
            }

            _filteredBatchQueueItems.ReplaceAll(matchingQueue);

            SelectedBatchQueueItem = !string.IsNullOrEmpty(targetQueueId)
                ? FilteredBatchQueueItems.FirstOrDefault(q => string.Equals(q.Id, targetQueueId, StringComparison.OrdinalIgnoreCase))
                    ?? FilteredBatchQueueItems.FirstOrDefault()
                : FilteredBatchQueueItems.FirstOrDefault();

            OnPropertyChanged(nameof(HasNoBatchQueueItems));
        }

        private void NotifyBatchQueueSummaryProperties()
        {
            OnPropertyChanged(nameof(BatchQueueCount));
            OnPropertyChanged(nameof(BatchQueueFileCount));
            OnPropertyChanged(nameof(BatchQueueTabHeader));
            OnPropertyChanged(nameof(BatchQueueGroupSummaryText));
            OnPropertyChanged(nameof(HasNoBatchQueueItems));
        }

        private void RebuildSelectedInstallFiles()
        {
            if (_selectedModInstall == null)
            {
                _selectedInstallFiles.ReplaceAll(Array.Empty<ModInstallFileRowViewModel>());
                return;
            }

            _selectedInstallFiles.ReplaceAll(_selectedModInstall.Files);
        }

        private void UpdateSummaryBadge()
        {
            int activeCount = _allModInstalls.Count(static r => r.IsActiveOnDisk);
            int restoredCount = _allModInstalls.Count(static r => r.IsRestoredOnDisk);
            int editCount = _allAssetEdits.Count;
            int queuedCount = _allBatchQueueItems.Count;

            SummaryBadgeText = queuedCount > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{activeCount} active mod(s) · {restoredCount} restored · {editCount} edit(s) · {queuedCount} queued")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"{activeCount} active mod(s) · {restoredCount} restored · {editCount} verified asset edit(s)");
        }

        private void NotifyAllCommands(bool includeRowRemoveCommands = false)
        {
            ApplyModCommand.NotifyCanExecuteChanged();
            RestoreSelectedModCommand.NotifyCanExecuteChanged();
            VerifyAllInstallsCommand.NotifyCanExecuteChanged();
            CreateModPackageCommand.NotifyCanExecuteChanged();
            CheckConflictsCommand.NotifyCanExecuteChanged();
            ImportBackupsCommand.NotifyCanExecuteChanged();
            OpenSelectedBackupFolderCommand.NotifyCanExecuteChanged();
            OpenSelectedGameFolderCommand.NotifyCanExecuteChanged();
            RemoveSelectedInstallFromHistoryCommand.NotifyCanExecuteChanged();
            OpenSelectedEditOutputFolderCommand.NotifyCanExecuteChanged();
            RemoveSelectedEditFromHistoryCommand.NotifyCanExecuteChanged();
            ExecuteBatchQueueCommand.NotifyCanExecuteChanged();
            ExecuteBatchAndPackModCommand.NotifyCanExecuteChanged();
            RemoveSelectedQueueItemCommand.NotifyCanExecuteChanged();
            ClearBatchQueueCommand.NotifyCanExecuteChanged();
            RefreshCommand.NotifyCanExecuteChanged();
            if (includeRowRemoveCommands)
            {
                for (int i = 0; i < _allBatchQueueItems.Count; i++)
                {
                    _allBatchQueueItems[i].RemoveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private Task ShowMessageSafeAsync(string title, string message)
            => ShowMessageAsync != null ? ShowMessageAsync(title, message) : Task.CompletedTask;

        private Task ShowErrorSafeAsync(string title, string message)
            => ShowErrorAsync != null ? ShowErrorAsync(title, message) : Task.CompletedTask;

        private static bool MatchesInstallSearch(ModInstallRowViewModel row, string needle)
        {
            if (row.ModName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.ModId.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.ModVersion.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.AuthorDisplay.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.TargetGameRoot.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.PackagePathDisplay.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.BackupDirectory.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.LiveStatus.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || row.StatusBadgeText.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (var file in row.Files)
            {
                if (file.RelativePath.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesEditSearch(ModAssetEditRowViewModel edit, string needle)
        {
            return edit.AssetType.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || edit.AssetName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || edit.PathIdText.Contains(needle, StringComparison.Ordinal)
                || edit.ProjectRoot.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || edit.SourceFilePath.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || edit.OutputFilePath.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || edit.ReEncryptedBadge.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || edit.Summary.Contains(needle, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesQueueSearch(ModBatchQueueRowViewModel item, string needle)
        {
            return item.AssetType.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || item.AssetName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || item.PathIdText.Contains(needle, StringComparison.Ordinal)
                || item.SourceFilePath.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || item.SerializedEntryName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || item.ProjectRoot.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || item.Summary.Contains(needle, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUnderOrEqualNormalizedProjectRoot(string normalizedCandidate, string normalizedProjectRoot)
        {
            if (string.IsNullOrEmpty(normalizedCandidate) || string.IsNullOrEmpty(normalizedProjectRoot))
            {
                return false;
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(normalizedCandidate, normalizedProjectRoot, comparison))
            {
                return true;
            }

            return normalizedCandidate.Length > normalizedProjectRoot.Length
                && normalizedCandidate[normalizedProjectRoot.Length] == Path.DirectorySeparatorChar
                && normalizedCandidate.StartsWith(normalizedProjectRoot, comparison);
        }

        internal static string NormalizeFolderPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            }
            catch
            {
                return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
    }
}
