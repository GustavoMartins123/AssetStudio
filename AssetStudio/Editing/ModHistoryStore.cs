#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Editing;

public sealed class ModHistoryDocument
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("assetEdits")]
    public List<ModAssetEditHistoryEntry> AssetEdits { get; set; } = new();

    [JsonPropertyName("modInstalls")]
    public List<ModInstallHistoryEntry> ModInstalls { get; set; } = new();

    internal ModHistoryDocument Clone()
    {
        return new ModHistoryDocument
        {
            SchemaVersion = SchemaVersion,
            AssetEdits = AssetEdits.Select(static e => e.Clone()).ToList(),
            ModInstalls = ModInstalls.Select(static e => e.Clone()).ToList()
        };
    }
}

public sealed class ModAssetEditHistoryEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("timestampUtc")]
    public DateTimeOffset TimestampUtc { get; set; }

    [JsonPropertyName("projectRoot")]
    public string ProjectRoot { get; set; } = string.Empty;

    [JsonPropertyName("assetType")]
    public string AssetType { get; set; } = string.Empty;

    [JsonPropertyName("assetName")]
    public string AssetName { get; set; } = string.Empty;

    [JsonPropertyName("pathId")]
    public long PathId { get; set; }

    [JsonPropertyName("sourceFilePath")]
    public string SourceFilePath { get; set; } = string.Empty;

    [JsonPropertyName("outputFilePath")]
    public string OutputFilePath { get; set; } = string.Empty;

    [JsonPropertyName("backupFilePath")]
    public string? BackupFilePath { get; set; }

    [JsonPropertyName("outputDirectory")]
    public string OutputDirectory { get; set; } = string.Empty;

    [JsonPropertyName("catalogUpdated")]
    public bool CatalogUpdated { get; set; }

    [JsonPropertyName("reEncryptedProfileId")]
    public string? ReEncryptedProfileId { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("containerSignature")]
    public string? ContainerSignature { get; set; }

    [JsonPropertyName("containerStorageKind")]
    public string? ContainerStorageKind { get; set; }

    [JsonPropertyName("containerFormatVersion")]
    public uint? ContainerFormatVersion { get; set; }

    [JsonPropertyName("compressionMode")]
    public string? CompressionMode { get; set; }

    internal ModAssetEditHistoryEntry Clone()
    {
        return new ModAssetEditHistoryEntry
        {
            Id = Id,
            TimestampUtc = TimestampUtc,
            ProjectRoot = ProjectRoot,
            AssetType = AssetType,
            AssetName = AssetName,
            PathId = PathId,
            SourceFilePath = SourceFilePath,
            OutputFilePath = OutputFilePath,
            BackupFilePath = BackupFilePath,
            OutputDirectory = OutputDirectory,
            CatalogUpdated = CatalogUpdated,
            ReEncryptedProfileId = ReEncryptedProfileId,
            Summary = Summary,
            ContainerSignature = ContainerSignature,
            ContainerStorageKind = ContainerStorageKind,
            ContainerFormatVersion = ContainerFormatVersion,
            CompressionMode = CompressionMode
        };
    }
}

public sealed class ModHistoryFileChange
{
    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("operation")]
    public string Operation { get; set; } = string.Empty;

    [JsonPropertyName("originalSha256")]
    public string? OriginalSha256 { get; set; }

    [JsonPropertyName("patchedSha256")]
    public string PatchedSha256 { get; set; } = string.Empty;

    [JsonPropertyName("backupRelativePath")]
    public string? BackupRelativePath { get; set; }

    internal ModHistoryFileChange Clone()
    {
        return new ModHistoryFileChange
        {
            RelativePath = RelativePath,
            Operation = Operation,
            OriginalSha256 = OriginalSha256,
            PatchedSha256 = PatchedSha256,
            BackupRelativePath = BackupRelativePath
        };
    }
}

public sealed class ModInstallHistoryEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("installId")]
    public string InstallId { get; set; } = string.Empty;

    [JsonPropertyName("timestampUtc")]
    public DateTimeOffset TimestampUtc { get; set; }

    [JsonPropertyName("targetGameRoot")]
    public string TargetGameRoot { get; set; } = string.Empty;

    [JsonPropertyName("modId")]
    public string ModId { get; set; } = string.Empty;

    [JsonPropertyName("modName")]
    public string ModName { get; set; } = string.Empty;

    [JsonPropertyName("modVersion")]
    public string ModVersion { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("packagePath")]
    public string? PackagePath { get; set; }

    [JsonPropertyName("restoreManifestPath")]
    public string RestoreManifestPath { get; set; } = string.Empty;

    [JsonPropertyName("backupDirectory")]
    public string BackupDirectory { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "Applied";

    [JsonPropertyName("restoredUtc")]
    public DateTimeOffset? RestoredUtc { get; set; }

    [JsonPropertyName("files")]
    public List<ModHistoryFileChange> Files { get; set; } = new();

    internal ModInstallHistoryEntry Clone()
    {
        return new ModInstallHistoryEntry
        {
            Id = Id,
            InstallId = InstallId,
            TimestampUtc = TimestampUtc,
            TargetGameRoot = TargetGameRoot,
            ModId = ModId,
            ModName = ModName,
            ModVersion = ModVersion,
            Author = Author,
            PackagePath = PackagePath,
            RestoreManifestPath = RestoreManifestPath,
            BackupDirectory = BackupDirectory,
            Status = Status,
            RestoredUtc = RestoredUtc,
            Files = Files.Select(static f => f.Clone()).ToList()
        };
    }
}

public sealed record ModInstallLiveVerification(
    string EntryId,
    string InstallId,
    string LiveStatus,
    int MatchingPatchedFiles,
    int MatchingOriginalFiles,
    int ExternallyModifiedFiles,
    int MissingFiles,
    bool CanRestoreOneClick,
    string Detail)
{
    public int UnreadableFiles { get; init; }
}

/// <summary>
/// Thread-safe, atomically persisted JSON ledger tracking verified asset edits and applied/restored
/// mod packages, with live on-disk SHA-256 verification and backup manifest auto-import.
/// </summary>
public sealed class ModHistoryStore
{
    public const string StatusApplied = "Applied";
    public const string StatusRestored = "Restored";
    public const string LiveStatusModifiedExternally = "ModifiedExternally";
    public const string LiveStatusMissingBackup = "MissingBackup";
    public const string LiveStatusPartiallyRestored = "PartiallyRestored";
    public const string LiveStatusUnreadable = "Unreadable";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string? explicitStoreFilePath;
    private readonly object syncLock = new();

    public static string DefaultStorePath => Path.Combine(DecryptionHelper.GetUserDataDirectory(), "mod-history.json");

    public static ModHistoryStore Default { get; } = new ModHistoryStore();

    public string StoreFilePath => explicitStoreFilePath ?? DefaultStorePath;

    public ModHistoryStore(string? storeFilePath = null)
    {
        explicitStoreFilePath = string.IsNullOrWhiteSpace(storeFilePath)
            ? null
            : Path.GetFullPath(storeFilePath);
    }

    public ModHistoryDocument LoadSnapshot()
    {
        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            SortDocument(doc);
            return doc.Clone();
        }
    }

    public ModAssetEditHistoryEntry RecordAssetEdit(ModAssetEditHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var copy = entry.Clone();
        if (string.IsNullOrWhiteSpace(copy.Id))
        {
            copy.Id = Guid.NewGuid().ToString("N");
        }
        if (copy.TimestampUtc == default)
        {
            copy.TimestampUtc = DateTimeOffset.UtcNow;
        }

        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            doc.AssetEdits.RemoveAll(e => string.Equals(e.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
            doc.AssetEdits.Add(copy);
            SortDocument(doc);
            SaveDocumentUnlocked(doc);
            return copy.Clone();
        }
    }

    public ModInstallHistoryEntry RecordModInstall(
        ModApplyResult applyResult,
        string? packagePath = null,
        string? author = null)
    {
        ArgumentNullException.ThrowIfNull(applyResult);

        ModRestoreManifest? manifest = TryReadRestoreManifest(applyResult.RestoreManifestPath) ?? applyResult.Manifest;
        if (manifest == null)
        {
            throw new InvalidDataException("Unable to read restore manifest for applied mod install.");
        }

        string? resolvedAuthor = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        string? resolvedPackagePath = string.IsNullOrWhiteSpace(packagePath) ? null : Path.GetFullPath(packagePath);

        if (resolvedAuthor == null && !string.IsNullOrEmpty(resolvedPackagePath))
        {
            try
            {
                if (File.Exists(resolvedPackagePath) || Directory.Exists(resolvedPackagePath))
                {
                    var pkgManifest = ModPatchPackage.ReadManifest(resolvedPackagePath);
                    if (!string.IsNullOrWhiteSpace(pkgManifest.Author))
                    {
                        resolvedAuthor = pkgManifest.Author;
                    }
                }
            }
            catch
            {
            }
        }

        string normalizedManifestPath = NormalizePathOrOriginal(applyResult.RestoreManifestPath);
        string normalizedBackupDir = NormalizePathOrOriginal(
            string.IsNullOrWhiteSpace(applyResult.BackupDirectory)
                ? Path.GetDirectoryName(normalizedManifestPath) ?? string.Empty
                : applyResult.BackupDirectory);

        var entry = BuildInstallEntryFromManifest(
            manifest,
            normalizedManifestPath,
            normalizedBackupDir,
            resolvedPackagePath,
            resolvedAuthor,
            StatusApplied,
            restoredUtc: null);

        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            int existingIdx = doc.ModInstalls.FindIndex(existing => IsSameInstall(existing, entry.InstallId, normalizedManifestPath));
            if (existingIdx >= 0)
            {
                entry.Id = string.IsNullOrWhiteSpace(doc.ModInstalls[existingIdx].Id)
                    ? entry.Id
                    : doc.ModInstalls[existingIdx].Id;
                doc.ModInstalls[existingIdx] = entry;
            }
            else
            {
                doc.ModInstalls.Add(entry);
            }

            SortDocument(doc);
            SaveDocumentUnlocked(doc);
            return entry.Clone();
        }
    }

    public bool MarkModRestored(string restoreManifestPath, DateTimeOffset? restoredUtc = null)
    {
        if (string.IsNullOrWhiteSpace(restoreManifestPath))
        {
            return false;
        }

        string trimmed = restoreManifestPath.Trim();
        string normalizedPath = NormalizePathOrOriginal(trimmed);
        DateTimeOffset effectiveTime = restoredUtc ?? DateTimeOffset.UtcNow;

        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            int index = doc.ModInstalls.FindIndex(existing =>
                string.Equals(existing.InstallId, trimmed, StringComparison.OrdinalIgnoreCase)
                || PathsEqual(existing.RestoreManifestPath, normalizedPath)
                || string.Equals(existing.RestoreManifestPath, trimmed, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
            {
                return false;
            }

            doc.ModInstalls[index].Status = StatusRestored;
            doc.ModInstalls[index].RestoredUtc = effectiveTime;
            SortDocument(doc);
            SaveDocumentUnlocked(doc);
            return true;
        }
    }

    public ModInstallLiveVerification VerifyInstallOnDisk(ModInstallHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        bool targetRootExists = !string.IsNullOrWhiteSpace(entry.TargetGameRoot) && Directory.Exists(entry.TargetGameRoot);
        bool manifestExists = !string.IsNullOrWhiteSpace(entry.RestoreManifestPath) && File.Exists(entry.RestoreManifestPath);

        string? backupDir = !string.IsNullOrWhiteSpace(entry.BackupDirectory)
            ? entry.BackupDirectory
            : (manifestExists ? Path.GetDirectoryName(entry.RestoreManifestPath) : null);

        var files = entry.Files ?? new List<ModHistoryFileChange>();
        bool allOverrideBackupsExist = manifestExists && !string.IsNullOrWhiteSpace(backupDir) && Directory.Exists(backupDir);

        int matchingPatched = 0;
        int matchingOriginal = 0;
        int externallyModified = 0;
        int missingFiles = 0;
        int unreadableFiles = 0;
        var unreadableNotes = new List<string>();

        foreach (var file in files)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.RelativePath))
            {
                continue;
            }

            bool isOverride = string.Equals(file.Operation, nameof(ModPatchFileOperation.Override), StringComparison.OrdinalIgnoreCase);

            if (isOverride && allOverrideBackupsExist)
            {
                if (string.IsNullOrWhiteSpace(file.BackupRelativePath))
                {
                    allOverrideBackupsExist = false;
                }
                else
                {
                    try
                    {
                        string backupFilePath = ModPatchPackage.ResolvePathUnderRoot(backupDir!, file.BackupRelativePath);
                        if (!File.Exists(backupFilePath))
                        {
                            allOverrideBackupsExist = false;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: backupDir);
                        Logger.Warning(
                            $"[{classified.Code}] Failed to resolve backup entry '{file.BackupRelativePath}' under '{backupDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        allOverrideBackupsExist = false;
                    }
                }
            }

            if (!targetRootExists)
            {
                if (isOverride)
                {
                    missingFiles++;
                }
                else
                {
                    matchingOriginal++;
                }
                continue;
            }

            string targetFilePath;
            try
            {
                targetFilePath = ModPatchPackage.ResolvePathUnderRoot(entry.TargetGameRoot, file.RelativePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: entry.TargetGameRoot);
                Logger.Warning(
                    $"[{classified.Code}] Unable to access target path '{file.RelativePath}' under '{entry.TargetGameRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                unreadableFiles++;
                unreadableNotes.Add($"{file.RelativePath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: entry.TargetGameRoot);
                Logger.Warning(
                    $"[{classified.Code}] Invalid target path '{file.RelativePath}' under '{entry.TargetGameRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                externallyModified++;
                continue;
            }

            if (isOverride)
            {
                if (!File.Exists(targetFilePath))
                {
                    missingFiles++;
                    continue;
                }

                string actualSha;
                try
                {
                    actualSha = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath).Sha256;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: targetFilePath);
                    Logger.Warning(
                        $"[{classified.Code}] Unable to hash overridden file '{targetFilePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    unreadableFiles++;
                    unreadableNotes.Add($"{file.RelativePath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: targetFilePath);
                    Logger.Warning(
                        $"[{classified.Code}] Failed to verify overridden file '{targetFilePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    unreadableFiles++;
                    unreadableNotes.Add($"{file.RelativePath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    continue;
                }

                if (string.Equals(actualSha, file.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    matchingPatched++;
                }
                else if (!string.IsNullOrWhiteSpace(file.OriginalSha256)
                    && string.Equals(actualSha, file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    matchingOriginal++;
                }
                else
                {
                    externallyModified++;
                }
            }
            else
            {
                if (!File.Exists(targetFilePath))
                {
                    matchingOriginal++;
                    continue;
                }

                string actualSha;
                try
                {
                    actualSha = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath).Sha256;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: targetFilePath);
                    Logger.Warning(
                        $"[{classified.Code}] Unable to hash added file '{targetFilePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    unreadableFiles++;
                    unreadableNotes.Add($"{file.RelativePath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: targetFilePath);
                    Logger.Warning(
                        $"[{classified.Code}] Failed to verify added file '{targetFilePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    unreadableFiles++;
                    unreadableNotes.Add($"{file.RelativePath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    continue;
                }

                if (string.Equals(actualSha, file.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    matchingPatched++;
                }
                else
                {
                    externallyModified++;
                }
            }
        }

        int total = files.Count;
        bool backupIntact = targetRootExists && manifestExists && allOverrideBackupsExist;
        string liveStatus;
        bool canRestoreOneClick;
        string detail;

        if (total == 0)
        {
            if (!manifestExists)
            {
                liveStatus = LiveStatusMissingBackup;
                canRestoreOneClick = false;
                detail = "No tracked file changes and restore manifest is missing.";
            }
            else
            {
                liveStatus = string.Equals(entry.Status, StatusRestored, StringComparison.OrdinalIgnoreCase)
                    ? StatusRestored
                    : StatusApplied;
                canRestoreOneClick = false;
                detail = "No tracked file changes recorded for this install.";
            }
        }
        else if (matchingOriginal == total && externallyModified == 0 && missingFiles == 0 && unreadableFiles == 0)
        {
            liveStatus = StatusRestored;
            canRestoreOneClick = false;
            detail = $"All {total} tracked file(s) match their original pre-mod state.";
        }
        else if (matchingPatched == total && externallyModified == 0 && missingFiles == 0 && unreadableFiles == 0)
        {
            if (!allOverrideBackupsExist)
            {
                liveStatus = LiveStatusMissingBackup;
                canRestoreOneClick = false;
                detail = $"All {total} patched file(s) are active on disk, but the restore manifest or backup copy is missing.";
            }
            else
            {
                liveStatus = StatusApplied;
                canRestoreOneClick = backupIntact;
                detail = $"All {total} patched file(s) verified on disk and backup files are intact for one-click restore.";
            }
        }
        else if (externallyModified > 0 || missingFiles > 0)
        {
            liveStatus = LiveStatusModifiedExternally;
            canRestoreOneClick = backupIntact;
            detail = unreadableFiles > 0
                ? $"{externallyModified} externally modified, {missingFiles} missing, {unreadableFiles} unreadable, {matchingPatched} patched, {matchingOriginal} original out of {total} file(s)."
                : $"{externallyModified} externally modified, {missingFiles} missing, {matchingPatched} patched, {matchingOriginal} original out of {total} file(s).";
        }
        else if (unreadableFiles > 0)
        {
            liveStatus = LiveStatusUnreadable;
            canRestoreOneClick = backupIntact;
            detail = $"{unreadableFiles} unreadable ({string.Join("; ", unreadableNotes)}), {matchingPatched} patched, {matchingOriginal} original out of {total} file(s).";
        }
        else
        {
            liveStatus = LiveStatusPartiallyRestored;
            canRestoreOneClick = backupIntact;
            detail = $"{matchingOriginal} of {total} file(s) match original state while {matchingPatched} remain patched.";
        }

        return new ModInstallLiveVerification(
            EntryId: entry.Id,
            InstallId: entry.InstallId,
            LiveStatus: liveStatus,
            MatchingPatchedFiles: matchingPatched,
            MatchingOriginalFiles: matchingOriginal,
            ExternallyModifiedFiles: externallyModified,
            MissingFiles: missingFiles,
            CanRestoreOneClick: canRestoreOneClick,
            Detail: detail)
        {
            UnreadableFiles = unreadableFiles
        };
    }

    public int ImportBackupsFromDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }

        string fullDirectory = Path.GetFullPath(directory);
        var discovered = new List<(string ManifestPath, ModRestoreManifest Manifest)>();

        try
        {
            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            };

            foreach (string manifestPath in Directory.EnumerateFiles(
                fullDirectory,
                ModPatchManager.RestoreManifestFileName,
                enumerationOptions).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                var manifest = TryReadRestoreManifest(manifestPath);
                if (manifest != null)
                {
                    discovered.Add((Path.GetFullPath(manifestPath), manifest));
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to scan backup directory '{fullDirectory}': {ex.Message}");
            return 0;
        }

        if (discovered.Count == 0)
        {
            return 0;
        }

        int imported = 0;
        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            foreach (var (manifestPath, manifest) in discovered)
            {
                if (doc.ModInstalls.Any(existing => IsSameInstall(existing, manifest.InstallId, manifestPath)))
                {
                    continue;
                }

                string backupDir = Path.GetDirectoryName(manifestPath) ?? string.Empty;
                var entry = BuildInstallEntryFromManifest(
                    manifest,
                    manifestPath,
                    backupDir,
                    packagePath: string.IsNullOrWhiteSpace(manifest.PackageFileName) ? null : manifest.PackageFileName,
                    author: null,
                    status: StatusApplied,
                    restoredUtc: null);

                var live = VerifyInstallOnDisk(entry);
                if (string.Equals(live.LiveStatus, StatusRestored, StringComparison.OrdinalIgnoreCase))
                {
                    entry.Status = StatusRestored;
                }

                doc.ModInstalls.Add(entry);
                imported++;
            }

            if (imported > 0)
            {
                SortDocument(doc);
                SaveDocumentUnlocked(doc);
            }
        }

        return imported;
    }

    public bool RemoveAssetEdit(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        string trimmed = id.Trim();
        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            int removed = doc.AssetEdits.RemoveAll(e => string.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            SaveDocumentUnlocked(doc);
            return true;
        }
    }

    public bool RemoveModInstall(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        string trimmed = id.Trim();
        lock (syncLock)
        {
            var doc = LoadDocumentUnlocked();
            int removed = doc.ModInstalls.RemoveAll(e =>
                string.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.InstallId, trimmed, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            SaveDocumentUnlocked(doc);
            return true;
        }
    }

    public void ClearHistory()
    {
        lock (syncLock)
        {
            SaveDocumentUnlocked(new ModHistoryDocument());
        }
    }

    private ModHistoryDocument LoadDocumentUnlocked()
    {
        string path = StoreFilePath;
        if (!File.Exists(path))
        {
            return new ModHistoryDocument();
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to read mod history store '{path}'; recovering with empty ledger: {ex.Message}");
            return new ModHistoryDocument();
        }

        if (IsEffectivelyEmptyUtf8(bytes))
        {
            return new ModHistoryDocument();
        }

        ModHistoryDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<ModHistoryDocument>(bytes, JsonOptions);
        }
        catch (Exception ex)
        {
            string? backupPath = TryPreserveBackupFile(path, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Failed to parse mod history store '{path}'; preserved backup at '{backupPath}' and recovered with empty ledger: {ex.Message}"
                : $"Failed to parse mod history store '{path}'; failed to create backup and recovered with empty ledger: {ex.Message}");
            return new ModHistoryDocument();
        }

        if (doc == null)
        {
            string? backupPath = TryPreserveBackupFile(path, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Mod history store '{path}' deserialized to null; preserved backup at '{backupPath}' and recovered with empty ledger."
                : $"Mod history store '{path}' deserialized to null; failed to create backup and recovered with empty ledger.");
            return new ModHistoryDocument();
        }

        if (doc.SchemaVersion > ModHistoryDocument.CurrentSchemaVersion)
        {
            string? backupPath = TryPreserveBackupFile(path, $"future-v{doc.SchemaVersion}");
            Logger.Warning(backupPath != null
                ? $"Mod history store '{path}' uses unsupported future schemaVersion {doc.SchemaVersion} (max supported {ModHistoryDocument.CurrentSchemaVersion}); preserved backup at '{backupPath}' and recovered with empty ledger."
                : $"Mod history store '{path}' uses unsupported future schemaVersion {doc.SchemaVersion} (max supported {ModHistoryDocument.CurrentSchemaVersion}); failed to create backup and recovered with empty ledger.");
            return new ModHistoryDocument();
        }

        doc.SchemaVersion = doc.SchemaVersion <= 0 ? ModHistoryDocument.CurrentSchemaVersion : doc.SchemaVersion;
        doc.AssetEdits ??= new List<ModAssetEditHistoryEntry>();
        doc.ModInstalls ??= new List<ModInstallHistoryEntry>();
        doc.AssetEdits.RemoveAll(static e => e == null);
        doc.ModInstalls.RemoveAll(static e => e == null);
        foreach (var install in doc.ModInstalls)
        {
            install.Files ??= new List<ModHistoryFileChange>();
            install.Files.RemoveAll(static f => f == null);
        }
        return doc;
    }

    private static bool IsEffectivelyEmptyUtf8(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> span = bytes;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        if (span.Length == 0)
        {
            return true;
        }

        foreach (byte b in span)
        {
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryPreserveBackupFile(string sourcePath, string reasonTag)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return null;
            }

            string primaryBackupPath = $"{sourcePath}.{reasonTag}.bak";
            if (File.Exists(primaryBackupPath) && FilesHaveIdenticalContent(sourcePath, primaryBackupPath))
            {
                return primaryBackupPath;
            }

            if (!File.Exists(primaryBackupPath))
            {
                try
                {
                    File.Copy(sourcePath, primaryBackupPath, overwrite: false);
                    return primaryBackupPath;
                }
                catch (IOException) when (File.Exists(primaryBackupPath))
                {
                    if (FilesHaveIdenticalContent(sourcePath, primaryBackupPath))
                    {
                        return primaryBackupPath;
                    }
                }
            }

            string fileName = Path.GetFileName(sourcePath);
            string directory = Path.GetDirectoryName(sourcePath) ?? string.Empty;
            if (string.IsNullOrEmpty(directory))
            {
                directory = ".";
            }

            string fallbackPattern = $"{fileName}.{reasonTag}-*.bak";
            foreach (string candidatePath in Directory.EnumerateFiles(directory, fallbackPattern))
            {
                if (FilesHaveIdenticalContent(sourcePath, candidatePath))
                {
                    return candidatePath;
                }
            }

            string fallbackPath = $"{sourcePath}.{reasonTag}-{DateTime.UtcNow.Ticks}.bak";
            try
            {
                File.Copy(sourcePath, fallbackPath, overwrite: false);
                return fallbackPath;
            }
            catch (IOException) when (File.Exists(fallbackPath))
            {
                if (FilesHaveIdenticalContent(sourcePath, fallbackPath))
                {
                    return fallbackPath;
                }

                string uniqueFallbackPath = $"{sourcePath}.{reasonTag}-{DateTime.UtcNow.Ticks}-{Guid.NewGuid():N}.bak";
                File.Copy(sourcePath, uniqueFallbackPath, overwrite: false);
                return uniqueFallbackPath;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to preserve backup copy for '{sourcePath}': {ex.Message}");
            return null;
        }
    }

    private static bool FilesHaveIdenticalContent(string leftPath, string rightPath)
    {
        try
        {
            using var left = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var right = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (left.Length != right.Length)
            {
                return false;
            }

            const int bufferSize = 8192;
            var leftBuf = new byte[bufferSize];
            var rightBuf = new byte[bufferSize];
            while (true)
            {
                int leftRead = left.ReadAtLeast(leftBuf, bufferSize, throwOnEndOfStream: false);
                int rightRead = right.ReadAtLeast(rightBuf, bufferSize, throwOnEndOfStream: false);
                if (leftRead != rightRead)
                {
                    return false;
                }

                if (leftRead == 0)
                {
                    return true;
                }

                if (!leftBuf.AsSpan(0, leftRead).SequenceEqual(rightBuf.AsSpan(0, rightRead)))
                {
                    return false;
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private void SaveDocumentUnlocked(ModHistoryDocument document)
    {
        string path = StoreFilePath;
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] payload = Utf8NoBom.GetBytes(JsonSerializer.Serialize(document, JsonOptions));
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(payload);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static ModInstallHistoryEntry BuildInstallEntryFromManifest(
        ModRestoreManifest manifest,
        string restoreManifestPath,
        string backupDirectory,
        string? packagePath,
        string? author,
        string status,
        DateTimeOffset? restoredUtc)
    {
        var files = new List<ModHistoryFileChange>(manifest.Entries?.Count ?? 0);
        if (manifest.Entries != null)
        {
            foreach (var entry in manifest.Entries)
            {
                if (entry == null)
                {
                    continue;
                }

                files.Add(new ModHistoryFileChange
                {
                    RelativePath = entry.RelativePath,
                    Operation = entry.Operation.ToString(),
                    OriginalSha256 = entry.OriginalSha256,
                    PatchedSha256 = entry.PatchedSha256,
                    BackupRelativePath = entry.BackupRelativePath
                });
            }
        }

        return new ModInstallHistoryEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            InstallId = manifest.InstallId,
            TimestampUtc = manifest.AppliedUtc == default ? DateTimeOffset.UtcNow : manifest.AppliedUtc,
            TargetGameRoot = manifest.TargetRootPath,
            ModId = manifest.ModId,
            ModName = manifest.ModName,
            ModVersion = manifest.ModVersion,
            Author = author,
            PackagePath = packagePath,
            RestoreManifestPath = restoreManifestPath,
            BackupDirectory = backupDirectory,
            Status = status,
            RestoredUtc = restoredUtc,
            Files = files
        };
    }

    private static ModRestoreManifest? TryReadRestoreManifest(string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(manifestPath);
            var manifest = JsonSerializer.Deserialize<ModRestoreManifest>(bytes, ModPatchPackage.JsonOptions);
            if (manifest == null
                || manifest.SchemaVersion != ModPatchManager.CurrentRestoreSchemaVersion
                || string.IsNullOrWhiteSpace(manifest.InstallId)
                || string.IsNullOrWhiteSpace(manifest.ModId)
                || string.IsNullOrWhiteSpace(manifest.ModName)
                || string.IsNullOrWhiteSpace(manifest.ModVersion)
                || manifest.Entries == null
                || manifest.Entries.Count == 0)
            {
                Logger.Warning($"Skipped invalid or incompatible restore manifest '{manifestPath}'.");
                return null;
            }

            return manifest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: manifestPath);
            Logger.Warning(
                $"[{classified.Code}] Skipped unreadable or corrupt restore manifest '{manifestPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private static void SortDocument(ModHistoryDocument doc)
    {
        doc.AssetEdits.Sort(static (a, b) =>
        {
            int cmp = b.TimestampUtc.CompareTo(a.TimestampUtc);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.Id, a.Id);
        });

        doc.ModInstalls.Sort(static (a, b) =>
        {
            int cmp = b.TimestampUtc.CompareTo(a.TimestampUtc);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.InstallId, a.InstallId);
        });
    }

    private static bool IsSameInstall(ModInstallHistoryEntry existing, string installId, string normalizedManifestPath)
    {
        if (!string.IsNullOrWhiteSpace(installId)
            && string.Equals(existing.InstallId, installId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return PathsEqual(existing.RestoreManifestPath, normalizedManifestPath);
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        string normLeft = NormalizePathOrOriginal(left);
        string normRight = NormalizePathOrOriginal(right);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(normLeft, normRight, comparison);
    }

    private static string NormalizePathOrOriginal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }
}
