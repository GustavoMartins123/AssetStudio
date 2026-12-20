#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
}

public static class AssetEditUseCases
{
    public const int MaxTextAssetEditBytes = EditedCopyFiles.MaxEditableFileBytes;

    public static TextAssetEditCopyResult EditTextAsset(EditedCopyTarget target, string replacementFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(replacementFilePath))
        {
            throw new ArgumentException("Replacement file path is required.", nameof(replacementFilePath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "TextAsset", "edited");
        byte[] replacementBytes = ReadBoundedReplacement(Path.GetFullPath(replacementFilePath));
        return EditTextAssetBytes(plan, replacementBytes, cancellationToken);
    }

    public static TextAssetEditCopyResult EditTextAsset(EditedCopyTarget target, byte[] replacementBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replacementBytes);
        if (replacementBytes.Length > MaxTextAssetEditBytes)
        {
            throw new NotSupportedException("Replacement file must be at most 128 MiB.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "TextAsset", "edited");
        return EditTextAssetBytes(plan, replacementBytes, cancellationToken);
    }

    private static TextAssetEditCopyResult EditTextAssetBytes(EditedCopyPlan plan, byte[] replacementBytes, CancellationToken cancellationToken)
    {
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage =>
            {
                if (stage.IsBundle)
                {
                    var repack = BundleTextAssetEditor.WriteRepackedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, replacementBytes, stage.StagedEdited, stage.Compression);
                    if (!string.IsNullOrWhiteSpace(repack.ReEncryptedProfileId))
                    {
                        stage.ReEncryptedProfileId = repack.ReEncryptedProfileId;
                    }
                }
                else
                {
                    TextAssetEditor.WriteEditedCopy(stage.StagedBackup, plan.Target.PathId, replacementBytes, stage.StagedEdited);
                }
                return replacementBytes.Length;
            },
            cancellationToken);

        EditedCopyEngine.RecordHistory(outcome, "TextAsset", string.Create(CultureInfo.InvariantCulture, $"{replacementBytes.Length:N0} byte(s)"));
        return new TextAssetEditCopyResult(
            outcome.EditedFilePath,
            outcome.BackupFilePath,
            outcome.OutputDirectory,
            outcome.IsUnityFsBundle,
            outcome.SerializedEntryName,
            plan.Target.PathId,
            replacementBytes.Length,
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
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
            stage => stage.IsBundle
                ? Texture2DEditor.WriteBundleEditedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.StagedEdited, stage.Compression)
                : Texture2DEditor.WriteStandaloneEditedCopy(stage.StagedBackup, plan.Target.PathId, spec, stage.StagedEdited),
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
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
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
                    tree = TypeTreeSchemaUseCases.ResolveObjectTypeTree(stage.IsBundle ? stage.FullSource : stage.StagedBackup, externalTypeTreeSchemaPath, plan.Target.SerializedEntryName, plan.Target.PathId);
                }

                if (stage.IsBundle)
                {
                    MonoBehaviourFieldEditor.WriteBundleEditedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, patches, stage.StagedEdited, stage.Compression, tree);
                }
                else
                {
                    MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(stage.StagedBackup, plan.Target.PathId, patches, stage.StagedEdited, tree);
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
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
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
            stage => stage.IsBundle
                ? MeshEditor.WriteBundleEditedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.StagedEdited, stage.Compression)
                : MeshEditor.WriteStandaloneEditedCopy(stage.FullSource, plan.Target.PathId, spec, stage.StagedEdited),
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
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
        };
    }

    public static MaterialEditCopyResult EditMaterial(EditedCopyTarget target, MaterialEditSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();
        var plan = EditedCopyEngine.Prepare(target, "Material", "edited_mat");
        var outcome = EditedCopyEngine.Execute(
            plan,
            stage => stage.IsBundle
                ? MaterialEditor.WriteBundleEditedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.StagedEdited, stage.Compression)
                : MaterialEditor.WriteStandaloneEditedCopy(stage.StagedBackup, plan.Target.PathId, spec, stage.StagedEdited),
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
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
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

        byte[] audioBytes = File.ReadAllBytes(fullAudio);
        var spec = AudioExportTranscoding.IsFsb5Header(audioBytes)
            ? AudioClipReplacementSpec.FromFsb5Bytes(audioBytes, writeToStreamedResource)
            : AudioClipReplacementSpec.FromWavBytes(audioBytes, writeToStreamedResource);

        var outcome = EditedCopyEngine.Execute(
            plan,
            stage => stage.IsBundle
                ? AudioClipEditor.WriteBundleEditedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.StagedEdited, stage.Compression)
                : AudioClipEditor.WriteStandaloneEditedCopy(stage.StagedBackup, plan.Target.PathId, spec, stage.StagedEdited),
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
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
        };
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
            stage => stage.IsBundle
                ? AnimationClipEditor.WriteBundleEditedCopy(stage.FullSource, stage.SerializedEntryName, plan.Target.PathId, spec, stage.StagedEdited, stage.Compression)
                : AnimationClipEditor.WriteStandaloneEditedCopy(stage.StagedBackup, plan.Target.PathId, spec, stage.StagedEdited),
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
            plan.EffectiveCompression,
            outcome.CatalogUpdate)
        {
            ReEncryptedProfileId = outcome.ReEncryptedProfileId,
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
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
                string.Create(CultureInfo.InvariantCulture, $"[Batch {i + 1}/{batch.AppliedOperationCount}] {op.Summary}"));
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
            StagedCatalogUpdate = outcome.StagedCatalogUpdate
        };
    }

    public static TextAssetEditCopyResult CreateVerifiedTextAssetEditedCopy(
        string sourceFilePath,
        string? serializedEntryName,
        long pathId,
        string replacementFilePath,
        string destinationRootDirectory,
        CancellationToken cancellationToken = default,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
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
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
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
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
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
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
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
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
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
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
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
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC,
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
        UnityFsCompressionMode compression,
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

    private static byte[] ReadBoundedReplacement(string fullReplacement)
    {
        if (!File.Exists(fullReplacement))
        {
            throw new FileNotFoundException($"Replacement file not found: '{fullReplacement}'.", fullReplacement);
        }

        using var replacementStream = File.Open(fullReplacement, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (replacementStream.Length > MaxTextAssetEditBytes)
        {
            throw new NotSupportedException("Replacement file must be at most 128 MiB.");
        }
        var replacementBytes = new byte[checked((int)replacementStream.Length)];
        replacementStream.ReadExactly(replacementBytes);
        return replacementBytes;
    }
}
