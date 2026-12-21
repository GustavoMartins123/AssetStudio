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
    private readonly string? _cacheFolder;
    private readonly string? _cacheSignature;
    private readonly Dictionary<string, Scene3DResolvedSurface?> _surfaceByMatPtrKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Scene3DResolvedSurface?> _surfaceByMatAssetId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ResolvedMeshSubMeshMaterial>> _resolvedSlotsByMeshRendererKey = new(StringComparer.Ordinal);

    public EagerSceneSurfaceResolver(ISceneSurfaceHost host, string? cacheFolder, string? cacheSignature)
    {
        _host = host;
        _cacheFolder = cacheFolder;
        _cacheSignature = cacheSignature;
    }

    public Scene3DResolvedSurface? ResolveForRendererSlot(Renderer renderer, Mesh mesh, int slotIndex)
    {
        if (slotIndex < 0) return null;
        var matPtr = SelectMaterialPPtr(renderer, slotIndex);
        if (matPtr != null && !matPtr.IsNull)
        {
            var ptrKey = $"{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
            if (!_surfaceByMatPtrKey.TryGetValue(ptrKey, out var resolved))
            {
                resolved = ResolveFromMaterialPPtr(renderer, matPtr);
                _surfaceByMatPtrKey[ptrKey] = resolved;
            }
            // A shared pointer miss says nothing about this renderer's indexed slot.
            if (resolved != null) return resolved;
        }

        return TryResolveFromMeshMaterialCache(renderer, mesh, slotIndex);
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
        var meshKey = $"{mesh.assetsFile.fileName}|{mesh.m_PathID}|{rendererId}";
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

        if (!string.IsNullOrWhiteSpace(chosen.MainTextureAssetId)
            && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(chosen.MainTextureSlotName))
        {
            var baseColor = new Vector4(
                Math.Clamp(float.IsFinite(chosen.BaseColorR) ? chosen.BaseColorR : 1f, 0.05f, 1f),
                Math.Clamp(float.IsFinite(chosen.BaseColorG) ? chosen.BaseColorG : 1f, 0.05f, 1f),
                Math.Clamp(float.IsFinite(chosen.BaseColorB) ? chosen.BaseColorB : 1f, 0.05f, 1f),
                Math.Clamp(float.IsFinite(chosen.BaseColorA) ? chosen.BaseColorA : 1f, 0.20f, 1f));
            bool preserveAlpha = _host.ShouldPreserveResolvedSlotTextureAlphaForPreview(chosen, mesh.m_Name);
            Scene3DSceneBuilder.TrySplitAssetUniqueId(chosen.MaterialAssetId, out var chosenMatSfName, out var chosenMatPathId);
            return new Scene3DResolvedSurface(
                BaseColor: baseColor,
                TextureAssetId: chosen.MainTextureAssetId,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                PreserveAlpha: preserveAlpha,
                MaterialName: chosen.MaterialName,
                MaterialAssetId: chosen.MaterialAssetId ?? string.Empty,
                MaterialSourceFileName: chosenMatSfName,
                MaterialPathId: chosenMatPathId);
        }

        return !string.IsNullOrWhiteSpace(chosen.MaterialAssetId)
            ? ResolveByMaterialAssetId(chosen.MaterialAssetId)
            : null;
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
        var variantChain = CollectMaterialVariantChain(rootMat);
        var (resolvedShader, resolvedShaderName) = ResolveVariantChainShader(variantChain);
        var (cutoutTag, transparentTag, forwardBlend) = InspectVariantChainAlphaTags(variantChain, resolvedShader);

        var pbr = MaterialPbrApproximationResolver.Resolve(rootMat, string.IsNullOrWhiteSpace(resolvedShaderName) ? null : resolvedShaderName);
        string effectiveNameForAlpha = string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName;
        var alphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(pbr, rootMat.m_Name, effectiveNameForAlpha, cutoutTag, transparentTag, forwardBlend);
        bool preserveAlpha = alphaMode != MaterialPbrAlphaMode.Opaque || _host.ShouldPreserveMaterialTextureAlpha(rootMat, effectiveNameForAlpha);
        if (preserveAlpha && alphaMode == MaterialPbrAlphaMode.Opaque) alphaMode = MaterialPbrAlphaMode.Mask;
        Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(pbr, out float effectiveMetallic, out float effectiveRoughness);

        var (texAssetId, directTex, uvScaleOffset) = ResolveVariantChainDiffuseTexture(variantChain, pbr);
        string rootMatSfName = rootMat.assetsFile?.fileName ?? string.Empty;
        string rootMatAssetId = rootMat.assetsFile != null ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID) : string.Empty;
        string effectiveShaderName = !string.IsNullOrWhiteSpace(resolvedShaderName) ? resolvedShaderName : (pbr.ShaderName ?? string.Empty);
        bool isUnlit = pbr.IsUnlit || pbr.Workflow == MaterialPbrWorkflow.Unlit;
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(pbr, rootMat.m_Name ?? string.Empty, effectiveShaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(pbr, alphaMode, rootMat.m_Name ?? string.Empty, effectiveShaderName);
        HashSet<string>? rootMatKeywords = rootMat.m_ValidKeywords is { Length: > 0 } vk ? new HashSet<string>(vk, StringComparer.OrdinalIgnoreCase) : null;
        bool isVertexColorMaterial = Scene3DSceneBuilder.InferIsVertexColorMaterial(effectiveShaderName, keywords: rootMatKeywords);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit, isToon,
            hasDiffuseTexture: !string.IsNullOrEmpty(texAssetId) || directTex != null,
            hasSecondaryPbrMaps: false,
            hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(effectiveShaderName) || !string.IsNullOrWhiteSpace(rootMat.m_Name));

        return new Scene3DResolvedSurface(
            BaseColor: pbr.BaseColor,
            TextureAssetId: texAssetId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: rootMat.m_Name ?? string.Empty,
            DirectTexture: directTex,
            Metallic: effectiveMetallic,
            Roughness: effectiveRoughness,
            AlphaCutoff: pbr.AlphaCutoff,
            AlphaMode: (int)alphaMode,
            IsUnlit: isUnlit,
            EmissionColor: pbr.EmissionColor,
            NormalScale: float.IsFinite(pbr.NormalScale) ? Math.Clamp(pbr.NormalScale, 0f, 4f) : 1f,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: effectiveShaderName,
            MaterialAssetId: rootMatAssetId,
            MaterialSourceFileName: rootMatSfName,
            MaterialPathId: rootMat.m_PathID,
            HdrpLit: pbr.HdrpLit?.ResolveMaps(map => ResolveVariantChainHdrpMap(variantChain, map)),
            IsVertexColorMaterial: isVertexColorMaterial);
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

    private static (bool Cutout, bool Transparent, bool ForwardBlend) InspectVariantChainAlphaTags(
        List<Material> variantChain,
        Shader? resolvedShader)
    {
        bool cutout = false;
        bool transparent = false;
        bool forwardBlend = false;

        for (int m = 0; m < variantChain.Count && !cutout; m++)
        {
            var vm = variantChain[m];
            if (vm.m_ValidKeywords != null)
            {
                for (int ki = 0; ki < vm.m_ValidKeywords.Length; ki++)
                {
                    var kw = vm.m_ValidKeywords[ki];
                    if (!string.IsNullOrWhiteSpace(kw)
                        && (kw.Contains("ALPHATEST", StringComparison.OrdinalIgnoreCase)
                            || kw.Contains("ALPHACLIP", StringComparison.OrdinalIgnoreCase)
                            || kw.Contains("ALPHA_TEST", StringComparison.OrdinalIgnoreCase)
                            || kw.Contains("ALPHA_CLIP", StringComparison.OrdinalIgnoreCase)
                            || kw.Contains("CUTOUT", StringComparison.OrdinalIgnoreCase)))
                    {
                        cutout = true;
                        break;
                    }
                }
            }

            var vmFloats = vm.m_SavedProperties?.m_Floats;
            if (!cutout && vmFloats != null)
            {
                for (int fi = 0; fi < vmFloats.Length; fi++)
                {
                    var fk = vmFloats[fi].Key;
                    if (!string.IsNullOrWhiteSpace(fk) && vmFloats[fi].Value >= 0.5f
                        && (string.Equals(fk, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(fk, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(fk, "_UseAlphaClip", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(fk, "_EnableAlphaCutoff", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(fk, "_AlphaClipping", StringComparison.OrdinalIgnoreCase)))
                    {
                        cutout = true;
                        break;
                    }
                }
            }
        }

        var parsedSubShaders = resolvedShader?.m_ParsedForm?.m_SubShaders;
        if (parsedSubShaders is { Length: > 0 } && parsedSubShaders[0] is { } sub0)
        {
            if (sub0.m_Tags?.tags != null)
            {
                for (int ti = 0; ti < sub0.m_Tags.tags.Length; ti++)
                {
                    var kv = sub0.m_Tags.tags[ti];
                    if (string.Equals(kv.Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(kv.Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase)) cutout = true;
                        else if (string.Equals(kv.Value, "Transparent", StringComparison.OrdinalIgnoreCase)) transparent = true;
                    }
                    else if (string.Equals(kv.Key, "Queue", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        if (kv.Value.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase)) cutout = true;
                        else if (kv.Value.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
                            || kv.Value.Contains("Overlay", StringComparison.OrdinalIgnoreCase)) transparent = true;
                    }
                }
            }

            if (sub0.m_Passes != null)
            {
                for (int pi = 0; pi < sub0.m_Passes.Length; pi++)
                {
                    var pass = sub0.m_Passes[pi];
                    if (pass == null || pass.m_Type != PassType.Normal) continue;
                    var rt0 = pass.m_State?.rtBlend is { Length: > 0 } ? pass.m_State.rtBlend[0] : null;
                    if (rt0?.destBlend != null && string.IsNullOrEmpty(rt0.destBlend.name) && rt0.destBlend.val >= 0.5f)
                    {
                        forwardBlend = true;
                        break;
                    }
                }
            }
        }

        return (cutout, transparent, forwardBlend);
    }

    private (string TexAssetId, Texture2D? DirectTex, Vector4 UvScaleOffset) ResolveVariantChainDiffuseTexture(
        List<Material> variantChain,
        MaterialPbrSurface pbr)
    {
        string texAssetId = string.Empty;
        Texture2D? directTex = null;
        var uvScaleOffset = new Vector4(
            float.IsFinite(pbr.BaseColorScale.X) && MathF.Abs(pbr.BaseColorScale.X) > 1e-5f ? pbr.BaseColorScale.X : 1f,
            float.IsFinite(pbr.BaseColorScale.Y) && MathF.Abs(pbr.BaseColorScale.Y) > 1e-5f ? pbr.BaseColorScale.Y : 1f,
            float.IsFinite(pbr.BaseColorOffset.X) ? pbr.BaseColorOffset.X : 0f,
            float.IsFinite(pbr.BaseColorOffset.Y) ? pbr.BaseColorOffset.Y : 0f);

        bool TryAccept(Material ownerMat, UnityTexEnv? env)
        {
            if (env?.m_Texture == null || env.m_Texture.IsNull) return false;
            if (env.m_Texture.TryGet(out var loaded) && loaded is Texture2D t2d)
            {
                directTex = t2d;
                texAssetId = _host.GetPreviewObjectKey(t2d);
                uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                return true;
            }
            if (_host.AssetsManager.LazyLoading)
            {
                var texHandle = _host.FindTextureHandleForPPtr(ownerMat, env.m_Texture);
                if (texHandle != null && !string.IsNullOrWhiteSpace(texHandle.UniqueID))
                {
                    texAssetId = texHandle.UniqueID;
                    uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                    return true;
                }
                var fallbackTex = _host.ResolveTexturePPtrForPreview(ownerMat, env.m_Texture);
                if (fallbackTex != null)
                {
                    directTex = fallbackTex;
                    texAssetId = _host.GetPreviewObjectKey(fallbackTex);
                    uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                    return true;
                }
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(pbr.BaseColorSlot?.PropertyName))
        {
            TryFindSlotInVariantChain(variantChain, pbr.BaseColorSlot!.PropertyName, TryAccept);
        }

        if (string.IsNullOrEmpty(texAssetId) && directTex == null)
        {
            foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
            {
                if (TryFindSlotInVariantChain(variantChain, preferredSlot, TryAccept)) break;
            }
        }

        if (string.IsNullOrEmpty(texAssetId) && directTex == null)
        {
            for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId) && directTex == null; m++)
            {
                var envs = variantChain[m].m_SavedProperties?.m_TexEnvs;
                if (envs == null) continue;
                for (int i = 0; i < envs.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(envs[i].Key) || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(envs[i].Key)) continue;
                    if (TryAccept(variantChain[m], envs[i].Value)) break;
                }
            }
        }

        if (string.IsNullOrEmpty(texAssetId) && directTex == null
            && _host.AssetsManager.LazyLoading && !string.IsNullOrWhiteSpace(_cacheFolder) && !string.IsNullOrWhiteSpace(_cacheSignature))
        {
            for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId); m++)
            {
                var owner = variantChain[m];
                if (owner.assetsFile == null) continue;
                var matUniqueId = AssetHandle.BuildUniqueID(owner.assetsFile, owner.m_PathID);
                var cachedMat = _host.SqliteCache.LoadMaterialCacheEntry(_cacheFolder, _cacheSignature, matUniqueId);
                if (cachedMat != null && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                    && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
                {
                    texAssetId = cachedMat.MainTextureAssetId;
                    break;
                }
                var texIds = _host.SqliteCache.LoadMaterialTextureAssetIds(_cacheFolder, _cacheSignature, matUniqueId, slotName: null);
                if (texIds.Count > 0)
                {
                    texAssetId = texIds[0];
                    break;
                }
            }
        }

        return (texAssetId, directTex, uvScaleOffset);
    }

    private static bool TryFindSlotInVariantChain(
        List<Material> variantChain,
        string slotName,
        Func<Material, UnityTexEnv?, bool> accept)
    {
        for (int m = 0; m < variantChain.Count; m++)
        {
            var envs = variantChain[m].m_SavedProperties?.m_TexEnvs;
            if (envs == null) continue;
            for (int i = 0; i < envs.Length; i++)
            {
                if (string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase) && accept(variantChain[m], envs[i].Value))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private HdrpLitMap ResolveVariantChainHdrpMap(List<Material> variantChain, HdrpLitMap map)
    {
        foreach (var owner in variantChain)
        {
            if (owner.m_SavedProperties?.m_TexEnvs is not { } slots) continue;
            foreach (var slot in slots)
            {
                if (slot.Key != map.Property || slot.Value?.m_Texture is not { IsNull: false } ptr) continue;
                if (ptr.TryGet(out var value) && value is Texture2D texture)
                    return map with { AssetId = _host.GetPreviewObjectKey(texture), Texture = texture };
                if (_host.FindTextureHandleForPPtr(owner, ptr) is { } handle)
                    return map with { AssetId = handle.UniqueID };
            }
        }
        throw new InvalidOperationException($"Cannot resolve HDRP texture {map.Property}.");
    }
}
