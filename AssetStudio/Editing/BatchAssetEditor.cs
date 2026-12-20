#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

public abstract record BatchEditOperation(string? SerializedEntryName, long PathId);

public sealed record BatchTextAssetEdit(
    string? SerializedEntryName,
    long PathId,
    byte[] ReplacementBytes) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchMaterialEdit(
    string? SerializedEntryName,
    long PathId,
    MaterialEditSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchMonoBehaviourEdit(
    string? SerializedEntryName,
    long PathId,
    IReadOnlyList<MonoBehaviourFieldPatch> Patches,
    TypeTree? ExternalTypeTree = null) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchTexture2DEdit(
    string? SerializedEntryName,
    long PathId,
    Texture2DReplacementSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchMeshEdit(
    string? SerializedEntryName,
    long PathId,
    MeshReplacementSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchAudioClipEdit(
    string? SerializedEntryName,
    long PathId,
    AudioClipReplacementSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchAnimationClipEdit(
    string? SerializedEntryName,
    long PathId,
    AnimationClipReplacementSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchTransformEdit(
    string? SerializedEntryName,
    long PathId,
    TransformEditSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchGameObjectEdit(
    string? SerializedEntryName,
    long PathId,
    GameObjectEditSpec Spec) : BatchEditOperation(SerializedEntryName, PathId);

public sealed record BatchOperationSummary(
    string AssetType,
    string? SerializedEntryName,
    long PathId,
    string Summary);

public sealed record BatchEditResult(
    string OutputFilePath,
    int AppliedOperationCount,
    int ModifiedEntryCount,
    IReadOnlyList<string> SidecarPaths,
    UnityFsRepackResult? BundleRepackResult,
    IReadOnlyList<BatchOperationSummary> AppliedOperations);

/// <summary>
/// Verified multi-asset batch editing engine that applies heterogeneous asset edits across a
/// standalone Unity SerializedFile (formats 22/23) or UnityFS bundle (plaintext or encrypted with
/// a reversible <see cref="DecryptionProfile"/>) in a single repack/re-encryption pass.
/// </summary>
public static class BatchAssetEditor
{
    public static BatchEditResult WriteStandaloneBatchEditedCopy(
        string sourcePath,
        IReadOnlyList<BatchEditOperation> operations,
        string outputPath)
    {
        ValidateOperations(operations);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Source file not found: '{sourcePath}'.", sourcePath);
        }
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        byte[] currentBytes = ReadBoundedFile(sourcePath);
        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;
        string defaultResSName = Path.GetFileName(outputPath) + ".resS";
        string defaultResourceName = DeriveDefaultStandaloneResourceName(outputPath);

        var workingSidecars = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var modifiedSidecarOrder = new List<string>();
        var modifiedSidecarSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var summaries = new List<BatchOperationSummary>(operations.Count);
        var verifications = new Dictionary<(string Entry, long PathId), VerificationTarget>();

        byte[]? ResolveStandaloneSidecar(string sidecarName)
        {
            string fileOnly = Path.GetFileName(sidecarName);
            if (workingSidecars.TryGetValue(fileOnly, out var cached))
            {
                return cached;
            }

            string candidate = Path.Combine(sourceDir, fileOnly);
            if (!File.Exists(candidate))
            {
                return null;
            }

            byte[] loaded = ReadBoundedFile(candidate);
            workingSidecars[fileOnly] = loaded;
            return loaded;
        }

        void StoreStandaloneSidecar(string sidecarName, byte[] updatedBytes)
        {
            string fileOnly = Path.GetFileName(sidecarName);
            workingSidecars[fileOnly] = updatedBytes;
            if (updatedBytes.Length == 0)
            {
                if (modifiedSidecarSet.Remove(fileOnly)) modifiedSidecarOrder.Remove(fileOnly);
                return;
            }
            if (modifiedSidecarSet.Add(fileOnly))
            {
                modifiedSidecarOrder.Add(fileOnly);
            }
        }

        for (int i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            currentBytes = ApplySingleOperation(
                currentBytes,
                op,
                bundleEntryName: null,
                resolveSidecar: ResolveStandaloneSidecar,
                storeSidecar: StoreStandaloneSidecar,
                defaultResSFileName: defaultResSName,
                defaultResourceFileName: defaultResourceName,
                out var summary,
                out var verification);

            summaries.Add(summary);
            verifications[(string.Empty, op.PathId)] = verification;
        }

        var sidecarDestPaths = new List<string>(modifiedSidecarOrder.Count);
        foreach (string sidecarFile in modifiedSidecarOrder)
        {
            string destPath = Path.Combine(outputDir, sidecarFile);
            if (File.Exists(destPath))
            {
                throw new IOException($"Sidecar output already exists: '{destPath}'.");
            }
            sidecarDestPaths.Add(destPath);
        }

        var writtenSidecars = new List<string>(sidecarDestPaths.Count);
        try
        {
            for (int i = 0; i < modifiedSidecarOrder.Count; i++)
            {
                string sidecarFile = modifiedSidecarOrder[i];
                string destPath = sidecarDestPaths[i];
                TextAssetEditor.WriteNewFile(destPath, workingSidecars[sidecarFile]);
                writtenSidecars.Add(destPath);
            }

            TextAssetEditor.WriteNewFile(outputPath, currentBytes);
            VerifyBatchOnDisk(outputPath, isBundle: false, verifications.Values);
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            foreach (string sidecar in writtenSidecars)
            {
                try { if (File.Exists(sidecar)) File.Delete(sidecar); } catch { }
            }
            throw;
        }

        return new BatchEditResult(
            OutputFilePath: outputPath,
            AppliedOperationCount: summaries.Count,
            ModifiedEntryCount: 1 + writtenSidecars.Count,
            SidecarPaths: writtenSidecars,
            BundleRepackResult: null,
            AppliedOperations: summaries);
    }

    public static BatchEditResult WriteBundleBatchEditedCopy(
        string sourceBundlePath,
        IReadOnlyList<BatchEditOperation> operations,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC)
    {
        ValidateOperations(operations);
        if (string.IsNullOrWhiteSpace(sourceBundlePath))
        {
            throw new ArgumentException("Source bundle path is required.", nameof(sourceBundlePath));
        }
        if (string.IsNullOrWhiteSpace(outputBundlePath))
        {
            throw new ArgumentException("Output bundle path is required.", nameof(outputBundlePath));
        }

        sourceBundlePath = Path.GetFullPath(sourceBundlePath);
        outputBundlePath = Path.GetFullPath(outputBundlePath);
        if (!File.Exists(sourceBundlePath))
        {
            throw new FileNotFoundException($"Source bundle not found: '{sourceBundlePath}'.", sourceBundlePath);
        }

        var summaries = new List<BatchOperationSummary>(operations.Count);
        var verifications = new Dictionary<(string Entry, long PathId), VerificationTarget>();
        var sidecarEntryPaths = new List<string>();
        int modifiedEntryCount = 0;

        var repack = UnityFsBundleRepacker.RepackBundle(
            sourceBundlePath,
            outputBundlePath,
            (bundle, payload) =>
            {
                summaries.Clear();
                verifications.Clear();
                sidecarEntryPaths.Clear();

                var nodesByPath = new Dictionary<string, BundleFile.Node>(bundle.DirectoryNodes.Count, StringComparer.Ordinal);
                var serializedNodes = new List<BundleFile.Node>();
                var sidecarPathByFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var node in bundle.DirectoryNodes)
                {
                    nodesByPath[node.path] = node;
                    if ((node.flags & 4) != 0)
                    {
                        serializedNodes.Add(node);
                    }
                    else
                    {
                        sidecarPathByFileName.TryAdd(node.path, node.path);
                        sidecarPathByFileName.TryAdd(Path.GetFileName(node.path), node.path);
                    }
                }

                var workingEntries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var modifiedEntrySet = new HashSet<string>(StringComparer.Ordinal);
                var addedEntrySet = new HashSet<string>(StringComparer.Ordinal);
                var addedEntryOrder = new List<string>();
                var sidecarEntrySet = new HashSet<string>(StringComparer.Ordinal);
                var removedResources = new HashSet<string>(StringComparer.Ordinal);

                bool hasStreamableOps = operations.Any(static op =>
                    op is BatchTexture2DEdit or BatchMeshEdit or BatchAudioClipEdit);
                if (hasStreamableOps)
                {
                    foreach (var node in bundle.DirectoryNodes)
                    {
                        if ((node.flags & 4) == 0)
                        {
                            workingEntries[node.path] = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                        }
                    }
                }

                string ResolveSerializedEntry(string? requestedEntry)
                {
                    if (string.IsNullOrWhiteSpace(requestedEntry))
                    {
                        if (serializedNodes.Count == 1)
                        {
                            return serializedNodes[0].path;
                        }

                        throw new InvalidDataException(
                            $"Bundle contains {serializedNodes.Count} serialized entries; specify an explicit SerializedEntryName for each batch operation.");
                    }

                    string trimmed = requestedEntry.Trim();
                    if (!nodesByPath.TryGetValue(trimmed, out var target))
                    {
                        throw new InvalidDataException($"No UnityFS entry named '{trimmed}'.");
                    }
                    if ((target.flags & 4) == 0)
                    {
                        throw new InvalidDataException($"UnityFS entry '{trimmed}' is not marked as serialized.");
                    }
                    return target.path;
                }

                byte[]? ResolveBundleSidecar(string requestedSidecarName)
                {
                    string fileOnly = Path.GetFileName(requestedSidecarName);

                    if (sidecarPathByFileName.TryGetValue(requestedSidecarName, out var exactPath)
                        && workingEntries.TryGetValue(exactPath, out var exactBytes))
                    {
                        return exactBytes;
                    }
                    if (sidecarPathByFileName.TryGetValue(fileOnly, out var mappedPath)
                        && workingEntries.TryGetValue(mappedPath, out var mappedBytes))
                    {
                        return mappedBytes;
                    }

                    return null;
                }

                void StoreBundleSidecar(string resolvedSidecarName, byte[] updatedBytes)
                {
                    string fileOnly = Path.GetFileName(resolvedSidecarName);
                    string entryPath;

                    if (sidecarPathByFileName.TryGetValue(resolvedSidecarName, out var exactExisting))
                    {
                        entryPath = exactExisting;
                    }
                    else if (sidecarPathByFileName.TryGetValue(fileOnly, out var byFileExisting))
                    {
                        entryPath = byFileExisting;
                    }
                    else
                    {
                        entryPath = fileOnly;
                    }

                    StoreResolvedSidecar(entryPath, updatedBytes);
                }

                void StoreResolvedSidecar(string entryPath, byte[] updatedBytes)
                {
                    if (!nodesByPath.ContainsKey(entryPath) && addedEntrySet.Add(entryPath))
                        addedEntryOrder.Add(entryPath);
                    workingEntries[entryPath] = updatedBytes;
                    removedResources.Remove(entryPath);
                    sidecarPathByFileName[entryPath] = entryPath;
                    sidecarPathByFileName[Path.GetFileName(entryPath)] = entryPath;
                    modifiedEntrySet.Add(entryPath);
                    if (sidecarEntrySet.Add(entryPath))
                    {
                        sidecarEntryPaths.Add(entryPath);
                    }
                }

                for (int i = 0; i < operations.Count; i++)
                {
                    var op = operations[i];
                    string entryName = ResolveSerializedEntry(op.SerializedEntryName);
                    if (!workingEntries.TryGetValue(entryName, out byte[]? currentEntryBytes))
                    {
                        var node = nodesByPath[entryName];
                        currentEntryBytes = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                        workingEntries[entryName] = currentEntryBytes;
                    }

                    var archive = op is BatchMeshEdit
                        ? MeshResourceRepacker.BundleResolver(bundle, payload, entryName, workingEntries)
                        : null;
                    byte[] updatedEntryBytes = ApplySingleOperation(
                        currentEntryBytes,
                        op,
                        bundleEntryName: entryName,
                        resolveSidecar: ResolveBundleSidecar,
                        storeSidecar: archive == null ? StoreBundleSidecar : StoreResolvedSidecar,
                        defaultResSFileName: entryName + ".resS",
                        defaultResourceFileName: entryName + ".resource",
                        out var summary,
                        out var verification,
                        archive);

                    if (archive != null)
                    {
                        foreach (var relocation in archive.Relocations)
                        {
                            string key = relocation.EntryPath;
                            if (relocation.RemovesUnusedResource)
                            {
                                removedResources.Add(key);
                                workingEntries[key] = Array.Empty<byte>();
                                if (sidecarEntrySet.Remove(key)) sidecarEntryPaths.Remove(key);
                            }
                            else workingEntries[key] = relocation.NewBytes;
                            modifiedEntrySet.Add(key);
                        }
                    }

                    workingEntries[entryName] = updatedEntryBytes;
                    modifiedEntrySet.Add(entryName);
                    summaries.Add(summary);
                    verifications[(entryName, op.PathId)] = verification;
                }

                var mutations = new List<UnityFsEntryMutation>(modifiedEntrySet.Count);
                foreach (var node in bundle.DirectoryNodes)
                {
                    if (modifiedEntrySet.Contains(node.path))
                    {
                        mutations.Add(removedResources.Contains(node.path)
                            ? UnityFsEntryMutation.RemoveUnusedResource(node.path)
                            : new UnityFsEntryMutation(node.path, workingEntries[node.path]));
                    }
                }
                foreach (string addedPath in addedEntryOrder)
                {
                    if (modifiedEntrySet.Contains(addedPath) && !removedResources.Contains(addedPath))
                    {
                        mutations.Add(new UnityFsEntryMutation(addedPath, workingEntries[addedPath], FlagsIfAdded: 0u));
                    }
                }

                modifiedEntryCount = mutations.Count;
                return mutations;
            },
            compression);

        try
        {
            VerifyBatchOnDisk(outputBundlePath, isBundle: true, verifications.Values);
        }
        catch
        {
            try { if (File.Exists(outputBundlePath)) File.Delete(outputBundlePath); } catch { }
            throw;
        }

        return new BatchEditResult(
            OutputFilePath: outputBundlePath,
            AppliedOperationCount: summaries.Count,
            ModifiedEntryCount: modifiedEntryCount,
            SidecarPaths: sidecarEntryPaths,
            BundleRepackResult: repack,
            AppliedOperations: summaries);
    }

    private sealed record VerificationTarget(
        string? SerializedEntryName,
        BatchEditOperation Operation,
        bool? ExpectedStreamed = null,
        string? ExpectedClipName = null,
        float? ExpectedSampleRate = null);

    private static byte[] ApplySingleOperation(
        byte[] currentSerializedBytes,
        BatchEditOperation operation,
        string? bundleEntryName,
        Func<string, byte[]?> resolveSidecar,
        Action<string, byte[]> storeSidecar,
        string defaultResSFileName,
        string defaultResourceFileName,
        out BatchOperationSummary summary,
        out VerificationTarget verification,
        MeshResourceArchive? archive = null)
    {
        switch (operation)
        {
            case BatchTextAssetEdit textOp:
                {
                    byte[] edited = TextAssetEditor.ReplacePayload(
                        currentSerializedBytes,
                        textOp.PathId,
                        textOp.ReplacementBytes);
                    summary = new BatchOperationSummary(
                        "TextAsset",
                        bundleEntryName,
                        textOp.PathId,
                        string.Create(CultureInfo.InvariantCulture, $"{textOp.ReplacementBytes.Length:N0} byte(s)"));
                    verification = new VerificationTarget(bundleEntryName, textOp);
                    return edited;
                }

            case BatchMaterialEdit matOp:
                {
                    byte[] edited = MaterialEditor.PatchSerializedFileBytes(
                        currentSerializedBytes,
                        matOp.PathId,
                        matOp.Spec);
                    summary = new BatchOperationSummary(
                        "Material",
                        bundleEntryName,
                        matOp.PathId,
                        DescribeMaterialSpec(matOp.Spec));
                    verification = new VerificationTarget(bundleEntryName, matOp);
                    return edited;
                }

            case BatchMonoBehaviourEdit mbOp:
                {
                    byte[] edited = MonoBehaviourFieldEditor.PatchSerializedFileBytes(
                        currentSerializedBytes,
                        mbOp.PathId,
                        mbOp.Patches,
                        mbOp.ExternalTypeTree);
                    summary = new BatchOperationSummary(
                        "MonoBehaviour",
                        bundleEntryName,
                        mbOp.PathId,
                        string.Create(CultureInfo.InvariantCulture, $"{mbOp.Patches.Count} field(s) patched"));
                    verification = new VerificationTarget(bundleEntryName, mbOp);
                    return edited;
                }

            case BatchTexture2DEdit texOp:
                {
                    byte[] edited = Texture2DEditor.PatchSerializedFileBytes(
                        currentSerializedBytes,
                        texOp.PathId,
                        texOp.Spec,
                        bundleEntryName,
                        resolveSidecar,
                        defaultResSFileName,
                        out bool wroteStreamed,
                        out string? resSName,
                        out byte[]? updatedResSBytes);

                    if (wroteStreamed && !string.IsNullOrEmpty(resSName) && updatedResSBytes != null)
                    {
                        storeSidecar(resSName, updatedResSBytes);
                    }

                    summary = new BatchOperationSummary(
                        "Texture2D",
                        bundleEntryName,
                        texOp.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{texOp.Spec.Width}x{texOp.Spec.Height} {texOp.Spec.Format}, {texOp.Spec.MipCount} mip(s), streamed={wroteStreamed}"));
                    verification = new VerificationTarget(bundleEntryName, texOp, ExpectedStreamed: wroteStreamed);
                    return edited;
                }

            case BatchMeshEdit meshOp:
                {
                    byte[] edited = MeshEditor.PatchSerializedFileBytes(
                        currentSerializedBytes,
                        meshOp.PathId,
                        meshOp.Spec,
                        bundleEntryName,
                        archive == null ? resolveSidecar : archive.Resolve,
                        defaultResSFileName,
                        out bool wroteStreamed,
                        out string? resSName,
                        out byte[]? updatedResSBytes,
                        archive);

                    if (!string.IsNullOrEmpty(resSName))
                    {
                        if (updatedResSBytes != null) storeSidecar(resSName, updatedResSBytes);
                        else if (!wroteStreamed && archive == null) storeSidecar(resSName, Array.Empty<byte>());
                        else throw new InvalidDataException($"Missing .resS contents for '{resSName}'.");
                    }

                    summary = new BatchOperationSummary(
                        "Mesh",
                        bundleEntryName,
                        meshOp.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{meshOp.Spec.VertexCount:N0} verts, {meshOp.Spec.Indices.Length / 3:N0} tris, {meshOp.Spec.SubMeshes.Length} submesh(es), streamed={wroteStreamed}"));
                    verification = new VerificationTarget(bundleEntryName, meshOp, ExpectedStreamed: wroteStreamed);
                    return edited;
                }

            case BatchAudioClipEdit audioOp:
                {
                    byte[] edited = AudioClipEditor.PatchSerializedFileBytes(
                        currentSerializedBytes,
                        audioOp.PathId,
                        audioOp.Spec,
                        bundleEntryName,
                        resolveSidecar,
                        defaultResourceFileName,
                        out bool wroteStreamed,
                        out string? resourceName,
                        out byte[]? updatedResourceBytes);

                    if (wroteStreamed && !string.IsNullOrEmpty(resourceName) && updatedResourceBytes != null)
                    {
                        storeSidecar(resourceName, updatedResourceBytes);
                    }

                    summary = new BatchOperationSummary(
                        "AudioClip",
                        bundleEntryName,
                        audioOp.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{audioOp.Spec.Channels}ch {audioOp.Spec.Frequency} Hz {audioOp.Spec.LengthSeconds:F2}s ({audioOp.Spec.CompressionFormat}), streamed={wroteStreamed}"));
                    verification = new VerificationTarget(bundleEntryName, audioOp, ExpectedStreamed: wroteStreamed);
                    return edited;
                }

            case BatchAnimationClipEdit animOp:
                {
                    byte[] edited = AnimationClipEditor.PatchSerializedFileBytes(
                        currentSerializedBytes,
                        animOp.PathId,
                        animOp.Spec,
                        out string clipName,
                        out float sampleRate,
                        out float durationSeconds);

                    summary = new BatchOperationSummary(
                        "AnimationClip",
                        bundleEntryName,
                        animOp.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"'{clipName}', {animOp.Spec.TotalCurveCount} curve(s), {sampleRate:F1} fps, {durationSeconds:F3}s"));
                    verification = new VerificationTarget(
                        bundleEntryName,
                        animOp,
                        ExpectedClipName: clipName,
                        ExpectedSampleRate: sampleRate);
                    return edited;
                }

            case BatchTransformEdit transformOp:
                {
                    byte[] edited = TransformGameObjectEditor.PatchTransformSerializedFileBytes(
                        currentSerializedBytes,
                        transformOp.PathId,
                        transformOp.Spec);

                    summary = new BatchOperationSummary(
                        "Transform",
                        bundleEntryName,
                        transformOp.PathId,
                        TransformGameObjectEditor.DescribeTransformSpec(transformOp.Spec));
                    verification = new VerificationTarget(bundleEntryName, transformOp);
                    return edited;
                }

            case BatchGameObjectEdit gameObjectOp:
                {
                    byte[] edited = TransformGameObjectEditor.PatchGameObjectSerializedFileBytes(
                        currentSerializedBytes,
                        gameObjectOp.PathId,
                        gameObjectOp.Spec);

                    summary = new BatchOperationSummary(
                        "GameObject",
                        bundleEntryName,
                        gameObjectOp.PathId,
                        TransformGameObjectEditor.DescribeGameObjectSpec(gameObjectOp.Spec));
                    verification = new VerificationTarget(bundleEntryName, gameObjectOp);
                    return edited;
                }

            default:
                throw new NotSupportedException($"Unsupported batch edit operation type '{operation.GetType().Name}'.");
        }
    }

    private static void VerifyBatchOnDisk(
        string outputPath,
        bool isBundle,
        IEnumerable<VerificationTarget> targets)
    {
        using var am = new AssetsManager();
        am.LoadFiles(outputPath);

        if (am.assetsFileList.Count == 0)
        {
            throw new InvalidDataException($"Batch edited output '{outputPath}' produced no readable serialized files during read-back verification.");
        }

        foreach (var target in targets)
        {
            SerializedFile sf = ResolveVerificationFile(am, isBundle, target.SerializedEntryName);
            long pathId = target.Operation.PathId;

            switch (target.Operation)
            {
                case BatchTextAssetEdit textOp:
                    {
                        var text = sf.Objects.OfType<TextAsset>().SingleOrDefault(t => t.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited TextAsset PathID {pathId} not found during batch read-back verification.");
                        if (!text.m_Script.AsSpan().SequenceEqual(textOp.ReplacementBytes))
                        {
                            throw new InvalidDataException($"Edited TextAsset PathID {pathId} payload failed batch read-back verification.");
                        }
                        break;
                    }

                case BatchMaterialEdit:
                    {
                        if (!sf.Objects.OfType<Material>().Any(m => m.m_PathID == pathId))
                        {
                            throw new InvalidDataException($"Edited Material PathID {pathId} not found during batch read-back verification.");
                        }
                        break;
                    }

                case BatchMonoBehaviourEdit:
                    {
                        if (!sf.Objects.OfType<MonoBehaviour>().Any(m => m.m_PathID == pathId))
                        {
                            throw new InvalidDataException($"Edited MonoBehaviour PathID {pathId} not found during batch read-back verification.");
                        }
                        break;
                    }

                case BatchTexture2DEdit texOp:
                    {
                        var tex = sf.Objects.OfType<Texture2D>().SingleOrDefault(t => t.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited Texture2D PathID {pathId} not found during batch read-back verification.");
                        if (tex.m_Width != texOp.Spec.Width
                            || tex.m_Height != texOp.Spec.Height
                            || tex.m_TextureFormat != texOp.Spec.Format
                            || tex.m_MipCount != texOp.Spec.MipCount)
                        {
                            throw new InvalidDataException($"Edited Texture2D PathID {pathId} header metadata failed batch read-back verification.");
                        }
                        byte[] readBack = tex.image_data.GetData();
                        if (!readBack.AsSpan().SequenceEqual(texOp.Spec.ImageData))
                        {
                            throw new InvalidDataException($"Edited Texture2D PathID {pathId} pixel payload failed batch read-back verification.");
                        }
                        break;
                    }

                case BatchMeshEdit meshOp:
                    {
                        var mesh = sf.Objects.OfType<Mesh>().SingleOrDefault(m => m.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited Mesh PathID {pathId} not found during batch read-back verification.");
                        mesh.EnsureProcessed();
                        if (mesh.m_VertexCount != meshOp.Spec.VertexCount
                            || mesh.m_SubMeshes.Length != meshOp.Spec.SubMeshes.Length
                            || mesh.m_Indices.Count != meshOp.Spec.Indices.Length
                            || mesh.m_Vertices == null
                            || mesh.m_Vertices.Length < meshOp.Spec.Positions.Length)
                        {
                            throw new InvalidDataException($"Edited Mesh PathID {pathId} geometry counts failed batch read-back verification.");
                        }
                        for (int i = 0; i < Math.Min(9, meshOp.Spec.Positions.Length); i++)
                        {
                            if (MathF.Abs(mesh.m_Vertices[i] - meshOp.Spec.Positions[i]) > 1e-4f)
                            {
                                throw new InvalidDataException($"Edited Mesh PathID {pathId} vertex verification failed at float index {i}.");
                            }
                        }
                        break;
                    }

                case BatchAudioClipEdit audioOp:
                    {
                        var clip = sf.Objects.OfType<AudioClip>().SingleOrDefault(a => a.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited AudioClip PathID {pathId} not found during batch read-back verification.");
                        if (clip.m_Channels != audioOp.Spec.Channels
                            || clip.m_Frequency != audioOp.Spec.Frequency
                            || clip.m_BitsPerSample != audioOp.Spec.BitsPerSample
                            || MathF.Abs(clip.m_Length - audioOp.Spec.LengthSeconds) > 1e-4f
                            || clip.m_CompressionFormat != audioOp.Spec.CompressionFormat)
                        {
                            throw new InvalidDataException($"Edited AudioClip PathID {pathId} metadata failed batch read-back verification.");
                        }
                        bool actualStreamed = !string.IsNullOrEmpty(clip.m_Source);
                        if (target.ExpectedStreamed.HasValue && actualStreamed != target.ExpectedStreamed.Value)
                        {
                            throw new InvalidDataException(
                                $"Edited AudioClip PathID {pathId} streaming state mismatch (expected streamed={target.ExpectedStreamed.Value}, actual={actualStreamed}).");
                        }
                        byte[] readBack = clip.m_AudioData.GetData();
                        if (!readBack.AsSpan().SequenceEqual(audioOp.Spec.PayloadBytes))
                        {
                            throw new InvalidDataException($"Edited AudioClip PathID {pathId} payload bytes failed batch read-back verification.");
                        }
                        break;
                    }

                case BatchAnimationClipEdit:
                    {
                        var clip = sf.Objects.OfType<AnimationClip>().SingleOrDefault(a => a.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited AnimationClip PathID {pathId} not found during batch read-back verification.");
                        if (target.ExpectedClipName != null
                            && !string.Equals(clip.m_Name ?? string.Empty, target.ExpectedClipName, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException($"Edited AnimationClip PathID {pathId} name failed batch read-back verification.");
                        }
                        if (target.ExpectedSampleRate.HasValue
                            && MathF.Abs(clip.m_SampleRate - target.ExpectedSampleRate.Value) > 1e-3f)
                        {
                            throw new InvalidDataException($"Edited AnimationClip PathID {pathId} sample rate failed batch read-back verification.");
                        }
                        if (sf.ObjectInfoDic.TryGetValue(pathId, out var info)
                            && info.serializedType?.m_Type is { m_Nodes.Count: > 0 } typeTree)
                        {
                            var reader = new ObjectReader(sf.reader, sf, info);
                            reader.Reset();
                            TypeTreeHelper.ReadType(typeTree, reader);
                            if (reader.Position - info.byteStart != info.byteSize)
                            {
                                throw new InvalidDataException(
                                    $"Edited AnimationClip PathID {pathId} TypeTree consumed {reader.Position - info.byteStart} of {info.byteSize} bytes.");
                            }
                        }
                        break;
                    }

                case BatchTransformEdit transformOp:
                    {
                        var transform = sf.Objects.OfType<Transform>().SingleOrDefault(t => t.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited Transform PathID {pathId} not found during batch read-back verification.");
                        TransformGameObjectEditor.VerifyTransformMatchesSpec(transform, transformOp.Spec, pathId);
                        break;
                    }

                case BatchGameObjectEdit gameObjectOp:
                    {
                        var go = sf.Objects.OfType<GameObject>().SingleOrDefault(g => g.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited GameObject PathID {pathId} not found during batch read-back verification.");
                        TransformGameObjectEditor.VerifyGameObjectMatchesSpec(go, gameObjectOp.Spec, pathId);
                        break;
                    }
            }
        }
    }

    private static SerializedFile ResolveVerificationFile(AssetsManager am, bool isBundle, string? serializedEntryName)
    {
        if (!isBundle || string.IsNullOrWhiteSpace(serializedEntryName))
        {
            return am.assetsFileList[0];
        }

        string fileOnly = Path.GetFileName(serializedEntryName);
        return am.assetsFileList.FirstOrDefault(sf =>
                string.Equals(sf.fileName, serializedEntryName, StringComparison.Ordinal)
                || string.Equals(sf.fileName, fileOnly, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Serialized entry '{serializedEntryName}' not found during batch read-back verification.");
    }

    private static void ValidateOperations(IReadOnlyList<BatchEditOperation> operations)
    {
        if (operations == null || operations.Count == 0)
        {
            throw new ArgumentException("At least one batch edit operation is required.", nameof(operations));
        }

        for (int i = 0; i < operations.Count; i++)
        {
            var op = operations[i]
                ?? throw new ArgumentException($"Batch edit operation at index {i} cannot be null.", nameof(operations));

            switch (op)
            {
                case BatchTextAssetEdit textOp:
                    if (textOp.ReplacementBytes == null)
                    {
                        throw new ArgumentException($"TextAsset operation at index {i} has null replacement bytes.", nameof(operations));
                    }
                    break;

                case BatchMaterialEdit matOp:
                    if (matOp.Spec == null)
                    {
                        throw new ArgumentException($"Material operation at index {i} has null spec.", nameof(operations));
                    }
                    break;

                case BatchMonoBehaviourEdit mbOp:
                    if (mbOp.Patches == null || mbOp.Patches.Count == 0)
                    {
                        throw new ArgumentException($"MonoBehaviour operation at index {i} requires at least one field patch.", nameof(operations));
                    }
                    break;

                case BatchTexture2DEdit texOp:
                    if (texOp.Spec == null)
                    {
                        throw new ArgumentException($"Texture2D operation at index {i} has null spec.", nameof(operations));
                    }
                    break;

                case BatchMeshEdit meshOp:
                    ValidateMeshSpec(meshOp.Spec, i);
                    break;

                case BatchAudioClipEdit audioOp:
                    if (audioOp.Spec == null)
                    {
                        throw new ArgumentException($"AudioClip operation at index {i} has null spec.", nameof(operations));
                    }
                    break;

                case BatchAnimationClipEdit animOp:
                    if (animOp.Spec == null)
                    {
                        throw new ArgumentException($"AnimationClip operation at index {i} has null spec.", nameof(operations));
                    }
                    break;

                case BatchTransformEdit transformOp:
                    if (transformOp.Spec == null)
                    {
                        throw new ArgumentException($"Transform operation at index {i} has null spec.", nameof(operations));
                    }
                    TransformGameObjectEditor.ValidateTransformSpec(transformOp.Spec);
                    break;

                case BatchGameObjectEdit gameObjectOp:
                    if (gameObjectOp.Spec == null)
                    {
                        throw new ArgumentException($"GameObject operation at index {i} has null spec.", nameof(operations));
                    }
                    TransformGameObjectEditor.ValidateGameObjectSpec(gameObjectOp.Spec);
                    break;

                default:
                    throw new NotSupportedException($"Unsupported batch edit operation type '{op.GetType().Name}'.");
            }
        }
    }

    private static void ValidateMeshSpec(MeshReplacementSpec? spec, int index)
    {
        if (spec == null)
        {
            throw new ArgumentException($"Mesh operation at index {index} has null spec.", "operations");
        }
        if (spec.VertexCount <= 0 || spec.Positions.Length != spec.VertexCount * 3)
        {
            throw new ArgumentException(
                $"Mesh operation at index {index} must have a positive vertex count and matching positions.",
                "operations");
        }
        if (spec.Indices.Length < 3 || spec.Indices.Length % 3 != 0)
        {
            throw new ArgumentException(
                $"Mesh operation at index {index} indices must be a non-empty multiple of 3.",
                "operations");
        }
        if (spec.SubMeshes.Length == 0)
        {
            throw new ArgumentException(
                $"Mesh operation at index {index} must define at least one SubMesh.",
                "operations");
        }
    }

    private static string DescribeMaterialSpec(MaterialEditSpec spec)
    {
        int changes = 0;
        changes += spec.Colors?.Count ?? 0;
        changes += spec.Floats?.Count ?? 0;
        changes += spec.Ints?.Count ?? 0;
        changes += spec.Textures?.Count ?? 0;
        changes += spec.RemoveProperties?.Count ?? 0;
        changes += spec.AddValidKeywords?.Count ?? 0;
        changes += spec.RemoveValidKeywords?.Count ?? 0;
        if (spec.ShaderPPtr.HasValue) changes++;
        if (spec.CustomRenderQueue.HasValue) changes++;
        if (spec.EnableInstancingVariants.HasValue) changes++;
        if (spec.DoubleSidedGI.HasValue) changes++;
        return string.Create(CultureInfo.InvariantCulture, $"{changes} property/state edit(s)");
    }

    private static string DeriveDefaultStandaloneResourceName(string outputPath)
    {
        string fileName = Path.GetFileName(outputPath);
        if (fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFileNameWithoutExtension(fileName) + ".resource";
        }
        return fileName + ".resource";
    }

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }
}
