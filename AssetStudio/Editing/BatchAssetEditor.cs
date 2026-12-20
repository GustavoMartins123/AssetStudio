#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.Editing;

public closed record BatchEditOperation(string? SerializedEntryName, long PathId);

public sealed record BatchTextAssetEdit(
    string? SerializedEntryName,
    long PathId,
    byte[] ReplacementBytes) : BatchEditOperation(SerializedEntryName, PathId)
{
    public string? ReplacementFilePath { get; init; }

    public static BatchTextAssetEdit FromFile(string? serializedEntryName, long pathId, string replacementFilePath)
    {
        if (string.IsNullOrWhiteSpace(replacementFilePath))
        {
            throw new ArgumentException("Replacement file path is required.", nameof(replacementFilePath));
        }

        string fullPath = Path.GetFullPath(replacementFilePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Replacement TextAsset file not found: '{fullPath}'.", fullPath);
        }

        return new BatchTextAssetEdit(serializedEntryName, pathId, Array.Empty<byte>())
        {
            ReplacementFilePath = fullPath
        };
    }

    internal long ResolvePayloadLength() =>
        !string.IsNullOrWhiteSpace(ReplacementFilePath)
            ? new FileInfo(ReplacementFilePath).Length
            : ReplacementBytes.LongLength;

    internal Stream OpenPayloadStream() =>
        !string.IsNullOrWhiteSpace(ReplacementFilePath)
            ? new FileStream(ReplacementFilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan)
            : new ReadOnlyMemoryStream(ReplacementBytes);
}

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
/// legacy or modern standalone Unity SerializedFile or UnityFS/UnityWeb/UnityRaw bundle (plaintext or encrypted
/// with a reversible <see cref="DecryptionProfile"/>) in a single repack/re-encryption pass.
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

        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string defaultResSName = Path.GetFileName(outputPath) + ".resS";
        string defaultResourceName = DeriveDefaultStandaloneResourceName(outputPath);

        var stagingDir = Directory.CreateTempSubdirectory("AssetStudioBatch-");
        try
        {
            int tempStep = 0;
            var workingSidecarFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var modifiedSidecarOrder = new List<string>();
            var modifiedSidecarSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var summaries = new List<BatchOperationSummary>(operations.Count);
            var verifications = new Dictionary<(string Entry, long PathId), VerificationTarget>();

            string? ResolveStandaloneSidecarFile(string sidecarName)
            {
                string fileOnly = Path.GetFileName(sidecarName);
                if (workingSidecarFiles.TryGetValue(fileOnly, out string? staged))
                {
                    return staged;
                }

                string candidate = Path.Combine(sourceDir, fileOnly);
                return File.Exists(candidate) ? candidate : null;
            }

            string AllocateStandaloneSidecarFile(string _) =>
                AllocateTempFile(stagingDir.FullName, ref tempStep, "res");

            void StoreStandaloneSidecarFile(string sidecarName, string? stagedFilePath)
            {
                string fileOnly = Path.GetFileName(sidecarName);
                if (workingSidecarFiles.TryGetValue(fileOnly, out string? previous)
                    && !string.Equals(previous, stagedFilePath, SafePathValidator.PathComparison))
                {
                    TryDeleteFileQuietly(previous);
                }

                if (string.IsNullOrEmpty(stagedFilePath) || new FileInfo(stagedFilePath).Length == 0)
                {
                    if (!string.IsNullOrEmpty(stagedFilePath))
                    {
                        TryDeleteFileQuietly(stagedFilePath);
                    }
                    workingSidecarFiles.Remove(fileOnly);
                    if (modifiedSidecarSet.Remove(fileOnly))
                    {
                        modifiedSidecarOrder.Remove(fileOnly);
                    }
                    return;
                }

                workingSidecarFiles[fileOnly] = stagedFilePath;
                if (modifiedSidecarSet.Add(fileOnly))
                {
                    modifiedSidecarOrder.Add(fileOnly);
                }
            }

            string currentSerializedFile = sourcePath;
            bool ownsCurrentSerialized = false;

            for (int i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                string nextSerializedFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");

                ApplySingleOperationToFile(
                    currentSerializedFile,
                    nextSerializedFile,
                    op,
                    bundleEntryName: null,
                    stagingDirectory: stagingDir.FullName,
                    resolveSidecarFile: ResolveStandaloneSidecarFile,
                    allocateSidecarFile: AllocateStandaloneSidecarFile,
                    storeSidecarFile: StoreStandaloneSidecarFile,
                    defaultResSFileName: defaultResSName,
                    defaultResourceFileName: defaultResourceName,
                    out var summary,
                    out var verification,
                    archive: null,
                    cancellationToken: default);

                if (ownsCurrentSerialized)
                {
                    TryDeleteFileQuietly(currentSerializedFile);
                }
                currentSerializedFile = nextSerializedFile;
                ownsCurrentSerialized = true;

                summaries.Add(summary);
                verifications[(string.Empty, op.PathId)] = verification;
            }

            var writtenSidecars = WriteVerifiedStandaloneCopyFromFiles(
                outputPath,
                currentSerializedFile,
                modifiedSidecarOrder.Select(name => (name, workingSidecarFiles[name])),
                () => VerifyBatchOnDisk(outputPath, isBundle: false, verifications.Values));

            return new BatchEditResult(
                OutputFilePath: outputPath,
                AppliedOperationCount: summaries.Count,
                ModifiedEntryCount: 1 + writtenSidecars.Count,
                SidecarPaths: writtenSidecars,
                BundleRepackResult: null,
                AppliedOperations: summaries);
        }
        finally
        {
            TryDeleteDirectoryQuietly(stagingDir);
        }
    }

    internal static List<string> WriteVerifiedStandaloneCopy(string outputPath, byte[] serialized,
        IEnumerable<(string Name, byte[] Bytes)> sidecars, Action verify)
    {
        string directory = Path.GetDirectoryName(outputPath)!;
        HashSet<string> destinations = [with(StringComparer.OrdinalIgnoreCase), outputPath];
        var pending = new List<(string Path, byte[] Bytes)>();
        foreach (var (name, bytes) in sidecars)
        {
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or "..")
                throw new InvalidDataException($"Invalid standalone sidecar name '{name}'.");
            string path = Path.Combine(directory, name);
            if (!destinations.Add(path) || File.Exists(path) || Directory.Exists(path))
                throw new IOException($"Sidecar output already exists or collides: '{path}'.");
            pending.Add((path, bytes));
        }

        List<string> written = [with(capacity: pending.Count + 1)];
        try
        {
            foreach (var (path, bytes) in pending)
            {
                TextAssetEditor.WriteNewFile(path, bytes);
                written.Add(path);
            }
            TextAssetEditor.WriteNewFile(outputPath, serialized);
            written.Add(outputPath);
            verify();
            written.RemoveAt(written.Count - 1);
            return written;
        }
        catch (Exception failure)
        {
            // Delete only files whose exclusive rename succeeded, never an output
            // created by another writer between preflight and publication.
            List<Exception>? failures = null;
            for (int i = written.Count - 1; i >= 0; i--)
            {
                try { File.Delete(written[i]); }
                catch (Exception cleanup) { (failures ??= [failure]).Add(cleanup); }
            }
            if (failures != null) throw new AggregateException("Standalone edit rollback failed.", failures);
            throw;
        }
    }

    private static List<string> WriteVerifiedStandaloneCopyFromFiles(
        string outputPath,
        string stagedSerializedPath,
        IEnumerable<(string Name, string StagedFilePath)> sidecars,
        Action verify,
        CancellationToken cancellationToken = default)
    {
        string directory = Path.GetDirectoryName(outputPath)!;
        HashSet<string> destinations = [with(StringComparer.OrdinalIgnoreCase), outputPath];
        var pending = new List<(string DestPath, string StagedPath)>();
        foreach (var (name, stagedPath) in sidecars)
        {
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or "..")
                throw new InvalidDataException($"Invalid standalone sidecar name '{name}'.");
            string path = Path.Combine(directory, name);
            if (!destinations.Add(path) || File.Exists(path) || Directory.Exists(path))
                throw new IOException($"Sidecar output already exists or collides: '{path}'.");
            pending.Add((path, stagedPath));
        }

        List<string> written = [with(capacity: pending.Count + 1)];
        try
        {
            foreach (var (destPath, stagedPath) in pending)
            {
                CopyFileAtomicNew(stagedPath, destPath, cancellationToken);
                written.Add(destPath);
            }
            CopyFileAtomicNew(stagedSerializedPath, outputPath, cancellationToken);
            written.Add(outputPath);
            verify();
            written.RemoveAt(written.Count - 1);
            return written;
        }
        catch (Exception failure)
        {
            List<Exception>? failures = null;
            for (int i = written.Count - 1; i >= 0; i--)
            {
                try { File.Delete(written[i]); }
                catch (Exception cleanup) { (failures ??= [failure]).Add(cleanup); }
            }
            if (failures != null) throw new AggregateException("Standalone edit rollback failed.", failures);
            throw;
        }
    }

    public static BatchEditResult WriteBundleBatchEditedCopy(
        string sourceBundlePath,
        IReadOnlyList<BatchEditOperation> operations,
        string outputBundlePath,
        UnityFsCompressionMode compression,
        CancellationToken cancellationToken = default) =>
        WriteBundleBatchEditedCopy(
            sourceBundlePath,
            operations,
            outputBundlePath,
            (UnityFsCompressionMode?)compression,
            cancellationToken);

    public static BatchEditResult WriteBundleBatchEditedCopy(
        string sourceBundlePath,
        IReadOnlyList<BatchEditOperation> operations,
        string outputBundlePath,
        UnityFsCompressionMode? compression = null,
        CancellationToken cancellationToken = default)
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

        var stagingDir = Directory.CreateTempSubdirectory("AssetStudioBatch-");
        UnityFsRepackResult repack;
        try
        {
            repack = UnityFsEditEntries.RepackStreaming(
                sourceBundlePath,
                outputBundlePath,
                bundle =>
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
                        if (UnityFsEditEntries.IsSerializedNode(bundle, node))
                        {
                            serializedNodes.Add(node);
                        }
                        else
                        {
                            sidecarPathByFileName.TryAdd(node.path, node.path);
                            sidecarPathByFileName.TryAdd(Path.GetFileName(node.path), node.path);
                        }
                    }

                    int tempStep = 0;
                    var workingEntryFiles = new Dictionary<string, string>(StringComparer.Ordinal);
                    var modifiedEntrySet = new HashSet<string>(StringComparer.Ordinal);
                    var addedEntrySet = new HashSet<string>(StringComparer.Ordinal);
                    var addedEntryOrder = new List<string>();
                    var sidecarEntrySet = new HashSet<string>(StringComparer.Ordinal);
                    var removedResources = new HashSet<string>(StringComparer.Ordinal);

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
                        if (!UnityFsEditEntries.IsSerializedNode(bundle, target))
                        {
                            throw new InvalidDataException($"Bundle entry '{trimmed}' is not marked as serialized.");
                        }
                        return target.path;
                    }

                    string? ResolveBundleSidecarFile(string requestedSidecarName)
                    {
                        string fileOnly = Path.GetFileName(requestedSidecarName);
                        if (sidecarPathByFileName.TryGetValue(requestedSidecarName, out string? exactPath)
                            && workingEntryFiles.TryGetValue(exactPath, out string? exactStaged))
                        {
                            return removedResources.Contains(exactPath) ? null : exactStaged;
                        }
                        if (sidecarPathByFileName.TryGetValue(fileOnly, out string? mappedPath)
                            && workingEntryFiles.TryGetValue(mappedPath, out string? mappedStaged))
                        {
                            return removedResources.Contains(mappedPath) ? null : mappedStaged;
                        }

                        var resourceNode = UnityFsEditEntries.FindResource(bundle, requestedSidecarName);
                        if (resourceNode == null || removedResources.Contains(resourceNode.path))
                        {
                            return null;
                        }

                        string extractedPath = AllocateTempFile(stagingDir.FullName, ref tempStep, "res");
                        UnityFsEditEntries.ExtractEntryToFile(bundle, resourceNode, extractedPath, overwrite: false, cancellationToken);
                        workingEntryFiles[resourceNode.path] = extractedPath;
                        sidecarPathByFileName[resourceNode.path] = resourceNode.path;
                        sidecarPathByFileName[Path.GetFileName(resourceNode.path)] = resourceNode.path;
                        return extractedPath;
                    }

                    string AllocateBundleSidecarFile(string _) =>
                        AllocateTempFile(stagingDir.FullName, ref tempStep, "res");

                    void StoreBundleSidecarFile(string resolvedSidecarName, string? stagedFilePath)
                    {
                        string fileOnly = Path.GetFileName(resolvedSidecarName);
                        string entryPath;

                        if (sidecarPathByFileName.TryGetValue(resolvedSidecarName, out string? exactExisting))
                        {
                            entryPath = exactExisting;
                        }
                        else if (sidecarPathByFileName.TryGetValue(fileOnly, out string? byFileExisting))
                        {
                            entryPath = byFileExisting;
                        }
                        else
                        {
                            entryPath = fileOnly;
                        }

                        StoreResolvedSidecarFile(entryPath, stagedFilePath);
                    }

                    void StoreResolvedSidecarFile(string entryPath, string? stagedFilePath)
                    {
                        if (string.IsNullOrEmpty(stagedFilePath))
                        {
                            return;
                        }

                        if (!nodesByPath.ContainsKey(entryPath) && addedEntrySet.Add(entryPath))
                            addedEntryOrder.Add(entryPath);
                        if (workingEntryFiles.TryGetValue(entryPath, out string? previous)
                            && !string.Equals(previous, stagedFilePath, SafePathValidator.PathComparison))
                        {
                            TryDeleteFileQuietly(previous);
                        }
                        workingEntryFiles[entryPath] = stagedFilePath;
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
                        cancellationToken.ThrowIfCancellationRequested();
                        var op = operations[i];
                        string entryName = ResolveSerializedEntry(op.SerializedEntryName);
                        if (!workingEntryFiles.TryGetValue(entryName, out string? currentEntryFile))
                        {
                            var node = nodesByPath[entryName];
                            currentEntryFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");
                            UnityFsEditEntries.ExtractEntryToFile(bundle, node, currentEntryFile, overwrite: false, cancellationToken);
                            workingEntryFiles[entryName] = currentEntryFile;
                        }

                        MeshStreamingResourceArchive? archive = null;
                        if (op is BatchMeshEdit)
                        {
                            var activeWorkingFiles = new Dictionary<string, string>(workingEntryFiles.Count, StringComparer.Ordinal);
                            foreach (var kv in workingEntryFiles)
                            {
                                if (!removedResources.Contains(kv.Key))
                                {
                                    activeWorkingFiles[kv.Key] = kv.Value;
                                }
                            }
                            archive = MeshResourceRepacker.BundleStreamResolver(bundle, entryName, activeWorkingFiles, removedResources);
                        }

                        string nextEntryFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");
                        ApplySingleOperationToFile(
                            currentEntryFile,
                            nextEntryFile,
                            op,
                            bundleEntryName: entryName,
                            stagingDirectory: stagingDir.FullName,
                            resolveSidecarFile: ResolveBundleSidecarFile,
                            allocateSidecarFile: AllocateBundleSidecarFile,
                            storeSidecarFile: archive == null ? StoreBundleSidecarFile : StoreResolvedSidecarFile,
                            defaultResSFileName: entryName + ".resS",
                            defaultResourceFileName: entryName + ".resource",
                            out var summary,
                            out var verification,
                            archive,
                            cancellationToken);

                        if (archive != null)
                        {
                            foreach (var relocation in archive.Relocations)
                            {
                                string key = relocation.EntryPath;
                                if (relocation.RemovesUnusedResource)
                                {
                                    removedResources.Add(key);
                                    if (workingEntryFiles.Remove(key, out string? removedPath))
                                    {
                                        TryDeleteFileQuietly(removedPath);
                                    }
                                    if (sidecarEntrySet.Remove(key)) sidecarEntryPaths.Remove(key);
                                }
                                else
                                {
                                    string relocPath = relocation.StagedFilePath
                                        ?? throw new InvalidDataException($"Missing staged relocation file for '{key}'.");
                                    if (workingEntryFiles.TryGetValue(key, out string? previousReloc)
                                        && !string.Equals(previousReloc, relocPath, SafePathValidator.PathComparison))
                                    {
                                        TryDeleteFileQuietly(previousReloc);
                                    }
                                    workingEntryFiles[key] = relocPath;
                                    removedResources.Remove(key);
                                }
                                modifiedEntrySet.Add(key);
                            }
                        }

                        TryDeleteFileQuietly(currentEntryFile);
                        workingEntryFiles[entryName] = nextEntryFile;
                        modifiedEntrySet.Add(entryName);
                        summaries.Add(summary);
                        verifications[(entryName, op.PathId)] = verification;
                    }

                    var mutations = new List<UnityFsStreamEntryMutation>(modifiedEntrySet.Count);
                    foreach (var node in bundle.DirectoryNodes)
                    {
                        if (modifiedEntrySet.Contains(node.path))
                        {
                            mutations.Add(removedResources.Contains(node.path)
                                ? UnityFsStreamEntryMutation.RemoveUnusedResource(node.path)
                                : UnityFsStreamEntryMutation.FromFile(node.path, workingEntryFiles[node.path]));
                        }
                    }
                    foreach (string addedPath in addedEntryOrder)
                    {
                        if (modifiedEntrySet.Contains(addedPath) && !removedResources.Contains(addedPath))
                        {
                            mutations.Add(UnityFsStreamEntryMutation.FromFile(addedPath, workingEntryFiles[addedPath], flagsIfAdded: 0u));
                        }
                    }

                    modifiedEntryCount = mutations.Count;
                    return mutations;
                },
                compression,
                overwriteOutput: false,
                cancellationToken: cancellationToken);
        }
        finally
        {
            TryDeleteDirectoryQuietly(stagingDir);
        }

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
        float? ExpectedSampleRate = null,
        MeshEditor.VertexWriteProof? MeshProof = null);

    private static void ApplySingleOperationToFile(
        string currentSerializedPath,
        string outputSerializedPath,
        BatchEditOperation operation,
        string? bundleEntryName,
        string stagingDirectory,
        Func<string, string?> resolveSidecarFile,
        Func<string, string> allocateSidecarFile,
        Action<string, string?> storeSidecarFile,
        string defaultResSFileName,
        string defaultResourceFileName,
        out BatchOperationSummary summary,
        out VerificationTarget verification,
        MeshStreamingResourceArchive? archive,
        CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case BatchTextAssetEdit textOp:
                {
                    long payloadLength = textOp.ResolvePayloadLength();
                    using (var payloadStream = textOp.OpenPayloadStream())
                    {
                        TextAssetEditor.WriteEditedCopy(
                            currentSerializedPath,
                            textOp.PathId,
                            payloadStream,
                            outputSerializedPath,
                            cancellationToken);
                    }

                    summary = new BatchOperationSummary(
                        "TextAsset",
                        bundleEntryName,
                        textOp.PathId,
                        string.Create(CultureInfo.InvariantCulture, $"{payloadLength:N0} byte(s)"));
                    verification = new VerificationTarget(bundleEntryName, textOp);
                    return;
                }

            case BatchMaterialEdit matOp:
                {
                    MaterialEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        matOp.PathId,
                        matOp.Spec,
                        cancellationToken);
                    summary = new BatchOperationSummary(
                        "Material",
                        bundleEntryName,
                        matOp.PathId,
                        DescribeMaterialSpec(matOp.Spec));
                    verification = new VerificationTarget(bundleEntryName, matOp);
                    return;
                }

            case BatchMonoBehaviourEdit mbOp:
                {
                    MonoBehaviourFieldEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        mbOp.PathId,
                        mbOp.Patches,
                        mbOp.ExternalTypeTree,
                        cancellationToken);
                    summary = new BatchOperationSummary(
                        "MonoBehaviour",
                        bundleEntryName,
                        mbOp.PathId,
                        string.Create(CultureInfo.InvariantCulture, $"{mbOp.Patches.Count} field(s) patched"));
                    verification = new VerificationTarget(bundleEntryName, mbOp);
                    return;
                }

            case BatchTexture2DEdit texOp:
                {
                    Texture2DEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        texOp.PathId,
                        texOp.Spec,
                        bundleEntryName,
                        resolveSidecarFile,
                        allocateSidecarFile,
                        defaultResSFileName,
                        out bool wroteStreamed,
                        out string? resSName,
                        out string? updatedResSPath,
                        cancellationToken);

                    if (wroteStreamed && !string.IsNullOrEmpty(resSName) && !string.IsNullOrEmpty(updatedResSPath))
                    {
                        storeSidecarFile(resSName, updatedResSPath);
                    }

                    summary = new BatchOperationSummary(
                        "Texture2D",
                        bundleEntryName,
                        texOp.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{texOp.Spec.Width}x{texOp.Spec.Height} {texOp.Spec.Format}, {texOp.Spec.MipCount} mip(s), streamed={wroteStreamed}"));
                    verification = new VerificationTarget(bundleEntryName, texOp, ExpectedStreamed: wroteStreamed);
                    return;
                }

            case BatchMeshEdit meshOp:
                {
                    string meshStageDir = Path.Combine(stagingDirectory, $"mesh_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(meshStageDir);
                    MeshEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        meshOp.PathId,
                        meshOp.Spec,
                        bundleEntryName,
                        resolveSidecarFile,
                        meshStageDir,
                        defaultResSFileName,
                        out var meshProof,
                        out bool wroteStreamed,
                        out var plan,
                        archive,
                        cancellationToken);

                    foreach (var sidecar in plan.Sidecars)
                    {
                        if (sidecar.RemovesUnusedResource)
                        {
                            if (archive != null) archive.Relocations.Add(sidecar);
                            else storeSidecarFile(sidecar.EntryPath, null);
                        }
                        else
                        {
                            storeSidecarFile(sidecar.EntryPath, sidecar.StagedFilePath);
                        }
                    }

                    summary = new BatchOperationSummary(
                        "Mesh",
                        bundleEntryName,
                        meshOp.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{meshOp.Spec.VertexCount:N0} verts, {meshOp.Spec.Indices.Length / 3:N0} tris, {meshOp.Spec.SubMeshes.Length} submesh(es), streamed={wroteStreamed}"));
                    verification = new VerificationTarget(bundleEntryName, meshOp, ExpectedStreamed: wroteStreamed, MeshProof: meshProof);
                    return;
                }

            case BatchAudioClipEdit audioOp:
                {
                    AudioClipEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        audioOp.PathId,
                        audioOp.Spec,
                        bundleEntryName,
                        resolveSidecarFile,
                        allocateSidecarFile,
                        defaultResourceFileName,
                        out bool wroteStreamed,
                        out string? resourceName,
                        out string? updatedResourcePath,
                        cancellationToken);

                    if (wroteStreamed && !string.IsNullOrEmpty(resourceName) && !string.IsNullOrEmpty(updatedResourcePath))
                    {
                        storeSidecarFile(resourceName, updatedResourcePath);
                    }

                    string audioSummary = audioOp.Spec.SupportsUnity5Plus
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $"{audioOp.Spec.Channels}ch {audioOp.Spec.Frequency} Hz {audioOp.Spec.LengthSeconds:F2}s ({audioOp.Spec.CompressionFormat}), streamed={wroteStreamed}")
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"legacy {audioOp.Spec.LegacyPayloadLength:N0} byte(s) ({audioOp.Spec.LegacySoundType?.ToString() ?? "auto"}), streamed={wroteStreamed}");

                    summary = new BatchOperationSummary(
                        "AudioClip",
                        bundleEntryName,
                        audioOp.PathId,
                        audioSummary);
                    verification = new VerificationTarget(bundleEntryName, audioOp, ExpectedStreamed: wroteStreamed);
                    return;
                }

            case BatchAnimationClipEdit animOp:
                {
                    AnimationClipEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        animOp.PathId,
                        animOp.Spec,
                        out string clipName,
                        out float sampleRate,
                        out float durationSeconds,
                        cancellationToken);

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
                    return;
                }

            case BatchTransformEdit transformOp:
                {
                    TransformGameObjectEditor.PatchTransformSingleObjectFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        transformOp.PathId,
                        transformOp.Spec,
                        overwriteOutput: true,
                        cancellationToken: cancellationToken);

                    summary = new BatchOperationSummary(
                        "Transform",
                        bundleEntryName,
                        transformOp.PathId,
                        TransformGameObjectEditor.DescribeTransformSpec(transformOp.Spec));
                    verification = new VerificationTarget(bundleEntryName, transformOp);
                    return;
                }

            case BatchGameObjectEdit gameObjectOp:
                {
                    TransformGameObjectEditor.PatchGameObjectSingleObjectFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        gameObjectOp.PathId,
                        gameObjectOp.Spec,
                        overwriteOutput: true,
                        cancellationToken: cancellationToken);

                    summary = new BatchOperationSummary(
                        "GameObject",
                        bundleEntryName,
                        gameObjectOp.PathId,
                        TransformGameObjectEditor.DescribeGameObjectSpec(gameObjectOp.Spec));
                    verification = new VerificationTarget(bundleEntryName, gameObjectOp);
                    return;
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
            SerializedFile sf = MeshEditor.ResolveVerificationFile(am, outputPath, isBundle ? target.SerializedEntryName : null);
            long pathId = target.Operation.PathId;

            switch (target.Operation)
            {
                case BatchTextAssetEdit textOp:
                    {
                        var text = sf.Objects.OfType<TextAsset>().SingleOrDefault(t => t.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited TextAsset PathID {pathId} not found during batch read-back verification.");
                        using var expected = textOp.OpenPayloadStream();
                        if (!StreamMatchesBytes(expected, text.m_Script))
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
                        var texProfile = UnityFormatProfile.FromSerializedFile(sf);
                        bool mipMatches = texProfile.HasTextureMipCount
                            ? tex.m_MipCount == texOp.Spec.MipCount
                            : tex.m_MipMap == (texOp.Spec.MipCount > 1);
                        if (tex.m_Width != texOp.Spec.Width
                            || tex.m_Height != texOp.Spec.Height
                            || tex.m_TextureFormat != texOp.Spec.Format
                            || !mipMatches)
                        {
                            throw new InvalidDataException($"Edited Texture2D PathID {pathId} header metadata failed batch read-back verification.");
                        }
                        using var expectedPixels = new ReadOnlyMemoryStream(texOp.Spec.ImageData);
                        if (!ResourceMatchesStream(tex.image_data, expectedPixels))
                        {
                            throw new InvalidDataException($"Edited Texture2D PathID {pathId} pixel payload failed batch read-back verification.");
                        }
                        break;
                    }

                case BatchMeshEdit meshOp:
                    {
                        var mesh = sf.Objects.OfType<Mesh>().SingleOrDefault(m => m.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited Mesh PathID {pathId} not found during batch read-back verification.");
                        MeshEditor.VerifyReadBack(mesh, meshOp.Spec, target.MeshProof);
                        break;
                    }

                case BatchAudioClipEdit audioOp:
                    {
                        var clip = sf.Objects.OfType<AudioClip>().SingleOrDefault(a => a.m_PathID == pathId)
                            ?? throw new InvalidDataException($"Edited AudioClip PathID {pathId} not found during batch read-back verification.");
                        bool isLegacyAudio = clip.version is { Length: > 0 } && clip.version[0] < 5;
                        if (isLegacyAudio)
                        {
                            if (clip.m_Size != audioOp.Spec.LegacyPayloadLength
                                || (audioOp.Spec.LegacySoundType.HasValue && clip.m_Type != audioOp.Spec.LegacySoundType.Value)
                                || (audioOp.Spec.LegacyAudioFormat.HasValue && clip.m_Format != audioOp.Spec.LegacyAudioFormat.Value))
                            {
                                throw new InvalidDataException($"Edited AudioClip PathID {pathId} legacy metadata failed batch read-back verification.");
                            }
                        }
                        else if (clip.m_Channels != audioOp.Spec.Channels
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
                        using var expectedAudio = isLegacyAudio
                            ? audioOp.Spec.OpenLegacyPayloadStream()
                            : audioOp.Spec.OpenPayloadStream();
                        if (!ResourceMatchesStream(clip.m_AudioData, expectedAudio))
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
                    if (!string.IsNullOrWhiteSpace(textOp.ReplacementFilePath))
                    {
                        if (!File.Exists(textOp.ReplacementFilePath))
                        {
                            throw new FileNotFoundException(
                                $"TextAsset operation at index {i} references missing file '{textOp.ReplacementFilePath}'.",
                                textOp.ReplacementFilePath);
                        }
                    }
                    else if (textOp.ReplacementBytes == null)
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

    private static bool StreamMatchesBytes(Stream expectedStream, byte[] actualBytes)
    {
        if (expectedStream.CanSeek && expectedStream.Length != actualBytes.LongLength)
        {
            return false;
        }

        const int chunkSize = UnityFsBundleRepacker.DefaultChunkSize;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            int offset = 0;
            while (true)
            {
                int read = expectedStream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    return offset == actualBytes.Length;
                }
                if (offset + read > actualBytes.Length)
                {
                    return false;
                }
                if (!buffer.AsSpan(0, read).SequenceEqual(actualBytes.AsSpan(offset, read)))
                {
                    return false;
                }
                offset += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool ResourceMatchesStream(ResourceReader actualResource, Stream expectedStream)
    {
        using var session = actualResource.OpenReadSession();
        if (expectedStream.CanSeek && session.Size != expectedStream.Length)
        {
            return false;
        }

        const int chunkSize = UnityFsBundleRepacker.DefaultChunkSize;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * chunkSize);
        try
        {
            long offset = 0;
            while (offset < session.Size)
            {
                int toRead = (int)Math.Min(chunkSize, session.Size - offset);
                int expectedRead = 0;
                while (expectedRead < toRead)
                {
                    int r = expectedStream.Read(buffer, expectedRead, toRead - expectedRead);
                    if (r <= 0)
                    {
                        return false;
                    }
                    expectedRead += r;
                }

                if (session.ReadSegment(offset, buffer, chunkSize, toRead) != toRead)
                {
                    return false;
                }

                if (!buffer.AsSpan(0, toRead).SequenceEqual(buffer.AsSpan(chunkSize, toRead)))
                {
                    return false;
                }

                offset += toRead;
            }

            return expectedStream.ReadByte() < 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string AllocateTempFile(string directory, ref int counter, string prefix) =>
        Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{prefix}_{++counter:D6}.tmp"));

    private static void CopyFileAtomicNew(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        string destDir = Path.GetDirectoryName(destinationPath)!;
        string tempPath = Path.Combine(destDir, Path.GetRandomFileName());
        try
        {
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
            using (var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
            {
                StreamCopyHelper.CopyPooled(src, dst, cancellationToken);
                dst.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: false);
        }
        finally
        {
            TryDeleteFileQuietly(tempPath);
        }
    }

    private static void TryDeleteFileQuietly(string path)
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
        }
    }

    private static void TryDeleteDirectoryQuietly(DirectoryInfo dir)
    {
        try
        {
            if (dir.Exists)
            {
                dir.Delete(recursive: true);
            }
        }
        catch
        {
        }
    }
}
