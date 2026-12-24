#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Editing;
using AssetStudio.Storage;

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
    public UnityFsCompressionMode? Compression { get; init; }
    public string? CatalogPath { get; init; }
    public string? CatalogBundleName { get; init; }
    public bool AlwaysUpdateCatalog { get; init; }
    public ModHistoryStore? HistoryStore { get; init; }
    public string? ProjectRoot { get; init; }
    public string? AssetName { get; init; }
}

public sealed class EditedCopyPlan
{
    internal EditedCopyPlan(
        EditedCopyTarget target,
        string fullSource,
        string outputDirectory,
        string stagingParent,
        bool isBundle,
        string? reEncryptedProfileId,
        ContainerCapabilityProbeResult? containerProbe = null,
        UnityFsCompressionMode? resolvedDefaultCompression = null)
    {
        Target = target;
        FullSource = fullSource;
        OutputDirectory = outputDirectory;
        StagingParent = stagingParent;
        IsBundle = isBundle;
        ReEncryptedProfileId = reEncryptedProfileId;
        ContainerProbe = containerProbe;
        ContainerStorageKind = containerProbe?.StorageKind
            ?? (isBundle ? ContainerStorageKind.UnityFsBundle : ContainerStorageKind.StandaloneSerializedFile);
        ContainerSignature = containerProbe?.BundleSignature;
        ContainerFormatVersion = containerProbe?.BundleFormatVersion;
        IsSplitArchive = ContainerStorageKind == ContainerStorageKind.SplitArchive
            || UnitySplitArchive.IsFragment(fullSource);
        IsLegacyBundle = isBundle && (ContainerStorageKind == ContainerStorageKind.LegacyUnityWebOrRaw
            || (ContainerSignature is "UnityWeb" or "UnityRaw" && ContainerFormatVersion is >= 1 and <= 4));
        IsUnityFsBundle = isBundle
            && !IsLegacyBundle
            && (string.IsNullOrEmpty(ContainerSignature)
                || string.Equals(ContainerSignature, "UnityFS", StringComparison.Ordinal));
        EffectiveCompression = isBundle
            ? (target.Compression ?? resolvedDefaultCompression ?? EditedCopyFiles.ResolveDefaultCompression(containerProbe, isBundle: true))
            : UnityFsCompressionMode.None;
    }

    public EditedCopyTarget Target { get; }
    public string FullSource { get; }
    public string OutputDirectory { get; }
    public string StagingParent { get; }
    public bool IsBundle { get; }
    public bool IsUnityFsBundle { get; }
    public bool IsLegacyBundle { get; }
    public bool IsSplitArchive { get; }
    public string? ContainerSignature { get; }
    public ContainerStorageKind ContainerStorageKind { get; }
    public uint? ContainerFormatVersion { get; }
    public ContainerCapabilityProbeResult? ContainerProbe { get; }
    public string? ReEncryptedProfileId { get; }
    public string SourceFileName => Path.GetFileName(FullSource);
    public UnityFsCompressionMode? RequestedCompression => IsBundle ? Target.Compression : UnityFsCompressionMode.None;
    public UnityFsCompressionMode EffectiveCompression { get; }
}

public sealed class EditedCopyStage
{
    internal EditedCopyStage(EditedCopyPlan plan, string stagingDirectory)
    {
        Plan = plan;
        StagingDirectory = stagingDirectory;
        StagedEdited = Path.Combine(stagingDirectory, plan.SourceFileName);
        StagedBackup = StagedEdited + ".bak";
        WorkingSource = plan.FullSource;
        WorkingBackup = StagedBackup;
        WorkingOutput = StagedEdited;
        ReEncryptedProfileId = plan.ReEncryptedProfileId;
        EffectiveCompression = plan.EffectiveCompression;
    }

    public EditedCopyPlan Plan { get; }
    public string StagingDirectory { get; }
    public string StagedEdited { get; }
    public string StagedBackup { get; }
    public string WorkingSource { get; internal set; }
    public string WorkingBackup { get; internal set; }
    public string WorkingOutput { get; internal set; }
    public string FullSource => Plan.FullSource;
    public bool IsBundle => Plan.IsBundle;
    public bool IsUnityFsBundle => Plan.IsUnityFsBundle;
    public bool IsLegacyBundle => Plan.IsLegacyBundle;
    public bool IsSplitArchive => Plan.IsSplitArchive;
    public string? ContainerSignature => Plan.ContainerSignature;
    public ContainerStorageKind ContainerStorageKind => Plan.ContainerStorageKind;
    public string SerializedEntryName => Plan.Target.SerializedEntryName ?? string.Empty;
    public UnityFsCompressionMode? RequestedCompression => Plan.RequestedCompression;
    public UnityFsCompressionMode Compression => EffectiveCompression;
    public UnityFsCompressionMode EffectiveCompression { get; set; }
    public string? ReEncryptedProfileId { get; set; }
    public UnityFsRepackResult? LastRepackResult { get; private set; }

    public void RecordRepackResult(UnityFsRepackResult? repackResult)
    {
        if (repackResult == null)
        {
            return;
        }

        LastRepackResult = repackResult;
        EffectiveCompression = repackResult.CompressionMode;
        if (!string.IsNullOrWhiteSpace(repackResult.ReEncryptedProfileId))
        {
            ReEncryptedProfileId = repackResult.ReEncryptedProfileId;
        }
    }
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
    public bool IsBundle => Plan.IsBundle;
    public bool IsUnityFsBundle => Plan.IsUnityFsBundle;
    public bool IsLegacyBundle => Plan.IsLegacyBundle;
    public bool IsSplitArchive => Plan.IsSplitArchive;
    public string? ContainerSignature => Plan.ContainerSignature;
    public ContainerStorageKind ContainerStorageKind => Plan.ContainerStorageKind;
    public uint? ContainerFormatVersion => Plan.ContainerFormatVersion;
    public UnityFsCompressionMode EffectiveCompression { get; init; } = Plan.EffectiveCompression;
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

        ContainerCapabilityProbeResult probe = EditedCopyFiles.ProbeContainer(fullSource);
        if (probe.StorageKind == ContainerStorageKind.SplitArchive
            && !string.IsNullOrWhiteSpace(probe.FilePath)
            && File.Exists(probe.FilePath))
        {
            fullSource = probe.FilePath;
        }

        bool isBundle = target.TreatAsBundle
            ?? (EditedCopyFiles.IsBundleContainer(probe)
                || (probe.StorageKind == ContainerStorageKind.Unknown && EditedCopyFiles.ProbeIsUnityBundle(fullSource)));

        if (requireEntryNameForBundle && isBundle && string.IsNullOrWhiteSpace(target.SerializedEntryName))
        {
            string kindLabel = !string.IsNullOrWhiteSpace(probe.BundleSignature) ? probe.BundleSignature! : "Unity";
            throw new InvalidDataException($"{kindLabel} bundle editing requires the serialized entry name containing the {assetType}.");
        }

        if (!exactOutput)
        {
            outputDirectory = EditedCopyFiles.AllocateUniqueEditDirectory(stagingParent, outputPrefix, Path.GetFileName(fullSource), target.PathId);
        }

        string? reEncryptedProfileId = !string.IsNullOrWhiteSpace(probe.ReEncryptProfileId)
            ? probe.ReEncryptProfileId
            : EditedCopyFiles.TryResolveReEncryptedProfileId(fullSource, isBundle);
        UnityFsCompressionMode defaultCompression = EditedCopyFiles.ResolveDefaultCompression(probe, isBundle);

        return new EditedCopyPlan(
            target,
            fullSource,
            outputDirectory,
            stagingParent,
            isBundle,
            reEncryptedProfileId,
            probe,
            defaultCompression);
    }

    public static EditedCopyPlan PrepareForOutputDirectory(
        EditedCopyTarget target,
        string outputDirectory,
        bool isBundle,
        string? reEncryptedProfileId)
    {
        ArgumentNullException.ThrowIfNull(target);
        string fullSource = Path.GetFullPath(target.SourceFilePath);
        ContainerCapabilityProbeResult? probe = File.Exists(fullSource)
            ? EditedCopyFiles.ProbeContainer(fullSource)
            : null;
        return PrepareForOutputDirectory(target, outputDirectory, isBundle, reEncryptedProfileId, probe);
    }

    public static EditedCopyPlan PrepareForOutputDirectory(
        EditedCopyTarget target,
        string outputDirectory,
        bool isBundle,
        string? reEncryptedProfileId,
        ContainerCapabilityProbeResult? probe)
    {
        ArgumentNullException.ThrowIfNull(target);
        string fullSource = Path.GetFullPath(target.SourceFilePath);
        if (probe is { StorageKind: ContainerStorageKind.SplitArchive }
            && !string.IsNullOrWhiteSpace(probe.FilePath)
            && File.Exists(probe.FilePath))
        {
            fullSource = probe.FilePath;
        }

        string fullOutput = Path.GetFullPath(outputDirectory);
        string stagingParent = Path.GetDirectoryName(fullOutput) ?? throw new DirectoryNotFoundException("Output parent directory must exist.");
        UnityFsCompressionMode defaultCompression = EditedCopyFiles.ResolveDefaultCompression(probe, isBundle);
        return new EditedCopyPlan(
            target,
            fullSource,
            fullOutput,
            stagingParent,
            isBundle,
            reEncryptedProfileId ?? probe?.ReEncryptProfileId,
            probe,
            defaultCompression);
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
                    return BatchAssetEditor.WriteStandaloneBatchEditedCopy(stage.WorkingSource, operations, stage.WorkingOutput);
                }

                // Pass WorkingSource (fullSource for non-split files) so name/path/Block512Catalog decryption profiles match the original bundle path instead of the staged .bak copy.
                var result = BatchAssetEditor.WriteBundleBatchEditedCopy(stage.WorkingSource, operations, stage.WorkingOutput, stage.RequestedCompression, cancellationToken);
                stage.RecordRepackResult(result.BundleRepackResult);
                return result;
            },
            cancellationToken,
            updateCatalog,
            stagingPrefix);
    }

    private static void TryCleanupEmptyOwnedStagingRoot(string? tempSubRoot, string? preferredStagingRoot)
    {
        if (string.IsNullOrWhiteSpace(tempSubRoot) || string.IsNullOrWhiteSpace(preferredStagingRoot))
        {
            return;
        }

        try
        {
            string normalizedPreferred = StoragePathProtection.NormalizeFullPath(preferredStagingRoot);
            string normalizedSub = StoragePathProtection.NormalizeFullPath(tempSubRoot);
            if (!StoragePathProtection.IsStrictlyInsideRoot(normalizedPreferred, normalizedSub)
                || StoragePathProtection.IsProtectedPath(normalizedPreferred))
            {
                return;
            }

            if (Directory.Exists(normalizedSub) && !Directory.EnumerateFileSystemEntries(normalizedSub).Any())
            {
                Directory.Delete(normalizedSub, recursive: false);
            }

            if (Directory.Exists(normalizedPreferred))
            {
                var remaining = Directory.EnumerateFileSystemEntries(normalizedPreferred).ToList();
                string markerPath = Path.Combine(normalizedPreferred, StoragePathProtection.OwnerMarkerFileName);
                if (remaining.Count == 1
                    && string.Equals(remaining[0], markerPath, SafePathValidator.PathComparison))
                {
                    File.Delete(markerPath);
                    Directory.Delete(normalizedPreferred, recursive: false);
                }
                else if (remaining.Count == 0)
                {
                    Directory.Delete(normalizedPreferred, recursive: false);
                }
            }
        }
        catch
        {
        }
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

        DirectoryInfo? splitWorkDir = null;
        string? splitTempRoot = null;
        string? preferredStagingRoot = null;
        UnitySplitArchive? splitArchive = null;
        bool committed = false;
        T result;
        AddressablesCatalogUpdateResult? stagedCatalog;
        try
        {
            if (plan.IsSplitArchive && UnitySplitArchive.IsFragment(plan.FullSource))
            {
                splitArchive = UnitySplitArchive.Open(plan.FullSource);
                string sourceStem = Path.ChangeExtension(splitArchive.FirstPart, null);
                for (int i = 0; i < splitArchive.PartCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string partPath = sourceStem + ".split" + i.ToString(CultureInfo.InvariantCulture);
                    string backupPath = Path.Combine(stagingDir, Path.GetFileName(partPath) + ".bak");
                    EditedCopyFiles.CopyExactBackup(partPath, backupPath, cancellationToken);
                }

                long estimatedSplitBytes = splitArchive.Length > 0 ? splitArchive.Length : 0L;
                preferredStagingRoot = Path.Combine(plan.StagingParent, ".assetstudio-staging");
                splitTempRoot = TempStorageRouter.Default.ResolveTempDirectory(
                    requiredBytes: estimatedSplitBytes,
                    preferredRoot: preferredStagingRoot,
                    subFolder: "SplitEdit");
                splitWorkDir = Directory.CreateDirectory(
                    Path.Combine(splitTempRoot, $"AssetStudioSplitEdit-{Environment.ProcessId}-{Guid.NewGuid():N}"));
                string assembledName = Path.GetFileName(sourceStem);
                if (string.IsNullOrWhiteSpace(assembledName))
                {
                    assembledName = "archive.bin";
                }

                string assembledOutput = Path.Combine(splitWorkDir.FullName, assembledName);
                stage.WorkingSource = splitArchive.LogicalPath;
                stage.WorkingBackup = splitArchive.LogicalPath;
                stage.WorkingOutput = assembledOutput;

                cancellationToken.ThrowIfCancellationRequested();
                result = edit(stage);

                if (!plan.IsBundle)
                {
                    foreach (string createdFile in Directory.EnumerateFiles(splitWorkDir.FullName))
                    {
                        if (string.Equals(createdFile, assembledOutput, SafePathValidator.PathComparison))
                        {
                            continue;
                        }

                        string sidecarDest = Path.Combine(stagingDir, Path.GetFileName(createdFile));
                        File.Move(createdFile, sidecarDest, overwrite: true);
                    }
                }

                splitArchive.WriteSplitPartsFromFile(assembledOutput, stage.StagedEdited, overwrite: false, cancellationToken);
                stagedCatalog = (updateCatalog ?? UpdateTargetCatalog)(stage);
            }
            else
            {
                EditedCopyFiles.CopyExactBackup(plan.FullSource, stage.StagedBackup, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                result = edit(stage);
                stagedCatalog = (updateCatalog ?? UpdateTargetCatalog)(stage);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stagingDir, plan.OutputDirectory);
            committed = true;
        }
        finally
        {
            splitArchive?.Dispose();
            if (splitWorkDir != null)
            {
                try
                {
                    if (splitWorkDir.Exists
                        && !string.IsNullOrWhiteSpace(splitTempRoot)
                        && StoragePathProtection.IsStrictlyInsideRoot(splitTempRoot, splitWorkDir.FullName)
                        && !StoragePathProtection.IsProtectedPath(splitWorkDir.FullName))
                    {
                        splitWorkDir.Delete(recursive: true);
                    }
                }
                catch
                {
                }
            }

            TryCleanupEmptyOwnedStagingRoot(splitTempRoot, preferredStagingRoot);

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
            stage.ReEncryptedProfileId)
        {
            EffectiveCompression = stage.EffectiveCompression
        };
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
            summary,
            containerSignature: outcome.ContainerSignature,
            containerStorageKind: outcome.ContainerStorageKind.ToString(),
            containerFormatVersion: outcome.ContainerFormatVersion,
            compressionMode: outcome.IsBundle ? outcome.EffectiveCompression.ToString() : UnityFsCompressionMode.None.ToString());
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
        var repack = stage.LastRepackResult;
        return AddressablesCatalogUpdater.UpdateCatalogForBundle(
            target.CatalogPath,
            stage.StagedEdited,
            stagedCatalog,
            new AddressablesCatalogUpdateOptions
            {
                BundleNameMatch = target.CatalogBundleName,
                ExplicitCrc32 = repack?.UncompressedPayloadCrc32,
                ExplicitBundleSize = repack?.CompressedFileSize,
                UpdateBundleHash = false,
                UpdateSidecarHash = true,
                CreateSidecarHashIfMissing = false,
                OverwriteOutput = false,
                CreateBackup = true
            });
    }
}

public static class EditedCopyFiles
{
    public const int MaxEditableFileBytes = int.MaxValue;

    public static ContainerCapabilityProbeResult ProbeContainer(string fullSource) =>
        AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSource);

    public static bool IsBundleContainer(ContainerCapabilityProbeResult? probe)
    {
        if (probe == null)
        {
            return false;
        }

        return probe.StorageKind is ContainerStorageKind.UnityFsBundle
            or ContainerStorageKind.EncryptedUnityFsReversible
            or ContainerStorageKind.EncryptedUnityFsReadOnly
            or ContainerStorageKind.LegacyUnityWebOrRaw
            || (probe.StorageKind == ContainerStorageKind.SplitArchive && !string.IsNullOrEmpty(probe.BundleSignature));
    }

    public static UnityFsCompressionMode ResolveDefaultCompression(ContainerCapabilityProbeResult? probe, bool isBundle)
    {
        if (!isBundle)
        {
            return UnityFsCompressionMode.None;
        }

        if (probe != null)
        {
            return probe.CompressionKind switch
            {
                ContainerCompressionKind.None => UnityFsCompressionMode.None,
                ContainerCompressionKind.Lzma => UnityFsCompressionMode.Lzma,
                ContainerCompressionKind.Lz4 => UnityFsCompressionMode.Lz4,
                ContainerCompressionKind.Lz4HC => UnityFsCompressionMode.Lz4HC,
                ContainerCompressionKind.Zstd => UnityFsCompressionMode.Zstd,
                _ when string.Equals(probe.BundleSignature, "UnityWeb", StringComparison.Ordinal) => UnityFsCompressionMode.Lzma,
                _ when string.Equals(probe.BundleSignature, "UnityRaw", StringComparison.Ordinal) => UnityFsCompressionMode.None,
                _ => UnityFsCompressionMode.Lz4HC
            };
        }

        return UnityFsCompressionMode.Lz4HC;
    }

    public static bool TryProbeBundleSignature(
        string fullSource,
        out UnityBundleSignatureKind kind,
        out string signature,
        out uint formatVersion)
    {
        kind = UnityBundleSignatureKind.Unknown;
        signature = string.Empty;
        formatVersion = 0u;

        if (string.IsNullOrWhiteSpace(fullSource) || !File.Exists(fullSource))
        {
            return false;
        }

        if (UnitySplitArchive.IsFragment(fullSource))
        {
            var splitProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSource);
            if (!string.IsNullOrEmpty(splitProbe.BundleSignature))
            {
                signature = splitProbe.BundleSignature!;
                formatVersion = splitProbe.BundleFormatVersion ?? 0u;
                kind = signature switch
                {
                    "UnityFS" => UnityBundleSignatureKind.UnityFS,
                    "UnityWeb" => UnityBundleSignatureKind.UnityWeb,
                    "UnityRaw" => UnityBundleSignatureKind.UnityRaw,
                    "UnityArchive" => UnityBundleSignatureKind.UnityArchive,
                    _ => UnityBundleSignatureKind.Unknown
                };
                return kind != UnityBundleSignatureKind.Unknown;
            }

            return false;
        }

        using var sourceStream = new FileStream(fullSource, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 65536,
            Options = FileOptions.SequentialScan
        });
        int probeLen = (int)Math.Min(256, sourceStream.Length);
        byte[] headerBytes = new byte[probeLen];
        if (probeLen > 0)
        {
            sourceStream.ReadExactly(headerBytes);
        }

        if (UnityHeaderProbe.TryProbeUnityBundleSignature(headerBytes, out kind, out signature, out formatVersion))
        {
            return true;
        }

        if (sourceStream.Length < 20)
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

                return totalRead >= 13
                    && UnityHeaderProbe.TryProbeUnityBundleSignature(
                        decryptedHeader.AsSpan(0, totalRead),
                        out kind,
                        out signature,
                        out formatVersion);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool ProbeIsUnityBundle(string fullSource)
    {
        if (TryProbeBundleSignature(fullSource, out var kind, out _, out _))
        {
            return kind is UnityBundleSignatureKind.UnityFS
                or UnityBundleSignatureKind.UnityWeb
                or UnityBundleSignatureKind.UnityRaw;
        }

        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSource);
        return IsBundleContainer(probe);
    }

    public static bool ProbeIsUnityFsBundle(string fullSource)
    {
        if (UnitySplitArchive.IsFragment(fullSource))
        {
            return TryProbeBundleSignature(fullSource, out var splitKind, out _, out _)
                && splitKind == UnityBundleSignatureKind.UnityFS;
        }

        using var sourceStream = new FileStream(fullSource, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 65536,
            Options = FileOptions.SequentialScan
        });
        int probeLen = (int)Math.Min(256, sourceStream.Length);
        byte[] headerBytes = new byte[probeLen];
        if (probeLen > 0)
        {
            sourceStream.ReadExactly(headerBytes);
        }
        if (UnityHeaderProbe.TryProbeUnityBundleSignature(headerBytes, out var plainKind, out _, out _))
        {
            return plainKind == UnityBundleSignatureKind.UnityFS
                && UnityHeaderProbe.TryParseUnityBundleHeader(
                    headerBytes,
                    0,
                    sourceStream.Length,
                    out _,
                    out _,
                    out _,
                    out _,
                    requireStrictValidation: true);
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

                if (!UnityHeaderProbe.TryProbeUnityBundleSignature(decryptedHeader.AsSpan(0, totalRead), out var decKind, out _, out _)
                    || decKind != UnityBundleSignatureKind.UnityFS)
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
        string summary) =>
        TryRecordAssetEdit(
            historyStore,
            projectRoot,
            assetType,
            assetName,
            pathId,
            fullSource,
            finalEdited,
            finalBackup,
            outputDir,
            catalogUpdated,
            reEncryptedProfileId,
            summary,
            containerSignature: null,
            containerStorageKind: null,
            containerFormatVersion: null,
            compressionMode: null);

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
        string summary,
        string? containerSignature,
        string? containerStorageKind,
        uint? containerFormatVersion,
        string? compressionMode)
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
                Summary = summary,
                ContainerSignature = string.IsNullOrWhiteSpace(containerSignature) ? null : containerSignature,
                ContainerStorageKind = string.IsNullOrWhiteSpace(containerStorageKind) ? null : containerStorageKind,
                ContainerFormatVersion = containerFormatVersion,
                CompressionMode = string.IsNullOrWhiteSpace(compressionMode) ? null : compressionMode
            });
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to record verified asset edit in history: {ex.Message}");
        }
    }

    public static void CopyExactBackup(string fullSource, string stagedBackup, CancellationToken cancellationToken = default)
    {
        using var sourceStream = new FileStream(fullSource, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = StreamCopyHelper.DefaultBufferSize,
            Options = FileOptions.SequentialScan
        });
        using var backupStream = new FileStream(stagedBackup, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = StreamCopyHelper.DefaultBufferSize,
            Options = FileOptions.SequentialScan
        });
        StreamCopyHelper.CopyPooled(sourceStream, backupStream, cancellationToken);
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
