#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class SceneMaterialResolver(ISceneSurfaceHost _host)
{
    internal static readonly string[] DetailAlbedoTextureSlotOrder =
    [
        "_DetailAlbedoMap", "_DetailMap", "_DetailMap0"
    ];

    internal static readonly string[] DetailNormalTextureSlotOrder =
    [
        "_DetailNormalMap", "_RockDetailNormal"
    ];

    internal static readonly string[] HeightTextureSlotOrder =
    [
        "_ParallaxMap", "_HeightMap", "_HeightMap0", "_DispMap", "_DisplacementMap"
    ];

    internal static readonly string[] PrimaryNormalTextureSlotOrder =
    [
        "_BumpMap", "_NormalMap", "_NormalMap0", "_Tex_NormalMap", "_Base_Normal",
        "_Normal0", "_WaterNormalMap", "_WaveNormalMap", "_Normal", "_NormalTex",
        "_normalTexture", "_NORMAL_TEX", "_Bump", "_BumpTex", "_NrmMap", "_NrmTex",
        "_Nrm", "Normal", "normal", "_RockDetailNormal"
    ];

    internal static readonly string[] RmaMaskTextureSlotOrder =
    [
        "_RMAMap", "_RMAOMap"
    ];

    internal static readonly string[] MraoMaskTextureSlotOrder =
    [
        "_MRAOMap"
    ];

    internal static readonly string[] OrmMaskTextureSlotOrder =
    [
        "_ORMMap", "_ARMMap"
    ];

    internal static readonly string[] SpecGlossMaskTextureSlotOrder =
    [
        "_SpecGlossMap", "_SpecularColorMap", "_SpecularMap", "_SpecMap"
    ];

    private static readonly Vector4 IdentityUv = new(1f, 1f, 0f, 0f);
    private static readonly Vector2 IdentityRemap = new(0f, 1f);
    private static readonly Vector3 DefaultSpecularColor = new(0.2f, 0.2f, 0.2f);

    public Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null) =>
        ResolveUnifiedPbrSurfaceForMaterial(rootMat, cacheFolder, cacheSignature, meshOrObjectNameHint, instanceOverrides: null);

    internal Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint,
        MaterialInstanceOverrides? instanceOverrides)
    {
        var variantChain = CollectMaterialVariantChain(rootMat);
        var (resolvedShader, resolvedShaderName) = ResolveVariantChainShader(variantChain);
        var reconstructed = ReconstructMaterialChain(rootMat, instanceOverrides, resolvedShaderName, resolvedShader);
        var pbr = reconstructed.ToPbrSurface();

        var mergedTexEnvs = CollectEffectiveTexEnvsForChain(variantChain);
        CollectChainSurfaceState(
            variantChain,
            out var floatMap,
            out var colorMap,
            out var tagMap,
            out var keywordSet,
            out int customRenderQueue,
            out bool hasToonProps);

        var (baseTexId, directBaseTex, baseEnv) = ResolveUnifiedBaseTexture(variantChain, pbr);
        var (normalTexId, directNormalTex, normalEnv) = ResolveChainSlotWithFallback(variantChain, pbr.NormalSlot?.PropertyName, PrimaryNormalTextureSlotOrder);
        var (maskTexId, directMaskTex, maskEnv, maskPackingKind, maskLayout) = ResolveUnifiedMaskTexture(variantChain, reconstructed, pbr, floatMap);
        var (emissionTexId, directEmissionTex, emissionEnv) = ResolveChainSlotWithFallback(variantChain, pbr.EmissionSlot?.PropertyName, Scene3DSceneBuilder.EmissionTextureSlotOrder);
        var (detailAlbedoTexId, directDetailAlbedoTex, detailAlbedoEnv) = ResolveChainSlotWithFallback(
            variantChain, reconstructed.GetTextureBinding("DetailAlbedo")?.PropertyName, DetailAlbedoTextureSlotOrder);
        var (detailNormalTexId, directDetailNormalTex, detailNormalEnv) = ResolveChainSlotWithFallback(
            variantChain, reconstructed.GetTextureBinding("DetailNormal")?.PropertyName, DetailNormalTextureSlotOrder);
        if (ReferenceEquals(directDetailNormalTex, directNormalTex) && directNormalTex != null)
        {
            detailNormalTexId = string.Empty;
            directDetailNormalTex = null;
            detailNormalEnv = null;
        }
        else if (!string.IsNullOrEmpty(detailNormalTexId) && string.Equals(detailNormalTexId, normalTexId, StringComparison.Ordinal))
        {
            detailNormalTexId = string.Empty;
            directDetailNormalTex = null;
            detailNormalEnv = null;
        }
        var (heightTexId, directHeightTex, heightEnv) = ResolveChainSlotWithFallback(
            variantChain, reconstructed.GetTextureBinding("Height")?.PropertyName, HeightTextureSlotOrder);
        Scene3DSceneBuilder.InspectMaterialShaderSurfaceState(
            rootMat,
            resolvedShader,
            tagMap,
            customRenderQueue,
            out bool shaderHasCutoutTag,
            out bool shaderHasTransparentTag,
            out bool shaderForwardPassIsBlend,
            out bool shaderForwardPassIsAdditive,
            out bool shaderCullOff);

        if (string.IsNullOrEmpty(baseTexId) && directBaseTex == null
            && !reconstructed.IsUnlit
            && (Scene3DSceneBuilder.InferIsToon(pbr, rootMat.m_Name, reconstructed.ShaderName) || hasToonProps))
        {
            var (shadeTexId, shadeTex, shadeEnv) = ResolveChainSlotWithFallback(variantChain, null, ["_1st_ShadeMap", "_ShadeTexture", "_ShadeMap"]);
            if (shadeTex == null || !ModelConverter.IsLikelyNonDiffuseTextureAssetName(shadeTex.m_Name))
            {
                baseTexId = shadeTexId;
                directBaseTex = shadeTex;
                baseEnv = shadeEnv;
            }
        }

        string matSfName = rootMat.assetsFile?.fileName ?? string.Empty;
        string matAssetId = rootMat.assetsFile != null ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID) : string.Empty;
        var primaryMatForAlpha = variantChain.Count > 0 ? variantChain[0] : rootMat;
        bool preserveAlpha = _host.IsDecalMeshOrObjectName(meshOrObjectNameHint)
            || _host.ShouldPreserveMaterialTextureAlpha(primaryMatForAlpha, reconstructed.ShaderName);

        var resolvedHdrpLit = pbr.HdrpLit?.ResolveMaps(map =>
        {
            var (textureId, texture, _) = ResolveChainSlot(variantChain, map.Property);
            return map with { AssetId = textureId, Texture = texture };
        });

        var baseUv = baseEnv != null ? Scene3DSceneBuilder.ExtractUvScaleOffset(baseEnv) : (Vector4?)null;
        var normalUv = normalEnv != null ? Scene3DSceneBuilder.ExtractUvScaleOffset(normalEnv) : (Vector4?)null;
        var maskUv = maskEnv != null ? Scene3DSceneBuilder.ExtractUvScaleOffset(maskEnv) : (Vector4?)null;
        var emissionUv = emissionEnv != null ? Scene3DSceneBuilder.ExtractUvScaleOffset(emissionEnv) : (Vector4?)null;
        var detailUv = detailAlbedoEnv != null
            ? Scene3DSceneBuilder.ExtractUvScaleOffset(detailAlbedoEnv)
            : (detailNormalEnv != null ? Scene3DSceneBuilder.ExtractUvScaleOffset(detailNormalEnv) : (Vector4?)null);
        var heightUv = heightEnv != null ? Scene3DSceneBuilder.ExtractUvScaleOffset(heightEnv) : (Vector4?)null;

        return BuildResolvedSurfaceFromReconstructed(
            rootMat: rootMat,
            reconstructed: reconstructed,
            pbr: pbr,
            materialName: rootMat.m_Name ?? string.Empty,
            materialSourceFileName: matSfName,
            materialPathId: rootMat.m_PathID,
            materialAssetId: matAssetId,
            baseTexAssetId: baseTexId,
            directBaseTex: directBaseTex,
            normalTexAssetId: normalTexId,
            directNormalTex: directNormalTex,
            maskTexAssetId: maskTexId,
            directMaskTex: directMaskTex,
            maskPackingKind: maskPackingKind,
            maskPackedLayoutOverride: maskLayout,
            emissionTexAssetId: emissionTexId,
            directEmissionTex: directEmissionTex,
            detailAlbedoTexAssetId: detailAlbedoTexId,
            directDetailAlbedoTex: directDetailAlbedoTex,
            detailNormalTexAssetId: detailNormalTexId,
            directDetailNormalTex: directDetailNormalTex,
            heightTexAssetId: heightTexId,
            directHeightTex: directHeightTex,
            preserveAlpha: preserveAlpha,
            shaderHasCutoutTag: shaderHasCutoutTag,
            shaderHasTransparentTag: shaderHasTransparentTag,
            shaderForwardPassIsBlend: shaderForwardPassIsBlend,
            shaderForwardPassIsAdditive: shaderForwardPassIsAdditive,
            shaderCullOff: shaderCullOff,
            floatMap: floatMap,
            colorMap: colorMap,
            keywordSet: keywordSet,
            textureSlotNames: mergedTexEnvs.Keys,
            hasToonProps: hasToonProps,
            instanceOverrides: instanceOverrides,
            baseUvOverride: baseUv,
            normalUvOverride: normalUv,
            maskUvOverride: maskUv,
            emissionUvOverride: emissionUv,
            detailUvOverride: detailUv,
            heightUvOverride: heightUv,
            hdrpLitOverride: resolvedHdrpLit);
    }

    internal static MaterialInstanceOverrides? BuildRendererInstanceOverrides(Renderer? renderer, int slotIndex = 0)
    {
        if (renderer == null)
        {
            return null;
        }

        int? lightmapIdx = renderer.m_LightmapIndex == 0xFFFF ? null : renderer.m_LightmapIndex;
        Vector4? lightmapSt = lightmapIdx.HasValue
            ? Scene3DSceneBuilder.SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffset)
            : null;
        bool hasAdditionalVertexStreams = renderer is MeshRenderer mr
            && mr.m_AdditionalVertexStreams is { IsNull: false };
        Color? tintColor = null;
        bool? doubleSidedOverride = null;
        string sourceDesc = renderer switch
        {
            SpriteRenderer sr => BuildSpriteOverrides(sr, out tintColor, out doubleSidedOverride),
            MeshRenderer => "MeshRenderer",
            SkinnedMeshRenderer => "SkinnedMeshRenderer",
            _ => renderer.GetType().Name
        };

        if (!lightmapIdx.HasValue
            && !hasAdditionalVertexStreams
            && !tintColor.HasValue
            && !doubleSidedOverride.HasValue
            && renderer.m_RenderingLayerMask == 1u)
        {
            return null;
        }

        return new MaterialInstanceOverrides
        {
            RendererTintColor = tintColor,
            LightmapIndex = lightmapIdx,
            LightmapScaleOffset = lightmapSt,
            RenderingLayerMask = renderer.m_RenderingLayerMask,
            HasAdditionalVertexStreams = hasAdditionalVertexStreams,
            DoubleSidedOverride = doubleSidedOverride,
            SourceDescription = slotIndex > 0 ? $"{sourceDesc}[{slotIndex}]" : sourceDesc
        };

        static string BuildSpriteOverrides(SpriteRenderer sr, out Color? color, out bool? doubleSided)
        {
            color = sr.m_Color;
            doubleSided = true;
            return "SpriteRenderer";
        }
    }

    internal static int MapMaskPackingKind(MaskMapPackingKind packing, string? slotName = null, PackedChannelLayout? layout = null)
    {
        if (layout != null)
        {
            int fromLayout = layout.Kind switch
            {
                PackedChannelMapKind.StandardMetallicGloss => 1,
                PackedChannelMapKind.HdrpMaskMap => 2,
                PackedChannelMapKind.GltfMetallicRoughness => 3,
                PackedChannelMapKind.UrpOcclusionGreen => 4,
                PackedChannelMapKind.OrmMap => 5,
                PackedChannelMapKind.StandardSpecGloss => 6,
                PackedChannelMapKind.RmaMap => 7,
                PackedChannelMapKind.MraoMap => 8,
                PackedChannelMapKind.AlbedoAlphaSmoothness => 9,
                _ => 0
            };
            if (fromLayout != 0)
            {
                return fromLayout;
            }
        }

        if (!string.IsNullOrWhiteSpace(slotName))
        {
            if (slotName.Contains("MaskMap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(slotName, "_Mask0", StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }
            if (slotName.Contains("MRAO", StringComparison.OrdinalIgnoreCase))
            {
                return 8;
            }
            if (slotName.Contains("RMAO", StringComparison.OrdinalIgnoreCase)
                || slotName.Equals("_RMAMap", StringComparison.OrdinalIgnoreCase))
            {
                return 7;
            }
            if (slotName.Equals("_ORMMap", StringComparison.OrdinalIgnoreCase)
                || slotName.Equals("_ARMMap", StringComparison.OrdinalIgnoreCase))
            {
                return 5;
            }
            if (slotName.Contains("MetallicRoughness", StringComparison.OrdinalIgnoreCase)
                || slotName.Contains("ORM", StringComparison.OrdinalIgnoreCase)
                || slotName.Contains("ARM", StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }
            if (slotName.Contains("SpecGloss", StringComparison.OrdinalIgnoreCase)
                || slotName.Contains("SpecularColor", StringComparison.OrdinalIgnoreCase)
                || slotName.Equals("_SpecularMap", StringComparison.OrdinalIgnoreCase)
                || slotName.Equals("_SpecMap", StringComparison.OrdinalIgnoreCase))
            {
                return 6;
            }
            if (slotName.Contains("Occlusion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(slotName, "_AOMap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(slotName, "_AO", StringComparison.OrdinalIgnoreCase))
            {
                return 4;
            }
        }

        return packing switch
        {
            MaskMapPackingKind.HdrpMaskMapRgba => 2,
            MaskMapPackingKind.UnityMetallicAlphaSmoothness => 1,
            MaskMapPackingKind.SpecularAlphaSmoothness => 6,
            MaskMapPackingKind.SeparateRoughness => 3,
            MaskMapPackingKind.SeparateMetallic => 1,
            _ => 0
        };
    }

    internal static Scene3DResolvedSurface BuildResolvedSurfaceFromReconstructed(
        Material? rootMat,
        ReconstructedMaterial? reconstructed,
        MaterialPbrSurface? pbr = null,
        string? materialName = null,
        string? materialSourceFileName = null,
        long materialPathId = 0,
        string? materialAssetId = null,
        string baseTexAssetId = "",
        Texture2D? directBaseTex = null,
        string normalTexAssetId = "",
        Texture2D? directNormalTex = null,
        string maskTexAssetId = "",
        Texture2D? directMaskTex = null,
        int maskPackingKind = 0,
        PackedChannelLayout? maskPackedLayoutOverride = null,
        string emissionTexAssetId = "",
        Texture2D? directEmissionTex = null,
        string detailAlbedoTexAssetId = "",
        Texture2D? directDetailAlbedoTex = null,
        string detailNormalTexAssetId = "",
        Texture2D? directDetailNormalTex = null,
        string heightTexAssetId = "",
        Texture2D? directHeightTex = null,
        bool preserveAlpha = false,
        bool shaderHasCutoutTag = false,
        bool shaderHasTransparentTag = false,
        bool shaderForwardPassIsBlend = false,
        bool shaderForwardPassIsAdditive = false,
        bool shaderCullOff = false,
        IReadOnlyDictionary<string, float>? floatMap = null,
        IReadOnlyDictionary<string, Color>? colorMap = null,
        IReadOnlySet<string>? keywordSet = null,
        IEnumerable<string>? textureSlotNames = null,
        bool hasToonProps = false,
        MaterialInstanceOverrides? instanceOverrides = null,
        Vector4? baseUvOverride = null,
        Vector4? normalUvOverride = null,
        Vector4? maskUvOverride = null,
        Vector4? emissionUvOverride = null,
        Vector4? detailUvOverride = null,
        Vector4? heightUvOverride = null,
        HdrpLitMaterial? hdrpLitOverride = null)
    {
        var effectivePbr = pbr ?? reconstructed?.ToPbrSurface() ?? new MaterialPbrSurface();
        var effectiveReconstructed = reconstructed ?? effectivePbr.Reconstructed;
        var effectiveOverrides = instanceOverrides ?? effectiveReconstructed?.InstanceOverrides;

        string resolvedMaterialName = !string.IsNullOrWhiteSpace(materialName)
            ? materialName!
            : (!string.IsNullOrWhiteSpace(effectiveReconstructed?.MaterialName)
                ? effectiveReconstructed!.MaterialName
                : (!string.IsNullOrWhiteSpace(rootMat?.m_Name)
                    ? rootMat!.m_Name
                    : (effectivePbr.MaterialName ?? string.Empty)));
        string effectiveShaderName = (!string.IsNullOrWhiteSpace(effectiveReconstructed?.ShaderName)
            ? effectiveReconstructed!.ShaderName
            : (effectivePbr.ShaderName ?? string.Empty)).Trim();

        var baseBinding = effectiveReconstructed?.GetTextureBinding("BaseColor");
        var normalBinding = effectiveReconstructed?.GetTextureBinding("Normal");
        var maskBinding = effectiveReconstructed?.GetTextureBinding("MetallicRoughness")
            ?? effectiveReconstructed?.GetTextureBinding("MaskMap")
            ?? effectiveReconstructed?.GetTextureBinding("Specular")
            ?? effectiveReconstructed?.GetTextureBinding("Occlusion");
        var emissionBinding = effectiveReconstructed?.GetTextureBinding("Emission");
        var detailAlbedoBinding = effectiveReconstructed?.GetTextureBinding("DetailAlbedo");
        var detailNormalBinding = effectiveReconstructed?.GetTextureBinding("DetailNormal");
        var heightBinding = effectiveReconstructed?.GetTextureBinding("Height");

        bool hasBaseTex = !string.IsNullOrWhiteSpace(baseTexAssetId) || directBaseTex != null;
        bool hasNormalTex = !string.IsNullOrWhiteSpace(normalTexAssetId) || directNormalTex != null;
        bool hasMaskTex = !string.IsNullOrWhiteSpace(maskTexAssetId) || directMaskTex != null;
        bool hasEmissionTex = !string.IsNullOrWhiteSpace(emissionTexAssetId) || directEmissionTex != null;
        bool hasDetailAlbedoTex = !string.IsNullOrWhiteSpace(detailAlbedoTexAssetId) || directDetailAlbedoTex != null;
        bool hasDetailNormalTex = !string.IsNullOrWhiteSpace(detailNormalTexAssetId) || directDetailNormalTex != null;
        bool hasHeightTex = !string.IsNullOrWhiteSpace(heightTexAssetId) || directHeightTex != null;

        var maskLayout = maskPackedLayoutOverride ?? maskBinding?.PackedLayout;
        int resolvedMaskPackingKind = 0;
        if (hasMaskTex)
        {
            resolvedMaskPackingKind = maskPackingKind > 0
                ? maskPackingKind
                : MapMaskPackingKind(
                    effectiveReconstructed?.MaskPacking ?? effectivePbr.MaskPacking,
                    effectivePbr.MetallicRoughnessOrMaskSlot?.PropertyName
                        ?? maskBinding?.PropertyName
                        ?? effectivePbr.OcclusionSlot?.PropertyName,
                    maskLayout);
            if (resolvedMaskPackingKind == 0)
            {
                resolvedMaskPackingKind = effectivePbr.OcclusionSlot != null && effectivePbr.MetallicRoughnessOrMaskSlot == null
                    ? 4
                    : (effectivePbr.Workflow == MaterialPbrWorkflow.HdrpMaskMap
                        || MaterialPbrApproximationResolver.IsHdrpSubFamily(effectivePbr.SubFamily) ? 2 : 1);
            }
        }

        var rawColor = effectivePbr.BaseColor;
        if (colorMap != null
            && !colorMap.ContainsKey("_BaseColor")
            && !colorMap.ContainsKey("_Color")
            && MathF.Abs(rawColor.X - 1f) < 1e-4f
            && MathF.Abs(rawColor.Y - 1f) < 1e-4f
            && MathF.Abs(rawColor.Z - 1f) < 1e-4f)
        {
            foreach (var altColorKey in Scene3DSceneBuilder.MaterialColorPropertyNames)
            {
                if (colorMap.TryGetValue(altColorKey, out var altCol))
                {
                    rawColor = new Vector4(altCol.R, altCol.G, altCol.B, altCol.A);
                    break;
                }
            }
        }

        var baseColor = new Vector4(
            Clamp01OrFallback(rawColor.X, 1f),
            Clamp01OrFallback(rawColor.Y, 1f),
            Clamp01OrFallback(rawColor.Z, 1f),
            Clamp01OrFallback(rawColor.W, 1f));
        if (effectiveOverrides?.RendererTintColor is { } rendererTint)
        {
            baseColor = new Vector4(
                Clamp01OrFallback(baseColor.X * rendererTint.R, baseColor.X),
                Clamp01OrFallback(baseColor.Y * rendererTint.G, baseColor.Y),
                Clamp01OrFallback(baseColor.Z * rendererTint.B, baseColor.Z),
                Clamp01OrFallback(baseColor.W * rendererTint.A, baseColor.W));
        }

        bool isUnlit = effectivePbr.IsUnlit
            || effectivePbr.Workflow == MaterialPbrWorkflow.Unlit
            || (effectiveReconstructed?.IsUnlit == true)
            || shaderForwardPassIsAdditive
            || Scene3DSceneBuilder.IsAdditionalUnlitShaderName(effectiveShaderName);
        bool isToon = !isUnlit && (Scene3DSceneBuilder.InferIsToon(effectivePbr, resolvedMaterialName, effectiveShaderName) || hasToonProps);

        if (isToon && colorMap != null
            && !colorMap.ContainsKey("_BaseColor")
            && !colorMap.ContainsKey("_Color")
            && MathF.Abs(baseColor.X - 1f) < 1e-4f
            && MathF.Abs(baseColor.Y - 1f) < 1e-4f
            && MathF.Abs(baseColor.Z - 1f) < 1e-4f
            && (colorMap.TryGetValue("_1st_ShadeColor", out var shadeCol) || colorMap.TryGetValue("_ShadeColor", out shadeCol)))
        {
            baseColor = new Vector4(
                Clamp01OrFallback(shadeCol.R, 1f),
                Clamp01OrFallback(shadeCol.G, 1f),
                Clamp01OrFallback(shadeCol.B, 1f),
                Clamp01OrFallback(shadeCol.A, 1f));
        }

        if (hasBaseTex && baseColor.X < 0.01f && baseColor.Y < 0.01f && baseColor.Z < 0.01f)
        {
            baseColor = new Vector4(1f, 1f, 1f, Math.Clamp(baseColor.W, 0.2f, 1f));
        }

        float metallic;
        float roughness;
        if (!hasMaskTex && effectivePbr.MetallicRoughnessOrMaskSlot != null)
        {
            Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(effectivePbr, out metallic, out roughness);
        }
        else
        {
            metallic = Clamp01OrFallback(effectiveReconstructed?.Metallic ?? effectivePbr.Metallic, 0f);
            float minRoughness = ShaderConversionClassifier.IsHdrpShader(effectiveShaderName) || HasAuthoredSmoothnessOrRoughness(effectiveReconstructed)
                ? 0f
                : 0.04f;
            float rawRoughness = effectiveReconstructed?.Roughness ?? effectivePbr.Roughness;
            roughness = float.IsFinite(rawRoughness) ? Math.Clamp(rawRoughness, minRoughness, 1f) : 0.65f;
        }

        IReadOnlySet<string>? effectiveKeywords = keywordSet;
        if (effectiveKeywords == null && effectiveReconstructed?.ValidKeywords is { Count: > 0 } vk)
        {
            var kwSet = new HashSet<string>(vk, StringComparer.OrdinalIgnoreCase);
            if (effectiveReconstructed.InvalidKeywords is { Count: > 0 } ik)
            {
                foreach (var bad in ik)
                {
                    kwSet.Remove(bad);
                }
            }
            effectiveKeywords = kwSet;
        }

        var alphaMode = Scene3DSceneBuilder.ResolveEffectiveSceneAlphaMode(
            effectivePbr,
            resolvedMaterialName,
            effectiveShaderName,
            shaderHasCutoutTag: shaderHasCutoutTag,
            shaderHasTransparentTag: shaderHasTransparentTag,
            shaderForwardPassIsBlend: shaderForwardPassIsBlend,
            floats: floatMap,
            keywords: effectiveKeywords,
            textureSlotNames: textureSlotNames);

        float alphaCutoff = Scene3DSceneBuilder.ResolveEffectiveAlphaCutoff(
            effectiveReconstructed?.AlphaCutoff ?? effectivePbr.AlphaCutoff,
            floatMap);
        float normalScale = Scene3DSceneBuilder.ResolveEffectiveNormalScale(
            effectiveReconstructed?.NormalStrength ?? effectivePbr.NormalScale,
            floatMap);
        float detailNormalScale = float.IsFinite(effectiveReconstructed?.DetailNormal ?? 1f)
            ? (effectiveReconstructed?.DetailNormal ?? 1f)
            : 1f;
        float detailAlbedoScale = ResolveDetailAlbedoScale(effectiveReconstructed, floatMap);
        float occlusionStrength = Clamp01OrFallback(
            effectiveReconstructed?.AmbientOcclusion ?? effectivePbr.OcclusionStrength,
            1f);

        bool isDoubleSided = effectiveOverrides?.DoubleSidedOverride
            ?? (Scene3DSceneBuilder.InferIsDoubleSided(
                    effectivePbr,
                    alphaMode,
                    resolvedMaterialName,
                    effectiveShaderName,
                    floatMap,
                    shaderCullOff: shaderCullOff,
                    textureSlotNames: textureSlotNames)
                || (effectiveKeywords != null && effectiveKeywords.Contains("_DOUBLESIDED_ON")));
        bool isVertexColorMaterial = Scene3DSceneBuilder.InferIsVertexColorMaterial(effectiveShaderName, floatMap, effectiveKeywords);

        var emissionColor = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            effectiveReconstructed?.Emission ?? effectivePbr.EmissionColor,
            effectiveShaderName,
            colorMap,
            floatMap,
            effectiveKeywords,
            hasEmissionTex);
        if (hasEmissionTex && emissionColor.LengthSquared() <= 1e-6f)
        {
            emissionColor = Vector3.One;
        }

        bool hasSecondaryMaps = hasNormalTex || hasMaskTex || hasEmissionTex
            || hasDetailAlbedoTex || hasDetailNormalTex || hasHeightTex;
        bool hasMaterialOrShaderIdentity = !string.IsNullOrWhiteSpace(effectiveShaderName)
            || (!string.IsNullOrWhiteSpace(resolvedMaterialName) && effectivePbr.CanRenderVisualPreview);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit: isUnlit,
            isToon: isToon,
            hasDiffuseTexture: hasBaseTex,
            hasSecondaryPbrMaps: hasSecondaryMaps,
            hasMaterialOrShaderIdentity: hasMaterialOrShaderIdentity);

        bool effectivePreserveAlpha = preserveAlpha || alphaMode != MaterialPbrAlphaMode.Opaque;

        var baseUv = baseUvOverride
            ?? (baseBinding != null
                ? SanitizeUvScaleOffset(baseBinding.Scale.X, baseBinding.Scale.Y, baseBinding.Offset.X, baseBinding.Offset.Y)
                : SanitizeUvScaleOffset(effectivePbr.BaseColorScale.X, effectivePbr.BaseColorScale.Y, effectivePbr.BaseColorOffset.X, effectivePbr.BaseColorOffset.Y));
        var normalUv = normalUvOverride ?? ToUvVector(normalBinding);
        var maskUv = maskUvOverride ?? ToUvVector(maskBinding);
        var emissionUv = emissionUvOverride ?? ToUvVector(emissionBinding);
        var detailUv = detailUvOverride ?? ToUvVector(detailAlbedoBinding ?? detailNormalBinding);
        var heightUv = heightUvOverride ?? ToUvVector(heightBinding);

        var normalDescriptor = ResolveNormalDescriptor(
            directNormalTex, normalBinding?.PropertyName, effectiveShaderName, effectiveKeywords, normalScale, effectiveReconstructed?.PrimaryNormalMap);
        var detailNormalDescriptor = ResolveNormalDescriptor(
            directDetailNormalTex, detailNormalBinding?.PropertyName, effectiveShaderName, effectiveKeywords, detailNormalScale, effectiveReconstructed?.DetailNormalMap);

        bool smoothnessFromAlbedoAlpha = effectiveReconstructed?.SmoothnessTextureChannel == 1
            || resolvedMaskPackingKind == 9
            || (effectiveKeywords != null && effectiveKeywords.Contains("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A"))
            || (floatMap != null && floatMap.TryGetValue("_SmoothnessTextureChannel", out var stc) && stc >= 0.5f);

        bool isSpecularWorkflow = effectiveReconstructed?.Workflow == MaterialPbrWorkflow.SpecularGlossiness
            || effectivePbr.Workflow == MaterialPbrWorkflow.SpecularGlossiness
            || resolvedMaskPackingKind == 6;
        var specularColor = effectiveReconstructed?.Specular ?? effectivePbr.SpecularColor;
        if (!float.IsFinite(specularColor.X) || !float.IsFinite(specularColor.Y) || !float.IsFinite(specularColor.Z))
        {
            specularColor = DefaultSpecularColor;
        }

        var subsurfaceColor = Vector3.One;
        if (colorMap != null && colorMap.TryGetValue("_SubsurfaceColor", out var sssCol)
            && float.IsFinite(sssCol.R) && float.IsFinite(sssCol.G) && float.IsFinite(sssCol.B))
        {
            subsurfaceColor = new Vector3(MathF.Max(0f, sssCol.R), MathF.Max(0f, sssCol.G), MathF.Max(0f, sssCol.B));
        }

        var metallicRemap = effectiveReconstructed != null
            ? SanitizeRemap(effectiveReconstructed.MetallicRemapMin, effectiveReconstructed.MetallicRemapMax)
            : SanitizeRemap(effectivePbr.MetallicRemapMin, effectivePbr.MetallicRemapMax);
        var aoRemap = effectiveReconstructed != null
            ? SanitizeRemap(effectiveReconstructed.AoRemapMin, effectiveReconstructed.AoRemapMax)
            : SanitizeRemap(effectivePbr.AoRemapMin, effectivePbr.AoRemapMax);
        var smoothnessRemap = effectiveReconstructed != null
            ? SanitizeRemap(effectiveReconstructed.SmoothnessRemapMin, effectiveReconstructed.SmoothnessRemapMax)
            : SanitizeRemap(effectivePbr.SmoothnessRemapMin, effectivePbr.SmoothnessRemapMax);

        float heightScale = SanitizeFinite(effectiveReconstructed?.Height ?? 0f, 0f);
        float parallaxScale = SanitizeFinite(effectiveReconstructed?.Parallax ?? 0f, 0f);
        float clearCoat = Clamp01OrFallback(effectiveReconstructed?.ClearCoat ?? effectivePbr.ClearCoat, 0f);
        float clearCoatRoughness = Clamp01OrFallback(effectiveReconstructed?.ClearCoatRoughness ?? effectivePbr.ClearCoatRoughness, 0.15f);
        float anisotropy = SanitizeFinite(effectiveReconstructed?.Anisotropy ?? 0f, 0f);
        float transmission = Clamp01OrFallback(effectiveReconstructed?.Transmission ?? effectivePbr.Transmission, 0f);
        float ior = effectiveReconstructed != null && float.IsFinite(effectiveReconstructed.Ior) && effectiveReconstructed.Ior > 0f
            ? effectiveReconstructed.Ior
            : (float.IsFinite(effectivePbr.Ior) && effectivePbr.Ior > 0f ? effectivePbr.Ior : 1.5f);
        float subsurfaceMask = Clamp01OrFallback(effectiveReconstructed?.SubsurfaceScattering ?? 0f, 0f);
        float emissiveExposureWeight = floatMap != null && floatMap.TryGetValue("_EmissiveExposureWeight", out float rawEmExpWeight) && float.IsFinite(rawEmExpWeight)
            ? Math.Clamp(rawEmExpWeight, 0f, 1f)
            : Clamp01OrFallback(effectiveReconstructed?.EmissiveExposureWeight ?? effectivePbr.EmissiveExposureWeight, 1f);

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: hasBaseTex ? baseTexAssetId : string.Empty,
            UvScaleOffset: baseUv,
            PreserveAlpha: effectivePreserveAlpha,
            MaterialName: resolvedMaterialName,
            DirectTexture: directBaseTex,
            Metallic: metallic,
            Roughness: roughness,
            AlphaCutoff: alphaCutoff,
            AlphaMode: (int)alphaMode,
            IsUnlit: isUnlit,
            EmissionColor: emissionColor,
            NormalTextureAssetId: hasNormalTex ? normalTexAssetId : string.Empty,
            NormalScale: normalScale,
            MaskTextureAssetId: hasMaskTex ? maskTexAssetId : string.Empty,
            MaskPackingKind: resolvedMaskPackingKind,
            EmissionTextureAssetId: hasEmissionTex ? emissionTexAssetId : string.Empty,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: effectiveShaderName,
            MaterialAssetId: materialAssetId ?? string.Empty,
            MaterialSourceFileName: materialSourceFileName ?? string.Empty,
            MaterialPathId: materialPathId,
            DirectNormalTexture: directNormalTex,
            DirectMaskTexture: directMaskTex,
            DirectEmissionTexture: directEmissionTex,
            IsVertexColorMaterial: isVertexColorMaterial,
            HdrpLit: hdrpLitOverride ?? effectivePbr.HdrpLit)
        {
            ReconstructedMaterial = effectiveReconstructed,
            OcclusionStrength = occlusionStrength,
            BaseSampler = ResolveSampler(directBaseTex, baseBinding),
            NormalSampler = ResolveSampler(directNormalTex, normalBinding),
            MaskSampler = ResolveSampler(directMaskTex, maskBinding),
            EmissionSampler = ResolveSampler(directEmissionTex, emissionBinding),
            DetailAlbedoSampler = ResolveSampler(directDetailAlbedoTex, detailAlbedoBinding),
            DetailNormalSampler = ResolveSampler(directDetailNormalTex, detailNormalBinding),
            HeightSampler = ResolveSampler(directHeightTex, heightBinding),
            NormalMapDescriptor = normalDescriptor,
            DetailNormalMapDescriptor = detailNormalDescriptor,
            MaskPackedLayout = maskLayout,
            NormalUvScaleOffset = normalUv,
            MaskUvScaleOffset = maskUv,
            EmissionUvScaleOffset = emissionUv,
            DetailUvScaleOffset = detailUv,
            HeightUvScaleOffset = heightUv,
            BaseUvChannel = baseBinding?.UvChannel ?? 0,
            DetailUvChannel = detailAlbedoBinding?.UvChannel ?? detailNormalBinding?.UvChannel ?? 0,
            SmoothnessFromAlbedoAlpha = smoothnessFromAlbedoAlpha,
            MetallicRemap = metallicRemap,
            AoRemap = aoRemap,
            SmoothnessRemap = smoothnessRemap,
            IsSpecularWorkflow = isSpecularWorkflow,
            SpecularColor = specularColor,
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
            SubsurfaceColor = subsurfaceColor,
            EmissiveExposureWeight = emissiveExposureWeight,
            InstanceOverrides = effectiveOverrides,
            DetailAlbedoTextureAssetId = hasDetailAlbedoTex ? detailAlbedoTexAssetId : string.Empty,
            DirectDetailAlbedoTexture = directDetailAlbedoTex,
            DetailNormalTextureAssetId = hasDetailNormalTex ? detailNormalTexAssetId : string.Empty,
            DirectDetailNormalTexture = directDetailNormalTex,
            HeightTextureAssetId = hasHeightTex ? heightTexAssetId : string.Empty,
            DirectHeightTexture = directHeightTex
        };
    }

    private ReconstructedMaterial ReconstructMaterialChain(
        Material rootMat,
        MaterialInstanceOverrides? instanceOverrides,
        string? resolvedShaderName,
        Shader? resolvedShader)
    {
        return UnifiedMaterialReconstructor.Reconstruct(
            rootMat,
            ownerAwareParentResolver: (owner, pptr) =>
            {
                if (pptr == null || pptr.IsNull) return null;
                if (pptr.TryGet(out var loaded) && loaded != null) return loaded;
                if (!_host.AssetsManager.LazyLoading) return null;
                var h = _host.FindMaterialHandleForPPtr(owner, pptr);
                return h != null ? _host.ResolveSemanticRelationHandleForPreview(h) as Material : null;
            },
            instanceOverrides: instanceOverrides,
            resolvedShaderName: string.IsNullOrWhiteSpace(resolvedShaderName) ? null : resolvedShaderName,
            shaderResolver: pptr =>
            {
                if (resolvedShader != null) return resolvedShader;
                if (pptr == null || pptr.IsNull) return null;
                if (pptr.TryGet(out var loaded) && loaded != null) return loaded;
                if (!_host.AssetsManager.LazyLoading || !pptr.TryGetAssetsFile(out var shaderSf) || shaderSf == null) return null;
                var shHandle = _host.AssetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(shaderSf, pptr.m_PathID));
                return shHandle != null ? _host.ResolveSemanticRelationHandleForPreview(shHandle) as Shader : null;
            });
    }

    private List<Material> CollectMaterialVariantChain(Material rootMat)
    {
        var chain = new List<Material>(4);
        var seen = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        Material? cursor = rootMat;
        while (cursor != null && seen.Add(cursor))
        {
            chain.Add(cursor);
            if (cursor.m_Parent == null || cursor.m_Parent.IsNull) break;

            if (!cursor.m_Parent.TryGet(out var parentMat) && _host.AssetsManager.LazyLoading)
            {
                var parentHandle = _host.FindMaterialHandleForPPtr(cursor, cursor.m_Parent);
                parentMat = parentHandle != null ? _host.ResolveSemanticRelationHandleForPreview(parentHandle) as Material : null;
            }
            cursor = parentMat;
        }
        return chain;
    }

    private (Shader? Shader, string Name) ResolveVariantChainShader(List<Material> variantChain)
    {
        for (int m = 0; m < variantChain.Count; m++)
        {
            var shaderPtr = variantChain[m].m_Shader;
            if (shaderPtr == null || shaderPtr.IsNull) continue;
            if (shaderPtr.TryGet(out var loadedShader) && loadedShader != null)
            {
                string name = !string.IsNullOrWhiteSpace(loadedShader.m_ParsedForm?.m_Name)
                    ? loadedShader.m_ParsedForm!.m_Name.Trim()
                    : (loadedShader.m_Name ?? string.Empty).Trim();
                return (loadedShader, name);
            }

            if (_host.AssetsManager.LazyLoading && shaderPtr.TryGetAssetsFile(out var shaderSf) && shaderSf != null)
            {
                var shHandle = _host.AssetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(shaderSf, shaderPtr.m_PathID));
                if (shHandle != null)
                {
                    if (_host.ResolveSemanticRelationHandleForPreview(shHandle) is Shader lazyShader)
                    {
                        string name = !string.IsNullOrWhiteSpace(lazyShader.m_ParsedForm?.m_Name)
                            ? lazyShader.m_ParsedForm!.m_Name.Trim()
                            : (lazyShader.m_Name ?? shHandle.Name ?? string.Empty).Trim();
                        return (lazyShader, name);
                    }
                    if (!string.IsNullOrWhiteSpace(shHandle.Name))
                    {
                        return (null, shHandle.Name.Trim());
                    }
                }
            }
        }

        return (null, string.Empty);
    }

    private static Dictionary<string, UnityTexEnv> CollectEffectiveTexEnvsForChain(List<Material> variantChain)
    {
        var merged = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
        for (int m = 0; m < variantChain.Count; m++)
        {
            var envs = variantChain[m].m_SavedProperties?.m_TexEnvs;
            if (envs == null) continue;
            for (int i = 0; i < envs.Length; i++)
            {
                var key = envs[i].Key;
                var val = envs[i].Value;
                if (string.IsNullOrWhiteSpace(key) || val == null) continue;
                if (!merged.TryGetValue(key, out var existing))
                {
                    merged[key] = val;
                }
                else if (existing.m_Texture == null || existing.m_Texture.IsNull)
                {
                    merged[key] = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(existing, val);
                }
            }
        }
        return merged;
    }

    private static void CollectChainSurfaceState(
        List<Material> variantChain,
        out Dictionary<string, float> floatMap,
        out Dictionary<string, Color> colorMap,
        out Dictionary<string, string> tagMap,
        out HashSet<string> keywordSet,
        out int customRenderQueue,
        out bool hasToonProps)
    {
        floatMap = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        colorMap = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        tagMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        keywordSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        customRenderQueue = -1;
        hasToonProps = false;

        for (int m = 0; m < variantChain.Count; m++)
        {
            var cur = variantChain[m];
            if (customRenderQueue <= 0 && cur.m_CustomRenderQueue > 0)
            {
                customRenderQueue = cur.m_CustomRenderQueue;
            }

            if (cur.m_SavedProperties?.m_Floats is { Length: > 0 } rawFloats)
            {
                for (int i = 0; i < rawFloats.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(rawFloats[i].Key))
                    {
                        floatMap.TryAdd(rawFloats[i].Key, rawFloats[i].Value);
                    }
                }
            }
            if (cur.m_SavedProperties?.m_Ints is { Length: > 0 } rawInts)
            {
                for (int i = 0; i < rawInts.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(rawInts[i].Key))
                    {
                        floatMap.TryAdd(rawInts[i].Key, rawInts[i].Value);
                    }
                }
            }
            if (cur.m_SavedProperties?.m_Colors is { Length: > 0 } rawColors)
            {
                for (int i = 0; i < rawColors.Length; i++)
                {
                    var ck = rawColors[i].Key;
                    if (!string.IsNullOrWhiteSpace(ck))
                    {
                        colorMap.TryAdd(ck, rawColors[i].Value);
                        if (ck.Equals("_1st_ShadeColor", StringComparison.OrdinalIgnoreCase)
                            || ck.Equals("_2nd_ShadeColor", StringComparison.OrdinalIgnoreCase)
                            || ck.Equals("_ShadeColor", StringComparison.OrdinalIgnoreCase))
                        {
                            hasToonProps = true;
                        }
                    }
                }
            }
            if (cur.m_SavedProperties?.m_TexEnvs is { Length: > 0 } rawEnvs)
            {
                for (int i = 0; i < rawEnvs.Length; i++)
                {
                    var tk = rawEnvs[i].Key;
                    if (!string.IsNullOrWhiteSpace(tk)
                        && (tk.Equals("_1st_ShadeMap", StringComparison.OrdinalIgnoreCase)
                            || tk.Equals("_ShadeTexture", StringComparison.OrdinalIgnoreCase)
                            || tk.Equals("_ToonRamp", StringComparison.OrdinalIgnoreCase)
                            || tk.Equals("_RampTex", StringComparison.OrdinalIgnoreCase)
                            || tk.Equals("_ShadowRampTex", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasToonProps = true;
                    }
                }
            }
            if (cur.stringTagMap is { Length: > 0 } stags)
            {
                for (int i = 0; i < stags.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(stags[i].Key) && !string.IsNullOrWhiteSpace(stags[i].Value))
                    {
                        tagMap.TryAdd(stags[i].Key, stags[i].Value);
                    }
                }
            }
            if (cur.m_InvalidKeywords is { Length: > 0 } invKws)
            {
                for (int i = 0; i < invKws.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(invKws[i]))
                    {
                        invalidKeywords.Add(invKws[i]);
                    }
                }
            }
            if (cur.m_ValidKeywords is { Length: > 0 } valKws)
            {
                for (int i = 0; i < valKws.Length; i++)
                {
                    var kw = valKws[i];
                    if (!string.IsNullOrWhiteSpace(kw) && !invalidKeywords.Contains(kw))
                    {
                        keywordSet.Add(kw);
                    }
                }
            }
        }
    }

    private (string TexId, Texture2D? DirectTex, UnityTexEnv? MatchedEnv) ResolveUnifiedBaseTexture(List<Material> variantChain, MaterialPbrSurface pbr)
    {
        var (texId, directTex, matchedEnv) = ResolveChainSlotWithFallback(variantChain, pbr.BaseColorSlot?.PropertyName, MaterialPreviewBuilder.PreferredTextureSlots);
        if (string.IsNullOrEmpty(texId) && directTex == null)
        {
            (texId, directTex, matchedEnv) = ResolveChainSlotWithFallback(variantChain, null, Scene3DSceneBuilder.CustomDiffuseTextureSlotOrder);
        }
        if (string.IsNullOrEmpty(texId) && directTex == null)
        {
            for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texId) && directTex == null; m++)
            {
                var foundTex = _host.FindTextureForMaterial(variantChain[m]);
                if (foundTex != null)
                {
                    directTex = foundTex;
                    texId = _host.GetPreviewObjectKey(foundTex);
                }
            }
        }
        return (texId, directTex, matchedEnv);
    }

    private (string TexId, Texture2D? DirectTex, UnityTexEnv? MatchedEnv, int PackingKind, PackedChannelLayout? Layout) ResolveUnifiedMaskTexture(
        List<Material> variantChain,
        ReconstructedMaterial reconstructed,
        MaterialPbrSurface pbr,
        IReadOnlyDictionary<string, float>? numericProperties)
    {
        string maskTexId = string.Empty;
        Texture2D? directMaskTex = null;
        UnityTexEnv? maskEnv = null;

        if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
        {
            (maskTexId, directMaskTex, maskEnv) = ResolveChainSlot(variantChain, pbr.MetallicRoughnessOrMaskSlot!.PropertyName);
            if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
            {
                var layout = reconstructed.GetTextureBinding("MetallicRoughness")?.PackedLayout
                    ?? reconstructed.GetTextureBinding("MaskMap")?.PackedLayout
                    ?? reconstructed.GetTextureBinding("Specular")?.PackedLayout;
                return (maskTexId, directMaskTex, maskEnv, MapMaskPackingKind(reconstructed.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName, layout), layout);
            }
        }

        (string[] Slots, int Kind)[] orderedPackings =
        [
            (Scene3DSceneBuilder.HdrpMaskTextureSlotOrder, 2),
            (MraoMaskTextureSlotOrder, 8),
            (RmaMaskTextureSlotOrder, 7),
            (OrmMaskTextureSlotOrder, 5),
            (Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder, 3),
            (SpecGlossMaskTextureSlotOrder, 6),
            (Scene3DSceneBuilder.UnityMetallicGlossSlotOrder, 1)
        ];
        for (int p = 0; p < orderedPackings.Length; p++)
        {
            foreach (var slot in orderedPackings[p].Slots)
            {
                (maskTexId, directMaskTex, maskEnv) = ResolveChainSlot(variantChain, slot);
                if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
                {
                    var layout = PackedChannelMapResolver.Resolve(
                        reconstructed.UnityVersion, reconstructed.Pipeline, reconstructed.ShaderName,
                        reconstructed.ValidKeywords, numericProperties, slot, directMaskTex?.m_TextureFormat);
                    return (maskTexId, directMaskTex, maskEnv, MapMaskPackingKind(reconstructed.MaskPacking, slot, layout), layout);
                }
            }
        }

        (maskTexId, directMaskTex, maskEnv) = ResolveChainSlotWithFallback(variantChain, pbr.OcclusionSlot?.PropertyName, Scene3DSceneBuilder.OcclusionTextureSlotOrder);
        if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
        {
            var layout = reconstructed.GetTextureBinding("Occlusion")?.PackedLayout;
            return (maskTexId, directMaskTex, maskEnv, 4, layout);
        }

        return (string.Empty, null, null, 0, null);
    }

    private (string TexId, Texture2D? DirectTex, UnityTexEnv? MatchedEnv) ResolveChainSlotWithFallback(
        List<Material> variantChain,
        string? preferredSlot,
        IEnumerable<string> fallbackSlots)
    {
        var (texId, directTex, matchedEnv) = ResolveChainSlot(variantChain, preferredSlot);
        if (!string.IsNullOrEmpty(texId) || directTex != null)
        {
            return (texId, directTex, matchedEnv);
        }

        foreach (var slot in fallbackSlots)
        {
            (texId, directTex, matchedEnv) = ResolveChainSlot(variantChain, slot);
            if (!string.IsNullOrEmpty(texId) || directTex != null)
            {
                return (texId, directTex, matchedEnv);
            }
        }

        return (string.Empty, null, null);
    }

    private (string TexId, Texture2D? DirectTex, UnityTexEnv? MatchedEnv) ResolveChainSlot(
        List<Material> variantChain,
        string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return (string.Empty, null, null);
        }

        UnityTexEnv? childOverrideEnv = null;
        for (int m = 0; m < variantChain.Count; m++)
        {
            var owner = variantChain[m];
            var envs = owner.m_SavedProperties?.m_TexEnvs;
            if (envs == null) continue;
            for (int i = 0; i < envs.Length; i++)
            {
                if (!string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase)) continue;
                var env = envs[i].Value;
                if (env == null) continue;
                var pptr = env.m_Texture;
                if (pptr == null || pptr.IsNull)
                {
                    childOverrideEnv ??= env;
                    continue;
                }

                var effectiveEnv = childOverrideEnv != null
                    ? MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(childOverrideEnv, env)
                    : env;

                var handle = _host.FindTextureHandleForPPtr(owner, pptr);
                if (handle != null && !string.IsNullOrWhiteSpace(handle.UniqueID))
                {
                    Texture2D? loadedInMem = handle.RealObject as Texture2D;
                    if (loadedInMem == null && pptr.TryGet(out var resolved) && resolved is Texture2D t2d)
                    {
                        loadedInMem = t2d;
                    }
                    return (handle.UniqueID, loadedInMem, effectiveEnv);
                }

                var fallback = _host.ResolveTexturePPtrForPreview(owner, pptr);
                if (fallback != null)
                {
                    return (_host.GetPreviewObjectKey(fallback), fallback, effectiveEnv);
                }
            }
        }

        return (string.Empty, null, childOverrideEnv);
    }

    public Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null) =>
        BuildUnifiedPbrSurfaceFromResolvedSlot(slot, cacheFolder, cacheSignature, meshOrObjectNameHint, instanceOverrides: null);

    internal Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint,
        MaterialInstanceOverrides? instanceOverrides)
    {
        if (!string.IsNullOrWhiteSpace(slot.MaterialAssetId))
        {
            var matHandle = _host.ResolveMaterialHandleByAssetIdForPreview(slot.MaterialAssetId);
            if (matHandle?.RealObject is Material loadedInMem)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedInMem, cacheFolder, cacheSignature, meshOrObjectNameHint, instanceOverrides);
            }

            if (matHandle != null && _host.ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedMat, cacheFolder, cacheSignature, meshOrObjectNameHint, instanceOverrides);
            }
        }

        Scene3DSceneBuilder.TrySplitAssetUniqueId(slot.MaterialAssetId, out var matSfName, out var matPathId);
        var cached = ReadCachedMaterialTextureSlots(slot, cacheFolder, cacheSignature);

        string baseTexId = !string.IsNullOrWhiteSpace(slot.MainTextureAssetId)
            && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(slot.MainTextureSlotName)
            ? slot.MainTextureAssetId
            : string.Empty;
        string matName = !string.IsNullOrWhiteSpace(slot.MaterialName)
            ? slot.MaterialName
            : (!string.IsNullOrWhiteSpace(slot.MaterialAssetId) ? _host.GetPreviewHandleName(slot.MaterialAssetId, "Material") : string.Empty);

        var inferredAlpha = Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), matName, cached.ShaderName);
        bool preserveAlpha = _host.ShouldPreserveResolvedSlotTextureAlphaForPreview(slot, meshOrObjectNameHint)
            || inferredAlpha != MaterialPbrAlphaMode.Opaque;
        var effectiveAlpha = preserveAlpha && inferredAlpha == MaterialPbrAlphaMode.Opaque ? MaterialPbrAlphaMode.Mask : inferredAlpha;
        bool isUnlit = !string.IsNullOrWhiteSpace(cached.ShaderName) && cached.ShaderName.Contains("unlit", StringComparison.OrdinalIgnoreCase);
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(null, matName, cached.ShaderName);
        bool isDoubleSided = instanceOverrides?.DoubleSidedOverride
            ?? Scene3DSceneBuilder.InferIsDoubleSided(null, effectiveAlpha, matName, cached.ShaderName);
        bool hasSecondaryMaps = !string.IsNullOrEmpty(cached.NormalTexId)
            || !string.IsNullOrEmpty(cached.MaskTexId)
            || !string.IsNullOrEmpty(cached.EmissionTexId)
            || !string.IsNullOrEmpty(cached.DetailAlbedoTexId)
            || !string.IsNullOrEmpty(cached.DetailNormalTexId)
            || !string.IsNullOrEmpty(cached.HeightTexId);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit, isToon,
            hasDiffuseTexture: !string.IsNullOrEmpty(baseTexId),
            hasSecondaryPbrMaps: hasSecondaryMaps,
            hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(cached.ShaderName) || !string.IsNullOrWhiteSpace(matName));

        var baseColor = new Vector4(
            _host.ClampPreviewColor(slot.BaseColorR),
            _host.ClampPreviewColor(slot.BaseColorG),
            _host.ClampPreviewColor(slot.BaseColorB),
            _host.ClampPreviewColor(slot.BaseColorA));
        if (instanceOverrides?.RendererTintColor is { } rendererTint)
        {
            baseColor = new Vector4(
                _host.ClampPreviewColor(baseColor.X * rendererTint.R),
                _host.ClampPreviewColor(baseColor.Y * rendererTint.G),
                _host.ClampPreviewColor(baseColor.Z * rendererTint.B),
                _host.ClampPreviewColor(baseColor.W * rendererTint.A));
        }

        var decisions = new List<MaterialPropertyDecision>(2)
        {
            new(
                PropertyKey: "MaterialSource",
                TargetSlot: "Surface",
                Source: MaterialPropertySource.FallbackDefault,
                SourcePropertyName: slot.MaterialAssetId ?? string.Empty,
                ValueSummary: "SQLite lightweight slot fallback",
                Reason: "Material asset could not be loaded; preserving available cached texture slots and transforms without overriding missing scalars.")
        };
        if (cached.MaskPackingKind != 0)
        {
            decisions.Add(new MaterialPropertyDecision(
                PropertyKey: "MaskPacking",
                TargetSlot: "MaskMap",
                Source: MaterialPropertySource.InferredFromPipelineVersion,
                SourcePropertyName: cached.MaskSlotName,
                ValueSummary: $"Kind={cached.MaskPackingKind}",
                Reason: "Inferred mask channel layout from cached slot name."));
        }

        var fallbackReconstructed = new ReconstructedMaterial
        {
            MaterialName = matName,
            SourceFile = matSfName,
            PathId = matPathId,
            ShaderName = cached.ShaderName,
            Pipeline = PackedChannelMapResolver.InferPipeline(cached.ShaderName),
            AlphaMode = effectiveAlpha,
            IsUnlit = isUnlit,
            IsDoubleSided = isDoubleSided,
            RenderQueue = -1,
            BaseColor = baseColor,
            Albedo = baseColor,
            Emission = !string.IsNullOrEmpty(cached.EmissionTexId) ? Vector3.One : Vector3.Zero,
            InstanceOverrides = instanceOverrides,
            Decisions = decisions
        };

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: baseTexId,
            UvScaleOffset: cached.UvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: matName,
            AlphaMode: (int)effectiveAlpha,
            IsUnlit: isUnlit,
            EmissionColor: !string.IsNullOrEmpty(cached.EmissionTexId) ? Vector3.One : default,
            NormalTextureAssetId: cached.NormalTexId,
            MaskTextureAssetId: cached.MaskTexId,
            MaskPackingKind: cached.MaskPackingKind,
            EmissionTextureAssetId: cached.EmissionTexId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: cached.ShaderName,
            MaterialAssetId: slot.MaterialAssetId ?? string.Empty,
            MaterialSourceFileName: matSfName,
            MaterialPathId: matPathId)
        {
            ReconstructedMaterial = fallbackReconstructed,
            NormalUvScaleOffset = cached.NormalUvScaleOffset,
            MaskUvScaleOffset = cached.MaskUvScaleOffset,
            EmissionUvScaleOffset = cached.EmissionUvScaleOffset,
            DetailUvScaleOffset = cached.DetailUvScaleOffset,
            HeightUvScaleOffset = cached.HeightUvScaleOffset,
            DetailAlbedoTextureAssetId = cached.DetailAlbedoTexId,
            DetailNormalTextureAssetId = cached.DetailNormalTexId,
            HeightTextureAssetId = cached.HeightTexId,
            InstanceOverrides = instanceOverrides
        };
    }

    private readonly record struct CachedMaterialSlotData(
        string NormalTexId,
        string MaskTexId,
        string MaskSlotName,
        int MaskPackingKind,
        string EmissionTexId,
        string DetailAlbedoTexId,
        string DetailNormalTexId,
        string HeightTexId,
        string ShaderName,
        Vector4 UvScaleOffset,
        Vector4 NormalUvScaleOffset,
        Vector4 MaskUvScaleOffset,
        Vector4 EmissionUvScaleOffset,
        Vector4 DetailUvScaleOffset,
        Vector4 HeightUvScaleOffset);

    private CachedMaterialSlotData ReadCachedMaterialTextureSlots(ResolvedMeshSubMeshMaterial slot, string? cacheFolder, string? cacheSignature)
    {
        string normalTexId = string.Empty;
        string maskTexId = string.Empty;
        string maskSlotName = string.Empty;
        int maskPackingKind = 0;
        string emissionTexId = string.Empty;
        string detailAlbedoTexId = string.Empty;
        string detailNormalTexId = string.Empty;
        string heightTexId = string.Empty;
        string shaderName = string.Empty;
        var uvScaleOffset = IdentityUv;
        var normalUv = IdentityUv;
        var maskUv = IdentityUv;
        var emissionUv = IdentityUv;
        var detailUv = IdentityUv;
        var heightUv = IdentityUv;

        if (string.IsNullOrWhiteSpace(slot.MaterialAssetId)
            || string.IsNullOrWhiteSpace(cacheFolder)
            || string.IsNullOrWhiteSpace(cacheSignature))
        {
            return new CachedMaterialSlotData(
                normalTexId, maskTexId, maskSlotName, maskPackingKind, emissionTexId,
                detailAlbedoTexId, detailNormalTexId, heightTexId, shaderName,
                uvScaleOffset, normalUv, maskUv, emissionUv, detailUv, heightUv);
        }

        var cachedMat = _host.SqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, slot.MaterialAssetId);
        if (cachedMat != null)
        {
            shaderName = cachedMat.ShaderName ?? string.Empty;
        }

        string rockDetailNormalTexId = string.Empty;
        var rockDetailNormalUv = IdentityUv;
        string candidateDetailNormalTexId = string.Empty;
        var candidateDetailNormalUv = IdentityUv;
        var texSlots = _host.SqliteCache.LoadMaterialTextureSlots(cacheFolder, cacheSignature, slot.MaterialAssetId);
        for (int i = 0; i < texSlots.Count; i++)
        {
            var ts = texSlots[i];
            if (string.IsNullOrWhiteSpace(ts.SlotName) || string.IsNullOrWhiteSpace(ts.TextureAssetId)) continue;
            var slotUv = SanitizeUvScaleOffset(ts.ScaleX, ts.ScaleY, ts.OffsetX, ts.OffsetY);
            if (string.Equals(ts.SlotName, slot.MainTextureSlotName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ts.TextureAssetId, slot.MainTextureAssetId, StringComparison.Ordinal))
            {
                uvScaleOffset = slotUv;
            }
            else if (string.Equals(ts.SlotName, "_RockDetailNormal", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(rockDetailNormalTexId))
                {
                    rockDetailNormalTexId = ts.TextureAssetId;
                    rockDetailNormalUv = slotUv;
                }
            }
            else if (string.IsNullOrEmpty(normalTexId) && PrimaryNormalTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                normalTexId = ts.TextureAssetId;
                normalUv = slotUv;
            }
            else if (string.IsNullOrEmpty(candidateDetailNormalTexId) && DetailNormalTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                candidateDetailNormalTexId = ts.TextureAssetId;
                candidateDetailNormalUv = slotUv;
            }
            else if (string.IsNullOrEmpty(detailAlbedoTexId) && DetailAlbedoTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                detailAlbedoTexId = ts.TextureAssetId;
                detailUv = slotUv;
            }
            else if (string.IsNullOrEmpty(heightTexId) && HeightTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                heightTexId = ts.TextureAssetId;
                heightUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.HdrpMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 2;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && MraoMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 8;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && RmaMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 7;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && OrmMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 5;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 3;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && SpecGlossMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 6;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.UnityMetallicGlossSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 1;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.OcclusionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskSlotName = ts.SlotName;
                maskPackingKind = 4;
                maskUv = slotUv;
            }
            else if (string.IsNullOrEmpty(emissionTexId) && Scene3DSceneBuilder.EmissionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                emissionTexId = ts.TextureAssetId;
                emissionUv = slotUv;
            }
        }

        if (string.IsNullOrEmpty(normalTexId) && !string.IsNullOrEmpty(rockDetailNormalTexId))
        {
            normalTexId = rockDetailNormalTexId;
            normalUv = rockDetailNormalUv;
        }

        if (!string.IsNullOrEmpty(normalTexId))
        {
            if (!string.IsNullOrEmpty(candidateDetailNormalTexId)
                && !string.Equals(candidateDetailNormalTexId, normalTexId, StringComparison.Ordinal))
            {
                detailNormalTexId = candidateDetailNormalTexId;
                if (string.IsNullOrEmpty(detailAlbedoTexId))
                {
                    detailUv = candidateDetailNormalUv;
                }
            }
            else if (!string.IsNullOrEmpty(rockDetailNormalTexId)
                && !string.Equals(rockDetailNormalTexId, normalTexId, StringComparison.Ordinal))
            {
                detailNormalTexId = rockDetailNormalTexId;
                if (string.IsNullOrEmpty(detailAlbedoTexId))
                {
                    detailUv = rockDetailNormalUv;
                }
            }
        }

        return new CachedMaterialSlotData(
            normalTexId, maskTexId, maskSlotName, maskPackingKind, emissionTexId,
            detailAlbedoTexId, detailNormalTexId, heightTexId, shaderName,
            uvScaleOffset, normalUv, maskUv, emissionUv, detailUv, heightUv);
    }

    private static bool HasAuthoredSmoothnessOrRoughness(ReconstructedMaterial? reconstructed)
    {
        if (reconstructed == null) return false;
        for (int i = 0; i < reconstructed.Decisions.Count; i++)
        {
            var d = reconstructed.Decisions[i];
            if ((d.TargetSlot.Equals("Smoothness", StringComparison.OrdinalIgnoreCase)
                    || d.TargetSlot.Equals("Roughness", StringComparison.OrdinalIgnoreCase))
                && d.Source is MaterialPropertySource.Authored
                    or MaterialPropertySource.InheritedFromVariant
                    or MaterialPropertySource.InstanceOverride)
            {
                return true;
            }
        }
        return false;
    }

    private static NormalMapDescriptor? ResolveNormalDescriptor(
        Texture2D? directTex,
        string? propertyName,
        string? shaderName,
        IReadOnlySet<string>? keywords,
        float normalScale,
        NormalMapDescriptor? existing)
    {
        if (directTex != null)
        {
            var orientation = existing?.VerticalOrientation;
            return NormalMapReconstruction.Classify(
                directTex.m_TextureFormat,
                directTex.m_Name,
                propertyName,
                shaderName,
                keywords,
                normalScale: normalScale,
                explicitOrientation: orientation);
        }

        return existing;
    }

    private static MaterialSamplerSettings? ResolveSampler(Texture2D? directTex, MaterialTextureBinding? binding)
    {
        if (directTex != null)
        {
            var fromTex = MaterialSamplerSettings.FromTexture(directTex);
            if (fromTex.HasExplicitSettings)
            {
                return fromTex;
            }
        }

        return binding?.Sampler;
    }

    private static Vector4 ToUvVector(MaterialTextureBinding? binding)
    {
        if (binding == null)
        {
            return IdentityUv;
        }
        return SanitizeUvScaleOffset(binding.Scale.X, binding.Scale.Y, binding.Offset.X, binding.Offset.Y);
    }

    private static Vector4 SanitizeUvScaleOffset(float sx, float sy, float ox, float oy)
    {
        float safeSx = float.IsFinite(sx) && MathF.Abs(sx) > 1e-5f ? sx : 1f;
        float safeSy = float.IsFinite(sy) && MathF.Abs(sy) > 1e-5f ? sy : 1f;
        float safeOx = float.IsFinite(ox) ? ox : 0f;
        float safeOy = float.IsFinite(oy) ? oy : 0f;
        return new Vector4(safeSx, safeSy, safeOx, safeOy);
    }

    private static Vector2 SanitizeRemap(float min, float max)
    {
        float safeMin = float.IsFinite(min) ? Math.Clamp(min, 0f, 1f) : 0f;
        float safeMax = float.IsFinite(max) ? Math.Clamp(max, 0f, 1f) : 1f;
        return safeMax < safeMin ? IdentityRemap : new Vector2(safeMin, safeMax);
    }

    private static float Clamp01OrFallback(float value, float fallback)
        => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : fallback;

    internal static float ResolveDetailAlbedoScale(
        ReconstructedMaterial? recon,
        IReadOnlyDictionary<string, float>? floatMap = null,
        float fallbackScale = 1f)
    {
        if (floatMap != null && floatMap.TryGetValue("_DetailAlbedoScale", out var das) && float.IsFinite(das))
        {
            return das;
        }

        if (recon != null)
        {
            for (int i = 0; i < recon.Decisions.Count; i++)
            {
                var decision = recon.Decisions[i];
                if (string.Equals(decision.PropertyKey, "DetailAlbedo", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(decision.SourcePropertyName, "_DetailAlbedoScale", StringComparison.OrdinalIgnoreCase)
                    && float.TryParse(decision.ValueSummary, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    && float.IsFinite(parsed))
                {
                    return parsed;
                }
            }

            var detail = recon.DetailAlbedo;
            if (float.IsFinite(detail.X) && float.IsFinite(detail.Y) && float.IsFinite(detail.Z))
            {
                if (MathF.Abs(detail.X - detail.Y) <= 1e-5f && MathF.Abs(detail.Y - detail.Z) <= 1e-5f)
                {
                    return detail.X;
                }

                return 0.2126f * detail.X + 0.7152f * detail.Y + 0.0722f * detail.Z;
            }
        }

        return float.IsFinite(fallbackScale) ? fallbackScale : 1f;
    }

    private static float SanitizeFinite(float value, float fallback)
        => float.IsFinite(value) ? value : fallback;
}
