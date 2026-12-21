#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void EnsureLazyAssetReadyForPreview(AssetItem assetItem) =>
        GetLoadingCoordinator().EnsureLazyAssetReadyForPreview(this, assetItem);

    private void EnsureLazyAssetReadyForPreload(AssetItem assetItem) =>
        GetLoadingCoordinator().EnsureLazyAssetReadyForPreload(this, assetItem);

    private AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle) =>
        LazyAssetResolutionService.ResolveSemanticRelationHandleForPreview(
            assetsManager,
            handle,
            EnsureLazyAssetReadyForPreload,
            ResolveLazyHandleSourcePath,
            TryAttachLoadedSourceFile,
            RemovePendingFileFromProgressiveQueue);

    private void RememberLazySourcePath(string? sourcePath) =>
        LazyAssetResolutionService.RememberLazySourcePath(lazySourcePathBySerializedFile, sourcePath);

    private void RememberLazyHandleSourcePath(AssetHandle handle) =>
        LazyAssetResolutionService.RememberLazyHandleSourcePath(lazySourcePathBySerializedFile, handle);

    private void RememberLazySourcePathForSerializedFile(string? serializedFileName, string? sourcePath) =>
        LazyAssetResolutionService.RememberLazySourcePathForSerializedFile(lazySourcePathBySerializedFile, serializedFileName, sourcePath);

    private static string? TryResolveExistingPath(string? path) =>
        LazyAssetResolutionService.TryResolveExistingPath(path);

    private string? FindSourceFileByNameInProjectRoot(string? fileName) =>
        LazyAssetResolutionService.FindSourceFileByNameInProjectRoot(lazySourceFileSearchCache, assetsManager.ProjectRoot, fileName);

    private string? ResolveLazyHandleSourcePath(AssetHandle handle) =>
        LazyAssetResolutionService.ResolveLazyHandleSourcePath(
            handle,
            assetsManager.ProjectRoot,
            lazySourcePathBySerializedFile,
            lazySourceFileSearchCache,
            resolvedSourcePathCache,
            ViewModel.LoadingService.PendingFilesToIndex);

    private void RemovePendingFileFromProgressiveQueue(string sourcePath) =>
        ViewModel.LoadingService.RemovePendingFile(sourcePath);

    private void TryAttachLoadedSourceFile(AssetHandle handle) =>
        LazyAssetResolutionService.TryAttachLoadedSourceFile(assetsManager, handle, lazySourcePathBySerializedFile);

    internal const int DefaultLazyExportBatchSourceFileLimit = LazyAssetResolutionService.DefaultLazyExportBatchSourceFileLimit;
    internal const long DefaultLazyExportBatchByteLimit = LazyAssetResolutionService.DefaultLazyExportBatchByteLimit;

    internal string ResolveLazyExportSourceKey(AssetItem item) =>
        LazyAssetResolutionService.ResolveLazyExportSourceKey(item, ResolveLazyHandleSourcePath, GetAssetSourcePath);

    internal List<LazyExportSourceBatch> BuildLazyExportBatches(
        IReadOnlyList<AssetItem> items,
        int maxSourceFilesPerBatch = DefaultLazyExportBatchSourceFileLimit,
        long maxAssetBytesPerBatch = DefaultLazyExportBatchByteLimit) =>
        BuildLazyExportBatchesForItems(items, ResolveLazyExportSourceKey, maxSourceFilesPerBatch, maxAssetBytesPerBatch);

    internal static List<LazyExportSourceBatch> BuildLazyExportBatchesForItems(
        IReadOnlyList<AssetItem> items,
        Func<AssetItem, string?> sourcePathResolver,
        int maxSourceFilesPerBatch = DefaultLazyExportBatchSourceFileLimit,
        long maxAssetBytesPerBatch = DefaultLazyExportBatchByteLimit) =>
        LazyAssetResolutionService.BuildLazyExportBatches(items, sourcePathResolver, maxSourceFilesPerBatch, maxAssetBytesPerBatch);

    internal void EnsureLazyBatchLoadedForExport(LazyExportSourceBatch batch, CancellationToken cancellationToken = default) =>
        LazyAssetResolutionService.EnsureLazyBatchLoadedForExport(
            assetsManager,
            batch,
            ResolveLazyHandleSourcePath,
            TryAttachLoadedSourceFile,
            RemovePendingFileFromProgressiveQueue,
            count => (_compositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance).Post(
                () => StatusStripUpdate($"Loading {count} source file(s) for export batch...")),
            cancellationToken);

    internal void ReleaseLazyExportBatch(LazyExportSourceBatch batch, HashSet<string>? protectedFileNames = null) =>
        LazyAssetResolutionService.ReleaseLazyExportBatch(assetsManager, batch, protectedFileNames);

    private void EnsureLazyAssetsLoadedForExport(List<AssetItem> items) =>
        LazyAssetResolutionService.EnsureLazyAssetsLoadedForExport(
            assetsManager,
            items,
            ResolveLazyExportSourceKey,
            batch => EnsureLazyBatchLoadedForExport(batch));
}
