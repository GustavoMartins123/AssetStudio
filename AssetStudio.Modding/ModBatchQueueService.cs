#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.Modding
{
    public sealed record ModBatchQueuedItem(
        string Id,
        DateTimeOffset QueuedUtc,
        string SourceFilePath,
        string? SerializedEntryName,
        string AssetType,
        string AssetName,
        long PathId,
        string? ProjectRoot,
        string? CatalogPath,
        string Summary,
        BatchEditOperation Operation)
    {
        public static ModBatchQueuedItem Create(
            string sourceFilePath,
            string? serializedEntryName,
            string assetType,
            string assetName,
            long pathId,
            string summary,
            BatchEditOperation operation,
            string? projectRoot = null,
            string? catalogPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceFilePath))
            {
                throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
            }
            if (string.IsNullOrWhiteSpace(assetType))
            {
                throw new ArgumentException("Asset type is required.", nameof(assetType));
            }
            ArgumentNullException.ThrowIfNull(operation);

            string fullSource = Path.GetFullPath(sourceFilePath.Trim());
            string resolvedName = string.IsNullOrWhiteSpace(assetName)
                ? string.Create(CultureInfo.InvariantCulture, $"{assetType.Trim()} #{pathId}")
                : assetName.Trim();
            string resolvedSummary = string.IsNullOrWhiteSpace(summary) ? assetType.Trim() : summary.Trim();
            string? normalizedProjectRoot = string.IsNullOrWhiteSpace(projectRoot)
                ? null
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot.Trim()));
            string? normalizedCatalogPath = string.IsNullOrWhiteSpace(catalogPath)
                ? null
                : Path.GetFullPath(catalogPath.Trim());

            return new ModBatchQueuedItem(
                Id: Guid.NewGuid().ToString("N"),
                QueuedUtc: DateTimeOffset.UtcNow,
                SourceFilePath: fullSource,
                SerializedEntryName: string.IsNullOrWhiteSpace(serializedEntryName) ? null : serializedEntryName.Trim(),
                AssetType: assetType.Trim(),
                AssetName: resolvedName,
                PathId: pathId,
                ProjectRoot: normalizedProjectRoot,
                CatalogPath: normalizedCatalogPath,
                Summary: resolvedSummary,
                Operation: operation);
        }
    }

    public sealed record ModBatchQueueExecutionFileResult(
        string SourceFilePath,
        string EditedFilePath,
        string BackupFilePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        int OperationCount,
        int ModifiedEntryCount,
        string? ReEncryptedProfileId,
        IReadOnlyList<string> SidecarPaths,
        AddressablesCatalogUpdateResult? CatalogUpdate)
    {
        public string? ContainerSignature { get; init; }
        public ContainerStorageKind ContainerStorageKind { get; init; } = ContainerStorageKind.Unknown;
        public uint? ContainerFormatVersion { get; init; }
        public bool IsLegacyBundle { get; init; }
        public bool IsSplitArchive { get; init; }
        public UnityFsCompressionMode CompressionMode { get; init; } = UnityFsCompressionMode.None;
    }

    public sealed record ModBatchQueueGroupFailure(
        string SourceFilePath,
        string DiagnosticCode,
        string Message,
        IReadOnlyList<string> ItemIds);

    public sealed record ModBatchQueueExecutionResult(
        string OutputRootDirectory,
        IReadOnlyList<ModBatchQueueExecutionFileResult> Files,
        string? CreatedModPackagePath,
        int TotalOperationsApplied,
        int TotalFilesRepacked)
    {
        public IReadOnlyList<ModBatchQueueGroupFailure> FailedFiles { get; init; } = Array.Empty<ModBatchQueueGroupFailure>();
    }

    /// <summary>
    /// Thread-safe pure C# service that stages heterogeneous multi-asset edits for single-pass
    /// repacking/re-encryption via <see cref="BatchAssetEditor"/> and optional direct <c>.asmod</c>
    /// package generation.
    /// </summary>
    public sealed class ModBatchQueueService
    {
        public static ModBatchQueueService Default { get; } = new();

        private readonly object _sync = new();
        private readonly List<ModBatchQueuedItem> _items = new();

        public ModBatchQueueService()
        {
        }

        public event Action? QueueChanged;

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _items.Count;
                }
            }
        }

        public IReadOnlyList<ModBatchQueuedItem> GetSnapshot()
        {
            lock (_sync)
            {
                return _items.Count == 0
                    ? Array.Empty<ModBatchQueuedItem>()
                    : _items.ToArray();
            }
        }

        public ModBatchQueuedItem Enqueue(ModBatchQueuedItem item, bool replaceExistingSameTarget = false)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (string.IsNullOrWhiteSpace(item.SourceFilePath))
            {
                throw new ArgumentException("Queued item source file path is required.", nameof(item));
            }
            if (item.Operation == null)
            {
                throw new ArgumentException("Queued item batch operation is required.", nameof(item));
            }

            string normalizedSource = Path.GetFullPath(item.SourceFilePath.Trim());
            string normalizedId = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id.Trim();
            DateTimeOffset normalizedTime = item.QueuedUtc == default ? DateTimeOffset.UtcNow : item.QueuedUtc;
            string normalizedAssetType = string.IsNullOrWhiteSpace(item.AssetType) ? InferAssetType(item.Operation) : item.AssetType.Trim();
            string normalizedAssetName = string.IsNullOrWhiteSpace(item.AssetName)
                ? string.Create(CultureInfo.InvariantCulture, $"{normalizedAssetType} #{item.PathId}")
                : item.AssetName.Trim();
            string? normalizedEntry = string.IsNullOrWhiteSpace(item.SerializedEntryName) ? null : item.SerializedEntryName.Trim();
            string? normalizedProject = string.IsNullOrWhiteSpace(item.ProjectRoot)
                ? null
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.ProjectRoot.Trim()));
            string? normalizedCatalog = string.IsNullOrWhiteSpace(item.CatalogPath)
                ? null
                : Path.GetFullPath(item.CatalogPath.Trim());

            var normalizedItem = item with
            {
                Id = normalizedId,
                QueuedUtc = normalizedTime,
                SourceFilePath = normalizedSource,
                SerializedEntryName = normalizedEntry,
                AssetType = normalizedAssetType,
                AssetName = normalizedAssetName,
                ProjectRoot = normalizedProject,
                CatalogPath = normalizedCatalog,
                Summary = string.IsNullOrWhiteSpace(item.Summary)
                    ? DescribeOperationFallback(item.Operation, normalizedAssetType)
                    : item.Summary.Trim()
            };

            lock (_sync)
            {
                if (replaceExistingSameTarget)
                {
                    int existingIdx = _items.FindIndex(existing =>
                        string.Equals(existing.SourceFilePath, normalizedItem.SourceFilePath, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing.SerializedEntryName ?? string.Empty, normalizedItem.SerializedEntryName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                        && existing.PathId == normalizedItem.PathId
                        && string.Equals(existing.AssetType, normalizedItem.AssetType, StringComparison.OrdinalIgnoreCase));

                    if (existingIdx >= 0)
                    {
                        _items[existingIdx] = normalizedItem;
                    }
                    else
                    {
                        _items.Add(normalizedItem);
                    }
                }
                else
                {
                    _items.Add(normalizedItem);
                }
            }

            QueueChanged?.Invoke();
            return normalizedItem;
        }

        public bool Remove(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }

            bool removed;
            lock (_sync)
            {
                int idx = _items.FindIndex(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    _items.RemoveAt(idx);
                    removed = true;
                }
                else
                {
                    removed = false;
                }
            }

            if (removed)
            {
                QueueChanged?.Invoke();
            }

            return removed;
        }

        public void Clear()
        {
            bool hadItems;
            lock (_sync)
            {
                hadItems = _items.Count > 0;
                _items.Clear();
            }

            if (hadItems)
            {
                QueueChanged?.Invoke();
            }
        }

        public IReadOnlyList<IGrouping<string, ModBatchQueuedItem>> GroupBySourceFile()
        {
            var snapshot = GetSnapshot();
            return snapshot
                .GroupBy(static item => Path.GetFullPath(item.SourceFilePath), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public ModBatchQueueExecutionResult ExecuteQueue(
            string outputRootDirectory,
            UnityFsCompressionMode? compression = null,
            bool clearQueueOnSuccess = true,
            bool alsoBuildModPackage = false,
            string? gameRootForModPackage = null,
            ModPatchMetadata? modPackageMetadata = null,
            string? modPackageOutputPath = null,
            ModHistoryStore? historyStore = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(outputRootDirectory))
            {
                throw new ArgumentException("Output root directory is required.", nameof(outputRootDirectory));
            }

            cancellationToken.ThrowIfCancellationRequested();

            var snapshot = GetSnapshot();
            if (snapshot.Count == 0)
            {
                throw new InvalidOperationException("The batch queue is empty.");
            }

            string fullOutputRoot = Path.GetFullPath(outputRootDirectory.Trim());
            var groups = snapshot
                .GroupBy(static item => Path.GetFullPath(item.SourceFilePath), StringComparer.OrdinalIgnoreCase)
                .ToArray();

            string? fullGameRoot = null;
            string? resolvedPackagePath = null;
            ModPatchMetadata? resolvedMetadata = null;

            if (alsoBuildModPackage)
            {
                if (string.IsNullOrWhiteSpace(gameRootForModPackage))
                {
                    throw new ArgumentException(
                        "A target game root directory is required when building a .asmod package from the batch queue.",
                        nameof(gameRootForModPackage));
                }

                fullGameRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRootForModPackage.Trim()));
                if (!Directory.Exists(fullGameRoot))
                {
                    throw new DirectoryNotFoundException($"Game root directory not found: '{fullGameRoot}'.");
                }

                // Pre-validate every queued source file (and any adjacent catalog we will update) sits inside gameRootForModPackage
                foreach (var group in groups)
                {
                    string fullSource = group.Key;
                    EnsurePathIsStrictlyInsideRoot(fullSource, fullGameRoot, "Queued source file");

                    string? groupCatalog = group
                        .Select(static x => x.CatalogPath)
                        .FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
                    if (!string.IsNullOrWhiteSpace(groupCatalog))
                    {
                        EnsurePathIsStrictlyInsideRoot(Path.GetFullPath(groupCatalog), fullGameRoot, "Addressables catalog");
                    }
                }

                resolvedMetadata = modPackageMetadata ?? BuildDefaultModPackageMetadata(fullGameRoot, snapshot);
                resolvedPackagePath = string.IsNullOrWhiteSpace(modPackageOutputPath)
                    ? AllocateUniqueModPackagePath(fullOutputRoot, resolvedMetadata.Id)
                    : Path.GetFullPath(modPackageOutputPath.Trim());
            }

            var groupProbes = new Dictionary<string, ContainerCapabilityProbeResult>(groups.Length, StringComparer.OrdinalIgnoreCase);
            var failedGroups = new List<(ModBatchQueueGroupFailure Failure, Exception Exception)>();
            var runnableGroups = new List<IGrouping<string, ModBatchQueuedItem>>(groups.Length);
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fullSource = group.Key;
                try
                {
                    if (!File.Exists(fullSource))
                    {
                        throw new FileNotFoundException($"Queued source file not found: '{fullSource}'.", fullSource);
                    }

                    string? sourceDir = Path.GetDirectoryName(fullSource);
                    try
                    {
                        DecryptionHelper.LoadLocalProfilesAndPlugins(sourceDir);
                    }
                    catch (Exception decEx) when (decEx is not OperationCanceledException)
                    {
                        var decDiag = DiagnosticExceptionClassifier.Classify(decEx, AssetOperationStage.Read, filePath: sourceDir);
                        Logger.Warning(
                            $"[{decDiag.Code}] Failed to load local decryption profiles/plugins from '{sourceDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(decEx)}");
                    }

                    var probe = EditedCopyFiles.ProbeContainer(fullSource);
                    if (!probe.CanRepack)
                    {
                        throw new NotSupportedException(
                            $"Queued container '{fullSource}' is ReadOnly ({probe.StorageKind}, {probe.CompressionKind}): {probe.DiagnosticReason}");
                    }

                    bool groupIsBundle = EditedCopyFiles.IsBundleContainer(probe)
                        || (probe.StorageKind == ContainerStorageKind.Unknown && EditedCopyFiles.ProbeIsUnityBundle(fullSource));
                    if (groupIsBundle
                        && compression.HasValue
                        && probe.SupportedOutputCompressions.Count > 0
                        && !probe.SupportedOutputCompressions.Contains(compression.Value))
                    {
                        string containerLabel = !string.IsNullOrWhiteSpace(probe.BundleSignature)
                            ? $"{probe.BundleSignature} v{probe.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                            : probe.StorageKind.ToString();
                        throw new NotSupportedException(
                            $"Requested compression '{compression.Value}' is not supported for {containerLabel} ('{Path.GetFileName(fullSource)}'). Supported output compressions: {string.Join(", ", probe.SupportedOutputCompressions)}.");
                    }

                    groupProbes[fullSource] = probe;
                    runnableGroups.Add(group);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullSource);
                    var summary = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    Logger.Error($"[{classified.Code}] Batch queue preflight failed for '{fullSource}': {summary}", ex);
                    failedGroups.Add((
                        new ModBatchQueueGroupFailure(
                            fullSource,
                            classified.Code,
                            summary,
                            group.Select(static x => x.Id).ToArray()),
                        ex));
                }
            }

            if (runnableGroups.Count == 0 && failedGroups.Count > 0)
            {
                if (failedGroups.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failedGroups[0].Exception).Throw();
                }

                throw new AggregateException(
                    $"All {failedGroups.Count} queued source file(s) failed preflight validation.",
                    failedGroups.Select(static f => f.Exception));
            }

            Directory.CreateDirectory(fullOutputRoot);

            var lockKeySet = new HashSet<string>(ResourceAccessCoordinator.KeyComparer);
            foreach (var group in runnableGroups)
            {
                var probe = groupProbes[group.Key];
                string canonicalSourcePath = probe.StorageKind == ContainerStorageKind.SplitArchive && !string.IsNullOrWhiteSpace(probe.FilePath)
                    ? probe.FilePath
                    : group.Key;
                lockKeySet.Add(ResourceAccessCoordinator.FileKey(canonicalSourcePath));
                string? groupCatalog = group
                    .Select(static x => x.CatalogPath)
                    .FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
                if (!string.IsNullOrWhiteSpace(groupCatalog))
                {
                    lockKeySet.Add(ResourceAccessCoordinator.FileKey(Path.GetFullPath(groupCatalog)));
                }
            }

            if (alsoBuildModPackage && !string.IsNullOrWhiteSpace(modPackageOutputPath) && !string.IsNullOrWhiteSpace(resolvedPackagePath))
            {
                lockKeySet.Add(ResourceAccessCoordinator.ExportFileKey(resolvedPackagePath));
            }

            var sortedLockKeys = lockKeySet.OrderBy(static k => k, ResourceAccessCoordinator.KeyComparer).ToArray();
            var acquiredLocks = new List<IDisposable>(sortedLockKeys.Length);
            var fileResults = new List<ModBatchQueueExecutionFileResult>(runnableGroups.Count);
            var succeededItemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var latestCatalogBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pendingCatalogGroups = new Dictionary<string, List<PendingCatalogBundleUpdate>>(StringComparer.OrdinalIgnoreCase);
            var pendingHistoryItems = new List<PendingHistoryRecord>();
            int totalOpsApplied = 0;
            string? createdModPackagePath = null;

            try
            {
                for (int i = 0; i < sortedLockKeys.Length; i++)
                {
                    acquiredLocks.Add(ResourceAccessCoordinator.Shared.AcquireWrite(sortedLockKeys[i], cancellationToken));
                }

                using var ownedKeyScope = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(sortedLockKeys);

                foreach (var group in runnableGroups)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string fullSource = group.Key;
                    var probe = groupProbes[fullSource];
                    var groupItems = group.ToArray();
                    try
                    {
                        bool isBundle = EditedCopyFiles.IsBundleContainer(probe)
                            || (probe.StorageKind == ContainerStorageKind.Unknown && EditedCopyFiles.ProbeIsUnityBundle(fullSource));
                        string? reEncryptedProfileId = !string.IsNullOrWhiteSpace(probe.ReEncryptProfileId)
                            ? probe.ReEncryptProfileId
                            : EditedCopyFiles.TryResolveReEncryptedProfileId(fullSource, isBundle);

                        var operations = groupItems.Select(static x => x.Operation).ToArray();
                        string? sourceCatalogPath = groupItems
                            .Select(static x => x.CatalogPath)
                            .FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
                        string? fullSourceCatalog = !string.IsNullOrWhiteSpace(sourceCatalogPath)
                            ? Path.GetFullPath(sourceCatalogPath)
                            : null;

                        string sourceFileName = Path.GetFileName(probe.StorageKind == ContainerStorageKind.SplitArchive && !string.IsNullOrWhiteSpace(probe.FilePath)
                            ? probe.FilePath
                            : fullSource);
                        string safeBase = AssetExportHelper.FixFileName(Path.GetFileNameWithoutExtension(sourceFileName));
                        if (string.IsNullOrWhiteSpace(safeBase))
                        {
                            safeBase = "asset";
                        }

                        string allocatedOutputDir = EditedCopyFiles.AllocateUniqueSubdirectory(fullOutputRoot, $"batch_{safeBase}");
                        var plan = EditedCopyEngine.PrepareForOutputDirectory(
                            new EditedCopyTarget { SourceFilePath = fullSource, Compression = compression, HistoryStore = historyStore },
                            allocatedOutputDir,
                            isBundle,
                            reEncryptedProfileId,
                            probe);
                        var outcome = EditedCopyEngine.ExecuteBatch(
                            plan,
                            operations,
                            cancellationToken,
                            static _ => null,
                            ".assetstudio-batch-");

                        var batchResult = outcome.EditResult;
                        reEncryptedProfileId = outcome.ReEncryptedProfileId;
                        string outputDir = outcome.OutputDirectory;
                        string finalEdited = outcome.EditedFilePath;
                        string finalBackup = outcome.BackupFilePath;
                        string[] finalSidecars = !isBundle
                            ? batchResult.SidecarPaths.Select(p => Path.Combine(outputDir, Path.GetFileName(p))).ToArray()
                            : batchResult.SidecarPaths.ToArray();

                        int fileResultIndex = fileResults.Count;
                        if (outcome.IsBundle && !string.IsNullOrWhiteSpace(fullSourceCatalog) && File.Exists(fullSourceCatalog))
                        {
                            if (!pendingCatalogGroups.TryGetValue(fullSourceCatalog, out var catList))
                            {
                                catList = new List<PendingCatalogBundleUpdate>();
                                pendingCatalogGroups[fullSourceCatalog] = catList;
                            }
                            catList.Add(new PendingCatalogBundleUpdate(
                                fileResultIndex,
                                group.Key,
                                groupItems.Select(static x => x.Id).ToArray(),
                                finalEdited,
                                outputDir,
                                batchResult.BundleRepackResult?.UncompressedPayloadCrc32,
                                batchResult.BundleRepackResult?.CompressedFileSize));
                        }

                        for (int i = 0; i < groupItems.Length; i++)
                        {
                            var queuedItem = groupItems[i];
                            string opSummary = i < batchResult.AppliedOperations.Count
                                ? batchResult.AppliedOperations[i].Summary
                                : queuedItem.Summary;
                            string historySummary = groupItems.Length > 1
                                ? string.Create(CultureInfo.InvariantCulture, $"[Batch {i + 1}/{groupItems.Length}] {opSummary}")
                                : string.Create(CultureInfo.InvariantCulture, $"[Batch] {opSummary}");

                            pendingHistoryItems.Add(new PendingHistoryRecord(
                                fileResultIndex,
                                queuedItem.ProjectRoot ?? fullGameRoot,
                                queuedItem.AssetType,
                                queuedItem.AssetName,
                                queuedItem.PathId,
                                outcome.Plan.FullSource,
                                finalEdited,
                                finalBackup,
                                outputDir,
                                reEncryptedProfileId,
                                historySummary,
                                outcome.ContainerSignature,
                                outcome.ContainerStorageKind.ToString(),
                                outcome.ContainerFormatVersion,
                                outcome.IsBundle ? outcome.EffectiveCompression.ToString() : UnityFsCompressionMode.None.ToString()));
                        }

                        for (int i = 0; i < groupItems.Length; i++)
                        {
                            succeededItemIds.Add(groupItems[i].Id);
                        }

                        totalOpsApplied += batchResult.AppliedOperationCount;
                        fileResults.Add(new ModBatchQueueExecutionFileResult(
                            SourceFilePath: outcome.Plan.FullSource,
                            EditedFilePath: finalEdited,
                            BackupFilePath: finalBackup,
                            OutputDirectory: outputDir,
                            IsUnityFsBundle: outcome.IsUnityFsBundle,
                            OperationCount: batchResult.AppliedOperationCount,
                            ModifiedEntryCount: batchResult.ModifiedEntryCount,
                            ReEncryptedProfileId: reEncryptedProfileId,
                            SidecarPaths: finalSidecars,
                            CatalogUpdate: null)
                        {
                            ContainerSignature = outcome.ContainerSignature,
                            ContainerStorageKind = outcome.ContainerStorageKind,
                            ContainerFormatVersion = outcome.ContainerFormatVersion,
                            IsLegacyBundle = outcome.IsLegacyBundle,
                            IsSplitArchive = outcome.IsSplitArchive,
                            CompressionMode = outcome.IsBundle ? outcome.EffectiveCompression : UnityFsCompressionMode.None
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Export, filePath: fullSource);
                        var summary = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                        Logger.Error($"[{classified.Code}] Batch queue execution failed for '{fullSource}': {summary}", ex);
                        failedGroups.Add((
                            new ModBatchQueueGroupFailure(
                                fullSource,
                                classified.Code,
                                summary,
                                groupItems.Select(static x => x.Id).ToArray()),
                            ex));
                    }
                }

                // Coalesce Addressables catalog updates so each source catalog is rewritten, backed up, swapped, and verified once.
                var failedFileResultIndices = new HashSet<int>();
                foreach (var (fullSourceCatalog, catUpdates) in pendingCatalogGroups)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (catUpdates.Count == 0)
                    {
                        continue;
                    }

                    string outputCatalogPath = Path.Combine(catUpdates[^1].OutputDirectory, Path.GetFileName(fullSourceCatalog));
                    AddressablesCatalogUpdateResult? catalogResult = null;
                    try
                    {
                        if (catUpdates.Count == 1)
                        {
                            var single = catUpdates[0];
                            catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                                fullSourceCatalog,
                                single.EditedBundlePath,
                                outputCatalogPath,
                                new AddressablesCatalogUpdateOptions
                                {
                                    ExplicitCrc32 = single.ExplicitCrc32,
                                    ExplicitBundleSize = single.ExplicitBundleSize,
                                    UpdateBundleHash = false,
                                    UpdateSidecarHash = true,
                                    CreateSidecarHashIfMissing = false,
                                    OverwriteOutput = false,
                                    CreateBackup = true
                                });
                        }
                        else
                        {
                            catalogResult = CoalescedCatalogUpdater.UpdateCatalogForBundles(
                                fullSourceCatalog,
                                catUpdates,
                                outputCatalogPath);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Export, filePath: fullSourceCatalog);
                        var summary = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                        Logger.Error($"[{classified.Code}] Failed coalesced catalog update for '{fullSourceCatalog}': {summary}", ex);
                        for (int u = 0; u < catUpdates.Count; u++)
                        {
                            var failedUpdate = catUpdates[u];
                            failedFileResultIndices.Add(failedUpdate.FileResultIndex);
                            for (int idIdx = 0; idIdx < failedUpdate.ItemIds.Count; idIdx++)
                            {
                                succeededItemIds.Remove(failedUpdate.ItemIds[idIdx]);
                            }
                            failedGroups.Add((new ModBatchQueueGroupFailure(failedUpdate.GroupKey, classified.Code, summary, failedUpdate.ItemIds), ex));
                        }
                        continue;
                    }

                    if (catalogResult != null)
                    {
                        latestCatalogBySource[fullSourceCatalog] = catalogResult.OutputCatalogPath;
                        for (int u = 0; u < catUpdates.Count; u++)
                        {
                            int idx = catUpdates[u].FileResultIndex;
                            fileResults[idx] = fileResults[idx] with { CatalogUpdate = catalogResult };
                        }
                    }
                }

                for (int h = 0; h < pendingHistoryItems.Count; h++)
                {
                    var rec = pendingHistoryItems[h];
                    if (failedFileResultIndices.Contains(rec.FileResultIndex))
                    {
                        continue;
                    }
                    bool catalogUpdated = rec.FileResultIndex < fileResults.Count && fileResults[rec.FileResultIndex].CatalogUpdate != null;
                    EditedCopyFiles.TryRecordAssetEdit(
                        historyStore,
                        rec.ProjectRoot,
                        assetType: rec.AssetType,
                        assetName: rec.AssetName,
                        pathId: rec.PathId,
                        fullSource: rec.FullSource,
                        finalEdited: rec.FinalEdited,
                        finalBackup: rec.FinalBackup,
                        outputDir: rec.OutputDir,
                        catalogUpdated: catalogUpdated,
                        reEncryptedProfileId: rec.ReEncryptedProfileId,
                        summary: rec.Summary,
                        containerSignature: rec.ContainerSignature,
                        containerStorageKind: rec.ContainerStorageKind,
                        containerFormatVersion: rec.ContainerFormatVersion,
                        compressionMode: rec.CompressionMode);
                }

                if (failedFileResultIndices.Count > 0)
                {
                    var remainingResults = new List<ModBatchQueueExecutionFileResult>(fileResults.Count - failedFileResultIndices.Count);
                    int adjustedOps = 0;
                    for (int i = 0; i < fileResults.Count; i++)
                    {
                        if (failedFileResultIndices.Contains(i))
                        {
                            continue;
                        }
                        remainingResults.Add(fileResults[i]);
                        adjustedOps += fileResults[i].OperationCount;
                    }
                    fileResults = remainingResults;
                    totalOpsApplied = adjustedOps;
                }

                if (fileResults.Count == 0 && failedGroups.Count > 0)
                {
                    if (failedGroups.Count == 1)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failedGroups[0].Exception).Throw();
                    }

                    throw new AggregateException(
                        $"All {failedGroups.Count} queued source file(s) failed during batch execution.",
                        failedGroups.Select(static f => f.Exception));
                }

                if (alsoBuildModPackage && fullGameRoot != null && resolvedPackagePath != null && resolvedMetadata != null && fileResults.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (failedGroups.Count > 0)
                    {
                        Logger.Warning(
                            $"Building mod package '{resolvedPackagePath}' from {fileResults.Count} succeeded file(s); {failedGroups.Count} failed file(s) were skipped and remain queued.");
                    }
                    createdModPackagePath = BuildModPackageFromBatchResults(
                        fullOutputRoot,
                        fullGameRoot,
                        fileResults,
                        latestCatalogBySource,
                        resolvedMetadata,
                        resolvedPackagePath);
                }
            }
            finally
            {
                for (int i = acquiredLocks.Count - 1; i >= 0; i--)
                {
                    acquiredLocks[i].Dispose();
                }
            }

            if (clearQueueOnSuccess && succeededItemIds.Count > 0)
            {
                bool removedAny;
                lock (_sync)
                {
                    removedAny = _items.RemoveAll(x => succeededItemIds.Contains(x.Id)) > 0;
                }

                if (removedAny)
                {
                    QueueChanged?.Invoke();
                }
            }

            return new ModBatchQueueExecutionResult(
                OutputRootDirectory: fullOutputRoot,
                Files: fileResults,
                CreatedModPackagePath: createdModPackagePath,
                TotalOperationsApplied: totalOpsApplied,
                TotalFilesRepacked: fileResults.Count)
            {
                FailedFiles = failedGroups.Select(static f => f.Failure).ToArray()
            };
        }

        private static string BuildModPackageFromBatchResults(
            string fullOutputRoot,
            string fullGameRoot,
            IReadOnlyList<ModBatchQueueExecutionFileResult> fileResults,
            IReadOnlyDictionary<string, string> latestCatalogBySource,
            ModPatchMetadata metadata,
            string modPackageOutputPath)
        {
            string pkgStageRoot = Path.Combine(fullOutputRoot, $".assetstudio-modpkg-{Guid.NewGuid():N}");
            string origStage = Path.Combine(pkgStageRoot, "orig");
            string modStage = Path.Combine(pkgStageRoot, "mod");
            Directory.CreateDirectory(origStage);
            Directory.CreateDirectory(modStage);

            try
            {
                foreach (var fileResult in fileResults)
                {
                    if (fileResult.IsSplitArchive && UnitySplitArchive.IsFragment(fileResult.SourceFilePath))
                    {
                        string sourceStem = Path.ChangeExtension(fileResult.SourceFilePath, null);
                        string editedStem = Path.ChangeExtension(fileResult.EditedFilePath, null);
                        for (int partIdx = 0; partIdx < 10_000; partIdx++)
                        {
                            string suffix = ".split" + partIdx.ToString(CultureInfo.InvariantCulture);
                            string origPart = sourceStem + suffix;
                            string modPart = editedStem + suffix;
                            string bakPart = modPart + ".bak";
                            bool hasOrig = File.Exists(bakPart) || File.Exists(origPart);
                            bool hasMod = File.Exists(modPart);
                            if (!hasOrig && !hasMod)
                            {
                                break;
                            }

                            string relPart = EnsurePathIsStrictlyInsideRoot(origPart, fullGameRoot, "Edited split fragment");
                            if (hasOrig)
                            {
                                CopyFileToStage(File.Exists(bakPart) ? bakPart : origPart, Path.Combine(origStage, relPart));
                            }
                            if (hasMod)
                            {
                                CopyFileToStage(modPart, Path.Combine(modStage, relPart));
                            }
                        }
                    }
                    else
                    {
                        string relPath = EnsurePathIsStrictlyInsideRoot(fileResult.SourceFilePath, fullGameRoot, "Edited source file");
                        CopyFileToStage(fileResult.BackupFilePath, Path.Combine(origStage, relPath));
                        CopyFileToStage(fileResult.EditedFilePath, Path.Combine(modStage, relPath));
                    }

                    bool isBundleFile = fileResult.IsUnityFsBundle
                        || fileResult.IsLegacyBundle
                        || !string.IsNullOrEmpty(fileResult.ContainerSignature);
                    if (!isBundleFile)
                    {
                        string? sourceDir = Path.GetDirectoryName(fileResult.SourceFilePath);
                        foreach (string editedSidecar in fileResult.SidecarPaths)
                        {
                            if (!File.Exists(editedSidecar))
                            {
                                continue;
                            }

                            string sidecarFileName = Path.GetFileName(editedSidecar);
                            string targetSidecarInGame = Path.Combine(sourceDir ?? fullGameRoot, sidecarFileName);
                            string relSidecar = EnsurePathIsStrictlyInsideRoot(targetSidecarInGame, fullGameRoot, "Standalone sidecar");

                            if (File.Exists(targetSidecarInGame))
                            {
                                CopyFileToStage(targetSidecarInGame, Path.Combine(origStage, relSidecar));
                            }
                            CopyFileToStage(editedSidecar, Path.Combine(modStage, relSidecar));
                        }
                    }
                }

                foreach (var (fullCatalogSource, latestUpdatedCatalog) in latestCatalogBySource)
                {
                    if (!File.Exists(fullCatalogSource) || !File.Exists(latestUpdatedCatalog))
                    {
                        continue;
                    }

                    string relCatalog = EnsurePathIsStrictlyInsideRoot(fullCatalogSource, fullGameRoot, "Addressables catalog");
                    CopyFileToStage(fullCatalogSource, Path.Combine(origStage, relCatalog));
                    CopyFileToStage(latestUpdatedCatalog, Path.Combine(modStage, relCatalog));
                }

                ModPatchPackage.CreatePackageFromDirectoryDiff(
                    origStage,
                    modStage,
                    metadata,
                    modPackageOutputPath,
                    asZipArchive: true);

                return modPackageOutputPath;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(pkgStageRoot))
                    {
                        Directory.Delete(pkgStageRoot, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        private static void CopyFileToStage(string sourcePath, string destinationPath)
        {
            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.Copy(sourcePath, destinationPath, overwrite: true);
        }

        private static string EnsurePathIsStrictlyInsideRoot(string candidateFullPath, string normalizedRoot, string label)
        {
            string relative = Path.GetRelativePath(normalizedRoot, candidateFullPath);
            if (string.IsNullOrWhiteSpace(relative)
                || Path.IsPathRooted(relative)
                || relative == "."
                || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"{label} '{candidateFullPath}' is outside the selected game root '{normalizedRoot}'. " +
                    "All queued files must belong to the chosen game root directory to generate a .asmod package.");
            }

            return relative;
        }

        private static ModPatchMetadata BuildDefaultModPackageMetadata(string fullGameRoot, IReadOnlyList<ModBatchQueuedItem> snapshot)
        {
            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullGameRoot));
            if (string.IsNullOrWhiteSpace(folderName))
            {
                folderName = "batch_mod";
            }

            string modId = AssetExportHelper.FixFileName(folderName).ToLowerInvariant().Replace(' ', '-');
            if (string.IsNullOrWhiteSpace(modId))
            {
                modId = "batch-mod";
            }

            var typeBreakdown = snapshot
                .GroupBy(static item => string.IsNullOrWhiteSpace(item.AssetType) ? InferAssetType(item.Operation) : item.AssetType.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(static g => string.Create(CultureInfo.InvariantCulture, $"{g.Count()} {g.Key}"))
                .ToArray();

            string description = typeBreakdown.Length > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Generated from {snapshot.Count} batch-queued edit(s) ({string.Join(", ", typeBreakdown)}).")
                : string.Create(CultureInfo.InvariantCulture, $"Generated from {snapshot.Count} batch-queued edit(s).");

            return new ModPatchMetadata(
                Id: $"{modId}-batch",
                Name: $"{folderName} Batch Mod",
                Version: "1.0.0",
                Description: description);
        }

        private static string AllocateUniqueModPackagePath(string outputRoot, string modId)
        {
            string safeId = AssetExportHelper.FixFileName(modId);
            if (string.IsNullOrWhiteSpace(safeId))
            {
                safeId = "batch-mod";
            }

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string baseName = $"{safeId}_{stamp}";
            string candidate = Path.Combine(outputRoot, baseName + ModPatchPackage.DefaultPackageExtension);
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }

            for (int i = 1; i < 10_000; i++)
            {
                candidate = Path.Combine(outputRoot, $"{baseName}_{i}{ModPatchPackage.DefaultPackageExtension}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(outputRoot, $"{baseName}_{Guid.NewGuid():N}{ModPatchPackage.DefaultPackageExtension}");
        }

        private sealed record PendingCatalogBundleUpdate(
            int FileResultIndex,
            string GroupKey,
            IReadOnlyList<string> ItemIds,
            string EditedBundlePath,
            string OutputDirectory,
            uint? ExplicitCrc32,
            long? ExplicitBundleSize);

        private sealed record PendingHistoryRecord(
            int FileResultIndex,
            string? ProjectRoot,
            string AssetType,
            string AssetName,
            long PathId,
            string FullSource,
            string FinalEdited,
            string FinalBackup,
            string OutputDir,
            string? ReEncryptedProfileId,
            string Summary,
            string? ContainerSignature,
            string? ContainerStorageKind,
            uint? ContainerFormatVersion,
            string? CompressionMode);

        private static class CoalescedCatalogUpdater
        {
            private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

            public static AddressablesCatalogUpdateResult UpdateCatalogForBundles(
                string sourceCatalogPath,
                IReadOnlyList<PendingCatalogBundleUpdate> updates,
                string outputCatalogPath)
            {
                string fullSource = Path.GetFullPath(sourceCatalogPath);
                string fullOutput = Path.GetFullPath(outputCatalogPath);
                if (!File.Exists(fullSource))
                {
                    throw new FileNotFoundException($"Addressables catalog not found: '{fullSource}'.", fullSource);
                }
                if (File.Exists(fullOutput))
                {
                    throw new IOException($"Output catalog already exists: '{fullOutput}'.");
                }

                string backupPath = fullOutput + ".bak";
                if (File.Exists(backupPath))
                {
                    throw new IOException($"Backup catalog already exists: '{backupPath}'.");
                }

                string candidateHash = Path.ChangeExtension(fullSource, ".hash");
                bool sourceHashExists = !string.Equals(candidateHash, fullSource, SafePathValidator.PathComparison) && File.Exists(candidateHash);
                string? outputHashPath = sourceHashExists ? Path.ChangeExtension(fullOutput, ".hash") : null;
                string? backupHashPath = sourceHashExists && outputHashPath != null ? outputHashPath + ".bak" : null;
                if (outputHashPath != null && File.Exists(outputHashPath))
                {
                    throw new IOException($"Output catalog hash file already exists: '{outputHashPath}'.");
                }
                if (backupHashPath != null && File.Exists(backupHashPath))
                {
                    throw new IOException($"Backup catalog hash file already exists: '{backupHashPath}'.");
                }

                var resolvedUpdates = new List<(string FileName, uint Crc32, long BundleSize)>(updates.Count);
                for (int i = 0; i < updates.Count; i++)
                {
                    var upd = updates[i];
                    string fullBundle = Path.GetFullPath(upd.EditedBundlePath);
                    long bundleSize = upd.ExplicitBundleSize ?? new FileInfo(fullBundle).Length;
                    uint crc32 = upd.ExplicitCrc32 ?? UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(fullBundle);
                    resolvedUpdates.Add((Path.GetFileName(fullBundle), crc32, bundleSize));
                }

                byte[] sourceBytes = File.ReadAllBytes(fullSource);
                if (sourceBytes.Length == 0)
                {
                    throw new InvalidDataException($"Addressables catalog '{fullSource}' is empty.");
                }

                bool isBinary = sourceBytes.Length >= 4
                    && BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic;

                byte[] updatedBytes;
                int totalUpdatedEntries;
                string format;
                if (isBinary)
                {
                    format = "bin";
                    updatedBytes = UpdateBinaryCatalogMultiple(sourceBytes, resolvedUpdates, out totalUpdatedEntries);
                }
                else
                {
                    format = "json";
                    updatedBytes = UpdateJsonCatalogMultiple(sourceBytes, resolvedUpdates, out totalUpdatedEntries);
                }

                string catalogHash = AddressablesCatalogUpdater.ComputeCatalogHash(updatedBytes);
                byte[]? sourceHashBytes = sourceHashExists ? File.ReadAllBytes(candidateHash) : null;
                byte[]? updatedHashBytes = sourceHashExists ? Utf8NoBom.GetBytes(catalogHash) : null;

                string outputDir = Path.GetDirectoryName(fullOutput)
                    ?? throw new ArgumentException($"Invalid output catalog path: '{fullOutput}'.", nameof(outputCatalogPath));
                Directory.CreateDirectory(outputDir);
                if (outputHashPath != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(outputHashPath)!);
                }

                string runId = Guid.NewGuid().ToString("N");
                string tempCatalogPath = $"{fullOutput}.{runId}.tmp";
                string? tempHashPath = outputHashPath != null ? $"{outputHashPath}.{runId}.tmp" : null;
                bool wroteBackup = false;
                bool wroteBackupHash = false;
                bool movedCatalog = false;
                bool movedHash = false;

                try
                {
                    WriteFlushedTempFile(tempCatalogPath, updatedBytes);
                    if (tempHashPath != null && updatedHashBytes != null)
                    {
                        WriteFlushedTempFile(tempHashPath, updatedHashBytes);
                    }

                    VerifyAllBundles(tempCatalogPath, tempHashPath, resolvedUpdates, catalogHash);

                    WriteFlushedTempFile(backupPath, sourceBytes);
                    wroteBackup = true;
                    if (backupHashPath != null && sourceHashBytes != null)
                    {
                        WriteFlushedTempFile(backupHashPath, sourceHashBytes);
                        wroteBackupHash = true;
                    }

                    File.Move(tempCatalogPath, fullOutput, overwrite: false);
                    movedCatalog = true;
                    if (tempHashPath != null && outputHashPath != null)
                    {
                        File.Move(tempHashPath, outputHashPath, overwrite: false);
                        movedHash = true;
                    }

                    VerifyAllBundles(fullOutput, outputHashPath, resolvedUpdates, catalogHash);

                    var last = resolvedUpdates[^1];
                    return new AddressablesCatalogUpdateResult(
                        OutputCatalogPath: fullOutput,
                        BackupCatalogPath: backupPath,
                        CatalogFormat: format,
                        UpdatedEntryCount: totalUpdatedEntries,
                        NewCrc32: last.Crc32,
                        NewBundleSize: last.BundleSize)
                    {
                        OutputHashPath = outputHashPath,
                        BackupHashPath = backupHashPath,
                        CatalogContentHash = catalogHash
                    };
                }
                catch
                {
                    if (movedHash && outputHashPath != null) TryDeleteFile(outputHashPath);
                    if (movedCatalog) TryDeleteFile(fullOutput);
                    if (wroteBackupHash && backupHashPath != null) TryDeleteFile(backupHashPath);
                    if (wroteBackup) TryDeleteFile(backupPath);
                    throw;
                }
                finally
                {
                    TryDeleteFile(tempCatalogPath);
                    if (tempHashPath != null) TryDeleteFile(tempHashPath);
                }
            }

            private static byte[] UpdateJsonCatalogMultiple(
                byte[] sourceBytes,
                List<(string FileName, uint Crc32, long BundleSize)> updates,
                out int totalUpdatedCount)
            {
                ReadOnlySpan<byte> jsonSpan = sourceBytes;
                if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
                {
                    jsonSpan = jsonSpan[3..];
                }

                JsonObject rootNode;
                List<string> internalIds;
                List<string> prefixes;
                byte[] entryBytes;
                byte[] extraBytes;
                try
                {
                    rootNode = JsonNode.Parse(jsonSpan, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })?.AsObject()
                        ?? throw new InvalidDataException("Catalog JSON root must be a JSON object.");
                    internalIds = ReadStringArray(rootNode["m_InternalIds"]);
                    prefixes = ReadStringArray(rootNode["m_InternalIdPrefixes"]);
                    entryBytes = Convert.FromBase64String(rootNode["m_EntryDataString"]?.GetValue<string>()
                        ?? throw new InvalidDataException("Catalog JSON is missing m_EntryDataString."));
                    extraBytes = Convert.FromBase64String(rootNode["m_ExtraDataString"]?.GetValue<string>()
                        ?? throw new InvalidDataException("Catalog JSON is missing m_ExtraDataString."));
                }
                catch (FormatException ex)
                {
                    throw new InvalidDataException($"Malformed base64 data in Addressables JSON catalog: {ex.Message}", ex);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    throw new InvalidDataException($"Malformed Addressables JSON catalog: {ex.Message}", ex);
                }

                var expandedIds = new string[internalIds.Count];
                for (int i = 0; i < internalIds.Count; i++)
                {
                    expandedIds[i] = ExpandInternalId(internalIds[i], prefixes);
                }

                var byFileName = new Dictionary<string, (uint Crc32, long BundleSize)>(updates.Count, StringComparer.OrdinalIgnoreCase);
                var matchedNames = new HashSet<string>(updates.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < updates.Count; i++)
                {
                    if (!byFileName.TryAdd(updates[i].FileName, (updates[i].Crc32, updates[i].BundleSize)))
                    {
                        throw new InvalidDataException($"Duplicate bundle filename '{updates[i].FileName}' targeting the same Addressables catalog cannot be coalesced unambiguously.");
                    }
                }

                if (entryBytes.Length < 4)
                {
                    throw new InvalidDataException("Invalid m_EntryDataString length.");
                }

                int entryCount = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(0, 4));
                if (entryCount < 0 || 4L + (long)entryCount * 28 > entryBytes.Length)
                {
                    throw new InvalidDataException($"Invalid m_EntryDataString entry count {entryCount}.");
                }

                byte[] updatedEntryBytes = (byte[])entryBytes.Clone();
                using var newExtraMs = new MemoryStream(extraBytes.Length + 256);
                var remapped = new Dictionary<(int DataIdx, string? MatchedName), int>();
                totalUpdatedCount = 0;

                for (int i = 0; i < entryCount; i++)
                {
                    int recOffset = 4 + i * 28;
                    int internalIdIdx = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(recOffset, 4));
                    int dataIdx = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(recOffset + 16, 4));
                    if (dataIdx < 0) continue;

                    if (!TryParseExtraRecordBounds(extraBytes, dataIdx, out int recordLen, out byte objType, out int jsonOff, out int jsonLen))
                    {
                        throw new InvalidDataException($"Invalid m_ExtraDataString record at offset {dataIdx}.");
                    }

                    string expandedId = (internalIdIdx >= 0 && internalIdIdx < expandedIds.Length) ? expandedIds[internalIdIdx] : string.Empty;
                    string fileOnly = Path.GetFileName(expandedId.Replace('\\', '/'));
                    string? matchedName = byFileName.ContainsKey(fileOnly)
                        ? fileOnly
                        : (byFileName.ContainsKey(expandedId) ? expandedId : null);

                    if (matchedName != null)
                    {
                        string? decodedJson = DecodeExtraJson(extraBytes, objType, jsonOff, jsonLen);
                        if (!string.IsNullOrEmpty(decodedJson))
                        {
                            var target = byFileName[matchedName];
                            if (!remapped.TryGetValue((dataIdx, matchedName), out int newDataIdx))
                            {
                                var obj = JsonNode.Parse(decodedJson, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })?.AsObject()
                                    ?? throw new InvalidDataException("Expected JSON object in Addressables extra bundle options.");
                                obj["m_Crc"] = target.Crc32;
                                obj["m_BundleSize"] = target.BundleSize;
                                string rewritten = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
                                newDataIdx = checked((int)newExtraMs.Position);
                                WriteRewrittenExtraRecord(newExtraMs, extraBytes, dataIdx, objType, jsonOff, rewritten);
                                remapped[(dataIdx, matchedName)] = newDataIdx;
                            }
                            BinaryPrimitives.WriteInt32LittleEndian(updatedEntryBytes.AsSpan(recOffset + 16, 4), newDataIdx);
                            matchedNames.Add(matchedName);
                            totalUpdatedCount++;
                            continue;
                        }
                    }

                    if (!remapped.TryGetValue((dataIdx, null), out int unchangedIdx))
                    {
                        unchangedIdx = checked((int)newExtraMs.Position);
                        newExtraMs.Write(extraBytes, dataIdx, recordLen);
                        remapped[(dataIdx, null)] = unchangedIdx;
                    }
                    BinaryPrimitives.WriteInt32LittleEndian(updatedEntryBytes.AsSpan(recOffset + 16, 4), unchangedIdx);
                }

                for (int i = 0; i < updates.Count; i++)
                {
                    if (!matchedNames.Contains(updates[i].FileName))
                    {
                        throw new InvalidDataException($"No Addressables catalog entry matched bundle '{updates[i].FileName}'.");
                    }
                }

                rootNode["m_EntryDataString"] = Convert.ToBase64String(updatedEntryBytes);
                rootNode["m_ExtraDataString"] = Convert.ToBase64String(newExtraMs.ToArray());
                return Utf8NoBom.GetBytes(rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            }

            private static byte[] UpdateBinaryCatalogMultiple(
                byte[] sourceBytes,
                List<(string FileName, uint Crc32, long BundleSize)> updates,
                out int totalUpdatedCount)
            {
                if (sourceBytes.Length < 32)
                {
                    throw new InvalidDataException("Invalid binary Addressables catalog header.");
                }
                int version = BinaryPrimitives.ReadInt32LittleEndian(sourceBytes.AsSpan(4, 4));
                if (version < 1 || version > 10)
                {
                    throw new NotSupportedException($"Unsupported binary Addressables catalog version {version}.");
                }

                var byFileName = new Dictionary<string, (uint Crc32, uint BundleSize)>(updates.Count, StringComparer.OrdinalIgnoreCase);
                var matchedNames = new HashSet<string>(updates.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < updates.Count; i++)
                {
                    if (updates[i].BundleSize < 0 || updates[i].BundleSize > uint.MaxValue)
                    {
                        throw new NotSupportedException($"Binary catalog.bin bundleSize must fit in UInt32 (got {updates[i].BundleSize}).");
                    }
                    if (!byFileName.TryAdd(updates[i].FileName, (updates[i].Crc32, checked((uint)updates[i].BundleSize))))
                    {
                        throw new InvalidDataException($"Duplicate bundle filename '{updates[i].FileName}' targeting the same Addressables catalog cannot be coalesced unambiguously.");
                    }
                }

                uint keysOffset = BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(8, 4));
                if (keysOffset == uint.MaxValue || keysOffset < 36 || keysOffset > sourceBytes.Length)
                {
                    throw new InvalidDataException("Invalid binary catalog keys offset.");
                }
                int keysByteSize = BinaryPrimitives.ReadInt32LittleEndian(sourceBytes.AsSpan((int)keysOffset - 4, 4));
                if (keysByteSize < 0 || (long)keysOffset + keysByteSize > sourceBytes.Length || (keysByteSize % 8) != 0)
                {
                    throw new InvalidDataException("Invalid binary catalog keys table size.");
                }

                var data = sourceBytes.AsSpan();
                var seenLocs = new HashSet<uint>();
                var seenLocSets = new HashSet<uint>();
                var seenDepSets = new HashSet<uint>();
                var queue = new Queue<uint>();
                int keyCount = keysByteSize / 8;
                for (int k = 0; k < keyCount; k++)
                {
                    uint locSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)keysOffset + k * 8 + 4, 4));
                    if (!seenLocSets.Add(locSetOff)) continue;
                    foreach (var locOff in ReadBinaryUInt32Array(data, locSetOff))
                    {
                        if (locOff != uint.MaxValue && locOff >= 32 && (long)locOff + 28 <= data.Length && seenLocs.Add(locOff))
                        {
                            queue.Enqueue(locOff);
                        }
                    }
                }
                while (queue.Count > 0)
                {
                    uint locOff = queue.Dequeue();
                    uint depSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 12, 4));
                    if (!seenDepSets.Add(depSetOff)) continue;
                    foreach (var depOff in ReadBinaryUInt32Array(data, depSetOff))
                    {
                        if (depOff != uint.MaxValue && depOff >= 32 && (long)depOff + 28 <= data.Length && seenLocs.Add(depOff))
                        {
                            queue.Enqueue(depOff);
                        }
                    }
                }

                byte[] outputBuf = (byte[])sourceBytes.Clone();
                var patchedObjects = new HashSet<uint>();
                totalUpdatedCount = 0;

                foreach (var locOff in seenLocs)
                {
                    uint primaryKeyOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff, 4));
                    uint internalIdOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 4, 4));
                    uint extraDataOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 20, 4));
                    if (extraDataOff == uint.MaxValue || extraDataOff < 32 || (long)extraDataOff + 8 > data.Length) continue;
                    uint objectId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)extraDataOff + 4, 4));
                    if (objectId == uint.MaxValue || objectId < 32 || (long)objectId + 20 > data.Length) continue;

                    string internalId = AddressablesCatalogDependencyResolver.ReadBinaryCatalogString(data, internalIdOff, '/') ?? string.Empty;
                    string primaryKey = AddressablesCatalogDependencyResolver.ReadBinaryCatalogString(data, primaryKeyOff, '/') ?? string.Empty;
                    uint bundleNameOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)objectId + 4, 4));
                    string bundleName = AddressablesCatalogDependencyResolver.ReadBinaryCatalogString(data, bundleNameOff, '_') ?? string.Empty;

                    string? matched = TryMatchBinaryBundle(internalId, primaryKey, bundleName, byFileName);
                    if (matched == null) continue;

                    if (patchedObjects.Add(objectId))
                    {
                        var target = byFileName[matched];
                        BinaryPrimitives.WriteUInt32LittleEndian(outputBuf.AsSpan((int)objectId + 8, 4), target.Crc32);
                        BinaryPrimitives.WriteUInt32LittleEndian(outputBuf.AsSpan((int)objectId + 12, 4), target.BundleSize);
                        matchedNames.Add(matched);
                        totalUpdatedCount++;
                    }
                }

                for (int i = 0; i < updates.Count; i++)
                {
                    if (!matchedNames.Contains(updates[i].FileName))
                    {
                        throw new InvalidDataException($"No Addressables catalog entry matched bundle '{updates[i].FileName}'.");
                    }
                }

                return outputBuf;
            }

            private static string? TryMatchBinaryBundle(
                string internalId,
                string primaryKey,
                string bundleName,
                Dictionary<string, (uint Crc32, uint BundleSize)> byFileName)
            {
                string intFile = Path.GetFileName(internalId.Replace('\\', '/'));
                if (byFileName.ContainsKey(intFile)) return intFile;
                if (byFileName.ContainsKey(internalId)) return internalId;
                string pkFile = Path.GetFileName(primaryKey.Replace('\\', '/'));
                if (byFileName.ContainsKey(pkFile)) return pkFile;
                if (byFileName.ContainsKey(primaryKey)) return primaryKey;
                string bnFile = Path.GetFileName(bundleName.Replace('\\', '/'));
                if (byFileName.ContainsKey(bnFile)) return bnFile;
                if (byFileName.ContainsKey(bundleName)) return bundleName;
                return null;
            }

            private static void VerifyAllBundles(
                string catalogPath,
                string? hashPath,
                List<(string FileName, uint Crc32, long BundleSize)> updates,
                string expectedCatalogHash)
            {
                if (hashPath != null)
                {
                    if (!File.Exists(hashPath))
                    {
                        throw new InvalidDataException($"Updated sidecar catalog hash file is missing: '{hashPath}'.");
                    }
                    string diskHash = File.ReadAllText(hashPath, Encoding.UTF8).Trim();
                    if (!string.Equals(diskHash, expectedCatalogHash, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Updated sidecar catalog hash mismatch: expected '{expectedCatalogHash}', found '{diskHash}'.");
                    }
                }

                for (int i = 0; i < updates.Count; i++)
                {
                    var upd = updates[i];
                    if (!AddressablesCatalogUpdater.TryVerifyCatalogAndHash(
                            catalogPath,
                            out string? error,
                            expectedBundleMatch: upd.FileName,
                            expectedCrc32: upd.Crc32,
                            expectedBundleSize: upd.BundleSize,
                            requireSidecarHashIfPresent: hashPath != null))
                    {
                        throw new InvalidDataException($"Coalesced catalog verification failed for '{upd.FileName}': {error}");
                    }
                }
            }

            private static bool TryParseExtraRecordBounds(byte[] data, int offset, out int recordLength, out byte objType, out int jsonOffset, out int jsonLen)
            {
                recordLength = 0; objType = 0; jsonOffset = 0; jsonLen = 0;
                if (offset < 0 || offset >= data.Length) return false;
                int pos = offset;
                objType = data[pos++];
                if (objType is 0 or 1)
                {
                    if ((long)pos + 4 > data.Length) return false;
                    jsonLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
                    pos += 4;
                    if (jsonLen < 0 || (objType == 1 && (jsonLen & 1) != 0) || (long)pos + jsonLen > data.Length) return false;
                    jsonOffset = pos;
                    recordLength = (pos + jsonLen) - offset;
                    return true;
                }
                if (objType == 7)
                {
                    if (pos >= data.Length) return false;
                    byte asmLen = data[pos++];
                    if ((long)pos + asmLen >= data.Length) return false;
                    pos += asmLen;
                    byte clsLen = data[pos++];
                    if ((long)pos + clsLen + 4 > data.Length) return false;
                    pos += clsLen;
                    jsonLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
                    pos += 4;
                    if (jsonLen < 0 || (jsonLen & 1) != 0 || (long)pos + jsonLen > data.Length) return false;
                    jsonOffset = pos;
                    recordLength = (pos + jsonLen) - offset;
                    return true;
                }
                return false;
            }

            private static string? DecodeExtraJson(byte[] data, byte objType, int jsonOffset, int jsonLen) => objType switch
            {
                0 => Encoding.ASCII.GetString(data, jsonOffset, jsonLen),
                1 or 7 => Encoding.Unicode.GetString(data, jsonOffset, jsonLen),
                _ => null
            };

            private static void WriteRewrittenExtraRecord(MemoryStream ms, byte[] originalExtra, int origStart, byte objType, int origJsonOffset, string newJson)
            {
                Span<byte> lenBuf = stackalloc byte[4];
                if (objType == 7)
                {
                    ms.Write(originalExtra, origStart, (origJsonOffset - 4) - origStart);
                    byte[] utf16 = Encoding.Unicode.GetBytes(newJson);
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf16.Length);
                    ms.Write(lenBuf);
                    ms.Write(utf16);
                }
                else if (objType == 0)
                {
                    ms.WriteByte(0);
                    byte[] ascii = Encoding.ASCII.GetBytes(newJson);
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, ascii.Length);
                    ms.Write(lenBuf);
                    ms.Write(ascii);
                }
                else if (objType == 1)
                {
                    ms.WriteByte(1);
                    byte[] utf16 = Encoding.Unicode.GetBytes(newJson);
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf16.Length);
                    ms.Write(lenBuf);
                    ms.Write(utf16);
                }
            }

            private static List<string> ReadStringArray(JsonNode? node)
            {
                var list = new List<string>();
                if (node is JsonArray arr)
                {
                    foreach (var item in arr) list.Add(item?.GetValue<string>() ?? string.Empty);
                }
                return list;
            }

            private static string ExpandInternalId(string raw, List<string> prefixes)
            {
                int hashIdx = raw.IndexOf('#');
                if (hashIdx > 0 && int.TryParse(raw[..hashIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                    && idx >= 0 && idx < prefixes.Count)
                {
                    return prefixes[idx] + raw[(hashIdx + 1)..];
                }
                return raw;
            }

            private static uint[] ReadBinaryUInt32Array(ReadOnlySpan<byte> data, uint offset)
            {
                if (offset == uint.MaxValue || offset < 4 || offset > data.Length) return Array.Empty<uint>();
                int byteLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice((int)offset - 4, 4));
                if (byteLen <= 0 || (byteLen & 3) != 0 || (long)offset + byteLen > data.Length) return Array.Empty<uint>();
                int count = byteLen / 4;
                var res = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    res[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)offset + i * 4, 4));
                }
                return res;
            }

            private static void WriteFlushedTempFile(string path, byte[] bytes)
            {
                using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, FileOptions.SequentialScan);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            private static void TryDeleteFile(string path)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }

        private static string InferAssetType(BatchEditOperation operation) => operation switch
        {
            BatchMaterialEdit => "Material",
            BatchMonoBehaviourEdit => "MonoBehaviour",
            BatchTexture2DEdit => "Texture2D",
            BatchMeshEdit => "Mesh",
            BatchAudioClipEdit => "AudioClip",
            BatchAnimationClipEdit => "AnimationClip",
            BatchTextAssetEdit => "TextAsset",
            BatchTransformEdit => "Transform",
            BatchGameObjectEdit => "GameObject",
            _ => "Asset"
        };

        private static string DescribeOperationFallback(BatchEditOperation operation, string assetType) => operation switch
        {
            BatchTransformEdit trOp => DescribeTransformOperation(trOp.Spec),
            BatchGameObjectEdit goOp => DescribeGameObjectOperation(goOp.Spec),
            _ => assetType
        };

        private static string DescribeTransformOperation(TransformEditSpec spec)
        {
            var parts = new List<string>(3);
            if (spec.LocalPosition.HasValue) parts.Add("Position");
            if (spec.LocalRotation.HasValue) parts.Add("Rotation");
            if (spec.LocalScale.HasValue) parts.Add("Scale");
            return parts.Count > 0 ? $"Transform ({string.Join(", ", parts)})" : "Transform";
        }

        private static string DescribeGameObjectOperation(GameObjectEditSpec spec)
        {
            var parts = new List<string>(3);
            if (spec.IsActive.HasValue) parts.Add(spec.IsActive.Value ? "Active=true" : "Active=false");
            if (spec.Layer.HasValue) parts.Add(string.Create(CultureInfo.InvariantCulture, $"Layer={spec.Layer.Value}"));
            if (spec.Name != null) parts.Add($"Name='{spec.Name}'");
            return parts.Count > 0 ? $"GameObject ({string.Join(", ", parts)})" : "GameObject";
        }
    }
}
