#nullable enable
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Scene3D;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct FallbackPbrTextureMetadata(
    int Width,
    int Height,
    bool HasTransparentPixels,
    bool PreserveAlpha,
    bool HasSrgbGpu,
    bool HasLinearGpu,
    int Version);

internal static class FallbackPbrMaterialPreviewBuilder
{
    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, FallbackPbrTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides) =>
        ScenePbrMaterials.BuildFallbackPbrMaterialDataFromPreviewMeta(item, liveOverride, textureMeta, sessionTextureOverrides);

    internal static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey) =>
        ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(topDownRgba, width, height, srgb, assetCacheKey);
}
