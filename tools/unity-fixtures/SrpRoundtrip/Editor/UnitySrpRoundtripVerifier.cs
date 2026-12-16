using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class UnitySrpRoundtripVerifier
{
    [Serializable]
    private sealed class MaterialEntry
    {
        public string name;
        public string assetPath;
        public string shaderName;
        public bool shaderIsNull;
        public bool shaderIsErrorPink;
        public bool shaderIsSupported;
        public int renderQueue;
        public string renderTypeTag;
        public string[] enabledKeywords;
        public string[] boundTextureSlots;
        public bool hasBaseMap;
        public bool hasMainTex;
        public bool hasBaseColorMap;
        public bool hasUnlitColorMap;
        public bool hasBumpMap;
        public bool hasNormalMap;
        public bool hasMetallicGlossMap;
        public bool hasMaskMap;
        public bool hasOcclusionMap;
        public bool hasEmissionMap;
        public bool hasEmissiveColorMap;
        public float surfaceValue;
        public float blendValue;
        public float alphaClipValue;
        public float cutoffValue;
        public float cullValue;
        public float doubleSidedValue;
        public float srcBlend;
        public float dstBlend;
        public float zWrite;
        public float smoothness;
        public float metallic;
        public float baseColorR;
        public float baseColorG;
        public float baseColorB;
        public float baseColorA;
        public float unlitColorR;
        public float unlitColorG;
        public float unlitColorB;
        public float unlitColorA;
        public float emissionR;
        public float emissionG;
        public float emissionB;
        public bool hasAssetVersionSubAsset;
        public int assetVersionValue;
    }

    [Serializable]
    private sealed class Report
    {
        public string unityVersion;
        public string activeRenderPipelineAsset;
        public string qualityRenderPipelineAsset;
        public string installedSrpPackage;
        public string installedSrpVersion;
        public int totalMaterials;
        public int resolvedUrpMaterials;
        public int resolvedHdrpMaterials;
        public int resolvedUiMaterials;
        public int resolvedBuiltInStandardMaterials;
        public int pinkErrorMaterials;
        public int nullShaderMaterials;
        public int materialsWithAnyBoundTexture;
        public int materialsWithPrimaryAlbedoBound;
        public int totalTextures;
        public int normalMapTextures;
        public int linearNonNormalTextures;
        public int srgbTextures;
        public int totalMeshes;
        public int missingFbxMeshes;
        public string scenePath;
        public int sceneGameObjects;
        public int sceneRenderers;
        public int sceneRenderersWithNullMesh;
        public int sceneRendererMaterialSlots;
        public int sceneRendererNullMaterialSlots;
        public int sceneRendererPinkMaterialSlots;
        public int missingScripts;
        public int skinnedMeshRenderers;
        public int validSkinnedMeshRenderers;
        public bool terrainMeshValid;
        public float terrainBoundsY;
        public int verifierErrorCount;
        public string[] verifierErrors;
        public MaterialEntry[] materials;
    }

    private static readonly string[] KnownTextureSlots =
    {
        "_BaseMap", "_MainTex", "_BaseColorMap", "_UnlitColorMap", "_BaseColorMap0",
        "_BumpMap", "_NormalMap", "_NormalMap0",
        "_MetallicGlossMap", "_SpecGlossMap", "_MaskMap", "_MaskMap0",
        "_OcclusionMap", "_EmissionMap", "_EmissiveColorMap", "_DetailAlbedoMap", "_DetailNormalMap"
    };

    public static void Run()
    {
        var errors = new List<string>();
        Application.LogCallback handler = (condition, stackTrace, type) =>
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            {
                errors.Add(type + ": " + condition);
            }
        };
        Application.logMessageReceived += handler;

        try
        {
            var rep = new Report();
            rep.unityVersion = Application.unityVersion;
            rep.activeRenderPipelineAsset = GraphicsSettings.defaultRenderPipeline != null
                ? GraphicsSettings.defaultRenderPipeline.GetType().FullName + ":" + GraphicsSettings.defaultRenderPipeline.name
                : "";
            rep.qualityRenderPipelineAsset = QualitySettings.renderPipeline != null
                ? QualitySettings.renderPipeline.GetType().FullName + ":" + QualitySettings.renderPipeline.name
                : "";

            try
            {
                var pkgs = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
                foreach (var p in pkgs)
                {
                    if (p.name == "com.unity.render-pipelines.universal" || p.name == "com.unity.render-pipelines.high-definition")
                    {
                        rep.installedSrpPackage = p.name;
                        rep.installedSrpVersion = p.version;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add("PackageInfoError: " + ex.Message);
            }

            if (AssetDatabase.IsValidFolder("Assets/Meshes"))
            {
                foreach (var guid in AssetDatabase.FindAssets("", new[] { "Assets/Meshes" }))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    if (!p.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)) continue;
                    rep.totalMeshes++;
                    if (!AssetDatabase.LoadAllAssetsAtPath(p).OfType<Mesh>().Any())
                        rep.missingFbxMeshes++;
                }
            }

            if (AssetDatabase.IsValidFolder("Assets/Textures"))
            {
                foreach (var guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets/Textures" }))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    var imp = AssetImporter.GetAtPath(p) as TextureImporter;
                    if (imp == null) continue;
                    rep.totalTextures++;
                    if (imp.textureType == TextureImporterType.NormalMap) rep.normalMapTextures++;
                    else if (!imp.sRGBTexture) rep.linearNonNormalTextures++;
                    else rep.srgbTextures++;
                }
            }

            var matEntries = new List<MaterialEntry>();
            if (AssetDatabase.IsValidFolder("Assets/Materials"))
            {
                foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets/Materials" }))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    var mat = AssetDatabase.LoadAssetAtPath<Material>(p);
                    if (mat == null) continue;

                    rep.totalMaterials++;
                    var entry = new MaterialEntry
                    {
                        name = mat.name,
                        assetPath = p,
                        shaderIsNull = mat.shader == null,
                        shaderName = mat.shader != null ? mat.shader.name : "",
                        shaderIsSupported = mat.shader != null && mat.shader.isSupported,
                        renderQueue = mat.renderQueue,
                        renderTypeTag = mat.GetTag("RenderType", false, ""),
                        enabledKeywords = mat.shaderKeywords != null ? mat.shaderKeywords.OrderBy(k => k, StringComparer.Ordinal).ToArray() : Array.Empty<string>()
                    };

                    entry.shaderIsErrorPink = entry.shaderIsNull
                        || string.Equals(entry.shaderName, "Hidden/InternalErrorShader", StringComparison.OrdinalIgnoreCase);

                    if (entry.shaderIsNull) rep.nullShaderMaterials++;
                    if (entry.shaderIsErrorPink) rep.pinkErrorMaterials++;
                    else if (entry.shaderName.StartsWith("Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase)) rep.resolvedUrpMaterials++;
                    else if (entry.shaderName.StartsWith("HDRP/", StringComparison.OrdinalIgnoreCase)) rep.resolvedHdrpMaterials++;
                    else if (entry.shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)) rep.resolvedUiMaterials++;
                    else if (entry.shaderName.StartsWith("Standard", StringComparison.OrdinalIgnoreCase)) rep.resolvedBuiltInStandardMaterials++;

                    var boundSlots = new List<string>();
                    foreach (var slot in KnownTextureSlots)
                    {
                        if (!mat.HasProperty(slot)) continue;
                        var t = mat.GetTexture(slot);
                        if (t != null) boundSlots.Add(slot + "=" + t.name);
                    }
                    entry.boundTextureSlots = boundSlots.ToArray();

                    bool HasBoundTex(string prop) => mat.HasProperty(prop) && mat.GetTexture(prop) != null;
                    entry.hasBaseMap = HasBoundTex("_BaseMap");
                    entry.hasMainTex = HasBoundTex("_MainTex");
                    entry.hasBaseColorMap = HasBoundTex("_BaseColorMap");
                    entry.hasUnlitColorMap = HasBoundTex("_UnlitColorMap");
                    entry.hasBumpMap = HasBoundTex("_BumpMap");
                    entry.hasNormalMap = HasBoundTex("_NormalMap");
                    entry.hasMetallicGlossMap = HasBoundTex("_MetallicGlossMap");
                    entry.hasMaskMap = HasBoundTex("_MaskMap");
                    entry.hasOcclusionMap = HasBoundTex("_OcclusionMap");
                    entry.hasEmissionMap = HasBoundTex("_EmissionMap");
                    entry.hasEmissiveColorMap = HasBoundTex("_EmissiveColorMap");

                    if (boundSlots.Count > 0) rep.materialsWithAnyBoundTexture++;
                    if (entry.hasBaseMap || entry.hasMainTex || entry.hasBaseColorMap || entry.hasUnlitColorMap || HasBoundTex("_BaseColorMap0"))
                        rep.materialsWithPrimaryAlbedoBound++;

                    if (mat.HasProperty("_Surface")) entry.surfaceValue = mat.GetFloat("_Surface");
                    else if (mat.HasProperty("_SurfaceType")) entry.surfaceValue = mat.GetFloat("_SurfaceType");

                    if (mat.HasProperty("_Blend")) entry.blendValue = mat.GetFloat("_Blend");
                    else if (mat.HasProperty("_BlendMode")) entry.blendValue = mat.GetFloat("_BlendMode");

                    if (mat.HasProperty("_AlphaClip")) entry.alphaClipValue = mat.GetFloat("_AlphaClip");
                    else if (mat.HasProperty("_AlphaCutoffEnable")) entry.alphaClipValue = mat.GetFloat("_AlphaCutoffEnable");

                    if (mat.HasProperty("_Cutoff")) entry.cutoffValue = mat.GetFloat("_Cutoff");
                    else if (mat.HasProperty("_AlphaCutoff")) entry.cutoffValue = mat.GetFloat("_AlphaCutoff");

                    if (mat.HasProperty("_Cull")) entry.cullValue = mat.GetFloat("_Cull");
                    else if (mat.HasProperty("_CullMode")) entry.cullValue = mat.GetFloat("_CullMode");

                    if (mat.HasProperty("_DoubleSidedEnable")) entry.doubleSidedValue = mat.GetFloat("_DoubleSidedEnable");
                    if (mat.HasProperty("_SrcBlend")) entry.srcBlend = mat.GetFloat("_SrcBlend");
                    if (mat.HasProperty("_DstBlend")) entry.dstBlend = mat.GetFloat("_DstBlend");
                    if (mat.HasProperty("_ZWrite")) entry.zWrite = mat.GetFloat("_ZWrite");
                    if (mat.HasProperty("_Smoothness")) entry.smoothness = mat.GetFloat("_Smoothness");
                    if (mat.HasProperty("_Metallic")) entry.metallic = mat.GetFloat("_Metallic");

                    if (mat.HasProperty("_BaseColor"))
                    {
                        var c = mat.GetColor("_BaseColor");
                        entry.baseColorR = c.r; entry.baseColorG = c.g; entry.baseColorB = c.b; entry.baseColorA = c.a;
                    }
                    else if (mat.HasProperty("_Color"))
                    {
                        var c = mat.GetColor("_Color");
                        entry.baseColorR = c.r; entry.baseColorG = c.g; entry.baseColorB = c.b; entry.baseColorA = c.a;
                    }

                    if (mat.HasProperty("_UnlitColor"))
                    {
                        var c = mat.GetColor("_UnlitColor");
                        entry.unlitColorR = c.r; entry.unlitColorG = c.g; entry.unlitColorB = c.b; entry.unlitColorA = c.a;
                    }

                    if (mat.HasProperty("_EmissiveColor"))
                    {
                        var c = mat.GetColor("_EmissiveColor");
                        entry.emissionR = c.r; entry.emissionG = c.g; entry.emissionB = c.b;
                    }
                    else if (mat.HasProperty("_EmissionColor"))
                    {
                        var c = mat.GetColor("_EmissionColor");
                        entry.emissionR = c.r; entry.emissionG = c.g; entry.emissionB = c.b;
                    }

                    foreach (var sa in AssetDatabase.LoadAllAssetsAtPath(p))
                    {
                        if (sa == null || sa == mat) continue;
                        var tname = sa.GetType().FullName;
                        if (tname != null && tname.EndsWith(".AssetVersion", StringComparison.Ordinal))
                        {
                            entry.hasAssetVersionSubAsset = true;
                            var vf = sa.GetType().GetField("version");
                            if (vf != null && vf.GetValue(sa) is int vi) entry.assetVersionValue = vi;
                        }
                    }

                    matEntries.Add(entry);
                }
            }
            rep.materials = matEntries.OrderBy(m => m.name, StringComparer.Ordinal).ToArray();

            if (AssetDatabase.IsValidFolder("Assets/Scenes"))
            {
                var sceneGuids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets/Scenes" });
                if (sceneGuids.Length > 0)
                {
                    rep.scenePath = AssetDatabase.GUIDToAssetPath(sceneGuids[0]);
                    var scene = EditorSceneManager.OpenScene(rep.scenePath, OpenSceneMode.Single);
                    var allGos = scene.GetRootGameObjects()
                        .SelectMany(r => r.GetComponentsInChildren<Transform>(true))
                        .Select(t => t.gameObject)
                        .ToList();
                    rep.sceneGameObjects = allGos.Count;

                    foreach (var go in allGos)
                    {
                        rep.missingScripts += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go);

                        var mf = go.GetComponent<MeshFilter>();
                        var r = go.GetComponent<Renderer>();
                        if (r != null)
                        {
                            rep.sceneRenderers++;
                            if (r is MeshRenderer && (mf == null || mf.sharedMesh == null))
                                rep.sceneRenderersWithNullMesh++;

                            if (r is SkinnedMeshRenderer smr)
                            {
                                rep.skinnedMeshRenderers++;
                                if (smr.sharedMesh != null && smr.bones != null && smr.bones.Length > 0
                                    && smr.sharedMesh.bindposes != null && smr.sharedMesh.bindposes.Length == smr.bones.Length)
                                {
                                    rep.validSkinnedMeshRenderers++;
                                }
                            }

                            var mats = r.sharedMaterials;
                            if (mats != null)
                            {
                                foreach (var sm in mats)
                                {
                                    rep.sceneRendererMaterialSlots++;
                                    if (sm == null) rep.sceneRendererNullMaterialSlots++;
                                    else if (sm.shader == null || sm.shader.name == "Hidden/InternalErrorShader")
                                        rep.sceneRendererPinkMaterialSlots++;
                                }
                            }
                        }

                        if (go.name == "HillTerrain" && mf != null && mf.sharedMesh != null)
                        {
                            rep.terrainMeshValid = true;
                            rep.terrainBoundsY = mf.sharedMesh.bounds.size.y;
                        }
                    }
                }
            }

            rep.verifierErrorCount = errors.Count;
            rep.verifierErrors = errors.ToArray();

            var projectRoot = Directory.GetParent(Application.dataPath).FullName;
            File.WriteAllText(Path.Combine(projectRoot, "srp_roundtrip_report.json"), JsonUtility.ToJson(rep, true));
        }
        finally
        {
            Application.logMessageReceived -= handler;
        }
    }
}
