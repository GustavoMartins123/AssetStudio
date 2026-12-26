using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SysVec2 = System.Numerics.Vector2;
using SysVec3 = System.Numerics.Vector3;
using SysVec4 = System.Numerics.Vector4;

namespace AssetStudio
{
    public enum ShaderPreviewSubFamily
    {
        Unknown = 0,
        BuiltInStandard,
        BuiltInStandardRoughness,
        BuiltInStandardSpecular,
        BuiltInAutodeskInteractive,
        BuiltInUnlit,
        BuiltInSpriteOrUi,
        BuiltInLegacyOrMobile,
        BuiltInParticles,
        UrpLit,
        UrpSimpleLit,
        UrpComplexLit,
        UrpUnlit,
        UrpBakedLit,
        UrpParticlesLit,
        UrpParticlesSimpleLit,
        UrpParticlesUnlit,
        UrpTerrainLit,
        UrpDecal,
        UrpSprite2D,
        UrpAutodeskInteractive,
        UrpOther,
        HdrpLit,
        HdrpLitTessellation,
        HdrpUnlit,
        HdrpLayeredLit,
        HdrpDecal,
        HdrpHair,
        HdrpFabric,
        HdrpEye,
        HdrpStackLit,
        HdrpTerrainLit,
        HdrpAxF,
        HdrpOther,
        ShaderGraph,
        CustomPbr,
        CustomToon,
        CustomWaterOrGlass,
        CustomFoliage,
        CustomUnlit,
        UtilityHiddenOrPostProcess
    }

    public enum MaterialPbrWorkflow
    {
        MetallicRoughness = 0,
        HdrpMaskMap = 1,
        SpecularGlossiness = 2,
        Unlit = 3,
        ToonApproximation = 4,
        UnsupportedUtility = 5
    }

    public enum MaterialPbrAlphaMode
    {
        Opaque = 0,
        Mask = 1,
        Blend = 2
    }

    public enum MaskMapPackingKind
    {
        None = 0,
        UnityMetallicAlphaSmoothness = 1,
        HdrpMaskMapRgba = 2,
        SpecularAlphaSmoothness = 3,
        SeparateRoughness = 4,
        SeparateMetallic = 5
    }

    public sealed class MaterialPbrTextureSlot
    {
        public string PropertyName { get; init; } = string.Empty;
        public SysVec2 Scale { get; init; } = SysVec2.One;
        public SysVec2 Offset { get; init; } = SysVec2.Zero;
        public MaskMapPackingKind Packing { get; init; } = MaskMapPackingKind.None;
        public bool IsInvertedSmoothness { get; init; }
        public bool HasAssignedTexture { get; init; }
        public string? TextureName { get; init; }
    }

    public sealed class MaterialPbrSurface
    {
        public ReconstructedMaterial? Reconstructed { get; init; }
        public HdrpLitMaterial? HdrpLit { get; init; }
        public string MaterialName { get; init; } = string.Empty;
        public string ShaderName { get; init; } = string.Empty;
        public string ShaderFamily { get; init; } = string.Empty;
        public ShaderPreviewSubFamily SubFamily { get; init; } = ShaderPreviewSubFamily.Unknown;
        public string SubFamilyLabel { get; init; } = string.Empty;
        public MaterialPbrWorkflow Workflow { get; init; } = MaterialPbrWorkflow.MetallicRoughness;
        public MaterialPbrAlphaMode AlphaMode { get; init; } = MaterialPbrAlphaMode.Opaque;
        public bool IsUnlit { get; init; }
        public bool IsDoubleSided { get; init; }
        public bool IsFromShaderDefaults { get; init; }
        public bool CanRenderVisualPreview { get; init; }
        public string? VisualPreviewUnavailableReason { get; init; }

        public SysVec4 BaseColor { get; init; } = new(0.8f, 0.8f, 0.8f, 1f);
        public SysVec2 BaseColorScale { get; init; } = SysVec2.One;
        public SysVec2 BaseColorOffset { get; init; } = SysVec2.Zero;
        public float Metallic { get; init; }
        public float Roughness { get; init; } = 0.5f;
        public float Smoothness { get; init; } = 0.5f;
        public float MetallicRemapMin { get; init; }
        public float MetallicRemapMax { get; init; } = 1f;
        public float SmoothnessRemapMin { get; init; }
        public float SmoothnessRemapMax { get; init; } = 1f;
        public float AoRemapMin { get; init; }
        public float AoRemapMax { get; init; } = 1f;
        public float NormalScale { get; init; } = 1f;
        public float OcclusionStrength { get; init; } = 1f;
        public SysVec3 EmissionColor { get; init; } = SysVec3.Zero;
        public float EmissiveExposureWeight { get; init; } = 1f;
        public float AlphaCutoff { get; init; } = 0.5f;
        public float ClearCoat { get; init; }
        public float ClearCoatRoughness { get; init; } = 0.15f;
        public SysVec3 SpecularColor { get; init; } = new(0.2f, 0.2f, 0.2f);
        public float Transmission { get; init; }
        public float Ior { get; init; } = 1.5f;
        public MaskMapPackingKind MaskPacking { get; init; } = MaskMapPackingKind.None;

        public MaterialPbrTextureSlot? BaseColorSlot { get; init; }
        public MaterialPbrTextureSlot? NormalSlot { get; init; }
        public MaterialPbrTextureSlot? MetallicRoughnessOrMaskSlot { get; init; }
        public MaterialPbrTextureSlot? OcclusionSlot { get; init; }
        public MaterialPbrTextureSlot? EmissionSlot { get; init; }
        public MaterialPbrTextureSlot? SpecularSlot { get; init; }

        public bool HasAnyResolvedTextureSlot =>
            BaseColorSlot?.HasAssignedTexture == true
            || NormalSlot?.HasAssignedTexture == true
            || MetallicRoughnessOrMaskSlot?.HasAssignedTexture == true
            || OcclusionSlot?.HasAssignedTexture == true
            || EmissionSlot?.HasAssignedTexture == true
            || SpecularSlot?.HasAssignedTexture == true;

        public IReadOnlyList<string> PreservedVisualChannels { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> ApproximatedFeatures { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> UnsupportedFeatures { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> UnmappedTextureSlots { get; init; } = Array.Empty<string>();
        public ShaderCompositeClassification Composite { get; init; } = ShaderCompositeClassification.None;

        public string BuildSummaryBlock()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"PBR Surface: {SubFamilyLabel} ({Workflow}, Alpha={AlphaMode})");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  BaseColor: ({BaseColor.X:0.###}, {BaseColor.Y:0.###}, {BaseColor.Z:0.###}, {BaseColor.W:0.###}) | Metallic: {Metallic:0.###} | Smoothness: {Smoothness:0.###} (Roughness: {Roughness:0.###})"));
            if (ClearCoat > 0.001f)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  ClearCoat: {ClearCoat:0.###} (Roughness: {ClearCoatRoughness:0.###})"));
            }
            if (EmissionColor.LengthSquared() > 1e-6f)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  Emission: ({EmissionColor.X:0.###}, {EmissionColor.Y:0.###}, {EmissionColor.Z:0.###})"));
            }
            if (PreservedVisualChannels.Count > 0)
            {
                sb.AppendLine($"  Preserved channels: {string.Join(", ", PreservedVisualChannels)}");
            }
            if (ApproximatedFeatures.Count > 0)
            {
                sb.AppendLine($"  Approximations: {string.Join(" | ", ApproximatedFeatures)}");
            }
            if (UnsupportedFeatures.Count > 0)
            {
                sb.AppendLine($"  Not simulated: {string.Join("; ", UnsupportedFeatures)}");
            }
            if (UnmappedTextureSlots.Count > 0)
            {
                sb.AppendLine($"  Unmapped texture slots: {string.Join(", ", UnmappedTextureSlots)}");
            }
            return sb.ToString().TrimEnd();
        }
    }

    public static partial class MaterialPbrApproximationResolver
    {
        private static readonly string[] BaseColorPropertyOrderWaterPriority =
        {
            "_ShallowColor",
            "_DeepColor",
            "_WaterColor",
            "_TintColor",
            "_SurfaceColor"
        };

        private static readonly string[] BaseColorPropertyOrderDefault =
        {
            "_BaseColor",
            "_Color",
            "_BaseColor0",
            "_UnlitColor",
            "_TintColor",
            "_MainColor",
            "_AlbedoColor",
            "_Albedo",
            "_DiffuseColor",
            "_Tint",
            "_SurfaceColor",
            "_WaterColor",
            "_ShallowColor",
            "_DeepColor"
        };

        private static readonly string[] BaseColorPropertyOrderHdrpUnlit =
        {
            "_UnlitColor",
            "_BaseColor",
            "_Color",
            "_TintColor",
            "_MainColor"
        };

        private const uint MainTexturePropertyFlag = 0x200u;
        private const uint MainColorPropertyFlag = 0x400u;

        public static IReadOnlyList<string> DefaultBaseTextureSlots => BaseColorTexSlotsDefault;

        private static readonly string[] BaseColorTexSlotsDefault =
        {
            "_BaseMap",
            "_BaseColorMap",
            "_BASE_COLOR_MAP",
            "_Base_Color_Map",
            "_MainTex",
            "_UnlitColorMap",
            "_BaseColorMap0",
            "_AlbedoMap",
            "_Albedo",
            "_BaseColorTexture",
            "_Diffuse",
            "_DiffuseMap",
            "_DiffuseTex",
            "_MainTexture",
            "_BaseColorTex",
            "_AlbedoTex",
            "_LeafTex",
            "_LeavesMap",
            "_LeavesTex",
            "_FoliageTex",
            "_FoliageMap",
            "_BarkTex",
            "_Texture",
            "texture",
            "Texture",
            "_FaceTex",
            "_BaseEyeIrisMap",
            "_EyeIrisMap",
            "_IrisMap",
            "_IrisTex",
            "_EyeTex",
            "_EyeMap",
            "_BaseEyeWhiteMap",
            "_Layer0Albedo",
            "_Splat0"
        };

        private static readonly string[] BaseColorTexSlotsHdrp =
        {
            "_BaseColorMap",
            "_BASE_COLOR_MAP",
            "_Base_Color_Map",
            "_BaseColorMap0",
            "_UnlitColorMap",
            "_BaseMap",
            "_MainTex",
            "_AlbedoMap",
            "_Albedo",
            "_Diffuse",
            "_DiffuseMap",
            "_LeafTex",
            "_LeavesMap",
            "_LeavesTex",
            "_FoliageTex",
            "_FoliageMap",
            "_BarkTex"
        };

        private static readonly string[] BaseColorTexSlotsHdrpUnlit =
        {
            "_UnlitColorMap",
            "_BaseColorMap",
            "_BaseMap",
            "_MainTex"
        };

        private static readonly string[] NormalTexSlots =
        {
            "_BumpMap",
            "_NormalMap",
            "_NormalMap0",
            "_Normal",
            "_NormalTex",
            "_normalTexture",
            "_NORMAL_TEX",
            "_Bump",
            "Normal",
            "normal",
            "_Normal0"
        };

        private static readonly string[] HdrpMaskTexSlots =
        {
            "_MaskMap",
            "_MaskMap0",
            "_Mask0"
        };

        private static readonly string[] MetallicGlossTexSlots =
        {
            "_MetallicGlossMap",
            "_MetallicMap",
            "_MetalnessMap",
            "_ORMMap",
            "_ARMMap",
            "_RMAOMap"
        };

        private static readonly string[] SpecularGlossTexSlots =
        {
            "_SpecGlossMap",
            "_SpecularColorMap",
            "_SpecularMap",
            "_SpecMap"
        };

        private static readonly string[] RoughnessTexSlots =
        {
            "_RoughnessMap",
            "_SmoothnessMap",
            "_GlossMap",
            "_RoughnessTex"
        };

        private static readonly string[] OcclusionTexSlots =
        {
            "_OcclusionMap",
            "_AOMap",
            "_AmbientOcclusionMap",
            "_Occlusion",
            "_AO"
        };

        private static readonly string[] EmissionTexSlots =
        {
            "_EmissionMap",
            "_EmissiveColorMap",
            "_EmissiveMap",
            "_EmissionTex",
            "_GlowMap",
            "_Emission",
            "_emission"
        };

        private static readonly HashSet<string> NonDiffuseAuxiliarySlots = new(StringComparer.OrdinalIgnoreCase)
        {
            "_BumpMap", "_NormalMap", "_NormalMap0", "_Normal", "_NormalTex", "_normalTexture", "_NORMAL_TEX", "_Bump", "Normal", "normal",
            "_DetailNormalMap", "_DetailAlbedoMap", "_DetailMask", "_DetailMap", "_DetailMap0",
            "_MetallicGlossMap", "_MetallicMap", "_MetalnessMap", "_Metal", "_SpecGlossMap", "_SpecularColorMap",
            "_SpecularMap", "_SpecMap", "_RoughnessMap", "_SmoothnessMap", "_GlossMap", "_RoughnessTex",
            "_OcclusionMap", "_AOMap", "_AmbientOcclusionMap", "_Occlusion", "_AO",
            "_EmissionMap", "_EmissiveColorMap", "_EmissiveMap", "_EmissionTex", "_Emission", "_GlowMap",
            "_MaskMap", "_MaskMap0", "_MaskTexture", "_Mask", "_LayerMaskMap", "_ParallaxMap", "_HeightMap",
            "_HeightMap0", "_CoatMaskMap", "_SubsurfaceMaskMap", "_ThicknessMap", "_TransmissionMaskMap",
            "_IridescenceMaskMap", "_IridescenceThicknessMap", "_AnisotropyMap", "_TangentMap",
            "_BentNormalMap", "_ShadowMap", "_Cubemap", "_ReflectionTex", "_RampTex", "_ToonRamp", "_RampMap",
            "_MatcapMap", "_Matcap", "_MatcapTex", "_OutlineTex", "_OutlineMap", "_WeatheringMask",
            "_EmissionMask", "_BaseEyeHighlightMap", "_BaseEyeHighlightMapBackup", "_BaseEyePupilMap",
            "_BaseEyePupilMapBackup", "_UVScrollTexture1", "_UVScrollTexture2", "_LUT", "_LutTex",
            "_PaletteMap", "_SectionMap", "_DistortionMap", "_DistortMap", "_NoiseMap", "_NoiseTex"
        };

        internal static readonly FrozenSet<string> FoliageLeafTextureSlots = new[]
        {
            "_LeafTex", "_LeavesMap", "_LeavesTex", "_FoliageTex", "_FoliageMap"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> SurfaceIndicatorPropertyNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "_BaseColor", "_Color", "_UnlitColor", "_TintColor", "_MainColor", "_AlbedoColor", "_Albedo",
            "_DiffuseColor", "_BaseColor0", "_ShallowColor", "_DeepColor", "_WaterColor", "_SurfaceColor",
            "_BaseMap", "_MainTex", "_BaseColorMap", "_UnlitColorMap",
            "_BaseColorMap0", "_AlbedoMap", "_Diffuse", "_DiffuseMap", "_LeafTex", "_LeavesMap", "_FoliageTex", "_FoliageMap", "_BarkTex",
            "_BumpMap", "_NormalMap", "_NORMAL_TEX", "_Normal",
            "_MaskMap", "_MetallicGlossMap", "_MetallicMap", "_SpecGlossMap", "_RoughnessMap",
            "_Metallic", "_Smoothness", "_Glossiness", "_Roughness", "_EmissionColor", "_EmissiveColor",
            "_EmissiveColorLDR", "_EmissionMap", "_EmissiveColorMap", "_OcclusionMap", "_CoatMask",
            "_ClearCoatMask", "_SpecColor", "_SpecularColor", "_ShadeColor", "_1st_ShadeColor"
        };

        public static bool IsUtilityOrHiddenShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            var name = shaderName.Trim();
            if (name.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("GUI/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Internal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return name.Contains("/Blit", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Blit", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PostProcess", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CopyDepth", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CopyColor", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ScreenSpaceShadows", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MotionVectors", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ShadowCaster", StringComparison.OrdinalIgnoreCase)
                || name.Contains("DepthOnly", StringComparison.OrdinalIgnoreCase)
                || name.Contains("DepthNormals", StringComparison.OrdinalIgnoreCase)
                || name.Contains("InternalErrorShader", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Sprites/Mask", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsWaterName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            if (name.Contains("water", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ocean", StringComparison.OrdinalIgnoreCase)
                || name.Contains("puddle", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return ContainsWaterWordToken(name, "river")
                || ContainsWaterWordToken(name, "lake")
                || ContainsWaterWordToken(name, "sea");
        }

        private static bool ContainsWaterWordToken(string text, string token)
        {
            int idx = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                bool leftOk = idx == 0
                    || !char.IsLetter(text[idx - 1])
                    || (char.IsLower(text[idx - 1]) && char.IsUpper(text[idx]));

                int end = idx + token.Length;
                bool rightOk = end >= text.Length
                    || !char.IsLetter(text[end])
                    || char.IsUpper(text[end]);

                if (!rightOk && end < text.Length && (text[end] == 's' || text[end] == 'S'))
                {
                    int afterS = end + 1;
                    rightOk = afterS >= text.Length
                        || !char.IsLetter(text[afterS])
                        || char.IsUpper(text[afterS]);
                }

                if (leftOk && rightOk)
                {
                    return true;
                }

                idx = text.IndexOf(token, idx + 1, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        public static (ShaderPreviewSubFamily SubFamily, string Label) ClassifySubFamily(string? shaderName)
            => ClassifySubFamily(shaderName, null);

        public static (ShaderPreviewSubFamily SubFamily, string Label) ClassifySubFamily(string? shaderName, string? materialName)
        {
            var name = string.IsNullOrWhiteSpace(shaderName) ? string.Empty : shaderName.Trim();
            if (!string.IsNullOrEmpty(name) && IsUtilityOrHiddenShader(name))
            {
                return (ShaderPreviewSubFamily.UtilityHiddenOrPostProcess, "Hidden / Utility Shader");
            }

            if (IsWaterName(name) || IsWaterName(materialName))
            {
                return (ShaderPreviewSubFamily.CustomWaterOrGlass, "Custom Water / Glass");
            }

            if (string.IsNullOrEmpty(name))
            {
                return (ShaderPreviewSubFamily.Unknown, "Unknown / Unresolved");
            }

            if (string.Equals(name, "Standard", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInStandard, "Built-in Standard");
            }
            if (string.Equals(name, "Standard (Roughness setup)", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInStandardRoughness, "Built-in Standard (Roughness)");
            }
            if (string.Equals(name, "Standard (Specular setup)", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInStandardSpecular, "Built-in Standard (Specular)");
            }
            if (string.Equals(name, "Autodesk Interactive", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInAutodeskInteractive, "Built-in Autodesk Interactive");
            }

            if (ShaderConversionClassifier.IsUrpShader(name))
            {
                if (name.EndsWith("/Complex Lit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpComplexLit, "URP Complex Lit");
                if (name.Contains("/Particles/Unlit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpParticlesUnlit, "URP Particles Unlit");
                if (name.Contains("/Particles/Simple Lit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpParticlesSimpleLit, "URP Particles Simple Lit");
                if (name.Contains("/Particles/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpParticlesLit, "URP Particles Lit");
                if (name.EndsWith("/Decal", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/Decal/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpDecal, "URP Decal");
                if (name.Contains("Sprite-Lit", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Sprite-Unlit", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/2D/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpSprite2D, "URP 2D Sprite");
                if (name.EndsWith("/Simple Lit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpSimpleLit, "URP Simple Lit");
                if (name.EndsWith("/Baked Lit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpBakedLit, "URP Baked Lit");
                if (name.EndsWith("/Unlit", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/Unlit/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpUnlit, "URP Unlit");
                if (name.Contains("/Terrain/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpTerrainLit, "URP Terrain Lit");
                if (name.Contains("Autodesk Interactive", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpAutodeskInteractive, "URP Autodesk Interactive");
                if (name.EndsWith("/Lit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.UrpLit, "URP Lit");
                return (ShaderPreviewSubFamily.UrpOther, "URP");
            }

            if (ShaderConversionClassifier.IsHdrpShader(name))
            {
                if (name.Contains("LitTessellation", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpLitTessellation, "HDRP Lit Tessellation");
                if (name.Contains("LayeredLit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpLayeredLit, "HDRP LayeredLit");
                if (name.Contains("StackLit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpStackLit, "HDRP StackLit");
                if (name.Contains("/Unlit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpUnlit, "HDRP Unlit");
                if (name.Contains("/Decal", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpDecal, "HDRP Decal");
                if (name.Contains("/Hair", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpHair, "HDRP Hair");
                if (name.Contains("/Fabric", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpFabric, "HDRP Fabric");
                if (name.EndsWith("/Eye", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/Eye/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "HDRP/Eye", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpEye, "HDRP Eye");
                if (name.Contains("TerrainLit", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/Terrain/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpTerrainLit, "HDRP Terrain Lit");
                if (name.EndsWith("/AxF", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/AxF/", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpAxF, "HDRP AxF");
                if (name.EndsWith("/Lit", StringComparison.OrdinalIgnoreCase))
                    return (ShaderPreviewSubFamily.HdrpLit, "HDRP Lit");
                return (ShaderPreviewSubFamily.HdrpOther, "HDRP");
            }

            if (string.Equals(name, "Sprite-Lit-Default", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Sprite-Unlit-Default", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.UrpSprite2D, "URP 2D Sprite");
            }

            if (ShaderConversionClassifier.IsShaderGraphShader(name))
            {
                if (string.Equals(name, "Shader Graphs/Decal", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("/Decal", StringComparison.OrdinalIgnoreCase))
                {
                    return (ShaderPreviewSubFamily.UrpDecal, "URP Decal");
                }
                return (ShaderPreviewSubFamily.ShaderGraph, "Shader Graph");
            }

            if (name.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Mobile/Unlit", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInUnlit, "Built-in Unlit");
            }
            if (name.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("UI/", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInSpriteOrUi, "Built-in Sprite / UI");
            }
            if (name.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Legacy Shaders/Particles/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Mobile/Particles/", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInParticles, "Built-in Particles");
            }
            if (name.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.CustomUnlit, "Built-in Skybox");
            }
            if (name.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Nature/", StringComparison.OrdinalIgnoreCase))
            {
                return (ShaderPreviewSubFamily.BuiltInLegacyOrMobile, "Built-in Legacy / Mobile");
            }

            if (ContainsAnyToken(name, "toon", "cel", "npr", "mtoon", "liltoon", "anime"))
            {
                return (ShaderPreviewSubFamily.CustomToon, "Custom Toon / NPR");
            }
            if (ContainsAnyToken(name, "water", "ocean", "river", "glass", "refract"))
            {
                return (ShaderPreviewSubFamily.CustomWaterOrGlass, "Custom Water / Glass");
            }
            if (ContainsAnyToken(name, "foliage", "leaf", "leaves", "grass", "vegetation", "tree", "bark"))
            {
                return (ShaderPreviewSubFamily.CustomFoliage, "Custom Foliage");
            }
            if (ContainsAnyToken(name, "unlit", "skybox", "sprite", "ui"))
            {
                return (ShaderPreviewSubFamily.CustomUnlit, "Custom Unlit");
            }

            return (ShaderPreviewSubFamily.CustomPbr, "Custom Shader");
        }

        public static bool IsUrpSubFamily(ShaderPreviewSubFamily subFamily) => subFamily is
            ShaderPreviewSubFamily.UrpLit or
            ShaderPreviewSubFamily.UrpSimpleLit or
            ShaderPreviewSubFamily.UrpComplexLit or
            ShaderPreviewSubFamily.UrpUnlit or
            ShaderPreviewSubFamily.UrpBakedLit or
            ShaderPreviewSubFamily.UrpParticlesLit or
            ShaderPreviewSubFamily.UrpParticlesSimpleLit or
            ShaderPreviewSubFamily.UrpParticlesUnlit or
            ShaderPreviewSubFamily.UrpTerrainLit or
            ShaderPreviewSubFamily.UrpDecal or
            ShaderPreviewSubFamily.UrpSprite2D or
            ShaderPreviewSubFamily.UrpAutodeskInteractive or
            ShaderPreviewSubFamily.UrpOther;

        public static bool IsHdrpSubFamily(ShaderPreviewSubFamily subFamily) => subFamily is
            ShaderPreviewSubFamily.HdrpLit or
            ShaderPreviewSubFamily.HdrpLitTessellation or
            ShaderPreviewSubFamily.HdrpUnlit or
            ShaderPreviewSubFamily.HdrpLayeredLit or
            ShaderPreviewSubFamily.HdrpDecal or
            ShaderPreviewSubFamily.HdrpHair or
            ShaderPreviewSubFamily.HdrpFabric or
            ShaderPreviewSubFamily.HdrpEye or
            ShaderPreviewSubFamily.HdrpStackLit or
            ShaderPreviewSubFamily.HdrpTerrainLit or
            ShaderPreviewSubFamily.HdrpAxF or
            ShaderPreviewSubFamily.HdrpOther;

        public static MaterialPbrSurface Resolve(
            Material? material,
            string? shaderName = null,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures = null)
        {
            if (material == null)
            {
                return new MaterialPbrSurface
                {
                    ShaderName = shaderName ?? string.Empty,
                    ShaderFamily = ShaderConversionClassifier.DescribeShaderFamily(shaderName),
                    SubFamily = ShaderPreviewSubFamily.Unknown,
                    SubFamilyLabel = "Unknown / Unresolved",
                    Workflow = MaterialPbrWorkflow.UnsupportedUtility,
                    CanRenderVisualPreview = false,
                    VisualPreviewUnavailableReason = "No material instance was provided."
                };
            }

            var shader = ResolveMaterialShader(material);
            var shaderMeta = ShaderPropertyMetadata.GetOrCreate(shader);
            var resolvedShaderName = !string.IsNullOrWhiteSpace(shaderName)
                ? shaderName.Trim()
                : (!string.IsNullOrWhiteSpace(shader?.m_ParsedForm?.m_Name)
                    ? shader!.m_ParsedForm!.m_Name.Trim()
                    : (shader?.m_Name ?? string.Empty).Trim());

            var colors = CollectEffectiveColors(material);
            var floats = CollectEffectiveFloatsAndInts(material);
            var ints = CollectEffectiveInts(material);
            uint? effectiveDiffusionProfileHash = ResolveEffectiveDiffusionProfileHash(material);
            var texEnvs = CollectEffectiveTexEnvs(material);
            var keywords = CollectEffectiveKeywords(material);
            var tags = CollectEffectiveTags(material);
            var renderQueue = ResolveEffectiveRenderQueue(material);
            var shaderCullOff = ResolveShaderCullOffFromMaterial(material);
            var composite = shaderMeta?.ClassifyComposite(material) ?? ShaderCompositeClassification.None;
            IReadOnlyDictionary<string, Texture?>? widenedTextures = null;
            if (resolvedTextures is { Count: > 0 })
            {
                var texMap = new Dictionary<string, Texture?>(resolvedTextures.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in resolvedTextures)
                {
                    texMap[kv.Key] = kv.Value;
                }
                widenedTextures = texMap;
            }
            var reconstructed = UnifiedMaterialReconstructor.ReconstructWithTextures(
                material,
                instanceOverrides: null,
                resolvedShaderName: resolvedShaderName,
                resolvedTextures: widenedTextures);

            return ResolveCore(
                materialName: material.m_Name ?? string.Empty,
                shaderName: resolvedShaderName,
                colors: colors,
                floats: floats,
                texEnvs: texEnvs,
                resolvedTextures: resolvedTextures,
                keywords: keywords,
                tags: tags,
                renderQueue: renderQueue,
                isFromShaderDefaults: false,
                declaredTexturePropertyCount: 0,
                hasAnySurfaceDefaultProp: false,
                shaderCullOff: shaderCullOff,
                mainTextureProperty: shaderMeta?.DeclaredMainTextureProperty ?? GetDeclaredMainTexture(shader),
                shaderMetadata: shaderMeta,
                composite: composite,
                reconstructed: reconstructed,
                ints: ints,
                effectiveDiffusionProfileHash: effectiveDiffusionProfileHash);
        }

        /// <summary>
        /// Resolves a PBR surface from pre-merged property sheets (e.g., cross-bundle Material Variant chains
        /// collected ephemerally one bundle at a time without retaining Unity <see cref="Material"/> objects).
        /// </summary>
        public static MaterialPbrSurface ResolveFromMergedProperties(
            string materialName,
            string? shaderName,
            Dictionary<string, Color> colors,
            Dictionary<string, float> floats,
            Dictionary<string, UnityTexEnv> texEnvs,
            HashSet<string> keywords,
            Dictionary<string, string> tags,
            int renderQueue,
            string? mainTextureProperty = null,
            ShaderPropertyMetadata? shaderMetadata = null,
            ShaderCompositeClassification? composite = null,
            ReconstructedMaterial? reconstructed = null)
        {
            return ResolveCore(
                materialName: materialName ?? string.Empty,
                shaderName: shaderName?.Trim() ?? string.Empty,
                colors: colors ?? new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase),
                floats: floats ?? new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase),
                texEnvs: texEnvs ?? new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase),
                resolvedTextures: null,
                keywords: keywords ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                tags: tags ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                renderQueue: renderQueue,
                isFromShaderDefaults: false,
                declaredTexturePropertyCount: 0,
                hasAnySurfaceDefaultProp: false,
                mainTextureProperty: mainTextureProperty ?? shaderMetadata?.DeclaredMainTextureProperty,
                shaderMetadata: shaderMetadata,
                composite: composite);
        }

        public static MaterialPbrSurface ResolveFromShaderDefaults(Shader? shader, string? shaderName = null)
        {
            var resolvedShaderName = !string.IsNullOrWhiteSpace(shaderName)
                ? shaderName.Trim()
                : (!string.IsNullOrWhiteSpace(shader?.m_ParsedForm?.m_Name)
                    ? shader!.m_ParsedForm!.m_Name.Trim()
                    : (shader?.m_Name ?? string.Empty).Trim());

            var (subFamily, subLabel) = ClassifySubFamily(resolvedShaderName);
            var family = ShaderConversionClassifier.DescribeShaderFamily(resolvedShaderName);

            if (subFamily == ShaderPreviewSubFamily.UtilityHiddenOrPostProcess)
            {
                return new MaterialPbrSurface
                {
                    MaterialName = resolvedShaderName,
                    ShaderName = resolvedShaderName,
                    ShaderFamily = family,
                    SubFamily = subFamily,
                    SubFamilyLabel = subLabel,
                    Workflow = MaterialPbrWorkflow.UnsupportedUtility,
                    CanRenderVisualPreview = false,
                    IsFromShaderDefaults = true,
                    VisualPreviewUnavailableReason = "Hidden, post-process, or utility shader has no 3D surface preview; displaying ShaderLab disassembly."
                };
            }

            var props = shader?.m_ParsedForm?.m_PropInfo?.m_Props;
            if (props == null || props.Length == 0)
            {
                return new MaterialPbrSurface
                {
                    MaterialName = resolvedShaderName,
                    ShaderName = resolvedShaderName,
                    ShaderFamily = family,
                    SubFamily = subFamily,
                    SubFamilyLabel = subLabel,
                    Workflow = MaterialPbrWorkflow.UnsupportedUtility,
                    CanRenderVisualPreview = false,
                    IsFromShaderDefaults = true,
                    VisualPreviewUnavailableReason = "Shader declares no serialized material properties; displaying ShaderLab disassembly."
                };
            }

            var colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            var floats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int declaredTexCount = 0;
            bool hasSurfaceProp = false;

            foreach (var prop in props)
            {
                if (prop == null || string.IsNullOrWhiteSpace(prop.m_Name))
                {
                    continue;
                }

                bool hasMainColorOrTexFlag = (prop.m_Flags & (MainTexturePropertyFlag | MainColorPropertyFlag)) != 0;
                if (SurfaceIndicatorPropertyNames.Contains(prop.m_Name) || hasMainColorOrTexFlag)
                {
                    hasSurfaceProp = true;
                }

                var def = prop.m_DefValue;
                switch (prop.m_Type)
                {
                    case SerializedPropertyType.Color:
                    case SerializedPropertyType.Vector:
                        if (def != null && def.Length >= 4)
                        {
                            colors[prop.m_Name] = new Color(
                                Sanitize(def[0], 1f),
                                Sanitize(def[1], 1f),
                                Sanitize(def[2], 1f),
                                Sanitize(def[3], 1f));
                            if (prop.m_Type == SerializedPropertyType.Color)
                            {
                                hasSurfaceProp = true;
                            }
                        }
                        break;

                    case SerializedPropertyType.Float:
                    case SerializedPropertyType.Range:
                    case SerializedPropertyType.Int:
                        if (def != null && def.Length >= 1)
                        {
                            floats[prop.m_Name] = Sanitize(def[0], 0f);
                        }
                        break;

                    case SerializedPropertyType.Texture:
                        declaredTexCount++;
                        break;
                }
            }

            var subShaders = shader?.m_ParsedForm?.m_SubShaders;
            if (subShaders != null && subShaders.Length > 0 && subShaders[0]?.m_Tags?.tags != null)
            {
                foreach (var kv in subShaders[0].m_Tags.tags)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        tags[kv.Key] = kv.Value;
                    }
                }
            }

            if (!hasSurfaceProp)
            {
                return new MaterialPbrSurface
                {
                    MaterialName = resolvedShaderName,
                    ShaderName = resolvedShaderName,
                    ShaderFamily = family,
                    SubFamily = subFamily,
                    SubFamilyLabel = subLabel,
                    Workflow = MaterialPbrWorkflow.UnsupportedUtility,
                    CanRenderVisualPreview = false,
                    IsFromShaderDefaults = true,
                    VisualPreviewUnavailableReason = "Shader properties do not define a previewable PBR/surface material; displaying ShaderLab disassembly."
                };
            }

            return ResolveCore(
                materialName: resolvedShaderName,
                shaderName: resolvedShaderName,
                colors: colors,
                floats: floats,
                texEnvs: new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase),
                resolvedTextures: null,
                keywords: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                tags: tags,
                renderQueue: -1,
                isFromShaderDefaults: true,
                declaredTexturePropertyCount: declaredTexCount,
                hasAnySurfaceDefaultProp: hasSurfaceProp);
        }

        private static MaterialPbrSurface ResolveCore(
            string materialName,
            string shaderName,
            Dictionary<string, Color> colors,
            Dictionary<string, float> floats,
            Dictionary<string, UnityTexEnv> texEnvs,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures,
            HashSet<string> keywords,
            Dictionary<string, string> tags,
            int renderQueue,
            bool isFromShaderDefaults,
            int declaredTexturePropertyCount,
            bool hasAnySurfaceDefaultProp,
            bool shaderCullOff = false,
            string? mainTextureProperty = null,
            ShaderPropertyMetadata? shaderMetadata = null,
            ShaderCompositeClassification? composite = null,
            ReconstructedMaterial? reconstructed = null,
            Dictionary<string, int>? ints = null,
            uint? effectiveDiffusionProfileHash = null)
        {
            var (subFamily, subLabel) = ClassifySubFamily(shaderName, materialName);
            var shaderFamily = ShaderConversionClassifier.DescribeShaderFamily(shaderName);

            if (subFamily == ShaderPreviewSubFamily.UtilityHiddenOrPostProcess)
            {
                return new MaterialPbrSurface
                {
                    MaterialName = materialName,
                    ShaderName = shaderName,
                    ShaderFamily = shaderFamily,
                    SubFamily = subFamily,
                    SubFamilyLabel = subLabel,
                    Workflow = MaterialPbrWorkflow.UnsupportedUtility,
                    IsFromShaderDefaults = isFromShaderDefaults,
                    CanRenderVisualPreview = false,
                    VisualPreviewUnavailableReason = "Hidden, post-process, or utility shader has no standalone material surface preview."
                };
            }

            var preserved = new List<string>(12);
            var approximated = new List<string>(6);
            var unsupported = new List<string>(6);
            var unmappedSlots = new List<string>(4);
            var consumedSlotNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool isHdrp = IsHdrpSubFamily(subFamily);
            bool isUrp = IsUrpSubFamily(subFamily);
            bool isHdrpShaderGraph = false;
            if (subFamily == ShaderPreviewSubFamily.ShaderGraph)
            {
                string? graphPipeline = null;
                if (tags.TryGetValue("RenderPipeline", out var rpTag))
                {
                    if (rpTag.Contains("HighDefinition", StringComparison.OrdinalIgnoreCase) || rpTag.Contains("HDRP", StringComparison.OrdinalIgnoreCase))
                    {
                        graphPipeline = "HDRP";
                    }
                    else if (rpTag.Contains("Universal", StringComparison.OrdinalIgnoreCase) || rpTag.Contains("Lightweight", StringComparison.OrdinalIgnoreCase))
                    {
                        graphPipeline = "URP";
                    }
                }
                if (graphPipeline == null)
                {
                    if (texEnvs.ContainsKey("_MaskMap") || texEnvs.ContainsKey("_BaseColorMap") || floats.ContainsKey("_SurfaceType") || colors.ContainsKey("_EmissiveColor"))
                    {
                        graphPipeline = "HDRP";
                    }
                    else if (texEnvs.ContainsKey("_BaseMap") || floats.ContainsKey("_Surface") || texEnvs.ContainsKey("_MetallicGlossMap") || floats.ContainsKey("_WorkflowMode"))
                    {
                        graphPipeline = "URP";
                    }
                }
                if (graphPipeline == "HDRP")
                {
                    subLabel = "Shader Graph (HDRP)";
                    shaderFamily = "Shader Graph (HDRP)";
                    isHdrp = true;
                    isHdrpShaderGraph = true;
                }
                else if (graphPipeline == "URP")
                {
                    subLabel = "Shader Graph (URP)";
                    shaderFamily = "Shader Graph (URP)";
                    isUrp = true;
                }
            }
            bool isWaterMaterial = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass
                && (IsWaterName(shaderName) || IsWaterName(materialName));
            bool isUnlit = subFamily is ShaderPreviewSubFamily.UrpUnlit
                or ShaderPreviewSubFamily.UrpBakedLit
                or ShaderPreviewSubFamily.UrpParticlesUnlit
                or ShaderPreviewSubFamily.HdrpUnlit
                or ShaderPreviewSubFamily.BuiltInUnlit
                or ShaderPreviewSubFamily.BuiltInSpriteOrUi
                or ShaderPreviewSubFamily.CustomUnlit
                || (subFamily == ShaderPreviewSubFamily.UrpSprite2D && shaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase));

            // Resolve Base Color: prefer shader-declared [MainColor] / Shader Graph Albedo color over stale undeclared _Color
            bool hasExplicitBaseColor;
            Color rawBaseColor;
            string baseColorPropName;
            if (isWaterMaterial)
            {
                hasExplicitBaseColor = TryGetFirstWaterColor(colors, out rawBaseColor, out baseColorPropName);
            }
            else
            {
                var baseColorOrder = subFamily == ShaderPreviewSubFamily.HdrpUnlit
                    ? BaseColorPropertyOrderHdrpUnlit
                    : BaseColorPropertyOrderDefault;
                hasExplicitBaseColor = TryResolveBaseColorWithMetadata(colors, baseColorOrder, shaderMetadata, out rawBaseColor, out baseColorPropName);
            }

            SysVec4 baseColor = hasExplicitBaseColor
                ? new SysVec4(
                    Clamp01(rawBaseColor.R),
                    Clamp01(rawBaseColor.G),
                    Clamp01(rawBaseColor.B),
                    Clamp01(rawBaseColor.A))
                : new SysVec4(0.8f, 0.8f, 0.8f, 1f);

            if (subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass && !hasExplicitBaseColor)
            {
                baseColor = new SysVec4(0.18f, 0.48f, 0.62f, 0.65f);
            }

            // Resolve Base Color Texture Slot: prioritize [MainTexture] (0x200) / Shader Graph declared Main Tex,
            // then known diffuse slots (preferring shader-declared slots), then guarded custom/ShaderGraph fallback scan.
            var baseTexOrder = subFamily == ShaderPreviewSubFamily.HdrpUnlit
                ? BaseColorTexSlotsHdrpUnlit
                : (isHdrp ? BaseColorTexSlotsHdrp : BaseColorTexSlotsDefault);

            string? effectiveMainTexProp = !string.IsNullOrWhiteSpace(mainTextureProperty)
                ? mainTextureProperty
                : shaderMetadata?.DeclaredMainTextureProperty;

            MaterialPbrTextureSlot? baseColorSlot = null;
            if (!string.IsNullOrWhiteSpace(effectiveMainTexProp))
            {
                baseColorSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, new[] { effectiveMainTexProp }, MaskMapPackingKind.None, consumedSlotNames, shaderMetadata, isDiffuseCandidate: true);
            }
            if (baseColorSlot == null)
            {
                baseColorSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, baseTexOrder, MaskMapPackingKind.None, consumedSlotNames, shaderMetadata, isDiffuseCandidate: true);
            }
            bool isGlassOrWaterShader = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass
                || ContainsAnyToken(shaderName, "water", "ocean", "river", "glass", "refract");
            bool skipFallbackDiffuseScan = isGlassOrWaterShader
                || (shaderMetadata != null && shaderMetadata.IsShaderGraph && !string.IsNullOrWhiteSpace(shaderMetadata.DeclaredMainTextureProperty));
            if (baseColorSlot == null && !skipFallbackDiffuseScan)
            {
                // Custom/ShaderGraph fallback: first assigned visible 2D non-auxiliary texture slot
                baseColorSlot = FindFirstFallbackDiffuseSlot(texEnvs, resolvedTextures, consumedSlotNames, shaderMetadata);
            }

            // Ensure OpenGL PBR fallback renders water as translucent tinted water rather than an opaque white block
            if (isWaterMaterial && baseColorSlot == null)
            {
                bool isGenericOpaqueWhiteDefault = hasExplicitBaseColor
                    && (string.Equals(baseColorPropName, "_BaseColor", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(baseColorPropName, "_Color", StringComparison.OrdinalIgnoreCase))
                    && baseColor.X >= 0.96f
                    && baseColor.Y >= 0.96f
                    && baseColor.Z >= 0.96f
                    && baseColor.W >= 0.99f;

                if (isGenericOpaqueWhiteDefault)
                {
                    baseColor = new SysVec4(0.18f, 0.48f, 0.62f, 0.65f);
                }
                else if (baseColor.W >= 0.99f)
                {
                    baseColor = new SysVec4(baseColor.X, baseColor.Y, baseColor.Z, 0.65f);
                }
            }

            preserved.Add(hasExplicitBaseColor ? $"baseColorFactor({baseColorPropName})" : "baseColorFactor");

            SysVec2 uvScale = SysVec2.One;
            SysVec2 uvOffset = SysVec2.Zero;
            if (baseColorSlot != null)
            {
                uvScale = baseColorSlot.Scale;
                uvOffset = baseColorSlot.Offset;
                preserved.Add($"baseColorMap({baseColorSlot.PropertyName})");
                if (MathF.Abs(uvScale.X - 1f) > 1e-4f || MathF.Abs(uvScale.Y - 1f) > 1e-4f
                    || MathF.Abs(uvOffset.X) > 1e-4f || MathF.Abs(uvOffset.Y) > 1e-4f)
                {
                    preserved.Add("uvTransform");
                }
            }

            // Determine workflow
            bool hasUrpSpecularWorkflow = isUrp
                && ((floats.TryGetValue("_WorkflowMode", out var wfMode) && wfMode < 0.5f)
                    || keywords.Contains("_SPECULAR_SETUP")
                    || subFamily is ShaderPreviewSubFamily.UrpSimpleLit or ShaderPreviewSubFamily.UrpParticlesSimpleLit);
            bool hasHdrpMaskMapAssigned = HasAssignedSlot(texEnvs, resolvedTextures, HdrpMaskTexSlots);
            bool hasMetallicGlossAssigned = HasAssignedSlot(texEnvs, resolvedTextures, MetallicGlossTexSlots);
            bool hasSpecGlossAssigned = HasAssignedSlot(texEnvs, resolvedTextures, SpecularGlossTexSlots);
            bool hasToonIndicators = subFamily == ShaderPreviewSubFamily.CustomToon
                || colors.ContainsKey("_ShadeColor")
                || colors.ContainsKey("_1st_ShadeColor")
                || texEnvs.ContainsKey("_RampTex")
                || texEnvs.ContainsKey("_ToonRamp")
                || texEnvs.ContainsKey("_RampMap");

            bool hasExplicitPbrScalar = false;
            SysVec3 specularColor = new(0.2f, 0.2f, 0.2f);
            bool hasExplicitSpecColor = TryGetFirstColor(colors, new[] { "_SpecColor", "_SpecularColor" }, out var rawSpecColor, out _);
            if (hasExplicitSpecColor)
            {
                specularColor = new SysVec3(Clamp01(rawSpecColor.R), Clamp01(rawSpecColor.G), Clamp01(rawSpecColor.B));
                hasExplicitPbrScalar = true;
            }

            MaterialPbrWorkflow workflow;
            if (isUnlit)
            {
                workflow = MaterialPbrWorkflow.Unlit;
                preserved.Add("unlit");
            }
            else if (hasToonIndicators)
            {
                workflow = MaterialPbrWorkflow.ToonApproximation;
            }
            else if (isHdrp || hasHdrpMaskMapAssigned)
            {
                workflow = MaterialPbrWorkflow.HdrpMaskMap;
            }
            else if (subFamily == ShaderPreviewSubFamily.BuiltInStandardSpecular
                || hasUrpSpecularWorkflow
                || (hasSpecGlossAssigned && !hasMetallicGlossAssigned && subFamily != ShaderPreviewSubFamily.BuiltInStandardRoughness)
                || (hasExplicitSpecColor && IsLegacySpecularShaderName(shaderName)))
            {
                workflow = MaterialPbrWorkflow.SpecularGlossiness;
            }
            else
            {
                workflow = MaterialPbrWorkflow.MetallicRoughness;
            }

            // Resolve Normal Map + Scale
            MaterialPbrTextureSlot? normalSlot = null;
            float normalScale = 1f;
            if (!isUnlit)
            {
                normalSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, NormalTexSlots, MaskMapPackingKind.None, consumedSlotNames, shaderMetadata);
                if (normalSlot == null && shaderMetadata != null)
                {
                    normalSlot = FindFirstAssignedSlotBySemanticRole(texEnvs, resolvedTextures, shaderMetadata, ShaderTextureSemanticRole.Normal, MaskMapPackingKind.None, consumedSlotNames);
                }
                if (TryGetFirstFloat(floats, out var parsedNormalScale, "_BumpScale", "_NormalScale", "_NormalStrength", "_NormalIntensity"))
                {
                    normalScale = Math.Clamp(Sanitize(parsedNormalScale, 1f), 0f, 4f);
                }
                if (normalSlot != null)
                {
                    preserved.Add($"normalMap({normalSlot.PropertyName})");
                }
            }

            // Resolve Metallic, Smoothness, Roughness, Mask/Specular maps
            float metallic = 0f;
            if (TryGetFirstFloat(floats, out var parsedMetallic, "_Metallic", "_Metalness", "_Metallic0"))
            {
                metallic = Clamp01(parsedMetallic);
                hasExplicitPbrScalar = true;
            }

            float metallicRemapMin = TryGetFirstFloat(floats, out var mMin, "_MetallicRemapMin") ? Clamp01(mMin) : 0f;
            float metallicRemapMax = TryGetFirstFloat(floats, out var mMax, "_MetallicRemapMax") ? Clamp01(mMax) : 1f;
            float smoothnessRemapMin = TryGetFirstFloat(floats, out var sMin, "_SmoothnessRemapMin") ? Clamp01(sMin) : 0f;
            float smoothnessRemapMax = TryGetFirstFloat(floats, out var sMax, "_SmoothnessRemapMax") ? Clamp01(sMax) : 1f;
            float aoRemapMin = TryGetFirstFloat(floats, out var aoMin, "_AORemapMin") ? Clamp01(aoMin) : 0f;
            float aoRemapMax = TryGetFirstFloat(floats, out var aoMax, "_AORemapMax") ? Clamp01(aoMax) : 1f;

            float smoothness = 0.5f;
            float roughness = 0.5f;
            if (TryGetFirstFloat(floats, out var parsedRoughness, "_Roughness", "_GlossRoughness"))
            {
                roughness = Clamp01(parsedRoughness);
                smoothness = Clamp01(1f - roughness);
                hasExplicitPbrScalar = true;
            }
            else if (TryGetFirstFloat(floats, out var parsedSmoothness, "_Smoothness", "_Glossiness", "_GlossMapScale", "_Smoothness0"))
            {
                smoothness = Clamp01(parsedSmoothness);
                roughness = Clamp01(1f - smoothness);
                hasExplicitPbrScalar = true;
            }
            else if (TryGetFirstFloat(floats, out var parsedShininess, "_Shininess"))
            {
                float rawShininess = Sanitize(parsedShininess, 0.5f);
                float exponent = rawShininess <= 1f
                    ? Math.Clamp(rawShininess, 0.03f, 1f) * 128f
                    : Math.Clamp(rawShininess, 1f, 128f);
                roughness = Clamp01(1f - MathF.Sqrt(exponent / 128f));
                smoothness = Clamp01(1f - roughness);
                hasExplicitPbrScalar = true;
            }
            else if (IsLegacyDiffuseMatteShaderName(shaderName))
            {
                roughness = 1f;
                smoothness = 0f;
            }
            else if (subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass)
            {
                roughness = 0.08f;
                smoothness = 0.92f;
            }
            else if (subFamily == ShaderPreviewSubFamily.HdrpFabric)
            {
                roughness = 0.85f;
                smoothness = 0.15f;
            }
            else if (subFamily == ShaderPreviewSubFamily.HdrpHair)
            {
                roughness = 0.38f;
                smoothness = 0.62f;
            }

            if (isWaterMaterial && baseColorSlot == null && roughness > 0.22f)
            {
                roughness = 0.22f;
                smoothness = 0.78f;
            }

            MaterialPbrTextureSlot? maskSlot = null;
            MaterialPbrTextureSlot? specularSlot = null;
            MaskMapPackingKind maskPacking = MaskMapPackingKind.None;

            if (!isUnlit)
            {
                if (workflow == MaterialPbrWorkflow.HdrpMaskMap)
                {
                    maskSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, HdrpMaskTexSlots, MaskMapPackingKind.HdrpMaskMapRgba, consumedSlotNames);
                    if (maskSlot != null)
                    {
                        maskPacking = MaskMapPackingKind.HdrpMaskMapRgba;
                        preserved.Add($"hdrpMaskMap({maskSlot.PropertyName}:R=Metallic,G=AO,A=Smoothness)");
                    }
                    else
                    {
                        // Also accept standard metallic/roughness aliases on HDRP custom variants
                        maskSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, MetallicGlossTexSlots, MaskMapPackingKind.UnityMetallicAlphaSmoothness, consumedSlotNames);
                        if (maskSlot != null)
                        {
                            maskPacking = MaskMapPackingKind.UnityMetallicAlphaSmoothness;
                            preserved.Add($"metallicSmoothnessMap({maskSlot.PropertyName})");
                        }
                    }
                }
                else if (workflow == MaterialPbrWorkflow.SpecularGlossiness)
                {
                    metallic = 0f;
                    specularSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, SpecularGlossTexSlots, MaskMapPackingKind.SpecularAlphaSmoothness, consumedSlotNames);
                    if (specularSlot != null)
                    {
                        maskSlot = specularSlot;
                        maskPacking = MaskMapPackingKind.SpecularAlphaSmoothness;
                        if (!hasExplicitSpecColor)
                        {
                            specularColor = SysVec3.One;
                        }
                        preserved.Add($"specularGlossMap({specularSlot.PropertyName})");
                    }
                    else
                    {
                        preserved.Add("specularColor");
                    }
                }
                else
                {
                    // Metallic-Roughness / Toon / ShaderGraph / Custom PBR
                    if (subFamily == ShaderPreviewSubFamily.BuiltInStandardRoughness)
                    {
                        // Unity Standard (Roughness setup) binds Roughness in _SpecGlossMap and Metallic in _MetallicGlossMap
                        var roughSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, new[] { "_SpecGlossMap", "_RoughnessMap" }, MaskMapPackingKind.SeparateRoughness, consumedSlotNames);
                        var metalSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, MetallicGlossTexSlots, MaskMapPackingKind.SeparateMetallic, consumedSlotNames);
                        if (roughSlot != null)
                        {
                            maskSlot = roughSlot;
                            maskPacking = MaskMapPackingKind.SeparateRoughness;
                            preserved.Add($"roughnessMap({roughSlot.PropertyName})");
                        }
                        else if (metalSlot != null)
                        {
                            maskSlot = metalSlot;
                            maskPacking = MaskMapPackingKind.SeparateMetallic;
                            preserved.Add($"metallicMap({metalSlot.PropertyName})");
                        }
                    }
                    else
                    {
                        maskSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, MetallicGlossTexSlots, MaskMapPackingKind.UnityMetallicAlphaSmoothness, consumedSlotNames);
                        if (maskSlot != null)
                        {
                            if (string.Equals(maskSlot.PropertyName, "_MetallicMap", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(maskSlot.PropertyName, "_MetalnessMap", StringComparison.OrdinalIgnoreCase))
                            {
                                maskPacking = MaskMapPackingKind.SeparateMetallic;
                                maskSlot = new MaterialPbrTextureSlot
                                {
                                    PropertyName = maskSlot.PropertyName,
                                    Scale = maskSlot.Scale,
                                    Offset = maskSlot.Offset,
                                    Packing = maskPacking,
                                    HasAssignedTexture = maskSlot.HasAssignedTexture,
                                    TextureName = maskSlot.TextureName
                                };
                                preserved.Add($"metallicMap({maskSlot.PropertyName})");
                            }
                            else
                            {
                                maskPacking = MaskMapPackingKind.UnityMetallicAlphaSmoothness;
                                preserved.Add($"metallicSmoothnessMap({maskSlot.PropertyName})");
                            }
                        }
                        else
                        {
                            var roughSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, RoughnessTexSlots, MaskMapPackingKind.SeparateRoughness, consumedSlotNames);
                            if (roughSlot != null)
                            {
                                bool isSmoothnessMap = roughSlot.PropertyName.Contains("smooth", StringComparison.OrdinalIgnoreCase)
                                    || roughSlot.PropertyName.Contains("gloss", StringComparison.OrdinalIgnoreCase);
                                maskPacking = MaskMapPackingKind.SeparateRoughness;
                                maskSlot = new MaterialPbrTextureSlot
                                {
                                    PropertyName = roughSlot.PropertyName,
                                    Scale = roughSlot.Scale,
                                    Offset = roughSlot.Offset,
                                    Packing = maskPacking,
                                    IsInvertedSmoothness = isSmoothnessMap,
                                    HasAssignedTexture = roughSlot.HasAssignedTexture,
                                    TextureName = roughSlot.TextureName
                                };
                                preserved.Add(isSmoothnessMap ? $"smoothnessMap({roughSlot.PropertyName})" : $"roughnessMap({roughSlot.PropertyName})");
                            }
                        }
                    }
                }

                if (maskSlot == null)
                {
                    if (workflow != MaterialPbrWorkflow.SpecularGlossiness)
                    {
                        preserved.Add("metallicScalar");
                    }
                    preserved.Add("smoothnessScalar");
                }
            }

            // Resolve Occlusion
            MaterialPbrTextureSlot? occlusionSlot = null;
            float occlusionStrength = 1f;
            if (!isUnlit)
            {
                occlusionSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, OcclusionTexSlots, MaskMapPackingKind.None, consumedSlotNames, shaderMetadata);
                if (occlusionSlot == null && shaderMetadata != null)
                {
                    occlusionSlot = FindFirstAssignedSlotBySemanticRole(texEnvs, resolvedTextures, shaderMetadata, ShaderTextureSemanticRole.Occlusion, MaskMapPackingKind.None, consumedSlotNames);
                }
                if (TryGetFirstFloat(floats, out var parsedOcc, "_OcclusionStrength", "_AOStrength", "_AmbientOcclusion"))
                {
                    occlusionStrength = Clamp01(parsedOcc);
                }
                if (occlusionSlot != null)
                {
                    preserved.Add($"occlusionMap({occlusionSlot.PropertyName})");
                }
            }

            // Resolve Emission (supports unbounded HDR intensities)
            MaterialPbrTextureSlot? emissionSlot = FindFirstAssignedTextureSlot(texEnvs, resolvedTextures, EmissionTexSlots, MaskMapPackingKind.None, consumedSlotNames, shaderMetadata, rejectNormalMapAssets: true);
            if (emissionSlot == null && shaderMetadata != null)
            {
                emissionSlot = FindFirstAssignedSlotBySemanticRole(texEnvs, resolvedTextures, shaderMetadata, ShaderTextureSemanticRole.Emission, MaskMapPackingKind.None, consumedSlotNames, rejectNormalMapAssets: true);
            }
            SysVec3 emissionColor = SysVec3.Zero;
            float emissiveExposureWeight = TryGetFirstFloat(floats, out var rawExpWeight, "_EmissiveExposureWeight")
                ? Clamp01(rawExpWeight)
                : 1f;
            bool hasEmissionKeyword = keywords.Contains("_EMISSION") || keywords.Contains("_EMISSIVE_COLOR_MAP");
            bool hasUseEmissiveIntensity = floats.TryGetValue("_UseEmissiveIntensity", out var useEmissiveIntensityVal);
            bool useEmissiveIntensity = hasUseEmissiveIntensity && useEmissiveIntensityVal >= 0.5f;
            string[] emissionColorOrder = isHdrp && hasUseEmissiveIntensity
                ? (useEmissiveIntensity
                    ? new[] { "_EmissiveColorLDR", "_EmissiveColor", "_EmissionColor", "_GlowColor" }
                    : new[] { "_EmissiveColor", "_EmissionColor", "_EmissiveColorLDR", "_GlowColor" })
                : new[] { "_EmissiveColor", "_EmissionColor", "_EmissiveColorLDR", "_GlowColor" };
            if (TryGetFirstColor(colors, emissionColorOrder, out var rawEmission, out var emPropName))
            {
                bool isSrgbLdrEmission = string.Equals(emPropName, "_EmissiveColorLDR", StringComparison.OrdinalIgnoreCase);
                float rawR = Math.Max(0f, Sanitize(rawEmission.R, 0f));
                float rawG = Math.Max(0f, Sanitize(rawEmission.G, 0f));
                float rawB = Math.Max(0f, Sanitize(rawEmission.B, 0f));
                var candidate = isSrgbLdrEmission
                    ? new SysVec3(SrgbToLinearChannel(rawR), SrgbToLinearChannel(rawG), SrgbToLinearChannel(rawB))
                    : new SysVec3(rawR, rawG, rawB);

                if (isHdrp
                    && isSrgbLdrEmission
                    && (!hasUseEmissiveIntensity || useEmissiveIntensity)
                    && TryGetFirstFloat(floats, out var hdrpIntensity, "_EmissiveIntensity")
                    && hdrpIntensity > 0f)
                {
                    candidate *= MathF.Max(0f, Sanitize(hdrpIntensity, 1f));
                }
                else if (TryGetFirstFloat(floats, out var emIntensity, "_EmissionIntensity", "_EmissionStrength") && emIntensity > 0f)
                {
                    candidate *= MathF.Max(0f, Sanitize(emIntensity, 1f));
                }

                if (candidate.LengthSquared() > 1e-6f)
                {
                    emissionColor = candidate;
                    hasExplicitPbrScalar = true;
                }
            }

            if (emissionSlot != null && emissionColor.LengthSquared() <= 1e-6f && (hasEmissionKeyword || isHdrp))
            {
                emissionColor = SysVec3.One;
            }

            if (emissionSlot != null && emissionColor.LengthSquared() > 1e-6f)
            {
                preserved.Add($"emissionMap({emissionSlot.PropertyName})");
            }
            else if (emissionColor.LengthSquared() > 1e-6f)
            {
                preserved.Add("emissionColor");
            }

            // Resolve ClearCoat (URP Complex Lit & HDRP Lit / StackLit)
            float clearCoat = 0f;
            float clearCoatRoughness = 0.15f;
            if (!isUnlit)
            {
                bool supportsClearCoat = subFamily is ShaderPreviewSubFamily.UrpComplexLit
                        or ShaderPreviewSubFamily.HdrpLit
                        or ShaderPreviewSubFamily.HdrpLitTessellation
                        or ShaderPreviewSubFamily.HdrpLayeredLit
                        or ShaderPreviewSubFamily.HdrpStackLit
                    || keywords.Contains("_CLEARCOAT")
                    || keywords.Contains("_CLEARCOATMAP")
                    || (floats.TryGetValue("_ClearCoat", out var ccGate) && ccGate >= 0.5f);
                bool clearCoatDisabledExplicitly = floats.TryGetValue("_ClearCoat", out var ccToggle) && ccToggle < 0.5f;
                if (supportsClearCoat && !clearCoatDisabledExplicitly)
                {
                    if (TryGetFirstFloat(floats, out var parsedCoat, "_ClearCoatMask", "_CoatMask"))
                    {
                        clearCoat = Clamp01(parsedCoat);
                        if (clearCoat > 0.001f)
                        {
                            hasExplicitPbrScalar = true;
                        }
                    }
                    else if (floats.TryGetValue("_ClearCoat", out var ccVal) && ccVal >= 0.5f)
                    {
                        clearCoat = 1f;
                        hasExplicitPbrScalar = true;
                    }
                }

                if (supportsClearCoat && TryGetFirstFloat(floats, out var ccSmooth, "_ClearCoatSmoothness", "_CoatSmoothness"))
                {
                    clearCoatRoughness = Clamp01(1f - Clamp01(ccSmooth));
                }

                if (clearCoat > 0.001f)
                {
                    preserved.Add("clearCoat");
                }
            }

            // Transmission & IOR (Glass / Water / HDRP Refraction)
            float transmission = 0f;
            float ior = 1.5f;
            if (TryGetFirstFloat(floats, out var parsedIor, "_IOR", "_Ior", "_IndexOfRefraction", "_RefractionIndex"))
            {
                ior = Math.Clamp(Sanitize(parsedIor, 1.5f), 1.0f, 3.0f);
            }
            if (subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass)
            {
                transmission = 0.75f;
                if (!floats.ContainsKey("_IOR") && !floats.ContainsKey("_Ior"))
                {
                    ior = isWaterMaterial ? 1.333f : 1.5f;
                }
            }
            else if (TryGetFirstFloat(floats, out var parsedTrans, "_Transmission", "_TransmissionFactor"))
            {
                transmission = Clamp01(parsedTrans);
            }

            // Resolve AlphaMode & AlphaCutoff
            float alphaCutoff = 0.5f;
            if (TryGetFirstFloat(floats, out var parsedCutoff, "_Cutoff", "_AlphaCutoff", "_ClipThreshold", "_AlphaClipThreshold"))
            {
                alphaCutoff = Clamp01(parsedCutoff);
            }

            bool hasFoliageLeafSlot = baseColorSlot != null && FoliageLeafTextureSlots.Contains(baseColorSlot.PropertyName);
            MaterialPbrAlphaMode alphaMode = ResolveAlphaMode(floats, keywords, tags, renderQueue, baseColor.W, subFamily, isWaterMaterial, hasFoliageLeafSlot);
            if (alphaMode == MaterialPbrAlphaMode.Mask)
            {
                preserved.Add("alphaClip");
            }
            else if (alphaMode == MaterialPbrAlphaMode.Blend)
            {
                preserved.Add("alphaBlend");
            }

            // Resolve DoubleSided
            bool isDoubleSided = shaderCullOff
                || (floats.TryGetValue("_Cull", out var cullVal) && cullVal <= 0.5f)
                || (floats.TryGetValue("_CullMode", out var cullMode) && cullMode <= 0.5f)
                || (floats.TryGetValue("_CullModeForward", out var cullModeFwd) && cullModeFwd <= 0.5f)
                || (floats.TryGetValue("_RenderFace", out var renderFaceVal) && renderFaceVal <= 0.5f)
                || (floats.TryGetValue("_DoubleSidedEnable", out var dsVal) && dsVal >= 0.5f)
                || keywords.Contains("_DOUBLESIDED_ON")
                || subFamily == ShaderPreviewSubFamily.CustomFoliage
                || hasFoliageLeafSlot;

            if (isDoubleSided)
            {
                preserved.Add("doubleSided");
            }

            var hdrpLit = ResolveHdrpLit(
                subFamily, colors, floats, texEnvs, resolvedTextures, keywords, consumedSlotNames,
                ints, isHdrpShaderGraph, effectiveDiffusionProfileHash);

            // Record unmapped assigned texture slots
            foreach (var kv in texEnvs)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || consumedSlotNames.Contains(kv.Key))
                {
                    continue;
                }

                bool hasTex = IsTextureSlotAssigned(kv.Key, kv.Value, resolvedTextures, shaderMetadata, out _);
                if (hasTex && !unmappedSlots.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    unmappedSlots.Add(kv.Key);
                }
            }

            // Record explicit approximations & unsupported features per sub-family
            PopulateDiagnostics(
                subFamily,
                subLabel,
                workflow,
                isFromShaderDefaults,
                declaredTexturePropertyCount,
                floats,
                texEnvs,
                keywords,
                approximated,
                unsupported);

            if (subFamily == ShaderPreviewSubFamily.HdrpLayeredLit && hdrpLit == null)
                unsupported.Add("Multi-layer data requires numbered HDRP layer properties.");

            bool hasAnyResolvedTex = baseColorSlot != null
                || normalSlot != null
                || maskSlot != null
                || occlusionSlot != null
                || emissionSlot != null
                || specularSlot != null;

            bool isKnownSurfaceShader = subFamily != ShaderPreviewSubFamily.Unknown
                && subFamily != ShaderPreviewSubFamily.UtilityHiddenOrPostProcess;

            bool canRenderVisual = isFromShaderDefaults
                ? hasAnySurfaceDefaultProp
                : (hasAnyResolvedTex || hasExplicitBaseColor || hasExplicitPbrScalar || isKnownSurfaceShader);

            string? unavailableReason = canRenderVisual
                ? null
                : "No previewable texture, known surface shader, or PBR surface properties were resolved.";

            return new MaterialPbrSurface
            {
                Reconstructed = reconstructed,
                MaterialName = materialName,
                ShaderName = shaderName,
                ShaderFamily = shaderFamily,
                SubFamily = subFamily,
                SubFamilyLabel = subLabel,
                Workflow = workflow,
                AlphaMode = alphaMode,
                IsUnlit = isUnlit,
                IsDoubleSided = isDoubleSided,
                IsFromShaderDefaults = isFromShaderDefaults,
                CanRenderVisualPreview = canRenderVisual,
                VisualPreviewUnavailableReason = unavailableReason,
                BaseColor = baseColor,
                BaseColorScale = uvScale,
                BaseColorOffset = uvOffset,
                Metallic = metallic,
                Roughness = roughness,
                Smoothness = smoothness,
                MetallicRemapMin = metallicRemapMin,
                MetallicRemapMax = metallicRemapMax,
                SmoothnessRemapMin = smoothnessRemapMin,
                SmoothnessRemapMax = smoothnessRemapMax,
                AoRemapMin = aoRemapMin,
                AoRemapMax = aoRemapMax,
                NormalScale = normalScale,
                OcclusionStrength = occlusionStrength,
                EmissionColor = emissionColor,
                EmissiveExposureWeight = emissiveExposureWeight,
                AlphaCutoff = alphaCutoff,
                ClearCoat = clearCoat,
                HdrpLit = hdrpLit,
                ClearCoatRoughness = clearCoatRoughness,
                SpecularColor = specularColor,
                Transmission = transmission,
                Ior = ior,
                MaskPacking = maskPacking,
                BaseColorSlot = baseColorSlot,
                NormalSlot = normalSlot,
                MetallicRoughnessOrMaskSlot = maskSlot,
                OcclusionSlot = occlusionSlot,
                EmissionSlot = emissionSlot,
                SpecularSlot = specularSlot,
                PreservedVisualChannels = preserved,
                ApproximatedFeatures = approximated,
                UnsupportedFeatures = unsupported,
                UnmappedTextureSlots = unmappedSlots,
                Composite = composite ?? ShaderCompositeClassification.None
            };
        }

        private static void PopulateDiagnostics(
            ShaderPreviewSubFamily subFamily,
            string subLabel,
            MaterialPbrWorkflow workflow,
            bool isFromShaderDefaults,
            int declaredTexturePropertyCount,
            Dictionary<string, float> floats,
            Dictionary<string, UnityTexEnv> texEnvs,
            HashSet<string> keywords,
            List<string> approximated,
            List<string> unsupported)
        {
            if (isFromShaderDefaults)
            {
                approximated.Add(declaredTexturePropertyCount > 0
                    ? $"Rendered from shader default properties ({declaredTexturePropertyCount} texture slots unbound without a Material)."
                    : "Rendered from shader default properties (no Material instance).");
            }

            switch (subFamily)
            {
                case ShaderPreviewSubFamily.UrpLit:
                    approximated.Add(workflow == MaterialPbrWorkflow.SpecularGlossiness
                        ? "URP Lit (Specular workflow) approximated with Cook-Torrance specular-roughness PBR."
                        : "URP Lit approximated with cross-platform Cook-Torrance GGX PBR.");
                    break;
                case ShaderPreviewSubFamily.UrpSimpleLit:
                    approximated.Add("URP Simple Lit Blinn-Phong shading approximated with specular-roughness PBR.");
                    break;
                case ShaderPreviewSubFamily.UrpComplexLit:
                    approximated.Add("URP Complex Lit approximated with Cook-Torrance GGX PBR and clearcoat lobe.");
                    break;
                case ShaderPreviewSubFamily.UrpUnlit:
                    approximated.Add($"{subLabel} rendered in unlit mode (lighting bypassed).");
                    break;
                case ShaderPreviewSubFamily.UrpParticlesUnlit:
                    approximated.Add($"{subLabel} rendered in unlit mode; particle soft-fade, flipbook blending, distortion, and color modes are not simulated.");
                    unsupported.Add("Particle flipbook / soft-particle depth fade / distortion / color modes");
                    break;
                case ShaderPreviewSubFamily.UrpBakedLit:
                    approximated.Add("URP Baked Lit treated as baked-only unlit shading (studio directional lights bypassed).");
                    break;
                case ShaderPreviewSubFamily.UrpParticlesLit:
                case ShaderPreviewSubFamily.UrpParticlesSimpleLit:
                    approximated.Add($"{subLabel} approximated with Cook-Torrance PBR; particle soft-fade, flipbook blending, distortion, and color modes are not simulated.");
                    unsupported.Add("Particle flipbook / soft-particle depth fade / distortion / color modes");
                    break;
                case ShaderPreviewSubFamily.UrpDecal:
                    approximated.Add("URP Decal primary albedo/normal/mask channels rendered without screen-space/DBuffer projection.");
                    unsupported.Add("Deferred / DBuffer / screen-space decal projection");
                    break;
                case ShaderPreviewSubFamily.UrpSprite2D:
                    approximated.Add($"{subLabel} approximated without 2D Light2D / shadow caster pipeline.");
                    break;
                case ShaderPreviewSubFamily.UrpTerrainLit:
                    approximated.Add("URP Terrain Lit approximated using primary splat layer only.");
                    unsupported.Add("Multi-splat terrain blending");
                    break;
                case ShaderPreviewSubFamily.UrpAutodeskInteractive:
                case ShaderPreviewSubFamily.UrpOther:
                    approximated.Add($"{subLabel} approximated with Cook-Torrance GGX PBR.");
                    break;

                case ShaderPreviewSubFamily.HdrpLit:
                    approximated.Add("HDRP Lit approximated with Cook-Torrance GGX PBR and RGBA _MaskMap unpacking (R=Metallic, G=AO, A=Smoothness).");
                    break;
                case ShaderPreviewSubFamily.HdrpLitTessellation:
                    approximated.Add("HDRP LitTessellation surface channels approximated with Cook-Torrance GGX PBR.");
                    unsupported.Add("Hardware tessellation & vertex displacement");
                    break;
                case ShaderPreviewSubFamily.HdrpUnlit:
                    approximated.Add("HDRP Unlit rendered in unlit mode (lighting bypassed).");
                    break;
                case ShaderPreviewSubFamily.HdrpLayeredLit:
                    approximated.Add("HDRP LayeredLit supports up to four layers, height blending, main layer color and normal influence, and planar or triplanar mapping.");
                    break;
                case ShaderPreviewSubFamily.HdrpDecal:
                    approximated.Add("HDRP Decal primary albedo/normal/mask channels rendered on preview sphere.");
                    unsupported.Add("Deferred screen-space decal projection");
                    break;
                case ShaderPreviewSubFamily.HdrpHair:
                    approximated.Add("HDRP Hair primary albedo and roughness approximated with Cook-Torrance PBR.");
                    unsupported.Add("Marschner / Kajiya-Kay anisotropic hair strand shading");
                    break;
                case ShaderPreviewSubFamily.HdrpFabric:
                    approximated.Add("HDRP Fabric primary albedo and roughness approximated with matte Cook-Torrance PBR.");
                    unsupported.Add("Fabric cotton-wool / silk sheen BRDF");
                    break;
                case ShaderPreviewSubFamily.HdrpEye:
                    approximated.Add("HDRP Eye primary surface channels approximated with glossy PBR.");
                    unsupported.Add("Cornea refraction & iris caustic parallax");
                    break;
                case ShaderPreviewSubFamily.HdrpStackLit:
                    approximated.Add("HDRP StackLit primary PBR and coat mask approximated with single-lobe GGX + clearcoat.");
                    unsupported.Add("Dual-lobe specular, anisotropy, and iridescence stack");
                    break;
                case ShaderPreviewSubFamily.HdrpTerrainLit:
                    approximated.Add("HDRP Terrain Lit surface channels approximated with Cook-Torrance GGX PBR.");
                    unsupported.Add("Multi-layer terrain splatting");
                    break;
                case ShaderPreviewSubFamily.HdrpAxF:
                    approximated.Add("HDRP AxF measured SVBRDF primary channels approximated with Cook-Torrance GGX + clearcoat.");
                    unsupported.Add("Full BTF / car-paint flake BRDF");
                    break;
                case ShaderPreviewSubFamily.HdrpOther:
                    approximated.Add("HDRP shader approximated with Cook-Torrance GGX PBR.");
                    break;

                case ShaderPreviewSubFamily.ShaderGraph:
                    approximated.Add("Shader Graph node graph approximated from serialized PBR material properties.");
                    unsupported.Add("Custom Shader Graph HLSL node math & vertex animation");
                    break;

                case ShaderPreviewSubFamily.CustomToon:
                    approximated.Add("Toon / NPR shader approximated with stepped diffuse lighting and PBR highlights.");
                    unsupported.Add("Custom toon ramp LUTs, matcap reflections, and inverted-hull outlines");
                    break;

                case ShaderPreviewSubFamily.CustomWaterOrGlass:
                    approximated.Add("Water / glass shader approximated as smooth translucent PBR with Fresnel reflection.");
                    unsupported.Add("Screen-space refraction, depth absorption, and animated wave displacement");
                    break;

                case ShaderPreviewSubFamily.CustomFoliage:
                    approximated.Add("Foliage shader approximated with double-sided PBR and alpha cutout/blending.");
                    unsupported.Add("Wind vertex displacement and leaf translucency transmission");
                    break;

                case ShaderPreviewSubFamily.CustomPbr:
                    approximated.Add("Custom shader programs are not executed directly; resolved PBR properties approximated with Cook-Torrance GGX.");
                    unsupported.Add("Custom HLSL/CG shader logic");
                    break;

                case ShaderPreviewSubFamily.BuiltInStandardSpecular:
                    approximated.Add("Built-in Standard (Specular setup) rendered with specular-roughness approximation.");
                    break;
            }

            if ((floats.TryGetValue("_SmoothnessTextureChannel", out var smCh) && smCh >= 0.5f)
                || (floats.TryGetValue("_SmoothnessSource", out var smSrc) && smSrc >= 0.5f)
                || (floats.TryGetValue("_GlossinessSource", out var glSrc) && glSrc >= 0.5f))
            {
                approximated.Add("Smoothness source set to Albedo Alpha; preview uses scalar/mask smoothness.");
            }

            bool handlesHdrpLitSurface = subFamily is ShaderPreviewSubFamily.HdrpLit
                or ShaderPreviewSubFamily.HdrpLitTessellation
                or ShaderPreviewSubFamily.HdrpLayeredLit;

            if (floats.ContainsKey("_DiffusionProfileHash")
                || texEnvs.ContainsKey("_SubsurfaceMaskMap")
                || keywords.Contains("_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"))
            {
                unsupported.Add("Subsurface scattering (HDRP Diffusion Profile)");
            }

            if (texEnvs.ContainsKey("_HeightMap")
                || texEnvs.ContainsKey("_ParallaxMap")
                || keywords.Contains("_HEIGHTMAP")
                || keywords.Contains("_PARALLAXMAP"))
            {
                unsupported.Add("Parallax / height-map displacement");
            }

            if (texEnvs.ContainsKey("_DetailAlbedoMap")
                || texEnvs.ContainsKey("_DetailNormalMap")
                || (!handlesHdrpLitSurface && texEnvs.ContainsKey("_DetailMap")))
            {
                unsupported.Add("Secondary detail map blending");
            }
        }

        private static MaterialPbrAlphaMode ResolveAlphaMode(
            Dictionary<string, float> floats,
            HashSet<string> keywords,
            Dictionary<string, string> tags,
            int renderQueue,
            float baseColorAlpha,
            ShaderPreviewSubFamily subFamily,
            bool isWaterMaterial = false,
            bool hasFoliageLeafSlot = false)
        {
            if (floats.TryGetValue("_Mode", out var stdMode))
            {
                int modeInt = (int)MathF.Round(stdMode);
                if (modeInt == 1) return MaterialPbrAlphaMode.Mask;
                if (modeInt >= 2) return MaterialPbrAlphaMode.Blend;
            }

            bool hdrpTransparent = floats.TryGetValue("_SurfaceType", out var hdrpSurface) && hdrpSurface >= 0.5f;
            bool urpTransparent = floats.TryGetValue("_Surface", out var urpSurface) && urpSurface >= 0.5f;
            bool hasClipThreshold = (floats.TryGetValue("_ClipThreshold", out var clipThresh) && float.IsFinite(clipThresh) && clipThresh > 0.001f && clipThresh < 0.999f)
                || (floats.TryGetValue("_AlphaClipThreshold", out var alphaClipThresh) && float.IsFinite(alphaClipThresh) && alphaClipThresh > 0.001f && alphaClipThresh < 0.999f);
            bool alphaClip = (floats.TryGetValue("_AlphaClip", out var urpClip) && urpClip >= 0.5f)
                || (floats.TryGetValue("_AlphaCutoffEnable", out var hdrpClip) && hdrpClip >= 0.5f)
                || keywords.Contains("_ALPHATEST_ON")
                || hasClipThreshold
                || hasFoliageLeafSlot;

            if (hdrpTransparent || urpTransparent
                || keywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                || keywords.Contains("_ALPHABLEND_ON")
                || keywords.Contains("_ALPHAPREMULTIPLY_ON"))
            {
                return MaterialPbrAlphaMode.Blend;
            }

            if (alphaClip)
            {
                return MaterialPbrAlphaMode.Mask;
            }

            if (tags.TryGetValue("RenderType", out var renderType))
            {
                if (string.Equals(renderType, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                {
                    return MaterialPbrAlphaMode.Mask;
                }
                if (string.Equals(renderType, "Transparent", StringComparison.OrdinalIgnoreCase))
                {
                    return MaterialPbrAlphaMode.Blend;
                }
            }

            if (renderQueue >= 2900)
            {
                return MaterialPbrAlphaMode.Blend;
            }
            if (renderQueue >= 2450 && renderQueue < 2900)
            {
                return MaterialPbrAlphaMode.Mask;
            }

            if (subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass && (baseColorAlpha < 0.99f || isWaterMaterial))
            {
                return MaterialPbrAlphaMode.Blend;
            }

            return MaterialPbrAlphaMode.Opaque;
        }

        private static bool TryResolveBaseColorWithMetadata(
            Dictionary<string, Color> colors,
            string[] candidateOrder,
            ShaderPropertyMetadata? shaderMetadata,
            out Color result,
            out string matchedPropertyName)
        {
            if (shaderMetadata != null && shaderMetadata.HasDeclaredProperties)
            {
                var declaredMain = shaderMetadata.DeclaredMainColorProperty;
                if (!string.IsNullOrWhiteSpace(declaredMain))
                {
                    if (colors.TryGetValue(declaredMain, out result))
                    {
                        matchedPropertyName = declaredMain;
                        return true;
                    }

                    // If the shader declares its own main color (e.g. Shader Graph Color_XXXX "ALBEDO COLOR")
                    // and does NOT declare any standard _Color/_BaseColor in candidateOrder, prefer its declared
                    // default over stale undeclared _Color left in m_SavedProperties.
                    bool declaresAnyStandard = false;
                    for (int i = 0; i < candidateOrder.Length; i++)
                    {
                        if (shaderMetadata.ContainsDeclaredProperty(candidateOrder[i]))
                        {
                            declaresAnyStandard = true;
                            break;
                        }
                    }

                    if (!declaresAnyStandard && shaderMetadata.DeclaredMainColorDescriptor?.DefaultColor is Color defColor)
                    {
                        result = defColor;
                        matchedPropertyName = declaredMain;
                        return true;
                    }
                }

                // Prefer shader-declared standard base colors before stale undeclared properties
                for (int i = 0; i < candidateOrder.Length; i++)
                {
                    var key = candidateOrder[i];
                    if (shaderMetadata.ContainsDeclaredProperty(key) && colors.TryGetValue(key, out result))
                    {
                        matchedPropertyName = key;
                        return true;
                    }
                }
            }

            return TryGetFirstColor(colors, candidateOrder, out result, out matchedPropertyName);
        }

        private static MaterialPbrTextureSlot? FindFirstAssignedSlotBySemanticRole(
            Dictionary<string, UnityTexEnv> texEnvs,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures,
            ShaderPropertyMetadata shaderMetadata,
            ShaderTextureSemanticRole role,
            MaskMapPackingKind packing,
            HashSet<string> consumedSlotNames,
            bool rejectNormalMapAssets = false)
        {
            var props = shaderMetadata.Properties;
            for (int i = 0; i < props.Count; i++)
            {
                var prop = props[i];
                if (prop.Type != SerializedPropertyType.Texture
                    || prop.IsNonModifiableTexture
                    || prop.IsNon2DTexture
                    || prop.InferredTextureRole != role
                    || consumedSlotNames.Contains(prop.Name))
                {
                    continue;
                }

                if (!texEnvs.TryGetValue(prop.Name, out var env) || env == null)
                {
                    continue;
                }

                if (!IsTextureSlotAssigned(prop.Name, env, resolvedTextures, shaderMetadata, out var texName))
                {
                    continue;
                }

                if (rejectNormalMapAssets && ModelConverter.IsLikelyNormalMapTextureAssetName(texName))
                {
                    continue;
                }

                consumedSlotNames.Add(prop.Name);
                return CreateSlot(prop.Name, env, packing, texName);
            }

            return null;
        }

        private static MaterialPbrTextureSlot? FindFirstAssignedTextureSlot(
            Dictionary<string, UnityTexEnv> texEnvs,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures,
            string[] candidates,
            MaskMapPackingKind packing,
            HashSet<string> consumedSlotNames,
            ShaderPropertyMetadata? shaderMetadata = null,
            bool isDiffuseCandidate = false,
            bool rejectNormalMapAssets = false)
        {
            // When shader metadata is available, try shader-declared slots first so stale undeclared properties
            // left in m_SavedProperties do not shadow active properties.
            int passes = shaderMetadata is { HasDeclaredProperties: true } ? 2 : 1;
            for (int pass = 0; pass < passes; pass++)
            {
                bool requireDeclared = passes == 2 && pass == 0;
                foreach (var candidate in candidates)
                {
                    if (requireDeclared && !shaderMetadata!.ContainsDeclaredProperty(candidate))
                    {
                        continue;
                    }
                    if (!texEnvs.TryGetValue(candidate, out var env) || env == null)
                    {
                        continue;
                    }
                    if (shaderMetadata != null && shaderMetadata.IsNonModifiableTexture(candidate))
                    {
                        continue;
                    }
                    if (!IsTextureSlotAssigned(candidate, env, resolvedTextures, shaderMetadata, out var texName))
                    {
                        continue;
                    }
                    if (rejectNormalMapAssets && ModelConverter.IsLikelyNormalMapTextureAssetName(texName))
                    {
                        continue;
                    }
                    if (isDiffuseCandidate
                        && IsGenericTextureSlotName(candidate)
                        && ModelConverter.IsLikelyNonDiffuseTextureAssetName(texName))
                    {
                        continue;
                    }

                    consumedSlotNames.Add(candidate);
                    return CreateSlot(candidate, env, packing, texName);
                }
            }

            return null;
        }

        private static bool IsGenericTextureSlotName(string slotName) =>
            string.Equals(slotName, "_Texture", StringComparison.OrdinalIgnoreCase)
            || string.Equals(slotName, "texture", StringComparison.OrdinalIgnoreCase)
            || string.Equals(slotName, "_Tex", StringComparison.OrdinalIgnoreCase);

        private static MaterialPbrTextureSlot? FindFirstFallbackDiffuseSlot(
            Dictionary<string, UnityTexEnv> texEnvs,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures,
            HashSet<string> consumedSlotNames,
            ShaderPropertyMetadata? shaderMetadata = null)
        {
            int passes = shaderMetadata is { HasDeclaredProperties: true } ? 2 : 1;
            for (int pass = 0; pass < passes; pass++)
            {
                bool requireDeclared = passes == 2 && pass == 0;
                foreach (var kv in texEnvs)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)
                        || consumedSlotNames.Contains(kv.Key)
                        || NonDiffuseAuxiliarySlots.Contains(kv.Key)
                        || ShaderPropertyMetadata.IsGeneratedInternalPropertyName(kv.Key)
                        || IsLikelyAuxiliaryFallbackSlotName(kv.Key))
                    {
                        continue;
                    }

                    if (requireDeclared && !shaderMetadata!.ContainsDeclaredProperty(kv.Key))
                    {
                        continue;
                    }

                    if (shaderMetadata != null)
                    {
                        if (shaderMetadata.IsNonModifiableTexture(kv.Key) || shaderMetadata.IsNon2DTexture(kv.Key))
                        {
                            continue;
                        }

                        var role = shaderMetadata.GetTextureRole(kv.Key);
                        if (role != ShaderTextureSemanticRole.Unknown && role != ShaderTextureSemanticRole.Albedo)
                        {
                            continue;
                        }
                    }

                    if (!IsTextureSlotAssigned(kv.Key, kv.Value, resolvedTextures, shaderMetadata, out var texName))
                    {
                        continue;
                    }

                    if (ModelConverter.IsLikelyNonDiffuseTextureAssetName(texName))
                    {
                        continue;
                    }

                    consumedSlotNames.Add(kv.Key);
                    return CreateSlot(kv.Key, kv.Value, MaskMapPackingKind.None, texName);
                }
            }

            return null;
        }

        private static bool IsLikelyAuxiliaryFallbackSlotName(string propertyName)
        {
            // Never run short substring matching on random 32-hex Shader Graph GUID names (e.g. Texture2D_125fd48c...)
            if (ShaderPropertyMetadata.IsShaderGraphGuidPropertyName(propertyName))
            {
                return false;
            }

            return propertyName.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("_Nrm", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Mask", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Palette", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("SectionMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Emission", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Emissive", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Glow", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Occlusion", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("_AO", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("AOMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Spec", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Rough", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Smooth", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Gloss", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Parallax", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Disp", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Distort", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Noise", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Flow", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Dissolve", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Wind", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Cube", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Refl", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Env", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Lut", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Matcap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Shade", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("LightMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Caustic", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Foam", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Depth", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Opaque", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Detail", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Sdf", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Curvature", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Thickness", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Cavity", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasAssignedSlot(
            Dictionary<string, UnityTexEnv> texEnvs,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures,
            string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                if (texEnvs.TryGetValue(candidate, out var env)
                    && env != null
                    && IsTextureSlotAssigned(candidate, env, resolvedTextures))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsTextureSlotAssigned(
            string slotName,
            UnityTexEnv? env,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures)
            => IsTextureSlotAssigned(slotName, env, resolvedTextures, null, out _);

        private static bool IsTextureSlotAssigned(
            string slotName,
            UnityTexEnv? env,
            IReadOnlyDictionary<string, Texture2D?>? resolvedTextures,
            ShaderPropertyMetadata? shaderMetadata,
            out string? textureName)
        {
            textureName = null;
            if (shaderMetadata != null && shaderMetadata.IsNon2DTexture(slotName))
            {
                return false;
            }

            if (resolvedTextures != null)
            {
                if (TryLookupResolvedTexture(resolvedTextures, slotName, out var tex) && tex != null)
                {
                    textureName = tex.m_Name;
                    return true;
                }
                return false;
            }

            if (env?.m_Texture != null && !env.m_Texture.IsNull)
            {
                if (TryGetPPtrSafe<Texture>(env.m_Texture, out var anyTex) && anyTex != null)
                {
                    if (anyTex is Texture2D directTex)
                    {
                        textureName = directTex.m_Name;
                        return true;
                    }

                    // Reject Cubemap, RenderTexture, Texture3D, Texture2DArray for 2D PBR slots.
                    return false;
                }

                return true;
            }

            return false;
        }

        private static bool TryGetPPtrSafe<T>(PPtr<T>? ptr, out T? result) where T : Object
        {
            result = null;
            if (ptr == null || ptr.IsNull)
            {
                return false;
            }

            if (!ptr.TryGetAssetsFile(out var sourceFile) || sourceFile == null)
            {
                return false;
            }

            if (ptr.TryGet(out var resolved) && resolved != null)
            {
                result = resolved;
                return true;
            }

            return false;
        }

        private static bool TryGetPPtrSafe<T, T2>(PPtr<T>? ptr, out T2? result)
            where T : Object
            where T2 : Object
        {
            result = null;
            if (ptr == null || ptr.IsNull)
            {
                return false;
            }

            if (!ptr.TryGetAssetsFile(out var sourceFile) || sourceFile == null)
            {
                return false;
            }

            if (ptr.TryGet<T2>(out var resolved) && resolved != null)
            {
                result = resolved;
                return true;
            }

            return false;
        }

        private static bool TryLookupResolvedTexture(
            IReadOnlyDictionary<string, Texture2D?> resolvedTextures,
            string slotName,
            out Texture2D? texture)
        {
            if (resolvedTextures.TryGetValue(slotName, out texture))
            {
                return true;
            }

            foreach (var kv in resolvedTextures)
            {
                if (string.Equals(kv.Key, slotName, StringComparison.OrdinalIgnoreCase))
                {
                    texture = kv.Value;
                    return true;
                }
            }

            texture = null;
            return false;
        }

        private static MaterialPbrTextureSlot CreateSlot(
            string propertyName,
            UnityTexEnv env,
            MaskMapPackingKind packing,
            string? textureName)
        {
            float sx = Sanitize(env.m_Scale.X, 1f);
            float sy = Sanitize(env.m_Scale.Y, 1f);
            if (MathF.Abs(sx) < 1e-6f && MathF.Abs(sy) < 1e-6f)
            {
                sx = 1f;
                sy = 1f;
            }

            float ox = Sanitize(env.m_Offset.X, 0f);
            float oy = Sanitize(env.m_Offset.Y, 0f);

            return new MaterialPbrTextureSlot
            {
                PropertyName = propertyName,
                Scale = new SysVec2(sx, sy),
                Offset = new SysVec2(ox, oy),
                Packing = packing,
                HasAssignedTexture = true,
                TextureName = textureName
            };
        }

        private static bool ResolveShaderCullOffFromMaterial(Material mat)
        {
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                if (TryGetPPtrSafe(current.m_Shader, out var shader) && shader != null)
                {
                    var subShaders = shader.m_ParsedForm?.m_SubShaders;
                    if (subShaders != null && subShaders.Length > 0 && subShaders[0]?.m_Passes is { Length: > 0 } passes)
                    {
                        SerializedPass? primaryPass = null;
                        for (int i = 0; i < passes.Length; i++)
                        {
                            var pass = passes[i];
                            if (pass?.m_State?.culling == null) continue;
                            var passName = pass.m_Name ?? string.Empty;
                            if (passName.Contains("Shadow", StringComparison.OrdinalIgnoreCase)
                                || passName.Contains("Depth", StringComparison.OrdinalIgnoreCase)
                                || passName.Contains("Meta", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            primaryPass = pass;
                            break;
                        }
                        primaryPass ??= passes[0];
                        var culling = primaryPass?.m_State?.culling;
                        // Only honor fixed ShaderLab `Cull Off` (culling.name empty and val == 0);
                        // property-driven `Cull [_Cull]` is handled via material floats/ints.
                        if (culling != null && string.IsNullOrEmpty(culling.name) && culling.val <= 0.5f)
                        {
                            return true;
                        }
                    }
                    return false;
                }

                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else
                {
                    break;
                }
            }
            return false;
        }

        public static string? GetDeclaredMainTexture(Material? material) =>
            material == null ? null : GetDeclaredMainTexture(ResolveMaterialShader(material));

        public static string? GetDeclaredMainTexture(Shader? shader) =>
            ShaderPropertyMetadata.GetOrCreate(shader)?.DeclaredMainTextureProperty;

        private static Shader? ResolveMaterialShader(Material mat)
        {
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                if (TryGetPPtrSafe(current.m_Shader, out var shader) && shader != null)
                {
                    return shader;
                }

                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else
                {
                    break;
                }
            }
            return null;
        }

        public static UnityTexEnv MergeTexEnvWithAncestor(UnityTexEnv childEnv, UnityTexEnv ancestorEnv)
        {
            if (childEnv.m_Texture != null && !childEnv.m_Texture.IsNull)
            {
                return childEnv;
            }

            if (ancestorEnv.m_Texture == null || ancestorEnv.m_Texture.IsNull)
            {
                return childEnv;
            }

            bool childHasNonDefaultScale = float.IsFinite(childEnv.m_Scale.X) && float.IsFinite(childEnv.m_Scale.Y)
                && MathF.Abs(childEnv.m_Scale.X) > 1e-5f && MathF.Abs(childEnv.m_Scale.Y) > 1e-5f
                && (MathF.Abs(childEnv.m_Scale.X - 1f) > 1e-4f || MathF.Abs(childEnv.m_Scale.Y - 1f) > 1e-4f);
            bool ancestorHasValidScale = float.IsFinite(ancestorEnv.m_Scale.X) && float.IsFinite(ancestorEnv.m_Scale.Y)
                && MathF.Abs(ancestorEnv.m_Scale.X) > 1e-5f && MathF.Abs(ancestorEnv.m_Scale.Y) > 1e-5f;
            bool childHasNonDefaultOffset = float.IsFinite(childEnv.m_Offset.X) && float.IsFinite(childEnv.m_Offset.Y)
                && (MathF.Abs(childEnv.m_Offset.X) > 1e-4f || MathF.Abs(childEnv.m_Offset.Y) > 1e-4f);
            bool ancestorHasValidOffset = float.IsFinite(ancestorEnv.m_Offset.X) && float.IsFinite(ancestorEnv.m_Offset.Y);

            var scale = childHasNonDefaultScale
                ? childEnv.m_Scale
                : (ancestorHasValidScale ? ancestorEnv.m_Scale : childEnv.m_Scale);
            var offset = childHasNonDefaultOffset
                ? childEnv.m_Offset
                : (ancestorHasValidOffset ? ancestorEnv.m_Offset : childEnv.m_Offset);
            return new UnityTexEnv(ancestorEnv.m_Texture, scale, offset);
        }

        private static Dictionary<string, Color> CollectEffectiveColors(Material mat)
        {
            var result = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var arr = current.m_SavedProperties?.m_Colors;
                if (arr != null)
                {
                    foreach (var kv in arr)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return result;
        }

        private static uint? ResolveEffectiveDiffusionProfileHash(Material mat)
        {
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var ints = current.m_SavedProperties?.m_Ints;
                if (ints != null)
                {
                    foreach (var kv in ints)
                    {
                        if (string.Equals(kv.Key, "_DiffusionProfileHash", StringComparison.OrdinalIgnoreCase) && kv.Value != 0)
                        {
                            return unchecked((uint)kv.Value);
                        }
                    }
                }
                var floats = current.m_SavedProperties?.m_Floats;
                if (floats != null)
                {
                    foreach (var kv in floats)
                    {
                        if (string.Equals(kv.Key, "_DiffusionProfileHash", StringComparison.OrdinalIgnoreCase) && float.IsFinite(kv.Value))
                        {
                            return BitConverter.SingleToUInt32Bits(kv.Value);
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return null;
        }

        private static Dictionary<string, int> CollectEffectiveInts(Material mat)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var ints = current.m_SavedProperties?.m_Ints;
                if (ints != null)
                {
                    foreach (var kv in ints)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return result;
        }

        private static Dictionary<string, float> CollectEffectiveFloatsAndInts(Material mat)
        {
            var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var floats = current.m_SavedProperties?.m_Floats;
                if (floats != null)
                {
                    foreach (var kv in floats)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
                var ints = current.m_SavedProperties?.m_Ints;
                if (ints != null)
                {
                    foreach (var kv in ints)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return result;
        }

        public static Dictionary<string, UnityTexEnv> CollectEffectiveTexEnvs(Material mat)
        {
            var result = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var texEnvs = current.m_SavedProperties?.m_TexEnvs;
                if (texEnvs != null)
                {
                    foreach (var kv in texEnvs)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        {
                            if (!result.TryGetValue(kv.Key, out var existing))
                            {
                                result[kv.Key] = kv.Value;
                            }
                            else if (existing.m_Texture == null || existing.m_Texture.IsNull)
                            {
                                result[kv.Key] = MergeTexEnvWithAncestor(existing, kv.Value);
                            }
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return result;
        }

        private static HashSet<string> CollectEffectiveKeywords(Material mat)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                if (current.m_ValidKeywords != null)
                {
                    foreach (var kw in current.m_ValidKeywords)
                    {
                        if (!string.IsNullOrWhiteSpace(kw))
                        {
                            result.Add(kw.Trim());
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return result;
        }

        private static Dictionary<string, string> CollectEffectiveTags(Material mat)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                if (current.stringTagMap != null)
                {
                    foreach (var kv in current.stringTagMap)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return result;
        }

        private static int ResolveEffectiveRenderQueue(Material mat)
        {
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                if (current.m_CustomRenderQueue >= 0)
                {
                    return current.m_CustomRenderQueue;
                }
                if (TryGetPPtrSafe(current.m_Parent, out var parent))
                {
                    current = parent;
                }
                else break;
            }
            return -1;
        }

        internal static bool IsLegacySpecularShaderName(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            return shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                && shaderName.Contains("Specular", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/Bumped Specular", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Specular", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Bumped Specular", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Parallax Specular", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsLegacyDiffuseMatteShaderName(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            if (shaderName.Contains("Specular", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Glossy", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Reflective", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return (shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                    && shaderName.Contains("Diffuse", StringComparison.OrdinalIgnoreCase))
                || string.Equals(shaderName, "Mobile/Diffuse", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Mobile/Bumped Diffuse", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Diffuse", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Bumped Diffuse", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Parallax Diffuse", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetFirstWaterColor(
            Dictionary<string, Color> colors,
            out Color color,
            out string matchedKey)
        {
            if (TryGetFirstColor(colors, BaseColorPropertyOrderWaterPriority, out color, out matchedKey))
            {
                return true;
            }

            foreach (var kv in colors)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    continue;
                }

                bool looksLikeWaterTint = kv.Key.Contains("shallow", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("deep", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("water", StringComparison.OrdinalIgnoreCase);
                if (!looksLikeWaterTint)
                {
                    continue;
                }

                if (kv.Key.Contains("foam", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("caustic", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("spec", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("edge", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("shadow", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("outline", StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains("fog", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                color = kv.Value;
                matchedKey = kv.Key;
                return true;
            }

            return TryGetFirstColor(colors, BaseColorPropertyOrderDefault, out color, out matchedKey);
        }

        private static bool TryGetFirstColor(
            Dictionary<string, Color> colors,
            string[] keys,
            out Color color,
            out string matchedKey)
        {
            foreach (var key in keys)
            {
                if (colors.TryGetValue(key, out color))
                {
                    matchedKey = key;
                    return true;
                }
            }

            color = default;
            matchedKey = string.Empty;
            return false;
        }

        private static bool TryGetFirstFloat(Dictionary<string, float> floats, out float value, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (floats.TryGetValue(key, out value) && float.IsFinite(value))
                {
                    return true;
                }
            }

            value = 0f;
            return false;
        }

        private static bool ContainsAnyToken(string text, params string[] tokens)
        {
            foreach (var token in tokens)
            {
                if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static float Sanitize(float value, float fallback) => float.IsFinite(value) ? value : fallback;

        private static float SrgbToLinearChannel(float c)
        {
            if (c <= 0f) return 0f;
            if (c <= 0.04045f) return c / 12.92f;
            return MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        private static float Clamp01(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
    }
}
