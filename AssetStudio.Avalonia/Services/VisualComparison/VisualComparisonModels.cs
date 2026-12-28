#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public enum VisualReferenceSourceKind
{
    RealUnityEditor,
    RealUnityPlayer,
    Synthetic,
    CrossBackendInternal
}

public enum VisualReferenceProbeKind
{
    ColorChart,
    LinearGradients,
    DielectricMaterials,
    MetallicMaterials,
    MirrorSpheres,
    RoughSurfaces,
    AsymmetricNormalMaps,
    HdrEmissiveMaterials,
    Glass,
    Vegetation,
    OverlappingTransparencies,
    Terrain,
    Particles,
    AnimatedCharacters,
    WorldSpaceUi3D
}

public enum VisualConditionStatus
{
    Exact,
    Equivalent,
    ExpectedLimitation,
    Mismatch
}

public sealed record VisualResolution(int Width, int Height);

public sealed record VisualQualitySettings(
    string ShadowResolution,
    int ShadowCascades,
    float ShadowDistance,
    int AntiAliasingSamples,
    int PixelLightCount,
    string AnisotropicFiltering,
    int GlobalTextureMipmapLimit,
    bool AllowHdr);

public sealed record VisualCameraSettings(
    string Name,
    float[] Position,
    float[] RotationEuler,
    float[] Forward,
    float[] Up,
    float FieldOfView,
    bool Orthographic,
    float OrthographicSize,
    float NearClip,
    float FarClip,
    string ClearFlags,
    float[] BackgroundColor,
    bool AllowHdr,
    bool AllowMsaa,
    float[]? LensShift = null,
    bool IsPhysicalCamera = false,
    float[]? SensorSize = null,
    float? FocalLength = null,
    int? GateFitMode = null,
    float[]? ViewportRect = null,
    uint? CullingMask = null)
{
    // Standalone scene bundles omit GraphicsSettings. Capture these from the active editor pipeline.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? UrpVersion { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? UrpColorGradingMode { get; init; }

    internal UrpVolumeContext? GetUrpVolumeContext()
    {
        if (string.IsNullOrEmpty(UrpVersion) && string.IsNullOrEmpty(UrpColorGradingMode))
            return null;
        if (!Version.TryParse(UrpVersion, out var version) || version.Major <= 0)
            throw new InvalidDataException($"Invalid URP version '{UrpVersion}' for camera '{Name}'.");
        return new UrpVolumeContext(version, UrpColorGradingMode switch
        {
            "LowDynamicRange" => false,
            "HighDynamicRange" => true,
            _ => throw new InvalidDataException($"Unknown URP grading mode '{UrpColorGradingMode}' for camera '{Name}'.")
        });
    }
}

public sealed record VisualLightSettings(
    string Name,
    string Type,
    float[] Position,
    float[] RotationEuler,
    float[] Direction,
    float[] Color,
    float ColorTemperature,
    bool UseColorTemperature,
    float Intensity,
    float Range,
    float SpotAngle,
    string Shadows,
    float ShadowBias,
    float ShadowNormalBias);

public sealed record VisualLightingSettings(
    string AmbientMode,
    float[] AmbientSkyColor,
    float[] AmbientEquatorColor,
    float[] AmbientGroundColor,
    float AmbientIntensity,
    float ReflectionIntensity,
    string SkyboxShaderName,
    IReadOnlyList<VisualLightSettings> Lights);

public sealed record VisualVolumeSettings(
    bool HasVolume,
    string TonemappingMode,
    bool BloomEnabled,
    float BloomThreshold,
    float BloomIntensity,
    float BloomScatter,
    float PostExposure,
    float Contrast,
    float Saturation,
    float VignetteIntensity,
    bool FogEnabled,
    string FogMode,
    float[] FogColor,
    float FogDensity,
    float FogStartDistance,
    float FogEndDistance);

public sealed record VisualAnimationTiming(
    float AnimationTimeSeconds,
    float ParticleSimulationTimeSeconds,
    string? ClipName,
    float FrameRate);

public sealed record VisualAntialiasingSettings(
    string Mode,
    int MsaaSampleCount,
    bool TaaJitterEnabled);

public sealed record VisualRenderTargetFormat(
    string ColorFormat,
    string DepthFormat,
    string OutputEncoding);

public sealed record VisualRegionOfInterest(
    string Name,
    VisualReferenceProbeKind ProbeKind,
    int X,
    int Y,
    int Width,
    int Height);

public enum VisualStageDivergenceKind
{
    None,
    PreTonemapOnly,
    PostTonemapOnly,
    BothStages
}

public enum VisualHdrExposureState
{
    Unknown,
    SceneReferredUnexposed,
    PreExposed
}

public enum VisualHdrStage
{
    PrePostProcessing,
    PreTonemapping
}

public sealed record VisualHdrBuffer
{
    public VisualHdrBuffer(
        int width,
        int height,
        Half[]? rgba16 = null,
        float[]? rgba32 = null,
        VisualHdrExposureState exposureState = VisualHdrExposureState.Unknown,
        VisualHdrStage stage = VisualHdrStage.PrePostProcessing)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "HDR image width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "HDR image height must be positive.");
        }
        if (rgba16 == null && rgba32 == null)
        {
            throw new ArgumentException("At least one HDR pixel buffer (rgba16 or rgba32) must be supplied.");
        }

        int expectedLength = checked(width * height * 4);
        if (rgba16 != null && rgba16.Length != expectedLength)
        {
            throw new ArgumentException(
                $"HDR RGBA16 buffer length {rgba16.Length} does not match expected length {expectedLength} for {width}x{height}.",
                nameof(rgba16));
        }
        if (rgba32 != null && rgba32.Length != expectedLength)
        {
            throw new ArgumentException(
                $"HDR RGBA32 buffer length {rgba32.Length} does not match expected length {expectedLength} for {width}x{height}.",
                nameof(rgba32));
        }

        Width = width;
        Height = height;
        Rgba16 = rgba16;
        Rgba32 = rgba32;
        ExposureState = exposureState;
        Stage = stage;
    }

    public int Width { get; init; }
    public int Height { get; init; }
    public Half[]? Rgba16 { get; init; }
    public float[]? Rgba32 { get; init; }
    public VisualHdrExposureState ExposureState { get; init; }
    public VisualHdrStage Stage { get; init; }
    public bool IsFloat32 => Rgba32 != null;
    public bool IsHalfFloat => Rgba16 != null && Rgba32 == null;
}

public sealed record VisualReferenceMetadata(
    string ReferenceId,
    VisualReferenceSourceKind SourceKind,
    string SceneName,
    string ViewName,
    string UnityVersion,
    string RenderPipeline,
    string RenderPipelineVersion,
    string Platform,
    string GraphicsApi,
    VisualResolution Resolution,
    string ColorSpace,
    VisualQualitySettings QualitySettings,
    VisualCameraSettings CameraSettings,
    VisualLightingSettings LightingSettings,
    VisualVolumeSettings VolumeSettings,
    VisualAnimationTiming AnimationTime,
    VisualAntialiasingSettings AntialiasingSettings,
    VisualRenderTargetFormat RenderTargetFormat,
    IReadOnlyList<VisualReferenceProbeKind> IncludedProbes,
    IReadOnlyList<VisualRegionOfInterest> RegionsOfInterest,
    string? ReferenceImagePath,
    string? ReferenceImageSha256,
    string? BundlePath,
    string? BundleSha256,
    DateTimeOffset CapturedUtc,
    string? PreTonemapHdrPath = null,
    string? PreTonemapHdrSha256 = null,
    string? PreTonemapHdrFormat = null,
    VisualHdrExposureState? PreTonemapExposureState = null);

public sealed record VisualCaptureConditions(
    ShaderPreviewBackendKind BackendKind,
    string BackendDeviceName,
    bool IsSoftwareBackend,
    string RenderPipeline,
    VisualResolution Resolution,
    string ColorSpace,
    VisualCameraSettings CameraSettings,
    bool ShadowsEnabled,
    int ShadowCascades,
    bool SkyboxEnabled,
    bool FogEnabled,
    bool PostProcessingEnabled,
    string TonemappingMode,
    float AnimationTimeSeconds,
    float ParticleSimulationTimeSeconds,
    VisualAntialiasingSettings AntialiasingSettings,
    VisualRenderTargetFormat RenderTargetFormat,
    bool HdrCaptureEnabled,
    IReadOnlyList<VisualReferenceProbeKind> CollectedProbes,
    IReadOnlyList<VisualReferenceProbeKind> UncollectedProbes,
    VisualVolumeSettings? VolumeSettings = null);

public sealed record VisualConditionCheckItem(
    string Condition,
    string ReferenceValue,
    string ActualValue,
    VisualConditionStatus Status,
    string? Detail = null);

public sealed record VisualConditionEquivalenceReport(
    bool AllStrictConditionsMatched,
    int ExactCount,
    int EquivalentCount,
    int ExpectedLimitationCount,
    int MismatchCount,
    IReadOnlyList<VisualConditionCheckItem> Items);

public static class VisualConditionEquivalenceEvaluator
{
    private const float FloatRoundingEpsilon = 1e-4f;

    public static VisualConditionEquivalenceReport Evaluate(
        VisualReferenceMetadata reference,
        VisualCaptureConditions actual)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);

        var items = new List<VisualConditionCheckItem>();

        AddResolutionCheck(items, reference.Resolution, actual.Resolution);
        AddCameraChecks(items, reference.CameraSettings, actual.CameraSettings);
        AddFloatCheck(items, "AnimationTimeSeconds", reference.AnimationTime.AnimationTimeSeconds, actual.AnimationTimeSeconds);
        AddFloatCheck(items, "ParticleSimulationTimeSeconds", reference.AnimationTime.ParticleSimulationTimeSeconds, actual.ParticleSimulationTimeSeconds);
        AddStringCheck(items, "ColorSpace", reference.ColorSpace, actual.ColorSpace);
        AddRenderPipelineCheck(items, reference.RenderPipeline, actual.RenderPipeline);
        AddShadowChecks(items, reference, actual);
        AddSkyboxCheck(items, reference, actual);
        AddBoolCheck(items, "FogEnabled", reference.VolumeSettings.FogEnabled, actual.FogEnabled);
        AddPostProcessingChecks(items, reference.VolumeSettings, actual);
        AddAntialiasingChecks(items, reference.AntialiasingSettings, actual.AntialiasingSettings);
        AddRenderTargetFormatChecks(items, reference.RenderTargetFormat, actual.RenderTargetFormat);
        AddHdrCaptureCheck(items, reference, actual);
        AddProbeChecks(items, reference.IncludedProbes, actual.CollectedProbes, actual.UncollectedProbes);

        int exactCount = 0;
        int equivalentCount = 0;
        int expectedLimitationCount = 0;
        int mismatchCount = 0;
        for (int i = 0; i < items.Count; i++)
        {
            switch (items[i].Status)
            {
                case VisualConditionStatus.Exact:
                    exactCount++;
                    break;
                case VisualConditionStatus.Equivalent:
                    equivalentCount++;
                    break;
                case VisualConditionStatus.ExpectedLimitation:
                    expectedLimitationCount++;
                    break;
                case VisualConditionStatus.Mismatch:
                    mismatchCount++;
                    break;
            }
        }

        // Strict parity holds when no unexcused mismatch occurred; expected limitations remain visible in counts and items.
        bool allStrictMatched = mismatchCount == 0;
        return new VisualConditionEquivalenceReport(
            AllStrictConditionsMatched: allStrictMatched,
            ExactCount: exactCount,
            EquivalentCount: equivalentCount,
            ExpectedLimitationCount: expectedLimitationCount,
            MismatchCount: mismatchCount,
            Items: items);
    }

    private static void AddResolutionCheck(
        List<VisualConditionCheckItem> items,
        VisualResolution reference,
        VisualResolution actual)
    {
        string refText = $"{reference.Width}x{reference.Height}";
        string actText = $"{actual.Width}x{actual.Height}";
        bool exact = reference.Width == actual.Width && reference.Height == actual.Height;
        items.Add(new VisualConditionCheckItem(
            "Resolution",
            refText,
            actText,
            exact ? VisualConditionStatus.Exact : VisualConditionStatus.Mismatch,
            exact ? null : "Frame dimensions differ between reference and capture."));
    }

    private static void AddCameraChecks(
        List<VisualConditionCheckItem> items,
        VisualCameraSettings reference,
        VisualCameraSettings actual)
    {
        AddVectorCheck(items, "Camera.Position", reference.Position, actual.Position);
        AddVectorCheck(items, "Camera.Forward", reference.Forward, actual.Forward, compareNormalized: true);
        AddVectorCheck(items, "Camera.Up", reference.Up, actual.Up, compareNormalized: true);
        AddBoolCheck(items, "Camera.Orthographic", reference.Orthographic, actual.Orthographic);

        if (reference.Orthographic && actual.Orthographic)
        {
            AddFloatCheck(items, "Camera.OrthographicSize", reference.OrthographicSize, actual.OrthographicSize);
        }
        else if (!reference.Orthographic && !actual.Orthographic)
        {
            AddFloatCheck(items, "Camera.FieldOfView", reference.FieldOfView, actual.FieldOfView);
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "Camera.ProjectionParameter",
                reference.Orthographic ? $"Ortho({FormatFloat(reference.OrthographicSize)})" : $"Fov({FormatFloat(reference.FieldOfView)})",
                actual.Orthographic ? $"Ortho({FormatFloat(actual.OrthographicSize)})" : $"Fov({FormatFloat(actual.FieldOfView)})",
                VisualConditionStatus.Mismatch,
                "Camera projection mode differs between orthographic and perspective."));
        }

        AddFloatCheck(items, "Camera.NearClip", reference.NearClip, actual.NearClip);
        AddFloatCheck(items, "Camera.FarClip", reference.FarClip, actual.FarClip);
    }

    private static void AddShadowChecks(
        List<VisualConditionCheckItem> items,
        VisualReferenceMetadata reference,
        VisualCaptureConditions actual)
    {
        bool refHasShadows = reference.LightingSettings.Lights.Any(
            l => !string.Equals(l.Shadows, "None", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(l.Shadows));
        if (refHasShadows == actual.ShadowsEnabled)
        {
            items.Add(new VisualConditionCheckItem(
                "Shadows.Enabled",
                refHasShadows.ToString(),
                actual.ShadowsEnabled.ToString(),
                VisualConditionStatus.Exact));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "Shadows.Enabled",
                refHasShadows.ToString(),
                actual.ShadowsEnabled.ToString(),
                VisualConditionStatus.Mismatch,
                "Shadow pass enablement differs from reference lighting."));
        }

        if (refHasShadows && actual.ShadowsEnabled)
        {
            int refCascades = reference.QualitySettings.ShadowCascades;
            if (refCascades == actual.ShadowCascades)
            {
                items.Add(new VisualConditionCheckItem(
                    "Shadows.Cascades",
                    refCascades.ToString(CultureInfo.InvariantCulture),
                    actual.ShadowCascades.ToString(CultureInfo.InvariantCulture),
                    VisualConditionStatus.Exact));
            }
            else
            {
                items.Add(new VisualConditionCheckItem(
                    "Shadows.Cascades",
                    refCascades.ToString(CultureInfo.InvariantCulture),
                    actual.ShadowCascades.ToString(CultureInfo.InvariantCulture),
                    VisualConditionStatus.Mismatch,
                    "Shadow cascade count differs from reference quality settings."));
            }
        }
    }

    private static void AddSkyboxCheck(
        List<VisualConditionCheckItem> items,
        VisualReferenceMetadata reference,
        VisualCaptureConditions actual)
    {
        bool refUsesSkybox = string.Equals(reference.CameraSettings.ClearFlags, "Skybox", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(reference.LightingSettings.SkyboxShaderName)
                && !string.Equals(reference.CameraSettings.ClearFlags, "SolidColor", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(reference.CameraSettings.ClearFlags, "Depth", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(reference.CameraSettings.ClearFlags, "Nothing", StringComparison.OrdinalIgnoreCase));
        if (refUsesSkybox == actual.SkyboxEnabled)
        {
            items.Add(new VisualConditionCheckItem(
                "Skybox.Enabled",
                refUsesSkybox.ToString(),
                actual.SkyboxEnabled.ToString(),
                VisualConditionStatus.Exact));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "Skybox.Enabled",
                refUsesSkybox.ToString(),
                actual.SkyboxEnabled.ToString(),
                VisualConditionStatus.Mismatch,
                "Skybox rendering state differs from reference camera clear flags."));
        }
    }

    private static void AddPostProcessingChecks(
        List<VisualConditionCheckItem> items,
        VisualVolumeSettings reference,
        VisualCaptureConditions actual)
    {
        AddBoolCheck(items, "PostProcessing.Enabled", reference.HasVolume, actual.PostProcessingEnabled);

        string refMode = NormalizeToken(reference.TonemappingMode);
        string actMode = NormalizeToken(actual.TonemappingMode);
        if (string.Equals(refMode, actMode, StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new VisualConditionCheckItem(
                "PostProcessing.TonemappingMode",
                reference.TonemappingMode,
                actual.TonemappingMode,
                string.Equals(reference.TonemappingMode, actual.TonemappingMode, StringComparison.Ordinal)
                    ? VisualConditionStatus.Exact
                    : VisualConditionStatus.Equivalent));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "PostProcessing.TonemappingMode",
                reference.TonemappingMode,
                actual.TonemappingMode,
                VisualConditionStatus.Mismatch,
                "Active tonemapping operator differs from reference volume."));
        }

        if (actual.VolumeSettings is { } actVol)
        {
            AddBoolCheck(items, "PostProcessing.BloomEnabled", reference.BloomEnabled, actVol.BloomEnabled);
            if (reference.BloomEnabled && actVol.BloomEnabled)
            {
                AddFloatCheck(items, "PostProcessing.BloomThreshold", reference.BloomThreshold, actVol.BloomThreshold);
                AddFloatCheck(items, "PostProcessing.BloomIntensity", reference.BloomIntensity, actVol.BloomIntensity);
                AddFloatCheck(items, "PostProcessing.BloomScatter", reference.BloomScatter, actVol.BloomScatter);
            }
            AddFloatCheck(items, "PostProcessing.PostExposure", reference.PostExposure, actVol.PostExposure);
            AddFloatCheck(items, "PostProcessing.Contrast", reference.Contrast, actVol.Contrast);
            AddFloatCheck(items, "PostProcessing.Saturation", reference.Saturation, actVol.Saturation);
            AddFloatCheck(items, "PostProcessing.VignetteIntensity", reference.VignetteIntensity, actVol.VignetteIntensity);
            if (reference.FogEnabled && actVol.FogEnabled)
            {
                AddStringCheck(items, "Fog.Mode", reference.FogMode, actVol.FogMode);
                AddVectorCheck(items, "Fog.Color", reference.FogColor, actVol.FogColor);
                AddFloatCheck(items, "Fog.Density", reference.FogDensity, actVol.FogDensity);
                AddFloatCheck(items, "Fog.StartDistance", reference.FogStartDistance, actVol.FogStartDistance);
                AddFloatCheck(items, "Fog.EndDistance", reference.FogEndDistance, actVol.FogEndDistance);
            }
        }
    }

    private static void AddHdrCaptureCheck(
        List<VisualConditionCheckItem> items,
        VisualReferenceMetadata reference,
        VisualCaptureConditions actual)
    {
        bool refHasHdrSidecarOrTarget = !string.IsNullOrWhiteSpace(reference.PreTonemapHdrPath)
            || reference.RenderTargetFormat.ColorFormat.Contains("Float", StringComparison.OrdinalIgnoreCase)
            || reference.RenderTargetFormat.ColorFormat.Contains("Half", StringComparison.OrdinalIgnoreCase);

        if (refHasHdrSidecarOrTarget == actual.HdrCaptureEnabled)
        {
            items.Add(new VisualConditionCheckItem(
                "HdrCaptureEnabled",
                refHasHdrSidecarOrTarget.ToString(),
                actual.HdrCaptureEnabled.ToString(),
                VisualConditionStatus.Exact));
        }
        else if (refHasHdrSidecarOrTarget && !actual.HdrCaptureEnabled)
        {
            items.Add(new VisualConditionCheckItem(
                "HdrCaptureEnabled",
                "True",
                "False",
                VisualConditionStatus.Mismatch,
                "Reference provides HDR render target or sidecar data, but actual capture disabled HDR readback."));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "HdrCaptureEnabled",
                "False",
                "True",
                VisualConditionStatus.ExpectedLimitation,
                "Actual capture enabled HDR readback while reference only provides an LDR render target."));
        }
    }

    private static void AddAntialiasingChecks(
        List<VisualConditionCheckItem> items,
        VisualAntialiasingSettings reference,
        VisualAntialiasingSettings actual)
    {
        if (string.Equals(reference.Mode, actual.Mode, StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new VisualConditionCheckItem(
                "Antialiasing.Mode",
                reference.Mode,
                actual.Mode,
                string.Equals(reference.Mode, actual.Mode, StringComparison.Ordinal)
                    ? VisualConditionStatus.Exact
                    : VisualConditionStatus.Equivalent));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "Antialiasing.Mode",
                reference.Mode,
                actual.Mode,
                VisualConditionStatus.ExpectedLimitation,
                "Preview capture path uses a different antialiasing mode than the reference."));
        }

        if (reference.MsaaSampleCount == actual.MsaaSampleCount)
        {
            items.Add(new VisualConditionCheckItem(
                "Antialiasing.MsaaSampleCount",
                reference.MsaaSampleCount.ToString(CultureInfo.InvariantCulture),
                actual.MsaaSampleCount.ToString(CultureInfo.InvariantCulture),
                VisualConditionStatus.Exact));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "Antialiasing.MsaaSampleCount",
                reference.MsaaSampleCount.ToString(CultureInfo.InvariantCulture),
                actual.MsaaSampleCount.ToString(CultureInfo.InvariantCulture),
                VisualConditionStatus.ExpectedLimitation,
                "MSAA sample count differs from reference render target."));
        }

        if (reference.TaaJitterEnabled == actual.TaaJitterEnabled)
        {
            items.Add(new VisualConditionCheckItem(
                "Antialiasing.TaaJitterEnabled",
                reference.TaaJitterEnabled.ToString(),
                actual.TaaJitterEnabled.ToString(),
                VisualConditionStatus.Exact));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "Antialiasing.TaaJitterEnabled",
                reference.TaaJitterEnabled.ToString(),
                actual.TaaJitterEnabled.ToString(),
                VisualConditionStatus.ExpectedLimitation,
                "Temporal subpixel jitter state differs from reference."));
        }
    }

    private static void AddRenderTargetFormatChecks(
        List<VisualConditionCheckItem> items,
        VisualRenderTargetFormat reference,
        VisualRenderTargetFormat actual)
    {
        AddStringCheck(items, "RenderTarget.ColorFormat", reference.ColorFormat, actual.ColorFormat);
        AddStringCheck(items, "RenderTarget.DepthFormat", reference.DepthFormat, actual.DepthFormat);
        AddStringCheck(items, "RenderTarget.OutputEncoding", reference.OutputEncoding, actual.OutputEncoding);
    }

    private static void AddProbeChecks(
        List<VisualConditionCheckItem> items,
        IReadOnlyList<VisualReferenceProbeKind> requiredProbes,
        IReadOnlyList<VisualReferenceProbeKind> collectedProbes,
        IReadOnlyList<VisualReferenceProbeKind> uncollectedProbes)
    {
        var collected = new HashSet<VisualReferenceProbeKind>(collectedProbes);
        var uncollected = new HashSet<VisualReferenceProbeKind>(uncollectedProbes);
        for (int i = 0; i < requiredProbes.Count; i++)
        {
            var probe = requiredProbes[i];
            if (collected.Contains(probe))
            {
                items.Add(new VisualConditionCheckItem(
                    $"Probe.{probe}",
                    "Included",
                    "Collected",
                    VisualConditionStatus.Exact));
            }
            else if (uncollected.Contains(probe))
            {
                items.Add(new VisualConditionCheckItem(
                    $"Probe.{probe}",
                    "Included",
                    "Uncollected",
                    VisualConditionStatus.ExpectedLimitation,
                    $"Probe '{probe}' was explicitly marked uncollected in the actual capture."));
            }
            else
            {
                items.Add(new VisualConditionCheckItem(
                    $"Probe.{probe}",
                    "Included",
                    "Missing",
                    VisualConditionStatus.Mismatch,
                    $"Probe '{probe}' is required by the reference but neither collected nor declared uncollected."));
            }
        }
    }

    private static void AddRenderPipelineCheck(
        List<VisualConditionCheckItem> items,
        string reference,
        string actual)
    {
        string normRef = NormalizePipelineName(reference);
        string normAct = NormalizePipelineName(actual);
        if (string.Equals(reference, actual, StringComparison.Ordinal))
        {
            items.Add(new VisualConditionCheckItem("RenderPipeline", reference, actual, VisualConditionStatus.Exact));
        }
        else if (string.Equals(normRef, normAct, StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new VisualConditionCheckItem(
                "RenderPipeline",
                reference,
                actual,
                VisualConditionStatus.Equivalent,
                $"Normalized pipeline identifier matched ('{normRef}')."));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                "RenderPipeline",
                reference,
                actual,
                VisualConditionStatus.Mismatch,
                "Active render pipeline differs from reference."));
        }
    }

    private static void AddStringCheck(
        List<VisualConditionCheckItem> items,
        string condition,
        string reference,
        string actual)
    {
        if (string.Equals(reference, actual, StringComparison.Ordinal))
        {
            items.Add(new VisualConditionCheckItem(condition, reference, actual, VisualConditionStatus.Exact));
        }
        else if (string.Equals(NormalizeToken(reference), NormalizeToken(actual), StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new VisualConditionCheckItem(condition, reference, actual, VisualConditionStatus.Equivalent));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(condition, reference, actual, VisualConditionStatus.Mismatch));
        }
    }

    private static void AddBoolCheck(
        List<VisualConditionCheckItem> items,
        string condition,
        bool reference,
        bool actual)
    {
        items.Add(new VisualConditionCheckItem(
            condition,
            reference.ToString(),
            actual.ToString(),
            reference == actual ? VisualConditionStatus.Exact : VisualConditionStatus.Mismatch));
    }

    private static void AddFloatCheck(
        List<VisualConditionCheckItem> items,
        string condition,
        float reference,
        float actual)
    {
        string refText = FormatFloat(reference);
        string actText = FormatFloat(actual);
        if (!float.IsFinite(reference) || !float.IsFinite(actual))
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Mismatch,
                "Non-finite floating-point value detected."));
            return;
        }

        if (reference.Equals(actual))
        {
            items.Add(new VisualConditionCheckItem(condition, refText, actText, VisualConditionStatus.Exact));
        }
        else if (MathF.Abs(reference - actual) <= FloatRoundingEpsilon)
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Equivalent,
                $"Delta {FormatFloat(MathF.Abs(reference - actual))} within rounding epsilon."));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Mismatch,
                $"Delta {FormatFloat(MathF.Abs(reference - actual))}."));
        }
    }

    private static void AddVectorCheck(
        List<VisualConditionCheckItem> items,
        string condition,
        float[]? reference,
        float[]? actual,
        bool compareNormalized = false)
    {
        string refText = FormatVector(reference);
        string actText = FormatVector(actual);
        if (reference == null || actual == null || reference.Length != actual.Length)
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Mismatch,
                "Vector component count differs or value is missing."));
            return;
        }

        bool anyNonFinite = false;
        bool exact = true;
        float maxDelta = 0f;

        double refMag = 1.0;
        double actMag = 1.0;
        if (compareNormalized && reference.Length > 0)
        {
            double refSumSq = 0.0;
            double actSumSq = 0.0;
            for (int i = 0; i < reference.Length; i++)
            {
                refSumSq += (double)reference[i] * reference[i];
                actSumSq += (double)actual[i] * actual[i];
            }
            refMag = Math.Sqrt(refSumSq);
            actMag = Math.Sqrt(actSumSq);
            if (refMag <= 1e-8 || actMag <= 1e-8)
            {
                refMag = 1.0;
                actMag = 1.0;
            }
        }

        for (int i = 0; i < reference.Length; i++)
        {
            float rv = reference[i];
            float av = actual[i];
            if (!float.IsFinite(rv) || !float.IsFinite(av))
            {
                anyNonFinite = true;
                break;
            }

            if (!rv.Equals(av))
            {
                exact = false;
            }

            float delta = compareNormalized
                ? (float)Math.Abs((rv / refMag) - (av / actMag))
                : MathF.Abs(rv - av);
            if (delta > maxDelta)
            {
                maxDelta = delta;
            }
        }

        if (anyNonFinite)
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Mismatch,
                "Vector contains non-finite component."));
        }
        else if (exact)
        {
            items.Add(new VisualConditionCheckItem(condition, refText, actText, VisualConditionStatus.Exact));
        }
        else if (maxDelta <= FloatRoundingEpsilon)
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Equivalent,
                $"Max component delta {FormatFloat(maxDelta)} within rounding epsilon."));
        }
        else
        {
            items.Add(new VisualConditionCheckItem(
                condition,
                refText,
                actText,
                VisualConditionStatus.Mismatch,
                $"Max component delta {FormatFloat(maxDelta)}."));
        }
    }

    private static string NormalizePipelineName(string value)
    {
        string token = NormalizeToken(value);
        if (token.Contains("hdrp", StringComparison.OrdinalIgnoreCase)
            || token.Contains("highdefinition", StringComparison.OrdinalIgnoreCase))
        {
            return "hdrp";
        }
        if (token.Contains("urp", StringComparison.OrdinalIgnoreCase)
            || token.Contains("universal", StringComparison.OrdinalIgnoreCase)
            || token.Contains("lwrp", StringComparison.OrdinalIgnoreCase)
            || token.Contains("lightweight", StringComparison.OrdinalIgnoreCase))
        {
            return "urp";
        }
        if (token.Contains("builtin", StringComparison.OrdinalIgnoreCase))
        {
            return "builtin";
        }
        return token;
    }

    private static string NormalizeToken(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        var builder = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }
        return builder.ToString();
    }

    private static string FormatFloat(float value) =>
        value.ToString("G6", CultureInfo.InvariantCulture);

    private static string FormatVector(float[]? values) =>
        values == null
            ? "<null>"
            : "[" + string.Join(", ", values.Select(FormatFloat)) + "]";
}

public sealed record VisualComparisonThresholds(
    double? MaxMaeRgb = null,
    double? MaxRmseRgb = null,
    double? MinPsnrDb = null,
    double? MinSsim = null,
    double? MaxMeanDeltaE76 = null,
    double? MaxP95DeltaE76 = null,
    double? MaxLinearMaeRgb = null,
    double? MinPercentWithin8 = null,
    double? MaxHdrLinearMaeRgb = null,
    double? MinActualNonBlackRatio = null);

public sealed record VisualNormalComparisonMetrics(
    double MeanAngularErrorDegrees,
    double P95AngularErrorDegrees,
    double MaxAngularErrorDegrees,
    int ValidNormalPixelCount,
    double ValidNormalRatio);

public sealed record VisualDepthComparisonMetrics(
    double LinearDepthMae,
    double LinearDepthRmse,
    double LinearDepthMaxAbsDiff,
    double RelativeDepthMae,
    int ValidDepthPixelCount,
    double ValidDepthRatio);

public sealed record VisualGeometryCoverageMetrics(
    double ReferenceCoverageRatio,
    double ActualCoverageRatio,
    double IntersectionOverUnion,
    int CoveredReferencePixels,
    int CoveredActualPixels,
    int IntersectionPixels,
    int MissingGeometryPixels,
    int ExtraGeometryPixels,
    double CoverageMismatchRatio);

public sealed record VisualHdrThresholds(
    double? MaxMaeRgb = null,
    double? MaxRmseRgb = null,
    double? MaxLogLuminanceMae = null,
    double? MaxAlphaMae = null,
    double? MaxPeakRelDiff = null,
    double? MaxHighlightPixelRatioDiff = null,
    double? MaxTransparentRgbMae = null,
    int? MaxNonFiniteMismatchCount = null);

public sealed record VisualHdrComparisonMetrics(
    int PixelCount,
    double MaeRgb,
    double MaeR,
    double MaeG,
    double MaeB,
    double RmseRgb,
    double MaxAbsDiffRgb,
    double AlphaMae,
    double AlphaRmse,
    double AlphaMaxAbsDiff,
    double LinearLuminanceMae,
    double LinearLuminanceRmse,
    double LinearLuminanceBias,
    double LogLuminanceMae,
    double LogLuminanceRmse,
    double PeakValueRef,
    double PeakValueActual,
    double PeakAbsDiff,
    double PeakRelDiff,
    double HighlightPixelRatioRef,
    double HighlightPixelRatioActual,
    double HighlightPixelRatioDiff,
    double HighlightPreservationRatio,
    double TransparentRgbMae,
    double TransparentRgbMaxAbsDiff,
    int TransparentPixelCount,
    int NonFiniteRefCount,
    int NonFiniteActualCount,
    int NonFiniteMismatchCount,
    VisualHdrExposureState ExposureStateRef = VisualHdrExposureState.Unknown,
    VisualHdrExposureState ExposureStateActual = VisualHdrExposureState.Unknown,
    VisualHdrStage StageRef = VisualHdrStage.PrePostProcessing,
    VisualHdrStage StageActual = VisualHdrStage.PrePostProcessing);

public sealed record VisualHdrRegionComparisonResult(
    string Name,
    VisualReferenceProbeKind ProbeKind,
    int X,
    int Y,
    int Width,
    int Height,
    bool Clamped,
    bool Skipped,
    string? SkipReason,
    VisualHdrComparisonMetrics? Metrics,
    bool Passed,
    IReadOnlyList<string> FailureReasons);

public sealed record VisualHdrComparisonReport(
    VisualHdrStage Stage,
    VisualHdrExposureState ReferenceExposureState,
    VisualHdrExposureState ActualExposureState,
    VisualHdrThresholds Thresholds,
    VisualHdrComparisonMetrics FullFrameMetrics,
    IReadOnlyList<VisualHdrRegionComparisonResult> RegionResults,
    bool Passed,
    IReadOnlyList<string> FailureReasons,
    IReadOnlyList<string> Warnings,
    string? ReferenceHdrPath = null,
    string? ActualHdrPath = null,
    string? LogLuminanceDiffImagePath = null,
    string? HighlightMaskDiffImagePath = null,
    VisualDivergenceAnalysisReport? DivergenceAnalysis = null);

public sealed record VisualComparisonMetrics(
    int PixelCount,
    double MaeRgb,
    double MaeR,
    double MaeG,
    double MaeB,
    double MaeA,
    double RmseRgb,
    int MaxAbsDiffRgb,
    double PsnrDb,
    double Ssim,
    double MeanDeltaE76,
    double P95DeltaE76,
    double LinearMaeRgb,
    double PercentWithin2,
    double PercentWithin8,
    double PercentWithin16,
    double ReferenceNonBlackRatio,
    double ActualNonBlackRatio,
    bool HasHdrComparison,
    double HdrLinearMaeRgb,
    double HdrPeakValueRef,
    double HdrPeakValueActual,
    bool PsnrApplicable = true,
    double LuminanceMae = 0.0,
    double LuminanceRmse = 0.0,
    double LuminanceBias = 0.0,
    double AlphaMae = 0.0,
    double AlphaRmse = 0.0,
    int AlphaMaxAbsDiff = 0,
    VisualNormalComparisonMetrics? NormalMetrics = null,
    VisualDepthComparisonMetrics? DepthMetrics = null,
    VisualGeometryCoverageMetrics? CoverageMetrics = null,
    double TransparentRgbMae = 0.0,
    double TransparentRgbMaxAbsDiff = 0.0,
    int TransparentPixelCount = 0);

public sealed record VisualRegionComparisonResult(
    string Name,
    VisualReferenceProbeKind ProbeKind,
    int X,
    int Y,
    int Width,
    int Height,
    bool Clamped,
    bool Skipped,
    string? SkipReason,
    VisualComparisonMetrics? Metrics,
    bool Passed,
    IReadOnlyList<string> FailureReasons);

public sealed record VisualComparisonReport(
    string ReportId,
    DateTimeOffset GeneratedUtc,
    VisualReferenceMetadata Reference,
    VisualCaptureConditions ActualConditions,
    VisualConditionEquivalenceReport Equivalence,
    RendererPipelineTraceReport? PipelineTrace,
    VisualComparisonThresholds Thresholds,
    VisualComparisonMetrics FullFrameMetrics,
    IReadOnlyList<VisualRegionComparisonResult> RegionResults,
    bool Passed,
    IReadOnlyList<string> FailureReasons,
    IReadOnlyList<string> Warnings,
    string? ReferenceImagePath = null,
    string? ActualImagePath = null,
    string? DiffImagePath = null,
    string? SideBySideImagePath = null,
    VisualNormalComparisonMetrics? NormalMetrics = null,
    VisualDepthComparisonMetrics? DepthMetrics = null,
    VisualGeometryCoverageMetrics? CoverageMetrics = null,
    VisualDivergenceAnalysisReport? DivergenceAnalysis = null,
    VisualHdrComparisonReport? PreTonemapHdrReport = null,
    VisualStageDivergenceKind StageDivergence = VisualStageDivergenceKind.None,
    string? StageDivergenceDiagnosis = null)
{
    private static readonly JsonSerializerOptions ReadOnlySerializerOptions = CreateReadOnlyJsonSerializerOptions();

    public static JsonSerializerOptions JsonOptions => ReadOnlySerializerOptions;

    private static JsonSerializerOptions CreateReadOnlyJsonSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public string ToJson() =>
        JsonSerializer.Serialize(this, ReadOnlySerializerOptions);

    public void WriteJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, this, ReadOnlySerializerOptions);
    }

    public static VisualComparisonReport FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<VisualComparisonReport>(json, ReadOnlySerializerOptions)
            ?? throw new InvalidDataException("Visual comparison report JSON deserialized to null.");
    }

    public static VisualComparisonReport ReadJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<VisualComparisonReport>(stream, ReadOnlySerializerOptions)
            ?? throw new InvalidDataException($"Visual comparison report at '{path}' deserialized to null.");
    }

    public string FormatMarkdownSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Visual Comparison Report: {ReportId}");
        sb.AppendLine();
        sb.AppendLine($"- Status: {(Passed ? "PASS" : "FAIL")}");
        sb.AppendLine($"- Generated UTC: {GeneratedUtc.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- Reference: `{Reference.ReferenceId}` ({Reference.SourceKind}, {Reference.RenderPipeline}, {Reference.Resolution.Width}x{Reference.Resolution.Height})");
        sb.AppendLine($"- Actual Backend: `{ActualConditions.BackendKind}` (`{ActualConditions.BackendDeviceName}`, software={ActualConditions.IsSoftwareBackend})");
        sb.AppendLine($"- Equivalence: exact={Equivalence.ExactCount}, equivalent={Equivalence.EquivalentCount}, expectedLimitation={Equivalence.ExpectedLimitationCount}, mismatch={Equivalence.MismatchCount}");
        sb.AppendLine();
        sb.AppendLine("## Full-Frame Metrics");
        sb.AppendLine();
        sb.AppendLine($"- MAE RGB: {FullFrameMetrics.MaeRgb.ToString("F4", CultureInfo.InvariantCulture)} (R={FullFrameMetrics.MaeR.ToString("F4", CultureInfo.InvariantCulture)}, G={FullFrameMetrics.MaeG.ToString("F4", CultureInfo.InvariantCulture)}, B={FullFrameMetrics.MaeB.ToString("F4", CultureInfo.InvariantCulture)}, A={FullFrameMetrics.MaeA.ToString("F4", CultureInfo.InvariantCulture)})");
        sb.AppendLine($"- RMSE RGB: {FullFrameMetrics.RmseRgb.ToString("F4", CultureInfo.InvariantCulture)} | MaxAbsDiff: {FullFrameMetrics.MaxAbsDiffRgb}");
        string fullPsnr = FormatPsnr(FullFrameMetrics.PsnrDb, FullFrameMetrics.PsnrApplicable, "F3");
        sb.AppendLine($"- PSNR: {fullPsnr} | SSIM: {FullFrameMetrics.Ssim.ToString("F5", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- Luminance (BT.709): MAE={FullFrameMetrics.LuminanceMae.ToString("F4", CultureInfo.InvariantCulture)}, RMSE={FullFrameMetrics.LuminanceRmse.ToString("F4", CultureInfo.InvariantCulture)}, Bias={FullFrameMetrics.LuminanceBias.ToString("F4", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- Alpha: MAE={FullFrameMetrics.AlphaMae.ToString("F4", CultureInfo.InvariantCulture)}, RMSE={FullFrameMetrics.AlphaRmse.ToString("F4", CultureInfo.InvariantCulture)}, MaxAbsDiff={FullFrameMetrics.AlphaMaxAbsDiff}");
        if (FullFrameMetrics.TransparentPixelCount > 0)
        {
            sb.AppendLine($"- Transparent RGB (alpha==0): MAE={FullFrameMetrics.TransparentRgbMae.ToString("F4", CultureInfo.InvariantCulture)}, MaxAbsDiff={FullFrameMetrics.TransparentRgbMaxAbsDiff.ToString("F4", CultureInfo.InvariantCulture)}, pixels={FullFrameMetrics.TransparentPixelCount}");
        }
        sb.AppendLine($"- DeltaE76: mean={FullFrameMetrics.MeanDeltaE76.ToString("F4", CultureInfo.InvariantCulture)}, p95={FullFrameMetrics.P95DeltaE76.ToString("F4", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- Linear MAE RGB: {FullFrameMetrics.LinearMaeRgb.ToString("F6", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- Within 2/8/16: {FullFrameMetrics.PercentWithin2.ToString("F2", CultureInfo.InvariantCulture)}% / {FullFrameMetrics.PercentWithin8.ToString("F2", CultureInfo.InvariantCulture)}% / {FullFrameMetrics.PercentWithin16.ToString("F2", CultureInfo.InvariantCulture)}%");
        sb.AppendLine($"- Non-black ratio: ref={FullFrameMetrics.ReferenceNonBlackRatio.ToString("F4", CultureInfo.InvariantCulture)}, actual={FullFrameMetrics.ActualNonBlackRatio.ToString("F4", CultureInfo.InvariantCulture)}");
        if (FullFrameMetrics.HasHdrComparison)
        {
            sb.AppendLine($"- HDR Linear MAE RGB: {FullFrameMetrics.HdrLinearMaeRgb.ToString("F6", CultureInfo.InvariantCulture)} (peak ref={FullFrameMetrics.HdrPeakValueRef.ToString("F4", CultureInfo.InvariantCulture)}, actual={FullFrameMetrics.HdrPeakValueActual.ToString("F4", CultureInfo.InvariantCulture)})");
        }

        var normalMetrics = NormalMetrics ?? FullFrameMetrics.NormalMetrics;
        if (normalMetrics != null)
        {
            sb.AppendLine($"- Normals: mean={normalMetrics.MeanAngularErrorDegrees.ToString("F4", CultureInfo.InvariantCulture)} deg, p95={normalMetrics.P95AngularErrorDegrees.ToString("F4", CultureInfo.InvariantCulture)} deg, max={normalMetrics.MaxAngularErrorDegrees.ToString("F4", CultureInfo.InvariantCulture)} deg (valid={normalMetrics.ValidNormalPixelCount}, ratio={normalMetrics.ValidNormalRatio.ToString("F4", CultureInfo.InvariantCulture)})");
        }

        var depthMetrics = DepthMetrics ?? FullFrameMetrics.DepthMetrics;
        if (depthMetrics != null)
        {
            sb.AppendLine($"- Linear Depth: MAE={depthMetrics.LinearDepthMae.ToString("F6", CultureInfo.InvariantCulture)}, RMSE={depthMetrics.LinearDepthRmse.ToString("F6", CultureInfo.InvariantCulture)}, MaxAbsDiff={depthMetrics.LinearDepthMaxAbsDiff.ToString("F6", CultureInfo.InvariantCulture)}, RelMAE={depthMetrics.RelativeDepthMae.ToString("F6", CultureInfo.InvariantCulture)} (valid={depthMetrics.ValidDepthPixelCount}, ratio={depthMetrics.ValidDepthRatio.ToString("F4", CultureInfo.InvariantCulture)})");
        }

        var coverageMetrics = CoverageMetrics ?? FullFrameMetrics.CoverageMetrics;
        if (coverageMetrics != null)
        {
            sb.AppendLine($"- Geometry Coverage: ref={coverageMetrics.ReferenceCoverageRatio.ToString("F4", CultureInfo.InvariantCulture)}, actual={coverageMetrics.ActualCoverageRatio.ToString("F4", CultureInfo.InvariantCulture)}, IoU={coverageMetrics.IntersectionOverUnion.ToString("F4", CultureInfo.InvariantCulture)}, missing={coverageMetrics.MissingGeometryPixels}, extra={coverageMetrics.ExtraGeometryPixels}, mismatchRatio={coverageMetrics.CoverageMismatchRatio.ToString("F4", CultureInfo.InvariantCulture)}");
        }

        if (PreTonemapHdrReport != null || StageDivergence != VisualStageDivergenceKind.None)
        {
            sb.AppendLine();
            sb.AppendLine("## Pre-Tonemapping HDR & Stage Classification");
            sb.AppendLine();
            sb.AppendLine($"- Stage divergence: `{StageDivergence}`");
            if (!string.IsNullOrWhiteSpace(StageDivergenceDiagnosis))
            {
                sb.AppendLine($"- Diagnosis: {StageDivergenceDiagnosis}");
            }
            if (PreTonemapHdrReport != null)
            {
                var hm = PreTonemapHdrReport.FullFrameMetrics;
                sb.AppendLine($"- Pre-tonemap status: {(PreTonemapHdrReport.Passed ? "PASS" : "FAIL")} (stage={PreTonemapHdrReport.Stage}, refExposure={PreTonemapHdrReport.ReferenceExposureState}, actualExposure={PreTonemapHdrReport.ActualExposureState})");
                sb.AppendLine($"- HDR MAE RGB: {hm.MaeRgb.ToString("F6", CultureInfo.InvariantCulture)} (R={hm.MaeR.ToString("F6", CultureInfo.InvariantCulture)}, G={hm.MaeG.ToString("F6", CultureInfo.InvariantCulture)}, B={hm.MaeB.ToString("F6", CultureInfo.InvariantCulture)}) | RMSE={hm.RmseRgb.ToString("F6", CultureInfo.InvariantCulture)} | MaxAbsDiff={hm.MaxAbsDiffRgb.ToString("F6", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"- HDR Linear Luminance: MAE={hm.LinearLuminanceMae.ToString("F6", CultureInfo.InvariantCulture)}, RMSE={hm.LinearLuminanceRmse.ToString("F6", CultureInfo.InvariantCulture)}, Bias={hm.LinearLuminanceBias.ToString("F6", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"- HDR Log2 Luminance: MAE={hm.LogLuminanceMae.ToString("F6", CultureInfo.InvariantCulture)}, RMSE={hm.LogLuminanceRmse.ToString("F6", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"- HDR Peak: ref={hm.PeakValueRef.ToString("F4", CultureInfo.InvariantCulture)}, actual={hm.PeakValueActual.ToString("F4", CultureInfo.InvariantCulture)}, absDiff={hm.PeakAbsDiff.ToString("F4", CultureInfo.InvariantCulture)}, relDiff={hm.PeakRelDiff.ToString("F4", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"- HDR Highlights (>1.0): ref={hm.HighlightPixelRatioRef.ToString("F5", CultureInfo.InvariantCulture)}, actual={hm.HighlightPixelRatioActual.ToString("F5", CultureInfo.InvariantCulture)}, preservation={hm.HighlightPreservationRatio.ToString("F4", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"- HDR Alpha: MAE={hm.AlphaMae.ToString("F6", CultureInfo.InvariantCulture)}, RMSE={hm.AlphaRmse.ToString("F6", CultureInfo.InvariantCulture)}, MaxAbsDiff={hm.AlphaMaxAbsDiff.ToString("F6", CultureInfo.InvariantCulture)}");
                if (hm.TransparentPixelCount > 0)
                {
                    sb.AppendLine($"- HDR Transparent RGB (alpha==0): MAE={hm.TransparentRgbMae.ToString("F6", CultureInfo.InvariantCulture)}, MaxAbsDiff={hm.TransparentRgbMaxAbsDiff.ToString("F6", CultureInfo.InvariantCulture)}, pixels={hm.TransparentPixelCount}");
                }
                if (hm.NonFiniteRefCount > 0 || hm.NonFiniteActualCount > 0 || hm.NonFiniteMismatchCount > 0)
                {
                    sb.AppendLine($"- HDR Non-Finite: ref={hm.NonFiniteRefCount}, actual={hm.NonFiniteActualCount}, mismatches={hm.NonFiniteMismatchCount}");
                }
            }
        }

        if (RegionResults.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Regions of Interest");
            sb.AppendLine();
            sb.AppendLine("| Region | Probe | Bounds | Status | MAE RGB | SSIM | Mean dE76 | PSNR dB |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
            for (int i = 0; i < RegionResults.Count; i++)
            {
                var r = RegionResults[i];
                if (r.Skipped || r.Metrics == null)
                {
                    sb.AppendLine($"| {r.Name} | {r.ProbeKind} | ({r.X},{r.Y}) {r.Width}x{r.Height} | SKIP ({r.SkipReason}) | - | - | - | - |");
                }
                else
                {
                    var m = r.Metrics;
                    string psnr = FormatPsnrTableCell(m.PsnrDb, m.PsnrApplicable);
                    sb.AppendLine($"| {r.Name} | {r.ProbeKind} | ({r.X},{r.Y}) {r.Width}x{r.Height} | {(r.Passed ? "PASS" : "FAIL")} | {m.MaeRgb.ToString("F3", CultureInfo.InvariantCulture)} | {m.Ssim.ToString("F4", CultureInfo.InvariantCulture)} | {m.MeanDeltaE76.ToString("F3", CultureInfo.InvariantCulture)} | {psnr} |");
                }
            }
        }

        if (DivergenceAnalysis != null)
        {
            sb.AppendLine();
            sb.AppendLine("## Divergence Analysis");
            sb.AppendLine();
            sb.AppendLine($"- Total divergent pixels: {DivergenceAnalysis.TotalDivergentPixels} ({(DivergenceAnalysis.DivergentPixelRatio * 100.0).ToString("F3", CultureInfo.InvariantCulture)}%)");
            sb.AppendLine($"- Detected regions: {DivergenceAnalysis.Regions.Count}");

            if (DivergenceAnalysis.Regions.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("| # | Bounds | Pixels | Ratio | Mean Err | Max Err | Severity | Channel | Primary Attribution |");
                sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
                for (int i = 0; i < DivergenceAnalysis.Regions.Count; i++)
                {
                    var region = DivergenceAnalysis.Regions[i];
                    string primary = region.Attributions.Count > 0
                        ? FormatAttributionSummary(region.Attributions[0])
                        : "-";
                    sb.AppendLine(
                        $"| {region.RegionIndex} | ({region.X},{region.Y}) {region.Width}x{region.Height} | {region.DivergentPixelCount} | " +
                        $"{region.RegionDivergenceRatio.ToString("F3", CultureInfo.InvariantCulture)} | {region.MeanError.ToString("F3", CultureInfo.InvariantCulture)} | " +
                        $"{region.MaxError.ToString("F3", CultureInfo.InvariantCulture)} | {region.SeverityScore.ToString("F2", CultureInfo.InvariantCulture)} | " +
                        $"{region.DominantChannel} | {primary} |");
                }
            }

            if (DivergenceAnalysis.TopCulprits.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Top Culprits");
                sb.AppendLine();
                for (int i = 0; i < DivergenceAnalysis.TopCulprits.Count; i++)
                {
                    var culprit = DivergenceAnalysis.TopCulprits[i];
                    sb.AppendLine(
                        $"- {FormatAttributionSummary(culprit)} — {culprit.DivergentPixelCount} px ({(culprit.ShareOfRegionDivergentPixels * 100.0).ToString("F2", CultureInfo.InvariantCulture)}%)");
                }
            }
        }

        if (FailureReasons.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Failures");
            sb.AppendLine();
            for (int i = 0; i < FailureReasons.Count; i++)
            {
                sb.AppendLine($"- {FailureReasons[i]}");
            }
        }

        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Warnings");
            sb.AppendLine();
            for (int i = 0; i < Warnings.Count; i++)
            {
                sb.AppendLine($"- {Warnings[i]}");
            }
        }

        return sb.ToString();
    }

    private static string FormatPsnr(double psnrDb, bool applicable, string format)
    {
        if (!applicable || double.IsNaN(psnrDb))
        {
            return "N/A";
        }
        return double.IsPositiveInfinity(psnrDb)
            ? "Inf dB"
            : $"{psnrDb.ToString(format, CultureInfo.InvariantCulture)} dB";
    }

    private static string FormatPsnrTableCell(double psnrDb, bool applicable)
    {
        if (!applicable || double.IsNaN(psnrDb))
        {
            return "N/A";
        }
        return double.IsPositiveInfinity(psnrDb)
            ? "Inf"
            : psnrDb.ToString("F2", CultureInfo.InvariantCulture);
    }

    private static string FormatAttributionSummary(VisualDivergenceAttribution attribution)
    {
        if (attribution.Draw == null)
        {
            return $"objectId={attribution.ObjectId}, materialId={attribution.MaterialId}";
        }

        var d = attribution.Draw;
        string textureList = d.Textures.Count == 0
            ? "none"
            : string.Join(", ", d.Textures.Select(t => $"{t.SlotName}:{t.TextureName}"));
        return $"obj={d.GameObjectName} (#{d.ItemIndex}), mat={d.MaterialName} (key={d.MaterialKey}), tex=[{textureList}], shader={d.ShaderName}, variant={d.VariantKey}, pass={d.PassName}[{d.PassIndex}] ({d.LightMode})";
    }
}

public sealed record VisualReferenceManifestEntry(
    string ReferenceId,
    VisualReferenceSourceKind SourceKind,
    string SceneName,
    string ViewName,
    string MetadataPath,
    string MetadataSha256,
    string ImagePath,
    string ImageSha256,
    string? BundlePath = null,
    string? BundleSha256 = null,
    string? PreTonemapHdrPath = null,
    string? PreTonemapHdrSha256 = null,
    string? PreTonemapHdrFormat = null,
    VisualHdrExposureState? PreTonemapExposureState = null);

public sealed record VisualReferenceManifest(
    string SchemaVersion,
    DateTimeOffset UpdatedUtc,
    IReadOnlyList<VisualReferenceManifestEntry> Entries)
{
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

    public static VisualReferenceManifest ReadJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<VisualReferenceManifest>(stream, VisualComparisonReport.JsonOptions)
            ?? throw new InvalidDataException($"Visual reference manifest at '{path}' deserialized to null.");
    }

    public static string ComputeFileSha256(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        byte[] digest = SHA256.HashData(stream);
        return Convert.ToHexStringLower(digest);
    }
}
