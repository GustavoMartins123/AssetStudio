#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using SkiaSharp;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class CorpusVisualParityWave4Tests
{
    // =========================================================================
    // 1. HDRP FallbackPBR Physical Exposure Scaling (D3D11 + Vulkan Parity)
    // =========================================================================

    [Fact]
    public void HdrpFallbackPbr_PreExposesPhysicalLightsAndIbl_PreservesStudioLights_AndRendersCleanlyOnD3D11AndVulkan()
    {
        float ev13Exposure = 1f / (MathF.Pow(2f, 13f) * HdrpVolumeSettings.ImperfectLensAttenuation);

        Assert.Equal(1f, D3D11ShaderPreviewRenderer.SceneRenderer.ResolveFallbackHdrpExposureScaleValue(false, ev13Exposure));
        Assert.Equal(ev13Exposure, D3D11ShaderPreviewRenderer.SceneRenderer.ResolveFallbackHdrpExposureScaleValue(true, ev13Exposure), 6);
        Assert.Equal(1f, D3D11ShaderPreviewRenderer.SceneRenderer.ResolveFallbackHdrpExposureScaleValue(true, 0f));

        var scaledSpec = D3D11ShaderPreviewRenderer.SceneRenderer.ScaleFallbackSpecCubeHdr(
            new NumericsVector4(1000f, 1f, 0f, 0f),
            ev13Exposure);
        Assert.InRange(scaledSpec.X, 1000f * ev13Exposure - 1e-4f, 1000f * ev13Exposure + 1e-4f);
        Assert.Equal(1f, scaledSpec.Y);

        var sunLight = new Scene3DLightInfo(
            Name: "Sun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: NumericsVector3.Normalize(new NumericsVector3(0.2f, -0.8f, -0.55f)),
            ColorRgb: NumericsVector3.One,
            Intensity: 100000f,
            Range: 0f,
            IsEnabled: true);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true,
                    Priority: 0f,
                    Weight: 1f,
                    BlendDistance: 0f,
                    Layer: 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.PhysicallyBased),
                    PhysicallyBasedSky: new(
                        Sky: new Scene3DHdrpSkyBaseOverride(
                            Rotation: 0f,
                            IntensityMode: Scene3DHdrpSkyIntensityMode.Exposure,
                            Exposure: 11f,
                            Multiplier: 1f,
                            UpperHemisphereLuxValue: null,
                            DesiredLuxValue: null)),
                    Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 13f),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.Aces))
            ])
        };

        // Scene Lights mode: reconstructs physical 100,000 Lux * exposure (~10.17 linear) instead of clamped 16 without exposure.
        var sceneLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sunLight], useSceneLights: true, env, new NumericsVector3(0f, 0f, 4f));
        var resolvedSceneMain = D3D11ShaderPreviewRenderer.SceneRenderer.ResolveFallbackMainLightColorLinearValue(
            isHdrpScene: true,
            defaultMainLightColorLinear: new NumericsVector3(16f, 16f, 16f),
            sceneLighting: sceneLighting,
            hdrpExposureScale: ev13Exposure);
        float expectedSunPreExposed = 100000f * ev13Exposure;
        Assert.InRange(resolvedSceneMain.X, expectedSunPreExposed * 0.99f, expectedSunPreExposed * 1.01f);

        // Studio Lights mode (!UsingSceneLights): preserves pre-exposed default main light without physical EV attenuation.
        var studioLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sunLight], useSceneLights: false, env, new NumericsVector3(0f, 0f, 4f));
        var studioDefault = new NumericsVector3(1.1f, 1.05f, 1.0f);
        var resolvedStudioMain = D3D11ShaderPreviewRenderer.SceneRenderer.ResolveFallbackMainLightColorLinearValue(
            isHdrpScene: true,
            defaultMainLightColorLinear: studioDefault,
            sceneLighting: studioLighting,
            hdrpExposureScale: ev13Exposure);
        Assert.Equal(studioDefault, resolvedStudioMain);

        if (!IsD3D11Available())
        {
            return;
        }

        // Real GPU verification: FallbackPBR white/gray matte quad under HDRP physical 100,000 Lux sun + EV100=13 + ACES
        // must render cleanly exposed (NOT clipped pure white washout and NOT black), with D3D11/Vulkan parity.
        const int size = 64;
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 60f,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var quadWorld = NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f);
        Scene3DShaderDraw[] draws = [new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: quadWorld, ViewDepth: 4.0f)];
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = true,
            EnableFog = false
        };
        var fallbackMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.35f, 0.35f, 0.35f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);

        byte[] d3d11Pixels;
        using (var d3d11 = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice()))
        {
            d3d11.SetFallbackMaterial(1, fallbackMat);
            AddUnitQuadMesh(d3d11, meshKey: 1);
            var frame = d3d11.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, sceneLighting, camera.NearPlane, camera.FarPlane);
            d3d11Pixels = frame.RgbaPixels;
        }

        var d3dCenter = ReadPixel(d3d11Pixels, size, size / 2, size / 2);
        Assert.True(d3dCenter.R is >= 25 and <= 235 && d3dCenter.G is >= 25 and <= 235 && d3dCenter.B is >= 25 and <= 235,
            $"Expected properly pre-exposed HDRP FallbackPBR center pixel (not washed-out white or black), got {d3dCenter}.");

        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
        {
            byte[] vkPixels;
            using (var vk = new D3D11ShaderPreviewRenderer.SceneRenderer(new VulkanPreviewDevice(forceSoftware: false)))
            {
                vk.SetFallbackMaterial(1, fallbackMat);
                AddUnitQuadMesh(vk, meshKey: 1);
                var frame = vk.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, sceneLighting, camera.NearPlane, camera.FarPlane);
                vkPixels = frame.RgbaPixels;
            }

            var vkCenter = ReadPixel(vkPixels, size, size / 2, size / 2);
            Assert.True(
                Math.Abs(d3dCenter.R - vkCenter.R) <= 4
                && Math.Abs(d3dCenter.G - vkCenter.G) <= 4
                && Math.Abs(d3dCenter.B - vkCenter.B) <= 4,
                $"Expected D3D11/Vulkan HDRP FallbackPBR parity, got D3D11={d3dCenter} vs Vulkan={vkCenter}.");
        }
    }

    // =========================================================================
    // 2. Unity 2020.1 / HDRP 8 Stripped Binary Decoding
    // =========================================================================

    [Fact]
    public void SceneCameraReader_Hdrp8_Unity2020_1_StrippedBinary_DecodesGraphicsPipelineCameraLightDiffusionAndVolumes()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0", [2020, 1, 2, 1]);
        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing, Encoding.UTF8, leaveOpen: true);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 12, "VisualEnvironment", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 13, "HDRISky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 14, "PhysicallyBasedSky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "GradientSky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 16, "Exposure", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 17, "Tonemapping", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 18, "ColorAdjustments", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 19, "HDShadowSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 20, "Fog", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 21, "Bloom", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 22, "Vignette", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 23, "AmbientOcclusion", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 24, "ContactShadows", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 25, "DiffusionProfileSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 26, "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 27, "HDAdditionalLightData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 28, "Volume", "UnityEngine.Rendering");

        // Unity 2020.1 stripped GraphicsSettings (FF5CB04E346B563985D70F7745301B2D) pointing to HDRenderPipelineAsset #100
        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "FF5CB04E346B563985D70F7745301B2D", w =>
        {
            w.Write(new byte[8 * 16 + 4]); // 8 built-in shaders + video mode
            w.Write(0); // alwaysIncludedShaders
            w.Write(0); // preloadedShaders
            WritePPtr(w, 0, 0); // spritesDefaultMaterial
            WritePPtr(w, 0, 100); // m_CustomRenderPipeline
        });

        // Camera GameObject #300 + Transform #301 + Camera #302 + HDAdditionalCameraData #303 (HDRP 8 layout)
        AddGameObjectAndTransform(file, 300, 301, "MainCam8", true, 0, [301, 302, 303]);
        AddCameraObject(file, 302, 300);
        AddMonoBehaviour(file, bw, 303, 300, 1, 26, "HDAdditionalCameraData", "18E4F9DCE9165C4169FA83F4C204C773", w =>
        {
            w.Write(7); // m_Version
            w.Write(new byte[172]); // m_ObsoleteFrameSettings
            w.Write(0); // m_ObsoleteRenderingPath
            w.Write((int)Scene3DHdrpClearColorMode.Color); // +180 clearColorMode
            w.Write(0.15f); w.Write(0.25f); w.Write(0.35f); w.Write(1f); // +184 backgroundColorHDR
            WriteAlignedBool(w, true); // +200 clearDepth
            w.Write(0x03u); // +204 volumeLayerMask
            WritePPtr(w, 0, 0); // +208 volumeAnchorOverride
            w.Write(new byte[76]); // +220..+295
            w.Write(0x1Fu); // +296 probeLayerMask
            w.Write(new byte[68]); // tail to 368B
        });

        // Directional Light #320 + Transform #321 + Light #322 + HDAdditionalLightData #323 (HDRP 8 440B layout)
        AddGameObjectAndTransform(file, 320, 321, "Sun8", true, 0, [321, 322, 323]);
        AddLightObject(file, 322, 320, LightType.Spot, spotAngle: 60f, innerSpotAngle: 20f);
        AddMonoBehaviour(file, bw, 323, 320, 1, 27, "HDAdditionalLightData", "DE6644FF66CC5C04D77C8799C1C725CE", w =>
        {
            w.Write(11); // +0 m_Version
            w.Write(new byte[28]); // +4..+31 obsolete header
            w.Write(10000f); WriteAlignedBool(w, false); w.Write(1f); // +32..+43 intensity, reflector, luxAtDist
            w.Write(40f); // +44 m_InnerSpotPercent -> 60 * 0.4 = 24 deg
            w.Write(1.75f); // +48 m_LightDimmer
            w.Write(1f); w.Write(2); // +52..+59 volDimmer, lightUnit
            w.Write(2500f); // +60 m_FadeDistance
            WriteAlignedBool(w, true); // +64 m_AffectDiffuse
            WriteAlignedBool(w, false); // +68 m_AffectSpecular
            WriteAlignedBool(w, false); // +72 m_NonLightmappedOnly
            w.Write(0.8f); w.Write(1.2f); w.Write(1.5f); w.Write(0.05f); // +76..+91 width, height, aspect, radius
            w.Write(1f); // +92 softnessScale
            WriteAlignedBool(w, true); // +96 useCustomSpotShadowCone
            w.Write(45f); // +100 customSpotShadowCone
            w.Write(0.99f); // +104 maxSmoothness
            WriteAlignedBool(w, true); // +108 applyRangeAttenuation
            WriteAlignedBool(w, false); // +112 displayAreaLightEmissiveMesh
            WritePPtr(w, 0, 0); // +116..+127 areaCookie
            w.Write(new byte[120]); // +128..+247 areaShadowCone..evsm
            w.Write(0x07); // +248 m_LightlayersMask
            WriteAlignedBool(w, false); // +252 m_LinkShadowLayers
            w.Write(0.15f); // +256 m_ShadowNearPlane
            w.Write(new byte[24]); // +260..+283 blocker..maxDepthBias
            w.Write(1024); WriteAlignedBool(w, true); w.Write(2); // +284..+295 shadowResolution
            w.Write(0.85f); // +296 m_ShadowDimmer
            w.Write(1f); // +300 m_VolumetricShadowDimmer
            w.Write(800f); // +304 m_ShadowFadeDistance
            w.Write(new byte[16]); // +308..+323 contactShadow
            w.Write(0.2f); w.Write(0.1f); w.Write(0.05f); w.Write(1f); // +324..+339 shadowTint
            WriteAlignedBool(w, true); // +340 penumbraTint
            w.Write(0.65f); w.Write(0.35f); // +344..+351 normalBias, slopeBias
            w.Write(0); // +352 shadowUpdateMode
            w.Write(75f); w.Write(0.12f); // +356..+363 barnDoorAngle, barnDoorLength
            w.Write(3); w.Write(0.05f); w.Write(0.2f); w.Write(0.3f); // +364..+379 ratios
            w.Write(4); w.Write(0.2f); w.Write(0.2f); w.Write(0.2f); w.Write(0.2f); // +380..+399 borders
            w.Write(new byte[28]); // +400..+427 obsolete
            w.Write(0); w.Write(0); w.Write(0); // +428..+439 pointLightHDType, spotLightShape, areaLightShape
        });

        // HDRP 8 HDRenderPipelineAsset #100
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP8Asset", "151730E5936BA73E158096308F47B232", w =>
        {
            w.Write(14); // +0 m_Version
            w.Write(new byte[3 * 172]); // +4..+519 3x obsolete frame settings
            WritePPtr(w, 0, 0); // +520 resources
            WritePPtr(w, 0, 0); // +532 raytracing resources
            WritePPtr(w, 0, 200); // +544 m_DefaultVolumeProfile
            // +556 camera FrameSettings (44B: 96-bit bitDatas = ulong data1 + uint data2 + 32B)
            w.Write((1UL << 30) | (1UL << 12)); // LightLayers | Decals
            w.Write(0u); // bits 64..95 (HDRP 8 has no bit 96 DecalLayers)
            w.Write(new byte[32]);
            w.Write(new byte[2 * 44]); // 2 reflection FrameSettings
            w.Write(new byte[8 * 4]); // 8 ints/bools
            for (int i = 0; i < 8; i++) WriteAlignedString(w, $"Light Layer {i}");
            // RenderPipelineSettings (HDRP 8)
            w.Write(new byte[10 * 4]); // 10 ints before supportLightLayers
            WriteAlignedBool(w, true); // supportLightLayers
            WriteAlignedBool(w, true); // supportDecals
            WriteAlignedBool(w, true); // supportDecalLayers
            w.Write(new byte[31 * 4]); // msaa/probe/lightLoop/shadowInit prefix
            WriteIntScalableSetting(w, 256, 512, 1024, 2048); // directional shadow resolution
            WriteIntScalableSetting(w, 128, 256, 512, 1024); // punctual shadow resolution
            WriteEmptyScalableSetting(w); // area shadow resolution
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(750); // decalSettings.drawDistance
            w.Write(4096); w.Write(4096); // atlas W/H
            WriteAlignedBool(w, true); // perChannelMask -> 4 RTs
        });

        // DiffusionProfileSettings #250 (HDRP 8: 4B m_Version + 60B profile)
        AddMonoBehaviour(file, bw, 250, 0, 1, 25, "SkinProfile8", "6F30920998EDAD31EA49EDB6EFC5F036", w =>
        {
            w.Write(1); // m_Version
            w.Write(0.75f); w.Write(0.32f); w.Write(0.2f); w.Write(1f); // scatteringDistance
            w.Write(0.9f); w.Write(0.5f); w.Write(0.4f); w.Write(1f); // transmissionTint
            w.Write(0u); // texturingMode
            w.Write(1u); // transmissionMode
            w.Write(0.01f); w.Write(5f); // thicknessRemap
            w.Write(1f); // worldScale
            w.Write(1.42f); // ior
            w.Write(0x40518104u); // hash
        });

        // Default VolumeProfile #200 referencing all HDRP 8 VolumeComponents (#201..#213)
        AddMonoBehaviour(file, bw, 200, 0, 1, 11, "DefaultProfile8", "4D51D5CCF37D2089BDFE827617B784FF", w =>
        {
            w.Write(13);
            for (long id = 201; id <= 213; id++) WritePPtr(w, 0, id);
        });

        // Scene Global Volume #260 referencing VolumeProfile #200
        AddGameObjectAndTransform(file, 261, 262, "GlobalVol8", true, 0, [262, 260]);
        AddMonoBehaviour(file, bw, 260, 261, 1, 28, "GlobalVolume8", "8C328A0FFA03C1BCB9332BB39F4F8453", w =>
        {
            WriteAlignedBool(w, true); // isGlobal
            w.Write(1f); // priority
            w.Write(0f); // blendDistance
            w.Write(1f); // weight
            WritePPtr(w, 0, 200); // sharedProfile
        });

        // #201 VisualEnvironment
        AddMonoBehaviour(file, bw, 201, 0, 1, 12, "VisualEnvironment", "8BCBC0E2399EF99B70A8F633ACF93B38", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, true, (int)Scene3DHdrpSkyType.PhysicallyBased);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyAmbientMode.Dynamic);
            WriteIntParam(w, false, 0);
        });

        // #202 HDRISky
        AddMonoBehaviour(file, bw, 202, 0, 1, 13, "HDRISky", "F8093F0CD473FBF61AA6E2A7CB0F1FB3", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteBinarySkyBase8(w, rotation: 35f, exposure: 11.5f);
            WriteAlignedBool(w, true); WritePPtr(w, 0, 777); // hdriSky cubemap PPtr
        });

        // #203 PhysicallyBasedSky
        AddMonoBehaviour(file, bw, 203, 0, 1, 14, "PhysicallyBasedSky", "D123268CC165ADE301F14BB5F94C926A", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteBinarySkyBase8(w, rotation: 15f, exposure: 10.5f);
            WriteIntParam(w, true, (int)Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple);
            w.Write(new byte[8 + 8 + 12 + 16]); // sphericalMode..planetCenterPosition
            WriteClampedFloatParam8(w, true, 0.05f, 0f, 1f); // airDensityR
            WriteClampedFloatParam8(w, true, 0.11f, 0f, 1f); // airDensityG
            WriteClampedFloatParam8(w, true, 0.24f, 0f, 1f); // airDensityB
            WriteColorParam8(w, true, 0.85f, 0.9f, 1f, 1f); // airTint
            WriteMinFloatParam8(w, false, 55000f, 0f); // airMaxAlt
            WriteClampedFloatParam8(w, true, 0.02f, 0f, 1f); // aerosolDensity
            WriteColorParam8(w, true, 0.95f, 0.95f, 0.9f, 1f); // aerosolTint
            WriteMinFloatParam8(w, false, 8000f, 0f); // aerosolMaxAlt
            WriteClampedFloatParam8(w, true, 0.8f, -1f, 1f); // aerosolAnisotropy
            WriteClampedIntParam8(w, false, 1, 1, 10); // numberOfBounces
            WriteColorParam8(w, true, 0.2f, 0.25f, 0.3f, 1f); // groundTint
            w.Write(new byte[32]); // groundColorTexture, groundEmissionTexture
            WriteMinFloatParam8(w, true, 1.5f, 0f); // groundEmissionMultiplier
            w.Write(new byte[32]); // planetRotation, spaceEmissionTexture
            WriteMinFloatParam8(w, true, 2.0f, 0f); // spaceEmissionMultiplier
            w.Write(new byte[16]); // spaceRotation
            WriteClampedFloatParam8(w, true, 0.9f, 0f, 1f); // colorSaturation
            WriteClampedFloatParam8(w, false, 1f, 0f, 1f); // alphaSaturation
            WriteClampedFloatParam8(w, false, 1f, 0f, 1f); // alphaMultiplier
            WriteColorParam8(w, true, 0.8f, 0.85f, 0.95f, 1f); // horizonTint
            WriteColorParam8(w, true, 0.3f, 0.5f, 0.9f, 1f); // zenithTint
            WriteClampedFloatParam8(w, true, 0.1f, -1f, 1f); // horizonZenithShift
        });

        // #204 GradientSky
        AddMonoBehaviour(file, bw, 204, 0, 1, 15, "GradientSky", "96E638727E592D72FD7AFAE7937400EB", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteBinarySkyBase8(w, rotation: 0f, exposure: 8f);
            WriteColorParam8(w, true, 0.1f, 0.2f, 0.8f, 1f); // top
            WriteColorParam8(w, true, 0.4f, 0.6f, 0.9f, 1f); // middle
            WriteColorParam8(w, true, 0.7f, 0.7f, 0.7f, 1f); // bottom
            WriteFloatParam(w, true, 1.25f); // diffusion
        });

        // #205 Exposure
        AddMonoBehaviour(file, bw, 205, 0, 1, 16, "Exposure", "5173CE219C7CAAFD72D93F056351B0CC", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, true, (int)Scene3DHdrpExposureMode.Fixed);
            WriteIntParam(w, false, 0); // meteringMode
            WriteIntParam(w, false, 1); // luminanceSource
            WriteFloatParam(w, true, 8.5f); // fixedExposure
            WriteFloatParam(w, true, 1.9f); // compensation
            WriteFloatParam(w, true, -8f); // limitMin
            WriteFloatParam(w, true, 16f); // limitMax
            // 0-key AnimationCurveParameter (curveMap: ov(4) + keyCount(4) + 12B tail)
            WriteAlignedBool(w, false); w.Write(0); w.Write(new byte[12]);
            WriteIntParam(w, true, 1); // adaptationMode
            WriteMinFloatParam8(w, true, 3f, 0.001f); // speedD2L
            WriteMinFloatParam8(w, true, 1.5f, 0.001f); // speedL2D
        });

        // #206 Tonemapping
        AddMonoBehaviour(file, bw, 206, 0, 1, 17, "Tonemapping", "0FE4EC057423FBEA60425BC1A639ADE6", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, true, (int)Scene3DHdrpTonemappingMode.Aces);
        });

        // #207 ColorAdjustments
        AddMonoBehaviour(file, bw, 207, 0, 1, 18, "ColorAdjustments", "6F29B049D6B6B18BEE23AAF2FE273E02", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteFloatParam(w, true, 0.5f); // postExposure
            WriteClampedFloatParam8(w, true, 19f, -100f, 100f); // contrast
            WriteColorParam8(w, true, 1f, 0.95f, 0.9f, 1f); // colorFilter
            WriteClampedFloatParam8(w, true, 12f, -180f, 180f); // hueShift
            WriteClampedFloatParam8(w, true, -12f, -100f, 100f); // saturation
        });

        // #208 HDShadowSettings
        AddMonoBehaviour(file, bw, 208, 0, 1, 19, "HDShadowSettings", "7C6A1EF31ABF17042DA495CE87EF39EA", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteMinFloatParam8(w, true, 150f, 0f); // maxShadowDistance
            WriteClampedFloatParam8(w, true, 0.8f, 0f, 1f); // directionalTransmissionMultiplier
            WriteClampedIntParam8(w, true, 4, 1, 4); // cascadeShadowSplitCount
            WriteFloatParam(w, true, 0.05f); WriteFloatParam(w, true, 0.15f); WriteFloatParam(w, true, 0.35f);
            WriteFloatParam(w, true, 0.1f); WriteFloatParam(w, true, 0.1f); WriteFloatParam(w, true, 0.1f); WriteFloatParam(w, true, 0.2f);
        });

        // #209 Fog
        AddMonoBehaviour(file, bw, 209, 0, 1, 20, "Fog", "626895A2D861D1207A752E95BF39DF34", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteBoolParam(w, true, true); // enabled
            WriteIntParam(w, true, 0); // colorMode = Constant
            WriteColorParam8(w, true, 0.6f, 0.7f, 0.8f, 1f); // color
            WriteColorParam8(w, true, 1f, 1f, 1f, 1f); // tint
            WriteMinFloatParam8(w, true, 4000f, 0f); // maxFogDistance
            WriteClampedFloatParam8(w, false, 0.5f, 0f, 1f); // mipFogMaxMip
            WriteMinFloatParam8(w, false, 0f, 0f); // mipFogNear
            WriteMinFloatParam8(w, false, 1000f, 0f); // mipFogFar
            WriteFloatParam(w, true, 6.6f); // baseHeight
            WriteFloatParam(w, true, 123.2f); // maximumHeight
            WriteColorParam8(w, false, 1f, 1f, 1f, 1f); // albedo
            WriteMinFloatParam8(w, true, 158f, 1f); // meanFreePath
            WriteBoolParam(w, true, true); // enableVolumetricFog
        });

        // #210 Bloom
        AddMonoBehaviour(file, bw, 210, 0, 1, 21, "Bloom", "8B715CDAB4171622D4F4F44D4E1084E5", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, true, 1); // quality
            WriteMinFloatParam8(w, true, 0.9f, 0f); // threshold
            WriteClampedFloatParam8(w, true, 0.25f, 0f, 1f); // intensity
            WriteClampedFloatParam8(w, true, 0.7f, 0f, 1f); // scatter
            WriteColorParam8(w, true, 1f, 0.5f, 0.25f, 1f); // tint (sRGB)
            w.Write(new byte[16]); // dirtTexture
            WriteMinFloatParam8(w, true, 1.5f, 0f); // dirtIntensity
            w.Write(new byte[24]); // tail
        });

        // #211 Vignette
        AddMonoBehaviour(file, bw, 211, 0, 1, 22, "Vignette", "053483974E66C52A914376876E6226A5", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, true, 0); // mode
            WriteColorParam8(w, true, 0.1f, 0.1f, 0.2f, 1f); // color
            WriteAlignedBool(w, true); w.Write(0.5f); w.Write(0.5f); // center
            WriteClampedFloatParam8(w, true, 0.307f, 0f, 1f); // intensity
            WriteClampedFloatParam8(w, true, 0.25f, 0.01f, 1f); // smoothness
            WriteClampedFloatParam8(w, true, 0.9f, 0f, 1f); // roundness
            WriteBoolParam(w, true, true); // rounded
            w.Write(new byte[16]); // mask
            WriteClampedFloatParam8(w, true, 0.8f, 0f, 1f); // opacity
        });

        // #212 AmbientOcclusion
        AddMonoBehaviour(file, bw, 212, 0, 1, 23, "AmbientOcclusion", "AC628A1F4F225C3FBAC27618790A68AD", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, false, false); // rayTracing
            WriteClampedFloatParam8(w, true, 0.5f, 0f, 4f); // intensity
            WriteClampedFloatParam8(w, true, 0.2f, 0f, 1f); // directLightingStrength
            WriteClampedFloatParam8(w, true, 1.5f, 0.25f, 5f); // radius
            w.Write(new byte[104]); // intermediate fields before m_StepCount
            WriteClampedIntParam8(w, true, 8, 2, 32); // m_StepCount
            WriteBoolParam(w, false, false); // m_FullResolution
            WriteClampedIntParam8(w, true, 64, 16, 256); // m_MaximumRadiusInPixels
        });

        // #213 ContactShadows
        AddMonoBehaviour(file, bw, 213, 0, 1, 24, "ContactShadows", "06E5F29D6E60B9717295873300143B70", w =>
        {
            WriteAlignedBool(w, true); WriteAlignedString(w, "");
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, true, true); // enable
            WriteClampedFloatParam8(w, true, 0.15f, 0f, 1f); // length
            WriteClampedFloatParam8(w, true, 0.9f, 0f, 1f); // opacity
            WriteClampedFloatParam8(w, true, 0.5f, 0f, 1f); // distanceScaleFactor
            WriteMinFloatParam8(w, true, 50f, 0f); // maxDistance
            WriteMinFloatParam8(w, true, 0.5f, 0f); // minDistance
            WriteMinFloatParam8(w, true, 5f, 0f); // fadeDistance
            WriteMinFloatParam8(w, true, 0.2f, 0f); // fadeInDistance
            WriteClampedIntParam8(w, true, 12, 4, 64); // m_SampleCount
        });

        FinalizeSyntheticPlayerFile(manager, file, backing);

        // 1. PlayerRenderPipelineSettings detects Unity 2020.1 HDRP via stripped GraphicsSettings hash FF5CB04E346B563985D70F7745301B2D.
        var pipelinePtr = PlayerRenderPipelineSettings.ReadActivePipeline(file, manager.TypeTreeStore);
        Assert.NotNull(pipelinePtr);
        Assert.Equal(100L, pipelinePtr!.m_PathID);

        // 2. SceneCameraReader decodes full HDRP 8 pipeline capabilities, camera, light, diffusion profile, and all volume overrides.
        var lights = new List<Scene3DLightInfo>
        {
            new("Sun8", LightType.Spot, -NumericsVector3.UnitZ, NumericsVector3.One, 100f, 10f, true)
            {
                SpotAngle = 60f,
                InnerSpotAngle = 20f,
                ShadowType = 2,
                SourceFileName = "level0",
                LightPathId = 322L
            }
        };

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, lights, CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.NotNull(data.HdrpSettings);
        Assert.Equal(8, data.HdrpSettings!.Value.HdrpGeneration);
        Assert.True(data.HdrpSettings.Value.LightLayers);
        Assert.True(data.HdrpSettings.Value.Decals);
        Assert.False(data.HdrpSettings.Value.DecalLayers); // HDRP 8 FrameSettings uses 96-bit bitDatas (no bit 96)
        Assert.Equal(4, data.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(750f, data.HdrpSettings.Value.DecalDrawDistance);
        Assert.Equal(2048, data.HdrpSettings.Value.ResolveDirectionalShadowResolution(3));
        Assert.Equal(1024, data.HdrpSettings.Value.ResolvePunctualShadowResolution(3));

        // Camera
        var cam = Assert.Single(data.Cameras);
        Assert.NotNull(cam.Hdrp);
        Assert.Equal(Scene3DHdrpClearColorMode.Color, cam.Hdrp!.Value.ClearColorMode);
        Assert.Equal(0x03u, cam.Hdrp.Value.VolumeLayerMask);
        Assert.Equal(0x1Fu, cam.Hdrp.Value.ProbeLayerMask);

        // Light
        Assert.NotNull(lights[0].Hdrp);
        Assert.Equal(175f, lights[0].Intensity, 2);
        Assert.Equal(24f, lights[0].InnerSpotAngle, 2);
        Assert.Equal(2500f, lights[0].Hdrp!.Value.FadeDistance, 2);
        Assert.Equal(1024, lights[0].Hdrp!.Value.ShadowResolution);
        Assert.Equal(0.65f, lights[0].Hdrp!.Value.NormalBias, 3);
        Assert.Equal(0.35f, lights[0].Hdrp!.Value.SlopeBias, 3);
        Assert.Equal(75f, lights[0].Hdrp!.Value.BarnDoorAngle, 2);

        // Volumes & Diffusion Profile
        Assert.NotNull(data.HdrpVolumes);
        Assert.NotNull(data.HdrpVolumes!.DefaultProfile);
        Assert.NotNull(data.HdrpVolumes.DiffusionProfiles);
        var dp = Assert.Single(data.HdrpVolumes.DiffusionProfiles!);
        Assert.Equal(0x40518104u, dp.Hash);
        Assert.Equal(1.42f, dp.Ior, 3);

        var prof = data.HdrpVolumes.DefaultProfile!;
        Assert.Equal(Scene3DHdrpSkyType.PhysicallyBased, prof.VisualEnvironment!.SkyType);
        Assert.Equal(Scene3DHdrpSkyAmbientMode.Dynamic, prof.VisualEnvironment.SkyAmbientMode);
        Assert.Equal(35f, prof.HdriSky!.Sky.Rotation);
        Assert.Equal(11.5f, prof.HdriSky.Sky.Exposure);
        Assert.Equal(777L, prof.HdriSky.Cubemap!.Value.PathId);
        Assert.Equal(Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple, prof.PhysicallyBasedSky!.ModelType);
        Assert.Equal(0.05f, prof.PhysicallyBasedSky.AirDensityR!.Value, 3);
        Assert.Equal(0.1f, prof.PhysicallyBasedSky.HorizonZenithShift!.Value, 3);
        Assert.Equal(1.25f, prof.GradientSky!.GradientDiffusion!.Value, 3);
        Assert.Equal(8.5f, prof.Exposure!.FixedExposure!.Value, 3);
        Assert.Equal(1.9f, prof.Exposure.Compensation!.Value, 3);
        Assert.Equal(Scene3DHdrpTonemappingMode.Aces, prof.Tonemapping!.Mode);
        Assert.Equal(19f, prof.ColorAdjustments!.Contrast!.Value, 3);
        Assert.Equal(-12f, prof.ColorAdjustments.Saturation!.Value, 3);
        Assert.Equal(150f, prof.ShadowSettings!.MaxShadowDistance!.Value, 2);
        Assert.Equal(4, prof.ShadowSettings.CascadeShadowSplitCount);
        Assert.True(prof.Fog!.Enabled);
        Assert.Equal(158f, prof.Fog.MeanFreePath!.Value, 2);
        Assert.Equal(123.2f, prof.Fog.MaximumHeight!.Value, 2);
        Assert.Equal(0.25f, prof.Bloom!.Intensity!.Value, 3);
        Assert.Equal(0.307f, prof.Vignette!.Intensity!.Value, 3);
        Assert.Equal(0.5f, prof.AmbientOcclusion!.Intensity!.Value, 3);
        Assert.Equal(8, prof.AmbientOcclusion.StepCount);
        Assert.Equal(64, prof.AmbientOcclusion.MaximumRadiusInPixels);
        Assert.True(prof.ContactShadows!.Enable);
        Assert.Equal(12, prof.ContactShadows.SampleCount);
    }

    // =========================================================================
    // 3. World Space UI Canvas Normalization, Upright Orientation & Framing
    // =========================================================================

    [Fact]
    public void UiCanvasPreviewRenderer_WorldSpaceCanvas_NormalizesMeterScaleZeroScaleAnd3DOrientation_PreservesScreenSpace()
    {
        // Case A: World Space Canvas with tiny meter scale (0.0017, 0.0026) AND 3D Y=180 deg orientation
        // (projected as LocalRotationZDegrees = 180) containing red top banner & blue bottom banner.
        var topBanner = new UiPreviewNode
        {
            Name = "TopRed",
            GameObjectPathId = 101,
            IsActiveSelf = true,
            IsActiveInHierarchy = true,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0f, 0.5f),
                AnchorMax = new Vector2(1f, 1f),
                Pivot = new Vector2(0.5f, 0.5f),
                SizeDelta = Vector2.Zero,
                LocalScale = Vector3.One
            },
            Image = new UiPreviewImageData { Color = new Color(1f, 0.1f, 0.1f, 1f), ImageType = 0 }
        };
        var bottomBanner = new UiPreviewNode
        {
            Name = "BottomBlue",
            GameObjectPathId = 102,
            IsActiveSelf = true,
            IsActiveInHierarchy = true,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0f, 0f),
                AnchorMax = new Vector2(1f, 0.5f),
                Pivot = new Vector2(0.5f, 0.5f),
                SizeDelta = Vector2.Zero,
                LocalScale = Vector3.One
            },
            Image = new UiPreviewImageData { Color = new Color(0.1f, 0.2f, 1f, 1f), ImageType = 0 }
        };
        var worldRoot = new UiPreviewNode
        {
            Name = "WorldSignCanvas",
            GameObjectPathId = 100,
            IsActiveSelf = true,
            IsActiveInHierarchy = true,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                Pivot = new Vector2(0.5f, 0.5f),
                AnchoredPosition = new Vector2(450f, -320f),
                SizeDelta = new Vector2(546f, 320f),
                LocalScale = new Vector3(0.0017f, 0.0026f, 0.0017f),
                LocalRotationZDegrees = 180f // 3D Euler(0, 180, 0) world-facing sign must render head-on upright!
            },
            Children = [topBanner, bottomBanner]
        };

        using var worldDoc = new UiPreviewDocument
        {
            Title = "WorldSpaceSign",
            Canvas = new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 2 },
            Scaler = new UiPreviewScalerSettings { ScaleMode = 0, ScaleFactor = 1f },
            Roots = [worldRoot]
        };

        var worldLayout = UiCanvasPreviewRenderer.ComputeLayout(worldDoc, 1920, 1080);
        // Scale normalized preserving 0.0017 / 0.0026 aspect ratio: width ~ 546 * (0.0017/0.0026) = 357, height = 320.
        Assert.InRange(worldLayout.CanvasWidth, 355f, 359f);
        Assert.InRange(worldLayout.CanvasHeight, 319f, 321f);

        using (var bmp = UiCanvasPreviewRenderer.RenderFrame(worldDoc, new UiRenderOptions { DrawCanvasFrame = false, DrawResolutionBadge = false, Backdrop = UiBackdropMode.Dark }, 256, 256, out _))
        {
            var topPx = bmp.GetPixel(128, 70);
            var botPx = bmp.GetPixel(128, 186);
            Assert.True(topPx.Red > 200 && topPx.Blue < 60, $"Expected upright red top half, got {topPx}.");
            Assert.True(botPx.Blue > 200 && botPx.Red < 60, $"Expected upright blue bottom half, got {botPx}.");
        }

        // Case B: World Space Canvas with animated root LocalScale = (0, 0, 0) must still normalize and render visibly.
        var zeroScaleRoot = new UiPreviewNode
        {
            Name = "ZeroScaleWorldPopup",
            GameObjectPathId = 200,
            IsActiveSelf = true,
            IsActiveInHierarchy = true,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                Pivot = new Vector2(0.5f, 0.5f),
                SizeDelta = new Vector2(200f, 100f),
                LocalScale = Vector3.Zero
            },
            Image = new UiPreviewImageData { Color = new Color(0.2f, 0.9f, 0.3f, 1f), ImageType = 0 }
        };
        using var zeroDoc = new UiPreviewDocument
        {
            Title = "ZeroScalePopup",
            Canvas = new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 2 },
            Roots = [zeroScaleRoot]
        };
        using (var bmp = UiCanvasPreviewRenderer.RenderFrame(zeroDoc, new UiRenderOptions { DrawCanvasFrame = false, DrawResolutionBadge = false, Backdrop = UiBackdropMode.Dark }, 128, 128, out _))
        {
            var center = bmp.GetPixel(64, 64);
            Assert.True(center.Green > 180, $"Expected animated scale-0 World Space canvas to remain inspectable, got {center}.");
        }

        // Case C: Tiny meter-sized World Space HP bar (1.0 x 0.1, scale 1) must auto-frame across viewport without >= 1 clamp.
        var hpBarRoot = new UiPreviewNode
        {
            Name = "MeterHpBar",
            GameObjectPathId = 300,
            IsActiveSelf = true,
            IsActiveInHierarchy = true,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                Pivot = new Vector2(0.5f, 0.5f),
                SizeDelta = new Vector2(1.0f, 0.1f),
                LocalScale = Vector3.One
            },
            Image = new UiPreviewImageData { Color = new Color(0.95f, 0.15f, 0.15f, 1f), ImageType = 0 }
        };
        using var hpDoc = new UiPreviewDocument
        {
            Title = "MeterHpBar",
            Canvas = new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 2 },
            Roots = [hpBarRoot]
        };
        using (var bmp = UiCanvasPreviewRenderer.RenderFrame(hpDoc, new UiRenderOptions { DrawCanvasFrame = false, DrawResolutionBadge = false, Backdrop = UiBackdropMode.Dark }, 200, 100, out var hpCache))
        {
            Assert.True(hpCache.CanvasViewportRect.Width > 180f, $"Expected tiny 1.0x0.1 World Space HP bar to fill viewport width, got {hpCache.CanvasViewportRect}.");
            var px = bmp.GetPixel(100, 50);
            Assert.True(px.Red > 200, $"Expected visible red HP bar center pixel, got {px}.");
        }

        // Case D: Screen Space Overlay non-regression (1920x1080 canvas metrics remain exact).
        var screenRoot = new UiPreviewNode
        {
            Name = "ScreenCanvas",
            GameObjectPathId = 400,
            IsActiveSelf = true,
            IsActiveInHierarchy = true,
            Rect = new UiPreviewRectData { LocalScale = Vector3.One }
        };
        using var screenDoc = new UiPreviewDocument
        {
            Title = "ScreenOverlay",
            Canvas = new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0 },
            Scaler = new UiPreviewScalerSettings { ScaleMode = 0, ScaleFactor = 1f },
            Roots = [screenRoot]
        };
        var screenLayout = UiCanvasPreviewRenderer.ComputeLayout(screenDoc, 1920, 1080);
        Assert.Equal(1920f, screenLayout.CanvasWidth);
        Assert.Equal(1080f, screenLayout.CanvasHeight);
    }

    // =========================================================================
    // 4. Particle PremultipliedAlpha A=0 Additive Particles & Trails
    // =========================================================================

    [Fact]
    public void ParticleSystemPreviewRenderer_PremultipliedAlphaZeroAlphaRgb_RendersAdditiveParticlesAndTrails_OnCpuAndGpu()
    {
        static int CountLitPixels(SKBitmap bmp, SKBitmap bg)
        {
            var px = bmp.GetPixelSpan();
            var bp = bg.GetPixelSpan();
            int diff = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (Math.Abs(px[i] - bp[i]) + Math.Abs(px[i + 1] - bp[i + 1]) + Math.Abs(px[i + 2] - bp[i + 2]) > 12)
                {
                    diff++;
                }
            }
            return diff;
        }

        static SKBitmap RenderParticle(ParticleSystemPreviewRenderer renderer, ParticleEffectDocument doc, float seekTime, bool isGpuCanvas)
        {
            var sim = new ParticleSystemSimulator(doc);
            sim.SeekTo(seekTime);
            var cam = new ParticleCameraState();
            cam.FrameBounds(doc.BoundsCenter, MathF.Max(1.5f, doc.BoundsRadius));
            var opts = new ParticleRenderOptions { ShowGrid = false, ShowEmitterShapes = false, Backdrop = ParticleBackdropMode.Midnight };
            var bmp = new SKBitmap(new SKImageInfo(128, 128, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(bmp))
            {
                renderer.RenderToCanvas(canvas, sim, cam, opts, 128, 128, isGpuCanvas: isGpuCanvas);
                canvas.Flush();
            }
            return bmp;
        }

        using var renderer = new ParticleSystemPreviewRenderer();
        using var emptyDoc = new ParticleEffectDocument { Title = "Empty" };
        using var bgBmp = RenderParticle(renderer, emptyDoc, 0f, isGpuCanvas: false);

        static ParticleEmitterSpec MakeQuadSpec(string name, ParticleBlendMode blend, NumericsVector4 startColor) => new()
        {
            Name = name,
            ParticleSystemPathId = 1,
            Duration = 2f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(1.2f),
            StartColor = ParticleMinMaxGradient.FromColor(startColor),
            RateOverTime = ParticleMinMaxCurve.FromConstant(20f),
            MaxParticles = 32,
            DetectedBlendMode = blend,
            RenderMode = ParticleRenderMode.Billboard
        };

        // PremultipliedAlpha with A=0, RGB=(0.9, 0.95, 1.0) -> must render bright additive glow on BOTH CPU and GPU paths!
        var premulSpec = MakeQuadSpec("PremulAdditiveGlow", ParticleBlendMode.PremultipliedAlpha, new NumericsVector4(0.9f, 0.95f, 1.0f, 0.0f));
        using var premulDoc = new ParticleEffectDocument { Title = "PremulAdd", Emitters = [premulSpec], BoundsRadius = 2f };
        using var cpuBmp = RenderParticle(renderer, premulDoc, 0.5f, isGpuCanvas: false);
        using var gpuBmp = RenderParticle(renderer, premulDoc, 0.5f, isGpuCanvas: true);
        Assert.True(CountLitPixels(cpuBmp, bgBmp) > 50, "Expected PremultipliedAlpha A=0 RGB>0 particle to render visibly on CPU path.");
        Assert.True(CountLitPixels(gpuBmp, bgBmp) > 50, "Expected PremultipliedAlpha A=0 RGB>0 particle to render visibly on GPU batched path.");

        // Control 1: Standard AlphaBlend with A=0, RGB>0 must stay invisible.
        var alphaZeroSpec = MakeQuadSpec("AlphaZeroControl", ParticleBlendMode.AlphaBlend, new NumericsVector4(0.9f, 0.95f, 1.0f, 0.0f));
        using var alphaZeroDoc = new ParticleEffectDocument { Title = "AlphaZero", Emitters = [alphaZeroSpec], BoundsRadius = 2f };
        using var alphaZeroBmp = RenderParticle(renderer, alphaZeroDoc, 0.5f, isGpuCanvas: false);
        Assert.Equal(0, CountLitPixels(alphaZeroBmp, bgBmp));

        // Control 2: PremultipliedAlpha with RGBA=(0,0,0,0) must stay invisible.
        var premulBlackSpec = MakeQuadSpec("PremulBlackControl", ParticleBlendMode.PremultipliedAlpha, NumericsVector4.Zero);
        using var premulBlackDoc = new ParticleEffectDocument { Title = "PremulBlack", Emitters = [premulBlackSpec], BoundsRadius = 2f };
        using var premulBlackBmp = RenderParticle(renderer, premulBlackDoc, 0.5f, isGpuCanvas: false);
        Assert.Equal(0, CountLitPixels(premulBlackBmp, bgBmp));

        // PremultipliedAlpha trail with A=0, RGB>0 and RenderMode=None -> trail must render visibly!
        var premulTrailSpec = new ParticleEmitterSpec
        {
            Name = "PremulAdditiveTrail",
            ParticleSystemPathId = 2,
            Duration = 2f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(3f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.4f),
            StartColor = ParticleMinMaxGradient.FromColor(new NumericsVector4(1.0f, 0.6f, 0.1f, 0.0f)),
            RateOverTime = ParticleMinMaxCurve.FromConstant(10f),
            MaxParticles = 32,
            DetectedBlendMode = ParticleBlendMode.PremultipliedAlpha,
            RenderMode = ParticleRenderMode.None,
            Trails = new ParticleTrailModule
            {
                Enabled = true,
                Mode = 0,
                Ratio = 1f,
                Lifetime = ParticleMinMaxCurve.FromConstant(0.5f),
                MinVertexDistance = 0.05f,
                InheritParticleColor = true,
                WidthOverTrail = ParticleMinMaxCurve.FromConstant(0.4f),
                HasTrailMaterial = true,
                TrailBlendMode = ParticleBlendMode.PremultipliedAlpha
            }
        };
        using var premulTrailDoc = new ParticleEffectDocument { Title = "PremulTrail", Emitters = [premulTrailSpec], BoundsRadius = 3f };
        using var trailBmp = RenderParticle(renderer, premulTrailDoc, 0.6f, isGpuCanvas: false);
        Assert.True(CountLitPixels(trailBmp, bgBmp) > 20, "Expected PremultipliedAlpha A=0 RGB>0 trail to render visibly.");
    }

    // =========================================================================
    // 5. Rate-Based Birth Sub-Emitter Continuous Streams & Ribbon Trails
    // =========================================================================

    [Fact]
    public void ParticleSystemSimulator_RateBasedBirthSubEmitters_StreamContinuouslyProduceRibbons_AndStopOnParentDeath()
    {
        var parentSpec = new ParticleEmitterSpec
        {
            Name = "ParentProjectile",
            ParticleSystemPathId = 1001,
            Duration = 1f,
            Looping = false,
            StartLifetime = ParticleMinMaxCurve.FromConstant(0.6f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(6f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(1f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
            Bursts = [new ParticleBurst(Time: 0f, Count: ParticleMinMaxCurve.FromConstant(1f), CycleCount: 1, RepeatInterval: 0.1f, Probability: 1f)],
            ShapeEnabled = false,
            MaxParticles = 8,
            RenderMode = ParticleRenderMode.None,
            SubEmitters = new ParticleSubModule
            {
                Enabled = true,
                SubEmitters =
                [
                    new ParticleSubEmitterSpec { TargetEmitterIndex = 1, TargetParticleSystemPathId = 1002, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f },
                    new ParticleSubEmitterSpec { TargetEmitterIndex = 2, TargetParticleSystemPathId = 1003, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f },
                    new ParticleSubEmitterSpec { TargetEmitterIndex = 3, TargetParticleSystemPathId = 1004, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f }
                ]
            }
        };

        var ribbonSubSpec = new ParticleEmitterSpec
        {
            Name = "FlameRibbonSub",
            ParticleSystemPathId = 1002,
            IsSubEmitterTarget = true,
            Duration = 1f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(0.5f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.5f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(80f),
            ShapeEnabled = false,
            MaxParticles = 256,
            RenderMode = ParticleRenderMode.None,
            Trails = new ParticleTrailModule
            {
                Enabled = true,
                Mode = 1, // Ribbon mode (requires >= 2 active particles)
                RibbonCount = 4,
                Ratio = 1f,
                Lifetime = ParticleMinMaxCurve.FromConstant(0.3f),
                WidthOverTrail = ParticleMinMaxCurve.FromConstant(0.5f)
            }
        };

        var smokeSubSpec = new ParticleEmitterSpec
        {
            Name = "SmokeStreamSub",
            ParticleSystemPathId = 1003,
            IsSubEmitterTarget = true,
            Duration = 1f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(0.4f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.4f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(60f),
            ShapeEnabled = false,
            MaxParticles = 256,
            RenderMode = ParticleRenderMode.Billboard
        };

        // Control: Non-looping, non-ribbon Birth sub-emitter keeps single-shot behavior.
        var oneShotSubSpec = new ParticleEmitterSpec
        {
            Name = "OneShotBirthSub",
            ParticleSystemPathId = 1004,
            IsSubEmitterTarget = true,
            Duration = 2f,
            Looping = false,
            StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.5f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(50f),
            ShapeEnabled = false,
            MaxParticles = 32,
            RenderMode = ParticleRenderMode.Billboard
        };

        using var doc = new ParticleEffectDocument
        {
            Title = "RateSubEmitterEffect",
            Emitters = [parentSpec, ribbonSubSpec, smokeSubSpec, oneShotSubSpec],
            SuggestedDuration = 2f
        };
        var sim = new ParticleSystemSimulator(doc) { IsLooping = false };

        // At t = 0.4s: parent is alive and moving (+Z ~ 2.4); looping Birth sub-emitters emitted continuously!
        sim.SeekTo(0.4f);
        Assert.Equal(1, sim.GetActiveParticleCount(0));
        Assert.True(sim.GetActiveParticleCount(1) >= 20, $"Expected continuous Ribbon Birth sub-emitter particles, got {sim.GetActiveParticleCount(1)}.");
        Assert.True(sim.GetActiveParticleCount(2) >= 15, $"Expected continuous Smoke Birth sub-emitter particles, got {sim.GetActiveParticleCount(2)}.");
        Assert.Equal(1, sim.GetActiveParticleCount(3)); // Non-looping non-ribbon Birth target remains single-shot

        // Ribbon trails must now be active with >= 2 vertices spanning the parent's trajectory!
        Assert.Equal(4, sim.GetActiveTrailCount(1));
        Span<SimulatedTrailVertex> verts = stackalloc SimulatedTrailVertex[32];
        int vertCount = sim.CopyTrailVertices(1, 0, verts, out _);
        Assert.True(vertCount >= 2, $"Expected >= 2 ribbon trail vertices, got {vertCount}.");
        Assert.True(verts[vertCount - 1].Position.Z > verts[0].Position.Z + 0.5f,
            $"Expected ribbon sub-emitter stream to follow moving parent along +Z (tail={verts[0].Position.Z:F2}, head={verts[vertCount - 1].Position.Z:F2}).");

        // After parent dies (t=0.6s) + sub-emitter lifetimes expire (t=1.4s): streams stopped and particles cleared!
        sim.SeekTo(1.4f);
        Assert.Equal(0, sim.GetActiveParticleCount(0));
        Assert.Equal(0, sim.GetActiveParticleCount(1));
        Assert.Equal(0, sim.GetActiveParticleCount(2));
        Assert.Equal(0, sim.GetActiveTrailCount(1));
    }

    // =========================================================================
    // Synthetic Helpers
    // =========================================================================

    private static bool IsD3D11Available()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var dev = new D3D11PreviewDevice();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        renderer.AddMesh(meshKey, vertices, [0u, 1u, 2u, 0u, 2u, 3u]);
    }

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return (rgba[idx], rgba[idx + 1], rgba[idx + 2], rgba[idx + 3]);
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = Path.Combine(Path.GetTempPath(), "wave4-synthetic", fileName);
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.version = version;
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static void FinalizeSyntheticPlayerFile(AssetsManager manager, SerializedFile file, MemoryStream backing)
    {
        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers", file.version);
        managers.originalPath = file.originalPath;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.reader = file.reader.Clone();
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Unity.RenderPipelines.HighDefinition.Runtime.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddGameObjectAndTransform(SerializedFile file, long goId, long trId, string name, bool isActive, int layer, long[] components)
    {
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = new PPtr<Component>[components.Length];
        for (int i = 0; i < components.Length; i++)
            go.m_Components[i] = new PPtr<Component>(0, components[i], file);

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];
        go.m_Transform = tr;

        file.Objects.Add(go);
        file.ObjectsDic[goId] = go;
        file.Objects.Add(tr);
        file.ObjectsDic[trId] = tr;
    }

    private static void AddCameraObject(SerializedFile file, long camId, long goId)
    {
        EnsureType(file, ClassIDType.Camera);
        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = file;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_Enabled = 1;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, file);
        cam.m_NearClipPlane = 0.1f;
        cam.m_FarClipPlane = 1000f;
        cam.m_FieldOfView = 60f;
        cam.m_CullingMask = uint.MaxValue;
        file.Objects.Add(cam);
        file.ObjectsDic[camId] = cam;
        var info = new ObjectInfo { m_PathID = camId, classID = (int)ClassIDType.Camera };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[camId] = info;
    }

    private static void AddLightObject(SerializedFile file, long lightId, long goId, LightType kind, float spotAngle, float innerSpotAngle)
    {
        EnsureType(file, ClassIDType.Light);
        var light = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        light.assetsFile = file;
        light.m_PathID = lightId;
        light.type = ClassIDType.Light;
        light.m_Enabled = 1;
        light.m_GameObject = new PPtr<GameObject>(0, goId, file);
        light.m_Type = kind;
        light.m_SpotAngle = spotAngle;
        light.m_InnerSpotAngle = innerSpotAngle;
        light.m_Shadows = new ShadowSettings { m_Type = 2 };
        light.m_BakingOutput = new LightBakingOutput();
        file.Objects.Add(light);
        file.ObjectsDic[lightId] = light;
        var info = new ObjectInfo { m_PathID = lightId, classID = (int)ClassIDType.Light };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[lightId] = info;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goPathId, byte enabled, long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_OldTypeHash = Convert.FromHexString(hashHex)
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)ClassIDType.MonoBehaviour,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
            file.m_Types.Add(new SerializedType { classID = (int)id });
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter bw, bool value)
    {
        bw.Write((byte)(value ? 1 : 0));
        Align4(bw);
    }

    private static void WriteBoolParam(BinaryWriter bw, bool ov, bool value)
    {
        WriteAlignedBool(bw, ov);
        WriteAlignedBool(bw, value);
    }

    private static void WriteIntParam(BinaryWriter bw, bool ov, int value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteFloatParam(BinaryWriter bw, bool ov, float value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteMinFloatParam8(BinaryWriter bw, bool ov, float value, float min)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
        bw.Write(min);
    }

    private static void WriteClampedFloatParam8(BinaryWriter bw, bool ov, float value, float min, float max)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
        bw.Write(min);
        bw.Write(max);
    }

    private static void WriteClampedIntParam8(BinaryWriter bw, bool ov, int value, int min, int max)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
        bw.Write(min);
        bw.Write(max);
    }

    private static void WriteColorParam8(BinaryWriter bw, bool ov, float r, float g, float b, float a)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(r); bw.Write(g); bw.Write(b); bw.Write(a);
        WriteAlignedBool(bw, true);  // hdr
        WriteAlignedBool(bw, false); // showAlpha
        WriteAlignedBool(bw, true);  // showEyeDropper
    }

    private static void WriteBinarySkyBase8(BinaryWriter bw, float rotation, float exposure)
    {
        WriteClampedFloatParam8(bw, true, rotation, 0f, 360f);
        WriteIntParam(bw, true, (int)Scene3DHdrpSkyIntensityMode.Exposure);
        WriteFloatParam(bw, true, exposure);
        WriteMinFloatParam8(bw, false, 1f, 0f);
        WriteMinFloatParam8(bw, false, 1f, 0f);
        bw.Write(new byte[16]); // upperHemisphereLuxColor
        WriteFloatParam(bw, false, 20000f);
        bw.Write(new byte[8 + 12 + 8]); // updateMode(8), updatePeriod(MinFloat 12), includeSunInBaking(8)
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void WriteEmptyScalableSetting(BinaryWriter bw)
    {
        bw.Write(0);
        bw.Write(0);
    }

    private static void WriteIntScalableSetting(BinaryWriter bw, params int[] values)
    {
        bw.Write(values.Length);
        for (int i = 0; i < values.Length; i++)
            bw.Write(values[i]);
        bw.Write(0);
    }

    private static void Align4(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
            for (long i = 0; i < 4 - mod; i++) bw.Write((byte)0);
    }
}
