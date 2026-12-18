using System;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;
using Mat4 = System.Numerics.Matrix4x4;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using ScenePreview = AssetStudio.Avalonia.Services.D3D11ShaderPreviewRenderer;

namespace AssetStudio.Tests;

public sealed class HdrpLitScreenEffectsTests
{
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(16, 8, 2)]
    [InlineData(640, 360, 7)]
    [InlineData(720, 1280, 8)]
    public void BloomPyramidFollowsTargetResolution(int width, int height, int expected)
    {
        Assert.Equal(expected, ScenePreview.SceneRenderer.ComputeHdrpBloomMipCount(width, height));
    }

    [Fact]
    public void ForwardLit_ScreenEffectsAffectGeometryAndResetBetweenFrames()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
            return;

        using var renderer = new ScenePreview.SceneRenderer(new D3D11PreviewDevice());
        var (positions, uvs, triangles) = MaterialPreviewGeometry.CreateSphere(24, 32);
        var vertices = new ShaderPreviewRenderer.Vertex[positions.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            float phi = uvs[i].X * MathF.Tau;
            vertices[i] = new(new Vec4(positions[i], 1), new Vec4(positions[i], 0),
                new Vec4(-MathF.Sin(phi), 0, MathF.Cos(phi), 1), Vec4.One,
                new Vec4(uvs[i], 0, 0), BlendWeights: Vec4.UnitX);
        }
        renderer.AddMesh(1, vertices, Array.ConvertAll(triangles, static i => (uint)i));
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            new Vec4(.16f, .42f, .78f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0),
            Metallic: .2f, Smoothness: .72f));

        static Scene3DShaderDraw Sphere(int index, Vec3 center, float radius) =>
            new(index, 1, 1, Mat4.CreateScale(radius) * Mat4.CreateTranslation(center),
                3.5f - center.Z, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1,
                ReflectionProbeIndex: -1, WorldCenterUnity: center, WorldBoundsExtentUnity: new Vec3(radius));
        var draws = new[]
        {
            Sphere(0, Vec3.Zero, .85f),
            Sphere(1, new Vec3(-.64f, -.23f, .83f), .39f),
            Sphere(2, new Vec3(.61f, .26f, .86f), .39f)
        };
        Vec3 eye = new(0, 0, 3.5f);
        var (view, projection, cameraEye) = ScenePreview.ConvertSceneCamera(
            Mat4.CreateLookAt(eye, Vec3.Zero, Vec3.UnitY),
            Mat4.CreatePerspectiveFieldOfView(MathF.PI / 4f, 16f / 9f, .1f, 100f), eye);
        Vec3 direction = Vec3.Normalize(new Vec3(.45f, .78f, .42f));
        var main = new Scene3DLightInfo("Key", LightType.Directional, -direction, Vec3.One,
            MathF.PI, 10f, true, DirectionRH: -direction);
        var volume = new Scene3DHdrpVolume(true, 0, 1, 0, 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
            Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Fixed, 0, 0));

        byte[] Render(Scene3DHdrpVolume settings, Scene3DCameraInfo? camera = null, float time = 0f, float lightScale = 1f)
        {
            var lighting = new Scene3DEffectiveLighting(direction, Vec3.One, Vec3.Zero,
                Vec3.Zero, new Vec3(.34f, .38f, .44f), true, "Test")
            {
                UseSceneLights = true,
                Camera = camera,
                MainLightInfo = main with { Intensity = main.Intensity * lightScale },
                Environment = new Scene3DEnvironmentInfo
                {
                    ActiveRenderPipeline = "HDRP", HasRenderSettings = true, AmbientMode = 4,
                    AmbientProbeSh = new float[27], ReflectionIntensity = 0,
                    HdrpVolumes = new Scene3DHdrpVolumeStack(settings, Array.Empty<Scene3DHdrpVolume>())
                }
            };
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = true, EnableFog = true, EnableSkybox = false,
                UseSharedPresent = false, RequireCpuReadback = true, ReuseReadbackBuffer = false
            };
            var result = renderer.Render(draws, view, projection, cameraEye, 320, 180, time,
                CancellationToken.None, options, lighting);
            Assert.True(result.IsUnifiedSceneFrame);
            Assert.Equal(320 * 180 * 4, result.RgbaPixels.Length);
            return result.RgbaPixels;
        }

        var baseline = Render(volume);
        var ao = Render(volume with
        {
            AmbientOcclusion = new Scene3DHdrpAoOverride(2f, .7f, .55f, StepCount: 6, MaximumRadiusInPixels: 40)
        });
        var contact = Render(volume with
        {
            ContactShadows = new Scene3DHdrpContactShadowsOverride(true, .35f, 1, .5f, 50, 0, 5, 0, .2f, .15f, 10)
        });
        var fog = new Scene3DHdrpFogOverride(true, 0, new Vec3(.28f, .42f, .65f), Vec3.One,
            64, BaseHeight: 0, MaximumHeight: 50, MeanFreePath: 8, EnableVolumetricFog: false);
        var heightFog = Render(volume with { Fog = fog });
        var volumetric = Render(volume with { Fog = fog with { EnableVolumetricFog = true } });
        AssertSmoothContact(baseline, ao);
        Assert.False(baseline.AsSpan().SequenceEqual(contact));
        Assert.False(baseline.AsSpan().SequenceEqual(heightFog));
        Assert.False(heightFog.AsSpan().SequenceEqual(volumetric));
        Assert.True(baseline.AsSpan().SequenceEqual(Render(volume)));

        var automatic = volume with
        {
            Exposure = new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Automatic,
                LimitMin: -8, LimitMax: 8, MeteringMode: 1, AdaptationMode: 1)
        };
        var cameraA = new Scene3DCameraInfo(new Scene3DAssetRef("scene", 1), "Camera", eye, -Vec3.UnitZ,
            Vec3.UnitY, .1f, 100, 45, null, uint.MaxValue, true, true, false, null, null);
        var cameraB = cameraA with { Source = new Scene3DAssetRef("scene", 2) };
        var initial = Render(automatic, cameraA, 1f);
        var brighter = Render(automatic, cameraA with { PositionRH = eye + Vec3.UnitX * .01f }, 1f + 1f / 60f, 16f);
        var other = Render(automatic, cameraB, 1f + 2f / 60f, 16f);
        var resumed = Render(automatic, cameraA, 1f + 3f / 60f, 16f);
        int center = (90 * 320 + 160) * 4;
        Assert.True(brighter[center] > initial[center] + 20);
        Assert.True(brighter[center] > other[center] + 20);
        Assert.True(resumed[center] > other[center] + 20);
        Assert.True(resumed[center] <= brighter[center]);
    }

    private static void AssertSmoothContact(byte[] baseline, byte[] ao)
    {
        const int width = 320;
        int Darkening(int pixel)
        {
            int i = pixel * 4;
            return baseline[i] + baseline[i + 1] + baseline[i + 2] - ao[i] - ao[i + 1] - ao[i + 2];
        }

        // Measure the shadow on the large sphere just inside the left contact, away from its silhouette.
        int shadow = 0;
        int variation = 0;
        for (int y = 65; y < 105; y++)
        for (int x = 145; x < 151; x++)
        {
            int pixel = y * width + x;
            int center = Darkening(pixel);
            shadow += center;
            variation += Math.Abs(4 * center - Darkening(pixel - 1) - Darkening(pixel + 1)
                - Darkening(pixel - width) - Darkening(pixel + width));
        }
        Assert.True(shadow > 0, "Expected ambient occlusion at the sphere contact.");
        Assert.True(variation < shadow * 0.16, $"Contact shadow variation was {variation / (double)shadow:P1}.");
    }
}
