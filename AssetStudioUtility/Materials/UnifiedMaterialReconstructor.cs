#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SysVec2 = System.Numerics.Vector2;
using SysVec3 = System.Numerics.Vector3;
using SysVec4 = System.Numerics.Vector4;

namespace AssetStudio
{
    public static class UnifiedMaterialReconstructor
    {
        private static readonly HashSet<string> KnownStandardColorProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "_Color", "_BaseColor", "_UnlitColor", "_BaseColor0", "_TintColor", "_MainColor",
            "_AlbedoColor", "_Albedo", "_DiffuseColor", "_Tint", "_SurfaceColor", "_WaterColor",
            "_ShallowColor", "_DeepColor", "_EmissionColor", "_EmissiveColor", "_EmissiveColorLDR",
            "_GlowColor", "_SpecColor", "_SpecularColor", "_SubsurfaceColor", "_DiffusionProfileAsset",
            "_CoatMaskColor", "_DetailColor", "_DetailAlbedoMap_ST", "_MainTex_ST", "_BaseMap_ST",
            "_BaseColorMap_ST", "_ThicknessRemap", "_IridescenceThicknessRemap"
        };

        private static readonly string[] RenderStateDecisionProperties =
        {
            "_Mode", "_Blend", "_BlendMode", "_Surface", "_SurfaceType",
            "_AlphaCutoffEnable", "_TransparentDepthPrepassEnable", "_TransparentDepthPostpassEnable", "_TransparentBackfaceEnable",
            "_Cull", "_CullMode", "_CullModeForward", "_RenderFace", "_DoubleSidedEnable",
            "_ZWrite", "_TransparentZWrite", "_ZTest",
            "_SrcBlend", "_DstBlend", "_SrcBlendAlpha", "_DstBlendAlpha",
            "_BlendOp", "_BlendOpAlpha", "_ColorMask", "_AlphaToMask", "_QueueOffset",
            "_BlendModePreserveSpecular", "_EnableBlendModePreserveSpecularLighting", "_DistortionEnabled"
        };
        private static readonly HashSet<string> KnownStandardNumericProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "_Metallic", "_Metalness", "_Metallic0",
            "_Smoothness", "_Glossiness", "_GlossMapScale", "_Smoothness0",
            "_Roughness", "_GlossRoughness", "_Shininess",
            "_BumpScale", "_NormalScale", "_NormalStrength", "_NormalIntensity", "_NormalScale0",
            "_OcclusionStrength", "_AOStrength", "_AmbientOcclusion",
            "_Cutoff", "_AlphaCutoff", "_ClipThreshold", "_AlphaClipThreshold", "_AlphaCutoffEnable", "_AlphaClip",
            "_MetallicRemapMin", "_MetallicRemapMax", "_SmoothnessRemapMin", "_SmoothnessRemapMax",
            "_AORemapMin", "_AORemapMax",
            "_CoatMask", "_ClearCoatMask", "_ClearCoatSmoothness", "_CoatSmoothness", "_ClearCoat",
            "_Parallax", "_HeightAmplitude", "_Height", "_HeightCenter", "_HeightTransition",
            "_DetailNormalMapScale", "_DetailNormalScale", "_DetailAlbedoScale", "_DetailSmoothnessScale",
            "_Anisotropy",
            "_SubsurfaceMask", "_DiffusionProfileHash",
            "_Thickness", "_Transmission", "_TransmissionFactor", "_TransmissionMask", "_TransmissionEnable",
            "_IOR", "_Ior", "_IndexOfRefraction", "_RefractionIndex",
            "_EmissiveIntensity", "_EmissiveIntensityUnit", "_EmissionIntensity", "_EmissionStrength", "_EmissiveExposureWeight", "_UseEmissiveIntensity",
            "_RefractionModel", "_TransparentDepthPrepassEnable", "_TransparentDepthPostpassEnable", "_TransparentBackfaceEnable",
            "_MaterialID", "_Mode", "_Surface", "_SurfaceType", "_Blend", "_BlendMode",
            "_SrcBlend", "_DstBlend", "_SrcBlendAlpha", "_DstBlendAlpha", "_AlphaSrcBlend", "_AlphaDstBlend",
            "_BlendOp", "_BlendOpAlpha",
            "_Cull", "_CullMode", "_CullModeForward", "_RenderFace", "_DoubleSidedEnable", "_DoubleSidedNormalMode",
            "_ZWrite", "_ZWriteControl", "_TransparentZWrite", "_ZTest", "_ZTestDepthEqualForOpaque", "_ZTestGBuffer", "_ZTestTransparent",
            "_AlphaToMask", "_ColorMask", "_QueueOffset",
            "_Stencil", "_StencilRef", "_StencilComp", "_StencilOp", "_StencilPass", "_StencilFail", "_StencilZFail",
            "_StencilReadMask", "_StencilWriteMask",
            "_SmoothnessTextureChannel", "_SpecularHighlights", "_GlossyReflections", "_EnvironmentReflections",
            "_ReceiveShadows", "_WorkflowMode", "_UVSec", "_UVBase", "_UVBase0", "_UVDetail", "_UVEmissive",
            "_UVBump", "_UVNormal", "_UVMask", "_UVSpecular", "_UVOcclusion", "_UVClearCoat", "_UVHeight",
            "_Detail", "_EnableFogOnTransparent", "_EnableBlendModePreserveSpecularLighting",
            "_BlendModePreserveSpecular", "_DistortionEnabled",
            "_RenderQueueType", "_TransparentSortPriority", "_SupportDecals", "_ReceivesSSR", "_ReceivesSSRTransparent",
            "_LayerCount", "_UseHeightBasedBlend", "_UseMainLayerInfluence", "_VertexColorMode",
            "_IridescenceMask", "_IridescenceThickness", "_Opacity"
        };

        private static readonly string[] BaseColorOrderDefault =
        {
            "_BaseColor", "_Color", "_BaseColor0", "_UnlitColor", "_TintColor", "_MainColor",
            "_AlbedoColor", "_Albedo", "_DiffuseColor", "_Tint", "_SurfaceColor",
            "_WaterColor", "_ShallowColor", "_DeepColor"
        };

        private static readonly string[] BaseColorOrderHdrpUnlit =
        {
            "_UnlitColor", "_BaseColor", "_Color", "_TintColor", "_MainColor"
        };

        private static readonly string[] BaseColorOrderWater =
        {
            "_ShallowColor", "_DeepColor", "_WaterColor", "_TintColor", "_SurfaceColor"
        };

        private static readonly string[] BaseColorTexSlotsDefault =
        {
            "_BaseMap", "_BaseColorMap", "_BASE_COLOR_MAP", "_Base_Color_Map", "_MainTex",
            "_UnlitColorMap", "_BaseColorMap0", "_AlbedoMap", "_Albedo", "_BaseColorTexture",
            "_Diffuse", "_DiffuseMap", "_DiffuseTex", "_MainTexture", "_BaseColorTex",
            "_AlbedoTex", "_LeafTex", "_LeavesMap", "_LeavesTex", "_FoliageTex", "_FoliageMap",
            "_BarkTex", "_Texture", "texture", "Texture", "_FaceTex", "_BaseEyeIrisMap",
            "_EyeIrisMap", "_IrisMap", "_IrisTex", "_EyeTex", "_EyeMap", "_BaseEyeWhiteMap",
            "_Layer0Albedo", "_Splat0"
        };

        private static readonly string[] BaseColorTexSlotsHdrp =
        {
            "_BaseColorMap", "_BASE_COLOR_MAP", "_Base_Color_Map", "_BaseColorMap0",
            "_UnlitColorMap", "_BaseMap", "_MainTex", "_AlbedoMap", "_Albedo",
            "_Diffuse", "_DiffuseMap", "_LeafTex", "_LeavesMap", "_LeavesTex",
            "_FoliageTex", "_FoliageMap", "_BarkTex"
        };

        private static readonly string[] BaseColorTexSlotsHdrpUnlit =
        {
            "_UnlitColorMap", "_BaseColorMap", "_BaseMap", "_MainTex"
        };

        private static readonly string[] NormalTexSlots =
        {
            "_BumpMap", "_NormalMap", "_NormalMap0", "_Normal", "_NormalTex",
            "_normalTexture", "_NORMAL_TEX", "_Bump", "Normal", "normal", "_Normal0",
            "_RockDetailNormal"
        };

        private static readonly string[] HdrpMaskTexSlots = { "_MaskMap", "_MaskMap0", "_Mask0" };

        private static readonly string[] MetallicGlossTexSlots =
        {
            "_MetallicGlossMap", "_MetallicMap", "_MetalnessMap", "_MetallicRoughnessMap",
            "_ORMMap", "_ARMMap", "_RMAMap", "_RMAOMap", "_MRAOMap"
        };

        private static readonly string[] SpecularGlossTexSlots =
        {
            "_SpecGlossMap", "_SpecularColorMap", "_SpecularMap", "_SpecMap"
        };

        private static readonly string[] RoughnessTexSlots =
        {
            "_RoughnessMap", "_SmoothnessMap", "_GlossMap", "_RoughnessTex"
        };

        private static readonly string[] OcclusionTexSlots =
        {
            "_OcclusionMap", "_AOMap", "_AmbientOcclusionMap", "_Occlusion", "_AO"
        };

        private static readonly string[] EmissionTexSlots =
        {
            "_EmissionMap", "_EmissiveColorMap", "_EmissiveMap", "_EmissionTex",
            "_GlowMap", "_Emission", "_emission"
        };

        private static readonly string[] HeightTexSlots = { "_ParallaxMap", "_HeightMap", "_HeightMap0", "_DispMap", "_DisplacementMap" };
        private static readonly string[] DetailAlbedoTexSlots = { "_DetailAlbedoMap", "_DetailMap", "_DetailMap0" };
        private static readonly string[] DetailNormalTexSlots = { "_DetailNormalMap", "_RockDetailNormal" };
        private static readonly string[] DetailMaskTexSlots = { "_DetailMask" };
        private static readonly string[] ClearCoatTexSlots = { "_CoatMaskMap", "_ClearCoatMap" };
        private static readonly string[] AnisotropyTexSlots = { "_AnisotropyMap", "_TangentMap" };
        private static readonly string[] TransmissionTexSlots = { "_TransmissionMaskMap", "_ThicknessMap" };
        private static readonly string[] SubsurfaceTexSlots = { "_SubsurfaceMaskMap", "_ThicknessMap" };

        private static readonly HashSet<string> NormalSlotNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "_BumpMap", "_NormalMap", "_NormalMap0", "_Normal", "_NormalTex", "_normalTexture",
            "_NORMAL_TEX", "_Bump", "Normal", "normal", "_Normal0",
            "_DetailNormalMap", "_RockDetailNormal", "_BentNormalMap", "_CoatNormalMap"
        };

        private static readonly HashSet<string> LinearDataSlotNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "_BumpMap", "_NormalMap", "_NormalMap0", "_Normal", "_NormalTex", "_normalTexture",
            "_NORMAL_TEX", "_Bump", "Normal", "normal", "_Normal0",
            "_DetailNormalMap", "_RockDetailNormal", "_BentNormalMap", "_CoatNormalMap",
            "_MaskMap", "_MaskMap0", "_Mask0",
            "_MetallicGlossMap", "_MetallicMap", "_MetalnessMap", "_MetallicRoughnessMap",
            "_ORMMap", "_ARMMap", "_RMAMap", "_RMAOMap", "_MRAOMap",
            "_RoughnessMap", "_SmoothnessMap", "_GlossMap", "_RoughnessTex",
            "_OcclusionMap", "_AOMap", "_AmbientOcclusionMap", "_Occlusion", "_AO",
            "_ParallaxMap", "_HeightMap", "_HeightMap0", "_DispMap", "_DisplacementMap",
            "_DetailMask", "_DetailMap", "_DetailMap0",
            "_CoatMaskMap", "_ClearCoatMap", "_SubsurfaceMaskMap", "_ThicknessMap",
            "_TransmissionMaskMap", "_AnisotropyMap", "_TangentMap", "_IridescenceMaskMap",
            "_IridescenceThicknessMap", "_LayerMaskMap"
        };

        private sealed class CollectedMaterialState
        {
            public List<Material> Chain { get; } = new();
            public Dictionary<string, (Color Value, MaterialPropertySource Source)> Colors { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, (float Value, MaterialPropertySource Source)> Floats { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, (int Value, MaterialPropertySource Source)> Ints { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, (UnityTexEnv Value, Material Owner, MaterialPropertySource Source)> TexEnvs { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> ValidKeywords { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> InvalidKeywords { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<string> ModifiedProperties { get; } = new();
            public uint ModifiedPropertiesMask { get; set; }
            public List<string> LockedProperties { get; } = new();
            public List<BuildTextureStackReference> BuildTextureStacks { get; } = new();
            public int RenderQueue { get; set; } = -1;
            public bool HasCustomRenderQueue { get; set; }
            public MaterialPropertySource RenderQueueSource { get; set; } = MaterialPropertySource.FallbackDefault;
            public Shader? Shader { get; set; }
            public bool ShaderCullOff { get; set; }
        }

        public static ReconstructedMaterial Reconstruct(
            Material material,
            MaterialInstanceOverrides? instanceOverrides = null,
            string? resolvedShaderName = null,
            IReadOnlyDictionary<string, Texture2D>? resolvedTextures = null,
            Func<PPtr<Material>, Material?>? parentResolver = null,
            Func<PPtr<Shader>, Shader?>? shaderResolver = null)
        {
            ArgumentNullException.ThrowIfNull(material);

            IReadOnlyDictionary<string, Texture?>? widenedTextures = null;
            if (resolvedTextures != null && resolvedTextures.Count > 0)
            {
                var dict = new Dictionary<string, Texture?>(resolvedTextures.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in resolvedTextures)
                {
                    dict[kv.Key] = kv.Value;
                }
                widenedTextures = dict;
            }

            return ReconstructWithTextures(material, instanceOverrides, resolvedShaderName, widenedTextures, parentResolver, shaderResolver);
        }

        public static ReconstructedMaterial Reconstruct(
            Material material,
            Func<Material, PPtr<Material>, Material?> ownerAwareParentResolver,
            MaterialInstanceOverrides? instanceOverrides = null,
            string? resolvedShaderName = null,
            IReadOnlyDictionary<string, Texture2D>? resolvedTextures = null,
            Func<PPtr<Shader>, Shader?>? shaderResolver = null)
        {
            ArgumentNullException.ThrowIfNull(material);
            ArgumentNullException.ThrowIfNull(ownerAwareParentResolver);

            IReadOnlyDictionary<string, Texture?>? widenedTextures = null;
            if (resolvedTextures != null && resolvedTextures.Count > 0)
            {
                var dict = new Dictionary<string, Texture?>(resolvedTextures.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in resolvedTextures)
                {
                    dict[kv.Key] = kv.Value;
                }
                widenedTextures = dict;
            }

            return ReconstructWithTextures(material, ownerAwareParentResolver, instanceOverrides, resolvedShaderName, widenedTextures, shaderResolver);
        }

        public static ReconstructedMaterial ReconstructWithTextures(
            Material material,
            MaterialInstanceOverrides? instanceOverrides = null,
            string? resolvedShaderName = null,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures = null,
            Func<PPtr<Material>, Material?>? parentResolver = null,
            Func<PPtr<Shader>, Shader?>? shaderResolver = null)
            => ReconstructWithTexturesCore(material, instanceOverrides, resolvedShaderName, resolvedTextures, parentResolver, ownerAwareParentResolver: null, shaderResolver);

        public static ReconstructedMaterial ReconstructWithTextures(
            Material material,
            Func<Material, PPtr<Material>, Material?> ownerAwareParentResolver,
            MaterialInstanceOverrides? instanceOverrides = null,
            string? resolvedShaderName = null,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures = null,
            Func<PPtr<Shader>, Shader?>? shaderResolver = null)
        {
            ArgumentNullException.ThrowIfNull(ownerAwareParentResolver);
            return ReconstructWithTexturesCore(material, instanceOverrides, resolvedShaderName, resolvedTextures, parentResolver: null, ownerAwareParentResolver, shaderResolver);
        }

        private static ReconstructedMaterial ReconstructWithTexturesCore(
            Material material,
            MaterialInstanceOverrides? instanceOverrides,
            string? resolvedShaderName,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures,
            Func<PPtr<Material>, Material?>? parentResolver,
            Func<Material, PPtr<Material>, Material?>? ownerAwareParentResolver,
            Func<PPtr<Shader>, Shader?>? shaderResolver)
        {
            ArgumentNullException.ThrowIfNull(material);

            var state = CollectVariantChain(material, instanceOverrides, parentResolver, ownerAwareParentResolver, shaderResolver);
            var effectiveShaderName = ResolveShaderName(state.Shader, resolvedShaderName);
            var shaderMetadata = ShaderPropertyMetadata.GetOrCreate(state.Shader);
            var shaderDefaults = BuildShaderDefaultsMap(state.Shader);

            var flatColors = new Dictionary<string, Color>(state.Colors.Count, StringComparer.OrdinalIgnoreCase);
            var colorSources = new Dictionary<string, MaterialPropertySource>(state.Colors.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in state.Colors)
            {
                flatColors[kv.Key] = kv.Value.Value;
                colorSources[kv.Key] = kv.Value.Source;
            }

            var flatFloats = new Dictionary<string, float>(state.Floats.Count + state.Ints.Count, StringComparer.OrdinalIgnoreCase);
            var floatSources = new Dictionary<string, MaterialPropertySource>(state.Floats.Count + state.Ints.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in state.Floats)
            {
                flatFloats[kv.Key] = kv.Value.Value;
                floatSources[kv.Key] = kv.Value.Source;
            }
            foreach (var kv in state.Ints)
            {
                if (!flatFloats.ContainsKey(kv.Key))
                {
                    flatFloats[kv.Key] = kv.Value.Value;
                    floatSources[kv.Key] = kv.Value.Source;
                }
            }

            var flatInts = new Dictionary<string, int>(state.Ints.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in state.Ints)
            {
                flatInts[kv.Key] = kv.Value.Value;
            }

            var flatTexEnvs = new Dictionary<string, UnityTexEnv>(state.TexEnvs.Count, StringComparer.OrdinalIgnoreCase);
            var texSources = new Dictionary<string, MaterialPropertySource>(state.TexEnvs.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in state.TexEnvs)
            {
                flatTexEnvs[kv.Key] = kv.Value.Value;
                texSources[kv.Key] = kv.Value.Source;
            }

            var resolvedTexObjects = new Dictionary<string, Texture?>(StringComparer.OrdinalIgnoreCase);
            if (resolvedTextures != null)
            {
                foreach (var kv in resolvedTextures)
                {
                    resolvedTexObjects[kv.Key] = kv.Value;
                }
            }
            foreach (var kv in state.TexEnvs)
            {
                if (!resolvedTexObjects.ContainsKey(kv.Key) && kv.Value.Value.m_Texture != null && !kv.Value.Value.m_Texture.IsNull)
                {
                    if (TryGetPPtrSafe(kv.Value.Value.m_Texture, out var texObj) && texObj != null)
                    {
                        resolvedTexObjects[kv.Key] = texObj;
                    }
                }
            }

            var effectiveOverrides = instanceOverrides != null
                ? instanceOverrides with
                {
                    VariantParentChainLength = Math.Max(instanceOverrides.VariantParentChainLength, Math.Max(0, state.Chain.Count - 1)),
                    ModifiedProperties = instanceOverrides.ModifiedProperties ?? state.ModifiedProperties,
                    LockedProperties = instanceOverrides.LockedProperties ?? state.LockedProperties
                }
                : null;

            return ReconstructCore(
                materialName: material.m_Name ?? string.Empty,
                sourceFile: material.assetsFile?.fileName ?? string.Empty,
                pathId: material.m_PathID,
                shader: state.Shader,
                shaderName: effectiveShaderName,
                shaderMetadata: shaderMetadata,
                shaderDefaults: shaderDefaults,
                unityVersion: material.version ?? Array.Empty<int>(),
                colors: flatColors,
                colorSources: colorSources,
                floats: flatFloats,
                floatSources: floatSources,
                ints: flatInts,
                texEnvs: flatTexEnvs,
                texSources: texSources,
                resolvedTextures: resolvedTexObjects,
                validKeywords: state.ValidKeywords,
                invalidKeywords: state.InvalidKeywords,
                tags: state.Tags,
                modifiedProperties: state.ModifiedProperties,
                modifiedPropertiesMask: state.ModifiedPropertiesMask,
                lockedProperties: state.LockedProperties,
                buildTextureStacks: state.BuildTextureStacks,
                variantChainLength: Math.Max(0, state.Chain.Count - 1),
                renderQueue: state.RenderQueue,
                renderQueueSource: state.RenderQueueSource,
                shaderCullOff: state.ShaderCullOff || material.m_DoubleSidedGI,
                isFromShaderDefaults: false,
                instanceOverrides: effectiveOverrides,
                composite: shaderMetadata?.ClassifyComposite(material) ?? ShaderCompositeClassification.None);
        }

        public static ReconstructedMaterial ReconstructFromMergedProperties(
            string materialName,
            string? shaderName,
            IReadOnlyDictionary<string, Color>? colors = null,
            IReadOnlyDictionary<string, float>? floats = null,
            IReadOnlyDictionary<string, int>? ints = null,
            IReadOnlyDictionary<string, UnityTexEnv>? texEnvs = null,
            IEnumerable<string>? keywords = null,
            IReadOnlyDictionary<string, string>? tags = null,
            int renderQueue = -1,
            Shader? shader = null,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures = null,
            int[]? unityVersion = null,
            MaterialInstanceOverrides? instanceOverrides = null,
            string sourceFile = "",
            long pathId = 0,
            bool isFromShaderDefaults = false)
        {
            var effectiveShaderName = ResolveShaderName(shader, shaderName);
            var shaderMetadata = ShaderPropertyMetadata.GetOrCreate(shader);
            var shaderDefaults = BuildShaderDefaultsMap(shader);

            var colorDict = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            var colorSources = new Dictionary<string, MaterialPropertySource>(StringComparer.OrdinalIgnoreCase);
            if (colors != null)
            {
                foreach (var kv in colors)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        colorDict[kv.Key] = kv.Value;
                        colorSources[kv.Key] = isFromShaderDefaults ? MaterialPropertySource.ShaderDefault : MaterialPropertySource.Authored;
                    }
                }
            }

            var floatDict = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var floatSources = new Dictionary<string, MaterialPropertySource>(StringComparer.OrdinalIgnoreCase);
            if (floats != null)
            {
                foreach (var kv in floats)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        floatDict[kv.Key] = kv.Value;
                        floatSources[kv.Key] = isFromShaderDefaults ? MaterialPropertySource.ShaderDefault : MaterialPropertySource.Authored;
                    }
                }
            }

            var intDict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (ints != null)
            {
                foreach (var kv in ints)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        intDict[kv.Key] = kv.Value;
                        if (!floatDict.ContainsKey(kv.Key))
                        {
                            floatDict[kv.Key] = kv.Value;
                            floatSources[kv.Key] = isFromShaderDefaults ? MaterialPropertySource.ShaderDefault : MaterialPropertySource.Authored;
                        }
                    }
                }
            }

            var texDict = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
            var texSources = new Dictionary<string, MaterialPropertySource>(StringComparer.OrdinalIgnoreCase);
            if (texEnvs != null)
            {
                foreach (var kv in texEnvs)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    {
                        texDict[kv.Key] = kv.Value;
                        texSources[kv.Key] = isFromShaderDefaults ? MaterialPropertySource.ShaderDefault : MaterialPropertySource.Authored;
                    }
                }
            }

            var resolvedTexObjects = new Dictionary<string, Texture?>(StringComparer.OrdinalIgnoreCase);
            if (resolvedTextures != null)
            {
                foreach (var kv in resolvedTextures)
                {
                    resolvedTexObjects[kv.Key] = kv.Value;
                }
            }

            var validKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (keywords != null)
            {
                foreach (var kw in keywords)
                {
                    if (!string.IsNullOrWhiteSpace(kw))
                    {
                        validKeywords.Add(kw.Trim());
                    }
                }
            }

            var tagDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (tags != null)
            {
                foreach (var kv in tags)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        tagDict[kv.Key] = kv.Value;
                    }
                }
            }

            if (instanceOverrides != null)
            {
                ApplyInstanceOverrides(instanceOverrides, colorDict, colorSources, floatDict, floatSources, intDict, texDict, texSources);
            }

            bool shaderCullOff = shader != null && IsFixedShaderCullOff(shader);

            return ReconstructCore(
                materialName: materialName ?? string.Empty,
                sourceFile: sourceFile ?? string.Empty,
                pathId: pathId,
                shader: shader,
                shaderName: effectiveShaderName,
                shaderMetadata: shaderMetadata,
                shaderDefaults: shaderDefaults,
                unityVersion: unityVersion ?? Array.Empty<int>(),
                colors: colorDict,
                colorSources: colorSources,
                floats: floatDict,
                floatSources: floatSources,
                ints: intDict,
                texEnvs: texDict,
                texSources: texSources,
                resolvedTextures: resolvedTexObjects,
                validKeywords: validKeywords,
                invalidKeywords: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                tags: tagDict,
                modifiedProperties: instanceOverrides?.ModifiedProperties ?? Array.Empty<string>(),
                modifiedPropertiesMask: 0,
                lockedProperties: instanceOverrides?.LockedProperties ?? Array.Empty<string>(),
                buildTextureStacks: Array.Empty<BuildTextureStackReference>(),
                variantChainLength: instanceOverrides?.VariantParentChainLength ?? 0,
                renderQueue: renderQueue,
                renderQueueSource: renderQueue >= 0 ? MaterialPropertySource.Authored : MaterialPropertySource.FallbackDefault,
                shaderCullOff: shaderCullOff,
                isFromShaderDefaults: isFromShaderDefaults,
                instanceOverrides: instanceOverrides,
                composite: ShaderCompositeClassification.None);
        }

        private static CollectedMaterialState CollectVariantChain(
            Material rootMaterial,
            MaterialInstanceOverrides? instanceOverrides,
            Func<PPtr<Material>, Material?>? parentResolver,
            Func<Material, PPtr<Material>, Material?>? ownerAwareParentResolver,
            Func<PPtr<Shader>, Shader?>? shaderResolver)
        {
            var state = new CollectedMaterialState();
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            var seenModified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenLocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenStacks = new HashSet<string>(StringComparer.Ordinal);
            var explicitValid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var explicitInvalid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Material? current = rootMaterial;
            int hop = 0;
            while (current != null && visited.Add(current))
            {
                state.Chain.Add(current);
                var origin = hop == 0 ? MaterialPropertySource.Authored : MaterialPropertySource.InheritedFromVariant;

                if (state.Shader == null && current.m_Shader != null && !current.m_Shader.IsNull)
                {
                    Shader? resolved = shaderResolver?.Invoke(current.m_Shader);
                    if (resolved == null)
                    {
                        TryGetPPtrSafe(current.m_Shader, out resolved);
                    }
                    if (resolved != null)
                    {
                        state.Shader = resolved;
                        state.ShaderCullOff = IsFixedShaderCullOff(resolved);
                    }
                }

                if (!state.HasCustomRenderQueue && current.m_CustomRenderQueue >= 0)
                {
                    state.RenderQueue = current.m_CustomRenderQueue;
                    state.HasCustomRenderQueue = true;
                    state.RenderQueueSource = origin;
                }

                if (current.m_SavedProperties?.m_Colors is { } colors)
                {
                    foreach (var kv in colors)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            state.Colors.TryAdd(kv.Key, (kv.Value, origin));
                        }
                    }
                }

                if (current.m_SavedProperties?.m_Floats is { } floats)
                {
                    foreach (var kv in floats)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            state.Floats.TryAdd(kv.Key, (kv.Value, origin));
                        }
                    }
                }

                if (current.m_SavedProperties?.m_Ints is { } ints)
                {
                    foreach (var kv in ints)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            state.Ints.TryAdd(kv.Key, (kv.Value, origin));
                        }
                    }
                }

                if (current.m_SavedProperties?.m_TexEnvs is { } texEnvs)
                {
                    foreach (var kv in texEnvs)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null)
                        {
                            continue;
                        }

                        if (!state.TexEnvs.TryGetValue(kv.Key, out var existing))
                        {
                            state.TexEnvs[kv.Key] = (kv.Value, current, origin);
                        }
                        else if (existing.Value.m_Texture == null || existing.Value.m_Texture.IsNull)
                        {
                            var merged = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(existing.Value, kv.Value);
                            if (merged.m_Texture != null && !merged.m_Texture.IsNull)
                            {
                                state.TexEnvs[kv.Key] = (merged, current, existing.Source);
                            }
                        }
                    }
                }

                // Track invalid keywords closer to the child so an invalidated keyword on a variant
                // suppresses the same keyword inherited from an ancestor, while a closer valid keyword wins.
                if (current.m_InvalidKeywords is { } invalidKws)
                {
                    foreach (var kw in invalidKws)
                    {
                        if (string.IsNullOrWhiteSpace(kw)) continue;
                        var trimmed = kw.Trim();
                        state.InvalidKeywords.Add(trimmed);
                        if (!explicitValid.Contains(trimmed))
                        {
                            explicitInvalid.Add(trimmed);
                        }
                    }
                }

                if (current.m_ValidKeywords is { } validKws)
                {
                    foreach (var kw in validKws)
                    {
                        if (string.IsNullOrWhiteSpace(kw)) continue;
                        var trimmed = kw.Trim();
                        if (!explicitInvalid.Contains(trimmed))
                        {
                            explicitValid.Add(trimmed);
                            state.ValidKeywords.Add(trimmed);
                        }
                    }
                }

                if (current.stringTagMap is { } tags)
                {
                    foreach (var kv in tags)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            state.Tags.TryAdd(kv.Key, kv.Value);
                        }
                    }
                }

                if (current.m_ModifiedSerializedProperties is { } modified)
                {
                    foreach (var prop in modified)
                    {
                        if (!string.IsNullOrWhiteSpace(prop) && seenModified.Add(prop))
                        {
                            state.ModifiedProperties.Add(prop);
                        }
                    }
                }

                if (hop == 0)
                {
                    state.ModifiedPropertiesMask = current.m_ModifiedSerializedPropertiesMask;
                }

                if (current.m_LockedProperties is { } locked)
                {
                    foreach (var prop in locked)
                    {
                        if (!string.IsNullOrWhiteSpace(prop) && seenLocked.Add(prop))
                        {
                            state.LockedProperties.Add(prop);
                        }
                    }
                }

                if (current.m_BuildTextureStacks is { } stacks)
                {
                    foreach (var stack in stacks)
                    {
                        if (stack == null) continue;
                        string key = $"{stack.groupName}\0{stack.itemName}";
                        if (seenStacks.Add(key))
                        {
                            state.BuildTextureStacks.Add(stack);
                        }
                    }
                }

                var parentPtr = current.m_Parent;
                if (parentPtr == null || parentPtr.IsNull)
                {
                    break;
                }

                Material? nextParent = ownerAwareParentResolver != null
                    ? ownerAwareParentResolver(current, parentPtr)
                    : parentResolver?.Invoke(parentPtr);
                if (nextParent == null)
                {
                    TryGetPPtrSafe(parentPtr, out nextParent);
                }

                current = nextParent;
                hop++;
            }

            if (instanceOverrides != null)
            {
                if (instanceOverrides.ColorOverrides != null)
                {
                    foreach (var kv in instanceOverrides.ColorOverrides)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            state.Colors[kv.Key] = (kv.Value, MaterialPropertySource.InstanceOverride);
                        }
                    }
                }
                if (instanceOverrides.FloatOverrides != null)
                {
                    foreach (var kv in instanceOverrides.FloatOverrides)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            state.Floats[kv.Key] = (kv.Value, MaterialPropertySource.InstanceOverride);
                        }
                    }
                }
                if (instanceOverrides.IntOverrides != null)
                {
                    foreach (var kv in instanceOverrides.IntOverrides)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            state.Ints[kv.Key] = (kv.Value, MaterialPropertySource.InstanceOverride);
                            state.Floats[kv.Key] = (kv.Value, MaterialPropertySource.InstanceOverride);
                        }
                    }
                }
                if (instanceOverrides.TextureOverrides != null)
                {
                    foreach (var kv in instanceOverrides.TextureOverrides)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        {
                            state.TexEnvs[kv.Key] = (kv.Value, rootMaterial, MaterialPropertySource.InstanceOverride);
                        }
                    }
                }
            }

            return state;
        }

        private static void ApplyInstanceOverrides(
            MaterialInstanceOverrides overrides,
            Dictionary<string, Color> colors,
            Dictionary<string, MaterialPropertySource> colorSources,
            Dictionary<string, float> floats,
            Dictionary<string, MaterialPropertySource> floatSources,
            Dictionary<string, int> ints,
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, MaterialPropertySource> texSources)
        {
            if (overrides.ColorOverrides != null)
            {
                foreach (var kv in overrides.ColorOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        colors[kv.Key] = kv.Value;
                        colorSources[kv.Key] = MaterialPropertySource.InstanceOverride;
                    }
                }
            }
            if (overrides.FloatOverrides != null)
            {
                foreach (var kv in overrides.FloatOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        floats[kv.Key] = kv.Value;
                        floatSources[kv.Key] = MaterialPropertySource.InstanceOverride;
                    }
                }
            }
            if (overrides.IntOverrides != null)
            {
                foreach (var kv in overrides.IntOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        ints[kv.Key] = kv.Value;
                        floats[kv.Key] = kv.Value;
                        floatSources[kv.Key] = MaterialPropertySource.InstanceOverride;
                    }
                }
            }
            if (overrides.TextureOverrides != null)
            {
                foreach (var kv in overrides.TextureOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    {
                        texEnvs[kv.Key] = kv.Value;
                        texSources[kv.Key] = MaterialPropertySource.InstanceOverride;
                    }
                }
            }
        }

        private sealed class ReconstructionContext
        {
            public required string ShaderName { get; init; }
            public required string MaterialName { get; init; }
            public required ShaderPreviewSubFamily SubFamily { get; init; }
            public required MaterialRenderPipelineKind Pipeline { get; init; }
            public required int[] UnityVersion { get; init; }
            public required bool IsHdrp { get; init; }
            public required bool IsUrp { get; init; }
            public required bool IsWaterMaterial { get; init; }
            public required bool IsUnlit { get; init; }
            public required ShaderPropertyMetadata? ShaderMetadata { get; init; }
            public required Dictionary<string, SerializedProperty> ShaderDefaults { get; init; }
            public required Dictionary<string, Color> Colors { get; init; }
            public required Dictionary<string, MaterialPropertySource> ColorSources { get; init; }
            public required Dictionary<string, float> Floats { get; init; }
            public required Dictionary<string, MaterialPropertySource> FloatSources { get; init; }
            public required Dictionary<string, int> Ints { get; init; }
            public required Dictionary<string, UnityTexEnv> TexEnvs { get; init; }
            public required Dictionary<string, MaterialPropertySource> TexSources { get; init; }
            public required Dictionary<string, Texture?> ResolvedTextures { get; init; }
            public required HashSet<string> ValidKeywords { get; init; }
            public required Dictionary<string, string> Tags { get; init; }
            public required MaterialInstanceOverrides? InstanceOverrides { get; init; }
            public required int UvBase { get; init; }
            public required int UvDetail { get; init; }
            public required int UvEmissive { get; init; }
            public required int UvNormal { get; init; }
            public required int UvMask { get; init; }
            public required int UvSpec { get; init; }
            public required int UvOcc { get; init; }
            public required int UvCoat { get; init; }
            public required int UvHeight { get; init; }
            public List<MaterialPropertyDecision> Decisions { get; } = new();
            public List<string> Preserved { get; } = new(16);
            public List<string> Approximated { get; } = new(6);
            public List<string> Unsupported { get; } = new(6);
            public List<string> UnmappedSlots { get; } = new();
            public List<MaterialPropertyRecord> UnknownProps { get; } = new();
            public List<PackedChannelLayout> PackedLayouts { get; } = new();
            public Dictionary<string, MaterialTextureBinding> SlotBindings { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<MaterialTextureBinding> AllBindings { get; } = new();
            public HashSet<string> ConsumedSlotNames { get; } = new(StringComparer.OrdinalIgnoreCase);
            public bool HasPbrScalar { get; set; }

            public MaterialTextureBinding BindSlot(string propertyName, string targetSlot, int uvChannel, float normalScale = 1f, bool isNormalSlot = false)
            {
                ConsumedSlotNames.Add(propertyName);
                var binding = CreateTextureBinding(
                    propertyName, targetSlot, TexEnvs, TexSources, ResolvedTextures,
                    uvChannel, UnityVersion, Pipeline, ShaderName, ValidKeywords, Floats, normalScale, isNormalSlot);
                SlotBindings[targetSlot] = binding;
                if (binding.PackedLayout != null)
                {
                    PackedLayouts.Add(binding.PackedLayout);
                }
                return binding;
            }
        }

        private static ReconstructedMaterial ReconstructCore(
            string materialName,
            string sourceFile,
            long pathId,
            Shader? shader,
            string shaderName,
            ShaderPropertyMetadata? shaderMetadata,
            Dictionary<string, SerializedProperty> shaderDefaults,
            int[] unityVersion,
            Dictionary<string, Color> colors,
            Dictionary<string, MaterialPropertySource> colorSources,
            Dictionary<string, float> floats,
            Dictionary<string, MaterialPropertySource> floatSources,
            Dictionary<string, int> ints,
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, MaterialPropertySource> texSources,
            Dictionary<string, Texture?> resolvedTextures,
            HashSet<string> validKeywords,
            HashSet<string> invalidKeywords,
            Dictionary<string, string> tags,
            IReadOnlyList<string> modifiedProperties,
            uint modifiedPropertiesMask,
            IReadOnlyList<string> lockedProperties,
            IReadOnlyList<BuildTextureStackReference> buildTextureStacks,
            int variantChainLength,
            int renderQueue,
            MaterialPropertySource renderQueueSource,
            bool shaderCullOff,
            bool isFromShaderDefaults,
            MaterialInstanceOverrides? instanceOverrides,
            ShaderCompositeClassification composite)
        {
            var (subFamily, subLabel) = MaterialPbrApproximationResolver.ClassifySubFamily(shaderName, materialName);
            string shaderFamily = ShaderConversionClassifier.DescribeShaderFamily(shaderName);
            var pipeline = PackedChannelMapResolver.InferPipeline(shaderName, unityVersion);
            var pipelineProfile = IntermediateMaterialBuilder.ClassifyPipelineProfile(shaderName, subFamily);
            string versionLabel = PackedChannelMapResolver.FormatUnityVersion(unityVersion);

            if (subFamily == ShaderPreviewSubFamily.UtilityHiddenOrPostProcess)
            {
                return new ReconstructedMaterial
                {
                    MaterialName = materialName,
                    SourceFile = sourceFile,
                    PathId = pathId,
                    ShaderName = shaderName,
                    ShaderFamily = shaderFamily,
                    SubFamily = subFamily,
                    SubFamilyLabel = subLabel,
                    Pipeline = pipeline,
                    PipelineProfile = pipelineProfile,
                    Workflow = MaterialPbrWorkflow.UnsupportedUtility,
                    UnityVersion = unityVersion,
                    UnityVersionLabel = versionLabel,
                    RenderQueue = renderQueue,
                    Tags = tags,
                    ValidKeywords = validKeywords.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                    InvalidKeywords = invalidKeywords.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                    ModifiedSerializedProperties = modifiedProperties,
                    ModifiedSerializedPropertiesMask = modifiedPropertiesMask,
                    LockedProperties = lockedProperties,
                    BuildTextureStacks = buildTextureStacks,
                    VariantChainLength = variantChainLength,
                    IsFromShaderDefaults = isFromShaderDefaults,
                    CanRenderVisualPreview = false,
                    VisualPreviewUnavailableReason = "Hidden, post-process, or utility shader has no standalone material surface preview.",
                    InstanceOverrides = instanceOverrides,
                    Decisions = new[]
                    {
                        new MaterialPropertyDecision(
                            "Surface", "Workflow", MaterialPropertySource.InferredFromPipelineVersion,
                            shaderName, "UnsupportedUtility",
                            "Hidden, post-process, or utility shader has no standalone material surface preview.")
                    }
                };
            }

            int uvBase = ResolveUvChannel(floats, "_UVBase", "_UVBase0");
            int uvSec = ResolveUvChannel(floats, "_UVSec");
            var ctx = new ReconstructionContext
            {
                ShaderName = shaderName,
                MaterialName = materialName,
                SubFamily = subFamily,
                Pipeline = pipeline,
                UnityVersion = unityVersion,
                IsHdrp = MaterialPbrApproximationResolver.IsHdrpSubFamily(subFamily),
                IsUrp = MaterialPbrApproximationResolver.IsUrpSubFamily(subFamily),
                IsWaterMaterial = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass
                    && (MaterialPbrApproximationResolver.IsWaterName(shaderName) || MaterialPbrApproximationResolver.IsWaterName(materialName)),
                IsUnlit = subFamily is ShaderPreviewSubFamily.UrpUnlit
                    or ShaderPreviewSubFamily.UrpBakedLit
                    or ShaderPreviewSubFamily.UrpParticlesUnlit
                    or ShaderPreviewSubFamily.HdrpUnlit
                    or ShaderPreviewSubFamily.BuiltInUnlit
                    or ShaderPreviewSubFamily.BuiltInSpriteOrUi
                    or ShaderPreviewSubFamily.CustomUnlit
                    || (subFamily == ShaderPreviewSubFamily.UrpSprite2D && shaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase)),
                ShaderMetadata = shaderMetadata,
                ShaderDefaults = shaderDefaults,
                Colors = colors,
                ColorSources = colorSources,
                Floats = floats,
                FloatSources = floatSources,
                Ints = ints,
                TexEnvs = texEnvs,
                TexSources = texSources,
                ResolvedTextures = resolvedTextures,
                ValidKeywords = validKeywords,
                Tags = tags,
                InstanceOverrides = instanceOverrides,
                UvBase = uvBase,
                UvDetail = ResolveUvChannel(floats, "_UVDetail", fallback: uvSec),
                UvEmissive = ResolveUvChannel(floats, "_UVEmissive", fallback: uvBase),
                UvNormal = ResolveUvChannel(floats, "_UVNormal", "_UVBump", fallback: uvBase),
                UvMask = ResolveUvChannel(floats, "_UVMask", fallback: uvBase),
                UvSpec = ResolveUvChannel(floats, "_UVSpecular", fallback: uvBase),
                UvOcc = ResolveUvChannel(floats, "_UVOcclusion", fallback: uvBase),
                UvCoat = ResolveUvChannel(floats, "_UVClearCoat", fallback: uvBase),
                UvHeight = ResolveUvChannel(floats, "_UVHeight", fallback: uvBase)
            };

            var (baseColor, tint, baseColorProp, baseColorSource, hasBaseColor, baseTexProp) = ResolveBaseColorAndTint(ctx);
            var workflow = ResolveWorkflow(ctx);

            float normalStrength = Math.Max(0f, ResolveFloatWithShaderDefault(
                floats, floatSources, shaderDefaults,
                new[] { "_BumpScale", "_NormalScale", "_NormalStrength", "_NormalIntensity", "_NormalScale0" },
                fallback: 1f, targetSlot: "NormalStrength", ctx.Decisions, out bool hasNormalScalar));
            ctx.HasPbrScalar |= hasNormalScalar;

            NormalMapDescriptor? primaryNormalMap = null;
            if (!ctx.IsUnlit)
            {
                string? normalProp = FindFirstAssignedProperty(texEnvs, resolvedTextures, NormalTexSlots, ctx.ConsumedSlotNames)
                    ?? FindFirstAssignedBySemanticRole(texEnvs, resolvedTextures, shaderMetadata, ShaderTextureSemanticRole.Normal, ctx.ConsumedSlotNames);
                if (normalProp != null)
                {
                    primaryNormalMap = ctx.BindSlot(normalProp, "Normal", ctx.UvNormal, normalStrength, isNormalSlot: true).NormalMap;
                    ctx.Preserved.Add($"normalMap({normalProp})");
                }
            }

            float metallic = Clamp01(ResolveFloatWithShaderDefault(
                floats, floatSources, shaderDefaults,
                new[] { "_Metallic", "_Metalness", "_Metallic0" },
                fallback: 0f, targetSlot: "Metallic", ctx.Decisions, out bool hasMetallicScalar));
            ctx.HasPbrScalar |= hasMetallicScalar;

            float mMin = Clamp01(ResolveOptionalFloat(floats, floatSources, shaderDefaults, "_MetallicRemapMin", 0f));
            float mMax = Clamp01(ResolveOptionalFloat(floats, floatSources, shaderDefaults, "_MetallicRemapMax", 1f));
            float sMin = Clamp01(ResolveOptionalFloat(floats, floatSources, shaderDefaults, "_SmoothnessRemapMin", 0f));
            float sMax = Clamp01(ResolveOptionalFloat(floats, floatSources, shaderDefaults, "_SmoothnessRemapMax", 1f));
            float aoMin = Clamp01(ResolveOptionalFloat(floats, floatSources, shaderDefaults, "_AORemapMin", 0f));
            float aoMax = Clamp01(ResolveOptionalFloat(floats, floatSources, shaderDefaults, "_AORemapMax", 1f));
            int smoothnessTextureChannel = floats.TryGetValue("_SmoothnessTextureChannel", out var smCh) && float.IsFinite(smCh)
                ? (smCh >= 0.5f ? 1 : 0)
                : 0;

            var (smoothness, roughness) = ResolveSmoothnessAndRoughness(ctx, baseTexProp);
            var (specular, hasSpecColor) = ResolveSpecularColor(ctx);
            var maskPacking = ResolvePackedMaterialSlots(ctx, workflow, ref metallic, ref specular, hasSpecColor);

            float ambientOcclusion = Clamp01(ResolveFloatWithShaderDefault(
                floats, floatSources, shaderDefaults,
                new[] { "_OcclusionStrength", "_AOStrength", "_AmbientOcclusion" },
                fallback: 1f, targetSlot: "AmbientOcclusion", ctx.Decisions, out _));
            if (!ctx.IsUnlit)
            {
                string? occProp = FindFirstAssignedProperty(texEnvs, resolvedTextures, OcclusionTexSlots, ctx.ConsumedSlotNames)
                    ?? FindFirstAssignedBySemanticRole(texEnvs, resolvedTextures, shaderMetadata, ShaderTextureSemanticRole.Occlusion, ctx.ConsumedSlotNames);
                if (occProp != null)
                {
                    ctx.BindSlot(occProp, "Occlusion", ctx.UvOcc);
                    ctx.Preserved.Add($"occlusionMap({occProp})");
                }
            }

            var emission = ResolveEmission(ctx);
            var extended = ResolveExtendedSurfaceSlots(ctx);

            float opacity = floats.TryGetValue("_Opacity", out var explicitOpacity) && float.IsFinite(explicitOpacity)
                ? Clamp01(explicitOpacity)
                : baseColor.W;
            ctx.Decisions.Add(new MaterialPropertyDecision(
                "Opacity", "Opacity",
                floats.ContainsKey("_Opacity") ? floatSources["_Opacity"] : baseColorSource,
                floats.ContainsKey("_Opacity") ? "_Opacity" : baseColorProp,
                FormatFloat(opacity),
                floats.ContainsKey("_Opacity") ? "Resolved from '_Opacity'." : "Derived from BaseColor alpha channel."));

            float alphaCutoff = Clamp01(ResolveFloatWithShaderDefault(
                floats, floatSources, shaderDefaults,
                new[] { "_Cutoff", "_AlphaCutoff", "_ClipThreshold", "_AlphaClipThreshold" },
                fallback: 0.5f, targetSlot: "AlphaCutoff", ctx.Decisions, out _));

            bool hasFoliageLeafSlot = baseTexProp != null && MaterialPbrApproximationResolver.FoliageLeafTextureSlots.Contains(baseTexProp);
            var alphaMode = ResolveAlphaMode(floats, validKeywords, tags, renderQueue, opacity, subFamily, ctx.IsWaterMaterial, hasFoliageLeafSlot);

            bool isDoubleSided = instanceOverrides?.DoubleSidedOverride ?? (
                shaderCullOff
                || (floats.TryGetValue("_Cull", out var cullVal) && cullVal <= 0.5f)
                || (floats.TryGetValue("_CullMode", out var cullMode) && cullMode <= 0.5f)
                || (floats.TryGetValue("_CullModeForward", out var cullFwd) && cullFwd <= 0.5f)
                || (floats.TryGetValue("_RenderFace", out var rFace) && rFace <= 0.5f)
                || (floats.TryGetValue("_DoubleSidedEnable", out var dsVal) && dsVal >= 0.5f)
                || validKeywords.Contains("_DOUBLESIDED_ON")
                || subFamily == ShaderPreviewSubFamily.CustomFoliage
                || hasFoliageLeafSlot);

            CollectAllAndUnknownProperties(ctx);
            RecordRenderStateDecisions(ctx, renderQueue, renderQueueSource);

            var hdrpLit = MaterialPbrApproximationResolver.ResolveHdrpLit(
                subFamily, colors, floats, texEnvs, BuildResolvedTexture2DMap(resolvedTextures), validKeywords, ctx.ConsumedSlotNames);

            bool isKnownSurfaceShader = subFamily != ShaderPreviewSubFamily.Unknown
                && subFamily != ShaderPreviewSubFamily.UtilityHiddenOrPostProcess;
            bool canRenderVisual = isFromShaderDefaults
                ? (hasBaseColor || ctx.HasPbrScalar || ctx.SlotBindings.Count > 0)
                : (ctx.SlotBindings.Count > 0 || hasBaseColor || ctx.HasPbrScalar || isKnownSurfaceShader);

            string? unavailableReason = canRenderVisual
                ? null
                : "No previewable texture, known surface shader, or PBR surface properties were resolved.";

            return new ReconstructedMaterial
            {
                MaterialName = materialName,
                SourceFile = sourceFile,
                PathId = pathId,
                ShaderName = shaderName,
                ShaderFamily = shaderFamily,
                SubFamily = subFamily,
                SubFamilyLabel = subLabel,
                Pipeline = pipeline,
                PipelineProfile = pipelineProfile,
                Workflow = workflow,
                AlphaMode = alphaMode,
                IsUnlit = ctx.IsUnlit,
                IsDoubleSided = isDoubleSided,
                IsFromShaderDefaults = isFromShaderDefaults,
                CanRenderVisualPreview = canRenderVisual,
                VisualPreviewUnavailableReason = unavailableReason,
                UnityVersion = unityVersion,
                UnityVersionLabel = versionLabel,
                RenderQueue = renderQueue,
                Tags = tags,
                ValidKeywords = validKeywords.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                InvalidKeywords = invalidKeywords.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                ModifiedSerializedProperties = modifiedProperties,
                ModifiedSerializedPropertiesMask = modifiedPropertiesMask,
                LockedProperties = lockedProperties,
                BuildTextureStacks = buildTextureStacks,
                VariantChainLength = variantChainLength,
                Albedo = baseColor,
                BaseColor = baseColor,
                Tint = tint,
                Metallic = metallic,
                Specular = specular,
                Smoothness = smoothness,
                Roughness = roughness,
                AmbientOcclusion = ambientOcclusion,
                Emission = emission,
                Opacity = opacity,
                AlphaCutoff = alphaCutoff,
                NormalStrength = normalStrength,
                Height = extended.Height,
                Parallax = extended.Parallax,
                DetailAlbedo = extended.DetailAlbedo,
                DetailNormal = extended.DetailNormal,
                ClearCoat = extended.ClearCoat,
                Anisotropy = extended.Anisotropy,
                Transmission = extended.Transmission,
                SubsurfaceScattering = extended.SubsurfaceScattering,
                EmissiveExposureWeight = floats.TryGetValue("_EmissiveExposureWeight", out float emExpWeight) && float.IsFinite(emExpWeight)
                    ? Clamp01(emExpWeight)
                    : (hdrpLit?.EmissiveExposureWeight ?? 1f),
                ClearCoatRoughness = extended.ClearCoatRoughness,
                Ior = extended.Ior,
                MetallicRemapMin = mMin,
                MetallicRemapMax = mMax,
                SmoothnessRemapMin = sMin,
                SmoothnessRemapMax = sMax,
                AoRemapMin = aoMin,
                AoRemapMax = aoMax,
                SmoothnessTextureChannel = smoothnessTextureChannel,
                MaskPacking = maskPacking,
                PrimaryNormalMap = primaryNormalMap,
                DetailNormalMap = extended.DetailNormalMap,
                HdrpLit = hdrpLit,
                Composite = composite,
                TextureBindings = ctx.SlotBindings,
                AllTextureBindings = ctx.AllBindings,
                PackedChannelLayouts = ctx.PackedLayouts,
                InstanceOverrides = instanceOverrides,
                UnknownProperties = ctx.UnknownProps,
                Decisions = ctx.Decisions,
                PreservedVisualChannels = ctx.Preserved,
                ApproximatedFeatures = ctx.Approximated,
                UnsupportedFeatures = ctx.Unsupported,
                UnmappedTextureSlots = ctx.UnmappedSlots
            };
        }

        private readonly record struct ExtendedSurfaceValues(
            float Height,
            float Parallax,
            SysVec4 DetailAlbedo,
            float DetailNormal,
            NormalMapDescriptor? DetailNormalMap,
            float ClearCoat,
            float ClearCoatRoughness,
            float Anisotropy,
            float Transmission,
            float SubsurfaceScattering,
            float Ior);

        private static (SysVec4 BaseColor, SysVec4 Tint, string BaseColorProp, MaterialPropertySource BaseColorSource, bool HasBaseColor, string? BaseTexProp)
            ResolveBaseColorAndTint(ReconstructionContext ctx)
        {
            var baseColorOrder = ctx.IsWaterMaterial
                ? BaseColorOrderWater
                : (ctx.SubFamily == ShaderPreviewSubFamily.HdrpUnlit ? BaseColorOrderHdrpUnlit : BaseColorOrderDefault);

            bool hasBaseColor = TryResolveColorWithShaderDefault(
                ctx.Colors, ctx.ColorSources, ctx.ShaderDefaults, ctx.ShaderMetadata, baseColorOrder, ctx.IsWaterMaterial,
                out var rawBaseColor, out var baseColorProp, out var baseColorSource);

            SysVec4 baseColor;
            if (hasBaseColor)
            {
                baseColor = new SysVec4(
                    Clamp01(rawBaseColor.R),
                    Clamp01(rawBaseColor.G),
                    Clamp01(rawBaseColor.B),
                    Clamp01(rawBaseColor.A));
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "BaseColor", "BaseColor", baseColorSource, baseColorProp,
                    FormatVec4(baseColor), $"Resolved from '{baseColorProp}'."));
            }
            else if (ctx.SubFamily == ShaderPreviewSubFamily.CustomWaterOrGlass)
            {
                baseColor = new SysVec4(0.18f, 0.48f, 0.62f, 0.65f);
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "BaseColor", "BaseColor", MaterialPropertySource.InferredFromPipelineVersion,
                    string.Empty, FormatVec4(baseColor), "No authored or shader-default color found; water/glass surface fallback applied."));
            }
            else
            {
                baseColor = new SysVec4(0.8f, 0.8f, 0.8f, 1f);
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "BaseColor", "BaseColor", MaterialPropertySource.FallbackDefault,
                    string.Empty, FormatVec4(baseColor), "No authored or shader-default base color found; standard neutral fallback applied."));
            }

            SysVec4 tint = SysVec4.One;
            if (ctx.InstanceOverrides?.RendererTintColor is { } rendererTint)
            {
                tint = new SysVec4(
                    SanitizeFinite(rendererTint.R, 1f),
                    SanitizeFinite(rendererTint.G, 1f),
                    SanitizeFinite(rendererTint.B, 1f),
                    SanitizeFinite(rendererTint.A, 1f));
                baseColor = new SysVec4(
                    Clamp01(baseColor.X * tint.X),
                    Clamp01(baseColor.Y * tint.Y),
                    Clamp01(baseColor.Z * tint.Z),
                    Clamp01(baseColor.W * tint.W));
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "Tint", "Tint", MaterialPropertySource.InstanceOverride,
                    "RendererTintColor", FormatVec4(tint),
                    ctx.InstanceOverrides.SourceDescription ?? "Per-instance renderer tint applied."));
            }
            else if (ctx.Colors.TryGetValue("_TintColor", out var tintColor)
                && !string.Equals(baseColorProp, "_TintColor", StringComparison.OrdinalIgnoreCase))
            {
                tint = new SysVec4(
                    SanitizeFinite(tintColor.R, 1f),
                    SanitizeFinite(tintColor.G, 1f),
                    SanitizeFinite(tintColor.B, 1f),
                    SanitizeFinite(tintColor.A, 1f));
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "Tint", "Tint", ctx.ColorSources["_TintColor"], "_TintColor",
                    FormatVec4(tint), "Resolved from '_TintColor'."));
            }
            else
            {
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "Tint", "Tint", MaterialPropertySource.FallbackDefault, string.Empty,
                    FormatVec4(tint), "No separate tint override present; identity tint (1,1,1,1)."));
            }

            var baseTexOrder = ctx.SubFamily == ShaderPreviewSubFamily.HdrpUnlit
                ? BaseColorTexSlotsHdrpUnlit
                : (ctx.IsHdrp ? BaseColorTexSlotsHdrp : BaseColorTexSlotsDefault);

            string? baseTexProp = null;
            if (!string.IsNullOrWhiteSpace(ctx.ShaderMetadata?.DeclaredMainTextureProperty)
                && IsTextureAssigned(ctx.ShaderMetadata.DeclaredMainTextureProperty, ctx.TexEnvs, ctx.ResolvedTextures))
            {
                baseTexProp = ctx.ShaderMetadata.DeclaredMainTextureProperty;
            }
            baseTexProp ??= FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, baseTexOrder, ctx.ConsumedSlotNames);

            if (ctx.IsWaterMaterial && baseTexProp == null)
            {
                bool isGenericOpaqueWhiteDefault = hasBaseColor
                    && (string.Equals(baseColorProp, "_BaseColor", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(baseColorProp, "_Color", StringComparison.OrdinalIgnoreCase))
                    && baseColor.X >= 0.96f && baseColor.Y >= 0.96f && baseColor.Z >= 0.96f && baseColor.W >= 0.99f;
                if (isGenericOpaqueWhiteDefault)
                {
                    baseColor = new SysVec4(0.18f, 0.48f, 0.62f, 0.65f);
                    ctx.Decisions.Add(new MaterialPropertyDecision(
                        "BaseColor", "BaseColor", MaterialPropertySource.InferredFromPipelineVersion,
                        baseColorProp, FormatVec4(baseColor), "Unassigned default white water material adjusted to translucent water tint."));
                }
                else if (baseColor.W >= 0.99f)
                {
                    baseColor = new SysVec4(baseColor.X, baseColor.Y, baseColor.Z, 0.65f);
                    ctx.Decisions.Add(new MaterialPropertyDecision(
                        "BaseColor", "BaseColor", MaterialPropertySource.InferredFromPipelineVersion,
                        baseColorProp, FormatVec4(baseColor), "Opaque water material without diffuse texture adjusted to translucent water alpha fallback."));
                }
            }

            if (baseTexProp != null)
            {
                ctx.BindSlot(baseTexProp, "BaseColor", ctx.UvBase);
                ctx.Preserved.Add($"baseColorMap({baseTexProp})");
            }

            ctx.Preserved.Add(hasBaseColor ? $"baseColorFactor({baseColorProp})" : "baseColorFactor");
            return (baseColor, tint, baseColorProp, baseColorSource, hasBaseColor, baseTexProp);
        }

        private static MaterialPbrWorkflow ResolveWorkflow(ReconstructionContext ctx)
        {
            if (ctx.IsUnlit)
            {
                return MaterialPbrWorkflow.Unlit;
            }

            bool hasToonIndicators = ctx.SubFamily == ShaderPreviewSubFamily.CustomToon
                || ctx.Colors.ContainsKey("_ShadeColor")
                || ctx.Colors.ContainsKey("_1st_ShadeColor")
                || ctx.TexEnvs.ContainsKey("_RampTex")
                || ctx.TexEnvs.ContainsKey("_ToonRamp")
                || ctx.TexEnvs.ContainsKey("_RampMap");
            if (hasToonIndicators)
            {
                return MaterialPbrWorkflow.ToonApproximation;
            }

            if (ctx.IsHdrp || HasAnyAssigned(ctx.TexEnvs, ctx.ResolvedTextures, HdrpMaskTexSlots))
            {
                return MaterialPbrWorkflow.HdrpMaskMap;
            }

            bool hasUrpSpecularWorkflow = ctx.IsUrp
                && ((ctx.Floats.TryGetValue("_WorkflowMode", out var wfMode) && wfMode < 0.5f)
                    || ctx.ValidKeywords.Contains("_SPECULAR_SETUP")
                    || ctx.SubFamily is ShaderPreviewSubFamily.UrpSimpleLit or ShaderPreviewSubFamily.UrpParticlesSimpleLit);
            bool hasMetallicGlossAssigned = HasAnyAssigned(ctx.TexEnvs, ctx.ResolvedTextures, MetallicGlossTexSlots);
            bool hasSpecGlossAssigned = HasAnyAssigned(ctx.TexEnvs, ctx.ResolvedTextures, SpecularGlossTexSlots);
            bool hasExplicitSpecColor = ctx.Colors.ContainsKey("_SpecColor")
                || ctx.Colors.ContainsKey("_SpecularColor")
                || ctx.ShaderDefaults.ContainsKey("_SpecColor")
                || ctx.ShaderDefaults.ContainsKey("_SpecularColor");

            if (ctx.SubFamily == ShaderPreviewSubFamily.BuiltInStandardSpecular
                || hasUrpSpecularWorkflow
                || (hasSpecGlossAssigned && !hasMetallicGlossAssigned && ctx.SubFamily != ShaderPreviewSubFamily.BuiltInStandardRoughness)
                || (hasExplicitSpecColor && MaterialPbrApproximationResolver.IsLegacySpecularShaderName(ctx.ShaderName)))
            {
                return MaterialPbrWorkflow.SpecularGlossiness;
            }

            return MaterialPbrWorkflow.MetallicRoughness;
        }

        private static (float Smoothness, float Roughness) ResolveSmoothnessAndRoughness(ReconstructionContext ctx, string? baseTexProp)
        {
            float smoothness;
            float roughness;

            bool hasGlossMapAssigned = HasAnyAssigned(ctx.TexEnvs, ctx.ResolvedTextures, new[] { "_MetallicGlossMap", "_SpecGlossMap" });
            int unityMajor = ctx.UnityVersion.Length > 0 ? ctx.UnityVersion[0] : 0;
            int unityMinor = ctx.UnityVersion.Length > 1 ? ctx.UnityVersion[1] : 0;
            bool isUnity4 = unityMajor is > 0 and < 5;
            bool isUnity50To54 = unityMajor == 5 && unityMinor <= 4;
            bool isUnity55Plus = unityMajor > 5 || (unityMajor == 5 && unityMinor >= 5);
            bool preferGlossMapScale = hasGlossMapAssigned && (
                ctx.Pipeline is MaterialRenderPipelineKind.Urp or MaterialRenderPipelineKind.Lwrp
                || isUnity55Plus
                || (!isUnity50To54 && !isUnity4 && ctx.Floats.ContainsKey("_GlossMapScale")));
            string[] smoothnessPriority = preferGlossMapScale
                ? new[] { "_Smoothness", "_GlossMapScale", "_Glossiness", "_Smoothness0" }
                : new[] { "_Smoothness", "_Glossiness", "_GlossMapScale", "_Smoothness0" };

            if (TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, new[] { "_Roughness", "_GlossRoughness" }, out var rawRough, out var roughProp, out var roughSrc))
            {
                roughness = Clamp01(rawRough);
                smoothness = 1f - roughness;
                ctx.HasPbrScalar = true;
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", roughSrc, roughProp, FormatFloat(roughness), $"Resolved from '{roughProp}'."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", roughSrc, roughProp, FormatFloat(smoothness), $"Derived as 1 - {roughProp}."));
            }
            else if (TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, smoothnessPriority, out var rawSmooth, out var smoothProp, out var smoothSrc))
            {
                smoothness = Clamp01(rawSmooth);
                roughness = 1f - smoothness;
                ctx.HasPbrScalar = true;
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", smoothSrc, smoothProp, FormatFloat(smoothness), $"Resolved from '{smoothProp}'."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", smoothSrc, smoothProp, FormatFloat(roughness), $"Derived as 1 - {smoothProp}."));
            }
            else if (TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, new[] { "_Shininess" }, out var rawShininess, out var shinProp, out var shinSrc))
            {
                float safeShininess = SanitizeFinite(rawShininess, 0.5f);
                float exponent = safeShininess <= 1f
                    ? Math.Clamp(safeShininess, 0.03f, 1f) * 128f
                    : Math.Clamp(safeShininess, 1f, 128f);
                roughness = Clamp01(1f - MathF.Sqrt(exponent / 128f));
                smoothness = 1f - roughness;
                ctx.HasPbrScalar = true;
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", shinSrc, shinProp, FormatFloat(smoothness), $"Converted legacy '{shinProp}' ({safeShininess:0.###}) to smoothness."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", shinSrc, shinProp, FormatFloat(roughness), $"Converted legacy '{shinProp}' ({safeShininess:0.###}) to roughness."));
            }
            else if (MaterialPbrApproximationResolver.IsLegacyDiffuseMatteShaderName(ctx.ShaderName))
            {
                roughness = 1f;
                smoothness = 0f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "1", "Inferred matte roughness for legacy diffuse shader."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0", "Inferred matte smoothness for legacy diffuse shader."));
            }
            else if (ctx.SubFamily == ShaderPreviewSubFamily.CustomWaterOrGlass)
            {
                roughness = 0.08f;
                smoothness = 0.92f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.08", "Inferred smooth dielectric roughness for water/glass."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.92", "Inferred smooth dielectric smoothness for water/glass."));
            }
            else if (ctx.SubFamily == ShaderPreviewSubFamily.HdrpFabric)
            {
                roughness = 0.85f;
                smoothness = 0.15f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.85", "Inferred matte roughness for HDRP Fabric."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.15", "Inferred matte smoothness for HDRP Fabric."));
            }
            else if (ctx.SubFamily == ShaderPreviewSubFamily.HdrpHair)
            {
                roughness = 0.38f;
                smoothness = 0.62f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.38", "Inferred strand roughness for HDRP Hair."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.62", "Inferred strand smoothness for HDRP Hair."));
            }
            else
            {
                roughness = 0.5f;
                smoothness = 0.5f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Roughness", "Roughness", MaterialPropertySource.FallbackDefault, string.Empty, "0.5", "No authored or shader-default roughness/smoothness found."));
                ctx.Decisions.Add(new MaterialPropertyDecision("Smoothness", "Smoothness", MaterialPropertySource.FallbackDefault, string.Empty, "0.5", "No authored or shader-default smoothness/roughness found."));
            }

            if (ctx.IsWaterMaterial && baseTexProp == null && roughness > 0.22f)
            {
                roughness = 0.22f;
                smoothness = 0.78f;
            }

            return (smoothness, roughness);
        }

        private static (SysVec3 Specular, bool HasSpecColor) ResolveSpecularColor(ReconstructionContext ctx)
        {
            if (TryResolveColorWithShaderDefault(
                ctx.Colors, ctx.ColorSources, ctx.ShaderDefaults, ctx.ShaderMetadata,
                new[] { "_SpecColor", "_SpecularColor" }, isWater: false,
                out var rawSpec, out var specProp, out var specSrc))
            {
                var spec = new SysVec3(Clamp01(rawSpec.R), Clamp01(rawSpec.G), Clamp01(rawSpec.B));
                ctx.HasPbrScalar = true;
                ctx.Decisions.Add(new MaterialPropertyDecision("Specular", "Specular", specSrc, specProp, FormatVec3(spec), $"Resolved from '{specProp}'."));
                return (spec, true);
            }

            var fallback = new SysVec3(0.2f, 0.2f, 0.2f);
            ctx.Decisions.Add(new MaterialPropertyDecision("Specular", "Specular", MaterialPropertySource.FallbackDefault, string.Empty, FormatVec3(fallback), "Default dielectric specular tint."));
            return (fallback, false);
        }

        private static MaskMapPackingKind ResolvePackedMaterialSlots(
            ReconstructionContext ctx,
            MaterialPbrWorkflow workflow,
            ref float metallic,
            ref SysVec3 specular,
            bool hasSpecColor)
        {
            if (ctx.IsUnlit)
            {
                return MaskMapPackingKind.None;
            }

            if (workflow == MaterialPbrWorkflow.HdrpMaskMap)
            {
                string? maskProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, HdrpMaskTexSlots, ctx.ConsumedSlotNames);
                if (maskProp != null)
                {
                    ctx.BindSlot(maskProp, "MaskMap", ctx.UvMask);
                    ctx.Preserved.Add($"hdrpMaskMap({maskProp}:R=Metallic,G=AO,A=Smoothness)");
                    return MaskMapPackingKind.HdrpMaskMapRgba;
                }

                string? mgProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, MetallicGlossTexSlots, ctx.ConsumedSlotNames);
                if (mgProp != null)
                {
                    ctx.BindSlot(mgProp, "MetallicRoughness", ctx.UvMask);
                    ctx.Preserved.Add($"metallicSmoothnessMap({mgProp})");
                    return MaskMapPackingKind.UnityMetallicAlphaSmoothness;
                }

                return MaskMapPackingKind.None;
            }

            if (workflow == MaterialPbrWorkflow.SpecularGlossiness)
            {
                metallic = 0f;
                string? spProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, SpecularGlossTexSlots, ctx.ConsumedSlotNames);
                if (spProp != null)
                {
                    ctx.BindSlot(spProp, "Specular", ctx.UvSpec);
                    if (!hasSpecColor)
                    {
                        specular = SysVec3.One;
                    }
                    ctx.Preserved.Add($"specularGlossMap({spProp})");
                    return MaskMapPackingKind.SpecularAlphaSmoothness;
                }

                return MaskMapPackingKind.None;
            }

            if (ctx.SubFamily == ShaderPreviewSubFamily.BuiltInStandardRoughness)
            {
                string? roughPropTex = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, new[] { "_SpecGlossMap", "_RoughnessMap" }, ctx.ConsumedSlotNames);
                if (roughPropTex != null)
                {
                    ctx.BindSlot(roughPropTex, "MetallicRoughness", ctx.UvMask);
                    ctx.Preserved.Add($"roughnessMap({roughPropTex})");
                    return MaskMapPackingKind.SeparateRoughness;
                }

                string? metalPropTex = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, MetallicGlossTexSlots, ctx.ConsumedSlotNames);
                if (metalPropTex != null)
                {
                    ctx.BindSlot(metalPropTex, "MetallicRoughness", ctx.UvMask);
                    ctx.Preserved.Add($"metallicMap({metalPropTex})");
                    return MaskMapPackingKind.SeparateMetallic;
                }

                return MaskMapPackingKind.None;
            }

            string? defaultMgProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, MetallicGlossTexSlots, ctx.ConsumedSlotNames);
            if (defaultMgProp != null)
            {
                ctx.BindSlot(defaultMgProp, "MetallicRoughness", ctx.UvMask);
                ctx.Preserved.Add($"metallicSmoothnessMap({defaultMgProp})");
                return (defaultMgProp.Equals("_MetallicMap", StringComparison.OrdinalIgnoreCase)
                    || defaultMgProp.Equals("_MetalnessMap", StringComparison.OrdinalIgnoreCase))
                    ? MaskMapPackingKind.SeparateMetallic
                    : MaskMapPackingKind.UnityMetallicAlphaSmoothness;
            }

            string? rProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, RoughnessTexSlots, ctx.ConsumedSlotNames);
            if (rProp != null)
            {
                ctx.BindSlot(rProp, "MetallicRoughness", ctx.UvMask);
                ctx.Preserved.Add($"roughnessMap({rProp})");
                return MaskMapPackingKind.SeparateRoughness;
            }

            return MaskMapPackingKind.None;
        }

        private static SysVec3 ResolveEmission(ReconstructionContext ctx)
        {
            string? emTexProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, EmissionTexSlots, ctx.ConsumedSlotNames)
                ?? FindFirstAssignedBySemanticRole(ctx.TexEnvs, ctx.ResolvedTextures, ctx.ShaderMetadata, ShaderTextureSemanticRole.Emission, ctx.ConsumedSlotNames);
            if (emTexProp != null)
            {
                ctx.BindSlot(emTexProp, "Emission", ctx.UvEmissive);
                ctx.Preserved.Add($"emissionMap({emTexProp})");
            }

            SysVec3 emission = SysVec3.Zero;
            bool hasEmissionKw = ctx.ValidKeywords.Contains("_EMISSION") || ctx.ValidKeywords.Contains("_EMISSIVE_COLOR_MAP");
            bool hasEmColor = TryResolveColorWithShaderDefault(
                ctx.Colors, ctx.ColorSources, ctx.ShaderDefaults, ctx.ShaderMetadata,
                new[] { "_EmissiveColor", "_EmissionColor", "_EmissiveColorLDR", "_GlowColor" }, isWater: false,
                out var rawEm, out var emProp, out var emSrc);

            if (hasEmColor)
            {
                var candidate = new SysVec3(
                    Math.Max(0f, SanitizeFinite(rawEm.R)),
                    Math.Max(0f, SanitizeFinite(rawEm.G)),
                    Math.Max(0f, SanitizeFinite(rawEm.B)));

                float emScale = 1f;
                bool useEmInt = !ctx.Floats.TryGetValue("_UseEmissiveIntensity", out var useEmFlag) || useEmFlag >= 0.5f;
                if (ctx.IsHdrp && string.Equals(emProp, "_EmissiveColorLDR", StringComparison.OrdinalIgnoreCase)
                    && useEmInt
                    && ctx.Floats.TryGetValue("_EmissiveIntensity", out var hdrpEmInt) && float.IsFinite(hdrpEmInt) && hdrpEmInt >= 0f)
                {
                    emScale = hdrpEmInt;
                    candidate *= emScale;
                }
                else if (TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, new[] { "_EmissionIntensity", "_EmissionStrength" }, out var genericEmInt, out _, out _)
                    && genericEmInt >= 0f)
                {
                    emScale = genericEmInt;
                    candidate *= emScale;
                }

                if (candidate.LengthSquared() > 1e-8f)
                {
                    emission = candidate;
                    ctx.HasPbrScalar = true;
                }
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "Emission", "Emission", emSrc, emProp, FormatVec3(emission),
                    MathF.Abs(emScale - 1f) > 1e-5f
                        ? string.Create(CultureInfo.InvariantCulture, $"Unclamped HDR emission from '{emProp}' * {emScale:0.###}.")
                        : $"Unclamped HDR emission from '{emProp}'."));
                return emission;
            }

            if (emTexProp != null && (hasEmissionKw || ctx.IsHdrp))
            {
                emission = SysVec3.One;
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "Emission", "Emission", MaterialPropertySource.InferredFromPipelineVersion, emTexProp,
                    FormatVec3(emission), "Emission keyword/HDRP map active without explicit color; defaulted multiplier to (1,1,1)."));
                return emission;
            }

            ctx.Decisions.Add(new MaterialPropertyDecision(
                "Emission", "Emission", MaterialPropertySource.FallbackDefault, string.Empty,
                FormatVec3(emission), "No emission color or map authored."));
            return emission;
        }

        private static ExtendedSurfaceValues ResolveExtendedSurfaceSlots(ReconstructionContext ctx)
        {
            float height = Math.Max(0f, ResolveFloatWithShaderDefault(
                ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults,
                new[] { "_HeightAmplitude", "_Height", "_Parallax" },
                fallback: 0f, targetSlot: "Height", ctx.Decisions, out _));
            float parallax = Math.Max(0f, ResolveFloatWithShaderDefault(
                ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults,
                new[] { "_Parallax", "_HeightAmplitude" },
                fallback: 0f, targetSlot: "Parallax", ctx.Decisions, out _));
            string? heightProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, HeightTexSlots, ctx.ConsumedSlotNames);
            if (heightProp != null)
            {
                ctx.BindSlot(heightProp, "Height", ctx.UvHeight);
            }

            float detailAlbedoScale = Math.Max(0f, ResolveFloatWithShaderDefault(
                ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults,
                new[] { "_DetailAlbedoScale" }, fallback: 1f, targetSlot: "DetailAlbedo", ctx.Decisions, out _));
            SysVec4 detailAlbedo;
            if (ctx.Colors.TryGetValue("_DetailColor", out var detailColor))
            {
                var detailTint = new SysVec4(
                    SanitizeFinite(detailColor.R, 1f),
                    SanitizeFinite(detailColor.G, 1f),
                    SanitizeFinite(detailColor.B, 1f),
                    SanitizeFinite(detailColor.A, 1f));
                detailAlbedo = new SysVec4(
                    detailTint.X * detailAlbedoScale,
                    detailTint.Y * detailAlbedoScale,
                    detailTint.Z * detailAlbedoScale,
                    detailTint.W);
                var detailColorSrc = ctx.ColorSources.TryGetValue("_DetailColor", out var dcSrc)
                    ? dcSrc
                    : MaterialPropertySource.Authored;
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "DetailColor",
                    "DetailAlbedo",
                    detailColorSrc,
                    "_DetailColor",
                    string.Create(CultureInfo.InvariantCulture, $"({detailTint.X:0.###}, {detailTint.Y:0.###}, {detailTint.Z:0.###}, {detailTint.W:0.###})"),
                    "Preserved '_DetailColor' RGB tint alongside scalar '_DetailAlbedoScale'."));
            }
            else
            {
                detailAlbedo = new SysVec4(detailAlbedoScale, detailAlbedoScale, detailAlbedoScale, 1f);
            }

            string? detailAlbedoProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, DetailAlbedoTexSlots, ctx.ConsumedSlotNames);
            if (detailAlbedoProp != null)
            {
                ctx.BindSlot(detailAlbedoProp, "DetailAlbedo", ctx.UvDetail);
            }

            float detailNormalScale = Math.Max(0f, ResolveFloatWithShaderDefault(
                ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults,
                new[] { "_DetailNormalMapScale" }, fallback: 1f, targetSlot: "DetailNormal", ctx.Decisions, out _));
            NormalMapDescriptor? detailNormalMap = null;
            string? detailNormalProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, DetailNormalTexSlots, ctx.ConsumedSlotNames);
            if (detailNormalProp != null)
            {
                detailNormalMap = ctx.BindSlot(detailNormalProp, "DetailNormal", ctx.UvDetail, detailNormalScale, isNormalSlot: true).NormalMap;
            }

            string? detailMaskProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, DetailMaskTexSlots, ctx.ConsumedSlotNames);
            if (detailMaskProp != null)
            {
                ctx.BindSlot(detailMaskProp, "DetailMask", ctx.UvBase);
            }

            float clearCoat = 0f;
            float clearCoatRoughness = 0.15f;
            if (!ctx.IsUnlit)
            {
                bool ccDisabled = ctx.Floats.TryGetValue("_ClearCoat", out var ccToggle) && ccToggle < 0.5f;
                if (!ccDisabled && TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, new[] { "_ClearCoatMask", "_CoatMask" }, out var rawCoat, out var ccProp, out var ccSrc))
                {
                    clearCoat = Clamp01(rawCoat);
                    if (clearCoat > 0.001f) ctx.HasPbrScalar = true;
                    ctx.Decisions.Add(new MaterialPropertyDecision("ClearCoat", "ClearCoat", ccSrc, ccProp, FormatFloat(clearCoat), $"Resolved from '{ccProp}'."));
                }
                else if (!ccDisabled && ctx.Floats.TryGetValue("_ClearCoat", out var ccVal) && ccVal >= 0.5f)
                {
                    clearCoat = 1f;
                    ctx.HasPbrScalar = true;
                    ctx.Decisions.Add(new MaterialPropertyDecision("ClearCoat", "ClearCoat", ctx.FloatSources["_ClearCoat"], "_ClearCoat", "1", "Resolved from '_ClearCoat' toggle."));
                }
                else
                {
                    ctx.Decisions.Add(new MaterialPropertyDecision("ClearCoat", "ClearCoat", MaterialPropertySource.FallbackDefault, string.Empty, "0", "No clear coat property authored."));
                }

                if (TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, new[] { "_ClearCoatSmoothness", "_CoatSmoothness" }, out var ccSmooth, out var ccsProp, out var ccsSrc))
                {
                    clearCoatRoughness = Clamp01(1f - Clamp01(ccSmooth));
                    ctx.Decisions.Add(new MaterialPropertyDecision("ClearCoatRoughness", "ClearCoatRoughness", ccsSrc, ccsProp, FormatFloat(clearCoatRoughness), $"Derived as 1 - {ccsProp}."));
                }

                string? coatTexProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, ClearCoatTexSlots, ctx.ConsumedSlotNames);
                if (coatTexProp != null)
                {
                    ctx.BindSlot(coatTexProp, "ClearCoat", ctx.UvCoat);
                }
            }

            float anisotropy = Math.Clamp(ResolveFloatWithShaderDefault(
                ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults,
                new[] { "_Anisotropy" }, fallback: 0f, targetSlot: "Anisotropy", ctx.Decisions, out _), -1f, 1f);
            string? anisoProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, AnisotropyTexSlots, ctx.ConsumedSlotNames);
            if (anisoProp != null)
            {
                ctx.BindSlot(anisoProp, "Anisotropy", ctx.UvBase);
            }

            float ior = Math.Clamp(ResolveOptionalFloat(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, "_IOR", "_Ior", "_IndexOfRefraction", "_RefractionIndex", fallback: ctx.IsWaterMaterial ? 1.333f : 1.5f), 1f, 3f);
            float transmission;
            if (TryResolveFloatWithShaderDefault(ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults, new[] { "_Transmission", "_TransmissionFactor", "_TransmissionMask" }, out var rawTrans, out var transProp, out var transSrc))
            {
                transmission = Clamp01(rawTrans);
                ctx.Decisions.Add(new MaterialPropertyDecision("Transmission", "Transmission", transSrc, transProp, FormatFloat(transmission), $"Resolved from '{transProp}'."));
            }
            else if (ctx.SubFamily == ShaderPreviewSubFamily.CustomWaterOrGlass)
            {
                transmission = 0.75f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Transmission", "Transmission", MaterialPropertySource.InferredFromPipelineVersion, string.Empty, "0.75", "Inferred transmission for water/glass shader."));
            }
            else
            {
                transmission = 0f;
                ctx.Decisions.Add(new MaterialPropertyDecision("Transmission", "Transmission", MaterialPropertySource.FallbackDefault, string.Empty, "0", "No transmission property authored."));
            }

            string? transTexProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, TransmissionTexSlots, ctx.ConsumedSlotNames);
            if (transTexProp != null)
            {
                ctx.BindSlot(transTexProp, "Transmission", ctx.UvBase);
            }

            float sss = Clamp01(ResolveFloatWithShaderDefault(
                ctx.Floats, ctx.FloatSources, ctx.ShaderDefaults,
                new[] { "_SubsurfaceMask" }, fallback: 0f, targetSlot: "SubsurfaceScattering", ctx.Decisions, out _));
            string? sssTexProp = FindFirstAssignedProperty(ctx.TexEnvs, ctx.ResolvedTextures, SubsurfaceTexSlots, ctx.ConsumedSlotNames);
            if (sssTexProp != null)
            {
                ctx.BindSlot(sssTexProp, "SubsurfaceScattering", ctx.UvBase);
            }

            return new ExtendedSurfaceValues(
                height, parallax, detailAlbedo, detailNormalScale, detailNormalMap,
                clearCoat, clearCoatRoughness, anisotropy, transmission, sss, ior);
        }

        private static void RecordRenderStateDecisions(
            ReconstructionContext ctx,
            int renderQueue,
            MaterialPropertySource renderQueueSource)
        {
            if (renderQueueSource != MaterialPropertySource.FallbackDefault && renderQueue >= 0)
            {
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    "RenderQueue",
                    "RenderState",
                    renderQueueSource,
                    "m_CustomRenderQueue",
                    renderQueue.ToString(CultureInfo.InvariantCulture),
                    "Preserved authored custom render queue."));
            }

            for (int i = 0; i < RenderStateDecisionProperties.Length; i++)
            {
                string propName = RenderStateDecisionProperties[i];
                if (!ctx.Floats.TryGetValue(propName, out float value) || !float.IsFinite(value))
                {
                    continue;
                }

                var source = ctx.FloatSources.TryGetValue(propName, out var s) ? s : MaterialPropertySource.Authored;
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    propName,
                    "RenderState",
                    source,
                    propName,
                    FormatFloat(value),
                    $"Preserved authored render state property '{propName}'."));
            }
        }

        private static void CollectAllAndUnknownProperties(ReconstructionContext ctx)
        {
            var slotByProperty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in ctx.SlotBindings)
            {
                slotByProperty[kv.Value.PropertyName] = kv.Key;
            }

            foreach (var kv in ctx.TexEnvs.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                bool isMapped = slotByProperty.TryGetValue(kv.Key, out var mappedSlot);
                if (isMapped && ctx.SlotBindings.TryGetValue(mappedSlot!, out var existingBinding))
                {
                    ctx.AllBindings.Add(existingBinding);
                    continue;
                }

                bool isNorm = NormalSlotNames.Contains(kv.Key);
                var b = CreateTextureBinding(
                    kv.Key, mappedSlot ?? string.Empty, ctx.TexEnvs, ctx.TexSources, ctx.ResolvedTextures,
                    ctx.UvBase, ctx.UnityVersion, ctx.Pipeline, ctx.ShaderName, ctx.ValidKeywords, ctx.Floats, 1f, isNormalSlot: isNorm);
                ctx.AllBindings.Add(b);
                if (b.HasAssignedTexture && !ctx.UnmappedSlots.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    ctx.UnmappedSlots.Add(kv.Key);
                }

                if (!isMapped)
                {
                    var record = new MaterialPropertyRecord
                    {
                        Name = kv.Key,
                        ValueKind = MaterialPropertyValueKind.Texture,
                        FormattedValue = string.IsNullOrEmpty(b.TextureName)
                            ? $"<unassigned> ({b.TextureKind})"
                            : $"{b.TextureName} ({b.TextureKind}, {b.Width}x{b.Height})",
                        NumericValues = new[] { b.Scale.X, b.Scale.Y, b.Offset.X, b.Offset.Y },
                        MappedPbrSlot = null,
                        Fidelity = MaterialFidelityLevel.Unsupported,
                        IsUnknownProperty = true,
                        Notes = "Preserved custom/unknown texture slot."
                    };
                    ctx.UnknownProps.Add(record);
                    ctx.Decisions.Add(new MaterialPropertyDecision(
                        kv.Key, "Unknown", MaterialPropertySource.UnknownPreserved, kv.Key,
                        record.FormattedValue, "Custom or unmapped texture property preserved verbatim."));
                }
            }

            foreach (var kv in ctx.Colors.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || KnownStandardColorProperties.Contains(kv.Key)) continue;
                var c = kv.Value;
                var valKind = ctx.ShaderDefaults.TryGetValue(kv.Key, out var decl) && decl.m_Type == SerializedPropertyType.Vector
                    ? MaterialPropertyValueKind.Vector
                    : MaterialPropertyValueKind.Color;
                string formatted = FormatVec4(new SysVec4(SanitizeFinite(c.R), SanitizeFinite(c.G), SanitizeFinite(c.B), SanitizeFinite(c.A)));
                ctx.UnknownProps.Add(new MaterialPropertyRecord
                {
                    Name = kv.Key,
                    ValueKind = valKind,
                    FormattedValue = formatted,
                    NumericValues = new[] { SanitizeFinite(c.R), SanitizeFinite(c.G), SanitizeFinite(c.B), SanitizeFinite(c.A) },
                    MappedPbrSlot = null,
                    Fidelity = MaterialFidelityLevel.Unsupported,
                    IsUnknownProperty = true,
                    Notes = "Preserved custom/unknown color or vector property."
                });
                ctx.Decisions.Add(new MaterialPropertyDecision(
                    kv.Key, "Unknown", MaterialPropertySource.UnknownPreserved, kv.Key,
                    formatted, "Unknown color/vector property preserved verbatim without substitution."));
            }

            foreach (var kv in ctx.Floats.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || KnownStandardNumericProperties.Contains(kv.Key)) continue;
                if (ctx.Ints.TryGetValue(kv.Key, out int iv))
                {
                    string ifmt = iv.ToString(CultureInfo.InvariantCulture);
                    ctx.UnknownProps.Add(new MaterialPropertyRecord
                    {
                        Name = kv.Key,
                        ValueKind = MaterialPropertyValueKind.Int,
                        FormattedValue = ifmt,
                        NumericValues = new[] { (float)iv },
                        MappedPbrSlot = null,
                        Fidelity = MaterialFidelityLevel.Unsupported,
                        IsUnknownProperty = true,
                        Notes = "Preserved custom/unknown integer property."
                    });
                    ctx.Decisions.Add(new MaterialPropertyDecision(
                        kv.Key, "Unknown", MaterialPropertySource.UnknownPreserved, kv.Key,
                        ifmt, "Unknown integer property preserved verbatim without substitution."));
                }
                else
                {
                    float fv = SanitizeFinite(kv.Value);
                    string ffmt = FormatFloat(fv);
                    ctx.UnknownProps.Add(new MaterialPropertyRecord
                    {
                        Name = kv.Key,
                        ValueKind = MaterialPropertyValueKind.Float,
                        FormattedValue = ffmt,
                        NumericValues = new[] { fv },
                        MappedPbrSlot = null,
                        Fidelity = MaterialFidelityLevel.Unsupported,
                        IsUnknownProperty = true,
                        Notes = "Preserved custom/unknown float property."
                    });
                    ctx.Decisions.Add(new MaterialPropertyDecision(
                        kv.Key, "Unknown", MaterialPropertySource.UnknownPreserved, kv.Key,
                        ffmt, "Unknown float property preserved verbatim without substitution."));
                }
            }
        }

        private static IReadOnlyDictionary<string, Texture2D?>? BuildResolvedTexture2DMap(Dictionary<string, Texture?> resolvedTextures)
        {
            if (resolvedTextures.Count == 0)
            {
                return null;
            }

            var tex2DMap = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in resolvedTextures)
            {
                if (kv.Value is Texture2D t2d)
                {
                    tex2DMap[kv.Key] = t2d;
                }
                else if (kv.Value is Cubemap cube)
                {
                    tex2DMap[kv.Key] = cube.Image;
                }
            }
            return tex2DMap.Count > 0 ? tex2DMap : null;
        }

        private static MaterialTextureBinding CreateTextureBinding(
            string propertyName,
            string targetSlot,
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, MaterialPropertySource> texSources,
            Dictionary<string, Texture?> resolvedTextures,
            int uvChannel,
            int[] unityVersion,
            MaterialRenderPipelineKind pipeline,
            string shaderName,
            HashSet<string> keywords,
            Dictionary<string, float> floats,
            float normalScale,
            bool isNormalSlot)
        {
            texEnvs.TryGetValue(propertyName, out var env);
            texSources.TryGetValue(propertyName, out var src);
            resolvedTextures.TryGetValue(propertyName, out var texObj);

            var kind = texObj switch
            {
                Texture2D => MaterialTextureKind.Texture2D,
                Texture2DArray => MaterialTextureKind.Texture2DArray,
                Cubemap => MaterialTextureKind.Cubemap,
                Texture3D => MaterialTextureKind.Texture3D,
                _ => MaterialTextureKind.Unknown
            };

            string textureName = texObj?.m_Name ?? string.Empty;
            string sourceFile = texObj?.assetsFile?.fileName ?? string.Empty;
            int fileId = env?.m_Texture?.m_FileID ?? 0;
            long pathId = texObj?.m_PathID ?? env?.m_Texture?.m_PathID ?? 0;

            int width = 0, height = 0, depth = 1, mipCount = 0;
            int? rawColorSpace = null;
            TextureFormat? format = null;

            switch (texObj)
            {
                case Texture2D t2d:
                    width = t2d.m_Width;
                    height = t2d.m_Height;
                    depth = Math.Max(1, t2d.m_ImageCount);
                    mipCount = t2d.m_MipCount > 0 ? t2d.m_MipCount : (t2d.m_MipMap ? ComputeMipCount(width, height) : 1);
                    rawColorSpace = t2d.m_ColorSpace;
                    format = t2d.m_TextureFormat;
                    break;
                case Texture2DArray tArr:
                    width = tArr.m_Width;
                    height = tArr.m_Height;
                    depth = Math.Max(1, tArr.m_Depth);
                    mipCount = Math.Max(1, tArr.m_MipCount);
                    rawColorSpace = tArr.m_ColorSpace;
                    format = tArr.m_TextureFormat;
                    break;
                case Texture3D t3d:
                    width = t3d.m_Width;
                    height = t3d.m_Height;
                    depth = Math.Max(1, t3d.m_Depth);
                    mipCount = Math.Max(1, t3d.m_MipCount);
                    rawColorSpace = t3d.m_ColorSpace;
                    format = t3d.m_TextureFormat;
                    break;
                case Cubemap cube when cube.Image != null:
                    width = cube.Image.m_Width;
                    height = cube.Image.m_Height;
                    depth = 6;
                    mipCount = cube.Image.m_MipCount > 0 ? cube.Image.m_MipCount : (cube.Image.m_MipMap ? ComputeMipCount(width, height) : 1);
                    rawColorSpace = cube.Image.m_ColorSpace;
                    format = cube.Image.m_TextureFormat;
                    break;
            }

            float sx = env != null && float.IsFinite(env.m_Scale.X) && MathF.Abs(env.m_Scale.X) > 1e-6f ? env.m_Scale.X : 1f;
            float sy = env != null && float.IsFinite(env.m_Scale.Y) && MathF.Abs(env.m_Scale.Y) > 1e-6f ? env.m_Scale.Y : 1f;
            float ox = env != null && float.IsFinite(env.m_Offset.X) ? env.m_Offset.X : 0f;
            float oy = env != null && float.IsFinite(env.m_Offset.Y) ? env.m_Offset.Y : 0f;

            var sampler = MaterialSamplerSettings.FromTexture(texObj);
            var packedLayout = PackedChannelMapResolver.Resolve(unityVersion, pipeline, shaderName, keywords, floats, propertyName, format);
            NormalMapDescriptor? normalMap = isNormalSlot || NormalSlotNames.Contains(propertyName)
                ? NormalMapReconstruction.Classify(format ?? 0, textureName, propertyName, shaderName, keywords, normalScale: normalScale)
                : null;

            bool isHdr = format.HasValue && HdrTextureExporter.IsHdrFormat(format.Value);
            bool isLinear = isHdr || isNormalSlot || LinearDataSlotNames.Contains(propertyName) || packedLayout?.IsLinear == true;
            bool isSrgb = !isLinear && (!rawColorSpace.HasValue || rawColorSpace.Value == 1);

            return new MaterialTextureBinding(
                PropertyName: propertyName,
                TargetSlot: targetSlot,
                TextureName: textureName,
                SourceFile: sourceFile,
                FileId: fileId,
                PathId: pathId,
                TextureKind: kind,
                TextureFormat: format,
                Width: width,
                Height: height,
                DepthOrSlices: depth,
                MipCount: mipCount,
                Scale: new SysVec2(sx, sy),
                Offset: new SysVec2(ox, oy),
                UvChannel: Math.Max(0, uvChannel),
                Sampler: sampler,
                PackedLayout: packedLayout,
                NormalMap: normalMap,
                IsSrgb: isSrgb,
                IsHdr: isHdr,
                Source: src);
        }

        private static bool IsTextureAssigned(
            string propertyName,
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, Texture?> resolvedTextures)
        {
            if (resolvedTextures.TryGetValue(propertyName, out var texObj) && texObj != null)
            {
                return true;
            }
            if (texEnvs.TryGetValue(propertyName, out var env) && env?.m_Texture != null && !env.m_Texture.IsNull)
            {
                return true;
            }
            return false;
        }

        private static bool HasAnyAssigned(
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, Texture?> resolvedTextures,
            string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                if (IsTextureAssigned(candidates[i], texEnvs, resolvedTextures))
                {
                    return true;
                }
            }
            return false;
        }

        private static string? FindFirstAssignedProperty(
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, Texture?> resolvedTextures,
            string[] candidates,
            HashSet<string> consumed)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                var key = candidates[i];
                if (!consumed.Contains(key) && IsTextureAssigned(key, texEnvs, resolvedTextures))
                {
                    return key;
                }
            }
            return null;
        }

        private static string? FindFirstAssignedBySemanticRole(
            Dictionary<string, UnityTexEnv> texEnvs,
            Dictionary<string, Texture?> resolvedTextures,
            ShaderPropertyMetadata? metadata,
            ShaderTextureSemanticRole role,
            HashSet<string> consumed)
        {
            if (metadata == null || !metadata.HasDeclaredProperties)
            {
                return null;
            }

            foreach (var kv in texEnvs)
            {
                if (consumed.Contains(kv.Key)) continue;
                if (metadata.GetTextureRole(kv.Key) == role && IsTextureAssigned(kv.Key, texEnvs, resolvedTextures))
                {
                    return kv.Key;
                }
            }
            return null;
        }

        private static bool TryResolveColorWithShaderDefault(
            Dictionary<string, Color> colors,
            Dictionary<string, MaterialPropertySource> sources,
            Dictionary<string, SerializedProperty> shaderDefaults,
            ShaderPropertyMetadata? metadata,
            string[] candidates,
            bool isWater,
            out Color result,
            out string matchedProp,
            out MaterialPropertySource source)
        {
            if (metadata?.DeclaredMainColorProperty is { Length: > 0 } declaredMain && !isWater && candidates == BaseColorOrderDefault)
            {
                if (colors.TryGetValue(declaredMain, out result))
                {
                    matchedProp = declaredMain;
                    source = sources.TryGetValue(declaredMain, out var s) ? s : MaterialPropertySource.Authored;
                    return true;
                }
            }

            foreach (var key in candidates)
            {
                if (colors.TryGetValue(key, out result))
                {
                    matchedProp = key;
                    source = sources.TryGetValue(key, out var s) ? s : MaterialPropertySource.Authored;
                    return true;
                }
            }

            if (isWater)
            {
                foreach (var kv in colors)
                {
                    if ((kv.Key.Contains("shallow", StringComparison.OrdinalIgnoreCase)
                        || kv.Key.Contains("deep", StringComparison.OrdinalIgnoreCase)
                        || kv.Key.Contains("water", StringComparison.OrdinalIgnoreCase))
                        && !kv.Key.Contains("foam", StringComparison.OrdinalIgnoreCase)
                        && !kv.Key.Contains("caustic", StringComparison.OrdinalIgnoreCase)
                        && !kv.Key.Contains("spec", StringComparison.OrdinalIgnoreCase))
                    {
                        result = kv.Value;
                        matchedProp = kv.Key;
                        source = sources.TryGetValue(kv.Key, out var s) ? s : MaterialPropertySource.Authored;
                        return true;
                    }
                }
            }

            foreach (var key in candidates)
            {
                if (shaderDefaults.TryGetValue(key, out var prop) && prop.m_DefValue is { Length: >= 4 } def)
                {
                    result = new Color(def[0], def[1], def[2], def[3]);
                    matchedProp = key;
                    source = MaterialPropertySource.ShaderDefault;
                    return true;
                }
            }

            result = default;
            matchedProp = string.Empty;
            source = MaterialPropertySource.FallbackDefault;
            return false;
        }

        private static bool TryResolveFloatWithShaderDefault(
            Dictionary<string, float> floats,
            Dictionary<string, MaterialPropertySource> sources,
            Dictionary<string, SerializedProperty> shaderDefaults,
            string[] candidates,
            out float result,
            out string matchedProp,
            out MaterialPropertySource source)
        {
            foreach (var key in candidates)
            {
                if (floats.TryGetValue(key, out var v) && float.IsFinite(v))
                {
                    result = v;
                    matchedProp = key;
                    source = sources.TryGetValue(key, out var s) ? s : MaterialPropertySource.Authored;
                    return true;
                }
            }

            foreach (var key in candidates)
            {
                if (shaderDefaults.TryGetValue(key, out var prop)
                    && prop.m_DefValue is { Length: >= 1 } def
                    && float.IsFinite(def[0]))
                {
                    result = def[0];
                    matchedProp = key;
                    source = MaterialPropertySource.ShaderDefault;
                    return true;
                }
            }

            result = 0f;
            matchedProp = string.Empty;
            source = MaterialPropertySource.FallbackDefault;
            return false;
        }

        private static float ResolveFloatWithShaderDefault(
            Dictionary<string, float> floats,
            Dictionary<string, MaterialPropertySource> sources,
            Dictionary<string, SerializedProperty> shaderDefaults,
            string[] candidates,
            float fallback,
            string targetSlot,
            List<MaterialPropertyDecision> decisions,
            out bool found)
        {
            if (TryResolveFloatWithShaderDefault(floats, sources, shaderDefaults, candidates, out float value, out string prop, out var src))
            {
                found = true;
                decisions.Add(new MaterialPropertyDecision(
                    targetSlot, targetSlot, src, prop, FormatFloat(value), $"Resolved from '{prop}'."));
                return value;
            }

            found = false;
            decisions.Add(new MaterialPropertyDecision(
                targetSlot, targetSlot, MaterialPropertySource.FallbackDefault, string.Empty,
                FormatFloat(fallback), $"No authored or shader-default value found; fallback {FormatFloat(fallback)} applied."));
            return fallback;
        }

        private static float ResolveOptionalFloat(
            Dictionary<string, float> floats,
            Dictionary<string, MaterialPropertySource> sources,
            Dictionary<string, SerializedProperty> shaderDefaults,
            string key,
            float fallback)
        {
            return TryResolveFloatWithShaderDefault(floats, sources, shaderDefaults, new[] { key }, out float value, out _, out _)
                ? value
                : fallback;
        }

        private static float ResolveOptionalFloat(
            Dictionary<string, float> floats,
            Dictionary<string, MaterialPropertySource> sources,
            Dictionary<string, SerializedProperty> shaderDefaults,
            string key1, string key2, string key3, string key4,
            float fallback)
        {
            return TryResolveFloatWithShaderDefault(floats, sources, shaderDefaults, new[] { key1, key2, key3, key4 }, out float value, out _, out _)
                ? value
                : fallback;
        }

        private static int ResolveUvChannel(Dictionary<string, float> floats, string primaryKey, string? secondaryKey = null, int fallback = 0)
        {
            if (floats.TryGetValue(primaryKey, out float v) && float.IsFinite(v))
            {
                int ch = (int)MathF.Round(v);
                if (ch >= 0) return ch;
            }
            if (secondaryKey != null && floats.TryGetValue(secondaryKey, out float v2) && float.IsFinite(v2))
            {
                int ch = (int)MathF.Round(v2);
                if (ch >= 0) return ch;
            }
            return Math.Max(0, fallback);
        }

        private static MaterialPbrAlphaMode ResolveAlphaMode(
            Dictionary<string, float> floats,
            HashSet<string> keywords,
            Dictionary<string, string> tags,
            int renderQueue,
            float opacity,
            ShaderPreviewSubFamily subFamily,
            bool isWaterMaterial,
            bool hasFoliageLeafSlot)
        {
            if (floats.TryGetValue("_Mode", out var stdMode))
            {
                int modeInt = (int)MathF.Round(stdMode);
                if (modeInt == 1) return MaterialPbrAlphaMode.Mask;
                if (modeInt >= 2) return MaterialPbrAlphaMode.Blend;
            }

            bool transparent = (floats.TryGetValue("_SurfaceType", out var hdrpSurf) && hdrpSurf >= 0.5f)
                || (floats.TryGetValue("_Surface", out var urpSurf) && urpSurf >= 0.5f)
                || keywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                || keywords.Contains("_ALPHABLEND_ON")
                || keywords.Contains("_ALPHAPREMULTIPLY_ON");
            if (transparent) return MaterialPbrAlphaMode.Blend;

            bool clip = (floats.TryGetValue("_AlphaClip", out var urpClip) && urpClip >= 0.5f)
                || (floats.TryGetValue("_AlphaCutoffEnable", out var hdrpClip) && hdrpClip >= 0.5f)
                || keywords.Contains("_ALPHATEST_ON")
                || (floats.TryGetValue("_ClipThreshold", out var ct) && float.IsFinite(ct) && ct > 0.001f && ct < 0.999f)
                || (floats.TryGetValue("_AlphaClipThreshold", out var act) && float.IsFinite(act) && act > 0.001f && act < 0.999f)
                || hasFoliageLeafSlot;
            if (clip) return MaterialPbrAlphaMode.Mask;

            if (tags.TryGetValue("RenderType", out var renderType))
            {
                if (string.Equals(renderType, "TransparentCutout", StringComparison.OrdinalIgnoreCase)) return MaterialPbrAlphaMode.Mask;
                if (string.Equals(renderType, "Transparent", StringComparison.OrdinalIgnoreCase)) return MaterialPbrAlphaMode.Blend;
            }

            if (renderQueue >= 2900) return MaterialPbrAlphaMode.Blend;
            if (renderQueue >= 2450) return MaterialPbrAlphaMode.Mask;
            if (subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass && (opacity < 0.99f || isWaterMaterial)) return MaterialPbrAlphaMode.Blend;
            return MaterialPbrAlphaMode.Opaque;
        }

        private static Dictionary<string, SerializedProperty> BuildShaderDefaultsMap(Shader? shader)
        {
            var map = new Dictionary<string, SerializedProperty>(StringComparer.OrdinalIgnoreCase);
            var props = shader?.m_ParsedForm?.m_PropInfo?.m_Props;
            if (props == null)
            {
                return map;
            }

            foreach (var prop in props)
            {
                if (prop != null && !string.IsNullOrWhiteSpace(prop.m_Name))
                {
                    map.TryAdd(prop.m_Name, prop);
                }
            }
            return map;
        }

        private static bool IsFixedShaderCullOff(Shader shader)
        {
            var subShaders = shader.m_ParsedForm?.m_SubShaders;
            if (subShaders == null || subShaders.Length == 0 || subShaders[0]?.m_Passes is not { Length: > 0 } passes)
            {
                return false;
            }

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
            return culling != null && string.IsNullOrEmpty(culling.name) && culling.val <= 0.5f;
        }

        private static string ResolveShaderName(Shader? shader, string? explicitShaderName)
        {
            if (!string.IsNullOrWhiteSpace(explicitShaderName))
            {
                return explicitShaderName.Trim();
            }

            if (shader != null)
            {
                if (!string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name))
                {
                    return shader.m_ParsedForm.m_Name.Trim();
                }

                try
                {
                    var nameFromReader = ShaderPreviewReader.ReadName(shader);
                    if (!string.IsNullOrWhiteSpace(nameFromReader))
                    {
                        return nameFromReader.Trim();
                    }
                }
                catch
                {
                }

                if (!string.IsNullOrWhiteSpace(shader.m_Name))
                {
                    return shader.m_Name.Trim();
                }
            }

            return string.Empty;
        }

        private static int ComputeMipCount(int width, int height)
        {
            int maxDim = Math.Max(width, height);
            if (maxDim <= 0) return 0;
            int mips = 1;
            while (maxDim > 1)
            {
                maxDim >>= 1;
                mips++;
            }
            return mips;
        }

        private static bool TryGetPPtrSafe<T>(PPtr<T>? pptr, out T? result) where T : Object
        {
            result = null;
            if (pptr == null || pptr.IsNull) return false;
            try
            {
                return pptr.TryGet(out result) && result != null;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        private static float SanitizeFinite(float value, float fallback = 0f) => float.IsFinite(value) ? value : fallback;
        private static float Clamp01(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
        private static string FormatFloat(float value) => SanitizeFinite(value).ToString("0.####", CultureInfo.InvariantCulture);
        private static string FormatVec3(SysVec3 v) => string.Create(CultureInfo.InvariantCulture, $"({SanitizeFinite(v.X):0.####}, {SanitizeFinite(v.Y):0.####}, {SanitizeFinite(v.Z):0.####})");
        private static string FormatVec4(SysVec4 v) => string.Create(CultureInfo.InvariantCulture, $"({SanitizeFinite(v.X):0.####}, {SanitizeFinite(v.Y):0.####}, {SanitizeFinite(v.Z):0.####}, {SanitizeFinite(v.W):0.####})");
    }
}
