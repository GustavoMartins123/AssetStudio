#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;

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
        {
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
            Files = (entry.Files ?? new List<ModHistoryFileChange>())
                .Select(static f => new ModInstallFileRowViewModel(f))
                .ToArray();

            bool isRestored = string.Equals(entry.Status, ModHistoryStore.StatusRestored, StringComparison.OrdinalIgnoreCase);
            bool hasManifest = !string.IsNullOrWhiteSpace(entry.RestoreManifestPath) && File.Exists(entry.RestoreManifestPath);

            if (isRestored)
            {
                _liveStatus = ModHistoryStore.StatusRestored;
                _canRestoreOneClick = false;
                _liveVerificationDetail = entry.RestoredUtc.HasValue
                    ? $"Marked restored on {entry.RestoredUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}. Click Verify Integrity to re-check files on disk."
                    : "Marked restored. Click Verify Integrity to re-check files on disk.";
            }
            else if (!hasManifest)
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
        }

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

        public string Summary => Entry.Summary;
    }

    public sealed class ModdingHubViewModel : ViewModelBase
    {
        private readonly ModHistoryStore _store;
        private readonly string _defaultBackupDirectory;
        private readonly List<ModInstallRowViewModel> _allModInstalls = new();
        private readonly List<ModAssetEditRowViewModel> _allAssetEdits = new();

        private string _searchText = string.Empty;
        private bool _filterToCurrentProject;
        private int _selectedTabIndex;
        private bool _isSafetyGuideExpanded = true;
        private bool _isBusy;
        private string _summaryBadgeText = "0 active mod(s) · 0 restored · 0 verified asset edit(s)";
        private string _statusText = "Ready.";
        private ModInstallRowViewModel? _selectedModInstall;
        private ModAssetEditRowViewModel? _selectedAssetEdit;

        public ModdingHubViewModel(
            ModHistoryStore? historyStore = null,
            string? currentProjectRoot = null,
            string? defaultBackupDirectory = null)
        {
            _store = historyStore ?? ModHistoryStore.Default;
            CurrentProjectRoot = NormalizeFolderPath(currentProjectRoot);
            _defaultBackupDirectory = string.IsNullOrWhiteSpace(defaultBackupDirectory)
                ? Path.Combine(DecryptionHelper.GetUserDataDirectory(), "ModBackups")
                : Path.GetFullPath(defaultBackupDirectory);

            FilteredModInstalls = new ObservableCollection<ModInstallRowViewModel>();
            FilteredAssetEdits = new ObservableCollection<ModAssetEditRowViewModel>();
            SelectedInstallFiles = new ObservableCollection<ModInstallFileRowViewModel>();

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

            RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
            CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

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

        public string DialogTitle => "Modding Hub & History";

        public string CurrentProjectRoot { get; }

        public bool HasCurrentProject => !string.IsNullOrWhiteSpace(CurrentProjectRoot);

        public string DefaultBackupDirectory => _defaultBackupDirectory;

        public ObservableCollection<ModInstallRowViewModel> FilteredModInstalls { get; }

        public ObservableCollection<ModAssetEditRowViewModel> FilteredAssetEdits { get; }

        public ObservableCollection<ModInstallFileRowViewModel> SelectedInstallFiles { get; }

        public bool HasSelectedModInstall => _selectedModInstall != null;

        public bool HasSelectedAssetEdit => _selectedAssetEdit != null;

        public bool HasNoModInstalls => FilteredModInstalls.Count == 0;

        public bool HasNoAssetEdits => FilteredAssetEdits.Count == 0;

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
                int clamped = value == 1 ? 1 : 0;
                if (SetProperty(ref _selectedTabIndex, clamped))
                {
                    OnPropertyChanged(nameof(IsInstalledModsTab));
                    OnPropertyChanged(nameof(IsAssetEditsTab));
                }
            }
        }

        public bool IsInstalledModsTab => _selectedTabIndex == 0;

        public bool IsAssetEditsTab => _selectedTabIndex == 1;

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
                    NotifyAllCommands();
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
        public AsyncRelayCommand RefreshCommand { get; }
        public RelayCommand CloseCommand { get; }

        public void ReloadFromStore(string? preserveSelectedInstallId = null, string? preserveSelectedEditId = null)
        {
            var previousVerifications = _allModInstalls
                .Where(static r => r.LastVerification != null)
                .ToDictionary(static r => r.InstallId, static r => r.LastVerification!, StringComparer.OrdinalIgnoreCase);

            var snapshot = GuiFeatureBridgeService.LoadModHistory(_store);

            _allModInstalls.Clear();
            foreach (var entry in snapshot.ModInstalls)
            {
                var row = new ModInstallRowViewModel(entry);
                if (previousVerifications.TryGetValue(entry.InstallId, out var prevVerif))
                {
                    row.ApplyVerification(prevVerif);
                }
                _allModInstalls.Add(row);
            }

            _allAssetEdits.Clear();
            foreach (var edit in snapshot.AssetEdits)
            {
                _allAssetEdits.Add(new ModAssetEditRowViewModel(edit));
            }

            RebuildFilteredCollections(preserveSelectedInstallId, preserveSelectedEditId);
            UpdateSummaryBadge();
            NotifyAllCommands();
        }

        private async Task RefreshAsync()
        {
            string? selectedInstallId = SelectedModInstall?.InstallId;
            string? selectedEditId = SelectedAssetEdit?.Id;
            ReloadFromStore(selectedInstallId, selectedEditId);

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
                        var verification = GuiFeatureBridgeService.VerifyModInstallOnDisk(row.Entry, _store);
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

            try
            {
                Directory.CreateDirectory(_defaultBackupDirectory);
            }
            catch
            {
            }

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
                    GuiFeatureBridgeService.ValidateModPatchPackage(packagePath, targetGameRoot));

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
                    GuiFeatureBridgeService.ApplyModPatchPackage(
                        packagePath,
                        targetGameRoot,
                        backupRoot,
                        allowOriginalHashMismatch: allowHashMismatch,
                        historyStore: _store));

                ReloadFromStore(preserveSelectedInstallId: result.Manifest.InstallId, preserveSelectedEditId: SelectedAssetEdit?.Id);

                var appliedRow = _allModInstalls.FirstOrDefault(r =>
                    string.Equals(r.InstallId, result.Manifest.InstallId, StringComparison.OrdinalIgnoreCase));
                if (appliedRow != null)
                {
                    var live = await Task.Run(() => GuiFeatureBridgeService.VerifyModInstallOnDisk(appliedRow.Entry, _store));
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
                    GuiFeatureBridgeService.RestoreModPatchPackage(
                        row.RestoreManifestPath,
                        row.TargetGameRoot,
                        deleteBackupAfterRestore: false,
                        historyStore: _store));

                ReloadFromStore(preserveSelectedInstallId: installId, preserveSelectedEditId: SelectedAssetEdit?.Id);

                var restoredRow = _allModInstalls.FirstOrDefault(r =>
                    string.Equals(r.InstallId, installId, StringComparison.OrdinalIgnoreCase));
                if (restoredRow != null)
                {
                    var live = await Task.Run(() => GuiFeatureBridgeService.VerifyModInstallOnDisk(restoredRow.Entry, _store));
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
                    GuiFeatureBridgeService.CreateModPatchPackageFromDiff(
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
                var conflicts = await Task.Run(() => GuiFeatureBridgeService.DetectModPackageConflicts(packages));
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
                int imported = await Task.Run(() => GuiFeatureBridgeService.ImportModBackupsFromDirectory(folder, _store));
                ReloadFromStore(SelectedModInstall?.InstallId, SelectedAssetEdit?.Id);

                if (_allModInstalls.Count > 0 && imported > 0)
                {
                    var snapshot = _allModInstalls.ToArray();
                    var verifications = await Task.Run(() =>
                        snapshot.Select(r => (Row: r, Verification: GuiFeatureBridgeService.VerifyModInstallOnDisk(r.Entry, _store))).ToList());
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
            ReloadFromStore(preserveSelectedInstallId: null, preserveSelectedEditId: SelectedAssetEdit?.Id);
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
            ReloadFromStore(preserveSelectedInstallId: SelectedModInstall?.InstallId, preserveSelectedEditId: null);
            StatusText = removed
                ? "Removed asset edit entry from history (no files on disk were deleted)."
                : "History entry was already removed.";
        }

        private void RebuildFilteredCollections(string? preserveSelectedInstallId = null, string? preserveSelectedEditId = null)
        {
            string? targetInstallId = preserveSelectedInstallId ?? _selectedModInstall?.InstallId;
            string? targetEditId = preserveSelectedEditId ?? _selectedAssetEdit?.Id;
            string needle = _searchText.Trim();
            bool restrictToProject = _filterToCurrentProject && HasCurrentProject;

            FilteredModInstalls.Clear();
            foreach (var row in _allModInstalls)
            {
                if (restrictToProject && !IsUnderOrEqualProjectRoot(row.TargetGameRoot, CurrentProjectRoot))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(needle) && !MatchesInstallSearch(row, needle))
                {
                    continue;
                }

                FilteredModInstalls.Add(row);
            }

            FilteredAssetEdits.Clear();
            foreach (var edit in _allAssetEdits)
            {
                if (restrictToProject
                    && !IsUnderOrEqualProjectRoot(edit.ProjectRoot, CurrentProjectRoot)
                    && !IsUnderOrEqualProjectRoot(edit.SourceFilePath, CurrentProjectRoot))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(needle) && !MatchesEditSearch(edit, needle))
                {
                    continue;
                }

                FilteredAssetEdits.Add(edit);
            }

            SelectedModInstall = !string.IsNullOrEmpty(targetInstallId)
                ? FilteredModInstalls.FirstOrDefault(r => string.Equals(r.InstallId, targetInstallId, StringComparison.OrdinalIgnoreCase))
                    ?? FilteredModInstalls.FirstOrDefault()
                : FilteredModInstalls.FirstOrDefault();

            SelectedAssetEdit = !string.IsNullOrEmpty(targetEditId)
                ? FilteredAssetEdits.FirstOrDefault(e => string.Equals(e.Id, targetEditId, StringComparison.OrdinalIgnoreCase))
                    ?? FilteredAssetEdits.FirstOrDefault()
                : FilteredAssetEdits.FirstOrDefault();

            OnPropertyChanged(nameof(HasNoModInstalls));
            OnPropertyChanged(nameof(HasNoAssetEdits));
        }

        private void RebuildSelectedInstallFiles()
        {
            SelectedInstallFiles.Clear();
            if (_selectedModInstall == null)
            {
                return;
            }

            foreach (var file in _selectedModInstall.Files)
            {
                SelectedInstallFiles.Add(file);
            }
        }

        private void UpdateSummaryBadge()
        {
            int activeCount = _allModInstalls.Count(static r => r.IsActiveOnDisk);
            int restoredCount = _allModInstalls.Count(static r => r.IsRestoredOnDisk);
            int editCount = _allAssetEdits.Count;
            SummaryBadgeText = string.Create(
                CultureInfo.InvariantCulture,
                $"{activeCount} active mod(s) · {restoredCount} restored · {editCount} verified asset edit(s)");
        }

        private void NotifyAllCommands()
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
            RefreshCommand.NotifyCanExecuteChanged();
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

        private static bool IsUnderOrEqualProjectRoot(string? candidatePath, string normalizedProjectRoot)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(normalizedProjectRoot))
            {
                return false;
            }

            string normalizedCandidate = NormalizeFolderPath(candidatePath);
            if (string.IsNullOrEmpty(normalizedCandidate))
            {
                return false;
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(normalizedCandidate, normalizedProjectRoot, comparison))
            {
                return true;
            }

            string prefix = normalizedProjectRoot + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(prefix, comparison);
        }

        private static string NormalizeFolderPath(string? path)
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
