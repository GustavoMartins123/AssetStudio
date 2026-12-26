using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace AssetStudio
{
    /// <summary>
    /// Describes how closely a Unity material/shader was mapped into glTF 2.0 PBR.
    /// Shared across glTF/GLB exporters, scene export manifests, CLI reports, and preview diagnostics.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MaterialConversionMode
    {
        StandardPbr,
        Unlit,
        PbrApproximation,
        BasicFallback
    }

    /// <summary>
    /// Describes which rendering or inspection path is currently active when previewing a Shader or Material.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ShaderPreviewRenderMode
    {
        InterpretedD3D11Shader,
        InterpretedOpenGlShader,
        NativeVulkanShader,
        NativeDirect3D12Shader,
        NativeMetalShader,
        MaterialPbrApproximation,
        BasicFallback,
        ShaderLabText
    }

    /// <summary>
    /// Explicit per-material diagnostic recording what was preserved versus approximated or dropped
    /// during Unity-to-glTF PBR material conversion.
    /// </summary>
    public sealed class MaterialConversionDiagnostic
    {
        public string MaterialName { get; init; } = string.Empty;
        public string ShaderName { get; init; } = string.Empty;
        public string ShaderClassification { get; init; } = string.Empty;
        public MaterialConversionMode Mode { get; init; } = MaterialConversionMode.StandardPbr;
        public string AlphaMode { get; init; } = "OPAQUE";
        public List<string> PreservedChannels { get; init; } = new();
        public List<string> ExtensionsUsed { get; init; } = new();
        public List<string> Approximations { get; init; } = new();
        public List<string> IgnoredTextureSlots { get; init; } = new();
        public List<string> MissingTextures { get; init; } = new();

        [JsonIgnore]
        public bool HasApproximations =>
            Mode is MaterialConversionMode.PbrApproximation or MaterialConversionMode.BasicFallback
            || Approximations.Count > 0
            || IgnoredTextureSlots.Count > 0
            || MissingTextures.Count > 0;

        public ExportDiagnostic ToExportDiagnostic(string sourceFile = "", long pathId = 0)
        {
            var severity = Mode == MaterialConversionMode.BasicFallback || MissingTextures.Count > 0
                ? ExportDiagnosticSeverity.Warning
                : ExportDiagnosticSeverity.Info;
            var code = Mode == MaterialConversionMode.BasicFallback
                ? "MaterialBasicFallback"
                : "MaterialPbrApproximation";

            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(ShaderName))
            {
                parts.Add($"shader '{ShaderName}' ({Mode})");
            }
            else
            {
                parts.Add($"mode {Mode}");
            }

            if (Approximations.Count > 0)
            {
                parts.Add(string.Join("; ", Approximations));
            }
            if (IgnoredTextureSlots.Count > 0)
            {
                parts.Add($"unmapped texture slots: {string.Join(", ", IgnoredTextureSlots)}");
            }
            if (MissingTextures.Count > 0)
            {
                parts.Add($"missing textures: {string.Join(", ", MissingTextures)}");
            }

            return new ExportDiagnostic
            {
                Severity = severity,
                Outcome = ExportItemOutcome.Exported,
                Code = code,
                AssetName = MaterialName,
                AssetType = "Material",
                SourceFile = sourceFile ?? string.Empty,
                PathId = pathId,
                FieldOrResource = ShaderName,
                Message = $"Material '{MaterialName}': {string.Join(" | ", parts)}."
            };
        }
    }

    /// <summary>
    /// Diagnostic metadata describing the active preview rendering mode for a Shader or Material,
    /// explicitly aligned with export PBR conversion behavior.
    /// </summary>
    public sealed class ShaderPreviewDiagnosticInfo
    {
        public ShaderPreviewRenderMode RenderMode { get; init; } = ShaderPreviewRenderMode.ShaderLabText;
        public string BadgeLabel { get; init; } = "ShaderLab Text";
        public string ShaderName { get; init; } = string.Empty;
        public string ShaderFamily { get; init; } = string.Empty;
        public string ShaderSubFamily { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
        public string ExportAlignmentNote { get; init; } = string.Empty;
        public IReadOnlyList<string> PreservedChannels { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Approximations { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> UnsupportedFeatures { get; init; } = Array.Empty<string>();

        public string BuildOverlayHeader()
        {
            var lines = new List<string>(7)
            {
                $"Preview Mode: {BadgeLabel}"
            };
            if (!string.IsNullOrWhiteSpace(ShaderFamily))
            {
                if (!string.IsNullOrWhiteSpace(ShaderSubFamily)
                    && !string.Equals(ShaderSubFamily, ShaderFamily, StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add($"Shader Family: {ShaderFamily} ({ShaderSubFamily})");
                }
                else
                {
                    lines.Add($"Shader Family: {ShaderFamily}");
                }
            }
            if (!string.IsNullOrWhiteSpace(Reason))
            {
                lines.Add($"Reason: {Reason}");
            }
            if (PreservedChannels.Count > 0)
            {
                lines.Add($"Preserved Channels: {string.Join(", ", PreservedChannels)}");
            }
            if (Approximations.Count > 0)
            {
                lines.Add($"Approximations: {string.Join(" | ", Approximations)}");
            }
            if (UnsupportedFeatures.Count > 0)
            {
                lines.Add($"Not Simulated: {string.Join("; ", UnsupportedFeatures)}");
            }
            if (!string.IsNullOrWhiteSpace(ExportAlignmentNote))
            {
                lines.Add($"Export Note: {ExportAlignmentNote}");
            }
            return string.Join(Environment.NewLine, lines);
        }

        public string BuildTooltip()
        {
            return BuildOverlayHeader();
        }
    }

    /// <summary>
    /// Shared shader family classifier used by both glTF PBR conversion diagnostics and
    /// Shader/Material preview fallback reporting so preview and export stay aligned.
    /// </summary>
    public static class ShaderConversionClassifier
    {
        public static bool IsStandardBuiltInPbrShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            return string.Equals(shaderName, "Standard", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Standard (Roughness setup)", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shaderName, "Autodesk Interactive", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsStandardSpecularShader(string? shaderName)
        {
            return !string.IsNullOrWhiteSpace(shaderName)
                && string.Equals(shaderName, "Standard (Specular setup)", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsBuiltInUnlitShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            return shaderName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsUrpShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            return shaderName.StartsWith("Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Lightweight Render Pipeline/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("URP/", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsHdrpShader(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return false;
            }

            return shaderName.StartsWith("HDRP/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("High Definition Render Pipeline/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Hidden/HDRP/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Hidden/High Definition Render Pipeline/", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsShaderGraphShader(string? shaderName)
        {
            return !string.IsNullOrWhiteSpace(shaderName)
                && (shaderName.StartsWith("Shader Graphs/", StringComparison.OrdinalIgnoreCase)
                    || shaderName.Contains("ShaderGraph", StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsUrpUnlitShader(string? shaderName)
        {
            return IsUrpShader(shaderName)
                && (shaderName!.EndsWith("/Unlit", StringComparison.OrdinalIgnoreCase)
                    || shaderName.Contains("/Unlit/", StringComparison.OrdinalIgnoreCase)
                    || shaderName.Contains("/Particles/Unlit", StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsHdrpUnlitShader(string? shaderName)
        {
            return IsHdrpShader(shaderName)
                && shaderName!.Contains("/Unlit", StringComparison.OrdinalIgnoreCase);
        }

        public static string DescribeShaderFamily(string? shaderName)
        {
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return "Unknown / Unresolved";
            }

            if (IsStandardBuiltInPbrShader(shaderName))
            {
                return "Built-in Standard (Metallic-Roughness)";
            }

            if (IsStandardSpecularShader(shaderName))
            {
                return "Built-in Standard (Specular)";
            }

            if (IsBuiltInUnlitShader(shaderName))
            {
                return "Built-in Unlit / UI / Sprite";
            }

            if (IsUrpShader(shaderName))
            {
                return "URP / LWRP";
            }

            if (IsHdrpShader(shaderName))
            {
                return "HDRP";
            }

            if (IsShaderGraphShader(shaderName))
            {
                return "Shader Graph";
            }

            if (shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Nature/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase))
            {
                return "Built-in Specialized / Legacy";
            }

            return "Custom Shader";
        }

        public static string BuildExportAlignmentNote(string? shaderName)
        {
            if (IsStandardBuiltInPbrShader(shaderName))
            {
                return "Exports cleanly to glTF 2.0 metallic-roughness PBR (base color, normal, metallic/smoothness, occlusion, emission).";
            }

            if (IsStandardSpecularShader(shaderName))
            {
                return "glTF export approximates specular-glossiness as metallic-roughness (metallic=0, roughness=1-gloss).";
            }

            if (IsBuiltInUnlitShader(shaderName) || IsUrpUnlitShader(shaderName) || IsHdrpUnlitShader(shaderName))
            {
                return "Exports with KHR_materials_unlit in glTF 2.0.";
            }

            if (IsHdrpShader(shaderName))
            {
                return "HDRP shader programs are not converted; glTF export unpacks _MaskMap (R=Metallic, G=AO, A=Smoothness) into metallic-roughness PBR and records dropped HDRP features in export diagnostics.";
            }

            if (IsUrpShader(shaderName) || IsShaderGraphShader(shaderName))
            {
                return "Custom/SRP shader programs are not converted; glTF export writes a metallic-roughness PBR approximation and Unity export falls back to Standard.";
            }

            if (string.IsNullOrWhiteSpace(shaderName))
            {
                return "Unresolved shader falls back to basic PBR channels on export.";
            }

            return "Custom shader math is not converted; glTF export approximates available PBR channels and records dropped slots in export diagnostics.";
        }

        public static ShaderPreviewDiagnosticInfo ClassifyPreviewFromSurface(
            MaterialPbrSurface surface,
            int[]? unityVersion,
            bool isWindows,
            bool d3d11Rendered,
            bool isMaterialPreview,
            string? d3d11FailureReason = null,
            bool? hasNativeShaderBackend = null,
            string? renderedBackendName = null,
            bool renderedWithOpenGl = false,
            ShaderPreviewRenderMode? nativeRenderMode = null,
            string? renderPipelineLabel = null)
        {
            if (surface == null) throw new ArgumentNullException(nameof(surface));

            var resolvedName = string.IsNullOrWhiteSpace(surface.ShaderName) ? "<unresolved>" : surface.ShaderName.Trim();
            var family = !string.IsNullOrWhiteSpace(surface.SubFamilyLabel)
                ? surface.SubFamilyLabel
                : DescribeShaderFamily(surface.ShaderName);
            var exportNote = BuildExportAlignmentNote(surface.ShaderName);
            var pipelineSuffix = string.IsNullOrWhiteSpace(renderPipelineLabel) ? "Built-in" : renderPipelineLabel.Trim();

            if (nativeRenderMode is ShaderPreviewRenderMode.NativeVulkanShader
                or ShaderPreviewRenderMode.NativeDirect3D12Shader
                or ShaderPreviewRenderMode.NativeMetalShader)
            {
                var (defaultBackend, badge) = nativeRenderMode.Value switch
                {
                    ShaderPreviewRenderMode.NativeVulkanShader => ("Vulkan", "Vulkan Shader"),
                    ShaderPreviewRenderMode.NativeDirect3D12Shader => ("Direct3D 12", "D3D12 Shader"),
                    _ => ("Metal", "Metal Shader")
                };
                var backend = string.IsNullOrWhiteSpace(renderedBackendName) ? defaultBackend : renderedBackendName.Trim();
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = nativeRenderMode.Value,
                    BadgeLabel = badge,
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    ShaderSubFamily = surface.SubFamilyLabel,
                    Reason = $"Rendered with {backend} compiled {pipelineSuffix} shader passes.",
                    ExportAlignmentNote = exportNote,
                    PreservedChannels = surface.PreservedVisualChannels
                };
            }

            if (renderedWithOpenGl)
            {
                var backend = string.IsNullOrWhiteSpace(renderedBackendName) ? "OpenGL" : renderedBackendName.Trim();
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.InterpretedOpenGlShader,
                    BadgeLabel = "OpenGL Shader",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    ShaderSubFamily = surface.SubFamilyLabel,
                    Reason = $"Rendered with {backend} compiled {pipelineSuffix} shader passes.",
                    ExportAlignmentNote = exportNote,
                    PreservedChannels = surface.PreservedVisualChannels
                };
            }

            if (d3d11Rendered)
            {
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.InterpretedD3D11Shader,
                    BadgeLabel = "D3D11 Shader",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    ShaderSubFamily = surface.SubFamilyLabel,
                    Reason = $"Rendered with Direct3D 11 compiled {pipelineSuffix} shader passes.",
                    ExportAlignmentNote = exportNote,
                    PreservedChannels = surface.PreservedVisualChannels
                };
            }

            var fallbackCause = BuildFallbackCause(unityVersion, isWindows, d3d11FailureReason, hasNativeShaderBackend);

            if (surface.CanRenderVisualPreview)
            {
                string modeDescription = surface.IsFromShaderDefaults
                    ? $"Showing OpenGL Cook-Torrance PBR approximation from {surface.SubFamilyLabel} default properties."
                    : (surface.HasAnyResolvedTextureSlot
                        ? $"Showing OpenGL Cook-Torrance PBR approximation ({surface.SubFamilyLabel}, {surface.Workflow})."
                        : $"Showing OpenGL Cook-Torrance PBR surface approximation without textures ({surface.SubFamilyLabel}, {surface.Workflow}).");

                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.MaterialPbrApproximation,
                    BadgeLabel = "PBR Approximation",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    ShaderSubFamily = surface.SubFamilyLabel,
                    Reason = $"{modeDescription} {fallbackCause}",
                    ExportAlignmentNote = exportNote,
                    PreservedChannels = surface.PreservedVisualChannels,
                    Approximations = surface.ApproximatedFeatures,
                    UnsupportedFeatures = surface.UnsupportedFeatures
                };
            }

            var unavailable = !string.IsNullOrWhiteSpace(surface.VisualPreviewUnavailableReason)
                ? surface.VisualPreviewUnavailableReason
                : (isMaterialPreview
                    ? "No previewable texture or PBR surface properties resolved; displaying material property summary."
                    : "Shader cannot be approximated as a 3D PBR surface; displaying ShaderLab disassembly.");

            if (isMaterialPreview)
            {
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.BasicFallback,
                    BadgeLabel = "Basic Fallback",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    ShaderSubFamily = surface.SubFamilyLabel,
                    Reason = $"{unavailable} {fallbackCause}",
                    ExportAlignmentNote = exportNote,
                    Approximations = surface.ApproximatedFeatures,
                    UnsupportedFeatures = surface.UnsupportedFeatures
                };
            }

            return new ShaderPreviewDiagnosticInfo
            {
                RenderMode = ShaderPreviewRenderMode.ShaderLabText,
                BadgeLabel = "ShaderLab Text",
                ShaderName = resolvedName,
                ShaderFamily = family,
                ShaderSubFamily = surface.SubFamilyLabel,
                Reason = $"{unavailable} {fallbackCause}",
                ExportAlignmentNote = exportNote,
                UnsupportedFeatures = surface.UnsupportedFeatures
            };
        }

        private static string BuildFallbackCause(
            int[]? unityVersion,
            bool isWindows,
            string? d3d11FailureReason,
            bool? hasNativeShaderBackend = null)
        {
            if (!string.IsNullOrWhiteSpace(d3d11FailureReason))
            {
                return d3d11FailureReason.Trim();
            }

            if (hasNativeShaderBackend.HasValue)
            {
                if (!hasNativeShaderBackend.Value)
                {
                    return "No native shader preview backend (Vulkan, Direct3D 11, or OpenGL) is available on this host.";
                }

                return unityVersion == null || !ShaderPreviewReader.SupportsVersion(unityVersion)
                    ? $"Compiled shader preview does not support Unity {FormatVersion(unityVersion)} shaders (asset version: {FormatVersion(unityVersion)})."
                    : $"No supported shader preview pass was available (asset version: {FormatVersion(unityVersion)}).";
            }

            return !isWindows
                ? "Direct3D 11 shader preview is only available on Windows."
                : (unityVersion == null || !ShaderPreviewReader.SupportsVersion(unityVersion)
                    ? $"Direct3D 11 shader interpreter supports Unity 5.3, 2017.4, 2018.2, 2019.3, and 2020.3 Built-in shaders (asset version: {FormatVersion(unityVersion)})."
                    : "No supported Direct3D 11 Built-in preview pass was available.");
        }

        public static ShaderPreviewDiagnosticInfo ClassifyPreview(
            string? shaderName,
            int[]? unityVersion,
            bool isWindows,
            bool d3d11Rendered,
            bool hasPreviewTexture,
            bool isMaterialPreview,
            string? d3d11FailureReason = null,
            bool? hasNativeShaderBackend = null,
            string? renderedBackendName = null,
            bool renderedWithOpenGl = false,
            ShaderPreviewRenderMode? nativeRenderMode = null,
            string? renderPipelineLabel = null)
        {
            var resolvedName = string.IsNullOrWhiteSpace(shaderName) ? "<unresolved>" : shaderName.Trim();
            var family = DescribeShaderFamily(shaderName);
            var exportNote = BuildExportAlignmentNote(shaderName);
            var pipelineSuffix = string.IsNullOrWhiteSpace(renderPipelineLabel) ? "Built-in" : renderPipelineLabel.Trim();

            if (nativeRenderMode is ShaderPreviewRenderMode.NativeVulkanShader
                or ShaderPreviewRenderMode.NativeDirect3D12Shader
                or ShaderPreviewRenderMode.NativeMetalShader)
            {
                var (defaultBackend, badge) = nativeRenderMode.Value switch
                {
                    ShaderPreviewRenderMode.NativeVulkanShader => ("Vulkan", "Vulkan Shader"),
                    ShaderPreviewRenderMode.NativeDirect3D12Shader => ("Direct3D 12", "D3D12 Shader"),
                    _ => ("Metal", "Metal Shader")
                };
                var backend = string.IsNullOrWhiteSpace(renderedBackendName) ? defaultBackend : renderedBackendName.Trim();
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = nativeRenderMode.Value,
                    BadgeLabel = badge,
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    Reason = $"Rendered with {backend} compiled {pipelineSuffix} shader passes.",
                    ExportAlignmentNote = exportNote
                };
            }

            if (renderedWithOpenGl)
            {
                var backend = string.IsNullOrWhiteSpace(renderedBackendName) ? "OpenGL" : renderedBackendName.Trim();
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.InterpretedOpenGlShader,
                    BadgeLabel = "OpenGL Shader",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    Reason = $"Rendered with {backend} compiled {pipelineSuffix} shader passes.",
                    ExportAlignmentNote = exportNote
                };
            }

            if (d3d11Rendered)
            {
                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.InterpretedD3D11Shader,
                    BadgeLabel = "D3D11 Shader",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    Reason = $"Rendered with Direct3D 11 compiled {pipelineSuffix} shader passes.",
                    ExportAlignmentNote = exportNote
                };
            }

            var fallbackCause = BuildFallbackCause(unityVersion, isWindows, d3d11FailureReason, hasNativeShaderBackend);

            if (isMaterialPreview)
            {
                if (hasPreviewTexture)
                {
                    return new ShaderPreviewDiagnosticInfo
                    {
                        RenderMode = ShaderPreviewRenderMode.MaterialPbrApproximation,
                        BadgeLabel = "PBR Approximation",
                        ShaderName = resolvedName,
                        ShaderFamily = family,
                        Reason = $"Showing OpenGL textured material approximation. {fallbackCause}",
                        ExportAlignmentNote = exportNote
                    };
                }

                return new ShaderPreviewDiagnosticInfo
                {
                    RenderMode = ShaderPreviewRenderMode.BasicFallback,
                    BadgeLabel = "Basic Fallback",
                    ShaderName = resolvedName,
                    ShaderFamily = family,
                    Reason = $"No previewable diffuse texture resolved; displaying material property summary. {fallbackCause}",
                    ExportAlignmentNote = exportNote
                };
            }

            return new ShaderPreviewDiagnosticInfo
            {
                RenderMode = ShaderPreviewRenderMode.ShaderLabText,
                BadgeLabel = "ShaderLab Text",
                ShaderName = resolvedName,
                ShaderFamily = family,
                Reason = fallbackCause,
                ExportAlignmentNote = exportNote
            };
        }

        private static string FormatVersion(int[]? version)
        {
            if (version == null || version.Length == 0)
            {
                return "unknown";
            }

            return string.Join(".", version.Take(3));
        }
    }
}
