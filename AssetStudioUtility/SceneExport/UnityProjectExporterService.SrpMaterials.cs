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
            if (major >= 6000)
            {
                return minor >= 3 ? "17.3.0" : "17.0.4";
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
            || string.Equals(propName, "_MetallicGlossMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_SpecGlossMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_OcclusionMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_ParallaxMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_HeightMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_DetailMask", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_CoatMaskMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_SmoothnessMap", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "_RoughnessMap", StringComparison.OrdinalIgnoreCase)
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

        var detected = hdrpSignals > 0 && hdrpSignals >= urpSignals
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
        }
        else if (effective == UnityProjectRenderPipelineMode.Hdrp)
        {
            state.RequiresHdrpPackage = true;
        }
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

            if (origName.Contains("Terrain", StringComparison.OrdinalIgnoreCase))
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

        if (origName.Contains("Terrain", StringComparison.OrdinalIgnoreCase))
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

        // Build effective texture slots preserving all originals + ensuring native target SRP slots are bound.
        var effectiveTexEnvs = new List<(string PropName, ExportedTextureAsset? Texture, Vector2 Scale, Vector2 Offset)>(asset.ResolvedTexEnvs.Count + 6);
        var boundTexByProp = new Dictionary<string, (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)>(StringComparer.Ordinal);
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset, int Priority)? bestAlbedo = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestNormal = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestMetallic = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestOcclusion = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestEmission = null;

        for (int i = 0; i < asset.ResolvedTexEnvs.Count; i++)
        {
            var entry = asset.ResolvedTexEnvs[i];
            effectiveTexEnvs.Add(entry);
            if (entry.Texture != null && entry.Texture.Exported)
            {
                boundTexByProp[entry.PropName] = (entry.Texture, entry.Scale, entry.Offset);
                int dest = ModelConverter.GetTextureDestination(entry.PropName);
                if (dest == 0 && !entry.Texture.IsNormalMap)
                {
                    int prio = ModelConverter.GetDiffuseSlotPriority(entry.PropName);
                    if (!bestAlbedo.HasValue || prio < bestAlbedo.Value.Priority)
                    {
                        bestAlbedo = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (dest == 1 && !bestNormal.HasValue)
                {
                    bestNormal = (entry.Texture, entry.Scale, entry.Offset);
                }
                else if (dest == 3 && !bestMetallic.HasValue)
                {
                    bestMetallic = (entry.Texture, entry.Scale, entry.Offset);
                }
                else if (dest == 5 && !bestOcclusion.HasValue)
                {
                    bestOcclusion = (entry.Texture, entry.Scale, entry.Offset);
                }
                else if (dest == 4 && !bestEmission.HasValue)
                {
                    bestEmission = (entry.Texture, entry.Scale, entry.Offset);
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

        if (isUrp)
        {
            var albedo = bestAlbedo.HasValue ? (bestAlbedo.Value.Texture, bestAlbedo.Value.Scale, bestAlbedo.Value.Offset) : ((ExportedTextureAsset, Vector2, Vector2)?)null;
            EnsureTextureSlot("_BaseMap", albedo, insertAtStart: true);
            EnsureTextureSlot("_BumpMap", bestNormal);
            EnsureTextureSlot("_MetallicGlossMap", bestMetallic);
            EnsureTextureSlot("_OcclusionMap", bestOcclusion);
            EnsureTextureSlot("_EmissionMap", bestEmission);
        }
        else if (isHdrp)
        {
            var albedo = bestAlbedo.HasValue ? (bestAlbedo.Value.Texture, bestAlbedo.Value.Scale, bestAlbedo.Value.Offset) : ((ExportedTextureAsset, Vector2, Vector2)?)null;
            EnsureTextureSlot("_BaseColorMap", albedo, insertAtStart: true);
            EnsureTextureSlot("_NormalMap", bestNormal);
            EnsureTextureSlot("_MaskMap", bestMetallic);
            EnsureTextureSlot("_EmissiveColorMap", bestEmission);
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

        bool isTransparent = DetermineTransparentSurface(mat, floatLookup);
        bool isAlphaClip = DetermineAlphaClip(mat, floatLookup);
        float alphaCutoff = ResolveAlphaCutoff(floatLookup);
        bool isDoubleSided = DetermineDoubleSided(floatLookup);

        if (isUrp)
        {
            EnsureFloat("_Surface", isTransparent ? 1f : 0f);
            if (!floatLookup.ContainsKey("_Blend"))
            {
                float urpBlend = floatLookup.TryGetValue("_BlendMode", out var hdrpBlend)
                    ? (hdrpBlend >= 3.5f ? 2f : hdrpBlend >= 0.5f ? 1f : 0f)
                    : 0f;
                EnsureFloat("_Blend", urpBlend);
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
                EnsureFloat("_SrcBlend", 5f);
                EnsureFloat("_DstBlend", 10f);
                EnsureFloat("_ZWrite", 0f);
            }
        }
        else if (isHdrp)
        {
            EnsureFloat("_SurfaceType", isTransparent ? 1f : 0f);
            if (!floatLookup.ContainsKey("_BlendMode"))
            {
                float hdrpBlend = floatLookup.TryGetValue("_Blend", out var urpBlend)
                    ? (urpBlend >= 1.5f ? 4f : urpBlend >= 0.5f ? 1f : 0f)
                    : 0f;
                EnsureFloat("_BlendMode", hdrpBlend);
            }
            EnsureFloat("_AlphaCutoffEnable", isAlphaClip ? 1f : 0f);
            EnsureFloat("_AlphaCutoff", alphaCutoff);
            EnsureFloat("_DoubleSidedEnable", isDoubleSided ? 1f : 0f);
            EnsureFloat("_CullMode", isDoubleSided ? 0f : 2f);
            if (!floatLookup.ContainsKey("_Smoothness") && floatLookup.TryGetValue("_Glossiness", out var gloss))
            {
                EnsureFloat("_Smoothness", gloss);
            }
            if (!floatLookup.ContainsKey("_NormalScale") && floatLookup.TryGetValue("_BumpScale", out var bScale))
            {
                EnsureFloat("_NormalScale", bScale);
            }
        }

        // Build effective colors preserving all originals + ensuring _BaseColor / _EmissiveColor / _EmissionColor.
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

        if (!colorLookup.ContainsKey("_BaseColor") && colorLookup.TryGetValue("_Color", out var mainColor))
        {
            EnsureColor("_BaseColor", mainColor);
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
            if (isTransparent) EnsureKeyword("_SURFACE_TYPE_TRANSPARENT");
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
            if (isTransparent) EnsureKeyword("_SURFACE_TYPE_TRANSPARENT");
            if (isDoubleSided) EnsureKeyword("_DOUBLESIDED_ON");
        }

        // Preserve stringTagMap + ensure RenderType reflects surface/alpha-clip state if missing.
        var effectiveTags = new List<KeyValuePair<string, string>>();
        bool hasRenderTypeTag = false;
        if (mat.stringTagMap != null)
        {
            for (int i = 0; i < mat.stringTagMap.Length; i++)
            {
                effectiveTags.Add(mat.stringTagMap[i]);
                if (string.Equals(mat.stringTagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                {
                    hasRenderTypeTag = true;
                }
            }
        }
        if (!hasRenderTypeTag && (isTransparent || isAlphaClip))
        {
            effectiveTags.Add(new KeyValuePair<string, string>("RenderType", isTransparent ? "Transparent" : "TransparentCutout"));
        }

        // Record tracking flags for ExportManifest.json diagnostics.
        asset.HadKeywords = effectiveKeywords.Count > 0;
        asset.HadNativeTextureSlots = isUrp
            ? (boundTexByProp.ContainsKey("_BaseMap") || boundTexByProp.ContainsKey("_BumpMap") || boundTexByProp.ContainsKey("_MetallicGlossMap") || boundTexByProp.ContainsKey("_EmissionMap"))
            : (boundTexByProp.ContainsKey("_BaseColorMap") || boundTexByProp.ContainsKey("_NormalMap") || boundTexByProp.ContainsKey("_MaskMap") || boundTexByProp.ContainsKey("_EmissiveColorMap"));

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
        WriteYamlScalarString(sw, string.IsNullOrEmpty(mat.m_Name) ? asset.SafeName : mat.m_Name);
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
        WriteYamlStringArray(sw, "  m_InvalidKeywords", mat.m_InvalidKeywords);

        sw.Write("  m_LightmapFlags: ");
        WriteInvariant(sw, mat.m_LightmapFlags);
        sw.WriteLine();
        sw.Write("  m_EnableInstancingVariants: ");
        sw.WriteLine(mat.m_EnableInstancingVariants ? "1" : "0");
        sw.Write("  m_DoubleSidedGI: ");
        sw.WriteLine(mat.m_DoubleSidedGI ? "1" : "0");
        sw.Write("  m_CustomRenderQueue: ");
        WriteInvariant(sw, mat.m_CustomRenderQueue);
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

    private static bool DetermineTransparentSurface(Material mat, Dictionary<string, float> floats)
    {
        if (floats.TryGetValue("_Surface", out var urpSurf) && urpSurf >= 0.5f) return true;
        if (floats.TryGetValue("_SurfaceType", out var hdrpSurf) && hdrpSurf >= 0.5f) return true;
        if (floats.TryGetValue("_Mode", out var stdMode) && stdMode >= 1.5f) return true;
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
        if (mat.stringTagMap != null)
        {
            for (int i = 0; i < mat.stringTagMap.Length; i++)
            {
                if (string.Equals(mat.stringTagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(mat.stringTagMap[i].Value, "Transparent", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool DetermineAlphaClip(Material mat, Dictionary<string, float> floats)
    {
        if (floats.TryGetValue("_AlphaClip", out var urpClip) && urpClip >= 0.5f) return true;
        if (floats.TryGetValue("_AlphaCutoffEnable", out var hdrpClip) && hdrpClip >= 0.5f) return true;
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
