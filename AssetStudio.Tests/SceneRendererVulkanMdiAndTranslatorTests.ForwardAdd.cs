#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed partial class SceneRendererVulkanMdiAndTranslatorTests
{
    [Fact]
    public void VulkanForwardAdd_GroupsEligibleSharedMeshesPerPointLightAndMatchesInstancedDraws()
    {
        EnsureVulkanAvailable();
        const int meshes = 4;
        const int perMesh = 2;
        const int width = 192;
        const int height = 104;
        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(meshes, baseMeshKey: 500);
        var material = BuildInstancedForwardAddMaterial();
        var draws = new Scene3DShaderDraw[meshes * perMesh];
        for (int j = 0; j < draws.Length; j++)
        {
            var center = new NumericsVector3(2 * (j / perMesh) - 3, (j % perMesh == 0 ? -0.6f : 0.6f), 0);
            draws[j] = new Scene3DShaderDraw(j, 1, 500 + j / perMesh,
                NumericsMatrix4x4.CreateScale(0.45f) * NumericsMatrix4x4.CreateTranslation(center), 7,
                CastShadows: 0, ReceiveShadows: 0, WorldCenterUnity: center, WorldBoundsExtentUnity: new NumericsVector3(0.5f));
        }

        var (view, projection, eye) = CreateSceneCamera(new NumericsVector3(0, 0, 7), 0, MathF.PI, (float)width / height, 0.2f, 100f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = false,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = false
        };
        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" }
        };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.Zero, 1f, 0f, true,
            DirectionRH: new NumericsVector3(0, 0, -1), IsSun: true);
        var unlit = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, environment, eye);
        Scene3DEffectiveLighting WithLocalColor(NumericsVector3 color) => Scene3DSceneBuilder.ComputeEffectiveLighting([
            sun,
            new("Left", LightType.Point, new(-1, 0, 1), NumericsVector3.UnitX, 0.35f, 20f, true),
            new("Right", LightType.Point, new(1, 0, 1), NumericsVector3.UnitY, 0.35f, 20f, true),
            new("Local", LightType.Point, new(-3, 0, 0), color, 0.35f, 0.7f, true)
        ], true, environment, eye);

        var lit = WithLocalColor(NumericsVector3.UnitZ);
        var changed = WithLocalColor(NumericsVector3.UnitY);

        (byte[] Pixels, byte[] Changed, long Calls) Capture(bool disableMdi)
        {
            using var device = new VulkanPreviewDevice(new VulkanContextOptions(
                ForceSoftware: GraphicsTestProfile.Software, DisableMultiDrawIndirect: disableMdi, DisableDrawIndirectCount: disableMdi));
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            renderer.AddMaterial(1, material);
            var basePixels = renderer.Render(draws, view, projection, eye, width, height, 0f, CancellationToken.None, options, unlit, 0.2f, 100f).RgbaPixels.ToArray();
            renderer.Render(draws, view, projection, eye, width, height, 0f, CancellationToken.None, options, lit, 0.2f, 100f);
            device.ResetStats();
            var pixels = renderer.Render(draws, view, projection, eye, width, height, 0f, CancellationToken.None, options, lit, 0.2f, 100f).RgbaPixels.ToArray();
            Assert.False(basePixels.AsSpan().SequenceEqual(pixels));
            Assert.Equal(3 * draws.Length + perMesh, renderer.LastFrameInstancedInstanceCount);
            var stats = device.Stats;
            if (!disableMdi && device.Capabilities.SupportsMultiDrawIndirect && device.Capabilities.SupportsDrawIndirectFirstInstance
                && device.Capabilities.MaxMultiDrawIndirectCount >= meshes)
            {
                Assert.Equal(2, renderer.LastFrameMdiCallCount);
                Assert.Equal(2 * meshes, renderer.LastFrameMdiCommandCount);
                Assert.Equal(2 * draws.Length, renderer.LastFrameMdiDrawCount);
                Assert.Equal(2L, stats.MultiDrawIndirectCalls);
            }
            else if (disableMdi || !renderer.UsesMultiDrawIndirect || device.Capabilities.MaxMultiDrawIndirectCount < 2)
            {
                Assert.Equal(0, renderer.LastFrameMdiCallCount);
                Assert.Equal(0L, stats.MultiDrawIndirectCalls);
            }
            var changedPixels = renderer.Render(draws, view, projection, eye, width, height, 0f, CancellationToken.None, options, changed, 0.2f, 100f).RgbaPixels.ToArray();
            Assert.False(pixels.AsSpan().SequenceEqual(changedPixels));
            return (pixels, changedPixels, stats.DrawCalls);
        }

        var serial = Capture(disableMdi: true);
        var grouped = Capture(disableMdi: false);
        Assert.Equal(serial.Pixels, grouped.Pixels);
        Assert.Equal(serial.Changed, grouped.Changed);
        Assert.True(grouped.Calls <= serial.Calls);
    }

    private static ShaderPreviewScene BuildInstancedForwardAddMaterial()
    {
        var source = BuildPrecompiledInstancedMaterial();
        var draw = Assert.Single(source.Operations.OfType<ShaderPreviewDraw>());
        var instanced = Assert.IsType<LegacyShaderPreviewPass>(draw.InstancedPass);
        var add = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = false,
            Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One
        };
        static ShaderPreviewStage WithLightBuffer(ShaderPreviewStage stage) => stage with
        {
            Buffers = [stage.Buffers[0], stage.Buffers[1], new ShaderPreviewBuffer("UnityLighting", 2, 16,
                [new ShaderPreviewParameter("_LightColor0", 0, 1, 4, false, 1, 0)])]
        };
        ShaderPreviewDraw CreateDraw(string name, string mode, string keyword, ShaderPreviewState state) =>
            new(new LegacyShaderPreviewPass(source.ShaderName, name, mode, [keyword], state, mode == "ForwardAdd" ? WithLightBuffer(draw.Pass.Vertex) : draw.Pass.Vertex, draw.Pass.Fragment), draw.Light)
            {
                InstancedPass = new LegacyShaderPreviewPass(source.ShaderName, name, mode, [keyword, "INSTANCING_ON"], state, mode == "ForwardAdd" ? WithLightBuffer(instanced.Vertex) : instanced.Vertex, instanced.Fragment)
            };

        return source with
        {
            Operations = [CreateDraw("FORWARD", "ForwardBase", "DIRECTIONAL", draw.Pass.State)],
            ForwardAddDraw = CreateDraw("FORWARD_DELTA", "ForwardAdd", "POINT", add),
            Values = new Dictionary<string, NumericsVector4> { ["_BaseColor"] = new(0.1f, 0.15f, 0.2f, 1f) },
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            UniversalPipeline = false,
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }
}
