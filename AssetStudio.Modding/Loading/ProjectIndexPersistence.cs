using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static AssetStudio.Modding.ProjectIndexProgress;
using static AssetStudio.Modding.SceneDiscovery;

namespace AssetStudio.Modding
{
    internal static class ProjectIndexPersistence
    {
        internal static void SaveIndexCache(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager assetsManager,
            string folderPath,
            ProjectScanResult scanResult,
            bool preserveSemanticRelations = false,
            Action<int, int, string>? progress = null,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null,
            IEnumerable<AssetHandle>? handlesOverride = null)
        {
            if (sqliteCache == null || assetsManager == null || scanResult == null)
            {
                return;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                var unityVersion = assetsManager.SpecifyUnityVersion;
                var rawHandles = handlesOverride ?? assetsManager.ProjectIndex.GetHandles();
                // Materialize once so ProjectIndex.GetHandles() does not allocate millions of handles twice
                // across SaveIndexCache and DiscoverAndPersistScenesAndExternals.
                var materializedHandles = rawHandles as IReadOnlyList<AssetHandle> ?? rawHandles.ToList();
                PublishDatabaseWriteProgress(
                    sqliteCache,
                    folderPath,
                    scanResult,
                    "saving_index",
                    0,
                    1,
                    "Waiting for SQLite writer",
                    persist: false,
                    showProgressPanel);

                void ReportSaveProgress(int processed, int total, string stage)
                {
                    progress?.Invoke(processed, total, stage);
                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "saving_index",
                        processed,
                        total,
                        stage,
                        persist: false,
                        showProgressPanel);
                }

                // Fold the terminal "completed" state into the same ACID SQLite commit transaction.
                var saved = sqliteCache.SaveIndexCache(
                    folderPath,
                    signature,
                    scanResult,
                    unityVersion,
                    materializedHandles,
                    preserveSemanticRelations,
                    ReportSaveProgress,
                    markIndexingCompleted: true);

                if (saved)
                {
                    try
                    {
                        DiscoverAndPersistScenesAndExternals(
                            sqliteCache,
                            assetsManager,
                            folderPath,
                            signature,
                            materializedHandles);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Failed to persist discovered scenes/externals for '{folderPath}': {ex.Message}");
                    }

                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "completed",
                        1,
                        1,
                        "SQLite index cache saved",
                        persist: false,
                        showProgressPanel);
                }
                else
                {
                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "failed",
                        1,
                        1,
                        "SQLite index cache save failed",
                        persist: true,
                        showProgressPanel);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save index cache: {ex.Message}");
            }
        }

        internal static bool SaveIncrementalIndexDelta(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager assetsManager,
            string folderPath,
            ProjectScanResult scanResult,
            SQLiteProjectIndexCache.IncrementalProjectDeltaPlan deltaPlan,
            IReadOnlyCollection<string>? reindexedFilePaths,
            Action<int, int, string>? progress = null,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null)
        {
            if (sqliteCache == null || assetsManager == null || scanResult == null || deltaPlan == null)
            {
                return false;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                var unityVersion = assetsManager.SpecifyUnityVersion;
                var rawHandles = assetsManager.ProjectIndex.GetHandles();
                var allMergedHandles = rawHandles as IReadOnlyList<AssetHandle> ?? rawHandles.ToList();

                IReadOnlyCollection<AssetHandle> updatedHandles;
                if (reindexedFilePaths == null || reindexedFilePaths.Count == 0)
                {
                    updatedHandles = Array.Empty<AssetHandle>();
                }
                else
                {
                    var pathComparer = sqliteCache.CaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
                    var reindexedSet = new HashSet<string>(pathComparer);
                    foreach (var p in reindexedFilePaths)
                    {
                        if (!string.IsNullOrWhiteSpace(p))
                        {
                            reindexedSet.Add(p);
                            try
                            {
                                reindexedSet.Add(Path.GetFullPath(p));
                            }
                            catch
                            {
                                // Keep raw path when Path.GetFullPath cannot normalize synthetic test paths.
                            }
                        }
                    }

                    var filtered = new List<AssetHandle>();
                    for (var i = 0; i < allMergedHandles.Count; i++)
                    {
                        var h = allMergedHandles[i];
                        var orig = h?.OriginalPath;
                        if (!string.IsNullOrEmpty(orig) && reindexedSet.Contains(orig))
                        {
                            filtered.Add(h!);
                        }
                    }

                    updatedHandles = filtered;
                }

                PublishDatabaseWriteProgress(
                    sqliteCache,
                    folderPath,
                    scanResult,
                    "saving_index",
                    0,
                    Math.Max(1, updatedHandles.Count + deltaPlan.DirtySourceFileIds.Count + 2),
                    "Saving incremental index delta",
                    persist: false,
                    showProgressPanel);

                void ReportSaveProgress(int processed, int total, string stage)
                {
                    progress?.Invoke(processed, total, stage);
                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "saving_index",
                        processed,
                        total,
                        stage,
                        persist: false,
                        showProgressPanel);
                }

                var saved = sqliteCache.SaveIncrementalIndexDelta(
                    folderPath,
                    signature,
                    scanResult,
                    unityVersion,
                    deltaPlan,
                    updatedHandles,
                    allMergedHandles,
                    markIndexingCompleted: true,
                    progress: ReportSaveProgress);

                if (saved)
                {
                    if (updatedHandles.Count > 0)
                    {
                        try
                        {
                            DiscoverAndPersistScenesAndExternals(
                                sqliteCache,
                                assetsManager,
                                folderPath,
                                signature,
                                allMergedHandles);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Failed to refresh scenes/externals after incremental index update for '{folderPath}': {ex.Message}");
                        }
                    }

                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "completed",
                        1,
                        1,
                        "Incremental SQLite index cache saved",
                        persist: false,
                        showProgressPanel);
                    return true;
                }

                PublishDatabaseWriteProgress(
                    sqliteCache,
                    folderPath,
                    scanResult,
                    "failed",
                    1,
                    1,
                    "Incremental SQLite index cache save failed",
                    persist: true,
                    showProgressPanel);
                return false;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save incremental index cache: {ex.Message}");
                return false;
            }
        }

        internal static bool TrySaveSemanticRelations(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult,
            SemanticAssetRelations? relations,
            bool replaceExisting = false,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null)
        {
            if (sqliteCache == null
                || relations == null
                || (!relations.HasRelations && relations.SourceFiles.Count == 0)
                || scanResult == null
                || string.IsNullOrWhiteSpace(folderPath)
                || !Directory.Exists(folderPath))
            {
                return false;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                PublishDatabaseWriteProgress(
                    sqliteCache,
                    folderPath,
                    scanResult,
                    "saving_connections",
                    0,
                    1,
                    "Waiting for SQLite writer",
                    persist: true,
                    showProgressPanel);

                var saved = sqliteCache.SaveSemanticRelations(
                    folderPath,
                    signature,
                    relations,
                    replaceExisting,
                    (processed, total, stage) => PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "saving_connections",
                        processed,
                        total,
                        stage,
                        persist: false,
                        showProgressPanel));

                if (saved)
                {
                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "saving_connections",
                        1,
                        1,
                        "Semantic relations saved",
                        persist: false,
                        showProgressPanel);
                }

                return saved;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save semantic relation cache: {ex.Message}");
                return false;
            }
        }

        internal static bool TryCommitSemanticStagingSession(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult,
            SQLiteProjectIndexCache.SemanticStagingSession? stagingSession,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null,
            bool replaceExisting = true)
        {
            if (sqliteCache == null
                || stagingSession == null
                || scanResult == null
                || string.IsNullOrWhiteSpace(folderPath)
                || !Directory.Exists(folderPath))
            {
                return false;
            }

            try
            {
                // Guard semantic commit against mid-index scan/signature drift.
                var expectedSignature = sqliteCache.GetFolderSignature(scanResult);
                if (!string.Equals(stagingSession.ProjectSignature, expectedSignature, StringComparison.Ordinal))
                {
                    Logger.Warning($"Aborting semantic staging commit for '{folderPath}': staging signature '{stagingSession.ProjectSignature}' does not match current scan signature '{expectedSignature}'.");
                    stagingSession.Abort();
                    return false;
                }

                PublishDatabaseWriteProgress(
                    sqliteCache,
                    folderPath,
                    scanResult,
                    "saving_connections",
                    0,
                    1,
                    "Waiting for SQLite writer",
                    persist: true,
                    showProgressPanel);

                var saved = stagingSession.Commit(
                    (processed, total, stage) => PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "saving_connections",
                        processed,
                        total,
                        stage,
                        persist: false,
                        showProgressPanel),
                    replaceExisting: replaceExisting);

                if (saved)
                {
                    PublishDatabaseWriteProgress(
                        sqliteCache,
                        folderPath,
                        scanResult,
                        "saving_connections",
                        1,
                        1,
                        "Semantic relations saved",
                        persist: false,
                        showProgressPanel);
                }

                return saved;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to commit semantic relation staging cache: {ex.Message}");
                return false;
            }
        }

        internal static List<AssetHandle>? LoadIndexCache(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult)
        {
            if (sqliteCache == null || scanResult == null)
            {
                return null;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                return sqliteCache.LoadIndexCache(folderPath, signature);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load index cache: {ex.Message}");
                return null;
            }
        }
    }
}
