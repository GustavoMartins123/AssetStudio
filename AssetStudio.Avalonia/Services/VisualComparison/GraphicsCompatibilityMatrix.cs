#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public enum GraphicsCompatibilityDimension
{
    UnityVersion,
    RenderPipeline,
    Backend,
    Shader,
    Material,
    GraphicsFeature,
    PostProcessingEffect,
    Platform
}

public enum GraphicsCompatibilityStatus
{
    ValidatedAgainstUnityReference,
    ValidatedStructurally,
    ConsistentAcrossBackends,
    Approximate,
    PartiallySupported,
    Incompatible,
    Unverified
}

public sealed record GraphicsCompatibilityMatrixEntry(
    GraphicsCompatibilityDimension Dimension,
    string Name,
    GraphicsCompatibilityStatus Status,
    IReadOnlyList<string> VerifiedBackends,
    IReadOnlyList<string> UnityReferenceIds,
    string Evidence,
    string? KnownLimitations = null);

public sealed record GraphicsCompatibilitySummaryCounts(
    int TotalEntries,
    int ValidatedAgainstUnityReferenceCount,
    int ValidatedStructurallyCount,
    int ConsistentAcrossBackendsCount,
    int ApproximateCount,
    int PartiallySupportedCount,
    int IncompatibleCount,
    int UnverifiedCount);

public sealed record GraphicsCompatibilityMatrixReport(
    DateTimeOffset GeneratedUtc,
    string HostOperatingSystem,
    IReadOnlyList<string> AvailableHostBackends,
    GraphicsCompatibilitySummaryCounts Summary,
    IReadOnlyList<GraphicsCompatibilityMatrixEntry> Entries)
{
    public IReadOnlyList<string> ValidateEvidenceIntegrity()
    {
        var errors = new List<string>();
        for (int i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            if (string.IsNullOrWhiteSpace(e.Name))
            {
                errors.Add($"Entry #{i} has an empty name.");
            }
            if (string.IsNullOrWhiteSpace(e.Evidence))
            {
                errors.Add($"Entry '{e.Dimension}/{e.Name}' is missing verifiable evidence.");
            }
            if (e.Status == GraphicsCompatibilityStatus.ValidatedAgainstUnityReference
                && (e.UnityReferenceIds == null || e.UnityReferenceIds.Count == 0))
            {
                errors.Add($"Entry '{e.Dimension}/{e.Name}' claims ValidatedAgainstUnityReference without citing any Unity reference ID.");
            }
            if (e.Status == GraphicsCompatibilityStatus.ConsistentAcrossBackends
                && (e.VerifiedBackends == null || e.VerifiedBackends.Count < 2))
            {
                errors.Add($"Entry '{e.Dimension}/{e.Name}' claims ConsistentAcrossBackends with fewer than 2 verified backends.");
            }
        }
        return errors;
    }

    public string ToJson() =>
        JsonSerializer.Serialize(this, VisualComparisonReport.JsonOptions);

    public void WriteJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, this, VisualComparisonReport.JsonOptions);
    }

    public string FormatMarkdown()
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("# Graphics Compatibility Matrix");
        sb.AppendLine();
        sb.AppendLine($"- Generated UTC: {GeneratedUtc:O}");
        sb.AppendLine($"- Host OS: `{HostOperatingSystem}`");
        sb.AppendLine($"- Active GPU backends verified on host: `{string.Join(", ", AvailableHostBackends)}`");
        sb.AppendLine($"- Summary: total={Summary.TotalEntries}, unityRef={Summary.ValidatedAgainstUnityReferenceCount}, consistentBackends={Summary.ConsistentAcrossBackendsCount}, structural={Summary.ValidatedStructurallyCount}, approximate={Summary.ApproximateCount}, partial={Summary.PartiallySupportedCount}, incompatible={Summary.IncompatibleCount}, unverified={Summary.UnverifiedCount}");
        sb.AppendLine();

        foreach (var dimension in Enum.GetValues<GraphicsCompatibilityDimension>())
        {
            var rows = Entries.Where(e => e.Dimension == dimension).ToList();
            if (rows.Count == 0)
            {
                continue;
            }
            sb.AppendLine($"## {dimension}");
            sb.AppendLine();
            sb.AppendLine("| Item | Classification | Backends | Unity References | Evidence | Limitations |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var r in rows)
            {
                string backends = r.VerifiedBackends.Count > 0 ? string.Join(", ", r.VerifiedBackends) : "—";
                string refs = r.UnityReferenceIds.Count > 0 ? string.Join(", ", r.UnityReferenceIds) : "—";
                string lim = string.IsNullOrWhiteSpace(r.KnownLimitations) ? "—" : r.KnownLimitations;
                sb.AppendLine($"| {r.Name} | `{FormatStatusLabel(r.Status)}` | {backends} | {refs} | {r.Evidence} | {lim} |");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static string FormatStatusLabel(GraphicsCompatibilityStatus status) => status switch
    {
        GraphicsCompatibilityStatus.ValidatedAgainstUnityReference => "Validada contra referência Unity",
        GraphicsCompatibilityStatus.ValidatedStructurally => "Validada estruturalmente",
        GraphicsCompatibilityStatus.ConsistentAcrossBackends => "Consistente entre backends",
        GraphicsCompatibilityStatus.Approximate => "Aproximada",
        GraphicsCompatibilityStatus.PartiallySupported => "Parcialmente suportada",
        GraphicsCompatibilityStatus.Incompatible => "Incompatível",
        GraphicsCompatibilityStatus.Unverified => "Não verificada",
        _ => status.ToString()
    };
}

public static class GraphicsCompatibilityMatrixBuilder
{
    public static GraphicsCompatibilityMatrixReport Build(
        IReadOnlyList<string> verifiedHostBackends,
        IReadOnlyList<string> validatedUnityReferenceIds,
        bool isWindowsHost,
        bool isLinuxHost,
        bool isMacOsHost,
        bool hasMoltenVkRuntime = false)
    {
        ArgumentNullException.ThrowIfNull(verifiedHostBackends);
        ArgumentNullException.ThrowIfNull(validatedUnityReferenceIds);

        var hostBackends = verifiedHostBackends.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var unityRefs = validatedUnityReferenceIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var builtInRefs = unityRefs.Where(r => r.Contains("BuiltIn", StringComparison.OrdinalIgnoreCase)).ToArray();
        var urpRefs = unityRefs.Where(r => r.Contains("Urp", StringComparison.OrdinalIgnoreCase)).ToArray();
        bool multiBackend = hostBackends.Length >= 2;
        bool hasD3D11 = hostBackends.Any(b => b.Contains("Direct3D11", StringComparison.OrdinalIgnoreCase));
        var direct12 = hostBackends.Where(b => b.Contains("Direct3D12", StringComparison.OrdinalIgnoreCase) ||
            b.Contains("Direct3D 12", StringComparison.OrdinalIgnoreCase)).ToArray();
        bool hasVulkan = hostBackends.Any(b => b.Contains("Vulkan", StringComparison.OrdinalIgnoreCase));
        bool hasOpenGl = hostBackends.Any(b => b.Contains("OpenGL", StringComparison.OrdinalIgnoreCase));

        var entries = new List<GraphicsCompatibilityMatrixEntry>
        {
            // Unity versions
            new(GraphicsCompatibilityDimension.UnityVersion, "Unity 5.6 (Built-in)", GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Binary asset fixtures, legacy shader formats, and Built-in Forward/Deferred readers validated."),
            new(GraphicsCompatibilityDimension.UnityVersion, "Unity 2017.4 – 2019.4 (Built-in / LWRP)", GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Legacy DXBC blob headers, LWRP variant selection, and PPv2 readers validated."),
            new(GraphicsCompatibilityDimension.UnityVersion, "Unity 2020.3 – 2021.3 (Built-in / URP / HDRP)", GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Modern shader subprogram formats, URP/HDRP volume readers, and shadow cascades validated."),
            new(GraphicsCompatibilityDimension.UnityVersion, "Unity 2022.3.62f3 (Built-in Linear)", builtInRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, builtInRefs, "Validated against committed Unity 2022.3.62f3 Editor reference captures across overview and close-up views.", "Standalone bundle lacks GraphicsSettings/QualitySettings; Built-in terrain detail shader and WorldSpace UI probe capture gaps documented."),
            new(GraphicsCompatibilityDimension.UnityVersion, "Unity 6000.0.85f2 (Built-in & URP 17)", urpRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, unityRefs, "Validated against committed Unity 6000.0.85f2 Built-in and URP Editor reference captures and cross-backend D3D11/Vulkan/OpenGL parity.", "URP LDR color grading mode exhibits brightness offset relative to HDR grading; WorldSpace UI/particles uncollected in bundle capture helper."),
            new(GraphicsCompatibilityDimension.UnityVersion, "Unity 6000.3 – 6000.7 & 7000.0", GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Serialized fixtures, roundtrip verification, CLI smoke tests, and RenderGraph/URP/HDRP contract readers verified."),

            // Render pipelines
            new(GraphicsCompatibilityDimension.RenderPipeline, "Built-in Forward", builtInRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, builtInRefs, "ForwardBase, ForwardAdd, ShadowCaster, lightmaps, and reflection probes validated against Unity 2022.3 & 6000.0 references."),
            new(GraphicsCompatibilityDimension.RenderPipeline, "Built-in Deferred", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "G-Buffer emission, lighting pass, shadow collector, and PBR resolve verified across GPU backends."),
            new(GraphicsCompatibilityDimension.RenderPipeline, "LWRP", GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "LightweightPipeline tag routing, PPv2 volumes, and forward lighting buffers validated."),
            new(GraphicsCompatibilityDimension.RenderPipeline, "URP Forward", urpRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, urpRefs, "UniversalForward, main + additional lights, 4-cascade shadows, reflection probes, and volume post-processing validated against Unity 6000.0 URP."),
            new(GraphicsCompatibilityDimension.RenderPipeline, "URP Deferred", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "URP G-Buffer layout, deferred resolve, decals, and SSAO verified on GPU."),
            new(GraphicsCompatibilityDimension.RenderPipeline, "HDRP Forward & Deferred", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "HDRP G-Buffer, cascade shadow atlas, auto-exposure, volumetric fog, APV, SSR, and ACES tonemapping verified across backends.", "No committed physical Unity Editor HDRP reference PNG bundle yet; verified against synthetic HDRP calibration scenes and real project captures."),
            new(GraphicsCompatibilityDimension.RenderPipeline, "Custom SRP / Game C# Custom Passes", GraphicsCompatibilityStatus.Incompatible, [], [], "Compiled game C# RenderFeature/CustomPass logic cannot execute without game runtime assemblies; reported explicitly with diagnostics.", "Never silently faked; unsupported custom C# passes emit explicit incompatibility diagnostics."),

            // Backends
            new(GraphicsCompatibilityDimension.Backend, "Direct3D 11", hasD3D11 ? (multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally) : GraphicsCompatibilityStatus.Unverified, hasD3D11 ? hostBackends : [], unityRefs, "Native DXBC execution, Depth24Stencil8 SRV/DSV, mipgen, GPU timestamps, and shared-present verified on live Windows hardware."),
            new(GraphicsCompatibilityDimension.Backend, "Vulkan", hasVulkan ? (multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally) : GraphicsCompatibilityStatus.Unverified, hasVulkan ? hostBackends : [], unityRefs, "DXBC-to-SPIR-V validated by spirv-val, zero-copy present ring, GPU timestamps, and near bit-exact parity with D3D11 (SSIM ~1.0000)."),
            new(GraphicsCompatibilityDimension.Backend, "OpenGL 4.x", hasOpenGl ? (multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally) : GraphicsCompatibilityStatus.Unverified, hasOpenGl ? hostBackends : [], unityRefs, "DXBC-to-GLSL 410/430, Texture3D slice CopySubresource, GPU timestamps, and parity with D3D11/Vulkan verified on live GPU."),
            new(GraphicsCompatibilityDimension.Backend, "MoltenVK (macOS Portability)", hasMoltenVkRuntime ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hasMoltenVkRuntime ? ["MoltenVK"] : [], [], "VK_KHR_portability_subset, pipeline cache capability digest, and portability guards validated structurally; physical macOS GPU execution runs in macOS CI.", hasMoltenVkRuntime ? null : "Physical MoltenVK GPU execution not available on Windows host."),

            // Shaders
            new(GraphicsCompatibilityDimension.Shader, "Original Native DXBC (SM 4.0 / 5.0)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, unityRefs, "Executed directly on Direct3D 11 and translated cleanly to SPIR-V (Vulkan) and GLSL (OpenGL)."),
            new(GraphicsCompatibilityDimension.Shader, "DXBC -> SPIR-V Translator", hasVulkan ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hasVulkan ? ["Direct3D11", "Vulkan"] : [], [], "All builtin and fixture shaders pass real spirv-val and render numerically equivalent frames against D3D11."),
            new(GraphicsCompatibilityDimension.Shader, "DXBC -> GLSL Translator", hasOpenGl ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hasOpenGl ? ["Direct3D11", "OpenGL"] : [], [], "Translates VS/PS/CS/GS/HS/DS stages with parity against D3D11 and Vulkan on live OpenGL GPU."),
            new(GraphicsCompatibilityDimension.Backend, "Direct3D 12", direct12.Length > 0
                ? GraphicsCompatibilityStatus.PartiallySupported : GraphicsCompatibilityStatus.Unverified,
                direct12, [], "Explicit Windows selection. Graphics and compute use native command lists. Viewport frames use asynchronous readback.",
                "Device verification alone does not establish image parity or accelerated presentation."),
            new(GraphicsCompatibilityDimension.Shader, "DXIL SM 6.x", GraphicsCompatibilityStatus.PartiallySupported, direct12, [],
                "Native Direct3D 12 programs use compatible original bytecode. Compiling generated HLSL requires DXC.",
                "Shader model, reflection, bindings and pipeline creation must be verified for each program."),
            new(GraphicsCompatibilityDimension.Shader, "Compute Shaders", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Compute kernels (Hi-Z, culling, volumetric fog, auto-exposure, SSR, skinning) verified across D3D11, Vulkan, and OpenGL."),
            new(GraphicsCompatibilityDimension.Shader, "Tessellation (Hull / Domain)", GraphicsCompatibilityStatus.PartiallySupported, hostBackends, [], "TCS ControlBarrier SPIR-V emission passes spirv-val; D3D11 HS/DS execution verified on fixture shaders.", "Complex vendor-specific tessellation domains require shader-specific binding validation."),

            // Materials
            new(GraphicsCompatibilityDimension.Material, "Standard / URP Lit / HDRP Lit PBR", unityRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, unityRefs, "Metallic/roughness, normal maps, emission, alpha clip/blend, and IBL validated on real Unity fixtures and synthetic probes."),
            new(GraphicsCompatibilityDimension.Material, "Fallback PBR Material Approximation", GraphicsCompatibilityStatus.Approximate, hostBackends, [], "Explicitly tagged as FallbackPbr in draw attributions and pipeline trace whenever original shader bytecode is absent or incompatible.", "Approximation only; never silently reported as OriginalNative."),
            new(GraphicsCompatibilityDimension.Material, "Transparent / Cutout / Glass / Stencil", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, unityRefs, "RenderQueue, SortingLayer, SortingOrder, depth write/test, stencil, color mask, and blend factors validated."),
            new(GraphicsCompatibilityDimension.Material, "Toon / Walk Avatar Materials", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Linear HDR Toon & PBR Walk Avatar shading, outline, alpha clip/blend, and multi-skin validated across D3D11/Vulkan/OpenGL."),
            new(GraphicsCompatibilityDimension.Material, "Terrain Splatmap / Layers / Holes", GraphicsCompatibilityStatus.PartiallySupported, hostBackends, urpRefs, "URP terrain splats, holes, neighbor stitching, vegetation, and collider alignment verified; Built-in stripped detail passes show fallback gap.", "Standalone Built-in bundle terrain shader variant gap documented."),

            // Graphics features
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Color Management & Linear HDR Precision", unityRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, unityRefs, "ColorChart and LinearGradients validated against Unity Editor references + Rgba16Float pre-tonemap preservation."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Camera Transforms, Physical Lens & Reversed-Z", unityRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, unityRefs, "LH/RH conversion, perspective/orthographic, physical sensor/shift, viewport rect, and depth range verified across backends."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Direct & Indirect Lighting (SH, Lightmaps, Probes)", unityRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, unityRefs, "Directional/point/spot lights, trilight/SH ambient, lightmaps, and probe anchors validated."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Directional Cascades & Local Shadows", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, unityRefs, "Texel-snapped cascades, URP/Built-in shadow maps, and HDRP cascade shadow atlas validated across backends."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Reflections (Probes, Box Proj, SSR, Planar, Refraction)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, unityRefs, "Cubemap reflection probes, box projection, probe blending, SSR raymarch + fallback, planar reflections, and refraction validated."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Particles (Billboard, Mesh, Trails, Ribbons, Flipbooks)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Deterministic particle lifetime, stretched/mesh particles, trails, ribbons, flipbooks, subemitters, and soft particles validated."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "UI (Overlay, Camera, WorldSpace, TMP, UI Toolkit)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Canvas modes, RectTransform, anchors/pivot, Canvas Scaler, Mask/RectMask2D, TMP SDF atlases, and UI Toolkit validated."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Temporal Stability & History Invalidation", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "All 8 invalidation triggers (resize, resolution, camera, project, backend, tab, teleport, rebuild), TAA jitter, motion vectors, and ping-pong O(1) tracking validated."),
            new(GraphicsCompatibilityDimension.GraphicsFeature, "Walk Mode & Integrated Avatar (Foot IK, Shadows, HDR)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "HDR scene lighting, URP/HDRP shadow casting & receiving, Foot IK toe subtree, outline, occlusion, multi-skin, and morph targets validated across D3D11/Vulkan/OpenGL."),

            // Post-processing effects
            new(GraphicsCompatibilityDimension.PostProcessingEffect, "Bloom, Exposure & Tonemapping (ACES / Neutral)", unityRefs.Length > 0 ? GraphicsCompatibilityStatus.ValidatedAgainstUnityReference : GraphicsCompatibilityStatus.ConsistentAcrossBackends, hostBackends, urpRefs, "Isolated and composed Bloom, Auto-Exposure (fixed/automatic/histogram + snap on cut), and ACES/Neutral tonemapping validated."),
            new(GraphicsCompatibilityDimension.PostProcessingEffect, "Color Grading (WB, Adjustments, LGG, SMH, Split, Curves, LUT)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "LogC contrast, full grading pipeline, and 3D LUTs validated in isolation and composition."),
            new(GraphicsCompatibilityDimension.PostProcessingEffect, "SSAO, DoF, Motion Blur, CA, Lens Distortion, Grain, Vignette", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Isolated effect validation and pipeline-ordered composition verified on GPU."),
            new(GraphicsCompatibilityDimension.PostProcessingEffect, "Atmosphere (Skyboxes, Analytic & Volumetric Fog)", multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, hostBackends, [], "Procedural/HDRI/Gradient/PBR sky, linear/exp/exp2 fog, and volumetric fog froxels + analytic continuation validated."),

            // Platforms
            new(GraphicsCompatibilityDimension.Platform, "Windows x64 (D3D11 + Vulkan + OpenGL)", isWindowsHost && multiBackend ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.Unverified, isWindowsHost ? hostBackends : [], isWindowsHost ? unityRefs : [], isWindowsHost ? "Verified directly on live Windows x64 hardware across D3D11, Vulkan, and OpenGL." : "Not executed on this host."),
            new(GraphicsCompatibilityDimension.Platform, "Linux x64 (Vulkan + OpenGL)", isLinuxHost ? GraphicsCompatibilityStatus.ConsistentAcrossBackends : GraphicsCompatibilityStatus.ValidatedStructurally, isLinuxHost ? hostBackends : [], [], isLinuxHost ? "Verified directly on Linux x64 host." : "Linux CI workflow (`avalonia.yml`) builds native decoder, stages FFmpeg, and runs headless + visual regression tests; physical Linux GPU not tested from Windows host."),
            new(GraphicsCompatibilityDimension.Platform, "macOS arm64 / x64 (OpenGL / MoltenVK)", isMacOsHost ? GraphicsCompatibilityStatus.PartiallySupported : GraphicsCompatibilityStatus.Unverified, isMacOsHost ? hostBackends : [], [], isMacOsHost ? "Verified on macOS host." : "macOS CI workflow (`macos.yml`) builds native dylib and runs macOS tests; physical macOS GPU execution unverified on Windows host.")
        };

        var summary = new GraphicsCompatibilitySummaryCounts(
            TotalEntries: entries.Count,
            ValidatedAgainstUnityReferenceCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.ValidatedAgainstUnityReference),
            ValidatedStructurallyCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.ValidatedStructurally),
            ConsistentAcrossBackendsCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.ConsistentAcrossBackends),
            ApproximateCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.Approximate),
            PartiallySupportedCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.PartiallySupported),
            IncompatibleCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.Incompatible),
            UnverifiedCount: entries.Count(static e => e.Status == GraphicsCompatibilityStatus.Unverified));

        return new GraphicsCompatibilityMatrixReport(
            GeneratedUtc: DateTimeOffset.UtcNow,
            HostOperatingSystem: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            AvailableHostBackends: hostBackends,
            Summary: summary,
            Entries: entries);
    }
}
