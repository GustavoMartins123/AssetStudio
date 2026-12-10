#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using K4os.Compression.LZ4;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class HdrpShadowAndDecalPrepTests
{
    private static readonly ShaderPreviewStage MinimalStage = new([0x44, 0x58, 0x42, 0x43], [], []);

    // -------------------------------------------------------------------------
    // 1. SerializedShaderPreview DBufferProjector 3RT & 4RT Multi-Target Blends
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void SerializedShaderPreview_DBufferProjector_ReadsMultiTargetColorBlends(int decalTargetCount)
    {
        var shader = CreateSerializedDBufferProjectorShader();
        var reader = ShaderPreviewReader.Read(shader);
        var sub = Assert.Single(reader.SubShaders);
        var passDef = Assert.Single(sub.Passes);
        Assert.Equal("DBufferProjector", passDef.LightMode);

        // Unity ShaderLab ColorMask bits are A=1, B=2, G=4, R=8; D3D11 ColorMask bits are R=1, G=2, B=4, A=8.
        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_DecalColorMask0"] = new(15f, 0f, 0f, 0f), // RGBA -> 15
            ["_DecalColorMask1"] = new(14f, 0f, 0f, 0f), // RGB  -> 7
            ["_DecalColorMask2"] = new(13f, 0f, 0f, 0f), // RGA  -> 11
            ["_DecalColorMask3"] = new(12f, 0f, 0f, 0f)  // RG   -> 3
        };
        var frame = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: decalTargetCount);
        var prepared = HdrpRenderPipelineProvider.PrepareDecalProjectorPass(
            reader, sub, passDef, new HashSet<string>(["INSTANCING_ON"], StringComparer.Ordinal), values, compatible: null, frame);

        Assert.Contains($"DECALS_{decalTargetCount}RT", prepared.Keywords);
        Assert.DoesNotContain("INSTANCING_ON", prepared.Keywords);
        Assert.Equal(ShaderPreviewCull.Front, prepared.State.Cull);
        Assert.Equal(ShaderPreviewDepth.Greater, prepared.State.ZTest);
        Assert.False(prepared.State.ZWrite);

        var blends = Assert.IsAssignableFrom<IReadOnlyList<PreviewRenderTargetBlendDesc>>(prepared.State.ColorTargetBlends);
        Assert.Equal(decalTargetCount, blends.Count);

        byte[] expectedMasks = [15, 7, 11, 3];
        for (int i = 0; i < 3; i++)
        {
            Assert.True(blends[i].Blend);
            Assert.Equal(ShaderPreviewBlend.SrcAlpha, blends[i].Source);
            Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, blends[i].Destination);
            Assert.Equal(ShaderPreviewBlend.Zero, blends[i].SourceAlpha);
            Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, blends[i].DestinationAlpha);
            Assert.Equal(expectedMasks[i], blends[i].ColorMask);
        }

        if (decalTargetCount == 4)
        {
            Assert.True(blends[3].Blend);
            Assert.Equal(ShaderPreviewBlend.Zero, blends[3].Source);
            Assert.Equal(ShaderPreviewBlend.OneMinusSrcColor, blends[3].Destination);
            Assert.Equal(ShaderPreviewBlend.Zero, blends[3].SourceAlpha);
            Assert.Equal(ShaderPreviewBlend.OneMinusSrcColor, blends[3].DestinationAlpha);
            Assert.Equal(expectedMasks[3], blends[3].ColorMask);
        }
    }

    // -------------------------------------------------------------------------
    // 2. HDRP 14 Structured Buffer Writers (96B, 208B, 236B, 224B)
    // -------------------------------------------------------------------------

    [Fact]
    public void WriteDirectionalShadowData_PacksExact96ByteHdrp14Layout()
    {
        Assert.Equal(96, HdrpRenderPipelineProvider.DirectionalShadowDataStride);
        var bytes = new byte[HdrpRenderPipelineProvider.DirectionalShadowDataStride];
        bytes.AsSpan().Fill(0xAA);

        NumericsVector4[] spheres =
        [
            new(1f, 2f, 3f, 25f),
            new(-4f, 5f, -6f, 100f),
            new(7f, -8f, 9f, 400f)
        ];
        var direction = new NumericsVector3(0.25f, -0.9f, 0.35f);
        var borders = new NumericsVector4(0.05f, 0.15f, 0.25f, 0.35f);

        HdrpRenderPipelineProvider.WriteDirectionalShadowData(bytes, spheres, direction, cascadeCount: 3, borders);

        Assert.Equal(spheres[0], MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(0)));
        Assert.Equal(spheres[1], MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(16)));
        Assert.Equal(spheres[2], MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(32)));
        Assert.Equal(NumericsVector4.Zero, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(48)));
        Assert.Equal(direction, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(64)));
        Assert.Equal(3f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(76)));
        Assert.Equal(borders, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(80)));
    }

    [Fact]
    public void WriteHdShadowData_PacksExact208ByteHdrp14Layout()
    {
        Assert.Equal(208, HdrpRenderPipelineProvider.HdShadowDataStride);
        var bytes = new byte[HdrpRenderPipelineProvider.HdShadowDataStride];
        bytes.AsSpan().Fill(0xAA);

        var rot0 = new NumericsVector3(1f, 0.1f, 0.2f);
        var rot1 = new NumericsVector3(-0.1f, 0.9f, 0.3f);
        var rot2 = new NumericsVector3(0.4f, -0.5f, 0.8f);
        var pos = new NumericsVector3(12f, -3.5f, 42f);
        var proj = new NumericsVector4(0.5f, -0.5f, -0.02f, 1.0f);
        var atlasOffset = new NumericsVector2(0.25f, 0.5f);
        var shadowMapSize = new NumericsVector2(1024f, 1024f);
        var cacheDelta = new NumericsVector3(0.5f, -0.25f, 1.25f);
        var zBufferParam = new NumericsVector4(1f, 2f, 3f, 4f);
        var shadowToWorld = new NumericsMatrix4x4(
            1f, 2f, 3f, 4f,
            5f, 6f, 7f, 8f,
            9f, 10f, 11f, 12f,
            13f, 14f, 15f, 16f);

        HdrpRenderPipelineProvider.WriteHdShadowData(
            bytes,
            rot0,
            rot1,
            rot2,
            pos,
            proj,
            atlasOffset,
            worldTexelSize: 0.03125f,
            normalBias: 0.75f,
            shadowMapSize,
            cacheTranslationDelta: cacheDelta,
            isInCachedAtlas: 0f,
            zBufferParam: zBufferParam,
            shadowToWorld: shadowToWorld);

        Assert.Equal(rot0, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(0)));
        Assert.Equal(rot1, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(12)));
        Assert.Equal(rot2, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(24)));
        Assert.Equal(pos, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(36)));
        Assert.Equal(proj, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(48)));
        Assert.Equal(atlasOffset, MemoryMarshal.Read<NumericsVector2>(bytes.AsSpan(64)));
        Assert.Equal(0.03125f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(72)));
        Assert.Equal(0.75f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(76)));
        Assert.Equal(zBufferParam, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(80)));
        Assert.Equal(shadowMapSize, MemoryMarshal.Read<NumericsVector2>(bytes.AsSpan(96)));
        for (int offset = 104; offset < 128; offset += 4)
        {
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)));
        }
        Assert.Equal(cacheDelta, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(128)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(140)));
        Assert.Equal(shadowToWorld, MemoryMarshal.Read<NumericsMatrix4x4>(bytes.AsSpan(144)));
    }

    [Fact]
    public void WriteDirectionalLightData_ShadowFields_PackExactHdrp14Offsets()
    {
        var bytes = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStride];
        bytes.AsSpan().Fill(0xAA);

        var shadowTint = new NumericsVector3(0.08f, 0.12f, 0.22f);
        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            bytes,
            forwardLH: new NumericsVector3(0f, -1f, 0f),
            linearColorIntensity: new NumericsVector3(3f, 2.5f, 2f),
            lightLayers: 0xA5u,
            affectDiffuse: true,
            affectSpecular: true,
            shadowIndex: 0,
            shadowTintLinear: shadowTint,
            shadowDimmer: 0.95f,
            penumbraTint: 1f,
            shadowMaskChannel: 2);

        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(68)));
        Assert.Equal(shadowTint, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(104)));
        Assert.Equal(0.95f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(116)));
        Assert.Equal(new NumericsVector4(0f, 0f, 1f, 0f), MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(136)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(160)));
    }

    [Fact]
    public void WritePunctualLightData_PacksExact224ByteHdrp14Layout()
    {
        Assert.Equal(224, HdrpRenderPipelineProvider.PunctualLightDataStride);
        var bytes = new byte[HdrpRenderPipelineProvider.PunctualLightDataStride];
        bytes.AsSpan().Fill(0xAA);

        var posRws = new NumericsVector3(4.5f, 2.25f, -7.5f);
        var rawForward = new NumericsVector3(0.3f, -0.8f, 0.5f);
        var expectedForward = NumericsVector3.Normalize(rawForward);
        var color = new NumericsVector3(12f, 8f, 4f);
        var shadowTint = new NumericsVector3(0.1f, 0.05f, 0.15f);

        HdrpRenderPipelineProvider.WritePunctualLightData(
            bytes,
            lightType: HdrpRenderPipelineProvider.HdrpLightTypeSpot,
            positionRWS: posRws,
            forwardLH: rawForward,
            linearColorIntensity: color,
            range: 20f,
            lightLayers: 0x21u,
            angleScale: 2.5f,
            angleOffset: -1.25f,
            rangeAttenuationScale: 0f,
            rangeAttenuationBias: 1f,
            radiusSq: 0.04f,
            affectDiffuse: true,
            affectSpecular: false,
            shadowIndex: 5,
            shadowTintLinear: shadowTint,
            shadowDimmer: 0.85f,
            penumbraTint: 1f,
            shadowMaskChannel: 1,
            lightDimmer: 0.9f);

        Assert.Equal(posRws, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(0)));
        Assert.Equal(0x21u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(0.9f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(16)));
        Assert.Equal(2.5f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(24)));
        Assert.Equal(-1.25f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(28)));

        var writtenForward = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(32));
        var writtenRight = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(52));
        var writtenUp = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(80));
        Assert.True(NumericsVector3.Distance(expectedForward, writtenForward) < 1e-5f);
        Assert.True(MathF.Abs(NumericsVector3.Dot(writtenForward, writtenRight)) < 1e-5f);
        Assert.True(MathF.Abs(NumericsVector3.Dot(writtenForward, writtenUp)) < 1e-5f);
        Assert.True(MathF.Abs(NumericsVector3.Dot(writtenRight, writtenUp)) < 1e-5f);

        Assert.Equal(HdrpRenderPipelineProvider.HdrpLightTypeSpot, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(48)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(64)));
        Assert.Equal(20f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(68)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(72)));
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(76)));
        Assert.Equal(1f / 400f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(92)), precision: 6);
        Assert.Equal(color, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(96)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(108)));
        Assert.Equal(shadowTint, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(128)));
        Assert.Equal(0.85f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(140)));
        Assert.Equal(0.002f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(152)), precision: 5);
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 0f), MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(160)));
        Assert.Equal(0.04f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(176)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(196)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(200)));
    }

    // -------------------------------------------------------------------------
    // 3. HDRP ShadowCaster Pass Prep, Keyword Stripping, Defaults & Isolation
    // -------------------------------------------------------------------------

    [Fact]
    public void PrepareShadowCasterPass_StripsForwardAndShadingKeywordsAndSupportsTrailingShadowmask()
    {
        var shadowPass = new SyntheticPassDef(
            "ShadowCaster",
            "SHADOWCASTER",
            [
                (["_ALPHATEST_ON", "_DISABLE_SSR_TRANSPARENT"], MinimalStage)
            ],
            [
                (["_ALPHATEST_ON", "_DISABLE_SSR_TRANSPARENT", "SHADOWS_SHADOWMASK"], MinimalStage),
                (["_MASKMAP", "_DETAIL_MAP", "_NORMALMAP_TANGENT_SPACE", "INSTANCING_ON"], MinimalStage)
            ])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, ZClip = false }
        };
        var sub = CreateHdrpSubShader(shadowPass);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpShadowCaster", [sub]);

        var matKeywords = new HashSet<string>(
            [
                "_ALPHATEST_ON", "_DISABLE_SSR_TRANSPARENT", "_MASKMAP", "_DETAIL_MAP", "_NORMALMAP_TANGENT_SPACE",
                "DECALS_4RT", "LIGHT_LAYERS", "LIGHTMAP_ON", "SHADOW_MEDIUM", "INSTANCING_ON", "WRITE_DECAL_BUFFER"
            ],
            StringComparer.Ordinal);

        var prepared = HdrpRenderPipelineProvider.PrepareShadowCasterPass(
            reader, sub, shadowPass, matKeywords, new Dictionary<string, NumericsVector4>(), compatible: null);

        Assert.Contains("_ALPHATEST_ON", prepared.Keywords);
        Assert.Contains("_DISABLE_SSR_TRANSPARENT", prepared.Keywords);
        Assert.Contains("SHADOWS_SHADOWMASK", prepared.Keywords);
        Assert.DoesNotContain("_MASKMAP", prepared.Keywords);
        Assert.DoesNotContain("_DETAIL_MAP", prepared.Keywords);
        Assert.DoesNotContain("_NORMALMAP_TANGENT_SPACE", prepared.Keywords);
        Assert.DoesNotContain("INSTANCING_ON", prepared.Keywords);
        Assert.False(prepared.State.ZClip);
    }

    [Fact]
    public void PrepareFromReader_HdrpShadowCaster_PopulatesWhenPresentAndSkipsCleanlyWhenMissingOrDisabled()
    {
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer", [([], MinimalStage)], [(["DECALS_4RT"], MinimalStage)]);
        var shadowPass = new SyntheticPassDef("ShadowCaster", "SHADOWCASTER", [([], MinimalStage)], [([], MinimalStage)]);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var withShadowReader = new SyntheticShaderPreviewReader("Synthetic/HdrpLitWithShadow", [CreateHdrpSubShader(gbufferPass, shadowPass)]);
        var sceneWithShadow = ShaderPreviewService.PrepareFromReader(withShadowReader, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.NotNull(sceneWithShadow.ShadowCasterDraw);
        Assert.Equal("SHADOWCASTER", sceneWithShadow.ShadowCasterDraw!.Pass.LightMode);

        // Disabled via Material.disabledShaderPasses -> returns null cleanly without throwing.
        var disabledMat = CreateMaterial(disabledPasses: ["ShadowCaster"]);
        var sceneDisabled = ShaderPreviewService.PrepareFromReader(withShadowReader, material: disabledMat, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.Null(sceneDisabled.ShadowCasterDraw);

        // Shader with no ShadowCaster pass (e.g. unlit/fog) -> returns null cleanly without throwing.
        var noShadowReader = new SyntheticShaderPreviewReader("Synthetic/HdrpNoShadow", [CreateHdrpSubShader(gbufferPass)]);
        var sceneNoShadow = ShaderPreviewService.PrepareFromReader(noShadowReader, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.Null(sceneNoShadow.ShadowCasterDraw);
    }

    [Fact]
    public void HdrpShadowAndDecalDefaults_BindCleanlyWithStrictPipelineIsolation()
    {
        var provider = HdrpRenderPipelineProvider.Instance;
        Assert.False(provider.AllowSoftUniformFallbacks);
        Assert.False(provider.AllowRelaxedKeywordMatching);

        var dither = provider.TryProvideDefaultTexture("_DitherMaskLOD", ShaderPreviewTextureDimension.Texture3D, NumericsVector3.Zero, reversedZ: true);
        Assert.NotNull(dither);
        Assert.Equal(4, dither!.Width);
        Assert.Equal(4, dither.Height);
        Assert.Equal(16, dither.VolumeDepth);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, dither.Dimension);
        // Slice 0 is 0 everywhere; slice 15 is 255 everywhere so opaque shadows never discard.
        for (int i = 0; i < 4 * 4 * 4; i++)
        {
            Assert.Equal((byte)0, dither.Pixels[i]);
            Assert.Equal((byte)255, dither.Pixels[(15 * 4 * 4 * 4) + i]);
        }

        var decalPrepass = provider.TryProvideDefaultTexture(HdrpRenderPipelineProvider.DecalPrepassTextureName, ShaderPreviewTextureDimension.Texture2DArray, NumericsVector3.Zero, reversedZ: true);
        Assert.NotNull(decalPrepass);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, decalPrepass!.Dimension);
        Assert.Equal(1, decalPrepass.ArraySize);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, decalPrepass.Pixels);

        var cb = new ShaderPreviewBuffer(
            "HdrpGlobalsAndDecal",
            Slot: 0,
            Size: 320,
            [
                new("_ShadowBias", 0, 1, 4, false, 1, 0),
                new("_LightDirection", 0, 1, 4, false, 1, 16),
                new("unity_LODFade", 0, 1, 4, false, 1, 32),
                new(HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform, 0, 1, 4, false, 1, 48),
                new(HdrpRenderPipelineProvider.ShadowAtlasSizeUniform, 0, 1, 4, false, 1, 64),
                new(HdrpRenderPipelineProvider.CascadeShadowCountUniform, 5, 1, 1, false, 1, 80),
                new(HdrpRenderPipelineProvider.DirectionalShadowIndexUniform, 1, 1, 1, false, 1, 84),
                new(HdrpRenderPipelineProvider.EnableDecalLayersUniform, 1, 1, 1, false, 1, 88),
                new(HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform, 1, 1, 1, false, 1, 92),
                new("_ProbeExposureScale", 0, 1, 1, false, 1, 96),
                new("_ProjectionParams", 0, 1, 4, false, 1, 112),
                new(HdrpRenderPipelineProvider.NormalToWorldUniform, 0, 4, 4, true, 1, 128),
                new("_ShadowFrustumPlanes", 0, 1, 4, false, 6, 192),
                new(HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform, 5, 1, 1, false, 1, 288)
            ]);

        var passStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [cb], []);
        var forwardPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], passStage)], [(["DECALS_4RT"], MinimalStage)]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpGlobalsTest", [CreateHdrpSubShader(forwardPass)]);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        };
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.ForEnvironment(null, env), isPassCompatible: static _ => true);
        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));

        var view = NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0f, 1f, -4f), NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        byte[] packed = ShaderPreviewService.BindConstants(
            scene, draw, cb, view, proj, new NumericsVector3(0f, 1f, -4f),
            size: 256, captures: new HashSet<string>(), time: 0f, deltaTime: 0f,
            lighting: null, cameraTextures: null, motion: null, billboardTransform: null, unusedVertexParameter: null);

        Assert.Equal(NumericsVector4.Zero, MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(0)));
        Assert.Equal(NumericsVector4.One, MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(32)));
        Assert.Equal(NumericsVector4.One, MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(48)));
        Assert.Equal(NumericsVector4.One, MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(64)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(80)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(84)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(88)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(92)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(96)));
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(112)));
        Assert.Equal(NumericsMatrix4x4.Identity, MemoryMarshal.Read<NumericsMatrix4x4>(packed.AsSpan(128)));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(288)));
    }

    // -------------------------------------------------------------------------
    // 4. HDRP DecalProjector Preparation (DBufferProjector + ForwardEmissive)
    // -------------------------------------------------------------------------

    [Fact]
    public void PrepareHdrpDecalProjector_PreparesDBufferProjectorAndOptionalEmissivePass()
    {
        var decalCb = new ShaderPreviewBuffer("Decal", Slot: 2, Size: 80,
        [
            new(HdrpRenderPipelineProvider.NormalToWorldUniform, 0, 4, 4, true, 1, 0),
            new(HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform, 1, 1, 1, false, 1, 64)
        ]);
        var projectorPs = new ShaderPreviewStage(
            [0x44, 0x58, 0x42, 0x43],
            [decalCb],
            [
                new("_CameraDepthTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray),
                new(HdrpRenderPipelineProvider.DecalPrepassTextureName, Slot: 4, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray)
            ]);
        var emissivePs = new ShaderPreviewStage(
            [0x44, 0x58, 0x42, 0x43],
            [
                decalCb,
                new("ShaderVariablesGlobal", Slot: 0, Size: 32,
                [
                    new("_ProbeExposureScale", 0, 1, 1, false, 1, 0),
                    new("_TimeParameters", 0, 1, 4, false, 1, 16)
                ])
            ],
            [
                new("_CameraDepthTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray),
                new("_ExposureTexture", Slot: 1, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D),
                new(HdrpRenderPipelineProvider.DecalPrepassTextureName, Slot: 2, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray)
            ]);

        var dbufferProjector = new SyntheticPassDef("DBufferProjector", "DBufferProjector",
            [([], MinimalStage), (["INSTANCING_ON"], MinimalStage)],
            [(["DECALS_4RT"], projectorPs), (["DECALS_4RT", "INSTANCING_ON"], projectorPs)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Front,
                ZTest = ShaderPreviewDepth.Greater,
                ZWrite = false,
                Blend = true,
                ColorTargetBlends =
                [
                    new(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
                    new(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
                    new(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
                    new(true, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcColor, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcColor, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 3)
                ]
            }
        };
        var forwardEmissive = new SyntheticPassDef("DecalProjectorForwardEmissive", "DecalProjectorForwardEmissive",
            [([], MinimalStage), (["INSTANCING_ON"], MinimalStage)],
            [([], emissivePs), (["INSTANCING_ON"], emissivePs)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Front,
                ZTest = ShaderPreviewDepth.Greater,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.One,
                ColorMask = 15
            }
        };

        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpDecalProjector", [CreateHdrpSubShader(dbufferProjector, forwardEmissive)]);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        // Non-emissive material
        var nonEmissiveMat = CreateMaterial(keywords: ["INSTANCING_ON"], floats: [new("_AffectEmission", 0f)]);
        var nonEmissiveScene = ShaderPreviewService.PrepareHdrpDecalProjectorFromReader(reader, nonEmissiveMat, sceneOptions: options, isPassCompatible: static _ => true);
        var projDraw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(nonEmissiveScene.Operations));
        Assert.Equal("DBufferProjector", projDraw.Pass.LightMode);
        Assert.Equal(ShaderPreviewCull.Front, projDraw.Pass.State.Cull);
        Assert.Equal(ShaderPreviewDepth.Greater, projDraw.Pass.State.ZTest);
        Assert.False(projDraw.Pass.State.ZWrite);
        Assert.Equal(4, projDraw.Pass.State.ColorTargetBlends?.Count);
        Assert.DoesNotContain("INSTANCING_ON", projDraw.Pass.Keywords);
        Assert.Contains("_CameraDepthTexture", nonEmissiveScene.CameraTextures);
        Assert.True(nonEmissiveScene.Textures.ContainsKey(HdrpRenderPipelineProvider.DecalPrepassTextureName));
        Assert.Null(nonEmissiveScene.HdrpDecalEmissiveDraw);
        Assert.Null(nonEmissiveScene.ShadowCasterDraw);

        // Emissive material (_AffectEmission = 1)
        var emissiveMat = CreateMaterial(keywords: ["INSTANCING_ON"], floats: [new("_AffectEmission", 1f)]);
        var emissiveScene = ShaderPreviewService.PrepareHdrpDecalProjectorFromReader(reader, emissiveMat, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.NotNull(emissiveScene.HdrpDecalEmissiveDraw);
        Assert.Equal("DecalProjectorForwardEmissive", emissiveScene.HdrpDecalEmissiveDraw!.Pass.LightMode);
        Assert.True(emissiveScene.Textures.ContainsKey("_ExposureTexture"));
        Assert.True(emissiveScene.IsAnimated);

        // Disabled decals frame settings must reject cleanly
        var noDecalsOptions = options! with { HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0) };
        Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareHdrpDecalProjectorFromReader(reader, nonEmissiveMat, sceneOptions: noDecalsOptions, isPassCompatible: static _ => true));
    }

    // -------------------------------------------------------------------------
    // 5. DepthOnly + WRITE_DECAL_BUFFER (including LOD_FADE_CROSSFADE fallback)
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpDepthPrepass_PreparesWriteDecalBufferAlongsideFastDepthDrawAndHandlesLodFadeCrossfade()
    {
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer", [([], MinimalStage)], [(["DECALS_4RT"], MinimalStage)]);
        var lodFadeCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 16, [new("unity_LODFade", 0, 1, 4, false, 1, 0)]);
        var wdbPs = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [lodFadeCb], []);

        // DepthOnly compiles non-WDB without LOD_FADE_CROSSFADE, while WDB requires LOD_FADE_CROSSFADE.
        var depthOnly = new SyntheticPassDef(
            "DepthOnly",
            "DepthOnly",
            [
                ([], MinimalStage),
                (["LOD_FADE_CROSSFADE", "WRITE_DECAL_BUFFER"], MinimalStage)
            ],
            [
                ([], MinimalStage),
                (["_MASKMAP"], MinimalStage),
                (["LOD_FADE_CROSSFADE", "WRITE_DECAL_BUFFER"], wdbPs)
            ]);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpOpaqueWdb", [CreateHdrpSubShader(gbufferPass, depthOnly)]);
        var mat = CreateMaterial(keywords: ["_MASKMAP"]);

        var scene = ShaderPreviewService.PrepareFromReader(reader, mat, sceneOptions: options, isPassCompatible: static _ => true);

        Assert.NotNull(scene.HdrpDepthDraw);
        Assert.DoesNotContain("WRITE_DECAL_BUFFER", scene.HdrpDepthDraw!.Pass.Keywords);

        Assert.NotNull(scene.HdrpDecalBufferDepthDraw);
        Assert.Contains("WRITE_DECAL_BUFFER", scene.HdrpDecalBufferDepthDraw!.Pass.Keywords);
        Assert.Contains("LOD_FADE_CROSSFADE", scene.HdrpDecalBufferDepthDraw.Pass.Keywords);

        byte[] packed = ShaderPreviewService.BindConstants(
            scene,
            scene.HdrpDecalBufferDepthDraw,
            lodFadeCb,
            NumericsMatrix4x4.Identity,
            NumericsMatrix4x4.Identity,
            NumericsVector3.Zero,
            size: 256,
            captures: new HashSet<string>(),
            time: 0f,
            deltaTime: 0f,
            lighting: null,
            cameraTextures: null,
            motion: null,
            billboardTransform: null,
            unusedVertexParameter: null);
        Assert.Equal(NumericsVector4.One, MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(0)));

        // Opaque shader without WRITE_DECAL_BUFFER still populates HdrpDepthDraw and leaves HdrpDecalBufferDepthDraw null.
        var plainDepthOnly = new SyntheticPassDef("DepthOnly", "DepthOnly", [([], MinimalStage)], [([], MinimalStage)]);
        var plainReader = new SyntheticShaderPreviewReader("Synthetic/HdrpOpaquePlainDepth", [CreateHdrpSubShader(gbufferPass, plainDepthOnly)]);
        var plainScene = ShaderPreviewService.PrepareFromReader(plainReader, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.NotNull(plainScene.HdrpDepthDraw);
        Assert.Null(plainScene.HdrpDecalBufferDepthDraw);
    }

    // -------------------------------------------------------------------------
    // 6. Forward / ForwardOnly SCREEN_SPACE_SHADOWS_OFF Preference
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Forward")]
    [InlineData("ForwardOnly")]
    public void HdrpForwardPass_PrefersScreenSpaceShadowsOffOverOn(string lightMode)
    {
        var passBoth = new SyntheticPassDef(
            lightMode,
            lightMode,
            [([], MinimalStage)],
            [
                (["DECALS_4RT", "SHADOW_MEDIUM", "USE_FPTL_LIGHTLIST", "SCREEN_SPACE_SHADOWS_OFF"], MinimalStage),
                (["DECALS_4RT", "SHADOW_MEDIUM", "USE_FPTL_LIGHTLIST", "SCREEN_SPACE_SHADOWS_ON"], MinimalStage)
            ]);
        var subBoth = CreateHdrpSubShader(passBoth);
        var readerBoth = new SyntheticShaderPreviewReader($"Synthetic/Hdrp{lightMode}Both", [subBoth]);
        var frame = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4);

        // Even if material keywords carry SCREEN_SPACE_SHADOWS_ON, HDRP prefers SCREEN_SPACE_SHADOWS_OFF.
        var preparedBoth = HdrpRenderPipelineProvider.PreparePass(
            readerBoth,
            subBoth,
            passBoth,
            new HashSet<string>(["SCREEN_SPACE_SHADOWS_ON"], StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(),
            compatible: null,
            frame);
        Assert.Contains("SCREEN_SPACE_SHADOWS_OFF", preparedBoth.Keywords);
        Assert.DoesNotContain("SCREEN_SPACE_SHADOWS_ON", preparedBoth.Keywords);

        // Falls back to SCREEN_SPACE_SHADOWS_ON when SCREEN_SPACE_SHADOWS_OFF was stripped.
        var passOnOnly = new SyntheticPassDef(
            lightMode,
            lightMode,
            [([], MinimalStage)],
            [(["DECALS_4RT", "SHADOW_MEDIUM", "USE_FPTL_LIGHTLIST", "SCREEN_SPACE_SHADOWS_ON"], MinimalStage)]);
        var subOnOnly = CreateHdrpSubShader(passOnOnly);
        var readerOnOnly = new SyntheticShaderPreviewReader($"Synthetic/Hdrp{lightMode}OnOnly", [subOnOnly]);
        var preparedOnOnly = HdrpRenderPipelineProvider.PreparePass(
            readerOnOnly,
            subOnOnly,
            passOnOnly,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(),
            compatible: null,
            frame);
        Assert.Contains("SCREEN_SPACE_SHADOWS_ON", preparedOnOnly.Keywords);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ShaderPreviewSubShader CreateHdrpSubShader(params ShaderPreviewPassDefinition[] passes) =>
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", passes);

    private static Material CreateMaterial(
        string[]? keywords = null,
        string[]? disabledPasses = null,
        KeyValuePair<string, float>[]? floats = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = "SyntheticMaterial";
        mat.m_ValidKeywords = keywords ?? [];
        mat.disabledShaderPasses = disabledPasses ?? [];
        mat.m_CustomRenderQueue = -1;
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_Floats = floats ?? [],
            m_Ints = [],
            m_Colors = [],
            m_TexEnvs = []
        };
        return mat;
    }

    private static Shader CreateSerializedDBufferProjectorShader()
    {
        byte[] validVsDxbc = SceneRendererBuiltinShaders.FullscreenVs;
        byte[] validPsDxbc = HdrpDeferredLighting.Fragment(lightLayers: false).Bytecode;
        var entryPayloads = new List<byte[]>();
        uint AddPayload(ShaderGpuProgramType gpuType, byte[] bytecode)
        {
            uint index = (uint)entryPayloads.Count;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(202012090); // m_Version (PlayerParamFormat2020)
            bw.Write((int)gpuType);
            bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(0);
            bw.Write(0); // m_KeywordsSize
            var programCode = new byte[6 + bytecode.Length];
            programCode[0] = 1;
            bytecode.CopyTo(programCode.AsSpan(6));
            bw.Write(programCode.Length);
            bw.Write(programCode);
            while ((ms.Position & 3) != 0) bw.Write((byte)0);
            entryPayloads.Add(ms.ToArray());
            return index;
        }

        uint vsBlob = AddPayload(ShaderGpuProgramType.DX11VertexSM40, validVsDxbc);
        uint ps3Blob = AddPayload(ShaderGpuProgramType.DX11PixelSM40, validPsDxbc);
        uint ps4Blob = AddPayload(ShaderGpuProgramType.DX11PixelSM40, validPsDxbc);

        byte[] rawSegment;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(entryPayloads.Count);
            int offset = 4 + entryPayloads.Count * 12;
            for (int i = 0; i < entryPayloads.Count; i++)
            {
                bw.Write(offset);
                bw.Write(entryPayloads[i].Length);
                bw.Write(0);
                offset += entryPayloads[i].Length;
            }
            for (int i = 0; i < entryPayloads.Count; i++)
            {
                bw.Write(entryPayloads[i]);
            }
            rawSegment = ms.ToArray();
        }

        var compressedBuf = new byte[LZ4Codec.MaximumOutputSize(rawSegment.Length)];
        int compressedLen = LZ4Codec.Encode(rawSegment, 0, rawSegment.Length, compressedBuf, 0, compressedBuf.Length);
        var compressed = compressedBuf[..compressedLen];

        string[] keywordNames = ["DECALS_3RT", "DECALS_4RT", "INSTANCING_ON"];

        SerializedSubProgram MakeSub(uint blobIndex, ShaderGpuProgramType type, ushort[] kws)
        {
            var sub = (SerializedSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubProgram));
            sub.m_BlobIndex = blobIndex;
            sub.m_GpuProgramType = type;
            sub.m_ShaderHardwareTier = 0;
            sub.m_KeywordIndices = kws;
            sub.m_Parameters = null;
            sub.m_VectorParams = [];
            sub.m_MatrixParams = [];
            sub.m_TextureParams = [];
            sub.m_BufferParams = [];
            sub.m_ConstantBuffers = [];
            sub.m_ConstantBufferBindings = [];
            sub.m_UAVParams = [];
            sub.m_Samplers = [];
            return sub;
        }

        SerializedProgram MakeProgram(SerializedSubProgram[] subs)
        {
            var prog = (SerializedProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgram));
            prog.m_SubPrograms = subs;
            prog.m_PlayerSubPrograms = [];
            prog.m_ParameterBlobIndices = [];
            prog.m_CommonParameters = null;
            return prog;
        }

        var emptyProg = MakeProgram([]);
        var state = CreateSerializedState(
            cull: 1f,  // Front
            zTest: 5f, // Greater
            zWrite: 0f,
            rtSeparateBlend: true,
            targets:
            [
                CreateSerializedBlend(5f, 10f, 0f, 10f, 0f, 0f, "_DecalColorMask0", 15f),
                CreateSerializedBlend(5f, 10f, 0f, 10f, 0f, 0f, "_DecalColorMask1", 15f),
                CreateSerializedBlend(5f, 10f, 0f, 10f, 0f, 0f, "_DecalColorMask2", 15f),
                CreateSerializedBlend(0f, 6f, 0f, 6f, 0f, 0f, "_DecalColorMask3", 3f)
            ]);
        state.m_Name = "DBufferProjector";
        state.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        state.m_Tags.tags = [new("LightMode", "DBufferProjector")];

        var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        pass.m_Type = PassType.Normal;
        pass.m_State = state;
        pass.m_Tags = state.m_Tags;
        pass.m_NameIndices = [];
        pass.progVertex = MakeProgram(
        [
            MakeSub(vsBlob, ShaderGpuProgramType.DX11VertexSM40, []),
            MakeSub(vsBlob, ShaderGpuProgramType.DX11VertexSM40, [2])
        ]);
        pass.progFragment = MakeProgram(
        [
            MakeSub(ps3Blob, ShaderGpuProgramType.DX11PixelSM40, [0]),
            MakeSub(ps4Blob, ShaderGpuProgramType.DX11PixelSM40, [1]),
            MakeSub(ps4Blob, ShaderGpuProgramType.DX11PixelSM40, [1, 2])
        ]);
        pass.progGeometry = emptyProg;
        pass.progHull = emptyProg;
        pass.progDomain = emptyProg;

        var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
        subShader.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        subShader.m_Tags.tags = [new("RenderPipeline", "HDRenderPipeline")];
        subShader.m_Passes = [pass];

        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = [];

        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Synthetic/SerializedDBufferProjector";
        form.m_FallbackName = "";
        form.m_PropInfo = propInfo;
        form.m_Dependencies = [];
        form.m_KeywordNames = keywordNames;
        form.m_SubShaders = [subShader];

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [2022, 3, 39, 1];
        shader.m_Name = form.m_Name;
        shader.m_ParsedForm = form;
        shader.platforms = [ShaderCompilerPlatform.D3D11];
        shader.offsets = [[0u]];
        shader.compressedLengths = [[(uint)compressed.Length]];
        shader.decompressedLengths = [[(uint)rawSegment.Length]];
        shader.compressedBlob = compressed;
        return shader;
    }

    private static SerializedShaderFloatValue FloatVal(float val, string name = "")
    {
        var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
        fv.val = val;
        fv.name = name;
        return fv;
    }

    private static SerializedShaderRTBlendState CreateSerializedBlend(
        float srcBlend, float destBlend, float srcBlendAlpha, float destBlendAlpha,
        float blendOp, float blendOpAlpha, string colMaskProp, float colMaskVal)
    {
        var blend = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
        blend.srcBlend = FloatVal(srcBlend);
        blend.destBlend = FloatVal(destBlend);
        blend.srcBlendAlpha = FloatVal(srcBlendAlpha);
        blend.destBlendAlpha = FloatVal(destBlendAlpha);
        blend.blendOp = FloatVal(blendOp);
        blend.blendOpAlpha = FloatVal(blendOpAlpha);
        blend.colMask = FloatVal(colMaskVal, colMaskProp);
        return blend;
    }

    private static SerializedShaderState CreateSerializedState(
        float cull, float zTest, float zWrite, bool rtSeparateBlend, SerializedShaderRTBlendState[] targets)
    {
        var stencil = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
        stencil.pass = FloatVal(0f);
        stencil.fail = FloatVal(0f);
        stencil.zFail = FloatVal(0f);
        stencil.comp = FloatVal(8f);

        var fogColor = (SerializedShaderVectorValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderVectorValue));
        fogColor.x = FloatVal(0f);
        fogColor.y = FloatVal(0f);
        fogColor.z = FloatVal(0f);
        fogColor.w = FloatVal(0f);
        fogColor.name = "";

        var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        state.m_Name = "";
        state.rtBlend = targets;
        state.rtSeparateBlend = rtSeparateBlend;
        state.zClip = FloatVal(1f);
        state.zTest = FloatVal(zTest);
        state.zWrite = FloatVal(zWrite);
        state.culling = FloatVal(cull);
        state.conservative = FloatVal(0f);
        state.offsetFactor = FloatVal(0f);
        state.offsetUnits = FloatVal(0f);
        state.alphaToMask = FloatVal(0f);
        state.stencilOp = stencil;
        state.stencilOpFront = stencil;
        state.stencilOpBack = stencil;
        state.stencilReadMask = FloatVal(255f);
        state.stencilWriteMask = FloatVal(255f);
        state.stencilRef = FloatVal(0f);
        state.fogStart = FloatVal(0f);
        state.fogEnd = FloatVal(0f);
        state.fogDensity = FloatVal(0f);
        state.fogColor = fogColor;
        state.fogMode = FogMode.Unknown;
        state.gpuProgramID = 0;
        state.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        state.m_Tags.tags = [];
        state.m_LOD = 0;
        state.lighting = false;
        return state;
    }

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
    {
        public override bool HasDirect3D11 => true;
        public ShaderPreviewState State { get; init; } = new()
        {
            Cull = ShaderPreviewCull.Back,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true
        };
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, NumericsVector4>? values = null) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = values ?? new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<string> DefaultKeywords { get; } = [];
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef synthetic) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => synthetic.VertexVariants.Select(v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => synthetic.PixelVariants.Select(p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is not SyntheticPassDef synthetic)
            {
                throw new NotSupportedException($"Unsupported synthetic pass '{pass.DisplayName}'.");
            }
            var vs = MatchStage(synthetic.VertexVariants, enabledKeywords, pass.DisplayName, "vertex");
            var ps = MatchStage(synthetic.PixelVariants, enabledKeywords, pass.DisplayName, "pixel");
            var combined = vs.Keywords.Concat(ps.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, combined, synthetic.State, vs.Stage, ps.Stage);
        }

        private static (string[] Keywords, ShaderPreviewStage Stage) MatchStage(
            (string[] Keywords, ShaderPreviewStage Stage)[] variants,
            IReadOnlySet<string> enabledKeywords,
            string passName,
            string stageName)
        {
            var stageDeclared = new HashSet<string>(variants.SelectMany(v => v.Keywords), StringComparer.Ordinal);
            var expected = new HashSet<string>(enabledKeywords.Where(stageDeclared.Contains), StringComparer.Ordinal);
            foreach (var variant in variants)
            {
                if (variant.Keywords.Length == expected.Count && variant.Keywords.All(expected.Contains))
                {
                    return variant;
                }
            }
            throw new NotSupportedException($"Pass '{passName}' has no exact synthetic {stageName} variant for [{string.Join(", ", expected)}].");
        }
    }
}
