using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio;

internal sealed class DemandDrivenRefKeyComparer : IEqualityComparer<(string FileName, long PathId)>
{
    public static readonly DemandDrivenRefKeyComparer Instance = new();

    public bool Equals((string FileName, long PathId) x, (string FileName, long PathId) y)
        => x.PathId == y.PathId && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((string FileName, long PathId) obj)
        => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty), obj.PathId);
}

internal sealed class SceneDependencyReferenceBuckets
{
    public HashSet<(string FileName, long PathId)> Meshes { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> Materials { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> TerrainDatas { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> Sprites { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> Avatars { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> Controllers { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> AnimClips { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> MonoScripts { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> Shaders { get; } = new(DemandDrivenRefKeyComparer.Instance);
    public HashSet<(string FileName, long PathId)> Textures { get; } = new(DemandDrivenRefKeyComparer.Instance);

    public HashSet<string> CollectPrimaryFileNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SceneDependencyReferenceChaser.CollectFileNames(Meshes, names);
        SceneDependencyReferenceChaser.CollectFileNames(Materials, names);
        SceneDependencyReferenceChaser.CollectFileNames(TerrainDatas, names);
        SceneDependencyReferenceChaser.CollectFileNames(Sprites, names);
        SceneDependencyReferenceChaser.CollectFileNames(Avatars, names);
        SceneDependencyReferenceChaser.CollectFileNames(Controllers, names);
        SceneDependencyReferenceChaser.CollectFileNames(AnimClips, names);
        SceneDependencyReferenceChaser.CollectFileNames(MonoScripts, names);
        return names;
    }

    public HashSet<string> CollectSecondaryFileNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SceneDependencyReferenceChaser.CollectFileNames(Textures, names);
        SceneDependencyReferenceChaser.CollectFileNames(Shaders, names);
        SceneDependencyReferenceChaser.CollectFileNames(AnimClips, names);
        return names;
    }
}

internal delegate void TryAddPPtrRefDelegate(
    SerializedFile? ownerFile,
    int fileId,
    long pathId,
    HashSet<(string FileName, long PathId)> target);

internal static class SceneDependencyReferenceChaser
{
    public static void CollectPrimaryAssetReferences(
        IReadOnlyList<SerializedFile> graphFiles,
        SceneDependencyReferenceBuckets refs,
        bool includeColliders,
        bool includeAnimations,
        bool wantMonoScripts,
        TryAddPPtrRefDelegate tryAddPPtrRef,
        CancellationToken cancellationToken)
    {
        for (var f = 0; f < graphFiles.Count; f++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var objs = SnapshotMaterializedObjects(graphFiles[f]);
            for (var i = 0; i < objs.Count; i++)
            {
                var obj = objs[i];
                if (!CollectVisualComponentRefs(obj, refs, tryAddPPtrRef))
                {
                    CollectAuxiliaryComponentRefs(obj, refs, includeColliders, includeAnimations, wantMonoScripts, tryAddPPtrRef);
                }
            }
        }
    }

    public static void MaterializeMaterialsAndCollectRefs(
        AssetsManager assetsManager,
        Dictionary<string, SerializedFile> loadedFilesByName,
        SceneDependencyReferenceBuckets refs,
        Action<IEnumerable<string>> ensureExternalFilesLoaded,
        TryAddPPtrRefDelegate tryAddPPtrRef,
        CancellationToken cancellationToken)
    {
        var visitedMaterialKeys = new HashSet<(string FileName, long PathId)>(refs.Materials, DemandDrivenRefKeyComparer.Instance);
        var currentMaterialWave = new List<(string FileName, long PathId)>(refs.Materials);

        for (var variantDepth = 0; variantDepth <= 8 && currentMaterialWave.Count > 0; variantDepth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (variantDepth > 0)
            {
                var parentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectFileNames(currentMaterialWave, parentFiles);
                ensureExternalFilesLoaded(parentFiles);
            }

            var nextMaterialWave = new List<(string FileName, long PathId)>();
            foreach (var kvp in GroupByFileName(currentMaterialWave))
            {
                if (!loadedFilesByName.TryGetValue(kvp.Key, out var matSf))
                {
                    continue;
                }

                SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, matSf, kvp.Value, cancellationToken);
                for (var i = 0; i < kvp.Value.Count; i++)
                {
                    if (matSf.TryGetObject(kvp.Value[i], out var matObj) && matObj is Material mat)
                    {
                        CollectSingleMaterialRefs(mat, refs, visitedMaterialKeys, nextMaterialWave, tryAddPPtrRef);
                    }
                }
            }

            currentMaterialWave = nextMaterialWave;
        }
    }

    public static void MaterializeTerrainDataAndLayers(
        AssetsManager assetsManager,
        Dictionary<string, SerializedFile> loadedFilesByName,
        SceneDependencyReferenceBuckets refs,
        Action<IEnumerable<string>> ensureExternalFilesLoaded,
        TryAddPPtrRefDelegate tryAddPPtrRef,
        CancellationToken cancellationToken)
    {
        if (refs.TerrainDatas.Count == 0)
        {
            return;
        }

        var terrainLayerRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        foreach (var kvp in GroupByFileName(refs.TerrainDatas))
        {
            if (!loadedFilesByName.TryGetValue(kvp.Key, out var tdSf))
            {
                continue;
            }

            SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, tdSf, kvp.Value, cancellationToken);
            for (var i = 0; i < kvp.Value.Count; i++)
            {
                if (tdSf.TryGetObject(kvp.Value[i], out var tdObj) && tdObj is TerrainData td)
                {
                    CollectTerrainDataRefs(td, terrainLayerRefs, refs.Textures, tryAddPPtrRef);
                }
            }
        }

        if (terrainLayerRefs.Count == 0)
        {
            return;
        }

        var layerFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectFileNames(terrainLayerRefs, layerFiles);
        ensureExternalFilesLoaded(layerFiles);

        foreach (var kvp in GroupByFileName(terrainLayerRefs))
        {
            if (!loadedFilesByName.TryGetValue(kvp.Key, out var tlSf))
            {
                continue;
            }

            SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, tlSf, kvp.Value, cancellationToken);
            for (var i = 0; i < kvp.Value.Count; i++)
            {
                if (!tlSf.TryGetObject(kvp.Value[i], out var tlObj) || tlObj is not TerrainLayer tl)
                {
                    continue;
                }

                if (tl.m_DiffuseTexture != null && !tl.m_DiffuseTexture.IsNull)
                {
                    tryAddPPtrRef(tl.assetsFile, tl.m_DiffuseTexture.m_FileID, tl.m_DiffuseTexture.m_PathID, refs.Textures);
                }
                if (tl.m_NormalMapTexture != null && !tl.m_NormalMapTexture.IsNull)
                {
                    tryAddPPtrRef(tl.assetsFile, tl.m_NormalMapTexture.m_FileID, tl.m_NormalMapTexture.m_PathID, refs.Textures);
                }
                if (tl.m_MaskMapTexture != null && !tl.m_MaskMapTexture.IsNull)
                {
                    tryAddPPtrRef(tl.assetsFile, tl.m_MaskMapTexture.m_FileID, tl.m_MaskMapTexture.m_PathID, refs.Textures);
                }
            }
        }
    }

    public static void MaterializeSpritesAndAtlases(
        AssetsManager assetsManager,
        Dictionary<string, SerializedFile> loadedFilesByName,
        SceneDependencyReferenceBuckets refs,
        Action<IEnumerable<string>> ensureExternalFilesLoaded,
        TryAddPPtrRefDelegate tryAddPPtrRef,
        CancellationToken cancellationToken)
    {
        if (refs.Sprites.Count == 0)
        {
            return;
        }

        var spriteAtlasRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        foreach (var kvp in GroupByFileName(refs.Sprites))
        {
            if (!loadedFilesByName.TryGetValue(kvp.Key, out var spSf))
            {
                continue;
            }

            SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, spSf, kvp.Value, cancellationToken);
            for (var i = 0; i < kvp.Value.Count; i++)
            {
                if (!spSf.TryGetObject(kvp.Value[i], out var spObj) || spObj is not Sprite sp)
                {
                    continue;
                }

                if (sp.m_RD?.texture != null && !sp.m_RD.texture.IsNull)
                {
                    tryAddPPtrRef(sp.assetsFile, sp.m_RD.texture.m_FileID, sp.m_RD.texture.m_PathID, refs.Textures);
                }
                if (sp.m_RD?.alphaTexture != null && !sp.m_RD.alphaTexture.IsNull)
                {
                    tryAddPPtrRef(sp.assetsFile, sp.m_RD.alphaTexture.m_FileID, sp.m_RD.alphaTexture.m_PathID, refs.Textures);
                }
                if (sp.m_SpriteAtlas != null && !sp.m_SpriteAtlas.IsNull)
                {
                    tryAddPPtrRef(sp.assetsFile, sp.m_SpriteAtlas.m_FileID, sp.m_SpriteAtlas.m_PathID, spriteAtlasRefs);
                }
            }
        }

        if (spriteAtlasRefs.Count == 0)
        {
            return;
        }

        var atlasFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectFileNames(spriteAtlasRefs, atlasFiles);
        ensureExternalFilesLoaded(atlasFiles);

        foreach (var kvp in GroupByFileName(spriteAtlasRefs))
        {
            if (!loadedFilesByName.TryGetValue(kvp.Key, out var saSf))
            {
                continue;
            }

            SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, saSf, kvp.Value, cancellationToken);
            for (var i = 0; i < kvp.Value.Count; i++)
            {
                if (!saSf.TryGetObject(kvp.Value[i], out var saObj) || saObj is not SpriteAtlas sa || sa.m_RenderDataMap == null)
                {
                    continue;
                }

                foreach (var data in sa.m_RenderDataMap.Values)
                {
                    if (data?.texture != null && !data.texture.IsNull)
                    {
                        tryAddPPtrRef(sa.assetsFile, data.texture.m_FileID, data.texture.m_PathID, refs.Textures);
                    }
                    if (data?.alphaTexture != null && !data.alphaTexture.IsNull)
                    {
                        tryAddPPtrRef(sa.assetsFile, data.alphaTexture.m_FileID, data.alphaTexture.m_PathID, refs.Textures);
                    }
                }
            }
        }
    }

    public static void MaterializeAnimatorControllersAndClips(
        AssetsManager assetsManager,
        Dictionary<string, SerializedFile> loadedFilesByName,
        SceneDependencyReferenceBuckets refs,
        Action<IEnumerable<string>> ensureExternalFilesLoaded,
        TryAddPPtrRefDelegate tryAddPPtrRef,
        CancellationToken cancellationToken)
    {
        if (refs.Controllers.Count == 0)
        {
            return;
        }

        var visitedControllers = new HashSet<(string FileName, long PathId)>(refs.Controllers, DemandDrivenRefKeyComparer.Instance);
        var currentControllers = new List<(string FileName, long PathId)>(refs.Controllers);

        for (var ctrlDepth = 0; ctrlDepth <= 4 && currentControllers.Count > 0; ctrlDepth++)
        {
            if (ctrlDepth > 0)
            {
                var nextCtrlFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectFileNames(currentControllers, nextCtrlFiles);
                ensureExternalFilesLoaded(nextCtrlFiles);
            }

            var nextControllers = new List<(string FileName, long PathId)>();
            foreach (var kvp in GroupByFileName(currentControllers))
            {
                if (!loadedFilesByName.TryGetValue(kvp.Key, out var acSf))
                {
                    continue;
                }

                SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, acSf, kvp.Value, cancellationToken);
                for (var i = 0; i < kvp.Value.Count; i++)
                {
                    if (acSf.TryGetObject(kvp.Value[i], out var acObj) && acObj != null)
                    {
                        CollectControllerClipRefs(acObj, refs.AnimClips, visitedControllers, nextControllers, tryAddPPtrRef);
                    }
                }
            }

            currentControllers = nextControllers;
        }
    }

    public static void MaterializeFinalReferencedObjects(
        AssetsManager assetsManager,
        Dictionary<string, SerializedFile> loadedFilesByName,
        SceneDependencyReferenceBuckets refs,
        CancellationToken cancellationToken)
    {
        var finalRefsByFile = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);

        void MergeFinalRefs(IEnumerable<(string FileName, long PathId)> source)
        {
            foreach (var (fileName, pathId) in source)
            {
                if (string.IsNullOrWhiteSpace(fileName) || pathId == 0)
                {
                    continue;
                }

                if (!finalRefsByFile.TryGetValue(fileName, out var set))
                {
                    set = new HashSet<long>();
                    finalRefsByFile[fileName] = set;
                }
                set.Add(pathId);
            }
        }

        MergeFinalRefs(refs.Meshes);
        MergeFinalRefs(refs.Textures);
        MergeFinalRefs(refs.Shaders);
        MergeFinalRefs(refs.Avatars);
        MergeFinalRefs(refs.AnimClips);
        MergeFinalRefs(refs.MonoScripts);

        foreach (var kvp in finalRefsByFile)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (loadedFilesByName.TryGetValue(kvp.Key, out var targetSf))
            {
                SceneGlbExporter.MaterializeSpecificObjectsForFile(assetsManager, targetSf, kvp.Value, cancellationToken);
            }
        }
    }

    public static void CollectFileNames(IEnumerable<(string FileName, long PathId)> refs, HashSet<string> dest)
    {
        foreach (var r in refs)
        {
            if (!string.IsNullOrWhiteSpace(r.FileName))
            {
                dest.Add(r.FileName);
            }
        }
    }

    private static bool CollectVisualComponentRefs(
        AssetStudio.Object obj,
        SceneDependencyReferenceBuckets refs,
        TryAddPPtrRefDelegate tryAddPPtrRef)
    {
        switch (obj)
        {
            case MeshFilter mf:
                if (mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                {
                    tryAddPPtrRef(mf.assetsFile, mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID, refs.Meshes);
                }
                return true;

            case SkinnedMeshRenderer smr:
                if (smr.m_Mesh != null && !smr.m_Mesh.IsNull)
                {
                    tryAddPPtrRef(smr.assetsFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, refs.Meshes);
                }
                AddMaterialArrayRefs(smr.assetsFile, smr.m_Materials, refs.Materials, tryAddPPtrRef);
                return true;

            case SpriteRenderer sr:
                if (sr.m_Sprite != null && !sr.m_Sprite.IsNull)
                {
                    tryAddPPtrRef(sr.assetsFile, sr.m_Sprite.m_FileID, sr.m_Sprite.m_PathID, refs.Sprites);
                }
                AddMaterialArrayRefs(sr.assetsFile, sr.m_Materials, refs.Materials, tryAddPPtrRef);
                return true;

            case Renderer rend:
                AddMaterialArrayRefs(rend.assetsFile, rend.m_Materials, refs.Materials, tryAddPPtrRef);
                return true;

            case Terrain terrain:
                if (terrain.m_TerrainData != null && !terrain.m_TerrainData.IsNull)
                {
                    tryAddPPtrRef(terrain.assetsFile, terrain.m_TerrainData.m_FileID, terrain.m_TerrainData.m_PathID, refs.TerrainDatas);
                }
                if (terrain.m_MaterialTemplate != null && !terrain.m_MaterialTemplate.IsNull)
                {
                    tryAddPPtrRef(terrain.assetsFile, terrain.m_MaterialTemplate.m_FileID, terrain.m_MaterialTemplate.m_PathID, refs.Materials);
                }
                return true;

            default:
                return false;
        }
    }

    private static void CollectAuxiliaryComponentRefs(
        AssetStudio.Object obj,
        SceneDependencyReferenceBuckets refs,
        bool includeColliders,
        bool includeAnimations,
        bool wantMonoScripts,
        TryAddPPtrRefDelegate tryAddPPtrRef)
    {
        switch (obj)
        {
            case Animator animator:
                if (animator.m_Avatar != null && !animator.m_Avatar.IsNull)
                {
                    tryAddPPtrRef(animator.assetsFile, animator.m_Avatar.m_FileID, animator.m_Avatar.m_PathID, refs.Avatars);
                }
                if (includeAnimations && animator.m_Controller != null && !animator.m_Controller.IsNull)
                {
                    tryAddPPtrRef(animator.assetsFile, animator.m_Controller.m_FileID, animator.m_Controller.m_PathID, refs.Controllers);
                }
                break;

            case Animation anim:
                if (includeAnimations && anim.m_Animations != null)
                {
                    for (var a = 0; a < anim.m_Animations.Length; a++)
                    {
                        var clipPtr = anim.m_Animations[a];
                        if (clipPtr != null && !clipPtr.IsNull)
                        {
                            tryAddPPtrRef(anim.assetsFile, clipPtr.m_FileID, clipPtr.m_PathID, refs.AnimClips);
                        }
                    }
                }
                break;

            case MonoBehaviour mb:
                if (wantMonoScripts && mb.m_Script != null && !mb.m_Script.IsNull)
                {
                    tryAddPPtrRef(mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID, refs.MonoScripts);
                }
                break;

            case RenderSettings rs:
                if (rs.m_SkyboxMaterial != null && !rs.m_SkyboxMaterial.IsNull)
                {
                    tryAddPPtrRef(rs.assetsFile, rs.m_SkyboxMaterial.m_FileID, rs.m_SkyboxMaterial.m_PathID, refs.Materials);
                }
                break;

            default:
                if (includeColliders
                    && obj.type == ClassIDType.MeshCollider
                    && ColliderMeshConverter.TryExtractColliderProperties(obj, fieldProvider: null, out var colProps)
                    && colProps.MeshPathId != 0)
                {
                    tryAddPPtrRef(obj.assetsFile, colProps.MeshFileId, colProps.MeshPathId, refs.Meshes);
                }
                break;
        }
    }

    private static void AddMaterialArrayRefs(
        SerializedFile? ownerFile,
        PPtr<Material>[]? materials,
        HashSet<(string FileName, long PathId)> materialRefs,
        TryAddPPtrRefDelegate tryAddPPtrRef)
    {
        if (materials == null)
        {
            return;
        }

        for (var m = 0; m < materials.Length; m++)
        {
            var matPtr = materials[m];
            if (matPtr != null && !matPtr.IsNull)
            {
                tryAddPPtrRef(ownerFile, matPtr.m_FileID, matPtr.m_PathID, materialRefs);
            }
        }
    }

    private static void CollectSingleMaterialRefs(
        Material mat,
        SceneDependencyReferenceBuckets refs,
        HashSet<(string FileName, long PathId)> visitedMaterialKeys,
        List<(string FileName, long PathId)> nextMaterialWave,
        TryAddPPtrRefDelegate tryAddPPtrRef)
    {
        if (mat.m_Shader != null && !mat.m_Shader.IsNull)
        {
            tryAddPPtrRef(mat.assetsFile, mat.m_Shader.m_FileID, mat.m_Shader.m_PathID, refs.Shaders);
        }

        var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null)
        {
            for (var t = 0; t < texEnvs.Length; t++)
            {
                var texPtr = texEnvs[t].Value?.m_Texture;
                if (texPtr != null && !texPtr.IsNull)
                {
                    tryAddPPtrRef(mat.assetsFile, texPtr.m_FileID, texPtr.m_PathID, refs.Textures);
                }
            }
        }

        if (mat.m_Parent != null && !mat.m_Parent.IsNull)
        {
            var tempParent = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
            tryAddPPtrRef(mat.assetsFile, mat.m_Parent.m_FileID, mat.m_Parent.m_PathID, tempParent);
            foreach (var parentKey in tempParent)
            {
                if (visitedMaterialKeys.Add(parentKey))
                {
                    nextMaterialWave.Add(parentKey);
                }
            }
        }
    }

    private static void CollectTerrainDataRefs(
        TerrainData td,
        HashSet<(string FileName, long PathId)> terrainLayerRefs,
        HashSet<(string FileName, long PathId)> textureRefs,
        TryAddPPtrRefDelegate tryAddPPtrRef)
    {
        var splatDb = td.m_SplatDatabase;
        if (splatDb == null)
        {
            return;
        }

        if (splatDb.m_TerrainLayers != null)
        {
            for (var l = 0; l < splatDb.m_TerrainLayers.Count; l++)
            {
                var lp = splatDb.m_TerrainLayers[l];
                if (lp != null && !lp.IsNull)
                {
                    tryAddPPtrRef(td.assetsFile, lp.m_FileID, lp.m_PathID, terrainLayerRefs);
                }
            }
        }

        if (splatDb.m_AlphaTextures != null)
        {
            for (var a = 0; a < splatDb.m_AlphaTextures.Count; a++)
            {
                var ap = splatDb.m_AlphaTextures[a];
                if (ap != null && !ap.IsNull)
                {
                    tryAddPPtrRef(td.assetsFile, ap.m_FileID, ap.m_PathID, textureRefs);
                }
            }
        }

        if (splatDb.m_Splats != null)
        {
            for (var s = 0; s < splatDb.m_Splats.Count; s++)
            {
                var sp = splatDb.m_Splats[s];
                if (sp?.texture != null && !sp.texture.IsNull)
                {
                    tryAddPPtrRef(td.assetsFile, sp.texture.m_FileID, sp.texture.m_PathID, textureRefs);
                }
                if (sp?.normalMap != null && !sp.normalMap.IsNull)
                {
                    tryAddPPtrRef(td.assetsFile, sp.normalMap.m_FileID, sp.normalMap.m_PathID, textureRefs);
                }
            }
        }
    }

    private static void CollectControllerClipRefs(
        AssetStudio.Object acObj,
        HashSet<(string FileName, long PathId)> animClipRefs,
        HashSet<(string FileName, long PathId)> visitedControllers,
        List<(string FileName, long PathId)> nextControllers,
        TryAddPPtrRefDelegate tryAddPPtrRef)
    {
        if (acObj is AnimatorController ac && ac.m_AnimationClips != null)
        {
            for (var c = 0; c < ac.m_AnimationClips.Length; c++)
            {
                var clipPtr = ac.m_AnimationClips[c];
                if (clipPtr != null && !clipPtr.IsNull)
                {
                    tryAddPPtrRef(ac.assetsFile, clipPtr.m_FileID, clipPtr.m_PathID, animClipRefs);
                }
            }
            return;
        }

        if (acObj is AnimatorOverrideController aoc)
        {
            if (aoc.m_Clips != null)
            {
                for (var c = 0; c < aoc.m_Clips.Length; c++)
                {
                    var overPtr = aoc.m_Clips[c]?.m_OverrideClip;
                    if (overPtr != null && !overPtr.IsNull)
                    {
                        tryAddPPtrRef(aoc.assetsFile, overPtr.m_FileID, overPtr.m_PathID, animClipRefs);
                    }
                    var origPtr = aoc.m_Clips[c]?.m_OriginalClip;
                    if (origPtr != null && !origPtr.IsNull)
                    {
                        tryAddPPtrRef(aoc.assetsFile, origPtr.m_FileID, origPtr.m_PathID, animClipRefs);
                    }
                }
            }

            if (aoc.m_Controller != null && !aoc.m_Controller.IsNull)
            {
                var tempBase = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
                tryAddPPtrRef(aoc.assetsFile, aoc.m_Controller.m_FileID, aoc.m_Controller.m_PathID, tempBase);
                foreach (var baseKey in tempBase)
                {
                    if (visitedControllers.Add(baseKey))
                    {
                        nextControllers.Add(baseKey);
                    }
                }
            }
        }
    }

    private static List<AssetStudio.Object> SnapshotMaterializedObjects(SerializedFile sf)
    {
        var list = new List<AssetStudio.Object>();
        var infos = sf.m_Objects;
        if (infos != null && infos.Count > 0)
        {
            for (var i = 0; i < infos.Count; i++)
            {
                var info = infos[i];
                if (info != null && sf.TryGetObject(info.m_PathID, out var obj) && obj != null)
                {
                    list.Add(obj);
                }
            }
            return list;
        }

        lock (sf)
        {
            if (sf.Objects != null)
            {
                list.AddRange(sf.Objects);
            }
        }
        return list;
    }

    private static Dictionary<string, List<long>> GroupByFileName(IEnumerable<(string FileName, long PathId)> refs)
    {
        var grouped = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fileName, pathId) in refs)
        {
            if (string.IsNullOrWhiteSpace(fileName) || pathId == 0)
            {
                continue;
            }

            if (!grouped.TryGetValue(fileName, out var list))
            {
                list = new List<long>();
                grouped[fileName] = list;
            }
            list.Add(pathId);
        }
        return grouped;
    }
}
