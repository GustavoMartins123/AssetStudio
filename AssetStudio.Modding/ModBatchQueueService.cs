#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
                            stage =>
                            {
                                if (!stage.IsBundle || string.IsNullOrWhiteSpace(fullSourceCatalog) || !File.Exists(fullSourceCatalog))
                                {
                                    return null;
                                }

                                string catalogInput = latestCatalogBySource.TryGetValue(fullSourceCatalog, out var previousUpdated)
                                    && File.Exists(previousUpdated)
                                    ? previousUpdated
                                    : fullSourceCatalog;
                                string stagedCatalog = Path.Combine(stage.StagingDirectory, Path.GetFileName(fullSourceCatalog));
                                return AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogInput, stage.StagedEdited, stagedCatalog);
                            },
                            ".assetstudio-batch-");

                        var batchResult = outcome.EditResult;
                        reEncryptedProfileId = outcome.ReEncryptedProfileId;
                        string outputDir = outcome.OutputDirectory;
                        string finalEdited = outcome.EditedFilePath;
                        string finalBackup = outcome.BackupFilePath;
                        string[] finalSidecars = !isBundle
                            ? batchResult.SidecarPaths.Select(p => Path.Combine(outputDir, Path.GetFileName(p))).ToArray()
                            : batchResult.SidecarPaths.ToArray();
                        var relocatedCatalog = outcome.CatalogUpdate;
                        if (relocatedCatalog != null && !string.IsNullOrWhiteSpace(fullSourceCatalog))
                        {
                            latestCatalogBySource[fullSourceCatalog] = relocatedCatalog.OutputCatalogPath;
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

                            EditedCopyFiles.TryRecordAssetEdit(
                                historyStore,
                                queuedItem.ProjectRoot ?? fullGameRoot,
                                assetType: queuedItem.AssetType,
                                assetName: queuedItem.AssetName,
                                pathId: queuedItem.PathId,
                                fullSource: outcome.Plan.FullSource,
                                finalEdited: finalEdited,
                                finalBackup: finalBackup,
                                outputDir: outputDir,
                                catalogUpdated: relocatedCatalog != null,
                                reEncryptedProfileId: reEncryptedProfileId,
                                summary: historySummary,
                                containerSignature: outcome.ContainerSignature,
                                containerStorageKind: outcome.ContainerStorageKind.ToString(),
                                containerFormatVersion: outcome.ContainerFormatVersion,
                                compressionMode: outcome.IsBundle ? outcome.EffectiveCompression.ToString() : UnityFsCompressionMode.None.ToString());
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
                            CatalogUpdate: relocatedCatalog)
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
