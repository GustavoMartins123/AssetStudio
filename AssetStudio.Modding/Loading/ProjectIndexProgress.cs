using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace AssetStudio.Modding
{
    internal static class ProjectIndexProgress
    {
        private sealed record PendingProgressWrite(
            string FolderPath,
            ProjectScanResult ScanResult,
            IndexingProgressUpdate Update);

        private sealed class ProgressPersistState
        {
            public readonly object Sync = new();
            public PendingProgressWrite? LatestPending;
            public Task? ActiveWorker;
            public bool WorkerRunning;
        }

        private static readonly ConditionalWeakTable<SQLiteProjectIndexCache, ProgressPersistState> PersistStates = new();

        internal static void DrainPendingStructureProgress(SQLiteProjectIndexCache? sqliteCache)
        {
            if (sqliteCache == null || !PersistStates.TryGetValue(sqliteCache, out var state))
            {
                return;
            }

            Task? active;
            lock (state.Sync)
            {
                active = state.ActiveWorker;
            }

            if (active != null && !active.IsCompleted)
            {
                try
                {
                    active.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed while draining pending structure build progress: {ex.Message}");
                }
            }
        }

        private static bool IsTerminalProgressStatus(string? status)
        {
            return string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "connections_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "connections_failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);
        }

        private static void EnqueueStructureProgressWrite(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult,
            IndexingProgressUpdate update)
        {
            var state = PersistStates.GetValue(sqliteCache, static _ => new ProgressPersistState());
            var isTerminal = IsTerminalProgressStatus(update.Status);
            Task? workerToWait = null;

            lock (state.Sync)
            {
                state.LatestPending = new PendingProgressWrite(folderPath, scanResult, update);
                if (!state.WorkerRunning)
                {
                    state.WorkerRunning = true;
                    state.ActiveWorker = Task.Run(() => RunProgressPersistLoop(sqliteCache, state));
                    AsyncTaskObserver.Observe(state.ActiveWorker, "ProjectIndexProgress.PersistStructureProgress");
                }

                if (isTerminal)
                {
                    workerToWait = state.ActiveWorker;
                }
            }

            if (workerToWait != null && !workerToWait.IsCompleted)
            {
                try
                {
                    workerToWait.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed while awaiting terminal structure build progress write: {ex.Message}");
                }
            }
        }

        private static void RunProgressPersistLoop(SQLiteProjectIndexCache sqliteCache, ProgressPersistState state)
        {
            while (true)
            {
                PendingProgressWrite? next;
                lock (state.Sync)
                {
                    next = state.LatestPending;
                    state.LatestPending = null;
                    if (next == null)
                    {
                        state.WorkerRunning = false;
                        state.ActiveWorker = null;
                        return;
                    }
                }

                try
                {
                    var signature = sqliteCache.GetFolderSignature(next.ScanResult);
                    sqliteCache.SaveIndexingProgress(next.FolderPath, signature, next.ScanResult, next.Update);
                }
                catch (ObjectDisposedException)
                {
                    lock (state.Sync)
                    {
                        state.LatestPending = null;
                        state.WorkerRunning = false;
                        state.ActiveWorker = null;
                    }
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to persist structure build progress: {ex.Message}");
                }
            }
        }
        internal static IndexingProgressUpdate CreateStepProgressUpdate(
            string status,
            int processed,
            int total,
            string? stage,
            bool allowZeroTotal = false)
        {
            var safeTotal = allowZeroTotal ? Math.Max(0, total) : Math.Max(1, total);
            var safeProcessed = Math.Clamp(processed, 0, safeTotal == 0 ? processed : safeTotal);
            var percent = safeTotal <= 0
                ? 100
                : Math.Min(100, Math.Max(0, safeProcessed * 100.0 / safeTotal));

            return new IndexingProgressUpdate
            {
                Status = status,
                TotalFiles = safeTotal,
                ProcessedFiles = safeProcessed,
                PendingFiles = Math.Max(0, safeTotal - safeProcessed),
                PercentComplete = percent,
                CurrentFile = stage ?? string.Empty,
                LastReadFile = stage ?? string.Empty,
                NewlyReadFiles = Array.Empty<string>()
            };
        }

        internal static void PublishDatabaseWriteProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult,
            string status,
            int processed,
            int total,
            string stage,
            bool persist,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null)
        {
            var update = CreateStepProgressUpdate(status, processed, total, stage);

            if (persist && sqliteCache != null && scanResult != null)
            {
                try
                {
                    var signature = sqliteCache.GetFolderSignature(scanResult);
                    sqliteCache.SaveIndexingProgress(folderPath, signature, scanResult, update);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to persist database write progress: {ex.Message}");
                }
            }

            showProgressPanel?.Invoke(update, 3);
        }

        internal static void TrySaveIndexingProgress(
            SQLiteProjectIndexCache sqliteCache,
            string[]? paths,
            ProjectScanResult? currentScanResult,
            IndexingProgressUpdate? update)
        {
            if (sqliteCache == null
                || update == null
                || currentScanResult == null
                || paths == null
                || paths.Length != 1
                || !Directory.Exists(paths[0]))
            {
                return;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(currentScanResult);
                sqliteCache.SaveIndexingProgress(paths[0], signature, currentScanResult, update);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to persist indexing progress: {ex.Message}");
            }
        }

        internal static ProjectIndexingState? TryLoadIndexingProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult)
        {
            if (sqliteCache == null || scanResult == null || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return null;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                return sqliteCache.LoadIndexingState(folderPath, signature);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load indexing progress: {ex.Message}");
                return null;
            }
        }

        internal static bool HasCompletedLazyConnectionBuild(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult)
        {
            if (sqliteCache == null || scanResult == null || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return false;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                return sqliteCache.CanUseSemanticRelationCache(folderPath, signature);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to inspect lazy connection build state: {ex.Message}");
                return false;
            }
        }

        internal static bool HasCompletedLazyStructureBuild(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult)
        {
            if (sqliteCache == null || scanResult == null || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return false;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                return sqliteCache.HasCompletedLazyStructureStatus(folderPath, signature);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to inspect lazy structure build state: {ex.Message}");
                return false;
            }
        }

        internal static bool HasSavedSemanticRelations(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult)
        {
            if (sqliteCache == null || scanResult == null || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return false;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(scanResult);
                return sqliteCache.HasSemanticRelations(folderPath, signature);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to inspect saved semantic relations: {ex.Message}");
                return false;
            }
        }

        internal static bool IsConnectionReadyStatus(string? status)
        {
            return string.Equals(status, "connections_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "building_structure", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_failed", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsCompletedLazyIndexingStatus(string? status)
        {
            return string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "connections_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_completed", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool CanUseLazySemanticRelationCache(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult)
        {
            return currentScanResult != null
                && !string.IsNullOrWhiteSpace(folderPath)
                && Directory.Exists(folderPath)
                && HasCompletedLazyConnectionBuild(sqliteCache, folderPath, currentScanResult);
        }

        internal static bool ShouldSkipLazyStructureBuildUntilConnectionsAreSaved(
            SQLiteProjectIndexCache sqliteCache,
            bool lazyLoading,
            ProjectScanResult? currentScanResult,
            string[]? paths,
            Action<ProjectIndexingState>? showProgressState = null,
            Action<string>? statusUpdate = null)
        {
            if (!lazyLoading || currentScanResult == null || paths == null || paths.Length != 1 || !Directory.Exists(paths[0]))
            {
                return false;
            }

            var folderPath = paths[0];
            if (HasCompletedLazyConnectionBuild(sqliteCache, folderPath, currentScanResult))
            {
                return false;
            }

            var state = TryLoadIndexingProgress(sqliteCache, folderPath, currentScanResult);
            if (state != null)
            {
                showProgressState?.Invoke(state);
            }

            statusUpdate?.Invoke("Connections did not produce saved relations; asset structure finalization was skipped.");
            return true;
        }

        internal static void PublishLazyConnectionProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult,
            string status,
            int processedFiles,
            int totalFiles,
            string currentFile,
            string lastReadFile,
            ref long lastConnectionDbWriteTicks,
            Action<IndexingProgressUpdate>? showProgressPanel = null)
        {
            var safeTotal = Math.Max(0, totalFiles);
            var safeProcessed = Math.Clamp(processedFiles, 0, safeTotal == 0 ? processedFiles : safeTotal);
            var update = new IndexingProgressUpdate
            {
                Status = status,
                TotalFiles = safeTotal,
                ProcessedFiles = safeProcessed,
                PendingFiles = Math.Max(0, safeTotal - safeProcessed),
                PercentComplete = safeTotal <= 0 ? 100 : Math.Min(100, Math.Max(0, safeProcessed * 100.0 / safeTotal)),
                CurrentFile = currentFile ?? string.Empty,
                LastReadFile = lastReadFile ?? string.Empty,
                NewlyReadFiles = Array.Empty<string>()
            };

            var nowTicks = Stopwatch.GetTimestamp();
            var elapsedMs = (nowTicks - lastConnectionDbWriteTicks) * 1000.0 / Stopwatch.Frequency;

            bool isTerminal = string.Equals(status, "connections_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "connections_failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

            if (processedFiles == 0 || processedFiles == safeTotal || isTerminal || elapsedMs >= 5000)
            {
                lastConnectionDbWriteTicks = nowTicks;
                if (sqliteCache != null && scanResult != null)
                {
                    try
                    {
                        var signature = sqliteCache.GetFolderSignature(scanResult);
                        sqliteCache.SaveIndexingProgress(folderPath, signature, scanResult, update);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Failed to persist connection build progress: {ex.Message}");
                    }
                }
            }

            showProgressPanel?.Invoke(update);
        }

        internal static void PublishStructureBuildProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            string status,
            int processedSteps,
            int totalSteps,
            string currentStage,
            bool persist = true,
            int percentDecimals = 1,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null)
        {
            var update = CreateStepProgressUpdate(status, processedSteps, totalSteps, currentStage);

            if (persist && sqliteCache != null && currentScanResult != null)
            {
                if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
                {
                    EnqueueStructureProgressWrite(sqliteCache, folderPath, currentScanResult, update);
                }
            }

            showProgressPanel?.Invoke(update, percentDecimals);
        }
    }
}
