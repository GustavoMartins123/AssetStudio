#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal enum MacOsGraphicsBackendKind
{
    None = 0,
    OpenGl41Core = 1,
    VulkanMoltenVk = 2,
    HeadlessInspectionFallback = 3
}

internal enum MacOsComputeFallbackMode
{
    NativeGpuCompute = 0,
    CpuReferenceFallback = 1,
    MoltenVkPreferred = 2,
    UnavailableHeadless = 3
}

internal readonly record struct MacOsDepthFormatMapping(
    string RequestedFormat,
    string MetalEquivalent,
    string VulkanFormat,
    bool RequiresFallbackFromD24);

internal readonly record struct MacOsOpenGl41Profile(
    int MajorVersion,
    int MinorVersion,
    string GlslVersionDirective,
    bool SupportsComputeShaders,
    bool SupportsShaderStorageBuffers,
    bool SupportsImageLoadStore,
    int MaxColorAttachments,
    int MaxFragmentTextureImageUnits,
    int MaxCombinedTextureImageUnits,
    bool ExceedsAppleCeiling);

internal readonly record struct MacOsMoltenVkProfile(
    bool PortabilitySubsetRequired,
    bool SupportsComputeShaders,
    bool UsesMetalArgumentBuffers,
    int MaxBoundDescriptorSets,
    int MaxPerStageSampledImages,
    int MaxPerStageUniformBuffers,
    int MaxPerStageStorageBuffers,
    bool SupportsBcTextureCompression,
    MacOsDepthFormatMapping Depth24Mapping,
    MacOsDepthFormatMapping Depth32FloatMapping);

internal sealed record MacOsNativeLibraryProbe(
    string CandidatePath,
    bool Exists);

internal sealed record MacOsBackendDiagnosticReport(
    bool IsMacOsHost,
    string Architecture,
    MacOsGraphicsBackendKind SelectedBackend,
    MacOsComputeFallbackMode ComputeFallback,
    MacOsOpenGl41Profile OpenGlProfile,
    MacOsMoltenVkProfile? MoltenVkProfile,
    IReadOnlyList<MacOsNativeLibraryProbe> NativeDylibProbes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Recommendations,
    bool CanRender3DPreview,
    bool CanInspectAndExportAssets);

/// <summary>
/// Models and validates macOS graphics backend capabilities across OpenGL 4.1 Core (Apple ceiling),
/// Vulkan over MoltenVK (<c>VK_KHR_portability_subset</c>), and headless non-graphical inspection/export fallback.
/// </summary>
internal static class MacOsGraphicsBackendDiagnostics
{
    internal const string AppleGlslVersionDirective = "#version 410 core";
    internal const string PortabilitySubsetExtension = "VK_KHR_portability_subset";

    internal static readonly string[] DefaultMoltenVkLibraryNames =
    [
        "libvulkan.1.dylib",
        "libvulkan.dylib",
        "libMoltenVK.dylib"
    ];

    internal static MacOsDepthFormatMapping MapDepthFormat(string requestedFormat, bool isAppleSiliconOrMetal)
    {
        bool isD24 = requestedFormat.Contains("D24", StringComparison.OrdinalIgnoreCase)
            || requestedFormat.Contains("DEPTH24", StringComparison.OrdinalIgnoreCase);
        if (isD24)
        {
            // Apple GPUs do not natively support packed D24_UNORM_S8_UINT in Metal; promote to D32F_S8.
            return new MacOsDepthFormatMapping(
                requestedFormat,
                isAppleSiliconOrMetal ? "MTLPixelFormatDepth32Float_Stencil8" : "MTLPixelFormatDepth24Unorm_Stencil8",
                isAppleSiliconOrMetal ? "VK_FORMAT_D32_SFLOAT_S8_UINT" : "VK_FORMAT_D24_UNORM_S8_UINT",
                RequiresFallbackFromD24: isAppleSiliconOrMetal);
        }

        bool hasStencil = requestedFormat.Contains("S8", StringComparison.OrdinalIgnoreCase)
            || requestedFormat.Contains("STENCIL", StringComparison.OrdinalIgnoreCase);
        return new MacOsDepthFormatMapping(
            requestedFormat,
            hasStencil ? "MTLPixelFormatDepth32Float_Stencil8" : "MTLPixelFormatDepth32Float",
            hasStencil ? "VK_FORMAT_D32_SFLOAT_S8_UINT" : "VK_FORMAT_D32_SFLOAT",
            RequiresFallbackFromD24: false);
    }

    internal static MacOsOpenGl41Profile EvaluateOpenGl41Profile(
        OpenGlContextCapabilities? caps,
        int maxColorAttachments = 8,
        int maxFragmentTextureUnits = 16,
        int maxCombinedTextureUnits = 80)
    {
        if (caps == null)
        {
            return new MacOsOpenGl41Profile(
                MajorVersion: 4,
                MinorVersion: 1,
                GlslVersionDirective: AppleGlslVersionDirective,
                SupportsComputeShaders: false,
                SupportsShaderStorageBuffers: false,
                SupportsImageLoadStore: false,
                MaxColorAttachments: Math.Min(maxColorAttachments, 8),
                MaxFragmentTextureImageUnits: Math.Min(maxFragmentTextureUnits, 16),
                MaxCombinedTextureImageUnits: Math.Min(maxCombinedTextureUnits, 80),
                ExceedsAppleCeiling: false);
        }

        var c = caps.Value;
        bool exceeds = c.MajorVersion > 4 || (c.MajorVersion == 4 && c.MinorVersion > 1);
        return new MacOsOpenGl41Profile(
            MajorVersion: Math.Min(c.MajorVersion, 4),
            MinorVersion: c.MajorVersion > 4 ? 1 : Math.Min(c.MinorVersion, 1),
            GlslVersionDirective: AppleGlslVersionDirective,
            SupportsComputeShaders: false,
            SupportsShaderStorageBuffers: false,
            SupportsImageLoadStore: false,
            MaxColorAttachments: Math.Max(1, Math.Min(maxColorAttachments, 8)),
            MaxFragmentTextureImageUnits: Math.Max(16, maxFragmentTextureUnits),
            MaxCombinedTextureImageUnits: Math.Max(48, maxCombinedTextureUnits),
            ExceedsAppleCeiling: exceeds);
    }

    internal static MacOsMoltenVkProfile EvaluateMoltenVkProfile(
        VulkanContextCapabilities? caps,
        bool useMetalArgumentBuffers = true,
        bool isAppleSilicon = true)
    {
        bool supportsCompute = caps?.SupportsCompute ?? true;
        bool supportsBc = caps?.SupportsTextureCompressionBc ?? true;
        return new MacOsMoltenVkProfile(
            PortabilitySubsetRequired: true,
            SupportsComputeShaders: supportsCompute,
            UsesMetalArgumentBuffers: useMetalArgumentBuffers,
            MaxBoundDescriptorSets: useMetalArgumentBuffers ? 8 : 4,
            MaxPerStageSampledImages: useMetalArgumentBuffers ? 128 : 31,
            MaxPerStageUniformBuffers: useMetalArgumentBuffers ? 31 : 12,
            MaxPerStageStorageBuffers: useMetalArgumentBuffers ? 31 : 8,
            SupportsBcTextureCompression: supportsBc,
            Depth24Mapping: MapDepthFormat("D24_UNORM_S8_UINT", isAppleSilicon),
            Depth32FloatMapping: MapDepthFormat("D32_SFLOAT", isAppleSilicon));
    }

    internal static IReadOnlyList<string> BuildNativeDylibCandidatePaths(
        string? dyldLibraryPath = null,
        string? vulkanSdkPath = null,
        string? appBaseDirectory = null)
    {
        var candidates = new List<string>();
        var dirs = new List<string>();

        if (!string.IsNullOrWhiteSpace(appBaseDirectory))
        {
            dirs.Add(appBaseDirectory);
        }
        if (!string.IsNullOrWhiteSpace(dyldLibraryPath))
        {
            foreach (string part in dyldLibraryPath.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                dirs.Add(part);
            }
        }
        if (!string.IsNullOrWhiteSpace(vulkanSdkPath))
        {
            dirs.Add(Path.Combine(vulkanSdkPath, "lib"));
        }

        dirs.Add("/opt/homebrew/lib");
        dirs.Add("/usr/local/lib");
        dirs.Add("/Library/Frameworks/vulkan.framework/Versions/Current");

        foreach (string dir in dirs)
        {
            foreach (string name in DefaultMoltenVkLibraryNames)
            {
                candidates.Add(Path.Combine(dir, name));
            }
        }

        return candidates;
    }

    internal static MacOsBackendDiagnosticReport Diagnose(
        OpenGlContextCapabilities? openGlCaps = null,
        VulkanContextCapabilities? vulkanCaps = null,
        bool? isMacOsOverride = null,
        string? architectureOverride = null,
        bool preferMoltenVk = true,
        bool useMetalArgumentBuffers = true,
        Func<string, bool>? fileExistsProbe = null,
        string? dyldLibraryPath = null,
        string? vulkanSdkPath = null,
        string? appBaseDirectory = null)
    {
        bool isMacOs = isMacOsOverride ?? OperatingSystem.IsMacOS();
        string arch = architectureOverride ?? RuntimeInformation.ProcessArchitecture.ToString();
        bool isAppleSilicon = arch.Contains("Arm", StringComparison.OrdinalIgnoreCase);

        var candidatePaths = BuildNativeDylibCandidatePaths(dyldLibraryPath, vulkanSdkPath, appBaseDirectory);
        var probes = new List<MacOsNativeLibraryProbe>(candidatePaths.Count);
        bool anyDylibFound = false;
        Func<string, bool> exists = fileExistsProbe ?? File.Exists;
        for (int i = 0; i < candidatePaths.Count; i++)
        {
            bool found = exists(candidatePaths[i]);
            probes.Add(new MacOsNativeLibraryProbe(candidatePaths[i], found));
            if (found) anyDylibFound = true;
        }

        var glProfile = EvaluateOpenGl41Profile(openGlCaps);
        var warnings = new List<string>();
        var recommendations = new List<string>();

        bool hasMoltenVk = vulkanCaps != null || anyDylibFound;
        bool hasOpenGl = openGlCaps != null;
        MacOsMoltenVkProfile? mvkProfile = hasMoltenVk
            ? EvaluateMoltenVkProfile(vulkanCaps, useMetalArgumentBuffers, isAppleSilicon)
            : null;

        MacOsGraphicsBackendKind selected;
        MacOsComputeFallbackMode computeFallback;

        if (preferMoltenVk && hasMoltenVk)
        {
            selected = MacOsGraphicsBackendKind.VulkanMoltenVk;
            computeFallback = mvkProfile!.Value.SupportsComputeShaders
                ? MacOsComputeFallbackMode.NativeGpuCompute
                : MacOsComputeFallbackMode.CpuReferenceFallback;
            warnings.Add($"MoltenVK requires instance/device extension '{PortabilitySubsetExtension}'.");
            if (mvkProfile.Value.Depth24Mapping.RequiresFallbackFromD24)
            {
                warnings.Add("Depth24_Stencil8 is mapped to Depth32Float_Stencil8 on Metal/Apple Silicon.");
            }
            if (!mvkProfile.Value.UsesMetalArgumentBuffers)
            {
                warnings.Add("Metal argument buffers are disabled; descriptor limits are constrained (4 sets, 31 sampled images/stage).");
            }
        }
        else if (hasOpenGl)
        {
            selected = MacOsGraphicsBackendKind.OpenGl41Core;
            computeFallback = hasMoltenVk
                ? MacOsComputeFallbackMode.MoltenVkPreferred
                : MacOsComputeFallbackMode.CpuReferenceFallback;
            warnings.Add("macOS OpenGL is capped at 4.1 Core (GLSL #version 410 core); GL 4.3 compute shaders, SSBOs, and image load/store are unavailable.");
            if (glProfile.ExceedsAppleCeiling)
            {
                warnings.Add($"Reported OpenGL context {openGlCaps!.Value.MajorVersion}.{openGlCaps.Value.MinorVersion} exceeds Apple's 4.1 Core ceiling.");
            }
            recommendations.Add("Install MoltenVK / Vulkan SDK for compute shader support, or rely on CPU-compute fallback for post-FX and deferred lighting.");
        }
        else
        {
            selected = MacOsGraphicsBackendKind.HeadlessInspectionFallback;
            computeFallback = MacOsComputeFallbackMode.UnavailableHeadless;
            warnings.Add("No GPU context (MoltenVK or OpenGL 4.1 Core) is available; falling back to non-graphical asset inspection and export.");
            recommendations.Add("Run in headless inspection/export mode, or provide libvulkan.1.dylib / libMoltenVK.dylib via VULKAN_SDK or Homebrew.");
        }

        return new MacOsBackendDiagnosticReport(
            IsMacOsHost: isMacOs,
            Architecture: arch,
            SelectedBackend: selected,
            ComputeFallback: computeFallback,
            OpenGlProfile: glProfile,
            MoltenVkProfile: mvkProfile,
            NativeDylibProbes: probes,
            Warnings: warnings,
            Recommendations: recommendations,
            CanRender3DPreview: selected is MacOsGraphicsBackendKind.VulkanMoltenVk or MacOsGraphicsBackendKind.OpenGl41Core,
            CanInspectAndExportAssets: true);
    }
}
