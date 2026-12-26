#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace AssetStudio
{
    public enum MaterialRenderPipelineKind
    {
        Unknown = 0,
        BuiltIn = 1,
        Lwrp = 2,
        Urp = 3,
        Hdrp = 4,
        Custom = 5
    }

    public enum PackedChannelSource
    {
        None = 0,
        Zero = 1,
        One = 2,
        Albedo = 3,
        Alpha = 4,
        Metallic = 5,
        Specular = 6,
        Smoothness = 7,
        Roughness = 8,
        AmbientOcclusion = 9,
        DetailMask = 10,
        DetailAlbedo = 11,
        NormalX = 12,
        NormalY = 13,
        CoatMask = 14,
        CoatSmoothness = 15,
        Anisotropy = 16,
        SubsurfaceMask = 17,
        Thickness = 18,
        TransmissionMask = 19,
        BentNormalX = 20,
        BentNormalY = 21,
        BentNormalZ = 22,
        Height = 23,
        Gloss = 24
    }

    public enum PackedChannelMapKind
    {
        None = 0,
        LegacyDiffuseAlphaGloss = 1,
        StandardMetallicGloss = 2,
        StandardSpecGloss = 3,
        AlbedoAlphaSmoothness = 4,
        UrpOcclusionGreen = 5,
        UrpClearCoatMap = 6,
        HdrpMaskMap = 7,
        HdrpDetailMap = 8,
        HdrpCoatMaskMap = 9,
        HdrpAnisotropyMap = 10,
        HdrpSubsurfaceMaskMap = 11,
        HdrpThicknessMap = 12,
        HdrpTransmissionMaskMap = 13,
        HdrpBentNormalMap = 14,
        GltfMetallicRoughness = 15,
        OrmMap = 16,
        RmaMap = 17,
        MraoMap = 18
    }

    public sealed record PackedChannelBinding(
        string TargetSlot,
        string SourceChannel,
        PackedChannelSource Source,
        bool Invert = false,
        float RemapMin = 0f,
        float RemapMax = 1f,
        string? ScalePropertyName = null,
        float? ScaleValue = null);

    public sealed record PackedChannelLayout(
        PackedChannelMapKind Kind,
        string SlotPropertyName,
        MaterialRenderPipelineKind Pipeline,
        string UnityVersionLabel,
        TextureFormat? TextureFormat,
        IReadOnlyList<PackedChannelBinding> Channels,
        bool IsLinear,
        string Rationale);

    public static class PackedChannelMapResolver
    {
        public static MaterialRenderPipelineKind InferPipeline(string? shaderName, int[]? unityVersion = null)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return MaterialRenderPipelineKind.Unknown;
            }

            if (shaderName.StartsWith("Lightweight Render Pipeline/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("LWRP/", StringComparison.OrdinalIgnoreCase))
            {
                return MaterialRenderPipelineKind.Lwrp;
            }

            if (ShaderConversionClassifier.IsHdrpShader(shaderName))
            {
                return MaterialRenderPipelineKind.Hdrp;
            }

            if (ShaderConversionClassifier.IsUrpShader(shaderName))
            {
                return MaterialRenderPipelineKind.Urp;
            }

            if (ShaderConversionClassifier.IsStandardBuiltInPbrShader(shaderName)
                || ShaderConversionClassifier.IsStandardSpecularShader(shaderName)
                || ShaderConversionClassifier.IsBuiltInUnlitShader(shaderName)
                || shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Nature/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Specular", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Bumped Specular", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Diffuse", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("VertexLit", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Reflective/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Self-Illumin/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Transparent/", StringComparison.OrdinalIgnoreCase))
            {
                return MaterialRenderPipelineKind.BuiltIn;
            }

            return MaterialRenderPipelineKind.Custom;
        }

        public static string FormatUnityVersion(int[]? unityVersion)
        {
            if (unityVersion == null || unityVersion.Length == 0)
            {
                return "unknown";
            }

            int major = unityVersion[0];
            int minor = unityVersion.Length > 1 ? unityVersion[1] : 0;
            int patch = unityVersion.Length > 2 ? unityVersion[2] : 0;
            return unityVersion.Length >= 3
                ? string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}")
                : string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}");
        }

        public static PackedChannelLayout? Resolve(
            int[]? unityVersion,
            MaterialRenderPipelineKind pipeline,
            string? shaderName,
            IReadOnlyCollection<string>? keywords,
            IReadOnlyDictionary<string, float>? numericProperties,
            string slotPropertyName,
            TextureFormat? textureFormat = null)
        {
            if (string.IsNullOrWhiteSpace(slotPropertyName))
            {
                return null;
            }

            var effectivePipeline = pipeline == MaterialRenderPipelineKind.Unknown
                ? InferPipeline(shaderName, unityVersion)
                : pipeline;
            string versionLabel = FormatUnityVersion(unityVersion);
            int major = unityVersion is { Length: > 0 } ? unityVersion[0] : 0;
            int minor = unityVersion is { Length: > 1 } ? unityVersion[1] : 0;

            bool isUnity4 = major > 0 && major < 5;
            bool isUnity50To54 = major == 5 && minor < 5;
            bool isUnity55Plus = major > 5 || (major == 5 && minor >= 5);

            float? GetFloat(string key)
                => numericProperties != null && numericProperties.TryGetValue(key, out float v) && float.IsFinite(v) ? v : null;

            bool HasKeyword(string kw)
            {
                if (keywords == null)
                {
                    return false;
                }

                foreach (var k in keywords)
                {
                    if (string.Equals(k, kw, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }

            if (slotPropertyName.Equals("_ORMMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_ARMMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.OrmMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("AmbientOcclusion", "R", PackedChannelSource.AmbientOcclusion),
                        new PackedChannelBinding("Roughness", "G", PackedChannelSource.Roughness),
                        new PackedChannelBinding("Metallic", "B", PackedChannelSource.Metallic)
                    },
                    IsLinear: true,
                    Rationale: $"{slotPropertyName} uses ORM packing (R=AmbientOcclusion, G=Roughness, B=Metallic).");
            }

            if (slotPropertyName.Equals("_RMAMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.RmaMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Roughness", "R", PackedChannelSource.Roughness),
                        new PackedChannelBinding("Metallic", "G", PackedChannelSource.Metallic),
                        new PackedChannelBinding("AmbientOcclusion", "B", PackedChannelSource.AmbientOcclusion)
                    },
                    IsLinear: true,
                    Rationale: "_RMAMap uses RMA packing (R=Roughness, G=Metallic, B=AmbientOcclusion).");
            }

            if (slotPropertyName.Equals("_MRAOMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_RMAOMap", StringComparison.OrdinalIgnoreCase))
            {
                bool rmao = slotPropertyName.Equals("_RMAOMap", StringComparison.OrdinalIgnoreCase);
                return new PackedChannelLayout(
                    Kind: rmao ? PackedChannelMapKind.RmaMap : PackedChannelMapKind.MraoMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: rmao
                        ? new[]
                        {
                            new PackedChannelBinding("Roughness", "R", PackedChannelSource.Roughness),
                            new PackedChannelBinding("Metallic", "G", PackedChannelSource.Metallic),
                            new PackedChannelBinding("AmbientOcclusion", "B", PackedChannelSource.AmbientOcclusion)
                        }
                        : new[]
                        {
                            new PackedChannelBinding("Metallic", "R", PackedChannelSource.Metallic),
                            new PackedChannelBinding("Roughness", "G", PackedChannelSource.Roughness),
                            new PackedChannelBinding("AmbientOcclusion", "B", PackedChannelSource.AmbientOcclusion)
                        },
                    IsLinear: true,
                    Rationale: rmao
                        ? "_RMAOMap uses R=Roughness, G=Metallic, B=AmbientOcclusion."
                        : "_MRAOMap uses R=Metallic, G=Roughness, B=AmbientOcclusion.");
            }

            if (slotPropertyName.Equals("_MetallicRoughnessMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("metallicRoughnessTexture", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.GltfMetallicRoughness,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Roughness", "G", PackedChannelSource.Roughness),
                        new PackedChannelBinding("Metallic", "B", PackedChannelSource.Metallic)
                    },
                    IsLinear: true,
                    Rationale: "glTF metallic-roughness packing (G=Roughness, B=Metallic).");
            }

            if (slotPropertyName.Equals("_MaskMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_MaskMap0", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_Mask0", StringComparison.OrdinalIgnoreCase))
            {
                bool isLayeredSlot = slotPropertyName.EndsWith('0');
                string mMinKey = isLayeredSlot ? "_MetallicRemapMin0" : "_MetallicRemapMin";
                string mMaxKey = isLayeredSlot ? "_MetallicRemapMax0" : "_MetallicRemapMax";
                string aoMinKey = isLayeredSlot ? "_AORemapMin0" : "_AORemapMin";
                string aoMaxKey = isLayeredSlot ? "_AORemapMax0" : "_AORemapMax";
                string sMinKey = isLayeredSlot ? "_SmoothnessRemapMin0" : "_SmoothnessRemapMin";
                string sMaxKey = isLayeredSlot ? "_SmoothnessRemapMax0" : "_SmoothnessRemapMax";

                float mMin = GetFloat(mMinKey) ?? 0f;
                float mMax = GetFloat(mMaxKey) ?? 1f;
                float aoMin = GetFloat(aoMinKey) ?? 0f;
                float aoMax = GetFloat(aoMaxKey) ?? 1f;
                float sMin = GetFloat(sMinKey) ?? 0f;
                float sMax = GetFloat(sMaxKey) ?? 1f;

                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpMaskMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Metallic", "R", PackedChannelSource.Metallic, RemapMin: mMin, RemapMax: mMax),
                        new PackedChannelBinding("AmbientOcclusion", "G", PackedChannelSource.AmbientOcclusion, RemapMin: aoMin, RemapMax: aoMax),
                        new PackedChannelBinding("DetailMask", "B", PackedChannelSource.DetailMask),
                        new PackedChannelBinding("Smoothness", "A", PackedChannelSource.Smoothness, RemapMin: sMin, RemapMax: sMax)
                    },
                    IsLinear: true,
                    Rationale: string.Create(
                        CultureInfo.InvariantCulture,
                        $"HDRP MaskMap packing ({effectivePipeline}, Unity {versionLabel}): R=Metallic [{mMin:0.###},{mMax:0.###}], G=AO [{aoMin:0.###},{aoMax:0.###}], B=DetailMask, A=Smoothness [{sMin:0.###},{sMax:0.###}]."));
            }

            if (slotPropertyName.Equals("_DetailMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_DetailMap0", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpDetailMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("DetailAlbedo", "R", PackedChannelSource.DetailAlbedo),
                        new PackedChannelBinding("DetailNormalY", "G", PackedChannelSource.NormalY),
                        new PackedChannelBinding("Smoothness", "B", PackedChannelSource.Smoothness),
                        new PackedChannelBinding("DetailNormalX", "A", PackedChannelSource.NormalX)
                    },
                    IsLinear: true,
                    Rationale: $"HDRP DetailMap packing ({effectivePipeline}, Unity {versionLabel}): R=DetailAlbedo, G=NormalY, B=Smoothness, A=NormalX.");
            }

            if (slotPropertyName.Equals("_CoatMaskMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpCoatMaskMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("ClearCoat", "R", PackedChannelSource.CoatMask)
                    },
                    IsLinear: true,
                    Rationale: "HDRP _CoatMaskMap stores clear coat mask in channel R.");
            }

            if (slotPropertyName.Equals("_ClearCoatMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.UrpClearCoatMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("ClearCoat", "R", PackedChannelSource.CoatMask),
                        new PackedChannelBinding("ClearCoatSmoothness", "G", PackedChannelSource.CoatSmoothness)
                    },
                    IsLinear: true,
                    Rationale: $"{effectivePipeline} _ClearCoatMap stores CoatMask in R and CoatSmoothness in G.");
            }

            if (slotPropertyName.Equals("_AnisotropyMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpAnisotropyMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Anisotropy", "R", PackedChannelSource.Anisotropy)
                    },
                    IsLinear: true,
                    Rationale: "HDRP _AnisotropyMap stores anisotropy factor in channel R.");
            }

            if (slotPropertyName.Equals("_SubsurfaceMaskMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpSubsurfaceMaskMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("SubsurfaceScattering", "R", PackedChannelSource.SubsurfaceMask)
                    },
                    IsLinear: true,
                    Rationale: "HDRP _SubsurfaceMaskMap stores subsurface mask in channel R.");
            }

            if (slotPropertyName.Equals("_ThicknessMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpThicknessMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Thickness", "R", PackedChannelSource.Thickness)
                    },
                    IsLinear: true,
                    Rationale: "HDRP _ThicknessMap stores thickness factor in channel R.");
            }

            if (slotPropertyName.Equals("_TransmissionMaskMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpTransmissionMaskMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Transmission", "R", PackedChannelSource.TransmissionMask)
                    },
                    IsLinear: true,
                    Rationale: "HDRP _TransmissionMaskMap stores transmission mask in channel R.");
            }

            if (slotPropertyName.Equals("_BentNormalMap", StringComparison.OrdinalIgnoreCase))
            {
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.HdrpBentNormalMap,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("BentNormalX", "R", PackedChannelSource.BentNormalX),
                        new PackedChannelBinding("BentNormalY", "G", PackedChannelSource.BentNormalY),
                        new PackedChannelBinding("BentNormalZ", "B", PackedChannelSource.BentNormalZ)
                    },
                    IsLinear: true,
                    Rationale: "HDRP _BentNormalMap stores tangent-space bent normal in RGB.");
            }

            if (slotPropertyName.Equals("_OcclusionMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_AOMap", StringComparison.OrdinalIgnoreCase))
            {
                float? occScale = GetFloat("_OcclusionStrength");
                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.UrpOcclusionGreen,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("AmbientOcclusion", "G", PackedChannelSource.AmbientOcclusion, ScalePropertyName: occScale.HasValue ? "_OcclusionStrength" : null, ScaleValue: occScale)
                    },
                    IsLinear: true,
                    Rationale: $"{effectivePipeline} {slotPropertyName} samples ambient occlusion from channel G (Unity Standard/LWRP/URP convention).");
            }

            if (slotPropertyName.Equals("_MetallicGlossMap", StringComparison.OrdinalIgnoreCase))
            {
                bool useGlossMapScale = effectivePipeline is MaterialRenderPipelineKind.Urp or MaterialRenderPipelineKind.Lwrp
                    || isUnity55Plus
                    || (!isUnity50To54 && !isUnity4 && GetFloat("_GlossMapScale").HasValue);
                string smoothnessScaleProp = useGlossMapScale ? "_GlossMapScale" : "_Glossiness";
                float? smoothnessScaleVal = GetFloat(smoothnessScaleProp) ?? (useGlossMapScale ? GetFloat("_Smoothness") : null);
                if (effectivePipeline is MaterialRenderPipelineKind.Urp or MaterialRenderPipelineKind.Lwrp && GetFloat("_Smoothness").HasValue)
                {
                    smoothnessScaleProp = "_Smoothness";
                    smoothnessScaleVal = GetFloat("_Smoothness");
                }

                string versionNote = isUnity50To54
                    ? "Unity 5.0-5.4 Standard multiplies map A by _Glossiness"
                    : (isUnity55Plus
                        ? "Unity 5.5+ Standard multiplies map A by _GlossMapScale"
                        : $"{effectivePipeline} multiplies map A by {smoothnessScaleProp}");

                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.StandardMetallicGloss,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Metallic", "R", PackedChannelSource.Metallic),
                        new PackedChannelBinding("Smoothness", "A", PackedChannelSource.Smoothness, ScalePropertyName: smoothnessScaleProp, ScaleValue: smoothnessScaleVal)
                    },
                    IsLinear: true,
                    Rationale: $"_MetallicGlossMap uses R=Metallic, A=Smoothness ({versionNote}).");
            }

            if (slotPropertyName.Equals("_SpecGlossMap", StringComparison.OrdinalIgnoreCase))
            {
                bool useGlossMapScale = isUnity55Plus
                    || (!isUnity50To54 && !isUnity4 && GetFloat("_GlossMapScale").HasValue);
                string smoothnessScaleProp = effectivePipeline is MaterialRenderPipelineKind.Urp or MaterialRenderPipelineKind.Lwrp
                    ? (GetFloat("_Smoothness").HasValue ? "_Smoothness" : "_GlossMapScale")
                    : (useGlossMapScale ? "_GlossMapScale" : "_Glossiness");
                float? smoothnessScaleVal = GetFloat(smoothnessScaleProp);

                string versionNote = isUnity50To54
                    ? "Unity 5.0-5.4 Standard Specular multiplies map A by _Glossiness"
                    : (isUnity55Plus
                        ? "Unity 5.5+ Standard Specular multiplies map A by _GlossMapScale"
                        : $"{effectivePipeline} Specular workflow uses {smoothnessScaleProp}");

                return new PackedChannelLayout(
                    Kind: PackedChannelMapKind.StandardSpecGloss,
                    SlotPropertyName: slotPropertyName,
                    Pipeline: effectivePipeline,
                    UnityVersionLabel: versionLabel,
                    TextureFormat: textureFormat,
                    Channels: new[]
                    {
                        new PackedChannelBinding("Specular", "RGB", PackedChannelSource.Specular),
                        new PackedChannelBinding("Smoothness", "A", PackedChannelSource.Smoothness, ScalePropertyName: smoothnessScaleProp, ScaleValue: smoothnessScaleVal)
                    },
                    IsLinear: false,
                    Rationale: $"_SpecGlossMap uses RGB=Specular, A=Smoothness ({versionNote}).");
            }

            bool isAlbedoSlot = slotPropertyName.Equals("_MainTex", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_BaseMap", StringComparison.OrdinalIgnoreCase)
                || slotPropertyName.Equals("_BaseColorMap", StringComparison.OrdinalIgnoreCase);

            if (isAlbedoSlot)
            {
                float? smoothnessChannel = GetFloat("_SmoothnessTextureChannel");
                if ((smoothnessChannel.HasValue && smoothnessChannel.Value >= 0.5f)
                    || HasKeyword("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A"))
                {
                    bool isSpecWorkflow = GetFloat("_WorkflowMode") is < 0.5f
                        || ShaderConversionClassifier.IsStandardSpecularShader(shaderName);
                    string scaleProp = effectivePipeline is MaterialRenderPipelineKind.Urp or MaterialRenderPipelineKind.Lwrp
                        ? "_Smoothness"
                        : (isUnity50To54 ? "_Glossiness" : "_GlossMapScale");
                    return new PackedChannelLayout(
                        Kind: PackedChannelMapKind.AlbedoAlphaSmoothness,
                        SlotPropertyName: slotPropertyName,
                        Pipeline: effectivePipeline,
                        UnityVersionLabel: versionLabel,
                        TextureFormat: textureFormat,
                        Channels: new[]
                        {
                            new PackedChannelBinding("Albedo", "RGB", PackedChannelSource.Albedo),
                            new PackedChannelBinding("Smoothness", "A", PackedChannelSource.Smoothness, ScalePropertyName: scaleProp, ScaleValue: GetFloat(scaleProp))
                        },
                        IsLinear: false,
                        Rationale: string.Create(
                            CultureInfo.InvariantCulture,
                            $"{effectivePipeline} ({(isSpecWorkflow ? "Specular" : "Metallic")} workflow, Unity {versionLabel}) reads Smoothness from {slotPropertyName}.A (_SmoothnessTextureChannel=1)."));
                }

                bool isLegacySpecularShader = !string.IsNullOrWhiteSpace(shaderName)
                    && shaderName.Contains("Specular", StringComparison.OrdinalIgnoreCase)
                    && !ShaderConversionClassifier.IsStandardSpecularShader(shaderName)
                    && effectivePipeline == MaterialRenderPipelineKind.BuiltIn;
                if (isUnity4 || isLegacySpecularShader)
                {
                    float? shininess = GetFloat("_Shininess");
                    return new PackedChannelLayout(
                        Kind: PackedChannelMapKind.LegacyDiffuseAlphaGloss,
                        SlotPropertyName: slotPropertyName,
                        Pipeline: effectivePipeline,
                        UnityVersionLabel: versionLabel,
                        TextureFormat: textureFormat,
                        Channels: new[]
                        {
                            new PackedChannelBinding("Albedo", "RGB", PackedChannelSource.Albedo),
                            new PackedChannelBinding("Smoothness", "A", PackedChannelSource.Gloss, ScalePropertyName: shininess.HasValue ? "_Shininess" : null, ScaleValue: shininess)
                        },
                        IsLinear: false,
                        Rationale: isUnity4
                            ? $"Unity {versionLabel} legacy specular shader stores gloss/shininess multiplier in Diffuse.A."
                            : $"Built-in legacy specular shader '{shaderName}' stores gloss mask in Diffuse.A multiplied by _Shininess.");
                }
            }

            return null;
        }
    }
}
