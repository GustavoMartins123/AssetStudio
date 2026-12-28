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

internal sealed class EagerSceneSurfaceResolver
{
    private readonly ISceneSurfaceHost _host;
    private readonly SceneMaterialResolver _materialResolver;
    private readonly string? _cacheFolder;
    private readonly string? _cacheSignature;
    private readonly Dictionary<string, Scene3DResolvedSurface?> _surfaceByMatPtrKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Scene3DResolvedSurface?> _surfaceByMatAssetId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ResolvedMeshSubMeshMaterial>> _resolvedSlotsByMeshRendererKey = new(StringComparer.Ordinal);

    public EagerSceneSurfaceResolver(ISceneSurfaceHost host, string? cacheFolder, string? cacheSignature)
    {
        _host = host;
        _materialResolver = new SceneMaterialResolver(host);
        _cacheFolder = cacheFolder;
        _cacheSignature = cacheSignature;
    }

    public Scene3DResolvedSurface? ResolveForRendererSlot(Renderer renderer, Mesh mesh, int slotIndex)
    {
        if (slotIndex < 0) return null;
        var instanceOverrides = SceneMaterialResolver.BuildRendererInstanceOverrides(renderer, slotIndex);
        var matPtr = SelectMaterialPPtr(renderer, slotIndex);
        if (matPtr != null && !matPtr.IsNull)
        {
            var ptrKey = $"{renderer.assetsFile?.originalPath ?? string.Empty}|{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
            if (!_surfaceByMatPtrKey.TryGetValue(ptrKey, out var resolved))
            {
                resolved = ResolveFromMaterialPPtr(renderer, matPtr);
                _surfaceByMatPtrKey[ptrKey] = resolved;
            }
            // A shared pointer miss says nothing about this renderer's indexed slot.
            if (resolved != null) return ApplyInstanceOverrides(resolved, instanceOverrides);
        }

        var fromCache = TryResolveFromMeshMaterialCache(renderer, mesh, slotIndex);
        return fromCache != null ? ApplyInstanceOverrides(fromCache, instanceOverrides) : null;
    }

    private static Scene3DResolvedSurface ApplyInstanceOverrides(
        Scene3DResolvedSurface surface,
        MaterialInstanceOverrides? instanceOverrides)
    {
        if (instanceOverrides == null)
        {
            return surface;
        }

        var baseColor = surface.BaseColor;
        var isDoubleSided = surface.IsDoubleSided;
        float metallic = surface.Metallic;
        float roughness = surface.Roughness;
        float alphaCutoff = surface.AlphaCutoff;
        float normalScale = surface.NormalScale;
        float occlusionStrength = surface.OcclusionStrength;
        var emissionColor = surface.EmissionColor;
        float detailNormalScale = surface.DetailNormalScale;
        float detailAlbedoScale = surface.DetailAlbedoScale;
        float heightScale = surface.HeightScale;
        float parallaxScale = surface.ParallaxScale;
        float clearCoat = surface.ClearCoat;
        float anisotropy = surface.Anisotropy;
        float transmission = surface.Transmission;
        float subsurfaceMask = surface.SubsurfaceMask;

        if (instanceOverrides.ColorOverrides is { Count: > 0 } colorOverrides)
        {
            foreach (var kv in colorOverrides)
            {
                if (string.Equals(kv.Key, "_BaseColor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Key, "_Color", StringComparison.OrdinalIgnoreCase))
                {
                    baseColor = new Vector4(
                        float.IsFinite(kv.Value.R) ? Math.Clamp(kv.Value.R, 0f, 1f) : baseColor.X,
                        float.IsFinite(kv.Value.G) ? Math.Clamp(kv.Value.G, 0f, 1f) : baseColor.Y,
                        float.IsFinite(kv.Value.B) ? Math.Clamp(kv.Value.B, 0f, 1f) : baseColor.Z,
                        float.IsFinite(kv.Value.A) ? Math.Clamp(kv.Value.A, 0f, 1f) : baseColor.W);
                }
                else if (string.Equals(kv.Key, "_EmissionColor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Key, "_EmissiveColor", StringComparison.OrdinalIgnoreCase))
                {
                    emissionColor = new Vector3(
                        float.IsFinite(kv.Value.R) ? MathF.Max(0f, kv.Value.R) : emissionColor.X,
                        float.IsFinite(kv.Value.G) ? MathF.Max(0f, kv.Value.G) : emissionColor.Y,
                        float.IsFinite(kv.Value.B) ? MathF.Max(0f, kv.Value.B) : emissionColor.Z);
                }
            }
        }

        if (instanceOverrides.FloatOverrides is { Count: > 0 } floatOverrides)
        {
            foreach (var kv in floatOverrides)
            {
                if (!float.IsFinite(kv.Value)) continue;
                if (string.Equals(kv.Key, "_Metallic", StringComparison.OrdinalIgnoreCase)) metallic = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_Smoothness", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_Glossiness", StringComparison.OrdinalIgnoreCase)) roughness = 1f - Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_Roughness", StringComparison.OrdinalIgnoreCase)) roughness = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_Cutoff", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_AlphaCutoff", StringComparison.OrdinalIgnoreCase)) alphaCutoff = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_BumpScale", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_NormalScale", StringComparison.OrdinalIgnoreCase)) normalScale = kv.Value;
                else if (string.Equals(kv.Key, "_OcclusionStrength", StringComparison.OrdinalIgnoreCase)) occlusionStrength = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_DetailNormalMapScale", StringComparison.OrdinalIgnoreCase)) detailNormalScale = kv.Value;
                else if (string.Equals(kv.Key, "_DetailAlbedoScale", StringComparison.OrdinalIgnoreCase)) detailAlbedoScale = MathF.Max(0f, kv.Value);
                else if (string.Equals(kv.Key, "_HeightAmplitude", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_Height", StringComparison.OrdinalIgnoreCase)) heightScale = MathF.Max(0f, kv.Value);
                else if (string.Equals(kv.Key, "_Parallax", StringComparison.OrdinalIgnoreCase)) parallaxScale = MathF.Max(0f, kv.Value);
                else if (string.Equals(kv.Key, "_ClearCoatMask", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_CoatMask", StringComparison.OrdinalIgnoreCase)) clearCoat = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_Anisotropy", StringComparison.OrdinalIgnoreCase)) anisotropy = kv.Value;
                else if (string.Equals(kv.Key, "_Transmission", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_TransmissionFactor", StringComparison.OrdinalIgnoreCase)) transmission = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_SubsurfaceMask", StringComparison.OrdinalIgnoreCase)) subsurfaceMask = Math.Clamp(kv.Value, 0f, 1f);
                else if (string.Equals(kv.Key, "_DoubleSidedEnable", StringComparison.OrdinalIgnoreCase)) isDoubleSided = kv.Value >= 0.5f;
                else if (string.Equals(kv.Key, "_Cull", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_CullMode", StringComparison.OrdinalIgnoreCase)) isDoubleSided = kv.Value <= 0.5f;
            }
        }

        if (instanceOverrides.IntOverrides is { Count: > 0 } intOverrides)
        {
            foreach (var kv in intOverrides)
            {
                if (string.Equals(kv.Key, "_DoubleSidedEnable", StringComparison.OrdinalIgnoreCase)) isDoubleSided = kv.Value != 0;
                else if (string.Equals(kv.Key, "_Cull", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_CullMode", StringComparison.OrdinalIgnoreCase)) isDoubleSided = kv.Value == 0;
            }
        }

        if (instanceOverrides.RendererTintColor is { } tint)
        {
            baseColor = new Vector4(
                float.IsFinite(baseColor.X * tint.R) ? Math.Clamp(baseColor.X * tint.R, 0f, 1f) : baseColor.X,
                float.IsFinite(baseColor.Y * tint.G) ? Math.Clamp(baseColor.Y * tint.G, 0f, 1f) : baseColor.Y,
                float.IsFinite(baseColor.Z * tint.B) ? Math.Clamp(baseColor.Z * tint.B, 0f, 1f) : baseColor.Z,
                float.IsFinite(baseColor.W * tint.A) ? Math.Clamp(baseColor.W * tint.A, 0f, 1f) : baseColor.W);
        }

        isDoubleSided = instanceOverrides.DoubleSidedOverride ?? isDoubleSided;

        ReconstructedMaterial? updatedRecon = null;
        if (surface.ReconstructedMaterial is { } recon)
        {
            var reconTint = recon.Tint;
            if (instanceOverrides.RendererTintColor is { } rendererTint)
            {
                reconTint = new Vector4(
                    float.IsFinite(reconTint.X * rendererTint.R) ? Math.Clamp(reconTint.X * rendererTint.R, 0f, 1f) : reconTint.X,
                    float.IsFinite(reconTint.Y * rendererTint.G) ? Math.Clamp(reconTint.Y * rendererTint.G, 0f, 1f) : reconTint.Y,
                    float.IsFinite(reconTint.Z * rendererTint.B) ? Math.Clamp(reconTint.Z * rendererTint.B, 0f, 1f) : reconTint.Z,
                    float.IsFinite(reconTint.W * rendererTint.A) ? Math.Clamp(reconTint.W * rendererTint.A, 0f, 1f) : reconTint.W);
            }

            updatedRecon = recon with
            {
                BaseColor = baseColor,
                Tint = reconTint,
                IsDoubleSided = isDoubleSided,
                Metallic = metallic,
                Roughness = roughness,
                Smoothness = 1f - roughness,
                AlphaCutoff = alphaCutoff,
                NormalStrength = normalScale,
                AmbientOcclusion = occlusionStrength,
                Emission = emissionColor,
                DetailNormal = detailNormalScale,
                Height = heightScale,
                Parallax = parallaxScale,
                ClearCoat = clearCoat,
                Anisotropy = anisotropy,
                Transmission = transmission,
                SubsurfaceScattering = subsurfaceMask,
                InstanceOverrides = instanceOverrides
            };
        }

        return surface with
        {
            BaseColor = baseColor,
            IsDoubleSided = isDoubleSided,
            Metallic = metallic,
            Roughness = roughness,
            AlphaCutoff = alphaCutoff,
            NormalScale = normalScale,
            OcclusionStrength = occlusionStrength,
            EmissionColor = emissionColor,
            DetailNormalScale = detailNormalScale,
            DetailAlbedoScale = detailAlbedoScale,
            HeightScale = heightScale,
            ParallaxScale = parallaxScale,
            ClearCoat = clearCoat,
            Anisotropy = anisotropy,
            Transmission = transmission,
            SubsurfaceMask = subsurfaceMask,
            InstanceOverrides = instanceOverrides,
            ReconstructedMaterial = updatedRecon
        };
    }

    private static PPtr<Material>? SelectMaterialPPtr(Renderer renderer, int slotIndex)
    {
        if (renderer.m_Materials == null || renderer.m_Materials.Length == 0) return null;
        int idx = slotIndex;
        if (idx < 0 || idx >= renderer.m_Materials.Length)
        {
            if (renderer.m_StaticBatchInfo is { subMeshCount: > 0 } sbi
                && slotIndex + sbi.firstSubMesh < renderer.m_Materials.Length)
            {
                idx = slotIndex + sbi.firstSubMesh;
            }
            else
            {
                idx = Math.Clamp(slotIndex, 0, renderer.m_Materials.Length - 1);
            }
        }
        return renderer.m_Materials[idx];
    }

    private Scene3DResolvedSurface? ResolveFromMaterialPPtr(Renderer renderer, PPtr<Material> matPtr)
    {
        if (_host.AssetsManager.LazyLoading)
        {
            var matHandle = _host.FindMaterialHandleForPPtr(renderer, matPtr);
            if (matHandle != null && !string.IsNullOrWhiteSpace(matHandle.UniqueID))
            {
                var fromId = ResolveByMaterialAssetId(matHandle.UniqueID);
                if (fromId != null) return fromId;
            }
        }

        if (matPtr.TryGet(out var directMat) && directMat != null)
        {
            return ResolveFromLoadedMaterial(directMat);
        }

        return null;
    }

    private Scene3DResolvedSurface? TryResolveFromMeshMaterialCache(Renderer renderer, Mesh mesh, int slotIndex)
    {
        if (!_host.AssetsManager.LazyLoading || mesh.assetsFile == null) return null;

        var rendererId = _host.GetPreviewObjectKey(renderer);
        var meshKey = $"{mesh.assetsFile.originalPath ?? string.Empty}|{mesh.assetsFile.fileName}|{mesh.m_PathID}|{rendererId}";
        if (!_resolvedSlotsByMeshRendererKey.TryGetValue(meshKey, out var resolvedSlots))
        {
            resolvedSlots = _host.TryLoadResolvedMeshMaterialsForPreview(mesh, rendererId);
            _resolvedSlotsByMeshRendererKey[meshKey] = resolvedSlots;
        }

        if (resolvedSlots.Count == 0) return null;

        ResolvedMeshSubMeshMaterial? chosen = null;
        for (int s = 0; s < resolvedSlots.Count; s++)
        {
            if (resolvedSlots[s].SubMeshIndex == slotIndex) { chosen = resolvedSlots[s]; break; }
        }
        if (chosen == null) return null;

        if (!string.IsNullOrWhiteSpace(chosen.MaterialAssetId))
        {
            var fullResolved = ResolveByMaterialAssetId(chosen.MaterialAssetId);
            if (fullResolved != null) return fullResolved;
        }

        if (!string.IsNullOrWhiteSpace(chosen.MainTextureAssetId)
            && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(chosen.MainTextureSlotName))
        {
            return _materialResolver.BuildUnifiedPbrSurfaceFromResolvedSlot(
                chosen,
                _cacheFolder,
                _cacheSignature,
                mesh.m_Name);
        }

        return null;
    }

    private Scene3DResolvedSurface? ResolveByMaterialAssetId(string matAssetId)
    {
        if (string.IsNullOrWhiteSpace(matAssetId)) return null;
        if (_surfaceByMatAssetId.TryGetValue(matAssetId, out var cachedSurface)) return cachedSurface;

        Scene3DResolvedSurface? resolved = null;
        var matHandle = _host.ResolveMaterialHandleByAssetIdForPreview(matAssetId);
        if (matHandle?.RealObject is Material inMemoryMat)
        {
            resolved = ResolveFromLoadedMaterial(inMemoryMat);
        }
        else if (matHandle != null && _host.ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
        {
            resolved = ResolveFromLoadedMaterial(loadedMat);
        }

        if (resolved == null && !string.IsNullOrWhiteSpace(_cacheFolder) && !string.IsNullOrWhiteSpace(_cacheSignature))
        {
            Scene3DSceneBuilder.TrySplitAssetUniqueId(matAssetId, out var cachedMatSfName, out var cachedMatPathId);
            resolved = Scene3DStreamingSceneAssembler.ResolveSurfaceFromSqliteMaterialCacheById(
                matAssetId, cachedMatSfName, cachedMatPathId,
                (mat, sh) => _host.ShouldPreserveMaterialTextureAlpha(mat, sh),
                _host.SqliteCache, _cacheFolder, _cacheSignature);
        }

        _surfaceByMatAssetId[matAssetId] = resolved;
        return resolved;
    }

    private Scene3DResolvedSurface ResolveFromLoadedMaterial(Material rootMat)
    {
        var surface = _materialResolver.ResolveUnifiedPbrSurfaceForMaterial(
            rootMat,
            _cacheFolder,
            _cacheSignature,
            meshOrObjectNameHint: null,
            instanceOverrides: null);

        if (string.IsNullOrEmpty(surface.TextureAssetId) && surface.DirectTexture == null
            && _host.AssetsManager.LazyLoading
            && !string.IsNullOrWhiteSpace(_cacheFolder)
            && !string.IsNullOrWhiteSpace(_cacheSignature))
        {
            var variantChain = CollectMaterialVariantChain(rootMat);
            for (int m = 0; m < variantChain.Count; m++)
            {
                var owner = variantChain[m];
                if (owner.assetsFile == null) continue;
                var matUniqueId = AssetHandle.BuildUniqueID(owner.assetsFile, owner.m_PathID);
                var cachedMat = _host.SqliteCache.LoadMaterialCacheEntry(_cacheFolder, _cacheSignature, matUniqueId);
                if (cachedMat != null
                    && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                    && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
                {
                    return surface with { TextureAssetId = cachedMat.MainTextureAssetId };
                }

                var texSlots = _host.SqliteCache.LoadMaterialTextureSlots(_cacheFolder, _cacheSignature, matUniqueId);
                for (int s = 0; s < texSlots.Count; s++)
                {
                    var slot = texSlots[s];
                    if (slot.IsResolved
                        && !string.IsNullOrWhiteSpace(slot.TextureAssetId)
                        && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(slot.SlotName))
                    {
                        return surface with { TextureAssetId = slot.TextureAssetId };
                    }
                }
            }
        }

        return surface;
    }

    private List<Material> CollectMaterialVariantChain(Material rootMat)
    {
        var variantChain = new List<Material>(4);
        var seenMats = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        Material? cursor = rootMat;
        while (cursor != null && seenMats.Add(cursor))
        {
            variantChain.Add(cursor);
            if (cursor.m_Parent == null || cursor.m_Parent.IsNull) break;

            if (!cursor.m_Parent.TryGet(out var parentMat) && _host.AssetsManager.LazyLoading)
            {
                var parentHandle = _host.FindMaterialHandleForPPtr(cursor, cursor.m_Parent);
                parentMat = parentHandle != null ? _host.ResolveSemanticRelationHandleForPreview(parentHandle) as Material : null;
            }
            cursor = parentMat;
        }
        return variantChain;
    }
}
