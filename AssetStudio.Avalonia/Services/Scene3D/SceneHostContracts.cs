#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal interface ISceneViewLifetime
{
    bool IsClosingOrClosed { get; }
    Scene3DPreviewViewModel Scene3DPreview { get; }
    void StatusStripUpdate(string text);
    ExecutionContextToken CaptureExecutionContextToken() => ExecutionContextToken.Empty;
}

internal interface ISceneAssetSource
{
    AssetsManager AssetsManager { get; }
    string? ResolveDiskPath(string serializedFileName);
}

internal interface ISceneSurfaceHost : ISceneAssetSource
{
    SQLiteProjectIndexCache SqliteCache { get; }
    AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr);
    AssetHandle? FindTextureHandleForPPtr(Material owner, PPtr<Texture> pptr);
    AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle);
    string GetPreviewObjectKey(AssetStudio.Object obj);
    Texture2D? ResolveTexturePPtrForPreview(Material owner, PPtr<Texture> pptr);
    bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null);
    bool ShouldPreserveResolvedSlotTextureAlphaForPreview(ResolvedMeshSubMeshMaterial slot, string? meshOrObjectNameHint);
    List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey);
    AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string materialAssetId);
    Material? ResolveMaterialForPreview(Material rootMat);
    Texture2D? FindTextureForMaterial(Material mat);
    bool IsDecalMeshOrObjectName(string? name);
    string GetPreviewHandleName(string assetId, string fallback);
    float ClampPreviewColor(float channel);
}

internal interface ISceneSnapshotHost : ISceneSurfaceHost, ISceneViewLifetime
{
    void RemovePendingFileFromProgressiveQueue(string diskPath);
    Task ExpandLazySceneNodeAsync(GameObjectNode sceneRoot);
    Func<Renderer, Mesh?> CreateSceneMeshResolver();
}

internal interface ISceneStreamHost : ISceneViewLifetime, ISceneAssetSource
{
    bool IsViewportAvailable { get; }
    bool IsSceneModeActive { get; }
    int MaxCachedPreviewTextureDimension { get; }
    void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal);
    string? ResolveLazyHandleSourcePath(AssetHandle handle);
    TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(string assetId, int maxDimension, bool isNormalMap);
    TexturePreviewImageResult? LoadTexturePreviewThumbnail(Texture2D texture, int maxDimension, bool isNormalMap);
    byte[]? ConvertPreviewImageToRgbaBytes(TexturePreviewImageResult? image, out int width, out int height, bool preserveAlpha, bool preserveRawAlpha);
    void ConvertBgraToPreviewRgbaInPlace(byte[] bgra, bool preserveAlpha);
    (bool Meshes, bool Textures) DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes);
    void ApplyScene3DMeshBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch, bool forceGlUpload = false);
    long GetPendingScene3DMeshUploadBytes();
    long GetPendingScene3DTextureUploadBytes();
    void ApplyScene3DTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch, bool forceGlUpload = false);
    bool SupportsHighPrecisionTextureBatch => false;
    void ApplyScene3DHighPrecisionTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)> batch, bool forceGlUpload = false) { }
    void NotifyDeferredGlFallbackSyncCompleted(Scene3DPreviewSnapshot snapshot, bool syncedMeshes, bool syncedTextures, bool completedSuccessfully);
    void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot);
}

internal interface ISceneAnimationHost : ISceneViewLifetime
{
    void SetScene3DAnimationFrame(Scene3DAnimationFrame frame);
    void ClearScene3DAnimationFrame();
    void SetAnimationScrubberSmallChange(double smallChange);
    void StartAnimationTimer();
    void StopAnimationTimer();
    Task<AssetItem?> ResolveAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName);
    AssetStudio.Object? ResolveAssetForPreview(AssetItem item);
    void EnsureLocalHierarchyObjectsLoadedForFile(SerializedFile? file);
}

internal interface IScene3DHost : ISceneSnapshotHost, ISceneStreamHost, ISceneAnimationHost
{
    bool IsWindowVisible { get; }
    bool IsTransformGizmoDragging { get; }
    SceneTransformEditorViewModel? DockedTransformEditorVm { get; }
    MaterialEditorViewModel? DockedMaterialEditorVm { get; }
    Task ShowErrorAsync(string title, string message);
    Task<Scene3DLeavePromptChoice> ShowLeaveSceneSessionPromptAsync(int pendingCount);
    Task<bool> ShowOpenModdingHubAfterQueuePromptAsync(int stagedCount, int totalQueued, int distinctFiles);
    Task OpenModdingHubAsync(int initialTabIndex);
    void StopShaderView();
    void CloseAllDockedEditors(bool restoreLivePreview);
    void ClearDockedAssetSessionEdit();
    void RefreshActiveEditHistory();
    void UpdateSelectedItemEditBadge();
    void ForgetSessionAsset(Scene3DAssetSessionEdit edit);
    void ClearAllViewportOverrides();
    void ApplyLiveTransformOverride(Scene3DLiveTransformOverride liveOverride);
    void RemoveLiveTransformOverride(string sourceFileName, long gameObjectPathId);
    void SyncDockedTransformGizmo();
    void SetSessionMaterialOverride(MaterialLivePreviewOverride liveOverride);
    void RemoveSessionMaterialOverride(string fileName, long pathId);
    string? ResolveCurrentProjectRootForHistory();
    string? TryFindMatchingAddressablesCatalog(string sourceFilePath);
    string DescribeTransformSpecSummary(TransformEditSpec spec);
    string DescribeGameObjectSpecSummary(GameObjectEditSpec spec);
    string DescribeMaterialSpecSummary(MaterialEditSpec spec);
    bool TryResolveLocalTextureEditTarget(
        MaterialPendingLocalTextureEdit localEdit,
        SerializedFile? materialSourceFile,
        string materialDiskPath,
        string? materialSerializedEntryName,
        out string? targetDiskPath,
        out string? targetSerializedEntry);
    ModBatchQueueService? SessionModBatchQueue => null;
}
