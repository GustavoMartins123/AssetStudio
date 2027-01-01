#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class HdrpReferenceScenesTests(ITestOutputHelper output)
{
    private const int CaptureWidth = 320;
    private const int CaptureHeight = 180;
    private readonly ITestOutputHelper _output = output;

    private static ShaderPreviewBackendKind[] GetAvailableBackends(bool includeOpenGl = true)
    {
        bool software = GraphicsTestProfile.Software;
        var backends = new List<ShaderPreviewBackendKind>();
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11, software),
                $"Direct3D11 backend (software={software}) must be available on Windows.");
            backends.Add(ShaderPreviewBackendKind.Direct3D11);

            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D12, software),
                $"Direct3D12 backend (software={software}) must be available on Windows.");
            backends.Add(ShaderPreviewBackendKind.Direct3D12);
        }
        Assert.True(
            Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, software),
            $"Vulkan backend (software={software}) must be available.");
        backends.Add(ShaderPreviewBackendKind.Vulkan);
        if (includeOpenGl)
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, software),
                $"OpenGL backend (software={software}) must be available.");
            backends.Add(ShaderPreviewBackendKind.OpenGL);
        }
        Assert.NotEmpty(backends);
        return backends.ToArray();
    }

    private long ProbeBackendIdentity(ShaderPreviewBackendKind backend)
    {
        using var device = GraphicsTestProfile.CreateDevice(backend);
        long luid = GraphicsTestProfile.VerifyDeviceIdentity(device, backend);
        _output.WriteLine($"[{backend}] device='{device.BackendName}', software={device.Capabilities.IsSoftwareRenderer}, adapterLuid={luid}");
        return luid;
    }

    private static void AssertActiveHdrpPipelineStages(
        SyntheticVisualReferenceScene scene,
        ShaderPreviewBackendKind backend,
        VisualCaptureResult result)
    {
        Assert.Equal(backend, result.Conditions.BackendKind);
        Assert.Equal(GraphicsTestProfile.Software, result.Conditions.IsSoftwareBackend);
        var trace = result.PipelineTrace;
        Assert.Contains(backend.ToString(), trace.BackendName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, trace.RenderPipeline);
        Assert.Equal(scene.Draws.Count, trace.FallbackPbrDrawCount);

        var lighting = trace.Stages.Single(static s => s.Stage == RendererPipelineStageKind.Lighting);
        var shadows = trace.Stages.Single(static s => s.Stage == RendererPipelineStageKind.Shadows);
        var reflections = trace.Stages.Single(static s => s.Stage == RendererPipelineStageKind.Reflections);
        var postFx = trace.Stages.Single(static s => s.Stage == RendererPipelineStageKind.PostProcessing);

        Assert.Contains("Hdrp", lighting.PrimaryComponents, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HDRP", shadows.ActiveMode, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HDRP", reflections.ActiveMode, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HDRP", postFx.ActiveMode, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ACES", postFx.ActiveMode, StringComparison.OrdinalIgnoreCase);
    }

    private static VisualCaptureResult Capture(
        SyntheticVisualReferenceScene scene,
        ShaderPreviewBackendKind backend,
        bool captureHdr = true)
    {
        var service = new Scene3DVisualCaptureService();
        var request = new VisualCaptureRequest(
            Backend: backend,
            ForceSoftware: GraphicsTestProfile.Software,
            Width: CaptureWidth,
            Height: CaptureHeight,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: true,
            CaptureHdrPixels: captureHdr,
            CapturePrePostProcessingHdr: captureHdr);
        return service.CaptureSyntheticScene(scene, request, CancellationToken.None);
    }

    [Fact]
    public void AllFourHdrpReferenceScenes_DefineValidMetadataRoisAndPhotometricContracts()
    {
        Assert.Equal(4, HdrpVisualReferenceBuilder.AllKinds.Count);
        var scenes = HdrpVisualReferenceBuilder.BuildAllReferenceScenes(CaptureWidth, CaptureHeight);
        Assert.Equal(4, scenes.Count);

        var expectedRois = new Dictionary<HdrpReferenceSceneKind, string[]>
        {
            [HdrpReferenceSceneKind.Interior] = ["RoomWallMatte", "MetallicProbe", "CoatAndSubsurface", "EmissiveFixture", "GlassDivider"],
            [HdrpReferenceSceneKind.Exterior] = ["DaylightSky", "SunlitGround", "MetallicDaylight", "ShadowedPillar", "DaylightEmissive"],
            [HdrpReferenceSceneKind.NightLighting] = ["NightSky", "StreetlampPool", "NightMetallic", "NeonEmissive", "ShadowCorner"],
            [HdrpReferenceSceneKind.IntenseHdrLighting] = ["IntenseHdrEmitter", "MidGrayCard", "ChromeSpecular", "ShadedAlcove", "HighExposureSky"]
        };

        for (int i = 0; i < HdrpVisualReferenceBuilder.AllKinds.Count; i++)
        {
            var kind = HdrpVisualReferenceBuilder.AllKinds[i];
            var scene = scenes[i];
            var env = scene.EffectiveLighting.Environment;
            Assert.NotNull(env);
            Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, env!.ActiveRenderPipeline);
            Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, scene.Metadata.RenderPipeline);
            Assert.True(env.HdrpSettings.HasValue);
            Assert.NotNull(env.HdrpVolumes);
            Assert.NotNull(env.HdrpVolumes!.DefaultProfile);
            Assert.True(scene.EnvironmentCubemapIsHdr);
            Assert.Equal(TextureFormat.RGBAHalf, scene.EnvironmentCubemapFormat);
            Assert.NotNull(scene.EnvironmentCubemap);
            Assert.NotEmpty(scene.ReflectionProbes);

            var cam = scene.EffectiveLighting.Camera;
            Assert.NotNull(cam);
            Assert.NotNull(cam!.Lens);
            Assert.True(cam.Lens!.HasPhysicalExposure);
            Assert.True(cam.Hdrp.HasValue);
            Assert.True(scene.Camera.IsPhysicalCamera);

            var roiNames = scene.RegionsOfInterest.Select(static r => r.Name).ToArray();
            Assert.Equal(expectedRois[kind], roiNames);
            foreach (var roi in scene.RegionsOfInterest)
            {
                Assert.InRange(roi.X, 0, CaptureWidth - 1);
                Assert.InRange(roi.Y, 0, CaptureHeight - 1);
                Assert.True(roi.Width > 0 && roi.X + roi.Width <= CaptureWidth,
                    $"ROI '{roi.Name}' in {kind} exceeds frame width: x={roi.X}, w={roi.Width}, frameW={CaptureWidth}.");
                Assert.True(roi.Height > 0 && roi.Y + roi.Height <= CaptureHeight,
                    $"ROI '{roi.Name}' in {kind} exceeds frame height: y={roi.Y}, h={roi.Height}, frameH={CaptureHeight}.");
            }

            if (scene.EffectiveLighting.MainLightInfo is { } mainLight)
            {
                Assert.True(mainLight.UseColorTemperature);
                Assert.True(mainLight.LightUnit >= 0);
            }
            foreach (var light in scene.EffectiveLighting.AdditionalLights)
            {
                Assert.True(light.UseColorTemperature);
                Assert.True(light.LightUnit >= 0);
                Assert.NotNull(light.Hdrp);
            }
        }

        var interior = scenes[0];
        Assert.Equal(Scene3DHdrpSkyType.None, interior.EffectiveLighting.Environment!.HdrpVolumes!.DefaultProfile!.VisualEnvironment!.SkyType);
        Assert.NotEmpty(interior.EffectiveLighting.Environment.HdrpVolumes.DiffusionProfiles!);
        Assert.True(interior.EffectiveLighting.Environment.HdrpSettings!.Value.SubsurfaceSampleBudget > 0);
        Assert.Contains(interior.Materials, static m => m.Data.HdrpLit is { CoatMask: > 0.5f });
        Assert.Contains(interior.Materials, static m => m.Data.HdrpLit is { Feature: HdrpLitFeature.Subsurface, DiffusionProfileHash: > 0 });
        Assert.Contains(interior.Materials, static m => MathF.Abs(m.Data.EmissiveExposureWeight - 0.25f) < 1e-4f);

        var exterior = scenes[1];
        var extVol = exterior.EffectiveLighting.Environment!.HdrpVolumes!.DefaultProfile!;
        Assert.Equal(Scene3DHdrpSkyType.PhysicallyBased, extVol.VisualEnvironment!.SkyType);
        Assert.Equal(Scene3DHdrpSkyIntensityMode.Lux, extVol.PhysicallyBasedSky!.Sky.IntensityMode);
        Assert.Equal(20000f, extVol.PhysicallyBasedSky.Sky.DesiredLuxValue!.Value, precision: 3);
        Assert.Equal(100000f, exterior.EffectiveLighting.MainLightInfo!.Intensity, precision: 1);
        Assert.Equal(5800f, exterior.EffectiveLighting.MainLightInfo.ColorTemperature, precision: 1);
        Assert.True(extVol.Fog!.Enabled);
        Assert.Contains(exterior.Materials, static m => m.Data.IsUnlit && m.Data.EmissiveExposureWeight == 0f);

        var night = scenes[2];
        var nightVol = night.EffectiveLighting.Environment!.HdrpVolumes!.DefaultProfile!;
        Assert.Equal(Scene3DHdrpSkyType.Gradient, nightVol.VisualEnvironment!.SkyType);
        Assert.Equal(0.5f, night.EffectiveLighting.MainLightInfo!.Intensity, precision: 3);
        Assert.Equal(9000f, night.EffectiveLighting.MainLightInfo.ColorTemperature, precision: 1);
        Assert.True(nightVol.Bloom!.Intensity > 0.2f);
        Assert.True(nightVol.Fog!.Enabled);
        Assert.Contains(night.EffectiveLighting.AdditionalLights, static l => l.Kind == LightType.Spot && MathF.Abs(l.Intensity - 800f) < 1e-2f);

        var intense = scenes[3];
        var intenseVol = intense.EffectiveLighting.Environment!.HdrpVolumes!.DefaultProfile!;
        Assert.Equal(Scene3DHdrpSkyType.PhysicallyBased, intenseVol.VisualEnvironment!.SkyType);
        Assert.Equal(Scene3DHdrpExposureMode.CurveMapping, intenseVol.Exposure!.Mode);
        Assert.NotEmpty(intenseVol.Exposure.CurveMap!);
        Assert.NotEmpty(intenseVol.Exposure.LimitMinCurveMap!);
        Assert.NotEmpty(intenseVol.Exposure.LimitMaxCurveMap!);
        Assert.Equal(130000f, intense.EffectiveLighting.MainLightInfo!.Intensity, precision: 1);
        Assert.Contains(intense.Materials, static m => m.Data.EmissiveExposureWeight == 0f && m.Data.EmissionColorLinear.X >= 10f);
        Assert.Contains(intense.Materials, static m => m.Data.EmissiveExposureWeight == 1f && m.Data.EmissionColorLinear.X >= 5000f);
    }

    [Fact]
    public void LiveGpu_AllFourHdrpReferenceScenes_RenderCleanlyAcrossAvailableBackends()
    {
        var backends = GetAvailableBackends(includeOpenGl: true);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(ShaderPreviewBackendKind.Direct3D12, backends);
        }
        var metallicRoiNames = new Dictionary<HdrpReferenceSceneKind, string>
        {
            [HdrpReferenceSceneKind.Interior] = "MetallicProbe",
            [HdrpReferenceSceneKind.Exterior] = "MetallicDaylight",
            [HdrpReferenceSceneKind.NightLighting] = "NightMetallic",
            [HdrpReferenceSceneKind.IntenseHdrLighting] = "ChromeSpecular"
        };

        foreach (var backend in backends)
        {
            _ = ProbeBackendIdentity(backend);
            var captures = new Dictionary<HdrpReferenceSceneKind, VisualCaptureResult>();

            foreach (var kind in HdrpVisualReferenceBuilder.AllKinds)
            {
                var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(kind, CaptureWidth, CaptureHeight);
                var result = Capture(scene, backend, captureHdr: true);
                captures[kind] = result;

                Assert.Equal(backend, result.Conditions.BackendKind);
                Assert.Equal(GraphicsTestProfile.Software, result.Conditions.IsSoftwareBackend);
                Assert.Equal(scene.Draws.Count, result.RenderedDrawCount);
                Assert.NotEmpty(result.Image.Rgba8);
                Assert.NotNull(result.PreTonemapHdr);
                Assert.Equal(VisualHdrExposureState.PreExposed, result.PreTonemapHdr!.ExposureState);
                AssertActiveHdrpPipelineStages(scene, backend, result);

                var hdrStats = ComputeHdrStats(result.PreTonemapHdr);
                Assert.Equal(0, hdrStats.NonFiniteCount);

                var ldrStats = ComputeLdrStats(result.Image);
                var metalRoi = scene.RegionsOfInterest.Single(r => r.Name == metallicRoiNames[kind]);
                var metalStats = ComputeLdrRoiStats(result.Image, metalRoi);
                var evalExp = HdrpVolumeSettings.Evaluate(scene.EffectiveLighting.Environment!.HdrpVolumes!, System.Numerics.Vector3.Zero, scene.EffectiveLighting.Camera).Exposure;
                _output.WriteLine(
                    $"[{backend}/{kind}] ev={evalExp.EffectiveEv100:F2} expMul={evalExp.ExposureMultiplier:E3} meanLdr={ldrStats.MeanLuma:F1}, white={ldrStats.WhiteRatio:P1}, hdrMax={hdrStats.MaxLuma:F2}, metalMean={metalStats.MeanLuma:F1}, metalMax={metalStats.MaxLuma:F1}");

                Assert.True(ldrStats.MeanLuma > 3.0,
                    $"[{backend}/{kind}] Rendered frame must not be black; meanLuma={ldrStats.MeanLuma:F2}.");
                Assert.True(ldrStats.WhiteRatio < 0.75,
                    $"[{backend}/{kind}] Rendered frame must not whiteout after ACES; whiteRatio={ldrStats.WhiteRatio:P1}.");

                Assert.True(metalStats.MaxLuma > 25.0 && metalStats.MeanLuma > 8.0,
                    $"[{backend}/{kind}] Metallic ROI '{metalRoi.Name}' must show active reflection/lighting response; mean={metalStats.MeanLuma:F2}, max={metalStats.MaxLuma:F2}.");
            }

            // Scene-specific lighting signatures.
            var interiorScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Interior, CaptureWidth, CaptureHeight);
            var interiorCapture = captures[HdrpReferenceSceneKind.Interior];
            var interiorWall = ComputeLdrRoiStats(interiorCapture.Image, interiorScene.RegionsOfInterest.Single(static r => r.Name == "RoomWallMatte"));
            var interiorFixture = ComputeLdrRoiStats(interiorCapture.Image, interiorScene.RegionsOfInterest.Single(static r => r.Name == "EmissiveFixture"));
            Assert.True(interiorWall.MeanR >= interiorWall.MeanB,
                $"[{backend}/Interior] Warm tungsten wall lighting should bias R >= B; R={interiorWall.MeanR:F1}, B={interiorWall.MeanB:F1}.");
            Assert.True(interiorFixture.MaxLuma > interiorWall.MeanLuma + 25.0,
                $"[{backend}/Interior] Emissive fixture must stand out above plaster wall; fixtureMax={interiorFixture.MaxLuma:F1}, wallMean={interiorWall.MeanLuma:F1}.");

            var exteriorScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, CaptureWidth, CaptureHeight);
            var exteriorCapture = captures[HdrpReferenceSceneKind.Exterior];
            var extSky = ComputeLdrRoiStats(exteriorCapture.Image, exteriorScene.RegionsOfInterest.Single(static r => r.Name == "DaylightSky"));
            var extGround = ComputeLdrRoiStats(exteriorCapture.Image, exteriorScene.RegionsOfInterest.Single(static r => r.Name == "SunlitGround"));
            var extSign = ComputeLdrRoiStats(exteriorCapture.Image, exteriorScene.RegionsOfInterest.Single(static r => r.Name == "DaylightEmissive"));
            Assert.True(extSky.MeanLuma > 25.0 && extSky.MeanB > extSky.MeanR * 0.9,
                $"[{backend}/Exterior] Daylight physically-based sky must be visible and blue-leaning; R={extSky.MeanR:F1}, G={extSky.MeanG:F1}, B={extSky.MeanB:F1}.");
            Assert.True(extGround.MeanLuma > 25.0,
                $"[{backend}/Exterior] Sunlit ground must be well exposed under Sunny-16; groundMean={extGround.MeanLuma:F1}.");
            Assert.True(extSign.MaxLuma > 100.0,
                $"[{backend}/Exterior] Daylight emissive signage (_EmissiveExposureWeight=0) must remain clearly legible; signMax={extSign.MaxLuma:F1}.");

            var nightScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.NightLighting, CaptureWidth, CaptureHeight);
            var nightCapture = captures[HdrpReferenceSceneKind.NightLighting];
            var nightSky = ComputeLdrRoiStats(nightCapture.Image, nightScene.RegionsOfInterest.Single(static r => r.Name == "NightSky"));
            var nightPool = ComputeLdrRoiStats(nightCapture.Image, nightScene.RegionsOfInterest.Single(static r => r.Name == "StreetlampPool"));
            var nightCorner = ComputeLdrRoiStats(nightCapture.Image, nightScene.RegionsOfInterest.Single(static r => r.Name == "ShadowCorner"));
            var nightNeon = ComputeLdrRoiStats(nightCapture.Image, nightScene.RegionsOfInterest.Single(static r => r.Name == "NeonEmissive"));
            var extFull = ComputeLdrStats(exteriorCapture.Image);
            var nightFull = ComputeLdrStats(nightCapture.Image);
            Assert.True(nightFull.MeanLuma < extFull.MeanLuma,
                $"[{backend}/NightLighting] Global mean luminance ({nightFull.MeanLuma:F1}) must be lower than Exterior ({extFull.MeanLuma:F1}).");
            Assert.True(nightSky.MeanLuma < extSky.MeanLuma,
                $"[{backend}/NightLighting] Night sky ({nightSky.MeanLuma:F1}) must be darker than daylight sky ({extSky.MeanLuma:F1}).");
            Assert.True(nightPool.MeanLuma > nightCorner.MeanLuma + 5.0 || nightPool.MaxLuma > nightCorner.MaxLuma + 20.0,
                $"[{backend}/NightLighting] Warm streetlamp pool must brighten asphalt over shadow corner; pool=({nightPool.MeanLuma:F1}/{nightPool.MaxLuma:F1}), corner=({nightCorner.MeanLuma:F1}/{nightCorner.MaxLuma:F1}).");
            Assert.True(nightNeon.MaxLuma > 100.0 && nightNeon.MeanB >= nightNeon.MeanR,
                $"[{backend}/NightLighting] Cyan neon emissive must glow vividly under night exposure; R={nightNeon.MeanR:F1}, B={nightNeon.MeanB:F1}, max={nightNeon.MaxLuma:F1}.");

            var intenseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.IntenseHdrLighting, CaptureWidth, CaptureHeight);
            var intenseCapture = captures[HdrpReferenceSceneKind.IntenseHdrLighting];
            var intenseHdrStats = ComputeHdrStats(intenseCapture.PreTonemapHdr!);
            var intenseMidGray = ComputeLdrRoiStats(intenseCapture.Image, intenseScene.RegionsOfInterest.Single(static r => r.Name == "MidGrayCard"));
            var intenseAlcove = ComputeLdrRoiStats(intenseCapture.Image, intenseScene.RegionsOfInterest.Single(static r => r.Name == "ShadedAlcove"));
            Assert.True(intenseHdrStats.MaxLuma > 5.0f,
                $"[{backend}/IntenseHdrLighting] Pre-tonemap HDR buffer must carry genuine high dynamic range (>5.0); maxLuma={intenseHdrStats.MaxLuma:F2}.");
            Assert.True(intenseMidGray.MeanLuma > 25.0 && intenseMidGray.MeanLuma < 235.0,
                $"[{backend}/IntenseHdrLighting] Mid-gray 18% card must stay legible after ACES tonemapping; mean={intenseMidGray.MeanLuma:F1}.");
            Assert.True(intenseAlcove.MaxLuma < 250.0,
                $"[{backend}/IntenseHdrLighting] Shaded alcove must not be blown out by bloom; mean={intenseAlcove.MeanLuma:F1}, max={intenseAlcove.MaxLuma:F1}.");
        }
    }

    [Fact]
    public void LiveGpu_VulkanParity_MatchesAcrossAllFourHdrpReferenceScenes()
    {
        bool software = GraphicsTestProfile.Software;
        var referenceBackend = OperatingSystem.IsWindows() ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.OpenGL;
        Assert.True(Scene3DVisualCaptureService.IsBackendAvailable(referenceBackend, software),
            $"{referenceBackend} backend (software={software}) must be available.");
        Assert.True(Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, software),
            $"Vulkan backend (software={software}) must be available.");

        foreach (var kind in HdrpVisualReferenceBuilder.AllKinds)
        {
            var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(kind, CaptureWidth, CaptureHeight);
            var reference = Capture(scene, referenceBackend, captureHdr: true);
            var vk = Capture(scene, ShaderPreviewBackendKind.Vulkan, captureHdr: true);
            Assert.Equal(referenceBackend, reference.Conditions.BackendKind);
            Assert.Equal(ShaderPreviewBackendKind.Vulkan, vk.Conditions.BackendKind);

            var (metrics, regionResults, _, _) = VisualImageMetrics.Compare(reference.Image, vk.Image, scene.RegionsOfInterest);
            _output.WriteLine(
                $"[{kind}] {referenceBackend} vs Vulkan: SSIM={metrics.Ssim:F4}, MAE={metrics.MaeRgb:F2}, RMSE={metrics.RmseRgb:F2}, DeltaE={metrics.MeanDeltaE76:F2}");

            Assert.True(metrics.Ssim >= 0.90,
                $"[{kind}] {referenceBackend} vs Vulkan SSIM must remain high. Got {metrics.Ssim:F4} (MAE={metrics.MaeRgb:F2}).");
            Assert.True(metrics.MaeRgb <= 12.0,
                $"[{kind}] {referenceBackend} vs Vulkan MAE must stay tightly bounded. Got {metrics.MaeRgb:F2} (SSIM={metrics.Ssim:F4}).");
            Assert.Equal(scene.RegionsOfInterest.Count, regionResults.Count);
        }
    }

    [Fact]
    public void LiveGpu_Direct3D12Parity_MatchesDirect3D11AcrossAllFourHdrpReferenceScenes()
    {
        bool software = GraphicsTestProfile.Software;
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D12, software));
            return;
        }

        Assert.True(Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11, software),
            $"Direct3D11 backend (software={software}) must be available on Windows.");
        Assert.True(Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D12, software),
            $"Direct3D12 backend (software={software}) must be available on Windows.");

        long d3d11Luid = ProbeBackendIdentity(ShaderPreviewBackendKind.Direct3D11);
        long d3d12Luid = ProbeBackendIdentity(ShaderPreviewBackendKind.Direct3D12);
        Assert.NotEqual(0L, d3d11Luid);
        Assert.NotEqual(0L, d3d12Luid);

        foreach (var kind in HdrpVisualReferenceBuilder.AllKinds)
        {
            var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(kind, CaptureWidth, CaptureHeight);
            var d3d11 = Capture(scene, ShaderPreviewBackendKind.Direct3D11, captureHdr: true);
            var d3d12 = Capture(scene, ShaderPreviewBackendKind.Direct3D12, captureHdr: true);

            Assert.Equal(ShaderPreviewBackendKind.Direct3D11, d3d11.Conditions.BackendKind);
            Assert.Equal(ShaderPreviewBackendKind.Direct3D12, d3d12.Conditions.BackendKind);
            Assert.Equal(scene.Draws.Count, d3d12.RenderedDrawCount);
            Assert.NotEmpty(d3d12.Image.Rgba8);
            Assert.NotNull(d3d12.PreTonemapHdr);
            Assert.Equal(0, ComputeHdrStats(d3d12.PreTonemapHdr!).NonFiniteCount);
            AssertActiveHdrpPipelineStages(scene, ShaderPreviewBackendKind.Direct3D12, d3d12);

            var (metrics, regionResults, _, _) = VisualImageMetrics.Compare(d3d11.Image, d3d12.Image, scene.RegionsOfInterest);
            _output.WriteLine(
                $"[{kind}] Direct3D11 (LUID={d3d11Luid}) vs Direct3D12 (LUID={d3d12Luid}): SSIM={metrics.Ssim:F4}, MAE={metrics.MaeRgb:F2}, RMSE={metrics.RmseRgb:F2}, DeltaE={metrics.MeanDeltaE76:F2}");

            Assert.True(metrics.Ssim >= 0.90,
                $"[{kind}] Direct3D11 vs Direct3D12 SSIM must remain high. Got {metrics.Ssim:F4} (MAE={metrics.MaeRgb:F2}).");
            Assert.True(metrics.MaeRgb <= 12.0,
                $"[{kind}] Direct3D11 vs Direct3D12 MAE must stay tightly bounded. Got {metrics.MaeRgb:F2} (SSIM={metrics.Ssim:F4}).");
            Assert.Equal(scene.RegionsOfInterest.Count, regionResults.Count);
        }
    }

    [Fact]
    public void PipelineTracer_ConfirmsActiveHdrpStagesAcrossAllFourReferenceScenes()
    {
        var backends = GetAvailableBackends(includeOpenGl: false);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(ShaderPreviewBackendKind.Direct3D12, backends);
        }

        foreach (var backend in backends)
        {
            _ = ProbeBackendIdentity(backend);
            foreach (var kind in HdrpVisualReferenceBuilder.AllKinds)
            {
                var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(kind, CaptureWidth, CaptureHeight);
                var result = Capture(scene, backend, captureHdr: true);
                AssertActiveHdrpPipelineStages(scene, backend, result);
            }
        }
    }

    private readonly record struct LdrStats(double MeanR, double MeanG, double MeanB, double MeanLuma, double MaxLuma, double WhiteRatio);
    private readonly record struct HdrStats(int NonFiniteCount, float MaxLuma);

    private static LdrStats ComputeLdrStats(VisualImageBuffer image) =>
        ComputeLdrRectStats(image, 0, 0, image.Width, image.Height);

    private static LdrStats ComputeLdrRoiStats(VisualImageBuffer image, VisualRegionOfInterest roi) =>
        ComputeLdrRectStats(image, roi.X, roi.Y, roi.Width, roi.Height);

    private static LdrStats ComputeLdrRectStats(VisualImageBuffer image, int x0, int y0, int w, int h)
    {
        var px = image.Rgba8;
        int stride = image.Width;
        double sumR = 0.0, sumG = 0.0, sumB = 0.0, sumL = 0.0, maxL = 0.0;
        int whiteCount = 0;
        int count = 0;

        for (int y = y0; y < y0 + h; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x0 + w; x++)
            {
                int i = (row + x) * 4;
                byte r = px[i];
                byte g = px[i + 1];
                byte b = px[i + 2];
                double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                sumR += r;
                sumG += g;
                sumB += b;
                sumL += l;
                if (l > maxL) maxL = l;
                if (r >= 250 && g >= 250 && b >= 250) whiteCount++;
                count++;
            }
        }

        Assert.True(count > 0);
        return new LdrStats(sumR / count, sumG / count, sumB / count, sumL / count, maxL, (double)whiteCount / count);
    }

    private static HdrStats ComputeHdrStats(VisualHdrBuffer buffer)
    {
        int nonFinite = 0;
        float maxLuma = 0f;
        int totalPixels = buffer.Width * buffer.Height;

        if (buffer.Rgba32 is { } f32)
        {
            for (int p = 0; p < totalPixels; p++)
            {
                int i = p * 4;
                float r = f32[i], g = f32[i + 1], b = f32[i + 2];
                if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                {
                    nonFinite++;
                    continue;
                }
                float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                if (l > maxLuma) maxLuma = l;
            }
        }
        else if (buffer.Rgba16 is { } f16)
        {
            for (int p = 0; p < totalPixels; p++)
            {
                int i = p * 4;
                float r = (float)f16[i], g = (float)f16[i + 1], b = (float)f16[i + 2];
                if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                {
                    nonFinite++;
                    continue;
                }
                float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                if (l > maxLuma) maxLuma = l;
            }
        }

        return new HdrStats(nonFinite, maxLuma);
    }
}
