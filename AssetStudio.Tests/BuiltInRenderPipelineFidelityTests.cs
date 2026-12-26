#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class BuiltInRenderPipelineFidelityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static ShaderPreviewBackendKind[] GetRequiredAndAvailableBackends()
    {
        var backends = new List<ShaderPreviewBackendKind>();
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            backends.Add(ShaderPreviewBackendKind.Direct3D11);
        }
        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan))
        {
            backends.Add(ShaderPreviewBackendKind.Vulkan);
        }
        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL))
        {
            backends.Add(ShaderPreviewBackendKind.OpenGL);
        }
        Assert.NotEmpty(backends);
        return backends.ToArray();
    }

    [Fact]
    public void BuiltInShaderFamilies_ClassifyAndInferKeywordsAcrossAllTwelveFamilies()
    {
        Assert.Equal(ShaderPreviewSubFamily.BuiltInStandard, MaterialPbrApproximationResolver.ClassifySubFamily("Standard").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInStandardSpecular, MaterialPbrApproximationResolver.ClassifySubFamily("Standard (Specular setup)").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Unlit/Texture").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Unlit/Color").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Unlit/Transparent").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Unlit/Transparent Cutout").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Mobile/Unlit (Supports Lightmap)").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInLegacyOrMobile, MaterialPbrApproximationResolver.ClassifySubFamily("Legacy Shaders/Diffuse").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInLegacyOrMobile, MaterialPbrApproximationResolver.ClassifySubFamily("Legacy Shaders/Specular").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInLegacyOrMobile, MaterialPbrApproximationResolver.ClassifySubFamily("Legacy Shaders/Bumped Specular").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInLegacyOrMobile, MaterialPbrApproximationResolver.ClassifySubFamily("Mobile/Diffuse").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInLegacyOrMobile, MaterialPbrApproximationResolver.ClassifySubFamily("Mobile/Bumped Specular").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInParticles, MaterialPbrApproximationResolver.ClassifySubFamily("Particles/Standard Unlit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInParticles, MaterialPbrApproximationResolver.ClassifySubFamily("Particles/Standard Surface").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInParticles, MaterialPbrApproximationResolver.ClassifySubFamily("Legacy Shaders/Particles/Additive").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.BuiltInParticles, MaterialPbrApproximationResolver.ClassifySubFamily("Mobile/Particles/Additive").SubFamily);

        var skyboxClass = MaterialPbrApproximationResolver.ClassifySubFamily("Skybox/Procedural");
        Assert.Equal(ShaderPreviewSubFamily.CustomUnlit, skyboxClass.SubFamily);
        Assert.Equal("Built-in Skybox", skyboxClass.Label);
        Assert.Equal(ShaderPreviewSubFamily.CustomUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Skybox/Cubemap").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.CustomUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Skybox/6 Sided").SubFamily);

        Assert.True(Scene3DSceneBuilder.IsAdditionalUnlitShaderName("Mobile/Unlit (Supports Lightmap)"));
        Assert.True(Scene3DSceneBuilder.IsAdditionalUnlitShaderName("Legacy Shaders/Particles/Additive"));
        Assert.True(Scene3DSceneBuilder.IsAdditionalUnlitShaderName("Mobile/Particles/Alpha Blended"));
        Assert.True(Scene3DSceneBuilder.IsAdditionalUnlitShaderName("Particles/Standard Unlit"));
        Assert.False(Scene3DSceneBuilder.IsAdditionalUnlitShaderName("Particles/Standard Surface"));

        Assert.False(Scene3DSceneBuilder.InferIsVertexColorMaterial("Mobile/VertexLit"));
        Assert.True(Scene3DSceneBuilder.InferIsVertexColorMaterial("Legacy Shaders/Particles/Additive"));
        Assert.True(Scene3DSceneBuilder.InferIsVertexColorMaterial("Mobile/Particles/Additive"));

        Assert.Contains("_ALPHATEST_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_ALPHABLEND_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_ALPHAPREMULTIPLY_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_ALPHAMODULATE_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_FADING_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_COLOROVERLAY_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_COLORCOLOR_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_COLORADDSUBDIFF_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);

        string[] optionalMapKeywords =
        [
            "_NORMALMAP", "_METALLICGLOSSMAP", "_SPECGLOSSMAP", "_PARALLAXMAP",
            "_EMISSION", "_DETAIL_MULX2", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A",
            "_TERRAIN_NORMAL_MAP", "_MASKMAP"
        ];
        foreach (string optionalKw in optionalMapKeywords)
        {
            Assert.DoesNotContain(optionalKw, (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        }

        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        string[] standardKeywords =
        [
            "_ALPHATEST_ON", "_ALPHABLEND_ON", "_ALPHAPREMULTIPLY_ON", "_ALPHAMODULATE_ON",
            "_NORMALMAP", "_METALLICGLOSSMAP", "_SPECGLOSSMAP", "_PARALLAXMAP", "_EMISSION",
            "_DETAIL_MULX2", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", "_FADING_ON",
            "_COLOROVERLAY_ON", "_COLORCOLOR_ON", "_COLORADDSUBDIFF_ON", "_TERRAIN_NORMAL_MAP", "_MASKMAP"
        ];
        var standardPass = new SyntheticPassDef(
            "FORWARD",
            "ForwardBase",
            new ShaderPreviewState(),
            VertexVariants: standardKeywords.Select(k => (new[] { k }, emptyStage)).Prepend((Array.Empty<string>(), emptyStage)).ToArray(),
            PixelVariants: standardKeywords.Select(k => (new[] { k }, emptyStage)).Prepend((Array.Empty<string>(), emptyStage)).ToArray());
        var standardSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [standardPass]);
        var standardReader = new SyntheticShaderPreviewReader("Standard", [standardSub]);
        var specReader = new SyntheticShaderPreviewReader("Standard (Specular setup)", [standardSub]);

        var boundTex = MakeBoundTexEnv();
        var emptyTex = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        var fullSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal)
        {
            ["_BumpMap"] = boundTex,
            ["_MetallicGlossMap"] = boundTex,
            ["_SpecGlossMap"] = boundTex,
            ["_ParallaxMap"] = boundTex,
            ["_EmissionMap"] = boundTex,
            ["_DetailAlbedoMap"] = boundTex
        };

        var opaqueMat = CreateSyntheticMaterial([]);
        var modeKw = new HashSet<string>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(
            standardReader, standardSub, opaqueMat, modeKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_Mode"] = NumericsVector4.Zero },
            emptyTex, linearColorSpace: true);
        Assert.DoesNotContain("_ALPHATEST_ON", (IReadOnlySet<string>)modeKw);
        Assert.DoesNotContain("_ALPHABLEND_ON", (IReadOnlySet<string>)modeKw);
        Assert.DoesNotContain("_ALPHAPREMULTIPLY_ON", (IReadOnlySet<string>)modeKw);

        var cutoutKw = new HashSet<string>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(
            standardReader, standardSub, opaqueMat, cutoutKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_Mode"] = new(1f, 0f, 0f, 0f),
                ["_SmoothnessTextureChannel"] = new(1f, 0f, 0f, 0f)
            },
            fullSlots, linearColorSpace: true);
        Assert.Contains("_ALPHATEST_ON", (IReadOnlySet<string>)cutoutKw);
        Assert.Contains("_NORMALMAP", (IReadOnlySet<string>)cutoutKw);
        Assert.Contains("_METALLICGLOSSMAP", (IReadOnlySet<string>)cutoutKw);
        Assert.Contains("_PARALLAXMAP", (IReadOnlySet<string>)cutoutKw);
        Assert.Contains("_EMISSION", (IReadOnlySet<string>)cutoutKw);
        Assert.Contains("_DETAIL_MULX2", (IReadOnlySet<string>)cutoutKw);
        Assert.Contains("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", (IReadOnlySet<string>)cutoutKw);

        var specKw = new HashSet<string>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(
            specReader, standardSub, opaqueMat, specKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_Mode"] = NumericsVector4.Zero },
            fullSlots, linearColorSpace: true);
        Assert.Contains("_SPECGLOSSMAP", (IReadOnlySet<string>)specKw);

        var fadeKw = new HashSet<string>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(
            standardReader, standardSub, opaqueMat, fadeKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_Mode"] = new(2f, 0f, 0f, 0f) },
            emptyTex, linearColorSpace: true);
        Assert.Contains("_ALPHABLEND_ON", (IReadOnlySet<string>)fadeKw);

        var premulKw = new HashSet<string>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(
            standardReader, standardSub, opaqueMat, premulKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_Mode"] = new(3f, 0f, 0f, 0f) },
            emptyTex, linearColorSpace: true);
        Assert.Contains("_ALPHAPREMULTIPLY_ON", (IReadOnlySet<string>)premulKw);

        var explicitAuthorMat = CreateSyntheticMaterial(["_EMISSION"], invalidKeywords: ["_NORMALMAP"]);
        var authorKw = new HashSet<string>(explicitAuthorMat.m_ValidKeywords, StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureKeywords(
            standardReader, standardSub, explicitAuthorMat, authorKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_Mode"] = new(1f, 0f, 0f, 0f) },
            fullSlots, linearColorSpace: true);
        Assert.Contains("_EMISSION", (IReadOnlySet<string>)authorKw);
        Assert.DoesNotContain("_ALPHATEST_ON", (IReadOnlySet<string>)authorKw);
        Assert.DoesNotContain("_NORMALMAP", (IReadOnlySet<string>)authorKw);
        Assert.DoesNotContain("_METALLICGLOSSMAP", (IReadOnlySet<string>)authorKw);

        var diffuseSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "MatteDiffuse", "Legacy Shaders/Diffuse",
            new Dictionary<string, Color>(StringComparer.Ordinal),
            new Dictionary<string, float>(StringComparer.Ordinal),
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            renderQueue: -1);
        Assert.Equal(1f, diffuseSurface.Roughness, 4);

        var legacySpecSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "BumpedSpec", "Legacy Shaders/Bumped Specular",
            new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                ["_SpecColor"] = new(0.8f, 0.4f, 0.2f, 1f)
            },
            new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["_Shininess"] = 0.25f
            },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            renderQueue: -1);
        Assert.Equal(MaterialPbrWorkflow.SpecularGlossiness, legacySpecSurface.Workflow);
        Assert.Equal(0.8f, legacySpecSurface.SpecularColor.X, 3);
        Assert.Equal(0.4f, legacySpecSurface.SpecularColor.Y, 3);
        Assert.Equal(0.2f, legacySpecSurface.SpecularColor.Z, 3);
        float expectedSmoothness = MathF.Sqrt(Math.Clamp(0.25f * 128f, 0f, 128f) / 128f);
        Assert.InRange(1f - legacySpecSurface.Roughness, expectedSmoothness - 0.12f, expectedSmoothness + 0.12f);
        Assert.DoesNotContain(legacySpecSurface.UnsupportedFeatures, static f => f.Contains("_ParallaxMap", StringComparison.OrdinalIgnoreCase));

        var bumpedParallaxSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "ParallaxMat", "Legacy Shaders/Bumped Specular",
            new Dictionary<string, Color>(StringComparer.Ordinal),
            new Dictionary<string, float>(StringComparer.Ordinal) { ["_Parallax"] = 0.02f },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal) { ["_ParallaxMap"] = boundTex },
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            renderQueue: -1);
        Assert.DoesNotContain(bumpedParallaxSurface.UnsupportedFeatures, static f => f.Contains("_ParallaxMap", StringComparison.OrdinalIgnoreCase));

        var legacySpecRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            "BumpedSpecRec", "Legacy Shaders/Bumped Specular",
            colors: new Dictionary<string, Color>(StringComparer.Ordinal) { ["_SpecColor"] = new(0.6f, 0.7f, 0.9f, 1f) },
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_Shininess"] = 0.5f },
            texEnvs: new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal) { ["_ParallaxMap"] = boundTex });
        Assert.DoesNotContain(legacySpecRec.UnsupportedFeatures, static d => d.Contains("_ParallaxMap", StringComparison.OrdinalIgnoreCase));

        var skyboxDoc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            "ProcSky", "Skybox/Procedural",
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_SunSize"] = 0.04f });
        Assert.NotEqual(MaterialFidelityLevel.Unsupported, skyboxDoc.OverallFidelity);

        string[] particleShaders =
        [
            "Legacy Shaders/Particles/Additive",
            "Legacy Shaders/Particles/Additive (Soft)",
            "Legacy Shaders/Particles/Multiply",
            "Legacy Shaders/Particles/Alpha Blended Premultiply"
        ];
        foreach (string particleShader in particleShaders)
        {
            var rec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
                particleShader, particleShader,
                floats: new Dictionary<string, float>(StringComparer.Ordinal));
            var fb = ScenePbrMaterials.BuildFallbackPbrMaterialData(CreateRenderItem(particleShader, rec), null, null, null);
            Assert.Equal(false, fb.ZWrite);
            if (particleShader.Contains("Additive", StringComparison.Ordinal))
            {
                Assert.True(fb.IsAdditiveBlend, $"Expected additive blend flag for '{particleShader}'.");
            }
            else if (particleShader.Contains("Multiply", StringComparison.Ordinal))
            {
                Assert.True(fb.IsMultiplyBlend, $"Expected multiply blend flag for '{particleShader}'.");
            }
            else if (particleShader.Contains("Premultiply", StringComparison.Ordinal))
            {
                Assert.True(fb.IsPremultipliedAlpha, $"Expected premultiplied alpha flag for '{particleShader}'.");
            }
        }

        var cutoutBackRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            "CutoutBack", "Standard",
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_Mode"] = 1f, ["_Cull"] = 2f },
            keywords: ["_ALPHATEST_ON"]);
        var cutoutBackFb = ScenePbrMaterials.BuildFallbackPbrMaterialData(
            CreateRenderItem("Standard", cutoutBackRec, alphaMode: 1, isDoubleSided: false), null, null, null);
        Assert.Equal(ShaderPreviewCull.Back, cutoutBackFb.CullMode);
        Assert.False(cutoutBackFb.IsDoubleSided);

        var cutoutMat = CreateSyntheticMaterial(["_ALPHATEST_ON"], floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_Mode"] = 1f, ["_Cull"] = 2f });
        Scene3DSceneBuilder.InspectMaterialShaderSurfaceState(
            cutoutMat,
            resolvedShader: null,
            materialTags: new Dictionary<string, string>(StringComparer.Ordinal) { ["RenderType"] = "TransparentCutout" },
            customRenderQueue: 2450,
            out bool hasCutoutTag,
            out bool hasTransparentTag,
            out _,
            out _,
            out bool shaderCullOff,
            new Dictionary<string, float>(StringComparer.Ordinal) { ["_Cull"] = 2f });
        Assert.True(hasCutoutTag);
        Assert.False(hasTransparentTag);
        Assert.False(shaderCullOff);
    }

    [Fact]
    public void RenderQueueAndShaderPassFilter_PreservesZeroQueueAppliesQueueOffsetAndFallbackStates()
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["Queue"] = "Geometry" };
        var sub = new ShaderPreviewSubShader(tags, "", []);

        var zeroMat = CreateSyntheticMaterial([], customRenderQueue: 0);
        Assert.Equal(0, ShaderPassFilter.ResolveRenderQueue(zeroMat, sub));

        var unsetMatWithFloatOffset = CreateSyntheticMaterial(
            [], customRenderQueue: -1,
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_QueueOffset"] = 15f });
        Assert.Equal(2015, ShaderPassFilter.ResolveRenderQueue(unsetMatWithFloatOffset, sub));

        var unsetMatWithValueOffset = CreateSyntheticMaterial([], customRenderQueue: -1);
        Assert.Equal(2025, ShaderPassFilter.ResolveRenderQueue(
            unsetMatWithValueOffset, sub,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_QueueOffset"] = new(25f, 0f, 0f, 0f) }));

        var zeroRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            "ZeroQueue", "Standard",
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_Cull"] = 1f, ["_ZWrite"] = 0f, ["_ColorMask"] = 1f },
            renderQueue: 0);
        var zeroFb = ScenePbrMaterials.BuildFallbackPbrMaterialData(CreateRenderItem("Standard", zeroRec), null, null, null);
        Assert.Equal(0, zeroFb.RenderQueue);
        Assert.Equal(ShaderPreviewCull.Front, zeroFb.CullMode);
        Assert.Equal(false, zeroFb.ZWrite);
        Assert.Equal((byte)1, zeroFb.ColorMask);

        var offsetRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            "OffsetQueue", "Standard",
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_QueueOffset"] = 10f },
            renderQueue: -1);
        var offsetFb = ScenePbrMaterials.BuildFallbackPbrMaterialData(CreateRenderItem("Standard", offsetRec), null, null, null);
        Assert.Equal(2010, offsetFb.RenderQueue);
    }

    [Fact]
    public void TerrainPreviewAndLoader_SupportsUnity55PlusSpecularHolesMixedNormalsAndGracefulAddPass()
    {
        Assert.Equal(TerrainPreviewPass.Surface, TerrainShaderPreview.Find("Nature/Terrain/Standard"));
        Assert.Equal(TerrainPreviewPass.Surface, TerrainShaderPreview.Find("Nature/Terrain/Diffuse"));
        Assert.Equal(TerrainPreviewPass.Surface, TerrainShaderPreview.Find("Nature/Terrain/Specular"));
        Assert.Equal(TerrainPreviewPass.Basemap, TerrainShaderPreview.Find("Hidden/TerrainEngine/Splatmap/Specular-BaseGen"));
        Assert.Equal(TerrainPreviewPass.AdditionalLayers, TerrainShaderPreview.Find("Hidden/TerrainEngine/Splatmap/Specular-AddPass"));

        var terrainReader = new SyntheticShaderPreviewReader("Nature/Terrain/Specular", []);
        var unity55Shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        unity55Shader.version = [5, 5, 0];
        var unity54Shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        unity54Shader.version = [5, 4, 0];

        var ctx55 = new ShaderPreparationContext(
            unity55Shader, terrainReader, null, static (_, _) => { }, static _ => null,
            CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), null, false, null, null, false, false);
        ShaderIdentificationStage.Execute(ctx55);
        Assert.Equal(TerrainPreviewPass.Surface, ctx55.TerrainPass);

        var ctx54 = new ShaderPreparationContext(
            unity54Shader, terrainReader, null, static (_, _) => { }, static _ => null,
            CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), null, false, null, null, false, false);
        ShaderIdentificationStage.Execute(ctx54);
        Assert.Null(ctx54.TerrainPass);

        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        var terrainKwPass = new SyntheticPassDef(
            "FORWARD", "ForwardBase", new ShaderPreviewState(),
            VertexVariants: [([], emptyStage), (["_TERRAIN_NORMAL_MAP", "_NORMALMAP"], emptyStage)],
            PixelVariants: [([], emptyStage), (["_TERRAIN_NORMAL_MAP", "_NORMALMAP"], emptyStage)]);
        var terrainSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.Ordinal), "", [terrainKwPass]);
        var terrainKwReader = new SyntheticShaderPreviewReader("Nature/Terrain/Standard", [terrainSub]);
        var kwCtx = new ShaderPreparationContext(
            unity55Shader, terrainKwReader, null, static (_, _) => { }, static _ => null,
            CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), null, false, null, null, false, false)
        {
            SubShader = terrainSub,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            TerrainMesh = new TerrainPreviewMesh([], [], [], []),
            LinearColorSpace = true
        };
        kwCtx.Textures["_Normal0"] = CreateSolidPreviewTexture(1, 1, 128, 128, 255, 255);
        KeywordResolutionStage.Execute(kwCtx);
        Assert.Contains("_TERRAIN_NORMAL_MAP", (IReadOnlySet<string>)kwCtx.EnabledKeywords);

        string tempDir = Path.Combine(Path.GetTempPath(), $"assetstudio-terrain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            RunModernTerrainHolesAndMixedNormalsCheck(tempDir);
            RunLegacyUnity55SplatsCheck(tempDir);
            RunTerrainLoaderMissingAddPassGracefulCheck();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BuiltInAuxiliaryPassesAndHelpers_PrepareVariantsSpotMatrixCookieRgbMAndCameraTextures()
    {
        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        var fwdBase = new SyntheticPassDef("FORWARD", "ForwardBase", new ShaderPreviewState(),
            [(["DIRECTIONAL"], emptyStage)], [(["DIRECTIONAL"], emptyStage)]);
        var fwdAdd1 = new SyntheticPassDef("FORWARD_DELTA", "ForwardAdd",
            new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One },
            [(["POINT"], emptyStage), (["SPOT"], emptyStage), (["DIRECTIONAL"], emptyStage)],
            [(["POINT"], emptyStage), (["SPOT", "SPOT_COOKIE"], emptyStage), (["DIRECTIONAL"], emptyStage)]);
        var fwdAdd2 = new SyntheticPassDef("FORWARD_DELTA_EXTRA", "ForwardAdd",
            new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One },
            [(["POINT"], emptyStage)], [(["POINT"], emptyStage)]);
        var shadow1 = new SyntheticPassDef("ShadowCaster", "ShadowCaster", new ShaderPreviewState(),
            [(["SHADOWS_DEPTH"], emptyStage)], [(["SHADOWS_DEPTH"], emptyStage)]);
        var shadow2 = new SyntheticPassDef("ShadowCasterExtra", "ShadowCaster", new ShaderPreviewState(),
            [(["SHADOWS_DEPTH"], emptyStage)], [(["SHADOWS_DEPTH"], emptyStage)]);
        var depthOnly = new SyntheticPassDef("DepthOnly", "DepthOnly", new ShaderPreviewState(),
            [([], emptyStage)], [([], emptyStage)]);
        var depthNormals = new SyntheticPassDef("DepthNormals", "DepthNormals", new ShaderPreviewState(),
            [([], emptyStage)], [([], emptyStage)]);

        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.Ordinal), "",
            [fwdBase, fwdAdd1, fwdAdd2, shadow1, shadow2, depthOnly, depthNormals]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/FullBuiltIn", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(
            reader, sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true) { ProjectLinearColorSpace = true });

        Assert.NotNull(scene.ForwardAddDraw);
        Assert.NotNull(scene.ForwardAddSpotDraw);
        Assert.Contains("SPOT", scene.ForwardAddSpotDraw!.Pass.Keywords);
        Assert.NotNull(scene.ForwardAddDirectionalDraw);
        Assert.Contains("DIRECTIONAL", scene.ForwardAddDirectionalDraw!.Pass.Keywords);
        Assert.NotNull(scene.AdditionalForwardAddDraws);
        Assert.NotEmpty(scene.AdditionalForwardAddDraws!);
        Assert.NotNull(scene.TypedAdditionalForwardAddDraws);
        Assert.Contains(scene.TypedAdditionalForwardAddDraws!, static d => d.Kind == LightType.Point);
        Assert.NotNull(scene.ShadowCasterDraw);
        Assert.NotNull(scene.AdditionalShadowCasterDraws);
        Assert.Single(scene.AdditionalShadowCasterDraws!);
        Assert.NotNull(scene.DepthOnlyDraw);
        Assert.NotNull(scene.DepthNormalsDraw);

        var spotMatrix = BuiltInRenderPipelineProvider.BuildSpotWorldToLightMatrix(
            lightPosRH: new NumericsVector3(0f, 0f, 4f),
            lightDirRH: new NumericsVector3(0f, 0f, -1f),
            range: 20f,
            spotAngleDegrees: 60f);
        var centerClip = NumericsVector4.Transform(new NumericsVector4(0f, 0f, 0f, 1f), spotMatrix);
        Assert.True(centerClip.Z > 0f && centerClip.W > 0f);
        var centerUv = new NumericsVector2(centerClip.X / centerClip.W + 0.5f, centerClip.Y / centerClip.W + 0.5f);
        Assert.InRange(centerUv.X, 0.49f, 0.51f);
        Assert.InRange(centerUv.Y, 0.49f, 0.51f);

        float edgeX = 4f * MathF.Tan(30f * MathF.PI / 180f);
        var edgeClip = NumericsVector4.Transform(new NumericsVector4(edgeX, 0f, 0f, 1f), spotMatrix);
        float edgeU = edgeClip.X / edgeClip.W + 0.5f;
        Assert.True(MathF.Abs(edgeU - 1f) < 0.02f || MathF.Abs(edgeU) < 0.02f);

        var outsideClip = NumericsVector4.Transform(new NumericsVector4(edgeX * 2f, 0f, 0f, 1f), spotMatrix);
        float outsideU = outsideClip.X / outsideClip.W + 0.5f;
        Assert.True(outsideU < 0f || outsideU > 1f);

        var cookie = BuiltInRenderPipelineProvider.CreateDefaultSpotCookieTexture();
        Assert.Equal(64, cookie.Width);
        Assert.Equal(64, cookie.Height);
        Assert.Equal(255, cookie.Pixels[(32 * 64 + 32) * 4]);
        Assert.Equal(0, cookie.Pixels[0]);

        AssertVec4Near(new(34.493242f, 2.2f, 0f, 1f), BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: true, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new(5.0f, 1.0f, 0f, 0f), BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: true, linearColorSpace: false), 1e-5f);
        AssertVec4Near(new(4.5947938f, 1.0f, 0f, 0f), BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: false, linearColorSpace: true), 1e-5f);
        AssertVec4Near(new(2.0f, 1.0f, 0f, 0f), BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: false, linearColorSpace: false), 1e-5f);

        var camTexScene = BuildCameraTextureSamplingBuiltInMaterial();
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, camTexScene);
        AddUnitQuadMesh(renderer, 1);
        var env = CreateBuiltInLinearEnv();
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye);
        var frame = renderer.Render(
            [new Scene3DShaderDraw(0, 1, 1, NumericsMatrix4x4.Identity, 4f)],
            view, projection, eye, 64, 64, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false },
            lighting, near, far);
        Assert.True(renderer.LastFrameDrawCallCount >= 1);
        Assert.Equal(64 * 64 * 4, frame.RgbaPixels.Length);
    }

    [Fact]
    public void BuiltInDxbcShaders_TranslateCleanlyToSpirVAndGlsl_AndPassRealSpirVVal()
    {
        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        var deferredPassDef = new SyntheticPassDef("DEFERRED", "Deferred", new ShaderPreviewState(),
            [([], emptyStage)], [([], emptyStage)]);
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.Ordinal), "", [deferredPassDef]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/DeferredResolveTest", [sub]);
        var preparedPass = reader.PreparePass(sub, deferredPassDef, new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, NumericsVector4>());
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new(0.2f, 0.5f, 0.7f)), NumericsVector3.One);
        var postOps = BuiltInRenderPipelineProvider.Instance.PostProcessOperations(
            reader, sub,
            [new ShaderPreviewDraw(preparedPass, light)],
            [light],
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            renderSize: 128);
        Assert.Equal(2, postOps.Count);
        var resolveDraw = Assert.IsType<ShaderPreviewDraw>(postOps[1]);
        Assert.Equal(BuiltInRenderPipelineProvider.DeferredResolvePassName, resolveDraw.Pass.PassName);
        Assert.Contains(resolveDraw.Pass.Fragment.Textures, static t => t.Name == "_GBuffer1");
        Assert.Contains(resolveDraw.Pass.Fragment.Buffers[0].Parameters, static p => p.Name == "_WorldSpaceCameraPos");
        Assert.Contains(resolveDraw.Pass.Fragment.Buffers[0].Parameters, static p => p.Name == "unity_AmbientSky");
        Assert.Contains(resolveDraw.Pass.Fragment.Buffers[0].Parameters, static p => p.Name == "unity_AmbientEquator");
        Assert.Contains(resolveDraw.Pass.Fragment.Buffers[0].Parameters, static p => p.Name == "unity_AmbientGround");

        var sceneResolveField = typeof(D3D11ShaderPreviewRenderer.SceneRenderer)
            .GetField("BuiltInSceneDeferredResolvePsBytecode", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(sceneResolveField);
        var sceneResolveLazy = Assert.IsType<Lazy<byte[]>>(sceneResolveField!.GetValue(null));

        (string Name, byte[] VertexDxbc, byte[] PixelDxbc)[] targets =
        [
            ("BuiltInPreviewDeferredResolvePs", resolveDraw.Pass.Vertex.Bytecode, resolveDraw.Pass.Fragment.Bytecode),
            ("BuiltInSceneDeferredResolvePs", SceneRendererBuiltinShaders.FullscreenVs, sceneResolveLazy.Value),
            ("FallbackPbrPs", SceneRendererBuiltinShaders.FallbackPbrVs, SceneRendererBuiltinShaders.FallbackPbrPs)
        ];

        var glslProfile = new GlslTargetProfile(430, true, true, true, true, true, true);
        foreach (var (name, vsBytes, psBytes) in targets)
        {
            AssertValidDxbcHeader(name, psBytes);

            var parsedPs = DxbcParser.Parse(psBytes);
            byte[] spv1 = VulkanDxbcToSpirVTranslator.Translate(parsedPs, VulkanShaderTargetProfile.DefaultVulkan11);
            byte[] spv2 = VulkanDxbcToSpirVTranslator.Translate(parsedPs, VulkanShaderTargetProfile.DefaultVulkan11);
            Assert.True(spv1.AsSpan().SequenceEqual(spv2), $"{name}: non-deterministic SPIR-V output.");
            Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(spv1.AsSpan(0, 4)));

            bool isValid = SpirVExternalValidator.TryValidateWithSpirVVal(spv1, "vulkan1.1", out string? diagnostics, out bool toolAvailable);
            Assert.True(toolAvailable, $"spirv-val must be installed and available to validate {name}.");
            Assert.True(isValid, $"spirv-val failed for {name}: {diagnostics}");

            var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vsBytes, psBytes, glslProfile));
            Assert.NotNull(glsl.Vertex);
            Assert.NotNull(glsl.Fragment);
            Assert.Contains("gl_Position", glsl.Vertex!.GlslSource, StringComparison.Ordinal);
            Assert.Contains("void main()", glsl.Fragment!.GlslSource, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuiltInLinearForwardAdd_UnlimitedLightsSpotConeDirectionalAndTransparent_RenderOnGpuBackends()
    {
        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var env = CreateBuiltInLinearEnv();
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var opaqueMat = BuildBuiltInForwardAddTestMaterial("Synthetic/BuiltInLinearForwardAddOpaque", transparent: false);
        var transparentMat = BuildBuiltInForwardAddTestMaterial("Synthetic/BuiltInLinearForwardAddTransparent", transparent: true);

        var quadWorld = NumericsMatrix4x4.CreateScale(2.0f, 1.4f, 1f);
        Scene3DShaderDraw[] opaqueDraw = [new(0, 1, 1, quadWorld, 4.5f)];
        Scene3DShaderDraw[] transparentDraw = [new(0, 2, 1, quadWorld, 4.5f)];

        var fourPointLights = new List<Scene3DLightInfo>
        {
            new("P1", LightType.Point, new(-0.5f, 0f, 1.0f), new(1f, 0f, 0f), 0.35f, 20f, true),
            new("P2", LightType.Point, new( 0.5f, 0f, 1.0f), new(1f, 0f, 0f), 0.35f, 20f, true),
            new("P3", LightType.Point, new( 0f,  0.5f, 1.0f), new(1f, 0f, 0f), 0.35f, 20f, true),
            new("P4", LightType.Point, new( 0f, -0.5f, 1.0f), new(1f, 0f, 0f), 0.35f, 20f, true)
        };
        var sixPointLights = new List<Scene3DLightInfo>(fourPointLights)
        {
            new("P5", LightType.Point, new(-0.2f, 0f, 1.0f), new(0f, 0f, 1f), 0.55f, 20f, true),
            new("P6", LightType.Point, new( 0.2f, 0f, 1.0f), new(0f, 0f, 1f), 0.55f, 20f, true)
        };
        var spotLightOnly = new List<Scene3DLightInfo>
        {
            new("SpotLeft", LightType.Spot, new(1.2f, 0f, 2.5f), new(0f, 1f, 0f), 1.5f, 20f, true,
                DirectionRH: new NumericsVector3(0f, 0f, -1f), SpotAngle: 35f, InnerSpotAngle: 20f)
        };
        var extraDirOnly = new List<Scene3DLightInfo>
        {
            new("DirExtra", LightType.Directional, new(0f, 0f, 0f), new(0f, 0.8f, 0.8f), 0.6f, 0f, true,
                DirectionRH: new NumericsVector3(0f, 0f, -1f))
        };
        var combinedSix = new List<Scene3DLightInfo>(fourPointLights)
        {
            spotLightOnly[0],
            extraDirOnly[0]
        };

        var darkSun = new Scene3DLightInfo("DarkSun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.Zero, 1f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), IsSun: true);

        foreach (var backend in GetRequiredAndAvailableBackends())
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMaterial(1, opaqueMat);
            renderer.AddMaterial(2, transparentMat);
            AddUnitQuadMesh(renderer, 1);

            byte[] RenderWithLights(Scene3DShaderDraw[] draws, IReadOnlyList<Scene3DLightInfo> additional)
            {
                var all = new List<Scene3DLightInfo> { darkSun };
                all.AddRange(additional);
                var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(all, true, env, eye);
                return renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray();
            }

            var (cx, cy) = ProjectWorldToPixel(new(0f, 0f, 0f), view, projection, size, size);
            var (lx, ly) = ProjectWorldToPixel(new(-1.2f, 0f, 0f), view, projection, size, size);
            var (rx, ry) = ProjectWorldToPixel(new( 1.2f, 0f, 0f), view, projection, size, size);

            var fourPixels = RenderWithLights(opaqueDraw, fourPointLights);
            var sixPixels = RenderWithLights(opaqueDraw, sixPointLights);
            var fourCenter = ReadPixel(fourPixels, size, cx, cy);
            var sixCenter = ReadPixel(sixPixels, size, cx, cy);
            Assert.True(fourCenter.R > 30, $"[{backend}] Built-in Linear ForwardAdd must illuminate red point lights, got {fourCenter}.");
            Assert.True(sixCenter.B > fourCenter.B + 40, $"[{backend}] Expected lights #5 and #6 to contribute blue beyond 4 lights; 4={fourCenter}, 6={sixCenter}.");

            var spotPixels = RenderWithLights(opaqueDraw, spotLightOnly);
            var spotInside = ReadPixel(spotPixels, size, lx, ly);
            var spotOutside = ReadPixel(spotPixels, size, rx, ry);
            Assert.True(spotInside.G > spotOutside.G + 80, $"[{backend}] Spot cone must illuminate inside ({spotInside}) and stay dark outside ({spotOutside}).");

            var dirPixels = RenderWithLights(opaqueDraw, extraDirOnly);
            var dirCenter = ReadPixel(dirPixels, size, cx, cy);
            Assert.True(dirCenter.G > 60 && dirCenter.B > 60, $"[{backend}] Additional directional ForwardAdd must boost quad, got {dirCenter}.");

            var combinedPixels = RenderWithLights(opaqueDraw, combinedSix);
            var combinedLeft = ReadPixel(combinedPixels, size, lx, ly);
            Assert.True(combinedLeft.R > 25 && combinedLeft.G > 80 && combinedLeft.B > 40,
                $"[{backend}] Six simultaneous additional lights must all contribute on opaque Built-in Linear quad, got {combinedLeft}.");

            var transNoAdd = RenderWithLights(transparentDraw, []);
            var transWithAdd = RenderWithLights(transparentDraw, combinedSix);
            var t0 = ReadPixel(transNoAdd, size, lx, ly);
            var t1 = ReadPixel(transWithAdd, size, lx, ly);
            Assert.True(t1.R > t0.R + 15 && t1.G > t0.G + 40,
                $"[{backend}] Transparent Built-in Linear quad must receive ForwardAdd; base={t0}, lit={t1}.");

            _output.WriteLine($"[{backend}] Linear ForwardAdd OK: 4={fourCenter}, 6={sixCenter}, spotIn={spotInside}, spotOut={spotOutside}, dir={dirCenter}, transBase={t0}, transAdd={t1}");
        }
    }

    [Fact]
    public void BuiltInForwardAdd_WithDenseColoredFog_ForcesBlackFogAndDoesNotAccumulate()
    {
        const int size = 96;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" },
            FogEnabled = true,
            FogMode = 1,
            FogColor = new(1f, 0f, 1f),
            LinearFogStart = 0.5f,
            LinearFogEnd = 20f
        };
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = true,
            EnableGpuOcclusionCulling = false
        };
        var mat = BuildBuiltInForwardAddFogTestMaterial();
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(2f, 2f, 1f), 4.5f)];
        var zeroMain = new Scene3DLightInfo("ZeroMain", LightType.Directional, NumericsVector3.Zero, NumericsVector3.Zero, 0f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f));
        Scene3DLightInfo[] tinyLights =
        [
            new("Tiny1", LightType.Point, new(-0.2f, 0f, 1f), NumericsVector3.One, 0.001f, 20f, true),
            new("Tiny2", LightType.Point, new( 0.0f, 0f, 1f), NumericsVector3.One, 0.001f, 20f, true),
            new("Tiny3", LightType.Point, new( 0.2f, 0f, 1f), NumericsVector3.One, 0.001f, 20f, true)
        ];

        foreach (var backend in GetRequiredAndAvailableBackends())
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMaterial(1, mat);
            AddUnitQuadMesh(renderer, 1);

            var l0 = Scene3DSceneBuilder.ComputeEffectiveLighting([zeroMain], true, env, eye);
            var l3 = Scene3DSceneBuilder.ComputeEffectiveLighting([zeroMain, .. tinyLights], true, env, eye);
            var p0 = ReadPixel(renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, l0, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
            var p3 = ReadPixel(renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, l3, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);

            Assert.True(p0.R > 80 && p0.B > 80, $"[{backend}] Expected base fog contribution, got {p0}.");
            Assert.InRange(Math.Abs(p3.R - p0.R), 0, 2);
            Assert.InRange(Math.Abs(p3.G - p0.G), 0, 2);
            Assert.InRange(Math.Abs(p3.B - p0.B), 0, 2);
            _output.WriteLine($"[{backend}] ForwardAdd black fog OK: 0-lights={p0}, 3-lights={p3}");
        }
    }

    [Fact]
    public void BuiltInLinearShadowsScreen_SamplesScreenSpaceShadowMap_DarkensShadowedRegion()
    {
        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 6f);
        var env = CreateBuiltInLinearEnv();
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var receiverMat = BuildBuiltInLinearShadowsScreenMaterial();
        var casterMat = BuildShadowCasterOnlyMaterial();
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.One, 1.5f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), ShadowType: 1, ShadowStrength: 1f);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, env, eye);

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(3f, 2f, 1f), 6f, CastShadows: 0, ReceiveShadows: 1),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(1.4f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.5f, 0f, 2.2f), 3.8f, CastShadows: Renderer.ShadowCastingModeShadowsOnly, ReceiveShadows: 0)
        ];

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, receiverMat);
        renderer.AddMaterial(2, casterMat);
        AddUnitQuadMesh(renderer, 1);

        var pixels = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray();
        var (shadowX, shadowY) = ProjectWorldToPixel(new(-1.2f, 0f, 0f), view, projection, size, size);
        var (litX, litY) = ProjectWorldToPixel(new(1.2f, 0f, 0f), view, projection, size, size);
        var shadowPx = ReadPixel(pixels, size, shadowX, shadowY);
        var litPx = ReadPixel(pixels, size, litX, litY);

        Assert.True(litPx.R > shadowPx.R + 60, $"Expected SHADOWS_SCREEN lit region ({litPx}) brighter than shadowed region ({shadowPx}).");
        _output.WriteLine($"[D3D11] Built-in Linear SHADOWS_SCREEN OK: lit={litPx}, shadowed={shadowPx}");
    }

    [Fact]
    public void BuiltInSceneDeferredResolve_LiveGpu_TestsOcclusionSpecularPointLightFogAndLdrLogEmission()
    {
        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var env = CreateBuiltInLinearEnv();
        var baseOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        AddUnitQuadMesh(renderer, 1);

        renderer.AddMaterial(1, BuildBuiltInDeferredMaterial("Synthetic/DefOccFull", new(0.8f, 0.8f, 0.8f, 1.0f), new(0.04f, 0.04f, 0.04f, 0.05f), new(0.5f, 0.5f, 1.0f, 1.0f), NumericsVector4.Zero, hdrOn: true));
        renderer.AddMaterial(2, BuildBuiltInDeferredMaterial("Synthetic/DefOccDark", new(0.8f, 0.8f, 0.8f, 0.25f), new(0.04f, 0.04f, 0.04f, 0.05f), new(0.5f, 0.5f, 1.0f, 1.0f), NumericsVector4.Zero, hdrOn: true));
        renderer.AddMaterial(3, BuildBuiltInDeferredMaterial("Synthetic/DefSpecHigh", new(0.2f, 0.2f, 0.2f, 1.0f), new(0.95f, 0.95f, 0.95f, 0.92f), new(0.5f, 0.5f, 1.0f, 1.0f), NumericsVector4.Zero, hdrOn: true));
        renderer.AddMaterial(4, BuildBuiltInDeferredMaterial("Synthetic/DefSpecMatte", new(0.2f, 0.2f, 0.2f, 1.0f), new(0.04f, 0.04f, 0.04f, 0.05f), new(0.5f, 0.5f, 1.0f, 1.0f), NumericsVector4.Zero, hdrOn: true));
        renderer.AddMaterial(5, BuildBuiltInDeferredMaterial("Synthetic/DefLdrLog", new(0f, 0f, 0f, 1f), new(0f, 0f, 0f, 0f), new(0.5f, 0.5f, 1.0f, 1.0f), new(MathF.Exp(-0.8f * MathF.Log(2f)), MathF.Exp(-0.2f * MathF.Log(2f)), MathF.Exp(-1.2f * MathF.Log(2f)), 1f), hdrOn: false));

        var ambientEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" },
            AmbientMode = 1,
            AmbientSkyColor = new(0.5f, 0.5f, 0.5f),
            AmbientEquatorColor = new(0.5f, 0.5f, 0.5f),
            AmbientGroundColor = new(0.5f, 0.5f, 0.5f),
            AmbientIntensity = 1f
        };
        var darkSun = new Scene3DLightInfo("DarkSun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.Zero, 1f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), IsSun: true);

        var occDraws = new Scene3DShaderDraw[]
        {
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.9f, 0f, 0f), 4.5f),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation( 0.9f, 0f, 0f), 4.5f)
        };
        var occPixels = renderer.Render(occDraws, view, projection, eye, size, size, 0f, CancellationToken.None, baseOpts,
            Scene3DSceneBuilder.ComputeEffectiveLighting([darkSun], true, ambientEnv, eye), near, far).RgbaPixels.ToArray();
        var occFull = ReadPixel(occPixels, size, ProjectWorldToPixel(new(-0.9f, 0f, 0f), view, projection, size, size).X, size / 2);
        var occDark = ReadPixel(occPixels, size, ProjectWorldToPixel(new( 0.9f, 0f, 0f), view, projection, size, size).X, size / 2);
        Assert.True(occFull.R > occDark.R + 25, $"Expected _GBuffer0.a occlusion=0.25 ({occDark}) darker than 1.0 ({occFull}).");

        var darkAmbientEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" },
            AmbientMode = 1,
            AmbientSkyColor = NumericsVector3.Zero,
            AmbientEquatorColor = NumericsVector3.Zero,
            AmbientGroundColor = NumericsVector3.Zero,
            AmbientIntensity = 0f
        };
        var specSun = new Scene3DLightInfo("SpecSun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.One, 2.0f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f));
        var specDraws = new Scene3DShaderDraw[]
        {
            new(0, 3, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.9f, 0f, 0f), 4.5f),
            new(1, 4, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation( 0.9f, 0f, 0f), 4.5f)
        };
        var specPixels = renderer.Render(specDraws, view, projection, eye, size, size, 0f, CancellationToken.None, baseOpts,
            Scene3DSceneBuilder.ComputeEffectiveLighting([specSun], true, darkAmbientEnv, eye), near, far).RgbaPixels.ToArray();
        var specHigh = ReadPixel(specPixels, size, ProjectWorldToPixel(new(-0.9f, 0f, 0f), view, projection, size, size).X, size / 2);
        var specMatte = ReadPixel(specPixels, size, ProjectWorldToPixel(new( 0.9f, 0f, 0f), view, projection, size, size).X, size / 2);
        Assert.True(specHigh.R > specMatte.R + 30, $"Expected high specular/smoothness ({specHigh}) brighter than matte ({specMatte}).");

        var pointLight = new Scene3DLightInfo("RedPoint", LightType.Point, new(1.2f, 0f, 1.0f), new(1f, 0.1f, 0.1f), 4f, 4.0f, true);
        var wideDraw = new Scene3DShaderDraw[] { new(0, 1, 1, NumericsMatrix4x4.CreateScale(2.4f, 1.4f, 1f), 4.5f) };
        var pointPixels = renderer.Render(wideDraw, view, projection, eye, size, size, 0f, CancellationToken.None, baseOpts,
            Scene3DSceneBuilder.ComputeEffectiveLighting([darkSun, pointLight], true, env, eye), near, far).RgbaPixels.ToArray();
        var leftLit = ReadPixel(pointPixels, size, ProjectWorldToPixel(new(-1.2f, 0f, 0f), view, projection, size, size).X, size / 2);
        var rightDark = ReadPixel(pointPixels, size, ProjectWorldToPixel(new( 1.2f, 0f, 0f), view, projection, size, size).X, size / 2);
        Assert.True(leftLit.R > rightDark.R + 40, $"Expected deferred additional point light to brighten left ({leftLit}) vs right ({rightDark}).");

        var fogEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" },
            FogEnabled = true,
            FogMode = 1,
            FogColor = new(0f, 0f, 1f),
            LinearFogStart = 2f,
            LinearFogEnd = 16f
        };
        var fogOpts = baseOpts with { EnableFog = true };
        var fogLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([specSun], true, fogEnv, eye);
        var nearPixels = renderer.Render([new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.4f, 1.4f, 1f), 4.5f)], view, projection, eye, size, size, 0f, CancellationToken.None, fogOpts, fogLighting, near, far).RgbaPixels.ToArray();
        var farPixels = renderer.Render([new(0, 1, 1, NumericsMatrix4x4.CreateScale(4.0f, 4.0f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, -14f), 18.5f)], view, projection, eye, size, size, 0f, CancellationToken.None, fogOpts, fogLighting, near, far).RgbaPixels.ToArray();
        var nearPx = ReadPixel(nearPixels, size, size / 2, size / 2);
        var farPx = ReadPixel(farPixels, size, size / 2, size / 2);
        Assert.True(farPx.B - farPx.R > nearPx.B - nearPx.R + 40, $"Expected dense blue fog to tint far deferred pixel ({farPx}) more than near ({nearPx}).");

        var ldrPixels = renderer.Render([new(0, 5, 1, NumericsMatrix4x4.CreateScale(1.5f, 1.5f, 1f), 4.5f)], view, projection, eye, size, size, 0f, CancellationToken.None, baseOpts,
            Scene3DSceneBuilder.ComputeEffectiveLighting([darkSun], true, darkAmbientEnv, eye), near, far).RgbaPixels.ToArray();
        var ldrPx = ReadPixel(ldrPixels, size, size / 2, size / 2);
        Assert.True(ldrPx.R > 160 && ldrPx.B > ldrPx.R && ldrPx.R > ldrPx.G, $"Expected LDR log-encoded _GBuffer3 decode near (0.8, 0.2, 1.2), got {ldrPx}.");
        _output.WriteLine($"[D3D11] Built-in Deferred OK: occFull={occFull}, occDark={occDark}, spec={specHigh}, matte={specMatte}, ptL={leftLit}, ptR={rightDark}, near={nearPx}, far={farPx}, ldrLog={ldrPx}");
    }

    [Fact]
    public void FallbackPbr_RgbMLightmapAndPipelineStates_RenderCorrectlyOnGpu()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" },
            AmbientMode = 1,
            AmbientSkyColor = NumericsVector3.Zero,
            AmbientEquatorColor = NumericsVector3.Zero,
            AmbientGroundColor = NumericsVector3.Zero,
            AmbientIntensity = 0f
        };
        var darkSun = new Scene3DLightInfo("DarkSun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.Zero, 1f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), IsSun: true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([darkSun], true, env, eye);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        AddUnitQuadMesh(renderer, 1);

        var lmHalfAlpha = CreateSolidPreviewTexture(4, 4, 255, 255, 255, 128);
        var lmFullAlpha = CreateSolidPreviewTexture(4, 4, 255, 255, 255, 255);
        renderer.AddLightmap(new Scene3DLightmapGpuEntry(0, lmHalfAlpha, TextureFormat.RGBA32, LightmapFormat: 2));
        renderer.AddLightmap(new Scene3DLightmapGpuEntry(1, lmHalfAlpha, TextureFormat.RGBA32, LightmapFormat: 1));
        renderer.AddLightmap(new Scene3DLightmapGpuEntry(2, lmFullAlpha, TextureFormat.RGBA32, LightmapFormat: 2));

        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            new NumericsVector4(0.04f, 0.04f, 0.04f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            Metallic: 0f, Smoothness: 0f));

        var lmSt = new NumericsVector4(1f, 1f, 0f, 0f);
        var rgbmHalfPx = ReadPixel(renderer.Render([new(0, 10, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true, LightmapIndex: 0, LightmapScaleOffset: lmSt)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var rgbmFullPx = ReadPixel(renderer.Render([new(0, 10, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true, LightmapIndex: 2, LightmapScaleOffset: lmSt)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var dldrHalfPx = ReadPixel(renderer.Render([new(0, 10, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true, LightmapIndex: 1, LightmapScaleOffset: lmSt)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        Assert.True(rgbmFullPx.R > rgbmHalfPx.R + 10, $"Expected RGBM full alpha ({rgbmFullPx}) brighter than half alpha ({rgbmHalfPx}).");
        Assert.NotEqual(rgbmHalfPx.R, dldrHalfPx.R);

        renderer.SetFallbackMaterial(20, new FallbackPbrMaterialData(
            new NumericsVector4(1f, 0f, 0f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            AlphaMode: 1, IsUnlit: true) { CullMode = ShaderPreviewCull.Front });
        renderer.SetFallbackMaterial(21, new FallbackPbrMaterialData(
            new NumericsVector4(1f, 0f, 0f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            AlphaMode: 1, IsUnlit: true) { CullMode = ShaderPreviewCull.Back });
        renderer.SetFallbackMaterial(22, new FallbackPbrMaterialData(
            new NumericsVector4(1f, 0f, 0f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            AlphaMode: 1, IsUnlit: true) { CullMode = ShaderPreviewCull.Off });
        renderer.SetFallbackMaterial(23, new FallbackPbrMaterialData(
            new NumericsVector4(0f, 0.5f, 0f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            IsUnlit: true, RenderQueue: 3000) { ZWrite = false });
        renderer.SetFallbackMaterial(24, new FallbackPbrMaterialData(
            new NumericsVector4(0.5f, 0f, 0f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            IsUnlit: true, RenderQueue: 3010) { IsAdditiveBlend = true, ZWrite = false });
        renderer.SetFallbackMaterial(25, new FallbackPbrMaterialData(
            new NumericsVector4(0.5f, 0.5f, 0.5f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            IsUnlit: true, RenderQueue: 3010) { IsMultiplyBlend = true, ZWrite = false });
        renderer.SetFallbackMaterial(26, new FallbackPbrMaterialData(
            new NumericsVector4(1f, 1f, 1f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            IsUnlit: true) { ColorMask = 1 });
        renderer.SetFallbackMaterial(27, new FallbackPbrMaterialData(
            new NumericsVector4(0f, 0f, 0.8f, 1f), NumericsVector4.Zero, new(1f, 1f, 0f, 0f),
            IsUnlit: true, RenderQueue: 3005) { ZWrite = true });

        var bg = ReadPixel(renderer.Render([], view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var cullFront = ReadPixel(renderer.Render([new(0, 20, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var cullBack = ReadPixel(renderer.Render([new(0, 21, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var cullOff = ReadPixel(renderer.Render([new(0, 22, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f) * NumericsMatrix4x4.CreateRotationY(MathF.PI), 4.5f, IsFallbackPbr: true)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);

        Assert.Equal((bg.R, bg.G, bg.B), (cullFront.R, cullFront.G, cullFront.B));
        Assert.True(cullBack.R > 200 && cullBack.G < 20);
        Assert.True(cullOff.R > 200 && cullOff.G < 20);

        var addPx = ReadPixel(renderer.Render([
                new(0, 23, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true),
                new(1, 24, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f), 4.4f, IsFallbackPbr: true)
            ], view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        Assert.True(addPx.R > 120 && addPx.G > 120, $"Expected additive blend to preserve destination green and add red, got {addPx}.");

        var mulPx = ReadPixel(renderer.Render([
                new(0, 23, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true),
                new(1, 25, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f), 4.4f, IsFallbackPbr: true)
            ], view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var greenOnly = ReadPixel(renderer.Render([
                new(0, 23, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true)
            ], view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        Assert.True(mulPx.G < greenOnly.G - 20 && mulPx.G > 40, $"Expected multiply blend to darken green ({greenOnly} -> {mulPx}).");

        var zWriteOffPx = ReadPixel(renderer.Render([
                new(0, 23, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true),
                new(1, 27, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, -0.5f), 5.0f, IsFallbackPbr: true)
            ], view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        Assert.True(zWriteOffPx.B > 180 && zWriteOffPx.G < 40, $"Expected ZWrite=false front quad to let behind blue quad pass depth test, got {zWriteOffPx}.");

        var maskPx = ReadPixel(renderer.Render([new(0, 26, 1, NumericsMatrix4x4.CreateScale(1.6f, 1.6f, 1f), 4.5f, IsFallbackPbr: true)],
            view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        Assert.True(maskPx.R > 200 && maskPx.G == bg.G && maskPx.B == bg.B, $"Expected ColorMask=1 to write red only; bg={bg}, mask={maskPx}.");

        _output.WriteLine($"[D3D11] FallbackPbr OK: rgbmHalf={rgbmHalfPx}, rgbmFull={rgbmFullPx}, dldrHalf={dldrHalfPx}, add={addPx}, mul={mulPx}, mask={maskPx}");
    }

    [Fact]
    public void BuiltInSkyboxPipeline_ForcesCullOffWhilePreservingColorMaskBlendOpStencilAndAlphaToMask()
    {
        const int size = 64;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var env = CreateBuiltInLinearEnv();
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = true,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var vs = BuiltInDxbc.BuildWorldTransformVsStage();
        var ps = new ShaderPreviewStage(BuiltInDxbc.BuildSolidColorPs(new(1f, 1f, 1f, 1f)), [], []);
        var stencilFace = new ShaderPreviewStencilFace(
            ShaderPreviewDepth.Always,
            ShaderPreviewStencilOp.Replace,
            ShaderPreviewStencilOp.Keep,
            ShaderPreviewStencilOp.Keep);
        var customState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Front,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One,
            Operation = ShaderPreviewBlendOp.Max,
            ColorMask = 1,
            AlphaToMask = true,
            Stencil = new ShaderPreviewStencil(7, 255, 255, stencilFace, stencilFace)
        };
        var skyPass = new LegacyShaderPreviewPass("Skybox/Synthetic", "Sky", "Always", [], customState, vs, ps);
        var skyScene = new ShaderPreviewScene(
            "Skybox/Synthetic",
            ShaderPreviewGeometry.Skybox,
            IsAnimated: false,
            [new ShaderPreviewDraw(skyPass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One))],
            NumericsVector3.Zero,
            [],
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true
        };

        var skyboxCam = new Scene3DCameraInfo(
            default, "SkyCam", new(0f, 0f, 4f), new(0f, 0f, -1f), new(0f, 1f, 0f),
            near, far, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            ClearFlags = Scene3DCameraInfo.ClearFlagsSkybox,
            BackgroundColor = new(0.05f, 0.45f, 0.65f, 1f)
        };
        var solidClearLighting = lighting with { Camera = skyboxCam with { ClearFlags = Scene3DCameraInfo.ClearFlagsSolidColor } };
        var skyboxLighting = lighting with { Camera = skyboxCam };

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.SetSkyboxMaterial(skyScene);
        var skyOffPx = ReadPixel(renderer.Render([], view, projection, eye, size, size, 0f, CancellationToken.None, options with { EnableSkybox = false }, solidClearLighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        var skyOnPx = ReadPixel(renderer.Render([], view, projection, eye, size, size, 0f, CancellationToken.None, options, skyboxLighting, near, far).RgbaPixels.ToArray(), size, size / 2, size / 2);
        Assert.True(skyOffPx.G > 100 && skyOffPx.B > 150, $"Expected distinct non-black camera clear baseline, got {skyOffPx}.");
        Assert.True(skyOnPx.R > 200, $"Expected skybox red write with ColorMask=1, got {skyOnPx}.");
        Assert.Equal(skyOffPx.G, skyOnPx.G);
        Assert.Equal(skyOffPx.B, skyOnPx.B);
    }

    [Theory]
    [InlineData("2022.3.62f3-BuiltIn-Linear")]
    [InlineData("6000.0.85f2-BuiltIn-Linear")]
    public void RealBuiltInLinearVisualReferenceBundles_PrepareAndRenderHeadlessOnAllAvailableBackends(string fixtureFolder)
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string bundleDir = Path.Combine(repoRoot, "AssetStudio.Tests", "Fixtures", "VisualReference", fixtureFolder);
        string bundlePath = Path.Combine(bundleDir, "visual_reference_scene.bundle");
        string metaPath = Path.Combine(bundleDir, "OverviewMain.metadata.json");
        Assert.True(File.Exists(bundlePath), $"Missing bundle fixture: {bundlePath}");
        Assert.True(File.Exists(metaPath), $"Missing metadata fixture: {metaPath}");

        var metadata = JsonSerializer.Deserialize<VisualReferenceMetadata>(File.ReadAllText(metaPath), VisualComparisonReport.JsonOptions);
        Assert.NotNull(metadata);

        var service = new Scene3DVisualCaptureService();
        foreach (var backend in GetRequiredAndAvailableBackends())
        {
            var result = service.CaptureUnityBundleScene(
                bundlePath,
                new VisualCaptureRequest(
                    Backend: backend,
                    ForceSoftware: false,
                    Width: 320,
                    Height: 180,
                    Camera: metadata!.CameraSettings,
                    EnableShadows: true,
                    EnableSkybox: true,
                    EnableFog: metadata.VolumeSettings.FogEnabled,
                    CaptureDrawAttributions: true,
                    AnimationTimeSeconds: metadata.AnimationTime.AnimationTimeSeconds,
                    ParticleSimulationTimeSeconds: metadata.AnimationTime.ParticleSimulationTimeSeconds));

            Assert.True(result.RenderedDrawCount > 0, $"[{fixtureFolder}/{backend}] Expected rendered draws > 0.");
            Assert.True(result.RealShaderDrawCount > 0, $"[{fixtureFolder}/{backend}] Expected real shader draws > 0.");
            Assert.NotNull(result.DrawAttributionsByItemIndex);
            Assert.NotEmpty(result.DrawAttributionsByItemIndex!);

            var (meanLuma, stdLuma, uniqueColors) = ComputeImageStats(result.Image.Rgba8);
            Assert.True(double.IsFinite(meanLuma) && double.IsFinite(stdLuma));
            Assert.True(uniqueColors > 32, $"[{fixtureFolder}/{backend}] Rendered frame appears uniform ({uniqueColors} unique colors).");
            Assert.True(stdLuma > 2.0, $"[{fixtureFolder}/{backend}] Rendered frame lacks contrast (std={stdLuma:F2}).");

            _output.WriteLine($"[{fixtureFolder}/{backend}] draws={result.RenderedDrawCount} real={result.RealShaderDrawCount} fallback={result.FallbackPbrDrawCount} meanLuma={meanLuma:F2} stdLuma={stdLuma:F2} unique={uniqueColors} ms={result.RenderDurationMs:F1}");
        }
    }

    private static void RunModernTerrainHolesAndMixedNormalsCheck(string tempDir)
    {
        var layerNodes = BuildTerrainLayerTypeTree();
        var tdNodes = BuildModernTerrainDataTypeTree();

        var layerWithNormalBytes = EncodeTerrainLayerPayload(diffusePathId: 100L, normalPathId: 101L, tileX: 2f, tileY: 2f, metallic: 0.2f, smoothness: 0.7f, normalScale: 1.5f);
        var layerNoNormalBytes = EncodeTerrainLayerPayload(diffusePathId: 102L, normalPathId: 0L, tileX: 2f, tileY: 2f, metallic: 0.0f, smoothness: 0.4f, normalScale: 1.0f);
        short[] heights = new short[9];
        byte[] holes = [0, 1, 1, 1];
        var tdBytes = EncodeModernTerrainDataPayload([200L, 201L], [300L], heights, holes, resolution: 3, new NumericsVector3(2f, 10f, 2f));

        string layerPath = Path.Combine(tempDir, "layers.assets");
        string tdPath = Path.Combine(tempDir, "terrain.assets");
        File.WriteAllBytes(layerPath, SyntheticSerializedFile.BuildStrippedNativeObjects((int)ClassIDType.TerrainLayer, new byte[16],
            [(200L, layerWithNormalBytes), (201L, layerNoNormalBytes)], out _));
        File.WriteAllBytes(tdPath, SyntheticSerializedFile.BuildStrippedNativeObjects((int)ClassIDType.TerrainData, new byte[16],
            [(50L, tdBytes)], out _));

        using var am = new AssetsManager { LazyLoading = false };
        am.LoadFiles([tdPath]);
        var tdFile = Assert.Single(am.assetsFileList);
        AttachTypeTree(tdFile, tdNodes, ClassIDType.TerrainData);
        var tdObj = tdFile.ObjectsDic[50L];
        am.ProjectIndex.Arena.AddRecord(
            serializedFileName: tdFile.fileName,
            originalPath: tdFile.originalPath ?? tdPath,
            pathId: 50L,
            name: "ModernTerrain",
            type: ClassIDType.TerrainData,
            container: string.Empty,
            byteStart: 0L,
            byteSize: tdBytes.Length,
            sourceHash: string.Empty,
            unityVersion: "2022.3.20f1");

        using var layerAm = new AssetsManager { LazyLoading = false };
        layerAm.LoadFiles([layerPath]);
        var layerFile = Assert.Single(layerAm.assetsFileList);
        AttachTypeTree(layerFile, layerNodes, ClassIDType.TerrainLayer);

        var dummyShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        dummyShader.assetsFile = tdFile;
        dummyShader.version = [2022, 3, 0];

        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var mesh = TerrainShaderPreview.Prepare(
            dummyShader,
            TerrainPreviewPass.Surface,
            values,
            textures,
            resolveAsset: _ => tdObj,
            resolveObject: (_, ptr) => layerFile.ObjectsDic[ptr.m_PathID],
            resolveTexture: (_, ptr) => CreateSyntheticTexture2D(2, 2, ptr.m_PathID == 101L ? (byte)128 : (byte)200),
            CancellationToken.None,
            out _);

        Assert.NotNull(mesh);
        Assert.Equal(3 * 6, mesh!.Indices.Length);
        Assert.True(textures.ContainsKey("_Normal0"));
        Assert.True(textures.ContainsKey("_Normal1"));
        Assert.Equal([128, 128, 255, 255], textures["_Normal1"].Pixels[..4]);
        Assert.Equal(0f, values["_NormalScale1"].X, 4);
    }

    private static void RunLegacyUnity55SplatsCheck(string tempDir)
    {
        var tdNodes = BuildLegacyTerrainDataTypeTree();
        short[] heights = new short[9];
        var tdBytes = EncodeLegacyTerrainDataPayload(diffusePathId: 100L, normalPathId: 0L, alphaPathId: 300L, heights, resolution: 3, new NumericsVector3(2f, 10f, 2f));

        string tdPath = Path.Combine(tempDir, "legacy_terrain.assets");
        File.WriteAllBytes(tdPath, SyntheticSerializedFile.BuildStrippedNativeObjects((int)ClassIDType.TerrainData, new byte[16],
            [(60L, tdBytes)], out _, unityVersion: "5.5.0f3"));

        using var am = new AssetsManager { LazyLoading = false };
        am.LoadFiles([tdPath]);
        var tdFile = Assert.Single(am.assetsFileList);
        AttachTypeTree(tdFile, tdNodes, ClassIDType.TerrainData);
        var tdObj = tdFile.ObjectsDic[60L];
        am.ProjectIndex.Arena.AddRecord(
            serializedFileName: tdFile.fileName,
            originalPath: tdFile.originalPath ?? tdPath,
            pathId: 60L,
            name: "LegacyTerrain",
            type: ClassIDType.TerrainData,
            container: string.Empty,
            byteStart: 0L,
            byteSize: tdBytes.Length,
            sourceHash: string.Empty,
            unityVersion: "5.5.0f3");

        var dummyShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        dummyShader.assetsFile = tdFile;
        dummyShader.version = [5, 5, 0];

        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var mesh = TerrainShaderPreview.Prepare(
            dummyShader,
            TerrainPreviewPass.Surface,
            values,
            textures,
            resolveAsset: _ => tdObj,
            resolveObject: (_, _) => throw new InvalidOperationException("Legacy m_Splats should not resolve TerrainLayer assets."),
            resolveTexture: (_, _) => CreateSyntheticTexture2D(2, 2, 180),
            CancellationToken.None,
            out _);

        Assert.NotNull(mesh);
        Assert.Equal(4 * 6, mesh!.Indices.Length);
        Assert.True(textures.ContainsKey("_Splat0"));
    }

    private static void RunTerrainLoaderMissingAddPassGracefulCheck()
    {
        using var am = new AssetsManager();
        var diskResolver = new AssetDiskPathResolver(am, static _ => null);
        var outcomes = new Scene3DShaderOutcomeTracker();
        using var bundleStore = new EphemeralBundleStore(am, diskResolver, outcomes, maxOpenBundles: 4, maxOpenBundleBytes: 1024 * 1024, onActiveManagerChanged: static _ => { });
        var materializer = new EphemeralObjectMaterializer(am, diskResolver, bundleStore, outcomes);
        var loader = new Scene3DTerrainMaterialLoader(am, diskResolver, bundleStore, materializer);

        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = "terrain.assets";
        sf.originalPath = "terrain.assets";
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = [];

        var tex = CreateSyntheticTexture2D(2, 2, 255);
        tex.assetsFile = sf;
        tex.m_PathID = 900L;
        sf.ObjectsDic[900L] = tex;

        var layerPtrs = new List<PPtr<TerrainLayer>>(5);
        for (int i = 0; i < 5; i++)
        {
            long layerId = 901L + i;
            var layer = (TerrainLayer)RuntimeHelpers.GetUninitializedObject(typeof(TerrainLayer));
            layer.assetsFile = sf;
            layer.m_PathID = layerId;
            layer.type = ClassIDType.TerrainLayer;
            layer.m_Name = $"Layer{i}";
            layer.m_DiffuseTexture = new PPtr<Texture2D>(0, 900L, sf);
            layer.m_NormalMapTexture = new PPtr<Texture2D>(0, 0L, sf);
            layer.m_MaskMapTexture = new PPtr<Texture2D>(0, 0L, sf);
            layer.m_TileSize = new Vector2(1f, 1f);
            layer.m_DiffuseRemapMax = new Vector4(1f, 1f, 1f, 1f);
            layer.m_MaskMapRemapMax = new Vector4(1f, 1f, 1f, 1f);
            layer.m_NormalScale = 1f;
            sf.ObjectsDic[layerId] = layer;
            layerPtrs.Add(new PPtr<TerrainLayer>(0, layerId, sf));
        }

        var td = (TerrainData)RuntimeHelpers.GetUninitializedObject(typeof(TerrainData));
        td.assetsFile = sf;
        td.m_Name = "MultiGroupTerrain";
        td.m_SplatDatabase = new TerrainSplatDatabase
        {
            m_AlphaTextures =
            [
                new PPtr<Texture2D>(0, 900L, sf),
                new PPtr<Texture2D>(0, 900L, sf)
            ],
            m_TerrainLayers = layerPtrs
        };
        td.m_Heightmap = new TerrainHeightmap { m_Resolution = 3, m_Scale = new Vector3(1f, 1f, 1f) };

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = sf;
        shader.m_Name = "Nature/Terrain/Standard";
        shader.m_Dependencies = [];
        shader.m_ParsedForm = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        shader.m_ParsedForm.m_Name = "Nature/Terrain/Standard";
        shader.m_ParsedForm.m_Dependencies = [];
        shader.m_ParsedForm.m_PropInfo = new SerializedProperties
        {
            m_Props = [new SerializedProperty { m_Name = "_Control" }]
        };
        shader.m_ParsedForm.m_SubShaders = [];

        var mat = CreateSyntheticMaterial([]);
        mat.assetsFile = sf;

        var expectedScene = CreateEmptyPreviewScene(RenderPipelineKind.BuiltIn, linearColorSpace: true);
        int prepareCalls = 0;
        var mesh = new Scene3DUniqueMesh { Name = "Terrain", SourceTerrain = td };
        var opts = new Scene3DShaderPrepareOptions { ProjectLinearColorSpace = true, TerrainMesh = mesh };

        var result = loader.PrepareTerrainMaterial(
            shader, mat, opts, new ShaderPreviewSceneCache(),
            prepare: (_, _, _) => { prepareCalls++; return expectedScene; },
            CancellationToken.None);

        Assert.Same(expectedScene, result);
        Assert.Equal(1, prepareCalls);
    }

    private static ShaderPreviewScene BuildBuiltInForwardAddTestMaterial(string name, bool transparent)
    {
        var baseVs = BuiltInDxbc.BuildWorldTransformVsStage();
        var basePs = new ShaderPreviewStage(BuiltInDxbc.BuildSolidColorPs(transparent ? new(0.02f, 0.02f, 0.02f, 0.8f) : new(0.02f, 0.02f, 0.02f, 1f)), [], []);
        var baseState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = !transparent,
            Blend = transparent,
            Source = transparent ? ShaderPreviewBlend.SrcAlpha : ShaderPreviewBlend.One,
            Destination = transparent ? ShaderPreviewBlend.OneMinusSrcAlpha : ShaderPreviewBlend.Zero
        };
        var basePass = new LegacyShaderPreviewPass(name, "FORWARD", "ForwardBase", ["DIRECTIONAL"], baseState, baseVs, basePs);

        var addState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One
        };
        var pointPass = new LegacyShaderPreviewPass(name, "FORWARD_DELTA", "ForwardAdd", ["POINT"], addState,
            BuiltInDxbc.BuildWorldPosVsStage(), BuiltInDxbc.BuildForwardAddPointPsStage());
        var spotPass = new LegacyShaderPreviewPass(name, "FORWARD_DELTA", "ForwardAdd", ["SPOT", "SPOT_COOKIE"], addState,
            BuiltInDxbc.BuildWorldToLightVsStage(), BuiltInDxbc.BuildForwardAddSpotPsStage());
        var dirPass = new LegacyShaderPreviewPass(name, "FORWARD_DELTA", "ForwardAdd", ["DIRECTIONAL"], addState,
            BuiltInDxbc.BuildWorldTransformVsStage(), BuiltInDxbc.BuildForwardAddDirectionalPsStage());
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);

        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(basePass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = transparent ? 3000 : 2000,
            ForwardAddDraw = new ShaderPreviewDraw(pointPass, dummyLight),
            ForwardAddSpotDraw = new ShaderPreviewDraw(spotPass, dummyLight),
            ForwardAddDirectionalDraw = new ShaderPreviewDraw(dirPass, dummyLight)
        };
    }

    private static ShaderPreviewScene BuildBuiltInForwardAddFogTestMaterial()
    {
        var baseState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var addState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One
        };
        var basePass = new LegacyShaderPreviewPass("Synthetic/FogBase", "FORWARD", "ForwardBase", ["DIRECTIONAL", "FOG_LINEAR"], baseState,
            BuiltInDxbc.BuildWorldTransformVsStage(), BuiltInDxbc.BuildFogColorOutputPsStage(scale: 0.5f));
        var addPass = new LegacyShaderPreviewPass("Synthetic/FogAdd", "FORWARD_DELTA", "ForwardAdd", ["POINT", "FOG_LINEAR"], addState,
            BuiltInDxbc.BuildWorldTransformVsStage(), BuiltInDxbc.BuildFogColorOutputPsStage(scale: 1.0f));
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);

        return new ShaderPreviewScene(
            "Synthetic/BuiltInFogForwardAdd",
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(basePass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            ForwardAddDraw = new ShaderPreviewDraw(addPass, dummyLight)
        };
    }

    private static ShaderPreviewScene BuildBuiltInLinearShadowsScreenMaterial()
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(
            "Synthetic/BuiltInShadowsScreen",
            "FORWARD",
            "ForwardBase",
            ["DIRECTIONAL", "SHADOWS_SCREEN"],
            state,
            BuiltInDxbc.BuildClipPosVsStage(),
            BuiltInDxbc.BuildScreenSpaceShadowSamplePsStage());
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        return new ShaderPreviewScene(
            "Synthetic/BuiltInShadowsScreen",
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(pass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true
        };
    }

    private static ShaderPreviewScene BuildShadowCasterOnlyMaterial()
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var vs = BuiltInDxbc.BuildWorldTransformVsStage();
        var ps = new ShaderPreviewStage(BuiltInDxbc.BuildSolidColorPs(NumericsVector4.One), [], []);
        var basePass = new LegacyShaderPreviewPass("Synthetic/Caster", "FORWARD", "ForwardBase", ["DIRECTIONAL"], state, vs, ps);
        var shadowPass = new LegacyShaderPreviewPass("Synthetic/Caster", "ShadowCaster", "ShadowCaster", ["SHADOWS_DEPTH"], state, vs, ps);
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        return new ShaderPreviewScene(
            "Synthetic/Caster",
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(basePass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            ShadowCasterDraw = new ShaderPreviewDraw(shadowPass, dummyLight)
        };
    }

    private static ShaderPreviewScene BuildCameraTextureSamplingBuiltInMaterial()
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(
            "Synthetic/BuiltInCameraTextures",
            "FORWARD",
            "ForwardBase",
            ["DIRECTIONAL"],
            state,
            BuiltInDxbc.BuildClipPosVsStage(),
            BuiltInDxbc.BuildCameraTexturesSamplePsStage());
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        return new ShaderPreviewScene(
            "Synthetic/BuiltInCameraTextures",
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(pass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal)
            {
                "_CameraDepthTexture",
                "_CameraDepthNormalsTexture",
                "_CameraOpaqueTexture"
            })
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true
        };
    }

    private static ShaderPreviewScene BuildBuiltInDeferredMaterial(
        string name,
        NumericsVector4 gb0,
        NumericsVector4 gb1,
        NumericsVector4 gb2,
        NumericsVector4 gb3,
        bool hdrOn)
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        string[] keywords = hdrOn ? ["UNITY_HDR_ON"] : [];
        var pass = new LegacyShaderPreviewPass(
            name,
            "DEFERRED",
            "Deferred",
            keywords,
            state,
            BuiltInDxbc.BuildWorldTransformVsStage(),
            BuiltInDxbc.BuildGBufferPsStage(gb0, gb1, gb2, gb3));
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(pass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true
        };
    }

    private static Scene3DEnvironmentInfo CreateBuiltInLinearEnv() => new()
    {
        ActiveRenderPipeline = "Built-in",
        PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" }
    };

    private static ShaderPreviewScene CreateEmptyPreviewScene(RenderPipelineKind kind, bool linearColorSpace) =>
        new("Empty", ShaderPreviewGeometry.Plane, false, [], NumericsVector3.Zero, [],
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [], BuiltInLightingPass.None, null, new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = kind,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = linearColorSpace
        };

    private static Scene3DRenderItem CreateRenderItem(string shaderName, ReconstructedMaterial reconstructed, int alphaMode = 0, bool isDoubleSided = false) =>
        new()
        {
            ShaderName = shaderName,
            ReconstructedMaterial = reconstructed,
            AlphaMode = alphaMode,
            IsDoubleSided = isDoubleSided
        };

    private static Material CreateSyntheticMaterial(
        string[] validKeywords,
        string[]? invalidKeywords = null,
        int customRenderQueue = -1,
        Dictionary<string, float>? floats = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = "Synthetic";
        mat.m_ValidKeywords = validKeywords;
        mat.m_InvalidKeywords = invalidKeywords ?? [];
        mat.disabledShaderPasses = [];
        mat.stringTagMap = [];
        mat.m_CustomRenderQueue = customRenderQueue;
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = [],
            m_Ints = [],
            m_Floats = floats?.Select(static kv => new KeyValuePair<string, float>(kv.Key, kv.Value)).ToArray() ?? [],
            m_Colors = []
        };
        return mat;
    }

    private static UnityTexEnv MakeBoundTexEnv()
    {
        var env = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
        var texPtr = (PPtr<Texture>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<Texture>));
        texPtr.m_FileID = 0;
        texPtr.m_PathID = 123L;
        env.m_Texture = texPtr;
        env.m_Scale = new Vector2(1f, 1f);
        env.m_Offset = new Vector2(0f, 0f);
        return env;
    }

    private static Texture2D CreateSyntheticTexture2D(int width, int height, byte fill)
    {
        byte[] data = new byte[width * height * 4];
        Array.Fill(data, fill);
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = "SyntheticTex";
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_ColorSpace = 0;
        tex.version = [2022, 3, 0];
        tex.platform = BuildTarget.StandaloneWindows64;
        var settings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        settings.m_FilterMode = 1;
        settings.m_WrapMode = 0;
        settings.m_Aniso = 1;
        tex.m_TextureSettings = settings;
        tex.image_data = new ResourceReader(data);
        return tex;
    }

    private static ShaderPreviewTexture CreateSolidPreviewTexture(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0);
    }

    private static void AttachTypeTree(SerializedFile sf, List<TypeTreeNode> nodes, ClassIDType classId)
    {
        typeof(SerializedFile)
            .GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, true);
        var tree = new TypeTree { m_Nodes = nodes };
        if (sf.m_Types.Count > 0)
        {
            foreach (var existing in sf.m_Types)
            {
                existing.classID = (int)classId;
                existing.m_Type = tree;
            }
        }
        else
        {
            sf.m_Types.Add(new SerializedType
            {
                classID = (int)classId,
                m_Type = tree
            });
        }
    }

    private static List<TypeTreeNode> BuildTerrainLayerTypeTree() =>
    [
        Node("TerrainLayer", "Base", 0, false, -1),
        Node("PPtr<Texture2D>", "m_DiffuseTexture", 1, false, 12),
        Node("int", "m_FileID", 2, false, 4),
        Node("SInt64", "m_PathID", 2, false, 8),
        Node("PPtr<Texture2D>", "m_NormalMapTexture", 1, false, 12),
        Node("int", "m_FileID", 2, false, 4),
        Node("SInt64", "m_PathID", 2, false, 8),
        Node("Vector2f", "m_TileSize", 1, false, 8),
        Node("float", "x", 2, false, 4),
        Node("float", "y", 2, false, 4),
        Node("Vector2f", "m_TileOffset", 1, false, 8),
        Node("float", "x", 2, false, 4),
        Node("float", "y", 2, false, 4),
        Node("float", "m_Metallic", 1, false, 4),
        Node("float", "m_Smoothness", 1, false, 4),
        Node("float", "m_NormalScale", 1, false, 4)
    ];

    private static List<TypeTreeNode> BuildModernTerrainDataTypeTree() =>
    [
        Node("TerrainData", "Base", 0, false, -1),
        Node("SplatDatabase", "m_SplatDatabase", 1, false, -1),
        Node("vector", "m_TerrainLayers", 2, false, -1),
        Node("Array", "Array", 3, false, -1),
        Node("int", "size", 4, false, 4),
        Node("PPtr<TerrainLayer>", "data", 4, false, 12),
        Node("int", "m_FileID", 5, false, 4),
        Node("SInt64", "m_PathID", 5, false, 8),
        Node("vector", "m_AlphaTextures", 2, false, -1),
        Node("Array", "Array", 3, false, -1),
        Node("int", "size", 4, false, 4),
        Node("PPtr<Texture2D>", "data", 4, false, 12),
        Node("int", "m_FileID", 5, false, 4),
        Node("SInt64", "m_PathID", 5, false, 8),
        Node("Heightmap", "m_Heightmap", 1, false, -1),
        Node("vector", "m_Heights", 2, false, -1),
        Node("Array", "Array", 3, true, -1),
        Node("int", "size", 4, false, 4),
        Node("SInt16", "data", 4, false, 2),
        Node("vector", "m_Holes", 2, false, -1),
        Node("Array", "Array", 3, true, -1),
        Node("int", "size", 4, false, 4),
        Node("UInt8", "data", 4, false, 1),
        Node("int", "m_Resolution", 2, false, 4),
        Node("Vector3f", "m_Scale", 2, false, 12),
        Node("float", "x", 3, false, 4),
        Node("float", "y", 3, false, 4),
        Node("float", "z", 3, false, 4)
    ];

    private static List<TypeTreeNode> BuildLegacyTerrainDataTypeTree() =>
    [
        Node("TerrainData", "Base", 0, false, -1),
        Node("SplatDatabase", "m_SplatDatabase", 1, false, -1),
        Node("vector", "m_Splats", 2, false, -1),
        Node("Array", "Array", 3, false, -1),
        Node("int", "size", 4, false, 4),
        Node("SplatPrototype", "data", 4, false, -1),
        Node("PPtr<Texture2D>", "texture", 5, false, 12),
        Node("int", "m_FileID", 6, false, 4),
        Node("SInt64", "m_PathID", 6, false, 8),
        Node("PPtr<Texture2D>", "normalMap", 5, false, 12),
        Node("int", "m_FileID", 6, false, 4),
        Node("SInt64", "m_PathID", 6, false, 8),
        Node("Vector2f", "tileSize", 5, false, 8),
        Node("float", "x", 6, false, 4),
        Node("float", "y", 6, false, 4),
        Node("Vector2f", "tileOffset", 5, false, 8),
        Node("float", "x", 6, false, 4),
        Node("float", "y", 6, false, 4),
        Node("vector", "m_AlphaTextures", 2, false, -1),
        Node("Array", "Array", 3, false, -1),
        Node("int", "size", 4, false, 4),
        Node("PPtr<Texture2D>", "data", 4, false, 12),
        Node("int", "m_FileID", 5, false, 4),
        Node("SInt64", "m_PathID", 5, false, 8),
        Node("Heightmap", "m_Heightmap", 1, false, -1),
        Node("vector", "m_Heights", 2, false, -1),
        Node("Array", "Array", 3, true, -1),
        Node("int", "size", 4, false, 4),
        Node("SInt16", "data", 4, false, 2),
        Node("int", "m_Resolution", 2, false, 4),
        Node("Vector3f", "m_Scale", 2, false, 12),
        Node("float", "x", 3, false, 4),
        Node("float", "y", 3, false, 4),
        Node("float", "z", 3, false, 4)
    ];

    private static TypeTreeNode Node(string type, string name, int level, bool align, int byteSize) =>
        new(type, name, level, align) { m_ByteSize = byteSize };

    private static byte[] EncodeTerrainLayerPayload(long diffusePathId, long normalPathId, float tileX, float tileY, float metallic, float smoothness, float normalScale)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0);
        bw.Write(diffusePathId);
        bw.Write(0);
        bw.Write(normalPathId);
        bw.Write(tileX);
        bw.Write(tileY);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(metallic);
        bw.Write(smoothness);
        bw.Write(normalScale);
        return ms.ToArray();
    }

    private static byte[] EncodeModernTerrainDataPayload(long[] layerPathIds, long[] alphaPathIds, short[] heights, byte[] holes, int resolution, NumericsVector3 scale)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(layerPathIds.Length);
        foreach (long id in layerPathIds) { bw.Write(0); bw.Write(id); }
        bw.Write(alphaPathIds.Length);
        foreach (long id in alphaPathIds) { bw.Write(0); bw.Write(id); }
        bw.Write(heights.Length);
        foreach (short h in heights) bw.Write(h);
        AlignWriter(bw);
        bw.Write(holes.Length);
        bw.Write(holes);
        AlignWriter(bw);
        bw.Write(resolution);
        bw.Write(scale.X);
        bw.Write(scale.Y);
        bw.Write(scale.Z);
        return ms.ToArray();
    }

    private static byte[] EncodeLegacyTerrainDataPayload(long diffusePathId, long normalPathId, long alphaPathId, short[] heights, int resolution, NumericsVector3 scale)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(1);
        bw.Write(0);
        bw.Write(diffusePathId);
        bw.Write(0);
        bw.Write(normalPathId);
        bw.Write(2f);
        bw.Write(2f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(1);
        bw.Write(0);
        bw.Write(alphaPathId);
        bw.Write(heights.Length);
        foreach (short h in heights) bw.Write(h);
        AlignWriter(bw);
        bw.Write(resolution);
        bw.Write(scale.X);
        bw.Write(scale.Y);
        bw.Write(scale.Z);
        return ms.ToArray();
    }

    private static void AlignWriter(BinaryWriter bw)
    {
        while ((bw.BaseStream.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }
    }

    private static void AssertValidDxbcHeader(string name, byte[] dxbc)
    {
        Assert.True(dxbc.Length >= 36, $"{name}: bytecode too short");
        Assert.Equal("DXBC", Encoding.ASCII.GetString(dxbc, 0, 4));
        Span<byte> computed = stackalloc byte[16];
        UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, computed);
        Assert.True(dxbc.AsSpan(4, 16).SequenceEqual(computed), $"{name}: DXBC MD5 checksum mismatch");
    }

    private static (double MeanLuma, double StdLuma, int UniqueColors) ComputeImageStats(byte[] rgba)
    {
        int pixels = rgba.Length / 4;
        double sum = 0.0;
        double sumSq = 0.0;
        var seen = new HashSet<uint>();
        for (int i = 0; i < rgba.Length; i += 4)
        {
            double luma = 0.2126 * rgba[i] + 0.7152 * rgba[i + 1] + 0.0722 * rgba[i + 2];
            sum += luma;
            sumSq += luma * luma;
            seen.Add(((uint)rgba[i] << 16) | ((uint)rgba[i + 1] << 8) | rgba[i + 2]);
        }
        double mean = sum / Math.Max(1, pixels);
        double variance = Math.Max(0.0, sumSq / Math.Max(1, pixels) - mean * mean);
        return (mean, Math.Sqrt(variance), seen.Count);
    }

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye, float Near, float Far) CreateFrontCamera(float distance)
    {
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, distance),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        return (view, projection, eye, camera.NearPlane, camera.FarPlane);
    }

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        renderer.AddMesh(meshKey, vertices, [0u, 2u, 1u, 0u, 3u, 2u]);
    }

    private static (int X, int Y) ProjectWorldToPixel(NumericsVector3 worldLH, NumericsMatrix4x4 view, NumericsMatrix4x4 projection, int width, int height)
    {
        var clip = NumericsVector4.Transform(new NumericsVector4(worldLH, 1f), view * projection);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int x = Math.Clamp((int)MathF.Round((ndcX * 0.5f + 0.5f) * (width - 1)), 0, width - 1);
        int y = Math.Clamp((int)MathF.Round((0.5f - ndcY * 0.5f) * (height - 1)), 0, height - 1);
        return (x, y);
    }

    private static Rgba8 ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return new(rgba[idx], rgba[idx + 1], rgba[idx + 2], rgba[idx + 3]);
    }

    private static void AssertVec4Near(NumericsVector4 expected, NumericsVector4 actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
        Assert.InRange(MathF.Abs(expected.W - actual.W), 0f, tol);
    }

    private readonly record struct Rgba8(byte R, byte G, byte B, byte A);

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        ShaderPreviewState State,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is not SyntheticPassDef def)
            {
                throw new NotSupportedException("Expected SyntheticPassDef.");
            }
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var mergedKeywords = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage);
        }
    }

    private static class BuiltInDxbc
    {
        private readonly record struct SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);
        private static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        public static ShaderPreviewStage BuildWorldTransformVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 8));
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitMat4Mul(body, 0, DxbcOperandType.Input, 0, 0);
            EmitMat4Mul(body, 1, DxbcOperandType.Temp, 0, 4);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildWorldPosVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 8));
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitMat4Mul(body, 0, DxbcOperandType.Input, 0, 0);
            EmitMat4Mul(body, 1, DxbcOperandType.Temp, 0, 4);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildWorldToLightVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 12));
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 3u);
            EmitMat4Mul(body, 0, DxbcOperandType.Input, 0, 0);
            EmitMat4Mul(body, 1, DxbcOperandType.Temp, 0, 4);
            EmitMat4Mul(body, 2, DxbcOperandType.Temp, 0, 8);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0xF), OpSrc(DxbcOperandType.Temp, 2));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 192,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64),
                        new("unity_WorldToLight", 0, 4, 4, true, 1, 128)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildClipPosVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 8));
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitMat4Mul(body, 0, DxbcOperandType.Input, 0, 0);
            EmitMat4Mul(body, 1, DxbcOperandType.Temp, 0, 4);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0xF), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildForwardAddPointPsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 2));
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpCbSrc(0, 0), OpSrcNeg(DxbcOperandType.Input, 1));
            EmitInst(body, DxbcOpcode.Dp3, 0, OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 0));
            EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Rcp, 0, OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 1, 0));
            EmitInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpCbSrc(0, 1), OpSrcSelect(DxbcOperandType.Temp, 1, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("LightParams", Slot: 0, Size: 32,
                    [
                        new("_WorldSpaceLightPos0", 0, 1, 4, false, 1, 0),
                        new("_LightColor0", 0, 1, 4, false, 1, 16)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildForwardAddSpotPsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 1));
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
            EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 3u);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0u, 0u, 0u, 0u));
            EmitInst(body, DxbcOpcode.Max, 0, OpReg(DxbcOperandType.Temp, 0, 0x4), OpSrcSelect(DxbcOperandType.Input, 1, 2), OpImm1(FloatBits(0.0001f)));
            EmitInst(body, DxbcOpcode.Div, 0, OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 2));
            EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Temp, 0), OpImm4(FloatBits(0.5f), FloatBits(0.5f), 0u, 0u));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Lt, 0, OpReg(DxbcOperandType.Temp, 2, 0x1), OpImm1(FloatBits(0f)), OpSrcSelect(DxbcOperandType.Input, 1, 2));
            EmitInst(body, DxbcOpcode.MovC, 0, OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrcSelect(DxbcOperandType.Temp, 2, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(FloatBits(0f)));
            EmitInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpCbSrc(0, 0), OpSrcSelect(DxbcOperandType.Temp, 0, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [new ShaderPreviewBuffer("LightColor", Slot: 0, Size: 16, [new("_LightColor0", 0, 1, 4, false, 1, 0)])],
                [new ShaderPreviewTextureBinding("_LightTexture0", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        }

        public static ShaderPreviewStage BuildForwardAddDirectionalPsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 1));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpCbSrc(0, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [new ShaderPreviewBuffer("DirLight", Slot: 0, Size: 16, [new("_LightColor0", 0, 1, 4, false, 1, 0)])],
                []);
        }

        public static ShaderPreviewStage BuildFogColorOutputPsStage(float scale)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 1));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpCbSrc(0, 0), OpImm4(FloatBits(scale), FloatBits(scale), FloatBits(scale), FloatBits(1f)));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [new ShaderPreviewBuffer("FogParams", Slot: 0, Size: 16, [new("unity_FogColor", 0, 1, 4, false, 1, 0)])],
                []);
        }

        public static ShaderPreviewStage BuildScreenSpaceShadowSamplePsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
            EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0u, 0u, 0u, 0u));
            EmitInst(body, DxbcOpcode.Div, 0, OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 1), OpSrcSelect(DxbcOperandType.Input, 1, 3));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Temp, 0), OpImm4(FloatBits(0.5f), FloatBits(-0.5f), 0u, 0u), OpImm4(FloatBits(0.5f), FloatBits(0.5f), 0u, 0u));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpSrcSelect(DxbcOperandType.Temp, 1, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [],
                [new ShaderPreviewTextureBinding("_ShadowMapTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        }

        public static ShaderPreviewStage BuildCameraTexturesSamplePsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 1), 0x5555u);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 2), 0x5555u);
            EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 4u);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(FloatBits(0.5f), FloatBits(0.5f), 0u, 0u));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 2), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 1, 0x7), OpSrc(DxbcOperandType.Temp, 1), OpSrc(DxbcOperandType.Temp, 2));
            EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 1), OpSrc(DxbcOperandType.Temp, 3));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1.0f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
                ],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [],
                [
                    new ShaderPreviewTextureBinding("_CameraDepthTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D),
                    new ShaderPreviewTextureBinding("_CameraDepthNormalsTexture", 1, 0, ShaderPreviewTextureDimension.Texture2D),
                    new ShaderPreviewTextureBinding("_CameraOpaqueTexture", 2, 0, ShaderPreviewTextureDimension.Texture2D)
                ]);
        }

        public static ShaderPreviewStage BuildGBufferPsStage(NumericsVector4 gb0, NumericsVector4 gb1, NumericsVector4 gb2, NumericsVector4 gb3)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 2, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 3, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(gb0.X), FloatBits(gb0.Y), FloatBits(gb0.Z), FloatBits(gb0.W)));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(FloatBits(gb1.X), FloatBits(gb1.Y), FloatBits(gb1.Z), FloatBits(gb1.W)));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(FloatBits(gb2.X), FloatBits(gb2.Y), FloatBits(gb2.Z), FloatBits(gb2.W)));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 3, 0xF), OpImm4(FloatBits(gb3.X), FloatBits(gb3.Y), FloatBits(gb3.Z), FloatBits(gb3.W)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                    new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF),
                    new("SV_Target", 2, DxbcSystemValue.Target, DxbcComponentType.Float32, 2, 0xF),
                    new("SV_Target", 3, DxbcSystemValue.Target, DxbcComponentType.Float32, 3, 0xF)
                ],
                body);
            return new ShaderPreviewStage(bytecode, [], []);
        }

        public static byte[] BuildSolidColorPs(NumericsVector4 color)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W)));
            EmitInst(body, DxbcOpcode.Ret, 0);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        private static void EmitMat4Mul(List<uint> body, uint dstTemp, DxbcOperandType srcType, uint srcReg, uint cbStart)
        {
            EmitInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 0), OpCbSrc(0, cbStart));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 1), OpCbSrc(0, cbStart + 1), OpSrc(DxbcOperandType.Temp, dstTemp));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 2), OpCbSrc(0, cbStart + 2), OpSrc(DxbcOperandType.Temp, dstTemp));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 3), OpCbSrc(0, cbStart + 3), OpSrc(DxbcOperandType.Temp, dstTemp));
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpSrcNeg(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20) | 0x8000_0000u, 0x41u, reg];
        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpSimple(DxbcOperandType type, uint reg) =>
            [1u | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];
        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];
        private static uint[] OpImm1(uint value) =>
            [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];
        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(static c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(result, result.AsSpan(4, 16));
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
