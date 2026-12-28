#nullable enable
using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class VisualCaptureVolumeOverrideTests
{
    private static Scene3DColorVolume Profile(float weight = 1f) => new(weight, 0f, null, null, null, null, null);

    private static Scene3DCameraInfo Camera() => new(
        Scene3DAssetRef.Empty, "Inspection", Vec3.Zero, Vec3.UnitZ, Vec3.UnitY,
        0.1f, 100f, 60f, null, uint.MaxValue, true, true, false, null, null);

    [Fact]
    public void CameraVolume_MergesIndividualOverridesWithoutMutatingTheScene()
    {
        var original = Profile() with
        {
            Layer = 3,
            Bloom = new Scene3DUrpBloomOverride(Threshold: 2f, Intensity: 1f),
            Vignette = new Scene3DUrpVignetteOverride(Intensity: 0.4f),
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: 20f, Tint: 8f),
            ChromaticAberration = new Scene3DChromaticAberrationOverride(Intensity: 0.6f, MaxSamples: 14),
            Exposure = new Scene3DExposureOverride(IsAutoExposure: true, SpeedUp: 5f)
        };
        var environment = new Scene3DEnvironmentInfo
        {
            CameraVolumes = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(1u << 3, null), [original])
        };
        var request = new VisualCaptureRequest(ShaderPreviewBackendKind.Vulkan)
        {
            AdvancedPostFxOverride = Profile(0.5f) with
            {
                Layer = 3,
                Priority = 2f,
                Bloom = new Scene3DUrpBloomOverride(Intensity: 3f),
                WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Tint: 12f),
                ChromaticAberration = new Scene3DChromaticAberrationOverride(Intensity: 0.2f),
                Exposure = new Scene3DExposureOverride(SpeedUp: 9f),
                Tonemapping = Scene3DTonemapping.Neutral
            }
        };
        var result = Scene3DVisualCaptureService.ApplyCaptureVolume(environment, request)!;
        var camera = Scene3DVisualCaptureService.ApplyCaptureGrading(Camera(), result, request);
        var color = result.EvaluateCameraColor(Vec3.Zero, camera)!.Value;
        Assert.Equal(2f, color.Bloom.Intensity);
        Assert.Equal(2f, color.Bloom.Threshold);
        Assert.Equal(0.4f, color.Vignette.Intensity);
        Assert.Equal(20f, color.WhiteBalance.Temperature);
        Assert.Equal(10f, color.WhiteBalance.Tint);
        Assert.True(color.ExposureState!.Value.IsAutoExposure);
        Assert.Equal(7f, color.ExposureState!.Value.SpeedUp);
        Assert.Equal(Scene3DTonemapping.Neutral, color.Tonemapping);
        var advanced = AdvancedPostFxEvaluator.Evaluate(
            AdvancedPostFxEvaluator.BuildStackFromEnvironment(result), Vec3.Zero, camera.Grading!.Value.LayerMask);
        Assert.Equal(0.4f, advanced.ChromaticAberration.Intensity, 5);
        Assert.Equal(14, advanced.ChromaticAberration.MaxSamples);
        Assert.Same(original, Assert.Single(environment.CameraVolumes!.Volumes));
        Assert.Equal(1f, environment.EvaluateCameraColor(Vec3.Zero, camera)!.Value.Bloom.Intensity);
        var masked = camera with { Grading = new Scene3DCameraGrading(1u, null) };
        Assert.False(result.EvaluateCameraColor(Vec3.Zero, masked)!.Value.Bloom.Enabled);
    }

    [Fact]
    public void InspectionLayer_IsOnlyInferredForUnboundCamerasWithEnabledPostProcessing()
    {
        var request = new VisualCaptureRequest(ShaderPreviewBackendKind.Vulkan)
        {
            AdvancedPostFxOverride = Profile() with { Layer = 31, PostExposure = 1.5f }
        };
        var camera = Camera();
        var resolved = Scene3DVisualCaptureService.ApplyCaptureGrading(camera, null, request);
        Assert.Equal(1u << 31, resolved.Grading!.Value.LayerMask);
        var disabled = camera with { RenderPostProcessing = false };
        var serialized = camera with { Source = new Scene3DAssetRef("scene", 1) };
        Assert.Same(disabled, Scene3DVisualCaptureService.ApplyCaptureGrading(disabled, null, request));
        Assert.Same(serialized, Scene3DVisualCaptureService.ApplyCaptureGrading(serialized, null, request));
        Assert.Same(resolved, Scene3DVisualCaptureService.ApplyCaptureGrading(resolved, null, request));
    }

    [Fact]
    public void ReframingPhysicalCamera_ChangesProjectionWithoutChangingExposure()
    {
        var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Interior, 256, 144);
        var original = scene.EffectiveLighting.Camera!;
        var originalLens = Assert.IsType<Scene3DPhysicalLens>(original.Lens);
        var settings = scene.Camera with { FocalLength = 48f, LensShift = [0.1f, -0.05f] };
        var reframed = Scene3DVisualCaptureService.ResolveCaptureCamera(settings, 256, 144, [original]);
        var lens = Assert.IsType<Scene3DPhysicalLens>(reframed.Lens);
        Assert.Equal(48f, lens.FocalLength);
        Assert.Equal(0.1f, lens.Shift.X);
        Assert.Equal(-0.05f, lens.Shift.Y);
        Assert.True(lens.HasPhysicalExposure);
        Assert.Equal(originalLens.Iso, lens.Iso);
        Assert.Equal(originalLens.ShutterSpeed, lens.ShutterSpeed);
        Assert.Equal(originalLens.Aperture, lens.Aperture);
        var stack = scene.EffectiveLighting.Environment!.HdrpVolumes;
        var expected = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, original).Exposure;
        var actual = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, reframed).Exposure;
        Assert.Equal(expected.EffectiveEv100, actual.EffectiveEv100);
        Assert.Equal(expected.ExposureMultiplier, actual.ExposureMultiplier);
    }

    [Fact]
    public void HdrpVolume_UsesExistingExposureBloomAndSpatialStateForUnspecifiedParameters()
    {
        var original = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
            Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.AutomaticHistogram, LimitMin: -5f, LimitMax: 8f),
            Bloom: new Scene3DHdrpBloomOverride(Threshold: 2f, Intensity: 1f),
            Vignette: new Scene3DHdrpVignetteOverride(Intensity: 0.25f))
        {
            ChromaticAberration = new Scene3DChromaticAberrationOverride(Intensity: 0.4f, MaxSamples: 9)
        };
        var environment = new Scene3DEnvironmentInfo { HdrpVolumes = new Scene3DHdrpVolumeStack(null, [original]) };
        var request = new VisualCaptureRequest(ShaderPreviewBackendKind.Vulkan)
        {
            AdvancedPostFxOverride = Profile() with
            {
                Priority = 1f,
                Exposure = new Scene3DExposureOverride(MaxLuminance: 11f),
                Bloom = new Scene3DUrpBloomOverride(Intensity: 0.75f),
                Vignette = new Scene3DUrpVignetteOverride(Smoothness: 0.9f),
                ChromaticAberration = new Scene3DChromaticAberrationOverride(Intensity: 0.8f),
                Tonemapping = Scene3DTonemapping.Neutral,
                Dithering = true,
                ScreenSpaceReflection = new Scene3DScreenSpaceReflectionOverride(Enabled: true, ReflectSky: false, Intensity: 0.35f)
            }
        };
        var result = Scene3DVisualCaptureService.ApplyCaptureVolume(environment, request)!;
        var state = HdrpVolumeSettings.Evaluate(result.HdrpVolumes, Vec3.Zero);
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, state.TonemappingMode);
        Assert.Equal(Scene3DHdrpExposureMode.AutomaticHistogram, state.Exposure.Mode);
        Assert.Equal(-5f, state.Exposure.LimitMin);
        Assert.Equal(11f, state.Exposure.LimitMax);
        Assert.Equal(2f, state.Bloom.Threshold);
        Assert.Equal(0.75f, state.Bloom.Intensity);
        Assert.Equal(0.25f, state.Vignette.Intensity);
        Assert.Equal(0.9f, state.Vignette.Smoothness);
        var advanced = AdvancedPostFxEvaluator.Evaluate(AdvancedPostFxEvaluator.BuildStackFromEnvironment(result), Vec3.Zero);
        Assert.True(advanced.Dithering);
        Assert.False(advanced.ScreenSpaceReflection.ReflectSky);
        Assert.Equal(0.35f, advanced.ScreenSpaceReflection.Intensity);
        Assert.Equal(0.8f, advanced.ChromaticAberration.Intensity);
        Assert.Equal(9, advanced.ChromaticAberration.MaxSamples);
        Assert.Same(original, Assert.Single(environment.HdrpVolumes!.Volumes));
    }

    [Fact]
    public void Capture_ResolvesVignetteInIsolationAndComposesWithExposureOnGpu()
    {
        const int width = 160;
        const int height = 90;
        var scene = SyntheticVisualReferenceBuilder.BuildReferenceScene(width, height);
        var service = new Scene3DVisualCaptureService();
        ShaderPreviewBackendKind[] backends = OperatingSystem.IsWindows()
            ? [ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL]
            : [ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL];
        foreach (var backend in backends)
        {
            var request = new VisualCaptureRequest(backend, Width: width, Height: height)
            {
                AdvancedPostFxOverride = Profile() with
                {
                    Vignette = new Scene3DUrpVignetteOverride(true, Intensity: 0.65f, Smoothness: 0.6f),
                    PostExposure = -1.5f,
                    Tonemapping = Scene3DTonemapping.Neutral
                }
            };
            var baseline = service.CaptureSyntheticScene(scene, request with { PostFxIsolationMask = PostFxIsolationMask.None });
            var vignette = service.CaptureSyntheticScene(scene, request with
            {
                PostFxIsolationMask = PostFxIsolationMask.Solo(PostFxEffectFlags.Vignette)
            });
            var composed = service.CaptureSyntheticScene(scene, request);
            Assert.False(baseline.Image.Rgba8.AsSpan().SequenceEqual(vignette.Image.Rgba8), backend.ToString());
            Assert.False(vignette.Image.Rgba8.AsSpan().SequenceEqual(composed.Image.Rgba8), backend.ToString());
            Assert.Equal("Neutral", composed.Conditions.TonemappingMode);
        }
    }
}
