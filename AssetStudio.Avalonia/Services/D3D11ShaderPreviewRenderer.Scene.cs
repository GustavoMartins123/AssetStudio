using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using static AssetStudio.Avalonia.Services.D3D11PreviewDevice;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

public sealed record Scene3DShaderFrame(int Width, int Height, byte[] RgbaPixels, float[] Depth, IReadOnlySet<int> RenderedItemIndices);

internal readonly record struct Scene3DShaderDraw(int ItemIndex, int MaterialKey, int MeshKey, NumericsMatrix4x4 WorldUnity, float ViewDepth);

internal sealed unsafe partial class D3D11ShaderPreviewRenderer
{
    private static readonly IReadOnlySet<string> NoCapturedTextures = new HashSet<string>(StringComparer.Ordinal);

    internal static bool SupportsSceneRendering(ShaderPreviewScene scene, out string reason)
    {
        if ((scene.CameraTextures.Count != 0 && !scene.UniversalPipeline) || scene.ImageEffect != null || scene.StereoLayout != null || scene.DepthBlitSamples != 0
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
                if (stage.StructuredBuffers.Length != 0 && !scene.UniversalPipeline)
                {
                    reason = $"pass '{draw.Pass.PassName}' reads structured buffers";
                    return false;
                }

                foreach (var binding in stage.Textures)
                {
                    string source = draw.TextureSource(binding.Name);
                    if (!scene.Textures.ContainsKey(source) && !(scene.UniversalPipeline && scene.CameraTextures.Contains(source)))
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

    internal sealed class SceneRenderer : IDisposable
    {
        private const int SrgbRgba8 = 29;
        private const int TargetProbeSize = 128;
        private readonly D3D11PreviewDevice _device;
        private readonly Dictionary<int, SceneMaterial> _materials = new();
        private readonly Dictionary<int, (nint Vertices, nint Indices, int Count)> _meshes = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuPass> _passes = new();
        private readonly Dictionary<ShaderPreviewBuffer, nint> _constantBuffers = new();
        private readonly Dictionary<(int Filter, int Wrap, bool Comparison), nint> _inlineSamplers = new();
        private readonly List<nint> _targetResources = new();
        private int _targetWidth, _targetHeight;
        private bool _linearTargets, _linearMaterials;
        private nint _target, _targetView, _depthTexture, _depthView, _colorStaging, _depthStaging;
        private GpuTexture _opaqueCopy, _depthCopy;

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
            public Dictionary<string, GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
        }

        public SceneRenderer()
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Scene shader rendering requires Direct3D 11 on Windows.");
            }

            _device = new D3D11PreviewDevice();
        }

        public int MaterialCount => _materials.Count;

        public bool HasMaterial(int key) => _materials.ContainsKey(key);

        public bool HasMesh(int key) => _meshes.ContainsKey(key);

        public void AddMaterial(int key, ShaderPreviewScene scene)
        {
            if (!SupportsSceneRendering(scene, out string reason))
            {
                throw new NotSupportedException(reason);
            }

            var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
            bool transparent = scene.UniversalPipeline ? scene.RenderQueue > 2500 : draws.Any(static d => d.Pass.State.Blend);
            var material = new SceneMaterial(scene, draws, transparent);
            var probeMatrices = BuildObjectMatrices(NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity);
            var probeValues = BuildFrameValues(scene, TargetProbeSize, TargetProbeSize, NumericsMatrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f));
            foreach (var draw in draws)
            {
                var gpu = GetPass(draw.Pass);
                var probe = draw with { Matrices = probeMatrices, Values = MergeValues(draw.Values, probeValues) };
                foreach (var stage in new[] { draw.Pass.Vertex, draw.Pass.Fragment })
                {
                    foreach (var buffer in stage.Buffers)
                    {
                        ShaderPreviewService.BindConstants(scene, probe, buffer, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity,
                            NumericsVector3.Zero, TargetProbeSize, NoCapturedTextures, 0f, 0f, null, null, null, null,
                            ReferenceEquals(stage, draw.Pass.Vertex) ? gpu.UnusedVertexParameter : null);
                    }
                }
            }

            _materials[key] = material;
            _linearMaterials |= scene.UniversalPipeline;
        }

        public void AddMesh(int key, float[] interleavedRightHanded, int[] indicesRightHanded)
        {
            int vertexCount = interleavedRightHanded.Length / 8;
            var vertices = new Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * 8;
                vertices[v] = new Vertex(
                    new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                    new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                    new NumericsVector4(1f, 0f, 0f, 1f),
                    NumericsVector4.One,
                    new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f));
            }

            var indices = ConvertSceneIndices(indicesRightHanded);
            if (vertices.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }

            _meshes[key] = (_device.CreateBuffer<Vertex>(vertices, BindVertexBuffer), _device.CreateBuffer<uint>(indices, BindIndexBuffer), indices.Length);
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
            width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
            height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
            EnsureTargets(width, height);
            _device.ClearBindings();
            _device.ClearColor(_targetView, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
            _device.ClearDepth(_depthView, 1f);

            var visible = draws.Where(d => _materials.ContainsKey(d.MaterialKey) && _meshes.ContainsKey(d.MeshKey)).ToList();
            var opaque = visible.Where(d => !_materials[d.MaterialKey].Transparent).OrderBy(d => d.MaterialKey).ThenBy(d => d.ViewDepth).ToList();
            var transparent = visible.Where(d => _materials[d.MaterialKey].Transparent)
                .OrderBy(d => _materials[d.MaterialKey].Scene.RenderQueue).ThenByDescending(d => d.ViewDepth).ToList();
            var frameValues = new Dictionary<SceneMaterial, Dictionary<string, NumericsVector4>>();
            var rendered = new HashSet<int>();
            DrawList(opaque);
            if (transparent.Count > 0)
            {
                _device.ClearBindings();
                _device.CopyColor(_target, _opaqueCopy.Image, _linearTargets ? SrgbRgba8 : Rgba8, multisampled: false);
                _device.CopyColor(_depthTexture, _depthCopy.Image, R32Float, multisampled: false);
                DrawList(transparent);
            }

            _device.ClearBindings();
            var colors = _device.ReadPixels(_target, _colorStaging, _linearTargets ? SrgbRgba8 : Rgba8, width, height);
            var depthBytes = _device.ReadPixels(_depthTexture, _depthStaging, R32Float, width, height);
            return new Scene3DShaderFrame(width, height, colors, MemoryMarshal.Cast<byte, float>(depthBytes).ToArray(), rendered);

            void DrawList(List<Scene3DShaderDraw> list)
            {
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
                            DrawObject(material, operation with { Matrices = matrices, Values = MergeValues(operation.Values, values) },
                                mesh, view, projection, eye, width, height, time);
                            drawn = true;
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
            (nint Vertices, nint Indices, int Count) mesh,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time)
        {
            var pass = draw.Pass;
            var gpu = GetPass(pass);
            _device.ClearBindings();
            _device.SetPass(_targetView, _depthView, gpu.Blend, gpu.Depth, pass.State.Stencil?.Reference ?? 0, gpu.Rasterizer, width, 0, 0, 0, height);
            _device.SetGeometry(gpu.Layout, mesh.Vertices, mesh.Indices, (uint)sizeof(Vertex), TriangleList);
            _device.SetShader(gpu.Vertex, ShaderPreviewProgramKind.Vertex);
            _device.SetShader(gpu.Pixel, ShaderPreviewProgramKind.Pixel);
            BindStage(material, pass.Vertex, draw, ShaderPreviewProgramKind.Vertex, gpu.UnusedVertexParameter, view, projection, eye, width, time);
            BindStage(material, pass.Fragment, draw, ShaderPreviewProgramKind.Pixel, null, view, projection, eye, width, time);
            _device.Draw(mesh.Count);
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
                if (_constantBuffers.TryGetValue(buffer, out nint gpuBuffer))
                {
                    _device.UpdateBuffer<byte>(gpuBuffer, data);
                }
                else
                {
                    gpuBuffer = _device.CreateBuffer<byte>(data, BindConstantBuffer, mutable: true);
                    _constantBuffers.Add(buffer, gpuBuffer);
                }

                _device.SetConstantBuffer(gpuBuffer, buffer.Slot, kind);
            }

            foreach (var binding in stage.Textures)
            {
                string name = draw.TextureSource(binding.Name);
                GpuTexture gpu;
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

                    gpu = UploadTexture(_device, texture, name);
                    material.Textures.Add(name, gpu);
                }

                _device.SetTexture(gpu.View, binding.Slot, kind);
                if (binding.SamplerSlot >= 0)
                {
                    _device.SetSampler(gpu.Sampler, binding.SamplerSlot, kind);
                }
            }

            foreach (var binding in stage.InlineSamplers)
            {
                var settings = (binding.Filter, binding.Wrap, binding.Comparison);
                if (!_inlineSamplers.TryGetValue(settings, out nint sampler))
                {
                    sampler = CreateSampler(_device, binding.Filter, binding.Wrap, anisotropy: 1, bias: 0, comparison: binding.Comparison);
                    _inlineSamplers.Add(settings, sampler);
                }

                _device.SetSampler(sampler, binding.Slot, kind);
            }
        }

        private GpuPass GetPass(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            gpu = new GpuPass(
                CreateInputLayout(_device, pass.Vertex.Bytecode, usesSecondaryUv: false, uiElements: false),
                _device.CreateShader(pass.Vertex.Bytecode, ShaderPreviewProgramKind.Vertex),
                _device.CreateShader(pass.Fragment.Bytecode, ShaderPreviewProgramKind.Pixel),
                0,
                0,
                0,
                CreateBlend(_device, pass.State),
                CreateDepth(_device, pass.State),
                _device.CreateRasterizerState(new RasterizerDesc
                {
                    FillMode = 3, CullMode = (int)pass.State.Cull, FrontCounterClockwise = 1,
                    DepthClipEnable = pass.State.ZClip ? 1 : 0, DepthBias = pass.State.OffsetUnits, SlopeScaledDepthBias = pass.State.OffsetFactor
                }),
                FindUnusedVertexTransform(pass));
            _passes.Add(pass, gpu);
            return gpu;
        }

        private void EnsureTargets(int width, int height)
        {
            if (width == _targetWidth && height == _targetHeight && _linearTargets == _linearMaterials && _target != 0)
            {
                return;
            }

            foreach (var resource in _targetResources)
            {
                _device.Destroy(resource);
            }

            _targetResources.Clear();
            _targetWidth = width;
            _targetHeight = height;
            _linearTargets = _linearMaterials;
            var color = new TextureDesc
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = _linearTargets ? SrgbRgba8 : Rgba8, SampleCount = 1, BindFlags = BindRenderTarget
            };
            _target = Track(_device.CreateTexture(color));
            _targetView = Track(_device.CreateRenderView(_target));
            var depth = color;
            depth.Format = R32Typeless;
            depth.BindFlags = BindDepthStencil;
            _depthTexture = Track(_device.CreateTexture(depth));
            _depthView = Track(_device.CreateDepth32View(_depthTexture, 1));
            var staging = color;
            staging.BindFlags = 0;
            staging.Usage = 3;
            staging.CpuAccess = 0x20000;
            _colorStaging = Track(_device.CreateTexture(staging));
            staging.Format = R32Float;
            _depthStaging = Track(_device.CreateTexture(staging));
            var copy = color;
            copy.BindFlags = BindShaderResource;
            nint opaque = Track(_device.CreateTexture(copy));
            _opaqueCopy = new GpuTexture(opaque, Track(_device.CreateShaderView(opaque)), Track(CreateSampler(_device, 1, 1, 1, 0)));
            copy.Format = R32Float;
            nint depthCopy = Track(_device.CreateTexture(copy));
            _depthCopy = new GpuTexture(depthCopy, Track(_device.CreateShaderView(depthCopy)), Track(CreateSampler(_device, 0, 1, 1, 0)));

            nint Track(nint resource)
            {
                _targetResources.Add(resource);
                return resource;
            }
        }

        public void Dispose() => _device.Dispose();
    }
}
