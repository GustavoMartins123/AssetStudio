#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DSkyboxAndOriginTests
{
    [Fact]
    public void AssetHandleOrigin_ClearCache_PreservesKeyOriginIdStabilityAcrossConcurrentManagers()
    {
        var probeFile = "origin_stability_" + Guid.NewGuid().ToString("N") + ".assets";
        var probePath = $@"C:\VirtualProject\{probeFile}";
        var originBefore = AssetHandleOrigin.Intern(probeFile, probePath);
        Assert.True(originBefore.KeyOriginId > 0);

        var liveIndex = new ProjectIndex();
        var handle = AssetHandle.CreateCanonical(
            originBefore,
            pathId: 123456L,
            name: "TestMaterial",
            type: ClassIDType.Material);
        liveIndex.AddHandle(handle);

        // Simulate an external AssetsManager disposing and clearing shared origin/hash caches.
        AssetHandle.ClearSourceHashCache();

        var originAfter = AssetHandleOrigin.Intern(probeFile, probePath);
        Assert.Equal(originBefore.KeyOriginId, originAfter.KeyOriginId);
        Assert.Equal(originBefore.SourceHash, originAfter.SourceHash);
        Assert.Equal(originBefore.UniqueIdPrefix, originAfter.UniqueIdPrefix);

        var resolvedByKey = liveIndex.GetHandle(new AssetHandleKey(originAfter.KeyOriginId, 123456L));
        Assert.NotNull(resolvedByKey);
        Assert.Equal(123456L, resolvedByKey!.PathID);
        Assert.Equal("TestMaterial", resolvedByKey.Name);

        var resolvedById = liveIndex.GetHandle(handle.UniqueID);
        Assert.NotNull(resolvedById);
        Assert.Equal(123456L, resolvedById!.PathID);
    }

    [Fact]
    public void SkyboxPreviewTypeSceneMesh_AcceptedBySupportsSceneRenderingAndAddMaterial_NotMarkedTransparent()
    {
        var skyMeshScene = CreateSyntheticScene(
            name: "Custom/SceneSkyDome",
            geometry: ShaderPreviewGeometry.Skybox,
            renderQueue: 1000,
            blend: false,
            skyboxSide: -1);

        bool supported = D3D11ShaderPreviewRenderer.SupportsSceneRendering(skyMeshScene, out string reason);
        Assert.True(supported, $"Expected Skybox scene mesh with SkyboxSide=-1 to be supported, got: {reason}");
        Assert.Equal(string.Empty, reason);

        var sixSidedScene = CreateSyntheticScene(
            name: "Skybox/6 Sided",
            geometry: ShaderPreviewGeometry.Skybox,
            renderQueue: 1000,
            blend: false,
            skyboxSide: 0);
        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(sixSidedScene, out _));

        using var device = new RecordingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, skyMeshScene);
        Assert.True(renderer.HasMaterial(1));

        var materialsField = typeof(D3D11ShaderPreviewRenderer.SceneRenderer)
            .GetField("_materials", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(materialsField);
        var materialsDict = materialsField!.GetValue(renderer);
        Assert.NotNull(materialsDict);
        var indexer = materialsDict!.GetType().GetProperty("Item");
        Assert.NotNull(indexer);
        var sceneMaterial = indexer!.GetValue(materialsDict, [1]);
        Assert.NotNull(sceneMaterial);
        var transparentProp = sceneMaterial!.GetType().GetProperty("Transparent", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(transparentProp);
        Assert.False((bool)transparentProp!.GetValue(sceneMaterial)!);
    }

    [Fact]
    public void GlobalSkybox_ReversedZDepthTest_DrawsAfterOpaquesAndProjectsToReversedFarPlane()
    {
        var opaqueScene = CreateSyntheticScene(
            name: "Universal Render Pipeline/Lit",
            geometry: ShaderPreviewGeometry.Sphere,
            renderQueue: 2000,
            blend: false,
            skyboxSide: -1);
        var globalSkyScene = CreateSyntheticScene(
            name: "Skybox/Procedural",
            geometry: ShaderPreviewGeometry.Skybox,
            renderQueue: 1000,
            blend: false,
            skyboxSide: -1);

        using var device = new RecordingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, opaqueScene);
        renderer.SetSkyboxMaterial(globalSkyScene);

        var vertices = new ShaderPreviewRenderer.Vertex[3]
        {
            new(new(-1f, -1f, -3f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, NumericsVector4.Zero, BlendWeights: NumericsVector4.UnitX),
            new(new(1f, -1f, -3f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, NumericsVector4.Zero, BlendWeights: NumericsVector4.UnitX),
            new(new(0f, 1f, -3f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, NumericsVector4.Zero, BlendWeights: NumericsVector4.UnitX)
        };
        renderer.AddMesh(1, vertices, [0u, 1u, 2u]);

        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 500f);
        var draw = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: 1,
            MeshKey: 1,
            WorldUnity: NumericsMatrix4x4.Identity,
            ViewDepth: 5f);

        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = false };
        renderer.Render([draw], view, proj, eye, 64, 64, 0f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);

        // Verify the scene skybox draw (24x12 subdivided sphere => 1728 indices) ran with Reversed-Z GEqual + ZWrite=false
        // against the scene depth target, AFTER the 3-index opaque draw.
        const int expectedSphereIndexCount = 24 * 12 * 6;
        int opaqueDrawOrder = device.RecordedDraws.FindIndex(d => d.IndexCount == 3 && d.DepthTargetValid);
        int skySceneDrawOrder = device.RecordedDraws.FindIndex(d => d.IndexCount == expectedSphereIndexCount && d.DepthTargetValid);
        Assert.True(opaqueDrawOrder >= 0, "Expected an opaque draw with a valid depth target.");
        Assert.True(skySceneDrawOrder > opaqueDrawOrder, "Expected the global skybox to draw after opaque geometry.");

        var skyDraw = device.RecordedDraws[skySceneDrawOrder];
        Assert.True(skyDraw.DepthTargetValid);
        Assert.Equal(ShaderPreviewDepth.GEqual, skyDraw.PipelineState.ZTest);
        Assert.False(skyDraw.PipelineState.ZWrite);

        // Verify the skybox Reversed-Z projection maps any forward unit-sphere point to exact z_ndc = 0.0
        // so GEqual never overwrites opaque geometry (whose depth > 0.0 in Reversed-Z).
        var buildProj = typeof(D3D11ShaderPreviewRenderer.SceneRenderer)
            .GetMethod("BuildSkyboxProjectionMatrix", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(buildProj);
        var reversedProj = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(proj, 0.1f, 500f);
        var skyProj = (NumericsMatrix4x4)buildProj!.Invoke(null, [reversedProj, 64, 64, true])!;
        var viewPoint = new NumericsVector4(0.2f, 0.3f, -1f, 1f);
        var clip = NumericsVector4.Transform(viewPoint, skyProj);
        Assert.True(clip.W > 0f);
        Assert.Equal(0f, clip.Z / clip.W, precision: 6);
    }

    [Fact]
    public void BuildMissingMaterialDiagnostic_ReportsUnassignedPathIdZero()
    {
        using var manager = new AssetsManager();
        using var session = new Scene3DShaderAssetSession(manager, _ => null);

        var item = new Scene3DRenderItem
        {
            Name = "UnassignedMeshRenderer",
            SourceFileName = "level0",
            MaterialSourceFileName = "level0",
            MaterialPathId = 0,
            GameObjectPathId = 42
        };

        string diagnostic = session.BuildMissingMaterialDiagnostic(item, slot: 0);
        Assert.Contains("PathID=0", diagnostic, StringComparison.Ordinal);
        Assert.Contains("renderer has no material assigned (PathID=0)", diagnostic, StringComparison.Ordinal);
    }

    private static ShaderPreviewScene CreateSyntheticScene(
        string name,
        ShaderPreviewGeometry geometry,
        int renderQueue,
        bool blend,
        int skyboxSide)
    {
        var vsBytes = SceneRendererBuiltinShaders.ShadowCasterOpaqueVs;
        var psBytes = SceneRendererBuiltinShaders.ShadowCasterOpaquePs;
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = renderQueue >= 2000 && !blend,
            Blend = blend
        };
        var pass = new LegacyShaderPreviewPass(
            name,
            "Forward",
            "UniversalForward",
            [],
            state,
            new ShaderPreviewStage(vsBytes, [], []),
            new ShaderPreviewStage(psBytes, [], []));
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new NumericsVector3(0.3f, 0.8f, 0.5f)), NumericsVector3.One);
        return new ShaderPreviewScene(
            name,
            geometry,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light, skyboxSide)],
            AmbientLinear: new NumericsVector3(0.1f),
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            RenderQueue = renderQueue
        };
    }

    private sealed class RecordingPreviewDevice : IShaderPreviewDevice
    {
        public readonly record struct RecordedDraw(int IndexCount, int StartIndex, bool DepthTargetValid, ShaderPreviewState PipelineState);

        private int _nextId = 1;
        private readonly Dictionary<GpuGraphicsPipelineHandle, ShaderPreviewState> _pipelineStates = new();
        private PreviewRenderPassDesc _currentPass;

        public List<RecordedDraw> RecordedDraws { get; } = [];
        public string BackendName => "Recording";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);
        public IDisposable EnterContextScope() => NoOpScope.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
        {
            var handle = new GpuGraphicsPipelineHandle(_nextId++);
            _pipelineStates[handle] = desc.State;
            return handle;
        }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) => _currentPass = pass;
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0)
        {
            _pipelineStates.TryGetValue(_currentPass.Pipeline, out var state);
            RecordedDraws.Add(new RecordedDraw(indexCount, startIndex, _currentPass.DepthTarget.IsValid, state ?? new ShaderPreviewState()));
        }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
            new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
        public void Dispose() { }
        private sealed class NoOpScope : IDisposable { public static readonly NoOpScope Instance = new(); public void Dispose() { } }
    }
}
