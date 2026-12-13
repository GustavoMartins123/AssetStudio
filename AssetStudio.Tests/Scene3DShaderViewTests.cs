#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DShaderViewTests
{
    [Fact]
    public void SceneCamera_ProjectsUnityPointsWhereTheOpenGlViewDrawsThem()
    {
        var eyeRightHanded = new NVector3(3f, 2f, 5f);
        var viewRightHanded = NMatrix.CreateLookAt(eyeRightHanded, new NVector3(0.5f, 0f, 0f), NVector3.UnitY);
        var projectionOpenGl = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRightHanded, projectionOpenGl, eyeRightHanded);

        var unityPoint = new NVector3(-0.7f, 0.4f, 1.2f);
        var rightHandedPoint = new NVector3(-unityPoint.X, unityPoint.Y, unityPoint.Z);
        var gl = NVector4.Transform(new NVector4(rightHandedPoint, 1f), viewRightHanded * projectionOpenGl);
        var d3d = NVector4.Transform(new NVector4(unityPoint, 1f), view * projection);

        Assert.Equal(gl.X / gl.W, d3d.X / d3d.W, 4);
        Assert.Equal(gl.Y / gl.W, d3d.Y / d3d.W, 4);
        Assert.Equal(0.5f * (gl.Z / gl.W) + 0.5f, d3d.Z / d3d.W, 4);
        Assert.Equal(new NVector3(-3f, 2f, 5f), eye);
    }

    [Fact]
    public void ObjectMatrices_CombineWorldViewAndProjection()
    {
        var world = NMatrix.CreateScale(2f) * NMatrix.CreateTranslation(1f, 2f, 3f);
        var view = NMatrix.CreateLookAt(new NVector3(0, 0, 10), NVector3.Zero, NVector3.UnitY);
        var projection = NMatrix.CreatePerspectiveFieldOfView(1f, 1.5f, 0.1f, 100f);

        var matrices = D3D11ShaderPreviewRenderer.BuildObjectMatrices(world, view, projection);

        Assert.Equal(world * view * projection, matrices["glstate_matrix_mvp"]);
        Assert.Equal(world * view * projection, matrices["unity_MatrixMVP"]);
        Assert.Equal(world, matrices["unity_ObjectToWorld"]);
        Assert.True(NMatrix.Invert(world, out var inverse));
        Assert.Equal(inverse, matrices["_World2Object"]);
        Assert.Equal(world * view, matrices["unity_MatrixMV"]);
    }

    [Fact]
    public void SceneSupport_AcceptsPlainForwardPassesAndRejectsCameraInputs()
    {
        var pass = CreatePass("_MainTex");
        var texture = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[4], 1, 0, 1, 0f);
        var textures = new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = texture };

        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, textures), out var reason), reason);

        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { new ShaderPreviewGrab("_GrabTexture", false), Draw(pass) }, textures), out reason), reason);

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, new Dictionary<string, ShaderPreviewTexture>()), out reason));
        Assert.Contains("_MainTex", reason, StringComparison.Ordinal);

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, textures, cameraTextures: new HashSet<string> { "_CameraDepthTexture" }), out _));

        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, textures, ShaderPreviewGeometry.Particles), out reason), reason);

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, textures, ShaderPreviewGeometry.ScreenQuad), out _));

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(CreateScene(Array.Empty<ShaderPreviewOperation>(), textures), out reason));
        Assert.Contains("no forward pass", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SceneIndices_KeepTheSceneWindingThatDirect3DTreatsAsFront()
    {
        Assert.Equal(new uint[] { 0, 2, 1, 3, 4, 5 }, D3D11ShaderPreviewRenderer.ConvertSceneIndices(new[] { 0, 2, 1, 3, 4, 5, 6 }));
    }

    [Fact]
    public void BuildSceneMeshVertices_PreservesTangentsVertexColorsAndSecondaryUvs()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "AttrMesh";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new[] { 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f };
        mesh.m_Normals = new[] { 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f };
        mesh.m_Tangents = new[] { 0f, 0f, 1f, -1f, 0f, 1f, 0f, 1f, 1f, 0f, 0f, -1f };
        mesh.m_Colors = new[] { 0.25f, 0.5f, 0.75f, 0.9f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0.5f };
        mesh.m_UV0 = new[] { 0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f };
        mesh.m_UV1 = new[] { 0.7f, 0.8f, 0.9f, 1.0f, 0.2f, 0.3f };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };
        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.indexCount = 3;
        subMesh.vertexCount = 3;
        mesh.m_SubMeshes = new[] { subMesh };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());

        var (vertices, indices) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh);

        Assert.Equal(3, vertices.Length);
        Assert.Equal(3, indices.Length);
        Assert.Equal(new NVector4(1f, 2f, 3f, 1f), vertices[0].Position);
        Assert.Equal(new NVector4(0f, 0f, 1f, -1f), vertices[0].Tangent);
        Assert.Equal(new NVector4(0.25f, 0.5f, 0.75f, 0.9f), vertices[0].Color);
        Assert.Equal(0.1f, vertices[0].Uv.X, 4);
        Assert.Equal(0.2f, vertices[0].Uv.Y, 4);
        Assert.Equal(0.7f, vertices[0].Uv1.X, 4);
        Assert.Equal(0.8f, vertices[0].Uv1.Y, 4);
    }

    [Fact]
    public void BuildSceneMeshVertices_RemapsAttributesWhenMultiSubMeshSliceIsCompacted()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_VertexCount = 6;
        mesh.m_Vertices = new float[]
        {
            0f, 0f, 0f,  1f, 0f, 0f,  0f, 1f, 0f,
            10f, 2f, 3f, 11f, 2f, 3f, 10f, 3f, 3f
        };
        mesh.m_Normals = new float[]
        {
            0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f,
            0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f
        };
        mesh.m_Tangents = new float[]
        {
            1f, 0f, 0f, 1f,  1f, 0f, 0f, 1f,  1f, 0f, 0f, 1f,
            0f, 1f, 0f, -1f, 0f, 1f, 0f, -1f, 0f, 1f, 0f, -1f
        };
        mesh.m_Colors = new float[]
        {
            0.1f, 0.1f, 0.1f, 1f,  0.1f, 0.1f, 0.1f, 1f,  0.1f, 0.1f, 0.1f, 1f,
            0.9f, 0.4f, 0.2f, 0.8f, 0.9f, 0.4f, 0.2f, 0.8f, 0.9f, 0.4f, 0.2f, 0.8f
        };
        mesh.m_UV0 = new float[]
        {
            0f, 0f, 0f, 0f, 0f, 0f,
            0.25f, 0.75f, 0.5f, 0.75f, 0.25f, 0.95f
        };
        mesh.m_UV1 = new float[]
        {
            0f, 0f, 0f, 0f, 0f, 0f,
            0.6f, 0.9f, 0.7f, 0.9f, 0.6f, 1.0f
        };
        mesh.m_Indices = new List<uint> { 0, 1, 2, 3, 4, 5 };
        var sub0 = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub0.indexCount = 3;
        sub0.vertexCount = 3;
        var sub1 = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub1.indexCount = 3;
        sub1.vertexCount = 3;
        mesh.m_SubMeshes = new[] { sub0, sub1 };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());

        var (vertices, indices) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, firstSubMesh: 1, subMeshCount: 1);

        Assert.Equal(3, vertices.Length);
        Assert.Equal(3, indices.Length);
        Assert.Equal(new NVector4(10f, 2f, 3f, 1f), vertices[0].Position);
        Assert.Equal(new NVector4(0f, 1f, 0f, -1f), vertices[0].Tangent);
        Assert.Equal(new NVector4(0.9f, 0.4f, 0.2f, 0.8f), vertices[0].Color);
        Assert.Equal(0.6f, vertices[0].Uv1.X, 4);
        Assert.Equal(0.9f, vertices[0].Uv1.Y, 4);
    }

    [Fact]
    public void TransparentOverlayBlend_UsesPremultipliedAndAdditiveAlphaAndPromotesUnblendedPixels()
    {
        var alphaState = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.SrcAlpha,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha
        };
        var adjustedAlpha = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(alphaState);
        Assert.Equal(ShaderPreviewBlend.One, adjustedAlpha.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, adjustedAlpha.DestinationAlpha);

        var additiveState = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.One,
            SourceAlpha = ShaderPreviewBlend.SrcAlpha,
            DestinationAlpha = ShaderPreviewBlend.One
        };
        var adjustedAdditive = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(additiveState);
        Assert.Equal(ShaderPreviewBlend.Zero, adjustedAdditive.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, adjustedAdditive.DestinationAlpha);

        var unblendedState = new ShaderPreviewState { Blend = false };
        Assert.Equal(unblendedState, D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(unblendedState));

        byte[] rgba =
        {
            10, 40, 80, 0,   // drawn pixel with depth < 1 and zero alpha -> promote to 255
            20, 30, 40, 120, // already has alpha -> preserve
            50, 60, 70, 0    // background depth == 1 -> leave untouched
        };
        float[] depth = { 0.4f, 0.5f, 1.0f };
        D3D11ShaderPreviewRenderer.PromoteUnblendedTransparentAlpha(rgba, depth);
        Assert.Equal(255, rgba[3]);
        Assert.Equal(120, rgba[7]);
        Assert.Equal(0, rgba[11]);
    }

    [Fact]
    public void UnitySevenFixtureMaterials_RunInTheSceneShaderView()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var materials = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material && (h.Name == "fixture_mat" || h.Name == "fixture_standard"))
            .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.Equal(2, materials.Length);
        foreach (var material in materials)
        {
            Assert.True(material.m_Shader.TryGet(out var shader));
            var scene = ShaderPreviewService.Prepare(shader, material, (_, _) => throw new InvalidDataException(), manager.ResolveHandle, default);
            Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out var reason), $"{material.m_Name}: {reason}");
        }
    }

    [Fact]
    public void Scene3DPreviewViewModel_DefaultsShaderViewOnWhenAvailableAndPreservesUserToggleOnSceneReset()
    {
        var availableVm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        Assert.True(availableVm.IsShaderViewAvailable);
        Assert.True(availableVm.IsShaderViewEnabled);

        int resetCount = 0;
        var toggledHistory = new List<bool>();
        availableVm.ShaderViewSceneResetRequested += () => resetCount++;
        availableVm.ShaderViewToggled += enabled => toggledHistory.Add(enabled);

        availableVm.ShaderViewStatusText = "12 objects with real shaders";
        availableVm.ResetShaderViewForNewScene();
        Assert.True(availableVm.IsShaderViewEnabled);
        Assert.Equal(string.Empty, availableVm.ShaderViewStatusText);
        Assert.Equal(1, resetCount);
        Assert.Empty(toggledHistory);

        // Switching scenes via LoadSnapshot and ClearScene preserves ON preference.
        availableVm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "SceneA" });
        Assert.True(availableVm.IsSceneModeActive);
        Assert.True(availableVm.IsShaderViewEnabled);
        Assert.Equal(2, resetCount);

        availableVm.ClearScene();
        Assert.False(availableVm.IsSceneModeActive);
        Assert.True(availableVm.IsShaderViewEnabled);
        Assert.Equal(3, resetCount);

        // Explicit user toggle OFF persists across scene resets and scene loads.
        availableVm.UseOriginalShaders = false;
        Assert.False(availableVm.IsShaderViewEnabled);
        Assert.Equal(new[] { false }, toggledHistory);

        availableVm.ShaderViewStatusText = "stale";
        availableVm.ResetShaderViewForNewScene();
        Assert.False(availableVm.IsShaderViewEnabled);
        Assert.Equal(string.Empty, availableVm.ShaderViewStatusText);
        Assert.Equal(4, resetCount);

        availableVm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "SceneB" });
        Assert.False(availableVm.IsShaderViewEnabled);
        Assert.Equal(5, resetCount);

        // Unavailable host defaults OFF and coerces attempts to enable back to OFF.
        var unavailableVm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => false);
        Assert.False(unavailableVm.IsShaderViewAvailable);
        Assert.False(unavailableVm.IsShaderViewEnabled);
        unavailableVm.UseOriginalShaders = true;
        Assert.False(unavailableVm.IsShaderViewEnabled);
    }

    [Fact]
    public void SceneRenderer_ExecutesCrossPlatformOnAbstractDeviceAndDeduplicatesSharedGpuTextures()
    {
        var device = new RecordingScenePreviewDevice(ShaderPreviewBackendKind.Vulkan, "Mock Vulkan 1.2");
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        Assert.Equal(ShaderPreviewBackendKind.Vulkan, renderer.BackendKind);
        Assert.Equal("Mock Vulkan 1.2", renderer.BackendName);

        var pass = CreateTexturedDxbcPass("_MainTex");
        byte[] sharedPixels = [255, 128, 64, 255];
        var tex1 = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, sharedPixels, 1, 0, 1, 0f)
        {
            AssetCacheKey = "sharedassets0.assets:100:0:0"
        };
        var tex2 = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])sharedPixels.Clone(), 1, 0, 1, 0f)
        {
            AssetCacheKey = "sharedassets0.assets:100:0:0"
        };
        var tex3Different = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [10, 20, 30, 255], 1, 0, 1, 0f)
        {
            AssetCacheKey = "sharedassets0.assets:200:0:0"
        };

        var scene1 = CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = tex1 });
        var scene2 = CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = tex2 });
        var scene3 = CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = tex3Different });

        renderer.AddMaterial(1, scene1);
        Assert.Equal(1, renderer.CachedTextureCount);
        int gpuTexturesAfterFirst = device.CreatedTextures.Count;

        // Second material referencing the exact same AssetCacheKey reuses the uploaded GPU texture.
        renderer.AddMaterial(2, scene2);
        Assert.Equal(1, renderer.CachedTextureCount);
        Assert.Equal(gpuTexturesAfterFirst, device.CreatedTextures.Count);
        Assert.Equal(1, renderer.CachedPipelineCount);

        // Distinct texture key uploads a new GPU texture.
        renderer.AddMaterial(3, scene3);
        Assert.Equal(2, renderer.CachedTextureCount);
        Assert.Equal(gpuTexturesAfterFirst + 1, device.CreatedTextures.Count);

        float[] interleaved =
        {
            0f, 0f, 0f,  0f, 0f, 1f,  0f, 0f,
            1f, 0f, 0f,  0f, 0f, 1f,  1f, 0f,
            0f, 1f, 0f,  0f, 0f, 1f,  0f, 1f
        };
        renderer.AddMesh(10, interleaved, new[] { 0, 1, 2 });
        Assert.Equal(1, renderer.MeshCount);

        var view = NMatrix.CreateLookAt(new NVector3(0, 0, 5), NVector3.Zero, NVector3.UnitY);
        var proj = NMatrix.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var frame = renderer.Render(
            new[]
            {
                new Scene3DShaderDraw(ItemIndex: 100, MaterialKey: 1, MeshKey: 10, WorldUnity: NMatrix.Identity, ViewDepth: 5f),
                new Scene3DShaderDraw(ItemIndex: 101, MaterialKey: 2, MeshKey: 10, WorldUnity: NMatrix.CreateTranslation(1f, 0f, 0f), ViewDepth: 5f)
            },
            view,
            proj,
            new NVector3(0, 0, 5),
            width: 32,
            height: 24,
            time: 0.5f,
            token: CancellationToken.None);

        Assert.Equal(32, frame.Width);
        Assert.Equal(24, frame.Height);
        Assert.Equal(new[] { 100, 101 }, frame.RenderedItemIndices.OrderBy(static i => i).ToArray());
        Assert.Equal(0, device.ActiveScopeDepth);
        Assert.True(device.ScopeEnterCount > 0);
        Assert.True(device.DrawIndexedCount >= 2);
        Assert.Contains(device.ReadPixelsCalls, static c => c.Format == PreviewTextureFormat.Rgba8Unorm && c.Width == 32 && c.Height == 24);
        Assert.Contains(device.ReadPixelsCalls, static c => c.Format == PreviewTextureFormat.Depth32Float && c.Width == 32 && c.Height == 24);

        renderer.Dispose();
        renderer.Dispose(); // Idempotent dispose
        Assert.True(device.Disposed);
    }

    [Fact]
    public async Task SceneRenderer_AndWorker_ExposeGpuResidentStubs_ReuseGpuTextureAndClearOnDispose()
    {
        var device = new RecordingScenePreviewDevice(ShaderPreviewBackendKind.Direct3D11, "Mock D3D11");
        using var worker = new Scene3DShaderViewWorker(() => new D3D11ShaderPreviewRenderer.SceneRenderer(device));

        var pass = CreateTexturedDxbcPass("_MainTex");
        var texKey = new ShaderPreviewSceneCache.TextureCacheKey("sharedassets0.assets#deadbeef", 777, LinearColorSpace: true);
        string assetCacheKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(texKey, ShaderPreviewTextureDimension.Texture2D);

        var pixels = new byte[64 * 64 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = 200;
            pixels[i + 1] = 100;
            pixels[i + 2] = 50;
            pixels[i + 3] = 255;
        }

        var fullTex = new ShaderPreviewTexture(
            64, 64, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 1, Wrap: 0, Anisotropy: 4, MipBias: 0f,
            Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true)
        {
            AssetCacheKey = assetCacheKey
        };

        // Before any upload, stub lookup returns null.
        Assert.Null(worker.TryGetUploadedTextureStub(assetCacheKey, srgb: true, ShaderPreviewTextureDimension.Texture2D));

        // Upload material 1 with full texture.
        var scene1 = CreateScene([Draw(pass)], new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = fullTex });
        await worker.EnqueueUploadAsync(r => r.AddMaterial(1, scene1));
        int createdAfterMat1 = device.CreatedTextures.Count;

        // Resident stub must now be published with 0-byte Pixels and preserved LogicalPixelByteLength.
        var stub = worker.TryGetUploadedTextureStub(assetCacheKey, srgb: true, ShaderPreviewTextureDimension.Texture2D);
        Assert.NotNull(stub);
        Assert.True(stub!.IsGpuResidentStub);
        Assert.Empty(stub.Pixels);
        Assert.Equal(pixels.Length, stub.EffectivePixelByteLength);
        Assert.Equal(assetCacheKey, stub.AssetCacheKey);
        Assert.True(stub.Srgb);

        // Mismatched sRGB must not match the sRGB resident stub.
        Assert.Null(worker.TryGetUploadedTextureStub(assetCacheKey, srgb: false, ShaderPreviewTextureDimension.Texture2D));

        // Scoped cache view hits the GPU-resident stub without invoking the decode factory,
        // while the unscoped parent cache NEVER returns a stub.
        var parentCache = new ShaderPreviewSceneCache();
        var scopedCache = parentCache.CreateScopedView(worker.TryGetUploadedTextureStub);
        int decodeFactoryCalls = 0;
        var scopedHit = scopedCache.GetOrAddTexture(texKey, () => { decodeFactoryCalls++; return fullTex; });
        Assert.Equal(0, decodeFactoryCalls);
        Assert.True(scopedHit.IsGpuResidentStub);
        Assert.Same(stub, scopedHit);
        Assert.False(parentCache.TryGetTexture(texKey, out _));

        // Upload material 2 using ONLY the 0-byte GPU-resident stub -> must reuse GPU SRV with 0 new CreateTexture calls.
        var scene2 = CreateScene([Draw(pass)], new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = scopedHit });
        await worker.EnqueueUploadAsync(r => r.AddMaterial(2, scene2));
        Assert.Equal(createdAfterMat1, device.CreatedTextures.Count);

        // Defensive guard: passing an unknown 0-byte GPU-resident stub must throw InvalidOperationException
        // instead of attempting to upload an empty pixel buffer.
        var unknownStub = fullTex with
        {
            AssetCacheKey = "sharedassets0.assets#deadbeef:9999:2",
            Pixels = Array.Empty<byte>(),
            LogicalPixelByteLength = pixels.Length
        };
        Assert.True(unknownStub.IsGpuResidentStub);
        var badScene = CreateScene([Draw(pass)], new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = unknownStub });
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.EnqueueUploadAsync(r => r.AddMaterial(3, badScene)));
        Assert.Equal(createdAfterMat1, device.CreatedTextures.Count);

        // Disposing the worker clears resident stubs immediately.
        worker.Dispose();
        Assert.Null(worker.TryGetUploadedTextureStub(assetCacheKey, srgb: true, ShaderPreviewTextureDimension.Texture2D));
    }

    [Fact]
    public void ShaderPreviewSceneCache_DeduplicatesReaderAndTextureReadsAndEvictsLru()
    {
        var cache = new ShaderPreviewSceneCache(maxReaderEntries: 2, maxTextureEntries: 2, maxTextureBytes: 16);

        int readerFactoryCalls = 0;
        var reader1 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        var reader2 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        var reader3 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        var rk1 = new ShaderPreviewSceneCache.ReaderCacheKey("bundleA", 1);
        var rk2 = new ShaderPreviewSceneCache.ReaderCacheKey("bundleA", 2);
        var rk3 = new ShaderPreviewSceneCache.ReaderCacheKey("bundleA", 3);

        var r1a = cache.GetOrAddReader(rk1, () => { readerFactoryCalls++; return reader1; });
        var r1b = cache.GetOrAddReader(rk1, () => { readerFactoryCalls++; return reader2; });
        Assert.Same(reader1, r1a);
        Assert.Same(reader1, r1b);
        Assert.Equal(1, readerFactoryCalls);

        cache.GetOrAddReader(rk2, () => { readerFactoryCalls++; return reader2; });
        // Touch rk1 so rk2 becomes least-recently-used.
        Assert.True(cache.TryGetReader(rk1, out var hit1));
        Assert.Same(reader1, hit1);

        cache.GetOrAddReader(rk3, () => { readerFactoryCalls++; return reader3; });
        Assert.Equal(2, cache.ReaderCount);
        Assert.True(cache.TryGetReader(rk1, out _));
        Assert.False(cache.TryGetReader(rk2, out _));
        Assert.True(cache.TryGetReader(rk3, out _));

        int textureFactoryCalls = 0;
        var tk1 = new ShaderPreviewSceneCache.TextureCacheKey("bundleA", 10, false);
        var tk2 = new ShaderPreviewSceneCache.TextureCacheKey("bundleA", 11, false);
        var tk3 = new ShaderPreviewSceneCache.TextureCacheKey("bundleA", 12, false);
        var t2 = new ShaderPreviewTexture(2, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[8], 1, 0, 1, 0f);
        var t3 = new ShaderPreviewTexture(2, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[8], 1, 0, 1, 0f);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference<ShaderPreviewTexture> InsertFirstTexture(
            ShaderPreviewSceneCache targetCache,
            ShaderPreviewSceneCache.TextureCacheKey key,
            ShaderPreviewTexture fallback,
            ref int calls)
        {
            int localCalls = calls;
            var t1 = new ShaderPreviewTexture(2, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[8], 1, 0, 1, 0f);
            Assert.Same(t1, targetCache.GetOrAddTexture(key, () => { localCalls++; return t1; }));
            Assert.Same(t1, targetCache.GetOrAddTexture(key, () => { localCalls++; return fallback; }));
            calls = localCalls;
            return new WeakReference<ShaderPreviewTexture>(t1);
        }

        var weakT1 = InsertFirstTexture(cache, tk1, t2, ref textureFactoryCalls);
        Assert.Equal(1, textureFactoryCalls);

        cache.GetOrAddTexture(tk2, () => { textureFactoryCalls++; return t2; });
        Assert.Equal(2, cache.TextureCount);
        Assert.Equal(16, cache.TextureBytes);

        // Adding tk3 (8 bytes) exceeds 16-byte cap and evicts tk1 from the strong LRU.
        cache.GetOrAddTexture(tk3, () => { textureFactoryCalls++; return t3; });
        Assert.Equal(2, cache.TextureCount);
        Assert.Equal(16, cache.TextureBytes);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weakT1.TryGetTarget(out _));
        Assert.False(cache.TryGetTexture(tk1, out _));
        Assert.True(cache.TryGetTexture(tk2, out _));
        Assert.True(cache.TryGetTexture(tk3, out _));

        cache.Clear();
        Assert.Equal(0, cache.ReaderCount);
        Assert.Equal(0, cache.TextureCount);
        Assert.Equal(0, cache.TextureBytes);
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_CoalescesRendersLatestWinsAndCancelsPendingWorkOnClear()
    {
        var device = new RecordingScenePreviewDevice(ShaderPreviewBackendKind.OpenGL, "Mock OpenGL");
        using var worker = new Scene3DShaderViewWorker(() => new D3D11ShaderPreviewRenderer.SceneRenderer(device));

        using var firstRenderEntered = new ManualResetEventSlim(false);
        using var releaseFirstRender = new ManualResetEventSlim(false);

        var executedIds = new List<int>();
        var render1 = worker.ScheduleRender((_, _) =>
        {
            firstRenderEntered.Set();
            releaseFirstRender.Wait(TimeSpan.FromSeconds(5));
            lock (executedIds) executedIds.Add(1);
            return 1;
        });

        Assert.True(firstRenderEntered.Wait(TimeSpan.FromSeconds(5)));

        // Queue three rapid camera renders while render1 is still executing: 2 and 3 must be superseded by 4.
        var render2 = worker.ScheduleRender((_, _) => { lock (executedIds) executedIds.Add(2); return 2; });
        var render3 = worker.ScheduleRender((_, _) => { lock (executedIds) executedIds.Add(3); return 3; });
        var render4 = worker.ScheduleRender((_, _) => { lock (executedIds) executedIds.Add(4); return 4; });

        Assert.True(render2.IsCanceled);
        Assert.True(render3.IsCanceled);
        Assert.True(worker.HasPendingRender);

        releaseFirstRender.Set();

        Assert.Equal(1, await render1);
        Assert.Equal(4, await render4);
        Assert.Equal(new[] { 1, 4 }, executedIds);

        // Verify ClearPendingWork cancels queued uploads and active render token cleanly.
        using var activeEntered = new ManualResetEventSlim(false);
        using var activeCanceled = new ManualResetEventSlim(false);
        var activeRender = worker.ScheduleRender((_, token) =>
        {
            activeEntered.Set();
            while (!token.IsCancellationRequested)
            {
                Thread.Sleep(5);
            }
            activeCanceled.Set();
            token.ThrowIfCancellationRequested();
            return 99;
        });
        Assert.True(activeEntered.Wait(TimeSpan.FromSeconds(5)));

        var queuedUpload = worker.EnqueueUploadAsync(_ => 42);
        Assert.Equal(1, worker.PendingUploadCount);

        worker.ClearPendingWork();
        Assert.True(queuedUpload.IsCanceled);
        Assert.True(activeCanceled.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await activeRender);
    }

    [Fact]
    public void PrepareForScene3D_MatchesSrpPipelineParityAndCachesReadersAcrossMaterials()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture"));
        var materials = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material && (h.Name == "fixture_mat" || h.Name == "fixture_standard"))
            .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.Equal(2, materials.Length);

        var cache = new ShaderPreviewSceneCache();
        foreach (var material in materials)
        {
            Assert.True(material.m_Shader.TryGet(out var shader));
            var scene = ShaderPreviewService.PrepareForScene3D(
                shader,
                material,
                static (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle,
                CancellationToken.None,
                pipelineRegistry: RenderPipelineRegistry.Default,
                cache: cache);

            Assert.NotNull(scene.PipelineProvider);
            Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out var reason), $"{material.m_Name}: {reason}");
        }

        int cachedReadersAfterFirstPass = cache.ReaderCount;
        Assert.True(cachedReadersAfterFirstPass > 0);

        // Second pass over the same materials reuses cached readers without growing ReaderCount.
        foreach (var material in materials)
        {
            Assert.True(material.m_Shader.TryGet(out var shader));
            var scene = ShaderPreviewService.PrepareForScene3D(
                shader,
                material,
                static (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle,
                CancellationToken.None,
                pipelineRegistry: RenderPipelineRegistry.Default,
                cache: cache);
            Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out var reason), $"{material.m_Name}: {reason}");
        }

        Assert.Equal(cachedReadersAfterFirstPass, cache.ReaderCount);
    }

    [Fact]
    public void Scene3DShaderAssetSession_LoadsMaterialsEphemerallyWithoutMutatingMainAssetsManager()
    {
        string fixturePath = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
        string materialFileName;
        long materialPathId;
        string materialName;
        using (var probe = new AssetsManager { LazyLoading = true })
        {
            probe.LoadFiles(fixturePath);
            var handle = probe.ProjectIndex.GetHandles()
                .First(static h => h.Type == ClassIDType.Material && h.Name == "fixture_mat");
            materialFileName = handle.SerializedFileName;
            materialPathId = handle.PathID;
            materialName = handle.Name;
        }

        using var mainManager = new AssetsManager { LazyLoading = true };
        Assert.Empty(mainManager.assetsFileList);

        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "EphemeralTest" };
        var item = new Scene3DRenderItem
        {
            Index = 0,
            Name = materialName,
            MaterialName = materialName,
            MaterialSourceFileName = materialFileName,
            MaterialPathId = materialPathId
        };

        var cache = new ShaderPreviewSceneCache();
        using (var session = new Scene3DShaderAssetSession(
            mainManager,
            fileName => string.Equals(fileName, materialFileName, StringComparison.OrdinalIgnoreCase) ? fixturePath : null))
        {
            var prepared = session.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(prepared);
                Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared!.Scene, out var reason), reason);
            }
        }

        // Main AssetsManager must remain completely untouched (zero retained bundles or files).
        Assert.Empty(mainManager.assetsFileList);
    }

    [Fact]
    public void SceneRenderer_DestroysGpuResourcesOnResizeMeshReplaceRemoveAndDispose()
    {
        var device = new RecordingScenePreviewDevice(ShaderPreviewBackendKind.Vulkan, "Mock Vulkan");
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        var pass = CreateTexturedDxbcPass("_MainTex");
        var texture = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255], 1, 0, 1, 0f)
        {
            AssetCacheKey = "destroy-test:1:0:0"
        };
        var scene = CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, new Dictionary<string, ShaderPreviewTexture> { ["_MainTex"] = texture });
        renderer.AddMaterial(1, scene);

        float[] interleaved =
        {
            0f, 0f, 0f,  0f, 0f, 1f,  0f, 0f,
            1f, 0f, 0f,  0f, 0f, 1f,  1f, 0f,
            0f, 1f, 0f,  0f, 0f, 1f,  0f, 1f
        };
        renderer.AddMesh(10, interleaved, new[] { 0, 1, 2 });
        Assert.Empty(device.DestroyedBuffers);

        // Replacing an existing mesh destroys its previous vertex & index buffers.
        renderer.AddMesh(10, interleaved, new[] { 0, 1, 2 });
        Assert.Equal(2, device.DestroyedBuffers.Count);

        var view = NMatrix.CreateLookAt(new NVector3(0, 0, 5), NVector3.Zero, NVector3.UnitY);
        var proj = NMatrix.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var draws = new[] { new Scene3DShaderDraw(ItemIndex: 1, MaterialKey: 1, MeshKey: 10, WorldUnity: NMatrix.Identity, ViewDepth: 5f) };

        renderer.Render(draws, view, proj, new NVector3(0, 0, 5), width: 32, height: 24, time: 0f, token: CancellationToken.None);
        Assert.Empty(device.DestroyedTextures);
        Assert.Empty(device.DestroyedSamplers);

        // Resizing destroys all 5 previous offscreen target textures and 2 target samplers across non-D3D11 devices too.
        renderer.Render(draws, view, proj, new NVector3(0, 0, 5), width: 64, height: 48, time: 0.1f, token: CancellationToken.None);
        Assert.Equal(5, device.DestroyedTextures.Count);
        Assert.Equal(2, device.DestroyedSamplers.Count);

        // Removing the mesh destroys its vertex & index buffers.
        renderer.RemoveMesh(10);
        Assert.Equal(4, device.DestroyedBuffers.Count);

        // Disposing releases the remaining 5 target textures + 1 shared material texture and 2 target samplers + 1 shared material sampler.
        renderer.Dispose();
        Assert.Equal(11, device.DestroyedTextures.Count);
        Assert.Equal(5, device.DestroyedSamplers.Count);
        Assert.Equal(0, device.ActiveScopeDepth);
        Assert.True(device.Disposed);
    }

    [Fact]
    public void ShaderPreviewSceneCache_DisambiguatesInMemorySerializedFilesAndClearsCleanly()
    {
        var sfA = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sfA.fileName = "sharedassets0.assets";
        sfA.originalPath = string.Empty;
        sfA.fullName = string.Empty;

        var sfB = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sfB.fileName = "sharedassets0.assets";
        sfB.originalPath = string.Empty;
        sfB.fullName = string.Empty;

        string keyA = ShaderPreviewSceneCache.BuildSerializedFileKey(sfA);
        string keyB = ShaderPreviewSceneCache.BuildSerializedFileKey(sfB);
        Assert.NotEqual(keyA, keyB);

        var shaderA = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shaderA.assetsFile = sfA;
        shaderA.m_PathID = 42;

        var shaderB = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shaderB.assetsFile = sfB;
        shaderB.m_PathID = 42;

        Assert.True(ShaderPreviewSceneCache.TryCreateReaderKey(shaderA, out var readerKeyA));
        Assert.True(ShaderPreviewSceneCache.TryCreateReaderKey(shaderB, out var readerKeyB));
        Assert.NotEqual(readerKeyA, readerKeyB);

        var cache = new ShaderPreviewSceneCache();
        var readerA = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        var readerB = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        Assert.Same(readerA, cache.GetOrAddReader(readerKeyA, () => readerA));
        Assert.Same(readerB, cache.GetOrAddReader(readerKeyB, () => readerB));
        Assert.Equal(2, cache.ReaderCount);

        cache.Clear();
        Assert.Equal(0, cache.ReaderCount);
        Assert.False(cache.TryGetReader(readerKeyA, out _));
        Assert.False(cache.TryGetReader(readerKeyB, out _));
    }

    [Fact]
    public async Task PPtr_ResetCache_IsSafeUnderConcurrentTryGetAssetsFile()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var material = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material && h.Name == "fixture_mat")
            .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
            .First();

        var shaderPtr = material.m_Shader;
        Assert.True(shaderPtr.TryGetAssetsFile(out _));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tasks = Enumerable.Range(0, 6).Select(workerId => Task.Run(() =>
        {
            for (int i = 0; i < 4000; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                if ((workerId & 1) == 0)
                {
                    shaderPtr.ResetCache();
                }
                else
                {
                    shaderPtr.TryGetAssetsFile(out _);
                }
            }
        }, cts.Token)).ToArray();

        await Task.WhenAll(tasks);
        Assert.True(shaderPtr.TryGetAssetsFile(out var resolvedFile));
        Assert.NotNull(resolvedFile);
    }

    [Fact]
    public void FallbackSceneTextureUpload_StoresGpuTexturesWithoutCpuRetentionWall()
    {
        var device = new RecordingScenePreviewDevice(ShaderPreviewBackendKind.Vulkan, "Mock Vulkan");
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        const int textureCount = 64;
        var pixelWeakRefs = new WeakReference[textureCount];

        void UploadBatch()
        {
            for (int i = 0; i < textureCount; i++)
            {
                var rgba = new byte[64 * 64 * 4];
                rgba[0] = (byte)(i & 0xFF);
                rgba[3] = 255;
                pixelWeakRefs[i] = new WeakReference(rgba);

                var tex = new ShaderPreviewTexture(
                    Width: 64,
                    Height: 64,
                    MipCount: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    BytesPerBlock: 4,
                    BlockCompressed: false,
                    Pixels: rgba,
                    Filter: 2,
                    Wrap: 0,
                    Anisotropy: 8,
                    MipBias: 0f,
                    Srgb: true)
                {
                    AssetCacheKey = $"scene-fb-test:{i}:srgb"
                };

                renderer.UploadFallbackSceneTexture(i, tex, srgb: true);
                renderer.SetFallbackMaterial(i + 1, new FallbackPbrMaterialData(
                    BaseColorLinear: NVector4.One,
                    EmissionColorLinear: NVector4.Zero,
                    UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                    BaseMapTextureIndex: i));
            }
        }

        UploadBatch();

        Assert.Equal(textureCount, renderer.FallbackSceneTextureCount);
        Assert.Equal(textureCount, renderer.FallbackMaterialCount);
        for (int i = 0; i < textureCount; i++)
        {
            Assert.True(renderer.HasFallbackSceneTexture(i, srgb: true));
            Assert.True(renderer.HasFallbackMaterial(i + 1));
        }

        // Verify all uploaded fallback textures requested GPU mipmaps and CPU RGBA byte arrays are not pinned.
        Assert.Equal(textureCount, device.CreatedTextures.Count(static t => t.Width == 64 && t.Height == 64 && t.GenerateMips));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int stillAlive = pixelWeakRefs.Count(static r => r.IsAlive);
        Assert.Equal(0, stillAlive);
    }

    [Fact]
    public void ConvertPayloadToVertices_PreservesCompactedUv1AndOptionalSourceMesh()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "LightmappedProp";
        mesh.m_VertexCount = 6;
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, true);
        mesh.m_Vertices =
        [
            // SubMesh 0 (3 vertices)
            0f, 0f, 0f,
            1f, 0f, 0f,
            0f, 1f, 0f,
            // SubMesh 1 (3 vertices)
            2f, 0f, 0f,
            3f, 0f, 0f,
            2f, 1f, 0f
        ];
        mesh.m_Normals =
        [
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 1f, 0f,
            0f, 1f, 0f,
            0f, 1f, 0f
        ];
        mesh.m_UV0 =
        [
            0f, 0f,  1f, 0f,  0f, 1f,
            0.1f, 0.2f,  0.3f, 0.4f,  0.5f, 0.6f
        ];
        mesh.m_UV1 =
        [
            0.01f, 0.02f,  0.03f, 0.04f,  0.05f, 0.06f,
            0.25f, 0.75f,  0.50f, 0.80f,  0.90f, 0.95f
        ];
        mesh.m_Indices = [0u, 1u, 2u, 3u, 4u, 5u];
        mesh.m_SubMeshes =
        [
            new SubMesh { firstByte = 0, indexCount = 3, topology = GfxPrimitiveType.Triangles },
            new SubMesh { firstByte = 3 * 4, indexCount = 3, topology = GfxPrimitiveType.Triangles }
        ];

        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, firstSubMesh: 1, subMeshCount: 1);
        Assert.NotNull(payload);
        Assert.True(payload!.IsValid);
        Assert.NotNull(payload.Uv1);
        Assert.Equal(6, payload.Uv1!.Length);
        Assert.Equal(1, payload.FirstSubMesh);
        Assert.Equal(1, payload.SubMeshCount);

        var (verts, indices) = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
        Assert.Equal(3, verts.Length);
        Assert.Equal(3, indices.Length);

        // Verify each compacted vertex preserves its exact (Position -> UV0, UV1) correspondence in Unity LH space.
        var v3 = Assert.Single(verts, static v => MathF.Abs(v.Position.X - 2f) < 1e-4f && MathF.Abs(v.Position.Y) < 1e-4f);
        var v4 = Assert.Single(verts, static v => MathF.Abs(v.Position.X - 3f) < 1e-4f && MathF.Abs(v.Position.Y) < 1e-4f);
        var v5 = Assert.Single(verts, static v => MathF.Abs(v.Position.X - 2f) < 1e-4f && MathF.Abs(v.Position.Y - 1f) < 1e-4f);
        Assert.Equal(0.25f, v3.Uv1.X, 4);
        Assert.Equal(0.75f, v3.Uv1.Y, 4);
        Assert.Equal(0.50f, v4.Uv1.X, 4);
        Assert.Equal(0.80f, v4.Uv1.Y, 4);
        Assert.Equal(0.90f, v5.Uv1.X, 4);
        Assert.Equal(0.95f, v5.Uv1.Y, 4);

        // When payload.SourceMesh is attached, ConvertPayloadToVertices builds full attributes directly from SourceMesh.
        mesh.m_Colors =
        [
            1f, 1f, 1f, 1f,  1f, 1f, 1f, 1f,  1f, 1f, 1f, 1f,
            0.2f, 0.4f, 0.6f, 0.8f,  0.2f, 0.4f, 0.6f, 0.8f,  0.2f, 0.4f, 0.6f, 0.8f
        ];
        payload.SourceMesh = mesh;
        var (fullVerts, _) = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
        Assert.Equal(0.2f, fullVerts[0].Color.X, 4);
        Assert.Equal(0.4f, fullVerts[0].Color.Y, 4);
        Assert.Equal(0.6f, fullVerts[0].Color.Z, 4);
        Assert.Equal(0.25f, fullVerts[0].Uv1.X, 4);
    }

    [Fact]
    public void SupportsScenePassVariant_And_SceneRequiresFullMeshAttributes_InspectVertexInputsAccurately()
    {
        LegacyShaderPreviewPass MakePass((string Semantic, uint Index, byte Mask)[] vsInputs, string? lightMode = "ForwardBase", bool validVs = true)
        {
            byte[] vs = validVs
                ? BuildMinimalDxbc(ShaderPreviewProgramKind.Vertex, vsInputs, [("SV_Position", 0, 15)])
                : Array.Empty<byte>();
            byte[] ps = BuildMinimalDxbc(ShaderPreviewProgramKind.Pixel, [("SV_Position", 0, 15)], [("SV_Target", 0, 15)]);
            return new LegacyShaderPreviewPass(
                "Test/Shader",
                "FORWARD",
                lightMode ?? string.Empty,
                Array.Empty<string>(),
                new ShaderPreviewState(),
                new ShaderPreviewStage(vs, Array.Empty<ShaderPreviewBuffer>(), Array.Empty<ShaderPreviewTextureBinding>()),
                new ShaderPreviewStage(ps, Array.Empty<ShaderPreviewBuffer>(), Array.Empty<ShaderPreviewTextureBinding>()));
        }

        // Fast-tier compatible pass (POSITION + NORMAL + TEXCOORD0 + TEXCOORD1).
        var fastPass = MakePass([("POSITION", 0, 15), ("NORMAL", 0, 7), ("TEXCOORD", 0, 3), ("TEXCOORD", 1, 3)]);
        Assert.True(D3D11ShaderPreviewRenderer.SupportsScenePassVariant(fastPass));
        var fastScene = CreateScene([Draw(fastPass)], new Dictionary<string, ShaderPreviewTexture>());
        Assert.False(D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(fastScene));

        // Vertex color, tangent, skinning, or TEXCOORD2 require full mesh upgrade.
        var colorPass = MakePass([("POSITION", 0, 15), ("COLOR", 0, 15)]);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(CreateScene([Draw(colorPass)], new Dictionary<string, ShaderPreviewTexture>())));

        var tangentPass = MakePass([("POSITION", 0, 15), ("NORMAL", 0, 7), ("TANGENT", 0, 15)]);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(CreateScene([Draw(tangentPass)], new Dictionary<string, ShaderPreviewTexture>())));

        var uv2Pass = MakePass([("POSITION", 0, 15), ("TEXCOORD", 2, 3)]);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(CreateScene([Draw(uv2Pass)], new Dictionary<string, ShaderPreviewTexture>())));

        var skinPass = MakePass([("POSITION", 0, 15), ("BLENDINDICES", 0, 15)]);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(CreateScene([Draw(skinPass)], new Dictionary<string, ShaderPreviewTexture>())));

        // Invalid/empty vertex stage or DOTS/stereo instancing keywords are rejected as scene pass variants.
        var emptyVsPass = MakePass([("POSITION", 0, 15)], validVs: false);
        Assert.False(D3D11ShaderPreviewRenderer.SupportsScenePassVariant(emptyVsPass));
        var dotsPass = fastPass with { Keywords = ["DOTS_INSTANCING_ON"] };
        Assert.False(D3D11ShaderPreviewRenderer.SupportsScenePassVariant(dotsPass));

        // _GBUFFER_NORMALS_OCT is disfavored in both URP keyword sets so non-octahedral GBuffer variants are preferred.
        Assert.Contains("_GBUFFER_NORMALS_OCT", ShaderPreviewService.UnsupportedUniversalKeywordSet);
        Assert.Contains("_GBUFFER_NORMALS_OCT", RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords);
    }

    [Fact]
    public void ProbeAtlasLayout_CapsDimensionsFor64LargeProbesWithinD3D11Limit()
    {
        var largeProbes = Enumerable.Repeat((FaceSize: 1024, MipCount: 7), 64).ToArray();
        var (width, height, effectiveMaxFaceSize, locations, tiles) =
            D3D11ShaderPreviewRenderer.SceneRenderer.ComputeProbeAtlasLayout(largeProbes);

        Assert.InRange(width, 2, D3D11ShaderPreviewRenderer.SceneRenderer.MaxProbeAtlasDimension);
        Assert.InRange(height, 2, D3D11ShaderPreviewRenderer.SceneRenderer.MaxProbeAtlasDimension);
        Assert.True(effectiveMaxFaceSize < 1024);
        Assert.Equal(64 * 7, tiles.Count);
        Assert.Equal(tiles.Count, locations.Length);
        for (int i = 0; i < tiles.Count; i++)
        {
            var (x, y) = locations[i];
            int side = tiles[i].Size;
            Assert.True(x >= 0 && x + side <= width, $"Tile {i} X range [{x}..{x + side}) exceeds width {width}.");
            Assert.True(y >= 0 && y + side <= height, $"Tile {i} Y range [{y}..{y + side}) exceeds height {height}.");
        }
    }

    [Fact]
    public void IsFrameDependentParameter_UnwrapsInstancedShAndGiParameters()
    {
        var pass = CreateTexturedDxbcPass("_MainTex");
        var draw = Draw(pass);
        var scene = CreateScene([draw], new Dictionary<string, ShaderPreviewTexture>());

        string[] instancedParams =
        [
            "unity_SHArArray",
            "unity_Builtins1Array[0].unity_SHArArray",
            "unity_Builtins1Array[0].unity_SHCArray",
            "unity_Builtins1Array[0].unity_SpecCube0_HDRArray"
        ];
        foreach (string paramName in instancedParams)
        {
            var p = new ShaderPreviewParameter(paramName, Offset: 0, Rows: 1, Columns: 4, ArraySize: 1, IsMatrix: false, Type: 3);
            Assert.True(
                D3D11ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(p, scene, draw),
                $"Expected instanced parameter '{paramName}' to classify as frame-dependent.");
        }
    }

    [Fact]
    public void UnifiedPresentFallback_ReadsBackPixelsWhenSharedPresentUnavailable_AndConvertInterleavedGuardsNonFiniteTangents()
    {
        // 1. When UseSharedPresent=true and RequireCpuReadback=false fall back to readback target (non-D3D11 or mutex timeout),
        //    SceneRenderer must still return valid RGBA pixels instead of an empty invalid frame.
        var device = new RecordingScenePreviewDevice(ShaderPreviewBackendKind.Vulkan, "Mock Vulkan");
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: NVector4.One,
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f)));
        float[] tri =
        [
            0f, 0f, 0f,  0f, 0f, 1f,  0f, 0f,
            1f, 0f, 0f,  0f, 0f, 1f,  1f, 0f,
            0f, 1f, 0f,  0f, 0f, 1f,  0f, 1f
        ];
        renderer.AddMesh(0, tri, [0, 1, 2]);
        var view = NMatrix.CreateLookAt(new NVector3(0f, 0f, 5f), NVector3.Zero, NVector3.UnitY);
        var proj = NMatrix.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var frame = renderer.Render(
            [new Scene3DShaderDraw(0, 1, 0, NMatrix.Identity, 5f, IsFallbackPbr: true)],
            view, proj, new NVector3(0f, 0f, 5f), 16, 16, 0f, CancellationToken.None,
            new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UseSharedPresent: true, RequireCpuReadback: false, UnifiedMode: true));

        Assert.Equal(0, frame.SharedPresentHandle);
        Assert.Equal(16 * 16 * 4, frame.RgbaPixels.Length);
        Assert.True(AssetStudio.Avalonia.MeshPreviewControl.IsValidSceneShaderFrame(frame));

        // 2. Huge coordinates + near-degenerate UVs must produce strictly finite normals & tangents (zero NaN/Inf).
        float[] extremeTri =
        [
            0f, 0f, 0f,       float.NaN, 0f, 0f,  0f, 0f,
            1e32f, 0f, 0f,    0f, 1e30f, 0f,      1e-3f, 0f,
            0f, 1e32f, 0f,    0f, 0f, 1f,         0f, 1e-4f
        ];
        var prepared = Scene3DShaderAssetSession.ConvertInterleavedToVertices(extremeTri, [0, 1, 2]);
        for (int i = 0; i < prepared.Vertices.Length; i++)
        {
            var v = prepared.Vertices[i];
            Assert.True(float.IsFinite(v.Normal.X) && float.IsFinite(v.Normal.Y) && float.IsFinite(v.Normal.Z));
            Assert.True(float.IsFinite(v.Tangent.X) && float.IsFinite(v.Tangent.Y) && float.IsFinite(v.Tangent.Z) && float.IsFinite(v.Tangent.W));
        }

        // 3. Non-divisible m_UV1 length is rejected safely by Scene3DMeshGeometryBuilder.
        var badUv1Mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        badUv1Mesh.m_Name = "MisalignedUv1";
        badUv1Mesh.m_VertexCount = 3;
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(badUv1Mesh, true);
        badUv1Mesh.m_Vertices = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
        badUv1Mesh.m_Indices = [0u, 1u, 2u];
        badUv1Mesh.m_UV1 = [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f]; // 7 floats for 3 vertices -> not divisible!
        var builtPayload = Scene3DMeshGeometryBuilder.BuildFromMesh(badUv1Mesh);
        Assert.Null(builtPayload.Uv1);
    }

    private static LegacyShaderPreviewPass CreateTexturedDxbcPass(string textureName)
    {
        byte[] vs = BuildMinimalDxbc(ShaderPreviewProgramKind.Vertex, [("POSITION", 0, 15)], [("SV_Position", 0, 15)]);
        byte[] ps = BuildMinimalDxbc(ShaderPreviewProgramKind.Pixel, [("SV_Position", 0, 15)], [("SV_Target", 0, 15)]);
        var vertexStage = new ShaderPreviewStage(vs, Array.Empty<ShaderPreviewBuffer>(), Array.Empty<ShaderPreviewTextureBinding>());
        var fragmentStage = new ShaderPreviewStage(ps, Array.Empty<ShaderPreviewBuffer>(),
            new[] { new ShaderPreviewTextureBinding(textureName, 0, 0, ShaderPreviewTextureDimension.Texture2D) });
        return new LegacyShaderPreviewPass("Test/Shader", "FORWARD", "ForwardBase", Array.Empty<string>(), new ShaderPreviewState(), vertexStage, fragmentStage);
    }

    private static byte[] BuildMinimalDxbc(
        ShaderPreviewProgramKind kind,
        (string Semantic, uint Index, byte Mask)[] inputs,
        (string Semantic, uint Index, byte Mask)[] outputs)
    {
        uint programType = kind == ShaderPreviewProgramKind.Vertex ? 1u : 0u;
        uint versionToken = (programType << 16) | 0x40u;
        uint[] words = [versionToken, 3u, 0x0100003eu]; // ret
        byte[] shdr = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(i * 4), words[i]);
        }

        (string FourCc, byte[] Data)[] chunks =
        [
            ("ISGN", BuildSignatureChunk(inputs)),
            ("OSGN", BuildSignatureChunk(outputs)),
            ("SHDR", shdr)
        ];

        int headerSize = 32 + chunks.Length * 4;
        int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
        var bytes = new byte[totalSize];
        Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
        int offset = headerSize;
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
            Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
            chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
            offset += 8 + chunks[i].Data.Length;
        }

        return bytes;
    }

    private static byte[] BuildSignatureChunk((string Semantic, uint Index, byte Mask)[] entries)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((uint)entries.Length);
        bw.Write(8u);
        int stringBase = 8 + entries.Length * 24;
        var strings = new List<byte>();
        var offsets = new uint[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            offsets[i] = (uint)(stringBase + strings.Count);
            strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
            strings.Add(0);
        }
        for (int i = 0; i < entries.Length; i++)
        {
            bw.Write(offsets[i]);
            bw.Write(entries[i].Index);
            bw.Write(0u);
            bw.Write(3u);
            bw.Write((uint)i);
            bw.Write(entries[i].Mask);
            bw.Write(entries[i].Mask);
            bw.Write((ushort)0);
        }
        bw.Write(strings.ToArray());
        while (ms.Length % 4 != 0) bw.Write((byte)0);
        return ms.ToArray();
    }

    private sealed class RecordingScenePreviewDevice(ShaderPreviewBackendKind kind, string name) : IShaderPreviewDevice
    {
        private int _nextId = 1;

        public string BackendName => name;
        public ShaderPreviewBackendKind BackendKind => kind;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);

        public bool Disposed { get; private set; }
        public int ActiveScopeDepth { get; private set; }
        public int ScopeEnterCount { get; private set; }
        public int DrawIndexedCount { get; private set; }
        public List<PreviewTextureDesc> CreatedTextures { get; } = [];
        public List<GpuBufferHandle> DestroyedBuffers { get; } = [];
        public List<GpuTextureHandle> DestroyedTextures { get; } = [];
        public List<GpuSamplerHandle> DestroyedSamplers { get; } = [];
        public List<(int Width, int Height, PreviewTextureFormat Format)> ReadPixelsCalls { get; } = [];

        public IDisposable EnterContextScope()
        {
            ScopeEnterCount++;
            ActiveScopeDepth++;
            return new Scope(this);
        }

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind bufferKind, bool mutable = false, int structureStride = 0) =>
            new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer) => DestroyedBuffers.Add(buffer);
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
            ReadOnlySpan<PreviewTextureSubresource> subresources = default)
        {
            CreatedTextures.Add(desc);
            return new(_nextId++);
        }
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) => DestroyedTextures.Add(texture);
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public void DestroySampler(GpuSamplerHandle sampler) => DestroyedSamplers.Add(sampler);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
            float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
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
        public void DrawIndexed(int indexCount, int startIndex = 0) => DrawIndexedCount++;
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
        {
            ReadPixelsCalls.Add((width, height, format));
            return new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
        }
        public void Dispose() => Disposed = true;

        private sealed class Scope(RecordingScenePreviewDevice owner) : IDisposable
        {
            private bool _exited;
            public void Dispose()
            {
                if (!_exited)
                {
                    _exited = true;
                    owner.ActiveScopeDepth--;
                }
            }
        }
    }

    private static LegacyShaderPreviewPass CreatePass(string textureName)
    {
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), Array.Empty<ShaderPreviewBuffer>(),
            new[] { new ShaderPreviewTextureBinding(textureName, 0, 0, ShaderPreviewTextureDimension.Texture2D) });
        return new LegacyShaderPreviewPass("Test/Shader", "FORWARD", "ForwardBase", Array.Empty<string>(), new ShaderPreviewState(), stage, stage);
    }

    private static ShaderPreviewDraw Draw(LegacyShaderPreviewPass pass) =>
        new(pass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One));

    private static ShaderPreviewScene CreateScene(
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyDictionary<string, ShaderPreviewTexture> textures,
        ShaderPreviewGeometry geometry = ShaderPreviewGeometry.Sphere,
        IReadOnlySet<string>? cameraTextures = null) => new(
            "Test/Shader",
            geometry,
            false,
            operations,
            NVector3.Zero,
            new[] { new ShaderPreviewLight(NVector3.UnitY, NVector3.One) },
            new Dictionary<string, NVector4>(),
            textures,
            Array.Empty<string>(),
            BuiltInLightingPass.None,
            null,
            cameraTextures ?? new HashSet<string>());
}
