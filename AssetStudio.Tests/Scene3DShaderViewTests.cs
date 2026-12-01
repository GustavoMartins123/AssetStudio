#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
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

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { new ShaderPreviewGrab("_GrabTexture", false), Draw(pass) }, textures), out reason));
        Assert.Contains("grab", reason, StringComparison.Ordinal);

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, new Dictionary<string, ShaderPreviewTexture>()), out reason));
        Assert.Contains("_MainTex", reason, StringComparison.Ordinal);

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, textures, cameraTextures: new HashSet<string> { "_CameraDepthTexture" }), out _));

        Assert.False(D3D11ShaderPreviewRenderer.SupportsSceneRendering(
            CreateScene(new ShaderPreviewOperation[] { Draw(pass) }, textures, ShaderPreviewGeometry.Particles), out _));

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
