using System;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;
using ScenePreview = AssetStudio.Avalonia.Services.ShaderPreviewRenderer;

namespace AssetStudio.Tests;

public sealed class HdrpLitReflectionTests
{
    [Fact]
    public void LitReflectionsUseTheReceiverMaterialOnTheFirstFrameAndAfterResize()
    {
        if (!OperatingSystem.IsWindows())
            return;

        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new ScenePreview.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        static ShaderPreviewRenderer.Vertex Vertex(Vec3 position, Vec3 normal) =>
            new(new Vec4(position, 1), new Vec4(normal, 0), new Vec4(1, 0, 0, 1), Vec4.One, Vec4.Zero, BlendWeights: Vec4.UnitX);
        renderer.AddMesh(1, [
            Vertex(new(-5, 0, -5), Vec3.UnitY), Vertex(new(5, 0, -5), Vec3.UnitY),
            Vertex(new(5, 0, 5), Vec3.UnitY), Vertex(new(-5, 0, 5), Vec3.UnitY)
        ], [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMesh(2, [
            Vertex(new(-1, .25f, -1.5f), Vec3.UnitZ), Vertex(new(-1, 1.75f, -1.5f), Vec3.UnitZ),
            Vertex(new(1, 1.75f, -1.5f), Vec3.UnitZ), Vertex(new(1, .25f, -1.5f), Vec3.UnitZ)
        ], [0u, 1u, 2u, 0u, 2u, 3u]);
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, Mat4.Identity, 5.75f, IsFallbackPbr: true, WorldBoundsExtentUnity: new(5, .01f, 5)),
            new(1, 2, 2, Mat4.Identity, 7.25f, IsFallbackPbr: true,
                WorldCenterUnity: new(0, 1, -1.5f), WorldBoundsExtentUnity: new(1, .75f, .01f))
        ];
        var floor = new FallbackPbrMaterialData(Vec4.One, Vec4.Zero, new(1, 1, 0, 0), Metallic: 1, Smoothness: 1, IsDoubleSided: true);
        renderer.SetFallbackMaterial(1, floor);
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new(0, 0, 0, 1), new(.5f, .5f, .5f, 1),
            new(1, 1, 0, 0), Smoothness: 0, IsDoubleSided: true));

        var volume = new Scene3DHdrpVolume(true, 0, 1, 0, 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
            Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Fixed, 0));
        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP", HasRenderSettings = true, AmbientMode = 4, AmbientProbeSh = new float[27],
            HdrpVolumes = new Scene3DHdrpVolumeStack(volume, [])
        };
        Vec3 eye = new(0, 2.25f, 5.75f);
        var (view, projection, cameraEye) = ScenePreview.ConvertSceneCamera(
            Mat4.CreateLookAt(eye, new(0, .5f, -.6f), Vec3.UnitY),
            Mat4.CreatePerspectiveFieldOfView(MathF.PI / 4, 16f / 9f, .1f, 100f), eye);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, environment, eye);
        var ssr = new AdvancedPostFxVolumeStack(new AdvancedVolumeOverride(true, 0, 1, 0, 0,
            ScreenSpaceReflection: new(Enabled: true, MaxRaySteps: 64, MinSmoothness: .6f,
                SmoothnessFadeStart: .7f, ObjectThickness: .05f, MaxRayDistance: 30, Intensity: 1)), []);
        var probe = Scene3DPlanarReflectionProbe.CreateHorizontal("Floor", Vec3.Zero, new Vec2(5, 5),
            resolution: 128, planeThickness: .1f, blendDistance: .05f);

        Vec3 Sample(bool useSsr, bool planar, int w = 320, int h = 180)
        {
            renderer.SetAdvancedPostFxStack(useSsr ? ssr : null);
            renderer.SetPlanarReflectionProbes(planar ? [probe] : null);
            var frame = renderer.Render(draws, view, projection, cameraEye, w, h, 0, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false }, lighting);
            Assert.Equal(2, frame.RenderedItemIndices.Count);
            Assert.Equal(useSsr, renderer.LastFrameSsrActive);
            Assert.Equal(planar, renderer.LastFramePlanarReflectionActive);
            Assert.Equal(useSsr, renderer.LastSsrSceneInputs.HasSceneNormalRoughness);
            int i = (h * 3 / 4 * w + w / 2) * 4;
            return new(frame.RgbaPixels[i], frame.RgbaPixels[i + 1], frame.RgbaPixels[i + 2]);
        }

        Vec3 reflection = Sample(true, false);
        Assert.True(reflection.X > 100);
        Assert.Equal(reflection, Sample(true, false, 481, 271));
        long withSsr = renderer.CaptureMemoryMetrics().TextureBytes;
        Assert.Equal(Vec3.Zero, Sample(false, false, 481, 271));
        Assert.True(renderer.CaptureMemoryMetrics().TextureBytes < withSsr);
        Vec3 mirror = Sample(false, true);
        Assert.True(Vec3.Distance(mirror, reflection) < 4);
        Assert.Equal(1, renderer.LastFrameAdvancedPostFxPassCount);
        Assert.True(Vec3.Distance(mirror, Sample(true, true)) < 4);

        renderer.SetFallbackMaterial(1, floor with { BaseColorLinear = new(1, .25f, .05f, 1), Smoothness = .88f });
        Vec3 metal = Sample(false, true);
        Assert.True(metal.X > metal.Y && metal.Y > metal.Z);
        Assert.Equal(2, renderer.LastFrameAdvancedPostFxPassCount);
        renderer.SetFallbackMaterial(1, floor with { Metallic = 0, Smoothness = .2f });
        Assert.Equal(Vec3.Zero, Sample(true, false));
        Assert.True(Sample(false, true).X < mirror.X / 2);
        renderer.SetFallbackMaterial(1, floor);
        Assert.Equal(mirror, Sample(false, true));
        Assert.Equal(1, renderer.LastFrameAdvancedPostFxPassCount);
    }
}
