#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.Editing;

public enum ModFileCompatibilityState
{
    Match,
    AlreadyApplied,
    MissingTarget,
    OriginalHashMismatch,
    UnexpectedExistingFileOnAdd,
    InvalidPath
}

public sealed record ModFileCompatibilityStatus(
    string RelativePath,
    ModPatchFileOperation Operation,
    ModFileCompatibilityState Status,
    string? ExpectedSha256 = null,
    string? ActualSha256 = null,
    string? Message = null);

public sealed record ModCompatibilityReport(
    string ModId,
    string ModName,
    string ModVersion,
    bool IsCompatible,
    bool IsAlreadyApplied,
    IReadOnlyList<ModFileCompatibilityStatus> FileStatuses);

public sealed record ModPackageConflictParticipant(
    string PackagePath,
    string ModId,
    string ModName,
    string ModVersion,
    ModPatchFileOperation Operation);

public sealed record ModPackageConflict(
    string RelativePath,
    IReadOnlyList<ModPackageConflictParticipant> Packages);

public sealed record ModRestoreFileEntry(
    string RelativePath,
    ModPatchFileOperation Operation,
    string? BackupRelativePath,
    string? OriginalSha256,
    long? OriginalSize,
    string PatchedSha256,
    long PatchedSize);

public sealed record ModRestoreManifest(
    int SchemaVersion,
    string InstallId,
    string ModId,
    string ModName,
    string ModVersion,
    DateTimeOffset AppliedUtc,
    string TargetRootPath,
    string PackageFileName,
    IReadOnlyList<ModRestoreFileEntry> Entries);

public sealed record ModApplyResult(
    string RestoreManifestPath,
    string BackupDirectory,
    ModRestoreManifest Manifest);

public sealed record ModRestoreResult(
    int RestoredFileCount,
    int RemovedAddedFileCount,
    string RestoreManifestPath);

/// <summary>
/// Validates, detects conflicts across, non-destructively applies, and verifies full restoration
/// of mod patch packages against a target game root directory.
/// </summary>
public static class ModPatchManager
{
    public const int CurrentRestoreSchemaVersion = 1;
    public const string RestoreManifestFileName = "restore-manifest.json";
    public const string BackupsDirectoryName = "backups";

    internal static Action<string>? OnBeforeWriteTargetForTesting { get; set; }

    /// <summary>
    /// Validates whether a mod patch package is compatible with <paramref name="targetGameRoot"/>
    /// without modifying any files.
    /// </summary>
    public static ModCompatibilityReport ValidateCompatibility(string packagePath, string targetGameRoot)
    {
        if (string.IsNullOrWhiteSpace(targetGameRoot))
        {
            throw new ArgumentException("Target game root directory is required.", nameof(targetGameRoot));
        }

        string fullTargetRoot = Path.GetFullPath(targetGameRoot);
        if (!Directory.Exists(fullTargetRoot))
        {
            throw new DirectoryNotFoundException($"Target game root directory not found: '{fullTargetRoot}'.");
        }

        ModPatchManifest manifest = ModPatchPackage.ReadManifestCore(packagePath, allowInvalidEntryPaths: true);
        var statuses = new List<ModFileCompatibilityStatus>(manifest.Entries.Count);

        foreach (var entry in manifest.Entries)
        {
            if (!ModPatchPackage.TryNormalizeRelativePath(entry.RelativePath, out string normalized, out string? pathErr)
                || !string.Equals(entry.RelativePath, normalized, StringComparison.Ordinal))
            {
                statuses.Add(new ModFileCompatibilityStatus(
                    RelativePath: entry.RelativePath,
                    Operation: entry.Operation,
                    Status: ModFileCompatibilityState.InvalidPath,
                    ExpectedSha256: entry.OriginalSha256,
                    ActualSha256: null,
                    Message: pathErr ?? "Manifest relative path is not normalized."));
                continue;
            }

            string targetFilePath;
            try
            {
                targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, normalized);
            }
            catch (InvalidDataException ex)
            {
                statuses.Add(new ModFileCompatibilityStatus(
                    RelativePath: entry.RelativePath,
                    Operation: entry.Operation,
                    Status: ModFileCompatibilityState.InvalidPath,
                    ExpectedSha256: entry.OriginalSha256,
                    ActualSha256: null,
                    Message: ex.Message));
                continue;
            }

            if (entry.Operation == ModPatchFileOperation.Override)
            {
                if (!File.Exists(targetFilePath))
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.MissingTarget,
                        ExpectedSha256: entry.OriginalSha256,
                        ActualSha256: null,
                        Message: $"Target file '{normalized}' does not exist."));
                    continue;
                }

                var (actualSha, actualSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                if (string.Equals(actualSha, entry.OriginalSha256, StringComparison.Ordinal)
                    && actualSize == entry.OriginalSize)
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.Match,
                        ExpectedSha256: entry.OriginalSha256,
                        ActualSha256: actualSha,
                        Message: "Target file matches expected original hash."));
                }
                else if (string.Equals(actualSha, entry.PatchedSha256, StringComparison.Ordinal)
                    && actualSize == entry.PatchedSize)
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.AlreadyApplied,
                        ExpectedSha256: entry.PatchedSha256,
                        ActualSha256: actualSha,
                        Message: "Target file already matches patched hash."));
                }
                else
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.OriginalHashMismatch,
                        ExpectedSha256: entry.OriginalSha256,
                        ActualSha256: actualSha,
                        Message: $"Target file '{normalized}' hash mismatch (expected {entry.OriginalSha256}, found {actualSha})."));
                }
            }
            else
            {
                if (!File.Exists(targetFilePath))
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.Match,
                        ExpectedSha256: null,
                        ActualSha256: null,
                        Message: "Target path is free for added file."));
                    continue;
                }

                var (actualSha, actualSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                if (string.Equals(actualSha, entry.PatchedSha256, StringComparison.Ordinal)
                    && actualSize == entry.PatchedSize)
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.AlreadyApplied,
                        ExpectedSha256: entry.PatchedSha256,
                        ActualSha256: actualSha,
                        Message: "Added file already exists with patched hash."));
                }
                else
                {
                    statuses.Add(new ModFileCompatibilityStatus(
                        RelativePath: normalized,
                        Operation: entry.Operation,
                        Status: ModFileCompatibilityState.UnexpectedExistingFileOnAdd,
                        ExpectedSha256: null,
                        ActualSha256: actualSha,
                        Message: $"Target path '{normalized}' already exists with unexpected content."));
                }
            }
        }

        bool isAlreadyApplied = statuses.Count > 0 && statuses.All(static s => s.Status == ModFileCompatibilityState.AlreadyApplied);
        bool isCompatible = statuses.Count > 0 && statuses.All(static s => s.Status == ModFileCompatibilityState.Match);

        return new ModCompatibilityReport(
            ModId: manifest.Id,
            ModName: manifest.Name,
            ModVersion: manifest.Version,
            IsCompatible: isCompatible,
            IsAlreadyApplied: isAlreadyApplied,
            FileStatuses: statuses.AsReadOnly());
    }

    /// <summary>
    /// Inspects a set of mod patch packages and reports every relative path modified or added by more than one package.
    /// </summary>
    public static IReadOnlyList<ModPackageConflict> DetectPackageConflicts(IReadOnlyList<string> packagePaths)
    {
        ArgumentNullException.ThrowIfNull(packagePaths);
        if (packagePaths.Count < 2)
        {
            return Array.Empty<ModPackageConflict>();
        }

        var byRelativePath = new Dictionary<string, (string CanonicalPath, List<ModPackageConflictParticipant> Participants)>(
            StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < packagePaths.Count; i++)
        {
            string pkgPath = Path.GetFullPath(packagePaths[i]);
            ModPatchManifest manifest = ModPatchPackage.ReadManifest(pkgPath);

            foreach (var entry in manifest.Entries)
            {
                var participant = new ModPackageConflictParticipant(
                    PackagePath: pkgPath,
                    ModId: manifest.Id,
                    ModName: manifest.Name,
                    ModVersion: manifest.Version,
                    Operation: entry.Operation);

                if (!byRelativePath.TryGetValue(entry.RelativePath, out var bucket))
                {
                    bucket = (entry.RelativePath, new List<ModPackageConflictParticipant>());
                    byRelativePath[entry.RelativePath] = bucket;
                }

                bucket.Participants.Add(participant);
            }
        }

        return byRelativePath.Values
            .Where(static b => b.Participants.Count > 1)
            .OrderBy(static b => b.CanonicalPath, StringComparer.Ordinal)
            .Select(static b => new ModPackageConflict(b.CanonicalPath, b.Participants.AsReadOnly()))
            .ToArray();
    }

    /// <summary>
    /// Non-destructively applies a mod patch package to <paramref name="targetGameRoot"/>.
    /// Creates verified SHA-256 backups and persists restore-manifest.json before modifying any target file,
    /// and rolls back automatically if any error occurs mid-apply.
    /// </summary>
    public static ModApplyResult Apply(
        string packagePath,
        string targetGameRoot,
        string backupRootDirectory,
        bool allowOriginalHashMismatch = false)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            throw new ArgumentException("Package path is required.", nameof(packagePath));
        }
        if (string.IsNullOrWhiteSpace(targetGameRoot))
        {
            throw new ArgumentException("Target game root directory is required.", nameof(targetGameRoot));
        }
        if (string.IsNullOrWhiteSpace(backupRootDirectory))
        {
            throw new ArgumentException("Backup root directory is required.", nameof(backupRootDirectory));
        }

        string fullPackagePath = Path.GetFullPath(packagePath);
        string fullTargetRoot = Path.GetFullPath(targetGameRoot);
        string fullBackupRoot = Path.GetFullPath(backupRootDirectory);

        if (!Directory.Exists(fullTargetRoot))
        {
            throw new DirectoryNotFoundException($"Target game root directory not found: '{fullTargetRoot}'.");
        }

        // Strict manifest & archive/directory completeness & path-safety validation (no mutations yet)
        ModPatchManifest manifest = ModPatchPackage.ReadManifest(fullPackagePath);

        // Compatibility validation against target game root
        ModCompatibilityReport report = ValidateCompatibility(fullPackagePath, fullTargetRoot);
        var blocking = new List<ModFileCompatibilityStatus>();
        foreach (var st in report.FileStatuses)
        {
            switch (st.Status)
            {
                case ModFileCompatibilityState.Match:
                    break;
                case ModFileCompatibilityState.OriginalHashMismatch when allowOriginalHashMismatch:
                    break;
                case ModFileCompatibilityState.InvalidPath:
                    throw new InvalidDataException(st.Message ?? $"Invalid path '{st.RelativePath}'.");
                default:
                    blocking.Add(st);
                    break;
            }
        }

        if (blocking.Count > 0)
        {
            string summary = string.Join("; ", blocking.Select(static b => $"{b.RelativePath} ({b.Status})"));
            throw new InvalidOperationException($"Mod package '{manifest.Id}' is not compatible with target directory: {summary}.");
        }

        // Verify all payload bytes inside the package match their declared PatchedSha256 BEFORE creating backups or touching target
        using var packageSource = PackagePayloadSource.Open(fullPackagePath);
        foreach (var entry in manifest.Entries)
        {
            var (payloadSha, payloadSize) = packageSource.ComputeEntrySha256AndSize(entry.RelativePath);
            if (!string.Equals(payloadSha, entry.PatchedSha256, StringComparison.Ordinal) || payloadSize != entry.PatchedSize)
            {
                throw new InvalidDataException($"Package payload integrity check failed for '{entry.RelativePath}': expected SHA-256 {entry.PatchedSha256} ({entry.PatchedSize} bytes), found {payloadSha} ({payloadSize} bytes).");
            }
        }

        // Create isolated backup folder and copy + verify every original file BEFORE mutating targetGameRoot
        Directory.CreateDirectory(fullBackupRoot);
        DateTimeOffset appliedUtc = DateTimeOffset.UtcNow;
        string shortId = Guid.NewGuid().ToString("N");
        string installId = $"{appliedUtc:yyyyMMddTHHmmssfffZ}-{shortId[..12]}";
        string folderName = $"{appliedUtc:yyyyMMddTHHmmssfffZ}_{SanitizeFolderSegment(manifest.Id)}_{shortId[..8]}";
        string backupDir = Path.Combine(fullBackupRoot, folderName);
        if (Directory.Exists(backupDir))
        {
            throw new IOException($"Backup directory already exists: '{backupDir}'.");
        }

        string backupsSubDir = Path.Combine(backupDir, BackupsDirectoryName);
        string restoreManifestPath = Path.Combine(backupDir, RestoreManifestFileName);
        var restoreEntries = new List<ModRestoreFileEntry>(manifest.Entries.Count);
        ModRestoreManifest restoreManifest;

        try
        {
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(backupsSubDir);

            foreach (var entry in manifest.Entries)
            {
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
                if (entry.Operation == ModPatchFileOperation.Override)
                {
                    if (!File.Exists(targetFilePath))
                    {
                        throw new FileNotFoundException($"Target file disappeared before backup: '{targetFilePath}'.", targetFilePath);
                    }

                    // Record and verify the exact on-disk pre-mod bytes (important when allowOriginalHashMismatch == true)
                    var (preModSha, preModSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                    if (!allowOriginalHashMismatch
                        && (!string.Equals(preModSha, entry.OriginalSha256, StringComparison.Ordinal) || preModSize != entry.OriginalSize))
                    {
                        throw new InvalidOperationException($"Target file '{entry.RelativePath}' changed before backup.");
                    }

                    string backupFilePath = ModPatchPackage.ResolvePathUnderRoot(backupsSubDir, entry.RelativePath);
                    ModPatchPackage.CopyFileToNewPathFlushed(targetFilePath, backupFilePath);

                    var (backupSha, backupSize) = ModPatchPackage.ComputeFileSha256AndSize(backupFilePath);
                    if (!string.Equals(backupSha, preModSha, StringComparison.Ordinal) || backupSize != preModSize)
                    {
                        throw new IOException($"Backup SHA-256 verification failed for '{entry.RelativePath}'.");
                    }

                    restoreEntries.Add(new ModRestoreFileEntry(
                        RelativePath: entry.RelativePath,
                        Operation: ModPatchFileOperation.Override,
                        BackupRelativePath: $"{BackupsDirectoryName}/{entry.RelativePath}",
                        OriginalSha256: preModSha,
                        OriginalSize: preModSize,
                        PatchedSha256: entry.PatchedSha256,
                        PatchedSize: entry.PatchedSize));
                }
                else
                {
                    if (File.Exists(targetFilePath))
                    {
                        throw new IOException($"Target file unexpectedly appeared before apply: '{targetFilePath}'.");
                    }

                    restoreEntries.Add(new ModRestoreFileEntry(
                        RelativePath: entry.RelativePath,
                        Operation: ModPatchFileOperation.Add,
                        BackupRelativePath: null,
                        OriginalSha256: null,
                        OriginalSize: null,
                        PatchedSha256: entry.PatchedSha256,
                        PatchedSize: entry.PatchedSize));
                }
            }

            string trimmedPkgPath = fullPackagePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string packageFileName = Path.GetFileName(trimmedPkgPath);

            restoreManifest = new ModRestoreManifest(
                SchemaVersion: CurrentRestoreSchemaVersion,
                InstallId: installId,
                ModId: manifest.Id,
                ModName: manifest.Name,
                ModVersion: manifest.Version,
                AppliedUtc: appliedUtc,
                TargetRootPath: fullTargetRoot,
                PackageFileName: packageFileName,
                Entries: restoreEntries.AsReadOnly());

            // Persist restore-manifest.json to disk BEFORE mutating targetGameRoot
            byte[] restoreManifestBytes = ModPatchPackage.Utf8NoBom.GetBytes(
                JsonSerializer.Serialize(restoreManifest, ModPatchPackage.JsonOptions));
            ModPatchPackage.WriteNewFileAtomic(restoreManifestPath, restoreManifestBytes);
        }
        catch
        {
            TryDeleteDirectory(backupDir);
            throw;
        }

        // Apply entries into targetGameRoot with atomic temp-file writes and full automatic rollback on failure
        var appliedEntries = new List<ModRestoreFileEntry>(restoreEntries.Count);
        var createdDirectories = new List<string>();

        try
        {
            foreach (var restoreEntry in restoreEntries)
            {
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, restoreEntry.RelativePath);
                string targetParentDir = Path.GetDirectoryName(targetFilePath)!;

                EnsureDirectoriesAndTrackCreated(fullTargetRoot, targetParentDir, createdDirectories);

                string tempTargetFile = Path.Combine(targetParentDir, $".asmod-apply-{Path.GetRandomFileName()}");
                try
                {
                    packageSource.ExtractEntryToNewFile(restoreEntry.RelativePath, tempTargetFile);
                    var (stagedSha, stagedSize) = ModPatchPackage.ComputeFileSha256AndSize(tempTargetFile);
                    if (!string.Equals(stagedSha, restoreEntry.PatchedSha256, StringComparison.Ordinal) || stagedSize != restoreEntry.PatchedSize)
                    {
                        throw new InvalidDataException($"Staged payload verification failed for '{restoreEntry.RelativePath}'.");
                    }

                    OnBeforeWriteTargetForTesting?.Invoke(restoreEntry.RelativePath);

                    appliedEntries.Add(restoreEntry);
                    if (restoreEntry.Operation == ModPatchFileOperation.Override)
                    {
                        File.Move(tempTargetFile, targetFilePath, overwrite: true);
                    }
                    else
                    {
                        File.Move(tempTargetFile, targetFilePath, overwrite: false);
                    }

                    var (writtenSha, writtenSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                    if (!string.Equals(writtenSha, restoreEntry.PatchedSha256, StringComparison.Ordinal) || writtenSize != restoreEntry.PatchedSize)
                    {
                        throw new IOException($"Post-write SHA-256 verification failed for '{restoreEntry.RelativePath}'.");
                    }
                }
                finally
                {
                    if (File.Exists(tempTargetFile))
                    {
                        try { File.Delete(tempTargetFile); } catch { }
                    }
                }
            }
        }
        catch (Exception applyEx)
        {
            var rollbackErrors = RollbackAppliedChanges(fullTargetRoot, backupDir, appliedEntries, createdDirectories);
            if (rollbackErrors.Count == 0)
            {
                TryDeleteDirectory(backupDir);
                throw;
            }

            var allErrors = new List<Exception>(rollbackErrors.Count + 1) { applyEx };
            allErrors.AddRange(rollbackErrors);
            throw new AggregateException(
                $"Mod apply failed and rollback encountered errors. Backup preserved at '{backupDir}'.",
                allErrors);
        }

        return new ModApplyResult(
            RestoreManifestPath: restoreManifestPath,
            BackupDirectory: backupDir,
            Manifest: restoreManifest);
    }

    /// <summary>
    /// Verifies backup SHA-256 integrity first, then restores all overridden original files, removes all
    /// added files, and prunes empty directories created solely by added files (never deleting <paramref name="targetGameRoot"/>).
    /// </summary>
    public static ModRestoreResult Restore(
        string restoreManifestPath,
        string targetGameRoot,
        bool deleteBackupAfterRestore = false)
    {
        if (string.IsNullOrWhiteSpace(restoreManifestPath))
        {
            throw new ArgumentException("Restore manifest path is required.", nameof(restoreManifestPath));
        }
        if (string.IsNullOrWhiteSpace(targetGameRoot))
        {
            throw new ArgumentException("Target game root directory is required.", nameof(targetGameRoot));
        }

        string fullManifestPath = Path.GetFullPath(restoreManifestPath);
        string fullTargetRoot = Path.GetFullPath(targetGameRoot);

        if (!File.Exists(fullManifestPath))
        {
            throw new FileNotFoundException($"Restore manifest not found: '{fullManifestPath}'.", fullManifestPath);
        }
        if (!Directory.Exists(fullTargetRoot))
        {
            throw new DirectoryNotFoundException($"Target game root directory not found: '{fullTargetRoot}'.");
        }

        string backupDir = Path.GetDirectoryName(fullManifestPath)
            ?? throw new InvalidDataException($"Invalid restore manifest path: '{fullManifestPath}'.");

        ModRestoreManifest restoreManifest = ReadAndValidateRestoreManifest(fullManifestPath);

        // Pre-flight verification: verify every backup file's SHA-256 and target path safety BEFORE touching targetGameRoot
        var overridePlan = new List<(ModRestoreFileEntry Entry, string BackupFilePath, string TargetFilePath)>();
        var addPlan = new List<(ModRestoreFileEntry Entry, string TargetFilePath)>();

        foreach (var entry in restoreManifest.Entries)
        {
            string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
            if (entry.Operation == ModPatchFileOperation.Override)
            {
                string backupFilePath = ModPatchPackage.ResolvePathUnderRoot(backupDir, entry.BackupRelativePath!);
                if (!File.Exists(backupFilePath))
                {
                    throw new FileNotFoundException($"Backup file missing for '{entry.RelativePath}': '{backupFilePath}'.", backupFilePath);
                }

                var (backupSha, backupSize) = ModPatchPackage.ComputeFileSha256AndSize(backupFilePath);
                if (!string.Equals(backupSha, entry.OriginalSha256, StringComparison.Ordinal) || backupSize != entry.OriginalSize)
                {
                    throw new InvalidDataException($"Backup SHA-256 verification failed for '{entry.RelativePath}': expected {entry.OriginalSha256} ({entry.OriginalSize} bytes), found {backupSha} ({backupSize} bytes).");
                }

                overridePlan.Add((entry, backupFilePath, targetFilePath));
            }
            else
            {
                addPlan.Add((entry, targetFilePath));
            }
        }

        int restoredCount = 0;
        foreach (var (entry, backupFilePath, targetFilePath) in overridePlan)
        {
            string targetParentDir = Path.GetDirectoryName(targetFilePath)!;
            Directory.CreateDirectory(targetParentDir);

            string tempRestoreFile = Path.Combine(targetParentDir, $".asmod-restore-{Path.GetRandomFileName()}");
            try
            {
                ModPatchPackage.CopyFileToNewPathFlushed(backupFilePath, tempRestoreFile);
                File.Move(tempRestoreFile, targetFilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempRestoreFile))
                {
                    try { File.Delete(tempRestoreFile); } catch { }
                }
            }

            var (restoredSha, restoredSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
            if (!string.Equals(restoredSha, entry.OriginalSha256, StringComparison.Ordinal) || restoredSize != entry.OriginalSize)
            {
                throw new IOException($"Restored file SHA-256 verification failed for '{entry.RelativePath}'.");
            }

            restoredCount++;
        }

        int removedAddedCount = 0;
        var candidatePruneDirs = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var (_, targetFilePath) in addPlan)
        {
            if (File.Exists(targetFilePath))
            {
                File.Delete(targetFilePath);
                removedAddedCount++;
            }

            CollectAncestorDirectoriesStrictlyUnderRoot(fullTargetRoot, Path.GetDirectoryName(targetFilePath), candidatePruneDirs);
        }

        PruneEmptyDirectoriesStrictlyUnderRoot(fullTargetRoot, candidatePruneDirs);

        if (deleteBackupAfterRestore)
        {
            Directory.Delete(backupDir, recursive: true);
        }

        return new ModRestoreResult(
            RestoredFileCount: restoredCount,
            RemovedAddedFileCount: removedAddedCount,
            RestoreManifestPath: fullManifestPath);
    }

    /// <summary>
    /// Lists all installed restore manifests found in <paramref name="backupRootDirectory"/>, ordered newest-first.
    /// </summary>
    public static IReadOnlyList<ModRestoreManifest> ListInstalledRestoreManifests(string backupRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupRootDirectory))
        {
            throw new ArgumentException("Backup root directory is required.", nameof(backupRootDirectory));
        }

        string fullBackupRoot = Path.GetFullPath(backupRootDirectory);
        if (!Directory.Exists(fullBackupRoot))
        {
            return Array.Empty<ModRestoreManifest>();
        }

        var manifestPaths = new List<string>();
        string rootManifest = Path.Combine(fullBackupRoot, RestoreManifestFileName);
        if (File.Exists(rootManifest))
        {
            manifestPaths.Add(rootManifest);
        }

        foreach (string subDir in Directory.EnumerateDirectories(fullBackupRoot))
        {
            string candidate = Path.Combine(subDir, RestoreManifestFileName);
            if (File.Exists(candidate))
            {
                manifestPaths.Add(candidate);
            }
        }

        var manifests = new List<ModRestoreManifest>(manifestPaths.Count);
        foreach (string path in manifestPaths)
        {
            manifests.Add(ReadAndValidateRestoreManifest(path));
        }

        return manifests
            .OrderByDescending(static m => m.AppliedUtc)
            .ThenByDescending(static m => m.InstallId, StringComparer.Ordinal)
            .ToArray();
    }

    private static ModRestoreManifest ReadAndValidateRestoreManifest(string manifestPath)
    {
        byte[] bytes = File.ReadAllBytes(manifestPath);
        ModRestoreManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ModRestoreManifest>(bytes, ModPatchPackage.JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Failed to parse '{RestoreManifestFileName}' at '{manifestPath}': {ex.Message}", ex);
        }

        if (manifest == null)
        {
            throw new InvalidDataException($"Restore manifest '{manifestPath}' deserialized to null.");
        }

        if (manifest.SchemaVersion != CurrentRestoreSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported restore manifest schema version {manifest.SchemaVersion}; expected {CurrentRestoreSchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(manifest.InstallId)
            || string.IsNullOrWhiteSpace(manifest.ModId)
            || string.IsNullOrWhiteSpace(manifest.ModName)
            || string.IsNullOrWhiteSpace(manifest.ModVersion))
        {
            throw new InvalidDataException($"Restore manifest '{manifestPath}' is missing required metadata.");
        }

        if (manifest.Entries == null || manifest.Entries.Count == 0)
        {
            throw new InvalidDataException($"Restore manifest '{manifestPath}' contains no entries.");
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            if (entry == null)
            {
                throw new InvalidDataException("Restore manifest contains a null entry.");
            }

            string normalized = ModPatchPackage.NormalizeAndValidateRelativePath(entry.RelativePath);
            if (!string.Equals(entry.RelativePath, normalized, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Restore manifest entry path '{entry.RelativePath}' is not normalized.");
            }

            if (!seenPaths.Add(normalized))
            {
                throw new InvalidDataException($"Restore manifest contains duplicate entry '{normalized}'.");
            }

            if (!Enum.IsDefined(entry.Operation))
            {
                throw new InvalidDataException($"Restore manifest entry '{normalized}' has invalid operation '{entry.Operation}'.");
            }

            if (!ModPatchPackage.IsValidLowercaseSha256(entry.PatchedSha256) || entry.PatchedSize < 0)
            {
                throw new InvalidDataException($"Restore manifest entry '{normalized}' has invalid patched hash or size.");
            }

            if (entry.Operation == ModPatchFileOperation.Override)
            {
                if (string.IsNullOrWhiteSpace(entry.BackupRelativePath))
                {
                    throw new InvalidDataException($"Override restore entry '{normalized}' is missing backupRelativePath.");
                }

                string normalizedBackup = ModPatchPackage.NormalizeAndValidateRelativePath(entry.BackupRelativePath);
                if (!string.Equals(entry.BackupRelativePath, normalizedBackup, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Override restore entry '{normalized}' has unnormalized backupRelativePath '{entry.BackupRelativePath}'.");
                }

                if (!ModPatchPackage.IsValidLowercaseSha256(entry.OriginalSha256)
                    || !entry.OriginalSize.HasValue
                    || entry.OriginalSize.Value < 0)
                {
                    throw new InvalidDataException($"Override restore entry '{normalized}' is missing valid originalSha256 or originalSize.");
                }
            }
        }

        return manifest;
    }

    private static List<Exception> RollbackAppliedChanges(
        string fullTargetRoot,
        string backupDir,
        List<ModRestoreFileEntry> appliedEntries,
        List<string> createdDirectories)
    {
        var errors = new List<Exception>();

        for (int i = appliedEntries.Count - 1; i >= 0; i--)
        {
            var entry = appliedEntries[i];
            try
            {
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
                if (entry.Operation == ModPatchFileOperation.Override)
                {
                    string backupFilePath = ModPatchPackage.ResolvePathUnderRoot(backupDir, entry.BackupRelativePath!);
                    string targetParentDir = Path.GetDirectoryName(targetFilePath)!;
                    Directory.CreateDirectory(targetParentDir);

                    string tempRollbackFile = Path.Combine(targetParentDir, $".asmod-rollback-{Path.GetRandomFileName()}");
                    try
                    {
                        ModPatchPackage.CopyFileToNewPathFlushed(backupFilePath, tempRollbackFile);
                        File.Move(tempRollbackFile, targetFilePath, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(tempRollbackFile))
                        {
                            try { File.Delete(tempRollbackFile); } catch { }
                        }
                    }

                    var (restoredSha, restoredSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                    if (!string.Equals(restoredSha, entry.OriginalSha256, StringComparison.Ordinal) || restoredSize != entry.OriginalSize)
                    {
                        throw new IOException($"Rollback verification failed for '{entry.RelativePath}'.");
                    }
                }
                else
                {
                    if (File.Exists(targetFilePath))
                    {
                        File.Delete(targetFilePath);
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        PruneEmptyDirectoriesStrictlyUnderRoot(fullTargetRoot, createdDirectories);
        return errors;
    }

    private static void EnsureDirectoriesAndTrackCreated(string fullTargetRoot, string directoryPath, List<string> createdDirectories)
    {
        var toCreate = new Stack<string>();
        string? current = Path.GetFullPath(directoryPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string normalizedRoot = TrimTrailingSeparators(Path.GetFullPath(fullTargetRoot));

        while (!string.IsNullOrEmpty(current)
            && !Directory.Exists(current)
            && !string.Equals(TrimTrailingSeparators(current), normalizedRoot, comparison))
        {
            toCreate.Push(current);
            current = Path.GetDirectoryName(current);
        }

        while (toCreate.Count > 0)
        {
            string dir = toCreate.Pop();
            Directory.CreateDirectory(dir);
            createdDirectories.Add(dir);
        }
    }

    private static void CollectAncestorDirectoriesStrictlyUnderRoot(
        string fullTargetRoot,
        string? startDirectory,
        HashSet<string> collector)
    {
        if (string.IsNullOrEmpty(startDirectory))
        {
            return;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string normalizedRoot = TrimTrailingSeparators(Path.GetFullPath(fullTargetRoot));
        string rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;
        string? current = TrimTrailingSeparators(Path.GetFullPath(startDirectory));

        while (!string.IsNullOrEmpty(current)
            && !string.Equals(current, normalizedRoot, comparison)
            && current.StartsWith(rootWithSep, comparison))
        {
            collector.Add(current);
            string? parent = Path.GetDirectoryName(current);
            current = string.IsNullOrEmpty(parent) ? null : TrimTrailingSeparators(parent);
        }
    }

    private static void PruneEmptyDirectoriesStrictlyUnderRoot(string fullTargetRoot, IEnumerable<string> candidateDirectories)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string normalizedRoot = TrimTrailingSeparators(Path.GetFullPath(fullTargetRoot));
        string rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;

        foreach (string dir in candidateDirectories
            .Select(static d => TrimTrailingSeparators(Path.GetFullPath(d)))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderByDescending(static d => d.Length))
        {
            if (string.Equals(dir, normalizedRoot, comparison) || !dir.StartsWith(rootWithSep, comparison))
            {
                continue;
            }

            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                try { Directory.Delete(dir, recursive: false); } catch { }
            }
        }
    }

    private static string TrimTrailingSeparators(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

    private static string SanitizeFolderSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char ch in value.Trim())
        {
            if ((ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch is '-' or '_' or '.')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        string sanitized = sb.ToString().Trim('.');
        if (sanitized.Length == 0)
        {
            sanitized = "mod";
        }
        return sanitized.Length > 48 ? sanitized[..48] : sanitized;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }

    private sealed class PackagePayloadSource : IDisposable
    {
        private readonly ZipArchive? _zipArchive;
        private readonly Dictionary<string, ZipArchiveEntry>? _zipEntries;
        private readonly string? _filesRootDirectory;

        private PackagePayloadSource(ZipArchive zipArchive, Dictionary<string, ZipArchiveEntry> zipEntries)
        {
            _zipArchive = zipArchive;
            _zipEntries = zipEntries;
        }

        private PackagePayloadSource(string filesRootDirectory)
        {
            _filesRootDirectory = filesRootDirectory;
        }

        public static PackagePayloadSource Open(string fullPackagePath)
        {
            if (Directory.Exists(fullPackagePath))
            {
                return new PackagePayloadSource(Path.Combine(fullPackagePath, ModPatchPackage.FilesDirectoryName));
            }

            var archive = ModPatchPackage.OpenZipArchiveReadOnly(fullPackagePath);
            var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            string prefix = ModPatchPackage.FilesDirectoryName + "/";
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.StartsWith(prefix, StringComparison.Ordinal) && !(entry.FullName.EndsWith('/') && entry.Length == 0))
                {
                    string rel = entry.FullName.Substring(prefix.Length);
                    map[rel] = entry;
                }
            }

            return new PackagePayloadSource(archive, map);
        }

        public (string Sha256, long Size) ComputeEntrySha256AndSize(string normalizedRelativePath)
        {
            if (_zipEntries != null)
            {
                if (!_zipEntries.TryGetValue(normalizedRelativePath, out var zipEntry))
                {
                    throw new InvalidDataException($"Package archive is missing payload entry '{ModPatchPackage.FilesDirectoryName}/{normalizedRelativePath}'.");
                }

                using var stream = zipEntry.Open();
                return ModPatchPackage.ComputeStreamSha256AndSize(stream);
            }

            string payloadPath = ModPatchPackage.ResolvePathUnderRoot(_filesRootDirectory!, normalizedRelativePath);
            if (!File.Exists(payloadPath))
            {
                throw new InvalidDataException($"Package directory is missing payload file '{ModPatchPackage.FilesDirectoryName}/{normalizedRelativePath}'.");
            }

            return ModPatchPackage.ComputeFileSha256AndSize(payloadPath);
        }

        public void ExtractEntryToNewFile(string normalizedRelativePath, string destinationPath)
        {
            if (_zipEntries != null)
            {
                if (!_zipEntries.TryGetValue(normalizedRelativePath, out var zipEntry))
                {
                    throw new InvalidDataException($"Package archive is missing payload entry '{ModPatchPackage.FilesDirectoryName}/{normalizedRelativePath}'.");
                }

                using var src = zipEntry.Open();
                using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
                return;
            }

            string payloadPath = ModPatchPackage.ResolvePathUnderRoot(_filesRootDirectory!, normalizedRelativePath);
            ModPatchPackage.CopyFileToNewPathFlushed(payloadPath, destinationPath);
        }

        public void Dispose()
        {
            _zipArchive?.Dispose();
        }
    }
}
