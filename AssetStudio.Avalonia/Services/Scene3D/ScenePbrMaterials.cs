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
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal static class ScenePbrMaterials
{
    private static readonly Vector4 IdentityUvSt = new(1f, 1f, 0f, 0f);
    private static readonly Vector2 IdentityRemap = new(0f, 1f);

    private readonly struct FallbackTextureMetaLookup
    {
        private readonly IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? _sceneMeta;
        private readonly IReadOnlyDictionary<int, FallbackPbrTextureMetadata>? _previewMeta;

        public FallbackTextureMetaLookup(IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? sceneMeta)
        {
            _sceneMeta = sceneMeta;
            _previewMeta = null;
        }

        public FallbackTextureMetaLookup(IReadOnlyDictionary<int, FallbackPbrTextureMetadata>? previewMeta)
        {
            _sceneMeta = null;
            _previewMeta = previewMeta;
        }

        public bool TryGet(
            int texIndex,
            out bool hasTransparentPixels,
            out bool preserveAlpha,
            out bool hasSrgbGpu,
            out bool hasLinearGpu)
        {
            if (_sceneMeta != null && _sceneMeta.TryGetValue(texIndex, out var sm))
            {
                hasTransparentPixels = sm.HasTransparentPixels;
                preserveAlpha = sm.PreserveAlpha;
                hasSrgbGpu = sm.HasSrgbGpu;
                hasLinearGpu = sm.HasLinearGpu;
                return true;
            }

            if (_previewMeta != null && _previewMeta.TryGetValue(texIndex, out var pm))
            {
                hasTransparentPixels = pm.HasTransparentPixels;
                preserveAlpha = pm.PreserveAlpha;
                hasSrgbGpu = pm.HasSrgbGpu;
                hasLinearGpu = pm.HasLinearGpu;
                return true;
            }

            hasTransparentPixels = false;
            preserveAlpha = false;
            hasSrgbGpu = false;
            hasLinearGpu = false;
            return false;
        }
    }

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
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides) =>
        BuildFallbackPbrMaterialDataCore(item, liveOverride, new FallbackTextureMetaLookup(textureMeta), sessionTextureOverrides);

    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialDataFromPreviewMeta(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, FallbackPbrTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides) =>
        BuildFallbackPbrMaterialDataCore(item, liveOverride, new FallbackTextureMetaLookup(textureMeta), sessionTextureOverrides);

    private static FallbackPbrMaterialData BuildFallbackPbrMaterialDataCore(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        FallbackTextureMetaLookup textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        bool hasLiveSurface = liveOverride != null
            && (liveOverride.Surface.Reconstructed != null || !string.IsNullOrEmpty(liveOverride.Surface.ShaderName));
        var liveSurface = hasLiveSurface ? liveOverride!.Surface : null;
        var reconstructed = liveSurface?.Reconstructed ?? item.ReconstructedMaterial;

        var baseBinding = reconstructed?.GetTextureBinding("BaseColor");
        var normalBinding = reconstructed?.GetTextureBinding("Normal");
        var maskBinding = GetMaskTextureBinding(reconstructed);
        var emissionBinding = reconstructed?.GetTextureBinding("Emission");
        var detailAlbedoBinding = reconstructed?.GetTextureBinding("DetailAlbedo");
        var detailNormalBinding = reconstructed?.GetTextureBinding("DetailNormal");
        var heightBinding = reconstructed?.GetTextureBinding("Height");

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

        var uvSt = SanitizeUvScaleOffset(liveOverride != null ? liveOverride.UvScaleOffset : item.UvScaleOffset, IdentityUvSt);
        var normalUvSt = ResolveChannelUvSt(item.NormalUvScaleOffset, normalBinding, liveOverride);
        var maskUvSt = ResolveChannelUvSt(item.MaskUvScaleOffset, maskBinding, liveOverride);
        var emissionUvSt = ResolveChannelUvSt(item.EmissionUvScaleOffset, emissionBinding, liveOverride);
        var detailUvSt = ResolveChannelUvSt(item.DetailUvScaleOffset, detailAlbedoBinding ?? detailNormalBinding, liveOverride);
        var heightUvSt = ResolveChannelUvSt(item.HeightUvScaleOffset, heightBinding, liveOverride);

        float metallic = Math.Clamp(liveOverride != null ? liveOverride.Metallic : item.Metallic, 0f, 1f);
        float roughness = liveOverride?.Roughness ?? item.Roughness;
        bool allowFullSmoothnessRange = ShaderConversionClassifier.IsHdrpShader(item.ShaderName)
            || HasAuthoredSmoothnessOrRoughness(reconstructed);
        float smoothness = allowFullSmoothnessRange
            ? Math.Clamp(1f - roughness, 0f, 1f)
            : Math.Clamp(1f - roughness, 0.04f, 0.98f);
        float normalScale = liveOverride != null ? liveOverride.NormalScale : item.NormalScale;
        if (!float.IsFinite(normalScale))
        {
            normalScale = 1f;
        }
        float occlusionStrength = ResolveOcclusionStrength(item, liveOverride, liveSurface, reconstructed);
        float rawAlphaCutoff = liveOverride != null ? liveOverride.AlphaCutoff : item.AlphaCutoff;
        float alphaCutoff = float.IsFinite(rawAlphaCutoff) ? Math.Clamp(rawAlphaCutoff, 0f, 1f) : 0.5f;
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
        var (detailAlbedoMap, detailAlbedoMapIdx) = ResolveSecondaryChannelForFallback(
            liveOverride, detailAlbedoBinding?.PropertyName, item.DetailAlbedoTextureIndex,
            srgb: true, textureMeta, sessionTextureOverrides);
        var (detailNormalMap, detailNormalMapIdx) = ResolveSecondaryChannelForFallback(
            liveOverride, detailNormalBinding?.PropertyName, item.DetailNormalTextureIndex,
            srgb: false, textureMeta, sessionTextureOverrides);
        var (heightMap, heightMapIdx) = ResolveSecondaryChannelForFallback(
            liveOverride, heightBinding?.PropertyName, item.HeightTextureIndex,
            srgb: false, textureMeta, sessionTextureOverrides);

        bool hasMaskTexture = maskMap != null || maskMapIdx >= 0;
        bool autoAlphaClip = ResolveFallbackAutoAlphaClip(item, liveOverride, alphaMode, isDoubleSided, textureMeta, sessionTextureOverrides);
        int renderQueue = alphaMode == 2 ? 3000 : ((alphaMode == 1 || autoAlphaClip) ? 2450 : 2000);

        var baseSampler = ResolveSampler(liveOverride?.BaseColorTextureMode, item.BaseSampler, baseBinding);
        var normalSampler = ResolveSampler(liveOverride?.NormalTextureMode, item.NormalSampler, normalBinding);
        var maskSampler = ResolveSampler(liveOverride?.MaskTextureMode, item.MaskSampler, maskBinding);
        var emissionSampler = ResolveSampler(liveOverride?.EmissionTextureMode, item.EmissionSampler, emissionBinding);
        var detailAlbedoSampler = item.DetailAlbedoSampler ?? detailAlbedoBinding?.Sampler;
        var detailNormalSampler = item.DetailNormalSampler ?? detailNormalBinding?.Sampler;
        var heightSampler = item.HeightSampler ?? heightBinding?.Sampler;

        int wrapU = baseSampler is { HasExplicitSettings: true, WrapU: >= 0 } ? baseSampler.WrapU : -1;
        int wrapV = baseSampler is { HasExplicitSettings: true, WrapV: >= 0 } ? baseSampler.WrapV : -1;

        var rawSpecularColor = liveSurface != null
            ? liveSurface.SpecularColor
            : (item.SpecularColor != new Vector3(0.2f, 0.2f, 0.2f) || reconstructed == null
                ? item.SpecularColor
                : reconstructed.Specular);
        var specularColorLinear = SrgbToLinearVector3(rawSpecularColor);

        var rawSubsurfaceColor = item.SubsurfaceColor;
        var subsurfaceColorLinear = SrgbToLinearVector3(rawSubsurfaceColor);

        bool smoothnessFromAlbedoAlpha = ResolveSmoothnessFromAlbedoAlpha(item, liveOverride, reconstructed, maskMode, hasMaskTexture);
        bool isSpecularWorkflow = liveSurface != null
            ? liveSurface.Workflow == MaterialPbrWorkflow.SpecularGlossiness
            : (item.IsSpecularWorkflow
                || reconstructed?.Workflow == MaterialPbrWorkflow.SpecularGlossiness
                || maskMode == FallbackMaskPackingMode.UnitySpecGloss);

        var metallicRemap = ResolveRemap(
            item.MetallicRemap,
            liveSurface != null ? new Vector2(liveSurface.MetallicRemapMin, liveSurface.MetallicRemapMax) : null,
            reconstructed != null ? new Vector2(reconstructed.MetallicRemapMin, reconstructed.MetallicRemapMax) : null);
        var aoRemap = ResolveRemap(
            item.AoRemap,
            liveSurface != null ? new Vector2(liveSurface.AoRemapMin, liveSurface.AoRemapMax) : null,
            reconstructed != null ? new Vector2(reconstructed.AoRemapMin, reconstructed.AoRemapMax) : null);
        var smoothnessRemap = ResolveRemap(
            item.SmoothnessRemap,
            liveSurface != null ? new Vector2(liveSurface.SmoothnessRemapMin, liveSurface.SmoothnessRemapMax) : null,
            reconstructed != null ? new Vector2(reconstructed.SmoothnessRemapMin, reconstructed.SmoothnessRemapMax) : null);

        int baseUvChannel = item.BaseUvChannel != 0 ? item.BaseUvChannel : (baseBinding?.UvChannel ?? 0);
        int detailUvChannel = item.DetailUvChannel != 0
            ? item.DetailUvChannel
            : (detailAlbedoBinding?.UvChannel ?? detailNormalBinding?.UvChannel ?? 0);

        float detailAlbedoScale = ResolveFiniteFloat(
            TryGetLiveFloat(liveOverride, "_DetailAlbedoScale"),
            item.DetailAlbedoScale != 1f || reconstructed == null
                ? item.DetailAlbedoScale
                : SceneMaterialResolver.ResolveDetailAlbedoScale(reconstructed, floatMap: null, item.DetailAlbedoScale),
            1f);
        float detailNormalScale = ResolveFiniteFloat(
            TryGetLiveFloat(liveOverride, "_DetailNormalMapScale"),
            item.DetailNormalScale != 1f || reconstructed == null ? item.DetailNormalScale : reconstructed.DetailNormal,
            1f);
        float heightScale = ResolveFiniteFloat(
            TryGetLiveFloat(liveOverride, "_HeightScale"),
            item.HeightScale != 0f || reconstructed == null ? item.HeightScale : reconstructed.Height,
            0f);
        float parallaxScale = ResolveFiniteFloat(
            TryGetLiveFloat(liveOverride, "_Parallax"),
            item.ParallaxScale != 0f || reconstructed == null ? item.ParallaxScale : reconstructed.Parallax,
            0f);
        float clearCoat = ResolveFiniteFloat(
            liveSurface?.ClearCoat,
            item.ClearCoat != 0f || reconstructed == null ? item.ClearCoat : reconstructed.ClearCoat,
            0f);
        float clearCoatRoughness = ResolveFiniteFloat(
            liveSurface?.ClearCoatRoughness,
            item.ClearCoatRoughness != 0.15f || reconstructed == null ? item.ClearCoatRoughness : reconstructed.ClearCoatRoughness,
            0.15f);
        float anisotropy = ResolveFiniteFloat(
            TryGetLiveFloat(liveOverride, "_Anisotropy"),
            item.Anisotropy != 0f || reconstructed == null ? item.Anisotropy : reconstructed.Anisotropy,
            0f);
        float transmission = ResolveFiniteFloat(
            liveSurface?.Transmission,
            item.Transmission != 0f || reconstructed == null ? item.Transmission : reconstructed.Transmission,
            0f);
        float ior = ResolveFiniteFloat(
            liveSurface?.Ior,
            item.Ior != 1.5f || reconstructed == null ? item.Ior : reconstructed.Ior,
            1.5f);
        float subsurfaceMask = ResolveFiniteFloat(
            TryGetLiveFloat(liveOverride, "_SubsurfaceMask"),
            item.SubsurfaceMask != 0f || reconstructed == null ? item.SubsurfaceMask : reconstructed.SubsurfaceScattering,
            0f);

        return new FallbackPbrMaterialData(
            BaseColorLinear: baseColorLinear,
            EmissionColorLinear: emissionLinear,
            UvScaleOffset: uvSt,
            Metallic: metallic,
            Smoothness: smoothness,
            NormalScale: normalScale,
            OcclusionStrength: occlusionStrength,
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
            WrapU: wrapU,
            WrapV: wrapV,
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
                : [],
            ReconstructedMaterial = reconstructed,
            BaseSampler = baseSampler,
            NormalSampler = normalSampler,
            MaskSampler = maskSampler,
            EmissionSampler = emissionSampler,
            DetailAlbedoSampler = detailAlbedoSampler,
            DetailNormalSampler = detailNormalSampler,
            HeightSampler = heightSampler,
            NormalMapDescriptor = StripCpuUnpackedDxt5nm(item.NormalMapDescriptor ?? reconstructed?.PrimaryNormalMap),
            DetailNormalMapDescriptor = StripCpuUnpackedDxt5nm(item.DetailNormalMapDescriptor ?? reconstructed?.DetailNormalMap),
            MaskPackedLayout = item.MaskPackedLayout ?? maskBinding?.PackedLayout,
            DetailAlbedoMap = detailAlbedoMap,
            DetailNormalMap = detailNormalMap,
            HeightMap = heightMap,
            DetailAlbedoMapTextureIndex = detailAlbedoMapIdx,
            DetailNormalMapTextureIndex = detailNormalMapIdx,
            HeightMapTextureIndex = heightMapIdx,
            NormalUvScaleOffset = normalUvSt,
            MaskUvScaleOffset = maskUvSt,
            EmissionUvScaleOffset = emissionUvSt,
            DetailUvScaleOffset = detailUvSt,
            HeightUvScaleOffset = heightUvSt,
            BaseUvChannel = baseUvChannel,
            DetailUvChannel = detailUvChannel,
            SmoothnessFromAlbedoAlpha = smoothnessFromAlbedoAlpha,
            MetallicRemap = metallicRemap,
            AoRemap = aoRemap,
            SmoothnessRemap = smoothnessRemap,
            IsSpecularWorkflow = isSpecularWorkflow,
            SpecularColorLinear = specularColorLinear,
            DetailAlbedoScale = detailAlbedoScale,
            DetailNormalScale = detailNormalScale,
            HeightScale = heightScale,
            ParallaxScale = parallaxScale,
            ClearCoat = clearCoat,
            ClearCoatRoughness = clearCoatRoughness,
            Anisotropy = anisotropy,
            Transmission = transmission,
            Ior = ior,
            SubsurfaceMask = subsurfaceMask,
            SubsurfaceColorLinear = subsurfaceColorLinear,
            InstanceOverrides = item.InstanceOverrides ?? reconstructed?.InstanceOverrides
        };
    }

    private static MaterialTextureBinding? GetMaskTextureBinding(ReconstructedMaterial? reconstructed) =>
        reconstructed?.GetTextureBinding("MaskMap")
        ?? reconstructed?.GetTextureBinding("MetallicRoughness")
        ?? reconstructed?.GetTextureBinding("Occlusion")
        ?? reconstructed?.GetTextureBinding("Specular");

    private static MaterialSamplerSettings? ResolveSampler(
        LiveTextureOverrideMode? mode,
        MaterialSamplerSettings? itemSampler,
        MaterialTextureBinding? binding) =>
        mode == LiveTextureOverrideMode.Clear ? null : (itemSampler ?? binding?.Sampler);

    private static Vector4 SanitizeUvScaleOffset(Vector4 candidate, Vector4 fallback) =>
        float.IsFinite(candidate.X)
        && float.IsFinite(candidate.Y)
        && float.IsFinite(candidate.Z)
        && float.IsFinite(candidate.W)
        && (candidate.X != 0f || candidate.Y != 0f)
            ? candidate
            : fallback;

    private static Vector4 ResolveChannelUvSt(
        Vector4 itemUvSt,
        MaterialTextureBinding? binding,
        MaterialLivePreviewOverride? liveOverride)
    {
        if (liveOverride != null
            && binding != null
            && !string.IsNullOrEmpty(binding.PropertyName)
            && liveOverride.ShaderTextureTransforms.TryGetValue(binding.PropertyName + "_ST", out var liveSt))
        {
            return SanitizeUvScaleOffset(liveSt, IdentityUvSt);
        }

        if (itemUvSt != IdentityUvSt)
        {
            return SanitizeUvScaleOffset(itemUvSt, IdentityUvSt);
        }

        if (binding != null)
        {
            var bindingSt = new Vector4(binding.Scale.X, binding.Scale.Y, binding.Offset.X, binding.Offset.Y);
            return SanitizeUvScaleOffset(bindingSt, IdentityUvSt);
        }

        return IdentityUvSt;
    }

    private static bool HasAuthoredSmoothnessOrRoughness(ReconstructedMaterial? reconstructed)
    {
        if (reconstructed == null)
        {
            return false;
        }

        var decisions = reconstructed.Decisions;
        for (int i = 0; i < decisions.Count; i++)
        {
            var d = decisions[i];
            if ((string.Equals(d.TargetSlot, "Smoothness", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(d.TargetSlot, "Roughness", StringComparison.OrdinalIgnoreCase))
                && d.Source is MaterialPropertySource.Authored
                    or MaterialPropertySource.InheritedFromVariant
                    or MaterialPropertySource.InstanceOverride)
            {
                return true;
            }
        }

        return false;
    }

    private static float ResolveOcclusionStrength(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        MaterialPbrSurface? liveSurface,
        ReconstructedMaterial? reconstructed)
    {
        float? liveFloat = TryGetLiveFloat(liveOverride, "_OcclusionStrength");
        float candidate = liveFloat
            ?? liveSurface?.OcclusionStrength
            ?? (item.OcclusionStrength != 1f || reconstructed == null ? item.OcclusionStrength : reconstructed.AmbientOcclusion);
        return float.IsFinite(candidate) ? Math.Clamp(candidate, 0f, 1f) : 1f;
    }

    private static NormalMapDescriptor? StripCpuUnpackedDxt5nm(NormalMapDescriptor? descriptor) =>
        descriptor is { Encoding: NormalMapEncoding.Dxt5nm }
            ? descriptor with
            {
                Encoding = NormalMapEncoding.TangentRgb,
                ReconstructZ = false
            }
            : descriptor;

    private static bool ResolveSmoothnessFromAlbedoAlpha(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        ReconstructedMaterial? reconstructed,
        FallbackMaskPackingMode maskMode,
        bool hasMaskTexture)
    {
        if (TryGetLiveFloat(liveOverride, "_SmoothnessTextureChannel") is { } liveChannel)
        {
            return liveChannel >= 0.5f;
        }

        if (liveOverride?.Surface.Reconstructed is { } liveReconstructed)
        {
            return liveReconstructed.SmoothnessTextureChannel == 1;
        }

        if (item.SmoothnessFromAlbedoAlpha)
        {
            return true;
        }

        if (maskMode == FallbackMaskPackingMode.AlbedoAlphaSmoothness && !hasMaskTexture)
        {
            return true;
        }

        if (reconstructed != null)
        {
            return reconstructed.SmoothnessTextureChannel == 1;
        }

        return maskMode == FallbackMaskPackingMode.AlbedoAlphaSmoothness;
    }

    private static Vector2 ResolveRemap(Vector2 itemRemap, Vector2? liveRemap, Vector2? reconstructedRemap)
    {
        var chosen = liveRemap
            ?? (itemRemap != IdentityRemap ? itemRemap : (reconstructedRemap ?? IdentityRemap));
        float min = float.IsFinite(chosen.X) ? chosen.X : 0f;
        float max = float.IsFinite(chosen.Y) ? chosen.Y : 1f;
        return new Vector2(min, max);
    }

    private static float? TryGetLiveFloat(MaterialLivePreviewOverride? liveOverride, string propertyName)
    {
        if (liveOverride != null
            && liveOverride.ShaderPropertyFloats.TryGetValue(propertyName, out float value)
            && float.IsFinite(value))
        {
            return value;
        }

        return null;
    }

    private static float ResolveFiniteFloat(float? preferred, float candidate, float fallback)
    {
        if (preferred.HasValue && float.IsFinite(preferred.Value))
        {
            return preferred.Value;
        }

        return float.IsFinite(candidate) ? candidate : fallback;
    }

    private static Vector3 SrgbToLinearVector3(Vector3 srgb) => new(
        D3D11ShaderPreviewRenderer.SrgbToLinearChannel(float.IsFinite(srgb.X) ? MathF.Max(0f, srgb.X) : 0f),
        D3D11ShaderPreviewRenderer.SrgbToLinearChannel(float.IsFinite(srgb.Y) ? MathF.Max(0f, srgb.Y) : 0f),
        D3D11ShaderPreviewRenderer.SrgbToLinearChannel(float.IsFinite(srgb.Z) ? MathF.Max(0f, srgb.Z) : 0f));

    private static FallbackMaskPackingMode ResolveFallbackMaskMode(Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride)
    {
        int maskPackingKind = liveOverride != null
            ? (liveOverride.MaskPackingKind > 0
                ? liveOverride.MaskPackingKind
                : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                    ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                    : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Clear ? 0 : item.MaskPackingKind)))
            : item.MaskPackingKind;
        return (FallbackMaskPackingMode)Math.Clamp(maskPackingKind, 0, (int)FallbackMaskPackingMode.AlbedoAlphaSmoothness);
    }

    private static (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveSceneFallbackTexture(
        int texIndex,
        bool srgb,
        FallbackTextureMetaLookup textureMeta,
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

        if (textureMeta.TryGet(texIndex, out _, out _, out bool hasSrgbGpu, out bool hasLinearGpu)
            && (srgb ? (hasSrgbGpu || hasLinearGpu) : hasLinearGpu))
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
        FallbackTextureMetaLookup textureMeta,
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

    private static (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveSecondaryChannelForFallback(
        MaterialLivePreviewOverride? liveOverride,
        string? propertyName,
        int originalTexIndex,
        bool srgb,
        FallbackTextureMetaLookup textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        if (liveOverride != null
            && !string.IsNullOrEmpty(propertyName)
            && liveOverride.ShaderTextureOverrides.TryGetValue(propertyName, out var overridePayload))
        {
            if (overridePayload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 })
            {
                return (CreateBottomUpShaderPreviewTexture(
                    overridePayload.RgbaBytes,
                    overridePayload.Width,
                    overridePayload.Height,
                    srgb,
                    $"scene-live-tex:{RuntimeHelpers.GetHashCode(overridePayload)}:{(srgb ? "srgb" : "lin")}"), -1);
            }

            return (null, -1);
        }

        return ResolveSceneFallbackTexture(originalTexIndex, srgb, textureMeta, sessionTextureOverrides);
    }

    private static bool ResolveFallbackAutoAlphaClip(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        int alphaMode,
        bool isDoubleSided,
        FallbackTextureMetaLookup textureMeta,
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
                && textureMeta.TryGet(item.TextureIndex, out bool hasTransparent, out bool preserveAlpha, out _, out _))
            {
                baseHasTransparentPixels = hasTransparent;
                baseMetaPreserveAlpha = preserveAlpha;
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
