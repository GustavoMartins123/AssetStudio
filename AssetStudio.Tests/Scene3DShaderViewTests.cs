#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        var texture = new ShaderPreviewTexture(1, 1, 1, D3D11PreviewDevice.Rgba8, 4, false, new byte[4], 1, 0, 1, 0f);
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
