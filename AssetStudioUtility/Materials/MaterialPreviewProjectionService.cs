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
        public int UvChannel { get; init; }
        public MaterialSamplerSettings? Sampler { get; init; }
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
        public float[] BaseColor { get; init; } = new[] { 0.8f, 0.8f, 0.8f, 1f };
        public float Metallic { get; init; }
        public float Roughness { get; init; } = 0.5f;
        public float Smoothness { get; init; } = 0.5f;
        public float NormalScale { get; init; } = 1f;
        public float OcclusionStrength { get; init; } = 1f;
        public float[] EmissionColor { get; init; } = new[] { 0f, 0f, 0f };
        public float EmissionIntensity { get; init; } = 1f;
        public string AlphaMode { get; init; } = "OPAQUE";
        public float AlphaCutoff { get; init; } = 0.5f;
        public bool DoubleSided { get; init; }
        public bool IsUnlit { get; init; }
        public float ClearCoat { get; init; }
        public float ClearCoatRoughness { get; init; } = 0.15f;
        public float Height { get; init; }
        public float Parallax { get; init; }
        public float[] DetailAlbedo { get; init; } = new[] { 1f, 1f, 1f, 1f };
        public float DetailNormal { get; init; } = 1f;
        public float Anisotropy { get; init; }
        public float Transmission { get; init; }
        public float SubsurfaceScattering { get; init; }
        public float Ior { get; init; } = 1.5f;
        public float[] UvScale { get; init; } = new[] { 1f, 1f };
        public float[] UvOffset { get; init; } = new[] { 0f, 0f };
        public int UvChannel { get; init; }
        public MaterialSamplerSettings? PrimarySampler { get; init; }
        public IReadOnlyList<MaterialPropertyDecision> Decisions { get; init; } = Array.Empty<MaterialPropertyDecision>();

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
        public static MaterialPreviewDescriptor Project(ReconstructedMaterial reconstructed)
        {
            ArgumentNullException.ThrowIfNull(reconstructed);
            var alphaMode = reconstructed.AlphaMode switch
            {
                MaterialPbrAlphaMode.Mask => "MASK",
                MaterialPbrAlphaMode.Blend => "BLEND",
                _ => "OPAQUE"
            };
            var baseBinding = reconstructed.GetTextureBinding("BaseColor");
            var hints = new List<MaterialPreviewTextureHint>(reconstructed.AllTextureBindings.Count);
            foreach (var b in reconstructed.AllTextureBindings)
            {
                hints.Add(new MaterialPreviewTextureHint
                {
                    PropertyName = b.PropertyName,
                    MappedSlot = string.IsNullOrEmpty(b.TargetSlot) ? null : b.TargetSlot,
                    TextureName = b.TextureName,
                    TextureKind = b.TextureKind,
                    ColorSpaceLabel = b.IsSrgb ? "sRGB" : "Linear",
                    IsLinear = !b.IsSrgb,
                    IsSrgb = b.IsSrgb,
                    IsHdr = b.IsHdr,
                    IsNormalMap = b.NormalMap != null,
                    SwizzleHint = b.NormalMap?.SwizzleHint ?? "None",
                    HdrExposureHint = b.IsHdr ? "ToneMapLinearHdr" : "None",
                    MipCount = b.MipCount,
                    UvChannel = b.UvChannel,
                    Sampler = b.Sampler,
                    Fidelity = string.IsNullOrEmpty(b.TargetSlot) ? MaterialFidelityLevel.Unsupported : MaterialFidelityLevel.Approximate
                });
            }

            return new MaterialPreviewDescriptor
            {
                MaterialName = reconstructed.MaterialName,
                ShaderName = reconstructed.ShaderName,
                ShaderSubFamily = reconstructed.SubFamilyLabel,
                PipelineProfile = reconstructed.PipelineProfile,
                FidelityBadge = MaterialFidelityLevel.Approximate,
                FidelityBadgeLabel = "Approximate",
                PreviewSummary = $"[Approximate] {(string.IsNullOrWhiteSpace(reconstructed.MaterialName) ? "<unnamed>" : reconstructed.MaterialName)} | Profile: {reconstructed.PipelineProfile} | Alpha: {alphaMode}",
                BaseColor = new[] { reconstructed.BaseColor.X, reconstructed.BaseColor.Y, reconstructed.BaseColor.Z, reconstructed.BaseColor.W },
                Metallic = reconstructed.Metallic,
                Roughness = reconstructed.Roughness,
                Smoothness = reconstructed.Smoothness,
                NormalScale = reconstructed.NormalStrength,
                OcclusionStrength = reconstructed.AmbientOcclusion,
                EmissionColor = new[] { reconstructed.Emission.X, reconstructed.Emission.Y, reconstructed.Emission.Z },
                EmissionIntensity = 1f,
                AlphaMode = alphaMode,
                AlphaCutoff = reconstructed.AlphaCutoff,
                DoubleSided = reconstructed.IsDoubleSided,
                IsUnlit = reconstructed.IsUnlit,
                ClearCoat = reconstructed.ClearCoat,
                ClearCoatRoughness = reconstructed.ClearCoatRoughness,
                Height = reconstructed.Height,
                Parallax = reconstructed.Parallax,
                DetailAlbedo = new[] { reconstructed.DetailAlbedo.X, reconstructed.DetailAlbedo.Y, reconstructed.DetailAlbedo.Z, reconstructed.DetailAlbedo.W },
                DetailNormal = reconstructed.DetailNormal,
                Anisotropy = reconstructed.Anisotropy,
                Transmission = reconstructed.Transmission,
                SubsurfaceScattering = reconstructed.SubsurfaceScattering,
                Ior = reconstructed.Ior,
                UvScale = baseBinding != null ? new[] { baseBinding.Scale.X, baseBinding.Scale.Y } : new[] { 1f, 1f },
                UvOffset = baseBinding != null ? new[] { baseBinding.Offset.X, baseBinding.Offset.Y } : new[] { 0f, 0f },
                UvChannel = baseBinding?.UvChannel ?? 0,
                PrimarySampler = baseBinding?.Sampler,
                RenderQueue = reconstructed.RenderQueue >= 0 ? reconstructed.RenderQueue : 2000,
                CullSummary = reconstructed.IsDoubleSided ? "Off" : "Back",
                UnknownProperties = reconstructed.UnknownProperties,
                TextureHints = hints,
                Decisions = reconstructed.Decisions
            };
        }

        public static MaterialPreviewDescriptor Project(IntermediateMaterialDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);

            var renderState = document.RenderState ?? new ShaderRenderState();
            var rec = document.Reconstructed;

            float[] baseColor = rec != null
                ? new[] { rec.BaseColor.X, rec.BaseColor.Y, rec.BaseColor.Z, rec.BaseColor.W }
                : ResolveColorProperty(document.StandardProperties, "BaseColor", new[] { 0.8f, 0.8f, 0.8f, 1f });
            float[] emissionRaw = ResolveColorProperty(document.StandardProperties, "EmissionColor", new[] { 0f, 0f, 0f, 1f });
            float emissionIntensity = ResolveFloatProperty(document.StandardProperties, "EmissionIntensity", 1f);
            float[] emissionColor = rec != null
                ? new[] { rec.Emission.X, rec.Emission.Y, rec.Emission.Z }
                : new[] { emissionRaw[0] * Math.Max(0f, emissionIntensity), emissionRaw[1] * Math.Max(0f, emissionIntensity), emissionRaw[2] * Math.Max(0f, emissionIntensity) };

            float metallic = rec != null
                ? rec.Metallic
                : Math.Clamp(ResolveFloatProperty(document.StandardProperties, "Metallic", 0f), 0f, 1f);

            float smoothness;
            float roughness;
            if (rec != null)
            {
                smoothness = rec.Smoothness;
                roughness = rec.Roughness;
            }
            else if (TryResolveFloatProperty(document.StandardProperties, "Roughness", out float explicitRoughness))
            {
                roughness = Math.Clamp(explicitRoughness, 0f, 1f);
                smoothness = 1f - roughness;
            }
            else if (TryResolveFloatProperty(document.StandardProperties, "Smoothness", out float explicitSmoothness))
            {
                smoothness = Math.Clamp(explicitSmoothness, 0f, 1f);
                roughness = 1f - smoothness;
            }
            else if (TryResolveFloatProperty(document.StandardProperties, "SmoothnessScale", out float explicitGlossScale))
            {
                smoothness = Math.Clamp(explicitGlossScale, 0f, 1f);
                roughness = 1f - smoothness;
            }
            else
            {
                smoothness = 0.5f;
                roughness = 0.5f;
            }

            float normalScale = rec?.NormalStrength ?? ResolveFloatProperty(document.StandardProperties, "NormalScale", 1f);
            float occlusionStrength = rec?.AmbientOcclusion ?? Math.Clamp(ResolveFloatProperty(document.StandardProperties, "OcclusionStrength", 1f), 0f, 1f);
            float alphaCutoff = rec?.AlphaCutoff ?? Math.Clamp(ResolveFloatProperty(document.StandardProperties, "AlphaCutoff", 0.5f), 0f, 1f);
            float clearCoat = rec?.ClearCoat ?? Math.Clamp(ResolveFloatProperty(document.StandardProperties, "ClearCoat", 0f), 0f, 1f);
            float clearCoatRoughness = rec != null
                ? rec.ClearCoatRoughness
                : 1f - Math.Clamp(ResolveFloatProperty(document.StandardProperties, "ClearCoatSmoothness", 0.85f), 0f, 1f);
            float height = rec?.Height ?? ResolveFloatProperty(document.StandardProperties, "HeightScale", 0f);
            float parallax = rec?.Parallax ?? height;
            float[] detailAlbedo = rec != null
                ? new[] { rec.DetailAlbedo.X, rec.DetailAlbedo.Y, rec.DetailAlbedo.Z, rec.DetailAlbedo.W }
                : new[] { 1f, 1f, 1f, 1f };
            float detailNormal = rec?.DetailNormal ?? ResolveFloatProperty(document.StandardProperties, "DetailNormalScale", 1f);
            float anisotropy = rec?.Anisotropy ?? 0f;
            float transmission = rec?.Transmission ?? 0f;
            float sss = rec?.SubsurfaceScattering ?? ResolveFloatProperty(document.StandardProperties, "SubsurfaceMask", 0f);
            float ior = rec?.Ior ?? ResolveFloatProperty(document.StandardProperties, "Ior", 1.5f);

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
            int uvChannel = 0;
            MaterialSamplerSettings? primarySampler = null;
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
                uvChannel = baseTexSlot.UvChannel;
                primarySampler = baseTexSlot.Sampler;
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
                    UvChannel = slot.UvChannel,
                    Sampler = slot.Sampler,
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
                EmissionIntensity = emissionIntensity,
                AlphaMode = alphaMode,
                AlphaCutoff = alphaCutoff,
                DoubleSided = doubleSided,
                IsUnlit = isUnlit,
                ClearCoat = clearCoat,
                ClearCoatRoughness = clearCoatRoughness,
                Height = height,
                Parallax = parallax,
                DetailAlbedo = detailAlbedo,
                DetailNormal = detailNormal,
                Anisotropy = anisotropy,
                Transmission = transmission,
                SubsurfaceScattering = sss,
                Ior = ior,
                UvScale = uvScale,
                UvOffset = uvOffset,
                UvChannel = uvChannel,
                PrimarySampler = primarySampler,
                Decisions = rec?.Decisions ?? Array.Empty<MaterialPropertyDecision>(),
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
