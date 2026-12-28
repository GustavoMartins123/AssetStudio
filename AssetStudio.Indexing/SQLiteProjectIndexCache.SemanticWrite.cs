using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AssetStudio.Indexing
{
    public partial class SQLiteProjectIndexCache
    {
        private const int SemanticRelationCommitBatchSize = 10_000;

        internal SemanticStagingSession BeginSemanticStagingSession(string folderPath, string projectSignature)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
            }

            if (string.IsNullOrWhiteSpace(projectSignature))
            {
                throw new ArgumentException("Project signature must not be empty.", nameof(projectSignature));
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            long projectId = 0;

            using (AcquireDbWriteLock(dbPath))
            {
                using var conn = CreateConnectionByDbPath(dbPath);
                using var transaction = conn.BeginTransaction();
                var foundProjectId = FindProjectId(conn, transaction, folderPath, projectSignature, _caseSensitivePaths);
                if (foundProjectId.HasValue)
                {
                    projectId = foundProjectId.Value;
                    CacheProjectId(dbPath, folderPath, projectSignature, projectId);
                }
                else
                {
                    EvictProjectIdCacheEntry(dbPath, folderPath, projectSignature);
                }

                CreateSemanticStagingTables(conn, transaction);
                transaction.Commit();
            }

            return new SemanticStagingSession(this, folderPath, projectSignature, dbPath, projectId);
        }

        internal sealed class SemanticStagingSession : IDisposable
        {
            private readonly SQLiteProjectIndexCache _owner;
            private readonly string _folderPath;
            private readonly string _projectSignature;
            private readonly string _dbPath;
            private readonly object _stateLock = new();
            private long _projectId;
            private SqliteConnection? _stagedConnection;
            private bool _isCommitted;
            private bool _isAborted;
            private bool _isAborting;
            private bool _isDisposed;
            private bool _isCommitting;
            private int _activeFlushCount;
            private Task<bool>? _activeCommitTask;
            private CancellationTokenSource? _commitCts;

            private SqliteConnection GetOrOpenStagedConnection()
            {
                lock (_stateLock)
                {
                    if (_stagedConnection != null)
                    {
                        return _stagedConnection;
                    }
                }

                var opened = CreateConnectionByDbPath(_dbPath, pooling: false);
                try
                {
                    SetSynchronousMode(opened, "OFF");
                    SetCacheSizeKiB(opened, -131072);
                }
                catch
                {
                    RestoreAndDisposeConnection(opened);
                    throw;
                }

                SqliteConnection? duplicate = null;
                SqliteConnection active;
                lock (_stateLock)
                {
                    if (_stagedConnection == null)
                    {
                        _stagedConnection = opened;
                        active = opened;
                    }
                    else
                    {
                        duplicate = opened;
                        active = _stagedConnection;
                    }
                }

                if (duplicate != null)
                {
                    RestoreAndDisposeConnection(duplicate);
                }

                return active;
            }

            private void CloseStagedConnection()
            {
                SqliteConnection? conn;
                lock (_stateLock)
                {
                    conn = _stagedConnection;
                    _stagedConnection = null;
                }

                if (conn != null)
                {
                    RestoreAndDisposeConnection(conn);
                }
            }

            private static void RestoreAndDisposeConnection(SqliteConnection conn)
            {
                try
                {
                    SetCacheSizeKiB(conn, ConnectionCacheSizeKiB);
                    SetSynchronousMode(conn, "NORMAL");
                }
                catch
                {
                }

                try
                {
                    conn.Dispose();
                }
                catch
                {
                }
            }

            internal SemanticStagingSession(
                SQLiteProjectIndexCache owner,
                string folderPath,
                string projectSignature,
                string dbPath,
                long projectId)
            {
                _owner = owner;
                _folderPath = folderPath;
                _projectSignature = projectSignature;
                _dbPath = dbPath;
                _projectId = projectId;
            }

            public string FolderPath => _folderPath;
            public string ProjectSignature => _projectSignature;
            public int FlushCount { get; private set; }
            public int StagedSourceFilesCount { get; private set; }
            public int StagedAssetEdgesCount { get; private set; }
            public int StagedModelGroupsCount { get; private set; }
            public int StagedModelGroupMeshesCount { get; private set; }
            public int StagedMeshRenderersCount { get; private set; }
            public int StagedMeshMaterialsCount { get; private set; }
            public int StagedMaterialTexturesCount { get; private set; }
            public int StagedMaterialCachesCount { get; private set; }
            public int StagedCompositeAssetsCount { get; private set; }
            public int StagedCompositeAssetPartsCount { get; private set; }
            public int StagedAnimationClipTargetsCount { get; private set; }
            public int StagedRigBoneHashesCount { get; private set; }
            public int StagedClipBoneHashesCount { get; private set; }

            public int TotalStagedRows =>
                StagedSourceFilesCount
                + StagedAssetEdgesCount
                + StagedModelGroupsCount
                + StagedModelGroupMeshesCount
                + StagedMeshRenderersCount
                + StagedMeshMaterialsCount
                + StagedMaterialTexturesCount
                + StagedMaterialCachesCount
                + StagedCompositeAssetsCount
                + StagedCompositeAssetPartsCount
                + StagedAnimationClipTargetsCount
                + StagedRigBoneHashesCount
                + StagedClipBoneHashesCount;

            public bool HasStagedRelations =>
                StagedAssetEdgesCount > 0
                || StagedModelGroupsCount > 0
                || StagedModelGroupMeshesCount > 0
                || StagedMeshRenderersCount > 0
                || StagedMeshMaterialsCount > 0
                || StagedMaterialTexturesCount > 0
                || StagedMaterialCachesCount > 0
                || StagedCompositeAssetsCount > 0
                || StagedCompositeAssetPartsCount > 0
                || StagedAnimationClipTargetsCount > 0
                || StagedRigBoneHashesCount > 0
                || StagedClipBoneHashesCount > 0;

            public bool HasStagedMaterialRelations =>
                StagedAssetEdgesCount > 0
                || StagedMeshMaterialsCount > 0
                || StagedMaterialTexturesCount > 0
                || StagedMaterialCachesCount > 0
                || StagedCompositeAssetsCount > 0
                || StagedCompositeAssetPartsCount > 0
                || StagedAnimationClipTargetsCount > 0
                || StagedRigBoneHashesCount > 0
                || StagedClipBoneHashesCount > 0;

            public bool IsCommitted
            {
                get
                {
                    lock (_stateLock)
                    {
                        return _isCommitted;
                    }
                }
            }

            public bool IsAborted
            {
                get
                {
                    lock (_stateLock)
                    {
                        return _isAborted;
                    }
                }
            }

            public void FlushBatch(SemanticAssetRelations? batch, bool clearBatch = true)
            {
                if (batch == null)
                {
                    return;
                }

                FlushBatch(
                    batch.AssetEdges,
                    batch.MeshRenderers,
                    batch.MeshMaterials,
                    batch.MaterialTextures,
                    batch.ModelGroups,
                    batch.ModelGroupMeshes,
                    batch.SourceFiles,
                    clearLists: clearBatch,
                    animationClipTargets: batch.AnimationClipTargets,
                    rigBoneHashes: batch.RigBoneHashes,
                    clipBoneHashes: batch.ClipBoneHashes,
                    materialCaches: batch.MaterialCaches,
                    compositeAssets: batch.CompositeAssets,
                    compositeAssetParts: batch.CompositeAssetParts);
            }

            public void FlushBatch(
                IReadOnlyList<SemanticAssetEdgeRelation>? edges,
                IReadOnlyList<SemanticMeshRendererRelation>? meshRenderers,
                IReadOnlyList<SemanticMeshMaterialRelation>? meshMaterials,
                IReadOnlyList<SemanticMaterialTextureRelation>? materialTextures,
                IReadOnlyList<SemanticModelGroupRelation>? modelGroups,
                IReadOnlyList<SemanticModelGroupMeshRelation>? modelGroupMeshes,
                IReadOnlyCollection<SemanticSourceFileEntry>? sourceFiles = null,
                bool clearLists = true,
                IReadOnlyList<SemanticAnimationClipTargetRelation>? animationClipTargets = null,
                IReadOnlyList<SemanticRigBoneHashEntry>? rigBoneHashes = null,
                IReadOnlyList<SemanticClipBoneHashEntry>? clipBoneHashes = null,
                IReadOnlyList<SemanticMaterialCacheEntry>? materialCaches = null,
                IReadOnlyList<SemanticCompositeAssetRelation>? compositeAssets = null,
                IReadOnlyList<SemanticCompositeAssetPartRelation>? compositeAssetParts = null)
            {
                lock (_stateLock)
                {
                    EnsureActiveLocked();
                    if (_isCommitting)
                    {
                        throw new InvalidOperationException("Cannot flush batches while SemanticStagingSession commit is active.");
                    }

                    _activeFlushCount++;
                }

                var sourceFileCount = sourceFiles?.Count ?? 0;
                var edgeCount = edges?.Count ?? 0;
                var groupCount = modelGroups?.Count ?? 0;
                var groupMeshCount = modelGroupMeshes?.Count ?? 0;
                var rendererCount = meshRenderers?.Count ?? 0;
                var materialCount = meshMaterials?.Count ?? 0;
                var textureCount = materialTextures?.Count ?? 0;
                var materialCacheCount = materialCaches?.Count ?? 0;
                var compositeCount = compositeAssets?.Count ?? 0;
                var compositePartCount = compositeAssetParts?.Count ?? 0;
                var animTargetCount = animationClipTargets?.Count ?? 0;
                var rigHashCount = rigBoneHashes?.Count ?? 0;
                var clipHashCount = clipBoneHashes?.Count ?? 0;
                var batchTotal = sourceFileCount + edgeCount + groupCount + groupMeshCount + rendererCount + materialCount + textureCount + materialCacheCount + compositeCount + compositePartCount + animTargetCount + rigHashCount + clipHashCount;
                try
                {
                    if (batchTotal == 0)
                    {
                        return;
                    }

                    using (AcquireDbWriteLock(_dbPath))
                    {
                        var conn = GetOrOpenStagedConnection();
                        using var transaction = conn.BeginTransaction();
                        if (sourceFiles != null && sourceFileCount > 0)
                        {
                            InsertStagedSourceFiles(conn, transaction, _projectId, sourceFiles);
                        }
                        if (edges != null && edgeCount > 0)
                        {
                            InsertStagedAssetEdges(conn, transaction, _projectId, edges);
                        }
                        if (modelGroups != null && groupCount > 0)
                        {
                            InsertStagedModelGroups(conn, transaction, _projectId, modelGroups);
                        }
                        if (modelGroupMeshes != null && groupMeshCount > 0)
                        {
                            InsertStagedModelGroupMeshes(conn, transaction, _projectId, modelGroupMeshes);
                        }
                        if (meshRenderers != null && rendererCount > 0)
                        {
                            InsertStagedMeshRenderers(conn, transaction, _projectId, meshRenderers);
                        }
                        if (meshMaterials != null && materialCount > 0)
                        {
                            InsertStagedMeshMaterials(conn, transaction, _projectId, meshMaterials);
                        }
                        if (materialTextures != null && textureCount > 0)
                        {
                            InsertStagedMaterialTextures(conn, transaction, _projectId, materialTextures);
                        }
                        if (materialCaches != null && materialCacheCount > 0)
                        {
                            InsertStagedMaterialCaches(conn, transaction, _projectId, materialCaches);
                        }
                        if (compositeAssets != null && compositeCount > 0)
                        {
                            InsertStagedCompositeAssets(conn, transaction, _projectId, compositeAssets);
                        }
                        if (compositeAssetParts != null && compositePartCount > 0)
                        {
                            InsertStagedCompositeAssetParts(conn, transaction, _projectId, compositeAssetParts);
                        }
                        if (animationClipTargets != null && animTargetCount > 0)
                        {
                            InsertStagedAnimationClipTargets(conn, transaction, _projectId, animationClipTargets);
                        }
                        if (rigBoneHashes != null && rigHashCount > 0)
                        {
                            InsertStagedRigBoneHashes(conn, transaction, _projectId, rigBoneHashes);
                        }
                        if (clipBoneHashes != null && clipHashCount > 0)
                        {
                            InsertStagedClipBoneHashes(conn, transaction, _projectId, clipBoneHashes);
                        }
                        transaction.Commit();
                    }

                    lock (_stateLock)
                    {
                        FlushCount++;
                        StagedSourceFilesCount += sourceFileCount;
                        StagedAssetEdgesCount += edgeCount;
                        StagedModelGroupsCount += groupCount;
                        StagedModelGroupMeshesCount += groupMeshCount;
                        StagedMeshRenderersCount += rendererCount;
                        StagedMeshMaterialsCount += materialCount;
                        StagedMaterialTexturesCount += textureCount;
                        StagedMaterialCachesCount += materialCacheCount;
                        StagedCompositeAssetsCount += compositeCount;
                        StagedCompositeAssetPartsCount += compositePartCount;
                        StagedAnimationClipTargetsCount += animTargetCount;
                        StagedRigBoneHashesCount += rigHashCount;
                        StagedClipBoneHashesCount += clipHashCount;
                    }

                    if (clearLists)
                    {
                        ClearIfMutableCollection(sourceFiles);
                        ClearIfMutableList(edges);
                        ClearIfMutableList(modelGroups);
                        ClearIfMutableList(modelGroupMeshes);
                        ClearIfMutableList(meshRenderers);
                        ClearIfMutableList(meshMaterials);
                        ClearIfMutableList(materialTextures);
                        ClearIfMutableList(materialCaches);
                        ClearIfMutableList(compositeAssets);
                        ClearIfMutableList(compositeAssetParts);
                        ClearIfMutableList(animationClipTargets);
                        ClearIfMutableList(rigBoneHashes);
                        ClearIfMutableList(clipBoneHashes);
                    }
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _activeFlushCount--;
                        if (_activeFlushCount == 0)
                        {
                            Monitor.PulseAll(_stateLock);
                        }
                    }
                }
            }

            public Task<bool> CommitAsync(Action<int, int, string>? progress = null, CancellationToken cancellationToken = default, bool replaceExisting = true)
            {
                CancellationTokenSource? linkedCts = null;
                Task<bool> commitTask;
                lock (_stateLock)
                {
                    EnsureActiveLocked();
                    if (_isCommitting)
                    {
                        throw new InvalidOperationException("SemanticStagingSession commit is already in progress.");
                    }
                    if (_activeFlushCount > 0)
                    {
                        throw new InvalidOperationException("Cannot commit SemanticStagingSession while a flush is in progress.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    _isCommitting = true;
                    _commitCts = linkedCts;
                    try
                    {
                        commitTask = Task.Run(() => CommitCore(progress, replaceExisting, linkedCts.Token, commitAlreadyReserved: true), CancellationToken.None);
                        _activeCommitTask = commitTask;
                    }
                    catch
                    {
                        _isCommitting = false;
                        _commitCts = null;
                        _activeCommitTask = null;
                        Monitor.PulseAll(_stateLock);
                        linkedCts.Dispose();
                        throw;
                    }
                }

                return commitTask;
            }

            public bool Commit(Action<int, int, string>? progress = null, bool replaceExisting = true) =>
                CommitCore(progress, replaceExisting, CancellationToken.None, commitAlreadyReserved: false);

            private bool CommitCore(Action<int, int, string>? progress, bool replaceExisting, CancellationToken cancellationToken, bool commitAlreadyReserved)
            {
                if (!commitAlreadyReserved)
                {
                    lock (_stateLock)
                    {
                        EnsureActiveLocked();
                        if (_isCommitting)
                        {
                            throw new InvalidOperationException("SemanticStagingSession commit is already in progress.");
                        }
                        if (_activeFlushCount > 0)
                        {
                            throw new InvalidOperationException("Cannot commit SemanticStagingSession while a flush is in progress.");
                        }

                        _isCommitting = true;
                    }
                }

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!HasStagedRelations && StagedSourceFilesCount == 0)
                    {
                        DropStagingTablesAndCloseConnection();
                        lock (_stateLock)
                        {
                            if (!_isCommitted)
                            {
                                _isAborted = true;
                            }
                        }
                        return false;
                    }

                    // Full replace: 11 clear steps + 10 staged promotion steps + 1 pre-anim index build + 1 derived cache backfill
                    // + 4 animation promotion sub-steps + 1 post-anim index build + 1 staging cleanup = 29 steps
                    // Incremental merge: skips table clear and index drop/rebuild = 17 steps
                    var totalWork = replaceExisting ? 29 : 17;
                    var reporter = new ThrottledProgressReporter(totalWork, progress);
                    reporter.Report("Waiting for SQLite writer", force: true);

                    using (AcquireDbWriteLock(_dbPath, cancellationToken))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        reporter.Report("Opening SQLite connection", force: true);
                        var conn = GetOrOpenStagedConnection();
                        try
                        {
                            reporter.Report("Resolving project row", force: true);
                            var foundProjectId = FindProjectId(conn, null, _folderPath, _projectSignature, _owner._caseSensitivePaths);
                            if (foundProjectId == null)
                            {
                                _owner.EvictProjectIdCacheEntry(_dbPath, _folderPath, _projectSignature);
                                using (var cleanupTx = conn.BeginTransaction())
                                {
                                    DropSemanticStagingTables(conn, cleanupTx);
                                    cleanupTx.Commit();
                                }
                                lock (_stateLock)
                                {
                                    _isAborted = true;
                                }
                                return false;
                            }

                            var projectId = foundProjectId.Value;
                            _projectId = projectId;
                            _owner.CacheProjectId(_dbPath, _folderPath, _projectSignature, projectId);

                            SetSynchronousMode(conn, "OFF");
                            SetCacheSizeKiB(conn, -131072);
                            try
                            {
                                using var transaction = conn.BeginTransaction();
                                SaveProjectIndexingState(
                                    conn,
                                    transaction,
                                    projectId,
                                    "saving_connections",
                                    reporter.ProcessedWork,
                                    reporter.TotalWork,
                                    "Preparing staged semantic relation commit",
                                    completed: false);

                                cancellationToken.ThrowIfCancellationRequested();
                                if (replaceExisting)
                                {
                                    DropSemanticBulkSecondaryIndexes(conn, transaction);
                                    cancellationToken.ThrowIfCancellationRequested();
                                    ClearSemanticRelationTablesForProject(conn, transaction, projectId, reporter.Advance, createSecondaryIndexes: false);
                                }

                                cancellationToken.ThrowIfCancellationRequested();
                                PromoteStagedSemanticRelationsToLive(conn, transaction, projectId, reporter.Advance);

                                if (replaceExisting)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    reporter.Report("Rebuilding remaining semantic relation indexes", force: true);
                                    CreateSemanticBulkSecondaryIndexes(conn, transaction);
                                    reporter.Advance("Rebuilt semantic relation indexes");
                                }

                                cancellationToken.ThrowIfCancellationRequested();
                                DropSemanticStagingTables(conn, transaction);
                                reporter.Advance("Cleaned semantic staging tables");

                                cancellationToken.ThrowIfCancellationRequested();
                                reporter.Report("Committing semantic relations", force: true);
                                reporter.MarkCompleted("Semantic relations saved");
                                SaveProjectIndexingState(
                                    conn,
                                    transaction,
                                    projectId,
                                    "connections_completed",
                                    reporter.ProcessedWork,
                                    reporter.TotalWork,
                                    reporter.CurrentStage,
                                    completed: true);
                                IncrementCommitGeneration(conn, transaction);
                                transaction.Commit();
                                lock (_stateLock)
                                {
                                    _isCommitted = true;
                                }
                            }
                            finally
                            {
                                SetCacheSizeKiB(conn, ConnectionCacheSizeKiB);
                                SetSynchronousMode(conn, "NORMAL");
                            }

                            _owner.NotifyDatabaseMutated(_dbPath);
                            if (replaceExisting)
                            {
                                reporter.Report("Analyzing SQLite statistics", force: true);
                                TryAnalyzeSemanticTables(conn, "staged semantic relations");
                            }
                            else
                            {
                                TryOptimizeDatabase(conn, "incremental semantic relations");
                            }
                            _owner.InvalidateReadConnectionPool(_dbPath);
                            reporter.Report("Checkpointing SQLite WAL", force: true);
                            TryCheckpointWal(conn, "staged semantic relations");
                            reporter.Report("Semantic relations saved", force: true);
                            return true;
                        }
                        finally
                        {
                            CloseStagedConnection();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to commit staged semantic asset relations: {ex.Message}");
                    return false;
                }
                finally
                {
                    CancellationTokenSource? ctsToDispose;
                    lock (_stateLock)
                    {
                        _isCommitting = false;
                        _activeCommitTask = null;
                        ctsToDispose = _commitCts;
                        _commitCts = null;
                        Monitor.PulseAll(_stateLock);
                    }

                    ctsToDispose?.Dispose();
                }
            }

            private void DropStagingTablesAndCloseConnection()
            {
                try
                {
                    using (AcquireDbWriteLock(_dbPath))
                    {
                        try
                        {
                            if (!File.Exists(_dbPath))
                            {
                                return;
                            }

                            var conn = GetOrOpenStagedConnection();
                            using var transaction = conn.BeginTransaction();
                            DropSemanticStagingTables(conn, transaction);
                            transaction.Commit();
                        }
                        finally
                        {
                            CloseStagedConnection();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to abort semantic staging session: {ex.Message}");
                }
            }

            public void Abort()
            {
                Task<bool>? activeCommit;
                lock (_stateLock)
                {
                    if (_isCommitted || _isAborted)
                    {
                        while (_isAborting)
                        {
                            Monitor.Wait(_stateLock);
                        }
                        return;
                    }

                    activeCommit = _activeCommitTask;
                    if (_isCommitting)
                    {
                        try
                        {
                            _commitCts?.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                }

                if (activeCommit != null)
                {
                    try
                    {
                        activeCommit.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (AggregateException)
                    {
                    }
                }

                lock (_stateLock)
                {
                    while (_isCommitting || _activeFlushCount > 0 || _isAborting)
                    {
                        Monitor.Wait(_stateLock);
                    }

                    if (_isCommitted || _isAborted)
                    {
                        return;
                    }

                    _isAborting = true;
                }

                try
                {
                    DropStagingTablesAndCloseConnection();
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _isAborting = false;
                        _isAborted = true;
                        Monitor.PulseAll(_stateLock);
                    }
                }
            }

            public void Dispose()
            {
                bool shouldAbort;
                lock (_stateLock)
                {
                    if (_isDisposed)
                    {
                        while (_isCommitting || _activeFlushCount > 0 || _isAborting)
                        {
                            Monitor.Wait(_stateLock);
                        }
                        return;
                    }

                    _isDisposed = true;
                    shouldAbort = !_isCommitted && !_isAborted;
                }

                if (shouldAbort)
                {
                    Abort();
                }
                else
                {
                    lock (_stateLock)
                    {
                        while (_isCommitting || _activeFlushCount > 0 || _isAborting)
                        {
                            Monitor.Wait(_stateLock);
                        }
                    }

                    using (AcquireDbWriteLock(_dbPath))
                    {
                        CloseStagedConnection();
                    }
                }
            }

            private void EnsureActiveLocked()
            {
                if (_isCommitted)
                {
                    throw new InvalidOperationException("SemanticStagingSession has already been committed.");
                }

                if (_isAborted || _isDisposed)
                {
                    throw new ObjectDisposedException(nameof(SemanticStagingSession));
                }
            }

            private static void ClearIfMutableList<T>(IReadOnlyList<T>? list)
            {
                if (list is List<T> concreteList)
                {
                    concreteList.Clear();
                }
                else if (list is IList untypedList && !untypedList.IsReadOnly && !untypedList.IsFixedSize)
                {
                    untypedList.Clear();
                }
            }

            private static void ClearIfMutableCollection<T>(IReadOnlyCollection<T>? collection)
            {
                if (collection is List<T> concreteList)
                {
                    concreteList.Clear();
                }
                else if (collection is ICollection<T> mutableCollection && !mutableCollection.IsReadOnly && collection is not T[])
                {
                    mutableCollection.Clear();
                }
            }
        }

        internal bool SaveSemanticRelations(
            string folderPath,
            string signature,
            SemanticAssetRelations relations,
            bool replaceExisting = false,
            Action<int, int, string>? progress = null)
        {
            if (relations == null || (!relations.HasRelations && relations.SourceFiles.Count == 0))
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                var clearWork = replaceExisting ? 11 : 0;
                var totalWork = Math.Max(1,
                    relations.SourceFiles.Count
                    + relations.AssetEdges.Count
                    + relations.ModelGroups.Count
                    + relations.ModelGroupMeshes.Count
                    + relations.MeshRenderers.Count
                    + relations.MeshMaterials.Count
                    + relations.MaterialTextures.Count
                    + relations.MaterialCaches.Count
                    + relations.CompositeAssets.Count
                    + relations.CompositeAssetParts.Count
                    + relations.AnimationClipTargets.Count
                    + relations.RigBoneHashes.Count
                    + relations.ClipBoneHashes.Count
                    + clearWork
                    + 8);
                var reporter = new ThrottledProgressReporter(totalWork, progress);

                reporter.Report("Waiting for SQLite writer", force: true);
                using (AcquireDbWriteLock(dbPath))
                {
                    reporter.Report("Opening SQLite connection", force: true);
                    using var conn = CreateConnectionByDbPath(dbPath);

                    reporter.Report("Resolving project row", force: true);
                    var foundProjectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                    if (foundProjectId == null)
                    {
                        EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                        return false;
                    }

                    var projectId = foundProjectId.Value;
                    CacheProjectId(dbPath, folderPath, signature, projectId);

                    if (replaceExisting)
                    {
                        SaveSemanticRelationsBulkReplace(conn, projectId, relations, reporter);
                        reporter.Report("Analyzing SQLite statistics", force: true);
                        TryAnalyzeSemanticTables(conn, "semantic relations");
                    }
                    else
                    {
                        SaveSemanticRelationsIncremental(conn, projectId, relations, reporter);
                    }

                    NotifyDatabaseMutated(dbPath);
                    reporter.Report("Checkpointing SQLite WAL", force: true);
                    TryCheckpointWal(conn, "semantic relations");
                    reporter.Report("Semantic relations saved", force: true);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save semantic asset relations: {ex.Message}");
                return false;
            }
        }

        private static void TryAnalyzeSemanticTables(SqliteConnection conn, string context)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    ANALYZE AssetEdges;
                    ANALYZE ModelGroups;
                    ANALYZE ModelGroupMeshes;
                    ANALYZE MeshRenderers;
                    ANALYZE MeshMaterials;
                    ANALYZE MaterialTextures;
                    ANALYZE MaterialCache;
                    ANALYZE MeshMaterialResolvedCache;
                    ANALYZE AnimationClipTargets;";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Logger.Warning($"SQLite ANALYZE for {context} failed: {ex.Message}");
            }
        }

        private static void SaveSemanticRelationsBulkReplace(
            SqliteConnection conn,
            long projectId,
            SemanticAssetRelations relations,
            ThrottledProgressReporter reporter)
        {
            SetSynchronousMode(conn, "OFF");
            try
            {
                using var transaction = conn.BeginTransaction();
                SaveProjectIndexingState(
                    conn,
                    transaction,
                    projectId,
                    "saving_connections",
                    reporter.ProcessedWork,
                    reporter.TotalWork,
                    "Preparing semantic relation save",
                    completed: false);

                ClearSemanticRelationTablesForProject(conn, transaction, projectId, reporter.Advance, createSecondaryIndexes: false);
                DropSemanticBulkSecondaryIndexes(conn, transaction);

                InsertSemanticSourceFiles(conn, transaction, projectId, relations.SourceFiles, reporter.Advance);
                var assetSourceFileIds = LoadAssetSourceFileIdMap(conn, transaction, projectId);

                InsertAssetEdges(conn, transaction, projectId, relations.AssetEdges, 0, relations.AssetEdges.Count, assetSourceFileIds, reporter.Advance);
                InsertModelGroups(conn, transaction, projectId, relations.ModelGroups, 0, relations.ModelGroups.Count, reporter.Advance);
                InsertModelGroupMeshes(conn, transaction, projectId, relations.ModelGroupMeshes, 0, relations.ModelGroupMeshes.Count, reporter.Advance);
                InsertMeshRenderers(conn, transaction, projectId, relations.MeshRenderers, 0, relations.MeshRenderers.Count, reporter.Advance);
                InsertMeshMaterials(conn, transaction, projectId, relations.MeshMaterials, 0, relations.MeshMaterials.Count, reporter.Advance);
                InsertMaterialTextures(conn, transaction, projectId, relations.MaterialTextures, 0, relations.MaterialTextures.Count, reporter.Advance);
                InsertMaterialCaches(conn, transaction, projectId, relations.MaterialCaches, 0, relations.MaterialCaches.Count, reporter.Advance);
                InsertCompositeAssets(conn, transaction, projectId, relations.CompositeAssets, 0, relations.CompositeAssets.Count, reporter.Advance);
                InsertCompositeAssetParts(conn, transaction, projectId, relations.CompositeAssetParts, 0, relations.CompositeAssetParts.Count, reporter.Advance);

                reporter.Report("Building pre-animation relation indexes", force: true);
                CreateSemanticPreAnimationIndexes(conn, transaction);
                BackfillV15DerivedCachesForProject(conn, transaction, projectId);
                StageAndPromoteAnimationRelations(conn, transaction, projectId, relations, reporter.Advance);

                reporter.Report("Rebuilding semantic relation indexes", force: true);
                CreateSemanticBulkSecondaryIndexes(conn, transaction);

                reporter.Report("Committing semantic relations", force: true);
                reporter.MarkCompleted("Semantic relations saved");
                SaveProjectIndexingState(
                    conn,
                    transaction,
                    projectId,
                    "connections_completed",
                    reporter.ProcessedWork,
                    reporter.TotalWork,
                    reporter.CurrentStage,
                    completed: true);
                IncrementCommitGeneration(conn, transaction);
                transaction.Commit();
            }
            finally
            {
                SetSynchronousMode(conn, "NORMAL");
            }
        }

        private static void SaveSemanticRelationsIncremental(
            SqliteConnection conn,
            long projectId,
            SemanticAssetRelations relations,
            ThrottledProgressReporter reporter)
        {
            using (var transaction = conn.BeginTransaction())
            {
                SaveProjectIndexingState(
                    conn,
                    transaction,
                    projectId,
                    "saving_connections",
                    reporter.ProcessedWork,
                    reporter.TotalWork,
                    "Preparing semantic relation save",
                    completed: false);
                InsertSemanticSourceFiles(conn, transaction, projectId, relations.SourceFiles, reporter.Advance);
                SaveProjectIndexingState(
                    conn,
                    transaction,
                    projectId,
                    "saving_connections",
                    reporter.ProcessedWork,
                    reporter.TotalWork,
                    string.IsNullOrWhiteSpace(reporter.CurrentStage) ? "Saving semantic source files" : reporter.CurrentStage,
                    completed: false);
                transaction.Commit();
            }

            Dictionary<string, long> assetSourceFileIds;
            using (var transaction = conn.BeginTransaction())
            {
                assetSourceFileIds = LoadAssetSourceFileIdMap(conn, transaction, projectId);
                transaction.Commit();
            }

            ExecuteInCommitChunks(
                conn,
                relations.AssetEdges.Count,
                (c, tx, offset, count) => InsertAssetEdges(c, tx, projectId, relations.AssetEdges, offset, count, assetSourceFileIds, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.ModelGroups.Count,
                (c, tx, offset, count) => InsertModelGroups(c, tx, projectId, relations.ModelGroups, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.ModelGroupMeshes.Count,
                (c, tx, offset, count) => InsertModelGroupMeshes(c, tx, projectId, relations.ModelGroupMeshes, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.MeshRenderers.Count,
                (c, tx, offset, count) => InsertMeshRenderers(c, tx, projectId, relations.MeshRenderers, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.MeshMaterials.Count,
                (c, tx, offset, count) => InsertMeshMaterials(c, tx, projectId, relations.MeshMaterials, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.MaterialTextures.Count,
                (c, tx, offset, count) => InsertMaterialTextures(c, tx, projectId, relations.MaterialTextures, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.MaterialCaches.Count,
                (c, tx, offset, count) => InsertMaterialCaches(c, tx, projectId, relations.MaterialCaches, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.CompositeAssets.Count,
                (c, tx, offset, count) => InsertCompositeAssets(c, tx, projectId, relations.CompositeAssets, offset, count, reporter.Advance),
                SaveProgressCheckpoint);
            ExecuteInCommitChunks(
                conn,
                relations.CompositeAssetParts.Count,
                (c, tx, offset, count) => InsertCompositeAssetParts(c, tx, projectId, relations.CompositeAssetParts, offset, count, reporter.Advance),
                SaveProgressCheckpoint);

            using (var transaction = conn.BeginTransaction())
            {
                BackfillV15DerivedCachesForProject(conn, transaction, projectId);
                StageAndPromoteAnimationRelations(conn, transaction, projectId, relations, reporter.Advance);
                SaveProgressCheckpoint(conn, transaction);
                transaction.Commit();
            }

            reporter.Report("Committing semantic relations", force: true);
            using (var transaction = conn.BeginTransaction())
            {
                reporter.MarkCompleted("Semantic relations saved");
                SaveProjectIndexingState(
                    conn,
                    transaction,
                    projectId,
                    "connections_completed",
                    reporter.ProcessedWork,
                    reporter.TotalWork,
                    reporter.CurrentStage,
                    completed: true);
                IncrementCommitGeneration(conn, transaction);
                transaction.Commit();
            }

            void SaveProgressCheckpoint(SqliteConnection checkpointConn, SqliteTransaction checkpointTransaction)
            {
                SaveProjectIndexingState(
                    checkpointConn,
                    checkpointTransaction,
                    projectId,
                    "saving_connections",
                    reporter.ProcessedWork,
                    reporter.TotalWork,
                    string.IsNullOrWhiteSpace(reporter.CurrentStage) ? "Saving semantic relations" : reporter.CurrentStage,
                    completed: false);
            }
        }

        internal void ClearSemanticRelations(string folderPath, string signature)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    using var transaction = conn.BeginTransaction();
                    var projectId = FindProjectId(conn, transaction, folderPath, signature, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                        return;
                    }

                    ClearSemanticRelationTablesForProject(conn, transaction, projectId.Value);
                    IncrementCommitGeneration(conn, transaction);
                    transaction.Commit();
                    NotifyDatabaseMutated(dbPath);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to clear semantic asset relations: {ex.Message}");
            }
        }

        private static void ClearSemanticRelationTablesForProject(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            Action<string>? advanceProgress = null,
            bool createSecondaryIndexes = true)
        {
            if (IsSingleProjectDatabase(conn, transaction, projectId))
            {
                RecreateSemanticTablesInTransaction(
                    conn,
                    transaction,
                    dropExistingFirst: true,
                    createSecondaryIndexes: createSecondaryIndexes);
                for (var i = 0; i < 11; i++)
                {
                    advanceProgress?.Invoke("Resetting semantic relation tables (O(1))");
                }
                return;
            }

            var tables = new[]
            {
                "AnimationClipTargets",
                "CompositeAssetParts",
                "CompositeAssets",
                "MeshMaterialResolvedCache",
                "MaterialCache",
                "MaterialTextures",
                "MeshMaterials",
                "MeshRenderers",
                "ModelGroupMeshes",
                "ModelGroups",
                "AssetEdges"
            };

            foreach (var table in tables)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = $"DELETE FROM {table} WHERE ProjectId = @projectId";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Clearing old {table} rows");
            }
        }

        private static void ExecuteInCommitChunks(
            SqliteConnection conn,
            int totalCount,
            Action<SqliteConnection, SqliteTransaction, int, int> insertChunk,
            Action<SqliteConnection, SqliteTransaction> saveProgress)
        {
            for (var offset = 0; offset < totalCount; offset += SemanticRelationCommitBatchSize)
            {
                using var transaction = conn.BeginTransaction();
                insertChunk(conn, transaction, offset, SemanticRelationCommitBatchSize);
                saveProgress(conn, transaction);
                transaction.Commit();
            }
        }

        private static Dictionary<string, long> LoadAssetSourceFileIdMap(SqliteConnection conn, SqliteTransaction transaction, long projectId)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT UniqueID, SourceFileId
                FROM Assets
                WHERE ProjectId = @projectId
                  AND SourceFileId IS NOT NULL";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var uniqueId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                if (!string.IsNullOrEmpty(uniqueId))
                {
                    result[uniqueId] = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                }
            }

            return result;
        }

        private static void InsertSemanticSourceFiles(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyCollection<SemanticSourceFileEntry> sourceFiles,
            Action<string>? advanceProgress = null)
        {
            if (sourceFiles.Count == 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO SourceFiles (ProjectId, SerializedFileName, OriginalPath, UnityVersion, ObjectCount)
                VALUES (@projectId, @serializedFileName, @originalPath, @unityVersion, @objectCount)
                ON CONFLICT(ProjectId, SerializedFileName, OriginalPath)
                DO UPDATE SET
                    UnityVersion = excluded.UnityVersion,
                    ObjectCount = excluded.ObjectCount,
                    LastSeen = CURRENT_TIMESTAMP";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pSerializedFileName = cmd.Parameters.Add("@serializedFileName", SqliteType.Text);
            var pOriginalPath = cmd.Parameters.Add("@originalPath", SqliteType.Text);
            var pUnityVersion = cmd.Parameters.Add("@unityVersion", SqliteType.Text);
            var pObjectCount = cmd.Parameters.Add("@objectCount", SqliteType.Integer);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var rowIndex = 0;
            foreach (var sourceFile in sourceFiles)
            {
                pSerializedFileName.Value = sourceFile.SerializedFileName;
                pOriginalPath.Value = sourceFile.OriginalPath;
                pUnityVersion.Value = sourceFile.UnityVersion;
                pObjectCount.Value = BoxSmallInt(sourceFile.ObjectCount);
                cmd.ExecuteNonQuery();
                rowIndex++;
                advanceProgress?.Invoke($"Saving semantic source files: {rowIndex:N0}/{sourceFiles.Count:N0}");
            }
        }

        private static void InsertAssetEdges(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticAssetEdgeRelation> edges,
            int startIndex,
            int count,
            IReadOnlyDictionary<string, long> assetSourceFileIds,
            Action<string>? advanceProgress = null)
        {
            if (edges.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO AssetEdges (
                    ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetAssetUniqueID,
                    SourceFileId, SourcePathID, TargetFileId, TargetPathID, IsResolved)
                VALUES (
                    @projectId, @sourceAssetId, @edgeKind, @slotName, @slotIndex, @targetAssetId,
                    @sourceFileId, @sourcePathId, @targetFileId, @targetPathId, @isResolved)
                ON CONFLICT(ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetFileId, TargetPathID)
                DO UPDATE SET
                    TargetAssetUniqueID = excluded.TargetAssetUniqueID,
                    IsResolved = excluded.IsResolved";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pSourceAssetId = cmd.Parameters.Add("@sourceAssetId", SqliteType.Text);
            var pEdgeKind = cmd.Parameters.Add("@edgeKind", SqliteType.Text);
            var pSlotName = cmd.Parameters.Add("@slotName", SqliteType.Text);
            var pSlotIndex = cmd.Parameters.Add("@slotIndex", SqliteType.Integer);
            var pTargetAssetId = cmd.Parameters.Add("@targetAssetId", SqliteType.Text);
            var pSourceFileId = cmd.Parameters.Add("@sourceFileId", SqliteType.Integer);
            var pSourcePathId = cmd.Parameters.Add("@sourcePathId", SqliteType.Integer);
            var pTargetFileId = cmd.Parameters.Add("@targetFileId", SqliteType.Integer);
            var pTargetPathId = cmd.Parameters.Add("@targetPathId", SqliteType.Integer);
            var pIsResolved = cmd.Parameters.Add("@isResolved", SqliteType.Integer);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(edges.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var edge = edges[i];
                pSourceAssetId.Value = edge.SourceAssetId;
                pEdgeKind.Value = edge.EdgeKind;
                pSlotName.Value = edge.SlotName;
                pSlotIndex.Value = BoxSmallInt(edge.SlotIndex);
                pTargetAssetId.Value = edge.TargetAssetId;
                // Unity's m_FileID is an offset in the owner's externals, never a SourceFiles primary key.
                assetSourceFileIds.TryGetValue(edge.SourceAssetId, out var sourceFileId);
                assetSourceFileIds.TryGetValue(edge.TargetAssetId, out var targetFileId);
                pSourceFileId.Value = sourceFileId;
                pSourcePathId.Value = edge.SourcePathId;
                pTargetFileId.Value = targetFileId;
                pTargetPathId.Value = edge.TargetPathId;
                pIsResolved.Value = BoxBoolInt(edge.IsResolved && targetFileId > 0);
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving asset edges: {i + 1:N0}/{edges.Count:N0}");
            }
        }

        private static void InsertModelGroups(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticModelGroupRelation> groups,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (groups.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO ModelGroups (
                    ProjectId, GroupAssetUniqueID, GroupKind, GroupName,
                    RootGameObjectAssetUniqueID, RootGameObjectName,
                    AnimatorAssetUniqueID, AvatarAssetUniqueID, ControllerAssetUniqueID,
                    SourceFileName, Confidence, ConfidenceReason)
                VALUES (
                    @projectId, @groupId, @groupKind, @groupName,
                    @rootGameObjectId, @rootGameObjectName,
                    @animatorId, @avatarId, @controllerId,
                    @sourceFileName, @confidence, @confidenceReason)
                ON CONFLICT(ProjectId, GroupAssetUniqueID)
                DO UPDATE SET
                    GroupKind = excluded.GroupKind,
                    GroupName = excluded.GroupName,
                    RootGameObjectAssetUniqueID = excluded.RootGameObjectAssetUniqueID,
                    RootGameObjectName = excluded.RootGameObjectName,
                    AnimatorAssetUniqueID = excluded.AnimatorAssetUniqueID,
                    AvatarAssetUniqueID = excluded.AvatarAssetUniqueID,
                    ControllerAssetUniqueID = excluded.ControllerAssetUniqueID,
                    SourceFileName = excluded.SourceFileName,
                    Confidence = excluded.Confidence,
                    ConfidenceReason = excluded.ConfidenceReason";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pGroupId = cmd.Parameters.Add("@groupId", SqliteType.Text);
            var pGroupKind = cmd.Parameters.Add("@groupKind", SqliteType.Text);
            var pGroupName = cmd.Parameters.Add("@groupName", SqliteType.Text);
            var pRootGameObjectId = cmd.Parameters.Add("@rootGameObjectId", SqliteType.Text);
            var pRootGameObjectName = cmd.Parameters.Add("@rootGameObjectName", SqliteType.Text);
            var pAnimatorId = cmd.Parameters.Add("@animatorId", SqliteType.Text);
            var pAvatarId = cmd.Parameters.Add("@avatarId", SqliteType.Text);
            var pControllerId = cmd.Parameters.Add("@controllerId", SqliteType.Text);
            var pSourceFileName = cmd.Parameters.Add("@sourceFileName", SqliteType.Text);
            var pConfidence = cmd.Parameters.Add("@confidence", SqliteType.Integer);
            var pConfidenceReason = cmd.Parameters.Add("@confidenceReason", SqliteType.Text);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(groups.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var group = groups[i];
                pGroupId.Value = group.GroupId;
                pGroupKind.Value = group.GroupKind;
                pGroupName.Value = group.GroupName;
                pRootGameObjectId.Value = group.RootGameObjectAssetId;
                pRootGameObjectName.Value = group.RootGameObjectName;
                pAnimatorId.Value = group.AnimatorAssetId;
                pAvatarId.Value = group.AvatarAssetId;
                pControllerId.Value = group.ControllerAssetId;
                pSourceFileName.Value = group.SourceFileName;
                pConfidence.Value = BoxSmallInt(group.Confidence);
                pConfidenceReason.Value = group.ConfidenceReason;
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving model groups: {i + 1:N0}/{groups.Count:N0}");
            }
        }

        private static void InsertModelGroupMeshes(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticModelGroupMeshRelation> meshes,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (meshes.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO ModelGroupMeshes (
                    ProjectId, GroupAssetUniqueID, MeshAssetUniqueID, RendererAssetUniqueID,
                    RendererType, GameObjectAssetUniqueID, GameObjectName,
                    SlotIndex, TransformMatrix, Confidence, ConfidenceReason)
                VALUES (
                    @projectId, @groupId, @meshId, @rendererId,
                    @rendererType, @gameObjectId, @gameObjectName,
                    @slotIndex, @transformMatrix, @confidence, @confidenceReason)
                ON CONFLICT(ProjectId, GroupAssetUniqueID, MeshAssetUniqueID, RendererAssetUniqueID)
                DO UPDATE SET
                    RendererType = excluded.RendererType,
                    GameObjectAssetUniqueID = excluded.GameObjectAssetUniqueID,
                    GameObjectName = excluded.GameObjectName,
                    SlotIndex = excluded.SlotIndex,
                    TransformMatrix = excluded.TransformMatrix,
                    Confidence = excluded.Confidence,
                    ConfidenceReason = excluded.ConfidenceReason";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pGroupId = cmd.Parameters.Add("@groupId", SqliteType.Text);
            var pMeshId = cmd.Parameters.Add("@meshId", SqliteType.Text);
            var pRendererId = cmd.Parameters.Add("@rendererId", SqliteType.Text);
            var pRendererType = cmd.Parameters.Add("@rendererType", SqliteType.Text);
            var pGameObjectId = cmd.Parameters.Add("@gameObjectId", SqliteType.Text);
            var pGameObjectName = cmd.Parameters.Add("@gameObjectName", SqliteType.Text);
            var pSlotIndex = cmd.Parameters.Add("@slotIndex", SqliteType.Integer);
            var pTransformMatrix = cmd.Parameters.Add("@transformMatrix", SqliteType.Blob);
            var pConfidence = cmd.Parameters.Add("@confidence", SqliteType.Integer);
            var pConfidenceReason = cmd.Parameters.Add("@confidenceReason", SqliteType.Text);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(meshes.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var mesh = meshes[i];
                pGroupId.Value = mesh.GroupId;
                pMeshId.Value = mesh.MeshAssetId;
                pRendererId.Value = mesh.RendererAssetId;
                pRendererType.Value = mesh.RendererType;
                pGameObjectId.Value = mesh.GameObjectAssetId;
                pGameObjectName.Value = mesh.GameObjectName;
                pSlotIndex.Value = BoxSmallInt(mesh.SlotIndex);
                pTransformMatrix.Value = (object?)SerializeTransformMatrix(mesh.LocalToWorldMatrix) ?? DBNull.Value;
                pConfidence.Value = BoxSmallInt(mesh.Confidence);
                pConfidenceReason.Value = mesh.ConfidenceReason;
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving model group meshes: {i + 1:N0}/{meshes.Count:N0}");
            }
        }

        private static void InsertMeshRenderers(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMeshRendererRelation> renderers,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (renderers.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO MeshRenderers (
                    ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID, GameObjectName, Description)
                VALUES (
                    @projectId, @meshAssetId, @rendererAssetId, @rendererType, @gameObjectAssetId, @gameObjectName, @description)
                ON CONFLICT(ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, RendererType)
                DO UPDATE SET
                    GameObjectAssetUniqueID = excluded.GameObjectAssetUniqueID,
                    GameObjectName = excluded.GameObjectName,
                    Description = excluded.Description";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMeshAssetId = cmd.Parameters.Add("@meshAssetId", SqliteType.Text);
            var pRendererAssetId = cmd.Parameters.Add("@rendererAssetId", SqliteType.Text);
            var pRendererType = cmd.Parameters.Add("@rendererType", SqliteType.Text);
            var pGameObjectAssetId = cmd.Parameters.Add("@gameObjectAssetId", SqliteType.Text);
            var pGameObjectName = cmd.Parameters.Add("@gameObjectName", SqliteType.Text);
            var pDescription = cmd.Parameters.Add("@description", SqliteType.Text);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(renderers.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var renderer = renderers[i];
                pMeshAssetId.Value = renderer.MeshAssetId;
                pRendererAssetId.Value = renderer.RendererAssetId;
                pRendererType.Value = renderer.RendererType;
                pGameObjectAssetId.Value = renderer.GameObjectAssetId;
                pGameObjectName.Value = renderer.GameObjectName;
                pDescription.Value = renderer.Description;
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving mesh renderers: {i + 1:N0}/{renderers.Count:N0}");
            }
        }

        private static void InsertMeshMaterials(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMeshMaterialRelation> materials,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (materials.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO MeshMaterials (
                    ProjectId, MeshAssetUniqueID, MaterialAssetUniqueID, RendererAssetUniqueID, RendererType, SubMeshIndex, MaterialSlotIndex, MaterialScore)
                VALUES (
                    @projectId, @meshAssetId, @materialAssetId, @rendererAssetId, @rendererType, @subMeshIndex, @materialSlotIndex, @materialScore)
                ON CONFLICT(ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, SubMeshIndex, MaterialSlotIndex, MaterialAssetUniqueID)
                DO UPDATE SET
                    RendererType = excluded.RendererType,
                    MaterialScore = excluded.MaterialScore";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMeshAssetId = cmd.Parameters.Add("@meshAssetId", SqliteType.Text);
            var pMaterialAssetId = cmd.Parameters.Add("@materialAssetId", SqliteType.Text);
            var pRendererAssetId = cmd.Parameters.Add("@rendererAssetId", SqliteType.Text);
            var pRendererType = cmd.Parameters.Add("@rendererType", SqliteType.Text);
            var pSubMeshIndex = cmd.Parameters.Add("@subMeshIndex", SqliteType.Integer);
            var pMaterialSlotIndex = cmd.Parameters.Add("@materialSlotIndex", SqliteType.Integer);
            var pMaterialScore = cmd.Parameters.Add("@materialScore", SqliteType.Integer);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(materials.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var material = materials[i];
                pMeshAssetId.Value = material.MeshAssetId;
                pMaterialAssetId.Value = material.MaterialAssetId;
                pRendererAssetId.Value = material.RendererAssetId;
                pRendererType.Value = material.RendererType;
                pSubMeshIndex.Value = BoxSmallInt(material.SubMeshIndex);
                pMaterialSlotIndex.Value = BoxSmallInt(material.MaterialSlotIndex);
                pMaterialScore.Value = BoxSmallInt(material.MaterialScore);
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving mesh materials: {i + 1:N0}/{materials.Count:N0}");
            }
        }

        private static void InsertMaterialTextures(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMaterialTextureRelation> textures,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (textures.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO MaterialTextures (
                    ProjectId, MaterialAssetUniqueID, PreviewMaterialAssetUniqueID, SlotName, SlotIndex, TextureAssetUniqueID, TextureFileId, TexturePathID, IsResolved, IsMainTexture,
                    ScaleX, ScaleY, OffsetX, OffsetY, ResolutionSource)
                VALUES (
                    @projectId, @materialAssetId, @previewMaterialAssetId, @slotName, @slotIndex, @textureAssetId, @textureFileId, @texturePathId, @isResolved, @isMainTexture,
                    @scaleX, @scaleY, @offsetX, @offsetY, @resolutionSource)
                ON CONFLICT(ProjectId, MaterialAssetUniqueID, SlotName, SlotIndex, TextureFileId, TexturePathID, TextureAssetUniqueID)
                DO UPDATE SET
                    PreviewMaterialAssetUniqueID = excluded.PreviewMaterialAssetUniqueID,
                    IsResolved = excluded.IsResolved,
                    IsMainTexture = excluded.IsMainTexture,
                    ScaleX = excluded.ScaleX,
                    ScaleY = excluded.ScaleY,
                    OffsetX = excluded.OffsetX,
                    OffsetY = excluded.OffsetY,
                    ResolutionSource = excluded.ResolutionSource";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMaterialAssetId = cmd.Parameters.Add("@materialAssetId", SqliteType.Text);
            var pPreviewMaterialAssetId = cmd.Parameters.Add("@previewMaterialAssetId", SqliteType.Text);
            var pSlotName = cmd.Parameters.Add("@slotName", SqliteType.Text);
            var pSlotIndex = cmd.Parameters.Add("@slotIndex", SqliteType.Integer);
            var pTextureAssetId = cmd.Parameters.Add("@textureAssetId", SqliteType.Text);
            var pTextureFileId = cmd.Parameters.Add("@textureFileId", SqliteType.Integer);
            var pTexturePathId = cmd.Parameters.Add("@texturePathId", SqliteType.Integer);
            var pIsResolved = cmd.Parameters.Add("@isResolved", SqliteType.Integer);
            var pIsMainTexture = cmd.Parameters.Add("@isMainTexture", SqliteType.Integer);
            var pScaleX = cmd.Parameters.Add("@scaleX", SqliteType.Real);
            var pScaleY = cmd.Parameters.Add("@scaleY", SqliteType.Real);
            var pOffsetX = cmd.Parameters.Add("@offsetX", SqliteType.Real);
            var pOffsetY = cmd.Parameters.Add("@offsetY", SqliteType.Real);
            var pResolutionSource = cmd.Parameters.Add("@resolutionSource", SqliteType.Text);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(textures.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var texture = textures[i];
                pMaterialAssetId.Value = texture.MaterialAssetId;
                pPreviewMaterialAssetId.Value = texture.PreviewMaterialAssetId;
                pSlotName.Value = texture.SlotName;
                pSlotIndex.Value = BoxSmallInt(texture.SlotIndex);
                pTextureAssetId.Value = texture.TextureAssetId;
                pTextureFileId.Value = texture.TextureFileId;
                pTexturePathId.Value = texture.TexturePathId;
                pIsResolved.Value = BoxBoolInt(texture.IsResolved);
                pIsMainTexture.Value = BoxBoolInt(texture.IsMainTexture);
                pScaleX.Value = texture.ScaleX;
                pScaleY.Value = texture.ScaleY;
                pOffsetX.Value = texture.OffsetX;
                pOffsetY.Value = texture.OffsetY;
                pResolutionSource.Value = texture.ResolutionSource;
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving material textures: {i + 1:N0}/{textures.Count:N0}");
            }
        }

        private static void InsertMaterialCaches(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMaterialCacheEntry> entries,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (entries.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO MaterialCache (
                    ProjectId, MaterialAssetUniqueID, MaterialName, ParentMaterialAssetUniqueID,
                    MainTextureAssetUniqueID, MainTextureSlotName,
                    BaseColorR, BaseColorG, BaseColorB, BaseColorA,
                    ShaderName, TextureSlotCount, ResolutionSource)
                VALUES (
                    @projectId, @materialAssetId, @materialName, @parentMaterialAssetId,
                    @mainTextureAssetId, @mainTextureSlotName,
                    @baseColorR, @baseColorG, @baseColorB, @baseColorA,
                    @shaderName, @textureSlotCount, @resolutionSource)
                ON CONFLICT(ProjectId, MaterialAssetUniqueID)
                DO UPDATE SET
                    MaterialName = CASE WHEN excluded.MaterialName <> '' THEN excluded.MaterialName ELSE MaterialCache.MaterialName END,
                    ParentMaterialAssetUniqueID = CASE WHEN excluded.ParentMaterialAssetUniqueID <> '' THEN excluded.ParentMaterialAssetUniqueID ELSE MaterialCache.ParentMaterialAssetUniqueID END,
                    MainTextureAssetUniqueID = CASE WHEN excluded.MainTextureAssetUniqueID <> '' THEN excluded.MainTextureAssetUniqueID ELSE MaterialCache.MainTextureAssetUniqueID END,
                    MainTextureSlotName = CASE WHEN excluded.MainTextureSlotName <> '' THEN excluded.MainTextureSlotName ELSE MaterialCache.MainTextureSlotName END,
                    BaseColorR = excluded.BaseColorR,
                    BaseColorG = excluded.BaseColorG,
                    BaseColorB = excluded.BaseColorB,
                    BaseColorA = excluded.BaseColorA,
                    ShaderName = CASE WHEN excluded.ShaderName <> '' THEN excluded.ShaderName ELSE MaterialCache.ShaderName END,
                    TextureSlotCount = MAX(MaterialCache.TextureSlotCount, excluded.TextureSlotCount),
                    ResolutionSource = excluded.ResolutionSource";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMaterialAssetId = cmd.Parameters.Add("@materialAssetId", SqliteType.Text);
            var pMaterialName = cmd.Parameters.Add("@materialName", SqliteType.Text);
            var pParentMaterialAssetId = cmd.Parameters.Add("@parentMaterialAssetId", SqliteType.Text);
            var pMainTextureAssetId = cmd.Parameters.Add("@mainTextureAssetId", SqliteType.Text);
            var pMainTextureSlotName = cmd.Parameters.Add("@mainTextureSlotName", SqliteType.Text);
            var pBaseColorR = cmd.Parameters.Add("@baseColorR", SqliteType.Real);
            var pBaseColorG = cmd.Parameters.Add("@baseColorG", SqliteType.Real);
            var pBaseColorB = cmd.Parameters.Add("@baseColorB", SqliteType.Real);
            var pBaseColorA = cmd.Parameters.Add("@baseColorA", SqliteType.Real);
            var pShaderName = cmd.Parameters.Add("@shaderName", SqliteType.Text);
            var pTextureSlotCount = cmd.Parameters.Add("@textureSlotCount", SqliteType.Integer);
            var pResolutionSource = cmd.Parameters.Add("@resolutionSource", SqliteType.Text);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(entries.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var entry = entries[i];
                if (string.IsNullOrEmpty(entry.MaterialAssetId))
                {
                    continue;
                }

                pMaterialAssetId.Value = entry.MaterialAssetId;
                pMaterialName.Value = entry.MaterialName;
                pParentMaterialAssetId.Value = entry.ParentMaterialAssetId;
                pMainTextureAssetId.Value = entry.MainTextureAssetId;
                pMainTextureSlotName.Value = entry.MainTextureSlotName;
                pBaseColorR.Value = entry.BaseColorR;
                pBaseColorG.Value = entry.BaseColorG;
                pBaseColorB.Value = entry.BaseColorB;
                pBaseColorA.Value = entry.BaseColorA;
                pShaderName.Value = entry.ShaderName;
                pTextureSlotCount.Value = BoxSmallInt(entry.TextureSlotCount);
                pResolutionSource.Value = entry.ResolutionSource;
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving material cache: {i + 1:N0}/{entries.Count:N0}");
            }
        }

        private static void InsertCompositeAssets(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticCompositeAssetRelation> composites,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (composites.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO CompositeAssets (
                    ProjectId, CompositeAssetUniqueID, CompositeKind, DisplayName,
                    RootGameObjectAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID, ControllerAssetUniqueID,
                    SourceFileName, MeshPartCount, DistinctMeshCount, DistinctMaterialCount, Confidence, ResolutionSource)
                VALUES (
                    @projectId, @compositeId, @compositeKind, @displayName,
                    @rootGameObjectId, @animatorId, @avatarId, @controllerId,
                    @sourceFileName, @meshPartCount, @distinctMeshCount, @distinctMaterialCount, @confidence, @resolutionSource)
                ON CONFLICT(ProjectId, CompositeAssetUniqueID)
                DO UPDATE SET
                    CompositeKind = excluded.CompositeKind,
                    DisplayName = excluded.DisplayName,
                    RootGameObjectAssetUniqueID = excluded.RootGameObjectAssetUniqueID,
                    AnimatorAssetUniqueID = excluded.AnimatorAssetUniqueID,
                    AvatarAssetUniqueID = excluded.AvatarAssetUniqueID,
                    ControllerAssetUniqueID = excluded.ControllerAssetUniqueID,
                    SourceFileName = excluded.SourceFileName,
                    MeshPartCount = excluded.MeshPartCount,
                    DistinctMeshCount = excluded.DistinctMeshCount,
                    DistinctMaterialCount = excluded.DistinctMaterialCount,
                    Confidence = excluded.Confidence,
                    ResolutionSource = excluded.ResolutionSource";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pCompositeId = cmd.Parameters.Add("@compositeId", SqliteType.Text);
            var pCompositeKind = cmd.Parameters.Add("@compositeKind", SqliteType.Text);
            var pDisplayName = cmd.Parameters.Add("@displayName", SqliteType.Text);
            var pRootGameObjectId = cmd.Parameters.Add("@rootGameObjectId", SqliteType.Text);
            var pAnimatorId = cmd.Parameters.Add("@animatorId", SqliteType.Text);
            var pAvatarId = cmd.Parameters.Add("@avatarId", SqliteType.Text);
            var pControllerId = cmd.Parameters.Add("@controllerId", SqliteType.Text);
            var pSourceFileName = cmd.Parameters.Add("@sourceFileName", SqliteType.Text);
            var pMeshPartCount = cmd.Parameters.Add("@meshPartCount", SqliteType.Integer);
            var pDistinctMeshCount = cmd.Parameters.Add("@distinctMeshCount", SqliteType.Integer);
            var pDistinctMaterialCount = cmd.Parameters.Add("@distinctMaterialCount", SqliteType.Integer);
            var pConfidence = cmd.Parameters.Add("@confidence", SqliteType.Integer);
            var pResolutionSource = cmd.Parameters.Add("@resolutionSource", SqliteType.Text);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(composites.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var comp = composites[i];
                if (string.IsNullOrEmpty(comp.CompositeAssetId))
                {
                    continue;
                }

                pCompositeId.Value = comp.CompositeAssetId;
                pCompositeKind.Value = comp.CompositeKind;
                pDisplayName.Value = comp.DisplayName;
                pRootGameObjectId.Value = comp.RootGameObjectAssetId;
                pAnimatorId.Value = comp.AnimatorAssetId;
                pAvatarId.Value = comp.AvatarAssetId;
                pControllerId.Value = comp.ControllerAssetId;
                pSourceFileName.Value = comp.SourceFileName;
                pMeshPartCount.Value = BoxSmallInt(comp.MeshPartCount);
                pDistinctMeshCount.Value = BoxSmallInt(comp.DistinctMeshCount);
                pDistinctMaterialCount.Value = BoxSmallInt(comp.DistinctMaterialCount);
                pConfidence.Value = BoxSmallInt(comp.Confidence);
                pResolutionSource.Value = comp.ResolutionSource;
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving composite assets: {i + 1:N0}/{composites.Count:N0}");
            }
        }

        private static void InsertCompositeAssetParts(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticCompositeAssetPartRelation> parts,
            int startIndex,
            int count,
            Action<string>? advanceProgress = null)
        {
            if (parts.Count == 0 || count <= 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO CompositeAssetParts (
                    ProjectId, CompositeAssetUniqueID, PartIndex, MeshAssetUniqueID,
                    RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID, GameObjectName,
                    TransformMatrix, PrimaryMaterialAssetUniqueID, Confidence)
                VALUES (
                    @projectId, @compositeId, @partIndex, @meshAssetId,
                    @rendererAssetId, @rendererType, @gameObjectAssetId, @gameObjectName,
                    @transformMatrix, @primaryMaterialAssetId, @confidence)
                ON CONFLICT(ProjectId, CompositeAssetUniqueID, PartIndex)
                DO UPDATE SET
                    MeshAssetUniqueID = excluded.MeshAssetUniqueID,
                    RendererAssetUniqueID = excluded.RendererAssetUniqueID,
                    RendererType = excluded.RendererType,
                    GameObjectAssetUniqueID = excluded.GameObjectAssetUniqueID,
                    GameObjectName = excluded.GameObjectName,
                    TransformMatrix = excluded.TransformMatrix,
                    PrimaryMaterialAssetUniqueID = excluded.PrimaryMaterialAssetUniqueID,
                    Confidence = excluded.Confidence";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pCompositeId = cmd.Parameters.Add("@compositeId", SqliteType.Text);
            var pPartIndex = cmd.Parameters.Add("@partIndex", SqliteType.Integer);
            var pMeshAssetId = cmd.Parameters.Add("@meshAssetId", SqliteType.Text);
            var pRendererAssetId = cmd.Parameters.Add("@rendererAssetId", SqliteType.Text);
            var pRendererType = cmd.Parameters.Add("@rendererType", SqliteType.Text);
            var pGameObjectAssetId = cmd.Parameters.Add("@gameObjectAssetId", SqliteType.Text);
            var pGameObjectName = cmd.Parameters.Add("@gameObjectName", SqliteType.Text);
            var pTransformMatrix = cmd.Parameters.Add("@transformMatrix", SqliteType.Blob);
            var pPrimaryMaterialAssetId = cmd.Parameters.Add("@primaryMaterialAssetId", SqliteType.Text);
            var pConfidence = cmd.Parameters.Add("@confidence", SqliteType.Integer);
            cmd.Prepare();

            pProjectId.Value = projectId;
            var endIndex = Math.Min(parts.Count, startIndex + count);
            for (var i = startIndex; i < endIndex; i++)
            {
                var part = parts[i];
                if (string.IsNullOrEmpty(part.CompositeAssetId) || string.IsNullOrEmpty(part.MeshAssetId))
                {
                    continue;
                }

                pCompositeId.Value = part.CompositeAssetId;
                pPartIndex.Value = BoxSmallInt(part.PartIndex);
                pMeshAssetId.Value = part.MeshAssetId;
                pRendererAssetId.Value = part.RendererAssetId;
                pRendererType.Value = part.RendererType;
                pGameObjectAssetId.Value = part.GameObjectAssetId;
                pGameObjectName.Value = part.GameObjectName;
                pTransformMatrix.Value = (object?)SerializeTransformMatrix(part.LocalToWorldMatrix) ?? DBNull.Value;
                pPrimaryMaterialAssetId.Value = part.PrimaryMaterialAssetId;
                pConfidence.Value = BoxSmallInt(part.Confidence);
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke($"Saving composite asset parts: {i + 1:N0}/{parts.Count:N0}");
            }
        }

        private static sqlite3 GetRawHandle(SqliteConnection conn)
        {
            return conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
        }

        private static sqlite3_stmt PrepareRawStatement(sqlite3 db, string sql)
        {
            int rc = raw.sqlite3_prepare_v2(db, sql, out sqlite3_stmt stmt);
            if (rc != raw.SQLITE_OK || stmt == null)
            {
                stmt?.Dispose();
                ThrowSqliteRawError(db, rc);
                throw new InvalidOperationException("SQLite statement preparation failed.");
            }

            return stmt;
        }

        private static void BindInt64Raw(sqlite3 db, sqlite3_stmt stmt, int index, long value)
        {
            int rc = raw.sqlite3_bind_int64(stmt, index, value);
            if (rc != raw.SQLITE_OK)
            {
                ThrowSqliteRawError(db, rc);
            }
        }

        private static void BindIntRaw(sqlite3 db, sqlite3_stmt stmt, int index, int value)
        {
            int rc = raw.sqlite3_bind_int(stmt, index, value);
            if (rc != raw.SQLITE_OK)
            {
                ThrowSqliteRawError(db, rc);
            }
        }

        private static void BindDoubleRaw(sqlite3 db, sqlite3_stmt stmt, int index, double value)
        {
            int rc = raw.sqlite3_bind_double(stmt, index, value);
            if (rc != raw.SQLITE_OK)
            {
                ThrowSqliteRawError(db, rc);
            }
        }

        private static void BindTextIfChanged(sqlite3 db, sqlite3_stmt stmt, int index, string? value, ref string? lastBound)
        {
            var normalized = value ?? string.Empty;
            if (ReferenceEquals(normalized, lastBound))
            {
                return;
            }

            int rc = raw.sqlite3_bind_text(stmt, index, normalized);
            if (rc != raw.SQLITE_OK)
            {
                ThrowSqliteRawError(db, rc);
            }

            lastBound = normalized;
        }

        private static void BindTransformMatrixBlob(sqlite3 db, sqlite3_stmt stmt, int index, float[]? matrix)
        {
            int rc = matrix != null && matrix.Length == 16
                ? raw.sqlite3_bind_blob(stmt, index, MemoryMarshal.AsBytes(matrix.AsSpan()))
                : raw.sqlite3_bind_null(stmt, index);
            if (rc != raw.SQLITE_OK)
            {
                ThrowSqliteRawError(db, rc);
            }
        }

        private static void StepAndResetRaw(sqlite3 db, sqlite3_stmt stmt)
        {
            int rc = raw.sqlite3_step(stmt);
            if (rc != raw.SQLITE_DONE)
            {
                ThrowSqliteRawError(db, rc);
            }

            rc = raw.sqlite3_reset(stmt);
            if (rc != raw.SQLITE_OK)
            {
                ThrowSqliteRawError(db, rc);
            }
        }

        private static void ThrowSqliteRawError(sqlite3 db, int rc)
        {
            var message = raw.sqlite3_errmsg(db).utf8_to_string();
            throw new SqliteException(string.IsNullOrEmpty(message) ? $"SQLite Error {rc}." : message, rc);
        }

        private static void InsertStagedSourceFiles(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyCollection<SemanticSourceFileEntry> sourceFiles)
        {
            if (sourceFiles.Count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_SourceFiles (ProjectId, SerializedFileName, OriginalPath, UnityVersion, ObjectCount) VALUES (?1, ?2, ?3, ?4, ?5);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastFile = null;
            string? lastPath = null;
            string? lastVersion = null;

            foreach (var sourceFile in sourceFiles)
            {
                BindTextIfChanged(db, stmt, 2, sourceFile.SerializedFileName, ref lastFile);
                BindTextIfChanged(db, stmt, 3, sourceFile.OriginalPath, ref lastPath);
                BindTextIfChanged(db, stmt, 4, sourceFile.UnityVersion, ref lastVersion);
                BindIntRaw(db, stmt, 5, sourceFile.ObjectCount);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedAssetEdges(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticAssetEdgeRelation> edges)
        {
            int count = edges.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_AssetEdges (ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetAssetUniqueID, SourceFileId, SourcePathID, TargetFileId, TargetPathID, IsResolved) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastSrc = null;
            string? lastKind = null;
            string? lastSlot = null;
            string? lastTgt = null;

            for (int i = 0; i < count; i++)
            {
                var edge = edges[i];
                BindTextIfChanged(db, stmt, 2, edge.SourceAssetId, ref lastSrc);
                BindTextIfChanged(db, stmt, 3, edge.EdgeKind, ref lastKind);
                BindTextIfChanged(db, stmt, 4, edge.SlotName, ref lastSlot);
                BindIntRaw(db, stmt, 5, edge.SlotIndex);
                BindTextIfChanged(db, stmt, 6, edge.TargetAssetId, ref lastTgt);
                BindInt64Raw(db, stmt, 7, edge.SourceFileId);
                BindInt64Raw(db, stmt, 8, edge.SourcePathId);
                BindInt64Raw(db, stmt, 9, edge.TargetFileId);
                BindInt64Raw(db, stmt, 10, edge.TargetPathId);
                BindIntRaw(db, stmt, 11, edge.IsResolved ? 1 : 0);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedModelGroups(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticModelGroupRelation> groups)
        {
            int count = groups.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                @"INSERT INTO Stage_ModelGroups (
                    ProjectId, GroupAssetUniqueID, GroupKind, GroupName,
                    RootGameObjectAssetUniqueID, RootGameObjectName,
                    AnimatorAssetUniqueID, AvatarAssetUniqueID, ControllerAssetUniqueID,
                    SourceFileName, Confidence, ConfidenceReason)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastGroupId = null;
            string? lastGroupKind = null;
            string? lastGroupName = null;
            string? lastRootId = null;
            string? lastRootName = null;
            string? lastAnimatorId = null;
            string? lastAvatarId = null;
            string? lastControllerId = null;
            string? lastSourceFile = null;
            string? lastReason = null;

            for (int i = 0; i < count; i++)
            {
                var group = groups[i];
                BindTextIfChanged(db, stmt, 2, group.GroupId, ref lastGroupId);
                BindTextIfChanged(db, stmt, 3, group.GroupKind, ref lastGroupKind);
                BindTextIfChanged(db, stmt, 4, group.GroupName, ref lastGroupName);
                BindTextIfChanged(db, stmt, 5, group.RootGameObjectAssetId, ref lastRootId);
                BindTextIfChanged(db, stmt, 6, group.RootGameObjectName, ref lastRootName);
                BindTextIfChanged(db, stmt, 7, group.AnimatorAssetId, ref lastAnimatorId);
                BindTextIfChanged(db, stmt, 8, group.AvatarAssetId, ref lastAvatarId);
                BindTextIfChanged(db, stmt, 9, group.ControllerAssetId, ref lastControllerId);
                BindTextIfChanged(db, stmt, 10, group.SourceFileName, ref lastSourceFile);
                BindIntRaw(db, stmt, 11, group.Confidence);
                BindTextIfChanged(db, stmt, 12, group.ConfidenceReason, ref lastReason);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedModelGroupMeshes(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticModelGroupMeshRelation> meshes)
        {
            int count = meshes.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                @"INSERT INTO Stage_ModelGroupMeshes (
                    ProjectId, GroupAssetUniqueID, MeshAssetUniqueID, RendererAssetUniqueID,
                    RendererType, GameObjectAssetUniqueID, GameObjectName,
                    SlotIndex, TransformMatrix, Confidence, ConfidenceReason)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastGroupId = null;
            string? lastMeshId = null;
            string? lastRendererId = null;
            string? lastRendererType = null;
            string? lastGoId = null;
            string? lastGoName = null;
            string? lastReason = null;

            for (int i = 0; i < count; i++)
            {
                var mesh = meshes[i];
                BindTextIfChanged(db, stmt, 2, mesh.GroupId, ref lastGroupId);
                BindTextIfChanged(db, stmt, 3, mesh.MeshAssetId, ref lastMeshId);
                BindTextIfChanged(db, stmt, 4, mesh.RendererAssetId, ref lastRendererId);
                BindTextIfChanged(db, stmt, 5, mesh.RendererType, ref lastRendererType);
                BindTextIfChanged(db, stmt, 6, mesh.GameObjectAssetId, ref lastGoId);
                BindTextIfChanged(db, stmt, 7, mesh.GameObjectName, ref lastGoName);
                BindIntRaw(db, stmt, 8, mesh.SlotIndex);
                BindTransformMatrixBlob(db, stmt, 9, mesh.LocalToWorldMatrix);
                BindIntRaw(db, stmt, 10, mesh.Confidence);
                BindTextIfChanged(db, stmt, 11, mesh.ConfidenceReason, ref lastReason);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedMeshRenderers(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMeshRendererRelation> renderers)
        {
            int count = renderers.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_MeshRenderers (ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID, GameObjectName, Description) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastMesh = null;
            string? lastRenderer = null;
            string? lastType = null;
            string? lastGoId = null;
            string? lastGoName = null;
            string? lastDesc = null;

            for (int i = 0; i < count; i++)
            {
                var renderer = renderers[i];
                BindTextIfChanged(db, stmt, 2, renderer.MeshAssetId, ref lastMesh);
                BindTextIfChanged(db, stmt, 3, renderer.RendererAssetId, ref lastRenderer);
                BindTextIfChanged(db, stmt, 4, renderer.RendererType, ref lastType);
                BindTextIfChanged(db, stmt, 5, renderer.GameObjectAssetId, ref lastGoId);
                BindTextIfChanged(db, stmt, 6, renderer.GameObjectName, ref lastGoName);
                BindTextIfChanged(db, stmt, 7, renderer.Description, ref lastDesc);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedMeshMaterials(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMeshMaterialRelation> materials)
        {
            int count = materials.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_MeshMaterials (ProjectId, MeshAssetUniqueID, MaterialAssetUniqueID, RendererAssetUniqueID, RendererType, SubMeshIndex, MaterialSlotIndex, MaterialScore) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastMesh = null;
            string? lastMat = null;
            string? lastRenderer = null;
            string? lastType = null;

            for (int i = 0; i < count; i++)
            {
                var material = materials[i];
                BindTextIfChanged(db, stmt, 2, material.MeshAssetId, ref lastMesh);
                BindTextIfChanged(db, stmt, 3, material.MaterialAssetId, ref lastMat);
                BindTextIfChanged(db, stmt, 4, material.RendererAssetId, ref lastRenderer);
                BindTextIfChanged(db, stmt, 5, material.RendererType, ref lastType);
                BindIntRaw(db, stmt, 6, material.SubMeshIndex);
                BindIntRaw(db, stmt, 7, material.MaterialSlotIndex);
                BindIntRaw(db, stmt, 8, material.MaterialScore);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedMaterialTextures(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMaterialTextureRelation> textures)
        {
            int count = textures.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_MaterialTextures (ProjectId, MaterialAssetUniqueID, PreviewMaterialAssetUniqueID, SlotName, SlotIndex, TextureAssetUniqueID, TextureFileId, TexturePathID, IsResolved, IsMainTexture, ScaleX, ScaleY, OffsetX, OffsetY, ResolutionSource) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastMat = null;
            string? lastPreviewMat = null;
            string? lastSlot = null;
            string? lastTex = null;
            string? lastSource = null;

            for (int i = 0; i < count; i++)
            {
                var tx = textures[i];
                BindTextIfChanged(db, stmt, 2, tx.MaterialAssetId, ref lastMat);
                BindTextIfChanged(db, stmt, 3, tx.PreviewMaterialAssetId, ref lastPreviewMat);
                BindTextIfChanged(db, stmt, 4, tx.SlotName, ref lastSlot);
                BindIntRaw(db, stmt, 5, tx.SlotIndex);
                BindTextIfChanged(db, stmt, 6, tx.TextureAssetId, ref lastTex);
                BindInt64Raw(db, stmt, 7, tx.TextureFileId);
                BindInt64Raw(db, stmt, 8, tx.TexturePathId);
                BindIntRaw(db, stmt, 9, tx.IsResolved ? 1 : 0);
                BindIntRaw(db, stmt, 10, tx.IsMainTexture ? 1 : 0);
                BindDoubleRaw(db, stmt, 11, tx.ScaleX);
                BindDoubleRaw(db, stmt, 12, tx.ScaleY);
                BindDoubleRaw(db, stmt, 13, tx.OffsetX);
                BindDoubleRaw(db, stmt, 14, tx.OffsetY);
                BindTextIfChanged(db, stmt, 15, tx.ResolutionSource, ref lastSource);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedMaterialCaches(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticMaterialCacheEntry> entries)
        {
            int count = entries.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                @"INSERT INTO Stage_MaterialCache (
                    ProjectId, MaterialAssetUniqueID, MaterialName, ParentMaterialAssetUniqueID,
                    MainTextureAssetUniqueID, MainTextureSlotName,
                    BaseColorR, BaseColorG, BaseColorB, BaseColorA,
                    ShaderName, TextureSlotCount, ResolutionSource)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastMatId = null;
            string? lastMatName = null;
            string? lastParentId = null;
            string? lastMainTexId = null;
            string? lastMainSlot = null;
            string? lastShader = null;
            string? lastSource = null;

            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                if (string.IsNullOrEmpty(entry.MaterialAssetId))
                {
                    continue;
                }

                BindTextIfChanged(db, stmt, 2, entry.MaterialAssetId, ref lastMatId);
                BindTextIfChanged(db, stmt, 3, entry.MaterialName, ref lastMatName);
                BindTextIfChanged(db, stmt, 4, entry.ParentMaterialAssetId, ref lastParentId);
                BindTextIfChanged(db, stmt, 5, entry.MainTextureAssetId, ref lastMainTexId);
                BindTextIfChanged(db, stmt, 6, entry.MainTextureSlotName, ref lastMainSlot);
                BindDoubleRaw(db, stmt, 7, entry.BaseColorR);
                BindDoubleRaw(db, stmt, 8, entry.BaseColorG);
                BindDoubleRaw(db, stmt, 9, entry.BaseColorB);
                BindDoubleRaw(db, stmt, 10, entry.BaseColorA);
                BindTextIfChanged(db, stmt, 11, entry.ShaderName, ref lastShader);
                BindIntRaw(db, stmt, 12, entry.TextureSlotCount);
                BindTextIfChanged(db, stmt, 13, entry.ResolutionSource, ref lastSource);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedCompositeAssets(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticCompositeAssetRelation> composites)
        {
            int count = composites.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                @"INSERT INTO Stage_CompositeAssets (
                    ProjectId, CompositeAssetUniqueID, CompositeKind, DisplayName,
                    RootGameObjectAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID, ControllerAssetUniqueID,
                    SourceFileName, MeshPartCount, DistinctMeshCount, DistinctMaterialCount, Confidence, ResolutionSource)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastCompId = null;
            string? lastKind = null;
            string? lastName = null;
            string? lastRootId = null;
            string? lastAnimId = null;
            string? lastAvatarId = null;
            string? lastCtrlId = null;
            string? lastSourceFile = null;
            string? lastResSource = null;

            for (int i = 0; i < count; i++)
            {
                var comp = composites[i];
                if (string.IsNullOrEmpty(comp.CompositeAssetId))
                {
                    continue;
                }

                BindTextIfChanged(db, stmt, 2, comp.CompositeAssetId, ref lastCompId);
                BindTextIfChanged(db, stmt, 3, comp.CompositeKind, ref lastKind);
                BindTextIfChanged(db, stmt, 4, comp.DisplayName, ref lastName);
                BindTextIfChanged(db, stmt, 5, comp.RootGameObjectAssetId, ref lastRootId);
                BindTextIfChanged(db, stmt, 6, comp.AnimatorAssetId, ref lastAnimId);
                BindTextIfChanged(db, stmt, 7, comp.AvatarAssetId, ref lastAvatarId);
                BindTextIfChanged(db, stmt, 8, comp.ControllerAssetId, ref lastCtrlId);
                BindTextIfChanged(db, stmt, 9, comp.SourceFileName, ref lastSourceFile);
                BindIntRaw(db, stmt, 10, comp.MeshPartCount);
                BindIntRaw(db, stmt, 11, comp.DistinctMeshCount);
                BindIntRaw(db, stmt, 12, comp.DistinctMaterialCount);
                BindIntRaw(db, stmt, 13, comp.Confidence);
                BindTextIfChanged(db, stmt, 14, comp.ResolutionSource, ref lastResSource);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedCompositeAssetParts(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticCompositeAssetPartRelation> parts)
        {
            int count = parts.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                @"INSERT INTO Stage_CompositeAssetParts (
                    ProjectId, CompositeAssetUniqueID, PartIndex, MeshAssetUniqueID,
                    RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID, GameObjectName,
                    TransformMatrix, PrimaryMaterialAssetUniqueID, Confidence)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastCompId = null;
            string? lastMeshId = null;
            string? lastRendererId = null;
            string? lastRendererType = null;
            string? lastGoId = null;
            string? lastGoName = null;
            string? lastPrimaryMat = null;

            for (int i = 0; i < count; i++)
            {
                var part = parts[i];
                if (string.IsNullOrEmpty(part.CompositeAssetId) || string.IsNullOrEmpty(part.MeshAssetId))
                {
                    continue;
                }

                BindTextIfChanged(db, stmt, 2, part.CompositeAssetId, ref lastCompId);
                BindIntRaw(db, stmt, 3, part.PartIndex);
                BindTextIfChanged(db, stmt, 4, part.MeshAssetId, ref lastMeshId);
                BindTextIfChanged(db, stmt, 5, part.RendererAssetId, ref lastRendererId);
                BindTextIfChanged(db, stmt, 6, part.RendererType, ref lastRendererType);
                BindTextIfChanged(db, stmt, 7, part.GameObjectAssetId, ref lastGoId);
                BindTextIfChanged(db, stmt, 8, part.GameObjectName, ref lastGoName);
                BindTransformMatrixBlob(db, stmt, 9, part.LocalToWorldMatrix);
                BindTextIfChanged(db, stmt, 10, part.PrimaryMaterialAssetId, ref lastPrimaryMat);
                BindIntRaw(db, stmt, 11, part.Confidence);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void PromoteStagedSemanticRelationsToLive(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            Action<string>? advanceProgress = null)
        {
            var promotionSteps = new (string StageMessage, string Sql)[]
            {
                (
                    "Promoting staged semantic source files",
                    @"
                    INSERT INTO SourceFiles (ProjectId, SerializedFileName, OriginalPath, UnityVersion, ObjectCount)
                    SELECT @projectId, s.SerializedFileName, s.OriginalPath, s.UnityVersion, s.ObjectCount
                    FROM Stage_SourceFiles s
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, SerializedFileName, OriginalPath)
                    DO UPDATE SET
                        UnityVersion = excluded.UnityVersion,
                        ObjectCount = excluded.ObjectCount,
                        LastSeen = CURRENT_TIMESTAMP;"
                ),
                (
                    "Promoting staged asset edges",
                    @"
                    INSERT INTO AssetEdges (
                        ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetAssetUniqueID,
                        SourceFileId, SourcePathID, TargetFileId, TargetPathID, IsResolved)
                    SELECT
                        @projectId,
                        s.SourceAssetUniqueID,
                        s.EdgeKind,
                        s.SlotName,
                        s.SlotIndex,
                        s.TargetAssetUniqueID,
                        COALESCE(srcAsset.SourceFileId, 0),
                        s.SourcePathID,
                        COALESCE(tgtAsset.SourceFileId, 0),
                        s.TargetPathID,
                        CASE WHEN tgtAsset.SourceFileId IS NULL THEN 0 ELSE s.IsResolved END
                    FROM Stage_AssetEdges s
                    LEFT JOIN Assets srcAsset
                      ON srcAsset.ProjectId = @projectId
                     AND s.SourceAssetUniqueID <> ''
                     AND srcAsset.UniqueID = s.SourceAssetUniqueID
                    LEFT JOIN Assets tgtAsset
                      ON tgtAsset.ProjectId = @projectId
                     AND s.TargetAssetUniqueID <> ''
                     AND tgtAsset.UniqueID = s.TargetAssetUniqueID
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetFileId, TargetPathID)
                    DO UPDATE SET
                        TargetAssetUniqueID = excluded.TargetAssetUniqueID,
                        IsResolved = excluded.IsResolved;"
                ),
                (
                    "Promoting staged model groups",
                    @"
                    INSERT INTO ModelGroups (
                        ProjectId, GroupAssetUniqueID, GroupKind, GroupName,
                        RootGameObjectAssetUniqueID, RootGameObjectName,
                        AnimatorAssetUniqueID, AvatarAssetUniqueID, ControllerAssetUniqueID,
                        SourceFileName, Confidence, ConfidenceReason)
                    SELECT
                        @projectId, s.GroupAssetUniqueID, s.GroupKind, s.GroupName,
                        s.RootGameObjectAssetUniqueID, s.RootGameObjectName,
                        s.AnimatorAssetUniqueID, s.AvatarAssetUniqueID, s.ControllerAssetUniqueID,
                        s.SourceFileName, s.Confidence, s.ConfidenceReason
                    FROM Stage_ModelGroups s
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, GroupAssetUniqueID)
                    DO UPDATE SET
                        GroupKind = excluded.GroupKind,
                        GroupName = excluded.GroupName,
                        RootGameObjectAssetUniqueID = excluded.RootGameObjectAssetUniqueID,
                        RootGameObjectName = excluded.RootGameObjectName,
                        AnimatorAssetUniqueID = excluded.AnimatorAssetUniqueID,
                        AvatarAssetUniqueID = excluded.AvatarAssetUniqueID,
                        ControllerAssetUniqueID = excluded.ControllerAssetUniqueID,
                        SourceFileName = excluded.SourceFileName,
                        Confidence = excluded.Confidence,
                        ConfidenceReason = excluded.ConfidenceReason;"
                ),
                (
                    "Promoting staged model group meshes",
                    @"
                    INSERT INTO ModelGroupMeshes (
                        ProjectId, GroupAssetUniqueID, MeshAssetUniqueID, RendererAssetUniqueID,
                        RendererType, GameObjectAssetUniqueID, GameObjectName,
                        SlotIndex, TransformMatrix, Confidence, ConfidenceReason)
                    SELECT
                        @projectId, s.GroupAssetUniqueID, s.MeshAssetUniqueID, s.RendererAssetUniqueID,
                        s.RendererType, s.GameObjectAssetUniqueID, s.GameObjectName,
                        s.SlotIndex, s.TransformMatrix, s.Confidence, s.ConfidenceReason
                    FROM Stage_ModelGroupMeshes s
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, GroupAssetUniqueID, MeshAssetUniqueID, RendererAssetUniqueID)
                    DO UPDATE SET
                        RendererType = excluded.RendererType,
                        GameObjectAssetUniqueID = excluded.GameObjectAssetUniqueID,
                        GameObjectName = excluded.GameObjectName,
                        SlotIndex = excluded.SlotIndex,
                        TransformMatrix = excluded.TransformMatrix,
                        Confidence = excluded.Confidence,
                        ConfidenceReason = excluded.ConfidenceReason;"
                ),
                (
                    "Promoting staged mesh renderers",
                    @"
                    INSERT INTO MeshRenderers (
                        ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID, GameObjectName, Description)
                    SELECT
                        @projectId, s.MeshAssetUniqueID, s.RendererAssetUniqueID, s.RendererType, s.GameObjectAssetUniqueID, s.GameObjectName, s.Description
                    FROM Stage_MeshRenderers s
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, RendererType)
                    DO UPDATE SET
                        GameObjectAssetUniqueID = excluded.GameObjectAssetUniqueID,
                        GameObjectName = excluded.GameObjectName,
                        Description = excluded.Description;"
                ),
                (
                    "Promoting staged mesh materials",
                    @"
                    INSERT INTO MeshMaterials (
                        ProjectId, MeshAssetUniqueID, MaterialAssetUniqueID, RendererAssetUniqueID, RendererType, SubMeshIndex, MaterialSlotIndex, MaterialScore)
                    SELECT
                        @projectId, s.MeshAssetUniqueID, s.MaterialAssetUniqueID, s.RendererAssetUniqueID, s.RendererType, s.SubMeshIndex, s.MaterialSlotIndex, s.MaterialScore
                    FROM Stage_MeshMaterials s
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, SubMeshIndex, MaterialSlotIndex, MaterialAssetUniqueID)
                    DO UPDATE SET
                        RendererType = excluded.RendererType,
                        MaterialScore = excluded.MaterialScore;"
                ),
                (
                    "Promoting staged material textures",
                    @"
                    INSERT INTO MaterialTextures (
                        ProjectId, MaterialAssetUniqueID, PreviewMaterialAssetUniqueID, SlotName, SlotIndex, TextureAssetUniqueID, TextureFileId, TexturePathID, IsResolved, IsMainTexture,
                        ScaleX, ScaleY, OffsetX, OffsetY, ResolutionSource)
                    SELECT
                        @projectId, s.MaterialAssetUniqueID, s.PreviewMaterialAssetUniqueID, s.SlotName, s.SlotIndex, s.TextureAssetUniqueID, s.TextureFileId, s.TexturePathID, s.IsResolved, s.IsMainTexture,
                        s.ScaleX, s.ScaleY, s.OffsetX, s.OffsetY, s.ResolutionSource
                    FROM Stage_MaterialTextures s
                    WHERE true
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, MaterialAssetUniqueID, SlotName, SlotIndex, TextureFileId, TexturePathID, TextureAssetUniqueID)
                    DO UPDATE SET
                        PreviewMaterialAssetUniqueID = excluded.PreviewMaterialAssetUniqueID,
                        IsResolved = excluded.IsResolved,
                        IsMainTexture = excluded.IsMainTexture,
                        ScaleX = excluded.ScaleX,
                        ScaleY = excluded.ScaleY,
                        OffsetX = excluded.OffsetX,
                        OffsetY = excluded.OffsetY,
                        ResolutionSource = excluded.ResolutionSource;"
                ),
                (
                    "Promoting staged material cache",
                    @"
                    INSERT INTO MaterialCache (
                        ProjectId, MaterialAssetUniqueID, MaterialName, ParentMaterialAssetUniqueID,
                        MainTextureAssetUniqueID, MainTextureSlotName,
                        BaseColorR, BaseColorG, BaseColorB, BaseColorA,
                        ShaderName, TextureSlotCount, ResolutionSource)
                    SELECT
                        @projectId, s.MaterialAssetUniqueID, s.MaterialName, s.ParentMaterialAssetUniqueID,
                        s.MainTextureAssetUniqueID, s.MainTextureSlotName,
                        s.BaseColorR, s.BaseColorG, s.BaseColorB, s.BaseColorA,
                        s.ShaderName, s.TextureSlotCount, s.ResolutionSource
                    FROM Stage_MaterialCache s
                    WHERE s.MaterialAssetUniqueID <> ''
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, MaterialAssetUniqueID)
                    DO UPDATE SET
                        MaterialName = CASE WHEN excluded.MaterialName <> '' THEN excluded.MaterialName ELSE MaterialCache.MaterialName END,
                        ParentMaterialAssetUniqueID = CASE WHEN excluded.ParentMaterialAssetUniqueID <> '' THEN excluded.ParentMaterialAssetUniqueID ELSE MaterialCache.ParentMaterialAssetUniqueID END,
                        MainTextureAssetUniqueID = CASE WHEN excluded.MainTextureAssetUniqueID <> '' THEN excluded.MainTextureAssetUniqueID ELSE MaterialCache.MainTextureAssetUniqueID END,
                        MainTextureSlotName = CASE WHEN excluded.MainTextureSlotName <> '' THEN excluded.MainTextureSlotName ELSE MaterialCache.MainTextureSlotName END,
                        BaseColorR = excluded.BaseColorR,
                        BaseColorG = excluded.BaseColorG,
                        BaseColorB = excluded.BaseColorB,
                        BaseColorA = excluded.BaseColorA,
                        ShaderName = CASE WHEN excluded.ShaderName <> '' THEN excluded.ShaderName ELSE MaterialCache.ShaderName END,
                        TextureSlotCount = MAX(MaterialCache.TextureSlotCount, excluded.TextureSlotCount),
                        ResolutionSource = excluded.ResolutionSource;"
                ),
                (
                    "Promoting staged composite assets",
                    @"
                    INSERT INTO CompositeAssets (
                        ProjectId, CompositeAssetUniqueID, CompositeKind, DisplayName,
                        RootGameObjectAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID, ControllerAssetUniqueID,
                        SourceFileName, MeshPartCount, DistinctMeshCount, DistinctMaterialCount, Confidence, ResolutionSource)
                    SELECT
                        @projectId, s.CompositeAssetUniqueID, s.CompositeKind, s.DisplayName,
                        s.RootGameObjectAssetUniqueID, s.AnimatorAssetUniqueID, s.AvatarAssetUniqueID, s.ControllerAssetUniqueID,
                        s.SourceFileName, s.MeshPartCount, s.DistinctMeshCount, s.DistinctMaterialCount, s.Confidence, s.ResolutionSource
                    FROM Stage_CompositeAssets s
                    WHERE s.CompositeAssetUniqueID <> ''
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, CompositeAssetUniqueID)
                    DO UPDATE SET
                        CompositeKind = excluded.CompositeKind,
                        DisplayName = excluded.DisplayName,
                        RootGameObjectAssetUniqueID = excluded.RootGameObjectAssetUniqueID,
                        AnimatorAssetUniqueID = excluded.AnimatorAssetUniqueID,
                        AvatarAssetUniqueID = excluded.AvatarAssetUniqueID,
                        ControllerAssetUniqueID = excluded.ControllerAssetUniqueID,
                        SourceFileName = excluded.SourceFileName,
                        MeshPartCount = excluded.MeshPartCount,
                        DistinctMeshCount = excluded.DistinctMeshCount,
                        DistinctMaterialCount = excluded.DistinctMaterialCount,
                        Confidence = excluded.Confidence,
                        ResolutionSource = excluded.ResolutionSource;"
                ),
                (
                    "Promoting staged composite asset parts",
                    @"
                    INSERT INTO CompositeAssetParts (
                        ProjectId, CompositeAssetUniqueID, PartIndex, MeshAssetUniqueID,
                        RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID, GameObjectName,
                        TransformMatrix, PrimaryMaterialAssetUniqueID, Confidence)
                    SELECT
                        @projectId, s.CompositeAssetUniqueID, s.PartIndex, s.MeshAssetUniqueID,
                        s.RendererAssetUniqueID, s.RendererType, s.GameObjectAssetUniqueID, s.GameObjectName,
                        s.TransformMatrix, s.PrimaryMaterialAssetUniqueID, s.Confidence
                    FROM Stage_CompositeAssetParts s
                    WHERE s.CompositeAssetUniqueID <> '' AND s.MeshAssetUniqueID <> ''
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, CompositeAssetUniqueID, PartIndex)
                    DO UPDATE SET
                        MeshAssetUniqueID = excluded.MeshAssetUniqueID,
                        RendererAssetUniqueID = excluded.RendererAssetUniqueID,
                        RendererType = excluded.RendererType,
                        GameObjectAssetUniqueID = excluded.GameObjectAssetUniqueID,
                        GameObjectName = excluded.GameObjectName,
                        TransformMatrix = excluded.TransformMatrix,
                        PrimaryMaterialAssetUniqueID = CASE WHEN excluded.PrimaryMaterialAssetUniqueID <> '' THEN excluded.PrimaryMaterialAssetUniqueID ELSE CompositeAssetParts.PrimaryMaterialAssetUniqueID END,
                        Confidence = excluded.Confidence;"
                )
            };

            foreach (var step in promotionSteps)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = step.Sql;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.ExecuteNonQuery();
                advanceProgress?.Invoke(step.StageMessage);
            }

            // CRITICAL: Recreate indexes required by PromoteStagedAnimationRelationsToLive and derived cache
            // materialization BEFORE running them (prevents 364M-row full-table scans on ModelGroups/AssetEdges!).
            CreateSemanticPreAnimationIndexes(conn, transaction);
            advanceProgress?.Invoke("Built pre-animation relation indexes");

            BackfillV15DerivedCachesForProject(conn, transaction, projectId);
            advanceProgress?.Invoke("Materialized resolved material and composite caches");

            PromoteStagedAnimationRelationsToLive(conn, transaction, projectId, advanceProgress);
        }

        private static void InsertStagedAnimationClipTargets(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticAnimationClipTargetRelation> targets)
        {
            int count = targets.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                @"INSERT INTO Stage_AnimationClipTargets (
                    ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                    MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastClip = null;
            string? lastAnimator = null;
            string? lastAvatar = null;
            string? lastMesh = null;
            string? lastGroup = null;
            string? lastKind = null;

            for (int i = 0; i < count; i++)
            {
                var target = targets[i];
                BindTextIfChanged(db, stmt, 2, target.ClipAssetId, ref lastClip);
                BindTextIfChanged(db, stmt, 3, target.AnimatorAssetId, ref lastAnimator);
                BindTextIfChanged(db, stmt, 4, target.AvatarAssetId, ref lastAvatar);
                BindTextIfChanged(db, stmt, 5, target.MeshAssetId, ref lastMesh);
                BindTextIfChanged(db, stmt, 6, target.ModelGroupId, ref lastGroup);
                BindTextIfChanged(db, stmt, 7, target.RelationKind, ref lastKind);
                BindIntRaw(db, stmt, 8, target.MatchScore);
                BindIntRaw(db, stmt, 9, target.MatchedBoneCount);
                BindIntRaw(db, stmt, 10, target.TotalClipBoneCount);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedRigBoneHashes(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticRigBoneHashEntry> rigHashes)
        {
            int count = rigHashes.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_RigBoneHashes (ProjectId, AvatarAssetUniqueID, AnimatorAssetUniqueID, MeshAssetUniqueID, ModelGroupId, BoneHash) VALUES (?1, ?2, ?3, ?4, ?5, ?6);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastAvatar = null;
            string? lastAnimator = null;
            string? lastMesh = null;
            string? lastGroup = null;

            for (int i = 0; i < count; i++)
            {
                var entry = rigHashes[i];
                if (entry.BoneHash == 0)
                {
                    continue;
                }

                BindTextIfChanged(db, stmt, 2, entry.AvatarAssetId, ref lastAvatar);
                BindTextIfChanged(db, stmt, 3, entry.AnimatorAssetId, ref lastAnimator);
                BindTextIfChanged(db, stmt, 4, entry.MeshAssetId, ref lastMesh);
                BindTextIfChanged(db, stmt, 5, entry.ModelGroupId, ref lastGroup);
                BindInt64Raw(db, stmt, 6, (long)entry.BoneHash);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void InsertStagedClipBoneHashes(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticClipBoneHashEntry> clipHashes)
        {
            int count = clipHashes.Count;
            if (count == 0)
            {
                return;
            }

            _ = transaction;
            var db = GetRawHandle(conn);
            using var stmt = PrepareRawStatement(
                db,
                "INSERT INTO Stage_ClipBoneHashes (ProjectId, ClipAssetUniqueID, BoneHash, TotalClipBoneCount) VALUES (?1, ?2, ?3, ?4);");

            BindInt64Raw(db, stmt, 1, projectId);
            string? lastClip = null;

            for (int i = 0; i < count; i++)
            {
                var entry = clipHashes[i];
                if (entry.BoneHash == 0 || string.IsNullOrEmpty(entry.ClipAssetId))
                {
                    continue;
                }

                BindTextIfChanged(db, stmt, 2, entry.ClipAssetId, ref lastClip);
                BindInt64Raw(db, stmt, 3, (long)entry.BoneHash);
                BindIntRaw(db, stmt, 4, entry.TotalClipBoneCount);
                StepAndResetRaw(db, stmt);
            }
        }

        private static void StageAndPromoteAnimationRelations(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            SemanticAssetRelations relations,
            Action<string>? advanceProgress = null)
        {
            using (var createCmd = conn.CreateCommand())
            {
                createCmd.Transaction = transaction;
                createCmd.CommandText = @"
                    DROP TABLE IF EXISTS Stage_AnimationClipTargets;
                    DROP TABLE IF EXISTS Stage_RigBoneHashes;
                    DROP TABLE IF EXISTS Stage_ClipBoneHashes;

                    CREATE TABLE Stage_AnimationClipTargets (
                        ProjectId INTEGER NOT NULL,
                        ClipAssetUniqueID TEXT NOT NULL,
                        AnimatorAssetUniqueID TEXT NOT NULL DEFAULT '',
                        AvatarAssetUniqueID TEXT NOT NULL DEFAULT '',
                        MeshAssetUniqueID TEXT NOT NULL DEFAULT '',
                        ModelGroupId TEXT NOT NULL DEFAULT '',
                        RelationKind TEXT NOT NULL DEFAULT '',
                        MatchScore INTEGER NOT NULL DEFAULT 0,
                        MatchedBoneCount INTEGER NOT NULL DEFAULT 0,
                        TotalClipBoneCount INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE Stage_RigBoneHashes (
                        ProjectId INTEGER NOT NULL,
                        AvatarAssetUniqueID TEXT NOT NULL DEFAULT '',
                        AnimatorAssetUniqueID TEXT NOT NULL DEFAULT '',
                        MeshAssetUniqueID TEXT NOT NULL DEFAULT '',
                        ModelGroupId TEXT NOT NULL DEFAULT '',
                        BoneHash INTEGER NOT NULL
                    );

                    CREATE TABLE Stage_ClipBoneHashes (
                        ProjectId INTEGER NOT NULL,
                        ClipAssetUniqueID TEXT NOT NULL,
                        BoneHash INTEGER NOT NULL,
                        TotalClipBoneCount INTEGER NOT NULL DEFAULT 0
                    );";
                createCmd.ExecuteNonQuery();
            }

            if (relations.AnimationClipTargets.Count > 0)
            {
                InsertStagedAnimationClipTargets(conn, transaction, projectId, relations.AnimationClipTargets);
            }

            if (relations.RigBoneHashes.Count > 0)
            {
                InsertStagedRigBoneHashes(conn, transaction, projectId, relations.RigBoneHashes);
            }

            if (relations.ClipBoneHashes.Count > 0)
            {
                InsertStagedClipBoneHashes(conn, transaction, projectId, relations.ClipBoneHashes);
            }

            PromoteStagedAnimationRelationsToLive(conn, transaction, projectId, advanceProgress);

            using (var dropCmd = conn.CreateCommand())
            {
                dropCmd.Transaction = transaction;
                dropCmd.CommandText = @"
                    DROP TABLE IF EXISTS Stage_AnimationClipTargets;
                    DROP TABLE IF EXISTS Stage_RigBoneHashes;
                    DROP TABLE IF EXISTS Stage_ClipBoneHashes;";
                dropCmd.ExecuteNonQuery();
            }
        }

        private static (Dictionary<long, string> PlayerByFileId, bool HasMultiplePlayers) LoadSourceFilePlayerKeys(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId)
        {
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var rows = new List<(long Id, string FileName, string OriginalPath)>();
            var rootPlayerDirs = new List<string>();
            var seenRoots = new HashSet<string>(comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = @"
                    SELECT Id, COALESCE(SerializedFileName, ''), COALESCE(OriginalPath, '')
                    FROM SourceFiles
                    WHERE ProjectId = @projectId;";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    var fileName = reader.GetString(1);
                    var origPath = reader.GetString(2);
                    rows.Add((id, fileName, origPath));

                    var leaf = Path.GetFileName(fileName.Length > 0 ? fileName : origPath);
                    if ((string.Equals(leaf, "globalgamemanagers", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(leaf, "data.unity3d", StringComparison.OrdinalIgnoreCase))
                        && UnityPlayerScope.GetDataDirectory(origPath) == null)
                    {
                        var dir = Path.GetDirectoryName(origPath)?.Replace('\\', '/').TrimEnd('/');
                        if (!string.IsNullOrEmpty(dir) && seenRoots.Add(dir))
                            rootPlayerDirs.Add(dir);
                    }
                }
            }

            var playerByFileId = new Dictionary<long, string>(rows.Count);
            string? firstPlayer = null;
            bool hasMultiplePlayers = false;
            bool normalizeLower = comparison == StringComparison.OrdinalIgnoreCase;

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var player = UnityPlayerScope.GetDataDirectory(row.OriginalPath);
                if (player == null && rootPlayerDirs.Count > 0 && !string.IsNullOrEmpty(row.OriginalPath))
                {
                    var normOrig = row.OriginalPath.Replace('\\', '/');
                    string? best = null;
                    for (var r = 0; r < rootPlayerDirs.Count; r++)
                    {
                        var rootDir = rootPlayerDirs[r];
                        if (best != null && rootDir.Length <= best.Length)
                            continue;
                        if (normOrig.StartsWith(rootDir, comparison)
                            && (normOrig.Length == rootDir.Length || normOrig[rootDir.Length] == '/'))
                        {
                            best = rootDir;
                        }
                    }
                    player = best;
                }

                var key = player ?? string.Empty;
                if (normalizeLower && key.Length > 0)
                    key = key.ToLowerInvariant();
                playerByFileId[row.Id] = key;

                if (firstPlayer == null)
                    firstPlayer = key;
                else if (!string.Equals(firstPlayer, key, StringComparison.Ordinal))
                    hasMultiplePlayers = true;
            }

            return (playerByFileId, hasMultiplePlayers);
        }

        private static void PopulateTempFilePlayerTable(
            SqliteConnection conn,
            SqliteTransaction transaction,
            Dictionary<long, string> playerByFileId)
        {
            using var createCmd = conn.CreateCommand();
            createCmd.Transaction = transaction;
            createCmd.CommandText = @"
                DROP TABLE IF EXISTS temp.tmp_sem_file_player;
                CREATE TEMP TABLE tmp_sem_file_player (
                    SourceFileId INTEGER PRIMARY KEY,
                    PlayerKey TEXT NOT NULL
                ) WITHOUT ROWID;";
            createCmd.ExecuteNonQuery();

            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = "INSERT INTO temp.tmp_sem_file_player (SourceFileId, PlayerKey) VALUES (@id, @player);";
            var idParam = insertCmd.Parameters.Add("@id", SqliteType.Integer);
            var playerParam = insertCmd.Parameters.Add("@player", SqliteType.Text);
            insertCmd.Prepare();
            foreach (var kv in playerByFileId)
            {
                idParam.Value = kv.Key;
                playerParam.Value = kv.Value;
                insertCmd.ExecuteNonQuery();
            }
        }

        private static void PromoteStagedAnimationRelationsToLive(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            Action<string>? advanceProgress = null)
        {
            var (playerByFileId, hasMultiplePlayers) = LoadSourceFilePlayerKeys(conn, transaction, projectId);

            // Direct staged AnimationClipTargets
            using (var directCmd = conn.CreateCommand())
            {
                directCmd.Transaction = transaction;
                directCmd.CommandText = @"
                    INSERT INTO AnimationClipTargets (
                        ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                        MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount)
                    SELECT
                        @projectId,
                        s.ClipAssetUniqueID,
                        s.AnimatorAssetUniqueID,
                        s.AvatarAssetUniqueID,
                        s.MeshAssetUniqueID,
                        s.ModelGroupId,
                        s.RelationKind,
                        s.MatchScore,
                        s.MatchedBoneCount,
                        s.TotalClipBoneCount
                    FROM Stage_AnimationClipTargets s
                    WHERE s.ClipAssetUniqueID <> ''
                      AND (s.AvatarAssetUniqueID <> '' OR s.MeshAssetUniqueID <> '' OR s.ModelGroupId <> '')
                    ORDER BY s.rowid ASC
                    ON CONFLICT(ProjectId, ClipAssetUniqueID, AvatarAssetUniqueID, MeshAssetUniqueID, ModelGroupId, AnimatorAssetUniqueID, RelationKind)
                    DO UPDATE SET
                        MatchScore = MAX(AnimationClipTargets.MatchScore, excluded.MatchScore),
                        MatchedBoneCount = MAX(AnimationClipTargets.MatchedBoneCount, excluded.MatchedBoneCount),
                        TotalClipBoneCount = MAX(AnimationClipTargets.TotalClipBoneCount, excluded.TotalClipBoneCount);";
                directCmd.Parameters.AddWithValue("@projectId", projectId);
                directCmd.ExecuteNonQuery();
            }
            advanceProgress?.Invoke("Promoted direct animation clip targets");

            // Cross-bundle direct relations synthesized from AssetEdges + ModelGroups + ModelGroupMeshes.
            // Pre-materialize small WITHOUT ROWID PRIMARY KEY temp lookups so SQLite never re-evaluates
            // correlated scalar subqueries twice per row across large shared-controller fan-outs (zero data loss).
            if (hasMultiplePlayers)
            {
                PopulateTempFilePlayerTable(conn, transaction, playerByFileId);
            }

            using (var tempPrepCmd = conn.CreateCommand())
            {
                tempPrepCmd.Transaction = transaction;
                tempPrepCmd.CommandText = hasMultiplePlayers
                    ? @"
                    DROP TABLE IF EXISTS temp.tmp_sem_group_first_mesh;
                    DROP TABLE IF EXISTS temp.tmp_sem_source_first_avatar;
                    DROP TABLE IF EXISTS temp.tmp_sem_source_first_mesh;
                    DROP TABLE IF EXISTS temp.tmp_sem_animator_first_group;

                    CREATE TEMP TABLE tmp_sem_group_first_mesh (
                        GroupId TEXT PRIMARY KEY,
                        MeshId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_group_first_mesh (GroupId, MeshId)
                    SELECT GroupAssetUniqueID, MeshAssetUniqueID
                    FROM (
                        SELECT
                            mgm.GroupAssetUniqueID,
                            mgm.MeshAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY mgm.GroupAssetUniqueID
                                ORDER BY mgm.SlotIndex ASC, mgm.MeshAssetUniqueID ASC
                            ) AS rn
                        FROM ModelGroupMeshes mgm
                        JOIN ModelGroups mg
                          ON mg.ProjectId = mgm.ProjectId
                         AND mg.GroupAssetUniqueID = mgm.GroupAssetUniqueID
                        LEFT JOIN Assets ownerAsset
                          ON ownerAsset.ProjectId = mg.ProjectId
                         AND ownerAsset.UniqueID = COALESCE(NULLIF(mg.AnimatorAssetUniqueID, ''), NULLIF(mg.AvatarAssetUniqueID, ''))
                        LEFT JOIN temp.tmp_sem_file_player pOwner
                          ON pOwner.SourceFileId = ownerAsset.SourceFileId
                        LEFT JOIN Assets meshAsset
                          ON meshAsset.ProjectId = mgm.ProjectId
                         AND meshAsset.UniqueID = mgm.MeshAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pMesh
                          ON pMesh.SourceFileId = meshAsset.SourceFileId
                        WHERE mgm.ProjectId = @projectId
                          AND mgm.GroupAssetUniqueID <> ''
                          AND mgm.MeshAssetUniqueID <> ''
                          AND (ownerAsset.SourceFileId IS NULL
                               OR COALESCE(pOwner.PlayerKey, '') = COALESCE(pMesh.PlayerKey, ''))
                    )
                    WHERE rn = 1;

                    CREATE TEMP TABLE tmp_sem_source_first_avatar (
                        SourceId TEXT PRIMARY KEY,
                        AvatarId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_source_first_avatar (SourceId, AvatarId)
                    SELECT SourceAssetUniqueID, TargetAssetUniqueID
                    FROM (
                        SELECT
                            ae.SourceAssetUniqueID,
                            ae.TargetAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY ae.SourceAssetUniqueID
                                ORDER BY ae.SlotName ASC, ae.SlotIndex ASC
                            ) AS rn
                        FROM AssetEdges ae
                        LEFT JOIN Assets srcAsset
                          ON srcAsset.ProjectId = ae.ProjectId
                         AND srcAsset.UniqueID = ae.SourceAssetUniqueID
                        LEFT JOIN Assets tgtAsset
                          ON tgtAsset.ProjectId = ae.ProjectId
                         AND tgtAsset.UniqueID = ae.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pSrc
                          ON pSrc.SourceFileId = COALESCE(NULLIF(ae.SourceFileId, 0), srcAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_file_player pTgt
                          ON pTgt.SourceFileId = COALESCE(NULLIF(ae.TargetFileId, 0), tgtAsset.SourceFileId)
                        WHERE ae.ProjectId = @projectId
                          AND ae.EdgeKind = 'Avatar'
                          AND ae.SourceAssetUniqueID <> ''
                          AND ae.TargetAssetUniqueID <> ''
                          AND COALESCE(pSrc.PlayerKey, '') = COALESCE(pTgt.PlayerKey, '')
                    )
                    WHERE rn = 1;

                    CREATE TEMP TABLE tmp_sem_source_first_mesh (
                        SourceId TEXT PRIMARY KEY,
                        MeshId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_source_first_mesh (SourceId, MeshId)
                    SELECT SourceAssetUniqueID, TargetAssetUniqueID
                    FROM (
                        SELECT
                            me.SourceAssetUniqueID,
                            me.TargetAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY me.SourceAssetUniqueID
                                ORDER BY me.SlotName ASC, me.SlotIndex ASC
                            ) AS rn
                        FROM AssetEdges me
                        LEFT JOIN Assets srcAsset
                          ON srcAsset.ProjectId = me.ProjectId
                         AND srcAsset.UniqueID = me.SourceAssetUniqueID
                        LEFT JOIN Assets tgtAsset
                          ON tgtAsset.ProjectId = me.ProjectId
                         AND tgtAsset.UniqueID = me.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pSrc
                          ON pSrc.SourceFileId = COALESCE(NULLIF(me.SourceFileId, 0), srcAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_file_player pTgt
                          ON pTgt.SourceFileId = COALESCE(NULLIF(me.TargetFileId, 0), tgtAsset.SourceFileId)
                        WHERE me.ProjectId = @projectId
                          AND me.EdgeKind = 'Mesh'
                          AND me.SourceAssetUniqueID <> ''
                          AND me.TargetAssetUniqueID <> ''
                          AND COALESCE(pSrc.PlayerKey, '') = COALESCE(pTgt.PlayerKey, '')
                    )
                    WHERE rn = 1;

                    CREATE TEMP TABLE tmp_sem_animator_first_group (
                        AnimatorId TEXT PRIMARY KEY,
                        GroupId TEXT NOT NULL,
                        AvatarId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_animator_first_group (AnimatorId, GroupId, AvatarId)
                    SELECT AnimatorAssetUniqueID, GroupAssetUniqueID, AvatarAssetUniqueID
                    FROM (
                        SELECT
                            mg.AnimatorAssetUniqueID,
                            mg.GroupAssetUniqueID,
                            mg.AvatarAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY mg.AnimatorAssetUniqueID
                                ORDER BY mg.Confidence DESC, mg.GroupAssetUniqueID ASC
                            ) AS rn
                        FROM ModelGroups mg
                        LEFT JOIN Assets animAsset
                          ON animAsset.ProjectId = mg.ProjectId
                         AND animAsset.UniqueID = mg.AnimatorAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pAnim
                          ON pAnim.SourceFileId = animAsset.SourceFileId
                        LEFT JOIN Assets avatarAsset
                          ON avatarAsset.ProjectId = mg.ProjectId
                         AND avatarAsset.UniqueID = mg.AvatarAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pAvatar
                          ON pAvatar.SourceFileId = avatarAsset.SourceFileId
                        WHERE mg.ProjectId = @projectId
                          AND mg.AnimatorAssetUniqueID <> ''
                          AND (mg.AvatarAssetUniqueID = ''
                               OR COALESCE(pAnim.PlayerKey, '') = COALESCE(pAvatar.PlayerKey, ''))
                    )
                    WHERE rn = 1;"
                    : @"
                    DROP TABLE IF EXISTS temp.tmp_sem_group_first_mesh;
                    DROP TABLE IF EXISTS temp.tmp_sem_source_first_avatar;
                    DROP TABLE IF EXISTS temp.tmp_sem_source_first_mesh;
                    DROP TABLE IF EXISTS temp.tmp_sem_animator_first_group;

                    CREATE TEMP TABLE tmp_sem_group_first_mesh (
                        GroupId TEXT PRIMARY KEY,
                        MeshId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_group_first_mesh (GroupId, MeshId)
                    SELECT GroupAssetUniqueID, MeshAssetUniqueID
                    FROM (
                        SELECT
                            mgm.GroupAssetUniqueID,
                            mgm.MeshAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY mgm.GroupAssetUniqueID
                                ORDER BY mgm.SlotIndex ASC, mgm.MeshAssetUniqueID ASC
                            ) AS rn
                        FROM ModelGroupMeshes mgm
                        WHERE mgm.ProjectId = @projectId
                          AND mgm.GroupAssetUniqueID <> ''
                          AND mgm.MeshAssetUniqueID <> ''
                    )
                    WHERE rn = 1;

                    CREATE TEMP TABLE tmp_sem_source_first_avatar (
                        SourceId TEXT PRIMARY KEY,
                        AvatarId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_source_first_avatar (SourceId, AvatarId)
                    SELECT SourceAssetUniqueID, TargetAssetUniqueID
                    FROM (
                        SELECT
                            ae.SourceAssetUniqueID,
                            ae.TargetAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY ae.SourceAssetUniqueID
                                ORDER BY ae.SlotName ASC, ae.SlotIndex ASC
                            ) AS rn
                        FROM AssetEdges ae
                        WHERE ae.ProjectId = @projectId
                          AND ae.EdgeKind = 'Avatar'
                          AND ae.SourceAssetUniqueID <> ''
                          AND ae.TargetAssetUniqueID <> ''
                    )
                    WHERE rn = 1;

                    CREATE TEMP TABLE tmp_sem_source_first_mesh (
                        SourceId TEXT PRIMARY KEY,
                        MeshId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_source_first_mesh (SourceId, MeshId)
                    SELECT SourceAssetUniqueID, TargetAssetUniqueID
                    FROM (
                        SELECT
                            me.SourceAssetUniqueID,
                            me.TargetAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY me.SourceAssetUniqueID
                                ORDER BY me.SlotName ASC, me.SlotIndex ASC
                            ) AS rn
                        FROM AssetEdges me
                        WHERE me.ProjectId = @projectId
                          AND me.EdgeKind = 'Mesh'
                          AND me.SourceAssetUniqueID <> ''
                          AND me.TargetAssetUniqueID <> ''
                    )
                    WHERE rn = 1;

                    CREATE TEMP TABLE tmp_sem_animator_first_group (
                        AnimatorId TEXT PRIMARY KEY,
                        GroupId TEXT NOT NULL,
                        AvatarId TEXT NOT NULL
                    ) WITHOUT ROWID;

                    INSERT INTO tmp_sem_animator_first_group (AnimatorId, GroupId, AvatarId)
                    SELECT AnimatorAssetUniqueID, GroupAssetUniqueID, AvatarAssetUniqueID
                    FROM (
                        SELECT
                            mg.AnimatorAssetUniqueID,
                            mg.GroupAssetUniqueID,
                            mg.AvatarAssetUniqueID,
                            ROW_NUMBER() OVER (
                                PARTITION BY mg.AnimatorAssetUniqueID
                                ORDER BY mg.Confidence DESC, mg.GroupAssetUniqueID ASC
                            ) AS rn
                        FROM ModelGroups mg
                        WHERE mg.ProjectId = @projectId
                          AND mg.AnimatorAssetUniqueID <> ''
                    )
                    WHERE rn = 1;";
                tempPrepCmd.Parameters.AddWithValue("@projectId", projectId);
                tempPrepCmd.ExecuteNonQuery();
            }

            try
            {
                using var edgeSynthCmd = conn.CreateCommand();
                edgeSynthCmd.Transaction = transaction;
                edgeSynthCmd.CommandText = hasMultiplePlayers
                    ? @"
                    WITH DirectEdges AS (
                        SELECT
                            ca.SourceAssetUniqueID AS ClipId,
                            COALESCE(mg.AnimatorAssetUniqueID, '') AS AnimatorId,
                            ca.TargetAssetUniqueID AS AvatarId,
                            COALESCE(gfm.MeshId, sfm.MeshId, '') AS MeshId,
                            COALESCE(mg.GroupAssetUniqueID, '') AS GroupId,
                            CASE WHEN ca.SlotName = 'CompatibleAvatar' THEN 'CompatibleAvatar' ELSE 'AnimatorAvatar' END AS RelationKind,
                            (CASE WHEN ca.SlotName = 'CompatibleAvatar' THEN 8500 ELSE 9500 END)
                                + COALESCE(mg.Confidence, 0)
                                + (CASE WHEN COALESCE(mg.GroupAssetUniqueID, '') <> '' THEN 100 ELSE 0 END)
                                - MIN(MAX(ca.SlotIndex, 0), 100) AS Score
                        FROM AssetEdges ca
                        LEFT JOIN Assets clipAsset
                          ON clipAsset.ProjectId = ca.ProjectId
                         AND clipAsset.UniqueID = ca.SourceAssetUniqueID
                        LEFT JOIN Assets avatarAsset
                          ON avatarAsset.ProjectId = ca.ProjectId
                         AND avatarAsset.UniqueID = ca.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pClip
                          ON pClip.SourceFileId = COALESCE(NULLIF(ca.SourceFileId, 0), clipAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_file_player pAvatar
                          ON pAvatar.SourceFileId = COALESCE(NULLIF(ca.TargetFileId, 0), avatarAsset.SourceFileId)
                        LEFT JOIN ModelGroups mg
                          ON mg.ProjectId = ca.ProjectId
                         AND mg.AvatarAssetUniqueID = ca.TargetAssetUniqueID
                         AND (mg.AnimatorAssetUniqueID = ''
                              OR COALESCE((SELECT fp.PlayerKey FROM Assets a JOIN temp.tmp_sem_file_player fp ON fp.SourceFileId = a.SourceFileId WHERE a.ProjectId = mg.ProjectId AND a.UniqueID = mg.AnimatorAssetUniqueID), '') = COALESCE(pAvatar.PlayerKey, ''))
                        LEFT JOIN temp.tmp_sem_group_first_mesh gfm
                          ON gfm.GroupId = mg.GroupAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_mesh sfm
                          ON sfm.SourceId = ca.TargetAssetUniqueID
                        WHERE ca.ProjectId = @projectId
                          AND ca.EdgeKind = 'Avatar'
                          AND ca.SlotName IN ('AnimatorAvatar', 'CompatibleAvatar')
                          AND ca.SourceAssetUniqueID <> ''
                          AND ca.TargetAssetUniqueID <> ''
                          AND COALESCE(pClip.PlayerKey, '') = COALESCE(pAvatar.PlayerKey, '')

                        UNION ALL

                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            mg.AnimatorAssetUniqueID AS AnimatorId,
                            mg.AvatarAssetUniqueID AS AvatarId,
                            COALESCE(gfm.MeshId, '') AS MeshId,
                            mg.GroupAssetUniqueID AS GroupId,
                            'AnimatorController' AS RelationKind,
                            10000 + COALESCE(mg.Confidence, 0) + 150 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM ModelGroups mg
                        LEFT JOIN Assets ownerAsset
                          ON ownerAsset.ProjectId = mg.ProjectId
                         AND ownerAsset.UniqueID = COALESCE(NULLIF(mg.AnimatorAssetUniqueID, ''), NULLIF(mg.AvatarAssetUniqueID, ''))
                        LEFT JOIN temp.tmp_sem_file_player pOwner
                          ON pOwner.SourceFileId = ownerAsset.SourceFileId
                        CROSS JOIN AssetEdges clipEdge
                          ON clipEdge.ProjectId = @projectId
                         AND clipEdge.EdgeKind = 'AnimationClip'
                         AND clipEdge.SourceAssetUniqueID = mg.ControllerAssetUniqueID
                         AND clipEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN Assets clipAsset
                          ON clipAsset.ProjectId = clipEdge.ProjectId
                         AND clipAsset.UniqueID = clipEdge.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pClip
                          ON pClip.SourceFileId = COALESCE(NULLIF(clipEdge.TargetFileId, 0), clipAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_group_first_mesh gfm
                          ON gfm.GroupId = mg.GroupAssetUniqueID
                        WHERE mg.ProjectId = @projectId
                          AND mg.ControllerAssetUniqueID <> ''
                          AND (ownerAsset.SourceFileId IS NULL
                               OR COALESCE(pOwner.PlayerKey, '') = COALESCE(pClip.PlayerKey, ''))

                        UNION ALL

                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            mg.AnimatorAssetUniqueID AS AnimatorId,
                            mg.AvatarAssetUniqueID AS AvatarId,
                            COALESCE(gfm.MeshId, '') AS MeshId,
                            mg.GroupAssetUniqueID AS GroupId,
                            'AnimatorOverrideController' AS RelationKind,
                            9800 + COALESCE(mg.Confidence, 0) + 150 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM ModelGroups mg
                        LEFT JOIN Assets ownerAsset
                          ON ownerAsset.ProjectId = mg.ProjectId
                         AND ownerAsset.UniqueID = COALESCE(NULLIF(mg.AnimatorAssetUniqueID, ''), NULLIF(mg.AvatarAssetUniqueID, ''))
                        LEFT JOIN temp.tmp_sem_file_player pOwner
                          ON pOwner.SourceFileId = ownerAsset.SourceFileId
                        CROSS JOIN AssetEdges ctrlEdge
                          ON ctrlEdge.ProjectId = @projectId
                         AND ctrlEdge.EdgeKind = 'AnimatorController'
                         AND ctrlEdge.SourceAssetUniqueID = mg.ControllerAssetUniqueID
                         AND ctrlEdge.SlotName = 'm_Controller'
                         AND ctrlEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN Assets ctrlTgtAsset
                          ON ctrlTgtAsset.ProjectId = ctrlEdge.ProjectId
                         AND ctrlTgtAsset.UniqueID = ctrlEdge.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pCtrlTgt
                          ON pCtrlTgt.SourceFileId = COALESCE(NULLIF(ctrlEdge.TargetFileId, 0), ctrlTgtAsset.SourceFileId)
                        CROSS JOIN AssetEdges clipEdge
                          ON clipEdge.ProjectId = @projectId
                         AND clipEdge.EdgeKind = 'AnimationClip'
                         AND clipEdge.SourceAssetUniqueID = ctrlEdge.TargetAssetUniqueID
                         AND clipEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN Assets clipAsset
                          ON clipAsset.ProjectId = clipEdge.ProjectId
                         AND clipAsset.UniqueID = clipEdge.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pClip
                          ON pClip.SourceFileId = COALESCE(NULLIF(clipEdge.TargetFileId, 0), clipAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_group_first_mesh gfm
                          ON gfm.GroupId = mg.GroupAssetUniqueID
                        WHERE mg.ProjectId = @projectId
                          AND mg.ControllerAssetUniqueID <> ''
                          AND (ownerAsset.SourceFileId IS NULL
                               OR (COALESCE(pOwner.PlayerKey, '') = COALESCE(pCtrlTgt.PlayerKey, '')
                                   AND COALESCE(pOwner.PlayerKey, '') = COALESCE(pClip.PlayerKey, '')))

                        UNION ALL

                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            CASE WHEN srcAsset.Type IN (@animatorType, @animationType) THEN clipEdge.SourceAssetUniqueID ELSE '' END AS AnimatorId,
                            COALESCE(
                                sfa.AvatarId,
                                CASE WHEN srcAsset.Type = @avatarType THEN clipEdge.SourceAssetUniqueID ELSE '' END,
                                ''
                            ) AS AvatarId,
                            COALESCE(sfm.MeshId, '') AS MeshId,
                            COALESCE(afg.GroupId, '') AS GroupId,
                            CASE
                                WHEN clipEdge.SlotName = 'LegacyAnimationClip' THEN 'LegacyAnimation'
                                ELSE 'AnimatorController'
                            END AS RelationKind,
                            9600 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM AssetEdges clipEdge
                        LEFT JOIN Assets srcAsset
                          ON srcAsset.ProjectId = clipEdge.ProjectId
                         AND srcAsset.UniqueID = clipEdge.SourceAssetUniqueID
                        LEFT JOIN Assets clipAsset
                          ON clipAsset.ProjectId = clipEdge.ProjectId
                         AND clipAsset.UniqueID = clipEdge.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pSrc
                          ON pSrc.SourceFileId = COALESCE(NULLIF(clipEdge.SourceFileId, 0), srcAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_file_player pClip
                          ON pClip.SourceFileId = COALESCE(NULLIF(clipEdge.TargetFileId, 0), clipAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_source_first_avatar sfa
                          ON sfa.SourceId = clipEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_mesh sfm
                          ON sfm.SourceId = clipEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_animator_first_group afg
                          ON afg.AnimatorId = clipEdge.SourceAssetUniqueID
                        WHERE clipEdge.ProjectId = @projectId
                          AND clipEdge.EdgeKind = 'AnimationClip'
                          AND clipEdge.TargetAssetUniqueID <> ''
                          AND srcAsset.Type IN (@animatorType, @avatarType, @animationType)
                          AND COALESCE(pSrc.PlayerKey, '') = COALESCE(pClip.PlayerKey, '')

                        UNION ALL

                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            ctrlEdge.SourceAssetUniqueID AS AnimatorId,
                            COALESCE(NULLIF(sfa.AvatarId, ''), afg.AvatarId, '') AS AvatarId,
                            COALESCE(sfm.MeshId, '') AS MeshId,
                            COALESCE(afg.GroupId, '') AS GroupId,
                            'AnimatorController' AS RelationKind,
                            10000 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM AssetEdges ctrlEdge
                        LEFT JOIN Assets srcAsset
                          ON srcAsset.ProjectId = ctrlEdge.ProjectId
                         AND srcAsset.UniqueID = ctrlEdge.SourceAssetUniqueID
                        LEFT JOIN Assets ctrlTgtAsset
                          ON ctrlTgtAsset.ProjectId = ctrlEdge.ProjectId
                         AND ctrlTgtAsset.UniqueID = ctrlEdge.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pSrc
                          ON pSrc.SourceFileId = COALESCE(NULLIF(ctrlEdge.SourceFileId, 0), srcAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_file_player pCtrlTgt
                          ON pCtrlTgt.SourceFileId = COALESCE(NULLIF(ctrlEdge.TargetFileId, 0), ctrlTgtAsset.SourceFileId)
                        CROSS JOIN AssetEdges clipEdge
                          ON clipEdge.ProjectId = @projectId
                         AND clipEdge.EdgeKind = 'AnimationClip'
                         AND clipEdge.SourceAssetUniqueID = ctrlEdge.TargetAssetUniqueID
                         AND clipEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN Assets clipAsset
                          ON clipAsset.ProjectId = clipEdge.ProjectId
                         AND clipAsset.UniqueID = clipEdge.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_file_player pClip
                          ON pClip.SourceFileId = COALESCE(NULLIF(clipEdge.TargetFileId, 0), clipAsset.SourceFileId)
                        LEFT JOIN temp.tmp_sem_source_first_avatar sfa
                          ON sfa.SourceId = ctrlEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_mesh sfm
                          ON sfm.SourceId = ctrlEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_animator_first_group afg
                          ON afg.AnimatorId = ctrlEdge.SourceAssetUniqueID
                        WHERE ctrlEdge.ProjectId = @projectId
                          AND ctrlEdge.EdgeKind = 'AnimatorController'
                          AND ctrlEdge.SlotName = 'm_Controller'
                          AND ctrlEdge.SourceAssetUniqueID <> ''
                          AND ctrlEdge.TargetAssetUniqueID <> ''
                          AND COALESCE(pSrc.PlayerKey, '') = COALESCE(pCtrlTgt.PlayerKey, '')
                          AND COALESCE(pSrc.PlayerKey, '') = COALESCE(pClip.PlayerKey, '')
                    )
                    INSERT INTO AnimationClipTargets (
                        ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                        MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount)
                    SELECT
                        @projectId,
                        d.ClipId,
                        d.AnimatorId,
                        d.AvatarId,
                        d.MeshId,
                        d.GroupId,
                        d.RelationKind,
                        MAX(d.Score),
                        0,
                        0
                    FROM DirectEdges d
                    WHERE d.ClipId <> ''
                      AND (d.AvatarId <> '' OR d.MeshId <> '' OR d.GroupId <> '')
                    GROUP BY d.ClipId, d.AvatarId, d.MeshId, d.GroupId, d.AnimatorId, d.RelationKind
                    ON CONFLICT(ProjectId, ClipAssetUniqueID, AvatarAssetUniqueID, MeshAssetUniqueID, ModelGroupId, AnimatorAssetUniqueID, RelationKind)
                    DO UPDATE SET
                        MatchScore = MAX(AnimationClipTargets.MatchScore, excluded.MatchScore);"
                    : @"
                    WITH DirectEdges AS (
                        SELECT
                            ca.SourceAssetUniqueID AS ClipId,
                            COALESCE(mg.AnimatorAssetUniqueID, '') AS AnimatorId,
                            ca.TargetAssetUniqueID AS AvatarId,
                            COALESCE(gfm.MeshId, sfm.MeshId, '') AS MeshId,
                            COALESCE(mg.GroupAssetUniqueID, '') AS GroupId,
                            CASE WHEN ca.SlotName = 'CompatibleAvatar' THEN 'CompatibleAvatar' ELSE 'AnimatorAvatar' END AS RelationKind,
                            (CASE WHEN ca.SlotName = 'CompatibleAvatar' THEN 8500 ELSE 9500 END)
                                + COALESCE(mg.Confidence, 0)
                                + (CASE WHEN COALESCE(mg.GroupAssetUniqueID, '') <> '' THEN 100 ELSE 0 END)
                                - MIN(MAX(ca.SlotIndex, 0), 100) AS Score
                        FROM AssetEdges ca
                        LEFT JOIN ModelGroups mg
                          ON mg.ProjectId = ca.ProjectId
                         AND mg.AvatarAssetUniqueID = ca.TargetAssetUniqueID
                        LEFT JOIN temp.tmp_sem_group_first_mesh gfm
                          ON gfm.GroupId = mg.GroupAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_mesh sfm
                          ON sfm.SourceId = ca.TargetAssetUniqueID
                        WHERE ca.ProjectId = @projectId
                          AND ca.EdgeKind = 'Avatar'
                          AND ca.SlotName IN ('AnimatorAvatar', 'CompatibleAvatar')
                          AND ca.SourceAssetUniqueID <> ''
                          AND ca.TargetAssetUniqueID <> ''

                        UNION ALL

                        -- CROSS JOIN locks SQLite join order (mg -> clipEdge) even before sqlite_stat1 exists on recreated indexes.
                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            mg.AnimatorAssetUniqueID AS AnimatorId,
                            mg.AvatarAssetUniqueID AS AvatarId,
                            COALESCE(gfm.MeshId, '') AS MeshId,
                            mg.GroupAssetUniqueID AS GroupId,
                            'AnimatorController' AS RelationKind,
                            10000 + COALESCE(mg.Confidence, 0) + 150 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM ModelGroups mg
                        CROSS JOIN AssetEdges clipEdge
                          ON clipEdge.ProjectId = @projectId
                         AND clipEdge.EdgeKind = 'AnimationClip'
                         AND clipEdge.SourceAssetUniqueID = mg.ControllerAssetUniqueID
                         AND clipEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN temp.tmp_sem_group_first_mesh gfm
                          ON gfm.GroupId = mg.GroupAssetUniqueID
                        WHERE mg.ProjectId = @projectId
                          AND mg.ControllerAssetUniqueID <> ''

                        UNION ALL

                        -- CROSS JOIN prevents SQLite from reordering (mg x clipEdge) into a billion-row Cartesian product without sqlite_stat1.
                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            mg.AnimatorAssetUniqueID AS AnimatorId,
                            mg.AvatarAssetUniqueID AS AvatarId,
                            COALESCE(gfm.MeshId, '') AS MeshId,
                            mg.GroupAssetUniqueID AS GroupId,
                            'AnimatorOverrideController' AS RelationKind,
                            9800 + COALESCE(mg.Confidence, 0) + 150 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM ModelGroups mg
                        CROSS JOIN AssetEdges ctrlEdge
                          ON ctrlEdge.ProjectId = @projectId
                         AND ctrlEdge.EdgeKind = 'AnimatorController'
                         AND ctrlEdge.SourceAssetUniqueID = mg.ControllerAssetUniqueID
                         AND ctrlEdge.SlotName = 'm_Controller'
                         AND ctrlEdge.TargetAssetUniqueID <> ''
                        CROSS JOIN AssetEdges clipEdge
                          ON clipEdge.ProjectId = @projectId
                         AND clipEdge.EdgeKind = 'AnimationClip'
                         AND clipEdge.SourceAssetUniqueID = ctrlEdge.TargetAssetUniqueID
                         AND clipEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN temp.tmp_sem_group_first_mesh gfm
                          ON gfm.GroupId = mg.GroupAssetUniqueID
                        WHERE mg.ProjectId = @projectId
                          AND mg.ControllerAssetUniqueID <> ''

                        UNION ALL

                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            CASE WHEN srcAsset.Type IN (@animatorType, @animationType) THEN clipEdge.SourceAssetUniqueID ELSE '' END AS AnimatorId,
                            COALESCE(
                                sfa.AvatarId,
                                CASE WHEN srcAsset.Type = @avatarType THEN clipEdge.SourceAssetUniqueID ELSE '' END,
                                ''
                            ) AS AvatarId,
                            COALESCE(sfm.MeshId, '') AS MeshId,
                            COALESCE(afg.GroupId, '') AS GroupId,
                            CASE
                                WHEN clipEdge.SlotName = 'LegacyAnimationClip' THEN 'LegacyAnimation'
                                ELSE 'AnimatorController'
                            END AS RelationKind,
                            9600 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM AssetEdges clipEdge
                        LEFT JOIN Assets srcAsset
                          ON srcAsset.ProjectId = clipEdge.ProjectId
                         AND srcAsset.UniqueID = clipEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_avatar sfa
                          ON sfa.SourceId = clipEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_mesh sfm
                          ON sfm.SourceId = clipEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_animator_first_group afg
                          ON afg.AnimatorId = clipEdge.SourceAssetUniqueID
                        WHERE clipEdge.ProjectId = @projectId
                          AND clipEdge.EdgeKind = 'AnimationClip'
                          AND clipEdge.TargetAssetUniqueID <> ''
                          AND srcAsset.Type IN (@animatorType, @avatarType, @animationType)

                        UNION ALL

                        -- CROSS JOIN guarantees ctrlEdge -> clipEdge indexed lookup via idx_asset_edges_kind_source.
                        SELECT
                            clipEdge.TargetAssetUniqueID AS ClipId,
                            ctrlEdge.SourceAssetUniqueID AS AnimatorId,
                            COALESCE(NULLIF(sfa.AvatarId, ''), afg.AvatarId, '') AS AvatarId,
                            COALESCE(sfm.MeshId, '') AS MeshId,
                            COALESCE(afg.GroupId, '') AS GroupId,
                            'AnimatorController' AS RelationKind,
                            10000 - MIN(MAX(clipEdge.SlotIndex, 0), 100) AS Score
                        FROM AssetEdges ctrlEdge
                        CROSS JOIN AssetEdges clipEdge
                          ON clipEdge.ProjectId = @projectId
                         AND clipEdge.EdgeKind = 'AnimationClip'
                         AND clipEdge.SourceAssetUniqueID = ctrlEdge.TargetAssetUniqueID
                         AND clipEdge.TargetAssetUniqueID <> ''
                        LEFT JOIN temp.tmp_sem_source_first_avatar sfa
                          ON sfa.SourceId = ctrlEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_source_first_mesh sfm
                          ON sfm.SourceId = ctrlEdge.SourceAssetUniqueID
                        LEFT JOIN temp.tmp_sem_animator_first_group afg
                          ON afg.AnimatorId = ctrlEdge.SourceAssetUniqueID
                        WHERE ctrlEdge.ProjectId = @projectId
                          AND ctrlEdge.EdgeKind = 'AnimatorController'
                          AND ctrlEdge.SlotName = 'm_Controller'
                          AND ctrlEdge.SourceAssetUniqueID <> ''
                          AND ctrlEdge.TargetAssetUniqueID <> ''
                    )
                    INSERT INTO AnimationClipTargets (
                        ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                        MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount)
                    SELECT
                        @projectId,
                        d.ClipId,
                        d.AnimatorId,
                        d.AvatarId,
                        d.MeshId,
                        d.GroupId,
                        d.RelationKind,
                        MAX(d.Score),
                        0,
                        0
                    FROM DirectEdges d
                    WHERE d.ClipId <> ''
                      AND (d.AvatarId <> '' OR d.MeshId <> '' OR d.GroupId <> '')
                    GROUP BY d.ClipId, d.AvatarId, d.MeshId, d.GroupId, d.AnimatorId, d.RelationKind
                    ON CONFLICT(ProjectId, ClipAssetUniqueID, AvatarAssetUniqueID, MeshAssetUniqueID, ModelGroupId, AnimatorAssetUniqueID, RelationKind)
                    DO UPDATE SET
                        MatchScore = MAX(AnimationClipTargets.MatchScore, excluded.MatchScore);";
                edgeSynthCmd.Parameters.AddWithValue("@projectId", projectId);
                edgeSynthCmd.Parameters.AddWithValue("@animatorType", (int)ClassIDType.Animator);
                edgeSynthCmd.Parameters.AddWithValue("@avatarType", (int)ClassIDType.Avatar);
                edgeSynthCmd.Parameters.AddWithValue("@animationType", (int)ClassIDType.Animation);
                edgeSynthCmd.ExecuteNonQuery();
            }
            finally
            {
                using var cleanupCmd = conn.CreateCommand();
                cleanupCmd.Transaction = transaction;
                cleanupCmd.CommandText = @"
                    DROP TABLE IF EXISTS temp.tmp_sem_group_first_mesh;
                    DROP TABLE IF EXISTS temp.tmp_sem_source_first_avatar;
                    DROP TABLE IF EXISTS temp.tmp_sem_source_first_mesh;
                    DROP TABLE IF EXISTS temp.tmp_sem_animator_first_group;
                    DROP TABLE IF EXISTS temp.tmp_sem_file_player;";
                cleanupCmd.ExecuteNonQuery();
            }
            advanceProgress?.Invoke("Synthesized cross-bundle animation targets");

            // Cross-bundle structural bone-hash matching in memory (C# inverted index + Parallel.For).
            var promotedAnyAvatarBoneMatch = PromoteStagedBoneHashMatchesInMemory(conn, transaction, projectId, playerByFileId, out var hadStagedHashes);
            if (hadStagedHashes)
            {
                if (promotedAnyAvatarBoneMatch)
                {
                    // Also synthesize CompatibleAvatar edges into AssetEdges for top bone-hash matches
                    // so legacy LoadAnimationClipAvatarAssetIds / LoadAnimationClipMeshAssetIds queries
                    // see decoupled bone-hash-matched rigs immediately.
                    using var compatEdgeCmd = conn.CreateCommand();
                    compatEdgeCmd.Transaction = transaction;
                    compatEdgeCmd.CommandText = @"
                        WITH RankedAvatarTargets AS (
                            SELECT
                                t.ClipAssetUniqueID AS ClipId,
                                t.AvatarAssetUniqueID AS AvatarId,
                                ROW_NUMBER() OVER (
                                    PARTITION BY t.ClipAssetUniqueID
                                    ORDER BY MAX(t.MatchScore) DESC, MAX(t.MatchedBoneCount) DESC, t.AvatarAssetUniqueID ASC
                                ) - 1 AS SlotIdx
                            FROM AnimationClipTargets t
                            WHERE t.ProjectId = @projectId
                              AND t.RelationKind = 'BoneHashMatch'
                              AND t.AvatarAssetUniqueID <> ''
                            GROUP BY t.ClipAssetUniqueID, t.AvatarAssetUniqueID
                        )
                        INSERT INTO AssetEdges (
                            ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetAssetUniqueID,
                            SourceFileId, SourcePathID, TargetFileId, TargetPathID, IsResolved)
                        SELECT
                            @projectId,
                            rat.ClipId,
                            'Avatar',
                            'CompatibleAvatar',
                            rat.SlotIdx,
                            rat.AvatarId,
                            COALESCE(srcAsset.SourceFileId, 0),
                            COALESCE(srcAsset.PathID, 0),
                            COALESCE(tgtAsset.SourceFileId, 0),
                            COALESCE(tgtAsset.PathID, 0),
                            1
                        FROM RankedAvatarTargets rat
                        LEFT JOIN Assets srcAsset
                          ON srcAsset.ProjectId = @projectId
                         AND srcAsset.UniqueID = rat.ClipId
                        LEFT JOIN Assets tgtAsset
                          ON tgtAsset.ProjectId = @projectId
                         AND tgtAsset.UniqueID = rat.AvatarId
                        WHERE srcAsset.SourceFileId IS NOT NULL AND tgtAsset.SourceFileId IS NOT NULL
                        ON CONFLICT(ProjectId, SourceAssetUniqueID, EdgeKind, SlotName, SlotIndex, TargetFileId, TargetPathID)
                        DO UPDATE SET
                            TargetAssetUniqueID = excluded.TargetAssetUniqueID,
                            IsResolved = excluded.IsResolved;";
                    compatEdgeCmd.Parameters.AddWithValue("@projectId", projectId);
                    compatEdgeCmd.ExecuteNonQuery();
                }

                advanceProgress?.Invoke("Matched cross-bundle rig bone hashes");
            }
            else
            {
                advanceProgress?.Invoke("Skipped bone-hash matching (no staged hashes)");
            }

            advanceProgress?.Invoke("Promoted animation clip targets");
        }

        private readonly struct StagedRigKey : IEquatable<StagedRigKey>
        {
            public readonly string AvatarId;
            public readonly string AnimatorId;
            public readonly string MeshId;
            public readonly string GroupId;

            public StagedRigKey(string avatarId, string animatorId, string meshId, string groupId)
            {
                AvatarId = avatarId;
                AnimatorId = animatorId;
                MeshId = meshId;
                GroupId = groupId;
            }

            public bool Equals(StagedRigKey other) =>
                string.Equals(AvatarId, other.AvatarId, StringComparison.Ordinal)
                && string.Equals(AnimatorId, other.AnimatorId, StringComparison.Ordinal)
                && string.Equals(MeshId, other.MeshId, StringComparison.Ordinal)
                && string.Equals(GroupId, other.GroupId, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is StagedRigKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(AvatarId),
                StringComparer.Ordinal.GetHashCode(AnimatorId),
                StringComparer.Ordinal.GetHashCode(MeshId),
                StringComparer.Ordinal.GetHashCode(GroupId));
        }

        private sealed class ResolvedRigDescriptor
        {
            public required string AnimatorId { get; init; }
            public required string AvatarId { get; init; }
            public required string MeshId { get; init; }
            public required string GroupId { get; init; }
            public required string? PlayerDirectory { get; init; }
            public required long AvatarSourceFileId { get; init; }
            public required long MeshSourceFileId { get; init; }
            public required int StaticBonus { get; init; }
            public required bool IsValidTarget { get; init; }
        }

        private readonly struct StagedClipMatchRow
        {
            public readonly string ClipId;
            public readonly string AnimatorId;
            public readonly string AvatarId;
            public readonly string MeshId;
            public readonly string GroupId;
            public readonly int Score;
            public readonly int MatchedProbes;
            public readonly int TotalClipBones;

            public StagedClipMatchRow(
                string clipId,
                string animatorId,
                string avatarId,
                string meshId,
                string groupId,
                int score,
                int matchedProbes,
                int totalClipBones)
            {
                ClipId = clipId;
                AnimatorId = animatorId;
                AvatarId = avatarId;
                MeshId = meshId;
                GroupId = groupId;
                Score = score;
                MatchedProbes = matchedProbes;
                TotalClipBones = totalClipBones;
            }
        }

        private static void SetCacheSizeKiB(SqliteConnection conn, int cacheSizeKiB)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"PRAGMA cache_size = {cacheSizeKiB};";
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore pragma errors
            }
        }

        private static bool PromoteStagedBoneHashMatchesInMemory(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            Dictionary<long, string> playerByFileId,
            out bool hadStagedHashes,
            CancellationToken cancellationToken = default)
        {
            hadStagedHashes = false;

            // 1) Load staged rig bone hashes into compact integer rig IDs and inverted hash -> rigIds map.
            var rigKeyToIndex = new Dictionary<StagedRigKey, int>();
            var rawRigs = new List<StagedRigKey>();
            var hashToRigSet = new Dictionary<uint, HashSet<int>>();
            var neededAvatarIds = new HashSet<string>(StringComparer.Ordinal);
            var neededGroupIds = new HashSet<string>(StringComparer.Ordinal);
            var neededAssetIdsForSourceFile = new HashSet<string>(StringComparer.Ordinal);

            using (var rigCmd = conn.CreateCommand())
            {
                rigCmd.Transaction = transaction;
                rigCmd.CommandText = @"
                    SELECT AvatarAssetUniqueID, AnimatorAssetUniqueID, MeshAssetUniqueID, ModelGroupId, BoneHash
                    FROM Stage_RigBoneHashes
                    WHERE ProjectId = @projectId;";
                rigCmd.Parameters.AddWithValue("@projectId", projectId);
                using var reader = rigCmd.ExecuteReader();
                while (reader.Read())
                {
                    var avatarId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    var animatorId = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    var meshId = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    var groupId = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                    var boneHash = unchecked((uint)reader.GetInt64(4));

                    var key = new StagedRigKey(avatarId, animatorId, meshId, groupId);
                    if (!rigKeyToIndex.TryGetValue(key, out var rigIdx))
                    {
                        rigIdx = rawRigs.Count;
                        rigKeyToIndex[key] = rigIdx;
                        rawRigs.Add(key);
                        if (!string.IsNullOrEmpty(animatorId))
                            neededAssetIdsForSourceFile.Add(animatorId);
                        if (!string.IsNullOrEmpty(avatarId))
                        {
                            neededAvatarIds.Add(avatarId);
                            neededAssetIdsForSourceFile.Add(avatarId);
                        }
                        if (!string.IsNullOrEmpty(groupId))
                        {
                            neededGroupIds.Add(groupId);
                        }
                        if (!string.IsNullOrEmpty(meshId))
                        {
                            neededAssetIdsForSourceFile.Add(meshId);
                        }
                    }

                    if (!hashToRigSet.TryGetValue(boneHash, out var rigSet))
                    {
                        rigSet = new HashSet<int>();
                        hashToRigSet[boneHash] = rigSet;
                    }
                    rigSet.Add(rigIdx);
                }
            }

            if (rawRigs.Count == 0)
            {
                return false;
            }

            // 2) Load staged clip bone hashes grouped by ClipAssetUniqueID.
            var clipProbesMap = new Dictionary<string, (HashSet<uint> Probes, int TotalClipBones)>(StringComparer.Ordinal);
            using (var clipCmd = conn.CreateCommand())
            {
                clipCmd.Transaction = transaction;
                clipCmd.CommandText = @"
                    SELECT ClipAssetUniqueID, BoneHash, TotalClipBoneCount
                    FROM Stage_ClipBoneHashes
                    WHERE ProjectId = @projectId;";
                clipCmd.Parameters.AddWithValue("@projectId", projectId);
                using var reader = clipCmd.ExecuteReader();
                while (reader.Read())
                {
                    var clipId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    if (string.IsNullOrEmpty(clipId))
                    {
                        continue;
                    }

                    var boneHash = unchecked((uint)reader.GetInt64(1));
                    var totalClipBones = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    if (!clipProbesMap.TryGetValue(clipId, out var entry))
                    {
                        entry = (new HashSet<uint>(), totalClipBones);
                    }
                    else if (totalClipBones > entry.TotalClipBones)
                    {
                        entry = (entry.Probes, totalClipBones);
                    }

                    entry.Probes.Add(boneHash);
                    clipProbesMap[clipId] = entry;
                    neededAssetIdsForSourceFile.Add(clipId);
                }
            }

            if (clipProbesMap.Count == 0)
            {
                return false;
            }

            hadStagedHashes = true;

            // Load enrichment lookups via indexed temp-table joins instead of scanning whole tables.
            var avatarFirstGroup = new Dictionary<string, (string GroupId, string AnimatorId)>(StringComparer.Ordinal);
            var groupRepMesh = new Dictionary<string, string>(StringComparer.Ordinal);
            var avatarFirstMesh = new Dictionary<string, string>(StringComparer.Ordinal);
            var sourceFileByAssetId = new Dictionary<string, long>(neededAssetIdsForSourceFile.Count, StringComparer.Ordinal);
            var playersByFile = playerByFileId;

            try
            {
                if (neededAvatarIds.Count > 0)
                {
                    PopulateTempTextIdTable(conn, transaction, "_bone_needed_avatars", neededAvatarIds);

                    var bestGroupByAvatar = new Dictionary<string, (string GroupId, string AnimatorId, int Confidence)>(StringComparer.Ordinal);
                    using (var afgCmd = conn.CreateCommand())
                    {
                        afgCmd.Transaction = transaction;
                        afgCmd.CommandText = @"
                            SELECT mg.AvatarAssetUniqueID, mg.GroupAssetUniqueID, mg.AnimatorAssetUniqueID, mg.Confidence
                            FROM temp._bone_needed_avatars t
                            JOIN ModelGroups mg
                              ON mg.ProjectId = @projectId
                             AND mg.AvatarAssetUniqueID = t.Id
                             AND mg.AvatarAssetUniqueID <> '';";
                        afgCmd.Parameters.AddWithValue("@projectId", projectId);
                        using var reader = afgCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            var avatarId = reader.GetString(0);
                            var groupId = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                            var animatorId = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                            var confidence = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                            if (!bestGroupByAvatar.TryGetValue(avatarId, out var current)
                                || confidence > current.Confidence
                                || (confidence == current.Confidence && string.Compare(groupId, current.GroupId, StringComparison.Ordinal) < 0))
                            {
                                bestGroupByAvatar[avatarId] = (groupId, animatorId, confidence);
                            }
                        }
                    }

                    foreach (var kv in bestGroupByAvatar)
                    {
                        avatarFirstGroup[kv.Key] = (kv.Value.GroupId, kv.Value.AnimatorId);
                        if (!string.IsNullOrEmpty(kv.Value.GroupId))
                        {
                            neededGroupIds.Add(kv.Value.GroupId);
                        }
                    }
                }

                if (neededGroupIds.Count > 0)
                {
                    PopulateTempTextIdTable(conn, transaction, "_bone_needed_groups", neededGroupIds);

                    var bestRepByGroup = new Dictionary<string, (string MeshId, int Confidence, long ByteSize, int SlotIndex)>(StringComparer.Ordinal);
                    using (var repCmd = conn.CreateCommand())
                    {
                        repCmd.Transaction = transaction;
                        repCmd.CommandText = @"
                            SELECT
                                mgm.GroupAssetUniqueID,
                                mgm.MeshAssetUniqueID,
                                mgm.Confidence,
                                COALESCE(meshAsset.ByteSize, 0),
                                mgm.SlotIndex
                            FROM temp._bone_needed_groups g
                            JOIN ModelGroupMeshes mgm
                              ON mgm.ProjectId = @projectId
                             AND mgm.GroupAssetUniqueID = g.Id
                             AND mgm.MeshAssetUniqueID <> ''
                            LEFT JOIN Assets meshAsset
                              ON meshAsset.ProjectId = mgm.ProjectId
                             AND meshAsset.UniqueID = mgm.MeshAssetUniqueID;";
                        repCmd.Parameters.AddWithValue("@projectId", projectId);
                        using var reader = repCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            var groupId = reader.GetString(0);
                            var meshId = reader.GetString(1);
                            var confidence = reader.GetInt32(2);
                            var byteSize = reader.GetInt64(3);
                            var slotIndex = reader.GetInt32(4);

                            if (!bestRepByGroup.TryGetValue(groupId, out var current)
                                || confidence > current.Confidence
                                || (confidence == current.Confidence && byteSize > current.ByteSize)
                                || (confidence == current.Confidence && byteSize == current.ByteSize && slotIndex < current.SlotIndex)
                                || (confidence == current.Confidence && byteSize == current.ByteSize && slotIndex == current.SlotIndex
                                    && string.Compare(meshId, current.MeshId, StringComparison.Ordinal) < 0))
                            {
                                bestRepByGroup[groupId] = (meshId, confidence, byteSize, slotIndex);
                            }
                        }
                    }

                    foreach (var kv in bestRepByGroup)
                    {
                        groupRepMesh[kv.Key] = kv.Value.MeshId;
                        neededAssetIdsForSourceFile.Add(kv.Value.MeshId);
                    }
                }

                if (neededAvatarIds.Count > 0)
                {
                    var bestMeshByAvatar = new Dictionary<string, (string MeshId, int SlotIndex)>(StringComparer.Ordinal);
                    using (var afmCmd = conn.CreateCommand())
                    {
                        afmCmd.Transaction = transaction;
                        afmCmd.CommandText = @"
                            SELECT ae.SourceAssetUniqueID, ae.TargetAssetUniqueID, ae.SlotIndex
                            FROM temp._bone_needed_avatars a
                            JOIN AssetEdges ae
                              ON ae.ProjectId = @projectId
                             AND ae.EdgeKind = 'Mesh'
                             AND ae.SourceAssetUniqueID = a.Id
                             AND ae.SlotName IN ('AnimatorMesh', 'AvatarMesh')
                             AND ae.TargetAssetUniqueID <> '';";
                        afmCmd.Parameters.AddWithValue("@projectId", projectId);
                        using var reader = afmCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            var avatarId = reader.GetString(0);
                            var meshId = reader.GetString(1);
                            var slotIndex = reader.GetInt32(2);
                            if (!bestMeshByAvatar.TryGetValue(avatarId, out var current)
                                || slotIndex < current.SlotIndex
                                || (slotIndex == current.SlotIndex && string.Compare(meshId, current.MeshId, StringComparison.Ordinal) < 0))
                            {
                                bestMeshByAvatar[avatarId] = (meshId, slotIndex);
                            }
                        }
                    }

                    foreach (var kv in bestMeshByAvatar)
                    {
                        avatarFirstMesh[kv.Key] = kv.Value.MeshId;
                        neededAssetIdsForSourceFile.Add(kv.Value.MeshId);
                    }
                }

                if (neededAssetIdsForSourceFile.Count > 0)
                {
                    PopulateTempTextIdTable(conn, transaction, "_bone_needed_assets", neededAssetIdsForSourceFile);
                    using var sfCmd = conn.CreateCommand();
                    sfCmd.Transaction = transaction;
                    sfCmd.CommandText = @"
                        SELECT a.UniqueID, a.SourceFileId, sf.OriginalPath
                        FROM temp._bone_needed_assets t
                        JOIN Assets a
                          ON a.ProjectId = @projectId
                         AND a.UniqueID = t.Id
                        JOIN SourceFiles sf
                          ON sf.ProjectId = a.ProjectId
                         AND sf.Id = a.SourceFileId;";
                    sfCmd.Parameters.AddWithValue("@projectId", projectId);
                    using var reader = sfCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var sourceId = reader.GetInt64(1);
                        sourceFileByAssetId[reader.GetString(0)] = sourceId;
                        if (!playersByFile.ContainsKey(sourceId))
                        {
                            var fallbackPlayer = reader.IsDBNull(2) ? string.Empty : (UnityPlayerScope.GetDataDirectory(reader.GetString(2)) ?? string.Empty);
                            if (!OperatingSystem.IsLinux() && fallbackPlayer.Length > 0)
                                fallbackPlayer = fallbackPlayer.ToLowerInvariant();
                            playersByFile.Add(sourceId, fallbackPlayer);
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    using var dropCmd = conn.CreateCommand();
                    dropCmd.Transaction = transaction;
                    dropCmd.CommandText = @"
                        DROP TABLE IF EXISTS temp._bone_needed_assets;
                        DROP TABLE IF EXISTS temp._bone_needed_groups;
                        DROP TABLE IF EXISTS temp._bone_needed_avatars;";
                    dropCmd.ExecuteNonQuery();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to drop temporary bone-hash lookup tables: {ex.Message}");
                }
            }

            // 4) Pre-resolve every rig descriptor once (O(rigCount) instead of O(clips * rigs)).
            var resolvedRigs = new ResolvedRigDescriptor[rawRigs.Count];
            for (var i = 0; i < rawRigs.Count; i++)
            {
                var raw = rawRigs[i];
                (string GroupId, string AnimatorId) afg = (string.Empty, string.Empty);
                var hasAfg = !string.IsNullOrEmpty(raw.AvatarId) && avatarFirstGroup.TryGetValue(raw.AvatarId, out afg);
                var animatorId = !string.IsNullOrEmpty(raw.AnimatorId)
                    ? raw.AnimatorId
                    : hasAfg ? afg.AnimatorId : string.Empty;
                var groupId = !string.IsNullOrEmpty(raw.GroupId)
                    ? raw.GroupId
                    : hasAfg ? afg.GroupId : string.Empty;
                var meshId = !string.IsNullOrEmpty(raw.MeshId)
                    ? raw.MeshId
                    : !string.IsNullOrEmpty(groupId) && groupRepMesh.TryGetValue(groupId, out var repMesh)
                        ? repMesh
                        : !string.IsNullOrEmpty(raw.AvatarId) && avatarFirstMesh.TryGetValue(raw.AvatarId, out var firstMesh)
                            ? firstMesh
                            : string.Empty;

                var avatarSf = !string.IsNullOrEmpty(raw.AvatarId) && sourceFileByAssetId.TryGetValue(raw.AvatarId, out var asf) ? asf : -1L;
                var meshSf = !string.IsNullOrEmpty(meshId) && sourceFileByAssetId.TryGetValue(meshId, out var msf) ? msf : -1L;
                var staticBonus = (!string.IsNullOrEmpty(groupId) ? 60 : 0) + (!string.IsNullOrEmpty(meshId) ? 40 : 0);

                var animatorSf = sourceFileByAssetId.TryGetValue(animatorId, out var animatorSource) ? animatorSource : -1L;
                var rigPlayer = playersByFile.GetValueOrDefault(avatarSf >= 0 ? avatarSf : meshSf >= 0 ? meshSf : animatorSf) ?? string.Empty;
                bool InRigPlayer(long sourceId) => sourceId < 0 || string.Equals(
                    playersByFile.GetValueOrDefault(sourceId) ?? string.Empty, rigPlayer, StringComparison.Ordinal);
                resolvedRigs[i] = new ResolvedRigDescriptor
                {
                    PlayerDirectory = rigPlayer,
                    AnimatorId = animatorId,
                    AvatarId = raw.AvatarId,
                    MeshId = meshId,
                    GroupId = groupId,
                    AvatarSourceFileId = avatarSf,
                    MeshSourceFileId = meshSf,
                    StaticBonus = staticBonus,
                    IsValidTarget = InRigPlayer(meshSf) && InRigPlayer(animatorSf)
                        && (!string.IsNullOrEmpty(raw.AvatarId) || !string.IsNullOrEmpty(meshId) || !string.IsNullOrEmpty(groupId))
                };
            }

            // Flatten inverted hash index into compact int[] arrays for lock-free parallel reads.
            var rigsByHash = new Dictionary<uint, int[]>(hashToRigSet.Count);
            foreach (var kv in hashToRigSet)
            {
                var arr = new int[kv.Value.Count];
                kv.Value.CopyTo(arr);
                rigsByHash[kv.Key] = arr;
            }
            hashToRigSet.Clear();

            var clips = new (string ClipId, uint[] Probes, int TotalClipBones, long SourceFileId)[clipProbesMap.Count];
            var clipIndex = 0;
            foreach (var kv in clipProbesMap)
            {
                var probeArr = new uint[kv.Value.Probes.Count];
                kv.Value.Probes.CopyTo(probeArr);
                var totalBones = kv.Value.TotalClipBones > 0 ? kv.Value.TotalClipBones : probeArr.Length;
                var clipSf = sourceFileByAssetId.TryGetValue(kv.Key, out var csf) ? csf : -1L;
                clips[clipIndex++] = (kv.Key, probeArr, totalBones, clipSf);
            }
            clipProbesMap.Clear();

            // 5) Parallel bone-hash counting per clip using O(touched) thread-local L1 scratch arrays.
            int rigCount = resolvedRigs.Length;
            var perClipWinners = new List<StagedClipMatchRow>?[clips.Length];
            int matchDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.Background,
                WorkloadPriority.Background,
                Math.Max(1, Math.Min(Environment.ProcessorCount, 12)));
            var parallelOptions = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = matchDop,
                CancellationToken = cancellationToken
            };

            (int[] Counts, int[] Touched) ScoreClip(int ci, (int[] Counts, int[] Touched) scratch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var clip = clips[ci];
                var clipPlayer = playersByFile.GetValueOrDefault(clip.SourceFileId) ?? string.Empty;
                var probes = clip.Probes;
                int probeCount = probes.Length;
                if (probeCount == 0)
                {
                    return scratch;
                }

                var counts = scratch.Counts;
                var touched = scratch.Touched;
                int touchedCount = 0;

                for (int p = 0; p < probeCount; p++)
                {
                    if (!rigsByHash.TryGetValue(probes[p], out var matchingRigs))
                    {
                        continue;
                    }

                    for (int r = 0; r < matchingRigs.Length; r++)
                    {
                        int rigId = matchingRigs[r];
                        if (counts[rigId] == 0)
                        {
                            touched[touchedCount++] = rigId;
                        }
                        counts[rigId]++;
                    }
                }

                if (touchedCount == 0)
                {
                    return scratch;
                }

                int minRequired = probeCount <= 2
                    ? probeCount
                    : probeCount <= 5
                        ? probeCount - 1
                        : Math.Max(3, probeCount / 4);

                Dictionary<StagedRigKey, (int BestScore, int BestMatched)>? deduped = null;
                for (int t = 0; t < touchedCount; t++)
                {
                    int rigId = touched[t];
                    int matched = counts[rigId];
                    counts[rigId] = 0;

                    if (matched < minRequired)
                    {
                        continue;
                    }

                    var rig = resolvedRigs[rigId];
                    if (!rig.IsValidTarget || !string.Equals(clipPlayer, rig.PlayerDirectory ?? string.Empty, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    int sameFileBonus = (clip.SourceFileId >= 0
                        && (clip.SourceFileId == rig.AvatarSourceFileId || clip.SourceFileId == rig.MeshSourceFileId))
                        ? 50
                        : 0;
                    int score = ((matched * 1000) / Math.Max(1, probeCount))
                        + (matched * 100)
                        + rig.StaticBonus
                        + sameFileBonus;

                    deduped ??= new Dictionary<StagedRigKey, (int, int)>();
                    var resolvedKey = new StagedRigKey(rig.AvatarId, rig.AnimatorId, rig.MeshId, rig.GroupId);
                    if (deduped.TryGetValue(resolvedKey, out var prev))
                    {
                        deduped[resolvedKey] = (Math.Max(prev.BestScore, score), Math.Max(prev.BestMatched, matched));
                    }
                    else
                    {
                        deduped[resolvedKey] = (score, matched);
                    }
                }

                if (deduped == null || deduped.Count == 0)
                {
                    return scratch;
                }

                var rows = new List<StagedClipMatchRow>(deduped.Count);
                foreach (var kv in deduped)
                {
                    rows.Add(new StagedClipMatchRow(
                        clip.ClipId,
                        kv.Key.AnimatorId,
                        kv.Key.AvatarId,
                        kv.Key.MeshId,
                        kv.Key.GroupId,
                        kv.Value.BestScore,
                        kv.Value.BestMatched,
                        clip.TotalClipBones));
                }

                rows.Sort(static (a, b) =>
                {
                    int cmp = b.Score.CompareTo(a.Score);
                    if (cmp != 0) return cmp;
                    cmp = b.MatchedProbes.CompareTo(a.MatchedProbes);
                    if (cmp != 0) return cmp;
                    cmp = string.Compare(a.AvatarId, b.AvatarId, StringComparison.Ordinal);
                    if (cmp != 0) return cmp;
                    cmp = string.Compare(a.MeshId, b.MeshId, StringComparison.Ordinal);
                    if (cmp != 0) return cmp;
                    return string.Compare(a.GroupId, b.GroupId, StringComparison.Ordinal);
                });

                perClipWinners[ci] = rows;
                return scratch;
            }

            if (matchDop <= 1 || clips.Length <= 1)
            {
                var scratch = (Counts: new int[rigCount], Touched: new int[rigCount]);
                for (int ci = 0; ci < clips.Length; ci++)
                {
                    scratch = ScoreClip(ci, scratch);
                }
            }
            else
            {
                System.Threading.Tasks.Parallel.For(
                    0,
                    clips.Length,
                    parallelOptions,
                    () => (Counts: new int[rigCount], Touched: new int[rigCount]),
                    (ci, _, scratch) => ScoreClip(ci, scratch),
                    _ => { });
            }

            // 6) Bulk upsert winning BoneHashMatch rows into AnimationClipTargets inside the active transaction.
            bool promotedAnyAvatarMatch = false;
            using (var insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = transaction;
                insertCmd.CommandText = @"
                    INSERT INTO AnimationClipTargets (
                        ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                        MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount)
                    VALUES (
                        @projectId, @clipId, @animatorId, @avatarId,
                        @meshId, @groupId, 'BoneHashMatch', @score, @matched, @total)
                    ON CONFLICT(ProjectId, ClipAssetUniqueID, AvatarAssetUniqueID, MeshAssetUniqueID, ModelGroupId, AnimatorAssetUniqueID, RelationKind)
                    DO UPDATE SET
                        MatchScore = MAX(AnimationClipTargets.MatchScore, excluded.MatchScore),
                        MatchedBoneCount = MAX(AnimationClipTargets.MatchedBoneCount, excluded.MatchedBoneCount),
                        TotalClipBoneCount = MAX(AnimationClipTargets.TotalClipBoneCount, excluded.TotalClipBoneCount);";
                var pProjectId = insertCmd.Parameters.Add("@projectId", SqliteType.Integer);
                var pClipId = insertCmd.Parameters.Add("@clipId", SqliteType.Text);
                var pAnimatorId = insertCmd.Parameters.Add("@animatorId", SqliteType.Text);
                var pAvatarId = insertCmd.Parameters.Add("@avatarId", SqliteType.Text);
                var pMeshId = insertCmd.Parameters.Add("@meshId", SqliteType.Text);
                var pGroupId = insertCmd.Parameters.Add("@groupId", SqliteType.Text);
                var pScore = insertCmd.Parameters.Add("@score", SqliteType.Integer);
                var pMatched = insertCmd.Parameters.Add("@matched", SqliteType.Integer);
                var pTotal = insertCmd.Parameters.Add("@total", SqliteType.Integer);
                pProjectId.Value = projectId;
                insertCmd.Prepare();

                for (int ci = 0; ci < perClipWinners.Length; ci++)
                {
                    var rows = perClipWinners[ci];
                    if (rows == null)
                    {
                        continue;
                    }

                    for (int r = 0; r < rows.Count; r++)
                    {
                        var row = rows[r];
                        if (!string.IsNullOrEmpty(row.AvatarId))
                        {
                            promotedAnyAvatarMatch = true;
                        }

                        pClipId.Value = row.ClipId;
                        pAnimatorId.Value = row.AnimatorId;
                        pAvatarId.Value = row.AvatarId;
                        pMeshId.Value = row.MeshId;
                        pGroupId.Value = row.GroupId;
                        pScore.Value = row.Score;
                        pMatched.Value = row.MatchedProbes;
                        pTotal.Value = row.TotalClipBones;
                        insertCmd.ExecuteNonQuery();
                    }
                }
            }

            return promotedAnyAvatarMatch;
        }

        // --- Non-blocking Lazy Semantic Backfill & Background Writer ---

        internal void EnqueueLazySemanticUpsert(string folderPath, string signature, SemanticAssetRelations? delta)
        {
            if (Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _bgWriterDraining) != 0
                || Volatile.Read(ref _bgWriterStopped) != 0
                || delta == null
                || !delta.HasRelations
                || string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature))
            {
                return;
            }

            var key = $"{NormalizeProjectPathForCache(folderPath)}\u001f{signature}";
            PendingLazySemanticWrite? pressureFlushWork = null;
            lock (_bgWriteLock)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || Volatile.Read(ref _bgWriterDraining) != 0
                    || Volatile.Read(ref _bgWriterStopped) != 0)
                {
                    return;
                }

                if (_pendingLazySemanticWritesByKey.TryGetValue(key, out var existing))
                {
                    existing.Delta.Merge(delta);
                }
                else
                {
                    var merged = new SemanticAssetRelations();
                    merged.Merge(delta);
                    var entry = new PendingLazySemanticWrite(key, folderPath, signature, merged);
                    _pendingLazySemanticWrites.Enqueue(entry);
                    _pendingLazySemanticWritesByKey[key] = entry;
                }

                var budgetBytes = ComputeBackgroundQueueMemoryBudgetBytes();
                var lazyQueueBytes = EstimateLazyQueueBytesLocked();
                if ((lazyQueueBytes >= budgetBytes || (IsMemoryPressuredForLazyQueue() && lazyQueueBytes >= Math.Max(1024L * 1024L, budgetBytes / 4)))
                    && _pendingLazySemanticWrites.Count > 0)
                {
                    var head = _pendingLazySemanticWrites.Dequeue();
                    if (_pendingLazySemanticWritesByKey.Remove(head.Key, out var latest))
                    {
                        pressureFlushWork = latest;
                    }
                }

                Interlocked.Exchange(ref _pendingLazySemanticWriteCount, _pendingLazySemanticWritesByKey.Count);
                EnsureBackgroundWriterRunningLocked();
            }

            if (pressureFlushWork != null)
            {
                var flushed = TryUpsertMaterialAndMeshCache(
                    pressureFlushWork.FolderPath,
                    pressureFlushWork.Signature,
                    pressureFlushWork.Delta,
                    waitForLock: false,
                    ensureInitialized: false);
                if (!flushed)
                {
                    lock (_bgWriteLock)
                    {
                        if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _bgWriterStopped) == 0)
                        {
                            if (_pendingLazySemanticWritesByKey.TryGetValue(pressureFlushWork.Key, out var newer))
                            {
                                var combined = new SemanticAssetRelations();
                                combined.Merge(pressureFlushWork.Delta);
                                combined.Merge(newer.Delta);
                                _pendingLazySemanticWritesByKey[pressureFlushWork.Key] =
                                    new PendingLazySemanticWrite(pressureFlushWork.Key, pressureFlushWork.FolderPath, pressureFlushWork.Signature, combined);
                            }
                            else
                            {
                                _pendingLazySemanticWrites.Enqueue(pressureFlushWork);
                                _pendingLazySemanticWritesByKey[pressureFlushWork.Key] = pressureFlushWork;
                            }

                            Interlocked.Exchange(ref _pendingLazySemanticWriteCount, _pendingLazySemanticWritesByKey.Count);
                            EnsureBackgroundWriterRunningLocked();
                        }
                    }
                }
            }
        }

        private bool IsDrainingWithoutDiscard()
            => Volatile.Read(ref _bgWriterDraining) != 0
               && Volatile.Read(ref _bgWriterDiscard) == 0;

        private bool ShouldYieldToCallingThreadDrain(bool allowWhenStopping)
            => !allowWhenStopping
               && Volatile.Read(ref _bgWriterStopped) != 0
               && IsDrainingWithoutDiscard();

        private void RequeueForCallingThreadDrain(
            PendingLazySemanticWrite? semanticWork,
            PendingPreviewCacheWrite? previewWork)
        {
            if (previewWork != null)
            {
                lock (_bgWriteLock)
                {
                    if (!_pendingPreviewCacheWritesByKey.ContainsKey(previewWork.Key))
                    {
                        _pendingPreviewCacheWrites.Enqueue(previewWork);
                        _pendingPreviewCacheWritesByKey[previewWork.Key] = previewWork;
                        Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                        if (previewWork.PayloadBytes != null)
                        {
                            Interlocked.Add(ref _pendingPreviewQueuedBytes, previewWork.PayloadBytes.LongLength);
                        }
                    }
                    else
                    {
                        TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                    }
                }
            }
            else if (semanticWork != null)
            {
                lock (_bgWriteLock)
                {
                    if (!_pendingLazySemanticWritesByKey.TryGetValue(semanticWork.Key, out var newer))
                    {
                        _pendingLazySemanticWrites.Enqueue(semanticWork);
                        _pendingLazySemanticWritesByKey[semanticWork.Key] = semanticWork;
                        Interlocked.Exchange(ref _pendingLazySemanticWriteCount, _pendingLazySemanticWritesByKey.Count);
                    }
                    else
                    {
                        var combined = new SemanticAssetRelations();
                        combined.Merge(semanticWork.Delta);
                        combined.Merge(newer.Delta);
                        _pendingLazySemanticWritesByKey[semanticWork.Key] =
                            new PendingLazySemanticWrite(semanticWork.Key, semanticWork.FolderPath, semanticWork.Signature, combined);
                    }
                }
            }
        }

        internal bool TryUpsertMaterialAndMeshCache(
            string folderPath,
            string signature,
            SemanticAssetRelations? delta,
            bool waitForLock = true,
            CancellationToken cancellationToken = default,
            bool ensureInitialized = true,
            bool allowWhenStopping = false)
        {
            if (ShouldYieldToCallingThreadDrain(allowWhenStopping))
            {
                return false;
            }

            if (Volatile.Read(ref _disposed) != 0
                || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                || cancellationToken.IsCancellationRequested
                || delta == null
                || !delta.HasRelations
                || string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            var dbPath = GetDbPath(folderPath);
            if (ensureInitialized)
            {
                EnsureInitialized(folderPath);
            }
            else if (!IsDatabaseInitializedTracked(dbPath) || !File.Exists(dbPath))
            {
                return true;
            }

            if (Volatile.Read(ref _disposed) != 0
                || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                || cancellationToken.IsCancellationRequested)
            {
                if (!allowWhenStopping && IsDrainingWithoutDiscard())
                {
                    return false;
                }

                return true;
            }
            IDisposable? writeLease = null;
            try
            {
                writeLease = TryAcquireDbWriteLockCore(
                    dbPath,
                    waitForLock ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
                    cancellationToken);
                if (writeLease == null)
                {
                    return false;
                }

                using var conn = CreateConnectionByDbPath(dbPath);
                using var transaction = conn.BeginTransaction();
                var projectId = FindProjectId(conn, transaction, folderPath, signature, _caseSensitivePaths);
                if (projectId == null)
                {
                    return true;
                }

                var pid = projectId.Value;
                if (delta.SourceFiles.Count > 0)
                {
                    InsertSemanticSourceFiles(conn, transaction, pid, delta.SourceFiles);
                }

                if (delta.AssetEdges.Count > 0)
                {
                    var edgeSourceIds = LoadAssetSourceFileIdsForEdges(conn, transaction, pid, delta.AssetEdges);
                    InsertAssetEdges(conn, transaction, pid, delta.AssetEdges, 0, delta.AssetEdges.Count, edgeSourceIds);
                }

                if (delta.MeshRenderers.Count > 0)
                {
                    InsertMeshRenderers(conn, transaction, pid, delta.MeshRenderers, 0, delta.MeshRenderers.Count);
                }

                if (delta.MeshMaterials.Count > 0)
                {
                    InsertMeshMaterials(conn, transaction, pid, delta.MeshMaterials, 0, delta.MeshMaterials.Count);
                }

                if (delta.MaterialTextures.Count > 0)
                {
                    InsertMaterialTextures(conn, transaction, pid, delta.MaterialTextures, 0, delta.MaterialTextures.Count);
                }

                if (delta.MaterialCaches.Count > 0)
                {
                    InsertMaterialCaches(conn, transaction, pid, delta.MaterialCaches, 0, delta.MaterialCaches.Count);
                }

                if (delta.CompositeAssets.Count > 0)
                {
                    InsertCompositeAssets(conn, transaction, pid, delta.CompositeAssets, 0, delta.CompositeAssets.Count);
                }

                if (delta.CompositeAssetParts.Count > 0)
                {
                    InsertCompositeAssetParts(conn, transaction, pid, delta.CompositeAssetParts, 0, delta.CompositeAssetParts.Count);
                }

                if (delta.AnimationClipTargets.Count > 0)
                {
                    UpsertDirectAnimationClipTargets(conn, transaction, pid, delta.AnimationClipTargets);
                }

                // Refresh MeshMaterialResolvedCache ONLY for affected meshes and propagate newly resolved MaterialCache
                // entries into any already-cached meshes via idx_mesh_mat_resolved_material (O(1) indexed update!).
                var affectedMeshIds = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < delta.MeshMaterials.Count; i++)
                {
                    var mid = delta.MeshMaterials[i].MeshAssetId;
                    if (!string.IsNullOrEmpty(mid))
                    {
                        affectedMeshIds.Add(mid);
                    }
                }

                var affectedMaterialIds = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < delta.MaterialCaches.Count; i++)
                {
                    var matId = delta.MaterialCaches[i].MaterialAssetId;
                    if (!string.IsNullOrEmpty(matId))
                    {
                        affectedMaterialIds.Add(matId);
                    }
                }
                for (var i = 0; i < delta.MaterialTextures.Count; i++)
                {
                    var matId = delta.MaterialTextures[i].MaterialAssetId;
                    if (!string.IsNullOrEmpty(matId))
                    {
                        affectedMaterialIds.Add(matId);
                    }
                }

                if (affectedMaterialIds.Count > 0)
                {
                    RefreshMaterialCacheFromTexturesForMaterials(conn, transaction, pid, affectedMaterialIds);
                    PropagateMaterialCacheToResolvedMeshes(conn, transaction, pid, affectedMaterialIds);
                }

                if (affectedMeshIds.Count > 0)
                {
                    RefreshResolvedMeshMaterialCacheForMeshes(conn, transaction, pid, affectedMeshIds);
                }

                IncrementCommitGeneration(conn, transaction);
                transaction.Commit();
                NotifyDatabaseMutated(dbPath);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to lazily upsert semantic cache entries: {ex.Message}");
                return true;
            }
            finally
            {
                writeLease?.Dispose();
            }
        }

        private static void UpsertDirectAnimationClipTargets(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticAnimationClipTargetRelation> targets)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO AnimationClipTargets (
                    ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                    MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount)
                VALUES (
                    @projectId, @clipId, @animatorId, @avatarId,
                    @meshId, @groupId, @relationKind, @matchScore, @matchedBones, @totalClipBones)
                ON CONFLICT(ProjectId, ClipAssetUniqueID, AvatarAssetUniqueID, MeshAssetUniqueID, ModelGroupId, AnimatorAssetUniqueID, RelationKind)
                DO UPDATE SET
                    MatchScore = MAX(AnimationClipTargets.MatchScore, excluded.MatchScore),
                    MatchedBoneCount = MAX(AnimationClipTargets.MatchedBoneCount, excluded.MatchedBoneCount),
                    TotalClipBoneCount = MAX(AnimationClipTargets.TotalClipBoneCount, excluded.TotalClipBoneCount);";

            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pClipId = cmd.Parameters.Add("@clipId", SqliteType.Text);
            var pAnimatorId = cmd.Parameters.Add("@animatorId", SqliteType.Text);
            var pAvatarId = cmd.Parameters.Add("@avatarId", SqliteType.Text);
            var pMeshId = cmd.Parameters.Add("@meshId", SqliteType.Text);
            var pGroupId = cmd.Parameters.Add("@groupId", SqliteType.Text);
            var pRelationKind = cmd.Parameters.Add("@relationKind", SqliteType.Text);
            var pMatchScore = cmd.Parameters.Add("@matchScore", SqliteType.Integer);
            var pMatchedBones = cmd.Parameters.Add("@matchedBones", SqliteType.Integer);
            var pTotalClipBones = cmd.Parameters.Add("@totalClipBones", SqliteType.Integer);
            cmd.Prepare();

            pProjectId.Value = projectId;
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                if (string.IsNullOrEmpty(target.ClipAssetId)
                    || (string.IsNullOrEmpty(target.AvatarAssetId)
                        && string.IsNullOrEmpty(target.MeshAssetId)
                        && string.IsNullOrEmpty(target.ModelGroupId)))
                {
                    continue;
                }

                pClipId.Value = target.ClipAssetId;
                pAnimatorId.Value = target.AnimatorAssetId;
                pAvatarId.Value = target.AvatarAssetId;
                pMeshId.Value = target.MeshAssetId;
                pGroupId.Value = target.ModelGroupId;
                pRelationKind.Value = target.RelationKind;
                pMatchScore.Value = target.MatchScore;
                pMatchedBones.Value = target.MatchedBoneCount;
                pTotalClipBones.Value = target.TotalClipBoneCount;
                cmd.ExecuteNonQuery();
            }
        }

        private static void RefreshMaterialCacheFromTexturesForMaterials(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IEnumerable<string> materialIds)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                WITH RankedMainTex AS (
                    SELECT
                        mt.TextureAssetUniqueID,
                        mt.SlotName,
                        mt.PreviewMaterialAssetUniqueID,
                        mt.ResolutionSource,
                        ROW_NUMBER() OVER (
                            ORDER BY
                                mt.IsMainTexture DESC,
                                CASE mt.SlotName
                                    WHEN '_BaseMap' THEN 0
                                    WHEN '_MainTex' THEN 1
                                    WHEN 'texture' THEN 2
                                    WHEN 'Texture' THEN 3
                                    WHEN '_Texture' THEN 4
                                    WHEN '_BaseColorMap' THEN 5
                                    WHEN '_BaseColorTexture' THEN 6
                                    WHEN '_Diffuse' THEN 7
                                    WHEN '_AlbedoMap' THEN 8
                                    WHEN '_Albedo' THEN 9
                                    ELSE 20
                                END,
                                mt.SlotIndex ASC,
                                mt.TextureAssetUniqueID ASC
                        ) AS RowNum
                    FROM MaterialTextures mt
                    WHERE mt.ProjectId = @projectId
                      AND mt.MaterialAssetUniqueID = @materialId
                      AND mt.TextureAssetUniqueID <> ''
                )
                INSERT INTO MaterialCache (
                    ProjectId, MaterialAssetUniqueID, MaterialName, ParentMaterialAssetUniqueID,
                    MainTextureAssetUniqueID, MainTextureSlotName,
                    BaseColorR, BaseColorG, BaseColorB, BaseColorA,
                    ShaderName, TextureSlotCount, ResolutionSource)
                SELECT
                    @projectId,
                    @materialId,
                    COALESCE((SELECT Name FROM Assets WHERE ProjectId = @projectId AND UniqueID = @materialId LIMIT 1), ''),
                    CASE WHEN COALESCE(rmt.PreviewMaterialAssetUniqueID, '') <> '' AND rmt.PreviewMaterialAssetUniqueID <> @materialId
                         THEN rmt.PreviewMaterialAssetUniqueID ELSE '' END,
                    COALESCE(rmt.TextureAssetUniqueID, ''),
                    COALESCE(rmt.SlotName, ''),
                    1.0, 1.0, 1.0, 1.0,
                    '',
                    (SELECT COUNT(*) FROM MaterialTextures WHERE ProjectId = @projectId AND MaterialAssetUniqueID = @materialId),
                    COALESCE(NULLIF(rmt.ResolutionSource, ''), 'lazy_backfill')
                FROM RankedMainTex rmt
                WHERE rmt.RowNum = 1
                ON CONFLICT(ProjectId, MaterialAssetUniqueID)
                DO UPDATE SET
                    MaterialName = CASE WHEN MaterialCache.MaterialName = '' THEN excluded.MaterialName ELSE MaterialCache.MaterialName END,
                    ParentMaterialAssetUniqueID = CASE WHEN MaterialCache.ParentMaterialAssetUniqueID = '' THEN excluded.ParentMaterialAssetUniqueID ELSE MaterialCache.ParentMaterialAssetUniqueID END,
                    MainTextureAssetUniqueID = CASE WHEN excluded.MainTextureAssetUniqueID <> '' THEN excluded.MainTextureAssetUniqueID ELSE MaterialCache.MainTextureAssetUniqueID END,
                    MainTextureSlotName = CASE WHEN excluded.MainTextureSlotName <> '' THEN excluded.MainTextureSlotName ELSE MaterialCache.MainTextureSlotName END,
                    TextureSlotCount = MAX(MaterialCache.TextureSlotCount, excluded.TextureSlotCount);";
            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMaterialId = cmd.Parameters.Add("@materialId", SqliteType.Text);
            cmd.Prepare();
            pProjectId.Value = projectId;

            foreach (var materialId in materialIds)
            {
                pMaterialId.Value = materialId;
                cmd.ExecuteNonQuery();
            }
        }

        private static void PropagateMaterialCacheToResolvedMeshes(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IEnumerable<string> materialIds)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                UPDATE MeshMaterialResolvedCache AS target
                SET
                    MaterialName = COALESCE(NULLIF(mc.MaterialName, ''), target.MaterialName),
                    MainTextureAssetUniqueID = COALESCE(NULLIF(mc.MainTextureAssetUniqueID, ''), target.MainTextureAssetUniqueID),
                    MainTextureSlotName = COALESCE(NULLIF(mc.MainTextureSlotName, ''), target.MainTextureSlotName),
                    BaseColorR = COALESCE(mc.BaseColorR, target.BaseColorR),
                    BaseColorG = COALESCE(mc.BaseColorG, target.BaseColorG),
                    BaseColorB = COALESCE(mc.BaseColorB, target.BaseColorB),
                    BaseColorA = COALESCE(mc.BaseColorA, target.BaseColorA)
                FROM MaterialCache AS mc
                WHERE target.ProjectId = @projectId
                  AND target.MaterialAssetUniqueID = @materialId
                  AND mc.ProjectId = @projectId
                  AND mc.MaterialAssetUniqueID = @materialId;";
            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMaterialId = cmd.Parameters.Add("@materialId", SqliteType.Text);
            cmd.Prepare();
            pProjectId.Value = projectId;

            foreach (var materialId in materialIds)
            {
                pMaterialId.Value = materialId;
                cmd.ExecuteNonQuery();
            }
        }

        private static void RefreshResolvedMeshMaterialCacheForMeshes(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IEnumerable<string> meshIds)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                WITH MeshSource AS (
                    SELECT SourceFileId
                    FROM Assets
                    WHERE ProjectId = @projectId
                      AND UniqueID = @meshAssetId
                    LIMIT 1
                ),
                CandidateMaterials AS (
                    SELECT DISTINCT MaterialAssetUniqueID
                    FROM MeshMaterials
                    WHERE ProjectId = @projectId
                      AND MeshAssetUniqueID = @meshAssetId
                      AND MaterialAssetUniqueID <> ''
                ),
                MaterialStats AS (
                    SELECT
                        c.MaterialAssetUniqueID,
                        MAX(CASE WHEN (mt.TextureAssetUniqueID <> '' AND mt.IsMainTexture <> 0) OR COALESCE(mc.MainTextureAssetUniqueID, '') <> '' THEN 1 ELSE 0 END) AS HasMainTexture,
                        MAX(CASE WHEN mt.TextureAssetUniqueID <> '' OR COALESCE(mc.MainTextureAssetUniqueID, '') <> '' THEN 1 ELSE 0 END) AS HasTexture
                    FROM CandidateMaterials c
                    LEFT JOIN MaterialTextures mt
                      ON mt.ProjectId = @projectId
                     AND mt.MaterialAssetUniqueID = c.MaterialAssetUniqueID
                    LEFT JOIN MaterialCache mc
                      ON mc.ProjectId = @projectId
                     AND mc.MaterialAssetUniqueID = c.MaterialAssetUniqueID
                    GROUP BY c.MaterialAssetUniqueID
                ),
                RendererStats AS (
                    SELECT
                        mm.RendererAssetUniqueID,
                        MAX(CASE WHEN mm.RendererType <> 'Container' THEN 1 ELSE 0 END) AS RendererScore,
                        SUM(CASE WHEN mm.MaterialAssetUniqueID <> '' THEN 1 ELSE 0 END) AS MaterialCount,
                        COUNT(*) AS RelationCount,
                        MAX(mm.MaterialScore) AS MaterialScore,
                        MAX(CASE WHEN materialAsset.SourceFileId IS NOT NULL AND materialAsset.SourceFileId = (SELECT SourceFileId FROM MeshSource) THEN 1 ELSE 0 END) AS SameSourceScore,
                        SUM(COALESCE(ms.HasMainTexture, 0)) AS MainTextureCount,
                        SUM(COALESCE(ms.HasTexture, 0)) AS TextureCount
                    FROM MeshMaterials mm
                    LEFT JOIN Assets materialAsset
                      ON materialAsset.ProjectId = mm.ProjectId
                     AND materialAsset.UniqueID = mm.MaterialAssetUniqueID
                    LEFT JOIN MaterialStats ms
                      ON ms.MaterialAssetUniqueID = mm.MaterialAssetUniqueID
                    WHERE mm.ProjectId = @projectId
                      AND mm.MeshAssetUniqueID = @meshAssetId
                    GROUP BY mm.RendererAssetUniqueID
                ),
                Ranked AS (
                    SELECT
                        mm.MeshAssetUniqueID,
                        mm.SubMeshIndex,
                        mm.MaterialAssetUniqueID,
                        mm.RendererAssetUniqueID,
                        mm.RendererType,
                        COALESCE(NULLIF(mc.MaterialName, ''), matAsset.Name, '') AS MaterialName,
                        COALESCE(mc.MainTextureAssetUniqueID, '') AS MainTextureAssetUniqueID,
                        COALESCE(mc.MainTextureSlotName, '') AS MainTextureSlotName,
                        COALESCE(mc.BaseColorR, 1.0) AS BaseColorR,
                        COALESCE(mc.BaseColorG, 1.0) AS BaseColorG,
                        COALESCE(mc.BaseColorB, 1.0) AS BaseColorB,
                        COALESCE(mc.BaseColorA, 1.0) AS BaseColorA,
                        COALESCE(NULLIF(mc.ResolutionSource, ''), 'lazy_backfill') AS ResolutionSource,
                        ROW_NUMBER() OVER (
                            PARTITION BY mm.SubMeshIndex
                            ORDER BY
                                CASE WHEN mm.MaterialAssetUniqueID <> '' THEN 0 ELSE 1 END,
                                CASE WHEN COALESCE(ms.HasMainTexture, 0) <> 0 THEN 0 ELSE 1 END,
                                CASE WHEN COALESCE(ms.HasTexture, 0) <> 0 THEN 0 ELSE 1 END,
                                COALESCE(rs.RendererScore, 0) DESC,
                                COALESCE(rs.SameSourceScore, 0) DESC,
                                COALESCE(rs.MainTextureCount, 0) DESC,
                                COALESCE(rs.TextureCount, 0) DESC,
                                mm.MaterialScore DESC,
                                COALESCE(rs.MaterialCount, 0) DESC,
                                COALESCE(rs.RelationCount, 0) DESC,
                                mm.MaterialSlotIndex,
                                mm.RendererAssetUniqueID,
                                mm.MaterialAssetUniqueID
                        ) AS RowNum
                    FROM MeshMaterials mm
                    LEFT JOIN RendererStats rs
                      ON rs.RendererAssetUniqueID = mm.RendererAssetUniqueID
                    LEFT JOIN MaterialStats ms
                      ON ms.MaterialAssetUniqueID = mm.MaterialAssetUniqueID
                    LEFT JOIN MaterialCache mc
                      ON mc.ProjectId = mm.ProjectId
                     AND mc.MaterialAssetUniqueID = mm.MaterialAssetUniqueID
                    LEFT JOIN Assets matAsset
                      ON matAsset.ProjectId = mm.ProjectId
                     AND mm.MaterialAssetUniqueID <> ''
                     AND matAsset.UniqueID = mm.MaterialAssetUniqueID
                    WHERE mm.ProjectId = @projectId
                      AND mm.MeshAssetUniqueID = @meshAssetId
                )
                INSERT INTO MeshMaterialResolvedCache (
                    ProjectId, MeshAssetUniqueID, SubMeshIndex, MaterialAssetUniqueID,
                    RendererAssetUniqueID, RendererType, MaterialName,
                    MainTextureAssetUniqueID, MainTextureSlotName,
                    BaseColorR, BaseColorG, BaseColorB, BaseColorA, ResolutionSource)
                SELECT
                    @projectId,
                    r.MeshAssetUniqueID,
                    r.SubMeshIndex,
                    r.MaterialAssetUniqueID,
                    r.RendererAssetUniqueID,
                    r.RendererType,
                    r.MaterialName,
                    r.MainTextureAssetUniqueID,
                    r.MainTextureSlotName,
                    r.BaseColorR,
                    r.BaseColorG,
                    r.BaseColorB,
                    r.BaseColorA,
                    r.ResolutionSource
                FROM Ranked r
                WHERE r.RowNum = 1
                ON CONFLICT(ProjectId, MeshAssetUniqueID, SubMeshIndex)
                DO UPDATE SET
                    MaterialAssetUniqueID = excluded.MaterialAssetUniqueID,
                    RendererAssetUniqueID = excluded.RendererAssetUniqueID,
                    RendererType = excluded.RendererType,
                    MaterialName = excluded.MaterialName,
                    MainTextureAssetUniqueID = excluded.MainTextureAssetUniqueID,
                    MainTextureSlotName = excluded.MainTextureSlotName,
                    BaseColorR = excluded.BaseColorR,
                    BaseColorG = excluded.BaseColorG,
                    BaseColorB = excluded.BaseColorB,
                    BaseColorA = excluded.BaseColorA,
                    ResolutionSource = excluded.ResolutionSource;";
            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pMeshAssetId = cmd.Parameters.Add("@meshAssetId", SqliteType.Text);
            cmd.Prepare();
            pProjectId.Value = projectId;

            foreach (var meshId in meshIds)
            {
                pMeshAssetId.Value = meshId;
                cmd.ExecuteNonQuery();
            }
        }

        private void EnsureBackgroundWriterRunningLocked()
        {
            if (_bgWriterActive
                || Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _bgWriterStopped) != 0
                || _bgWriterCts.IsCancellationRequested)
            {
                return;
            }

            _bgWriterActive = true;
            if (!_bgWriterIdleEventDisposed)
            {
                _bgWriterIdleEvent.Reset();
            }

            var ct = _bgWriterCts.Token;
            _bgWriterTask = Task.Run(() => DrainBackgroundWritesLoopAsync(ct), CancellationToken.None);
            AsyncTaskObserver.Observe(_bgWriterTask, "SQLiteProjectIndexCache.DrainBackgroundWritesLoopAsync");
        }

        private async Task DrainBackgroundWritesLoopAsync(CancellationToken cancellationToken)
        {
            var busyRetries = 0;
            const int maxBusyRetries = 40;
            try
            {
                while (Volatile.Read(ref _disposed) == 0
                    && Volatile.Read(ref _bgWriterStopped) == 0
                    && !cancellationToken.IsCancellationRequested)
                {
                    PendingLazySemanticWrite? semanticWork = null;
                    PendingPreviewCacheWrite? previewWork = null;

                    lock (_bgWriteLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0
                            || Volatile.Read(ref _bgWriterDiscard) != 0
                            || Volatile.Read(ref _bgWriterStopped) != 0
                            || cancellationToken.IsCancellationRequested)
                        {
                            if (Volatile.Read(ref _bgWriterDiscard) != 0)
                            {
                                _pendingLazySemanticWrites.Clear();
                                _pendingLazySemanticWritesByKey.Clear();
                                foreach (var pendingPreview in _pendingPreviewCacheWritesByKey.Values)
                                {
                                    TryDeleteSpilledTempFile(pendingPreview.SpilledTempPath);
                                }
                                _pendingPreviewCacheWrites.Clear();
                                _pendingPreviewCacheWritesByKey.Clear();
                                Interlocked.Exchange(ref _pendingLazySemanticWriteCount, 0);
                                Interlocked.Exchange(ref _pendingPreviewWriteCount, 0);
                                Interlocked.Exchange(ref _pendingPreviewQueuedBytes, 0L);
                            }
                            return;
                        }

                        if (_pendingLazySemanticWrites.Count > 0)
                        {
                            var head = _pendingLazySemanticWrites.Dequeue();
                            if (_pendingLazySemanticWritesByKey.Remove(head.Key, out var latest))
                            {
                                Interlocked.Exchange(ref _pendingLazySemanticWriteCount, _pendingLazySemanticWritesByKey.Count);
                                semanticWork = latest;
                            }
                        }
                        else if (_pendingPreviewCacheWrites.Count > 0)
                        {
                            var head = _pendingPreviewCacheWrites.Dequeue();
                            if (_pendingPreviewCacheWritesByKey.Remove(head.Key, out var latest))
                            {
                                Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                                if (latest.PayloadBytes != null)
                                {
                                    AddPendingPreviewQueuedBytes(-latest.PayloadBytes.LongLength);
                                }
                                if (_pendingPreviewCacheWritesByKey.Count == 0)
                                {
                                    Interlocked.Exchange(ref _pendingPreviewQueuedBytes, 0L);
                                }
                                previewWork = latest;
                            }
                        }
                        else
                        {
                            _bgWriterActive = false;
                            if (!_bgWriterIdleEventDisposed)
                            {
                                _bgWriterIdleEvent.Set();
                            }
                            return;
                        }
                    }

                    bool isDraining = Volatile.Read(ref _bgWriterDraining) != 0;
                    if (Volatile.Read(ref _disposed) != 0
                        || Volatile.Read(ref _bgWriterDiscard) != 0
                        || Volatile.Read(ref _bgWriterStopped) != 0
                        || cancellationToken.IsCancellationRequested)
                    {
                        if (IsDrainingWithoutDiscard())
                        {
                            RequeueForCallingThreadDrain(semanticWork, previewWork);
                        }
                        else if (previewWork != null)
                        {
                            TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                        }
                        return;
                    }

                    if (semanticWork != null)
                    {
                        var completed = TryUpsertMaterialAndMeshCache(
                            semanticWork.FolderPath,
                            semanticWork.Signature,
                            semanticWork.Delta,
                            waitForLock: isDraining,
                            cancellationToken: cancellationToken,
                            ensureInitialized: false,
                            allowWhenStopping: false);
                        if (!completed)
                        {
                            if (!isDraining)
                            {
                                if (IsDrainingWithoutDiscard())
                                {
                                    RequeueForCallingThreadDrain(semanticWork, previewWork: null);
                                    if (Volatile.Read(ref _bgWriterStopped) != 0 || cancellationToken.IsCancellationRequested)
                                    {
                                        return;
                                    }

                                    busyRetries = 0;
                                    continue;
                                }

                                busyRetries++;
                                var requeued = false;
                                if (busyRetries < maxBusyRetries
                                    && Volatile.Read(ref _disposed) == 0
                                    && Volatile.Read(ref _bgWriterStopped) == 0
                                    && !cancellationToken.IsCancellationRequested)
                                {
                                    lock (_bgWriteLock)
                                    {
                                        if (Volatile.Read(ref _disposed) == 0
                                            && Volatile.Read(ref _bgWriterStopped) == 0
                                            && !cancellationToken.IsCancellationRequested)
                                        {
                                            if (!_pendingLazySemanticWritesByKey.TryGetValue(semanticWork.Key, out var newer))
                                            {
                                                _pendingLazySemanticWrites.Enqueue(semanticWork);
                                                _pendingLazySemanticWritesByKey[semanticWork.Key] = semanticWork;
                                                Interlocked.Exchange(ref _pendingLazySemanticWriteCount, _pendingLazySemanticWritesByKey.Count);
                                            }
                                            else
                                            {
                                                var combined = new SemanticAssetRelations();
                                                combined.Merge(semanticWork.Delta);
                                                combined.Merge(newer.Delta);
                                                _pendingLazySemanticWritesByKey[semanticWork.Key] =
                                                    new PendingLazySemanticWrite(semanticWork.Key, semanticWork.FolderPath, semanticWork.Signature, combined);
                                            }
                                            requeued = true;
                                        }
                                    }

                                    if (requeued)
                                    {
                                        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                                        continue;
                                    }
                                }

                                if (!requeued && IsDrainingWithoutDiscard())
                                {
                                    RequeueForCallingThreadDrain(semanticWork, previewWork: null);
                                    if (Volatile.Read(ref _bgWriterStopped) != 0 || cancellationToken.IsCancellationRequested)
                                    {
                                        return;
                                    }

                                    busyRetries = 0;
                                    continue;
                                }
                            }
                            else
                            {
                                var stoppedOrCanceled = Volatile.Read(ref _bgWriterStopped) != 0 || cancellationToken.IsCancellationRequested;
                                if (stoppedOrCanceled && IsDrainingWithoutDiscard())
                                {
                                    RequeueForCallingThreadDrain(semanticWork, previewWork: null);
                                    return;
                                }

                                if (Volatile.Read(ref _disposed) == 0 && !stoppedOrCanceled)
                                {
                                    Logger.Warning($"Dropping semantic cache write during shutdown drain after waiting for write lock: {semanticWork.FolderPath}");
                                }
                                busyRetries = 0;
                                continue;
                            }
                        }
                        else
                        {
                            busyRetries = 0;
                        }
                    }
                    else if (previewWork != null)
                    {
                        var previewDbPath = GetDbPath(previewWork.FolderPath);
                        if (!IsDatabaseInitializedTracked(previewDbPath) || !File.Exists(previewDbPath))
                        {
                            TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                            busyRetries = 0;
                            continue;
                        }

                        var completed = TrySavePreviewCachePayloadNonBlocking(
                            previewWork,
                            waitForLock: isDraining,
                            cancellationToken: cancellationToken,
                            allowWhenStopping: false);
                        if (!completed)
                        {
                            if (!isDraining)
                            {
                                if (IsDrainingWithoutDiscard())
                                {
                                    RequeueForCallingThreadDrain(semanticWork: null, previewWork: previewWork);
                                    if (Volatile.Read(ref _bgWriterStopped) != 0 || cancellationToken.IsCancellationRequested)
                                    {
                                        return;
                                    }

                                    busyRetries = 0;
                                    continue;
                                }

                                busyRetries++;
                                var requeued = false;
                                if (busyRetries < maxBusyRetries
                                    && Volatile.Read(ref _disposed) == 0
                                    && Volatile.Read(ref _bgWriterStopped) == 0
                                    && !cancellationToken.IsCancellationRequested)
                                {
                                    lock (_bgWriteLock)
                                    {
                                        if (Volatile.Read(ref _disposed) == 0
                                            && Volatile.Read(ref _bgWriterStopped) == 0
                                            && !cancellationToken.IsCancellationRequested
                                            && !_pendingPreviewCacheWritesByKey.ContainsKey(previewWork.Key))
                                        {
                                            _pendingPreviewCacheWrites.Enqueue(previewWork);
                                            _pendingPreviewCacheWritesByKey[previewWork.Key] = previewWork;
                                            Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                                            if (previewWork.PayloadBytes != null)
                                            {
                                                Interlocked.Add(ref _pendingPreviewQueuedBytes, previewWork.PayloadBytes.LongLength);
                                            }
                                            requeued = true;
                                        }
                                    }

                                    if (requeued)
                                    {
                                        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                                        continue;
                                    }
                                }

                                if (!requeued)
                                {
                                    if (IsDrainingWithoutDiscard())
                                    {
                                        RequeueForCallingThreadDrain(semanticWork: null, previewWork: previewWork);
                                        if (Volatile.Read(ref _bgWriterStopped) != 0 || cancellationToken.IsCancellationRequested)
                                        {
                                            return;
                                        }

                                        busyRetries = 0;
                                        continue;
                                    }

                                    TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                                }
                            }
                            else
                            {
                                var stoppedOrCanceled = Volatile.Read(ref _bgWriterStopped) != 0 || cancellationToken.IsCancellationRequested;
                                if (stoppedOrCanceled && IsDrainingWithoutDiscard())
                                {
                                    RequeueForCallingThreadDrain(semanticWork: null, previewWork: previewWork);
                                    return;
                                }

                                TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                                if (Volatile.Read(ref _disposed) == 0 && !stoppedOrCanceled)
                                {
                                    Logger.Warning($"Dropping preview cache write during shutdown drain after waiting for write lock: {previewWork.AssetUniqueId}");
                                }
                                busyRetries = 0;
                                continue;
                            }
                        }
                        else
                        {
                            busyRetries = 0;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Background SQLite cache writer stopped: {ex.Message}");
            }
            finally
            {
                lock (_bgWriteLock)
                {
                    _bgWriterActive = false;
                    if (!_bgWriterIdleEventDisposed)
                    {
                        _bgWriterIdleEvent.Set();
                    }
                }
            }
        }

        private void DrainQueuedBackgroundWritesOnCallingThread()
        {
            while (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _bgWriterDiscard) == 0)
            {
                PendingLazySemanticWrite? semanticWork = null;
                PendingPreviewCacheWrite? previewWork = null;
                lock (_bgWriteLock)
                {
                    if (_pendingLazySemanticWrites.Count > 0)
                    {
                        var head = _pendingLazySemanticWrites.Dequeue();
                        if (_pendingLazySemanticWritesByKey.Remove(head.Key, out var latest))
                        {
                            Interlocked.Exchange(ref _pendingLazySemanticWriteCount, _pendingLazySemanticWritesByKey.Count);
                            semanticWork = latest;
                        }
                    }
                    else if (_pendingPreviewCacheWrites.Count > 0)
                    {
                        var head = _pendingPreviewCacheWrites.Dequeue();
                        if (_pendingPreviewCacheWritesByKey.Remove(head.Key, out var latest))
                        {
                            Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                            if (latest.PayloadBytes != null)
                            {
                                AddPendingPreviewQueuedBytes(-latest.PayloadBytes.LongLength);
                            }
                            if (_pendingPreviewCacheWritesByKey.Count == 0)
                            {
                                Interlocked.Exchange(ref _pendingPreviewQueuedBytes, 0L);
                            }
                            previewWork = latest;
                        }
                    }
                    else
                    {
                        return;
                    }
                }

                if (semanticWork != null)
                {
                    _ = TryUpsertMaterialAndMeshCache(
                        semanticWork.FolderPath,
                        semanticWork.Signature,
                        semanticWork.Delta,
                        waitForLock: true,
                        cancellationToken: CancellationToken.None,
                        ensureInitialized: false,
                        allowWhenStopping: true);
                }
                else if (previewWork != null)
                {
                    var previewDbPath = GetDbPath(previewWork.FolderPath);
                    if (!IsDatabaseInitializedTracked(previewDbPath) || !File.Exists(previewDbPath))
                    {
                        TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                        continue;
                    }

                    if (!TrySavePreviewCachePayloadNonBlocking(
                        previewWork,
                        waitForLock: true,
                        cancellationToken: CancellationToken.None,
                        allowWhenStopping: true))
                    {
                        TryDeleteSpilledTempFile(previewWork.SpilledTempPath);
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            Logger.Warning($"Dropping preview cache write during shutdown drain after waiting for write lock: {previewWork.AssetUniqueId}");
                        }
                    }
                }
            }
        }

        private static readonly object s_boxedZeroInt = 0;
        private static readonly object s_boxedOneInt = 1;
        private static readonly Lazy<object[]> s_boxedSmallInts = new(CreateBoxedSmallIntCache);

        private static object[] CreateBoxedSmallIntCache()
        {
            var cache = new object[66];
            for (var i = 0; i < cache.Length; i++)
            {
                cache[i] = i - 1;
            }

            return cache;
        }

        private static object BoxBoolInt(bool value) => value ? s_boxedOneInt : s_boxedZeroInt;

        private static object BoxSmallInt(int value)
        {
            var cache = s_boxedSmallInts.Value;
            var idx = value + 1;
            return (uint)idx < (uint)cache.Length ? cache[idx] : value;
        }

        private static void PopulateTempTextIdTable(
            SqliteConnection conn,
            SqliteTransaction transaction,
            string tempTableName,
            IEnumerable<string> ids)
        {
            using (var setupCmd = conn.CreateCommand())
            {
                setupCmd.Transaction = transaction;
                setupCmd.CommandText = $@"
                    CREATE TEMP TABLE IF NOT EXISTS {tempTableName} (Id TEXT PRIMARY KEY) WITHOUT ROWID;
                    DELETE FROM temp.{tempTableName};";
                setupCmd.ExecuteNonQuery();
            }

            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = $"INSERT OR IGNORE INTO temp.{tempTableName} (Id) VALUES (@id);";
            var pId = insertCmd.Parameters.Add("@id", SqliteType.Text);
            insertCmd.Prepare();
            foreach (var id in ids)
            {
                if (!string.IsNullOrEmpty(id))
                {
                    pId.Value = id;
                    insertCmd.ExecuteNonQuery();
                }
            }
        }

        private static bool IsMemoryPressuredForLazyQueue()
        {
            var memInfo = GC.GetGCMemoryInfo();
            return memInfo.HighMemoryLoadThresholdBytes > 0
                && memInfo.MemoryLoadBytes >= (long)(memInfo.HighMemoryLoadThresholdBytes * 0.85);
        }

        private long EstimateLazyQueueBytesLocked()
        {
            long estimatedRows = 0;
            foreach (var entry in _pendingLazySemanticWritesByKey.Values)
            {
                var d = entry.Delta;
                estimatedRows += d.SourceFiles.Count
                    + d.AssetEdges.Count
                    + d.ModelGroups.Count
                    + d.ModelGroupMeshes.Count
                    + d.MeshRenderers.Count
                    + d.MeshMaterials.Count
                    + d.MaterialTextures.Count
                    + d.MaterialCaches.Count
                    + d.CompositeAssets.Count
                    + d.CompositeAssetParts.Count
                    + d.AnimationClipTargets.Count
                    + d.RigBoneHashes.Count
                    + d.ClipBoneHashes.Count;
            }

            return estimatedRows * 256L;
        }

        private static Dictionary<string, long> LoadAssetSourceFileIdsForEdges(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SemanticAssetEdgeRelation> edges)
        {
            var needed = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < edges.Count; i++)
            {
                var edge = edges[i];
                if (!string.IsNullOrEmpty(edge.SourceAssetId))
                {
                    needed.Add(edge.SourceAssetId);
                }

                if (!string.IsNullOrEmpty(edge.TargetAssetId))
                {
                    needed.Add(edge.TargetAssetId);
                }
            }

            var result = new Dictionary<string, long>(needed.Count, StringComparer.Ordinal);
            if (needed.Count == 0)
            {
                return result;
            }

            var idList = new List<string>(needed);
            const int chunkSize = 400;
            for (var offset = 0; offset < idList.Count; offset += chunkSize)
            {
                var count = Math.Min(chunkSize, idList.Count - offset);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                var placeholders = new string[count];
                cmd.Parameters.AddWithValue("@projectId", projectId);
                for (var i = 0; i < count; i++)
                {
                    var paramName = $"@u{i}";
                    placeholders[i] = paramName;
                    cmd.Parameters.AddWithValue(paramName, idList[offset + i]);
                }

                cmd.CommandText = $@"
                    SELECT UniqueID, SourceFileId
                    FROM Assets
                    WHERE ProjectId = @projectId
                      AND UniqueID IN ({string.Join(", ", placeholders)})
                      AND SourceFileId IS NOT NULL;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result[reader.GetString(0)] = reader.GetInt64(1);
                }
            }

            return result;
        }
    }
}
