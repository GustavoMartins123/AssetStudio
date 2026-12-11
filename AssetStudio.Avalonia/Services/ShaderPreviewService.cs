using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;

namespace AssetStudio.Avalonia.Services;

public sealed record ShaderPreviewFrame(int Width, int Height, byte[] RgbaPixels);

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
    internal Scene3DHdrpFrameSettings? HdrpSettings { get; init; }
    internal Scene3DUrpRendererSettings? UrpSettings { get; init; }
    internal int AdditionalLightCount { get; init; }
    internal int ReflectionProbeCount { get; init; }
    internal IReadOnlyDictionary<string, NumericsVector4>? ShaderVectors { get; init; }
    internal bool HasHeightFogVolumes { get; init; }
    internal bool HasSceneShadowmask { get; init; }
    internal Scene3DUniqueMesh? TerrainMesh { get; init; }
    internal Scene3DTerrainLayerBindings? TerrainLayers { get; init; }

    internal static Scene3DShaderPrepareOptions? ForEnvironment(Scene3DShaderPrepareOptions? options, Scene3DEnvironmentInfo? environment)
    {
        if (environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition)
            return (options ?? Default) with { ScenePipeline = RenderPipelineKind.Hdrp,
                HdrpSettings = environment.HdrpSettings, ShaderVectors = environment.ShaderVectors,
                HasHeightFogVolumes = environment.HeightFog is { Volumes.Length: > 0 } };
        if (environment?.UsesUniversalPipeline != true) return options;
        return (options ?? Default) with { ScenePipeline = RenderPipelineKind.Urp, UrpSettings = environment.UrpSettings,
            ShaderVectors = environment.ShaderVectors,
            Use2DRenderer = options?.Use2DRenderer ?? (environment.DefaultRenderer == PlayerRenderPipelineSettings.Renderer2D) };
    }
}

internal abstract record ShaderPreviewOperation;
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
internal abstract record ShaderPreviewProgramOperation : ShaderPreviewOperation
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

internal sealed record ShaderPreviewScene(
    string ShaderName, ShaderPreviewGeometry Geometry, bool IsAnimated, IReadOnlyList<ShaderPreviewOperation> Operations,
    NumericsVector3 AmbientLinear, IReadOnlyList<ShaderPreviewLight> Lights,
    IReadOnlyDictionary<string, NumericsVector4> Values,
    IReadOnlyDictionary<string, ShaderPreviewTexture> Textures, IReadOnlyList<string> UnusedMaterialKeywords,
    BuiltInLightingPass LightingPass, ImageEffectPass? ImageEffect, IReadOnlySet<string> CameraTextures)
{
    internal NoisePreviewSettings? NoiseSettings { get; init; }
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
    internal bool LinearColorSpace { get; init; }
    internal ShaderPreviewDraw? HdrpDepthDraw { get; init; }
    internal ShaderPreviewDraw? HdrpDecalBufferDepthDraw { get; init; }
    internal ShaderPreviewDraw? HdrpDecalEmissiveDraw { get; init; }
    internal ShaderPreviewDraw? UrpDepthNormalsDraw { get; init; }
    internal LegacyShaderPreviewPass? UrpDepthNormalsPass => UrpDepthNormalsDraw?.Pass;
    internal ShaderPreviewDraw? UrpDecalEmissiveDraw { get; init; }
    internal bool IsHdrpDistortionOnly { get; init; }
    internal ShaderPreviewDraw? HdrpDistortionDraw { get; init; }
    internal ShaderPreviewDraw? ShadowCasterDraw { get; init; }
    internal ShaderPreviewDraw? ForwardAddDraw { get; init; }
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
    internal int EffectiveWrapV => WrapV >= 0 ? WrapV : Wrap;
    internal int EffectiveWrapW => WrapW >= 0 ? WrapW : Wrap;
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
    private static readonly ShaderPreviewLight[] PreviewLights =
    [
        new(NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.7f, 0.65f)), new NumericsVector3(0.82f))
    ];
    private static readonly NumericsVector3 PreviewAmbientLinear = new(0.045f, 0.05f, 0.06f);

    internal static bool UsesShaderPreview(int[] version) =>
        ShaderPreviewRendererFactory.Default.IsAvailable && ShaderPreviewReader.SupportsVersion(version);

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
        var reader = effectiveCache.GetOrAddReader(shader);
        return PrepareCore(shader, reader, material, loadExternalSources, resolveAsset, cancellationToken,
            lights, pipelineRegistry ?? RenderPipelineRegistry.Default, sceneCameraTextures: true, effectiveCache,
            sceneOptions ?? Scene3DShaderPrepareOptions.Default, forceLinearSkybox: false,
            isPassCompatible: isPassCompatible ?? IsSceneCompatiblePass);
    }

    internal static bool CanPrepareForScene3DWithCachedReader(
        ShaderPreviewReader reader,
        int[]? unityVersion,
        Scene3DShaderPrepareOptions? sceneOptions)
    {
        if (reader == null
            || sceneOptions?.TerrainMesh != null
            || unityVersion is [2019, 3, ..]
            || reader is LegacyShaderPreview)
        {
            return false;
        }

        if (SerializedCameraShaderPreview.Find(reader.Name) != null
            || SplashShadowPreview.IsShadowEffect(reader.Name)
            || LegacyLightEffectsPreview.IsLightEffect(reader.Name))
        {
            return false;
        }

        for (int s = 0; s < reader.SubShaders.Count; s++)
        {
            var passes = reader.SubShaders[s].Passes;
            for (int p = 0; p < passes.Count; p++)
            {
                if (passes[p].Type == PassType.Use)
                {
                    return false;
                }
            }
        }

        return true;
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

    internal static UrpDynamicTextureKind ClassifyUrpDynamicTexture(string name, ShaderPreviewTextureDimension dimension)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube)
        {
            return name switch
            {
                "unity_SpecCube0" => UrpDynamicTextureKind.SpecCube0,
                "unity_SpecCube1" => UrpDynamicTextureKind.SpecCube1,
                "_GlossyEnvironmentCubeMap" => UrpDynamicTextureKind.GlossyEnvironmentCube,
                _ => UrpDynamicTextureKind.None
            };
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D)
        {
            return name switch
            {
                "_DBufferTexture0" => UrpDynamicTextureKind.UrpDBuffer0,
                "_DBufferTexture1" => UrpDynamicTextureKind.UrpDBuffer1,
                "_DBufferTexture2" => UrpDynamicTextureKind.UrpDBuffer2,
                "_CameraNormalsTexture" => UrpDynamicTextureKind.CameraNormalsTexture,
                "_RenderingLayersTexture" or "_CameraRenderingLayersTexture" => UrpDynamicTextureKind.RenderingLayersTexture,
                "_ScreenSpaceOcclusionTexture" => UrpDynamicTextureKind.ScreenSpaceOcclusion,
                "urp_ReflProbes_Atlas" => UrpDynamicTextureKind.ReflectionProbeAtlas,
                _ => UrpDynamicTextureKind.None
            };
        }

        return UrpDynamicTextureKind.None;
    }

    internal static bool IsRuntimeRenderTextureReference(
        PPtr<Texture> reference,
        SerializedFile? source,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        CancellationToken token)
    {
        if (reference.IsNull || source == null)
            return false;

        if (!reference.TryGetAssetsFile(out var target) && source.assetsManager?.LazyLoading == true)
        {
            loadExternalSources(source, token);
            reference.ResetCache();
            reference.TryGetAssetsFile(out target);
        }

        if (target == null)
            return false;

        if (target.ObjectInfoDic != null
            && target.ObjectInfoDic.TryGetValue(reference.m_PathID, out var info)
            && info != null
            && (ClassIDType)info.classID is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture)
        {
            return true;
        }

        if (target.TryGetObject(reference.m_PathID, out var obj)
            && obj != null
            && obj.type is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture)
        {
            return true;
        }

        var handle = source.assetsManager?.ProjectIndex.GetHandle(target, reference.m_PathID);
        return handle?.Type is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture;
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

    private static ShaderPreviewScene PrepareCore(Shader? shader, ShaderPreviewReader reader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights,
        RenderPipelineRegistry? pipelineRegistry, bool sceneCameraTextures, ShaderPreviewSceneCache cache,
        Scene3DShaderPrepareOptions? sceneOptions, bool forceLinearSkybox,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null,
        RenderPipelineKind? fallbackPipelineHint = null,
        bool hdrpDecalProjector = false,
        bool urpDecalProjector = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool unity2019_3 = shader?.version is [2019, 3, ..];
        bool windowParallax = unity2019_3 && reader.Name == EffectPreviewAssets.WindowShader;
        lights ??= PreviewLights;
        if (lights.Count == 0 || lights.Count > 8)
        {
            throw new ArgumentException("The preview scene requires between one and eight directional lights.", nameof(lights));
        }
        bool serialized = reader is not LegacyShaderPreview;
        var sceneEffect = unity2019_3 ? ScenePostProcessingPreview.Find(reader.Name) : null;
        var volumetricEffect = unity2019_3 ? VolumetricCameraPreview.Find(reader.Name) : null;
        var cameraPreview = sceneEffect ?? volumetricEffect ?? (shader != null && serialized ? SerializedCameraShaderPreview.Find(reader.Name) : null);
        var terrainPass = sceneOptions == null && shader?.version is [2019, 3, ..] ? TerrainShaderPreview.Find(reader.Name) : null;
        if (terrainPass is TerrainPreviewPass.Basemap or TerrainPreviewPass.Normalmap or TerrainPreviewPass.HeightCopy or TerrainPreviewPass.LayerChannel)
        {
            cameraPreview = new SerializedCameraShaderPreview(reader.Name, [0], false);
        }
        uint depthBlitSamples = cameraPreview?.DepthBlitSamples ?? 0;
        bool textShader = serialized && TextMeshProShaderPreview.IsTextShader(reader.Name);
        bool guiShader = serialized && SerializedGuiShaderPreview.IsGuiDraw(reader.Name);
        bool uiElements = shader?.version is [2019, 3, ..] && reader.Name == SerializedGuiShaderPreview.UiElements;
        var values = new Dictionary<string, NumericsVector4>(reader.Values, StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        if (material != null)
        {
            foreach (var (name, value) in material.m_SavedProperties.m_Floats)
            {
                values[name] = new NumericsVector4(value, 0, 0, 0);
            }
            foreach (var (name, value) in material.m_SavedProperties.m_Ints)
            {
                values[name] = new NumericsVector4(value, 0, 0, 0);
            }
            foreach (var (name, value) in material.m_SavedProperties.m_Colors)
            {
                values[name] = new NumericsVector4(value.R, value.G, value.B, value.A);
            }
            foreach (var (name, slot) in material.m_SavedProperties.m_TexEnvs)
            {
                textureSlots[name] = slot;
            }
        }
        if (sceneOptions is { ShaderVectors: { } shaderVectors, ScenePipeline: not RenderPipelineKind.Hdrp })
        {
            foreach (var (name, value) in shaderVectors)
                values.TryAdd(name, value);
        }
        if (serialized)
        {
            UnityChanToonPreview.SetGlobals(reader, values);
        }
        foreach (string name in reader.TextureDefaults.Keys.Concat(textureSlots.Keys).Distinct(StringComparer.Ordinal))
        {
            string uniform = serialized ? name + "_ST" : Unity53ShaderPasses.TextureTransform(reader.Name, name);
            values[uniform] = textureSlots.TryGetValue(name, out var slot)
                ? BuildTextureScaleOffset(slot)
                : new NumericsVector4(1, 1, 0, 0);
        }

        string? shadowFilter = serialized ? SerializedCameraShaderPreview.ShadowFilter(reader.Name) : Unity53ShaderPasses.ShadowFilter(reader.Name);
        var lightingPass = shadowFilter != null ? BuiltInLightingPass.CollectShadows :
            reader.Name == "Hidden/Internal-DeferredShading" ? BuiltInLightingPass.DeferredLighting : BuiltInLightingPass.None;
        var registry = pipelineRegistry ?? RenderPipelineRegistry.Default;
        IRenderPipelineProvider pipelineProvider;
        ShaderPreviewSubShader subShader;
        RenderPipelineKind? effectiveFallbackHint = serialized
            && lightingPass == BuiltInLightingPass.None
            && cameraPreview == null
            && !guiShader
            && !uiElements
                ? fallbackPipelineHint
                : null;
        if (hdrpDecalProjector || sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp)
        {
            pipelineProvider = HdrpRenderPipelineProvider.Instance;
            subShader = HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader)
                ?? throw new NotSupportedException($"'{reader.Name}' has no executable High Definition Render Pipeline SubShader.");
        }
        else if (sceneOptions?.UseUniversalPipeline == true)
        {
            pipelineProvider = UrpRenderPipelineProvider.Instance;
            subShader = UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader)
                ?? throw new NotSupportedException($"'{reader.Name}' has no executable Universal Render Pipeline SubShader.");
        }
        else if (ReferenceEquals(registry, RenderPipelineRegistry.Default))
        {
            var readerPipeline = RenderPipelineDetector.Detect(reader, effectiveFallbackHint);
            if (readerPipeline == RenderPipelineKind.Urp)
            {
                // Respect Unity SubShader priority order: when the first executable SubShader is URP
                // (explicit tag/name/LightMode, URP CBuffer signature, or URP project fallback hint),
                // do not let BuiltInRenderPipelineProvider skip past it or reject tagless URP globals.
                var urpSub = UrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter)
                    ?? UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (urpSub != null)
                {
                    pipelineProvider = UrpRenderPipelineProvider.Instance;
                    subShader = urpSub;
                }
                else if (effectiveFallbackHint == RenderPipelineKind.Urp && RenderPipelineDetector.Detect(reader) != RenderPipelineKind.Urp)
                {
                    pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
                }
                else
                {
                    throw new NotSupportedException($"'{reader.Name}' has no executable Universal Render Pipeline SubShader.");
                }
            }
            else if (readerPipeline == RenderPipelineKind.Hdrp)
            {
                var hdrpSub = HdrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter)
                    ?? HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (hdrpSub != null)
                {
                    pipelineProvider = HdrpRenderPipelineProvider.Instance;
                    subShader = hdrpSub;
                }
                else
                {
                    pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
                }
            }
            else
            {
                pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
            }
        }
        else
        {
            pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
        }
        var detectedPipelineKind = sceneOptions?.ScenePipeline
            ?? (pipelineProvider.Kind != RenderPipelineKind.BuiltIn
                ? pipelineProvider.Kind
                : RenderPipelineDetector.Detect(subShader, reader.Name));
        bool isBuiltInPipeline = pipelineProvider.Kind == RenderPipelineKind.BuiltIn;
        bool linearColorSpace = forceLinearSkybox || detectedPipelineKind != RenderPipelineKind.BuiltIn;
        if (linearColorSpace)
        {
            ConvertMaterialColorsToLinear(shader, values);
        }
        var effectivePassPredicate = isPassCompatible ?? (sceneOptions != null && !forceLinearSkybox ? IsSceneCompatiblePass : null);
        var geometry = forceLinearSkybox ? ShaderPreviewGeometry.Skybox :
            lightingPass != BuiltInLightingPass.None ? ShaderPreviewGeometry.ScreenQuad :
            subShader.Tags.GetValueOrDefault("PreviewType", "sphere").ToLowerInvariant() switch
        {
            "sphere" or "plane" when reader.Name.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase) ||
                reader.Name.Contains("/Particles/", StringComparison.OrdinalIgnoreCase) => ShaderPreviewGeometry.Particles,
            "sphere" when reader.Name.Equals("Hidden/FogVolume", StringComparison.Ordinal) => ShaderPreviewGeometry.Volume,
            "sphere" when windowParallax || subShader.Tags.ContainsKey("WaterMode") ||
                reader.Name.StartsWith("UI/", StringComparison.Ordinal) => ShaderPreviewGeometry.Plane,
            "sphere" => ShaderPreviewGeometry.Sphere,
            "plane" or "quad" => ShaderPreviewGeometry.Plane,
            "skybox" => ShaderPreviewGeometry.Skybox,
            "terrain" => ShaderPreviewGeometry.Terrain,
            "particles" or "particle" => ShaderPreviewGeometry.Particles,
            _ when sceneOptions != null => ShaderPreviewGeometry.Sphere,
            var type => throw new NotSupportedException($"Unsupported ShaderLab PreviewType '{type}'.")
        };
        pipelineProvider.ConfigureInitialValues(reader, subShader, material, values);
        if (!forceLinearSkybox)
        {
            if (textShader)
            {
                geometry = ShaderPreviewGeometry.Text;
                TextMeshProShaderPreview.SetDrawProperties(values);
            }
            if (guiShader)
            {
                geometry = ShaderPreviewGeometry.Plane;
                SerializedGuiShaderPreview.SetProperties(reader.Name, values);
            }
            if (uiElements)
            {
                geometry = ShaderPreviewGeometry.UiElements;
            }
            if (textShader || reader.Name.StartsWith("UI/", StringComparison.OrdinalIgnoreCase))
            {
                values.TryAdd("unity_GUIZTestMode", new NumericsVector4(8, 0, 0, 0));
            }
        }
        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        string? sampleFontName = null;
        TerrainPreviewMesh? terrainMesh = null;
        IReadOnlyDictionary<string, NumericsVector4[]>? terrainArrays = null;
        if (shader != null && terrainPass is { } terrain)
        {
            terrainMesh = TerrainShaderPreview.Prepare(shader, terrain, values, textures, resolveAsset,
                Resolve<AssetStudio.Object>, Resolve<Texture>, cancellationToken, out terrainArrays);
            if (terrainMesh != null)
            {
                geometry = ShaderPreviewGeometry.Terrain;
            }
        }
        var passes = ExpandPasses(shader, reader, subShader, pipelineProvider, (owner, reference) => Resolve(owner.assetsFile, reference), cache, cancellationToken)
            .Select(item => (item.Reader, item.Sub, Pass: item.Reader is LegacyShaderPreview legacy
                ? WithReaderLock(legacy, () => Unity53ShaderPasses.ReadLightMode(legacy, item.Pass))
                : item.Pass))
            .ToArray();
        var allPassDefinitions = passes.Select(item => item.Pass).ToArray();
        int renderQueue = ResolveRenderQueue(material, subShader);
        var hdrpColorPass = pipelineProvider.Kind == RenderPipelineKind.Hdrp
            ? (hdrpDecalProjector
                ? HdrpRenderPipelineProvider.SelectDecalProjectorPass(reader.Name, allPassDefinitions, sceneOptions?.HdrpSettings)
                : HdrpRenderPipelineProvider.SelectColorPass(reader.Name, allPassDefinitions, values, renderQueue, sceneOptions?.HdrpSettings))
            : null;
        var urpDecalPass = urpDecalProjector && pipelineProvider.Kind == RenderPipelineKind.Urp
            ? UrpRenderPipelineProvider.SelectDecalProjectorPass(reader.Name, allPassDefinitions, sceneOptions?.UrpSettings, material)
            : null;
        bool rendering2D = sceneOptions is { UseUniversalPipeline: true, Use2DRenderer: true }
            && !urpDecalProjector
            && geometry != ShaderPreviewGeometry.Skybox;
        var renderer2DPass = rendering2D ? UrpRenderPipelineProvider.Select2DPass(allPassDefinitions
            .Where(p => !IsShaderPassDisabled(material, p.Name) && !IsShaderPassDisabled(material, p.LightMode))) : null;
        var materialKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        var enabled = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        if (material == null)
        {
            enabled.UnionWith(reader.DefaultKeywords);
        }
        pipelineProvider.ConfigureKeywords(reader, subShader, material, enabled, values, textureSlots);
        if (sceneOptions?.TerrainLayers is { } layerGroup)
        {
            foreach (var (name, texture) in layerGroup.Textures) textures[name] = texture;
            foreach (var (name, value) in layerGroup.Values) values[name] = value;
            if (pipelineProvider.Kind == RenderPipelineKind.Hdrp)
            {
                HdrpTerrainLit.ConfigureKeywords(layerGroup, enabled);
            }
            else
            {
                if (layerGroup.HasNormals) enabled.Add("_NORMALMAP");
                if (layerGroup.HasMasks) enabled.Add("_MASKMAP");
                if (layerGroup.LayerCount > 4) enabled.Remove("_TERRAIN_BLEND_HEIGHT");
                enabled.Remove("_TERRAIN_INSTANCED_PERPIXEL_NORMAL");
            }
            // The uploaded patches already contain heightmap positions and normals.
            enabled.Remove("INSTANCING_ON");
        }
        if (forceLinearSkybox)
        {
            enabled.Remove("UNITY_COLORSPACE_GAMMA");
        }
        if (cameraPreview?.SceneKeyword is { } sceneKeyword)
        {
            enabled.Add(sceneKeyword);
        }
        if (terrainMesh != null && textures.ContainsKey("_Normal0"))
        {
            enabled.Add("_NORMALMAP");
        }
        if (lightingPass == BuiltInLightingPass.CollectShadows)
        {
            enabled.Remove("SHADOWS_OFF");
            enabled.UnionWith(["SHADOWS_NATIVE", "SHADOWS_SINGLE_CASCADE"]);
        }
        else if (lightingPass == BuiltInLightingPass.DeferredLighting)
        {
            enabled.Add("UNITY_HDR_ON");
        }
        var known = new HashSet<string>(passes.Where(item => item.Pass.Type == PassType.Normal && item.Pass.HasDirect3D11)
            .SelectMany(item => WithReaderLock(item.Reader, () => item.Reader.GetDeclaredKeywords(item.Pass))), StringComparer.Ordinal);
        // Unity's keyword list belongs to the material. A program observes only the keywords its shader declares.
        string[] unusedKeywords = materialKeywords.Except(known, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        string[] missingKeywords = unusedKeywords.Where(reader.PropertyKeywords.Contains).ToArray();
        if (missingKeywords.Length != 0 && !pipelineProvider.AllowRelaxedKeywordMatching)
        {
            throw new NotSupportedException($"There is no compiled D3D11 variant for declared material keywords [{string.Join(", ", missingKeywords)}].");
        }

        var operations = new List<ShaderPreviewOperation>();
        List<string>? srpPassErrors = null;
        bool primaryUniversalForwardFailed = false;
        for (int passIndex = 0; passIndex < passes.Length; passIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cameraPreview != null && !cameraPreview.PassIndices.Contains(passIndex))
            {
                continue;
            }
            var (owner, ownerSub, definition) = passes[passIndex];
            if (definition.Type == PassType.Grab)
            {
                operations.Add(new ShaderPreviewGrab(definition.Name, definition.CaptureOnce));
                continue;
            }
            bool isColorPass = hdrpColorPass != null ? ReferenceEquals(definition, hdrpColorPass)
                : urpDecalPass != null ? ReferenceEquals(definition, urpDecalPass)
                : rendering2D ? ReferenceEquals(definition, renderer2DPass) : WithReaderLock(owner, () =>
                pipelineProvider.IsColorPass(owner, definition, allPassDefinitions, lightingPass, lights.Count));
            if (!isColorPass
                || IsShaderPassDisabled(material, definition.Name)
                || IsShaderPassDisabled(material, definition.LightMode))
            {
                continue;
            }
            bool additive = isBuiltInPipeline && IsMode(definition, "ForwardAdd");
            try
            {
                IReadOnlySet<string> basePassKeywords = serialized && isBuiltInPipeline
                    ? UnityChanToonPreview.PassKeywords(owner, definition, values, enabled)
                    : enabled;
                LegacyShaderPreviewPass pass;
                if (hdrpColorPass != null)
                {
                    pass = WithReaderLock(owner, () => hdrpDecalProjector
                        ? HdrpRenderPipelineProvider.PrepareDecalProjectorPass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings)
                        : HdrpRenderPipelineProvider.PreparePass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings, sceneOptions, renderQueue));
                }
                else if (urpDecalPass != null)
                {
                    var (decalKw, decalAllowed) = WithReaderLock(owner, () =>
                        UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(owner, definition, basePassKeywords, sceneOptions?.UrpSettings));
                    pass = WithReaderLock(owner, () =>
                        PrepareUniversalPassBestMatch(owner, ownerSub, definition, decalKw, values, decalAllowed, effectivePassPredicate));
                }
                else
                {
                    pass = PrepareColorPassWithFallback(
                        owner, ownerSub, definition, pipelineProvider, basePassKeywords, values,
                        forceLinearSkybox ? null : sceneOptions,
                        forceLinearSkybox ? null : effectivePassPredicate);
                }
                if (additive)
                {
                    for (int i = 1; i < lights.Count; i++)
                    {
                        operations.Add(new ShaderPreviewDraw(pass, lights[i]));
                    }
                }
                else
                {
                    LegacyShaderPreviewPass? instancedPass = null;
                    bool eligibleForInstancing = sceneOptions != null
                        && !forceLinearSkybox
                        && !hdrpDecalProjector
                        && !urpDecalProjector
                        && renderQueue <= 2500
                        && geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                        && sceneOptions.TerrainLayers == null
                        && !IsPassTransparentForInstancing(pass, values, renderQueue)
                        && (hdrpColorPass == null || hdrpColorPass.LightMode is not ("DBufferMesh" or "DBufferProjector" or "DistortionVectors"));
                    if (eligibleForInstancing)
                    {
                        instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, effectivePassPredicate);
                    }
                    var draw = new ShaderPreviewDraw(pass, lights[0], geometry == ShaderPreviewGeometry.Skybox ? GetSkyboxSide(pass) : -1)
                    {
                        InstancedPass = instancedPass
                    };
                    if (guiShader && SerializedGuiShaderPreview.IsRoundedRect(reader.Name))
                    {
                        draw = draw with { VectorArrays = SerializedGuiShaderPreview.RoundedRectArrays };
                    }
                    operations.Add(draw);
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                if (!isBuiltInPipeline)
                {
                    srpPassErrors ??= [];
                    srpPassErrors.Add($"{owner.Name} · {definition.DisplayName}. {error.Message}");
                    if (IsPrimaryUniversalForwardMode(definition.LightMode))
                    {
                        primaryUniversalForwardFailed = true;
                    }
                    continue;
                }
                throw new NotSupportedException($"{owner.Name} · {definition.DisplayName}. {error.Message}", error);
            }
        }
        var preparedDraws = operations.OfType<ShaderPreviewDraw>().ToArray();
        if (sceneOptions is { ScenePipeline: RenderPipelineKind.Hdrp, ShaderVectors.Count: > 0 })
        {
            foreach (var draw in preparedDraws)
            {
                foreach (var stage in draw.Pass.Stages)
                foreach (var buffer in stage.Buffers)
                foreach (var parameter in buffer.Parameters)
                    if (sceneOptions.ShaderVectors.TryGetValue(parameter.Name, out var value)) values.TryAdd(parameter.Name, value);
                if (draw.InstancedPass != null && !ReferenceEquals(draw.InstancedPass, draw.Pass))
                {
                    foreach (var stage in draw.InstancedPass.Stages)
                    foreach (var buffer in stage.Buffers)
                    foreach (var parameter in buffer.Parameters)
                        if (sceneOptions.ShaderVectors.TryGetValue(parameter.Name, out var value)) values.TryAdd(parameter.Name, value);
                }
            }
        }
        if (preparedDraws.Length == 0
            || (primaryUniversalForwardFailed && srpPassErrors is { Count: > 0 } && preparedDraws.All(IsSecondarySrpDefaultUnlit)))
        {
            string message = srpPassErrors is { Count: > 0 }
                ? $"'{reader.Name}' has no usable {pipelineProvider.DisplayName} pass. {string.Join(" ", srpPassErrors)}"
                : $"'{reader.Name}' has no D3D11 pass for the {pipelineProvider.DisplayName} preview scene.";
            throw new NotSupportedException(message);
        }

        if (textShader && material == null)
        {
            textures.Add(ImageEffectPreview.MainTexture, TextMeshProShaderPreview.CreateGlyphAtlas(values));
        }
        if (uiElements)
        {
            SerializedGuiShaderPreview.PrepareUiElements(values, textures, RenderSize);
        }
        ImageEffectPass? imageEffect = null;
        if (cameraPreview != null && shader != null)
        {
            operations = [.. cameraPreview.Prepare(operations, values, textures, RenderSize)];
            if (sceneEffect != null)
            {
                operations = [.. ScenePostProcessingPreview.Prepare(shader, reader.Name, operations, values, textures,
                    resolveAsset, Resolve<Texture>, RenderSize, cancellationToken)];
            }
            if (volumetricEffect != null)
            {
                operations = [.. VolumetricCameraPreview.Prepare(shader, reader.Name, operations, textures,
                    RenderSize, cancellationToken)];
            }
            if (terrainArrays != null)
            {
                operations = [operations.OfType<ShaderPreviewDraw>().Single() with { VectorArrays = terrainArrays }];
            }
            PostProcessingV2Preview.LoadResources(reader.Name, shader, values, textures, RenderSize,
                resolveAsset, Resolve<MonoScript>, Resolve<Texture>, cancellationToken);
            if (PostProcessingV2MonitorPreview.Handles(reader.Name))
            {
                operations = [.. PostProcessingV2MonitorPreview.Prepare(shader, reader.Name, operations.OfType<ShaderPreviewDraw>().Single(),
                    ResolvePostProcessingResources(), RenderSize, Resolve<AssetStudio.Object>, Resolve<Shader>,
                    copy => Prepare(copy, null, loadExternalSources, resolveAsset, cancellationToken, lights))];
            }
            else if (reader.Name == PostProcessingV2ReflectionPreview.Name)
            {
                operations = [.. PostProcessingV2ReflectionPreview.Prepare(shader, operations.OfType<ShaderPreviewDraw>().ToArray(),
                    ResolvePostProcessingResources(), values, textures, RenderSize, Resolve<AssetStudio.Object>, Resolve<Texture>)];
            }
            else if (reader.Name == PostProcessingV2MultiScalePreview.Name)
            {
                operations = [.. PostProcessingV2MultiScalePreview.Prepare(shader, operations.OfType<ShaderPreviewDraw>().ToArray(),
                    ResolvePostProcessingResources(), RenderSize, Resolve<AssetStudio.Object>)];
            }
            geometry = ShaderPreviewGeometry.ScreenQuad;
            imageEffect = cameraPreview.Effect;
        }
        else if (shader != null && SplashShadowPreview.IsShadowEffect(reader.Name))
        {
            operations = [.. SplashShadowPreview.Prepare(shader, reader.Name, operations.Cast<ShaderPreviewDraw>().ToArray(), lights[0], RenderSize, cancellationToken)];
        }
        else if (shader != null && LegacyLightEffectsPreview.IsLightEffect(reader.Name))
        {
            var effect = LegacyLightEffectsPreview.Prepare(shader, reader.Name, operations.Cast<ShaderPreviewDraw>().Single(),
                resolveAsset, Resolve<AssetStudio.Object>, Resolve<Texture>, cancellationToken);
            textures.Add(effect.TextureName, effect.Texture);
            operations = [.. effect.Draws];
            geometry = ShaderPreviewGeometry.ScreenQuad;
        }
        else if (operations is [ShaderPreviewDraw update] && CustomRenderTexturePreview.UsesUpdateZones(update))
        {
            operations = [CustomRenderTexturePreview.Prepare(update, RenderSize)];
            geometry = ShaderPreviewGeometry.ScreenQuad;
        }
        else if (shader != null && material == null && reader.Name == TreeBillboardPreview.ShaderName)
        {
            TreeBillboardPreview.Prepare(shader, values, textures, Resolve<Shader>, Resolve<Texture>, cancellationToken);
        }
        else if (pipelineProvider.Kind != RenderPipelineKind.Hdrp && geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane &&
            operations.All(operation => operation is ShaderPreviewDraw draw && draw.Pass.LightMode.Equals("Always", StringComparison.OrdinalIgnoreCase)))
        {
            // An image effect chooses a pass for its blit. Its passes are not successive draws on the material sphere.
            var draws = operations.Cast<ShaderPreviewDraw>();
            var cameraPasses = draws.Where(draw => draw.Pass.Fragment.Textures.Any(texture =>
                BuiltInLightingPreview.IsSurfaceTexture(texture.Name))).ToArray();
            if (cameraPasses.Length > 0)
            {
                // The legacy light prepass has separate encoded and linear accumulation passes.
                // The preview displays the linear light buffer.
                var draw = cameraPasses.Length == 1 ? cameraPasses[0] : cameraPasses.FirstOrDefault(candidate =>
                    candidate.Pass.Keywords.Contains("DIRECTIONAL") && candidate.Pass.State is
                        { Blend: true, Source: ShaderPreviewBlend.One, Destination: ShaderPreviewBlend.One });
                if (draw == null)
                {
                    throw new NotSupportedException($"'{reader.Name}' requires a camera driver to choose its fullscreen pass.");
                }
                geometry = ShaderPreviewGeometry.ScreenQuad;
                operations = [draw];
            }
            else
            {
                var (effectDraws, effectPass) = ImageEffectPreview.SelectDraws(draws, RenderSize);
                if (effectDraws != null && effectPass is { } selected)
                {
                    imageEffect = selected;
                    geometry = selected == ImageEffectPass.ObjectMotion ? ShaderPreviewGeometry.Sphere : ShaderPreviewGeometry.ScreenQuad;
                    operations = [.. effectDraws];
                    ImageEffectPreview.SetParameters(selected, values, RenderSize);
                }
            }
        }

        if (shader != null && unity2019_3 && RainRipplePreview.Handles(reader.Name))
        {
            RainRipplePreview.AddRipplePass(shader, material, operations, textures,
                loadExternalSources, resolveAsset, cancellationToken);
        }

        operations = [.. pipelineProvider.PostProcessOperations(reader, subShader, operations, lights, values, textures, RenderSize)];

        var cameraTextures = new HashSet<string>(StringComparer.Ordinal);
        if (geometry == ShaderPreviewGeometry.ScreenQuad && !ImageEffectPreview.HasAnimatedInput(imageEffect))
        {
            foreach (string name in operations.OfType<ShaderPreviewProgramOperation>()
                .SelectMany(operation => operation.Stages.SelectMany(stage => stage.Textures)
                    .Select(binding => operation.TextureSource(binding.Name))))
            {
                if (BuiltInLightingPreview.IsSurfaceTexture(name) || name == BuiltInLightingPreview.CameraDepth ||
                    (imageEffect == ImageEffectPass.TargetHighlight && name == ScenePostProcessingPreview.HighlightMask) ||
                    (imageEffect == ImageEffectPass.Bokeh && name == ImageEffectPreview.BokehBlurredColor) ||
                    (imageEffect == ImageEffectPass.MotionBlur && name == MotionPreview.MotionTexture) ||
                    (MotionPreview.UsesUnityMotionTexture(imageEffect) && name == MotionPreview.UnityMotionTexture) ||
                    (imageEffect == ImageEffectPass.ScreenSpaceReflection && name == ScreenSpaceReflectionPreview.CameraReflections) ||
                    (imageEffect == ImageEffectPass.SkinDeformation && MotionPreview.IsSkinTexture(name)) ||
                    (lightingPass == BuiltInLightingPass.CollectShadows && name == BuiltInLightingPreview.ShadowMap))
                {
                    cameraTextures.Add(name);
                }
            }
            bool needsCameraColor = cameraPreview?.UsesCameraColor ?? (imageEffect.HasValue && imageEffect != ImageEffectPass.SkinDeformation);
            if (needsCameraColor && (imageEffect is ImageEffectPass.Bokeh or ImageEffectPass.ExposureHistogram or ImageEffectPass.TemporalAntialiasing ||
                !textureSlots.TryGetValue(ImageEffectPreview.MainTexture, out var source) || source.m_Texture.IsNull))
            {
                cameraTextures.Add(ImageEffectPreview.MainTexture);
            }
        }
        if (sceneCameraTextures && !isBuiltInPipeline && pipelineProvider.Kind != RenderPipelineKind.Hdrp)
        {
            foreach (var draw in operations.OfType<ShaderPreviewDraw>())
            {
                foreach (var binding in draw.Pass.Stages.SelectMany(stage => stage.Textures))
                {
                    if (binding.Dimension != ShaderPreviewTextureDimension.Texture2D || draw.Inputs?.ContainsKey(binding.Name) == true)
                    {
                        continue;
                    }

                    string name = draw.TextureSource(binding.Name);
                    if (!textures.ContainsKey(name) && (IsCameraDepthInput(name) || IsCameraColorInput(name, textureSlots, reader)))
                    {
                        cameraTextures.Add(name);
                    }
                }
            }
        }
        NoisePreviewSettings? noiseSettings = null;
        if (shader != null && imageEffect == ImageEffectPass.Noise)
        {
            var noise = NoisePreview.Read(shader, Resolve<Texture>, cancellationToken);
            noiseSettings = noise.Settings;
            textures.Add(NoisePreview.GrainTexture, ReadTexture(noise.Grain, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false, cache: cache));
            textures.Add(NoisePreview.ScratchTexture, ReadTexture(noise.Scratch, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false, cache: cache));
        }
        var captures = new HashSet<string>(StringComparer.Ordinal);
        var renderedTargets = new HashSet<ShaderPreviewRenderTarget>();
        var writtenBuffers = new HashSet<ShaderPreviewComputeBuffer>();
        var copiedMips = new Dictionary<ShaderPreviewRenderTarget, HashSet<int>>();
        for (int opIndex = 0; opIndex < operations.Count; opIndex++)
        {
            var operation = operations[opIndex];
            if (operation is ShaderPreviewGrab grab)
            {
                captures.Add(grab.TextureName);
                continue;
            }

            if (operation is ShaderPreviewCopyMip copy)
            {
                if (!renderedTargets.Contains(copy.Source) || copy.Source == copy.Destination ||
                    copy.Source.ArraySize != 1 || copy.Destination.ArraySize != 1 || copy.Source.Format != copy.Destination.Format ||
                    copy.Destination.Size is <= 0 or > RenderSize || copy.Destination.Height != copy.Destination.Size ||
                    copy.Source.Height != copy.Source.Size ||
                    copy.Destination.MipLevels < 2 ||
                    copy.Destination.MipLevels > 1 + System.Numerics.BitOperations.Log2((uint)copy.Destination.Size) ||
                    (uint)copy.Mip >= (uint)copy.Destination.MipLevels || copy.Source.Size != copy.Destination.Size >> copy.Mip)
                {
                    throw new InvalidDataException($"Invalid mip copy to '{copy.Destination.Name}'.");
                }
                if (!copiedMips.TryGetValue(copy.Destination, out var mips))
                {
                    mips = [];
                    copiedMips.Add(copy.Destination, mips);
                }
                mips.Add(copy.Mip);
                if (mips.Count == copy.Destination.MipLevels)
                {
                    renderedTargets.Add(copy.Destination);
                }
                continue;
            }
            if (operation is ShaderPreviewPresentSlice present)
            {
                var source = present.Source;
                if (!renderedTargets.Contains(source) ||
                    source is not { ArraySize: > 1, MipLevels: 1, Size: RenderSize, Height: RenderSize, Format: PreviewTextureFormat.Rgba8Unorm } ||
                    (uint)present.Slice >= (uint)source.ArraySize)
                {
                    throw new InvalidDataException($"Render target slice '{source.Name}[{present.Slice}]' cannot be displayed.");
                }
                continue;
            }
            if (operation is ShaderPreviewDispatch dispatch)
            {
                try
                {
                    PrepareInputs(dispatch, output: null);
                    foreach (var binding in dispatch.Kernel.Outputs)
                    {
                        if (binding.Dimension is ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Texture2DArray)
                        {
                            var target = dispatch.TextureOutputs?.GetValueOrDefault(binding.Name);
                            if (target is not { UnorderedAccess: true, MipLevels: 1 } || target.Size is <= 0 or > RenderSize ||
                                target.Height != target.Size ||
                                target.Dimension != binding.Dimension || target.ArraySize is <= 0 or > 2048 ||
                                dispatch.Inputs?.Values.Contains(target) == true)
                            {
                                throw new InvalidDataException($"Invalid writable texture for '{binding.Name}'.");
                            }
                            renderedTargets.Add(target);
                            continue;
                        }
                        if (binding.Dimension.HasValue)
                        {
                            throw new NotSupportedException($"Compute output '{binding.Name}' requires an unsupported texture dimension.");
                        }
                        var buffer = dispatch.ComputeBuffers?.GetValueOrDefault(binding.Name)
                            ?? throw new InvalidDataException($"No writable buffer is bound for '{binding.Name}'.");
                        if (dispatch.Kernel.Stage.StructuredBuffers.Any(input => dispatch.ComputeBuffers!.GetValueOrDefault(input.Name) == buffer))
                        {
                            throw new InvalidDataException($"Compute buffer '{buffer.Name}' is bound for both read and write.");
                        }
                        writtenBuffers.Add(buffer);
                    }
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException)
                {
                    throw new NotSupportedException($"{dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}. {error.Message}", error);
                }
                continue;
            }
            var draw = (ShaderPreviewDraw)operation;
            var pass = draw.Pass;
            try
            {
                PrepareInputs(draw, draw.Output);
                foreach (string name in pass.Stages.SelectMany(stage => stage.Buffers).SelectMany(buffer => buffer.Parameters)
                    .Select(parameter => parameter.Name).Where(name => name.EndsWith("_TexelSize", StringComparison.Ordinal)))
                {
                    string slot = name[..^"_TexelSize".Length];
                    string textureName = draw.TextureSource(slot);
                    if (draw.Inputs?.ContainsKey(slot) != true && !textures.ContainsKey(textureName) && !captures.Contains(textureName) &&
                        (reader.TextureDefaults.ContainsKey(textureName) || textureSlots.ContainsKey(textureName)))
                    {
                        PrepareTexture(textureName, ShaderPreviewTextureDimension.Texture2D);
                    }
                }
                if (draw.InstancedPass != null && !ReferenceEquals(draw.InstancedPass, pass))
                {
                    try
                    {
                        var instDraw = draw with { Pass = draw.InstancedPass };
                        PrepareInputs(instDraw, draw.Output);
                        foreach (string name in draw.InstancedPass.Stages.SelectMany(stage => stage.Buffers).SelectMany(buffer => buffer.Parameters)
                            .Select(parameter => parameter.Name).Where(name => name.EndsWith("_TexelSize", StringComparison.Ordinal)))
                        {
                            string slot = name[..^"_TexelSize".Length];
                            string textureName = draw.TextureSource(slot);
                            if (draw.Inputs?.ContainsKey(slot) != true && !textures.ContainsKey(textureName) && !captures.Contains(textureName) &&
                                (reader.TextureDefaults.ContainsKey(textureName) || textureSlots.ContainsKey(textureName)))
                            {
                                PrepareTexture(textureName, ShaderPreviewTextureDimension.Texture2D);
                            }
                        }
                    }
                    catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                    {
                        operations[opIndex] = draw with { InstancedPass = null };
                    }
                }
                if (draw.Output is { } output)
                {
                    ValidateOutputTarget(output);
                    renderedTargets.Add(output);
                }
                if (draw.AdditionalOutputs is { Count: > 0 } extraOutputs)
                {
                    foreach (var extra in extraOutputs)
                    {
                        ValidateOutputTarget(extra);
                        renderedTargets.Add(extra);
                    }
                }

                void ValidateOutputTarget(ShaderPreviewRenderTarget target)
                {
                    int maxSize = target.ArraySize == 1 ? MaxDrawTargetSize : RenderSize;
                    bool depthIndependent = draw.UseSceneDepthForOutput ||
                        (pass.State.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off && pass.State.Stencil == null);
                    if ((!depthIndependent && ((draw.Geometry ?? geometry) != ShaderPreviewGeometry.ScreenQuad || pass.State.ZWrite)) ||
                        pass.State.AlphaToMask ||
                        target.Size <= 0 || target.Size > maxSize || target.Height <= 0 || target.Height > maxSize ||
                        target.MipLevels != 1 || target.ArraySize is <= 0 or > 2048 ||
                        (target.ArraySize > 1 && (!depthIndependent || target.Height != target.Size)))
                    {
                        throw new NotSupportedException($"Unsupported state for render target '{target.Name}'.");
                    }
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                throw new NotSupportedException($"{pass.ShaderName} · {pass.LightMode} {pass.PassName}. {error.Message}", error);
            }
        }

        ShaderPreviewDraw? shadowCasterDraw = null;
        ShaderPreviewDraw? forwardAddDraw = null;
        ShaderPreviewDraw? hdrpDepthDraw = null;
        ShaderPreviewDraw? hdrpDecalBufferDepthDraw = null;
        ShaderPreviewDraw? hdrpDecalEmissiveDraw = null;
        ShaderPreviewDraw? urpDepthNormalsDraw = null;
        ShaderPreviewDraw? urpDecalEmissiveDraw = null;
        bool isHdrpDistortionOnly = hdrpColorPass != null && IsMode(hdrpColorPass, "DistortionVectors");
        ShaderPreviewDraw? hdrpDistortionDraw = isHdrpDistortionOnly && preparedDraws.Length > 0 ? preparedDraws[0] : null;
        if (hdrpDecalProjector && values.TryGetValue("_AffectEmission", out var affectEmission) && affectEmission.X != 0f)
        {
            var emissiveDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasDirect3D11 &&
                IsMode(p.Pass, "DecalProjectorForwardEmissive") &&
                !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (emissiveDef.Pass != null)
            {
                var emissivePass = WithReaderLock(emissiveDef.Reader, () => HdrpRenderPipelineProvider.PrepareDecalProjectorEmissivePass(
                    emissiveDef.Reader, emissiveDef.Sub, emissiveDef.Pass, enabled, values, effectivePassPredicate, sceneOptions?.HdrpSettings));
                hdrpDecalEmissiveDraw = new(emissivePass, lights[0]);
                PrepareInputs(hdrpDecalEmissiveDraw, output: null);
            }
        }
        if (urpDecalProjector && urpDecalPass != null && !IsMode(urpDecalPass, "DecalProjectorForwardEmissive")
            && (sceneOptions?.UrpSettings is null or { DecalTechnique: not 2 })
            && (!values.TryGetValue("_AffectEmission", out var urpAffectEmission) || urpAffectEmission.X != 0f))
        {
            var emissiveDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasDirect3D11 &&
                IsMode(p.Pass, "DecalProjectorForwardEmissive") &&
                !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (emissiveDef.Pass != null)
            {
                try
                {
                    var (emissiveKw, emissiveAllowed) = WithReaderLock(emissiveDef.Reader, () =>
                        UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(emissiveDef.Reader, emissiveDef.Pass, enabled, sceneOptions?.UrpSettings));
                    var emissivePass = WithReaderLock(emissiveDef.Reader, () =>
                        PrepareUniversalPassBestMatch(emissiveDef.Reader, emissiveDef.Sub, emissiveDef.Pass, emissiveKw, values, emissiveAllowed, effectivePassPredicate));
                    var candidateEmissive = new ShaderPreviewDraw(emissivePass, lights[0]);
                    PrepareInputs(candidateEmissive, output: null);
                    urpDecalEmissiveDraw = candidateEmissive;
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    urpDecalEmissiveDraw = null;
                }
            }
        }
        if (!hdrpDecalProjector && !urpDecalProjector && !forceLinearSkybox
            && pipelineProvider.Kind == RenderPipelineKind.Urp
            && sceneOptions?.UrpSettings is { RequiresDepthNormalsPrepass: true } urpPrepassSettings
            && renderQueue <= 2500)
        {
            var depthNormalsDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasDirect3D11
                && (IsMode(p.Pass, "DepthNormals") || IsMode(p.Pass, "DepthNormalsOnly"))
                && !IsShaderPassDisabled(material, p.Pass.Name)
                && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (depthNormalsDef.Pass != null)
            {
                try
                {
                    var dnKeywords = new HashSet<string>(enabled, StringComparer.Ordinal);
                    var dnAllowed = new HashSet<string>(StringComparer.Ordinal);
                    var dnDeclared = WithReaderLock(depthNormalsDef.Reader, () => depthNormalsDef.Reader.GetDeclaredKeywords(depthNormalsDef.Pass));
                    if (urpPrepassSettings.DecalLayers && dnDeclared.Contains("_WRITE_RENDERING_LAYERS"))
                    {
                        dnKeywords.Add("_WRITE_RENDERING_LAYERS");
                        dnAllowed.Add("_WRITE_RENDERING_LAYERS");
                    }
                    var dnPass = WithReaderLock(depthNormalsDef.Reader, () =>
                        PrepareUniversalPassBestMatch(depthNormalsDef.Reader, depthNormalsDef.Sub, depthNormalsDef.Pass, dnKeywords, values, dnAllowed, effectivePassPredicate));
                    var instancedDnPass = TryPrepareInstancedPassVariant(
                        depthNormalsDef.Reader, depthNormalsDef.Sub, depthNormalsDef.Pass, dnPass, values, effectivePassPredicate);
                    var candidateDn = new ShaderPreviewDraw(dnPass, lights[0]) { InstancedPass = instancedDnPass };
                    PrepareInputs(candidateDn, output: null);
                    urpDepthNormalsDraw = EnsureInstancedDrawInputs(candidateDn);
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    urpDepthNormalsDraw = null;
                }
            }
        }
        if (!hdrpDecalProjector && !isHdrpDistortionOnly && sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp
            && hdrpColorPass is { LightMode: not ("DBufferMesh" or "DBufferProjector") } && renderQueue <= 2500)
        {
            var color = preparedDraws[0].Pass;
            bool needsDepth = color.State.ZTest == ShaderPreviewDepth.Equal;
            if (needsDepth || sceneOptions.HdrpSettings is { Decals: true })
            {
                bool isForwardOnly = color.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase);
                string depthMode = isForwardOnly ? "DepthForwardOnly" : "DepthOnly";
                var depth = FindDepthPass(depthMode);
                if (depth.Pass == null && isForwardOnly)
                {
                    depth = FindDepthPass("DepthOnly");
                }
                if (depth.Pass != null)
                {
                    var pass = WithReaderLock(depth.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                        depth.Reader, depth.Sub, depth.Pass, enabled, values, effectivePassPredicate, sceneOptions.HdrpSettings, sceneOptions, renderQueue));
                    var instancedDepthPass = TryPrepareInstancedPassVariant(
                        depth.Reader, depth.Sub, depth.Pass, pass, values, effectivePassPredicate);
                    hdrpDepthDraw = new(pass, lights[0]) { InstancedPass = instancedDepthPass };
                    PrepareInputs(hdrpDepthDraw, output: null);
                    hdrpDepthDraw = EnsureInstancedDrawInputs(hdrpDepthDraw);

                    if (sceneOptions.HdrpSettings is { Decals: true })
                    {
                        if (pass.Keywords.Contains("WRITE_DECAL_BUFFER") || pass.Keywords.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER"))
                        {
                            hdrpDecalBufferDepthDraw = hdrpDepthDraw;
                        }
                        else
                        {
                            var decalDepthPass = WithReaderLock(depth.Reader, () => HdrpRenderPipelineProvider.TryPrepareDecalBufferDepthPass(
                                depth.Reader, depth.Sub, depth.Pass, enabled, values, effectivePassPredicate, sceneOptions.HdrpSettings, sceneOptions, renderQueue));
                            if (decalDepthPass != null)
                            {
                                var instancedDecalDepthPass = TryPrepareInstancedPassVariant(
                                    depth.Reader, depth.Sub, depth.Pass, decalDepthPass, values, effectivePassPredicate);
                                var candidateDecalDepth = new ShaderPreviewDraw(decalDepthPass, lights[0]) { InstancedPass = instancedDecalDepthPass };
                                try
                                {
                                    PrepareInputs(candidateDecalDepth, output: null);
                                    hdrpDecalBufferDepthDraw = EnsureInstancedDrawInputs(candidateDecalDepth);
                                }
                                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                                {
                                    hdrpDecalBufferDepthDraw = null;
                                }
                            }
                        }
                    }
                }
                else if (needsDepth)
                {
                    throw new NotSupportedException($"HDRP pass '{color.PassName}' tests for equal depth and requires '{depthMode}'.");
                }

                (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass) FindDepthPass(string mode) =>
                    passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasDirect3D11 &&
                        p.Pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase) &&
                        !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            }
        }
        if (!hdrpDecalProjector && !isHdrpDistortionOnly && pipelineProvider.Kind == RenderPipelineKind.Hdrp
            && sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp
            && (!values.TryGetValue("_DistortionEnable", out var distortionEnable) || distortionEnable.X != 0f))
        {
            var distortionDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasDirect3D11 &&
                IsMode(p.Pass, "DistortionVectors") &&
                !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (distortionDef.Pass != null)
            {
                try
                {
                    var distortionPass = WithReaderLock(distortionDef.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                        distortionDef.Reader, distortionDef.Sub, distortionDef.Pass, enabled, values, effectivePassPredicate,
                        sceneOptions.HdrpSettings, sceneOptions, renderQueue));
                    var candidateDistortion = new ShaderPreviewDraw(distortionPass, lights[0]);
                    PrepareInputs(candidateDistortion, output: null);
                    hdrpDistortionDraw = candidateDistortion;
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    hdrpDistortionDraw = null;
                }
            }
        }
        if (!hdrpDecalProjector && !urpDecalProjector && sceneOptions != null && !forceLinearSkybox
            && geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles)
        {
            if (!IsShaderPassDisabled(material, "ShadowCaster"))
            {
                shadowCasterDraw = pipelineProvider.Kind == RenderPipelineKind.Hdrp
                    ? (hdrpColorPass is { LightMode: "DBufferMesh" or "DBufferProjector" or "DistortionVectors" }
                        ? null
                        : TryPrepareHdrpShadowCasterDraw(passes, material, enabled, values, lights[0], effectivePassPredicate, cancellationToken))
                    : TryPrepareShadowCasterDraw(passes, pipelineProvider, enabled, values, lights[0], effectivePassPredicate, cancellationToken);
            }
            if (isBuiltInPipeline && sceneOptions.EnableAdditionalLights && !IsShaderPassDisabled(material, "ForwardAdd"))
            {
                forwardAddDraw = TryPrepareBuiltInForwardAddDraw(passes, pipelineProvider, enabled, values, lights[0], sceneOptions, effectivePassPredicate, cancellationToken);
            }
        }

        bool animated = ImageEffectPreview.HasAnimatedInput(imageEffect) || imageEffect is ImageEffectPass.SunShafts or ImageEffectPass.Noise
                or ImageEffectPass.SkinDeformation or ImageEffectPass.PostProcessingGrain ||
            MotionPreview.UsesHistory(imageEffect) ||
            geometry == ShaderPreviewGeometry.Particles || HasAnimatedOperations(operations) ||
            (hdrpDecalEmissiveDraw != null && HasAnimatedOperations([hdrpDecalEmissiveDraw])) ||
            (urpDecalEmissiveDraw != null && HasAnimatedOperations([urpDecalEmissiveDraw])) ||
            (hdrpDistortionDraw != null && !isHdrpDistortionOnly && HasAnimatedOperations([hdrpDistortionDraw]));

        if (shadowCasterDraw != null)
        {
            try
            {
                PrepareInputs(shadowCasterDraw, output: null);
                shadowCasterDraw = EnsureInstancedDrawInputs(shadowCasterDraw);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                shadowCasterDraw = null;
            }
        }
        if (forwardAddDraw != null)
        {
            try
            {
                PrepareInputs(forwardAddDraw, output: null);
                forwardAddDraw = EnsureInstancedDrawInputs(forwardAddDraw);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                forwardAddDraw = null;
            }
        }

        var structuredBuffers = pipelineProvider.CreateStructuredBuffers(lights, RenderSize);
        return new ShaderPreviewScene(reader.Name, geometry, animated, operations, PreviewAmbientLinear, lights, values, textures,
            unusedKeywords, lightingPass, imageEffect, cameraTextures)
        {
            NoiseSettings = noiseSettings, SerializedShader = serialized, DepthBlitSamples = depthBlitSamples,
            StereoLayout = cameraTextures.Contains(ImageEffectPreview.MainTexture) ? cameraPreview?.StereoLayout : null,
            TerrainMesh = terrainMesh, SampleFontName = sampleFontName,
            UniversalPipeline = detectedPipelineKind == RenderPipelineKind.Urp,
            HdrpSettings = sceneOptions?.HdrpSettings,
            UrpSettings = sceneOptions?.UrpSettings,
            HasHeightFogVolumes = sceneOptions?.HasHeightFogVolumes == true,
            RenderQueue = renderQueue,
            PipelineKind = detectedPipelineKind, PipelineProvider = pipelineProvider,
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            LinearColorSpace = linearColorSpace,
            HdrpDepthDraw = hdrpDepthDraw,
            HdrpDecalBufferDepthDraw = hdrpDecalBufferDepthDraw,
            HdrpDecalEmissiveDraw = hdrpDecalEmissiveDraw,
            UrpDepthNormalsDraw = urpDepthNormalsDraw,
            UrpDecalEmissiveDraw = urpDecalEmissiveDraw,
            IsHdrpDistortionOnly = isHdrpDistortionOnly,
            HdrpDistortionDraw = hdrpDistortionDraw,
            ShadowCasterDraw = shadowCasterDraw,
            ForwardAddDraw = forwardAddDraw
        };

        T Resolve<T>(SerializedFile source, PPtr<T> reference) where T : AssetStudio.Object =>
            ResolveReference(reference, source, loadExternalSources, resolveAsset, cancellationToken);

        MonoBehaviour ResolvePostProcessingResources() =>
            PostProcessingResourcesPreview.Find(shader!, resolveAsset, Resolve<MonoScript>, cancellationToken);

        ShaderPreviewDraw EnsureInstancedDrawInputs(ShaderPreviewDraw targetDraw)
        {
            if (targetDraw.InstancedPass == null || ReferenceEquals(targetDraw.InstancedPass, targetDraw.Pass))
            {
                return targetDraw;
            }
            try
            {
                PrepareInputs(targetDraw with { Pass = targetDraw.InstancedPass }, output: null);
                return targetDraw;
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                return targetDraw with { InstancedPass = null };
            }
        }

        void PrepareInputs(ShaderPreviewProgramOperation operation, ShaderPreviewRenderTarget? output)
        {
            foreach (var binding in operation.Stages.SelectMany(stage => stage.Textures))
            {
                if (depthBlitSamples != 0 && binding.Name == ImageEffectPreview.MainTexture)
                {
                    continue;
                }
                if (operation.Inputs?.TryGetValue(binding.Name, out var target) == true)
                {
                    if (binding.Dimension != target.Dimension || target == output || !renderedTargets.Contains(target))
                    {
                        throw new InvalidDataException($"Render target '{target.Name}' is incompatible or unavailable for '{binding.Name}'.");
                    }
                    continue;
                }
                PrepareTexture(operation.TextureSource(binding.Name), binding.Dimension);
            }
            foreach (var binding in operation.Stages.SelectMany(stage => stage.StructuredBuffers))
            {
                if (operation.ComputeBuffers?.TryGetValue(binding.Name, out var buffer) == true)
                {
                    if (!writtenBuffers.Contains(buffer))
                    {
                        throw new InvalidDataException($"Compute buffer '{binding.Name}' has no earlier writer in this preview.");
                    }
                }
                else if (operation is ShaderPreviewDispatch)
                {
                    throw new InvalidDataException($"No input buffer is bound for '{binding.Name}'.");
                }
            }
        }

        void PrepareTexture(string name, ShaderPreviewTextureDimension dimension)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool cube = dimension == ShaderPreviewTextureDimension.Cube;
            bool image = dimension == ShaderPreviewTextureDimension.Texture2D;
            if (sceneCameraTextures && pipelineProvider.Kind == RenderPipelineKind.Hdrp && name == CameraDepthTexture)
            {
                // TEXTURE2D_X can be a single-slice texture array even in a mono player.
                if (!image && dimension != ShaderPreviewTextureDimension.Texture2DArray)
                    throw new NotSupportedException($"HDRP camera depth cannot bind to a {dimension} texture.");
                cameraTextures.Add(name);
                return;
            }
            if (cameraTextures.Contains(name) || ImageEffectPreview.ProvidesTexture(imageEffect, name) ||
                imageEffect == ImageEffectPass.TemporalAntialiasing && name == TemporalAntialiasingPreview.HistoryTexture)
            {
                var required = name == ImageEffectPreview.MainTexture && cameraPreview?.StereoLayout == ShaderPreviewStereoLayout.TextureArray
                    ? ShaderPreviewTextureDimension.Texture2DArray : ShaderPreviewTextureDimension.Texture2D;
                if (dimension != required)
                {
                    throw new InvalidDataException($"The preview's camera texture '{name}' requires a {required} binding.");
                }
                return;
            }
            if (captures.Contains(name))
            {
                if (!image)
                {
                    throw new InvalidDataException($"GrabPass texture '{name}' must be a 2D resource.");
                }
                return;
            }
            if (textures.TryGetValue(name, out var prepared))
            {
                if (prepared.Dimension != dimension)
                {
                    throw new InvalidDataException($"Conflicting texture dimensions for '{name}'.");
                }
                return;
            }
            bool hasBoundMaterialTexture = material != null && textureSlots.TryGetValue(name, out var boundSlot) && !boundSlot.m_Texture.IsNull;
            if (sceneCameraTextures && !isBuiltInPipeline && pipelineProvider.Kind != RenderPipelineKind.Hdrp && image && !hasBoundMaterialTexture &&
                (IsCameraDepthInput(name) || IsCameraColorInput(name, textureSlots, reader) || name == "_ColorPyramidTexture"))
            {
                cameraTextures.Add(name);
                return;
            }
            ShaderPreviewTexture? texture = null;
            if (hasBoundMaterialTexture && material != null && textureSlots.TryGetValue(name, out var slot))
            {
                if (IsRuntimeRenderTextureReference(slot.m_Texture, material.assetsFile, loadExternalSources, cancellationToken))
                {
                    // Runtime RenderTexture slots (ClassID 84/86) carry no static pixel data on disk;
                    // bind a safe neutral fallback texture matching the shader's declared default instead of failing the material.
                    texture = reader.TextureDefaults.TryGetValue(name, out string? rtDeclared)
                        ? CreateDeclaredTexture(name, rtDeclared, dimension, linearColorSpace, pipelineProvider, sceneCameraTextures)
                        : (dimension == ShaderPreviewTextureDimension.Texture2D
                            ? CreateSolidTexture([128, 128, 128, 255], 1)
                            : SoftUniformDefaults.CreateDefaultTexture(name, dimension, PreviewAmbientLinear, sceneCameraTextures));
                }
                else
                {
                    try
                    {
                        var asset = Resolve(material.assetsFile, slot.m_Texture);
                        if (shader?.version is [7000, 0, ..] && reader.Name == "GUI/Text Shader" && image && name == "_MainTex" &&
                            asset is Texture2D { m_Width: 0, m_Height: 0, m_TextureFormat: TextureFormat.Alpha8, image_data.Size: 0 } atlas)
                        {
                            var font = DynamicFontMaterialPreview.FindOwner(material, atlas, resolveAsset, cancellationToken);
                            texture = DynamicFontMaterialPreview.CreateSample(font);
                            sampleFontName = font.m_Name;
                            geometry = ShaderPreviewGeometry.Plane;
                        }
                        else
                        {
                            texture = ReadTexture(asset, dimension, linearColorSpace: linearColorSpace, cache: cache);
                        }
                    }
                    catch (Exception ex) when (sceneCameraTextures && ex is IOException or InvalidDataException or NotSupportedException)
                    {
                        throw new Scene3DMaterialTextureException(
                            $"Material '{material.m_Name}', texture '{name}' (FileID {slot.m_Texture.m_FileID}, PathID {slot.m_Texture.m_PathID}): {ex.Message}", ex);
                    }
                    catch (Exception ex) when (pipelineProvider.Kind != RenderPipelineKind.Hdrp
                        && ex is NotSupportedException or InvalidDataException
                        && (pipelineProvider.AllowSoftUniformFallbacks || !IsPrimaryColorTexture(name)))
                    {
                        Logger.Warning($"Material texture '{name}' could not be read for the shader view: {ex.Message}");
                    }
                }
            }
            bool useReversedZDefaults = sceneCameraTextures;
            if (texture != null)
            {
                // Resolved from material slot.
            }
            else if (cameraPreview?.CreateSceneTexture(name, dimension) is { } sceneTexture)
            {
                texture = sceneTexture;
            }
            else if (reader.TextureDefaults.TryGetValue(name, out string? declared))
            {
                texture = CreateDeclaredTexture(name, declared, dimension, linearColorSpace, pipelineProvider, useReversedZDefaults);
            }
            else if (pipelineProvider.TryProvideDefaultTexture(name, dimension, PreviewAmbientLinear, useReversedZDefaults) is { } pipelineTexture)
            {
                texture = pipelineTexture;
                if (image && name == "_GUIClipTexture")
                {
                    values.TryAdd("_Color", NumericsVector4.One);
                }
            }
            else if (image && imageEffect == ImageEffectPass.Bokeh && name == ImageEffectPreview.BokehAperture)
            {
                texture = material != null && textureSlots.TryGetValue(ImageEffectPreview.MainTexture, out var aperture) && !aperture.m_Texture.IsNull
                    ? ReadTexture(Resolve(material.assetsFile, aperture.m_Texture), dimension, linearColorSpace: false, cache: cache)
                    : ImageEffectPreview.CreateBokehAperture();
            }
            else if (pipelineProvider.Kind != RenderPipelineKind.Hdrp && (pipelineProvider.AllowSoftUniformFallbacks
                || sceneCameraTextures
                || (hasBoundMaterialTexture && !IsPrimaryColorTexture(name))))
            {
                texture = SoftUniformDefaults.CreateDefaultTexture(name, dimension, PreviewAmbientLinear, useReversedZDefaults);
            }
            else
            {
                throw new NotSupportedException($"No material texture or scene resource is available for '{name}'.");
            }
            textures.Add(name, texture);
        }
    }

    private static bool IsPrimaryColorTexture(string name) =>
        name is "_MainTex" or "_BaseMap" or "_Albedo" or "_Diffuse";

    private static bool IsPassTransparentForInstancing(
        LegacyShaderPreviewPass pass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        int renderQueue) =>
        renderQueue > 2500
        || pass.State.Blend
        || pass.Keywords.Contains("_SURFACE_TYPE_TRANSPARENT", StringComparer.Ordinal)
        || (values.TryGetValue("_SurfaceType", out var surface) && surface.X != 0f)
        || (values.TryGetValue("_Surface", out var urpSurface) && urpSurface.X != 0f);

    internal static LegacyShaderPreviewPass? TryPrepareInstancedPassVariant(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        LegacyShaderPreviewPass basePass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible)
    {
        if (basePass.Hull != null || basePass.Domain != null)
        {
            return null;
        }

        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        if (basePass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal))
        {
            return predicate(basePass) && HasSupportedInstancedArrays(basePass) ? basePass : null;
        }

        return WithReaderLock(owner, () =>
        {
            var declared = owner.GetDeclaredKeywords(definition);
            if (!declared.Contains("INSTANCING_ON"))
            {
                return null;
            }

            var candidateKeywords = new HashSet<string>(basePass.Keywords, StringComparer.Ordinal);
            candidateKeywords.Remove("DOTS_INSTANCING_ON");
            candidateKeywords.Remove("PROCEDURAL_INSTANCING_ON");
            candidateKeywords.Remove("STEREO_INSTANCING_ON");
            candidateKeywords.Remove("STEREO_MULTIVIEW_ON");
            candidateKeywords.Remove("UNITY_SINGLE_PASS_STEREO");
            candidateKeywords.Add("INSTANCING_ON");

            LegacyShaderPreviewPass instancedPass;
            try
            {
                instancedPass = owner.PreparePass(ownerSub, definition, candidateKeywords, values);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                return null;
            }

            if (!instancedPass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal)
                || !predicate(instancedPass)
                || !AreInstancedPassStatesCompatible(basePass, instancedPass)
                || !HaveIdenticalNonInstancingKeywords(basePass.Keywords, instancedPass.Keywords)
                || !HasSupportedInstancedArrays(instancedPass))
            {
                return null;
            }

            return instancedPass;
        });
    }

    internal static bool HasSupportedInstancedArrays(LegacyShaderPreviewPass pass)
    {
        if (!pass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < pass.Keywords.Count; i++)
        {
            if (pass.Keywords[i] is "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON"
                or "STEREO_INSTANCING_ON" or "STEREO_MULTIVIEW_ON" or "UNITY_SINGLE_PASS_STEREO")
            {
                return false;
            }
        }

        var vertexBuffers = pass.Vertex.Buffers;
        for (int b = 0; b < vertexBuffers.Length; b++)
        {
            var arrays = vertexBuffers[b].InstancedArrays;
            for (int a = 0; a < arrays.Length; a++)
            {
                var arr = arrays[a];
                if (arr.MaxInstances < 2 || arr.ElementStride <= 0)
                {
                    continue;
                }
                for (int m = 0; m < arr.Members.Length; m++)
                {
                    var member = arr.Members[m];
                    if (!member.IsMatrix || member.ArraySize != 1)
                    {
                        continue;
                    }
                    TryUnwrapInstancedParameterName(member.Name, out string canonical, out _);
                    if (canonical is "unity_ObjectToWorld" or "_Object2World"
                        or "unity_WorldToObject" or "_World2Object"
                        or "unity_MatrixMVP" or "glstate_matrix_mvp"
                        or "unity_MatrixMV" or "glstate_matrix_modelview0"
                        or "unity_MatrixITMV" or "glstate_matrix_invtrans_modelview0")
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool AreInstancedPassStatesCompatible(LegacyShaderPreviewPass basePass, LegacyShaderPreviewPass instancedPass)
    {
        if (!basePass.LightMode.Equals(instancedPass.LightMode, StringComparison.OrdinalIgnoreCase)
            || basePass.Hull != null || basePass.Domain != null
            || instancedPass.Hull != null || instancedPass.Domain != null
            || (basePass.Geometry == null) != (instancedPass.Geometry == null))
        {
            return false;
        }

        var a = basePass.State;
        var b = instancedPass.State;
        return a.Cull == b.Cull
            && a.ZTest == b.ZTest
            && a.ZWrite == b.ZWrite
            && a.Blend == b.Blend
            && a.Source == b.Source
            && a.Destination == b.Destination
            && a.SourceAlpha == b.SourceAlpha
            && a.DestinationAlpha == b.DestinationAlpha
            && a.ColorMask == b.ColorMask
            && a.AlphaToMask == b.AlphaToMask
            && a.ZClip == b.ZClip
            && a.OffsetFactor == b.OffsetFactor
            && a.OffsetUnits == b.OffsetUnits
            && a.Stencil == b.Stencil;
    }

    private static bool HaveIdenticalNonInstancingKeywords(IReadOnlyList<string> baseKeywords, IReadOnlyList<string> instancedKeywords)
    {
        int baseCount = 0;
        for (int i = 0; i < baseKeywords.Count; i++)
        {
            if (!baseKeywords[i].Equals("INSTANCING_ON", StringComparison.Ordinal))
            {
                baseCount++;
            }
        }

        int instCount = 0;
        for (int i = 0; i < instancedKeywords.Count; i++)
        {
            string kw = instancedKeywords[i];
            if (kw.Equals("INSTANCING_ON", StringComparison.Ordinal))
            {
                continue;
            }
            instCount++;
            bool found = false;
            for (int j = 0; j < baseKeywords.Count; j++)
            {
                if (baseKeywords[j].Equals(kw, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                return false;
            }
        }

        return baseCount == instCount;
    }

    private static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        D3D11ShaderPreviewRenderer.IsSceneCompatiblePass(pass)
        && !pass.Keywords.Any(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains);

    private static bool HasAnySceneRuntimeFeature(Scene3DShaderPrepareOptions options) =>
        options.EnableShadows || options.EnableAdditionalLights || options.EnableLightmap
        || options.EnableDirLightmap || options.EnableShadowmask || options.FogMode != 0
        || options.UrpSettings.HasValue || options.ReflectionProbeCount > 0 || options.AdditionalLightCount > 0;

    private static readonly Scene3DShaderPrepareOptions MinimalScene3DOptions = new(
        EnableShadows: false,
        EnableAdditionalLights: false,
        EnableLightmap: false,
        EnableDirLightmap: false,
        EnableShadowmask: false,
        FogMode: 0);

    private static LegacyShaderPreviewPass PrepareColorPassWithFallback(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> basePassKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions? sceneOptions,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        isPassCompatible ??= sceneOptions != null ? IsSceneCompatiblePass : null;
        IReadOnlySet<string> primaryKeywords = basePassKeywords;
        IReadOnlySet<string>? primaryAllowed = null;
        if (sceneOptions != null)
        {
            var (scenePassKeywords, sceneAllowed) = WithReaderLock(owner, () =>
                BuildScene3DPassKeywords(owner, definition, pipelineProvider.Kind, basePassKeywords, values, sceneOptions));
            primaryKeywords = scenePassKeywords;
            primaryAllowed = sceneAllowed;
        }

        if (pipelineProvider.Kind == RenderPipelineKind.Urp)
            return PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);

        LegacyShaderPreviewPass? firstCompiled = null;
        Exception? firstError = null;
        try
        {
            var prepared = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);
            if (isPassCompatible == null || isPassCompatible(prepared))
            {
                return prepared;
            }
            firstCompiled = prepared;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            firstError = ex;
        }

        // Graceful Scene 3D fallback: if the feature-rich Scene 3D variant failed compilation or scene compatibility,
        // retry with minimal/base Scene 3D keywords (no shadows, lightmap, fog, or additional lights).
        if (sceneOptions != null && HasAnySceneRuntimeFeature(sceneOptions))
        {
            try
            {
                var (minimalKeywords, minimalAllowed) = WithReaderLock(owner, () =>
                    BuildScene3DPassKeywords(owner, definition, pipelineProvider.Kind, basePassKeywords, values, MinimalScene3DOptions));
                var minimalPass = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, minimalKeywords, values, minimalAllowed, isPassCompatible);
                if (isPassCompatible == null || isPassCompatible(minimalPass))
                {
                    return minimalPass;
                }
                firstCompiled ??= minimalPass;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                firstError ??= ex;
            }
        }

        if (sceneOptions != null && pipelineProvider.Kind != RenderPipelineKind.Urp)
        {
            try
            {
                var basePass = WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, basePassKeywords, values, allowRelaxed: true, allowedRuntimeKeywords: null, isPassCompatible: isPassCompatible));
                if (isPassCompatible == null || isPassCompatible(basePass))
                {
                    return basePass;
                }
                firstCompiled ??= basePass;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                firstError ??= ex;
            }
        }

        if (firstCompiled != null)
        {
            return firstCompiled;
        }

        throw firstError ?? new NotSupportedException($"Pass '{definition.DisplayName}' has no compatible Direct3D 11 variant.");
    }

    private static LegacyShaderPreviewPass PrepareSingleColorPass(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> passKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible) =>
        WithReaderLock(owner, () => pipelineProvider.Kind == RenderPipelineKind.Urp
            ? PrepareUniversalPassBestMatch(owner, ownerSub, definition, passKeywords, values, allowedRuntimeKeywords, isPassCompatible)
            : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                owner, ownerSub, definition, passKeywords, values, pipelineProvider.AllowRelaxedKeywordMatching, allowedRuntimeKeywords, isPassCompatible));

    private static T WithReaderLock<T>(ShaderPreviewReader reader, Func<T> func)
    {
        if (reader is LegacyShaderPreview)
        {
            lock (reader)
            {
                return func();
            }
        }
        return func();
    }

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsPrimaryUniversalForwardMode(string lightMode) =>
        lightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase);

    private static bool IsSecondarySrpDefaultUnlit(ShaderPreviewDraw draw) =>
        draw.Pass.LightMode.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase);

    private static bool IsShaderPassDisabled(Material? material, string passName)
    {
        var disabled = material?.disabledShaderPasses;
        if (disabled is null or { Length: 0 })
        {
            return false;
        }
        for (int i = 0; i < disabled.Length; i++)
        {
            if (string.Equals(disabled[i], passName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsShadowCasterPass(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass)
    {
        if (pass.Type != PassType.Normal || !pass.HasDirect3D11)
        {
            return false;
        }
        if (IsMode(pass, "ShadowCaster"))
        {
            return true;
        }
        if (IsMode(pass, "Always"))
        {
            bool any = false;
            foreach (var variant in reader.GetVariantKeywords(pass, vertex: true))
            {
                any = true;
                if (!variant.Contains("SHADOWS_DEPTH") && !variant.Contains("SHADOWS_CUBE"))
                {
                    return false;
                }
            }
            return any;
        }
        return false;
    }

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildScene3DPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> baseKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions options)
    {
        var passDeclared = reader.GetDeclaredKeywords(pass);
        var keywords = new HashSet<string>(baseKeywords, StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);

        bool materialDisablesReceiveShadows = keywords.Contains("_RECEIVE_SHADOWS_OFF")
            || (values.TryGetValue("_ReceiveShadows", out var recv) && recv.X < 0.5f);

        // 1. Shadows
        if (options.EnableShadows && !materialDisablesReceiveShadows)
        {
            if (pipelineKind != RenderPipelineKind.BuiltIn)
            {
                keywords.Remove("_MAIN_LIGHT_SHADOWS_OFF");
                keywords.Remove("SHADOWS_OFF");
                if (passDeclared.Contains("_MAIN_LIGHT_SHADOWS"))
                {
                    keywords.Add("_MAIN_LIGHT_SHADOWS");
                    allowed.Add("_MAIN_LIGHT_SHADOWS");
                    if (passDeclared.Contains("_MAIN_LIGHT_SHADOWS_CASCADE"))
                    {
                        allowed.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                    }
                }
                else if (passDeclared.Contains("_MAIN_LIGHT_SHADOWS_CASCADE"))
                {
                    keywords.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                    allowed.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                }

                string[] preferredSoft = ["_SHADOWS_SOFT", "_SHADOWS_SOFT_MEDIUM", "_SHADOWS_SOFT_LOW"];
                bool pickedSoft = false;
                foreach (string softKw in preferredSoft)
                {
                    if (passDeclared.Contains(softKw))
                    {
                        allowed.Add(softKw);
                        if (!pickedSoft)
                        {
                            keywords.Add(softKw);
                            pickedSoft = true;
                        }
                    }
                }
                if (passDeclared.Contains("_SHADOWS_SOFT_HIGH"))
                {
                    allowed.Add("_SHADOWS_SOFT_HIGH");
                }
            }
            else if (IsMode(pass, "ForwardBase") && passDeclared.Contains("SHADOWS_SCREEN"))
            {
                keywords.Remove("SHADOWS_OFF");
                keywords.Add("SHADOWS_SCREEN");
                allowed.Add("SHADOWS_SCREEN");
            }
        }
        else
        {
            keywords.Remove("_MAIN_LIGHT_SHADOWS");
            keywords.Remove("_MAIN_LIGHT_SHADOWS_CASCADE");
            keywords.Remove("_MAIN_LIGHT_SHADOWS_SCREEN");
            keywords.Remove("_SHADOWS_SOFT");
            keywords.Remove("_SHADOWS_SOFT_LOW");
            keywords.Remove("_SHADOWS_SOFT_MEDIUM");
            keywords.Remove("_SHADOWS_SOFT_HIGH");
            keywords.Remove("SHADOWS_SCREEN");
            if (pipelineKind != RenderPipelineKind.BuiltIn)
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS_OFF");
            }
            keywords.Add("SHADOWS_OFF");
        }

        // 2. Additional Lights & URP Forward+ / Cluster Light Loop
        // On Built-in ForwardBase, LIGHTMAP_ON and VERTEXLIGHT_ON are mutually exclusive in Unity's multi_compile_fwdbase.
        bool builtInLightmapActive = pipelineKind == RenderPipelineKind.BuiltIn
            && options.EnableLightmap
            && passDeclared.Contains("LIGHTMAP_ON");

        var urpSettings = pipelineKind == RenderPipelineKind.Urp ? options.UrpSettings : null;
        bool shaderHasForwardPlus = passDeclared.Contains("_CLUSTER_LIGHT_LOOP") || passDeclared.Contains("_FORWARD_PLUS");
        bool preferForwardPlus = pipelineKind == RenderPipelineKind.Urp
            && shaderHasForwardPlus
            && (urpSettings is { RenderingMode: 2 }
                || options.AdditionalLightCount > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights
                || options.ReflectionProbeCount > 2);

        if (preferForwardPlus)
        {
            keywords.Remove("_ADDITIONAL_LIGHTS");
            keywords.Remove("_ADDITIONAL_LIGHTS_VERTEX");
            if (passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
            {
                keywords.Add("_CLUSTER_LIGHT_LOOP");
                allowed.Add("_CLUSTER_LIGHT_LOOP");
            }
            if (passDeclared.Contains("_FORWARD_PLUS"))
            {
                allowed.Add("_FORWARD_PLUS");
                if (!passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
                {
                    keywords.Add("_FORWARD_PLUS");
                }
            }
            if (passDeclared.Contains("_REFLECTION_PROBE_ATLAS"))
            {
                keywords.Add("_REFLECTION_PROBE_ATLAS");
                allowed.Add("_REFLECTION_PROBE_ATLAS");
            }
            if ((urpSettings?.ReflectionProbeBlending ?? true))
            {
                EnableIfDeclared("_REFLECTION_PROBE_BLENDING");
                EnableIfDeclared("REFLECTION_PROBE_BLENDING");
            }
            if ((urpSettings?.ReflectionProbeBoxProjection ?? true))
            {
                EnableIfDeclared("_REFLECTION_PROBE_BOX_PROJECTION");
                EnableIfDeclared("REFLECTION_PROBE_BOX_PROJECTION");
            }
            EnableIfDeclared("REFLECTION_PROBE_ROTATION");
        }
        else if (options.EnableAdditionalLights)
        {
            if (pipelineKind != RenderPipelineKind.BuiltIn)
            {
                if (passDeclared.Contains("_FORWARD_PLUS"))
                {
                    allowed.Add("_FORWARD_PLUS");
                }
                if (passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
                {
                    allowed.Add("_CLUSTER_LIGHT_LOOP");
                }

                if (passDeclared.Contains("_ADDITIONAL_LIGHTS"))
                {
                    keywords.Add("_ADDITIONAL_LIGHTS");
                    allowed.Add("_ADDITIONAL_LIGHTS");
                }
                else if (passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
                {
                    keywords.Add("_CLUSTER_LIGHT_LOOP");
                    if (passDeclared.Contains("_REFLECTION_PROBE_ATLAS"))
                    {
                        keywords.Add("_REFLECTION_PROBE_ATLAS");
                        allowed.Add("_REFLECTION_PROBE_ATLAS");
                    }
                }
                else if (passDeclared.Contains("_FORWARD_PLUS"))
                {
                    keywords.Add("_FORWARD_PLUS");
                }
                else if (passDeclared.Contains("_ADDITIONAL_LIGHTS_VERTEX"))
                {
                    keywords.Add("_ADDITIONAL_LIGHTS_VERTEX");
                    allowed.Add("_ADDITIONAL_LIGHTS_VERTEX");
                }
            }
            else if (builtInLightmapActive)
            {
                keywords.Remove("VERTEXLIGHT_ON");
            }
            else if (IsMode(pass, "ForwardBase") && passDeclared.Contains("VERTEXLIGHT_ON"))
            {
                keywords.Add("VERTEXLIGHT_ON");
                allowed.Add("VERTEXLIGHT_ON");
            }
        }
        else
        {
            keywords.Remove("_ADDITIONAL_LIGHTS");
            keywords.Remove("_ADDITIONAL_LIGHTS_VERTEX");
            keywords.Remove("_FORWARD_PLUS");
            keywords.Remove("_CLUSTER_LIGHT_LOOP");
            keywords.Remove("VERTEXLIGHT_ON");
        }

        // 2b. URP Forward Reflection Probe Blending / Box Projection / Atlas, Decals, and SSAO
        if (pipelineKind == RenderPipelineKind.Urp)
        {
            if (!preferForwardPlus && (urpSettings.HasValue || options.ReflectionProbeCount > 0))
            {
                bool enableBlending = (urpSettings?.ReflectionProbeBlending ?? true)
                    && (options.ReflectionProbeCount >= 2 || (urpSettings is { ReflectionProbeBlending: true } && options.ReflectionProbeCount != 1));
                bool enableBoxProj = (urpSettings?.ReflectionProbeBoxProjection ?? true)
                    && (options.ReflectionProbeCount > 0 || urpSettings is { ReflectionProbeBoxProjection: true });
                if (enableBlending)
                {
                    EnableIfDeclared("_REFLECTION_PROBE_BLENDING");
                    EnableIfDeclared("REFLECTION_PROBE_BLENDING");
                }
                if (enableBoxProj)
                {
                    EnableIfDeclared("_REFLECTION_PROBE_BOX_PROJECTION");
                    EnableIfDeclared("REFLECTION_PROBE_BOX_PROJECTION");
                }
                if (options.ReflectionProbeCount > 0 || urpSettings is { ReflectionProbeAtlas: true })
                {
                    EnableIfDeclared("REFLECTION_PROBE_ROTATION");
                }
                if (urpSettings is { ReflectionProbeAtlas: true })
                {
                    EnableIfDeclared("_REFLECTION_PROBE_ATLAS");
                }
            }

            // Decals (DBuffer MRT1/2/3, DecalLayers, WriteRenderingLayers)
            keywords.Remove("_DBUFFER_MRT1");
            keywords.Remove("_DBUFFER_MRT2");
            keywords.Remove("_DBUFFER_MRT3");
            keywords.Remove("_DECAL_LAYERS");
            keywords.Remove("_WRITE_RENDERING_LAYERS");
            if (urpSettings is { DecalTechnique: 1 } dBufferUrp)
            {
                string mrtKeyword = dBufferUrp.DBufferSurfaceData switch
                {
                    1 => "_DBUFFER_MRT2",
                    2 => "_DBUFFER_MRT3",
                    _ => "_DBUFFER_MRT1"
                };
                EnableIfDeclared(mrtKeyword);
                if (dBufferUrp.DecalLayers)
                {
                    EnableIfDeclared("_DECAL_LAYERS");
                    EnableIfDeclared("_WRITE_RENDERING_LAYERS");
                }
            }
            else if (urpSettings is { DecalTechnique: 2, DecalLayers: true })
            {
                EnableIfDeclared("_WRITE_RENDERING_LAYERS");
            }

            // SSAO
            if (urpSettings is { SsaoEnabled: true })
            {
                EnableIfDeclared("_SCREEN_SPACE_OCCLUSION");
            }
            else
            {
                keywords.Remove("_SCREEN_SPACE_OCCLUSION");
            }
        }

        // 3. Lightmaps
        if (options.EnableLightmap)
        {
            keywords.Remove("LIGHTMAP_OFF");
            keywords.Remove("DIRLIGHTMAP_OFF");
            if (passDeclared.Contains("LIGHTMAP_ON"))
            {
                keywords.Add("LIGHTMAP_ON");
                allowed.Add("LIGHTMAP_ON");
                if (pipelineKind == RenderPipelineKind.BuiltIn)
                {
                    keywords.Remove("VERTEXLIGHT_ON");
                }
            }
            if (options.EnableDirLightmap && passDeclared.Contains("DIRLIGHTMAP_COMBINED"))
            {
                keywords.Add("DIRLIGHTMAP_COMBINED");
                allowed.Add("DIRLIGHTMAP_COMBINED");
            }
            if (options.EnableShadowmask && passDeclared.Contains("SHADOWS_SHADOWMASK"))
            {
                keywords.Add("SHADOWS_SHADOWMASK");
                allowed.Add("SHADOWS_SHADOWMASK");
            }
        }
        else
        {
            keywords.Remove("LIGHTMAP_ON");
            keywords.Remove("DYNAMICLIGHTMAP_ON");
            keywords.Remove("DIRLIGHTMAP_COMBINED");
            keywords.Remove("SHADOWS_SHADOWMASK");
            keywords.Add("LIGHTMAP_OFF");
            if (pipelineKind == RenderPipelineKind.BuiltIn)
            {
                keywords.Add("DIRLIGHTMAP_OFF");
            }
        }

        // 4. Fog
        keywords.Remove("FOG_LINEAR");
        keywords.Remove("FOG_EXP");
        keywords.Remove("FOG_EXP2");
        string? fogKeyword = GetFogKeyword(options.FogMode);
        if (fogKeyword != null && passDeclared.Contains(fogKeyword))
        {
            keywords.Add(fogKeyword);
            allowed.Add(fogKeyword);
        }

        return (keywords, allowed);

        void EnableIfDeclared(string keyword)
        {
            if (passDeclared.Contains(keyword))
            {
                keywords.Add(keyword);
                allowed.Add(keyword);
            }
        }
    }

    private static string? GetFogKeyword(int fogMode) => fogMode switch
    {
        1 => "FOG_LINEAR",
        2 => "FOG_EXP",
        3 => "FOG_EXP2",
        _ => null
    };

    private static ShaderPreviewDraw? TryPrepareHdrpShadowCasterDraw(
        (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] passes,
        Material? material,
        IReadOnlySet<string> baseEnabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        ShaderPreviewLight mainLight,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        CancellationToken cancellationToken)
    {
        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        for (int i = 0; i < passes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal
                || !definition.HasDirect3D11
                || !IsMode(definition, "ShadowCaster")
                || IsShaderPassDisabled(material, definition.Name)
                || IsShaderPassDisabled(material, definition.LightMode))
            {
                continue;
            }

            try
            {
                var pass = WithReaderLock(owner, () => HdrpRenderPipelineProvider.PrepareShadowCasterPass(
                    owner, ownerSub, definition, baseEnabledKeywords, values, predicate));
                if (!predicate(pass))
                {
                    continue;
                }
                var instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, predicate);
                return new ShaderPreviewDraw(pass, mainLight) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                // Missing or stripped HDRP ShadowCaster variants skip shadow casting cleanly.
            }
        }

        return null;
    }

    private static ShaderPreviewDraw? TryPrepareShadowCasterDraw(
        (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] passes,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> baseEnabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        ShaderPreviewLight mainLight,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        CancellationToken cancellationToken)
    {
        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        for (int i = 0; i < passes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (!WithReaderLock(owner, () => IsShadowCasterPass(owner, definition)))
            {
                continue;
            }

            try
            {
                var shadowKeywords = new HashSet<string>(baseEnabledKeywords, StringComparer.Ordinal);
                shadowKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
                shadowKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
                shadowKeywords.ExceptWith(RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords);
                shadowKeywords.Remove("_CASTING_PUNCTUAL_LIGHT_SHADOW");
                shadowKeywords.Remove("SHADOWS_CUBE");
                shadowKeywords.Remove("SHADOWS_SCREEN");
                shadowKeywords.Remove("SHADOWS_OFF");
                shadowKeywords.Remove("_MAIN_LIGHT_SHADOWS_OFF");
                shadowKeywords.Remove("LIGHTMAP_OFF");
                shadowKeywords.Remove("DIRLIGHTMAP_OFF");
                shadowKeywords.Remove("DYNAMICLIGHTMAP_OFF");
                shadowKeywords.Remove("DIRECTIONAL");
                shadowKeywords.Remove("POINT");
                shadowKeywords.Remove("SPOT");
                shadowKeywords.Remove("_ADDITIONAL_LIGHTS");

                var allowed = new HashSet<string>(StringComparer.Ordinal);
                if (pipelineProvider.Kind == RenderPipelineKind.BuiltIn)
                {
                    shadowKeywords.Add("SHADOWS_DEPTH");
                    allowed.Add("SHADOWS_DEPTH");
                }

                var pass = WithReaderLock(owner, () => pipelineProvider.Kind == RenderPipelineKind.Urp
                    ? PrepareUniversalPassBestMatch(owner, ownerSub, definition, shadowKeywords, values, allowed, predicate)
                    : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                        owner, ownerSub, definition, shadowKeywords, values, allowRelaxed: true, allowed, predicate));

                if (!predicate(pass))
                {
                    continue;
                }

                var instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, predicate);
                return new ShaderPreviewDraw(pass, mainLight) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                // Missing or stripped ShadowCaster variants cleanly fall back to built-in ShadowCaster in SceneRenderer.
            }
        }

        return null;
    }

    private static ShaderPreviewDraw? TryPrepareBuiltInForwardAddDraw(
        (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] passes,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> baseEnabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        ShaderPreviewLight mainLight,
        Scene3DShaderPrepareOptions options,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        CancellationToken cancellationToken)
    {
        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        for (int i = 0; i < passes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal || !definition.HasDirect3D11 || !IsMode(definition, "ForwardAdd"))
            {
                continue;
            }

            try
            {
                var passDeclared = WithReaderLock(owner, () => new HashSet<string>(owner.GetKeywords(definition), StringComparer.Ordinal));
                var addKeywords = new HashSet<string>(baseEnabledKeywords, StringComparer.Ordinal);
                addKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
                addKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
                addKeywords.Remove("DIRECTIONAL");
                addKeywords.Remove("SHADOWS_SCREEN");
                addKeywords.Remove("VERTEXLIGHT_ON");
                addKeywords.Remove("LIGHTMAP_OFF");
                addKeywords.Remove("DIRLIGHTMAP_OFF");
                addKeywords.Remove("DYNAMICLIGHTMAP_OFF");
                addKeywords.Remove("FOG_LINEAR");
                addKeywords.Remove("FOG_EXP");
                addKeywords.Remove("FOG_EXP2");
                addKeywords.Add("SHADOWS_OFF");

                var allowed = new HashSet<string>(StringComparer.Ordinal);
                if (passDeclared.Contains("POINT"))
                {
                    addKeywords.Add("POINT");
                    allowed.Add("POINT");
                }
                else if (passDeclared.Contains("SPOT"))
                {
                    addKeywords.Add("SPOT");
                    allowed.Add("SPOT");
                }
                else if (passDeclared.Contains("DIRECTIONAL"))
                {
                    addKeywords.Add("DIRECTIONAL");
                }

                string? fogKeyword = GetFogKeyword(options.FogMode);
                if (fogKeyword != null && passDeclared.Contains(fogKeyword))
                {
                    addKeywords.Add(fogKeyword);
                    allowed.Add(fogKeyword);
                }

                var pass = WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, addKeywords, values, pipelineProvider.AllowRelaxedKeywordMatching, allowed, predicate));

                if (!predicate(pass))
                {
                    continue;
                }

                var instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, predicate);
                return new ShaderPreviewDraw(pass, mainLight) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                // Optional ForwardAdd pass; skip gracefully when unsupported.
            }
        }

        return null;
    }

    private static int GetSkyboxSide(LegacyShaderPreviewPass pass)
    {
        string[] faces = ["_FrontTex", "_BackTex", "_LeftTex", "_RightTex", "_UpTex", "_DownTex"];
        return Array.FindIndex(faces, face => pass.Fragment.Textures.Any(texture => texture.Name == face));
    }

    private static IEnumerable<(ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)> ExpandPasses(
        Shader? shader, ShaderPreviewReader reader, ShaderPreviewSubShader subShader, IRenderPipelineProvider pipelineProvider,
        Func<Shader, PPtr<Shader>, Shader> resolve, ShaderPreviewSceneCache cache, CancellationToken token)
    {
        var dependencies = new Dictionary<string, ShaderPreviewReader>(StringComparer.Ordinal);
        foreach (var pass in subShader.Passes)
        {
            token.ThrowIfCancellationRequested();
            if (pass.Type != PassType.Use)
            {
                yield return (reader, subShader, pass);
                continue;
            }
            if (shader == null)
            {
                throw new NotSupportedException($"UsePass '{pass.Name}' requires a serialized Shader asset.");
            }

            int separator = pass.Name.LastIndexOf('/');
            if (separator <= 0 || separator == pass.Name.Length - 1)
            {
                throw new InvalidDataException($"Invalid ShaderLab UsePass reference '{pass.Name}'.");
            }
            string shaderName = pass.Name[..separator];
            string passName = pass.Name[(separator + 1)..];
            if (!dependencies.TryGetValue(shaderName, out var referenced))
            {
                referenced = cache.GetOrAddReader(ResolveUsePassShader(shader, shaderName, resolve, token));
                dependencies.Add(shaderName, referenced);
            }
            var sourceSub = referenced.SubShaders.FirstOrDefault(sub => pipelineProvider.CanHandle(referenced, sub) &&
                sub.Passes.Any(p => p.HasDirect3D11 && p.Name.Equals(passName, StringComparison.OrdinalIgnoreCase)))
                ?? referenced.SubShaders.FirstOrDefault(sub =>
                    sub.Passes.Any(p => p.HasDirect3D11 && p.Name.Equals(passName, StringComparison.OrdinalIgnoreCase)));
            if (sourceSub == null)
            {
                throw new NotSupportedException($"UsePass '{pass.Name}' has no named D3D11 pass in its referenced shader.");
            }
            foreach (var candidate in sourceSub.Passes)
            {
                if (candidate.Type == PassType.Normal && candidate.Name.Equals(passName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return (referenced, sourceSub, candidate);
                }
            }
        }
    }

    private static Shader ResolveUsePassShader(Shader shader, string shaderName,
        Func<Shader, PPtr<Shader>, Shader> resolve, CancellationToken token)
    {
        bool unity53 = shader.version is [5, 3, ..];
        string referencedName = UsePassShaderName(shaderName);
        Shader? match = null;
        foreach (var dependency in shader.m_Dependencies)
        {
            token.ThrowIfCancellationRequested();
            Shader linked;
            string actual;
            try
            {
                linked = resolve(shader, dependency);
                actual = ShaderPreviewReader.ReadName(linked);
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or DecoderFallbackException)
            {
                continue;
            }
            if (!UsePassShaderName(actual).Equals(referencedName, StringComparison.Ordinal))
            {
                continue;
            }
            if (match != null && AssetHandle.BuildUniqueID(match.assetsFile, match.m_PathID) !=
                AssetHandle.BuildUniqueID(linked.assetsFile, linked.m_PathID))
            {
                throw new InvalidDataException($"UsePass shader '{shaderName}' resolves to multiple asset references.");
            }
            match = linked;
        }
        return match ?? throw new InvalidDataException($"UsePass shader '{shaderName}' could not be resolved from the shader dependencies.");

        string UsePassShaderName(string name) => unity53 ? Unity53ShaderPasses.UsePassShaderName(name) : name;
    }

    internal static NumericsVector4 BuildTextureScaleOffset(UnityTexEnv slot)
    {
        float scaleX = float.IsFinite(slot.m_Scale.X) && MathF.Abs(slot.m_Scale.X) > 1e-6f ? slot.m_Scale.X : 1f;
        float scaleY = float.IsFinite(slot.m_Scale.Y) && MathF.Abs(slot.m_Scale.Y) > 1e-6f ? slot.m_Scale.Y : 1f;
        float offsetX = float.IsFinite(slot.m_Offset.X) ? slot.m_Offset.X : 0f;
        float offsetY = float.IsFinite(slot.m_Offset.Y) ? slot.m_Offset.Y : 0f;
        return new NumericsVector4(scaleX, scaleY, offsetX, offsetY);
    }

    internal static void ConvertMaterialColorsToLinear(Shader? shader, Dictionary<string, NumericsVector4> values)
    {
        var props = shader?.m_ParsedForm?.m_PropInfo?.m_Props;
        if (props is null or { Length: 0 })
        {
            return;
        }

        const uint nonLinearExcludedFlags = (uint)(SerializedPropertyFlag.HDR | SerializedPropertyFlag.Gamma);
        for (int i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            if (prop.m_Type != SerializedPropertyType.Color)
            {
                continue;
            }
            if ((prop.m_Flags & nonLinearExcludedFlags) != 0)
            {
                continue;
            }
            if (prop.m_Attributes is { Length: > 0 } attrs && HasHdrOrGammaAttribute(attrs))
            {
                continue;
            }
            if (values.TryGetValue(prop.m_Name, out var srgb))
            {
                values[prop.m_Name] = new NumericsVector4(
                    SoftUniformDefaults.SrgbToLinear(srgb.X),
                    SoftUniformDefaults.SrgbToLinear(srgb.Y),
                    SoftUniformDefaults.SrgbToLinear(srgb.Z),
                    srgb.W);
            }
        }

        static bool HasHdrOrGammaAttribute(string[] attributes)
        {
            for (int i = 0; i < attributes.Length; i++)
            {
                string raw = attributes[i];
                if (raw.Equals("HDR", StringComparison.OrdinalIgnoreCase) ||
                    raw.Equals("Gamma", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    internal static ShaderPreviewTexture CreateDeclaredTexture(
        string name,
        string? declared,
        ShaderPreviewTextureDimension dimension,
        bool linearColorSpace = false,
        IRenderPipelineProvider? pipelineProvider = null,
        bool reversedZ = false)
    {
        bool cube = dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray;
        string normalized = (declared ?? string.Empty).Trim().ToLowerInvariant();
        if (dimension == ShaderPreviewTextureDimension.Cube && normalized == "_skybox")
        {
            return CreateReflectionProbe(PreviewAmbientLinear, srgb: linearColorSpace);
        }
        if (dimension == ShaderPreviewTextureDimension.TextureCubeArray && normalized == "_skybox")
        {
            return SoftUniformDefaults.CreateReflectionProbeCubeArray(PreviewAmbientLinear, srgb: linearColorSpace);
        }

        byte[]? value = normalized switch
        {
            "" when cube => [128, 128, 128, 255],
            "white" or "" => [255, 255, 255, 255],
            "black" => [0, 0, 0, 255],
            "gray" or "grey" or "lineargray" or "lineargrey" or "mask" => [128, 128, 128, 255],
            "red" => [255, 0, 0, 255],
            "green" => [0, 255, 0, 255],
            "blue" => [0, 0, 255, 255],
            "bump" or "normal" when !cube => [128, 128, 255, 255],
            _ => null
        };

        if (value == null)
        {
            if (pipelineProvider?.TryProvideDefaultTexture(name, dimension, PreviewAmbientLinear, reversedZ) is { } pipelineDefault)
            {
                return pipelineDefault;
            }
            if (pipelineProvider?.Kind == RenderPipelineKind.Hdrp)
                throw new NotSupportedException($"Unknown HDRP texture default '{declared}' for '{name}'.");
            // Unity's official ShaderLab fallback for unrecognized default texture names:
            // neutral gray (0.5, 0.5, 0.5, 1) for 2D/3D/2DArray and neutral black for Cube.
            value = cube ? [0, 0, 0, 255] : [128, 128, 128, 255];
        }

        return dimension switch
        {
            ShaderPreviewTextureDimension.Cube => CreateSolidTexture(value, 6),
            ShaderPreviewTextureDimension.TextureCubeArray => SoftUniformDefaults.CreateSolidCubeArray(value, cubeCount: 1),
            ShaderPreviewTextureDimension.Texture2DArray => SoftUniformDefaults.CreateSolid2DArray(value, arraySize: 2),
            ShaderPreviewTextureDimension.Texture3D => SoftUniformDefaults.CreateSolid3D(value),
            _ => CreateSolidTexture(value, 1)
        };
    }

    private static ShaderPreviewTexture CreateDeclaredTexture(string name, string declared, bool cube, bool linearColorSpace = false) =>
        CreateDeclaredTexture(
            name,
            declared,
            cube ? ShaderPreviewTextureDimension.Cube : ShaderPreviewTextureDimension.Texture2D,
            linearColorSpace);

    internal static ShaderPreviewTexture CreateClipMask()
    {
        const int size = 32;
        var pixels = new byte[size * size * 4];
        for (int y = 1; y < size - 1; y++)
        {
            pixels.AsSpan((y * size + 1) * 4, (size - 2) * 4).Fill(255);
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0);
    }

    private static ShaderPreviewTexture CreateSolidTexture(byte[] color, int faces)
    {
        var pixels = new byte[4 * faces];
        for (int face = 0; face < faces; face++)
        {
            color.CopyTo(pixels, face * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 0, 1, 1, 0, faces,
            Dimension: faces == 6 ? ShaderPreviewTextureDimension.Cube : ShaderPreviewTextureDimension.Texture2D);
    }

    private static ShaderPreviewTexture CreateReflectionProbe(NumericsVector3 ambient, bool srgb = true) =>
        SoftUniformDefaults.CreateReflectionProbe(ambient, srgb);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension) =>
        ReadTexture(asset, dimension, linearColorSpace: false, cache: null);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace) =>
        ReadTexture(asset, dimension, linearColorSpace, cache: null);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace, ShaderPreviewSceneCache? cache) =>
        (cache ?? ShaderPreviewSceneCache.Shared).GetOrAddTexture(asset, dimension, linearColorSpace);

    internal static void ValidateTextureDimension(Texture asset, ShaderPreviewTextureDimension dimension)
    {
        if ((asset, dimension) is not (
            (Texture2D, ShaderPreviewTextureDimension.Texture2D)
            or (Cubemap, ShaderPreviewTextureDimension.Cube)
            or (Texture2DArray, ShaderPreviewTextureDimension.Texture2DArray)
            or (Texture3D, ShaderPreviewTextureDimension.Texture3D)))
        {
            throw new NotSupportedException($"Texture '{asset.m_Name}' does not match the required {dimension} resource.");
        }
    }

    internal static ShaderPreviewTexture ReadTextureUncached(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace, string? assetCacheKey)
    {
        if (asset is Texture2DArray textureArray && dimension == ShaderPreviewTextureDimension.Texture2DArray)
        {
            return ReadTexture2DArrayUncached(textureArray, linearColorSpace, assetCacheKey);
        }
        if (asset is Texture3D texture3D && dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            return ReadTexture3DUncached(texture3D, linearColorSpace, assetCacheKey);
        }

        Texture2D texture = (asset, dimension) switch
        {
            (Texture2D image, ShaderPreviewTextureDimension.Texture2D) => image,
            (Cubemap cubemap, ShaderPreviewTextureDimension.Cube) => cubemap.Image,
            _ => throw new NotSupportedException($"Texture '{asset.m_Name}' does not match the required {dimension} resource.")
        };
        GLTextureSettings? settings = texture.m_TextureSettings;
        int width = texture.m_Width;
        int height = texture.m_Height;
        int mips = texture.m_MipCount;
        int faces = dimension == ShaderPreviewTextureDimension.Cube ? 6 : 1;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            mips < 1 || mips > 1 + BitOperations.Log2((uint)Math.Max(width, height)) ||
            (faces == 6 && (width != height || texture.m_ImageCount != faces || texture.m_TextureDimension is not (2 or 4))) ||
            texture.image_data.Size is <= 0 or > 128 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid texture dimensions or mip data for '{texture.m_Name}'.");
        }
        var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) = ClampTextureSettings(settings);

        bool isSwitch = texture.platform == BuildTarget.Switch;
        if (!isSwitch && TryMapDirectTextureFormat(texture.m_TextureFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out bool allowFallbackOnSizeMismatch))
        {
            byte[] data = texture.image_data.GetData();
            if (texture.m_TextureFormat is TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            {
                if (faces != 1)
                {
                    throw new NotSupportedException($"Crunch cubemap '{texture.m_Name}' is not a supported preview texture.");
                }
                data = UnpackCrunchedMips(texture.m_Name, data, width, height, mips, bytesPerBlock);
            }
            else if (texture.m_TextureFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, texture.m_Name);
            }
            else if (texture.m_TextureFormat == TextureFormat.ARGB32)
            {
                ConvertArgb32ToRgba32InPlace(data, texture.m_Name);
            }

            if (!allowFallbackOnSizeMismatch || data.Length == ComputeExpectedTextureBytes(width, height, mips, faces, bytesPerBlock, blockCompressed))
            {
                bool srgb = linearColorSpace && texture.m_ColorSpace == 1 && format is
                    PreviewTextureFormat.Bc1Unorm or PreviewTextureFormat.Bc3Unorm or PreviewTextureFormat.Bc7Unorm or
                    PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
                return new ShaderPreviewTexture(width, height, mips, format, bytesPerBlock, blockCompressed, data,
                    filterMode, wrapU, aniso, mipBias, faces, Dimension: dimension, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        return DecodeFallbackTextureToRgba8(texture, width, height, faces, dimension, filterMode, wrapU, wrapV, wrapW, aniso, mipBias, linearColorSpace, assetCacheKey);
    }

    private static (int FilterMode, int WrapU, int WrapV, int WrapW, int Aniso, float MipBias) ClampTextureSettings(GLTextureSettings? settings)
    {
        if (settings == null)
        {
            return (1, 0, 0, 0, 1, 0f);
        }
        int filterMode = Math.Clamp(settings.m_FilterMode, 0, 2);
        int wrapU = Math.Clamp(settings.m_WrapMode, 0, 3);
        int wrapV = Math.Clamp(settings.m_WrapV, 0, 3);
        int wrapW = Math.Clamp(settings.m_WrapW, 0, 3);
        int aniso = Math.Clamp(settings.m_Aniso, 0, 16);
        float mipBias = float.IsFinite(settings.m_MipBias) ? Math.Clamp(settings.m_MipBias, -16f, 16f) : 0f;
        return (filterMode, wrapU, wrapV, wrapW, aniso, mipBias);
    }

    private static byte[] ConvertRgb24ToRgba32(byte[] data, string name)
    {
        if (data.Length % 3 != 0)
        {
            throw new InvalidDataException($"Invalid RGB24 data on '{name}'.");
        }
        var rgba = new byte[data.Length / 3 * 4];
        for (int source = 0, destination = 0; source < data.Length; source += 3, destination += 4)
        {
            data.AsSpan(source, 3).CopyTo(rgba.AsSpan(destination, 3));
            rgba[destination + 3] = 255;
        }
        return rgba;
    }

    private static void ConvertArgb32ToRgba32InPlace(byte[] data, string name)
    {
        if (data.Length % 4 != 0)
        {
            throw new InvalidDataException($"Invalid ARGB32 data on '{name}'.");
        }
        for (int i = 0; i < data.Length; i += 4)
        {
            (data[i], data[i + 1], data[i + 2], data[i + 3]) = (data[i + 1], data[i + 2], data[i + 3], data[i]);
        }
    }

    private static ShaderPreviewTexture ReadTexture2DArrayUncached(
        Texture2DArray array,
        bool linearColorSpace,
        string? assetCacheKey)
    {
        int width = array.m_Width;
        int height = array.m_Height;
        int slices = array.m_Depth;
        int mips = array.m_MipCount > 0 ? array.m_MipCount : 1;
        int maxMips = width > 0 && height > 0 ? 1 + BitOperations.Log2((uint)Math.Max(width, height)) : 0;

        ResourceReader? dataReader = array.image_data;
        if ((dataReader == null || dataReader.Size <= 0)
            && array.m_StreamData is { size: > 0 } stream
            && !string.IsNullOrEmpty(stream.path)
            && array.assetsFile != null)
        {
            dataReader = new ResourceReader(stream.path, array.assetsFile, stream.offset, stream.size);
        }

        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            slices is <= 0 or > 2048 || mips < 1 || mips > maxMips ||
            dataReader == null || dataReader.Size is <= 0 or > 256 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid Texture2DArray dimensions or mip data for '{array.m_Name}'.");
        }

        TextureFormat unityFormat = array.m_TextureFormat;
        if (unityFormat == default && array.m_Format != 0 &&
            Texture2DArray.TryMapGraphicsFormatToTextureFormat(array.m_Format, out var mappedFormat))
        {
            unityFormat = mappedFormat;
        }
        if (unityFormat == default)
        {
            throw new NotSupportedException($"Unsupported Texture2DArray format ({array.m_Format}) on '{array.m_Name}'.");
        }

        var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) = ClampTextureSettings(array.m_TextureSettings);
        bool isSwitch = array.platform == BuildTarget.Switch;

        if (!isSwitch
            && unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            && TryMapDirectTextureFormat(unityFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out _))
        {
            byte[] data = dataReader.GetData();
            if (unityFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, array.m_Name);
            }
            else if (unityFormat == TextureFormat.ARGB32)
            {
                ConvertArgb32ToRgba32InPlace(data, array.m_Name);
            }

            long expectedTotal = ComputeExpectedTextureBytes(width, height, mips, slices, bytesPerBlock, blockCompressed);
            long expectedMip0Total = ComputeExpectedTextureBytes(width, height, 1, slices, bytesPerBlock, blockCompressed);
            int effectiveMips = mips;
            byte[]? uploadBytes = null;

            if (data.Length == expectedTotal)
            {
                uploadBytes = data;
            }
            else if (mips > 1 && data.Length == expectedMip0Total)
            {
                effectiveMips = 1;
                uploadBytes = data;
            }
            else if (data.Length > expectedTotal && data.Length % slices == 0)
            {
                long sliceStride = data.Length / slices;
                long expectedPerSlice = expectedTotal / slices;
                if (sliceStride >= expectedPerSlice && expectedTotal <= int.MaxValue)
                {
                    uploadBytes = new byte[(int)expectedTotal];
                    for (int s = 0; s < slices; s++)
                    {
                        Buffer.BlockCopy(data, (int)(s * sliceStride), uploadBytes, (int)(s * expectedPerSlice), (int)expectedPerSlice);
                    }
                }
            }

            if (uploadBytes != null)
            {
                bool srgb = linearColorSpace && array.m_ColorSpace == 1 && format is
                    PreviewTextureFormat.Bc1Unorm or PreviewTextureFormat.Bc3Unorm or PreviewTextureFormat.Bc7Unorm or
                    PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, uploadBytes,
                    filterMode, wrapU, aniso, mipBias, ArraySize: slices, Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: srgb,
                    WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        // Fallback CPU decode per slice via Texture2DConverter -> tightly packed RGBA8 Texture2DArray (mip 0).
        long sliceRgbaBytesLong = (long)width * height * 4;
        long totalRgbaBytesLong = sliceRgbaBytesLong * slices;
        if (sliceRgbaBytesLong <= 0 || totalRgbaBytesLong > 256L * 1024 * 1024)
        {
            throw new InvalidDataException($"Decoded Texture2DArray '{array.m_Name}' exceeds the preview texture size limit.");
        }

        byte[] raw = dataReader.GetData();
        if (raw.Length < slices || raw.Length % slices != 0)
        {
            throw new InvalidDataException($"Invalid {slices}-slice Texture2DArray layout on '{array.m_Name}' ({unityFormat}).");
        }

        int sliceRgbaBytes = (int)sliceRgbaBytesLong;
        int rawSliceStride = raw.Length / slices;
        var decoded = new byte[(int)totalRgbaBytesLong];

        for (int slice = 0; slice < slices; slice++)
        {
            var sliceBytes = new byte[rawSliceStride];
            Buffer.BlockCopy(raw, slice * rawSliceStride, sliceBytes, 0, rawSliceStride);
            var sliceTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            sliceTex.m_Name = array.m_Name;
            sliceTex.m_Width = width;
            sliceTex.m_Height = height;
            sliceTex.m_TextureFormat = unityFormat;
            sliceTex.version = array.version ?? [2022, 3, 0];
            sliceTex.platform = array.platform;
            sliceTex.image_data = new ResourceReader(sliceBytes);

            var converter = new Texture2DConverter(sliceTex);
            if (!converter.CanDecode())
            {
                throw new NotSupportedException($"Unsupported preview Texture2DArray format {unityFormat} on '{array.m_Name}'.");
            }
            if (!TryDecodeTexture2D(converter, decoded.AsSpan(slice * sliceRgbaBytes, sliceRgbaBytes), unityFormat, array.m_Name))
            {
                throw new InvalidDataException($"Failed to decode slice {slice} of {unityFormat} Texture2DArray '{array.m_Name}'.");
            }
        }

        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);
        bool decodedSrgb = linearColorSpace && array.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(unityFormat);
        return new ShaderPreviewTexture(width, height, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso, mipBias,
            ArraySize: slices, Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: decodedSrgb,
            WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
    }

    private static ShaderPreviewTexture ReadTexture3DUncached(
        Texture3D volume,
        bool linearColorSpace,
        string? assetCacheKey)
    {
        int width = volume.m_Width;
        int height = volume.m_Height;
        int depth = volume.m_Depth;
        int mips = volume.m_MipCount > 0 ? volume.m_MipCount : 1;
        int maxMips = width > 0 && height > 0 && depth > 0
            ? 1 + BitOperations.Log2((uint)Math.Max(Math.Max(width, height), depth))
            : 0;

        ResourceReader? dataReader = volume.image_data;
        if ((dataReader == null || dataReader.Size <= 0)
            && volume.m_StreamData is { size: > 0 } stream
            && !string.IsNullOrEmpty(stream.path)
            && volume.assetsFile != null)
        {
            dataReader = new ResourceReader(stream.path, volume.assetsFile, stream.offset, stream.size);
        }

        if (width is <= 0 or > 2048 || height is <= 0 or > 2048 || depth is <= 0 or > 2048 ||
            mips < 1 || mips > maxMips ||
            dataReader == null || dataReader.Size is <= 0 or > 256 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid Texture3D dimensions or mip data for '{volume.m_Name}'.");
        }

        TextureFormat unityFormat = volume.m_TextureFormat;
        if (unityFormat == default && volume.m_Format != 0)
        {
            if (Texture2DArray.TryMapGraphicsFormatToTextureFormat(volume.m_Format, out var mappedFormat))
            {
                unityFormat = mappedFormat;
            }
            else if (Enum.IsDefined(typeof(TextureFormat), volume.m_Format))
            {
                unityFormat = (TextureFormat)volume.m_Format;
            }
        }
        if (unityFormat == default)
        {
            throw new NotSupportedException($"Unsupported Texture3D format ({volume.m_Format}) on '{volume.m_Name}'.");
        }

        var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) = ClampTextureSettings(volume.m_TextureSettings);
        bool isSwitch = volume.platform == BuildTarget.Switch;

        if (!isSwitch
            && unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            && TryMapDirectTextureFormat(unityFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out _))
        {
            byte[] data = dataReader.GetData();
            if (unityFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, volume.m_Name);
            }
            else if (unityFormat == TextureFormat.ARGB32)
            {
                ConvertArgb32ToRgba32InPlace(data, volume.m_Name);
            }

            long expectedTotal = ComputeExpectedTexture3DBytes(width, height, depth, mips, bytesPerBlock, blockCompressed);
            long expectedMip0Total = ComputeExpectedTexture3DBytes(width, height, depth, 1, bytesPerBlock, blockCompressed);
            int effectiveMips = mips;
            byte[]? uploadBytes = null;

            if (data.Length == expectedTotal)
            {
                uploadBytes = data;
            }
            else if (mips > 1 && data.Length == expectedMip0Total)
            {
                effectiveMips = 1;
                uploadBytes = data;
            }
            else if (data.Length > expectedTotal && expectedTotal <= int.MaxValue)
            {
                uploadBytes = new byte[(int)expectedTotal];
                Buffer.BlockCopy(data, 0, uploadBytes, 0, (int)expectedTotal);
            }
            else if (mips > 1 && data.Length > expectedMip0Total && expectedMip0Total <= int.MaxValue)
            {
                effectiveMips = 1;
                uploadBytes = new byte[(int)expectedMip0Total];
                Buffer.BlockCopy(data, 0, uploadBytes, 0, (int)expectedMip0Total);
            }

            if (uploadBytes != null)
            {
                bool srgb = linearColorSpace && volume.m_ColorSpace == 1 && format is
                    PreviewTextureFormat.Bc1Unorm or PreviewTextureFormat.Bc3Unorm or PreviewTextureFormat.Bc7Unorm or
                    PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, uploadBytes,
                    filterMode, wrapU, aniso, mipBias, ArraySize: 1, VolumeDepth: depth,
                    Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        // Fallback CPU decode per depth slice (mip 0) via Texture2DConverter -> tightly packed RGBA8 Texture3D.
        long sliceRgbaBytesLong = (long)width * height * 4;
        long totalRgbaBytesLong = sliceRgbaBytesLong * depth;
        if (sliceRgbaBytesLong <= 0 || totalRgbaBytesLong > 256L * 1024 * 1024)
        {
            throw new InvalidDataException($"Decoded Texture3D '{volume.m_Name}' exceeds the preview texture size limit.");
        }

        byte[] raw = dataReader.GetData();
        if (raw.Length < depth || raw.Length % depth != 0)
        {
            throw new InvalidDataException($"Invalid {depth}-slice Texture3D layout on '{volume.m_Name}' ({unityFormat}).");
        }

        int sliceRgbaBytes = (int)sliceRgbaBytesLong;
        int rawSliceStride = raw.Length / depth;
        var decoded = new byte[(int)totalRgbaBytesLong];

        for (int slice = 0; slice < depth; slice++)
        {
            var sliceBytes = new byte[rawSliceStride];
            Buffer.BlockCopy(raw, slice * rawSliceStride, sliceBytes, 0, rawSliceStride);
            var sliceTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            sliceTex.m_Name = volume.m_Name;
            sliceTex.m_Width = width;
            sliceTex.m_Height = height;
            sliceTex.m_TextureFormat = unityFormat;
            sliceTex.version = volume.version ?? [2022, 3, 0];
            sliceTex.platform = volume.platform;
            sliceTex.image_data = new ResourceReader(sliceBytes);

            var converter = new Texture2DConverter(sliceTex);
            if (!converter.CanDecode())
            {
                throw new NotSupportedException($"Unsupported preview Texture3D format {unityFormat} on '{volume.m_Name}'.");
            }
            if (!TryDecodeTexture2D(converter, decoded.AsSpan(slice * sliceRgbaBytes, sliceRgbaBytes), unityFormat, volume.m_Name))
            {
                throw new InvalidDataException($"Failed to decode slice {slice} of {unityFormat} Texture3D '{volume.m_Name}'.");
            }
        }

        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);
        bool decodedSrgb = linearColorSpace && volume.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(unityFormat);
        return new ShaderPreviewTexture(width, height, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso, mipBias,
            ArraySize: 1, VolumeDepth: depth, Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: decodedSrgb,
            WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
    }

    private static long ComputeExpectedTexture3DBytes(int width, int height, int depth, int mips, int bytesPerBlock, bool blockCompressed)
    {
        long total = 0;
        for (int mip = 0; mip < mips; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            int d = Math.Max(1, depth >> mip);
            long cols = blockCompressed ? (w + 3) / 4 : w;
            long rows = blockCompressed ? (h + 3) / 4 : h;
            total += cols * rows * bytesPerBlock * d;
        }
        return total;
    }

    private static bool TryMapDirectTextureFormat(
        TextureFormat unityFormat,
        out PreviewTextureFormat format,
        out int bytesPerBlock,
        out bool blockCompressed,
        out bool allowFallbackOnSizeMismatch)
    {
        allowFallbackOnSizeMismatch = false;
        switch (unityFormat)
        {
            case TextureFormat.DXT1 or TextureFormat.DXT1Crunched:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc1Unorm, 8, true);
                return true;
            case TextureFormat.DXT5 or TextureFormat.DXT5Crunched:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc3Unorm, 16, true);
                return true;
            case TextureFormat.BC4:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc4Unorm, 8, true);
                return true;
            case TextureFormat.BC5:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc5Unorm, 16, true);
                return true;
            case TextureFormat.BC6H:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc6hUf16, 16, true);
                return true;
            case TextureFormat.BC7:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc7Unorm, 16, true);
                return true;
            case TextureFormat.Alpha8:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.A8Unorm, 1, false);
                return true;
            case TextureFormat.RGB565:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.B5G6R5Unorm, 2, false);
                return true;
            case TextureFormat.ARGB4444:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.B4G4R4A4Unorm, 2, false);
                return true;
            case TextureFormat.BGRA32:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bgra8Unorm, 4, false);
                return true;
            case TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.RGB24:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Rgba8Unorm, 4, false);
                return true;
            // Native uncompressed single/dual/HDR float formats supported directly by D3D11, OpenGL, and Vulkan.
            case TextureFormat.R8:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R8Unorm, 1, false, true);
                return true;
            case TextureFormat.R16:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R16Unorm, 2, false, true);
                return true;
            case TextureFormat.RG16:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rg8Unorm, 2, false, true);
                return true;
            case TextureFormat.RHalf:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R16Float, 2, false, true);
                return true;
            case TextureFormat.RGHalf:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rg16Float, 4, false, true);
                return true;
            case TextureFormat.RGBAHalf:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rgba16Float, 8, false, true);
                return true;
            case TextureFormat.RFloat:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R32Float, 4, false, true);
                return true;
            case TextureFormat.RGBAFloat:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rgba32Float, 16, false, true);
                return true;
            default:
                format = default;
                bytesPerBlock = 0;
                blockCompressed = false;
                return false;
        }
    }

    private static long ComputeExpectedTextureBytes(int width, int height, int mips, int faces, int bytesPerBlock, bool blockCompressed)
    {
        long perFace = 0;
        for (int mip = 0; mip < mips; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            long cols = blockCompressed ? (w + 3) / 4 : w;
            long rows = blockCompressed ? (h + 3) / 4 : h;
            perFace += cols * rows * bytesPerBlock;
        }
        return perFace * faces;
    }

    private static ShaderPreviewTexture DecodeFallbackTextureToRgba8(
        Texture2D texture,
        int width,
        int height,
        int faces,
        ShaderPreviewTextureDimension dimension,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        bool linearColorSpace,
        string? assetCacheKey)
    {
        long faceRgbaBytesLong = (long)width * height * 4;
        long totalRgbaBytesLong = faceRgbaBytesLong * faces;
        if (faceRgbaBytesLong <= 0 || totalRgbaBytesLong > 128L * 1024 * 1024)
        {
            throw new InvalidDataException($"Decoded texture '{texture.m_Name}' exceeds the preview texture size limit.");
        }

        int faceRgbaBytes = (int)faceRgbaBytesLong;
        var decoded = new byte[(int)totalRgbaBytesLong];

        if (faces == 1)
        {
            var converter = new Texture2DConverter(texture);
            if (!converter.CanDecode())
            {
                throw new NotSupportedException($"Unsupported preview texture format {texture.m_TextureFormat} on '{texture.m_Name}'.");
            }
            if (!TryDecodeTexture2D(converter, decoded, texture.m_TextureFormat, texture.m_Name))
            {
                throw new InvalidDataException($"Failed to decode {texture.m_TextureFormat} texture '{texture.m_Name}'.");
            }
        }
        else
        {
            byte[] raw = texture.image_data.GetData();
            if (raw.Length < faces || raw.Length % faces != 0)
            {
                throw new InvalidDataException($"Invalid {faces}-face texture layout on '{texture.m_Name}' ({texture.m_TextureFormat}).");
            }
            int faceStride = raw.Length / faces;
            for (int face = 0; face < faces; face++)
            {
                var faceSlice = new byte[faceStride];
                Buffer.BlockCopy(raw, face * faceStride, faceSlice, 0, faceStride);
                var faceTexture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                faceTexture.m_Name = texture.m_Name;
                faceTexture.m_Width = width;
                faceTexture.m_Height = height;
                faceTexture.m_TextureFormat = texture.m_TextureFormat;
                faceTexture.version = texture.version ?? [2022, 3, 0];
                faceTexture.platform = texture.platform;
                faceTexture.m_PlatformBlob = texture.m_PlatformBlob;
                faceTexture.image_data = new ResourceReader(faceSlice);

                var converter = new Texture2DConverter(faceTexture);
                if (!converter.CanDecode())
                {
                    throw new NotSupportedException($"Unsupported preview cubemap format {texture.m_TextureFormat} on '{texture.m_Name}'.");
                }
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(face * faceRgbaBytes, faceRgbaBytes), texture.m_TextureFormat, texture.m_Name))
                {
                    throw new InvalidDataException($"Failed to decode face {face} of {texture.m_TextureFormat} cubemap '{texture.m_Name}'.");
                }
            }
        }

        // Texture2DConverter outputs BGRA32 in Unity's native bottom-up row layout (no Y-flip);
        // swizzle in-place to RGBA8 to match PreviewTextureFormat.Rgba8Unorm.
        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);

        bool srgb = linearColorSpace && texture.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(texture.m_TextureFormat);
        return new ShaderPreviewTexture(width, height, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso,
            mipBias, faces, Dimension: dimension, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
    }

    private static bool TryDecodeTexture2D(Texture2DConverter converter, Span<byte> destination, TextureFormat format, string name)
    {
        try
        {
            return converter.DecodeTexture2D(destination);
        }
        catch (DllNotFoundException ex)
        {
            throw new NotSupportedException($"Native texture decoder is unavailable for {format} on '{name}'.", ex);
        }
        catch (TypeInitializationException ex) when (ex.InnerException is DllNotFoundException)
        {
            throw new NotSupportedException($"Native texture decoder is unavailable for {format} on '{name}'.", ex);
        }
    }

    private static bool IsLinearOnlyTextureFormat(TextureFormat format) => format is
        TextureFormat.R8 or TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RG32 or
        TextureFormat.RHalf or TextureFormat.RGHalf or TextureFormat.RGBAHalf or
        TextureFormat.RFloat or TextureFormat.RGFloat or TextureFormat.RGBFloat or TextureFormat.RGBAFloat or
        TextureFormat.ARGBFloat or TextureFormat.RGB9e5Float or
        TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED or
        TextureFormat.ASTC_HDR_4x4 or TextureFormat.ASTC_HDR_5x5 or TextureFormat.ASTC_HDR_6x6 or
        TextureFormat.ASTC_HDR_8x8 or TextureFormat.ASTC_HDR_10x10 or TextureFormat.ASTC_HDR_12x12;

    private static byte[] UnpackCrunchedMips(string name, byte[] data, int width, int height, int mips, int bytesPerBlock)
    {
        var mipLengths = new int[mips];
        for (int level = 0; level < mips; level++)
        {
            int columns = (Math.Max(1, width >> level) + 3) / 4;
            int rows = (Math.Max(1, height >> level) + 3) / 4;
            mipLengths[level] = checked(columns * rows * bytesPerBlock);
        }
        int total = mipLengths.Sum();
        if (total > 128 * 1024 * 1024)
        {
            throw new InvalidDataException($"Crunch texture '{name}' exceeds the preview texture size limit.");
        }
        var result = new byte[total];
        int offset = 0;
        for (int level = 0; level < mipLengths.Length; level++)
        {
            byte[]? mip = TextureDecoder.UnpackCrunchMip(data, (uint)level);
            if (mip == null || mip.Length != mipLengths[level])
            {
                throw new InvalidDataException($"Could not unpack Crunch texture '{name}' at mip {level}.");
            }
            mip.CopyTo(result, offset);
            offset += mip.Length;
        }
        return result;
    }

    internal static byte[] BindConstants(ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int size, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        BindConstants(scene, draw, buffer, view, projection, eye, size, size, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    internal static byte[] BindConstants(ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter)
    {
        var data = new byte[(buffer.Size + 15) & ~15];
        BindConstantsInto(data, scene, draw, buffer, view, projection, eye, width, height, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);
        return data;
    }

    internal static void BindConstantsInto(Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int size, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        BindConstantsInto(destination, scene, draw, buffer, view, projection, eye, size, size, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    private static readonly ConcurrentDictionary<string, (string CanonicalName, bool IsElement0, bool WasUnwrapped)> InstancedNameCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> SuffixStripCache = new(StringComparer.Ordinal);
    private static readonly string[] VertexLightUniforms = ["unity_LightColor", "unity_LightPosition", "unity_LightAtten", "unity_SpotDirection"];

    private static string StripSuffixCached(string name, int suffixLength)
    {
        if (SuffixStripCache.TryGetValue(name, out string? cached))
        {
            return cached;
        }
        string stripped = name[..^suffixLength];
        if (SuffixStripCache.Count < 8192)
        {
            SuffixStripCache.TryAdd(name, stripped);
        }
        return stripped;
    }

    internal static bool TryUnwrapInstancedParameterName(string name, out string canonicalName, out bool isElement0)
    {
        ReadOnlySpan<char> span = name.AsSpan();
        int lastDot = span.LastIndexOf('.');
        bool hasArraySuffix = span.Length > 5 && span.EndsWith("Array", StringComparison.Ordinal);
        if (lastDot < 0 && !hasArraySuffix)
        {
            canonicalName = name;
            isElement0 = true;
            return false;
        }

        if (InstancedNameCache.TryGetValue(name, out var cached))
        {
            canonicalName = cached.CanonicalName;
            isElement0 = cached.IsElement0;
            return cached.WasUnwrapped;
        }

        isElement0 = true;
        bool unwrapped = false;
        if (lastDot >= 0 && lastDot < span.Length - 1)
        {
            ReadOnlySpan<char> prefix = span[..lastDot];
            int cursor = 0;
            while (cursor < prefix.Length)
            {
                int open = prefix[cursor..].IndexOf('[');
                if (open < 0)
                {
                    break;
                }
                open += cursor;
                int close = prefix[(open + 1)..].IndexOf(']');
                if (close < 0)
                {
                    break;
                }
                close += open + 1;
                if (int.TryParse(prefix.Slice(open + 1, close - open - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx) && idx != 0)
                {
                    isElement0 = false;
                }
                cursor = close + 1;
            }
            span = span[(lastDot + 1)..];
            unwrapped = true;
        }

        bool result;
        if (span.Length > 5 && span.EndsWith("Array", StringComparison.Ordinal)
            && (span[0] == '_' || span.StartsWith("unity_", StringComparison.Ordinal)))
        {
            canonicalName = span[..^5].ToString();
            result = true;
        }
        else
        {
            canonicalName = unwrapped ? span.ToString() : name;
            result = unwrapped;
        }

        if (InstancedNameCache.Count < 8192)
        {
            InstancedNameCache.TryAdd(name, (canonicalName, isElement0, result));
        }
        return result;
    }

    private interface IConstantValueResolver
    {
        NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element);
        NumericsVector4 ResolveVector(string name, int arraySize, int element);
    }

    private readonly struct ComputeConstantResolver(ShaderPreviewProgramOperation operation) : IConstantValueResolver
    {
        public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element) => throw MissingValue(name);
        public NumericsVector4 ResolveVector(string name, int arraySize, int element) =>
            operation.TryGetVector(name, arraySize, element, out var value) ? value : throw MissingValue(name);
    }

    private readonly struct DrawConstantResolver : IConstantValueResolver
    {
        private readonly ShaderPreviewScene _scene;
        private readonly ShaderPreviewDraw _draw;
        private readonly ShaderPreviewBuffer _buffer;
        private readonly NumericsMatrix4x4 _view;
        private readonly NumericsMatrix4x4 _projection;
        private readonly NumericsVector3 _eye;
        private readonly int _safeWidth;
        private readonly int _safeHeight;
        private readonly IReadOnlySet<string> _captures;
        private readonly float _time;
        private readonly float _deltaTime;
        private readonly BuiltInLightingPreview? _lighting;
        private readonly IReadOnlyDictionary<string, ShaderPreviewTexture>? _cameraTextures;
        private readonly MotionPreviewFrame? _motion;
        private readonly NumericsMatrix4x4? _billboardTransform;
        private readonly ShaderPreviewLight _light;
        private readonly bool _volumetric;
        private readonly IRenderPipelineProvider? _provider;
        private readonly bool _allowSoft;
        private readonly bool _isForwardBase;
        private readonly bool _isLinear;
        private readonly PipelineUniformContext _uniformCtx;

        public DrawConstantResolver(
            ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
            NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye,
            int safeWidth, int safeHeight, IReadOnlySet<string> captures,
            float time, float deltaTime, BuiltInLightingPreview? lighting,
            IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
            MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform,
            IRenderPipelineProvider? provider, bool allowSoft)
        {
            _scene = scene;
            _draw = draw;
            _buffer = buffer;
            _view = view;
            _projection = projection;
            _eye = eye;
            _safeWidth = safeWidth;
            _safeHeight = safeHeight;
            _captures = captures;
            _time = time;
            _deltaTime = deltaTime;
            _lighting = lighting;
            _cameraTextures = cameraTextures;
            _motion = motion;
            _billboardTransform = billboardTransform;
            _light = draw.Light;
            _volumetric = scene.ImageEffect == ImageEffectPass.VolumetricCamera;
            _provider = provider;
            _allowSoft = allowSoft;
            _isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
            _isLinear = scene.LinearColorSpace || scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            _uniformCtx = new PipelineUniformContext(scene, draw, view, projection, eye, safeWidth, time, deltaTime,
                lighting, motion, billboardTransform, safeHeight);
        }

        public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element)
        {
            bool wasUnwrapped = TryUnwrapInstancedParameterName(name, out string canonicalName, out bool isStructElement0);
            bool isElement0 = element == 0 && isStructElement0;
            if (isElement0 && _draw.Matrices?.TryGetValue(name, out var matrixValue) == true)
            {
                return matrixValue;
            }
            if (isElement0 && (wasUnwrapped || arraySize > 1) && _draw.Matrices?.TryGetValue(canonicalName, out var instancedMatrix) == true)
            {
                return instancedMatrix;
            }
            if (_provider == null && _scene.UniversalPipeline)
            {
                if ((arraySize != 1 || wasUnwrapped) && !isElement0)
                {
                    return NumericsMatrix4x4.Identity;
                }
                return ResolveUniversalMatrix(wasUnwrapped ? canonicalName : name, arraySize, _view, _projection);
            }
            if (arraySize != 1 || wasUnwrapped)
            {
                if (canonicalName is "_Object2World" or "_World2Object" or "unity_ObjectToWorld" or "unity_WorldToObject")
                {
                    return NumericsMatrix4x4.Identity;
                }
                if (canonicalName is "glstate_matrix_mvp" or "unity_MatrixMVP")
                {
                    return isElement0 ? _view * _projection : NumericsMatrix4x4.Identity;
                }
                if (canonicalName is "glstate_matrix_modelview0" or "unity_MatrixMV")
                {
                    return isElement0 ? _view : NumericsMatrix4x4.Identity;
                }
                if (canonicalName is "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV")
                {
                    return isElement0 ? NumericsMatrix4x4.Transpose(Inverse(_view)) : NumericsMatrix4x4.Identity;
                }
                if (name == "unity_WorldToShadow" && arraySize == 4 && _scene.LightingPass == BuiltInLightingPass.CollectShadows)
                {
                    // Only cascade zero is active in the preview.
                    return element == 0 ? _lighting!.WorldToShadow : default;
                }
                if (_volumetric && name == "hxVolumeMatrixOld" && arraySize == 10)
                {
                    // The directional preview has no local density volumes.
                    return default;
                }
                if (_provider != null && _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var providerArrayMatrix))
                {
                    return providerArrayMatrix;
                }
                if (_allowSoft)
                {
                    return SoftUniformDefaults.ResolveMatrix(name, _uniformCtx);
                }
                if (IsUnsetCustomHdrpGlobal(_buffer.Name, name, _provider))
                {
                    return default;
                }
                throw MissingValue(name);
            }
            if (_provider != null && _provider.Kind != RenderPipelineKind.BuiltIn &&
                _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var srpMatrix))
            {
                return srpMatrix;
            }
            NumericsMatrix4x4? builtInMatrix = name switch
            {
                "glstate_matrix_mvp" or "unity_MatrixVP" when _billboardTransform.HasValue => _billboardTransform.Value,
                "unity_MatrixVP" when _scene.SerializedShader &&
                    (_draw.Geometry ?? _scene.Geometry) is ShaderPreviewGeometry.ScreenQuad or ShaderPreviewGeometry.UiElements =>
                    NumericsMatrix4x4.Identity,
                "glstate_matrix_mvp" when (_draw.Geometry ?? _scene.Geometry) == ShaderPreviewGeometry.ScreenQuad => NumericsMatrix4x4.Identity,
                "glstate_matrix_mvp" when _motion is { } frame => frame.Model * _view * _projection,
                "glstate_matrix_mvp" or "unity_MatrixMVP" or "unity_MatrixVP" => _view * _projection,
                "glstate_matrix_modelview0" or "unity_MatrixV" or "unity_MatrixMV" => _view,
                "glstate_matrix_projection" or "unity_MatrixP" => _projection,
                "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV" => NumericsMatrix4x4.Transpose(Inverse(_view)),
                "_CameraToWorld" or "unity_CameraToWorld" when _lighting != null => NumericsMatrix4x4.CreateScale(1, 1, -1) * Inverse(_view),
                "unity_MatrixInvV" or "_CameraToWorld" => Inverse(_view),
                "_WorldToCamera" or "unity_WorldToCamera" when _lighting != null => _view * NumericsMatrix4x4.CreateScale(1, 1, -1),
                "unity_CameraProjection" when _lighting != null => BuiltInLightingPreview.DepthProjection(_projection, _scene.SerializedShader),
                "_WorldToCameraMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => _view,
                "_CameraToWorldMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => Inverse(_view),
                "_ProjectToPixelMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => ScreenSpaceReflectionPreview.ProjectToPixel(_projection, RenderSize),
                "_ViewMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name => _view,
                "_InverseViewMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name => Inverse(_view),
                "_InverseProjectionMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name =>
                    Inverse(BuiltInLightingPreview.DepthProjection(_projection, reversedDepth: true)),
                "InverseProjectionMatrix" when _volumetric =>
                    Inverse(BuiltInLightingPreview.DepthProjection(_projection, reversedDepth: true)),
                "hxCameraToWorld" when _volumetric => NumericsMatrix4x4.CreateScale(1, 1, -1) * Inverse(_view),
                "VolumetricMVP" when _volumetric => NumericsMatrix4x4.Identity,
                "_ScreenSpaceProjectionMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name =>
                    ScreenSpaceReflectionPreview.ProjectToPixel(BuiltInLightingPreview.DepthProjection(_projection, reversedDepth: true), _safeWidth),
                "_NonJitteredVP" when _scene.SerializedShader && _motion.HasValue => _view * _projection,
                "_PreviousVP" when _scene.SerializedShader && _motion is { } frame => frame.PreviousModelViewProjection,
                "_FrustumCornersWS" when _scene.ImageEffect == ImageEffectPass.GlobalFog => FrustumCorners(_view, _projection),
                "_AM_MATRIX_CURR_REPROJ" when _motion is { } frame => frame.Reprojection,
                "_AM_MATRIX_PREV_MVP" when _motion is { } frame => frame.PreviousModelViewProjection,
                "_AM_WORLD_TO_LOCAL_MATRIX" when _scene.ImageEffect == ImageEffectPass.SkinDeformation => NumericsMatrix4x4.Identity,
                "unity_CameraInvProjection" when _lighting != null => Inverse(BuiltInLightingPreview.DepthProjection(_projection, _scene.SerializedShader)),
                "unity_World2Shadow0" when _scene.LightingPass == BuiltInLightingPass.CollectShadows => _lighting!.WorldToShadow,
                "unity_World2Shadow1" or "unity_World2Shadow2" or "unity_World2Shadow3"
                    when _scene.LightingPass == BuiltInLightingPass.CollectShadows => default,
                "unity_ProbeVolumeWorldToObject" => NumericsMatrix4x4.Identity,
                "_EnvMatrix" when _scene.Geometry == ShaderPreviewGeometry.Text && _scene.Values.TryGetValue("_EnvMatrixRotation", out var rotation) =>
                    TextMeshProShaderPreview.EnvironmentMatrix(rotation),
                "_GUIClipTextureMatrix" or "unity_GUIClipTextureMatrix" =>
                    NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1) * NumericsMatrix4x4.CreateTranslation(0.5f, 0.5f, 0),
                "_TerrainEngineBendTree" => NumericsMatrix4x4.CreateRotationZ(0.08f * MathF.Sin(_time)),
                "unity_BillboardToWorld" or "unity_WorldToBillboard" => NumericsMatrix4x4.Identity,
                "_Object2World" or "_World2Object" or "unity_ObjectToWorld" or "unity_WorldToObject" => NumericsMatrix4x4.Identity,
                _ => null
            };
            if (builtInMatrix.HasValue)
            {
                return builtInMatrix.Value;
            }
            if (_provider != null && _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var fallbackMatrix))
            {
                return fallbackMatrix;
            }
            if (_allowSoft)
            {
                return SoftUniformDefaults.ResolveMatrix(name, _uniformCtx);
            }
            if (IsUnsetCustomHdrpGlobal(_buffer.Name, name, _provider))
            {
                return default;
            }
            throw MissingValue(name);
        }

        public NumericsVector4 ResolveVector(string name, int arraySize, int element)
        {
            if (_draw.TryGetVector(name, arraySize, element, out var perDraw))
            {
                return perDraw;
            }
            if (name is "unity_InstanceID" or "unity_BaseInstanceID")
            {
                return NumericsVector4.Zero;
            }
            if (name == "unity_InstanceCount")
            {
                return NumericsVector4.UnitX;
            }
            bool wasUnwrapped = TryUnwrapInstancedParameterName(name, out string canonicalName, out _);
            if (wasUnwrapped && !ReferenceEquals(canonicalName, name))
            {
                if (_draw.TryGetVector(canonicalName, 1, 0, out var instPerDraw))
                {
                    return instPerDraw;
                }
                if (_scene.Values.TryGetValue(canonicalName, out var instSceneValue))
                {
                    return instSceneValue;
                }
                return ResolveVector(canonicalName, 1, 0);
            }
            if (_provider == null && _scene.UniversalPipeline)
            {
                if (arraySize != 1)
                {
                    return NumericsVector4.Zero;
                }
                if (_scene.Values.TryGetValue(name, out var universalProperty))
                {
                    return universalProperty;
                }
                if (ResolveUniversalVector(name, _scene, _draw, _light, _view, _safeWidth, _safeHeight, _time) is { } universal)
                {
                    return universal;
                }
            }
            if (TryVertexLight(name, arraySize, element, _scene.Lights, _view, _isForwardBase, out var vertexLight) ||
                TryTerrainImposterLight(name, arraySize, element, _scene.Lights, out vertexLight))
            {
                return vertexLight;
            }
            if (arraySize != 1)
            {
                if (TryResolveBuiltInFoliageOrBillboardGlobal(name, _time, out var foliageArrayVector))
                {
                    return foliageArrayVector;
                }
                if (_provider != null && _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var providerArrayVector))
                {
                    return providerArrayVector;
                }
                if (_draw.TryGetVector(canonicalName, 1, 0, out var instArrayDraw))
                {
                    return instArrayDraw;
                }
                if (_scene.Values.TryGetValue(canonicalName, out var instArrayValue))
                {
                    return instArrayValue;
                }
                if (canonicalName is "unity_WorldTransformParams" or "unity_LightmapST" or "unity_DynamicLightmapST"
                    or "unity_RenderingLayer" or "unity_SpecCube0_HDR" or "unity_SpecCube0_BoxMin" or "unity_SpecCube0_BoxMax"
                    or "unity_SpecCube0_ProbePosition" or "unity_SpecCube0_Rotation"
                    or "unity_SHAr" or "unity_SHAg" or "unity_SHAb" or "unity_SHBr" or "unity_SHBg" or "unity_SHBb" or "unity_SHC"
                    or "unity_ProbesOcclusion" or "unity_OcclusionMaskSelector" or "unity_LightData" or "unity_LODFade")
                {
                    return ResolveVector(canonicalName, 1, 0);
                }
                if (_allowSoft)
                {
                    return SoftUniformDefaults.ResolveVector(name, _uniformCtx);
                }
                if (IsUnsetCustomHdrpGlobal(_buffer.Name, name, _provider))
                {
                    return default;
                }
                throw MissingValue(name);
            }
            if (_scene.NoiseSettings is { } noise && name is "_GrainOffsetScale" or "_ScratchOffsetScale" or "_Intensity")
            {
                return noise.GetValue(name, _time, _safeWidth, _scene.Textures);
            }
            if (_scene.Values.TryGetValue(name, out var property))
            {
                return property;
            }
            if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            {
                string slot = StripSuffixCached(name, "_TexelSize".Length);
                string textureName = _draw.TextureSource(slot);
                if (_draw.Inputs?.TryGetValue(slot, out var target) == true)
                {
                    return new NumericsVector4(1f / target.Size, 1f / target.Height, target.Size, target.Height);
                }
                if (_captures.Contains(textureName))
                {
                    return new NumericsVector4(1f / _safeWidth, 1f / _safeHeight, _safeWidth, _safeHeight);
                }
                var resources = _scene.CameraTextures.Contains(textureName) || ImageEffectPreview.ProvidesTexture(_scene.ImageEffect, textureName)
                    ? _cameraTextures : _scene.Textures;
                if (resources != null && resources.TryGetValue(textureName, out var texture))
                {
                    return new NumericsVector4(1f / texture.Width, 1f / texture.Height, texture.Width, texture.Height);
                }
            }
            if (name.EndsWith("_ST", StringComparison.Ordinal))
            {
                string baseName = StripSuffixCached(name, 3);
                if (_scene.CameraTextures.Contains(baseName) || _scene.Textures.ContainsKey(baseName) || _captures.Contains(baseName))
                {
                    // Targets or pipeline-provided textures without explicit material tiling default to identity UVs.
                    return new NumericsVector4(1, 1, 0, 0);
                }
            }
            if (name.EndsWith("_HDR", StringComparison.Ordinal))
            {
                string baseName = StripSuffixCached(name, 4);
                if (_scene.Textures.ContainsKey(baseName))
                {
                    // The preview samples unencoded LDR color or linear BC6H.
                    return new NumericsVector4(1, 1, 0, 0);
                }
            }
            if (_provider != null && _provider.Kind != RenderPipelineKind.BuiltIn &&
                _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var srpVector))
            {
                return srpVector;
            }
            float near = ShaderPreviewCamera.Near, far = ShaderPreviewCamera.Far;
            const float detailDistanceSquared = 100 * 100;
            NumericsVector4? builtInVector = name switch
            {
                "_WorldSpaceCameraPos" => new NumericsVector4(_eye, 1),
                "CameraFoward" when _volumetric => new NumericsVector4(-_view.M13, -_view.M23, -_view.M33, 0),
                "_CameraWS" when _scene.ImageEffect == ImageEffectPass.GlobalFog => new NumericsVector4(_eye, 1),
                "_HeightParams" when _scene.ImageEffect == ImageEffectPass.GlobalFog =>
                    new NumericsVector4(1, _eye.Y - 1, _eye.Y <= 1 ? 1 : 0, 1),
                "_SunPosition" when _scene.ImageEffect == ImageEffectPass.SunShafts => ImageEffectPreview.SunPosition(_view, _projection, _time),
                "_SunColor" when _scene.ImageEffect == ImageEffectPass.SunShafts => ImageEffectPreview.SunPosition(_view, _projection, _time).Z >= 0
                    ? new NumericsVector4(1.15f) : NumericsVector4.Zero,
                "_CurveParams" when _scene.ImageEffect == ImageEffectPass.DepthOfField => ImageEffectPreview.DepthOfFieldCurve(_view),
                "_Screen" when _draw.PointPass == ShaderPreviewPointPass.Draw => new NumericsVector4(1f / _safeWidth, 1f / _safeHeight, 2, 0),
                "_AM_OBJECT_ID" when _motion.HasValue => new NumericsVector4(1f / 255, 0, 0, 0),
                "_AM_MOTION_SCALE" when _motion is { } frame => new NumericsVector4(frame.Scale, 0, 0, 0),
                "_AM_MIN_VELOCITY" when _motion.HasValue => new NumericsVector4(MotionPreview.MinVelocity, 0, 0, 0),
                "_AM_MAX_VELOCITY" when _motion.HasValue => new NumericsVector4(MotionPreview.MaxVelocity, 0, 0, 0),
                "_AM_RCP_TOTAL_VELOCITY" when _motion.HasValue => new NumericsVector4(1f / (MotionPreview.MaxVelocity - MotionPreview.MinVelocity), 0, 0, 0),
                "_AM_BONE_TEXEL_SIZE" when _scene.ImageEffect == ImageEffectPass.SkinDeformation => BoneTexelSize(),
                "_AM_BONE_TEXEL_HALFSIZE" when _scene.ImageEffect == ImageEffectPass.SkinDeformation => BoneTexelSize() * 0.5f,
                "_ScreenParams" => new NumericsVector4(_safeWidth, _draw.Output?.Height ?? _safeHeight, 1f + 1f / _safeWidth,
                    1f + 1f / (_draw.Output?.Height ?? _safeHeight)),
                "_ClipRange" or "_ClipRange0" or "_ClipRange1" or "_ClipRange2" or "_ClipRange3" => new NumericsVector4(0, 0, 1, 1),
                "_ClipArgs0" or "_ClipArgs1" or "_ClipArgs2" or "_ClipArgs3" => new NumericsVector4(16, 16, 0, 1),
                "_ClipSharpness" => new NumericsVector4(16, 16, 0, 0),
                "_ClipRect" => TextMeshProShaderPreview.DefaultUnclippedRect,
                "_UIMaskSoftnessX" or "_UIMaskSoftnessY" or "_UIVertexColorAlwaysGammaSpace" => NumericsVector4.Zero,
                "_TextureSampleAdd" => _scene.Textures.TryGetValue("_MainTex", out var main) && main.Format == PreviewTextureFormat.A8Unorm
                    ? new NumericsVector4(1, 1, 1, 0) : NumericsVector4.Zero,
                "_UndoOutputSRGB" when _scene.ImageEffect == ImageEffectPass.RenderTargetDisplay => NumericsVector4.Zero,
                "_Phase" when _scene.ImageEffect == ImageEffectPass.PostProcessingGrain =>
                    new NumericsVector4(_scene.ShaderName == PostProcessingV2Preview.GrainBaker ? _time % 10 : _time / 20f),
                // BOHColorCorrection sets (1 / gamma, contrast, color-blind shift, brightness).
                "_BOHUserSettingsColors" when _scene.SerializedShader => new NumericsVector4(1, 1, 0, 1),
                "_ProjInfo" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => ScreenSpaceReflectionPreview.ProjectionInfo(_projection, RenderSize),
                "_PixelsPerMeterAtOneMeter" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection =>
                    new NumericsVector4(-RenderSize * _projection.M22 / 2f),
                "_Level" when _scene.ShaderName == "Hidden/CubeBlend" => NumericsVector4.Zero,
                "_BoxMin" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(-1.0102f, -1.0102f, -1.0102f, 0),
                "_BoxMax" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(1.0102f, 1.0102f, 1.0102f, 0),
                "_Color" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(0.5f, 0.6f, 0.7f, 1),
                "_Visibility" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(5, 0, 0, 0),
                "_WaveScale4" => WaveScale(),
                "_WaveOffset" => WaveOffset(),
                "_HalfOverCutoff" => new NumericsVector4(0.5f / MathF.Max(_scene.Values.TryGetValue("_Cutoff", out var cutoffVal) ? cutoffVal.X : 0.5f, 1e-4f)),
                "_Wind" => new NumericsVector4(0.09f, 0, 0.04f, 0.4f),
                "_SquashAmount" => NumericsVector4.One,
                "_SquashPlaneNormal" => new NumericsVector4(0, 1, 0, 0),
                "_TreeInstanceColor" or "_TreeInstanceScale" or "_WavingTint" => NumericsVector4.One,
                "_TranslucencyColor" or "_VertexLitTranslucencyColor" => new NumericsVector4(0.7f, 0.8f, 0.65f, 1),
                "_TranslucencyViewDependency" => new NumericsVector4(0.7f, 0, 0, 0),
                "_CameraPosition" => new NumericsVector4(_eye, 1f / detailDistanceSquared),
                "_CameraRight" or "_TreeBillboardCameraRight" => new NumericsVector4(_view.M11, _view.M21, _view.M31, 0),
                "_CameraUp" or "_TreeBillboardCameraUp" => new NumericsVector4(_view.M12, _view.M22, _view.M32, 0),
                "_TreeBillboardCameraFront" => new NumericsVector4(_view.M13, _view.M23, _view.M33, 0),
                "_TreeBillboardCameraPos" => new NumericsVector4(_eye, MathF.Abs(_view.M23)),
                "_TreeBillboardDistances" => new NumericsVector4(detailDistanceSquared, 0, 0, 0),
                "_WaveAndDistance" => new NumericsVector4(_time * 0.45f, 1, 0.22f, detailDistanceSquared),
                "_ProjectionParams" => new NumericsVector4(_lighting != null ? -1 : 1, near, far, 1f / far),
                "_ZBufferParams" => BuiltInLightingPreview.DepthParameters(_scene.SerializedShader),
                "unity_OrthoParams" when _lighting != null => PipelineUniformContext.OrthographicParameters(_projection),
                "unity_LightmapFade" or "unity_ShadowFadeCenterAndType" when _lighting != null => NumericsVector4.Zero,
                "_LightSplitsNear" when _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows => new(near, far, far, far),
                "_LightSplitsFar" when _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows => new(far, 0, 0, 0),
                "_LightShadowData" when _lighting != null => new NumericsVector4(0.25f, 0, 0.25f, -3),
                "_LightAsQuad" when _lighting != null => new NumericsVector4(1, 0, 0, 0),
                "_LightDir" when _lighting != null => new NumericsVector4(-_light.Direction, 0),
                "_LightColor" when _lighting != null => new NumericsVector4(_light.Color, 1),
                "_Time" => new NumericsVector4(_time / 20, _time, _time * 2, _time * 3),
                // The editor-panning offset is zero during playback. Player time comes from _Time.
                "_TimeEditor" when _scene.SerializedShader => NumericsVector4.Zero,
                "_SinTime" => new NumericsVector4(MathF.Sin(_time / 8), MathF.Sin(_time / 4), MathF.Sin(_time / 2), MathF.Sin(_time)),
                "_CosTime" => new NumericsVector4(MathF.Cos(_time / 8), MathF.Cos(_time / 4), MathF.Cos(_time / 2), MathF.Cos(_time)),
                "unity_DeltaTime" => _deltaTime > 0 ? new NumericsVector4(_deltaTime, 1 / _deltaTime, _deltaTime, 1 / _deltaTime) : NumericsVector4.Zero,
                "_WorldSpaceLightPos0" => new NumericsVector4(_light.Direction, 0),
                "_LightColor0" => new NumericsVector4(_light.Color, 1),
                "unity_ColorSpaceLuminance" => _isLinear
                    ? new NumericsVector4(0.2126729f, 0.7151522f, 0.0721750f, 0f)
                    : new NumericsVector4(0.22f, 0.707f, 0.071f, 0f),
                "unity_ColorSpaceDielectricSpec" => _isLinear
                    ? new NumericsVector4(0.04f, 0.04f, 0.04f, 0.96f)
                    : new NumericsVector4(0.2209163f, 0.2209163f, 0.2209163f, 0.7790837f),
                "unity_ColorSpaceDouble" => _isLinear
                    ? new NumericsVector4(4.5947938f, 4.5947938f, 4.5947938f, 2.0f)
                    : new NumericsVector4(2f),
                "unity_ColorSpaceGrey" => _isLinear
                    ? new NumericsVector4(0.214041144f, 0.214041144f, 0.214041144f, 0.5f)
                    : new NumericsVector4(0.5f, 0.5f, 0.5f, 0.5f),
                "unity_WorldTransformParams" => new NumericsVector4(0f, 0f, 0f, UrpRenderPipelineProvider.ComputeWorldTransformSign(_draw.Matrices)),
                "unity_FogParams" => new NumericsVector4(0f, 0f, 0f, 1f),
                "unity_SHAr" => _isLinear
                    ? UrpRenderPipelineProvider.ComputeHemisphereSh(_scene.AmbientLinear, _light).ShAr
                    : new NumericsVector4(0, 0, 0, _scene.AmbientLinear.X),
                "unity_SHAg" => _isLinear
                    ? UrpRenderPipelineProvider.ComputeHemisphereSh(_scene.AmbientLinear, _light).ShAg
                    : new NumericsVector4(0, 0, 0, _scene.AmbientLinear.Y),
                "unity_SHAb" => _isLinear
                    ? UrpRenderPipelineProvider.ComputeHemisphereSh(_scene.AmbientLinear, _light).ShAb
                    : new NumericsVector4(0, 0, 0, _scene.AmbientLinear.Z),
                "unity_SHBr" or "unity_SHBg" or "unity_SHBb" or "unity_SHC" => NumericsVector4.Zero,
                // The shader dots the selector with the unoccluded mask even with the proxy volume disabled.
                "unity_OcclusionMaskSelector" => new NumericsVector4(1, 0, 0, 0),
                "unity_ProbesOcclusion" => NumericsVector4.One,
                "unity_ProbeVolumeParams" or "unity_ProbeVolumeMin" => NumericsVector4.Zero,
                "unity_ProbeVolumeSizeInv" => NumericsVector4.One,
                "unity_VertexLightParams" => new NumericsVector4(_scene.Lights.Count, 0, 0, 0),
                "glstate_lightmodel_ambient" or "UNITY_LIGHTMODEL_AMBIENT" => _isLinear
                    ? new NumericsVector4(_scene.AmbientLinear, 1f)
                    : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
                "unity_AmbientSky" => _isLinear
                    ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientSky(_scene.AmbientLinear), 1f)
                    : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
                "unity_AmbientEquator" => _isLinear
                    ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientEquator(_scene.AmbientLinear), 1f)
                    : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
                "unity_AmbientGround" => _isLinear
                    ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientGround(_scene.AmbientLinear), 1f)
                    : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
                "unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" => new NumericsVector4(1, 1, 0, 0),
                "unity_SpecCube0_ProbePosition" or "unity_SpecCube1_ProbePosition" => NumericsVector4.Zero,
                "unity_SpecCube0_BoxMin" or "unity_SpecCube1_BoxMin" => new NumericsVector4(-1, -1, -1, 1),
                "unity_SpecCube0_BoxMax" or "unity_SpecCube1_BoxMax" => new NumericsVector4(1, 1, 1, 1),
                "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation" => NumericsVector4.UnitW,
                "unity_LODFade" => new NumericsVector4(1f, 16f, 0f, 0f),
                _ => null
            };
            if (builtInVector.HasValue)
            {
                return builtInVector.Value;
            }
            if (TryResolveBuiltInFoliageOrBillboardGlobal(name, _time, out var foliageVector))
            {
                return foliageVector;
            }
            if (_provider == null && _scene.UniversalPipeline)
            {
                return NumericsVector4.Zero;
            }
            if (_provider != null && _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var fallbackVector))
            {
                return fallbackVector;
            }
            if (_provider?.Kind == RenderPipelineKind.Urp)
            {
                // All known URP globals are resolved above; unknown URP flags/factors default to zero
                // rather than 1.0 so uninitialized darken/shadow/dissolve parameters never corrupt shading.
                return NumericsVector4.Zero;
            }
            if (_allowSoft)
            {
                return SoftUniformDefaults.ResolveVector(name, _uniformCtx);
            }
            if (IsUnsetCustomHdrpGlobal(_buffer.Name, name, _provider))
            {
                return default;
            }
            throw MissingValue(name);
        }

        private NumericsVector4 BoneTexelSize()
        {
            var texture = _cameraTextures![MotionPreview.BoneTexture];
            return new NumericsVector4(1f / texture.Width, 1f / texture.Height, texture.Width, texture.Height);
        }

        private NumericsVector4 WaveScale()
        {
            float scale = _scene.Values.TryGetValue("_WaveScale", out var ws) ? ws.X : 0.1f;
            return new NumericsVector4(scale, scale, scale * 0.4f, scale * 0.45f);
        }

        private NumericsVector4 WaveOffset()
        {
            var speed = _scene.Values.TryGetValue("WaveSpeed", out var sp) ? sp : NumericsVector4.Zero;
            var movement = speed * WaveScale() * (_time / 20);
            return new NumericsVector4(movement.X % 1, movement.Y % 1, movement.Z % 1, movement.W % 1);
        }
    }

    internal static void BindConstantsInto(Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, height);
        var provider = scene.PipelineProvider;
        bool allowSoft = provider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;
        var resolver = new DrawConstantResolver(
            scene, draw, buffer, view, projection, eye, safeWidth, safeHeight, captures,
            time, deltaTime, lighting, cameraTextures, motion, billboardTransform, provider, allowSoft);
        PackConstantsInto(destination, buffer, in resolver, unusedVertexParameter, allowSoft);
    }

    private static bool TryResolveBuiltInFoliageOrBillboardGlobal(string name, float time, out NumericsVector4 value)
    {
        switch (name)
        {
            case "_ST_WindVector":
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;
            case "_ST_WindBranchAnchor":
                value = new NumericsVector4(0f, 1f, 0f, 1f);
                return true;
            case "_ST_WindGlobal":
                value = new NumericsVector4(time * 0.25f, 0f, 0f, 0f);
                return true;
            case "unity_BillboardNormal":
                value = new NumericsVector4(0f, 0f, 1f, 0f);
                return true;
            case "unity_BillboardTangent":
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;
            case "unity_BillboardInfo":
                value = new NumericsVector4(1f, 1f, 1f, 0f);
                return true;
            case "unity_BillboardSize":
                value = new NumericsVector4(1f, 1f, 0f, 0f);
                return true;
            case "unity_BillboardImageTexCoords":
                value = new NumericsVector4(0f, 0f, 1f, 1f);
                return true;
            case "unity_BillboardCameraParams":
                value = NumericsVector4.Zero;
                return true;
        }

        if (name.StartsWith("_ST_Wind", StringComparison.Ordinal) ||
            name.StartsWith("_SpeedTree", StringComparison.Ordinal) ||
            name.StartsWith("unity_Billboard", StringComparison.Ordinal) ||
            name.StartsWith("_Billboard", StringComparison.Ordinal) ||
            name.StartsWith("_Wind", StringComparison.Ordinal) ||
            name.StartsWith("_Shake", StringComparison.Ordinal) ||
            name.StartsWith("_HueVariation", StringComparison.Ordinal))
        {
            value = NumericsVector4.Zero;
            return true;
        }

        if (name.StartsWith("_TreeInstance", StringComparison.Ordinal))
        {
            value = NumericsVector4.One;
            return true;
        }

        value = default;
        return false;
    }

    // Unity's D3D11 runtime zero-initializes custom script-driven globals in $Globals when no controller sets them.
    // Built-in engine constant buffers and engine-prefixed globals remain strictly validated.
    private static bool IsUnsetCustomHdrpGlobal(string bufferName, string name, IRenderPipelineProvider? provider) =>
        provider?.Kind == RenderPipelineKind.Hdrp
        && bufferName == "$Globals"
        && name.Length > 0
        && name[0] != '_'
        && !name.StartsWith("unity_", StringComparison.Ordinal)
        && !name.StartsWith("UNITY_", StringComparison.Ordinal)
        && !name.StartsWith("g_", StringComparison.Ordinal)
        && !name.StartsWith("hlslcc_", StringComparison.Ordinal)
        && !name.StartsWith("glstate_", StringComparison.Ordinal);

    internal static byte[] BindComputeConstants(ShaderPreviewBuffer buffer, ShaderPreviewProgramOperation operation)
    {
        var resolver = new ComputeConstantResolver(operation);
        var data = new byte[(buffer.Size + 15) & ~15];
        PackConstantsInto(data, buffer, in resolver);
        return data;
    }

    private static void PackConstantsInto<TResolver>(Span<byte> data, ShaderPreviewBuffer buffer,
        in TResolver resolver, ShaderPreviewParameter? unusedParameter = null, bool allowSoftConversions = false)
        where TResolver : struct, IConstantValueResolver
    {
        int alignedSize = (buffer.Size + 15) & ~15;
        if (data.Length < alignedSize)
        {
            throw new ArgumentException("Destination buffer is smaller than the aligned constant buffer size.", nameof(data));
        }
        data = data[..alignedSize];
        data.Clear();
        var parameters = buffer.Parameters;
        for (int pIdx = 0; pIdx < parameters.Length; pIdx++)
        {
            var parameter = parameters[pIdx];
            if (ReferenceEquals(parameter, unusedParameter))
            {
                continue;
            }
            // Unity ShaderParamType: 0=Float, 1=Int, 2=Bool, 3=Half (32-bit float in D3D11 CB), 4=Short (32-bit int), 5=UInt.
            if (parameter.Type is not (0 or 1 or 2 or 3 or 4 or 5) || parameter.ArraySize < 1 || parameter.Offset < 0)
            {
                if (allowSoftConversions)
                {
                    continue;
                }
                throw new NotSupportedException($"Unsupported shader parameter format for '{parameter.Name}'.");
            }
            bool isFloatType = parameter.Type is 0 or 3;
            if (parameter.IsMatrix)
            {
                int rowBytes = parameter.Columns * sizeof(float);
                int strideBytes = parameter.Rows * 16;
                if (!isFloatType || parameter.Rows is < 1 or > 4 || parameter.Columns is < 1 or > 4 ||
                    (!allowSoftConversions && (parameter.Rows != 4 || parameter.Columns != 4)) ||
                    parameter.Offset > data.Length - strideBytes ||
                    parameter.ArraySize > (data.Length - parameter.Offset) / strideBytes)
                {
                    if (allowSoftConversions)
                    {
                        continue;
                    }
                    throw new NotSupportedException($"Unsupported shader matrix layout for '{parameter.Name}'.");
                }
                for (int element = 0; element < parameter.ArraySize; element++)
                {
                    var matrix = resolver.ResolveMatrix(parameter.Name, parameter.ArraySize, element);
                    int elemOffset = parameter.Offset + strideBytes * element;
                    if (parameter.Rows == 4 && parameter.Columns == 4)
                    {
                        MemoryMarshal.Write(data[elemOffset..], in matrix);
                    }
                    else
                    {
                        var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                        for (int r = 0; r < parameter.Rows; r++)
                        {
                            matrixBytes.Slice(r * 16, rowBytes).CopyTo(data.Slice(elemOffset + r * 16, rowBytes));
                        }
                    }
                }
            }
            else
            {
                int length = parameter.Columns * sizeof(float);
                if (parameter.Rows != 1 || parameter.Columns is < 1 or > 4 ||
                    parameter.Offset > data.Length - length || parameter.ArraySize - 1 > (data.Length - length - parameter.Offset) / 16)
                {
                    if (allowSoftConversions)
                    {
                        continue;
                    }
                    throw new NotSupportedException($"Unsupported shader vector layout for '{parameter.Name}'.");
                }
                for (int element = 0; element < parameter.ArraySize; element++)
                {
                    NumericsVector4 value = resolver.ResolveVector(parameter.Name, parameter.ArraySize, element);
                    var destination = data.Slice(parameter.Offset + 16 * element, length);
                    var components = MemoryMarshal.Cast<NumericsVector4, float>(MemoryMarshal.CreateReadOnlySpan(in value, 1));
                    if (isFloatType)
                    {
                        MemoryMarshal.AsBytes(components)[..length].CopyTo(destination);
                    }
                    else
                    {
                        for (int component = 0; component < parameter.Columns; component++)
                        {
                            float integer = components[component];
                            if (parameter.Type == 2)
                            {
                                if (!allowSoftConversions && integer is not (0f or 1f))
                                {
                                    throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires a Boolean.");
                                }
                                BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], integer != 0f ? 1 : 0);
                                continue;
                            }
                            if (parameter.Type == 5)
                            {
                                if (IsRenderingLayerMaskParameter(parameter.Name))
                                {
                                    uint maskBits = BitConverter.SingleToUInt32Bits(integer);
                                    BinaryPrimitives.WriteUInt32LittleEndian(
                                        destination[(component * 4)..],
                                        maskBits == BitConverter.SingleToUInt32Bits(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat)
                                            ? uint.MaxValue
                                            : maskBits);
                                    continue;
                                }
                                if (!float.IsFinite(integer) || (!allowSoftConversions && (MathF.Truncate(integer) != integer || integer < 0 || integer >= 4294967296f)))
                                {
                                    throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires an unsigned 32-bit integer.");
                                }
                                uint uval = integer <= 0f ? 0u : integer >= 4294967295f ? uint.MaxValue : (uint)MathF.Truncate(integer);
                                BinaryPrimitives.WriteUInt32LittleEndian(destination[(component * 4)..], uval);
                                continue;
                            }
                            if (IsRenderingLayerMaskParameter(parameter.Name) &&
                                BitConverter.SingleToUInt32Bits(integer) == BitConverter.SingleToUInt32Bits(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat))
                            {
                                BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], -1);
                                continue;
                            }
                            if (!float.IsFinite(integer) || (!allowSoftConversions && (MathF.Truncate(integer) != integer || integer < int.MinValue || integer >= 2147483648f)))
                            {
                                throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires a 32-bit integer.");
                            }
                            int ival = integer <= int.MinValue ? int.MinValue : integer >= 2147483647f ? int.MaxValue : (int)MathF.Truncate(integer);
                            BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], ival);
                        }
                    }
                }
            }
        }
    }

    private static bool IsRenderingLayerMaskParameter(string name) =>
        name is "_MainLightLayerMask" or "_AdditionalLightsLayerMasks" or "unity_RenderingLayer"
            or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform;

    internal static bool HasAnimatedOperations(IReadOnlyList<ShaderPreviewOperation> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not ShaderPreviewDraw draw)
            {
                continue;
            }
            if (draw.Billboard.HasValue)
            {
                return true;
            }
            foreach (var stage in draw.Pass.Stages)
            {
                if (HasActiveTimeUniform(stage))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool HasActiveTimeUniform(ShaderPreviewStage stage)
    {
        List<(uint Slot, uint Register, bool IsPerFrameBoilerplate)>? candidates = null;
        foreach (var buffer in stage.Buffers)
        {
            bool perFrameBoilerplate = buffer.Name is "UnityPerFrame" or "UnityPerCamera";
            foreach (var parameter in buffer.Parameters)
            {
                if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_TimeParameters" or "unity_DeltaTime" or "_WaveOffset")
                {
                    if (parameter.Offset < 0)
                    {
                        continue;
                    }
                    candidates ??= [];
                    bool isBoilerplate = perFrameBoilerplate && parameter.Name is "_TimeParameters" or "unity_DeltaTime";
                    candidates.Add(((uint)buffer.Slot, (uint)(parameter.Offset / 16), isBoilerplate));
                }
            }
        }

        if (candidates == null)
        {
            return false;
        }

        // Verify against the actual DXBC SM4/5 instruction stream when available:
        // Unity 6 URP declares UnityPerFrame._TimeParameters in almost every static Lit/SimpleLit CB,
        // even though FXC eliminates all unused reads. Only mark animated when an executable instruction reads it.
        if (TryGetDxbcProgramChunk(stage.Bytecode, out var program) &&
            TryCheckDxbcReadsAnyConstantRegister(program, candidates, out bool readsTime))
        {
            return readsTime;
        }

        // Non-DXBC / minimal stub fallback: ignore standard UnityPerFrame/UnityPerCamera boilerplate declarations.
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!candidates[i].IsPerFrameBoilerplate)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryGetDxbcProgramChunk(ReadOnlySpan<byte> bytecode, out ReadOnlySpan<byte> program)
    {
        program = default;
        if (bytecode.Length < 32 || !bytecode[..4].SequenceEqual("DXBC"u8))
        {
            return false;
        }
        uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[24..]);
        if (totalSize != (uint)bytecode.Length)
        {
            return false;
        }
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[28..]);
        if (count > 64 || count * 4 > (uint)(bytecode.Length - 32))
        {
            return false;
        }
        for (uint i = 0; i < count; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[(int)(32 + i * 4)..]);
            if (offset < 32 + count * 4 || offset > (uint)(bytecode.Length - 8))
            {
                return false;
            }
            var chunk = bytecode[(int)offset..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (length > (uint)(chunk.Length - 8))
            {
                return false;
            }
            if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
            {
                if (length < 8 || (length & 3) != 0)
                {
                    return false;
                }
                program = chunk.Slice(8, (int)length);
                return true;
            }
        }
        return false;
    }

    private static bool TryCheckDxbcReadsAnyConstantRegister(
        ReadOnlySpan<byte> program,
        List<(uint Slot, uint Register, bool IsPerFrameBoilerplate)> targets,
        out bool readsTarget)
    {
        readsTarget = false;
        int wordCount = program.Length / 4;
        if (wordCount < 2 || BinaryPrimitives.ReadUInt32LittleEndian(program[4..]) != (uint)wordCount)
        {
            return false;
        }

        int pos = 2;
        while (pos < wordCount)
        {
            uint token = ReadWord(program, pos);
            uint opcode = token & 0x7FFu;
            if (opcode == 53u) // D3D10_SB_OPCODE_CUSTOMDATA
            {
                if (pos + 1 >= wordCount)
                {
                    return false;
                }
                uint customLen = ReadWord(program, pos + 1);
                if (customLen < 2 || customLen > (uint)(wordCount - pos))
                {
                    return false;
                }
                pos += (int)customLen;
                continue;
            }

            uint instLen = (token >> 24) & 0x7Fu;
            if (instLen == 0 || instLen > (uint)(wordCount - pos))
            {
                return false;
            }

            int instEnd = pos + (int)instLen;
            // Skip declaration and no-operand control opcodes (dcl_*, hs_* phases, nop, ret).
            bool isDeclaration = opcode is (>= 88u and <= 116u) or (>= 147u and <= 168u) or 60u or 62u;
            if (!isDeclaration)
            {
                int idx = pos + 1;
                uint prev = token;
                while ((prev & 0x80000000u) != 0)
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    prev = ReadWord(program, idx++);
                }

                while (idx < instEnd)
                {
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    if (readsTarget)
                    {
                        return true;
                    }
                }
            }

            pos = instEnd;
        }

        return true;
    }

    private static bool TryParseDxbcOperand(
        ReadOnlySpan<byte> program,
        ref int idx,
        int instEnd,
        List<(uint Slot, uint Register, bool IsPerFrameBoilerplate)> targets,
        ref bool readsTarget)
    {
        if (idx >= instEnd)
        {
            return false;
        }

        uint op = ReadWord(program, idx++);
        uint numComps = op & 3u;
        uint opType = (op >> 12) & 0xFFu;
        uint indexDim = (op >> 20) & 3u;

        bool extended = (op & 0x80000000u) != 0;
        while (extended)
        {
            if (idx >= instEnd)
            {
                return false;
            }
            uint ext = ReadWord(program, idx++);
            extended = (ext & 0x80000000u) != 0;
        }

        if (opType == 4u) // IMMEDIATE32
        {
            int immWords = numComps == 2u ? 4 : numComps == 1u ? 1 : 0;
            if (idx + immWords > instEnd)
            {
                return false;
            }
            idx += immWords;
            return true;
        }
        if (opType == 5u) // IMMEDIATE64
        {
            int immWords = numComps == 2u ? 8 : numComps == 1u ? 2 : 0;
            if (idx + immWords > instEnd)
            {
                return false;
            }
            idx += immWords;
            return true;
        }

        bool hasDim0Imm = false, hasDim1Imm = false;
        uint dim0Val = 0, dim1Val = 0;

        for (int d = 0; d < (int)indexDim; d++)
        {
            uint repr = (op >> (22 + d * 3)) & 7u;
            switch (repr)
            {
                case 0u: // IMMEDIATE32
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    uint v = ReadWord(program, idx++);
                    if (d == 0) { hasDim0Imm = true; dim0Val = v; }
                    else if (d == 1) { hasDim1Imm = true; dim1Val = v; }
                    break;
                }
                case 1u: // IMMEDIATE64
                {
                    if (idx + 2 > instEnd)
                    {
                        return false;
                    }
                    idx += 2;
                    break;
                }
                case 2u: // RELATIVE
                {
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                case 3u: // IMMEDIATE32_PLUS_RELATIVE
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    uint v = ReadWord(program, idx++);
                    if (d == 0) { hasDim0Imm = true; dim0Val = v; }
                    else if (d == 1) { hasDim1Imm = true; dim1Val = v; }
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                case 4u: // IMMEDIATE64_PLUS_RELATIVE
                {
                    if (idx + 2 > instEnd)
                    {
                        return false;
                    }
                    idx += 2;
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                default:
                    return false;
            }
        }

        if (opType == 8u && indexDim == 2u && hasDim0Imm && hasDim1Imm) // CONSTANT_BUFFER
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].Slot == dim0Val && targets[i].Register == dim1Val)
                {
                    readsTarget = true;
                    break;
                }
            }
        }

        return true;
    }

    private static uint ReadWord(ReadOnlySpan<byte> span, int wordIndex) =>
        BinaryPrimitives.ReadUInt32LittleEndian(span[(wordIndex * 4)..]);

    private static NumericsMatrix4x4 FrustumCorners(NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        const float far = ShaderPreviewCamera.Far;
        var right = new NumericsVector3(view.M11, view.M21, view.M31) * (far / projection.M11);
        var up = new NumericsVector3(view.M12, view.M22, view.M32) * (far / projection.M22);
        var forward = -new NumericsVector3(view.M13, view.M23, view.M33) * far;
        var topLeft = forward - right + up;
        var topRight = forward + right + up;
        var bottomRight = forward + right - up;
        var bottomLeft = forward - right - up;
        // The DXBC loads the x, y and z components of all four corner rays in separate registers.
        return new NumericsMatrix4x4(topLeft.X, topRight.X, bottomRight.X, bottomLeft.X,
            topLeft.Y, topRight.Y, bottomRight.Y, bottomLeft.Y,
            topLeft.Z, topRight.Z, bottomRight.Z, bottomLeft.Z, 0, 0, 0, 0);
    }

    private static bool TryTerrainImposterLight(string name, int arraySize, int element,
        IReadOnlyList<ShaderPreviewLight> lights, out NumericsVector4 value)
    {
        value = default;
        const string directions = "_TerrainTreeLightDirections";
        const string colors = "_TerrainTreeLightColors";
        bool direction = name.StartsWith(directions, StringComparison.Ordinal);
        if (!direction && !name.StartsWith(colors, StringComparison.Ordinal))
        {
            return false;
        }
        var suffix = name.AsSpan((direction ? directions : colors).Length);
        if (!(arraySize == 4 && suffix.IsEmpty) &&
            !(arraySize == 1 && int.TryParse(suffix, out element) && element is >= 0 and < 4))
        {
            return false;
        }
        if (element < lights.Count)
        {
            value = direction ? new NumericsVector4(lights[element].Direction, 0) : new NumericsVector4(lights[element].Color, 1);
        }
        return true;
    }

    private static bool TryVertexLight(string name, int count, int element, IReadOnlyList<ShaderPreviewLight> lights,
        NumericsMatrix4x4 view, bool isForwardBase, out NumericsVector4 value)
    {
        for (int i = 0; i < VertexLightUniforms.Length; i++)
        {
            string uniform = VertexLightUniforms[i];
            if (!name.StartsWith(uniform, StringComparison.Ordinal))
            {
                continue;
            }
            var suffix = name.AsSpan(uniform.Length);
            if (!(suffix.IsEmpty && count is > 1 and <= 8) &&
                !(count == 1 && int.TryParse(suffix, out element) && element is >= 0 and < 8))
            {
                break;
            }
            int lightIndex = isForwardBase ? element + 1 : element;
            if (lightIndex >= lights.Count)
            {
                value = NumericsVector4.Zero;
                return true;
            }
            ShaderPreviewLight light = lights[lightIndex];
            var viewDirection = NumericsVector3.TransformNormal(light.Direction, view);
            value = uniform switch
            {
                "unity_LightColor" => new NumericsVector4(light.Color, 1),
                "unity_LightPosition" => new NumericsVector4(viewDirection, 0),
                "unity_LightAtten" => new NumericsVector4(-1, 1, 0, 0),
                _ => NumericsVector4.Zero
            };
            return true;
        }
        value = default;
        return false;
    }

    private static NumericsVector3 ToGamma(NumericsVector3 value) =>
        new(MathF.Pow(value.X, 1 / 2.2f), MathF.Pow(value.Y, 1 / 2.2f), MathF.Pow(value.Z, 1 / 2.2f));

    private static NumericsMatrix4x4 Inverse(NumericsMatrix4x4 matrix) =>
        NumericsMatrix4x4.Invert(matrix, out var inverse) ? inverse
            : throw new InvalidOperationException("The shader-preview camera matrix is singular.");

    private static NotSupportedException MissingValue(string name) =>
        new($"The shader requires '{name}', which is unavailable in this preview scene.");
}
