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
                IReadOnlyList<AssetHandle>? materializedHandles = null;
                if (handlesOverride != null)
                {
                    materializedHandles = handlesOverride as IReadOnlyList<AssetHandle> ?? handlesOverride.ToList();
                }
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

                var saved = materializedHandles != null
                    ? sqliteCache.SaveIndexCache(
                        folderPath,
                        signature,
                        scanResult,
                        unityVersion,
                        materializedHandles,
                        preserveSemanticRelations,
                        ReportSaveProgress,
                        markIndexingCompleted: true)
                    : sqliteCache.SaveIndexCache(
                        folderPath,
                        signature,
                        scanResult,
                        unityVersion,
                        assetsManager.ProjectIndex.Arena,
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

                HashSet<string>? reindexedSet = null;
                if (reindexedFilePaths != null && reindexedFilePaths.Count > 0)
                {
                    var pathComparer = sqliteCache.CaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
                    reindexedSet = new HashSet<string>(pathComparer);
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
                            }
                        }
                    }
                }

                PublishDatabaseWriteProgress(
                    sqliteCache,
                    folderPath,
                    scanResult,
                    "saving_index",
                    0,
                    Math.Max(1, deltaPlan.DirtySourceFileIds.Count + 2),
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
                    reindexedSet,
                    assetsManager.ProjectIndex.Arena,
                    markIndexingCompleted: true,
                    progress: ReportSaveProgress);

                if (saved)
                {
                    if (reindexedSet != null && reindexedSet.Count > 0)
                    {
                        try
                        {
                            DiscoverAndPersistScenesAndExternals(
                                sqliteCache,
                                assetsManager,
                                folderPath,
                                signature,
                                handles: null);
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
