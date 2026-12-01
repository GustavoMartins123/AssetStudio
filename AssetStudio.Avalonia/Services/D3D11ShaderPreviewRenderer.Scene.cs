using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

public sealed record Scene3DShaderFrame(
    int Width,
    int Height,
    byte[] RgbaPixels,
    float[] Depth,
    IReadOnlySet<int> RenderedItemIndices,
    byte[]? TransparentRgbaPixels = null,
    float[]? TransparentDepth = null);

internal readonly record struct Scene3DShaderDraw(int ItemIndex, int MaterialKey, int MeshKey, NumericsMatrix4x4 WorldUnity, float ViewDepth);

internal sealed partial class D3D11ShaderPreviewRenderer
{
    private static readonly IReadOnlySet<string> NoCapturedTextures = new HashSet<string>(StringComparer.Ordinal);

    internal static bool SupportsSceneRendering(ShaderPreviewScene scene, out string reason)
    {
        bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
        if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null || scene.DepthBlitSamples != 0
            || scene.TerrainMesh != null || scene.NoiseSettings != null || scene.LightingPass != BuiltInLightingPass.None)
        {
            reason = "the shader needs camera or post-processing inputs";
            return false;
        }

        if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane))
        {
            reason = $"the shader draws {scene.Geometry} geometry";
            return false;
        }

        int drawCount = 0;
        foreach (var operation in scene.Operations)
        {
            if (operation is not ShaderPreviewDraw draw)
            {
                reason = "the shader uses grab, compute or copy passes";
                return false;
            }

            if (draw.Output != null || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0
                || draw.Pass.Geometry != null || draw.Pass.Hull != null || draw.Pass.Domain != null)
            {
                reason = $"pass '{draw.Pass.PassName}' needs a special preview setup";
                return false;
            }

            foreach (var stage in draw.Pass.Stages)
            {
                if (stage.StructuredBuffers.Length != 0 && !isSrp)
                {
                    reason = $"pass '{draw.Pass.PassName}' reads structured buffers";
                    return false;
                }

                foreach (var binding in stage.Textures)
                {
                    string source = draw.TextureSource(binding.Name);
                    if (!scene.Textures.ContainsKey(source) && !(isSrp && scene.CameraTextures.Contains(source)))
                    {
                        reason = $"texture '{binding.Name}' is provided by the camera";
                        return false;
                    }
                }
            }

            drawCount++;
        }

        reason = drawCount == 0 ? "the shader has no forward pass" : string.Empty;
        return drawCount > 0;
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCamera(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded)
    {
        var mirror = NumericsMatrix4x4.CreateScale(-1f, 1f, 1f);
        var depthRemap = NumericsMatrix4x4.Identity;
        depthRemap.M33 = 0.5f;
        depthRemap.M43 = 0.5f;
        return (mirror * viewRightHanded, openGlProjection * depthRemap, new NumericsVector3(-eyeRightHanded.X, eyeRightHanded.Y, eyeRightHanded.Z));
    }

    internal static Dictionary<string, NumericsMatrix4x4> BuildObjectMatrices(NumericsMatrix4x4 world, NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        var modelView = world * view;
        var modelViewProjection = modelView * projection;
        if (!NumericsMatrix4x4.Invert(world, out var inverseWorld))
        {
            inverseWorld = NumericsMatrix4x4.Identity;
        }

        if (!NumericsMatrix4x4.Invert(modelView, out var inverseModelView))
        {
            inverseModelView = NumericsMatrix4x4.Identity;
        }

        var inverseTransposeModelView = NumericsMatrix4x4.Transpose(inverseModelView);
        return new Dictionary<string, NumericsMatrix4x4>(StringComparer.Ordinal)
        {
            ["glstate_matrix_mvp"] = modelViewProjection,
            ["unity_MatrixMVP"] = modelViewProjection,
            ["glstate_matrix_modelview0"] = modelView,
            ["unity_MatrixMV"] = modelView,
            ["glstate_matrix_invtrans_modelview0"] = inverseTransposeModelView,
            ["unity_MatrixITMV"] = inverseTransposeModelView,
            ["_Object2World"] = world,
            ["unity_ObjectToWorld"] = world,
            ["_World2Object"] = inverseWorld,
            ["unity_WorldToObject"] = inverseWorld
        };
    }

    internal static uint[] ConvertSceneIndices(int[] indicesRightHanded)
    {
        var indices = new uint[indicesRightHanded.Length / 3 * 3];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = (uint)indicesRightHanded[i];
        }

        return indices;
    }

    internal static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildSceneMeshVertices(
        Mesh mesh,
        int firstSubMesh = 0,
        int subMeshCount = 0,
        float[]? positionOverride = null,
        float[]? normalOverride = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(
            mesh,
            firstSubMesh,
            subMeshCount,
            positionOverride,
            normalOverride,
            deformedFrame: positionOverride != null,
            out var sourceVertexIndices);
        if (!payload.IsValid)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        var interleaved = payload.InterleavedPosNormUv;
        int vertexCount = interleaved.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        int meshVertexCount = mesh.m_VertexCount;
        var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];

        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var uv1 = mesh.m_UV1;
        int uv1Stride = uv1 != null && meshVertexCount > 0 && uv1.Length >= meshVertexCount * 2 && uv1.Length % meshVertexCount == 0
            ? uv1.Length / meshVertexCount
            : 0;

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            int srcV = sourceVertexIndices != null && v < sourceVertexIndices.Length ? sourceVertexIndices[v] : v;
            bool validSource = (uint)srcV < (uint)meshVertexCount;
            var position = new NumericsVector4(-interleaved[o], interleaved[o + 1], interleaved[o + 2], 1f);
            var normal = new NumericsVector4(-interleaved[o + 3], interleaved[o + 4], interleaved[o + 5], 0f);

            var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
            if (hasTangents && validSource)
            {
                int to = srcV * 4;
                float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                    && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                {
                    tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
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

            var uv0Vec = new NumericsVector4(interleaved[o + 6], interleaved[o + 7], 0f, 0f);
            var uv1Vec = NumericsVector4.Zero;
            if (uv1Stride >= 2 && validSource)
            {
                int uo = srcV * uv1Stride;
                float u = uv1![uo], w = uv1[uo + 1];
                if (float.IsFinite(u) && float.IsFinite(w))
                {
                    uv1Vec = new NumericsVector4(u, w, 0f, 0f);
                }
            }

            vertices[v] = new ShaderPreviewRenderer.Vertex(
                position, normal, tangent, color, uv0Vec, uv1Vec, BlendWeights: NumericsVector4.UnitX);
        }

        var indices = ConvertSceneIndices(payload.Indices);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        return (vertices, indices);
    }

    internal static ShaderPreviewState AdjustTransparentOverlayBlend(ShaderPreviewState state)
    {
        if (!state.Blend || state.Operation != ShaderPreviewBlendOp.Add)
        {
            return state;
        }

        if (state.Source == ShaderPreviewBlend.SrcAlpha && state.Destination == ShaderPreviewBlend.OneMinusSrcAlpha)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        if (state.Destination == ShaderPreviewBlend.One)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.Zero,
                DestinationAlpha = ShaderPreviewBlend.One,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        return state;
    }

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth)
    {
        int pixelCount = Math.Min(rgbaPixels.Length / 4, transparentDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            if (transparentDepth[i] < 1f && rgbaPixels[o + 3] == 0
                && (rgbaPixels[o] != 0 || rgbaPixels[o + 1] != 0 || rgbaPixels[o + 2] != 0))
            {
                rgbaPixels[o + 3] = 255;
            }
        }
    }

    internal sealed class SceneRenderer : IDisposable
    {
        private readonly IShaderPreviewDevice _device;
        private readonly Dictionary<int, SceneMaterial> _materials = new();
        private readonly Dictionary<int, (GpuBufferHandle Vertices, GpuBufferHandle Indices, int Count)> _meshes = new();
        private readonly Dictionary<LegacyShaderPreviewPass, SceneGpuPass> _passes = new();
        private readonly Dictionary<PipelineCacheKey, GpuGraphicsPipelineHandle> _pipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _transparentPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _depthOnlyPipelines = new();
        private readonly Dictionary<ShaderPreviewBuffer, GpuBufferHandle> _constantBuffers = new();
        private readonly Dictionary<(int Filter, int Wrap, bool Comparison), GpuSamplerHandle> _inlineSamplers = new();
        private readonly Dictionary<string, GpuBufferHandle> _namedStructuredBuffers = new(StringComparer.Ordinal);
        private readonly Dictionary<ShaderPreviewTexture, ShaderPreviewRenderer.GpuTexture> _texturesByReference = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SharedTextureKey, ShaderPreviewRenderer.GpuTexture> _sharedTextures = new();
        private readonly List<GpuTextureHandle> _targetTextures = new();
        private readonly List<GpuSamplerHandle> _targetSamplers = new();
        private int _targetWidth, _targetHeight;
        private bool _linearTargets, _linearMaterials;
        private bool _disposed;
        private GpuTextureHandle _target, _depthTexture, _transparentDepthTexture;
        private ShaderPreviewRenderer.GpuTexture _opaqueCopy, _depthCopy;
        private GpuBufferHandle _fallbackStructuredBuffer;

        private readonly record struct SceneGpuPass(
            GpuGraphicsPipelineHandle Pipeline,
            PreviewVertexAttribute[] VertexAttributes,
            ShaderPreviewParameter? UnusedVertexParameter);

        private readonly record struct BytecodeDigest(int Length, ulong H0, ulong H1, ulong H2, ulong H3)
        {
            public static BytecodeDigest Compute(byte[]? bytecode)
            {
                if (bytecode == null || bytecode.Length == 0)
                {
                    return default;
                }

                Span<byte> digest = stackalloc byte[32];
                SHA256.TryHashData(bytecode, digest, out _);
                return new BytecodeDigest(
                    bytecode.Length,
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]));
            }
        }

        private readonly record struct PipelineCacheKey(
            ShaderPreviewState State,
            BytecodeDigest Vertex,
            BytecodeDigest Fragment,
            bool DepthOnly);

        private readonly record struct SharedTextureKey(
            string? AssetCacheKey,
            int Width,
            int Height,
            int MipCount,
            PreviewTextureFormat Format,
            int BytesPerBlock,
            bool BlockCompressed,
            int Filter,
            int Wrap,
            int Anisotropy,
            int MipBiasBits,
            int ArraySize,
            bool Comparison,
            int VolumeDepth,
            ShaderPreviewTextureDimension Dimension,
            bool Srgb,
            int PixelByteLength,
            ulong ContentHash0,
            ulong ContentHash1,
            ulong ContentHash2,
            ulong ContentHash3)
        {
            public static SharedTextureKey Create(ShaderPreviewTexture texture)
            {
                string? assetCacheKey = string.IsNullOrEmpty(texture.AssetCacheKey) ? null : texture.AssetCacheKey;
                ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
                if (assetCacheKey == null)
                {
                    Span<byte> digest = stackalloc byte[32];
                    SHA256.TryHashData(texture.Pixels, digest, out _);
                    h0 = BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]);
                    h1 = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]);
                    h2 = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]);
                    h3 = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]);
                }

                return new SharedTextureKey(
                    AssetCacheKey: assetCacheKey,
                    Width: texture.Width,
                    Height: texture.Height,
                    MipCount: texture.MipCount,
                    Format: texture.Format,
                    BytesPerBlock: texture.BytesPerBlock,
                    BlockCompressed: texture.BlockCompressed,
                    Filter: texture.Filter,
                    Wrap: texture.Wrap,
                    Anisotropy: texture.Anisotropy,
                    MipBiasBits: BitConverter.SingleToInt32Bits(texture.MipBias),
                    ArraySize: texture.ArraySize,
                    Comparison: texture.Comparison,
                    VolumeDepth: texture.VolumeDepth,
                    Dimension: texture.Dimension,
                    Srgb: texture.Srgb,
                    PixelByteLength: texture.Pixels.Length,
                    ContentHash0: h0,
                    ContentHash1: h1,
                    ContentHash2: h2,
                    ContentHash3: h3);
            }
        }

        private sealed class SceneMaterial
        {
            public SceneMaterial(ShaderPreviewScene scene, ShaderPreviewDraw[] draws, bool transparent)
            {
                Scene = scene;
                Draws = draws;
                Transparent = transparent;
            }

            public ShaderPreviewScene Scene { get; }
            public ShaderPreviewDraw[] Draws { get; }
            public bool Transparent { get; }
            public Dictionary<string, ShaderPreviewRenderer.GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
        }

        public SceneRenderer()
            : this(ShaderPreviewRendererFactory.Default.CreateDevice())
        {
        }

        public SceneRenderer(IShaderPreviewDevice device)
        {
            ArgumentNullException.ThrowIfNull(device);
            _device = device;
        }

        public string BackendName => _device.BackendName;

        public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

        public int MaterialCount => _materials.Count;

        public int MeshCount => _meshes.Count;

        public int CachedTextureCount => _sharedTextures.Count;

        public int CachedPipelineCount => _pipelines.Count;

        public bool HasMaterial(int key) => _materials.ContainsKey(key);

        public bool HasMesh(int key) => _meshes.ContainsKey(key);

        public void AddMaterial(int key, ShaderPreviewScene scene)
        {
            ArgumentNullException.ThrowIfNull(scene);
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null
                || scene.DepthBlitSamples != 0 || scene.TerrainMesh != null || scene.NoiseSettings != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                throw new NotSupportedException("the shader needs camera or post-processing inputs");
            }

            if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane))
            {
                throw new NotSupportedException($"the shader draws {scene.Geometry} geometry");
            }

            var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
            if (draws.Length == 0)
            {
                throw new NotSupportedException("the shader has no forward pass");
            }
            if (draws.Length != scene.Operations.Count)
            {
                throw new NotSupportedException("the shader uses grab, compute or copy passes");
            }

            bool transparent = isSrp ? scene.RenderQueue > 2500 : draws.Any(static d => d.Pass.State.Blend);
            var material = new SceneMaterial(scene, draws, transparent);

            using (_device.EnterContextScope())
            {
                foreach (var draw in draws)
                {
                    if (draw.Output != null || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                        || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                        || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0
                        || draw.Pass.Geometry != null || draw.Pass.Hull != null || draw.Pass.Domain != null)
                    {
                        throw new NotSupportedException($"pass '{draw.Pass.PassName}' needs a special preview setup");
                    }

                    GetPass(draw.Pass);
                    foreach (var stage in draw.Pass.Stages)
                    {
                        if (stage.StructuredBuffers.Length != 0 && !isSrp)
                        {
                            throw new NotSupportedException($"pass '{draw.Pass.PassName}' reads structured buffers");
                        }

                        foreach (var binding in stage.Textures)
                        {
                            string name = draw.TextureSource(binding.Name);
                            if (scene.CameraTextures.Contains(name))
                            {
                                if (!isSrp)
                                {
                                    throw new NotSupportedException($"texture '{binding.Name}' is provided by the camera");
                                }
                                continue;
                            }

                            if (material.Textures.ContainsKey(name))
                            {
                                continue;
                            }

                            if (!scene.Textures.TryGetValue(name, out var texture))
                            {
                                throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                            }

                            material.Textures.Add(name, GetOrUploadSharedTexture(texture, name));
                        }
                    }
                }
            }

            _materials[key] = material;
            _linearMaterials |= isSrp;
        }

        public void AddMesh(int key, float[] interleavedRightHanded, int[] indicesRightHanded)
        {
            ArgumentNullException.ThrowIfNull(interleavedRightHanded);
            ArgumentNullException.ThrowIfNull(indicesRightHanded);
            ObjectDisposedException.ThrowIf(_disposed, this);

            int vertexCount = interleavedRightHanded.Length / 8;
            var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * 8;
                vertices[v] = new ShaderPreviewRenderer.Vertex(
                    new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                    new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                    new NumericsVector4(1f, 0f, 0f, 1f),
                    NumericsVector4.One,
                    new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }

            var indices = ConvertSceneIndices(indicesRightHanded);
            AddMesh(key, vertices, indices);
        }

        public void AddMesh(int key, ShaderPreviewRenderer.Vertex[] vertices, uint[] indices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (vertices.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }

            using (_device.EnterContextScope())
            {
                if (_meshes.TryGetValue(key, out var previous))
                {
                    ReleaseBuffer(previous.Vertices);
                    ReleaseBuffer(previous.Indices);
                }

                _meshes[key] = (
                    _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex),
                    _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index),
                    indices.Length);
            }
        }

        public void RemoveMesh(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_meshes.Remove(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseBuffer(previous.Vertices);
                    ReleaseBuffer(previous.Indices);
                }
            }
        }

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();

            using (_device.EnterContextScope())
            {
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                EnsureTargets(width, height);
                _device.ClearBindings();
                _device.ClearColor(_target, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
                _device.ClearDepth(_depthTexture, 1f);

                var visible = draws.Where(d => _materials.ContainsKey(d.MaterialKey) && _meshes.ContainsKey(d.MeshKey)).ToList();
                var opaque = visible.Where(d => !_materials[d.MaterialKey].Transparent).OrderBy(d => d.MaterialKey).ThenBy(d => d.ViewDepth).ToList();
                var transparent = visible.Where(d => _materials[d.MaterialKey].Transparent)
                    .OrderBy(d => _materials[d.MaterialKey].Scene.RenderQueue).ThenByDescending(d => d.ViewDepth).ToList();
                var frameValues = new Dictionary<SceneMaterial, Dictionary<string, NumericsVector4>>();
                var rendered = new HashSet<int>();
                DrawList(opaque, transparentPass: false, out _, out _, out _);

                _device.ClearBindings();
                if (transparent.Count == 0)
                {
                    var colors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                    var depthBytes = _device.ReadPixels(_depthTexture, width, height, PreviewTextureFormat.Depth32Float);
                    return new Scene3DShaderFrame(width, height, colors, MemoryMarshal.Cast<byte, float>(depthBytes).ToArray(), rendered);
                }

                _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
                var opaqueColors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                var opaqueDepthBytes = _device.ReadPixels(_depthTexture, width, height, PreviewTextureFormat.Depth32Float);
                var opaqueDepth = MemoryMarshal.Cast<byte, float>(opaqueDepthBytes).ToArray();

                // Render transparent materials into a separate premultiplied overlay so OpenGL can composite
                // them after approximate opaque geometry with exact depth testing and alpha/additive blending.
                _device.ClearBindings();
                _device.ClearColor(_target, NumericsVector4.Zero);
                DrawList(transparent, transparentPass: true, out var drawnTransparents, out bool drewUnblendedTransparent, out bool drewAdditiveTransparent);

                byte[]? transparentColors = null;
                float[]? transparentDepth = null;
                if (drawnTransparents.Count > 0)
                {
                    _device.ClearBindings();
                    _device.ClearDepth(_transparentDepthTexture, 1f);
                    DrawTransparentDepthOnly(drawnTransparents);
                    _device.ClearBindings();
                    transparentColors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                    var transparentDepthBytes = _device.ReadPixels(_transparentDepthTexture, width, height, PreviewTextureFormat.Depth32Float);
                    transparentDepth = MemoryMarshal.Cast<byte, float>(transparentDepthBytes).ToArray();
                    if (drewUnblendedTransparent && !drewAdditiveTransparent)
                    {
                        PromoteUnblendedTransparentAlpha(transparentColors, transparentDepth);
                    }
                }

                return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered, transparentColors, transparentDepth);

                void DrawList(
                    List<Scene3DShaderDraw> list,
                    bool transparentPass,
                    out List<(Scene3DShaderDraw Item, SceneMaterial Material, ShaderPreviewDraw Operation, Dictionary<string, NumericsMatrix4x4> Matrices)> drawnOperations,
                    out bool drewUnblended,
                    out bool drewAdditive)
                {
                    drawnOperations = new List<(Scene3DShaderDraw, SceneMaterial, ShaderPreviewDraw, Dictionary<string, NumericsMatrix4x4>)>();
                    drewUnblended = false;
                    drewAdditive = false;
                    foreach (var item in list)
                    {
                        token.ThrowIfCancellationRequested();
                        var material = _materials[item.MaterialKey];
                        if (!frameValues.TryGetValue(material, out var values))
                        {
                            values = BuildFrameValues(material.Scene, width, height, projection);
                            frameValues.Add(material, values);
                        }

                        var mesh = _meshes[item.MeshKey];
                        var matrices = BuildObjectMatrices(item.WorldUnity, view, projection);
                        bool drawn = false;
                        foreach (var operation in material.Draws)
                        {
                            try
                            {
                                var boundDraw = operation with { Matrices = matrices, Values = MergeValues(operation.Values, values) };
                                DrawObject(material, boundDraw, mesh, view, projection, eye, width, height, time, transparentPass);
                                drawn = true;
                                if (transparentPass)
                                {
                                    drawnOperations.Add((item, material, boundDraw, matrices));
                                    if (!operation.Pass.State.Blend)
                                    {
                                        drewUnblended = true;
                                    }
                                    else if (operation.Pass.State.Destination == ShaderPreviewBlend.One && operation.Pass.State.Operation == ShaderPreviewBlendOp.Add)
                                    {
                                        drewAdditive = true;
                                    }
                                }
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                Logger.Warning($"Scene shader pass '{operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }

                        if (drawn)
                        {
                            rendered.Add(item.ItemIndex);
                        }
                    }
                }

                void DrawTransparentDepthOnly(List<(Scene3DShaderDraw Item, SceneMaterial Material, ShaderPreviewDraw Operation, Dictionary<string, NumericsMatrix4x4> Matrices)> drawnOperations)
                {
                    foreach (var (item, material, operation, _) in drawnOperations)
                    {
                        token.ThrowIfCancellationRequested();
                        var pass = operation.Pass;
                        var gpu = GetPass(pass);
                        var depthPipeline = GetDepthOnlyPipeline(pass, gpu);
                        var mesh = _meshes[item.MeshKey];
                        _device.ClearBindings();
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: default,
                            DepthTarget: _transparentDepthTexture,
                            Pipeline: depthPipeline,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: width,
                            ViewportHeight: height));
                        _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                        BindStage(material, pass.Vertex, operation, ShaderPreviewProgramKind.Vertex, gpu.UnusedVertexParameter, view, projection, eye, width, time);
                        _device.DrawIndexed(mesh.Count);
                    }
                }
            }
        }

        private static Dictionary<string, NumericsVector4> BuildFrameValues(ShaderPreviewScene scene, int width, int height, NumericsMatrix4x4 projection)
        {
            float near = MathF.Abs(projection.M33) > 1e-6f ? projection.M43 / projection.M33 : ShaderPreviewCamera.Near;
            float far = MathF.Abs(projection.M33 + 1f) > 1e-6f ? projection.M43 / (projection.M33 + 1f) : ShaderPreviewCamera.Far;
            if (!float.IsFinite(near) || near <= 0f)
            {
                near = ShaderPreviewCamera.Near;
            }

            if (!float.IsFinite(far) || far <= near)
            {
                far = near * 1000f;
            }

            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_ScreenParams"] = screen,
                ["_ScaledScreenParams"] = screen,
                ["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height),
                ["_ProjectionParams"] = new NumericsVector4(1f, near, far, 1f / far),
                ["_ZBufferParams"] = ShaderPreviewService.DepthParameters(near, far)
            };
            foreach (string name in scene.CameraTextures)
            {
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            return values;
        }

        private static IReadOnlyDictionary<string, NumericsVector4> MergeValues(
            IReadOnlyDictionary<string, NumericsVector4>? own,
            IReadOnlyDictionary<string, NumericsVector4> frame)
        {
            if (own == null || own.Count == 0)
            {
                return frame;
            }

            var merged = new Dictionary<string, NumericsVector4>(frame, StringComparer.Ordinal);
            foreach (var (name, value) in own)
            {
                merged[name] = value;
            }

            return merged;
        }

        private void DrawObject(
            SceneMaterial material,
            ShaderPreviewDraw draw,
            (GpuBufferHandle Vertices, GpuBufferHandle Indices, int Count) mesh,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            bool transparentPass)
        {
            var pass = draw.Pass;
            var gpu = GetPass(pass);
            var pipeline = transparentPass ? GetTransparentPipeline(pass, gpu) : gpu.Pipeline;
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: _depthTexture,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height,
                StencilReference: pass.State.Stencil?.Reference ?? 0));
            _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            BindStage(material, pass.Vertex, draw, ShaderPreviewProgramKind.Vertex, gpu.UnusedVertexParameter, view, projection, eye, width, time);
            BindStage(material, pass.Fragment, draw, ShaderPreviewProgramKind.Pixel, null, view, projection, eye, width, time);
            _device.DrawIndexed(mesh.Count);
        }

        private GpuGraphicsPipelineHandle GetTransparentPipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu)
        {
            if (_transparentPipelines.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var adjusted = AdjustTransparentOverlayBlend(pass.State);
            var pipeline = adjusted == pass.State
                ? gpu.Pipeline
                : GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, adjusted, gpu.VertexAttributes, depthOnly: false);
            _transparentPipelines.Add(pass, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetDepthOnlyPipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu)
        {
            if (_depthOnlyPipelines.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var depthState = new ShaderPreviewState
            {
                Cull = pass.State.Cull,
                ZWrite = true,
                ZTest = ShaderPreviewDepth.LEqual,
                ZClip = pass.State.ZClip,
                OffsetFactor = pass.State.OffsetFactor,
                OffsetUnits = pass.State.OffsetUnits
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, fragment: null, depthState, gpu.VertexAttributes, depthOnly: true);
            _depthOnlyPipelines.Add(pass, pipeline);
            return pipeline;
        }

        private void BindStage(
            SceneMaterial material,
            ShaderPreviewStage stage,
            ShaderPreviewDraw draw,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int size,
            float time)
        {
            foreach (var buffer in stage.Buffers)
            {
                var data = ShaderPreviewService.BindConstants(material.Scene, draw, buffer, view, projection, eye, size, NoCapturedTextures,
                    time, 0f, null, null, null, null, unusedVertexParameter);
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

            foreach (var binding in stage.StructuredBuffers)
            {
                if ((draw.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                     material.Scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                    sbData != null)
                {
                    _device.SetStructuredBuffer(kind, binding.Slot, GetOrCreateNamedStructuredBuffer(binding.Name, sbData));
                }
                else
                {
                    _device.SetStructuredBuffer(kind, binding.Slot, GetOrCreateFallbackStructuredBuffer());
                }
            }

            foreach (var binding in stage.Textures)
            {
                string name = draw.TextureSource(binding.Name);
                ShaderPreviewRenderer.GpuTexture gpu;
                if (material.Scene.CameraTextures.Contains(name))
                {
                    gpu = ShaderPreviewService.IsCameraDepthInput(name) ? _depthCopy : _opaqueCopy;
                }
                else if (!material.Textures.TryGetValue(name, out gpu))
                {
                    if (!material.Scene.Textures.TryGetValue(name, out var texture))
                    {
                        throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                    }

                    gpu = GetOrUploadSharedTexture(texture, name);
                    material.Textures.Add(name, gpu);
                }

                _device.SetTexture(kind, binding.Slot, gpu.Image);
                if (binding.SamplerSlot >= 0)
                {
                    _device.SetSampler(kind, binding.SamplerSlot, gpu.Sampler);
                }
            }

            foreach (var binding in stage.InlineSamplers)
            {
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(binding.Filter, binding.Wrap, Comparison: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }

                _device.SetSampler(kind, binding.Slot, sampler);
            }
        }

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(ShaderPreviewTexture texture, string name)
        {
            if (_texturesByReference.TryGetValue(texture, out var cachedByRef))
            {
                return cachedByRef;
            }

            var key = SharedTextureKey.Create(texture);
            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, name);
                _sharedTextures.Add(key, gpu);
            }

            _texturesByReference[texture] = gpu;
            return gpu;
        }

        private GpuBufferHandle GetOrCreateNamedStructuredBuffer(string name, ShaderPreviewStructuredBufferData data)
        {
            int stride = Math.Max(4, data.Stride);
            string key = $"{name}@{stride}";
            if (!_namedStructuredBuffers.TryGetValue(key, out var handle))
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
                _namedStructuredBuffers.Add(key, handle);
            }
            return handle;
        }

        private GpuBufferHandle GetOrCreateFallbackStructuredBuffer()
        {
            if (!_fallbackStructuredBuffer.IsValid)
            {
                _fallbackStructuredBuffer = _device.CreateBuffer(new byte[64 * 16], PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: 16);
            }
            return _fallbackStructuredBuffer;
        }

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, attributes, depthOnly: false);
            gpu = new SceneGpuPass(pipeline, attributes, ShaderPreviewRenderer.FindUnusedVertexTransform(pass));
            _passes.Add(pass, gpu);
            return gpu;
        }

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipeline(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewState state,
            PreviewVertexAttribute[] attributes,
            bool depthOnly)
        {
            var key = new PipelineCacheKey(
                state,
                BytecodeDigest.Compute(vertex.Bytecode),
                depthOnly ? default : BytecodeDigest.Compute(fragment?.Bytecode),
                depthOnly);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: depthOnly ? null : fragment,
                State: state,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: depthOnly));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }

        private void EnsureTargets(int width, int height)
        {
            if (width == _targetWidth && height == _targetHeight && _linearTargets == _linearMaterials && _target.IsValid)
            {
                return;
            }

            foreach (var texture in _targetTextures)
            {
                ReleaseTexture(texture);
            }
            foreach (var sampler in _targetSamplers)
            {
                ReleaseSampler(sampler);
            }

            _targetTextures.Clear();
            _targetSamplers.Clear();
            _targetWidth = width;
            _targetHeight = height;
            _linearTargets = _linearMaterials;

            _target = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource,
                Srgb: _linearTargets)));
            _depthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)));
            _transparentDepthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)));

            var opaque = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                Srgb: _linearTargets)));
            _opaqueCopy = new ShaderPreviewRenderer.GpuTexture(opaque, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(1, 1, 1, 0))));

            var depthCopy = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination)));
            _depthCopy = new ShaderPreviewRenderer.GpuTexture(depthCopy, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(0, 1, 1, 0))));

            GpuTextureHandle TrackTexture(GpuTextureHandle handle)
            {
                _targetTextures.Add(handle);
                return handle;
            }

            GpuSamplerHandle TrackSampler(GpuSamplerHandle handle)
            {
                _targetSamplers.Add(handle);
                return handle;
            }
        }

        private void ReleaseBuffer(GpuBufferHandle handle)
        {
            if (handle.IsValid && _device is D3D11PreviewDevice d3d11)
            {
                d3d11.DestroyBuffer(handle);
            }
        }

        private void ReleaseTexture(GpuTextureHandle handle)
        {
            if (handle.IsValid && _device is D3D11PreviewDevice d3d11)
            {
                d3d11.DestroyTexture(handle);
            }
        }

        private void ReleaseSampler(GpuSamplerHandle handle)
        {
            if (handle.IsValid && _device is D3D11PreviewDevice d3d11)
            {
                d3d11.DestroySampler(handle);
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
                if (_device is D3D11PreviewDevice)
                {
                    using (_device.EnterContextScope())
                    {
                        foreach (var gpu in _sharedTextures.Values)
                        {
                            ReleaseTexture(gpu.Image);
                            ReleaseSampler(gpu.Sampler);
                        }
                        foreach (var mesh in _meshes.Values)
                        {
                            ReleaseBuffer(mesh.Vertices);
                            ReleaseBuffer(mesh.Indices);
                        }
                        foreach (var texture in _targetTextures)
                        {
                            ReleaseTexture(texture);
                        }
                        foreach (var sampler in _targetSamplers)
                        {
                            ReleaseSampler(sampler);
                        }
                    }
                }
            }
            finally
            {
                _sharedTextures.Clear();
                _texturesByReference.Clear();
                _materials.Clear();
                _meshes.Clear();
                _passes.Clear();
                _pipelines.Clear();
                _transparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _constantBuffers.Clear();
                _inlineSamplers.Clear();
                _namedStructuredBuffers.Clear();
                _targetTextures.Clear();
                _targetSamplers.Clear();
                _device.Dispose();
            }
        }
    }
}
