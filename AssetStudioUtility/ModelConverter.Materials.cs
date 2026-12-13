using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    /// <summary>
    /// Classifies how a Unity material's shader was resolved during model/scene export conversion.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MaterialShaderResolutionKind
    {
        StandardPbr = 0,
        KnownCustomMapping = 1,
        GenericPropertyFallback = 2,
        UnresolvedShaderFallback = 3
    }

    /// <summary>
    /// Structured per-material shader resolution record produced by <see cref="ModelConverter"/>
    /// and surfaced in scene export manifests and reports whenever a shader is approximated or falls back.
    /// </summary>
    public sealed class MaterialShaderResolutionRecord
    {
        public string MaterialName { get; init; } = string.Empty;
        public string ShaderName { get; init; } = string.Empty;
        public MaterialShaderResolutionKind ResolutionKind { get; init; } = MaterialShaderResolutionKind.StandardPbr;
        public string Classification { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
        public bool UsedFallbackDiffusePromotion { get; init; }
        public List<string> MappedSlots { get; init; } = new();
        public List<string> UnmappedTextureSlots { get; init; } = new();

        [JsonIgnore]
        public bool RequiresFallbackDiagnostic =>
            ResolutionKind != MaterialShaderResolutionKind.StandardPbr
            || UsedFallbackDiffusePromotion;

        public ExportDiagnostic? ToExportDiagnostic(string sourceFile = "", long pathId = 0)
        {
            if (!RequiresFallbackDiagnostic)
            {
                return null;
            }

            bool isUnresolved = ResolutionKind == MaterialShaderResolutionKind.UnresolvedShaderFallback;
            var code = isUnresolved ? "UnresolvedShaderFallback" : "ShaderFallbackApproximation";
            var severity = (isUnresolved
                || ResolutionKind == MaterialShaderResolutionKind.GenericPropertyFallback
                || UsedFallbackDiffusePromotion
                || UnmappedTextureSlots.Count > 0)
                ? ExportDiagnosticSeverity.Warning
                : ExportDiagnosticSeverity.Info;

            var shaderLabel = string.IsNullOrWhiteSpace(ShaderName) ? "<unresolved>" : ShaderName;
            var details = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(Reason))
            {
                details.Add(Reason);
            }
            if (MappedSlots.Count > 0)
            {
                details.Add($"mapped: {string.Join(", ", MappedSlots)}");
            }
            if (UnmappedTextureSlots.Count > 0)
            {
                details.Add($"unmapped texture slots: {string.Join(", ", UnmappedTextureSlots)}");
            }

            var detailText = details.Count > 0 ? $" ({string.Join(" | ", details)})" : string.Empty;
            return new ExportDiagnostic
            {
                Severity = severity,
                Outcome = ExportItemOutcome.Exported,
                Code = code,
                AssetType = "Material",
                AssetName = MaterialName,
                SourceFile = sourceFile ?? string.Empty,
                PathId = pathId,
                FieldOrResource = shaderLabel,
                Message = $"Material '{MaterialName}' (shader '{shaderLabel}', resolution={ResolutionKind}){detailText}."
            };
        }
    }

    public partial class ModelConverter
    {
        private readonly Dictionary<Material, ImportedMaterial> convertedMaterials = new();
        private readonly List<MaterialShaderResolutionRecord> _materialShaderResolutions = new();

        public IReadOnlyList<MaterialShaderResolutionRecord> MaterialShaderResolutions => _materialShaderResolutions;

        internal void IncludeSelectedAssets(IReadOnlyList<Material> materials, IReadOnlyList<Texture2D> textures,
            CancellationToken token)
        {
            if (materials.Count == 0 && textures.Count == 0) return;
            foreach (var material in materials)
            {
                token.ThrowIfCancellationRequested();
                ConvertMaterial(material);
            }
            foreach (var texture in textures)
            {
                token.ThrowIfCancellationRequested();
                var name = AllocateOrGetConvertedTextureName(texture);
                ConvertTexture2D(texture, name, string.Empty, string.Empty);
            }
            FlushPendingTextures();
            foreach (var texture in textures)
            {
                var imported = ImportedHelpers.FindTexture(textureNameDictionary[texture], TextureList)
                    ?? throw new InvalidDataException($"Cannot decode selected texture '{texture.m_Name}' ({texture.m_PathID}).");
                imported.ExplicitlySelected = true;
            }
        }

        private ImportedMaterial ConvertMaterial(Material? mat)
        {
            ImportedMaterial? iMat;
            if (mat != null)
            {
                if (convertedMaterials.TryGetValue(mat, out var existing))
                    return existing;
                var baseName = string.IsNullOrEmpty(mat.m_Name) ? $"Material_{mat.m_PathID}" : mat.m_Name;
                var name = baseName;
                for (int suffix = 2; ImportedHelpers.FindMaterial(name, MaterialList) != null; suffix++)
                    name = $"{baseName}_{suffix}";
                iMat = new ImportedMaterial { Name = name };
                convertedMaterials.Add(mat, iMat);
                //default values
                iMat.Diffuse = new Color(0.8f, 0.8f, 0.8f, 1);
                iMat.Ambient = new Color(0.2f, 0.2f, 0.2f, 1);
                iMat.Emissive = new Color(0, 0, 0, 1);
                iMat.Specular = new Color(0.2f, 0.2f, 0.2f, 1);
                iMat.Reflection = new Color(0, 0, 0, 1);
                iMat.Shininess = 20f;
                iMat.Transparency = 0f;
                iMat.DoubleSided = mat.m_DoubleSidedGI;

                var effectiveColors = CollectEffectiveMaterialColors(mat);
                var effectiveFloats = CollectEffectiveMaterialFloatsAndInts(mat);
                var effectiveKeywords = CollectEffectiveMaterialKeywords(mat);
                var effectiveTags = CollectEffectiveMaterialTags(mat);
                var customRenderQueue = ResolveEffectiveRenderQueue(mat);
                var (resolvedShader, shaderName) = ResolveMaterialShaderInfo(mat);
                var shaderInspection = InspectParsedShader(resolvedShader);
                var shaderMeta = ShaderPropertyMetadata.GetOrCreate(resolvedShader);

                foreach (var kv in shaderInspection.SubShaderTags)
                {
                    if (!effectiveTags.ContainsKey(kv.Key))
                    {
                        effectiveTags[kv.Key] = kv.Value;
                    }
                }

                if (shaderInspection.ForwardPassCullOff)
                {
                    iMat.DoubleSided = true;
                }

                bool hasExplicitBaseColor = false;
                bool alphaClipEnabled = false;
                Color? rawEmissionColor = null;
                Color? rawHdrpEmissiveColor = null;
                Color? rawHdrpEmissiveColorLdr = null;
                Color? rawCustomEmissiveColor = null;
                Color? rawGlowColor = null;
                float? standardMode = null;
                float? urpSurface = null;
                float? hdrpSurfaceType = null;
                float? urpBlend = null;
                float? srcBlend = null;
                float? dstBlend = null;
                float? zWrite = null;
                float? explicitIor = null;
                float? explicitOpacity = null;
                float? alphaClipFloat = null;
                float? useAlphaClipFloat = null;
                float? alphaClippingFloat = null;
                float? explicitCutoffPrimary = null;
                float? explicitCutoffAlias = null;
                float? explicitMetallicPrimary = null;
                float? explicitMetallicAlias = null;
                float? explicitRoughnessPrimary = null;
                float? explicitRoughnessAlias = null;
                float? explicitSmoothnessPrimary = null;
                float? explicitSmoothnessAlias = null;
                float? explicitNormalScalePrimary = null;
                float? explicitNormalScaleAlias = null;
                float? explicitEmissionToggle = null;
                float? explicitEmissionIntensity = null;
                float? cullFloat = null;
                float? cullModeFloat = null;
                float? cullUnderscoreModeFloat = null;
                float? cullingModeFloat = null;
                float? cullModeForwardFloat = null;
                float? renderFaceFloat = null;
                float? doubleSidedEnableFloat = null;

                foreach (var col in effectiveColors)
                {
                    if (col.Key.Equals("_SColor", StringComparison.OrdinalIgnoreCase))
                    {
                        iMat.Ambient = col.Value;
                    }
                    else if (col.Key.Equals("_EmissionColor", StringComparison.OrdinalIgnoreCase))
                    {
                        rawEmissionColor = col.Value;
                    }
                    else if (col.Key.Equals("_EmissiveColor", StringComparison.OrdinalIgnoreCase))
                    {
                        rawHdrpEmissiveColor = col.Value;
                    }
                    else if (col.Key.Equals("_EmissiveColorLDR", StringComparison.OrdinalIgnoreCase))
                    {
                        rawHdrpEmissiveColorLdr = col.Value;
                    }
                    else if (col.Key.Equals("_EmissionCol", StringComparison.OrdinalIgnoreCase)
                        || col.Key.Equals("_EmisColor", StringComparison.OrdinalIgnoreCase)
                        || col.Key.Equals("_EmmisiveColor", StringComparison.OrdinalIgnoreCase))
                    {
                        rawCustomEmissiveColor ??= col.Value;
                    }
                    else if (col.Key.Equals("_GlowColor", StringComparison.OrdinalIgnoreCase))
                    {
                        rawGlowColor = col.Value;
                    }
                    else if (col.Key.Equals("_SpecularColor", StringComparison.OrdinalIgnoreCase)
                        || col.Key.Equals("_SpecColor", StringComparison.OrdinalIgnoreCase))
                    {
                        iMat.Specular = col.Value;
                    }
                    else if (col.Key.Equals("_ReflectColor", StringComparison.OrdinalIgnoreCase))
                    {
                        iMat.Reflection = col.Value;
                    }
                }

                // Resolve primary Diffuse/BaseColor: prefer shader-declared [MainColor] / Shader Graph Albedo color
                // (e.g. Color_<hex> "ALBEDO COLOR") over stale undeclared _Color left in m_SavedProperties.
                if (shaderMeta != null && shaderMeta.HasDeclaredProperties)
                {
                    var declaredMainColor = shaderMeta.DeclaredMainColorProperty;
                    if (!string.IsNullOrWhiteSpace(declaredMainColor))
                    {
                        if (TryGetEffectiveColor(effectiveColors, declaredMainColor, out var declaredCol))
                        {
                            iMat.Diffuse = declaredCol;
                            hasExplicitBaseColor = true;
                        }
                        else if (!shaderMeta.ContainsDeclaredProperty("_BaseColor")
                            && !shaderMeta.ContainsDeclaredProperty("_Color")
                            && shaderMeta.DeclaredMainColorDescriptor?.DefaultColor is Color defCol)
                        {
                            iMat.Diffuse = defCol;
                            hasExplicitBaseColor = true;
                        }
                    }

                    if (!hasExplicitBaseColor)
                    {
                        if (shaderMeta.ContainsDeclaredProperty("_BaseColor") && TryGetEffectiveColor(effectiveColors, "_BaseColor", out var bc))
                        {
                            iMat.Diffuse = bc;
                            hasExplicitBaseColor = true;
                        }
                        else if (shaderMeta.ContainsDeclaredProperty("_Color") && TryGetEffectiveColor(effectiveColors, "_Color", out var c))
                        {
                            iMat.Diffuse = c;
                            hasExplicitBaseColor = true;
                        }
                    }
                }

                if (!hasExplicitBaseColor)
                {
                    if (TryGetEffectiveColor(effectiveColors, "_BaseColor", out var baseCol))
                    {
                        iMat.Diffuse = baseCol;
                        hasExplicitBaseColor = true;
                    }
                    else if (TryGetEffectiveColor(effectiveColors, "_Color", out var col))
                    {
                        iMat.Diffuse = col;
                        hasExplicitBaseColor = true;
                    }
                    else if (TryGetFirstEffectiveColor(effectiveColors, out var customBaseCol,
                        "_AlbedoColor", "_UnlitColor", "_DiffuseColor", "_Diffuse_Color",
                        "_MainDiffuse", "_MainCol", "_Base_Custom_Color", "_MainTextureColor",
                        "_ColorMainTexture", "_AlbedoTint"))
                    {
                        iMat.Diffuse = customBaseCol;
                        hasExplicitBaseColor = true;
                    }
                }

                foreach (var flt in effectiveFloats)
                {
                    if (flt.Key.Equals("_Shininess", StringComparison.OrdinalIgnoreCase))
                    {
                        iMat.Shininess = flt.Value;
                    }
                    else if (flt.Key.Equals("_Transparency", StringComparison.OrdinalIgnoreCase))
                    {
                        iMat.Transparency = flt.Value;
                    }
                    else if (flt.Key.Equals("_Metallic", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitMetallicPrimary = flt.Value;
                    }
                    else if (flt.Key.Equals("_Metalness", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Metallicness", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Base_Metalic", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitMetallicAlias ??= flt.Value;
                    }
                    else if (flt.Key.Equals("_Glossiness", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Smoothness", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_GlossMapScale", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitSmoothnessPrimary = flt.Value;
                    }
                    else if (flt.Key.Equals("_Smooth", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitSmoothnessAlias ??= flt.Value;
                    }
                    else if (flt.Key.Equals("_Roughness", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitRoughnessPrimary = flt.Value;
                    }
                    else if (flt.Key.Equals("_GlossRoughness", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Base_Roughness", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitRoughnessAlias ??= flt.Value;
                    }
                    else if (flt.Key.Equals("_Cutoff", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AlphaCutoff", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitCutoffPrimary = flt.Value;
                    }
                    else if (flt.Key.Equals("_ClipThreshold", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AlphaClipThreshold", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Clipping_Level", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_MaskClipValue", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AlphaCutoffThreshold", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitCutoffAlias ??= flt.Value;
                    }
                    else if (flt.Key.Equals("_Mode", StringComparison.OrdinalIgnoreCase))
                    {
                        standardMode = flt.Value;
                    }
                    else if (flt.Key.Equals("_Surface", StringComparison.OrdinalIgnoreCase))
                    {
                        urpSurface = flt.Value;
                    }
                    else if (flt.Key.Equals("_SurfaceType", StringComparison.OrdinalIgnoreCase))
                    {
                        hdrpSurfaceType = flt.Value;
                    }
                    else if (flt.Key.Equals("_Blend", StringComparison.OrdinalIgnoreCase))
                    {
                        urpBlend = flt.Value;
                    }
                    else if (flt.Key.Equals("_SrcBlend", StringComparison.OrdinalIgnoreCase))
                    {
                        srcBlend = flt.Value;
                    }
                    else if (flt.Key.Equals("_DstBlend", StringComparison.OrdinalIgnoreCase))
                    {
                        dstBlend = flt.Value;
                    }
                    else if (flt.Key.Equals("_ZWrite", StringComparison.OrdinalIgnoreCase))
                    {
                        zWrite = flt.Value;
                    }
                    else if (flt.Key.Equals("_AlphaClip", StringComparison.OrdinalIgnoreCase))
                    {
                        alphaClipFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_UseAlphaClip", StringComparison.OrdinalIgnoreCase))
                    {
                        useAlphaClipFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_AlphaClipping", StringComparison.OrdinalIgnoreCase))
                    {
                        alphaClippingFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AlphaTest", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_UseClip", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Cutout_toggle", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AClip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (flt.Value >= 0.5f)
                        {
                            alphaClipEnabled = true;
                        }
                    }
                    else if (flt.Key.Equals("_Cull", StringComparison.OrdinalIgnoreCase))
                    {
                        cullFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_CullMode", StringComparison.OrdinalIgnoreCase))
                    {
                        cullModeFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_CULL_MODE", StringComparison.OrdinalIgnoreCase))
                    {
                        cullUnderscoreModeFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_CULLINGMODE", StringComparison.OrdinalIgnoreCase))
                    {
                        cullingModeFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_CullModeForward", StringComparison.OrdinalIgnoreCase))
                    {
                        cullModeForwardFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_RenderFace", StringComparison.OrdinalIgnoreCase))
                    {
                        renderFaceFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_DoubleSidedEnable", StringComparison.OrdinalIgnoreCase))
                    {
                        doubleSidedEnableFloat = flt.Value;
                    }
                    else if (flt.Key.Equals("_BumpScale", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_NormalScale", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitNormalScalePrimary = flt.Value;
                    }
                    else if (flt.Key.Equals("_NormalStrength", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_NormalIntensity", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_NormalMapIntensity", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_NormalMapScale", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Normal_Power", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Base_NormalStrength", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitNormalScaleAlias ??= flt.Value;
                    }
                    else if (flt.Key.Equals("_OcclusionStrength", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AOStrength", StringComparison.OrdinalIgnoreCase))
                    {
                        iMat.OcclusionStrength = flt.Value;
                    }
                    else if (flt.Key.Equals("_IOR", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_IndexOfRefraction", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_RefractionIndex", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitIor = flt.Value;
                    }
                    else if (flt.Key.Equals("_Opacity", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Alpha", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_AlphaScale", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Fade", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitOpacity = flt.Value;
                    }
                    else if (flt.Key.Equals("_UseEmission", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_EnableEmission", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_EmissionEnabled", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_Emission_toggle", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitEmissionToggle = flt.Value;
                    }
                    else if (flt.Key.Equals("_EmissionIntensity", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_EmissionStrength", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_EmisIntensity", StringComparison.OrdinalIgnoreCase)
                        || flt.Key.Equals("_EmissionPower", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitEmissionIntensity = flt.Value;
                    }
                }

                if (explicitMetallicPrimary.HasValue || explicitMetallicAlias.HasValue)
                {
                    iMat.Metallic = explicitMetallicPrimary ?? explicitMetallicAlias;
                }
                if (explicitSmoothnessPrimary.HasValue || explicitSmoothnessAlias.HasValue)
                {
                    iMat.Smoothness = explicitSmoothnessPrimary ?? explicitSmoothnessAlias;
                }
                if (explicitRoughnessPrimary.HasValue || explicitRoughnessAlias.HasValue)
                {
                    iMat.Roughness = explicitRoughnessPrimary ?? explicitRoughnessAlias;
                }
                if (explicitCutoffPrimary.HasValue || explicitCutoffAlias.HasValue)
                {
                    iMat.AlphaCutoff = explicitCutoffPrimary ?? explicitCutoffAlias;
                }
                if (explicitNormalScalePrimary.HasValue || explicitNormalScaleAlias.HasValue)
                {
                    iMat.BumpScale = explicitNormalScalePrimary ?? explicitNormalScaleAlias;
                }

                // Resolve AlphaClip toggles safely: some FX shaders serialize _AlphaClip=0.50 as a threshold
                // alongside _UseAlphaClip=0.00 as the enable toggle.
                if (useAlphaClipFloat.HasValue)
                {
                    if (useAlphaClipFloat.Value >= 0.5f)
                    {
                        alphaClipEnabled = true;
                        if (!iMat.AlphaCutoff.HasValue && alphaClipFloat.HasValue && alphaClipFloat.Value > 0f && alphaClipFloat.Value < 1f)
                        {
                            iMat.AlphaCutoff = alphaClipFloat.Value;
                        }
                    }
                }
                else if (alphaClipFloat.HasValue && alphaClipFloat.Value >= 0.5f)
                {
                    alphaClipEnabled = true;
                }

                if (alphaClippingFloat.HasValue && alphaClippingFloat.Value >= 0.5f && !alphaClipFloat.HasValue)
                {
                    alphaClipEnabled = true;
                }

                // Resolve DoubleSided from standard & custom cull / double-sided properties.
                bool resolvedDoubleSidedFromFloats = ResolveDoubleSidedFromFloats(
                    shaderMeta,
                    cullFloat,
                    cullModeFloat,
                    cullUnderscoreModeFloat,
                    cullingModeFloat,
                    cullModeForwardFloat,
                    renderFaceFloat,
                    doubleSidedEnableFloat);
                if (resolvedDoubleSidedFromFloats || effectiveKeywords.Contains("_DOUBLESIDED_ON"))
                {
                    iMat.DoubleSided = true;
                }

                //textures (inherit from m_Parent Material Variant chain when child slots are empty/unset)
                iMat.Textures = new List<ImportedMaterialTexture>();
                var activeResolver = textureResolver ?? AmbientTextureResolver.Value;
                var effectiveTexEnvs = CollectEffectiveMaterialTexEnvs(mat);
                ImportedMaterialTexture? fallbackDiffuseCandidate = null;
                bool fallbackDiffuseIsDeclared = false;
                ImportedMaterialTexture? toonShadeFallbackCandidate = null;
                var diffusePriorities = new Dictionary<ImportedMaterialTexture, int>();
                var seenNonDiffuseTextures = new HashSet<Texture2D>();
                var seenNonDiffuseTextureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var recordedTextureProperties = new Dictionary<string, string>(StringComparer.Ordinal);
                var texturePropertyBySlot = new Dictionary<ImportedMaterialTexture, string>();
                var unmappedNonInternalTexSlots = new List<string>();
                bool hasNormalMapSlot = false;
                bool hasMultipleNormalMapSlots = false;
                bool hasFoliageLeafSlot = false;
                bool usedFallbackDiffusePromotion = false;
                int normalMapSlotCount = 0;

                foreach (var (ownerMat, texEnv) in effectiveTexEnvs)
                {
                    if (texEnv.Value == null)
                    {
                        continue;
                    }
                    if (shaderMeta != null && shaderMeta.IsNon2DTexture(texEnv.Key))
                    {
                        continue;
                    }
                    var textureRef = texEnv.Value.m_Texture;
                    Texture2D? m_Texture2D = null;
                    if (activeResolver != null)
                    {
                        m_Texture2D = activeResolver(ownerMat, texEnv.Key, textureRef);
                        if (m_Texture2D == null && !ReferenceEquals(ownerMat, mat))
                        {
                            m_Texture2D = activeResolver(mat, texEnv.Key, textureRef);
                        }
                    }
                    if (m_Texture2D == null && textureRef != null && !textureRef.IsNull) //TODO other Texture
                    {
                        if (!TryFindTextureInMaterialScope(ownerMat, textureRef, out m_Texture2D)
                            && !ReferenceEquals(ownerMat, mat))
                        {
                            TryFindTextureInMaterialScope(mat, textureRef, out m_Texture2D);
                        }
                    }

                    if (m_Texture2D == null)
                    {
                        if (textureRef != null && !textureRef.IsNull)
                        {
                            // Do not warn for valid non-2D Texture assets (Cubemap, RenderTexture, Texture3D, etc.)
                            bool isNon2DAsset = textureRef.TryGetAssetsFile(out var rf) && rf != null
                                && textureRef.TryGet(out var anyTexObj) && anyTexObj != null && anyTexObj is not Texture2D;
                            if (!isNon2DAsset)
                            {
                                Logger.Warning($"Unable to resolve texture reference for material {mat.m_Name}, property {texEnv.Key}, PathID {textureRef.m_PathID}.");
                            }
                        }
                        continue;
                    }

                    var texture = new ImportedMaterialTexture();
                    iMat.Textures.Add(texture);

                    bool isNonModifiableInternal = (shaderMeta != null && shaderMeta.IsNonModifiableTexture(texEnv.Key))
                        || ShaderPropertyMetadata.IsGeneratedInternalPropertyName(texEnv.Key);
                    bool isDeclaredMainTex = shaderMeta != null
                        && !string.IsNullOrWhiteSpace(shaderMeta.DeclaredMainTextureProperty)
                        && string.Equals(texEnv.Key, shaderMeta.DeclaredMainTextureProperty, StringComparison.OrdinalIgnoreCase);

                    int dest = isNonModifiableInternal ? -1 : GetTextureDestination(texEnv.Key);
                    if (isDeclaredMainTex && !isNonModifiableInternal)
                    {
                        dest = 0;
                    }
                    else if (dest < 0 && !isNonModifiableInternal && shaderMeta != null)
                    {
                        dest = shaderMeta.GetTextureRole(texEnv.Key) switch
                        {
                            ShaderTextureSemanticRole.Albedo when !IsLikelyNonDiffuseTextureAssetName(m_Texture2D.m_Name) => 0,
                            ShaderTextureSemanticRole.Normal => 1,
                            ShaderTextureSemanticRole.Specular => 2,
                            ShaderTextureSemanticRole.Metallic => 3,
                            ShaderTextureSemanticRole.Emission => 4,
                            ShaderTextureSemanticRole.Occlusion => 5,
                            ShaderTextureSemanticRole.Mask => 7,
                            ShaderTextureSemanticRole.Roughness => 8,
                            ShaderTextureSemanticRole.Alpha => 9,
                            _ => -1
                        };
                    }

                    // Generic non-auxiliary custom slots (e.g. _tx) or packed compound color+spec/mask slots
                    // (e.g. _Tex_ColorA_HairSpecMap) carrying an explicitly named Albedo/BaseColor/Diffuse
                    // texture asset (e.g. T_Character_Hair_Diffuse, T_Character_Mask_Albedo) map directly to Diffuse (Dest = 0).
                    if (!isNonModifiableInternal
                        && ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix(m_Texture2D.m_Name)
                        && ((dest < 0 && !IsLikelyAuxiliaryTextureProperty(texEnv.Key))
                            || ((dest == 2 || dest == 7) && !IsStrictStandardNonDiffuseSlot(texEnv.Key))))
                    {
                        dest = 0;
                    }

                    // Generic slots like _Texture / _Tex (or misnamed emission slots) may carry a normal map in custom/ShaderGraph shaders;
                    // never bind a texture whose asset name indicates a normal/bump map to Diffuse (Dest = 0) or Emission (Dest = 4).
                    if (dest == 0 && !isDeclaredMainTex && GetDiffuseSlotPriority(texEnv.Key) >= 31 && IsLikelyNormalMapTextureAssetName(m_Texture2D.m_Name))
                    {
                        dest = 1;
                    }
                    else if (dest == 4 && IsLikelyNormalMapTextureAssetName(m_Texture2D.m_Name))
                    {
                        dest = 1;
                    }

                    texture.Dest = dest;
                    texture.Name = AllocateOrGetConvertedTextureName(m_Texture2D);
                    texture.Offset = texEnv.Value.m_Offset;
                    texture.Scale = texEnv.Value.m_Scale;
                    recordedTextureProperties[texEnv.Key] = texture.Name;
                    texturePropertyBySlot[texture] = texEnv.Key;

                    if (IsFoliageLeafTextureSlot(texEnv.Key))
                    {
                        hasFoliageLeafSlot = true;
                    }

                    if (texture.Dest == 0)
                    {
                        int basePriority = isDeclaredMainTex ? 0 : GetDiffuseSlotPriority(texEnv.Key);
                        // Deprioritize stale undeclared diffuse properties when shader metadata is available.
                        if (shaderMeta != null && shaderMeta.HasDeclaredProperties && !shaderMeta.ContainsDeclaredProperty(texEnv.Key))
                        {
                            basePriority += 100;
                        }
                        diffusePriorities[texture] = basePriority;
                    }
                    else
                    {
                        seenNonDiffuseTextures.Add(m_Texture2D);
                        seenNonDiffuseTextureNames.Add(texture.Name);
                        if (texture.Dest == 1)
                        {
                            hasNormalMapSlot = true;
                            normalMapSlotCount++;
                            if (normalMapSlotCount >= 2)
                            {
                                hasMultipleNormalMapSlots = true;
                            }
                        }
                        else if (texture.Dest < 0 && !isNonModifiableInternal)
                        {
                            if (!IsLikelyAuxiliaryTextureProperty(texEnv.Key)
                                && !IsLikelyNonDiffuseTextureAssetName(m_Texture2D.m_Name))
                            {
                                bool isDeclared = shaderMeta == null || !shaderMeta.HasDeclaredProperties || shaderMeta.ContainsDeclaredProperty(texEnv.Key);
                                if (fallbackDiffuseCandidate == null || (isDeclared && !fallbackDiffuseIsDeclared))
                                {
                                    fallbackDiffuseCandidate = texture;
                                    fallbackDiffuseIsDeclared = isDeclared;
                                }
                            }
                            else if (IsToonShadeFallbackTextureSlot(texEnv.Key)
                                && !IsLikelyNonDiffuseTextureAssetName(m_Texture2D.m_Name))
                            {
                                toonShadeFallbackCandidate ??= texture;
                            }
                        }

                        if (!isNonModifiableInternal && texture.Dest < 0)
                        {
                            if (!unmappedNonInternalTexSlots.Contains(texEnv.Key, StringComparer.OrdinalIgnoreCase))
                            {
                                unmappedNonInternalTexSlots.Add(texEnv.Key);
                            }
                        }
                    }

                    ConvertTexture2D(m_Texture2D, texture.Name, mat.m_Name, texEnv.Key, forceNormalMapUnpack: texture.Dest == 1);
                }

                // When multiple slots map to diffuse (Dest = 0), e.g. _BaseEyeIrisMap + _BaseEyeWhiteMap or _MainTexture + _Texture,
                // ensure the highest-priority diffuse slot comes first so exporters select it as primary baseColorTexture.
                if (diffusePriorities.Count > 1)
                {
                    ImportedMaterialTexture? bestDiffuse = null;
                    int bestPriority = int.MaxValue;
                    for (int i = 0; i < iMat.Textures.Count; i++)
                    {
                        var t = iMat.Textures[i];
                        if (t.Dest == 0 && diffusePriorities.TryGetValue(t, out int prio) && prio < bestPriority)
                        {
                            bestPriority = prio;
                            bestDiffuse = t;
                        }
                    }

                    if (bestDiffuse != null && iMat.Textures[0] != bestDiffuse)
                    {
                        iMat.Textures.Remove(bestDiffuse);
                        iMat.Textures.Insert(0, bestDiffuse);
                    }
                }

                bool hasEmissiveTexture = iMat.Textures.Any(static t => t.Dest == 4);
                bool isHdrpMaterial = IsHdrpLikeMaterial(
                    shaderName,
                    effectiveFloats,
                    effectiveColors,
                    effectiveTags,
                    effectiveKeywords);
                bool isTextMeshProShader = !string.IsNullOrWhiteSpace(shaderName)
                    && shaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase);
                bool emissionEnabled = ShouldApplyMaterialEmission(
                    shaderName,
                    effectiveKeywords,
                    effectiveFloats,
                    effectiveTags,
                    hasEmissiveTexture,
                    explicitEmissionToggle);
                bool allowGlowColor = !isTextMeshProShader || effectiveKeywords.Contains("GLOW_ON");
                Color? effectiveGlowColor = allowGlowColor ? rawGlowColor : null;
                Color? rawEmissiveColor = isHdrpMaterial
                    ? (rawHdrpEmissiveColor ?? rawHdrpEmissiveColorLdr ?? rawEmissionColor ?? rawCustomEmissiveColor ?? effectiveGlowColor)
                    : (rawEmissionColor ?? rawHdrpEmissiveColor ?? rawCustomEmissiveColor ?? effectiveGlowColor ?? rawHdrpEmissiveColorLdr);

                // In HDRP (even when shaderName is unresolved / "Unnamed_Shader_..." in Lazy Mode),
                // Unity serializes legacy _EmissionColor = (1,1,1,1) alongside the real HDRP _EmissiveColor = (0,0,0,1).
                // When _EmissiveColor is explicitly black (or _UseEmissiveIntensity >= 0.5 and _EmissiveIntensity <= 0),
                // never fall back to legacy _EmissionColor = (1,1,1,1).
                if (emissionEnabled && isHdrpMaterial && rawHdrpEmissiveColor.HasValue)
                {
                    var hdrpEm = rawHdrpEmissiveColor.Value;
                    bool hdrpIntensityZero = effectiveFloats.TryGetValue("_UseEmissiveIntensity", out var useEmInt)
                        && useEmInt >= 0.5f
                        && effectiveFloats.TryGetValue("_EmissiveIntensity", out var emInt)
                        && emInt <= 1e-4f;
                    bool hdrpEmNonZero = !hdrpIntensityZero
                        && (hdrpEm.R > 1e-4f || hdrpEm.G > 1e-4f || hdrpEm.B > 1e-4f);
                    if (!hdrpEmNonZero && !hasEmissiveTexture)
                    {
                        emissionEnabled = false;
                        rawEmissiveColor = null;
                    }
                    else
                    {
                        rawEmissiveColor = hdrpEm;
                    }
                }

                if (emissionEnabled && rawEmissiveColor.HasValue)
                {
                    var emCol = rawEmissiveColor.Value;
                    if (explicitEmissionIntensity.HasValue && float.IsFinite(explicitEmissionIntensity.Value) && explicitEmissionIntensity.Value > 0f)
                    {
                        float scale = Math.Clamp(explicitEmissionIntensity.Value, 0f, 10f);
                        emCol = new Color(emCol.R * scale, emCol.G * scale, emCol.B * scale, emCol.A);
                    }
                    else if (isHdrpMaterial
                        && !rawHdrpEmissiveColor.HasValue
                        && rawHdrpEmissiveColorLdr.HasValue
                        && effectiveFloats.TryGetValue("_EmissiveIntensity", out var ldrInt)
                        && float.IsFinite(ldrInt)
                        && ldrInt > 0f)
                    {
                        float scale = Math.Clamp(ldrInt, 0f, 10f);
                        emCol = new Color(emCol.R * scale, emCol.G * scale, emCol.B * scale, emCol.A);
                    }
                    iMat.Emissive = emCol;
                }

                bool hasExplicitDiffuseTexture = iMat.Textures.Any(static t => t.Dest == 0);
                bool hasWaterSpecificProperties = HasWaterSpecificMaterialProperties(effectiveColors, effectiveFloats, effectiveTexEnvs);
                bool hasRefractionSpecificProperties = HasRefractionSpecificMaterialProperties(effectiveFloats, effectiveColors);

                bool isInvisibleShader = shaderInspection.WritesNoColor || IsInvisibleShaderName(shaderName);
                bool isSkyShader = !isInvisibleShader && IsSkyShaderName(shaderName);
                bool isWaterShader = !isInvisibleShader && !isSkyShader && (
                    IsWaterShaderName(shaderName)
                    || (!hasExplicitDiffuseTexture && (hasWaterSpecificProperties || (hasMultipleNormalMapSlots && !iMat.Textures.Any(static t => t.Dest == 3 || t.Dest == 2)))));
                bool isRefractiveShader = !isInvisibleShader && !isSkyShader && !isWaterShader && (
                    IsRefractiveOrGlassShaderName(shaderName)
                    || (!hasExplicitDiffuseTexture && hasRefractionSpecificProperties && hasNormalMapSlot));
                bool isToonShader = !isInvisibleShader && !isSkyShader && !isWaterShader && !isRefractiveShader
                    && IsToonOrStylizedShader(shaderName, effectiveColors, effectiveTexEnvs);

                // Custom/ShaderGraph shaders often name their primary color map generically (e.g. _Texture, _tx).
                // If no standard diffuse slot was matched, promote the first non-auxiliary texture to diffuse (Dest = 0),
                // EXCEPT on water/refractive/invisible shaders OR Shader Graph shaders whose declared main texture slot
                // was intentionally left unassigned.
                bool shaderGraphHasUnassignedDeclaredMainTex = shaderMeta != null
                    && shaderMeta.IsShaderGraph
                    && !string.IsNullOrWhiteSpace(shaderMeta.DeclaredMainTextureProperty);
                if (!hasExplicitDiffuseTexture && !isWaterShader && !isRefractiveShader && !isInvisibleShader && !shaderGraphHasUnassignedDeclaredMainTex)
                {
                    if (fallbackDiffuseCandidate != null)
                    {
                        fallbackDiffuseCandidate.Dest = 0;
                        hasExplicitDiffuseTexture = true;
                        usedFallbackDiffusePromotion = true;
                        if (texturePropertyBySlot.TryGetValue(fallbackDiffuseCandidate, out var promotedSlot))
                        {
                            unmappedNonInternalTexSlots.RemoveAll(s => string.Equals(s, promotedSlot, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    else if (isToonShader && toonShadeFallbackCandidate != null)
                    {
                        toonShadeFallbackCandidate.Dest = 0;
                        hasExplicitDiffuseTexture = true;
                        usedFallbackDiffusePromotion = true;
                        if (texturePropertyBySlot.TryGetValue(toonShadeFallbackCandidate, out var promotedShadeSlot))
                        {
                            unmappedNonInternalTexSlots.RemoveAll(s => string.Equals(s, promotedShadeSlot, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    else if (activeResolver != null)
                    {
                        // Final fallback: consult injected resolver for SQLite MaterialCache / MeshMaterialResolvedCache main texture
                        // when cross-bundle m_Externals filenames did not resolve via PPtr, strictly rejecting normal/mask/auxiliary maps.
                        var fallbackMainTex = activeResolver(mat, string.Empty, null);
                        if (fallbackMainTex != null
                            && !seenNonDiffuseTextures.Contains(fallbackMainTex)
                            && !IsLikelyNonDiffuseTextureAssetName(fallbackMainTex.m_Name))
                        {
                            var allocatedName = AllocateOrGetConvertedTextureName(fallbackMainTex);
                            if (!seenNonDiffuseTextureNames.Contains(allocatedName))
                            {
                                var fallbackTexEntry = new ImportedMaterialTexture
                                {
                                    Name = allocatedName,
                                    Dest = 0,
                                    Offset = Vector2.Zero,
                                    Scale = new Vector2(1f, 1f)
                                };
                                iMat.Textures.Insert(0, fallbackTexEntry);
                                recordedTextureProperties.TryAdd("_MainTex", allocatedName);
                                texturePropertyBySlot[fallbackTexEntry] = "_MainTex";
                                ConvertTexture2D(fallbackMainTex, fallbackTexEntry.Name, mat.m_Name, "_MainTex", forceNormalMapUnpack: false);
                                hasExplicitDiffuseTexture = true;
                                usedFallbackDiffusePromotion = true;
                            }
                        }
                    }
                }

                // On-demand GPU UV-space albedo baking for composite custom / Shader Graph materials
                // (e.g. channel-palette tinting, multi-layer makeup/decal overlays, procedural Shader Graph composites).
                // Only invoked when an export session pushes a baker (glTF/FBX/OBJ); Unity Project export stays lossless.
                var activeCompositeBaker = AmbientCompositeAlbedoBaker.Value;
                if (activeCompositeBaker != null
                    && resolvedShader != null
                    && shaderMeta != null
                    && !isWaterShader
                    && !isRefractiveShader
                    && !isInvisibleShader)
                {
                    var compositeInfo = shaderMeta.ClassifyComposite(mat);
                    if (compositeInfo.IsComposite && compositeInfo.CanBakeAlbedoOnGpu)
                    {
                        try
                        {
                            var bakedTexture = activeCompositeBaker(mat, resolvedShader, compositeInfo, imageFormat);
                            if (bakedTexture != null && bakedTexture.HasData && !string.IsNullOrWhiteSpace(bakedTexture.Name))
                            {
                                string uniqueBakedName = bakedTexture.Name;
                                if (!IsTextureNameAllocated(uniqueBakedName))
                                {
                                    _allocatedTextureNames.Add(uniqueBakedName);
                                    if (_tempBlobStore != null && bakedTexture.Data is { Length: >= DiskSpillTextureByteThreshold } bakedBytes)
                                    {
                                        var (blobOffset, blobLen) = _tempBlobStore.Append(bakedBytes);
                                        TextureList.Add(new ImportedTexture(_tempBlobStore, blobOffset, blobLen, uniqueBakedName));
                                    }
                                    else
                                    {
                                        TextureList.Add(bakedTexture);
                                    }
                                }

                                // Demote any uncomposited raw diffuse textures so exporters bind the baked composite albedo as primary.
                                for (int i = 0; i < iMat.Textures.Count; i++)
                                {
                                    if (iMat.Textures[i].Dest == 0)
                                    {
                                        iMat.Textures[i].Dest = -1;
                                    }
                                }

                                var bakedSlot = new ImportedMaterialTexture
                                {
                                    Name = uniqueBakedName,
                                    Dest = 0,
                                    Offset = Vector2.Zero,
                                    Scale = new Vector2(1f, 1f)
                                };
                                iMat.Textures.Insert(0, bakedSlot);
                                recordedTextureProperties["_BakedCompositeAlbedo"] = uniqueBakedName;
                                // Composite colors are already evaluated into the baked texture; neutralize Diffuse RGB to prevent double-tinting.
                                iMat.Diffuse = new Color(1f, 1f, 1f, iMat.Diffuse.A);
                                hasExplicitDiffuseTexture = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Debug($"Composite albedo bake skipped for material '{mat.m_Name}' ({shaderName}): {ex.Message}");
                        }
                    }
                }

                // Resolve effective render queue, RenderType, blend state, and alpha/surface mode.
                effectiveTags.TryGetValue("RenderType", out var renderTypeTag);
                effectiveTags.TryGetValue("Queue", out var queueTag);
                int? effectiveQueue = customRenderQueue > 0 ? customRenderQueue : TryParseUnityRenderQueueTag(queueTag);

                bool isAdditiveBlend =
                    (urpBlend.HasValue && MathF.Abs(urpBlend.Value - 2f) < 0.25f && (urpSurface ?? 0f) >= 0.5f)
                    || (dstBlend.HasValue && MathF.Abs(dstBlend.Value - 1f) < 0.25f
                        && (!srcBlend.HasValue || MathF.Abs(srcBlend.Value - 1f) < 0.25f || MathF.Abs(srcBlend.Value - 5f) < 0.25f))
                    || shaderInspection.ForwardPassIsAdditive
                    || ContainsShaderToken(shaderName, "additive");

                bool isAlphaBlendFromFloats =
                    dstBlend.HasValue
                    && dstBlend.Value >= 0.5f
                    && !(srcBlend.HasValue && MathF.Abs(srcBlend.Value - 1f) < 0.25f && dstBlend.Value < 0.5f);

                bool isEffectShader = !isInvisibleShader && !isWaterShader && !isRefractiveShader && !isSkyShader
                    && IsEffectShaderName(shaderName);
                bool isUnlitShader = !isInvisibleShader && !isWaterShader && !isRefractiveShader
                    && (IsUnlitShaderName(shaderName)
                        || isSkyShader
                        || isAdditiveBlend
                        || (isEffectShader && !IsExplicitlyLitShaderName(shaderName)));

                bool isBuiltInStandardShader =
                    ShaderConversionClassifier.IsStandardBuiltInPbrShader(shaderName)
                    || ShaderConversionClassifier.IsStandardSpecularShader(shaderName);
                bool isNonStandardModeShader =
                    ShaderConversionClassifier.IsUrpShader(shaderName)
                    || ShaderConversionClassifier.IsHdrpShader(shaderName)
                    || IsRealToonShaderName(shaderName)
                    || ShaderConversionClassifier.IsBuiltInUnlitShader(shaderName)
                    || ShaderConversionClassifier.IsShaderGraphShader(shaderName)
                    || isUnlitShader;

                bool isExplicitCutout =
                    alphaClipEnabled
                    || effectiveKeywords.Contains("_ALPHATEST_ON")
                    || effectiveKeywords.Contains("_ALPHA_CLIP")
                    || effectiveKeywords.Contains("_MK_ALPHA_CLIPPING")
                    || effectiveKeywords.Contains("_CUTOUT_TOGGLE_ON")
                    || effectiveKeywords.Contains("_IS_CLIPPING_MODE")
                    || effectiveKeywords.Contains("_IS_CLIPPING_TRANSMODE")
                    || effectiveKeywords.Contains("UNITY_UI_ALPHACLIP")
                    || IsTransparentCutoutRenderType(renderTypeTag)
                    || ContainsShaderToken(shaderName, "cutout")
                    || ContainsShaderToken(shaderName, "alphatest")
                    || (hasFoliageLeafSlot && !(alphaClippingFloat.HasValue && alphaClippingFloat.Value < 0.5f));

                // When a URP or Shader Graph material serializes both URP _Surface=0 and a stale HDRP _SurfaceType=1,
                // honor URP _Surface rather than misclassifying opaque/cutout vegetation as transparent.
                bool effectiveHdrpTransparent =
                    hdrpSurfaceType.HasValue
                    && hdrpSurfaceType.Value >= 0.5f
                    && !(urpSurface.HasValue && urpSurface.Value < 0.5f && !ShaderConversionClassifier.IsHdrpShader(shaderName));

                bool hasModernTransparentOrCutoutIndicator =
                    isExplicitCutout
                    || (urpSurface.HasValue && urpSurface.Value >= 0.5f)
                    || effectiveHdrpTransparent
                    || effectiveKeywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                    || effectiveKeywords.Contains("_ALPHABLEND_ON")
                    || effectiveKeywords.Contains("_ALPHAPREMULTIPLY_ON")
                    || isAdditiveBlend
                    || isAlphaBlendFromFloats
                    || shaderInspection.ForwardPassIsAlphaBlend
                    || IsTransparentRenderType(renderTypeTag)
                    || (effectiveQueue.HasValue && effectiveQueue.Value >= 2450)
                    || IsTransparentShaderName(shaderName);

                bool honorStandardMode = standardMode.HasValue
                    && (isBuiltInStandardShader
                        || (!isNonStandardModeShader
                            && !(standardMode.Value < 0.5f && hasModernTransparentOrCutoutIndicator)));

                if (honorStandardMode)
                {
                    iMat.SurfaceMode = standardMode!.Value;
                }

                bool explicitlyOpaqueOverride =
                    (honorStandardMode && standardMode!.Value < 0.5f && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450))
                    || (urpSurface.HasValue && urpSurface.Value < 0.5f && !isExplicitCutout && !IsTransparentRenderType(renderTypeTag) && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450))
                    || (hdrpSurfaceType.HasValue && hdrpSurfaceType.Value < 0.5f && !isExplicitCutout && !IsTransparentRenderType(renderTypeTag) && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450));

                if (!iMat.SurfaceMode.HasValue)
                {
                    bool isTransparentSurface =
                        (urpSurface.HasValue && urpSurface.Value >= 0.5f)
                        || effectiveHdrpTransparent
                        || effectiveKeywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                        || effectiveKeywords.Contains("_ALPHABLEND_ON")
                        || effectiveKeywords.Contains("_ALPHAPREMULTIPLY_ON")
                        || isAdditiveBlend
                        || (!explicitlyOpaqueOverride && isAlphaBlendFromFloats)
                        || shaderInspection.ForwardPassIsAlphaBlend
                        || IsTransparentRenderType(renderTypeTag)
                        || (!explicitlyOpaqueOverride && !isExplicitCutout && IsTransparentShaderName(shaderName));

                    if (isExplicitCutout && (IsTransparentCutoutRenderType(renderTypeTag) || !isTransparentSurface))
                    {
                        iMat.SurfaceMode = 1f;
                    }
                    else if (isTransparentSurface)
                    {
                        iMat.SurfaceMode = 3f;
                    }
                    else if (effectiveQueue.HasValue && effectiveQueue.Value >= 2450 && effectiveQueue.Value < 2900)
                    {
                        iMat.SurfaceMode = 1f;
                    }
                    else if ((effectiveQueue.HasValue && effectiveQueue.Value >= 2900)
                        || (!explicitlyOpaqueOverride && isEffectShader)
                        || ((zWrite.HasValue && zWrite.Value <= 0.5f || shaderInspection.ForwardPassZWriteOff) && (isEffectShader || isAdditiveBlend)))
                    {
                        iMat.SurfaceMode = 3f;
                    }
                    else if (explicitlyOpaqueOverride
                        || (string.Equals(renderTypeTag, "Opaque", StringComparison.OrdinalIgnoreCase)
                            && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450)))
                    {
                        iMat.SurfaceMode = 0f;
                    }
                }

                if (hasFoliageLeafSlot)
                {
                    iMat.DoubleSided = true;
                }

                // Apply shader-faithful PBR / extension translation per detected shader class.
                string classification;
                if (isInvisibleShader)
                {
                    classification = "Invisible";
                }
                else if (isWaterShader || isRefractiveShader)
                {
                    classification = isWaterShader ? "Water" : "Refractive";
                    iMat.IsUnlit = false;

                    // Resolve authentic water/glass tint from shader color properties.
                    bool hasShallow = TryGetEffectiveColor(effectiveColors, "_ShallowColor", out var shallowColor)
                        || TryGetEffectiveColor(effectiveColors, "_WaterShallowColor", out shallowColor);
                    bool hasDeep = TryGetEffectiveColor(effectiveColors, "_DeepColor", out var deepColor)
                        || TryGetEffectiveColor(effectiveColors, "_WaterDeepColor", out deepColor);

                    if (hasShallow && hasDeep)
                    {
                        iMat.Diffuse = new Color(
                            deepColor.R * 0.55f + shallowColor.R * 0.45f,
                            deepColor.G * 0.55f + shallowColor.G * 0.45f,
                            deepColor.B * 0.55f + shallowColor.B * 0.45f,
                            Math.Clamp(deepColor.A * 0.55f + shallowColor.A * 0.45f, 0f, 1f));
                    }
                    else if (TryGetFirstEffectiveColor(effectiveColors, out var waterColor,
                        "_WaterColor", "_BaseWaterColor", "_SurfaceColor", "_RefractionColor",
                        "_AbsorptionColor", "_ShallowColor", "_DeepColor", "_TintColor", "_Tint", "_MainColor"))
                    {
                        if (!hasExplicitBaseColor)
                        {
                            iMat.Diffuse = waterColor;
                        }
                    }
                    else if (!hasExplicitBaseColor)
                    {
                        iMat.Diffuse = isWaterShader
                            ? new Color(0.14f, 0.42f, 0.52f, 1.0f)
                            : new Color(0.90f, 0.96f, 0.98f, 1.0f);
                    }

                    if (!iMat.Roughness.HasValue && !iMat.Smoothness.HasValue)
                    {
                        iMat.Roughness = isWaterShader ? 0.08f : 0.05f;
                    }
                    if (!iMat.Metallic.HasValue)
                    {
                        iMat.Metallic = 0f;
                    }

                    float ior = explicitIor.HasValue && float.IsFinite(explicitIor.Value)
                        ? Math.Clamp(explicitIor.Value, 1.0f, 3.0f)
                        : (isWaterShader ? 1.333f : 1.5f);
                    iMat.Ior = ior;

                    float baseTransmission = isWaterShader ? 0.78f : 0.85f;
                    if (explicitOpacity.HasValue && float.IsFinite(explicitOpacity.Value) && explicitOpacity.Value >= 0f && explicitOpacity.Value <= 1f)
                    {
                        baseTransmission = Math.Clamp(1f - explicitOpacity.Value * 0.65f, 0.25f, 0.92f);
                    }

                    bool isExplicitAlphaTranslucent = iMat.Diffuse.A < 0.95f && iMat.SurfaceMode.HasValue && iMat.SurfaceMode.Value >= 2f;
                    if (isExplicitAlphaTranslucent)
                    {
                        iMat.TransmissionFactor = Math.Min(baseTransmission, 0.55f);
                    }
                    else
                    {
                        iMat.TransmissionFactor = baseTransmission;
                        // Standard glTF 2.0 KHR_materials_transmission uses OPAQUE alphaMode when base alpha is 1.0.
                        if (!iMat.SurfaceMode.HasValue || iMat.SurfaceMode.Value >= 2f)
                        {
                            iMat.SurfaceMode = 0f;
                        }
                    }
                }
                else if (isSkyShader)
                {
                    classification = "Sky";
                    iMat.IsUnlit = true;
                    if (!hasExplicitBaseColor
                        && TryGetFirstEffectiveColor(effectiveColors, out var skyColor,
                            "_SkyTint", "_SkyColor", "_Tint", "_TintColor", "_TopColor", "_ZenithColor", "_HorizonColor"))
                    {
                        iMat.Diffuse = skyColor;
                    }
                    if (!iMat.SurfaceMode.HasValue)
                    {
                        iMat.SurfaceMode = 0f;
                    }
                }
                else if (isUnlitShader || isAdditiveBlend || isEffectShader)
                {
                    classification = isAdditiveBlend ? "Additive" : (isEffectShader ? "Effect" : "Unlit");
                    iMat.IsUnlit = isUnlitShader;

                    if (!hasExplicitBaseColor
                        && TryGetFirstEffectiveColor(effectiveColors, out var fxColor,
                            "_TintColor", "_Tint", "_MainColor", "_EffectColor", "_GlowColor", "_FogColor", "_CloudColor", "_EmissionColor"))
                    {
                        iMat.Diffuse = fxColor;
                    }

                    if (explicitOpacity.HasValue && float.IsFinite(explicitOpacity.Value) && explicitOpacity.Value >= 0f && explicitOpacity.Value < 1f)
                    {
                        iMat.Diffuse = new Color(iMat.Diffuse.R, iMat.Diffuse.G, iMat.Diffuse.B, Math.Clamp(iMat.Diffuse.A * explicitOpacity.Value, 0f, 1f));
                    }

                    if (isAdditiveBlend || (isEffectShader && !explicitlyOpaqueOverride))
                    {
                        if (!iMat.SurfaceMode.HasValue || iMat.SurfaceMode.Value < 0.5f)
                        {
                            iMat.SurfaceMode = 3f;
                        }

                        // Untextured additive/fog/effect planes with alpha=1 would render as opaque slabs in glTF viewers;
                        // apply a soft translucent alpha fallback so they remain visually inspectable without obscuring the scene.
                        if (!hasExplicitDiffuseTexture && iMat.Diffuse.A >= 0.95f && iMat.Transparency <= 1e-3f)
                        {
                            iMat.Diffuse = new Color(iMat.Diffuse.R, iMat.Diffuse.G, iMat.Diffuse.B, 0.35f);
                        }
                    }
                }
                else
                {
                    if (!hasExplicitBaseColor
                        && TryGetFirstEffectiveColor(effectiveColors, out var fallbackColor,
                            "_MainColor", "_TintColor", "_Tint", "_1st_ShadeColor", "_ShadeColor"))
                    {
                        iMat.Diffuse = fallbackColor;
                    }

                    if (explicitOpacity.HasValue && float.IsFinite(explicitOpacity.Value) && explicitOpacity.Value >= 0f && explicitOpacity.Value < 1f)
                    {
                        iMat.Diffuse = new Color(iMat.Diffuse.R, iMat.Diffuse.G, iMat.Diffuse.B, Math.Clamp(iMat.Diffuse.A * explicitOpacity.Value, 0f, 1f));
                    }

                    classification = iMat.SurfaceMode.HasValue && (int)MathF.Round(iMat.SurfaceMode.Value) == 1
                        ? "Cutout"
                        : ((iMat.SurfaceMode.HasValue && iMat.SurfaceMode.Value >= 2f) || iMat.Transparency > 1e-3f || iMat.Diffuse.A < 0.999f
                            ? "Transparent"
                            : (isToonShader ? "Toon" : "Standard"));
                }

                iMat.UnityShaderMetadata = BuildUnityShaderMetadata(
                    shaderName,
                    classification,
                    effectiveQueue,
                    renderTypeTag,
                    effectiveKeywords,
                    effectiveFloats,
                    effectiveColors,
                    recordedTextureProperties,
                    effectiveTags,
                    emissionEnabled);

                _materialShaderResolutions.Add(BuildShaderResolutionRecord(
                    materialName: iMat.Name,
                    shaderName: shaderName,
                    hasResolvedShaderAsset: resolvedShader != null,
                    classification: classification,
                    importedMaterial: iMat,
                    texturePropertyBySlot: texturePropertyBySlot,
                    unmappedTextureSlots: unmappedNonInternalTexSlots,
                    usedFallbackDiffusePromotion: usedFallbackDiffusePromotion,
                    isToonShader: isToonShader,
                    isFoliageShader: hasFoliageLeafSlot || IsFoliageShaderName(shaderName)));

                MaterialList.Add(iMat);
            }
            else
            {
                iMat = ImportedHelpers.FindMaterial("Material", MaterialList);
                if (iMat == null)
                {
                    iMat = new ImportedMaterial();
                    iMat.Name = "Material";
                    iMat.Diffuse = new Color(0.8f, 0.8f, 0.8f, 1);
                    iMat.Ambient = new Color(0.2f, 0.2f, 0.2f, 1);
                    iMat.Emissive = new Color(0, 0, 0, 1);
                    iMat.Specular = new Color(0.2f, 0.2f, 0.2f, 1);
                    iMat.Reflection = new Color(0, 0, 0, 1);
                    iMat.Shininess = 20f;
                    iMat.Transparency = 0f;
                    iMat.Textures = new List<ImportedMaterialTexture>();
                    MaterialList.Add(iMat);
                }
            }
            return iMat;
        }

        private sealed class ParsedShaderInspection
        {
            public Dictionary<string, string> SubShaderTags { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public bool WritesNoColor { get; set; }
            public bool ForwardPassIsAdditive { get; set; }
            public bool ForwardPassIsAlphaBlend { get; set; }
            public bool ForwardPassCullOff { get; set; }
            public bool ForwardPassZWriteOff { get; set; }
        }

        private static Dictionary<string, Color> CollectEffectiveMaterialColors(Material mat)
        {
            var result = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                var colors = current.m_SavedProperties?.m_Colors;
                if (colors != null)
                {
                    for (int i = 0; i < colors.Length; i++)
                    {
                        var kv = colors[i];
                        if (!string.IsNullOrEmpty(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return result;
        }

        private static Dictionary<string, float> CollectEffectiveMaterialFloatsAndInts(Material mat)
        {
            var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                var floats = current.m_SavedProperties?.m_Floats;
                if (floats != null)
                {
                    for (int i = 0; i < floats.Length; i++)
                    {
                        var kv = floats[i];
                        if (!string.IsNullOrEmpty(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }

                var ints = current.m_SavedProperties?.m_Ints;
                if (ints != null)
                {
                    for (int i = 0; i < ints.Length; i++)
                    {
                        var kv = ints[i];
                        if (!string.IsNullOrEmpty(kv.Key) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return result;
        }

        private static HashSet<string> CollectEffectiveMaterialKeywords(Material mat)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                if (current.m_ValidKeywords != null)
                {
                    for (int i = 0; i < current.m_ValidKeywords.Length; i++)
                    {
                        var kw = current.m_ValidKeywords[i];
                        if (!string.IsNullOrWhiteSpace(kw))
                        {
                            result.Add(kw.Trim());
                        }
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return result;
        }

        private static Dictionary<string, string> CollectEffectiveMaterialTags(Material mat)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                if (current.stringTagMap != null)
                {
                    for (int i = 0; i < current.stringTagMap.Length; i++)
                    {
                        var kv = current.stringTagMap[i];
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value) && !result.ContainsKey(kv.Key))
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return result;
        }

        private static int ResolveEffectiveRenderQueue(Material mat)
        {
            var visited = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                if (current.m_CustomRenderQueue > 0)
                {
                    return current.m_CustomRenderQueue;
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return 0;
        }

        private static (Shader? Shader, string ShaderName) ResolveMaterialShaderInfo(Material mat)
        {
            var visited = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                var shaderRef = current.m_Shader;
                if (shaderRef != null && !shaderRef.IsNull)
                {
                    if (shaderRef.TryGet(out var shader) && shader != null)
                    {
                        var name = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                            ? shader.m_ParsedForm.m_Name
                            : (shader.m_Name ?? string.Empty);
                        return (shader, name);
                    }

                    if (TryFindShaderInMaterialScope(current, shaderRef, out var externalShader, out var indexedName))
                    {
                        var name = externalShader != null
                            ? (!string.IsNullOrWhiteSpace(externalShader.m_ParsedForm?.m_Name) ? externalShader.m_ParsedForm.m_Name : (externalShader.m_Name ?? string.Empty))
                            : (indexedName ?? string.Empty);
                        return (externalShader, name);
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return (null, string.Empty);
        }

        private static bool TryFindShaderInMaterialScope(
            Material mat,
            PPtr<Shader> shaderRef,
            out Shader? foundShader,
            out string? indexedShaderName)
        {
            foundShader = null;
            indexedShaderName = null;
            var ownerFile = mat.assetsFile;
            if (ownerFile == null || shaderRef == null || shaderRef.IsNull)
            {
                return false;
            }

            if (shaderRef.TryGetAssetsFile(out var targetFile) && targetFile != null)
            {
                if (targetFile.TryGetObject(shaderRef.m_PathID, out var obj) && obj is Shader sh)
                {
                    foundShader = sh;
                    return true;
                }

                var directHandle = ownerFile.assetsManager?.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(targetFile, shaderRef.m_PathID));
                if (directHandle != null && !string.IsNullOrWhiteSpace(directHandle.Name))
                {
                    indexedShaderName = directHandle.Name;
                    return true;
                }
            }

            if (shaderRef.m_FileID == 0)
            {
                if (ownerFile.TryGetObject(shaderRef.m_PathID, out var localObj) && localObj is Shader localSh)
                {
                    foundShader = localSh;
                    return true;
                }

                var localHandle = ownerFile.assetsManager?.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(ownerFile, shaderRef.m_PathID));
                if (localHandle != null && !string.IsNullOrWhiteSpace(localHandle.Name))
                {
                    indexedShaderName = localHandle.Name;
                    return true;
                }
                return false;
            }

            if (shaderRef.m_FileID > 0
                && ownerFile.m_Externals != null
                && shaderRef.m_FileID - 1 < ownerFile.m_Externals.Count)
            {
                var external = ownerFile.m_Externals[shaderRef.m_FileID - 1];
                var files = SnapshotAssetsFiles(ownerFile.assetsManager);
                for (int i = 0; i < files.Length; i++)
                {
                    var sf = files[i];
                    if (sf == null || !IsMatchingExternalFile(sf, external))
                    {
                        continue;
                    }

                    if (sf.TryGetObject(shaderRef.m_PathID, out var extObj) && extObj is Shader extSh)
                    {
                        foundShader = extSh;
                        return true;
                    }

                    var extHandle = ownerFile.assetsManager?.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(sf, shaderRef.m_PathID));
                    if (extHandle != null && !string.IsNullOrWhiteSpace(extHandle.Name))
                    {
                        indexedShaderName = extHandle.Name;
                        return true;
                    }
                }

                var extLeaf = Path.GetFileName(!string.IsNullOrWhiteSpace(external.fileName) ? external.fileName : external.pathName);
                if (!string.IsNullOrWhiteSpace(extLeaf) && ownerFile.assetsManager?.ProjectIndex != null)
                {
                    foreach (var h in ownerFile.assetsManager.ProjectIndex.GetHandlesForFile(extLeaf))
                    {
                        if (h != null && h.PathID == shaderRef.m_PathID && h.Type == ClassIDType.Shader && !string.IsNullOrWhiteSpace(h.Name))
                        {
                            indexedShaderName = h.Name;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static ParsedShaderInspection InspectParsedShader(Shader? shader)
        {
            var info = new ParsedShaderInspection();
            var parsed = shader?.m_ParsedForm;
            if (parsed?.m_SubShaders == null || parsed.m_SubShaders.Length == 0)
            {
                return info;
            }

            var sub = parsed.m_SubShaders[0];
            if (sub == null)
            {
                return info;
            }

            if (sub.m_Tags?.tags != null)
            {
                for (int i = 0; i < sub.m_Tags.tags.Length; i++)
                {
                    var kv = sub.m_Tags.tags[i];
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        info.SubShaderTags[kv.Key] = kv.Value;
                    }
                }
            }

            if (sub.m_Passes == null || sub.m_Passes.Length == 0)
            {
                return info;
            }

            int totalNormalPasses = 0;
            int colorPassCount = 0;
            int colorPassWithColorWriteCount = 0;

            for (int p = 0; p < sub.m_Passes.Length; p++)
            {
                var pass = sub.m_Passes[p];
                if (pass == null || pass.m_Type != PassType.Normal)
                {
                    continue;
                }

                totalNormalPasses++;
                if (IsAuxiliaryNonColorPass(pass))
                {
                    continue;
                }

                colorPassCount++;
                var state = pass.m_State;
                if (state == null)
                {
                    colorPassWithColorWriteCount++;
                    continue;
                }

                bool passWritesColor = true;
                if (state.rtBlend != null && state.rtBlend.Length > 0 && state.rtBlend[0] != null)
                {
                    var blend0 = state.rtBlend[0];
                    if (blend0.colMask != null && string.IsNullOrEmpty(blend0.colMask.name) && blend0.colMask.val <= 0.5f)
                    {
                        passWritesColor = false;
                    }

                    if (passWritesColor && blend0.destBlend != null && string.IsNullOrEmpty(blend0.destBlend.name) && blend0.destBlend.val >= 0.5f)
                    {
                        float srcVal = blend0.srcBlend != null && string.IsNullOrEmpty(blend0.srcBlend.name) ? blend0.srcBlend.val : 5f;
                        float dstVal = blend0.destBlend.val;
                        if (MathF.Abs(dstVal - 1f) < 0.25f && (MathF.Abs(srcVal - 1f) < 0.25f || MathF.Abs(srcVal - 5f) < 0.25f))
                        {
                            info.ForwardPassIsAdditive = true;
                        }
                        else
                        {
                            info.ForwardPassIsAlphaBlend = true;
                        }
                    }
                }

                if (passWritesColor)
                {
                    colorPassWithColorWriteCount++;
                    if (state.culling != null && string.IsNullOrEmpty(state.culling.name) && state.culling.val <= 0.5f)
                    {
                        info.ForwardPassCullOff = true;
                    }
                    if (state.zWrite != null && string.IsNullOrEmpty(state.zWrite.name) && state.zWrite.val <= 0.5f)
                    {
                        info.ForwardPassZWriteOff = true;
                    }
                }
            }

            if (totalNormalPasses > 0 && (colorPassCount == 0 || colorPassWithColorWriteCount == 0))
            {
                info.WritesNoColor = true;
            }

            return info;
        }

        private static bool IsAuxiliaryNonColorPass(SerializedPass pass)
        {
            var passName = pass.m_Name ?? string.Empty;
            if (passName.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("DepthNormals", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("DepthNormalsOnly", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("MotionVectors", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("SceneSelectionPass", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("ScenePickingPass", StringComparison.OrdinalIgnoreCase)
                || passName.Equals("Universal2D", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (pass.m_Tags?.tags != null)
            {
                for (int i = 0; i < pass.m_Tags.tags.Length; i++)
                {
                    var kv = pass.m_Tags.tags[i];
                    if (string.Equals(kv.Key, "LightMode", StringComparison.OrdinalIgnoreCase)
                        && (string.Equals(kv.Value, "ShadowCaster", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "DepthOnly", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "DepthNormals", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "DepthNormalsOnly", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "Meta", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "MotionVectors", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "Picking", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kv.Value, "SceneSelectionPass", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryGetEffectiveColor(Dictionary<string, Color> colors, string key, out Color value)
            => colors.TryGetValue(key, out value);

        private static bool TryGetFirstEffectiveColor(Dictionary<string, Color> colors, out Color value, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (colors.TryGetValue(keys[i], out value))
                {
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static int? TryParseUnityRenderQueueTag(string? queueTag)
        {
            if (string.IsNullOrWhiteSpace(queueTag))
            {
                return null;
            }

            var trimmed = queueTag.Trim();
            if (int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int direct))
            {
                return direct;
            }

            int signIdx = trimmed.IndexOfAny(new[] { '+', '-' });
            string baseName = signIdx >= 0 ? trimmed.Substring(0, signIdx).Trim() : trimmed;
            int offset = 0;
            if (signIdx >= 0 && !int.TryParse(trimmed.Substring(signIdx).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out offset))
            {
                offset = 0;
            }

            int? baseVal = baseName.ToLowerInvariant() switch
            {
                "background" => 1000,
                "geometry" => 2000,
                "alphatest" => 2450,
                "transparent" => 3000,
                "overlay" => 4000,
                _ => null
            };

            return baseVal.HasValue ? baseVal.Value + offset : null;
        }

        private static bool IsTransparentRenderType(string? renderType)
        {
            if (string.IsNullOrWhiteSpace(renderType))
            {
                return false;
            }

            return renderType.Equals("Transparent", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("Fade", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("Overlay", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTransparentCutoutRenderType(string? renderType)
        {
            if (string.IsNullOrWhiteSpace(renderType))
            {
                return false;
            }

            return renderType.Equals("TransparentCutout", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("AlphaTest", StringComparison.OrdinalIgnoreCase)
                || renderType.Equals("TreeTransparentCutout", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsShaderToken(string? shaderName, string token)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            var tokens = SplitIdentifierTokens(shaderName);
            for (int i = 0; i < tokens.Count; i++)
            {
                if (string.Equals(tokens[i], token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsAnyShaderToken(string? shaderName, params string[] candidates)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            var tokens = SplitIdentifierTokens(shaderName);
            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                for (int c = 0; c < candidates.Length; c++)
                {
                    if (string.Equals(tok, candidates[c], StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsWaterShaderName(string? shaderName)
            => ContainsAnyShaderToken(shaderName, "water", "ocean", "river", "lake", "sea", "pond", "pool", "aquatic", "liquid", "waterfall", "puddle");

        private static bool IsRefractiveOrGlassShaderName(string? shaderName)
            => ContainsAnyShaderToken(shaderName, "glass", "refract", "refraction", "refractive", "crystal", "transmissive", "transmission", "ice");

        private static bool IsSkyShaderName(string? shaderName)
            => ContainsAnyShaderToken(shaderName, "sky", "skybox", "skydome", "atmosphere", "starfield", "celestial");

        private static bool IsUnlitShaderName(string? shaderName)
            => !string.IsNullOrWhiteSpace(shaderName)
                && (ContainsAnyShaderToken(shaderName, "unlit", "sprites", "sprite", "ui", "gui", "tmp", "font")
                    || shaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase));

        private static bool IsExplicitlyLitShaderName(string? shaderName)
            => ContainsAnyShaderToken(shaderName, "lit", "pbr", "standard", "principled", "metallic", "specular");

        private static bool IsEffectShaderName(string? shaderName)
            => ContainsAnyShaderToken(shaderName, "particles", "particle", "vfx", "fx", "effect", "effects", "fog", "cloud", "clouds", "flare", "halo", "beam", "laser", "trail", "glow", "decal", "decals", "billboard", "mist", "smoke", "fire", "aura", "additive", "multiply");

        private static bool IsTransparentShaderName(string? shaderName)
            => !string.IsNullOrWhiteSpace(shaderName)
                && (ContainsAnyShaderToken(shaderName, "transparent", "fade", "translucent", "blended")
                    || shaderName.IndexOf("AlphaBlend", StringComparison.OrdinalIgnoreCase) >= 0
                    || shaderName.IndexOf("Alpha Blend", StringComparison.OrdinalIgnoreCase) >= 0);

        private static bool IsInvisibleShaderName(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            return shaderName.IndexOf("ShadowOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("ShadowsOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("DepthOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("DepthMask", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("MaskOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("NoRender", StringComparison.OrdinalIgnoreCase) >= 0
                || ContainsAnyShaderToken(shaderName, "invisible", "occluder", "occlusiononly");
        }

        private static bool HasWaterSpecificMaterialProperties(
            Dictionary<string, Color> colors,
            Dictionary<string, float> floats,
            List<(Material Owner, KeyValuePair<string, UnityTexEnv> Entry)> texEnvs)
        {
            if (colors.ContainsKey("_ShallowColor")
                || colors.ContainsKey("_DeepColor")
                || colors.ContainsKey("_WaterColor")
                || colors.ContainsKey("_BaseWaterColor")
                || colors.ContainsKey("_FoamColor")
                || colors.ContainsKey("_WaterShallowColor")
                || colors.ContainsKey("_WaterDeepColor"))
            {
                return true;
            }

            foreach (var key in floats.Keys)
            {
                if (key.IndexOf("Wave", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Ripple", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Foam", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Caustic", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            for (int i = 0; i < texEnvs.Count; i++)
            {
                var key = texEnvs[i].Entry.Key;
                if (key.IndexOf("Wave", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Ripple", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Foam", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Caustic", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasRefractionSpecificMaterialProperties(
            Dictionary<string, float> floats,
            Dictionary<string, Color> colors)
        {
            if (colors.ContainsKey("_RefractionColor") || colors.ContainsKey("_GlassColor"))
            {
                return true;
            }

            foreach (var key in floats.Keys)
            {
                if (key.Equals("_IOR", StringComparison.OrdinalIgnoreCase)
                    || key.IndexOf("Refract", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("IndexOfRefraction", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsRealToonShaderName(string? shaderName)
            => !string.IsNullOrWhiteSpace(shaderName)
                && shaderName.IndexOf("RealToon", StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool IsPlaceholderOrUnknownShaderName(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return true;
            }

            return shaderName.StartsWith("Unnamed_Shader_", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHdrpLikeMaterial(
            string? shaderName,
            Dictionary<string, float> floats,
            Dictionary<string, Color> colors,
            Dictionary<string, string> tags,
            HashSet<string> keywords)
        {
            if (ShaderConversionClassifier.IsHdrpShader(shaderName))
            {
                return true;
            }

            if (tags.TryGetValue("RenderPipeline", out var pipeline)
                && !string.IsNullOrWhiteSpace(pipeline)
                && pipeline.IndexOf("HDRenderPipeline", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (colors.ContainsKey("_EmissiveColor")
                || floats.ContainsKey("_SurfaceType")
                || floats.ContainsKey("_EmissiveColorMode")
                || floats.ContainsKey("_EmissiveExposureWeight")
                || floats.ContainsKey("_UseEmissiveIntensity"))
            {
                return true;
            }

            if (keywords.Contains("_LAYEREDLIT_4_LAYERS")
                || keywords.Contains("_DISABLE_SSR_TRANSPARENT"))
            {
                return true;
            }

            return false;
        }

        private static bool UsesKeywordGatedEmissionShader(
            string? shaderName,
            Dictionary<string, float> floats,
            Dictionary<string, string> tags,
            HashSet<string> keywords)
        {
            if (ShaderConversionClassifier.IsStandardBuiltInPbrShader(shaderName)
                || ShaderConversionClassifier.IsStandardSpecularShader(shaderName)
                || ShaderConversionClassifier.IsUrpShader(shaderName)
                || ShaderConversionClassifier.IsHdrpShader(shaderName)
                || IsRealToonShaderName(shaderName))
            {
                return true;
            }

            if (IsPlaceholderOrUnknownShaderName(shaderName))
            {
                if (tags.TryGetValue("RenderPipeline", out var pipeline)
                    && !string.IsNullOrWhiteSpace(pipeline)
                    && (pipeline.IndexOf("UniversalPipeline", StringComparison.OrdinalIgnoreCase) >= 0
                        || pipeline.IndexOf("HDRenderPipeline", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }

                if (floats.ContainsKey("_Surface")
                    || floats.ContainsKey("_SurfaceType")
                    || floats.ContainsKey("_WorkflowMode")
                    || floats.ContainsKey("_N_F_SL")
                    || floats.ContainsKey("_Mode")
                    || floats.ContainsKey("_EmissiveColorMode")
                    || floats.ContainsKey("_UseEmissiveIntensity")
                    || floats.ContainsKey("_EmissiveExposureWeight"))
                {
                    return true;
                }

                if (keywords.Contains("_DISABLE_SSR_TRANSPARENT")
                    || keywords.Contains("_LAYEREDLIT_4_LAYERS")
                    || keywords.Contains("_MASKMAP")
                    || keywords.Contains("_MASKMAP0")
                    || keywords.Contains("N_F_SL_ON")
                    || keywords.Contains("N_F_MaskMap_ON"))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasEmissionEnableKeyword(HashSet<string> keywords)
        {
            foreach (var kw in keywords)
            {
                if (kw.Equals("_EMISSION", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("EMISSION", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_EMISSION_ON", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("EMISSION_ON", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_EMISSION_TOGGLE_ON", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_EMISSIVE_ON", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_USE_EMISSION", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_MK_EMISSION", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_MK_EMISSION_MAP", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("GLOW_ON", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("GLOW11_GLOW_GLOWTEX", StringComparison.OrdinalIgnoreCase)
                    || kw.Equals("_EMISSIVE_COLOR_MAP", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ShouldApplyMaterialEmission(
            string? shaderName,
            HashSet<string> keywords,
            Dictionary<string, float> floats,
            Dictionary<string, string> tags,
            bool hasEmissiveTexture,
            float? explicitEmissionToggle = null)
        {
            if (explicitEmissionToggle.HasValue)
            {
                if (explicitEmissionToggle.Value >= 0.5f)
                {
                    return true;
                }

                if (!hasEmissiveTexture && !HasEmissionEnableKeyword(keywords))
                {
                    return false;
                }
            }

            if (hasEmissiveTexture || HasEmissionEnableKeyword(keywords))
            {
                return true;
            }

            return !UsesKeywordGatedEmissionShader(shaderName, floats, tags, keywords);
        }

        private static bool IsEmissionColorProperty(string propName)
        {
            return propName.Equals("_EmissionColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissiveColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissiveColorLDR", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionCol", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmisColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmmisiveColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_GlowColor", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ResolveDoubleSidedFromFloats(
            ShaderPropertyMetadata? shaderMeta,
            float? cullFloat,
            float? cullModeFloat,
            float? cullUnderscoreModeFloat,
            float? cullingModeFloat,
            float? cullModeForwardFloat,
            float? renderFaceFloat,
            float? doubleSidedEnableFloat)
        {
            if (doubleSidedEnableFloat.HasValue && doubleSidedEnableFloat.Value >= 0.5f)
            {
                return true;
            }

            if (shaderMeta != null && shaderMeta.HasDeclaredProperties)
            {
                if (shaderMeta.ContainsDeclaredProperty("_Cull") && cullFloat.HasValue)
                {
                    return cullFloat.Value <= 0.5f;
                }
                if (shaderMeta.ContainsDeclaredProperty("_CullMode") && cullModeFloat.HasValue)
                {
                    return cullModeFloat.Value <= 0.5f;
                }
                if (shaderMeta.ContainsDeclaredProperty("_CULL_MODE") && cullUnderscoreModeFloat.HasValue)
                {
                    return cullUnderscoreModeFloat.Value <= 0.5f;
                }
                if (shaderMeta.ContainsDeclaredProperty("_CULLINGMODE") && cullingModeFloat.HasValue)
                {
                    return cullingModeFloat.Value <= 0.5f;
                }
                if (shaderMeta.ContainsDeclaredProperty("_CullModeForward") && cullModeForwardFloat.HasValue)
                {
                    return cullModeForwardFloat.Value <= 0.5f;
                }
                if (shaderMeta.ContainsDeclaredProperty("_RenderFace") && renderFaceFloat.HasValue)
                {
                    return renderFaceFloat.Value <= 0.5f;
                }
            }

            return (cullFloat.HasValue && cullFloat.Value <= 0.5f)
                || (cullModeFloat.HasValue && cullModeFloat.Value <= 0.5f)
                || (cullUnderscoreModeFloat.HasValue && cullUnderscoreModeFloat.Value <= 0.5f)
                || (cullingModeFloat.HasValue && cullingModeFloat.Value <= 0.5f)
                || (cullModeForwardFloat.HasValue && cullModeForwardFloat.Value <= 0.5f)
                || (renderFaceFloat.HasValue && renderFaceFloat.Value <= 0.5f);
        }

        private static bool IsStrictStandardNonDiffuseSlot(string propertyName)
        {
            return propertyName.Equals("_SpecGlossMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_SpecularMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_MaskMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_MaskMap0", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_DetailAlbedoMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_DetailMask", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_DetailMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_MetallicGlossMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_EmissionMask", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_PaletteMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_SectionMap", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFoliageLeafTextureSlot(string propertyName)
        {
            return propertyName.Equals("_LeafTex", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_LeavesMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_LeavesTex", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_FoliageMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_FoliageTex", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFoliageShaderName(string? shaderName)
        {
            return ContainsAnyShaderToken(shaderName, "foliage", "leaf", "leaves", "vegetation", "speedtree", "grass", "tree", "bark");
        }

        private static bool IsToonShadeFallbackTextureSlot(string propertyName)
        {
            return propertyName.Equals("_1st_ShadeMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_ShadeTexture", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_ShadeMap", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsToonOrStylizedShader(
            string? shaderName,
            Dictionary<string, Color> colors,
            List<(Material Owner, KeyValuePair<string, UnityTexEnv> Entry)> texEnvs)
        {
            if (ContainsAnyShaderToken(shaderName, "toon", "cel", "npr", "uts", "uts2", "poiyomi", "anime")
                || (!string.IsNullOrWhiteSpace(shaderName)
                    && shaderName.IndexOf("FlatLit", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            if (colors.ContainsKey("_1st_ShadeColor")
                || colors.ContainsKey("_2nd_ShadeColor")
                || colors.ContainsKey("_ShadeColor")
                || colors.ContainsKey("_ShadowColor") && colors.ContainsKey("_RimColor"))
            {
                return true;
            }

            for (int i = 0; i < texEnvs.Count; i++)
            {
                var key = texEnvs[i].Entry.Key;
                if (key.Equals("_1st_ShadeMap", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("_ShadeTexture", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("_ToonRamp", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("_RampTex", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("_ShadowRampTex", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsStandardOfficialPbrOrUnlitShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            if (ShaderConversionClassifier.IsStandardBuiltInPbrShader(shaderName)
                || ShaderConversionClassifier.IsBuiltInUnlitShader(shaderName))
            {
                return true;
            }

            return string.Equals(shaderName, "Universal Render Pipeline/Lit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Universal Render Pipeline/Simple Lit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Universal Render Pipeline/Complex Lit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Universal Render Pipeline/Unlit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Lightweight Render Pipeline/Lit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Lightweight Render Pipeline/Simple Lit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Lightweight Render Pipeline/Unlit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "HDRP/Lit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "HDRP/Unlit", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsKnownCustomShaderFamily(
            string? shaderName,
            string? classification,
            bool isToonShader,
            bool isFoliageShader)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            if (ShaderConversionClassifier.IsStandardSpecularShader(shaderName)
                || ShaderConversionClassifier.IsUrpShader(shaderName)
                || ShaderConversionClassifier.IsHdrpShader(shaderName)
                || ShaderConversionClassifier.IsShaderGraphShader(shaderName)
                || shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Nature/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("GUI/", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Font", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Amplify", StringComparison.OrdinalIgnoreCase)
                || shaderName.IndexOf("ASE", StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            if (isToonShader
                || isFoliageShader
                || IsWaterShaderName(shaderName)
                || IsRefractiveOrGlassShaderName(shaderName)
                || IsSkyShaderName(shaderName)
                || IsEffectShaderName(shaderName))
            {
                return true;
            }

            return string.Equals(classification, "Water", StringComparison.Ordinal)
                || string.Equals(classification, "Refractive", StringComparison.Ordinal)
                || string.Equals(classification, "Sky", StringComparison.Ordinal)
                || string.Equals(classification, "Effect", StringComparison.Ordinal)
                || string.Equals(classification, "Additive", StringComparison.Ordinal)
                || string.Equals(classification, "Toon", StringComparison.Ordinal);
        }

        public static MaterialShaderResolutionKind ClassifyShaderResolution(
            string? shaderName,
            bool hasResolvedShaderAsset,
            string? classification,
            bool usedFallbackDiffusePromotion,
            bool isToonShader = false,
            bool isFoliageShader = false)
        {
            if (IsPlaceholderOrUnknownShaderName(shaderName)
                || (!hasResolvedShaderAsset && string.IsNullOrWhiteSpace(shaderName)))
            {
                return MaterialShaderResolutionKind.UnresolvedShaderFallback;
            }

            if (string.Equals(classification, "Invisible", StringComparison.Ordinal))
            {
                return MaterialShaderResolutionKind.KnownCustomMapping;
            }

            if (IsStandardOfficialPbrOrUnlitShader(shaderName) && !usedFallbackDiffusePromotion)
            {
                return MaterialShaderResolutionKind.StandardPbr;
            }

            if (IsKnownCustomShaderFamily(shaderName, classification, isToonShader, isFoliageShader))
            {
                return MaterialShaderResolutionKind.KnownCustomMapping;
            }

            return MaterialShaderResolutionKind.GenericPropertyFallback;
        }

        private static MaterialShaderResolutionRecord BuildShaderResolutionRecord(
            string materialName,
            string shaderName,
            bool hasResolvedShaderAsset,
            string classification,
            ImportedMaterial importedMaterial,
            Dictionary<ImportedMaterialTexture, string> texturePropertyBySlot,
            List<string> unmappedTextureSlots,
            bool usedFallbackDiffusePromotion,
            bool isToonShader,
            bool isFoliageShader)
        {
            var resolutionKind = ClassifyShaderResolution(
                shaderName,
                hasResolvedShaderAsset,
                classification,
                usedFallbackDiffusePromotion,
                isToonShader,
                isFoliageShader);

            var mappedSlots = new List<string>();
            for (int i = 0; i < importedMaterial.Textures.Count; i++)
            {
                var tex = importedMaterial.Textures[i];
                if (tex.Dest < 0)
                {
                    continue;
                }

                string slotLabel = tex.Dest switch
                {
                    0 => "diffuse",
                    1 => "normal",
                    2 => "specular",
                    3 => "metallic",
                    4 => "emission",
                    5 => "occlusion",
                    6 => "height",
                    7 => "mask",
                    8 => "roughness",
                    9 => "alphaMask",
                    _ => $"slot{tex.Dest}"
                };

                string entry = texturePropertyBySlot.TryGetValue(tex, out var propName) && !string.IsNullOrWhiteSpace(propName)
                    ? $"{slotLabel}:{propName}"
                    : slotLabel;

                if (!mappedSlots.Contains(entry, StringComparer.OrdinalIgnoreCase))
                {
                    mappedSlots.Add(entry);
                }
            }

            if (importedMaterial.Emissive.R > 1e-4f || importedMaterial.Emissive.G > 1e-4f || importedMaterial.Emissive.B > 1e-4f)
            {
                mappedSlots.Add("emissiveColor");
            }
            if (importedMaterial.SurfaceMode.HasValue && (int)MathF.Round(importedMaterial.SurfaceMode.Value) == 1)
            {
                mappedSlots.Add("alphaClip");
            }
            else if (importedMaterial.SurfaceMode.HasValue && importedMaterial.SurfaceMode.Value >= 2f)
            {
                mappedSlots.Add("alphaBlend");
            }
            if (importedMaterial.DoubleSided)
            {
                mappedSlots.Add("doubleSided");
            }
            if (importedMaterial.IsUnlit)
            {
                mappedSlots.Add("unlit");
            }
            if (importedMaterial.TransmissionFactor.HasValue && importedMaterial.TransmissionFactor.Value > 0f)
            {
                mappedSlots.Add("transmission");
            }

            string reason = resolutionKind switch
            {
                MaterialShaderResolutionKind.StandardPbr =>
                    "Direct Unity standard PBR/Unlit property mapping.",
                MaterialShaderResolutionKind.KnownCustomMapping when usedFallbackDiffusePromotion =>
                    $"Mapped recognized {classification} custom shader via fallback diffuse texture promotion.",
                MaterialShaderResolutionKind.KnownCustomMapping =>
                    $"Approximated recognized {classification} shader family into portable PBR channels.",
                MaterialShaderResolutionKind.UnresolvedShaderFallback =>
                    "Shader asset could not be resolved; inferred material channels heuristically from saved properties.",
                _ when usedFallbackDiffusePromotion =>
                    "Unrecognized custom shader mapped via generic property matching with fallback diffuse promotion.",
                _ =>
                    "Unrecognized custom shader approximated via generic property/slot fallback mapping."
            };

            return new MaterialShaderResolutionRecord
            {
                MaterialName = materialName ?? string.Empty,
                ShaderName = shaderName ?? string.Empty,
                ResolutionKind = resolutionKind,
                Classification = classification ?? string.Empty,
                Reason = reason,
                UsedFallbackDiffusePromotion = usedFallbackDiffusePromotion,
                MappedSlots = mappedSlots,
                UnmappedTextureSlots = unmappedTextureSlots.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList()
            };
        }

        private static ImportedUnityShaderMetadata BuildUnityShaderMetadata(
            string shaderName,
            string classification,
            int? renderQueue,
            string? renderType,
            HashSet<string> keywords,
            Dictionary<string, float> floats,
            Dictionary<string, Color> colors,
            Dictionary<string, string> textures,
            Dictionary<string, string> tags,
            bool emissionEnabled = true)
        {
            var meta = new ImportedUnityShaderMetadata
            {
                ShaderName = shaderName ?? string.Empty,
                Classification = classification ?? string.Empty,
                RenderQueue = renderQueue,
                RenderType = string.IsNullOrWhiteSpace(renderType) ? null : renderType
            };

            if (keywords.Count > 0)
            {
                meta.Keywords.AddRange(keywords.OrderBy(static k => k, StringComparer.Ordinal));
            }

            foreach (var kv in floats.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (!float.IsFinite(kv.Value))
                {
                    continue;
                }

                if (IsKeyUnityShaderFloatProperty(kv.Key))
                {
                    meta.FloatProperties[kv.Key] = kv.Value;
                }
            }

            foreach (var kv in colors.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (!IsKeyUnityShaderColorProperty(kv.Key))
                {
                    continue;
                }

                if (!emissionEnabled && IsEmissionColorProperty(kv.Key))
                {
                    continue;
                }

                var c = kv.Value;
                if (float.IsFinite(c.R) && float.IsFinite(c.G) && float.IsFinite(c.B) && float.IsFinite(c.A))
                {
                    meta.ColorProperties[kv.Key] = new[] { c.R, c.G, c.B, c.A };
                }
            }

            foreach (var kv in textures.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                {
                    meta.TextureProperties[kv.Key] = kv.Value;
                }
            }

            foreach (var kv in tags.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    meta.Tags[kv.Key] = kv.Value;
                }
            }

            return meta;
        }

        private static bool IsKeyUnityShaderFloatProperty(string propName)
        {
            return propName.Equals("_Surface", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_SurfaceType", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Blend", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Mode", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_WorkflowMode", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_SrcBlend", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_DstBlend", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_SrcBlendAlpha", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_DstBlendAlpha", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_ZWrite", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Cull", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_CullMode", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_CULL_MODE", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_CULLINGMODE", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_CullModeForward", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_RenderFace", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_DoubleSidedEnable", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AlphaClip", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_UseAlphaClip", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AlphaClipping", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_UseClip", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Cutout_toggle", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AClip", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Cutoff", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AlphaCutoff", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_ClipThreshold", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AlphaClipThreshold", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Clipping_Level", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_MaskClipValue", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Metallic", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Metalness", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Metallicness", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Smoothness", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Glossiness", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Roughness", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_BumpScale", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_NormalScale", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_NormalStrength", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_NormalIntensity", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_NormalMapIntensity", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_NormalMapScale", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Normal_Power", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_OcclusionStrength", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_CoatMask", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_ClearCoatMask", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_IOR", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Refraction", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Opacity", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Alpha", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Transparency", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Fade", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_UseEmission", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EnableEmission", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionEnabled", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Emission_toggle", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissiveIntensity", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionIntensity", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionStrength", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmisIntensity", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionPower", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_UseEmissiveIntensity", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsKeyUnityShaderColorProperty(string propName)
        {
            return propName.Equals("_BaseColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Color", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_MainColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_AlbedoColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_DiffuseColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Diffuse_Color", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_MainDiffuse", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_MainCol", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_UnlitColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_TintColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_Tint", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_1st_ShadeColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_ShadeColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_ShallowColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_DeepColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_WaterColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_FoamColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_SkyTint", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_SkyColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissiveColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissiveColorLDR", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmissionCol", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_EmisColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_GlowColor", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("_SpecColor", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsIntentionalUntexturedVisualClassification(string? classification)
        {
            if (string.IsNullOrEmpty(classification))
            {
                return false;
            }

            return classification.Equals("Water", StringComparison.Ordinal)
                || classification.Equals("Refractive", StringComparison.Ordinal)
                || classification.Equals("Sky", StringComparison.Ordinal)
                || classification.Equals("Effect", StringComparison.Ordinal)
                || classification.Equals("Additive", StringComparison.Ordinal)
                || classification.Equals("Unlit", StringComparison.Ordinal)
                || classification.Equals("Transparent", StringComparison.Ordinal);
        }

        private void EvaluateAndApplySceneRendererVisibility(
            Renderer renderer,
            GameObject? gameObject,
            ImportedFrame targetFrame,
            List<Material?> resolvedUnityMaterials,
            List<ImportedMaterial> convertedMaterials)
        {
            if (TryClassifyHiddenAuxiliaryRenderer(renderer, gameObject, targetFrame, resolvedUnityMaterials, convertedMaterials, out var reason))
            {
                if (!_framesWithVisibleRenderer.Contains(targetFrame))
                {
                    targetFrame.IsInitiallyHidden = true;
                    targetFrame.HiddenReason ??= reason;
                    if (_framesMarkedHidden.Add(targetFrame))
                    {
                        HiddenAuxiliaryRendererCount++;
                    }
                }
            }
            else
            {
                _framesWithVisibleRenderer.Add(targetFrame);
                if (_framesMarkedHidden.Remove(targetFrame))
                {
                    HiddenAuxiliaryRendererCount = Math.Max(0, HiddenAuxiliaryRendererCount - 1);
                    targetFrame.IsInitiallyHidden = false;
                    targetFrame.HiddenReason = null;
                }
            }
        }

        private static bool TryClassifyHiddenAuxiliaryRenderer(
            Renderer renderer,
            GameObject? gameObject,
            ImportedFrame targetFrame,
            List<Material?> resolvedUnityMaterials,
            List<ImportedMaterial> convertedMaterials,
            out string reason)
        {
            // 1. Unity ShadowCastingMode.ShadowsOnly (3): never rendered to the color buffer.
            if (renderer.m_CastShadows == Renderer.ShadowCastingModeShadowsOnly)
            {
                reason = "ShadowsOnly";
                return true;
            }

            // 2. Explicitly invisible / non-color-writing shader (ColorMask 0 / ShadowOnly / DepthOnly / Occluder).
            if (convertedMaterials.Count > 0
                && convertedMaterials.All(static m => string.Equals(m.UnityShaderMetadata?.Classification, "Invisible", StringComparison.Ordinal)))
            {
                reason = "InvisibleShader";
                return true;
            }

            int nonNullMaterialSlots = 0;
            if (renderer.m_Materials != null)
            {
                for (int i = 0; i < renderer.m_Materials.Length; i++)
                {
                    var mp = renderer.m_Materials[i];
                    if (mp != null && !mp.IsNull)
                    {
                        nonNullMaterialSlots++;
                    }
                }
            }

            int resolvedCount = 0;
            for (int i = 0; i < resolvedUnityMaterials.Count; i++)
            {
                if (resolvedUnityMaterials[i] != null)
                {
                    resolvedCount++;
                }
            }

            // If external materials simply failed to resolve (non-null PPtrs with 0 resolved Material objects),
            // do NOT mistakenly classify the renderer as an untextured proxy.
            bool hasExplicitEmptyMaterials = nonNullMaterialSlots == 0 && resolvedCount == 0;
            bool allResolvedUntexturedStandard = resolvedCount > 0
                && convertedMaterials.Count > 0
                && convertedMaterials.All(static m =>
                    m.Textures.Count == 0
                    && !IsIntentionalUntexturedVisualClassification(m.UnityShaderMetadata?.Classification));

            if (!hasExplicitEmptyMaterials && !allResolvedUntexturedStandard)
            {
                reason = string.Empty;
                return false;
            }

            bool hasCollider = GameObjectHasColliderComponent(gameObject);
            string framePath = targetFrame.Path;
            string? goName = gameObject?.m_Name;

            // 3. Untextured collider proxy with castShadows=Off on non-default layer or auxiliary hierarchy.
            if (hasCollider
                && renderer.m_CastShadows == Renderer.ShadowCastingModeOff
                && ((gameObject != null && gameObject.m_Layer != 0)
                    || MatchesAuxiliaryProxyNameOrPath(framePath, goName)))
            {
                reason = "ColliderProxy";
                return true;
            }

            // 4. Untextured non-shadow-casting / collider-backed structural proxy (AirWall, Collision, NavMesh, Trigger, Occluder).
            if ((hasCollider || renderer.m_CastShadows == Renderer.ShadowCastingModeOff)
                && MatchesAuxiliaryProxyNameOrPath(framePath, goName))
            {
                reason = hasCollider ? "ColliderProxy" : "AuxiliaryProxy";
                return true;
            }

            // 5. Unambiguous non-rendered structural proxy names even if castShadows was left at default on a culled layer.
            if (MatchesUnambiguousNonRenderedProxyNameOrPath(framePath, goName))
            {
                reason = "AuxiliaryProxy";
                return true;
            }

            reason = string.Empty;
            return false;
        }

        private static bool GameObjectHasColliderComponent(GameObject? go)
        {
            if (go?.m_Components == null || go.m_Components.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                var classType = ResolveComponentClassTypeQuick(go, compPtr);
                if (IsColliderClassType(classType))
                {
                    return true;
                }
            }

            return false;
        }

        private static ClassIDType ResolveComponentClassTypeQuick(GameObject owner, PPtr<Component> compPtr)
        {
            if (compPtr.TryGet(out var comp) && comp != null)
            {
                return comp.type;
            }

            SerializedFile? targetFile = null;
            if (compPtr.m_FileID == 0)
            {
                targetFile = owner.assetsFile;
            }
            else
            {
                compPtr.TryGetAssetsFile(out targetFile);
            }

            if (targetFile?.ObjectInfoDic != null
                && targetFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var info)
                && info != null)
            {
                return ClassIDTypeHelper.FromClassId(info.classID);
            }

            var manager = owner.assetsFile?.assetsManager;
            if (manager?.ProjectIndex != null)
            {
                var fileName = ResolvePPtrFileName(owner.assetsFile, compPtr.m_FileID);
                if (!string.IsNullOrEmpty(fileName)
                    && manager.ProjectIndex.TryGetIndexByUniqueId($"{fileName}#{compPtr.m_PathID}", out var idx))
                {
                    return manager.ProjectIndex.Arena.GetType(idx);
                }
            }

            return ClassIDType.UnknownType;
        }

        private static bool IsColliderClassType(ClassIDType type)
        {
            return type == ClassIDType.Collider
                || type == ClassIDType.Collider2D
                || type == ClassIDType.BoxCollider
                || type == ClassIDType.MeshCollider
                || type == ClassIDType.SphereCollider
                || type == ClassIDType.CapsuleCollider
                || type == ClassIDType.TerrainCollider
                || type == ClassIDType.WheelCollider
                || type == ClassIDType.RaycastCollider
                || type == ClassIDType.BoxCollider2D
                || type == ClassIDType.CircleCollider2D
                || type == ClassIDType.PolygonCollider2D
                || type == ClassIDType.EdgeCollider2D
                || type == ClassIDType.CapsuleCollider2D
                || type == ClassIDType.CompositeCollider2D
                || type == ClassIDType.TilemapCollider2D;
        }

        private static bool MatchesUnambiguousNonRenderedProxyNameOrPath(string? framePath, string? goName)
        {
            return ContainsAnyProxyPattern(framePath, unambiguousOnly: true)
                || ContainsAnyProxyPattern(goName, unambiguousOnly: true);
        }

        private static bool MatchesAuxiliaryProxyNameOrPath(string? framePath, string? goName)
        {
            return ContainsAnyProxyPattern(framePath, unambiguousOnly: false)
                || ContainsAnyProxyPattern(goName, unambiguousOnly: false);
        }

        private static bool ContainsAnyProxyPattern(string? text, bool unambiguousOnly)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            // Check compound substrings across segments (case-insensitive, engine-generic).
            if (text.IndexOf("AirWall", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("InvisibleWall", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("NavMesh", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("NaviMesh", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Occluder", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("ShadowOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("ShadowsOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("ShadowProxy", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("SdwOnly", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Sdw_Only", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("PlayerClip", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("ClipWall", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("BlockWall", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("CameraBlock", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("HitBox", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("HurtBox", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("KillVolume", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (unambiguousOnly)
            {
                return false;
            }

            if (text.IndexOf("Collision", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Collider", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Trigger", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("NavArea", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("BlockVolume", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("BoundsProxy", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }

        private static List<string> SplitIdentifierTokens(string text)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return tokens;
            }

            int start = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                bool isAlnum = char.IsLetterOrDigit(ch);
                if (!isAlnum)
                {
                    if (start >= 0)
                    {
                        tokens.Add(text.Substring(start, i - start));
                        start = -1;
                    }
                    continue;
                }

                if (start < 0)
                {
                    start = i;
                }
                else if (char.IsUpper(ch)
                    && i > start
                    && (char.IsLower(text[i - 1])
                        || (char.IsUpper(text[i - 1]) && i + 1 < text.Length && char.IsLower(text[i + 1]))))
                {
                    tokens.Add(text.Substring(start, i - start));
                    start = i;
                }
            }

            if (start >= 0)
            {
                tokens.Add(text.Substring(start));
            }

            return tokens;
        }

        public static bool IsLikelyNormalMapTextureAssetName(string? textureName)
        {
            if (string.IsNullOrWhiteSpace(textureName))
            {
                return false;
            }

            var tokens = SplitIdentifierTokens(textureName);
            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.Equals("normal", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("normals", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("normalmap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("nrm", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("norm", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("bump", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("bumpmap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("ddn", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("dudv", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Single/two-letter suffixes like Foo_N, Foo_NM only when at end of token list (or followed only by digits).
                if ((tok.Equals("n", StringComparison.OrdinalIgnoreCase) || tok.Equals("nm", StringComparison.OrdinalIgnoreCase))
                    && i > 0
                    && (i == tokens.Count - 1 || (i == tokens.Count - 2 && tokens[i + 1].All(char.IsDigit))))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsLikelyNonDiffuseTextureAssetName(string? textureName)
        {
            if (IsLikelyNormalMapTextureAssetName(textureName))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(textureName))
            {
                return false;
            }

            // Explicit diffuse/albedo suffixes (e.g. T_Character_Mask_Albedo) override mid-name object tokens like "Mask".
            if (ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix(textureName))
            {
                return false;
            }

            if (textureName.IndexOf("SectionMap", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("Section_Map", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("IdMap", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("Id_Map", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("RegionMap", StringComparison.OrdinalIgnoreCase) >= 0
                || textureName.IndexOf("ColorMask", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            var tokens = SplitIdentifierTokens(textureName);
            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.Equals("mask", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("msk", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("orm", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("arm", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("rma", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("mra", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("mrao", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("occlusion", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("occ", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("ao", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("rough", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("roughness", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("smoothness", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("metallic", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("metalness", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("specular", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("height", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("parallax", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("displacement", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("noise", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("flowmap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("distort", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("distortion", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("ramp", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("lut", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("matcap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("sdf", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("caustic", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("caustics", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("lightmap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("shadowmask", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("emissivemask", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("emissionmask", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("palette", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("palettemap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("sectionmap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("windmask", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("idmap", StringComparison.OrdinalIgnoreCase)
                    || tok.Equals("tintmask", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<(Material Owner, KeyValuePair<string, UnityTexEnv> Entry)> CollectEffectiveMaterialTexEnvs(Material mat)
        {
            var result = new List<(Material Owner, KeyValuePair<string, UnityTexEnv> Entry)>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedMats = new HashSet<Material>();
            Material? current = mat;
            int depth = 0;

            while (current != null && depth++ < 8 && visitedMats.Add(current))
            {
                var texEnvs = current.m_SavedProperties?.m_TexEnvs;
                if (texEnvs != null)
                {
                    for (int i = 0; i < texEnvs.Length; i++)
                    {
                        var kv = texEnvs[i];
                        if (kv.Value?.m_Texture == null || kv.Value.m_Texture.IsNull)
                        {
                            continue;
                        }
                        if (seenKeys.Add(kv.Key))
                        {
                            result.Add((current, kv));
                        }
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parentMat))
                {
                    current = parentMat;
                }
                else
                {
                    break;
                }
            }

            return result;
        }

        private bool IsTextureNameAllocated(string name)
        {
            return pendingTextureNames.Contains(name)
                || _allocatedTextureNames.Contains(name)
                || ImportedHelpers.FindTexture(name, TextureList) != null;
        }

        private void ConvertTexture2D(Texture2D m_Texture2D, string name, string materialName, string propertyName, bool forceNormalMapUnpack = false)
        {
            if (IsTextureNameAllocated(name))
            {
                return;
            }

            pendingTextureNames.Add(name);
            pendingTextures.Add((m_Texture2D, name, materialName, propertyName, forceNormalMapUnpack));
        }

        private const int DiskSpillTextureByteThreshold = 64 * 1024;

        private void FlushPendingTextures()
        {
            if (pendingTextures.Count == 0)
            {
                return;
            }

            var items = new List<(Texture2D Texture, string Name, string MaterialName, string PropertyName, bool ForceNormalMapUnpack)>(pendingTextures);
            pendingTextures.Clear();
            pendingTextureNames.Clear();

            // Process textures in small bounded batches so at most 2-4 decoded unmanaged SKBitmaps
            // and their encoded streams exist in memory simultaneously (preventing multi-GB unmanaged + LOH peaks).
            int batchSize = Math.Clamp(Environment.ProcessorCount, 2, 4);
            var decodedBatch = new List<(string Name, string MaterialName, string PropertyName, SkiaSharp.SKBitmap Bitmap)>(batchSize);
            var reusableStreams = new System.IO.MemoryStream[batchSize];
            var encodedOk = new bool[batchSize];
            for (int s = 0; s < batchSize; s++)
            {
                reusableStreams[s] = new System.IO.MemoryStream(65536);
            }

            try
            {
                long transientEncodedBytesSinceGc = 0;
                for (int batchStart = 0; batchStart < items.Count; batchStart += batchSize)
                {
                    int batchEnd = Math.Min(batchStart + batchSize, items.Count);
                    decodedBatch.Clear();

                    // Step 1 (sequential, thread-safe on shared asset/resS streams): decode only this small batch.
                    for (int i = batchStart; i < batchEnd; i++)
                    {
                        var item = items[i];
                        SkiaSharp.SKBitmap? bitmap;
                        try
                        {
                            bitmap = item.Texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: item.ForceNormalMapUnpack);
                        }
                        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException)
                        {
                            Logger.Warning($"Unable to decode texture {item.Texture.m_Name} for material {item.MaterialName}, property {item.PropertyName}: native texture decoder unavailable ({ex.GetType().Name}).");
                            continue;
                        }

                        if (bitmap == null)
                        {
                            Logger.Warning($"Unable to convert texture {item.Texture.m_Name} for material {item.MaterialName}, property {item.PropertyName}.");
                            continue;
                        }

                        decodedBatch.Add((item.Name, item.MaterialName, item.PropertyName, bitmap));
                    }

                    int decodedCount = decodedBatch.Count;
                    if (decodedCount == 0)
                    {
                        continue;
                    }

                    Array.Clear(encodedOk, 0, decodedCount);

                    // Step 2 (bounded parallel across CPU cores): encode into reusable MemoryStreams & immediately Dispose() each SKBitmap!
                    if (decodedCount == 1)
                    {
                        var entry = decodedBatch[0];
                        try
                        {
                            using (entry.Bitmap)
                            {
                                var ms = reusableStreams[0];
                                ms.SetLength(0);
                                entry.Bitmap.WriteToStream(ms, imageFormat);
                                encodedOk[0] = ms.Length > 0;
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Unable to encode texture {entry.Name} for material {entry.MaterialName}, property {entry.PropertyName}: {ex.Message}");
                        }
                    }
                    else
                    {
                        Parallel.For(0, decodedCount, new ParallelOptions { MaxDegreeOfParallelism = decodedCount }, i =>
                        {
                            var entry = decodedBatch[i];
                            try
                            {
                                using (entry.Bitmap)
                                {
                                    var ms = reusableStreams[i];
                                    ms.SetLength(0);
                                    entry.Bitmap.WriteToStream(ms, imageFormat);
                                    encodedOk[i] = ms.Length > 0;
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Warning($"Unable to encode texture {entry.Name} for material {entry.MaterialName}, property {entry.PropertyName}: {ex.Message}");
                            }
                        });
                    }

                    // Step 3 (deterministic order): append to TextureList (spilling to temp blob store when enabled).
                    for (int i = 0; i < decodedCount; i++)
                    {
                        if (!encodedOk[i])
                        {
                            continue;
                        }

                        var stream = reusableStreams[i];
                        var texName = decodedBatch[i].Name;
                        if (_tempBlobStore != null && stream.Length >= DiskSpillTextureByteThreshold)
                        {
                            var (offset, length) = _tempBlobStore.AppendFromMemoryStream(stream);
                            TextureList.Add(new ImportedTexture(_tempBlobStore, offset, length, texName));
                            transientEncodedBytesSinceGc += length;
                        }
                        else
                        {
                            TextureList.Add(new ImportedTexture(stream, texName));
                        }
                        _allocatedTextureNames.Add(texName);
                        if (stream.Capacity > 4 * 1024 * 1024)
                        {
                            stream.Dispose();
                            reusableStreams[i] = new MemoryStream(65536);
                        }
                        else
                        {
                            stream.SetLength(0);
                        }
                    }

                    if (_tempBlobStore != null && transientEncodedBytesSinceGc >= 128L * 1024 * 1024)
                    {
                        transientEncodedBytesSinceGc = 0;
                        SkiaSharp.SKGraphics.PurgeAllCaches();
                        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    }
                }
            }
            finally
            {
                for (int s = 0; s < reusableStreams.Length; s++)
                {
                    reusableStreams[s].Dispose();
                }
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
        }

        private string AllocateOrGetConvertedTextureName(Texture2D m_Texture2D)
        {
            var ext = $".{imageFormat.ToString().ToLower()}";
            if (textureNameDictionary.TryGetValue(m_Texture2D, out var textureName))
            {
                return textureName;
            }

            if (IsTextureNameAllocated(m_Texture2D.m_Name + ext))
            {
                for (int i = 1; ; i++)
                {
                    var name = m_Texture2D.m_Name + $" ({i}){ext}";
                    if (!IsTextureNameAllocated(name))
                    {
                        textureNameDictionary.Add(m_Texture2D, name);
                        return name;
                    }
                }
            }

            var defaultName = m_Texture2D.m_Name + ext;
            textureNameDictionary.Add(m_Texture2D, defaultName);
            return defaultName;
        }

        private static bool TryFindTextureInMaterialScope(Material mat, PPtr<Texture> textureRef, [NotNullWhen(true)] out Texture2D? foundTex)
        {
            foundTex = null;
            var ownerFile = mat.assetsFile;
            if (ownerFile == null || textureRef == null || textureRef.IsNull)
            {
                return false;
            }

            if (textureRef.TryGetAssetsFile(out var targetFile)
                && TryResolveTextureFromFile(targetFile, textureRef.m_PathID, out foundTex))
            {
                return true;
            }

            if (textureRef.m_FileID == 0)
            {
                return TryResolveTextureFromFile(ownerFile, textureRef.m_PathID, out foundTex);
            }

            if (textureRef.m_FileID > 0
                && ownerFile.m_Externals != null
                && textureRef.m_FileID - 1 < ownerFile.m_Externals.Count)
            {
                var external = ownerFile.m_Externals[textureRef.m_FileID - 1];
                var files = ownerFile.assetsManager?.assetsFileList;
                if (files != null)
                {
                    for (int i = 0; i < files.Count; i++)
                    {
                        var sf = files[i];
                        if (sf == null || !IsMatchingExternalFile(sf, external))
                        {
                            continue;
                        }

                        if (TryResolveTextureFromFile(sf, textureRef.m_PathID, out var extTex))
                        {
                            foundTex = extTex;
                            Logger.Info($"Found texture '{extTex.m_Name}' in external file '{sf.fileName}'.");
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static bool TryResolveTextureFromFile(SerializedFile sourceFile, long pathId, [NotNullWhen(true)] out Texture2D? foundTex)
        {
            foundTex = null;
            if (sourceFile == null)
            {
                return false;
            }

            if (sourceFile.TryGetObject(pathId, out var existing) && existing is Texture2D existingTex)
            {
                foundTex = existingTex;
                return true;
            }

            var handle = sourceFile.assetsManager?.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(sourceFile, pathId));
            if (handle != null && sourceFile.assetsManager != null && sourceFile.assetsManager.ResolveHandle(handle) is Texture2D resolvedTex)
            {
                foundTex = resolvedTex;
                return true;
            }

            return false;
        }

        private static bool IsMatchingExternalFile(SerializedFile candidate, FileIdentifier external)
        {
            if (candidate == null || external == null)
            {
                return false;
            }

            var extFile = Path.GetFileName(external.fileName);
            var extPathFile = Path.GetFileName(external.pathName);
            var candFile = Path.GetFileName(candidate.fileName);
            var candOrig = Path.GetFileName(candidate.originalPath);

            if (!string.IsNullOrEmpty(extFile))
            {
                if (string.Equals(candFile, extFile, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candOrig, extFile, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(extPathFile))
            {
                if (string.Equals(candFile, extPathFile, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candOrig, extPathFile, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static int GetTextureDestination(string propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return -1;
            }

            // 1. Explicit non-diffuse / mask / highlight / scroll / matcap exclusions MUST be checked first
            // so e.g. _MaskTexture, _EmissionMask, or _BaseEyeHighlightMap never masquerade as diffuse or emissive maps.
            switch (propertyName)
            {
                case "_MaskTexture":
                case "_MaskMap":
                case "_Mask":
                case "_PaletteMap":
                case "_paletteMap":
                case "_SectionMap":
                case "_WeatheringMask":
                case "_EmissionMask":
                case "_DetailAlbedoMap":
                case "_DetailMap":
                case "_DetailMask":
                    return 7;
                case "_MatcapMap":
                case "_Matcap":
                case "_MatcapTex":
                case "_MatcapMaskMap":
                case "_WetTexture":
                case "_BaseEyeHighlightMap":
                case "_BaseEyeHighlightMapBackup":
                case "_BaseEyePupilMap":
                case "_BaseEyePupilMapBackup":
                case "_UVScrollTexture1":
                case "_UVScrollTexture2":
                    return -1;
            }

            switch (propertyName)
            {
                case "_BaseMap":
                case "_MainTex":
                case "_MainTexture":
                case "_Main_Tex":
                case "_Main_Texture":
                case "_Base_MainTex":
                case "_BaseColorMap":
                case "_BASE_COLOR_MAP":
                case "_Base_Color_Map":
                case "_BaseColorMap0":
                case "_BaseColorTexture":
                case "_BaseColorTex":
                case "_BaseTex":
                case "_BaseTexture":
                case "_Base_Texture":
                case "_UnlitColorMap":
                case "_Albedo":
                case "_AlbedoMap":
                case "_Albedo_Map":
                case "_AlbedoTex":
                case "_AlbedoTexture":
                case "_Diffuse":
                case "_DiffuseMap":
                case "_Diffuse_Map":
                case "_DiffuseTex":
                case "_DiffuseTexture":
                case "_ColorMap":
                case "_Color_Map":
                case "_ColorTex":
                case "_ColorTexture":
                case "_Color_Texture":
                case "_Tex_Color":
                case "_FaceTex":
                case "_BaseEyeIrisMap":
                case "_EyeIrisMap":
                case "_IrisMap":
                case "_IrisTex":
                case "_EyeTex":
                case "_EyeMap":
                case "_BaseEyeWhiteMap":
                case "_LeafTex":
                case "_LeavesMap":
                case "_LeavesTex":
                case "_FoliageMap":
                case "_FoliageTex":
                case "_BarkTex":
                case "_Layer0Albedo":
                case "_Splat0":
                case "_Splat1Albedo":
                case "_Texture":
                case "_Tex":
                    return 0;
                case "_BumpMap":
                case "_BumpMap2":
                case "_BumpMap3":
                case "_Bump":
                case "_NormalMap":
                case "_NormalMap0":
                case "_NormalMap2":
                case "_Normal0":
                case "_DetailNormalMap":
                case "_RockDetailNormal":
                case "_WaterNormalMap":
                case "_WaveNormalMap":
                case "_Tex_NormalMap":
                case "_Base_Normal":
                case "_NormalTex":
                case "_NormalTex2":
                case "_NORMAL_TEX":
                case "_normalTexture":
                case "_Normal":
                case "_normal":
                case "_BumpTex":
                case "_BumpTex2":
                case "_NrmMap":
                case "_NrmTex":
                case "_Nrm":
                    return 1;
                case "_SpecGlossMap":
                case "_SpecularMap":
                    return 2;
                case "_MetallicGlossMap":
                case "_MetallicMap":
                case "_Metal":
                case "_metal":
                    return 3;
                case "_EmissionMap":
                case "_EmissiveMap":
                case "_EmissiveColorMap":
                case "_Emissive_Tex":
                case "_EmissiveTex":
                case "_EmissionTex":
                case "_Emission2ndMap":
                case "_GlowMap":
                case "_GlowTex":
                case "_Emission":
                case "_emission":
                    return 4;
                case "_OcclusionMap":
                case "_AOMap":
                case "_AO":
                case "_ao":
                    return 5;
                case "_ParallaxMap":
                case "_HeightMap":
                case "_DispMap":
                case "_DisplacementMap":
                    return 6;
                case "_RoughnessMap":
                case "_SmoothnessMap":
                case "_GlossMap":
                    return 8;
                case "_AlphaMap":
                case "_AlphaMask":
                case "_ClippingMask":
                case "_OpacityMap":
                case "_OpacityTex":
                case "_TransparencyMap":
                    return 9;
            }

            if (propertyName.IndexOf("Highlight", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Pupil", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Backup", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Matcap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("UVScroll", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("WetTexture", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return -1;
            }

            if (propertyName.IndexOf("ColorA_", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("_Tex_Color", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 0;
            }

            if (propertyName.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("_Nrm", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("NrmMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("NrmTex", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 1;
            }
            if (propertyName.IndexOf("Mask", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Detail", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 7;
            }
            if (propertyName.IndexOf("Spec", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 2;
            }
            if (propertyName.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 3;
            }
            if (propertyName.IndexOf("Emission", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Emissive", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("GlowMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("GlowTex", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 4;
            }
            if (propertyName.IndexOf("Occlusion", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.Equals("_ao", StringComparison.OrdinalIgnoreCase)
                || propertyName.IndexOf("_ao_", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("AOMap", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 5;
            }
            if (propertyName.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Parallax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 6;
            }
            if (propertyName.IndexOf("Rough", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Smooth", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Gloss", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 8;
            }
            if (propertyName.IndexOf("Albedo", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("BaseColor", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Base_Color", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("BaseMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("BaseTex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("MainTex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Main_Tex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("MainTexture", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("ColorTex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Color_Tex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Diffuse", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("FaceTex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("EyeIris", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("IrisMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("IrisTex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("EyeTex", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("EyeMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("EyeWhite", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 0;
            }
            if (propertyName.IndexOf("Alpha", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Opacity", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Transparen", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 9;
            }

            return -1;
        }

        public static int GetDiffuseSlotPriority(string propertyName)
        {
            return propertyName switch
            {
                "_BaseMap" => 1,
                "_MainTex" => 2,
                "_MainTexture" => 3,
                "_Main_Tex" => 4,
                "_Main_Texture" => 4,
                "_Base_MainTex" => 5,
                "_BaseColorMap" => 5,
                "_BASE_COLOR_MAP" => 5,
                "_Base_Color_Map" => 5,
                "_BaseColorMap0" => 6,
                "_BaseColorTexture" => 6,
                "_BaseColorTex" => 7,
                "_BaseTex" => 8,
                "_BaseTexture" => 9,
                "_Base_Texture" => 10,
                "_UnlitColorMap" => 10,
                "_Albedo" => 11,
                "_AlbedoMap" => 12,
                "_Albedo_Map" => 12,
                "_AlbedoTex" => 13,
                "_AlbedoTexture" => 14,
                "_Diffuse" => 15,
                "_DiffuseMap" => 16,
                "_Diffuse_Map" => 16,
                "_DiffuseTex" => 17,
                "_DiffuseTexture" => 18,
                "_ColorMap" => 19,
                "_Color_Map" => 19,
                "_ColorTex" => 20,
                "_ColorTexture" => 21,
                "_Color_Texture" => 22,
                "_Tex_Color" => 22,
                "_FaceTex" => 23,
                "_BaseEyeIrisMap" => 24,
                "_EyeIrisMap" => 25,
                "_IrisMap" => 26,
                "_IrisTex" => 27,
                "_EyeTex" => 28,
                "_EyeMap" => 29,
                "_BaseEyeWhiteMap" => 30,
                "_LeafTex" => 30,
                "_LeavesMap" => 30,
                "_LeavesTex" => 30,
                "_FoliageMap" => 30,
                "_FoliageTex" => 30,
                "_BarkTex" => 30,
                "_Layer0Albedo" => 30,
                "_Splat0" => 30,
                "_Splat1Albedo" => 30,
                "_Texture" => 31,
                "_Tex" => 32,
                _ => 50
            };
        }

        private static bool IsLikelyAuxiliaryTextureProperty(string propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName)
                || ShaderPropertyMetadata.IsGeneratedInternalPropertyName(propertyName))
            {
                return true;
            }

            // Never run short substring checks on random hex Shader Graph GUID names (e.g. Texture2D_125fd48c...)
            if (ShaderPropertyMetadata.IsShaderGraphGuidPropertyName(propertyName))
            {
                return false;
            }

            return propertyName.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Lut", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Matcap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Mask", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Palette", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("SectionMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Wind", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Weathering", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("WetTexture", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Highlight", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Pupil", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Backup", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("UVScroll", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Shade", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Cube", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Refl", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Noise", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Dissolve", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Flow", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Distort", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Rim", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Fresnel", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("PBR", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("ORM", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("ARM", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Sdf", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Env", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("LightMap", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Gradient", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Splat", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Nrm", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Parallax", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Disp", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("DuDv", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Foam", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Caustic", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Wave", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Ripple", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Refract", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Depth", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Opaque", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Curvature", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Thickness", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Cavity", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Emission", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Emissive", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.IndexOf("Occlusion", StringComparison.OrdinalIgnoreCase) >= 0
                || propertyName.Equals("_ao", StringComparison.OrdinalIgnoreCase);
        }

    }
}
