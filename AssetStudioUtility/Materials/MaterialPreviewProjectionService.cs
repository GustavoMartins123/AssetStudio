#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    /// <summary>
    /// Texture sampling, color-space, normal-map swizzle, and HDR preview hints derived from an
    /// <see cref="IntermediateMaterialDocument"/>.
    /// </summary>
    public sealed class MaterialPreviewTextureHint
    {
        public string PropertyName { get; init; } = string.Empty;
        public string? MappedSlot { get; init; }
        public string TextureName { get; init; } = string.Empty;
        public MaterialTextureKind TextureKind { get; init; } = MaterialTextureKind.Unknown;
        public string ColorSpaceLabel { get; init; } = "sRGB";
        public bool IsLinear { get; init; }
        public bool IsSrgb { get; init; }
        public bool IsHdr { get; init; }
        public bool IsNormalMap { get; init; }
        public string SwizzleHint { get; init; } = "None";
        public string HdrExposureHint { get; init; } = "None";
        public int MipCount { get; init; }
        public MaterialFidelityLevel Fidelity { get; init; } = MaterialFidelityLevel.Unsupported;
    }

    /// <summary>
    /// Lightweight, UI-agnostic preview projection of an <see cref="IntermediateMaterialDocument"/>
    /// suitable for viewport rendering, inspector panels, and export diagnostics.
    /// </summary>
    public sealed class MaterialPreviewDescriptor
    {
        public string MaterialName { get; init; } = string.Empty;
        public string ShaderName { get; init; } = string.Empty;
        public string ShaderSubFamily { get; init; } = string.Empty;
        public MaterialPipelineProfile PipelineProfile { get; init; } = MaterialPipelineProfile.Unknown;

        public MaterialFidelityLevel FidelityBadge { get; init; } = MaterialFidelityLevel.Unsupported;
        public string FidelityBadgeLabel { get; init; } = "Unsupported";
        public string PreviewSummary { get; init; } = string.Empty;

        // Resolved PBR preview parameters
        public float[] BaseColor { get; init; } = new[] { 1f, 1f, 1f, 1f };
        public float Metallic { get; init; }
        public float Roughness { get; init; } = 0.5f;
        public float Smoothness { get; init; } = 0.5f;
        public float NormalScale { get; init; } = 1f;
        public float OcclusionStrength { get; init; } = 1f;
        public float[] EmissionColor { get; init; } = new[] { 0f, 0f, 0f };
        public string AlphaMode { get; init; } = "OPAQUE";
        public float AlphaCutoff { get; init; } = 0.5f;
        public bool DoubleSided { get; init; }
        public bool IsUnlit { get; init; }
        public float ClearCoat { get; init; }
        public float ClearCoatRoughness { get; init; } = 0.15f;
        public float[] UvScale { get; init; } = new[] { 1f, 1f };
        public float[] UvOffset { get; init; } = new[] { 0f, 0f };

        // Full render-state preview flags & summaries
        public ShaderRenderState RenderState { get; init; } = new();
        public string BlendSummary { get; init; } = "Off";
        public string DepthSummary { get; init; } = "ZWrite On, ZTest LEqual";
        public string CullSummary { get; init; } = "Back";
        public string StencilSummary { get; init; } = "Disabled";
        public int RenderQueue { get; init; } = 2000;

        // Inspector passthroughs
        public IReadOnlyList<MaterialPropertyRecord> UnknownProperties { get; init; } = Array.Empty<MaterialPropertyRecord>();
        public IReadOnlyList<MaterialPreviewTextureHint> TextureHints { get; init; } = Array.Empty<MaterialPreviewTextureHint>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Projects an <see cref="IntermediateMaterialDocument"/> into a UI-agnostic
    /// <see cref="MaterialPreviewDescriptor"/> for GUI/viewport preview and export verification.
    /// </summary>
    public static class MaterialPreviewProjectionService
    {
        public static MaterialPreviewDescriptor Project(IntermediateMaterialDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);

            var renderState = document.RenderState ?? new ShaderRenderState();

            float[] baseColor = ResolveColorProperty(document.StandardProperties, "BaseColor", new[] { 1f, 1f, 1f, 1f });
            float[] emissionRaw = ResolveColorProperty(document.StandardProperties, "EmissionColor", new[] { 0f, 0f, 0f, 1f });
            float[] emissionColor = new[] { emissionRaw[0], emissionRaw[1], emissionRaw[2] };

            float metallic = Math.Clamp(ResolveFloatProperty(document.StandardProperties, "Metallic", 0f), 0f, 1f);

            float smoothness;
            float roughness;
            if (TryResolveFloatProperty(document.StandardProperties, "Roughness", out float explicitRoughness))
            {
                roughness = Math.Clamp(explicitRoughness, 0f, 1f);
                smoothness = 1f - roughness;
            }
            else if (TryResolveFloatProperty(document.StandardProperties, "Smoothness", out float explicitSmoothness))
            {
                smoothness = Math.Clamp(explicitSmoothness, 0f, 1f);
                roughness = 1f - smoothness;
            }
            else
            {
                smoothness = 0.5f;
                roughness = 0.5f;
            }

            float normalScale = ResolveFloatProperty(document.StandardProperties, "NormalScale", 1f);
            float occlusionStrength = Math.Clamp(ResolveFloatProperty(document.StandardProperties, "OcclusionStrength", 1f), 0f, 1f);
            float alphaCutoff = Math.Clamp(ResolveFloatProperty(document.StandardProperties, "AlphaCutoff", 0.5f), 0f, 1f);
            float clearCoat = Math.Clamp(ResolveFloatProperty(document.StandardProperties, "ClearCoat", 0f), 0f, 1f);
            float clearCoatSmoothness = Math.Clamp(ResolveFloatProperty(document.StandardProperties, "ClearCoatSmoothness", 0.85f), 0f, 1f);
            float clearCoatRoughness = 1f - clearCoatSmoothness;

            string alphaMode = renderState.IsTransparent
                ? "BLEND"
                : (renderState.IsAlphaClipped ? "MASK" : "OPAQUE");

            bool doubleSided = string.Equals(renderState.CullMode, "Off", StringComparison.OrdinalIgnoreCase);

            bool isUnlit = document.ConversionDiagnostic?.Mode == MaterialConversionMode.Unlit
                || ShaderConversionClassifier.IsBuiltInUnlitShader(document.ShaderName)
                || ShaderConversionClassifier.IsUrpUnlitShader(document.ShaderName)
                || ShaderConversionClassifier.IsHdrpUnlitShader(document.ShaderName);

            float[] uvScale = new[] { 1f, 1f };
            float[] uvOffset = new[] { 0f, 0f };
            var baseTexSlot = document.TextureSlots.FirstOrDefault(s => string.Equals(s.MappedSlot, "BaseColor", StringComparison.OrdinalIgnoreCase))
                ?? document.TextureSlots.FirstOrDefault();
            if (baseTexSlot != null)
            {
                if (baseTexSlot.Scale is { Length: >= 2 })
                {
                    uvScale = new[] { baseTexSlot.Scale[0], baseTexSlot.Scale[1] };
                }
                if (baseTexSlot.Offset is { Length: >= 2 })
                {
                    uvOffset = new[] { baseTexSlot.Offset[0], baseTexSlot.Offset[1] };
                }
            }

            var textureHints = new List<MaterialPreviewTextureHint>(document.TextureSlots.Count);
            foreach (var slot in document.TextureSlots)
            {
                textureHints.Add(new MaterialPreviewTextureHint
                {
                    PropertyName = slot.PropertyName,
                    MappedSlot = slot.MappedSlot,
                    TextureName = slot.TextureName,
                    TextureKind = slot.TextureKind,
                    ColorSpaceLabel = slot.IsLinear ? "Linear" : "sRGB",
                    IsLinear = slot.IsLinear,
                    IsSrgb = slot.IsSrgb,
                    IsHdr = slot.IsHdr,
                    IsNormalMap = slot.IsNormalMap,
                    SwizzleHint = slot.SwizzleHint,
                    HdrExposureHint = slot.IsHdr ? "ToneMapLinearHdr" : "None",
                    MipCount = slot.MipCount,
                    Fidelity = slot.Fidelity
                });
            }

            string blendSummary = renderState.IsBlendEnabled
                ? $"RGB({renderState.BlendSrc}, {renderState.BlendDst}, {renderState.BlendOp}) / A({renderState.BlendSrcAlpha}, {renderState.BlendDstAlpha}, {renderState.BlendOpAlpha})"
                : "Off (Opaque)";

            string depthSummary = $"ZWrite {(renderState.ZWrite ? "On" : "Off")}, ZTest {renderState.ZTest}";
            string cullSummary = renderState.CullMode;
            string stencilSummary = renderState.HasActiveStencil
                ? $"Ref={renderState.StencilRef}, Comp={renderState.StencilComp}, Pass={renderState.StencilPass}, Fail={renderState.StencilFail}, ZFail={renderState.StencilZFail}, Mask=0x{renderState.StencilReadMask:X2}/0x{renderState.StencilWriteMask:X2}"
                : "Disabled";

            string fidelityLabel = document.OverallFidelity switch
            {
                MaterialFidelityLevel.Faithful => "Faithful",
                MaterialFidelityLevel.Approximate => "Approximate",
                _ => "Unsupported"
            };

            string previewSummary = BuildPreviewSummary(
                document,
                fidelityLabel,
                alphaMode,
                renderState,
                textureHints);

            return new MaterialPreviewDescriptor
            {
                MaterialName = document.MaterialName,
                ShaderName = document.ShaderName,
                ShaderSubFamily = document.ShaderSubFamily,
                PipelineProfile = document.PipelineProfile,
                FidelityBadge = document.OverallFidelity,
                FidelityBadgeLabel = fidelityLabel,
                PreviewSummary = previewSummary,
                BaseColor = baseColor,
                Metallic = metallic,
                Roughness = roughness,
                Smoothness = smoothness,
                NormalScale = normalScale,
                OcclusionStrength = occlusionStrength,
                EmissionColor = emissionColor,
                AlphaMode = alphaMode,
                AlphaCutoff = alphaCutoff,
                DoubleSided = doubleSided,
                IsUnlit = isUnlit,
                ClearCoat = clearCoat,
                ClearCoatRoughness = clearCoatRoughness,
                UvScale = uvScale,
                UvOffset = uvOffset,
                RenderState = renderState,
                BlendSummary = blendSummary,
                DepthSummary = depthSummary,
                CullSummary = cullSummary,
                StencilSummary = stencilSummary,
                RenderQueue = renderState.RenderQueue,
                UnknownProperties = document.UnknownProperties,
                TextureHints = textureHints,
                Diagnostics = document.Diagnostics
            };
        }

        private static string BuildPreviewSummary(
            IntermediateMaterialDocument doc,
            string fidelityLabel,
            string alphaMode,
            ShaderRenderState state,
            List<MaterialPreviewTextureHint> textureHints)
        {
            var sb = new StringBuilder(160);
            sb.Append('[').Append(fidelityLabel).Append("] ");
            sb.Append(string.IsNullOrWhiteSpace(doc.MaterialName) ? "<unnamed>" : doc.MaterialName);
            sb.Append(" | Profile: ").Append(doc.PipelineProfile);
            if (!string.IsNullOrWhiteSpace(doc.ShaderName))
            {
                sb.Append(" | Shader: ").Append(doc.ShaderName);
            }
            sb.Append(CultureInfo.InvariantCulture, $" | Alpha: {alphaMode}, Queue: {state.RenderQueue}, Cull: {state.CullMode}");
            if (state.HasActiveStencil)
            {
                sb.Append(CultureInfo.InvariantCulture, $", Stencil(Ref={state.StencilRef}, {state.StencilComp}/{state.StencilPass})");
            }
            if (textureHints.Count > 0)
            {
                int hdrCount = textureHints.Count(t => t.IsHdr);
                int normalCount = textureHints.Count(t => t.IsNormalMap);
                sb.Append(CultureInfo.InvariantCulture, $" | Textures: {textureHints.Count}");
                if (normalCount > 0) sb.Append(CultureInfo.InvariantCulture, $" ({normalCount} normal)");
                if (hdrCount > 0) sb.Append(CultureInfo.InvariantCulture, $" ({hdrCount} HDR)");
            }
            if (doc.UnknownProperties.Count > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" | Unknown Props Preserved: {doc.UnknownProperties.Count}");
            }
            return sb.ToString();
        }

        private static float[] ResolveColorProperty(
            IReadOnlyList<MaterialPropertyRecord> props,
            string mappedSlot,
            float[] fallback)
        {
            for (int i = 0; i < props.Count; i++)
            {
                var p = props[i];
                if (string.Equals(p.MappedPbrSlot, mappedSlot, StringComparison.OrdinalIgnoreCase)
                    && p.NumericValues is { Length: >= 4 })
                {
                    return new[] { p.NumericValues[0], p.NumericValues[1], p.NumericValues[2], p.NumericValues[3] };
                }
            }
            return (float[])fallback.Clone();
        }

        private static float ResolveFloatProperty(
            IReadOnlyList<MaterialPropertyRecord> props,
            string mappedSlot,
            float fallback)
        {
            return TryResolveFloatProperty(props, mappedSlot, out float value) ? value : fallback;
        }

        private static bool TryResolveFloatProperty(
            IReadOnlyList<MaterialPropertyRecord> props,
            string mappedSlot,
            out float value)
        {
            for (int i = 0; i < props.Count; i++)
            {
                var p = props[i];
                if (string.Equals(p.MappedPbrSlot, mappedSlot, StringComparison.OrdinalIgnoreCase)
                    && p.NumericValues is { Length: >= 1 }
                    && float.IsFinite(p.NumericValues[0]))
                {
                    value = p.NumericValues[0];
                    return true;
                }
            }
            value = 0f;
            return false;
        }
    }
}
