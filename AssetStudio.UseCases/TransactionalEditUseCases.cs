#nullable enable
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using AssetStudio.Storage;

namespace AssetStudio.UseCases;

public enum TransactionalEditOperationKind
{
    GenericSerializedField = 0,
    ModifyTransform = 1,
    ReplaceTextAsset = 2,
    ModifyMonoBehaviourField = 3,
    ModifyMaterialProperty = 4,
    ReplaceTexture2D = 5,
    ReplaceAudioClip = 6,
    ModifyAnimationClip = 7,
    ReplaceRawObjectPayload = 8
}

public sealed class TransactionalEditOperation
{
    public TransactionalEditOperationKind Kind { get; init; }
    public long PathId { get; init; }
    public string? SerializedFileName { get; init; }
    public IReadOnlyList<GenericSerializedFieldPatch>? GenericFieldPatches { get; init; }
    public TransformEditSpec? TransformSpec { get; init; }
    public byte[]? TextAssetBytes { get; init; }
    public bool TextAssetRequireValidUtf8 { get; init; }
    public IReadOnlyList<MonoBehaviourFieldPatch>? MonoBehaviourPatches { get; init; }
    public MaterialEditSpec? MaterialSpec { get; init; }
    public Texture2DReplacementSpec? TextureSpec { get; init; }
    public AudioClipReplacementSpec? AudioSpec { get; init; }
    public AnimationClipReplacementSpec? AnimationSpec { get; init; }
    public byte[]? RawPayloadBytes { get; init; }
    public TypeTree? ExternalTypeTree { get; init; }
    public bool AllowExperimental { get; init; }
    public string? Description { get; init; }

    public static TransactionalEditOperation GenericSerializedField(
        long pathId,
        string fieldPath,
        string valueText,
        string? expectedTypeTreeType = null,
        string? serializedFileName = null,
        TypeTree? externalTypeTree = null,
        string? description = null)
    {
        return GenericSerializedFields(
            pathId,
            new[] { new GenericSerializedFieldPatch(fieldPath, valueText, expectedTypeTreeType) },
            serializedFileName,
            externalTypeTree,
            description);
    }

    public static TransactionalEditOperation GenericSerializedFields(
        long pathId,
        IReadOnlyList<GenericSerializedFieldPatch> patches,
        string? serializedFileName = null,
        TypeTree? externalTypeTree = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(patches);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.GenericSerializedField,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            GenericFieldPatches = patches.ToArray(),
            ExternalTypeTree = externalTypeTree,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ModifyTransform(
        long pathId,
        TransformEditSpec spec,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ModifyTransform,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            TransformSpec = spec,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ReplaceTextAsset(
        long pathId,
        string replacementText,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(replacementText);
        return ReplaceTextAsset(
            pathId,
            Encoding.UTF8.GetBytes(replacementText),
            requireValidUtf8: true,
            serializedFileName,
            description);
    }

    public static TransactionalEditOperation ReplaceTextAsset(
        long pathId,
        byte[] replacementBytes,
        bool requireValidUtf8 = false,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(replacementBytes);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ReplaceTextAsset,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            TextAssetBytes = (byte[])replacementBytes.Clone(),
            TextAssetRequireValidUtf8 = requireValidUtf8,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ModifyMonoBehaviourField(
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string? serializedFileName = null,
        TypeTree? externalTypeTree = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(patches);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ModifyMonoBehaviourField,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            MonoBehaviourPatches = patches.ToArray(),
            ExternalTypeTree = externalTypeTree,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ModifyMaterialProperty(
        long pathId,
        MaterialEditSpec spec,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ModifyMaterialProperty,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            MaterialSpec = spec,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ReplaceTexture2D(
        long pathId,
        Texture2DReplacementSpec spec,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ReplaceTexture2D,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            TextureSpec = spec,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ReplaceAudioClip(
        long pathId,
        AudioClipReplacementSpec spec,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ReplaceAudioClip,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            AudioSpec = spec,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ModifyAnimationClip(
        long pathId,
        AnimationClipReplacementSpec spec,
        string? serializedFileName = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ModifyAnimationClip,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            AnimationSpec = spec,
            Description = NormalizeOptional(description)
        };
    }

    public static TransactionalEditOperation ReplaceRawObjectPayload(
        long pathId,
        byte[] replacementBytes,
        bool allowExperimental = true,
        string? serializedFileName = null,
        TypeTree? externalTypeTree = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(replacementBytes);
        return new TransactionalEditOperation
        {
            Kind = TransactionalEditOperationKind.ReplaceRawObjectPayload,
            PathId = pathId,
            SerializedFileName = NormalizeOptional(serializedFileName),
            RawPayloadBytes = (byte[])replacementBytes.Clone(),
            AllowExperimental = allowExperimental,
            ExternalTypeTree = externalTypeTree,
            Description = NormalizeOptional(description)
        };
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record SerializedFileCapabilitySummary(
    string FileName,
    string UnityVersion,
    uint FormatVersion,
    BuildTarget TargetPlatform,
    bool IsLittleEndian,
    bool HasTypeTrees,
    int ExternalTypeTreeCount,
    int ObjectCount,
    EditSupportLevel TextAssetSupport,
    EditSupportLevel TransformSupport,
    EditSupportLevel GenericFieldSupport,
    EditSupportLevel MonoBehaviourSupport)
{
    public string Endianness => IsLittleEndian ? "LittleEndian" : "BigEndian";
    public bool HasEmbeddedTypeTrees => HasTypeTrees;
    public bool HasExternalOrLearnedSchemas { get; init; }
    public bool HasExternalResources { get; init; }
    public ContainerEditCapabilityMatrix? CapabilityMatrix { get; init; }
    public IReadOnlyList<AssetClassCapabilityEntry> ClassCapabilities { get; init; } = Array.Empty<AssetClassCapabilityEntry>();
}

public sealed record ContainerCapabilityProbe(
    string FilePath,
    bool Exists,
    long FileSizeBytes,
    string? FileSha256,
    ContainerStorageKind StorageKind,
    ContainerCompressionKind CompressionKind,
    uint? BundleFormatVersion,
    string? BundleSignature,
    string? ReEncryptProfileId,
    bool IsWritableContainer,
    bool CanNoOpRepack,
    string DiagnosticReason,
    ContainerCapabilityProbeResult RawProbe,
    IReadOnlyList<SerializedFileCapabilitySummary> SerializedFiles,
    string Summary)
{
    public IReadOnlyList<UnityFsCompressionMode> SupportedOutputCompressions => RawProbe.SupportedOutputCompressions;
    public bool IsMultiLevelLegacyBundle => RawProbe.IsMultiLevelLegacyBundle;
    public bool IsLegacyContainer => StorageKind == ContainerStorageKind.LegacyUnityWebOrRaw;
    public string? BundleUnityVersion => RawProbe.BundleUnityVersion;
    public string? BundleUnityRevision => RawProbe.BundleUnityRevision;
    public IReadOnlyList<ContainerEditCapabilityMatrix> CapabilityMatrices { get; init; } = Array.Empty<ContainerEditCapabilityMatrix>();
    public string ToSummaryString() => Summary;
}

public sealed class TransactionalEditPreview : IDisposable
{
    private static readonly IReadOnlyDictionary<string, byte[]> EmptyByteMap =
        new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, string> EmptyStringMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private byte[]? _patchedBytes;
    private IReadOnlyDictionary<string, byte[]>? _updatedSidecarFiles;

    internal StagedContainerPatch? StagedPatch { get; init; }

    public string SourceFilePath { get; init; } = string.Empty;
    public required FileFingerprint SourceFingerprint { get; init; }
    public required ContainerCapabilityProbe ContainerProbe { get; init; }
    public string? StagedContainerFilePath => StagedPatch?.ContainerFilePath;
    public long PatchedByteLength => StagedPatch?.ContainerLength ?? _patchedBytes?.LongLength ?? 0L;
    public IReadOnlyDictionary<string, string> StagedSidecarFiles => StagedPatch?.StagedSidecarFiles ?? EmptyStringMap;
    public bool IsDisposed => StagedPatch?.IsDisposed ?? false;

    public byte[] PatchedBytes
    {
        get
        {
            if (_patchedBytes != null)
            {
                return _patchedBytes;
            }
            if (StagedPatch != null)
            {
                ObjectDisposedException.ThrowIf(StagedPatch.IsDisposed, this);
                _patchedBytes = ReadBoundedFile(StagedPatch.ContainerFilePath);
                return _patchedBytes;
            }
            return Array.Empty<byte>();
        }
        init => _patchedBytes = value ?? Array.Empty<byte>();
    }

    public string PatchedSha256 { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, byte[]> UpdatedSidecarFiles
    {
        get
        {
            if (_updatedSidecarFiles != null)
            {
                return _updatedSidecarFiles;
            }
            if (StagedPatch != null)
            {
                ObjectDisposedException.ThrowIf(StagedPatch.IsDisposed, this);
                if (StagedPatch.StagedSidecarFiles.Count == 0)
                {
                    _updatedSidecarFiles = EmptyByteMap;
                    return _updatedSidecarFiles;
                }
                var dict = new Dictionary<string, byte[]>(StagedPatch.StagedSidecarFiles.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in StagedPatch.StagedSidecarFiles)
                {
                    dict[Path.GetFileName(kv.Key)] = ReadBoundedFile(kv.Value);
                }
                _updatedSidecarFiles = dict;
                return _updatedSidecarFiles;
            }
            return EmptyByteMap;
        }
        init => _updatedSidecarFiles = value ?? EmptyByteMap;
    }

    public IReadOnlyDictionary<string, FileFingerprint> SidecarSourceFingerprints { get; init; } = new Dictionary<string, FileFingerprint>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<AssetEditValidationResult> ValidationResults { get; init; } = Array.Empty<AssetEditValidationResult>();
    public IReadOnlyList<AssetEditCommand> Commands { get; init; } = Array.Empty<AssetEditCommand>();
    public int AppliedCommandCount { get; init; }
    public long ByteSizeDelta { get; init; }
    public UnityFsCompressionMode? AppliedCompression { get; init; }
    public string? ReEncryptedProfileId { get; init; }
    public IReadOnlyList<EditedObjectExpectation> Expectations { get; init; } = Array.Empty<EditedObjectExpectation>();
    public bool IsNoOp => AppliedCommandCount == 0;

    public void Dispose() => StagedPatch?.Dispose();

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > Array.MaxLength)
        {
            throw new NotSupportedException("Staged file cannot fit in a single byte array.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }
}

public sealed record TransactionalEditCommitResult(
    bool IsSuccess,
    bool IsInPlace,
    string SourceFilePath,
    string TargetFilePath,
    string? TargetSha256,
    long TargetByteLength,
    IReadOnlyList<string> WrittenSidecarPaths,
    TransactionResult? TransactionResult,
    EditRoundTripVerificationReport? VerificationReport,
    string? JournalPath,
    string? BackupDirectory,
    string? FailureReason);

public sealed record JournalInspectionItem(
    string TransactionId,
    string JournalFilePath,
    TransactionJournalState? State,
    bool IsTerminal,
    bool IsIncomplete,
    bool IsCorrupted,
    DateTimeOffset? CreatedUtc,
    DateTimeOffset? UpdatedUtc,
    TransactionBackupMode? BackupMode,
    int EntryCount,
    string? FailureReason,
    IReadOnlyList<string> ManualRecoveryInstructions,
    string? ReadError);

public sealed record JournalInspectionAndRecoveryResult(
    string JournalRootDirectory,
    bool DirectoryExists,
    bool RecoveryApplied,
    int TotalJournalCount,
    int TerminalJournalCount,
    int IncompleteJournalCount,
    int CorruptedJournalCount,
    IReadOnlyList<JournalInspectionItem> Journals,
    TransactionRecoveryReport? RecoveryReport,
    string Summary);

/// <summary>
/// Headless application facade coordinating edit capability probing, command validation,
/// container patching/repacking, independent round-trip verification, safe copy commits,
/// crash-safe transactional in-place commits, and write-ahead journal recovery.
/// </summary>
public static class TransactionalEditUseCases
{
    public static ContainerCapabilityProbe ProbeContainer(
        string containerPath,
        AssetEditCapabilityRegistry? registry = null)
    {
        if (string.IsNullOrWhiteSpace(containerPath))
        {
            throw new ArgumentException("Container file path is required.", nameof(containerPath));
        }

        string fullPath = Path.GetFullPath(containerPath);
        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        ContainerCapabilityProbeResult rawProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullPath);
        FileFingerprint fingerprint = AssetEditTransaction.CaptureFileFingerprint(fullPath);

        bool isWritableContainer = fingerprint.Exists && rawProbe.CanRepack;

        var serializedSummaries = new List<SerializedFileCapabilitySummary>();
        var capabilityMatrices = new List<ContainerEditCapabilityMatrix>();
        if (fingerprint.Exists)
        {
            try
            {
                using UnitySplitArchive? split = UnitySplitArchive.IsFragment(fullPath)
                    ? TryOpenSplitArchive(fullPath)
                    : null;
                string loadPath = split?.LogicalPath ?? fullPath;

                using var manager = CreateIsolatedAssetsManager(reportInputFailures: false);
                manager.LoadFiles(loadPath);

                foreach (SerializedFile sf in manager.assetsFileList)
                {
                    ContainerEditCapabilityMatrix matrix = effectiveRegistry.BuildContainerMatrix(sf, rawProbe);
                    capabilityMatrices.Add(matrix);

                    AssetClassCapabilityEntry? textAssess = matrix.GetCapabilityByDisplayName("TextAsset");
                    AssetClassCapabilityEntry? transformAssess = matrix.GetCapabilityByDisplayName("Transform");
                    AssetClassCapabilityEntry? genericAssess = matrix.GetCapabilityByDisplayName("Generic TypeTree");
                    AssetClassCapabilityEntry? monoAssess = matrix.GetCapabilityByDisplayName("MonoBehaviour");

                    serializedSummaries.Add(new SerializedFileCapabilitySummary(
                        FileName: sf.fileName ?? string.Empty,
                        UnityVersion: sf.unityVersion ?? string.Empty,
                        FormatVersion: (uint)sf.header.m_Version,
                        TargetPlatform: sf.m_TargetPlatform,
                        IsLittleEndian: matrix.IsLittleEndian,
                        HasTypeTrees: matrix.HasEmbeddedTypeTrees,
                        ExternalTypeTreeCount: sf.ExternalTypeTreeCount,
                        ObjectCount: sf.m_Objects.Count,
                        TextAssetSupport: textAssess?.SupportLevel ?? EditSupportLevel.ReadOnly,
                        TransformSupport: transformAssess?.SupportLevel ?? EditSupportLevel.ReadOnly,
                        GenericFieldSupport: genericAssess?.SupportLevel ?? EditSupportLevel.ReadOnly,
                        MonoBehaviourSupport: monoAssess?.SupportLevel ?? EditSupportLevel.ReadOnly)
                    {
                        HasExternalOrLearnedSchemas = matrix.HasExternalOrLearnedSchemas,
                        HasExternalResources = matrix.HasExternalResources,
                        CapabilityMatrix = matrix,
                        ClassCapabilities = matrix.ClassCapabilities
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                if (isWritableContainer)
                {
                    isWritableContainer = false;
                    rawProbe = rawProbe with { DiagnosticReason = ex.Message };
                }
            }
        }

        bool canNoOpRepack = isWritableContainer;
        string summary = FormatProbeSummary(
            fullPath,
            fingerprint,
            rawProbe,
            isWritableContainer,
            canNoOpRepack,
            serializedSummaries);

        return new ContainerCapabilityProbe(
            FilePath: fullPath,
            Exists: fingerprint.Exists,
            FileSizeBytes: fingerprint.Length,
            FileSha256: fingerprint.Sha256,
            StorageKind: rawProbe.StorageKind,
            CompressionKind: rawProbe.CompressionKind,
            BundleFormatVersion: rawProbe.BundleFormatVersion,
            BundleSignature: rawProbe.BundleSignature,
            ReEncryptProfileId: rawProbe.ReEncryptProfileId,
            IsWritableContainer: isWritableContainer,
            CanNoOpRepack: canNoOpRepack,
            DiagnosticReason: rawProbe.DiagnosticReason,
            RawProbe: rawProbe,
            SerializedFiles: serializedSummaries.AsReadOnly(),
            Summary: summary)
        {
            CapabilityMatrices = capabilityMatrices.AsReadOnly()
        };
    }

    public static TransactionalEditPreview StageAndPreviewEdits(
        string containerPath,
        IReadOnlyList<TransactionalEditOperation> operations,
        UnityFsCompressionMode? bundleCompression = null,
        AssetEditCapabilityRegistry? registry = null)
    {
        if (string.IsNullOrWhiteSpace(containerPath))
        {
            throw new ArgumentException("Container file path is required.", nameof(containerPath));
        }

        ArgumentNullException.ThrowIfNull(operations);

        string fullPath = Path.GetFullPath(containerPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Source container not found: '{fullPath}'.", fullPath);
        }

        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        FileFingerprint sourceFingerprint = AssetEditTransaction.CaptureFileFingerprint(fullPath);
        ContainerCapabilityProbe probe = ProbeContainer(fullPath, effectiveRegistry);

        if (!probe.IsWritableContainer)
        {
            throw new NotSupportedException(
                $"Container '{fullPath}' is ReadOnly ({probe.StorageKind}, {probe.CompressionKind}): {probe.DiagnosticReason}");
        }

        bool isBundleContainer = probe.StorageKind is ContainerStorageKind.UnityFsBundle
            or ContainerStorageKind.EncryptedUnityFsReversible
            or ContainerStorageKind.LegacyUnityWebOrRaw
            || (probe.StorageKind == ContainerStorageKind.SplitArchive && !string.IsNullOrEmpty(probe.BundleSignature));

        if (bundleCompression.HasValue
            && probe.SupportedOutputCompressions.Count > 0
            && !probe.SupportedOutputCompressions.Contains(bundleCompression.Value))
        {
            string containerLabel = !string.IsNullOrWhiteSpace(probe.BundleSignature)
                ? $"{probe.BundleSignature} v{probe.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                : probe.StorageKind.ToString();
            throw new NotSupportedException(
                $"Compression '{bundleCompression.Value}' is not supported for {containerLabel}. Supported output compressions: {string.Join(", ", probe.SupportedOutputCompressions)}.");
        }

        using UnitySplitArchive? splitArchive = UnitySplitArchive.IsFragment(fullPath)
            ? UnitySplitArchive.Open(fullPath)
            : null;
        if (splitArchive != null)
        {
            fullPath = splitArchive.FirstPart;
            sourceFingerprint = new FileFingerprint(
                FullPath: fullPath,
                Exists: true,
                Sha256: splitArchive.Sha256,
                Length: splitArchive.Length,
                LastWriteTimeUtc: new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero));
        }

        // No-op repack path when zero edit operations are supplied.
        if (operations.Count == 0)
        {
            UnityFsCompressionMode? appliedComp = isBundleContainer
                ? (bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind, probe.BundleSignature))
                : null;
            StagedContainerPatch stagedNoOp = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(fullPath, appliedComp);

            return new TransactionalEditPreview
            {
                StagedPatch = stagedNoOp,
                SourceFilePath = fullPath,
                SourceFingerprint = sourceFingerprint,
                ContainerProbe = probe,
                PatchedSha256 = stagedNoOp.ContainerSha256,
                SidecarSourceFingerprints = new Dictionary<string, FileFingerprint>(StringComparer.OrdinalIgnoreCase),
                ValidationResults = Array.Empty<AssetEditValidationResult>(),
                Commands = Array.Empty<AssetEditCommand>(),
                AppliedCommandCount = 0,
                ByteSizeDelta = stagedNoOp.ContainerLength - sourceFingerprint.Length,
                AppliedCompression = stagedNoOp.AppliedBundleCompression ?? appliedComp,
                ReEncryptedProfileId = stagedNoOp.ReEncryptedProfileId ?? probe.ReEncryptProfileId,
                Expectations = Array.Empty<EditedObjectExpectation>()
            };
        }

        var commands = new List<AssetEditCommand>(operations.Count);
        var resolvedOperations = new List<(TransactionalEditOperation Operation, string SerializedFileName, ClassIDType ClassId)>(operations.Count);
        var preValidationResults = new List<AssetEditValidationResult>(operations.Count);
        var blockingReasons = new List<string>();

        using (var manager = CreateIsolatedAssetsManager(reportInputFailures: true, lazyLoading: false))
        {
            manager.LoadFiles(splitArchive?.LogicalPath ?? fullPath);
            if (manager.assetsFileList.Count == 0)
            {
                throw new InvalidDataException($"Container '{fullPath}' produced zero Unity SerializedFiles.");
            }

            for (int i = 0; i < operations.Count; i++)
            {
                TransactionalEditOperation op = operations[i]
                    ?? throw new ArgumentException($"Operation at index {i} is null.", nameof(operations));

                SerializedFile sf = ResolveSerializedFile(manager, op.SerializedFileName, op.PathId);
                if (!sf.ObjectInfoDic.TryGetValue(op.PathId, out ObjectInfo? objInfo) || objInfo == null)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} was not found in SerializedFile '{sf.fileName}'.");
                }

                if (!sf.TryGetObject(op.PathId, out AssetStudio.Object? targetObj) || targetObj == null)
                {
                    throw new InvalidDataException(
                        $"Failed to instantiate Unity object PathID {op.PathId} ({(ClassIDType)objInfo.classID}) in '{sf.fileName}'.");
                }

                AssetEditCommand cmd = BuildEditCommand(op, targetObj, fullPath);
                AssetEditValidationResult validation = cmd.Validate(
                    targetObj,
                    sf,
                    effectiveRegistry,
                    probe.CompressionKind,
                    probe.StorageKind);
                preValidationResults.Add(validation);

                if (!validation.IsValid)
                {
                    blockingReasons.AddRange(validation.BlockingReasons);
                }

                commands.Add(cmd);
                resolvedOperations.Add((op, sf.fileName ?? string.Empty, targetObj.type));
            }
        }

        if (blockingReasons.Count > 0)
        {
            throw new InvalidOperationException(
                $"Refusing staged edit before mutation ({blockingReasons.Count} blocking validation issue(s)): {string.Join("; ", blockingReasons)}");
        }

        StagedContainerPatch stagedPatch = EditRoundTripVerifier.BuildPatchedContainerToFile(
            fullPath,
            commands,
            bundleCompression,
            effectiveRegistry);

        try
        {
            var sidecarFingerprints = new Dictionary<string, FileFingerprint>(StringComparer.OrdinalIgnoreCase);
            string? sourceDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(sourceDir))
            {
                foreach (string sidecarKey in stagedPatch.StagedSidecarFiles.Keys)
                {
                    string fileName = Path.GetFileName(sidecarKey);
                    string sidecarPath = Path.Combine(sourceDir, fileName);
                    sidecarFingerprints[fileName] = AssetEditTransaction.CaptureFileFingerprint(sidecarPath);
                }
            }

            IReadOnlyList<EditedObjectExpectation> expectations = BuildExpectations(resolvedOperations);
            IReadOnlyList<AssetEditValidationResult> effectiveValidations = stagedPatch.ValidationResults.Count > 0
                ? stagedPatch.ValidationResults
                : preValidationResults.AsReadOnly();

            return new TransactionalEditPreview
            {
                StagedPatch = stagedPatch,
                SourceFilePath = fullPath,
                SourceFingerprint = sourceFingerprint,
                ContainerProbe = probe,
                PatchedSha256 = stagedPatch.ContainerSha256,
                SidecarSourceFingerprints = sidecarFingerprints,
                ValidationResults = effectiveValidations,
                Commands = commands.AsReadOnly(),
                AppliedCommandCount = stagedPatch.AppliedCommandCount,
                ByteSizeDelta = stagedPatch.ContainerLength - sourceFingerprint.Length,
                AppliedCompression = stagedPatch.AppliedBundleCompression,
                ReEncryptedProfileId = stagedPatch.ReEncryptedProfileId,
                Expectations = expectations
            };
        }
        catch
        {
            stagedPatch.Dispose();
            throw;
        }
    }

    public static TransactionalEditCommitResult CommitVerifiedCopy(
        TransactionalEditPreview preview,
        string outputFilePath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (string.IsNullOrWhiteSpace(outputFilePath))
        {
            throw new ArgumentException("Output file path is required.", nameof(outputFilePath));
        }

        ct.ThrowIfCancellationRequested();
        StagedContainerPatch? stagedPatch = preview.StagedPatch;
        if (stagedPatch != null)
        {
            ObjectDisposedException.ThrowIf(stagedPatch.IsDisposed, preview);
        }

        string fullSourcePath = Path.GetFullPath(preview.SourceFilePath);
        string fullOutputPath = Path.GetFullPath(outputFilePath);

        if (string.Equals(fullSourcePath, fullOutputPath, SafePathValidator.PathComparison))
        {
            throw new InvalidOperationException(
                "Verified copy output path cannot equal the source file path; use transactional in-place commit instead.");
        }

        if (File.Exists(fullOutputPath))
        {
            throw new IOException($"Output file already exists: '{fullOutputPath}'.");
        }

        string outputDir = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutputPath}'.", nameof(outputFilePath));
        Directory.CreateDirectory(outputDir);

        if (UnitySplitArchive.IsFragment(fullSourcePath) && UnitySplitArchive.IsFragment(fullOutputPath))
        {
            return CommitVerifiedSplitCopy(preview, fullSourcePath, fullOutputPath, outputDir, ct);
        }

        string copyToken = Guid.NewGuid().ToString("N")[..12];
        var sidecarTargets = new List<(string FinalPath, string TempPath, string? StagedSourcePath, byte[]? Bytes)>();

        if (stagedPatch != null)
        {
            foreach (KeyValuePair<string, string> kv in stagedPatch.StagedSidecarFiles)
            {
                string sidecarName = Path.GetFileName(kv.Key);
                string sidecarDest = Path.Combine(outputDir, sidecarName);
                if (File.Exists(sidecarDest))
                {
                    throw new IOException($"Sidecar output file already exists: '{sidecarDest}'.");
                }

                string sidecarTmp = $"{sidecarDest}.assetstudio-copy.{copyToken}.tmp";
                sidecarTargets.Add((sidecarDest, sidecarTmp, kv.Value, null));
            }
        }
        else
        {
            foreach (KeyValuePair<string, byte[]> kv in preview.UpdatedSidecarFiles)
            {
                string sidecarName = Path.GetFileName(kv.Key);
                string sidecarDest = Path.Combine(outputDir, sidecarName);
                if (File.Exists(sidecarDest))
                {
                    throw new IOException($"Sidecar output file already exists: '{sidecarDest}'.");
                }

                string sidecarTmp = $"{sidecarDest}.assetstudio-copy.{copyToken}.tmp";
                sidecarTargets.Add((sidecarDest, sidecarTmp, null, kv.Value));
            }
        }

        string mainTempPath = $"{fullOutputPath}.assetstudio-copy.{copyToken}.tmp";
        var movedFinalFiles = new List<string>(1 + sidecarTargets.Count);

        try
        {
            // Stage all temp files and flush to disk before moving any final output into place.
            for (int i = 0; i < sidecarTargets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (sidecarTargets[i].StagedSourcePath is { } stagedSidecarSource)
                {
                    CopyStagedFileFlushed(stagedSidecarSource, sidecarTargets[i].TempPath, ct);
                }
                else
                {
                    WriteNewFlushedFile(sidecarTargets[i].TempPath, sidecarTargets[i].Bytes!);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (stagedPatch != null)
            {
                CopyStagedFileFlushed(stagedPatch.ContainerFilePath, mainTempPath, ct);
            }
            else
            {
                WriteNewFlushedFile(mainTempPath, preview.PatchedBytes);
            }

            GC.KeepAlive(preview);

            for (int i = 0; i < sidecarTargets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(sidecarTargets[i].TempPath, sidecarTargets[i].FinalPath, overwrite: false);
                movedFinalFiles.Add(sidecarTargets[i].FinalPath);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(mainTempPath, fullOutputPath, overwrite: false);
            movedFinalFiles.Add(fullOutputPath);

            // Independently verify the written output file against the untouched source file.
            EditRoundTripVerificationReport report = preview.IsNoOp
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(fullSourcePath, fullOutputPath)
                : EditRoundTripVerifier.VerifyRoundTrip(fullSourcePath, fullOutputPath, preview.Expectations);

            if (!report.Passed)
            {
                DeleteFilesBestEffort(movedFinalFiles);
                return new TransactionalEditCommitResult(
                    IsSuccess: false,
                    IsInPlace: false,
                    SourceFilePath: fullSourcePath,
                    TargetFilePath: fullOutputPath,
                    TargetSha256: null,
                    TargetByteLength: 0,
                    WrittenSidecarPaths: Array.Empty<string>(),
                    TransactionResult: null,
                    VerificationReport: report,
                    JournalPath: null,
                    BackupDirectory: null,
                    FailureReason: report.ToSummaryString());
            }

            FileFingerprint writtenFp = AssetEditTransaction.CaptureFileFingerprint(fullOutputPath);
            string[] sidecarFinalPaths = sidecarTargets.Select(static s => s.FinalPath).ToArray();

            return new TransactionalEditCommitResult(
                IsSuccess: true,
                IsInPlace: false,
                SourceFilePath: fullSourcePath,
                TargetFilePath: fullOutputPath,
                TargetSha256: writtenFp.Sha256,
                TargetByteLength: writtenFp.Length,
                WrittenSidecarPaths: sidecarFinalPaths,
                TransactionResult: null,
                VerificationReport: report,
                JournalPath: null,
                BackupDirectory: null,
                FailureReason: null);
        }
        catch
        {
            DeleteFilesBestEffort(movedFinalFiles);
            throw;
        }
        finally
        {
            TryDeleteFileBestEffort(mainTempPath);
            for (int i = 0; i < sidecarTargets.Count; i++)
            {
                TryDeleteFileBestEffort(sidecarTargets[i].TempPath);
            }
        }
    }

    public static async Task<TransactionalEditCommitResult> CommitTransactionalInPlaceAsync(
        TransactionalEditPreview preview,
        string journalRootDirectory,
        TransactionBackupMode backupMode = TransactionBackupMode.Required,
        ITransactionFaultInjector? faultInjector = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (string.IsNullOrWhiteSpace(journalRootDirectory))
        {
            throw new ArgumentException("Journal root directory is required.", nameof(journalRootDirectory));
        }

        StagedContainerPatch? stagedPatch = preview.StagedPatch;
        if (stagedPatch != null)
        {
            ObjectDisposedException.ThrowIf(stagedPatch.IsDisposed, preview);
        }

        string fullTargetPath = Path.GetFullPath(preview.SourceFilePath);
        string targetDir = Path.GetDirectoryName(fullTargetPath)
            ?? throw new ArgumentException($"Invalid source file path: '{fullTargetPath}'.", nameof(preview));
        string fullJournalDir = Path.GetFullPath(journalRootDirectory);

        if (UnitySplitArchive.IsFragment(fullTargetPath))
        {
            using var split = UnitySplitArchive.Open(fullTargetPath);
            if (!string.Equals(split.Sha256, preview.SourceFingerprint.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                var blockedTx = new TransactionResult
                {
                    Status = TransactionStatus.ConcurrentModificationBlocked,
                    FailureReason = "Split archive changed on disk since staging."
                };
                return new TransactionalEditCommitResult(
                    IsSuccess: false,
                    IsInPlace: true,
                    SourceFilePath: fullTargetPath,
                    TargetFilePath: fullTargetPath,
                    TargetSha256: split.Sha256,
                    TargetByteLength: split.Length,
                    WrittenSidecarPaths: Array.Empty<string>(),
                    TransactionResult: blockedTx,
                    VerificationReport: null,
                    JournalPath: null,
                    BackupDirectory: null,
                    FailureReason: blockedTx.FailureReason);
            }

            EditRoundTripVerificationReport? splitReport = null;
            var splitOptions = new AssetEditTransactionOptions
            {
                JournalDirectory = fullJournalDir,
                BackupPolicy = new TransactionBackupPolicy { Mode = backupMode },
                FaultInjector = faultInjector
            };

            TransactionResult splitTxResult = await split.CommitAsync(
                preview.Commands,
                fullTargetPath,
                splitOptions,
                inPlace: true,
                compression: preview.AppliedCompression,
                registry: null,
                onVerified: r => splitReport = r,
                cancellationToken: ct).ConfigureAwait(false);
            GC.KeepAlive(preview);

            using UnitySplitArchive? postSplit = TryOpenSplitArchive(fullTargetPath);
            string[] splitSidecars = splitTxResult.IsSuccess
                ? preview.StagedSidecarFiles.Keys.Select(k => Path.Combine(targetDir, Path.GetFileName(k))).ToArray()
                : Array.Empty<string>();
            return new TransactionalEditCommitResult(
                IsSuccess: splitTxResult.IsSuccess,
                IsInPlace: true,
                SourceFilePath: fullTargetPath,
                TargetFilePath: fullTargetPath,
                TargetSha256: postSplit?.Sha256,
                TargetByteLength: postSplit?.Length ?? 0,
                WrittenSidecarPaths: splitSidecars,
                TransactionResult: splitTxResult,
                VerificationReport: splitReport,
                JournalPath: splitTxResult.JournalPath,
                BackupDirectory: splitTxResult.BackupTransactionDirectory,
                FailureReason: splitTxResult.IsSuccess ? null : splitTxResult.FailureReason);
        }

        string mainLabel = preview.IsNoOp
            ? $"No-op repack of '{Path.GetFileName(fullTargetPath)}'"
            : $"Transactional edit ({preview.AppliedCommandCount} command(s)) on '{Path.GetFileName(fullTargetPath)}'";

        var fileOperations = new List<FileEditOperation>();
        var sidecarPaths = new List<string>();

        if (stagedPatch != null)
        {
            fileOperations.Add(FileEditOperation.FromStagedFile(
                fullTargetPath,
                stagedPatch.ContainerFilePath,
                expectedOriginalSha256: preview.SourceFingerprint.Sha256,
                allowCreateNew: false,
                label: mainLabel));

            foreach (KeyValuePair<string, string> kv in stagedPatch.StagedSidecarFiles)
            {
                string sidecarName = Path.GetFileName(kv.Key);
                string sidecarPath = Path.Combine(targetDir, sidecarName);
                sidecarPaths.Add(sidecarPath);

                preview.SidecarSourceFingerprints.TryGetValue(sidecarName, out FileFingerprint? sidecarFp);
                bool existedBefore = sidecarFp?.Exists ?? File.Exists(sidecarPath);
                string? expectedSha = existedBefore ? sidecarFp?.Sha256 : null;

                fileOperations.Add(FileEditOperation.FromStagedFile(
                    sidecarPath,
                    kv.Value,
                    expectedOriginalSha256: expectedSha,
                    allowCreateNew: !existedBefore,
                    label: $"Sidecar '{sidecarName}'"));
            }
        }
        else
        {
            fileOperations.Add(FileEditOperation.FromBytes(
                fullTargetPath,
                preview.PatchedBytes,
                expectedOriginalSha256: preview.SourceFingerprint.Sha256,
                allowCreateNew: false,
                label: mainLabel));

            foreach (KeyValuePair<string, byte[]> kv in preview.UpdatedSidecarFiles)
            {
                string sidecarName = Path.GetFileName(kv.Key);
                string sidecarPath = Path.Combine(targetDir, sidecarName);
                sidecarPaths.Add(sidecarPath);

                preview.SidecarSourceFingerprints.TryGetValue(sidecarName, out FileFingerprint? sidecarFp);
                bool existedBefore = sidecarFp?.Exists ?? File.Exists(sidecarPath);
                string? expectedSha = existedBefore ? sidecarFp?.Sha256 : null;

                fileOperations.Add(FileEditOperation.FromBytes(
                    sidecarPath,
                    kv.Value,
                    expectedOriginalSha256: expectedSha,
                    allowCreateNew: !existedBefore,
                    label: $"Sidecar '{sidecarName}'"));
            }
        }

        EditRoundTripVerificationReport? capturedReport = null;

        var txOptions = new AssetEditTransactionOptions
        {
            JournalDirectory = fullJournalDir,
            BackupPolicy = new TransactionBackupPolicy { Mode = backupMode },
            FaultInjector = faultInjector,
            StagedFileVerifier = (ctx, verifyCt) =>
            {
                verifyCt.ThrowIfCancellationRequested();
                if (ctx.OperationIndex == 0)
                {
                    EditRoundTripVerificationReport report = RunStagedRoundTripVerification(preview, ctx);
                    capturedReport = report;
                    if (!report.Passed)
                    {
                        string[] issueMessages = report.Issues
                            .Select(static issue => $"[{issue.Code}] {issue.Message}")
                            .ToArray();
                        return Task.FromResult(StagedFileVerificationResult.Failed(report.ToSummaryString(), issueMessages));
                    }

                    return Task.FromResult(StagedFileVerificationResult.Passed(
                        loadedSerializedFileCount: report.WrittenSerializedFileCount,
                        loadedObjectCount: report.TotalObjectsVerified));
                }

                return AssetEditTransaction.VerifyStagedUnityContainer(ctx, verifyCt);
            }
        };

        TransactionResult txResult = await AssetEditTransaction.ExecuteAsync(fileOperations, txOptions, ct).ConfigureAwait(false);
        GC.KeepAlive(preview);
        FileFingerprint finalFp = AssetEditTransaction.CaptureFileFingerprint(fullTargetPath);

        return new TransactionalEditCommitResult(
            IsSuccess: txResult.IsSuccess,
            IsInPlace: true,
            SourceFilePath: fullTargetPath,
            TargetFilePath: fullTargetPath,
            TargetSha256: finalFp.Sha256,
            TargetByteLength: finalFp.Length,
            WrittenSidecarPaths: txResult.IsSuccess ? sidecarPaths.AsReadOnly() : Array.Empty<string>(),
            TransactionResult: txResult,
            VerificationReport: capturedReport,
            JournalPath: txResult.JournalPath,
            BackupDirectory: txResult.BackupTransactionDirectory,
            FailureReason: txResult.IsSuccess ? null : txResult.FailureReason);
    }

    public static EditRoundTripVerificationReport VerifyRoundTrip(
        string originalFilePath,
        string modifiedFilePath,
        bool isNoOp = false,
        IReadOnlyList<EditedObjectExpectation>? expectations = null)
    {
        if (string.IsNullOrWhiteSpace(originalFilePath))
        {
            throw new ArgumentException("Original file path is required.", nameof(originalFilePath));
        }

        if (string.IsNullOrWhiteSpace(modifiedFilePath))
        {
            throw new ArgumentException("Modified file path is required.", nameof(modifiedFilePath));
        }

        if (isNoOp)
        {
            if (expectations is { Count: > 0 })
            {
                throw new ArgumentException("No-op round-trip verification cannot specify edited object expectations.", nameof(expectations));
            }

            return EditRoundTripVerifier.VerifyNoOpRoundTrip(originalFilePath, modifiedFilePath);
        }

        return EditRoundTripVerifier.VerifyRoundTrip(originalFilePath, modifiedFilePath, expectations);
    }

    public static async Task<JournalInspectionAndRecoveryResult> InspectAndRecoverJournalsAsync(
        string journalRootDirectory,
        bool applyRecovery,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(journalRootDirectory))
        {
            throw new ArgumentException("Journal root directory is required.", nameof(journalRootDirectory));
        }

        ct.ThrowIfCancellationRequested();
        string fullJournalDir = Path.GetFullPath(journalRootDirectory);
        bool exists = Directory.Exists(fullJournalDir);

        if (!exists)
        {
            return new JournalInspectionAndRecoveryResult(
                JournalRootDirectory: fullJournalDir,
                DirectoryExists: false,
                RecoveryApplied: applyRecovery,
                TotalJournalCount: 0,
                TerminalJournalCount: 0,
                IncompleteJournalCount: 0,
                CorruptedJournalCount: 0,
                Journals: Array.Empty<JournalInspectionItem>(),
                RecoveryReport: null,
                Summary: $"Journal directory does not exist: '{fullJournalDir}'.");
        }

        TransactionRecoveryReport? recoveryReport = null;
        if (applyRecovery)
        {
            recoveryReport = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(
                fullJournalDir,
                options: null,
                ct).ConfigureAwait(false);
        }

        string[] journalFiles = Directory.EnumerateFiles(fullJournalDir, "*" + AssetEditTransaction.JournalFileSuffix)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();

        var items = new List<JournalInspectionItem>(journalFiles.Length);
        int terminalCount = 0;
        int incompleteCount = 0;
        int corruptedCount = 0;

        foreach (string journalPath in journalFiles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                AssetEditTransactionJournal journal = AssetEditTransaction.ReadJournal(journalPath);
                bool isTerminal = journal.State is TransactionJournalState.Committed or TransactionJournalState.RolledBack;
                if (isTerminal)
                {
                    terminalCount++;
                }
                else
                {
                    incompleteCount++;
                }

                items.Add(new JournalInspectionItem(
                    TransactionId: journal.TransactionId,
                    JournalFilePath: journalPath,
                    State: journal.State,
                    IsTerminal: isTerminal,
                    IsIncomplete: !isTerminal,
                    IsCorrupted: false,
                    CreatedUtc: journal.CreatedUtc,
                    UpdatedUtc: journal.UpdatedUtc,
                    BackupMode: journal.BackupMode,
                    EntryCount: journal.Entries.Count,
                    FailureReason: journal.FailureReason,
                    ManualRecoveryInstructions: journal.ManualRecoveryInstructions,
                    ReadError: null));
            }
            catch (Exception ex)
            {
                corruptedCount++;
                incompleteCount++;
                string txStem = ExtractTransactionIdStem(journalPath);
                items.Add(new JournalInspectionItem(
                    TransactionId: txStem,
                    JournalFilePath: journalPath,
                    State: null,
                    IsTerminal: false,
                    IsIncomplete: true,
                    IsCorrupted: true,
                    CreatedUtc: null,
                    UpdatedUtc: null,
                    BackupMode: null,
                    EntryCount: 0,
                    FailureReason: null,
                    ManualRecoveryInstructions: Array.Empty<string>(),
                    ReadError: ex.Message));
            }
        }

        string summary = BuildJournalSummary(
            fullJournalDir,
            applyRecovery,
            items.Count,
            terminalCount,
            incompleteCount,
            corruptedCount,
            recoveryReport);

        return new JournalInspectionAndRecoveryResult(
            JournalRootDirectory: fullJournalDir,
            DirectoryExists: true,
            RecoveryApplied: applyRecovery,
            TotalJournalCount: items.Count,
            TerminalJournalCount: terminalCount,
            IncompleteJournalCount: incompleteCount,
            CorruptedJournalCount: corruptedCount,
            Journals: items.AsReadOnly(),
            RecoveryReport: recoveryReport,
            Summary: summary);
    }

    private static EditRoundTripVerificationReport RunStagedRoundTripVerification(
        TransactionalEditPreview preview,
        StagedFileVerificationContext ctx)
    {
        bool hasSidecars = preview.StagedPatch != null
            ? preview.StagedPatch.StagedSidecarFiles.Count > 0
            : preview.UpdatedSidecarFiles.Count > 0;
        if (!hasSidecars)
        {
            return preview.IsNoOp
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(preview.SourceFilePath, ctx.StagedFilePath)
                : EditRoundTripVerifier.VerifyRoundTrip(preview.SourceFilePath, ctx.StagedFilePath, preview.Expectations);
        }

        // For standalone SerializedFiles with updated companion .resS/.resource files, stage a
        // temporary isolated verification view so AssetsManager resolves the staged sidecars
        // rather than the untouched live sidecars sitting in the target directory.
        long estimatedVerifyBytes = 0;
        try
        {
            if (File.Exists(ctx.StagedFilePath))
            {
                estimatedVerifyBytes += new FileInfo(ctx.StagedFilePath).Length;
            }
        }
        catch
        {
        }

        for (int i = 0; i < ctx.AllStagedFiles.Count; i++)
        {
            StagedFileEntrySnapshot entry = ctx.AllStagedFiles[i];
            if (entry.OperationIndex == ctx.OperationIndex || !File.Exists(entry.StagedFilePath))
            {
                continue;
            }

            try
            {
                estimatedVerifyBytes += new FileInfo(entry.StagedFilePath).Length;
            }
            catch
            {
            }
        }

        string? preferredParent = Path.GetDirectoryName(ctx.StagedFilePath);
        if (string.IsNullOrWhiteSpace(preferredParent))
        {
            preferredParent = Path.GetDirectoryName(preview.SourceFilePath);
        }

        string? preferredStagingRoot = !string.IsNullOrWhiteSpace(preferredParent)
            ? Path.Combine(preferredParent, ".assetstudio-staging")
            : null;
        string verifyTempRoot = TempStorageRouter.Default.ResolveTempDirectory(
            requiredBytes: estimatedVerifyBytes,
            preferredRoot: preferredStagingRoot,
            subFolder: "TxVerify");
        string verifyDir = Path.Combine(verifyTempRoot, $"as-tx-verify-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(verifyDir);
        try
        {
            string verifyMainPath = Path.Combine(verifyDir, Path.GetFileName(preview.SourceFilePath));
            File.Copy(ctx.StagedFilePath, verifyMainPath, overwrite: false);

            for (int i = 0; i < ctx.AllStagedFiles.Count; i++)
            {
                StagedFileEntrySnapshot entry = ctx.AllStagedFiles[i];
                if (entry.OperationIndex == ctx.OperationIndex || !File.Exists(entry.StagedFilePath))
                {
                    continue;
                }

                string sidecarVerifyPath = Path.Combine(verifyDir, Path.GetFileName(entry.TargetPath));
                File.Copy(entry.StagedFilePath, sidecarVerifyPath, overwrite: false);
            }

            return preview.IsNoOp
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(preview.SourceFilePath, verifyMainPath)
                : EditRoundTripVerifier.VerifyRoundTrip(preview.SourceFilePath, verifyMainPath, preview.Expectations);
        }
        finally
        {
            try
            {
                if (Directory.Exists(verifyDir)
                    && StoragePathProtection.IsStrictlyInsideRoot(verifyTempRoot, verifyDir)
                    && !StoragePathProtection.IsProtectedPath(verifyDir))
                {
                    Directory.Delete(verifyDir, recursive: true);
                }

                if (!string.IsNullOrWhiteSpace(preferredStagingRoot))
                {
                    string normalizedPreferred = StoragePathProtection.NormalizeFullPath(preferredStagingRoot);
                    string normalizedSub = StoragePathProtection.NormalizeFullPath(verifyTempRoot);
                    if (StoragePathProtection.IsStrictlyInsideRoot(normalizedPreferred, normalizedSub)
                        && !StoragePathProtection.IsProtectedPath(normalizedPreferred))
                    {
                        if (Directory.Exists(normalizedSub) && !Directory.EnumerateFileSystemEntries(normalizedSub).Any())
                        {
                            Directory.Delete(normalizedSub, recursive: false);
                        }

                        if (Directory.Exists(normalizedPreferred))
                        {
                            List<string> remaining = Directory.EnumerateFileSystemEntries(normalizedPreferred).ToList();
                            string markerPath = Path.Combine(normalizedPreferred, StoragePathProtection.OwnerMarkerFileName);
                            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                            if (remaining.Count == 1 && string.Equals(remaining[0], markerPath, cmp))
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
                }
            }
            catch
            {
                // Best-effort cleanup of temporary verification staging directory.
            }
        }
    }

    private static AssetsManager CreateIsolatedAssetsManager(bool reportInputFailures, bool lazyLoading = true) => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = reportInputFailures,
        LazyLoading = lazyLoading,
        InstanceLogger = new DummyLogger()
    };

    private static SerializedFile ResolveSerializedFile(
        AssetsManager manager,
        string? requestedFileName,
        long pathId)
    {
        if (string.IsNullOrWhiteSpace(requestedFileName))
        {
            if (manager.assetsFileList.Count == 1)
            {
                return manager.assetsFileList[0];
            }

            List<SerializedFile> containing = manager.assetsFileList
                .Where(sf => sf.ObjectInfoDic.ContainsKey(pathId))
                .ToList();
            if (containing.Count == 1)
            {
                return containing[0];
            }

            if (containing.Count == 0)
            {
                throw new InvalidDataException(
                    $"PathID {pathId} was not found in any of the {manager.assetsFileList.Count} SerializedFile(s) in container.");
            }

            string names = string.Join(", ", containing.Select(static s => s.fileName));
            throw new InvalidDataException(
                $"PathID {pathId} exists in multiple SerializedFiles ({names}); specify SerializedFileName explicitly.");
        }

        string trimmed = requestedFileName.Trim();
        SerializedFile? exact = manager.assetsFileList.FirstOrDefault(sf =>
            string.Equals(sf.fileName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        SerializedFile? byLeaf = manager.assetsFileList.FirstOrDefault(sf =>
            string.Equals(Path.GetFileName(sf.fileName), trimmed, StringComparison.OrdinalIgnoreCase));
        if (byLeaf != null)
        {
            return byLeaf;
        }

        throw new InvalidDataException($"No SerializedFile named '{trimmed}' was found in container.");
    }

    private static AssetEditCommand BuildEditCommand(
        TransactionalEditOperation op,
        AssetStudio.Object targetObj,
        string containerFilePath)
    {
        switch (op.Kind)
        {
            case TransactionalEditOperationKind.GenericSerializedField:
                if (op.GenericFieldPatches == null || op.GenericFieldPatches.Count == 0)
                {
                    throw new ArgumentException("GenericSerializedField operation requires at least one field patch.");
                }

                return AssetEditCommand.CreateGenericSerializedField(
                    targetObj,
                    op.GenericFieldPatches,
                    externalTypeTree: op.ExternalTypeTree,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ModifyTransform:
                if (op.TransformSpec == null)
                {
                    throw new ArgumentException("ModifyTransform operation requires a TransformEditSpec.");
                }

                if (targetObj is not Transform transform)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected Transform or RectTransform.");
                }

                return AssetEditCommand.CreateModifyTransform(
                    transform,
                    op.TransformSpec,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ReplaceTextAsset:
                if (op.TextAssetBytes == null)
                {
                    throw new ArgumentException("ReplaceTextAsset operation requires replacement bytes.");
                }

                if (targetObj is not TextAsset textAsset)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected TextAsset.");
                }

                return AssetEditCommand.CreateReplaceTextAsset(
                    textAsset,
                    op.TextAssetBytes,
                    requireValidUtf8: op.TextAssetRequireValidUtf8,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ModifyMonoBehaviourField:
                if (op.MonoBehaviourPatches == null || op.MonoBehaviourPatches.Count == 0)
                {
                    throw new ArgumentException("ModifyMonoBehaviourField operation requires at least one patch.");
                }

                if (targetObj is not MonoBehaviour mono)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected MonoBehaviour.");
                }

                return AssetEditCommand.CreateModifyMonoBehaviourField(
                    mono,
                    op.MonoBehaviourPatches,
                    externalTypeTree: op.ExternalTypeTree,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ModifyMaterialProperty:
                if (op.MaterialSpec == null)
                {
                    throw new ArgumentException("ModifyMaterialProperty operation requires a MaterialEditSpec.");
                }

                if (targetObj is not Material mat)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected Material.");
                }

                return AssetEditCommand.CreateModifyMaterialProperty(
                    mat,
                    op.MaterialSpec,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ReplaceTexture2D:
                if (op.TextureSpec == null)
                {
                    throw new ArgumentException("ReplaceTexture2D operation requires a Texture2DReplacementSpec.");
                }

                if (targetObj is not Texture2D tex)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected Texture2D.");
                }

                return AssetEditCommand.CreateReplaceTexture2D(
                    tex,
                    op.TextureSpec,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ReplaceAudioClip:
                if (op.AudioSpec == null)
                {
                    throw new ArgumentException("ReplaceAudioClip operation requires an AudioClipReplacementSpec.");
                }

                if (targetObj is not AudioClip clip)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected AudioClip.");
                }

                return AssetEditCommand.CreateReplaceAudioClip(
                    clip,
                    op.AudioSpec,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ModifyAnimationClip:
                if (op.AnimationSpec == null)
                {
                    throw new ArgumentException("ModifyAnimationClip operation requires an AnimationClipReplacementSpec.");
                }

                if (targetObj is not AnimationClip anim)
                {
                    throw new InvalidDataException(
                        $"PathID {op.PathId} is '{targetObj.type}', expected AnimationClip.");
                }

                return AssetEditCommand.CreateModifyAnimationClip(
                    anim,
                    op.AnimationSpec,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            case TransactionalEditOperationKind.ReplaceRawObjectPayload:
                if (op.RawPayloadBytes == null)
                {
                    throw new ArgumentException("ReplaceRawObjectPayload operation requires raw payload bytes.");
                }

                return AssetEditCommand.CreateReplaceRawObjectPayload(
                    targetObj,
                    op.RawPayloadBytes,
                    allowExperimental: op.AllowExperimental,
                    description: op.Description,
                    containerFilePath: containerFilePath);

            default:
                throw new NotSupportedException($"Unsupported transactional edit operation kind '{op.Kind}'.");
        }
    }

    private static IReadOnlyList<EditedObjectExpectation> BuildExpectations(
        IReadOnlyList<(TransactionalEditOperation Operation, string SerializedFileName, ClassIDType ClassId)> resolvedOps)
    {
        var grouped = new Dictionary<(string FileName, long PathId), List<(TransactionalEditOperation Op, ClassIDType ClassId)>>(
            ObjectTargetKeyComparer.Instance);
        var order = new List<(string FileName, long PathId)>();

        for (int i = 0; i < resolvedOps.Count; i++)
        {
            var item = resolvedOps[i];
            var key = (item.SerializedFileName, item.Operation.PathId);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<(TransactionalEditOperation, ClassIDType)>();
                grouped[key] = list;
                order.Add(key);
            }

            list.Add((item.Operation, item.ClassId));
        }

        var expectations = new List<EditedObjectExpectation>(order.Count);
        foreach (var key in order)
        {
            var opsForObject = grouped[key];
            ClassIDType expectedClass = opsForObject[0].ClassId;
            string? expectedRawSha = null;
            if (opsForObject.Count == 1
                && opsForObject[0].Op.Kind == TransactionalEditOperationKind.ReplaceRawObjectPayload
                && opsForObject[0].Op.RawPayloadBytes != null)
            {
                expectedRawSha = AssetEditTarget.ComputeSha256Hex(opsForObject[0].Op.RawPayloadBytes!);
            }

            var capturedOps = opsForObject.Select(static x => x.Op).ToArray();
            expectations.Add(new EditedObjectExpectation
            {
                SerializedFileName = key.FileName,
                PathId = key.PathId,
                ExpectedClassId = expectedClass,
                ExpectedRawPayloadSha256 = expectedRawSha,
                Description = string.Join("; ", capturedOps.Select(static o => o.Description ?? o.Kind.ToString())),
                AssertEditedObject = (writtenObj, writtenSf) => AssertFinalObjectState(writtenObj, writtenSf, capturedOps)
            });
        }

        return expectations.AsReadOnly();
    }

    private static void AssertFinalObjectState(
        AssetStudio.Object writtenObj,
        SerializedFile writtenSf,
        IReadOnlyList<TransactionalEditOperation> operations)
    {
        var genericFieldExpectations = new Dictionary<string, (string ValueText, TypeTree? ExternalTree)>(StringComparer.Ordinal);
        Vector3? expectedPos = null;
        Quaternion? expectedRot = null;
        Vector3? expectedScale = null;
        byte[]? expectedTextBytes = null;
        Texture2DReplacementSpec? expectedTex = null;
        AudioClipReplacementSpec? expectedAudio = null;
        AnimationClipReplacementSpec? expectedAnim = null;
        MaterialEditSpec? lastMat = null;

        for (int i = 0; i < operations.Count; i++)
        {
            TransactionalEditOperation op = operations[i];
            switch (op.Kind)
            {
                case TransactionalEditOperationKind.GenericSerializedField:
                    if (op.GenericFieldPatches != null)
                    {
                        foreach (GenericSerializedFieldPatch patch in op.GenericFieldPatches)
                        {
                            genericFieldExpectations[patch.FieldPath.Trim()] = (patch.ValueText, op.ExternalTypeTree);
                        }
                    }
                    break;

                case TransactionalEditOperationKind.ModifyMonoBehaviourField:
                    if (op.MonoBehaviourPatches != null)
                    {
                        foreach (MonoBehaviourFieldPatch patch in op.MonoBehaviourPatches)
                        {
                            genericFieldExpectations[patch.FieldPath.Trim()] = (patch.ValueText, op.ExternalTypeTree);
                        }
                    }
                    break;

                case TransactionalEditOperationKind.ModifyTransform:
                    if (op.TransformSpec != null)
                    {
                        if (op.TransformSpec.LocalPosition.HasValue) expectedPos = op.TransformSpec.LocalPosition.Value;
                        if (op.TransformSpec.LocalRotation.HasValue) expectedRot = op.TransformSpec.LocalRotation.Value;
                        if (op.TransformSpec.LocalScale.HasValue) expectedScale = op.TransformSpec.LocalScale.Value;
                    }
                    break;

                case TransactionalEditOperationKind.ReplaceTextAsset:
                    expectedTextBytes = op.TextAssetBytes;
                    break;

                case TransactionalEditOperationKind.ReplaceTexture2D:
                    expectedTex = op.TextureSpec;
                    break;

                case TransactionalEditOperationKind.ReplaceAudioClip:
                    expectedAudio = op.AudioSpec;
                    break;

                case TransactionalEditOperationKind.ModifyAnimationClip:
                    expectedAnim = op.AnimationSpec;
                    break;

                case TransactionalEditOperationKind.ModifyMaterialProperty:
                    lastMat = op.MaterialSpec;
                    break;
            }
        }

        if (expectedPos.HasValue || expectedRot.HasValue || expectedScale.HasValue)
        {
            if (writtenObj is not Transform tr)
            {
                throw new InvalidDataException($"Expected Transform/RectTransform for PathID {writtenObj.m_PathID}, found {writtenObj.type}.");
            }

            if (expectedPos.HasValue && !Vector3BitEqual(tr.m_LocalPosition, expectedPos.Value))
            {
                throw new InvalidDataException(
                    $"Edited Transform PathID {writtenObj.m_PathID} m_LocalPosition mismatch: expected {expectedPos.Value}, actual {tr.m_LocalPosition}.");
            }

            if (expectedRot.HasValue)
            {
                Quaternion normalized = NormalizeQuaternionIfNonZero(expectedRot.Value);
                if (!QuaternionBitEqual(tr.m_LocalRotation, normalized))
                {
                    throw new InvalidDataException(
                        $"Edited Transform PathID {writtenObj.m_PathID} m_LocalRotation mismatch: expected {normalized}, actual {tr.m_LocalRotation}.");
                }
            }

            if (expectedScale.HasValue && !Vector3BitEqual(tr.m_LocalScale, expectedScale.Value))
            {
                throw new InvalidDataException(
                    $"Edited Transform PathID {writtenObj.m_PathID} m_LocalScale mismatch: expected {expectedScale.Value}, actual {tr.m_LocalScale}.");
            }
        }

        if (expectedTextBytes != null)
        {
            if (writtenObj is not TextAsset ta)
            {
                throw new InvalidDataException($"Expected TextAsset for PathID {writtenObj.m_PathID}, found {writtenObj.type}.");
            }

            if (ta.m_Script == null || !ta.m_Script.AsSpan().SequenceEqual(expectedTextBytes))
            {
                throw new InvalidDataException($"Edited TextAsset PathID {writtenObj.m_PathID} payload bytes failed read-back verification.");
            }
        }

        var profile = UnityFormatProfile.FromSerializedFile(writtenSf);

        if (expectedTex != null)
        {
            if (writtenObj is not Texture2D tex)
            {
                throw new InvalidDataException($"Expected Texture2D for PathID {writtenObj.m_PathID}, found {writtenObj.type}.");
            }

            bool mipMismatch = profile.HasTextureMipCount
                ? tex.m_MipCount != expectedTex.MipCount
                : (expectedTex.MipCount > 1
                    ? (tex.m_Width > 1 || tex.m_Height > 1) && tex.m_MipCount <= 1
                    : tex.m_MipCount != 1);

            if (tex.m_Width != expectedTex.Width
                || tex.m_Height != expectedTex.Height
                || tex.m_TextureFormat != expectedTex.Format
                || mipMismatch)
            {
                throw new InvalidDataException(
                    $"Edited Texture2D PathID {writtenObj.m_PathID} header mismatch after round-trip.");
            }

            byte[] actualPixels = tex.image_data.GetData();
            if (!actualPixels.AsSpan().SequenceEqual(expectedTex.ImageData))
            {
                throw new InvalidDataException(
                    $"Edited Texture2D PathID {writtenObj.m_PathID} pixel payload mismatch after round-trip.");
            }
        }

        if (expectedAudio != null)
        {
            if (writtenObj is not AudioClip clip)
            {
                throw new InvalidDataException($"Expected AudioClip for PathID {writtenObj.m_PathID}, found {writtenObj.type}.");
            }

            if (profile.HasAudioClipV5)
            {
                if (clip.m_Channels != expectedAudio.Channels || clip.m_Frequency != expectedAudio.Frequency)
                {
                    throw new InvalidDataException(
                        $"Edited AudioClip PathID {writtenObj.m_PathID} metadata mismatch after round-trip.");
                }
            }
            else
            {
                byte[]? actualAudio = clip.m_AudioData?.GetData();
                if (actualAudio == null || actualAudio.LongLength != expectedAudio.LegacyPayloadLength)
                {
                    throw new InvalidDataException(
                        $"Edited legacy AudioClip PathID {writtenObj.m_PathID} payload length mismatch after round-trip.");
                }
            }
        }

        if (expectedAnim != null)
        {
            if (writtenObj is not AnimationClip anim)
            {
                throw new InvalidDataException($"Expected AnimationClip for PathID {writtenObj.m_PathID}, found {writtenObj.type}.");
            }

            if (expectedAnim.ClipName != null && !string.Equals(anim.m_Name, expectedAnim.ClipName, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Edited AnimationClip PathID {writtenObj.m_PathID} name mismatch after round-trip.");
            }
        }

        if (lastMat != null)
        {
            if (writtenObj is not Material mat)
            {
                throw new InvalidDataException($"Expected Material for PathID {writtenObj.m_PathID}, found {writtenObj.type}.");
            }

            if (profile.HasMaterialCustomRenderQueue
                && lastMat.CustomRenderQueue.HasValue
                && mat.m_CustomRenderQueue != lastMat.CustomRenderQueue.Value)
            {
                throw new InvalidDataException(
                    $"Edited Material PathID {writtenObj.m_PathID} customRenderQueue mismatch after round-trip.");
            }
        }

        if (genericFieldExpectations.Count > 0)
        {
            if (!writtenSf.ObjectInfoDic.TryGetValue(writtenObj.m_PathID, out ObjectInfo? info) || info == null)
            {
                throw new InvalidDataException($"Missing ObjectInfo for PathID {writtenObj.m_PathID}.");
            }

            TypeTree? externalTree = genericFieldExpectations.Values
                .Select(static v => v.ExternalTree)
                .FirstOrDefault(static t => t is { m_Nodes.Count: > 0 });
            TypeTree? effectiveTree = externalTree ?? info.serializedType?.m_Type;
            if (effectiveTree == null || effectiveTree.m_Nodes.Count == 0)
            {
                throw new InvalidDataException($"TypeTree missing during round-trip field verification for PathID {writtenObj.m_PathID}.");
            }

            using FileReader clonedReader = writtenSf.reader.Clone();
            var objReader = new ObjectReader(clonedReader, writtenSf, info);
            objReader.Reset();
            OrderedDictionary parsed = TypeTreeHelper.ReadType(effectiveTree, objReader);

            foreach (KeyValuePair<string, (string ValueText, TypeTree? ExternalTree)> kv in genericFieldExpectations)
            {
                VerifyParsedTypeTreeField(kv.Value.ExternalTree ?? effectiveTree, parsed, kv.Key, kv.Value.ValueText);
            }
        }
    }

    private static void VerifyParsedTypeTreeField(TypeTree typeTree, OrderedDictionary root, string fieldPath, string expectedText)
    {
        if (!TryResolveParsedValue(root, fieldPath, out object? current))
        {
            throw new InvalidDataException($"Verification could not resolve field path '{fieldPath}'.");
        }

        if (StructuredTypeContractBuilder.TryFindContractForPath(typeTree, fieldPath, out var contract) && contract != null)
        {
            if (!StructuredContractValueCodec.VerifyParsedValue(current, contract, expectedText, fieldPath, out string verifyErr))
            {
                throw new InvalidDataException($"Field '{fieldPath}' read-back mismatch: {verifyErr}");
            }
            return;
        }

        CultureInfo inv = CultureInfo.InvariantCulture;
        bool matches = current switch
        {
            string s => string.Equals(s, expectedText, StringComparison.Ordinal),
            bool b => b == (expectedText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || expectedText.Trim() == "1"),
            sbyte v => v == sbyte.Parse(expectedText, inv),
            byte v => v == ParseUInt8OrBool(expectedText, inv),
            char c => expectedText.Length == 1 && c == expectedText[0],
            short v => v == short.Parse(expectedText, inv),
            ushort v => v == ushort.Parse(expectedText, inv),
            int v => v == int.Parse(expectedText, inv),
            uint v => v == uint.Parse(expectedText, inv),
            long v => v == long.Parse(expectedText, inv),
            ulong v => v == ulong.Parse(expectedText, inv),
            float v => BitConverter.SingleToInt32Bits(v) == BitConverter.SingleToInt32Bits(float.Parse(expectedText, inv)),
            double v => BitConverter.DoubleToInt64Bits(v) == BitConverter.DoubleToInt64Bits(double.Parse(expectedText, inv)),
            _ => false
        };

        if (!matches)
        {
            throw new InvalidDataException(
                $"Field '{fieldPath}' read-back mismatch: actual='{current}', expected='{expectedText}'.");
        }
    }

    private static bool TryResolveParsedValue(OrderedDictionary root, string fieldPath, out object? value)
    {
        object? current = root;
        foreach (string rawSegment in fieldPath.Split('.'))
        {
            int firstBracket = rawSegment.IndexOf('[');
            string name = firstBracket >= 0 ? rawSegment[..firstBracket] : rawSegment;

            if (name.Length > 0)
            {
                if (current is KeyValuePair<object, object> kvp)
                {
                    if (string.Equals(name, "first", StringComparison.Ordinal)
                        || string.Equals(name, "Key", StringComparison.Ordinal))
                    {
                        current = kvp.Key;
                    }
                    else if (string.Equals(name, "second", StringComparison.Ordinal)
                        || string.Equals(name, "Value", StringComparison.Ordinal))
                    {
                        current = kvp.Value;
                    }
                    else
                    {
                        value = null;
                        return false;
                    }
                }
                else if (current is not OrderedDictionary dict || !dict.Contains(name))
                {
                    value = null;
                    return false;
                }
                else
                {
                    current = dict[name];
                }
            }

            if (firstBracket >= 0)
            {
                int cursor = firstBracket;
                while (cursor < rawSegment.Length)
                {
                    if (rawSegment[cursor] != '[')
                    {
                        value = null;
                        return false;
                    }
                    int close = rawSegment.IndexOf(']', cursor + 1);
                    if (close < 0
                        || !int.TryParse(rawSegment.AsSpan(cursor + 1, close - cursor - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                    {
                        value = null;
                        return false;
                    }

                    if (current is not IList list || index < 0 || index >= list.Count)
                    {
                        value = null;
                        return false;
                    }

                    current = list[index];
                    cursor = close + 1;
                }
            }
        }

        value = current;
        return true;
    }

    private static byte ParseUInt8OrBool(string text, IFormatProvider formatProvider)
    {
        string trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)) return 1;
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)) return 0;
        return byte.Parse(trimmed, formatProvider);
    }

    private static Quaternion NormalizeQuaternionIfNonZero(Quaternion q)
    {
        float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (lenSq > 1e-12f)
        {
            float invLen = 1.0f / MathF.Sqrt(lenSq);
            return new Quaternion(q.X * invLen, q.Y * invLen, q.Z * invLen, q.W * invLen);
        }

        return q;
    }

    private static bool FloatBitEqual(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private static bool Vector3BitEqual(Vector3 a, Vector3 b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z);

    private static bool QuaternionBitEqual(Quaternion a, Quaternion b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z) && FloatBitEqual(a.W, b.W);

    private static UnityFsCompressionMode ChooseDefaultRepackCompression(
        ContainerCompressionKind sourceCompression,
        string? bundleSignature = null) =>
        sourceCompression switch
        {
            ContainerCompressionKind.None => UnityFsCompressionMode.None,
            ContainerCompressionKind.Lzma => UnityFsCompressionMode.Lzma,
            ContainerCompressionKind.Lz4 => UnityFsCompressionMode.Lz4,
            ContainerCompressionKind.Lz4HC => UnityFsCompressionMode.Lz4HC,
            ContainerCompressionKind.Zstd => UnityFsCompressionMode.Zstd,
            _ when string.Equals(bundleSignature, "UnityWeb", StringComparison.Ordinal) => UnityFsCompressionMode.Lzma,
            _ when string.Equals(bundleSignature, "UnityRaw", StringComparison.Ordinal) => UnityFsCompressionMode.None,
            _ => UnityFsCompressionMode.Lz4HC
        };

    private static UnitySplitArchive? TryOpenSplitArchive(string path)
    {
        try
        {
            return UnitySplitArchive.Open(path);
        }
        catch
        {
            return null;
        }
    }

    private static TransactionalEditCommitResult CommitVerifiedSplitCopy(
        TransactionalEditPreview preview,
        string fullSourcePath,
        string fullOutputPath,
        string outputDir,
        CancellationToken ct)
    {
        StagedContainerPatch? stagedPatch = preview.StagedPatch;
        string? tempContainerForMemoryPreview = null;
        string copyToken = Guid.NewGuid().ToString("N")[..12];
        var sidecarTargets = new List<(string FinalPath, string TempPath, string? StagedSourcePath, byte[]? Bytes)>();

        if (stagedPatch != null)
        {
            foreach (KeyValuePair<string, string> kv in stagedPatch.StagedSidecarFiles)
            {
                string sidecarName = Path.GetFileName(kv.Key);
                string sidecarDest = Path.Combine(outputDir, sidecarName);
                if (File.Exists(sidecarDest))
                {
                    throw new IOException($"Sidecar output file already exists: '{sidecarDest}'.");
                }
                sidecarTargets.Add((sidecarDest, $"{sidecarDest}.assetstudio-copy.{copyToken}.tmp", kv.Value, null));
            }
        }
        else
        {
            foreach (KeyValuePair<string, byte[]> kv in preview.UpdatedSidecarFiles)
            {
                string sidecarName = Path.GetFileName(kv.Key);
                string sidecarDest = Path.Combine(outputDir, sidecarName);
                if (File.Exists(sidecarDest))
                {
                    throw new IOException($"Sidecar output file already exists: '{sidecarDest}'.");
                }
                sidecarTargets.Add((sidecarDest, $"{sidecarDest}.assetstudio-copy.{copyToken}.tmp", null, kv.Value));
            }
        }

        var movedFiles = new List<string>();
        try
        {
            for (int i = 0; i < sidecarTargets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (sidecarTargets[i].StagedSourcePath is { } srcPath)
                {
                    CopyStagedFileFlushed(srcPath, sidecarTargets[i].TempPath, ct);
                }
                else
                {
                    WriteNewFlushedFile(sidecarTargets[i].TempPath, sidecarTargets[i].Bytes!);
                }
            }

            string stagedSourceForSplit;
            if (stagedPatch != null)
            {
                stagedSourceForSplit = stagedPatch.ContainerFilePath;
            }
            else
            {
                tempContainerForMemoryPreview = Path.Combine(outputDir, $".assetstudio-split.{copyToken}.tmp");
                WriteNewFlushedFile(tempContainerForMemoryPreview, preview.PatchedBytes);
                stagedSourceForSplit = tempContainerForMemoryPreview;
            }

            for (int i = 0; i < sidecarTargets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(sidecarTargets[i].TempPath, sidecarTargets[i].FinalPath, overwrite: false);
                movedFiles.Add(sidecarTargets[i].FinalPath);
            }

            using var split = UnitySplitArchive.Open(fullSourcePath);
            IReadOnlyList<string> writtenParts = split.WriteSplitPartsFromFile(stagedSourceForSplit, fullOutputPath, overwrite: false, ct);
            movedFiles.AddRange(writtenParts);
            GC.KeepAlive(preview);

            EditRoundTripVerificationReport report = preview.IsNoOp
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(fullSourcePath, fullOutputPath)
                : EditRoundTripVerifier.VerifyRoundTrip(fullSourcePath, fullOutputPath, preview.Expectations);

            if (!report.Passed)
            {
                DeleteFilesBestEffort(movedFiles);
                return new TransactionalEditCommitResult(
                    IsSuccess: false,
                    IsInPlace: false,
                    SourceFilePath: fullSourcePath,
                    TargetFilePath: fullOutputPath,
                    TargetSha256: null,
                    TargetByteLength: 0,
                    WrittenSidecarPaths: Array.Empty<string>(),
                    TransactionResult: null,
                    VerificationReport: report,
                    JournalPath: null,
                    BackupDirectory: null,
                    FailureReason: report.ToSummaryString());
            }

            using var writtenSplit = UnitySplitArchive.Open(fullOutputPath);
            return new TransactionalEditCommitResult(
                IsSuccess: true,
                IsInPlace: false,
                SourceFilePath: fullSourcePath,
                TargetFilePath: fullOutputPath,
                TargetSha256: writtenSplit.Sha256,
                TargetByteLength: writtenSplit.Length,
                WrittenSidecarPaths: sidecarTargets.Select(static s => s.FinalPath).ToArray(),
                TransactionResult: null,
                VerificationReport: report,
                JournalPath: null,
                BackupDirectory: null,
                FailureReason: null);
        }
        catch
        {
            DeleteFilesBestEffort(movedFiles);
            throw;
        }
        finally
        {
            if (tempContainerForMemoryPreview != null)
            {
                TryDeleteFileBestEffort(tempContainerForMemoryPreview);
            }
            for (int i = 0; i < sidecarTargets.Count; i++)
            {
                TryDeleteFileBestEffort(sidecarTargets[i].TempPath);
            }
        }
    }

    private static void CopyStagedFileFlushed(string sourcePath, string destinationPath, CancellationToken ct)
    {
        const int bufferSize = 128 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
            using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = src.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }
                ct.ThrowIfCancellationRequested();
                dst.Write(buffer, 0, read);
            }
            dst.Flush(flushToDisk: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WriteNewFlushedFile(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, FileOptions.SequentialScan);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private static void DeleteFilesBestEffort(IReadOnlyList<string> paths)
    {
        for (int i = paths.Count - 1; i >= 0; i--)
        {
            TryDeleteFileBestEffort(paths[i]);
        }
    }

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static string ExtractTransactionIdStem(string journalFilePath)
    {
        string fileName = Path.GetFileName(journalFilePath);
        if (fileName.EndsWith(AssetEditTransaction.JournalFileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return fileName[..^AssetEditTransaction.JournalFileSuffix.Length];
        }

        return Path.GetFileNameWithoutExtension(fileName);
    }

    private static string FormatProbeSummary(
        string fullPath,
        FileFingerprint fp,
        ContainerCapabilityProbeResult rawProbe,
        bool isWritableContainer,
        bool canNoOpRepack,
        IReadOnlyList<SerializedFileCapabilitySummary> serializedFiles)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"File:        {fullPath}");
        sb.AppendLine($"Exists:      {fp.Exists}");
        if (fp.Exists)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Size:        {fp.Length} bytes"));
            sb.AppendLine($"SHA-256:     {fp.Sha256}");
        }

        sb.AppendLine($"Storage:     {rawProbe.StorageKind}");
        sb.AppendLine($"Compression: {rawProbe.CompressionKind}");
        string supportedOutputs = rawProbe.SupportedOutputCompressions.Count > 0
            ? string.Join(", ", rawProbe.SupportedOutputCompressions)
            : "(none)";
        sb.AppendLine($"Outputs:     {supportedOutputs}");
        if (!string.IsNullOrEmpty(rawProbe.BundleSignature))
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Bundle:      {rawProbe.BundleSignature} v{rawProbe.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"));
        }

        if (!string.IsNullOrEmpty(rawProbe.ReEncryptProfileId))
        {
            sb.AppendLine($"Re-Encrypt:  {rawProbe.ReEncryptProfileId}");
        }

        sb.AppendLine($"Writable:    {isWritableContainer} (No-Op Repack: {canNoOpRepack})");
        sb.AppendLine($"Diagnostic:  {rawProbe.DiagnosticReason}");

        if (serializedFiles.Count > 0)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"SerializedFiles ({serializedFiles.Count}):"));
            for (int i = 0; i < serializedFiles.Count; i++)
            {
                SerializedFileCapabilitySummary sf = serializedFiles[i];
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  - {sf.FileName} | Unity {sf.UnityVersion} | fmt={sf.FormatVersion} | platform={sf.TargetPlatform} | endian={sf.Endianness} | objects={sf.ObjectCount} | typeTrees={sf.HasTypeTrees} | extRes={sf.HasExternalResources} | text={sf.TextAssetSupport}, transform={sf.TransformSupport}, field={sf.GenericFieldSupport}, mono={sf.MonoBehaviourSupport}"));

                for (int c = 0; c < sf.ClassCapabilities.Count; c++)
                {
                    AssetClassCapabilityEntry cls = sf.ClassCapabilities[c];
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"      [{cls.SupportLevel}] {cls.DisplayName} (typeTreeRequired={cls.RequiresTypeTree}, hasSchema={cls.HasRequiredSchema}): {cls.Reason}"));
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildJournalSummary(
        string journalDir,
        bool recoveryApplied,
        int totalCount,
        int terminalCount,
        int incompleteCount,
        int corruptedCount,
        TransactionRecoveryReport? recoveryReport)
    {
        if (recoveryApplied && recoveryReport != null)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Journal recovery in '{journalDir}': scanned={recoveryReport.ScannedJournalCount}, skippedTerminal={recoveryReport.SkippedTerminalCount}, recovered={recoveryReport.RecoveredCount}, recoveryRequired={recoveryReport.RecoveryRequiredCount}, cleanedOrphanTemps={recoveryReport.CleanedOrphanJournalTempFileCount}.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Journal inspection in '{journalDir}': total={totalCount}, terminal={terminalCount}, incomplete={incompleteCount}, corrupted={corruptedCount}.");
    }

    private sealed class ObjectTargetKeyComparer : IEqualityComparer<(string FileName, long PathId)>
    {
        public static ObjectTargetKeyComparer Instance { get; } = new();

        public bool Equals((string FileName, long PathId) x, (string FileName, long PathId) y) =>
            x.PathId == y.PathId
            && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string FileName, long PathId) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName), obj.PathId);
    }
}
