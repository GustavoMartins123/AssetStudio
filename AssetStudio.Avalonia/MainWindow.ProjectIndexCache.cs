#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal const int LazyConnectionStagingFlushRowThreshold = SemanticGraphService.LazyConnectionStagingFlushRowThreshold;

    internal static int CountBufferedSemanticRelationRows(SemanticAssetRelations? relations) =>
        SemanticGraphService.CountBufferedSemanticRelationRows(relations);

    private CacheObservabilityService CreateCacheObservabilityService() =>
        new(_sqliteCache.CacheDirectory);

    internal CacheDiskUsageReport InspectCacheDiskUsageAndHealth() =>
        CreateCacheObservabilityService().InspectDiskUsageAndHealth(_sqliteCache);

    internal CacheRecoveryReport InspectAndRecoverProjectCaches() =>
        CreateCacheObservabilityService().InspectAndRecoverCache(_sqliteCache);

    private Task ClearCurrentProjectCacheCommandHandlerAsync() =>
        GetLoadingCoordinator().ClearCurrentProjectCacheAsync(this);

    private string GetCurrentCacheFolderPath() =>
        ProjectLoadingCoordinator.GetCurrentCacheFolderPath(appSettings, assetsManager);

    internal static string GetDecompressedBundleScopeKey(string folderPath) =>
        ProjectLoadingService.GetDecompressedBundleScopeKey(folderPath);

    private MeshPreviewGeometryCache? LoadMeshPreviewGeometryCache(Mesh mesh, float densityPercent) =>
        ProjectLoadingCoordinator.LoadMeshPreviewGeometryCache(_sqliteCache, GetCurrentCacheFolderPath(), currentScanResult, mesh, densityPercent);

    private void SaveMeshPreviewGeometryCache(Mesh mesh, float densityPercent, MeshPreviewGeometryCache cache) =>
        ProjectLoadingCoordinator.SaveMeshPreviewGeometryCache(_sqliteCache, GetCurrentCacheFolderPath(), currentScanResult, mesh, densityPercent, cache);

    private TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(string textureAssetId, int maxDimension) =>
        ProjectLoadingService.TryLoadCachedTexturePreviewThumbnailByAssetId(
            _sqliteCache,
            GetCurrentCacheFolderPath(),
            currentScanResult,
            textureAssetId,
            maxDimension,
            TexturePreviewThumbnailAlgorithmVersion);

    private TexturePreviewImageResult? LoadTexturePreviewThumbnail(Texture2D texture, int maxDimension) =>
        ProjectLoadingService.LoadTexturePreviewThumbnail(
            _sqliteCache,
            GetCurrentCacheFolderPath(),
            currentScanResult,
            texture,
            maxDimension,
            TexturePreviewThumbnailAlgorithmVersion,
            LimitPreviewImage);

    private bool TrySaveSemanticRelations(SemanticAssetRelations relations) =>
        ProjectLoadingService.TrySaveSemanticRelations(
            _sqliteCache,
            GetCurrentCacheFolderPath(),
            currentScanResult,
            relations,
            replaceExisting: false,
            ShowIndexingProgressPanel);

    private bool CanUseLazySemanticRelationCache(string folderPath) =>
        ProjectLoadingService.CanUseLazySemanticRelationCache(_sqliteCache, folderPath, currentScanResult);

    private Task BuildLazyConnectionsIfNeededAsync(
        string[] paths,
        bool force = false,
        IReadOnlyList<string>? incrementalSourcePaths = null,
        bool replaceExisting = true) =>
        GetLoadingCoordinator().BuildLazyConnectionsIfNeededAsync(this, paths, force, incrementalSourcePaths, replaceExisting);

    internal Task<LazyConnectionBuildResult> BuildLazySemanticRelationsForSourcesAsync(
        IReadOnlyList<string> sourcePaths,
        Action<int, string> reportProgress,
        SQLiteProjectIndexCache.SemanticStagingSession? stagingSession = null,
        int stagingFlushRowThreshold = LazyConnectionStagingFlushRowThreshold) =>
        GetLoadingCoordinator().BuildLazySemanticRelationsForSourcesAsync(this, sourcePaths, reportProgress, stagingSession, stagingFlushRowThreshold);
}
