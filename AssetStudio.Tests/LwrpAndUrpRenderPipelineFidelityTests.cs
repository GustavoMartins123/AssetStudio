#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class LwrpAndUrpRenderPipelineFidelityTests(ITestOutputHelper output)
{
    private static readonly ShaderPreviewStage EmptyStage = new([0x44, 0x58, 0x42, 0x43], [], []);

    private readonly ITestOutputHelper _output = output;

    private static ShaderPreviewBackendKind[] GetAvailableBackends(bool includeOpenGl)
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
        if (includeOpenGl && Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL))
        {
            backends.Add(ShaderPreviewBackendKind.OpenGL);
        }
        Assert.NotEmpty(backends);
        return backends.ToArray();
    }

    [Theory]
    [InlineData(2018, 4, 36, 4, true, "4")]
    [InlineData(2019, 1, 14, 5, true, "5")]
    [InlineData(2019, 2, 21, 6, true, "6")]
    [InlineData(0, 0, 0, 4, true, "4")]
    [InlineData(0, 0, 0, 5, true, "5")]
    [InlineData(0, 0, 0, 6, true, "6")]
    [InlineData(2019, 4, 41, 4, false, "7")]
    [InlineData(2020, 3, 48, 6, false, "10")]
    [InlineData(2021, 3, 45, 7, false, "12")]
    [InlineData(2022, 3, 50, 10, false, "14")]
    [InlineData(6000, 0, 85, 12, false, "17")]
    [InlineData(0, 0, 0, 4, false, "7")]
    [InlineData(0, 0, 0, 6, false, "10")]
    [InlineData(0, 0, 0, 7, false, "12")]
    [InlineData(0, 0, 0, 10, false, "14")]
    [InlineData(0, 0, 0, 12, false, "17")]
    public void LwrpAndUrpGenerationMapping_ResolvesUnityVersionAndAssetVersion(
        int major,
        int minor,
        int build,
        int assetVersion,
        bool isLwrp,
        string expectedGeneration)
    {
        var (file, bw) = CreateSyntheticFile("level0", major, minor, build);
        const long pipeScriptId = 10;
        const long pipeId = 11;
        const long rendererScriptId = 12;
        const long rendererId = 13;

        string ns = isLwrp
            ? PlayerRenderPipelineSettings.LwrpNamespace
            : PlayerRenderPipelineSettings.UniversalNamespace;
        string pipeClass = isLwrp ? "LightweightRenderPipelineAsset" : "UniversalRenderPipelineAsset";
        string rendererClass = isLwrp ? "ForwardRendererData" : "UniversalRendererData";
        string runtimeAsm = isLwrp
            ? "Unity.RenderPipelines.Lightweight.Runtime.dll"
            : "Unity.RenderPipelines.Universal.Runtime.dll";

        AddMonoScript(file, pipeScriptId, pipeClass, ns, runtimeAsm);
        AddMonoScript(file, rendererScriptId, rendererClass, ns, runtimeAsm);

        AddTypeTreeObject(file, bw, 1, ClassIDType.GraphicsSettings, BuildGraphicsSettingsTypeTree(), w =>
            WritePPtr(w, 0, pipeId));

        AddMonoBehaviourWithTypeTree(file, bw, rendererId, 0, 1, rendererScriptId, "TestRenderer",
            [
                Node("int", "m_RenderingMode", 1, false, 4),
                Node("vector", "m_RendererFeatures", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
                Node("int", "m_FileID", 4, false, 4),
                Node("SInt64", "m_PathID", 4, false, 8)
            ],
            w =>
            {
                w.Write(0);
                w.Write(0);
            });

        AddMonoBehaviourWithTypeTree(file, bw, pipeId, 0, 1, pipeScriptId, "PipelineAsset",
            [
                Node("int", "k_AssetVersion", 1, false, 4),
                Node("int", "m_DefaultRendererIndex", 1, false, 4),
                Node("vector", "m_RendererDataList", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
                Node("int", "m_FileID", 4, false, 4),
                Node("SInt64", "m_PathID", 4, false, 8)
            ],
            w =>
            {
                w.Write(assetVersion);
                w.Write(0);
                w.Write(1);
                WritePPtr(w, 0, rendererId);
            });

        EnsureType(file, ClassIDType.GameObject);
        FinalizeSyntheticFile(file, bw);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, file.assetsManager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(isLwrp ? RenderPipelineFamily.Lwrp : RenderPipelineFamily.Urp, data.PipelineDescriptor!.Family);
        Assert.Equal(expectedGeneration, data.PipelineDescriptor.Generation);
        Assert.NotNull(data.UrpSettings);
        int expectedCode = int.Parse(expectedGeneration, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expectedCode, data.UrpSettings!.Value.UrpGeneration);
        Assert.Equal(isLwrp, LwrpPipelineRules.IsLwrpGeneration(expectedCode));
    }

    [Fact]
    public void LwrpAndExplicitRenderingModes_GateClusteredAndUrpOnlyKeywordsAndAcceptLwrpSubShaders()
    {
        Assert.True(LwrpPipelineRules.IsLwrpGeneration(4));
        Assert.True(LwrpPipelineRules.IsLwrpGeneration(5));
        Assert.True(LwrpPipelineRules.IsLwrpGeneration(6));
        Assert.False(LwrpPipelineRules.IsLwrpGeneration(0));
        Assert.False(LwrpPipelineRules.IsLwrpGeneration(7));
        Assert.False(LwrpPipelineRules.IsLwrpGeneration(17));

        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        string[] allClusterAndUrpKeywords =
        [
            "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX",
            "_DBUFFER_MRT1", "_DBUFFER_MRT2", "_DBUFFER_MRT3", "_DECAL_LAYERS",
            "_WRITE_RENDERING_LAYERS", "_LIGHT_LAYERS", "_GBUFFER_NORMALS_OCT",
            "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
            "_SHADOWS_SOFT_HIGH", "_SCREEN_SPACE_OCCLUSION", "_REFLECTION_PROBE_ATLAS"
        ];

        var lwrpPass = new SyntheticPassDef(
            "LightweightForward",
            "LightweightForward",
            new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: allClusterAndUrpKeywords.Select(static k => (new[] { k }, EmptyStage)).Prepend((Array.Empty<string>(), EmptyStage)).ToArray());
        var lwrpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "LightweightPipeline" },
            string.Empty,
            [lwrpPass]);
        var lwrpReader = new SyntheticShaderPreviewReader("Lightweight Render Pipeline/Lit", [lwrpSub]);

        Assert.True(LwrpPipelineRules.IsLwrpSubShader(lwrpSub, lwrpReader.Name));
        Assert.True(UrpRenderPipelineProvider.Instance.CanHandle(lwrpReader, lwrpSub));
        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(lwrpReader, lwrpPass, lwrpSub.Passes, BuiltInLightingPass.None, 1));

        var lwrpSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 2,
            DecalTechnique: 1,
            DBufferSurfaceData: 2,
            DecalLayers: true,
            SsaoEnabled: true,
            ReflectionProbeAtlas: true)
        {
            LightLayers = true,
            AccurateGbufferNormals = true,
            ScreenSpaceShadowsEnabled = true,
            UrpGeneration = 6
        };
        var lwrpOpts = new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true)
        {
            UseUniversalPipeline = true,
            IsLwrp = true,
            UrpSettings = lwrpSettings,
            AdditionalLightCount = 16,
            ReflectionProbeCount = 4
        };
        var (lwrpKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            lwrpReader, lwrpPass, RenderPipelineKind.Urp,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "_DBUFFER_MRT3", "_DECAL_LAYERS",
                "_WRITE_RENDERING_LAYERS", "_LIGHT_LAYERS", "_GBUFFER_NORMALS_OCT", "_MAIN_LIGHT_SHADOWS_SCREEN"
            },
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            lwrpOpts);

        Assert.DoesNotContain("_FORWARD_PLUS", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_CLUSTER_LIGHT_LOOP", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_DBUFFER_MRT1", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_DBUFFER_MRT2", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_DBUFFER_MRT3", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_DECAL_LAYERS", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_WRITE_RENDERING_LAYERS", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_LIGHT_LAYERS", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_GBUFFER_NORMALS_OCT", (IReadOnlySet<string>)lwrpKw);
        Assert.DoesNotContain("_MAIN_LIGHT_SHADOWS_SCREEN", (IReadOnlySet<string>)lwrpKw);
        Assert.Contains("_ADDITIONAL_LIGHTS", (IReadOnlySet<string>)lwrpKw);

        Assert.True(UrpPipelineRules.IsDisfavoredUniversalKeyword("_DBUFFER_MRT2", lwrpSettings, isLwrp: true));
        Assert.True(UrpPipelineRules.IsDisfavoredUniversalKeyword("_LIGHT_LAYERS", lwrpSettings, isLwrp: true));
        Assert.False(UrpPipelineRules.IsDisfavoredUniversalKeyword("_DBUFFER_MRT2", lwrpSettings with { UrpGeneration = 17 }, isLwrp: false));
        Assert.False(UrpPipelineRules.IsDisfavoredUniversalKeyword("_LIGHT_LAYERS", lwrpSettings with { UrpGeneration = 17 }, isLwrp: false));

        var urpPass = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: allClusterAndUrpKeywords.Select(static k => (new[] { k }, EmptyStage)).Prepend((Array.Empty<string>(), EmptyStage)).ToArray());
        var urpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [urpPass]);
        var urpReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [urpSub]);

        foreach (int nonClusteredMode in new[] { 0, 1 })
        {
            var opts = new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: nonClusteredMode) { UrpGeneration = 17 },
                AdditionalLightCount = 16,
                ReflectionProbeCount = 6
            };
            var (kw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
                urpReader, urpPass, RenderPipelineKind.Urp,
                new HashSet<string>(StringComparer.Ordinal),
                new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                opts);
            Assert.DoesNotContain("_FORWARD_PLUS", (IReadOnlySet<string>)kw);
            Assert.DoesNotContain("_CLUSTER_LIGHT_LOOP", (IReadOnlySet<string>)kw);
            Assert.Contains("_ADDITIONAL_LIGHTS", (IReadOnlySet<string>)kw);
        }

        foreach (int clusteredMode in new[] { 2, 3 })
        {
            var opts = new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: clusteredMode) { UrpGeneration = 17 },
                AdditionalLightCount = 1,
                ReflectionProbeCount = 0
            };
            var (kw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
                urpReader, urpPass, RenderPipelineKind.Urp,
                new HashSet<string>(StringComparer.Ordinal),
                new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                opts);
            Assert.True(kw.Contains("_CLUSTER_LIGHT_LOOP") || kw.Contains("_FORWARD_PLUS"),
                $"RenderingMode={clusteredMode} must enable clustered lighting keyword.");
        }
    }

    [Fact]
    public void AllUrpAndLwrpShaderFamilies_ClassifyInferKeywordsAndPreserveRenderStates()
    {
        Assert.Equal(ShaderPreviewSubFamily.UrpLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpSimpleLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Simple Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Unlit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpBakedLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Baked Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpComplexLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Complex Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpTerrainLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Terrain/Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpParticlesLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Particles/Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpParticlesSimpleLit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Particles/Simple Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpParticlesUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Particles/Unlit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpDecal, MaterialPbrApproximationResolver.ClassifySubFamily("Shader Graphs/Decal").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpDecal, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/Decal").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpSprite2D, MaterialPbrApproximationResolver.ClassifySubFamily("Universal Render Pipeline/2D/Sprite-Lit-Default").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.UrpSprite2D, MaterialPbrApproximationResolver.ClassifySubFamily("Sprite-Lit-Default").SubFamily);
        Assert.True(MaterialPbrApproximationResolver.IsUrpSubFamily(ShaderPreviewSubFamily.UrpDecal));
        Assert.True(MaterialPbrApproximationResolver.IsUrpSubFamily(ShaderPreviewSubFamily.UrpParticlesSimpleLit));
        Assert.True(MaterialPbrApproximationResolver.IsUrpSubFamily(ShaderPreviewSubFamily.UrpSprite2D));

        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        string[] litKeywords =
        [
            "_SPECULAR_SETUP", "_SPECGLOSSMAP", "_PARALLAXMAP", "_DETAIL_MULX2", "_OCCLUSIONMAP",
            "_CLEARCOAT", "_CLEARCOATMAP", "_NORMALMAP", "_METALLICSPECGLOSSMAP", "_EMISSION",
            "_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT", "_SHADOWS_SOFT_HIGH", "LIGHTMAP_ON"
        ];
        var litPass = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: litKeywords.Select(static k => (new[] { k }, EmptyStage)).Prepend((Array.Empty<string>(), EmptyStage)).ToArray());
        var gbufferPass = new SyntheticPassDef(
            "GBuffer",
            "UniversalGBuffer",
            new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage), (["_GBUFFER_NORMALS_OCT", "_SHADOWS_SOFT_HIGH"], emptyStage)]);
        var forwardOnlyPass = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForwardOnly",
            new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage), (["_CLEARCOAT", "_CLEARCOATMAP"], emptyStage)]);
        var outlinePass = new SyntheticPassDef(
            "Outline",
            "SRPDefaultUnlit",
            new ShaderPreviewState { Cull = ShaderPreviewCull.Front, ZWrite = true },
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage)],
            RenderState: "Cull Front");
        var blendedUnlitPass = new SyntheticPassDef(
            "AdditiveRim",
            "SRPDefaultUnlit",
            new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.SrcAlpha, Destination = ShaderPreviewBlend.One },
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage)],
            RenderState: "Blend SrcAlpha One");
        var plainUnlitFallbackPass = new SyntheticPassDef(
            "UnlitFallback",
            "SRPDefaultUnlit",
            new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZWrite = true },
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage)]);

        var urpTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" };
        var litSub = new ShaderPreviewSubShader(urpTags, string.Empty, [litPass, gbufferPass]);
        var litReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [litSub]);
        var simpleLitReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Simple Lit", [litSub]);
        var complexSub = new ShaderPreviewSubShader(urpTags, string.Empty, [forwardOnlyPass, gbufferPass]);
        var complexReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Complex Lit", [complexSub]);
        var boundTex = MakeBoundTexEnv();

        var litKw = new HashSet<string>(StringComparer.Ordinal);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(
            litReader, litSub, material: null, litKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_WorkflowMode"] = new(0f, 0f, 0f, 0f) },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal)
            {
                ["_ParallaxMap"] = boundTex,
                ["_DetailAlbedoMap"] = boundTex,
                ["_OcclusionMap"] = boundTex,
                ["_SpecGlossMap"] = boundTex
            },
            linearColorSpace: true);
        Assert.Contains("_SPECULAR_SETUP", (IReadOnlySet<string>)litKw);
        Assert.Contains("_SPECGLOSSMAP", (IReadOnlySet<string>)litKw);
        Assert.Contains("_PARALLAXMAP", (IReadOnlySet<string>)litKw);
        Assert.Contains("_DETAIL_MULX2", (IReadOnlySet<string>)litKw);
        Assert.Contains("_OCCLUSIONMAP", (IReadOnlySet<string>)litKw);

        var (shadowKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            litReader, litPass, RenderPipelineKind.Urp, litKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: false)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 17 }
            });
        Assert.Contains("_SHADOWS_SOFT_HIGH", (IReadOnlySet<string>)shadowKw);

        var invalidMat = CreateSyntheticMaterial(
            validKeywords: ["_ALPHATEST_ON"],
            invalidKeywords: ["_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT"]);
        var invalidKw = new HashSet<string>(invalidMat.m_ValidKeywords, StringComparer.Ordinal);
        invalidKw.ExceptWith(invalidMat.m_InvalidKeywords);
        UrpRenderPipelineProvider.InferStructuralSurfaceKeywords(
            litReader, litSub, invalidMat, invalidKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_AlphaClip"] = new(1f, 0f, 0f, 0f),
                ["_Surface"] = new(1f, 0f, 0f, 0f)
            });
        Assert.DoesNotContain("_ALPHATEST_ON", (IReadOnlySet<string>)invalidKw);
        Assert.DoesNotContain("_SURFACE_TYPE_TRANSPARENT", (IReadOnlySet<string>)invalidKw);

        var simpleKw = new HashSet<string>(StringComparer.Ordinal);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(
            simpleLitReader, litSub, material: null, simpleKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal) { ["_SpecGlossMap"] = boundTex },
            linearColorSpace: true);
        Assert.Contains("_SPECGLOSSMAP", (IReadOnlySet<string>)simpleKw);

        var simpleDoc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            "SimpleMat", "Universal Render Pipeline/Simple Lit",
            floats: new Dictionary<string, float>(StringComparer.Ordinal) { ["_SmoothnessSource"] = 1f });
        Assert.Equal(MaterialFidelityLevel.Approximate, simpleDoc.OverallFidelity);
        Assert.Contains(simpleDoc.StandardProperties, static p => p.Name == "_SmoothnessSource" && p.MappedPbrSlot == "SmoothnessChannel");
        var simpleSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "SimpleMat", "Universal Render Pipeline/Simple Lit",
            new Dictionary<string, Color>(StringComparer.Ordinal),
            new Dictionary<string, float>(StringComparer.Ordinal) { ["_SmoothnessSource"] = 1f },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            renderQueue: -1);
        Assert.Contains(simpleSurface.ApproximatedFeatures, static note => note.Contains("Blinn-Phong", StringComparison.OrdinalIgnoreCase));

        var unlitRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties("UnlitMat", "Universal Render Pipeline/Unlit");
        Assert.True(unlitRec.IsUnlit);

        var bakedLitRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties("BakedLitMat", "Universal Render Pipeline/Baked Lit");
        Assert.True(bakedLitRec.IsUnlit);
        var (bakedKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            litReader, litPass, RenderPipelineKind.Urp,
            new HashSet<string>(["LIGHTMAP_ON"], StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: false, EnableLightmap: true)
            {
                UseUniversalPipeline = true
            });
        Assert.Contains("LIGHTMAP_ON", (IReadOnlySet<string>)bakedKw);

        var ccMapKw = new HashSet<string>(StringComparer.Ordinal);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(
            complexReader, complexSub, material: null, ccMapKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal) { ["_ClearCoatMap"] = boundTex },
            linearColorSpace: true);
        Assert.Contains("_CLEARCOATMAP", (IReadOnlySet<string>)ccMapKw);

        var ccScalarKw = new HashSet<string>(StringComparer.Ordinal);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(
            complexReader, complexSub, material: null, ccScalarKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_ClearCoatMask"] = new(0.8f, 0f, 0f, 0f) },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            linearColorSpace: true);
        Assert.Contains("_CLEARCOAT", (IReadOnlySet<string>)ccScalarKw);

        var ccDoc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            "ComplexMat", "Universal Render Pipeline/Complex Lit",
            texEnvs: new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal) { ["_ClearCoatMap"] = boundTex });
        var ccSlot = Assert.Single(ccDoc.TextureSlots, static t => t.PropertyName == "_ClearCoatMap");
        Assert.True(ccSlot.IsLinear);
        Assert.False(ccSlot.IsSrgb);

        var deferredSettings = new Scene3DUrpRendererSettings(RenderingMode: 1) { UrpGeneration = 17 };
        Assert.Same(
            forwardOnlyPass,
            UrpRenderPipelineProvider.SelectDeferredOrForwardColorPass(complexReader, complexSub, complexSub.Passes, deferredSettings, isTransparent: false));

        RunTerrainLitHolesFallbackAndBlendHeightChecks();

        Assert.Contains("_SOFTPARTICLES_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_FLIPBOOKBLENDING_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);
        Assert.Contains("_DISTORTION_ON", (IReadOnlySet<string>)RenderPipelineKeywordMatcher.StructuralSurfaceKeywords);

        var particlesSimpleSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "ParticleSimple", "Universal Render Pipeline/Particles/Simple Lit",
            new Dictionary<string, Color>(StringComparer.Ordinal),
            new Dictionary<string, float>(StringComparer.Ordinal),
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            renderQueue: -1);
        Assert.Equal(MaterialPbrWorkflow.SpecularGlossiness, particlesSimpleSurface.Workflow);

        var particlesUnlitDoc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            "ParticleUnlit", "Universal Render Pipeline/Particles/Unlit");
        Assert.Equal(MaterialFidelityLevel.Approximate, particlesUnlitDoc.OverallFidelity);

        var additivePreserveRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            "ParticleAddPreserve", "Universal Render Pipeline/Particles/Lit",
            floats: new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["_Surface"] = 1f,
                ["_Blend"] = 0f,
                ["_BlendModePreserveSpecular"] = 1f,
                ["_ColorMode"] = 1f
            });
        var additivePreserveFb = ScenePbrMaterials.BuildFallbackPbrMaterialData(
            CreateRenderItem("Universal Render Pipeline/Particles/Lit", additivePreserveRec, alphaMode: 2),
            null, null, null);
        Assert.True(additivePreserveFb.IsPremultipliedAlpha);
        Assert.Equal(ShaderPreviewBlend.One, additivePreserveFb.SrcBlend);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, additivePreserveFb.DstBlend);
        Assert.False(additivePreserveFb.IsAdditiveBlend);

        var additiveBlendRec = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            "ParticleAdditiveBlend", "Universal Render Pipeline/Particles/Lit",
            floats: new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["_Surface"] = 1f,
                ["_Blend"] = 2f
            });
        var additiveBlendFb = ScenePbrMaterials.BuildFallbackPbrMaterialData(
            CreateRenderItem("Universal Render Pipeline/Particles/Lit", additiveBlendRec, alphaMode: 2),
            null, null, null);
        Assert.True(additiveBlendFb.IsAdditiveBlend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, additiveBlendFb.SrcBlend);
        Assert.Equal(ShaderPreviewBlend.One, additiveBlendFb.DstBlend);

        var colorModeDoc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            "ParticleColorMode", "Universal Render Pipeline/Particles/Unlit",
            floats: new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["_Surface"] = 1f,
                ["_ColorMode"] = 2f
            });
        Assert.Contains(colorModeDoc.StandardProperties, static p => p.Name == "_ColorMode" && p.MappedPbrSlot == "ParticleColorMode");
        var alphaWithColorModeFb = ScenePbrMaterials.BuildFallbackPbrMaterialData(
            CreateRenderItem("Universal Render Pipeline/Particles/Unlit", colorModeDoc.Reconstructed!, alphaMode: 2),
            null, null, null);
        Assert.NotEqual(ShaderPreviewBlendOp.RevSub, alphaWithColorModeFb.BlendOp);

        string[] decalLightModes =
        [
            "DBufferProjector", "DecalScreenSpaceProjector", "DecalGBufferProjector", "DecalProjectorForwardEmissive",
            "DBufferMesh", "DecalScreenSpaceMesh", "DecalGBufferMesh", "DecalMeshForwardEmissive"
        ];
        foreach (string mode in decalLightModes)
        {
            var decalPass = new SyntheticPassDef(
                mode, mode, new ShaderPreviewState(),
                VertexVariants: [([], emptyStage)],
                PixelVariants:
                [
                    ([], emptyStage),
                    (["_DBUFFER_MRT2", "_DECAL_LAYERS", "_WRITE_RENDERING_LAYERS", "_DECAL_NORMAL_BLEND_HIGH"], emptyStage)
                ]);
            var decalSub = new ShaderPreviewSubShader(urpTags, string.Empty, [decalPass]);
            var decalReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Decal", [decalSub]);
            Assert.True(
                UrpRenderPipelineProvider.Instance.IsColorPass(decalReader, decalPass, decalSub.Passes, BuiltInLightingPass.None, 1),
                $"Expected decal pass '{mode}' to be accepted as color pass for decal-only shader.");

            var (decalKw, _) = UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(
                decalReader, decalPass, new HashSet<string>(StringComparer.Ordinal),
                new Scene3DUrpRendererSettings(RenderingMode: 0, DecalTechnique: 1, DBufferSurfaceData: 1, DecalLayers: true, DecalNormalBlend: 2)
                {
                    UrpGeneration = 17
                });
            if (mode.Contains("DBuffer", StringComparison.Ordinal))
            {
                Assert.Contains("_DBUFFER_MRT2", (IReadOnlySet<string>)decalKw);
            }
            else if (mode.Contains("ScreenSpace", StringComparison.Ordinal) || mode.Contains("GBuffer", StringComparison.Ordinal))
            {
                Assert.Contains("_DECAL_NORMAL_BLEND_HIGH", (IReadOnlySet<string>)decalKw);
            }
            Assert.Contains("_DECAL_LAYERS", (IReadOnlySet<string>)decalKw);
            Assert.Contains("_WRITE_RENDERING_LAYERS", (IReadOnlySet<string>)decalKw);
        }

        const string guidTexName = "Texture2D_0123456789ABCDEF0123456789ABCDEF";
        var graphPass = new SyntheticPassDef(
            "Forward", "UniversalForward", new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage), (["_NORMALMAP", "_METALLICSPECGLOSSMAP", "_EMISSION"], emptyStage)]);
        var graphSub = new ShaderPreviewSubShader(urpTags, string.Empty, [graphPass, outlinePass, blendedUnlitPass, plainUnlitFallbackPass]);
        var graphReader = new SyntheticShaderPreviewReader(
            "Custom/OpaqueNamedGraph",
            [graphSub],
            textureDefaults: new Dictionary<string, string>(StringComparer.Ordinal) { [guidTexName] = "white" });

        Assert.True(ShaderGraphRules.IsShaderGraphReader(graphReader));
        var graphMat = CreateSyntheticMaterial(
            validKeywords: ["CUSTOM_UNRELATED_KW"],
            invalidKeywords: [],
            texEnvs: new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal)
            {
                ["_BumpMap"] = boundTex,
                ["_MetallicGlossMap"] = boundTex,
                ["_EmissionMap"] = boundTex
            });
        var graphKw = new HashSet<string>(graphMat.m_ValidKeywords, StringComparer.Ordinal);
        ShaderGraphRules.InferStructuralSurfaceKeywords(
            graphReader, graphSub, graphMat, graphKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal));
        Assert.Contains("CUSTOM_UNRELATED_KW", (IReadOnlySet<string>)graphKw);
        Assert.Contains("_NORMALMAP", (IReadOnlySet<string>)graphKw);
        Assert.Contains("_METALLICSPECGLOSSMAP", (IReadOnlySet<string>)graphKw);
        Assert.Contains("_EMISSION", (IReadOnlySet<string>)graphKw);

        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(graphReader, graphPass, graphSub.Passes, BuiltInLightingPass.None, 1));
        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(graphReader, outlinePass, graphSub.Passes, BuiltInLightingPass.None, 1));
        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(graphReader, blendedUnlitPass, graphSub.Passes, BuiltInLightingPass.None, 1));
        Assert.False(UrpRenderPipelineProvider.Instance.IsColorPass(graphReader, plainUnlitFallbackPass, graphSub.Passes, BuiltInLightingPass.None, 1));
    }

    [Theory]
    [InlineData(1, false, "_MAIN_LIGHT_SHADOWS")]
    [InlineData(2, false, "_MAIN_LIGHT_SHADOWS_CASCADE")]
    [InlineData(3, false, "_MAIN_LIGHT_SHADOWS_CASCADE")]
    [InlineData(4, false, "_MAIN_LIGHT_SHADOWS_CASCADE")]
    [InlineData(4, true, "_MAIN_LIGHT_SHADOWS_SCREEN")]
    public void UniversalForward_UsesOnlyTheShadowVariantForTheActiveAtlas(int cascades, bool screenSpace, string expected)
    {
        string[] modes = ["_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN"];
        var pass = new SyntheticPassDef(
            "Forward", "UniversalForward", new ShaderPreviewState(),
            VertexVariants: [([], EmptyStage)],
            PixelVariants: modes.Select(static k => (new[] { k }, EmptyStage)).Prepend((Array.Empty<string>(), EmptyStage)).ToArray());
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string> { ["RenderPipeline"] = "UniversalPipeline" }, string.Empty, [pass]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [sub]);
        var environment = new Scene3DEnvironmentInfo
        {
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { ScreenSpaceShadowsEnabled = screenSpace, UrpGeneration = 14 },
            ShadowSettings = new Scene3DShadowSettingsInfo(150f, cascades, 1f / 3f, new NumericsVector3(0.067f, 0.2f, 0.467f),
                0.1f, 2048, 1024, true, 2, 1, IsOriginalData: true)
        };
        var options = Scene3DShaderPrepareOptions.ForEnvironment(Scene3DShaderPrepareOptions.Default, environment)!;
        var inherited = new HashSet<string>(modes, StringComparer.Ordinal);
        var values = new Dictionary<string, NumericsVector4>();
        var (active, allowed) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp, inherited, values, options);
        Assert.Equal(expected, Assert.Single(modes, active.Contains));
        Assert.Equal(expected, Assert.Single(modes, allowed.Contains));

        values["_ReceiveShadows"] = NumericsVector4.Zero;
        var (disabled, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp, inherited, values, options);
        Assert.DoesNotContain(modes, disabled.Contains);
    }

    [Fact]
    public void UrpLightingPaths_ForwardPlusNon16By9DynamicBinsUnboundedHdrAndDeferredPlusRouting()
    {
        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        string[] declared =
        [
            "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
            "_SHADOWS_SOFT_HIGH", "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX"
        ];
        var pass = new SyntheticPassDef(
            "Forward", "UniversalForward", new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: declared.Select(static k => (new[] { k }, EmptyStage)).Prepend((Array.Empty<string>(), EmptyStage)).ToArray());
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [pass]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [sub]);

        var (screenShadowKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: false)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { ScreenSpaceShadowsEnabled = true, UrpGeneration = 17 }
            });
        Assert.Contains("_MAIN_LIGHT_SHADOWS_SCREEN", (IReadOnlySet<string>)screenShadowKw);
        Assert.Contains("_SHADOWS_SOFT_HIGH", (IReadOnlySet<string>)screenShadowKw);

        var (stdShadowKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: false)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { ScreenSpaceShadowsEnabled = false, UrpGeneration = 17 }
            });
        Assert.Contains("_MAIN_LIGHT_SHADOWS", (IReadOnlySet<string>)stdShadowKw);
        Assert.DoesNotContain("_MAIN_LIGHT_SHADOWS_SCREEN", (IReadOnlySet<string>)stdShadowKw);

        var (disabledAddKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: true)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { AdditionalLightsRenderingMode = 0, UrpGeneration = 17 }
            });
        Assert.DoesNotContain("_ADDITIONAL_LIGHTS", (IReadOnlySet<string>)disabledAddKw);
        Assert.DoesNotContain("_ADDITIONAL_LIGHTS_VERTEX", (IReadOnlySet<string>)disabledAddKw);

        var (perPixelAddKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: true)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { AdditionalLightsRenderingMode = 1, UrpGeneration = 17 }
            });
        Assert.Contains("_ADDITIONAL_LIGHTS", (IReadOnlySet<string>)perPixelAddKw);
        Assert.DoesNotContain("_ADDITIONAL_LIGHTS_VERTEX", (IReadOnlySet<string>)perPixelAddKw);

        var (perVertexAddKw, _) = Scene3DKeywordPolicy.BuildScene3DPassKeywords(
            reader, pass, RenderPipelineKind.Urp,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: true)
            {
                UseUniversalPipeline = true,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { AdditionalLightsRenderingMode = 2, UrpGeneration = 17 }
            });
        Assert.Contains("_ADDITIONAL_LIGHTS_VERTEX", (IReadOnlySet<string>)perVertexAddKw);
        Assert.DoesNotContain("_ADDITIONAL_LIGHTS", (IReadOnlySet<string>)perVertexAddKw);

        var lights = new List<Scene3DLightInfo>(12);
        for (int i = 0; i < 12; i++)
        {
            float intensity = i == 0 ? 120f : 4f + i;
            lights.Add(new Scene3DLightInfo(
                $"Pt{i}",
                LightType.Point,
                new NumericsVector3(-3f + i * 0.5f, 0f, -2f),
                new NumericsVector3(1f, 0.8f, 0.5f),
                intensity,
                Range: 12f,
                IsEnabled: true,
                RenderingLayerMask: 1u << (i % 4)));
        }

        var (view, proj, _, near, far) = CreateFrontCamera(distance: 6f);
        var clusterCam = new ForwardPlusClusterCamera(view, proj, near, far, IsOrthographic: false, FlipScreenY: true, TileCountX: 16, TileCountY: 9, MaxZBins: 128);
        var packed = UrpRenderPipelineProvider.PackForwardPlusData(
            lights,
            linearColorSpace: true,
            reflectionProbeCount: 2,
            additionalLightStride: UrpRenderPipelineProvider.AdditionalLightStructBytesWithLayerMask,
            clusterCamera: clusterCam,
            viewportAspect: 1.0f);

        Assert.Equal(12, packed.Count);
        Assert.True(packed.Colors[0].X > 64f, $"Expected unbounded HDR intensity >64, got {packed.Colors[0].X}.");
        Assert.Equal(128f, packed.FpParams2.X);
        Assert.Equal(12f, packed.FpParams1.X);
        Assert.Equal(12f, packed.FpParams1.Y);
        Assert.True(packed.ZBinBufferBytes.Length > 64 * 16);
        Assert.True(packed.TileBufferBytes.Length >= 144 * 4);
        Assert.Equal(0, packed.ZBinBufferBytes.Length % 16);
        Assert.Equal(0, packed.TileBufferBytes.Length % 16);

        byte[] sb80 = packed.GetStructuredBufferBytesForStride(UrpRenderPipelineProvider.AdditionalLightStructBytesLegacy);
        byte[] sb84 = packed.GetStructuredBufferBytesForStride(UrpRenderPipelineProvider.AdditionalLightStructBytesWithLayerMask);
        Assert.Equal(12 * 80, sb80.Length);
        Assert.Equal(12 * 84, sb84.Length);
        Assert.Equal(1u << 1, BinaryPrimitives.ReadUInt32LittleEndian(sb84.AsSpan(84 + 80, 4)));

        UrpRenderPipelineProvider.ComputePerObjectLightIndices(packed, NumericsVector3.Zero, out var ld, out _, out _, isClustered: true);
        Assert.True(ld.X >= 0f);

        UrpPassDescriptor[] dualPasses =
        [
            new("GBuffer", "UniversalGBuffer"),
            new("Forward", "UniversalForward")
        ];
        var deferredDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "DualMat", "Universal Render Pipeline/Lit", dualPasses,
            isTransparent: false,
            rendererMode: UrpRenderingPathMode.Deferred,
            deferredResolveAvailable: true);
        var deferredPlusDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "DualMat", "Universal Render Pipeline/Lit", dualPasses,
            isTransparent: false,
            rendererMode: UrpRenderingPathMode.DeferredPlus,
            deferredResolveAvailable: true);
        var forwardPlusDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "DualMat", "Universal Render Pipeline/Lit", dualPasses,
            isTransparent: false,
            rendererMode: UrpRenderingPathMode.ForwardPlus,
            deferredResolveAvailable: true);

        Assert.Equal(UrpDeferredRouteKind.DeferredGBuffer, deferredDecision.Route);
        Assert.False(deferredDecision.UsesClusteredLighting);
        Assert.Equal(UrpDeferredRouteKind.DeferredGBuffer, deferredPlusDecision.Route);
        Assert.True(deferredPlusDecision.UsesClusteredLighting);
        Assert.Equal(UrpDeferredRouteKind.Forward, forwardPlusDecision.Route);
        Assert.True(forwardPlusDecision.UsesClusteredLighting);

        UrpPassDescriptor[] complexPasses =
        [
            new("GBuffer", "UniversalGBuffer"),
            new("ForwardOnly", "UniversalForwardOnly")
        ];
        var fwdOnlyDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "ComplexMat", "Universal Render Pipeline/Complex Lit", complexPasses,
            isTransparent: false,
            rendererMode: UrpRenderingPathMode.Deferred,
            deferredResolveAvailable: true);
        Assert.Equal(UrpDeferredRouteKind.PostDeferredForwardOnly, fwdOnlyDecision.Route);
    }

    [Fact]
    public void UrpDeferredBytecode_PassesSpirVBinaryValidatorSpirVValAndGlsl_AndPreparesDepthOnly()
    {
        var glslProfile = new GlslTargetProfile(430, true, true, true, true, true, true);
        (string Name, byte[] VertexDxbc, byte[] PixelDxbc)[] targets =
        [
            ("UrpDeferredSceneResolve", SceneRendererBuiltinShaders.FullscreenVs, UrpDeferredLighting.ScenePixelBytecode),
            ("UrpDeferredPreviewResolve", UrpDeferredLighting.PreviewVertexBytecode, UrpDeferredLighting.PreviewPixelBytecode)
        ];

        foreach (var (name, vsBytes, psBytes) in targets)
        {
            AssertValidDxbcHeader(name, psBytes);

            var parsedPs = DxbcParser.Parse(psBytes);
            byte[] spv1 = VulkanDxbcToSpirVTranslator.Translate(parsedPs, VulkanShaderTargetProfile.DefaultVulkan11);
            byte[] spv2 = VulkanDxbcToSpirVTranslator.Translate(parsedPs, VulkanShaderTargetProfile.DefaultVulkan11);
            Assert.True(spv1.AsSpan().SequenceEqual(spv2), $"{name}: non-deterministic SPIR-V output.");
            Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(spv1.AsSpan(0, 4)));

            var binaryResult = SpirVBinaryValidator.Validate(spv1);
            Assert.True(binaryResult.InstructionCount > 0, $"{name}: empty SPIR-V instruction stream.");

            bool isValid = SpirVExternalValidator.TryValidateWithSpirVVal(spv1, "vulkan1.1", out string? diagnostics, out bool toolAvailable);
            Assert.True(toolAvailable, $"spirv-val must be installed and available to validate {name}.");
            Assert.True(isValid, $"spirv-val failed for {name}: {diagnostics}");

            var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vsBytes, psBytes, glslProfile));
            Assert.NotNull(glsl.Vertex);
            Assert.NotNull(glsl.Fragment);
            Assert.Contains("gl_Position", glsl.Vertex!.GlslSource, StringComparison.Ordinal);
            Assert.Contains("void main()", glsl.Fragment!.GlslSource, StringComparison.Ordinal);
        }

        var vs = UrpTestDxbc.BuildWorldTransformVsStage();
        var ps = UrpTestDxbc.BuildSolidColorStage(new NumericsVector4(0.5f, 0.5f, 0.5f, 1f));
        var fwdDef = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], vs)], [([], ps)]);
        var depthDef = new SyntheticPassDef("DepthOnly", "DepthOnly", new ShaderPreviewState { ColorMask = 0 }, [([], vs)], [([], ps)]);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [fwdDef, depthDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [sub]);
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [6000, 0, 85];
        var opts = new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: false)
        {
            UseUniversalPipeline = true,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 17 }
        };

        var ctx = new ShaderPreparationContext(
            shader, reader, null, static (_, _) => { }, static _ => null,
            CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), opts, false, null, null, false, false)
        {
            SubShader = sub,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            Geometry = ShaderPreviewGeometry.Sphere,
            RenderQueue = 2000,
            LinearColorSpace = true,
            Values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            TextureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            Passes =
            [
                (reader, sub, fwdDef),
                (reader, sub, depthDef)
            ],
            EnabledPassDefinitions = [fwdDef, depthDef],
            MaterialKeywords = new HashSet<string>(StringComparer.Ordinal),
            EnabledKeywords = new HashSet<string>(StringComparer.Ordinal),
            Lights = [new ShaderPreviewLight(NumericsVector3.UnitZ, NumericsVector3.One)],
            PreparedDraws = [new ShaderPreviewDraw(reader.PreparePass(sub, fwdDef, new HashSet<string>(), new Dictionary<string, NumericsVector4>()), new ShaderPreviewLight(NumericsVector3.UnitZ, NumericsVector3.One))]
        };
        AuxiliaryPassesStage.PreparePreAnimationAuxiliaryPasses(ctx);
        Assert.NotNull(ctx.DepthOnlyDraw);
        Assert.Equal("DepthOnly", ctx.DepthOnlyDraw!.Pass.LightMode);
    }

    [Fact]
    public void UrpDeferredScene_UniversalForwardOnlyCompositesAfterDeferredResolveRespectingDepth()
    {
        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1) { UrpGeneration = 17 }
        };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.One, 1.5f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), IsSun: true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, env, eye);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var deferredGreen = BuildUrpDeferredMaterial(
            "Synthetic/DeferredGreen",
            declareBakedGiSh: true,
            keywords: [],
            new NumericsVector4(0.10f, 0.85f, 0.12f, 0f),
            new NumericsVector4(0.04f, 0f, 0f, 1f),
            new NumericsVector4(0f, 0f, 1f, 0.2f),
            NumericsVector4.Zero);
        var forwardOnlyRed = BuildUrpForwardOnlyMaterial("Synthetic/ForwardOnlyRed", new NumericsVector4(0.92f, 0.08f, 0.08f, 1f));
        var forwardOnlyBlue = BuildUrpForwardOnlyMaterial("Synthetic/ForwardOnlyBlue", new NumericsVector4(0.08f, 0.12f, 0.92f, 1f));

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(2.0f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0f), 5.0f),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.6f, 0.8f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.9f, 0f, 0.6f), 4.4f),
            new(2, 3, 1, NumericsMatrix4x4.CreateScale(0.6f, 0.8f, 1f) * NumericsMatrix4x4.CreateTranslation(0.9f, 0f, -0.6f), 5.6f)
        ];

        var (cx, cy) = ProjectWorldToPixel(new NumericsVector3(0f, 0f, 0f), view, projection, size, size);
        var (lx, ly) = ProjectWorldToPixel(new NumericsVector3(-0.9f, 0f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new NumericsVector3(0.9f, 0f, 0f), view, projection, size, size);

        foreach (var backend in GetAvailableBackends(includeOpenGl: false))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.AddMaterial(1, deferredGreen);
            renderer.AddMaterial(2, forwardOnlyRed);
            renderer.AddMaterial(3, forwardOnlyBlue);

            var pixels = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels;
            var center = ReadPixel(pixels, size, cx, cy);
            var closerOverlap = ReadPixel(pixels, size, lx, ly);
            var fartherOverlap = ReadPixel(pixels, size, rx, ry);

            Assert.True(center.G > center.R + 40 && center.G > center.B + 40, $"[{backend}] Expected deferred green center, got {center}.");
            Assert.True(closerOverlap.R > closerOverlap.G + 60, $"[{backend}] Closer UniversalForwardOnly red must win after Deferred resolve, got {closerOverlap}.");
            Assert.True(fartherOverlap.G > fartherOverlap.B + 40, $"[{backend}] Farther UniversalForwardOnly blue must be occluded by Deferred depth, got {fartherOverlap}.");
            _output.WriteLine($"[{backend}] Deferred+ForwardOnly OK: center={center}, closer={closerOverlap}, farther={fartherOverlap}");
        }
    }

    [Fact]
    public void UrpDeferredScene_GBuffer5ShadowmaskAndGBuffer6RenderingLayers_WorkAcrossGpuBackends()
    {
        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var shadowmaskDark = BuildUrpDeferredMaterial(
            "Synthetic/GBuffer5Shadowed",
            declareBakedGiSh: true,
            keywords: ["SHADOWS_SHADOWMASK"],
            new NumericsVector4(0.85f, 0.85f, 0.85f, 0f),
            new NumericsVector4(0.04f, 0f, 0f, 1f),
            new NumericsVector4(0f, 0f, 1f, 0.2f),
            NumericsVector4.Zero,
            NumericsVector4.Zero);
        var shadowmaskLit = BuildUrpDeferredMaterial(
            "Synthetic/GBuffer5Lit",
            declareBakedGiSh: true,
            keywords: ["SHADOWS_SHADOWMASK"],
            new NumericsVector4(0.85f, 0.85f, 0.85f, 0f),
            new NumericsVector4(0.04f, 0f, 0f, 1f),
            new NumericsVector4(0f, 0f, 1f, 0.2f),
            NumericsVector4.Zero,
            NumericsVector4.One);

        var layer1Mat = BuildUrpDeferredMaterial(
            "Synthetic/GBuffer6Layer1",
            declareBakedGiSh: true,
            keywords: ["SHADOWS_SHADOWMASK", "_WRITE_RENDERING_LAYERS"],
            new NumericsVector4(0.85f, 0.85f, 0.85f, 0f),
            new NumericsVector4(0.04f, 0f, 0f, 1f),
            new NumericsVector4(0f, 0f, 1f, 0.2f),
            NumericsVector4.Zero,
            NumericsVector4.One,
            new NumericsVector4(2f / 255f, 0f, 0f, 0f));
        var layer0Mat = BuildUrpDeferredMaterial(
            "Synthetic/GBuffer6Layer0",
            declareBakedGiSh: true,
            keywords: ["SHADOWS_SHADOWMASK", "_WRITE_RENDERING_LAYERS"],
            new NumericsVector4(0.85f, 0.85f, 0.85f, 0f),
            new NumericsVector4(0.04f, 0f, 0f, 1f),
            new NumericsVector4(0f, 0f, 1f, 0.2f),
            NumericsVector4.Zero,
            NumericsVector4.One,
            new NumericsVector4(1f / 255f, 0f, 0f, 0f));

        Scene3DShaderDraw[] pairDraws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.9f, 1.4f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.05f, 0f, 0f), 5.0f),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.9f, 1.4f, 1f) * NumericsMatrix4x4.CreateTranslation(1.05f, 0f, 0f), 5.0f)
        ];

        var shadowmaskEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1) { UrpGeneration = 17 }
        };
        var whiteSun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Zero, NumericsVector3.One, 1.8f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), ShadowType: 2, ShadowStrength: 1.0f, OcclusionMaskChannel: 0, IsSun: true);
        var shadowmaskLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([whiteSun], true, shadowmaskEnv, eye);

        var layerEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1) { LightLayers = true, UrpGeneration = 17 }
        };
        var redMainLayer0 = new Scene3DLightInfo("MainRedL0", LightType.Directional, NumericsVector3.Zero, new NumericsVector3(1f, 0f, 0f), 1.6f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f), RenderingLayerMask: 1u << 0, IsSun: true);
        var greenPointLayer1 = new Scene3DLightInfo("PointGreenL1", LightType.Point, new NumericsVector3(0f, 0f, 1.5f), new NumericsVector3(0f, 1f, 0f), 12f, 20f, true,
            RenderingLayerMask: 1u << 1);
        var layerLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([redMainLayer0, greenPointLayer1], true, layerEnv, eye);

        var (lx, ly) = ProjectWorldToPixel(new NumericsVector3(-1.05f, 0f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new NumericsVector3(1.05f, 0f, 0f), view, projection, size, size);

        foreach (var backend in GetAvailableBackends(includeOpenGl: false))
        {
            using (var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend))
            using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device))
            {
                AddUnitQuadMesh(renderer, 1);
                renderer.AddMaterial(1, shadowmaskDark);
                renderer.AddMaterial(2, shadowmaskLit);
                var smPixels = renderer.Render(pairDraws, view, projection, eye, size, size, 0f, CancellationToken.None, options, shadowmaskLighting, near, far).RgbaPixels;
                var smLeft = ReadPixel(smPixels, size, lx, ly);
                var smRight = ReadPixel(smPixels, size, rx, ry);
                Assert.True(smRight.R > smLeft.R + 40, $"[{backend}] GBuffer5 shadowmask=0 must darken deferred pixel; dark={smLeft}, lit={smRight}.");
                _output.WriteLine($"[{backend}] GBuffer5 shadowmask OK: dark={smLeft}, lit={smRight}");
            }

            using (var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend))
            using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device))
            {
                AddUnitQuadMesh(renderer, 1);
                renderer.AddMaterial(1, layer1Mat);
                renderer.AddMaterial(2, layer0Mat);
                var glPixels = renderer.Render(
                    pairDraws,
                    view,
                    projection,
                    eye,
                    size,
                    size,
                    0f,
                    CancellationToken.None,
                    options with { EnableShadows = false },
                    layerLighting,
                    near,
                    far).RgbaPixels;
                var l1 = ReadPixel(glPixels, size, lx, ly);
                var l0 = ReadPixel(glPixels, size, rx, ry);
                Assert.True(l1.G > l1.R + 40, $"[{backend}] Layer 1 deferred pixel must receive green point light and exclude red main light, got {l1}.");
                Assert.True(l0.R > l0.G + 40, $"[{backend}] Layer 0 deferred pixel must receive red main light and exclude green point light, got {l0}.");
                _output.WriteLine($"[{backend}] GBuffer6 light layers OK: layer1={l1}, layer0={l0}");
            }
        }
    }

    [Fact]
    public void UrpCameraStacking_BaseAndOverlayRespectOverlayClearDepthAcrossAllAvailableBackends()
    {
        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 17 }
        };
        var baseCam = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "BaseCam", eye, new NumericsVector3(0f, 0f, -1f), NumericsVector3.UnitY,
            near, far, 60f, null, CullingMask: 1u << 0, IsActive: true, IsMain: true, IsOverlay: false, null, null);
        var overlayCam = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "OverlayCam", eye, new NumericsVector3(0f, 0f, -1f), NumericsVector3.UnitY,
            near, far, 60f, null, CullingMask: 1u << 5, IsActive: true, IsMain: false, IsOverlay: true, null, null);

        var baseLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye) with { Camera = baseCam };
        var overlayLighting = baseLighting with { Camera = overlayCam };

        var greenBase = BuildUrpForwardSolidMaterial("Synthetic/StackBaseGreen", new NumericsVector4(0.08f, 0.88f, 0.12f, 1f));
        var redOverlay = BuildUrpForwardSolidMaterial("Synthetic/StackOverlayRed", new NumericsVector4(0.92f, 0.08f, 0.08f, 1f));

        Scene3DShaderDraw[] baseDraws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(2.0f, 2.0f, 1f), 5.0f)];
        Scene3DShaderDraw[] overlayDraws = [new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.75f, 0.75f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, -1.0f), 6.0f)];

        var (cx, cy) = ProjectWorldToPixel(NumericsVector3.Zero, view, projection, size, size);
        var (ox, oy) = ProjectWorldToPixel(new NumericsVector3(-1.4f, 0f, 0f), view, projection, size, size);

        foreach (var backend in GetAvailableBackends(includeOpenGl: true))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.AddMaterial(1, greenBase);
            renderer.AddMaterial(2, redOverlay);

            var baseOpts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableFog = false,
                RequireCpuReadback = false,
                SkipPostProcessing = true
            };
            var overlayClearOpts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableFog = false,
                IsOverlayPass = true,
                PreserveColorTarget = true,
                OverlayClearDepth = true
            };
            var overlayKeepDepthOpts = overlayClearOpts with { OverlayClearDepth = false };

            _ = renderer.Render(baseDraws, view, projection, eye, size, size, 0f, CancellationToken.None, baseOpts, baseLighting, near, far);
            var clearPixels = renderer.Render(overlayDraws, view, projection, eye, size, size, 0f, CancellationToken.None, overlayClearOpts, overlayLighting, near, far).RgbaPixels;
            var clearCenter = ReadPixel(clearPixels, size, cx, cy);
            var clearOuter = ReadPixel(clearPixels, size, ox, oy);

            Assert.True(clearCenter.R > clearCenter.G + 60, $"[{backend}] OverlayClearDepth=true must render farther red overlay on top of Base green, got {clearCenter}.");
            Assert.True(clearOuter.G > clearOuter.R + 60, $"[{backend}] OverlayClearDepth=true must preserve Base green outside overlay, got {clearOuter}.");

            _ = renderer.Render(baseDraws, view, projection, eye, size, size, 0f, CancellationToken.None, baseOpts, baseLighting, near, far);
            var keepPixels = renderer.Render(overlayDraws, view, projection, eye, size, size, 0f, CancellationToken.None, overlayKeepDepthOpts, overlayLighting, near, far).RgbaPixels;
            var keepCenter = ReadPixel(keepPixels, size, cx, cy);
            Assert.True(keepCenter.G > keepCenter.R + 60, $"[{backend}] OverlayClearDepth=false must occlude farther overlay against Base depth, got {keepCenter}.");

            _output.WriteLine($"[{backend}] Camera Stacking OK: clear(center={clearCenter}, outer={clearOuter}), keep(center={keepCenter})");
        }
    }

    [Fact]
    public void UrpRendererFeatures_OrderDiagnosticsGpuExecutionAndEmptySlotWarningGuard()
    {
        var (file, bw) = CreateSyntheticFile("level0", 6000, 0, 85);
        const long pipeScriptId = 10;
        const long pipeId = 11;
        const long rendererScriptId = 12;
        const long rendererId = 13;
        const long dummyMatId = 70;
        const long customScriptId = 20;
        const long customId = 21;
        const long disabledScriptId = 22;
        const long disabledId = 23;
        const long fsScriptId = 24;
        const long fsId = 25;
        const long roScriptId = 26;
        const long roId = 27;
        const long ssaoScriptId = 28;
        const long ssaoId = 29;
        const long sssId = 30;
        const long decalScriptId = 31;
        const long decalId = 32;

        const string urpNs = PlayerRenderPipelineSettings.UniversalNamespace;
        const string urpAsm = "Unity.RenderPipelines.Universal.Runtime.dll";
        AddMonoScript(file, pipeScriptId, "UniversalRenderPipelineAsset", urpNs, urpAsm);
        AddMonoScript(file, rendererScriptId, "UniversalRendererData", urpNs, urpAsm);
        AddMonoScript(file, customScriptId, "MyCustomOutlineFeature", string.Empty, "Assembly-CSharp");
        AddMonoScript(file, disabledScriptId, "ScreenSpaceShadows", urpNs, urpAsm);
        AddMonoScript(file, fsScriptId, "FullScreenPassRendererFeature", urpNs, urpAsm);
        AddMonoScript(file, roScriptId, "RenderObjects", urpNs, urpAsm);
        AddMonoScript(file, ssaoScriptId, "ScreenSpaceAmbientOcclusion", urpNs, urpAsm);
        AddMonoScript(file, decalScriptId, "DecalRendererFeature", urpNs, urpAsm);

        AddTypeTreeObject(file, bw, 1, ClassIDType.GraphicsSettings, BuildGraphicsSettingsTypeTree(), w =>
            WritePPtr(w, 0, pipeId));

        AddMonoBehaviourWithTypeTree(file, bw, customId, 0, 1, customScriptId, "CustomOutline",
            [
                Node("bool", "m_Active", 1, true, 1),
                Node("int", "renderPassEvent", 1, false, 4)
            ],
            w =>
            {
                WriteAlignedBool(w, true);
                w.Write((int)UrpRenderPassEvent.AfterRenderingTransparents);
            });

        AddMonoBehaviourWithTypeTree(file, bw, disabledId, 0, 1, disabledScriptId, "DisabledSss",
            [Node("bool", "m_Active", 1, true, 1)],
            w => WriteAlignedBool(w, false));

        AddMonoBehaviourWithTypeTree(file, bw, fsId, 0, 1, fsScriptId, "FullScreenEffect",
            [
                Node("bool", "m_Active", 1, true, 1),
                Node("int", "injectionPoint", 1, false, 4),
                Node("bool", "fetchColorBuffer", 1, true, 1),
                Node("int", "requirements", 1, false, 4),
                Node("PPtr<Material>", "passMaterial", 1, false, 12),
                Node("int", "m_FileID", 2, false, 4),
                Node("SInt64", "m_PathID", 2, false, 8),
                Node("int", "passIndex", 1, false, 4)
            ],
            w =>
            {
                WriteAlignedBool(w, true);
                w.Write((int)UrpRenderPassEvent.BeforeRenderingTransparents);
                WriteAlignedBool(w, true);
                w.Write(3);
                WritePPtr(w, 0, dummyMatId);
                w.Write(0);
            });

        AddMonoBehaviourWithTypeTree(file, bw, roId, 0, 1, roScriptId, "LayerRenderObjects",
            [
                Node("bool", "m_Active", 1, true, 1),
                Node("RenderObjectsSettings", "settings", 1, false, -1),
                Node("int", "Event", 2, false, 4),
                Node("FilterSettings", "filterSettings", 2, false, -1),
                Node("int", "RenderQueueType", 3, false, 4),
                Node("UInt32", "LayerMask", 3, false, 4),
                Node("bool", "overrideDepthState", 2, true, 1),
                Node("int", "depthCompareFunction", 2, false, 4),
                Node("bool", "enableWrite", 2, true, 1),
                Node("PPtr<Material>", "overrideMaterial", 2, false, 12),
                Node("int", "m_FileID", 3, false, 4),
                Node("SInt64", "m_PathID", 3, false, 8),
                Node("int", "overrideMode", 2, false, 4)
            ],
            w =>
            {
                WriteAlignedBool(w, true);
                w.Write((int)UrpRenderPassEvent.AfterRenderingOpaques);
                w.Write(0);
                w.Write(1u << 3);
                WriteAlignedBool(w, true);
                w.Write(8);
                WriteAlignedBool(w, false);
                WritePPtr(w, 0, 0);
                w.Write(1);
            });

        AddMonoBehaviourWithTypeTree(file, bw, ssaoId, 0, 1, ssaoScriptId, "SceneSsao",
            [
                Node("bool", "m_Active", 1, true, 1),
                Node("SSAOSettings", "m_Settings", 1, false, -1),
                Node("bool", "AfterOpaque", 2, true, 1),
                Node("int", "Source", 2, false, 4),
                Node("bool", "Downsample", 2, true, 1),
                Node("int", "SampleCount", 2, false, 4),
                Node("float", "Intensity", 2, false, 4),
                Node("float", "Radius", 2, false, 4),
                Node("float", "DirectLightingStrength", 2, false, 4)
            ],
            w =>
            {
                WriteAlignedBool(w, true);
                WriteAlignedBool(w, true);
                w.Write(1);
                WriteAlignedBool(w, false);
                w.Write(12);
                w.Write(0.75f);
                w.Write(0.4f);
                w.Write(0.3f);
            });

        AddMonoBehaviourWithTypeTree(file, bw, sssId, 0, 1, disabledScriptId, "ActiveSss",
            [Node("bool", "m_Active", 1, true, 1)],
            w => WriteAlignedBool(w, true));

        AddMonoBehaviourWithTypeTree(file, bw, decalId, 0, 1, decalScriptId, "SceneDecals",
            [
                Node("bool", "m_Active", 1, true, 1),
                Node("DecalSettings", "m_Settings", 1, false, -1),
                Node("int", "technique", 2, false, 4),
                Node("float", "maxDrawDistance", 2, false, 4),
                Node("bool", "decalLayers", 2, true, 1)
            ],
            w =>
            {
                WriteAlignedBool(w, true);
                w.Write(1);
                w.Write(250f);
                WriteAlignedBool(w, true);
            });

        AddMonoBehaviourWithTypeTree(file, bw, rendererId, 0, 1, rendererScriptId, "MainUniversalRenderer",
            [
                Node("int", "m_RenderingMode", 1, false, 4),
                Node("vector", "m_RendererFeatures", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
                Node("int", "m_FileID", 4, false, 4),
                Node("SInt64", "m_PathID", 4, false, 8)
            ],
            w =>
            {
                w.Write(0);
                long[] featureIds = [customId, disabledId, fsId, roId, ssaoId, sssId, decalId];
                w.Write(featureIds.Length);
                foreach (long id in featureIds) WritePPtr(w, 0, id);
            });

        AddMonoBehaviourWithTypeTree(file, bw, pipeId, 0, 1, pipeScriptId, "UrpPipelineAsset",
            [
                Node("int", "k_AssetVersion", 1, false, 4),
                Node("int", "m_DefaultRendererIndex", 1, false, 4),
                Node("vector", "m_RendererDataList", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
                Node("int", "m_FileID", 4, false, 4),
                Node("SInt64", "m_PathID", 4, false, 8)
            ],
            w =>
            {
                w.Write(12);
                w.Write(0);
                w.Write(1);
                WritePPtr(w, 0, rendererId);
            });

        EnsureType(file, ClassIDType.GameObject);
        FinalizeSyntheticFile(file, bw);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, file.assetsManager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(data.RendererFeatures);
        Assert.Equal(7, data.RendererFeatures!.Count);
        Assert.NotNull(data.UrpSettings);
        Assert.True(data.UrpSettings!.Value.SsaoAfterOpaque);
        Assert.Equal(1, data.UrpSettings.Value.SsaoSource);
        Assert.False(data.UrpSettings.Value.SsaoDownsample);
        Assert.Equal(12, data.UrpSettings.Value.SsaoSampleCount);
        Assert.True(data.UrpSettings.Value.ScreenSpaceShadowsEnabled);

        for (int i = 1; i < data.RendererFeatures.Count; i++)
        {
            var prev = data.RendererFeatures[i - 1];
            var curr = data.RendererFeatures[i];
            int cmp = prev.RenderPassEvent.CompareTo(curr.RenderPassEvent);
            if (cmp == 0) cmp = prev.OrderIndex.CompareTo(curr.OrderIndex);
            Assert.True(cmp <= 0, $"Features not deterministically sorted at index {i}: {prev.Name} before {curr.Name}.");
        }

        var fsFeature = Assert.Single(data.RendererFeatures, static f => f.Kind == Scene3DUrpFeatureKind.FullScreenPass);
        Assert.Equal(7, fsFeature.FullScreenRequirements);
        var roFeature = Assert.Single(data.RendererFeatures, static f => f.Kind == Scene3DUrpFeatureKind.RenderObjects);
        Assert.Equal(1u << 3, roFeature.LayerMask);
        Assert.True(roFeature.OverrideDepthState);
        Assert.False(roFeature.WriteDepth);
        Assert.Equal(8, roFeature.DepthCompareFunction);
        Assert.Equal(Scene3DRendererFeatureSupportKind.Supported, roFeature.SupportKind);
        Assert.Contains(data.RendererFeatures, static f => f.SupportKind == Scene3DRendererFeatureSupportKind.Disabled && f.Name == "DisabledSss");

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = data.UrpSettings,
            RendererFeatures = data.RendererFeatures
        };
        var baseSig = env.ComputeEffectivePipelineSignature(camera: null);
        var alteredSig = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = data.UrpSettings!.Value with { AdditionalLightsRenderingMode = 2 }
        }.ComputeEffectivePipelineSignature(camera: null);
        Assert.NotEqual(baseSig, alteredSig);

        var unavailable = Assert.Single(env.GetUnavailableCustomFeatures());
        Assert.Equal("MyCustomOutlineFeature", unavailable.ClassName);
        Assert.Equal("Assembly-CSharp", unavailable.AssemblyName);
        Assert.Equal(Scene3DRendererFeatureSupportKind.UnavailableCustomLogic, unavailable.SupportKind);

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Direct3D11,
            "TestDevice",
            isSoftwareBackend: false,
            sceneLighting: Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, NumericsVector3.Zero),
            enableShadows: false,
            enableSkybox: false,
            enableFog: false,
            unifiedMode: true,
            captureHdrPixels: false,
            renderPipeline: "URP");
        var traceCustom = Assert.Single(trace.UnavailableCustomFeatures);
        Assert.Equal("MyCustomOutlineFeature", traceCustom.ClassName);
        Assert.Equal("Assembly-CSharp", traceCustom.AssemblyName);
        var compStage = Assert.Single(trace.Stages, static s => s.Stage == RendererPipelineStageKind.Composition);
        Assert.Contains(compStage.KnownDivergences, static d =>
            d.Contains("MyCustomOutlineFeature", StringComparison.Ordinal)
            && d.Contains("Assembly-CSharp", StringComparison.Ordinal));

        var logger = new FeatureLogger();
        var tracker = new Scene3DShaderOutcomeTracker { RendererFeatureLogger = logger };
        tracker.RecordRendererFeatures(data.RendererFeatures);
        tracker.RecordRendererFeatures(data.RendererFeatures);
        Assert.Contains(tracker.GetSessionDiagnostics(), static d =>
            d.Category == "unavailable-custom-feature"
            && d.Message.Contains("MyCustomOutlineFeature", StringComparison.Ordinal)
            && d.Message.Contains("Assembly-CSharp", StringComparison.Ordinal));
        var warning = Assert.Single(logger.Warnings, static s => s.Contains("MyCustomOutlineFeature", StringComparison.Ordinal));
        Assert.Contains(unavailable.Detail, warning, StringComparison.Ordinal);
        Assert.Contains("AssetStudio", warning, StringComparison.Ordinal);

        RunRendererFeaturesLiveGpuCheck();
        RunPreparedNullEmptySlotGuardCheck();
    }

    private sealed class FeatureLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public void Log(LoggerEvent loggerEvent, string message)
        {
            if (loggerEvent == LoggerEvent.Warning) Warnings.Add(message);
        }
    }

    [Fact]
    public void VisualReferenceUrpBundle_CapturesHeadlessAcrossAllAvailableBackends()
    {
        string bundlePath = FindInRepoFixtureBundle();
        Assert.True(File.Exists(bundlePath), $"Expected in-repo URP fixture bundle at '{bundlePath}'.");

        var capture = new Scene3DVisualCaptureService();
        foreach (var backend in GetAvailableBackends(includeOpenGl: true))
        {
            var result = capture.CaptureUnityBundleScene(
                bundlePath,
                new VisualCaptureRequest(
                    backend,
                    Width: 320,
                    Height: 180,
                    EnableShadows: true,
                    EnableSkybox: true,
                    EnableFog: true));

            Assert.True(result.RenderedDrawCount > 0, $"[{backend}] Expected rendered draws > 0.");
            Assert.True(result.RealShaderDrawCount > 0, $"[{backend}] Expected real shader draws > 0.");

            var stats = ComputeImageStats(result.Image.Rgba8);
            Assert.True(double.IsFinite(stats.MeanLuma) && double.IsFinite(stats.StdLuma), $"[{backend}] Non-finite image stats.");
            Assert.True(stats.StdLuma > 1.0 && stats.UniqueColors > 16, $"[{backend}] Image is unexpectedly uniform: mean={stats.MeanLuma:F2}, std={stats.StdLuma:F2}, unique={stats.UniqueColors}.");

            Assert.NotNull(result.PipelineTrace);
            Assert.NotEmpty(result.PipelineTrace.Stages);
            Assert.True(
                result.PipelineTrace.RenderPipeline.Contains("URP", StringComparison.OrdinalIgnoreCase)
                || result.PipelineTrace.RenderPipeline.Contains("Universal", StringComparison.OrdinalIgnoreCase),
                $"[{backend}] Expected URP trace label, got '{result.PipelineTrace.RenderPipeline}'.");

            _output.WriteLine($"[{backend}] URP fixture capture OK: draws={result.RenderedDrawCount}, real={result.RealShaderDrawCount}, mean={stats.MeanLuma:F2}, std={stats.StdLuma:F2}, unique={stats.UniqueColors}");
        }
    }

    private static void RunTerrainLitHolesFallbackAndBlendHeightChecks()
    {
        using var am = new AssetsManager();
        var diskResolver = new AssetDiskPathResolver(am, static _ => null);
        var outcomes = new Scene3DShaderOutcomeTracker();
        using var bundleStore = new EphemeralBundleStore(am, diskResolver, outcomes, maxOpenBundles: 4, maxOpenBundleBytes: 1024 * 1024, onActiveManagerChanged: static _ => { });
        var materializer = new EphemeralObjectMaterializer(am, diskResolver, bundleStore, outcomes);
        var loader = new Scene3DTerrainMaterialLoader(am, diskResolver, bundleStore, materializer);

        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = "urp_terrain.assets";
        sf.originalPath = "urp_terrain.assets";
        sf.Objects = [];
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = [];

        var whiteTex = CreateSyntheticTexture2D(2, 2, 255);
        whiteTex.assetsFile = sf;
        whiteTex.m_PathID = 900L;
        sf.ObjectsDic[900L] = whiteTex;

        var layerPtrs = new List<PPtr<TerrainLayer>>(5);
        for (int i = 0; i < 5; i++)
        {
            long layerId = 910L + i;
            var layer = (TerrainLayer)RuntimeHelpers.GetUninitializedObject(typeof(TerrainLayer));
            layer.assetsFile = sf;
            layer.m_PathID = layerId;
            layer.type = ClassIDType.TerrainLayer;
            layer.m_Name = $"UrpLayer{i}";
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
        td.m_PathID = 950L;
        td.m_Name = "UrpTerrainData";
        td.m_SplatDatabase = new TerrainSplatDatabase
        {
            m_AlphaTextures = [new PPtr<Texture2D>(0, 900L, sf), new PPtr<Texture2D>(0, 900L, sf)],
            m_TerrainLayers = layerPtrs
        };
        td.m_Heightmap = new TerrainHeightmap
        {
            m_Resolution = 3,
            m_Width = 3,
            m_Height = 3,
            m_Scale = new Vector3(1f, 1f, 1f),
            m_Holes = [1, 0, 1, 1]
        };

        var baseMapShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        baseMapShader.assetsFile = sf;
        baseMapShader.m_PathID = 960L;
        baseMapShader.m_Name = "Hidden/Universal Render Pipeline/Terrain/Lit (Basemap)";
        baseMapShader.m_Dependencies = [];
        sf.ObjectsDic[960L] = baseMapShader;

        var terrainShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        terrainShader.assetsFile = sf;
        terrainShader.m_PathID = 961L;
        terrainShader.m_Name = "Universal Render Pipeline/Terrain/Lit";
        terrainShader.m_Dependencies = [new PPtr<Shader>(0, 960L, sf)];
        terrainShader.m_ParsedForm = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        terrainShader.m_ParsedForm.m_Name = "Universal Render Pipeline/Terrain/Lit";
        terrainShader.m_ParsedForm.m_Dependencies =
        [
            new SerializedShaderDependency { from = "BaseMapShader", to = "Hidden/Universal Render Pipeline/Terrain/Lit (Basemap)" }
        ];
        terrainShader.m_ParsedForm.m_PropInfo = new SerializedProperties { m_Props = [new SerializedProperty { m_Name = "_Control" }] };
        terrainShader.m_ParsedForm.m_SubShaders = [];

        var mat = CreateSyntheticMaterial(["_TERRAIN_BLEND_HEIGHT"]);
        mat.assetsFile = sf;
        var mesh = new Scene3DUniqueMesh { Name = "UrpTerrain", SourceTerrain = td };
        var opts = new Scene3DShaderPrepareOptions { UseUniversalPipeline = true, ProjectLinearColorSpace = true, TerrainMesh = mesh };

        Scene3DTerrainLayerBindings? capturedBaseBindings = null;
        Scene3DTerrainLayerBindings? capturedFallbackBindings = null;
        Shader? fallbackShaderSeen = null;
        var fallbackScene = CreateEmptyPreviewScene(RenderPipelineKind.Urp, linearColorSpace: true);

        var result = loader.PrepareTerrainMaterial(
            terrainShader,
            mat,
            opts,
            new ShaderPreviewSceneCache(),
            prepare: (s, _, o) =>
            {
                if (ReferenceEquals(s, terrainShader))
                {
                    capturedBaseBindings = o?.TerrainLayers;
                    return CreateEmptyPreviewScene(RenderPipelineKind.Urp, linearColorSpace: true);
                }
                fallbackShaderSeen = s;
                capturedFallbackBindings = o?.TerrainLayers;
                return fallbackScene;
            },
            CancellationToken.None);

        Assert.Same(fallbackScene, result);
        Assert.Same(baseMapShader, fallbackShaderSeen);
        Assert.NotNull(capturedBaseBindings);
        Assert.True(capturedBaseBindings!.Textures.TryGetValue("_TerrainHolesTexture", out var holesTex));
        Assert.Equal(2, holesTex.Width);
        Assert.Equal(2, holesTex.Height);
        Assert.Equal(255, holesTex.Pixels[0]);
        Assert.Equal(0, holesTex.Pixels[4]);
        Assert.NotNull(capturedFallbackBindings);
        Assert.True(capturedFallbackBindings!.Textures.ContainsKey("_TerrainHolesTexture"));

        var emptyStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        var terrainPass = new SyntheticPassDef(
            "ForwardLit", "UniversalForward", new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants: [([], emptyStage), (["_TERRAIN_BLEND_HEIGHT"], emptyStage)]);
        var terrainSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [terrainPass]);
        var terrainReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Terrain/Lit", [terrainSub]);
        var kwCtx = new ShaderPreparationContext(
            terrainShader, terrainReader, mat, static (_, _) => { }, static _ => null,
            CancellationToken.None, null, null, false, new ShaderPreviewSceneCache(), opts, false, null, null, false, false)
        {
            SubShader = terrainSub,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            Values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            TextureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal),
            Passes = [(terrainReader, terrainSub, terrainPass)],
            EnabledPassDefinitions = [terrainPass],
            MaterialKeywords = new HashSet<string>(["_TERRAIN_BLEND_HEIGHT"], StringComparer.Ordinal),
            EnabledKeywords = new HashSet<string>(StringComparer.Ordinal),
            Lights = [new ShaderPreviewLight(NumericsVector3.UnitZ, NumericsVector3.One)]
        };
        KeywordResolutionStage.Execute(kwCtx);
        Assert.Contains("_TERRAIN_BLEND_HEIGHT", (IReadOnlySet<string>)kwCtx.EnabledKeywords);
    }

    private void RunRendererFeaturesLiveGpuCheck()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var grayMat = BuildUrpForwardSolidMaterial("Synthetic/FeatureBaseGray", new NumericsVector4(0.15f, 0.15f, 0.15f, 1f));
        var blueFsMat = BuildUrpForwardSolidMaterial("Synthetic/FeatureFullScreenBlue", new NumericsVector4(0.05f, 0.10f, 0.92f, 1f));
        var redRoMat = BuildUrpForwardSolidMaterial("Synthetic/FeatureRenderObjectsRed", new NumericsVector4(0.92f, 0.08f, 0.08f, 1f));

        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.8f, 0.8f, 1f), 4.5f)];
        var (cx, cy) = ProjectWorldToPixel(NumericsVector3.Zero, view, projection, size, size);
        var (bx, by) = ProjectWorldToPixel(new NumericsVector3(-1.8f, 1.8f, 0f), view, projection, size, size);

        var blueScreenFeature = new Scene3DRendererFeatureDescriptor(
            "BlueScreen", "FullScreenPassRendererFeature", "Unity.RenderPipelines.Universal.Runtime.dll",
            Scene3DUrpFeatureKind.FullScreenPass, IsActive: true,
            RenderPassEvent: (int)UrpRenderPassEvent.AfterRenderingSkybox, OrderIndex: 1,
            SupportKind: Scene3DRendererFeatureSupportKind.Supported, Detail: "Blue fullscreen pass");
        var redObjectsFeature = new Scene3DRendererFeatureDescriptor(
            "RedObjects", "RenderObjects", "Unity.RenderPipelines.Universal.Runtime.dll",
            Scene3DUrpFeatureKind.RenderObjects, IsActive: true,
            RenderPassEvent: (int)UrpRenderPassEvent.BeforeRenderingTransparents, OrderIndex: 0,
            SupportKind: Scene3DRendererFeatureSupportKind.Supported, Detail: "Red override pass",
            LayerMask: uint.MaxValue, RenderQueueType: 0, OverrideDepthState: true, WriteDepth: false, DepthCompareFunction: 8);

        var renderer0NoFeatures = new Scene3DUrpRendererSettings(RenderingMode: 0)
        {
            UrpGeneration = 17,
            RendererFeatures = []
        };
        var renderer1BlueOnly = new Scene3DUrpRendererSettings(RenderingMode: 0)
        {
            UrpGeneration = 17,
            RendererFeatures = [blueScreenFeature]
        };

        var envNoFeatures = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 17 }
        };
        var envWithFeatures = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0)
            {
                UrpGeneration = 17,
                RendererFeatures = [blueScreenFeature, redObjectsFeature]
            }
        };
        var envMultiRenderer = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = renderer1BlueOnly,
            RendererFeatures = [blueScreenFeature],
            UrpRenderersByIndex = new Dictionary<int, Scene3DUrpRendererSettings>
            {
                [0] = renderer0NoFeatures,
                [1] = renderer1BlueOnly
            }
        };
        var camRenderer0 = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "BaseRenderer0", eye, new NumericsVector3(0f, 0f, -1f), NumericsVector3.UnitY,
            near, far, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            RendererIndex = 0,
            ClearFlags = Scene3DCameraInfo.ClearFlagsSolidColor,
            BackgroundColor = new NumericsVector4(0.5f, 0.5f, 0.5f, 1f)
        };
        var camRenderer1 = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "OverlayRenderer1", eye, new NumericsVector3(0f, 0f, -1f), NumericsVector3.UnitY,
            near, far, 60f, null, uint.MaxValue, true, false, true, null, null)
        {
            RendererIndex = 1,
            ClearFlags = Scene3DCameraInfo.ClearFlagsDepth
        };
        Assert.Empty(envMultiRenderer.GetRendererFeaturesForCamera(camRenderer0));
        Assert.Single(envMultiRenderer.GetRendererFeaturesForCamera(camRenderer1));

        foreach (var backend in GetAvailableBackends(includeOpenGl: false))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.AddMaterial(1, grayMat);
            renderer.SetUrpFeatureMaterial(1, blueFsMat);
            renderer.SetUrpFeatureMaterial(0, redRoMat);

            var baseline = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envNoFeatures, eye), near, far).RgbaPixels;
            var baseCenter = ReadPixel(baseline, size, cx, cy);
            var baseBg = ReadPixel(baseline, size, bx, by);

            var withFeatures = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envWithFeatures, eye), near, far).RgbaPixels;
            var featCenter = ReadPixel(withFeatures, size, cx, cy);
            var featBg = ReadPixel(withFeatures, size, bx, by);

            Assert.True(featBg.B > baseBg.B + 20 && featBg.B > featBg.R + 120 && baseBg.R - featBg.R > 60 && baseBg.G - featBg.G > 50,
                $"[{backend}] FullScreenPassRendererFeature must visibly transform frame background toward blue; base={baseBg}, feat={featBg}.");
            Assert.True(featCenter.R > featCenter.B + 80 && featCenter.R > baseCenter.R + 80,
                $"[{backend}] RenderObjects at BeforeRenderingTransparents (OrderIndex=0) must execute after FullScreenPass at AfterRenderingSkybox (OrderIndex=1); base={baseCenter}, feat={featCenter}.");

            var lightingCam0 = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envMultiRenderer, eye) with { Camera = camRenderer0 };
            var multiR0 = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                lightingCam0, near, far).RgbaPixels;
            var multiR0Bg = ReadPixel(multiR0, size, bx, by);
            Assert.True(Math.Abs(multiR0Bg.B - multiR0Bg.R) <= 20,
                $"[{backend}] Camera with RendererIndex=0 (no features) must not execute Renderer 1's BlueScreen feature; multiR0Bg={multiR0Bg}.");

            var lightingCam1 = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envMultiRenderer, eye) with { Camera = camRenderer1 };
            var overlayOptions = options with { PreserveColorTarget = true, IsOverlayPass = true, OverlayClearDepth = true };
            var multiR1 = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, overlayOptions,
                lightingCam1, near, far).RgbaPixels;
            var multiR1Bg = ReadPixel(multiR1, size, bx, by);
            Assert.True(multiR1Bg.B > multiR0Bg.B + 20 && multiR1Bg.B > multiR1Bg.R + 120,
                $"[{backend}] Overlay camera with RendererIndex=1 must execute Renderer 1's BlueScreen feature; multiR0Bg={multiR0Bg}, multiR1Bg={multiR1Bg}.");

            _output.WriteLine($"[{backend}] RendererFeatures OK: base(center={baseCenter}, bg={baseBg}), feat(center={featCenter}, bg={featBg}), multi(r0Bg={multiR0Bg}, r1Bg={multiR1Bg})");
        }
    }

    private static void RunPreparedNullEmptySlotGuardCheck()
    {
        var method = typeof(SceneShaderWaveExecution).GetMethod(
            "ShouldLogPreparedNullWarning",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        using var am = new AssetsManager();
        using var session = new Scene3DShaderAssetSession(am, static _ => null);

        var emptySlot = new Scene3DRenderItem { Name = "EmptySlot", MaterialPathId = 0 };
        var assignedSlot = new Scene3DRenderItem { Name = "AssignedSlot", MaterialSourceFileName = "level0", MaterialPathId = 42, ShaderName = "Universal Render Pipeline/Lit" };

        Assert.False((bool)method!.Invoke(null, [session, emptySlot, 1])!);
        Assert.True((bool)method.Invoke(null, [session, assignedSlot, 2])!);
    }

    private static string FindInRepoFixtureBundle()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(
                dir.FullName,
                "AssetStudio.Tests",
                "Fixtures",
                "VisualReference",
                "6000.0.85f2-Urp-Linear",
                "visual_reference_scene.bundle");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return Path.Combine(
            AppContext.BaseDirectory,
            "AssetStudio.Tests",
            "Fixtures",
            "VisualReference",
            "6000.0.85f2-Urp-Linear",
            "visual_reference_scene.bundle");
    }

    private static ShaderPreviewScene BuildUrpDeferredMaterial(
        string name,
        bool declareBakedGiSh,
        string[] keywords,
        params NumericsVector4[] gbufferTargets)
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(
            name,
            "GBuffer",
            "UniversalGBuffer",
            keywords,
            state,
            UrpTestDxbc.BuildWorldTransformVsStage(),
            UrpTestDxbc.BuildGBufferPsStage(declareBakedGiSh, gbufferTargets));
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
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }

    private static ShaderPreviewScene BuildUrpForwardOnlyMaterial(string name, NumericsVector4 color) =>
        BuildUrpForwardMaterial(name, "UniversalForwardOnly", color);

    private static ShaderPreviewScene BuildUrpForwardSolidMaterial(string name, NumericsVector4 color) =>
        BuildUrpForwardMaterial(name, "UniversalForward", color);

    private static ShaderPreviewScene BuildUrpForwardMaterial(string name, string lightMode, NumericsVector4 color)
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(
            name,
            lightMode,
            lightMode,
            [],
            state,
            UrpTestDxbc.BuildWorldTransformVsStage(),
            UrpTestDxbc.BuildSolidColorStage(color));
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
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }

    private static ShaderPreviewScene CreateEmptyPreviewScene(RenderPipelineKind kind, bool linearColorSpace) =>
        new("Empty", ShaderPreviewGeometry.Plane, false, [], NumericsVector3.Zero, [],
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [], BuiltInLightingPass.None, null, new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = kind,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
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
        Dictionary<string, UnityTexEnv>? texEnvs = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = "SyntheticUrpMat";
        mat.m_ValidKeywords = validKeywords;
        mat.m_InvalidKeywords = invalidKeywords ?? [];
        mat.disabledShaderPasses = [];
        mat.stringTagMap = [];
        mat.m_CustomRenderQueue = -1;
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs?.Select(static kv => new KeyValuePair<string, UnityTexEnv>(kv.Key, kv.Value)).ToArray() ?? [],
            m_Ints = [],
            m_Floats = [],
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
        tex.version = [6000, 0, 85];
        tex.platform = BuildTarget.StandaloneWindows64;
        var settings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        settings.m_FilterMode = 1;
        settings.m_WrapMode = 0;
        settings.m_Aniso = 1;
        tex.m_TextureSettings = settings;
        tex.image_data = new ResourceReader(data);
        return tex;
    }

    private static (SerializedFile File, BinaryWriter Writer) CreateSyntheticFile(string name, int major, int minor, int build)
    {
        var manager = new AssetsManager();
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = name;
        sf.fullName = name;
        sf.originalPath = name;
        sf.unityVersion = $"{major}.{minor}.{build}f1";
        sf.version = [major, minor, build, 1];
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.m_Types = [];
        sf.m_Objects = [];
        sf.Objects = [];
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = [];
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        typeof(SerializedFile).GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, true);
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[name] = manager.assetsFileList.Count - 1;
        return (sf, new BinaryWriter(new MemoryStream(), Encoding.UTF8, leaveOpen: true));
    }

    private static void FinalizeSyntheticFile(SerializedFile file, BinaryWriter bw)
    {
        bw.Flush();
        var bytes = ((MemoryStream)bw.BaseStream).ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        bw.Dispose();

        var managers = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        managers.assetsManager = file.assetsManager;
        managers.fileName = "globalgamemanagers";
        managers.fullName = "globalgamemanagers";
        managers.originalPath = file.originalPath;
        managers.unityVersion = file.unityVersion;
        managers.version = file.version;
        managers.buildType = file.buildType;
        managers.m_TargetPlatform = file.m_TargetPlatform;
        managers.header = file.header;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.m_Externals = file.m_Externals;
        managers.reader = file.reader.Clone();
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(managers, new object());
        typeof(SerializedFile).GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(managers, true);
        file.assetsManager.assetsFileList.Add(managers);
        file.assetsManager.assetsFileIndexCache["globalgamemanagers"] = file.assetsManager.assetsFileList.Count - 1;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
        {
            file.m_Types.Add(new SerializedType { classID = (int)id });
        }
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns, string assemblyName)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = assemblyName;
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
        var info = new ObjectInfo { m_PathID = pathId, classID = (int)ClassIDType.MonoScript };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static List<TypeTreeNode> BuildGraphicsSettingsTypeTree() =>
    [
        Node("GraphicsSettings", "Base", 0, false, -1),
        Node("PPtr<MonoBehaviour>", "m_CustomRenderPipeline", 1, false, 12),
        Node("int", "m_FileID", 2, false, 4),
        Node("SInt64", "m_PathID", 2, false, 8)
    ];

    private static void AddTypeTreeObject(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        ClassIDType classId,
        List<TypeTreeNode> nodes,
        Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_Type = new TypeTree { m_Nodes = nodes }, HasEmbeddedTypeTree = true };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviourWithTypeTree(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        long goPathId,
        byte enabled,
        long scriptPathId,
        string name,
        List<TypeTreeNode> fieldNodes,
        Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var nodes = new List<TypeTreeNode>
        {
            Node("MonoBehaviour", "Base", 0, false, -1),
            Node("PPtr<GameObject>", "m_GameObject", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8),
            Node("UInt8", "m_Enabled", 1, true, 1),
            Node("PPtr<MonoScript>", "m_Script", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8),
            Node("string", "m_Name", 1, true, -1)
        };
        nodes.AddRange(fieldNodes);

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_Type = new TypeTree { m_Nodes = nodes },
            HasEmbeddedTypeTree = true
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)ClassIDType.MonoBehaviour, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static TypeTreeNode Node(string type, string name, int level, bool align, int byteSize) =>
        new(type, name, level, align) { m_ByteSize = byteSize };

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

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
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

    private readonly record struct Rgba8(byte R, byte G, byte B, byte A);

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        ShaderPreviewState State,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants,
        string RenderState = "")
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, RenderState, [0], [0])
    {
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, string>? textureDefaults = null) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = textureDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);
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

    private static class UrpTestDxbc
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

        public static ShaderPreviewStage BuildSolidColorStage(NumericsVector4 color)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W)));
            EmitInst(body, DxbcOpcode.Ret, 0);
            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(bytecode, [], []);
        }

        public static ShaderPreviewStage BuildGBufferPsStage(bool declareBakedGiSh, params NumericsVector4[] targets)
        {
            var body = new List<uint>();
            if (declareBakedGiSh)
            {
                EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 1));
            }
            var outputs = new List<SigSpec>(targets.Length);
            for (int i = 0; i < targets.Length; i++)
            {
                uint reg = (uint)i;
                EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, reg, 0xF));
                outputs.Add(new("SV_Target", reg, DxbcSystemValue.Target, DxbcComponentType.Float32, reg, 0xF));
            }
            for (int i = 0; i < targets.Length; i++)
            {
                var t = targets[i];
                EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, (uint)i, 0xF), OpImm4(FloatBits(t.X), FloatBits(t.Y), FloatBits(t.Z), FloatBits(t.W)));
            }
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                outputs,
                body);
            ShaderPreviewBuffer[] buffers = declareBakedGiSh
                ? [new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 16, [new("unity_SHAr", 0, 1, 4, false, 1, 0)])]
                : [];
            return new ShaderPreviewStage(bytecode, buffers, []);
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
        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];
        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];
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
