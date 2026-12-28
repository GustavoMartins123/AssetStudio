using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AssetStudio;

public enum UnityProjectRenderPipelineMode
{
    BuiltIn = 0,
    Auto = 1,
    Urp = 2,
    Hdrp = 3
}

public sealed class UnityProjectMaterialPipelineSummary
{
    public int TotalMaterials { get; init; }
    public int BuiltInMaterials { get; init; }
    public int UrpMaterials { get; init; }
    public int HdrpMaterials { get; init; }
    public int CustomShaderMaterials { get; init; }
    public int NativeShaderPreservedCount { get; init; }
    public int RemappedShaderCount { get; init; }
    public int FallbackToStandardCount { get; init; }
    public int MaterialsWithKeywords { get; init; }
    public int MaterialsWithNativeTextureSlots { get; init; }
}

public sealed partial class UnityProjectExporterService
{
    internal const string UrpLitShaderGuid = "933532a4fcc9baf4fa0491de14d08ed7";
    internal const string UrpSimpleLitShaderGuid = "8d2bb70cbf9db8d4da26e15b26e74248";
    internal const string UrpUnlitShaderGuid = "650dd9526735d5b46b79224bc6e94025";
    internal const string UrpBakedLitShaderGuid = "0ca6dca7396eb48e5849247ffd444914";
    internal const string UrpComplexLitShaderGuid = "ee7e4c9a5f6364b688a332c67fc32cca";
    internal const string UrpTerrainLitShaderGuid = "69c1f799e772cb6438f56c23efccb782";
    internal const string UrpParticlesLitShaderGuid = "b7839dad95683814aa64166edc107ae2";
    internal const string UrpParticlesSimpleLitShaderGuid = "8516d7a69675844a7a0b7095af7c46af";
    internal const string UrpParticlesUnlitShaderGuid = "0406db5a14f94604a8c57ccfbc9f3b46";
    internal const string UrpSpriteLitShaderGuid = "e260cfa7296ee7642b167f1eb5be5023";
    internal const string UrpSpriteUnlitShaderGuid = "13c02b14c4d048fa9653293d54f6e0e1";
    internal const string UrpSpriteMaskShaderGuid = "e39bd598ce13f44ba8af997d3e42cd18";
    internal const string UrpSpeedTree7ShaderGuid = "0f4122b9a743b744abe2fb6a0a88868b";
    internal const string UrpSpeedTree7BillboardShaderGuid = "5ec81c81908db34429b4f6ddecadd3bd";
    internal const string UrpSpeedTree8ShaderGuid = "99134b1f0c27d54469a840832a28fadf";
    internal const string UrpAssetVersionScriptGuid = "d0353a89b1f911e48b9e16bdc9f2e058";

    internal const string HdrpLitShaderGuid = "6e4ae4064600d784cac1e41a9e6f2e59";
    internal const string HdrpLitTessellationShaderGuid = "756bac9090102564582875f4c7e30202";
    internal const string HdrpLayeredLitShaderGuid = "81d02e8644315b742b154842a3a2f98c";
    internal const string HdrpLayeredLitTessellationShaderGuid = "eab0538d9d5746246806a9611c04ac4d";
    internal const string HdrpUnlitShaderGuid = "c4edd00ff2db5b24391a4fcb1762e459";
    internal const string HdrpTerrainLitShaderGuid = "eb607f5e8fc16e140b732f33d26c8c31";
    internal const string HdrpDecalShaderGuid = "1d64af84bdc970c4fae0c1e06dd95b73";
    internal const string HdrpAxfShaderGuid = "6510c57cccce5674092bdc0dd1ae98c1";
    internal const string HdrpAssetVersionScriptGuid = "da692e001514ec24dbc4cca1949ff7e8";

    internal const string UrpPipelineAssetScriptGuid = "bf2edee5c58d82540a51f03df9d42094";
    internal const string UrpRendererDataScriptGuid = "de640fe3d0db1804a85f9fc8f5cadab6";
    internal const string UrpDefaultPostProcessDataGuid = "41439944d30ece34e96484bdb6645b55";
    internal const string HdrpPipelineAssetScriptGuid = "0cf1dab834d4ec34195b920ea7bbf9ec";

    // Official stable Unity SRP / CoreRP package script GUIDs verified from Unity 6000.0 package cache.
    private static readonly Dictionary<string, (string Guid, UnityProjectRenderPipelineMode RequiredPipeline)> OfficialUnitySrpScriptGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UnityEngine.Rendering.Volume"] = ("172515602e62fb746b5d573b38a5fe58", UnityProjectRenderPipelineMode.Auto),
        ["UnityEngine.Rendering.Universal.UniversalAdditionalCameraData"] = ("a79441f348de89743a2939f4d699eac1", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.UniversalAdditionalLightData"] = ("474bcb49853aa07438625e644c072ee6", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.DecalProjector"] = ("0777d029ed3dffa4692f417d4aba19ca", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset"] = (UrpPipelineAssetScriptGuid, UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.UniversalRendererData"] = (UrpRendererDataScriptGuid, UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.Renderer2DData"] = ("11145981673336645838492a2d98e247", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.PostProcessData"] = ("572910c10080c0945a0ef731ccedc739", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.XRSystemData"] = ("307a736764ebbce44b54d72f8467b6fd", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Experimental.Rendering.Universal.RenderObjects"] = ("6b3d386ba5cd94485973aee1479b272e", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.DecalRendererFeature"] = ("a1614fc811f8f184697d9bee70ab9fe5", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusion"] = ("f62c9c65cf3354c93be831c8bc075510", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.Universal.ScreenSpaceShadows"] = ("e32e72b6a3f58a24c9033e2b9275eea0", UnityProjectRenderPipelineMode.Urp),
        ["UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData"] = ("23c1ce4fb46143f46bc5cb5224c934f6", UnityProjectRenderPipelineMode.Hdrp),
        ["UnityEngine.Rendering.HighDefinition.HDAdditionalLightData"] = ("7a68c43fe1f2a47cfa234b5eeaa98012", UnityProjectRenderPipelineMode.Hdrp),
        ["UnityEngine.Rendering.HighDefinition.DecalProjector"] = ("f19d9143a39eb3b46bc4563e9889cfbd", UnityProjectRenderPipelineMode.Hdrp),
        ["UnityEngine.Rendering.HighDefinition.CustomPassVolume"] = ("26d6499a6bd256e47b859377446493a1", UnityProjectRenderPipelineMode.Hdrp),
        ["UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset"] = (HdrpPipelineAssetScriptGuid, UnityProjectRenderPipelineMode.Hdrp)
    };

    private static readonly Dictionary<string, (string CanonicalName, string Guid)> UrpPackageShaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Universal Render Pipeline/Lit"] = ("Universal Render Pipeline/Lit", UrpLitShaderGuid),
        ["Universal Render Pipeline/Simple Lit"] = ("Universal Render Pipeline/Simple Lit", UrpSimpleLitShaderGuid),
        ["Universal Render Pipeline/Unlit"] = ("Universal Render Pipeline/Unlit", UrpUnlitShaderGuid),
        ["Universal Render Pipeline/Baked Lit"] = ("Universal Render Pipeline/Baked Lit", UrpBakedLitShaderGuid),
        ["Universal Render Pipeline/Complex Lit"] = ("Universal Render Pipeline/Complex Lit", UrpComplexLitShaderGuid),
        ["Universal Render Pipeline/Terrain/Lit"] = ("Universal Render Pipeline/Terrain/Lit", UrpTerrainLitShaderGuid),
        ["Universal Render Pipeline/Particles/Lit"] = ("Universal Render Pipeline/Particles/Lit", UrpParticlesLitShaderGuid),
        ["Universal Render Pipeline/Particles/Simple Lit"] = ("Universal Render Pipeline/Particles/Simple Lit", UrpParticlesSimpleLitShaderGuid),
        ["Universal Render Pipeline/Particles/Unlit"] = ("Universal Render Pipeline/Particles/Unlit", UrpParticlesUnlitShaderGuid),
        ["Universal Render Pipeline/2D/Sprite-Lit-Default"] = ("Universal Render Pipeline/2D/Sprite-Lit-Default", UrpSpriteLitShaderGuid),
        ["Universal Render Pipeline/2D/Sprite-Unlit-Default"] = ("Universal Render Pipeline/2D/Sprite-Unlit-Default", UrpSpriteUnlitShaderGuid),
        ["Universal Render Pipeline/2D/Sprite-Mask"] = ("Universal Render Pipeline/2D/Sprite-Mask", UrpSpriteMaskShaderGuid),
        ["Universal Render Pipeline/Nature/SpeedTree7"] = ("Universal Render Pipeline/Nature/SpeedTree7", UrpSpeedTree7ShaderGuid),
        ["Universal Render Pipeline/Nature/SpeedTree7 Billboard"] = ("Universal Render Pipeline/Nature/SpeedTree7 Billboard", UrpSpeedTree7BillboardShaderGuid),
        ["Universal Render Pipeline/Nature/SpeedTree8"] = ("Universal Render Pipeline/Nature/SpeedTree8", UrpSpeedTree8ShaderGuid),
        ["Lightweight Render Pipeline/Lit"] = ("Universal Render Pipeline/Lit", UrpLitShaderGuid),
        ["Lightweight Render Pipeline/Simple Lit"] = ("Universal Render Pipeline/Simple Lit", UrpSimpleLitShaderGuid),
        ["Lightweight Render Pipeline/Unlit"] = ("Universal Render Pipeline/Unlit", UrpUnlitShaderGuid),
        ["Lightweight Render Pipeline/Terrain/Lit"] = ("Universal Render Pipeline/Terrain/Lit", UrpTerrainLitShaderGuid),
        ["Lightweight Render Pipeline/Particles/Lit"] = ("Universal Render Pipeline/Particles/Lit", UrpParticlesLitShaderGuid),
        ["Lightweight Render Pipeline/Particles/Simple Lit"] = ("Universal Render Pipeline/Particles/Simple Lit", UrpParticlesSimpleLitShaderGuid),
        ["Lightweight Render Pipeline/Particles/Unlit"] = ("Universal Render Pipeline/Particles/Unlit", UrpParticlesUnlitShaderGuid)
    };

    private static readonly Dictionary<string, (string CanonicalName, string Guid)> HdrpPackageShaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HDRP/Lit"] = ("HDRP/Lit", HdrpLitShaderGuid),
        ["High Definition Render Pipeline/Lit"] = ("HDRP/Lit", HdrpLitShaderGuid),
        ["HDRP/LitTessellation"] = ("HDRP/LitTessellation", HdrpLitTessellationShaderGuid),
        ["HDRP/LayeredLit"] = ("HDRP/LayeredLit", HdrpLayeredLitShaderGuid),
        ["HDRP/LayeredLitTessellation"] = ("HDRP/LayeredLitTessellation", HdrpLayeredLitTessellationShaderGuid),
        ["HDRP/Unlit"] = ("HDRP/Unlit", HdrpUnlitShaderGuid),
        ["High Definition Render Pipeline/Unlit"] = ("HDRP/Unlit", HdrpUnlitShaderGuid),
        ["HDRP/TerrainLit"] = ("HDRP/TerrainLit", HdrpTerrainLitShaderGuid),
        ["High Definition Render Pipeline/TerrainLit"] = ("HDRP/TerrainLit", HdrpTerrainLitShaderGuid),
        ["HDRP/Decal"] = ("HDRP/Decal", HdrpDecalShaderGuid),
        ["HDRP/AxF"] = ("HDRP/AxF", HdrpAxfShaderGuid)
    };

    private readonly struct ResolvedMaterialShaderTarget
    {
        public int BuiltInFileId { get; init; }
        public string? PackageGuid { get; init; }
        public string TargetShaderName { get; init; }
        public bool PreservedNative { get; init; }
        public bool IsUrpPackageShader { get; init; }
        public bool IsHdrpPackageShader { get; init; }
        public bool IsFallbackToStandard { get; init; }
    }

    private static string FormatRenderPipelineLabel(UnityProjectRenderPipelineMode mode) => mode switch
    {
        UnityProjectRenderPipelineMode.Urp => "URP",
        UnityProjectRenderPipelineMode.Hdrp => "HDRP",
        _ => "BuiltIn"
    };

    private static string ResolveSrpPackageVersion(string? unityVersion)
    {
        if (string.IsNullOrWhiteSpace(unityVersion))
        {
            return "14.0.12";
        }

        var parts = unityVersion.Split('.');
        if (parts.Length >= 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
        {
            if (major >= 7000)
            {
                return "17.7.0";
            }
            if (major >= 6000)
            {
                return minor >= 7 ? "17.7.0" : minor >= 5 ? "17.5.0" : minor >= 3 ? "17.3.0" : "17.0.4";
            }
            if (major == 2023)
            {
                return "16.0.6";
            }
            if (major == 2022)
            {
                return "14.0.12";
            }
            if (major == 2021)
            {
                return "12.1.15";
            }
            if (major == 2020)
            {
                return minor >= 2 ? "10.10.1" : "8.3.1";
            }
            if (major == 2019)
            {
                return minor >= 3 ? "7.7.1" : minor == 2 ? "6.9.2" : "5.16.1";
            }
        }

        return "14.0.12";
    }

    private static bool IsLinearMaterialTextureProperty(string? propName)
    {
        if (string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        return string.Equals(propName, "_MaskMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MaskMap0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MaskAtlas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MixMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MetallicGlossMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MetallicMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MetallicTex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_SpecGlossMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_OcclusionMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_OcclusionTex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_ParallaxMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_HeightMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_DetailMask", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_CoatMaskMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_SmoothnessMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_RoughnessMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_RoughnessTex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_BentNormalMap", StringComparison.OrdinalIgnoreCase);
    }

    private static UnityProjectRenderPipelineMode ClassifyMaterialSourcePipeline(Material mat, string? shaderName)
    {
        if (ShaderConversionClassifier.IsHdrpShader(shaderName))
        {
            return UnityProjectRenderPipelineMode.Hdrp;
        }
        if (ShaderConversionClassifier.IsUrpShader(shaderName))
        {
            return UnityProjectRenderPipelineMode.Urp;
        }

        var props = mat.m_SavedProperties;
        if (props != null)
        {
            bool hasSurfaceType = HasFloatProperty(props, "_SurfaceType");
            bool hasHdrpMask = HasTexProperty(props, "_MaskMap") || HasTexProperty(props, "_BaseColorMap");
            if (hasSurfaceType || (hasHdrpMask && HasFloatProperty(props, "_BlendMode")))
            {
                return UnityProjectRenderPipelineMode.Hdrp;
            }

            if (HasTexProperty(props, "_BaseMap")
                && (HasFloatProperty(props, "_Surface")
                    || HasFloatProperty(props, "_WorkflowMode")
                    || HasFloatProperty(props, "_AlphaClip")))
            {
                return UnityProjectRenderPipelineMode.Urp;
            }
        }

        return UnityProjectRenderPipelineMode.BuiltIn;
    }

    private static void ResolveRenderPipelineForState(ExportState state)
    {
        int urpSignals = 0;
        int hdrpSignals = 0;

        for (int i = 0; i < state.MaterialsToExport.Count; i++)
        {
            var matAsset = state.MaterialsToExport[i];
            var srcPipeline = ClassifyMaterialSourcePipeline(matAsset.Material, matAsset.OriginalShaderName);
            matAsset.SourcePipeline = srcPipeline;
            if (srcPipeline == UnityProjectRenderPipelineMode.Hdrp)
            {
                hdrpSignals++;
            }
            else if (srcPipeline == UnityProjectRenderPipelineMode.Urp)
            {
                urpSignals++;
            }
        }

        for (int i = 0; i < state.TerrainAssets.Count; i++)
        {
            var terrainMatPtr = state.TerrainAssets[i].Terrain.m_MaterialTemplate;
            if (terrainMatPtr != null && !terrainMatPtr.IsNull && terrainMatPtr.TryGet(out var terrainMat) && terrainMat != null)
            {
                var sn = ResolveShaderName(terrainMat);
                var srcPipeline = ClassifyMaterialSourcePipeline(terrainMat, sn);
                if (srcPipeline == UnityProjectRenderPipelineMode.Hdrp) hdrpSignals++;
                else if (srcPipeline == UnityProjectRenderPipelineMode.Urp) urpSignals++;
            }
        }

        var detected = state.UrpAssets != null
            ? UnityProjectRenderPipelineMode.Urp
            : hdrpSignals > 0 && hdrpSignals >= urpSignals
            ? UnityProjectRenderPipelineMode.Hdrp
            : urpSignals > 0
                ? UnityProjectRenderPipelineMode.Urp
                : UnityProjectRenderPipelineMode.BuiltIn;

        var effective = state.Options.TargetRenderPipeline == UnityProjectRenderPipelineMode.Auto
            ? detected
            : state.Options.TargetRenderPipeline;

        state.DetectedRenderPipeline = detected;
        state.EffectiveRenderPipeline = effective;
        if (effective == UnityProjectRenderPipelineMode.Urp)
        {
            state.RequiresUrpPackage = true;
            RemapOfficialSrpPackageScripts(state, effective);
            WriteSrpPipelineAssetsAndProjectSettings(state);
        }
        else if (effective == UnityProjectRenderPipelineMode.Hdrp)
        {
            state.RequiresHdrpPackage = true;
            RemapOfficialSrpPackageScripts(state, effective);
            WriteSrpPipelineAssetsAndProjectSettings(state);
        }
    }

    internal static bool TryResolveOfficialSrpScriptGuid(
        string? ns,
        string? className,
        UnityProjectRenderPipelineMode effectivePipeline,
        out string officialGuid)
    {
        officialGuid = string.Empty;
        var cls = className?.Trim();
        if (string.IsNullOrEmpty(cls)) return false;

        var trimmedNs = ns?.Trim();
        if (!string.IsNullOrEmpty(trimmedNs)
            && OfficialUnitySrpScriptGuids.TryGetValue($"{trimmedNs}.{cls}", out var exact)
            && (exact.RequiredPipeline == UnityProjectRenderPipelineMode.Auto || exact.RequiredPipeline == effectivePipeline))
        {
            officialGuid = exact.Guid;
            return true;
        }

        return false;
    }

    private static void RemapOfficialSrpPackageScripts(ExportState state, UnityProjectRenderPipelineMode effectivePipeline)
    {
        if (state.ScriptUsage.Count == 0) return;

        var guidRemap = new Dictionary<string, (string OfficialGuid, ScriptUsageCounter Source)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in state.ScriptUsage)
        {
            var counter = kvp.Value;
            if (counter.IsOfficialUnityPackage) continue;
            if (TryResolveOfficialSrpScriptGuid(counter.Namespace, counter.ClassName, effectivePipeline, out var officialGuid)
                && !string.Equals(kvp.Key, officialGuid, StringComparison.OrdinalIgnoreCase))
            {
                guidRemap[kvp.Key] = (officialGuid, counter);
            }
        }

        if (guidRemap.Count == 0) return;

        foreach (var kvp in guidRemap)
        {
            var oldGuid = kvp.Key;
            var (officialGuid, oldCounter) = kvp.Value;
            state.ScriptUsage.Remove(oldGuid);
            if (state.ScriptUsage.TryGetValue(officialGuid, out var existing))
            {
                existing.Count += oldCounter.Count;
            }
            else
            {
                state.ScriptUsage[officialGuid] = new ScriptUsageCounter
                {
                    Assembly = oldCounter.Assembly,
                    Namespace = oldCounter.Namespace,
                    ClassName = oldCounter.ClassName,
                    Guid = officialGuid,
                    IsOfficialUnityPackage = true,
                    SampleBehaviour = oldCounter.SampleBehaviour,
                    SampleScript = oldCounter.SampleScript,
                    RecoveryKind = ScriptRecoveryKind.RecoveredSource,
                    SourceOrigin = ScriptSourceOrigin.OfficialUnityPackage,
                    RelativeAssetPath = oldCounter.RelativeAssetPath,
                    FieldCount = oldCounter.FieldCount,
                    Count = oldCounter.Count
                };
            }
        }

        for (int n = 0; n < state.SceneNodes.Count; n++)
        {
            var comps = state.SceneNodes[n].Components;
            for (int c = 0; c < comps.Count; c++)
            {
                var comp = comps[c];
                if (!string.IsNullOrEmpty(comp.MonoScriptGuid)
                    && guidRemap.TryGetValue(comp.MonoScriptGuid, out var mapped))
                {
                    comps[c] = new ExportedComponentRecord
                    {
                        Kind = comp.Kind,
                        FileId = comp.FileId,
                        OwnerGameObjectFileId = comp.OwnerGameObjectFileId,
                        OwnerGameObjectName = comp.OwnerGameObjectName,
                        OwnerNode = comp.OwnerNode,
                        SourceObject = comp.SourceObject,
                        ResolvedMesh = comp.ResolvedMesh,
                        ExtraResolvedMeshes = comp.ExtraResolvedMeshes,
                        ResolvedMaterials = comp.ResolvedMaterials,
                        ResolvedTerrain = comp.ResolvedTerrain,
                        ResolvedNativeTerrain = comp.ResolvedNativeTerrain,
                        ResolvedVfxAsset = comp.ResolvedVfxAsset,
                        MonoScriptGuid = mapped.OfficialGuid,
                        IsBuiltInUiDocument = comp.IsBuiltInUiDocument
                    };
                }
            }
        }
    }

    private static bool IsUnityTerrainShaderName(string shaderName)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return false;
        }

        return shaderName.StartsWith("Nature/Terrain/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Universal Render Pipeline/Terrain/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Lightweight Render Pipeline/Terrain/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("HDRP/Terrain", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("High Definition Render Pipeline/Terrain", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Hidden/TerrainEngine/", StringComparison.OrdinalIgnoreCase)
            || shaderName.EndsWith("/Terrain/Lit", StringComparison.OrdinalIgnoreCase)
            || shaderName.EndsWith("/TerrainLit", StringComparison.OrdinalIgnoreCase);
    }

    private static ResolvedMaterialShaderTarget ResolveMaterialShaderTarget(
        ExportedMaterialAsset asset,
        UnityProjectRenderPipelineMode effectivePipeline)
    {
        var origName = asset.OriginalShaderName ?? string.Empty;

        if (effectivePipeline == UnityProjectRenderPipelineMode.BuiltIn)
        {
            if (!string.IsNullOrEmpty(origName) && BuiltInUnityShaderFileIds.TryGetValue(origName, out var knownId))
            {
                bool isDirectBuiltIn = !ShaderConversionClassifier.IsUrpShader(origName) && !ShaderConversionClassifier.IsHdrpShader(origName);
                return new ResolvedMaterialShaderTarget
                {
                    BuiltInFileId = knownId,
                    TargetShaderName = isDirectBuiltIn ? origName : (knownId == 10753 ? "Sprites/Default" : "Standard"),
                    PreservedNative = isDirectBuiltIn,
                    IsFallbackToStandard = !isDirectBuiltIn && knownId == 46
                };
            }

            return new ResolvedMaterialShaderTarget
            {
                BuiltInFileId = 46,
                TargetShaderName = "Standard",
                PreservedNative = false,
                IsFallbackToStandard = true
            };
        }

        if (effectivePipeline == UnityProjectRenderPipelineMode.Urp)
        {
            if (string.Equals(origName, "UI/Default", StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedMaterialShaderTarget
                {
                    BuiltInFileId = 10770,
                    TargetShaderName = "UI/Default",
                    PreservedNative = true
                };
            }

            if (!string.IsNullOrEmpty(origName) && UrpPackageShaders.TryGetValue(origName, out var exactUrp))
            {
                return new ResolvedMaterialShaderTarget
                {
                    PackageGuid = exactUrp.Guid,
                    TargetShaderName = exactUrp.CanonicalName,
                    PreservedNative = true,
                    IsUrpPackageShader = true
                };
            }

            if (ShaderConversionClassifier.IsUrpUnlitShader(origName)
                || ShaderConversionClassifier.IsHdrpUnlitShader(origName)
                || origName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedMaterialShaderTarget
                {
                    PackageGuid = UrpUnlitShaderGuid,
                    TargetShaderName = "Universal Render Pipeline/Unlit",
                    PreservedNative = false,
                    IsUrpPackageShader = true
                };
            }

            if (origName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedMaterialShaderTarget
                {
                    PackageGuid = UrpSpriteUnlitShaderGuid,
                    TargetShaderName = "Universal Render Pipeline/2D/Sprite-Unlit-Default",
                    PreservedNative = false,
                    IsUrpPackageShader = true
                };
            }

            if (origName.Contains("Particles/", StringComparison.OrdinalIgnoreCase))
            {
                bool isLitParticles = origName.Contains("Surface", StringComparison.OrdinalIgnoreCase)
                    || (origName.Contains("Lit", StringComparison.OrdinalIgnoreCase) && !origName.Contains("Unlit", StringComparison.OrdinalIgnoreCase));
                return new ResolvedMaterialShaderTarget
                {
                    PackageGuid = isLitParticles ? UrpParticlesLitShaderGuid : UrpParticlesUnlitShaderGuid,
                    TargetShaderName = isLitParticles ? "Universal Render Pipeline/Particles/Lit" : "Universal Render Pipeline/Particles/Unlit",
                    PreservedNative = false,
                    IsUrpPackageShader = true
                };
            }

            if (IsUnityTerrainShaderName(origName))
            {
                return new ResolvedMaterialShaderTarget
                {
                    PackageGuid = UrpTerrainLitShaderGuid,
                    TargetShaderName = "Universal Render Pipeline/Terrain/Lit",
                    PreservedNative = false,
                    IsUrpPackageShader = true
                };
            }

            return new ResolvedMaterialShaderTarget
            {
                PackageGuid = UrpLitShaderGuid,
                TargetShaderName = "Universal Render Pipeline/Lit",
                PreservedNative = false,
                IsUrpPackageShader = true
            };
        }

        // HDRP target
        if (string.Equals(origName, "UI/Default", StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedMaterialShaderTarget
            {
                BuiltInFileId = 10770,
                TargetShaderName = "UI/Default",
                PreservedNative = true
            };
        }

        if (!string.IsNullOrEmpty(origName) && HdrpPackageShaders.TryGetValue(origName, out var exactHdrp))
        {
            return new ResolvedMaterialShaderTarget
            {
                PackageGuid = exactHdrp.Guid,
                TargetShaderName = exactHdrp.CanonicalName,
                PreservedNative = true,
                IsHdrpPackageShader = true
            };
        }

        if (ShaderConversionClassifier.IsHdrpUnlitShader(origName)
            || ShaderConversionClassifier.IsUrpUnlitShader(origName)
            || origName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase)
            || origName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedMaterialShaderTarget
            {
                PackageGuid = HdrpUnlitShaderGuid,
                TargetShaderName = "HDRP/Unlit",
                PreservedNative = false,
                IsHdrpPackageShader = true
            };
        }

        if (IsUnityTerrainShaderName(origName))
        {
            return new ResolvedMaterialShaderTarget
            {
                PackageGuid = HdrpTerrainLitShaderGuid,
                TargetShaderName = "HDRP/TerrainLit",
                PreservedNative = false,
                IsHdrpPackageShader = true
            };
        }

        if (origName.Contains("Decal", StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedMaterialShaderTarget
            {
                PackageGuid = HdrpDecalShaderGuid,
                TargetShaderName = "HDRP/Decal",
                PreservedNative = false,
                IsHdrpPackageShader = true
            };
        }

        return new ResolvedMaterialShaderTarget
        {
            PackageGuid = HdrpLitShaderGuid,
            TargetShaderName = "HDRP/Lit",
            PreservedNative = false,
            IsHdrpPackageShader = true
        };
    }

    private static void WriteSrpMaterialFileStreaming(
        string matPath,
        ExportedMaterialAsset asset,
        ResolvedMaterialShaderTarget target,
        UnityProjectRenderPipelineMode effectivePipeline)
    {
        var mat = asset.Material;
        using var fs = new FileStream(matPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        var props = mat.m_SavedProperties;
        bool isUrp = effectivePipeline == UnityProjectRenderPipelineMode.Urp;
        bool isHdrp = effectivePipeline == UnityProjectRenderPipelineMode.Hdrp;
        bool isHdrpUnlit = isHdrp && string.Equals(target.PackageGuid, HdrpUnlitShaderGuid, StringComparison.Ordinal);
        bool isUrpSpriteLit = isUrp && string.Equals(target.PackageGuid, UrpSpriteLitShaderGuid, StringComparison.Ordinal);
        bool isUrpSpriteUnlit = isUrp && string.Equals(target.PackageGuid, UrpSpriteUnlitShaderGuid, StringComparison.Ordinal);
        bool isUrpSprite = isUrpSpriteLit || isUrpSpriteUnlit;
        var origShaderName = asset.OriginalShaderName ?? string.Empty;
        var matBaseName = string.IsNullOrEmpty(mat.m_Name) ? asset.SafeName : mat.m_Name;

        // Build effective texture slots preserving all originals + ensuring native target SRP slots are bound.
        var effectiveTexEnvs = new List<(string PropName, ExportedTextureAsset? Texture, Vector2 Scale, Vector2 Offset)>(asset.ResolvedTexEnvs.Count + 8);
        var boundTexByProp = new Dictionary<string, (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)>(StringComparer.Ordinal);
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset, int Priority)? bestAlbedo = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset, int Priority)? bestNormal = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset, int Priority)? bestMetallic = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestOcclusion = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestEmission = null;

        for (int i = 0; i < asset.ResolvedTexEnvs.Count; i++)
        {
            var entry = asset.ResolvedTexEnvs[i];
            effectiveTexEnvs.Add(entry);
            if (entry.Texture != null && entry.Texture.Exported)
            {
                boundTexByProp[entry.PropName] = (entry.Texture, entry.Scale, entry.Offset);
                var texName = !string.IsNullOrWhiteSpace(entry.Texture.Texture.m_Name)
                    ? entry.Texture.Texture.m_Name
                    : entry.Texture.SafeName;
                int dest = ModelConverter.GetTextureDestination(entry.PropName);
                if (dest == 0 && !entry.Texture.IsNormalMap)
                {
                    int prio = ModelConverter.GetDiffuseSlotPriority(entry.PropName);
                    if (!bestAlbedo.HasValue || prio < bestAlbedo.Value.Priority)
                    {
                        bestAlbedo = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (dest == 1)
                {
                    int prio = string.Equals(entry.PropName, "_BumpMap", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.PropName, "_NormalMap", StringComparison.OrdinalIgnoreCase)
                        ? 0 : 5;
                    if (!bestNormal.HasValue || prio < bestNormal.Value.Priority)
                    {
                        bestNormal = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (dest == 3 || IsExplicitMetallicOrMaskSlot(entry.PropName))
                {
                    int prio = string.Equals(entry.PropName, "_MetallicGlossMap", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.PropName, "_MaskMap", StringComparison.OrdinalIgnoreCase)
                        ? 0 : 5;
                    if (!bestMetallic.HasValue || prio < bestMetallic.Value.Priority)
                    {
                        bestMetallic = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (dest == 5 && !bestOcclusion.HasValue)
                {
                    bestOcclusion = (entry.Texture, entry.Scale, entry.Offset);
                }
                else if (dest == 4 && !bestEmission.HasValue)
                {
                    bestEmission = (entry.Texture, entry.Scale, entry.Offset);
                }
                else if (IsExplicitAlbedoAtlasSlot(entry.PropName) && !entry.Texture.IsNormalMap)
                {
                    const int prio = 12;
                    if (!bestAlbedo.HasValue || prio < bestAlbedo.Value.Priority)
                    {
                        bestAlbedo = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (IsExplicitNormalAtlasSlot(entry.PropName))
                {
                    const int prio = 6;
                    if (!bestNormal.HasValue || prio < bestNormal.Value.Priority)
                    {
                        bestNormal = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (dest < 0 && !IsNonSemanticAuxiliarySlot(entry.PropName))
                {
                    // Fallback for ShaderGraph auto-generated slots (e.g. Texture2D_7A4467E) using texture asset naming.
                    int nameAffinityBonus = SharesMaterialNamePrefix(texName, matBaseName) ? 0 : 5;
                    if (entry.Texture.IsNormalMap || ModelConverter.IsLikelyNormalMapTextureAssetName(texName))
                    {
                        int prio = 20 + nameAffinityBonus;
                        if (!bestNormal.HasValue || prio < bestNormal.Value.Priority)
                        {
                            bestNormal = (entry.Texture, entry.Scale, entry.Offset, prio);
                        }
                    }
                    else if (IsLikelyMaskOrMixTextureAssetName(texName))
                    {
                        int prio = 20 + nameAffinityBonus;
                        if (!bestMetallic.HasValue || prio < bestMetallic.Value.Priority)
                        {
                            bestMetallic = (entry.Texture, entry.Scale, entry.Offset, prio);
                        }
                    }
                    else if (ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix(texName)
                        && !ModelConverter.IsLikelyNonDiffuseTextureAssetName(texName))
                    {
                        int prio = 20 + nameAffinityBonus;
                        if (!bestAlbedo.HasValue || prio < bestAlbedo.Value.Priority)
                        {
                            bestAlbedo = (entry.Texture, entry.Scale, entry.Offset, prio);
                        }
                    }
                }
            }
        }

        void EnsureTextureSlot(string propName, (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? source, bool insertAtStart = false)
        {
            if (!source.HasValue || boundTexByProp.ContainsKey(propName))
            {
                return;
            }
            var aliased = (propName, (ExportedTextureAsset?)source.Value.Texture, source.Value.Scale, source.Value.Offset);
            int existingIdx = effectiveTexEnvs.FindIndex(e => string.Equals(e.PropName, propName, StringComparison.Ordinal));
            if (existingIdx >= 0) effectiveTexEnvs[existingIdx] = aliased;
            else if (insertAtStart) effectiveTexEnvs.Insert(0, aliased);
            else effectiveTexEnvs.Add(aliased);
            boundTexByProp[propName] = source.Value;
        }

        var albedo = bestAlbedo.HasValue ? (bestAlbedo.Value.Texture, bestAlbedo.Value.Scale, bestAlbedo.Value.Offset) : ((ExportedTextureAsset, Vector2, Vector2)?)null;
        var normal = bestNormal.HasValue ? (bestNormal.Value.Texture, bestNormal.Value.Scale, bestNormal.Value.Offset) : ((ExportedTextureAsset, Vector2, Vector2)?)null;
        var metallic = bestMetallic.HasValue ? (bestMetallic.Value.Texture, bestMetallic.Value.Scale, bestMetallic.Value.Offset) : ((ExportedTextureAsset, Vector2, Vector2)?)null;

        if (isUrp)
        {
            if (isUrpSprite)
            {
                EnsureTextureSlot("_MainTex", albedo, insertAtStart: true);
                if (isUrpSpriteLit)
                {
                    EnsureTextureSlot("_NormalMap", normal);
                }
            }
            else
            {
                EnsureTextureSlot("_BaseMap", albedo, insertAtStart: true);
                EnsureTextureSlot("_BumpMap", normal);
                EnsureTextureSlot("_MetallicGlossMap", metallic);
                EnsureTextureSlot("_OcclusionMap", bestOcclusion);
                EnsureTextureSlot("_EmissionMap", bestEmission);
            }
        }
        else if (isHdrp)
        {
            if (isHdrpUnlit)
            {
                EnsureTextureSlot("_UnlitColorMap", albedo, insertAtStart: true);
                EnsureTextureSlot("_BaseColorMap", albedo);
                EnsureTextureSlot("_EmissiveColorMap", bestEmission);
            }
            else
            {
                EnsureTextureSlot("_BaseColorMap", albedo, insertAtStart: true);
                EnsureTextureSlot("_NormalMap", normal);
                EnsureTextureSlot("_MaskMap", metallic);
                EnsureTextureSlot("_EmissiveColorMap", bestEmission);
            }
        }

        // Build effective floats preserving all originals + synthesizing coherent SRP surface/blend/alpha-clip/cull/PBR states.
        var effectiveFloats = new List<KeyValuePair<string, float>>();
        var floatLookup = new Dictionary<string, float>(StringComparer.Ordinal);
        if (props?.m_Floats != null)
        {
            for (int i = 0; i < props.m_Floats.Length; i++)
            {
                var kv = props.m_Floats[i];
                effectiveFloats.Add(kv);
                floatLookup[kv.Key] = kv.Value;
            }
        }

        void EnsureFloat(string key, float value)
        {
            if (!floatLookup.ContainsKey(key))
            {
                effectiveFloats.Add(new KeyValuePair<string, float>(key, value));
                floatLookup[key] = value;
            }
        }

        void SetOrAddFloat(string key, float value)
        {
            if (floatLookup.ContainsKey(key))
            {
                for (int i = 0; i < effectiveFloats.Count; i++)
                {
                    if (string.Equals(effectiveFloats[i].Key, key, StringComparison.Ordinal))
                    {
                        effectiveFloats[i] = new KeyValuePair<string, float>(key, value);
                    }
                }
                floatLookup[key] = value;
            }
            else
            {
                effectiveFloats.Add(new KeyValuePair<string, float>(key, value));
                floatLookup[key] = value;
            }
        }

        var legacyHint = ClassifyLegacyShaderTransparency(origShaderName);
        bool isTransparent = DetermineTransparentSurface(mat, floatLookup, legacyHint);
        bool isAlphaClip = DetermineAlphaClip(mat, floatLookup, legacyHint);
        float alphaCutoff = ResolveAlphaCutoff(floatLookup);
        bool isDoubleSided = DetermineDoubleSided(floatLookup);
        bool overrideRemappedBlend = !target.PreservedNative && (isTransparent || legacyHint.IsTransparent);

        float resolvedUrpBlend = 0f;
        float resolvedHdrpBlend = 0f;

        if (isUrp)
        {
            if (overrideRemappedBlend)
            {
                SetOrAddFloat("_Surface", isTransparent ? 1f : 0f);
            }
            else
            {
                EnsureFloat("_Surface", isTransparent ? 1f : 0f);
            }

            resolvedUrpBlend = ResolveUrpBlendMode(floatLookup, legacyHint, !target.PreservedNative);
            if (overrideRemappedBlend && legacyHint.BlendMode.HasValue)
            {
                SetOrAddFloat("_Blend", resolvedUrpBlend);
            }
            else
            {
                EnsureFloat("_Blend", resolvedUrpBlend);
            }

            EnsureFloat("_AlphaClip", isAlphaClip ? 1f : 0f);
            EnsureFloat("_Cutoff", alphaCutoff);
            EnsureFloat("_Cull", isDoubleSided ? 0f : 2f);
            if (!floatLookup.ContainsKey("_Smoothness") && floatLookup.TryGetValue("_Glossiness", out var gloss))
            {
                EnsureFloat("_Smoothness", gloss);
            }
            if (!floatLookup.ContainsKey("_BumpScale") && floatLookup.TryGetValue("_NormalScale", out var nScale))
            {
                EnsureFloat("_BumpScale", nScale);
            }

            if (isTransparent)
            {
                var (srcB, dstB, srcA, dstA) = ResolveUrpBlendFactors(resolvedUrpBlend);
                if (overrideRemappedBlend)
                {
                    SetOrAddFloat("_SrcBlend", srcB);
                    SetOrAddFloat("_DstBlend", dstB);
                    SetOrAddFloat("_SrcBlendAlpha", srcA);
                    SetOrAddFloat("_DstBlendAlpha", dstA);
                    SetOrAddFloat("_ZWrite", 0f);
                }
                else
                {
                    EnsureFloat("_SrcBlend", srcB);
                    EnsureFloat("_DstBlend", dstB);
                    EnsureFloat("_SrcBlendAlpha", srcA);
                    EnsureFloat("_DstBlendAlpha", dstA);
                    EnsureFloat("_ZWrite", 0f);
                }
            }
        }
        else if (isHdrp)
        {
            if (overrideRemappedBlend)
            {
                SetOrAddFloat("_SurfaceType", isTransparent ? 1f : 0f);
            }
            else
            {
                EnsureFloat("_SurfaceType", isTransparent ? 1f : 0f);
            }

            resolvedHdrpBlend = ResolveHdrpBlendMode(floatLookup, legacyHint, !target.PreservedNative);
            if (overrideRemappedBlend && legacyHint.BlendMode.HasValue)
            {
                SetOrAddFloat("_BlendMode", resolvedHdrpBlend);
            }
            else
            {
                EnsureFloat("_BlendMode", resolvedHdrpBlend);
            }

            EnsureFloat("_AlphaCutoffEnable", isAlphaClip ? 1f : 0f);
            EnsureFloat("_AlphaCutoff", alphaCutoff);
            EnsureFloat("_DoubleSidedEnable", isDoubleSided ? 1f : 0f);
            float cullVal = isDoubleSided ? 0f : 2f;
            EnsureFloat("_CullMode", cullVal);
            EnsureFloat("_CullModeForward", cullVal);
            EnsureFloat("_OpaqueCullMode", cullVal);
            EnsureFloat("_TransparentCullMode", cullVal);
            if (!floatLookup.ContainsKey("_Smoothness") && floatLookup.TryGetValue("_Glossiness", out var gloss))
            {
                EnsureFloat("_Smoothness", gloss);
            }
            if (!floatLookup.ContainsKey("_NormalScale") && floatLookup.TryGetValue("_BumpScale", out var bScale))
            {
                EnsureFloat("_NormalScale", bScale);
            }

            if (isTransparent)
            {
                var (srcB, dstB, srcA, dstA) = ResolveHdrpBlendFactors(resolvedHdrpBlend);
                if (overrideRemappedBlend)
                {
                    SetOrAddFloat("_SrcBlend", srcB);
                    SetOrAddFloat("_DstBlend", dstB);
                    SetOrAddFloat("_AlphaSrcBlend", srcA);
                    SetOrAddFloat("_AlphaDstBlend", dstA);
                    SetOrAddFloat("_ZWrite", 0f);
                    SetOrAddFloat("_TransparentZWrite", 0f);
                    SetOrAddFloat("_RenderQueueType", 5f);
                }
                else
                {
                    EnsureFloat("_SrcBlend", srcB);
                    EnsureFloat("_DstBlend", dstB);
                    EnsureFloat("_AlphaSrcBlend", srcA);
                    EnsureFloat("_AlphaDstBlend", dstA);
                    EnsureFloat("_ZWrite", 0f);
                    EnsureFloat("_TransparentZWrite", 0f);
                    EnsureFloat("_RenderQueueType", 5f);
                }
            }
            else
            {
                EnsureFloat("_SrcBlend", 1f);
                EnsureFloat("_DstBlend", 0f);
                EnsureFloat("_AlphaSrcBlend", 1f);
                EnsureFloat("_AlphaDstBlend", 0f);
                EnsureFloat("_ZWrite", 1f);
                EnsureFloat("_RenderQueueType", isAlphaClip ? 2f : 1f);
            }
        }

        // Build effective colors preserving all originals + ensuring _BaseColor / _UnlitColor / _Color / _EmissiveColor / _EmissionColor.
        var effectiveColors = new List<KeyValuePair<string, Color>>();
        var colorLookup = new Dictionary<string, Color>(StringComparer.Ordinal);
        if (props?.m_Colors != null)
        {
            for (int i = 0; i < props.m_Colors.Length; i++)
            {
                var kv = props.m_Colors[i];
                effectiveColors.Add(kv);
                colorLookup[kv.Key] = kv.Value;
            }
        }

        void EnsureColor(string key, Color value)
        {
            if (!colorLookup.ContainsKey(key))
            {
                effectiveColors.Add(new KeyValuePair<string, Color>(key, value));
                colorLookup[key] = value;
            }
        }

        bool isLegacyParticles = !target.PreservedNative && origShaderName.Contains("Particles/", StringComparison.OrdinalIgnoreCase);
        if (TryResolvePrimaryAlbedoColor(colorLookup, preferTintColor: isLegacyParticles, out var primaryAlbedoColor))
        {
            EnsureColor("_BaseColor", primaryAlbedoColor);
            if (isHdrpUnlit)
            {
                EnsureColor("_UnlitColor", primaryAlbedoColor);
            }
            if (isUrpSprite)
            {
                EnsureColor("_Color", primaryAlbedoColor);
            }
        }

        if (isUrp && !colorLookup.ContainsKey("_EmissionColor") && colorLookup.TryGetValue("_EmissiveColor", out var hdrpEm))
        {
            EnsureColor("_EmissionColor", hdrpEm);
        }
        else if (isHdrp && !colorLookup.ContainsKey("_EmissiveColor") && colorLookup.TryGetValue("_EmissionColor", out var urpEm))
        {
            EnsureColor("_EmissiveColor", urpEm);
        }

        // Build effective keywords preserving all originals + ensuring required SRP feature keywords are enabled.
        var effectiveKeywords = new List<string>();
        var keywordSet = new HashSet<string>(StringComparer.Ordinal);
        if (mat.m_ValidKeywords != null)
        {
            for (int i = 0; i < mat.m_ValidKeywords.Length; i++)
            {
                var kw = mat.m_ValidKeywords[i];
                if (!string.IsNullOrWhiteSpace(kw) && keywordSet.Add(kw))
                {
                    effectiveKeywords.Add(kw);
                }
            }
        }

        void EnsureKeyword(string kw)
        {
            if (keywordSet.Add(kw))
            {
                effectiveKeywords.Add(kw);
            }
        }

        bool hasNonBlackEmission = HasNonBlackColor(colorLookup, isHdrp ? "_EmissiveColor" : "_EmissionColor");
        if (isUrp)
        {
            if (boundTexByProp.ContainsKey("_BumpMap")) EnsureKeyword("_NORMALMAP");
            if (boundTexByProp.ContainsKey("_MetallicGlossMap")) EnsureKeyword("_METALLICSPECGLOSSMAP");
            if (boundTexByProp.ContainsKey("_OcclusionMap")) EnsureKeyword("_OCCLUSIONMAP");
            if (boundTexByProp.ContainsKey("_EmissionMap") || hasNonBlackEmission) EnsureKeyword("_EMISSION");
            if (isAlphaClip) EnsureKeyword("_ALPHATEST_ON");
            if (isTransparent)
            {
                EnsureKeyword("_SURFACE_TYPE_TRANSPARENT");
                if (MathF.Abs(resolvedUrpBlend - 1f) < 0.25f) EnsureKeyword("_ALPHAPREMULTIPLY_ON");
                else if (MathF.Abs(resolvedUrpBlend - 3f) < 0.25f) EnsureKeyword("_ALPHAMODULATE_ON");
            }
        }
        else if (isHdrp)
        {
            if (boundTexByProp.ContainsKey("_NormalMap"))
            {
                EnsureKeyword("_NORMALMAP");
                EnsureKeyword("_NORMALMAP_TANGENT_SPACE");
            }
            if (boundTexByProp.ContainsKey("_MaskMap")) EnsureKeyword("_MASKMAP");
            if (boundTexByProp.ContainsKey("_EmissiveColorMap")) EnsureKeyword("_EMISSIVE_COLOR_MAP");
            if (isAlphaClip) EnsureKeyword("_ALPHATEST_ON");
            if (isTransparent)
            {
                EnsureKeyword("_SURFACE_TYPE_TRANSPARENT");
                if (MathF.Abs(resolvedHdrpBlend - 1f) < 0.25f) EnsureKeyword("_BLENDMODE_ADD");
                else if (MathF.Abs(resolvedHdrpBlend - 4f) < 0.25f) EnsureKeyword("_BLENDMODE_PRE_MULTIPLY");
            }
            if (isDoubleSided) EnsureKeyword("_DOUBLESIDED_ON");
        }

        // Deduplicate m_InvalidKeywords against effectiveKeywords so no keyword appears in both lists.
        string[]? effectiveInvalidKeywords = null;
        if (mat.m_InvalidKeywords is { Length: > 0 })
        {
            var filteredInvalid = new List<string>(mat.m_InvalidKeywords.Length);
            var invalidSet = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < mat.m_InvalidKeywords.Length; i++)
            {
                var kw = mat.m_InvalidKeywords[i];
                if (!string.IsNullOrWhiteSpace(kw) && !keywordSet.Contains(kw) && invalidSet.Add(kw))
                {
                    filteredInvalid.Add(kw);
                }
            }
            effectiveInvalidKeywords = filteredInvalid.Count > 0 ? filteredInvalid.ToArray() : Array.Empty<string>();
        }

        // Preserve stringTagMap + ensure RenderType reflects surface/alpha-clip state if missing (or stale Opaque on remapped transparent).
        var effectiveTags = new List<KeyValuePair<string, string>>();
        int renderTypeIndex = -1;
        if (mat.stringTagMap != null)
        {
            for (int i = 0; i < mat.stringTagMap.Length; i++)
            {
                effectiveTags.Add(mat.stringTagMap[i]);
                if (string.Equals(mat.stringTagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                {
                    renderTypeIndex = i;
                }
            }
        }
        if (isTransparent || isAlphaClip)
        {
            var desiredRenderType = isTransparent ? "Transparent" : "TransparentCutout";
            if (renderTypeIndex < 0)
            {
                effectiveTags.Add(new KeyValuePair<string, string>("RenderType", desiredRenderType));
            }
            else if (overrideRemappedBlend
                && string.Equals(effectiveTags[renderTypeIndex].Value, "Opaque", StringComparison.OrdinalIgnoreCase))
            {
                effectiveTags[renderTypeIndex] = new KeyValuePair<string, string>("RenderType", desiredRenderType);
            }
        }

        int effectiveRenderQueue = ResolveEffectiveSrpRenderQueue(
            mat.m_CustomRenderQueue,
            target,
            isHdrp,
            isTransparent,
            isAlphaClip);

        // Record tracking flags for ExportManifest.json diagnostics.
        asset.HadKeywords = effectiveKeywords.Count > 0;
        asset.HadNativeTextureSlots = isUrp
            ? (boundTexByProp.ContainsKey("_BaseMap")
                || boundTexByProp.ContainsKey("_MainTex")
                || boundTexByProp.ContainsKey("_BumpMap")
                || boundTexByProp.ContainsKey("_MetallicGlossMap")
                || boundTexByProp.ContainsKey("_EmissionMap"))
            : (boundTexByProp.ContainsKey("_BaseColorMap")
                || boundTexByProp.ContainsKey("_UnlitColorMap")
                || boundTexByProp.ContainsKey("_NormalMap")
                || boundTexByProp.ContainsKey("_MaskMap")
                || boundTexByProp.ContainsKey("_EmissiveColorMap"));

        // Stream YAML 1.1 Material document.
        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!21 &2100000");
        sw.WriteLine("Material:");
        sw.WriteLine("  serializedVersion: 8");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, matBaseName);
        sw.WriteLine();
        if (!string.IsNullOrEmpty(asset.OriginalShaderName))
        {
            sw.Write("  # OriginalShader: ");
            WriteSanitizedYamlComment(sw, asset.OriginalShaderName);
            sw.WriteLine();
        }
        if (!string.IsNullOrEmpty(target.PackageGuid))
        {
            sw.Write("  m_Shader: {fileID: 4800000, guid: ");
            sw.Write(target.PackageGuid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.Write("  m_Shader: {fileID: ");
            WriteInvariant(sw, target.BuiltInFileId);
            sw.WriteLine(", guid: 0000000000000000f000000000000000, type: 0}");
        }

        WriteYamlStringArray(sw, "  m_ValidKeywords", effectiveKeywords.ToArray());
        WriteYamlStringArray(sw, "  m_InvalidKeywords", effectiveInvalidKeywords);

        sw.Write("  m_LightmapFlags: ");
        WriteInvariant(sw, mat.m_LightmapFlags);
        sw.WriteLine();
        sw.Write("  m_EnableInstancingVariants: ");
        sw.WriteLine(mat.m_EnableInstancingVariants ? "1" : "0");
        sw.Write("  m_DoubleSidedGI: ");
        sw.WriteLine(mat.m_DoubleSidedGI ? "1" : "0");
        sw.Write("  m_CustomRenderQueue: ");
        WriteInvariant(sw, effectiveRenderQueue);
        sw.WriteLine();

        if (effectiveTags.Count == 0)
        {
            sw.WriteLine("  stringTagMap: {}");
        }
        else
        {
            sw.WriteLine("  stringTagMap:");
            for (int i = 0; i < effectiveTags.Count; i++)
            {
                sw.Write("    ");
                WriteYamlKey(sw, effectiveTags[i].Key);
                sw.Write(": ");
                WriteYamlScalarString(sw, effectiveTags[i].Value);
                sw.WriteLine();
            }
        }

        WriteYamlStringArray(sw, "  disabledShaderPasses", mat.disabledShaderPasses);

        sw.WriteLine("  m_SavedProperties:");
        sw.WriteLine("    serializedVersion: 3");

        if (effectiveTexEnvs.Count == 0)
        {
            sw.WriteLine("    m_TexEnvs: []");
        }
        else
        {
            sw.WriteLine("    m_TexEnvs:");
            for (int i = 0; i < effectiveTexEnvs.Count; i++)
            {
                var (propName, texAsset, scale, offset) = effectiveTexEnvs[i];
                sw.Write("    - ");
                WriteYamlKey(sw, propName);
                sw.WriteLine(":");
                sw.Write("        m_Texture: ");
                if (texAsset != null && texAsset.Exported)
                {
                    sw.Write("{fileID: 2800000, guid: ");
                    sw.Write(texAsset.Guid);
                    sw.WriteLine(", type: 3}");
                }
                else
                {
                    sw.WriteLine("{fileID: 0}");
                }
                sw.Write("        m_Scale: {x: ");
                WriteFloat(sw, scale.X);
                sw.Write(", y: ");
                WriteFloat(sw, scale.Y);
                sw.WriteLine("}");
                sw.Write("        m_Offset: {x: ");
                WriteFloat(sw, offset.X);
                sw.Write(", y: ");
                WriteFloat(sw, offset.Y);
                sw.WriteLine("}");
            }
        }

        var ints = props?.m_Ints;
        if (ints == null || ints.Length == 0)
        {
            sw.WriteLine("    m_Ints: []");
        }
        else
        {
            sw.WriteLine("    m_Ints:");
            for (int i = 0; i < ints.Length; i++)
            {
                sw.Write("    - ");
                WriteYamlKey(sw, ints[i].Key);
                sw.Write(": ");
                WriteInvariant(sw, ints[i].Value);
                sw.WriteLine();
            }
        }

        if (effectiveFloats.Count == 0)
        {
            sw.WriteLine("    m_Floats: []");
        }
        else
        {
            sw.WriteLine("    m_Floats:");
            for (int i = 0; i < effectiveFloats.Count; i++)
            {
                sw.Write("    - ");
                WriteYamlKey(sw, effectiveFloats[i].Key);
                sw.Write(": ");
                WriteFloat(sw, effectiveFloats[i].Value);
                sw.WriteLine();
            }
        }

        if (effectiveColors.Count == 0)
        {
            sw.WriteLine("    m_Colors: []");
        }
        else
        {
            sw.WriteLine("    m_Colors:");
            for (int i = 0; i < effectiveColors.Count; i++)
            {
                WriteMaterialColorProperty(sw, effectiveColors[i].Key, effectiveColors[i].Value);
            }
        }

        if (target.IsUrpPackageShader)
        {
            WriteUrpAssetVersionSubObject(sw);
        }
        else if (target.IsHdrpPackageShader)
        {
            WriteHdrpAssetVersionSubObject(sw);
        }
    }

    private static void WriteUrpAssetVersionSubObject(StreamWriter sw)
    {
        sw.WriteLine("--- !u!114 &8810925001771847065");
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 11");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(UrpAssetVersionScriptGuid);
        sw.WriteLine(", type: 3}");
        sw.WriteLine("  m_Name: ");
        sw.WriteLine("  m_EditorClassIdentifier: Unity.RenderPipelines.Universal.Editor::UnityEditor.Rendering.Universal.AssetVersion");
        sw.WriteLine("  version: 10");
    }

    private static void WriteHdrpAssetVersionSubObject(StreamWriter sw)
    {
        sw.WriteLine("--- !u!114 &7452381904628150317");
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 11");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(HdrpAssetVersionScriptGuid);
        sw.WriteLine(", type: 3}");
        sw.WriteLine("  m_Name: ");
        sw.WriteLine("  m_EditorClassIdentifier: ");
        sw.WriteLine("  version: 13");
        sw.WriteLine("  hdPluginSubTargetMaterialVersions:");
        sw.WriteLine("    m_Keys: []");
        sw.WriteLine("    m_Values: ");
    }

    private enum LegacyBlendKind
    {
        Alpha = 0,
        Premultiply = 1,
        Additive = 2,
        Multiply = 3
    }

    private readonly struct LegacyShaderTransparencyHint
    {
        public bool IsTransparent { get; init; }
        public bool IsAlphaClip { get; init; }
        public LegacyBlendKind? BlendMode { get; init; }
    }

    private static LegacyShaderTransparencyHint ClassifyLegacyShaderTransparency(string shaderName)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return default;
        }

        if (shaderName.Contains("Particles/", StringComparison.OrdinalIgnoreCase))
        {
            if (shaderName.Contains("Additive", StringComparison.OrdinalIgnoreCase))
            {
                return new LegacyShaderTransparencyHint { IsTransparent = true, BlendMode = LegacyBlendKind.Additive };
            }
            if (shaderName.Contains("Multiply", StringComparison.OrdinalIgnoreCase))
            {
                return new LegacyShaderTransparencyHint { IsTransparent = true, BlendMode = LegacyBlendKind.Multiply };
            }
            if (shaderName.Contains("Premultiply", StringComparison.OrdinalIgnoreCase))
            {
                return new LegacyShaderTransparencyHint { IsTransparent = true, BlendMode = LegacyBlendKind.Premultiply };
            }
            if (shaderName.Contains("Alpha Blended", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("AlphaBlended", StringComparison.OrdinalIgnoreCase))
            {
                return new LegacyShaderTransparencyHint { IsTransparent = true, BlendMode = LegacyBlendKind.Alpha };
            }
        }

        if (shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase))
        {
            return new LegacyShaderTransparencyHint { IsAlphaClip = true };
        }

        if (string.Equals(shaderName, "Unlit/Transparent", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Legacy Shaders/Transparent/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Transparent/", StringComparison.OrdinalIgnoreCase))
        {
            return new LegacyShaderTransparencyHint { IsTransparent = true, BlendMode = LegacyBlendKind.Alpha };
        }

        return default;
    }

    private static bool IsExplicitMetallicOrMaskSlot(string propName)
    {
        return string.Equals(propName, "_MaskMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MaskMap0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MaskAtlas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MixMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MetallicGlossMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MetallicMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_MetallicTex", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExplicitAlbedoAtlasSlot(string propName)
    {
        return string.Equals(propName, "_DiffuseAtlas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_AlbedoAtlas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_ColorAtlas", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExplicitNormalAtlasSlot(string propName)
    {
        return string.Equals(propName, "_NormalAtlas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_BaseNormalMap", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNonSemanticAuxiliarySlot(string propName)
    {
        if (string.IsNullOrWhiteSpace(propName)) return true;
        return propName.StartsWith("unity_", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("Dissolve", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("Noise", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("Flow", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("MotionVector", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_Control", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_Mask", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyMaskOrMixTextureAssetName(string? texName)
    {
        if (string.IsNullOrWhiteSpace(texName)) return false;
        var s = texName.Trim();
        return s.EndsWith("_Mix", StringComparison.OrdinalIgnoreCase)
            || s.Contains("_Mix_", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_Mask", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_MaskMap", StringComparison.OrdinalIgnoreCase)
            || s.Contains("_MaskMap", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_Metallic", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_MetallicSmoothness", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_ORM", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_ARM", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_MRA", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("_RMA", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SharesMaterialNamePrefix(string? texName, string? matName)
    {
        if (string.IsNullOrWhiteSpace(texName) || string.IsNullOrWhiteSpace(matName)) return false;
        int minLen = Math.Min(texName.Length, matName.Length);
        int match = 0;
        while (match < minLen && char.ToLowerInvariant(texName[match]) == char.ToLowerInvariant(matName[match]))
        {
            match++;
        }
        return match >= Math.Min(8, matName.Length);
    }

    private static bool TryResolvePrimaryAlbedoColor(
        Dictionary<string, Color> colorLookup,
        bool preferTintColor,
        out Color color)
    {
        if (colorLookup.TryGetValue("_BaseColor", out color)) return true;
        if (preferTintColor && colorLookup.TryGetValue("_TintColor", out color)) return true;
        if (colorLookup.TryGetValue("_UnlitColor", out color)) return true;
        if (colorLookup.TryGetValue("_Color", out color)) return true;
        if (colorLookup.TryGetValue("_TintColor", out color)) return true;
        if (colorLookup.TryGetValue("_MainColor", out color)) return true;
        if (colorLookup.TryGetValue("_DiffuseColor", out color)) return true;
        if (colorLookup.TryGetValue("_AlbedoColor", out color)) return true;
        color = default;
        return false;
    }

    private static float ResolveUrpBlendMode(
        Dictionary<string, float> floats,
        LegacyShaderTransparencyHint legacyHint,
        bool isRemapped)
    {
        if (isRemapped && legacyHint.BlendMode.HasValue)
        {
            return (float)legacyHint.BlendMode.Value;
        }
        if (floats.TryGetValue("_Blend", out var existingUrpBlend))
        {
            return existingUrpBlend;
        }
        if (floats.TryGetValue("_BlendMode", out var hdrpBlend))
        {
            // HDRP: 0=Alpha, 1=Additive, 4=Premultiply -> URP: 0=Alpha, 1=Premultiply, 2=Additive, 3=Multiply
            if (hdrpBlend >= 3.5f) return 1f;
            if (hdrpBlend >= 0.5f && hdrpBlend < 1.5f) return 2f;
            return 0f;
        }
        if (floats.TryGetValue("_Mode", out var stdMode))
        {
            // Built-in Standard/Particles: 2=Fade(Alpha), 3=Transparent(Premultiply), 4=Additive, 6=Multiply
            if (stdMode >= 5.5f && stdMode < 6.5f) return 3f;
            if (stdMode >= 3.5f && stdMode < 4.5f) return 2f;
            if (stdMode >= 2.5f && stdMode < 3.5f) return 1f;
            return 0f;
        }
        return legacyHint.BlendMode.HasValue ? (float)legacyHint.BlendMode.Value : 0f;
    }

    private static float ResolveHdrpBlendMode(
        Dictionary<string, float> floats,
        LegacyShaderTransparencyHint legacyHint,
        bool isRemapped)
    {
        if (isRemapped && legacyHint.BlendMode.HasValue)
        {
            return legacyHint.BlendMode.Value switch
            {
                LegacyBlendKind.Additive => 1f,
                LegacyBlendKind.Premultiply => 4f,
                _ => 0f
            };
        }
        if (floats.TryGetValue("_BlendMode", out var existingHdrpBlend))
        {
            return existingHdrpBlend;
        }
        if (floats.TryGetValue("_Blend", out var urpBlend))
        {
            // URP: 0=Alpha, 1=Premultiply, 2=Additive, 3=Multiply -> HDRP: 0=Alpha, 1=Additive, 4=Premultiply
            if (urpBlend >= 1.5f && urpBlend < 2.5f) return 1f;
            if (urpBlend >= 0.5f && urpBlend < 1.5f) return 4f;
            return 0f;
        }
        if (floats.TryGetValue("_Mode", out var stdMode))
        {
            if (stdMode >= 3.5f && stdMode < 4.5f) return 1f;
            if (stdMode >= 2.5f && stdMode < 3.5f) return 4f;
            return 0f;
        }
        return 0f;
    }

    private static (float SrcBlend, float DstBlend, float SrcBlendAlpha, float DstBlendAlpha) ResolveUrpBlendFactors(float urpBlend)
    {
        if (urpBlend >= 2.5f) return (2f, 0f, 2f, 0f);       // Multiply: DstColor / Zero
        if (urpBlend >= 1.5f) return (5f, 1f, 1f, 1f);       // Additive: SrcAlpha / One
        if (urpBlend >= 0.5f) return (1f, 10f, 1f, 10f);     // Premultiply: One / OneMinusSrcAlpha
        return (5f, 10f, 1f, 10f);                           // Alpha: SrcAlpha / OneMinusSrcAlpha
    }

    private static (float SrcBlend, float DstBlend, float AlphaSrcBlend, float AlphaDstBlend) ResolveHdrpBlendFactors(float hdrpBlend)
    {
        if (hdrpBlend >= 0.5f && hdrpBlend < 1.5f) return (1f, 1f, 1f, 1f); // Additive: One / One
        return (1f, 10f, 1f, 10f);                                          // Alpha & Premultiply: One / OneMinusSrcAlpha
    }

    private static int ResolveEffectiveSrpRenderQueue(
        int sourceQueue,
        ResolvedMaterialShaderTarget target,
        bool isHdrp,
        bool isTransparent,
        bool isAlphaClip)
    {
        bool isHdrpLitFamily = isHdrp
            && !string.Equals(target.PackageGuid, HdrpUnlitShaderGuid, StringComparison.Ordinal)
            && !string.Equals(target.PackageGuid, HdrpDecalShaderGuid, StringComparison.Ordinal);

        if (sourceQueue > 0)
        {
            if (!target.PreservedNative)
            {
                if (isTransparent && sourceQueue < 2500) return 3000;
                if (!isTransparent && isAlphaClip && sourceQueue < 2400) return isHdrp ? 2475 : 2450;
                if (isHdrpLitFamily && !isTransparent && !isAlphaClip && sourceQueue == 2000) return 2225;
            }
            return sourceQueue;
        }

        if (isTransparent) return 3000;
        if (isAlphaClip) return isHdrp ? 2475 : 2450;
        if (isHdrpLitFamily) return 2225;
        return sourceQueue;
    }

    private static void WriteSrpPipelineAssetsAndProjectSettings(ExportState state)
    {
        bool isUrp = state.EffectiveRenderPipeline == UnityProjectRenderPipelineMode.Urp;
        bool isHdrp = state.EffectiveRenderPipeline == UnityProjectRenderPipelineMode.Hdrp;
        if (!isUrp && !isHdrp)
        {
            return;
        }

        var rootDir = state.RootDirWithSep.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var assetsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(rootDir, "Assets"));
        var settingsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Settings"));
        var projectSettingsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(rootDir, "ProjectSettings"));

        WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "Settings.meta"), "Settings");

        string pipelineAssetGuid;
        if (isUrp && state.UrpAssets != null)
        {
            pipelineAssetGuid = state.UrpAssets.PipelineGuid;
        }
        else if (isUrp)
        {
            var rendererGuid = ComputeUnityAssetGuid("srp-asset", string.Empty, 0, "ExportedUrpRenderer");
            pipelineAssetGuid = ComputeUnityAssetGuid("srp-asset", string.Empty, 0, "ExportedUrpAsset");

            var rendererPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(settingsDir, "ExportedUrpRenderer.asset"));
            WriteUrpRendererDataAsset(rendererPath);
            WriteNativeAssetMetaFile(EnsureConfinedPath(state.RootDirWithSep, rendererPath + ".meta"), rendererGuid);

            var pipelinePath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(settingsDir, "ExportedUrpAsset.asset"));
            WriteUrpPipelineAsset(pipelinePath, rendererGuid, state.UnityVersion);
            WriteNativeAssetMetaFile(EnsureConfinedPath(state.RootDirWithSep, pipelinePath + ".meta"), pipelineAssetGuid);
        }
        else
        {
            pipelineAssetGuid = ComputeUnityAssetGuid("srp-asset", string.Empty, 0, "ExportedHdrpAsset");
            var pipelinePath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(settingsDir, "ExportedHdrpAsset.asset"));
            WriteHdrpPipelineAsset(pipelinePath);
            WriteNativeAssetMetaFile(EnsureConfinedPath(state.RootDirWithSep, pipelinePath + ".meta"), pipelineAssetGuid);
        }

        WriteSrpGraphicsSettingsAsset(
            EnsureConfinedPath(state.RootDirWithSep, Path.Combine(projectSettingsDir, "GraphicsSettings.asset")),
            pipelineAssetGuid);
        WriteSrpQualitySettingsAsset(
            EnsureConfinedPath(state.RootDirWithSep, Path.Combine(projectSettingsDir, "QualitySettings.asset")),
            pipelineAssetGuid);
    }

    private static int ResolveUrpPipelineAssetVersion(string? unityVersion)
    {
        if (!string.IsNullOrWhiteSpace(unityVersion))
        {
            var parts = unityVersion.Split('.');
            if (parts.Length >= 2
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
            {
                if (major >= 6000) return minor >= 3 ? 13 : 12;
            }
        }
        return 11;
    }

    private static void WriteNativeAssetMetaFile(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("NativeFormatImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  mainObjectFileID: 11400000");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void WriteUrpRendererDataAsset(string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!114 &11400000");
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(UrpRendererDataScriptGuid);
        sw.WriteLine(", type: 3}");
        sw.WriteLine("  m_Name: ExportedUrpRenderer");
        sw.WriteLine("  m_EditorClassIdentifier: ");
        sw.WriteLine("  m_RendererFeatures: []");
        sw.WriteLine("  m_RendererFeatureMap: ");
        sw.WriteLine("  m_UseNativeRenderPass: 0");
        sw.Write("  postProcessData: {fileID: 11400000, guid: ");
        sw.Write(UrpDefaultPostProcessDataGuid);
        sw.WriteLine(", type: 2}");
        sw.WriteLine("  m_AssetVersion: 2");
        sw.WriteLine("  m_OpaqueLayerMask:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    m_Bits: 4294967295");
        sw.WriteLine("  m_TransparentLayerMask:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    m_Bits: 4294967295");
        sw.WriteLine("  m_DefaultStencilState:");
        sw.WriteLine("    overrideStencilState: 0");
        sw.WriteLine("    stencilReference: 0");
        sw.WriteLine("    stencilCompareFunction: 8");
        sw.WriteLine("    passOperation: 2");
        sw.WriteLine("    failOperation: 0");
        sw.WriteLine("    zFailOperation: 0");
        sw.WriteLine("  m_ShadowTransparentReceive: 1");
        sw.WriteLine("  m_RenderingMode: 0");
        sw.WriteLine("  m_DepthPrimingMode: 0");
        sw.WriteLine("  m_CopyDepthMode: 0");
        sw.WriteLine("  m_AccurateGbufferNormals: 0");
    }

    private static void WriteUrpPipelineAsset(string path, string rendererGuid, string? unityVersion)
    {
        int assetVer = ResolveUrpPipelineAssetVersion(unityVersion);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!114 &11400000");
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(UrpPipelineAssetScriptGuid);
        sw.WriteLine(", type: 3}");
        sw.WriteLine("  m_Name: ExportedUrpAsset");
        sw.WriteLine("  m_EditorClassIdentifier: ");
        sw.Write("  k_AssetVersion: ");
        WriteInvariant(sw, assetVer);
        sw.WriteLine();
        sw.Write("  k_AssetPreviousVersion: ");
        WriteInvariant(sw, assetVer);
        sw.WriteLine();
        sw.WriteLine("  m_RendererType: 1");
        sw.WriteLine("  m_RendererData: {fileID: 0}");
        sw.WriteLine("  m_RendererDataList:");
        sw.Write("  - {fileID: 11400000, guid: ");
        sw.Write(rendererGuid);
        sw.WriteLine(", type: 2}");
        sw.WriteLine("  m_DefaultRendererIndex: 0");
        sw.WriteLine("  m_RequireDepthTexture: 1");
        sw.WriteLine("  m_RequireOpaqueTexture: 1");
        sw.WriteLine("  m_OpaqueDownsampling: 1");
        sw.WriteLine("  m_SupportsTerrainHoles: 1");
        sw.WriteLine("  m_SupportsHDR: 1");
        sw.WriteLine("  m_HDRColorBufferPrecision: 0");
        sw.WriteLine("  m_MSAA: 1");
        sw.WriteLine("  m_RenderScale: 1");
        sw.WriteLine("  m_MainLightRenderingMode: 1");
        sw.WriteLine("  m_MainLightShadowsSupported: 1");
        sw.WriteLine("  m_MainLightShadowmapResolution: 2048");
        sw.WriteLine("  m_AdditionalLightsRenderingMode: 1");
        sw.WriteLine("  m_AdditionalLightsPerObjectLimit: 4");
        sw.WriteLine("  m_AdditionalLightShadowsSupported: 1");
        sw.WriteLine("  m_AdditionalLightsShadowmapResolution: 2048");
        sw.WriteLine("  m_ShadowDistance: 50");
        sw.WriteLine("  m_ShadowCascadeCount: 4");
        sw.WriteLine("  m_Cascade2Split: 0.25");
        sw.WriteLine("  m_Cascade3Split: {x: 0.1, y: 0.3}");
        sw.WriteLine("  m_Cascade4Split: {x: 0.067, y: 0.2, z: 0.467}");
        sw.WriteLine("  m_CascadeBorder: 0.2");
        sw.WriteLine("  m_ShadowDepthBias: 1");
        sw.WriteLine("  m_ShadowNormalBias: 1");
        sw.WriteLine("  m_AnyShadowsSupported: 1");
        sw.WriteLine("  m_SoftShadowsSupported: 1");
        sw.WriteLine("  m_UseSRPBatcher: 1");
        sw.WriteLine("  m_SupportsDynamicBatching: 0");
        sw.WriteLine("  m_MixedLightingSupported: 1");
        sw.WriteLine("  m_SupportsLightCookies: 1");
        sw.WriteLine("  m_ColorGradingMode: 0");
        sw.WriteLine("  m_ColorGradingLutSize: 32");
    }

    private static void WriteHdrpPipelineAsset(string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!114 &11400000");
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(HdrpPipelineAssetScriptGuid);
        sw.WriteLine(", type: 3}");
        sw.WriteLine("  m_Name: ExportedHdrpAsset");
        sw.WriteLine("  m_EditorClassIdentifier: ");
    }

    private static void WriteSrpGraphicsSettingsAsset(string path, string pipelineAssetGuid)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!30 &1");
        sw.WriteLine("GraphicsSettings:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  serializedVersion: 15");
        sw.WriteLine("  m_Deferred:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 69, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_DeferredReflections:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 74, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_ScreenSpaceShadows:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 64, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_DepthNormals:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 62, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_MotionVectors:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 75, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_LightHalo:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 105, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_LensFlare:");
        sw.WriteLine("    m_Mode: 1");
        sw.WriteLine("    m_Shader: {fileID: 102, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_VideoShadersIncludeMode: 2");
        sw.WriteLine("  m_AlwaysIncludedShaders:");
        sw.WriteLine("  - {fileID: 7, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  - {fileID: 15104, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  - {fileID: 15105, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  - {fileID: 15106, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  - {fileID: 10753, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  - {fileID: 10770, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  - {fileID: 10783, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_PreloadedShaders: []");
        sw.WriteLine("  m_PreloadShadersBatchTimeLimit: -1");
        sw.WriteLine("  m_SpritesDefaultMaterial: {fileID: 10754, guid: 0000000000000000f000000000000000, type: 0}");
        sw.Write("  m_CustomRenderPipeline: {fileID: 11400000, guid: ");
        sw.Write(pipelineAssetGuid);
        sw.WriteLine(", type: 2}");
        sw.WriteLine("  m_TransparencySortMode: 0");
        sw.WriteLine("  m_TransparencySortAxis: {x: 0, y: 0, z: 1}");
        sw.WriteLine("  m_DefaultRenderingPath: 1");
        sw.WriteLine("  m_DefaultMobileRenderingPath: 1");
        sw.WriteLine("  m_TierSettings: []");
        sw.WriteLine("  m_LightmapStripping: 0");
        sw.WriteLine("  m_FogStripping: 0");
        sw.WriteLine("  m_InstancingStripping: 0");
        sw.WriteLine("  m_BrgStripping: 0");
        sw.WriteLine("  m_LightmapKeepPlain: 1");
        sw.WriteLine("  m_LightmapKeepDirCombined: 1");
        sw.WriteLine("  m_LightmapKeepDynamicPlain: 1");
        sw.WriteLine("  m_LightmapKeepDynamicDirCombined: 1");
        sw.WriteLine("  m_LightmapKeepShadowMask: 1");
        sw.WriteLine("  m_LightmapKeepSubtractive: 1");
        sw.WriteLine("  m_FogKeepLinear: 1");
        sw.WriteLine("  m_FogKeepExp: 1");
        sw.WriteLine("  m_FogKeepExp2: 1");
        sw.WriteLine("  m_AlbedoSwatchInfos: []");
        sw.WriteLine("  m_LightsUseLinearIntensity: 1");
        sw.WriteLine("  m_LightsUseColorTemperature: 1");
        sw.WriteLine("  m_DefaultRenderingLayerMask: 1");
        sw.WriteLine("  m_LogWhenShaderIsCompiled: 0");
        sw.WriteLine("  m_LightProbeOutsideHullStrategy: 0");
        sw.WriteLine("  m_CameraRelativeLightCulling: 0");
        sw.WriteLine("  m_CameraRelativeShadowCulling: 0");
    }

    private static void WriteSrpQualitySettingsAsset(string path, string pipelineAssetGuid)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!47 &1");
        sw.WriteLine("QualitySettings:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  serializedVersion: 5");
        sw.WriteLine("  m_CurrentQuality: 0");
        sw.WriteLine("  m_QualitySettings:");
        sw.WriteLine("  - serializedVersion: 2");
        sw.WriteLine("    name: Default");
        sw.WriteLine("    pixelLightCount: 4");
        sw.WriteLine("    shadows: 2");
        sw.WriteLine("    shadowResolution: 2");
        sw.WriteLine("    shadowProjection: 1");
        sw.WriteLine("    shadowCascades: 4");
        sw.WriteLine("    shadowDistance: 50");
        sw.WriteLine("    shadowNearPlaneOffset: 3");
        sw.WriteLine("    shadowCascade2Split: 0.33333334");
        sw.WriteLine("    shadowCascade4Split: {x: 0.06666667, y: 0.2, z: 0.46666667}");
        sw.WriteLine("    shadowmaskMode: 1");
        sw.WriteLine("    skinWeights: 4");
        sw.WriteLine("    textureQuality: 0");
        sw.WriteLine("    anisotropicTextures: 2");
        sw.WriteLine("    antiAliasing: 0");
        sw.WriteLine("    softParticles: 0");
        sw.WriteLine("    softVegetation: 1");
        sw.WriteLine("    realtimeReflectionProbes: 1");
        sw.WriteLine("    billboardsFaceCameraPosition: 1");
        sw.WriteLine("    vSyncCount: 1");
        sw.WriteLine("    lodBias: 2");
        sw.WriteLine("    maximumLODLevel: 0");
        sw.WriteLine("    streamingMipmapsActive: 0");
        sw.WriteLine("    streamingMipmapsAddAllCameras: 1");
        sw.WriteLine("    streamingMipmapsMemoryBudget: 512");
        sw.WriteLine("    streamingMipmapsRenderersPerFrame: 512");
        sw.WriteLine("    streamingMipmapsMaxLevelReduction: 2");
        sw.WriteLine("    streamingMipmapsMaxFileIORequests: 1024");
        sw.WriteLine("    particleRaycastBudget: 4096");
        sw.WriteLine("    asyncUploadTimeSlice: 2");
        sw.WriteLine("    asyncUploadBufferSize: 16");
        sw.WriteLine("    asyncUploadPersistentBuffer: 1");
        sw.WriteLine("    resolutionScalingFixedDPIFactor: 1");
        sw.Write("    customRenderPipeline: {fileID: 11400000, guid: ");
        sw.Write(pipelineAssetGuid);
        sw.WriteLine(", type: 2}");
        sw.WriteLine("    excludedTargetPlatforms: []");
    }

    private static bool HasFloatProperty(UnityPropertySheet props, string key)
    {
        if (props.m_Floats == null) return false;
        for (int i = 0; i < props.m_Floats.Length; i++)
        {
            if (string.Equals(props.m_Floats[i].Key, key, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasTexProperty(UnityPropertySheet props, string key)
    {
        if (props.m_TexEnvs == null) return false;
        for (int i = 0; i < props.m_TexEnvs.Length; i++)
        {
            if (string.Equals(props.m_TexEnvs[i].Key, key, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool DetermineTransparentSurface(
        Material mat,
        Dictionary<string, float> floats,
        LegacyShaderTransparencyHint legacyHint)
    {
        if (legacyHint.IsTransparent) return true;
        if (floats.TryGetValue("_Surface", out var urpSurf)) return urpSurf >= 0.5f;
        if (floats.TryGetValue("_SurfaceType", out var hdrpSurf)) return hdrpSurf >= 0.5f;
        if (floats.TryGetValue("_Mode", out var stdMode)) return stdMode >= 1.5f;

        if (mat.stringTagMap != null)
        {
            for (int i = 0; i < mat.stringTagMap.Length; i++)
            {
                if (string.Equals(mat.stringTagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(mat.stringTagMap[i].Value, "Transparent", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    if (string.Equals(mat.stringTagMap[i].Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
        }
        if (mat.m_ValidKeywords != null)
        {
            for (int i = 0; i < mat.m_ValidKeywords.Length; i++)
            {
                var kw = mat.m_ValidKeywords[i];
                if (string.Equals(kw, "_SURFACE_TYPE_TRANSPARENT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kw, "_ALPHABLEND_ON", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kw, "_ALPHAPREMULTIPLY_ON", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool DetermineAlphaClip(
        Material mat,
        Dictionary<string, float> floats,
        LegacyShaderTransparencyHint legacyHint)
    {
        if (legacyHint.IsAlphaClip) return true;
        if (floats.TryGetValue("_AlphaClip", out var urpClip)) return urpClip >= 0.5f;
        if (floats.TryGetValue("_AlphaCutoffEnable", out var hdrpClip)) return hdrpClip >= 0.5f;
        if (floats.TryGetValue("_Mode", out var stdMode) && stdMode >= 0.5f && stdMode < 1.5f) return true;
        if (mat.m_ValidKeywords != null)
        {
            for (int i = 0; i < mat.m_ValidKeywords.Length; i++)
            {
                if (string.Equals(mat.m_ValidKeywords[i], "_ALPHATEST_ON", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        if (mat.stringTagMap != null)
        {
            for (int i = 0; i < mat.stringTagMap.Length; i++)
            {
                if (string.Equals(mat.stringTagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(mat.stringTagMap[i].Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static float ResolveAlphaCutoff(Dictionary<string, float> floats)
    {
        if (floats.TryGetValue("_AlphaCutoff", out var hdrpCut) && float.IsFinite(hdrpCut)) return Math.Clamp(hdrpCut, 0f, 1f);
        if (floats.TryGetValue("_Cutoff", out var cut) && float.IsFinite(cut)) return Math.Clamp(cut, 0f, 1f);
        return 0.5f;
    }

    private static bool DetermineDoubleSided(Dictionary<string, float> floats)
    {
        if (floats.TryGetValue("_DoubleSidedEnable", out var ds) && ds >= 0.5f) return true;
        if (floats.TryGetValue("_Cull", out var cull) && cull <= 0.5f) return true;
        if (floats.TryGetValue("_CullMode", out var cullMode) && cullMode <= 0.5f) return true;
        return false;
    }

    private static bool HasNonBlackColor(Dictionary<string, Color> colors, string key)
    {
        return colors.TryGetValue(key, out var c) && (c.R > 1e-4f || c.G > 1e-4f || c.B > 1e-4f);
    }

    private static UnityProjectMaterialPipelineSummary BuildMaterialPipelineSummary(ExportState state)
    {
        int total = 0, builtIn = 0, urp = 0, hdrp = 0, custom = 0;
        int preservedNative = 0, remapped = 0, fallbackToStandard = 0;
        int withKeywords = 0, withNativeTex = 0;

        for (int i = 0; i < state.MaterialsToExport.Count; i++)
        {
            var m = state.MaterialsToExport[i];
            if (!m.Exported) continue;
            total++;

            var orig = m.OriginalShaderName;
            if (ShaderConversionClassifier.IsHdrpShader(orig) || m.SourcePipeline == UnityProjectRenderPipelineMode.Hdrp) hdrp++;
            else if (ShaderConversionClassifier.IsUrpShader(orig) || m.SourcePipeline == UnityProjectRenderPipelineMode.Urp) urp++;
            else if (ShaderConversionClassifier.IsStandardBuiltInPbrShader(orig)
                     || ShaderConversionClassifier.IsStandardSpecularShader(orig)
                     || ShaderConversionClassifier.IsBuiltInUnlitShader(orig)
                     || BuiltInUnityShaderFileIds.ContainsKey(orig ?? string.Empty)) builtIn++;
            else custom++;

            if (m.PreservedNativeShader) preservedNative++;
            else remapped++;

            if (m.FallbackToStandard) fallbackToStandard++;
            if (m.HadKeywords) withKeywords++;
            if (m.HadNativeTextureSlots) withNativeTex++;
        }

        return new UnityProjectMaterialPipelineSummary
        {
            TotalMaterials = total,
            BuiltInMaterials = builtIn,
            UrpMaterials = urp,
            HdrpMaterials = hdrp,
            CustomShaderMaterials = custom,
            NativeShaderPreservedCount = preservedNative,
            RemappedShaderCount = remapped,
            FallbackToStandardCount = fallbackToStandard,
            MaterialsWithKeywords = withKeywords,
            MaterialsWithNativeTextureSlots = withNativeTex
        };
    }
}
