using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using SkiaSharp;

namespace AssetStudio.Modding
{
    public sealed class ProjectLoadingService
    {
        public const int AssetPreloadWindowSize = 50;
        public const long DefaultMaxPreloadWindowBytes = 64L * 1024 * 1024;
        public const long DefaultMaxSinglePreloadItemBytes = 16L * 1024 * 1024;
        public const int ParallelFbxContainerThreshold = 8192;

        public delegate bool PreviewImageLimiter(ref SKBitmap image, int maxDimension);

        public static ParallelOptions CreateStructureBuildParallelOptions() =>
            ProjectAssetItems.CreateStructureBuildParallelOptions();

        public static bool IsLazyExportableType(ClassIDType type) =>
            ProjectAssetItems.IsLazyExportableType(type);

        public static IEnumerable<(AssetHandle Handle, int Ordinal)> EnumerateAssetHandles(
            AssetsManager assetsManager,
            ClassIDType? type = null,
            long? pathId = null,
            CancellationToken cancellationToken = default) =>
            ProjectAssetItems.EnumerateAssetHandles(assetsManager, type, pathId, cancellationToken);

        public static AssetItem CreateAssetItem(AssetHandle handle, int ordinal, bool includeFullSize = false) =>
            ProjectAssetItems.CreateAssetItem(handle, ordinal, includeFullSize);

        public static void BuildLazyAssetItemsBackground(
            IReadOnlyList<AssetHandle> handles,
            bool displayAllChecked,
            Dictionary<string, AssetItem> pathIDAssetItemDic,
            Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic,
            List<AssetItem> exportableAssets,
            List<AssetItem> newExportableAssets,
            bool populatePathIdDictionary = true) =>
            ProjectAssetItems.BuildLazyAssetItemsBackground(
                handles,
                displayAllChecked,
                pathIDAssetItemDic,
                objectAssetItemDic,
                exportableAssets,
                newExportableAssets,
                populatePathIdDictionary);

        public static void BuildExportableAssetIndexesBackground(
            IEnumerable<AssetItem> exportableAssets,
            out Dictionary<AssetHandleKey, AssetItem> lazyItemsByHandleId,
            out HashSet<AssetHandleKey> exportableHandleIds,
            out HashSet<ClassIDType> exportableTypes) =>
            ProjectAssetItems.BuildExportableAssetIndexesBackground(
                exportableAssets,
                out lazyItemsByHandleId,
                out exportableHandleIds,
                out exportableTypes);

        public static string GetSerializedTypeName(SerializedType type) =>
            ProjectAssetItems.GetSerializedTypeName(type);

        public static void AddSerializedTypesBackground(
            SerializedFile assetsFile,
            IEnumerable<SerializedType>? types,
            string sourceKind,
            Dictionary<(string UnityVersion, int ClassID), int> objectCounts,
            HashSet<string> seen,
            List<AssetClassItem> localAssetClassItems) =>
            ProjectAssetItems.AddSerializedTypesBackground(
                assetsFile,
                types,
                sourceKind,
                objectCounts,
                seen,
                localAssetClassItems);

        public static void BuildEagerAssetItemsBackground(
            IReadOnlyList<SerializedFile> assetsFileList,
            bool displayAllChecked,
            Dictionary<GameObject, GameObjectNode> treeNodeDictionary,
            Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic,
            List<AssetContainerReference> containers,
            List<AssetItem> exportableAssets,
            List<GameObjectNode> sceneTreeNodes,
            out string? productName) =>
            ProjectAssetItems.BuildEagerAssetItemsBackground(
                assetsFileList,
                displayAllChecked,
                treeNodeDictionary,
                objectAssetItemDic,
                containers,
                exportableAssets,
                sceneTreeNodes,
                out productName);

        public static List<(PPtr<AssetStudio.Object>, string)> CollectAssetBundleContainers(AssetBundle assetBundle) =>
            ProjectAssetItems.CollectAssetBundleContainers(assetBundle);

        public static void CollectSafeAssetBundleContainers(
            AssetBundle? assetBundle,
            List<(PPtr<AssetStudio.Object>, string)> containers) =>
            ProjectAssetItems.CollectSafeAssetBundleContainers(assetBundle, containers);

        public static void ApplyAssetContainers(
            IReadOnlyList<SerializedFile> files,
            IEnumerable<AssetContainerReference> references,
            Dictionary<AssetStudio.Object, AssetItem> items) =>
            ProjectAssetItems.ApplyAssetContainers(files, references, items);

        public static bool TryResolveLocalObject<T>(
            SerializedFile file, PPtr<T>? pointer, [NotNullWhen(true)] out T? result, bool readUnloaded = false)
            where T : AssetStudio.Object =>
            ProjectAssetItems.TryResolveLocalObject<T>(file, pointer, out result, readUnloaded);

        public static void LinkAssetItemsToSceneNodesBackground(
            IReadOnlyList<SerializedFile> assetsFileList,
            Dictionary<GameObject, GameObjectNode> treeNodeDictionary,
            Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic) =>
            ProjectSceneLinks.LinkAssetItemsToSceneNodesBackground(assetsFileList, treeNodeDictionary, objectAssetItemDic);

        public static void LinkFbxSubAssetsToSceneNodesBackground(
            IReadOnlyList<AssetItem> localExportableAssets,
            IReadOnlyList<GameObjectNode> localSceneTreeNodes) =>
            ProjectSceneLinks.LinkFbxSubAssetsToSceneNodesBackground(localExportableAssets, localSceneTreeNodes);

        public static string? ResolveFbxContainerFast(string? container) =>
            ProjectSceneLinks.ResolveFbxContainerFast(container);

        public static Dictionary<string, GameObjectNode> BuildFbxSceneNameIndex(IReadOnlyList<GameObjectNode> roots) =>
            ProjectSceneLinks.BuildFbxSceneNameIndex(roots);

        public static Dictionary<string, GameObjectNode> BuildFbxSceneSubtreeIndex(GameObjectNode root) =>
            ProjectSceneLinks.BuildFbxSceneSubtreeIndex(root);

        public static Dictionary<string, GameObjectNode> ResolveFbxNodes(
            IReadOnlyList<GameObjectNode?> itemTreeNodes,
            IReadOnlyList<string?> fbxContainers,
            IReadOnlyList<GameObjectNode> roots) =>
            ProjectSceneLinks.ResolveFbxNodes(itemTreeNodes, fbxContainers, roots);

        public static string GetFolderCacheKey(string folderPath) =>
            ProjectCacheStorage.GetFolderCacheKey(folderPath);

        internal static string GetFolderCacheKey(string folderPath, bool caseSensitive) =>
            ProjectCacheStorage.GetFolderCacheKey(folderPath, caseSensitive);

        public static string GetDecompressedBundleScopeKey(string folderPath) =>
            ProjectCacheStorage.GetDecompressedBundleScopeKey(folderPath);

        internal static string GetDecompressedBundleScopeKey(string folderPath, bool caseSensitive) =>
            ProjectCacheStorage.GetDecompressedBundleScopeKey(folderPath, caseSensitive);

        public static string ResolveCacheFolderPath(string? loadFolderPath, string? projectRoot) =>
            ProjectCacheStorage.ResolveCacheFolderPath(loadFolderPath, projectRoot);

        public static void DeleteDecompressedCacheFolder(string folderPath) =>
            ProjectCacheStorage.DeleteDecompressedCacheFolder(folderPath);

        public static void DeletePreviewCacheFolder(string folderPath) =>
            ProjectCacheStorage.DeletePreviewCacheFolder(folderPath);

        public static void ClearProjectCache(SQLiteProjectIndexCache sqliteCache, string folderPath) =>
            ProjectCacheStorage.ClearProjectCache(sqliteCache, folderPath);

        public static string GetPreviewCacheRoot(string folderPath) =>
            ProjectCacheStorage.GetPreviewCacheRoot(folderPath);

        public static string GetPreviewCachePayloadPath(string folderPath, string hash) =>
            ProjectCacheStorage.GetPreviewCachePayloadPath(folderPath, hash);

        public static string GetPreviewCachePayloadPath(string folderPath, string hash, string extension) =>
            ProjectCacheStorage.GetPreviewCachePayloadPath(folderPath, hash, extension);

        public static string ComputeSha256Hex(byte[] bytes) =>
            ProjectCacheStorage.ComputeSha256Hex(bytes);

        public static bool IsPathInsideDirectory(string root, string path) =>
            ProjectCacheStorage.IsPathInsideDirectory(root, path);

        internal static bool IsPathInsideDirectory(string root, string path, bool caseSensitive) =>
            ProjectCacheStorage.IsPathInsideDirectory(root, path, caseSensitive);

        public static void DeleteDirectoryInsideRoot(string root, string targetDirectory) =>
            ProjectCacheStorage.DeleteDirectoryInsideRoot(root, targetDirectory);

        internal static void DeleteDirectoryInsideRoot(string root, string targetDirectory, bool caseSensitive) =>
            ProjectCacheStorage.DeleteDirectoryInsideRoot(root, targetDirectory, caseSensitive);

        internal static byte[]? LoadMeshPreviewGeometryBytes(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            Mesh mesh,
            float densityPercent,
            int algorithmVersion) =>
            ProjectPreviewCache.LoadMeshPreviewGeometryBytes(
                sqliteCache,
                folderPath,
                currentScanResult,
                mesh,
                densityPercent,
                algorithmVersion);

        internal static void EnqueueSaveMeshPreviewGeometryBytes(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            Mesh mesh,
            float densityPercent,
            byte[] bytes,
            int algorithmVersion) =>
            ProjectPreviewCache.EnqueueSaveMeshPreviewGeometryBytes(
                sqliteCache,
                folderPath,
                currentScanResult,
                mesh,
                densityPercent,
                bytes,
                algorithmVersion);

        internal static TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            string textureAssetId,
            int maxDimension,
            int algorithmVersion,
            bool forceNormalMapUnpack = false) =>
            ProjectPreviewCache.TryLoadCachedTexturePreviewThumbnailByAssetId(
                sqliteCache,
                folderPath,
                currentScanResult,
                textureAssetId,
                maxDimension,
                algorithmVersion,
                forceNormalMapUnpack);

        internal static TexturePreviewImageResult? LoadTexturePreviewThumbnail(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            Texture2D texture,
            int maxDimension,
            int algorithmVersion,
            PreviewImageLimiter limitPreviewImage,
            bool forceNormalMapUnpack = false) =>
            ProjectPreviewCache.LoadTexturePreviewThumbnail(
                sqliteCache,
                folderPath,
                currentScanResult,
                texture,
                maxDimension,
                algorithmVersion,
                limitPreviewImage,
                forceNormalMapUnpack);

        public static string BuildMeshPreviewCacheParameters(Mesh mesh, float densityPercent) =>
            ProjectPreviewCache.BuildMeshPreviewCacheParameters(mesh, densityPercent);

        public static string BuildTexturePreviewCacheParameters(Texture2D texture, int maxDimension) =>
            ProjectPreviewCache.BuildTexturePreviewCacheParameters(texture, maxDimension);

        public static string BuildTexturePreviewCacheParameters(Texture2D texture, int maxDimension, bool forceNormalMapUnpack) =>
            ProjectPreviewCache.BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack);

        public static IndexingProgressUpdate CreateStepProgressUpdate(
            string status,
            int processed,
            int total,
            string? stage,
            bool allowZeroTotal = false) =>
            ProjectIndexProgress.CreateStepProgressUpdate(status, processed, total, stage, allowZeroTotal);

        public static void PublishDatabaseWriteProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult,
            string status,
            int processed,
            int total,
            string stage,
            bool persist,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null) =>
            ProjectIndexProgress.PublishDatabaseWriteProgress(
                sqliteCache,
                folderPath,
                scanResult,
                status,
                processed,
                total,
                stage,
                persist,
                showProgressPanel);

        public static void TrySaveIndexingProgress(
            SQLiteProjectIndexCache sqliteCache,
            string[]? paths,
            ProjectScanResult? currentScanResult,
            IndexingProgressUpdate? update) =>
            ProjectIndexProgress.TrySaveIndexingProgress(sqliteCache, paths, currentScanResult, update);

        internal static ProjectIndexingState? TryLoadIndexingProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult) =>
            ProjectIndexProgress.TryLoadIndexingProgress(sqliteCache, folderPath, scanResult);

        public static bool HasCompletedLazyConnectionBuild(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult) =>
            ProjectIndexProgress.HasCompletedLazyConnectionBuild(sqliteCache, folderPath, scanResult);

        public static bool HasCompletedLazyStructureBuild(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult) =>
            ProjectIndexProgress.HasCompletedLazyStructureBuild(sqliteCache, folderPath, scanResult);

        public static bool HasSavedSemanticRelations(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult) =>
            ProjectIndexProgress.HasSavedSemanticRelations(sqliteCache, folderPath, scanResult);

        public static bool IsConnectionReadyStatus(string? status) =>
            ProjectIndexProgress.IsConnectionReadyStatus(status);

        public static bool IsCompletedLazyIndexingStatus(string? status) =>
            ProjectIndexProgress.IsCompletedLazyIndexingStatus(status);

        public static bool CanUseLazySemanticRelationCache(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult) =>
            ProjectIndexProgress.CanUseLazySemanticRelationCache(sqliteCache, folderPath, currentScanResult);

        internal static bool ShouldSkipLazyStructureBuildUntilConnectionsAreSaved(
            SQLiteProjectIndexCache sqliteCache,
            bool lazyLoading,
            ProjectScanResult? currentScanResult,
            string[]? paths,
            Action<ProjectIndexingState>? showProgressState = null,
            Action<string>? statusUpdate = null) =>
            ProjectIndexProgress.ShouldSkipLazyStructureBuildUntilConnectionsAreSaved(
                sqliteCache,
                lazyLoading,
                currentScanResult,
                paths,
                showProgressState,
                statusUpdate);

        public static void PublishLazyConnectionProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult,
            string status,
            int processedFiles,
            int totalFiles,
            string currentFile,
            string lastReadFile,
            ref long lastConnectionDbWriteTicks,
            Action<IndexingProgressUpdate>? showProgressPanel = null) =>
            ProjectIndexProgress.PublishLazyConnectionProgress(
                sqliteCache,
                folderPath,
                scanResult,
                status,
                processedFiles,
                totalFiles,
                currentFile,
                lastReadFile,
                ref lastConnectionDbWriteTicks,
                showProgressPanel);

        public static void PublishStructureBuildProgress(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            string status,
            int processedSteps,
            int totalSteps,
            string currentStage,
            bool persist = true,
            int percentDecimals = 1,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null) =>
            ProjectIndexProgress.PublishStructureBuildProgress(
                sqliteCache,
                folderPath,
                currentScanResult,
                status,
                processedSteps,
                totalSteps,
                currentStage,
                persist,
                percentDecimals,
                showProgressPanel);

        public static void SaveIndexCache(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager assetsManager,
            string folderPath,
            ProjectScanResult scanResult,
            bool preserveSemanticRelations = false,
            Action<int, int, string>? progress = null,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null,
            IEnumerable<AssetHandle>? handlesOverride = null) =>
            ProjectIndexPersistence.SaveIndexCache(
                sqliteCache,
                assetsManager,
                folderPath,
                scanResult,
                preserveSemanticRelations,
                progress,
                showProgressPanel,
                handlesOverride);

        internal static bool SaveIncrementalIndexDelta(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager assetsManager,
            string folderPath,
            ProjectScanResult scanResult,
            SQLiteProjectIndexCache.IncrementalProjectDeltaPlan deltaPlan,
            IReadOnlyCollection<string>? reindexedFilePaths,
            Action<int, int, string>? progress = null,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null) =>
            ProjectIndexPersistence.SaveIncrementalIndexDelta(
                sqliteCache,
                assetsManager,
                folderPath,
                scanResult,
                deltaPlan,
                reindexedFilePaths,
                progress,
                showProgressPanel);

        internal static bool TrySaveSemanticRelations(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult,
            SemanticAssetRelations? relations,
            bool replaceExisting = false,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null) =>
            ProjectIndexPersistence.TrySaveSemanticRelations(
                sqliteCache,
                folderPath,
                scanResult,
                relations,
                replaceExisting,
                showProgressPanel);

        internal static bool TryCommitSemanticStagingSession(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult,
            SQLiteProjectIndexCache.SemanticStagingSession? stagingSession,
            Action<IndexingProgressUpdate, int>? showProgressPanel = null,
            bool replaceExisting = true) =>
            ProjectIndexPersistence.TryCommitSemanticStagingSession(
                sqliteCache,
                folderPath,
                scanResult,
                stagingSession,
                showProgressPanel,
                replaceExisting);

        public static List<AssetHandle>? LoadIndexCache(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult scanResult) =>
            ProjectIndexPersistence.LoadIndexCache(sqliteCache, folderPath, scanResult);

        public static List<string> ResolveColdIndexFiles(
            string folderPath,
            ProjectScanResult? scanResult,
            Action<string>? mergeSplitAssets = null,
            Func<string, string[]>? enumerateFiles = null) =>
            ProjectIndexInputs.ResolveColdIndexFiles(folderPath, scanResult, mergeSplitAssets, enumerateFiles);

        /// <summary>
        /// Selective cold-index planner: when an existing v16 cache has unchanged bundles,
        /// hydrates unchanged handles directly from SQLite into <paramref name="targetIndex"/> and returns
        /// ONLY added/modified files to parse. Falls back to full <see cref="ResolveColdIndexFiles"/> otherwise.
        /// </summary>
        internal static List<string> ResolveSelectiveColdIndexFiles(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult,
            ProjectIndex targetIndex,
            out SQLiteProjectIndexCache.IncrementalProjectDeltaPlan? deltaPlan,
            out List<SourceFileMetadata>? unchangedSourceFiles,
            double maxDirtyRatio = 1.0) =>
            ProjectIndexInputs.ResolveSelectiveColdIndexFiles(
                sqliteCache,
                folderPath,
                scanResult,
                targetIndex,
                out deltaPlan,
                out unchangedSourceFiles,
                maxDirtyRatio);

        public sealed class SceneDiscoveryResult
        {
            public List<SourceFileExternalRecord> Externals { get; } = new();
            public List<IndexedSceneRecord> Scenes { get; } = new();
            public Dictionary<string, (int GameObjectCount, int RendererCount)> SceneFileStats { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<(string SerializedFileName, string OriginalPath)>> CompanionStageFilesBySceneSf { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        public static string BuildSceneFileStatsKey(string? serializedFileName, string? originalPath) =>
            SceneDiscoveryRules.BuildSceneFileStatsKey(serializedFileName, originalPath);

        public static bool TryGetSceneFileStats(
            IReadOnlyDictionary<string, (int GameObjectCount, int RendererCount)>? sceneFileStats,
            string? serializedFileName,
            string? originalPath,
            out (int GameObjectCount, int RendererCount) stats) =>
            SceneDiscoveryRules.TryGetSceneFileStats(sceneFileStats, serializedFileName, originalPath, out stats);

        public static string NormalizeSceneStatsPath(string? path) =>
            SceneDiscoveryRules.NormalizeSceneStatsPath(path);

        public sealed class SceneIndexingMetadataCollector
        {
            private static readonly StringComparer PathComparer =
                OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

            private sealed class FileEntry
            {
                public string OriginalPath { get; init; } = string.Empty;
                public List<SourceFileExternalRecord> Externals { get; } = new();
                public List<IndexedSceneRecord> BundleScenes { get; } = new();
                public List<IndexedSceneRecord> HeuristicScenes { get; } = new();
                public List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> BuildSettingsMappings { get; } = new();
            }

            private readonly ConcurrentDictionary<string, FileEntry> _entriesByOriginalPath = new(PathComparer);

            public void Clear()
            {
                _entriesByOriginalPath.Clear();
            }

            public void RemoveByOriginalPath(string? originalPath)
            {
                var key = NormalizeCollectorPathKey(originalPath);
                if (!string.IsNullOrEmpty(key))
                {
                    _entriesByOriginalPath.TryRemove(key, out _);
                }
            }

            internal void RecordFile(
                string originalPath,
                List<SourceFileExternalRecord> externals,
                List<IndexedSceneRecord> bundleScenes,
                List<IndexedSceneRecord> heuristicScenes,
                List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> buildSettingsMappings)
            {
                var key = NormalizeCollectorPathKey(originalPath);
                if (string.IsNullOrEmpty(key))
                {
                    return;
                }

                var entry = new FileEntry { OriginalPath = originalPath };
                entry.Externals.AddRange(externals);
                entry.BundleScenes.AddRange(bundleScenes);
                entry.HeuristicScenes.AddRange(heuristicScenes);
                entry.BuildSettingsMappings.AddRange(buildSettingsMappings);
                _entriesByOriginalPath[key] = entry;
            }

            internal void AppendFile(
                string originalPath,
                List<SourceFileExternalRecord>? externals,
                List<IndexedSceneRecord>? bundleScenes,
                List<IndexedSceneRecord>? heuristicScenes,
                List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>? buildSettingsMappings)
            {
                var key = NormalizeCollectorPathKey(originalPath);
                if (string.IsNullOrEmpty(key))
                {
                    return;
                }

                var entry = _entriesByOriginalPath.GetOrAdd(key, _ => new FileEntry { OriginalPath = originalPath });
                lock (entry)
                {
                    if (externals != null && externals.Count > 0)
                    {
                        entry.Externals.AddRange(externals);
                    }
                    if (bundleScenes != null && bundleScenes.Count > 0)
                    {
                        entry.BundleScenes.AddRange(bundleScenes);
                    }
                    if (heuristicScenes != null && heuristicScenes.Count > 0)
                    {
                        entry.HeuristicScenes.AddRange(heuristicScenes);
                    }
                    if (buildSettingsMappings != null && buildSettingsMappings.Count > 0)
                    {
                        entry.BuildSettingsMappings.AddRange(buildSettingsMappings);
                    }
                }
            }

            internal void CopyTo(
                List<SourceFileExternalRecord> externalsOut,
                List<IndexedSceneRecord> bundleScenesOut,
                List<IndexedSceneRecord> heuristicScenesOut,
                List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> buildSettingsMappingsOut)
            {
                foreach (var entry in _entriesByOriginalPath.Values)
                {
                    lock (entry)
                    {
                        externalsOut.AddRange(entry.Externals);
                        bundleScenesOut.AddRange(entry.BundleScenes);
                        heuristicScenesOut.AddRange(entry.HeuristicScenes);
                        buildSettingsMappingsOut.AddRange(entry.BuildSettingsMappings);
                    }
                }
            }

            private static string NormalizeCollectorPathKey(string? path) =>
                SceneDiscoveryRules.NormalizeSceneStatsPath(path);
        }

        internal static SceneIndexingMetadataCollector GetOrCreateSceneMetadataCollector(AssetsManager assetsManager) =>
            SceneDiscovery.GetOrCreateSceneMetadataCollector(assetsManager);

        internal static SceneIndexingMetadataCollector ResetSceneMetadataCollector(AssetsManager assetsManager) =>
            SceneDiscovery.ResetSceneMetadataCollector(assetsManager);

        internal static void RecordFromLazyIndexedSerializedFile(
            SerializedFile sf,
            AssetBundle? bundle,
            BuildSettings? buildSettings,
            bool hasGameObjects,
            SceneIndexingMetadataCollector collector) =>
            SceneMetadataReader.RecordFromLazyIndexedSerializedFile(sf, bundle, buildSettings, hasGameObjects, collector);

        /// <summary>
        /// Reads ONLY <see cref="SerializedFile"/> headers (<c>m_Externals</c>) plus tiny <see cref="BuildSettings"/>
        /// and <see cref="AssetBundle"/> objects (zero full-object deserialization, skipping <c>.resS</c> payloads)
        /// so scene metadata and cross-file dependencies persist into Schema v16 without bloating memory.
        /// </summary>
        public static void TryCollectHeaderExternalsAndScenesFromFile(
            string filePath,
            DecompressedBundleCache? decompressionCache,
            string? specifyUnityVersion,
            SceneIndexingMetadataCollector collector) =>
            SceneMetadataReader.TryCollectHeaderExternalsAndScenesFromFile(
                filePath,
                decompressionCache,
                specifyUnityVersion,
                collector);

        public static SceneDiscoveryResult DiscoverScenesAndExternals(
            AssetsManager? assetsManager,
            string? folderPath,
            IReadOnlyList<AssetHandle>? handles = null,
            SceneIndexingMetadataCollector? collectorOverride = null,
            IReadOnlyList<ParsedAddressablesCatalog>? catalogsOverride = null) =>
            SceneDiscovery.DiscoverScenesAndExternals(assetsManager, folderPath, handles, collectorOverride, catalogsOverride);

        public static void DiscoverAndPersistScenesAndExternals(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager? assetsManager,
            string folderPath,
            string signature,
            IReadOnlyList<AssetHandle>? handles = null) =>
            SceneDiscovery.DiscoverAndPersistScenesAndExternals(sqliteCache, assetsManager, folderPath, signature, handles);

        public static string ExtractSceneStageStem(string? sceneName, string? fallbackGoName = null) =>
            SceneDiscoveryRules.ExtractSceneStageStem(sceneName, fallbackGoName);

        internal static bool IsSharedAssetsCompanionName(string? fileName) =>
            SceneDiscoveryRules.IsSharedAssetsCompanionName(fileName);

        public static (int GameObjectCount, int RendererCount, bool HasRenderSettings) CountSceneObjectsInSerializedFile(SerializedFile sf) =>
            SceneDiscoveryRules.CountSceneObjectsInSerializedFile(sf);

        public static void PreprocessPreloadedAssetForPreview(AssetItem? item, CancellationToken token) =>
            ProjectPreloadWindow.PreprocessPreloadedAssetForPreview(item, token);

        public static bool IsLazyHandlePinnedForPreview(
            AssetHandle? handle,
            object preloaderLock,
            HashSet<string> preloadedUniqueIds,
            string? currentlySelectedUniqueId) =>
            ProjectPreloadWindow.IsLazyHandlePinnedForPreview(
                handle,
                preloaderLock,
                preloadedUniqueIds,
                currentlySelectedUniqueId);

        public static (List<AssetItem> SortedItemsToLoad, List<string> UniqueIdsToUnload) ComputePreloadWindowPlan(
            IEnumerable<AssetItem> visibleAssetItems,
            AssetItem currentItem,
            HashSet<string> preloadedUniqueIds,
            int maxWindowSize = AssetPreloadWindowSize,
            long maxTotalPreloadBytes = DefaultMaxPreloadWindowBytes,
            long maxSingleItemPreloadBytes = DefaultMaxSinglePreloadItemBytes) =>
            ProjectPreloadWindow.ComputePreloadWindowPlan(
                visibleAssetItems,
                currentItem,
                preloadedUniqueIds,
                maxWindowSize,
                maxTotalPreloadBytes,
                maxSingleItemPreloadBytes);

        public static void UpdatePreloadWindow(
            AssetsManager assetsManager,
            bool isProgressiveIndexingActive,
            IEnumerable<AssetItem> visibleAssetItems,
            AssetItem? currentItem,
            object preloaderLock,
            HashSet<string> preloadedUniqueIds,
            ref CancellationTokenSource? preloaderCts,
            Action<AssetItem> ensureLazyAssetReadyForPreview,
            int maxWindowSize = AssetPreloadWindowSize,
            int delayMilliseconds = 15,
            Func<bool>? shouldPausePreload = null,
            long maxTotalPreloadBytes = DefaultMaxPreloadWindowBytes,
            long maxSingleItemPreloadBytes = DefaultMaxSinglePreloadItemBytes) =>
            ProjectPreloadWindow.UpdatePreloadWindow(
                assetsManager,
                isProgressiveIndexingActive,
                visibleAssetItems,
                currentItem,
                preloaderLock,
                preloadedUniqueIds,
                ref preloaderCts,
                ensureLazyAssetReadyForPreview,
                maxWindowSize,
                delayMilliseconds,
                shouldPausePreload,
                maxTotalPreloadBytes,
                maxSingleItemPreloadBytes);

        public static void CancelPreloadWindow(
            object preloaderLock,
            ref CancellationTokenSource? preloaderCts,
            HashSet<string>? preloadedUniqueIds = null,
            bool clearPreloadedIds = false) =>
            ProjectPreloadWindow.CancelPreloadWindow(
                preloaderLock,
                ref preloaderCts,
                preloadedUniqueIds,
                clearPreloadedIds);
    }
}
