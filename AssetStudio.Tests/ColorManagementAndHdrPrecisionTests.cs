#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class ColorManagementAndHdrPrecisionTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void DataTextureSlots_ClassifyLinearDataVersusColorSlots()
    {
        string[] dataSlots =
        [
            "_BumpMap", "_NormalMap", "_DetailNormalMap", "_Normal0", "_Normal7", "TerrainNormalMap",
            "_ParallaxMap", "_HeightMap", "_DisplacementMap",
            "_MetallicGlossMap", "_MetallicMap",
            "_RoughnessMap", "_SmoothnessMap", "_GlossMap",
            "_MaskMap", "_DetailMask", "_CoatMaskMap", "_Mask3", "_Control0",
            "_OcclusionMap", "_AO", "_AOMap", "_AmbientOcclusion",
            "unity_LightmapInd", "_DirLightmap", "_DirLightmapTexture",
            "unity_ShadowMask", "_ShadowMask", "_ShadowMaskTexture",
            "_CameraDepthTexture", "_DepthTexture",
            "_Lut", "_Lut2D", "_Lut3D", "_InternalLut", "_UserLut", "_DFG", "_BRDF", "Custom_LutTexture"
        ];
        foreach (string slot in dataSlots)
        {
            Assert.True(ShaderTextureDecoder.IsDataTextureSlot(slot), $"Expected '{slot}' to be classified as a data texture slot.");
        }

        string?[] colorSlots =
        [
            "_BaseMap", "_MainTex", "_Albedo", "_EmissionMap", "_SpecGlossMap",
            "unity_Lightmap", "unity_DynamicLightmap", "_ColorMap",
            "", "   ", null
        ];
        foreach (string? slot in colorSlots)
        {
            Assert.False(ShaderTextureDecoder.IsDataTextureSlot(slot), $"Expected '{slot ?? "<null>"}' to be classified as a color texture slot.");
        }
    }

    [Fact]
    public void SrgbAuthoredTexture_DefaultsLinearAndHonorsArrayAndVolumeGraphicsFormat()
    {
        var tex2DLinear = CreateSyntheticTexture2D(2, 2, TextureFormat.RGBA32, new byte[16], colorSpace: 0);
        var tex2DSrgb = CreateSyntheticTexture2D(2, 2, TextureFormat.RGBA32, new byte[16], colorSpace: 1);
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(tex2DLinear));
        Assert.True(ShaderTextureDecoder.IsSrgbAuthoredTexture(tex2DSrgb));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(tex2DSrgb, effectiveLinear: false));
        Assert.True(ShaderTextureDecoder.ComputeExpectedTextureSrgb(tex2DSrgb, effectiveLinear: true));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(tex2DLinear, effectiveLinear: true));

        var cubeLinear = CreateSyntheticCubemap(tex2DLinear);
        var cubeSrgb = CreateSyntheticCubemap(tex2DSrgb);
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(cubeLinear));
        Assert.True(ShaderTextureDecoder.IsSrgbAuthoredTexture(cubeSrgb));

        var arrayDefaultLinear = CreateSyntheticTexture2DArray(2, 2, 1, 1, TextureFormat.RGBA32, graphicsFormat: 0, colorSpace: 0, new byte[16]);
        var arrayGfxSrgb = CreateSyntheticTexture2DArray(2, 2, 1, 1, TextureFormat.RGBA32, graphicsFormat: 4, colorSpace: 0, new byte[16]);
        var arrayGfxUnorm = CreateSyntheticTexture2DArray(2, 2, 1, 1, TextureFormat.RGBA32, graphicsFormat: 8, colorSpace: 1, new byte[16]);
        var arrayGfxSnorm = CreateSyntheticTexture2DArray(2, 2, 1, 1, TextureFormat.RGBA32, graphicsFormat: 12, colorSpace: 1, new byte[16]);
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(arrayDefaultLinear));
        Assert.True(ShaderTextureDecoder.IsSrgbAuthoredTexture(arrayGfxSrgb));
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(arrayGfxUnorm));
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(arrayGfxSnorm));
        Assert.True(ShaderTextureDecoder.ComputeExpectedTextureSrgb(arrayGfxSrgb, effectiveLinear: true));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(arrayGfxUnorm, effectiveLinear: true));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(arrayGfxSnorm, effectiveLinear: true));

        var volDefaultLinear = CreateSyntheticTexture3D(2, 2, 2, 1, TextureFormat.RGBA32, graphicsFormat: 0, colorSpace: 0, new byte[32]);
        var volGfxSrgb = CreateSyntheticTexture3D(2, 2, 2, 1, TextureFormat.RGBA32, graphicsFormat: 4, colorSpace: 0, new byte[32]);
        var volGfxUnorm = CreateSyntheticTexture3D(2, 2, 2, 1, TextureFormat.RGBA32, graphicsFormat: 8, colorSpace: 1, new byte[32]);
        var volGfxSnorm = CreateSyntheticTexture3D(2, 2, 2, 1, TextureFormat.RGBA32, graphicsFormat: 12, colorSpace: 1, new byte[32]);
        var volGfxHalf = CreateSyntheticTexture3D(2, 2, 2, 1, TextureFormat.RGBAHalf, graphicsFormat: 48, colorSpace: 1, new byte[64]);
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(volDefaultLinear));
        Assert.True(ShaderTextureDecoder.IsSrgbAuthoredTexture(volGfxSrgb));
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(volGfxUnorm));
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(volGfxSnorm));
        Assert.False(ShaderTextureDecoder.IsSrgbAuthoredTexture(volGfxHalf));
        Assert.True(ShaderTextureDecoder.ComputeExpectedTextureSrgb(volGfxSrgb, effectiveLinear: true));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(volGfxUnorm, effectiveLinear: true));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(volGfxSnorm, effectiveLinear: true));
        Assert.False(ShaderTextureDecoder.ComputeExpectedTextureSrgb(volGfxHalf, effectiveLinear: true));

        var cache = new ShaderPreviewSceneCache();
        Assert.False(cache.GetOrAddTexture(tex2DLinear, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true).Srgb);
        Assert.True(cache.GetOrAddTexture(tex2DSrgb, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true).Srgb);
        Assert.False(cache.GetOrAddTexture(tex2DSrgb, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false).Srgb);
        Assert.True(cache.GetOrAddTexture(arrayGfxSrgb, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true).Srgb);
        Assert.False(cache.GetOrAddTexture(arrayGfxUnorm, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true).Srgb);
        Assert.False(cache.GetOrAddTexture(arrayGfxSnorm, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true).Srgb);
        Assert.True(cache.GetOrAddTexture(volGfxSrgb, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true).Srgb);
        Assert.False(cache.GetOrAddTexture(volGfxUnorm, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true).Srgb);
        Assert.False(cache.GetOrAddTexture(volGfxSnorm, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true).Srgb);
    }

    [Fact]
    public void TextureMetadataFields_RoundTripThroughBinaryDeserialization()
    {
        const int width = 2;
        const int height = 2;
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i * 13);
        }

        byte[] payload = EncodeUnity2022Texture2D(
            name: "HdrMetadataTex",
            forcedFallbackFormat: 4,
            downscaleFallback: true,
            isAlphaChannelOptional: false,
            width: width,
            height: height,
            format: TextureFormat.RGBA32,
            mipCount: 1,
            lightmapFormat: 8,
            colorSpace: 1,
            imageData: pixels);

        byte[] fileBytes = SyntheticSerializedFile.BuildStrippedNativeObjects(
            (int)ClassIDType.Texture2D,
            new byte[16],
            [(PathId: 42L, Data: payload)],
            out _);

        string tempPath = Path.Combine(Path.GetTempPath(), $"assetstudio-tex-meta-{Guid.NewGuid():N}.assets");
        try
        {
            File.WriteAllBytes(tempPath, fileBytes);
            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles([tempPath]);
            var sf = Assert.Single(manager.assetsFileList);
            var tex = Assert.IsType<Texture2D>(sf.ObjectsDic[42L]);

            Assert.Equal("HdrMetadataTex", tex.m_Name);
            Assert.Equal(4, tex.m_ForcedFallbackFormat);
            Assert.True(tex.m_DownscaleFallback);
            Assert.Equal(width, tex.m_Width);
            Assert.Equal(height, tex.m_Height);
            Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);
            Assert.Equal(8, tex.m_LightmapFormat);
            Assert.Equal(1, tex.m_ColorSpace);
            Assert.Equal(pixels, tex.image_data.GetData());
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void ColorSpacePropagation_UpdatesKeywordsShadowColorLightmapParamsAndConstants()
    {
        var gammaSettings = (PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(PlayerSettings));
        gammaSettings.m_ActiveColorSpace = 0;
        var linearSettings = (PlayerSettings)RuntimeHelpers.GetUninitializedObject(typeof(PlayerSettings));
        linearSettings.m_ActiveColorSpace = 1;
        Assert.Equal("Gamma", gammaSettings.ActiveColorSpaceName);
        Assert.Equal("Linear", linearSettings.ActiveColorSpaceName);

        var envGamma = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor
            {
                Family = RenderPipelineFamily.BuiltIn,
                ColorSpace = gammaSettings.ActiveColorSpaceName
            }
        };
        var envLinear = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor
            {
                Family = RenderPipelineFamily.BuiltIn,
                ColorSpace = linearSettings.ActiveColorSpaceName
            }
        };
        var optsGamma = Scene3DShaderPrepareOptions.ForEnvironment(null, envGamma);
        var optsLinear = Scene3DShaderPrepareOptions.ForEnvironment(null, envLinear);
        Assert.Equal(false, optsGamma?.ProjectLinearColorSpace);
        Assert.Equal(true, optsLinear?.ProjectLinearColorSpace);

        var builtInReader = new StubShaderPreviewReader("Standard", new Dictionary<string, string>());
        var builtInSub = new ShaderPreviewSubShader(new Dictionary<string, string>(), "", []);
        var urpReader = new StubShaderPreviewReader("Universal Render Pipeline/Lit", new Dictionary<string, string> { ["RenderPipeline"] = "UniversalPipeline" });
        var urpSub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "UniversalPipeline" }, "", []);
        var emptyValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var emptySlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);

        var builtInGammaKw = new HashSet<string>(StringComparer.Ordinal);
        var builtInLinearKw = new HashSet<string>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(builtInReader, builtInSub, null, builtInGammaKw, emptyValues, emptySlots, linearColorSpace: false);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(builtInReader, builtInSub, null, builtInLinearKw, emptyValues, emptySlots, linearColorSpace: true);
        Assert.Contains("UNITY_COLORSPACE_GAMMA", builtInGammaKw);
        Assert.DoesNotContain("UNITY_COLORSPACE_GAMMA", builtInLinearKw);

        var urpGammaKw = new HashSet<string>(StringComparer.Ordinal);
        var urpLinearKw = new HashSet<string>(StringComparer.Ordinal);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(urpReader, urpSub, null, urpGammaKw, emptyValues, emptySlots, linearColorSpace: false);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(urpReader, urpSub, null, urpLinearKw, emptyValues, emptySlots, linearColorSpace: true);
        Assert.Contains("UNITY_COLORSPACE_GAMMA", urpGammaKw);
        Assert.DoesNotContain("UNITY_COLORSPACE_GAMMA", urpLinearKw);

        AssertVec4Near(new NumericsVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBAHalf, 8, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new NumericsVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.BC6H, 0, linearColorSpace: false), 1e-5f);
        AssertVec4Near(new NumericsVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBAFloat, 0, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new NumericsVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGB9e5Float, 0, linearColorSpace: false), 1e-5f);
        AssertVec4Near(new NumericsVector4(4.5947938f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, 1, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new NumericsVector4(2f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, 1, linearColorSpace: false), 1e-5f);
        AssertVec4Near(new NumericsVector4(34.493242f, 2.2f, 0f, 1f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, 2, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new NumericsVector4(5f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, 2, linearColorSpace: false), 1e-5f);
        AssertVec4Near(new NumericsVector4(34.493242f, 2.2f, 0f, 1f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, 5, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new NumericsVector4(5f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, 9, linearColorSpace: false), 1e-5f);

        var prepBuiltInGamma = new ShaderPreparationContext(null, builtInReader, null, static (_, _) => { }, static _ => null, CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), optsGamma, false, null, null, false, false);
        RenderPipelineIdentificationStage.Execute(prepBuiltInGamma);
        Assert.False(prepBuiltInGamma.LinearColorSpace);

        var prepBuiltInLinear = new ShaderPreparationContext(null, builtInReader, null, static (_, _) => { }, static _ => null, CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), optsLinear, false, null, null, false, false);
        RenderPipelineIdentificationStage.Execute(prepBuiltInLinear);
        Assert.True(prepBuiltInLinear.LinearColorSpace);

        var prepUrpGamma = new ShaderPreparationContext(null, urpReader, null, static (_, _) => { }, static _ => null, CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), new Scene3DShaderPrepareOptions { ProjectLinearColorSpace = false }, false, null, null, false, false);
        RenderPipelineIdentificationStage.Execute(prepUrpGamma);
        Assert.False(prepUrpGamma.LinearColorSpace);

        var prepSkyboxInGammaProject = new ShaderPreparationContext(null, urpReader, null, static (_, _) => { }, static _ => null, CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), new Scene3DShaderPrepareOptions { ProjectLinearColorSpace = false }, forceLinearSkybox: true, null, null, false, false);
        RenderPipelineIdentificationStage.Execute(prepSkyboxInGammaProject);
        Assert.True(prepSkyboxInGammaProject.LinearColorSpace);

        var flatShEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = new NumericsVector3(0.5f, 0.5f, 0.5f),
            AmbientEquatorColor = new NumericsVector3(0.5f, 0.5f, 0.5f),
            AmbientGroundColor = new NumericsVector3(0.5f, 0.5f, 0.5f),
            AmbientIntensity = 1f
        };
        var defaultMainLight = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);
        var shLinear = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(flatShEnv, new NumericsVector3(0.5f, 0.5f, 0.5f), defaultMainLight, useSceneEnvironment: true);
        Assert.InRange(shLinear.ShAr.W, 0.18f, 0.25f);

        Assert.False(AssetStudio.Avalonia.Services.Scene3D.Scene3DEnvironmentCoordinator.ResolveEffectiveLinearColorSpace(
            new Scene3DEnvironmentInfo { ActiveRenderPipeline = "Built-in", PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Unknown" } }));
        Assert.True(AssetStudio.Avalonia.Services.Scene3D.Scene3DEnvironmentCoordinator.ResolveEffectiveLinearColorSpace(
            new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal, PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp, ColorSpace = "Unknown" } }));
        Assert.False(AssetStudio.Avalonia.Services.Scene3D.Scene3DEnvironmentCoordinator.ResolveEffectiveLinearColorSpace(
            new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal, PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp, ColorSpace = "Gamma" } }));
        Assert.True(AssetStudio.Avalonia.Services.Scene3D.Scene3DEnvironmentCoordinator.ResolveEffectiveLinearColorSpace(
            new Scene3DEnvironmentInfo { ActiveRenderPipeline = "Built-in", PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" } }));

        var builtInSceneGamma = CreateEmptyPreviewScene(RenderPipelineKind.BuiltIn, universalPipeline: false, linearColorSpace: null);
        var builtInSceneLinear = CreateEmptyPreviewScene(RenderPipelineKind.BuiltIn, universalPipeline: false, linearColorSpace: true);
        var urpSceneDefault = CreateEmptyPreviewScene(RenderPipelineKind.Urp, universalPipeline: false, linearColorSpace: null);
        var urpSceneFlagDefault = CreateEmptyPreviewScene(RenderPipelineKind.BuiltIn, universalPipeline: true, linearColorSpace: null);
        var urpSceneGamma = CreateEmptyPreviewScene(RenderPipelineKind.Urp, universalPipeline: true, linearColorSpace: false);
        var hdrpSceneDefault = CreateEmptyPreviewScene(RenderPipelineKind.Hdrp, universalPipeline: false, linearColorSpace: null);
        Assert.False(builtInSceneGamma.LinearColorSpace);
        Assert.True(builtInSceneLinear.LinearColorSpace);
        Assert.True(urpSceneDefault.LinearColorSpace);
        Assert.True(urpSceneFlagDefault.LinearColorSpace);
        Assert.False(urpSceneGamma.LinearColorSpace);
        Assert.True(hdrpSceneDefault.LinearColorSpace);

        var dummyPass = new LegacyShaderPreviewPass("S", "P", "ForwardBase", [], new ShaderPreviewState(), new ShaderPreviewStage([], [], []), new ShaderPreviewStage([], [], []));
        var dummyDraw = new ShaderPreviewDraw(dummyPass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
        var dummyBuffer = new ShaderPreviewBuffer("B", 0, 16, []);

        var ctxGamma = new PipelineUniformContext(builtInSceneGamma, dummyDraw, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero, 64, 0f, 0f, null, null, null);
        var ctxLinear = new PipelineUniformContext(builtInSceneLinear, dummyDraw, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero, 64, 0f, 0f, null, null, null);
        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("unity_ShadowColor", 1, 0, ctxGamma, out var shadowGamma));
        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("unity_ShadowColor", 1, 0, ctxLinear, out var shadowLinear));
        AssertVec4Near(new NumericsVector4(0.42f, 0.478f, 0.627f, 1f), shadowGamma, 1e-5f);
        AssertVec4Near(new NumericsVector4(
            SoftUniformDefaults.SrgbToLinear(0.42f),
            SoftUniformDefaults.SrgbToLinear(0.478f),
            SoftUniformDefaults.SrgbToLinear(0.627f),
            1f), shadowLinear, 1e-5f);
        Assert.True(shadowLinear.X < shadowGamma.X && shadowLinear.Y < shadowGamma.Y && shadowLinear.Z < shadowGamma.Z);

        var resolverGamma = new DrawConstantResolver(
            builtInSceneGamma, dummyDraw, dummyBuffer, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            64, 64, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, BuiltInRenderPipelineProvider.Instance, allowSoft: false);
        var resolverLinear = new DrawConstantResolver(
            builtInSceneLinear, dummyDraw, dummyBuffer, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            64, 64, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, BuiltInRenderPipelineProvider.Instance, allowSoft: false);

        string[] colorSpaceUniforms =
        [
            "unity_ColorSpaceLuminance",
            "unity_ColorSpaceDielectricSpec",
            "unity_ColorSpaceDouble",
            "unity_ColorSpaceGrey"
        ];
        foreach (string uniform in colorSpaceUniforms)
        {
            var g = resolverGamma.ResolveVector(uniform, 1, 0);
            var l = resolverLinear.ResolveVector(uniform, 1, 0);
            Assert.NotEqual(g, l);
        }
        AssertVec4Near(new NumericsVector4(0.04f, 0.04f, 0.04f, 0.96f), resolverLinear.ResolveVector("unity_ColorSpaceDielectricSpec", 1, 0), 1e-5f);
        AssertVec4Near(new NumericsVector4(0.2209163f, 0.2209163f, 0.2209163f, 0.7790837f), resolverGamma.ResolveVector("unity_ColorSpaceDielectricSpec", 1, 0), 1e-5f);
        AssertVec4Near(new NumericsVector4(4.5947938f, 4.5947938f, 4.5947938f, 2f), resolverLinear.ResolveVector("unity_ColorSpaceDouble", 1, 0), 1e-5f);
        AssertVec4Near(new NumericsVector4(2f), resolverGamma.ResolveVector("unity_ColorSpaceDouble", 1, 0), 1e-5f);
        AssertVec4Near(new NumericsVector4(0.214041144f, 0.214041144f, 0.214041144f, 0.5f), resolverLinear.ResolveVector("unity_ColorSpaceGrey", 1, 0), 1e-5f);
        AssertVec4Near(new NumericsVector4(0.5f, 0.5f, 0.5f, 0.5f), resolverGamma.ResolveVector("unity_ColorSpaceGrey", 1, 0), 1e-5f);

        var resolverUrpGamma = new DrawConstantResolver(
            urpSceneGamma, dummyDraw, dummyBuffer, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            64, 64, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, UrpRenderPipelineProvider.Instance, allowSoft: false);
        AssertVec4Near(new NumericsVector4(0.2209163f, 0.2209163f, 0.2209163f, 0.7790837f), resolverUrpGamma.ResolveVector("unity_ColorSpaceDielectricSpec", 1, 0), 1e-5f);

        var urpSceneLinear = CreateEmptyPreviewScene(RenderPipelineKind.Urp, universalPipeline: true, linearColorSpace: true);
        var resolverUrpNoProviderGamma = new DrawConstantResolver(
            urpSceneGamma, dummyDraw, dummyBuffer, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            64, 64, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, null, allowSoft: false);
        var resolverUrpNoProviderLinear = new DrawConstantResolver(
            urpSceneLinear, dummyDraw, dummyBuffer, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            64, 64, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, null, allowSoft: false);
        // unity_SH* stays strictly linear even for Gamma scenes; _GlossyEnvironmentColor / unity_IndirectSpecColor follow active color space.
        AssertVec4Near(resolverUrpNoProviderLinear.ResolveVector("unity_SHAr", 1, 0), resolverUrpNoProviderGamma.ResolveVector("unity_SHAr", 1, 0), 1e-5f);
        AssertVec4Near(resolverUrpNoProviderLinear.ResolveVector("unity_SHAg", 1, 0), resolverUrpNoProviderGamma.ResolveVector("unity_SHAg", 1, 0), 1e-5f);
        AssertVec4Near(resolverUrpNoProviderLinear.ResolveVector("unity_SHAb", 1, 0), resolverUrpNoProviderGamma.ResolveVector("unity_SHAb", 1, 0), 1e-5f);
        Assert.True(resolverUrpNoProviderGamma.ResolveVector("_GlossyEnvironmentColor", 1, 0).X > resolverUrpNoProviderLinear.ResolveVector("_GlossyEnvironmentColor", 1, 0).X + 0.1f);
        Assert.True(resolverUrpGamma.ResolveVector("_GlossyEnvironmentColor", 1, 0).X > urpSceneGamma.AmbientLinear.X + 0.1f);
        Assert.True(resolverGamma.ResolveVector("unity_IndirectSpecColor", 1, 0).X > resolverLinear.ResolveVector("unity_IndirectSpecColor", 1, 0).X + 0.1f);
    }

    [Fact]
    public void PiecewiseSrgbTransfer_RoundTripsUnitIntervalAndPreservesHdrMonotonically()
    {
        float[] unitSamples = [0f, 0.0005f, 0.0031308f, 0.01f, 0.05f, 0.18f, 0.214041144f, 0.5f, 0.75f, 0.99f, 1f];
        foreach (float lin in unitSamples)
        {
            float srgb = ShaderPreviewRenderer.LinearToSrgbChannel(lin);
            float srgbExt = ShaderPreviewRenderer.LinearToSrgbExtendedChannel(lin);
            Assert.True(MathF.Abs(srgb - srgbExt) <= 1e-6f);
            Assert.True(MathF.Abs(srgb - SoftUniformDefaults.LinearToSrgb(lin)) <= 1e-6f);

            float back = ShaderPreviewRenderer.SrgbToLinearChannel(srgb);
            float backSoft = SoftUniformDefaults.SrgbToLinear(srgb);
            Assert.True(MathF.Abs(back - lin) <= 1e-5f, $"sRGB round-trip failed for linear={lin}: got {back}.");
            Assert.True(MathF.Abs(backSoft - lin) <= 1e-5f, $"SoftUniformDefaults sRGB round-trip failed for linear={lin}: got {backSoft}.");
        }

        float[] hdrSamples = [1.0f, 1.5f, 2.0f, 4.0f, 8.0f, 20.0f];
        float prevSrgb = 0f;
        float prevBack = 0f;
        foreach (float lin in hdrSamples)
        {
            float srgbExt = ShaderPreviewRenderer.LinearToSrgbExtendedChannel(lin);
            float back = ShaderPreviewRenderer.SrgbToLinearChannel(srgbExt);
            Assert.True(float.IsFinite(srgbExt) && srgbExt > prevSrgb, $"Expected extended sRGB to grow monotonically at {lin} (got {srgbExt}, prev {prevSrgb}).");
            Assert.True(MathF.Abs(back - lin) <= 1e-4f, $"Extended HDR sRGB round-trip failed at {lin}: got {back}.");
            Assert.True(back > prevBack);
            if (lin > 1.0f)
            {
                Assert.True(srgbExt > 1.0f, $"Extended sRGB clamped HDR input {lin} to {srgbExt}.");
            }
            prevSrgb = srgbExt;
            prevBack = back;
        }

        var midGray = MaterialPbrReferenceRenderer.RenderSphere(
            new MaterialPbrSurface
            {
                Workflow = MaterialPbrWorkflow.Unlit,
                IsUnlit = true,
                BaseColor = new NumericsVector4(0.5f, 0.5f, 0.5f, 1f),
                EmissionColor = NumericsVector3.Zero
            },
            size: 32);
        var hdrEmissive = MaterialPbrReferenceRenderer.RenderSphere(
            new MaterialPbrSurface
            {
                Workflow = MaterialPbrWorkflow.Unlit,
                IsUnlit = true,
                BaseColor = new NumericsVector4(0f, 0f, 0f, 1f),
                EmissionColor = new NumericsVector3(4.0f, 2.0f, 0.5f)
            },
            size: 32);
        Assert.InRange(midGray.AverageSphereRgb.X, 0.45f, 0.55f);
        Assert.True(hdrEmissive.AverageSphereRgb.X > hdrEmissive.AverageSphereRgb.Y && hdrEmissive.AverageSphereRgb.Y > hdrEmissive.AverageSphereRgb.Z);
        Assert.True(float.IsFinite(hdrEmissive.AverageSphereLuminance) && hdrEmissive.MaxSphereLuminance > 0.5f);
    }

    [Fact]
    public void HighPrecisionTextureFallbacks_PreserveHdrHalfFloatAndSignedRanges()
    {
        float[] rgFloatVals = [3.5f, -0.75f, 7.25f, 0.25f, 1.5f, 12.0f, 0.0f, -1.25f];
        var rgFloatTex = CreateSyntheticTexture2D(2, 2, TextureFormat.RGFloat, MemoryMarshal.AsBytes(rgFloatVals.AsSpan()).ToArray());
        var rgDecoded = ShaderTextureDecoder.ReadTextureUncached(rgFloatTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, rgDecoded.Format);
        Assert.False(rgDecoded.Srgb);
        var rgOut = MemoryMarshal.Cast<byte, float>(rgDecoded.Pixels.AsSpan());
        Assert.True(MathF.Abs(rgOut[0] - 3.5f) <= 1e-5f);
        Assert.True(MathF.Abs(rgOut[1] - (-0.75f)) <= 1e-5f);
        Assert.True(MathF.Abs(rgOut[4] - 7.25f) <= 1e-5f);
        Assert.True(MathF.Abs(rgOut[9] - 12.0f) <= 1e-5f);

        Half[] rgbaHalfVals = [(Half)4.5f, (Half)(-1.5f), (Half)0.125f, (Half)1.0f];
        var rgbaHalfTex = CreateSyntheticTexture2D(1, 1, TextureFormat.RGBAHalf, MemoryMarshal.AsBytes(rgbaHalfVals.AsSpan()).ToArray());
        var rgbaHalfDecoded = ShaderTextureDecoder.ReadTextureUncached(rgbaHalfTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(PreviewTextureFormat.Rgba16Float, rgbaHalfDecoded.Format);
        Assert.False(rgbaHalfDecoded.Srgb);
        var rgbaHalfOut = MemoryMarshal.Cast<byte, Half>(rgbaHalfDecoded.Pixels.AsSpan());
        Assert.Equal(4.5f, (float)rgbaHalfOut[0], 2);
        Assert.Equal(-1.5f, (float)rgbaHalfOut[1], 2);

        float[] rgbaFloatVals = [12.75f, -2.25f, 0.001f, 1.0f];
        var rgbaFloatTex = CreateSyntheticTexture2D(1, 1, TextureFormat.RGBAFloat, MemoryMarshal.AsBytes(rgbaFloatVals.AsSpan()).ToArray());
        var rgbaFloatDecoded = ShaderTextureDecoder.ReadTextureUncached(rgbaFloatTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, rgbaFloatDecoded.Format);
        Assert.False(rgbaFloatDecoded.Srgb);
        var rgbaFloatOut = MemoryMarshal.Cast<byte, float>(rgbaFloatDecoded.Pixels.AsSpan());
        Assert.Equal(12.75f, rgbaFloatOut[0], 5);
        Assert.Equal(-2.25f, rgbaFloatOut[1], 5);

        ushort[] r16Vals = [0x0101, 0x0180, 0x7FFF, 0x8001];
        var r16Tex = CreateSyntheticTexture2D(2, 2, TextureFormat.R16, MemoryMarshal.AsBytes(r16Vals.AsSpan()).ToArray());
        var r16Decoded = ShaderTextureDecoder.ReadTextureUncached(r16Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(PreviewTextureFormat.R16Unorm, r16Decoded.Format);
        Assert.False(r16Decoded.Srgb);
        var r16Out = MemoryMarshal.Cast<byte, ushort>(r16Decoded.Pixels.AsSpan());
        Assert.Equal(0x0180, r16Out[1]);
        Assert.NotEqual(r16Out[0], r16Out[1]);

        byte[] eacUnormBlock = BuildEac11Block(baseCodeword: 200, multiplier: 1, tableIndex: 0, indexA: 0, indexB: 4);
        byte[] eacR16Out = new byte[4 * 4 * 2];
        ShaderTextureFallbackDecoder.DecodeEacR11ToR16Unorm(eacUnormBlock, 4, 4, eacR16Out);
        var eacR16 = MemoryMarshal.Cast<byte, ushort>(eacR16Out.AsSpan());
        Assert.Contains(eacR16.ToArray(), static v => v % 257 != 0);
        Assert.True(eacR16.ToArray().Distinct().Count() >= 2);

        byte[] eacSnormBlock = BuildEac11Block(baseCodeword: unchecked((byte)(sbyte)(-100)), multiplier: 2, tableIndex: 0, indexA: 0, indexB: 4);
        byte[] eacR16SnormOut = new byte[4 * 4 * 2];
        ShaderTextureFallbackDecoder.DecodeEacR11SnormToR16Float(eacSnormBlock, 4, 4, eacR16SnormOut);
        var eacRSnorm = MemoryMarshal.Cast<byte, Half>(eacR16SnormOut.AsSpan());
        Assert.All(eacRSnorm.ToArray(), static h => Assert.InRange((float)h, -1.0f, 1.0f));
        Assert.Contains(eacRSnorm.ToArray(), static h => (float)h < -0.5f);

        byte[] eacRgUnormBlock = [.. eacUnormBlock, .. BuildEac11Block(baseCodeword: 80, multiplier: 2, tableIndex: 0, indexA: 0, indexB: 4)];
        byte[] eacRgOut = new byte[4 * 4 * 4];
        ShaderTextureFallbackDecoder.DecodeEacRg11ToRg16Float(eacRgUnormBlock, 4, 4, eacRgOut);
        var eacRg = MemoryMarshal.Cast<byte, Half>(eacRgOut.AsSpan());
        Assert.True((float)eacRg[0] > 0.6f && (float)eacRg[1] > 0.1f && (float)eacRg[1] < 0.6f);

        byte[] eacRgSnormBlock = [.. eacSnormBlock, .. BuildEac11Block(baseCodeword: 90, multiplier: 2, tableIndex: 0, indexA: 0, indexB: 4)];
        byte[] eacRgSnormOut = new byte[4 * 4 * 4];
        ShaderTextureFallbackDecoder.DecodeEacRg11SnormToRg16Float(eacRgSnormBlock, 4, 4, eacRgSnormOut);
        var eacRgSnorm = MemoryMarshal.Cast<byte, Half>(eacRgSnormOut.AsSpan());
        Assert.Contains(eacRgSnorm.ToArray(), static h => (float)h < -0.5f);
        Assert.Contains(eacRgSnorm.ToArray(), static h => (float)h > 0.5f);

        byte[] bc6hBlock = BuildBc6hUf16SolidMode11Block(r10: 594, g10: 528, b10: 462);
        byte[] bc6hOut = new byte[4 * 4 * 8];
        ShaderTextureFallbackDecoder.DecodeBc6hToRgba16Float(bc6hBlock, 4, 4, bc6hOut, isSigned: false);
        var bc6hHalves = MemoryMarshal.Cast<byte, Half>(bc6hOut.AsSpan());
        Assert.True((float)bc6hHalves[0] > 6.0f && float.IsFinite((float)bc6hHalves[0]));
        Assert.True((float)bc6hHalves[1] > 1.5f && (float)bc6hHalves[1] < 2.5f);
        Assert.True((float)bc6hHalves[2] > 0.3f && (float)bc6hHalves[2] < 0.7f);

        byte[] astcHdrBlock = BuildAstcHdrVoidExtentBlock((Half)6.0f, (Half)2.5f, (Half)0.75f, (Half)1.0f);
        byte[] astcOut = new byte[4 * 4 * 8];
        ShaderTextureFallbackDecoder.DecodeAstcHdrToRgba16Float(astcHdrBlock, 4, 4, 4, 4, astcOut);
        var astcHalves = MemoryMarshal.Cast<byte, Half>(astcOut.AsSpan());
        Assert.Equal(6.0f, (float)astcHalves[0], 2);
        Assert.Equal(2.5f, (float)astcHalves[1], 2);
        Assert.Equal(0.75f, (float)astcHalves[2], 2);
        Assert.Equal(1.0f, (float)astcHalves[3], 2);

        var astcTex = CreateSyntheticTexture2D(4, 4, TextureFormat.ASTC_HDR_4x4, astcHdrBlock);
        var astcTexDecoded = ShaderTextureDecoder.ReadTextureUncached(astcTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(PreviewTextureFormat.Rgba16Float, astcTexDecoded.Format);
        Assert.False(astcTexDecoded.Srgb);
        Assert.Equal(6.0f, (float)MemoryMarshal.Cast<byte, Half>(astcTexDecoded.Pixels.AsSpan())[0], 2);

        var eacRUnormTex = CreateSyntheticTexture2D(4, 4, TextureFormat.EAC_R, eacUnormBlock);
        Assert.True(ShaderTextureFallbackDecoder.TryReadHighPrecisionFallback(eacRUnormTex, 1, 1, ShaderPreviewTextureDimension.Texture2D, 1, 0, 0, 0, 1, 0f, null, out var eacRUnormDecoded));
        Assert.Equal(PreviewTextureFormat.R16Unorm, eacRUnormDecoded.Format);
        Assert.Contains(MemoryMarshal.Cast<byte, ushort>(eacRUnormDecoded.Pixels.AsSpan()).ToArray(), static v => v % 257 != 0);

        var eacRSnormTex = CreateSyntheticTexture2D(4, 4, TextureFormat.EAC_R_SIGNED, eacSnormBlock);
        Assert.True(ShaderTextureFallbackDecoder.TryReadHighPrecisionFallback(eacRSnormTex, 1, 1, ShaderPreviewTextureDimension.Texture2D, 1, 0, 0, 0, 1, 0f, null, out var eacRSnormDecoded));
        Assert.Equal(PreviewTextureFormat.R16Float, eacRSnormDecoded.Format);
        Assert.Contains(MemoryMarshal.Cast<byte, Half>(eacRSnormDecoded.Pixels.AsSpan()).ToArray(), static h => (float)h < -0.5f);

        var eacRgUnormTex = CreateSyntheticTexture2D(4, 4, TextureFormat.EAC_RG, eacRgUnormBlock);
        Assert.True(ShaderTextureFallbackDecoder.TryReadHighPrecisionFallback(eacRgUnormTex, 1, 1, ShaderPreviewTextureDimension.Texture2D, 1, 0, 0, 0, 1, 0f, null, out var eacRgUnormDecoded));
        Assert.Equal(PreviewTextureFormat.Rg16Float, eacRgUnormDecoded.Format);
        Assert.True((float)MemoryMarshal.Cast<byte, Half>(eacRgUnormDecoded.Pixels.AsSpan())[0] > 0.6f);

        var eacRgSnormTex = CreateSyntheticTexture2D(4, 4, TextureFormat.EAC_RG_SIGNED, eacRgSnormBlock);
        Assert.True(ShaderTextureFallbackDecoder.TryReadHighPrecisionFallback(eacRgSnormTex, 1, 1, ShaderPreviewTextureDimension.Texture2D, 1, 0, 0, 0, 1, 0f, null, out var eacRgSnormDecoded));
        Assert.Equal(PreviewTextureFormat.Rg16Float, eacRgSnormDecoded.Format);
        Assert.Contains(MemoryMarshal.Cast<byte, Half>(eacRgSnormDecoded.Pixels.AsSpan()).ToArray(), static h => (float)h < -0.5f);

        Assert.True(AssetStudio.Avalonia.Services.Scene3D.SceneTextureStreamer.TryDecodeHighPrecisionTexture(eacRUnormTex, out var streamedEacR));
        Assert.Equal(PreviewTextureFormat.R16Unorm, streamedEacR.Format);
        Assert.Contains(MemoryMarshal.Cast<byte, ushort>(streamedEacR.Pixels.AsSpan()).ToArray(), static v => v % 257 != 0);

        Assert.True(AssetStudio.Avalonia.Services.Scene3D.SceneTextureStreamer.TryDecodeHighPrecisionTexture(eacRSnormTex, out var streamedEacRSnorm));
        Assert.Equal(PreviewTextureFormat.R16Float, streamedEacRSnorm.Format);
        Assert.Contains(MemoryMarshal.Cast<byte, Half>(streamedEacRSnorm.Pixels.AsSpan()).ToArray(), static h => (float)h < -0.5f);

        Assert.True(AssetStudio.Avalonia.Services.Scene3D.SceneTextureStreamer.TryDecodeHighPrecisionTexture(eacRgUnormTex, out var streamedEacRg));
        Assert.Equal(PreviewTextureFormat.Rg16Float, streamedEacRg.Format);

        Assert.True(AssetStudio.Avalonia.Services.Scene3D.SceneTextureStreamer.TryDecodeHighPrecisionTexture(eacRgSnormTex, out var streamedEacRgSnorm));
        Assert.Equal(PreviewTextureFormat.Rg16Float, streamedEacRgSnorm.Format);
        Assert.Contains(MemoryMarshal.Cast<byte, Half>(streamedEacRgSnorm.Pixels.AsSpan()).ToArray(), static h => (float)h < -0.5f);

        Assert.True(AssetStudio.Avalonia.Services.Viewport.SceneGlTextureStore.TryConvertHighPrecisionToTopDownFloat(
            streamedEacRSnorm, out Half[]? topDownEacHalves, out float[]? topDownEacFloats));
        Assert.NotNull(topDownEacHalves);
        Assert.Null(topDownEacFloats);
        Assert.Contains(topDownEacHalves!, static h => (float)h < -0.5f);

        Half[] twoRowBottomUp =
        [
            (Half)1.5f, (Half)0.25f, (Half)0.5f, (Half)1.0f,
            (Half)8.0f, (Half)2.0f, (Half)4.0f, (Half)0.5f
        ];
        var twoRowTex = new ShaderPreviewTexture(
            1, 2, 1, PreviewTextureFormat.Rgba16Float, 8, false,
            MemoryMarshal.AsBytes(twoRowBottomUp.AsSpan()).ToArray(), 1, 0, 1, 0f);
        Assert.True(AssetStudio.Avalonia.Services.Viewport.SceneGlTextureStore.TryConvertHighPrecisionToTopDownFloat(
            twoRowTex, out Half[]? flippedHalves, out float[]? flippedFloats));
        Assert.NotNull(flippedHalves);
        Assert.Null(flippedFloats);
        Assert.Equal(8.0f, (float)flippedHalves![0], 3);
        Assert.Equal(1.5f, (float)flippedHalves[4], 3);

        var bc6hUnclampedTex = CreateSyntheticTexture2D(4, 4, TextureFormat.BC6H, bc6hBlock);
        bc6hUnclampedTex.m_TextureSettings = new GLTextureSettings
        {
            m_FilterMode = -1,
            m_WrapMode = -1,
            m_WrapV = 99,
            m_WrapW = -5,
            m_Aniso = -1,
            m_MipBias = float.NaN
        };
        Assert.True(AssetStudio.Avalonia.Services.Scene3D.SceneTextureStreamer.TryDecodeHighPrecisionTexture(bc6hUnclampedTex, out var streamedBc6h));
        Assert.Equal(PreviewTextureFormat.Rgba16Float, streamedBc6h.Format);
        Assert.Equal(8, streamedBc6h.BytesPerBlock);
        Assert.InRange(streamedBc6h.Filter, 0, 2);
        Assert.InRange(streamedBc6h.Wrap, 0, 3);
        Assert.InRange(streamedBc6h.WrapV, 0, 3);
        Assert.InRange(streamedBc6h.WrapW, 0, 3);
        Assert.InRange(streamedBc6h.Anisotropy, 0, 16);
        Assert.True(float.IsFinite(streamedBc6h.MipBias));
        Assert.True((float)MemoryMarshal.Cast<byte, Half>(streamedBc6h.Pixels.AsSpan())[0] > 6.0f);

        var vkNoCaps = new VulkanTextureFormats(CreateVulkanCaps(bc: false, etc2: false, astc: false));
        Assert.Equal(VulkanApi.VK_FORMAT_R16G16B16A16_SFLOAT, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.Bc6hUf16).VkFormat);
        Assert.Equal(CpuUploadTransform.DecodeBc6hToRgba16Float, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.Bc6hUf16).UploadTransform);
        Assert.Equal(VulkanApi.VK_FORMAT_R16_UNORM, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacR11Unorm).VkFormat);
        Assert.Equal(CpuUploadTransform.DecodeEacR11ToR16Unorm, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacR11Unorm).UploadTransform);
        Assert.Equal(VulkanApi.VK_FORMAT_R16_SFLOAT, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacR11Snorm).VkFormat);
        Assert.Equal(CpuUploadTransform.DecodeEacR11SnormToR16Float, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacR11Snorm).UploadTransform);
        Assert.Equal(VulkanApi.VK_FORMAT_R16G16_SFLOAT, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacRg11Unorm).VkFormat);
        Assert.Equal(CpuUploadTransform.DecodeEacRg11ToRg16Float, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacRg11Unorm).UploadTransform);
        Assert.Equal(VulkanApi.VK_FORMAT_R16G16_SFLOAT, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacRg11Snorm).VkFormat);
        Assert.Equal(CpuUploadTransform.DecodeEacRg11SnormToRg16Float, vkNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacRg11Snorm).UploadTransform);

        var glNoCaps = new OpenGlTextureUploader(null!, null!, CreateOpenGlCaps(s3tc: false, rgtc: false, bptc: false, etc2: false, astc: false), null!);
        Assert.Equal(GlDispatchTable.GL_RGBA16F, glNoCaps.ResolveTextureFormat(PreviewTextureFormat.Bc6hUf16, srgb: false, out bool glBc6hCpu).InternalFormat);
        Assert.True(glBc6hCpu);
        Assert.Equal(GlDispatchTable.GL_R16, glNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacR11Unorm, srgb: false, out bool glEacRCpu).InternalFormat);
        Assert.True(glEacRCpu);
        Assert.Equal(GlDispatchTable.GL_R16F, glNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacR11Snorm, srgb: false, out bool glEacRSnormCpu).InternalFormat);
        Assert.True(glEacRSnormCpu);
        Assert.Equal(GlDispatchTable.GL_RG16F, glNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacRg11Unorm, srgb: false, out bool glEacRgCpu).InternalFormat);
        Assert.True(glEacRgCpu);
        Assert.Equal(GlDispatchTable.GL_RG16F, glNoCaps.ResolveTextureFormat(PreviewTextureFormat.EacRg11Snorm, srgb: false, out bool glEacRgSnormCpu).InternalFormat);
        Assert.True(glEacRgSnormCpu);

        Assert.Equal(10, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.Rgba16Float));
        Assert.Equal(2, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.Rgba32Float));
        Assert.Equal(34, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.Rg16Float));
        Assert.Equal(56, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.R16Unorm));
        Assert.Equal(95, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.Bc6hUf16));

        using var device = GraphicsTestProfile.CreateDevice(RequireSceneBackend());
        using var context = device.EnterContextScope();
        var sub8 = new PreviewTextureSubresource(0, eacSnormBlock.Length, eacSnormBlock.Length, eacSnormBlock.Length);
        var sub16 = new PreviewTextureSubresource(0, eacRgSnormBlock.Length, eacRgSnormBlock.Length, eacRgSnormBlock.Length);
        var hEacR = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.EacR11Snorm, PreviewTextureUsage.ShaderResource), eacSnormBlock, [sub8]);
        var hEacRg = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.EacRg11Snorm, PreviewTextureUsage.ShaderResource), eacRgSnormBlock, [sub16]);
        var hBc6h = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Bc6hUf16, PreviewTextureUsage.ShaderResource), bc6hBlock, [sub16]);
        Assert.True(hEacR.IsValid && hEacRg.IsValid && hBc6h.IsValid);
        device.DestroyTexture(hBc6h);
        device.DestroyTexture(hEacRg);
        device.DestroyTexture(hEacR);
    }

    [Fact]
    public void Texture2DArrayAndTexture3D_HighPrecisionFallbacksPreserveMipmapsAndHdrValues()
    {
        float[] arrayFloats =
        [
            // Slice 0 mip 0 (4x4 RGFloat = 32 floats)
            .. Enumerable.Repeat(new[] { 2.5f, 0.5f }, 16).SelectMany(static p => p),
            // Slice 0 mip 1 (2x2 RGFloat = 8 floats)
            .. Enumerable.Repeat(new[] { 4.25f, -0.5f }, 4).SelectMany(static p => p),
            // Slice 1 mip 0 (4x4 RGFloat = 32 floats)
            .. Enumerable.Repeat(new[] { 9.75f, 1.25f }, 16).SelectMany(static p => p),
            // Slice 1 mip 1 (2x2 RGFloat = 8 floats)
            .. Enumerable.Repeat(new[] { 15.5f, -1.0f }, 4).SelectMany(static p => p)
        ];
        var arrayTex = CreateSyntheticTexture2DArray(4, 4, 2, 2, TextureFormat.RGFloat, graphicsFormat: 50, colorSpace: 1, MemoryMarshal.AsBytes(arrayFloats.AsSpan()).ToArray());
        var arrayDecoded = ShaderTextureDecoder.ReadTextureUncached(arrayTex, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, arrayDecoded.Dimension);
        Assert.Equal(2, arrayDecoded.ArraySize);
        Assert.Equal(2, arrayDecoded.MipCount);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, arrayDecoded.Format);
        Assert.False(arrayDecoded.Srgb);
        var arrOut = MemoryMarshal.Cast<byte, float>(arrayDecoded.Pixels.AsSpan());
        Assert.Equal(2.5f, arrOut[0], 5);
        Assert.Equal(4.25f, arrOut[16 * 4], 5);
        Assert.Equal(-0.5f, arrOut[16 * 4 + 1], 5);
        Assert.Equal(9.75f, arrOut[(16 + 4) * 4], 5);
        Assert.Equal(15.5f, arrOut[(16 + 4 + 16) * 4], 5);

        float[] volFloats =
        [
            // Mip 0 slice 0 (4x4 RGFloat)
            .. Enumerable.Repeat(new[] { 3.25f, 0.75f }, 16).SelectMany(static p => p),
            // Mip 0 slice 1 (4x4 RGFloat)
            .. Enumerable.Repeat(new[] { 6.5f, -0.25f }, 16).SelectMany(static p => p),
            // Mip 1 slice 0 (2x2 RGFloat)
            .. Enumerable.Repeat(new[] { 11.75f, 2.5f }, 4).SelectMany(static p => p)
        ];
        var volTex = CreateSyntheticTexture3D(4, 4, 2, 2, TextureFormat.RGFloat, graphicsFormat: 50, colorSpace: 1, MemoryMarshal.AsBytes(volFloats.AsSpan()).ToArray());
        var volDecoded = ShaderTextureDecoder.ReadTextureUncached(volTex, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, volDecoded.Dimension);
        Assert.Equal(2, volDecoded.VolumeDepth);
        Assert.Equal(2, volDecoded.MipCount);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, volDecoded.Format);
        Assert.False(volDecoded.Srgb);
        var volOut = MemoryMarshal.Cast<byte, float>(volDecoded.Pixels.AsSpan());
        Assert.Equal(3.25f, volOut[0], 5);
        Assert.Equal(6.5f, volOut[16 * 4], 5);
        Assert.Equal(-0.25f, volOut[16 * 4 + 1], 5);
        Assert.Equal(11.75f, volOut[32 * 4], 5);
        Assert.Equal(2.5f, volOut[32 * 4 + 1], 5);

        byte[] astcM0S0 = BuildAstcHdrVoidExtentBlock((Half)2.0f, (Half)1.0f, (Half)0.5f, (Half)1.0f);
        byte[] astcM0S1 = BuildAstcHdrVoidExtentBlock((Half)8.0f, (Half)3.0f, (Half)1.5f, (Half)1.0f);
        byte[] astcM1S0 = BuildAstcHdrVoidExtentBlock((Half)14.0f, (Half)4.0f, (Half)2.0f, (Half)1.0f);
        var volAstc = CreateSyntheticTexture3D(4, 4, 2, 2, TextureFormat.ASTC_HDR_4x4, graphicsFormat: 0, colorSpace: 0, [.. astcM0S0, .. astcM0S1, .. astcM1S0]);
        var volAstcDecoded = ShaderTextureDecoder.ReadTextureUncached(volAstc, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true, assetCacheKey: null);
        Assert.Equal(PreviewTextureFormat.Rgba16Float, volAstcDecoded.Format);
        Assert.Equal(2, volAstcDecoded.MipCount);
        var volAstcOut = MemoryMarshal.Cast<byte, Half>(volAstcDecoded.Pixels.AsSpan());
        Assert.Equal(2.0f, (float)volAstcOut[0], 2);
        Assert.Equal(8.0f, (float)volAstcOut[16 * 4], 2);
        Assert.Equal(14.0f, (float)volAstcOut[32 * 4], 2);
    }

    [Fact]
    public void ResolveHdrToRgba8_PreservesHdrAlphaContinuityAndZeroAllocates()
    {
        Half[] opaqueInput =
        [
            (Half)0.5f, (Half)0.5f, (Half)0.5f, (Half)1.0f,
            (Half)2.0f, (Half)2.0f, (Half)2.0f, (Half)1.0f,
            (Half)10.0f, (Half)10.0f, (Half)10.0f, (Half)1.0f,
            Half.NaN, Half.PositiveInfinity, (Half)(-1.0f), (Half)1.0f
        ];
        byte[] opaqueOut = ShaderPreviewRenderer.ResolveHdrToRgba8(opaqueInput, pixelCount: 4, transparent: false);
        Assert.True(opaqueOut[0] < opaqueOut[4] && opaqueOut[4] < opaqueOut[8]);
        Assert.Equal(0, opaqueOut[12]);
        Assert.Equal(0, opaqueOut[13]);
        Assert.Equal(0, opaqueOut[14]);
        Assert.Equal(255, opaqueOut[15]);

        Half[] straightInput = [(Half)0.25f, (Half)0.1f, (Half)0.05f, (Half)0.5f];
        byte[] straightOut = ShaderPreviewRenderer.ResolveHdrToRgba8(straightInput, pixelCount: 1, transparent: true);
        Assert.InRange(straightOut[3], 126, 129);
        Assert.True(straightOut[0] > straightOut[1] && straightOut[1] > straightOut[2] && straightOut[2] > 0);

        float[] alphaSweep = [0f, 0.00005f, 0.0001f, 0.0002f, 0.001f, 0.01f];
        Half[] additiveInput = new Half[alphaSweep.Length * 4];
        for (int i = 0; i < alphaSweep.Length; i++)
        {
            additiveInput[i * 4 + 0] = (Half)2.0f;
            additiveInput[i * 4 + 1] = (Half)0.5f;
            additiveInput[i * 4 + 2] = (Half)0.25f;
            additiveInput[i * 4 + 3] = (Half)alphaSweep[i];
        }
        byte[] additiveOut = ShaderPreviewRenderer.ResolveHdrToRgba8(additiveInput, alphaSweep.Length, transparent: true);
        Assert.True(additiveOut[0] > 180 && additiveOut[1] > 100 && additiveOut[2] > 70);
        for (int i = 1; i < alphaSweep.Length; i++)
        {
            int prev = (i - 1) * 4;
            int curr = i * 4;
            Assert.True(Math.Abs(additiveOut[curr] - additiveOut[prev]) <= 2, $"Discontinuity in R between alpha={alphaSweep[i - 1]} ({additiveOut[prev]}) and alpha={alphaSweep[i]} ({additiveOut[curr]}).");
            Assert.True(Math.Abs(additiveOut[curr + 1] - additiveOut[prev + 1]) <= 2, $"Discontinuity in G between alpha={alphaSweep[i - 1]} ({additiveOut[prev + 1]}) and alpha={alphaSweep[i]} ({additiveOut[curr + 1]}).");
            Assert.True(Math.Abs(additiveOut[curr + 2] - additiveOut[prev + 2]) <= 2, $"Discontinuity in B between alpha={alphaSweep[i - 1]} ({additiveOut[prev + 2]}) and alpha={alphaSweep[i]} ({additiveOut[curr + 2]}).");
        }

        byte[] destination = new byte[alphaSweep.Length * 4];
        ShaderPreviewRenderer.ResolveHdrToRgba8(additiveInput, alphaSweep.Length, transparent: true, destination);
        long before = GC.GetAllocatedBytesForCurrentThread();
        ShaderPreviewRenderer.ResolveHdrToRgba8(additiveInput, alphaSweep.Length, transparent: true, destination);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void BlendStateHelpers_ClassifyAllTransparentBlendModesAndOperators()
    {
        var disabled = new ShaderPreviewState { Blend = false, Source = ShaderPreviewBlend.SrcAlpha, Destination = ShaderPreviewBlend.OneMinusSrcAlpha };
        Assert.False(ShaderPreviewRenderer.HasColorBlending(disabled));
        Assert.False(ShaderPreviewRenderer.HasAnyBlending(disabled));
        Assert.Equal(disabled, ShaderPreviewRenderer.AdjustTransparentOverlayBlend(disabled));

        var identity = new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.Zero, Operation = ShaderPreviewBlendOp.Add };
        Assert.False(ShaderPreviewRenderer.HasColorBlending(identity));
        Assert.False(ShaderPreviewRenderer.HasAnyBlending(identity));

        var alphaOnly = identity with { SourceAlpha = ShaderPreviewBlend.SrcAlpha, DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha };
        Assert.False(ShaderPreviewRenderer.HasColorBlending(alphaOnly));
        Assert.True(ShaderPreviewRenderer.HasAnyBlending(alphaOnly));

        var straight = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.SrcAlpha, Destination = ShaderPreviewBlend.OneMinusSrcAlpha });
        Assert.Equal(ShaderPreviewBlend.One, straight.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, straight.DestinationAlpha);
        Assert.Equal(ShaderPreviewBlendOp.Add, straight.AlphaOperation);

        var premul = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.OneMinusSrcAlpha });
        Assert.Equal(ShaderPreviewBlend.One, premul.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, premul.DestinationAlpha);

        var additive = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One });
        Assert.Equal(ShaderPreviewBlend.Zero, additive.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, additive.DestinationAlpha);

        var softAdditive = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.OneMinusDstColor, Destination = ShaderPreviewBlend.One });
        Assert.Equal(ShaderPreviewBlend.Zero, softAdditive.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, softAdditive.DestinationAlpha);

        var multiplicative = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.DstColor, Destination = ShaderPreviewBlend.Zero });
        Assert.Equal(ShaderPreviewBlend.One, multiplicative.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, multiplicative.DestinationAlpha);

        var maxOp = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One, Operation = ShaderPreviewBlendOp.Max });
        Assert.Equal(ShaderPreviewBlend.One, maxOp.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, maxOp.DestinationAlpha);
        Assert.Equal(ShaderPreviewBlendOp.Max, maxOp.AlphaOperation);

        var minOp = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One, Operation = ShaderPreviewBlendOp.Min });
        Assert.Equal(ShaderPreviewBlendOp.Min, minOp.AlphaOperation);

        var revSub = ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One, Operation = ShaderPreviewBlendOp.RevSub });
        Assert.Equal(ShaderPreviewBlend.One, revSub.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, revSub.DestinationAlpha);
        Assert.Equal(ShaderPreviewBlendOp.Add, revSub.AlphaOperation);
    }

    [Fact]
    public void LegacyShaderLab_ParsesAlphaToMaskAndMrtBlendDirectives()
    {
        const string stateText = """
            AlphaToMask On
            Blend 0 SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
            Blend 1 One One
            BlendOp 0 Max, Min
            BlendOp 1 RevSub
            ColorMask RGBA 0
            ColorMask RG 1
            ColorMask 15 0
            ColorMask 3 2
            """;

        var state = LegacyShaderLab.EvaluateState("", stateText, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal));
        Assert.True(state.AlphaToMask);
        Assert.True(state.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, state.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, state.Destination);
        Assert.Equal(ShaderPreviewBlend.One, state.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, state.DestinationAlpha);
        Assert.Equal(ShaderPreviewBlendOp.Max, state.Operation);
        Assert.Equal(ShaderPreviewBlendOp.Min, state.AlphaOperation);
        Assert.Equal((byte)15, state.ColorMask);
    }

    [Fact]
    public void BuiltinGamma_PreservesUnclampedHdrTransparentAndOutputAlpha()
    {
        const int width = 64;
        const int height = 32;

        using var device = GraphicsTestProfile.CreateDevice(RequireSceneBackend());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        byte[] vs = BuildFullscreenNdcVsDxbc();
        renderer.AddMesh(1, CreateNdcQuadVertices(-1f, 1f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMesh(2, CreateNdcQuadVertices(-1f, 0f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMesh(3, CreateNdcQuadVertices(0f, 1f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);

        var opaqueState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = true, Blend = false };
        var additiveState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One, Operation = ShaderPreviewBlendOp.Add };

        renderer.AddMaterial(10, CreateBuiltinGammaScene("GammaOpaqueAlpha", vs, BuildConstantColorPsDxbc(0.5f, 0.25f, 0.75f, 0.6f), opaqueState));
        renderer.AddMaterial(11, CreateBuiltinGammaScene("GammaOpaqueBase", vs, BuildConstantColorPsDxbc(0.1f, 0.1f, 0.1f, 1.0f), opaqueState));
        renderer.AddMaterial(12, CreateBuiltinGammaScene("GammaAdditiveUnit", vs, BuildConstantColorPsDxbc(1.0f, 0.25f, 0.0f, 0.25f), additiveState));
        renderer.AddMaterial(13, CreateBuiltinGammaScene("GammaAdditiveHdr", vs, BuildConstantColorPsDxbc(2.0f, 0.25f, 0.0f, 0.25f), additiveState));

        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = ShaderPreviewRenderer.ConvertSceneCamera(NumericsMatrix4x4.Identity, proj, NumericsVector3.Zero);
        Scene3DShaderDraw[] alphaDraws = [new(ItemIndex: 1, MaterialKey: 10, MeshKey: 1, NumericsMatrix4x4.Identity, ViewDepth: 1f)];

        var preservedFrame = renderer.Render(
            alphaDraws, v, p, e, width, height, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, PreserveOutputAlpha = true },
            sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f);
        var opaqueAlphaFrame = renderer.Render(
            alphaDraws, v, p, e, width, height, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, PreserveOutputAlpha = false },
            sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f);

        int centerOffset = ((height / 2) * width + (width / 2)) * 4;
        Assert.InRange(preservedFrame.RgbaPixels[centerOffset + 0], 125, 131);
        Assert.InRange(preservedFrame.RgbaPixels[centerOffset + 1], 61, 67);
        Assert.InRange(preservedFrame.RgbaPixels[centerOffset + 2], 188, 194);
        Assert.InRange(preservedFrame.RgbaPixels[centerOffset + 3], 150, 156);
        Assert.Equal(255, opaqueAlphaFrame.RgbaPixels[centerOffset + 3]);

        Scene3DShaderDraw[] hdrDraws =
        [
            new(ItemIndex: 1, MaterialKey: 11, MeshKey: 1, NumericsMatrix4x4.Identity, ViewDepth: 2f),
            new(ItemIndex: 2, MaterialKey: 12, MeshKey: 2, NumericsMatrix4x4.Identity, ViewDepth: 1f),
            new(ItemIndex: 3, MaterialKey: 13, MeshKey: 3, NumericsMatrix4x4.Identity, ViewDepth: 1f)
        ];
        var hdrFrame = renderer.Render(
            hdrDraws, v, p, e, width, height, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, CapturePrePostProcessingHdr = true },
            sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f);

        Assert.NotNull(hdrFrame.PrePostProcessingHdrRgba);
        int leftOffset = ((height / 2) * width + (width / 4)) * 4;
        int rightOffset = ((height / 2) * width + (width * 3 / 4)) * 4;
        float leftR = (float)hdrFrame.PrePostProcessingHdrRgba![leftOffset];
        float rightR = (float)hdrFrame.PrePostProcessingHdrRgba[rightOffset];
        Assert.True(float.IsFinite(leftR) && float.IsFinite(rightR));
        Assert.True(rightR > 3.0f, $"Expected Built-in Gamma HDR additive target to preserve > 1.0 radiance without clamping (got {rightR:F4}).");
        Assert.True(rightR > leftR + 1.5f, $"Expected HDR additive quad ({rightR:F4}) to exceed clamped 1.0 quad ({leftR:F4}).");
    }

    [Fact]
    public void PlayerSettings_BinaryReleaseLayouts_ParseResolutionAndColorSpaceAcrossUnityGenerations()
    {
        (string Version, int TrailingPptrs, int Width, int Height, int WebW, int WebH, int ActiveColorSpace, (int FileId, long PathId)[] Pptrs)[] cases =
        [
            ("2022.3.62f2", 5, 1920, 1080, 960, 600, 1, [(0, 0L), (0, 0L), (1, 8261L), (0, 0L), (0, 0L)]),
            ("2022.3.62f2", 5, 1920, 1080, 960, 600, 1, [(0, 0L), (0, 0L), (1, unchecked((long)0xA1B2C3D4E5F60708UL)), (0, 0L), (0, 0L)]),
            ("2020.3.48f1", 4, 1280, 720, 960, 600, 1, [(0, 0L), (0, 0L), (0, 0L), (0, 0L)]),
            ("2020.3.48f1", 4, 32, 32, 0, 0, 0, [(0, 0L), (0, 0L), (0, 0L), (0, 0L)]),
            ("2017.1.5f1", 2, 1024, 768, 960, 600, 0, [(0, 0L), (0, 0L)])
        ];

        foreach (var c in cases)
        {
            byte[] payload = EncodeBinaryReleasePlayerSettings(
                companyName: "SyntheticStudio",
                productName: "SyntheticPlayer",
                trailingPptrs: c.Pptrs,
                defaultScreenWidth: c.Width,
                defaultScreenHeight: c.Height,
                defaultScreenWidthWeb: c.WebW,
                defaultScreenHeightWeb: c.WebH,
                stereoRenderingPath: 0,
                activeColorSpace: c.ActiveColorSpace);
            byte[] fileBytes = SyntheticSerializedFile.BuildStrippedNativeObjects(
                (int)ClassIDType.PlayerSettings,
                new byte[16],
                [(PathId: 1L, Data: payload)],
                out _,
                unityVersion: c.Version,
                externalCount: 1);

            // Resolving the missing external probes sibling files. The shared temp directory can contain runtime FIFOs.
            var directory = Directory.CreateTempSubdirectory("assetstudio-ps-");
            string tempPath = Path.Combine(directory.FullName, "player.assets");
            try
            {
                File.WriteAllBytes(tempPath, fileBytes);
                using var manager = new AssetsManager { LazyLoading = false };
                manager.LoadFiles([tempPath]);
                var sf = Assert.Single(manager.assetsFileList);
                var ps = Assert.IsType<PlayerSettings>(sf.ObjectsDic[1L]);

                Assert.Equal("SyntheticStudio", ps.companyName);
                Assert.Equal("SyntheticPlayer", ps.productName);
                Assert.True(ps.HasSerializedScreenResolution, $"Expected resolution parsed for {c.Version}.");
                Assert.Equal(c.Width, ps.defaultScreenWidth);
                Assert.Equal(c.Height, ps.defaultScreenHeight);
                Assert.True(ps.HasSerializedColorSpace, $"Expected color space parsed for {c.Version}.");
                Assert.Equal(c.ActiveColorSpace, ps.m_ActiveColorSpace);
                Assert.Equal(c.ActiveColorSpace == 1 ? "Linear" : "Gamma", ps.ActiveColorSpaceName);
            }
            finally
            {
                File.Delete(tempPath);
                directory.Delete();
            }
        }
    }

    [Fact]
    public void FallbackPbrStreamTextureUsage_PreservesSrgbAuthoredTexturesInGammaProject()
    {
        var srgbTex = CreateSyntheticTexture2D(2, 2, TextureFormat.RGBA32, new byte[16], colorSpace: 1);
        var linearTex = CreateSyntheticTexture2D(2, 2, TextureFormat.RGBA32, new byte[16], colorSpace: 0);
        var snapshot = new Scene3DPreviewSnapshot
        {
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "Built-in",
                PipelineDescriptor = new RenderPipelineDescriptor
                {
                    Family = RenderPipelineFamily.BuiltIn,
                    ColorSpace = "Gamma"
                }
            },
            DirectTexturesByIndex = new Dictionary<int, Texture2D>
            {
                [0] = srgbTex,
                [1] = linearTex
            },
            Items =
            [
                new Scene3DRenderItem { Index = 0, TextureIndex = 0, EmissionTextureIndex = 1 }
            ]
        };

        var usage = AssetStudio.Avalonia.Services.Scene3D.Scene3DShaderViewSessionState.BuildStreamTextureUsageMap(snapshot);
        Assert.Contains(0, usage.SrgbIndices);
        Assert.DoesNotContain(0, usage.LinearIndices);
        Assert.Contains(1, usage.LinearIndices);
        Assert.DoesNotContain(1, usage.SrgbIndices);
    }

    [Fact]
    public void RequiresDestinationColorBlend_ClassifiesDestinationDependentBlends()
    {
        Assert.False(ShaderPreviewRenderer.RequiresDestinationColorBlend(new ShaderPreviewState { Blend = false }));
        Assert.False(ShaderPreviewRenderer.RequiresDestinationColorBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            Operation = ShaderPreviewBlendOp.Add
        }));
        Assert.False(ShaderPreviewRenderer.RequiresDestinationColorBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One,
            Operation = ShaderPreviewBlendOp.Add
        }));
        Assert.True(ShaderPreviewRenderer.RequiresDestinationColorBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.DstColor,
            Destination = ShaderPreviewBlend.Zero,
            Operation = ShaderPreviewBlendOp.Add
        }));
        Assert.True(ShaderPreviewRenderer.RequiresDestinationColorBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.Zero,
            Destination = ShaderPreviewBlend.SrcColor,
            Operation = ShaderPreviewBlendOp.Add
        }));
        Assert.True(ShaderPreviewRenderer.RequiresDestinationColorBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One,
            Operation = ShaderPreviewBlendOp.Min
        }));
    }

    [Fact]
    public void GammaTransparentQueue_UnblendedZeroAlphaAndMultiplicativeBlend_RenderCorrectly()
    {
        const int width = 64;
        const int height = 32;

        using var device = GraphicsTestProfile.CreateDevice(RequireSceneBackend());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        byte[] vs = BuildFullscreenNdcVsDxbc();
        byte[] bgPs = BuildConstantColorPsDxbc(0.8f, 0.8f, 0.8f, 1.0f);
        byte[] unblendedZeroAlphaPs = BuildConstantColorPsDxbc(0.85f, 0.45f, 0.15f, 0.0f);
        byte[] multiplyHalfPs = BuildConstantColorPsDxbc(0.5f, 0.5f, 0.5f, 1.0f);

        var opaqueState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = true, Blend = false };
        var alphaToMaskOpaqueState = opaqueState with { AlphaToMask = true };
        var mulState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.DstColor,
            Destination = ShaderPreviewBlend.Zero,
            Operation = ShaderPreviewBlendOp.Add
        };

        var linearBg = CreateBuiltinGammaScene("LinearBg", vs, bgPs, alphaToMaskOpaqueState) with
        {
            PipelineKind = RenderPipelineKind.Urp,
            UniversalPipeline = true,
            LinearColorSpace = true
        };
        var unblendedGammaQueue = CreateBuiltinGammaScene("UnblendedGammaQueue", vs, unblendedZeroAlphaPs, opaqueState) with
        {
            PipelineKind = RenderPipelineKind.Urp,
            UniversalPipeline = true,
            LinearColorSpace = false,
            RenderQueue = 3000
        };
        var mulGammaQueue = CreateBuiltinGammaScene("MultiplyGammaQueue", vs, multiplyHalfPs, mulState) with
        {
            PipelineKind = RenderPipelineKind.Urp,
            UniversalPipeline = true,
            LinearColorSpace = false,
            RenderQueue = 3000
        };

        renderer.AddMesh(1, CreateNdcQuadVertices(-1f, 1f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMesh(2, CreateNdcQuadVertices(-1f, 0f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMesh(3, CreateNdcQuadVertices(0f, 1f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMaterial(10, linearBg);
        renderer.AddMaterial(20, unblendedGammaQueue);
        renderer.AddMaterial(30, mulGammaQueue);

        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = ShaderPreviewRenderer.ConvertSceneCamera(NumericsMatrix4x4.Identity, proj, NumericsVector3.Zero);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            CapturePrePostProcessingHdr = true
        };
        Scene3DShaderDraw[] draws =
        [
            new(ItemIndex: 1, MaterialKey: 10, MeshKey: 1, NumericsMatrix4x4.Identity, ViewDepth: 3f),
            new(ItemIndex: 2, MaterialKey: 20, MeshKey: 2, NumericsMatrix4x4.Identity, ViewDepth: 2f),
            new(ItemIndex: 3, MaterialKey: 30, MeshKey: 3, NumericsMatrix4x4.Identity, ViewDepth: 1f)
        ];

        var frame = renderer.Render(draws, v, p, e, width, height, 0f, CancellationToken.None, opts);
        Assert.NotNull(frame.PrePostProcessingHdrRgba);
        Half[] hdr = frame.PrePostProcessingHdrRgba!;

        int leftIdx = ((height / 2) * width + (width / 4)) * 4;
        float leftR = (float)hdr[leftIdx];
        float leftG = (float)hdr[leftIdx + 1];
        float leftB = (float)hdr[leftIdx + 2];
        Assert.True(leftR > 0.6f && leftR > leftG * 2f && leftG > leftB * 2f,
            $"Unblended zero-alpha gamma material in transparent queue must overwrite via opaque merge, got ({leftR:F3}, {leftG:F3}, {leftB:F3}).");

        int rightIdx = ((height / 2) * width + (3 * width / 4)) * 4;
        float rightR = (float)hdr[rightIdx];
        float rightG = (float)hdr[rightIdx + 1];
        float rightB = (float)hdr[rightIdx + 2];
        Assert.InRange(rightR, 0.30f, 0.50f);
        Assert.InRange(rightG, 0.30f, 0.50f);
        Assert.InRange(rightB, 0.30f, 0.50f);
    }

    [Fact]
    public void BuiltinGammaOpaqueCopy_SurvivesTargetRecreateOnStencilMaterialAndResetScene()
    {
        const int width = 64;
        const int height = 32;

        using var device = GraphicsTestProfile.CreateDevice(RequireSceneBackend());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        byte[] vs = BuildFullscreenNdcVsDxbc();
        byte[] opaquePs = BuildConstantColorPsDxbc(0.2f, 0.4f, 0.6f, 1.0f);
        byte[] transPs = BuildConstantColorPsDxbc(0.8f, 0.5f, 0.2f, 0.5f);

        var opaqueState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = true, Blend = false };
        var transState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            Operation = ShaderPreviewBlendOp.Add
        };
        var stencilFace = new ShaderPreviewStencilFace(
            ShaderPreviewDepth.Always,
            ShaderPreviewStencilOp.Replace,
            ShaderPreviewStencilOp.Keep,
            ShaderPreviewStencilOp.Keep);
        var stencilState = opaqueState with
        {
            Stencil = new ShaderPreviewStencil(1, 255, 255, stencilFace, stencilFace)
        };

        ShaderPreviewScene BuildCameraTextureGammaTransparentScene()
        {
            var pass = new LegacyShaderPreviewPass(
                "UrpGammaCameraTransparent",
                "Main",
                "UniversalForward",
                [],
                transState,
                new ShaderPreviewStage(vs, [], []),
                new ShaderPreviewStage(
                    transPs,
                    [],
                    [new ShaderPreviewTextureBinding("_CameraOpaqueTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)]));
            var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
            return new ShaderPreviewScene(
                ShaderName: "UrpGammaCameraTransparent",
                Geometry: ShaderPreviewGeometry.Plane,
                IsAnimated: false,
                Operations: [draw],
                AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
                Lights: [],
                Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
                UnusedMaterialKeywords: [],
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraOpaqueTexture" })
            {
                PipelineKind = RenderPipelineKind.Urp,
                UniversalPipeline = true,
                LinearColorSpace = false,
                RenderQueue = 3000
            };
        }

        renderer.AddMesh(1, CreateNdcQuadVertices(-1f, 1f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMaterial(10, CreateBuiltinGammaScene("GammaOpaque", vs, opaquePs, opaqueState));
        renderer.AddMaterial(20, BuildCameraTextureGammaTransparentScene());

        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)width / height, 0.1f, 100f);
        var (v, p, e) = ShaderPreviewRenderer.ConvertSceneCamera(NumericsMatrix4x4.Identity, proj, NumericsVector3.Zero);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        Scene3DShaderDraw[] draws =
        [
            new(ItemIndex: 1, MaterialKey: 10, MeshKey: 1, NumericsMatrix4x4.Identity, ViewDepth: 2f),
            new(ItemIndex: 2, MaterialKey: 20, MeshKey: 1, NumericsMatrix4x4.Identity, ViewDepth: 1f)
        ];

        // Frame 1 caches _builtinGammaOpaqueCopy before any stencil material exists.
        var frame1 = renderer.Render(draws, v, p, e, width, height, 0f, CancellationToken.None, opts, null, 0.1f, 100f);
        Assert.Equal(width * height * 4, frame1.RgbaPixels.Length);
        Assert.False(renderer.LastDepthTargetHasStencil);

        // Adding a stencil material forces _frameTargets.Recreate at the exact same (width, height),
        // destroying the previous _opaqueCopy.Sampler. _builtinGammaOpaqueCopy must never hold a dangling handle.
        renderer.AddMaterial(30, CreateBuiltinGammaScene("GammaStencil", vs, opaquePs, stencilState));
        var frame2 = renderer.Render(draws, v, p, e, width, height, 0.016f, CancellationToken.None, opts, null, 0.1f, 100f);
        Assert.Equal(width * height * 4, frame2.RgbaPixels.Length);
        Assert.True(renderer.LastDepthTargetHasStencil);

        // Worker recycle via ResetScene must also release and recreate cleanly without invalid sampler handles.
        renderer.ResetScene();
        renderer.AddMesh(1, CreateNdcQuadVertices(-1f, 1f, -1f, 1f), [0u, 1u, 2u, 0u, 2u, 3u]);
        renderer.AddMaterial(10, CreateBuiltinGammaScene("GammaOpaque", vs, opaquePs, opaqueState));
        renderer.AddMaterial(20, BuildCameraTextureGammaTransparentScene());
        var frame3 = renderer.Render(draws, v, p, e, width, height, 0.033f, CancellationToken.None, opts, null, 0.1f, 100f);
        Assert.Equal(width * height * 4, frame3.RgbaPixels.Length);
        Assert.False(renderer.LastDepthTargetHasStencil);
    }

    [Fact]
    public void DualCapture_SyntheticHdrProbesAndRealUrpBundle_PreserveUnclampedHdrAndTonemappedLdr()
    {
        var primaryBackend = RequireSceneBackend();
        const int width = 320;
        const int height = 180;
        var service = new Scene3DVisualCaptureService();

        var syntheticScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(width, height, animationTimeSeconds: 0.5f);
        var syntheticDualReq = new VisualCaptureRequest(
            Backend: primaryBackend,
            ForceSoftware: GraphicsTestProfile.Software,
            Width: width,
            Height: height,
            Camera: syntheticScene.Camera,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: false,
            CapturePrePostProcessingHdr: true,
            AnimationTimeSeconds: syntheticScene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: syntheticScene.ParticleSimulationTimeSeconds);
        var syntheticDual = service.CaptureSyntheticScene(syntheticScene, syntheticDualReq);
        Assert.True(syntheticDual.Conditions.HdrCaptureEnabled);
        Assert.NotNull(syntheticDual.PreTonemapHdr);
        Assert.Equal(width, syntheticDual.PreTonemapHdr!.Width);
        Assert.Equal(height, syntheticDual.PreTonemapHdr.Height);

        double syntheticPeakR = ComputeHdrPeakChannel(syntheticDual.PreTonemapHdr);
        _output.WriteLine($"Synthetic HDR peak={syntheticPeakR:F4}");
        Assert.True(syntheticPeakR > 5.0, $"Expected synthetic HDR probe peak near 7.0, got {syntheticPeakR:F4}.");

        var syntheticLdrOnly = service.CaptureSyntheticScene(syntheticScene, syntheticDualReq with { CapturePrePostProcessingHdr = false });
        var synthSelfCmp = VisualImageMetrics.Compare(syntheticLdrOnly.Image, syntheticDual.Image).FullFrame;
        Assert.Equal(0.0, synthSelfCmp.MaeRgb);
        Assert.Equal(0, synthSelfCmp.MaxAbsDiffRgb);

        string corpusRoot = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures", "VisualReference");
        string urpDir = Path.Combine(corpusRoot, "6000.0.85f2-Urp-Linear");
        string urpMetaPath = Path.Combine(urpDir, "OverviewMain.metadata.json");
        string urpBundlePath = Path.Combine(urpDir, "visual_reference_scene.bundle");
        var urpMetadata = JsonSerializer.Deserialize<VisualReferenceMetadata>(File.ReadAllText(urpMetaPath), VisualComparisonReport.JsonOptions);
        Assert.NotNull(urpMetadata);

        var urpDualReq = new VisualCaptureRequest(
            Backend: primaryBackend,
            ForceSoftware: GraphicsTestProfile.Software,
            Width: width,
            Height: height,
            Camera: urpMetadata!.CameraSettings,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: urpMetadata.VolumeSettings.FogEnabled,
            CapturePrePostProcessingHdr: true,
            AnimationTimeSeconds: urpMetadata.AnimationTime.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: urpMetadata.AnimationTime.ParticleSimulationTimeSeconds);
        var urpDual = service.CaptureUnityBundleScene(urpBundlePath, urpDualReq);
        var urpLdrOnly = service.CaptureUnityBundleScene(urpBundlePath, urpDualReq with { CapturePrePostProcessingHdr = false });
        Assert.True(urpDual.RenderedDrawCount > 0);
        Assert.NotNull(urpDual.PreTonemapHdr);
        Assert.Equal(urpDual.Image.Width, urpDual.PreTonemapHdr!.Width);
        Assert.Equal(urpDual.Image.Height, urpDual.PreTonemapHdr.Height);
        double urpPeak = ComputeHdrPeakChannel(urpDual.PreTonemapHdr);
        Assert.True(urpPeak > 0.0 && double.IsFinite(urpPeak));

        var urpLdrDiff = VisualImageMetrics.Compare(urpLdrOnly.Image, urpDual.Image).FullFrame;
        Assert.Equal(0.0, urpLdrDiff.MaeRgb);
        Assert.Equal(0, urpLdrDiff.MaxAbsDiffRgb);

        var refWithHdrSidecar = urpMetadata with { PreTonemapHdrPath = "OverviewMain.pre-tonemap.exr" };
        var equivalenceMissingHdr = VisualConditionEquivalenceEvaluator.Evaluate(refWithHdrSidecar, urpLdrOnly.Conditions);
        Assert.Contains(equivalenceMissingHdr.Items, static item => item.Condition == "HdrCaptureEnabled" && item.Status == VisualConditionStatus.Mismatch);
        var equivalenceWithHdr = VisualConditionEquivalenceEvaluator.Evaluate(refWithHdrSidecar, urpDual.Conditions);
        Assert.Contains(equivalenceWithHdr.Items, static item => item.Condition == "HdrCaptureEnabled" && item.Status == VisualConditionStatus.Exact);

        var secondaryBackend = OperatingSystem.IsWindows()
            ? ShaderPreviewBackendKind.Vulkan
            : ShaderPreviewBackendKind.OpenGL;
        Assert.True(Scene3DVisualCaptureService.IsBackendAvailable(secondaryBackend), $"{secondaryBackend} is required for HDR parity.");
        var secondaryDual = service.CaptureSyntheticScene(syntheticScene, syntheticDualReq with { Backend = secondaryBackend });
        Assert.Equal(primaryBackend, syntheticDual.Conditions.BackendKind);
        Assert.Equal(secondaryBackend, secondaryDual.Conditions.BackendKind);
        Assert.NotNull(secondaryDual.PreTonemapHdr);
        var crossCmp = VisualImageMetrics.CompareDualStage(syntheticDual.Image, secondaryDual.Image, syntheticDual.PreTonemapHdr, secondaryDual.PreTonemapHdr);
        Assert.NotNull(crossCmp.PreTonemapHdrReport);
        Assert.Equal(0, crossCmp.PreTonemapHdrReport!.FullFrameMetrics.NonFiniteActualCount);
        Assert.True(crossCmp.PreTonemapHdrReport.FullFrameMetrics.PeakValueActual > 5.0);
    }

    [Fact]
    public void VisualHdrCodec_RoundTripsHalfAndFloatExrPreservingHdrAndTransparentRgb()
    {
        Half[] halfPixels =
        [
            (Half)0.0f, (Half)0.5f, (Half)7.0f, (Half)1.0f,
            (Half)12.25f, (Half)0.0f, (Half)3.5f, (Half)0.0f,
            (Half)24.5f, (Half)1.25f, (Half)0.125f, (Half)0.75f,
            (Half)2.0f, (Half)4.0f, (Half)8.0f, (Half)1.0f
        ];
        var halfBuffer = new VisualHdrBuffer(2, 2, rgba16: halfPixels, exposureState: VisualHdrExposureState.SceneReferredUnexposed, stage: VisualHdrStage.PrePostProcessing);

        using var halfStream = new MemoryStream();
        VisualHdrCodec.SaveExr(halfStream, halfBuffer, ExrPixelFormat.HalfFloat);
        halfStream.Position = 0;
        var halfLoaded = VisualHdrCodec.LoadExr(halfStream, halfBuffer.ExposureState, halfBuffer.Stage, asHalf: true);
        Assert.True(halfLoaded.IsHalfFloat);
        Assert.Equal(halfPixels.Length, halfLoaded.Rgba16!.Length);
        for (int i = 0; i < halfPixels.Length; i++)
        {
            Assert.Equal((float)halfPixels[i], (float)halfLoaded.Rgba16[i]);
        }

        float[] floatPixels =
        [
            0.0f, 0.5f, 7.0f, 1.0f,
            12.25f, 0.0f, 3.5f, 0.0f,
            24.5f, 1.25f, 0.00025f, 0.75f,
            2.0f, 4.0f, 8.0f, 1.0f
        ];
        var floatBuffer = new VisualHdrBuffer(2, 2, rgba32: floatPixels, exposureState: VisualHdrExposureState.PreExposed, stage: VisualHdrStage.PreTonemapping);

        string tempExr = Path.Combine(Path.GetTempPath(), $"assetstudio-hdr-test-{Guid.NewGuid():N}.exr");
        try
        {
            VisualHdrCodec.SaveExr(tempExr, floatBuffer, ExrPixelFormat.Float32);
            var floatLoaded = VisualHdrCodec.LoadExr(tempExr, floatBuffer.ExposureState, floatBuffer.Stage, asHalf: false);
            Assert.True(floatLoaded.IsFloat32);
            Assert.Equal(floatPixels.Length, floatLoaded.Rgba32!.Length);
            for (int i = 0; i < floatPixels.Length; i++)
            {
                Assert.True(MathF.Abs(floatPixels[i] - floatLoaded.Rgba32[i]) <= 1e-6f);
            }
            Assert.Equal(0.0f, floatLoaded.Rgba32[7]);
            Assert.Equal(12.25f, floatLoaded.Rgba32[4]);
            Assert.Equal(3.5f, floatLoaded.Rgba32[6]);
        }
        finally
        {
            if (File.Exists(tempExr))
            {
                File.Delete(tempExr);
            }
        }
    }

    [Fact]
    public void VisualImageMetrics_CompareHdrAndDualStage_ClassifyAllDivergencesAndMetrics()
    {
        float[] refHdr =
        [
            0.5f, 0.5f, 0.5f, 1.0f,
            3.0f, 2.0f, 1.0f, 0.8f,
            1.5f, 0.2f, 0.1f, 0.0f,
            0.25f, 0.5f, 0.75f, 1.0f
        ];
        float[] actHdr =
        [
            0.5f, 0.5f, 0.5f, 1.0f,
            9.0f, 2.0f, 1.0f, 0.5f,
            4.5f, 0.2f, 0.1f, 0.0f,
            float.NaN, 0.5f, float.PositiveInfinity, 1.0f
        ];
        var refHdrBuf = new VisualHdrBuffer(2, 2, rgba32: refHdr);
        var actHdrBuf = new VisualHdrBuffer(2, 2, rgba32: actHdr);
        var metrics = VisualImageMetrics.CompareHdr(refHdrBuf, actHdrBuf);

        Assert.Equal(4, metrics.PixelCount);
        Assert.True(metrics.MaeRgb > 0.0 && metrics.RmseRgb > 0.0);
        Assert.True(metrics.LinearLuminanceMae > 0.0 && metrics.LinearLuminanceRmse > 0.0 && metrics.LinearLuminanceBias > 0.0);
        Assert.True(metrics.LogLuminanceMae > 0.0 && metrics.LogLuminanceRmse > 0.0);
        Assert.True(Math.Abs(metrics.PeakValueRef - 3.0) <= 1e-5);
        Assert.True(Math.Abs(metrics.PeakValueActual - 9.0) <= 1e-5);
        Assert.True(Math.Abs(metrics.PeakAbsDiff - 6.0) <= 1e-5);
        Assert.True(Math.Abs(metrics.PeakRelDiff - 2.0) <= 1e-5);
        Assert.True(metrics.HighlightPixelRatioRef > 0.0 && metrics.HighlightPixelRatioActual > 0.0);
        Assert.True(metrics.HighlightPreservationRatio > 0.0);
        Assert.True(metrics.AlphaMae > 0.0 && metrics.AlphaRmse > 0.0 && Math.Abs(metrics.AlphaMaxAbsDiff - 0.3) <= 1e-4);
        Assert.Equal(1, metrics.TransparentPixelCount);
        Assert.True(metrics.TransparentRgbMae > 0.5 && Math.Abs(metrics.TransparentRgbMaxAbsDiff - 3.0) <= 1e-5);
        Assert.Equal(0, metrics.NonFiniteRefCount);
        Assert.Equal(2, metrics.NonFiniteActualCount);
        Assert.Equal(2, metrics.NonFiniteMismatchCount);

        byte[] refLdr = [255, 255, 255, 255, 100, 120, 140, 0];
        byte[] actLdr = [255, 255, 255, 255, 220, 120, 140, 0];
        var ldrMetrics = VisualImageMetrics.Compare(new VisualImageBuffer(2, 1, refLdr), new VisualImageBuffer(2, 1, actLdr)).FullFrame;
        Assert.Equal(1, ldrMetrics.TransparentPixelCount);
        Assert.Equal(40.0, ldrMetrics.TransparentRgbMae, 4);
        Assert.Equal(120.0, ldrMetrics.TransparentRgbMaxAbsDiff, 4);

        var baseLdr = new VisualImageBuffer(2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var mutatedLdr = new VisualImageBuffer(2, 2, Enumerable.Repeat((byte)200, 16).ToArray());
        var baseHdr = new VisualHdrBuffer(2, 2, rgba32: [3f, 3f, 3f, 1f, 3f, 3f, 3f, 1f, 3f, 3f, 3f, 1f, 3f, 3f, 3f, 1f]);
        var mutatedHdr = new VisualHdrBuffer(2, 2, rgba32: [9f, 9f, 9f, 1f, 9f, 9f, 9f, 1f, 9f, 9f, 9f, 1f, 9f, 9f, 9f, 1f]);

        Assert.Equal(VisualStageDivergenceKind.None, VisualImageMetrics.CompareDualStage(baseLdr, baseLdr, baseHdr, baseHdr).StageDivergence);
        Assert.Equal(VisualStageDivergenceKind.PreTonemapOnly, VisualImageMetrics.CompareDualStage(baseLdr, baseLdr, baseHdr, mutatedHdr).StageDivergence);
        Assert.Equal(VisualStageDivergenceKind.PostTonemapOnly, VisualImageMetrics.CompareDualStage(baseLdr, mutatedLdr, baseHdr, baseHdr).StageDivergence);
        Assert.Equal(VisualStageDivergenceKind.BothStages, VisualImageMetrics.CompareDualStage(baseLdr, mutatedLdr, baseHdr, mutatedHdr).StageDivergence);

        const int w = 16;
        const int h = 16;
        byte[] saturated = Enumerable.Repeat((byte)255, w * h * 4).ToArray();
        var ldrReport = VisualDivergenceAnalyzer.Analyze(new VisualImageBuffer(w, h, saturated), new VisualImageBuffer(w, h, saturated));
        Assert.Equal(0, ldrReport.TotalDivergentPixels);

        float[] hdrRefPatch = new float[w * h * 4];
        float[] hdrActPatch = new float[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool inPatch = x is >= 4 and < 12 && y is >= 4 and < 12;
                float rRef = 2.0f;
                float rAct = inPatch ? 12.0f : 2.0f;
                hdrRefPatch[o] = rRef; hdrRefPatch[o + 1] = 2.0f; hdrRefPatch[o + 2] = 2.0f; hdrRefPatch[o + 3] = 1.0f;
                hdrActPatch[o] = rAct; hdrActPatch[o + 1] = 2.0f; hdrActPatch[o + 2] = 2.0f; hdrActPatch[o + 3] = 1.0f;
            }
        }
        var hdrRegionReport = VisualDivergenceAnalyzer.AnalyzeHdrRegions(
            new VisualHdrBuffer(w, h, rgba32: hdrRefPatch),
            new VisualHdrBuffer(w, h, rgba32: hdrActPatch));
        var region = Assert.Single(hdrRegionReport.Regions);
        Assert.Equal(64, hdrRegionReport.TotalDivergentPixels);
        Assert.True(region.DominantChannel is VisualDivergenceChannel.HdrHighlight or VisualDivergenceChannel.HdrLuminance);
        Assert.Equal(4, region.X);
        Assert.Equal(4, region.Y);
        Assert.Equal(8, region.Width);
        Assert.Equal(8, region.Height);
    }

    [Fact]
    public void BitmapConversion_PreservesAlphaModesAndTransparentPixelRgb()
    {
        SKAlphaType[] modes = [SKAlphaType.Opaque, SKAlphaType.Premul, SKAlphaType.Unpremul];
        foreach (var alphaMode in modes)
        {
            using var rgba = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, alphaMode));
            byte[] srcBytes =
            [
                210, 95, 40, alphaMode == SKAlphaType.Opaque ? (byte)255 : (byte)0,
                128, 64, 32, 255
            ];
            Marshal.Copy(srcBytes, 0, rgba.GetPixels(), srcBytes.Length);

            using var owned = MediaPreviewCoordinator.ConvertToBgra8888IfNeeded(rgba, out var converted);
            Assert.Equal(SKColorType.Bgra8888, converted.ColorType);
            Assert.Equal(alphaMode, converted.AlphaType);

            int rowBytes = converted.Width * 4;
            int totalBytes = rowBytes * converted.Height;
            IntPtr dst = Marshal.AllocHGlobal(totalBytes);
            try
            {
                MediaPreviewCoordinator.CopyBgraBitmapToFramebuffer(converted, dst, rowBytes);
                byte[] dstBytes = new byte[totalBytes];
                Marshal.Copy(dst, dstBytes, 0, totalBytes);
                if (alphaMode == SKAlphaType.Unpremul)
                {
                    Assert.Equal(40, dstBytes[0]);
                    Assert.Equal(95, dstBytes[1]);
                    Assert.Equal(210, dstBytes[2]);
                    Assert.Equal(0, dstBytes[3]);
                }
                Assert.Equal(32, dstBytes[4]);
                Assert.Equal(64, dstBytes[5]);
                Assert.Equal(128, dstBytes[6]);
                Assert.Equal(255, dstBytes[7]);
            }
            finally
            {
                Marshal.FreeHGlobal(dst);
            }
        }
    }

    private sealed class StubShaderPreviewReader(string name, IReadOnlyDictionary<string, string> tags) : ShaderPreviewReader
    {
        public override string Name => name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } =
        [
            new ShaderPreviewSubShader(tags, "", [new ShaderPreviewPassDefinition(PassType.Normal, "Main", "ForwardBase", "", [0], [0])])
        ];

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) => [];

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values) =>
            throw new NotSupportedException();
    }

    private static ShaderPreviewBackendKind RequireSceneBackend()
    {
        var backend = OperatingSystem.IsWindows() ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.Vulkan;
        Assert.True(Scene3DVisualCaptureService.IsBackendAvailable(backend, GraphicsTestProfile.Software), $"{backend} device is unavailable.");
        return backend;
    }

    private static void AssertVec4Near(NumericsVector4 expected, NumericsVector4 actual, float tolerance)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tolerance
            && MathF.Abs(expected.Y - actual.Y) <= tolerance
            && MathF.Abs(expected.Z - actual.Z) <= tolerance
            && MathF.Abs(expected.W - actual.W) <= tolerance,
            $"Vector4 mismatch: expected {expected}, actual {actual}, tol {tolerance}.");
    }

    private static double ComputeHdrPeakChannel(VisualHdrBuffer buffer)
    {
        double peak = 0.0;
        if (buffer.Rgba32 is { } f32)
        {
            for (int i = 0; i < f32.Length; i += 4)
            {
                Assert.True(float.IsFinite(f32[i]) && float.IsFinite(f32[i + 1]) && float.IsFinite(f32[i + 2]));
                peak = Math.Max(peak, Math.Max(f32[i], Math.Max(f32[i + 1], f32[i + 2])));
            }
            return peak;
        }

        var h16 = buffer.Rgba16!;
        for (int i = 0; i < h16.Length; i += 4)
        {
            float r = (float)h16[i];
            float g = (float)h16[i + 1];
            float b = (float)h16[i + 2];
            Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b));
            peak = Math.Max(peak, Math.Max(r, Math.Max(g, b)));
        }
        return peak;
    }

    private static ShaderPreviewScene CreateEmptyPreviewScene(RenderPipelineKind pipelineKind, bool universalPipeline, bool? linearColorSpace)
    {
        var scene = new ShaderPreviewScene(
            ShaderName: "Test",
            Geometry: ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            Operations: [],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = pipelineKind,
            UniversalPipeline = universalPipeline
        };
        return linearColorSpace.HasValue ? scene with { LinearColorSpace = linearColorSpace.Value } : scene;
    }

    private static ShaderPreviewScene CreateBuiltinGammaScene(string name, byte[] vs, byte[] ps, ShaderPreviewState state)
    {
        var pass = new LegacyShaderPreviewPass(
            name, "Main", "Always", [], state,
            new ShaderPreviewStage(vs, [], []),
            new ShaderPreviewStage(ps, [], []));
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
        return new ShaderPreviewScene(
            ShaderName: name,
            Geometry: ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            Operations: [draw],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [draw.Light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = false
        };
    }

    private static ShaderPreviewRenderer.Vertex[] CreateNdcQuadVertices(float minX, float maxX, float minY, float maxY) =>
    [
        new(new NumericsVector4(minX, minY, 0.5f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new NumericsVector4(0f, 0f, 0f, 0f)),
        new(new NumericsVector4(maxX, minY, 0.5f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new NumericsVector4(1f, 0f, 0f, 0f)),
        new(new NumericsVector4(maxX, maxY, 0.5f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new NumericsVector4(1f, 1f, 0f, 0f)),
        new(new NumericsVector4(minX, maxY, 0.5f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new NumericsVector4(0f, 1f, 0f, 0f))
    ];

    private static byte[] BuildFullscreenNdcVsDxbc()
    {
        static uint EncodeDst(uint regType, uint mask) => (1u << 20) | (regType << 12) | (mask << 4) | 2u;
        static uint EncodeSrc(uint regType, uint swizzle) => (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

        byte[] isgn = BuildDxbcSig([("POSITION", 0, 0, 3, 0, 15)]);
        byte[] osgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
            (3u << 24) | 95u, EncodeDst(1, 0xF), 0u,
            (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
            (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(1, 0xE4), 0u,
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", WordsToBytes(words))]);
    }

    private static byte[] BuildConstantColorPsDxbc(float r, float g, float b, float a)
    {
        static uint EncodeDst(uint regType, uint mask) => (1u << 20) | (regType << 12) | (mask << 4) | 2u;
        static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);

        byte[] isgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        byte[] osgn = BuildDxbcSig([("SV_Target", 0, 0, 3, 0, 15)]);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            (8u << 24) | 54u, EncodeDst(2, 0xF), 0u, (2u << 0) | (4u << 12), Bits(r), Bits(g), Bits(b), Bits(a),
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", WordsToBytes(words))]);
    }

    private static byte[] WordsToBytes(uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }
        return bytes;
    }

    private static byte[] BuildDxbcSig((string Name, uint Index, uint SysVal, uint CompType, uint Register, byte Mask)[] elements)
    {
        int headerBytes = 8 + elements.Length * 24;
        var strings = new List<byte>();
        var nameOffsets = new int[elements.Length];
        for (int i = 0; i < elements.Length; i++)
        {
            nameOffsets[i] = headerBytes + strings.Count;
            strings.AddRange(Encoding.ASCII.GetBytes(elements[i].Name));
            strings.Add(0);
        }
        while ((strings.Count & 3) != 0)
        {
            strings.Add(0);
        }

        var chunk = new byte[headerBytes + strings.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(0), (uint)elements.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), 8u);
        for (int i = 0; i < elements.Length; i++)
        {
            int off = 8 + i * 24;
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off), (uint)nameOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 4), elements[i].Index);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 8), elements[i].SysVal);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 12), elements[i].CompType);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 16), elements[i].Register);
            chunk[off + 20] = elements[i].Mask;
            chunk[off + 21] = elements[i].Mask;
        }
        strings.CopyTo(chunk, headerBytes);
        return chunk;
    }

    private static byte[] PackDxbc((string Tag, byte[] Payload)[] chunks)
    {
        int offset = 32 + chunks.Length * 4;
        int total = offset;
        foreach (var (_, payload) in chunks)
        {
            total += 8 + payload.Length;
        }
        var dxbc = new byte[total];
        Encoding.ASCII.GetBytes("DXBC").CopyTo(dxbc, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28), (uint)chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32 + i * 4), (uint)offset);
            Encoding.ASCII.GetBytes(chunks[i].Tag).CopyTo(dxbc, offset);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(offset + 4), (uint)chunks[i].Payload.Length);
            chunks[i].Payload.CopyTo(dxbc, offset + 8);
            offset += 8 + chunks[i].Payload.Length;
        }
        UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, dxbc.AsSpan(4, 16));
        return dxbc;
    }

    private static Texture2D CreateSyntheticTexture2D(int width, int height, TextureFormat format, byte[] data, int colorSpace = 0, int mips = 1)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = $"Synth_{format}";
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_MipCount = mips;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_TextureFormat = format;
        tex.m_ColorSpace = colorSpace;
        tex.m_TextureSettings = new GLTextureSettings();
        tex.version = [2022, 3, 20, 1];
        tex.platform = BuildTarget.StandaloneWindows64;
        tex.image_data = new ResourceReader(data);
        return tex;
    }

    private static Cubemap CreateSyntheticCubemap(Texture2D backing)
    {
        var cube = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
        cube.m_Name = $"Cube_{backing.m_Name}";
        cube.version = backing.version;
        cube.platform = backing.platform;
        typeof(Cubemap)
            .GetField("<Image>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cube, backing);
        return cube;
    }

    private static Texture2DArray CreateSyntheticTexture2DArray(int width, int height, int depth, int mips, TextureFormat format, int graphicsFormat, int colorSpace, byte[] data)
    {
        var arr = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
        arr.m_Name = $"Array_{format}";
        arr.m_Width = width;
        arr.m_Height = height;
        arr.m_Depth = depth;
        arr.m_MipCount = mips;
        arr.m_TextureFormat = format;
        arr.m_GraphicsFormat = graphicsFormat;
        arr.m_Format = graphicsFormat != 0 ? graphicsFormat : (int)format;
        arr.m_ColorSpace = colorSpace;
        arr.m_TextureSettings = new GLTextureSettings();
        arr.version = [2022, 3, 20, 1];
        arr.platform = BuildTarget.StandaloneWindows64;
        arr.image_data = new ResourceReader(data);
        return arr;
    }

    private static Texture3D CreateSyntheticTexture3D(int width, int height, int depth, int mips, TextureFormat format, int graphicsFormat, int colorSpace, byte[] data)
    {
        var vol = (Texture3D)RuntimeHelpers.GetUninitializedObject(typeof(Texture3D));
        vol.m_Name = $"Vol_{format}";
        vol.m_Width = width;
        vol.m_Height = height;
        vol.m_Depth = depth;
        vol.m_MipCount = mips;
        vol.m_TextureFormat = format;
        vol.m_GraphicsFormat = graphicsFormat;
        vol.m_Format = graphicsFormat != 0 ? graphicsFormat : (int)format;
        vol.m_ColorSpace = colorSpace;
        vol.m_TextureSettings = new GLTextureSettings();
        vol.version = [2022, 3, 20, 1];
        vol.platform = BuildTarget.StandaloneWindows64;
        vol.image_data = new ResourceReader(data);
        return vol;
    }

    private static byte[] BuildEac11Block(byte baseCodeword, int multiplier, int tableIndex, int indexA, int indexB)
    {
        ulong indices = 0;
        for (int i = 0; i < 16; i++)
        {
            ulong idx = (uint)((i & 1) == 0 ? indexA : indexB) & 7UL;
            indices |= idx << (i * 3);
        }
        byte[] block = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(block, indices);
        block[0] = baseCodeword;
        block[1] = (byte)(((multiplier & 0x0F) << 4) | (tableIndex & 0x0F));
        return block;
    }

    private static byte[] BuildBc6hUf16SolidMode11Block(int r10, int g10, int b10)
    {
        ulong lo = 0x03UL;
        lo |= ((ulong)(r10 & 0x3FF)) << 5;
        lo |= ((ulong)(g10 & 0x3FF)) << 15;
        lo |= ((ulong)(b10 & 0x3FF)) << 25;
        lo |= ((ulong)(r10 & 0x3FF)) << 35;
        lo |= ((ulong)(g10 & 0x3FF)) << 45;
        lo |= ((ulong)(b10 & 0x1FF)) << 55;
        ulong hi = ((ulong)(b10 >> 9)) & 1UL;
        byte[] block = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0, 8), lo);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8, 8), hi);
        return block;
    }

    private static byte[] BuildAstcHdrVoidExtentBlock(Half r, Half g, Half b, Half a)
    {
        byte[] block = new byte[16];
        block[0] = 0xFC;
        block[1] = 0x03;
        BinaryPrimitives.WriteHalfLittleEndian(block.AsSpan(8, 2), r);
        BinaryPrimitives.WriteHalfLittleEndian(block.AsSpan(10, 2), g);
        BinaryPrimitives.WriteHalfLittleEndian(block.AsSpan(12, 2), b);
        BinaryPrimitives.WriteHalfLittleEndian(block.AsSpan(14, 2), a);
        return block;
    }

    private static byte[] EncodeUnity2022Texture2D(
        string name,
        int forcedFallbackFormat,
        bool downscaleFallback,
        bool isAlphaChannelOptional,
        int width,
        int height,
        TextureFormat format,
        int mipCount,
        int lightmapFormat,
        int colorSpace,
        byte[] imageData)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8);

        WriteAlignedString(bw, ms, name);
        bw.Write(forcedFallbackFormat);
        bw.Write(downscaleFallback);
        bw.Write(isAlphaChannelOptional);
        AlignStream(bw, ms);

        bw.Write(width);
        bw.Write(height);
        bw.Write(imageData.Length);
        bw.Write(0);
        bw.Write((int)format);
        bw.Write(mipCount);
        bw.Write(true);
        bw.Write(false);
        bw.Write(false);
        AlignStream(bw, ms);
        WriteAlignedString(bw, ms, string.Empty);
        bw.Write(false);
        AlignStream(bw, ms);
        bw.Write(0);
        bw.Write(1);
        bw.Write(2);
        bw.Write(1);
        bw.Write(1);
        bw.Write(0f);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(lightmapFormat);
        bw.Write(colorSpace);
        bw.Write(0);
        AlignStream(bw, ms);
        bw.Write(imageData.Length);
        bw.Write(imageData);
        AlignStream(bw, ms);
        bw.Flush();
        return ms.ToArray();

        static void WriteAlignedString(BinaryWriter writer, MemoryStream stream, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            writer.Write(utf8.Length);
            writer.Write(utf8);
            AlignStream(writer, stream);
        }

        static void AlignStream(BinaryWriter writer, MemoryStream stream)
        {
            while ((stream.Position & 3) != 0)
            {
                writer.Write((byte)0);
            }
        }
    }

    private static byte[] EncodeBinaryReleasePlayerSettings(
        string companyName,
        string productName,
        (int FileId, long PathId)[] trailingPptrs,
        int defaultScreenWidth,
        int defaultScreenHeight,
        int defaultScreenWidthWeb,
        int defaultScreenHeightWeb,
        int stereoRenderingPath,
        int activeColorSpace)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8);

        bw.Write(new byte[16]); // productGUID
        bw.Write(false); // AndroidProfiler
        AlignStream(bw, ms);
        bw.Write(0); // defaultScreenOrientation
        bw.Write(2); // targetDevice
        bw.Write(false); // useOnDemandResources
        AlignStream(bw, ms);
        bw.Write(60); // accelerometerFrequency
        WriteAlignedString(bw, ms, companyName);
        WriteAlignedString(bw, ms, productName);

        // defaultCursor (PPtr), cursorHotspot (Vec2), m_SplashScreenBackgroundColor (Color4)
        bw.Write(0);
        bw.Write(0L);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(1f);

        // m_ShowUnitySplashScreen, m_ShowUnitySplashLogo
        bw.Write((byte)1);
        bw.Write((byte)1);
        AlignStream(bw, ms);

        // Splash overlay and animation parameters
        bw.Write(0.33f);
        bw.Write(1);
        bw.Write(1);
        bw.Write(0);
        bw.Write(1f);
        bw.Write(1f);
        bw.Write(1f);
        bw.Write(1f);

        // Landscape/portrait background UVs (2 * Rectf = 32 bytes)
        for (int i = 0; i < 8; i++)
        {
            bw.Write(i % 4 >= 2 ? 1f : 0f);
        }

        // m_SplashScreenLogos (empty)
        bw.Write(0);

        for (int i = 0; i < trailingPptrs.Length; i++)
        {
            bw.Write(trailingPptrs[i].FileId);
            bw.Write(trailingPptrs[i].PathId);
        }

        bw.Write(defaultScreenWidth);
        bw.Write(defaultScreenHeight);
        bw.Write(defaultScreenWidthWeb);
        bw.Write(defaultScreenHeightWeb);
        bw.Write(stereoRenderingPath);
        bw.Write(activeColorSpace);
        bw.Flush();
        return ms.ToArray();

        static void WriteAlignedString(BinaryWriter writer, MemoryStream stream, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            writer.Write(utf8.Length);
            writer.Write(utf8);
            AlignStream(writer, stream);
        }

        static void AlignStream(BinaryWriter writer, MemoryStream stream)
        {
            while ((stream.Position & 3) != 0)
            {
                writer.Write((byte)0);
            }
        }
    }

    private static VulkanContextCapabilities CreateVulkanCaps(bool bc, bool etc2, bool astc) =>
        new(
            ApiMajor: 1,
            ApiMinor: 2,
            ApiPatch: 0,
            DeviceName: "SyntheticVulkan",
            VendorId: 0,
            DeviceId: 0,
            DeviceType: VulkanApi.VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU,
            IsSoftwareRenderer: false,
            SupportsCompute: true,
            SupportsGeometryShader: true,
            SupportsTessellationShader: true,
            SupportsDepthClamp: true,
            SupportsAnisotropy: true,
            MaxAnisotropy: 16f,
            SupportsTextureCompressionBc: bc,
            DrawIndirectCount: false,
            AsyncCompute: false,
            BindlessTextures: false,
            MultiDrawIndirect: false,
            DrawIndirectFirstInstance: false,
            SupportsIndependentBlend: true,
            SupportsFragmentStoresAndAtomics: true,
            SupportsMirrorClampToEdge: true,
            MaxColorAttachments: 8,
            MaxMsaaSamples: 4,
            SupportsD24UnormS8Uint: true,
            SupportsD32SfloatS8Uint: true,
            SupportsD32Sfloat: true,
            SupportsR5G6B5: true,
            SupportsB4G4R4A4: true,
            SupportsR4G4B4A4: true,
            SupportsTextureCompressionEtc2: etc2,
            SupportsTextureCompressionAstcLdr: astc);

    private static OpenGlContextCapabilities CreateOpenGlCaps(bool s3tc, bool rgtc, bool bptc, bool etc2, bool astc) =>
        new(
            MajorVersion: 4,
            MinorVersion: 5,
            Vendor: "SyntheticVendor",
            Renderer: "SyntheticRenderer",
            VersionString: "4.5 Core",
            ContextApi: "Synthetic",
            IsSoftwareRenderer: false,
            SupportsClipControl: true,
            SupportsVertexLayerSelect: true,
            SupportsCompute: true,
            SupportsImageLoadStore: true,
            SupportsShaderStorageBuffer: true,
            SupportsTessellation: true,
            SupportsCopyImage: true,
            SupportsClearTexture: true,
            SupportsS3tc: s3tc,
            SupportsRgtc: rgtc,
            SupportsBptc: bptc,
            SupportsAnisotropy: true,
            SupportsMirrorClampToEdge: true,
            MaxMsaaSamples: 4,
            MaxAnisotropy: 16f,
            MaxFragmentShaderStorageBlocks: 8)
        {
            SupportsEtc2 = etc2,
            SupportsAstcLdr = astc
        };
}
