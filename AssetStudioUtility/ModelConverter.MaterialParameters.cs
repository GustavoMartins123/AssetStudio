using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio;

public partial class ModelConverter
{
    private readonly record struct ColorSettings(
        bool HasBaseColor, Color? Emission, Color? HdrpEmission, Color? HdrpLdrEmission, Color? CustomEmission, Color? Glow);

    private readonly record struct NumericSettings(
        bool AlphaClip, float? StandardMode, float? UrpSurface, float? HdrpSurfaceType,
        float? UrpBlend, float? SrcBlend, float? DstBlend, float? ZWrite, float? Ior,
        float? Opacity, float? AlphaClipping, float? EmissionToggle, float? EmissionIntensity);

    private static class MaterialParameters
    {
        internal static ColorSettings ApplyColors(MaterialInputs input, ImportedMaterial target)
        {
            bool hasExplicitBaseColor = false;
            Color? rawEmissionColor = null;
            Color? rawHdrpEmissiveColor = null;
            Color? rawHdrpEmissiveColorLdr = null;
            Color? rawCustomEmissiveColor = null;
            Color? rawGlowColor = null;

            foreach (var col in input.Colors)
            {
                if (col.Key.Equals("_SColor", StringComparison.OrdinalIgnoreCase))
                {
                    target.Ambient = col.Value;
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
                    target.Specular = col.Value;
                }
                else if (col.Key.Equals("_ReflectColor", StringComparison.OrdinalIgnoreCase))
                {
                    target.Reflection = col.Value;
                }
            }

            // Resolve primary Diffuse/BaseColor: prefer shader-declared [MainColor] / Shader Graph Albedo color
            // (e.g. Color_<hex> "ALBEDO COLOR") over stale undeclared _Color left in m_SavedProperties.
            if (input.Metadata != null && input.Metadata.HasDeclaredProperties)
            {
                var declaredMainColor = input.Metadata.DeclaredMainColorProperty;
                if (!string.IsNullOrWhiteSpace(declaredMainColor))
                {
                    if (TryGetEffectiveColor(input.Colors, declaredMainColor, out var declaredCol))
                    {
                        target.Diffuse = declaredCol;
                        hasExplicitBaseColor = true;
                    }
                    else if (!input.Metadata.ContainsDeclaredProperty("_BaseColor")
                        && !input.Metadata.ContainsDeclaredProperty("_Color")
                        && input.Metadata.DeclaredMainColorDescriptor?.DefaultColor is Color defCol)
                    {
                        target.Diffuse = defCol;
                        hasExplicitBaseColor = true;
                    }
                }

                if (!hasExplicitBaseColor)
                {
                    if (input.Metadata.ContainsDeclaredProperty("_BaseColor") && TryGetEffectiveColor(input.Colors, "_BaseColor", out var bc))
                    {
                        target.Diffuse = bc;
                        hasExplicitBaseColor = true;
                    }
                    else if (input.Metadata.ContainsDeclaredProperty("_Color") && TryGetEffectiveColor(input.Colors, "_Color", out var c))
                    {
                        target.Diffuse = c;
                        hasExplicitBaseColor = true;
                    }
                }
            }

            if (!hasExplicitBaseColor)
            {
                if (TryGetEffectiveColor(input.Colors, "_BaseColor", out var baseCol))
                {
                    target.Diffuse = baseCol;
                    hasExplicitBaseColor = true;
                }
                else if (TryGetEffectiveColor(input.Colors, "_Color", out var col))
                {
                    target.Diffuse = col;
                    hasExplicitBaseColor = true;
                }
                else if (TryGetFirstEffectiveColor(input.Colors, out var customBaseCol,
                    "_AlbedoColor", "_UnlitColor", "_DiffuseColor", "_Diffuse_Color",
                    "_MainDiffuse", "_MainCol", "_Base_Custom_Color", "_MainTextureColor",
                    "_ColorMainTexture", "_AlbedoTint"))
                {
                    target.Diffuse = customBaseCol;
                    hasExplicitBaseColor = true;
                }
            }

            return new ColorSettings(hasExplicitBaseColor, rawEmissionColor, rawHdrpEmissiveColor,
                rawHdrpEmissiveColorLdr, rawCustomEmissiveColor, rawGlowColor);
        }

        internal static NumericSettings ApplyNumbers(MaterialInputs input, ImportedMaterial target)
        {
            bool alphaClipEnabled = false;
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

            foreach (var flt in input.Numbers)
            {
                if (flt.Key.Equals("_Shininess", StringComparison.OrdinalIgnoreCase))
                {
                    target.Shininess = flt.Value;
                }
                else if (flt.Key.Equals("_Transparency", StringComparison.OrdinalIgnoreCase))
                {
                    target.Transparency = flt.Value;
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
                    target.OcclusionStrength = flt.Value;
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
                target.Metallic = explicitMetallicPrimary ?? explicitMetallicAlias;
            }
            if (explicitSmoothnessPrimary.HasValue || explicitSmoothnessAlias.HasValue)
            {
                target.Smoothness = explicitSmoothnessPrimary ?? explicitSmoothnessAlias;
            }
            if (explicitRoughnessPrimary.HasValue || explicitRoughnessAlias.HasValue)
            {
                target.Roughness = explicitRoughnessPrimary ?? explicitRoughnessAlias;
            }
            if (explicitCutoffPrimary.HasValue || explicitCutoffAlias.HasValue)
            {
                target.AlphaCutoff = explicitCutoffPrimary ?? explicitCutoffAlias;
            }
            if (explicitNormalScalePrimary.HasValue || explicitNormalScaleAlias.HasValue)
            {
                target.BumpScale = explicitNormalScalePrimary ?? explicitNormalScaleAlias;
            }

            // Resolve AlphaClip toggles safely: some FX shaders serialize _AlphaClip=0.50 as a threshold
            // alongside _UseAlphaClip=0.00 as the enable toggle.
            if (useAlphaClipFloat.HasValue)
            {
                if (useAlphaClipFloat.Value >= 0.5f)
                {
                    alphaClipEnabled = true;
                    if (!target.AlphaCutoff.HasValue && alphaClipFloat.HasValue && alphaClipFloat.Value > 0f && alphaClipFloat.Value < 1f)
                    {
                        target.AlphaCutoff = alphaClipFloat.Value;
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
                input.Metadata,
                cullFloat,
                cullModeFloat,
                cullUnderscoreModeFloat,
                cullingModeFloat,
                cullModeForwardFloat,
                renderFaceFloat,
                doubleSidedEnableFloat);
            if (resolvedDoubleSidedFromFloats || input.Keywords.Contains("_DOUBLESIDED_ON"))
            {
                target.DoubleSided = true;
            }

            return new NumericSettings(alphaClipEnabled, standardMode, urpSurface, hdrpSurfaceType,
                urpBlend, srcBlend, dstBlend, zWrite, explicitIor, explicitOpacity,
                alphaClippingFloat, explicitEmissionToggle, explicitEmissionIntensity);
        }

        internal static bool ApplyEmission(MaterialInputs input, ImportedMaterial target,
            in ColorSettings colors, in NumericSettings numbers)
        {
            bool hasEmissiveTexture = target.Textures.Any(static t => t.Dest == 4);
            bool isHdrpMaterial = IsHdrpLikeMaterial(
                input.ShaderName,
                input.Numbers,
                input.Colors,
                input.Tags,
                input.Keywords);
            bool isTextMeshProShader = !string.IsNullOrWhiteSpace(input.ShaderName)
                && input.ShaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase);
            bool emissionEnabled = ShouldApplyMaterialEmission(
                input.ShaderName,
                input.Keywords,
                input.Numbers,
                input.Tags,
                hasEmissiveTexture,
                numbers.EmissionToggle);
            bool allowGlowColor = !isTextMeshProShader || input.Keywords.Contains("GLOW_ON");
            Color? effectiveGlowColor = allowGlowColor ? colors.Glow : null;
            Color? rawEmissiveColor = isHdrpMaterial
                ? (colors.HdrpEmission ?? colors.HdrpLdrEmission ?? colors.Emission ?? colors.CustomEmission ?? effectiveGlowColor)
                : (colors.Emission ?? colors.HdrpEmission ?? colors.CustomEmission ?? effectiveGlowColor ?? colors.HdrpLdrEmission);

            // In HDRP (even when input.ShaderName is unresolved / "Unnamed_Shader_..." in Lazy Mode),
            // Unity serializes legacy _EmissionColor = (1,1,1,1) alongside the real HDRP _EmissiveColor = (0,0,0,1).
            // When _EmissiveColor is explicitly black (or _UseEmissiveIntensity >= 0.5 and _EmissiveIntensity <= 0),
            // never fall back to legacy _EmissionColor = (1,1,1,1).
            if (emissionEnabled && isHdrpMaterial && colors.HdrpEmission.HasValue)
            {
                var hdrpEm = colors.HdrpEmission.Value;
                bool hdrpIntensityZero = input.Numbers.TryGetValue("_UseEmissiveIntensity", out var useEmInt)
                    && useEmInt >= 0.5f
                    && input.Numbers.TryGetValue("_EmissiveIntensity", out var emInt)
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
                if (numbers.EmissionIntensity.HasValue && float.IsFinite(numbers.EmissionIntensity.Value) && numbers.EmissionIntensity.Value > 0f)
                {
                    float scale = Math.Clamp(numbers.EmissionIntensity.Value, 0f, 10f);
                    emCol = new Color(emCol.R * scale, emCol.G * scale, emCol.B * scale, emCol.A);
                }
                else if (isHdrpMaterial
                    && !colors.HdrpEmission.HasValue
                    && colors.HdrpLdrEmission.HasValue
                    && input.Numbers.TryGetValue("_EmissiveIntensity", out var ldrInt)
                    && float.IsFinite(ldrInt)
                    && ldrInt > 0f)
                {
                    float scale = Math.Clamp(ldrInt, 0f, 10f);
                    emCol = new Color(emCol.R * scale, emCol.G * scale, emCol.B * scale, emCol.A);
                }
                target.Emissive = emCol;
            }
            return emissionEnabled;
        }
    }
}
