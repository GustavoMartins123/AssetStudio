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
        var builtIn = BuiltInRenderPipelineProvider.Instance;
        Assert.Same(dither, builtIn.TryProvideDefaultTexture("_DitherMaskLOD", ShaderPreviewTextureDimension.Texture3D, NumericsVector3.Zero, reversedZ: false));
        Assert.Null(builtIn.TryProvideDefaultTexture("_DitherMaskLOD", ShaderPreviewTextureDimension.Texture2D, NumericsVector3.Zero, reversedZ: false));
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

    [Theory]
    [InlineData("DBufferProjector")]
    [InlineData("DecalProjectorForwardEmissive")]
    public void PrepareHdrpDecalProjector_RequiresMaterialLodCrossfadeKeyword(string lodPassMode)
    {
        const string lodCrossfade = "LOD_FADE_CROSSFADE";
        bool projectorUsesLodCrossfade = lodPassMode == "DBufferProjector";
        string[] projectorKeywords = projectorUsesLodCrossfade ? ["DECALS_4RT", lodCrossfade] : ["DECALS_4RT"];
        string[] emissiveKeywords = projectorUsesLodCrossfade ? [] : [lodCrossfade];
        var projector = new SyntheticPassDef("DBufferProjector", "DBufferProjector",
            [([], MinimalStage)], [(projectorKeywords, MinimalStage)]);
        var emissive = new SyntheticPassDef("DecalProjectorForwardEmissive", "DecalProjectorForwardEmissive",
            [([], MinimalStage)], [(emissiveKeywords, MinimalStage)]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpDecalProjectorLod", [CreateHdrpSubShader(projector, emissive)]);
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        });

        ShaderPreviewScene Prepare(string[] keywords) => ShaderPreviewService.PrepareHdrpDecalProjectorFromReader(
            reader, CreateMaterial(keywords: keywords, floats: [new("_AffectEmission", 1f)]),
            sceneOptions: options, isPassCompatible: static _ => true);

        var error = Assert.Throws<NotSupportedException>(() => Prepare([]));
        Assert.Contains(lodPassMode, error.Message);
        var scene = Prepare([lodCrossfade]);
        var draw = projectorUsesLodCrossfade
            ? Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations))
            : Assert.IsType<ShaderPreviewDraw>(scene.HdrpDecalEmissiveDraw);
        Assert.Contains(lodCrossfade, draw.Pass.Keywords);
    }

    // -------------------------------------------------------------------------
    // 5. DepthOnly + WRITE_DECAL_BUFFER
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpDepthPrepass_PreparesWriteDecalBufferWithMaterialLodCrossfadeAndRejectsMissingVariant()
    {
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer", [([], MinimalStage)], [(["DECALS_4RT"], MinimalStage)]);
        var lodFadeCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 16, [new("unity_LODFade", 0, 1, 4, false, 1, 0)]);
        var wdbPs = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [lodFadeCb], []);

        // The fast depth pass exists with and without crossfade. Writing the decal buffer requires crossfade in this shader.
        var depthOnly = new SyntheticPassDef(
            "DepthOnly",
            "DepthOnly",
            [
                ([], MinimalStage),
                (["LOD_FADE_CROSSFADE"], MinimalStage),
                (["LOD_FADE_CROSSFADE", "WRITE_DECAL_BUFFER"], MinimalStage)
            ],
            [
                ([], MinimalStage),
                (["_MASKMAP"], MinimalStage),
                (["LOD_FADE_CROSSFADE"], MinimalStage),
                (["LOD_FADE_CROSSFADE", "WRITE_DECAL_BUFFER"], wdbPs)
            ]);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpOpaqueWdb", [CreateHdrpSubShader(gbufferPass, depthOnly)]);
        var error = Assert.Throws<NotSupportedException>(() => ShaderPreviewService.PrepareFromReader(
            reader, CreateMaterial(keywords: ["_MASKMAP"]), sceneOptions: options, isPassCompatible: static _ => true));
        Assert.Contains("DepthOnly", error.Message);
        Assert.Contains("WRITE_DECAL_BUFFER", error.Message);

        var mat = CreateMaterial(keywords: ["_MASKMAP", "LOD_FADE_CROSSFADE"]);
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
    // 7. Multi-Version HDRP 12 / 14 / 17 Structured Buffer Writers
    // -------------------------------------------------------------------------

    [Fact]
    public void WriteDirectionalLightData_DispatchesExact176ByteHdrp17Layout()
    {
        Assert.Equal(176, HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17);
        var bytes = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17];
        bytes.AsSpan().Fill(0xAA);

        var forward = NumericsVector3.Normalize(new NumericsVector3(0.2f, -0.9f, 0.35f));
        var right = new NumericsVector3(0.5f, 0f, 0f);
        var up = new NumericsVector3(0f, 0f, 0.25f);
        var color = new NumericsVector3(4.5f, 3.5f, 2.5f);
        var shadowTint = new NumericsVector3(0.05f, 0.08f, 0.12f);
        var cookieSo = new NumericsVector4(0.5f, 0.5f, 0.25f, 0.25f);

        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            bytes,
            forwardLH: forward,
            linearColorIntensity: color,
            lightLayers: 0x13u,
            affectDiffuse: true,
            affectSpecular: false,
            shadowIndex: 2,
            shadowTintLinear: shadowTint,
            shadowDimmer: 0.9f,
            penumbraTint: 0.75f,
            shadowMaskChannel: 3,
            cookieMode: 1,
            cookieScaleOffset: cookieSo,
            rightLH: right,
            upLH: up,
            lightDimmer: 0.8f);

        Assert.Equal(0x13u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(forward, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(16)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28)));
        Assert.Equal(cookieSo, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(32)));
        Assert.Equal(right, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(48)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(60)));
        Assert.Equal(up, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(64)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(76)));
        Assert.Equal(color, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(80)));
        Assert.Equal(shadowTint, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(96)));
        Assert.Equal(0.9f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(108)));
        Assert.Equal(0.002f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(120)), precision: 5);
        Assert.Equal(0xFF, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(124)));
        Assert.Equal(new NumericsVector4(0f, 0f, 0f, 1f), MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(128)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(144)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(148)));
        Assert.Equal(0.8f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(152)));
        Assert.Equal(0.75f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(160)));
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(172)));
    }

    [Fact]
    public void WriteDirectionalShadowData_SupportsBoth96ByteHdrp12And104ByteHdrp14Layouts()
    {
        Assert.Equal(96, HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp12);
        Assert.Equal(104, HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14);

        var bytes104 = new byte[HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14];
        bytes104.AsSpan().Fill(0xAA);
        NumericsVector4[] spheres = [new(1f, 2f, 3f, 64f), new(-1f, -2f, -3f, 256f)];
        var direction = new NumericsVector3(0f, -1f, 0f);
        var borders = new NumericsVector4(0.1f, 0.2f, 0.3f, 0.4f);

        HdrpRenderPipelineProvider.WriteDirectionalShadowData(
            bytes104, spheres, direction, cascadeCount: 2, borders, fadeScale: 0.0005f, fadeBias: -0.25f);

        Assert.Equal(spheres[0], MemoryMarshal.Read<NumericsVector4>(bytes104.AsSpan(0)));
        Assert.Equal(spheres[1], MemoryMarshal.Read<NumericsVector4>(bytes104.AsSpan(16)));
        Assert.Equal(direction, MemoryMarshal.Read<NumericsVector3>(bytes104.AsSpan(64)));
        Assert.Equal(2f, BinaryPrimitives.ReadSingleLittleEndian(bytes104.AsSpan(76)));
        Assert.Equal(borders, MemoryMarshal.Read<NumericsVector4>(bytes104.AsSpan(80)));
        Assert.Equal(0.0005f, BinaryPrimitives.ReadSingleLittleEndian(bytes104.AsSpan(96)));
        Assert.Equal(-0.25f, BinaryPrimitives.ReadSingleLittleEndian(bytes104.AsSpan(100)));
    }

    [Fact]
    public void WriteHdShadowData_Supports240ByteHdrp17Layout()
    {
        Assert.Equal(240, HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17);
        var bytes240 = new byte[HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17];
        bytes240.AsSpan().Fill(0xAA);

        var rot0 = new NumericsVector3(1f, 0f, 0f);
        var rot1 = new NumericsVector3(0f, 1f, 0f);
        var rot2 = new NumericsVector3(0f, 0f, 1f);
        var pos = new NumericsVector3(5f, 6f, 7f);
        var proj = new NumericsVector4(0.25f, -0.25f, -0.01f, 1f);
        var atlasOffset = new NumericsVector2(0.5f, 0.25f);
        var shadowMapSize = new NumericsVector2(512f, 512f);
        var cacheDelta = new NumericsVector3(1f, -2f, 3f);
        var zBufferParam = new NumericsVector4(9f, 1f, 0.1f, 0.01f);
        var shadowToWorld = new NumericsMatrix4x4(
            1f, 2f, 3f, 4f,
            5f, 6f, 7f, 8f,
            9f, 10f, 11f, 12f,
            13f, 14f, 15f, 16f);
        var filter0 = new NumericsVector4(0.1f, 0.2f, 0.3f, 0.4f);
        var pcss0 = new NumericsVector4(1.1f, 1.2f, 1.3f, 1.4f);
        var pcss1 = new NumericsVector4(2.1f, 2.2f, 2.3f, 2.4f);

        HdrpRenderPipelineProvider.WriteHdShadowData(
            bytes240,
            rot0, rot1, rot2, pos, proj, atlasOffset,
            worldTexelSize: 0.05f, normalBias: 0.5f, shadowMapSize,
            cacheTranslationDelta: cacheDelta, isInCachedAtlas: 1f,
            zBufferParam: zBufferParam, shadowToWorld: shadowToWorld,
            shadowFilterParams0: filter0,
            dirLightPCSSParams0: pcss0,
            dirLightPCSSParams1: pcss1);

        Assert.Equal(filter0, MemoryMarshal.Read<NumericsVector4>(bytes240.AsSpan(112)));
        Assert.Equal(pcss0, MemoryMarshal.Read<NumericsVector4>(bytes240.AsSpan(128)));
        Assert.Equal(pcss1, MemoryMarshal.Read<NumericsVector4>(bytes240.AsSpan(144)));
        Assert.Equal(cacheDelta, MemoryMarshal.Read<NumericsVector3>(bytes240.AsSpan(160)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes240.AsSpan(172)));
        Assert.Equal(shadowToWorld, MemoryMarshal.Read<NumericsMatrix4x4>(bytes240.AsSpan(176)));
    }

    [Fact]
    public void WritePunctualLightData_PacksAreaRectTubeAndProjectorCookieFields()
    {
        var bytes = new byte[HdrpRenderPipelineProvider.PunctualLightDataStride];
        bytes.AsSpan().Fill(0xAA);

        var right = new NumericsVector3(2f, 0f, 0f);
        var up = new NumericsVector3(0f, 3f, 0f);
        var areaSize = new NumericsVector4(4.5f, 2.25f, 0.5f, 0.2f);
        var cookieSo = new NumericsVector4(0.25f, 0.25f, 0.5f, 0.75f);

        HdrpRenderPipelineProvider.WritePunctualLightData(
            bytes,
            lightType: HdrpRenderPipelineProvider.HdrpLightTypeRectangle,
            positionRWS: new NumericsVector3(1f, 2f, 3f),
            forwardLH: new NumericsVector3(0f, 0f, 1f),
            linearColorIntensity: new NumericsVector3(10f, 20f, 30f),
            range: 15f,
            rightLH: right,
            upLH: up,
            size: areaSize,
            cookieMode: 1,
            cookieScaleOffset: cookieSo,
            iesCut: 0.85f,
            boxLightSafeExtent: 1.0f);

        Assert.Equal(0.85f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(44)));
        Assert.Equal(HdrpRenderPipelineProvider.HdrpLightTypeRectangle, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(48)));
        Assert.Equal(right, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(52)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(72)));
        Assert.Equal(up, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(80)));
        Assert.Equal(cookieSo, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(112)));
        Assert.Equal(areaSize, MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(176)));
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(220)));
    }

    // -------------------------------------------------------------------------
    // 8. Inverse-AO Default Fix & 64x64x3 Heitz 2016 _LtcData LUT
    // -------------------------------------------------------------------------

    [Fact]
    public void AmbientOcclusionTextureDefault_IsBlackForInverseAoContract()
    {
        var ao = HdrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_AmbientOcclusionTexture",
            ShaderPreviewTextureDimension.Texture2DArray,
            NumericsVector3.Zero,
            reversedZ: true);

        Assert.NotNull(ao);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, ao!.Dimension);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, ao.Pixels[..4]);
    }

    [Fact]
    public void HdrpLtcLut_Provides64x64x3FiniteSymmetricPositiveDeterminantMatrices()
    {
        var ltc = HdrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_LtcData",
            ShaderPreviewTextureDimension.Texture2DArray,
            NumericsVector3.Zero,
            reversedZ: true);

        Assert.NotNull(ltc);
        Assert.Same(HdrpLtcLut.Texture, ltc);
        Assert.Equal(64, ltc!.Width);
        Assert.Equal(64, ltc.Height);
        Assert.Equal(3, ltc.ArraySize);
        Assert.Equal(PreviewTextureFormat.Rgba16Float, ltc.Format);
        Assert.Equal(8, ltc.BytesPerBlock);
        Assert.Equal(1, ltc.Filter);
        Assert.Equal(1, ltc.Wrap);
        Assert.Equal(3 * 64 * 64 * 8, ltc.Pixels.Length);

        ReadOnlySpan<Half> halves = MemoryMarshal.Cast<byte, Half>(ltc.Pixels);
        for (int slice = 0; slice < 3; slice++)
        {
            for (int y = 0; y < 64; y++)
            {
                for (int x = 0; x < 64; x++)
                {
                    int o = (slice * 64 * 64 + y * 64 + x) * 4;
                    float r = (float)halves[o];
                    float g = (float)halves[o + 1];
                    float b = (float)halves[o + 2];
                    float a = (float)halves[o + 3];

                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite LTC texel at slice={slice} ({x},{y}): ({r},{g},{b},{a})");
                    Assert.True(r > 0f && b > 0f,
                        $"Non-positive LTC diagonal at slice={slice} ({x},{y}): R={r}, B={b}");
                    Assert.True(r - g * a > 0f,
                        $"Non-positive LTC determinant factor at slice={slice} ({x},{y}): R-G*A={r - g * a}");

                    if (slice == HdrpLtcLut.IdentitySlice)
                    {
                        Assert.Equal(1f, r);
                        Assert.Equal(0f, g);
                        Assert.Equal(1f, b);
                        Assert.Equal(0f, a);
                    }
                    else if (y == 0)
                    {
                        // Normal incidence rotational symmetry: diagonal isotropic matrix (R == B, G == 0, A == 0).
                        Assert.Equal(0f, g);
                        Assert.Equal(0f, a);
                        Assert.True(MathF.Abs(r - b) <= 0.01f,
                            $"Normal incidence anisotropy at slice={slice} x={x}: R={r}, B={b}");
                    }
                }
            }
        }

        // GGX sanity checks: smooth normal incidence narrows to ~1/(2*alpha)=500, rough approaches ~1,
        // mid-angle smooth reflects along -X (G < 0, A > 0, B > R).
        int ggxSmoothNormal = (HdrpLtcLut.GgxSlice * 64 * 64 + 0 * 64 + 0) * 4;
        Assert.InRange((float)halves[ggxSmoothNormal], 450f, 550f);

        int ggxRoughNormal = (HdrpLtcLut.GgxSlice * 64 * 64 + 0 * 64 + 63) * 4;
        Assert.InRange((float)halves[ggxRoughNormal], 0.7f, 1.3f);

        int ggxMidSmooth = (HdrpLtcLut.GgxSlice * 64 * 64 + 31 * 64 + 0) * 4;
        Assert.True((float)halves[ggxMidSmooth + 1] < -0.5f, "Expected negative G reflection tilt for smooth GGX.");
        Assert.True((float)halves[ggxMidSmooth + 3] > 100f, "Expected positive A shear term for smooth GGX.");
        Assert.True((float)halves[ggxMidSmooth + 2] > (float)halves[ggxMidSmooth], "Expected foreshortened B > R for smooth GGX.");

        // Disney Diffuse sanity check: near identity across all angles/roughnesses.
        int disneyMid = (HdrpLtcLut.DisneyDiffuseSlice * 64 * 64 + 31 * 64 + 32) * 4;
        Assert.InRange((float)halves[disneyMid], 0.7f, 1.3f);
        Assert.InRange((float)halves[disneyMid + 2], 0.7f, 1.3f);
    }

    // -------------------------------------------------------------------------
    // 9. All 6 HDRP/Lit MaterialIDs + Clear Coat + DiffusionProfile Defaults
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 0f)]
    [InlineData(1, 0f)]
    [InlineData(2, 0f)]
    [InlineData(3, 0f)]
    [InlineData(4, 0f)]
    [InlineData(5, 0f)]
    [InlineData(1, 1f)]
    [InlineData(2, 0.75f)]
    [InlineData(3, 0.5f)]
    public void HdrpLit_SelectColorPass_AcceptsAllMaterialIdsAndClearCoat(int materialId, float coatMask)
    {
        var gbuffer = new ShaderPreviewPassDefinition(PassType.Normal, "GBuffer", "GBuffer", "", [0], [0]);
        var forward = new ShaderPreviewPassDefinition(PassType.Normal, "Forward", "Forward", "", [0], [0]);
        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_SurfaceType"] = NumericsVector4.Zero,
            ["_MaterialID"] = new(materialId, 0f, 0f, 0f),
            ["_CoatMask"] = new(coatMask, 0f, 0f, 0f)
        };

        var selected = HdrpRenderPipelineProvider.SelectColorPass("HDRP/Lit", [forward, gbuffer], values, 2000);
        Assert.Same(gbuffer, selected);
    }

    [Fact]
    public void HdrpDiffusionProfileDefaults_BindValidNeutralProfileValues()
    {
        var cb = new ShaderPreviewBuffer(
            "ShaderVariablesGlobal",
            Slot: 0,
            Size: 1312,
            [
                new("_ShapeParamsAndMaxScatterDists", 0, 1, 4, false, 16, 0),
                new("_TransmissionTintsAndFresnel0", 0, 1, 4, false, 16, 256),
                new("_WorldScalesAndFilterRadiiAndThicknessRemaps", 0, 1, 4, false, 16, 512),
                new("_DualLobeAndDiffusePower", 0, 1, 4, false, 16, 768),
                new("_DiffusionProfileHashTable", 5, 1, 4, false, 16, 1024),
                new("_DiffusionProfileCount", 5, 1, 1, false, 1, 1280)
            ]);
        var stage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [cb], []);
        var forward = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], stage)], [([], MinimalStage)]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpSssDefaults", [CreateHdrpSubShader(forward)]);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition };
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.ForEnvironment(null, env), isPassCompatible: static _ => true);
        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));

        byte[] packed = ShaderPreviewService.BindConstants(
            scene, draw, cb, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            size: 256, captures: new HashSet<string>(), time: 0f, deltaTime: 0f,
            lighting: null, cameraTextures: null, motion: null, billboardTransform: null, unusedVertexParameter: null);

        Assert.Equal(new NumericsVector4(16777216f, 16777216f, 16777216f, 0f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(0)));
        Assert.Equal(new NumericsVector4(0f, 0f, 0f, 0.04f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(256)));
        Assert.Equal(new NumericsVector4(1f, 0f, 0f, 1f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(512)));
        Assert.Equal(new NumericsVector4(1f, 1f, 0f, 0f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(768)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(1024)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(1280)));
    }

    // -------------------------------------------------------------------------
    // 10. DistortionVectors-Only & Dual-Pass Preparation
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpDistortionVectorsOnlyShader_PreparesCleanlyInSceneAndStandaloneModes()
    {
        var psStage = new ShaderPreviewStage(
            [0x44, 0x58, 0x42, 0x43],
            [
                new("ShaderVariablesGlobal", Slot: 0, Size: 64,
                [
                    new("_ScreenSize", 0, 1, 4, false, 1, 0),
                    new("_ZBufferParams", 0, 1, 4, false, 1, 16),
                    new("_ScreenParams", 0, 1, 4, false, 1, 32),
                    new("_TimeParameters", 0, 1, 4, false, 1, 48)
                ])
            ],
            [
                new("_CameraDepthTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray)
            ]);
        var distortionPass = new SyntheticPassDef(
            "DistortionVectors",
            "DistortionVectors",
            [(["_SURFACE_TYPE_TRANSPARENT"], MinimalStage)],
            [(["_SURFACE_TYPE_TRANSPARENT"], psStage)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.One,
                Destination = ShaderPreviewBlend.One
            }
        };

        var reader = new SyntheticShaderPreviewReader("Shader Graphs/SyntheticDistortionOnly", [CreateHdrpSubShader(distortionPass)]);
        var mat = CreateMaterial(keywords: ["_SURFACE_TYPE_TRANSPARENT"]);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        // Scene 3D mode (sceneCameraTextures = true)
        var scene3D = ShaderPreviewService.PrepareFromReader(
            reader, mat, sceneCameraTextures: true, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.True(scene3D.IsHdrpDistortionOnly);
        Assert.NotNull(scene3D.HdrpDistortionDraw);
        Assert.Equal("DistortionVectors", scene3D.HdrpDistortionDraw!.Pass.LightMode);
        Assert.Contains("_CameraDepthTexture", scene3D.CameraTextures);
        Assert.Null(scene3D.ShadowCasterDraw);
        Assert.Null(scene3D.HdrpDepthDraw);

        // Standalone preview mode (sceneCameraTextures = false) also binds neutral _CameraDepthTexture
        var standalone = ShaderPreviewService.PrepareFromReader(
            reader, mat, sceneCameraTextures: false, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.True(standalone.IsHdrpDistortionOnly);
        Assert.True(standalone.Textures.ContainsKey("_CameraDepthTexture"));

        // Dual-pass shader (ForwardOnly + DistortionVectors) sets HdrpDistortionDraw with IsHdrpDistortionOnly = false.
        var forwardOnly = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], MinimalStage)], [(["DECALS_4RT"], MinimalStage)]);
        var dualReader = new SyntheticShaderPreviewReader("Synthetic/HdrpDualDistortion", [CreateHdrpSubShader(forwardOnly, distortionPass)]);
        var enabledMat = CreateMaterial(keywords: ["_SURFACE_TYPE_TRANSPARENT"], floats: [new("_DistortionEnable", 1f)]);
        var dualScene = ShaderPreviewService.PrepareFromReader(
            dualReader, enabledMat, sceneCameraTextures: true, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.False(dualScene.IsHdrpDistortionOnly);
        Assert.NotNull(dualScene.HdrpDistortionDraw);
        Assert.Equal("DistortionVectors", dualScene.HdrpDistortionDraw!.Pass.LightMode);

        // Disabled DistortionVectors pass skips HdrpDistortionDraw cleanly.
        var disabledMat = CreateMaterial(keywords: ["_SURFACE_TYPE_TRANSPARENT"], disabledPasses: ["DistortionVectors"]);
        var disabledScene = ShaderPreviewService.PrepareFromReader(
            dualReader, disabledMat, sceneCameraTextures: true, sceneOptions: options, isPassCompatible: static _ => true);
        Assert.Null(disabledScene.HdrpDistortionDraw);
    }

    // -------------------------------------------------------------------------
    // 11. HDRP 12 & HDRP 17 Keywords, Uniforms, Textures & StructuredBuffers
    // -------------------------------------------------------------------------

    [Fact]
    public void Hdrp12ForwardContract_ResolvesEnv2DTexturesAndUniforms()
    {
        var cb = new ShaderPreviewBuffer(
            "ShaderVariablesGlobal",
            Slot: 0,
            Size: 3088,
            [
                new("_Env2DCaptureVP", 0, 4, 4, true, 32, 0),
                new("_Env2DCaptureForward", 0, 1, 4, false, 32, 2048),
                new("_Env2DAtlasScaleOffset", 0, 1, 4, false, 32, 2560),
                new("_PlanarAtlasData", 0, 1, 4, false, 1, 3072)
            ]);
        var ps = new ShaderPreviewStage(
            [0x44, 0x58, 0x42, 0x43],
            [cb],
            [new("_Env2DTextures", Slot: 10, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)]);
        var pass = new SyntheticPassDef(
            "Forward",
            "Forward",
            [([], MinimalStage)],
            [(["PROBE_VOLUMES_OFF", "DECALS_4RT", "SHADOW_MEDIUM", "SCREEN_SPACE_SHADOWS_OFF", "USE_CLUSTERED_LIGHTLIST"], ps)]);

        var reader = new SyntheticShaderPreviewReader("Synthetic/Hdrp12Forward", [CreateHdrpSubShader(pass)]);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        };
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.ForEnvironment(null, env), isPassCompatible: static _ => true);
        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));

        Assert.Contains("PROBE_VOLUMES_OFF", draw.Pass.Keywords);
        Assert.Contains("SHADOW_MEDIUM", draw.Pass.Keywords);
        Assert.True(scene.Textures.ContainsKey("_Env2DTextures"));

        byte[] packed = ShaderPreviewService.BindConstants(
            scene, draw, cb, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            size: 256, captures: new HashSet<string>(), time: 0f, deltaTime: 0f,
            lighting: null, cameraTextures: null, motion: null, billboardTransform: null, unusedVertexParameter: null);
        Assert.Equal(NumericsMatrix4x4.Identity, MemoryMarshal.Read<NumericsMatrix4x4>(packed.AsSpan(0)));
        Assert.Equal(new NumericsVector4(1f, 1f, 0f, 0f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(3072)));
    }

    [Fact]
    public void Hdrp17Contracts_ResolveSplitShadowKeywordsRenderingLayersUniformsTexturesAndBuffers()
    {
        var globalCb = new ShaderPreviewBuffer(
            "ShaderVariablesGlobal",
            Slot: 0,
            Size: 336,
            [
                new("_NonJitteredInvViewProjMatrix", 0, 4, 4, true, 1, 0),
                new("_InvProjParams", 0, 1, 4, false, 1, 64),
                new("_PlanetCenterRadius", 0, 1, 4, false, 1, 80),
                new("_PlanetUpAltitude", 0, 1, 4, false, 1, 96),
                new("_BoundsSS", 0, 1, 4, false, 1, 112),
                new("_UpDirectionX", 0, 1, 1, false, 1, 128),
                new("_UpDirectionY", 0, 1, 1, false, 1, 132),
                new("_UnderWaterSurfaceIndex", 1, 1, 1, false, 1, 136),
                new("_PreRefractionPass", 1, 1, 1, false, 1, 140),
                new("_SpecularFade", 1, 1, 1, false, 1, 144),
                new("_EnableRenderingLayers", 5, 1, 1, false, 1, 148),
                new("_WorldDirectionalLightCount", 5, 1, 1, false, 1, 152),
                new("_VolumetricCloudsFallBackValue", 0, 1, 1, false, 1, 156),
                new("_VolumetricCloudsShadowScale", 0, 1, 2, false, 1, 160),
                new("_VolumetricCloudsShadowOriginToggle", 0, 1, 4, false, 1, 176),
                new("_EnableWater", 1, 1, 1, false, 1, 192),
                new("_EnableComputeThickness", 5, 1, 1, false, 1, 196),
                new("_BufferStride", 0, 1, 1, false, 1, 200),
                new("_CustomOutputForCustomPass", 1, 1, 1, false, 1, 204),
                new("_RayTracingCheckerIndex", 5, 1, 1, false, 1, 208),
                new("_GroundAlbedo_PlanetRadius", 0, 1, 4, false, 1, 224),
                new("_OzoneScaleOffset", 0, 1, 2, false, 1, 240),
                new("_OzoneLayerStart", 0, 1, 1, false, 1, 248),
                new("_OzoneLayerEnd", 0, 1, 1, false, 1, 252),
                new("_OzoneSeaLevelExtinction", 0, 1, 4, false, 1, 256),
                new("_CelestialLightCount", 5, 1, 1, false, 1, 272),
                new("_CelestialBodyCount", 5, 1, 1, false, 1, 276),
                new("_CelestialLightExposure", 0, 1, 1, false, 1, 280),
                new("_VolumetricCloudsBottomAltitude", 0, 1, 1, false, 1, 284),
                new("_WorldPunctualLightCount", 5, 1, 1, false, 1, 288),
                new("_WorldAreaLightCount", 5, 1, 1, false, 1, 292),
                new("_WorldEnvLightCount", 5, 1, 1, false, 1, 296),
                new("_ColorPyramidUvScaleAndLimitCurrentFrame", 0, 1, 4, false, 1, 304)
            ]);

        var hdrp17ForwardPs = new ShaderPreviewStage(
            [0x44, 0x58, 0x42, 0x43],
            [globalCb],
            [
                new("_AtmosphericScatteringLUT", Slot: 15, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture3D),
                new("_StencilTexture", Slot: 16, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray),
                new("_RefractiveDepthBuffer", Slot: 17, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray),
                new("_WaterGBufferTexture3", Slot: 20, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray),
                new("_VolumetricCloudsShadowsTexture", Slot: 9, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
            ]);

        var forward17 = new SyntheticPassDef(
            "Forward",
            "Forward",
            [([], MinimalStage)],
            [
                (["DECALS_4RT", "DIRECTIONAL_SHADOW_MEDIUM", "PUNCTUAL_SHADOW_MEDIUM", "AREA_SHADOW_MEDIUM", "SCREEN_SPACE_SHADOWS_OFF", "USE_CLUSTERED_LIGHTLIST"], hdrp17ForwardPs)
            ]);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var forwardReader = new SyntheticShaderPreviewReader("Synthetic/Hdrp17Forward", [CreateHdrpSubShader(forward17)]);
        var forwardScene = ShaderPreviewService.PrepareFromReader(forwardReader, sceneOptions: options, isPassCompatible: static _ => true);
        var forwardDraw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(forwardScene.Operations));

        Assert.Contains("DIRECTIONAL_SHADOW_MEDIUM", forwardDraw.Pass.Keywords);
        Assert.Contains("PUNCTUAL_SHADOW_MEDIUM", forwardDraw.Pass.Keywords);
        Assert.Contains("AREA_SHADOW_MEDIUM", forwardDraw.Pass.Keywords);
        Assert.DoesNotContain("PROBE_VOLUMES_OFF", forwardDraw.Pass.Keywords);

        Assert.True(forwardScene.Textures.ContainsKey("_AtmosphericScatteringLUT"));
        Assert.True(forwardScene.Textures.ContainsKey("_StencilTexture"));
        Assert.True(forwardScene.Textures.ContainsKey("_RefractiveDepthBuffer"));
        Assert.True(forwardScene.Textures.ContainsKey("_WaterGBufferTexture3"));
        Assert.True(forwardScene.Textures.ContainsKey("_VolumetricCloudsShadowsTexture"));

        Assert.NotNull(forwardScene.StructuredBuffers);
        Assert.Equal(16, forwardScene.StructuredBuffers!["_AmbientProbeData"].Stride);
        Assert.Equal(4, forwardScene.StructuredBuffers["_WaterCameraHeightBuffer"].Stride);
        Assert.Equal(4, forwardScene.StructuredBuffers["_WaterLine"].Stride);
        Assert.Equal(112, forwardScene.StructuredBuffers["_WaterSurfaceProfiles"].Stride);
        Assert.Equal(12, forwardScene.StructuredBuffers["_SkyPrecomputedDirections"].Stride);
        Assert.Equal(4, forwardScene.StructuredBuffers["_AntiLeakData"].Stride);
        Assert.Equal(4, forwardScene.StructuredBuffers["_APVResIndex"].Stride);
        Assert.Equal(12, forwardScene.StructuredBuffers["_APVResCellIndices"].Stride);

        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        byte[] packed = ShaderPreviewService.BindConstants(
            forwardScene, forwardDraw, globalCb, NumericsMatrix4x4.Identity, proj, NumericsVector3.Zero,
            size: 256, captures: new HashSet<string>(), time: 0f, deltaTime: 0f,
            lighting: null, cameraTextures: null, motion: null, billboardTransform: null, unusedVertexParameter: null);

        Assert.Equal(new NumericsVector4(0f, -6378100f, 0f, 6378100f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(80)));
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 0f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(96)));
        Assert.Equal(new NumericsVector4(0f, 0f, -1f, 1f), MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(112)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(132)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(136)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(148)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(156)));
        Assert.Equal(NumericsVector4.Zero, MemoryMarshal.Read<NumericsVector4>(packed.AsSpan(176)));

        // HDRP 17 GBuffer RENDERING_LAYERS + DepthOnly WRITE_DECAL_BUFFER_AND_RENDERING_LAYER
        var gbuffer17 = new SyntheticPassDef(
            "GBuffer",
            "GBuffer",
            [([], MinimalStage)],
            [(["DECALS_4RT", "RENDERING_LAYERS"], MinimalStage)]);
        var depth17 = new SyntheticPassDef(
            "DepthOnly",
            "DepthOnly",
            [([], MinimalStage)],
            [
                ([], MinimalStage),
                (["WRITE_DECAL_BUFFER_AND_RENDERING_LAYER"], MinimalStage)
            ]);
        var gbufferReader = new SyntheticShaderPreviewReader("Synthetic/Hdrp17GBuffer", [CreateHdrpSubShader(gbuffer17, depth17)]);
        var gbufferScene = ShaderPreviewService.PrepareFromReader(gbufferReader, sceneOptions: options, isPassCompatible: static _ => true);
        var gbufferDraw = gbufferScene.Operations.OfType<ShaderPreviewDraw>().First();
        Assert.Contains("RENDERING_LAYERS", gbufferDraw.Pass.Keywords);
        Assert.NotNull(gbufferScene.HdrpDecalBufferDepthDraw);
        Assert.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER", gbufferScene.HdrpDecalBufferDepthDraw!.Pass.Keywords);
    }

    [Fact]
    public void Hdrp17PostProcessOperations_AdaptsStructuredBufferStridesPastCustomDataBlock()
    {
        byte[] psDxbc = BuildMinimalStructuredBufferDxbc(
            includeLeadingCustomData: true,
            (Slot: 4, Stride: HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17),
            (Slot: 28, Stride: HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17),
            (Slot: 29, Stride: HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14));

        var ps = new ShaderPreviewStage(psDxbc, [], [])
        {
            StructuredBuffers =
            [
                new("_DirectionalLightDatas", Slot: 4),
                new("_HDShadowDatas", Slot: 28),
                new("_HDDirectionalShadowData", Slot: 29)
            ]
        };
        var forward17 = new SyntheticPassDef(
            "Forward",
            "Forward",
            [([], MinimalStage)],
            [(["DECALS_4RT", "DIRECTIONAL_SHADOW_MEDIUM", "PUNCTUAL_SHADOW_MEDIUM", "USE_CLUSTERED_LIGHTLIST"], ps)]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/Hdrp17StrideAdapt", [CreateHdrpSubShader(forward17)]);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: true, DecalBufferCount: 4)
        };
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new NumericsVector3(0f, 1f, 0f)), new NumericsVector3(3f, 2f, 1f));
        var scene = ShaderPreviewService.PrepareFromReader(
            reader, lights: [light], sceneOptions: Scene3DShaderPrepareOptions.ForEnvironment(null, env), isPassCompatible: static _ => true);

        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));
        Assert.NotNull(draw.StructuredBuffers);
        Assert.Equal(176, draw.StructuredBuffers!["_DirectionalLightDatas"].Stride);
        Assert.Equal(176, draw.StructuredBuffers["_DirectionalLightDatas"].Data.Length);
        Assert.Equal(new NumericsVector3(3f, 2f, 1f), MemoryMarshal.Read<NumericsVector3>(draw.StructuredBuffers["_DirectionalLightDatas"].Data.AsSpan(80)));
        Assert.Equal(240, draw.StructuredBuffers["_HDShadowDatas"].Stride);
        Assert.Equal(104, draw.StructuredBuffers["_HDDirectionalShadowData"].Stride);
    }

    private static byte[] BuildMinimalStructuredBufferDxbc(bool includeLeadingCustomData, params (int Slot, int Stride)[] buffers)
    {
        var words = new List<uint>
        {
            0x00000050u, // ps_5_0
            0u           // placeholder for dword count
        };
        if (includeLeadingCustomData)
        {
            // Opcode 53 (CustomData: ImmediateConstantBuffer) with 6 total dwords: [opcode53, length=6, 4 data dwords]
            words.Add(53u | (3u << 11));
            words.Add(6u);
            words.Add(0x3F800000u);
            words.Add(0u);
            words.Add(0u);
            words.Add(0u);
        }
        foreach (var (slot, stride) in buffers)
        {
            // DclResourceStructured (opcode 162, 4 dwords): [opcode|(4<<24), operand(1D immediate t#), slot, stride]
            words.Add(162u | (4u << 24));
            words.Add((7u << 12) | (1u << 20)); // D3D10_SB_OPERAND_TYPE_RESOURCE (7) + 1D immediate index
            words.Add((uint)slot);
            words.Add((uint)stride);
        }
        words[1] = (uint)words.Count;

        int chunkDataBytes = words.Count * 4;
        int totalBytes = 32 + 4 + 8 + chunkDataBytes;
        var dxbc = new byte[totalBytes];
        "DXBC"u8.CopyTo(dxbc.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24), (uint)totalBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32), 36u);
        "SHEX"u8.CopyTo(dxbc.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(40), (uint)chunkDataBytes);
        for (int i = 0; i < words.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(44 + i * 4), words[i]);
        }
        return dxbc;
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
