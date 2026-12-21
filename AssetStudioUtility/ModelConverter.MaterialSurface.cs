using System;

namespace AssetStudio;

public partial class ModelConverter
{
    private enum MaterialFamily { Surface, Invisible, Sky, Water, Refractive, Toon }

    private readonly record struct SurfaceSettings(
        int? Queue, string? RenderType, bool Additive, bool Effect, bool Unlit, bool OpaqueOverride);

    private static class MaterialSurface
    {
        internal static MaterialFamily Classify(MaterialInputs input, MaterialTextureBindings textures)
        {
            if (input.Inspection.WritesNoColor || IsInvisibleShaderName(input.ShaderName))
                return MaterialFamily.Invisible;
            if (IsSkyShaderName(input.ShaderName))
                return MaterialFamily.Sky;
            if (IsWaterShaderName(input.ShaderName)
                || (!textures.HasDiffuse && (HasWaterSpecificMaterialProperties(input.Colors, input.Numbers, input.TextureSlots)
                    || (textures.HasMultipleNormals && !textures.HasSpecularOrMetallic))))
                return MaterialFamily.Water;
            if (IsRefractiveOrGlassShaderName(input.ShaderName)
                || (!textures.HasDiffuse && textures.HasNormal && HasRefractionSpecificMaterialProperties(input.Numbers, input.Colors)))
                return MaterialFamily.Refractive;
            return IsToonOrStylizedShader(input.ShaderName, input.Colors, input.TextureSlots)
                ? MaterialFamily.Toon : MaterialFamily.Surface;
        }

        internal static SurfaceSettings ApplyMode(MaterialInputs input, ImportedMaterial target,
            in NumericSettings numbers, MaterialFamily family, bool hasFoliageLeafSlot)
        {
            // Resolve effective render queue, RenderType, blend state, and alpha/surface mode.
            input.Tags.TryGetValue("RenderType", out var renderTypeTag);
            input.Tags.TryGetValue("Queue", out var queueTag);
            int? effectiveQueue = input.RenderQueue > 0 ? input.RenderQueue : TryParseUnityRenderQueueTag(queueTag);

            bool isAdditiveBlend =
                (numbers.UrpBlend.HasValue && MathF.Abs(numbers.UrpBlend.Value - 2f) < 0.25f && (numbers.UrpSurface ?? 0f) >= 0.5f)
                || (numbers.DstBlend.HasValue && MathF.Abs(numbers.DstBlend.Value - 1f) < 0.25f
                    && (!numbers.SrcBlend.HasValue || MathF.Abs(numbers.SrcBlend.Value - 1f) < 0.25f || MathF.Abs(numbers.SrcBlend.Value - 5f) < 0.25f))
                || input.Inspection.ForwardPassIsAdditive
                || ContainsShaderToken(input.ShaderName, "additive");

            bool isAlphaBlendFromFloats =
                numbers.DstBlend.HasValue
                && numbers.DstBlend.Value >= 0.5f
                && !(numbers.SrcBlend.HasValue && MathF.Abs(numbers.SrcBlend.Value - 1f) < 0.25f && numbers.DstBlend.Value < 0.5f);

            bool isEffectShader = family != MaterialFamily.Invisible && family != MaterialFamily.Water && family != MaterialFamily.Refractive && family != MaterialFamily.Sky
                && IsEffectShaderName(input.ShaderName);
            bool isUnlitShader = family != MaterialFamily.Invisible && family != MaterialFamily.Water && family != MaterialFamily.Refractive
                && (IsUnlitShaderName(input.ShaderName)
                    || (family == MaterialFamily.Sky)
                    || isAdditiveBlend
                    || (isEffectShader && !IsExplicitlyLitShaderName(input.ShaderName)));

            bool isBuiltInStandardShader =
                ShaderConversionClassifier.IsStandardBuiltInPbrShader(input.ShaderName)
                || ShaderConversionClassifier.IsStandardSpecularShader(input.ShaderName);
            bool isNonStandardModeShader =
                ShaderConversionClassifier.IsUrpShader(input.ShaderName)
                || ShaderConversionClassifier.IsHdrpShader(input.ShaderName)
                || IsRealToonShaderName(input.ShaderName)
                || ShaderConversionClassifier.IsBuiltInUnlitShader(input.ShaderName)
                || ShaderConversionClassifier.IsShaderGraphShader(input.ShaderName)
                || isUnlitShader;

            bool isExplicitCutout =
                numbers.AlphaClip
                || input.Keywords.Contains("_ALPHATEST_ON")
                || input.Keywords.Contains("_ALPHA_CLIP")
                || input.Keywords.Contains("_MK_ALPHA_CLIPPING")
                || input.Keywords.Contains("_CUTOUT_TOGGLE_ON")
                || input.Keywords.Contains("_IS_CLIPPING_MODE")
                || input.Keywords.Contains("_IS_CLIPPING_TRANSMODE")
                || input.Keywords.Contains("UNITY_UI_ALPHACLIP")
                || IsTransparentCutoutRenderType(renderTypeTag)
                || ContainsShaderToken(input.ShaderName, "cutout")
                || ContainsShaderToken(input.ShaderName, "alphatest")
                || (hasFoliageLeafSlot && !(numbers.AlphaClipping.HasValue && numbers.AlphaClipping.Value < 0.5f));

            // When a URP or Shader Graph material serializes both URP _Surface=0 and a stale HDRP _SurfaceType=1,
            // honor URP _Surface rather than misclassifying opaque/cutout vegetation as transparent.
            bool effectiveHdrpTransparent =
                numbers.HdrpSurfaceType.HasValue
                && numbers.HdrpSurfaceType.Value >= 0.5f
                && !(numbers.UrpSurface.HasValue && numbers.UrpSurface.Value < 0.5f && !ShaderConversionClassifier.IsHdrpShader(input.ShaderName));

            bool hasModernTransparentOrCutoutIndicator =
                isExplicitCutout
                || (numbers.UrpSurface.HasValue && numbers.UrpSurface.Value >= 0.5f)
                || effectiveHdrpTransparent
                || input.Keywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                || input.Keywords.Contains("_ALPHABLEND_ON")
                || input.Keywords.Contains("_ALPHAPREMULTIPLY_ON")
                || isAdditiveBlend
                || isAlphaBlendFromFloats
                || input.Inspection.ForwardPassIsAlphaBlend
                || IsTransparentRenderType(renderTypeTag)
                || (effectiveQueue.HasValue && effectiveQueue.Value >= 2450)
                || IsTransparentShaderName(input.ShaderName);

            bool honorStandardMode = numbers.StandardMode.HasValue
                && (isBuiltInStandardShader
                    || (!isNonStandardModeShader
                        && !(numbers.StandardMode.Value < 0.5f && hasModernTransparentOrCutoutIndicator)));

            if (honorStandardMode)
            {
                target.SurfaceMode = numbers.StandardMode!.Value;
            }

            bool explicitlyOpaqueOverride =
                (honorStandardMode && numbers.StandardMode!.Value < 0.5f && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450))
                || (numbers.UrpSurface.HasValue && numbers.UrpSurface.Value < 0.5f && !isExplicitCutout && !IsTransparentRenderType(renderTypeTag) && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450))
                || (numbers.HdrpSurfaceType.HasValue && numbers.HdrpSurfaceType.Value < 0.5f && !isExplicitCutout && !IsTransparentRenderType(renderTypeTag) && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450));

            if (!target.SurfaceMode.HasValue)
            {
                bool isTransparentSurface =
                    (numbers.UrpSurface.HasValue && numbers.UrpSurface.Value >= 0.5f)
                    || effectiveHdrpTransparent
                    || input.Keywords.Contains("_SURFACE_TYPE_TRANSPARENT")
                    || input.Keywords.Contains("_ALPHABLEND_ON")
                    || input.Keywords.Contains("_ALPHAPREMULTIPLY_ON")
                    || isAdditiveBlend
                    || (!explicitlyOpaqueOverride && isAlphaBlendFromFloats)
                    || input.Inspection.ForwardPassIsAlphaBlend
                    || IsTransparentRenderType(renderTypeTag)
                    || (!explicitlyOpaqueOverride && !isExplicitCutout && IsTransparentShaderName(input.ShaderName));

                if (isExplicitCutout && (IsTransparentCutoutRenderType(renderTypeTag) || !isTransparentSurface))
                {
                    target.SurfaceMode = 1f;
                }
                else if (isTransparentSurface)
                {
                    target.SurfaceMode = 3f;
                }
                else if (effectiveQueue.HasValue && effectiveQueue.Value >= 2450 && effectiveQueue.Value < 2900)
                {
                    target.SurfaceMode = 1f;
                }
                else if ((effectiveQueue.HasValue && effectiveQueue.Value >= 2900)
                    || (!explicitlyOpaqueOverride && isEffectShader)
                    || ((numbers.ZWrite.HasValue && numbers.ZWrite.Value <= 0.5f || input.Inspection.ForwardPassZWriteOff) && (isEffectShader || isAdditiveBlend)))
                {
                    target.SurfaceMode = 3f;
                }
                else if (explicitlyOpaqueOverride
                    || (string.Equals(renderTypeTag, "Opaque", StringComparison.OrdinalIgnoreCase)
                        && (!effectiveQueue.HasValue || effectiveQueue.Value < 2450)))
                {
                    target.SurfaceMode = 0f;
                }
            }

            if (hasFoliageLeafSlot)
            {
                target.DoubleSided = true;
            }

            return new SurfaceSettings(effectiveQueue, renderTypeTag, isAdditiveBlend,
                isEffectShader, isUnlitShader, explicitlyOpaqueOverride);
        }

        private static void ApplyTransmission(MaterialInputs input, ImportedMaterial target,
            in NumericSettings numbers, bool hasExplicitBaseColor, bool isWaterShader)
        {
            target.IsUnlit = false;

            // Resolve authentic water/glass tint from shader color properties.
            bool hasShallow = TryGetEffectiveColor(input.Colors, "_ShallowColor", out var shallowColor)
                || TryGetEffectiveColor(input.Colors, "_WaterShallowColor", out shallowColor);
            bool hasDeep = TryGetEffectiveColor(input.Colors, "_DeepColor", out var deepColor)
                || TryGetEffectiveColor(input.Colors, "_WaterDeepColor", out deepColor);

            if (hasShallow && hasDeep)
            {
                target.Diffuse = new Color(
                    deepColor.R * 0.55f + shallowColor.R * 0.45f,
                    deepColor.G * 0.55f + shallowColor.G * 0.45f,
                    deepColor.B * 0.55f + shallowColor.B * 0.45f,
                    Math.Clamp(deepColor.A * 0.55f + shallowColor.A * 0.45f, 0f, 1f));
            }
            else if (TryGetFirstEffectiveColor(input.Colors, out var waterColor,
                "_WaterColor", "_BaseWaterColor", "_SurfaceColor", "_RefractionColor",
                "_AbsorptionColor", "_ShallowColor", "_DeepColor", "_TintColor", "_Tint", "_MainColor"))
            {
                if (!hasExplicitBaseColor)
                {
                    target.Diffuse = waterColor;
                }
            }
            else if (!hasExplicitBaseColor)
            {
                target.Diffuse = isWaterShader
                    ? new Color(0.14f, 0.42f, 0.52f, 1.0f)
                    : new Color(0.90f, 0.96f, 0.98f, 1.0f);
            }

            if (!target.Roughness.HasValue && !target.Smoothness.HasValue)
            {
                target.Roughness = isWaterShader ? 0.08f : 0.05f;
            }
            if (!target.Metallic.HasValue)
            {
                target.Metallic = 0f;
            }

            float ior = numbers.Ior.HasValue && float.IsFinite(numbers.Ior.Value)
                ? Math.Clamp(numbers.Ior.Value, 1.0f, 3.0f)
                : (isWaterShader ? 1.333f : 1.5f);
            target.Ior = ior;

            float baseTransmission = isWaterShader ? 0.78f : 0.85f;
            if (numbers.Opacity.HasValue && float.IsFinite(numbers.Opacity.Value) && numbers.Opacity.Value >= 0f && numbers.Opacity.Value <= 1f)
            {
                baseTransmission = Math.Clamp(1f - numbers.Opacity.Value * 0.65f, 0.25f, 0.92f);
            }

            bool isExplicitAlphaTranslucent = target.Diffuse.A < 0.95f && target.SurfaceMode.HasValue && target.SurfaceMode.Value >= 2f;
            if (isExplicitAlphaTranslucent)
            {
                target.TransmissionFactor = Math.Min(baseTransmission, 0.55f);
            }
            else
            {
                target.TransmissionFactor = baseTransmission;
                // Standard glTF 2.0 KHR_materials_transmission uses OPAQUE alphaMode when base alpha is 1.0.
                if (!target.SurfaceMode.HasValue || target.SurfaceMode.Value >= 2f)
                {
                    target.SurfaceMode = 0f;
                }
            }
        }

        private static void ApplyOpacity(ImportedMaterial target, float? explicitOpacity)
        {
            if (explicitOpacity.HasValue && float.IsFinite(explicitOpacity.Value) && explicitOpacity.Value >= 0f && explicitOpacity.Value < 1f)
            {
                target.Diffuse = new Color(target.Diffuse.R, target.Diffuse.G, target.Diffuse.B, Math.Clamp(target.Diffuse.A * explicitOpacity.Value, 0f, 1f));
            }
        }

        internal static string ApplyShading(MaterialInputs input, ImportedMaterial target,
            in NumericSettings numbers, MaterialFamily family, in SurfaceSettings surface,
            bool hasExplicitBaseColor, bool hasExplicitDiffuseTexture)
        {
            string classification;
            if (family == MaterialFamily.Invisible)
                return "Invisible";

            if (family is MaterialFamily.Water or MaterialFamily.Refractive)
            {
                bool water = family == MaterialFamily.Water;
                ApplyTransmission(input, target, numbers, hasExplicitBaseColor, water);
                return water ? "Water" : "Refractive";
            }

            if (family == MaterialFamily.Sky)
            {
                classification = "Sky";
                target.IsUnlit = true;
                if (!hasExplicitBaseColor
                    && TryGetFirstEffectiveColor(input.Colors, out var skyColor,
                        "_SkyTint", "_SkyColor", "_Tint", "_TintColor", "_TopColor", "_ZenithColor", "_HorizonColor"))
                {
                    target.Diffuse = skyColor;
                }
                if (!target.SurfaceMode.HasValue)
                {
                    target.SurfaceMode = 0f;
                }
            }
            else if (surface.Unlit || surface.Additive || surface.Effect)
            {
                classification = surface.Additive ? "Additive" : (surface.Effect ? "Effect" : "Unlit");
                target.IsUnlit = surface.Unlit;

                if (!hasExplicitBaseColor
                    && TryGetFirstEffectiveColor(input.Colors, out var fxColor,
                        "_TintColor", "_Tint", "_MainColor", "_EffectColor", "_GlowColor", "_FogColor", "_CloudColor", "_EmissionColor"))
                {
                    target.Diffuse = fxColor;
                }

                ApplyOpacity(target, numbers.Opacity);

                if (surface.Additive || (surface.Effect && !surface.OpaqueOverride))
                {
                    if (!target.SurfaceMode.HasValue || target.SurfaceMode.Value < 0.5f)
                    {
                        target.SurfaceMode = 3f;
                    }

                    // Untextured additive/fog/effect planes with alpha=1 would render as opaque slabs in glTF viewers;
                    // apply a soft translucent alpha fallback so they remain visually inspectable without obscuring the scene.
                    if (!hasExplicitDiffuseTexture && target.Diffuse.A >= 0.95f && target.Transparency <= 1e-3f)
                    {
                        target.Diffuse = new Color(target.Diffuse.R, target.Diffuse.G, target.Diffuse.B, 0.35f);
                    }
                }
            }
            else
            {
                if (!hasExplicitBaseColor
                    && TryGetFirstEffectiveColor(input.Colors, out var fallbackColor,
                        "_MainColor", "_TintColor", "_Tint", "_1st_ShadeColor", "_ShadeColor"))
                {
                    target.Diffuse = fallbackColor;
                }

                ApplyOpacity(target, numbers.Opacity);

                classification = target.SurfaceMode.HasValue && (int)MathF.Round(target.SurfaceMode.Value) == 1
                    ? "Cutout"
                    : ((target.SurfaceMode.HasValue && target.SurfaceMode.Value >= 2f) || target.Transparency > 1e-3f || target.Diffuse.A < 0.999f
                        ? "Transparent"
                        : ((family == MaterialFamily.Toon) ? "Toon" : "Standard"));
            }

            return classification;
        }
    }
}
