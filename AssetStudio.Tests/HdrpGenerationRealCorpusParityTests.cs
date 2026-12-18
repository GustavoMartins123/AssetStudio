#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class HdrpGenerationRealCorpusParityTests
{
    // =========================================================================
    // 1. Full HDRP Generation Mapping & Structured Stride Detection
    // =========================================================================

    [Theory]
    [InlineData(new[] { 2019, 2, 9, 1 }, 7, 6, 9)]
    [InlineData(new[] { 2019, 3, 15, 1 }, 7, 7, 0)]
    [InlineData(new[] { 2019, 4, 41, 2 }, 7, 7, 7)]
    [InlineData(new[] { 2020, 1, 17, 1 }, 8, 8, 0)]
    [InlineData(new[] { 2020, 2, 7, 1 }, 10, 10, 0)]
    [InlineData(new[] { 2020, 3, 48, 1 }, 10, 10, 0)]
    [InlineData(new[] { 2021, 2, 19, 1 }, 12, 12, 0)]
    [InlineData(new[] { 2021, 3, 45, 2 }, 12, 12, 1)]
    [InlineData(new[] { 2022, 1, 23, 1 }, 13, 13, 0)]
    [InlineData(new[] { 2022, 2, 21, 1 }, 14, 14, 0)]
    [InlineData(new[] { 2022, 3, 62, 3 }, 14, 14, 0)]
    [InlineData(new[] { 2023, 2, 20, 1 }, 14, 15, 0)]
    [InlineData(new[] { 6000, 0, 85, 2 }, 17, 17, 0)]
    [InlineData(new[] { 6000, 1, 12, 1 }, 17, 17, 1)]
    [InlineData(new[] { 6000, 2, 5, 1 }, 17, 17, 2)]
    [InlineData(new[] { 6000, 3, 18, 1 }, 17, 17, 3)]
    [InlineData(new[] { 6000, 5, 10, 1 }, 17, 17, 5)]
    [InlineData(new[] { 7000, 0, 0, 22 }, 17, 18, 0)]
    public void HdrpGenerationDetection_CoversAllGenerationsIncludingHdrp10_13_17_3_And_17_5(
        int[] unityVersion,
        int expectedProviderGen,
        int expectedDetailedMajor,
        int expectedDetailedMinor)
    {
        Assert.Equal(expectedProviderGen, HdrpRenderPipelineProvider.DetectGenerationFromUnityVersion(unityVersion));
        Assert.Equal((expectedDetailedMajor, expectedDetailedMinor), HdrpRenderPipelineProvider.DetectDetailedGenerationFromUnityVersion(unityVersion));
    }

    [Fact]
    public void HdrpStructuredStrideDetection_DistinguishesAllPackedBufferLayouts()
    {
        Assert.Equal(10, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(
            HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp10,
            HdrpRenderPipelineProvider.EnvLightDataStrideHdrp10,
            HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp10,
            HdrpRenderPipelineProvider.HdShadowDataStrideHdrp10));
        Assert.Equal(12, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(
            HdrpRenderPipelineProvider.DirectionalLightDataStride,
            HdrpRenderPipelineProvider.EnvLightDataStride,
            HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp12,
            HdrpRenderPipelineProvider.HdShadowDataStride));
        Assert.Equal(14, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(
            HdrpRenderPipelineProvider.DirectionalLightDataStride,
            HdrpRenderPipelineProvider.EnvLightDataStride,
            HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14,
            HdrpRenderPipelineProvider.HdShadowDataStride));
        Assert.Equal(17, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(
            HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17,
            HdrpRenderPipelineProvider.EnvLightDataStride,
            HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14,
            HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17));
    }

    // =========================================================================
    // 2. Stripped Binary HDRenderPipelineAsset Across Every Generation (7/8, 9, 10, 12, 13, 14, 17.0, 17.3, 17.5)
    // =========================================================================

    [Fact]
    public void StrippedHdrp7And8FullLayout_Decodes96BitFrameSettingsAndCapabilities()
    {
        ulong d1 = (1UL << 0) | (1UL << 12) | (1UL << 20) | (1UL << 30) | (1UL << 34) | (1UL << 40) | (1UL << 50);
        uint d2Low = 0xFFFFFFFFu; // 96-bit FrameSettings does not expose DecalLayers (bit 96)

        byte[] body = BuildBytes(w =>
        {
            w.Write(6); // m_Version (HDRP 7/8)
            w.Write(new byte[3 * 172]); // 3x obsolete frame settings
            WritePPtr(w, 0, 10); // resources
            WritePPtr(w, 0, 11); // rayTracingResources
            WritePPtr(w, 0, 404); // defaultVolumeProfile
            w.Write(d1);
            w.Write(d2Low);
            w.Write(new byte[32 + 2 * 44 + 8 * 4]);
            for (int i = 0; i < 8; i++) WriteAlignedString(w, $"Light Layer {i}");
            // Full HDRP 7/8 RenderPipelineSettings: 10 ints + lightLayers, decals, decalLayers + 31 ints + scalable shadow res + 6 ints + decalSettings
            w.Write(new byte[10 * 4]);
            w.Write(1); // supportLightLayers
            w.Write(1); // supportDecals
            w.Write(1); // supportDecalLayers
            w.Write(new byte[31 * 4]);
            WriteScalableIntSetting(w, 512, 1024, 2048, 4096);
            WriteScalableIntSetting(w, 256, 512, 1024, 2048);
            WriteEmptyScalable(w);
            w.Write(new byte[6 * 4]);
            w.Write(650); // drawDistance
            w.Write(2048); w.Write(2048);
            w.Write(1); // perChannelMask -> 4RT
        });

        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(body, [2019, 4, 41], out var settings, out var fs));
        Assert.Equal(7, settings.Generation);
        Assert.Equal(404L, settings.DefaultVolumeProfile.PathId);
        Assert.True(settings.SupportLightLayers);
        Assert.True(settings.SupportDecals);
        Assert.True(settings.SupportDecalLayers);
        Assert.True(settings.DecalPerChannelMask);
        Assert.Equal(650f, settings.DecalDrawDistance);
        Assert.Equal(4096, settings.DirectionalShadowRes3);
        Assert.Equal(4, settings.ToFrameSettings().DecalBufferCount);

        Assert.NotNull(fs);
        Assert.Equal(96, fs!.Value.BitWidth);
        Assert.True(fs.Value.ShadowMaps && fs.Value.Decals && fs.Value.LightLayers && fs.Value.Ssr && fs.Value.Ssao && fs.Value.PostProcess);
        Assert.False(fs.Value.DecalLayers);
    }

    [Fact]
    public void StrippedHdrp9FullLayout_Decodes128BitFrameSettingsAndLensAttenuation()
    {
        ulong d1 = (1UL << 12) | (1UL << 30) | (1UL << 34);
        ulong d2 = 1UL << (96 - 64);

        byte[] body = BuildBytes(w =>
        {
            w.Write(8); // HDRP 9 version
            w.Write(new byte[3 * 172]);
            WritePPtr(w, 0, 1);
            WritePPtr(w, 0, 2);
            WritePPtr(w, 0, 909); // defaultVolumeProfile
            w.Write(1); // lensAttenuation = Perfect
            WritePPtr(w, 0, 0); // defaultLookDevProfile
            w.Write(d1);
            w.Write(d2);
            w.Write(new byte[44 + 2 * 60]);
            WriteFullHdrp10RenderPipelineSettings(w, lightLayers: true, decals: true, decalLayers: true, drawDistance: 720, perChannelMask: true);
        });

        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(body, [2019, 4, 41], out var settings, out var fs));
        Assert.Equal(9, settings.Generation);
        Assert.Equal(1, settings.LensAttenuationMode);
        Assert.Equal(909L, settings.DefaultVolumeProfile.PathId);
        Assert.True(settings.SupportDecalLayers);
        Assert.Equal(720f, settings.DecalDrawDistance);
        Assert.Equal(4, settings.ToFrameSettings().DecalBufferCount);
        Assert.NotNull(fs);
        Assert.Equal(128, fs!.Value.BitWidth);
        Assert.True(fs.Value.DecalLayers);
    }

    [Fact]
    public void StrippedHdrp10FullUnity2020_3Layout_DecodesVolumeRefLensAttenShadowResAndFrameSettings()
    {
        ulong d1 = (1UL << 0) | (1UL << 12) | (1UL << 23) | (1UL << 27) | (1UL << 30) | (1UL << 34) | (1UL << 40) | (1UL << 50);
        ulong d2 = 1UL << (96 - 64);

        byte[] body = BuildBytes(w =>
        {
            WritePPtr(w, 0, 10); // m_RenderPipelineResources
            WritePPtr(w, 0, 11); // m_RenderPipelineRayTracingResources
            WritePPtr(w, 0, 1010); // m_DefaultVolumeProfile
            w.Write(1); // m_LensAttenuation = Perfect
            w.Write(1); // m_UseRenderGraph
            WritePPtr(w, 0, 0); // m_DefaultLookDevProfile
            w.Write(d1);
            w.Write(d2);
            w.Write(new byte[44 + 60 + 60]);
            WriteFullHdrp10RenderPipelineSettings(w, lightLayers: true, decals: true, decalLayers: true, drawDistance: 875, perChannelMask: true);
        });

        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(body, [2020, 3, 48, 1], out var settings, out var fs));
        Assert.Equal(10, settings.Generation);
        Assert.Equal(0, settings.MinorGeneration);
        Assert.Equal(1010L, settings.DefaultVolumeProfile.PathId);
        Assert.Equal(1, settings.LensAttenuationMode);
        Assert.True(settings.SupportLightLayers);
        Assert.True(settings.SupportDecals);
        Assert.True(settings.SupportDecalLayers);
        Assert.True(settings.DecalPerChannelMask);
        Assert.Equal(875f, settings.DecalDrawDistance);
        Assert.Equal(512, settings.DirectionalShadowRes0);
        Assert.Equal(4096, settings.DirectionalShadowRes3);
        Assert.Equal(2048, settings.PunctualShadowRes3);

        var frameSettings = settings.ToFrameSettings();
        Assert.Equal(10, frameSettings.HdrpGeneration);
        Assert.Equal(4, frameSettings.DecalBufferCount);
        Assert.Equal(875f, frameSettings.DecalDrawDistance);

        Assert.NotNull(fs);
        Assert.Equal(128, fs!.Value.BitWidth);
        Assert.True(fs.Value.ShadowMaps && fs.Value.Decals && fs.Value.DecalLayers && fs.Value.SubsurfaceScattering && fs.Value.Volumetrics);

        // Fail-closed check: corrupt a boolean flag byte in RenderPipelineSettings (offset 236)
        byte[] malformed = (byte[])body.Clone();
        malformed[236] = 7;
        Assert.False(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(malformed, [2020, 3, 48, 1], out _, out _));
    }

    [Fact]
    public void StrippedHdrp10SerializedUnity2020_3MigrationHeaderLayout_DecodesStrings19IntLightLoopAndFrameSettings()
    {
        // Matches real Unity 2020.3.48f1 (HDRP 10.10.1) serialized layout:
        // m_Version=18, 3x172B ObsoleteFrameSettings, 3x PPtr, m_LensAttenuation, m_UseRenderGraph,
        // 3x56B FrameSettings, 8 lightLayerName strings, planarReflectionResolution, 8 decalLayerName strings,
        // 9+2+19+11 ints (pointCookieSize compiled out on Unity 2020.1+), scalable shadow res, 6 ints, GlobalDecalSettings.
        ulong d1 = 72198262773251917UL;
        ulong d2 = 13763000468760363032UL;

        byte[] body = BuildBytes(w =>
        {
            w.Write(18); // m_Version = VirtualTexturing
            w.Write(new byte[3 * 172]); // 3x ObsoleteFrameSettings
            WritePPtr(w, 0, 10); // m_RenderPipelineResources
            WritePPtr(w, 0, 11); // m_RenderPipelineRayTracingResources
            WritePPtr(w, 0, 2020); // m_DefaultVolumeProfile
            w.Write(1); // m_LensAttenuation
            w.Write(0); // m_UseRenderGraph
            w.Write(d1);
            w.Write(d2);
            w.Write(new byte[40 + 56 + 56]); // remainder of 56B camera FrameSettings + 2x 56B reflection FrameSettings

            // m_RenderPipelineSettings
            w.Write(1); // supportShadowMask
            w.Write(1); // supportSSR
            w.Write(0); // supportSSRTransparent
            w.Write(1); // supportSSAO
            w.Write(0); // supportSSGI
            w.Write(1); // supportSubsurfaceScattering
            WriteScalableIntSetting(w, 20, 40, 80, 120); // sssSampleBudget
            w.Write(1); // supportVolumetrics
            w.Write(1); // supportLightLayers
            for (int i = 0; i < 8; i++) WriteAlignedString(w, $"Light Layer {i}");
            w.Write(1); w.Write(0); w.Write(0); w.Write(0); // distortion..transparentDepthPostpass
            w.Write(90); // colorBufferFormat
            w.Write(1);  // supportCustomPass
            w.Write(90); // customBufferFormat
            w.Write(2);  // supportedLitShaderMode = Both
            WriteScalableIntSetting(w, 256, 512, 1024, 2048); // planarReflectionResolution
            w.Write(1); // supportDecals
            w.Write(1); // supportDecalLayers
            for (int i = 0; i < 8; i++) WriteAlignedString(w, $"Decal Layer {i}");
            w.Write(new byte[(9 + 2 + 12) * 4]); // msaa..supportedRayTracingMode + probeVolume(2) + lightLoop pre-max(12)
            w.Write(16);  // maxDirectionalLightsOnScreen
            w.Write(512); // maxPunctualLightsOnScreen
            w.Write(64);  // maxAreaLightsOnScreen
            w.Write(new byte[4 * 4]); // remaining 4 GlobalLightLoopSettings ints (total 19 ints)
            w.Write(new byte[11 * 4]); // hdShadowInitParams before shadowResolutionDirectional
            WriteScalableIntSetting(w, 512, 1024, 2048, 4096);
            WriteScalableIntSetting(w, 128, 256, 512, 1024);
            WriteEmptyScalable(w); // shadowResolutionArea
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(750); // decalSettings.drawDistance
            w.Write(2048); w.Write(2048);
            w.Write(1); // decalSettings.perChannelMask
        });

        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(body, [2020, 3, 48, 1], out var settings, out var fs));
        Assert.Equal(10, settings.Generation);
        Assert.Equal(2020L, settings.DefaultVolumeProfile.PathId);
        Assert.Equal(1, settings.LensAttenuationMode);
        Assert.True(settings.SupportShadowMask && settings.SupportSsr && settings.SupportSsao && settings.SupportSubsurfaceScattering);
        Assert.True(settings.SupportVolumetrics && settings.SupportLightLayers && settings.SupportDecals && settings.SupportDecalLayers);
        Assert.True(settings.DecalPerChannelMask);
        Assert.Equal(750f, settings.DecalDrawDistance);
        Assert.Equal(16, settings.MaxDirectionalLights);
        Assert.Equal(512, settings.MaxPunctualLights);
        Assert.Equal(64, settings.MaxAreaLights);
        Assert.Equal(512, settings.DirectionalShadowRes0);
        Assert.Equal(4096, settings.DirectionalShadowRes3);
        Assert.Equal(128, settings.PunctualShadowRes0);
        Assert.Equal(1024, settings.PunctualShadowRes3);
        Assert.NotNull(fs);
        Assert.Equal(d1, fs!.Value.Data1);
        Assert.Equal(d2, fs.Value.Data2);
    }

    [Theory]
    [InlineData(2021, 3, 45, 12, false, false, 780)]
    [InlineData(2022, 1, 23, 13, true,  true,  1000)]
    [InlineData(2022, 3, 39, 14, true,  false, 1250)]
    public void StrippedHdrp12_13_And_14FullLayouts_DecodeAccuratelyAndFailClosedOnMalformedBytes(
        int major,
        int minor,
        int patch,
        int expectedGen,
        bool surfaceGradient,
        bool highPrecisionNormal,
        int drawDistance)
    {
        byte[] body = BuildHdrp12To14Body(expectedGen, lightLayers: true, decals: true, decalLayers: true,
            surfaceGradient, highPrecisionNormal, drawDistance, perChannelMask: true);

        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(body, [major, minor, patch, 1], out var settings, out var fs));
        Assert.Null(fs); // HDRP 12-14 store camera FrameSettings on HDRenderPipelineGlobalSettings
        Assert.Equal(expectedGen, settings.Generation);
        Assert.True(settings.SupportLightLayers);
        Assert.True(settings.SupportDecals);
        Assert.True(settings.SupportDecalLayers);
        Assert.Equal(surfaceGradient, settings.SupportSurfaceGradient);
        Assert.Equal(surfaceGradient && highPrecisionNormal, settings.DecalNormalBufferHighPrecision);
        Assert.Equal(drawDistance, settings.DecalDrawDistance);
        Assert.Equal(4, settings.ToFrameSettings().DecalBufferCount);
        Assert.Equal(4096, settings.DirectionalShadowRes3);
        Assert.Equal(2048, settings.PunctualShadowRes3);

        // Malformed aligned bool (byte = 3) must fail closed
        byte[] bad = (byte[])body.Clone();
        bad[0] = 3;
        Assert.False(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(bad, [major, minor, patch, 1], out _, out _));
    }

    [Theory]
    [InlineData(6000, 0, 85, 0, 950)]
    [InlineData(6000, 3, 18, 3, 1200)]
    [InlineData(6000, 5, 10, 5, 1500)]
    public void StrippedHdrp17_0_17_3_And_17_5FullLayouts_AndGlobalFrameSettings_DecodeAccurately(
        int major,
        int minor,
        int patch,
        int expectedMinorGen,
        int drawDistance)
    {
        byte[] body = BuildHdrp17Body(expectedMinorGen, drawDistance);
        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(body, [major, minor, patch, 1], out var settings, out var fs));
        Assert.Null(fs);
        Assert.Equal(17, settings.Generation);
        Assert.Equal(expectedMinorGen, settings.MinorGeneration);
        Assert.True(settings.SupportLightLayers);
        Assert.True(settings.SupportDecals);
        Assert.True(settings.SupportDecalLayers);
        Assert.True(settings.SupportSurfaceGradient);
        Assert.True(settings.DecalNormalBufferHighPrecision);
        Assert.Equal(drawDistance, settings.DecalDrawDistance);
        Assert.Equal(4, settings.ToFrameSettings().DecalBufferCount);
        Assert.Equal(4096, settings.DirectionalShadowRes3);
        Assert.Equal(2048, settings.PunctualShadowRes3);

        // ManagedReferencesRegistry v2 RenderingPathFrameSettings in HDRenderPipelineGlobalSettings
        ulong d1 = (1UL << 12) | (1UL << 30) | (1UL << 40);
        ulong d2 = 1UL << (96 - 64);
        byte[] globalBody = BuildBytes(w =>
        {
            w.Write(2); // registry version
            w.Write(1); // refCount
            w.Write(42L); // rid
            WriteAlignedString(w, "RenderingPathFrameSettings");
            WriteAlignedString(w, "UnityEngine.Rendering.HighDefinition");
            WriteAlignedString(w, "Unity.RenderPipelines.HighDefinition.Runtime");
            w.Write(1); // m_Version
            w.Write(d1);
            w.Write(d2);
        });

        Assert.True(LegacySrpStrippedDecoders.TryDecodeHdrp17GlobalFrameSettings(globalBody, out ulong outD1, out ulong outD2));
        Assert.Equal(d1, outD1);
        Assert.Equal(d2, outD2);

        var decodedFrame = LegacySrpStrippedDecoders.DecodeFrameSettingsBits(outD1, outD2, 17, 128);
        Assert.True(decodedFrame.Decals && decodedFrame.LightLayers && decodedFrame.Ssr && decodedFrame.DecalLayers);
    }

    // =========================================================================
    // 3. FrameSettings Camera Override Mask & Capability Intersection
    // =========================================================================

    [Fact]
    public void HdrpFrameSettings_ForCamera_AppliesOverrideMaskIntersectsCapabilitiesAndRejectsProbeProfile()
    {
        var caps = new Scene3DHdrpFrameSettings(
            LightLayers: true,
            Decals: true,
            DecalBufferCount: 4,
            DecalSurfaceGradient: true,
            HighPrecisionDecalNormal: true,
            DecalLayers: true,
            DecalDrawDistance: 1000f,
            HdrpGeneration: 17);

        ulong defaultD1 = (1UL << 30) | (1UL << 12); // LightLayers + Decals enabled by default
        ulong defaultD2 = 1UL << (96 - 64);          // DecalLayers enabled by default
        var fs = new HdrpFrameSettings(caps, defaultD1, defaultD2);

        // Default camera inherits both
        var defaultCam = fs.ForCamera(null);
        Assert.True(defaultCam.LightLayers);
        Assert.True(defaultCam.Decals);
        Assert.True(defaultCam.DecalLayers);

        // Camera overrides Decals OFF -> DecalLayers also forced OFF!
        var cameraOverrideOff = new Dictionary<string, object>
        {
            ["defaultFrameSettings"] = 0,
            ["customRenderingSettings"] = true,
            ["renderingPathCustomFrameSettingsOverrideMask"] = new Dictionary<string, object>
            {
                ["mask"] = new Dictionary<string, object> { ["data1"] = 1UL << 12, ["data2"] = 0UL }
            },
            ["m_RenderingPathCustomFrameSettings"] = new Dictionary<string, object>
            {
                ["bitDatas"] = new Dictionary<string, object> { ["data1"] = 0UL, ["data2"] = 0UL }
            }
        };
        var overridden = fs.ForCamera(cameraOverrideOff);
        Assert.True(overridden.LightLayers);
        Assert.False(overridden.Decals);
        Assert.False(overridden.DecalLayers);

        // Reflection probe default frame settings profile (!= 0) fails closed
        var probeCamera = new Dictionary<string, object> { ["defaultFrameSettings"] = 1 };
        Assert.Throws<NotSupportedException>(() => fs.ForCamera(probeCamera));
    }

    // =========================================================================
    // 4. Volume Stack Evaluation, Extended Post-FX & TypeTree Component Parity
    // =========================================================================

    [Fact]
    public void HdrpVolumeStackAndExtendedPostFx_PriorityBlendingExposureFogAndColorGradingParity()
    {
        var defaultProfile = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: float.NegativeInfinity, Weight: 1f, BlendDistance: 0f, Layer: 0, Colliders: null,
            VisualEnvironment: new(Scene3DHdrpSkyType.PhysicallyBased, Scene3DHdrpSkyAmbientMode.Dynamic),
            Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 10f, Compensation: 0f),
            Tonemapping: new(Scene3DHdrpTonemappingMode.Neutral),
            ColorAdjustments: new(PostExposure: 0f, Contrast: 5f, ColorFilter: NumericsVector3.One, HueShift: 0f, Saturation: 0f),
            Fog: new(Enabled: true, ColorMode: 0, ColorLinear: new NumericsVector3(0.4f, 0.5f, 0.6f), MaxFogDistance: 1200f, MeanFreePath: 150f, EnableVolumetricFog: true),
            Bloom: new(Threshold: 1f, Intensity: 0.25f, Scatter: 0.6f),
            Vignette: new(Intensity: 0.2f, Smoothness: 0.4f));

        var localBox = new Scene3DVolumeCollider(new NumericsVector3(20f, 0f, 0f), NumericsQuaternion.Identity, new NumericsVector3(2f, 2f, 2f), 0f);
        var highPriorityLocal = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 10f, Weight: 1f, BlendDistance: 4f, Layer: 2, Colliders: [localBox],
            Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 14f, Compensation: 1f),
            Tonemapping: new(Scene3DHdrpTonemappingMode.Aces),
            Bloom: new(Intensity: 0.75f));

        var stack = new Scene3DHdrpVolumeStack(defaultProfile, [highPriorityLocal], LensAttenuationMode: 1, DefaultVolumeLayerMask: 0xFFFFFFFFu);

        // Anchor 2m outside box face (box X=[18..22], anchor=24 -> dist=2, blend=4 -> t=0.5)
        var evaluated = HdrpVolumeSettings.Evaluate(stack, new NumericsVector3(24f, 0f, 0f), volumeLayerMask: 1u << 2);
        Assert.Equal(Scene3DHdrpSkyType.PhysicallyBased, evaluated.SkyType);
        Assert.Equal(HdrpVolumeSettings.PerfectLensAttenuation, evaluated.Exposure.LensAttenuation);
        // FixedExposure lerp(10, 14, 0.5) = 12; Compensation lerp(0, 1, 0.5) = 0.5 => EffectiveEv100 = 11.5
        Assert.InRange(evaluated.Exposure.EffectiveEv100, 11.49f, 11.51f);
        Assert.Equal(Scene3DHdrpTonemappingMode.Aces, evaluated.TonemappingMode);
        Assert.InRange(evaluated.Bloom.Intensity, 0.49f, 0.51f);

        // Volumetric fog shader params & advanced post-fx fallback
        var fogParams = HdrpRenderPipelineProvider.ComputeHdrpFogShaderParams(evaluated.Fog, fogEnabled: true, eyeY: 2f);
        Assert.True(fogParams.Enabled);
        Assert.InRange(fogParams.HeightFogBaseExtinction, 1f / 150f - 1e-4f, 1f / 150f + 1e-4f);
        var advFx = HdrpVolumeSettings.EvaluateAdvancedPostFx(null, NumericsVector3.Zero, null, evaluated.Fog, hasHdrpFog: true);
        Assert.True(advFx.HasVolumetricFog);

        // Layer mask excluding layer 2 ignores local volume cleanly
        var maskedOut = HdrpVolumeSettings.Evaluate(stack, new NumericsVector3(20f, 0f, 0f), volumeLayerMask: 1u << 0);
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, maskedOut.TonemappingMode);
        Assert.InRange(maskedOut.Bloom.Intensity, 0.24f, 0.26f);

        // TypeTree VolumeComponent decoding parity
        var ttFields = new Dictionary<string, object>
        {
            ["active"] = true,
            ["m_DisplayName"] = "ColorAdjustments",
            ["postExposure"] = new Dictionary<string, object> { ["m_OverrideState"] = true, ["m_Value"] = 1.25f },
            ["contrast"] = new Dictionary<string, object> { ["m_OverrideState"] = true, ["m_Value"] = 15f },
            ["saturation"] = new Dictionary<string, object> { ["m_OverrideState"] = false, ["m_Value"] = -50f },
            ["colorFilter"] = new Dictionary<string, object>
            {
                ["m_OverrideState"] = true,
                ["m_Value"] = new Dictionary<string, object> { ["r"] = 1f, ["g"] = 0.9f, ["b"] = 0.8f, ["a"] = 1f }
            }
        };
        var decodedComp = LegacySrpStrippedDecoders.DecodeVolumeComponent("ColorAdjustments", ttFields);
        Assert.True(decodedComp.Active);
        Assert.Equal(1.25f, decodedComp.FloatParams["postExposure"]);
        Assert.Equal(15f, decodedComp.FloatParams["contrast"]);
        Assert.False(decodedComp.FloatParams.ContainsKey("saturation")); // m_OverrideState = false ignored
        Assert.Equal(0.8f, decodedComp.VectorParams["colorFilter"].Z);
    }

    // =========================================================================
    // 5. CustomPassVolume: TypeTree Inline, [SerializeReference] RefIds & Stripped Binary
    // =========================================================================

    [Fact]
    public void CustomPassVolume_SerializeReferenceTypeTreeAndStrippedBinary_DecodeOrderAndDiagnoseInputs()
    {
        // A. TypeTree [SerializeReference] format (rid list + references.RefIds)
        var serializeRefVolume = new Dictionary<string, object>
        {
            ["m_Enabled"] = true,
            ["injectionPoint"] = (int)HdrpCustomPassInjectionPoint.BeforePostProcess,
            ["customPasses"] = new List<object>
            {
                new Dictionary<string, object> { ["rid"] = -2L }, // null slot skipped
                new Dictionary<string, object> { ["rid"] = 1001L },
                new Dictionary<string, object> { ["rid"] = 1002L }
            },
            ["references"] = new Dictionary<string, object>
            {
                ["RefIds"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["rid"] = 1001L,
                        ["type"] = new Dictionary<string, object> { ["class"] = "FullScreenCustomPass" },
                        ["data"] = new Dictionary<string, object>
                        {
                            ["m_Name"] = "OutlineComposite",
                            ["enabled"] = true,
                            ["targetColorBuffer"] = 1,
                            ["targetDepthBuffer"] = 0,
                            ["clearFlags"] = (int)SrpCustomPassClearFlags.Color,
                            ["fullscreenPassMaterial"] = new Dictionary<string, object> { ["m_FileID"] = 0, ["m_PathID"] = 555L },
                            ["globalTextureInputs"] = new List<object> { "_CameraDepthTexture", "_CustomOutlineRTHandle", "_SerializedMask" }
                        }
                    },
                    new Dictionary<string, object>
                    {
                        ["rid"] = 1002L,
                        ["type"] = new Dictionary<string, object> { ["class"] = "DrawRenderersCustomPass" },
                        ["data"] = new Dictionary<string, object>
                        {
                            ["m_Name"] = "CharacterMaskPass",
                            ["enabled"] = false,
                            ["targetColorBuffer"] = 0,
                            ["targetDepthBuffer"] = 2,
                            ["clearFlags"] = (int)SrpCustomPassClearFlags.None
                        }
                    }
                }
            }
        };

        var available = new HashSet<string>(StringComparer.Ordinal) { "_SerializedMask" };
        var refPasses = SrpCustomPassReader.ReadHdrpCustomPassVolume(serializeRefVolume, 0, available);
        Assert.Equal(2, refPasses.Count);
        Assert.Equal("OutlineComposite", refPasses[0].Name);
        Assert.Equal("FullScreenCustomPass", refPasses[0].ScriptClassName);
        Assert.True(refPasses[0].Enabled);
        Assert.Equal("Custom", refPasses[0].TargetBinding.ColorTarget);
        Assert.Equal(555L, refPasses[0].OverrideMaterial.PathId);
        Assert.Equal(2, refPasses[0].MissingInputDiagnostics.Count);
        Assert.Contains(refPasses[0].MissingInputDiagnostics, d => d.InputName == "_CameraDepthTexture" && d.InputKind == "CameraRuntimeBuffer");
        Assert.Contains(refPasses[0].MissingInputDiagnostics, d => d.InputName == "_CustomOutlineRTHandle" && d.InputKind == "CustomRuntimeInput");
        Assert.Equal("CharacterMaskPass", refPasses[1].Name);
        Assert.False(refPasses[1].Enabled);

        // B. Stripped IL2CPP binary CustomPassVolume (matching real HDRP 14 ManagedReferencesRegistry v2 layout)
        byte[] strippedVolume = BuildBytes(w =>
        {
            w.Write(1); // isGlobal = true
            w.Write(0f); // fadeRadius
            w.Write(-5f); // priority
            w.Write(2); // customPasses.Count
            w.Write(-2L); // null slot
            w.Write(9876543210123L); // active pass rid
            w.Write((int)HdrpCustomPassInjectionPoint.AfterOpaqueDepthAndNormal);
            WritePPtr(w, 0, 0); // targetCamera
            w.Write(0); // useTargetCamera
            w.Write(2); // ManagedReferencesRegistry version 2
            w.Write(1); // RefIds.Count
            w.Write(9876543210123L);
            WriteAlignedString(w, "EdgeOutlineCustomPass");
            WriteAlignedString(w, "CustomRendering");
            WriteAlignedString(w, "CustomRendering.Runtime");
            WriteAlignedString(w, "Edge Outline Pass"); // m_Name
            w.Write(1); // enabled
            w.Write(1); // targetColorBuffer = Custom
            w.Write(0); // targetDepthBuffer = Camera
            w.Write((int)(SrpCustomPassClearFlags.Color | SrpCustomPassClearFlags.Depth));
        });

        Assert.True(SrpCustomPassReader.TryReadHdrpCustomPassVolume(strippedVolume, 10, out var binaryPasses));
        var binPass = Assert.Single(binaryPasses);
        Assert.Equal("Edge Outline Pass", binPass.Name);
        Assert.Equal("EdgeOutlineCustomPass", binPass.ScriptClassName);
        Assert.Equal("AfterOpaqueDepthAndNormal", binPass.InjectionPointName);
        Assert.True(binPass.Enabled);
        Assert.Equal("Custom", binPass.TargetBinding.ColorTarget);
        Assert.Equal("Camera", binPass.TargetBinding.DepthTarget);
        Assert.Equal(SrpCustomPassClearFlags.Color | SrpCustomPassClearFlags.Depth, binPass.ClearFlags);

        // Deterministic sort orders AfterOpaqueDepthAndNormal before BeforePostProcess
        var combined = SrpCustomPassReader.SortDeterministic([.. refPasses, .. binaryPasses]);
        Assert.Equal("Edge Outline Pass", combined[0].Name);
        Assert.Equal("OutlineComposite", combined[1].Name);
        Assert.Equal("CharacterMaskPass", combined[2].Name);
    }

    [Fact]
    public void CustomPassVolume_UnitySerializedInjectionEnumValuesAndManagedRefV1_DecodeAccurately()
    {
        // Verify real Unity HDRP CustomPassInjectionPoint serialized integer values
        Assert.Equal(0, (int)HdrpCustomPassInjectionPoint.BeforeRendering);
        Assert.Equal(1, (int)HdrpCustomPassInjectionPoint.BeforeTransparent);
        Assert.Equal(2, (int)HdrpCustomPassInjectionPoint.BeforePostProcess);
        Assert.Equal(3, (int)HdrpCustomPassInjectionPoint.AfterPostProcess);
        Assert.Equal(4, (int)HdrpCustomPassInjectionPoint.BeforePreRefraction);
        Assert.Equal(5, (int)HdrpCustomPassInjectionPoint.AfterOpaqueDepthAndNormal);
        Assert.Equal(6, (int)HdrpCustomPassInjectionPoint.AfterOpaqueAndSky);
        Assert.Equal(7, (int)HdrpCustomPassInjectionPoint.AfterOpaqueColor);

        // A. ManagedReferencesRegistry v1 TypeTree layout (Unity 2020.3 / HDRP 10: "id" + "00000000" keyed entries)
        var v1TypeTree = new Dictionary<string, object>
        {
            ["m_Enabled"] = true,
            ["injectionPoint"] = 2, // BeforePostProcess
            ["customPasses"] = new List<object>
            {
                new Dictionary<string, object> { ["id"] = 0 },
                new Dictionary<string, object> { ["id"] = 1 }
            },
            ["references"] = new Dictionary<string, object>
            {
                ["version"] = 1,
                ["00000000"] = new Dictionary<string, object>
                {
                    ["type"] = new Dictionary<string, object> { ["class"] = "FullScreenCustomPass" },
                    ["data"] = new Dictionary<string, object>
                    {
                        ["m_Name"] = "ValidationFullscreenPass",
                        ["enabled"] = true,
                        ["targetColorBuffer"] = 0,
                        ["targetDepthBuffer"] = 0,
                        ["clearFlags"] = (int)SrpCustomPassClearFlags.Color
                    }
                },
                ["00000001"] = new Dictionary<string, object>
                {
                    ["type"] = new Dictionary<string, object> { ["class"] = "DrawRenderersCustomPass" },
                    ["data"] = new Dictionary<string, object>
                    {
                        ["m_Name"] = "ValidationDrawRenderersPass",
                        ["enabled"] = false,
                        ["targetColorBuffer"] = 1,
                        ["targetDepthBuffer"] = 2,
                        ["clearFlags"] = (int)SrpCustomPassClearFlags.None
                    }
                }
            }
        };

        var v1TtPasses = SrpCustomPassReader.ReadHdrpCustomPassVolume(v1TypeTree, 0);
        Assert.Equal(2, v1TtPasses.Count);
        Assert.Equal("BeforePostProcess", v1TtPasses[0].InjectionPointName);
        Assert.Equal("ValidationFullscreenPass", v1TtPasses[0].Name);
        Assert.Equal("FullScreenCustomPass", v1TtPasses[0].ScriptClassName);
        Assert.True(v1TtPasses[0].Enabled);
        Assert.Equal(SrpCustomPassClearFlags.Color, v1TtPasses[0].ClearFlags);
        Assert.Equal("ValidationDrawRenderersPass", v1TtPasses[1].Name);
        Assert.Equal("DrawRenderersCustomPass", v1TtPasses[1].ScriptClassName);
        Assert.False(v1TtPasses[1].Enabled);
        Assert.Equal("Custom", v1TtPasses[1].TargetBinding.ColorTarget);
        Assert.Equal("None", v1TtPasses[1].TargetBinding.DepthTarget);

        // B. ManagedReferencesRegistry v1 stripped binary layout (Unity 2020.3 / HDRP 10)
        byte[] v1Binary = BuildBytes(w =>
        {
            w.Write(1); // isGlobal
            w.Write(0f); // fadeRadius
            w.Write(0f); // priority
            w.Write(2); // customPasses.Count
            w.Write(0); // id 0 (4B int32 in v1)
            w.Write(1); // id 1 (4B int32 in v1)
            w.Write(2); // injectionPoint = BeforePostProcess (no targetCamera/useTargetCamera in HDRP 10)
            w.Write(1); // ManagedReferencesRegistry version = 1
            // Entry 0
            WriteAlignedString(w, "FullScreenCustomPass");
            WriteAlignedString(w, "UnityEngine.Rendering.HighDefinition");
            WriteAlignedString(w, "Unity.RenderPipelines.HighDefinition.Runtime");
            WriteAlignedString(w, "ValidationFullscreenPass");
            w.Write(1); // enabled
            w.Write(0); // targetColorBuffer = Camera
            w.Write(0); // targetDepthBuffer = Camera
            w.Write((int)SrpCustomPassClearFlags.Color);
            // Entry 1
            WriteAlignedString(w, "DrawRenderersCustomPass");
            WriteAlignedString(w, "UnityEngine.Rendering.HighDefinition");
            WriteAlignedString(w, "Unity.RenderPipelines.HighDefinition.Runtime");
            WriteAlignedString(w, "ValidationDrawRenderersPass");
            w.Write(0); // enabled
            w.Write(1); // targetColorBuffer = Custom
            w.Write(2); // targetDepthBuffer = None
            w.Write((int)SrpCustomPassClearFlags.None);
            // Terminus sentinel
            WriteAlignedString(w, "Terminus");
            WriteAlignedString(w, "UnityEngine.DMAT");
            WriteAlignedString(w, "FAKE_ASM");
        });

        Assert.True(SrpCustomPassReader.TryReadHdrpCustomPassVolume(v1Binary, 0, out var v1BinPasses));
        Assert.Equal(2, v1BinPasses.Count);
        Assert.Equal("BeforePostProcess", v1BinPasses[0].InjectionPointName);
        Assert.Equal("ValidationFullscreenPass", v1BinPasses[0].Name);
        Assert.Equal("FullScreenCustomPass", v1BinPasses[0].ScriptClassName);
        Assert.True(v1BinPasses[0].Enabled);
        Assert.Equal("ValidationDrawRenderersPass", v1BinPasses[1].Name);
        Assert.False(v1BinPasses[1].Enabled);
        Assert.Equal("Custom", v1BinPasses[1].TargetBinding.ColorTarget);
        Assert.Equal("None", v1BinPasses[1].TargetBinding.DepthTarget);

        // C. Verify real HDRP frame execution sort order across all injection points
        var target = new SrpCustomPassTargetBinding("Camera", "Camera", false);
        SrpCustomPassDescriptor MakePass(string name, HdrpCustomPassInjectionPoint pt, int idx) =>
            new(RenderPipelineKind.Hdrp, name, "FullScreenCustomPass", true, (int)pt, pt.ToString(), idx,
                target, uint.MaxValue, uint.MaxValue, SrpCustomPassClearFlags.None, default, default, [], []);

        var unordered = new[]
        {
            MakePass("AfterPP", HdrpCustomPassInjectionPoint.AfterPostProcess, 0),
            MakePass("BeforeTrans", HdrpCustomPassInjectionPoint.BeforeTransparent, 1),
            MakePass("AfterOpaqueDN", HdrpCustomPassInjectionPoint.AfterOpaqueDepthAndNormal, 2),
            MakePass("BeforePP", HdrpCustomPassInjectionPoint.BeforePostProcess, 3),
            MakePass("BeforePreRefract", HdrpCustomPassInjectionPoint.BeforePreRefraction, 4)
        };
        var ordered = SrpCustomPassReader.SortDeterministic(unordered);
        Assert.Equal(["AfterOpaqueDN", "BeforePreRefract", "BeforeTrans", "BeforePP", "AfterPP"], ordered.Select(p => p.Name).ToArray());
    }

    [Fact]
    public void StrippedExtendedVolumeComponents_DecodeBothHdrp10MetadataAndHdrp17CompactLayouts()
    {
        // 1. DepthOfField: HDRP 17 compact (148B) & HDRP 10 metadata-bearing (172B)
        byte[] dof17 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); w.Write(1); // quality
            w.Write(1); w.Write(2); // focusMode = ManualRanges
            w.Write(1); w.Write(12.5f); // focusDistance
            w.Write(0); w.Write(0); // focusDistanceMode
            w.Write(1); w.Write(1.5f); // nearFocusStart
            w.Write(1); w.Write(4.0f); // nearFocusEnd
            w.Write(1); w.Write(10.0f); // farFocusStart
            w.Write(1); w.Write(45.0f); // farFocusEnd
            for (int i = 0; i < 10; i++) { w.Write(0); w.Write(0); } // remaining 10 8B params
        });
        Assert.Equal(148, dof17.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("DepthOfField", dof17, hasDisplayName: false, out var d17));
        Assert.Equal(2, d17.IntParams["focusMode"]);
        Assert.Equal(12.5f, d17.FloatParams["focusDistance"]);
        Assert.Equal(1.5f, d17.FloatParams["nearFocusStart"]);
        Assert.Equal(45.0f, d17.FloatParams["farFocusEnd"]);

        byte[] dof10 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            w.Write(0); w.Write(1); // quality
            w.Write(1); w.Write(2); // focusMode
            w.Write(1); w.Write(12.5f); w.Write(0.1f); // focusDistance (MinFloat)
            w.Write(1); w.Write(1.5f); w.Write(0f);    // nearFocusStart
            w.Write(1); w.Write(4.0f); w.Write(0f);    // nearFocusEnd
            w.Write(1); w.Write(10.0f); w.Write(0f);   // farFocusStart
            w.Write(1); w.Write(45.0f); w.Write(0f);   // farFocusEnd
            for (int i = 0; i < 4; i++) { w.Write(0); w.Write(0); w.Write(0); w.Write(0); } // 4x ClampedInt/Float
            for (int i = 0; i < 3; i++) { w.Write(0); w.Write(0); } // hqFilter, res, pbr
        });
        Assert.Equal(172, dof10.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("DepthOfField", dof10, hasDisplayName: false, out var d10));
        Assert.Equal(2, d10.IntParams["focusMode"]);
        Assert.Equal(12.5f, d10.FloatParams["focusDistance"]);
        Assert.Equal(45.0f, d10.FloatParams["farFocusEnd"]);

        // 2. MotionBlur (HDRP 17 92B & HDRP 10 152B)
        byte[] mb17 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); w.Write(1); // quality
            w.Write(1); w.Write(0.4f); // intensity
            w.Write(1); w.Write(150f); // maximumVelocity
            w.Write(1); w.Write(3f);   // minimumVelocity
            for (int i = 0; i < 7; i++) { w.Write(0); w.Write(0); }
        });
        Assert.Equal(92, mb17.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("MotionBlur", mb17, hasDisplayName: false, out var m17));
        Assert.Equal(0.4f, m17.FloatParams["intensity"]);
        Assert.Equal(150f, m17.FloatParams["maximumVelocity"]);
        Assert.Equal(3f, m17.FloatParams["minimumVelocity"]);

        // 3. ChromaticAberration (44B / 64B), FilmGrain (44B / 64B), LensDistortion (48B / 84B), SplitToning (52B / 88B)
        byte[] ca17 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); w.Write(1); // quality
            w.Write(0); WritePPtr(w, 0, 0); // spectralLut
            w.Write(1); w.Write(0.25f); // intensity
            w.Write(0); w.Write(8); // m_MaxSamples
        });
        Assert.Equal(44, ca17.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("ChromaticAberration", ca17, hasDisplayName: false, out var caDec));
        Assert.Equal(0.25f, caDec.FloatParams["intensity"]);

        byte[] fg17 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(1); w.Write(3); // type = Medium1
            w.Write(1); w.Write(0.3f); // intensity
            w.Write(1); w.Write(0.75f); // response
            w.Write(0); WritePPtr(w, 0, 0); // texture
        });
        Assert.Equal(44, fg17.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("FilmGrain", fg17, hasDisplayName: false, out var fgDec));
        Assert.Equal(3, fgDec.IntParams["type"]);
        Assert.Equal(0.3f, fgDec.FloatParams["intensity"]);
        Assert.Equal(0.75f, fgDec.FloatParams["response"]);

        byte[] ld17 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(1); w.Write(-0.2f); // intensity
            w.Write(1); w.Write(0.9f);  // xMultiplier
            w.Write(0); w.Write(1f);    // yMultiplier
            w.Write(0); w.Write(0.5f); w.Write(0.5f); // center
            w.Write(1); w.Write(0.95f); // scale
        });
        Assert.Equal(48, ld17.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("LensDistortion", ld17, hasDisplayName: false, out var ldDec));
        Assert.Equal(-0.2f, ldDec.FloatParams["intensity"]);
        Assert.Equal(0.9f, ldDec.FloatParams["xMultiplier"]);
        Assert.Equal(0.95f, ldDec.FloatParams["scale"]);

        byte[] st10 = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            w.Write(1); w.Write(0.2f); w.Write(0.3f); w.Write(0.6f); w.Write(1f); w.Write(0); w.Write(1); w.Write(1); // shadows Color8
            w.Write(1); w.Write(0.9f); w.Write(0.8f); w.Write(0.5f); w.Write(1f); w.Write(0); w.Write(1); w.Write(1); // highlights Color8
            w.Write(1); w.Write(15f); w.Write(-100f); w.Write(100f); // balance ClampedFloat
        });
        Assert.Equal(88, st10.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("SplitToning", st10, hasDisplayName: false, out var stDec));
        Assert.Equal(15f, stDec.FloatParams["balance"]);
        Assert.Equal(0.6f, stDec.VectorParams["shadows"].Z, precision: 3);

        // 4. ShadowsMidtonesHighlights HDRP 10 (116B) & LiftGammaGain HDRP 10 (68B) + fail-closed corrupted bool
        byte[] smh10 = BuildBytes(w =>
        {
            w.Write(1); w.Write(0); // active, m_AdvancedMode
            w.Write(1); w.Write(0.9f); w.Write(0.9f); w.Write(1f); w.Write(0f); // shadows
            w.Write(0); w.Write(1f); w.Write(1f); w.Write(1f); w.Write(0f);     // midtones
            w.Write(0); w.Write(1f); w.Write(1f); w.Write(1f); w.Write(0f);     // highlights
            w.Write(0); w.Write(0f); w.Write(0f);      // shadowsStart
            w.Write(1); w.Write(0.35f); w.Write(0f);   // shadowsEnd
            w.Write(1); w.Write(0.60f); w.Write(0f);   // highlightsStart
            w.Write(0); w.Write(1f); w.Write(0f);      // highlightsEnd
        });
        Assert.Equal(116, smh10.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("ShadowsMidtonesHighlights", smh10, hasDisplayName: false, out var smhDec));
        Assert.Equal(0.35f, smhDec.FloatParams["shadowsEnd"]);
        Assert.Equal(0.60f, smhDec.FloatParams["highlightsStart"]);
        Assert.Equal(0.9f, smhDec.VectorParams["shadows"].X, precision: 3);

        byte[] lgg10 = BuildBytes(w =>
        {
            w.Write(1); w.Write(0); // active, m_AdvancedMode
            w.Write(1); w.Write(0.95f); w.Write(1f); w.Write(1.02f); w.Write(0f);
            w.Write(0); w.Write(1f); w.Write(1f); w.Write(1f); w.Write(0f);
            w.Write(1); w.Write(1.08f); w.Write(1f); w.Write(0.96f); w.Write(0f);
        });
        Assert.Equal(68, lgg10.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("LiftGammaGain", lgg10, hasDisplayName: false, out var lggDec));
        Assert.Equal(0.95f, lggDec.VectorParams["lift"].X, precision: 3);
        Assert.Equal(1.08f, lggDec.VectorParams["gain"].X, precision: 3);

        // Malformed override flag byte must fail closed
        byte[] badSt = (byte[])st10.Clone();
        badSt[8] = 5;
        Assert.False(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("SplitToning", badSt, hasDisplayName: false, out _));
    }

    // =========================================================================
    // 6. Stripped URP Migration-Header Parity (2020.3 / 2021.3 / 2022.3 / 6000.0 / 6000.3)
    // =========================================================================

    [Theory]
    [InlineData(6,  5,  true,  false, 2, 1.0f)]  // URP 10 (2020.3): storeActionsOpt + supportsHdr
    [InlineData(9,  9,  true,  false, 1, 1.0f)]  // URP 12 (2021.3): storeActionsOpt + supportsHdr
    [InlineData(11, 11, false, true,  4, 1.0f)]  // URP 14 (2022.3): supportsHdr + hdrColorBufferPrecision
    [InlineData(12, 12, false, true,  1, 2.0f)]  // URP 17.0 (6000.0): supportsHdr + hdrColorBufferPrecision
    [InlineData(13, 13, false, true,  2, 1.0f)]  // URP 17.3 (6000.3): supportsHdr + hdrColorBufferPrecision
    public void StrippedUrpPipelineAssetWithMigrationHeader_DecodesAllUnityGenerationsAndFailsClosed(
        int assetVersion,
        int prevVersion,
        bool hasStoreActionsOpt,
        bool hasHdrPrecision,
        int expectedMsaa,
        float expectedRenderScale)
    {
        byte[] body = BuildBytes(w =>
        {
            w.Write(assetVersion);
            w.Write(prevVersion);
            w.Write(1); // m_RendererType = Custom
            WritePPtr(w, 0, 0); // obsolete m_RendererData
            w.Write(2); // m_RendererDataList.Count
            WritePPtr(w, 0, 1001);
            WritePPtr(w, 0, 1002);
            w.Write(0); // m_DefaultRendererIndex
            w.Write(1); // m_RequireDepthTexture
            w.Write(1); // m_RequireOpaqueTexture
            w.Write(1); // m_OpaqueDownsampling
            w.Write(1); // m_SupportsTerrainHoles
            if (hasStoreActionsOpt) w.Write(0);
            w.Write(1); // m_SupportsHDR
            if (hasHdrPrecision) w.Write(0);
            w.Write(expectedMsaa);
            w.Write(expectedRenderScale);
        });

        Assert.True(UrpRenderPipelineProvider.TryDecodeLegacyUrpPipeline(body, out var decoded));
        Assert.Equal(assetVersion, decoded.AssetVersion);
        Assert.Equal(2, decoded.Renderers.Count);
        Assert.Equal(1001L, decoded.Renderers[0].PathId);
        Assert.Equal(1002L, decoded.Renderers[1].PathId);
        Assert.True(decoded.RequireDepthTexture);
        Assert.True(decoded.RequireOpaqueTexture);
        Assert.True(decoded.SupportsHdr);
        Assert.Equal(expectedMsaa, decoded.MsaaSampleCount);
        Assert.Equal(expectedRenderScale, decoded.RenderScale, precision: 3);

        // Invalid MSAA (3) must fail closed
        byte[] bad = (byte[])body.Clone();
        int msaaOffset = bad.Length - 8;
        BitConverter.TryWriteBytes(bad.AsSpan(msaaOffset, 4), 3);
        Assert.False(UrpRenderPipelineProvider.TryDecodeLegacyUrpPipeline(bad, out _));
    }

    // =========================================================================
    // 7. Committed Real UnityFixtureCorpus Cross-Version Parity (2020.3, 6000.0, 6000.3, 6000.5, 7000.0)
    // =========================================================================

    [Theory]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4.41f2", 7, 7)]
    [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", "2020.3.48f1", 10, 0)]
    [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", "2021.3.45f2", 12, 1)]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", "2022.3.62f3", 14, 0)]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", "6000.0.85f2", 17, 0)]
    [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", "6000.3.18f1", 17, 3)]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", "6000.5.10f1", 17, 5)]
    [InlineData("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture", "7000.0.0a22", 18, 0)]
    public void CommittedUnityFixtureCorpus_CrossVersionLoadPipelineAndShaderInspection_SucceedsCleanly(
        string fixtureRelativePath,
        string expectedUnityVersion,
        int expectedHdrpMajor,
        int expectedHdrpMinor)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(fixtureRelativePath));

        var sf = Assert.Single(manager.assetsFileList);
        Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
        Assert.Equal((expectedHdrpMajor, expectedHdrpMinor), HdrpRenderPipelineProvider.DetectDetailedGenerationFromUnityVersion(sf.version));

        var shaders = sf.Objects.OfType<Shader>().ToArray();
        Assert.NotEmpty(shaders);
        foreach (var sh in shaders)
        {
            var reader = ShaderPreviewReader.Read(sh);
            Assert.NotEmpty(reader.SubShaders);
            Assert.Equal(RenderPipelineKind.BuiltIn, RenderPipelineDetector.Detect(reader));
        }

        var lights = new List<Scene3DLightInfo>();
        var camData = SceneCameraReader.Read([sf], resolveDiskPath: null, manager.TypeTreeStore, lights, CancellationToken.None);
        Assert.Null(camData.ShaderError);
        Assert.NotEmpty(sf.Objects.OfType<Mesh>());
        Assert.NotEmpty(sf.Objects.OfType<Texture2D>());
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static byte[] BuildBytes(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            write(bw);
        }
        return ms.ToArray();
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WriteEmptyScalable(BinaryWriter w)
    {
        w.Write(0);
        WriteAlignedString(w, string.Empty);
    }

    private static void WriteScalableIntSetting(BinaryWriter w, int r0, int r1, int r2, int r3)
    {
        w.Write(4);
        w.Write(r0);
        w.Write(r1);
        w.Write(r2);
        w.Write(r3);
        WriteAlignedString(w, "LowMidHighUltra");
    }

    private static void WriteFullHdrp10RenderPipelineSettings(
        BinaryWriter w,
        bool lightLayers,
        bool decals,
        bool decalLayers,
        int drawDistance,
        bool perChannelMask)
    {
        for (int i = 0; i < 6; i++) w.Write(1); // supportShadowMask..supportSubsurfaceScattering
        WriteEmptyScalable(w); // sssSampleBudget
        w.Write(1); // supportVolumetrics
        w.Write(lightLayers ? 1 : 0);
        w.Write(1); w.Write(0); w.Write(0); w.Write(0); // supportDistortion..supportTransparentDepthPostpass
        w.Write(90); // colorBufferFormat
        w.Write(1);  // supportCustomPass
        w.Write(2);  // supportedLitShaderMode = Both
        w.Write(decals ? 1 : 0);
        w.Write(decalLayers ? 1 : 0);
        w.Write(new byte[(8 + 20 + 11) * 4]);
        WriteScalableIntSetting(w, 512, 1024, 2048, 4096);
        WriteScalableIntSetting(w, 256, 512, 1024, 2048);
        WriteEmptyScalable(w); // area
        w.Write(new byte[6 * 4]);
        w.Write(drawDistance);
        w.Write(2048); w.Write(2048);
        w.Write(perChannelMask ? 1 : 0);
    }

    private static byte[] BuildHdrp12To14Body(
        int generation,
        bool lightLayers,
        bool decals,
        bool decalLayers,
        bool surfaceGradient,
        bool highPrecisionNormal,
        int drawDistance,
        bool perChannelMask) => BuildBytes(w =>
    {
        for (int i = 0; i < 6; i++) w.Write(1); // aligned bools
        WriteScalableIntSetting(w, 20, 40, 80, 120); // sssSampleBudget
        w.Write(1); // supportVolumetrics
        w.Write(1); // supportVolumetricClouds
        w.Write(lightLayers ? 1 : 0);

        int preReflInts = generation >= 14 ? 11 : 8;
        w.Write(new byte[(preReflInts - 3) * 4]);
        w.Write(90); // colorBufferFormat
        w.Write(1);  // supportCustomPass
        w.Write(2);  // supportedLitShaderMode

        WriteEmptyScalable(w); // planarReflectionResolution
        if (generation >= 14) WriteEmptyScalable(w); // cubeReflectionResolution

        w.Write(decals ? 1 : 0);
        w.Write(decalLayers ? 1 : 0);
        w.Write(surfaceGradient ? 1 : 0);
        w.Write(highPrecisionNormal ? 1 : 0);

        int postDecalInts = generation >= 14 ? 13 : 10;
        int lightLoopInts = generation >= 14 ? 26 : 21;
        int shadowInitInts = generation == 12 ? 11 : 13;
        w.Write(new byte[(postDecalInts + lightLoopInts + shadowInitInts) * 4]);

        WriteScalableIntSetting(w, 512, 1024, 2048, 4096);
        WriteScalableIntSetting(w, 256, 512, 1024, 2048);
        WriteEmptyScalable(w); // area
        w.Write(new byte[6 * 4]);
        w.Write(drawDistance);
        w.Write(4096); w.Write(4096);
        w.Write(perChannelMask ? 1 : 0);
    });

    private static byte[] BuildHdrp17Body(int minorGen, int drawDistance) => BuildBytes(w =>
    {
        w.Write(10); // m_Version
        w.Write(new byte[3 * 172]);
        w.Write(new byte[2 * 12]);
        w.Write(new byte[3 * 64]);
        for (int i = 0; i < 4; i++) w.Write(0); // 4x custom post lists
        w.Write(0); w.Write(0);
        w.Write(0); // obsolete diffusion profile list
        if (minorGen >= 3) w.Write(1);  // m_ShouldUseConservativeEnclosingSphere
        if (minorGen >= 5) w.Write(64); // m_NumIterationsEnclosingSphere
        w.Write(new byte[(minorGen >= 3 ? 7 : 6) * 4]);
        WriteEmptyScalable(w); // sssSampleBudget
        WriteEmptyScalable(w); // sssDownsampleSteps
        w.Write(1); w.Write(1); // volumetrics, clouds
        w.Write(1); // supportLightLayers
        w.Write(1); // renderingLayerMaskBuffer
        int waterToLit = minorGen >= 5 ? 23 : minorGen >= 3 ? 22 : 19;
        w.Write(new byte[waterToLit * 4]);
        WriteEmptyScalable(w); // planar
        WriteEmptyScalable(w); // cube
        w.Write(1); // decals
        w.Write(1); // decalLayers
        w.Write(1); // surfaceGradient
        w.Write(1); // decalNormalBufferHP
        w.Write(new byte[21 * 4]);
        w.Write(new byte[26 * 4]);
        w.Write(new byte[14 * 4]);
        WriteScalableIntSetting(w, 512, 1024, 2048, 4096);
        WriteScalableIntSetting(w, 256, 512, 1024, 2048);
        WriteEmptyScalable(w); // area
        w.Write(new byte[(minorGen >= 5 ? 7 : 6) * 4]); // HDRP 17.5 (6000.5) adds HDShadowInitParameters.supportContactShadows
        w.Write(drawDistance);
        w.Write(4096); w.Write(4096);
        WriteEmptyScalable(w); // transparentTextureResolution
        w.Write(1); // perChannelMask
    });
}
