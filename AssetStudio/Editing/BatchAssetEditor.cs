#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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

            var summaries = new BatchOperationSummary[operations.Count];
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

            var sidecarQueue = new BatchSidecarQueue(StringComparer.OrdinalIgnoreCase);
            var pendingObjects = new Dictionary<long, StagedObjectEntry>();
            var pendingTextChecks = new List<(long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)>();
            var pendingTransformChecks = new List<(long PathId, TransformEditSpec Spec)>();
            var pendingGameObjectChecks = new List<(long PathId, GameObjectEditSpec Spec)>();
            var typeBlobCache = new Dictionary<SerializedType, byte[]>();
            SingleObjectCabReader? activeReader = null;

            void EnsureReader()
            {
                if (activeReader == null)
                {
                    activeReader = SingleObjectCabReader.Open(currentSerializedFile);
                }
            }

            void FlushPendingNonMesh()
            {
                if (pendingObjects.Count == 0 && !sidecarQueue.HasPending)
                {
                    return;
                }

                activeReader?.Dispose();
                activeReader = null;

                sidecarQueue.FlushAll(
                    resolveSidecarFile: ResolveStandaloneSidecarFile,
                    allocateSidecarFile: AllocateStandaloneSidecarFile,
                    storeSidecarFile: StoreStandaloneSidecarFile,
                    normalizeKey: static k => Path.GetFileName(k));

                if (pendingObjects.Count > 0)
                {
                    var patchItems = new List<SerializedFileMultiObjectPatchItem>(pendingObjects.Count);
                    foreach (var kv in pendingObjects)
                    {
                        var entry = kv.Value;
                        patchItems.Add(new SerializedFileMultiObjectPatchItem(
                            kv.Key,
                            entry.ExpectedClassId,
                            entry.OpenStream));
                    }

                    var textChecksSnapshot = pendingTextChecks.Count > 0 ? pendingTextChecks.ToArray() : null;
                    var transformChecksSnapshot = pendingTransformChecks.Count > 0 ? pendingTransformChecks.ToArray() : null;
                    var goChecksSnapshot = pendingGameObjectChecks.Count > 0 ? pendingGameObjectChecks.ToArray() : null;
                    bool allowBigEndian = SingleObjectBatchPlanner.AllowBigEndianForFile(currentSerializedFile);
                    string nextSerializedFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");

                    SerializedFileObjectPatcher.PatchMultipleObjectsFile(
                        currentSerializedFile,
                        nextSerializedFile,
                        patchItems,
                        verifyEditedObjects: verifyCtx =>
                        {
                            if (textChecksSnapshot != null)
                            {
                                SingleObjectBatchPlanner.VerifyTextAssets(verifyCtx, textChecksSnapshot);
                            }
                            if (transformChecksSnapshot != null)
                            {
                                SingleObjectBatchPlanner.VerifyTransforms(verifyCtx, transformChecksSnapshot);
                            }
                            if (goChecksSnapshot != null)
                            {
                                SingleObjectBatchPlanner.VerifyGameObjects(verifyCtx, goChecksSnapshot);
                            }
                        },
                        overwriteOutput: true,
                        cancellationToken: default,
                        allowBigEndian: allowBigEndian);

                    if (ownsCurrentSerialized)
                    {
                        TryDeleteFileQuietly(currentSerializedFile);
                    }
                    currentSerializedFile = nextSerializedFile;
                    ownsCurrentSerialized = true;

                    foreach (var entry in pendingObjects.Values)
                    {
                        entry.CleanupTemp();
                    }
                    pendingObjects.Clear();
                    pendingTextChecks.Clear();
                    pendingTransformChecks.Clear();
                    pendingGameObjectChecks.Clear();
                    typeBlobCache.Clear();
                }
            }

            try
            {
                for (int i = 0; i < operations.Count; i++)
                {
                    var op = operations[i];
                    if (op is BatchMeshEdit)
                    {
                        FlushPendingNonMesh();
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
                            out var meshSummary,
                            out var meshVerification,
                            archive: null,
                            cancellationToken: default);

                        if (ownsCurrentSerialized)
                        {
                            TryDeleteFileQuietly(currentSerializedFile);
                        }
                        currentSerializedFile = nextSerializedFile;
                        ownsCurrentSerialized = true;
                        summaries[i] = meshSummary;
                        verifications[(string.Empty, op.PathId)] = meshVerification;
                        continue;
                    }

                    EnsureReader();
                    bool staged = SingleObjectBatchPlanner.TryStageOperation(
                        activeReader!,
                        op,
                        bundleEntryName: null,
                        entryKey: string.Empty,
                        defaultResSFileName: defaultResSName,
                        defaultResourceFileName: defaultResourceName,
                        stagingDirectory: stagingDir.FullName,
                        ref tempStep,
                        pendingObjects,
                        pendingTextChecks,
                        pendingTransformChecks,
                        pendingGameObjectChecks,
                        sidecarQueue,
                        typeBlobCache,
                        out var stagedSummary,
                        out var stagedVerification,
                        cancellationToken: default);

                    if (!staged)
                    {
                        FlushPendingNonMesh();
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
                            out stagedSummary,
                            out stagedVerification,
                            archive: null,
                            cancellationToken: default);

                        if (ownsCurrentSerialized)
                        {
                            TryDeleteFileQuietly(currentSerializedFile);
                        }
                        currentSerializedFile = nextSerializedFile;
                        ownsCurrentSerialized = true;
                    }

                    summaries[i] = stagedSummary;
                    verifications[(string.Empty, op.PathId)] = stagedVerification;
                }

                FlushPendingNonMesh();
            }
            finally
            {
                activeReader?.Dispose();
                foreach (var entry in pendingObjects.Values)
                {
                    entry.CleanupTemp();
                }
            }

            var writtenSidecars = WriteVerifiedStandaloneCopyFromFiles(
                outputPath,
                currentSerializedFile,
                modifiedSidecarOrder.Select(name => (name, workingSidecarFiles[name])),
                () => VerifyBatchOnDisk(outputPath, isBundle: false, verifications.Values));

            return new BatchEditResult(
                OutputFilePath: outputPath,
                AppliedOperationCount: summaries.Length,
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

                    string EnsureWorkingEntryFile(string entryName)
                    {
                        if (!workingEntryFiles.TryGetValue(entryName, out string? currentEntryFile))
                        {
                            var node = nodesByPath[entryName];
                            currentEntryFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");
                            UnityFsEditEntries.ExtractEntryToFile(bundle, node, currentEntryFile, overwrite: false, cancellationToken);
                            workingEntryFiles[entryName] = currentEntryFile;
                        }
                        return currentEntryFile;
                    }

                    var summaryArray = new BatchOperationSummary[operations.Count];
                    var sidecarQueue = new BatchSidecarQueue(StringComparer.OrdinalIgnoreCase);
                    var entryStates = new Dictionary<string, EntryBatchState>(StringComparer.Ordinal);
                    var entryStateOrder = new List<string>();
                    MeshStreamingResourceArchive? containerMeshArchive = null;

                    string ResolveSidecarKey(string requestedSidecarName)
                    {
                        string fileOnly = Path.GetFileName(requestedSidecarName);
                        if (sidecarPathByFileName.TryGetValue(requestedSidecarName, out string? exactExisting))
                        {
                            return exactExisting;
                        }
                        if (sidecarPathByFileName.TryGetValue(fileOnly, out string? mappedExisting))
                        {
                            return mappedExisting;
                        }
                        return fileOnly;
                    }

                    EntryBatchState GetOrCreateEntryState(string entryName)
                    {
                        if (!entryStates.TryGetValue(entryName, out var state))
                        {
                            string currentFile = EnsureWorkingEntryFile(entryName);
                            state = new EntryBatchState(entryName, SingleObjectCabReader.Open(currentFile));
                            entryStates[entryName] = state;
                            entryStateOrder.Add(entryName);
                        }
                        return state;
                    }

                    void FlushEntryStates()
                    {
                        if (entryStates.Count == 0 && !sidecarQueue.HasPending)
                        {
                            return;
                        }

                        for (int s = 0; s < entryStateOrder.Count; s++)
                        {
                            entryStates[entryStateOrder[s]].DisposeReader();
                        }

                        sidecarQueue.FlushAll(
                            resolveSidecarFile: ResolveBundleSidecarFile,
                            allocateSidecarFile: AllocateBundleSidecarFile,
                            storeSidecarFile: StoreBundleSidecarFile,
                            normalizeKey: ResolveSidecarKey);

                        for (int s = 0; s < entryStateOrder.Count; s++)
                        {
                            string entryName = entryStateOrder[s];
                            var state = entryStates[entryName];
                            if (state.PendingObjects.Count == 0)
                            {
                                continue;
                            }

                            string currentEntryFile = workingEntryFiles[entryName];
                            string nextEntryFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");
                            var patchItems = new List<SerializedFileMultiObjectPatchItem>(state.PendingObjects.Count);
                            foreach (var kv in state.PendingObjects)
                            {
                                patchItems.Add(new SerializedFileMultiObjectPatchItem(
                                    kv.Key,
                                    kv.Value.ExpectedClassId,
                                    kv.Value.OpenStream));
                            }

                            var textChecksSnapshot = state.PendingTextChecks.Count > 0 ? state.PendingTextChecks.ToArray() : null;
                            var transformChecksSnapshot = state.PendingTransformChecks.Count > 0 ? state.PendingTransformChecks.ToArray() : null;
                            var goChecksSnapshot = state.PendingGameObjectChecks.Count > 0 ? state.PendingGameObjectChecks.ToArray() : null;
                            bool allowBigEndian = SingleObjectBatchPlanner.AllowBigEndianForFile(currentEntryFile);

                            SerializedFileObjectPatcher.PatchMultipleObjectsFile(
                                currentEntryFile,
                                nextEntryFile,
                                patchItems,
                                verifyEditedObjects: verifyCtx =>
                                {
                                    if (textChecksSnapshot != null)
                                    {
                                        SingleObjectBatchPlanner.VerifyTextAssets(verifyCtx, textChecksSnapshot);
                                    }
                                    if (transformChecksSnapshot != null)
                                    {
                                        SingleObjectBatchPlanner.VerifyTransforms(verifyCtx, transformChecksSnapshot);
                                    }
                                    if (goChecksSnapshot != null)
                                    {
                                        SingleObjectBatchPlanner.VerifyGameObjects(verifyCtx, goChecksSnapshot);
                                    }
                                },
                                overwriteOutput: true,
                                cancellationToken: cancellationToken,
                                allowBigEndian: allowBigEndian);

                            TryDeleteFileQuietly(currentEntryFile);
                            workingEntryFiles[entryName] = nextEntryFile;
                            modifiedEntrySet.Add(entryName);
                            state.CleanupPending();
                        }

                        entryStates.Clear();
                        entryStateOrder.Clear();
                    }

                    try
                    {
                        for (int i = 0; i < operations.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var op = operations[i];
                            string entryName = ResolveSerializedEntry(op.SerializedEntryName);

                            if (op is BatchMeshEdit)
                            {
                                FlushEntryStates();
                                string currentEntryFile = EnsureWorkingEntryFile(entryName);

                                var activeWorkingFiles = new Dictionary<string, string>(workingEntryFiles.Count, StringComparer.Ordinal);
                                foreach (var kv in workingEntryFiles)
                                {
                                    if (!removedResources.Contains(kv.Key))
                                    {
                                        activeWorkingFiles[kv.Key] = kv.Value;
                                    }
                                }

                                if (containerMeshArchive == null)
                                {
                                    containerMeshArchive = MeshResourceRepacker.BundleStreamResolver(bundle, entryName, activeWorkingFiles, removedResources);
                                }
                                else
                                {
                                    containerMeshArchive.Relocations.Clear();
                                    containerMeshArchive.RefreshState(entryName, activeWorkingFiles, removedResources);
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
                                    storeSidecarFile: StoreResolvedSidecarFile,
                                    defaultResSFileName: entryName + ".resS",
                                    defaultResourceFileName: entryName + ".resource",
                                    out var meshSummary,
                                    out var meshVerification,
                                    containerMeshArchive,
                                    cancellationToken);

                                foreach (var relocation in containerMeshArchive.Relocations)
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
                                containerMeshArchive.Relocations.Clear();

                                TryDeleteFileQuietly(currentEntryFile);
                                workingEntryFiles[entryName] = nextEntryFile;
                                modifiedEntrySet.Add(entryName);
                                summaryArray[i] = meshSummary;
                                verifications[(entryName, op.PathId)] = meshVerification;
                                continue;
                            }

                            var state = GetOrCreateEntryState(entryName);
                            bool staged = SingleObjectBatchPlanner.TryStageOperation(
                                state.Reader!,
                                op,
                                bundleEntryName: entryName,
                                entryKey: entryName,
                                defaultResSFileName: entryName + ".resS",
                                defaultResourceFileName: entryName + ".resource",
                                stagingDirectory: stagingDir.FullName,
                                ref tempStep,
                                state.PendingObjects,
                                state.PendingTextChecks,
                                state.PendingTransformChecks,
                                state.PendingGameObjectChecks,
                                sidecarQueue,
                                state.TypeBlobCache,
                                out var stagedSummary,
                                out var stagedVerification,
                                cancellationToken);

                            if (!staged)
                            {
                                FlushEntryStates();
                                string currentEntryFile = EnsureWorkingEntryFile(entryName);
                                string nextEntryFile = AllocateTempFile(stagingDir.FullName, ref tempStep, "cab");
                                ApplySingleOperationToFile(
                                    currentEntryFile,
                                    nextEntryFile,
                                    op,
                                    bundleEntryName: entryName,
                                    stagingDirectory: stagingDir.FullName,
                                    resolveSidecarFile: ResolveBundleSidecarFile,
                                    allocateSidecarFile: AllocateBundleSidecarFile,
                                    storeSidecarFile: StoreBundleSidecarFile,
                                    defaultResSFileName: entryName + ".resS",
                                    defaultResourceFileName: entryName + ".resource",
                                    out stagedSummary,
                                    out stagedVerification,
                                    archive: null,
                                    cancellationToken);

                                TryDeleteFileQuietly(currentEntryFile);
                                workingEntryFiles[entryName] = nextEntryFile;
                                modifiedEntrySet.Add(entryName);
                            }

                            summaryArray[i] = stagedSummary;
                            verifications[(entryName, op.PathId)] = stagedVerification;
                        }

                        FlushEntryStates();
                    }
                    finally
                    {
                        for (int s = 0; s < entryStateOrder.Count; s++)
                        {
                            var state = entryStates[entryStateOrder[s]];
                            state.DisposeReader();
                            state.CleanupPending();
                        }
                    }

                    summaries.AddRange(summaryArray);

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

    private sealed class EntryBatchState : IDisposable
    {
        public EntryBatchState(string entryName, SingleObjectCabReader reader)
        {
            EntryName = entryName;
            Reader = reader;
        }

        public string EntryName { get; }
        public SingleObjectCabReader? Reader { get; private set; }
        public Dictionary<long, StagedObjectEntry> PendingObjects { get; } = new();
        public List<(long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)> PendingTextChecks { get; } = new();
        public List<(long PathId, TransformEditSpec Spec)> PendingTransformChecks { get; } = new();
        public List<(long PathId, GameObjectEditSpec Spec)> PendingGameObjectChecks { get; } = new();
        public Dictionary<SerializedType, byte[]> TypeBlobCache { get; } = new();

        public void DisposeReader()
        {
            Reader?.Dispose();
            Reader = null;
        }

        public void CleanupPending()
        {
            foreach (var entry in PendingObjects.Values)
            {
                entry.CleanupTemp();
            }
            PendingObjects.Clear();
            PendingTextChecks.Clear();
            PendingTransformChecks.Clear();
            PendingGameObjectChecks.Clear();
            TypeBlobCache.Clear();
        }

        public void Dispose()
        {
            DisposeReader();
            CleanupPending();
        }
    }

    internal sealed record VerificationTarget(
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
        using var am = new AssetsManager { InstanceLogger = new DummyLogger() };
        am.LoadFiles(outputPath);

        if (am.assetsFileList.Count == 0)
        {
            throw new InvalidDataException($"Batch edited output '{outputPath}' produced no readable serialized files during read-back verification.");
        }

        var fileCache = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        var objectIndexes = new Dictionary<SerializedFile, Dictionary<long, Object>>();

        SerializedFile GetFile(string? entryName)
        {
            string key = entryName ?? string.Empty;
            if (!fileCache.TryGetValue(key, out var sf))
            {
                sf = MeshEditor.ResolveVerificationFile(am, outputPath, isBundle ? entryName : null);
                fileCache[key] = sf;
            }
            return sf;
        }

        Dictionary<long, Object> GetObjectIndex(SerializedFile sf)
        {
            if (!objectIndexes.TryGetValue(sf, out var index))
            {
                if (sf.ObjectsDic.Count == sf.Objects.Count && sf.Objects.Count > 0)
                {
                    index = sf.ObjectsDic;
                }
                else
                {
                    index = new Dictionary<long, Object>(sf.Objects.Count);
                    for (int i = 0; i < sf.Objects.Count; i++)
                    {
                        var obj = sf.Objects[i];
                        index[obj.m_PathID] = obj;
                    }
                }
                objectIndexes[sf] = index;
            }
            return index;
        }

        foreach (var target in targets)
        {
            SerializedFile sf = GetFile(target.SerializedEntryName);
            var objectsByPathId = GetObjectIndex(sf);
            long pathId = target.Operation.PathId;

            switch (target.Operation)
            {
                case BatchTextAssetEdit textOp:
                    {
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not TextAsset text)
                        {
                            throw new InvalidDataException($"Edited TextAsset PathID {pathId} not found during batch read-back verification.");
                        }
                        using var expected = textOp.OpenPayloadStream();
                        if (!StreamMatchesBytes(expected, text.m_Script))
                        {
                            throw new InvalidDataException($"Edited TextAsset PathID {pathId} payload failed batch read-back verification.");
                        }
                        break;
                    }

                case BatchMaterialEdit:
                    {
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not Material)
                        {
                            throw new InvalidDataException($"Edited Material PathID {pathId} not found during batch read-back verification.");
                        }
                        break;
                    }

                case BatchMonoBehaviourEdit:
                    {
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not MonoBehaviour)
                        {
                            throw new InvalidDataException($"Edited MonoBehaviour PathID {pathId} not found during batch read-back verification.");
                        }
                        break;
                    }

                case BatchTexture2DEdit texOp:
                    {
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not Texture2D tex)
                        {
                            throw new InvalidDataException($"Edited Texture2D PathID {pathId} not found during batch read-back verification.");
                        }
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
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not Mesh mesh)
                        {
                            throw new InvalidDataException($"Edited Mesh PathID {pathId} not found during batch read-back verification.");
                        }
                        MeshEditor.VerifyReadBack(mesh, meshOp.Spec, target.MeshProof);
                        break;
                    }

                case BatchAudioClipEdit audioOp:
                    {
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not AudioClip clip)
                        {
                            throw new InvalidDataException($"Edited AudioClip PathID {pathId} not found during batch read-back verification.");
                        }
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
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not AnimationClip clip)
                        {
                            throw new InvalidDataException($"Edited AnimationClip PathID {pathId} not found during batch read-back verification.");
                        }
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
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not Transform transform)
                        {
                            throw new InvalidDataException($"Edited Transform PathID {pathId} not found during batch read-back verification.");
                        }
                        TransformGameObjectEditor.VerifyTransformMatchesSpec(transform, transformOp.Spec, pathId);
                        break;
                    }

                case BatchGameObjectEdit gameObjectOp:
                    {
                        if (!objectsByPathId.TryGetValue(pathId, out var obj) || obj is not GameObject go)
                        {
                            throw new InvalidDataException($"Edited GameObject PathID {pathId} not found during batch read-back verification.");
                        }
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

    internal static string DescribeMaterialSpec(MaterialEditSpec spec)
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

internal sealed class SingleObjectCabReader : IDisposable
{
    private readonly AssetsManager _manager;
    private readonly FileReader _reader;

    private SingleObjectCabReader(AssetsManager manager, FileStream stream, FileReader reader, SerializedFile serializedFile)
    {
        _manager = manager;
        Stream = stream;
        _reader = reader;
        SerializedFile = serializedFile;
        Profile = UnityFormatProfile.FromSerializedFile(serializedFile);
    }

    public FileStream Stream { get; }
    public SerializedFile SerializedFile { get; }
    public UnityFormatProfile Profile { get; }

    public static SingleObjectCabReader Open(string filePath)
    {
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan);
        var manager = new AssetsManager();
        FileReader? reader = null;
        try
        {
            reader = FileReader.OpenPlain(filePath, fs);
            var sf = new SerializedFile(reader, manager, requireKnownFormat: true);
            return new SingleObjectCabReader(manager, fs, reader, sf);
        }
        catch
        {
            reader?.Dispose();
            fs.Dispose();
            manager.Clear(resetSharedState: false);
            throw;
        }
    }

    public byte[] ReadObjectBytes(ObjectInfo info)
    {
        int size = checked((int)info.byteSize);
        byte[] bytes = new byte[size];
        Stream.Position = info.byteStart;
        Stream.ReadExactly(bytes);
        return bytes;
    }

    public void Dispose()
    {
        _reader.Dispose();
        Stream.Dispose();
        _manager.Clear(resetSharedState: false);
    }
}

internal sealed class StagedObjectEntry
{
    public StagedObjectEntry(ClassIDType expectedClassId, byte[]? bytes, string? stagedFilePath)
    {
        ExpectedClassId = expectedClassId;
        Bytes = bytes;
        StagedFilePath = stagedFilePath;
    }

    public ClassIDType ExpectedClassId { get; }
    public byte[]? Bytes { get; set; }
    public string? StagedFilePath { get; set; }

    public Stream OpenStream() =>
        StagedFilePath != null
            ? new FileStream(StagedFilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan)
            : new ReadOnlyMemoryStream(Bytes!);

    public byte[] ReadBytes()
    {
        if (Bytes != null)
        {
            return Bytes;
        }
        return File.ReadAllBytes(StagedFilePath!);
    }

    public void ReplaceWithBytes(byte[] newBytes)
    {
        CleanupTemp();
        Bytes = newBytes;
    }

    public void ReplaceWithFile(string newFilePath)
    {
        CleanupTemp();
        Bytes = null;
        StagedFilePath = newFilePath;
    }

    public void CleanupTemp()
    {
        if (StagedFilePath != null)
        {
            try
            {
                if (File.Exists(StagedFilePath))
                {
                    File.Delete(StagedFilePath);
                }
            }
            catch
            {
            }
            StagedFilePath = null;
        }
    }
}

internal sealed class BatchSidecarQueue
{
    private sealed record QueuedItem(
        (string EntryKey, long PathId) TargetKey,
        ExternalResourceBatchOperation Operation,
        Action<ExternalResourceDescriptor> ApplyDescriptor);

    private readonly StringComparer _keyComparer;
    private readonly Dictionary<string, List<QueuedItem>> _queues;
    private readonly Dictionary<(string EntryKey, long PathId), string> _ownerByTarget = new();

    public BatchSidecarQueue(StringComparer keyComparer)
    {
        _keyComparer = keyComparer;
        _queues = new Dictionary<string, List<QueuedItem>>(keyComparer);
    }

    public bool HasPending => _ownerByTarget.Count > 0;

    public void EnqueueOrReplace(
        string sidecarKey,
        (string EntryKey, long PathId) targetKey,
        ExternalResourceBatchOperation operation,
        Action<ExternalResourceDescriptor> applyDescriptor)
    {
        RemoveForTarget(targetKey);
        if (!_queues.TryGetValue(sidecarKey, out var list))
        {
            list = new List<QueuedItem>();
            _queues[sidecarKey] = list;
        }
        list.Add(new QueuedItem(targetKey, operation, applyDescriptor));
        _ownerByTarget[targetKey] = sidecarKey;
    }

    public void RemoveForTarget((string EntryKey, long PathId) targetKey)
    {
        if (!_ownerByTarget.Remove(targetKey, out string? existingSidecar))
        {
            return;
        }
        if (_queues.TryGetValue(existingSidecar, out var list))
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].TargetKey == targetKey)
                {
                    list.RemoveAt(i);
                }
            }
            if (list.Count == 0)
            {
                _queues.Remove(existingSidecar);
            }
        }
    }

    public void FlushAll(
        Func<string, string?> resolveSidecarFile,
        Func<string, string> allocateSidecarFile,
        Action<string, string?> storeSidecarFile,
        Func<string, string> normalizeKey)
    {
        if (_queues.Count == 0)
        {
            return;
        }

        // Coalesce entries whose normalized keys resolve to the same physical sidecar node.
        var groupedByNormalized = new Dictionary<string, List<QueuedItem>>(_keyComparer);
        foreach (var (rawKey, items) in _queues)
        {
            if (items.Count == 0)
            {
                continue;
            }
            string normalized = normalizeKey(rawKey);
            if (!groupedByNormalized.TryGetValue(normalized, out var dest))
            {
                dest = new List<QueuedItem>(items.Count);
                groupedByNormalized[normalized] = dest;
            }
            dest.AddRange(items);
        }

        foreach (var (sidecarKey, items) in groupedByNormalized)
        {
            var ops = new ExternalResourceBatchOperation[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                ops[i] = items[i].Operation;
            }

            string? existingSource = resolveSidecarFile(sidecarKey);
            string outputPath = allocateSidecarFile(sidecarKey);
            var batchResult = ExternalResourceStreamPatcher.PatchResourceBatch(
                existingSource,
                outputPath,
                ops,
                overwriteOutput: true,
                maxOffset: long.MaxValue);

            storeSidecarFile(sidecarKey, batchResult.OutputResourcePath);
            for (int i = 0; i < items.Count; i++)
            {
                items[i].ApplyDescriptor(batchResult.Descriptors[i]);
            }
        }

        _queues.Clear();
        _ownerByTarget.Clear();
    }
}

internal static class MiniSerializedFileBuilder
{
    private const uint TypeTreeDataMagic = 0x7474686Du;
    private static readonly byte[] ZeroHash16 = new byte[16];

    internal readonly record struct BuiltMiniFile(
        byte[] FileBytes,
        long DataOffset,
        long ObjectOffsetFieldPos,
        bool Uses64BitOffset,
        bool IsBigEndian);

    public static bool CanBuild(SerializedFile sf, ObjectInfo target)
    {
        if (sf.HasMismatchedSharedTreeVersion || target.serializedType == null)
        {
            return false;
        }

        var format = sf.header.m_Version;
        return format is (>= SerializedFileFormatVersion.RefactorTypeData and <= SerializedFileFormatVersion.LargeFilesSupport)
            or SerializedFileFormatVersion.ExtractableTypeTree
            or SerializedFileFormatVersion.SharedTypeTreesFormat26
            or SerializedFileFormatVersion.SharedTypeTrees;
    }

    public static BuiltMiniFile BuildSingleObject(
        SerializedFile sf,
        ObjectInfo target,
        byte[] objectBytes,
        bool includeRefTypes,
        Dictionary<SerializedType, byte[]> serializedTypeCache)
    {
        var format = sf.header.m_Version;
        bool isBigEndian = sf.header.m_Endianess != 0;
        bool uses64BitHeader = format >= SerializedFileFormatVersion.LargeFilesSupport;
        bool uses64BitOffset = uses64BitHeader;
        int headerSize = uses64BitHeader ? 48 : 20;

        using var metaMs = new MemoryStream(512);
        EndianWriteHelper.WriteNullTerminatedUtf8(metaMs, sf.unityVersion ?? "2022.3.0f1");
        EndianWriteHelper.WriteInt32(metaMs, (int)sf.m_TargetPlatform, isBigEndian);
        metaMs.WriteByte(sf.IsTypeTreeEnabled ? (byte)1 : (byte)0);

        EndianWriteHelper.WriteInt32(metaMs, 1, isBigEndian);
        byte[] targetTypeBytes = GetOrSerializeType(target.serializedType!, sf, isRefType: false, isBigEndian, serializedTypeCache);
        metaMs.Write(targetTypeBytes, 0, targetTypeBytes.Length);

        EndianWriteHelper.WriteInt32(metaMs, 1, isBigEndian);
        EndianWriteHelper.WriteAlign4(metaMs);
        EndianWriteHelper.WriteInt64(metaMs, target.m_PathID, isBigEndian);

        long objectOffsetFieldRelPos = metaMs.Position;
        long relByteStart = uses64BitOffset ? 0L : (target.byteStart & 7L);
        if (uses64BitOffset)
        {
            EndianWriteHelper.WriteInt64(metaMs, relByteStart, isBigEndian);
        }
        else
        {
            EndianWriteHelper.WriteUInt32(metaMs, checked((uint)relByteStart), isBigEndian);
        }
        EndianWriteHelper.WriteUInt32(metaMs, checked((uint)objectBytes.Length), isBigEndian);
        EndianWriteHelper.WriteInt32(metaMs, 0, isBigEndian);
        if (format == SerializedFileFormatVersion.RefactoredClassId)
        {
            metaMs.WriteByte(target.stripped);
        }

        EndianWriteHelper.WriteInt32(metaMs, 0, isBigEndian); // m_ScriptTypes
        EndianWriteHelper.WriteInt32(metaMs, 0, isBigEndian); // m_Externals

        if (format >= SerializedFileFormatVersion.SupportsRefObject)
        {
            if (includeRefTypes && sf.m_RefTypes is { Count: > 0 } refTypes)
            {
                EndianWriteHelper.WriteInt32(metaMs, refTypes.Count, isBigEndian);
                for (int i = 0; i < refTypes.Count; i++)
                {
                    byte[] refBytes = GetOrSerializeType(refTypes[i], sf, isRefType: true, isBigEndian, serializedTypeCache);
                    metaMs.Write(refBytes, 0, refBytes.Length);
                }
            }
            else
            {
                EndianWriteHelper.WriteInt32(metaMs, 0, isBigEndian);
            }
        }

        if (format is SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees)
        {
            EndianWriteHelper.WriteInt32(metaMs, 0, isBigEndian);
        }

        metaMs.WriteByte(0); // userInformation = ""

        uint metadataSize = checked((uint)metaMs.Length);
        long dataOffset = SerializedFileObjectPatcher.Align64(headerSize + metadataSize, 16);
        long totalFileSize = checked(dataOffset + relByteStart + objectBytes.Length);

        byte[] fileBytes = new byte[checked((int)totalFileSize)];
        var headerSpan = fileBytes.AsSpan(0, headerSize);
        if (uses64BitHeader)
        {
            BinaryPrimitives.WriteUInt32BigEndian(headerSpan.Slice(8, 4), (uint)format);
            fileBytes[16] = sf.header.m_Endianess;
            BinaryPrimitives.WriteUInt32BigEndian(headerSpan.Slice(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(headerSpan.Slice(24, 8), totalFileSize);
            BinaryPrimitives.WriteInt64BigEndian(headerSpan.Slice(32, 8), dataOffset);
            BinaryPrimitives.WriteInt64BigEndian(headerSpan.Slice(40, 8), sf.header.m_Unknown);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(headerSpan.Slice(0, 4), metadataSize);
            BinaryPrimitives.WriteUInt32BigEndian(headerSpan.Slice(4, 4), checked((uint)totalFileSize));
            BinaryPrimitives.WriteUInt32BigEndian(headerSpan.Slice(8, 4), (uint)format);
            BinaryPrimitives.WriteUInt32BigEndian(headerSpan.Slice(12, 4), checked((uint)dataOffset));
            fileBytes[16] = sf.header.m_Endianess;
        }

        metaMs.TryGetBuffer(out ArraySegment<byte> metaSegment);
        metaSegment.AsSpan().CopyTo(fileBytes.AsSpan(headerSize));
        objectBytes.CopyTo(fileBytes.AsSpan(checked((int)(dataOffset + relByteStart))));

        return new BuiltMiniFile(
            fileBytes,
            dataOffset,
            headerSize + objectOffsetFieldRelPos,
            uses64BitOffset,
            isBigEndian);
    }

    public static byte[] ExtractPatchedObjectBytes(BuiltMiniFile built, byte[] editedMiniCab)
    {
        var span = editedMiniCab.AsSpan(checked((int)built.ObjectOffsetFieldPos));
        long relOffset;
        uint byteSize;
        if (built.Uses64BitOffset)
        {
            relOffset = built.IsBigEndian
                ? BinaryPrimitives.ReadInt64BigEndian(span[..8])
                : BinaryPrimitives.ReadInt64LittleEndian(span[..8]);
            byteSize = built.IsBigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4));
        }
        else
        {
            relOffset = built.IsBigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(span[..4])
                : BinaryPrimitives.ReadUInt32LittleEndian(span[..4]);
            byteSize = built.IsBigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
        }

        return editedMiniCab.AsSpan(checked((int)(built.DataOffset + relOffset)), checked((int)byteSize)).ToArray();
    }

    private static byte[] GetOrSerializeType(
        SerializedType type,
        SerializedFile sf,
        bool isRefType,
        bool isBigEndian,
        Dictionary<SerializedType, byte[]> cache)
    {
        if (!isRefType && cache.TryGetValue(type, out byte[]? cached))
        {
            return cached;
        }

        var format = sf.header.m_Version;
        using var ms = new MemoryStream(256);
        EndianWriteHelper.WriteInt32(ms, type.classID, isBigEndian);
        ms.WriteByte(type.m_IsStrippedType ? (byte)1 : (byte)0);
        EndianWriteHelper.WriteInt16(ms, type.m_ScriptTypeIndex, isBigEndian);

        if (isRefType && type.m_ScriptTypeIndex >= 0)
        {
            WriteFixedHash16(ms, type.m_ScriptID);
        }
        else if (type.classID == 114)
        {
            WriteFixedHash16(ms, type.m_ScriptID);
        }
        WriteFixedHash16(ms, type.m_OldTypeHash);

        if (sf.IsTypeTreeEnabled)
        {
            if (format >= SerializedFileFormatVersion.ExtractableTypeTree)
            {
                WriteFixedHash16(ms, type.m_TypeTreeHash);
                WriteTthmBlock(ms, type.m_Type, format, isBigEndian);
            }
            else
            {
                var treeToWrite = type.m_Type ?? new TypeTree { m_Nodes = [] };
                TypeTreeSerializer.WriteTypeTree(ms, treeToWrite, format, isBigEndian);
            }

            if (format >= SerializedFileFormatVersion.StoresTypeDependencies)
            {
                if (isRefType)
                {
                    EndianWriteHelper.WriteNullTerminatedUtf8(ms, type.m_KlassName ?? string.Empty);
                    EndianWriteHelper.WriteNullTerminatedUtf8(ms, type.m_NameSpace ?? string.Empty);
                    EndianWriteHelper.WriteNullTerminatedUtf8(ms, type.m_AsmName ?? string.Empty);
                }
                else
                {
                    var deps = type.m_TypeDependencies;
                    int depCount = deps?.Length ?? 0;
                    EndianWriteHelper.WriteInt32(ms, depCount, isBigEndian);
                    for (int i = 0; i < depCount; i++)
                    {
                        EndianWriteHelper.WriteInt32(ms, deps![i], isBigEndian);
                    }
                }
            }
        }

        byte[] result = ms.ToArray();
        if (!isRefType)
        {
            cache[type] = result;
        }
        return result;
    }

    private static void WriteTthmBlock(Stream output, TypeTree? tree, SerializedFileFormatVersion format, bool isBigEndian)
    {
        if (tree?.m_Nodes is not { Count: > 0 })
        {
            EndianWriteHelper.WriteUInt32(output, 0u, isBigEndian);
            return;
        }

        bool shared = format is SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees;
        uint dataVersion = format switch
        {
            SerializedFileFormatVersion.SharedTypeTreesFormat26 => 33u,
            SerializedFileFormatVersion.SharedTypeTrees => 35u,
            _ => (uint)SerializedFileFormatVersion.ExtractableTypeTree
        };

        using var blobMs = new MemoryStream(256);
        TypeTreeSerializer.WriteTypeTree(blobMs, tree, SerializedFileFormatVersion.LargeFilesSupport, isBigEndian);
        blobMs.TryGetBuffer(out ArraySegment<byte> blobSegment);

        uint blockSize = checked((uint)(8 + blobSegment.Count + (shared ? 4 : 0)));
        EndianWriteHelper.WriteUInt32(output, blockSize, isBigEndian);
        EndianWriteHelper.WriteUInt32(output, TypeTreeDataMagic, isBigEndian);
        EndianWriteHelper.WriteUInt32(output, dataVersion, isBigEndian);
        output.Write(blobSegment.AsSpan());
        if (shared)
        {
            EndianWriteHelper.WriteUInt32(output, 0u, isBigEndian);
        }
    }

    private static void WriteFixedHash16(Stream output, byte[]? hash)
    {
        if (hash is { Length: 16 })
        {
            output.Write(hash, 0, 16);
        }
        else
        {
            output.Write(ZeroHash16, 0, 16);
        }
    }
}

internal static class SingleObjectBatchPlanner
{
    private const long MaxInMemoryTextPayloadBytes = 1024 * 1024;
    private static readonly byte[] OneByteDummy = [0x01];

    internal readonly record struct TextAssetLayoutInfo(
        long FieldOffset,
        int ScriptLength,
        long TrailingOffset,
        long TrailingLength);

    public static bool TryStageOperation(
        SingleObjectCabReader reader,
        BatchEditOperation op,
        string? bundleEntryName,
        string entryKey,
        string defaultResSFileName,
        string defaultResourceFileName,
        string stagingDirectory,
        ref int tempStep,
        Dictionary<long, StagedObjectEntry> pendingObjects,
        List<(long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)> pendingTextChecks,
        List<(long PathId, TransformEditSpec Spec)> pendingTransformChecks,
        List<(long PathId, GameObjectEditSpec Spec)> pendingGameObjectChecks,
        BatchSidecarQueue sidecarQueue,
        Dictionary<SerializedType, byte[]> typeBlobCache,
        out BatchOperationSummary summary,
        out BatchAssetEditor.VerificationTarget verification,
        CancellationToken cancellationToken)
    {
        var sf = reader.SerializedFile;
        var profile = reader.Profile;
        if (!sf.ObjectInfoDic.TryGetValue(op.PathId, out var objInfo))
        {
            throw new InvalidDataException($"PathID {op.PathId} was not found in the serialized file.");
        }
        if (pendingObjects.TryGetValue(op.PathId, out var pendingExisting) && pendingExisting.StagedFilePath != null)
        {
            summary = default!;
            verification = default!;
            return false;
        }

        switch (op)
        {
            case BatchTextAssetEdit textOp:
                {
                    if (objInfo.classID != (int)ClassIDType.TextAsset)
                    {
                        throw new InvalidDataException($"PathID {op.PathId} has class {(ClassIDType)objInfo.classID}, expected TextAsset.");
                    }
                    if (profile.IsBigEndian && !EditFormatCapabilities.SupportsBigEndianText(profile.Format))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }

                    long payloadLength = textOp.ResolvePayloadLength();
                    byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var staged = RewriteTextAsset(
                        currentBytes,
                        objInfo,
                        sf,
                        profile,
                        textOp,
                        payloadLength,
                        stagingDirectory,
                        ref tempStep,
                        out int writtenLength,
                        out long trailingLength,
                        cancellationToken);
                    StoreStagedObject(pendingObjects, op.PathId, ClassIDType.TextAsset, staged);
                    pendingTextChecks.RemoveAll(c => c.PathId == op.PathId);
                    pendingTextChecks.Add((op.PathId, writtenLength, trailingLength));
                    sidecarQueue.RemoveForTarget((entryKey, op.PathId));

                    summary = new BatchOperationSummary(
                        "TextAsset",
                        bundleEntryName,
                        op.PathId,
                        string.Create(CultureInfo.InvariantCulture, $"{payloadLength:N0} byte(s)"));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, textOp);
                    return true;
                }

            case BatchTransformEdit transformOp:
                {
                    if (objInfo.classID is not ((int)ClassIDType.Transform or (int)ClassIDType.RectTransform))
                    {
                        throw new InvalidDataException($"PathID {op.PathId} has class {(ClassIDType)objInfo.classID}, expected Transform or RectTransform.");
                    }
                    byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    byte[] patched = TransformGameObjectEditor.PatchTransformBytes(currentBytes, sf, objInfo, transformOp.Spec);
                    StoreStagedBytes(pendingObjects, op.PathId, ClassIDType.UnknownType, patched);
                    pendingTransformChecks.RemoveAll(c => c.PathId == op.PathId);
                    pendingTransformChecks.Add((op.PathId, transformOp.Spec));
                    sidecarQueue.RemoveForTarget((entryKey, op.PathId));

                    summary = new BatchOperationSummary(
                        "Transform",
                        bundleEntryName,
                        op.PathId,
                        TransformGameObjectEditor.DescribeTransformSpec(transformOp.Spec));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, transformOp);
                    return true;
                }

            case BatchGameObjectEdit gameObjectOp:
                {
                    if (objInfo.classID != (int)ClassIDType.GameObject)
                    {
                        throw new InvalidDataException($"PathID {op.PathId} has class {(ClassIDType)objInfo.classID}, expected GameObject.");
                    }
                    byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    byte[] patched = TransformGameObjectEditor.PatchGameObjectBytes(currentBytes, sf, objInfo, gameObjectOp.Spec);
                    StoreStagedBytes(pendingObjects, op.PathId, ClassIDType.GameObject, patched);
                    pendingGameObjectChecks.RemoveAll(c => c.PathId == op.PathId);
                    pendingGameObjectChecks.Add((op.PathId, gameObjectOp.Spec));
                    sidecarQueue.RemoveForTarget((entryKey, op.PathId));

                    summary = new BatchOperationSummary(
                        "GameObject",
                        bundleEntryName,
                        op.PathId,
                        TransformGameObjectEditor.DescribeGameObjectSpec(gameObjectOp.Spec));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, gameObjectOp);
                    return true;
                }

            case BatchMaterialEdit matOp:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }
                    byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: false, typeBlobCache);
                    byte[] editedMini = MaterialEditor.PatchSerializedFileBytes(built.FileBytes, op.PathId, matOp.Spec);
                    StoreStagedBytes(pendingObjects, op.PathId, ClassIDType.Material, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, op.PathId));

                    summary = new BatchOperationSummary(
                        "Material",
                        bundleEntryName,
                        op.PathId,
                        BatchAssetEditor.DescribeMaterialSpec(matOp.Spec));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, matOp);
                    return true;
                }

            case BatchMonoBehaviourEdit mbOp:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }
                    byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var effectiveTree = mbOp.ExternalTypeTree ?? objInfo.serializedType?.m_Type;
                    bool includeRefTypes = effectiveTree != null && ManagedReferenceEditLayout.HasRegistry(sf, effectiveTree);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes, typeBlobCache);
                    byte[] editedMini = MonoBehaviourFieldEditor.PatchSerializedFileBytes(built.FileBytes, op.PathId, mbOp.Patches, mbOp.ExternalTypeTree);
                    StoreStagedBytes(pendingObjects, op.PathId, ClassIDType.MonoBehaviour, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, op.PathId));

                    summary = new BatchOperationSummary(
                        "MonoBehaviour",
                        bundleEntryName,
                        op.PathId,
                        string.Create(CultureInfo.InvariantCulture, $"{mbOp.Patches.Count} field(s) patched"));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, mbOp);
                    return true;
                }

            case BatchAnimationClipEdit animOp:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }
                    byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: false, typeBlobCache);
                    byte[] editedMini = AnimationClipEditor.PatchSerializedFileBytes(
                        built.FileBytes,
                        op.PathId,
                        animOp.Spec,
                        out string clipName,
                        out float sampleRate,
                        out float durationSeconds);
                    StoreStagedBytes(pendingObjects, op.PathId, ClassIDType.AnimationClip, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, op.PathId));

                    summary = new BatchOperationSummary(
                        "AnimationClip",
                        bundleEntryName,
                        op.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"'{clipName}', {animOp.Spec.TotalCurveCount} curve(s), {sampleRate:F1} fps, {durationSeconds:F3}s"));
                    verification = new BatchAssetEditor.VerificationTarget(
                        bundleEntryName,
                        animOp,
                        ExpectedClipName: clipName,
                        ExpectedSampleRate: sampleRate);
                    return true;
                }

            case BatchTexture2DEdit texOp:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }
                    if (!TryStageTexture2D(
                            reader,
                            objInfo,
                            texOp,
                            bundleEntryName,
                            entryKey,
                            defaultResSFileName,
                            pendingObjects,
                            sidecarQueue,
                            typeBlobCache,
                            out bool wroteStreamed))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }

                    summary = new BatchOperationSummary(
                        "Texture2D",
                        bundleEntryName,
                        op.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{texOp.Spec.Width}x{texOp.Spec.Height} {texOp.Spec.Format}, {texOp.Spec.MipCount} mip(s), streamed={wroteStreamed}"));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, texOp, ExpectedStreamed: wroteStreamed);
                    return true;
                }

            case BatchAudioClipEdit audioOp:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo) || !profile.HasAudioClipV5)
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }
                    if (!TryStageAudioClipV5(
                            reader,
                            objInfo,
                            audioOp,
                            bundleEntryName,
                            entryKey,
                            defaultResourceFileName,
                            pendingObjects,
                            sidecarQueue,
                            typeBlobCache,
                            out bool wroteStreamed))
                    {
                        summary = default!;
                        verification = default!;
                        return false;
                    }

                    summary = new BatchOperationSummary(
                        "AudioClip",
                        bundleEntryName,
                        op.PathId,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{audioOp.Spec.Channels}ch {audioOp.Spec.Frequency} Hz {audioOp.Spec.LengthSeconds:F2}s ({audioOp.Spec.CompressionFormat}), streamed={wroteStreamed}"));
                    verification = new BatchAssetEditor.VerificationTarget(bundleEntryName, audioOp, ExpectedStreamed: wroteStreamed);
                    return true;
                }

            default:
                summary = default!;
                verification = default!;
                return false;
        }
    }

    public static bool TryStageTexture2D(
        SingleObjectCabReader reader,
        ObjectInfo objInfo,
        BatchTexture2DEdit texOp,
        string? bundleEntryName,
        string entryKey,
        string defaultResSFileName,
        Dictionary<long, StagedObjectEntry> pendingObjects,
        BatchSidecarQueue sidecarQueue,
        Dictionary<SerializedType, byte[]> typeBlobCache,
        out bool wroteStreamed)
    {
        var sf = reader.SerializedFile;
        var profile = reader.Profile;
        if (objInfo.classID != (int)ClassIDType.Texture2D)
        {
            throw new InvalidDataException($"PathID {texOp.PathId} has class {(ClassIDType)objInfo.classID}, expected Texture2D.");
        }
        byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
        var typeTree = objInfo.serializedType?.m_Type;
        bool hasTypeTree = typeTree is { m_Nodes.Count: > 0 };

        var localInfo = CreateLocalObjectInfo(objInfo);
        bool isBigEndian = profile.IsBigEndian;
        Texture2D currentTex;
        using (var objMs = new ReadOnlyMemoryStream(currentBytes))
        using (var objFr = FileReader.OpenPlain("inspect_tex.assets", objMs))
        {
            objFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
            currentTex = new Texture2D(new ObjectReader(objFr, sf, localInfo));
        }

        bool supportsStreamData = profile.HasTextureStreamData && (!hasTypeTree || HasTopLevelNode(typeTree!, "m_StreamData"));
        bool existingStreamed = supportsStreamData
            && !string.IsNullOrEmpty(currentTex.m_StreamData?.path)
            && currentTex.m_StreamData.size > 0;
        bool useStreamed = supportsStreamData && (texOp.Spec.WriteToStreamedResS ?? existingStreamed);
        wroteStreamed = useStreamed;

        var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: false, typeBlobCache);
        if (!useStreamed)
        {
            byte[] editedMini = Texture2DEditor.PatchSerializedFileBytes(
                built.FileBytes,
                texOp.PathId,
                texOp.Spec,
                bundleEntryName,
                static _ => null,
                defaultResSFileName,
                out _,
                out _,
                out _);
            StoreStagedBytes(pendingObjects, texOp.PathId, ClassIDType.Texture2D, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
            sidecarQueue.RemoveForTarget((entryKey, texOp.PathId));
            return true;
        }

        long maxStreamOffset = ResolveMaxTextureStreamingOffset(profile, hasTypeTree ? typeTree : null);
        string existingStreamPath = currentTex.m_StreamData?.path ?? string.Empty;
        string targetResFileName = !string.IsNullOrWhiteSpace(texOp.Spec.ResSFileName)
            ? Path.GetFileName(texOp.Spec.ResSFileName!)
            : (!string.IsNullOrWhiteSpace(existingStreamPath)
                ? Path.GetFileName(existingStreamPath)
                : Path.GetFileName(defaultResSFileName));
        string streamPath = !string.IsNullOrWhiteSpace(bundleEntryName)
            ? (!string.IsNullOrWhiteSpace(existingStreamPath)
                && existingStreamPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(existingStreamPath), targetResFileName, StringComparison.OrdinalIgnoreCase)
                    ? existingStreamPath
                    : $"archive:/{bundleEntryName}/{targetResFileName}")
            : targetResFileName;

        var dummySpec = new Texture2DReplacementSpec(
            texOp.Spec.Width,
            texOp.Spec.Height,
            texOp.Spec.Format,
            OneByteDummy,
            texOp.Spec.MipCount,
            writeToStreamedResS: true,
            resSFileName: targetResFileName);

        byte[] dummyMini = Texture2DEditor.PatchSerializedFileBytes(
            built.FileBytes,
            texOp.PathId,
            dummySpec,
            bundleEntryName,
            static _ => null,
            defaultResSFileName,
            out bool dummyStreamed,
            out _,
            out _);
        if (!dummyStreamed)
        {
            return false;
        }

        byte[] patchedObj = MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, dummyMini);
        if (!TryLocateTexture2DStreamOffsets(sf, profile, localInfo, hasTypeTree ? typeTree : null, patchedObj, streamPath,
                out int completeImageSizeOffset, out int streamOffsetField, out int streamOffsetWidth, out int streamSizeField))
        {
            return false;
        }

        EndianWriteHelper.WriteUInt32(patchedObj.AsSpan(completeImageSizeOffset, 4), checked((uint)texOp.Spec.ImageData.Length), isBigEndian);
        var stagedEntry = StoreStagedBytes(pendingObjects, texOp.PathId, ClassIDType.Texture2D, patchedObj);

        sidecarQueue.EnqueueOrReplace(
            targetResFileName,
            (entryKey, texOp.PathId),
            new ExternalResourceBatchOperation
            {
                Key = $"{entryKey}#{texOp.PathId}",
                PayloadStreamFactory = () => new ReadOnlyMemoryStream(texOp.Spec.ImageData),
                ExpectedPayloadLength = texOp.Spec.ImageData.LongLength,
                AssetKind = ExternalResourceAssetKind.Texture2D,
                WriteMode = ExternalResourceWriteMode.AppendAligned,
                Alignment = 16,
                DescriptorPath = streamPath,
                BundleEntryName = bundleEntryName,
                MaxOffset = maxStreamOffset
            },
            descriptor =>
            {
                byte[] target = stagedEntry.Bytes
                    ?? throw new InvalidDataException($"Staged Texture2D bytes missing for PathID {texOp.PathId}.");
                if (streamOffsetWidth == 8)
                {
                    EndianWriteHelper.WriteUInt64(target.AsSpan(streamOffsetField, 8), checked((ulong)descriptor.Offset), isBigEndian);
                }
                else
                {
                    EndianWriteHelper.WriteUInt32(target.AsSpan(streamOffsetField, 4), checked((uint)descriptor.Offset), isBigEndian);
                }
                EndianWriteHelper.WriteUInt32(target.AsSpan(streamSizeField, 4), checked((uint)descriptor.Size), isBigEndian);
            });

        return true;
    }

    public static bool TryStageAudioClipV5(
        SingleObjectCabReader reader,
        ObjectInfo objInfo,
        BatchAudioClipEdit audioOp,
        string? bundleEntryName,
        string entryKey,
        string defaultResourceFileName,
        Dictionary<long, StagedObjectEntry> pendingObjects,
        BatchSidecarQueue sidecarQueue,
        Dictionary<SerializedType, byte[]> typeBlobCache,
        out bool wroteStreamed)
    {
        var sf = reader.SerializedFile;
        var profile = reader.Profile;
        if (objInfo.classID != (int)ClassIDType.AudioClip)
        {
            throw new InvalidDataException($"PathID {audioOp.PathId} has class {(ClassIDType)objInfo.classID}, expected AudioClip.");
        }
        if (!profile.HasAudioClipV5 || !audioOp.Spec.SupportsUnity5Plus)
        {
            wroteStreamed = false;
            return false;
        }

        byte[] currentBytes = GetOrReadObjectBytes(reader, objInfo, pendingObjects);
        var typeTree = objInfo.serializedType?.m_Type;
        bool hasTypeTree = typeTree is { m_Nodes.Count: > 0 };
        var localInfo = CreateLocalObjectInfo(objInfo);
        bool isBigEndian = profile.IsBigEndian;

        AudioClip currentClip;
        using (var objMs = new ReadOnlyMemoryStream(currentBytes))
        using (var objFr = FileReader.OpenPlain("inspect_audio.assets", objMs))
        {
            objFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
            currentClip = new AudioClip(new ObjectReader(objFr, sf, localInfo));
        }

        bool existingStreamed = !string.IsNullOrEmpty(currentClip.m_Source);
        bool useStreamed = audioOp.Spec.WriteToStreamedResource ?? existingStreamed;
        wroteStreamed = useStreamed;

        var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: false, typeBlobCache);
        if (!useStreamed)
        {
            if (audioOp.Spec.IsFileBacked)
            {
                return false;
            }
            byte[] editedMini = AudioClipEditor.PatchSerializedFileBytes(
                built.FileBytes,
                audioOp.PathId,
                audioOp.Spec,
                bundleEntryName,
                static _ => null,
                defaultResourceFileName,
                out _,
                out _,
                out _);
            StoreStagedBytes(pendingObjects, audioOp.PathId, ClassIDType.AudioClip, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
            sidecarQueue.RemoveForTarget((entryKey, audioOp.PathId));
            return true;
        }

        string existingSourcePath = currentClip.m_Source ?? string.Empty;
        string targetResFileName = !string.IsNullOrWhiteSpace(audioOp.Spec.ResourceFileName)
            ? Path.GetFileName(audioOp.Spec.ResourceFileName!)
            : (!string.IsNullOrWhiteSpace(existingSourcePath)
                ? Path.GetFileName(existingSourcePath)
                : Path.GetFileName(defaultResourceFileName));
        string streamSource = !string.IsNullOrWhiteSpace(bundleEntryName)
            ? (!string.IsNullOrWhiteSpace(existingSourcePath)
                && existingSourcePath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(existingSourcePath), targetResFileName, StringComparison.OrdinalIgnoreCase)
                    ? existingSourcePath
                    : $"archive:/{bundleEntryName}/{targetResFileName}")
            : targetResFileName;

        var dummySpec = new AudioClipReplacementSpec(
            audioOp.Spec.Channels,
            audioOp.Spec.Frequency,
            audioOp.Spec.BitsPerSample,
            audioOp.Spec.LengthSeconds,
            audioOp.Spec.CompressionFormat,
            OneByteDummy,
            writeToStreamedResource: true,
            resourceFileName: targetResFileName);

        byte[] dummyMini = AudioClipEditor.PatchSerializedFileBytes(
            built.FileBytes,
            audioOp.PathId,
            dummySpec,
            bundleEntryName,
            static _ => null,
            defaultResourceFileName,
            out bool dummyStreamed,
            out _,
            out _);
        if (!dummyStreamed)
        {
            return false;
        }

        byte[] patchedObj = MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, dummyMini);
        if (!TryLocateAudioClipV5StreamOffsets(sf, localInfo, hasTypeTree ? typeTree : null, patchedObj, isBigEndian,
                out int offsetField, out int offsetWidth, out int sizeField, out int sizeWidth))
        {
            return false;
        }

        var stagedEntry = StoreStagedBytes(pendingObjects, audioOp.PathId, ClassIDType.AudioClip, patchedObj);
        var batchOp = audioOp.Spec.PayloadFilePath != null
            ? new ExternalResourceBatchOperation
            {
                Key = $"{entryKey}#{audioOp.PathId}",
                PayloadFilePath = audioOp.Spec.PayloadFilePath,
                ExpectedPayloadLength = audioOp.Spec.PayloadLength,
                AssetKind = ExternalResourceAssetKind.AudioClip,
                WriteMode = ExternalResourceWriteMode.AppendAligned,
                Alignment = 16,
                DescriptorPath = streamSource,
                BundleEntryName = bundleEntryName,
                MaxOffset = offsetWidth == 8 ? long.MaxValue : uint.MaxValue
            }
            : new ExternalResourceBatchOperation
            {
                Key = $"{entryKey}#{audioOp.PathId}",
                PayloadStreamFactory = () => audioOp.Spec.OpenPayloadStream(),
                ExpectedPayloadLength = audioOp.Spec.PayloadLength,
                AssetKind = ExternalResourceAssetKind.AudioClip,
                WriteMode = ExternalResourceWriteMode.AppendAligned,
                Alignment = 16,
                DescriptorPath = streamSource,
                BundleEntryName = bundleEntryName,
                MaxOffset = offsetWidth == 8 ? long.MaxValue : uint.MaxValue
            };

        sidecarQueue.EnqueueOrReplace(
            targetResFileName,
            (entryKey, audioOp.PathId),
            batchOp,
            descriptor =>
            {
                byte[] target = stagedEntry.Bytes
                    ?? throw new InvalidDataException($"Staged AudioClip bytes missing for PathID {audioOp.PathId}.");
                if (offsetWidth == 8)
                {
                    EndianWriteHelper.WriteUInt64(target.AsSpan(offsetField, 8), checked((ulong)descriptor.Offset), isBigEndian);
                }
                else
                {
                    EndianWriteHelper.WriteUInt32(target.AsSpan(offsetField, 4), checked((uint)descriptor.Offset), isBigEndian);
                }
                if (sizeWidth == 8)
                {
                    EndianWriteHelper.WriteUInt64(target.AsSpan(sizeField, 8), checked((ulong)descriptor.Size), isBigEndian);
                }
                else
                {
                    EndianWriteHelper.WriteUInt32(target.AsSpan(sizeField, 4), checked((uint)descriptor.Size), isBigEndian);
                }
            });

        return true;
    }

    public static void VerifyTextAssets(
        SerializedFileMultiObjectContext verifyCtx,
        (long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)[] checks)
    {
        for (int i = 0; i < checks.Length; i++)
        {
            var (pathId, expectedScriptLen, expectedTrailingLen) = checks[i];
            if (!verifyCtx.SerializedFile.ObjectInfoDic.TryGetValue(pathId, out var info))
            {
                throw new InvalidDataException($"Reopened TextAsset PathID {pathId} is missing.");
            }
            var layout = ReadTextAssetLayout(verifyCtx.FileStream, info, verifyCtx.SerializedFile);
            if (layout.ScriptLength != expectedScriptLen || layout.TrailingLength != expectedTrailingLen)
            {
                throw new InvalidDataException("Reopened TextAsset has an unexpected script or trailing layout.");
            }
        }
    }

    public static void VerifyTransforms(
        SerializedFileMultiObjectContext verifyCtx,
        (long PathId, TransformEditSpec Spec)[] checks)
    {
        var sf = verifyCtx.SerializedFile;
        var profile = UnityFormatProfile.FromSerializedFile(sf);
        using var fr = sf.reader.Clone();
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;

        for (int i = 0; i < checks.Length; i++)
        {
            var (pathId, spec) = checks[i];
            var info = sf.ObjectInfoDic[pathId];
            var objReader = new ObjectReader(fr, sf, info);
            if (profile.Platform == BuildTarget.NoTarget && profile.VersionAtLeast(2018, 3))
            {
                objReader.Position = checked(info.byteStart + profile.GetEditorExtensionPrefixByteSize() + profile.PPtrByteSize);
                Quaternion rot = objReader.ReadQuaternion();
                Vector3 pos = objReader.ReadVector3();
                Vector3 scale = objReader.ReadVector3();
                if (spec.LocalRotation.HasValue)
                {
                    var expectedRot = TransformGameObjectEditor.NormalizeRotationIfNonZero(spec.LocalRotation.Value);
                    if (BitConverter.SingleToInt32Bits(rot.X) != BitConverter.SingleToInt32Bits(expectedRot.X)
                        || BitConverter.SingleToInt32Bits(rot.Y) != BitConverter.SingleToInt32Bits(expectedRot.Y)
                        || BitConverter.SingleToInt32Bits(rot.Z) != BitConverter.SingleToInt32Bits(expectedRot.Z)
                        || BitConverter.SingleToInt32Bits(rot.W) != BitConverter.SingleToInt32Bits(expectedRot.W))
                    {
                        throw new InvalidDataException($"Edited Transform PathID {pathId} m_LocalRotation failed read-back verification.");
                    }
                }
                if (spec.LocalPosition.HasValue
                    && (BitConverter.SingleToInt32Bits(pos.X) != BitConverter.SingleToInt32Bits(spec.LocalPosition.Value.X)
                        || BitConverter.SingleToInt32Bits(pos.Y) != BitConverter.SingleToInt32Bits(spec.LocalPosition.Value.Y)
                        || BitConverter.SingleToInt32Bits(pos.Z) != BitConverter.SingleToInt32Bits(spec.LocalPosition.Value.Z)))
                {
                    throw new InvalidDataException($"Edited Transform PathID {pathId} m_LocalPosition failed read-back verification.");
                }
                if (spec.LocalScale.HasValue
                    && (BitConverter.SingleToInt32Bits(scale.X) != BitConverter.SingleToInt32Bits(spec.LocalScale.Value.X)
                        || BitConverter.SingleToInt32Bits(scale.Y) != BitConverter.SingleToInt32Bits(spec.LocalScale.Value.Y)
                        || BitConverter.SingleToInt32Bits(scale.Z) != BitConverter.SingleToInt32Bits(spec.LocalScale.Value.Z)))
                {
                    throw new InvalidDataException($"Edited Transform PathID {pathId} m_LocalScale failed read-back verification.");
                }
            }
            else
            {
                objReader.Reset();
                Transform parsed = info.classID == (int)ClassIDType.RectTransform
                    ? new RectTransform(objReader)
                    : new Transform(objReader);
                TransformGameObjectEditor.VerifyTransformMatchesSpec(parsed, spec, pathId);
            }

            VerifyTypeTreeConsumption(sf, info, fr);
        }
    }

    public static void VerifyGameObjects(
        SerializedFileMultiObjectContext verifyCtx,
        (long PathId, GameObjectEditSpec Spec)[] checks)
    {
        var sf = verifyCtx.SerializedFile;
        var profile = UnityFormatProfile.FromSerializedFile(sf);
        using var fr = sf.reader.Clone();
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;

        for (int i = 0; i < checks.Length; i++)
        {
            var (pathId, spec) = checks[i];
            var info = sf.ObjectInfoDic[pathId];
            var objReader = new ObjectReader(fr, sf, info);
            if (profile.Platform == BuildTarget.NoTarget && profile.VersionAtLeast(2018, 3))
            {
                objReader.Position = checked(info.byteStart + profile.GetEditorExtensionPrefixByteSize());
                int compCount = objReader.ReadInt32();
                objReader.CheckArrayLength(compCount);
                bool hasComponentPair = profile.IsStrippedVersion
                    ? profile.Format < SerializedFileFormatVersion.RefactoredClassId
                    : profile.HasGameObjectComponentPair;
                int entrySize = hasComponentPair ? 4 + profile.PPtrByteSize : profile.PPtrByteSize;
                objReader.Position = checked(objReader.Position + (long)compCount * entrySize);
                int layer = objReader.ReadInt32();
                if (profile.IsTuanjie)
                {
                    _ = objReader.ReadBoolean();
                    objReader.AlignStream();
                }
                string name = objReader.ReadAlignedString();
                _ = objReader.ReadUInt16();
                bool isActive = objReader.ReadBoolean();
                if (spec.IsActive.HasValue && isActive != spec.IsActive.Value)
                {
                    throw new InvalidDataException($"Edited GameObject PathID {pathId} m_IsActive failed read-back verification.");
                }
                if (spec.Layer.HasValue && layer != spec.Layer.Value)
                {
                    throw new InvalidDataException($"Edited GameObject PathID {pathId} m_Layer failed read-back verification.");
                }
                if (spec.Name != null && !string.Equals(name, spec.Name, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Edited GameObject PathID {pathId} m_Name failed read-back verification.");
                }
            }
            else
            {
                objReader.Reset();
                var parsed = new GameObject(objReader);
                TransformGameObjectEditor.VerifyGameObjectMatchesSpec(parsed, spec, pathId);
            }

            VerifyTypeTreeConsumption(sf, info, fr);
        }
    }

    public static byte[] GetOrReadObjectBytes(
        SingleObjectCabReader reader,
        ObjectInfo objInfo,
        Dictionary<long, StagedObjectEntry> pendingObjects)
    {
        if (pendingObjects.TryGetValue(objInfo.m_PathID, out var existing))
        {
            return existing.ReadBytes();
        }
        return reader.ReadObjectBytes(objInfo);
    }

    public static StagedObjectEntry StoreStagedBytes(
        Dictionary<long, StagedObjectEntry> pendingObjects,
        long pathId,
        ClassIDType classId,
        byte[] bytes)
    {
        if (pendingObjects.TryGetValue(pathId, out var existing))
        {
            existing.ReplaceWithBytes(bytes);
            return existing;
        }
        var created = new StagedObjectEntry(classId, bytes, stagedFilePath: null);
        pendingObjects[pathId] = created;
        return created;
    }

    public static StagedObjectEntry StoreStagedObject(
        Dictionary<long, StagedObjectEntry> pendingObjects,
        long pathId,
        ClassIDType classId,
        StagedObjectEntry entry)
    {
        if (pendingObjects.TryGetValue(pathId, out var existing) && !ReferenceEquals(existing, entry))
        {
            existing.CleanupTemp();
        }
        pendingObjects[pathId] = entry;
        return entry;
    }

    public static StagedObjectEntry RewriteTextAsset(
        byte[] currentObjBytes,
        ObjectInfo origObjInfo,
        SerializedFile file,
        UnityFormatProfile profile,
        BatchTextAssetEdit textOp,
        long payloadLength,
        string stagingDirectory,
        ref int tempStep,
        out int writtenLength,
        out long trailingLength,
        CancellationToken cancellationToken)
    {
        var localInfo = CreateLocalObjectInfo(origObjInfo);
        using var inMs = new ReadOnlyMemoryStream(currentObjBytes);
        var layout = ReadTextAssetLayout(inMs, localInfo, file);
        trailingLength = layout.TrailingLength;
        bool bigEndian = profile.IsBigEndian;
        long prefixLength = layout.FieldOffset;
        long alignBase = origObjInfo.byteStart & 3L;

        bool useTempFile = payloadLength > MaxInMemoryTextPayloadBytes;
        using var payloadStream = textOp.OpenPayloadStream();
        if (useTempFile)
        {
            string outPath = Path.Combine(stagingDirectory, string.Create(CultureInfo.InvariantCulture, $"txt_{++tempStep:D6}.tmp"));
            try
            {
                using (var outFs = new FileStream(outPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
                {
                    writtenLength = WriteTextAssetStream(inMs, currentObjBytes, layout, prefixLength, alignBase, payloadStream, outFs, bigEndian, cancellationToken);
                    outFs.Flush();
                }
                return new StagedObjectEntry(ClassIDType.TextAsset, bytes: null, stagedFilePath: outPath);
            }
            catch
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                throw;
            }
        }

        int estCap = checked((int)Math.Min(Array.MaxLength, prefixLength + 4 + Math.Max(0, payloadLength) + 4 + trailingLength));
        using var outMs = new MemoryStream(estCap);
        writtenLength = WriteTextAssetStream(inMs, currentObjBytes, layout, prefixLength, alignBase, payloadStream, outMs, bigEndian, cancellationToken);
        return new StagedObjectEntry(ClassIDType.TextAsset, bytes: outMs.ToArray(), stagedFilePath: null);
    }

    private static int WriteTextAssetStream(
        Stream sourceStream,
        byte[] sourceBytes,
        TextAssetLayoutInfo layout,
        long prefixLength,
        long alignBase,
        Stream payloadStream,
        Stream output,
        bool bigEndian,
        CancellationToken cancellationToken)
    {
        output.Write(sourceBytes, 0, checked((int)prefixLength));
        int length;
        if (payloadStream.CanSeek)
        {
            length = checked((int)payloadStream.Length);
            EndianWriteHelper.WriteInt32(output, length, bigEndian);
            payloadStream.Position = 0;
            long copied = StreamCopyHelper.CopyPooled(payloadStream, output, cancellationToken);
            if (copied != length || output.Position != prefixLength + 4L + length)
            {
                throw new InvalidDataException("TextAsset replacement length changed during writing.");
            }
        }
        else
        {
            long lengthFieldPos = output.Position;
            EndianWriteHelper.WriteInt32(output, 0, bigEndian);
            long copied = StreamCopyHelper.CopyPooled(payloadStream, output, cancellationToken);
            length = checked((int)copied);
            long endPos = output.Position;
            output.Position = lengthFieldPos;
            EndianWriteHelper.WriteInt32(output, length, bigEndian);
            output.Position = endPos;
        }

        int padding = (int)((4L - ((alignBase + output.Position) & 3L)) & 3L);
        if (padding != 0)
        {
            Span<byte> padBuf = stackalloc byte[4];
            padBuf.Clear();
            long oldScriptEnd = layout.FieldOffset + 4L + layout.ScriptLength;
            int oldPadding = checked((int)(layout.TrailingOffset - oldScriptEnd));
            int copyPad = Math.Min(padding, Math.Max(0, oldPadding));
            if (copyPad > 0)
            {
                sourceStream.Position = oldScriptEnd;
                sourceStream.ReadExactly(padBuf[..copyPad]);
            }
            output.Write(padBuf[..padding]);
        }

        if (layout.TrailingLength > 0)
        {
            output.Write(sourceBytes, checked((int)layout.TrailingOffset), checked((int)layout.TrailingLength));
        }

        return length;
    }

    public static TextAssetLayoutInfo ReadTextAssetLayout(Stream source, ObjectInfo target, SerializedFile file)
    {
        var profile = UnityFormatProfile.FromSerializedFile(file);
        bool bigEndian = profile.IsBigEndian;
        if (bigEndian && !EditFormatCapabilities.SupportsBigEndianText(profile.Format))
        {
            throw new NotSupportedException("Unsupported big-endian TextAsset layout.");
        }

        long end = checked(target.byteStart + target.byteSize);
        int editorPrefixSize = profile.GetEditorExtensionPrefixByteSize();
        if (target.byteSize < editorPrefixSize + 8)
        {
            throw new InvalidDataException("Truncated TextAsset.");
        }

        source.Position = checked(target.byteStart + editorPrefixSize);
        int nameLength = ReadInt32(source, bigEndian);
        if (nameLength < 0 || nameLength > end - source.Position - 4)
        {
            throw new InvalidDataException("Invalid TextAsset name length.");
        }
        long nameEnd = checked(source.Position + nameLength);
        long field = nameLength > 0 ? SerializedFileObjectPatcher.Align64(nameEnd, 4) : nameEnd;
        if (field > end - 4)
        {
            throw new InvalidDataException("Invalid TextAsset name length.");
        }
        source.Position = field;
        int length = ReadInt32(source, bigEndian);
        if (length < 0 || length > end - source.Position)
        {
            throw new InvalidDataException("Unsupported TextAsset layout.");
        }
        long scriptEnd = checked(source.Position + length);
        long alignedScriptEnd = SerializedFileObjectPatcher.Align64(scriptEnd, 4);
        if (alignedScriptEnd > end)
        {
            throw new InvalidDataException("Unsupported TextAsset layout.");
        }

        long trailingLength = end - alignedScriptEnd;
        if (trailingLength >= 4 && profile.HasTextAssetPathName)
        {
            source.Position = alignedScriptEnd;
            int pathNameLength = ReadInt32(source, bigEndian);
            if (pathNameLength < 0 || pathNameLength > end - source.Position)
            {
                throw new InvalidDataException($"Invalid TextAsset m_PathName length ({pathNameLength}).");
            }
            long pathNameEnd = checked(source.Position + pathNameLength);
            long alignedPathNameEnd = pathNameLength > 0 ? SerializedFileObjectPatcher.Align64(pathNameEnd, 4) : pathNameEnd;
            if (alignedPathNameEnd > end)
            {
                throw new InvalidDataException("Truncated TextAsset m_PathName alignment padding.");
            }
        }

        return new TextAssetLayoutInfo(field, length, alignedScriptEnd, trailingLength);
    }

    private static bool TryLocateTexture2DStreamOffsets(
        SerializedFile file,
        UnityFormatProfile profile,
        ObjectInfo localInfo,
        TypeTree? typeTree,
        byte[] patchedObj,
        string expectedStreamPath,
        out int completeImageSizeOffset,
        out int streamOffsetField,
        out int streamOffsetWidth,
        out int streamSizeField)
    {
        completeImageSizeOffset = -1;
        streamOffsetField = -1;
        streamOffsetWidth = 0;
        streamSizeField = -1;

        bool isBigEndian = profile.IsBigEndian;
        if (typeTree is { m_Nodes.Count: > 0 })
        {
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            using var ms = new ReadOnlyMemoryStream(patchedObj);
            using var fr = FileReader.OpenPlain("tex_locate.assets", ms);
            fr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
            var localObjInfo = new ObjectInfo
            {
                byteStart = 0,
                byteSize = checked((uint)patchedObj.Length),
                typeID = localInfo.typeID,
                classID = localInfo.classID,
                m_PathID = localInfo.m_PathID,
                serializedType = localInfo.serializedType
            };
            var reader = new ObjectReader(fr, file, localObjInfo);
            reader.Reset();

            for (int i = 1; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.m_Name == "m_CompleteImageSize")
                {
                    completeImageSizeOffset = checked((int)reader.Position);
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                }
                else if (node.m_Name == "m_StreamData")
                {
                    int end = nextSibling[i];
                    for (int c = i + 1; c < end; c++)
                    {
                        var child = nodes[c];
                        if (child.m_Name == "offset")
                        {
                            streamOffsetField = checked((int)reader.Position);
                            streamOffsetWidth = child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long" ? 8 : 4;
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                        else if (child.m_Name == "size")
                        {
                            streamSizeField = checked((int)reader.Position);
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                        else
                        {
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                    }
                    if ((node.m_MetaFlag & 0x4000) != 0)
                    {
                        reader.AlignStream();
                    }
                    i = end - 1;
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                }
            }
        }
        else
        {
            using var ms = new ReadOnlyMemoryStream(patchedObj);
            using var br = new EndianBinaryReader(ms, isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
            int editorPrefixSize = profile.GetEditorExtensionPrefixByteSize();
            ms.Position = editorPrefixSize;
            int nameLen = br.ReadInt32();
            ms.Position += nameLen;
            AlignStream4(ms);
            if (profile.VersionAtLeast(2017, 3))
            {
                if (profile.VersionLessThan(2023, 2))
                {
                    ms.Position += 5;
                }
                if (profile.VersionAtLeast(2020, 2))
                {
                    ms.Position += 1;
                }
                AlignStream4(ms);
            }
            ms.Position += 8; // m_Width + m_Height
            completeImageSizeOffset = checked((int)ms.Position);
            ms.Position += 4;
            if (profile.HasTextureMipsStripped) ms.Position += 4;
            if (profile.IsTuanjie)
            {
                ms.Position += 32;
                int fmtCount = br.ReadInt32();
                ms.Position += fmtCount * 4L;
            }
            ms.Position += 4; // m_TextureFormat
            ms.Position += profile.HasTextureMipCount ? 4 : 1;
            if (profile.HasTextureIsReadable) ms.Position += 1;
            if (profile.HasTextureIsPreProcessed) ms.Position += 1;
            if (profile.HasTextureMipmapLimitGroup)
            {
                ms.Position += 1;
                AlignStream4(ms);
                int groupLen = br.ReadInt32();
                ms.Position += groupLen;
                AlignStream4(ms);
            }
            else if (profile.HasTextureIgnoreMasterTextureLimit)
            {
                ms.Position += 1;
            }
            if (profile.HasTextureReadAllowed) ms.Position += 1;
            if (profile.HasTextureStreamingMipmaps) ms.Position += 1;
            AlignStream4(ms);
            if (profile.HasTextureStreamingMipmaps) ms.Position += 4;
            ms.Position += 8; // m_ImageCount + m_TextureDimension
            ms.Position += (profile.HasTextureWrapUVW ? 6 : 4) * 4;
            if (profile.HasTextureLightmapFormat) ms.Position += 4;
            if (profile.HasTextureColorSpace) ms.Position += 4;
            if (profile.HasTexturePlatformBlob)
            {
                int blobLen = br.ReadInt32();
                ms.Position += blobLen;
                AlignStream4(ms);
            }
            int inlineLen = br.ReadInt32();
            if (inlineLen != 0)
            {
                return false;
            }
            streamOffsetField = checked((int)ms.Position);
            streamOffsetWidth = profile.HasStreamingInfo64BitOffset ? 8 : 4;
            streamSizeField = streamOffsetField + streamOffsetWidth;
        }

        if (completeImageSizeOffset < 0 || streamOffsetField < 0 || streamSizeField < 0)
        {
            return false;
        }

        uint dummyComplete = ReadUInt32(patchedObj.AsSpan(completeImageSizeOffset, 4), isBigEndian);
        ulong dummyOffset = streamOffsetWidth == 8
            ? ReadUInt64(patchedObj.AsSpan(streamOffsetField, 8), isBigEndian)
            : ReadUInt32(patchedObj.AsSpan(streamOffsetField, 4), isBigEndian);
        uint dummySize = ReadUInt32(patchedObj.AsSpan(streamSizeField, 4), isBigEndian);
        int pathLenPos = streamSizeField + 4;
        if (dummyComplete != 1u || dummyOffset != 0UL || dummySize != 1u || pathLenPos + 4 > patchedObj.Length)
        {
            return false;
        }
        int pathLen = (int)ReadUInt32(patchedObj.AsSpan(pathLenPos, 4), isBigEndian);
        if (pathLen < 0 || pathLenPos + 4 + pathLen > patchedObj.Length)
        {
            return false;
        }
        string actualPath = Encoding.UTF8.GetString(patchedObj, pathLenPos + 4, pathLen);
        return string.Equals(actualPath, expectedStreamPath, StringComparison.Ordinal);
    }

    private static bool TryLocateAudioClipV5StreamOffsets(
        SerializedFile file,
        ObjectInfo localInfo,
        TypeTree? typeTree,
        byte[] patchedObj,
        bool isBigEndian,
        out int offsetField,
        out int offsetWidth,
        out int sizeField,
        out int sizeWidth)
    {
        offsetField = -1;
        offsetWidth = 0;
        sizeField = -1;
        sizeWidth = 0;

        if (typeTree is { m_Nodes.Count: > 0 })
        {
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            using var ms = new ReadOnlyMemoryStream(patchedObj);
            using var fr = FileReader.OpenPlain("audio_locate.assets", ms);
            fr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
            var localObjInfo = new ObjectInfo
            {
                byteStart = 0,
                byteSize = checked((uint)patchedObj.Length),
                typeID = localInfo.typeID,
                classID = localInfo.classID,
                m_PathID = localInfo.m_PathID,
                serializedType = localInfo.serializedType
            };
            var reader = new ObjectReader(fr, file, localObjInfo);
            reader.Reset();

            for (int i = 1; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.m_Name == "m_Resource")
                {
                    int end = nextSibling[i];
                    for (int c = i + 1; c < end; c++)
                    {
                        var child = nodes[c];
                        if (child.m_Name == "m_Offset")
                        {
                            offsetField = checked((int)reader.Position);
                            offsetWidth = child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long" ? 8 : 4;
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                        else if (child.m_Name == "m_Size")
                        {
                            sizeField = checked((int)reader.Position);
                            sizeWidth = child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long" ? 8 : 4;
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                        else
                        {
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                    }
                    break;
                }
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            }
        }
        else if (patchedObj.Length >= 20)
        {
            offsetField = patchedObj.Length - 20;
            offsetWidth = 8;
            sizeField = patchedObj.Length - 12;
            sizeWidth = 8;
        }

        if (offsetField < 0 || sizeField < 0)
        {
            return false;
        }

        ulong dummyOffset = offsetWidth == 8
            ? ReadUInt64(patchedObj.AsSpan(offsetField, 8), isBigEndian)
            : ReadUInt32(patchedObj.AsSpan(offsetField, 4), isBigEndian);
        ulong dummySize = sizeWidth == 8
            ? ReadUInt64(patchedObj.AsSpan(sizeField, 8), isBigEndian)
            : ReadUInt32(patchedObj.AsSpan(sizeField, 4), isBigEndian);
        return dummyOffset == 0UL && dummySize == 1UL;
    }

    private static void VerifyTypeTreeConsumption(SerializedFile serializedFile, ObjectInfo targetInfo, FileReader fr)
    {
        if (targetInfo.serializedType?.m_Type is not { m_Nodes.Count: > 0 } typeTree)
        {
            return;
        }

        var ttReader = new ObjectReader(fr, serializedFile, targetInfo);
        ttReader.Reset();
        TypeTreeHelper.ReadType(typeTree, ttReader);
        if (ttReader.Position - targetInfo.byteStart != targetInfo.byteSize)
        {
            throw new InvalidDataException(
                $"Edited {(ClassIDType)targetInfo.classID} PathID {targetInfo.m_PathID} TypeTree consumed {ttReader.Position - targetInfo.byteStart} of {targetInfo.byteSize} bytes.");
        }
    }

    private static long ResolveMaxTextureStreamingOffset(UnityFormatProfile profile, TypeTree? typeTree)
    {
        long maxOffset = profile.MaxStreamingInfoOffset;
        if (typeTree is { m_Nodes.Count: > 0 })
        {
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            for (int i = 1; i < nodes.Count; i++)
            {
                if (nodes[i].m_Level == 1 && nodes[i].m_Name == "m_StreamData")
                {
                    int end = nextSibling[i];
                    for (int c = i + 1; c < end; c++)
                    {
                        if (nodes[c].m_Name == "offset")
                        {
                            bool is64Bit = nodes[c].m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long";
                            if (!is64Bit)
                            {
                                maxOffset = Math.Min(maxOffset, uint.MaxValue);
                            }
                            break;
                        }
                    }
                    break;
                }
            }
        }
        return maxOffset;
    }

    private static bool HasTopLevelNode(TypeTree typeTree, string nodeName)
    {
        var nodes = typeTree.m_Nodes;
        for (int i = 1; i < nodes.Count; i++)
        {
            if (nodes[i].m_Level == 1 && nodes[i].m_Name == nodeName)
            {
                return true;
            }
        }
        return false;
    }

    public static ObjectInfo CreateLocalObjectInfo(ObjectInfo target) => new()
    {
        byteStart = 0,
        byteSize = target.byteSize,
        typeID = target.typeID,
        classID = target.classID,
        isDestroyed = target.isDestroyed,
        stripped = target.stripped,
        m_PathID = target.m_PathID,
        serializedType = target.serializedType
    };

    public static bool AllowBigEndianForFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return false;
        }
        string fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
        {
            return false;
        }
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < 12)
        {
            return false;
        }
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static void AlignStream4(Stream s)
    {
        long mod = s.Position & 3L;
        if (mod != 0)
        {
            s.Position += 4 - mod;
        }
    }

    private static int ReadInt32(Stream source, bool bigEndian)
    {
        Span<byte> field = stackalloc byte[4];
        source.ReadExactly(field);
        return bigEndian ? BinaryPrimitives.ReadInt32BigEndian(field) : BinaryPrimitives.ReadInt32LittleEndian(field);
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span);

    private static ulong ReadUInt64(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(span) : BinaryPrimitives.ReadUInt64LittleEndian(span);
}
