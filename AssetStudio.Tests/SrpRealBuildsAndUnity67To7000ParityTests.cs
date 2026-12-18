#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class SrpRealBuildsAndUnity67To7000ParityTests
{
    [Fact]
    public void Lwrp4_Unity2018_4_StrippedPipelineAsset_DecodesExactLayoutAndShadowFields()
    {
        byte[] body = BuildBytes(w =>
        {
            w.Write(4); // k_AssetVersion
            w.Write(1); // m_RequireDepthTexture
            w.Write(1); // m_RequireOpaqueTexture
            w.Write(1); // m_OpaqueDownsampling
            w.Write(1); // m_SupportsHDR (no m_SupportsTerrainHoles in LWRP 4.1)
            w.Write(4); // m_MSAA (precedes m_RenderScale in LWRP 4.1)
            w.Write(0.85f); // m_RenderScale
            w.Write(1); // m_MainLightRenderingMode
            w.Write(1); // m_MainLightShadowsSupported
            w.Write(2048); // m_MainLightShadowmapResolution
            w.Write(2); // m_AdditionalLightsRenderingMode
            w.Write(4); // m_AdditionalLightsPerObjectLimit
            w.Write(1); // m_AdditionalLightShadowsSupported
            w.Write(1024); // m_AdditionalLightsShadowmapResolution
            w.Write(75.0f); // m_ShadowDistance
            w.Write(2); // m_ShadowCascades (2 -> 4 cascades)
            w.Write(0.25f); // m_Cascade2Split
            w.Write(0.067f); w.Write(0.2f); w.Write(0.467f); // m_Cascade4Split
            w.Write(1.0f); // m_ShadowDepthBias
            w.Write(1.0f); // m_ShadowNormalBias
            w.Write(1); // m_SoftShadowsSupported
            w.Write(1); // m_SupportsDynamicBatching
            w.Write(1); // m_MixedLightingSupported
            w.Write(new byte[32]); // remaining legacy fields + resources PPtr + logLevel
        });

        Assert.True(LegacySrpStrippedDecoders.TryDecodeLwrpPipelineAsset(
            body,
            LegacySrpStrippedDecoders.Lwrp4PipelineAssetTypeHash,
            out var decoded));
        Assert.Equal(4, decoded.AssetVersion);
        Assert.True(decoded.RequireDepthTexture);
        Assert.True(decoded.RequireOpaqueTexture);
        Assert.Equal(1, decoded.OpaqueDownsampling);
        Assert.True(decoded.SupportsHdr);
        Assert.Equal(4, decoded.MsaaSampleCount);
        Assert.Equal(0.85f, decoded.RenderScale, 3);
        Assert.Equal(75.0f, decoded.ShadowDistance, 3);
        Assert.Equal(4, decoded.CascadeCount);
        Assert.True(decoded.SoftShadowsSupported);
    }

    [Fact]
    public void Urp7_Unity2019_4_StrippedPipelineAssetForwardRendererAndVolumes_DecodeExactLayouts()
    {
        byte[] pipelineBody = BuildBytes(w =>
        {
            w.Write(5); // k_AssetVersion
            w.Write(5); // k_AssetPreviousVersion
            w.Write(1); // m_RendererType
            WritePPtr(w, 0, 0); // obsolete m_RendererData
            w.Write(1); // m_RendererDataList.Count
            WritePPtr(w, 0, 701); // ForwardRendererData
            w.Write(0); // m_DefaultRendererIndex
            w.Write(1); // m_RequireDepthTexture
            w.Write(1); // m_RequireOpaqueTexture
            w.Write(1); // m_OpaqueDownsampling
            w.Write(1); // m_SupportsTerrainHoles
            w.Write(1); // m_SupportsHDR
            w.Write(2); // m_MSAA
            w.Write(0.9f); // m_RenderScale
            w.Write(1); // m_MainLightRenderingMode
            w.Write(1); // m_MainLightShadowsSupported
            w.Write(2048); // m_MainLightShadowmapResolution
            w.Write(2); // m_AdditionalLightsRenderingMode
            w.Write(4); // m_AdditionalLightsPerObjectLimit
            w.Write(1); // m_AdditionalLightShadowsSupported
            w.Write(1024); // m_AdditionalLightsShadowmapResolution
            w.Write(85.0f); // m_ShadowDistance
            w.Write(2); // m_ShadowCascades -> 4 cascades
            w.Write(0.25f); // m_Cascade2Split
            w.Write(0.067f); w.Write(0.2f); w.Write(0.467f); // m_Cascade4Split
            w.Write(1.0f); // m_ShadowDepthBias
            w.Write(1.0f); // m_ShadowNormalBias
            w.Write(1); // m_SoftShadowsSupported
            w.Write(1); // m_UseSRPBatcher
            w.Write(0); // m_SupportsDynamicBatching
            w.Write(1); // m_MixedLightingSupported
            w.Write(0); // m_DebugLevel
            w.Write(0); // m_UseAdaptivePerformance
            w.Write(0); // m_PostProcessingFeatureSet
            w.Write(1); // m_ColorGradingMode (HDR)
            w.Write(32); // m_ColorGradingLutSize
            w.Write(new byte[24]);
        });

        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(pipelineBody, out var urp));
        Assert.Equal(5, urp.AssetVersion);
        Assert.Single(urp.Renderers);
        Assert.Equal(701L, urp.Renderers[0].PathId);
        Assert.True(urp.SupportsHdr);
        Assert.Equal(2, urp.MsaaSampleCount);
        Assert.Equal(0.9f, urp.RenderScale, 3);
        Assert.Equal(85.0f, urp.ShadowDistance, 3);
        Assert.Equal(4, urp.CascadeCount);
        Assert.True(urp.SoftShadowsSupported);
        Assert.Equal(1, urp.ColorGradingMode);

        // Real Unity 2019.4 URP 7.7.1 ForwardRendererData (136B with 1 feature: postProcessData + 5x ShaderResources PPtrs + masks + StencilStateData + shadowTransparentReceive).
        byte[] frdBody = BuildBytes(w =>
        {
            w.Write(1); // m_RendererFeatures.Count
            WritePPtr(w, 0, 901);
            w.Write(1); // m_RendererFeatureMap.Count
            w.Write(1001L);
            WritePPtr(w, 0, 500); // postProcessData
            for (int i = 0; i < 5; i++) WritePPtr(w, 0, 600 + i); // ShaderResources
            w.Write(0x7FFFu); // m_OpaqueLayerMask
            w.Write(0x3FFFu); // m_TransparentLayerMask
            w.Write(1); // overrideStencilState
            w.Write(7); // stencilReference
            w.Write(3); // stencilCompareFunction
            w.Write(0); // passOperation
            w.Write(0); // failOperation
            w.Write(0); // zFailOperation
            w.Write(1); // m_ShadowTransparentReceive
        });
        Assert.Equal(136, frdBody.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(frdBody, out var frd));
        Assert.Single(frd.RendererFeatures);
        Assert.Equal(0x7FFFu, frd.OpaqueLayerMask);
        Assert.Equal(0x3FFFu, frd.TransparentLayerMask);
        Assert.True(frd.StencilOverride);
        Assert.Equal(7, frd.StencilReference);

        // URP 7.7.1 VolumeComponents (active + m_AdvancedMode + Clamped/Min params).
        byte[] urp7Ca = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            WriteClampedFloat8(w, true, 0.24f, 0f, 1f); // intensity
        });
        Assert.Equal(24, urp7Ca.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("ChromaticAberration", urp7Ca, false, out var caDec));
        Assert.Equal(0.24f, caDec.FloatParams["intensity"], 3);

        byte[] urp7Mb = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            WriteIntParam(w, false, 0); // mode
            WriteIntParam(w, true, 2); // quality
            WriteClampedFloat8(w, true, 0.45f, 0f, 1f); // intensity
            WriteClampedFloat8(w, true, 0.05f, 0f, 0.2f); // clamp
        });
        Assert.Equal(56, urp7Mb.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("MotionBlur", urp7Mb, false, out var mbDec));
        Assert.Equal(0.45f, mbDec.FloatParams["intensity"], 3);
        Assert.Equal(0.05f, mbDec.FloatParams["clamp"], 3);

        byte[] urp7Dof = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            WriteIntParam(w, true, 2); // mode = Bokeh
            WriteMinFloat8(w, false, 10f, 0f); // gaussianStart
            WriteMinFloat8(w, false, 30f, 0f); // gaussianEnd
            WriteClampedFloat8(w, false, 1f, 0.5f, 1.5f); // gaussianMaxRadius
            WriteBoolParam(w, false, false); // highQualitySampling
            WriteMinFloat8(w, true, 12.0f, 0.1f); // focusDistance
            WriteClampedFloat8(w, true, 4.0f, 1f, 32f); // aperture
            WriteClampedFloat8(w, true, 55.0f, 1f, 300f); // focalLength
            WriteClampedInt8(w, true, 6, 3, 9); // bladeCount
            WriteClampedFloat8(w, false, 1f, 0f, 1f); // bladeCurvature
            WriteClampedFloat8(w, false, 0f, -180f, 180f); // bladeRotation
        });
        Assert.Equal(156, urp7Dof.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("DepthOfField", urp7Dof, false, out var dofDec));
        Assert.Equal(2, dofDec.IntParams["mode"]);
        Assert.Equal(12.0f, dofDec.FloatParams["focusDistance"], 3);
        Assert.Equal(55.0f, dofDec.FloatParams["focalLength"], 3);
    }

    [Fact]
    public void Hdrp7_Unity2019_4_StrippedPipelineAssetAndVolumes_DecodeExactSerializedLayouts()
    {
        ulong d1 = (1UL << 0) | (1UL << 12) | (1UL << 20) | (1UL << 30) | (1UL << 34) | (1UL << 40) | (1UL << 50);
        ulong d2 = 0x123456789ABCDEF0UL;

        byte[] body = BuildBytes(w =>
        {
            w.Write(14); // m_Version in real Unity 2019.4 HDRP 7.7.1 (hash 151730E5936BA73E158096308F47B232)
            w.Write(new byte[3 * 172]); // 3x ObsoleteFrameSettings
            WritePPtr(w, 0, 10); // m_RenderPipelineResources
            WritePPtr(w, 0, 11); // m_RenderPipelineRayTracingResources
            WritePPtr(w, 0, 777); // m_DefaultVolumeProfile
            w.Write(d1); // BitArray128.data1
            w.Write(d2); // BitArray128.data2
            w.Write(new byte[28 + 2 * 44]); // remaining 7 ints + 2x 44B reflection FrameSettings
            // RenderPipelineSettings: 8 aligned bools (index 7 = supportLightLayers)
            w.Write(1); w.Write(1); w.Write(1); w.Write(1); w.Write(0); w.Write(1); w.Write(0); w.Write(1);
            for (int i = 0; i < 8; i++) WriteAlignedString(w, $"Light Layer {i}");
            w.Write(1); w.Write(0); w.Write(0); w.Write(0); // supportDistortion..supportTransparentDepthPostpass
            w.Write(90); // colorBufferFormat
            w.Write(1); // supportCustomPass
            w.Write(90); // customBufferFormat
            w.Write(2); // supportedLitShaderMode = Both
            w.Write(1); // supportDecals
            w.Write(new byte[6 * 4]); // msaa..rayTracing
            w.Write(new byte[14 * 4]); // GlobalLightLoopSettings prefix
            w.Write(4); w.Write(512); w.Write(64); // maxDir, maxPunctual, maxArea
            w.Write(new byte[3 * 4]); // maxEnv, maxDecals, maxPlanarReflection
            w.Write(new byte[9 * 4]); // HDShadowInitParameters header
            WriteScalableIntSetting(w, 512, 1024, 2048, 4096); // shadowResolutionDirectional
            WriteScalableIntSetting(w, 256, 512, 1024, 2048); // shadowResolutionPunctual
            WriteScalableIntSetting(w, 256, 512, 1024, 2048); // shadowResolutionArea
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(680); // GlobalDecalSettings.drawDistance
            w.Write(2048); w.Write(2048);
            w.Write(1); // perChannelMask
        });

        Assert.True(LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(body, [2019, 4, 41, 2], out var settings, out var fs));
        Assert.Equal(7, settings.Generation);
        Assert.Equal(777L, settings.DefaultVolumeProfile.PathId);
        Assert.True(settings.SupportLightLayers);
        Assert.True(settings.SupportDecals);
        Assert.False(settings.SupportDecalLayers);
        Assert.True(settings.DecalPerChannelMask);
        Assert.Equal(680f, settings.DecalDrawDistance, 3);
        Assert.Equal(4096, settings.DirectionalShadowRes3);
        Assert.Equal(2048, settings.PunctualShadowRes3);
        Assert.NotNull(fs);
        Assert.Equal(128, fs!.Value.BitWidth);

        // HDRP 7.7.1 DepthOfField (164B: omits m_PhysicallyBased).
        byte[] hdrp7Dof = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            WriteIntParam(w, false, 1); // quality
            WriteIntParam(w, true, 2); // focusMode = Manual
            WriteMinFloat8(w, true, 12.5f, 0.1f); // focusDistance
            WriteMinFloat8(w, true, 1.5f, 0f); // nearFocusStart
            WriteMinFloat8(w, true, 4.0f, 0f); // nearFocusEnd
            WriteMinFloat8(w, true, 10.0f, 0f); // farFocusStart
            WriteMinFloat8(w, true, 35.0f, 0f); // farFocusEnd
            WriteClampedInt8(w, false, 5, 3, 8);
            WriteClampedFloat8(w, false, 4f, 0.5f, 8f);
            WriteClampedInt8(w, false, 7, 3, 16);
            WriteClampedFloat8(w, false, 8f, 0.5f, 16f);
            WriteBoolParam(w, false, true);
            WriteIntParam(w, false, 2);
        });
        Assert.Equal(164, hdrp7Dof.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("DepthOfField", hdrp7Dof, false, out var dof7));
        Assert.Equal(12.5f, dof7.FloatParams["focusDistance"], 3);
        Assert.Equal(35.0f, dof7.FloatParams["farFocusEnd"], 3);

        // HDRP 7.7.1 MotionBlur (112B).
        byte[] hdrp7Mb = BuildBytes(w =>
        {
            w.Write(1); // active
            w.Write(0); // m_AdvancedMode
            WriteIntParam(w, false, 1); // quality
            WriteMinFloat8(w, true, 0.55f, 0f); // intensity
            WriteClampedFloat8(w, false, 200f, 0f, 1000f);
            WriteClampedFloat8(w, false, 2f, 0f, 100f);
            WriteClampedFloat8(w, false, 0.1f, 0f, 1f);
            WriteClampedFloat8(w, false, 1f, 0f, 10f);
            WriteBoolParam(w, true, true);
            WriteMinInt8(w, false, 8, 2);
        });
        Assert.Equal(112, hdrp7Mb.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("MotionBlur", hdrp7Mb, false, out var mb7));
        Assert.Equal(0.55f, mb7.FloatParams["intensity"], 3);
        Assert.True(mb7.BoolParams["cameraMotionBlur"]);
    }

    [Fact]
    public void Urp12AndUrp17_DeferredUniversalRendererDataAndFeatures_DecodeExactLayoutsAndRouteCorrectly()
    {
        // Real Unity 2021.3 URP 12.1.15 UniversalRendererData (308B, 3 features, Deferred mode = 1).
        byte[] urp12Urd = BuildBytes(w =>
        {
            WritePPtr(w, 0, 10); // debugShaders.debugReplacementPS (12B)
            w.Write(3); // m_RendererFeatures.Count
            WritePPtr(w, 0, 101);
            WritePPtr(w, 0, 102);
            WritePPtr(w, 0, 103);
            w.Write(3); // m_RendererFeatureMap.Count
            w.Write(1000L); w.Write(1001L); w.Write(1002L);
            w.Write(0); // m_UseNativeRenderPass
            WritePPtr(w, 0, 200); // postProcessData
            WritePPtr(w, 0, 201); // xrSystemData
            for (int i = 0; i < 11; i++) WritePPtr(w, 0, 300 + i); // ShaderResources (11 PPtrs = 132B)
            w.Write(2); // m_AssetVersion
            w.Write(0xFFFFFFFFu); // m_OpaqueLayerMask
            w.Write(0xFFFFFFFFu); // m_TransparentLayerMask
            w.Write(0); w.Write(0); w.Write(3); w.Write(0); w.Write(0); w.Write(0); // StencilStateData (24B)
            w.Write(1); // m_ShadowTransparentReceive
            w.Write(1); // m_RenderingMode = Deferred
            w.Write(0); // m_DepthPrimingMode
            w.Write(0); // m_CopyDepthMode
            w.Write(1); // m_AccurateGbufferNormals
            w.Write(0); // m_ClusteredRendering
            w.Write(32); // m_TileSize
            w.Write(0); // m_IntermediateTextureMode
        });
        Assert.Equal(308, urp12Urd.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(urp12Urd, out var dec12));
        Assert.Equal(3, dec12.RendererFeatures.Count);
        Assert.Equal(1, dec12.RenderingMode);

        // Real Unity 6000.0 URP 17.0.4 UniversalRendererData (272B, 108B debugShaders+probeVolumeResources prefix, Deferred mode = 1).
        byte[] urp17Urd = BuildBytes(w =>
        {
            for (int i = 0; i < 9; i++) WritePPtr(w, 0, 10 + i); // 2 debugShaders + 7 probeVolumeResources = 108B
            w.Write(3); // m_RendererFeatures.Count
            WritePPtr(w, 0, 101);
            WritePPtr(w, 0, 102);
            WritePPtr(w, 0, 103);
            w.Write(3); // m_RendererFeatureMap.Count
            w.Write(1000L); w.Write(1001L); w.Write(1002L);
            w.Write(0); // m_UseNativeRenderPass
            WritePPtr(w, 0, 200); // xrSystemData
            WritePPtr(w, 0, 201); // postProcessData
            w.Write(3); // m_AssetVersion
            w.Write(0xFFFFFFFFu); // m_OpaqueLayerMask
            w.Write(0xFFFFFFFFu); // m_TransparentLayerMask
            w.Write(0); w.Write(0); w.Write(3); w.Write(0); w.Write(0); w.Write(0); // StencilStateData (24B)
            w.Write(1); // m_ShadowTransparentReceive
            w.Write(1); // m_RenderingMode = Deferred
            w.Write(0); // m_DepthPrimingMode
            w.Write(0); // m_CopyDepthMode
            w.Write(0); // m_DepthAttachmentFormat
            w.Write(0); // m_DepthTextureFormat
            w.Write(1); // m_AccurateGbufferNormals
            w.Write(0); // m_IntermediateTextureMode
        });
        Assert.Equal(272, urp17Urd.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(urp17Urd, out var dec17));
        Assert.Equal(3, dec17.RendererFeatures.Count);
        Assert.Equal(1, dec17.RenderingMode);

        // Real Unity 2021.3 URP 12.1.15 DecalRendererFeature (48B, no decalLayers) & ScreenSpaceAmbientOcclusion (48B, m_Shader precedes m_Settings).
        byte[] decal12 = BuildBytes(w =>
        {
            w.Write(1); // m_Active
            w.Write(1); // technique = DBuffer
            w.Write(450f); // maxDrawDistance
            w.Write(2); // dBuffer.surfaceData
            w.Write(0); // screenSpace.normalBlend
            w.Write(0); // screenSpace.useGBuffer
            WritePPtr(w, 0, 501); // m_CopyDepthPS
            WritePPtr(w, 0, 502); // m_DBufferClear
        });
        Assert.Equal(48, decal12.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeUrpDecalRendererFeature(
            decal12, out bool dAct, out int dTech, out float dDist, out bool dLayers, out int dSurf, out int dNorm));
        Assert.True(dAct);
        Assert.Equal(1, dTech);
        Assert.Equal(450f, dDist, 3);
        Assert.False(dLayers);
        Assert.Equal(2, dSurf);
        Assert.Equal(0, dNorm);

        byte[] ssao12 = BuildBytes(w =>
        {
            w.Write(1); // m_Active
            WritePPtr(w, 0, 601); // m_Shader
            w.Write(0); // Downsample
            w.Write(0); // AfterOpaque
            w.Write(1); // Source
            w.Write(1); // NormalSamples
            w.Write(1.25f); // Intensity
            w.Write(0.25f); // DirectLightingStrength
            w.Write(0.45f); // Radius
            w.Write(12); // SampleCount
        });
        Assert.Equal(48, ssao12.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeUrpSsaoFeature(
            ssao12, out bool sAct, out float sInt, out float sRad, out float sDir));
        Assert.True(sAct);
        Assert.Equal(1.25f, sInt, 3);
        Assert.Equal(0.45f, sRad, 3);
        Assert.Equal(0.25f, sDir, 3);

        // Real URP 12-17 compact VolumeComponents (ChromaticAberration 12B, MotionBlur 36B, DepthOfField 92B).
        byte[] urp12Ca = BuildBytes(w =>
        {
            w.Write(1); // active
            WriteFloatParam(w, true, 0.21f);
        });
        Assert.Equal(12, urp12Ca.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("ChromaticAberration", urp12Ca, false, out var ca12));
        Assert.Equal(0.21f, ca12.FloatParams["intensity"], 3);

        byte[] urp12Mb = BuildBytes(w =>
        {
            w.Write(1); // active
            WriteIntParam(w, false, 0);
            WriteIntParam(w, false, 1);
            WriteFloatParam(w, true, 0.4f);
            WriteFloatParam(w, true, 0.06f);
        });
        Assert.Equal(36, urp12Mb.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("MotionBlur", urp12Mb, false, out var mb12));
        Assert.Equal(0.4f, mb12.FloatParams["intensity"], 3);
        Assert.Equal(0.06f, mb12.FloatParams["clamp"], 3);

        byte[] urp12Dof = BuildBytes(w =>
        {
            w.Write(1); // active
            WriteIntParam(w, true, 2); // mode = Bokeh
            WriteFloatParam(w, false, 10f);
            WriteFloatParam(w, false, 30f);
            WriteFloatParam(w, false, 1f);
            WriteBoolParam(w, false, false);
            WriteFloatParam(w, true, 14.0f); // focusDistance
            WriteFloatParam(w, true, 4.5f); // aperture
            WriteFloatParam(w, true, 50.0f); // focalLength
            WriteIntParam(w, false, 5);
            WriteFloatParam(w, false, 1f);
            WriteFloatParam(w, false, 0f);
        });
        Assert.Equal(92, urp12Dof.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("DepthOfField", urp12Dof, false, out var dof12));
        Assert.Equal(2, dof12.IntParams["mode"]);
        Assert.Equal(14.0f, dof12.FloatParams["focusDistance"], 3);
        Assert.Equal(50.0f, dof12.FloatParams["focalLength"], 3);

        // Real URP 12/17 Deferred shader pass routing parity.
        var litPasses = new List<UrpPassDescriptor>
        {
            new("ForwardLit", "UniversalForward", HasGraphicsProgram: true),
            new("ShadowCaster", "SHADOWCASTER", HasGraphicsProgram: true),
            new("GBuffer", "UniversalGBuffer", HasGraphicsProgram: true),
            new("DepthOnly", "DepthOnly", HasGraphicsProgram: true),
            new("DepthNormals", "DepthNormals", HasGraphicsProgram: true)
        };
        var opaqueDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "Mat_UrpDef_LitOpaque", "Universal Render Pipeline/Lit", litPasses,
            isTransparent: false, UrpRenderingPathMode.Deferred, deferredResolveAvailable: true);
        var transDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "Mat_UrpDef_LitTransparent", "Universal Render Pipeline/Lit", litPasses,
            isTransparent: true, UrpRenderingPathMode.Deferred, deferredResolveAvailable: true);
        Assert.Equal(UrpDeferredRouteKind.DeferredGBuffer, opaqueDecision.Route);
        Assert.Equal("UniversalGBuffer", opaqueDecision.SelectedLightMode);
        Assert.Equal(UrpDeferredRouteKind.Forward, transDecision.Route);
        Assert.Equal("UniversalForward", transDecision.SelectedLightMode);

        var complexPasses = new List<UrpPassDescriptor>
        {
            new("ForwardLit", "UniversalForwardOnly", HasGraphicsProgram: true),
            new("ShadowCaster", "SHADOWCASTER", HasGraphicsProgram: true),
            new("DepthOnly", "DepthOnly", HasGraphicsProgram: true)
        };
        var fwdOnlyDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "Mat_UrpDef_ComplexForwardOnly", "Universal Render Pipeline/Complex Lit", complexPasses,
            isTransparent: false, UrpRenderingPathMode.Deferred, deferredResolveAvailable: true);
        Assert.Equal(UrpDeferredRouteKind.PostDeferredForwardOnly, fwdOnlyDecision.Route);
        Assert.Equal("UniversalForwardOnly", fwdOnlyDecision.SelectedLightMode);
    }

    [Fact]
    public void Unity6000_7_Format26_SharedTypeTreesAndShader8ByteBinding_ParseCleanly()
    {
        // Format 26 (real Unity 6000.7.1f1) classification and rejection of transitional neighbors.
        Assert.True(SerializedFile.TryClassifyFormatVersion(26u, out var cls26, out var reason26));
        Assert.Equal(AssetReadClassification.Supported, cls26);
        Assert.Contains("6000.7", reason26, StringComparison.Ordinal);
        Assert.False(SerializedFile.TryClassifyFormatVersion(25u, out var cls25, out _));
        Assert.Equal(AssetReadClassification.VersionIncompatible, cls25);
        Assert.False(SerializedFile.TryClassifyFormatVersion(27u, out var cls27, out _));
        Assert.Equal(AssetReadClassification.VersionIncompatible, cls27);

        // Build a real format 26 SerializedFile (Unity 6000.7.1f1) with SharedTypeTrees (tthm dataVer 33) and a TextAsset object.
        byte[] sfBytes = BuildFormat26SharedTypeTreeFile("6000.7.1f1", "NextGenNote", "FORMAT26_OK");
        using (var ms = new MemoryStream(sfBytes))
        using (var fr = new FileReader("nextgen_fmt26.assets", ms))
        {
            var am = new AssetsManager();
            var sf = new SerializedFile(fr, am);
            Assert.Equal((SerializedFileFormatVersion)26, sf.header.m_Version);
            Assert.Equal("6000.7.1f1", sf.unityVersion);
            Assert.Equal(1, sf.SharedTypeTreeDefinitionCount);
            Assert.Equal(0L, sf.UnreadMetadataByteCount);
            Assert.False(sf.HasNonZeroUnreadMetadataTrailer);
            Assert.Single(sf.m_Types);
            Assert.NotNull(sf.m_Types[0].m_Type);
            Assert.Contains(sf.m_Types[0].m_Type!.m_Nodes, n => n.m_Name == "m_Script");
        }

        // Verify format 26 ShaderResourceBinding (8B: EncodedData + Slot) and BufferBinding (m_NameIndex + 8B Binding + m_ArraySize + m_ResourceType).
        byte[] dummyFmt26File = BuildFormat26SharedTypeTreeFile("6000.7.1f1", "Stub", "x");
        using var sfMs = new MemoryStream(dummyFmt26File);
        using var sfFr = new FileReader("shader_fmt26.assets", sfMs);
        var sf26 = new SerializedFile(sfFr, new AssetsManager());

        byte[] paramPayload = BuildBytes(w =>
        {
            // m_SpecializationConstantParams: 1 entry (NameIndex + 8B Binding)
            w.Write(1);
            w.Write(42);
            w.Write(0x00010002u); // m_EncodedData
            w.Write(7u);          // m_Slot
            // m_TextureParams: 0
            w.Write(0);
            // m_BufferParams: 1 entry (m_NameIndex + 8B Binding + m_ArraySize + m_ResourceType)
            w.Write(1);
            w.Write(9);
            w.Write(0x00020003u); // m_EncodedData
            w.Write(3u);          // m_Slot
            w.Write(1);           // m_ArraySize
            w.Write(5);           // m_ResourceType (format 26)
            // m_ConstantBuffers: 0, m_ConstantBufferBindings: 0, m_UAVParams: 0, m_Samplers: 1 (sampler + 8B Binding)
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(1);
            w.Write(0x11223344u); // sampler
            w.Write(0x00030004u); // m_EncodedData
            w.Write(2u);          // m_Slot
        });

        using var pMs = new MemoryStream(paramPayload);
        using var pFr = new FileReader("shader_params", pMs) { Endian = EndianType.LittleEndian };
        var objInfo = new ObjectInfo { byteStart = 0, byteSize = (uint)paramPayload.Length, m_PathID = 1, classID = 48 };
        var objReader = new ObjectReader(pFr, sf26, objInfo);
        var parsedParams = new SerializedProgramParameters(objReader);

        Assert.Equal(paramPayload.Length, objReader.Position);
        Assert.Single(parsedParams.m_SpecializationConstantParams);
        Assert.Equal(42, parsedParams.m_SpecializationConstantParams[0].NameIndex);
        Assert.Equal(0x00010002u, parsedParams.m_SpecializationConstantParams[0].Binding.EncodedData);
        Assert.Equal(7u, parsedParams.m_SpecializationConstantParams[0].Binding.Slot);
        Assert.Equal(0u, parsedParams.m_SpecializationConstantParams[0].Binding.ExtraData);
        Assert.Single(parsedParams.m_BufferParams);
        Assert.Equal(3, parsedParams.m_BufferParams[0].m_Index);
        Assert.Equal(5, parsedParams.m_BufferParams[0].m_ResourceType);
        Assert.Single(parsedParams.m_Samplers);
        Assert.Equal(2, parsedParams.m_Samplers[0].bindPoint);
    }

    [Fact]
    public void Unity7000_0_Urp17_7_StrippedPipelineRendererAndPcssLightData_DecodeExactLayouts()
    {
        // Real Unity 7000.0.0a22 UniversalRenderPipelineAsset (hash F849990D85DA377173FF608C40887018):
        // inserts aligned bool m_ShadowSettingsMigrationPending before m_RendererType and shadowmap DepthBits fields.
        byte[] urp177Body = BuildBytes(w =>
        {
            w.Write(16); // k_AssetVersion
            w.Write(16); // k_AssetPreviousVersion
            w.Write(0);  // m_ShadowSettingsMigrationPending (new in URP 17.7 / Unity 7000.0)
            w.Write(1);  // m_RendererType
            WritePPtr(w, 0, 0); // m_RendererData
            w.Write(1);  // m_RendererDataList.Count
            WritePPtr(w, 0, 1770);
            w.Write(0);  // m_DefaultRendererIndex
            w.Write(1);  // m_RequireDepthTexture
            w.Write(1);  // m_RequireOpaqueTexture
            w.Write(0);  // m_OpaqueDownsampling
            w.Write(1);  // m_SupportsTerrainHoles
            w.Write(1);  // m_SupportsHDR
            w.Write(1);  // m_HDRColorBufferPrecision
            w.Write(2);  // m_MSAA
            w.Write(1.0f); // m_RenderScale
            // Upscaling / APV prefix (72B)
            w.Write(new byte[72]);
            // Lighting & shadows with DepthBits + ReflectionProbeAtlas
            w.Write(1);    // m_MainLightRenderingMode
            w.Write(1);    // m_MainLightShadowsSupported
            w.Write(2048); // m_MainLightShadowmapResolution
            w.Write(16);   // m_MainLightShadowmapDepthBits (7000.0)
            w.Write(2);    // m_AdditionalLightsRenderingMode
            w.Write(8);    // m_AdditionalLightsPerObjectLimit
            w.Write(1);    // m_AdditionalLightShadowsSupported
            w.Write(1024); // m_AdditionalLightsShadowmapResolution
            w.Write(16);   // m_AdditionalLightsShadowmapDepthBits (7000.0)
            w.Write(256); w.Write(512); w.Write(1024); // resolution tiers
            w.Write(1); w.Write(1); w.Write(1); // reflection probe blending, box projection, atlas
            w.Write(125.0f); // m_ShadowDistance
            w.Write(4);      // m_ShadowCascadeCount
            w.Write(0.25f);
            w.Write(0.1f); w.Write(0.3f);
            w.Write(0.067f); w.Write(0.2f); w.Write(0.467f);
            w.Write(0.2f); // cascade border
            w.Write(1.0f); w.Write(1.0f); // biases
            w.Write(1);    // m_SoftShadowsSupported
            w.Write(new byte[24]);
            w.Write(1);    // m_ColorGradingMode (HDR)
            w.Write(32);   // m_ColorGradingLutSize
        });

        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(urp177Body, out var urp));
        Assert.Equal(16, urp.AssetVersion);
        Assert.Single(urp.Renderers);
        Assert.Equal(1770L, urp.Renderers[0].PathId);
        Assert.True(urp.SupportsHdr);
        Assert.Equal(2, urp.MsaaSampleCount);
        Assert.Equal(125.0f, urp.ShadowDistance, 3);
        Assert.Equal(4, urp.CascadeCount);
        Assert.True(urp.SoftShadowsSupported);
        Assert.Equal(1, urp.ColorGradingMode);

        // Real Unity 6000.7/7000.0 URP 17.7 UniversalRendererData (m_PrepassLayerMask + m_ShadowmapStencil + m_TileOnlyMode).
        byte[] urd177 = BuildBytes(w =>
        {
            for (int i = 0; i < 9; i++) WritePPtr(w, 0, 10 + i); // 108B debugShaders + probeVolumeResources
            w.Write(1);
            WritePPtr(w, 0, 888);
            w.Write(1);
            w.Write(9001L);
            w.Write(0); // m_UseNativeRenderPass
            WritePPtr(w, 0, 200);
            WritePPtr(w, 0, 201);
            w.Write(4); // m_AssetVersion
            w.Write(0xFFFFFFFFu); // m_PrepassLayerMask (URP 17.7)
            w.Write(0x00000FFFu); // m_OpaqueLayerMask
            w.Write(0x000000FFu); // m_TransparentLayerMask
            w.Write(0); w.Write(0); w.Write(3); w.Write(0); w.Write(0); w.Write(0); // StencilStateData (24B)
            w.Write(1); // m_ShadowTransparentReceive
            w.Write(1); // m_RenderingMode = Deferred
            w.Write(0); // m_DepthPrimingMode
            w.Write(0); // m_CopyDepthMode
            w.Write(0); // m_DepthAttachmentFormat
            w.Write(0); // m_DepthTextureFormat
            w.Write(0); // m_ShadowmapStencil (URP 17.7)
            w.Write(1); // m_AccurateGbufferNormals
            w.Write(0); // m_IntermediateTextureMode
            w.Write(0); // m_TileOnlyMode (URP 17.7)
        });
        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(urd177, out var rd177));
        Assert.Single(rd177.RendererFeatures);
        Assert.Equal(0x00000FFFu, rd177.OpaqueLayerMask);
        Assert.Equal(0x000000FFu, rd177.TransparentLayerMask);
        Assert.Equal(1, rd177.RenderingMode);

        // Real Unity 7000.0 URP 17.7 UniversalAdditionalLightData (108B, hash 4A026ECAE3ABE6CF1BED72E39F38B01D: adds 12 PCSS fields = 48B).
        byte[] light177 = BuildBytes(w =>
        {
            w.Write(1); // m_UsePipelineSettings
            w.Write(2); // m_AdditionalLightsShadowResolutionTier
            w.Write(1); // m_CustomShadowLayers
            w.Write(1.0f); w.Write(1.0f); // m_LightCookieSize
            w.Write(0.0f); w.Write(0.0f); // m_LightCookieOffset
            w.Write(3); // m_SoftShadowQuality
            for (int i = 0; i < 12; i++) w.Write(1.0f); // 12 PCSS soft-shadow parameters (48B)
            w.Write(0x5u); // m_RenderingLayersMask
            w.Write(0x3u); // m_ShadowRenderingLayersMask
            w.Write(5);    // m_Version
            w.Write(1); w.Write(1); w.Write(1u); w.Write(1u); // legacy masks
        });
        Assert.Equal(108, light177.Length);
        Assert.True(LegacySrpStrippedDecoders.TryDecodeUrpAdditionalLightData(
            light177, out bool usePipe, out int tier, out bool customLayers, out int softQ, out uint rlm));
        Assert.True(usePipe);
        Assert.Equal(2, tier);
        Assert.True(customLayers);
        Assert.Equal(3, softQ);
        Assert.Equal(0x5u, rlm);
    }

    [Fact]
    public void Dxil_TextureGatherOpcode73_LowersToValidSpirVOpImageGather()
    {
        var program = BuildSyntheticTextureGatherComputeProgram();
        byte[] spirv = DxilToSpirVTranslator.Translate(program, VulkanShaderTargetProfile.DefaultVulkan11);
        var summary = DxilToSpirVTranslator.ValidateSpirVWords(spirv);

        Assert.True(summary.Bound > 1);
        Assert.True(summary.InstructionCount > 10);

        // Scan SPIR-V instruction stream for OpImageGather (opcode 96).
        bool foundImageGather = false;
        for (int off = 20; off + 4 <= spirv.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(off, 4));
            uint opcode = word & 0xFFFFu;
            uint count = word >> 16;
            Assert.True(count >= 1);
            if (opcode == 96u)
            {
                foundImageGather = true;
                break;
            }
            off += (int)(count * 4u);
        }
        Assert.True(foundImageGather, "Expected OpImageGather (opcode 96) in lowered SPIR-V.");
    }

    [Fact]
    public void UnityProjectExporter_OfficialSrpScriptGuidResolution_CoversVerifiedUrpHdrpAndCoreRpScripts()
    {
        // CoreRP shared across URP and HDRP
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering", "Volume", UnityProjectRenderPipelineMode.Urp, out var volUrp));
        Assert.Equal("172515602e62fb746b5d573b38a5fe58", volUrp);
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering", "Volume", UnityProjectRenderPipelineMode.Hdrp, out var volHdrp));
        Assert.Equal(volUrp, volHdrp);

        // URP official scripts verified against Unity 6000.0 package cache
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.Universal", "UniversalAdditionalCameraData", UnityProjectRenderPipelineMode.Urp, out var urpCam));
        Assert.Equal("a79441f348de89743a2939f4d699eac1", urpCam);
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.Universal", "UniversalAdditionalLightData", UnityProjectRenderPipelineMode.Urp, out var urpLight));
        Assert.Equal("474bcb49853aa07438625e644c072ee6", urpLight);
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.Universal", "DecalProjector", UnityProjectRenderPipelineMode.Urp, out var urpDecal));
        Assert.Equal("0777d029ed3dffa4692f417d4aba19ca", urpDecal);

        // HDRP official scripts verified against Unity 6000.0 package cache
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.HighDefinition", "HDAdditionalCameraData", UnityProjectRenderPipelineMode.Hdrp, out var hdrpCam));
        Assert.Equal("23c1ce4fb46143f46bc5cb5224c934f6", hdrpCam);
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.HighDefinition", "HDAdditionalLightData", UnityProjectRenderPipelineMode.Hdrp, out var hdrpLight));
        Assert.Equal("7a68c43fe1f2a47cfa234b5eeaa98012", hdrpLight);
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.HighDefinition", "DecalProjector", UnityProjectRenderPipelineMode.Hdrp, out var hdrpDecal));
        Assert.Equal("f19d9143a39eb3b46bc4563e9889cfbd", hdrpDecal);
        Assert.True(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.HighDefinition", "CustomPassVolume", UnityProjectRenderPipelineMode.Hdrp, out var hdrpCp));
        Assert.Equal("26d6499a6bd256e47b859377446493a1", hdrpCp);

        // Cross-pipeline isolation: URP script must not resolve as official inside HDRP target and vice-versa.
        Assert.False(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.Universal", "UniversalAdditionalCameraData", UnityProjectRenderPipelineMode.Hdrp, out _));
        Assert.False(UnityProjectExporterService.TryResolveOfficialSrpScriptGuid(
            "UnityEngine.Rendering.HighDefinition", "HDAdditionalCameraData", UnityProjectRenderPipelineMode.Urp, out _));
    }

    private static byte[] BuildFormat26SharedTypeTreeFile(string unityVersion, string assetName, string textContent)
    {
        Guid sharedStringHash = new("11223344-5566-7788-99AA-BBCCDDEEFF00");
        byte[] sharedBlock = BuildTthm33Block(
            [
                (0, 0, "string", "Base", -1, 0, 0x8000, 0UL),
                (1, 1, "Array", "Array", -1, 1, 0x4001, 0UL),
                (2, 0, "int", "size", 4, 2, 0, 0UL),
                (2, 0, "char", "data", 1, 3, 0, 0UL)
            ],
            []);
        byte[] rootBlock = BuildTthm33Block(
            [
                (0, 0, "TextAsset", "Base", -1, 0, 0x8000, 0UL),
                (1, 0x20, "string", "m_Name", -1, 1, 0x8000, 0UL),
                (1, 0x20, "string", "m_Script", -1, 2, 0x8000, 0UL)
            ],
            [sharedStringHash]);

        byte[] objData = BuildBytes(w =>
        {
            WriteAlignedString(w, assetName);
            WriteAlignedString(w, textContent);
        });

        byte[] metadata = BuildBytes(w =>
        {
            w.Write(Encoding.ASCII.GetBytes(unityVersion));
            w.Write((byte)0);
            w.Write(19); // BuildTarget.StandaloneWindows64
            w.Write((byte)1); // m_EnableTypeTree = true
            w.Write(1); // typeCount
            // SerializedType[0] TextAsset (49)
            w.Write(49);
            w.Write((byte)0); // isStripped
            w.Write((short)-1); // scriptTypeIndex
            w.Write(new byte[16]); // m_OldTypeHash
            w.Write(new byte[16]); // m_TypeTreeHash
            w.Write((uint)rootBlock.Length);
            w.Write(rootBlock);
            w.Write(0); // m_TypeDependencies.Count
            // Objects
            w.Write(1); // objectCount
            while ((w.BaseStream.Position & 3) != 0) w.Write((byte)0);
            w.Write(1L); // m_PathID
            w.Write(0L); // byteStart
            w.Write((uint)objData.Length); // byteSize
            w.Write(0); // typeID
            // Scripts, Externals, RefTypes
            w.Write(0);
            w.Write(0);
            w.Write(0);
            // SharedTypeTrees
            w.Write(1);
            w.Write(sharedStringHash.ToByteArray());
            w.Write((uint)sharedBlock.Length);
            w.Write(sharedBlock);
            // userInformation
            w.Write((byte)0);
        });

        long dataOffset = ((48L + metadata.Length) + 15L) & ~15L;
        long fileSize = dataOffset + objData.Length;
        byte[] file = new byte[fileSize];
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8, 4), 26u);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(20, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(24, 8), fileSize);
        BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(32, 8), dataOffset);
        Buffer.BlockCopy(metadata, 0, file, 48, metadata.Length);
        Buffer.BlockCopy(objData, 0, file, (int)dataOffset, objData.Length);
        return file;
    }

    private static byte[] BuildTthm33Block(
        (byte Level, byte Flags, string Type, string Name, int ByteSize, int Index, int MetaFlags, ulong RefHash)[] nodes,
        Guid[] refHashes)
    {
        using var strMs = new MemoryStream();
        var offsets = new (uint TypeOff, uint NameOff)[nodes.Length];
        uint AddStr(string s)
        {
            uint off = (uint)strMs.Position;
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            strMs.Write(utf8, 0, utf8.Length);
            strMs.WriteByte(0);
            return off;
        }
        for (int i = 0; i < nodes.Length; i++)
        {
            offsets[i] = (AddStr(nodes[i].Type), AddStr(nodes[i].Name));
        }
        byte[] strBytes = strMs.ToArray();

        return BuildBytes(w =>
        {
            w.Write(0x7474686Du); // 'tthm'
            w.Write(33u);         // data version 33 (Unity 6000.7 format 26)
            w.Write(nodes.Length);
            w.Write(strBytes.Length);
            for (int i = 0; i < nodes.Length; i++)
            {
                w.Write((ushort)1);
                w.Write(nodes[i].Level);
                w.Write(nodes[i].Flags);
                w.Write(offsets[i].TypeOff);
                w.Write(offsets[i].NameOff);
                w.Write(nodes[i].ByteSize);
                w.Write(nodes[i].Index);
                w.Write(nodes[i].MetaFlags);
                w.Write(nodes[i].RefHash);
            }
            w.Write(strBytes);
            w.Write(refHashes.Length);
            for (int i = 0; i < refHashes.Length; i++)
            {
                w.Write(refHashes[i].ToByteArray());
            }
        });
    }

    private static DxilProgram BuildSyntheticTextureGatherComputeProgram()
    {
        var mod = new LlvmModule();
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });                                     // 0
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });                    // 1
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });                   // 2
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Float });                                    // 3
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Struct, Name = "dx.types.Handle" });         // 4
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Struct, Name = "dx.types.ResRet.f32", MemberTypeIds = [3, 3, 3, 3, 2] }); // 5
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Function, ReturnTypeId = 0 });               // 6

        var fn = new LlvmFunction { Id = 0, TypeId = 6, FunctionTypeId = 6, Name = "CSGather", IsDeclaration = false };
        int AddVal(LlvmValue v) { v.Id = fn.LocalValues.Count; fn.LocalValues.Add(v); return v.Id; }

        int fCreateHandle = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.createHandle" });
        int fGather = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.textureGather.f32" });
        int c57 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 57 });
        int c73 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 73 });
        int c0 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 0 });
        int c3 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 3 }); // Sampler class
        int cFalse = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 1, SignedValue = 0 });
        int cHalf = AddVal(new LlvmConstantFloat { Kind = LlvmValueKind.ConstantFloat, TypeId = 3, RawBits = BitConverter.SingleToUInt32Bits(0.5f) });
        int cUndefF = AddVal(new LlvmValue { Kind = LlvmValueKind.ConstantUndef, TypeId = 3 });
        int cUndefI = AddVal(new LlvmValue { Kind = LlvmValueKind.ConstantUndef, TypeId = 2 });

        var bb = new LlvmBasicBlock { Index = 0, Name = "entry" };
        int EmitCall(int callee, int retTy, params int[] ops)
        {
            var inst = new LlvmInstruction { Kind = LlvmValueKind.Instruction, InstKind = LlvmInstKind.Call, TypeId = retTy, CalleeValueId = callee, OperandValueIds = ops };
            int id = AddVal(inst);
            bb.Instructions.Add(inst);
            return id;
        }

        int srvH = EmitCall(fCreateHandle, 4, c57, c0, c0, c0, cFalse);
        int smpH = EmitCall(fCreateHandle, 4, c57, c3, c0, c0, cFalse);
        _ = EmitCall(fGather, 5, c73, srvH, smpH, cHalf, cHalf, cUndefF, cUndefF, cUndefI, cUndefI, c0);
        var ret = new LlvmInstruction { Kind = LlvmValueKind.Instruction, InstKind = LlvmInstKind.Ret, TypeId = 0 };
        AddVal(ret);
        bb.Instructions.Add(ret);

        fn.BasicBlocks.Add(bb);
        mod.Functions.Add(fn);

        var srvDecl = new DxilResourceDecl(
            DxilResourceClass.Srv, 0, "g_SrcTex", 0, 0, 1, DxilResourceKind.Texture2D, 0,
            DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []);
        var smpDecl = new DxilResourceDecl(
            DxilResourceClass.Sampler, 0, "g_PointClamp", 0, 0, 1, DxilResourceKind.Sampler, 0,
            DxilComponentType.Invalid, false, false, false, 0, 0, DxilSamplerKind.Default, []);
        var header = new DxilProgramHeader(DxilShaderKind.Compute, 6, 0, 16, 1, 0, 16, 4);
        var container = new DxilContainer(header, [], [], [], [], null, null, null, 0UL, null);
        var refl = new DxilReflectionInfo(
            DxilShaderKind.Compute, DxbcShaderStage.Compute, 6, 0, 1, 0, "CSGather", 8, 8, 1,
            0UL, [], [], [], [], [srvDecl], [], [smpDecl]);
        return new DxilProgram(container, mod, fn, refl);
    }

    private static byte[] BuildBytes(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        write(w);
        w.Flush();
        return ms.ToArray();
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        w.Write(utf8.Length);
        w.Write(utf8);
        int pad = (4 - (utf8.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WriteScalableIntSetting(BinaryWriter w, int r0, int r1, int r2, int r3)
    {
        w.Write(4);
        w.Write(r0);
        w.Write(r1);
        w.Write(r2);
        w.Write(r3);
        WriteAlignedString(w, "schema");
    }

    private static void WriteIntParam(BinaryWriter w, bool ov, int val)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val);
    }

    private static void WriteFloatParam(BinaryWriter w, bool ov, float val)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val);
    }

    private static void WriteBoolParam(BinaryWriter w, bool ov, bool val)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val ? 1 : 0);
    }

    private static void WriteMinFloat8(BinaryWriter w, bool ov, float val, float min)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val);
        w.Write(min);
    }

    private static void WriteMinInt8(BinaryWriter w, bool ov, int val, int min)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val);
        w.Write(min);
    }

    private static void WriteClampedFloat8(BinaryWriter w, bool ov, float val, float min, float max)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val);
        w.Write(min);
        w.Write(max);
    }

    private static void WriteClampedInt8(BinaryWriter w, bool ov, int val, int min, int max)
    {
        w.Write(ov ? 1 : 0);
        w.Write(val);
        w.Write(min);
        w.Write(max);
    }
}
