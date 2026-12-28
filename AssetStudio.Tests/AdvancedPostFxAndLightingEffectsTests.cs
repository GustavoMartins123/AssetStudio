#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class AdvancedPostFxAndLightingEffectsTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<bool> D3D11Supported = new(() =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());

    private static readonly Lazy<bool> VulkanSupported = new(() =>
        VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false)
        || VulkanPreviewDevice.IsAvailable(out _, forceSoftware: true));

    private static IShaderPreviewDevice? TryCreateDevice(bool vulkan)
    {
        if (!vulkan)
        {
            return D3D11Supported.Value ? new D3D11PreviewDevice() : null;
        }
        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
        {
            return new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false));
        }
        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: true))
        {
            return new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: true));
        }
        return null;
    }

    // =========================================================================
    // 1. DXBC Checksum & Vulkan SPIR-V Translation Verification (All 10 Shaders)
    // =========================================================================

    [Fact]
    public void AllAdvancedEffectShaders_HaveValidDxbcChecksumsAndTranslateToValidSpirV()
    {
        Assert.Equal(10, AdvancedPostFxShaders.AllShaders.Length);
        Span<byte> expectedDigest = stackalloc byte[16];

        foreach (var (name, kind, bytecode) in AdvancedPostFxShaders.AllShaders)
        {
            Assert.True(bytecode.Length >= 32, $"{name}: bytecode too short ({bytecode.Length} bytes).");
            Assert.Equal((byte)'D', bytecode[0]);
            Assert.Equal((byte)'X', bytecode[1]);
            Assert.Equal((byte)'B', bytecode[2]);
            Assert.Equal((byte)'C', bytecode[3]);

            UrpRenderPipelineProvider.ComputeDxbcChecksum(bytecode, expectedDigest);
            Assert.True(bytecode.AsSpan(4, 16).SequenceEqual(expectedDigest), $"{name}: invalid DXBC MD5 checksum.");

            var prog = DxbcParser.Parse(bytecode);
            var expectedStage = kind == ShaderPreviewProgramKind.Compute
                ? DxbcShaderStage.Compute
                : DxbcShaderStage.Pixel;
            Assert.Equal(expectedStage, prog.Stage);

            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, VulkanShaderTargetProfile.DefaultVulkan11);
            Assert.True(spv.Length >= 20 && (spv.Length & 3) == 0, $"{name}: invalid SPIR-V length ({spv.Length}).");
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(spv.AsSpan(0, 4));
            Assert.Equal(0x07230203u, magic);

            _output.WriteLine($"{name}: DXBC={bytecode.Length}B, SPIR-V={spv.Length}B OK");
        }
    }

    // =========================================================================
    // 2. Volume Settings Parsing (TypeTree + Stripped Binary) & Evaluation
    // =========================================================================

    [Fact]
    public void VolumeFieldParsers_ExtractAllSecondaryPostFxSsrAndVolumetricFogFromTypeTree()
    {
        const string urpNs = "UnityEngine.Rendering.Universal";
        const string hdrpNs = "UnityEngine.Rendering.HighDefinition";

        AdvancedDofOverride? dof = null;
        AdvancedMotionBlurOverride? mb = null;
        AdvancedChromaticAberrationOverride? ca = null;
        AdvancedFilmGrainOverride? fg = null;
        AdvancedLensDistortionOverride? ld = null;
        AdvancedSplitToningOverride? st = null;
        Scene3DUrpWhiteBalanceOverride? wb = null;
        Scene3DUrpLiftGammaGainOverride? lgg = null;
        Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
        AdvancedSsrOverride? ssr = null;
        AdvancedVolumetricFogOverride? vf = null;

        bool ReadField(string ns, string cls, IDictionary fields) =>
            AdvancedSceneEffectsReader.TryReadVolumeComponentFromFields(
                ns, cls, fields,
                ref dof, ref mb, ref ca, ref fg, ref ld, ref st, ref wb, ref lgg, ref smh, ref ssr, ref vf);

        Assert.True(ReadField(urpNs, "DepthOfField", new Hashtable
        {
            ["active"] = true,
            ["mode"] = Param(2),
            ["gaussianStart"] = Param(8f),
            ["gaussianEnd"] = Param(24f),
            ["gaussianMaxRadius"] = Param(1.25f),
            ["focusDistance"] = Param(6.5f),
            ["focalLength"] = Param(85f),
            ["aperture"] = Param(2.8f),
            ["nearFocusStart"] = Param(0.5f),
            ["nearFocusEnd"] = Param(2.5f),
            ["farFocusStart"] = Param(12f),
            ["farFocusEnd"] = Param(30f),
            ["nearMaxBlur"] = Param(5f),
            ["farMaxBlur"] = Param(10f)
        }));
        Assert.NotNull(dof);
        Assert.Equal(AdvancedDofMode.Bokeh, dof!.Mode);
        Assert.Equal(6.5f, dof.FocusDistance);
        Assert.Equal(85f, dof.FocalLength);
        Assert.Equal(2.8f, dof.Aperture);
        Assert.Equal(10f, dof.FarMaxBlur);

        Assert.True(ReadField(urpNs, "MotionBlur", new Hashtable
        {
            ["active"] = true,
            ["intensity"] = Param(0.75f),
            ["clamp"] = Param(0.08f),
            ["minimumVelocity"] = Param(0.005f),
            ["quality"] = Param(2)
        }));
        Assert.NotNull(mb);
        Assert.Equal(0.75f, mb!.Intensity);
        Assert.Equal(0.08f, mb.Clamp);
        Assert.Equal(2, mb.Quality);

        Assert.True(ReadField(hdrpNs, "ChromaticAberration", new Hashtable
        {
            ["active"] = true,
            ["intensity"] = Param(0.6f),
            ["maxSamples"] = Param(6)
        }));
        Assert.NotNull(ca);
        Assert.Equal(0.6f, ca!.Intensity);
        Assert.Equal(6, ca.MaxSamples);

        Assert.True(ReadField(urpNs, "FilmGrain", new Hashtable
        {
            ["active"] = true,
            ["type"] = Param((int)AdvancedFilmGrainType.Large01),
            ["intensity"] = Param(0.55f),
            ["response"] = Param(0.7f)
        }));
        Assert.NotNull(fg);
        Assert.Equal(AdvancedFilmGrainType.Large01, fg!.Type);
        Assert.Equal(0.55f, fg.Intensity);
        Assert.Equal(0.7f, fg.Response);

        Assert.True(ReadField(urpNs, "LensDistortion", new Hashtable
        {
            ["active"] = true,
            ["intensity"] = Param(-0.45f),
            ["xMultiplier"] = Param(0.9f),
            ["yMultiplier"] = Param(0.85f),
            ["center"] = Vec2Param(0.45f, 0.55f),
            ["scale"] = Param(1.1f)
        }));
        Assert.NotNull(ld);
        Assert.Equal(-0.45f, ld!.Intensity);
        Assert.Equal(new Vec2(0.45f, 0.55f), ld.Center);
        Assert.Equal(1.1f, ld.Scale);

        Assert.True(ReadField(hdrpNs, "SplitToning", new Hashtable
        {
            ["active"] = true,
            ["shadows"] = ColorParam(0.2f, 0.35f, 0.8f),
            ["highlights"] = ColorParam(0.9f, 0.7f, 0.3f),
            ["balance"] = Param(25f)
        }));
        Assert.NotNull(st);
        Assert.Equal(new Vec3(0.2f, 0.35f, 0.8f), st!.ShadowsColor);
        Assert.Equal(new Vec3(0.9f, 0.7f, 0.3f), st.HighlightsColor);
        Assert.Equal(25f, st.Balance);

        Assert.True(ReadField(hdrpNs, "WhiteBalance", new Hashtable
        {
            ["active"] = true,
            ["temperature"] = Param(35f),
            ["tint"] = Param(-12f)
        }));
        Assert.NotNull(wb);
        Assert.Equal(35f, wb!.Temperature);
        Assert.Equal(-12f, wb.Tint);

        Assert.True(ReadField(hdrpNs, "LiftGammaGain", new Hashtable
        {
            ["active"] = true,
            ["lift"] = Vec4Param(1.1f, 0.9f, 0.8f, 0.05f),
            ["gamma"] = Vec4Param(1.0f, 1.05f, 0.95f, 0f),
            ["gain"] = Vec4Param(1.2f, 1.0f, 0.9f, 0.1f)
        }));
        Assert.NotNull(lgg);
        Assert.Equal(new Vec4(1.1f, 0.9f, 0.8f, 0.05f), lgg!.Lift);

        Assert.True(ReadField(hdrpNs, "ShadowsMidtonesHighlights", new Hashtable
        {
            ["active"] = true,
            ["shadows"] = Vec4Param(0.8f, 0.9f, 1.2f, 0f),
            ["midtones"] = Vec4Param(1.0f, 1.0f, 1.0f, 0f),
            ["highlights"] = Vec4Param(1.2f, 1.1f, 0.85f, 0f),
            ["shadowsStart"] = Param(0.05f),
            ["shadowsEnd"] = Param(0.35f),
            ["highlightsStart"] = Param(0.6f),
            ["highlightsEnd"] = Param(0.95f)
        }));
        Assert.NotNull(smh);
        Assert.Equal(0.35f, smh!.ShadowsEnd);
        Assert.Equal(0.6f, smh.HighlightsStart);

        Assert.True(ReadField(hdrpNs, "ScreenSpaceReflection", new Hashtable
        {
            ["active"] = true,
            ["enabled"] = Param(true),
            ["m_MaxMixedRaySteps"] = Param(48),
            ["minSmoothness"] = Param(0.4f),
            ["smoothnessFadeStart"] = Param(0.65f),
            ["depthBufferThickness"] = Param(0.12f),
            ["screenFadeDistance"] = Param(0.15f)
        }));
        Assert.NotNull(ssr);
        Assert.True(ssr!.Enabled);
        Assert.Equal(48, ssr.MaxRaySteps);
        Assert.Equal(0.12f, ssr.ObjectThickness);

        Assert.True(ReadField(hdrpNs, "Fog", new Hashtable
        {
            ["active"] = true,
            ["enabled"] = Param(true),
            ["enableVolumetricFog"] = Param(true),
            ["meanFreePath"] = Param(45f),
            ["anisotropy"] = Param(0.65f),
            ["albedo"] = ColorParam(0.8f, 0.9f, 1.0f),
            ["baseHeight"] = Param(2f),
            ["maximumHeight"] = Param(38f),
            ["depthExtent"] = Param(96f),
            ["sliceDistributionUniformity"] = Param(0.6f),
            ["globalLightProbeDimmer"] = Param(1.2f)
        }));
        Assert.NotNull(vf);
        Assert.True(vf!.EnableVolumetricFog);
        Assert.Equal(45f, vf.MeanFreePath);
        Assert.Equal(0.65f, vf.Anisotropy);
        Assert.Equal(96f, vf.DepthExtent);
    }

    [Fact]
    public void StrippedBinaryParsers_DecodeUrpPayloadsAndFailClosedOnMalformedBytes()
    {
        const string urpNs = "UnityEngine.Rendering.Universal";
        AdvancedDofOverride? dof = null;
        AdvancedMotionBlurOverride? mb = null;
        AdvancedChromaticAberrationOverride? ca = null;
        AdvancedFilmGrainOverride? fg = null;
        AdvancedLensDistortionOverride? ld = null;
        AdvancedSplitToningOverride? st = null;
        Scene3DUrpWhiteBalanceOverride? wb = null;
        Scene3DUrpLiftGammaGainOverride? lgg = null;
        Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
        AdvancedSsrOverride? ssr = null;
        AdvancedVolumetricFogOverride? vf = null;

        bool ReadBin(string cls, ReadOnlySpan<byte> buf) =>
            AdvancedSceneEffectsReader.TryReadStrippedVolumeComponent(
                urpNs, cls, buf,
                ref dof, ref mb, ref ca, ref fg, ref ld, ref st, ref wb, ref lgg, ref smh, ref ssr, ref vf);

        // DepthOfField stripped binary (92 bytes)
        byte[] dofBuf = new byte[92];
        int p = 0;
        WriteAlignedBool(dofBuf, ref p, true);
        WriteIntParam(dofBuf, ref p, true, 2);
        WriteFloatParam(dofBuf, ref p, true, 5f);
        WriteFloatParam(dofBuf, ref p, true, 25f);
        WriteFloatParam(dofBuf, ref p, true, 1.2f);
        WriteBoolParam(dofBuf, ref p, false, false);
        WriteFloatParam(dofBuf, ref p, true, 7.5f);
        WriteFloatParam(dofBuf, ref p, true, 2.0f);
        WriteFloatParam(dofBuf, ref p, true, 70f);
        WriteIntParam(dofBuf, ref p, false, 5);
        WriteFloatParam(dofBuf, ref p, false, 1f);
        WriteFloatParam(dofBuf, ref p, false, 0f);
        Assert.True(ReadBin("DepthOfField", dofBuf));
        Assert.NotNull(dof);
        Assert.Equal(AdvancedDofMode.Bokeh, dof!.Mode);
        Assert.Equal(7.5f, dof.FocusDistance);
        Assert.Equal(2.0f, dof.Aperture);
        Assert.Equal(70f, dof.FocalLength);

        // MotionBlur stripped binary (36 bytes)
        byte[] mbBuf = new byte[36];
        p = 0;
        WriteAlignedBool(mbBuf, ref p, true);
        WriteIntParam(mbBuf, ref p, true, 0);
        WriteIntParam(mbBuf, ref p, true, 2);
        WriteFloatParam(mbBuf, ref p, true, 0.85f);
        WriteFloatParam(mbBuf, ref p, true, 0.06f);
        Assert.True(ReadBin("MotionBlur", mbBuf));
        Assert.NotNull(mb);
        Assert.Equal(0.85f, mb!.Intensity);
        Assert.Equal(0.06f, mb.Clamp);

        // ChromaticAberration stripped binary (12 bytes)
        byte[] caBuf = new byte[12];
        p = 0;
        WriteAlignedBool(caBuf, ref p, true);
        WriteFloatParam(caBuf, ref p, true, 0.42f);
        Assert.True(ReadBin("ChromaticAberration", caBuf));
        Assert.NotNull(ca);
        Assert.Equal(0.42f, ca!.Intensity);

        // LensDistortion stripped binary (48 bytes)
        byte[] ldBuf = new byte[48];
        p = 0;
        WriteAlignedBool(ldBuf, ref p, true);
        WriteFloatParam(ldBuf, ref p, true, -0.55f);
        WriteFloatParam(ldBuf, ref p, true, 0.8f);
        WriteFloatParam(ldBuf, ref p, true, 0.9f);
        WriteVec2Param(ldBuf, ref p, true, new Vec2(0.5f, 0.5f));
        WriteFloatParam(ldBuf, ref p, true, 1.05f);
        Assert.True(ReadBin("LensDistortion", ldBuf));
        Assert.NotNull(ld);
        Assert.Equal(-0.55f, ld!.Intensity);
        Assert.Equal(1.05f, ld.Scale);

        // SplitToning stripped binary (52 bytes)
        byte[] stBuf = new byte[52];
        p = 0;
        WriteAlignedBool(stBuf, ref p, true);
        WriteColorParam(stBuf, ref p, true, new Vec3(0.25f, 0.4f, 0.9f));
        WriteColorParam(stBuf, ref p, true, new Vec3(0.95f, 0.75f, 0.35f));
        WriteFloatParam(stBuf, ref p, true, -20f);
        Assert.True(ReadBin("SplitToning", stBuf));
        Assert.NotNull(st);
        Assert.Equal(new Vec3(0.25f, 0.4f, 0.9f), st!.ShadowsColor);
        Assert.Equal(-20f, st.Balance);

        // Fail-closed checks on truncated / invalid bool payloads
        dof = null; mb = null; ca = null; ld = null; st = null;
        Assert.False(ReadBin("DepthOfField", dofBuf.AsSpan(0, 16)));
        Assert.False(ReadBin("MotionBlur", mbBuf.AsSpan(0, 8)));
        Assert.False(ReadBin("ChromaticAberration", [0x05, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0x80, 0x3F]));
        Assert.False(ReadBin("LensDistortion", ldBuf.AsSpan(0, 12)));
        Assert.False(ReadBin("SplitToning", stBuf.AsSpan(0, 20)));
    }

    [Fact]
    public void StrippedBinaryParsers_CorruptMidPayloadOverrideByte_FailsClosedImmediately()
    {
        const string urpNs = "UnityEngine.Rendering.Universal";
        const string hdrpNs = "UnityEngine.Rendering.HighDefinition";
        AdvancedDofOverride? dof = null;
        AdvancedMotionBlurOverride? mb = null;
        AdvancedChromaticAberrationOverride? ca = null;
        AdvancedFilmGrainOverride? fg = null;
        AdvancedLensDistortionOverride? ld = null;
        AdvancedSplitToningOverride? st = null;
        Scene3DUrpWhiteBalanceOverride? wb = null;
        Scene3DUrpLiftGammaGainOverride? lgg = null;
        Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
        AdvancedSsrOverride? ssr = null;
        AdvancedVolumetricFogOverride? vf = null;

        bool ReadBin(string ns, string cls, ReadOnlySpan<byte> buf) =>
            AdvancedSceneEffectsReader.TryReadStrippedVolumeComponent(
                ns, cls, buf,
                ref dof, ref mb, ref ca, ref fg, ref ld, ref st, ref wb, ref lgg, ref smh, ref ssr, ref vf);

        // FilmGrain: valid active=1, corrupt override byte 0x05 on 'type' (offset 4), followed by valid intensity=0.75 & response=0.5
        byte[] fgCorrupt = new byte[28];
        int p = 0;
        WriteAlignedBool(fgCorrupt, ref p, true);
        WriteIntParam(fgCorrupt, ref p, true, 1);
        WriteFloatParam(fgCorrupt, ref p, true, 0.75f);
        WriteFloatParam(fgCorrupt, ref p, true, 0.5f);
        fgCorrupt[4] = 0x05; // corrupt mid-payload overrideState before valid intensity/response
        Assert.False(ReadBin(urpNs, "FilmGrain", fgCorrupt));
        Assert.Null(fg);

        // LensDistortion: valid intensity=-0.4, corrupt overrideState 0x05 on xMultiplier (offset 12), followed by valid yMult/center/scale
        byte[] ldCorrupt = new byte[48];
        p = 0;
        WriteAlignedBool(ldCorrupt, ref p, true);
        WriteFloatParam(ldCorrupt, ref p, true, -0.4f);
        WriteFloatParam(ldCorrupt, ref p, true, 1.0f);
        WriteFloatParam(ldCorrupt, ref p, true, 1.0f);
        WriteVec2Param(ldCorrupt, ref p, true, new Vec2(0.5f, 0.5f));
        WriteFloatParam(ldCorrupt, ref p, true, 1.1f);
        ldCorrupt[12] = 0x05;
        Assert.False(ReadBin(urpNs, "LensDistortion", ldCorrupt));
        Assert.Null(ld);

        // DepthOfField: valid mode=Bokeh, corrupt highQualitySampling overrideState (offset 36), followed by valid focusDistance/aperture/focalLength
        byte[] dofCorrupt = new byte[92];
        p = 0;
        WriteAlignedBool(dofCorrupt, ref p, true);
        WriteIntParam(dofCorrupt, ref p, true, 2);
        WriteFloatParam(dofCorrupt, ref p, true, 5f);
        WriteFloatParam(dofCorrupt, ref p, true, 25f);
        WriteFloatParam(dofCorrupt, ref p, true, 1.0f);
        WriteBoolParam(dofCorrupt, ref p, false, false);
        WriteFloatParam(dofCorrupt, ref p, true, 6.0f);
        WriteFloatParam(dofCorrupt, ref p, true, 2.8f);
        WriteFloatParam(dofCorrupt, ref p, true, 50f);
        WriteIntParam(dofCorrupt, ref p, false, 5);
        WriteFloatParam(dofCorrupt, ref p, false, 1f);
        WriteFloatParam(dofCorrupt, ref p, false, 0f);
        dofCorrupt[36] = 0x05;
        Assert.False(ReadBin(urpNs, "DepthOfField", dofCorrupt));
        Assert.Null(dof);

        // HDRP Fog: corrupt overrideState inside skipped color param (offset 28) followed by valid volumetric fog fields
        byte[] fogCorrupt = new byte[184];
        p = 0;
        WriteAlignedBool(fogCorrupt, ref p, true);          // active (4)
        WriteIntParam(fogCorrupt, ref p, false, 1);         // quality (8) -> 12
        WriteBoolParam(fogCorrupt, ref p, true, true);      // enabled (8) -> 20
        WriteIntParam(fogCorrupt, ref p, false, 0);         // colorMode (8) -> 28
        WriteColorParam(fogCorrupt, ref p, false, Vec3.One);// color (20) -> 48
        WriteColorParam(fogCorrupt, ref p, false, Vec3.One);// tint (20) -> 68
        WriteFloatParam(fogCorrupt, ref p, true, 500f);     // maxFogDist (8) -> 76
        WriteFloatParam(fogCorrupt, ref p, false, 0f);      // mipMax (8) -> 84
        WriteFloatParam(fogCorrupt, ref p, false, 0f);      // mipNear (8) -> 92
        WriteFloatParam(fogCorrupt, ref p, false, 100f);    // mipFar (8) -> 100
        WriteFloatParam(fogCorrupt, ref p, true, 0f);       // baseH (8) -> 108
        WriteFloatParam(fogCorrupt, ref p, true, 20f);      // maxH (8) -> 116
        WriteFloatParam(fogCorrupt, ref p, true, 18f);      // mfp (8) -> 124
        WriteBoolParam(fogCorrupt, ref p, true, true);      // enableVolumetricFog (8) -> 132
        WriteColorParam(fogCorrupt, ref p, true, Vec3.One); // albedo (20) -> 152
        WriteFloatParam(fogCorrupt, ref p, true, 1f);       // probeDimmer (8) -> 160
        WriteFloatParam(fogCorrupt, ref p, true, 64f);      // depthExtent (8) -> 168
        WriteFloatParam(fogCorrupt, ref p, true, 0.5f);     // sliceUniformity (8) -> 176
        WriteFloatParam(fogCorrupt, ref p, true, 0.6f);     // anisotropy (8) -> 184
        Assert.True(ReadBin(hdrpNs, "Fog", fogCorrupt));
        Assert.NotNull(vf);

        vf = null;
        fogCorrupt[28] = 0x05; // corrupt color.m_OverrideState
        Assert.False(ReadBin(hdrpNs, "Fog", fogCorrupt));
        Assert.Null(vf);
    }

    [Fact]
    public void AdaptiveProbeVolume_RealUnityProbeVolumeWithOnlySize_FailsClosed()
    {
        // Real Unity ProbeVolume components carry 'size' (and mode/flags) but store baked SH in ProbeVolumeBakingSet, never shL0.
        var realProbeVolumeFields = new Hashtable
        {
            ["mode"] = 0,
            ["size"] = new Hashtable { ["x"] = 20f, ["y"] = 10f, ["z"] = 20f },
            ["overrideRendererFilters"] = false,
            ["minRendererVolumeSize"] = 0.1f,
            ["globalVolume"] = false
        };

        Assert.False(AdvancedSceneEffectsReader.TryReadAdaptiveProbeVolumeFromFields(
            new Vec3(1f, 2f, 3f),
            realProbeVolumeFields,
            out var apvData,
            out var sample));
        Assert.Null(apvData);
        Assert.Null(sample);

        // When an explicit shL0 payload IS present, it succeeds and preserves exact values (no fabricated gray).
        var explicitShFields = new Hashtable
        {
            ["size"] = new Hashtable { ["x"] = 20f, ["y"] = 10f, ["z"] = 20f },
            ["shL0"] = new Hashtable { ["x"] = 0.85f, ["y"] = 0.30f, ["z"] = 0.15f },
            ["shL1Y"] = new Hashtable { ["x"] = 0.10f, ["y"] = 0.05f, ["z"] = 0.02f }
        };
        Assert.True(AdvancedSceneEffectsReader.TryReadAdaptiveProbeVolumeFromFields(
            new Vec3(1f, 2f, 3f),
            explicitShFields,
            out apvData,
            out sample));
        Assert.Null(apvData);
        Assert.True(sample.HasValue);
        Assert.Equal(new Vec3(0.85f, 0.30f, 0.15f), sample!.Value.L0);
        Assert.Equal(new Vec3(0.10f, 0.05f, 0.02f), sample.Value.L1Y);
    }

    [Fact]
    public void LocalVolumeReader_ExtractsBoxSphereCapsuleColliders_AndFailsClosedWithoutColliders()
    {
        // 1. Direct collider shape decoding across Box, Sphere, Capsule under translated/scaled world matrix
        var world = Mat4.CreateScale(2f, 2f, 2f) * Mat4.CreateTranslation(10f, 0f, 0f);
        var boxFields = new Hashtable
        {
            ["m_Enabled"] = true,
            ["m_Center"] = new Hashtable { ["x"] = 0f, ["y"] = 0f, ["z"] = 0f },
            ["m_Size"] = new Hashtable { ["x"] = 4f, ["y"] = 2f, ["z"] = 4f }
        };
        Assert.True(AdvancedSceneEffectsReader.TryReadColliderShape(world, ClassIDType.BoxCollider, boxFields, out var boxShape));
        Assert.Equal(new Vec3(10f, 0f, 0f), boxShape.Center);
        Assert.Equal(new Vec3(4f, 2f, 4f), boxShape.Extents);
        Assert.Equal(0f, boxShape.Radius);

        var sphereFields = new Hashtable
        {
            ["m_Enabled"] = true,
            ["m_Center"] = new Hashtable { ["x"] = 1f, ["y"] = 0f, ["z"] = 0f },
            ["m_Radius"] = 3f
        };
        Assert.True(AdvancedSceneEffectsReader.TryReadColliderShape(world, ClassIDType.SphereCollider, sphereFields, out var sphereShape));
        Assert.Equal(new Vec3(12f, 0f, 0f), sphereShape.Center);
        Assert.Equal(6f, sphereShape.Radius);

        var capsuleFields = new Hashtable
        {
            ["m_Enabled"] = true,
            ["m_Center"] = new Hashtable { ["x"] = 0f, ["y"] = 0f, ["z"] = 0f },
            ["m_Radius"] = 1f,
            ["m_Height"] = 6f,
            ["m_Direction"] = 1
        };
        Assert.True(AdvancedSceneEffectsReader.TryReadColliderShape(world, ClassIDType.CapsuleCollider, capsuleFields, out var capShape));
        Assert.Equal(2f, capShape.Radius);
        Assert.Equal(new Vec3(0f, 4f, 0f), capShape.Extents);

        // 2. End-to-end AdvancedSceneEffectsReader.ReadFromFiles with stripped local Volumes + colliders
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0");

        var volScript = AddMonoScript(file, 10L, "UnityEngine.Rendering", "Volume");
        var profScript = AddMonoScript(file, 11L, "UnityEngine.Rendering", "VolumeProfile");
        var caScript = AddMonoScript(file, 12L, "UnityEngine.Rendering.Universal", "ChromaticAberration");

        // Stripped ChromaticAberration component (12B: active=1, intensity override=1, val=0.75)
        byte[] caBody = new byte[12];
        int cp = 0;
        WriteAlignedBool(caBody, ref cp, true);
        WriteFloatParam(caBody, ref cp, true, 0.75f);
        RegisterRawMonoBehaviour(file, 20L, 0L, caScript.m_PathID, "CA", caBody);

        // Stripped VolumeProfile pointing to CA (#20)
        byte[] profBody = new byte[4 + 12];
        BinaryPrimitives.WriteInt32LittleEndian(profBody.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(profBody.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteInt64LittleEndian(profBody.AsSpan(8, 8), 20L);
        RegisterRawMonoBehaviour(file, 21L, 0L, profScript.m_PathID, "Profile", profBody);

        // Local Volume body (28B): isGlobal=false, priority=1, blendDistance=2, weight=1, sharedProfile=#21
        byte[] localVolBody = new byte[28];
        int vp = 0;
        WriteAlignedBool(localVolBody, ref vp, false);
        BinaryPrimitives.WriteSingleLittleEndian(localVolBody.AsSpan(vp, 4), 1f); vp += 4;
        BinaryPrimitives.WriteSingleLittleEndian(localVolBody.AsSpan(vp, 4), 2f); vp += 4;
        BinaryPrimitives.WriteSingleLittleEndian(localVolBody.AsSpan(vp, 4), 1f); vp += 4;
        BinaryPrimitives.WriteInt32LittleEndian(localVolBody.AsSpan(vp, 4), 0); vp += 4;
        BinaryPrimitives.WriteInt64LittleEndian(localVolBody.AsSpan(vp, 8), 21L);

        // Local Volume #1: GameObject at (10, 0, 0) with enabled 44B-prefix BoxCollider (size 4x4x4, center 0)
        RegisterSyntheticLocalVolumeGameObject(file, goId: 100L, trId: 101L, volId: 102L, colliderId: 103L,
            worldPos: new Vec3(10f, 0f, 0f), volScriptId: volScript.m_PathID, volBody: localVolBody,
            colliderType: ClassIDType.BoxCollider, colliderPayload: BuildStrippedBoxColliderPayload(prefixBytes: 44, enabled: true, size: new Vec3(4f, 4f, 4f), center: Vec3.Zero));

        // Local Volume #2: GameObject with NO colliders -> must fail closed and be skipped
        RegisterSyntheticLocalVolumeGameObject(file, goId: 200L, trId: 201L, volId: 202L, colliderId: null,
            worldPos: new Vec3(-10f, 0f, 0f), volScriptId: volScript.m_PathID, volBody: localVolBody,
            colliderType: null, colliderPayload: null);

        // Local Volume #3: GameObject with DISABLED BoxCollider -> must fail closed and be skipped
        RegisterSyntheticLocalVolumeGameObject(file, goId: 300L, trId: 301L, volId: 302L, colliderId: 303L,
            worldPos: new Vec3(0f, 10f, 0f), volScriptId: volScript.m_PathID, volBody: localVolBody,
            colliderType: ClassIDType.BoxCollider, colliderPayload: BuildStrippedBoxColliderPayload(prefixBytes: 44, enabled: false, size: new Vec3(4f, 4f, 4f), center: Vec3.Zero));

        // Local Volume #4: GameObject at (0, 0, -10) with enabled 32B-prefix (Unity 2019-2022.1) SphereCollider (radius 3)
        RegisterSyntheticLocalVolumeGameObject(file, goId: 400L, trId: 401L, volId: 402L, colliderId: 403L,
            worldPos: new Vec3(0f, 0f, -10f), volScriptId: volScript.m_PathID, volBody: localVolBody,
            colliderType: ClassIDType.SphereCollider, colliderPayload: BuildStrippedSphereColliderPayload(prefixBytes: 32, enabled: true, radius: 3f, center: Vec3.Zero));

        var read = AdvancedSceneEffectsReader.ReadFromFiles([file], null, CancellationToken.None);
        Assert.NotNull(read.VolumeStack);
        Assert.Equal(2, read.VolumeStack!.Volumes.Count);
        Assert.All(read.VolumeStack.Volumes, v =>
        {
            Assert.False(v.IsGlobal);
            Assert.NotNull(v.Colliders);
            Assert.Single(v.Colliders!);
        });

        // Evaluate BoxCollider local volume at (10, 0, 0), half-extents (2,2,2), blendDistance=2
        var insideBox = AdvancedPostFxEvaluator.Evaluate(read.VolumeStack, new Vec3(10f, 0f, 0f));
        var halfwayBox = AdvancedPostFxEvaluator.Evaluate(read.VolumeStack, new Vec3(13f, 0f, 0f));
        var outsideAll = AdvancedPostFxEvaluator.Evaluate(read.VolumeStack, new Vec3(30f, 0f, 0f));
        var insideSphere = AdvancedPostFxEvaluator.Evaluate(read.VolumeStack, new Vec3(0f, 0f, -10f));

        Assert.InRange(insideBox.ChromaticAberration.Intensity, 0.74f, 0.76f);
        Assert.Equal(0.5625f, halfwayBox.ChromaticAberration.Intensity, 5);
        Assert.False(outsideAll.ChromaticAberration.IsActive);
        Assert.InRange(insideSphere.ChromaticAberration.Intensity, 0.74f, 0.76f);
    }

    [Fact]
    public void VolumeStackEvaluation_PlanarProbeMath_ApvGridAndPhaseFunction_AreMathematicallySound()
    {
        var globalVol = new AdvancedVolumeOverride(
            IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
            ChromaticAberration: new AdvancedChromaticAberrationOverride(Intensity: 0.2f),
            LensDistortion: new AdvancedLensDistortionOverride(Intensity: -0.2f));
        var localCollider = new Scene3DVolumeCollider(
            Center: Vec3.Zero,
            Rotation: Quat.Identity,
            Extents: new Vec3(2f, 2f, 2f),
            Radius: 0f);
        var localVol = new AdvancedVolumeOverride(
            IsGlobal: false, Priority: 1f, Weight: 1f, BlendDistance: 2f, Layer: 0,
            Colliders: [localCollider],
            ChromaticAberration: new AdvancedChromaticAberrationOverride(Intensity: 0.8f));

        var stack = new AdvancedPostFxVolumeStack(null, [localVol, globalVol]);
        var inside = AdvancedPostFxEvaluator.Evaluate(stack, Vec3.Zero);
        var halfway = AdvancedPostFxEvaluator.Evaluate(stack, new Vec3(3f, 0f, 0f)); // 1 unit outside box of half-extent 2 -> 75% blend
        var outside = AdvancedPostFxEvaluator.Evaluate(stack, new Vec3(10f, 0f, 0f));

        Assert.InRange(inside.ChromaticAberration.Intensity, 0.79f, 0.81f);
        Assert.Equal(0.65f, halfway.ChromaticAberration.Intensity, 5);
        Assert.InRange(outside.ChromaticAberration.Intensity, 0.19f, 0.21f);

        // Planar reflection math: horizontal Y=1 plane reflects (2, 4, -3) -> (2, -2, -3)
        var reflMat = Scene3DPlanarReflectionProbe.ComputeReflectionMatrix(new Vec3(0f, 1f, 0f), Vec3.UnitY);
        var pt = new Vec3(2f, 4f, -3f);
        var reflectedMat = Vec3.Transform(pt, reflMat);
        var reflectedPt = Scene3DPlanarReflectionProbe.ReflectPoint(pt, new Vec3(0f, 1f, 0f), Vec3.UnitY);
        Assert.True(Vec3.Distance(reflectedMat, new Vec3(2f, -2f, -3f)) < 1e-4f);
        Assert.True(Vec3.Distance(reflectedPt, new Vec3(2f, -2f, -3f)) < 1e-4f);

        // APV trilinear interpolation
        var apv = AdaptiveProbeVolumeData.FromProbes(
        [
            new AdaptiveProbeVolumeSample(new Vec3(-3f, 1f, 0f), new Vec3(1.0f, 0.1f, 0.05f), Vec3.Zero, Vec3.Zero, Vec3.Zero),
            new AdaptiveProbeVolumeSample(new Vec3(3f, 1f, 0f), new Vec3(0.05f, 0.15f, 1.0f), Vec3.Zero, Vec3.Zero, Vec3.Zero)
        ], gridX: 4, gridY: 2, gridZ: 2);
        Assert.True(apv.IsValid);
        Assert.True(apv.HasSpatialVariation);
        Assert.True(apv.TryEvaluateSh(new Vec3(-2.5f, 1f, 0f), out var shLeft, out float wLeft));
        Assert.True(apv.TryEvaluateSh(new Vec3(2.5f, 1f, 0f), out var shRight, out float wRight));
        Assert.True(wLeft > 0.9f && wRight > 0.9f);
        Assert.True(shLeft.ShAr.W > shLeft.ShAb.W * 2f, "Left APV sample should be warm/red-dominant.");
        Assert.True(shRight.ShAb.W > shRight.ShAr.W * 2f, "Right APV sample should be cool/blue-dominant.");

        // VolumetricCameraPreview Henyey-Greenstein phase consistency
        var phaseIso = VolumetricCameraPreview.ComputeHenyeyGreensteinPhase(0f);
        Assert.InRange(phaseIso.X, 0.079f, 0.080f);
        Assert.Equal(1f, VolumetricCameraPreview.EvaluateHenyeyGreensteinNormalized(0.5f, 0f), 4);
        Assert.True(VolumetricCameraPreview.EvaluateHenyeyGreensteinNormalized(0.95f, 0.7f)
            > VolumetricCameraPreview.EvaluateHenyeyGreensteinNormalized(-0.95f, 0.7f) * 10f);

        // PlanarReflectionProbe TypeTree field parser + ProbeType==1 conversion
        var planarFields = new Hashtable
        {
            ["m_Type"] = 1,
            ["m_InfluenceVolume"] = new Hashtable
            {
                ["m_BoxSize"] = new Hashtable { ["x"] = 16f, ["y"] = 0.5f, ["z"] = 12f },
                ["m_BoxBlendDistancePositive"] = new Hashtable { ["x"] = 0.4f, ["y"] = 0.4f, ["z"] = 0.4f }
            },
            ["m_Multiplier"] = 1.25f,
            ["m_Weight"] = 0.9f,
            ["m_Resolution"] = 512
        };
        Assert.True(AdvancedSceneEffectsReader.TryReadPlanarReflectionProbeFromFields(
            "MirrorFloor", new Vec3(0f, 0.5f, 0f), Quat.Identity, planarFields, out var parsedPlanar));
        Assert.NotNull(parsedPlanar);
        Assert.Equal("MirrorFloor", parsedPlanar!.Name);
        Assert.True(parsedPlanar.IsEnabled);
        Assert.Equal(512, parsedPlanar.Resolution);

        // AdaptiveProbeVolume TypeTree field parser
        var apvFields = new Hashtable
        {
            ["globalBounds"] = new Hashtable
            {
                ["m_Center"] = new Hashtable { ["x"] = 0f, ["y"] = 1f, ["z"] = 0f },
                ["m_Extent"] = new Hashtable { ["x"] = 5f, ["y"] = 2f, ["z"] = 5f }
            },
            ["gridX"] = 2,
            ["gridY"] = 1,
            ["gridZ"] = 1,
            ["m_L0"] = new object[]
            {
                new Hashtable { ["x"] = 1.0f, ["y"] = 0.2f, ["z"] = 0.1f },
                new Hashtable { ["x"] = 0.1f, ["y"] = 0.2f, ["z"] = 1.0f }
            }
        };
        Assert.True(AdvancedSceneEffectsReader.TryReadAdaptiveProbeVolumeFromFields(Vec3.Zero, apvFields, out var parsedApv, out _));
        Assert.NotNull(parsedApv);
        Assert.True(parsedApv!.IsValid);
        Assert.True(parsedApv.HasSpatialVariation);
    }

    // =========================================================================
    // 3. Zero-Overhead & Bit-Exact Disabled Passthrough (URP + HDRP, D3D11 + Vulkan)
    // =========================================================================

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DisabledAdvancedEffects_ProduceBitExactBaselineAndZeroExtraPasses(bool isHdrp, bool useVulkan)
    {
        using var device = TryCreateDevice(useVulkan);
        if (device == null)
        {
            _output.WriteLine($"Skipping {(useVulkan ? "Vulkan" : "D3D11")} test: backend unavailable.");
            return;
        }

        const int width = 128;
        const int height = 128;
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var (draws, view, proj, eye, lighting) = BuildStandardTestScene(renderer, isHdrp, width, height);

        // Baseline: nothing configured
        var baseline = renderer.Render(draws, view, proj, eye, width, height, 1.0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
        Assert.Equal(0, renderer.LastFrameAdvancedPostFxPassCount);
        Assert.False(renderer.LastFramePlanarReflectionActive);
        Assert.False(renderer.LastFrameVolumetricFogActive);
        Assert.False(renderer.LastFrameSsrActive);
        Assert.False(renderer.LastFrameApvActive);

        // Explicitly set Disabled state + empty stack + empty planar probes + null APV
        renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled);
        renderer.SetPlanarReflectionProbes(Array.Empty<Scene3DPlanarReflectionProbe>());
        renderer.SetAdaptiveProbeVolume(null);
        var withDisabled = renderer.Render(draws, view, proj, eye, width, height, 1.0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);

        Assert.Equal(0, renderer.LastFrameAdvancedPostFxPassCount);
        Assert.Equal(baseline.RgbaPixels.Length, withDisabled.RgbaPixels.Length);
        ComputeImageDiff(baseline.RgbaPixels, withDisabled.RgbaPixels, out double mae, out int maxDiff);
        Assert.Equal(0, maxDiff);
        Assert.Equal(0.0, mae);
    }

    // =========================================================================
    // 4. Live GPU Tests for EVERY Effect on D3D11 + Vulkan (with Parity Checks)
    // =========================================================================

    [Fact]
    public void DepthOfField_BlursFarPlaneWhileKeepingNearPlaneSharp_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "dof",
            width: 192,
            height: 128,
            setupScene: (renderer, w, h) => BuildDofTestScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                DepthOfField = EvaluatedAdvancedDof.Default with
                {
                    Mode = AdvancedDofMode.Gaussian,
                    GaussianStart = 6.0f,
                    GaussianEnd = 11.0f,
                    GaussianMaxRadius = 1.6f
                }
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                // Left half = near checkerboard (~z=4, sharp); right half = far checkerboard (~z=14, blurred)
                double nearBefore = MeasureRegionHorizontalContrast(before, w, h, 20, 32, 80, 96);
                double nearAfter = MeasureRegionHorizontalContrast(after, w, h, 20, 32, 80, 96);
                double farBefore = MeasureRegionHorizontalContrast(before, w, h, 112, 32, 172, 96);
                double farAfter = MeasureRegionHorizontalContrast(after, w, h, 112, 32, 172, 96);
                _output.WriteLine($"[{backend}] DoF contrast: near {nearBefore:F2}->{nearAfter:F2}, far {farBefore:F2}->{farAfter:F2}");

                Assert.True(farBefore > 15.0, $"[{backend}] Expected sharp far checkerboard before DoF ({farBefore:F2}).");
                Assert.True(farAfter < farBefore * 0.65, $"[{backend}] Expected DoF to blur far plane significantly ({farBefore:F2} -> {farAfter:F2}).");
                Assert.True(nearAfter > nearBefore * 0.85, $"[{backend}] Expected near plane to remain sharp ({nearBefore:F2} -> {nearAfter:F2}).");
            },
            maxParityMae: 2.5,
            maxParityDiff: 28);
    }

    [Fact]
    public void MotionBlur_CreatesDirectionalStreakOnCameraMotion_D3D11AndVulkanParity()
    {
        RunCrossBackendMotionBlurTest();
    }

    private void RunCrossBackendMotionBlurTest()
    {
        const int width = 192;
        const int height = 128;
        byte[]? d3dAfter = null;
        byte[]? vkAfter = null;
        string? captureDir = Environment.GetEnvironmentVariable("AS_CAPTURE_ADVANCED_POSTFX_DIR");

        foreach (bool useVulkan in new[] { false, true })
        {
            using var device = TryCreateDevice(useVulkan);
            if (device == null) continue;
            string backend = useVulkan ? "Vulkan" : "D3D11";

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            var (draws, view0, proj, eye0, lighting) = BuildMotionBlurTestScene(renderer, width, height);

            // Frame 1 at eye0 (establishes history)
            var eye1 = eye0 + new Vec3(0.45f, 0f, 0f);
            var view1 = Mat4.CreateLookAt(eye1, new Vec3(eye1.X, 1.0f, 4.0f), Vec3.UnitY);

            var before = renderer.Render(draws, view1, proj, eye1, width, height, 0.016f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);

            // Seed history at view0, then move to view1 with Motion Blur enabled
            renderer.ResetMotionBlurHistory();
            renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                MotionBlur = new EvaluatedAdvancedMotionBlur(Intensity: 1.0f, Clamp: 0.08f, MinimumVelocity: 0.001f, Quality: 2)
            });
            _ = renderer.Render(draws, view0, proj, eye0, width, height, 0.0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
            var after = renderer.Render(draws, view1, proj, eye1, width, height, 0.016f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);

            Assert.True(renderer.LastFrameAdvancedPostFxPassCount >= 1);
            ComputeImageDiff(before.RgbaPixels, after.RgbaPixels, out double diffMae, out int diffMax);
            double edgeBefore = MeasureRegionHorizontalContrast(before.RgbaPixels, width, height, 40, 28, 152, 100);
            double edgeAfter = MeasureRegionHorizontalContrast(after.RgbaPixels, width, height, 40, 28, 152, 100);
            _output.WriteLine($"[{backend}] MotionBlur: diffMAE={diffMae:F2}, maxDiff={diffMax}, hContrast {edgeBefore:F2}->{edgeAfter:F2}");

            Assert.True(diffMae > 1.5 && diffMax > 30, $"[{backend}] Expected strong motion blur streak (MAE={diffMae:F2}, max={diffMax}).");
            Assert.True(edgeAfter < edgeBefore * 0.78, $"[{backend}] Expected motion blur to soften horizontal edges ({edgeBefore:F2} -> {edgeAfter:F2}).");

            if (!string.IsNullOrWhiteSpace(captureDir))
            {
                Directory.CreateDirectory(captureDir);
                SavePng(Path.Combine(captureDir, $"motion_blur_{backend.ToLowerInvariant()}_before.png"), before.RgbaPixels, width, height);
                SavePng(Path.Combine(captureDir, $"motion_blur_{backend.ToLowerInvariant()}_after.png"), after.RgbaPixels, width, height);
            }

            if (useVulkan) vkAfter = after.RgbaPixels;
            else d3dAfter = after.RgbaPixels;
        }

        AssertParityIfBothAvailable("MotionBlur", d3dAfter, vkAfter, maxMae: 2.0, maxDiff: 24);
    }

    [Fact]
    public void ChromaticAberration_SplitsRedAndBlueRadiallyTowardEdges_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "chromatic_aberration",
            width: 192,
            height: 128,
            setupScene: (renderer, w, h) => BuildHighContrastPatternScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                ChromaticAberration = new EvaluatedAdvancedChromaticAberration(Intensity: 1.0f, MaxSamples: 5)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                double edgeRbBefore = MeasureMeanAbsChannelDiff(before, w, h, 8, 16, 48, 112, 0, 2);
                double edgeRbAfter = MeasureMeanAbsChannelDiff(after, w, h, 8, 16, 48, 112, 0, 2);
                double centerRbAfter = MeasureMeanAbsChannelDiff(after, w, h, 80, 48, 112, 80, 0, 2);
                _output.WriteLine($"[{backend}] CA |R-B|: edge {edgeRbBefore:F2}->{edgeRbAfter:F2}, center {centerRbAfter:F2}");

                Assert.True(edgeRbAfter > edgeRbBefore + 4.0, $"[{backend}] Expected CA to produce R/B fringe at edges ({edgeRbBefore:F2} -> {edgeRbAfter:F2}).");
                Assert.True(edgeRbAfter > centerRbAfter * 1.5, $"[{backend}] Expected CA fringe stronger at periphery than center ({edgeRbAfter:F2} vs {centerRbAfter:F2}).");
            },
            maxParityMae: 1.5,
            maxParityDiff: 28);
    }

    [Fact]
    public void FilmGrain_AddsLuminanceResponsiveGrainVariance_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "film_grain",
            width: 160,
            height: 128,
            setupScene: (renderer, w, h) => BuildFilmGrainTestScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                FilmGrain = new EvaluatedAdvancedFilmGrain(AdvancedFilmGrainType.Thin1, Intensity: 0.9f, Response: 0.85f)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                double midVarBefore = MeasureRegionLumaStdDev(before, w, h, 16, 32, 64, 96);
                double midVarAfter = MeasureRegionLumaStdDev(after, w, h, 16, 32, 64, 96);
                double brightVarAfter = MeasureRegionLumaStdDev(after, w, h, 96, 32, 144, 96);
                _output.WriteLine($"[{backend}] FilmGrain luma stdDev: mid {midVarBefore:F2}->{midVarAfter:F2}, bright {brightVarAfter:F2}");

                Assert.True(midVarAfter > midVarBefore + 5.0, $"[{backend}] Expected FilmGrain variance on midtones ({midVarBefore:F2} -> {midVarAfter:F2}).");
                Assert.True(midVarAfter > brightVarAfter * 1.25, $"[{backend}] Expected Response to attenuate grain on highlights ({midVarAfter:F2} vs {brightVarAfter:F2}).");
            },
            maxParityMae: 2.0,
            maxParityDiff: 28);
    }

    [Fact]
    public void LensDistortion_BarrelAndPincushionShiftGeometryAndClipBorder_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "lens_distortion_barrel",
            width: 160,
            height: 128,
            setupScene: (renderer, w, h) => BuildHighContrastPatternScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                LensDistortion = new EvaluatedAdvancedLensDistortion(Intensity: -0.65f, XMultiplier: 1f, YMultiplier: 1f, Center: new Vec2(0.5f, 0.5f), Scale: 1f)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                ComputeImageDiff(before, after, out double mae, out int maxDiff);
                _output.WriteLine($"[{backend}] LensDistortion barrel: MAE={mae:F2}, maxDiff={maxDiff}");
                Assert.True(mae > 10.0 && maxDiff > 80, $"[{backend}] Expected clear geometric barrel distortion (MAE={mae:F2}, maxDiff={maxDiff}).");
            },
            maxParityMae: 1.5,
            maxParityDiff: 20);

        RunCrossBackendEffectTest(
            effectName: "lens_distortion_pincushion",
            width: 160,
            height: 128,
            setupScene: (renderer, w, h) => BuildHighContrastPatternScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                LensDistortion = new EvaluatedAdvancedLensDistortion(Intensity: 0.65f, XMultiplier: 1f, YMultiplier: 1f, Center: new Vec2(0.5f, 0.5f), Scale: 0.85f)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                ComputeImageDiff(before, after, out double mae, out int maxDiff);
                // Pincushion with scale < 1 clips corners to black (0, 0, 0)
                int cornerIdx = 0;
                int cornerSum = after[cornerIdx] + after[cornerIdx + 1] + after[cornerIdx + 2];
                _output.WriteLine($"[{backend}] LensDistortion pincushion: MAE={mae:F2}, cornerSum={cornerSum}");
                Assert.True(mae > 10.0 && maxDiff > 80);
                Assert.Equal(0, cornerSum);
            },
            maxParityMae: 1.5,
            maxParityDiff: 20);
    }

    [Fact]
    public void HdrpSplitToningAndExtendedColorGrading_ApplyExpectedTonalShifts_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "hdrp_split_toning_grading",
            width: 160,
            height: 128,
            setupScene: (renderer, w, h) => BuildStandardTestScene(renderer, isHdrp: true, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                SplitToning = new EvaluatedAdvancedSplitToning(
                    ShadowsColor: new Vec3(0.15f, 0.25f, 0.95f),
                    HighlightsColor: new Vec3(0.95f, 0.65f, 0.15f),
                    Balance: 0f),
                WhiteBalance = new Scene3DUrpWhiteBalanceState(Temperature: 40f, Tint: 0f),
                LiftGammaGain = new Scene3DUrpLiftGammaGainState(
                    Lift: new Vec4(1.0f, 1.0f, 1.05f, 0.02f),
                    Gamma: Vec4.One,
                    Gain: new Vec4(1.15f, 1.0f, 0.9f, 0f)),
                ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsState(
                    Shadows: new Vec4(0.9f, 0.95f, 1.15f, 0f),
                    Midtones: new Vec4(1f, 1f, 1f, 0f),
                    Highlights: new Vec4(1.15f, 1.05f, 0.85f, 0f),
                    ShadowsStart: 0f, ShadowsEnd: 0.3f, HighlightsStart: 0.55f, HighlightsEnd: 1f)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                ComputeImageDiff(before, after, out double mae, out int maxDiff);
                var meanBefore = MeasureRegionMeanRgb(before, w, h, 32, 32, 128, 96);
                var meanAfter = MeasureRegionMeanRgb(after, w, h, 32, 32, 128, 96);
                _output.WriteLine($"[{backend}] HDRP SplitToning+Grading: MAE={mae:F2}, mean ({meanBefore.X:F1},{meanBefore.Y:F1},{meanBefore.Z:F1}) -> ({meanAfter.X:F1},{meanAfter.Y:F1},{meanAfter.Z:F1})");

                Assert.True(mae > 5.0 && maxDiff > 25, $"[{backend}] Expected visible HDRP split toning & color grading shift.");
                Assert.True((meanAfter.X - meanAfter.Z) > (meanBefore.X - meanBefore.Z) + 8.0f,
                    $"[{backend}] Expected warm highlights / positive WB to increase R-B balance.");
            },
            maxParityMae: 1.5,
            maxParityDiff: 18);
    }

    [Fact]
    public void ScreenSpaceReflections_ReflectsBrightMonolithOntoGlossyFloor_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "ssr",
            width: 192,
            height: 128,
            setupScene: (renderer, w, h) => BuildReflectionTestScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                ScreenSpaceReflection = new EvaluatedAdvancedSsr(
                    Enabled: true,
                    MaxRaySteps: 48,
                    MinSmoothness: 0.4f,
                    SmoothnessFadeStart: 0.6f,
                    ObjectThickness: 0.25f,
                    ScreenFadeDistance: 0.08f,
                    MaxRayDistance: 25f,
                    Intensity: 1.0f,
                    ReflectSky: false)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                // Lower center of image = dark glossy floor directly in front of bright red/orange vertical monolith
                var floorBefore = MeasureRegionMeanRgb(before, w, h, 72, 82, 120, 120);
                var floorAfter = MeasureRegionMeanRgb(after, w, h, 72, 82, 120, 120);
                _output.WriteLine($"[{backend}] SSR floor RGB: ({floorBefore.X:F1},{floorBefore.Y:F1},{floorBefore.Z:F1}) -> ({floorAfter.X:F1},{floorAfter.Y:F1},{floorAfter.Z:F1})");

                Assert.True(floorAfter.X > floorBefore.X + 18.0f,
                    $"[{backend}] Expected SSR to reflect bright red monolith onto glossy floor ({floorBefore.X:F1} -> {floorAfter.X:F1}).");
            },
            maxParityMae: 1.0,
            maxParityDiff: 255,
            minPixelsWithin8Pct: 99.5);
    }

    [Fact]
    public void PlanarReflectionProbe_RendersMirroredObjectOntoMirrorFloor_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "planar_reflection",
            width: 192,
            height: 128,
            setupScene: (renderer, w, h) => BuildReflectionTestScene(renderer, w, h),
            configureEffect: renderer => renderer.SetPlanarReflectionProbes(
            [
                Scene3DPlanarReflectionProbe.CreateHorizontal(
                    name: "FloorMirror",
                    planeOriginUnity: Vec3.Zero,
                    halfExtents: new Vec2(12f, 12f),
                    resolution: 256,
                    intensity: 1.0f,
                    planeThickness: 0.3f,
                    blendDistance: 0.5f)
            ]),
            verifyEffect: (before, after, w, h, backend) =>
            {
                var floorBefore = MeasureRegionMeanRgb(before, w, h, 72, 82, 120, 120);
                var floorAfter = MeasureRegionMeanRgb(after, w, h, 72, 82, 120, 120);
                _output.WriteLine($"[{backend}] Planar floor RGB: ({floorBefore.X:F1},{floorBefore.Y:F1},{floorBefore.Z:F1}) -> ({floorAfter.X:F1},{floorAfter.Y:F1},{floorAfter.Z:F1})");

                Assert.True(floorAfter.X > floorBefore.X + 25.0f,
                    $"[{backend}] Expected Planar Reflection Probe to reflect bright monolith onto mirror plane ({floorBefore.X:F1} -> {floorAfter.X:F1}).");
            },
            maxParityMae: 2.5,
            maxParityDiff: 32);
    }

    [Fact]
    public void VolumetricFogFroxel_ComputesDepthExtinctionAndAnisotropicInScattering_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "volumetric_fog",
            width: 192,
            height: 128,
            setupScene: (renderer, w, h) => BuildVolumetricFogTestScene(renderer, w, h),
            configureEffect: renderer => renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                VolumetricFog = new EvaluatedAdvancedVolumetricFog(
                    Enabled: true,
                    EnableVolumetricFog: true,
                    MeanFreePath: 28f,
                    Anisotropy: 0.62f,
                    AlbedoLinear: new Vec3(0.95f, 0.90f, 0.80f),
                    BaseHeight: -2f,
                    MaximumHeight: 16f,
                    DepthExtent: 40f,
                    SliceDistributionUniformity: 0.5f,
                    GlobalLightProbeDimmer: 0.5f,
                    MaxFogDistance: 80f)
            }),
            verifyEffect: (before, after, w, h, backend) =>
            {
                // Left dark pillar is near (~z=3), right dark pillar is far (~z=15), center sky looks toward sun
                var nearBefore = MeasureRegionMeanRgb(before, w, h, 24, 52, 56, 92);
                var nearAfter = MeasureRegionMeanRgb(after, w, h, 24, 52, 56, 92);
                var farBefore = MeasureRegionMeanRgb(before, w, h, 136, 52, 168, 92);
                var farAfter = MeasureRegionMeanRgb(after, w, h, 136, 52, 168, 92);

                double nearLift = (nearAfter.X + nearAfter.Y + nearAfter.Z) / 3.0 - (nearBefore.X + nearBefore.Y + nearBefore.Z) / 3.0;
                double farLift = (farAfter.X + farAfter.Y + farAfter.Z) / 3.0 - (farBefore.X + farBefore.Y + farBefore.Z) / 3.0;
                _output.WriteLine($"[{backend}] VolumetricFog lift: near=+{nearLift:F1}, far=+{farLift:F1}");

                Assert.True(farLift > 20.0, $"[{backend}] Expected strong volumetric fog in-scattering on far object (+{farLift:F1}).");
                Assert.True(farLift > nearLift + 10.0, $"[{backend}] Expected far depth to accumulate more volumetric fog than near (+{farLift:F1} vs +{nearLift:F1}).");
            },
            maxParityMae: 2.0,
            maxParityDiff: 24);
    }

    [Fact]
    public void VolumetricFog_DisableFogOptionBypassesPassBitExactly()
    {
        using var device = TryCreateDevice(vulkan: false) ?? TryCreateDevice(vulkan: true);
        if (device == null) return;

        const int width = 128;
        const int height = 128;
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var (draws, view, proj, eye, lighting) = BuildVolumetricFogTestScene(renderer, width, height);
        var noFogOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableFog = false };

        var baseline = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None, noFogOpts, lighting, 0.1f, 100f);
        renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
        {
            VolumetricFog = new EvaluatedAdvancedVolumetricFog(true, true, 8f, 0.6f, Vec3.One, 0f, 20f, 40f, 0.5f, 1f, 80f)
        });
        var withFogDisabled = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None, noFogOpts, lighting, 0.1f, 100f);

        Assert.False(renderer.LastFrameVolumetricFogActive);
        Assert.Equal(0, renderer.LastFrameAdvancedPostFxPassCount);
        ComputeImageDiff(baseline.RgbaPixels, withFogDisabled.RgbaPixels, out double mae, out int maxDiff);
        Assert.Equal(0, maxDiff);
        Assert.Equal(0.0, mae);
    }

    [Fact]
    public void HdrpVolumeVolumetricFog_ActivatesFroxelPassAutomaticallyFromHdrpVolumeStack()
    {
        foreach (bool useVulkan in new[] { false, true })
        {
            using var device = TryCreateDevice(useVulkan);
            if (device == null) continue;
            string backend = useVulkan ? "Vulkan" : "D3D11";

            const int width = 160;
            const int height = 128;
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            var (draws, view, proj, eye, baseLighting) = BuildVolumetricFogTestScene(renderer, width, height);

            var hdrpStackOff = new Scene3DHdrpVolumeStack(
                DefaultProfile: new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                    Tonemapping: new Scene3DHdrpTonemappingOverride(Mode: Scene3DHdrpTonemappingMode.Aces),
                    Fog: new Scene3DHdrpFogOverride(Enabled: true, EnableVolumetricFog: false, MeanFreePath: 24f)),
                Volumes: []);
            var hdrpStackOn = new Scene3DHdrpVolumeStack(
                DefaultProfile: new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                    Tonemapping: new Scene3DHdrpTonemappingOverride(Mode: Scene3DHdrpTonemappingMode.Aces),
                    Fog: new Scene3DHdrpFogOverride(
                        Enabled: true,
                        EnableVolumetricFog: true,
                        ColorLinear: new Vec3(0.9f, 0.85f, 0.75f),
                        BaseHeight: -2f,
                        MaximumHeight: 16f,
                        MeanFreePath: 24f,
                        MaxFogDistance: 45f)),
                Volumes: []);

            var lightingOff = baseLighting with
            {
                Environment = new Scene3DEnvironmentInfo
                {
                    ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                    HasRenderSettings = true,
                    AmbientMode = 3,
                    AmbientSkyColor = baseLighting.Environment!.AmbientSkyColor,
                    AmbientEquatorColor = baseLighting.Environment.AmbientEquatorColor,
                    AmbientGroundColor = baseLighting.Environment.AmbientGroundColor,
                    AmbientIntensity = 1.0f,
                    ReflectionIntensity = 0.5f,
                    HdrpVolumes = hdrpStackOff
                }
            };
            var lightingOn = baseLighting with
            {
                Environment = new Scene3DEnvironmentInfo
                {
                    ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                    HasRenderSettings = true,
                    AmbientMode = 3,
                    AmbientSkyColor = baseLighting.Environment.AmbientSkyColor,
                    AmbientEquatorColor = baseLighting.Environment.AmbientEquatorColor,
                    AmbientGroundColor = baseLighting.Environment.AmbientGroundColor,
                    AmbientIntensity = 1.0f,
                    ReflectionIntensity = 0.5f,
                    HdrpVolumes = hdrpStackOn
                }
            };

            var before = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lightingOff, 0.1f, 100f);
            Assert.False(renderer.LastFrameVolumetricFogActive);

            var after = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lightingOn, 0.1f, 100f);
            Assert.True(renderer.LastFrameVolumetricFogActive, $"[{backend}] Expected HDRP Volume EnableVolumetricFog to trigger 3D froxel pass.");

            ComputeImageDiff(before.RgbaPixels, after.RgbaPixels, out double mae, out int maxDiff);
            _output.WriteLine($"[{backend}] HDRP Volume auto volumetric fog: MAE={mae:F2}, maxDiff={maxDiff}, compute={renderer.LastFrameVolumetricFogUsedCompute}");
            Assert.True(mae > 10.0 && maxDiff > 30);
        }
    }

    [Fact]
    public void VolumetricFog_WithActiveShadowCastingDirectionalLight_RendersCleanlyOnD3D11AndVulkan()
    {
        const int width = 160;
        const int height = 128;
        byte[]? d3d11After = null;
        byte[]? vulkanAfter = null;

        foreach (bool useVulkan in new[] { false, true })
        {
            using var device = TryCreateDevice(useVulkan);
            if (device == null) continue;
            string backend = useVulkan ? "Vulkan" : "D3D11";

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            var (baseDraws, view, proj, eye, baseLighting) = BuildVolumetricFogTestScene(renderer, width, height);

            // Enable shadow casting & receiving on all draws + directional main light shadows
            var shadowDraws = baseDraws.Select(d => d with { CastShadows = 1, ReceiveShadows = 1 }).ToList();
            var shadowLight = baseLighting.MainLightInfo! with
            {
                ShadowType = 2,
                ShadowStrength = 1.0f,
                ShadowBias = 0.05f,
                ShadowNormalBias = 0.4f,
                ShadowNearPlane = 0.2f,
                ShadowResolution = 1024
            };
            var shadowLighting = baseLighting with { MainLightInfo = shadowLight };
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableFog = true };

            var before = renderer.Render(shadowDraws, view, proj, eye, width, height, 1f, CancellationToken.None, opts, shadowLighting, 0.1f, 100f);
            Assert.True(renderer.LastFrameDirShadowDrawCount > 0, $"[{backend}] Expected directional shadow pass to draw casters.");

            renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                VolumetricFog = new EvaluatedAdvancedVolumetricFog(
                    Enabled: true,
                    EnableVolumetricFog: true,
                    MeanFreePath: 12f,
                    Anisotropy: 0.65f,
                    AlbedoLinear: new Vec3(0.92f, 0.90f, 0.85f),
                    BaseHeight: -1f,
                    MaximumHeight: 16f,
                    DepthExtent: 45f,
                    SliceDistributionUniformity: 0.45f,
                    GlobalLightProbeDimmer: 1.0f,
                    MaxFogDistance: 50f)
            });

            var after = renderer.Render(shadowDraws, view, proj, eye, width, height, 1f, CancellationToken.None, opts, shadowLighting, 0.1f, 100f);
            Assert.True(renderer.LastFrameDirShadowDrawCount > 0 || renderer.LastFrameDirShadowCacheHit,
                $"[{backend}] Expected shadow map active (drawn or cached) during volumetric fog inject.");
            Assert.True(renderer.LastFrameVolumetricFogActive, $"[{backend}] Expected volumetric fog pass active.");
            Assert.True(renderer.LastFrameVolumetricFogUsedCompute, $"[{backend}] Expected 3D froxel compute path active.");

            ComputeImageDiff(before.RgbaPixels, after.RgbaPixels, out double mae, out int maxDiff);
            _output.WriteLine($"[{backend}] Volumetric fog + shadow map: shadowDraws={renderer.LastFrameDirShadowDrawCount}, cacheHit={renderer.LastFrameDirShadowCacheHit}, MAE={mae:F2}, maxDiff={maxDiff}");
            Assert.True(mae > 8.0 && maxDiff > 25, $"[{backend}] Expected visible volumetric fog lift with shadows enabled (MAE={mae:F2}, maxDiff={maxDiff}).");

            if (useVulkan) vulkanAfter = after.RgbaPixels;
            else d3d11After = after.RgbaPixels;
        }

        if (d3d11After != null && vulkanAfter != null)
        {
            ComputeImageDiff(d3d11After, vulkanAfter, out double parityMae, out int parityMaxDiff, out double within8);
            _output.WriteLine($"[Parity] Volumetric fog + shadow map D3D11 vs Vulkan: MAE={parityMae:F4}, maxDiff={parityMaxDiff}, within8={within8:F3}%");
            Assert.True(parityMae <= 2.5, $"D3D11 vs Vulkan volumetric fog+shadow MAE too high ({parityMae:F4}).");
            Assert.True(within8 >= 99.0, $"D3D11 vs Vulkan volumetric fog+shadow within8 too low ({within8:F3}%).");
        }
    }

    [Fact]
    public void DepthOfField_PhysicalBokehAndHdrpManualModes_BlurOutOfFocusPlanesCleanly()
    {
        using var device = TryCreateDevice(vulkan: false) ?? TryCreateDevice(vulkan: true);
        if (device == null) return;

        const int width = 192;
        const int height = 128;
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var (draws, view, proj, eye, lighting) = BuildDofTestScene(renderer, width, height);

        var sharp = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
        double farSharp = MeasureRegionHorizontalContrast(sharp.RgbaPixels, width, height, 112, 32, 172, 96);

        // Physical Bokeh focused at near wall (dist=4)
        renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
        {
            DepthOfField = EvaluatedAdvancedDof.Default with
            {
                Mode = AdvancedDofMode.Bokeh,
                FocusDistance = 4.0f,
                FocalLength = 85f,
                Aperture = 1.8f
            }
        });
        var bokeh = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
        double farBokeh = MeasureRegionHorizontalContrast(bokeh.RgbaPixels, width, height, 112, 32, 172, 96);
        Assert.True(farBokeh < farSharp * 0.72, $"Expected Bokeh DoF to blur far wall ({farSharp:F2} -> {farBokeh:F2}).");

        // HDRP Manual near+far blur ranges
        renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
        {
            DepthOfField = EvaluatedAdvancedDof.Default with
            {
                Mode = AdvancedDofMode.Manual,
                NearFocusStart = 0f,
                NearFocusEnd = 1f,
                FarFocusStart = 6f,
                FarFocusEnd = 12f,
                NearMaxBlur = 4f,
                FarMaxBlur = 12f
            }
        });
        var manual = renderer.Render(draws, view, proj, eye, width, height, 1f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
        double farManual = MeasureRegionHorizontalContrast(manual.RgbaPixels, width, height, 112, 32, 172, 96);
        Assert.True(farManual < farSharp * 0.65, $"Expected HDRP Manual DoF to blur far wall ({farSharp:F2} -> {farManual:F2}).");
    }

    [Fact]
    public void AdaptiveProbeVolume_AppliesSpatialIrradianceGradientAcrossScene_D3D11AndVulkanParity()
    {
        RunCrossBackendEffectTest(
            effectName: "apv",
            width: 192,
            height: 128,
            setupScene: (renderer, w, h) => BuildApvTestScene(renderer, w, h),
            configureEffect: renderer =>
            {
                var apv = AdaptiveProbeVolumeData.FromProbes(
                [
                    new AdaptiveProbeVolumeSample(new Vec3(-3.5f, 0.0f, -2.5f), new Vec3(2.2f, 0.15f, 0.05f), Vec3.Zero, Vec3.Zero, Vec3.Zero),
                    new AdaptiveProbeVolumeSample(new Vec3(-3.5f, 3.0f,  2.5f), new Vec3(2.2f, 0.15f, 0.05f), Vec3.Zero, Vec3.Zero, Vec3.Zero),
                    new AdaptiveProbeVolumeSample(new Vec3( 3.5f, 0.0f, -2.5f), new Vec3(0.05f, 0.2f, 2.2f), Vec3.Zero, Vec3.Zero, Vec3.Zero),
                    new AdaptiveProbeVolumeSample(new Vec3( 3.5f, 3.0f,  2.5f), new Vec3(0.05f, 0.2f, 2.2f), Vec3.Zero, Vec3.Zero, Vec3.Zero)
                ], gridX: 8, gridY: 4, gridZ: 4, intensity: 1.0f);
                renderer.SetAdaptiveProbeVolume(apv);
            },
            verifyEffect: (before, after, w, h, backend) =>
            {
                // Two identical neutral-gray diffuse cubes at X=-1.8 (left) and X=+1.8 (right)
                var leftAfter = MeasureRegionMeanRgb(after, w, h, 34, 44, 70, 84);
                var rightAfter = MeasureRegionMeanRgb(after, w, h, 122, 44, 158, 84);
                float leftWarmth = leftAfter.X - leftAfter.Z;
                float rightWarmth = rightAfter.X - rightAfter.Z;
                _output.WriteLine($"[{backend}] APV spatial RGB: left=({leftAfter.X:F1},{leftAfter.Y:F1},{leftAfter.Z:F1}) R-B={leftWarmth:F1}, right=({rightAfter.X:F1},{rightAfter.Y:F1},{rightAfter.Z:F1}) R-B={rightWarmth:F1}");

                Assert.True(leftWarmth > 20.0f, $"[{backend}] Expected warm/red APV irradiance on left cube (R-B={leftWarmth:F1}).");
                Assert.True(rightWarmth < -20.0f, $"[{backend}] Expected cool/blue APV irradiance on right cube (R-B={rightWarmth:F1}).");
            },
            maxParityMae: 2.0,
            maxParityDiff: 24);
    }

    [Fact]
    public void AllEffectsCombined_DisposeCleanlyAndSteadyStateHasLowGcOverhead()
    {
        foreach (bool useVulkan in new[] { false, true })
        {
            using var device = TryCreateDevice(useVulkan);
            if (device == null) continue;
            string backend = useVulkan ? "Vulkan" : "D3D11";

            const int width = 128;
            const int height = 128;
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            var (draws, view, proj, eye, lighting) = BuildReflectionTestScene(renderer, width, height);

            renderer.SetPlanarReflectionProbes([Scene3DPlanarReflectionProbe.CreateHorizontal("Mirror", Vec3.Zero, new Vec2(10f, 10f), 128)]);
            renderer.SetAdaptiveProbeVolume(AdaptiveProbeVolumeData.FromProbes(
            [
                new AdaptiveProbeVolumeSample(new Vec3(-3f, 1f, 0f), new Vec3(0.8f, 0.4f, 0.2f), Vec3.Zero, Vec3.Zero, Vec3.Zero),
                new AdaptiveProbeVolumeSample(new Vec3(3f, 1f, 0f), new Vec3(0.2f, 0.4f, 0.8f), Vec3.Zero, Vec3.Zero, Vec3.Zero)
            ], 4, 2, 2));
            renderer.SetAdvancedPostFxState(new EvaluatedAdvancedPostFxState(
                DepthOfField: EvaluatedAdvancedDof.Default with { Mode = AdvancedDofMode.Gaussian, GaussianStart = 8f, GaussianEnd = 20f, GaussianMaxRadius = 1f },
                MotionBlur: new EvaluatedAdvancedMotionBlur(0.5f, 0.05f, 0.001f, 1, new Vec2(0.01f, 0f)),
                ChromaticAberration: new EvaluatedAdvancedChromaticAberration(0.25f, 3),
                FilmGrain: new EvaluatedAdvancedFilmGrain(AdvancedFilmGrainType.Thin1, 0.2f, 0.8f),
                LensDistortion: new EvaluatedAdvancedLensDistortion(-0.15f, 1f, 1f, new Vec2(0.5f, 0.5f), 1f),
                SplitToning: new EvaluatedAdvancedSplitToning(new Vec3(0.4f, 0.45f, 0.6f), new Vec3(0.6f, 0.55f, 0.4f), 0f),
                WhiteBalance: null,
                LiftGammaGain: null,
                ShadowsMidtonesHighlights: null,
                ScreenSpaceReflection: EvaluatedAdvancedSsr.Default with { Enabled = true, MaxRaySteps = 16 },
                VolumetricFog: new EvaluatedAdvancedVolumetricFog(true, true, 30f, 0.4f, Vec3.One, 0f, 20f, 40f, 0.5f, 1f, 80f)));

            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { ReuseReadbackBuffer = true };

            // Warmup 4 frames to initialize all lazy GPU pipelines/RTs and all 4 readback ring slots
            for (int w = 0; w < 4; w++)
            {
                var warm = renderer.Render(draws, view, proj, eye, width, height, 0.016f * (w + 1), CancellationToken.None, opts, lighting, 0.1f, 100f);
                Assert.Equal(width * height * 4, warm.RgbaPixels.Length);
            }
            Assert.True(renderer.LastFrameAdvancedPostFxPassCount >= 7,
                $"[{backend}] Expected all combined advanced passes to execute, got {renderer.LastFrameAdvancedPostFxPassCount}.");

            // Steady-state frame allocation measurement (exclude readback allocation on Vulkan)
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 4; f++)
            {
                _ = renderer.Render(draws, view, proj, eye, width, height, 0.080f + f * 0.016f, CancellationToken.None, opts, lighting, 0.1f, 100f);
            }
            long allocPerFrame = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 4;
            _output.WriteLine($"[{backend}] Combined 8-pass steady-state alloc/frame = {allocPerFrame} bytes");
            if (!useVulkan)
            {
                Assert.True(allocPerFrame < 4096, $"[{backend}] Expected near-zero per-frame GC allocations, got {allocPerFrame}B.");
            }
        }
    }

    // =========================================================================
    // Test Harness & Synthetic Scene Builders
    // =========================================================================

    private void RunCrossBackendEffectTest(
        string effectName,
        int width,
        int height,
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, int, int, (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)> setupScene,
        Action<D3D11ShaderPreviewRenderer.SceneRenderer> configureEffect,
        Action<byte[], byte[], int, int, string> verifyEffect,
        double maxParityMae,
        int maxParityDiff,
        double minPixelsWithin8Pct = 0.0)
    {
        byte[]? d3dAfter = null;
        byte[]? vkAfter = null;
        string? captureDir = Environment.GetEnvironmentVariable("AS_CAPTURE_ADVANCED_POSTFX_DIR");

        foreach (bool useVulkan in new[] { false, true })
        {
            using var device = TryCreateDevice(useVulkan);
            if (device == null)
            {
                _output.WriteLine($"Skipping {effectName} on {(useVulkan ? "Vulkan" : "D3D11")}: backend unavailable.");
                continue;
            }

            string backend = useVulkan ? "Vulkan" : "D3D11";
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            var (draws, view, proj, eye, lighting) = setupScene(renderer, width, height);

            var before = renderer.Render(draws, view, proj, eye, width, height, 1.0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
            Assert.Equal(0, renderer.LastFrameAdvancedPostFxPassCount);

            configureEffect(renderer);
            var after = renderer.Render(draws, view, proj, eye, width, height, 1.0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
            Assert.True(renderer.LastFrameAdvancedPostFxPassCount >= 1 || renderer.LastFrameApvActive,
                $"[{backend}] {effectName}: expected at least one active advanced pass.");

            verifyEffect(before.RgbaPixels, after.RgbaPixels, width, height, backend);

            if (!string.IsNullOrWhiteSpace(captureDir))
            {
                Directory.CreateDirectory(captureDir);
                SavePng(Path.Combine(captureDir, $"{effectName}_{backend.ToLowerInvariant()}_before.png"), before.RgbaPixels, width, height);
                SavePng(Path.Combine(captureDir, $"{effectName}_{backend.ToLowerInvariant()}_after.png"), after.RgbaPixels, width, height);
            }

            if (useVulkan) vkAfter = after.RgbaPixels;
            else d3dAfter = after.RgbaPixels;
        }

        AssertParityIfBothAvailable(effectName, d3dAfter, vkAfter, maxParityMae, maxParityDiff, minPixelsWithin8Pct);
    }

    private void AssertParityIfBothAvailable(string label, byte[]? d3d, byte[]? vk, double maxMae, int maxDiff, double minPixelsWithin8Pct = 0.0)
    {
        if (d3d == null || vk == null) return;
        ComputeImageDiff(d3d, vk, out double mae, out int maxD, out double within8Pct);
        _output.WriteLine($"[Parity D3D11 vs Vulkan] {label}: MAE={mae:F4}, maxDiff={maxD}, within8={within8Pct:F3}%");
        Assert.True(mae <= maxMae, $"{label} D3D11 vs Vulkan MAE {mae:F4} exceeded {maxMae:F3}.");
        Assert.True(maxD <= maxDiff, $"{label} D3D11 vs Vulkan maxDiff {maxD} exceeded {maxDiff}.");
        if (minPixelsWithin8Pct > 0.0)
        {
            Assert.True(within8Pct >= minPixelsWithin8Pct,
                $"{label} D3D11 vs Vulkan pixels-within-8 {within8Pct:F3}% below {minPixelsWithin8Pct:F3}%.");
        }
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildStandardTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, bool isHdrp, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        AddPlaneMesh(renderer, 2);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.65f, 0.65f, 0.65f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), Metallic: 0f, Smoothness: 0.35f));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new Vec4(0.25f, 0.28f, 0.32f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), Metallic: 0f, Smoothness: 0.4f));

        var draws = new List<Scene3DShaderDraw>
        {
            MakeDraw(1, 1, 1, Mat4.CreateScale(1.8f) * Mat4.CreateTranslation(0f, 0.9f, 2f)),
            MakeDraw(2, 2, 2, Mat4.CreateScale(12f, 1f, 12f))
        };

        var eye = new Vec3(0f, 2.2f, -4.5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 0.9f, 2f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(60f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        var lighting = CreateTestLighting(isHdrp);
        return (draws, v, p, e, lighting);
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildDofTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        var checker = CreateCheckerTexture(64, 64, 4);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: Vec4.One, EmissionColorLinear: Vec4.Zero, UvScaleOffset: new Vec4(2, 2, 0, 0),
            Metallic: 0f, Smoothness: 0.1f, IsUnlit: true, BaseMap: checker));

        var draws = new List<Scene3DShaderDraw>
        {
            // Left near wall at z = +2 (dist ~ 4)
            MakeDraw(1, 1, 1, Mat4.CreateScale(2.8f, 3.0f, 0.2f) * Mat4.CreateTranslation(-1.7f, 1.5f, 2.0f)),
            // Right far wall at z = +12 (dist ~ 14)
            MakeDraw(2, 1, 1, Mat4.CreateScale(9.0f, 9.0f, 0.2f) * Mat4.CreateTranslation(5.5f, 1.5f, 12.0f))
        };

        var eye = new Vec3(0f, 1.5f, -2.0f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 1.5f, 4.0f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(55f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        return (draws, v, p, e, CreateTestLighting(false));
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildMotionBlurTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.95f, 0.95f, 0.95f, 1f), new Vec4(0.9f, 0.9f, 0.9f, 1f), new Vec4(1, 1, 0, 0), IsUnlit: true));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new Vec4(0.04f, 0.04f, 0.05f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), IsUnlit: true));

        var draws = new List<Scene3DShaderDraw>
        {
            // Dark backdrop wall
            MakeDraw(1, 2, 1, Mat4.CreateScale(20f, 12f, 0.2f) * Mat4.CreateTranslation(0f, 1.0f, 5.0f)),
            // Crisp vertical white bars
            MakeDraw(2, 1, 1, Mat4.CreateScale(0.35f, 3.5f, 0.2f) * Mat4.CreateTranslation(-1.2f, 1.0f, 3.0f)),
            MakeDraw(3, 1, 1, Mat4.CreateScale(0.35f, 3.5f, 0.2f) * Mat4.CreateTranslation(0.0f, 1.0f, 3.0f)),
            MakeDraw(4, 1, 1, Mat4.CreateScale(0.35f, 3.5f, 0.2f) * Mat4.CreateTranslation(1.2f, 1.0f, 3.0f))
        };

        var eye = new Vec3(0f, 1.0f, -2.0f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 1.0f, 4.0f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(55f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        return (draws, v, p, e, CreateTestLighting(false));
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildHighContrastPatternScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        var checker = CreateCheckerTexture(128, 128, 16);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: Vec4.One, EmissionColorLinear: Vec4.Zero, UvScaleOffset: new Vec4(2, 2, 0, 0),
            IsUnlit: true, BaseMap: checker));

        var draws = new List<Scene3DShaderDraw>
        {
            MakeDraw(1, 1, 1, Mat4.CreateScale(12f, 8f, 0.2f) * Mat4.CreateTranslation(0f, 0f, 3.0f))
        };
        var eye = new Vec3(0f, 0f, -2.5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 0f, 3.0f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(60f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        return (draws, v, p, e, CreateTestLighting(false));
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildFilmGrainTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        // Left: uniform mid-gray (strong grain); right: very bright white (response attenuates grain)
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.14f, 0.14f, 0.14f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), IsUnlit: true));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new Vec4(4.0f, 4.0f, 4.0f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), IsUnlit: true));

        var draws = new List<Scene3DShaderDraw>
        {
            MakeDraw(1, 1, 1, Mat4.CreateScale(5f, 8f, 0.2f) * Mat4.CreateTranslation(-2.6f, 0f, 3.0f)),
            MakeDraw(2, 2, 1, Mat4.CreateScale(5f, 8f, 0.2f) * Mat4.CreateTranslation(2.6f, 0f, 3.0f))
        };
        var eye = new Vec3(0f, 0f, -2.5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 0f, 3.0f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(60f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        return (draws, v, p, e, CreateTestLighting(false));
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildReflectionTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        AddPlaneMesh(renderer, 2);
        // Dark glossy floor at Y=0
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.03f, 0.04f, 0.06f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), Metallic: 0.1f, Smoothness: 0.9f));
        // Bright red/orange glowing vertical monolith sitting on the floor
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new Vec4(1.0f, 0.15f, 0.05f, 1f), new Vec4(2.4f, 0.35f, 0.05f, 1f), new Vec4(1, 1, 0, 0), IsUnlit: true));

        var draws = new List<Scene3DShaderDraw>
        {
            MakeDraw(1, 1, 2, Mat4.CreateScale(20f, 1f, 20f)),
            MakeDraw(2, 2, 1, Mat4.CreateScale(2.4f, 3.0f, 0.6f) * Mat4.CreateTranslation(0f, 1.55f, 3.0f))
        };

        var eye = new Vec3(0f, 1.6f, -3.5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 0.4f, 2.5f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(55f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        return (draws, v, p, e, CreateTestLighting(false));
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildVolumetricFogTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        AddPlaneMesh(renderer, 2);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.05f, 0.06f, 0.08f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), Metallic: 0f, Smoothness: 0.2f));

        var draws = new List<Scene3DShaderDraw>
        {
            MakeDraw(1, 1, 2, Mat4.CreateScale(40f, 1f, 40f)),
            // Near dark pillar (left)
            MakeDraw(2, 1, 1, Mat4.CreateScale(1.2f, 4.0f, 1.2f) * Mat4.CreateTranslation(-1.7f, 2.0f, 1.5f)),
            // Far dark pillar (right)
            MakeDraw(3, 1, 1, Mat4.CreateScale(4.5f, 12.0f, 2.5f) * Mat4.CreateTranslation(6.5f, 6.0f, 15.0f))
        };

        var eye = new Vec3(0f, 2.0f, -2.5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 2.0f, 8.0f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(55f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        // Sun roughly ahead so anisotropic forward scattering illuminates the volumetric cone
        var sunDirRh = Vec3.Normalize(new Vec3(0.0f, -0.35f, -0.94f));
        var lighting = CreateTestLighting(false, sunDirRh, sunColorSrgb: new Vec3(1.0f, 0.92f, 0.78f), sunIntensity: 1.15f);
        return (draws, v, p, e, lighting);
    }

    private static (List<Scene3DShaderDraw> Draws, Mat4 View, Mat4 Proj, Vec3 Eye, Scene3DEffectiveLighting Lighting)
        BuildApvTestScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int width, int height)
    {
        AddBoxMesh(renderer, 1);
        AddPlaneMesh(renderer, 2);
        // Neutral matte gray diffuse material
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.6f, 0.6f, 0.6f, 1f), Vec4.Zero, new Vec4(1, 1, 0, 0), Metallic: 0f, Smoothness: 0.15f));

        var draws = new List<Scene3DShaderDraw>
        {
            MakeDraw(1, 1, 2, Mat4.CreateScale(12f, 1f, 12f)),
            MakeDraw(2, 1, 1, Mat4.CreateScale(1.6f, 1.8f, 1.6f) * Mat4.CreateTranslation(-1.8f, 0.9f, 0.0f)),
            MakeDraw(3, 1, 1, Mat4.CreateScale(1.6f, 1.8f, 1.6f) * Mat4.CreateTranslation(1.8f, 0.9f, 0.0f))
        };

        var eye = new Vec3(0f, 1.6f, -5.0f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 0.9f, 0.0f), Vec3.UnitY);
        var proj = CreateOpenGlPerspective(55f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, proj, eye);
        // Very dim direct light so indirect SH / APV irradiance dominates visibly
        var lighting = CreateTestLighting(false, sunIntensity: 0.15f);
        return (draws, v, p, e, lighting);
    }

    private static Scene3DEffectiveLighting CreateTestLighting(
        bool isHdrp,
        Vec3? sunForwardRh = null,
        Vec3? sunColorSrgb = null,
        float sunIntensity = 1.4f)
    {
        var dirRh = sunForwardRh ?? Vec3.Normalize(new Vec3(-0.35f, -0.78f, 0.52f));
        var col = sunColorSrgb ?? new Vec3(1f, 0.97f, 0.92f);
        var mainLight = new Scene3DLightInfo(
            Name: "Sun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: dirRh,
            ColorRgb: col,
            Intensity: sunIntensity,
            Range: 0f,
            IsEnabled: true,
            DirectionRH: dirRh);

        Scene3DHdrpVolumeStack? hdrpVolumes = isHdrp
            ? new Scene3DHdrpVolumeStack(
                DefaultProfile: new Scene3DHdrpVolume(
                    IsGlobal: true,
                    Priority: 0f,
                    Weight: 1f,
                    BlendDistance: 0f,
                    Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                    Tonemapping: new Scene3DHdrpTonemappingOverride(Mode: Scene3DHdrpTonemappingMode.Aces)),
                Volumes: [])
            : null;

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = isHdrp ? PlayerRenderPipelineSettings.HighDefinition : "URP",
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = new Vec3(0.22f, 0.25f, 0.30f),
            AmbientEquatorColor = new Vec3(0.18f, 0.20f, 0.24f),
            AmbientGroundColor = new Vec3(0.10f, 0.10f, 0.12f),
            AmbientIntensity = 1.0f,
            ReflectionIntensity = 0.5f,
            HdrpVolumes = hdrpVolumes
        };

        return new Scene3DEffectiveLighting(
            KeyLightDirection: -dirRh,
            KeyLightColor: col * sunIntensity,
            FillLightDirection: Vec3.Normalize(new Vec3(0.5f, 0.4f, -0.6f)),
            FillLightColor: new Vec3(0.2f, 0.22f, 0.26f),
            AmbientColor: new Vec3(0.15f, 0.16f, 0.18f),
            UsingSceneLights: true,
            SummaryText: "Synthetic test lighting")
        {
            MainLightInfo = mainLight,
            Environment = env
        };
    }

    private static Scene3DShaderDraw MakeDraw(int itemIndex, int matKey, int meshKey, Mat4 worldUnity) =>
        new(
            ItemIndex: itemIndex,
            MaterialKey: matKey,
            MeshKey: meshKey,
            WorldUnity: worldUnity,
            ViewDepth: 0f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 0,
            WorldCenterUnity: worldUnity.Translation);

    private static Mat4 CreateOpenGlPerspective(float fovDeg, float aspect, float near, float far)
    {
        float fovRad = fovDeg * (MathF.PI / 180f);
        float f = 1f / MathF.Tan(fovRad * 0.5f);
        float nf = 1f / (near - far);
        return new Mat4(
            f / aspect, 0f, 0f, 0f,
            0f, f, 0f, 0f,
            0f, 0f, (far + near) * nf, -1f,
            0f, 0f, 2f * far * near * nf, 0f);
    }

    private static void AddBoxMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        var verts = new List<ShaderPreviewRenderer.Vertex>(24);
        var idx = new List<uint>(36);
        void AddFace(Vec3 n, Vec3 u, Vec3 v)
        {
            uint b = (uint)verts.Count;
            var t = new Vec4(u, 1f);
            verts.Add(MakeVertex((n - u - v) * 0.5f, n, t, new Vec2(0, 0)));
            verts.Add(MakeVertex((n + u - v) * 0.5f, n, t, new Vec2(1, 0)));
            verts.Add(MakeVertex((n + u + v) * 0.5f, n, t, new Vec2(1, 1)));
            verts.Add(MakeVertex((n - u + v) * 0.5f, n, t, new Vec2(0, 1)));
            idx.AddRange([b, b + 1, b + 2, b, b + 2, b + 3]);
        }
        AddFace(Vec3.UnitZ, Vec3.UnitX, Vec3.UnitY);
        AddFace(-Vec3.UnitZ, -Vec3.UnitX, Vec3.UnitY);
        AddFace(Vec3.UnitX, -Vec3.UnitZ, Vec3.UnitY);
        AddFace(-Vec3.UnitX, Vec3.UnitZ, Vec3.UnitY);
        AddFace(Vec3.UnitY, Vec3.UnitX, -Vec3.UnitZ);
        AddFace(-Vec3.UnitY, Vec3.UnitX, Vec3.UnitZ);
        renderer.AddMesh(meshKey, verts.ToArray(), idx.ToArray());
    }

    private static void AddPlaneMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        var n = Vec3.UnitY;
        var t = new Vec4(Vec3.UnitX, 1f);
        var verts = new[]
        {
            MakeVertex(new Vec3(-0.5f, 0f, -0.5f), n, t, new Vec2(0, 0)),
            MakeVertex(new Vec3(0.5f, 0f, -0.5f), n, t, new Vec2(1, 0)),
            MakeVertex(new Vec3(0.5f, 0f, 0.5f), n, t, new Vec2(1, 1)),
            MakeVertex(new Vec3(-0.5f, 0f, 0.5f), n, t, new Vec2(0, 1))
        };
        uint[] idx = [0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, verts, idx);
    }

    private static ShaderPreviewRenderer.Vertex MakeVertex(Vec3 p, Vec3 n, Vec4 t, Vec2 uv) =>
        new(
            new Vec4(p, 1f),
            new Vec4(n, 0f),
            t,
            Vec4.One,
            new Vec4(uv.X, uv.Y, 0f, 0f),
            default, default, default, default, default, default, default,
            Vec4.UnitX, default, default);

    private static ShaderPreviewTexture CreateCheckerTexture(int w, int h, int cell)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool white = (((x / cell) + (y / cell)) & 1) == 0;
                byte v = white ? (byte)245 : (byte)16;
                int o = (y * w + x) * 4;
                rgba[o] = v;
                rgba[o + 1] = v;
                rgba[o + 2] = v;
                rgba[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(w, h, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, rgba, 1, 0, 1, 0);
    }

    // =========================================================================
    // Image Metrics & Parameter Helpers
    // =========================================================================

    private static void ComputeImageDiff(byte[] a, byte[] b, out double mae, out int maxDiff) =>
        ComputeImageDiff(a, b, out mae, out maxDiff, out _);

    private static void ComputeImageDiff(byte[] a, byte[] b, out double mae, out int maxDiff, out double within8Pct)
    {
        int n = Math.Min(a.Length, b.Length);
        long sum = 0;
        int maxD = 0;
        int channels = 0;
        int pixels = 0;
        int pixelsWithin8 = 0;
        for (int i = 0; i + 3 < n; i += 4)
        {
            int pxMax = 0;
            for (int c = 0; c < 3; c++)
            {
                int d = Math.Abs(a[i + c] - b[i + c]);
                sum += d;
                if (d > maxD) maxD = d;
                if (d > pxMax) pxMax = d;
                channels++;
            }
            pixels++;
            if (pxMax <= 8) pixelsWithin8++;
        }
        mae = channels > 0 ? (double)sum / channels : 0.0;
        maxDiff = maxD;
        within8Pct = pixels > 0 ? (100.0 * pixelsWithin8 / pixels) : 100.0;
    }

    private static double MeasureRegionHorizontalContrast(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(w - 1, x1); x++)
            {
                int o0 = (y * w + x) * 4;
                int o1 = o0 + 4;
                double l0 = 0.2126 * rgba[o0] + 0.7152 * rgba[o0 + 1] + 0.0722 * rgba[o0 + 2];
                double l1 = 0.2126 * rgba[o1] + 0.7152 * rgba[o1 + 1] + 0.0722 * rgba[o1 + 2];
                sum += Math.Abs(l1 - l0);
                count++;
            }
        }
        return count > 0 ? sum / count : 0.0;
    }

    private static double MeasureMeanAbsChannelDiff(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1, int chA, int chB)
    {
        double sum = 0;
        int count = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
            {
                int o = (y * w + x) * 4;
                sum += Math.Abs(rgba[o + chA] - rgba[o + chB]);
                count++;
            }
        }
        return count > 0 ? sum / count : 0.0;
    }

    private static double MeasureRegionLumaStdDev(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        double sumSq = 0;
        int count = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
            {
                int o = (y * w + x) * 4;
                double l = 0.2126 * rgba[o] + 0.7152 * rgba[o + 1] + 0.0722 * rgba[o + 2];
                sum += l;
                sumSq += l * l;
                count++;
            }
        }
        if (count == 0) return 0.0;
        double mean = sum / count;
        return Math.Sqrt(Math.Max(0.0, sumSq / count - mean * mean));
    }

    private static Vec3 MeasureRegionMeanRgb(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
    {
        double r = 0, g = 0, b = 0;
        int count = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
            {
                int o = (y * w + x) * 4;
                r += rgba[o];
                g += rgba[o + 1];
                b += rgba[o + 2];
                count++;
            }
        }
        return count > 0 ? new Vec3((float)(r / count), (float)(g / count), (float)(b / count)) : Vec3.Zero;
    }

    private static void SavePng(string path, byte[] rgba, int width, int height)
    {
        using var fs = File.Create(path);
        ReadOnlySpan<byte> sig = [137, 80, 78, 71, 13, 10, 26, 10];
        fs.Write(sig);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WritePngChunk(fs, "IHDR"u8, ihdr);

        using var idatMs = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(idatMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            int stride = width * 4;
            for (int y = 0; y < height; y++)
            {
                zlib.WriteByte(0); // filter None
                zlib.Write(rgba, y * stride, stride);
            }
        }
        WritePngChunk(fs, "IDAT"u8, idatMs.ToArray());
        WritePngChunk(fs, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type);
        if (!data.IsEmpty) s.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc ^ 0xFFFFFFFFu);
        s.Write(lenBuf);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }
        return crc;
    }

    private static Hashtable Param(object value) => new() { ["m_OverrideState"] = true, ["m_Value"] = value };
    private static Hashtable Vec2Param(float x, float y) => Param(new Hashtable { ["x"] = x, ["y"] = y });
    private static Hashtable ColorParam(float r, float g, float b) => Param(new Hashtable { ["r"] = r, ["g"] = g, ["b"] = b, ["a"] = 1f });
    private static Hashtable Vec4Param(float x, float y, float z, float w) => Param(new Hashtable { ["x"] = x, ["y"] = y, ["z"] = z, ["w"] = w });

    private static void WriteAlignedBool(byte[] buf, ref int pos, bool v)
    {
        buf[pos] = v ? (byte)1 : (byte)0;
        pos += 4;
    }

    private static void WriteIntParam(byte[] buf, ref int pos, bool ov, int v)
    {
        WriteAlignedBool(buf, ref pos, ov);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(pos, 4), v);
        pos += 4;
    }

    private static void WriteFloatParam(byte[] buf, ref int pos, bool ov, float v)
    {
        WriteAlignedBool(buf, ref pos, ov);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos, 4), v);
        pos += 4;
    }

    private static void WriteBoolParam(byte[] buf, ref int pos, bool ov, bool v)
    {
        WriteAlignedBool(buf, ref pos, ov);
        WriteAlignedBool(buf, ref pos, v);
    }

    private static void WriteVec2Param(byte[] buf, ref int pos, bool ov, Vec2 v)
    {
        WriteAlignedBool(buf, ref pos, ov);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos, 4), v.X);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos + 4, 4), v.Y);
        pos += 8;
    }

    private static void WriteColorParam(byte[] buf, ref int pos, bool ov, Vec3 c)
    {
        WriteAlignedBool(buf, ref pos, ov);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos, 4), c.X);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos + 4, 4), c.Y);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos + 8, 4), c.Z);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(pos + 12, 4), 1f);
        pos += 16;
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.version = [2022, 3, 56, 1];
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static MonoScript AddMonoScript(SerializedFile file, long pathId, string ns, string className)
    {
        var script = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        script.assetsFile = file;
        script.m_PathID = pathId;
        script.type = ClassIDType.MonoScript;
        script.m_Name = className;
        script.m_Namespace = ns;
        script.m_ClassName = className;
        script.m_AssemblyName = "Unity.RenderPipelines.Core.Runtime.dll";
        file.AddObject(script);
        return script;
    }

    private static long AppendRawObjectData(SerializedFile file, byte[] payload, long pathId, ClassIDType classId, SerializedType? serializedType = null)
    {
        byte[] existing = file.reader?.BaseStream is MemoryStream prevMs ? prevMs.ToArray() : [];
        long offset = existing.Length;
        byte[] combined = new byte[existing.Length + payload.Length];
        Buffer.BlockCopy(existing, 0, combined, 0, existing.Length);
        Buffer.BlockCopy(payload, 0, combined, existing.Length, payload.Length);
        file.reader = new FileReader(file.fileName, new MemoryStream(combined)) { Endian = EndianType.LittleEndian };

        var info = new ObjectInfo
        {
            m_PathID = pathId,
            classID = (int)classId,
            byteStart = offset,
            byteSize = (uint)payload.Length,
            serializedType = serializedType ?? new SerializedType { classID = (int)classId, m_Type = new TypeTree { m_Nodes = [] } }
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return offset;
    }

    private static MonoBehaviour RegisterRawMonoBehaviour(
        SerializedFile file,
        long pathId,
        long gameObjectPathId,
        long scriptPathId,
        string name,
        byte[] body)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(0);
        w.Write(gameObjectPathId);
        w.Write((byte)1);
        w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
        w.Write(0);
        w.Write(scriptPathId);
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        w.Write(nameBytes.Length);
        w.Write(nameBytes);
        int pad = (4 - (nameBytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
        w.Write(body);

        byte[] payload = ms.ToArray();
        AppendRawObjectData(file, payload, pathId, ClassIDType.MonoBehaviour);
        var objReader = new ObjectReader(file.reader, file, file.ObjectInfoDic[pathId]);
        var behaviour = new MonoBehaviour(objReader);
        file.AddObject(behaviour);
        return behaviour;
    }

    private static void RegisterSyntheticLocalVolumeGameObject(
        SerializedFile file,
        long goId,
        long trId,
        long volId,
        long? colliderId,
        Vec3 worldPos,
        long volScriptId,
        byte[] volBody,
        ClassIDType? colliderType,
        byte[]? colliderPayload)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = $"LocalVolume_{goId}";
        go.m_IsActive = true;
        go.m_Layer = 0;

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = new AssetStudio.Vector3(worldPos.X, worldPos.Y, worldPos.Z);
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];

        var trInfo = new ObjectInfo { m_PathID = trId, classID = (int)ClassIDType.Transform };
        file.m_Objects.Add(trInfo);
        file.ObjectInfoDic[trId] = trInfo;
        file.AddObject(tr);

        RegisterRawMonoBehaviour(file, volId, goId, volScriptId, $"Vol_{volId}", volBody);

        var comps = new List<PPtr<Component>>
        {
            new(0, trId, file),
            new(0, volId, file)
        };
        if (colliderId.HasValue && colliderType.HasValue && colliderPayload != null)
        {
            AppendRawObjectData(file, colliderPayload, colliderId.Value, colliderType.Value);
            comps.Add(new PPtr<Component>(0, colliderId.Value, file));
        }

        go.m_Transform = tr;
        go.m_Components = comps.ToArray();
        file.AddObject(go);
    }

    private static byte[] BuildStrippedBoxColliderPayload(int prefixBytes, bool enabled, Vec3 size, Vec3 center)
    {
        byte[] buf = new byte[prefixBytes + 24];
        buf[prefixBytes - 4] = enabled ? (byte)1 : (byte)0;
        int p = prefixBytes;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), size.X); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), size.Y); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), size.Z); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), center.X); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), center.Y); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), center.Z);
        return buf;
    }

    private static byte[] BuildStrippedSphereColliderPayload(int prefixBytes, bool enabled, float radius, Vec3 center)
    {
        byte[] buf = new byte[prefixBytes + 16];
        buf[prefixBytes - 4] = enabled ? (byte)1 : (byte)0;
        int p = prefixBytes;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), radius); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), center.X); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), center.Y); p += 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(p, 4), center.Z);
        return buf;
    }
}
