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
        public string effectiveRenderPipeline;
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
        public int uiCanvasCount;
        public int uiCanvasScalerCount;
        public int uiRectTransformCount;
        public int uiZeroAreaRects;
        public int uiMultiResZeroAreaRects;
        public int tmpComponentCount;
        public int tmpMissingFontCount;
        public int uiToolkitAssetCount;
        public int uiDocumentCount;
        public int uxmlLoadedCount;
        public int uxmlElementCount;
        public int ussLoadedCount;
        public int tssLoadedCount;
        public int panelSettingsLoadedCount;
        public int totalScriptsCount;
        public int recoveredScriptsCount;
        public int approximateScriptsCount;
        public int structuralStubScriptsCount;
        public int unknownProvenanceScriptsCount;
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

                        InspectUiAndTmpOnGameObject(go, rep);
                    }
                }
            }

            InspectUiToolkitAssets(rep, errors);
            InspectScriptProvenance(rep);
            rep.effectiveRenderPipeline = ResolveEffectivePipeline(rep);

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

    private static readonly Vector2[] StandardUiResolutions =
    {
        new Vector2(1280f, 720f),
        new Vector2(1920f, 1080f),
        new Vector2(2560f, 1440f),
        new Vector2(3840f, 2160f),
        new Vector2(1080f, 1920f),
        new Vector2(2560f, 1080f)
    };

    private static string ResolveEffectivePipeline(Report rep)
    {
        if (!string.IsNullOrEmpty(rep.activeRenderPipelineAsset))
        {
            if (rep.activeRenderPipelineAsset.IndexOf("Universal", StringComparison.OrdinalIgnoreCase) >= 0)
                return "URP";
            if (rep.activeRenderPipelineAsset.IndexOf("HD", StringComparison.OrdinalIgnoreCase) >= 0)
                return "HDRP";
        }
        if (!string.IsNullOrEmpty(rep.qualityRenderPipelineAsset))
        {
            if (rep.qualityRenderPipelineAsset.IndexOf("Universal", StringComparison.OrdinalIgnoreCase) >= 0)
                return "URP";
            if (rep.qualityRenderPipelineAsset.IndexOf("HD", StringComparison.OrdinalIgnoreCase) >= 0)
                return "HDRP";
        }
        if (rep.installedSrpPackage == "com.unity.render-pipelines.universal" || rep.resolvedUrpMaterials > 0)
            return "URP";
        if (rep.installedSrpPackage == "com.unity.render-pipelines.high-definition" || rep.resolvedHdrpMaterials > 0)
            return "HDRP";
        return "BuiltIn";
    }

    private static void InspectUiAndTmpOnGameObject(GameObject go, Report rep)
    {
        var components = go.GetComponents<Component>();
        if (components == null) return;

        bool isCanvas = false;
        Component canvasScalerComp = null;

        for (int i = 0; i < components.Length; i++)
        {
            var comp = components[i];
            if (comp == null) continue;
            var typeName = comp.GetType().FullName ?? string.Empty;

            if (typeName == "UnityEngine.Canvas")
            {
                isCanvas = true;
                rep.uiCanvasCount++;
            }
            else if (typeName == "UnityEngine.UI.CanvasScaler")
            {
                canvasScalerComp = comp;
                rep.uiCanvasScalerCount++;
            }
            else if (typeName == "UnityEngine.UIElements.UIDocument")
            {
                rep.uiDocumentCount++;
            }
            else if (typeName.StartsWith("TMPro.", StringComparison.Ordinal))
            {
                rep.tmpComponentCount++;
                var fontProp = comp.GetType().GetProperty("font");
                if (fontProp != null && fontProp.GetValue(comp, null) == null)
                {
                    rep.tmpMissingFontCount++;
                }
            }
        }

        var rt = go.GetComponent<RectTransform>();
        if (rt != null)
        {
            rep.uiRectTransformCount++;
            var r = rt.rect;
            if (r.width <= 0.0001f || r.height <= 0.0001f)
            {
                rep.uiZeroAreaRects++;
            }
        }

        if (isCanvas && rt != null)
        {
            EvaluateCanvasMultiResolutionBounds(go, canvasScalerComp, rep);
        }
    }

    private static void EvaluateCanvasMultiResolutionBounds(GameObject canvasGo, Component canvasScalerComp, Report rep)
    {
        var rects = canvasGo.GetComponentsInChildren<RectTransform>(true);
        if (rects == null || rects.Length == 0) return;

        int scaleMode = 0;
        float scaleFactor = 1f;
        Vector2 refRes = new Vector2(800f, 600f);
        int matchMode = 0;
        float matchWeight = 0f;

        if (canvasScalerComp != null)
        {
            var t = canvasScalerComp.GetType();
            var modeProp = t.GetProperty("uiScaleMode");
            if (modeProp != null) scaleMode = Convert.ToInt32(modeProp.GetValue(canvasScalerComp, null));
            var sfProp = t.GetProperty("scaleFactor");
            if (sfProp != null) scaleFactor = Convert.ToSingle(sfProp.GetValue(canvasScalerComp, null));
            var refProp = t.GetProperty("referenceResolution");
            if (refProp != null)
            {
                var v = refProp.GetValue(canvasScalerComp, null);
                if (v is Vector2 vec) refRes = vec;
            }
            var smmProp = t.GetProperty("screenMatchMode");
            if (smmProp != null) matchMode = Convert.ToInt32(smmProp.GetValue(canvasScalerComp, null));
            var mwProp = t.GetProperty("matchWidthOrHeight");
            if (mwProp != null) matchWeight = Convert.ToSingle(mwProp.GetValue(canvasScalerComp, null));
        }

        for (int rIdx = 0; rIdx < StandardUiResolutions.Length; rIdx++)
        {
            var screen = StandardUiResolutions[rIdx];
            float sf = scaleFactor > 0.0001f ? scaleFactor : 1f;
            if (scaleMode == 1 && refRes.x > 0.0001f && refRes.y > 0.0001f)
            {
                if (matchMode == 0)
                {
                    float logW = Mathf.Log(screen.x / refRes.x, 2f);
                    float logH = Mathf.Log(screen.y / refRes.y, 2f);
                    sf = Mathf.Pow(2f, Mathf.Lerp(logW, logH, matchWeight));
                }
                else if (matchMode == 1)
                {
                    sf = Mathf.Min(screen.x / refRes.x, screen.y / refRes.y);
                }
                else if (matchMode == 2)
                {
                    sf = Mathf.Max(screen.x / refRes.x, screen.y / refRes.y);
                }
            }
            if (sf <= 0.0001f || float.IsNaN(sf) || float.IsInfinity(sf)) sf = 1f;

            var canvasSize = new Vector2(screen.x / sf, screen.y / sf);
            var sizeByTransform = new Dictionary<Transform, Vector2>();
            sizeByTransform[canvasGo.transform] = canvasSize;

            for (int i = 0; i < rects.Length; i++)
            {
                var rt = rects[i];
                if (rt.gameObject == canvasGo) continue;
                Vector2 parentSize = canvasSize;
                if (rt.parent != null && sizeByTransform.TryGetValue(rt.parent, out var pSize))
                {
                    parentSize = pSize;
                }

                float w = (rt.anchorMax.x - rt.anchorMin.x) * parentSize.x + rt.sizeDelta.x;
                float h = (rt.anchorMax.y - rt.anchorMin.y) * parentSize.y + rt.sizeDelta.y;
                sizeByTransform[rt.transform] = new Vector2(w, h);
                if (w <= 0.0001f || h <= 0.0001f || float.IsNaN(w) || float.IsNaN(h))
                {
                    rep.uiMultiResZeroAreaRects++;
                }
            }
        }
    }

    private static void InspectUiToolkitAssets(Report rep, List<string> errors)
    {
        var allPaths = AssetDatabase.GetAllAssetPaths();
        for (int i = 0; i < allPaths.Length; i++)
        {
            var p = allPaths[i];
            if (!p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) continue;

            if (p.EndsWith(".uxml", StringComparison.OrdinalIgnoreCase))
            {
                rep.uiToolkitAssetCount++;
                var obj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(p);
                if (obj != null)
                {
                    rep.uxmlLoadedCount++;
                    try
                    {
                        var cloneMethod = obj.GetType().GetMethod("CloneTree", Type.EmptyTypes);
                        if (cloneMethod != null)
                        {
                            var tree = cloneMethod.Invoke(obj, null);
                            if (tree != null)
                            {
                                var childCountProp = tree.GetType().GetProperty("childCount");
                                if (childCountProp != null && childCountProp.GetValue(tree, null) is int cc)
                                {
                                    rep.uxmlElementCount += Math.Max(1, cc);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add("UxmlCloneError(" + p + "): " + ex.Message);
                    }
                }
                else
                {
                    errors.Add("Failed to load VisualTreeAsset at " + p);
                }
            }
            else if (p.EndsWith(".uss", StringComparison.OrdinalIgnoreCase))
            {
                rep.uiToolkitAssetCount++;
                var obj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(p);
                if (obj != null) rep.ussLoadedCount++;
                else errors.Add("Failed to load StyleSheet at " + p);
            }
            else if (p.EndsWith(".tss", StringComparison.OrdinalIgnoreCase))
            {
                rep.uiToolkitAssetCount++;
                var obj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(p);
                if (obj != null) rep.tssLoadedCount++;
                else errors.Add("Failed to load ThemeStyleSheet at " + p);
            }
            else if (p.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)
                && p.IndexOf("/UI/", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var obj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(p);
                if (obj != null && obj.GetType().Name == "PanelSettings")
                {
                    rep.uiToolkitAssetCount++;
                    rep.panelSettingsLoadedCount++;
                }
            }
        }
    }

    private static void InspectScriptProvenance(Report rep)
    {
        var projectRoot = Directory.GetParent(Application.dataPath).FullName;
        var assetsDir = Path.Combine(projectRoot, "Assets");
        if (!Directory.Exists(assetsDir)) return;

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = file.Substring(assetsDir.Length).Replace('\\', '/');
            if (rel.IndexOf("/Editor/", StringComparison.OrdinalIgnoreCase) >= 0) continue;

            rep.totalScriptsCount++;
            string kind = null;
            using (var sr = new StreamReader(file))
            {
                for (int lineIdx = 0; lineIdx < 20; lineIdx++)
                {
                    var line = sr.ReadLine();
                    if (line == null) break;
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("// RecoveryKind:", StringComparison.OrdinalIgnoreCase))
                    {
                        kind = trimmed.Substring("// RecoveryKind:".Length).Trim();
                        break;
                    }
                }
            }

            if (string.Equals(kind, "RecoveredSource", StringComparison.OrdinalIgnoreCase))
                rep.recoveredScriptsCount++;
            else if (string.Equals(kind, "ApproximateDecompiled", StringComparison.OrdinalIgnoreCase))
                rep.approximateScriptsCount++;
            else if (string.Equals(kind, "StructuralStub", StringComparison.OrdinalIgnoreCase))
                rep.structuralStubScriptsCount++;
            else
                rep.unknownProvenanceScriptsCount++;
        }
    }
}
