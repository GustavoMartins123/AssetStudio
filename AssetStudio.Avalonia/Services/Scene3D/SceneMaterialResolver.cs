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
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class SceneMaterialResolver(ISceneSurfaceHost _host)
{
    public Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null)
    {
        var displayMat = _host.ResolveMaterialForPreview(rootMat) ?? rootMat;
        var pbr = MaterialPbrApproximationResolver.Resolve(displayMat);

        var (baseTexId, directBaseTex) = ResolveUnifiedBaseTexture(displayMat, pbr);
        var (normalTexId, directNormalTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.NormalSlot?.PropertyName, Scene3DSceneBuilder.NormalTextureSlotOrder);
        var (maskTexId, directMaskTex, maskPackingKind) = ResolveUnifiedMaskTexture(displayMat, pbr);
        var (emissionTexId, directEmissionTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.EmissionSlot?.PropertyName, Scene3DSceneBuilder.EmissionTextureSlotOrder);

        string matSfName = rootMat.assetsFile?.fileName ?? string.Empty;
        string matAssetId = rootMat.assetsFile != null ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID) : string.Empty;
        bool preserveAlpha = _host.IsDecalMeshOrObjectName(meshOrObjectNameHint) || _host.ShouldPreserveMaterialTextureAlpha(displayMat);

        var surface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: pbr,
            materialName: rootMat.m_Name ?? string.Empty,
            materialSourceFileName: matSfName,
            materialPathId: rootMat.m_PathID,
            materialAssetId: matAssetId,
            baseTexAssetId: baseTexId,
            normalTexAssetId: normalTexId,
            maskTexAssetId: maskTexId,
            maskPackingKind: maskPackingKind,
            emissionTexAssetId: emissionTexId,
            preserveAlpha: preserveAlpha);

        return surface with
        {
            DirectTexture = directBaseTex,
            DirectNormalTexture = directNormalTex,
            DirectMaskTexture = directMaskTex,
            HdrpLit = pbr.HdrpLit?.ResolveMaps(map =>
            {
                string textureId = string.Empty;
                Texture2D? texture = null;
                TryResolveMaterialSlotTexture(displayMat, map.Property, ref textureId, ref texture);
                return map with { AssetId = textureId, Texture = texture };
            }),
            DirectEmissionTexture = directEmissionTex
        };
    }

    private (string TexId, Texture2D? DirectTex) ResolveUnifiedBaseTexture(Material displayMat, MaterialPbrSurface pbr)
    {
        var (texId, directTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.BaseColorSlot?.PropertyName, MaterialPreviewBuilder.PreferredTextureSlots);
        if (string.IsNullOrEmpty(texId) && directTex == null)
        {
            var foundTex = _host.FindTextureForMaterial(displayMat);
            if (foundTex != null)
            {
                directTex = foundTex;
                texId = _host.GetPreviewObjectKey(foundTex);
            }
        }
        return (texId, directTex);
    }

    private (string TexId, Texture2D? DirectTex, int PackingKind) ResolveUnifiedMaskTexture(Material displayMat, MaterialPbrSurface pbr)
    {
        string maskTexId = string.Empty;
        Texture2D? directMaskTex = null;
        int maskPackingKind = 0;

        if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
        {
            TryResolveMaterialSlotTexture(displayMat, pbr.MetallicRoughnessOrMaskSlot!.PropertyName, ref maskTexId, ref directMaskTex);
            if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
            {
                return (maskTexId, directMaskTex, Scene3DSceneBuilder.MapMaskPackingKind(pbr.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName));
            }
        }

        (string[] Slots, int Kind)[] orderedPackings =
        [
            (Scene3DSceneBuilder.HdrpMaskTextureSlotOrder, 2),
            (Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder, 3),
            (Scene3DSceneBuilder.UnityMetallicGlossSlotOrder, 1)
        ];
        for (int p = 0; p < orderedPackings.Length; p++)
        {
            foreach (var slot in orderedPackings[p].Slots)
            {
                TryResolveMaterialSlotTexture(displayMat, slot, ref maskTexId, ref directMaskTex);
                if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
                {
                    return (maskTexId, directMaskTex, orderedPackings[p].Kind);
                }
            }
        }

        (maskTexId, directMaskTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.OcclusionSlot?.PropertyName, Scene3DSceneBuilder.OcclusionTextureSlotOrder);
        if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
        {
            maskPackingKind = 4;
        }
        return (maskTexId, directMaskTex, maskPackingKind);
    }

    private (string TexId, Texture2D? DirectTex) ResolveUnifiedSlotWithFallback(
        Material displayMat,
        string? preferredSlot,
        IEnumerable<string> fallbackSlots)
    {
        string texId = string.Empty;
        Texture2D? directTex = null;
        TryResolveMaterialSlotTexture(displayMat, preferredSlot, ref texId, ref directTex);
        if (string.IsNullOrEmpty(texId) && directTex == null)
        {
            foreach (var slot in fallbackSlots)
            {
                TryResolveMaterialSlotTexture(displayMat, slot, ref texId, ref directTex);
                if (!string.IsNullOrEmpty(texId) || directTex != null) break;
            }
        }
        return (texId, directTex);
    }

    private void TryResolveMaterialSlotTexture(
        Material displayMat,
        string? slotName,
        ref string texId,
        ref Texture2D? directTex)
    {
        if (string.IsNullOrWhiteSpace(slotName) || !string.IsNullOrEmpty(texId) || directTex != null)
        {
            return;
        }

        var envs = displayMat.m_SavedProperties?.m_TexEnvs;
        if (envs == null) return;
        for (int i = 0; i < envs.Length; i++)
        {
            if (!string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase)) continue;
            var pptr = envs[i].Value?.m_Texture;
            if (pptr == null || pptr.IsNull) continue;

            var handle = _host.FindTextureHandleForPPtr(displayMat, pptr);
            if (handle != null && !string.IsNullOrWhiteSpace(handle.UniqueID))
            {
                texId = handle.UniqueID;
                return;
            }

            var fallback = _host.ResolveTexturePPtrForPreview(displayMat, pptr);
            if (fallback != null)
            {
                directTex = fallback;
                texId = _host.GetPreviewObjectKey(fallback);
                return;
            }
        }
    }

    public Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null)
    {
        if (!string.IsNullOrWhiteSpace(slot.MaterialAssetId))
        {
            var matHandle = _host.ResolveMaterialHandleByAssetIdForPreview(slot.MaterialAssetId);
            if (matHandle?.RealObject is Material loadedInMem)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedInMem, cacheFolder, cacheSignature, meshOrObjectNameHint);
            }

            if (matHandle != null && _host.ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedMat, cacheFolder, cacheSignature, meshOrObjectNameHint);
            }
        }

        Scene3DSceneBuilder.TrySplitAssetUniqueId(slot.MaterialAssetId, out var matSfName, out var matPathId);
        var (normalTexId, maskTexId, maskPackingKind, emissionTexId, shaderName, uvScaleOffset) =
            ReadCachedMaterialTextureSlots(slot, cacheFolder, cacheSignature);

        string baseTexId = !string.IsNullOrWhiteSpace(slot.MainTextureAssetId)
            && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(slot.MainTextureSlotName)
            ? slot.MainTextureAssetId
            : string.Empty;
        string matName = !string.IsNullOrWhiteSpace(slot.MaterialName)
            ? slot.MaterialName
            : (!string.IsNullOrWhiteSpace(slot.MaterialAssetId) ? _host.GetPreviewHandleName(slot.MaterialAssetId, "Material") : string.Empty);

        var inferredAlpha = Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), matName, shaderName);
        bool preserveAlpha = _host.ShouldPreserveResolvedSlotTextureAlphaForPreview(slot, meshOrObjectNameHint)
            || inferredAlpha != MaterialPbrAlphaMode.Opaque;
        var effectiveAlpha = preserveAlpha && inferredAlpha == MaterialPbrAlphaMode.Opaque ? MaterialPbrAlphaMode.Mask : inferredAlpha;
        bool isUnlit = !string.IsNullOrWhiteSpace(shaderName) && shaderName.Contains("unlit", StringComparison.OrdinalIgnoreCase);
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(null, matName, shaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(null, effectiveAlpha, matName, shaderName);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit, isToon,
            hasDiffuseTexture: !string.IsNullOrEmpty(baseTexId),
            hasSecondaryPbrMaps: !string.IsNullOrEmpty(normalTexId) || !string.IsNullOrEmpty(maskTexId) || !string.IsNullOrEmpty(emissionTexId),
            hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(shaderName) || !string.IsNullOrWhiteSpace(matName));

        var baseColor = new Vector4(
            _host.ClampPreviewColor(slot.BaseColorR),
            _host.ClampPreviewColor(slot.BaseColorG),
            _host.ClampPreviewColor(slot.BaseColorB),
            _host.ClampPreviewColor(slot.BaseColorA));

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: baseTexId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: matName,
            AlphaMode: (int)effectiveAlpha,
            IsUnlit: isUnlit,
            EmissionColor: !string.IsNullOrEmpty(emissionTexId) ? Vector3.One : default,
            NormalTextureAssetId: normalTexId,
            MaskTextureAssetId: maskTexId,
            MaskPackingKind: maskPackingKind,
            EmissionTextureAssetId: emissionTexId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: shaderName,
            MaterialAssetId: slot.MaterialAssetId ?? string.Empty,
            MaterialSourceFileName: matSfName,
            MaterialPathId: matPathId);
    }

    private (string NormalTexId, string MaskTexId, int MaskPackingKind, string EmissionTexId, string ShaderName, Vector4 UvScaleOffset)
        ReadCachedMaterialTextureSlots(ResolvedMeshSubMeshMaterial slot, string? cacheFolder, string? cacheSignature)
    {
        string normalTexId = string.Empty;
        string maskTexId = string.Empty;
        int maskPackingKind = 0;
        string emissionTexId = string.Empty;
        string shaderName = string.Empty;
        var uvScaleOffset = new Vector4(1f, 1f, 0f, 0f);

        if (string.IsNullOrWhiteSpace(slot.MaterialAssetId)
            || string.IsNullOrWhiteSpace(cacheFolder)
            || string.IsNullOrWhiteSpace(cacheSignature))
        {
            return (normalTexId, maskTexId, maskPackingKind, emissionTexId, shaderName, uvScaleOffset);
        }

        var cachedMat = _host.SqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, slot.MaterialAssetId);
        if (cachedMat != null)
        {
            shaderName = cachedMat.ShaderName ?? string.Empty;
        }

        var texSlots = _host.SqliteCache.LoadMaterialTextureSlots(cacheFolder, cacheSignature, slot.MaterialAssetId);
        for (int i = 0; i < texSlots.Count; i++)
        {
            var ts = texSlots[i];
            if (string.IsNullOrWhiteSpace(ts.SlotName) || string.IsNullOrWhiteSpace(ts.TextureAssetId)) continue;
            if (string.Equals(ts.SlotName, slot.MainTextureSlotName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ts.TextureAssetId, slot.MainTextureAssetId, StringComparison.Ordinal))
            {
                float sx = float.IsFinite(ts.ScaleX) && MathF.Abs(ts.ScaleX) > 1e-5f ? ts.ScaleX : 1f;
                float sy = float.IsFinite(ts.ScaleY) && MathF.Abs(ts.ScaleY) > 1e-5f ? ts.ScaleY : 1f;
                float ox = float.IsFinite(ts.OffsetX) ? ts.OffsetX : 0f;
                float oy = float.IsFinite(ts.OffsetY) ? ts.OffsetY : 0f;
                uvScaleOffset = new Vector4(sx, sy, ox, oy);
            }
            else if (string.IsNullOrEmpty(normalTexId) && Scene3DSceneBuilder.NormalTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                normalTexId = ts.TextureAssetId;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.HdrpMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 2;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 3;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.UnityMetallicGlossSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 1;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.OcclusionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 4;
            }
            else if (string.IsNullOrEmpty(emissionTexId) && Scene3DSceneBuilder.EmissionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                emissionTexId = ts.TextureAssetId;
            }
        }

        return (normalTexId, maskTexId, maskPackingKind, emissionTexId, shaderName, uvScaleOffset);
    }
}
