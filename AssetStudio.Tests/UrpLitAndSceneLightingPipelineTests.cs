#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UrpLitAndSceneLightingPipelineTests
{
    private const string Fixture60003RelativePath = "6000.3/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005RelativePath = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005PlayerRelativePath = "6000.5/player-mono/sharedassets0.assets";

    // -------------------------------------------------------------------------
    // 1. URP Lit Material Surface Fixes (BumpMap, Emission, Metallic, Atlas, Projection/ZBuffer, OcclusionChannel)
    // -------------------------------------------------------------------------

    [Fact]
    public void DefaultBumpMap_UnpacksFlatZeroTiltUnderPcDxt5nmAndRgbAcrossAllProviders()
    {
        var ambient = new NVector3(0.045f, 0.05f, 0.06f);
        var urpBump = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_BumpMap", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        Assert.NotNull(urpBump);
        Assert.Equal([128, 128, 255, 255], urpBump!.Pixels[..4]);

        Assert.Equal([128, 128, 255, 255], SoftUniformDefaults.SelectRgbaHintColor("_BumpMap"));
        Assert.Equal([128, 128, 255, 255], SoftUniformDefaults.SelectRgbaHintColor("_DetailNormalMap"));
        Assert.Equal([128, 128, 255, 255], SoftUniformDefaults.SelectRgbaHintColor("_AnyTex", "bump"));
        Assert.Equal([128, 128, 255, 255], SoftUniformDefaults.SelectRgbaHintColor("_AnyTex", "normal"));

        // Verify ShaderPreviewService.CreateDeclaredTexture("bump") through PrepareFromReader.
        var emptyStage = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [new ShaderPreviewTextureBinding("_BumpMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var passDef = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], new ShaderPreviewStage("DXBC"u8.ToArray(), [], []))],
            [([], emptyStage)]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [subShader],
            textureDefaults: new Dictionary<string, string>(StringComparer.Ordinal) { ["_BumpMap"] = "bump" });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.True(scene.Textures.TryGetValue("_BumpMap", out var declaredBump));
        Assert.Equal([128, 128, 255, 255], declaredBump.Pixels[..4]);

        // Verify exact PC D3D11 DXT5nm UnpackNormalmapRGorAG math: a *= r; xy = ag * 2 - 1; z = sqrt(1 - dot(xy, xy)).
        float r = declaredBump.Pixels[0] / 255f;
        float g = declaredBump.Pixels[1] / 255f;
        float b = declaredBump.Pixels[2] / 255f;
        float a = declaredBump.Pixels[3] / 255f;
        float dxt5X = (a * r) * 2f - 1f;
        float dxt5Y = g * 2f - 1f;
        float dxt5Z = MathF.Sqrt(MathF.Max(0f, 1f - (dxt5X * dxt5X + dxt5Y * dxt5Y)));
        Assert.InRange(dxt5X, -0.01f, 0.01f);
        Assert.InRange(dxt5Y, -0.01f, 0.01f);
        Assert.True(dxt5Z > 0.999f, $"Expected flat DXT5nm Z ~ 1.0, got ({dxt5X}, {dxt5Y}, {dxt5Z}).");

        // Also verify standard RGB unpack yields flat (0, 0, 1).
        float rgbX = r * 2f - 1f;
        float rgbY = g * 2f - 1f;
        float rgbZ = b * 2f - 1f;
        Assert.InRange(rgbX, -0.01f, 0.01f);
        Assert.InRange(rgbY, -0.01f, 0.01f);
        Assert.InRange(rgbZ, 0.99f, 1.01f);
    }

    [Fact]
    public void UrpDefaultTextures_EmissionMetallicSpecDefaultWhite_AndReflProbesAtlasIsOctahedral()
    {
        var ambient = new NVector3(0.045f, 0.05f, 0.06f);

        var emission = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_EmissionMap", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        var metallic = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_MetallicGlossMap", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        var spec = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_SpecGlossMap", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);

        Assert.NotNull(emission);
        Assert.NotNull(metallic);
        Assert.NotNull(spec);
        Assert.Equal([255, 255, 255, 255], emission!.Pixels[..4]);
        Assert.Equal([255, 255, 255, 255], metallic!.Pixels[..4]);
        Assert.Equal([255, 255, 255, 255], spec!.Pixels[..4]);

        var atlas = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "urp_ReflProbes_Atlas", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        Assert.NotNull(atlas);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, atlas!.Dimension);
        Assert.True(atlas.Width >= 32 && atlas.Height >= 32 && atlas.MipCount >= 5);
        Assert.True(atlas.Srgb);
        // Must contain actual sky-vs-ground variation rather than flat white.
        Assert.Contains(atlas.Pixels, static b => b < 200);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(256)]
    public void UrpAdditionalLightsWithoutShadowSlices_BindNegativeSliceIndices(int lightCapacity)
    {
        var light = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
        var context = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light);
        var buffer = new ShaderPreviewBuffer("LightShadows", 7, lightCapacity * 16,
            [new ShaderPreviewParameter("_AdditionalShadowParams", 0, 1, 4, false, lightCapacity, 0)]);

        var bytes = ShaderPreviewService.BindConstants(
            context.Scene, context.Draw, buffer, context.View, context.Projection, context.Eye, context.Size,
            new HashSet<string>(), 0f, 0f, null, null, null, null, null);

        var parameters = MemoryMarshal.Cast<byte, NVector4>(bytes);
        Assert.Equal(lightCapacity, parameters.Length);
        foreach (var entry in parameters)
        {
            Assert.Equal(new NVector4(0f, 0f, 0f, -1f), entry);
        }
    }

    [Fact]
    public void UrpSingleMaterialPreview_ResolvesProjectionParams_ForwardAndReversedZBufferParams_AndOcclusionChannel()
    {
        var light = new ShaderPreviewLight(NVector3.Normalize(new NVector3(-0.45f, 0.7f, 0.65f)), new NVector3(0.82f));
        var forwardProj = NMatrix.CreatePerspectiveFieldOfView(ShaderPreviewCamera.FieldOfView, 1f, 0.25f, 250f);
        var reversedProj = BuiltInLightingPreview.DepthProjection(forwardProj, reversedDepth: true);

        var forwardCtx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light, projection: forwardProj);
        var reversedCtx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light, projection: reversedProj);

        // _MainLightOcclusionProbesChannel & _AdditionalLightsOcclusionProbes must default to (-1, 0, 0, 0).
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_MainLightOcclusionProbesChannel", 1, 0, forwardCtx, out var mainChannel));
        Assert.Equal(new NVector4(-1f, 0f, 0f, 0f), mainChannel);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_AdditionalLightsOcclusionProbes", 32, 0, forwardCtx, out var addChannel));
        Assert.Equal(new NVector4(-1f, 0f, 0f, 0f), addChannel);

        // Single-material URP preview _ProjectionParams.x == -1f with extracted near/far.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_ProjectionParams", 1, 0, forwardCtx, out var projParams));
        Assert.Equal(-1f, projParams.X, 4);
        Assert.Equal(0.25f, projParams.Y, 3);
        Assert.Equal(250f, projParams.Z, 2);
        Assert.Equal(1f / 250f, projParams.W, 5);

        // Forward-Z _ZBufferParams reconstructs eye depth from forward-Z depth buffer.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_ZBufferParams", 1, 0, forwardCtx, out var fwdZBuf));
        foreach (float eyeDepth in new[] { 0.5f, 5f, 40f, 200f })
        {
            var clip = NVector4.Transform(new NVector4(0f, 0f, -eyeDepth, 1f), forwardProj);
            float ndcZ = clip.Z / clip.W;
            Assert.Equal(eyeDepth, 1f / (fwdZBuf.Z * ndcZ + fwdZBuf.W), eyeDepth * 1e-3f);
        }

        // Reversed-Z _ZBufferParams reconstructs eye depth from reversed-Z depth buffer.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_ZBufferParams", 1, 0, reversedCtx, out var revZBuf));
        foreach (float eyeDepth in new[] { 0.5f, 5f, 40f, 200f })
        {
            var clip = NVector4.Transform(new NVector4(0f, 0f, -eyeDepth, 1f), reversedProj);
            float ndcZ = clip.Z / clip.W;
            Assert.Equal(eyeDepth, 1f / (revZBuf.Z * ndcZ + revZBuf.W), eyeDepth * 1e-3f);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Scene 3D Keyword Policies, ShadowCasterDraw & ForwardAddDraw Extraction
    // -------------------------------------------------------------------------

    [Fact]
    public void Scene3DKeywordPolicies_SelectUrpShadowsAdditionalLightsForwardPlusFallbackLightmapAndFog()
    {
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var urpLitPass = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants:
            [
                ([], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS", "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS", "FOG_LINEAR"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS", "FOG_EXP"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS", "FOG_EXP2"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS", "INSTANCING_ON"], emptyStage)
            ],
            PixelVariants:
            [
                ([], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_ADDITIONAL_LIGHTS"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_ADDITIONAL_LIGHTS", "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "SHADOWS_SHADOWMASK"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_ADDITIONAL_LIGHTS", "FOG_LINEAR"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_ADDITIONAL_LIGHTS", "FOG_EXP"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_ADDITIONAL_LIGHTS", "FOG_EXP2"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_ADDITIONAL_LIGHTS", "INSTANCING_ON"], emptyStage)
            ]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [urpLitPass]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        // Shadows + Additional lights ON, Lightmap OFF, Fog OFF
        var sceneDefault = ShaderPreviewService.PrepareFromReader(
            reader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true, EnableLightmap: false, FogMode: 0));
        var defaultDraw = Assert.Single(sceneDefault.Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("_MAIN_LIGHT_SHADOWS", defaultDraw.Pass.Keywords);
        Assert.Contains("_SHADOWS_SOFT", defaultDraw.Pass.Keywords);
        Assert.Contains("_ADDITIONAL_LIGHTS", defaultDraw.Pass.Keywords);
        Assert.DoesNotContain("LIGHTMAP_ON", defaultDraw.Pass.Keywords);
        Assert.DoesNotContain("INSTANCING_ON", defaultDraw.Pass.Keywords);
        Assert.DoesNotContain("FOG_LINEAR", defaultDraw.Pass.Keywords);

        // Lightmap + DirLightmap + Shadowmask ON
        var sceneLightmap = ShaderPreviewService.PrepareFromReader(
            reader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(
                EnableShadows: true, EnableAdditionalLights: true,
                EnableLightmap: true, EnableDirLightmap: true, EnableShadowmask: true));
        var lmDraw = Assert.Single(sceneLightmap.Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("LIGHTMAP_ON", lmDraw.Pass.Keywords);
        Assert.Contains("DIRLIGHTMAP_COMBINED", lmDraw.Pass.Keywords);
        Assert.Contains("SHADOWS_SHADOWMASK", lmDraw.Pass.Keywords);

        // Fog modes 1 (Linear), 2 (Exp), 3 (Exp2)
        var fogLinearDraw = Assert.Single(ShaderPreviewService.PrepareFromReader(
            reader, sceneCameraTextures: true, sceneOptions: new Scene3DShaderPrepareOptions(FogMode: 1)).Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("FOG_LINEAR", fogLinearDraw.Pass.Keywords);

        var fogExpDraw = Assert.Single(ShaderPreviewService.PrepareFromReader(
            reader, sceneCameraTextures: true, sceneOptions: new Scene3DShaderPrepareOptions(FogMode: 2)).Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("FOG_EXP", fogExpDraw.Pass.Keywords);

        var fogExp2Draw = Assert.Single(ShaderPreviewService.PrepareFromReader(
            reader, sceneCameraTextures: true, sceneOptions: new Scene3DShaderPrepareOptions(FogMode: 3)).Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("FOG_EXP2", fogExp2Draw.Pass.Keywords);

        // Forward+-only Unity 6 URP 17 player build (non-Forward+ and single-cascade shadows stripped)
        var forwardPlusPass = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants:
            [
                (["_ALPHATEST_ON", "_MAIN_LIGHT_SHADOWS_CASCADE", "_FORWARD_PLUS"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS_CASCADE", "_FORWARD_PLUS"], emptyStage)
            ],
            PixelVariants:
            [
                (["_ALPHATEST_ON", "_MAIN_LIGHT_SHADOWS_CASCADE", "_SHADOWS_SOFT_LOW", "_FORWARD_PLUS"], emptyStage),
                (["_MAIN_LIGHT_SHADOWS_CASCADE", "_SHADOWS_SOFT_LOW", "_FORWARD_PLUS"], emptyStage)
            ]);
        var fpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [forwardPlusPass]);
        var fpReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [fpSub]);
        var cutoutMat = CreateSyntheticMaterial(["_ALPHATEST_ON"]);

        var fpScene = ShaderPreviewService.PrepareFromReader(
            fpReader,
            material: cutoutMat,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true));
        var fpDraw = Assert.Single(fpScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("_ALPHATEST_ON", fpDraw.Pass.Keywords);
        Assert.Contains("_MAIN_LIGHT_SHADOWS_CASCADE", fpDraw.Pass.Keywords);
        Assert.Contains("_SHADOWS_SOFT_LOW", fpDraw.Pass.Keywords);
        Assert.Contains("_FORWARD_PLUS", fpDraw.Pass.Keywords);
    }

    [Fact]
    public void ShadowCasterAndForwardAddExtraction_PreservesCutoutTexturesDirectionalShadowAndBuiltInPasses()
    {
        var emptyVs = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var colorPs = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var cutoutShadowPs = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [new ShaderPreviewTextureBinding("_BaseMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);

        var urpForward = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyVs), (["_ALPHATEST_ON"], emptyVs)],
            [([], colorPs), (["_ALPHATEST_ON"], colorPs)]);
        var urpShadow = new SyntheticPassDef("ShadowCaster", "ShadowCaster", new ShaderPreviewState(),
            [([], emptyVs), (["_ALPHATEST_ON"], emptyVs), (["_ALPHATEST_ON", "_CASTING_PUNCTUAL_LIGHT_SHADOW"], emptyVs)],
            [([], colorPs), (["_ALPHATEST_ON"], cutoutShadowPs), (["_ALPHATEST_ON", "_CASTING_PUNCTUAL_LIGHT_SHADOW"], cutoutShadowPs)]);
        var urpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [urpForward, urpShadow]);
        var urpReader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [urpSub],
            textureDefaults: new Dictionary<string, string>(StringComparer.Ordinal) { ["_BaseMap"] = "white" });

        var cutoutMat = CreateSyntheticMaterial(["_ALPHATEST_ON"]);
        var urpScene = ShaderPreviewService.PrepareFromReader(
            urpReader, material: cutoutMat, sceneCameraTextures: true, sceneOptions: Scene3DShaderPrepareOptions.Default);

        Assert.NotNull(urpScene.ShadowCasterDraw);
        Assert.Equal("ShadowCaster", urpScene.ShadowCasterDraw!.Pass.LightMode);
        Assert.Contains("_ALPHATEST_ON", urpScene.ShadowCasterDraw.Pass.Keywords);
        Assert.DoesNotContain("_CASTING_PUNCTUAL_LIGHT_SHADOW", urpScene.ShadowCasterDraw.Pass.Keywords);
        Assert.True(urpScene.Textures.ContainsKey("_BaseMap"), "ShadowCaster cutout texture _BaseMap must be attached to scene.Textures.");

        // disabledShaderPasses = ["ShadowCaster"] skips ShadowCasterDraw cleanly.
        var disabledShadowMat = CreateSyntheticMaterial(["_ALPHATEST_ON"], disabledPasses: ["ShadowCaster"]);
        var noShadowScene = ShaderPreviewService.PrepareFromReader(
            urpReader, material: disabledShadowMat, sceneCameraTextures: true, sceneOptions: Scene3DShaderPrepareOptions.Default);
        Assert.Null(noShadowScene.ShadowCasterDraw);

        // Built-in shader with ForwardBase (SHADOWS_SCREEN + VERTEXLIGHT_ON), ForwardAdd (POINT), and ShadowCaster (SHADOWS_DEPTH).
        var shadowScreenPs = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [new ShaderPreviewTextureBinding("_ShadowMapTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var pointAddPs = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [new ShaderPreviewTextureBinding("_LightTexture0", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);

        var biBase = new SyntheticPassDef("FORWARD", "ForwardBase", new ShaderPreviewState(),
            [(["DIRECTIONAL"], emptyVs), (["DIRECTIONAL", "SHADOWS_SCREEN", "VERTEXLIGHT_ON"], emptyVs)],
            [(["DIRECTIONAL"], colorPs), (["DIRECTIONAL", "SHADOWS_SCREEN"], shadowScreenPs)]);
        var biAdd = new SyntheticPassDef("FORWARD_DELTA", "ForwardAdd", new ShaderPreviewState { Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One },
            [(["POINT"], emptyVs), (["SPOT"], emptyVs)],
            [(["POINT"], pointAddPs), (["SPOT"], pointAddPs)]);
        var biShadow = new SyntheticPassDef("ShadowCaster", "ShadowCaster", new ShaderPreviewState(),
            [(["SHADOWS_DEPTH"], emptyVs), (["SHADOWS_CUBE"], emptyVs)],
            [(["SHADOWS_DEPTH"], colorPs), (["SHADOWS_CUBE"], colorPs)]);
        var biSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [biBase, biAdd, biShadow]);
        var biReader = new SyntheticShaderPreviewReader("Standard", [biSub]);

        var biScene = ShaderPreviewService.PrepareFromReader(
            biReader, sceneCameraTextures: true, sceneOptions: Scene3DShaderPrepareOptions.Default);
        Assert.Equal(RenderPipelineKind.BuiltIn, biScene.PipelineKind);
        var baseDraw = Assert.Single(biScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("SHADOWS_SCREEN", baseDraw.Pass.Keywords);
        Assert.Contains("VERTEXLIGHT_ON", baseDraw.Pass.Keywords);
        Assert.True(biScene.Textures.TryGetValue("_ShadowMapTexture", out var shadowTex));
        Assert.Equal([255, 255, 255, 255], shadowTex.Pixels[..4]);

        Assert.NotNull(biScene.ShadowCasterDraw);
        Assert.Contains("SHADOWS_DEPTH", biScene.ShadowCasterDraw!.Pass.Keywords);
        Assert.DoesNotContain("SHADOWS_CUBE", biScene.ShadowCasterDraw.Pass.Keywords);

        Assert.NotNull(biScene.ForwardAddDraw);
        Assert.Equal("ForwardAdd", biScene.ForwardAddDraw!.Pass.LightMode);
        Assert.Contains("POINT", biScene.ForwardAddDraw.Pass.Keywords);
        Assert.True(biScene.Textures.ContainsKey("_LightTexture0"));
    }

    [Fact]
    public void RealUnity6Fixtures_PrepareForScene3D_ExtractsShadowCasterAndForwardAdd_AndPrepareSkyboxLinearHdr()
    {
        foreach (string relPath in new[] { Fixture60003RelativePath, Fixture60005RelativePath })
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File(relPath));

            var standardMat = manager.ProjectIndex.GetHandles()
                .Where(static h => h.Type == ClassIDType.Material && h.Name == "fixture_standard")
                .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
                .Single();
            Assert.True(standardMat.m_Shader.TryGet(out var standardShader));

            var scene = ShaderPreviewService.PrepareForScene3D(
                standardShader,
                standardMat,
                static (_, _) => { },
                manager.ResolveHandle,
                CancellationToken.None);

            Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out string reason), $"{relPath}: {reason}");
            Assert.NotNull(scene.ShadowCasterDraw);
            Assert.Equal("ShadowCaster", scene.ShadowCasterDraw!.Pass.LightMode, ignoreCase: true);
            Assert.Contains("SHADOWS_DEPTH", scene.ShadowCasterDraw.Pass.Keywords);
            Assert.NotNull(scene.ForwardAddDraw);
            Assert.Equal("ForwardAdd", scene.ForwardAddDraw!.Pass.LightMode, ignoreCase: true);
        }

        // Real Unity 6000.5 Skybox/Procedural shader & material prepared in linear HDR
        using var skyManager = new AssetsManager { LazyLoading = true };
        skyManager.LoadFiles(UnityFixtureCorpus.File(Fixture60005PlayerRelativePath));
        var skyboxMat = skyManager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material)
            .Select(h => skyManager.ResolveHandle(h) as Material)
            .FirstOrDefault(m => m != null && m.m_Shader.TryGet(out var s) &&
                ShaderPreviewReader.ReadName(s).Contains("Skybox", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(skyboxMat);
        Assert.True(skyboxMat!.m_Shader.TryGet(out var skyboxShader));

        var skyboxScene = ShaderPreviewService.PrepareSkyboxForScene3D(
            skyboxShader,
            skyboxMat,
            static (_, _) => { },
            skyManager.ResolveHandle,
            CancellationToken.None);
        Assert.Equal(ShaderPreviewGeometry.Skybox, skyboxScene.Geometry);
        Assert.True(skyboxScene.LinearColorSpace);
        var skyDraw = Assert.Single(skyboxScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.DoesNotContain("UNITY_COLORSPACE_GAMMA", skyDraw.Pass.Keywords);

        // Verify linear unity_ColorSpaceDouble is bound even though Skybox/Procedural is Built-in pipeline.
        var testBuf = new ShaderPreviewBuffer("SkyboxGlobals", 0, 16,
            [new ShaderPreviewParameter("unity_ColorSpaceDouble", 0, 1, 4, false, 1, 0)]);
        var packed = ShaderPreviewService.BindConstants(
            skyboxScene, skyDraw, testBuf, NMatrix.Identity, NMatrix.Identity, NVector3.Zero, 256,
            new HashSet<string>(), 0f, 0f, null, null, null, null, null);
        var floats = MemoryMarshal.Cast<byte, float>(packed);
        Assert.Equal(4.5947938f, floats[0], 4);
    }

    [Fact]
    public void PrepareSkyboxFromReader_SixSidedPreservesAllSixSidesInLinearHdr()
    {
        string[] faceTextures = ["_FrontTex", "_BackTex", "_LeftTex", "_RightTex", "_UpTex", "_DownTex"];
        var emptyVs = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passes = new List<ShaderPreviewPassDefinition>(6);
        var texDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < faceTextures.Length; i++)
        {
            texDefaults[faceTextures[i]] = "white";
            var ps = new ShaderPreviewStage("DXBC"u8.ToArray(), [],
                [new ShaderPreviewTextureBinding(faceTextures[i], 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
            passes.Add(new SyntheticPassDef($"Side{i}", "Always", new ShaderPreviewState(),
                [([], emptyVs), (["UNITY_COLORSPACE_GAMMA"], emptyVs)],
                [([], ps), (["UNITY_COLORSPACE_GAMMA"], ps)]));
        }

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PreviewType"] = "Skybox" },
            "",
            passes);
        var reader = new SyntheticShaderPreviewReader("Skybox/6 Sided", [sub], textureDefaults: texDefaults);

        var skyboxScene = ShaderPreviewService.PrepareSkyboxFromReader(reader);
        Assert.Equal(ShaderPreviewGeometry.Skybox, skyboxScene.Geometry);
        Assert.True(skyboxScene.LinearColorSpace);
        var draws = skyboxScene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        Assert.Equal(6, draws.Length);
        for (int side = 0; side < 6; side++)
        {
            Assert.Equal(side, draws[side].SkyboxSide);
            Assert.DoesNotContain("UNITY_COLORSPACE_GAMMA", draws[side].Pass.Keywords);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Multi-Light, Shadow, Lightmap HDR, Fog & SH Packing Helpers
    // -------------------------------------------------------------------------

    [Fact]
    public void UrpAdditionalLightPacker_ConvertsRhToLh_PacksForwardForwardPlusAndTop8PerObjectIndices()
    {
        var lights = new List<Scene3DLightInfo>
        {
            // Point light near origin (RH x=2 -> LH x=-2)
            new("PointNear", LightType.Point, new NVector3(2f, 3f, 4f), new NVector3(1f, 0.5f, 0.25f), Intensity: 2f, Range: 10f, IsEnabled: true),
            // Disabled light (must be skipped)
            new("Disabled", LightType.Point, new NVector3(0f, 1f, 0f), new NVector3(1f, 1f, 1f), Intensity: 10f, Range: 20f, IsEnabled: false),
            // Spot light shining down (-Y) from (0, 5, 0)
            new("SpotDown", LightType.Spot, new NVector3(0f, 5f, 0f), new NVector3(0.5f, 1f, 0.5f), Intensity: 3f, Range: 20f, IsEnabled: true,
                DirectionRH: new NVector3(0f, -1f, 0f), SpotAngle: 60f, InnerSpotAngle: 30f),
            // Additional directional light (must be placed FIRST at index 0 for Forward+!)
            new("FillDir", LightType.Directional, new NVector3(1f, -1f, 0f), new NVector3(0.25f, 0.5f, 1f), Intensity: 1.5f, Range: 0f, IsEnabled: true,
                DirectionRH: new NVector3(1f, -1f, 0f))
        };
        // Add 8 extra distant point lights to test top-8 per-object light index selection.
        for (int i = 0; i < 8; i++)
        {
            lights.Add(new Scene3DLightInfo(
                $"FarPoint{i}", LightType.Point, new NVector3(50f + i * 10f, 0f, 0f),
                new NVector3(1f, 1f, 1f), Intensity: 1f, Range: 5f, IsEnabled: true));
        }

        var packed = UrpRenderPipelineProvider.PackAdditionalLights(lights, linearColorSpace: true);
        Assert.Equal(256, UrpRenderPipelineProvider.MaxAdditionalLights);
        Assert.Equal(11, packed.Count);
        Assert.Equal(1, packed.DirectionalCount);
        Assert.Equal(11, packed.Positions.Length);
        Assert.Equal(80, packed.StructuredBufferStride);
        Assert.Equal(11 * 80, packed.StructuredBufferBytes.Length);
        Assert.Equal(11 * 80, packed.StructuredBufferBytes80.Length);
        Assert.Equal(11 * 84, packed.StructuredBufferBytes84.Length);
        Assert.Equal(packed.StructuredBufferBytes80, packed.GetStructuredBufferBytesForStride(80));
        Assert.Equal(packed.StructuredBufferBytes84, packed.GetStructuredBufferBytesForStride(84));

        // Index 0 must be FillDir (additional directional first): forwardRH=(1,-1,0) -> forwardLH=(-1,-1,0)/sqrt2 -> toLightLH=(+1,+1,0)/sqrt2, w=0
        var expectedDirToLight = NVector3.Normalize(new NVector3(1f, 1f, 0f));
        Assert.Equal(expectedDirToLight.X, packed.Positions[0].X, 4);
        Assert.Equal(expectedDirToLight.Y, packed.Positions[0].Y, 4);
        Assert.Equal(expectedDirToLight.Z, packed.Positions[0].Z, 4);
        Assert.Equal(0f, packed.Positions[0].W, 4);
        Assert.Equal(new NVector4(0f, 1f, 0f, 1f), packed.Attenuations[0]);

        // Index 1 must be PointNear: RH (2, 3, 4) -> LH (-2, 3, 4), w=1, invRangeSq=1/100, smooth fade y=1/0.36
        Assert.Equal(new NVector4(-2f, 3f, 4f, 1f), packed.Positions[1]);
        Assert.Equal(0.01f, packed.Attenuations[1].X, 5);
        Assert.Equal(1f / 0.36f, packed.Attenuations[1].Y, 5);

        // Index 2 must be SpotDown: spotDir = -forwardLH = (0, +1, 0, 0); verify exact URP AngleAttenuation
        Assert.Equal(new NVector4(0f, 5f, 0f, 1f), packed.Positions[2]);
        Assert.Equal(new NVector4(0f, 1f, 0f, 0f), packed.SpotDirections[2]);
        Assert.Equal(1f / 0.36f, packed.Attenuations[2].Y, 5);
        float cosOuter = MathF.Cos(30f * MathF.PI / 180f);
        float cosInner = MathF.Cos(15f * MathF.PI / 180f);
        float attenAtCenter = Math.Clamp(1f * packed.Attenuations[2].Z + packed.Attenuations[2].W, 0f, 1f);
        float attenAtInner = Math.Clamp(cosInner * packed.Attenuations[2].Z + packed.Attenuations[2].W, 0f, 1f);
        float attenAtOuter = Math.Clamp(cosOuter * packed.Attenuations[2].Z + packed.Attenuations[2].W, 0f, 1f);
        Assert.Equal(1f, attenAtCenter, 4);
        Assert.Equal(1f, attenAtInner, 4);
        Assert.Equal(0f, attenAtOuter, 4);

        // Forward+ float _FPParams0..2 matching Unity's (uint)_FPParams0.z/w, plus single-cluster ZBin & Tile bitsets
        Assert.Equal(10f, packed.FpParams0.Z);
        Assert.Equal(1f, packed.FpParams0.W);
        Assert.Equal(1f, packed.FpParams1.Z);
        Assert.Equal(1f, packed.FpParams1.W);
        Assert.Equal(1f, packed.FpParams2.X);
        Assert.Equal(1f, packed.FpParams2.Y);

        Assert.Equal(9u << 16, BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan(0, 4)));
        Assert.Equal(0xFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan(4, 4)));
        Assert.Equal(0x3FFu, BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan(8, 4)));
        Assert.Equal(0x3FFu, BinaryPrimitives.ReadUInt32LittleEndian(packed.TileBufferBytes.AsSpan(0, 4)));

        // Verify 80B pre-URP-14 entry 1 matches PointNear position and occlusion probe channel (-1,0,0,0)
        var sbFloats80 = MemoryMarshal.Cast<byte, float>(packed.StructuredBufferBytes80);
        Assert.Equal(-2f, sbFloats80[20 + 0], 4);
        Assert.Equal(3f, sbFloats80[20 + 1], 4);
        Assert.Equal(4f, sbFloats80[20 + 2], 4);
        Assert.Equal(1f, sbFloats80[20 + 3], 4);
        Assert.Equal(-1f, sbFloats80[20 + 16], 4);

        // Verify 84B URP-14+/Unity 6 entry 1 matches PointNear position, occlusion channel, and trailing uint layerMask
        var packed84 = UrpRenderPipelineProvider.PackAdditionalLights(lights, linearColorSpace: true, reflectionProbeCount: 2, additionalLightStride: 84);
        Assert.Equal(84, packed84.StructuredBufferStride);
        Assert.Equal(11 * 84, packed84.StructuredBufferBytes.Length);
        var entry84 = packed84.StructuredBufferBytes.AsSpan(84, 84);
        Assert.Equal(packed84.Positions[1], MemoryMarshal.Read<NVector4>(entry84));
        Assert.Equal(UrpRenderPipelineProvider.DefaultOcclusionProbeChannel, MemoryMarshal.Read<NVector4>(entry84[64..]));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(entry84[80..]));
        // Probe range follows the 10 punctual lights: min=10, max=11
        Assert.Equal((11u << 16) | 10u, BinaryPrimitives.ReadUInt32LittleEndian(packed84.ZBinBufferBytes.AsSpan(4, 4)));
        Assert.Equal(0xFFFu, BinaryPrimitives.ReadUInt32LittleEndian(packed84.TileBufferBytes.AsSpan(0, 4)));

        // Per-object top-8 light selection near origin must prioritize FillDir (0), PointNear (1), and SpotDown (2) first.
        UrpRenderPipelineProvider.ComputePerObjectLightIndices(
            packed, new NVector3(-1f, 2f, 3f), out var lightData, out var indices0, out var indices1);
        Assert.Equal(8f, lightData.Y);
        Assert.Equal(1f, lightData.Z);
        int[] chosen =
        [
            (int)indices0.X, (int)indices0.Y, (int)indices0.Z, (int)indices0.W,
            (int)indices1.X, (int)indices1.Y, (int)indices1.Z, (int)indices1.W
        ];
        Assert.Contains(0, chosen[..3]);
        Assert.Contains(1, chosen[..3]);
        Assert.Contains(2, chosen[..3]);

        // Empty list produces safe zeroed Forward+ params and empty ZBin range headers
        var emptyPacked = UrpRenderPipelineProvider.PackAdditionalLights(Array.Empty<Scene3DLightInfo>());
        Assert.Equal(0, emptyPacked.Count);
        Assert.Equal(NVector4.Zero, emptyPacked.FpParams0);
        Assert.Equal(NVector4.Zero, emptyPacked.FpParams1);
        Assert.Equal(NVector4.Zero, emptyPacked.FpParams2);
        Assert.Equal(0xFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(emptyPacked.ZBinBufferBytes.AsSpan(0, 4)));
        Assert.Equal(0xFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(emptyPacked.ZBinBufferBytes.AsSpan(4, 4)));

        // Unbounded multi-word additional light capacity + custom RenderingLayerMask parity across 80B & 84B strides
        var customLayerLight = lights[0] with { RenderingLayerMask = 0x80000005u };
        var manyLights = Enumerable.Repeat(customLayerLight, 260).ToArray();
        var packedMany = UrpRenderPipelineProvider.PackAdditionalLights(manyLights, linearColorSpace: true, additionalLightStride: 84);
        Assert.Equal(260, packedMany.Count);
        Assert.Equal(260f, packedMany.FpParams0.Z);
        Assert.Equal(9f, packedMany.FpParams1.W);
        Assert.Equal(259u << 16, BinaryPrimitives.ReadUInt32LittleEndian(packedMany.ZBinBufferBytes.AsSpan(0, 4)));
        for (int word = 0; word < 8; word++)
        {
            Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(packedMany.TileBufferBytes.AsSpan(word * 4, 4)));
            Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(packedMany.ZBinBufferBytes.AsSpan((2 + word) * 4, 4)));
        }
        Assert.Equal(0xFu, BinaryPrimitives.ReadUInt32LittleEndian(packedMany.TileBufferBytes.AsSpan(8 * 4, 4)));
        Assert.Equal(0xFu, BinaryPrimitives.ReadUInt32LittleEndian(packedMany.ZBinBufferBytes.AsSpan((2 + 8) * 4, 4)));
        Assert.Equal(260 * 80, packedMany.StructuredBufferBytes80.Length);
        Assert.Equal(260 * 84, packedMany.StructuredBufferBytes84.Length);
        Assert.Equal(0x80000005u, BinaryPrimitives.ReadUInt32LittleEndian(packedMany.StructuredBufferBytes84.AsSpan(259 * 84 + 80, 4)));
    }

    [Fact]
    public void BuiltInVertexLightAndWorldToLightPackers_MatchUnityShade4PointLights_AndGuardForwardBaseLightColor()
    {
        var lights = new Scene3DLightInfo[]
        {
            new("Far", LightType.Point, new NVector3(100f, 0f, 0f), new NVector3(1f, 1f, 1f), Intensity: 1f, Range: 10f, IsEnabled: true),
            new("NearRed", LightType.Point, new NVector3(3f, 2f, 1f), new NVector3(1f, 0f, 0f), Intensity: 2f, Range: 5f, IsEnabled: true),
            new("NearGreen", LightType.Spot, new NVector3(-4f, 1f, 2f), new NVector3(0f, 1f, 0f), Intensity: 1.5f, Range: 10f, IsEnabled: true),
            new("DirIgnored", LightType.Directional, new NVector3(0f, -1f, 0f), new NVector3(1f, 1f, 1f), Intensity: 5f, Range: 0f, IsEnabled: true)
        };

        var packed = BuiltInRenderPipelineProvider.PackVertexLights(lights, NVector3.Zero, linearColorSpace: false);
        Assert.Equal(3, packed.Count);
        // NearGreen has higher luminance * attenuation at origin (0.172) than NearRed (0.028), so slot 0 = NearGreen, slot 1 = NearRed.
        // Slot 0: NearGreen (RH x=-4 -> LH x=+4), atten = 25 / 10^2 = 0.25
        Assert.Equal(4f, packed.LightPosX0.X, 4);
        Assert.Equal(1f, packed.LightPosY0.X, 4);
        Assert.Equal(2f, packed.LightPosZ0.X, 4);
        Assert.Equal(0.25f, packed.LightAtten0.X, 4);
        Assert.Equal(new NVector4(0f, 1.5f, 0f, 1f), packed.LightColor0);
        // Slot 1: NearRed (RH x=3 -> LH x=-3), atten = 25 / 5^2 = 1.0
        Assert.Equal(-3f, packed.LightPosX0.Y, 4);
        Assert.Equal(2f, packed.LightPosY0.Y, 4);
        Assert.Equal(1f, packed.LightPosZ0.Y, 4);
        Assert.Equal(1f, packed.LightAtten0.Y, 4);
        Assert.Equal(new NVector4(2f, 0f, 0f, 1f), packed.LightColor1);
        // Slot 3 unused -> zero
        Assert.Equal(NVector4.Zero, packed.LightColor3);

        // unity_WorldToLight transforms a world point at distance == range from light center to unit radius.
        var w2l = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(lights[1]);
        var edgeWorldLH = new NVector3(-3f + 5f, 2f, 1f);
        var lightSpace = NVector4.Transform(new NVector4(edgeWorldLH, 1f), w2l);
        Assert.Equal(1f, new NVector3(lightSpace.X, lightSpace.Y, lightSpace.Z).Length(), 4);

        // ForwardBase with 1 main light must NOT duplicate lights[0] into unity_LightColor[0].
        var mainLight = new ShaderPreviewLight(NVector3.UnitY, new NVector3(0.9f, 0.8f, 0.7f));
        var buf = new ShaderPreviewBuffer("UnityPerFrame", 0, 64,
            [new ShaderPreviewParameter("unity_LightColor", 0, 1, 4, false, 4, 0)]);
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [buf], []);
        var forwardBasePass = new LegacyShaderPreviewPass("Standard", "FORWARD", "ForwardBase", [], new ShaderPreviewState(), stage, stage);
        var vertexPass = new LegacyShaderPreviewPass("VertexLit", "VERTEX", "Vertex", [], new ShaderPreviewState(), stage, stage);
        var baseScene = CreateScene(RenderPipelineKind.BuiltIn, BuiltInRenderPipelineProvider.Instance, mainLight, forwardBasePass);
        var vertexScene = CreateScene(RenderPipelineKind.BuiltIn, BuiltInRenderPipelineProvider.Instance, mainLight, vertexPass);

        var baseBytes = ShaderPreviewService.BindConstants(baseScene, (ShaderPreviewDraw)baseScene.Operations[0], buf,
            NMatrix.Identity, NMatrix.Identity, NVector3.Zero, 128, new HashSet<string>(), 0f, 0f, null, null, null, null, null);
        var baseFloats = MemoryMarshal.Cast<byte, float>(baseBytes);
        Assert.Equal(0f, baseFloats[0]);
        Assert.Equal(0f, baseFloats[1]);
        Assert.Equal(0f, baseFloats[2]);

        var vertexBytes = ShaderPreviewService.BindConstants(vertexScene, (ShaderPreviewDraw)vertexScene.Operations[0], buf,
            NMatrix.Identity, NMatrix.Identity, NVector3.Zero, 128, new HashSet<string>(), 0f, 0f, null, null, null, null, null);
        var vertexFloats = MemoryMarshal.Cast<byte, float>(vertexBytes);
        Assert.Equal(0.9f, vertexFloats[0], 4);
    }

    [Fact]
    public void LightmapHdrFogShadowAndEnvironmentShPackers_MatchExactUnityFormulas()
    {
        // Lightmap HDR params
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.BC6H, linearColorSpace: true));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBAHalf, linearColorSpace: true));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBAFloat, linearColorSpace: true));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGB9e5Float, linearColorSpace: true));
        Assert.Equal(new NVector4(34.493242f, 2.2f, 0f, 1f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.DXT5, linearColorSpace: true));
        Assert.Equal(new NVector4(5f, 1f, 0f, 0f), UrpRenderPipelineProvider.ComputeLightmapHdrParams(TextureFormat.RGBA32, linearColorSpace: false));

        // Fog params enabled vs disabled
        var fogEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            FogEnabled = true,
            FogMode = 1,
            FogDensity = 0.05f,
            LinearFogStart = 10f,
            LinearFogEnd = 110f,
            FogColor = new NVector3(0.5f, 0.25f, 1.0f)
        };
        var (fogParamsOn, fogColorLinear) = UrpRenderPipelineProvider.ComputeUnityFogUniforms(fogEnv, fogEnabled: true, linearColorSpace: true);
        Assert.Equal(0.05f * 1.2011224f, fogParamsOn.X, 6);
        Assert.Equal(0.05f * 1.4426950f, fogParamsOn.Y, 6);
        Assert.Equal(-1f / 100f, fogParamsOn.Z, 6);
        Assert.Equal(110f / 100f, fogParamsOn.W, 6);
        Assert.Equal(SoftUniformDefaults.SrgbToLinear(0.5f), fogColorLinear.X, 4);
        Assert.Equal(SoftUniformDefaults.SrgbToLinear(0.25f), fogColorLinear.Y, 4);
        Assert.Equal(1f, fogColorLinear.Z, 4);
        // Linear fog = 1.0 at start (10), 0.5 at midpoint (60), 0.0 at end (110)
        Assert.Equal(1f, Math.Clamp(10f * fogParamsOn.Z + fogParamsOn.W, 0f, 1f), 5);
        Assert.Equal(0.5f, Math.Clamp(60f * fogParamsOn.Z + fogParamsOn.W, 0f, 1f), 5);
        Assert.Equal(0f, Math.Clamp(110f * fogParamsOn.Z + fogParamsOn.W, 0f, 1f), 5);

        var (fogParamsOff, _) = UrpRenderPipelineProvider.ComputeUnityFogUniforms(fogEnv, fogEnabled: false, linearColorSpace: true);
        Assert.Equal(new NVector4(0f, 0f, 0f, 1f), fogParamsOff);

        // Shadow uniforms
        var w2s = NMatrix.CreateTranslation(0.25f, 0.5f, 0.75f);
        var shadow = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
            in w2s, new NVector3(1f, 2f, 3f), splitSphereRadiusSq: 400f, shadowStrength: 0.85f, softShadows: true, shadowMapSize: 2048);
        Assert.Equal(w2s, shadow.WorldToShadow0);
        Assert.Equal(new NVector4(1f, 2f, 3f, 400f), shadow.CascadeSplitSphere0);
        Assert.Equal(new NVector4(400f, 0f, 0f, 0f), shadow.CascadeSplitSphereRadii);
        Assert.Equal(new NVector4(0.85f, 1f, 0f, 0f), shadow.ShadowParams);
        Assert.Equal(new NVector4(1f / 2048f, 1f / 2048f, 2048f, 2048f), shadow.ShadowmapSize);
        Assert.Equal(-0.5f / 2048f, shadow.ShadowOffset0.X, 6);
        Assert.Equal(-0.5f / 2048f, shadow.ShadowOffset0.Y, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset0.Z, 6);
        Assert.Equal(-0.5f / 2048f, shadow.ShadowOffset0.W, 6);
        Assert.Equal(-0.5f / 2048f, shadow.ShadowOffset1.X, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset1.Y, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset1.Z, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset1.W, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset2.X, 6);
        Assert.Equal(-0.5f / 2048f, shadow.ShadowOffset2.Y, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset3.X, 6);
        Assert.Equal(0.5f / 2048f, shadow.ShadowOffset3.Y, 6);

        // Default shadow textures respect Reversed-Z (0.0f unshadowed under GEqual) vs Forward-Z (1.0f under LEqual)
        var revShadowTex = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_MainLightShadowmapTexture", ShaderPreviewTextureDimension.Texture2D, new NVector3(0.2f), reversedZ: true);
        var fwdShadowTex = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_MainLightShadowmapTexture", ShaderPreviewTextureDimension.Texture2D, new NVector3(0.2f), reversedZ: false);
        Assert.NotNull(revShadowTex);
        Assert.NotNull(fwdShadowTex);
        Assert.Equal(0f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(revShadowTex!.Pixels), 6);
        Assert.Equal(1f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(fwdShadowTex!.Pixels), 6);

        // SH: Trilight exact pole & equator reconstruction
        var mainLight = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
        var trilightEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 1,
            AmbientSkyColor = new NVector3(0.4f, 0.6f, 0.9f),
            AmbientEquatorColor = new NVector3(0.5f, 0.45f, 0.4f),
            AmbientGroundColor = new NVector3(0.2f, 0.15f, 0.1f),
            AmbientIntensity = 1.2f
        };
        var triSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(trilightEnv, new NVector3(0.05f), mainLight, useSceneEnvironment: true);
        var expectedSky = new NVector3(SoftUniformDefaults.SrgbToLinear(0.4f), SoftUniformDefaults.SrgbToLinear(0.6f), SoftUniformDefaults.SrgbToLinear(0.9f)) * 1.2f;
        var expectedEq = new NVector3(SoftUniformDefaults.SrgbToLinear(0.5f), SoftUniformDefaults.SrgbToLinear(0.45f), SoftUniformDefaults.SrgbToLinear(0.4f)) * 1.2f;
        var expectedGnd = new NVector3(SoftUniformDefaults.SrgbToLinear(0.2f), SoftUniformDefaults.SrgbToLinear(0.15f), SoftUniformDefaults.SrgbToLinear(0.1f)) * 1.2f;
        AssertVectorsClose(expectedSky, EvalUnityShL2(triSh, NVector3.UnitY));
        AssertVectorsClose(expectedGnd, EvalUnityShL2(triSh, -NVector3.UnitY));
        AssertVectorsClose(expectedEq, EvalUnityShL2(triSh, NVector3.UnitX));
        AssertVectorsClose(expectedEq, EvalUnityShL2(triSh, NVector3.UnitZ));

        // SH: Skybox mode with 27-float AmbientProbeSh delegates directly to SphericalHarmonicsL2.ToUnityShaderVectors
        var probeCoeffs = new float[27];
        probeCoeffs[0] = 1.0f; probeCoeffs[1] = 0.25f; probeCoeffs[6] = 0.1f; probeCoeffs[8] = 0.05f;
        probeCoeffs[9] = 0.8f; probeCoeffs[18] = 0.6f;
        var probeEnv = new Scene3DEnvironmentInfo { HasRenderSettings = true, AmbientMode = 0, AmbientProbeSh = probeCoeffs };
        var probeSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(probeEnv, new NVector3(0.05f), mainLight, useSceneEnvironment: true);
        Assert.Equal(SphericalHarmonicsL2.ToUnityShaderVectors(probeCoeffs), probeSh);

        // Constant white Unity serialized ambient probe (sh[c,0]=1) must evaluate to (1,1,1)
        var whiteProbeCoeffs = new float[27];
        whiteProbeCoeffs[0] = 1f; whiteProbeCoeffs[9] = 1f; whiteProbeCoeffs[18] = 1f;
        var whiteProbeEnv = new Scene3DEnvironmentInfo { HasRenderSettings = true, AmbientMode = 0, AmbientProbeSh = whiteProbeCoeffs };
        var whiteProbeSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(whiteProbeEnv, new NVector3(0.05f), mainLight, useSceneEnvironment: true);
        AssertVectorsClose(NVector3.One, EvalUnityShL2(whiteProbeSh, NVector3.Normalize(new NVector3(0.3f, 0.8f, -0.5f))));

        // SH: Flat mode
        var flatEnv = new Scene3DEnvironmentInfo { HasRenderSettings = true, AmbientMode = 3, AmbientSkyColor = new NVector3(0.5f, 0.5f, 0.5f), AmbientIntensity = 2f };
        var flatSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(flatEnv, new NVector3(0.05f), mainLight, useSceneEnvironment: true);
        float expectedFlat = SoftUniformDefaults.SrgbToLinear(0.5f) * 2f;
        AssertVectorsClose(new NVector3(expectedFlat), EvalUnityShL2(flatSh, NVector3.UnitY));
        AssertVectorsClose(new NVector3(expectedFlat), EvalUnityShL2(flatSh, -NVector3.UnitY));
    }

    // -------------------------------------------------------------------------
    // 4. Material Variant m_InvalidKeywords Fix & On-Demand Session Loaders
    // -------------------------------------------------------------------------

    [Fact]
    public void MergeMaterialVariantChain_RespectsInvalidKeywordsAndAllowsChildReEnable()
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        SerializedFile ownerFile = sf;

        // 2-level chain: parent has 4 keywords; child invalidates 3 of them.
        var parent = CreateSyntheticMaterial(["_NORMALMAP", "_EMISSION", "_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT"]);
        var child = CreateSyntheticMaterial(
            validKeywords: [],
            invalidKeywords: ["_EMISSION", "_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT"]);

        Scene3DShaderAssetSession.MergeMaterialVariantChain([child, parent], ref ownerFile);
        Assert.Equal(["_NORMALMAP"], child.m_ValidKeywords);
        Assert.Contains("_EMISSION", child.m_InvalidKeywords);
        Assert.Contains("_ALPHATEST_ON", child.m_InvalidKeywords);

        // InferStructuralSurfaceKeywords must NOT force _ALPHATEST_ON back on when explicitly invalidated by variant.
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyStage)], [([], emptyStage), (["_ALPHATEST_ON"], emptyStage)]);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RenderPipeline"] = "UniversalPipeline",
                ["RenderType"] = "TransparentCutout"
            },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [sub]);
        var kw = new HashSet<string>(child.m_ValidKeywords, StringComparer.Ordinal);
        UrpRenderPipelineProvider.InferStructuralSurfaceKeywords(reader, sub, child, kw, new Dictionary<string, NVector4>());
        Assert.DoesNotContain("_ALPHATEST_ON", kw);

        // 3-level chain: grandparent enables _EMISSION, parent invalidates _EMISSION, child re-enables _EMISSION.
        var grandparent = CreateSyntheticMaterial(["_EMISSION", "_NORMALMAP"]);
        var midParent = CreateSyntheticMaterial(validKeywords: [], invalidKeywords: ["_EMISSION"]);
        var leafChild = CreateSyntheticMaterial(validKeywords: ["_EMISSION"], invalidKeywords: ["_NORMALMAP"]);

        Scene3DShaderAssetSession.MergeMaterialVariantChain([leafChild, midParent, grandparent], ref ownerFile);
        Assert.Equal(["_EMISSION"], leafChild.m_ValidKeywords);
        Assert.DoesNotContain("_NORMALMAP", leafChild.m_ValidKeywords);
    }

    [Fact]
    public void Scene3DShaderAssetSession_OnDemandLoaders_LoadSkyboxTexture2DCubemapLightProbesAndMaterialOptions()
    {
        string fixturePath = UnityFixtureCorpus.File(Fixture60003RelativePath);
        string materialFileName;
        string textureFileName;
        long standardMatPathId;
        long skyboxMatPathId;
        long texture2DPathId;
        string texture2DInfo;

        using (var probe = new AssetsManager { LazyLoading = true })
        {
            probe.LoadFiles(fixturePath);
            var stdHandle = probe.ProjectIndex.GetHandles().First(static h => h.Type == ClassIDType.Material && h.Name == "fixture_standard");
            materialFileName = stdHandle.SerializedFileName;
            standardMatPathId = stdHandle.PathID;

            var texHandle = probe.ProjectIndex.GetHandles()
                .Where(static h => h.Type == ClassIDType.Texture2D)
                .Select(h => (Handle: h, Tex: probe.ResolveHandle(h) as Texture2D))
                .First(static x => x.Tex != null && x.Tex.m_Width > 0 && x.Tex.m_Height > 0 && x.Tex.image_data.Size > 0);
            textureFileName = texHandle.Handle.SerializedFileName;
            texture2DPathId = texHandle.Handle.PathID;
            texture2DInfo = $"{texHandle.Tex!.m_Name} ({texHandle.Tex.m_Width}x{texHandle.Tex.m_Height}, {texHandle.Tex.m_TextureFormat}, sf={textureFileName})";

            var skyMatHandle = probe.ProjectIndex.GetHandles()
                .Where(static h => h.Type == ClassIDType.Material)
                .FirstOrDefault(h =>
                {
                    var m = probe.ResolveHandle(h) as Material;
                    return m != null && m.m_Shader.TryGet(out var s) &&
                           ShaderPreviewReader.ReadName(s).Contains("Skybox", StringComparison.OrdinalIgnoreCase);
                });
            skyboxMatPathId = skyMatHandle?.PathID ?? 0L;
        }

        using var mainManager = new AssetsManager { LazyLoading = true };
        using var session = new Scene3DShaderAssetSession(
            mainManager,
            name => string.Equals(name, materialFileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, textureFileName, StringComparison.OrdinalIgnoreCase)
                ? fixturePath
                : null);
        var cache = new ShaderPreviewSceneCache();

        // 1. TryPrepareMaterial with explicit Scene3DShaderPrepareOptions
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "Fixture60003" };
        var item = new Scene3DRenderItem
        {
            Index = 0,
            Name = "std_obj",
            MaterialName = "fixture_standard",
            MaterialSourceFileName = materialFileName,
            MaterialPathId = standardMatPathId
        };
        var prepared = session.TryPrepareMaterial(
            snapshot, item, cache, CancellationToken.None,
            new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true));
        if (ShaderPreviewRendererFactory.Default.IsAvailable)
        {
            Assert.NotNull(prepared);
            Assert.NotNull(prepared!.Scene.ShadowCasterDraw);
            Assert.NotNull(prepared.Scene.ForwardAddDraw);
        }

        // 2. TryPrepareTexture on real Texture2D via ClassIDType.UnknownType
        var texRef = new Scene3DAssetRef(textureFileName, texture2DPathId);
        var preparedTex = session.TryPrepareTexture(texRef, linearColorSpace: true, CancellationToken.None, out var texFormat);
        Assert.True(preparedTex != null, $"TryPrepareTexture returned null for {texture2DInfo}");
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, preparedTex!.Dimension);
        Assert.NotEqual(default, texFormat);

        // 3. TryPrepareSkyboxMaterial on real Unity 6000.5 player-mono Skybox/Procedural material
        string playerFixturePath = UnityFixtureCorpus.File(Fixture60005PlayerRelativePath);
        string skyboxFileName;
        using (var skyProbe = new AssetsManager { LazyLoading = true })
        {
            skyProbe.LoadFiles(playerFixturePath);
            var skyMatHandle = skyProbe.ProjectIndex.GetHandles()
                .Where(static h => h.Type == ClassIDType.Material)
                .First(h =>
                {
                    var m = skyProbe.ResolveHandle(h) as Material;
                    return m != null && m.m_Shader.TryGet(out var s) &&
                           ShaderPreviewReader.ReadName(s).Contains("Skybox", StringComparison.OrdinalIgnoreCase);
                });
            skyboxFileName = skyMatHandle.SerializedFileName;
            skyboxMatPathId = skyMatHandle.PathID;
        }

        using (var skySession = new Scene3DShaderAssetSession(
            mainManager,
            name => string.Equals(name, skyboxFileName, StringComparison.OrdinalIgnoreCase) ? playerFixturePath : null))
        {
            var skyboxRef = new Scene3DAssetRef(skyboxFileName, skyboxMatPathId);
            var skyScene = skySession.TryPrepareSkyboxMaterial(new Scene3DEnvironmentInfo { SkyboxMaterial = skyboxRef }, CancellationToken.None, cache);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(skyScene);
                Assert.Equal(ShaderPreviewGeometry.Skybox, skyScene!.Geometry);
                Assert.True(skyScene.LinearColorSpace);
            }
        }

        // Main AssetsManager must remain untouched by ephemeral disk loads!
        Assert.Empty(mainManager.assetsFileList);

        // 4. In-memory Cubemap (ClassIDType.Cubemap) via ClassIDType.UnknownType + LightProbes via TryLoadLightProbes
        var inMemSf = CreateInMemorySerializedFile("inmem_env.assets");
        var cubemap = CreateSyntheticCubemap(inMemSf, pathId: 9001L, "env_cube", size: 4, TextureFormat.RGBA32);
        var lightProbes = CreateSyntheticLightProbes(inMemSf, pathId: 9002L);
        inMemSf.AddObject(cubemap);
        inMemSf.AddObject(lightProbes);

        using var memMain = new AssetsManager { LazyLoading = true };
        memMain.assetsFileList.Add(inMemSf);
        using var memSession = new Scene3DShaderAssetSession(memMain, static _ => null);

        var cubeTex = memSession.TryPrepareTexture(
            new Scene3DAssetRef("inmem_env.assets", 9001L),
            linearColorSpace: true,
            CancellationToken.None,
            out var cubeFormat);
        Assert.NotNull(cubeTex);
        Assert.Equal(ShaderPreviewTextureDimension.Cube, cubeTex!.Dimension);
        Assert.Equal(6, cubeTex.ArraySize);
        Assert.Equal(TextureFormat.RGBA32, cubeFormat);

        var loadedProbes = memSession.TryLoadLightProbes(new Scene3DAssetRef("inmem_env.assets", 9002L), CancellationToken.None);
        Assert.NotNull(loadedProbes);
        Assert.Equal(2, loadedProbes!.m_Positions.Length);
        Assert.Equal(2, loadedProbes.m_BakedCoefficients.Length);
    }

    // -------------------------------------------------------------------------
    // 5. ShaderLab Defaults, Cutout Variant Scoring, Built-in Policies, Fixed-Function Fog, Texture2DArray, URP Pass Rules
    // -------------------------------------------------------------------------

    [Fact]
    public void ShaderLabDeclaredTextureDefaults_HandleMaskLinearGreyBlueNormalSkyboxAndUnknownWithoutThrowing()
    {
        var mask2d = ShaderPreviewService.CreateDeclaredTexture("_MaskTex", "mask", ShaderPreviewTextureDimension.Texture2D);
        Assert.Equal([128, 128, 128, 255], mask2d.Pixels);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, mask2d.Dimension);

        var linearGrey = ShaderPreviewService.CreateDeclaredTexture("_RoughTex", " linearGrey ", ShaderPreviewTextureDimension.Texture2D);
        Assert.Equal([128, 128, 128, 255], linearGrey.Pixels);
        Assert.False(linearGrey.Srgb);

        var linearGray = ShaderPreviewService.CreateDeclaredTexture("_LinearGray", "LinearGray", ShaderPreviewTextureDimension.Texture2D);
        Assert.Equal([128, 128, 128, 255], linearGray.Pixels);

        var blue = ShaderPreviewService.CreateDeclaredTexture("_BlueTex", "BLUE", ShaderPreviewTextureDimension.Texture2D);
        Assert.Equal([0, 0, 255, 255], blue.Pixels);

        var normal = ShaderPreviewService.CreateDeclaredTexture("_NormalTex", "Normal", ShaderPreviewTextureDimension.Texture2D);
        Assert.Equal([128, 128, 255, 255], normal.Pixels);

        var skyboxCube = ShaderPreviewService.CreateDeclaredTexture("_Env", " _Skybox ", ShaderPreviewTextureDimension.Cube, linearColorSpace: true);
        Assert.Equal(ShaderPreviewTextureDimension.Cube, skyboxCube.Dimension);
        Assert.Equal(6, skyboxCube.ArraySize);
        Assert.True(skyboxCube.Width >= 16);

        // Unrecognized default name consults pipeline provider first, then falls back cleanly to Unity's official neutral default.
        var providerResolved = ShaderPreviewService.CreateDeclaredTexture(
            "_BumpMap", "custom_unrecognized_default", ShaderPreviewTextureDimension.Texture2D,
            linearColorSpace: true, UrpRenderPipelineProvider.Instance);
        Assert.Equal([128, 128, 255, 255], providerResolved.Pixels[..4]);

        var unknown2d = ShaderPreviewService.CreateDeclaredTexture("_CustomTex", "my_custom_default", ShaderPreviewTextureDimension.Texture2D);
        Assert.Equal([128, 128, 128, 255], unknown2d.Pixels);

        var unknown3d = ShaderPreviewService.CreateDeclaredTexture("_VolTex", "my_custom_default", ShaderPreviewTextureDimension.Texture3D);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, unknown3d.Dimension);
        Assert.Equal([128, 128, 128, 255], unknown3d.Pixels);

        var unknownArray = ShaderPreviewService.CreateDeclaredTexture("_ArrTex", "mask", ShaderPreviewTextureDimension.Texture2DArray);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, unknownArray.Dimension);
        Assert.True(unknownArray.ArraySize >= 2);
        Assert.Equal([128, 128, 128, 255], unknownArray.Pixels[..4]);

        var unknownCube = ShaderPreviewService.CreateDeclaredTexture("_CustomCube", "my_custom_cube", ShaderPreviewTextureDimension.Cube);
        Assert.Equal(ShaderPreviewTextureDimension.Cube, unknownCube.Dimension);
        Assert.Equal(6, unknownCube.ArraySize);
        Assert.Equal([0, 0, 0, 255], unknownCube.Pixels[..4]);

        // End-to-end PrepareFromReader with Built-in shader declaring 'mask', 'linearGrey', and an unknown custom default.
        var emptyVs = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var ps = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [
                new ShaderPreviewTextureBinding("_MaskMap", 0, 0, ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("_LinearTex", 1, 1, ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("_CustomSlot", 2, 2, ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("_LayerArray", 3, 3, ShaderPreviewTextureDimension.Texture2DArray)
            ]);
        var passDef = new SyntheticPassDef("FORWARD", "ForwardBase", new ShaderPreviewState(),
            [(["DIRECTIONAL"], emptyVs)], [(["DIRECTIONAL"], ps)]);
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [passDef]);
        var reader = new SyntheticShaderPreviewReader(
            "Custom/MultiDefaultBuiltIn",
            [sub],
            textureDefaults: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["_MaskMap"] = "mask",
                ["_LinearTex"] = "linearGrey",
                ["_CustomSlot"] = "custom_nonstandard_tag",
                ["_LayerArray"] = "mask"
            });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal([128, 128, 128, 255], scene.Textures["_MaskMap"].Pixels[..4]);
        Assert.Equal([128, 128, 128, 255], scene.Textures["_LinearTex"].Pixels[..4]);
        Assert.Equal([128, 128, 128, 255], scene.Textures["_CustomSlot"].Pixels[..4]);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, scene.Textures["_LayerArray"].Dimension);
    }

    [Fact]
    public void FoliageVariantScoring_PreservesCutoutWithInstancingOrApv_WhileRejectingDotsAndProceduralInstancing()
    {
        var wantedCutout = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON" };
        var opaque = new HashSet<string>(StringComparer.Ordinal);
        var cutoutClean = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON" };
        var cutoutInstanced = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "INSTANCING_ON" };
        var cutoutApvL1 = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "PROBE_VOLUMES_L1" };
        var cutoutApvL2 = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "PROBE_VOLUMES_L2" };
        var cutoutDots = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "DOTS_INSTANCING_ON" };
        var cutoutProcedural = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "PROCEDURAL_INSTANCING_ON" };

        // ScoreUniversalVariant (lower is better): clean < instanced/APV < opaque < DOTS/procedural.
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(cutoutClean, wantedCutout) < ShaderPreviewService.ScoreUniversalVariant(cutoutInstanced, wantedCutout));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(cutoutInstanced, wantedCutout) < ShaderPreviewService.ScoreUniversalVariant(opaque, wantedCutout));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(cutoutApvL1, wantedCutout) < ShaderPreviewService.ScoreUniversalVariant(opaque, wantedCutout));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(cutoutApvL2, wantedCutout) < ShaderPreviewService.ScoreUniversalVariant(opaque, wantedCutout));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(opaque, wantedCutout) < ShaderPreviewService.ScoreUniversalVariant(cutoutDots, wantedCutout));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(opaque, wantedCutout) < ShaderPreviewService.ScoreUniversalVariant(cutoutProcedural, wantedCutout));

        // RenderPipelineKeywordMatcher.ScoreVariant (higher is better): clean > instanced/APV > opaque > DOTS/procedural.
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(cutoutClean, wantedCutout) > RenderPipelineKeywordMatcher.ScoreVariant(cutoutInstanced, wantedCutout));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(cutoutInstanced, wantedCutout) > RenderPipelineKeywordMatcher.ScoreVariant(opaque, wantedCutout));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(cutoutApvL1, wantedCutout) > RenderPipelineKeywordMatcher.ScoreVariant(opaque, wantedCutout));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(cutoutApvL2, wantedCutout) > RenderPipelineKeywordMatcher.ScoreVariant(opaque, wantedCutout));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(opaque, wantedCutout) > RenderPipelineKeywordMatcher.ScoreVariant(cutoutDots, wantedCutout));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(opaque, wantedCutout) > RenderPipelineKeywordMatcher.ScoreVariant(cutoutProcedural, wantedCutout));

        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);

        // 1. Unity 6 foliage shader shipping ONLY opaque [] and cutout+INSTANCING_ON -> selects cutout+INSTANCING_ON.
        var instancedFoliagePass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyStage), (["INSTANCING_ON"], emptyStage)],
            [([], emptyStage), (["_ALPHATEST_ON", "INSTANCING_ON"], emptyStage)]);
        var instancedReader = new SyntheticShaderPreviewReader("URP/TreeLeaves",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [instancedFoliagePass])]);
        var chosenInstanced = ShaderPreviewService.ChooseUniversalKeywords(instancedReader, instancedFoliagePass, wantedCutout);
        Assert.Contains("_ALPHATEST_ON", chosenInstanced);
        Assert.Contains("INSTANCING_ON", chosenInstanced);

        // 2. When non-instanced _ALPHATEST_ON is also present, prefer non-instanced over instanced.
        var bothFoliagePass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyStage), (["INSTANCING_ON"], emptyStage)],
            [([], emptyStage), (["_ALPHATEST_ON"], emptyStage), (["_ALPHATEST_ON", "INSTANCING_ON"], emptyStage)]);
        var bothReader = new SyntheticShaderPreviewReader("URP/TreeLeaves",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [bothFoliagePass])]);
        var chosenClean = ShaderPreviewService.ChooseUniversalKeywords(bothReader, bothFoliagePass, wantedCutout);
        Assert.Contains("_ALPHATEST_ON", chosenClean);
        Assert.DoesNotContain("INSTANCING_ON", chosenClean);

        // 3. Foliage shader shipping ONLY opaque [] and cutout+PROBE_VOLUMES_L1 -> selects cutout+PROBE_VOLUMES_L1.
        var apvFoliagePass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyStage), (["PROBE_VOLUMES_L1"], emptyStage)],
            [([], emptyStage), (["_ALPHATEST_ON", "PROBE_VOLUMES_L1"], emptyStage)]);
        var apvReader = new SyntheticShaderPreviewReader("URP/TreeLeavesApv",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [apvFoliagePass])]);
        var chosenApv = ShaderPreviewService.ChooseUniversalKeywords(apvReader, apvFoliagePass, wantedCutout);
        Assert.Contains("_ALPHATEST_ON", chosenApv);
        Assert.Contains("PROBE_VOLUMES_L1", chosenApv);

        // 4. Shader shipping ONLY opaque [] and cutout+DOTS_INSTANCING_ON -> avoids genuinely unsupported DOTS!
        var dotsPass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyStage), (["DOTS_INSTANCING_ON"], emptyStage)],
            [([], emptyStage), (["_ALPHATEST_ON", "DOTS_INSTANCING_ON"], emptyStage)]);
        var dotsReader = new SyntheticShaderPreviewReader("URP/DotsOnlyCutout",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [dotsPass])]);
        var chosenDots = ShaderPreviewService.ChooseUniversalKeywords(dotsReader, dotsPass, wantedCutout);
        Assert.DoesNotContain("DOTS_INSTANCING_ON", chosenDots);

        // 5. Multi-candidate retry in PrepareUniversalPassBestMatch skips scene-incompatible top candidate.
        var retrySub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [bothFoliagePass]);
        var retried = ShaderPreviewService.PrepareUniversalPassBestMatch(
            bothReader,
            retrySub,
            bothFoliagePass,
            wantedCutout,
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            isPassCompatible: pass => pass.Keywords.Contains("INSTANCING_ON"));
        Assert.Contains("_ALPHATEST_ON", retried.Keywords);
        Assert.Contains("INSTANCING_ON", retried.Keywords);
    }

    [Fact]
    public void BuiltInScene3DKeywords_NeverCombineLightmapAndVertexLight_AndFallbackToMinimalKeywordsOnFailure()
    {
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var geomStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);

        // Unity Built-in multi_compile_fwdbase never compiles LIGHTMAP_ON + VERTEXLIGHT_ON together.
        var fwdbasePass = new SyntheticPassDef(
            "FORWARD",
            "ForwardBase",
            new ShaderPreviewState(),
            VertexVariants:
            [
                (["DIRECTIONAL"], emptyStage),
                (["DIRECTIONAL", "VERTEXLIGHT_ON"], emptyStage),
                (["DIRECTIONAL", "LIGHTMAP_ON"], emptyStage)
            ],
            PixelVariants:
            [
                (["DIRECTIONAL"], emptyStage),
                (["DIRECTIONAL", "LIGHTMAP_ON"], emptyStage)
            ]);
        var biSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [fwdbasePass]);
        var biReader = new SyntheticShaderPreviewReader("Standard", [biSub]);

        var lmScene = ShaderPreviewService.PrepareFromReader(
            biReader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: true, EnableLightmap: true));
        var lmDraw = Assert.Single(lmScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("LIGHTMAP_ON", lmDraw.Pass.Keywords);
        Assert.DoesNotContain("VERTEXLIGHT_ON", lmDraw.Pass.Keywords);

        var dynamicScene = ShaderPreviewService.PrepareFromReader(
            biReader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: true, EnableLightmap: false));
        var dynDraw = Assert.Single(dynamicScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Contains("VERTEXLIGHT_ON", dynDraw.Pass.Keywords);
        Assert.DoesNotContain("LIGHTMAP_ON", dynDraw.Pass.Keywords);

        // Graceful fallback retry: feature-rich Scene 3D variant produces an unpaired Hull stage (incompatible),
        // minimal Scene 3D retry cleanly picks the compatible base variant without throwing.
        var fallbackPass = new SyntheticPassDef(
            "FORWARD",
            "ForwardBase",
            new ShaderPreviewState(),
            VertexVariants:
            [
                (["DIRECTIONAL"], emptyStage),
                (["DIRECTIONAL", "SHADOWS_SCREEN"], emptyStage)
            ],
            PixelVariants:
            [
                (["DIRECTIONAL"], emptyStage),
                (["DIRECTIONAL", "SHADOWS_SCREEN"], emptyStage)
            ]);
        var fallbackSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [fallbackPass]);
        var unpairedHullOnShadowReader = new SyntheticShaderPreviewReader(
            "Custom/UnpairedHullOnShadow",
            [fallbackSub],
            attachHullWhen: kws => kws.Contains("SHADOWS_SCREEN") ? geomStage : null);

        var recovered = ShaderPreviewService.PrepareFromReader(
            unpairedHullOnShadowReader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true));
        var recoveredDraw = Assert.Single(recovered.Operations.OfType<ShaderPreviewDraw>());
        Assert.Null(recoveredDraw.Pass.Hull);
        Assert.DoesNotContain("SHADOWS_SCREEN", recoveredDraw.Pass.Keywords);

        // Custom isPassCompatible predicate passed to PrepareFromReader steers candidate selection cleanly.
        var geomOnShadowReader = new SyntheticShaderPreviewReader(
            "Custom/GeomOnShadow",
            [fallbackSub],
            attachGeometryWhen: kws => kws.Contains("SHADOWS_SCREEN") ? geomStage : null);
        var predicateFiltered = ShaderPreviewService.PrepareFromReader(
            geomOnShadowReader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: true, EnableAdditionalLights: true),
            isPassCompatible: pass => pass.Geometry == null);
        var predicateDraw = Assert.Single(predicateFiltered.Operations.OfType<ShaderPreviewDraw>());
        Assert.Null(predicateDraw.Pass.Geometry);
        Assert.DoesNotContain("SHADOWS_SCREEN", predicateDraw.Pass.Keywords);

        // URP _ADDITIONAL_LIGHTS_VERTEX fallback when per-pixel additional lights & Forward+ are stripped.
        var vertexAddPass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], emptyStage), (["_ADDITIONAL_LIGHTS_VERTEX"], emptyStage)],
            [([], emptyStage), (["_ADDITIONAL_LIGHTS_VERTEX"], emptyStage)]);
        var vertexAddReader = new SyntheticShaderPreviewReader("URP/SimpleLit",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [vertexAddPass])]);
        var vertexAddScene = ShaderPreviewService.PrepareFromReader(
            vertexAddReader,
            sceneCameraTextures: true,
            sceneOptions: new Scene3DShaderPrepareOptions(EnableShadows: false, EnableAdditionalLights: true));
        Assert.Contains("_ADDITIONAL_LIGHTS_VERTEX", Assert.Single(vertexAddScene.Operations.OfType<ShaderPreviewDraw>()).Pass.Keywords);
    }

    [Fact]
    public void FixedFunctionFog_DuplicateTexEnvs_ClampedSamplerSettings_BuiltInFoliageGlobals_AndRectangularBindConstants()
    {
        // 1. Fixed-function Fog { Mode Linear / Exp / Exp2 } parses without throwing NotSupportedException.
        var stateType = typeof(ShaderPreviewReader).Assembly.GetType("AssetStudio.SerializedShaderPreviewState", throwOnError: true)!;
        var readMethod = stateType.GetMethod("Read", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        var fogMethod = stateType.GetMethod("TryReadFixedFunctionFog", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        foreach (var fogMode in new[] { FogMode.Linear, FogMode.Exp, FogMode.Exp2 })
        {
            var shaderState = CreateSerializedShaderState(fogMode);
            var parsed = (ShaderPreviewState)readMethod.Invoke(null, [shaderState, new Dictionary<string, NVector4>(StringComparer.Ordinal)])!;
            Assert.Equal(ShaderPreviewCull.Back, parsed.Cull);
            Assert.True(parsed.ZWrite);

            object?[] fogArgs = [shaderState, new Dictionary<string, NVector4>(StringComparer.Ordinal), null, null, null, null, null];
            bool hasFog = (bool)fogMethod.Invoke(null, fogArgs)!;
            Assert.True(hasFog);
            Assert.Equal(fogMode, (FogMode)fogArgs[2]!);
            Assert.Equal(10f, (float)fogArgs[3]!);
            Assert.Equal(200f, (float)fogArgs[4]!);
            Assert.Equal(0.02f, (float)fogArgs[5]!);
        }

        // 2. Duplicate m_TexEnvs keys on a Material must overwrite cleanly instead of throwing ArgumentException.
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var dupPass = new SyntheticPassDef("FORWARD", "ForwardBase", new ShaderPreviewState(),
            [(["DIRECTIONAL"], emptyStage)], [(["DIRECTIONAL"], emptyStage)]);
        var dupSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [dupPass]);
        var dupReader = new SyntheticShaderPreviewReader("Standard", [dupSub]);
        var dupMat = CreateSyntheticMaterial([]);
        dupMat.m_SavedProperties.m_TexEnvs =
        [
            new KeyValuePair<string, UnityTexEnv>("_MainTex", new UnityTexEnv(new PPtr<Texture>(0, 0L, null!), new Vector2(2f, 2f), new Vector2(0.1f, 0.2f))),
            new KeyValuePair<string, UnityTexEnv>("_MainTex", new UnityTexEnv(new PPtr<Texture>(0, 0L, null!), new Vector2(4f, 5f), new Vector2(0.3f, 0.4f)))
        ];
        var dupScene = ShaderPreviewService.PrepareFromReader(dupReader, material: dupMat);
        Assert.Equal(new NVector4(4f, 5f, 0.3f, 0.4f), dupScene.Values["_MainTex_ST"]);

        // 3. Out-of-range FilterMode/WrapMode/Aniso and non-finite MipBias clamp cleanly instead of throwing.
        var badSettingsTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        badSettingsTex.m_Name = "ClampedSamplerTex";
        badSettingsTex.m_Width = 2;
        badSettingsTex.m_Height = 2;
        badSettingsTex.m_MipCount = 1;
        badSettingsTex.m_ImageCount = 1;
        badSettingsTex.m_TextureDimension = 2;
        badSettingsTex.m_TextureFormat = TextureFormat.RGBA32;
        badSettingsTex.m_ColorSpace = 1;
        badSettingsTex.version = [6000, 3, 0];
        badSettingsTex.platform = BuildTarget.StandaloneWindows64;
        var wildSettings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        wildSettings.m_FilterMode = 99;
        wildSettings.m_WrapMode = -4;
        wildSettings.m_Aniso = 64;
        wildSettings.m_MipBias = float.NaN;
        badSettingsTex.m_TextureSettings = wildSettings;
        badSettingsTex.image_data = new ResourceReader(new byte[2 * 2 * 4]);

        var clamped = ShaderPreviewService.ReadTextureUncached(badSettingsTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(2, clamped.Filter);
        Assert.Equal(0, clamped.Wrap);
        Assert.Equal(16, clamped.Anisotropy);
        Assert.Equal(0f, clamped.MipBias);

        // 4. Built-in SpeedTree/Tree/Wind/Billboard globals & rectangular (width, height) BindConstantsInto overload.
        var light = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
        var builtInPass = new LegacyShaderPreviewPass("Nature/SpeedTree8", "FORWARD", "ForwardBase", [], new ShaderPreviewState(), emptyStage, emptyStage);
        var builtInScene = CreateScene(RenderPipelineKind.BuiltIn, BuiltInRenderPipelineProvider.Instance, light, builtInPass);
        var foliageBuf = new ShaderPreviewBuffer("FoliageGlobals", 0, 272,
        [
            new ShaderPreviewParameter("_ScreenParams", 0, 1, 4, false, 1, 0),
            new ShaderPreviewParameter("_ST_WindVector", 0, 1, 4, false, 1, 16),
            new ShaderPreviewParameter("_ST_WindBranchAnchor", 0, 1, 4, false, 1, 32),
            new ShaderPreviewParameter("_ST_WindLeaf1Ripple", 0, 1, 4, false, 1, 48),
            new ShaderPreviewParameter("_TreeInstanceColor", 0, 1, 4, false, 1, 64),
            new ShaderPreviewParameter("unity_BillboardNormal", 0, 1, 4, false, 1, 80),
            new ShaderPreviewParameter("unity_BillboardInfo", 0, 1, 4, false, 1, 96),
            new ShaderPreviewParameter("unity_BillboardImageTexCoords", 0, 1, 4, false, 2, 112),
            new ShaderPreviewParameter("unity_BillboardToWorld", 0, 4, 4, true, 1, 144),
            new ShaderPreviewParameter("_HalfOverCutoff", 0, 1, 4, false, 1, 208)
        ]);
        var dest = new byte[272];
        ShaderPreviewService.BindConstantsInto(
            dest, builtInScene, (ShaderPreviewDraw)builtInScene.Operations[0], foliageBuf,
            NMatrix.Identity, NMatrix.Identity, NVector3.Zero, width: 640, height: 360,
            new HashSet<string>(), time: 1.5f, deltaTime: 0f, null, null, null, null, null);
        Assert.Equal(new NVector4(640f, 360f, 1f + 1f / 640f, 1f + 1f / 360f), MemoryMarshal.Read<NVector4>(dest.AsSpan(0, 16)));
        Assert.Equal(new NVector4(1f, 0f, 0f, 0f), MemoryMarshal.Read<NVector4>(dest.AsSpan(16, 16)));
        Assert.Equal(new NVector4(0f, 1f, 0f, 1f), MemoryMarshal.Read<NVector4>(dest.AsSpan(32, 16)));
        Assert.Equal(NVector4.Zero, MemoryMarshal.Read<NVector4>(dest.AsSpan(48, 16)));
        Assert.Equal(NVector4.One, MemoryMarshal.Read<NVector4>(dest.AsSpan(64, 16)));
        Assert.Equal(new NVector4(0f, 0f, 1f, 0f), MemoryMarshal.Read<NVector4>(dest.AsSpan(80, 16)));
        Assert.Equal(new NVector4(1f, 1f, 1f, 0f), MemoryMarshal.Read<NVector4>(dest.AsSpan(96, 16)));
        Assert.Equal(new NVector4(0f, 0f, 1f, 1f), MemoryMarshal.Read<NVector4>(dest.AsSpan(112, 16)));
        Assert.Equal(new NVector4(0f, 0f, 1f, 1f), MemoryMarshal.Read<NVector4>(dest.AsSpan(128, 16)));
        Assert.Equal(NMatrix.Identity, MemoryMarshal.Read<NMatrix>(dest.AsSpan(144, 64)));
        Assert.Equal(1f, MemoryMarshal.Read<NVector4>(dest.AsSpan(208, 16)).X, 4);

        // URP rectangular (width, height) resolves distinct _ScaledScreenParams and _ScreenSize.
        var urpPass = new LegacyShaderPreviewPass("URP/Lit", "ForwardLit", "UniversalForward", [], new ShaderPreviewState(), emptyStage, emptyStage);
        var urpScene = CreateScene(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light, urpPass);
        var screenBuf = new ShaderPreviewBuffer("ScreenBuf", 0, 32,
        [
            new ShaderPreviewParameter("_ScaledScreenParams", 0, 1, 4, false, 1, 0),
            new ShaderPreviewParameter("_ScreenSize", 0, 1, 4, false, 1, 16)
        ]);
        var urpPacked = ShaderPreviewService.BindConstants(
            urpScene, (ShaderPreviewDraw)urpScene.Operations[0], screenBuf,
            NMatrix.Identity, NMatrix.Identity, NVector3.Zero, width: 1280, height: 720,
            new HashSet<string>(), 0f, 0f, null, null, null, null, null);
        Assert.Equal(new NVector4(1280f, 720f, 1f + 1f / 1280f, 1f + 1f / 720f), MemoryMarshal.Read<NVector4>(urpPacked.AsSpan(0, 16)));
        Assert.Equal(new NVector4(1280f, 720f, 1f / 1280f, 1f / 720f), MemoryMarshal.Read<NVector4>(urpPacked.AsSpan(16, 16)));

        // 5. Unreadable secondary texture on Built-in material falls back cleanly without aborting the material.
        var inMemSf = CreateInMemorySerializedFile("broken_secondary.assets");
        var brokenSecondary = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        brokenSecondary.assetsFile = inMemSf;
        brokenSecondary.m_PathID = 5555L;
        brokenSecondary.type = ClassIDType.Texture2D;
        brokenSecondary.m_Name = "CorruptBump";
        brokenSecondary.m_Width = 0; // invalid -> triggers InvalidDataException on read
        brokenSecondary.m_Height = 0;
        brokenSecondary.m_MipCount = 1;
        brokenSecondary.image_data = new ResourceReader(Array.Empty<byte>());
        inMemSf.AddObject(brokenSecondary);

        var bumpPs = new ShaderPreviewStage("DXBC"u8.ToArray(), [],
            [new ShaderPreviewTextureBinding("_BumpMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var bumpPass = new SyntheticPassDef("FORWARD", "ForwardBase", new ShaderPreviewState(),
            [(["DIRECTIONAL"], emptyStage)], [(["DIRECTIONAL"], bumpPs)]);
        var bumpReader = new SyntheticShaderPreviewReader(
            "Standard",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [bumpPass])],
            textureDefaults: new Dictionary<string, string>(StringComparer.Ordinal) { ["_BumpMap"] = "bump" });
        var brokenMat = CreateSyntheticMaterial([]);
        brokenMat.assetsFile = inMemSf;
        var brokenPtr = new PPtr<Texture>(0, 5555L, inMemSf);
        brokenMat.m_SavedProperties.m_TexEnvs =
            [new KeyValuePair<string, UnityTexEnv>("_BumpMap", new UnityTexEnv(brokenPtr, new Vector2(1f, 1f), new Vector2(0f, 0f)))];

        var recoveredTexScene = ShaderPreviewService.PrepareFromReader(bumpReader, material: brokenMat);
        Assert.Equal([128, 128, 255, 255], recoveredTexScene.Textures["_BumpMap"].Pixels[..4]);

        var error = Assert.Throws<Scene3DMaterialTextureException>(() =>
            ShaderPreviewService.PrepareFromReader(bumpReader, material: brokenMat, sceneCameraTextures: true));
        Assert.Contains("_BumpMap", error.Message);
        Assert.Contains("5555", error.Message);
    }

    [Fact]
    public void Texture2DArray_ReadTextureUncached_ExtractsSyntheticMultiSliceAndRealUnity6FixtureArrays()
    {
        // 1. Direct GPU upload path: 4x4, 2 slices, 2 mips (4x4 + 2x2 = 20 RGBA pixels per slice = 80B/slice -> 160B total).
        var rawRgba = new byte[2 * (16 + 4) * 4];
        for (int i = 0; i < 80; i += 4)
        {
            rawRgba[i + 0] = 200; rawRgba[i + 1] = 40; rawRgba[i + 2] = 20; rawRgba[i + 3] = 255;
        }
        for (int i = 80; i < 160; i += 4)
        {
            rawRgba[i + 0] = 20; rawRgba[i + 1] = 220; rawRgba[i + 2] = 60; rawRgba[i + 3] = 255;
        }

        var directArray = CreateSyntheticTexture2DArray("SplatArray", 4, 4, depth: 2, mipCount: 2, TextureFormat.RGBA32, graphicsFormat: 4, colorSpace: 1, rawRgba);
        ShaderPreviewService.ValidateTextureDimension(directArray, ShaderPreviewTextureDimension.Texture2DArray);
        var previewDirect = ShaderPreviewService.ReadTextureUncached(directArray, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true, "splat_key");
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, previewDirect.Dimension);
        Assert.Equal(4, previewDirect.Width);
        Assert.Equal(4, previewDirect.Height);
        Assert.Equal(2, previewDirect.ArraySize);
        Assert.Equal(2, previewDirect.MipCount);
        Assert.Equal(PreviewTextureFormat.Rgba8Unorm, previewDirect.Format);
        Assert.True(previewDirect.Srgb);
        Assert.Equal(rawRgba, previewDirect.Pixels);
        Assert.Equal("splat_key", previewDirect.AssetCacheKey);

        // 2. Fallback CPU decode path (BGR24 -> RGBA8 per slice) + GraphicsFormat fallback resolution.
        byte[] bgrSlices =
        [
            // Slice 0 (2x2 BGR24): B=10, G=20, R=240
            10, 20, 240, 10, 20, 240, 10, 20, 240, 10, 20, 240,
            // Slice 1 (2x2 BGR24): B=230, G=150, R=30
            230, 150, 30, 230, 150, 30, 230, 150, 30, 230, 150, 30
        ];
        var bgrArray = CreateSyntheticTexture2DArray("BgrArray", 2, 2, depth: 2, mipCount: 1, TextureFormat.BGR24, graphicsFormat: 0, colorSpace: 1, bgrSlices);
        var previewBgr = ShaderPreviewService.ReadTextureUncached(bgrArray, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true, null);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, previewBgr.Dimension);
        Assert.Equal(2, previewBgr.ArraySize);
        Assert.Equal(PreviewTextureFormat.Rgba8Unorm, previewBgr.Format);
        Assert.Equal([240, 20, 10, 255], previewBgr.Pixels[..4]);
        Assert.Equal([30, 150, 230, 255], previewBgr.Pixels[16..20]);

        // 3. Real Unity 6 fixture Texture2DArray readback.
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(Fixture60003RelativePath));
        var arrayHandle = manager.ProjectIndex.GetHandles().First(static h => h.Type == ClassIDType.Texture2DArray);
        var fixtureArray = Assert.IsType<Texture2DArray>(manager.ResolveHandle(arrayHandle));

        ShaderPreviewService.ValidateTextureDimension(fixtureArray, ShaderPreviewTextureDimension.Texture2DArray);
        var fixturePreview = ShaderPreviewService.ReadTextureUncached(fixtureArray, ShaderPreviewTextureDimension.Texture2DArray, linearColorSpace: true, null);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, fixturePreview.Dimension);
        Assert.Equal(fixtureArray.m_Width, fixturePreview.Width);
        Assert.Equal(fixtureArray.m_Height, fixturePreview.Height);
        Assert.Equal(fixtureArray.m_Depth, fixturePreview.ArraySize);
        Assert.True(fixturePreview.Pixels.Length >= fixturePreview.Width * fixturePreview.Height * fixturePreview.ArraySize);
    }

    [Fact]
    public void UrpColorPassSelection_AvoidsSrpDefaultUnlitDoubleDraw_KeepsDecalsNonBlocking_AndProvidesApvAndProbeGlobals()
    {
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var forwardPass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var plainUnlitPass = new SyntheticPassDef("UnlitFallback", "SRPDefaultUnlit", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var outlineUnlitPass = new SyntheticPassDef("Outline", "SRPDefaultUnlit", new ShaderPreviewState { Cull = ShaderPreviewCull.Front }, [([], emptyStage)], [([], emptyStage)]);
        var decalPass = new SyntheticPassDef("DBuffer", "UniversalDecalDBufferProjector", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var decalEmissivePass = new SyntheticPassDef("DecalForward", "DecalMeshForwardEmissive", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);

        // 1. UniversalForward + plain SRPDefaultUnlit + UniversalDecal* -> only UniversalForward (no double-draw, decal non-blocking).
        var sub1 = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [forwardPass, plainUnlitPass, decalPass]);
        var reader1 = new SyntheticShaderPreviewReader("URP/MultiPass", [sub1]);
        var scene1 = ShaderPreviewService.PrepareFromReader(reader1);
        var singleDraw = Assert.Single(scene1.Operations.OfType<ShaderPreviewDraw>());
        Assert.Equal("UniversalForward", singleDraw.Pass.LightMode);

        // 2. UniversalForward + explicit Outline SRPDefaultUnlit -> keeps both passes.
        var sub2 = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [forwardPass, outlineUnlitPass]);
        var reader2 = new SyntheticShaderPreviewReader("URP/ToonWithOutline", [sub2]);
        var scene2 = ShaderPreviewService.PrepareFromReader(reader2);
        Assert.Equal(2, scene2.Operations.OfType<ShaderPreviewDraw>().Count());

        // 3. Decal-only shader remains non-blocking and selects preferred decal pass.
        var sub3 = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [decalPass, decalEmissivePass]);
        var reader3 = new SyntheticShaderPreviewReader("URP/DecalOnly", [sub3]);
        var scene3 = ShaderPreviewService.PrepareFromReader(reader3);
        Assert.Equal("DecalMeshForwardEmissive", Assert.Single(scene3.Operations.OfType<ShaderPreviewDraw>()).Pass.LightMode);

        // 4. disabledShaderPasses skips disabled color pass cleanly.
        var disabledMat = CreateSyntheticMaterial([], disabledPasses: ["Outline"]);
        var sceneDisabledOutline = ShaderPreviewService.PrepareFromReader(reader2, material: disabledMat);
        Assert.Equal("UniversalForward", Assert.Single(sceneDisabledOutline.Operations.OfType<ShaderPreviewDraw>()).Pass.LightMode);

        // 5. URP_ZBins uppercase alias, REFLECTION_PROBE_ROTATION / urp_ReflProbes_*, _GlossyEnvironmentCubeMap, and neutral APV fallbacks.
        var light = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
        var ctx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("URP_ZBins", 16, 0, ctx, out var zBins));
        Assert.Equal(NVector4.Zero, zBins);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_SpecCube0_Rotation", 1, 0, ctx, out var specRot));
        Assert.Equal(NVector4.UnitW, specRot);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("urp_ReflProbes_Rotation", 8, 0, ctx, out var atlasRot));
        Assert.Equal(NVector4.UnitW, atlasRot);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("urp_ReflProbes_Count", 1, 0, ctx, out var probeCount));
        Assert.Equal(NVector4.Zero, probeCount);

        // APV neutral uniforms, 3D textures, and structured buffers.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_EnableProbeVolumes", 1, 0, ctx, out var apvEnable));
        Assert.Equal(NVector4.Zero, apvEnable);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_PoolDim_CellInMeters", 1, 0, ctx, out var poolDim));
        Assert.Equal(NVector4.One, poolDim);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_Weight_MinLoadedCell", 1, 0, ctx, out var weightMinCell));
        Assert.Equal(0f, weightMinCell.X);

        var ambient = new NVector3(0.05f, 0.06f, 0.07f);
        var apvL0 = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture("_APVResL0_L1Rx", ShaderPreviewTextureDimension.Texture3D, ambient, reversedZ: true);
        var apvL1G = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture("_APVResL1G_L1Ry", ShaderPreviewTextureDimension.Texture3D, ambient, reversedZ: true);
        var apvValidity = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture("_APVResValidity", ShaderPreviewTextureDimension.Texture3D, ambient, reversedZ: true);
        var glossyCube = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture("_GlossyEnvironmentCubeMap", ShaderPreviewTextureDimension.Cube, ambient, reversedZ: true);
        Assert.NotNull(apvL0);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, apvL0!.Dimension);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, apvL0.Format);
        Assert.NotNull(apvL1G);
        Assert.Equal([128, 128, 128, 128], apvL1G!.Pixels);
        Assert.NotNull(apvValidity);
        Assert.Equal([255, 255, 255, 255], apvValidity!.Pixels);
        Assert.NotNull(glossyCube);
        Assert.Equal(ShaderPreviewTextureDimension.Cube, glossyCube!.Dimension);

        var sbs = UrpRenderPipelineProvider.Instance.CreateStructuredBuffers([light], 256);
        Assert.True(sbs.ContainsKey("_APVResCellIndices"));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(sbs["_APVResCellIndices"].Data.AsSpan(0, 4)));
        Assert.True(sbs.ContainsKey("_SkyPrecomputedDirections"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static NVector3 EvalUnityShL2(UnityShaderShVectors sh, NVector3 normal)
    {
        var n4 = new NVector4(normal, 1f);
        var x0 = new NVector3(NVector4.Dot(sh.ShAr, n4), NVector4.Dot(sh.ShAg, n4), NVector4.Dot(sh.ShAb, n4));
        var vB = new NVector4(normal.X * normal.Y, normal.Y * normal.Z, normal.Z * normal.Z, normal.Z * normal.X);
        var x1 = new NVector3(NVector4.Dot(sh.ShBr, vB), NVector4.Dot(sh.ShBg, vB), NVector4.Dot(sh.ShBb, vB));
        float vC = normal.X * normal.X - normal.Y * normal.Y;
        var x2 = new NVector3(sh.ShC.X, sh.ShC.Y, sh.ShC.Z) * vC;
        return x0 + x1 + x2;
    }

    private static void AssertVectorsClose(NVector3 expected, NVector3 actual, float tolerance = 1e-4f)
    {
        Assert.True(MathF.Abs(expected.X - actual.X) <= tolerance, $"X mismatch: expected {expected.X}, actual {actual.X}");
        Assert.True(MathF.Abs(expected.Y - actual.Y) <= tolerance, $"Y mismatch: expected {expected.Y}, actual {actual.Y}");
        Assert.True(MathF.Abs(expected.Z - actual.Z) <= tolerance, $"Z mismatch: expected {expected.Z}, actual {actual.Z}");
    }

    private static PipelineUniformContext CreateUniformContext(
        RenderPipelineKind kind,
        IRenderPipelineProvider? provider,
        ShaderPreviewLight light,
        NMatrix? projection = null)
    {
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var pass = new LegacyShaderPreviewPass("Test/Shader", "Forward", "UniversalForward", [], new ShaderPreviewState(), stage, stage);
        var scene = CreateScene(kind, provider, light, pass);
        return new PipelineUniformContext(
            scene,
            (ShaderPreviewDraw)scene.Operations[0],
            NMatrix.Identity,
            projection ?? NMatrix.Identity,
            new NVector3(0f, 0f, 4f),
            size: 256,
            time: 0f,
            deltaTime: 0f,
            lighting: null,
            motion: null,
            billboardTransform: null);
    }

    private static ShaderPreviewScene CreateScene(
        RenderPipelineKind kind,
        IRenderPipelineProvider? provider,
        ShaderPreviewLight light,
        LegacyShaderPreviewPass pass)
    {
        var draw = new ShaderPreviewDraw(pass, light);
        return new ShaderPreviewScene(
            pass.ShaderName,
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: [draw],
            AmbientLinear: new NVector3(0.045f, 0.05f, 0.06f),
            Lights: [light],
            Values: new Dictionary<string, NVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            UniversalPipeline = kind == RenderPipelineKind.Urp,
            LinearColorSpace = kind != RenderPipelineKind.BuiltIn,
            PipelineKind = kind,
            PipelineProvider = provider
        };
    }

    private static Material CreateSyntheticMaterial(
        string[] validKeywords,
        string[]? invalidKeywords = null,
        string[]? disabledPasses = null)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_Name = "SyntheticMat";
        material.m_ValidKeywords = validKeywords;
        material.m_InvalidKeywords = invalidKeywords ?? [];
        material.disabledShaderPasses = disabledPasses ?? [];
        material.stringTagMap = [];
        material.m_CustomRenderQueue = -1;
        material.m_SavedProperties = new UnityPropertySheet();
        return material;
    }

    private static SerializedFile CreateInMemorySerializedFile(string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Objects = new List<ObjectInfo>();
        return sf;
    }

    private static Cubemap CreateSyntheticCubemap(SerializedFile sf, long pathId, string name, int size, TextureFormat format)
    {
        var pixels = new byte[size * size * 4 * 6];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = 64;
            pixels[i + 1] = 128;
            pixels[i + 2] = 220;
            pixels[i + 3] = 255;
        }

        var settings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        settings.m_FilterMode = 1;
        settings.m_WrapMode = 1;
        settings.m_Aniso = 1;
        settings.m_MipBias = 0f;

        var image = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        image.assetsFile = sf;
        image.m_PathID = pathId;
        image.type = ClassIDType.Cubemap;
        image.m_Name = name;
        image.m_Width = size;
        image.m_Height = size;
        image.m_MipCount = 1;
        image.m_ImageCount = 6;
        image.m_TextureDimension = 4;
        image.m_TextureFormat = format;
        image.m_ColorSpace = 1;
        image.version = [6000, 3, 0];
        image.platform = BuildTarget.StandaloneWindows64;
        image.m_TextureSettings = settings;
        image.image_data = new ResourceReader(pixels);

        var cube = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
        cube.assetsFile = sf;
        cube.m_PathID = pathId;
        cube.type = ClassIDType.Cubemap;
        cube.m_Name = name;
        typeof(Cubemap).GetField("<Image>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(cube, image);
        return cube;
    }

    private static LightProbes CreateSyntheticLightProbes(SerializedFile sf, long pathId)
    {
        var lp = (LightProbes)RuntimeHelpers.GetUninitializedObject(typeof(LightProbes));
        lp.assetsFile = sf;
        lp.m_PathID = pathId;
        lp.type = ClassIDType.LightProbes;
        lp.m_Name = "TestLightProbes";
        lp.m_Positions = [new Vector3(0f, 1f, 0f), new Vector3(5f, 1f, 0f)];
        var coeffs = new float[SphericalHarmonicsL2.CoefficientCount];
        coeffs[0] = 0.5f;
        coeffs[9] = 0.5f;
        coeffs[18] = 0.5f;
        lp.m_BakedCoefficients = [new SphericalHarmonicsL2(coeffs), new SphericalHarmonicsL2(coeffs)];
        lp.m_BakedLightOcclusion = Array.Empty<LightProbeOcclusion>();
        return lp;
    }

    private static SerializedShaderState CreateSerializedShaderState(FogMode fogMode)
    {
        static SerializedShaderFloatValue MakeFloat(float val)
        {
            var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
            fv.val = val;
            fv.name = "<noninit>";
            return fv;
        }

        static SerializedStencilOp MakeStencil()
        {
            var s = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
            s.pass = MakeFloat(0f);
            s.fail = MakeFloat(0f);
            s.zFail = MakeFloat(0f);
            s.comp = MakeFloat(8f);
            return s;
        }

        var rtBlend = new SerializedShaderRTBlendState[8];
        for (int i = 0; i < 8; i++)
        {
            var rt = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
            rt.srcBlend = MakeFloat(1f);
            rt.destBlend = MakeFloat(0f);
            rt.srcBlendAlpha = MakeFloat(1f);
            rt.destBlendAlpha = MakeFloat(0f);
            rt.blendOp = MakeFloat(0f);
            rt.blendOpAlpha = MakeFloat(0f);
            rt.colMask = MakeFloat(15f);
            rtBlend[i] = rt;
        }

        var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        state.m_Name = "FogPass";
        state.rtBlend = rtBlend;
        state.rtSeparateBlend = false;
        state.alphaToMask = MakeFloat(0f);
        state.zClip = MakeFloat(1f);
        state.zTest = MakeFloat(4f);
        state.zWrite = MakeFloat(1f);
        state.culling = MakeFloat(2f);
        state.offsetFactor = MakeFloat(0f);
        state.offsetUnits = MakeFloat(0f);
        state.stencilRef = MakeFloat(0f);
        state.stencilReadMask = MakeFloat(255f);
        state.stencilWriteMask = MakeFloat(255f);
        state.stencilOp = MakeStencil();
        state.stencilOpFront = MakeStencil();
        state.stencilOpBack = MakeStencil();
        state.fogMode = fogMode;
        state.fogStart = MakeFloat(10f);
        state.fogEnd = MakeFloat(200f);
        state.fogDensity = MakeFloat(0.02f);
        return state;
    }

    private static Texture2DArray CreateSyntheticTexture2DArray(
        string name,
        int width,
        int height,
        int depth,
        int mipCount,
        TextureFormat format,
        int graphicsFormat,
        int colorSpace,
        byte[] data)
    {
        var arr = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
        arr.m_Name = name;
        arr.m_Width = width;
        arr.m_Height = height;
        arr.m_Depth = depth;
        arr.m_MipCount = mipCount;
        arr.m_TextureFormat = format;
        arr.m_Format = graphicsFormat;
        arr.m_ColorSpace = colorSpace;
        arr.version = [6000, 3, 0];
        arr.platform = BuildTarget.StandaloneWindows64;
        var settings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        settings.m_FilterMode = 1;
        settings.m_WrapMode = 0;
        settings.m_Aniso = 1;
        settings.m_MipBias = 0f;
        arr.m_TextureSettings = settings;
        arr.image_data = new ResourceReader(data);
        return arr;
    }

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
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, string>? textureDefaults = null,
        Func<IReadOnlyList<string>, ShaderPreviewStage?>? attachGeometryWhen = null,
        Func<IReadOnlyList<string>, ShaderPreviewStage?>? attachHullWhen = null) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NVector4> Values { get; } = new Dictionary<string, NVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } =
            textureDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def)
            {
                return [];
            }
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
            IReadOnlyDictionary<string, NVector4> values)
        {
            if (pass is not SyntheticPassDef def)
            {
                throw new NotSupportedException("Expected SyntheticPassDef.");
            }
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var mergedKeywords = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage)
            {
                Geometry = attachGeometryWhen?.Invoke(mergedKeywords),
                Hull = attachHullWhen?.Invoke(mergedKeywords)
            };
        }
    }
}
