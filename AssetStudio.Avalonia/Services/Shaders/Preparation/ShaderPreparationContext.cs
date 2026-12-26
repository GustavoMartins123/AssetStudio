using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Mutable per-preparation state bag threaded through all stages of <see cref="ShaderPreparationPipeline"/>.
/// Created once per asset preparation (never on the per-frame render hot path).
/// </summary>
internal sealed class ShaderPreparationContext
{
    internal ShaderPreparationContext(
        Shader? shader,
        ShaderPreviewReader reader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights,
        RenderPipelineRegistry? pipelineRegistry,
        bool sceneCameraTextures,
        ShaderPreviewSceneCache cache,
        Scene3DShaderPrepareOptions? sceneOptions,
        bool forceLinearSkybox,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        RenderPipelineKind? fallbackPipelineHint,
        bool hdrpDecalProjector,
        bool urpDecalProjector)
    {
        Shader = shader;
        Reader = reader;
        Material = material;
        LoadExternalSources = loadExternalSources;
        ResolveAsset = resolveAsset;
        CancellationToken = cancellationToken;
        RequestedLights = lights;
        PipelineRegistry = pipelineRegistry;
        SceneCameraTextures = sceneCameraTextures;
        Cache = cache;
        SceneOptions = sceneOptions;
        ForceLinearSkybox = forceLinearSkybox;
        IsPassCompatible = isPassCompatible;
        FallbackPipelineHint = fallbackPipelineHint;
        HdrpDecalProjector = hdrpDecalProjector;
        UrpDecalProjector = urpDecalProjector;
    }

    // Inputs
    internal Shader? Shader { get; }
    internal ShaderPreviewReader Reader { get; }
    internal Material? Material { get; }
    internal Action<SerializedFile, CancellationToken> LoadExternalSources { get; }
    internal Func<AssetHandle, AssetStudio.Object?> ResolveAsset { get; }
    internal CancellationToken CancellationToken { get; }
    internal IReadOnlyList<ShaderPreviewLight>? RequestedLights { get; }
    internal RenderPipelineRegistry? PipelineRegistry { get; }
    internal bool SceneCameraTextures { get; }
    internal ShaderPreviewSceneCache Cache { get; }
    internal Scene3DShaderPrepareOptions? SceneOptions { get; }
    internal bool ForceLinearSkybox { get; }
    internal Func<LegacyShaderPreviewPass, bool>? IsPassCompatible { get; }
    internal RenderPipelineKind? FallbackPipelineHint { get; }
    internal bool HdrpDecalProjector { get; }
    internal bool UrpDecalProjector { get; }

    // Stage 1: Shader identification
    internal bool Unity2019_3 { get; set; }
    internal bool WindowParallax { get; set; }
    internal IReadOnlyList<ShaderPreviewLight> Lights { get; set; } = Array.Empty<ShaderPreviewLight>();
    internal bool Serialized { get; set; }
    internal SerializedCameraShaderPreview? SceneEffect { get; set; }
    internal SerializedCameraShaderPreview? VolumetricEffect { get; set; }
    internal SerializedCameraShaderPreview? CameraPreview { get; set; }
    internal TerrainPreviewPass? TerrainPass { get; set; }
    internal uint DepthBlitSamples { get; set; }
    internal bool TextShader { get; set; }
    internal bool GuiShader { get; set; }
    internal bool UiElements { get; set; }
    internal bool IsShaderGraph { get; set; }

    // Stage 2: Render pipeline identification
    internal string? ShadowFilter { get; set; }
    internal BuiltInLightingPass LightingPass { get; set; }
    internal IRenderPipelineProvider PipelineProvider { get; set; } = null!;
    internal ShaderPreviewSubShader SubShader { get; set; } = null!;
    internal RenderPipelineKind DetectedPipelineKind { get; set; }
    internal bool IsBuiltInPipeline { get; set; }
    internal bool LinearColorSpace { get; set; }
    internal bool IsLwrp { get; set; }

    // Properties & geometry
    internal Dictionary<string, NumericsVector4> Values { get; set; } = null!;
    internal Dictionary<string, int> IntValues { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, UnityTexEnv> TextureSlots { get; set; } = null!;
    internal Func<LegacyShaderPreviewPass, bool>? EffectivePassPredicate { get; set; }
    internal ShaderPreviewGeometry Geometry { get; set; }

    // Stage 5, 6, 9: Textures, special terrain, expanded passes & pass selection
    internal Dictionary<string, ShaderPreviewTexture> Textures { get; } = new(StringComparer.Ordinal);
    internal string? SampleFontName { get; set; }
    internal TerrainPreviewMesh? TerrainMesh { get; set; }
    internal IReadOnlyDictionary<string, NumericsVector4[]>? TerrainArrays { get; set; }
    internal (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] Passes { get; set; } = [];
    internal ShaderPreviewPassDefinition[] AllPassDefinitions { get; set; } = [];
    internal ShaderPreviewPassDefinition[] EnabledPassDefinitions { get; set; } = [];
    internal int RenderQueue { get; set; } = 2000;
    internal bool UrpTransparent { get; set; }
    internal ShaderPreviewPassDefinition? HdrpColorPass { get; set; }
    internal ShaderPreviewPassDefinition? UrpDecalPass { get; set; }
    internal bool Rendering2D { get; set; }
    internal ShaderPreviewPassDefinition? Renderer2DPass { get; set; }

    // Stage 7: Keywords
    internal HashSet<string> MaterialKeywords { get; set; } = null!;
    internal HashSet<string> EnabledKeywords { get; set; } = null!;
    internal string[] UnusedKeywords { get; set; } = Array.Empty<string>();

    // Stage 8: Variant selection & primary operations
    internal List<ShaderPreviewOperation> Operations { get; set; } = [];
    internal List<string>? SrpPassErrors { get; set; }
    internal bool PrimaryUniversalForwardFailed { get; set; }
    internal ShaderPreviewDraw[] PreparedDraws { get; set; } = [];

    // Stage 13-16: Special effects, camera textures & operation graph validation state
    internal ImageEffectPass? ImageEffect { get; set; }
    internal HashSet<string> CameraTextures { get; } = new(StringComparer.Ordinal);
    internal NoisePreviewSettings? NoiseSettings { get; set; }
    internal HashSet<string> Captures { get; } = new(StringComparer.Ordinal);
    internal HashSet<ShaderPreviewRenderTarget> RenderedTargets { get; } = [];
    internal HashSet<ShaderPreviewComputeBuffer> WrittenBuffers { get; } = [];
    internal Dictionary<ShaderPreviewRenderTarget, HashSet<int>> CopiedMips { get; } = [];

    // Auxiliary passes
    internal ShaderPreviewDraw? ShadowCasterDraw { get; set; }
    internal ShaderPreviewDraw? ForwardAddDraw { get; set; }
    internal ShaderPreviewDraw? ForwardAddSpotDraw { get; set; }
    internal ShaderPreviewDraw? ForwardAddDirectionalDraw { get; set; }
    internal ShaderPreviewDraw? DepthNormalsDraw { get; set; }
    internal ShaderPreviewDraw? DepthOnlyDraw { get; set; }
    internal List<ShaderPreviewDraw>? AdditionalForwardAddDraws { get; set; }
    internal List<BuiltInAdditionalForwardAddDraw>? TypedAdditionalForwardAddDraws { get; set; }
    internal List<ShaderPreviewDraw>? AdditionalShadowCasterDraws { get; set; }
    internal ShaderPreviewDraw? HdrpDepthDraw { get; set; }
    internal ShaderPreviewDraw? HdrpDecalBufferDepthDraw { get; set; }
    internal ShaderPreviewDraw? HdrpDecalEmissiveDraw { get; set; }
    internal ShaderPreviewDraw? HdrpTransparentBackfaceDraw { get; set; }
    internal ShaderPreviewDraw? HdrpTransparentDepthPrepassDraw { get; set; }
    internal ShaderPreviewDraw? HdrpTransparentDepthPostpassDraw { get; set; }
    internal ShaderPreviewDraw? HdrpMotionVectorsDraw { get; set; }
    internal ShaderPreviewDraw? UrpDepthNormalsDraw { get; set; }
    internal ShaderPreviewDraw? UrpDecalEmissiveDraw { get; set; }
    internal bool IsHdrpDistortionOnly { get; set; }
    internal ShaderPreviewDraw? HdrpDistortionDraw { get; set; }

    internal bool IsAnimated { get; set; }
    internal ShaderExecutionMode? ExecutionMode { get; set; }
    internal ShaderPreparationDiagnostics Diagnostics { get; } = new();

    internal T Resolve<T>(SerializedFile source, PPtr<T> reference) where T : AssetStudio.Object =>
        ShaderPreviewService.ResolveReference(reference, source, LoadExternalSources, ResolveAsset, CancellationToken);

    internal MonoBehaviour ResolvePostProcessingResources() =>
        PostProcessingResourcesPreview.Find(Shader!, ResolveAsset, Resolve<MonoScript>, CancellationToken);
}
