#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SysVec4 = System.Numerics.Vector4;

namespace AssetStudio
{
    /// <summary>
    /// Builds deterministic <see cref="IntermediateMaterialDocument"/> instances from Unity
    /// <see cref="Material"/> assets (and optional resolved <see cref="Shader"/> / textures)
    /// or from pre-merged property sheets, preserving every unknown property and full shader render state.
    /// </summary>
    public static class IntermediateMaterialBuilder
    {
        private readonly record struct StandardPropSpec(string MappedSlot, MaterialFidelityLevel Fidelity, string? Notes = null);

        private static readonly Dictionary<string, StandardPropSpec> StandardColorProps = new(StringComparer.OrdinalIgnoreCase)
        {
            ["_Color"] = new("BaseColor", MaterialFidelityLevel.Faithful),
            ["_BaseColor"] = new("BaseColor", MaterialFidelityLevel.Faithful),
            ["_UnlitColor"] = new("BaseColor", MaterialFidelityLevel.Faithful),
            ["_BaseColor0"] = new("BaseColor", MaterialFidelityLevel.Approximate, "Layered base color"),
            ["_EmissionColor"] = new("EmissionColor", MaterialFidelityLevel.Faithful),
            ["_EmissiveColor"] = new("EmissionColor", MaterialFidelityLevel.Faithful),
            ["_EmissiveColorLDR"] = new("EmissionColor", MaterialFidelityLevel.Approximate, "HDRP LDR emissive color"),
            ["_SpecColor"] = new("SpecularColor", MaterialFidelityLevel.Approximate, "Specular workflow mapped to PBR"),
            ["_SpecularColor"] = new("SpecularColor", MaterialFidelityLevel.Approximate, "Specular workflow mapped to PBR"),
            ["_TintColor"] = new("BaseColor", MaterialFidelityLevel.Approximate, "Particle/tint base color"),
            ["_MainColor"] = new("BaseColor", MaterialFidelityLevel.Approximate),
            ["_AlbedoColor"] = new("BaseColor", MaterialFidelityLevel.Approximate),
            ["_SubsurfaceColor"] = new("SubsurfaceColor", MaterialFidelityLevel.Approximate, "Subsurface scattering approximated"),
            ["_DiffusionProfileAsset"] = new("SubsurfaceProfile", MaterialFidelityLevel.Approximate, "HDRP diffusion profile approximated"),
            ["_CoatMaskColor"] = new("ClearCoat", MaterialFidelityLevel.Approximate, "Clear coat approximated"),
            ["_DetailAlbedoMap_ST"] = new("DetailUvTransform", MaterialFidelityLevel.Approximate, "Detail UV transform"),
            ["_MainTex_ST"] = new("BaseColorUvTransform", MaterialFidelityLevel.Faithful),
            ["_BaseMap_ST"] = new("BaseColorUvTransform", MaterialFidelityLevel.Faithful),
            ["_BaseColorMap_ST"] = new("BaseColorUvTransform", MaterialFidelityLevel.Faithful),
        };

        private static readonly Dictionary<string, StandardPropSpec> StandardNumericProps = new(StringComparer.OrdinalIgnoreCase)
        {
            // Core PBR parameters
            ["_Metallic"] = new("Metallic", MaterialFidelityLevel.Faithful),
            ["_Smoothness"] = new("Smoothness", MaterialFidelityLevel.Faithful),
            ["_Glossiness"] = new("Smoothness", MaterialFidelityLevel.Faithful),
            ["_GlossMapScale"] = new("SmoothnessScale", MaterialFidelityLevel.Faithful),
            ["_Roughness"] = new("Roughness", MaterialFidelityLevel.Faithful),
            ["_BumpScale"] = new("NormalScale", MaterialFidelityLevel.Faithful),
            ["_NormalScale"] = new("NormalScale", MaterialFidelityLevel.Faithful),
            ["_OcclusionStrength"] = new("OcclusionStrength", MaterialFidelityLevel.Faithful),
            ["_Cutoff"] = new("AlphaCutoff", MaterialFidelityLevel.Faithful),
            ["_AlphaCutoff"] = new("AlphaCutoff", MaterialFidelityLevel.Faithful),
            ["_AlphaCutoffEnable"] = new("RenderState.AlphaClip", MaterialFidelityLevel.Faithful),
            ["_AlphaClip"] = new("RenderState.AlphaClip", MaterialFidelityLevel.Faithful),

            // HDRP / URP remaps and extended PBR
            ["_MetallicRemapMin"] = new("MetallicRemapMin", MaterialFidelityLevel.Approximate, "HDRP MaskMap remap"),
            ["_MetallicRemapMax"] = new("MetallicRemapMax", MaterialFidelityLevel.Approximate, "HDRP MaskMap remap"),
            ["_SmoothnessRemapMin"] = new("SmoothnessRemapMin", MaterialFidelityLevel.Approximate, "HDRP MaskMap remap"),
            ["_SmoothnessRemapMax"] = new("SmoothnessRemapMax", MaterialFidelityLevel.Approximate, "HDRP MaskMap remap"),
            ["_AORemapMin"] = new("AoRemapMin", MaterialFidelityLevel.Approximate, "HDRP MaskMap remap"),
            ["_AORemapMax"] = new("AoRemapMax", MaterialFidelityLevel.Approximate, "HDRP MaskMap remap"),
            ["_CoatMask"] = new("ClearCoat", MaterialFidelityLevel.Approximate, "Clear coat approximated"),
            ["_ClearCoatMask"] = new("ClearCoat", MaterialFidelityLevel.Approximate, "Clear coat approximated"),
            ["_ClearCoatSmoothness"] = new("ClearCoatSmoothness", MaterialFidelityLevel.Approximate, "Clear coat approximated"),
            ["_ClearCoat"] = new("ClearCoat", MaterialFidelityLevel.Approximate, "Clear coat approximated"),
            ["_Parallax"] = new("HeightScale", MaterialFidelityLevel.Approximate, "Parallax height approximated"),
            ["_HeightAmplitude"] = new("HeightScale", MaterialFidelityLevel.Approximate, "HDRP height map approximated"),
            ["_DetailNormalMapScale"] = new("DetailNormalScale", MaterialFidelityLevel.Approximate, "Detail normal approximated"),
            ["_DetailNormalScale"] = new("DetailNormalScale", MaterialFidelityLevel.Approximate, "HDRP detail normal scale"),
            ["_DetailAlbedoScale"] = new("DetailAlbedoScale", MaterialFidelityLevel.Approximate, "Detail albedo approximated"),
            ["_DetailSmoothnessScale"] = new("DetailSmoothnessScale", MaterialFidelityLevel.Approximate, "Detail smoothness approximated"),
            ["_SubsurfaceMask"] = new("SubsurfaceMask", MaterialFidelityLevel.Approximate, "Subsurface scattering approximated"),
            ["_DiffusionProfileHash"] = new("DiffusionProfileHash", MaterialFidelityLevel.Approximate, "HDRP diffusion profile hash"),
            ["_Anisotropy"] = new("Anisotropy", MaterialFidelityLevel.Approximate, "Anisotropy approximated"),
            ["_TransmissionEnable"] = new("TransmissionEnable", MaterialFidelityLevel.Approximate, "Transmission toggle"),
            ["_IridescenceMask"] = new("IridescenceMask", MaterialFidelityLevel.Approximate, "Iridescence mask"),
            ["_IridescenceThickness"] = new("IridescenceThickness", MaterialFidelityLevel.Approximate, "Iridescence thickness"),
            ["_RefractionModel"] = new("RefractionModel", MaterialFidelityLevel.Approximate, "HDRP refraction model"),
            ["_Thickness"] = new("Thickness", MaterialFidelityLevel.Approximate, "Transmission thickness approximated"),
            ["_Ior"] = new("Ior", MaterialFidelityLevel.Approximate, "Index of refraction approximated"),
            ["_EmissiveIntensity"] = new("EmissionIntensity", MaterialFidelityLevel.Approximate, "HDRP emissive intensity"),
            ["_EmissiveIntensityUnit"] = new("EmissionIntensityUnit", MaterialFidelityLevel.Approximate, "HDRP emissive intensity unit"),
            ["_EmissiveExposureWeight"] = new("EmissionExposureWeight", MaterialFidelityLevel.Approximate, "HDRP emissive exposure weight"),
            ["_UseEmissiveIntensity"] = new("EmissionIntensityMode", MaterialFidelityLevel.Approximate),
            ["_MaterialID"] = new("HdrpMaterialId", MaterialFidelityLevel.Approximate, "HDRP material type selector"),
            ["_TransparentDepthPrepassEnable"] = new("RenderState.TransparentDepthPrepass", MaterialFidelityLevel.Faithful),
            ["_TransparentDepthPostpassEnable"] = new("RenderState.TransparentDepthPostpass", MaterialFidelityLevel.Faithful),
            ["_TransparentBackfaceEnable"] = new("RenderState.TransparentBackface", MaterialFidelityLevel.Faithful),

            // Standard Built-in / URP / HDRP surface & render-state controls
            ["_Mode"] = new("RenderState.SurfaceMode", MaterialFidelityLevel.Faithful),
            ["_Surface"] = new("RenderState.Surface", MaterialFidelityLevel.Faithful),
            ["_SurfaceType"] = new("RenderState.Surface", MaterialFidelityLevel.Faithful),
            ["_Blend"] = new("RenderState.BlendMode", MaterialFidelityLevel.Faithful),
            ["_BlendMode"] = new("RenderState.BlendMode", MaterialFidelityLevel.Faithful),
            ["_SrcBlend"] = new("RenderState.BlendSrc", MaterialFidelityLevel.Faithful),
            ["_DstBlend"] = new("RenderState.BlendDst", MaterialFidelityLevel.Faithful),
            ["_SrcBlendAlpha"] = new("RenderState.BlendSrcAlpha", MaterialFidelityLevel.Faithful),
            ["_DstBlendAlpha"] = new("RenderState.BlendDstAlpha", MaterialFidelityLevel.Faithful),
            ["_AlphaSrcBlend"] = new("RenderState.BlendSrcAlpha", MaterialFidelityLevel.Faithful),
            ["_AlphaDstBlend"] = new("RenderState.BlendDstAlpha", MaterialFidelityLevel.Faithful),
            ["_BlendOp"] = new("RenderState.BlendOp", MaterialFidelityLevel.Faithful),
            ["_BlendOpAlpha"] = new("RenderState.BlendOpAlpha", MaterialFidelityLevel.Faithful),
            ["_Cull"] = new("RenderState.CullMode", MaterialFidelityLevel.Faithful),
            ["_CullMode"] = new("RenderState.CullMode", MaterialFidelityLevel.Faithful),
            ["_CullModeForward"] = new("RenderState.CullMode", MaterialFidelityLevel.Faithful),
            ["_DoubleSidedEnable"] = new("RenderState.DoubleSided", MaterialFidelityLevel.Faithful),
            ["_DoubleSidedNormalMode"] = new("RenderState.DoubleSidedNormalMode", MaterialFidelityLevel.Faithful),
            ["_ZWrite"] = new("RenderState.ZWrite", MaterialFidelityLevel.Faithful),
            ["_ZWriteControl"] = new("RenderState.ZWrite", MaterialFidelityLevel.Faithful),
            ["_TransparentZWrite"] = new("RenderState.ZWrite", MaterialFidelityLevel.Faithful),
            ["_ZTest"] = new("RenderState.ZTest", MaterialFidelityLevel.Faithful),
            ["_ZTestDepthEqualForOpaque"] = new("RenderState.ZTest", MaterialFidelityLevel.Faithful),
            ["_ZTestGBuffer"] = new("RenderState.ZTest", MaterialFidelityLevel.Faithful),
            ["_ZTestTransparent"] = new("RenderState.ZTest", MaterialFidelityLevel.Faithful),
            ["_AlphaToMask"] = new("RenderState.AlphaToMask", MaterialFidelityLevel.Faithful),
            ["_ColorMask"] = new("RenderState.ColorMask", MaterialFidelityLevel.Faithful),
            ["_QueueOffset"] = new("RenderState.QueueOffset", MaterialFidelityLevel.Faithful),
            ["_Stencil"] = new("RenderState.StencilRef", MaterialFidelityLevel.Faithful),
            ["_StencilRef"] = new("RenderState.StencilRef", MaterialFidelityLevel.Faithful),
            ["_StencilComp"] = new("RenderState.StencilComp", MaterialFidelityLevel.Faithful),
            ["_StencilOp"] = new("RenderState.StencilPass", MaterialFidelityLevel.Faithful),
            ["_StencilPass"] = new("RenderState.StencilPass", MaterialFidelityLevel.Faithful),
            ["_StencilFail"] = new("RenderState.StencilFail", MaterialFidelityLevel.Faithful),
            ["_StencilZFail"] = new("RenderState.StencilZFail", MaterialFidelityLevel.Faithful),
            ["_StencilReadMask"] = new("RenderState.StencilReadMask", MaterialFidelityLevel.Faithful),
            ["_StencilWriteMask"] = new("RenderState.StencilWriteMask", MaterialFidelityLevel.Faithful),

            // Standard Built-in / URP toggle/metadata flags
            ["_SmoothnessTextureChannel"] = new("SmoothnessChannel", MaterialFidelityLevel.Faithful),
            ["_SmoothnessSource"] = new("SmoothnessChannel", MaterialFidelityLevel.Approximate, "URP Simple Lit smoothness source"),
            ["_GlossinessSource"] = new("SmoothnessChannel", MaterialFidelityLevel.Approximate, "URP Simple Lit glossiness source"),
            ["_ColorMode"] = new("ParticleColorMode", MaterialFidelityLevel.Approximate, "URP particle color blend mode approximated"),
            ["_BlendModePreserveSpecular"] = new("PreserveSpecular", MaterialFidelityLevel.Approximate, "URP preserve specular mode approximated"),
            ["_SoftParticlesEnabled"] = new("SoftParticles", MaterialFidelityLevel.Approximate, "URP soft particles fade not simulated"),
            ["_CameraFadingEnabled"] = new("CameraFading", MaterialFidelityLevel.Approximate, "URP particle camera fade not simulated"),
            ["_DistortionEnabled"] = new("Distortion", MaterialFidelityLevel.Approximate, "URP particle refraction distortion not simulated"),
            ["_FlipbookBlending"] = new("FlipbookBlending", MaterialFidelityLevel.Approximate, "URP particle flipbook blending not simulated"),
            ["_SpecularHighlights"] = new("SpecularHighlights", MaterialFidelityLevel.Faithful),
            ["_GlossyReflections"] = new("EnvironmentReflections", MaterialFidelityLevel.Faithful),
            ["_EnvironmentReflections"] = new("EnvironmentReflections", MaterialFidelityLevel.Faithful),
            ["_ReceiveShadows"] = new("ReceiveShadows", MaterialFidelityLevel.Faithful),
            ["_WorkflowMode"] = new("WorkflowMode", MaterialFidelityLevel.Faithful),
            ["_UVSec"] = new("DetailUvSet", MaterialFidelityLevel.Faithful),
            ["_Detail"] = new("DetailMode", MaterialFidelityLevel.Faithful),
            ["_EnableFogOnTransparent"] = new("Fog", MaterialFidelityLevel.Faithful),
            ["_EnableBlendModePreserveSpecularLighting"] = new("PreserveSpecular", MaterialFidelityLevel.Faithful),
            ["_RenderQueueType"] = new("RenderState.RenderQueueType", MaterialFidelityLevel.Faithful),
            ["_TransparentSortPriority"] = new("RenderState.SortPriority", MaterialFidelityLevel.Faithful),
            ["_SupportDecals"] = new("Decals", MaterialFidelityLevel.Faithful),
            ["_ReceivesSSR"] = new("SSR", MaterialFidelityLevel.Faithful),
            ["_ReceivesSSRTransparent"] = new("SSR", MaterialFidelityLevel.Faithful),
        };

        private static readonly HashSet<string> NormalSlotNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "_BumpMap", "_NormalMap", "_NormalMap0", "_Normal", "_NormalTex",
            "_normalTexture", "_NORMAL_TEX", "_Bump", "Normal", "normal", "_Normal0",
            "_DetailNormalMap", "_BentNormalMap", "_CoatNormalMap"
        };

        private static readonly HashSet<string> LinearDataSlotNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "_BumpMap", "_NormalMap", "_NormalMap0", "_Normal", "_NormalTex",
            "_normalTexture", "_NORMAL_TEX", "_Bump", "Normal", "normal", "_Normal0",
            "_DetailNormalMap", "_BentNormalMap", "_CoatNormalMap",
            "_MaskMap", "_MaskMap0", "_Mask0",
            "_MetallicGlossMap", "_MetallicMap", "_MetalnessMap", "_ORMMap", "_ARMMap", "_RMAOMap",
            "_RoughnessMap", "_SmoothnessMap", "_GlossMap", "_RoughnessTex",
            "_OcclusionMap", "_AOMap", "_AmbientOcclusionMap", "_Occlusion", "_AO",
            "_ParallaxMap", "_HeightMap", "_HeightMap0",
            "_DetailMask", "_CoatMaskMap", "_ClearCoatMap", "_ClearCoatMask", "_ClearCoatSmoothnessMap", "_ClearCoatMaskMap",
            "_SubsurfaceMaskMap", "_ThicknessMap",
            "_TransmissionMaskMap", "_AnisotropyMap", "_TangentMap", "_IridescenceMaskMap",
            "_IridescenceThicknessMap", "_LayerMaskMap"
        };

        private static readonly HashSet<string> AuxiliaryPassLightModes = new(StringComparer.OrdinalIgnoreCase)
        {
            "ShadowCaster", "DepthOnly", "DepthNormals", "DepthNormalsOnly",
            "Meta", "MotionVectors", "Picking", "SceneSelectionPass", "ScenePickingPass"
        };

        /// <summary>
        /// Builds an <see cref="IntermediateMaterialDocument"/> from a Unity <see cref="Material"/> asset.
        /// </summary>
        public static IntermediateMaterialDocument Build(
            Material material,
            Shader? explicitShader = null,
            string? explicitShaderName = null,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures = null)
        {
            ArgumentNullException.ThrowIfNull(material);

            var shader = explicitShader ?? ResolveMaterialShader(material);
            var resolvedShaderName = ResolveShaderName(shader, explicitShaderName);

            var colors = CollectEffectiveColors(material);
            var floats = CollectEffectiveFloats(material);
            var ints = CollectEffectiveInts(material);
            var texEnvs = MaterialPbrApproximationResolver.CollectEffectiveTexEnvs(material);
            var keywords = CollectEffectiveKeywords(material);
            var tags = CollectEffectiveTags(material);
            var customRenderQueue = ResolveEffectiveRenderQueue(material);

            var resolvedTex2Ds = BuildTexture2DMap(texEnvs, resolvedTextures);
            var reconstructed = UnifiedMaterialReconstructor.ReconstructWithTextures(
                material,
                instanceOverrides: null,
                resolvedShaderName: resolvedShaderName,
                resolvedTextures: resolvedTextures);
            var pbrSurface = MaterialPbrApproximationResolver.Resolve(material, resolvedShaderName, resolvedTex2Ds);

            return BuildCore(
                materialName: material.m_Name ?? string.Empty,
                sourceFile: material.assetsFile?.fileName ?? string.Empty,
                pathId: material.m_PathID,
                shader: shader,
                shaderName: resolvedShaderName,
                pbrSurface: pbrSurface,
                reconstructed: reconstructed,
                colors: colors,
                floats: floats,
                ints: ints,
                texEnvs: texEnvs,
                keywords: keywords,
                tags: tags,
                customRenderQueue: customRenderQueue,
                resolvedTextures: resolvedTextures);
        }

        /// <summary>
        /// Builds an <see cref="IntermediateMaterialDocument"/> from pre-merged property sheets
        /// (useful for synthetic materials, cross-bundle Material Variant chains, or CLI/editor previews).
        /// </summary>
        public static IntermediateMaterialDocument BuildFromMergedProperties(
            string materialName,
            string? shaderName,
            IReadOnlyDictionary<string, Color>? colors = null,
            IReadOnlyDictionary<string, float>? floats = null,
            IReadOnlyDictionary<string, int>? ints = null,
            IReadOnlyDictionary<string, UnityTexEnv>? texEnvs = null,
            IEnumerable<string>? keywords = null,
            IReadOnlyDictionary<string, string>? tags = null,
            int customRenderQueue = -1,
            Shader? shader = null,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures = null,
            string sourceFile = "",
            long pathId = 0)
        {
            var resolvedShaderName = ResolveShaderName(shader, shaderName);

            var colorDict = colors != null
                ? new Dictionary<string, Color>(colors, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);

            var floatDict = floats != null
                ? new Dictionary<string, float>(floats, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            var intDict = ints != null
                ? new Dictionary<string, int>(ints, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var combinedFloats = new Dictionary<string, float>(floatDict, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in intDict)
            {
                combinedFloats.TryAdd(kv.Key, kv.Value);
            }

            var texEnvDict = texEnvs != null
                ? new Dictionary<string, UnityTexEnv>(texEnvs, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);

            var keywordSet = keywords != null
                ? new HashSet<string>(keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var tagDict = tags != null
                ? new Dictionary<string, string>(tags, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int effectiveQueue = customRenderQueue >= 0 ? customRenderQueue : -1;

            var reconstructed = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
                materialName: materialName ?? string.Empty,
                shaderName: resolvedShaderName,
                colors: colorDict,
                floats: floatDict,
                ints: intDict,
                texEnvs: texEnvDict,
                keywords: keywordSet,
                tags: tagDict,
                renderQueue: customRenderQueue,
                shader: shader,
                resolvedTextures: resolvedTextures,
                sourceFile: sourceFile ?? string.Empty,
                pathId: pathId);

            var pbrSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
                materialName: materialName ?? string.Empty,
                shaderName: resolvedShaderName,
                colors: colorDict,
                floats: combinedFloats,
                texEnvs: texEnvDict,
                keywords: keywordSet,
                tags: tagDict,
                renderQueue: effectiveQueue);

            return BuildCore(
                materialName: materialName ?? string.Empty,
                sourceFile: sourceFile ?? string.Empty,
                pathId: pathId,
                shader: shader,
                shaderName: resolvedShaderName,
                pbrSurface: pbrSurface,
                reconstructed: reconstructed,
                colors: colorDict,
                floats: floatDict,
                ints: intDict,
                texEnvs: texEnvDict,
                keywords: keywordSet,
                tags: tagDict,
                customRenderQueue: effectiveQueue,
                resolvedTextures: resolvedTextures);
        }

        /// <summary>
        /// Maps a Unity shader name and sub-family to a formal <see cref="MaterialPipelineProfile"/>.
        /// </summary>
        public static MaterialPipelineProfile ClassifyPipelineProfile(string? shaderName, ShaderPreviewSubFamily subFamily)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return MaterialPipelineProfile.Unknown;
            }

            if (MaterialPbrApproximationResolver.IsUrpSubFamily(subFamily) || ShaderConversionClassifier.IsUrpShader(shaderName))
            {
                return MaterialPipelineProfile.Urp;
            }

            if (MaterialPbrApproximationResolver.IsHdrpSubFamily(subFamily) || ShaderConversionClassifier.IsHdrpShader(shaderName))
            {
                return MaterialPipelineProfile.Hdrp;
            }

            if (subFamily is ShaderPreviewSubFamily.BuiltInStandard
                or ShaderPreviewSubFamily.BuiltInStandardRoughness
                or ShaderPreviewSubFamily.BuiltInStandardSpecular
                or ShaderPreviewSubFamily.BuiltInAutodeskInteractive
                or ShaderPreviewSubFamily.BuiltInUnlit
                or ShaderPreviewSubFamily.BuiltInSpriteOrUi
                or ShaderPreviewSubFamily.BuiltInLegacyOrMobile
                or ShaderPreviewSubFamily.BuiltInParticles
                || ShaderConversionClassifier.IsStandardBuiltInPbrShader(shaderName)
                || ShaderConversionClassifier.IsStandardSpecularShader(shaderName)
                || ShaderConversionClassifier.IsBuiltInUnlitShader(shaderName)
                || shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Nature/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase))
            {
                return MaterialPipelineProfile.BuiltIn;
            }

            return MaterialPipelineProfile.Custom;
        }

        private static IntermediateMaterialDocument BuildCore(
            string materialName,
            string sourceFile,
            long pathId,
            Shader? shader,
            string shaderName,
            MaterialPbrSurface pbrSurface,
            ReconstructedMaterial reconstructed,
            Dictionary<string, Color> colors,
            Dictionary<string, float> floats,
            Dictionary<string, int> ints,
            Dictionary<string, UnityTexEnv> texEnvs,
            HashSet<string> keywords,
            Dictionary<string, string> tags,
            int customRenderQueue,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures)
        {
            var diagnostics = new List<string>();
            var pipelineProfile = ClassifyPipelineProfile(shaderName, pbrSurface.SubFamily);

            var shaderPropDecls = BuildShaderPropertyDeclarationMap(shader);
            var combinedNumericLookup = BuildCombinedNumericLookup(floats, ints);

            // 1. Extract full ShaderRenderState from serialized Shader pass + Material overrides
            var renderState = ExtractRenderState(
                shader,
                pbrSurface,
                combinedNumericLookup,
                colors,
                keywords,
                tags,
                customRenderQueue,
                diagnostics,
                out bool hasGrabPass);

            // 2. Build mapped texture slot lookup from MaterialPbrSurface
            var mappedTexSlots = BuildMappedTextureSlotLookup(pbrSurface);

            // 3. Build TextureSlots + classify every texture property
            var textureSlots = new List<MaterialTextureSlotRecord>(texEnvs.Count);
            var standardProps = new List<MaterialPropertyRecord>(colors.Count + floats.Count + ints.Count + texEnvs.Count);
            var unknownProps = new List<MaterialPropertyRecord>();
            bool hasApproximatedTexture = false;
            bool hasUnsupportedTexture = false;

            foreach (var kv in texEnvs.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var propName = kv.Key;
                var texEnv = kv.Value;
                if (string.IsNullOrWhiteSpace(propName) || texEnv == null)
                {
                    continue;
                }

                mappedTexSlots.TryGetValue(propName, out var mappedSlot);
                shaderPropDecls.TryGetValue(propName, out var propDecl);

                var slotRecord = BuildTextureSlotRecord(
                    propName,
                    texEnv,
                    mappedSlot,
                    propDecl,
                    pbrSurface,
                    reconstructed,
                    resolvedTextures);

                textureSlots.Add(slotRecord);

                if (slotRecord.Fidelity == MaterialFidelityLevel.Approximate)
                {
                    hasApproximatedTexture = true;
                }
                else if (slotRecord.Fidelity == MaterialFidelityLevel.Unsupported)
                {
                    hasUnsupportedTexture = true;
                }

                var texPropRecord = new MaterialPropertyRecord
                {
                    Name = propName,
                    ValueKind = MaterialPropertyValueKind.Texture,
                    FormattedValue = string.IsNullOrEmpty(slotRecord.TextureName)
                        ? $"<unassigned> ({slotRecord.TextureKind})"
                        : $"{slotRecord.TextureName} ({slotRecord.TextureKind}, {slotRecord.Width}x{slotRecord.Height})",
                    NumericValues = new[]
                    {
                        slotRecord.Scale[0],
                        slotRecord.Scale[1],
                        slotRecord.Offset[0],
                        slotRecord.Offset[1]
                    },
                    MappedPbrSlot = mappedSlot,
                    Fidelity = slotRecord.Fidelity,
                    IsUnknownProperty = slotRecord.IsUnknownSlot,
                    Notes = slotRecord.Notes
                };

                if (slotRecord.IsUnknownSlot)
                {
                    unknownProps.Add(texPropRecord);
                }
                else
                {
                    standardProps.Add(texPropRecord);
                }
            }

            // 4. Classify Color / Vector properties (preserving every unknown property)
            bool hasApproximatedProperty = false;
            foreach (var kv in colors.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var propName = kv.Key;
                if (string.IsNullOrWhiteSpace(propName))
                {
                    continue;
                }

                var c = kv.Value;
                float r = SanitizeFinite(c.R);
                float g = SanitizeFinite(c.G);
                float b = SanitizeFinite(c.B);
                float a = SanitizeFinite(c.A);

                var valueKind = shaderPropDecls.TryGetValue(propName, out var decl) && decl.m_Type == SerializedPropertyType.Vector
                    ? MaterialPropertyValueKind.Vector
                    : MaterialPropertyValueKind.Color;

                var formatted = string.Create(
                    CultureInfo.InvariantCulture,
                    $"({r:0.####}, {g:0.####}, {b:0.####}, {a:0.####})");

                if (StandardColorProps.TryGetValue(propName, out var spec))
                {
                    if (spec.Fidelity == MaterialFidelityLevel.Approximate)
                    {
                        hasApproximatedProperty = true;
                    }

                    standardProps.Add(new MaterialPropertyRecord
                    {
                        Name = propName,
                        ValueKind = valueKind,
                        FormattedValue = formatted,
                        NumericValues = new[] { r, g, b, a },
                        MappedPbrSlot = spec.MappedSlot,
                        Fidelity = spec.Fidelity,
                        IsUnknownProperty = false,
                        Notes = spec.Notes
                    });
                }
                else
                {
                    unknownProps.Add(new MaterialPropertyRecord
                    {
                        Name = propName,
                        ValueKind = valueKind,
                        FormattedValue = formatted,
                        NumericValues = new[] { r, g, b, a },
                        MappedPbrSlot = null,
                        Fidelity = MaterialFidelityLevel.Unsupported,
                        IsUnknownProperty = true,
                        Notes = "Preserved custom/unknown color or vector property."
                    });
                }
            }

            // 5. Classify Float properties (preserving every unknown property)
            foreach (var kv in floats.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var propName = kv.Key;
                if (string.IsNullOrWhiteSpace(propName))
                {
                    continue;
                }

                float v = SanitizeFinite(kv.Value);
                var formatted = v.ToString("0.####", CultureInfo.InvariantCulture);

                if (StandardNumericProps.TryGetValue(propName, out var spec))
                {
                    if (spec.Fidelity == MaterialFidelityLevel.Approximate)
                    {
                        hasApproximatedProperty = true;
                    }

                    standardProps.Add(new MaterialPropertyRecord
                    {
                        Name = propName,
                        ValueKind = MaterialPropertyValueKind.Float,
                        FormattedValue = formatted,
                        NumericValues = new[] { v },
                        MappedPbrSlot = spec.MappedSlot,
                        Fidelity = spec.Fidelity,
                        IsUnknownProperty = false,
                        Notes = spec.Notes
                    });
                }
                else
                {
                    unknownProps.Add(new MaterialPropertyRecord
                    {
                        Name = propName,
                        ValueKind = MaterialPropertyValueKind.Float,
                        FormattedValue = formatted,
                        NumericValues = new[] { v },
                        MappedPbrSlot = null,
                        Fidelity = MaterialFidelityLevel.Unsupported,
                        IsUnknownProperty = true,
                        Notes = "Preserved custom/unknown float property."
                    });
                }
            }

            // 6. Classify Int properties (preserving every unknown property)
            foreach (var kv in ints.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var propName = kv.Key;
                if (string.IsNullOrWhiteSpace(propName) || floats.ContainsKey(propName))
                {
                    continue;
                }

                int v = kv.Value;
                var formatted = v.ToString(CultureInfo.InvariantCulture);

                if (StandardNumericProps.TryGetValue(propName, out var spec))
                {
                    if (spec.Fidelity == MaterialFidelityLevel.Approximate)
                    {
                        hasApproximatedProperty = true;
                    }

                    standardProps.Add(new MaterialPropertyRecord
                    {
                        Name = propName,
                        ValueKind = MaterialPropertyValueKind.Int,
                        FormattedValue = formatted,
                        NumericValues = new[] { (float)v },
                        MappedPbrSlot = spec.MappedSlot,
                        Fidelity = spec.Fidelity,
                        IsUnknownProperty = false,
                        Notes = spec.Notes
                    });
                }
                else
                {
                    unknownProps.Add(new MaterialPropertyRecord
                    {
                        Name = propName,
                        ValueKind = MaterialPropertyValueKind.Int,
                        FormattedValue = formatted,
                        NumericValues = new[] { (float)v },
                        MappedPbrSlot = null,
                        Fidelity = MaterialFidelityLevel.Unsupported,
                        IsUnknownProperty = true,
                        Notes = "Preserved custom/unknown integer property."
                    });
                }
            }

            // Sort deterministically by Name (Ordinal)
            standardProps.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            unknownProps.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            textureSlots.Sort((a, b) => string.CompareOrdinal(a.PropertyName, b.PropertyName));

            // 7. Compute formal OverallFidelity
            var overallFidelity = ComputeOverallFidelity(
                shaderName,
                pipelineProfile,
                pbrSurface,
                hasGrabPass,
                hasApproximatedProperty,
                hasApproximatedTexture,
                hasUnsupportedTexture,
                unknownProps.Count,
                diagnostics);

            // 8. Append surface approximation / unsupported diagnostics
            foreach (var approx in pbrSurface.ApproximatedFeatures)
            {
                if (!string.IsNullOrWhiteSpace(approx))
                {
                    diagnostics.Add($"Approximation: {approx}");
                }
            }
            foreach (var unsupported in pbrSurface.UnsupportedFeatures)
            {
                if (!string.IsNullOrWhiteSpace(unsupported))
                {
                    diagnostics.Add($"Unsupported: {unsupported}");
                }
            }
            if (unknownProps.Count > 0)
            {
                diagnostics.Add($"Preserved {unknownProps.Count} unknown/custom material propert{(unknownProps.Count == 1 ? "y" : "ies")} losslessly.");
            }

            var conversionDiagnostic = BuildConversionDiagnostic(
                materialName,
                shaderName,
                pbrSurface,
                overallFidelity,
                textureSlots);

            return new IntermediateMaterialDocument
            {
                SchemaVersion = IntermediateMaterialDocument.CurrentSchemaVersion,
                MaterialName = materialName,
                SourceFile = sourceFile,
                PathId = pathId,
                ShaderName = shaderName,
                ShaderSubFamily = pbrSurface.SubFamilyLabel,
                PipelineProfile = pipelineProfile,
                OverallFidelity = overallFidelity,
                RenderState = renderState,
                StandardProperties = standardProps,
                UnknownProperties = unknownProps,
                TextureSlots = textureSlots,
                Diagnostics = diagnostics,
                ConversionDiagnostic = conversionDiagnostic,
                Reconstructed = reconstructed
            };
        }

        private static MaterialFidelityLevel ComputeOverallFidelity(
            string shaderName,
            MaterialPipelineProfile profile,
            MaterialPbrSurface surface,
            bool hasGrabPass,
            bool hasApproximatedProperty,
            bool hasApproximatedTexture,
            bool hasUnsupportedTexture,
            int unknownPropertyCount,
            List<string> diagnostics)
        {
            if (surface.SubFamily == ShaderPreviewSubFamily.UtilityHiddenOrPostProcess
                || surface.Workflow == MaterialPbrWorkflow.UnsupportedUtility)
            {
                diagnostics.Add("Shader is a hidden, utility, or post-process shader without a standard PBR surface.");
                return MaterialFidelityLevel.Unsupported;
            }

            if (IsComputeOrProceduralShader(shaderName))
            {
                diagnostics.Add($"Shader '{shaderName}' is procedural or compute-driven and cannot be faithfully represented in PBR.");
                return MaterialFidelityLevel.Unsupported;
            }

            if (hasGrabPass && !surface.CanRenderVisualPreview)
            {
                diagnostics.Add("Shader relies on GrabPass with no mappable PBR surface.");
                return MaterialFidelityLevel.Unsupported;
            }

            if (!surface.CanRenderVisualPreview)
            {
                diagnostics.Add("No mappable PBR surface channels were resolved for this material.");
                return MaterialFidelityLevel.Unsupported;
            }

            if (profile == MaterialPipelineProfile.Unknown)
            {
                diagnostics.Add("Shader reference is unresolved; material properties are approximated.");
                return MaterialFidelityLevel.Approximate;
            }

            if (profile == MaterialPipelineProfile.Hdrp)
            {
                diagnostics.Add("HDRP shader features (MaskMap packing, lighting model, or extended surface controls) are approximated.");
                return MaterialFidelityLevel.Approximate;
            }

            if (profile == MaterialPipelineProfile.Custom)
            {
                diagnostics.Add($"Custom shader '{shaderName}' is approximated via mapped PBR channels.");
                return MaterialFidelityLevel.Approximate;
            }

            if (hasGrabPass)
            {
                diagnostics.Add("Shader contains a GrabPass; refraction/grabbed framebuffer effects are approximated.");
                return MaterialFidelityLevel.Approximate;
            }

            bool isFaithfulSubFamily = surface.SubFamily is
                ShaderPreviewSubFamily.BuiltInStandard or
                ShaderPreviewSubFamily.BuiltInStandardRoughness or
                ShaderPreviewSubFamily.BuiltInAutodeskInteractive or
                ShaderPreviewSubFamily.BuiltInUnlit or
                ShaderPreviewSubFamily.BuiltInSpriteOrUi or
                ShaderPreviewSubFamily.UrpLit or
                ShaderPreviewSubFamily.UrpBakedLit or
                ShaderPreviewSubFamily.UrpUnlit;

            if (!isFaithfulSubFamily)
            {
                return MaterialFidelityLevel.Approximate;
            }

            if (hasApproximatedProperty
                || hasApproximatedTexture
                || hasUnsupportedTexture
                || unknownPropertyCount > 0
                || surface.UnsupportedFeatures.Count > 0)
            {
                return MaterialFidelityLevel.Approximate;
            }

            return MaterialFidelityLevel.Faithful;
        }

        private static bool IsComputeOrProceduralShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            if (shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return shaderName.Contains("Compute", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("RayTracing", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Procedural", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("GrabPass", StringComparison.OrdinalIgnoreCase);
        }

        private static ShaderRenderState ExtractRenderState(
            Shader? shader,
            MaterialPbrSurface pbrSurface,
            Dictionary<string, float> numericProps,
            Dictionary<string, Color> colorProps,
            HashSet<string> keywords,
            Dictionary<string, string> tags,
            int customRenderQueue,
            List<string> diagnostics,
            out bool hasGrabPass)
        {
            hasGrabPass = false;

            string blendSrc = "One";
            string blendDst = "Zero";
            string blendSrcAlpha = "One";
            string blendDstAlpha = "Zero";
            string blendOp = "Add";
            string blendOpAlpha = "Add";
            bool isBlendEnabled = false;
            bool alphaToMask = false;
            bool zWrite = true;
            string zTest = "LEqual";
            bool zClip = true;
            string cullMode = "Back";
            float offsetFactor = 0f;
            int offsetUnits = 0;
            int colorMask = 15;
            int stencilRef = 0;
            int stencilReadMask = 255;
            int stencilWriteMask = 255;
            string stencilComp = "Always";
            string stencilPass = "Keep";
            string stencilFail = "Keep";
            string stencilZFail = "Keep";
            bool hasActiveStencil = false;
            string renderType = "Opaque";
            int renderQueue = 2000;
            bool hasShaderPassState = false;
            bool hasMaterialOverride = false;

            // 1. Read primary serialized pass state from Shader (using SerializedShaderPreviewState read-only)
            var parsedForm = shader?.m_ParsedForm;
            if (parsedForm?.m_SubShaders is { Length: > 0 } subShaders)
            {
                var propVectorMap = BuildShaderPropertyVectorMap(parsedForm, numericProps, colorProps);
                var selectedSubShader = subShaders[0];
                SerializedPass? selectedPass = null;

                foreach (var sub in subShaders)
                {
                    if (sub?.m_Passes == null || sub.m_Passes.Length == 0)
                    {
                        continue;
                    }

                    foreach (var pass in sub.m_Passes)
                    {
                        if (pass == null)
                        {
                            continue;
                        }

                        if (pass.m_Type == PassType.Grab)
                        {
                            hasGrabPass = true;
                            continue;
                        }

                        if (pass.m_Type != PassType.Normal)
                        {
                            continue;
                        }

                        var lightMode = GetTagValue(pass.m_Tags, "LightMode");
                        if (!string.IsNullOrEmpty(lightMode) && AuxiliaryPassLightModes.Contains(lightMode))
                        {
                            continue;
                        }

                        selectedSubShader = sub;
                        selectedPass = pass;
                        break;
                    }

                    if (selectedPass != null)
                    {
                        break;
                    }
                }

                // Fallback to first normal pass if all passes were auxiliary
                if (selectedPass == null)
                {
                    foreach (var sub in subShaders)
                    {
                        if (sub?.m_Passes == null) continue;
                        var firstNormal = sub.m_Passes.FirstOrDefault(p => p != null && p.m_Type == PassType.Normal);
                        if (firstNormal != null)
                        {
                            selectedSubShader = sub;
                            selectedPass = firstNormal;
                            break;
                        }
                    }
                }

                var subRenderType = GetTagValue(selectedSubShader?.m_Tags, "RenderType");
                if (!string.IsNullOrWhiteSpace(subRenderType))
                {
                    renderType = subRenderType!;
                }

                var subQueueTag = GetTagValue(selectedSubShader?.m_Tags, "Queue");
                if (TryParseUnityQueueTag(subQueueTag, out int parsedQueue))
                {
                    renderQueue = parsedQueue;
                }

                if (selectedPass?.m_State != null)
                {
                    try
                    {
                        var previewState = SerializedShaderPreviewState.Read(selectedPass.m_State, propVectorMap);
                        hasShaderPassState = true;
                        blendSrc = previewState.Source.ToString();
                        blendDst = previewState.Destination.ToString();
                        blendSrcAlpha = previewState.SourceAlpha.ToString();
                        blendDstAlpha = previewState.DestinationAlpha.ToString();
                        blendOp = previewState.Operation.ToString();
                        blendOpAlpha = previewState.AlphaOperation.ToString();
                        isBlendEnabled = previewState.Blend;
                        alphaToMask = previewState.AlphaToMask;
                        zWrite = previewState.ZWrite;
                        zTest = previewState.ZTest.ToString();
                        zClip = previewState.ZClip;
                        cullMode = previewState.Cull.ToString();
                        offsetFactor = SanitizeFinite(previewState.OffsetFactor);
                        offsetUnits = previewState.OffsetUnits;
                        colorMask = previewState.ColorMask;

                        if (previewState.Stencil is { } st)
                        {
                            stencilRef = st.Reference;
                            stencilReadMask = st.ReadMask;
                            stencilWriteMask = st.WriteMask;
                            stencilComp = st.Front.Function.ToString();
                            stencilPass = st.Front.Pass.ToString();
                            stencilFail = st.Front.Fail.ToString();
                            stencilZFail = st.Front.DepthFail.ToString();
                            hasActiveStencil = true;
                        }
                    }
                    catch (InvalidDataException ex)
                    {
                        diagnostics.Add($"Shader pass render state fallback: {ex.Message}");
                    }
                }
            }

            // 2. Apply material tag overrides
            if (tags.TryGetValue("RenderType", out var matRenderType) && !string.IsNullOrWhiteSpace(matRenderType))
            {
                renderType = matRenderType.Trim();
                hasMaterialOverride = true;
            }

            // 3. Apply material surface / alpha clip / blend / depth / cull / stencil overrides
            bool isAlphaClipped = pbrSurface.AlphaMode == MaterialPbrAlphaMode.Mask
                || keywords.Contains("_ALPHATEST_ON")
                || GetNumericFlag(numericProps, "_AlphaClip")
                || GetNumericFlag(numericProps, "_AlphaCutoffEnable")
                || string.Equals(renderType, "TransparentCutout", StringComparison.OrdinalIgnoreCase);

            bool isTransparent = pbrSurface.AlphaMode == MaterialPbrAlphaMode.Blend
                || keywords.Contains("_ALPHABLEND_ON")
                || keywords.Contains("_ALPHAPREMULTIPLY_ON")
                || keywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                || string.Equals(renderType, "Transparent", StringComparison.OrdinalIgnoreCase)
                || TryGetIntProp(numericProps, "_Surface", out int surfaceVal) && surfaceVal == 1
                || TryGetIntProp(numericProps, "_SurfaceType", out int surfaceTypeVal) && surfaceTypeVal == 1
                || TryGetIntProp(numericProps, "_Mode", out int modeVal) && (modeVal == 2 || modeVal == 3);

            if (isTransparent && !hasShaderPassState)
            {
                blendSrc = "SrcAlpha";
                blendDst = "OneMinusSrcAlpha";
                blendSrcAlpha = "One";
                blendDstAlpha = "OneMinusSrcAlpha";
                isBlendEnabled = true;
                zWrite = false;
                if (string.Equals(renderType, "Opaque", StringComparison.OrdinalIgnoreCase))
                {
                    renderType = "Transparent";
                }
            }
            else if (isAlphaClipped && string.Equals(renderType, "Opaque", StringComparison.OrdinalIgnoreCase))
            {
                renderType = "TransparentCutout";
            }

            // Explicit _Blend / _BlendMode overrides (URP/HDRP) when explicit _SrcBlend/_DstBlend are not set
            if (isTransparent && !numericProps.ContainsKey("_SrcBlend") && !numericProps.ContainsKey("_DstBlend"))
            {
                if (TryGetIntProp(numericProps, "_Blend", out int blendMode)
                    || TryGetIntProp(numericProps, "_BlendMode", out blendMode))
                {
                    hasMaterialOverride = true;
                    switch (blendMode)
                    {
                        case 0: // Alpha
                            blendSrc = "SrcAlpha";
                            blendDst = "OneMinusSrcAlpha";
                            isBlendEnabled = true;
                            break;
                        case 1: // Premultiply
                            blendSrc = "One";
                            blendDst = "OneMinusSrcAlpha";
                            isBlendEnabled = true;
                            break;
                        case 2: // Additive
                            blendSrc = "SrcAlpha";
                            blendDst = "One";
                            isBlendEnabled = true;
                            break;
                        case 3: // Multiply
                            blendSrc = "DstColor";
                            blendDst = "Zero";
                            isBlendEnabled = true;
                            break;
                    }
                }
            }

            if (TryGetIntProp(numericProps, "_SrcBlend", out int srcBlendInt))
            {
                blendSrc = MapUnityBlendFactor(srcBlendInt);
                hasMaterialOverride = true;
            }
            if (TryGetIntProp(numericProps, "_DstBlend", out int dstBlendInt))
            {
                blendDst = MapUnityBlendFactor(dstBlendInt);
                hasMaterialOverride = true;
            }
            if (TryGetIntProp(numericProps, "_SrcBlendAlpha", out int srcBlendAlphaInt)
                || TryGetIntProp(numericProps, "_AlphaSrcBlend", out srcBlendAlphaInt))
            {
                blendSrcAlpha = MapUnityBlendFactor(srcBlendAlphaInt);
                hasMaterialOverride = true;
            }
            if (TryGetIntProp(numericProps, "_DstBlendAlpha", out int dstBlendAlphaInt)
                || TryGetIntProp(numericProps, "_AlphaDstBlend", out dstBlendAlphaInt))
            {
                blendDstAlpha = MapUnityBlendFactor(dstBlendAlphaInt);
                hasMaterialOverride = true;
            }
            if (TryGetIntProp(numericProps, "_BlendOp", out int blendOpInt))
            {
                blendOp = MapUnityBlendOp(blendOpInt);
                hasMaterialOverride = true;
            }
            if (TryGetIntProp(numericProps, "_BlendOpAlpha", out int blendOpAlphaInt))
            {
                blendOpAlpha = MapUnityBlendOp(blendOpAlphaInt);
                hasMaterialOverride = true;
            }

            isBlendEnabled = !string.Equals(blendSrc, "One", StringComparison.Ordinal)
                || !string.Equals(blendDst, "Zero", StringComparison.Ordinal)
                || !string.Equals(blendSrcAlpha, "One", StringComparison.Ordinal)
                || !string.Equals(blendDstAlpha, "Zero", StringComparison.Ordinal)
                || !string.Equals(blendOp, "Add", StringComparison.Ordinal)
                || !string.Equals(blendOpAlpha, "Add", StringComparison.Ordinal);

            if (TryGetIntProp(numericProps, "_AlphaToMask", out int atm))
            {
                alphaToMask = atm != 0;
                hasMaterialOverride = true;
            }

            if (TryGetIntProp(numericProps, "_ZWrite", out int zWriteInt))
            {
                zWrite = zWriteInt != 0;
                hasMaterialOverride = true;
            }
            else if (isTransparent && TryGetIntProp(numericProps, "_TransparentZWrite", out int tzWrite))
            {
                zWrite = tzWrite != 0;
                hasMaterialOverride = true;
            }

            if (TryGetIntProp(numericProps, "_ZTest", out int zTestInt)
                || (isTransparent && TryGetIntProp(numericProps, "_ZTestTransparent", out zTestInt)))
            {
                zTest = MapUnityCompareFunction(zTestInt);
                hasMaterialOverride = true;
            }

            if (TryGetIntProp(numericProps, "_Cull", out int cullInt)
                || TryGetIntProp(numericProps, "_CullMode", out cullInt))
            {
                cullMode = MapUnityCullMode(cullInt);
                hasMaterialOverride = true;
            }
            else if (GetNumericFlag(numericProps, "_DoubleSidedEnable") || pbrSurface.IsDoubleSided)
            {
                cullMode = "Off";
                hasMaterialOverride = true;
            }

            if (TryGetIntProp(numericProps, "_ColorMask", out int colorMaskInt))
            {
                colorMask = Math.Clamp(colorMaskInt, 0, 15);
                hasMaterialOverride = true;
            }

            // Stencil overrides
            bool stencilOverridden = false;
            if (TryGetIntProp(numericProps, "_Stencil", out int stRef)
                || TryGetIntProp(numericProps, "_StencilRef", out stRef))
            {
                stencilRef = Math.Clamp(stRef, 0, 255);
                stencilOverridden = true;
            }
            if (TryGetIntProp(numericProps, "_StencilReadMask", out int stRead))
            {
                stencilReadMask = Math.Clamp(stRead, 0, 255);
                stencilOverridden = true;
            }
            if (TryGetIntProp(numericProps, "_StencilWriteMask", out int stWrite))
            {
                stencilWriteMask = Math.Clamp(stWrite, 0, 255);
                stencilOverridden = true;
            }
            if (TryGetIntProp(numericProps, "_StencilComp", out int stComp))
            {
                stencilComp = MapUnityCompareFunction(stComp);
                stencilOverridden = true;
            }
            if (TryGetIntProp(numericProps, "_StencilPass", out int stPass)
                || TryGetIntProp(numericProps, "_StencilOp", out stPass))
            {
                stencilPass = MapUnityStencilOp(stPass);
                stencilOverridden = true;
            }
            if (TryGetIntProp(numericProps, "_StencilFail", out int stFail))
            {
                stencilFail = MapUnityStencilOp(stFail);
                stencilOverridden = true;
            }
            if (TryGetIntProp(numericProps, "_StencilZFail", out int stZFail))
            {
                stencilZFail = MapUnityStencilOp(stZFail);
                stencilOverridden = true;
            }

            if (stencilOverridden)
            {
                hasMaterialOverride = true;
                hasActiveStencil = hasActiveStencil
                    || stencilRef != 0
                    || !string.Equals(stencilComp, "Always", StringComparison.Ordinal)
                    || !string.Equals(stencilPass, "Keep", StringComparison.Ordinal)
                    || !string.Equals(stencilFail, "Keep", StringComparison.Ordinal)
                    || !string.Equals(stencilZFail, "Keep", StringComparison.Ordinal);
            }

            // Render queue resolution
            if (customRenderQueue >= 0)
            {
                renderQueue = customRenderQueue;
                hasMaterialOverride = true;
            }
            else
            {
                if (isTransparent && renderQueue < 2500)
                {
                    renderQueue = 3000;
                }
                else if (isAlphaClipped && renderQueue < 2450)
                {
                    renderQueue = 2450;
                }

                if (TryGetIntProp(numericProps, "_QueueOffset", out int queueOffset) && queueOffset != 0)
                {
                    renderQueue += queueOffset;
                    hasMaterialOverride = true;
                }
            }

            var sortedKeywords = keywords.Count == 0
                ? (IReadOnlyList<string>)Array.Empty<string>()
                : keywords.OrderBy(k => k, StringComparer.Ordinal).ToArray();

            string stateSource = (hasShaderPassState, hasMaterialOverride) switch
            {
                (true, true) => "ShaderPass+MaterialOverrides",
                (true, false) => "ShaderPass",
                (false, true) => "MaterialOverrides",
                _ => "Default"
            };

            return new ShaderRenderState
            {
                BlendSrc = blendSrc,
                BlendDst = blendDst,
                BlendSrcAlpha = blendSrcAlpha,
                BlendDstAlpha = blendDstAlpha,
                BlendOp = blendOp,
                BlendOpAlpha = blendOpAlpha,
                IsBlendEnabled = isBlendEnabled,
                AlphaToMask = alphaToMask,
                ZWrite = zWrite,
                ZTest = zTest,
                ZClip = zClip,
                CullMode = cullMode,
                OffsetFactor = offsetFactor,
                OffsetUnits = offsetUnits,
                ColorMask = colorMask,
                StencilRef = stencilRef,
                StencilReadMask = stencilReadMask,
                StencilWriteMask = stencilWriteMask,
                StencilComp = stencilComp,
                StencilPass = stencilPass,
                StencilFail = stencilFail,
                StencilZFail = stencilZFail,
                HasActiveStencil = hasActiveStencil,
                RenderQueue = renderQueue,
                RenderType = renderType,
                ShaderKeywords = sortedKeywords,
                IsTransparent = isTransparent,
                IsAlphaClipped = isAlphaClipped,
                StateSource = stateSource
            };
        }

        private static MaterialTextureSlotRecord BuildTextureSlotRecord(
            string propertyName,
            UnityTexEnv texEnv,
            string? mappedSlot,
            SerializedProperty? shaderPropDecl,
            MaterialPbrSurface pbrSurface,
            ReconstructedMaterial reconstructed,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures)
        {
            Texture? texture = null;
            if (resolvedTextures != null && resolvedTextures.TryGetValue(propertyName, out var explicitTex))
            {
                texture = explicitTex;
            }
            else if (texEnv.m_Texture != null && !texEnv.m_Texture.IsNull)
            {
                try
                {
                    texEnv.m_Texture.TryGet(out texture);
                }
                catch
                {
                    texture = null;
                }
            }

            var textureKind = ResolveTextureKind(texture, shaderPropDecl);
            string textureName = texture?.m_Name ?? string.Empty;
            string sourceFile = texture?.assetsFile?.fileName ?? string.Empty;
            long pathId = texture?.m_PathID ?? (texEnv.m_Texture != null ? texEnv.m_Texture.m_PathID : 0);

            int width = 0;
            int height = 0;
            int depthOrSlices = 1;
            int mipCount = 0;
            int? rawColorSpace = null;
            TextureFormat? textureFormat = null;
            string formatName = string.Empty;

            switch (texture)
            {
                case Texture2D tex2D:
                    width = tex2D.m_Width;
                    height = tex2D.m_Height;
                    depthOrSlices = Math.Max(1, tex2D.m_ImageCount);
                    mipCount = tex2D.m_MipCount > 0 ? tex2D.m_MipCount : (tex2D.m_MipMap ? ComputeMipCount(width, height) : 1);
                    rawColorSpace = tex2D.m_ColorSpace;
                    textureFormat = tex2D.m_TextureFormat;
                    formatName = tex2D.m_TextureFormat.ToString();
                    break;

                case Texture2DArray texArray:
                    width = texArray.m_Width;
                    height = texArray.m_Height;
                    depthOrSlices = Math.Max(1, texArray.m_Depth);
                    mipCount = Math.Max(1, texArray.m_MipCount);
                    rawColorSpace = texArray.m_ColorSpace;
                    textureFormat = texArray.m_TextureFormat;
                    formatName = texArray.m_TextureFormat.ToString();
                    break;

                case Texture3D tex3D:
                    width = tex3D.m_Width;
                    height = tex3D.m_Height;
                    depthOrSlices = Math.Max(1, tex3D.m_Depth);
                    mipCount = Math.Max(1, tex3D.m_MipCount);
                    rawColorSpace = tex3D.m_ColorSpace;
                    textureFormat = tex3D.m_TextureFormat;
                    formatName = tex3D.m_TextureFormat.ToString();
                    break;

                case Cubemap cubemap:
                    width = cubemap.Image.m_Width;
                    height = cubemap.Image.m_Height;
                    depthOrSlices = 6;
                    mipCount = cubemap.Image.m_MipCount > 0 ? cubemap.Image.m_MipCount : (cubemap.Image.m_MipMap ? ComputeMipCount(width, height) : 1);
                    rawColorSpace = cubemap.Image.m_ColorSpace;
                    textureFormat = cubemap.Image.m_TextureFormat;
                    formatName = cubemap.Image.m_TextureFormat.ToString();
                    break;
            }

            bool isHdr = textureFormat.HasValue && HdrTextureExporter.IsHdrFormat(textureFormat.Value);
            bool isNormalSlot = string.Equals(mappedSlot, "Normal", StringComparison.Ordinal)
                || NormalSlotNames.Contains(propertyName)
                || (textureFormat is TextureFormat.BC5 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED);

            bool isDataLinearSlot = isNormalSlot
                || LinearDataSlotNames.Contains(propertyName)
                || mappedSlot is "MetallicRoughness" or "MaskMap" or "Occlusion";

            bool isLinear;
            bool isSrgb;
            if (isHdr || isDataLinearSlot)
            {
                isLinear = true;
                isSrgb = false;
            }
            else if (rawColorSpace.HasValue)
            {
                // Unity m_ColorSpace: 0 = Linear, 1 = sRGB (Gamma)
                isSrgb = rawColorSpace.Value == 1;
                isLinear = !isSrgb;
            }
            else
            {
                // Color/albedo/emission defaults to sRGB
                isSrgb = true;
                isLinear = false;
            }

            string swizzleHint = ComputeSwizzleHint(propertyName, mappedSlot, isNormalSlot, textureFormat, pbrSurface.MaskPacking);

            bool isUnknownSlot = string.IsNullOrEmpty(mappedSlot);
            MaterialFidelityLevel fidelity;
            string? notes = null;

            if (isUnknownSlot)
            {
                fidelity = MaterialFidelityLevel.Unsupported;
                notes = "Unmapped/custom texture slot preserved losslessly.";
            }
            else if (textureKind is MaterialTextureKind.Texture2DArray or MaterialTextureKind.Texture3D or MaterialTextureKind.Cubemap)
            {
                fidelity = MaterialFidelityLevel.Approximate;
                notes = $"{textureKind} binding preserved in metadata; standard PBR export flattens or approximates non-2D textures.";
            }
            else if (mappedSlot is "MaskMap" or "Specular")
            {
                fidelity = MaterialFidelityLevel.Approximate;
                notes = mappedSlot == "MaskMap"
                    ? "HDRP MaskMap unpacked to metallic/roughness/occlusion."
                    : "Specular-glossiness map approximated in metallic-roughness PBR.";
            }
            else
            {
                fidelity = MaterialFidelityLevel.Faithful;
            }

            float sx = SanitizeFinite(texEnv.m_Scale.X, 1f);
            float sy = SanitizeFinite(texEnv.m_Scale.Y, 1f);
            float ox = SanitizeFinite(texEnv.m_Offset.X, 0f);
            float oy = SanitizeFinite(texEnv.m_Offset.Y, 0f);
            var binding = reconstructed.AllTextureBindings.FirstOrDefault(b => string.Equals(b.PropertyName, propertyName, StringComparison.OrdinalIgnoreCase));
            var sampler = binding?.Sampler ?? MaterialSamplerSettings.FromTexture(texture);
            int uvChannel = binding?.UvChannel ?? 0;

            return new MaterialTextureSlotRecord
            {
                PropertyName = propertyName,
                MappedSlot = mappedSlot,
                TextureName = textureName,
                SourceFile = sourceFile,
                PathId = pathId,
                TextureKind = textureKind,
                TextureFormatName = formatName,
                Width = width,
                Height = height,
                DepthOrSlices = depthOrSlices,
                IsLinear = isLinear,
                IsSrgb = isSrgb,
                IsHdr = isHdr,
                IsNormalMap = isNormalSlot,
                SwizzleHint = swizzleHint,
                MipCount = mipCount,
                Scale = new[] { sx, sy },
                Offset = new[] { ox, oy },
                UvChannel = uvChannel,
                Sampler = sampler,
                Fidelity = fidelity,
                IsUnknownSlot = isUnknownSlot,
                Notes = notes
            };
        }

        private static MaterialTextureKind ResolveTextureKind(Texture? texture, SerializedProperty? shaderPropDecl)
        {
            return texture switch
            {
                Texture2D => MaterialTextureKind.Texture2D,
                Texture2DArray => MaterialTextureKind.Texture2DArray,
                Cubemap => MaterialTextureKind.Cubemap,
                Texture3D => MaterialTextureKind.Texture3D,
                _ => shaderPropDecl?.m_DefTexture?.m_TexDim switch
                {
                    TextureDimension.Tex2D => MaterialTextureKind.Texture2D,
                    TextureDimension.Tex2DArray => MaterialTextureKind.Texture2DArray,
                    TextureDimension.Cube or TextureDimension.CubeArray => MaterialTextureKind.Cubemap,
                    TextureDimension.Tex3D => MaterialTextureKind.Texture3D,
                    _ => MaterialTextureKind.Unknown
                }
            };
        }

        private static string ComputeSwizzleHint(
            string propertyName,
            string? mappedSlot,
            bool isNormalMap,
            TextureFormat? format,
            MaskMapPackingKind maskPacking)
        {
            if (isNormalMap)
            {
                var descriptor = NormalMapReconstruction.Classify(format ?? 0, propertyName: propertyName);
                return descriptor.SwizzleHint;
            }

            if (string.Equals(mappedSlot, "MaskMap", StringComparison.Ordinal)
                || propertyName.Equals("_MaskMap", StringComparison.OrdinalIgnoreCase)
                || maskPacking == MaskMapPackingKind.HdrpMaskMapRgba && string.Equals(mappedSlot, "MetallicRoughness", StringComparison.Ordinal))
            {
                return "HDRP_MaskMap_R_Metallic_G_AO_B_Detail_A_Smoothness";
            }

            if (propertyName.Equals("_MetallicGlossMap", StringComparison.OrdinalIgnoreCase))
            {
                return "Unity_R_Metallic_A_Smoothness";
            }

            if (propertyName.Equals("_SpecGlossMap", StringComparison.OrdinalIgnoreCase))
            {
                return "Unity_RGB_Specular_A_Smoothness";
            }

            return "None";
        }

        private static readonly Dictionary<string, string> StandardTextureSlotMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["_MainTex"] = "BaseColor",
            ["_BaseMap"] = "BaseColor",
            ["_BaseColorMap"] = "BaseColor",
            ["_UnlitColorMap"] = "BaseColor",
            ["_AlbedoMap"] = "BaseColor",
            ["_BumpMap"] = "Normal",
            ["_NormalMap"] = "Normal",
            ["_NormalMap0"] = "Normal",
            ["_MetallicGlossMap"] = "MetallicRoughness",
            ["_MetallicMap"] = "MetallicRoughness",
            ["_RoughnessMap"] = "MetallicRoughness",
            ["_MaskMap"] = "MaskMap",
            ["_MaskMap0"] = "MaskMap",
            ["_OcclusionMap"] = "Occlusion",
            ["_AOMap"] = "Occlusion",
            ["_EmissionMap"] = "Emission",
            ["_EmissiveColorMap"] = "Emission",
            ["_EmissiveMap"] = "Emission",
            ["_SpecGlossMap"] = "Specular",
            ["_SpecularColorMap"] = "Specular"
        };

        private static Dictionary<string, string> BuildMappedTextureSlotLookup(MaterialPbrSurface surface)
        {
            var map = new Dictionary<string, string>(StandardTextureSlotMap, StringComparer.OrdinalIgnoreCase);

            void Add(MaterialPbrTextureSlot? slot, string mappedName)
            {
                if (slot != null && !string.IsNullOrWhiteSpace(slot.PropertyName))
                {
                    map[slot.PropertyName] = mappedName;
                }
            }

            Add(surface.BaseColorSlot, "BaseColor");
            Add(surface.NormalSlot, "Normal");
            Add(surface.MetallicRoughnessOrMaskSlot,
                surface.MaskPacking == MaskMapPackingKind.HdrpMaskMapRgba ? "MaskMap" : "MetallicRoughness");
            Add(surface.OcclusionSlot, "Occlusion");
            Add(surface.EmissionSlot, "Emission");
            Add(surface.SpecularSlot, "Specular");

            return map;
        }

        private static MaterialConversionDiagnostic BuildConversionDiagnostic(
            string materialName,
            string shaderName,
            MaterialPbrSurface surface,
            MaterialFidelityLevel overallFidelity,
            List<MaterialTextureSlotRecord> textureSlots)
        {
            var mode = overallFidelity switch
            {
                MaterialFidelityLevel.Faithful when surface.IsUnlit => MaterialConversionMode.Unlit,
                MaterialFidelityLevel.Faithful => MaterialConversionMode.StandardPbr,
                MaterialFidelityLevel.Approximate when surface.IsUnlit => MaterialConversionMode.Unlit,
                MaterialFidelityLevel.Approximate => MaterialConversionMode.PbrApproximation,
                _ => MaterialConversionMode.BasicFallback
            };

            var alphaMode = surface.AlphaMode switch
            {
                MaterialPbrAlphaMode.Mask => "MASK",
                MaterialPbrAlphaMode.Blend => "BLEND",
                _ => "OPAQUE"
            };

            var ignoredSlots = textureSlots
                .Where(s => s.IsUnknownSlot)
                .Select(s => s.PropertyName)
                .ToList();

            var extensions = new List<string>(2);
            if (surface.IsUnlit)
            {
                extensions.Add("KHR_materials_unlit");
            }
            if (surface.ClearCoat > 0.001f)
            {
                extensions.Add("KHR_materials_clearcoat");
            }

            return new MaterialConversionDiagnostic
            {
                MaterialName = materialName,
                ShaderName = shaderName,
                ShaderClassification = surface.SubFamilyLabel,
                Mode = mode,
                AlphaMode = alphaMode,
                PreservedChannels = surface.PreservedVisualChannels.ToList(),
                ExtensionsUsed = extensions,
                Approximations = surface.ApproximatedFeatures.ToList(),
                IgnoredTextureSlots = ignoredSlots,
                MissingTextures = new List<string>()
            };
        }

        private static Dictionary<string, SerializedProperty> BuildShaderPropertyDeclarationMap(Shader? shader)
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

        private static Dictionary<string, SysVec4> BuildShaderPropertyVectorMap(
            SerializedShader parsedForm,
            Dictionary<string, float> numericProps,
            Dictionary<string, Color> colorProps)
        {
            var map = new Dictionary<string, SysVec4>(StringComparer.Ordinal);
            var props = parsedForm.m_PropInfo?.m_Props;
            if (props != null)
            {
                foreach (var prop in props)
                {
                    if (prop == null || string.IsNullOrWhiteSpace(prop.m_Name) || prop.m_DefValue is not { Length: >= 1 } def)
                    {
                        continue;
                    }

                    map[prop.m_Name] = def.Length >= 4
                        ? new SysVec4(SanitizeFinite(def[0]), SanitizeFinite(def[1]), SanitizeFinite(def[2]), SanitizeFinite(def[3]))
                        : new SysVec4(SanitizeFinite(def[0]), 0f, 0f, 0f);
                }
            }

            foreach (var kv in numericProps)
            {
                map[kv.Key] = new SysVec4(SanitizeFinite(kv.Value), 0f, 0f, 0f);
            }

            foreach (var kv in colorProps)
            {
                map[kv.Key] = new SysVec4(
                    SanitizeFinite(kv.Value.R),
                    SanitizeFinite(kv.Value.G),
                    SanitizeFinite(kv.Value.B),
                    SanitizeFinite(kv.Value.A));
            }

            return map;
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
                    // Fall back to m_Name when ShaderLab header is absent.
                }

                if (!string.IsNullOrWhiteSpace(shader.m_Name))
                {
                    return shader.m_Name.Trim();
                }
            }

            return string.Empty;
        }

        private static IReadOnlyDictionary<string, Texture2D?>? BuildTexture2DMap(
            Dictionary<string, UnityTexEnv> texEnvs,
            IReadOnlyDictionary<string, Texture?>? resolvedTextures)
        {
            if (resolvedTextures == null || resolvedTextures.Count == 0)
            {
                return null;
            }

            var map = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in resolvedTextures)
            {
                if (kv.Value is Texture2D tex2D)
                {
                    map[kv.Key] = tex2D;
                }
                else if (kv.Value is Cubemap cubemap)
                {
                    map[kv.Key] = cubemap.Image;
                }
            }
            return map.Count > 0 ? map : null;
        }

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
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
            }
            return null;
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
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            result.TryAdd(kv.Key, kv.Value);
                        }
                    }
                }
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
            }
            return result;
        }

        private static Dictionary<string, float> CollectEffectiveFloats(Material mat)
        {
            var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var arr = current.m_SavedProperties?.m_Floats;
                if (arr != null)
                {
                    foreach (var kv in arr)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            result.TryAdd(kv.Key, kv.Value);
                        }
                    }
                }
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
            }
            return result;
        }

        private static Dictionary<string, int> CollectEffectiveInts(Material mat)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? current = mat;
            while (current != null && visited.Add(current))
            {
                var arr = current.m_SavedProperties?.m_Ints;
                if (arr != null)
                {
                    foreach (var kv in arr)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            result.TryAdd(kv.Key, kv.Value);
                        }
                    }
                }
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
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
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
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
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            result.TryAdd(kv.Key, kv.Value);
                        }
                    }
                }
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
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
                if (!TryGetPPtrSafe(current.m_Parent, out current))
                {
                    break;
                }
            }
            return -1;
        }

        private static Dictionary<string, float> BuildCombinedNumericLookup(
            Dictionary<string, float> floats,
            Dictionary<string, int> ints)
        {
            var map = new Dictionary<string, float>(floats, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in ints)
            {
                map.TryAdd(kv.Key, kv.Value);
            }
            return map;
        }

        private static bool TryGetPPtrSafe<T>(PPtr<T>? pptr, out T? result) where T : Object
        {
            result = null;
            if (pptr == null || pptr.IsNull)
            {
                return false;
            }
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

        private static string? GetTagValue(SerializedTagMap? tagMap, string key)
        {
            if (tagMap?.tags == null)
            {
                return null;
            }

            foreach (var kv in tagMap.tags)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }
            return null;
        }

        private static bool TryParseUnityQueueTag(string? tag, out int queue)
        {
            queue = 2000;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            var trimmed = tag.Trim();
            int offset = 0;
            int signIndex = trimmed.IndexOfAny(new[] { '+', '-' });
            string baseName = trimmed;
            if (signIndex > 0)
            {
                baseName = trimmed[..signIndex].Trim();
                if (!int.TryParse(trimmed[signIndex..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
                {
                    offset = 0;
                }
            }

            if (baseName.Equals("Background", StringComparison.OrdinalIgnoreCase))
            {
                queue = 1000 + offset;
                return true;
            }
            if (baseName.Equals("Geometry", StringComparison.OrdinalIgnoreCase))
            {
                queue = 2000 + offset;
                return true;
            }
            if (baseName.Equals("AlphaTest", StringComparison.OrdinalIgnoreCase))
            {
                queue = 2450 + offset;
                return true;
            }
            if (baseName.Equals("Transparent", StringComparison.OrdinalIgnoreCase))
            {
                queue = 3000 + offset;
                return true;
            }
            if (baseName.Equals("Overlay", StringComparison.OrdinalIgnoreCase))
            {
                queue = 4000 + offset;
                return true;
            }

            return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out queue);
        }

        private static bool TryGetIntProp(Dictionary<string, float> props, string name, out int value)
        {
            if (props.TryGetValue(name, out float raw) && float.IsFinite(raw))
            {
                value = (int)MathF.Round(raw, MidpointRounding.AwayFromZero);
                return true;
            }
            value = 0;
            return false;
        }

        private static bool GetNumericFlag(Dictionary<string, float> props, string name)
        {
            return props.TryGetValue(name, out float raw) && float.IsFinite(raw) && raw > 0.5f;
        }

        private static string MapUnityBlendFactor(int value) => value switch
        {
            0 => nameof(ShaderPreviewBlend.Zero),
            1 => nameof(ShaderPreviewBlend.One),
            2 => nameof(ShaderPreviewBlend.DstColor),
            3 => nameof(ShaderPreviewBlend.SrcColor),
            4 => nameof(ShaderPreviewBlend.OneMinusDstColor),
            5 => nameof(ShaderPreviewBlend.SrcAlpha),
            6 => nameof(ShaderPreviewBlend.OneMinusSrcColor),
            7 => nameof(ShaderPreviewBlend.DstAlpha),
            8 => nameof(ShaderPreviewBlend.OneMinusDstAlpha),
            9 => nameof(ShaderPreviewBlend.SrcAlphaSaturate),
            10 => nameof(ShaderPreviewBlend.OneMinusSrcAlpha),
            _ => nameof(ShaderPreviewBlend.One)
        };

        private static string MapUnityBlendOp(int value) => value switch
        {
            0 => nameof(ShaderPreviewBlendOp.Add),
            1 => nameof(ShaderPreviewBlendOp.Sub),
            2 => nameof(ShaderPreviewBlendOp.RevSub),
            3 => nameof(ShaderPreviewBlendOp.Min),
            4 => nameof(ShaderPreviewBlendOp.Max),
            _ => nameof(ShaderPreviewBlendOp.Add)
        };

        private static string MapUnityCullMode(int value) => value switch
        {
            0 => nameof(ShaderPreviewCull.Off),
            1 => nameof(ShaderPreviewCull.Front),
            2 => nameof(ShaderPreviewCull.Back),
            _ => nameof(ShaderPreviewCull.Back)
        };

        private static string MapUnityCompareFunction(int value) => value switch
        {
            0 => nameof(ShaderPreviewDepth.Off),
            1 => nameof(ShaderPreviewDepth.Never),
            2 => nameof(ShaderPreviewDepth.Less),
            3 => nameof(ShaderPreviewDepth.Equal),
            4 => nameof(ShaderPreviewDepth.LEqual),
            5 => nameof(ShaderPreviewDepth.Greater),
            6 => nameof(ShaderPreviewDepth.NotEqual),
            7 => nameof(ShaderPreviewDepth.GEqual),
            8 => nameof(ShaderPreviewDepth.Always),
            _ => nameof(ShaderPreviewDepth.LEqual)
        };

        private static string MapUnityStencilOp(int value) => value switch
        {
            0 => nameof(ShaderPreviewStencilOp.Keep),
            1 => nameof(ShaderPreviewStencilOp.Zero),
            2 => nameof(ShaderPreviewStencilOp.Replace),
            3 => nameof(ShaderPreviewStencilOp.IncrSat),
            4 => nameof(ShaderPreviewStencilOp.DecrSat),
            5 => nameof(ShaderPreviewStencilOp.Invert),
            6 => nameof(ShaderPreviewStencilOp.IncrWrap),
            7 => nameof(ShaderPreviewStencilOp.DecrWrap),
            _ => nameof(ShaderPreviewStencilOp.Keep)
        };

        private static int ComputeMipCount(int width, int height)
        {
            int maxDim = Math.Max(width, height);
            if (maxDim <= 0)
            {
                return 0;
            }
            int mips = 1;
            while (maxDim > 1)
            {
                maxDim >>= 1;
                mips++;
            }
            return mips;
        }

        private static float SanitizeFinite(float value, float fallback = 0f)
        {
            return float.IsFinite(value) ? value : fallback;
        }
    }
}
