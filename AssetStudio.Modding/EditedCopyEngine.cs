#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.Modding;

public sealed record EditedCopyTarget
{
    public required string SourceFilePath { get; init; }
    public string? SerializedEntryName { get; init; }
    public long PathId { get; init; }
    public string? DestinationRootDirectory { get; init; }
    public string? ExactOutputDirectory { get; init; }
    public bool? TreatAsBundle { get; init; }
    public bool LoadLocalDecryptionProfiles { get; init; }
    public UnityFsCompressionMode Compression { get; init; } = UnityFsCompressionMode.Lz4HC;
    public string? CatalogPath { get; init; }
    public string? CatalogBundleName { get; init; }
    public bool AlwaysUpdateCatalog { get; init; }
    public ModHistoryStore? HistoryStore { get; init; }
    public string? ProjectRoot { get; init; }
    public string? AssetName { get; init; }
}

public sealed class EditedCopyPlan
{
    internal EditedCopyPlan(EditedCopyTarget target, string fullSource, string outputDirectory, string stagingParent, bool isBundle, string? reEncryptedProfileId)
    {
        Target = target;
        FullSource = fullSource;
        OutputDirectory = outputDirectory;
        StagingParent = stagingParent;
        IsBundle = isBundle;
        ReEncryptedProfileId = reEncryptedProfileId;
    }

    public EditedCopyTarget Target { get; }
    public string FullSource { get; }
    public string OutputDirectory { get; }
    public string StagingParent { get; }
    public bool IsBundle { get; }
    public string? ReEncryptedProfileId { get; }
    public string SourceFileName => Path.GetFileName(FullSource);
    public UnityFsCompressionMode EffectiveCompression => IsBundle ? Target.Compression : UnityFsCompressionMode.None;
}

public sealed class EditedCopyStage
{
    internal EditedCopyStage(EditedCopyPlan plan, string stagingDirectory)
    {
        Plan = plan;
        StagingDirectory = stagingDirectory;
        StagedEdited = Path.Combine(stagingDirectory, plan.SourceFileName);
        StagedBackup = StagedEdited + ".bak";
        ReEncryptedProfileId = plan.ReEncryptedProfileId;
    }

    public EditedCopyPlan Plan { get; }
    public string StagingDirectory { get; }
    public string StagedEdited { get; }
    public string StagedBackup { get; }
    public string FullSource => Plan.FullSource;
    public bool IsBundle => Plan.IsBundle;
    public string SerializedEntryName => Plan.Target.SerializedEntryName ?? string.Empty;
    public UnityFsCompressionMode Compression => Plan.Target.Compression;
    public string? ReEncryptedProfileId { get; set; }
}

public sealed record EditedCopyOutcome<T>(
    T EditResult,
    EditedCopyPlan Plan,
    string EditedFilePath,
    string BackupFilePath,
    AddressablesCatalogUpdateResult? StagedCatalogUpdate,
    AddressablesCatalogUpdateResult? CatalogUpdate,
    string? ReEncryptedProfileId)
{
    public string OutputDirectory => Plan.OutputDirectory;
    public bool IsUnityFsBundle => Plan.IsBundle;
    public string? SerializedEntryName => Plan.IsBundle ? Plan.Target.SerializedEntryName : null;

    public string? RelocateSidecar(string? stagedSidecarPath) =>
        !Plan.IsBundle && !string.IsNullOrEmpty(stagedSidecarPath)
            ? Path.Combine(Plan.OutputDirectory, Path.GetFileName(stagedSidecarPath))
            : stagedSidecarPath;
}

public static class EditedCopyEngine
{
    public static EditedCopyPlan Prepare(EditedCopyTarget target, string assetType, string outputPrefix, bool requireEntryNameForBundle = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(target.SourceFilePath))
        {
            throw new ArgumentException("Source file path is required.", nameof(target));
        }

        bool exactOutput = !string.IsNullOrWhiteSpace(target.ExactOutputDirectory);
        if (!exactOutput && string.IsNullOrWhiteSpace(target.DestinationRootDirectory))
        {
            throw new ArgumentException("Destination directory is required.", nameof(target));
        }

        string fullSource = Path.GetFullPath(target.SourceFilePath);
        string outputDirectory;
        string stagingParent;
        if (exactOutput)
        {
            outputDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.ExactOutputDirectory!));
            stagingParent = EditedCopyFiles.PrepareNewOutputDirectory(outputDirectory);
            if (!File.Exists(fullSource))
            {
                throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);
            }
        }
        else
        {
            if (!File.Exists(fullSource))
            {
                throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);
            }

            stagingParent = Path.GetFullPath(target.DestinationRootDirectory!);
            Directory.CreateDirectory(stagingParent);
            outputDirectory = string.Empty;
        }

        if (target.LoadLocalDecryptionProfiles)
        {
            try
            {
                DecryptionHelper.LoadLocalProfilesAndPlugins(Path.GetDirectoryName(fullSource));
            }
            catch
            {
            }
        }

        bool isBundle = target.TreatAsBundle ?? EditedCopyFiles.ProbeIsUnityFsBundle(fullSource);
        if (requireEntryNameForBundle && isBundle && string.IsNullOrWhiteSpace(target.SerializedEntryName))
        {
            throw new InvalidDataException($"UnityFS bundle editing requires the serialized entry name containing the {assetType}.");
        }

        if (!exactOutput)
        {
            outputDirectory = EditedCopyFiles.AllocateUniqueEditDirectory(stagingParent, outputPrefix, Path.GetFileName(fullSource), target.PathId);
        }

        string? reEncryptedProfileId = EditedCopyFiles.TryResolveReEncryptedProfileId(fullSource, isBundle);
        return new EditedCopyPlan(target, fullSource, outputDirectory, stagingParent, isBundle, reEncryptedProfileId);
    }

    public static EditedCopyPlan PrepareForOutputDirectory(EditedCopyTarget target, string outputDirectory, bool isBundle, string? reEncryptedProfileId)
    {
        ArgumentNullException.ThrowIfNull(target);
        string fullOutput = Path.GetFullPath(outputDirectory);
        string stagingParent = Path.GetDirectoryName(fullOutput) ?? throw new DirectoryNotFoundException("Output parent directory must exist.");
        return new EditedCopyPlan(target, Path.GetFullPath(target.SourceFilePath), fullOutput, stagingParent, isBundle, reEncryptedProfileId);
    }

    public static EditedCopyOutcome<BatchEditResult> ExecuteBatch(
        EditedCopyPlan plan,
        IReadOnlyList<BatchEditOperation> operations,
        CancellationToken cancellationToken = default,
        Func<EditedCopyStage, AddressablesCatalogUpdateResult?>? updateCatalog = null,
        string stagingPrefix = ".assetstudio-edit-")
    {
        return Execute(
            plan,
            stage =>
            {
                if (!stage.IsBundle)
                {
                    return BatchAssetEditor.WriteStandaloneBatchEditedCopy(stage.FullSource, operations, stage.StagedEdited);
                }

                // Pass fullSource so name/path/Block512Catalog decryption profiles match the original bundle path instead of the staged .bak copy.
                var result = BatchAssetEditor.WriteBundleBatchEditedCopy(stage.FullSource, operations, stage.StagedEdited, stage.Compression);
                if (!string.IsNullOrWhiteSpace(result.BundleRepackResult?.ReEncryptedProfileId))
                {
                    stage.ReEncryptedProfileId = result.BundleRepackResult!.ReEncryptedProfileId;
                }
                return result;
            },
            cancellationToken,
            updateCatalog,
            stagingPrefix);
    }

    public static EditedCopyOutcome<T> Execute<T>(
        EditedCopyPlan plan,
        Func<EditedCopyStage, T> edit,
        CancellationToken cancellationToken = default,
        Func<EditedCopyStage, AddressablesCatalogUpdateResult?>? updateCatalog = null,
        string stagingPrefix = ".assetstudio-edit-")
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(edit);
        cancellationToken.ThrowIfCancellationRequested();

        string stagingDir = Path.Combine(plan.StagingParent, $"{stagingPrefix}{Guid.NewGuid():N}");
        var stage = new EditedCopyStage(plan, stagingDir);
        Directory.CreateDirectory(stagingDir);

        bool committed = false;
        T result;
        AddressablesCatalogUpdateResult? stagedCatalog;
        try
        {
            EditedCopyFiles.CopyExactBackup(plan.FullSource, stage.StagedBackup);
            cancellationToken.ThrowIfCancellationRequested();

            result = edit(stage);
            stagedCatalog = (updateCatalog ?? UpdateTargetCatalog)(stage);

            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stagingDir, plan.OutputDirectory);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try
                {
                    if (Directory.Exists(stagingDir))
                    {
                        Directory.Delete(stagingDir, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        string finalEdited = Path.Combine(plan.OutputDirectory, plan.SourceFileName);
        return new EditedCopyOutcome<T>(
            result,
            plan,
            finalEdited,
            finalEdited + ".bak",
            stagedCatalog,
            EditedCopyFiles.RelocateCatalogResult(stagedCatalog, plan.OutputDirectory),
            stage.ReEncryptedProfileId);
    }

    public static void RecordHistory<T>(EditedCopyOutcome<T> outcome, string assetType, string summary, string? assetNameOverride = null)
    {
        var target = outcome.Plan.Target;
        EditedCopyFiles.TryRecordAssetEdit(
            target.HistoryStore,
            target.ProjectRoot,
            assetType,
            string.IsNullOrWhiteSpace(assetNameOverride) ? target.AssetName : assetNameOverride,
            target.PathId,
            outcome.Plan.FullSource,
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.CatalogUpdate != null,
            outcome.ReEncryptedProfileId,
            summary);
    }

    private static AddressablesCatalogUpdateResult? UpdateTargetCatalog(EditedCopyStage stage)
    {
        var target = stage.Plan.Target;
        if (string.IsNullOrWhiteSpace(target.CatalogPath))
        {
            return null;
        }

        if (!target.AlwaysUpdateCatalog && (!stage.IsBundle || !File.Exists(target.CatalogPath)))
        {
            return null;
        }

        string stagedCatalog = Path.Combine(stage.StagingDirectory, Path.GetFileName(Path.GetFullPath(target.CatalogPath)));
        return AddressablesCatalogUpdater.UpdateCatalogForBundle(
            target.CatalogPath,
            stage.StagedEdited,
            stagedCatalog,
            bundleNameMatch: target.CatalogBundleName);
    }
}

public static class EditedCopyFiles
{
    public const int MaxEditableFileBytes = 128 * 1024 * 1024;

    public static bool ProbeIsUnityFsBundle(string fullSource)
    {
        using var sourceStream = File.Open(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (sourceStream.Length > MaxEditableFileBytes)
        {
            throw new NotSupportedException("Source file must be at most 128 MiB.");
        }
        int probeLen = (int)Math.Min(256, sourceStream.Length);
        byte[] headerBytes = new byte[probeLen];
        if (probeLen > 0)
        {
            sourceStream.ReadExactly(headerBytes);
        }
        if (UnityHeaderProbe.TryParseUnityBundleHeader(
            headerBytes,
            0,
            sourceStream.Length,
            out _,
            out _,
            out _,
            out _,
            requireStrictValidation: true))
        {
            return true;
        }

        if (sourceStream.Length < 26)
        {
            return false;
        }

        try
        {
            sourceStream.Position = 0;
            Stream? transformed = DecryptionHelper.CheckAndDecryptStream(sourceStream, fullSource, out _, out _);
            if (transformed == null || ReferenceEquals(transformed, sourceStream))
            {
                return false;
            }

            using (transformed)
            {
                if (!transformed.CanSeek || transformed.Length < 20)
                {
                    return false;
                }

                transformed.Position = 0;
                int decryptedProbeLen = (int)Math.Min(256, transformed.Length);
                byte[] decryptedHeader = new byte[decryptedProbeLen];
                int totalRead = 0;
                while (totalRead < decryptedProbeLen)
                {
                    int n = transformed.Read(decryptedHeader, totalRead, decryptedProbeLen - totalRead);
                    if (n <= 0)
                    {
                        break;
                    }
                    totalRead += n;
                }

                if (totalRead < 20)
                {
                    return false;
                }

                return UnityHeaderProbe.TryParseUnityBundleHeader(
                    decryptedHeader.AsSpan(0, totalRead),
                    0,
                    transformed.Length,
                    out _,
                    out _,
                    out _,
                    out _,
                    requireStrictValidation: true);
            }
        }
        catch
        {
            return false;
        }
    }

    public static string? TryResolveReEncryptedProfileId(string fullSource, bool isBundle)
    {
        if (!isBundle)
        {
            return null;
        }

        try
        {
            return DecryptionHelper.TryFindMatchingProfile(fullSource, out var profile, out _)
                ? profile?.Id
                : null;
        }
        catch
        {
            return null;
        }
    }

    public static void TryRecordAssetEdit(
        ModHistoryStore? historyStore,
        string? projectRoot,
        string assetType,
        string? assetName,
        long pathId,
        string fullSource,
        string finalEdited,
        string finalBackup,
        string outputDir,
        bool catalogUpdated,
        string? reEncryptedProfileId,
        string summary)
    {
        try
        {
            var store = historyStore ?? ModHistoryStore.Default;
            string resolvedProjectRoot = string.IsNullOrWhiteSpace(projectRoot)
                ? (Path.GetDirectoryName(fullSource) ?? string.Empty)
                : Path.GetFullPath(projectRoot);
            string resolvedAssetName = string.IsNullOrWhiteSpace(assetName)
                ? $"{assetType} #{pathId.ToString(CultureInfo.InvariantCulture)}"
                : assetName.Trim();

            store.RecordAssetEdit(new ModAssetEditHistoryEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ProjectRoot = resolvedProjectRoot,
                AssetType = assetType,
                AssetName = resolvedAssetName,
                PathId = pathId,
                SourceFilePath = fullSource,
                OutputFilePath = finalEdited,
                BackupFilePath = finalBackup,
                OutputDirectory = outputDir,
                CatalogUpdated = catalogUpdated,
                ReEncryptedProfileId = string.IsNullOrWhiteSpace(reEncryptedProfileId) ? null : reEncryptedProfileId,
                Summary = summary
            });
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to record verified asset edit in history: {ex.Message}");
        }
    }

    public static void CopyExactBackup(string fullSource, string stagedBackup)
    {
        using var sourceStream = File.Open(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (sourceStream.Length > MaxEditableFileBytes)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB limit.");
        }
        using var backupStream = new FileStream(stagedBackup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        sourceStream.CopyTo(backupStream);
        backupStream.Flush(flushToDisk: true);
    }

    public static AddressablesCatalogUpdateResult? RelocateCatalogResult(AddressablesCatalogUpdateResult? staged, string finalOutputDir)
    {
        if (staged == null)
        {
            return null;
        }

        string finalCat = Path.Combine(finalOutputDir, Path.GetFileName(staged.OutputCatalogPath));
        return staged with
        {
            OutputCatalogPath = finalCat,
            BackupCatalogPath = finalCat + ".bak"
        };
    }

    public static string PrepareNewOutputDirectory(string output)
    {
        if (Directory.Exists(output) || File.Exists(output))
        {
            throw new IOException($"Destination already exists: '{output}'.");
        }

        string? parent = Path.GetDirectoryName(output);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new DirectoryNotFoundException("Output parent directory must exist.");
        }

        return parent;
    }

    public static string AllocateUniqueEditDirectory(string rootDir, string prefix, string sourceFileName, long pathId)
    {
        string safeBase = AssetExportHelper.FixFileName(Path.GetFileNameWithoutExtension(sourceFileName));
        if (string.IsNullOrWhiteSpace(safeBase))
        {
            safeBase = "asset";
        }
        return AllocateUniqueSubdirectory(rootDir, $"{prefix}_{safeBase}_{pathId.ToString(CultureInfo.InvariantCulture)}");
    }

    public static string AllocateUniqueSubdirectory(string rootDir, string baseName)
    {
        string candidate = Path.Combine(rootDir, baseName);
        if (!Directory.Exists(candidate) && !File.Exists(candidate))
        {
            return candidate;
        }

        for (int i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(rootDir, $"{baseName}_{i}");
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(rootDir, $"{baseName}_{Guid.NewGuid():N}");
    }
}
