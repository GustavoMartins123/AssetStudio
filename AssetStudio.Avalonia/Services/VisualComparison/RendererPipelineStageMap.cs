#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public enum RendererPipelineStageKind
{
    CoordinateConversion,
    Transformation,
    ColorConversion,
    MaterialInterpretation,
    ShaderResolution,
    Lighting,
    Shadows,
    Reflections,
    PostProcessing,
    Composition,
    Presentation
}

public sealed record RendererPipelineStageRecord(
    RendererPipelineStageKind Stage,
    string PrimaryComponents,
    string ActiveMode,
    string InputsSummary,
    string OutputsSummary,
    IReadOnlyList<string> KnownDivergences);

public sealed record RendererPipelineTraceReport(
    string BackendName,
    bool IsSoftwareBackend,
    string RenderPipeline,
    int RealShaderDrawCount,
    int FallbackPbrDrawCount,
    IReadOnlyList<RendererPipelineStageRecord> Stages,
    ShaderExecutionMode ExecutionMode = ShaderExecutionMode.OriginalNative,
    int OriginalNativeDrawCount = 0,
    int CompatibleTranslationDrawCount = 0,
    IReadOnlyList<ShaderVariantIncompatibility>? Incompatibilities = null,
    IReadOnlyList<Scene3DRendererFeatureDescriptor>? RendererFeatures = null)
{
    public IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? HdrpCustomPasses { get; init; }

    public IReadOnlyList<Scene3DRendererFeatureDescriptor> UnavailableCustomFeatures
    {
        get
        {
            List<Scene3DRendererFeatureDescriptor>? unavailable = null;
            if (RendererFeatures is { Count: > 0 })
            {
                for (int i = 0; i < RendererFeatures.Count; i++)
                {
                    var feature = RendererFeatures[i];
                    if (feature != null && feature.SupportKind == Scene3DRendererFeatureSupportKind.UnavailableCustomLogic)
                    {
                        unavailable ??= new List<Scene3DRendererFeatureDescriptor>();
                        unavailable.Add(feature);
                    }
                }
            }
            if (HdrpCustomPasses is { Count: > 0 })
            {
                for (int i = 0; i < HdrpCustomPasses.Count; i++)
                {
                    var pass = HdrpCustomPasses[i];
                    if (pass != null && pass.SupportKind == Scene3DRendererFeatureSupportKind.UnavailableCustomLogic)
                    {
                        unavailable ??= new List<Scene3DRendererFeatureDescriptor>();
                        unavailable.Add(new Scene3DRendererFeatureDescriptor(
                            Name: pass.Name,
                            ClassName: pass.ClassName,
                            AssemblyName: pass.AssemblyName,
                            Kind: Scene3DUrpFeatureKind.UnknownCustom,
                            RenderPassEvent: pass.InjectionPoint,
                            OrderIndex: pass.OrderIndex,
                            IsActive: pass.IsActive,
                            SupportKind: pass.SupportKind,
                            Detail: pass.Detail));
                    }
                }
            }
            return unavailable ?? (IReadOnlyList<Scene3DRendererFeatureDescriptor>)Array.Empty<Scene3DRendererFeatureDescriptor>();
        }
    }
}

public static class RendererPipelineTracer
{
    public static RendererPipelineTraceReport CaptureSceneTrace(
        ShaderPreviewBackendKind backendKind,
        string deviceName,
        bool isSoftwareBackend,
        Scene3DEffectiveLighting? sceneLighting,
        bool enableShadows,
        bool enableSkybox,
        bool enableFog,
        bool unifiedMode,
        bool captureHdrPixels,
        string colorSpace = "Linear",
        string? renderPipeline = null,
        int realShaderDrawCount = 0,
        int fallbackPbrDrawCount = 0,
        bool hasActiveReflections = false,
        bool hasPlanarReflections = false,
        int shadowCascades = 1,
        bool hasActiveParticles = false,
        bool hasActiveTerrain = false,
        bool hasActiveWorldSpaceUi = false,
        bool hasActivePostProcessing = false,
        string? tonemappingMode = null,
        ShaderExecutionMode? executionMode = null,
        int originalNativeDrawCount = 0,
        int compatibleTranslationDrawCount = 0,
        IReadOnlyList<ShaderVariantIncompatibility>? incompatibilities = null,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? rendererFeatures = null) =>
        CaptureSceneTraceCore(
            backendKind: backendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftwareBackend,
            sceneLighting: sceneLighting,
            enableShadows: enableShadows,
            enableSkybox: enableSkybox,
            enableFog: enableFog,
            unifiedMode: unifiedMode,
            captureHdrPixels: captureHdrPixels,
            colorSpace: colorSpace,
            renderPipeline: renderPipeline,
            realShaderDrawCount: realShaderDrawCount,
            fallbackPbrDrawCount: fallbackPbrDrawCount,
            hasActiveReflections: hasActiveReflections,
            hasPlanarReflections: hasPlanarReflections,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasActiveParticles,
            hasActiveTerrain: hasActiveTerrain,
            hasActiveWorldSpaceUi: hasActiveWorldSpaceUi,
            hasActivePostProcessing: hasActivePostProcessing,
            tonemappingMode: tonemappingMode,
            executionMode: executionMode,
            originalNativeDrawCount: originalNativeDrawCount,
            compatibleTranslationDrawCount: compatibleTranslationDrawCount,
            incompatibilities: incompatibilities,
            rendererFeatures: rendererFeatures,
            hdrpCustomPasses: null);

    public static RendererPipelineTraceReport CaptureSceneTrace(
        ShaderPreviewBackendKind backendKind,
        string deviceName,
        bool isSoftwareBackend,
        Scene3DEffectiveLighting? sceneLighting,
        bool enableShadows,
        bool enableSkybox,
        bool enableFog,
        bool unifiedMode,
        bool captureHdrPixels,
        IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? hdrpCustomPasses,
        string colorSpace = "Linear",
        string? renderPipeline = null,
        int realShaderDrawCount = 0,
        int fallbackPbrDrawCount = 0,
        bool hasActiveReflections = false,
        bool hasPlanarReflections = false,
        int shadowCascades = 1,
        bool hasActiveParticles = false,
        bool hasActiveTerrain = false,
        bool hasActiveWorldSpaceUi = false,
        bool hasActivePostProcessing = false,
        string? tonemappingMode = null,
        ShaderExecutionMode? executionMode = null,
        int originalNativeDrawCount = 0,
        int compatibleTranslationDrawCount = 0,
        IReadOnlyList<ShaderVariantIncompatibility>? incompatibilities = null,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? rendererFeatures = null) =>
        CaptureSceneTraceCore(
            backendKind: backendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftwareBackend,
            sceneLighting: sceneLighting,
            enableShadows: enableShadows,
            enableSkybox: enableSkybox,
            enableFog: enableFog,
            unifiedMode: unifiedMode,
            captureHdrPixels: captureHdrPixels,
            colorSpace: colorSpace,
            renderPipeline: renderPipeline,
            realShaderDrawCount: realShaderDrawCount,
            fallbackPbrDrawCount: fallbackPbrDrawCount,
            hasActiveReflections: hasActiveReflections,
            hasPlanarReflections: hasPlanarReflections,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasActiveParticles,
            hasActiveTerrain: hasActiveTerrain,
            hasActiveWorldSpaceUi: hasActiveWorldSpaceUi,
            hasActivePostProcessing: hasActivePostProcessing,
            tonemappingMode: tonemappingMode,
            executionMode: executionMode,
            originalNativeDrawCount: originalNativeDrawCount,
            compatibleTranslationDrawCount: compatibleTranslationDrawCount,
            incompatibilities: incompatibilities,
            rendererFeatures: rendererFeatures,
            hdrpCustomPasses: hdrpCustomPasses);

    private static RendererPipelineTraceReport CaptureSceneTraceCore(
        ShaderPreviewBackendKind backendKind,
        string deviceName,
        bool isSoftwareBackend,
        Scene3DEffectiveLighting? sceneLighting,
        bool enableShadows,
        bool enableSkybox,
        bool enableFog,
        bool unifiedMode,
        bool captureHdrPixels,
        string colorSpace,
        string? renderPipeline,
        int realShaderDrawCount,
        int fallbackPbrDrawCount,
        bool hasActiveReflections,
        bool hasPlanarReflections,
        int shadowCascades,
        bool hasActiveParticles,
        bool hasActiveTerrain,
        bool hasActiveWorldSpaceUi,
        bool hasActivePostProcessing,
        string? tonemappingMode,
        ShaderExecutionMode? executionMode,
        int originalNativeDrawCount,
        int compatibleTranslationDrawCount,
        IReadOnlyList<ShaderVariantIncompatibility>? incompatibilities,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? rendererFeatures,
        IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? hdrpCustomPasses)
    {
        string resolvedPipeline = ResolvePipelineLabel(renderPipeline, sceneLighting);
        bool isHdrp = resolvedPipeline.Contains("HDRP", StringComparison.OrdinalIgnoreCase);
        bool isUrp = resolvedPipeline.Contains("URP", StringComparison.OrdinalIgnoreCase)
            || resolvedPipeline.Contains("LWRP", StringComparison.OrdinalIgnoreCase);
        bool isLinear = !string.Equals(colorSpace, "Gamma", StringComparison.OrdinalIgnoreCase);
        bool hasSceneLights = sceneLighting is { UsingSceneLights: true };
        bool hasFogSetting = enableFog && (sceneLighting?.Environment?.FogEnabled == true || sceneLighting?.Environment?.HeightFog != null);
        bool hasSkyMaterial = enableSkybox && sceneLighting?.Environment?.SkyboxMaterial.IsValid == true;
        var effectiveFeatures = MergeRendererFeatures(
            rendererFeatures ?? sceneLighting?.Environment?.GetRendererFeaturesForCamera(sceneLighting.Camera),
            sceneLighting?.Environment?.GetUnavailableCustomFeatures());
        var effectiveHdrpCustomPasses = hdrpCustomPasses ?? sceneLighting?.Environment?.HdrpCustomPasses;
        string backendDisplay = string.IsNullOrWhiteSpace(deviceName)
            ? backendKind.ToString()
            : $"{backendKind} ({deviceName})";

        string resolvedTonemap = !string.IsNullOrWhiteSpace(tonemappingMode)
            ? tonemappingMode
            : isHdrp
                ? "HDRP Volume Tonemapping"
                : hasActivePostProcessing
                    ? "URP PostFX Tonemapping"
                    : "ACES Filmic Resolve";

        var resolvedExecutionMode = executionMode ?? (
            fallbackPbrDrawCount > 0 && realShaderDrawCount == 0
                ? ShaderExecutionMode.ApproximateInterpretation
                : compatibleTranslationDrawCount > 0 || (realShaderDrawCount > 0 && backendKind != ShaderPreviewBackendKind.Direct3D11 && originalNativeDrawCount == 0)
                    ? ShaderExecutionMode.CompatibleTranslation
                    : ShaderExecutionMode.OriginalNative);

        var stages = new RendererPipelineStageRecord[]
        {
            BuildCoordinateConversionStage(),
            BuildTransformationStage(unifiedMode, isLinear),
            BuildColorConversionStage(resolvedPipeline, isLinear, isHdrp, isUrp),
            BuildMaterialInterpretationStage(realShaderDrawCount, fallbackPbrDrawCount, hasActiveTerrain),
            BuildShaderResolutionStage(backendKind, resolvedPipeline, realShaderDrawCount, fallbackPbrDrawCount, resolvedExecutionMode, originalNativeDrawCount, compatibleTranslationDrawCount, incompatibilities),
            BuildLightingStage(resolvedPipeline, hasSceneLights, sceneLighting, isHdrp),
            BuildShadowsStage(resolvedPipeline, enableShadows, isHdrp, shadowCascades, sceneLighting),
            BuildReflectionsStage(resolvedPipeline, enableSkybox, hasSkyMaterial, hasActiveReflections, hasPlanarReflections, isHdrp),
            BuildPostProcessingStage(resolvedPipeline, hasActivePostProcessing, hasFogSetting, resolvedTonemap, isHdrp),
            BuildCompositionStage(unifiedMode, hasActiveParticles, hasActiveTerrain, hasActiveWorldSpaceUi, isHdrp, isUrp, effectiveFeatures, effectiveHdrpCustomPasses),
            BuildPresentationStage(backendKind, isSoftwareBackend, captureHdrPixels)
        };

        return new RendererPipelineTraceReport(
            BackendName: backendDisplay,
            IsSoftwareBackend: isSoftwareBackend,
            RenderPipeline: resolvedPipeline,
            RealShaderDrawCount: realShaderDrawCount,
            FallbackPbrDrawCount: fallbackPbrDrawCount,
            Stages: stages,
            ExecutionMode: resolvedExecutionMode,
            OriginalNativeDrawCount: originalNativeDrawCount,
            CompatibleTranslationDrawCount: compatibleTranslationDrawCount,
            Incompatibilities: incompatibilities,
            RendererFeatures: effectiveFeatures)
        {
            HdrpCustomPasses = effectiveHdrpCustomPasses
        };
    }

    internal static RendererPipelineTraceReport CaptureSceneTrace(
        ShaderPreviewBackendKind backendKind,
        string deviceName,
        bool isSoftwareBackend,
        Scene3DEffectiveLighting? sceneLighting,
        Scene3DShaderRenderOptions renderOptions,
        string colorSpace = "Linear",
        string? renderPipeline = null,
        int realShaderDrawCount = 0,
        int fallbackPbrDrawCount = 0,
        bool hasActiveReflections = false,
        bool hasPlanarReflections = false,
        int shadowCascades = 1,
        bool hasActiveParticles = false,
        bool hasActiveTerrain = false,
        bool hasActiveWorldSpaceUi = false,
        bool hasActivePostProcessing = false,
        string? tonemappingMode = null,
        ShaderExecutionMode? executionMode = null,
        int originalNativeDrawCount = 0,
        int compatibleTranslationDrawCount = 0,
        IReadOnlyList<ShaderVariantIncompatibility>? incompatibilities = null,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? rendererFeatures = null) =>
        CaptureSceneTraceCore(
            backendKind: backendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftwareBackend,
            sceneLighting: sceneLighting,
            enableShadows: renderOptions.EnableShadows,
            enableSkybox: renderOptions.EnableSkybox,
            enableFog: renderOptions.EnableFog,
            unifiedMode: renderOptions.UnifiedMode,
            captureHdrPixels: renderOptions.CaptureHdrPixels,
            colorSpace: colorSpace,
            renderPipeline: renderPipeline,
            realShaderDrawCount: realShaderDrawCount,
            fallbackPbrDrawCount: fallbackPbrDrawCount,
            hasActiveReflections: hasActiveReflections,
            hasPlanarReflections: hasPlanarReflections,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasActiveParticles,
            hasActiveTerrain: hasActiveTerrain,
            hasActiveWorldSpaceUi: hasActiveWorldSpaceUi,
            hasActivePostProcessing: hasActivePostProcessing,
            tonemappingMode: tonemappingMode,
            executionMode: executionMode,
            originalNativeDrawCount: originalNativeDrawCount,
            compatibleTranslationDrawCount: compatibleTranslationDrawCount,
            incompatibilities: incompatibilities,
            rendererFeatures: rendererFeatures,
            hdrpCustomPasses: null);

    internal static RendererPipelineTraceReport CaptureSceneTrace(
        ShaderPreviewBackendKind backendKind,
        string deviceName,
        bool isSoftwareBackend,
        Scene3DEffectiveLighting? sceneLighting,
        Scene3DShaderRenderOptions renderOptions,
        IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? hdrpCustomPasses,
        string colorSpace = "Linear",
        string? renderPipeline = null,
        int realShaderDrawCount = 0,
        int fallbackPbrDrawCount = 0,
        bool hasActiveReflections = false,
        bool hasPlanarReflections = false,
        int shadowCascades = 1,
        bool hasActiveParticles = false,
        bool hasActiveTerrain = false,
        bool hasActiveWorldSpaceUi = false,
        bool hasActivePostProcessing = false,
        string? tonemappingMode = null,
        ShaderExecutionMode? executionMode = null,
        int originalNativeDrawCount = 0,
        int compatibleTranslationDrawCount = 0,
        IReadOnlyList<ShaderVariantIncompatibility>? incompatibilities = null,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? rendererFeatures = null) =>
        CaptureSceneTraceCore(
            backendKind: backendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftwareBackend,
            sceneLighting: sceneLighting,
            enableShadows: renderOptions.EnableShadows,
            enableSkybox: renderOptions.EnableSkybox,
            enableFog: renderOptions.EnableFog,
            unifiedMode: renderOptions.UnifiedMode,
            captureHdrPixels: renderOptions.CaptureHdrPixels,
            colorSpace: colorSpace,
            renderPipeline: renderPipeline,
            realShaderDrawCount: realShaderDrawCount,
            fallbackPbrDrawCount: fallbackPbrDrawCount,
            hasActiveReflections: hasActiveReflections,
            hasPlanarReflections: hasPlanarReflections,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasActiveParticles,
            hasActiveTerrain: hasActiveTerrain,
            hasActiveWorldSpaceUi: hasActiveWorldSpaceUi,
            hasActivePostProcessing: hasActivePostProcessing,
            tonemappingMode: tonemappingMode,
            executionMode: executionMode,
            originalNativeDrawCount: originalNativeDrawCount,
            compatibleTranslationDrawCount: compatibleTranslationDrawCount,
            incompatibilities: incompatibilities,
            rendererFeatures: rendererFeatures,
            hdrpCustomPasses: hdrpCustomPasses);

    private static IReadOnlyList<Scene3DRendererFeatureDescriptor> MergeRendererFeatures(
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? primary,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? unavailableExtras)
    {
        if ((primary == null || primary.Count == 0) && (unavailableExtras == null || unavailableExtras.Count == 0))
        {
            return Array.Empty<Scene3DRendererFeatureDescriptor>();
        }

        if (unavailableExtras == null || unavailableExtras.Count == 0)
        {
            return primary!;
        }

        var merged = new List<Scene3DRendererFeatureDescriptor>((primary?.Count ?? 0) + unavailableExtras.Count);
        var seen = new HashSet<(string Name, string ClassName, string AssemblyName, int RenderPassEvent, int OrderIndex)>();
        if (primary != null)
        {
            for (int i = 0; i < primary.Count; i++)
            {
                var f = primary[i];
                if (f != null && seen.Add((f.Name, f.ClassName, f.AssemblyName, f.RenderPassEvent, f.OrderIndex)))
                {
                    merged.Add(f);
                }
            }
        }
        for (int i = 0; i < unavailableExtras.Count; i++)
        {
            var f = unavailableExtras[i];
            if (f != null && seen.Add((f.Name, f.ClassName, f.AssemblyName, f.RenderPassEvent, f.OrderIndex)))
            {
                merged.Add(f);
            }
        }
        if (merged.Count > 1)
        {
            merged.Sort(static (a, b) =>
            {
                int cmp = a.RenderPassEvent.CompareTo(b.RenderPassEvent);
                if (cmp != 0) return cmp;
                cmp = a.OrderIndex.CompareTo(b.OrderIndex);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.Name, b.Name);
            });
        }
        return merged;
    }

    private static string ResolvePipelineLabel(string? explicitPipeline, Scene3DEffectiveLighting? sceneLighting)
    {
        if (!string.IsNullOrWhiteSpace(explicitPipeline))
        {
            return explicitPipeline;
        }
        if (sceneLighting?.Environment?.PipelineDescriptor?.Family is { } family && family != RenderPipelineFamily.Unknown)
        {
            return family switch
            {
                RenderPipelineFamily.Hdrp => "HDRP",
                RenderPipelineFamily.Lwrp => "LWRP",
                RenderPipelineFamily.Urp => "URP",
                RenderPipelineFamily.BuiltIn => "Built-in",
                RenderPipelineFamily.CustomSrp => "Custom SRP",
                _ => "Built-in"
            };
        }
        string? envPipeline = sceneLighting?.Environment?.ActiveRenderPipeline;
        if (!string.IsNullOrWhiteSpace(envPipeline))
        {
            return envPipeline;
        }
        string? volumeFamily = sceneLighting?.Environment?.CameraVolumes?.PipelineFamilyName;
        if (!string.IsNullOrWhiteSpace(volumeFamily))
        {
            return volumeFamily;
        }
        if (sceneLighting?.Environment?.HdrpSettings != null)
        {
            return "HDRP";
        }
        if (sceneLighting?.Environment?.UsesUniversalPipeline == true)
        {
            return "URP";
        }
        return "Built-in";
    }

    private static RendererPipelineStageRecord BuildCoordinateConversionStage() =>
        new(
            Stage: RendererPipelineStageKind.CoordinateConversion,
            PrimaryComponents: "Scene3DRenderItem, UrpRenderPipelineProvider.ConvertDirectionRhToLh, SceneRenderer",
            ActiveMode: "RH snapshot to Unity LH (-X mirror) with Reversed-Z projection",
            InputsSummary: "Right-handed scene transforms, camera poses, light directions, and mesh vertices.",
            OutputsSummary: "Left-handed Unity-space matrices, directions, and Reversed-Z clip-space projections.",
            KnownDivergences: Array.Empty<string>());

    private static RendererPipelineStageRecord BuildTransformationStage(bool unifiedMode, bool isLinear) =>
        new(
            Stage: RendererPipelineStageKind.Transformation,
            PrimaryComponents: "SceneRenderer.RenderUnifiedScene, DrawMatrixCache, Scene3DGpuSkinningAndMotion",
            ActiveMode: unifiedMode ? "Unified scene depth-sorted passes" : "Legacy split passes",
            InputsSummary: $"World matrices, camera view/projection, near/far planes; colorSpace={ (isLinear ? "Linear" : "Gamma") }.",
            OutputsSummary: "Object/view/MVP/inverse-transpose matrices and front-to-back or back-to-front draw lists.",
            KnownDivergences: unifiedMode
                ? Array.Empty<string>()
                : new[] { "Legacy split mode does not share a single unified depth buffer across real and fallback draws." });

    private static RendererPipelineStageRecord BuildColorConversionStage(
        string pipeline,
        bool isLinear,
        bool isHdrp,
        bool isUrp)
    {
        var divergences = new List<string>();
        if (!isLinear)
        {
            divergences.Add("Scene color space is Gamma while primary render target executes in Rgba16Float linear space before final resolve.");
        }
        if (!isHdrp && !isUrp)
        {
            divergences.Add("Built-in gamma-space opaque shaders render into an intermediate gamma target and merge into the linear HDR target.");
        }

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.ColorConversion,
            PrimaryComponents: "ExecuteBuiltinGammaMergePass, ResolveFrameEnvironmentAndBakeIbl, TonemapResolve",
            ActiveMode: isHdrp || isUrp
                ? $"HDR Rgba16Float linear pipeline ({pipeline})"
                : "Hybrid HDR Rgba16Float with Built-in gamma intermediate merge",
            InputsSummary: "sRGB/Linear light colors, material scalar/texture inputs, and environment ambient terms.",
            OutputsSummary: "Linear HDR color target prior to tonemapping and sRGB presentation encoding.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildMaterialInterpretationStage(
        int realShaderDrawCount,
        int fallbackPbrDrawCount,
        bool hasActiveTerrain)
    {
        var divergences = new List<string>();
        if (fallbackPbrDrawCount > 0)
        {
            divergences.Add($"{fallbackPbrDrawCount} draw(s) use the Fallback PBR material path instead of original compiled shader bytecode.");
        }
        if (hasActiveTerrain)
        {
            divergences.Add("Terrain materials rely on extracted splat/control textures and may fall back when custom terrain shaders lack compatible variants.");
        }

        string mode = realShaderDrawCount > 0 && fallbackPbrDrawCount > 0
            ? "Mixed (native shaders + fallback PBR)"
            : fallbackPbrDrawCount > 0
                ? "Fallback PBR only"
                : realShaderDrawCount > 0
                    ? "Native compiled shaders"
                    : "Empty draw list";

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.MaterialInterpretation,
            PrimaryComponents: "FallbackPbrMaterialData, HdrpLitMaterial, Scene3DMaterialPreparer",
            ActiveMode: mode,
            InputsSummary: $"Real shader draws={realShaderDrawCount}, Fallback PBR draws={fallbackPbrDrawCount}, terrain={hasActiveTerrain}.",
            OutputsSummary: "Resolved material bindings, texture slots, alpha modes, render queues, and constant buffers.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildShaderResolutionStage(
        ShaderPreviewBackendKind backendKind,
        string pipeline,
        int realShaderDrawCount,
        int fallbackPbrDrawCount,
        ShaderExecutionMode executionMode,
        int originalNativeDrawCount,
        int compatibleTranslationDrawCount,
        IReadOnlyList<ShaderVariantIncompatibility>? incompatibilities)
    {
        var divergences = new List<string>();
        if (compatibleTranslationDrawCount > 0 || (backendKind != ShaderPreviewBackendKind.Direct3D11 && realShaderDrawCount > 0 && originalNativeDrawCount == 0))
        {
            divergences.Add($"Shaders executed via compatible IR translation on {backendKind} (native={originalNativeDrawCount}, translated={compatibleTranslationDrawCount}).");
        }
        if (fallbackPbrDrawCount > 0 && realShaderDrawCount == 0)
        {
            divergences.Add("No original shader pass was active; all visible surfaces used synthesized PBR shaders.");
        }
        if (incompatibilities is { Count: > 0 })
        {
            for (int i = 0; i < incompatibilities.Count; i++)
            {
                var inc = incompatibilities[i];
                divergences.Add($"[{inc.Kind}] {inc.ResourceName}: {inc.Detail}");
            }
        }

        string modeLabel = executionMode switch
        {
            ShaderExecutionMode.OriginalNative => $"{pipeline} original native IR on {backendKind}",
            ShaderExecutionMode.CompatibleTranslation => $"{pipeline} compatible translation on {backendKind} (native={originalNativeDrawCount}, translated={compatibleTranslationDrawCount})",
            ShaderExecutionMode.ApproximateInterpretation => $"{pipeline} approximate PBR interpretation on {backendKind}",
            _ => $"{pipeline} unsupported fallback on {backendKind}"
        };

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.ShaderResolution,
            PrimaryComponents: "RenderPipelineRegistry, RenderPipelineKeywordMatcher, VariantPairMatcher",
            ActiveMode: modeLabel,
            InputsSummary: "Serialized shader SubShaders, pass LightModes, material keywords, and property blocks.",
            OutputsSummary: "Selected native graphics pipelines, translated pipelines, or fallback PBR pipeline variants.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildLightingStage(
        string pipeline,
        bool hasSceneLights,
        Scene3DEffectiveLighting? sceneLighting,
        bool isHdrp)
    {
        int additionalCount = sceneLighting?.AdditionalLights.Count ?? 0;
        var provenance = sceneLighting?.Provenance ?? sceneLighting?.Environment?.LightingProvenance;
        var divergences = new List<string>();
        if (!hasSceneLights)
        {
            divergences.Add("Scene lights were inactive or unavailable; default studio lighting was substituted.");
        }
        if (provenance != null)
        {
            if (provenance.StudioSunSubstituted)
            {
                divergences.Add("[StudioSunSubstituted] No active scene directional light was available; a synthetic studio directional light was substituted.");
            }
            if (provenance.HasApproximatedNonPunctualLights)
            {
                divergences.Add("[ApproximatedNonPunctualLights] Scene includes area/disc/tube/pyramid/box lights that may use analytic or approximated shading.");
            }
            if (provenance.DirectLights is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[DirectLights={provenance.DirectLights}] Direct lighting does not come purely from serialized scene lights.");
            }
            if (provenance.Cookies is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[Cookies={provenance.Cookies}] Light cookies are approximated or synthesized.");
            }
            if (provenance.BakedMixedDedup is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[BakedMixedDedup={provenance.BakedMixedDedup}] Baked/mixed light deduplication uses an approximation.");
            }
            if (provenance.AmbientSh is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[AmbientSh={provenance.AmbientSh}] Ambient spherical harmonics are approximated or synthesized.");
            }
            if (provenance.LightProbes is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[LightProbes={provenance.LightProbes}] Light probes are approximated or synthesized.");
            }
            if (provenance.LightProbeProxyVolumes is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[LightProbeProxyVolumes={provenance.LightProbeProxyVolumes}] Light probe proxy volumes are approximated or synthesized.");
            }
            if (provenance.AdaptiveProbeVolumes is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[AdaptiveProbeVolumes={provenance.AdaptiveProbeVolumes}] Adaptive probe volumes are approximated or synthesized.");
            }
            if (provenance.Lightmaps is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[Lightmaps={provenance.Lightmaps}] Lightmaps are approximated or synthesized.");
            }
            if (provenance.Shadowmask is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[Shadowmask={provenance.Shadowmask}] Shadowmask data is approximated or synthesized.");
            }
            if (provenance.ShadowSettings is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[ShadowSettings={provenance.ShadowSettings}] Shadow settings are approximated or synthesized from defaults.");
            }
            if (provenance.CutoutShadowMaps is Scene3DLightingDataSource.Approximated or Scene3DLightingDataSource.SynthesizedFallback)
            {
                divergences.Add($"[CutoutShadowMaps={provenance.CutoutShadowMaps}] Alpha-cutout shadow maps are approximated or synthesized.");
            }
            if (!string.IsNullOrWhiteSpace(provenance.Summary) && hasSceneLights && divergences.Count == 0 && provenance.DirectLights != Scene3DLightingDataSource.Original)
            {
                divergences.Add(provenance.Summary);
            }
        }

        string inputsSummary = provenance != null
            ? $"MainLight={sceneLighting?.MainLightInfo?.Name ?? "default"}, additionalLights={additionalCount}, ambientSH={(sceneLighting?.Environment?.AmbientProbeSh != null)}, provenance=[direct={provenance.DirectLights}, cookies={provenance.Cookies}, ambient={provenance.AmbientSh}, probes={provenance.LightProbes}, lppv={provenance.LightProbeProxyVolumes}, apv={provenance.AdaptiveProbeVolumes}, lightmaps={provenance.Lightmaps}, dirLm={provenance.LightmapsDirectional}, shadowmask={provenance.Shadowmask}, shadowSettings={provenance.ShadowSettings}, cutoutShadows={provenance.CutoutShadowMaps}]."
            : $"MainLight={sceneLighting?.MainLightInfo?.Name ?? "default"}, additionalLights={additionalCount}, ambientSH={(sceneLighting?.Environment?.AmbientProbeSh != null)}.";

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.Lighting,
            PrimaryComponents: isHdrp
                ? "HdrpRenderPipelineProvider, HdrpDeferredLighting, HdrpLit"
                : "UrpRenderPipelineProvider, PopulateSceneFrameContext, ForwardPlusClusterCamera",
            ActiveMode: hasSceneLights
                ? $"{pipeline} scene lighting (additionalLights={additionalCount})"
                : "Synthetic default lighting",
            InputsSummary: inputsSummary,
            OutputsSummary: "Packed directional/punctual light buffers, L2 spherical harmonics, and diffuse/specular shading.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildShadowsStage(
        string pipeline,
        bool enableShadows,
        bool isHdrp,
        int shadowCascades,
        Scene3DEffectiveLighting? sceneLighting)
    {
        bool mainCastsShadows = sceneLighting?.MainLightInfo is { IsEnabled: true, ShadowType: not 0 };
        var divergences = new List<string>();
        if (!enableShadows)
        {
            divergences.Add("Real-time shadow passes are disabled by render options.");
        }
        else if (!isHdrp && shadowCascades > 1)
        {
            divergences.Add($"Non-HDRP path executes a single directional 2048x2048 D32F shadow map while requested cascades={shadowCascades}.");
        }

        string mode = !enableShadows
            ? "Disabled"
            : isHdrp
                ? "HDRP directional CSM + punctual shadow atlases"
                : "Single directional shadow map (2048x2048 D32F)";

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.Shadows,
            PrimaryComponents: isHdrp ? "ExecuteHdrpShadowPass" : "ExecuteDirectionalShadowPass, ExecuteScreenSpaceShadowCollector",
            ActiveMode: mode,
            InputsSummary: $"enableShadows={enableShadows}, mainLightCastsShadows={mainCastsShadows}, requestedCascades={shadowCascades}.",
            OutputsSummary: "Depth shadow maps, shadow bias uniforms, and optional screen-space shadow mask.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildReflectionsStage(
        string pipeline,
        bool enableSkybox,
        bool hasSkyMaterial,
        bool hasActiveReflections,
        bool hasPlanarReflections,
        bool isHdrp)
    {
        var divergences = new List<string>();
        if (!enableSkybox)
        {
            divergences.Add("Skybox rendering is disabled by render options.");
        }
        else if (!hasSkyMaterial)
        {
            divergences.Add("No valid skybox material was bound; procedural/gradient sky backdrop was used.");
        }

        string mode = isHdrp
            ? $"HDRP sky/IBL (probes={hasActiveReflections}, planar={hasPlanarReflections})"
            : $"{pipeline} sky/probe atlas (skyboxMaterial={hasSkyMaterial}, probes={hasActiveReflections}, planar={hasPlanarReflections})";

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.Reflections,
            PrimaryComponents: "ResolveFrameEnvironmentAndBakeIbl, ProbeAtlas, RenderPlanarReflectionPass, RenderAdvancedSsrPass",
            ActiveMode: mode,
            InputsSummary: $"enableSkybox={enableSkybox}, skyboxMaterial={hasSkyMaterial}, probes={hasActiveReflections}, planar={hasPlanarReflections}.",
            OutputsSummary: "Environment specular cubemaps, reflection probe atlas bindings, planar reflections, and optional SSR.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildPostProcessingStage(
        string pipeline,
        bool hasActivePostProcessing,
        bool hasFogSetting,
        string tonemappingMode,
        bool isHdrp)
    {
        var divergences = new List<string>();
        if (!hasActivePostProcessing && isHdrp)
        {
            divergences.Add("No HDRP volume stack was active; default ACES resolve path ran.");
        }

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.PostProcessing,
            PrimaryComponents: "RenderHdrpAutoExposure, RenderHdrpBloom, RenderUrpBloom, RenderPostFxStopNaNPass, RenderPostFxDofPass, RenderPostFxMotionBlurPass, RenderPostFxPreTonemapSpatialPasses, PostFxColorGradingTonemap, PostFxFinalLdr",
            ActiveMode: $"{pipeline} post-FX (active={hasActivePostProcessing}, fog={hasFogSetting}, tonemap={tonemappingMode})",
            InputsSummary: $"HDR target Rgba16Float, fogEnabled={hasFogSetting}, postProcessing={hasActivePostProcessing}.",
            OutputsSummary: "Bloom/exposure/color-graded and tonemapped RGBA8 presentation buffer.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildCompositionStage(
        bool unifiedMode,
        bool hasActiveParticles,
        bool hasActiveTerrain,
        bool hasActiveWorldSpaceUi,
        bool isHdrp,
        bool isUrp,
        IReadOnlyList<Scene3DRendererFeatureDescriptor> rendererFeatures,
        IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? hdrpCustomPasses)
    {
        var divergences = new List<string>();
        if (!isHdrp && !isUrp)
        {
            divergences.Add("Built-in gamma opaques are merged into the linear HDR buffer via fullscreen blit prior to skybox and transparents.");
        }
        if (hasActiveWorldSpaceUi)
        {
            divergences.Add("World-space 3D UI composition depends on extracted canvas/mesh/TMP assets and may diverge on custom runtime shaders.");
        }
        if (hasActiveParticles)
        {
            divergences.Add("Particle geometry reflects static simulated snapshot state at the requested simulation timestamp.");
        }
        if (rendererFeatures.Count > 0)
        {
            for (int i = 0; i < rendererFeatures.Count; i++)
            {
                var feature = rendererFeatures[i];
                if (feature == null) continue;
                switch (feature.SupportKind)
                {
                    case Scene3DRendererFeatureSupportKind.UnavailableCustomLogic:
                        divergences.Add($"[UnavailableCustomLogic] {feature.Name} ({feature.ClassName}, assembly={feature.AssemblyName}, event={feature.RenderPassEvent}): {feature.Detail}");
                        break;
                    case Scene3DRendererFeatureSupportKind.MissingResource:
                        divergences.Add($"[MissingResource] {feature.Name} ({feature.ClassName}, event={feature.RenderPassEvent}): {feature.Detail}");
                        break;
                    case Scene3DRendererFeatureSupportKind.PartiallySupported:
                        divergences.Add($"[PartiallySupported] {feature.Name} ({feature.ClassName}, event={feature.RenderPassEvent}): {feature.Detail}");
                        break;
                }
            }
        }
        if (hdrpCustomPasses is { Count: > 0 })
        {
            for (int i = 0; i < hdrpCustomPasses.Count; i++)
            {
                var pass = hdrpCustomPasses[i];
                if (pass == null) continue;
                switch (pass.SupportKind)
                {
                    case Scene3DRendererFeatureSupportKind.UnavailableCustomLogic:
                        divergences.Add($"[UnavailableCustomLogic] HDRP CustomPass '{pass.Name}' ({pass.ClassName}, assembly={pass.AssemblyName}, injection={pass.InjectionPoint}, order={pass.OrderIndex}): {pass.Detail}");
                        break;
                    case Scene3DRendererFeatureSupportKind.MissingResource:
                        divergences.Add($"[MissingResource] HDRP CustomPass '{pass.Name}' ({pass.ClassName}, injection={pass.InjectionPoint}, order={pass.OrderIndex}): {pass.Detail}");
                        break;
                    case Scene3DRendererFeatureSupportKind.PartiallySupported:
                        divergences.Add($"[PartiallySupported] HDRP CustomPass '{pass.Name}' ({pass.ClassName}, injection={pass.InjectionPoint}, order={pass.OrderIndex}): {pass.Detail}");
                        break;
                }
            }
        }

        string inputsSummary = rendererFeatures.Count > 0 || hdrpCustomPasses is { Count: > 0 }
            ? $"particles={hasActiveParticles}, terrain={hasActiveTerrain}, worldSpaceUi={hasActiveWorldSpaceUi}, rendererFeatures={rendererFeatures.Count}, hdrpCustomPasses={hdrpCustomPasses?.Count ?? 0}."
            : $"particles={hasActiveParticles}, terrain={hasActiveTerrain}, worldSpaceUi={hasActiveWorldSpaceUi}.";

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.Composition,
            PrimaryComponents: "RenderUnifiedScene, DrawDeferredOpaques, DrawUnifiedList, RenderHdrpDistortion",
            ActiveMode: unifiedMode
                ? "Unified opaque + deferred + skybox + decals + transparent + distortion composition"
                : "Legacy overlay composition",
            InputsSummary: inputsSummary,
            OutputsSummary: "Composited HDR frame ready for final post-processing and resolve.",
            KnownDivergences: divergences);
    }

    private static RendererPipelineStageRecord BuildPresentationStage(
        ShaderPreviewBackendKind backendKind,
        bool isSoftwareBackend,
        bool captureHdrPixels)
    {
        var divergences = new List<string>();
        if (isSoftwareBackend)
        {
            divergences.Add("Capture executed on a software rasterizer; driver precision or filtering may differ from hardware GPUs.");
        }

        return new RendererPipelineStageRecord(
            Stage: RendererPipelineStageKind.Presentation,
            PrimaryComponents: "SceneFrameReadback, ExecuteGpu*TonemapAndPresent, VisualPngCodec",
            ActiveMode: captureHdrPixels
                ? $"RGBA8 unorm readback + opt-in Rgba16Float HDR readback ({backendKind})"
                : $"RGBA8 unorm readback ({backendKind})",
            InputsSummary: $"Tonemapped present target, hdrCapture={captureHdrPixels}.",
            OutputsSummary: "CPU-readable RGBA8 frame and optional raw Rgba16Float HDR buffer.",
            KnownDivergences: divergences);
    }
}
