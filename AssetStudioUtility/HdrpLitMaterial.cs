#nullable enable
using System;
using System.Collections.Generic;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio;

public enum HdrpLitFeature : byte { Standard = 1, Anisotropy = 2, Iridescence = 3, Subsurface = 0, Translucent = 5, Layered = 6, SpecularColor = 4 }

public enum HdrpSpecializedSurfaceKind : byte
{
    None = 0,
    Fabric = 1,
    Hair = 2,
    Eye = 3,
    StackLit = 4,
    AxF = 5,
    Unlit = 6,
    ShaderGraph = 7,
    TerrainLit = 8
}

public readonly record struct HdrpLitLayer(
    Vec4 Color, Vec4 ScaleOffset, float Metallic, float Smoothness, float NormalScale,
    Vec4 MetallicSmoothnessRemap, float OcclusionMin, float OcclusionMax,
    int Mapping = 0, float WorldScale = 1, float HeightAmplitude = .02f, float HeightCenter = .5f,
    float InheritColor = 0, float InheritNormal = 0, int ColorMipLevel = 0);

public readonly record struct HdrpLitMap(
    string Property, int Slot, bool Srgb, string AssetId = "", Texture2D? Texture = null, int TextureIndex = -1);

public sealed record HdrpLitMaterial
{
    public HdrpLitFeature Feature { get; init; }
    public HdrpSpecializedSurfaceKind SpecializedKind { get; init; }
    public float CoatMask { get; init; }
    public Vec4 CoatMaskScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public float Anisotropy { get; init; }
    public float IridescenceMask { get; init; }
    public float IridescenceThickness { get; init; }
    public float SubsurfaceMask { get; init; }
    public uint DiffusionProfileHash { get; init; }
    public float TransmissionMask { get; init; }
    public float Thickness { get; init; }
    public Vec4 ThicknessRemap { get; init; }
    public Vec4 MetallicSmoothnessRemap { get; init; } = new(0f, 1f, 0f, 1f);
    public float AoRemapMin { get; init; }
    public float AoRemapMax { get; init; } = 1f;
    public float DetailAlbedoScale { get; init; } = 1f;
    public float DetailNormalScale { get; init; } = 1f;
    public float DetailSmoothnessScale { get; init; } = 1f;
    public Vec4 SpecularColor { get; init; } = new(0.2f, 0.2f, 0.2f, 1f);
    public float EmissiveExposureWeight { get; init; } = 1f;
    public bool UseEmissiveIntensity { get; init; }
    public float EmissiveIntensity { get; init; } = 1f;
    public uint SpecializedFlags { get; init; }
    public Vec4 SpecializedParams0 { get; init; }
    public Vec4 SpecializedParams1 { get; init; }
    public Vec4 LayerMaskScaleOffset { get; init; }
    public int LayerMaskMapping { get; init; }
    public float LayerMaskWorldScale { get; init; } = 1;
    public bool HeightBlend { get; init; }
    public float HeightTransition { get; init; }
    public bool MainLayerInfluence { get; init; }
    public int VertexColorMode { get; init; }
    public HdrpLitLayer[] Layers { get; init; } = [];
    public HdrpLitMap[] Maps { get; init; } = [];

    public static int LastColorMipLevel(Texture2D texture) =>
        texture.m_MipCount > 0 ? Math.Min(texture.m_MipCount - 1, 15) : texture.m_MipMap ? 15 : 0;

    public HdrpLitMaterial ResolveMaps(Func<HdrpLitMap, HdrpLitMap> resolve) =>
        Maps.Length == 0 ? this : this with { Maps = Array.ConvertAll(Maps, map => resolve(map)) };
}

public static partial class MaterialPbrApproximationResolver
{
    internal static HdrpLitMaterial? ResolveHdrpLit(
        ShaderPreviewSubFamily family, Dictionary<string, Color> colors, Dictionary<string, float> floats,
        Dictionary<string, UnityTexEnv> textures, IReadOnlyDictionary<string, Texture2D?>? resolved,
        HashSet<string> keywords, HashSet<string> consumed,
        Dictionary<string, int>? ints = null, bool isHdrpShaderGraph = false,
        uint? effectiveDiffusionProfileHash = null)
    {
        var specializedKind = family switch
        {
            ShaderPreviewSubFamily.HdrpFabric => HdrpSpecializedSurfaceKind.Fabric,
            ShaderPreviewSubFamily.HdrpHair => HdrpSpecializedSurfaceKind.Hair,
            ShaderPreviewSubFamily.HdrpEye => HdrpSpecializedSurfaceKind.Eye,
            ShaderPreviewSubFamily.HdrpStackLit => HdrpSpecializedSurfaceKind.StackLit,
            ShaderPreviewSubFamily.HdrpAxF => HdrpSpecializedSurfaceKind.AxF,
            ShaderPreviewSubFamily.HdrpUnlit => HdrpSpecializedSurfaceKind.Unlit,
            ShaderPreviewSubFamily.HdrpTerrainLit => HdrpSpecializedSurfaceKind.TerrainLit,
            ShaderPreviewSubFamily.ShaderGraph when isHdrpShaderGraph => HdrpSpecializedSurfaceKind.ShaderGraph,
            _ => HdrpSpecializedSurfaceKind.None
        };
        bool isLitFamily = family is ShaderPreviewSubFamily.HdrpLit
            or ShaderPreviewSubFamily.HdrpLitTessellation
            or ShaderPreviewSubFamily.HdrpLayeredLit;
        if (!isLitFamily && specializedKind == HdrpSpecializedSurfaceKind.None)
            return null;

        float Scalar(string name, float initial = 0f) =>
            floats.TryGetValue(name, out float value) && float.IsFinite(value) ? value : initial;
        Vec4 Vector(string name, Vec4 initial) => colors.TryGetValue(name, out var c)
            ? new Vec4(c.R, c.G, c.B, c.A) : initial;
        Vec4 ScaleOffset(string name) => textures.TryGetValue(name, out var env) && env != null
            ? new Vec4(env.m_Scale.X, env.m_Scale.Y, env.m_Offset.X, env.m_Offset.Y) : new Vec4(1, 1, 0, 0);

        bool layered = family == ShaderPreviewSubFamily.HdrpLayeredLit;
        if (layered && !floats.ContainsKey("_LayerCount") && !colors.ContainsKey("_BaseColor0") && !textures.ContainsKey("_BaseColorMap0"))
            return null;

        var feature = ResolveFeature(layered, specializedKind, floats, keywords, Scalar);
        float coat = layered ? 0 : Clamp01(Scalar("_CoatMask", Scalar("_ClearCoatMask")));
        if (isLitFamily && !layered && feature == HdrpLitFeature.Standard && coat == 0) return null;

        var maps = new List<HdrpLitMap>();
        void Map(string name, int slot, bool srgb = false)
        {
            if (!textures.TryGetValue(name, out var env) || !IsTextureSlotAssigned(name, env, resolved))
                return;
            maps.Add(new(name, slot, srgb));
            consumed.Add(name);
        }

        bool heightBlend = layered && (Scalar("_UseHeightBasedBlend") != 0 || keywords.Contains("_HEIGHT_BASED_BLEND"));
        bool influence = layered && (Scalar("_UseMainLayerInfluence") != 0 || keywords.Contains("_MAIN_LAYER_INFLUENCE_MODE"));
        int Mapping(string property, string suffix) =>
            keywords.Contains("_LAYER_MAPPING_TRIPLANAR" + suffix) ? 5 :
            keywords.Contains("_LAYER_MAPPING_PLANAR" + suffix) ? 4 : (int)Scalar(property);
        int ColorMipLevel(string property)
        {
            if (!influence || !textures.TryGetValue(property, out var env)) return 0;
            Texture2D? texture;
            if (resolved != null)
                TryLookupResolvedTexture(resolved, property, out texture);
            else
                TryGetPPtrSafe<Texture, Texture2D>(env.m_Texture, out texture);
            // A preview upload can generate extra mips. Only authored levels contribute to the mean.
            return texture == null ? 0 : HdrpLitMaterial.LastColorMipLevel(texture);
        }

        uint specializedFlags = 0u;
        Vec4 specializedParams0 = Vec4.Zero;
        Vec4 specializedParams1 = Vec4.Zero;
        HdrpLitLayer[] layers = [];

        if (layered)
        {
            Map("_LayerMaskMap", 0);
            layers = new HdrpLitLayer[Math.Clamp((int)Scalar("_LayerCount", 2), 2, 4)];
            for (int i = 0; i < layers.Length; i++)
            {
                string colorMap = "_BaseColorMap" + i;
                layers[i] = new(Vector("_BaseColor" + i, Vec4.One), ScaleOffset(colorMap),
                    Clamp01(Scalar("_Metallic" + i)), Clamp01(Scalar("_Smoothness" + i, .5f)), Scalar("_NormalScale" + i, 1),
                    new(Scalar("_MetallicRemapMin" + i), Scalar("_MetallicRemapMax" + i, 1),
                        Scalar("_SmoothnessRemapMin" + i), Scalar("_SmoothnessRemapMax" + i, 1)),
                    Scalar("_AORemapMin" + i), Scalar("_AORemapMax" + i, 1),
                    Mapping("_UVBase" + i, i.ToString()), Scalar("_TexWorldScale" + i, 1),
                    Scalar("_HeightAmplitude" + i, .02f), Scalar("_HeightCenter" + i, .5f),
                    i == 0 ? 0 : Clamp01(Scalar("_InheritBaseColor" + i)),
                    i == 0 ? 0 : Clamp01(Scalar("_InheritBaseNormal" + i)), ColorMipLevel(colorMap));
                if (heightBlend) Map("_HeightMap" + i, 10 + i);
                if (i == 0) continue;
                Map(colorMap, 3 * i - 2, srgb: true);
                Map("_MaskMap" + i, 3 * i - 1);
                Map("_NormalMap" + i, 3 * i);
            }
            if (influence) Map("_LayerInfluenceMaskMap", 14);
        }
        else if (specializedKind == HdrpSpecializedSurfaceKind.Fabric)
        {
            bool isSilk = Scalar("_FabricType") >= 0.5f || keywords.Contains("_MATERIAL_FEATURE_SILK");
            specializedFlags = isSilk ? 2u : 1u;
            var sheen = Vector("_SheenColor", Vector("_SpecularColor", new(0.04f, 0.04f, 0.04f, 1f)));
            specializedParams0 = new(sheen.X, sheen.Y, sheen.Z, Scalar("_ThreadScale", 1f));
            specializedParams1 = new(Scalar("_FuzzDetailScale"), Scalar("_FuzzDetailUVScale", 1f), Scalar("_EnergyConservingSpecularColor", 1f), Clamp01(Scalar("_SubsurfaceMask")));
            if (coat > 0) Map("_CoatMaskMap", 0);
            Map("_SubsurfaceMaskMap", 1);
            Map("_ThicknessMap", 2);
            Map("_TransmissionMaskMap", 3);
            Map("_ThreadMap", 4);
            Map("_FuzzDetailMap", 5);
        }
        else if (specializedKind == HdrpSpecializedSurfaceKind.Hair)
        {
            var primarySpec = Vector("_SpecularTint", Vector("_SpecularColor", new(0.2f, 0.2f, 0.2f, 1f)));
            var secondarySpec = Vector("_SecondarySpecularTint", new(0.1f, 0.1f, 0.1f, 1f));
            specializedParams0 = new(primarySpec.X, primarySpec.Y, primarySpec.Z, Scalar("_SpecularShift", 0.1f));
            specializedParams1 = new(secondarySpec.X, secondarySpec.Y, secondarySpec.Z, Scalar("_RimTransmissionIntensity", 0.2f));
            Map("_AnisotropyMap", 1);
            Map("_TangentMap", 2);
            Map("_ThicknessMap", 3);
            Map("_StrandDirMap", 4);
        }
        else if (specializedKind == HdrpSpecializedSurfaceKind.Eye)
        {
            var iris = Vector("_IrisColor", Vector("_BaseColor", Vec4.One));
            float corneaIor = Scalar("_IOR", Scalar("_CorneaIOR", 1.376f));
            specializedParams0 = new(iris.X, iris.Y, iris.Z, corneaIor);
            specializedParams1 = new(Scalar("_IrisRadius", 0.225f), Scalar("_PupilRadius", 0.08f), Scalar("_LimbalRingSizeIris", 0.04f), Scalar("_ScleraSmoothness", 0.85f));
            Map("_IrisMap", 4, srgb: true);
            Map("_ScleraMap", 5, srgb: true);
            Map("_IrisNormalMap", 6);
        }
        else if (specializedKind == HdrpSpecializedSurfaceKind.StackLit)
        {
            Map("_CoatMaskMap", 0);
            Map("_AnisotropyMap", 1);
            Map("_TangentMap", 2);
            Map("_IridescenceMaskMap", 3);
            Map("_IridescenceThicknessMap", 4);
            Map("_SubsurfaceMaskMap", 5);
            Map("_ThicknessMap", 6);
        }
        else if (specializedKind == HdrpSpecializedSurfaceKind.AxF)
        {
            specializedParams0 = new(coat, Clamp01(Scalar("_ClearCoatSmoothness", 0.85f)), Scalar("_SVBRDFHeightScale"), Math.Clamp(Scalar("_Anisotropy"), -1f, 1f));
            specializedParams1 = new(Scalar("_DiffuseScale", 1f), Scalar("_SpecularScale", 1f), Scalar("_FresnelScale", 1f), Scalar("_FlakeDensity"));
            if (coat > 0) Map("_CoatMaskMap", 0);
            Map("_AnisotropyMap", 1);
            Map("_TangentMap", 2);
            Map("_ClearcoatNormalMap", 4);
            Map("_SVBRDFHeightMap", 5);
        }
        else
        {
            if (coat > 0) Map("_CoatMaskMap", 0);
            switch (feature)
            {
                case HdrpLitFeature.Anisotropy:
                    Map("_AnisotropyMap", 1);
                    Map("_TangentMap", 2);
                    break;
                case HdrpLitFeature.Iridescence:
                    Map("_IridescenceMaskMap", 1);
                    Map("_IridescenceThicknessMap", 2);
                    break;
                case HdrpLitFeature.Subsurface:
                    Map("_SubsurfaceMaskMap", 1);
                    goto case HdrpLitFeature.Translucent;
                case HdrpLitFeature.Translucent:
                    Map("_ThicknessMap", 2);
                    Map("_TransmissionMaskMap", 3);
                    break;
            }
        }

        uint diffusionProfileHash = effectiveDiffusionProfileHash
            ?? (ints != null && ints.TryGetValue("_DiffusionProfileHash", out int intHash) && intHash != 0
                ? unchecked((uint)intHash)
                : BitConverter.SingleToUInt32Bits(Scalar("_DiffusionProfileHash")));

        return new HdrpLitMaterial
        {
            Feature = feature,
            SpecializedKind = specializedKind,
            CoatMask = coat,
            CoatMaskScaleOffset = ScaleOffset("_CoatMaskMap"),
            Anisotropy = Math.Clamp(Scalar("_Anisotropy"), -1, 1),
            IridescenceMask = Clamp01(Scalar("_IridescenceMask", 1)),
            IridescenceThickness = Clamp01(Scalar("_IridescenceThickness", 1)),
            SubsurfaceMask = feature == HdrpLitFeature.Translucent ? 0 : Clamp01(Scalar("_SubsurfaceMask", 1)),
            DiffusionProfileHash = diffusionProfileHash,
            TransmissionMask = feature == HdrpLitFeature.Translucent || Scalar("_TransmissionEnable", 1) > 0
                ? Clamp01(Scalar("_TransmissionMask", 1)) : 0,
            Thickness = Scalar("_Thickness", 1),
            ThicknessRemap = Vector(feature == HdrpLitFeature.Iridescence ? "_IridescenceThicknessRemap" : "_ThicknessRemap", new(0, 1, 0, 0)),
            MetallicSmoothnessRemap = new(
                Scalar("_MetallicRemapMin"),
                Scalar("_MetallicRemapMax", 1f),
                Scalar("_SmoothnessRemapMin"),
                Scalar("_SmoothnessRemapMax", 1f)),
            AoRemapMin = Scalar("_AORemapMin"),
            AoRemapMax = Scalar("_AORemapMax", 1f),
            DetailAlbedoScale = Scalar("_DetailAlbedoScale", 1f),
            DetailNormalScale = Scalar("_DetailNormalScale", 1f),
            DetailSmoothnessScale = Scalar("_DetailSmoothnessScale", 1f),
            SpecularColor = Vector("_SpecularColor", Vector("_SpecColor", new(0.2f, 0.2f, 0.2f, 1f))),
            EmissiveExposureWeight = Clamp01(Scalar("_EmissiveExposureWeight", 1f)),
            UseEmissiveIntensity = Scalar("_UseEmissiveIntensity") >= 0.5f,
            EmissiveIntensity = MathF.Max(0f, Scalar("_EmissiveIntensity", 1f)),
            SpecializedFlags = specializedFlags,
            SpecializedParams0 = specializedParams0,
            SpecializedParams1 = specializedParams1,
            LayerMaskScaleOffset = ScaleOffset("_LayerMaskMap"),
            LayerMaskMapping = layered ? Mapping("_UVBlendMask", "_BLENDMASK") : 0,
            LayerMaskWorldScale = Scalar("_TexWorldScaleBlendMask", 1),
            HeightBlend = heightBlend,
            HeightTransition = Scalar("_HeightTransition"),
            MainLayerInfluence = influence,
            VertexColorMode = (int)Scalar("_VertexColorMode"),
            Layers = layers,
            Maps = maps.ToArray()
        };

        static HdrpLitFeature ResolveFeature(
            bool isLayered,
            HdrpSpecializedSurfaceKind kind,
            Dictionary<string, float> floatMap,
            HashSet<string> keywordSet,
            Func<string, float, float> getScalar)
        {
            if (isLayered)
                return HdrpLitFeature.Layered;
            if (kind is HdrpSpecializedSurfaceKind.Unlit or HdrpSpecializedSurfaceKind.TerrainLit or HdrpSpecializedSurfaceKind.Eye)
                return HdrpLitFeature.Standard;
            if (keywordSet.Contains("_MATERIAL_FEATURE_ANISOTROPY"))
                return HdrpLitFeature.Anisotropy;
            if (keywordSet.Contains("_MATERIAL_FEATURE_IRIDESCENCE"))
                return HdrpLitFeature.Iridescence;
            if (keywordSet.Contains("_MATERIAL_FEATURE_SPECULAR_COLOR"))
                return HdrpLitFeature.SpecularColor;
            if (keywordSet.Contains("_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"))
                return HdrpLitFeature.Subsurface;
            return getScalar("_MaterialID", 1) switch
            {
                0 => HdrpLitFeature.Subsurface,
                2 => HdrpLitFeature.Anisotropy,
                3 => HdrpLitFeature.Iridescence,
                4 => HdrpLitFeature.SpecularColor,
                5 => HdrpLitFeature.Translucent,
                _ when keywordSet.Contains("_MATERIAL_FEATURE_TRANSMISSION") => HdrpLitFeature.Translucent,
                _ when kind == HdrpSpecializedSurfaceKind.StackLit && floatMap.TryGetValue("_IridescenceMask", out float im) && im > 0f => HdrpLitFeature.Iridescence,
                _ when kind == HdrpSpecializedSurfaceKind.StackLit && floatMap.TryGetValue("_Anisotropy", out float aniso) && MathF.Abs(aniso) > 1e-4f => HdrpLitFeature.Anisotropy,
                _ => HdrpLitFeature.Standard
            };
        }
    }
}
