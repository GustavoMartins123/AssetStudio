using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsVector4 = System.Numerics.Vector4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;

namespace AssetStudio.Avalonia.Services;

public sealed record ShaderPreviewFrame(int Width, int Height, byte[] RgbaPixels);

public enum ShaderPreviewFallbackKind
{
    NativeCompiled = 0,
    NativeCompiledWithRelaxedFallback = 1,
    ApproximatedPbr = 2,
    BasicFallback = 3
}

public sealed record ShaderPreviewFallbackEntry(
    string MaterialName,
    string ShaderName,
    ShaderPreviewFallbackKind Kind,
    string Reason,
    int OccurrenceCount = 1);

public sealed record ShaderPreviewFallbackSummary(
    int NativeCompiledCount,
    int RelaxedCompiledCount,
    int ApproximatedPbrCount,
    int BasicFallbackCount,
    IReadOnlyList<ShaderPreviewFallbackEntry> FallbackEntries)
{
    public static ShaderPreviewFallbackSummary Empty { get; } = new(0, 0, 0, 0, Array.Empty<ShaderPreviewFallbackEntry>());

    public int TotalMaterials => NativeCompiledCount + RelaxedCompiledCount + ApproximatedPbrCount + BasicFallbackCount;

    public int TotalFallbackOrApproximatedCount => RelaxedCompiledCount + ApproximatedPbrCount + BasicFallbackCount;

    public bool HasAnyFallback => TotalFallbackOrApproximatedCount > 0;

    public string FormatStatusSummary()
    {
        if (TotalMaterials == 0)
        {
            return "Shaders: none prepared";
        }
        if (!HasAnyFallback)
        {
            return $"Shaders: {NativeCompiledCount} native compiled";
        }

        var parts = new List<string>(4);
        if (NativeCompiledCount > 0) parts.Add($"{NativeCompiledCount} native");
        if (RelaxedCompiledCount > 0) parts.Add($"{RelaxedCompiledCount} relaxed");
        if (ApproximatedPbrCount > 0) parts.Add($"{ApproximatedPbrCount} approximated PBR");
        if (BasicFallbackCount > 0) parts.Add($"{BasicFallbackCount} basic fallback");
        return $"Shaders: {string.Join(", ", parts)}";
    }

    public string FormatDetailedReport(int maxEntries = 12)
    {
        var lines = new List<string> { FormatStatusSummary() };
        if (FallbackEntries.Count > 0)
        {
            int limit = maxEntries > 0 ? Math.Min(maxEntries, FallbackEntries.Count) : FallbackEntries.Count;
            for (int i = 0; i < limit; i++)
            {
                var entry = FallbackEntries[i];
                var shaderLabel = string.IsNullOrWhiteSpace(entry.ShaderName) ? "<unresolved>" : entry.ShaderName;
                var matLabel = string.IsNullOrWhiteSpace(entry.MaterialName) ? "<unnamed>" : entry.MaterialName;
                var countSuffix = entry.OccurrenceCount > 1 ? $" (x{entry.OccurrenceCount})" : string.Empty;
                lines.Add($"- [{entry.Kind}] {matLabel} / {shaderLabel}{countSuffix}: {entry.Reason}");
            }
            if (FallbackEntries.Count > limit)
            {
                lines.Add($"- ... and {FallbackEntries.Count - limit} more fallback shader entries");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }
}

internal sealed class Scene3DMaterialTextureException(string message, Exception cause) : IOException(message, cause);

public sealed record Scene3DShaderPrepareOptions(
    bool EnableShadows = true,
    bool EnableAdditionalLights = true,
    bool EnableLightmap = false,
    bool EnableDirLightmap = false,
    bool EnableShadowmask = false,
    int FogMode = 0)
{
    public static Scene3DShaderPrepareOptions Default { get; } = new();
    internal RenderPipelineKind? ScenePipeline { get; init; }
    public bool UseUniversalPipeline
    {
        get => ScenePipeline == RenderPipelineKind.Urp;
        init => ScenePipeline = value ? RenderPipelineKind.Urp : null;
    }
    internal bool? Use2DRenderer { get; init; }
    public bool? ProjectLinearColorSpace { get; init; }
    internal Scene3DHdrpFrameSettings? HdrpSettings { get; init; }
    internal Scene3DUrpRendererSettings? UrpSettings { get; init; }
    internal bool UseMainLightShadowCascades { get; init; }
    internal int AdditionalLightCount { get; init; }
    internal int ReflectionProbeCount { get; init; }
    internal IReadOnlyDictionary<string, NumericsVector4>? ShaderVectors { get; init; }
    internal bool HasHeightFogVolumes { get; init; }
    internal bool HasSceneShadowmask { get; init; }
    internal Scene3DUniqueMesh? TerrainMesh { get; init; }
    internal Scene3DTerrainLayerBindings? TerrainLayers { get; init; }
    internal int RendererIndex { get; init; } = -1;
    internal RenderPathKind RenderingPath { get; init; } = RenderPathKind.Unknown;
    internal int QualityLevel { get; init; } = -1;
    internal BuildTarget Platform { get; init; } = BuildTarget.NoTarget;
    internal bool IsLwrp { get; init; }
    internal int SupportedLitShaderMode { get; init; } = -1;

    internal static int ResolveEffectiveHdrpLitShaderMode(
        Scene3DHdrpFrameSettings? environmentSettings,
        Scene3DHdrpCameraData? cameraData,
        int fallbackMode = -1)
    {
        if (cameraData is { CustomRenderingSettings: true, CameraLitShaderMode: >= 0 and <= 2 } customCam)
        {
            return customCam.CameraLitShaderMode;
        }
        return environmentSettings?.SupportedLitShaderMode
            ?? cameraData?.SupportedLitShaderMode
            ?? fallbackMode;
    }

    internal static Scene3DHdrpFrameSettings? ResolveHdrpSettingsForCamera(
        Scene3DHdrpFrameSettings? environmentSettings,
        Scene3DHdrpCameraData? cameraData)
    {
        if (environmentSettings is not { } envHdrp)
        {
            return null;
        }

        if (cameraData is not { } camHdrp)
        {
            return envHdrp;
        }

        int effectiveLitMode = ResolveEffectiveHdrpLitShaderMode(envHdrp, camHdrp, envHdrp.SupportedLitShaderMode);
        int effectiveSubsurfaceBudget = camHdrp.SubsurfaceSampleBudget > 0
            ? camHdrp.SubsurfaceSampleBudget
            : envHdrp.SubsurfaceSampleBudget;
        return envHdrp with
        {
            SupportedLitShaderMode = effectiveLitMode,
            SubsurfaceSampleBudget = effectiveSubsurfaceBudget
        };
    }

    internal static Scene3DShaderPrepareOptions? ForEnvironment(
        Scene3DShaderPrepareOptions? options,
        Scene3DEnvironmentInfo? environment) =>
        ForEnvironment(options, environment, activeCamera: null);

    internal static Scene3DShaderPrepareOptions? ForEnvironment(
        Scene3DShaderPrepareOptions? options,
        Scene3DEnvironmentInfo? environment,
        Scene3DCameraInfo? activeCamera)
    {
        if (environment == null) return options;
        var descriptor = environment.PipelineDescriptor;
        int rendererIndex = activeCamera is { RendererIndex: >= 0 } cam
            ? cam.RendererIndex
            : descriptor?.DefaultRendererIndex ?? (options?.RendererIndex ?? -1);
        var renderingPath = environment.ResolveRenderingPathForCamera(activeCamera);
        int qualityLevel = descriptor != null
            ? descriptor.ActiveQualityLevelIndex
            : (options?.QualityLevel ?? -1);
        var platform = descriptor?.Platform ?? (options?.Platform ?? BuildTarget.NoTarget);
        bool isLwrp = descriptor?.Family == RenderPipelineFamily.Lwrp
            || string.Equals(environment.ActiveRenderPipeline, PlayerRenderPipelineSettings.Lightweight, StringComparison.OrdinalIgnoreCase);
        bool? projectLinear = options?.ProjectLinearColorSpace;
        if (projectLinear == null && descriptor != null && !string.IsNullOrWhiteSpace(descriptor.ColorSpace))
        {
            if (string.Equals(descriptor.ColorSpace, "Linear", StringComparison.OrdinalIgnoreCase))
            {
                projectLinear = true;
            }
            else if (string.Equals(descriptor.ColorSpace, "Gamma", StringComparison.OrdinalIgnoreCase))
            {
                projectLinear = false;
            }
        }

        string? activePipelineLabel = environment.ActiveRenderPipeline?.Trim();
        string? volumeFamilyLabel = environment.CameraVolumes?.PipelineFamilyName?.Trim();
        bool isHdrp = descriptor?.Family == RenderPipelineFamily.Hdrp
            || (!string.IsNullOrEmpty(activePipelineLabel)
                && (string.Equals(activePipelineLabel, PlayerRenderPipelineSettings.HighDefinition, StringComparison.OrdinalIgnoreCase)
                    || HdrpPipelineRules.IsHdrpProjectHint(activePipelineLabel)))
            || (!string.IsNullOrEmpty(volumeFamilyLabel)
                && HdrpPipelineRules.IsHdrpProjectHint(volumeFamilyLabel));
        if (isHdrp)
        {
            var resolvedHdrp = ResolveHdrpSettingsForCamera(environment.HdrpSettings, activeCamera?.Hdrp);
            int litShaderMode = ResolveEffectiveHdrpLitShaderMode(resolvedHdrp ?? environment.HdrpSettings, activeCamera?.Hdrp, options?.SupportedLitShaderMode ?? -1);
            return (options ?? Default) with
            {
                ScenePipeline = RenderPipelineKind.Hdrp,
                HdrpSettings = resolvedHdrp,
                UrpSettings = null,
                Use2DRenderer = false,
                UseMainLightShadowCascades = false,
                ShaderVectors = environment.ShaderVectors,
                HasHeightFogVolumes = environment.HeightFog is { Volumes.Length: > 0 },
                RendererIndex = rendererIndex,
                RenderingPath = renderingPath,
                QualityLevel = qualityLevel,
                Platform = platform,
                IsLwrp = false,
                SupportedLitShaderMode = litShaderMode,
                ProjectLinearColorSpace = true
            };
        }

        bool isCustomSrp = descriptor?.Family == RenderPipelineFamily.CustomSrp
            || (!string.IsNullOrEmpty(activePipelineLabel) && CustomShaderRules.IsCustomSrpProjectHint(activePipelineLabel))
            || (!string.IsNullOrEmpty(volumeFamilyLabel) && CustomShaderRules.IsCustomSrpProjectHint(volumeFamilyLabel));
        bool isBuiltIn = descriptor?.Family == RenderPipelineFamily.BuiltIn
            || (!string.IsNullOrEmpty(activePipelineLabel)
                && (string.Equals(activePipelineLabel, "Built-in", StringComparison.OrdinalIgnoreCase)
                    || BuiltInPipelineRules.IsBuiltInProjectHint(activePipelineLabel)))
            || (!string.IsNullOrEmpty(volumeFamilyLabel)
                && (string.Equals(volumeFamilyLabel, "Built-in", StringComparison.OrdinalIgnoreCase)
                    || BuiltInPipelineRules.IsBuiltInProjectHint(volumeFamilyLabel)));
        if (isBuiltIn || isCustomSrp)
        {
            return (options ?? Default) with
            {
                ScenePipeline = isCustomSrp ? RenderPipelineKind.CustomSrp : RenderPipelineKind.BuiltIn,
                UrpSettings = null,
                HdrpSettings = null,
                Use2DRenderer = false,
                UseMainLightShadowCascades = false,
                HasHeightFogVolumes = false,
                ShaderVectors = environment.ShaderVectors,
                IsLwrp = false,
                SupportedLitShaderMode = -1,
                RendererIndex = rendererIndex,
                RenderingPath = renderingPath,
                QualityLevel = qualityLevel,
                Platform = platform,
                ProjectLinearColorSpace = projectLinear
            };
        }

        if (!environment.UsesUniversalPipeline && !isLwrp && descriptor?.Family != RenderPipelineFamily.Urp)
        {
            bool hasStalePipelineState = options != null && (
                options.ScenePipeline != null
                || options.UrpSettings.HasValue
                || options.HdrpSettings.HasValue
                || options.Use2DRenderer == true
                || options.UseMainLightShadowCascades
                || options.HasHeightFogVolumes
                || options.IsLwrp
                || options.SupportedLitShaderMode != -1);
            if (!hasStalePipelineState && descriptor == null && activeCamera == null && projectLinear == null)
            {
                return options;
            }

            return (options ?? Default) with
            {
                ScenePipeline = null,
                UrpSettings = null,
                HdrpSettings = null,
                Use2DRenderer = false,
                UseMainLightShadowCascades = false,
                HasHeightFogVolumes = false,
                ShaderVectors = environment.ShaderVectors,
                RendererIndex = rendererIndex,
                RenderingPath = renderingPath,
                QualityLevel = qualityLevel,
                Platform = platform,
                IsLwrp = false,
                SupportedLitShaderMode = -1,
                ProjectLinearColorSpace = projectLinear
            };
        }

        var urpSettings = environment.ResolveUrpSettingsForCamera(activeCamera);
        isLwrp = isLwrp || LwrpPipelineRules.IsLwrpGeneration(urpSettings?.UrpGeneration ?? 0);
        string resolvedRendererName = environment.ResolveRendererNameForCamera(activeCamera);
        bool inferred2D = renderingPath == RenderPathKind.Renderer2D
            || string.Equals(resolvedRendererName, PlayerRenderPipelineSettings.Renderer2D, StringComparison.Ordinal);
        bool use2D = options?.ScenePipeline is null or RenderPipelineKind.Urp
            ? (options?.Use2DRenderer ?? inferred2D)
            : inferred2D;
        return (options ?? Default) with
        {
            ScenePipeline = RenderPipelineKind.Urp,
            UrpSettings = urpSettings,
            HdrpSettings = null,
            HasHeightFogVolumes = false,
            UseMainLightShadowCascades = environment.ShadowSettings is { CascadeCount: > 1 },
            ShaderVectors = environment.ShaderVectors,
            Use2DRenderer = use2D,
            RendererIndex = rendererIndex,
            RenderingPath = renderingPath,
            QualityLevel = qualityLevel,
            Platform = platform,
            IsLwrp = isLwrp,
            SupportedLitShaderMode = -1,
            ProjectLinearColorSpace = projectLinear
        };
    }
}

internal closed record ShaderPreviewOperation;
internal sealed record ShaderPreviewRenderTarget(string Name, int Size, int Filter = 1)
{
    internal int Height { get; init; } = Size;
    internal PreviewTextureFormat Format { get; init; } = PreviewTextureFormat.Rgba16Float;
    internal int ArraySize { get; init; } = 1;
    internal int MipLevels { get; init; } = 1;
    internal bool UnorderedAccess { get; init; }
    internal int Wrap { get; init; } = 1;
    internal NumericsVector4 ClearColor { get; init; }
    internal ShaderPreviewTextureDimension Dimension => ArraySize > 1
        ? ShaderPreviewTextureDimension.Texture2DArray : ShaderPreviewTextureDimension.Texture2D;
}
internal sealed record ShaderPreviewComputeBuffer(string Name, int Count, int Stride);
internal enum ShaderPreviewPointPass { None, Collect, Draw }
internal closed record ShaderPreviewProgramOperation : ShaderPreviewOperation
{
    internal abstract IEnumerable<ShaderPreviewStage> Stages { get; }
    internal IReadOnlyDictionary<string, ShaderPreviewRenderTarget>? Inputs { get; init; }
    internal IReadOnlyDictionary<string, ShaderPreviewComputeBuffer>? ComputeBuffers { get; init; }
    internal IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData>? StructuredBuffers { get; init; }
    internal IReadOnlyDictionary<string, NumericsVector4>? Values { get; init; }
    internal IReadOnlyDictionary<string, NumericsVector4[]>? VectorArrays { get; init; }
    internal IReadOnlyDictionary<string, string>? TextureSources { get; init; }
    internal string TextureSource(string name) => TextureSources?.GetValueOrDefault(name) ?? name;

    internal bool TryGetVector(string name, int arraySize, int element, out NumericsVector4 value)
    {
        if (VectorArrays?.TryGetValue(name, out var elements) == true && elements.Length == arraySize)
        {
            value = elements[element];
            return true;
        }
        value = default;
        return arraySize == 1 && Values?.TryGetValue(name, out value) == true;
    }
}
internal sealed record ShaderPreviewDraw(LegacyShaderPreviewPass Pass, ShaderPreviewLight Light, int SkyboxSide = -1) : ShaderPreviewProgramOperation
{
    internal override IEnumerable<ShaderPreviewStage> Stages => Pass.Stages;
    internal LegacyShaderPreviewPass? InstancedPass { get; init; }
    internal bool IsTerrainLayerAddPass { get; init; }
    internal ShaderPreviewRenderTarget? Output { get; init; }
    internal IReadOnlyList<ShaderPreviewRenderTarget>? AdditionalOutputs { get; init; }
    internal IReadOnlyList<PreviewRenderTargetBlendDesc>? ColorTargetBlends { get; init; }
    internal bool UseSceneDepthForOutput { get; init; }
    internal IReadOnlyDictionary<string, NumericsMatrix4x4>? Matrices { get; init; }
    internal ShaderPreviewGeometry? Geometry { get; init; }
    internal ShaderPreviewViewport? Viewport { get; init; }
    internal int ProceduralVertexCount { get; init; }
    internal NumericsVector4? VertexColor { get; init; }
    internal ShaderPreviewBillboard? Billboard { get; init; }
    internal ShaderPreviewPointPass PointPass { get; init; }
}
internal sealed record ShaderPreviewDispatch(ShaderPreviewComputeKernel Kernel, uint Width, uint Height, uint Depth = 1) : ShaderPreviewProgramOperation
{
    internal override IEnumerable<ShaderPreviewStage> Stages => [Kernel.Stage];
    internal IReadOnlyDictionary<string, ShaderPreviewRenderTarget>? TextureOutputs { get; init; }
    internal bool ClearOutputs { get; init; }
}
internal sealed record ShaderPreviewCopyMip(ShaderPreviewRenderTarget Source, ShaderPreviewRenderTarget Destination, int Mip) : ShaderPreviewOperation;
internal sealed record ShaderPreviewPresentSlice(ShaderPreviewRenderTarget Source, int Slice) : ShaderPreviewOperation;
internal sealed record ShaderPreviewGrab(string TextureName, bool Once) : ShaderPreviewOperation;
internal readonly record struct ShaderPreviewLight(NumericsVector3 Direction, NumericsVector3 Color);
internal readonly record struct ShaderPreviewViewport(int X, int Y, int Size);
internal enum ShaderPreviewGeometry { Sphere, Plane, Volume, Skybox, Particles, ScreenQuad, Text, UnitQuad, UiElements, Terrain }

internal readonly record struct BuiltInAdditionalForwardAddDraw(LightType Kind, ShaderPreviewDraw Draw);

internal sealed record ShaderPreviewScene(
    string ShaderName, ShaderPreviewGeometry Geometry, bool IsAnimated, IReadOnlyList<ShaderPreviewOperation> Operations,
    NumericsVector3 AmbientLinear, IReadOnlyList<ShaderPreviewLight> Lights,
    IReadOnlyDictionary<string, NumericsVector4> Values,
    IReadOnlyDictionary<string, ShaderPreviewTexture> Textures, IReadOnlyList<string> UnusedMaterialKeywords,
    BuiltInLightingPass LightingPass, ImageEffectPass? ImageEffect, IReadOnlySet<string> CameraTextures)
{
    internal IReadOnlyList<PreviewSpecializationConstantOverride>? PreviewOverrides { get; init; }
    internal LegacyShaderPreviewPass? OverridePass { get; init; }
    internal NoisePreviewSettings? NoiseSettings { get; init; }
    internal HdrpLitPreview? HdrpLitPreview { get; init; }
    internal bool SerializedShader { get; init; }
    internal uint DepthBlitSamples { get; init; }
    internal ShaderPreviewStereoLayout? StereoLayout { get; init; }
    internal TerrainPreviewMesh? TerrainMesh { get; init; }
    internal string? SampleFontName { get; init; }
    internal bool UniversalPipeline { get; init; }
    internal bool HasHeightFogVolumes { get; init; }
    internal Scene3DHdrpFrameSettings? HdrpSettings { get; init; }
    internal Scene3DUrpRendererSettings? UrpSettings { get; init; }
    internal int RenderQueue { get; init; } = 2000;
    internal RenderPipelineKind PipelineKind { get; init; } = RenderPipelineKind.BuiltIn;
    internal IRenderPipelineProvider? PipelineProvider { get; init; }
    internal IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData>? StructuredBuffers { get; init; }
    private readonly bool? _linearColorSpace;
    internal bool LinearColorSpace
    {
        get => _linearColorSpace ?? (UniversalPipeline || PipelineKind is RenderPipelineKind.Urp or RenderPipelineKind.Hdrp);
        init => _linearColorSpace = value;
    }
    internal ShaderPreviewDraw? HdrpDepthDraw { get; init; }
    internal ShaderPreviewDraw? HdrpDecalBufferDepthDraw { get; init; }
    internal ShaderPreviewDraw? HdrpDecalEmissiveDraw { get; init; }
    internal ShaderPreviewDraw? HdrpTransparentBackfaceDraw { get; init; }
    internal ShaderPreviewDraw? HdrpTransparentDepthPrepassDraw { get; init; }
    internal ShaderPreviewDraw? HdrpTransparentDepthPostpassDraw { get; init; }
    internal ShaderPreviewDraw? HdrpMotionVectorsDraw { get; init; }
    internal ShaderPreviewDraw? UrpDepthNormalsDraw { get; init; }
    internal LegacyShaderPreviewPass? UrpDepthNormalsPass => UrpDepthNormalsDraw?.Pass;
    internal ShaderPreviewDraw? UrpDecalEmissiveDraw { get; init; }
    internal bool IsHdrpDistortionOnly { get; init; }
    internal ShaderPreviewDraw? HdrpDistortionDraw { get; init; }
    internal ShaderPreviewDraw? ShadowCasterDraw { get; init; }
    internal ShaderPreviewDraw? ForwardAddDraw { get; init; }
    internal ShaderPreviewDraw? ForwardAddSpotDraw { get; init; }
    internal ShaderPreviewDraw? ForwardAddDirectionalDraw { get; init; }
    internal ShaderPreviewDraw? DepthNormalsDraw { get; init; }
    internal ShaderPreviewDraw? DepthOnlyDraw { get; init; }
    internal IReadOnlyList<ShaderPreviewDraw>? AdditionalForwardAddDraws { get; init; }
    internal IReadOnlyList<BuiltInAdditionalForwardAddDraw>? TypedAdditionalForwardAddDraws { get; init; }
    internal IReadOnlyList<ShaderPreviewDraw>? AdditionalShadowCasterDraws { get; init; }
    internal bool FlatUvBake { get; init; }
    internal bool PreserveAlpha { get; init; }
    internal int? OutputSizeOverride { get; init; }
    internal ShaderPreviewFallbackKind FallbackKind { get; init; } = ShaderPreviewFallbackKind.NativeCompiled;
    private readonly ShaderExecutionMode? _executionMode;
    internal ShaderExecutionMode ExecutionMode
    {
        get => _executionMode ?? FallbackKind switch
        {
            ShaderPreviewFallbackKind.NativeCompiled => ShaderExecutionMode.OriginalNative,
            ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback => ShaderExecutionMode.CompatibleTranslation,
            ShaderPreviewFallbackKind.ApproximatedPbr => ShaderExecutionMode.ApproximateInterpretation,
            _ => ShaderExecutionMode.UnsupportedFallback
        };
        init => _executionMode = value;
    }
    internal string? FallbackReason { get; init; }
    internal IReadOnlyList<string> FallbackNotes { get; init; } = Array.Empty<string>();
    internal IReadOnlyList<ShaderPreparationDiagnostic> PreparationDiagnostics { get; init; } = Array.Empty<ShaderPreparationDiagnostic>();
    internal IReadOnlyList<ShaderVariantDiagnosticReport> VariantDiagnostics { get; init; } = Array.Empty<ShaderVariantDiagnosticReport>();
    internal IReadOnlyDictionary<string, int>? IntValues { get; init; }
}

internal enum UrpDynamicTextureKind : byte
{
    None = 0,
    UrpDBuffer0 = 1,
    UrpDBuffer1 = 2,
    UrpDBuffer2 = 3,
    CameraNormalsTexture = 4,
    RenderingLayersTexture = 5,
    ScreenSpaceOcclusion = 6,
    SpecCube0 = 7,
    SpecCube1 = 8,
    GlossyEnvironmentCube = 9,
    ReflectionProbeAtlas = 10
}

internal sealed record ShaderPreviewTexture(
    int Width, int Height, int MipCount, PreviewTextureFormat Format, int BytesPerBlock, bool BlockCompressed, byte[] Pixels,
    int Filter, int Wrap, int Anisotropy, float MipBias, int ArraySize = 1, bool Comparison = false, int VolumeDepth = 0,
    ShaderPreviewTextureDimension Dimension = ShaderPreviewTextureDimension.Texture2D, bool Srgb = false,
    int WrapV = -1, int WrapW = -1)
{
    internal string? AssetCacheKey { get; init; }
    internal int UnityTextureUsage { get; init; }
    internal bool IsRgbmEncoded => UnityTextureUsage is 2 or 5 or 9;
    internal int LogicalPixelByteLength { get; init; }
    internal int EffectivePixelByteLength => LogicalPixelByteLength > 0 ? LogicalPixelByteLength : Pixels.Length;
    internal bool IsGpuResidentStub => Pixels.Length == 0 && LogicalPixelByteLength > 0 && !string.IsNullOrEmpty(AssetCacheKey);
    internal int EffectiveWrapV => WrapV >= 0 ? WrapV : Wrap;
    internal int EffectiveWrapW => WrapW >= 0 ? WrapW : Wrap;

    internal ShaderPreviewTexture ToGpuResidentStub() =>
        Pixels.Length == 0
            ? this
            : this with
            {
                Pixels = Array.Empty<byte>(),
                LogicalPixelByteLength = EffectivePixelByteLength
            };
}

internal readonly record struct ShaderPreviewCamera(float Yaw, float Pitch, float Distance, System.Numerics.Vector2 Pan = default)
{
    public static ShaderPreviewCamera Default => new(0, 0, 4);
    public const float Near = 0.1f, Far = 100;
    internal const float FieldOfView = 35 * MathF.PI / 180;
}

internal static partial class ShaderPreviewService
{
    internal const int RenderSize = 384;
    internal const int MaxDrawTargetSize = 2048;
    internal const int FramesPerSecond = 30;

    internal static bool UsesShaderPreview(int[] version) =>
        ShaderPreviewRendererFactory.Default.IsAvailable && ShaderPreviewReader.SupportsVersion(version);

    internal static PreviewShaderIrFormat DetectStageIrFormat(ReadOnlySpan<byte> bytecode) =>
        DxilStageReflector.DetectStageIrFormat(bytecode);

    internal static bool IsDxilBytecode(ReadOnlySpan<byte> bytecode) =>
        DxilStageReflector.IsDxilBytecode(bytecode);

    internal static DxilReflectionInfo ReflectDxilStage(ReadOnlySpan<byte> dxilBytecode) =>
        DxilStageReflector.ReflectDxilStage(dxilBytecode);

    internal static ShaderPreviewStage BuildDxilPreviewStage(byte[] dxilBytecode) =>
        DxilStageReflector.BuildDxilPreviewStage(dxilBytecode);

    internal static LegacyShaderPreviewPass PrepareDxilGraphicsPass(
        string passName,
        byte[] vertexDxil,
        byte[] fragmentDxil,
        ShaderPreviewState? state = null,
        string lightMode = "Always",
        IReadOnlyList<string>? keywords = null) =>
        DxilStageReflector.PrepareDxilGraphicsPass(passName, vertexDxil, fragmentDxil, state, lightMode, keywords);

    internal static ShaderPreviewComputeKernel PrepareDxilComputeKernel(string shaderName, string kernelName, byte[] computeDxil) =>
        ComputeShaderRules.PrepareDxilComputeKernel(shaderName, kernelName, computeDxil);

    internal static ShaderPreviewScene PrepareDxilForVulkan(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        ShaderPreviewSceneCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateMaterialShaderReference(shader, material);
        return PrepareD3d12DxilCore(shader, material, loadExternalSources, resolveAsset, cancellationToken, lights, cache ?? ShaderPreviewSceneCache.Shared);
    }

    internal static T ResolveReference<T>(PPtr<T> reference, SerializedFile source,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken token) where T : AssetStudio.Object
    {
        token.ThrowIfCancellationRequested();
        if (reference.IsNull)
        {
            throw new InvalidDataException($"The material has an empty {typeof(T).Name} reference.");
        }
        if (!reference.TryGetAssetsFile(out var target) && source.assetsManager?.LazyLoading == true)
        {
            loadExternalSources(source, token);
            reference.ResetCache();
            reference.TryGetAssetsFile(out target);
        }
        if (target == null)
        {
            throw new InvalidDataException($"The source file for the {typeof(T).Name} reference could not be loaded.");
        }
        if (target.TryGetObject(reference.m_PathID, out var asset) && asset is T typed)
        {
            return typed;
        }
        var handle = source.assetsManager?.ProjectIndex.GetHandle(target, reference.m_PathID);
        if (handle != null && resolveAsset(handle) is T resolved)
        {
            return resolved;
        }
        throw new InvalidDataException($"The {typeof(T).Name} reference {reference.m_PathID} could not be resolved in '{target.fileName}'.");
    }

    internal static ShaderPreviewScene PrepareFromReader(ShaderPreviewReader reader,
        Material? material = null,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        CancellationToken cancellationToken = default,
        bool sceneCameraTextures = false,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null,
        RenderPipelineKind? fallbackPipelineHint = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return PrepareCore(shader: null, reader, material,
            static (_, _) => { },
            static _ => null,
            cancellationToken,
            lights,
            pipelineRegistry,
            sceneCameraTextures,
            cache ?? ShaderPreviewSceneCache.Shared,
            sceneOptions,
            forceLinearSkybox: false,
            isPassCompatible: isPassCompatible,
            fallbackPipelineHint: fallbackPipelineHint);
    }

    internal static ShaderPreviewScene PrepareHdrpDecalProjectorFromReader(ShaderPreviewReader reader,
        Material? material = null,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        CancellationToken cancellationToken = default,
        bool sceneCameraTextures = true,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return PrepareCore(shader: null, reader, material,
            static (_, _) => { },
            static _ => null,
            cancellationToken,
            lights,
            pipelineRegistry ?? RenderPipelineRegistry.Default,
            sceneCameraTextures,
            cache ?? ShaderPreviewSceneCache.Shared,
            sceneOptions,
            forceLinearSkybox: false,
            isPassCompatible: isPassCompatible,
            hdrpDecalProjector: true);
    }

    internal static ShaderPreviewScene PrepareSkyboxFromReader(ShaderPreviewReader reader,
        Material? material = null,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        CancellationToken cancellationToken = default,
        ShaderPreviewSceneCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return PrepareCore(shader: null, reader, material,
            static (_, _) => { },
            static _ => null,
            cancellationToken,
            lights,
            pipelineRegistry ?? RenderPipelineRegistry.Default,
            sceneCameraTextures: false,
            cache ?? ShaderPreviewSceneCache.Shared,
            sceneOptions: null,
            forceLinearSkybox: true);
    }

    internal static ShaderPreviewScene Prepare(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null, bool sceneCameraTextures = false,
        ShaderPreviewSceneCache? cache = null,
        RenderPipelineKind? fallbackPipelineHint = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        cancellationToken.ThrowIfCancellationRequested();
        bool unity2019_3 = shader.version is [2019, 3, ..];
        bool windowParallax = unity2019_3 && ShaderPreviewReader.ReadName(shader) == EffectPreviewAssets.WindowShader;
        if (windowParallax && material == null)
        {
            // The isolated shader preview uses the serialized shop window material.
            material = EffectPreviewAssets.Require<Material>(shader, ClassIDType.Material, EffectPreviewAssets.ShopMaterial,
                resolveAsset, cancellationToken);
        }
        if (material != null)
        {
            var reference = material.m_Shader;
            if (reference.IsNull || reference.m_PathID != shader.m_PathID ||
                !reference.TryGetAssetsFile(out var file) ||
                AssetHandle.BuildUniqueID(file, reference.m_PathID) != AssetHandle.BuildUniqueID(shader.assetsFile, shader.m_PathID))
            {
                throw new InvalidOperationException("The selected material does not reference this shader.");
            }
        }
        if (shader.platforms != null
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D11) < 0
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.Vulkan) < 0
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D12) >= 0)
        {
            return PrepareD3d12DxilCore(shader, material, loadExternalSources, resolveAsset, cancellationToken, lights, cache ?? ShaderPreviewSceneCache.Shared);
        }
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        return PrepareCore(shader, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry, sceneCameraTextures, effectiveCache, sceneOptions: null, forceLinearSkybox: false,
            fallbackPipelineHint: fallbackPipelineHint);
    }

    internal static ShaderPreviewScene PrepareForScene3D(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null, ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateMaterialShaderReference(shader, material);

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        if (shader.platforms != null
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D11) < 0
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.Vulkan) < 0
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D12) >= 0)
        {
            return PrepareD3d12DxilCore(shader, material, loadExternalSources, resolveAsset, cancellationToken, lights, effectiveCache,
                sceneOptions ?? Scene3DShaderPrepareOptions.Default, sceneCameraTextures: true, isPassCompatible ?? IsSceneCompatiblePass);
        }
        var reader = effectiveCache.GetOrAddReader(shader);
        return PrepareCore(shader, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            sceneOptions ?? Scene3DShaderPrepareOptions.Default, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass);
    }

    internal static bool CanPrepareForScene3DWithCachedReader(
        ShaderPreviewReader reader,
        int[]? unityVersion,
        Scene3DShaderPrepareOptions? sceneOptions) =>
        CanPrepareForScene3DWithCachedReader(
            reader,
            unityVersion,
            sceneOptions,
            fallbackPipelineHint: null,
            forceLinearSkybox: false,
            hdrpDecalProjector: false,
            urpDecalProjector: false);

    internal static bool CanPrepareForScene3DWithCachedReader(
        ShaderPreviewReader reader,
        int[]? unityVersion,
        Scene3DShaderPrepareOptions? sceneOptions,
        RenderPipelineKind? fallbackPipelineHint,
        bool forceLinearSkybox,
        bool hdrpDecalProjector,
        bool urpDecalProjector)
    {
        if (reader == null
            || sceneOptions?.TerrainMesh != null
            || unityVersion is [2019, 3, ..]
            || reader is LegacyShaderPreview)
        {
            return false;
        }

        if (!forceLinearSkybox
            && !hdrpDecalProjector
            && !urpDecalProjector
            && (SerializedCameraShaderPreview.Find(reader.Name) != null
                || SplashShadowPreview.IsShadowEffect(reader.Name)
                || LegacyLightEffectsPreview.IsLightEffect(reader.Name)))
        {
            return false;
        }

        var selectedSubShader = TrySelectSubShaderForCachedReader(
            reader,
            sceneOptions,
            fallbackPipelineHint,
            hdrpDecalProjector,
            urpDecalProjector);
        if (selectedSubShader == null)
        {
            return false;
        }

        var passes = selectedSubShader.Passes;
        for (int p = 0; p < passes.Count; p++)
        {
            if (passes[p].Type == PassType.Use)
            {
                return false;
            }
        }

        return true;
    }

    private static ShaderPreviewSubShader? TrySelectSubShaderForCachedReader(
        ShaderPreviewReader reader,
        Scene3DShaderPrepareOptions? sceneOptions,
        RenderPipelineKind? fallbackPipelineHint,
        bool hdrpDecalProjector,
        bool urpDecalProjector)
    {
        try
        {
            if (hdrpDecalProjector || sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp)
            {
                return HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
            }

            if (urpDecalProjector || sceneOptions?.UseUniversalPipeline == true)
            {
                return UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
            }

            var readerPipeline = RenderPipelineDetector.Detect(reader, fallbackPipelineHint);
            if (readerPipeline == RenderPipelineKind.Urp)
            {
                var urpSub = UrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter: null)
                    ?? UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (urpSub != null)
                {
                    return urpSub;
                }
                if (fallbackPipelineHint == RenderPipelineKind.Urp && RenderPipelineDetector.Detect(reader) != RenderPipelineKind.Urp)
                {
                    _ = RenderPipelineRegistry.Default.Resolve(reader, shadowFilter: null, out var resolved);
                    return resolved;
                }
                return null;
            }

            if (readerPipeline == RenderPipelineKind.Hdrp)
            {
                var hdrpSub = HdrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter: null)
                    ?? HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (hdrpSub != null)
                {
                    return hdrpSub;
                }
            }

            _ = RenderPipelineRegistry.Default.Resolve(reader, shadowFilter: null, out var subShader);
            return subShader;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    internal static ShaderPreviewScene PrepareForScene3DWithReader(
        ShaderPreviewReader reader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(material);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        return PrepareCore(shader: null, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            sceneOptions ?? Scene3DShaderPrepareOptions.Default, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass);
    }

    internal static ShaderPreviewScene PrepareUrpDecalProjectorFromReader(ShaderPreviewReader reader,
        Material? material = null,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        CancellationToken cancellationToken = default,
        bool sceneCameraTextures = true,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var effectiveOptions = (sceneOptions ?? Scene3DShaderPrepareOptions.Default) with { ScenePipeline = RenderPipelineKind.Urp };
        return PrepareCore(shader: null, reader, material,
            static (_, _) => { },
            static _ => null,
            cancellationToken,
            lights,
            pipelineRegistry ?? RenderPipelineRegistry.Default,
            sceneCameraTextures,
            cache ?? ShaderPreviewSceneCache.Shared,
            effectiveOptions,
            forceLinearSkybox: false,
            isPassCompatible: isPassCompatible,
            urpDecalProjector: true);
    }

    internal static ShaderPreviewScene PrepareUrpDecalProjectorForScene3D(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null, ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateMaterialShaderReference(shader, material);

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        var effectiveOptions = (sceneOptions ?? Scene3DShaderPrepareOptions.Default) with { ScenePipeline = RenderPipelineKind.Urp };
        return PrepareCore(shader, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            effectiveOptions, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass,
            urpDecalProjector: true);
    }

    internal static ShaderPreviewScene PrepareHdrpDecalProjectorForScene3D(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null, ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateMaterialShaderReference(shader, material);

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        var effectiveOptions = (sceneOptions ?? Scene3DShaderPrepareOptions.Default) with { ScenePipeline = RenderPipelineKind.Hdrp };
        return PrepareCore(shader, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            effectiveOptions, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass,
            hdrpDecalProjector: true);
    }

    internal static ShaderPreviewScene PrepareUrpDecalProjectorForScene3DWithReader(
        ShaderPreviewReader reader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var effectiveOptions = (sceneOptions ?? Scene3DShaderPrepareOptions.Default) with { ScenePipeline = RenderPipelineKind.Urp };
        return PrepareCore(shader: null, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            effectiveOptions, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass,
            urpDecalProjector: true);
    }

    internal static ShaderPreviewScene PrepareHdrpDecalProjectorForScene3DWithReader(
        ShaderPreviewReader reader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var effectiveOptions = (sceneOptions ?? Scene3DShaderPrepareOptions.Default) with { ScenePipeline = RenderPipelineKind.Hdrp };
        return PrepareCore(shader: null, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            effectiveOptions, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass,
            hdrpDecalProjector: true);
    }

    internal static ShaderPreviewScene PrepareSkyboxForScene3DWithReader(
        ShaderPreviewReader reader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null,
        ShaderPreviewSceneCache? cache = null,
        Scene3DShaderPrepareOptions? sceneOptions = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        return PrepareCore(shader: null, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: false, effectiveCache,
            sceneOptions, forceLinearSkybox: true);
    }

    /// <summary>
    /// Prepares a Unity skybox shader (<c>Skybox/Procedural</c>, <c>Skybox/Cubemap</c>, <c>Skybox/6 Sided</c>,
    /// <c>Skybox/Panoramic</c>, or custom skybox shader) for linear HDR rendering in Scene 3D,
    /// omitting <c>UNITY_COLORSPACE_GAMMA</c> and preserving <see cref="ShaderPreviewDraw.SkyboxSide"/> for 6-sided skyboxes.
    /// </summary>
    internal static ShaderPreviewScene PrepareSkyboxForScene3D(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights = null,
        RenderPipelineRegistry? pipelineRegistry = null, ShaderPreviewSceneCache? cache = null, Scene3DShaderPrepareOptions? sceneOptions = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateMaterialShaderReference(shader, material);

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        return PrepareCore(shader, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: false, effectiveCache,
            sceneOptions, forceLinearSkybox: true);
    }

    private static void ValidateMaterialShaderReference(Shader shader, Material? material)
    {
        if (material == null)
        {
            return;
        }
        var reference = material.m_Shader;
        if (reference.IsNull || reference.m_PathID != shader.m_PathID)
        {
            throw new InvalidOperationException("The selected material does not reference this shader.");
        }
        if (reference.TryGetAssetsFile(out var file) &&
            AssetHandle.BuildUniqueID(file, reference.m_PathID) != AssetHandle.BuildUniqueID(shader.assetsFile, shader.m_PathID))
        {
            throw new InvalidOperationException("The selected material does not reference this shader.");
        }
    }
}
