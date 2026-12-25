#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal static class ScenePbrMaterials
{
    public static Scene3DFallbackMaterialTextureSignature ComputeFallbackMaterialTextureSignature(
        Scene3DRenderItem item,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata> textureMeta)
    {
        int baseVer = item.TextureIndex >= 0 && textureMeta.TryGetValue(item.TextureIndex, out var bm) ? bm.Version : 0;
        int normVer = item.NormalTextureIndex >= 0 && textureMeta.TryGetValue(item.NormalTextureIndex, out var nm) ? nm.Version : 0;
        int maskVer = item.MaskTextureIndex >= 0 && textureMeta.TryGetValue(item.MaskTextureIndex, out var mm) ? mm.Version : 0;
        int emisVer = item.EmissionTextureIndex >= 0 && textureMeta.TryGetValue(item.EmissionTextureIndex, out var em) ? em.Version : 0;
        int hdrpVer = 0;
        if (item.HdrpLit is { } lit)
        {
            foreach (var map in lit.Maps)
            {
                if (textureMeta.TryGetValue(map.TextureIndex, out var meta))
                {
                    hdrpVer = HashCode.Combine(hdrpVer, map.Slot, meta.Version);
                }
            }
        }
        return new Scene3DFallbackMaterialTextureSignature(baseVer, normVer, maskVer, emisVer, hdrpVer);
    }

    public static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        var tint = liveOverride != null ? liveOverride.Tint : item.Tint;
        var baseColorLinear = new Vector4(
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(float.IsFinite(tint.X) ? MathF.Max(0f, tint.X) : 0f),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(float.IsFinite(tint.Y) ? MathF.Max(0f, tint.Y) : 0f),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(float.IsFinite(tint.Z) ? MathF.Max(0f, tint.Z) : 0f),
            Math.Clamp(float.IsFinite(tint.W) ? tint.W : 1f, 0f, 1f));

        var rawEmission = liveOverride != null ? liveOverride.EmissionColor : item.EmissionColor;
        var emissionLinear = new Vector4(
            float.IsFinite(rawEmission.X) ? MathF.Max(0f, rawEmission.X) : 0f,
            float.IsFinite(rawEmission.Y) ? MathF.Max(0f, rawEmission.Y) : 0f,
            float.IsFinite(rawEmission.Z) ? MathF.Max(0f, rawEmission.Z) : 0f,
            1f);

        var uvSt = liveOverride != null ? liveOverride.UvScaleOffset : item.UvScaleOffset;
        if (!float.IsFinite(uvSt.X) || !float.IsFinite(uvSt.Y) || (uvSt.X == 0f && uvSt.Y == 0f))
        {
            uvSt = new Vector4(1f, 1f, 0f, 0f);
        }

        float metallic = Math.Clamp(liveOverride != null ? liveOverride.Metallic : item.Metallic, 0f, 1f);
        float roughness = liveOverride?.Roughness ?? item.Roughness;
        float smoothness = ShaderConversionClassifier.IsHdrpShader(item.ShaderName)
            ? Math.Clamp(1f - roughness, 0f, 1f)
            : Math.Clamp(1f - roughness, 0.04f, 0.98f);
        float normalScale = liveOverride != null ? liveOverride.NormalScale : item.NormalScale;
        if (!float.IsFinite(normalScale))
        {
            normalScale = 1f;
        }
        float alphaCutoff = Math.Clamp(liveOverride != null ? liveOverride.AlphaCutoff : item.AlphaCutoff, 0.01f, 0.99f);
        int alphaMode = liveOverride != null ? liveOverride.AlphaMode : item.AlphaMode;
        if (alphaMode == 0 && baseColorLinear.W < 0.98f)
        {
            alphaMode = 2;
        }

        var maskMode = ResolveFallbackMaskMode(item, liveOverride);
        bool isDoubleSided = liveOverride != null ? liveOverride.IsDoubleSided : item.IsDoubleSided;
        var shadingMode = liveOverride != null ? liveOverride.ShadingMode : item.ShadingMode;
        bool isUnlit = (liveOverride != null ? liveOverride.IsUnlit : item.IsUnlit) || shadingMode == Scene3DShadingMode.Unlit;
        bool isToon = !isUnlit && ((liveOverride != null ? liveOverride.IsToon : item.IsToon) || shadingMode == Scene3DShadingMode.ToonApproximation);
        bool isWater = !isUnlit && IsLikelyWaterSurface(item);

        var (baseMap, baseMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.BaseColorTextureMode, liveOverride?.BaseColorTexture,
            item.TextureIndex, srgb: true, textureMeta, sessionTextureOverrides);
        var (normalMap, normalMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.NormalTextureMode, liveOverride?.NormalTexture,
            item.NormalTextureIndex, srgb: false, textureMeta, sessionTextureOverrides);
        var (maskMap, maskMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.MaskTextureMode, liveOverride?.MaskTexture,
            item.MaskTextureIndex, srgb: false, textureMeta, sessionTextureOverrides);
        var (emissionMap, emissionMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.EmissionTextureMode, liveOverride?.EmissionTexture,
            item.EmissionTextureIndex, srgb: true, textureMeta, sessionTextureOverrides);

        bool hasMaskTexture = maskMap != null || maskMapIdx >= 0;
        bool autoAlphaClip = ResolveFallbackAutoAlphaClip(item, liveOverride, alphaMode, isDoubleSided, textureMeta, sessionTextureOverrides);
        int renderQueue = alphaMode == 2 ? 3000 : ((alphaMode == 1 || autoAlphaClip) ? 2450 : 2000);

        return new FallbackPbrMaterialData(
            BaseColorLinear: baseColorLinear,
            EmissionColorLinear: emissionLinear,
            UvScaleOffset: uvSt,
            Metallic: metallic,
            Smoothness: smoothness,
            NormalScale: normalScale,
            OcclusionStrength: 1f,
            AlphaCutoff: alphaCutoff,
            AlphaMode: alphaMode,
            MaskMode: hasMaskTexture ? maskMode : FallbackMaskPackingMode.None,
            IsDoubleSided: isDoubleSided,
            IsUnlit: isUnlit,
            IsToon: isToon,
            IsWater: isWater,
            RenderQueue: renderQueue,
            BaseMap: baseMap,
            NormalMap: normalMap,
            MaskMap: maskMap,
            EmissionMap: emissionMap,
            UseVertexColor: item.IsVertexColorMaterial,
            AutoAlphaClip: autoAlphaClip,
            BaseMapTextureIndex: baseMapIdx,
            NormalMapTextureIndex: normalMapIdx,
            MaskMapTextureIndex: maskMapIdx,
            EmissionMapTextureIndex: emissionMapIdx)
        {
            IsUnityStandard = item.ShaderName == "Standard",
            HdrpLit = item.HdrpLit,
            HdrpMaps = item.HdrpLit is { Maps.Length: > 0 } lit
                ? Array.ConvertAll(lit.Maps, map =>
                {
                    var (texture, index) = ResolveSceneFallbackTexture(map.TextureIndex, map.Srgb, textureMeta, sessionTextureOverrides);
                    return new HdrpLitTexture(map.Slot, map.Srgb, texture, index);
                })
                : []
        };
    }

    private static FallbackMaskPackingMode ResolveFallbackMaskMode(Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride)
    {
        int maskPackingKind = liveOverride != null
            ? (liveOverride.MaskPackingKind > 0
                ? liveOverride.MaskPackingKind
                : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                    ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                    : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Clear ? 0 : item.MaskPackingKind)))
            : item.MaskPackingKind;
        return (FallbackMaskPackingMode)Math.Clamp(maskPackingKind, 0, (int)FallbackMaskPackingMode.OrmRoughnessMetallic);
    }

    private static (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveSceneFallbackTexture(
        int texIndex,
        bool srgb,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        if (texIndex < 0)
        {
            return (null, -1);
        }

        if (sessionTextureOverrides != null
            && sessionTextureOverrides.TryGetValue(texIndex, out var sessionPayload)
            && sessionPayload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 })
        {
            return (CreateBottomUpShaderPreviewTexture(
                sessionPayload.RgbaBytes,
                sessionPayload.Width,
                sessionPayload.Height,
                srgb,
                $"scene-sess-tex:{RuntimeHelpers.GetHashCode(sessionPayload)}:{(srgb ? "srgb" : "lin")}"), -1);
        }

        if (textureMeta != null && textureMeta.TryGetValue(texIndex, out var meta)
            && (srgb ? (meta.HasSrgbGpu || meta.HasLinearGpu) : meta.HasLinearGpu))
        {
            return (null, texIndex);
        }

        return (null, -1);
    }

    private static (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveChannelForFallback(
        MaterialLivePreviewOverride? liveOverride,
        LiveTextureOverrideMode? mode,
        MaterialLiveTexturePayload? payload,
        int originalTexIndex,
        bool srgb,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        if (liveOverride == null || mode == null)
        {
            return ResolveSceneFallbackTexture(originalTexIndex, srgb, textureMeta, sessionTextureOverrides);
        }

        return mode.Value switch
        {
            LiveTextureOverrideMode.Clear => (null, -1),
            LiveTextureOverrideMode.Replace when payload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 } =>
                (CreateBottomUpShaderPreviewTexture(
                    payload.RgbaBytes,
                    payload.Width,
                    payload.Height,
                    srgb,
                    $"scene-live-tex:{RuntimeHelpers.GetHashCode(payload)}:{(srgb ? "srgb" : "lin")}"), -1),
            _ => ResolveSceneFallbackTexture(originalTexIndex, srgb, textureMeta, sessionTextureOverrides)
        };
    }

    private static bool ResolveFallbackAutoAlphaClip(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        int alphaMode,
        bool isDoubleSided,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        bool baseHasTransparentPixels = false;
        bool baseMetaPreserveAlpha = false;
        if (liveOverride != null && liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace)
        {
            baseHasTransparentPixels = liveOverride.BaseColorTexture is { HasAlpha: true };
        }
        else if (liveOverride == null || liveOverride.BaseColorTextureMode != LiveTextureOverrideMode.Clear)
        {
            if (item.TextureIndex >= 0
                && sessionTextureOverrides != null
                && sessionTextureOverrides.TryGetValue(item.TextureIndex, out var sessBase))
            {
                baseHasTransparentPixels = sessBase.HasAlpha;
            }
            else if (item.TextureIndex >= 0
                && textureMeta != null
                && textureMeta.TryGetValue(item.TextureIndex, out var baseMeta))
            {
                baseHasTransparentPixels = baseMeta.HasTransparentPixels;
                baseMetaPreserveAlpha = baseMeta.PreserveAlpha;
            }
        }

        return alphaMode == 1
            || (alphaMode == 0
                && baseHasTransparentPixels
                && (item.PreserveAlpha || baseMetaPreserveAlpha || isDoubleSided || IsLikelyFoliageOrCutoutSurface(item)));
    }

    public static FallbackPbrMaterialData BuildFallbackPbrMaterialDataForTest(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta = null) =>
        BuildFallbackPbrMaterialData(item, liveOverride, textureMeta, sessionTextureOverrides);

    private static bool IsLikelyFoliageOrCutoutSurface(Scene3DRenderItem item) =>
        Scene3DSceneBuilder.ContainsCutoutHint(item.ShaderName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.MaterialName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.Name);

    private static bool IsLikelyWaterSurface(Scene3DRenderItem item) =>
        item.Layer == 4
        || MaterialPbrApproximationResolver.IsWaterName(item.ShaderName)
        || MaterialPbrApproximationResolver.IsWaterName(item.MaterialName);

    public static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey)
    {
        byte[] bottomUp = FlipRgbaRowsVertically(topDownRgba, width, height);
        return CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, width, height, srgb, assetCacheKey);
    }

    public static ShaderPreviewTexture CreateShaderPreviewTextureFromBottomUpRgba(
        byte[] bottomUpRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey) =>
        new(
            Width: width,
            Height: height,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: bottomUpRgba,
            Filter: 1,
            Wrap: 0,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 1,
            Comparison: false,
            VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Texture2D,
            Srgb: srgb)
        {
            AssetCacheKey = assetCacheKey
        };

    public static byte[] FlipRgbaRowsVertically(byte[] src, int width, int height)
    {
        int rowBytes = checked(width * 4);
        int totalBytes = checked(rowBytes * height);
        var flipped = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(src, y * rowBytes, flipped, (height - 1 - y) * rowBytes, rowBytes);
        }
        return flipped;
    }

    public static bool HasTransparentPixels(byte[]? rgbaBytes)
    {
        if (rgbaBytes == null || rgbaBytes.Length < 4)
        {
            return false;
        }

        for (int p = 3; p < rgbaBytes.Length; p += 4)
        {
            if (rgbaBytes[p] < 250)
            {
                return true;
            }
        }

        return false;
    }
}
