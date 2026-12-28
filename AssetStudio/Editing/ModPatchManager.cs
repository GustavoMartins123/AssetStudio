#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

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
    long PatchedSize,
    ModPatchOperationKind OperationKind = ModPatchOperationKind.BinaryFileReplacement,
    IReadOnlyList<ModPatchStructuredEditTarget>? StructuredEdits = null);

public sealed record ModRestoreManifest(
    int SchemaVersion,
    string InstallId,
    string ModId,
    string ModName,
    string ModVersion,
    DateTimeOffset AppliedUtc,
    string TargetRootPath,
    string PackageFileName,
    IReadOnlyList<ModRestoreFileEntry> Entries,
    ModPatchTargetCompatibility? TargetCompatibility = null);

public sealed record ModApplyResult(
    string RestoreManifestPath,
    string BackupDirectory,
    ModRestoreManifest Manifest)
{
    public string? JournalPath { get; init; }
    public bool IndependentReopenVerified { get; init; }
}

public sealed record ModRestoreExternalModification(
    string RelativePath,
    ModPatchFileOperation Operation,
    string ExpectedPatchedSha256,
    string? ActualTargetSha256,
    string Message);

public sealed record ModRestoreResult(
    int RestoredFileCount,
    int RemovedAddedFileCount,
    string RestoreManifestPath,
    IReadOnlyList<ModRestoreExternalModification>? ExternalModificationsDetected = null);

public sealed record ModPatchApplyOptions(
    string? BackupRootDirectory = null,
    string? TargetUnityVersion = null,
    ModPatchSafetyLimits? SafetyLimits = null,
    bool AllowOriginalHashMismatch = false,
    bool AllowConflictingPackages = false,
    bool AllowAlreadyApplied = false,
    bool AutoDetectTargetUnityVersion = true,
    IReadOnlyList<ModPatchManifest>? InstalledPackageManifests = null,
    IReadOnlyCollection<string>? InstalledPackageIds = null,
    IReadOnlyDictionary<string, string>? InstalledPackageVersions = null)
{
    public bool RequireStrictContainerReopenValidation { get; init; }
    public string? JournalDirectory { get; init; }
    public Action<ModRestoreManifest, string>? PostApplyVerifier { get; init; }
}

public sealed record ModBatchInstallPlan(
    bool CanApply,
    IReadOnlyList<string> OrderedPackagePaths,
    IReadOnlyList<string> OrderedPackageIds,
    ModPatchDependencyResolutionResult DependencyResolution,
    IReadOnlyList<ModPatchSafetyReport> SafetyReports,
    IReadOnlyList<string> BlockingReasons);

public sealed record ModBatchApplyResult(
    IReadOnlyList<ModApplyResult> AppliedPackages,
    IReadOnlyList<string> OrderedPackageIds,
    ModPatchDependencyResolutionResult DependencyResolution);

public sealed record ModBatchRestoreResult(
    IReadOnlyList<ModRestoreResult> RestoredPackages,
    int TotalRestoredFileCount,
    int TotalRemovedAddedFileCount);

public sealed record ModPatchRestoreOptions(
    bool DeleteBackupAfterRestore = false,
    bool AllowExternalModifications = false);

public sealed record ModRestorePreflightReport(
    string RestoreManifestPath,
    string ModId,
    string ModVersion,
    bool BackupIntegrityValid,
    bool CanRestoreWithoutForcing,
    IReadOnlyList<string> BackupErrors,
    IReadOnlyList<ModRestoreExternalModification> ExternalModifications);

public enum ModPatchPlannedActionKind
{
    OverrideBinaryFile,
    AddBinaryFile,
    ApplyStructuredAssetEdit,
    SkipAlreadyApplied,
    Blocked
}

public sealed record ModPatchPlannedFileAction(
    string RelativePath,
    ModPatchFileOperation FileOperation,
    ModPatchOperationKind OperationKind,
    ModPatchPlannedActionKind PlannedAction,
    string? ExpectedOriginalSha256,
    string? ActualTargetSha256,
    string PatchedSha256,
    string Message);

public sealed record ModPatchSimulationReport(
    string PackagePath,
    string TargetDirectory,
    string? ModId,
    string? ModName,
    string? ModVersion,
    bool CanApply,
    bool IsAlreadyApplied,
    ModPatchSafetyReport SafetyReport,
    IReadOnlyList<ModPatchSafetyIssue> SafetyIssues,
    IReadOnlyList<ModPatchCompatibilityIssue> CompatibilityIssues,
    IReadOnlyList<ModFileCompatibilityStatus> HashMismatches,
    IReadOnlyList<ModPatchConflictItem> Conflicts,
    IReadOnlyList<ModPatchMergeableOverlap> MergeableStructuredOverlaps,
    IReadOnlyList<ModPatchPlannedFileAction> PlannedFileActions)
{
    public string ToSummaryString()
    {
        var sb = new StringBuilder();
        string modLabel = string.IsNullOrEmpty(ModId)
            ? Path.GetFileName(PackagePath)
            : $"{ModId} v{ModVersion} ({ModName})";

        sb.AppendLine($"Mod Patch Simulation: {modLabel}");
        sb.AppendLine($"Target: {TargetDirectory}");
        sb.AppendLine($"CanApply: {CanApply} | AlreadyApplied: {IsAlreadyApplied} | Safe: {SafetyReport.IsSafe}");

        if (SafetyIssues.Count > 0)
        {
            sb.AppendLine($"Safety Issues ({SafetyIssues.Count}):");
            foreach (var issue in SafetyIssues)
            {
                sb.AppendLine($"  - [{issue.Severity}] {issue.Kind}: {issue.Message}");
            }
        }

        if (CompatibilityIssues.Count > 0)
        {
            sb.AppendLine($"Compatibility Issues ({CompatibilityIssues.Count}):");
            foreach (var issue in CompatibilityIssues)
            {
                sb.AppendLine($"  - {issue.Kind}: {issue.Message}");
            }
        }

        if (HashMismatches.Count > 0)
        {
            sb.AppendLine($"Hash Mismatches ({HashMismatches.Count}):");
            foreach (var mismatch in HashMismatches)
            {
                sb.AppendLine($"  - {mismatch.RelativePath}: expected {mismatch.ExpectedSha256}, found {mismatch.ActualSha256}");
            }
        }

        if (Conflicts.Count > 0)
        {
            sb.AppendLine($"Package Conflicts ({Conflicts.Count}):");
            foreach (var conflict in Conflicts)
            {
                sb.AppendLine($"  - {conflict.Kind} [{string.Join(", ", conflict.PackageIds)}]: {conflict.Message}");
            }
        }

        if (MergeableStructuredOverlaps.Count > 0)
        {
            sb.AppendLine($"Mergeable Structured Overlaps ({MergeableStructuredOverlaps.Count}):");
            foreach (var overlap in MergeableStructuredOverlaps)
            {
                sb.AppendLine($"  - {overlap.RelativePath}: {overlap.Reason}");
            }
        }

        if (PlannedFileActions.Count > 0)
        {
            sb.AppendLine($"Planned File Actions ({PlannedFileActions.Count}):");
            foreach (var action in PlannedFileActions)
            {
                sb.AppendLine($"  - [{action.PlannedAction}] {action.RelativePath} ({action.FileOperation}/{action.OperationKind})");
            }
        }

        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Validates, simulates, detects conflicts across, non-destructively applies, uninstalls,
/// and verifies full transactional restoration of mod patch packages against a target directory.
/// </summary>
public static class ModPatchManager
{
    public const int CurrentRestoreSchemaVersion = 1;
    public const string RestoreManifestFileName = "restore-manifest.json";
    public const string BackupsDirectoryName = "backups";
    private const string InstallJournalFileName = ".install-journal.json";

    private static readonly AsyncLocal<Action<string>?> BeforeWriteHookLocal = new();
    private static readonly AsyncLocal<Action<string>?> AfterWriteHookLocal = new();
    private static readonly AsyncLocal<Action<string>?> BeforeRestoreHookLocal = new();
    private static readonly AsyncLocal<Action<string>?> BeforeDeleteBackupHookLocal = new();

    internal static Action<string>? OnBeforeWriteTargetForTesting
    {
        get => BeforeWriteHookLocal.Value;
        set => BeforeWriteHookLocal.Value = value;
    }

    internal static Action<string>? OnAfterWriteTargetForTesting
    {
        get => AfterWriteHookLocal.Value;
        set => AfterWriteHookLocal.Value = value;
    }

    internal static Action<string>? OnBeforeRestoreTargetForTesting
    {
        get => BeforeRestoreHookLocal.Value;
        set => BeforeRestoreHookLocal.Value = value;
    }

    internal static Action<string>? OnBeforeDeleteBackupAfterRestoreForTesting
    {
        get => BeforeDeleteBackupHookLocal.Value;
        set => BeforeDeleteBackupHookLocal.Value = value;
    }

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
        return EvaluateFileCompatibility(manifest, fullTargetRoot);
    }

    /// <summary>
    /// Performs a complete dry-run simulation of applying <paramref name="packagePath"/> to
    /// <paramref name="targetDirectory"/> with ZERO writes to disk. Runs single-pass pre-extraction
    /// security inspection, payload SHA-256 verification, target compatibility checks, hash verification
    /// against live target files, and multi-package conflict detection against already-installed packages.
    /// </summary>
    public static ModPatchSimulationReport SimulateApply(
        string packagePath,
        string targetDirectory,
        ModPatchApplyOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            throw new ArgumentException("Package path is required.", nameof(packagePath));
        }
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException("Target directory is required.", nameof(targetDirectory));
        }

        ModPatchApplyOptions effectiveOptions = options ?? new ModPatchApplyOptions();
        ModPatchSafetyLimits safetyLimits = effectiveOptions.SafetyLimits ?? ModPatchSafetyLimits.Default;
        safetyLimits.Validate();

        string fullPackagePath = Path.GetFullPath(packagePath);
        string fullTargetDir = Path.GetFullPath(targetDirectory);

        using var session = ModPatchPackage.OpenInspectedPackageSession(
            fullPackagePath,
            safetyLimits,
            verifyManifestPayloadHashes: true);

        return SimulateApplyFromSession(session, fullPackagePath, fullTargetDir, effectiveOptions);
    }

    private static ModPatchSimulationReport SimulateApplyFromSession(
        ModPatchPackage.InspectedPackageSession session,
        string fullPackagePath,
        string fullTargetDir,
        ModPatchApplyOptions effectiveOptions)
    {
        ModPatchSafetyReport safetyReport = session.SafetyReport;
        var safetyIssues = safetyReport.Issues;

        if (!safetyReport.IsSafe || session.Manifest == null)
        {
            var compatOnUnsafe = new List<ModPatchCompatibilityIssue>();
            if (!Directory.Exists(fullTargetDir))
            {
                compatOnUnsafe.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.TargetDirectoryMissing,
                    $"Target directory not found: '{fullTargetDir}'."));
            }

            return new ModPatchSimulationReport(
                PackagePath: fullPackagePath,
                TargetDirectory: fullTargetDir,
                ModId: session.Manifest?.Id,
                ModName: session.Manifest?.Name,
                ModVersion: session.Manifest?.Version,
                CanApply: false,
                IsAlreadyApplied: false,
                SafetyReport: safetyReport,
                SafetyIssues: safetyIssues,
                CompatibilityIssues: compatOnUnsafe.AsReadOnly(),
                HashMismatches: Array.Empty<ModFileCompatibilityStatus>(),
                Conflicts: Array.Empty<ModPatchConflictItem>(),
                MergeableStructuredOverlaps: Array.Empty<ModPatchMergeableOverlap>(),
                PlannedFileActions: Array.Empty<ModPatchPlannedFileAction>());
        }

        ModPatchManifest manifest = session.Manifest;

        var (activeInstalledManifests, installedIds, installedVersions) = GatherInstalledPackagesContext(
            fullTargetDir,
            manifest.Id,
            effectiveOptions);

        string? resolvedUnityVersion = effectiveOptions.TargetUnityVersion;
        if (string.IsNullOrWhiteSpace(resolvedUnityVersion)
            && effectiveOptions.AutoDetectTargetUnityVersion
            && HasUnityVersionConstraint(manifest.TargetCompatibility)
            && Directory.Exists(fullTargetDir))
        {
            resolvedUnityVersion = ModPatchConflictAnalyzer.TryDetectTargetUnityVersion(
                fullTargetDir,
                manifest.Entries.Select(static e => e.RelativePath).ToArray());
        }

        var targetProject = new ModTargetProjectInfo(
            TargetRootDirectory: fullTargetDir,
            UnityVersion: resolvedUnityVersion,
            InstalledPackageIds: installedIds,
            InstalledPackageVersions: installedVersions);

        ModTargetCompatibilityResult targetCompat = ModPatchConflictAnalyzer.ValidateCompatibility(manifest, targetProject);

        ModCompatibilityReport? fileReport = Directory.Exists(fullTargetDir)
            ? EvaluateFileCompatibility(manifest, fullTargetDir)
            : null;

        bool isAlreadyApplied = fileReport?.IsAlreadyApplied ?? false;
        var hashMismatches = fileReport == null
            ? Array.Empty<ModFileCompatibilityStatus>()
            : fileReport.FileStatuses
                .Where(static s => s.Status == ModFileCompatibilityState.OriginalHashMismatch)
                .ToArray();

        // Multi-package conflict detection against active installed packages
        var packagesForConflictCheck = new List<ModPatchManifest>(activeInstalledManifests.Count + 1);
        packagesForConflictCheck.AddRange(activeInstalledManifests);
        packagesForConflictCheck.Add(manifest);

        ModPatchConflictReport conflictReport = ModPatchConflictAnalyzer.DetectConflicts(
            packagesForConflictCheck,
            installedIds,
            installedVersions);

        bool hasBlockingCompatIssue = false;
        foreach (var issue in targetCompat.Issues)
        {
            if (issue.Kind == ModPatchCompatibilityIssueKind.OriginalHashMismatch && effectiveOptions.AllowOriginalHashMismatch)
            {
                continue;
            }
            if (issue.Kind == ModPatchCompatibilityIssueKind.AlreadyApplied && effectiveOptions.AllowAlreadyApplied)
            {
                continue;
            }
            hasBlockingCompatIssue = true;
            break;
        }

        bool hasBlockingConflict = conflictReport.HasConflicts && !effectiveOptions.AllowConflictingPackages;
        bool hasBlockingAlreadyApplied = isAlreadyApplied && !effectiveOptions.AllowAlreadyApplied;
        bool canApply = safetyReport.IsSafe
            && !hasBlockingCompatIssue
            && !hasBlockingConflict
            && !hasBlockingAlreadyApplied;

        // Build per-file planned action preview
        var fileStatusByPath = fileReport?.FileStatuses.ToDictionary(
            static s => s.RelativePath,
            StringComparer.OrdinalIgnoreCase);

        var conflictingPaths = new HashSet<string>(
            conflictReport.Conflicts
                .Where(static c => !string.IsNullOrEmpty(c.RelativePath))
                .Select(static c => c.RelativePath!),
            StringComparer.OrdinalIgnoreCase);

        var plannedActions = new List<ModPatchPlannedFileAction>(manifest.Entries.Count);
        foreach (var entry in manifest.Entries)
        {
            ModFileCompatibilityStatus? st = null;
            fileStatusByPath?.TryGetValue(entry.RelativePath, out st);

            ModPatchPlannedActionKind plannedKind;
            string actionMessage;

            if (!safetyReport.IsSafe || !Directory.Exists(fullTargetDir))
            {
                plannedKind = ModPatchPlannedActionKind.Blocked;
                actionMessage = !safetyReport.IsSafe
                    ? "Blocked by package safety check."
                    : "Blocked because target directory does not exist.";
            }
            else if (conflictingPaths.Contains(entry.RelativePath) && !effectiveOptions.AllowConflictingPackages)
            {
                plannedKind = ModPatchPlannedActionKind.Blocked;
                actionMessage = "Blocked by multi-package conflict on this file.";
            }
            else if (st != null && st.Status == ModFileCompatibilityState.AlreadyApplied && !effectiveOptions.AllowAlreadyApplied)
            {
                plannedKind = ModPatchPlannedActionKind.SkipAlreadyApplied;
                actionMessage = st.Message ?? "Target file already matches patched SHA-256.";
            }
            else if (st != null && st.Status is ModFileCompatibilityState.MissingTarget
                or ModFileCompatibilityState.UnexpectedExistingFileOnAdd
                or ModFileCompatibilityState.InvalidPath)
            {
                plannedKind = ModPatchPlannedActionKind.Blocked;
                actionMessage = st.Message ?? $"Blocked ({st.Status}).";
            }
            else if (st != null && st.Status == ModFileCompatibilityState.OriginalHashMismatch && !effectiveOptions.AllowOriginalHashMismatch)
            {
                plannedKind = ModPatchPlannedActionKind.Blocked;
                actionMessage = st.Message ?? "Blocked by original SHA-256 mismatch.";
            }
            else if (hasBlockingCompatIssue || hasBlockingConflict)
            {
                plannedKind = ModPatchPlannedActionKind.Blocked;
                actionMessage = "Blocked by package-level compatibility or conflict policy.";
            }
            else if (entry.OperationKind == ModPatchOperationKind.StructuredAssetEdit)
            {
                plannedKind = ModPatchPlannedActionKind.ApplyStructuredAssetEdit;
                actionMessage = st?.Status == ModFileCompatibilityState.OriginalHashMismatch
                    ? "Will apply structured asset edit (overriding original hash mismatch)."
                    : "Will apply structured asset edit.";
            }
            else if (entry.Operation == ModPatchFileOperation.Override)
            {
                plannedKind = ModPatchPlannedActionKind.OverrideBinaryFile;
                actionMessage = st?.Status == ModFileCompatibilityState.OriginalHashMismatch
                    ? "Will override target file (overriding original hash mismatch)."
                    : "Will backup and replace target file.";
            }
            else
            {
                plannedKind = ModPatchPlannedActionKind.AddBinaryFile;
                actionMessage = st?.Status == ModFileCompatibilityState.AlreadyApplied
                    ? "Will re-apply already-present added file."
                    : "Will add new file to target directory.";
            }

            plannedActions.Add(new ModPatchPlannedFileAction(
                RelativePath: entry.RelativePath,
                FileOperation: entry.Operation,
                OperationKind: entry.OperationKind,
                PlannedAction: plannedKind,
                ExpectedOriginalSha256: entry.OriginalSha256,
                ActualTargetSha256: st?.ActualSha256,
                PatchedSha256: entry.PatchedSha256,
                Message: actionMessage));
        }

        return new ModPatchSimulationReport(
            PackagePath: fullPackagePath,
            TargetDirectory: fullTargetDir,
            ModId: manifest.Id,
            ModName: manifest.Name,
            ModVersion: manifest.Version,
            CanApply: canApply,
            IsAlreadyApplied: isAlreadyApplied,
            SafetyReport: safetyReport,
            SafetyIssues: safetyIssues,
            CompatibilityIssues: targetCompat.Issues,
            HashMismatches: hashMismatches,
            Conflicts: conflictReport.Conflicts,
            MergeableStructuredOverlaps: conflictReport.MergeableStructuredOverlaps,
            PlannedFileActions: plannedActions.AsReadOnly());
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
    /// Runs pre-extraction safety inspection, compatibility checks, conflict checks, verified SHA-256 backups,
    /// and persists restore-manifest.json before modifying any target file, rolling back automatically on error.
    /// </summary>
    public static ModApplyResult Apply(
        string packagePath,
        string targetGameRoot,
        string backupRootDirectory,
        bool allowOriginalHashMismatch = false)
    {
        return Apply(
            packagePath,
            targetGameRoot,
            backupRootDirectory,
            new ModPatchApplyOptions(
                BackupRootDirectory: backupRootDirectory,
                AllowOriginalHashMismatch: allowOriginalHashMismatch));
    }

    /// <summary>
    /// Non-destructively applies a mod patch package to <paramref name="targetGameRoot"/> with explicit
    /// governance, security, compatibility, and conflict options. Holds a single verified package session
    /// across inspection, simulation, and extraction to prevent multi-pass TOCTOU swaps, and automatically
    /// rolls back all modified or added target files to their original SHA-256 if any error occurs mid-install.
    /// </summary>
    public static ModApplyResult Apply(
        string packagePath,
        string targetGameRoot,
        string backupRootDirectory,
        ModPatchApplyOptions? options)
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

        ModPatchApplyOptions effectiveOptions = (options ?? new ModPatchApplyOptions()) with
        {
            BackupRootDirectory = options?.BackupRootDirectory ?? fullBackupRoot
        };
        ModPatchSafetyLimits safetyLimits = effectiveOptions.SafetyLimits ?? ModPatchSafetyLimits.Default;
        safetyLimits.Validate();

        // 1. Single-pass security inspection + manifest validation + payload SHA-256 verification
        //    holding the same open archive stream through extraction (prevents multi-pass TOCTOU).
        using var session = ModPatchPackage.OpenInspectedPackageSession(
            fullPackagePath,
            safetyLimits,
            verifyManifestPayloadHashes: true);

        if (!session.SafetyReport.IsSafe || session.Manifest == null)
        {
            string safetySummary = string.Join(
                "; ",
                session.SafetyReport.Issues
                    .Where(static i => i.Severity == ModPatchSafetySeverity.Error)
                    .Select(static i => $"{i.Kind}: {i.Message}"));
            throw new InvalidDataException($"Mod patch package failed security/integrity inspection: {safetySummary}");
        }

        ModPatchManifest manifest = session.Manifest;

        // 2. Dry-run compatibility, hash, and multi-package conflict validation using the SAME session
        ModPatchSimulationReport simulation = SimulateApplyFromSession(session, fullPackagePath, fullTargetRoot, effectiveOptions);

        if (simulation.CompatibilityIssues.Any(static i => i.Kind == ModPatchCompatibilityIssueKind.InvalidPath))
        {
            var badPath = simulation.CompatibilityIssues.First(static i => i.Kind == ModPatchCompatibilityIssueKind.InvalidPath);
            throw new InvalidDataException(badPath.Message);
        }

        if (!simulation.CanApply)
        {
            var reasons = new List<string>();
            foreach (var ci in simulation.CompatibilityIssues)
            {
                if (ci.Kind == ModPatchCompatibilityIssueKind.OriginalHashMismatch && effectiveOptions.AllowOriginalHashMismatch)
                {
                    continue;
                }
                if (ci.Kind == ModPatchCompatibilityIssueKind.AlreadyApplied && effectiveOptions.AllowAlreadyApplied)
                {
                    continue;
                }
                reasons.Add($"{ci.Kind} ({ci.RelativePath ?? ci.RelatedPackageId ?? ci.Message})");
            }
            if (!effectiveOptions.AllowConflictingPackages)
            {
                foreach (var conflict in simulation.Conflicts)
                {
                    reasons.Add($"{conflict.Kind} [{string.Join(", ", conflict.PackageIds)}]");
                }
            }
            if (simulation.IsAlreadyApplied && !effectiveOptions.AllowAlreadyApplied && reasons.Count == 0)
            {
                reasons.Add("AlreadyApplied");
            }

            throw new InvalidOperationException(
                $"Mod package '{manifest.Id}' cannot be applied to target directory: {string.Join("; ", reasons)}.");
        }

        // 3. Create isolated backup folder and copy + verify every original file BEFORE mutating targetGameRoot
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
        string journalPath = Path.Combine(backupDir, InstallJournalFileName);
        string walJournalDir = string.IsNullOrWhiteSpace(effectiveOptions.JournalDirectory)
            ? backupDir
            : Path.GetFullPath(effectiveOptions.JournalDirectory);
        var restoreEntries = new List<ModRestoreFileEntry>(manifest.Entries.Count);
        var walFiles = new List<WriteJournalFileRecord>(manifest.Entries.Count);
        var preExistingAddPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ModRestoreManifest restoreManifest;
        WriteJournalRecord? walRecord = null;

        try
        {
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(backupsSubDir);

            // Persist initial WAL record in Preparing state before touching backups or target files.
            var initialWalFiles = new List<WriteJournalFileRecord>(manifest.Entries.Count);
            for (int idx = 0; idx < manifest.Entries.Count; idx++)
            {
                var entry = manifest.Entries[idx];
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
                bool existed = File.Exists(targetFilePath);
                string? preSha = null;
                long preLen = 0;
                if (existed)
                {
                    (preSha, preLen) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                }
                string? plannedBackupPath = entry.Operation == ModPatchFileOperation.Override
                    ? ModPatchPackage.ResolvePathUnderRoot(backupsSubDir, entry.RelativePath)
                    : null;

                initialWalFiles.Add(new WriteJournalFileRecord
                {
                    Index = idx,
                    TargetPath = targetFilePath,
                    StagedTempPath = Path.Combine(Path.GetDirectoryName(targetFilePath)!, $".asmod-apply-{installId}-{idx:D4}.tmp"),
                    BackupPath = plannedBackupPath,
                    ExistedBefore = existed,
                    SourcePreSha256 = preSha,
                    SourcePreLength = preLen,
                    ExpectedNewSha256 = entry.PatchedSha256,
                    ExpectedNewLength = entry.PatchedSize,
                    Applied = false,
                    Label = entry.RelativePath
                });
            }

            walRecord = TransactionalWriteJournal.BeginPreparing(
                walJournalDir,
                backupDir,
                initialWalFiles,
                rootDirectory: fullTargetRoot,
                transactionId: installId,
                utcNow: appliedUtc);

            for (int idx = 0; idx < manifest.Entries.Count; idx++)
            {
                var entry = manifest.Entries[idx];
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
                IReadOnlyList<ModPatchStructuredEditTarget>? effectiveEdits = entry.OperationKind == ModPatchOperationKind.StructuredAssetEdit
                    ? entry.GetEffectiveStructuredEdits()
                    : null;

                if (entry.Operation == ModPatchFileOperation.Override)
                {
                    if (!File.Exists(targetFilePath))
                    {
                        throw new FileNotFoundException($"Target file disappeared before backup: '{targetFilePath}'.", targetFilePath);
                    }

                    // Record and verify the exact on-disk pre-mod bytes (important when AllowOriginalHashMismatch or AllowAlreadyApplied is true)
                    var (preModSha, preModSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                    bool matchesOrig = string.Equals(preModSha, entry.OriginalSha256, StringComparison.Ordinal)
                        && preModSize == entry.OriginalSize;
                    bool matchesPatched = string.Equals(preModSha, entry.PatchedSha256, StringComparison.Ordinal)
                        && preModSize == entry.PatchedSize;

                    if (!matchesOrig
                        && !effectiveOptions.AllowOriginalHashMismatch
                        && !(effectiveOptions.AllowAlreadyApplied && matchesPatched))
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
                        PatchedSize: entry.PatchedSize,
                        OperationKind: entry.OperationKind,
                        StructuredEdits: effectiveEdits));

                    walFiles.Add(initialWalFiles[idx] with
                    {
                        BackupPath = backupFilePath,
                        SourcePreSha256 = preModSha,
                        SourcePreLength = preModSize
                    });
                }
                else
                {
                    if (File.Exists(targetFilePath))
                    {
                        var (liveSha, liveSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                        if (effectiveOptions.AllowAlreadyApplied
                            && string.Equals(liveSha, entry.PatchedSha256, StringComparison.Ordinal)
                            && liveSize == entry.PatchedSize)
                        {
                            preExistingAddPaths.Add(entry.RelativePath);
                        }
                        else
                        {
                            throw new IOException($"Target file unexpectedly appeared before apply: '{targetFilePath}'.");
                        }
                    }

                    restoreEntries.Add(new ModRestoreFileEntry(
                        RelativePath: entry.RelativePath,
                        Operation: ModPatchFileOperation.Add,
                        BackupRelativePath: null,
                        OriginalSha256: null,
                        OriginalSize: null,
                        PatchedSha256: entry.PatchedSha256,
                        PatchedSize: entry.PatchedSize,
                        OperationKind: entry.OperationKind,
                        StructuredEdits: effectiveEdits));

                    walFiles.Add(initialWalFiles[idx]);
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
                Entries: restoreEntries.AsReadOnly(),
                TargetCompatibility: manifest.TargetCompatibility);

            // Persist restore-manifest.json and advance WAL Preparing -> Staged -> Applying before mutating targetGameRoot.
            byte[] restoreManifestBytes = ModPatchPackage.Utf8NoBom.GetBytes(
                JsonSerializer.Serialize(restoreManifest, ModPatchPackage.JsonOptions));
            ModPatchPackage.WriteNewFileAtomic(restoreManifestPath, restoreManifestBytes);

            walRecord = TransactionalWriteJournal.Transition(
                walRecord,
                WriteJournalState.Staged,
                updatedFiles: walFiles,
                note: "Verified pre-mod backups and restore-manifest persisted.");

            // Fail-closed source pre-hash verification prior to entering Applying state.
            var preApplyMismatches = TransactionalWriteJournal.VerifySourcePreHashes(walRecord);
            if (preApplyMismatches.Count > 0)
            {
                string mismatchSummary = string.Join("; ", preApplyMismatches.Select(static m => $"{m.TargetPath}: {m.Reason}"));
                throw new IOException($"Concurrent modification detected before applying mod '{manifest.Id}': {mismatchSummary}");
            }

            walRecord = TransactionalWriteJournal.Transition(
                walRecord,
                WriteJournalState.Applying,
                note: "Applying verified package payloads.");

            byte[] journalBytes = ModPatchPackage.Utf8NoBom.GetBytes(
                JsonSerializer.Serialize(
                    new { installId, modId = manifest.Id, state = "Applying", startedUtc = appliedUtc },
                    ModPatchPackage.JsonOptions));
            ModPatchPackage.WriteNewFileAtomic(journalPath, journalBytes);
        }
        catch
        {
            if (walRecord != null && !string.Equals(walJournalDir, backupDir, SafePathValidator.PathComparison))
            {
                try
                {
                    TransactionalWriteJournal.Transition(walRecord, WriteJournalState.RolledBack, failureReason: "Failed during preparation/backup.");
                }
                catch (Exception transEx)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(
                        transEx,
                        AssetOperationStage.Write,
                        filePath: walRecord.JournalFilePath,
                        isRecoveryOperation: true);
                    Logger.Error(
                        $"[{classified.Code}] Failed to transition mod patch journal to RolledBack during preparation cleanup for '{manifest.Id}' ({walRecord.JournalFilePath}): {DiagnosticExceptionClassifier.FormatCompactSummary(transEx)}",
                        transEx);
                }
            }
            TryDeleteDirectory(backupDir);
            throw;
        }

        // 4. Apply entries into targetGameRoot with atomic temp-file writes, mandatory independent reopen verification, and full automatic rollback on failure.
        var appliedEntries = new List<(ModRestoreFileEntry Entry, bool ExistedBeforeApply)>(restoreEntries.Count);
        var createdDirectories = new List<string>();
        bool independentReopenVerified = false;

        try
        {
            for (int entryIdx = 0; entryIdx < restoreEntries.Count; entryIdx++)
            {
                var restoreEntry = restoreEntries[entryIdx];
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, restoreEntry.RelativePath);
                string targetParentDir = Path.GetDirectoryName(targetFilePath)!;

                EnsureDirectoriesAndTrackCreated(fullTargetRoot, targetParentDir, createdDirectories);

                bool isPreExistingAlreadyAppliedAdd = restoreEntry.Operation == ModPatchFileOperation.Add
                    && preExistingAddPaths.Contains(restoreEntry.RelativePath);

                string tempTargetFile = walFiles[entryIdx].StagedTempPath;
                try
                {
                    session.ExtractEntryToNewFile(
                        restoreEntry.RelativePath,
                        tempTargetFile,
                        safetyLimits.MaxSingleEntryUncompressedBytes);

                    var (stagedSha, stagedSize) = ModPatchPackage.ComputeFileSha256AndSize(tempTargetFile);
                    if (!string.Equals(stagedSha, restoreEntry.PatchedSha256, StringComparison.Ordinal)
                        || stagedSize != restoreEntry.PatchedSize)
                    {
                        throw new InvalidDataException($"Staged payload verification failed for '{restoreEntry.RelativePath}'.");
                    }

                    // Re-verify pre-mod target state immediately before replacement (guards against concurrent edits)
                    if (restoreEntry.Operation == ModPatchFileOperation.Override)
                    {
                        if (!File.Exists(targetFilePath))
                        {
                            throw new FileNotFoundException($"Target file disappeared before replacement: '{targetFilePath}'.", targetFilePath);
                        }
                        var (liveSha, liveSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                        if (!string.Equals(liveSha, restoreEntry.OriginalSha256, StringComparison.Ordinal)
                            || liveSize != restoreEntry.OriginalSize)
                        {
                            throw new IOException($"Concurrent modification detected on '{restoreEntry.RelativePath}' immediately prior to replacement.");
                        }
                    }
                    else if (isPreExistingAlreadyAppliedAdd)
                    {
                        if (File.Exists(targetFilePath))
                        {
                            var (liveSha, liveSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                            if (!string.Equals(liveSha, restoreEntry.PatchedSha256, StringComparison.Ordinal)
                                || liveSize != restoreEntry.PatchedSize)
                            {
                                throw new IOException($"Concurrent modification detected on already-applied add target '{restoreEntry.RelativePath}'.");
                            }
                        }
                    }
                    else if (File.Exists(targetFilePath))
                    {
                        throw new IOException($"Concurrent file creation detected at '{restoreEntry.RelativePath}' immediately prior to add.");
                    }

                    OnBeforeWriteTargetForTesting?.Invoke(restoreEntry.RelativePath);

                    if (restoreEntry.Operation == ModPatchFileOperation.Override)
                    {
                        appliedEntries.Add((restoreEntry, ExistedBeforeApply: true));
                        File.Move(tempTargetFile, targetFilePath, overwrite: true);
                    }
                    else if (isPreExistingAlreadyAppliedAdd)
                    {
                        File.Move(tempTargetFile, targetFilePath, overwrite: true);
                        appliedEntries.Add((restoreEntry, ExistedBeforeApply: true));
                    }
                    else
                    {
                        File.Move(tempTargetFile, targetFilePath, overwrite: false);
                        appliedEntries.Add((restoreEntry, ExistedBeforeApply: false));
                    }

                    var (writtenSha, writtenSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
                    if (!string.Equals(writtenSha, restoreEntry.PatchedSha256, StringComparison.Ordinal)
                        || writtenSize != restoreEntry.PatchedSize)
                    {
                        throw new IOException($"Post-write SHA-256 verification failed for '{restoreEntry.RelativePath}'.");
                    }

                    walFiles[entryIdx] = walFiles[entryIdx] with { Applied = true };
                    OnAfterWriteTargetForTesting?.Invoke(restoreEntry.RelativePath);
                }
                finally
                {
                    if (File.Exists(tempTargetFile))
                    {
                        try { File.Delete(tempTargetFile); } catch { }
                    }
                }
            }

            // 5. Transition WAL Applying -> Verifying and run mandatory independent reopen validation BEFORE marking committed.
            walRecord = TransactionalWriteJournal.Transition(
                walRecord,
                WriteJournalState.Verifying,
                updatedFiles: walFiles,
                createdDirectories: createdDirectories,
                note: "Running independent reopen validation across written targets.");

            var reopenTargets = new List<IndependentReopenTarget>(restoreEntries.Count);
            for (int entryIdx = 0; entryIdx < restoreEntries.Count; entryIdx++)
            {
                var restoreEntry = restoreEntries[entryIdx];
                var manifestEntry = manifest.Entries[entryIdx];
                string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, restoreEntry.RelativePath);
                string? backupFilePath = restoreEntry.BackupRelativePath != null
                    ? ModPatchPackage.ResolvePathUnderRoot(backupDir, restoreEntry.BackupRelativePath)
                    : null;

                reopenTargets.Add(new IndependentReopenTarget(
                    TargetPath: targetFilePath,
                    ExpectedSha256: restoreEntry.PatchedSha256,
                    ExpectedLength: restoreEntry.PatchedSize,
                    BackupPath: backupFilePath,
                    IsCatalogUpdate: manifestEntry.IsCatalogUpdate,
                    RequireContainerReopen: effectiveOptions.RequireStrictContainerReopenValidation
                        || manifestEntry.OperationKind == ModPatchOperationKind.StructuredAssetEdit
                        || manifestEntry.IsCatalogUpdate));
            }

            IndependentReopenValidationResult reopenValidation = TransactionalWriteJournal
                .VerifyWrittenTargetsIndependentlyAsync(
                    reopenTargets,
                    strictContainerTypeCheck: effectiveOptions.RequireStrictContainerReopenValidation,
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            if (!reopenValidation.Passed)
            {
                throw new InvalidDataException(
                    $"Independent post-apply reopen validation failed for mod '{manifest.Id}': {reopenValidation.FailureSummary}");
            }

            VerifyStructuredEditTargetsAfterApply(manifest, fullTargetRoot);
            effectiveOptions.PostApplyVerifier?.Invoke(restoreManifest, fullTargetRoot);
            independentReopenVerified = true;

            walRecord = TransactionalWriteJournal.Transition(
                walRecord,
                WriteJournalState.Committed,
                updatedFiles: walFiles,
                createdDirectories: createdDirectories,
                note: "Independent reopen validation passed; install committed.");
        }
        catch (Exception applyEx)
        {
            var rollbackErrors = RollbackAppliedChanges(fullTargetRoot, backupDir, appliedEntries, createdDirectories);
            if (rollbackErrors.Count == 0)
            {
                if (walRecord != null && !string.Equals(walJournalDir, backupDir, SafePathValidator.PathComparison))
                {
                    try
                    {
                        TransactionalWriteJournal.Transition(
                            walRecord,
                            WriteJournalState.RolledBack,
                            failureReason: applyEx.Message,
                            note: "Rolled back all applied files to pre-mod SHA-256.");
                    }
                    catch (Exception transEx)
                    {
                        var classified = DiagnosticExceptionClassifier.Classify(
                            transEx,
                            AssetOperationStage.Write,
                            filePath: walRecord.JournalFilePath,
                            isRecoveryOperation: true);
                        Logger.Error(
                            $"[{classified.Code}] Failed to transition mod patch journal to RolledBack for '{manifest.Id}' ({walRecord.JournalFilePath}): {DiagnosticExceptionClassifier.FormatCompactSummary(transEx)}",
                            transEx);
                    }
                }
                TryDeleteDirectory(backupDir);
                throw;
            }

            Exception? recoveryTransitionError = null;
            if (walRecord != null)
            {
                try
                {
                    TransactionalWriteJournal.Transition(
                        walRecord,
                        WriteJournalState.RecoveryRequired,
                        failureReason: applyEx.Message,
                        manualRecoveryInstructions: rollbackErrors.Select(static e => e.Message).ToArray(),
                        note: "Rollback encountered errors; backup preserved.");
                }
                catch (Exception transEx)
                {
                    recoveryTransitionError = transEx;
                    var classified = DiagnosticExceptionClassifier.Classify(
                        transEx,
                        AssetOperationStage.Write,
                        filePath: walRecord.JournalFilePath,
                        isRecoveryOperation: true);
                    Logger.Error(
                        $"[{classified.Code}] Failed to transition mod patch journal to RecoveryRequired for '{manifest.Id}' ({walRecord.JournalFilePath}): {DiagnosticExceptionClassifier.FormatCompactSummary(transEx)}",
                        transEx);
                }
            }

            var allErrors = new List<Exception>(rollbackErrors.Count + (recoveryTransitionError != null ? 2 : 1)) { applyEx };
            allErrors.AddRange(rollbackErrors);
            if (recoveryTransitionError != null)
            {
                allErrors.Add(recoveryTransitionError);
            }
            throw new AggregateException(
                $"Mod apply failed and rollback encountered errors. Backup preserved at '{backupDir}'.",
                allErrors);
        }

        // Post-commit cleanup outside rollback try/catch so journal deletion errors never roll back a committed install
        if (File.Exists(journalPath))
        {
            try
            {
                File.Delete(journalPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: journalPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to remove committed mod patch journal '{journalPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        return new ModApplyResult(
            RestoreManifestPath: restoreManifestPath,
            BackupDirectory: backupDir,
            Manifest: restoreManifest)
        {
            JournalPath = walRecord?.JournalFilePath,
            IndependentReopenVerified = independentReopenVerified
        };
    }

    /// <summary>
    /// Evaluates a multi-package mod batch with zero disk writes: safety-inspects every package,
    /// resolves package dependency version bounds and topological install order, detects cycles and
    /// fine-grained conflicts, and reports whether the batch can be safely applied.
    /// </summary>
    public static ModBatchInstallPlan PlanBatchApply(
        IReadOnlyList<string> packagePaths,
        string targetGameRoot,
        ModPatchApplyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(packagePaths);
        if (packagePaths.Count == 0)
        {
            throw new ArgumentException("At least one mod package path is required.", nameof(packagePaths));
        }
        if (string.IsNullOrWhiteSpace(targetGameRoot))
        {
            throw new ArgumentException("Target game root directory is required.", nameof(targetGameRoot));
        }

        string fullTargetRoot = Path.GetFullPath(targetGameRoot);
        ModPatchApplyOptions effectiveOptions = options ?? new ModPatchApplyOptions();
        ModPatchSafetyLimits safetyLimits = effectiveOptions.SafetyLimits ?? ModPatchSafetyLimits.Default;
        safetyLimits.Validate();

        var blockingReasons = new List<string>();
        var safetyReports = new List<ModPatchSafetyReport>(packagePaths.Count);
        var manifests = new List<ModPatchManifest>(packagePaths.Count);
        var pathByPackageId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(fullTargetRoot))
        {
            blockingReasons.Add($"Target game root directory not found: '{fullTargetRoot}'.");
        }

        foreach (string rawPath in packagePaths)
        {
            string fullPkgPath = Path.GetFullPath(rawPath);
            using var session = ModPatchPackage.OpenInspectedPackageSession(fullPkgPath, safetyLimits, verifyManifestPayloadHashes: true);
            safetyReports.Add(session.SafetyReport);
            if (!session.SafetyReport.IsSafe || session.Manifest == null)
            {
                string summary = string.Join("; ", session.SafetyReport.Issues.Where(static i => i.Severity == ModPatchSafetySeverity.Error).Select(static i => i.Message));
                blockingReasons.Add($"Package '{Path.GetFileName(fullPkgPath)}' failed safety inspection: {summary}");
                continue;
            }

            manifests.Add(session.Manifest);
            pathByPackageId.TryAdd(session.Manifest.Id, fullPkgPath);
        }

        var (_, installedIds, installedVersions) = GatherInstalledPackagesContext(
            fullTargetRoot,
            candidateModId: string.Empty,
            effectiveOptions);

        ModPatchDependencyResolutionResult resolution = ModPatchConflictAnalyzer.ResolveInstallOrder(
            manifests,
            installedIds,
            installedVersions);

        if (!resolution.IsResolved)
        {
            foreach (var issue in resolution.Issues)
            {
                blockingReasons.Add($"{issue.Kind}: {issue.Message}");
            }
        }

        var orderedPaths = new List<string>(resolution.OrderedPackages.Count);
        foreach (var orderedManifest in resolution.OrderedPackages)
        {
            if (pathByPackageId.TryGetValue(orderedManifest.Id, out string? pkgPath))
            {
                orderedPaths.Add(pkgPath);
            }
        }

        return new ModBatchInstallPlan(
            CanApply: blockingReasons.Count == 0 && resolution.IsResolved,
            OrderedPackagePaths: orderedPaths.AsReadOnly(),
            OrderedPackageIds: resolution.OrderedPackageIds,
            DependencyResolution: resolution,
            SafetyReports: safetyReports.AsReadOnly(),
            BlockingReasons: blockingReasons.AsReadOnly());
    }

    /// <summary>
    /// Applies a multi-package mod batch in topological dependency order with mandatory independent
    /// reopen verification. Automatically rolls back ALL previously installed packages in strict
    /// reverse order if any package fails at any stage.
    /// </summary>
    public static ModBatchApplyResult ApplyBatch(
        IReadOnlyList<string> packagePaths,
        string targetGameRoot,
        string backupRootDirectory,
        ModPatchApplyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(packagePaths);
        if (packagePaths.Count == 0)
        {
            throw new ArgumentException("At least one mod package path is required.", nameof(packagePaths));
        }
        if (string.IsNullOrWhiteSpace(targetGameRoot))
        {
            throw new ArgumentException("Target game root directory is required.", nameof(targetGameRoot));
        }
        if (string.IsNullOrWhiteSpace(backupRootDirectory))
        {
            throw new ArgumentException("Backup root directory is required.", nameof(backupRootDirectory));
        }

        string fullTargetRoot = Path.GetFullPath(targetGameRoot);
        string fullBackupRoot = Path.GetFullPath(backupRootDirectory);

        ModPatchApplyOptions effectiveOptions = (options ?? new ModPatchApplyOptions()) with
        {
            BackupRootDirectory = options?.BackupRootDirectory ?? fullBackupRoot,
            RequireStrictContainerReopenValidation = true
        };

        ModBatchInstallPlan plan = PlanBatchApply(packagePaths, fullTargetRoot, effectiveOptions);
        if (!plan.CanApply)
        {
            throw new InvalidOperationException(
                $"Mod batch cannot be applied: {string.Join("; ", plan.BlockingReasons)}");
        }

        var applied = new List<ModApplyResult>(plan.OrderedPackagePaths.Count);
        var installedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (effectiveOptions.InstalledPackageIds != null)
        {
            foreach (var id in effectiveOptions.InstalledPackageIds)
            {
                if (!string.IsNullOrWhiteSpace(id)) installedIds.Add(id.Trim());
            }
        }
        if (effectiveOptions.InstalledPackageVersions != null)
        {
            foreach (var kvp in effectiveOptions.InstalledPackageVersions)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key))
                {
                    installedIds.Add(kvp.Key.Trim());
                    installedVersions[kvp.Key.Trim()] = kvp.Value;
                }
            }
        }

        try
        {
            for (int i = 0; i < plan.OrderedPackagePaths.Count; i++)
            {
                string pkgPath = plan.OrderedPackagePaths[i];
                var stepOptions = effectiveOptions with
                {
                    InstalledPackageIds = installedIds.ToArray(),
                    InstalledPackageVersions = new Dictionary<string, string>(installedVersions, StringComparer.OrdinalIgnoreCase)
                };

                ModApplyResult stepResult = Apply(pkgPath, fullTargetRoot, fullBackupRoot, stepOptions);
                applied.Add(stepResult);
                installedIds.Add(stepResult.Manifest.ModId);
                installedVersions[stepResult.Manifest.ModId] = stepResult.Manifest.ModVersion;
            }

            return new ModBatchApplyResult(
                AppliedPackages: applied.AsReadOnly(),
                OrderedPackageIds: plan.OrderedPackageIds,
                DependencyResolution: plan.DependencyResolution);
        }
        catch (Exception batchEx)
        {
            var rollbackErrors = new List<Exception>();
            for (int i = applied.Count - 1; i >= 0; i--)
            {
                try
                {
                    Restore(
                        applied[i].RestoreManifestPath,
                        fullTargetRoot,
                        new ModPatchRestoreOptions(DeleteBackupAfterRestore: true, AllowExternalModifications: true));
                }
                catch (Exception rbEx)
                {
                    rollbackErrors.Add(rbEx);
                }
            }

            if (rollbackErrors.Count == 0)
            {
                throw;
            }

            var allErrors = new List<Exception>(rollbackErrors.Count + 1) { batchEx };
            allErrors.AddRange(rollbackErrors);
            throw new AggregateException(
                "Mod batch apply failed and reverse-order rollback encountered errors.",
                allErrors);
        }
    }

    /// <summary>
    /// Uninstalls a sequence of applied mod packages in reverse order, verifying byte-identical restoration.
    /// </summary>
    public static ModBatchRestoreResult UninstallBatch(
        IReadOnlyList<string> restoreManifestPaths,
        string targetGameRoot,
        ModPatchRestoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(restoreManifestPaths);
        if (restoreManifestPaths.Count == 0)
        {
            throw new ArgumentException("At least one restore manifest path is required.", nameof(restoreManifestPaths));
        }

        var results = new List<ModRestoreResult>(restoreManifestPaths.Count);
        int totalRestored = 0;
        int totalRemoved = 0;

        for (int i = restoreManifestPaths.Count - 1; i >= 0; i--)
        {
            ModRestoreResult res = Uninstall(restoreManifestPaths[i], targetGameRoot, options);
            results.Add(res);
            totalRestored += res.RestoredFileCount;
            totalRemoved += res.RemovedAddedFileCount;
        }

        return new ModBatchRestoreResult(
            RestoredPackages: results.AsReadOnly(),
            TotalRestoredFileCount: totalRestored,
            TotalRemovedAddedFileCount: totalRemoved);
    }

    private static void VerifyStructuredEditTargetsAfterApply(ModPatchManifest manifest, string fullTargetRoot)
    {
        foreach (var entry in manifest.Entries)
        {
            if (entry.OperationKind != ModPatchOperationKind.StructuredAssetEdit)
            {
                continue;
            }

            var edits = entry.GetEffectiveStructuredEdits();
            if (edits.Count == 0)
            {
                continue;
            }

            string targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
            using var manager = new AssetsManager
            {
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                LazyLoading = false,
                ReportInputFailures = false,
                DecompressionCache = null,
                InstanceLogger = new DummyLogger()
            };
            manager.LoadFiles(targetFilePath);
            if (manager.assetsFileList.Count == 0)
            {
                throw new InvalidDataException(
                    $"Structured edit target '{entry.RelativePath}' produced zero SerializedFiles during independent reopen.");
            }

            foreach (var edit in edits)
            {
                SerializedFile? sf = string.IsNullOrWhiteSpace(edit.TargetSerializedFileName)
                    ? (manager.assetsFileList.Count == 1 ? manager.assetsFileList[0] : manager.assetsFileList.FirstOrDefault(f => f.ObjectInfoDic.ContainsKey(edit.TargetPathId)))
                    : manager.assetsFileList.FirstOrDefault(f =>
                        string.Equals(f.fileName, edit.TargetSerializedFileName, StringComparison.OrdinalIgnoreCase));

                if (sf == null)
                {
                    throw new InvalidDataException(
                        $"Structured edit target SerializedFile '{edit.TargetSerializedFileName ?? "<default>"}' was not found in '{entry.RelativePath}' upon reopen.");
                }

                if (!sf.ObjectInfoDic.TryGetValue(edit.TargetPathId, out var objInfo))
                {
                    throw new InvalidDataException(
                        $"Structured edit target PathID {edit.TargetPathId} was not found in '{sf.fileName}' upon reopen.");
                }

                if (edit.TargetClassId.HasValue && objInfo.classID != edit.TargetClassId.Value)
                {
                    throw new InvalidDataException(
                        $"Structured edit target PathID {edit.TargetPathId} class mismatch upon reopen (expected {edit.TargetClassId.Value}, found {objInfo.classID}).");
                }
            }
        }
    }

    /// <summary>
    /// Performs a read-only pre-flight inspection of backup integrity and live target file SHA-256 state
    /// prior to uninstalling or restoring an applied mod package.
    /// </summary>
    public static ModRestorePreflightReport InspectRestoreState(
        string restoreManifestPath,
        string targetGameRoot)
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
        var backupErrors = new List<string>();
        var externalMods = new List<ModRestoreExternalModification>();

        foreach (var entry in restoreManifest.Entries)
        {
            string targetFilePath;
            try
            {
                targetFilePath = ModPatchPackage.ResolvePathUnderRoot(fullTargetRoot, entry.RelativePath);
            }
            catch (InvalidDataException ex)
            {
                backupErrors.Add(ex.Message);
                continue;
            }

            if (entry.Operation == ModPatchFileOperation.Override)
            {
                try
                {
                    string backupFilePath = ModPatchPackage.ResolvePathUnderRoot(backupDir, entry.BackupRelativePath!);
                    if (!File.Exists(backupFilePath))
                    {
                        backupErrors.Add($"Backup file missing for '{entry.RelativePath}': '{backupFilePath}'.");
                    }
                    else
                    {
                        var (backupSha, backupSize) = ModPatchPackage.ComputeFileSha256AndSize(backupFilePath);
                        if (!string.Equals(backupSha, entry.OriginalSha256, StringComparison.Ordinal)
                            || backupSize != entry.OriginalSize)
                        {
                            backupErrors.Add(
                                $"Backup SHA-256 mismatch for '{entry.RelativePath}': expected {entry.OriginalSha256} ({entry.OriginalSize} bytes), found {backupSha} ({backupSize} bytes).");
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    backupErrors.Add(ex.Message);
                }

                CheckTargetExternalModification(entry, targetFilePath, externalMods);
            }
            else
            {
                CheckTargetExternalModification(entry, targetFilePath, externalMods);
            }
        }

        return new ModRestorePreflightReport(
            RestoreManifestPath: fullManifestPath,
            ModId: restoreManifest.ModId,
            ModVersion: restoreManifest.ModVersion,
            BackupIntegrityValid: backupErrors.Count == 0,
            CanRestoreWithoutForcing: backupErrors.Count == 0 && externalMods.Count == 0,
            BackupErrors: backupErrors.AsReadOnly(),
            ExternalModifications: externalMods.AsReadOnly());
    }

    /// <summary>
    /// Safely uninstalls an applied mod patch package using its restore manifest. By default,
    /// verifies live target SHA-256 hashes before mutating anything and immediately prior to each
    /// replacement/deletion, refusing to clobber files that were externally modified unless
    /// <see cref="ModPatchRestoreOptions.AllowExternalModifications"/> is set.
    /// </summary>
    public static ModRestoreResult Uninstall(
        string restoreManifestPath,
        string targetGameRoot,
        ModPatchRestoreOptions? options = null)
    {
        return RestoreCore(
            restoreManifestPath,
            targetGameRoot,
            options ?? new ModPatchRestoreOptions(DeleteBackupAfterRestore: false, AllowExternalModifications: false));
    }

    /// <summary>
    /// Verifies backup SHA-256 integrity first, then restores all overridden original files, removes all
    /// added files, and prunes empty directories created solely by added files (never deleting <paramref name="targetGameRoot"/>).
    /// Reports any externally modified target files in <see cref="ModRestoreResult.ExternalModificationsDetected"/>.
    /// </summary>
    public static ModRestoreResult Restore(
        string restoreManifestPath,
        string targetGameRoot,
        bool deleteBackupAfterRestore = false)
    {
        return RestoreCore(
            restoreManifestPath,
            targetGameRoot,
            new ModPatchRestoreOptions(
                DeleteBackupAfterRestore: deleteBackupAfterRestore,
                AllowExternalModifications: true));
    }

    /// <summary>
    /// Restores an applied mod patch package with explicit external-modification protection and
    /// transactional rollback on mid-restore failure.
    /// </summary>
    public static ModRestoreResult Restore(
        string restoreManifestPath,
        string targetGameRoot,
        ModPatchRestoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RestoreCore(restoreManifestPath, targetGameRoot, options);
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

    private static ModRestoreResult RestoreCore(
        string restoreManifestPath,
        string targetGameRoot,
        ModPatchRestoreOptions options)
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

        // Pre-flight verification: verify every backup file's SHA-256, target path safety, and live target SHA-256 BEFORE touching targetGameRoot
        var overridePlan = new List<(ModRestoreFileEntry Entry, string BackupFilePath, string TargetFilePath)>();
        var addPlan = new List<(ModRestoreFileEntry Entry, string TargetFilePath)>();
        var externalModifications = new List<ModRestoreExternalModification>();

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
                    throw new InvalidDataException(
                        $"Backup SHA-256 verification failed for '{entry.RelativePath}': expected {entry.OriginalSha256} ({entry.OriginalSize} bytes), found {backupSha} ({backupSize} bytes).");
                }

                CheckTargetExternalModification(entry, targetFilePath, externalModifications);
                overridePlan.Add((entry, backupFilePath, targetFilePath));
            }
            else
            {
                CheckTargetExternalModification(entry, targetFilePath, externalModifications);
                addPlan.Add((entry, targetFilePath));
            }
        }

        if (externalModifications.Count > 0 && !options.AllowExternalModifications)
        {
            string summary = string.Join("; ", externalModifications.Select(static m => $"{m.RelativePath}: {m.Message}"));
            throw new InvalidOperationException(
                $"Refusing to uninstall/restore '{restoreManifest.ModId}' because target files were modified externally: {summary}");
        }

        // Snapshot pre-restore live target state into a temporary staging directory so mid-restore failures roll back cleanly
        string rollbackStagingDir = Path.Combine(backupDir, $".asmod-restore-rollback-{Path.GetRandomFileName()}");
        var preRestoreSnapshots = new Dictionary<string, (bool Existed, string? SnapshotPath)>(StringComparer.OrdinalIgnoreCase);
        var touchedOverrides = new List<(string RelativePath, string TargetFilePath)>();
        var removedAddedFiles = new List<(string RelativePath, string TargetFilePath)>();
        int restoredCount = 0;
        int removedAddedCount = 0;

        try
        {
            Directory.CreateDirectory(rollbackStagingDir);
            foreach (var (entry, _, targetFilePath) in overridePlan)
            {
                if (File.Exists(targetFilePath))
                {
                    string snapPath = ModPatchPackage.ResolvePathUnderRoot(rollbackStagingDir, entry.RelativePath);
                    ModPatchPackage.CopyFileToNewPathFlushed(targetFilePath, snapPath);
                    preRestoreSnapshots[entry.RelativePath] = (true, snapPath);
                }
                else
                {
                    preRestoreSnapshots[entry.RelativePath] = (false, null);
                }
            }

            foreach (var (entry, targetFilePath) in addPlan)
            {
                if (File.Exists(targetFilePath))
                {
                    string snapPath = ModPatchPackage.ResolvePathUnderRoot(rollbackStagingDir, entry.RelativePath);
                    ModPatchPackage.CopyFileToNewPathFlushed(targetFilePath, snapPath);
                    preRestoreSnapshots[entry.RelativePath] = (true, snapPath);
                }
                else
                {
                    preRestoreSnapshots[entry.RelativePath] = (false, null);
                }
            }

            foreach (var (entry, backupFilePath, targetFilePath) in overridePlan)
            {
                string targetParentDir = Path.GetDirectoryName(targetFilePath)!;
                Directory.CreateDirectory(targetParentDir);

                string tempRestoreFile = Path.Combine(targetParentDir, $".asmod-restore-{Path.GetRandomFileName()}");
                try
                {
                    ModPatchPackage.CopyFileToNewPathFlushed(backupFilePath, tempRestoreFile);
                    OnBeforeRestoreTargetForTesting?.Invoke(entry.RelativePath);

                    // Re-verify live target hash immediately before overwrite when protecting external modifications
                    if (!options.AllowExternalModifications)
                    {
                        var liveExternal = new List<ModRestoreExternalModification>();
                        CheckTargetExternalModification(entry, targetFilePath, liveExternal);
                        if (liveExternal.Count > 0)
                        {
                            throw new InvalidOperationException(
                                $"Concurrent external modification detected on '{entry.RelativePath}' immediately prior to restore: {liveExternal[0].Message}");
                        }
                    }

                    touchedOverrides.Add((entry.RelativePath, targetFilePath));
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

            var candidatePruneDirs = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var (entry, targetFilePath) in addPlan)
            {
                if (File.Exists(targetFilePath))
                {
                    OnBeforeRestoreTargetForTesting?.Invoke(entry.RelativePath);

                    // Re-verify live added file hash immediately before delete when protecting external modifications
                    if (!options.AllowExternalModifications)
                    {
                        var liveExternal = new List<ModRestoreExternalModification>();
                        CheckTargetExternalModification(entry, targetFilePath, liveExternal);
                        if (liveExternal.Count > 0)
                        {
                            throw new InvalidOperationException(
                                $"Concurrent external modification detected on added file '{entry.RelativePath}' immediately prior to deletion: {liveExternal[0].Message}");
                        }
                    }

                    File.Delete(targetFilePath);
                    removedAddedFiles.Add((entry.RelativePath, targetFilePath));
                    removedAddedCount++;
                }

                CollectAncestorDirectoriesStrictlyUnderRoot(fullTargetRoot, Path.GetDirectoryName(targetFilePath), candidatePruneDirs);
            }

            PruneEmptyDirectoriesStrictlyUnderRoot(fullTargetRoot, candidatePruneDirs);
        }
        catch (Exception restoreEx)
        {
            var rollbackErrors = RollbackFailedRestore(preRestoreSnapshots, touchedOverrides, removedAddedFiles);
            TryDeleteDirectory(rollbackStagingDir);

            if (rollbackErrors.Count == 0)
            {
                throw;
            }

            var allErrors = new List<Exception>(rollbackErrors.Count + 1) { restoreEx };
            allErrors.AddRange(rollbackErrors);
            throw new AggregateException(
                $"Mod restore/uninstall failed and rollback encountered errors. Original backup remains intact at '{backupDir}'.",
                allErrors);
        }

        // Post-restore cleanup runs strictly OUTSIDE the rollback try/catch so a backup cleanup
        // error can NEVER invoke RollbackFailedRestore or disturb verified restored target files.
        TryDeleteDirectory(rollbackStagingDir);

        if (options.DeleteBackupAfterRestore)
        {
            OnBeforeDeleteBackupAfterRestoreForTesting?.Invoke(backupDir);
            Directory.Delete(backupDir, recursive: true);
        }

        return new ModRestoreResult(
            RestoredFileCount: restoredCount,
            RemovedAddedFileCount: removedAddedCount,
            RestoreManifestPath: fullManifestPath,
            ExternalModificationsDetected: externalModifications.AsReadOnly());
    }

    private static List<Exception> RollbackFailedRestore(
        Dictionary<string, (bool Existed, string? SnapshotPath)> preRestoreSnapshots,
        List<(string RelativePath, string TargetFilePath)> touchedOverrides,
        List<(string RelativePath, string TargetFilePath)> removedAddedFiles)
    {
        var errors = new List<Exception>();

        for (int i = removedAddedFiles.Count - 1; i >= 0; i--)
        {
            var (rel, targetPath) = removedAddedFiles[i];
            try
            {
                if (preRestoreSnapshots.TryGetValue(rel, out var snap) && snap.Existed && snap.SnapshotPath != null && File.Exists(snap.SnapshotPath))
                {
                    string parentDir = Path.GetDirectoryName(targetPath)!;
                    Directory.CreateDirectory(parentDir);
                    string tempFile = Path.Combine(parentDir, $".asmod-reroll-{Path.GetRandomFileName()}");
                    try
                    {
                        ModPatchPackage.CopyFileToNewPathFlushed(snap.SnapshotPath, tempFile);
                        File.Move(tempFile, targetPath, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(tempFile))
                        {
                            try { File.Delete(tempFile); } catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        for (int i = touchedOverrides.Count - 1; i >= 0; i--)
        {
            var (rel, targetPath) = touchedOverrides[i];
            try
            {
                if (preRestoreSnapshots.TryGetValue(rel, out var snap))
                {
                    if (snap.Existed && snap.SnapshotPath != null && File.Exists(snap.SnapshotPath))
                    {
                        string parentDir = Path.GetDirectoryName(targetPath)!;
                        Directory.CreateDirectory(parentDir);
                        string tempFile = Path.Combine(parentDir, $".asmod-reroll-{Path.GetRandomFileName()}");
                        try
                        {
                            ModPatchPackage.CopyFileToNewPathFlushed(snap.SnapshotPath, tempFile);
                            File.Move(tempFile, targetPath, overwrite: true);
                        }
                        finally
                        {
                            if (File.Exists(tempFile))
                            {
                                try { File.Delete(tempFile); } catch { }
                            }
                        }
                    }
                    else if (!snap.Existed && File.Exists(targetPath))
                    {
                        File.Delete(targetPath);
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        return errors;
    }

    private static void CheckTargetExternalModification(
        ModRestoreFileEntry entry,
        string targetFilePath,
        List<ModRestoreExternalModification> externalModifications)
    {
        if (entry.Operation == ModPatchFileOperation.Override)
        {
            if (!File.Exists(targetFilePath))
            {
                externalModifications.Add(new ModRestoreExternalModification(
                    RelativePath: entry.RelativePath,
                    Operation: entry.Operation,
                    ExpectedPatchedSha256: entry.PatchedSha256,
                    ActualTargetSha256: null,
                    Message: "Target file was deleted externally after install."));
                return;
            }

            var (actualSha, actualSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
            if (!string.Equals(actualSha, entry.PatchedSha256, StringComparison.Ordinal)
                || actualSize != entry.PatchedSize)
            {
                string detail = string.Equals(actualSha, entry.OriginalSha256, StringComparison.Ordinal)
                    && actualSize == entry.OriginalSize
                    ? "Target file already matches original pre-mod SHA-256 (modified or restored externally)."
                    : $"Target file SHA-256 differs from installed mod payload (expected {entry.PatchedSha256}, found {actualSha}).";

                externalModifications.Add(new ModRestoreExternalModification(
                    RelativePath: entry.RelativePath,
                    Operation: entry.Operation,
                    ExpectedPatchedSha256: entry.PatchedSha256,
                    ActualTargetSha256: actualSha,
                    Message: detail));
            }
        }
        else
        {
            if (!File.Exists(targetFilePath))
            {
                return;
            }

            var (actualSha, actualSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
            if (!string.Equals(actualSha, entry.PatchedSha256, StringComparison.Ordinal)
                || actualSize != entry.PatchedSize)
            {
                externalModifications.Add(new ModRestoreExternalModification(
                    RelativePath: entry.RelativePath,
                    Operation: entry.Operation,
                    ExpectedPatchedSha256: entry.PatchedSha256,
                    ActualTargetSha256: actualSha,
                    Message: $"Added file was modified externally after install (expected {entry.PatchedSha256}, found {actualSha})."));
            }
        }
    }

    private static ModCompatibilityReport EvaluateFileCompatibility(ModPatchManifest manifest, string fullTargetRoot)
    {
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

    private static (
        List<ModPatchManifest> ActiveInstalledManifests,
        HashSet<string> InstalledIds,
        Dictionary<string, string> InstalledVersions)
        GatherInstalledPackagesContext(
            string fullTargetDir,
            string candidateModId,
            ModPatchApplyOptions options)
    {
        var manifests = new List<ModPatchManifest>();
        var seenManifestIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (options.InstalledPackageIds != null)
        {
            foreach (string id in options.InstalledPackageIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    installedIds.Add(id.Trim());
                }
            }
        }

        if (options.InstalledPackageVersions != null)
        {
            foreach (var kvp in options.InstalledPackageVersions)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key))
                {
                    string key = kvp.Key.Trim();
                    installedIds.Add(key);
                    installedVersions[key] = kvp.Value ?? string.Empty;
                }
            }
        }

        if (options.InstalledPackageManifests != null)
        {
            foreach (var installedManifest in options.InstalledPackageManifests)
            {
                if (installedManifest == null)
                {
                    continue;
                }

                installedIds.Add(installedManifest.Id);
                installedVersions[installedManifest.Id] = installedManifest.Version;

                if (!string.Equals(installedManifest.Id, candidateModId, StringComparison.OrdinalIgnoreCase)
                    && seenManifestIds.Add(installedManifest.Id))
                {
                    manifests.Add(installedManifest);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(options.BackupRootDirectory) && Directory.Exists(options.BackupRootDirectory) && Directory.Exists(fullTargetDir))
        {
            string normalizedTarget = TrimTrailingSeparators(Path.GetFullPath(fullTargetDir));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            IReadOnlyList<ModRestoreManifest> restoreManifests;
            try
            {
                restoreManifests = ListInstalledRestoreManifests(options.BackupRootDirectory);
            }
            catch
            {
                restoreManifests = Array.Empty<ModRestoreManifest>();
            }

            foreach (var rm in restoreManifests)
            {
                if (string.IsNullOrWhiteSpace(rm.TargetRootPath))
                {
                    continue;
                }

                string rmTarget = TrimTrailingSeparators(Path.GetFullPath(rm.TargetRootPath));
                if (!string.Equals(rmTarget, normalizedTarget, comparison))
                {
                    continue;
                }

                if (!IsRestoreManifestActivelyApplied(rm, fullTargetDir))
                {
                    continue;
                }

                installedIds.Add(rm.ModId);
                installedVersions.TryAdd(rm.ModId, rm.ModVersion);

                if (!string.Equals(rm.ModId, candidateModId, StringComparison.OrdinalIgnoreCase)
                    && seenManifestIds.Add(rm.ModId))
                {
                    manifests.Add(ToSyntheticManifest(rm));
                }
            }
        }

        return (manifests, installedIds, installedVersions);
    }

    private static bool IsRestoreManifestActivelyApplied(ModRestoreManifest rm, string fullTargetDir)
    {
        foreach (var entry in rm.Entries)
        {
            if (!SafePathValidator.TryResolveSafeOutputPath(fullTargetDir, entry.RelativePath, out string targetFile, out _))
            {
                continue;
            }

            if (!File.Exists(targetFile))
            {
                continue;
            }

            var (sha, size) = ModPatchPackage.ComputeFileSha256AndSize(targetFile);
            if (string.Equals(sha, entry.PatchedSha256, StringComparison.Ordinal) && size == entry.PatchedSize)
            {
                return true;
            }
        }

        return false;
    }

    private static ModPatchManifest ToSyntheticManifest(ModRestoreManifest rm)
    {
        var entries = rm.Entries.Select(static e =>
        {
            var edits = e.StructuredEdits;
            var firstEdit = edits != null && edits.Count == 1 ? edits[0] : null;
            return new ModPatchFileEntry(
                RelativePath: e.RelativePath,
                Operation: e.Operation,
                PatchedSha256: e.PatchedSha256,
                PatchedSize: e.PatchedSize,
                OriginalSha256: e.OriginalSha256,
                OriginalSize: e.OriginalSize,
                OperationKind: e.OperationKind,
                TargetSerializedFileName: firstEdit?.TargetSerializedFileName,
                TargetPathId: firstEdit?.TargetPathId,
                TargetClassId: firstEdit?.TargetClassId,
                FieldPath: firstEdit?.FieldPath,
                StructuredEditKind: firstEdit?.StructuredEditKind,
                ExpectedOriginalObjectSha256: firstEdit?.ExpectedOriginalObjectSha256,
                ExpectedNewObjectSha256: firstEdit?.ExpectedNewObjectSha256,
                StructuredEdits: edits);
        }).ToArray();

        return new ModPatchManifest(
            SchemaVersion: ModPatchPackage.CurrentSchemaVersion,
            Id: rm.ModId,
            Name: rm.ModName,
            Version: rm.ModVersion,
            Author: null,
            Description: null,
            CreatedUtc: rm.AppliedUtc,
            TargetRootName: Path.GetFileName(TrimTrailingSeparators(rm.TargetRootPath)),
            Entries: entries,
            TargetCompatibility: rm.TargetCompatibility);
    }

    private static bool HasUnityVersionConstraint(ModPatchTargetCompatibility? compat)
    {
        if (compat == null)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(compat.MinUnityVersion)
            || !string.IsNullOrWhiteSpace(compat.MaxUnityVersion)
            || (compat.ExactUnityVersions != null && compat.ExactUnityVersions.Count > 0);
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
        List<(ModRestoreFileEntry Entry, bool ExistedBeforeApply)> appliedEntries,
        List<string> createdDirectories)
    {
        var errors = new List<Exception>();

        for (int i = appliedEntries.Count - 1; i >= 0; i--)
        {
            var (entry, existedBeforeApply) = appliedEntries[i];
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
                else if (!existedBeforeApply)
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
}
