using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer : IShaderPreviewRenderer
{
    private const int FrameSize = ShaderPreviewService.RenderSize;
    private const int BokehPointStride = 28;
    internal const int VertexStride = 240; // 15 * Vector4 (Pos, Nrm, Tan, Col, UV0..7, BlendWeights, BlendIndices, BlendIndicesFloat)
    internal const int PositionUv0VertexStride = 20;
    internal const int ShadingVertexStride = 44;
    internal const int ExtendedVertexStride = 176;
    internal const int DefaultVertexStreamZeroOffset = 0;
    internal const int DefaultVertexStreamOneOffset = 16;
    internal const int DefaultVertexStreamUnitXOffset = 32;
    internal static readonly NumericsVector4[] DefaultVertexStreamVectors =
    [
        NumericsVector4.Zero,
        NumericsVector4.One,
        NumericsVector4.UnitX
    ];
    private static readonly NumericsMatrix4x4 Projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(ShaderPreviewCamera.FieldOfView, 1,
        ShaderPreviewCamera.Near, ShaderPreviewCamera.Far);
    private static readonly NumericsMatrix4x4 ReversedProjection = BuiltInLightingPreview.DepthProjection(Projection, reversedDepth: true);

    private static readonly (Vertex[] Vertices, uint[] Indices) Plane = BuildPlane();
    private static readonly (Vertex[] Vertices, uint[] Indices) UnitQuad = BuildUnitQuad();
    private static readonly (Vertex[] Vertices, uint[] Indices) UiQuad = BuildUiQuad();
    private static readonly (Vertex[] Vertices, uint[] Indices) TextPlane = BuildTextPlane();
    private static readonly (Vertex[] Vertices, uint[] Indices) ScreenQuad = BuildScreenQuad();
    private static readonly (Vertex[] Vertices, uint[] Indices) FogQuad = BuildScreenQuad(includeCornerIndices: true);
    private static readonly (Vertex[] Vertices, uint[] Indices) Sphere = BuildSphere();
    private static readonly (Vertex[] Vertices, uint[] Indices) Skybox = BuildSkybox();
    private const int ParticleCount = 8;
    private static readonly uint[] ParticleIndices = BuildParticleIndices();

    private ShaderPreviewScene _scene;
    private readonly IShaderPreviewDevice _device;
    private readonly int _frameSize;
    private readonly BuiltInLightingPreview? _lighting;
    private readonly StereoCameraPreview? _stereo;
    private readonly ImageEffectPreview? _animatedEffect;
    private readonly IReadOnlyDictionary<string, ShaderPreviewTexture>? _cameraTextures;
    private ShaderPreviewCamera? _lightingCamera;
    private float _lightingTime;
    private MotionPreviewFrame? _lightingMotion;
    private readonly GpuBufferHandle _vertexBuffer, _indexBuffer;
    private readonly GpuTextureHandle _target, _depth, _resolved;
    private readonly GpuTexture _depthInput;
    private readonly int _indexCount;
    private readonly PreviewTextureDesc _colorCopyDesc;
    private readonly bool _multisampled, _showBackgroundPattern;
    private readonly Dictionary<PassKey, GpuPass> _passes = new();
    private readonly GpuAppendBufferHandle _bokehPoints;
    private readonly Vertex[]? _motionVertices;
    private ShaderPreviewCamera? _lastMotionCamera;
    private float _lastMotionTime;
    private readonly Dictionary<string, GpuTexture> _textures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GpuTextureHandle> _grabs = new(StringComparer.Ordinal);
    private readonly Dictionary<ShaderPreviewRenderTarget, GpuTexture> _renderTargets = new();
    private readonly Dictionary<ShaderPreviewBuffer, GpuBufferHandle> _constantBuffers = new();
    private readonly Dictionary<ShaderPreviewComputeKernel, GpuComputePipelineHandle> _computeShaders = new();
    private readonly Dictionary<ShaderPreviewComputeBuffer, GpuComputeBufferHandle> _computeBuffers = new();
    private readonly Dictionary<(int Filter, int Wrap, bool Comparison), GpuSamplerHandle> _inlineSamplers = new();
    private readonly Dictionary<(ShaderPreviewGeometry Geometry, NumericsVector4? Color), (GpuBufferHandle Vertices, GpuBufferHandle Indices, int Count)> _drawMeshes = new();
    private readonly Dictionary<(int Slot, int Width, int Height, bool Multisampled), GpuTextureHandle> _scratchMrtTargets = new();
    private readonly Dictionary<(ShaderPreviewStage Stage, ShaderPreviewProgramKind Kind), (int Slot, int Stride)[]> _stageStructuredDecls = new();
    private readonly Dictionary<string, GpuBufferHandle> _namedStructuredBuffers = new(StringComparer.Ordinal);
    private readonly Dictionary<int, GpuBufferHandle> _defaultStructuredBuffers = new();
    private GpuBufferHandle _billboardVertices;
    private GpuSamplerHandle _grabSampler;
    private GpuBufferHandle _exposureHistogram;
    private static readonly ShaderPreviewRenderTarget[] TemporalHistory =
        [new("Temporal antialiasing history A", FrameSize), new("Temporal antialiasing history B", FrameSize)];
    private int _historyReadIndex;
    private bool _historyReady;
    private System.Numerics.Vector2 _lightingJitter;
    private bool _disposed;

    internal ShaderPreviewRenderer(ShaderPreviewScene scene, IShaderPreviewDevice device)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(device);

        _scene = scene;
        _device = device;
        _frameSize = Math.Clamp(scene.OutputSizeOverride ?? FrameSize, 64, 2048);
        try
        {
            using (_device.EnterContextScope())
            {
                var (vertices, indices) = GetMesh(scene.Geometry);
                if (scene.ImageEffect == ImageEffectPass.ObjectMotion && scene.Operations.OfType<ShaderPreviewDraw>()
                    .Any(draw => UsesVertexNormal(draw.Pass.Vertex)
                        ?? throw new InvalidDataException("The motion pass has no reliable vertex channel mapping for normals.")))
                {
                    _motionVertices = new Vertex[vertices.Length];
                }
                AssetStudio.Shaders.SpirV.ShaderTiming.Mark("upload.begin");
                _vertexBuffer = _device.CreateBuffer<Vertex>(vertices, PreviewBufferKind.Vertex,
                    mutable: scene.Geometry == ShaderPreviewGeometry.Particles || _motionVertices != null);
                _indexBuffer = _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
                AssetStudio.Shaders.SpirV.ShaderTiming.Mark("upload.end");
                _indexCount = indices.Length;

                _multisampled = scene.Operations.OfType<ShaderPreviewDraw>().Any(draw => draw.Pass.State.AlphaToMask);
                _showBackgroundPattern = scene.Operations.Any(operation => operation is ShaderPreviewGrab);
                bool depthBlit = scene.DepthBlitSamples != 0;
                bool srgbTarget = scene.LinearColorSpace;
                const int sampleCount = 4;
                if (_multisampled)
                {
                    _device.RequireMultisampling(PreviewTextureFormat.Rgba8Unorm, sampleCount);
                    _device.RequireMultisampling(PreviewTextureFormat.Depth24Stencil8, sampleCount);
                }
                if (!depthBlit)
                {
                    _target = _device.CreateTexture(new PreviewTextureDesc(
                        Width: _frameSize,
                        Height: _frameSize,
                        Format: PreviewTextureFormat.Rgba8Unorm,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                        SampleCount: _multisampled ? sampleCount : 1,
                        Srgb: srgbTarget));
                }
                _depth = _device.CreateTexture(new PreviewTextureDesc(
                    Width: _frameSize,
                    Height: _frameSize,
                    Format: depthBlit ? PreviewTextureFormat.Depth32Float : PreviewTextureFormat.Depth24Stencil8,
                    Usage: PreviewTextureUsage.DepthStencil | (depthBlit ? PreviewTextureUsage.CopySource : PreviewTextureUsage.None),
                    SampleCount: _multisampled ? sampleCount : 1));
                if (depthBlit)
                {
                    int depthSamples = checked((int)scene.DepthBlitSamples);
                    if (depthSamples > 1)
                    {
                        _device.RequireMultisampling(PreviewTextureFormat.Depth32Float, depthSamples);
                    }
                    var depthInputTexture = _device.CreateTexture(new PreviewTextureDesc(
                        Width: _frameSize,
                        Height: _frameSize,
                        Format: PreviewTextureFormat.Depth32Float,
                        Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                        SampleCount: depthSamples));
                    var depthInputSampler = depthSamples == 1
                        ? _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1))
                        : default;
                    _depthInput = new GpuTexture(depthInputTexture, depthInputSampler);
                }
                _colorCopyDesc = new PreviewTextureDesc(
                    Width: _frameSize,
                    Height: _frameSize,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    Srgb: srgbTarget);
                _resolved = _multisampled
                    ? _device.CreateTexture(new PreviewTextureDesc(
                        Width: _frameSize,
                        Height: _frameSize,
                        Format: PreviewTextureFormat.Rgba8Unorm,
                        Usage: PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                        Srgb: srgbTarget))
                    : _target;

                if (scene.ImageEffect == ImageEffectPass.Bokeh)
                {
                    // The collection pass can append at most one point per pixel.
                    _bokehPoints = _device.CreateAppendBuffer(_frameSize * _frameSize, BokehPointStride);
                }
                if (scene.StereoLayout is { } stereoLayout)
                {
                    _stereo = new StereoCameraPreview(stereoLayout, scene.Lights[0], _frameSize, scene.SerializedShader, scene.AmbientLinear);
                    _cameraTextures = _stereo.Textures;
                }
                else if (scene.CameraTextures.Count != 0)
                {
                    _lighting = new BuiltInLightingPreview(scene.CameraTextures, scene.Lights[0], _frameSize, scene.ImageEffect,
                        scene.SerializedShader, scene.AmbientLinear);
                    _cameraTextures = _lighting.Textures;
                }
                else if (scene.ImageEffect is { } effect && ImageEffectPreview.HasAnimatedInput(effect))
                {
                    _animatedEffect = new ImageEffectPreview(effect, _frameSize);
                    _cameraTextures = _animatedEffect.Textures;
                }
            }
        }
        catch
        {
            _device.Dispose();
            throw;
        }
    }

    public string BackendName => _device.BackendName;
    public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

    internal bool TryUpdateSceneInPlace(ShaderPreviewScene nextScene)
    {
        ArgumentNullException.ThrowIfNull(nextScene);
        if (_disposed)
        {
            return false;
        }

        if (!CanUpdateSceneInPlace(_scene, nextScene))
        {
            return false;
        }

        List<string>? texturesToRemove = null;
        foreach (var (name, _) in _textures)
        {
            if (_scene.CameraTextures.Contains(name) || ImageEffectPreview.ProvidesTexture(_scene.ImageEffect, name))
            {
                continue;
            }
            if (!nextScene.Textures.TryGetValue(name, out var newTex))
            {
                (texturesToRemove ??= new List<string>()).Add(name);
            }
            else if (!_scene.Textures.TryGetValue(name, out var oldTex) || !AreTexturesEquivalent(oldTex, newTex))
            {
                (texturesToRemove ??= new List<string>()).Add(name);
            }
        }

        if (texturesToRemove != null)
        {
            using (_device.EnterContextScope())
            {
                _device.ClearBindings();
                for (int i = 0; i < texturesToRemove.Count; i++)
                {
                    string name = texturesToRemove[i];
                    if (_textures.Remove(name, out var gpu))
                    {
                        if (gpu.Image.IsValid) _device.DestroyTexture(gpu.Image);
                        if (gpu.Sampler.IsValid) _device.DestroySampler(gpu.Sampler);
                    }
                }
            }
        }

        _scene = nextScene;
        return true;
    }

    private static bool CanUpdateSceneInPlace(ShaderPreviewScene current, ShaderPreviewScene next)
    {
        if (current.Geometry != next.Geometry
            || current.OutputSizeOverride != next.OutputSizeOverride
            || current.DepthBlitSamples != next.DepthBlitSamples
            || current.UniversalPipeline != next.UniversalPipeline
            || current.PipelineKind != next.PipelineKind
            || current.LinearColorSpace != next.LinearColorSpace
            || current.FlatUvBake != next.FlatUvBake
            || current.PreserveAlpha != next.PreserveAlpha
            || current.ImageEffect != next.ImageEffect
            || current.StereoLayout != next.StereoLayout
            || current.LightingPass != next.LightingPass
            || current.SerializedShader != next.SerializedShader
            || current.AmbientLinear != next.AmbientLinear
            || !Equals(current.HdrpLitPreview, next.HdrpLitPreview)
            || !AreListsEqual(current.Lights, next.Lights)
            || !ReferenceEquals(current.TerrainMesh, next.TerrainMesh)
            || !AreSetsEqual(current.CameraTextures, next.CameraTextures))
        {
            return false;
        }

        if (current.Operations.Count != next.Operations.Count)
        {
            return false;
        }

        for (int i = 0; i < current.Operations.Count; i++)
        {
            var left = current.Operations[i];
            var right = next.Operations[i];
            if (left.GetType() != right.GetType())
            {
                return false;
            }

            switch (left)
            {
                case ShaderPreviewDraw ld when right is ShaderPreviewDraw rd:
                    if (!ArePassesEquivalent(ld.Pass, rd.Pass)
                        || ld.Geometry != rd.Geometry
                        || ld.PointPass != rd.PointPass
                        || ld.ProceduralVertexCount != rd.ProceduralVertexCount
                        || ld.SkyboxSide != rd.SkyboxSide
                        || ld.VertexColor != rd.VertexColor
                        || !Equals(ld.Output, rd.Output)
                        || !AreListsEqual(ld.AdditionalOutputs, rd.AdditionalOutputs)
                        || ld.UseSceneDepthForOutput != rd.UseSceneDepthForOutput
                        || !Equals(ld.Viewport, rd.Viewport)
                        || !AreListsEqual(ld.ColorTargetBlends, rd.ColorTargetBlends)
                        || !AreStringMapsEqual(ld.TextureSources, rd.TextureSources)
                        || !AreMapsEqual(ld.ComputeBuffers, rd.ComputeBuffers)
                        || !AreMapsEqual(ld.Inputs, rd.Inputs))
                    {
                        return false;
                    }
                    break;
                case ShaderPreviewGrab lg when right is ShaderPreviewGrab rg:
                    if (!string.Equals(lg.TextureName, rg.TextureName, StringComparison.Ordinal) || lg.Once != rg.Once)
                    {
                        return false;
                    }
                    break;
                case ShaderPreviewCopyMip lc when right is ShaderPreviewCopyMip rc:
                    if (!Equals(lc.Source, rc.Source) || !Equals(lc.Destination, rc.Destination) || lc.Mip != rc.Mip)
                    {
                        return false;
                    }
                    break;
                case ShaderPreviewPresentSlice lp when right is ShaderPreviewPresentSlice rp:
                    if (!Equals(lp.Source, rp.Source) || lp.Slice != rp.Slice)
                    {
                        return false;
                    }
                    break;
                case ShaderPreviewDispatch ldsp when right is ShaderPreviewDispatch rdsp:
                    if (!Equals(ldsp.Kernel, rdsp.Kernel)
                        || ldsp.Width != rdsp.Width
                        || ldsp.Height != rdsp.Height
                        || ldsp.Depth != rdsp.Depth
                        || ldsp.ClearOutputs != rdsp.ClearOutputs
                        || !AreStringMapsEqual(ldsp.TextureSources, rdsp.TextureSources)
                        || !AreMapsEqual(ldsp.ComputeBuffers, rdsp.ComputeBuffers)
                        || !AreMapsEqual(ldsp.TextureOutputs, rdsp.TextureOutputs))
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool ArePassesEquivalent(LegacyShaderPreviewPass left, LegacyShaderPreviewPass right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        return left.State == right.State
            && AreStagesEquivalent(left.Vertex, right.Vertex)
            && AreStagesEquivalent(left.Fragment, right.Fragment)
            && AreStagesEquivalent(left.Geometry, right.Geometry)
            && AreStagesEquivalent(left.Hull, right.Hull)
            && AreStagesEquivalent(left.Domain, right.Domain);
    }

    private static bool AreStagesEquivalent(ShaderPreviewStage? left, ShaderPreviewStage? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left == null || right == null)
        {
            return false;
        }
        return ReferenceEquals(left.Bytecode, right.Bytecode)
            && string.Equals(left.EntryPoint, right.EntryPoint, StringComparison.Ordinal)
            && Equals(left.SharedTextures, right.SharedTextures)
            && left.Buffers.AsSpan().SequenceEqual(right.Buffers)
            && left.Textures.AsSpan().SequenceEqual(right.Textures)
            && left.StructuredBuffers.AsSpan().SequenceEqual(right.StructuredBuffers)
            && left.InlineSamplers.AsSpan().SequenceEqual(right.InlineSamplers)
            && left.SpecializationConstants.AsSpan().SequenceEqual(right.SpecializationConstants);
    }

    private static bool AreTexturesEquivalent(ShaderPreviewTexture left, ShaderPreviewTexture right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        return ReferenceEquals(left.Pixels, right.Pixels)
            && left.Width == right.Width
            && left.Height == right.Height
            && left.MipCount == right.MipCount
            && left.Format == right.Format
            && left.BytesPerBlock == right.BytesPerBlock
            && left.BlockCompressed == right.BlockCompressed
            && left.Srgb == right.Srgb
            && left.Filter == right.Filter
            && left.Wrap == right.Wrap
            && left.EffectiveWrapV == right.EffectiveWrapV
            && left.EffectiveWrapW == right.EffectiveWrapW
            && left.Anisotropy == right.Anisotropy
            && left.MipBias.Equals(right.MipBias)
            && left.Comparison == right.Comparison
            && left.ArraySize == right.ArraySize
            && left.VolumeDepth == right.VolumeDepth
            && left.Dimension == right.Dimension
            && left.LogicalPixelByteLength == right.LogicalPixelByteLength
            && string.Equals(left.AssetCacheKey, right.AssetCacheKey, StringComparison.Ordinal);
    }

    private static bool AreSetsEqual(IReadOnlySet<string> left, IReadOnlySet<string> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left.Count != right.Count)
        {
            return false;
        }
        foreach (string item in left)
        {
            if (!right.Contains(item))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreListsEqual<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left == null || right == null || left.Count != right.Count)
        {
            return false;
        }
        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < left.Count; i++)
        {
            if (!comparer.Equals(left[i], right[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreStringMapsEqual(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left == null || right == null || left.Count != right.Count)
        {
            return false;
        }
        foreach (var (k, v) in left)
        {
            if (!right.TryGetValue(k, out var rv) || !string.Equals(v, rv, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreMapsEqual<TValue>(IReadOnlyDictionary<string, TValue>? left, IReadOnlyDictionary<string, TValue>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left == null || right == null || left.Count != right.Count)
        {
            return false;
        }
        var comparer = EqualityComparer<TValue>.Default;
        foreach (var (k, v) in left)
        {
            if (!right.TryGetValue(k, out var rv) || !comparer.Equals(v, rv))
            {
                return false;
            }
        }
        return true;
    }

    public ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0,
        float deltaTime = 0, bool resetMotionHistory = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();

        using (_device.EnterContextScope())
        {
            const float motionStart = 0.42f;
            float motionTime = time + motionStart;
            bool motionBlur = MotionPreview.IsMotionBlur(_scene.ImageEffect);
            bool reproject = MotionPreview.UsesCameraHistory(_scene.ImageEffect);
            bool temporal = _scene.ImageEffect == ImageEffectPass.TemporalAntialiasing;
            var jitter = temporal ? TemporalAntialiasingPreview.Jitter(time, FrameSize) : default;
            var renderCamera = reproject ? MotionPreview.CameraAtTime(camera, motionTime) : camera;
            if (_scene.TerrainMesh != null)
            {
                // Pitch the preview camera above the heightfield so its surface is visible on the first frame.
                renderCamera = renderCamera with { Pitch = Math.Clamp(renderCamera.Pitch + 0.60f, -1.50f, 1.50f) };
            }
            var (view, eye) = _scene.FlatUvBake
                ? (NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0f, 0f, 2f), NumericsVector3.Zero, NumericsVector3.UnitY), new NumericsVector3(0f, 0f, 2f))
                : CameraView(renderCamera, _scene.Geometry == ShaderPreviewGeometry.Skybox);
            var activeProjection = _scene.FlatUvBake
                ? NumericsMatrix4x4.CreateOrthographic(2f, 2f, 0.1f, 10f)
                : Projection;
            MotionPreviewFrame? motion = null;
            if (MotionPreview.UsesHistory(_scene.ImageEffect))
            {
                bool hasHistory = !resetMotionHistory && _lastMotionCamera.HasValue && time >= _lastMotionTime;
                var previousCamera = hasHistory ? _lastMotionCamera.GetValueOrDefault() : camera;
                float previousTime = hasHistory ? _lastMotionTime : time;
                float elapsed = time - previousTime;
                // Camera input can change while the timeline is paused. Measure that movement over one preview frame.
                float scale = elapsed > 0 ? MotionPreview.MotionScale / elapsed :
                    previousCamera != camera ? MotionPreview.MotionScale / MotionPreview.FrameInterval : 0;
                if (reproject)
                {
                    previousCamera = MotionPreview.CameraAtTime(previousCamera, previousTime + motionStart);
                }
                var (previousView, _) = CameraView(previousCamera, skybox: false);
                var frame = MotionPreview.CreateFrame(view, previousView, Projection, motionTime, previousTime + motionStart, scale,
                    motionBlur || _scene.ImageEffect == ImageEffectPass.ObjectMotion, motionBlur || _motionVertices != null);
                motion = frame;
                if (_motionVertices is { } deformed)
                {
                    for (int i = 0; i < deformed.Length; i++)
                    {
                        var vertex = Sphere.Vertices[i];
                        var position = new NumericsVector3(vertex.Position.X, vertex.Position.Y, vertex.Position.Z);
                        // The Amplify CPU vertex programs consume the previous local position in NORMAL.
                        deformed[i] = vertex with
                        {
                            Position = new NumericsVector4(position * frame.Deformation, vertex.Position.W),
                            Normal = new NumericsVector4(position * frame.PreviousDeformation, 0)
                        };
                    }
                    _device.UpdateBuffer<Vertex>(_vertexBuffer, deformed);
                }
            }
            if (_scene.Geometry == ShaderPreviewGeometry.Particles)
            {
                Span<Vertex> particles = stackalloc Vertex[ParticleCount * 4];
                UpdateParticles(particles, view, time);
                _device.UpdateBuffer<Vertex>(_vertexBuffer, particles);
            }
            if (_lighting is { } lighting && (_lightingCamera != renderCamera ||
                (_scene.ImageEffect is ImageEffectPass.SunShafts or ImageEffectPass.SkinDeformation && _lightingTime != time) ||
                (MotionPreview.UsesUnityMotionTexture(_scene.ImageEffect) || motionBlur) && _lightingMotion != motion ||
                _lightingJitter != jitter))
            {
                lighting.RenderInputs(view, Projection, eye, time, motion, token, jitter);
                UploadCameraTextures(lighting.Textures);
                if (_scene.ImageEffect == ImageEffectPass.ExposureHistogram)
                {
                    UpdateExposureHistogram(lighting.Textures[ImageEffectPreview.MainTexture], token);
                }
                _lightingCamera = renderCamera;
                _lightingTime = time;
                _lightingMotion = motion;
                _lightingJitter = jitter;
            }
            if (_stereo is { } stereo && _lightingCamera != renderCamera)
            {
                stereo.RenderInputs(view, Projection, eye, token);
                UploadCameraTextures(stereo.Textures);
                _lightingCamera = renderCamera;
            }
            if (temporal && (!_historyReady || resetMotionHistory || time < _lastMotionTime))
            {
                _device.ClearBindings();
                var history = GetRenderTarget(TemporalHistory[_historyReadIndex]);
                _device.CopyColor(_textures[ImageEffectPreview.MainTexture].Image, history.Image, resolveMultisample: false);
            }
            if (_animatedEffect is { } effect)
            {
                effect.RenderInputs(camera, time, token);
                UploadCameraTextures(effect.Textures);
            }
            if (_scene.DepthBlitSamples != 0)
            {
                _device.ClearDepth(_depth, 0f);
            }
            else
            {
                _device.ClearFrame(_target, _depth, _frameSize, _showBackgroundPattern, background: (_animatedEffect == null && !_scene.FlatUvBake) ? 0.18f : 0f,
                    depthValue: _scene.Geometry == ShaderPreviewGeometry.UiElements ? 0f : 1f);
            }
            HashSet<string> capturedNames = [with(StringComparer.Ordinal)];
            var renderedTargets = new HashSet<ShaderPreviewRenderTarget>();
            bool pointsCollected = false;
            foreach (var operation in _scene.Operations)
            {
                token.ThrowIfCancellationRequested();
                _ = operation switch
                {
                    ShaderPreviewGrab grab => ExecuteGrab(grab),
                    ShaderPreviewCopyMip mipCopy => ExecuteCopyMip(mipCopy),
                    ShaderPreviewPresentSlice present => ExecutePresentSlice(present),
                    ShaderPreviewDispatch dispatch => ExecuteDispatch(dispatch),
                    ShaderPreviewDraw draw => ExecuteDraw(draw)
                };
            }
            _device.ClearBindings();
            if (_multisampled)
            {
                _device.CopyColor(_target, _resolved, resolveMultisample: true);
            }
            token.ThrowIfCancellationRequested();
            var pixels = _scene.DepthBlitSamples != 0 ? ReadDepthImage(renderCamera.Distance) :
                _device.ReadPixels(_resolved, _frameSize, _frameSize, PreviewTextureFormat.Rgba8Unorm);
            // The preview is already composited over its scene background unless alpha preservation is requested.
            if (!_scene.FlatUvBake && !_scene.PreserveAlpha)
            {
                for (int alpha = 3; alpha < pixels.Length; alpha += 4)
                {
                    pixels[alpha] = 255;
                }
            }
            token.ThrowIfCancellationRequested();
            if (motion.HasValue)
            {
                _lastMotionCamera = camera;
                _lastMotionTime = time;
            }
            if (temporal)
            {
                _historyReadIndex ^= 1;
                _historyReady = true;
            }
            return new ShaderPreviewFrame(_frameSize, _frameSize, pixels);

            bool ExecuteGrab(ShaderPreviewGrab grab)
            {
                if (grab.Once && capturedNames.Contains(grab.TextureName))
                {
                    return false;
                }
                _device.ClearBindings();
                if (!_grabs.TryGetValue(grab.TextureName, out var copy))
                {
                    copy = _device.CreateTexture(_colorCopyDesc);
                    _grabs.Add(grab.TextureName, copy);
                }
                _device.CopyColor(_target, copy, resolveMultisample: _multisampled);
                capturedNames.Add(grab.TextureName);
                if (!_grabSampler.IsValid)
                {
                    _grabSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                }
                return true;
            }

            bool ExecuteCopyMip(ShaderPreviewCopyMip mipCopy)
            {
                if (!renderedTargets.Contains(mipCopy.Source))
                {
                    throw new InvalidDataException($"Mip source '{mipCopy.Source.Name}' has not been rendered.");
                }
                _device.ClearBindings();
                _device.CopySubresource(GetRenderTarget(mipCopy.Source).Image, sourceMip: 0, sourceSlice: 0,
                    GetRenderTarget(mipCopy.Destination).Image, destinationMip: mipCopy.Mip, destinationSlice: 0);
                renderedTargets.Add(mipCopy.Destination);
                return true;
            }

            bool ExecutePresentSlice(ShaderPreviewPresentSlice present)
            {
                if (_multisampled || !_target.IsValid || !renderedTargets.Contains(present.Source))
                {
                    throw new InvalidDataException($"The preview cannot display '{present.Source.Name}[{present.Slice}]'.");
                }
                _device.ClearBindings();
                _device.CopySubresource(GetRenderTarget(present.Source).Image, sourceMip: 0, sourceSlice: present.Slice,
                    _target, destinationMip: 0, destinationSlice: 0);
                return true;
            }

            bool ExecuteDispatch(ShaderPreviewDispatch dispatch)
            {
                try
                {
                    DispatchKernel(dispatch);
                    foreach (var output in dispatch.Kernel.Outputs)
                    {
                        if (output.Dimension.HasValue)
                        {
                            renderedTargets.Add(dispatch.TextureOutputs![output.Name]);
                        }
                    }
                }
                catch (Exception error) when (error is NotSupportedException or InvalidOperationException or InvalidDataException)
                {
                    throw new InvalidOperationException($"{dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}. {error.Message}", error);
                }
                return true;
            }

            bool ExecuteDraw(ShaderPreviewDraw draw)
            {
                try
                {
                    DrawPass(draw);
                    if (draw.Output is { } output)
                    {
                        renderedTargets.Add(output);
                    }
                    if (draw.AdditionalOutputs is { Count: > 0 } extraOutputs)
                    {
                        foreach (var extra in extraOutputs)
                        {
                            renderedTargets.Add(extra);
                        }
                    }
                }
                catch (Exception error) when (error is NotSupportedException or InvalidOperationException or InvalidDataException)
                {
                    throw new InvalidOperationException($"{draw.Pass.ShaderName} · {draw.Pass.LightMode} {draw.Pass.PassName}. {error.Message}", error);
                }
                return true;
            }

            void DrawPass(ShaderPreviewDraw draw)
            {
                if (temporal)
                {
                    draw = draw with { Values = new Dictionary<string, NumericsVector4> { ["_Jitter"] = new(jitter, 0, 0) } };
                }
                LegacyShaderPreviewPass pass = draw.Pass;
                NumericsMatrix4x4? billboardTransform = null;
                NumericsVector4 billboardColor = default;
                if (draw.Billboard is { } billboard)
                {
                    if (!billboard.Project(view * Projection, time, out var transform, out billboardColor))
                    {
                        return;
                    }
                    billboardTransform = transform;
                }
                if (draw.PointPass == ShaderPreviewPointPass.Draw && !pointsCollected)
                {
                    throw new InvalidDataException("Bokeh points must be collected before drawing them.");
                }
                var geometryType = draw.Geometry ?? _scene.Geometry;
                bool usesSecondaryUv = geometryType == ShaderPreviewGeometry.Text ||
                    _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows;
                bool uiElements = geometryType == ShaderPreviewGeometry.UiElements;
                int outputArraySize = draw.Output?.ArraySize ?? 1;
                bool isBokehCollect = draw.PointPass == ShaderPreviewPointPass.Collect;
                bool includeGeometryStage = draw.PointPass == ShaderPreviewPointPass.Draw && pass.Geometry != null;
                int explicitOutputCount = (draw.Output != null ? 1 : 0) + (draw.AdditionalOutputs?.Count ?? 0);
                var passKey = new PassKey(pass, outputArraySize, isBokehCollect, includeGeometryStage, usesSecondaryUv,
                    uiElements, explicitOutputCount, draw.Output?.Format, draw.AdditionalOutputs, draw.ColorTargetBlends);
                if (!_passes.TryGetValue(passKey, out var gpu))
                {
                    var overrides = ReferenceEquals(_scene.OverridePass, pass) ? _scene.PreviewOverrides : null;
                    PreviewSpirv.ValidatePass(pass, overrides);
                    ValidateStage(pass.Vertex, ShaderPreviewProgramKind.Vertex, draw);
                    ValidateStage(pass.Fragment, ShaderPreviewProgramKind.Pixel, draw);
                    if (outputArraySize > 1)
                    {
                        RequireArrayOutput(pass.Vertex);
                    }
                    if (pass.Geometry is { } stage)
                    {
                        if (draw.PointPass != ShaderPreviewPointPass.Draw)
                        {
                            throw new NotSupportedException("The geometry stage requires a supported input topology.");
                        }
                        ValidateStage(stage, ShaderPreviewProgramKind.Geometry, draw);
                    }
                    ValidateTessellationStage(pass.Hull, ShaderPreviewProgramKind.Hull, draw);
                    ValidateTessellationStage(pass.Domain, ShaderPreviewProgramKind.Domain, draw);

                    var attributes = ExtractVertexAttributes(pass.Vertex, usesSecondaryUv, uiElements, overrides);
                    if (draw.ProceduralVertexCount != 0 && (attributes.Length != 0 || pass.Hull != null || pass.Geometry != null))
                    {
                        throw new NotSupportedException("The procedural preview draw requires a vertex-ID triangle list.");
                    }

                    int pixelColorTargets = CountPixelColorTargets(pass.Fragment, overrides);
                    int effectiveColorTargets = Math.Max(pixelColorTargets, temporal ? 2 : explicitOutputCount);
                    bool depthOnly = IsSpirV(pass.Fragment.Bytecode) && effectiveColorTargets == 0;
                    if (!depthOnly)
                        effectiveColorTargets = Math.Max(1, effectiveColorTargets);
                    if (effectiveColorTargets > _device.Capabilities.MaxColorAttachments)
                        throw new NotSupportedException($"The pass needs {effectiveColorTargets} color attachments.");

                    PreviewTextureFormat[]? targetFormats = null;
                    if (effectiveColorTargets > 1 || draw.Output != null)
                    {
                        targetFormats = new PreviewTextureFormat[effectiveColorTargets];
                        targetFormats[0] = draw.Output?.Format ?? PreviewTextureFormat.Rgba8Unorm;
                        for (int rt = 1; rt < effectiveColorTargets; rt++)
                        {
                            if (draw.AdditionalOutputs != null && rt - 1 < draw.AdditionalOutputs.Count)
                            {
                                targetFormats[rt] = draw.AdditionalOutputs[rt - 1].Format;
                            }
                            else
                            {
                                targetFormats[rt] = PreviewTextureFormat.Rgba16Float;
                            }
                        }
                    }

                    bool passMultisampled = (_multisampled && draw.Output == null) || _scene.DepthBlitSamples > 1;
                    var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                        Vertex: pass.Vertex,
                        Fragment: pass.Fragment,
                        State: pass.State,
                        VertexAttributes: attributes,
                        VertexStride: VertexStride,
                        Geometry: includeGeometryStage ? pass.Geometry : null,
                        Hull: pass.Hull,
                        Domain: pass.Domain,
                        Multisampled: passMultisampled,
                        DepthOnly: depthOnly,
                        OutputArraySize: outputArraySize,
                        HasSecondaryColorTarget: temporal || effectiveColorTargets > 1,
                        IsBokehCollect: isBokehCollect,
                        IsDepthBlit: _scene.DepthBlitSamples != 0,
                        DepthBlitSamples: checked((int)_scene.DepthBlitSamples),
                        ColorTargetCount: effectiveColorTargets,
                        ColorTargetFormats: targetFormats,
                        ColorTargetBlends: draw.ColorTargetBlends,
                        SpecializationConstants: overrides));

                    GpuGraphicsPipelineHandle depthBlitPipeline = default;
                    try
                    {
                        if (_scene.DepthBlitSamples != 0)
                        {
                            var depthCaptureState = new ShaderPreviewState
                            {
                                Cull = pass.State.Cull,
                                ZTest = ShaderPreviewDepth.GEqual,
                                ZWrite = true,
                                ZClip = pass.State.ZClip,
                                OffsetFactor = pass.State.OffsetFactor,
                                OffsetUnits = pass.State.OffsetUnits
                            };
                            depthBlitPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                                Vertex: pass.Vertex,
                                Fragment: null,
                                State: depthCaptureState,
                                VertexAttributes: attributes,
                                VertexStride: VertexStride,
                                Multisampled: _scene.DepthBlitSamples > 1,
                                DepthOnly: true,
                                IsDepthBlit: true,
                                DepthBlitSamples: checked((int)_scene.DepthBlitSamples), SpecializationConstants: overrides));
                        }

                        gpu = new GpuPass(pipeline, depthBlitPipeline, pass.Hull != null, attributes.Length != 0,
                            FindUnusedVertexTransform(pass), effectiveColorTargets);
                        _passes.Add(passKey, gpu);
                    }
                    catch
                    {
                        if (depthBlitPipeline.IsValid) _device.DestroyGraphicsPipeline(depthBlitPipeline);
                        if (pipeline.IsValid) _device.DestroyGraphicsPipeline(pipeline);
                        throw;
                    }
                }
                else if (draw.ProceduralVertexCount != 0 && (gpu.HasVertexAttributes || gpu.HasTessellation || pass.Geometry != null))
                {
                    throw new NotSupportedException("The procedural preview draw requires a vertex-ID triangle list.");
                }

                if (_scene.DepthBlitSamples != 0)
                {
                    // This blit's vertex stage transforms positions with the supplied view-projection matrix.
                    // Use it to rasterize the preview mesh into the camera's reversed-Z depth texture first.
                    _device.ClearBindings();
                    _device.ClearDepth(_depthInput.Image, 0f);
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: _depthInput.Image,
                        Pipeline: gpu.DepthBlitPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: _frameSize,
                        ViewportHeight: _frameSize));
                    var capture = draw with { Geometry = ShaderPreviewGeometry.Sphere };
                    int inputCount = BindDrawGeometry(capture, default);
                    BindStage(pass.Vertex, capture, _frameSize, ShaderPreviewProgramKind.Vertex, null, gpu.UnusedVertexParameter,
                        ReversedProjection);
                    _device.DrawIndexed(inputCount);
                }

                _device.ClearBindings();
                GpuTextureHandle targetTexture = _target;
                int size = draw.Viewport?.Size ?? _frameSize;
                int viewportHeight = draw.Output?.Height ?? size;
                if (draw.Output is { } output)
                {
                    targetTexture = GetRenderTarget(output).Image;
                    size = output.Size;
                    viewportHeight = output.Height;
                    _device.ClearColor(targetTexture, output.ClearColor);
                }
                GpuTextureHandle depthTexture = (draw.Output == null || (draw.UseSceneDepthForOutput && !_multisampled)) ? _depth : default;
                bool scratchMsaa = _multisampled && draw.Output == null;
                GpuTextureHandle secondaryTexture = temporal ? GetRenderTarget(TemporalHistory[_historyReadIndex ^ 1]).Image : default;
                GpuTextureHandle[]? additionalTargets = null;
                if (draw.AdditionalOutputs is { Count: > 0 } extraOutputs)
                {
                    var rt1 = GetRenderTarget(extraOutputs[0]).Image;
                    _device.ClearColor(rt1, extraOutputs[0].ClearColor);
                    secondaryTexture = rt1;
                    int totalSlots = Math.Max(gpu.ColorTargetCount, 1 + extraOutputs.Count);
                    if (totalSlots > 2)
                    {
                        additionalTargets = new GpuTextureHandle[totalSlots - 2];
                        for (int slot = 2; slot < totalSlots; slot++)
                        {
                            if (slot - 1 < extraOutputs.Count)
                            {
                                var extraTarget = extraOutputs[slot - 1];
                                var rtImg = GetRenderTarget(extraTarget).Image;
                                _device.ClearColor(rtImg, extraTarget.ClearColor);
                                additionalTargets[slot - 2] = rtImg;
                            }
                            else
                            {
                                var scratch = GetScratchMrtTarget(slot, size, viewportHeight, scratchMsaa);
                                _device.ClearColor(scratch, NumericsVector4.Zero);
                                additionalTargets[slot - 2] = scratch;
                            }
                        }
                    }
                }
                else if (gpu.ColorTargetCount > 1)
                {
                    if (!temporal)
                    {
                        secondaryTexture = GetScratchMrtTarget(1, size, viewportHeight, scratchMsaa);
                        _device.ClearColor(secondaryTexture, NumericsVector4.Zero);
                    }
                    if (gpu.ColorTargetCount > 2)
                    {
                        additionalTargets = new GpuTextureHandle[gpu.ColorTargetCount - 2];
                        for (int slot = 2; slot < gpu.ColorTargetCount; slot++)
                        {
                            var scratch = GetScratchMrtTarget(slot, size, viewportHeight, scratchMsaa);
                            _device.ClearColor(scratch, NumericsVector4.Zero);
                            additionalTargets[slot - 2] = scratch;
                        }
                    }
                }

                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: gpu.ColorTargetCount == 0 ? default : targetTexture,
                    DepthTarget: depthTexture,
                    Pipeline: gpu.Pipeline,
                    ViewportX: draw.Viewport?.X ?? 0,
                    ViewportY: draw.Viewport?.Y ?? 0,
                    ViewportWidth: size,
                    ViewportHeight: viewportHeight,
                    StencilReference: pass.State.Stencil?.Reference ?? 0,
                    SecondaryColorTarget: secondaryTexture,
                    AppendTarget: draw.PointPass == ShaderPreviewPointPass.Collect ? _bokehPoints : default,
                    AdditionalColorTargets: additionalTargets));

                int indexCount = 0;
                if (draw.ProceduralVertexCount > 0)
                {
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                }
                else
                {
                    indexCount = BindDrawGeometry(draw, billboardColor,
                        gpu.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList);
                }

                BindStage(pass.Vertex, draw, size, ShaderPreviewProgramKind.Vertex, billboardTransform, gpu.UnusedVertexParameter);
                BindStage(pass.Fragment, draw, size, ShaderPreviewProgramKind.Pixel, billboardTransform);
                if (pass.Hull is { } hull && pass.Domain is { } domain)
                {
                    BindStage(hull, draw, size, ShaderPreviewProgramKind.Hull, billboardTransform);
                    BindStage(domain, draw, size, ShaderPreviewProgramKind.Domain, billboardTransform);
                }
                if (draw.PointPass == ShaderPreviewPointPass.Draw)
                {
                    var geometry = pass.Geometry ?? throw new InvalidDataException("The bokeh draw has no geometry shader.");
                    BindStage(geometry, draw, size, ShaderPreviewProgramKind.Geometry, billboardTransform);
                    _device.DrawAppendPoints(_bokehPoints);
                }
                else if (draw.ProceduralVertexCount > 0)
                {
                    _device.DrawVertices(draw.ProceduralVertexCount);
                }
                else if (draw.SkyboxSide >= 0)
                {
                    _device.DrawIndexed(6, draw.SkyboxSide * 6);
                }
                else
                {
                    _device.DrawIndexed(indexCount);
                }
                if (draw.PointPass == ShaderPreviewPointPass.Collect)
                {
                    pointsCollected = true;
                }
            }

            void DispatchKernel(ShaderPreviewDispatch dispatch)
            {
                var kernel = dispatch.Kernel;
                const ShaderPreviewProgramKind kind = ShaderPreviewProgramKind.Compute;
                if (!_computeShaders.TryGetValue(kernel, out var pipeline))
                {
                    ValidateStage(kernel.Stage, kind, dispatch);
                    pipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel, SpecializationConstants: _scene.PreviewOverrides));
                    _computeShaders.Add(kernel, pipeline);
                }
                _device.ClearBindings();
                _device.BindComputePipeline(pipeline);
                BindStage(kernel.Stage, dispatch, _frameSize, kind, null);
                foreach (var binding in kernel.Outputs)
                {
                    if (!binding.Dimension.HasValue)
                    {
                        var buffer = dispatch.ComputeBuffers?.GetValueOrDefault(binding.Name)
                            ?? throw new InvalidDataException($"No writable resource is bound for '{binding.Name}'.");
                        var gpuBuffer = GetComputeBuffer(buffer);
                        if (dispatch.ClearOutputs)
                        {
                            _device.ClearComputeOutput(gpuBuffer);
                        }
                        _device.SetComputeOutput(binding.Slot, gpuBuffer);
                    }
                    else
                    {
                        var texture = dispatch.TextureOutputs?.GetValueOrDefault(binding.Name);
                        if (texture == null || texture.Dimension != binding.Dimension.Value)
                        {
                            throw new InvalidDataException($"No writable resource is bound for '{binding.Name}'.");
                        }
                        var gpuTexture = GetRenderTarget(texture).Image;
                        if (dispatch.ClearOutputs)
                        {
                            _device.ClearComputeOutput(gpuTexture);
                        }
                        _device.SetComputeOutput(binding.Slot, gpuTexture);
                    }
                }
                _device.Dispatch(GroupCount(dispatch.Width, kernel.ThreadsX), GroupCount(dispatch.Height, kernel.ThreadsY),
                    GroupCount(dispatch.Depth, kernel.ThreadsZ));

                static uint GroupCount(uint extent, uint threads)
                {
                    if (extent == 0 || (extent - 1) / threads >= 65535)
                    {
                        throw new NotSupportedException("The compute dispatch exceeds the Direct3D 11 group limits.");
                    }
                    return 1 + (extent - 1) / threads;
                }
            }

            void BindStage(ShaderPreviewStage stage, ShaderPreviewProgramOperation operation, int size, ShaderPreviewProgramKind kind,
                NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter = null,
                NumericsMatrix4x4? projection = null)
            {
                var buffers = new HashSet<int>();
                foreach (var buffer in stage.Buffers)
                {
                    token.ThrowIfCancellationRequested();
                    if (!buffers.Add(buffer.Slot))
                    {
                        throw new InvalidDataException($"Duplicate constant buffer binding b{buffer.Slot}.");
                    }
                    var data = operation is ShaderPreviewDraw draw
                        ? ShaderPreviewService.BindConstants(_scene, draw, buffer, view, projection ?? activeProjection, eye, size, capturedNames,
                            time, deltaTime, _lighting, _cameraTextures, motion, billboardTransform, unusedVertexParameter)
                        : ShaderPreviewService.BindComputeConstants(buffer, operation);
                    if (_constantBuffers.TryGetValue(buffer, out var gpuBuffer))
                    {
                        _device.UpdateBuffer<byte>(gpuBuffer, data);
                    }
                    else
                    {
                        gpuBuffer = _device.CreateBuffer<byte>(data, PreviewBufferKind.Constant, mutable: true);
                        _constantBuffers.Add(buffer, gpuBuffer);
                    }
                    _device.SetConstantBuffer(kind, buffer.Slot, gpuBuffer);
                }
                var slots = new HashSet<int>();
                _stageStructuredDecls.TryGetValue((stage, kind), out var declaredStructured);
                foreach (var binding in stage.StructuredBuffers)
                {
                    var resource = operation.ComputeBuffers?.GetValueOrDefault(binding.Name);
                    if (resource != null)
                    {
                        if (!slots.Add(binding.Slot))
                        {
                            throw new NotSupportedException($"Unsupported structured buffer '{binding.Name}'.");
                        }
                        _device.SetStructuredBuffer(kind, binding.Slot, GetComputeBuffer(resource));
                    }
                    else if (binding.Name == "pointBuffer" && operation is ShaderPreviewDraw { PointPass: ShaderPreviewPointPass.Draw } &&
                        kind == ShaderPreviewProgramKind.Vertex && _bokehPoints.IsValid && binding.Slot == 0 && slots.Add(binding.Slot))
                    {
                        _device.SetStructuredBuffer(kind, binding.Slot, _bokehPoints);
                    }
                    else if (binding.Name == ExposureHistogramPreview.BufferName && _scene.ImageEffect == ImageEffectPass.ExposureHistogram &&
                        _exposureHistogram.IsValid && binding.Slot == 0 && slots.Add(binding.Slot))
                    {
                        _device.SetStructuredBuffer(kind, binding.Slot, _exposureHistogram);
                    }
                    else if (slots.Add(binding.Slot))
                    {
                        int declaredStride = FindStructuredStride(declaredStructured, binding.Slot);
                        if ((operation.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                             _scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                            sbData != null)
                        {
                            SceneStructuredBufferReflection.ValidateUpload(stage, declaredStride, sbData);
                            var gpuSb = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                            _device.SetStructuredBuffer(kind, binding.Slot, gpuSb);
                        }
                        else
                        {
                            if (IsSpirV(stage.Bytecode))
                                throw new InvalidDataException($"Missing SPIR-V structured buffer '{binding.Name}'.");
                            var fallbackSb = GetOrCreateDefaultStructuredBuffer(declaredStride > 0 ? declaredStride : 16);
                            _device.SetStructuredBuffer(kind, binding.Slot, fallbackSb);
                        }
                    }
                }
                if (declaredStructured != null)
                {
                    foreach (var decl in declaredStructured)
                    {
                        if (slots.Add(decl.Slot))
                        {
                            if (IsSpirV(stage.Bytecode))
                                throw new InvalidDataException($"No Unity binding for SPIR-V structured buffer at {decl.Slot}.");
                            var fallbackSb = GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16);
                            _device.SetStructuredBuffer(kind, decl.Slot, fallbackSb);
                        }
                    }
                }
                var samplers = new Dictionary<int, (int Filter, int Wrap, int WrapV, int WrapW, int Anisotropy, float Bias, bool Comparison)>();
                foreach (var binding in stage.Textures)
                {
                    token.ThrowIfCancellationRequested();
                    if (!slots.Add(binding.Slot))
                    {
                        throw new InvalidDataException($"Duplicate texture register t{binding.Slot} for '{binding.Name}'.");
                    }
                    GpuTexture gpu;
                    (int Filter, int Wrap, int WrapV, int WrapW, int Anisotropy, float Bias, bool Comparison) sampling;
                    if (operation.Inputs?.TryGetValue(binding.Name, out var input) == true)
                    {
                        if ((operation is ShaderPreviewDraw drawOutput && input == drawOutput.Output) || !renderedTargets.Contains(input))
                        {
                            throw new InvalidDataException($"Render target '{input.Name}' is unavailable before this pass.");
                        }
                        gpu = GetRenderTarget(input);
                        sampling = (input.Filter, input.Wrap, input.Wrap, input.Wrap, 1, 0, false);
                    }
                    else if (capturedNames.Contains(binding.Name) && _grabs.TryGetValue(binding.Name, out var grab))
                    {
                        gpu = new GpuTexture(grab, _grabSampler);
                        sampling = (1, 1, 1, 1, 1, 0, false);
                    }
                    else if (temporal && binding.Name == TemporalAntialiasingPreview.HistoryTexture)
                    {
                        gpu = GetRenderTarget(TemporalHistory[_historyReadIndex]);
                        sampling = (1, 1, 1, 1, 1, 0, false);
                    }
                    else if (IsDepthBlitInput(binding.Name))
                    {
                        gpu = _depthInput;
                        sampling = (0, 1, 1, 1, 1, 0, false);
                    }
                    else
                    {
                        string name = operation.TextureSource(binding.Name);
                        var resources = _scene.CameraTextures.Contains(name) || ImageEffectPreview.ProvidesTexture(_scene.ImageEffect, name)
                            ? _cameraTextures! : _scene.Textures;
                        if (!resources.TryGetValue(name, out var texture))
                        {
                            throw new InvalidDataException($"Texture '{binding.Name}' is unavailable before this pass.");
                        }
                        sampling = (texture.Filter, texture.Wrap, texture.EffectiveWrapV, texture.EffectiveWrapW, texture.Anisotropy, texture.MipBias, texture.Comparison);
                        if (!_textures.TryGetValue(name, out gpu))
                        {
                            gpu = UploadTexture(_device, texture, name);
                            _textures.Add(name, gpu);
                        }
                    }
                    _device.SetTexture(kind, binding.Slot, gpu.Image);
                    if (binding.SamplerSlot >= 0)
                    {
                        if (samplers.TryGetValue(binding.SamplerSlot, out var shared) && shared != sampling)
                        {
                            if (_scene.PipelineKind == RenderPipelineKind.BuiltIn)
                            {
                                throw new NotSupportedException($"Conflicting sampler bindings for '{binding.Name}'.");
                            }
                            continue;
                        }
                        samplers[binding.SamplerSlot] = sampling;
                        _device.SetSampler(kind, binding.SamplerSlot, gpu.Sampler);
                    }
                }
                foreach (var binding in stage.InlineSamplers)
                {
                    if (!samplers.TryAdd(binding.Slot, (binding.Filter, binding.Wrap, binding.Wrap, binding.Wrap, 1, 0, binding.IsComparison)))
                    {
                        throw new InvalidDataException($"Conflicting inline sampler at s{binding.Slot}.");
                    }
                    var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                    if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                    {
                        sampler = _device.CreateSampler(new PreviewSamplerDesc(binding.Filter, binding.Wrap, Comparison: binding.IsComparison));
                        _inlineSamplers.Add(settings, sampler);
                    }
                    _device.SetSampler(kind, binding.Slot, sampler);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _device.Dispose();
        }
        finally
        {
            _passes.Clear();
            _textures.Clear();
            _grabs.Clear();
            _renderTargets.Clear();
            _constantBuffers.Clear();
            _computeShaders.Clear();
            _computeBuffers.Clear();
            _inlineSamplers.Clear();
            _drawMeshes.Clear();
            _scratchMrtTargets.Clear();
            _stageStructuredDecls.Clear();
            _namedStructuredBuffers.Clear();
            _defaultStructuredBuffers.Clear();
            _billboardVertices = default;
            _grabSampler = default;
            _exposureHistogram = default;
            _lightingCamera = null;
            _lightingMotion = null;
            _lastMotionCamera = null;
            if (_motionVertices != null)
            {
                Array.Clear(_motionVertices);
            }
        }
    }

    private GpuComputeBufferHandle GetComputeBuffer(ShaderPreviewComputeBuffer buffer)
    {
        if (!_computeBuffers.TryGetValue(buffer, out var resource))
        {
            if (buffer.Count <= 0 || buffer.Stride is < 4 or > 2048 || (buffer.Stride & 3) != 0)
            {
                throw new InvalidDataException($"Invalid structured buffer layout for '{buffer.Name}'.");
            }
            resource = _device.CreateComputeBuffer(buffer.Count, buffer.Stride);
            _computeBuffers.Add(buffer, resource);
        }
        return resource;
    }

    private bool IsDepthBlitInput(string name) => _scene.DepthBlitSamples != 0 && name == ImageEffectPreview.MainTexture;

    private byte[] ReadDepthImage(float cameraDistance)
    {
        var pixels = _device.ReadPixels(_depth, _frameSize, _frameSize, PreviewTextureFormat.Depth32Float);
        var depths = MemoryMarshal.Cast<byte, float>(pixels);
        var parameters = BuiltInLightingPreview.DepthParameters(reversedDepth: true);
        const float near = ShaderPreviewCamera.Near;
        float range = Math.Clamp(cameraDistance * 2, near + 1, ShaderPreviewCamera.Far) - near;
        for (int i = 0; i < depths.Length; i++)
        {
            float eyeDepth = 1 / (parameters.Z * depths[i] + parameters.W);
            float linearDepth = Math.Clamp((eyeDepth - near) / range, 0, 1);
            byte shade = (byte)MathF.Round(255 * (1 - linearDepth));
            int offset = i * 4;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
        }
        return pixels;
    }

    private (Vertex[] Vertices, uint[] Indices) GetMesh(ShaderPreviewGeometry geometry) => geometry switch
    {
        ShaderPreviewGeometry.Particles => (new Vertex[ParticleCount * 4], ParticleIndices),
        ShaderPreviewGeometry.Plane => Plane,
        ShaderPreviewGeometry.UnitQuad => UnitQuad,
        ShaderPreviewGeometry.UiElements => UiQuad,
        ShaderPreviewGeometry.Terrain => BuildTerrainMesh(_scene.TerrainMesh ??
            throw new InvalidDataException("The terrain preview has no heightfield mesh.")),
        ShaderPreviewGeometry.Text => TextPlane,
        ShaderPreviewGeometry.ScreenQuad => _scene.ImageEffect == ImageEffectPass.GlobalFog ? FogQuad : ScreenQuad,
        ShaderPreviewGeometry.Skybox or ShaderPreviewGeometry.Volume => Skybox,
        ShaderPreviewGeometry.Sphere => Sphere,
        _ => throw new ArgumentOutOfRangeException(nameof(geometry))
    };

    private int BindDrawGeometry(ShaderPreviewDraw draw, NumericsVector4 billboardColor,
        PreviewPrimitiveTopology topology = PreviewPrimitiveTopology.TriangleList)
    {
        var mesh = (Vertices: _vertexBuffer, Indices: _indexBuffer, Count: _indexCount);
        if (draw.Billboard.HasValue)
        {
            Span<Vertex> vertices = stackalloc Vertex[4];
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i] = ScreenQuad.Vertices[i] with { Color = billboardColor };
            }
            if (!_billboardVertices.IsValid)
            {
                _billboardVertices = _device.CreateBuffer<Vertex>(vertices, PreviewBufferKind.Vertex, mutable: true);
            }
            else
            {
                _device.UpdateBuffer<Vertex>(_billboardVertices, vertices);
            }
            mesh.Vertices = _billboardVertices;
        }
        else
        {
            var key = (Geometry: draw.Geometry ?? _scene.Geometry, Color: draw.VertexColor);
            if (key.Geometry != _scene.Geometry || key.Color.HasValue)
            {
                if (!_drawMeshes.TryGetValue(key, out mesh))
                {
                    var (vertices, indices) = GetMesh(key.Geometry);
                    if (key.Color is { } color)
                    {
                        vertices = Array.ConvertAll(vertices, vertex => vertex with { Color = color });
                    }
                    mesh = (_device.CreateBuffer<Vertex>(vertices, PreviewBufferKind.Vertex),
                        _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index), indices.Length);
                    _drawMeshes.Add(key, mesh);
                }
            }
        }
        _device.SetGeometry(mesh.Vertices, mesh.Indices, VertexStride, topology);
        return mesh.Count;
    }

    internal static (NumericsMatrix4x4 View, NumericsVector3 Eye) CameraView(ShaderPreviewCamera camera, bool skybox)
    {
        var eye = new NumericsVector3(MathF.Sin(camera.Yaw) * MathF.Cos(camera.Pitch), MathF.Sin(camera.Pitch),
            MathF.Cos(camera.Yaw) * MathF.Cos(camera.Pitch)) * camera.Distance;
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        if (skybox)
        {
            view.Translation = NumericsVector3.Zero;
        }
        else
        {
            var pan = new NumericsVector3(camera.Pan, 0);
            eye -= NumericsVector3.TransformNormal(pan, NumericsMatrix4x4.Transpose(view));
            view.Translation += pan;
        }
        return (view, eye);
    }

    private static bool IsSpirV(ReadOnlySpan<byte> bytecode) => PreviewSpirv.IsModule(bytecode);

    internal static bool? UsesVertexNormal(ShaderPreviewStage stage)
    {
        var bytecode = stage.Bytecode;
        if (IsSpirV(bytecode))
        {
            return PreviewSpirv.UsesNormal(PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Vertex).Interface, stage.VertexChannels);
        }
        var signature = FindChunk(bytecode, "ISGN"u8);
        int count = ReadSignatureCount(signature);
        for (int i = 0; i < count; i++)
        {
            if (ReadSemantic(signature, 8 + i * 24).Equals("NORMAL", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static ShaderPreviewParameter? FindUnusedVertexTransform(LegacyShaderPreviewPass pass)
    {
        if (IsSpirV(pass.Vertex.Bytecode) || IsSpirV(pass.Fragment.Bytecode) ||
            pass.Geometry != null || pass.Hull != null || pass.Fragment.Textures.Length != 0 || pass.Fragment.Buffers.Length != 0 ||
            pass.State is not { Blend: true, Source: ShaderPreviewBlend.Zero, Destination: ShaderPreviewBlend.One })
        {
            return null;
        }

        foreach (var buffer in pass.Vertex.Buffers)
        {
            if (buffer.Parameters.Length != 1 ||
                buffer.Parameters[0] is not { Type: 0, IsMatrix: false, Rows: 1, Columns: 4, ArraySize: 1 } parameter ||
                parameter.Offset < 0 || parameter.Offset > buffer.Size - 16 || parameter.Offset % 16 != 0 ||
                !parameter.Name.EndsWith("_ST", StringComparison.Ordinal))
            {
                continue;
            }

            var inputs = FindChunk(pass.Fragment.Bytecode, "ISGN"u8);
            int inputCount = ReadSignatureCount(inputs);
            for (int i = 0; i < inputCount; i++)
            {
                if (inputs[8 + i * 24 + 21] != 0)
                {
                    return null;
                }
            }

            var outputs = FindChunk(pass.Vertex.Bytecode, "OSGN"u8);
            int outputCount = ReadSignatureCount(outputs);
            var program = FindChunk(pass.Vertex.Bytecode, "SHDR"u8, "SHEX"u8);
            for (int i = 0; i < outputCount; i++)
            {
                int start = 8 + i * 24;
                if (ReadSemantic(outputs, start).Equals("TEXCOORD", StringComparison.OrdinalIgnoreCase) &&
                    ReadUInt(outputs, start + 8) == 0 &&
                    ReadsOnlyForUv(program, (uint)buffer.Slot, (uint)(parameter.Offset / 16), ReadUInt(outputs, start + 16)))
                {
                    return parameter;
                }
            }
        }
        return null;
    }

    // A vertex-only UV transform is unnecessary when the pixel shader consumes no varyings.
    // Prove that its constant flows directly to TEXCOORD, using only straight-line SM4 arithmetic.
    private static bool ReadsOnlyForUv(ReadOnlySpan<byte> program, uint slot, uint register, uint uvOutput)
    {
        const uint output = 2, immediateValue = 4, constantBuffer = 8;
        const uint add = 0, mad = 50, move = 54, multiply = 56, ret = 62;
        bool found = false;
        int offset = 8;
        while (offset < program.Length)
        {
            uint token = ReadUInt(program, offset);
            uint opcode = token & 0x7ff;
            int bytes = (int)((token >> 24) & 0x7f) * 4;
            if (bytes < 4 || bytes > program.Length - offset || (token & 0x80000000u) != 0)
            {
                return false;
            }
            var instruction = program.Slice(offset + 4, bytes - 4);
            offset += bytes;
            if (opcode is 89 or 95 or 101 or 103 or 104) // Constant buffer, input, output, system output, temps.
            {
                continue;
            }
            if (opcode == ret)
            {
                return found && instruction.IsEmpty && offset == program.Length;
            }
            int operands = opcode switch { add or multiply => 3, mad => 4, move => 2, _ => 0 };
            if (operands == 0)
            {
                return false;
            }
            bool readsTransform = false, writesUv = false;
            for (int operandIndex = 0; operandIndex < operands; operandIndex++)
            {
                if (instruction.Length < sizeof(uint))
                {
                    return false;
                }
                uint operand = ReadUInt(instruction, 0);
                uint type = (operand >> 12) & 0xff;
                int dimensions = (int)((operand >> 20) & 3);
                if ((operand & 0xffc00000u) != 0 || (operandIndex > 0 && type == output))
                {
                    return false;
                }
                int words = type switch
                {
                    0 or 1 or output when dimensions == 1 => 2,
                    immediateValue when dimensions == 0 && (operand & 3) == 1 => 2,
                    immediateValue when dimensions == 0 && (operand & 3) == 2 => 5,
                    constantBuffer when dimensions == 2 => 3,
                    _ => 0
                };
                if (words == 0 || instruction.Length < words * sizeof(uint))
                {
                    return false;
                }
                writesUv |= operandIndex == 0 && type == output && ReadUInt(instruction, 4) == uvOutput;
                readsTransform |= type == constantBuffer && ReadUInt(instruction, 4) == slot && ReadUInt(instruction, 8) == register;
                instruction = instruction[(words * sizeof(uint))..];
            }
            if (!instruction.IsEmpty || (readsTransform && (opcode != mad || !writesUv)))
            {
                return false;
            }
            found |= readsTransform;
        }
        return false;
    }

    private GpuTexture GetRenderTarget(ShaderPreviewRenderTarget target)
    {
        if (!_renderTargets.TryGetValue(target, out var resource))
        {
            var usage = PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget |
                PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination |
                (target.UnorderedAccess ? PreviewTextureUsage.UnorderedAccess : PreviewTextureUsage.None);
            var image = _device.CreateTexture(new PreviewTextureDesc(
                Width: target.Size,
                Height: target.Height,
                Format: target.Format,
                Usage: usage,
                Dimension: target.Dimension,
                MipLevels: target.MipLevels,
                ArraySize: target.ArraySize));
            GpuSamplerHandle sampler = default;
            try
            {
                sampler = _device.CreateSampler(new PreviewSamplerDesc(target.Filter, target.Wrap));
                resource = new GpuTexture(image, sampler);
                _renderTargets.Add(target, resource);
            }
            catch
            {
                if (sampler.IsValid) _device.DestroySampler(sampler);
                if (image.IsValid) _device.DestroyTexture(image);
                throw;
            }
        }
        return resource;
    }

    private void UploadCameraTextures(IReadOnlyDictionary<string, ShaderPreviewTexture> textures)
    {
        _device.ClearBindings();
        foreach (var (name, texture) in textures)
        {
            if (!_textures.TryGetValue(name, out var gpu))
            {
                _textures.Add(name, UploadTexture(_device, texture, name, mutable: !texture.Comparison));
            }
            else if (!texture.Comparison)
            {
                int pitch = checked(texture.Width * texture.BytesPerBlock);
                int sliceBytes = checked(pitch * texture.Height);
                for (int slice = 0; slice < texture.ArraySize; slice++)
                {
                    _device.UpdateTexture2D(gpu.Image, texture.Pixels.AsSpan(slice * sliceBytes, sliceBytes), pitch, arraySlice: slice, mipLevel: 0);
                }
            }
        }
    }

    private void UpdateExposureHistogram(ShaderPreviewTexture source, CancellationToken token)
    {
        Span<uint> bins = stackalloc uint[ExposureHistogramPreview.BinCount];
        ExposureHistogramPreview.Count(source, bins, token);
        if (!_exposureHistogram.IsValid)
        {
            _exposureHistogram = _device.CreateBuffer<uint>(bins, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
        }
        else
        {
            _device.UpdateBuffer<uint>(_exposureHistogram, bins);
        }
    }

    private GpuTextureHandle GetScratchMrtTarget(int slot, int width, int height, bool multisampled)
    {
        var key = (slot, width, height, multisampled);
        if (!_scratchMrtTargets.TryGetValue(key, out var handle))
        {
            handle = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                SampleCount: multisampled ? 4 : 1));
            _scratchMrtTargets.Add(key, handle);
        }
        return handle;
    }

    private GpuBufferHandle GetOrCreateNamedStructuredBuffer(string name, ShaderPreviewStructuredBufferData data, int declaredStride)
    {
        int stride = declaredStride > 0 ? declaredStride : Math.Max(4, data.Stride);
        string cacheKey = $"{name}@{stride}";
        if (!_namedStructuredBuffers.TryGetValue(cacheKey, out var handle))
        {
            byte[] payload = data.Data;
            if (payload.Length == 0 || payload.Length % stride != 0)
            {
                int alignedBytes = Math.Max(stride, ((payload.Length + stride - 1) / stride) * stride);
                var padded = new byte[alignedBytes];
                payload.AsSpan(0, Math.Min(payload.Length, alignedBytes)).CopyTo(padded);
                payload = padded;
            }
            handle = _device.CreateBuffer(payload, PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: stride);
            _namedStructuredBuffers.Add(cacheKey, handle);
        }
        return handle;
    }

    private GpuBufferHandle GetOrCreateDefaultStructuredBuffer(int stride)
    {
        int normalizedStride = Math.Max(4, (stride + 3) & ~3);
        if (!_defaultStructuredBuffers.TryGetValue(normalizedStride, out var handle))
        {
            const int defaultElementCount = 64;
            var zeros = new byte[checked(defaultElementCount * normalizedStride)];
            handle = _device.CreateBuffer(zeros, PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: normalizedStride);
            _defaultStructuredBuffers.Add(normalizedStride, handle);
        }
        return handle;
    }

    private static int FindStructuredStride((int Slot, int Stride)[]? decls, int slot)
    {
        if (decls != null)
        {
            for (int i = 0; i < decls.Length; i++)
            {
                if (decls[i].Slot == slot)
                {
                    return decls[i].Stride;
                }
            }
        }
        return 0;
    }

    internal static int CountPixelColorTargets(ShaderPreviewStage stage, IReadOnlyList<PreviewSpecializationConstantOverride>? overrides = null)
    {
        var bytecode = stage.Bytecode;
        if (IsSpirV(bytecode))
        {
            return PreviewSpirv.Attachments(PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Pixel, overrides).Interface).Extent;
        }
        var signature = FindChunk(bytecode, "OSGN"u8);
        int outputs = ReadSignatureCount(signature);
        int maxIndex = -1;
        for (int i = 0; i < outputs; i++)
        {
            int start = 8 + i * 24;
            string semantic = ReadSemantic(signature, start);
            if (semantic.Equals("SV_Target", StringComparison.OrdinalIgnoreCase))
            {
                int index = checked((int)ReadUInt(signature, start + 4));
                if (index > maxIndex)
                {
                    maxIndex = index;
                }
            }
        }
        return maxIndex + 1;
    }

    internal readonly record struct GpuTexture(GpuTextureHandle Image, GpuSamplerHandle Sampler);

    private readonly record struct PassKey(
        LegacyShaderPreviewPass Pass,
        int OutputArraySize,
        bool IsBokehCollect,
        bool IncludeGeometryStage,
        bool UsesSecondaryUv,
        bool UiElements,
        int ExplicitOutputCount,
        PreviewTextureFormat? PrimaryFormat,
        IReadOnlyList<ShaderPreviewRenderTarget>? AdditionalOutputs,
        IReadOnlyList<PreviewRenderTargetBlendDesc>? ColorBlends);

    private readonly record struct GpuPass(
        GpuGraphicsPipelineHandle Pipeline,
        GpuGraphicsPipelineHandle DepthBlitPipeline,
        bool HasTessellation,
        bool HasVertexAttributes,
        ShaderPreviewParameter? UnusedVertexParameter,
        int ColorTargetCount);

    internal static GpuTexture UploadTexture(IShaderPreviewDevice device, ShaderPreviewTexture texture, string name, bool mutable = false, bool generateMips = false)
    {
        if (texture.Dimension == ShaderPreviewTextureDimension.TextureCubeArray && (texture.ArraySize < 6 || texture.ArraySize % 6 != 0))
        {
            throw new InvalidDataException($"Cubemap array texture '{name}' requires an array size that is a positive multiple of 6.");
        }
        int subresourcesCount = texture.MipCount * texture.ArraySize;
        var levels = new PreviewTextureSubresource[subresourcesCount];
        int consumed = 0;
        for (int index = 0; index < subresourcesCount; index++)
        {
            int mip = index % texture.MipCount;
            int width = Math.Max(1, texture.Width >> mip);
            int height = Math.Max(1, texture.Height >> mip);
            int blockWidth = PreviewTextureFormatInfo.GetBlockWidth(texture.Format);
            int blockHeight = PreviewTextureFormatInfo.GetBlockHeight(texture.Format);
            int columns = texture.BlockCompressed ? (width + blockWidth - 1) / blockWidth : width;
            int rows = texture.BlockCompressed ? (height + blockHeight - 1) / blockHeight : height;
            int pitch = checked(texture.BytesPerBlock * columns);
            int slicePitch = checked(rows * pitch);
            int length = checked(slicePitch * Math.Max(1, texture.VolumeDepth >> mip));
            if (consumed > texture.Pixels.Length - length)
            {
                throw new InvalidDataException($"Incomplete mip data for texture '{name}'.");
            }
            levels[index] = new PreviewTextureSubresource(consumed, length, pitch, slicePitch);
            consumed += length;
        }
        if (consumed != texture.Pixels.Length)
        {
            throw new InvalidDataException($"Unexpected data after the mips for texture '{name}'.");
        }
        bool shouldGenerateMips = generateMips
            && texture.Dimension == ShaderPreviewTextureDimension.Texture2D
            && texture.MipCount <= 1
            && texture.ArraySize == 1
            && !texture.BlockCompressed
            && (texture.Width > 1 || texture.Height > 1);
        var image = device.CreateTexture(new PreviewTextureDesc(
            Width: texture.Width,
            Height: texture.Height,
            Format: texture.Format,
            Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | (mutable ? PreviewTextureUsage.CopyDestination : PreviewTextureUsage.None),
            Dimension: texture.Dimension,
            MipLevels: texture.MipCount,
            ArraySize: texture.ArraySize,
            Depth: Math.Max(1, texture.VolumeDepth),
            SampleCount: 1,
            Mutable: mutable,
            Srgb: texture.Srgb,
            GenerateMips: shouldGenerateMips), texture.Pixels, levels);
        GpuSamplerHandle sampler = default;
        try
        {
            sampler = device.CreateSampler(new PreviewSamplerDesc(
                texture.Filter,
                texture.Wrap,
                texture.Anisotropy,
                texture.MipBias,
                texture.Comparison,
                WrapV: texture.WrapV,
                WrapW: texture.WrapW));
            return new GpuTexture(image, sampler);
        }
        catch
        {
            if (sampler.IsValid) device.DestroySampler(sampler);
            if (image.IsValid) device.DestroyTexture(image);
            throw;
        }
    }

    private void ValidateStage(ShaderPreviewStage stage, ShaderPreviewProgramKind kind, ShaderPreviewProgramOperation operation)
    {
        byte[] bytecode = stage.Bytecode;
        if (IsSpirV(bytecode))
        {
            var values = operation is ShaderPreviewDraw current && !ReferenceEquals(current.Pass, _scene.OverridePass)
                ? null : _scene.PreviewOverrides;
            var info = PreviewSpirv.Resolve(stage, kind, values).Interface;
            if (stage.StructuredBuffers.Length > 0)
                _stageStructuredDecls[(stage, kind)] = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(info);
            if (!_device.Capabilities.SupportsNativeSpirV &&
                !(kind == ShaderPreviewProgramKind.Compute ? _device.TranslatesSpirvCompute : _device.TranslatesSpirvGraphics))
                throw new NotSupportedException($"The selected device cannot execute SPIR-V {kind}.");
            if (kind == ShaderPreviewProgramKind.Pixel)
            {
                var outputs = PreviewSpirv.Attachments(info);
                outputs.Validate(_device.Capabilities.MaxColorAttachments);
                if (_scene.ImageEffect == ImageEffectPass.TemporalAntialiasing && !outputs.Locations.Contains(1))
                    throw new NotSupportedException("The temporal pass has no history render target output.");
                if (_scene.DepthBlitSamples != 0 && !outputs.Depth)
                    throw new NotSupportedException("The depth blit pass has no fragment depth output.");
            }
            if (operation is ShaderPreviewDispatch dispatch)
            {
                var kernel = dispatch.Kernel;
                if (!_device.Capabilities.SupportsCompute || info.WorkgroupSize.Length != 3 ||
                    info.WorkgroupSize[0] != kernel.ThreadsX || info.WorkgroupSize[1] != kernel.ThreadsY ||
                    info.WorkgroupSize[2] != kernel.ThreadsZ)
                    throw new InvalidDataException("SPIR-V compute workgroup does not match the serialized kernel or device.");
                PreviewSpirv.ValidateBindings(stage, info, kernel);
            }
            return;
        }
        ReadOnlySpan<byte> program = FindChunk(bytecode, "SHDR"u8, "SHEX"u8);
        uint version = ReadUInt(program, 0);
        if (version >> 16 != (uint)kind || ((version >> 4) & 15) is not (4 or 5) ||
            program.Length % 4 != 0 || ReadUInt(program, 4) != program.Length / 4)
        {
            throw new InvalidDataException("DXBC contains an unexpected Direct3D 11 stage or program length.");
        }
        ValidateResources(program, stage, kind, operation);
        if (kind == ShaderPreviewProgramKind.Pixel)
        {
            var signature = FindChunk(bytecode, "OSGN"u8);
            int outputs = ReadSignatureCount(signature);
            int maxTargets = Math.Min(8, Math.Max(1, _device.Capabilities.MaxColorAttachments));
            bool historyOutput = false, depthOutput = false;
            for (int i = 0; i < outputs; i++)
            {
                int start = 8 + i * 24;
                string semantic = ReadSemantic(signature, start);
                uint index = ReadUInt(signature, start + 4);
                bool color = semantic.Equals("SV_Target", StringComparison.OrdinalIgnoreCase);
                if (color && index < (uint)maxTargets)
                {
                    if (index == 1 && _scene.ImageEffect == ImageEffectPass.TemporalAntialiasing)
                    {
                        historyOutput = true;
                    }
                }
                else if (semantic.Equals("SV_Depth", StringComparison.OrdinalIgnoreCase) ||
                         semantic.Equals("SV_DepthGreaterEqual", StringComparison.OrdinalIgnoreCase) ||
                         semantic.Equals("SV_DepthLessEqual", StringComparison.OrdinalIgnoreCase))
                {
                    depthOutput = true;
                }
                else if (semantic.Equals("SV_Coverage", StringComparison.OrdinalIgnoreCase))
                {
                    // Allowed pixel coverage mask output.
                }
                else
                {
                    throw new NotSupportedException($"Unsupported DXBC pixel output '{semantic}{index}'.");
                }
            }
            if (_scene.ImageEffect == ImageEffectPass.TemporalAntialiasing && !historyOutput)
            {
                throw new NotSupportedException("The temporal pass has no history render target output.");
            }
            if (_scene.DepthBlitSamples != 0 && !depthOutput)
            {
                throw new NotSupportedException("The depth blit pass has no SV_Depth output.");
            }
        }
    }

    internal static bool NeedsFragmentInDepthPass(ShaderPreviewStage stage)
    {
        var bytecode = stage.Bytecode;
        if (IsSpirV(bytecode))
        {
            var query = PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Pixel);
            var outputs = PreviewSpirv.Attachments(query.Interface);
            return outputs.Depth || outputs.Coverage ||
                query.Functions.Any(f => f.Instructions.Any(i => i.Op is 99 or >= 228 and <= 242 or 252 or 4416 or 5380)) ||
                query.Interface.Resources.Any(r => r.Usage != global::AssetStudio.Shaders.SpirV.ShaderUsage.Declared &&
                    r.Access != global::AssetStudio.Shaders.SpirV.ShaderAccess.Read);
        }
        // Depth-only programs can omit their output signature entirely. The executable
        // declarations describe depth and coverage even in stripped player bytecode.
        var program = FindChunk(bytecode, "SHDR"u8, "SHEX"u8);
        for (int offset = 8; offset < program.Length;)
        {
            uint token = ReadUInt(program, offset);
            uint words = InstructionWords(program, offset, token);
            uint opcode = token & 0x7ff;
            if (opcode is Dxbc.DxbcOpcode.Discard or Dxbc.DxbcOpcode.DclUavTyped or Dxbc.DxbcOpcode.DclUavRaw or Dxbc.DxbcOpcode.DclUavStructured)
                return true;
            if (opcode is Dxbc.DxbcOpcode.DclOutput or Dxbc.DxbcOpcode.DclOutputSgv or Dxbc.DxbcOpcode.DclOutputSiv)
            {
                if (words < 2) throw new InvalidDataException("Invalid DXBC output declaration.");
                if ((token & 0x80000000u) != 0 || (ReadUInt(program, offset + 4) >> 12 & 255) != (uint)Dxbc.DxbcOperandType.Output)
                    return true;
            }
            offset += checked((int)words * sizeof(uint));
        }
        return false;
    }

    private void ValidateTessellationStage(ShaderPreviewStage? stage, ShaderPreviewProgramKind kind, ShaderPreviewDraw draw)
    {
        if (stage == null)
        {
            return;
        }
        ValidateStage(stage, kind, draw);
        if (IsSpirV(stage.Bytecode))
        {
            var modes = PreviewSpirv.Resolve(stage, kind).Interface.Modes;
            bool trianglePatch = kind == ShaderPreviewProgramKind.Hull
                ? modes.Any(m => m.Count >= 3 && m[1] == 26 && m[2] == 3)
                : modes.Any(m => m.Count >= 2 && m[1] == 22);
            if (!trianglePatch)
                throw new NotSupportedException("The preview requires triangle patches with three control points.");
            return;
        }
        var program = FindChunk(stage.Bytecode, "SHDR"u8, "SHEX"u8);
        const uint declareInputControlPoints = 147, declareOutputControlPoints = 148, declareDomain = 149;
        const uint triangleDomain = 2;
        uint input = 0, output = 0, domain = 0;
        for (int offset = 8; offset < program.Length;)
        {
            uint token = ReadUInt(program, offset);
            uint value = (token >> 11) & 0x3f;
            switch (token & 0x7ff)
            {
                case declareInputControlPoints: input = value; break;
                case declareOutputControlPoints: output = value; break;
                case declareDomain: domain = value; break;
            }
            offset += (int)InstructionWords(program, offset, token) * 4;
        }
        if (input != 3 || domain != triangleDomain || (kind == ShaderPreviewProgramKind.Hull && output != 3))
        {
            throw new NotSupportedException("The preview supports tessellation of triangle patches with three control points.");
        }
    }

    private void RequireArrayOutput(ShaderPreviewStage vertex)
    {
        if (IsSpirV(vertex.Bytecode))
        {
            if (!PreviewSpirv.Resolve(vertex, ShaderPreviewProgramKind.Vertex).Interface.Outputs.Any(v =>
                    v.BuiltIn == 9 && v.Usage == global::AssetStudio.Shaders.SpirV.ShaderUsage.Used))
                throw new NotSupportedException("The vertex shader does not select a render target array slice.");
            _device.RequireVertexRenderTargetArrayIndex();
            return;
        }
        var signature = FindChunk(vertex.Bytecode, "OSGN"u8);
        int count = ReadSignatureCount(signature);
        for (int i = 0; i < count; i++)
        {
            if (ReadSemantic(signature, 8 + i * 24).Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase))
            {
                _device.RequireVertexRenderTargetArrayIndex();
                return;
            }
        }
        throw new NotSupportedException("The vertex shader does not select a render target array slice.");
    }

    private void ValidateResources(ReadOnlySpan<byte> program, ShaderPreviewStage stage, ShaderPreviewProgramKind kind,
        ShaderPreviewProgramOperation operation)
    {
        // Unity can strip RDEF. Compare the actual SM4/5 resource declarations with Unity's metadata.
        const uint declareTexture = 88, declareBuffer = 89, declareSampler = 90;
        var draw = operation as ShaderPreviewDraw;
        var dispatch = operation as ShaderPreviewDispatch;
        var declaredOutputs = dispatch == null ? null : new HashSet<uint>();
        List<(int Slot, int Stride)>? structuredDecls = null;
        bool hasThreadGroup = false;
        int offset = 8;
        while (offset < program.Length)
        {
            uint token = ReadUInt(program, offset);
            uint opcode = token & 0x7ff;
            uint words = InstructionWords(program, offset, token);
            if (opcode is declareTexture or declareBuffer or declareSampler)
            {
                uint expectedWords = opcode == declareSampler ? 3u : 4u;
                if (words != expectedWords || (token & 0x80000000) != 0)
                {
                    throw new NotSupportedException("Unsupported DXBC resource declaration.");
                }
                uint operand = ReadUInt(program, offset + 4);
                uint dimensions = opcode == declareBuffer ? 2u : 1u;
                if (((operand >> 20) & 3) != dimensions || (operand & 0x9fc00000) != 0)
                {
                    throw new NotSupportedException("DXBC resource declarations must use immediate register indices.");
                }
                uint slot = ReadUInt(program, offset + 8);
                uint flags = (token >> 11) & 0x1f;
                uint samples = (token >> 16) & 0x7f;
                bool bound = opcode switch
                {
                    declareTexture => Array.Exists(stage.Textures, texture => texture.Slot == slot && flags == (texture.Dimension switch
                    {
                        ShaderPreviewTextureDimension.Texture2D when IsDepthBlitInput(texture.Name) && _scene.DepthBlitSamples > 1 =>
                            kind == ShaderPreviewProgramKind.Pixel && texture.SamplerSlot < 0 &&
                            (samples == 0 || samples == _scene.DepthBlitSamples) ? 4u : 0u,
                        _ => ResourceDimension(texture.Dimension)
                    })),
                    declareSampler => Array.Exists(stage.Textures, texture => texture.SamplerSlot == slot &&
                        (flags == ((_lighting?.Textures.TryGetValue(texture.Name, out var lightingTexture) == true && lightingTexture.Comparison) ||
                                   (_scene.Textures.TryGetValue(operation.TextureSource(texture.Name), out var sceneTexture) && sceneTexture.Comparison)
                                   ? 1u : 0u) || _scene.PipelineKind != RenderPipelineKind.BuiltIn))
                        || flags is 0 or 1 && Array.Exists(stage.InlineSamplers, sampler => sampler.Slot == slot),
                    _ => ReadUInt(program, offset + 12) is var count && count is > 0 and <= 4096 &&
                         Array.Exists(stage.Buffers, buffer => buffer.Slot == slot && ((buffer.Size + 15) & ~15) >= count * 16)
                };
                if (!bound)
                {
                    if (opcode == declareTexture && flags is 4 or 9)
                    {
                        throw new NotSupportedException($"Direct3D 11 texture t{slot} requires a compatible multisampled scene input.");
                    }
                    throw new NotSupportedException($"The DXBC resource at register {slot} is incompatible or has no Unity binding.");
                }
            }
            else if (opcode == 155 && dispatch != null) // dcl_thread_group
            {
                if (words != 4 || hasThreadGroup || ReadUInt(program, offset + 4) != dispatch.Kernel.ThreadsX ||
                    ReadUInt(program, offset + 8) != dispatch.Kernel.ThreadsY || ReadUInt(program, offset + 12) != dispatch.Kernel.ThreadsZ)
                {
                    throw new InvalidDataException("The compute thread group does not match the serialized kernel.");
                }
                hasThreadGroup = true;
            }
            else if (opcode == 156 && dispatch != null) // dcl_uav_typed
            {
                const uint float4ReturnType = 0x5555;
                uint dimension = (token >> 11) & 0x1fff;
                if (words != 4 || (token & 0x80000000) != 0 ||
                    ReadUInt(program, offset + 12) != float4ReturnType)
                {
                    throw new NotSupportedException("Unsupported compute writable texture declaration.");
                }
                uint slot = ReadUInt(program, offset + 8);
                if (!declaredOutputs!.Add(slot) || !Array.Exists(dispatch.Kernel.Outputs, item =>
                    item.Slot == slot && item.Dimension is { } type && ResourceDimension(type) == dimension &&
                    dispatch.TextureOutputs?.GetValueOrDefault(item.Name) is { UnorderedAccess: true } target && target.Dimension == type))
                {
                    throw new NotSupportedException($"No writable texture is bound at compute slot u{slot}.");
                }
            }
            else if (opcode is 158 or 162)
            {
                bool supported = false;
                if (words == 4 && (token & 0x80000000) == 0)
                {
                    uint stride = ReadUInt(program, offset + 12), slot = ReadUInt(program, offset + 8);
                    if (opcode == 162 && stride is >= 4 and <= 4096 && (stride & 3) == 0)
                    {
                        structuredDecls ??= [];
                        structuredDecls.Add((checked((int)slot), checked((int)stride)));
                    }
                    supported = opcode switch
                    {
                        158 when dispatch != null => (token & 0x00fff800) == 0 && declaredOutputs!.Add(slot) &&
                            Array.Exists(dispatch.Kernel.Outputs, item => item.Slot == slot && item.Dimension == null &&
                                MatchesBuffer(item.Name, stride)),
                        158 => stride == BokehPointStride && slot == 1 && draw?.PointPass == ShaderPreviewPointPass.Collect &&
                            kind == ShaderPreviewProgramKind.Pixel,
                        162 when operation.ComputeBuffers != null && Array.Exists(stage.StructuredBuffers,
                            item => item.Slot == slot && MatchesBuffer(item.Name, stride)) => true,
                        162 when _scene.ImageEffect == ImageEffectPass.ExposureHistogram && stride == sizeof(uint) && slot == 0 &&
                            Array.Exists(stage.StructuredBuffers, item => item is { Name: ExposureHistogramPreview.BufferName, Slot: 0 }) => true,
                        162 when stride == BokehPointStride && slot == 0 && draw?.PointPass == ShaderPreviewPointPass.Draw &&
                            kind == ShaderPreviewProgramKind.Vertex && Array.Exists(stage.StructuredBuffers, item => item is { Name: "pointBuffer", Slot: 0 }) => true,
                        // Generic StructuredBuffer (e.g. URP _AdditionalLightsBuffer, Forward+ urp_ZBinBuffer/urp_TileBuffer, or Custom SRP buffer).
                        162 when dispatch == null && stride is >= 4 and <= 4096 && (stride & 3) == 0 => true,
                        _ => false
                    };
                }
                if (!supported)
                {
                    throw new NotSupportedException("The structured buffer has no matching resource in the preview pass.");
                }
            }
            else if (opcode is 156 or 157 or 161)
            {
                throw new NotSupportedException("Shader preview does not support DXBC UAV, raw, or structured resources.");
            }
            offset += (int)words * 4;
        }
        if (structuredDecls is { Count: > 0 })
        {
            _stageStructuredDecls[(stage, kind)] = structuredDecls.ToArray();
        }
        if (dispatch != null && (!hasThreadGroup || declaredOutputs!.Count != dispatch.Kernel.Outputs.Length))
        {
            throw new InvalidDataException("The compute program does not match the serialized thread group or outputs.");
        }

        bool MatchesBuffer(string name, uint stride) =>
            operation.ComputeBuffers?.TryGetValue(name, out var buffer) == true && buffer.Stride == stride;
    }

    private static uint InstructionWords(ReadOnlySpan<byte> program, int offset, uint token)
    {
        const uint customData = 53;
        bool custom = (token & 0x7ff) == customData;
        uint words = custom ? ReadUInt(program, offset + 4) : (token >> 24) & 0x7f;
        if (words == 0 || words > (program.Length - offset) / 4 || (custom && words < 2))
        {
            throw new InvalidDataException("Invalid DXBC instruction length.");
        }
        return words;
    }

    private static uint ResourceDimension(ShaderPreviewTextureDimension dimension) => dimension switch
    {
        ShaderPreviewTextureDimension.Texture2D => 3,
        ShaderPreviewTextureDimension.Texture3D => 5,
        ShaderPreviewTextureDimension.Cube => 6,
        ShaderPreviewTextureDimension.Texture2DArray => 8,
        ShaderPreviewTextureDimension.TextureCubeArray => 10,
        _ => throw new InvalidDataException($"Unsupported DXBC texture dimension '{dimension}'.")
    };

    internal static PreviewVertexAttribute[] ExtractVertexAttributes(ShaderPreviewStage stage, bool usesSecondaryUv, bool uiElements,
        IReadOnlyList<PreviewSpecializationConstantOverride>? overrides = null) =>
        IsSpirV(stage.Bytecode)
            ? PreviewSpirv.Attributes(PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Vertex, overrides).Interface,
                stage.VertexChannels, usesSecondaryUv, uiElements)
            : ExtractVertexAttributes(stage.Bytecode, usesSecondaryUv, uiElements);

    internal static PreviewVertexAttribute[] ExtractVertexAttributes(byte[] bytecode, bool usesSecondaryUv, bool uiElements)
    {
        const int ZeroFallbackOffset = 176; // Uv7 defaults to (0, 0, 0, 0) for both float4 and uint4 reads.
        if (IsSpirV(bytecode))
        {
            return ExtractVertexAttributes(new ShaderPreviewStage(bytecode, [], []), usesSecondaryUv, uiElements);
        }
        var signature = FindChunk(bytecode, "ISGN"u8);
        int count = ReadSignatureCount(signature);
        var attributes = new List<PreviewVertexAttribute>(count);
        for (int i = 0; i < count; i++)
        {
            int start = 8 + i * 24;
            string name = ReadSemantic(signature, start);
            uint semanticIndex = ReadUInt(signature, start + 4);
            uint systemValue = ReadUInt(signature, start + 8);
            uint componentType = ReadUInt(signature, start + 12);
            if ((systemValue == 6 || name.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase)) ||
                (systemValue == 8 || name.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (systemValue != 0 || componentType is not (1 or 2 or 3))
            {
                throw new NotSupportedException($"Unsupported DXBC vertex input '{name}{semanticIndex}'.");
            }
            string upperName = name.ToUpperInvariant();
            int offset = upperName switch
            {
                "POSITION" => semanticIndex == 0 ? 0 : ZeroFallbackOffset,
                "NORMAL" => semanticIndex == 0 ? 16 : ZeroFallbackOffset,
                "TANGENT" => semanticIndex == 0 ? 32 : ZeroFallbackOffset,
                "BINORMAL" => ZeroFallbackOffset,
                "COLOR" => semanticIndex == 0 ? 48 : ZeroFallbackOffset,
                "TEXCOORD" when semanticIndex >= 8 => ZeroFallbackOffset,
                "TEXCOORD" when uiElements || semanticIndex >= 2 => 64 + (int)semanticIndex * 16,
                "TEXCOORD" => usesSecondaryUv && semanticIndex == 1 ? 80 : 64,
                "BLENDWEIGHT" or "BLENDWEIGHTS" => semanticIndex == 0 ? 192 : ZeroFallbackOffset,
                "BLENDINDICES" => semanticIndex == 0
                    ? (componentType == 3 ? 224 : 208)
                    : ZeroFallbackOffset,
                _ => throw new NotSupportedException($"Unsupported DXBC vertex attribute '{name}'.")
            };
            byte mask = (byte)(signature[start + 20] & 0x0F);
            int components = (mask & 0x08) != 0 ? 4
                : (mask & 0x04) != 0 ? 3
                : (mask & 0x02) != 0 ? 2
                : (mask & 0x01) != 0 ? 1
                : 0;
            if (components == 0)
            {
                continue;
            }
            var attrFormat = componentType is 1 or 2
                ? PreviewVertexAttributeFormat.UInt32
                : PreviewVertexAttributeFormat.Float;
            attributes.Add(new PreviewVertexAttribute(name, (int)semanticIndex, offset, components, attrFormat));
        }
        return attributes.ToArray();
    }

    private static ReadOnlySpan<byte> FindChunk(ReadOnlySpan<byte> bytecode, ReadOnlySpan<byte> name, ReadOnlySpan<byte> alternative = default)
    {
        if (bytecode.Length < 32 || !bytecode[..4].SequenceEqual("DXBC"u8) || ReadUInt(bytecode, 24) != bytecode.Length)
        {
            throw new InvalidDataException("Invalid DXBC container size or signature.");
        }
        uint count = ReadUInt(bytecode, 28);
        if (count > 64 || count * 4 > bytecode.Length - 32)
        {
            throw new InvalidDataException("Invalid DXBC chunk table.");
        }
        ReadOnlySpan<byte> match = default;
        for (int i = 0; i < count; i++)
        {
            uint offset = ReadUInt(bytecode, 32 + 4 * i);
            if (offset < 32 + count * 4 || offset > bytecode.Length - 8)
            {
                throw new InvalidDataException("Invalid DXBC chunk offset.");
            }
            var chunk = bytecode[(int)offset..];
            uint length = ReadUInt(chunk, 4);
            if (length > chunk.Length - 8)
            {
                throw new InvalidDataException("Invalid DXBC chunk length.");
            }
            if (chunk[..4].SequenceEqual(name) || chunk[..4].SequenceEqual(alternative))
            {
                if (!match.IsEmpty || length == 0)
                {
                    throw new InvalidDataException("The DXBC program contains an empty or duplicate required chunk.");
                }
                match = chunk.Slice(8, (int)length);
            }
        }
        return !match.IsEmpty ? match : throw new NotSupportedException($"Missing DXBC chunk '{Encoding.ASCII.GetString(name)}'.");
    }

    private static int ReadSignatureCount(ReadOnlySpan<byte> signature)
    {
        uint count = ReadUInt(signature, 0);
        if (signature.Length < 8 || count > 32 || count * 24 > signature.Length - 8)
        {
            throw new InvalidDataException("Invalid DXBC signature.");
        }
        return (int)count;
    }

    private static string ReadSemantic(ReadOnlySpan<byte> signature, int start)
    {
        uint offset = ReadUInt(signature, start);
        if (offset >= signature.Length)
        {
            throw new InvalidDataException("Invalid DXBC semantic offset.");
        }
        var name = signature[(int)offset..];
        int length = name.IndexOf((byte)0);
        if (length is <= 0 or > 64)
        {
            throw new InvalidDataException("Invalid DXBC semantic name.");
        }
        return Encoding.ASCII.GetString(name[..length]);
    }

    private static uint ReadUInt(ReadOnlySpan<byte> data, int offset) =>
        offset <= data.Length - 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) : throw new EndOfStreamException("Truncated DXBC data.");

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Vertex(
        NumericsVector4 Position,
        NumericsVector4 Normal,
        NumericsVector4 Tangent,
        NumericsVector4 Color,
        NumericsVector4 Uv,
        NumericsVector4 Uv1 = default,
        NumericsVector4 Uv2 = default,
        NumericsVector4 Uv3 = default,
        NumericsVector4 Uv4 = default,
        NumericsVector4 Uv5 = default,
        NumericsVector4 Uv6 = default,
        NumericsVector4 Uv7 = default,
        NumericsVector4 BlendWeights = default,
        NumericsVector4 BlendIndices = default,
        NumericsVector4 BlendIndicesFloat = default);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly record struct PositionUv0Vertex(
        NumericsVector3 Position,
        NumericsVector2 Uv0);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly record struct ShadingVertex(
        NumericsVector3 Normal,
        NumericsVector4 Tangent,
        uint ColorRgba8,
        NumericsVector2 Uv1,
        uint Padding = 0);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly record struct UInt4(uint X, uint Y, uint Z, uint W);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly record struct ExtendedVertex(
        NumericsVector4 ColorHdr,
        NumericsVector4 Uv0Ext,
        NumericsVector4 Uv1Ext,
        NumericsVector4 Uv2,
        NumericsVector4 Uv3,
        NumericsVector4 Uv4,
        NumericsVector4 Uv5,
        NumericsVector4 Uv6,
        NumericsVector4 Uv7,
        NumericsVector4 BoneWeights,
        UInt4 BoneIndices);

    internal sealed record PrepackedSplitSceneMesh(
        PositionUv0Vertex[] Stream0,
        ShadingVertex[] Stream1,
        ExtendedVertex[]? Stream2,
        uint[] Indices,
        NumericsVector3 LocalMin,
        NumericsVector3 LocalMax)
    {
        internal bool IsExtended => Stream2 != null;
    }

    internal static PrepackedSplitSceneMesh BuildDirectSplitSceneMesh(
        AssetStudio.Mesh mesh,
        int firstSubMesh = 0,
        int subMeshCount = 0) =>
        BuildDirectSplitSceneMesh(mesh, firstSubMesh, subMeshCount, positionOverride: null, normalOverride: null);

    internal static PrepackedSplitSceneMesh BuildDirectSplitSceneMesh(
        AssetStudio.Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        float[]? positionOverride,
        float[]? normalOverride)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        mesh.EnsureProcessed();
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        bool deformedFrame = positionOverride != null;
        var sourceVertices = positionOverride ?? mesh.m_Vertices;
        int posStride = positionOverride != null ? 3 : mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int vCount = Math.Min(mesh.m_VertexCount, sourceVertices.Length / posStride);
        if (vCount <= 0)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        var sourceNormals = normalOverride ?? mesh.m_Normals;
        int normStride = normalOverride != null ? 3 : mesh.m_Normals != null && mesh.m_Normals.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        bool hasNormals = sourceNormals != null && sourceNormals.Length >= vCount * normStride;

        int uvStride = mesh.Uv0Stride;
        int[]? sourceVertexIndices = null;
        uint[]? indices = null;
        if (subMeshCount > 0 && mesh.m_SubMeshes is { Length: > 1 })
        {
            indices = ExtractMeshSubMeshIndicesUInt(mesh, firstSubMesh, subMeshCount, vCount, filterNonFiniteUv0: uvStride != 0, uvStride);
            if (indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }
            if (indices.Length < (long)vCount * 3)
            {
                sourceVertexIndices = CompactSubMeshIndicesUInt(indices, vCount);
            }
        }
        else
        {
            bool hasInvalidUv0 = false;
            if (uvStride != 0)
            {
                for (int v = 0; v < vCount; v++)
                {
                    if (!mesh.HasFiniteUv0(v, uvStride))
                    {
                        hasInvalidUv0 = true;
                        break;
                    }
                }
            }

            indices = ExtractMeshSubMeshIndicesUInt(mesh, firstSubMesh, subMeshCount, vCount, hasInvalidUv0, uvStride);
            if (indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }
        }

        int packedVertexCount = sourceVertexIndices?.Length ?? vCount;
        if (packedVertexCount == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        int meshVertexCount = mesh.m_VertexCount;
        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var skin = mesh.m_Skin;
        bool hasSkin = skin is { Length: > 0 };

        var channels = new (float[]? Values, int Stride)[8];
        if (meshVertexCount > 0)
        {
            for (int channel = 0; channel < channels.Length; channel++)
            {
                var values = mesh.GetUV(channel);
                if (values == null || values.Length == 0 || values.Length % meshVertexCount != 0)
                {
                    continue;
                }
                int stride = values.Length / meshVertexCount;
                if (stride is < 1 or > 4)
                {
                    continue;
                }
                channels[channel] = (values, stride);
            }
        }

        bool isExtended = CheckRequiresExtendedStream(
            packedVertexCount,
            meshVertexCount,
            sourceVertexIndices,
            channels,
            colors,
            hasColors,
            skin,
            hasSkin);

        var stream0 = new PositionUv0Vertex[packedVertexCount];
        var stream1 = new ShadingVertex[packedVertexCount];
        var stream2 = isExtended ? new ExtendedVertex[packedVertexCount] : null;
        bool[]? validAuthoredTangents = hasTangents ? new bool[packedVertexCount] : null;
        bool anyMissingTangent = !hasTangents;
        int validNormalCount = 0;

        var localMin = new NumericsVector3(float.PositiveInfinity);
        var localMax = new NumericsVector3(float.NegativeInfinity);

        var (uv0Values, uv0ChStride) = channels[0];
        var (uv1Values, uv1ChStride) = channels[1];

        for (int v = 0; v < packedVertexCount; v++)
        {
            int srcV = sourceVertexIndices != null ? sourceVertexIndices[v] : v;
            bool validSource = (uint)srcV < (uint)meshVertexCount;

            int po = srcV * posStride;
            float vx = sourceVertices[po + 0];
            float vy = sourceVertices[po + 1];
            float vz = sourceVertices[po + 2];
            float rhX = float.IsFinite(vx) ? -vx : 0f;
            float rhY = float.IsFinite(vy) ? vy : 0f;
            float rhZ = float.IsFinite(vz) ? vz : 0f;
            var pos = new NumericsVector3(-rhX, rhY, rhZ);
            localMin = NumericsVector3.Min(localMin, pos);
            localMax = NumericsVector3.Max(localMax, pos);

            float rhNx = 0f, rhNy = 1f, rhNz = 0f;
            if (hasNormals)
            {
                int no = srcV * normStride;
                float nx = sourceNormals![no + 0];
                float ny = sourceNormals[no + 1];
                float nz = sourceNormals[no + 2];
                if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                {
                    float lenSq = nx * nx + ny * ny + nz * nz;
                    if (lenSq > 1e-8f)
                    {
                        float invLen = 1f / MathF.Sqrt(lenSq);
                        rhNx = -nx * invLen;
                        rhNy = ny * invLen;
                        rhNz = nz * invLen;
                        validNormalCount++;
                    }
                }
            }
            var normal = new NumericsVector3(-rhNx, rhNy, rhNz);

            var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
            if (hasTangents && validSource)
            {
                int to = srcV * 4;
                float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                    && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                {
                    tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
                    validAuthoredTangents![v] = true;
                }
                else
                {
                    anyMissingTangent = true;
                }
            }

            var color = NumericsVector4.One;
            if (hasColors && validSource)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    color = new NumericsVector4(cr, cg, cb, ca);
                }
            }

            NumericsVector4 uv0 = default;
            if (uv0Values != null && validSource)
            {
                uv0 = ReadUvChannelVector4(uv0Values, uv0ChStride, srcV);
            }
            else if (uvStride != 0 && mesh.HasFiniteUv0(srcV, uvStride))
            {
                int uo = srcV * uvStride;
                uv0 = new NumericsVector4(mesh.m_UV0![uo + 0], mesh.m_UV0[uo + 1], 0f, 0f);
            }

            NumericsVector4 uv1 = uv1Values != null && validSource
                ? ReadUvChannelVector4(uv1Values, uv1ChStride, srcV)
                : default;

            stream0[v] = new PositionUv0Vertex(pos, new NumericsVector2(uv0.X, uv0.Y));
            stream1[v] = new ShadingVertex(normal, tangent, PackColorRgba8(color), new NumericsVector2(uv1.X, uv1.Y));

            if (stream2 != null)
            {
                NumericsVector4 uv2 = channels[2].Values != null && validSource ? ReadUvChannelVector4(channels[2].Values!, channels[2].Stride, srcV) : default;
                NumericsVector4 uv3 = channels[3].Values != null && validSource ? ReadUvChannelVector4(channels[3].Values!, channels[3].Stride, srcV) : default;
                NumericsVector4 uv4 = channels[4].Values != null && validSource ? ReadUvChannelVector4(channels[4].Values!, channels[4].Stride, srcV) : default;
                NumericsVector4 uv5 = channels[5].Values != null && validSource ? ReadUvChannelVector4(channels[5].Values!, channels[5].Stride, srcV) : default;
                NumericsVector4 uv6 = channels[6].Values != null && validSource ? ReadUvChannelVector4(channels[6].Values!, channels[6].Stride, srcV) : default;
                NumericsVector4 uv7 = channels[7].Values != null && validSource ? ReadUvChannelVector4(channels[7].Values!, channels[7].Stride, srcV) : default;

                ReadSkinAttributes(skin, hasSkin, validSource, srcV, out var weights, out var indicesAsUint, out var indicesAsFloat);
                UInt4 boneIndices = indicesAsUint != default
                    ? new UInt4(
                        BitConverter.SingleToUInt32Bits(indicesAsUint.X),
                        BitConverter.SingleToUInt32Bits(indicesAsUint.Y),
                        BitConverter.SingleToUInt32Bits(indicesAsUint.Z),
                        BitConverter.SingleToUInt32Bits(indicesAsUint.W))
                    : indicesAsFloat != default
                        ? new UInt4(
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.X)),
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.Y)),
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.Z)),
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.W)))
                        : default;

                stream2[v] = new ExtendedVertex(
                    color,
                    uv0,
                    uv1,
                    uv2,
                    uv3,
                    uv4,
                    uv5,
                    uv6,
                    uv7,
                    weights,
                    boneIndices);
            }
        }

        if (validNormalCount == 0)
        {
            ComputeSmoothNormalsSplit(stream0, stream1, indices);
        }
        else if (!deformedFrame)
        {
            EnsureTriangleWindingMatchesVertexNormalsSplit(stream0, stream1, indices);
        }

        if (anyMissingTangent)
        {
            SynthesizeUvSpaceTangentsSplit(stream0, stream1, indices, validAuthoredTangents);
        }

        if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
        {
            localMin = new NumericsVector3(-0.5f);
            localMax = new NumericsVector3(0.5f);
        }

        return new PrepackedSplitSceneMesh(stream0, stream1, stream2, indices, localMin, localMax);
    }

    internal static PrepackedSplitSceneMesh BuildDirectSplitSceneMeshFromInterleaved(
        float[] interleavedRightHanded,
        int[] indicesRightHanded,
        float[]? uv1 = null)
    {
        ArgumentNullException.ThrowIfNull(interleavedRightHanded);
        ArgumentNullException.ThrowIfNull(indicesRightHanded);

        int vertexCount = interleavedRightHanded.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        var indices = new uint[indicesRightHanded.Length / 3 * 3];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = (uint)indicesRightHanded[i];
        }

        if (vertexCount == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        bool hasUv1 = uv1 != null && uv1.Length >= vertexCount * 2;
        var stream0 = new PositionUv0Vertex[vertexCount];
        var stream1 = new ShadingVertex[vertexCount];
        var localMin = new NumericsVector3(float.PositiveInfinity);
        var localMax = new NumericsVector3(float.NegativeInfinity);

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            var pos = new NumericsVector3(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2]);
            if (float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z))
            {
                localMin = NumericsVector3.Min(localMin, pos);
                localMax = NumericsVector3.Max(localMax, pos);
            }

            var n = new NumericsVector3(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5]);
            float nLenSq = n.LengthSquared();
            var normal = float.IsFinite(nLenSq) && nLenSq > 1e-8f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;
            var uv0 = new NumericsVector2(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7]);
            var uv1Vec = hasUv1 ? new NumericsVector2(uv1![v * 2], uv1[v * 2 + 1]) : default;

            stream0[v] = new PositionUv0Vertex(pos, uv0);
            stream1[v] = new ShadingVertex(normal, new NumericsVector4(1f, 0f, 0f, 1f), 0xFFFFFFFFu, uv1Vec);
        }

        var tan1 = new NumericsVector3[vertexCount];
        var tan2 = new NumericsVector3[vertexCount];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)vertexCount || i1 >= (uint)vertexCount || i2 >= (uint)vertexCount)
            {
                continue;
            }

            var e1 = stream0[i1].Position - stream0[i0].Position;
            var e2 = stream0[i2].Position - stream0[i0].Position;
            var dUv1 = stream0[i1].Uv0 - stream0[i0].Uv0;
            var dUv2 = stream0[i2].Uv0 - stream0[i0].Uv0;
            float det = dUv1.X * dUv2.Y - dUv2.X * dUv1.Y;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-8f)
            {
                continue;
            }

            float invDet = 1f / det;
            var sDir = (e1 * dUv2.Y - e2 * dUv1.Y) * invDet;
            var tDir = (e2 * dUv1.X - e1 * dUv2.X) * invDet;
            if (!float.IsFinite(sDir.X) || !float.IsFinite(sDir.Y) || !float.IsFinite(sDir.Z)
                || !float.IsFinite(tDir.X) || !float.IsFinite(tDir.Y) || !float.IsFinite(tDir.Z))
            {
                continue;
            }

            tan1[i0] += sDir;
            tan1[i1] += sDir;
            tan1[i2] += sDir;
            tan2[i0] += tDir;
            tan2[i1] += tDir;
            tan2[i2] += tDir;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            var n = stream1[v].Normal;
            var t = tan1[v];
            t -= n * NumericsVector3.Dot(n, t);
            float tLenSq = t.LengthSquared();
            float handedness = 1f;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-8f)
            {
                t /= MathF.Sqrt(tLenSq);
                float hDot = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2[v]);
                handedness = float.IsFinite(hDot) && hDot < 0f ? -1f : 1f;
            }
            else
            {
                var axis = MathF.Abs(n.X) < 0.9f ? NumericsVector3.UnitX : NumericsVector3.UnitY;
                t = NumericsVector3.Normalize(NumericsVector3.Cross(n, axis));
            }

            stream1[v] = stream1[v] with { Tangent = new NumericsVector4(t.X, t.Y, t.Z, handedness) };
        }

        if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
        {
            localMin = new NumericsVector3(-0.5f);
            localMax = new NumericsVector3(0.5f);
        }

        return new PrepackedSplitSceneMesh(stream0, stream1, Stream2: null, indices, localMin, localMax);
    }

    internal static PrepackedSplitSceneMesh BuildDirectSplitSceneMesh(ReadOnlySpan<Vertex> vertices, uint[] indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        PackSplitStreams(vertices, out var stream0, out var stream1, out var stream2, out _);
        var localMin = new NumericsVector3(float.PositiveInfinity);
        var localMax = new NumericsVector3(float.NegativeInfinity);
        for (int i = 0; i < stream0.Length; i++)
        {
            var p = stream0[i].Position;
            if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
            {
                localMin = NumericsVector3.Min(localMin, p);
                localMax = NumericsVector3.Max(localMax, p);
            }
        }
        if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
        {
            localMin = new NumericsVector3(-0.5f);
            localMax = new NumericsVector3(0.5f);
        }

        return new PrepackedSplitSceneMesh(stream0, stream1, stream2, indices, localMin, localMax);
    }

    private static NumericsVector4 ReadUvChannelVector4(float[] values, int stride, int vertexIndex)
    {
        NumericsVector4 coordinate = default;
        int baseIdx = vertexIndex * stride;
        for (int c = 0; c < stride; c++)
        {
            float val = values[baseIdx + c];
            coordinate[c] = float.IsFinite(val) ? val : 0f;
        }
        return coordinate;
    }

    private static void ReadSkinAttributes(
        AssetStudio.BoneWeights4[]? skin,
        bool hasSkin,
        bool validSource,
        int srcV,
        out NumericsVector4 weights,
        out NumericsVector4 indicesAsUint,
        out NumericsVector4 indicesAsFloat)
    {
        weights = NumericsVector4.UnitX;
        indicesAsUint = default;
        indicesAsFloat = default;
        if (hasSkin && validSource && srcV < skin!.Length && skin[srcV] is { } bones
            && bones.weight != null && bones.boneIndex != null)
        {
            int count = Math.Min(4, Math.Min(bones.weight.Length, bones.boneIndex.Length));
            if (count > 0)
            {
                weights = default;
                for (int c = 0; c < count; c++)
                {
                    float bw = bones.weight[c];
                    weights[c] = float.IsFinite(bw) ? bw : 0f;
                    int bi = bones.boneIndex[c];
                    indicesAsFloat[c] = bi;
                    indicesAsUint[c] = BitConverter.Int32BitsToSingle(bi);
                }
            }
        }
    }

    private static bool CheckRequiresExtendedStream(
        int packedVertexCount,
        int meshVertexCount,
        int[]? sourceVertexIndices,
        (float[]? Values, int Stride)[] channels,
        float[]? colors,
        bool hasColors,
        AssetStudio.BoneWeights4[]? skin,
        bool hasSkin)
    {
        bool hasUv2To7 = false;
        for (int ch = 2; ch < 8; ch++)
        {
            if (channels[ch].Values != null)
            {
                hasUv2To7 = true;
                break;
            }
        }
        bool hasUv0Ext = channels[0].Values != null && channels[0].Stride > 2;
        bool hasUv1Ext = channels[1].Values != null && channels[1].Stride > 2;
        if (!hasUv2To7 && !hasUv0Ext && !hasUv1Ext && !hasColors && !hasSkin)
        {
            return false;
        }

        for (int v = 0; v < packedVertexCount; v++)
        {
            int srcV = sourceVertexIndices != null ? sourceVertexIndices[v] : v;
            if ((uint)srcV >= (uint)meshVertexCount)
            {
                continue;
            }

            if (hasUv2To7)
            {
                for (int ch = 2; ch < 8; ch++)
                {
                    var (values, stride) = channels[ch];
                    if (values == null)
                    {
                        continue;
                    }
                    int baseIdx = srcV * stride;
                    for (int c = 0; c < stride; c++)
                    {
                        float val = values[baseIdx + c];
                        if (float.IsFinite(val) && val != 0f)
                        {
                            return true;
                        }
                    }
                }
            }

            if (hasUv0Ext)
            {
                var (values, stride) = channels[0];
                int baseIdx = srcV * stride;
                for (int c = 2; c < stride; c++)
                {
                    float val = values![baseIdx + c];
                    if (float.IsFinite(val) && val != 0f)
                    {
                        return true;
                    }
                }
            }

            if (hasUv1Ext)
            {
                var (values, stride) = channels[1];
                int baseIdx = srcV * stride;
                for (int c = 2; c < stride; c++)
                {
                    float val = values![baseIdx + c];
                    if (float.IsFinite(val) && val != 0f)
                    {
                        return true;
                    }
                }
            }

            if (hasColors)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    if (!IsExactRgba8Unorm(new NumericsVector4(cr, cg, cb, ca)))
                    {
                        return true;
                    }
                }
            }

            if (hasSkin)
            {
                ReadSkinAttributes(skin, hasSkin, validSource: true, srcV, out var weights, out var indicesAsUint, out var indicesAsFloat);
                if (indicesAsUint != default
                    || indicesAsFloat != default
                    || (weights != default && weights != NumericsVector4.UnitX))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static uint[] ExtractMeshSubMeshIndicesUInt(
        AssetStudio.Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        int vertexCount,
        bool filterNonFiniteUv0,
        int uvStride)
    {
        var src = mesh.m_Indices;
        if (src == null || src.Count < 3)
        {
            return Array.Empty<uint>();
        }

        bool IsValidVertex(ulong idx) =>
            idx < (ulong)vertexCount && (!filterNonFiniteUv0 || mesh.HasFiniteUv0((int)idx, uvStride));

        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            int startSub = subMeshCount > 0 ? Math.Max(0, firstSubMesh) : 0;
            if (subMeshCount > 0 && startSub >= mesh.m_SubMeshes.Length)
            {
                return Array.Empty<uint>();
            }

            int endSub = subMeshCount > 0
                ? Math.Min(mesh.m_SubMeshes.Length, startSub + subMeshCount)
                : mesh.m_SubMeshes.Length;

            int indexCursor = 0;
            var sliced = new List<uint>(subMeshCount > 0 ? Math.Min(src.Count, 1024) : src.Count);
            for (int s = 0; s < endSub; s++)
            {
                int count = (int)mesh.m_SubMeshes[s].indexCount;
                uint baseV = mesh.m_SubMeshes[s].baseVertex;
                if (s >= startSub && count >= 3)
                {
                    int limit = Math.Min(src.Count, indexCursor + count);
                    for (int i = indexCursor; i + 2 < limit; i += 3)
                    {
                        ulong i0 = (ulong)src[i + 0] + baseV;
                        ulong i1 = (ulong)src[i + 1] + baseV;
                        ulong i2 = (ulong)src[i + 2] + baseV;
                        if (i0 != i1 && i1 != i2 && i2 != i0
                            && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
                        {
                            sliced.Add((uint)i0);
                            sliced.Add((uint)i2);
                            sliced.Add((uint)i1);
                        }
                    }
                }
                indexCursor += count;
            }

            if (subMeshCount > 0 || indexCursor > 0)
            {
                return sliced.ToArray();
            }
        }

        var all = new List<uint>(src.Count);
        for (int i = 0; i + 2 < src.Count; i += 3)
        {
            ulong i0 = src[i + 0];
            ulong i1 = src[i + 1];
            ulong i2 = src[i + 2];
            if (i0 != i1 && i1 != i2 && i2 != i0
                && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
            {
                all.Add((uint)i0);
                all.Add((uint)i2);
                all.Add((uint)i1);
            }
        }
        return all.ToArray();
    }

    private static int[]? CompactSubMeshIndicesUInt(uint[] indices, int sourceVertexCount)
    {
        int min = (int)indices[0], max = (int)indices[0];
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = (int)indices[i];
            if (idx < min) min = idx;
            if (idx > max) max = idx;
        }

        var remap = new int[max - min + 1];
        int usedCount = 0;
        for (int i = 0; i < indices.Length; i++)
        {
            ref int slot = ref remap[(int)indices[i] - min];
            if (slot == 0)
            {
                slot = ++usedCount;
            }
        }

        if ((long)usedCount * 4 >= (long)sourceVertexCount * 3)
        {
            return null;
        }

        var sourceVertices = new int[usedCount];
        for (int i = 0; i < indices.Length; i++)
        {
            int source = (int)indices[i];
            int packed = remap[source - min] - 1;
            indices[i] = (uint)packed;
            sourceVertices[packed] = source;
        }

        return sourceVertices;
    }

    private static void ComputeSmoothNormalsSplit(
        PositionUv0Vertex[] stream0,
        ShadingVertex[] stream1,
        uint[] indices)
    {
        int vCount = stream0.Length;
        for (int v = 0; v < vCount; v++)
        {
            stream1[v] = stream1[v] with { Normal = NumericsVector3.Zero };
        }

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int ia = (int)indices[i];
            int ib = (int)indices[i + 1];
            int ic = (int)indices[i + 2];

            var pa = stream0[ia].Position;
            var pb = stream0[ib].Position;
            var pc = stream0[ic].Position;

            float ax = -pa.X, ay = pa.Y, az = pa.Z;
            float bx = -pb.X, by = pb.Y, bz = pb.Z;
            float cx = -pc.X, cy = pc.Y, cz = pc.Z;

            float e1x = bx - ax;
            float e1y = by - ay;
            float e1z = bz - az;
            float e2x = cx - ax;
            float e2y = cy - ay;
            float e2z = cz - az;

            var faceNormal = new NumericsVector3(
                e1y * e2z - e1z * e2y,
                e1z * e2x - e1x * e2z,
                e1x * e2y - e1y * e2x);

            stream1[ia] = stream1[ia] with { Normal = stream1[ia].Normal + faceNormal };
            stream1[ib] = stream1[ib] with { Normal = stream1[ib].Normal + faceNormal };
            stream1[ic] = stream1[ic] with { Normal = stream1[ic].Normal + faceNormal };
        }

        for (int v = 0; v < vCount; v++)
        {
            var n = stream1[v].Normal;
            float len = MathF.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
            var unityNormal = len > 1e-6f
                ? new NumericsVector3(-(n.X / len), n.Y / len, n.Z / len)
                : new NumericsVector3(-0f, 1f, 0f);
            stream1[v] = stream1[v] with { Normal = unityNormal };
        }
    }

    private static void EnsureTriangleWindingMatchesVertexNormalsSplit(
        PositionUv0Vertex[] stream0,
        ShadingVertex[] stream1,
        uint[] indices)
    {
        int vertCount = stream0.Length;
        int validTriCount = 0;
        int posCount = 0;
        int strictAntiParallelCount = 0;

        float cxSum = 0f, cySum = 0f, czSum = 0f;
        int sampledPos = 0;
        for (int v = 0; v < vertCount; v++)
        {
            var p = stream0[v].Position;
            float px = -p.X;
            float py = p.Y;
            float pz = p.Z;
            if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz))
            {
                cxSum += px;
                cySum += py;
                czSum += pz;
                sampledPos++;
            }
        }
        if (sampledPos < 4)
        {
            return;
        }

        float invSampled = 1f / sampledPos;
        float centX = cxSum * invSampled;
        float centY = cySum * invSampled;
        float centZ = czSum * invSampled;

        bool hasPosX = false, hasNegX = false;
        bool hasPosY = false, hasNegY = false;
        bool hasPosZ = false, hasNegZ = false;
        double signedVolume6 = 0.0;

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)vertCount || i1 >= (uint)vertCount || i2 >= (uint)vertCount)
            {
                continue;
            }

            var pa = stream0[i0].Position;
            var pb = stream0[i1].Position;
            var pc = stream0[i2].Position;

            float ax = -pa.X - centX;
            float ay = pa.Y - centY;
            float az = pa.Z - centZ;
            float bx = -pb.X - centX;
            float by = pb.Y - centY;
            float bz = pb.Z - centZ;
            float cxp = -pc.X - centX;
            float cyp = pc.Y - centY;
            float czp = pc.Z - centZ;

            float e1x = bx - ax;
            float e1y = by - ay;
            float e1z = bz - az;

            float e2x = cxp - ax;
            float e2y = cyp - ay;
            float e2z = czp - az;

            float crx = e1y * e2z - e1z * e2y;
            float cry = e1z * e2x - e1x * e2z;
            float crz = e1x * e2y - e1y * e2x;
            float crossLenSq = crx * crx + cry * cry + crz * crz;
            if (crossLenSq <= 1e-12f)
            {
                continue;
            }

            signedVolume6 += (double)ax * ((double)by * czp - (double)bz * cyp)
                + (double)ay * ((double)bz * cxp - (double)bx * czp)
                + (double)az * ((double)bx * cyp - (double)by * cxp);

            var na = stream1[i0].Normal;
            var nb = stream1[i1].Normal;
            var nc = stream1[i2].Normal;
            float nx = (-na.X) + (-nb.X) + (-nc.X);
            float ny = na.Y + nb.Y + nc.Y;
            float nz = na.Z + nb.Z + nc.Z;
            float normLenSq = nx * nx + ny * ny + nz * nz;
            if (normLenSq <= 1e-12f)
            {
                continue;
            }

            validTriCount++;
            float invNormLen = 1f / MathF.Sqrt(normLenSq);
            float unx = nx * invNormLen;
            float uny = ny * invNormLen;
            float unz = nz * invNormLen;
            if (unx > 0.25f) hasPosX = true;
            if (unx < -0.25f) hasNegX = true;
            if (uny > 0.25f) hasPosY = true;
            if (uny < -0.25f) hasNegY = true;
            if (unz > 0.25f) hasPosZ = true;
            if (unz < -0.25f) hasNegZ = true;

            float dot = crx * nx + cry * ny + crz * nz;
            if (dot > 1e-9f)
            {
                posCount++;
                return;
            }

            float cosAngle = dot / MathF.Sqrt(crossLenSq * normLenSq);
            if (cosAngle < -0.95f)
            {
                strictAntiParallelCount++;
            }
        }

        if (validTriCount >= 12
            && posCount == 0
            && strictAntiParallelCount == validTriCount
            && hasPosX && hasNegX && hasPosY && hasNegY && hasPosZ && hasNegZ
            && signedVolume6 < -1e-4)
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
            }
        }
    }

    private static void SynthesizeUvSpaceTangentsSplit(
        PositionUv0Vertex[] stream0,
        ShadingVertex[] stream1,
        ReadOnlySpan<uint> indices,
        bool[]? preserveAuthored = null)
    {
        int vertexCount = stream0.Length;
        if (vertexCount == 0)
        {
            return;
        }

        var tan1 = new NumericsVector3[vertexCount];
        var tan2 = new NumericsVector3[vertexCount];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint ui0 = indices[i];
            uint ui1 = indices[i + 1];
            uint ui2 = indices[i + 2];
            if (ui0 >= (uint)vertexCount || ui1 >= (uint)vertexCount || ui2 >= (uint)vertexCount)
            {
                continue;
            }

            int i0 = (int)ui0;
            int i1 = (int)ui1;
            int i2 = (int)ui2;

            var p0 = stream0[i0].Position;
            var p1 = stream0[i1].Position;
            var p2 = stream0[i2].Position;
            var w0 = stream0[i0].Uv0;
            var w1 = stream0[i1].Uv0;
            var w2 = stream0[i2].Uv0;

            float x1 = p1.X - p0.X, y1 = p1.Y - p0.Y, z1 = p1.Z - p0.Z;
            float x2 = p2.X - p0.X, y2 = p2.Y - p0.Y, z2 = p2.Z - p0.Z;
            float s1 = w1.X - w0.X, t1 = w1.Y - w0.Y;
            float s2 = w2.X - w0.X, t2 = w2.Y - w0.Y;

            float det = s1 * t2 - s2 * t1;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-12f)
            {
                continue;
            }

            float r = 1f / det;
            var sdir = new NumericsVector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
            var tdir = new NumericsVector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);
            if (!float.IsFinite(sdir.X) || !float.IsFinite(sdir.Y) || !float.IsFinite(sdir.Z)
                || !float.IsFinite(tdir.X) || !float.IsFinite(tdir.Y) || !float.IsFinite(tdir.Z))
            {
                continue;
            }

            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            if (preserveAuthored != null && preserveAuthored[v])
            {
                continue;
            }

            var n = stream1[v].Normal;
            float nLenSq = n.LengthSquared();
            n = float.IsFinite(nLenSq) && nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;

            var t = tan1[v] - n * NumericsVector3.Dot(n, tan1[v]);
            float tLenSq = t.LengthSquared();
            NumericsVector4 synthesized;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
            {
                t /= MathF.Sqrt(tLenSq);
                float handedness = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2[v]) < 0f ? -1f : 1f;
                synthesized = new NumericsVector4(t, handedness);
            }
            else
            {
                var refAxis = MathF.Abs(n.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitX;
                t = NumericsVector3.Normalize(NumericsVector3.Cross(refAxis, n));
                synthesized = new NumericsVector4(t, 1f);
            }

            stream1[v] = stream1[v] with { Tangent = synthesized };
        }
    }

    internal static GpuBufferHandle CreateDefaultVertexStreamBuffer(IShaderPreviewDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.CreateBuffer<NumericsVector4>(DefaultVertexStreamVectors, PreviewBufferKind.Vertex);
    }

    internal static uint PackColorRgba8(NumericsVector4 color)
    {
        uint r = PackUnorm8Channel(color.X);
        uint g = PackUnorm8Channel(color.Y);
        uint b = PackUnorm8Channel(color.Z);
        uint a = PackUnorm8Channel(color.W);
        return r | (g << 8) | (b << 16) | (a << 24);
    }

    private static uint PackUnorm8Channel(float value)
    {
        if (!float.IsFinite(value))
        {
            return 0u;
        }
        float clamped = Math.Clamp(value, 0f, 1f);
        return (uint)Math.Clamp((int)MathF.Round(clamped * 255f), 0, 255);
    }

    internal static bool IsExactRgba8Unorm(NumericsVector4 color) =>
        IsExactUnorm8Channel(color.X) &&
        IsExactUnorm8Channel(color.Y) &&
        IsExactUnorm8Channel(color.Z) &&
        IsExactUnorm8Channel(color.W);

    private static bool IsExactUnorm8Channel(float value)
    {
        if (!float.IsFinite(value) || value < 0f || value > 1f)
        {
            return false;
        }
        float quantized = MathF.Round(value * 255f) / 255f;
        return MathF.Abs(value - quantized) <= 1e-5f;
    }

    internal static void PackSplitStreams(
        ReadOnlySpan<Vertex> vertices,
        out PositionUv0Vertex[] stream0,
        out ShadingVertex[] stream1,
        out ExtendedVertex[]? stream2,
        out bool isExtended)
    {
        isExtended = false;
        for (int i = 0; i < vertices.Length; i++)
        {
            ref readonly var v = ref vertices[i];
            if (v.Uv2 != default || v.Uv3 != default || v.Uv4 != default ||
                v.Uv5 != default || v.Uv6 != default || v.Uv7 != default ||
                v.Uv.Z != 0f || v.Uv.W != 0f ||
                v.Uv1.Z != 0f || v.Uv1.W != 0f ||
                !IsExactRgba8Unorm(v.Color) ||
                v.BlendIndices != default ||
                v.BlendIndicesFloat != default ||
                (v.BlendWeights != default && v.BlendWeights != NumericsVector4.UnitX))
            {
                isExtended = true;
                break;
            }
        }

        stream0 = new PositionUv0Vertex[vertices.Length];
        stream1 = new ShadingVertex[vertices.Length];
        stream2 = isExtended ? new ExtendedVertex[vertices.Length] : null;

        for (int i = 0; i < vertices.Length; i++)
        {
            ref readonly var v = ref vertices[i];
            stream0[i] = new PositionUv0Vertex(
                new NumericsVector3(v.Position.X, v.Position.Y, v.Position.Z),
                new NumericsVector2(v.Uv.X, v.Uv.Y));
            stream1[i] = new ShadingVertex(
                new NumericsVector3(v.Normal.X, v.Normal.Y, v.Normal.Z),
                v.Tangent,
                PackColorRgba8(v.Color),
                new NumericsVector2(v.Uv1.X, v.Uv1.Y));

            if (stream2 != null)
            {
                UInt4 boneIndices = v.BlendIndices != default
                    ? new UInt4(
                        BitConverter.SingleToUInt32Bits(v.BlendIndices.X),
                        BitConverter.SingleToUInt32Bits(v.BlendIndices.Y),
                        BitConverter.SingleToUInt32Bits(v.BlendIndices.Z),
                        BitConverter.SingleToUInt32Bits(v.BlendIndices.W))
                    : v.BlendIndicesFloat != default
                        ? new UInt4(
                            (uint)Math.Max(0, (int)MathF.Round(v.BlendIndicesFloat.X)),
                            (uint)Math.Max(0, (int)MathF.Round(v.BlendIndicesFloat.Y)),
                            (uint)Math.Max(0, (int)MathF.Round(v.BlendIndicesFloat.Z)),
                            (uint)Math.Max(0, (int)MathF.Round(v.BlendIndicesFloat.W)))
                        : default;
                stream2[i] = new ExtendedVertex(
                    v.Color,
                    v.Uv,
                    v.Uv1,
                    v.Uv2,
                    v.Uv3,
                    v.Uv4,
                    v.Uv5,
                    v.Uv6,
                    v.Uv7,
                    v.BlendWeights,
                    boneIndices);
            }
        }
    }

    internal static bool CanUseSplitDepth20(IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        for (int i = 0; i < attributes.Count; i++)
        {
            var attr = attributes[i];
            string upper = attr.SemanticName.ToUpperInvariant();
            if (upper == "POSITION" && attr.SemanticIndex == 0)
            {
                continue;
            }
            if (upper == "TEXCOORD" && (attr.SemanticIndex == 0 || (attr.SemanticIndex == 1 && attr.ByteOffset == 64)))
            {
                continue;
            }
            return false;
        }
        return true;
    }

    internal static int[] GetVertexStreamStrides(PreviewVertexLayoutKind layout, int monolithicStride = VertexStride) => layout switch
    {
        PreviewVertexLayoutKind.Monolithic240 => [monolithicStride],
        PreviewVertexLayoutKind.SplitCompact64 => [PositionUv0VertexStride, ShadingVertexStride, 0],
        PreviewVertexLayoutKind.SplitExtended240 => [PositionUv0VertexStride, ShadingVertexStride, ExtendedVertexStride, 0],
        PreviewVertexLayoutKind.SplitDepth20 => [PositionUv0VertexStride, 0],
        _ => throw new ArgumentOutOfRangeException(nameof(layout), layout, "Unknown vertex layout kind.")
    };

    internal static PreviewVertexAttribute[] ResolveVertexAttributesForLayout(
        IReadOnlyList<PreviewVertexAttribute> attributes,
        PreviewVertexLayoutKind layout)
    {
        if (layout == PreviewVertexLayoutKind.Monolithic240 || attributes.Count == 0)
        {
            if (attributes is PreviewVertexAttribute[] arr)
            {
                return arr;
            }
            var copy = new PreviewVertexAttribute[attributes.Count];
            for (int i = 0; i < attributes.Count; i++)
            {
                copy[i] = attributes[i];
            }
            return copy;
        }

        var resolved = new PreviewVertexAttribute[attributes.Count];
        int[]? strides = null;
        for (int i = 0; i < attributes.Count; i++)
        {
            var original = attributes[i];
            if (original.InstanceStepRate > 0)
            {
                resolved[i] = original;
                continue;
            }
            var mapped = MapAttributeForSplitLayout(original, layout);
            if (original.Location.HasValue)
            {
                strides ??= GetVertexStreamStrides(layout, VertexStride);
                int width = mapped.Format == PreviewVertexAttributeFormat.Unorm8 ? 1 : sizeof(float);
                if (mapped.ByteOffset + mapped.ComponentCount * width > strides[mapped.InputSlot])
                    throw new NotSupportedException($"The selected vertex stream has no channel for location {original.Location}.");
                mapped = mapped with { Location = original.Location, Signed = original.Signed };
            }
            resolved[i] = mapped;
        }
        return resolved;
    }

    private static PreviewVertexAttribute MapAttributeForSplitLayout(
        PreviewVertexAttribute attr,
        PreviewVertexLayoutKind layout)
    {
        string upper = attr.SemanticName.ToUpperInvariant();
        int idx = attr.SemanticIndex;
        int comp = Math.Clamp(attr.ComponentCount, 1, 4);

        if (layout == PreviewVertexLayoutKind.SplitDepth20)
        {
            return (upper, idx) switch
            {
                ("POSITION", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 0, Math.Min(comp, 3), PreviewVertexAttributeFormat.Float, InputSlot: 0),
                ("TEXCOORD", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 12, Math.Min(comp, 2), PreviewVertexAttributeFormat.Float, InputSlot: 0),
                ("TEXCOORD", 1) when attr.ByteOffset == 64 => new PreviewVertexAttribute(attr.SemanticName, 1, 12, Math.Min(comp, 2), PreviewVertexAttributeFormat.Float, InputSlot: 0),
                ("COLOR", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, DefaultVertexStreamOneOffset, comp, PreviewVertexAttributeFormat.Float, InputSlot: 1),
                ("BLENDWEIGHT" or "BLENDWEIGHTS", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, DefaultVertexStreamUnitXOffset, comp, PreviewVertexAttributeFormat.Float, InputSlot: 1),
                _ => new PreviewVertexAttribute(attr.SemanticName, idx, DefaultVertexStreamZeroOffset, comp, attr.Format, InputSlot: 1)
            };
        }

        if (layout == PreviewVertexLayoutKind.SplitCompact64)
        {
            return (upper, idx) switch
            {
                ("POSITION", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 0, Math.Min(comp, 3), PreviewVertexAttributeFormat.Float, InputSlot: 0),
                ("TEXCOORD", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 12, Math.Min(comp, 2), PreviewVertexAttributeFormat.Float, InputSlot: 0),
                ("TEXCOORD", 1) when attr.ByteOffset == 64 => new PreviewVertexAttribute(attr.SemanticName, 1, 12, Math.Min(comp, 2), PreviewVertexAttributeFormat.Float, InputSlot: 0),
                ("NORMAL", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 0, Math.Min(comp, 3), PreviewVertexAttributeFormat.Float, InputSlot: 1),
                ("TANGENT", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 12, comp, PreviewVertexAttributeFormat.Float, InputSlot: 1),
                ("COLOR", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 28, 4, PreviewVertexAttributeFormat.Unorm8, InputSlot: 1),
                ("TEXCOORD", 1) => new PreviewVertexAttribute(attr.SemanticName, 1, 32, Math.Min(comp, 2), PreviewVertexAttributeFormat.Float, InputSlot: 1),
                ("BLENDWEIGHT" or "BLENDWEIGHTS", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, DefaultVertexStreamUnitXOffset, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
                _ => new PreviewVertexAttribute(attr.SemanticName, idx, DefaultVertexStreamZeroOffset, comp, attr.Format, InputSlot: 2)
            };
        }

        // SplitExtended240: Slot 0 = PositionUv0 (20 B), Slot 1 = Shading (44 B), Slot 2 = Extended (176 B), Slot 3 = Default (Stride 0)
        return (upper, idx) switch
        {
            ("POSITION", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 0, Math.Min(comp, 3), PreviewVertexAttributeFormat.Float, InputSlot: 0),
            ("NORMAL", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 0, Math.Min(comp, 3), PreviewVertexAttributeFormat.Float, InputSlot: 1),
            ("TANGENT", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 12, comp, PreviewVertexAttributeFormat.Float, InputSlot: 1),
            ("COLOR", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 0, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
            ("TEXCOORD", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 16, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
            ("TEXCOORD", 1) when attr.ByteOffset == 64 => new PreviewVertexAttribute(attr.SemanticName, 1, 16, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
            ("TEXCOORD", 1) => new PreviewVertexAttribute(attr.SemanticName, 1, 32, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
            ("TEXCOORD", >= 2 and <= 7) => new PreviewVertexAttribute(attr.SemanticName, idx, 48 + (idx - 2) * 16, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
            ("BLENDWEIGHT" or "BLENDWEIGHTS", 0) => new PreviewVertexAttribute(attr.SemanticName, 0, 144, comp, PreviewVertexAttributeFormat.Float, InputSlot: 2),
            ("BLENDINDICES", 0) when attr.Format == PreviewVertexAttributeFormat.UInt32 => new PreviewVertexAttribute(attr.SemanticName, 0, 160, comp, PreviewVertexAttributeFormat.UInt32, InputSlot: 2),
            _ => new PreviewVertexAttribute(attr.SemanticName, idx, DefaultVertexStreamZeroOffset, comp, attr.Format, InputSlot: 3)
        };
    }

    private static (Vertex[], uint[]) BuildPlane() =>
        ([PlaneVertex(-1, -1, 0, 0), PlaneVertex(1, -1, 1, 0), PlaneVertex(1, 1, 1, 1), PlaneVertex(-1, 1, 0, 1)],
         [0, 1, 2, 0, 2, 3]);

    private static (Vertex[], uint[]) BuildUnitQuad() => (Array.ConvertAll(Plane.Vertices, vertex => vertex with
    {
        Position = vertex.Position with { X = (vertex.Position.X + 1) * 0.5f, Y = (vertex.Position.Y + 1) * 0.5f }
    }), Plane.Indices);

    private static (Vertex[], uint[]) BuildUiQuad()
    {
        // UIElements stores page coordinates in vertex bytes and uses this depth for regular shapes.
        const float row = 4f / 255, column = 1f / 255;
        var vertices = Array.ConvertAll(Plane.Vertices, vertex => vertex with
        {
            Position = new NumericsVector4(vertex.Position.X * 0.75f, vertex.Position.Y * 0.60f, 0.995f, 1),
            Uv1 = new NumericsVector4(0, 0, 0, row),
            Uv3 = new NumericsVector4(column, row, 0, 0)
        });
        // The 2D UI projection flips the winding, so an unclipped draw uses the back stencil state.
        return (vertices, [0, 2, 1, 0, 3, 2]);
    }

    private static (Vertex[], uint[]) BuildTerrainMesh(TerrainPreviewMesh mesh)
    {
        var vertices = new Vertex[mesh.Positions.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var normal = mesh.Normals[i];
            var tangent = NumericsVector3.Normalize(new NumericsVector3(normal.Y, -normal.X, 0));
            vertices[i] = new Vertex(new NumericsVector4(mesh.Positions[i], 1), new NumericsVector4(normal, 0),
                new NumericsVector4(tangent, -1), NumericsVector4.One, new NumericsVector4(mesh.Uvs[i], 0, 0),
                BlendWeights: NumericsVector4.UnitX);
        }
        return (vertices, mesh.Indices);
    }

    private static (Vertex[], uint[]) BuildTextPlane() => (Array.ConvertAll(Plane.Vertices, vertex => vertex with
    {
        // TextMeshPro's second UV includes packed face UVs and the signed glyph scale.
        Uv1 = new NumericsVector4(512 * (4096 * vertex.Uv.X + vertex.Uv.Y), 1, 0, 0)
    }), Plane.Indices);

    private static (Vertex[], uint[]) BuildScreenQuad(bool includeCornerIndices = false)
    {
        const float far = ShaderPreviewCamera.Far;
        var vertices = Array.ConvertAll(Plane.Vertices, vertex =>
        {
            // Unity stores the perspective ray in NORMAL on its internal full-screen quad.
            var ray = new NumericsVector4(vertex.Position.X * far / Projection.M11, vertex.Position.Y * far / Projection.M22, far, 0);
            return vertex with { Normal = ray, Uv1 = ray, Uv = vertex.Uv with { Y = 1 - vertex.Uv.Y } };
        });
        if (includeCornerIndices)
        {
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i] = vertices[i] with { Position = vertices[i].Position with { Z = 3 - i } };
            }
        }
        return (vertices, Plane.Indices);
    }

    private static (Vertex[], uint[]) BuildSkybox()
    {
        (NumericsVector3 Forward, NumericsVector3 Right, NumericsVector3 Up)[] faces =
        [
            (NumericsVector3.UnitZ, -NumericsVector3.UnitX, NumericsVector3.UnitY),
            (-NumericsVector3.UnitZ, NumericsVector3.UnitX, NumericsVector3.UnitY),
            (NumericsVector3.UnitX, NumericsVector3.UnitZ, NumericsVector3.UnitY),
            (-NumericsVector3.UnitX, -NumericsVector3.UnitZ, NumericsVector3.UnitY),
            (NumericsVector3.UnitY, -NumericsVector3.UnitX, -NumericsVector3.UnitZ),
            (-NumericsVector3.UnitY, -NumericsVector3.UnitX, NumericsVector3.UnitZ)
        ];
        var vertices = new Vertex[24];
        var indices = new uint[36];
        for (int face = 0; face < faces.Length; face++)
        {
            var (forward, right, up) = faces[face];
            for (int i = 0; i < Plane.Vertices.Length; i++)
            {
                var vertex = Plane.Vertices[i];
                var position = forward + vertex.Position.X * right + vertex.Position.Y * up;
                vertices[face * 4 + i] = vertex with { Position = new NumericsVector4(position, 1), Normal = new NumericsVector4(-forward, 0) };
            }
            for (int i = 0; i < Plane.Indices.Length; i++)
            {
                indices[face * 6 + i] = (uint)(face * 4) + Plane.Indices[i];
            }
        }
        return (vertices, indices);
    }

    private static uint[] BuildParticleIndices()
    {
        var indices = new uint[ParticleCount * 6];
        for (int particle = 0; particle < ParticleCount; particle++)
        {
            for (int index = 0; index < Plane.Indices.Length; index++)
            {
                indices[particle * 6 + index] = (uint)(particle * 4) + Plane.Indices[index];
            }
        }
        return indices;
    }

    private static void UpdateParticles(Span<Vertex> vertices, NumericsMatrix4x4 view, float time)
    {
        var right = new NumericsVector3(view.M11, view.M21, view.M31);
        var up = new NumericsVector3(view.M12, view.M22, view.M32);
        var normal = new NumericsVector4(NumericsVector3.Cross(right, up), 0);
        var tangent = new NumericsVector4(right, 1);
        for (int particle = 0; particle < ParticleCount; particle++)
        {
            float age = (time * 0.75f + (float)particle / ParticleCount) % 1;
            float angle = particle * 2.39996f;
            float radius = 0.22f + age * 0.28f;
            float spread = 0.13f + 0.44f * age;
            var center = new NumericsVector3(spread * MathF.Cos(angle), age * 1.4f - 0.65f, spread * MathF.Sin(angle));
            var color = new NumericsVector4(1, 1, 1, MathF.Sin(age * MathF.PI) * 0.8f);
            for (int corner = 0; corner < Plane.Vertices.Length; corner++)
            {
                var template = Plane.Vertices[corner];
                var position = center + radius * (template.Position.X * right + template.Position.Y * up);
                vertices[4 * particle + corner] = template with { Position = new NumericsVector4(position, 1), Normal = normal, Tangent = tangent, Color = color };
            }
        }
    }

    private static Vertex PlaneVertex(float x, float y, float u, float v)
    {
        var uv = new NumericsVector4(u, v, 0, 0);
        return new Vertex(new NumericsVector4(x, y, 0, 1), new NumericsVector4(0, 0, 1, 0),
            new NumericsVector4(1, 0, 0, 1), NumericsVector4.One, uv, BlendWeights: NumericsVector4.UnitX);
    }

    private static (Vertex[], uint[]) BuildSphere()
    {
        var (positions, uvs, triangles) = MaterialPreviewGeometry.CreateSphere(32, 32);
        var vertices = new Vertex[positions.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            float phi = uvs[i].X * MathF.Tau;
            vertices[i] = new Vertex(new NumericsVector4(positions[i], 1), new NumericsVector4(positions[i], 0),
                new NumericsVector4(-MathF.Sin(phi), 0, MathF.Cos(phi), 1), NumericsVector4.One, new NumericsVector4(uvs[i], 0, 0),
                BlendWeights: NumericsVector4.UnitX);
        }
        var indices = new uint[triangles.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            indices[i] = (uint)triangles[i];
            indices[i + 1] = (uint)triangles[i + 2];
            indices[i + 2] = (uint)triangles[i + 1];
        }
        return (vertices, indices);
    }
}
