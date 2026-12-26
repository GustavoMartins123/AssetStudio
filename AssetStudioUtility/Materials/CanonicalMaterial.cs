#nullable enable
using System;
using System.Collections.Generic;
using SysVec2 = System.Numerics.Vector2;
using SysVec3 = System.Numerics.Vector3;
using SysVec4 = System.Numerics.Vector4;

namespace AssetStudio
{
    public enum MaterialPropertySource
    {
        Authored = 0,
        InheritedFromVariant = 1,
        InstanceOverride = 2,
        ShaderDefault = 3,
        InferredFromPipelineVersion = 4,
        FallbackDefault = 5,
        UnknownPreserved = 6
    }

    public sealed record MaterialSamplerSettings(
        int WrapU,
        int WrapV,
        int WrapW,
        int FilterMode,
        int AnisoLevel,
        float MipBias,
        bool HasExplicitSettings)
    {
        public static MaterialSamplerSettings Default { get; } = new(
            WrapU: 0,
            WrapV: 0,
            WrapW: 0,
            FilterMode: 1,
            AnisoLevel: 1,
            MipBias: 0f,
            HasExplicitSettings: false);

        public static MaterialSamplerSettings FromTexture(Texture? texture)
        {
            if (texture == null)
            {
                return Default;
            }

            GLTextureSettings? settings = texture switch
            {
                Texture2D t2d => t2d.m_TextureSettings,
                Texture2DArray tArr => tArr.m_TextureSettings,
                Texture3D t3d => t3d.m_TextureSettings,
                Cubemap cube => cube.Image?.m_TextureSettings,
                _ => null
            };

            if (settings == null)
            {
                return Default;
            }

            int wrapU = settings.m_WrapMode;
            bool isPre2017 = texture.version is { Length: > 0 } && texture.version[0] < 2017;
            int wrapV = isPre2017 ? wrapU : settings.m_WrapV;
            int wrapW = isPre2017 ? wrapU : settings.m_WrapW;
            float mipBias = float.IsFinite(settings.m_MipBias) ? settings.m_MipBias : 0f;
            int aniso = Math.Max(0, settings.m_Aniso);

            return new MaterialSamplerSettings(
                WrapU: wrapU,
                WrapV: wrapV,
                WrapW: wrapW,
                FilterMode: settings.m_FilterMode,
                AnisoLevel: aniso,
                MipBias: mipBias,
                HasExplicitSettings: true);
        }
    }

    public sealed record MaterialTextureBinding(
        string PropertyName,
        string TargetSlot,
        string TextureName,
        string SourceFile,
        int FileId,
        long PathId,
        MaterialTextureKind TextureKind,
        TextureFormat? TextureFormat,
        int Width,
        int Height,
        int DepthOrSlices,
        int MipCount,
        SysVec2 Scale,
        SysVec2 Offset,
        int UvChannel,
        MaterialSamplerSettings Sampler,
        PackedChannelLayout? PackedLayout,
        NormalMapDescriptor? NormalMap,
        bool IsSrgb,
        bool IsHdr,
        MaterialPropertySource Source)
    {
        public bool HasAssignedTexture => !string.IsNullOrEmpty(TextureName) || PathId != 0;
    }

    public sealed record MaterialInstanceOverrides
    {
        public Color? RendererTintColor { get; init; }
        public int? LightmapIndex { get; init; }
        public SysVec4? LightmapScaleOffset { get; init; }
        public uint? RenderingLayerMask { get; init; }
        public bool HasAdditionalVertexStreams { get; init; }
        public bool? DoubleSidedOverride { get; init; }
        public IReadOnlyDictionary<string, float>? FloatOverrides { get; init; }
        public IReadOnlyDictionary<string, Color>? ColorOverrides { get; init; }
        public IReadOnlyDictionary<string, int>? IntOverrides { get; init; }
        public IReadOnlyDictionary<string, UnityTexEnv>? TextureOverrides { get; init; }
        public int VariantParentChainLength { get; init; }
        public IReadOnlyList<string>? ModifiedProperties { get; init; }
        public IReadOnlyList<string>? LockedProperties { get; init; }
        public string? SourceDescription { get; init; }
    }

    public sealed record MaterialPropertyDecision(
        string PropertyKey,
        string TargetSlot,
        MaterialPropertySource Source,
        string SourcePropertyName,
        string ValueSummary,
        string Reason);

    public sealed record ReconstructedMaterial
    {
        public string MaterialName { get; init; } = string.Empty;
        public string SourceFile { get; init; } = string.Empty;
        public long PathId { get; init; }
        public string ShaderName { get; init; } = string.Empty;
        public string ShaderFamily { get; init; } = string.Empty;
        public ShaderPreviewSubFamily SubFamily { get; init; } = ShaderPreviewSubFamily.Unknown;
        public string SubFamilyLabel { get; init; } = string.Empty;
        public MaterialRenderPipelineKind Pipeline { get; init; } = MaterialRenderPipelineKind.Unknown;
        public MaterialPipelineProfile PipelineProfile { get; init; } = MaterialPipelineProfile.Unknown;
        public MaterialPbrWorkflow Workflow { get; init; } = MaterialPbrWorkflow.MetallicRoughness;
        public MaterialPbrAlphaMode AlphaMode { get; init; } = MaterialPbrAlphaMode.Opaque;
        public bool IsUnlit { get; init; }
        public bool IsDoubleSided { get; init; }
        public bool IsFromShaderDefaults { get; init; }
        public bool CanRenderVisualPreview { get; init; }
        public string? VisualPreviewUnavailableReason { get; init; }

        public int[] UnityVersion { get; init; } = Array.Empty<int>();
        public string UnityVersionLabel { get; init; } = "unknown";
        public int RenderQueue { get; init; } = -1;
        public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> ValidKeywords { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> InvalidKeywords { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> ModifiedSerializedProperties { get; init; } = Array.Empty<string>();
        public uint ModifiedSerializedPropertiesMask { get; init; }
        public IReadOnlyList<string> LockedProperties { get; init; } = Array.Empty<string>();
        public IReadOnlyList<BuildTextureStackReference> BuildTextureStacks { get; init; } = Array.Empty<BuildTextureStackReference>();
        public int VariantChainLength { get; init; }

        public SysVec4 Albedo { get; init; } = new(0.8f, 0.8f, 0.8f, 1f);
        public SysVec4 BaseColor { get; init; } = new(0.8f, 0.8f, 0.8f, 1f);
        public SysVec4 Tint { get; init; } = SysVec4.One;
        public float Metallic { get; init; }
        public SysVec3 Specular { get; init; } = new(0.2f, 0.2f, 0.2f);
        public float Smoothness { get; init; } = 0.5f;
        public float Roughness { get; init; } = 0.5f;
        public float AmbientOcclusion { get; init; } = 1f;
        public SysVec3 Emission { get; init; } = SysVec3.Zero;
        public float Opacity { get; init; } = 1f;
        public float AlphaCutoff { get; init; } = 0.5f;
        public float NormalStrength { get; init; } = 1f;
        public float Height { get; init; }
        public float Parallax { get; init; }
        public SysVec4 DetailAlbedo { get; init; } = SysVec4.One;
        public float DetailNormal { get; init; } = 1f;
        public float ClearCoat { get; init; }
        public float Anisotropy { get; init; }
        public float Transmission { get; init; }
        public float SubsurfaceScattering { get; init; }
        public float EmissiveExposureWeight { get; init; } = 1f;

        public float ClearCoatRoughness { get; init; } = 0.15f;
        public float Ior { get; init; } = 1.5f;
        public float MetallicRemapMin { get; init; }
        public float MetallicRemapMax { get; init; } = 1f;
        public float SmoothnessRemapMin { get; init; }
        public float SmoothnessRemapMax { get; init; } = 1f;
        public float AoRemapMin { get; init; }
        public float AoRemapMax { get; init; } = 1f;
        public int SmoothnessTextureChannel { get; init; }
        public MaskMapPackingKind MaskPacking { get; init; } = MaskMapPackingKind.None;

        public NormalMapDescriptor? PrimaryNormalMap { get; init; }
        public NormalMapDescriptor? DetailNormalMap { get; init; }
        public HdrpLitMaterial? HdrpLit { get; init; }
        public ShaderCompositeClassification Composite { get; init; } = ShaderCompositeClassification.None;

        public IReadOnlyDictionary<string, MaterialTextureBinding> TextureBindings { get; init; }
            = new Dictionary<string, MaterialTextureBinding>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<MaterialTextureBinding> AllTextureBindings { get; init; }
            = Array.Empty<MaterialTextureBinding>();
        public IReadOnlyList<PackedChannelLayout> PackedChannelLayouts { get; init; }
            = Array.Empty<PackedChannelLayout>();
        public MaterialInstanceOverrides? InstanceOverrides { get; init; }
        public IReadOnlyList<MaterialPropertyRecord> UnknownProperties { get; init; }
            = Array.Empty<MaterialPropertyRecord>();
        public IReadOnlyList<MaterialPropertyDecision> Decisions { get; init; }
            = Array.Empty<MaterialPropertyDecision>();

        public IReadOnlyList<string> PreservedVisualChannels { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> ApproximatedFeatures { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> UnsupportedFeatures { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> UnmappedTextureSlots { get; init; } = Array.Empty<string>();

        public MaterialTextureBinding? GetTextureBinding(string targetSlot)
        {
            return TextureBindings.TryGetValue(targetSlot, out var binding) ? binding : null;
        }

        public MaterialPbrSurface ToPbrSurface()
        {
            static MaterialPbrTextureSlot? ToLegacySlot(MaterialTextureBinding? binding, MaskMapPackingKind packing = MaskMapPackingKind.None, bool invertedSmoothness = false)
            {
                if (binding == null)
                {
                    return null;
                }

                return new MaterialPbrTextureSlot
                {
                    PropertyName = binding.PropertyName,
                    Scale = binding.Scale,
                    Offset = binding.Offset,
                    Packing = packing,
                    IsInvertedSmoothness = invertedSmoothness,
                    HasAssignedTexture = binding.HasAssignedTexture,
                    TextureName = string.IsNullOrEmpty(binding.TextureName) ? null : binding.TextureName
                };
            }

            var baseBinding = GetTextureBinding("BaseColor");
            var normalBinding = GetTextureBinding("Normal");
            var maskBinding = GetTextureBinding("MetallicRoughness") ?? GetTextureBinding("MaskMap");
            var occBinding = GetTextureBinding("Occlusion");
            var emissionBinding = GetTextureBinding("Emission");
            var specBinding = GetTextureBinding("Specular");

            bool invertedSmoothness = maskBinding?.PackedLayout?.Kind is PackedChannelMapKind.GltfMetallicRoughness
                or PackedChannelMapKind.OrmMap
                or PackedChannelMapKind.RmaMap
                or PackedChannelMapKind.MraoMap;

            return new MaterialPbrSurface
            {
                Reconstructed = this,
                MaterialName = MaterialName,
                ShaderName = ShaderName,
                ShaderFamily = ShaderFamily,
                SubFamily = SubFamily,
                SubFamilyLabel = SubFamilyLabel,
                Workflow = Workflow,
                AlphaMode = AlphaMode,
                IsUnlit = IsUnlit,
                IsDoubleSided = IsDoubleSided,
                IsFromShaderDefaults = IsFromShaderDefaults,
                CanRenderVisualPreview = CanRenderVisualPreview,
                VisualPreviewUnavailableReason = VisualPreviewUnavailableReason,
                BaseColor = BaseColor,
                BaseColorScale = baseBinding?.Scale ?? SysVec2.One,
                BaseColorOffset = baseBinding?.Offset ?? SysVec2.Zero,
                Metallic = Metallic,
                Roughness = Roughness,
                Smoothness = Smoothness,
                MetallicRemapMin = MetallicRemapMin,
                MetallicRemapMax = MetallicRemapMax,
                SmoothnessRemapMin = SmoothnessRemapMin,
                SmoothnessRemapMax = SmoothnessRemapMax,
                AoRemapMin = AoRemapMin,
                AoRemapMax = AoRemapMax,
                NormalScale = NormalStrength,
                OcclusionStrength = AmbientOcclusion,
                EmissionColor = Emission,
                EmissiveExposureWeight = EmissiveExposureWeight,
                AlphaCutoff = AlphaCutoff,
                ClearCoat = ClearCoat,
                ClearCoatRoughness = ClearCoatRoughness,
                SpecularColor = Specular,
                Transmission = Transmission,
                Ior = Ior,
                MaskPacking = MaskPacking,
                HdrpLit = HdrpLit,
                BaseColorSlot = ToLegacySlot(baseBinding),
                NormalSlot = ToLegacySlot(normalBinding),
                MetallicRoughnessOrMaskSlot = ToLegacySlot(maskBinding, MaskPacking, invertedSmoothness),
                OcclusionSlot = ToLegacySlot(occBinding),
                EmissionSlot = ToLegacySlot(emissionBinding),
                SpecularSlot = ToLegacySlot(specBinding, MaskMapPackingKind.SpecularAlphaSmoothness),
                PreservedVisualChannels = PreservedVisualChannels,
                ApproximatedFeatures = ApproximatedFeatures,
                UnsupportedFeatures = UnsupportedFeatures,
                UnmappedTextureSlots = UnmappedTextureSlots,
                Composite = Composite
            };
        }
    }
}
