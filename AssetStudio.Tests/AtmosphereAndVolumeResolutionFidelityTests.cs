#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class AtmosphereAndVolumeResolutionFidelityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const int VolumetricGridW = 16;
    private const int VolumetricGridH = 12;
    private const int VolumetricGridD = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumetricFogPassCb
    {
        public Mat4 InvViewProj;
        public Mat4 ShadowMatrix;
        public Mat4 PrevViewProj;
        public Vec4 CameraPosAndNear;
        public Vec4 Params0;
        public Vec4 Params1;
        public Vec4 AlbedoAndMaxDist;
        public Vec4 MainLightDirAndShadow;
        public Vec4 MainLightColorAndExposure;
        public Vec4 AmbientColor;
        public Vec4 GridDims;
        public Vec4 ScreenAndOrtho;
        public Vec4 CountsAndFlags;
        public Vec4 PrevCameraPosAndFar;
        public Vec4 PrevMediumAndDistrib;
        public Vec4 ScreenExtra;
        public Vec4 PrevCamForward;
        public Vec4 AnalyticFogColorAndMode;
        public Vec4 AnalyticFogMipAndMaxMip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumetricLightGpu
    {
        public Vec4 PositionAndRange;
        public Vec4 ColorAndShadow;
        public Vec4 SpotDirAndType;
        public Vec4 SpotParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumetricVolumeGpu
    {
        public Vec4 Row0;
        public Vec4 Row1;
        public Vec4 Row2;
        public Vec4 HalfExtentsAndExtinction;
        public Vec4 AlbedoAndAnisotropy;
        public Vec4 PositiveFadeAndInvert;
        public Vec4 NegativeFadeAndBlend;
        public Vec4 DistanceFadeAndFlags;
    }

    private readonly record struct BackendChoice(ShaderPreviewBackendKind Kind, bool ForceSoftware);

    private static BackendChoice[] GetRequiredBackends()
    {
        var choices = new List<BackendChoice>(3);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            choices.Add(new(ShaderPreviewBackendKind.Direct3D11, false));
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, true));
        }
        else
        {
            Assert.Fail("Vulkan backend must be available (hardware or software).");
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, true));
        }
        else
        {
            Assert.Fail("OpenGL backend must be available (hardware or software).");
        }

        return choices.ToArray();
    }

    private static IShaderPreviewDevice CreateDevice(BackendChoice backend) =>
        Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);

    private static byte[] ReadEmbeddedDxbc(string resourceName)
    {
        using var stream = typeof(SceneRendererBuiltinShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"Missing embedded DXBC resource '{resourceName}'.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static GpuGraphicsPipelineHandle CreateFullscreenPipeline(
        IShaderPreviewDevice device,
        byte[] psDxbc,
        PreviewTextureFormat colorFormat = PreviewTextureFormat.Rgba16Float)
    {
        return device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
            Fragment: SceneRendererBuiltinShaders.CreateStage(psDxbc),
            State: new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0,
            ColorTargetFormats: [colorFormat]));
    }

    private static GpuTextureHandle CreateSolidCube(IShaderPreviewDevice device, int size, Vec4 color)
    {
        byte[] faceBytes = PackRgba16Float(size, size, (_, _) => color);
        int rowPitch = size * 8;
        int slicePitch = rowPitch * size;
        byte[] all = new byte[slicePitch * 6];
        var subs = new PreviewTextureSubresource[6];
        for (int f = 0; f < 6; f++)
        {
            Buffer.BlockCopy(faceBytes, 0, all, f * slicePitch, slicePitch);
            subs[f] = new PreviewTextureSubresource(f * slicePitch, slicePitch, rowPitch, slicePitch);
        }
        return device.CreateTexture(
            new PreviewTextureDesc(
                Width: size,
                Height: size,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6),
            all,
            subs);
    }

    private static byte[] PackRgba16Float(int w, int h, Func<int, int, Vec4> gen)
    {
        var halfs = new Half[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Vec4 c = gen(x, y);
                int idx = (y * w + x) * 4;
                halfs[idx + 0] = (Half)c.X;
                halfs[idx + 1] = (Half)c.Y;
                halfs[idx + 2] = (Half)c.Z;
                halfs[idx + 3] = (Half)c.W;
            }
        }
        return MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
    }

    private static byte[] PackR32Float(int w, int h, Func<int, int, float> gen)
    {
        var floats = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                floats[y * w + x] = gen(x, y);
            }
        }
        return MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
    }

    private static GpuTextureHandle CreateImmutable2DHalf(IShaderPreviewDevice device, int w, int h, Func<int, int, Vec4> gen)
    {
        byte[] data = PackRgba16Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 8, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource),
            data, [sub]);
    }

    private static GpuTextureHandle CreateImmutable2DR32(IShaderPreviewDevice device, int w, int h, Func<int, int, float> gen)
    {
        byte[] data = PackR32Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 4, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
            data, [sub]);
    }

    private static GpuTextureHandle CreateImmutable3DHalf(IShaderPreviewDevice device, int w, int h, int d, byte[] data)
    {
        int rowPitch = w * 8;
        int slicePitch = rowPitch * h;
        var sub = new PreviewTextureSubresource(0, data.Length, rowPitch, slicePitch);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
                ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: d),
            data, [sub]);
    }

    private static Vec4 ReadHalfPixel(byte[] bytes, int width, int x, int y)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
        int idx = (y * width + x) * 4;
        return new Vec4((float)halfs[idx], (float)halfs[idx + 1], (float)halfs[idx + 2], (float)halfs[idx + 3]);
    }

    private static void AssertAllFinite(byte[] rgba16Bytes, string label)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(rgba16Bytes.AsSpan());
        for (int i = 0; i < halfs.Length; i++)
        {
            Assert.True(float.IsFinite((float)halfs[i]), $"{label}: non-finite value at index {i}.");
        }
    }

    private static Mat4 BuildCamera(
        float fovYRad, float aspect, float near, float far, bool reversedZ, bool ortho,
        Vec3 eye, Vec3 target, out Mat4 viewProj, out Mat4 invViewProj)
    {
        var view = Mat4.CreateLookAt(eye, target, Vec3.UnitY);
        Mat4 proj;
        if (ortho)
        {
            float h = 10f;
            float w = h * aspect;
            proj = Mat4.Identity;
            proj.M11 = 2f / w;
            proj.M22 = 2f / h;
            proj.M33 = reversedZ ? 1f / (far - near) : -1f / (far - near);
            proj.M43 = reversedZ ? far / (far - near) : -near / (far - near);
        }
        else
        {
            float yScale = 1f / MathF.Tan(fovYRad * 0.5f);
            proj = Mat4.Identity;
            proj.M11 = yScale / aspect;
            proj.M22 = yScale;
            proj.M34 = -1f;
            proj.M44 = 0f;
            proj.M33 = reversedZ ? near / (far - near) : far / (near - far);
            proj.M43 = (far * near) / (reversedZ ? (far - near) : (near - far));
        }
        viewProj = view * proj;
        Assert.True(Mat4.Invert(viewProj, out invViewProj));
        return proj;
    }

    private static Scene3DEnvironmentInfo CloneEnvironment(
        Scene3DEnvironmentInfo src,
        Scene3DHdrpVolumeStack? hdrpVolumesOverride = null,
        bool? hasRenderSettings = null,
        bool? fogEnabled = null,
        int? fogMode = null,
        Vec3? fogColor = null,
        float? fogDensity = null,
        float? linearFogStart = null,
        float? linearFogEnd = null,
        IReadOnlyDictionary<string, Vec4>? shaderVectors = null,
        IReadOnlyList<Scene3DLocalVolumetricFogInfo>? localFogs = null) => new()
    {
        ActiveRenderPipeline = src.ActiveRenderPipeline,
        DefaultRenderer = src.DefaultRenderer,
        Cameras = src.Cameras,
        OriginalShaderError = src.OriginalShaderError,
        CameraVolumes = src.CameraVolumes,
        UrpSettings = src.UrpSettings,
        UrpDecalProjectors = src.UrpDecalProjectors,
        GroupSelectors = src.GroupSelectors,
        ShaderVectors = shaderVectors ?? src.ShaderVectors,
        HdrpSettings = src.HdrpSettings,
        HdrpVolumes = hdrpVolumesOverride ?? src.HdrpVolumes,
        HdrpDecalProjectors = src.HdrpDecalProjectors,
        HdrpCustomPasses = src.HdrpCustomPasses,
        HeightFog = src.HeightFog,
        PipelineDescriptor = src.PipelineDescriptor,
        UrpRenderersByIndex = src.UrpRenderersByIndex,
        RendererNamesByIndex = src.RendererNamesByIndex,
        RendererFeatures = src.RendererFeatures,
        HighlightEffects = src.HighlightEffects,
        PlanarReflectionProbes = src.PlanarReflectionProbes,
        LocalVolumetricFogs = localFogs ?? src.LocalVolumetricFogs,
        EnvironmentProvenance = src.EnvironmentProvenance,
        HasRenderSettings = hasRenderSettings ?? src.HasRenderSettings,
        SkyboxMaterial = src.SkyboxMaterial,
        SunLight = src.SunLight,
        AmbientMode = src.AmbientMode,
        AmbientSkyColor = src.AmbientSkyColor,
        AmbientEquatorColor = src.AmbientEquatorColor,
        AmbientGroundColor = src.AmbientGroundColor,
        AmbientIntensity = src.AmbientIntensity,
        SubtractiveShadowColor = src.SubtractiveShadowColor,
        AmbientProbeSh = src.AmbientProbeSh,
        DefaultReflectionMode = src.DefaultReflectionMode,
        DefaultReflectionResolution = src.DefaultReflectionResolution,
        ReflectionIntensity = src.ReflectionIntensity,
        ReflectionBounces = src.ReflectionBounces,
        CustomReflectionTexture = src.CustomReflectionTexture,
        GeneratedSkyboxReflectionTexture = src.GeneratedSkyboxReflectionTexture,
        FogEnabled = fogEnabled ?? src.FogEnabled,
        FogMode = fogMode ?? src.FogMode,
        FogColor = fogColor ?? src.FogColor,
        FogDensity = fogDensity ?? src.FogDensity,
        LinearFogStart = linearFogStart ?? src.LinearFogStart,
        LinearFogEnd = linearFogEnd ?? src.LinearFogEnd,
        LightmapsMode = src.LightmapsMode,
        UseShadowmask = src.UseShadowmask,
        LightProbesAsset = src.LightProbesAsset,
        LightProbeProxyVolumes = src.LightProbeProxyVolumes,
        ShadowSettings = src.ShadowSettings,
        AdaptiveProbeVolumeAsset = src.AdaptiveProbeVolumeAsset,
        LightingProvenance = src.LightingProvenance
    };

    [Fact]
    public void Skies_HdriGradientAndPhysicallyBasedModels_SunsetTwilightNightAndEmissionMultipliers_AcrossBackends()
    {
        const int w = 192;
        const int h = 108;
        var baseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, w, h);
        var baseEnv = baseScene.EffectiveLighting.Environment!;
        var service = new Scene3DVisualCaptureService();

        SyntheticVisualReferenceScene WithSky(Scene3DHdrpVolume vol, Vec3 sunDirToLight)
        {
            var stack = new Scene3DHdrpVolumeStack(vol, []);
            var sunLh = Vec3.Normalize(sunDirToLight);
            var sunRh = new Vec3(-sunLh.X, sunLh.Y, sunLh.Z);
            var mainLight = baseScene.EffectiveLighting.MainLightInfo! with { DirectionOrPositionRH = sunRh, DirectionRH = -sunRh };
            return baseScene with
            {
                EffectiveLighting = baseScene.EffectiveLighting with
                {
                    KeyLightDirection = sunRh,
                    MainLightInfo = mainLight,
                    Environment = CloneEnvironment(baseEnv, hdrpVolumesOverride: stack)
                }
            };
        }

        float MeasureSkyRoiLuminance(VisualCaptureResult cap)
        {
            Assert.True(cap.PreTonemapHdr?.Rgba16 != null,
                $"PreTonemapHdr was {(cap.PreTonemapHdr == null ? "null" : "missing Rgba16")}.");
            Half[] hdr = cap.PreTonemapHdr!.Rgba16!;
            int cw = cap.PreTonemapHdr.Width;
            int ch = cap.PreTonemapHdr.Height;
            int x0 = (cw * 2) / 5;
            int x1 = x0 + (cw * 2) / 5;
            int y0 = 6;
            int y1 = Math.Min(ch, y0 + ch / 6);
            double sum = 0;
            int count = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int i = (y * cw + x) * 4;
                    float r = (float)hdr[i];
                    float g = (float)hdr[i + 1];
                    float b = (float)hdr[i + 2];
                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b));
                    sum += 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    count++;
                }
            }
            return (float)(sum / Math.Max(1, count));
        }

        var fixedExposure = new Scene3DHdrpExposureOverride(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f);

        var skyRef = new Scene3DAssetRef("sky.assets", 42, "sky.assets#42");
        Assert.NotNull(baseScene.EnvironmentCubemap);
        var hdriVol = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Hdri, Scene3DHdrpSkyAmbientMode.Dynamic),
            HdriSky: new(new(IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier, Multiplier: 2f), skyRef),
            Exposure: fixedExposure);

        var gradVol = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Gradient, Scene3DHdrpSkyAmbientMode.Dynamic),
            GradientSky: new(new(Exposure: 0f, Multiplier: 1.5f),
                Top: new Vec3(0.05f, 0.2f, 0.8f),
                Middle: new Vec3(0.8f, 0.6f, 0.4f),
                Bottom: new Vec3(0.1f, 0.1f, 0.1f),
                GradientDiffusion: 1.5f),
            Exposure: fixedExposure);

        Scene3DHdrpVolume PbsVol(Scene3DHdrpPhysicallyBasedSkyModel model, float spaceMul, float groundMul) =>
            new(true, 0f, 1f, 0f, 0,
                VisualEnvironment: new(Scene3DHdrpSkyType.PhysicallyBased, Scene3DHdrpSkyAmbientMode.Dynamic),
                PhysicallyBasedSky: new(
                    Sky: new(IntensityMode: Scene3DHdrpSkyIntensityMode.Exposure, Exposure: 0f, Multiplier: 1f),
                    ModelType: model,
                    SpaceEmissionMultiplier: spaceMul,
                    GroundEmissionMultiplier: groundMul,
                    HorizonZenithShift: 0.4f),
                Exposure: fixedExposure);

        foreach (var backend in GetRequiredBackends())
        {
            VisualCaptureResult Cap(SyntheticVisualReferenceScene s) =>
                service.CaptureSyntheticScene(s, new VisualCaptureRequest(
                    Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h,
                    EnableSkybox: true, CaptureHdrPixels: true)
                {
                    CapturePreTonemapHdr = true
                });

            var hdriScene = WithSky(hdriVol, new Vec3(0f, 0.6f, 0.8f)) with
            {
                HdrpSkyCubemaps = new Dictionary<Scene3DAssetRef, ShaderPreviewTexture> { [skyRef] = baseScene.EnvironmentCubemap }
            };
            var hdriCap = Cap(hdriScene);
            var dimHdri = hdriVol with
            {
                HdriSky = new(new(IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier, Multiplier: 1f), skyRef)
            };
            var dimHdriCap = Cap(WithSky(dimHdri, new Vec3(0f, 0.6f, 0.8f)) with { HdrpSkyCubemaps = hdriScene.HdrpSkyCubemaps });
            var gradCap = Cap(WithSky(gradVol, new Vec3(0f, 0.6f, 0.8f)));
            var daySimple = Cap(WithSky(PbsVol(Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple, 1f, 1f), new Vec3(0f, 0.7f, 0.7f)));
            var dayAdvanced = Cap(WithSky(PbsVol(Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced, 1f, 1f), new Vec3(0f, 0.7f, 0.7f)));
            var dayCustom = Cap(WithSky(PbsVol(Scene3DHdrpPhysicallyBasedSkyModel.Custom, 1f, 1f), new Vec3(0f, 0.7f, 0.7f)));
            var twilight = Cap(WithSky(PbsVol(Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple, 1f, 1f), new Vec3(0f, -0.05f, 0.998f)));
            var nightLowSpace = Cap(WithSky(PbsVol(Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple, 0.2f, 0.5f), new Vec3(0f, -0.35f, 0.93f)));
            var nightHighSpace = Cap(WithSky(PbsVol(Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple, 20f, 5f), new Vec3(0f, -0.35f, 0.93f)));

            float MeasureSkyRoiRgba8Luma(VisualCaptureResult cap)
            {
                byte[] px = cap.Image.Rgba8;
                int cw = cap.Image.Width;
                int ch = cap.Image.Height;
                int x0 = (cw * 2) / 5;
                int x1 = x0 + (cw * 2) / 5;
                int y0 = 6;
                int y1 = Math.Min(ch, y0 + ch / 6);
                double sum = 0;
                int count = 0;
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int i = (y * cw + x) * 4;
                        sum += (0.2126f * px[i] + 0.7152f * px[i + 1] + 0.0722f * px[i + 2]) / 255f;
                        count++;
                    }
                }
                return (float)(sum / Math.Max(1, count));
            }

            float lumHdri = MeasureSkyRoiLuminance(hdriCap);
            float lumGrad = MeasureSkyRoiLuminance(gradCap);
            Assert.True(lumHdri > MeasureSkyRoiLuminance(dimHdriCap), $"{backend.Kind}: HDRI multiplier must modify the sky radiance.");
            Assert.True(lumHdri > 0f, $"{backend.Kind}: HDRI sky HDR lum={lumHdri:F4}, rgba8SkyLuma={MeasureSkyRoiRgba8Luma(hdriCap):F4}.");
            Assert.True(lumGrad > 0f, $"{backend.Kind}: Gradient sky HDR lum={lumGrad:F4}, rgba8SkyLuma={MeasureSkyRoiRgba8Luma(gradCap):F4}.");

            float lumDay = MeasureSkyRoiLuminance(daySimple);
            float lumAdv = MeasureSkyRoiLuminance(dayAdvanced);
            float lumCustom = MeasureSkyRoiLuminance(dayCustom);
            float lumTwilight = MeasureSkyRoiLuminance(twilight);
            float lumNightLo = MeasureSkyRoiLuminance(nightLowSpace);
            float lumNightHi = MeasureSkyRoiLuminance(nightHighSpace);

            Assert.True(lumDay > lumTwilight, $"{backend.Kind}: day sky ({lumDay:F4}, rgba8={MeasureSkyRoiRgba8Luma(daySimple):F4}) must exceed twilight ({lumTwilight:F4}, rgba8={MeasureSkyRoiRgba8Luma(twilight):F4}).");
            Assert.True(lumTwilight > lumNightLo, $"{backend.Kind}: twilight sky ({lumTwilight:F4}) must exceed night ({lumNightLo:F4}).");
            Assert.True(lumNightHi >= lumNightLo, $"{backend.Kind}: higher SpaceEmissionMultiplier must brighten or preserve night sky ({lumNightHi:F4} vs {lumNightLo:F4}).");
            Assert.True(float.IsFinite(lumAdv) && float.IsFinite(lumCustom) && lumAdv > 0f && lumCustom > 0f);

            _output.WriteLine($"{backend.Kind}: day={lumDay:F3} adv={lumAdv:F3} custom={lumCustom:F3} twi={lumTwilight:F3} night={lumNightLo:F4}->{lumNightHi:F4}");
        }
    }

    [Fact]
    public void Fog_LinearExpAndExp2_AndBuiltInPlanarVsRadialMode_RenderCleanlyAcrossBackends()
    {
        const int w = 160;
        const int h = 90;
        var baseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, w, h);
        var baseEnv = baseScene.EffectiveLighting.Environment!;
        var service = new Scene3DVisualCaptureService();

        SyntheticVisualReferenceScene WithFog(int mode, float density, bool radial)
        {
            var vectors = new Dictionary<string, Vec4>(baseEnv.ShaderVectors, StringComparer.Ordinal)
            {
                ["_FogDistanceMode"] = new Vec4(radial ? 1f : 0f, 0f, 0f, 0f)
            };
            return baseScene with
            {
                EffectiveLighting = baseScene.EffectiveLighting with
                {
                    Environment = CloneEnvironment(
                        baseEnv,
                        hasRenderSettings: true,
                        fogEnabled: true,
                        fogMode: mode,
                        fogColor: new Vec3(0.7f, 0.75f, 0.85f),
                        fogDensity: density,
                        linearFogStart: 1f,
                        linearFogEnd: 12f,
                        shaderVectors: vectors)
                }
            };
        }

        float ComputeMeanAbsDiff(VisualCaptureResult a, VisualCaptureResult b)
        {
            double sum = 0;
            for (int i = 0; i < a.Image.Rgba8.Length; i += 4)
            {
                sum += Math.Abs(a.Image.Rgba8[i] - b.Image.Rgba8[i])
                     + Math.Abs(a.Image.Rgba8[i + 1] - b.Image.Rgba8[i + 1])
                     + Math.Abs(a.Image.Rgba8[i + 2] - b.Image.Rgba8[i + 2]);
            }
            return (float)(sum / (a.Image.Width * a.Image.Height * 3.0));
        }

        foreach (var backend in GetRequiredBackends())
        {
            VisualCaptureResult Cap(SyntheticVisualReferenceScene s, bool enableFog) =>
                service.CaptureSyntheticScene(s, new VisualCaptureRequest(
                    Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h,
                    EnableFog: enableFog, EnableSkybox: true, CaptureHdrPixels: true));

            var noFog = Cap(WithFog(mode: 1, density: 0.08f, radial: false), enableFog: false);
            var linear = Cap(WithFog(mode: 1, density: 0.08f, radial: false), enableFog: true);
            var exp = Cap(WithFog(mode: 2, density: 0.12f, radial: false), enableFog: true);
            var exp2Planar = Cap(WithFog(mode: 3, density: 0.14f, radial: false), enableFog: true);
            var exp2Radial = Cap(WithFog(mode: 3, density: 0.14f, radial: true), enableFog: true);

            Assert.True(ComputeMeanAbsDiff(noFog, linear) > 0.5f, $"{backend.Kind}: Linear fog must modify rendered scene.");
            Assert.True(ComputeMeanAbsDiff(noFog, exp) > 0.5f, $"{backend.Kind}: Exponential fog must modify rendered scene.");
            Assert.True(ComputeMeanAbsDiff(noFog, exp2Planar) > 0.5f, $"{backend.Kind}: Exp2 planar fog must modify rendered scene.");
            Assert.True(ComputeMeanAbsDiff(noFog, exp2Radial) > 0.5f, $"{backend.Kind}: Exp2 radial fog must modify rendered scene.");
            _output.WriteLine($"{backend.Kind}: fog diffs lin={ComputeMeanAbsDiff(noFog, linear):F2} exp={ComputeMeanAbsDiff(noFog, exp):F2} exp2P={ComputeMeanAbsDiff(noFog, exp2Planar):F2} exp2R={ComputeMeanAbsDiff(noFog, exp2Radial):F2}");
        }
    }

    [Fact]
    public void VolumetricFogAndLighting_LocalLightSpatialLocalityObbBlendTwilightTemporalAndRaymarch_AcrossBackends()
    {
        byte[] injectDxbc = ReadEmbeddedDxbc("SceneVolumetricFogInject.dxbc");
        byte[] applyDxbc = ReadEmbeddedDxbc("SceneVolumetricFogApply.dxbc");
        byte[] raymarchDxbc = ReadEmbeddedDxbc("SceneVolumetricFogRaymarch.dxbc");

        const int w = 64;
        const int h = 36;
        var eye = new Vec3(0f, 1f, -5f);

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var pointSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
                var cbBuf = device.CreateBuffer<VolumetricFogPassCb>([default], PreviewBufferKind.Constant, mutable: true);
                var applyPipe = CreateFullscreenPipeline(device, applyDxbc);
                var raymarchPipe = CreateFullscreenPipeline(device, raymarchDxbc);
                var injectPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("SceneVolumetricFogInject", injectDxbc, 8, 8, 1)));

                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var black2D = CreateImmutable2DR32(device, 2, 2, (_, _) => 1f);
                var blackExp = CreateImmutable2DHalf(device, 1, 1, (_, _) => Vec4.One);
                var blackCube = CreateSolidCube(device, 4, new Vec4(0f, 0f, 0f, 1f));
                var sceneColor = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.1f, 0.1f, 0.1f, 1f));
                var depthTex = CreateImmutable2DR32(device, w, h, (_, _) => 0.004f);
                var froxelTex = device.CreateTexture(new PreviewTextureDesc(
                    VolumetricGridW, VolumetricGridH, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
                    ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: VolumetricGridD));
                var froxelHist = device.CreateTexture(new PreviewTextureDesc(
                    VolumetricGridW, VolumetricGridH, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
                    ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: VolumetricGridD));
                var black3D = CreateImmutable3DHalf(device, 2, 2, 2, new byte[2 * 2 * 2 * 8]);

                // Place a strong green local point light on the screen-left side (+X in RH CreateLookAt looking +Z) to verify froxel spatial locality.
                var localLight = new VolumetricLightGpu
                {
                    PositionAndRange = new Vec4(4f, 1f, 2f, 5f),
                    ColorAndShadow = new Vec4(0f, 30f, 0f, 1f),
                    SpotDirAndType = new Vec4(0f, 0f, 1f, 0f),
                    SpotParams = new Vec4(0f, 0f, 1f, 0f)
                };
                var lightBuf = device.CreateBuffer<VolumetricLightGpu>([localLight], PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);

                // Place an OBB local volumetric fog box on the right side (+3, 1, 2) with BlendDistance > 0.
                var localVol = new VolumetricVolumeGpu
                {
                    Row0 = new Vec4(1f, 0f, 0f, -3f),
                    Row1 = new Vec4(0f, 1f, 0f, -1f),
                    Row2 = new Vec4(0f, 0f, 1f, -2f),
                    HalfExtentsAndExtinction = new Vec4(2.5f, 2.5f, 2.5f, 0.45f),
                    AlbedoAndAnisotropy = new Vec4(1f, 0.2f, 0.1f, 0.35f),
                    PositiveFadeAndInvert = new Vec4(0f, 0f, 0f, 0f),
                    NegativeFadeAndBlend = new Vec4(0f, 0f, 0f, 1.0f),
                    DistanceFadeAndFlags = new Vec4(1000f, 2000f, 1f, 0f)
                };
                var volBuf = device.CreateBuffer<VolumetricVolumeGpu>([localVol], PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);

                byte[] RunComputePair(bool ortho, bool reversedZ, float sunY, bool transparentMode, bool useHistory)
                {
                    BuildCamera(MathF.PI / 3f, (float)w / h, 0.1f, 80f, reversedZ, ortho, eye, new Vec3(0f, 1f, 2f), out var vp, out var invVp);
                    var cb = new VolumetricFogPassCb
                    {
                        InvViewProj = invVp,
                        ShadowMatrix = Mat4.Identity,
                        PrevViewProj = vp,
                        CameraPosAndNear = new Vec4(eye, 0.1f),
                        Params0 = new Vec4(0.05f, 0f, 0.05f, 32f),
                        Params1 = new Vec4(0.55f, 0.5f, 1f, 0f),
                        AlbedoAndMaxDist = new Vec4(1f, 1f, 1f, 64f),
                        MainLightDirAndShadow = new Vec4(Vec3.Normalize(new Vec3(0f, sunY, 0.5f)), 0f),
                        MainLightColorAndExposure = new Vec4(2f, 2f, 2f, 1f),
                        AmbientColor = new Vec4(0.05f, 0.05f, 0.08f, useHistory ? 0.5f : 0f),
                        GridDims = new Vec4(VolumetricGridW, VolumetricGridH, VolumetricGridD, 1f / VolumetricGridD),
                        ScreenAndOrtho = new Vec4(w, h, 1f / w, ortho ? 1f : 0f),
                        CountsAndFlags = new Vec4(1f, 1f, reversedZ ? 1f : 0f, useHistory ? 1f : 0f),
                        PrevCameraPosAndFar = new Vec4(eye, 80f),
                        PrevMediumAndDistrib = new Vec4(0.1f, 32f, 0.5f, transparentMode ? 1f : 0f),
                        ScreenExtra = new Vec4(1f / h, 0f, VolumetricGridD, 0f),
                        PrevCamForward = new Vec4(0f, 0f, 1f, 0f)
                    };
                    device.UpdateBuffer<VolumetricFogPassCb>(cbBuf, [cb]);

                    device.BindComputePipeline(injectPipe);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Compute, 0, black2D);
                    device.SetTexture(ShaderPreviewProgramKind.Compute, 1, blackExp);
                    device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, lightBuf);
                    device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, volBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Compute, 4, useHistory ? froxelHist : black3D);
                    device.SetSampler(ShaderPreviewProgramKind.Compute, 0, pointSamp);
                    device.SetSampler(ShaderPreviewProgramKind.Compute, 1, linearSamp);
                    device.SetComputeOutput(0, froxelTex);
                    device.Dispatch((VolumetricGridW + 7) / 8, (VolumetricGridH + 7) / 8, 1);
                    device.SetComputeOutput(0, default(GpuTextureHandle));
                    device.ClearBindings();

                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, applyPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sceneColor);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, froxelTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, blackExp);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, blackCube);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, linearSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"VolumetricFogCompute/{backend.Kind}/ortho={ortho}/sunY={sunY}");
                    return px;
                }

                // First frame writes froxelTex; test spatial locality of green point light (left > right).
                byte[] dayPx = RunComputePair(ortho: false, reversedZ: true, sunY: 0.7f, transparentMode: false, useHistory: false);
                Vec4 leftPx = ReadHalfPixel(dayPx, w, w / 6, h / 2);
                Vec4 rightPx = ReadHalfPixel(dayPx, w, (w * 5) / 6, h / 2);
                Assert.True(leftPx.Y > rightPx.Y,
                    $"{backend.Kind}: green local light on left must scatter more green on left ({leftPx.Y:F4}) than right ({rightPx.Y:F4}).");

                // Below-horizon sun transmittance (LightDir.y <= 0) must strongly reduce directional scatter vs noon sun.
                byte[] nightPx = RunComputePair(ortho: false, reversedZ: true, sunY: -0.3f, transparentMode: false, useHistory: false);
                Vec4 midDay = ReadHalfPixel(dayPx, w, w / 2, h / 2);
                Vec4 midNight = ReadHalfPixel(nightPx, w, w / 2, h / 2);
                Assert.True(midDay.Z > midNight.Z,
                    $"{backend.Kind}: daytime fog ({midDay}) must exceed below-horizon night fog ({midNight}).");

                // Temporal reprojection for both perspective and orthographic cameras produces finite output.
                _ = RunComputePair(ortho: false, reversedZ: true, sunY: 0.5f, transparentMode: false, useHistory: true);
                _ = RunComputePair(ortho: true, reversedZ: true, sunY: 0.5f, transparentMode: true, useHistory: true);

                // Non-compute raymarch fallback parity check.
                BuildCamera(MathF.PI / 3f, (float)w / h, 0.1f, 80f, reversedZ: true, ortho: false, eye, new Vec3(0f, 1f, 2f), out var rmVp, out var rmInvVp);
                var rmCb = new VolumetricFogPassCb
                {
                    InvViewProj = rmInvVp, ShadowMatrix = Mat4.Identity, PrevViewProj = rmVp,
                    CameraPosAndNear = new Vec4(eye, 0.1f), Params0 = new Vec4(0.05f, 0f, 0.05f, 32f),
                    Params1 = new Vec4(0.55f, 0.5f, 1f, 0f), AlbedoAndMaxDist = new Vec4(1f, 1f, 1f, 64f),
                    MainLightDirAndShadow = new Vec4(Vec3.Normalize(new Vec3(0f, 0.7f, 0.5f)), 0f),
                    MainLightColorAndExposure = new Vec4(2f, 2f, 2f, 1f), AmbientColor = new Vec4(0.05f, 0.05f, 0.08f, 0f),
                    GridDims = new Vec4(VolumetricGridW, VolumetricGridH, VolumetricGridD, 1f / VolumetricGridD),
                    ScreenAndOrtho = new Vec4(w, h, 1f / w, 0f), CountsAndFlags = new Vec4(1f, 1f, 1f, 0f),
                    PrevCameraPosAndFar = new Vec4(eye, 80f), PrevMediumAndDistrib = new Vec4(0.1f, 32f, 0.5f, 0f),
                    ScreenExtra = new Vec4(1f / h, 0f, VolumetricGridD, 0f), PrevCamForward = new Vec4(0f, 0f, 1f, 0f)
                };
                device.UpdateBuffer<VolumetricFogPassCb>(cbBuf, [rmCb]);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, raymarchPipe, 0, 0, w, h));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sceneColor);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 2, lightBuf);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 3, volBuf);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, black2D);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                byte[] rayPx = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                AssertAllFinite(rayPx, $"VolumetricFogRaymarch/{backend.Kind}");
                Vec4 rmLeft = ReadHalfPixel(rayPx, w, w / 6, h / 2);
                Vec4 rmRight = ReadHalfPixel(rayPx, w, (w * 5) / 6, h / 2);
                Assert.True(rmLeft.Y > rmRight.Y,
                    $"{backend.Kind}: raymarch fallback must preserve green local light locality ({rmLeft.Y:F4} vs {rmRight.Y:F4}).");

                // Verify Cornette-Shanks / HG phase normalization keeps positive forward peak.
                float forward = AdvancedPostFxEvaluator.ComputeHenyeyGreensteinPhase(1f, 0.6f);
                float backward = AdvancedPostFxEvaluator.ComputeHenyeyGreensteinPhase(-1f, 0.6f);
                Assert.True(forward > backward * 5f);

                device.DestroyBuffer(volBuf);
                device.DestroyBuffer(lightBuf);
                device.DestroyTexture(black3D);
                device.DestroyTexture(froxelHist);
                device.DestroyTexture(froxelTex);
                device.DestroyTexture(depthTex);
                device.DestroyTexture(sceneColor);
                device.DestroyTexture(blackExp);
                device.DestroyTexture(black2D);
                device.DestroyTexture(blackCube);
                device.DestroyTexture(blackExp);
                device.DestroyTexture(rt);
                device.DestroyComputePipeline(injectPipe);
                device.DestroyGraphicsPipeline(raymarchPipe);
                device.DestroyGraphicsPipeline(applyPipe);
                device.DestroyBuffer(cbBuf);
                device.DestroySampler(pointSamp);
                device.DestroySampler(linearSamp);
            }
            _output.WriteLine($"Volumetric fog & lighting verified on {backend.Kind}");
        }
    }

    [Fact]
    public void ExposureIsolationLeavesHdrUnchangedAcrossExposureModes()
    {
        const int width = 128, height = 72;
        var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, width, height);
        var service = new Scene3DVisualCaptureService();
        foreach (var backend in GetRequiredBackends())
        {
            Half[] Capture(Scene3DHdrpExposureMode? mode, float ev, PostFxIsolationMask mask)
            {
                var volume = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.Gradient),
                    GradientSky: new(new(Multiplier: 1f), Top: Vec3.One, Middle: Vec3.One, Bottom: Vec3.One),
                    Exposure: mode.HasValue ? new Scene3DHdrpExposureOverride(mode.Value, FixedExposure: ev) : null);
                var input = scene with
                {
                    EffectiveLighting = scene.EffectiveLighting with
                    {
                        Environment = CloneEnvironment(scene.EffectiveLighting.Environment!,
                            hdrpVolumesOverride: new Scene3DHdrpVolumeStack(volume, []))
                    }
                };
                var capture = service.CaptureSyntheticScene(input, new VisualCaptureRequest(
                    Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: width, Height: height,
                    EnableSkybox: true, CaptureHdrPixels: true)
                {
                    CapturePreTonemapHdr = true, PostFxIsolationMask = mask
                });
                return Assert.IsType<Half[]>(capture.PreTonemapHdr?.Rgba16);
            }

            var disabled = Capture(Scene3DHdrpExposureMode.Fixed, 0f, PostFxIsolationMask.None);
            Assert.Equal(disabled, Capture(Scene3DHdrpExposureMode.Fixed, 6f, PostFxIsolationMask.None));
            Assert.Equal(disabled, Capture(Scene3DHdrpExposureMode.Automatic, 0f, PostFxIsolationMask.None));
            Assert.Equal(disabled, Capture(null, 0f, PostFxIsolationMask.None));
            var enabled = Capture(Scene3DHdrpExposureMode.Fixed, 6f, PostFxIsolationMask.Solo(PostFxEffectFlags.AutoExposure));
            Assert.False(disabled.AsSpan().SequenceEqual(enabled), $"{backend.Kind} did not apply the selected exposure.");
        }
    }

    [Fact]
    public void VolumetricLightingRequiresAnAuthoredSunAndPositiveDensityDistances()
    {
        var lighting = new Scene3DEffectiveLighting(Vec3.UnitY, Vec3.One, Vec3.UnitX, Vec3.One, Vec3.One, true, "");
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vec3.UnitY, Vec3.One, 60000f, 0f, true);
        Assert.Equal(Vec3.Zero, D3D11ShaderPreviewRenderer.SceneRenderer.VolumetricDirectionalRadiance(lighting));
        Assert.Equal(Vec3.Zero, D3D11ShaderPreviewRenderer.SceneRenderer.VolumetricDirectionalRadiance(
            lighting with { MainLightInfo = sun with { Kind = LightType.Point } }));
        Assert.Equal(Vec3.Zero, D3D11ShaderPreviewRenderer.SceneRenderer.VolumetricDirectionalRadiance(
            lighting with { MainLightInfo = sun with { IsEnabled = false } }));
        Assert.Equal(Vec3.One * sun.Intensity,
            D3D11ShaderPreviewRenderer.SceneRenderer.VolumetricDirectionalRadiance(lighting with { MainLightInfo = sun }));
        foreach (float invalid in new[] { -1f, 0f, float.NaN, float.PositiveInfinity })
        {
            var volume = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                Fog: new Scene3DHdrpFogOverride(Enabled: true, EnableVolumetricFog: true, MeanFreePath: invalid));
            var fog = HdrpVolumeSettings.Evaluate(new Scene3DHdrpVolumeStack(volume, []), Vec3.Zero).Fog;
            Assert.False(fog.Enabled);
            Assert.False(EvaluatedAdvancedVolumetricFog.FromHdrpFog(fog).IsActive);
            var fields = new Dictionary<string, object> { ["meanFreePath"] = invalid };
            Assert.Throws<InvalidDataException>(() => AdvancedSceneEffectsReader.TryReadLocalVolumetricFogFromFields(
                "Fog", "fog.assets", 1, Vec3.Zero, Quat.Identity, fields, null, out _));
        }
    }

    [Fact]
    public void VolumetricGridUsesAuthoredManualAndBalancedSettings()
    {
        var volume = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
            Fog: new Scene3DHdrpFogOverride(Enabled: true, EnableVolumetricFog: true)
            {
                FogControlMode = 1, ScreenResolutionPercentage = 25f, VolumeSliceCount = 89,
                DirectionalLightsOnly = true
            });
        var fog = HdrpVolumeSettings.Evaluate(new Scene3DHdrpVolumeStack(volume, []), Vec3.Zero).Fog;
        Assert.True(fog.DirectionalLightsOnly);
        Assert.True(EvaluatedAdvancedVolumetricFog.FromHdrpFog(fog with { DepthExtent = 0.1f }).IsActive);
        Assert.Equal((320, 180, 89), fog.GridSize(1280, 720));
        var balanced = fog with { FogControlMode = 0, VolumetricFogBudget = 1f, ResolutionDepthRatio = 0.5f };
        Assert.Equal((360, 202, 256), balanced.GridSize(1280, 720));
        Assert.Throws<InvalidDataException>(() => (fog with { VolumeSliceCount = 0 }).GridSize(1280, 720));
    }

    [Fact]
    public void LocalFogComposesTextureMasksInPriorityOrderAcrossBackends()
    {
        const int width = 128, height = 72;
        var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, width, height);
        var environment = scene.EffectiveLighting.Environment!;
        var mask = new Scene3DAssetRef("fog.assets", 1);
        var fog = new Scene3DHdrpFogOverride(Enabled: true, MeanFreePath: 80f,
            BaseHeight: 0f, MaximumHeight: 50f, EnableVolumetricFog: true)
        {
            DepthExtent = 80f, FogControlMode = 1, ScreenResolutionPercentage = 25f, VolumeSliceCount = 48
        };
        var volume = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Gradient),
            GradientSky: new(new(Multiplier: 1f), Top: Vec3.One, Middle: Vec3.One, Bottom: Vec3.One),
            Exposure: new(Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f), Fog: fog);
        var stack = new Scene3DHdrpVolumeStack(volume, []);
        var masked = new Scene3DLocalVolumetricFogInfo("Mask", "fog.assets", 2, Vec3.Zero, Quat.Identity,
            new Vec3(1000f), Vec3.Zero, 1f, 0f, TextureMask: mask, TextureTiling: Vec3.One, Priority: 2f)
            { BlendingMode = 0 };
        var clear = masked with { TextureMask = default, MeanFreePath = 1000f, Priority = 1f };
        var service = new Scene3DVisualCaptureService();
        foreach (var backend in GetRequiredBackends())
        {
            byte[] Capture(byte opacity, params Scene3DLocalVolumetricFogInfo[] locals)
            {
                var texture = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4,
                    false, [255, 255, 255, opacity], 1, 0, 1, 0, VolumeDepth: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D);
                var input = scene with
                {
                    EffectiveLighting = scene.EffectiveLighting with
                    {
                        Environment = CloneEnvironment(environment, hdrpVolumesOverride: stack, localFogs: locals)
                    },
                    PostFxTextures = new Dictionary<Scene3DAssetRef, ShaderPreviewTexture> { [mask] = texture }
                };
                return service.CaptureSyntheticScene(input, new VisualCaptureRequest(
                    Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: width, Height: height,
                    EnableSkybox: true, EnableFog: true)).Image.Rgba8;
            }

            var dense = Capture(255, masked, clear);
            Assert.Equal(dense, Capture(255, clear, masked));
            Assert.False(dense.AsSpan().SequenceEqual(Capture(0, masked, clear)), $"{backend.Kind} ignored the density mask.");
            Assert.False(dense.AsSpan().SequenceEqual(Capture(255, masked, clear with { Priority = 3f })),
                $"{backend.Kind} ignored fog priority.");
        }
    }

    [Fact]
    public void SkyDiffusionAndDiscreteOverridesFollowUnityParameters()
    {
        Assert.Equal(0.75f, D3D11ShaderPreviewRenderer.SceneRenderer.GradientSkyBlend(0.5f, 1.5f));
        Assert.Equal(0f, D3D11ShaderPreviewRenderer.SceneRenderer.GradientSkyBlend(-1f, 0f));
        Assert.Equal(1f, D3D11ShaderPreviewRenderer.SceneRenderer.GradientSkyBlend(-0.9f, 2f));
        var mask = new Scene3DAssetRef("mask", 1);
        var local = new Scene3DHdrpVolume(true, 1f, 0.1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Gradient),
            Vignette: new Scene3DHdrpVignetteOverride(Mode: 1, Opacity: 1f) { MaskTexture = mask });
        var state = HdrpVolumeSettings.Evaluate(new Scene3DHdrpVolumeStack(null, [local]), Vec3.Zero);
        Assert.Equal(Scene3DHdrpSkyType.Gradient, state.SkyType);
        var color = state.ToCameraColor(hdrGrading: true);
        Assert.True(color.Vignette.IsActive);
        Assert.Equal(mask, color.Vignette.MaskTexture);
        Assert.Equal(0f, color.Vignette.Intensity);
    }

    [Fact]
    public void VolumeResolution_PriorityWeightDistanceSquaredBlendLayerOverrideAndSiblingPreservation()
    {
        var defaultVol = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 0f, Colliders: null,
            PostExposure: 0f, Contrast: 10f, Saturation: -20f, Tonemapping: Scene3DTonemapping.Neutral)
        {
            IsGlobal = true,
            Priority = -100f,
            Layer = 0,
            TonemappingCustom = new Scene3DTonemappingCustomParams(LutTexture: new Scene3DAssetRef("base.assets", 10, "base-lut"))
        };

        // Low-priority local volume with box collider at X=10, half-extents (2,2,2), blend distance = 4.
        var localLow = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 4f,
            Colliders: [new Scene3DVolumeCollider(new Vec3(10f, 0f, 0f), Quat.Identity, new Vec3(2f, 2f, 2f), 0f)],
            PostExposure: 4f, Contrast: null, Saturation: null, Tonemapping: null)
        {
            Priority = 5f,
            Layer = 2 // layer bit 4
        };

        // High-priority global volume on layer 3 explicitly clears LutTexture to Empty while leaving Contrast/Saturation untouched.
        var highGlobalClear = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 0f, Colliders: null,
            PostExposure: null, Contrast: null, Saturation: null, Tonemapping: Scene3DTonemapping.External)
        {
            IsGlobal = true,
            Priority = 20f,
            Layer = 3, // layer bit 8
            TonemappingCustom = new Scene3DTonemappingCustomParams
            {
                LutTextureOverride = Scene3DAssetRef.Empty,
                LutContribution = 0.5f
            }
        };

        var stack = new Scene3DCameraVolumeStack(
            HdrGrading: true,
            InspectionGrading: new Scene3DCameraGrading(LayerMask: 1u | (1u << 2) | (1u << 3), TriggerUnity: null),
            Volumes: [highGlobalClear, localLow])
        {
            DefaultProfile = defaultVol,
            PipelineFamilyName = PlayerRenderPipelineSettings.Universal,
            PipelineMajorVersion = 14,
            PipelineMinorVersion = 0
        };

        // The squared distance ratio is 4/16, so this volume contributes 75% of its exposure.
        var halfBlend = stack.Evaluate(new Vec3(6f, 0f, 0f));
        Assert.Equal(3f, halfBlend.PostExposure, precision: 3);
        Assert.Equal(10f, halfBlend.Contrast, precision: 3);    // sibling preserved
        Assert.Equal(-20f, halfBlend.Saturation, precision: 3); // sibling preserved
        Assert.Equal(Scene3DTonemapping.External, halfBlend.Tonemapping);
        Assert.Equal(Scene3DAssetRef.Empty, halfBlend.TonemappingCustom!.Value.LutTexture);

        // Layer mask exclusion: camera ignoring layer 2 and layer 3 keeps only default profile.
        var maskedCam = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "MaskedCam", Vec3.Zero, Vec3.UnitZ, Vec3.UnitY, 0.1f, 100f, 60f, null,
            uint.MaxValue, true, true, false, null, new Scene3DCameraGrading(LayerMask: 1u, TriggerUnity: null));
        var maskedEval = stack.Evaluate(new Vec3(10f, 0f, 0f), camera: maskedCam);
        Assert.Equal(0f, maskedEval.PostExposure, precision: 4);
        Assert.Equal(Scene3DTonemapping.Neutral, maskedEval.Tonemapping);
        Assert.Equal("base.assets", maskedEval.TonemappingCustom!.Value.LutTexture.SourceFileName);

        // VolumeTrigger override places evaluation point inside localLow even when camera is far away.
        var triggeredCam = maskedCam with
        {
            Grading = new Scene3DCameraGrading(LayerMask: uint.MaxValue, TriggerUnity: new Vec3(10f, 0f, 0f))
        };
        var triggeredEval = stack.Evaluate(new Vec3(-50f, 0f, 0f), camera: triggeredCam);
        Assert.Equal(4f, triggeredEval.PostExposure, precision: 4);
        Assert.Equal(default(Scene3DCameraColor),
            stack.Evaluate(Vec3.Zero, camera: triggeredCam with { RenderPostProcessing = false }));
        Assert.Equal(default(Scene3DCameraColor),
            stack.Evaluate(Vec3.Zero, camera: triggeredCam with { Grading = null }));
        var missingCollider = localLow with { Colliders = null, IsGlobal = false };
        var localOnly = new Scene3DCameraVolumeStack(true, triggeredCam.Grading, [missingCollider]);
        Assert.Equal(0f, localOnly.Evaluate(Vec3.Zero).PostExposure);

        // Non-interpolated volume parameters switch at any positive weight.
        var bloomVol = new Scene3DColorVolume(
            Weight: 0.4f, BlendDistance: 0f, Colliders: null,
            PostExposure: null, Contrast: null, Saturation: null, Tonemapping: null)
        {
            IsGlobal = true,
            Priority = 10f,
            Bloom = new Scene3DUrpBloomOverride(Enabled: true, Intensity: 1.5f)
        };
        var bloomBelow = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(uint.MaxValue, null), [bloomVol]).Evaluate(Vec3.Zero);
        Assert.True(bloomBelow.Bloom.Enabled);
        Assert.Equal(0.6f, bloomBelow.Bloom.Intensity, 5);
        var zero = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(uint.MaxValue, null),
            [bloomVol with { Weight = 0f }]).Evaluate(Vec3.Zero);
        Assert.False(zero.Bloom.Enabled);

        var bloomAbove = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(uint.MaxValue, null), [bloomVol with { Weight = 0.6f }]).Evaluate(Vec3.Zero);
        Assert.True(bloomAbove.Bloom.Enabled);

        // HDRP stack exposure & color curve smooth interpolation across blend distance.
        var hdrpBase = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            Exposure: new Scene3DHdrpExposureOverride(Mode: Scene3DHdrpExposureMode.CurveMapping)
            {
                CurveMap = [new Scene3DHdrpExposureCurvePoint(-4f, -2f), new Scene3DHdrpExposureCurvePoint(4f, 2f)]
            });
        var hdrpLocal = new Scene3DHdrpVolume(
            false, 10f, 1f, 4f, 0,
            Colliders: [new Scene3DVolumeCollider(new Vec3(10f, 0f, 0f), Quat.Identity, new Vec3(2f, 2f, 2f), 0f)],
            Exposure: new Scene3DHdrpExposureOverride
            {
                CurveMap = [new Scene3DHdrpExposureCurvePoint(-4f, 0f), new Scene3DHdrpExposureCurvePoint(4f, 6f)]
            });
        var hdrpStack = new Scene3DHdrpVolumeStack(hdrpBase, [hdrpLocal]);
        var hdrpHalf = HdrpVolumeSettings.Evaluate(hdrpStack, new Vec3(6f, 0f, 0f), uint.MaxValue);
        Assert.NotNull(hdrpHalf.Exposure.CurveMap);
        Assert.Equal(5f, EvaluatedHdrpExposure.EvaluateExposureCurve(hdrpHalf.Exposure.CurveMap!, 4f), 5);

        // ColorCurves smooth Lerp keeps merged key times and interpolates midpoints.
        var curveA = new Scene3DColorCurve([new(0f, 0f), new(1f, 0.2f)]);
        var curveB = new Scene3DColorCurve([new(0f, 0f), new(0.5f, 0.8f), new(1f, 1.0f)]);
        var curveMid = Scene3DColorCurve.Lerp(curveA, curveB, 0.5f);
        Assert.Equal(3, curveMid.Points.Length);
        Assert.InRange(curveMid.Evaluate(1f), 0.55f, 0.65f);
    }

    [Fact]
    public void HdrpVolumetricFog_ContinuesAnalyticHeightFogBeyondDepthExtent_AcrossBackends()
    {
        byte[] applyDxbc = ReadEmbeddedDxbc("SceneVolumetricFogApply.dxbc");
        const int w = 32;
        const int h = 32;
        var eye = new Vec3(0f, 10f, 0f);
        BuildCamera(MathF.PI / 3f, 1f, 0.1f, 5000f, reversedZ: true, ortho: false, eye, new Vec3(0f, 10f, 100f), out var vp, out var invVp);

        // Identity froxel (zero in-scatter, transmittance = 1) isolates the analytic height fog continuation beyond DepthExtent = 0.8m.
        byte[] identityFroxel = new byte[2 * 2 * 2 * 8];
        for (int i = 0; i < 8; i++)
        {
            BitConverter.TryWriteBytes(identityFroxel.AsSpan(i * 8 + 6, 2), (Half)1f);
        }

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var cbBuf = device.CreateBuffer<VolumetricFogPassCb>([default], PreviewBufferKind.Constant, mutable: true);
                var applyPipe = CreateFullscreenPipeline(device, applyDxbc);
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var sceneColor = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(1.0f, 1.0f, 1.0f, 1.0f));
                var skyDepth = CreateImmutable2DR32(device, w, h, (_, _) => 0.0f);
                var froxelTex = CreateImmutable3DHalf(device, 2, 2, 2, identityFroxel);
                var expTex = CreateImmutable2DHalf(device, 1, 1, (_, _) => new Vec4(2.0f, 0.5f, 0f, 0f));
                var skyCube = CreateSolidCube(device, 4, new Vec4(0.2f, 0.6f, 0.8f, 1.0f));

                Vec4 RenderWithMode(float analyticMode, Vec3 fogColor, float exposureScale)
                {
                    float invScaleH = MathF.Log(1000f) / 500f;
                    var cb = new VolumetricFogPassCb
                    {
                        InvViewProj = invVp,
                        ShadowMatrix = Mat4.Identity,
                        PrevViewProj = vp,
                        CameraPosAndNear = new Vec4(eye, 0.1f),
                        Params0 = new Vec4(1f / 250f, 0f, invScaleH, 0.8f),
                        Params1 = new Vec4(0f, 0.75f, 0.5f, 0f),
                        AlbedoAndMaxDist = new Vec4(1f, 1f, 1f, 5000f),
                        MainLightDirAndShadow = new Vec4(0f, 0.866f, 0.5f, 0f),
                        MainLightColorAndExposure = new Vec4(1f, 1f, 1f, exposureScale),
                        AmbientColor = Vec4.Zero,
                        GridDims = new Vec4(2f, 2f, 2f, 0.5f),
                        ScreenAndOrtho = new Vec4(w, h, 1f / w, 0f),
                        CountsAndFlags = new Vec4(0f, 0f, 1f, 0f),
                        PrevCameraPosAndFar = new Vec4(eye, 5000f),
                        PrevMediumAndDistrib = new Vec4(0.1f, 0.8f, 0.75f, 0f),
                        ScreenExtra = new Vec4(1f / h, 0f, 2f, 0f),
                        PrevCamForward = new Vec4(0f, 0f, 1f, 0f),
                        AnalyticFogColorAndMode = new Vec4(fogColor, analyticMode),
                        AnalyticFogMipAndMaxMip = new Vec4(0f, 1000f, 0.5f, 0f)
                    };
                    device.UpdateBuffer<VolumetricFogPassCb>(cbBuf, [cb]);

                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, applyPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sceneColor);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, skyDepth);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, froxelTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, expTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, skyCube);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, linearSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"HdrpFarFog/{backend.Kind}/mode={analyticMode}");
                    return ReadHalfPixel(px, w, w / 2, h / 2);
                }

                Vec4 clampedOnly = RenderWithMode(0f, new Vec3(0.05f, 0.15f, 0.10f), 1f);
                Vec4 constantFar = RenderWithMode(1f, new Vec3(0.05f, 0.15f, 0.10f), -1f);
                Vec4 skyColorFar = RenderWithMode(2f, Vec3.One, 1f);

                Assert.InRange(clampedOnly.X, 0.98f, 1.02f);
                // With DepthExtent=0.8m, MeanFreePath=250m, MaxFogDistance=5000m and GPU auto-exposure=2.0,
                // horizon sky must converge to pre-exposed ConstantColor (0.10, 0.30, 0.20) instead of staying at white (1,1,1).
                Assert.InRange(constantFar.X, 0.08f, 0.14f);
                Assert.InRange(constantFar.Y, 0.26f, 0.34f);
                Assert.InRange(constantFar.Z, 0.17f, 0.24f);
                // SkyColor mode must sample the bound sky cubemap (0.2, 0.6, 0.8).
                Assert.InRange(skyColorFar.X, 0.17f, 0.24f);
                Assert.InRange(skyColorFar.Y, 0.55f, 0.65f);
                Assert.InRange(skyColorFar.Z, 0.74f, 0.85f);

                device.DestroyTexture(skyCube);
                device.DestroyTexture(expTex);
                device.DestroyTexture(froxelTex);
                device.DestroyTexture(skyDepth);
                device.DestroyTexture(sceneColor);
                device.DestroyTexture(rt);
                device.DestroyGraphicsPipeline(applyPipe);
                device.DestroyBuffer(cbBuf);
                device.DestroySampler(linearSamp);
            }
        }
    }

    [Fact]
    public void SqliteSceneCache_RoundTripsHdrpVolumetricFogParameters()
    {
        var fogOverride = new Scene3DHdrpFogOverride(
            Enabled: true,
            ColorMode: 0,
            ColorLinear: new Vec3(0.005f, 0.008f, 0.006f),
            TintLinear: new Vec3(0.5f, 0.8f, 1.0f),
            MaxFogDistance: 5000f,
            MipFogMaxMip: 0.5f,
            MipFogNear: 0f,
            MipFogFar: 1000f,
            BaseHeight: 0f,
            MaximumHeight: 500f,
            MeanFreePath: 250f,
            EnableVolumetricFog: true)
        {
            AlbedoLinear = new Vec3(0.9f, 0.95f, 1.0f),
            Anisotropy = 0.35f,
            DepthExtent = 0.7f,
            SliceDistributionUniformity = 0.75f,
            GlobalLightProbeDimmer = 0.5f,
            FogControlMode = 0,
            ScreenResolutionPercentage = 12.5f,
            VolumeSliceCount = 64,
            VolumetricFogBudget = 0.166f,
            ResolutionDepthRatio = 0.5f,
            DirectionalLightsOnly = true
        };
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                null,
                [new Scene3DHdrpVolume(true, 10f, 1f, 0f, 0, Fog: fogOverride)])
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "HdrpVolFogCache",
            BoundsMin = new Vec3(-1f),
            BoundsMax = new Vec3(1f),
            FocusBoundsMin = new Vec3(-1f),
            FocusBoundsMax = new Vec3(1f),
            Items = [],
            SceneLights = [],
            Environment = env
        };

        byte[] blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var restored = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "hdrp_fog_roundtrip");

        Assert.NotNull(restored?.Environment?.HdrpVolumes);
        var restoredFog = Assert.Single(restored!.Environment!.HdrpVolumes!.Volumes).Fog;
        Assert.NotNull(restoredFog);
        Assert.Equal(fogOverride.MeanFreePath, restoredFog!.MeanFreePath);
        Assert.Equal(fogOverride.DepthExtent, restoredFog.DepthExtent);
        Assert.Equal(fogOverride.AlbedoLinear, restoredFog.AlbedoLinear);
        Assert.Equal(fogOverride.Anisotropy, restoredFog.Anisotropy);
        Assert.Equal(fogOverride.SliceDistributionUniformity, restoredFog.SliceDistributionUniformity);
        Assert.Equal(fogOverride.GlobalLightProbeDimmer, restoredFog.GlobalLightProbeDimmer);
        Assert.Equal(fogOverride.FogControlMode, restoredFog.FogControlMode);
        Assert.Equal(fogOverride.ScreenResolutionPercentage, restoredFog.ScreenResolutionPercentage);
        Assert.Equal(fogOverride.VolumeSliceCount, restoredFog.VolumeSliceCount);
        Assert.Equal(fogOverride.VolumetricFogBudget, restoredFog.VolumetricFogBudget);
        Assert.Equal(fogOverride.ResolutionDepthRatio, restoredFog.ResolutionDepthRatio);
        Assert.Equal(fogOverride.DirectionalLightsOnly, restoredFog.DirectionalLightsOnly);
    }
}
