#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.UseCases;

public sealed record TextAssetEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    int ReplacementByteCount,
    UnityFsCompressionMode CompressionMode = UnityFsCompressionMode.None,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record Texture2DEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string? SidecarResSPath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    int Width,
    int Height,
    TextureFormat Format,
    int MipCount,
    bool IsStreamed,
    UnityFsCompressionMode CompressionMode,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record MonoBehaviourEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    int PatchedFieldCount,
    UnityFsCompressionMode CompressionMode,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record MeshEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string? SidecarResSPath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    int VertexCount,
    int TriangleCount,
    int SubMeshCount,
    bool IsStreamed,
    UnityFsCompressionMode CompressionMode,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record MaterialEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    int PatchedPropertyCount,
    UnityFsCompressionMode CompressionMode,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record AudioClipEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string? SidecarResourcePath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    int Channels,
    int Frequency,
    int BitsPerSample,
    float LengthSeconds,
    AudioCompressionFormat CompressionFormat,
    bool IsStreamed,
    UnityFsCompressionMode CompressionMode,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record AnimationClipEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    string? SerializedEntryName,
    long PathId,
    string ClipName,
    float SampleRate,
    float DurationSeconds,
    int CurveCount,
    UnityFsCompressionMode CompressionMode,
    AddressablesCatalogUpdateResult? CatalogUpdate = null)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
}

public sealed record BatchEditCopyResult(
    string EditedFilePath,
    string BackupFilePath,
    string OutputDirectory,
    bool IsUnityFsBundle,
    BatchEditResult Batch,
    AddressablesCatalogUpdateResult? CatalogUpdate)
{
    public string? ReEncryptedProfileId { get; init; }
    public AddressablesCatalogUpdateResult? StagedCatalogUpdate { get; init; }
    public string? ContainerSignature { get; init; }
    public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
    public uint? ContainerFormatVersion { get; init; }
    public bool IsLegacyBundle { get; init; }
    public bool IsSplitArchive { get; init; }
    public UnityFsCompressionMode CompressionMode { get; init; } = UnityFsCompressionMode.None;
}

public static class AssetEditUseCases
{
    public const int MaxTextAssetEditBytes = EditedCopyFiles.MaxEditableFileBytes;

    public static IReadOnlyList<ContainerEditCapabilityMatrix> ProbeEditCapabilities(
        string containerPath,
        AssetEditCapabilityRegistry? registry = null)
    {
        ContainerCapabilityProbe probe = TransactionalEditUseCases.ProbeContainer(containerPath, registry);
        if (probe.CapabilityMatrices.Count > 0)
        {
            return probe.CapabilityMatrices;
        }

        AssetEditCapabilityRegistry effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        return new[]
        {
            effectiveRegistry.BuildContainerMatrix(
                probe.RawProbe,
                unityVersion: probe.BundleUnityRevision ?? probe.BundleUnityVersion ?? string.Empty,
                formatVersion: SerializedFileFormatVersion.Unsupported,
                targetPlatform: BuildTarget.UnknownPlatform,
                isLittleEndian: true,
                hasEmbeddedTypeTrees: false,
                hasExternalOrLearnedSchemas: false,
                hasExternalResources: false,
                serializedFileName: Path.GetFileName(probe.FilePath))
        };
    }

    public static TextAssetEditCopyResult EditTextAsset(EditedCopyTarget target, string replacementFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(replacementFilePath))
        {
            throw new ArgumentException("Replacement file path is required.", nameof(replacementFilePath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "TextAsset", "edited");
        using var content = File.OpenRead(Path.GetFullPath(replacementFilePath));
        return EditTextAssetStream(plan, content, cancellationToken);
    }

    public static TextAssetEditCopyResult EditTextAsset(EditedCopyTarget target, byte[] replacementBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replacementBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "TextAsset", "edited");
        using var content = new ReadOnlyMemoryStream(replacementBytes);
        return EditTextAssetStream(plan, content, cancellationToken);
    }

    private static TextAssetEditCopyResult EditTextAssetStream(EditedCopyPlan plan, Stream content, CancellationToken cancellationToken)
    {
        if (content.Length > MaxTextAssetEditBytes)
            throw new NotSupportedException("A TextAsset script length must fit in a signed 32-bit field.");
        int length = (int)content.Length;
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                if (stage.IsBundle)
                {
                    var repack = BundleTextAssetEditor.WriteRepackedCopy(
                        stage.WorkingSource,
                        stage.SerializedEntryName,
                        plan.Target.PathId,
                        content,
                        stage.WorkingOutput,
                        stage.RequestedCompression,
                        cancellationToken);
                    stage.RecordRepackResult(repack);
                }
                else
                {
                    TextAssetEditor.WriteEditedCopy(stage.WorkingBackup, plan.Target.PathId, content, stage.WorkingOutput, cancellationToken);
                }
                return length;
            },
            cancellationToken);

        EditedCopyEngine.RecordHistory(outcome, "TextAsset", string.Create(CultureInfo.InvariantCulture, $"{length:N0} byte(s)"));
        return new TextAssetEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            length,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public static Texture2DEditCopyResult EditTexture2D(
        EditedCopyTarget target,
        string replacementImagePath,
        bool generateMipmaps = false,
        bool? writeToStreamedResS = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(replacementImagePath))
        {
            throw new ArgumentException("Replacement image path is required.", nameof(replacementImagePath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "Texture2D", "edited_tex");
        var spec = Texture2DImageLoader.LoadFromImageFile(replacementImagePath, generateMipmaps, writeToStreamedResS);
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                Texture2DEditResult editRes = stage.IsBundle
                    ? Texture2DEditor.WriteBundleEditedCopy(stage.WorkingSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.WorkingOutput, stage.RequestedCompression)
                    : Texture2DEditor.WriteStandaloneEditedCopy(stage.WorkingBackup, plan.Target.PathId, spec, stage.WorkingOutput);
                stage.RecordRepackResult(editRes.BundleRepackResult);
                return editRes;
            },
            cancellationToken);

        var r = outcome.EditResult;
        EditedCopyEngine.RecordHistory(outcome, "Texture2D", string.Create(CultureInfo.InvariantCulture, $"{r.Width}x{r.Height} {r.Format}, {r.MipCount} mip(s)"));
        return new Texture2DEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.RelocateSidecar(r.SidecarResSPath),
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            r.Width,
            r.Height,
            r.Format,
            r.MipCount,
            r.IsStreamed,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public static MonoBehaviourEditCopyResult EditMonoBehaviour(
        EditedCopyTarget target,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        TypeTree? externalTypeTree = null,
        string? externalTypeTreeSchemaPath = null,
        CancellationToken cancellationToken = default)
    {
        if (patches == null || patches.Count == 0)
        {
            throw new ArgumentException("At least one field patch is required.", nameof(patches));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "MonoBehaviour", "edited_mb");
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                var tree = externalTypeTree;
                if (tree == null && !string.IsNullOrWhiteSpace(externalTypeTreeSchemaPath))
                {
                    tree = TypeTreeSchemaUseCases.ResolveObjectTypeTree(stage.IsBundle ? stage.WorkingSource : stage.WorkingBackup, externalTypeTreeSchemaPath, plan.Target.SerializedEntryName, plan.Target.PathId);
                }

                if (stage.IsBundle)
                {
                    var mbRes = MonoBehaviourFieldEditor.WriteBundleEditedCopy(stage.WorkingSource, stage.SerializedEntryName, plan.Target.PathId, patches, stage.WorkingOutput, stage.RequestedCompression, tree);
                    stage.RecordRepackResult(mbRes.BundleRepackResult);
                }
                else
                {
                    MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(stage.WorkingBackup, plan.Target.PathId, patches, stage.WorkingOutput, tree);
                }
                return patches.Count;
            },
            cancellationToken);

        EditedCopyEngine.RecordHistory(outcome, "MonoBehaviour", string.Create(CultureInfo.InvariantCulture, $"{patches.Count} field(s) patched"));
        return new MonoBehaviourEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            patches.Count,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public static MeshEditCopyResult EditMesh(
        EditedCopyTarget target,
        string replacementGltfOrGlbPath,
        int meshIndex = 0,
        bool mergeAllMeshes = false,
        bool? writeToStreamedResS = null,
        CancellationToken cancellationToken = default,
        string? resSFileName = null)
    {
        if (string.IsNullOrWhiteSpace(replacementGltfOrGlbPath))
        {
            throw new ArgumentException("Replacement GLB/glTF path is required.", nameof(replacementGltfOrGlbPath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "Mesh", "edited_mesh");
        var spec = GltfMeshImporter.LoadFromFile(replacementGltfOrGlbPath, meshIndex, mergeAllMeshes, writeToStreamedResS, resSFileName);
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                MeshEditResult editRes = stage.IsBundle
                    ? MeshEditor.WriteBundleEditedCopy(stage.WorkingSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.WorkingOutput, stage.RequestedCompression)
                    : MeshEditor.WriteStandaloneEditedCopy(stage.WorkingSource, plan.Target.PathId, spec, stage.WorkingOutput);
                stage.RecordRepackResult(editRes.BundleRepackResult);
                return editRes;
            },
            cancellationToken);

        var r = outcome.EditResult;
        EditedCopyEngine.RecordHistory(outcome, "Mesh", string.Create(CultureInfo.InvariantCulture, $"{r.VertexCount:N0} verts, {r.TriangleCount:N0} tris, {r.SubMeshCount} submesh(es)"));
        return new MeshEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.RelocateSidecar(r.SidecarResSPath),
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            r.VertexCount,
            r.TriangleCount,
            r.SubMeshCount,
            r.IsStreamed,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public static MaterialEditCopyResult EditMaterial(EditedCopyTarget target, MaterialEditSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "Material", "edited_mat");
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                MaterialEditResult editRes = stage.IsBundle
                    ? MaterialEditor.WriteBundleEditedCopy(stage.WorkingSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.WorkingOutput, stage.RequestedCompression)
                    : MaterialEditor.WriteStandaloneEditedCopy(stage.WorkingBackup, plan.Target.PathId, spec, stage.WorkingOutput);
                stage.RecordRepackResult(editRes.BundleRepackResult);
                return editRes;
            },
            cancellationToken);

        var r = outcome.EditResult;
        EditedCopyEngine.RecordHistory(outcome, "Material", string.Create(CultureInfo.InvariantCulture, $"{r.PatchedPropertyCount} property change(s)"));
        return new MaterialEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            r.PatchedPropertyCount,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public static AudioClipEditCopyResult EditAudioClip(
        EditedCopyTarget target,
        string replacementAudioPath,
        bool? writeToStreamedResource = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(replacementAudioPath))
        {
            throw new ArgumentException("Replacement audio file path is required.", nameof(replacementAudioPath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        string fullAudio = Path.GetFullPath(replacementAudioPath);
        var plan = EditedCopyEngine.Prepare(target, "AudioClip", "edited_audio");
        if (!File.Exists(fullAudio))
        {
            throw new FileNotFoundException($"Replacement audio file not found: '{fullAudio}'.", fullAudio);
        }

        var spec = LoadAudioReplacementSpecForTarget(
            plan.FullSource,
            plan.Target.SerializedEntryName,
            plan.Target.PathId,
            fullAudio,
            writeToStreamedResource);

        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                AudioClipEditResult editRes = stage.IsBundle
                    ? AudioClipEditor.WriteBundleEditedCopy(stage.WorkingSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.WorkingOutput, stage.RequestedCompression)
                    : AudioClipEditor.WriteStandaloneEditedCopy(stage.WorkingBackup, plan.Target.PathId, spec, stage.WorkingOutput);
                stage.RecordRepackResult(editRes.BundleRepackResult);
                return editRes;
            },
            cancellationToken);

        var r = outcome.EditResult;
        EditedCopyEngine.RecordHistory(outcome, "AudioClip", string.Create(CultureInfo.InvariantCulture, $"{r.Channels}ch {r.Frequency} Hz {r.LengthSeconds:F2}s ({r.CompressionFormat})"));
        return new AudioClipEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.RelocateSidecar(r.SidecarResourcePath),
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            r.Channels,
            r.Frequency,
            r.BitsPerSample,
            r.LengthSeconds,
            r.CompressionFormat,
            r.IsStreamed,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public sealed class AudioTargetLayoutCache
    {
        private readonly Dictionary<string, CachedContainerAudioLayout> _byContainer =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        internal bool IsLegacyPre5(string containerPath, string? serializedEntryName, long pathId)
        {
            if (string.IsNullOrWhiteSpace(containerPath))
            {
                return false;
            }

            string fullPath = Path.GetFullPath(containerPath);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            if (!_byContainer.TryGetValue(fullPath, out var cached))
            {
                cached = LoadContainerAudioLayout(fullPath);
                _byContainer[fullPath] = cached;
            }

            return cached.ResolveIsLegacy(serializedEntryName, pathId);
        }

        private sealed class CachedContainerAudioLayout
        {
            private readonly bool? _uniformIsLegacy;
            private readonly Dictionary<string, bool>? _byEntryName;
            private readonly List<(bool IsLegacy, HashSet<long> PathIds)>? _byPathId;
            private readonly bool _defaultIsLegacy;

            public CachedContainerAudioLayout(
                bool? uniformIsLegacy,
                Dictionary<string, bool>? byEntryName,
                List<(bool IsLegacy, HashSet<long> PathIds)>? byPathId,
                bool defaultIsLegacy)
            {
                _uniformIsLegacy = uniformIsLegacy;
                _byEntryName = byEntryName;
                _byPathId = byPathId;
                _defaultIsLegacy = defaultIsLegacy;
            }

            public static CachedContainerAudioLayout Empty { get; } = new(false, null, null, false);

            public bool ResolveIsLegacy(string? serializedEntryName, long pathId)
            {
                if (_uniformIsLegacy.HasValue)
                {
                    return _uniformIsLegacy.Value;
                }

                if (!string.IsNullOrWhiteSpace(serializedEntryName) && _byEntryName != null)
                {
                    string trimmed = serializedEntryName.Trim();
                    if (_byEntryName.TryGetValue(trimmed, out bool exact))
                    {
                        return exact;
                    }
                    string fileOnly = Path.GetFileName(trimmed);
                    if (_byEntryName.TryGetValue(fileOnly, out bool byFile))
                    {
                        return byFile;
                    }
                }

                if (_byPathId != null)
                {
                    for (int i = 0; i < _byPathId.Count; i++)
                    {
                        if (_byPathId[i].PathIds.Contains(pathId))
                        {
                            return _byPathId[i].IsLegacy;
                        }
                    }
                }

                return _defaultIsLegacy;
            }
        }

        private static CachedContainerAudioLayout LoadContainerAudioLayout(string fullPath)
        {
            try
            {
                using UnitySplitArchive? split = UnitySplitArchive.IsFragment(fullPath)
                    ? UnitySplitArchive.Open(fullPath)
                    : null;
                using var am = new AssetsManager
                {
                    AutoLoadExternalDependencies = false,
                    AutoLoadCatalogDependencies = false,
                    ReportInputFailures = false,
                    LazyLoading = true,
                    InstanceLogger = new DummyLogger()
                };
                am.LoadFiles(split?.LogicalPath ?? fullPath);
                if (am.assetsFileList.Count == 0)
                {
                    return CachedContainerAudioLayout.Empty;
                }

                bool firstLegacy = IsSerializedFileLegacyPre5(am.assetsFileList[0]);
                bool allSame = true;
                for (int i = 1; i < am.assetsFileList.Count; i++)
                {
                    if (IsSerializedFileLegacyPre5(am.assetsFileList[i]) != firstLegacy)
                    {
                        allSame = false;
                        break;
                    }
                }

                if (allSame)
                {
                    return new CachedContainerAudioLayout(firstLegacy, null, null, firstLegacy);
                }

                var byEntry = new Dictionary<string, bool>(am.assetsFileList.Count * 2, StringComparer.OrdinalIgnoreCase);
                var byPathId = new List<(bool IsLegacy, HashSet<long> PathIds)>(am.assetsFileList.Count);
                for (int i = 0; i < am.assetsFileList.Count; i++)
                {
                    var sf = am.assetsFileList[i];
                    bool isLegacy = IsSerializedFileLegacyPre5(sf);
                    byEntry.TryAdd(sf.fileName, isLegacy);
                    byEntry.TryAdd(Path.GetFileName(sf.fileName), isLegacy);
                    var ids = new HashSet<long>(sf.m_Objects.Count);
                    for (int j = 0; j < sf.m_Objects.Count; j++)
                    {
                        ids.Add(sf.m_Objects[j].m_PathID);
                    }
                    byPathId.Add((isLegacy, ids));
                }

                return new CachedContainerAudioLayout(null, byEntry, byPathId, firstLegacy);
            }
            catch
            {
                return CachedContainerAudioLayout.Empty;
            }
        }

        private static bool IsSerializedFileLegacyPre5(SerializedFile sf)
        {
            var profile = UnityFormatProfile.FromSerializedFile(sf);
            return !profile.IsStrippedVersion && !profile.HasAudioClipV5;
        }
    }

    public static AudioClipReplacementSpec LoadAudioReplacementSpecForTarget(
        string containerPath,
        string? serializedEntryName,
        long pathId,
        string replacementAudioPath,
        bool? writeToStreamedResource = null) =>
        LoadAudioReplacementSpecForTarget(
            containerPath,
            serializedEntryName,
            pathId,
            replacementAudioPath,
            writeToStreamedResource,
            legacyTargetCache: null);

    public static AudioClipReplacementSpec LoadAudioReplacementSpecForTarget(
        string containerPath,
        string? serializedEntryName,
        long pathId,
        string replacementAudioPath,
        bool? writeToStreamedResource,
        AudioTargetLayoutCache? legacyTargetCache)
    {
        string fullAudio = Path.GetFullPath(replacementAudioPath);
        byte[] audioHeader = new byte[12];
        int headerRead;
        using (var headerStream = new FileStream(fullAudio, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            headerRead = headerStream.Read(audioHeader, 0, audioHeader.Length);
        }

        if (headerRead >= 4 && AudioExportTranscoding.IsFsb5Header(audioHeader))
        {
            return AudioClipReplacementSpec.FromFsb5File(fullAudio, writeToStreamedResource);
        }

        bool isLegacyTarget = legacyTargetCache != null
            ? legacyTargetCache.IsLegacyPre5(containerPath, serializedEntryName, pathId)
            : IsTargetAudioClipLegacyPre5(containerPath, serializedEntryName, pathId);
        bool isWav = headerRead >= 12
            && audioHeader[0] == (byte)'R' && audioHeader[1] == (byte)'I' && audioHeader[2] == (byte)'F' && audioHeader[3] == (byte)'F'
            && audioHeader[8] == (byte)'W' && audioHeader[9] == (byte)'A' && audioHeader[10] == (byte)'V' && audioHeader[11] == (byte)'E';

        if (isLegacyTarget)
        {
            if (isWav)
            {
                try
                {
                    return AudioClipReplacementSpec.FromWavFile(fullAudio, writeToStreamedResource);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    return AudioClipReplacementSpec.FromLegacyAudioFile(fullAudio, writeToStreamedResource: writeToStreamedResource);
                }
            }

            return AudioClipReplacementSpec.FromLegacyAudioFile(fullAudio, writeToStreamedResource: writeToStreamedResource);
        }

        return AudioClipReplacementSpec.FromWavFile(fullAudio, writeToStreamedResource);
    }

    private static bool IsTargetAudioClipLegacyPre5(string containerPath, string? serializedEntryName, long pathId)
    {
        var cache = new AudioTargetLayoutCache();
        return cache.IsLegacyPre5(containerPath, serializedEntryName, pathId);
    }

    public static AnimationClipEditCopyResult EditAnimationClip(
        EditedCopyTarget target,
        string replacementAnimYamlPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(replacementAnimYamlPath))
        {
            throw new ArgumentException("Replacement .anim YAML path is required.", nameof(replacementAnimYamlPath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        string fullAnim = Path.GetFullPath(replacementAnimYamlPath);
        var plan = EditedCopyEngine.Prepare(target, "AnimationClip", "edited_anim");
        if (!File.Exists(fullAnim))
        {
            throw new FileNotFoundException($"Replacement .anim file not found: '{fullAnim}'.", fullAnim);
        }

        var spec = AnimationClipReplacementSpec.FromUnityAnimFile(fullAnim);
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                AnimationClipEditResult editRes = stage.IsBundle
                    ? AnimationClipEditor.WriteBundleEditedCopy(stage.WorkingSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.WorkingOutput, stage.RequestedCompression)
                    : AnimationClipEditor.WriteStandaloneEditedCopy(stage.WorkingBackup, plan.Target.PathId, spec, stage.WorkingOutput);
                stage.RecordRepackResult(editRes.BundleRepackResult);
                return editRes;
            },
            cancellationToken);

        var r = outcome.EditResult;
        EditedCopyEngine.RecordHistory(
            outcome,
            "AnimationClip",
            string.Create(CultureInfo.InvariantCulture, $"{r.CurveCount} curve(s), {r.SampleRate:F1} fps, {r.DurationSeconds:F3}s"),
            string.IsNullOrWhiteSpace(plan.Target.AssetName) ? r.ClipName : null);
        return new AnimationClipEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            r.ClipName,
            r.SampleRate,
            r.DurationSeconds,
            r.CurveCount,
            outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive
        };
    }

    public static BatchEditCopyResult EditBatch(
        EditedCopyTarget target,
        IReadOnlyList<BatchEditOperation> operations,
        IReadOnlyList<string?>? assetNames = null,
        CancellationToken cancellationToken = default)
    {
        if (operations == null || operations.Count == 0)
        {
            throw new InvalidDataException("Batch specification must contain at least one operation in 'operations'.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "batch", "batch", requireEntryNameForBundle: false);
        var outcome = EditedCopyEngine.ExecuteBatch(plan, operations, cancellationToken);
        var batch = outcome.EditResult;
        for (int i = 0; i < batch.AppliedOperations.Count; i++)
        {
            var op = batch.AppliedOperations[i];
            EditedCopyFiles.TryRecordAssetEdit(
                target.HistoryStore,
                target.ProjectRoot,
                op.AssetType,
                assetNames != null && i < assetNames.Count ? assetNames[i] : null,
                op.PathId,
                plan.FullSource,
                outcome.EditedFilePath,
                outcome.BackupFilePath,
                outcome.OutputDirectory,
                outcome.CatalogUpdate != null,
                outcome.ReEncryptedProfileId,
                string.Create(CultureInfo.InvariantCulture, $"[Batch {i + 1}/{batch.AppliedOperationCount}] {op.Summary}"),
                containerSignature: outcome.ContainerSignature,
                containerStorageKind: outcome.ContainerStorageKind.ToString(),
                containerFormatVersion: outcome.ContainerFormatVersion,
                compressionMode: outcome.IsBundle ? outcome.EffectiveCompression.ToString() : UnityFsCompressionMode.None.ToString());
        }

        return new BatchEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            batch,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate,
            ContainerSignature = outcome.ContainerSignature,
            ContainerStorageKind = outcome.ContainerStorageKind,
            ContainerFormatVersion = outcome.ContainerFormatVersion,
            IsLegacyBundle = outcome.IsLegacyBundle,
            IsSplitArchive = outcome.IsSplitArchive,
            CompressionMode = outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None
        };
    }

    public static TextAssetEditCopyResult CreateVerifiedTextAssetEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string replacementFilePath,
        string destinationRootDirectory,
        CancellationToken cancellationToken = default,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditTextAsset(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            replacementFilePath,
            cancellationToken);
    }

    public static Texture2DEditCopyResult CreateVerifiedTexture2DEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string replacementImagePath,
        string destinationRootDirectory,
        bool generateMipmaps = false,
        bool? writeToStreamedResS = null,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        CancellationToken cancellationToken = default,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditTexture2D(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            replacementImagePath,
            generateMipmaps,
            writeToStreamedResS,
            cancellationToken);
    }

    public static MonoBehaviourEditCopyResult CreateVerifiedMonoBehaviourEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string destinationRootDirectory,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        CancellationToken cancellationToken = default,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditMonoBehaviour(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            patches,
            cancellationToken: cancellationToken);
    }

    public static MeshEditCopyResult CreateVerifiedMeshEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string replacementGltfOrGlbPath,
        string destinationRootDirectory,
        int meshIndex = 0,
        bool mergeAllMeshes = false,
        bool? writeToStreamedResS = null,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        CancellationToken cancellationToken = default,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditMesh(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            replacementGltfOrGlbPath,
            meshIndex,
            mergeAllMeshes,
            writeToStreamedResS,
            cancellationToken);
    }

    public static MaterialEditCopyResult CreateVerifiedMaterialEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        MaterialEditSpec spec,
        string destinationRootDirectory,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        CancellationToken cancellationToken = default,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditMaterial(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            spec,
            cancellationToken);
    }

    public static AudioClipEditCopyResult CreateVerifiedAudioClipEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string replacementAudioPath,
        string destinationRootDirectory,
        bool? writeToStreamedResource = null,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        CancellationToken cancellationToken = default,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditAudioClip(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            replacementAudioPath,
            writeToStreamedResource,
            cancellationToken);
    }

    public static AnimationClipEditCopyResult CreateVerifiedAnimationClipEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string replacementAnimYamlPath,
        string destinationRootDirectory,
        UnityFsCompressionMode? compression = null,
        string? catalogPath = null,
        CancellationToken cancellationToken = default,
        ModHistoryStore? historyStore = null,
        string? projectRoot = null,
        string? assetName = null)
    {
        RequireDestination(sourceFilePath, destinationRootDirectory);
        return EditAnimationClip(
            GuiTarget(sourceFilePath, serializedEntryName, pathId, destinationRootDirectory, compression, catalogPath, historyStore, projectRoot, assetName),
            replacementAnimYamlPath,
            cancellationToken);
    }

    private static EditedCopyTarget GuiTarget(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string destinationRootDirectory,
        UnityFsCompressionMode? compression,
        string? catalogPath,
        ModHistoryStore? historyStore,
        string? projectRoot,
        string? assetName) => new()
        {
            SourceFilePath = sourceFilePath,
            SerializedEntryName = serializedEntryName,
            PathId = pathId,
            DestinationRootDirectory = destinationRootDirectory,
            Compression = compression,
            CatalogPath = catalogPath,
            HistoryStore = historyStore,
            ProjectRoot = projectRoot,
            AssetName = assetName
        };

    private static void RequireDestination(string sourceFilePath, string destinationRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
        }
        if (string.IsNullOrWhiteSpace(destinationRootDirectory))
        {
            throw new ArgumentException("Destination directory is required.", nameof(destinationRootDirectory));
        }
    }
}
