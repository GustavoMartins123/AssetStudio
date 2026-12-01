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

public sealed class UniversalShaderPreviewTests
{
    [Fact]
    public void UnitySixThreeFixtureShaders_ReadPlayerProgramsAndRunInTheSceneShaderView()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture"));
        var materials = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material && (h.Name == "fixture_mat" || h.Name == "fixture_standard"))
            .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.Equal(2, materials.Length);
        foreach (var material in materials)
        {
            Assert.True(material.m_Shader.TryGet(out var shader));
            Assert.True(ShaderPreviewService.UsesShaderPreview(shader.version) || !OperatingSystem.IsWindows());
            Assert.True(ShaderPreviewReader.SupportsVersion(shader.version));
            var scene = ShaderPreviewService.Prepare(shader, material, (_, _) => throw new InvalidDataException(), manager.ResolveHandle, default);
            var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
            Assert.NotEmpty(draws);
            foreach (var draw in draws)
            {
                Assert.True(draw.Pass.Vertex.Bytecode.AsSpan().StartsWith("DXBC"u8));
                Assert.True(draw.Pass.Fragment.Bytecode.AsSpan().StartsWith("DXBC"u8));
                Assert.NotEmpty(draw.Pass.Vertex.Buffers);
            }

            Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out var reason), $"{material.m_Name}: {reason}");
        }
    }

    [Fact]
    public void UniversalConstants_FillPipelineGlobalsAndTolerateUnknownNames()
    {
        var parameters = new[]
        {
            Vector("_MainLightPosition", 0),
            Vector("_MainLightColor", 16),
            Vector("unity_LightData", 32),
            Vector("_TimeParameters", 48),
            Vector("_SomeGameGlobal", 64),
            new ShaderPreviewParameter("_AdditionalLightsPosition", 0, 1, 4, false, 8, 80),
            new ShaderPreviewParameter("unity_MatrixV", 0, 4, 4, true, 1, 208),
            new ShaderPreviewParameter("_CustomMatrix", 0, 4, 4, true, 1, 272)
        };
        var buffer = new ShaderPreviewBuffer("UnityPerFrame", 0, 336, parameters);
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), new[] { buffer }, Array.Empty<ShaderPreviewTextureBinding>());
        var pass = new LegacyShaderPreviewPass("Universal/Test", "Forward", "UniversalForward", Array.Empty<string>(), new ShaderPreviewState(), stage, stage);
        var light = new ShaderPreviewLight(NVector3.Normalize(new NVector3(0.2f, 0.9f, 0.1f)), new NVector3(0.8f, 0.7f, 0.6f));
        var scene = new ShaderPreviewScene("Universal/Test", ShaderPreviewGeometry.Sphere, false, new ShaderPreviewOperation[] { new ShaderPreviewDraw(pass, light) },
            new NVector3(0.1f), new[] { light }, new Dictionary<string, NVector4>(), new Dictionary<string, ShaderPreviewTexture>(),
            Array.Empty<string>(), BuiltInLightingPass.None, null, new HashSet<string>())
        {
            SerializedShader = true,
            UniversalPipeline = true
        };
        var view = NMatrix.CreateLookAt(new NVector3(0, 1, 5), NVector3.Zero, NVector3.UnitY);

        var bytes = ShaderPreviewService.BindConstants(scene, new ShaderPreviewDraw(pass, light), buffer, view, NMatrix.Identity,
            new NVector3(0, 1, 5), 256, new HashSet<string>(), 2f, 0f, null, null, null, null, null);
        var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes).ToArray();

        Assert.Equal(light.Direction.Y, floats[1], 4);
        Assert.Equal(0.8f, floats[4], 4);
        Assert.Equal(1f, floats[10]);
        Assert.Equal(2f, floats[12]);
        Assert.Equal(MathF.Sin(2f), floats[13], 4);
        Assert.All(floats[16..20], value => Assert.Equal(0f, value));
        Assert.All(floats[20..52], value => Assert.Equal(0f, value));
        Assert.Equal(1f, floats[68]);
        Assert.Equal(1f, floats[73]);
    }

    [Theory]
    [InlineData("Transparent", 3000)]
    [InlineData("Transparent+5", 3005)]
    [InlineData("AlphaTest", 2450)]
    [InlineData("Geometry-1", 1999)]
    [InlineData("", 2000)]
    public void RenderQueue_ReadsShaderLabQueueTags(string tag, int expected)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Queue"] = tag };
        Assert.Equal(expected, ShaderPreviewService.ResolveRenderQueue(null, new ShaderPreviewSubShader(tags, "", Array.Empty<ShaderPreviewPassDefinition>())));
    }

    [Fact]
    public void DepthParameters_ConvertDepthBufferValuesToEyeDepth()
    {
        const float near = 0.3f, far = 500f;
        var zBuffer = ShaderPreviewService.DepthParameters(near, far);
        var projection = NMatrix.CreatePerspectiveFieldOfView(1f, 1.5f, near, far);
        foreach (float eyeDepth in new[] { 0.5f, 3f, 42f, 400f })
        {
            var clip = NVector4.Transform(new NVector4(0, 0, -eyeDepth, 1), projection);
            float depth = clip.Z / clip.W;
            Assert.Equal(eyeDepth, 1f / (zBuffer.Z * depth + zBuffer.W), eyeDepth * 1e-3f);
        }
    }

    private static ShaderPreviewParameter Vector(string name, int offset) => new(name, 0, 1, 4, false, 1, offset);
}
