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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using K4os.Compression.LZ4;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class HdrpSceneFeaturesTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static D3D11PreviewDevice CreateD3D11Device() =>
        Assert.IsType<D3D11PreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));

    private static bool IsD3D11Available()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        return true;
    }

    // -------------------------------------------------------------------------
    // 1. HDRP DBuffer Decal Influence & Decal Prepass Occluder Culling
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void HdrpDBufferDecal_InfluenceAndPartialOccluderCulling_MatchesFullPrepassWithZeroDiff(int decalBufferCount)
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: false,
                Decals: true,
                DecalBufferCount: decalBufferCount)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        string decalKeyword = $"DECALS_{decalBufferCount}RT";

        var receiverScene = PrepareHdrpDecalReceivingSurface(
            "Synthetic/HdrpDecalReceiver",
            new NumericsVector4(0.10f, 0.85f, 0.15f, 1.0f),
            decalKeyword,
            sampleFourthTarget: decalBufferCount == 4,
            prepareOptions);
        var occluderScene = PrepareHdrpDecalReceivingSurface(
            "Synthetic/HdrpDecalOccluder",
            new NumericsVector4(0.10f, 0.20f, 0.90f, 1.0f),
            decalKeyword,
            sampleFourthTarget: decalBufferCount == 4,
            prepareOptions);
        var distractorScene = PrepareHdrpDecalReceivingSurface(
            "Synthetic/HdrpDecalDistractor",
            new NumericsVector4(0.70f, 0.70f, 0.10f, 1.0f),
            decalKeyword,
            sampleFourthTarget: decalBufferCount == 4,
            prepareOptions);

        var decalColor = new NumericsVector4(0.95f, 0.05f, 0.05f, 0.0f);
        var fourthTargetMask = new NumericsVector4(0.60f, 1.0f, 0.0f, 1.0f);

        // Stock "HDRP/Decal" with zero bias/offset enables tight NDC + ray-AABB occluder culling.
        var tightCulledDecal = PrepareHdrpDBufferDecal(
            shaderName: "HDRP/Decal",
            decalBufferCount,
            decalColor,
            fourthTargetMask,
            prepareOptions);
        // Non-stock shader name forces _hdrpDecalFullPrepass = true with identical geometry and shading.
        var fullPrepassDecal = PrepareHdrpDBufferDecal(
            shaderName: "Synthetic/FullPrepassDecal",
            decalBufferCount,
            decalColor,
            fourthTargetMask,
            prepareOptions);

        using var countingDevice = new CountingPreviewDevice(CreateD3D11Device());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(countingDevice);
        renderer.AddMaterial(1, receiverScene);
        renderer.AddMaterial(2, occluderScene);
        renderer.AddMaterial(3, distractorScene);
        renderer.AddMaterial(4, tightCulledDecal);
        renderer.AddMaterial(5, fullPrepassDecal);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 3.0f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        // Receiver covers viewport at z=0; partial occluder at z=0.6 blocks the left half of the decal (x in [-1.2, 0]);
        // distractors sit outside the decal NDC rect and behind the receiver so tight culling skips them in the prepass.
        var receiverWorld = NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f);
        var occluderWorld = NumericsMatrix4x4.CreateScale(0.6f, 0.8f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.6f, 0f, 0.6f);
        var sideDistractorWorld = NumericsMatrix4x4.CreateScale(0.3f, 0.3f, 1f) * NumericsMatrix4x4.CreateTranslation(1.7f, 1.5f, 0.5f);
        var behindDistractorWorld = NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0.2f, 0f, -1.2f);
        var decalWorld = NumericsMatrix4x4.CreateScale(0.6f, 0.6f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f);

        Scene3DShaderDraw[] baseOpaques =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: receiverWorld, ViewDepth: 4.0f),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: occluderWorld, ViewDepth: 3.4f),
            new(2, MaterialKey: 3, MeshKey: 1, WorldUnity: sideDistractorWorld, ViewDepth: 3.5f),
            new(3, MaterialKey: 3, MeshKey: 1, WorldUnity: behindDistractorWorld, ViewDepth: 5.2f)
        ];

        countingDevice.ResetCounts();
        var withoutDecal = renderer.Render(baseOpaques, view, projection, eye, width, height, 0f,
            CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);

        Scene3DShaderDraw[] withTightDecal =
        [
            .. baseOpaques,
            new(4, MaterialKey: 4, MeshKey: 1, WorldUnity: decalWorld, ViewDepth: 3.9f)
        ];
        countingDevice.ResetCounts();
        var tightCulledFrame = renderer.Render(withTightDecal, view, projection, eye, width, height, 0f,
            CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        int tightDepthDraws = countingDevice.DepthOnlyDrawCount;

        Scene3DShaderDraw[] withFullPrepassDecal =
        [
            .. baseOpaques,
            new(4, MaterialKey: 5, MeshKey: 1, WorldUnity: decalWorld, ViewDepth: 3.9f)
        ];
        countingDevice.ResetCounts();
        var fullPrepassFrame = renderer.Render(withFullPrepassDecal, view, projection, eye, width, height, 0f,
            CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        int fullDepthDraws = countingDevice.DepthOnlyDrawCount;

        int diffVsFullPrepass = CountDifferingPixels(tightCulledFrame.RgbaPixels, fullPrepassFrame.RgbaPixels);
        _output.WriteLine($"HDRP {decalBufferCount}RT Decal: tightDepthDraws={tightDepthDraws}, fullDepthDraws={fullDepthDraws}, diffVsFullPrepass={diffVsFullPrepass}px");

        // Tight NDC + ray-AABB occluder culling must produce 0px diff vs full depth prepass.
        // Only the partial occluder in front of the decal (z=0.6 between eye z=4 and decal z=0.1) can occlude the decal;
        // the receiver behind the decal (z=0) and both distractors are skipped in the depth prepass.
        Assert.Equal(0, diffVsFullPrepass);
        Assert.Equal(4, fullDepthDraws);
        Assert.Equal(1, tightDepthDraws);

        // Projected exposed decal pixel (right half of decal: x=+0.3, y=0) must visibly turn red vs green without decal.
        var (expX, expY) = ProjectWorldToPixel(new NumericsVector3(0.3f, 0f, 0.1f), view, projection, width, height);
        var noDecalExposed = ReadPixel(withoutDecal.RgbaPixels, width, expX, expY);
        var withDecalExposed = ReadPixel(tightCulledFrame.RgbaPixels, width, expX, expY);
        Assert.True(noDecalExposed.G > 100 && noDecalExposed.G > noDecalExposed.R + 40,
            $"Expected green receiver without decal at ({expX},{expY}), got {noDecalExposed}.");
        Assert.True(withDecalExposed.R > 80 && withDecalExposed.R > withDecalExposed.G + 30,
            $"Expected red projected decal on exposed receiver at ({expX},{expY}), got {withDecalExposed}.");

        // Occluded decal pixel (left half of decal covered by occluder at z=0.6: x=-0.3, y=0) must remain blue and match without-decal.
        var (occX, occY) = ProjectWorldToPixel(new NumericsVector3(-0.3f, 0f, 0.6f), view, projection, width, height);
        var noDecalOccluded = ReadPixel(withoutDecal.RgbaPixels, width, occX, occY);
        var withDecalOccluded = ReadPixel(tightCulledFrame.RgbaPixels, width, occX, occY);
        Assert.True(noDecalOccluded.B > 100 && noDecalOccluded.B > noDecalOccluded.R + 40,
            $"Expected blue occluder at ({occX},{occY}), got {noDecalOccluded}.");
        Assert.Equal(noDecalOccluded, withDecalOccluded);

        // Untouched receiver pixel outside decal bounds (x=+1.2, y=0) must match without-decal identically.
        var (outX, outY) = ProjectWorldToPixel(new NumericsVector3(1.2f, 0f, 0f), view, projection, width, height);
        var noDecalOutside = ReadPixel(withoutDecal.RgbaPixels, width, outX, outY);
        var withDecalOutside = ReadPixel(tightCulledFrame.RgbaPixels, width, outX, outY);
        Assert.True(noDecalOutside.G > 100, $"Expected green untouched receiver at ({outX},{outY}), got {noDecalOutside}.");
        Assert.Equal(noDecalOutside, withDecalOutside);
    }

    [Fact]
    public void HdrpDBufferDecal_FourTargetLayout_WritesAndSamplesFourthTargetIndependently()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 3.0f, 0f, true);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        Scene3DShaderFrame RenderWithTargets(int targetCount, NumericsVector4 rt3Value)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = new Scene3DHdrpFrameSettings(false, true, targetCount)
            };
            var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
            var receiver = PrepareHdrpDecalReceivingSurface(
                "Synthetic/Receiver",
                new NumericsVector4(0.15f, 0.85f, 0.15f, 1f),
                $"DECALS_{targetCount}RT",
                sampleFourthTarget: targetCount == 4,
                prepareOptions);
            var decal = PrepareHdrpDBufferDecal(
                "HDRP/Decal",
                targetCount,
                new NumericsVector4(0.95f, 0.05f, 0.05f, 0f),
                rt3Value,
                prepareOptions);

            using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
            renderer.AddMaterial(1, receiver);
            renderer.AddMaterial(2, decal);
            AddUnitQuadMesh(renderer, meshKey: 1);

            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
            Scene3DShaderDraw[] draws =
            [
                new(0, 1, 1, NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f), 4.0f),
                new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f), 3.9f)
            ];
            return renderer.Render(draws, view, projection, eye, size, size, 0f,
                CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        }

        var frame3Rt = RenderWithTargets(3, NumericsVector4.One);
        var frame4RtAttenuated = RenderWithTargets(4, new NumericsVector4(0.35f, 1f, 0f, 1f));

        var center3 = ReadPixel(frame3Rt.RgbaPixels, size, size / 2, size / 2);
        var center4 = ReadPixel(frame4RtAttenuated.RgbaPixels, size, size / 2, size / 2);
        Assert.True(center3.R > center4.R + 25,
            $"Expected 4RT DBuffer3 attenuation to darken decal center red channel: 3RT={center3}, 4RT={center4}.");

        // Outside the decal, DBuffer3 must clear to 1.0 so untouched receiver pixels stay identical between 3RT and 4RT.
        var corner3 = ReadPixel(frame3Rt.RgbaPixels, size, 4, 4);
        var corner4 = ReadPixel(frame4RtAttenuated.RgbaPixels, size, 4, 4);
        Assert.Equal(corner3, corner4);
    }

    [Theory]
    [InlineData("GBuffer", "DepthOnly", false)]
    [InlineData("GBuffer", "DepthOnly", true)]
    [InlineData("ForwardOnly", "DepthForwardOnly", true)]
    public void HdrpDepthPrepass_WithoutDecals_RendersZTestEqualGeometryCleanly(
        string colorMode, string depthMode, bool decalsEnabled)
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, decalsEnabled, decalsEnabled ? 3 : 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        string decalKw = decalsEnabled ? "DECALS_3RT" : "DECALS_OFF";

        var vertexStage = HdrpDxbc.BuildWorldTransformVsStage();
        byte[] colorPs = colorMode == "GBuffer"
            ? HdrpDxbc.BuildConstantGBufferPs(new NumericsVector4(0.15f, 0.85f, 0.25f, 1f))
            : HdrpDxbc.BuildSolidForwardPs(new NumericsVector4(0.15f, 0.85f, 0.25f, 1f));
        var colorPass = new SyntheticPassDef(colorMode, colorMode,
            [([], vertexStage)],
            [([decalKw], new ShaderPreviewStage(colorPs, [], []))])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Equal,
                ZWrite = false
            }
        };
        var depthPass = new SyntheticPassDef(depthMode, depthMode,
            [([], vertexStage)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            }
        };

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [colorPass, depthPass]);
        var reader = new SyntheticShaderPreviewReader($"Synthetic/HdrpDepthEqual_{colorMode}", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepareOptions);
        Assert.NotNull(scene.HdrpDepthDraw);

        using var countingDevice = new CountingPreviewDevice(CreateD3D11Device());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(countingDevice);
        renderer.AddMaterial(1, scene);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 3.0f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        // Two ZTest=Equal meshes (center + off-center) with ZERO decals present (_hdrpDecals.Count == 0 && _hasHdrpDepthEqual).
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.8f, 0f, 0f), 4f),
            new(1, 1, 1, NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0.8f, 0f, 0f), 4f)
        ];

        countingDevice.ResetCounts();
        var frame = renderer.Render(draws, view, projection, eye, size, size, 0f,
            CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);

        Assert.Equal(2, countingDevice.DepthOnlyDrawCount);

        var (leftX, leftY) = ProjectWorldToPixel(new NumericsVector3(-0.8f, 0f, 0f), view, projection, size, size);
        var (rightX, rightY) = ProjectWorldToPixel(new NumericsVector3(0.8f, 0f, 0f), view, projection, size, size);
        var leftPixel = ReadPixel(frame.RgbaPixels, size, leftX, leftY);
        var rightPixel = ReadPixel(frame.RgbaPixels, size, rightX, rightY);

        Assert.True(leftPixel.G > 90, $"Expected left ZTest=Equal mesh to render green, got {leftPixel}.");
        Assert.True(rightPixel.G > 90, $"Expected right ZTest=Equal mesh to render green, got {rightPixel}.");
    }

    // -------------------------------------------------------------------------
    // 1b. HDRP Real-Time Shadows (Directional CSM + Punctual Spot/Point Atlas) & DecalProjector
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpShadows_DirectionalCsm_CastsShadowsWithTintAndDimmerOnDeferredAndForwardOnly()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        var shadowVolume = new Scene3DHdrpVolume(
            IsGlobal: true,
            Priority: 1f,
            Weight: 1f,
            BlendDistance: 0f,
            Layer: 0,
            ShadowSettings: new Scene3DHdrpShadowSettingsOverride(
                InterCascadeBorders: true,
                MaxShadowDistance: 40f,
                CascadeShadowSplitCount: 2,
                CascadeShadowSplit0: 0.35f,
                CascadeShadowBorder0: 0.1f,
                CascadeShadowBorder1: 0.1f));
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null, [shadowVolume])
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var scPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, ZClip = false }
        };

        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(new NumericsVector4(0.95f, 0.95f, 0.95f, 1f)), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var deferredMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpDeferredShadowReceiver",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", [gbufferPass, scPass])]),
            sceneOptions: prepareOptions);
        Assert.NotNull(deferredMat.ShadowCasterDraw);

        var fwdShadowPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly",
            [([], vs)],
            [([], BuildSyntheticForwardDirectionalShadowPsStage())])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var forwardMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpForwardShadowReceiver",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", [fwdShadowPass, scPass])]),
            sceneOptions: prepareOptions);
        Assert.NotNull(forwardMat.ShadowCasterDraw);

        using var countingDevice = new CountingPreviewDevice(CreateD3D11Device());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(countingDevice);
        renderer.AddMaterial(1, deferredMat);
        renderer.AddMaterial(2, forwardMat);
        AddUnitQuadMesh(renderer, meshKey: 1);
        AddUnitQuadMesh(renderer, meshKey: 2);

        // Camera at (0, 0, +6) looking along -Z toward origin.
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 6f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 60f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);

        // Sun shines along -Z onto the z=0 receiver quads; blue shadow tint proves tint + dimmer work on both deferred and forward.
        var sun = new Scene3DLightInfo(
            "Sun",
            LightType.Directional,
            new NumericsVector3(0f, 0f, -1f),
            NumericsVector3.One,
            Intensity: 3.5f,
            Range: 0f,
            IsEnabled: true,
            ShadowType: 1)
        {
            Hdrp = new Scene3DHdrpLight(
                Radius: 0f,
                FadeDistance: 1000f,
                ApplyRangeAttenuation: false,
                AffectDiffuse: true,
                AffectSpecular: true,
                SpotShape: 0,
                CastsShadows: true,
                ShadowDimmer: 0.9f,
                ShadowTintLinear: new NumericsVector3(0.05f, 0.15f, 0.85f),
                PenumbraTint: false,
                NormalBias: 0.4f,
                SlopeBias: 0.5f,
                ShadowNearPlane: 0.1f,
                ShadowFadeDistance: 10000f,
                ShadowResolution: 512)
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);

        // Left half: Deferred GBuffer receiver; Right half: ForwardOnly receiver.
        // Two ShadowsOnly casters at z=+2.0 cast crisp shadows onto the upper-center of each receiver without covering the camera view.
        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.8f, 2.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.8f, 0f, 0f), ViewDepth: 6f, CastShadows: 0),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.8f, 2.2f, 1f) * NumericsMatrix4x4.CreateTranslation( 1.8f, 0f, 0f), ViewDepth: 6f, CastShadows: 0),
            new(2, MaterialKey: 1, MeshKey: 2, WorldUnity: NumericsMatrix4x4.CreateScale(0.6f, 0.6f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.4f, 0.6f, 2.0f), ViewDepth: 4f, CastShadows: Renderer.ShadowCastingModeShadowsOnly),
            new(3, MaterialKey: 1, MeshKey: 2, WorldUnity: NumericsMatrix4x4.CreateScale(0.6f, 0.6f, 1f) * NumericsMatrix4x4.CreateTranslation( 1.4f, 0.6f, 2.0f), ViewDepth: 4f, CastShadows: Renderer.ShadowCastingModeShadowsOnly)
        ];

        Scene3DShaderFrame RenderFrame(ShaderPreviewRenderer.SceneRenderer target, bool shadows = true) =>
            target.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = shadows, EnableSkybox = false },
                lighting, camera.NearPlane, camera.FarPlane);

        countingDevice.ResetCounts();
        var withShadows = RenderFrame(renderer);
        int shadowPassDepthDraws = countingDevice.DepthOnlyDrawCount;

        countingDevice.ResetCounts();
        var withoutShadows = RenderFrame(renderer, shadows: false);
        int disabledDepthDraws = countingDevice.DepthOnlyDrawCount;

        Assert.True(shadowPassDepthDraws > 0, "Expected HDRP directional CSM shadow pass to execute depth draws.");
        Assert.Equal(0, disabledDepthDraws);

        var (defShadX, defShadY) = ProjectWorldToPixel(new NumericsVector3(-1.4f, 0.6f, 0f), view, projection, size, size);
        var (defLitX, defLitY) = ProjectWorldToPixel(new NumericsVector3(-1.4f, -1.0f, 0f), view, projection, size, size);
        var (fwdShadX, fwdShadY) = ProjectWorldToPixel(new NumericsVector3(1.4f, 0.6f, 0f), view, projection, size, size);
        var (fwdLitX, fwdLitY) = ProjectWorldToPixel(new NumericsVector3(1.4f, -1.0f, 0f), view, projection, size, size);

        var defShad = ReadPixel(withShadows.RgbaPixels, size, defShadX, defShadY);
        var defLit = ReadPixel(withShadows.RgbaPixels, size, defLitX, defLitY);
        var defOff = ReadPixel(withoutShadows.RgbaPixels, size, defShadX, defShadY);

        var fwdShad = ReadPixel(withShadows.RgbaPixels, size, fwdShadX, fwdShadY);
        var fwdLit = ReadPixel(withShadows.RgbaPixels, size, fwdLitX, fwdLitY);
        var fwdOff = ReadPixel(withoutShadows.RgbaPixels, size, fwdShadX, fwdShadY);

        _output.WriteLine($"HDRP Dir CSM: defShad={defShad} defLit={defLit} defOff={defOff}; fwdShad={fwdShad} fwdLit={fwdLit} fwdOff={fwdOff}");

        Assert.True(defLit.R > defShad.R + 60, $"Deferred shadowed pixel should be darkened vs lit: shad={defShad}, lit={defLit}");
        Assert.True(defShad.B > defShad.R + 40, $"Deferred shadowed pixel should reflect blue ShadowTintLinear: {defShad}");
        Assert.True(defOff.R > defShad.R + 60, $"Disabling shadows should restore full deferred radiance: off={defOff}, shad={defShad}");

        Assert.True(fwdLit.R > fwdShad.R + 60, $"ForwardOnly shadowed pixel should be darkened vs lit: shad={fwdShad}, lit={fwdLit}");
        Assert.True(fwdShad.B > fwdShad.R + 40, $"ForwardOnly shadowed pixel should reflect blue ShadowTintLinear: {fwdShad}");
        Assert.True(fwdOff.R > fwdShad.R + 60, $"Disabling shadows should restore full ForwardOnly radiance: off={fwdOff}, shad={fwdShad}");

        var cachedQuad = RenderFrame(renderer);
        int cachedQuadDifference = CountDifferingPixels(withShadows.RgbaPixels, cachedQuad.RgbaPixels);
        Assert.Equal(0, cachedQuadDifference);
        Assert.Equal(0, renderer.LastFrameHdrpShadowCascadeRedraws);
        Assert.True(renderer.LastFrameHdrpShadowCascadeCacheHits > 0);

        AddUnitQuadMesh(renderer, meshKey: 2, singleTriangle: true);
        var replacedMesh = RenderFrame(renderer);
        int replacementRedraws = renderer.LastFrameHdrpShadowCascadeRedraws;

        using var control = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        control.AddMaterial(1, deferredMat);
        control.AddMaterial(2, forwardMat);
        AddUnitQuadMesh(control, meshKey: 1);
        AddUnitQuadMesh(control, meshKey: 2, singleTriangle: true);
        var freshTriangle = RenderFrame(control);

        int changedPixels = CountDifferingPixels(withShadows.RgbaPixels, freshTriangle.RgbaPixels);
        int replacementDifference = CountDifferingPixels(replacedMesh.RgbaPixels, freshTriangle.RgbaPixels);
        _output.WriteLine($"HDRP directional shadow pixels: cached quad {cachedQuadDifference}, quad vs fresh triangle {changedPixels}, replaced mesh vs fresh triangle {replacementDifference}.");
        Assert.True(changedPixels > 0);
        Assert.Equal(0, replacementDifference);
        Assert.True(replacementRedraws > 0);

        var cachedTriangle = RenderFrame(renderer);
        Assert.Equal(0, CountDifferingPixels(freshTriangle.RgbaPixels, cachedTriangle.RgbaPixels));
        Assert.Equal(0, renderer.LastFrameHdrpShadowCascadeRedraws);
        Assert.True(renderer.LastFrameHdrpShadowCascadeCacheHits > 0);
    }

    [Fact]
    public void HdrpShadows_PunctualSpotAndPoint_CastShadowsViaPunctualShadowAtlas()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var scPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, ZClip = false }
        };
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(new NumericsVector4(0.95f, 0.95f, 0.95f, 1f)), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var deferredMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpPunctualShadowReceiver",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", [gbufferPass, scPass])]),
            sceneOptions: prepareOptions);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, deferredMat);
        AddUnitQuadMesh(renderer, meshKey: 1);
        AddUnitQuadMesh(renderer, meshKey: 2);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 5.5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 60f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(3.5f, 3.5f, 1f), ViewDepth: 5.5f, CastShadows: 0),
            new(1, MaterialKey: 1, MeshKey: 2, WorldUnity: NumericsMatrix4x4.CreateScale(0.45f, 0.45f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 1.8f), ViewDepth: 3.7f, CastShadows: Renderer.ShadowCastingModeShadowsOnly)
        ];

        Scene3DShaderFrame RenderFrame(ShaderPreviewRenderer.SceneRenderer target, Scene3DEffectiveLighting lighting, bool shadows = true) =>
            target.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = shadows, EnableSkybox = false },
                lighting, camera.NearPlane, camera.FarPlane);

        // Part A: Spot Light shadow via _ShadowmapAtlas (1 tile)
        var spotLight = new Scene3DLightInfo(
            "SpotCaster",
            LightType.Spot,
            DirectionOrPositionRH: new NumericsVector3(0f, 0f, 3.8f),
            ColorRgb: NumericsVector3.One,
            Intensity: 45f,
            Range: 20f,
            IsEnabled: true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f),
            SpotAngle: 95f,
            InnerSpotAngle: 70f,
            ShadowType: 1)
        {
            Hdrp = new Scene3DHdrpLight(
                Radius: 0f,
                FadeDistance: 100f,
                ApplyRangeAttenuation: true,
                AffectDiffuse: true,
                AffectSpecular: true,
                SpotShape: 0,
                CastsShadows: true,
                ShadowDimmer: 1f,
                NormalBias: 0.4f,
                SlopeBias: 0.5f,
                ShadowNearPlane: 0.1f,
                ShadowFadeDistance: 100f,
                ShadowResolution: 512)
        };
        var spotLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([spotLight], env), true, env, camera.Position);

        var spotOn = RenderFrame(renderer, spotLighting);
        var spotOff = RenderFrame(renderer, spotLighting, shadows: false);

        var (centerX, centerY) = ProjectWorldToPixel(new NumericsVector3(0f, 0f, 0f), view, projection, size, size);
        var (sideX, sideY) = ProjectWorldToPixel(new NumericsVector3(1.4f, 0f, 0f), view, projection, size, size);
        var spotShad = ReadPixel(spotOn.RgbaPixels, size, centerX, centerY);
        var spotLit = ReadPixel(spotOn.RgbaPixels, size, sideX, sideY);
        var spotUnshad = ReadPixel(spotOff.RgbaPixels, size, centerX, centerY);
        _output.WriteLine($"HDRP Spot Shadow: shad={spotShad} lit={spotLit} off={spotUnshad}");

        Assert.True(spotLit.R > spotShad.R + 60, $"Spot light shadow center must be darkened vs lit side: shad={spotShad}, lit={spotLit}");
        Assert.True(spotUnshad.R > spotShad.R + 60, $"Disabling shadows must restore spot light center brightness: off={spotUnshad}, shad={spotShad}");

        // Part B: Point Light 6-face cubemap shadow via _ShadowmapAtlas (6 contiguous tiles)
        var pointLight = new Scene3DLightInfo(
            "PointCaster",
            LightType.Point,
            DirectionOrPositionRH: new NumericsVector3(0f, 0f, 3.2f),
            ColorRgb: NumericsVector3.One,
            Intensity: 40f,
            Range: 20f,
            IsEnabled: true,
            ShadowType: 1)
        {
            Hdrp = new Scene3DHdrpLight(
                Radius: 0f,
                FadeDistance: 100f,
                ApplyRangeAttenuation: true,
                AffectDiffuse: true,
                AffectSpecular: true,
                SpotShape: 0,
                CastsShadows: true,
                ShadowDimmer: 1f,
                NormalBias: 0.4f,
                SlopeBias: 0.5f,
                ShadowNearPlane: 0.1f,
                ShadowFadeDistance: 100f,
                ShadowResolution: 512)
        };
        var pointLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([pointLight], env), true, env, camera.Position);

        var pointOn = RenderFrame(renderer, pointLighting);
        var pointOff = RenderFrame(renderer, pointLighting, shadows: false);

        var pointShad = ReadPixel(pointOn.RgbaPixels, size, centerX, centerY);
        var pointLit = ReadPixel(pointOn.RgbaPixels, size, sideX, sideY);
        var pointUnshad = ReadPixel(pointOff.RgbaPixels, size, centerX, centerY);
        _output.WriteLine($"HDRP Point Shadow: shad={pointShad} lit={pointLit} off={pointUnshad}");

        Assert.True(pointLit.R > pointShad.R + 60, $"Point light cubemap shadow center must be darkened vs lit side: shad={pointShad}, lit={pointLit}");
        Assert.True(pointUnshad.R > pointShad.R + 60, $"Disabling shadows must restore point light center brightness: off={pointUnshad}, shad={pointShad}");

        var cachedPoint = RenderFrame(renderer, pointLighting);
        Assert.Equal(0, CountDifferingPixels(pointOn.RgbaPixels, cachedPoint.RgbaPixels));
        Assert.Equal(0, renderer.LastFrameHdrpShadowDrawCount);

        AddUnitQuadMesh(renderer, meshKey: 2, singleTriangle: true);
        var replacedMesh = RenderFrame(renderer, pointLighting);
        int replacementDraws = renderer.LastFrameHdrpShadowDrawCount;

        using var control = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        control.AddMaterial(1, deferredMat);
        AddUnitQuadMesh(control, meshKey: 1);
        AddUnitQuadMesh(control, meshKey: 2, singleTriangle: true);
        var freshTriangle = RenderFrame(control, pointLighting);

        int changedPixels = CountDifferingPixels(pointOn.RgbaPixels, freshTriangle.RgbaPixels);
        int replacementDifference = CountDifferingPixels(replacedMesh.RgbaPixels, freshTriangle.RgbaPixels);
        _output.WriteLine($"HDRP punctual shadow pixels: quad vs fresh triangle {changedPixels}, replaced mesh vs fresh triangle {replacementDifference}.");
        Assert.True(changedPixels > 0);
        Assert.Equal(0, replacementDifference);
        Assert.True(replacementDraws > 0);
    }

    [Fact]
    public void HdrpDecalProjector_DBufferPrepassLayerMaskInsideBoxDrawDistanceAndForwardEmissive()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: false,
                Decals: true,
                DecalBufferCount: 4,
                DecalLayers: true,
                DecalDrawDistance: 100f)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        // Deferred GBuffer receiver with WRITE_DECAL_BUFFER DepthOnly pass writing (unity_RenderingLayer >> 8) & 0xFF into _DecalPrepassTexture.
        var receiverScene = PrepareHdrpDecalProjectorReceiver(
            new NumericsVector4(0.10f, 0.85f, 0.15f, 1f),
            prepareOptions);
        Assert.NotNull(receiverScene.HdrpDecalBufferDepthDraw);

        // DecalProjector without emissive + DecalProjector with DecalProjectorForwardEmissive.
        var projectorScene = PrepareSyntheticHdrpDecalProjector(includeEmissive: false, prepareOptions);
        var emissiveProjectorScene = PrepareSyntheticHdrpDecalProjector(includeEmissive: true, prepareOptions);
        Assert.NotNull(emissiveProjectorScene.HdrpDecalEmissiveDraw);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, receiverScene);
        renderer.AddMaterial(10, projectorScene);
        renderer.AddMaterial(11, emissiveProjectorScene);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 3.0f, 0f, true);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        // Left wall: decal layer 0x1 (bits 8..15 = 0x01 -> RenderingLayerMask 0x0101).
        // Right wall: decal layer 0x2 (bits 8..15 = 0x02 -> RenderingLayerMask 0x0201).
        Scene3DShaderDraw[] wallDraws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.8f, 2.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.8f, 0f, 0f), ViewDepth: 5f, RenderingLayerMask: 0x0101u),
            new(1, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.8f, 2.2f, 1f) * NumericsMatrix4x4.CreateTranslation( 1.8f, 0f, 0f), ViewDepth: 5f, RenderingLayerMask: 0x0201u)
        ];

        // Build DecalProjector centered at (0, 0, 0) rotated 180 deg around Y so local +Z points along -Z into the z=0 walls,
        // spanning X in [-2.5, +2.5], Y in [-1.0, +1.0], Z in [-2.5, +2.5] (deep enough so camera at z=+1.5 is strictly INSIDE the box!).
        static Scene3DHdrpDecalProjectorInfo MakeProjector(float drawDistance, uint decalLayerMask)
        {
            var worldRot = NumericsQuaternion.CreateFromAxisAngle(NumericsVector3.UnitY, MathF.PI);
            HdrpVolumeSettings.ComputeDecalProjectorTransform(
                worldPosLH: NumericsVector3.Zero,
                worldRotLH: worldRot,
                lossyScaleLH: NumericsVector3.One,
                scaleMode: 0,
                size: new NumericsVector3(5.0f, 2.0f, 5.0f),
                offset: NumericsVector3.Zero,
                out var decalToWorld,
                out var resolvedRot,
                out var boundsMin,
                out var boundsMax,
                out var center,
                out float radius);
            return new Scene3DHdrpDecalProjectorInfo(
                Name: "SyntheticDecal",
                GameObjectPathId: 42,
                Layer: 0,
                MaterialName: "SyntheticDecalMat",
                MaterialSourceFileName: "synthetic",
                MaterialOriginalPath: null,
                MaterialPathId: 100,
                DecalToWorldLH: decalToWorld,
                ResolvedRotationLH: resolvedRot,
                WorldBoundsMinLH: boundsMin,
                WorldBoundsMaxLH: boundsMax,
                BoundingCenterLH: center,
                BoundingRadius: radius,
                DrawDistance: drawDistance,
                FadeScale: 0.9f,
                StartAngleFade: 180f,
                EndAngleFade: 180f,
                UVScale: new System.Numerics.Vector2(1f, 1f),
                UVBias: System.Numerics.Vector2.Zero,
                FadeFactor: 1f,
                DecalLayerMask: decalLayerMask,
                AffectsTransparency: false,
                ScaleMode: 0,
                Size: new NumericsVector3(5.0f, 2.0f, 5.0f),
                Offset: NumericsVector3.Zero);
        }

        // 1. Outside camera (z = +5.0): decal layer 0x1 hits Left wall (turns red), masked off Right wall (stays green)!
        var outsideCam = new FreeFlyCameraState { Position = new NumericsVector3(0f, 0f, 5f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
        var (outView, outProj, outEye) = ShaderPreviewRenderer.ConvertSceneCamera(outsideCam.ComputeViewMatrix(), outsideCam.ComputeProjectionMatrix(1f), outsideCam.Position);
        var outLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, outsideCam.Position);

        renderer.SetHdrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(10, MakeProjector(drawDistance: 50f, decalLayerMask: 0x1u))]);
        var outsideFrame = renderer.Render(wallDraws, outView, outProj, outEye, size, size, 0f, CancellationToken.None, renderOptions, outLighting, outsideCam.NearPlane, outsideCam.FarPlane);

        var (leftX, leftY) = ProjectWorldToPixel(new NumericsVector3(-1.2f, 0f, 0f), outView, outProj, size, size);
        var (rightX, rightY) = ProjectWorldToPixel(new NumericsVector3(1.2f, 0f, 0f), outView, outProj, size, size);
        var leftOutPx = ReadPixel(outsideFrame.RgbaPixels, size, leftX, leftY);
        var rightOutPx = ReadPixel(outsideFrame.RgbaPixels, size, rightX, rightY);
        _output.WriteLine($"HDRP DecalProjector outside: left(layer1)={leftOutPx}, right(layer2)={rightOutPx}");

        Assert.True(leftOutPx.R > 90 && leftOutPx.R > leftOutPx.G + 40, $"Expected red DecalProjector on matching decal layer 0x1, got {leftOutPx}.");
        Assert.True(rightOutPx.G > 90 && rightOutPx.G > rightOutPx.R + 40, $"Expected green surface on non-matching decal layer 0x2, got {rightOutPx}.");

        // 2. Camera INSIDE decal box (z = +1.8, strictly inside [-2.5, +2.5]^3!): backface ZTest=Greater->Less must still project cleanly!
        var insideCam = new FreeFlyCameraState { Position = new NumericsVector3(0f, 0f, 1.8f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.1f, FarPlane = 50f };
        var (inView, inProj, inEye) = ShaderPreviewRenderer.ConvertSceneCamera(insideCam.ComputeViewMatrix(), insideCam.ComputeProjectionMatrix(1f), insideCam.Position);
        var inLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, insideCam.Position);

        var insideFrame = renderer.Render(wallDraws, inView, inProj, inEye, size, size, 0f, CancellationToken.None, renderOptions, inLighting, insideCam.NearPlane, insideCam.FarPlane);
        var (inLeftX, inLeftY) = ProjectWorldToPixel(new NumericsVector3(-0.6f, 0f, 0f), inView, inProj, size, size);
        var leftInPx = ReadPixel(insideFrame.RgbaPixels, size, inLeftX, inLeftY);
        _output.WriteLine($"HDRP DecalProjector inside box: left={leftInPx}");
        Assert.True(leftInPx.R > 90 && leftInPx.R > leftInPx.G + 40, $"Expected red DecalProjector when camera is INSIDE decal box, got {leftInPx}.");

        // 3. DrawDistance cull: distance = 5.0m, radius ~ 3.67m -> DrawDistance = 0.5m gives maxDist ~ 4.17m < 5.0m -> culled!
        renderer.SetHdrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(10, MakeProjector(drawDistance: 0.5f, decalLayerMask: 0x1u))]);
        var culledFrame = renderer.Render(wallDraws, outView, outProj, outEye, size, size, 0f, CancellationToken.None, renderOptions, outLighting, outsideCam.NearPlane, outsideCam.FarPlane);
        var leftCulledPx = ReadPixel(culledFrame.RgbaPixels, size, leftX, leftY);
        _output.WriteLine($"HDRP DecalProjector culled by DrawDistance: left={leftCulledPx}");
        Assert.True(leftCulledPx.G > 90 && leftCulledPx.G > leftCulledPx.R + 40, $"Expected culled projector to leave surface green, got {leftCulledPx}.");

        // 4. DecalProjectorForwardEmissive: additive cyan HDR emissive added after deferred lighting!
        renderer.SetHdrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(11, MakeProjector(drawDistance: 50f, decalLayerMask: 0x1u))]);
        var emissiveFrame = renderer.Render(wallDraws, outView, outProj, outEye, size, size, 0f, CancellationToken.None, renderOptions, outLighting, outsideCam.NearPlane, outsideCam.FarPlane);
        var leftEmissivePx = ReadPixel(emissiveFrame.RgbaPixels, size, leftX, leftY);
        _output.WriteLine($"HDRP DecalProjectorForwardEmissive: left={leftEmissivePx}");
        Assert.True(leftEmissivePx.B > leftOutPx.B + 80, $"Expected additive cyan emissive decal to boost blue channel: base={leftOutPx}, emissive={leftEmissivePx}.");
    }

    private static ShaderPreviewStage BuildSyntheticForwardDirectionalShadowPsStage()
    {
        // Compiled SM 5.0 PS reading _DirectionalLightDatas (t0, 236B), _HDDirectionalShadowData (t1, 96B),
        // _HDShadowDatas (t2, 208B), _ShadowmapCascadeAtlas (t3) + comparison sampler (s0), and
        // _InvViewProjMatrix/_ScreenSize/_CascadeShadowAtlasSize/_CascadeShadowCount/_DirectionalShadowIndex (cb0).
        byte[] bytecode = Convert.FromBase64String(
            "RFhCQ2+kb6+6c2pkg8G5Wijg4KcBAAAA5AsAAAMAAAAsAAAAhAAAALgAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAAAAAAAAAPBwAARAAAAAAAAAAAAAAAAwAAAAEAAAADAAAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRVgkCwAAUAAAAMkCAABqCAABNRgAABIAAAAAAIA/AAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAAAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAAAAAAIA/WQAABEaOIAAAAAAABwAAAFoIAAMAYBAAAAAAAKIAAAQAcBAAAAAAAOwAAACiAAAEAHAQAAEAAABgAAAAogAABABwEAACAAAA0AAAAFgYAAQAcBAAAwAAAFVVAABkIAAEchAQAAAAAAABAAAAZQAAA/IgEAAAAAAAaAAAAgoAAACnAACLAmMHgIOZGQASABAAAAAAAAFAAAAAAAAAAUAAAEQAAAAGcBAAAAAAAKcAAIsCYweAg5kZAOIAEAAAAAAAAUAAAAAAAAABQAAAWAAAAAZ5EAAAAAAApwAAiwJjB4CDmRkA8gAQAAEAAAABQAAAAAAAAAFAAABoAAAARn4QAAAAAAAhAAAIEgAQAAIAAAAagCAAAAAAAAYAAAABQAAAAAAAACEAAAciABAAAgAAAAoAEAAAAAAAAUAAAAAAAAABAAAHEgAQAAIAAAAaABAAAgAAAAoAEAACAAAATwAACCIAEAACAAAAAUAAAAAAAAAKgCAAAAAAAAYAAAABAAAHEgAQAAIAAAAaABAAAgAAAAoAEAACAAAAMQAAByIAEAACAAAAAUAAAAAAAAA6ABAAAQAAAAEAAAcSABAAAgAAABoAEAACAAAACgAQAAIAAAAfAAQDCgAQAAIAAAA4AAAIMgAQAAIAAABGEBAAAAAAAOaKIAAAAAAABAAAADIAAA8yABAAAgAAAEYAEAACAAAAAkAAAAAAAEAAAADAAAAAAAAAAAACQAAAAACAvwAAgD8AAAAAAAAAADgAAAjyABAAAwAAAFYFEAACAAAARo4gAAAAAAABAAAAMgAACvIAEAACAAAARo4gAAAAAAAAAAAABgAQAAIAAABGDhAAAwAAADIAAAryABAAAgAAAEaOIAAAAAAAAgAAAKYaEAAAAAAARg4QAAIAAAAAAAAI8gAQAAIAAABGDhAAAgAAAEaOIAAAAAAAAwAAAA4AAAdyABAAAgAAAEYCEAACAAAA9g8QAAIAAACnAACLAgMDgIOZGQDyABAAAwAAAAFAAAAAAAAAAUAAAAAAAABGfhAAAQAAAKcAAIsCAwOAg5kZAPIAEAAEAAAAAUAAAAAAAAABQAAAEAAAAEZ+EAABAAAApwAAiwIDA4CDmRkA8gAQAAUAAAABQAAAAAAAAAFAAAAgAAAARn4QAAEAAACnAACLAgMDgIOZGQDyABAABgAAAAFAAAAAAAAAAUAAADAAAABGfhAAAQAAAFQAAAiCABAAAgAAAAqAIAAAAAAABgAAAAFAAAAEAAAANgAACDIAEAAHAAAAAkAAAP////8AAAAAAAAAAAAAAAAwAAABUAAAB0IAEAAHAAAAGgAQAAcAAAA6ABAAAgAAAAMABAMqABAABwAAADgAAAjyABAACAAAAEYOEAADAAAABpCQABoAEAAHAAAAMgAACvIAEAAIAAAAVpWQABoAEAAHAAAARg4QAAQAAABGDhAACAAAADIAAAryABAACAAAAKaakAAaABAABwAAAEYOEAAFAAAARg4QAAgAAAAyAAAK8gAQAAgAAAD2n5AAGgAQAAcAAABGDhAABgAAAEYOEAAIAAAAAAAACHIAEAAIAAAARgIQAAIAAABGAhCAQQAAAAgAAAAiAAAHQgAQAAcAAAAKABAABwAAAAFAAAAAAAAAEAAAB4IAEAAHAAAARgIQAAgAAABGAhAACAAAAB0AAAeCABAABwAAADoAEAAIAAAAOgAQAAcAAAABAAAHQgAQAAcAAAA6ABAABwAAACoAEAAHAAAANwAACRIAEAAHAAAAKgAQAAcAAAAaABAABwAAAAoAEAAHAAAAHgAAByIAEAAHAAAAGgAQAAcAAAABQAAAAQAAABYAAAEhAAAHggAQAAIAAAAKABAABwAAAAFAAAAAAAAAHwAEAzoAEAACAAAApwAAiwJjB4CDmRkAggAQAAIAAAABQAAAAAAAAAFAAACgAAAABnAQAAAAAAAeAAAHEgAQAAAAAAAKABAAAAAAAAoAEAAHAAAApwAAiwKDBoCDmRkA8gAQAAMAAAAKABAAAAAAAAFAAAAAAAAANnkQAAIAAACnAACLAoMGgIOZGQDyABAABAAAAAoAEAAAAAAAAUAAABAAAADmdBAAAgAAAKcAAIsCgwaAg5kZAPIAEAAFAAAACgAQAAAAAAABQAAAIAAAAEZ+EAACAAAApwAAiwKDBoCDmRkA8gAQAAYAAAAKABAAAAAAAAFAAAAwAAAARn4QAAIAAACnAACLAoMGgIOZGQDyABAABwAAAAoAEAAAAAAAAUAAAEAAAABGfhAAAgAAAKcAAIsCgwaAg5kZADIAEAAIAAAACgAQAAAAAAABQAAAYAAAAEZwEAACAAAAOAAABxIAEAAAAAAAKgAQAAcAAAA6ABAABwAAADIAAAxyABAAAgAAAAYAEAAAAAAAAkAAAAAAAAAAAAAAAACAPwAAAABGAhAAAgAAABAAAAcSABAACQAAAJYHEAADAAAARgIQAAIAAAA2AAAFYgAQAAMAAACmCxAABAAAABAAAAciABAACQAAAEYCEAADAAAARgIQAAIAAAA2AAAFQgAQAAQAAAAKABAABQAAABAAAAdCABAACQAAAEYCEAAEAAAARgIQAAIAAAAAAAAHcgAQAAIAAACWBxAABQAAAEYCEAAJAAAAOAAACDIAEAADAAAARgAQAAgAAADmiiAAAAAAAAUAAAA4AAAHMgAQAAIAAABGABAABgAAAEYAEAACAAAAMgAADzIAEAACAAAARgAQAAIAAAACQAAAAAAAPwAAAD8AAAAAAAAAAAJAAAAAAAA/AAAAPwAAAAAAAAAAMgAACTIAEAACAAAARgAQAAIAAABGABAAAwAAAEYAEAAHAAAAMgAACRIAEAAAAAAAKgAQAAIAAAAqABAABgAAADoAEAAGAAAAAAAABxIAEAAAAAAACgAQAAAAAAABQAAAgqh7N0cAAI3CAACAQ1UVABIAEAAAAAAARgAQAAIAAAAGcBAAAwAAAABgEAAAAAAACgAQAAAAAAAAAAAHEgAQAAAAAAAKABAAAAAAAAFAAAAAAIC/MgAACRIAEAAAAAAAOgAQAAEAAAAKABAAAAAAAAFAAAAAAIA/AAAAC3IAEAACAAAARgIQgEEAAAABAAAAAkAAAAAAgD8AAIA/AACAPwAAAAAyAAAJcgAQAAMAAAAGABAAAAAAAEYCEAACAAAARgIQAAEAAAA4AAAHggAQAAEAAAAKABAAAAAAAAoAEAAAAAAAOAAAB4IAEAABAAAACgAQAAAAAAA6ABAAAQAAADgAAAdyABAAAgAAAEYCEAACAAAA9g8QAAEAAAAyAAAJcgAQAAEAAAAGABAAAAAAAEYCEAABAAAARgIQAAIAAAAAAAAIcgAQAAEAAABGAhCAQQAAAAMAAABGAhAAAQAAADIAAAlyABAAAQAAAPYPEAACAAAARgIQAAEAAABGAhAAAwAAABIAAAE2AAAIcgAQAAEAAAACQAAAAACAPwAAgD8AAIA/AAAAABUAAAESAAABNgAACHIAEAABAAAAAkAAAAAAgD8AAIA/AACAPwAAAAAVAAABOAAAB3IAEAAAAAAAlgcQAAAAAABGAhAAAQAAADgAAApyIBAAAAAAAEYCEAAAAAAAAkAAAAAAAD8AAAA/AAAAPwAAAAA2AAAFgiAQAAAAAAABQAAAAACAPz4AAAE=");
        return new ShaderPreviewStage(
            bytecode,
            [
                new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 112,
                [
                    new("_InvViewProjMatrix", 0, 4, 4, true, 1, 0),
                    new("_ScreenSize", 0, 1, 4, false, 1, 64),
                    new(HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform, 0, 1, 4, false, 1, 80),
                    new(HdrpRenderPipelineProvider.CascadeShadowCountUniform, 5, 1, 1, false, 1, 96),
                    new(HdrpRenderPipelineProvider.DirectionalShadowIndexUniform, 1, 1, 1, false, 1, 100)
                ])
            ],
            [
                new ShaderPreviewTextureBinding("_ShadowmapCascadeAtlas", Slot: 3, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D)
            ])
        {
            InlineSamplers = [new ShaderPreviewSamplerBinding(Slot: 0, Filter: 1, Wrap: 1) { CompareMode = 1 }],
            StructuredBuffers =
            [
                new ShaderPreviewStructuredBufferBinding("_DirectionalLightDatas", Slot: 0),
                new ShaderPreviewStructuredBufferBinding("_HDDirectionalShadowData", Slot: 1),
                new ShaderPreviewStructuredBufferBinding("_HDShadowDatas", Slot: 2)
            ]
        };
    }

    private static ShaderPreviewScene PrepareHdrpDecalProjectorReceiver(
        NumericsVector4 baseColor,
        Scene3DShaderPrepareOptions? prepareOptions)
    {
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var gbufferStage = HdrpDxbc.BuildHdrpDecalAwareGBufferPsStage(sampleFourthTarget: true);
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer",
            [([], vs)],
            [(["DECALS_4RT"], gbufferStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };

        byte[] wdbPs = Convert.FromBase64String(
            "RFhCQ3lJ7p+QoQd7FgVCQeebE+oBAAAAgAEAAAMAAAAsAAAAYAAAAJQAAABJU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAABAAAAAwAAAAAAAAAPAAAAU1ZfUG9zaXRpb24AT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRVjkAAAAUAAAADkAAABqCAABWQAABEaOIAAAAAAAAQAAAFkAAARGjiAAAQAAAAEAAABlAAAD8iAQAAAAAABoAAACAQAAAIoAAAoSABAAAAAAAAFAAAAIAAAAAUAAAAgAAAAKgCAAAQAAAAAAAABWAAAFEgAQAAAAAAAKABAAAAAAADgAAAcSABAAAAAAAAoAEAAAAAAAAUAAAIGAgDs3AAAKQiAQAAAAAAAKgCAAAAAAAAAAAAAKABAAAAAAAAFAAAAAAIA/NgAACLIgEAAAAAAAAkAAAAAAAD8AAAA/AAAAAAAAAAA+AAAB");
        var wdbStage = new ShaderPreviewStage(
            wdbPs,
            [
                new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 16,
                [
                    new(HdrpRenderPipelineProvider.EnableDecalLayersUniform, 5, 1, 1, false, 1, 0)
                ]),
                new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 16,
                [
                    new("unity_RenderingLayer", 0, 1, 4, false, 1, 0)
                ])
            ],
            []);
        var depthPass = new SyntheticPassDef("DepthOnly", "DepthOnly",
            [([], vs)],
            [
                ([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], [])),
                (["WRITE_DECAL_BUFFER"], wdbStage)
            ])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, ColorMask = 15 }
        };

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [gbufferPass, depthPass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpDecalProjectorReceiver", [sub]);
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_Name = "SyntheticDecalReceiverMat";
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_Colors = [new("_BaseColor", new Color(baseColor.X, baseColor.Y, baseColor.Z, baseColor.W))]
        };
        return ShaderPreviewService.PrepareFromReader(reader, material: material, sceneOptions: prepareOptions);
    }

    private static ShaderPreviewScene PrepareSyntheticHdrpDecalProjector(
        bool includeEmissive,
        Scene3DShaderPrepareOptions? prepareOptions)
    {
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        byte[] projPs = Convert.FromBase64String(
            "RFhCQ1m+rgAVAAQMsx2PIUuYqsUBAAAAFAYAAAMAAAAsAAAAYAAAANwAAABJU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAABAAAAAwAAAAAAAAAPAwAAU1ZfUG9zaXRpb24AT1NHTnQAAAAEAAAACAAAAGgAAAAAAAAAAAAAAAMAAAAAAAAADwAAAGgAAAABAAAAAAAAAAMAAAABAAAADwAAAGgAAAACAAAAAAAAAAMAAAACAAAADwAAAGgAAAADAAAAAAAAAAMAAAADAAAADwAAAFNWX1RhcmdldACrq1NIRVgwBQAAUAAAAEwBAABqCAABWQAABEaOIAAAAAAABwAAAFkAAARGjiAAAQAAAAQAAABZAAAERo4gAAIAAAAFAAAAWEAABABwEAAAAAAAVVUAAFhAAAQAcBAAAQAAAFVVAABkIAAEMhAQAAAAAAABAAAAZQAAA/IgEAAAAAAAZQAAA/IgEAABAAAAZQAAA/IgEAACAAAAZQAAA/IgEAADAAAAaAAAAgMAAAAbAAAFMgAQAAAAAABGEBAAAAAAADYAAAjCABAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAALQAAiQICAIBDVRUAEgAQAAEAAABGDxAAAAAAAEZ+EAAAAAAAHQAAByIAEAABAAAAAUAAAAAAAAAKABAAAQAAAA0ABAMaABAAAQAAAB8ABAQKgCAAAAAAAAYAAAAtAACJAgIAgENVFQASABAAAAAAAEYOEAAAAAAAJn0QAAEAAAA4AAAHEgAQAAAAAAAKABAAAAAAAAFAAAAAgH9DHAAABRIAEAAAAAAACgAQAAAAAAABAAAIEgAQAAAAAAAKABAAAAAAAAqAIAACAAAABAAAAA0AAAMKABAAAAAAABUAAAE4AAAIMgAQAAAAAABGEBAAAAAAAOaKIAAAAAAABQAAADIAAA8yABAAAAAAAEYAEAAAAAAAAkAAAAAAAEAAAADAAAAAAAAAAAACQAAAAACAvwAAgD8AAAAAAAAAADgAAAjyABAAAgAAAFYFEAAAAAAARo4gAAAAAAABAAAAMgAACvIAEAAAAAAARo4gAAAAAAAAAAAABgAQAAAAAABGDhAAAgAAADIAAAryABAAAAAAAEaOIAAAAAAAAgAAAAYAEAABAAAARg4QAAAAAAAAAAAI8gAQAAAAAABGDhAAAAAAAEaOIAAAAAAAAwAAAA4AAAdyABAAAAAAAEYCEAAAAAAA9g8QAAAAAAAAAAAIcgAQAAAAAABGAhAAAAAAAEaCIAAAAAAABAAAADgAAAhyABAAAQAAAFYFEAAAAAAARoIgAAEAAAABAAAAMgAACrIAEAAAAAAARoggAAEAAAAAAAAABgAQAAAAAABGCBAAAQAAADIAAApyABAAAAAAAEaCIAABAAAAAgAAAKYKEAAAAAAARgMQAAAAAAAAAAAIcgAQAAAAAABGAhAAAAAAAEaCIAABAAAAAwAAADIAAA9yABAAAAAAAEYCEAAAAAAAAkAAAAAAgD8AAIC/AACAPwAAAAACQAAAAAAAPwAAAD8AAAA/AAAAAB0AAApyABAAAQAAAAJAAAAAAAAAAAAAAAAAAAAAAAAARgIQAAAAAAA8AAAHggAQAAAAAAAaABAAAQAAAAoAEAABAAAAPAAAB4IAEAAAAAAAKgAQAAEAAAA6ABAAAAAAAB0AAApyABAAAAAAAEYCEAAAAAAAAkAAAAAAgD8AAIA/AACAPwAAAAA8AAAHEgAQAAAAAAAaABAAAAAAAAoAEAAAAAAAPAAABxIAEAAAAAAAKgAQAAAAAAAKABAAAAAAADwAAAcSABAAAAAAAAoAEAAAAAAAOgAQAAAAAAANAAQDCgAQAAAAAAA2IAAGgiAQAAAAAAAKgCAAAgAAAAMAAAA2AAAIciAQAAAAAAACQAAAMzNzP83MTD3NzEw9AAAAADYAAAjyIBAAAQAAAAJAAAAAAAA/AAAAPwAAAD8AAAAANgAACPIgEAACAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAA2AAAI8iAQAAMAAAACQAAAAAAAAAAAAAAAAAAAAAAAAD4AAAE=");
        var projPsStage = new ShaderPreviewStage(
            projPs,
            [
                new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 112,
                [
                    new("_InvViewProjMatrix", 0, 4, 4, true, 1, 0),
                    new("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64),
                    new("_ScreenSize", 0, 1, 4, false, 1, 80),
                    new(HdrpRenderPipelineProvider.EnableDecalLayersUniform, 5, 1, 1, false, 1, 96)
                ]),
                new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 64,
                [
                    new("unity_WorldToObject", 0, 4, 4, true, 1, 0)
                ]),
                new ShaderPreviewBuffer("Decal", Slot: 2, Size: 80,
                [
                    new(HdrpRenderPipelineProvider.NormalToWorldUniform, 0, 4, 4, true, 1, 0),
                    new(HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform, 5, 1, 1, false, 1, 64)
                ])
            ],
            [
                new ShaderPreviewTextureBinding("_CameraDepthTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray),
                new ShaderPreviewTextureBinding(HdrpRenderPipelineProvider.DecalPrepassTextureName, Slot: 1, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray)
            ]);

        PreviewRenderTargetBlendDesc[] blends4 =
        [
            new(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
            new(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
            new(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcAlpha, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
            new(true, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcColor, ShaderPreviewBlend.Zero, ShaderPreviewBlend.OneMinusSrcColor, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 3)
        ];
        var projPass = new SyntheticPassDef("DBufferProjector", "DBufferProjector",
            [([], vs)],
            [(["DECALS_4RT"], projPsStage)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Front,
                ZTest = ShaderPreviewDepth.Greater,
                ZWrite = false,
                ZClip = true,
                Blend = true,
                ColorTargetBlends = blends4
            }
        };

        var passes = new List<ShaderPreviewPassDefinition> { projPass };
        if (includeEmissive)
        {
            byte[] emissivePs = Convert.FromBase64String(
                "RFhCQ7AsGMXTAY8TOuc9N4E5XZsBAAAApAQAAAMAAAAsAAAAYAAAAJQAAABJU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAABAAAAAwAAAAAAAAAPAwAAU1ZfUG9zaXRpb24AT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRVgIBAAAUAAAAAIBAABqCAABWQAABEaOIAAAAAAABgAAAFkAAARGjiAAAQAAAAQAAABZAAAERo4gAAIAAAAEAAAAWEAABABwEAAAAAAAVVUAAGQgAAQyEBAAAAAAAAEAAABlAAAD8iAQAAAAAABoAAACAgAAABsAAAUyABAAAAAAAEYQEAAAAAAANgAACMIAEAAAAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAtAACJAgIAgENVFQASABAAAAAAAEYOEAAAAAAARn4QAAAAAAAdAAAHIgAQAAAAAAABQAAAAAAAAAoAEAAAAAAADQAEAxoAEAAAAAAAOAAACGIAEAAAAAAABhEQAAAAAACmiyAAAAAAAAUAAAAyAAAPYgAQAAAAAABWBhAAAAAAAAJAAAAAAAAAAAAAQAAAAMAAAAAAAkAAAAAAAAAAAIC/AACAPwAAAAA4AAAI8gAQAAEAAACmChAAAAAAAEaOIAAAAAAAAQAAADIAAAryABAAAQAAAEaOIAAAAAAAAAAAAFYFEAAAAAAARg4QAAEAAAAyAAAK8gAQAAAAAABGjiAAAAAAAAIAAAAGABAAAAAAAEYOEAABAAAAAAAACPIAEAAAAAAARg4QAAAAAABGjiAAAAAAAAMAAAAOAAAHcgAQAAAAAABGAhAAAAAAAPYPEAAAAAAAAAAACHIAEAAAAAAARgIQAAAAAABGgiAAAAAAAAQAAAA4AAAIcgAQAAEAAABWBRAAAAAAAEaCIAABAAAAAQAAADIAAAqyABAAAAAAAEaIIAABAAAAAAAAAAYAEAAAAAAARggQAAEAAAAyAAAKcgAQAAAAAABGgiAAAQAAAAIAAACmChAAAAAAAEYDEAAAAAAAAAAACHIAEAAAAAAARgIQAAAAAABGgiAAAQAAAAMAAAAyAAAPcgAQAAAAAABGAhAAAAAAAAJAAAAAAIA/AACAvwAAgD8AAAAAAkAAAAAAAD8AAAA/AAAAPwAAAAAdAAAKcgAQAAEAAAACQAAAAAAAAAAAAAAAAAAAAAAAAEYCEAAAAAAAPAAAB4IAEAAAAAAAGgAQAAEAAAAKABAAAQAAADwAAAeCABAAAAAAACoAEAABAAAAOgAQAAAAAAAdAAAKcgAQAAAAAABGAhAAAAAAAAJAAAAAAIA/AACAPwAAgD8AAAAAPAAABxIAEAAAAAAAGgAQAAAAAAAKABAAAAAAADwAAAcSABAAAAAAACoAEAAAAAAACgAQAAAAAAA8AAAHEgAQAAAAAAAKABAAAAAAADoAEAAAAAAADQAEAwoAEAAAAAAANiAABoIgEAAAAAAACoAgAAIAAAADAAAANgAACHIgEAAAAAAAAkAAAM3MTD2amVk/MzNzPwAAAAA+AAAB");
            var emissiveStage = new ShaderPreviewStage(
                emissivePs,
                [
                    new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 96,
                    [
                        new("_InvViewProjMatrix", 0, 4, 4, true, 1, 0),
                        new("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64),
                        new("_ScreenSize", 0, 1, 4, false, 1, 80)
                    ]),
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 64,
                    [
                        new("unity_WorldToObject", 0, 4, 4, true, 1, 0)
                    ]),
                    new ShaderPreviewBuffer("Decal", Slot: 2, Size: 64,
                    [
                        new(HdrpRenderPipelineProvider.NormalToWorldUniform, 0, 4, 4, true, 1, 0)
                    ])
                ],
                [
                    new ShaderPreviewTextureBinding("_CameraDepthTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray)
                ]);
            passes.Add(new SyntheticPassDef("DecalProjectorForwardEmissive", "DecalProjectorForwardEmissive",
                [([], vs)],
                [([], emissiveStage)])
            {
                State = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Front,
                    ZTest = ShaderPreviewDepth.Greater,
                    ZWrite = false,
                    ZClip = true,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.One,
                    Operation = ShaderPreviewBlendOp.Add,
                    ColorMask = 15
                }
            });
        }

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            passes);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpDecalProjectorLive", [sub]);
        Material? mat = null;
        if (includeEmissive)
        {
            mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
            mat.m_Name = "SyntheticEmissiveDecal";
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_Floats = [new("_AffectEmission", 1f)]
            };
        }
        return ShaderPreviewService.PrepareHdrpDecalProjectorFromReader(reader, material: mat, sceneOptions: prepareOptions);
    }

    // -------------------------------------------------------------------------
    // 2. AtmosphericHeightFog Global + Local HeightFogOverride Volume Blending & Camera-Relative Placement
    // -------------------------------------------------------------------------

    [Fact]
    public void AtmosphericHeightFog_ReadGlobals_SupportsScriptPresetDayNightAndOverrideFade()
    {
        var lightDir = NumericsVector3.Normalize(new NumericsVector3(0.2f, 0.8f, -0.5f));

        // Mode 10: ScriptValues
        var scriptFields = CreateScriptFogFields(
            fogIntensity: 0.75f,
            fogDistanceStart: 12f,
            fogDistanceEnd: 120f,
            fogHeightStart: 2f,
            fogHeightEnd: 35f,
            fogColorStart: new NumericsVector4(0.2f, 0.4f, 0.8f, 1f),
            fogColorEnd: new NumericsVector4(0.6f, 0.7f, 0.9f, 1f),
            axisMode: 1,
            layersMode: 20);
        var scriptGlobals = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        AtmosphericHeightFog.ReadGlobals(scriptFields, lightDir, _ => throw new InvalidOperationException(), scriptGlobals);

        Assert.Equal(0.75f, scriptGlobals["AHF_FogIntensity"].X, precision: 5);
        Assert.Equal(12f, scriptGlobals["AHF_FogDistanceStart"].X, precision: 5);
        Assert.Equal(120f, scriptGlobals["AHF_FogDistanceEnd"].X, precision: 5);
        Assert.Equal(2f, scriptGlobals["AHF_FogHeightStart"].X, precision: 5);
        Assert.Equal(35f, scriptGlobals["AHF_FogHeightEnd"].X, precision: 5);
        Assert.Equal(new NumericsVector4(0.2f, 0.4f, 0.8f, 1f), scriptGlobals["AHF_FogColorStart"]);
        Assert.Equal(new NumericsVector4(lightDir, 0f), scriptGlobals["AHF_DirectionalDir"]);
        Assert.Equal(NumericsVector4.UnitY, scriptGlobals["AHF_FogAxisOption"]);
        Assert.Equal(NumericsVector4.UnitX, scriptGlobals["AHF_FogLayersMode"]);

        // Mode 15 (Preset) + Mode 20 (Day/Night blend) + inline override fade blending
        var dayPreset = CreateFogPresetMaterial(
            "DayFogPreset",
            isPreset: 1f,
            intensity: 0.2f,
            distStart: 10f,
            distEnd: 200f,
            heightStart: 0f,
            heightEnd: 40f,
            colorStart: new Color(0.2f, 0.5f, 1.0f, 1f));
        var nightPreset = CreateFogPresetMaterial(
            "NightFogPreset",
            isPreset: 1f,
            intensity: 0.6f,
            distStart: 2f,
            distEnd: 80f,
            heightStart: 4f,
            heightEnd: 20f,
            colorStart: new Color(0.0f, 0.1f, 0.2f, 1f));
        var overridePreset = CreateFogPresetMaterial(
            "OverrideFogPreset",
            isPreset: 1f,
            intensity: 1.0f,
            distStart: 0f,
            distEnd: 40f,
            heightStart: 10f,
            heightEnd: 60f,
            colorStart: new Color(1.0f, 0.1f, 0.2f, 1f));
        var invalidPreset = CreateFogPresetMaterial(
            "NotAPreset",
            isPreset: 0f,
            intensity: 0.5f,
            distStart: 0f,
            distEnd: 50f,
            heightStart: 0f,
            heightEnd: 10f,
            colorStart: new Color(1f, 1f, 1f, 1f));

        Material ResolvePreset(object? token) => token switch
        {
            "day" => dayPreset,
            "night" => nightPreset,
            "override" => overridePreset,
            "invalid" => invalidPreset,
            _ => throw new InvalidDataException("Unknown preset token.")
        };

        // Mode 20: 25% toward night preset
        var dayNightFields = new Hashtable
        {
            ["fogMode"] = 20,
            ["presetDay"] = "day",
            ["presetNight"] = "night",
            ["timeOfDay"] = 0.25f
        };
        var dayNightGlobals = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        AtmosphericHeightFog.ReadGlobals(dayNightFields, lightDir, ResolvePreset, dayNightGlobals);
        Assert.Equal(0.30f, dayNightGlobals["AHF_FogIntensity"].X, precision: 5);
        Assert.Equal(170f, dayNightGlobals["AHF_FogDistanceEnd"].X, precision: 4);
        Assert.Equal(0.15f, dayNightGlobals["AHF_FogColorStart"].X, precision: 5);
        Assert.Equal(0.40f, dayNightGlobals["AHF_FogColorStart"].Y, precision: 5);
        Assert.Equal(0.80f, dayNightGlobals["AHF_FogColorStart"].Z, precision: 5);

        // Mode 15 with override volume fade: halfway through fade (distance=3, fade=6 -> weight=0.5)
        var overrideHalfFields = new Hashtable
        {
            ["fogMode"] = 15,
            ["presetMaterial"] = "day",
            ["overrideCamToVolumeDistance"] = 3.0f,
            ["overrideVolumeDistanceFade"] = 6.0f,
            ["overrideMaterial"] = "override"
        };
        var halfGlobals = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        AtmosphericHeightFog.ReadGlobals(overrideHalfFields, lightDir, ResolvePreset, halfGlobals);
        Assert.Equal(0.60f, halfGlobals["AHF_FogIntensity"].X, precision: 5);
        Assert.Equal(120f, halfGlobals["AHF_FogDistanceEnd"].X, precision: 4);
        Assert.Equal(5f, halfGlobals["AHF_FogHeightStart"].X, precision: 5);
        Assert.Equal(0.60f, halfGlobals["AHF_FogColorStart"].X, precision: 5);
        Assert.Equal(0.30f, halfGlobals["AHF_FogColorStart"].Y, precision: 5);
        Assert.Equal(0.60f, halfGlobals["AHF_FogColorStart"].Z, precision: 5);

        // Inside volume (distance <= 0 -> weight 1)
        overrideHalfFields["overrideCamToVolumeDistance"] = 0.0f;
        var insideGlobals = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        AtmosphericHeightFog.ReadGlobals(overrideHalfFields, lightDir, ResolvePreset, insideGlobals);
        Assert.Equal(1.0f, insideGlobals["AHF_FogIntensity"].X, precision: 5);
        Assert.Equal(40f, insideGlobals["AHF_FogDistanceEnd"].X, precision: 4);

        // Beyond fade (distance >= fade -> weight 0, global untouched)
        overrideHalfFields["overrideCamToVolumeDistance"] = 6.0f;
        var outsideGlobals = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        AtmosphericHeightFog.ReadGlobals(overrideHalfFields, lightDir, ResolvePreset, outsideGlobals);
        Assert.Equal(0.2f, outsideGlobals["AHF_FogIntensity"].X, precision: 5);
        Assert.Equal(200f, outsideGlobals["AHF_FogDistanceEnd"].X, precision: 4);

        // Error handling: non-preset material and unknown fog mode
        Assert.Throws<InvalidDataException>(() =>
            AtmosphericHeightFog.ReadGlobals(new Hashtable { ["fogMode"] = 15, ["presetMaterial"] = "invalid" }, lightDir, ResolvePreset, new()));
        Assert.Throws<InvalidDataException>(() =>
            AtmosphericHeightFog.ReadGlobals(new Hashtable { ["fogMode"] = 99 }, lightDir, ResolvePreset, new()));
    }

    [Fact]
    public void HeightFogOverride_SelectVolume_HandlesInsideFadeBoundaryRotatedScaledAndOverlappingVolumes()
    {
        var globalValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["AHF_FogIntensity"] = new(0.2f, 0f, 0f, 0f),
            ["AHF_FogColorStart"] = new(0.1f, 0.2f, 0.9f, 1f),
            ["AHF_FogHeightStart"] = new(0f, 0f, 0f, 0f),
            ["AHF_FogDistanceEnd"] = new(100f, 0f, 0f, 0f)
        };
        var volumeAValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["AHF_FogIntensity"] = new(0.8f, 0f, 0f, 0f),
            ["AHF_FogColorStart"] = new(0.9f, 0.2f, 0.1f, 1f),
            ["AHF_FogHeightStart"] = new(12f, 0f, 0f, 0f),
            ["AHF_FogDistanceEnd"] = new(20f, 0f, 0f, 0f)
        };
        var volumeBValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["AHF_FogIntensity"] = new(0.5f, 0f, 0f, 0f),
            ["AHF_FogColorStart"] = new(0.1f, 0.9f, 0.2f, 1f)
        };

        // 1. Axis-aligned box volume at origin, extents (2, 1, 1), fadeDistance = 4
        var boxA = new Scene3DHeightFogVolume(
            new Scene3DVolumeCollider(NumericsVector3.Zero, NumericsQuaternion.Identity, new NumericsVector3(2f, 1f, 1f), 0f),
            FadeDistance: 4f,
            Values: volumeAValues);
        var singleFog = new Scene3DHeightFog(new Scene3DAssetRef("scene", 10), 3001, NumericsMatrix4x4.Identity, [boxA]);

        // Inside volume -> weight 1
        var inside = singleFog.SelectVolume(new NumericsVector3(1f, 0.5f, -0.5f));
        Assert.Same(boxA, inside.Volume);
        Assert.Equal(1f, inside.Weight, precision: 5);

        // On box surface -> weight 1
        var boundary = singleFog.SelectVolume(new NumericsVector3(2f, 0f, 0f));
        Assert.Same(boxA, boundary.Volume);
        Assert.Equal(1f, boundary.Weight, precision: 5);

        // Smooth fade interpolation at 25%, 50%, 75% through FadeDistance
        var quarter = singleFog.SelectVolume(new NumericsVector3(3f, 0f, 0f));
        var half = singleFog.SelectVolume(new NumericsVector3(4f, 0f, 0f));
        var threeQuarter = singleFog.SelectVolume(new NumericsVector3(5f, 0f, 0f));
        Assert.Equal(0.75f, quarter.Weight, precision: 5);
        Assert.Equal(0.50f, half.Weight, precision: 5);
        Assert.Equal(0.25f, threeQuarter.Weight, precision: 5);

        // Verify blended fog parameters at midpoint
        var blendedColor = NumericsVector4.Lerp(globalValues["AHF_FogColorStart"], half.Volume!.Values["AHF_FogColorStart"], half.Weight);
        var blendedIntensity = NumericsVector4.Lerp(globalValues["AHF_FogIntensity"], half.Volume.Values["AHF_FogIntensity"], half.Weight);
        var blendedHeight = NumericsVector4.Lerp(globalValues["AHF_FogHeightStart"], half.Volume.Values["AHF_FogHeightStart"], half.Weight);
        var blendedDist = NumericsVector4.Lerp(globalValues["AHF_FogDistanceEnd"], half.Volume.Values["AHF_FogDistanceEnd"], half.Weight);
        Assert.Equal(new NumericsVector4(0.5f, 0.2f, 0.5f, 1f), blendedColor);
        Assert.Equal(0.5f, blendedIntensity.X, precision: 5);
        Assert.Equal(6f, blendedHeight.X, precision: 5);
        Assert.Equal(60f, blendedDist.X, precision: 4);

        // Outside FadeDistance -> weight 0, null volume
        var outside = singleFog.SelectVolume(new NumericsVector3(6.01f, 0f, 0f));
        Assert.Null(outside.Volume);
        Assert.Equal(0f, outside.Weight);

        // 2. Rotated + non-uniformly scaled volume: rotated 45 deg around Y, long local X extent = 4, short local Z extent = 1
        var rot45 = NumericsQuaternion.CreateFromAxisAngle(NumericsVector3.UnitY, MathF.PI / 4f);
        var rotatedBox = new Scene3DHeightFogVolume(
            new Scene3DVolumeCollider(new NumericsVector3(10f, 0f, 0f), rot45, new NumericsVector3(4f, 2f, 1f), 0f),
            FadeDistance: 5f,
            Values: volumeAValues);
        var rotatedFog = new Scene3DHeightFog(new Scene3DAssetRef("scene", 11), 3001, NumericsMatrix4x4.Identity, [rotatedBox]);

        // Transform local axis vectors to world space to test exact OBB orientation & anisotropic scale
        var localXAxis = NumericsVector3.Transform(NumericsVector3.UnitX, rot45);
        var localZAxis = NumericsVector3.Transform(NumericsVector3.UnitZ, rot45);

        // 3.5 units along rotated long X axis is strictly inside (extent = 4) -> weight 1
        var alongLongAxis = rotatedFog.SelectVolume(new NumericsVector3(10f, 0f, 0f) + localXAxis * 3.5f);
        Assert.Same(rotatedBox, alongLongAxis.Volume);
        Assert.Equal(1f, alongLongAxis.Weight, precision: 5);

        // 3.5 units along rotated short Z axis is 2.5 units outside (extent = 1, fade = 5) -> weight 0.5
        var alongShortAxis = rotatedFog.SelectVolume(new NumericsVector3(10f, 0f, 0f) + localZAxis * 3.5f);
        Assert.Same(rotatedBox, alongShortAxis.Volume);
        Assert.Equal(0.5f, alongShortAxis.Weight, precision: 4);

        // 3. Multiple overlapping volumes: nearest volume wins cleanly as camera transitions
        var boxB = new Scene3DHeightFogVolume(
            new Scene3DVolumeCollider(new NumericsVector3(6f, 0f, 0f), NumericsQuaternion.Identity, new NumericsVector3(1f, 1f, 1f), 0f),
            FadeDistance: 4f,
            Values: volumeBValues);
        var multiFog = new Scene3DHeightFog(new Scene3DAssetRef("scene", 12), 3001, NumericsMatrix4x4.Identity, [boxA, boxB]);

        // At x=3.0: dist to boxA edge (x=2) is 1.0; dist to boxB edge (x=5) is 2.0 -> boxA wins with weight 0.75
        var closerToA = multiFog.SelectVolume(new NumericsVector3(3f, 0f, 0f));
        Assert.Same(boxA, closerToA.Volume);
        Assert.Equal(0.75f, closerToA.Weight, precision: 5);

        // At x=4.0: dist to boxA edge (x=2) is 2.0; dist to boxB edge (x=5) is 1.0 -> boxB wins with weight 0.75
        var closerToB = multiFog.SelectVolume(new NumericsVector3(4f, 0f, 0f));
        Assert.Same(boxB, closerToB.Volume);
        Assert.Equal(0.75f, closerToB.Weight, precision: 5);

        // Inside boxB at x=6.0 -> boxB wins with weight 1.0
        var insideB = multiFog.SelectVolume(new NumericsVector3(6f, 0f, 0f));
        Assert.Same(boxB, insideB.Volume);
        Assert.Equal(1f, insideB.Weight, precision: 5);
    }

    [Fact]
    public void HeightFogOverride_LiveGpuBlendingAndCameraRelativePlacement_TracksEyeAndBlendsUniforms()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        const float nearPlane = 0.5f;
        const float farPlane = 100f;

        var globalVectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["AHF_FogColorStart"] = new(0.10f, 0.25f, 0.90f, 1.0f),
            ["AHF_FogIntensity"] = new(0.50f, 0f, 0f, 0f),
            ["AHF_FogHeightStart"] = new(0.0f, 0f, 0f, 0f),
            ["AHF_FogDistanceEnd"] = new(100.0f, 0f, 0f, 0f)
        };
        var overrideVectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["AHF_FogColorStart"] = new(0.90f, 0.15f, 0.10f, 1.0f),
            ["AHF_FogIntensity"] = new(0.90f, 0f, 0f, 0f),
            ["AHF_FogHeightStart"] = new(10.0f, 0f, 0f, 0f),
            ["AHF_FogDistanceEnd"] = new(20.0f, 0f, 0f, 0f)
        };

        var basisRotation = NumericsMatrix4x4.CreateRotationY(MathF.PI * 0.5f);
        var overrideVolume = new Scene3DHeightFogVolume(
            new Scene3DVolumeCollider(new NumericsVector3(20f, 0f, 0f), NumericsQuaternion.Identity, new NumericsVector3(2f, 2f, 2f), 0f),
            FadeDistance: 4f,
            Values: overrideVectors);
        var heightFog = new Scene3DHeightFog(
            new Scene3DAssetRef("synthetic_scene", 77),
            RenderQueue: 3001,
            CameraRelativeBasis: basisRotation,
            Volumes: [overrideVolume]);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            ShaderVectors = globalVectors,
            HeightFog = heightFog
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var fogVs = HdrpDxbc.BuildWorldTransformVsStage();
        var fogPs = HdrpDxbc.BuildHeightFogSamplePsStage();
        var fogPass = new SyntheticPassDef("HeightFog", "ForwardOnly", [([], fogVs)], [([], fogPs)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RenderPipeline"] = "HDRenderPipeline",
                ["Queue"] = "Transparent"
            },
            "",
            [fogPass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/AtmosphericHeightFog", [sub]);
        var fogScene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepareOptions);
        Assert.True(fogScene.HasHeightFogVolumes);

        using var countingDevice = new CountingPreviewDevice(CreateD3D11Device());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(countingDevice);
        renderer.AddMaterial(1, fogScene);
        AddUnitCubeMesh(renderer, meshKey: 1);

        // Deliberately place the draw's original WorldUnity far away; PlaceHeightFog must relocate it to eye with scale (far - 1) * basis.
        var staleWorld = NumericsMatrix4x4.CreateTranslation(500f, -500f, 500f);
        var fogDraw = new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: staleWorld, ViewDepth: 0f, HeightFog: heightFog);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        (Scene3DShaderFrame Frame, NumericsMatrix4x4 UploadedWorld, NumericsVector4[] UploadedFogCb) RenderAtEyeUnity(NumericsVector3 eyeUnity)
        {
            // ConvertSceneCamera negates X when converting RH -> Unity LH; negate X here so final eye == eyeUnity.
            var cam = new FreeFlyCameraState
            {
                Position = new NumericsVector3(-eyeUnity.X, eyeUnity.Y, eyeUnity.Z),
                PitchRadians = 0f,
                YawRadians = MathF.PI,
                NearPlane = nearPlane,
                FarPlane = farPlane
            };
            var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
                cam.ComputeViewMatrix(),
                cam.ComputeProjectionMatrix(1f),
                cam.Position);
            Assert.Equal(eyeUnity, eye);

            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, cam.Position);
            countingDevice.ResetCounts();
            var frame = renderer.Render([fogDraw], view, proj, eye, size, size, 0f,
                CancellationToken.None, renderOptions, lighting, cam.NearPlane, cam.FarPlane);

            // Vertex CB slot 1 is UnityPerDraw (64 bytes = unity_ObjectToWorld), Pixel CB slot 0 is FogGlobals (64 bytes = 4 AHF vectors).
            byte[] vsDrawCb = Assert.Single(countingDevice.LastDrawVertexConstantBuffers, kv => kv.Key == 1).Value;
            byte[] psFogCb = Assert.Single(countingDevice.LastDrawPixelConstantBuffers, kv => kv.Key == 0).Value;
            var uploadedWorld = MemoryMarshal.Read<NumericsMatrix4x4>(vsDrawCb);
            var uploadedFog = MemoryMarshal.Cast<byte, NumericsVector4>(psFogCb).ToArray();
            return (frame, uploadedWorld, uploadedFog);
        }

        // 1. Camera at origin (outside volume, weight 0)
        var (originFrame, originWorld, originCb) = RenderAtEyeUnity(NumericsVector3.Zero);
        var expectedOriginWorld = NumericsMatrix4x4.CreateScale(farPlane - 1f) * basisRotation;
        expectedOriginWorld.Translation = NumericsVector3.Zero;
        AssertMatrixNearEqual(expectedOriginWorld, originWorld, tolerance: 1e-3f);
        Assert.Equal(globalVectors["AHF_FogColorStart"], originCb[0]);
        Assert.Equal(globalVectors["AHF_FogIntensity"], originCb[1]);

        var originPixel = ReadPixel(originFrame.RgbaPixels, size, size / 2, size / 2);
        Assert.True(originPixel.B > 100 && originPixel.B > originPixel.R + 40,
            $"Expected global blue height fog at origin, got {originPixel}.");

        // 2. Large camera translation (still outside volume, weight 0): fog mesh must track eye and preserve identical contribution!
        var farEye = new NumericsVector3(-120f, 45f, -260f);
        var (translatedFrame, translatedWorld, translatedCb) = RenderAtEyeUnity(farEye);
        var expectedTranslatedWorld = NumericsMatrix4x4.CreateScale(farPlane - 1f) * basisRotation;
        expectedTranslatedWorld.Translation = farEye;
        AssertMatrixNearEqual(expectedTranslatedWorld, translatedWorld, tolerance: 1e-3f);
        Assert.Equal(originCb, translatedCb);
        Assert.Equal(0, CountDifferingPixels(originFrame.RgbaPixels, translatedFrame.RgbaPixels));

        // 3. Camera halfway through FadeDistance (box edge x=18, fade=4 -> eye x=16, weight=0.5)
        var (halfFrame, _, halfCb) = RenderAtEyeUnity(new NumericsVector3(16f, 0f, 0f));
        AssertVector4NearEqual(NumericsVector4.Lerp(globalVectors["AHF_FogColorStart"], overrideVectors["AHF_FogColorStart"], 0.5f), halfCb[0]);
        AssertVector4NearEqual(NumericsVector4.Lerp(globalVectors["AHF_FogIntensity"], overrideVectors["AHF_FogIntensity"], 0.5f), halfCb[1]);
        AssertVector4NearEqual(NumericsVector4.Lerp(globalVectors["AHF_FogHeightStart"], overrideVectors["AHF_FogHeightStart"], 0.5f), halfCb[2]);
        AssertVector4NearEqual(NumericsVector4.Lerp(globalVectors["AHF_FogDistanceEnd"], overrideVectors["AHF_FogDistanceEnd"], 0.5f), halfCb[3]);

        // 4. Camera inside volume (eye x=20, weight=1.0)
        var (insideFrame, _, insideCb) = RenderAtEyeUnity(new NumericsVector3(20f, 0f, 0f));
        AssertVector4NearEqual(overrideVectors["AHF_FogColorStart"], insideCb[0]);
        AssertVector4NearEqual(overrideVectors["AHF_FogIntensity"], insideCb[1]);
        AssertVector4NearEqual(overrideVectors["AHF_FogHeightStart"], insideCb[2]);
        AssertVector4NearEqual(overrideVectors["AHF_FogDistanceEnd"], insideCb[3]);

        var halfPixel = ReadPixel(halfFrame.RgbaPixels, size, size / 2, size / 2);
        var insidePixel = ReadPixel(insideFrame.RgbaPixels, size, size / 2, size / 2);

        Assert.True(insidePixel.R > 120 && insidePixel.R > insidePixel.B + 60,
            $"Expected pure override red height fog inside volume, got {insidePixel}.");
        Assert.True(halfPixel.R > originPixel.R + 30 && halfPixel.R < insidePixel.R - 15,
            $"Expected smooth midpoint R blend: origin={originPixel}, half={halfPixel}, inside={insidePixel}.");
        Assert.True(halfPixel.B < originPixel.B - 10 && halfPixel.B > insidePixel.B + 30,
            $"Expected smooth midpoint B blend: origin={originPixel}, half={halfPixel}, inside={insidePixel}.");
    }

    // -------------------------------------------------------------------------
    // 3. HdrpLightTiles Projection, 6-Plane Reversed-Z Frustum Culling & Moving-Camera Rebuild (>64 Lights)
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpLightTiles_TryProject_ProjectsExactBoundsCullsSixReversedZPlanesAndHandlesEyeOverlap()
    {
        const int width = 128;
        const int height = 128;
        const float near = 0.5f;
        const float far = 50f;

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 10f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 60f,
            NearPlane = near,
            FarPlane = far
        };
        var (view, reversedProj, eye) = ShaderPreviewRenderer.ConvertSceneCameraReversedZ(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position,
            near,
            far);
        var viewProj = view * reversedProj;
        var grid = new HdrpLightTiles(width, height, in viewProj);

        Assert.Equal(64, grid.Count);
        Assert.Equal(new HdrpLightTiles.Bounds(0, 0, 7, 7), grid.FullScreen);

        // 1. Small point light centered in frustum (eye at z=10 looking -Z -> center at (0, 0, 0), radius 0.25)
        Assert.True(grid.TryProject(new NumericsVector3(0f, 0f, 0f), 0.25f, out var centerBounds));
        Assert.NotEqual(grid.FullScreen, centerBounds);
        Assert.True(centerBounds.Left <= 3 && centerBounds.Right >= 4 && centerBounds.Top <= 3 && centerBounds.Bottom >= 4,
            $"Expected center light bounds around tiles (3..4, 3..4), got {centerBounds}.");
        Assert.True(centerBounds.Right - centerBounds.Left <= 3 && centerBounds.Bottom - centerBounds.Top <= 3,
            $"Expected tight center bounds, got {centerBounds}.");

        // 2. Off-center lights in all four quadrants map to exact expected 16x16 pixel tiles
        (NumericsVector3 Pos, string Label)[] quadrantLights =
        [
            (new NumericsVector3(-3.0f, 3.0f, 0f), "TopLeft"),
            (new NumericsVector3(3.0f, 3.0f, 0f), "TopRight"),
            (new NumericsVector3(-3.0f, -3.0f, 0f), "BottomLeft"),
            (new NumericsVector3(3.0f, -3.0f, 0f), "BottomRight")
        ];
        foreach (var (pos, label) in quadrantLights)
        {
            Assert.True(grid.TryProject(pos, 0.2f, out var b), $"Expected {label} light to be visible.");
            var (px, py) = ProjectWorldToPixel(pos, view, reversedProj, width, height);
            int expectedTileX = Math.Clamp(px / 16, 0, 7);
            int expectedTileY = Math.Clamp(py / 16, 0, 7);
            Assert.True(expectedTileX >= b.Left && expectedTileX <= b.Right,
                $"{label}: expected tileX {expectedTileX} inside [{b.Left}, {b.Right}].");
            Assert.True(expectedTileY >= b.Top && expectedTileY <= b.Bottom,
                $"{label}: expected tileY {expectedTileY} inside [{b.Top}, {b.Bottom}].");
        }

        // 3. 6-plane Reversed-Z frustum culling
        // Behind camera (eye is at z=10, looking toward -Z)
        Assert.False(grid.TryProject(new NumericsVector3(0f, 0f, 20f), 1.0f, out _));
        // Beyond Reversed-Z far plane (far=50 from z=10 -> far plane at z=-40)
        Assert.False(grid.TryProject(new NumericsVector3(0f, 0f, -45f), 1.0f, out _));
        // Just inside Reversed-Z far plane (sphere at z=-39.5 with radius 1 crosses into frustum)
        Assert.True(grid.TryProject(new NumericsVector3(0f, 0f, -39.5f), 1.0f, out _));
        // Outside left, right, bottom, top frustum planes (at z=0, half-extent = 10 * tan(30deg) ~= 5.77)
        Assert.False(grid.TryProject(new NumericsVector3(-12f, 0f, 0f), 1.0f, out _));
        Assert.False(grid.TryProject(new NumericsVector3(12f, 0f, 0f), 1.0f, out _));
        Assert.False(grid.TryProject(new NumericsVector3(0f, -12f, 0f), 1.0f, out _));
        Assert.False(grid.TryProject(new NumericsVector3(0f, 12f, 0f), 1.0f, out _));

        // 4. Light sphere overlapping camera eye returns FullScreen
        Assert.True(grid.TryProject(eye, 1.5f, out var eyeBounds));
        Assert.Equal(grid.FullScreen, eyeBounds);
        Assert.True(grid.TryProject(eye + new NumericsVector3(0f, 0f, -0.5f), 2.0f, out var nearEyeBounds));
        Assert.Equal(grid.FullScreen, nearEyeBounds);
    }

    [Fact]
    public void HdrpLightTiles_Include_PopulatesMultiWordBitmasksFor256LightsWithZeroBleed()
    {
        // 192x144 -> 12x9 = 108 tiles (exercises both SIMD Vector<uint> spans and scalar tail).
        const int width = 192;
        const int height = 144;
        const int columns = 12;
        const int rows = 9;
        const int tileCount = columns * rows;
        const int lightCount = 256;
        const int wordCount = (lightCount + 31) / 32;

        var identity = NumericsMatrix4x4.Identity;
        var grid = new HdrpLightTiles(width, height, in identity);
        Assert.Equal(tileCount, grid.Count);

        var assignedBounds = new HdrpLightTiles.Bounds[lightCount];
        var masks = new uint[wordCount * tileCount];

        for (int light = 0; light < lightCount; light++)
        {
            HdrpLightTiles.Bounds b = (light % 5) switch
            {
                0 => new(light % columns, (light / columns) % rows, light % columns, (light / columns) % rows), // 1x1 single tile
                1 => new(0, light % rows, columns - 1, Math.Min(rows - 1, (light % rows) + 1)), // full-row span (SIMD fast path)
                2 => new(1, 1, columns - 2, rows - 2), // wide interior span (SIMD + scalar tail)
                3 => new((light * 3) % (columns - 2), (light * 2) % (rows - 2), ((light * 3) % (columns - 2)) + 2, ((light * 2) % (rows - 2)) + 2),
                _ => grid.FullScreen
            };
            assignedBounds[light] = b;

            int wordOffset = (light >> 5) * tileCount;
            uint bit = 1u << (light & 31);
            grid.Include(masks.AsSpan(wordOffset, tileCount), b, bit);
        }

        // Exhaustively verify every (light, tile) pair across all 8 words and 108 tiles: zero missing bits, zero bleed.
        for (int light = 0; light < lightCount; light++)
        {
            var b = assignedBounds[light];
            int wordOffset = (light >> 5) * tileCount;
            uint bit = 1u << (light & 31);

            for (int ty = 0; ty < rows; ty++)
            {
                for (int tx = 0; tx < columns; tx++)
                {
                    bool expected = tx >= b.Left && tx <= b.Right && ty >= b.Top && ty <= b.Bottom;
                    bool actual = (masks[wordOffset + ty * columns + tx] & bit) != 0;
                    Assert.Equal(expected, actual);
                }
            }
        }
    }

    [Fact]
    public void HdrpDeferredScene_Over64PunctualLights_MovingCameraAndDynamicSliceShrinkGrow()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var planeScene = PrepareHdrpLitPlaneMaterial("Synthetic/HdrpManyLightsPlane", prepareOptions);

        // Build 130 deterministic punctual lights arranged on a grid in front of the z=0 receiver plane.
        // Indices 0..63 are warm green/red, indices 64..95 include strong blue contributors so word 2 is visibly verified on GPU.
        var allLights = new Scene3DLightInfo[130];
        for (int i = 0; i < allLights.Length; i++)
        {
            int gx = i % 10;
            int gy = (i / 10) % 10;
            float x = (gx - 4.5f) * 0.45f;
            float y = (gy - 4.5f) * 0.45f;
            float z = 0.55f + (i / 100) * 0.15f;
            NumericsVector3 color = i < 64
                ? new NumericsVector3(0.25f, 0.85f, 0.05f)
                : i < 96
                    ? new NumericsVector3(0.10f, 0.20f, 1.00f)
                    : new NumericsVector3(1.00f, 0.65f, 0.10f);
            float intensity = i < 64 ? 0.35f : 0.90f;
            allLights[i] = new Scene3DLightInfo(
                Name: $"Point_{i}",
                Kind: LightType.Point,
                DirectionOrPositionRH: new NumericsVector3(x, y, z),
                ColorRgb: color,
                Intensity: intensity,
                Range: 1.6f,
                IsEnabled: true);
        }

        var cameraA = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4.5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 60f
        };
        var cameraB = new FreeFlyCameraState
        {
            Position = new NumericsVector3(1.2f, 0.4f, 4.2f),
            PitchRadians = -0.08f,
            YawRadians = MathF.PI - 0.22f,
            NearPlane = 0.2f,
            FarPlane = 60f
        };
        var cameraC = new FreeFlyCameraState
        {
            Position = new NumericsVector3(-1.0f, -0.5f, 3.8f),
            PitchRadians = 0.10f,
            YawRadians = MathF.PI + 0.20f,
            NearPlane = 0.2f,
            FarPlane = 60f
        };

        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var planeDraw = new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(4f, 4f, 1f), ViewDepth: 4.5f);

        Scene3DShaderFrame RenderLights(ShaderPreviewRenderer.SceneRenderer r, FreeFlyCameraState cam, int lightCount)
        {
            var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
                cam.ComputeViewMatrix(),
                cam.ComputeProjectionMatrix(1f),
                cam.Position);
            var subset = new List<Scene3DLightInfo>(allLights[..lightCount]);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights(subset, env), true, env, cam.Position);
            return r.Render([planeDraw], view, proj, eye, size, size, 0f,
                CancellationToken.None, renderOptions, lighting, cam.NearPlane, cam.FarPlane);
        }

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, planeScene);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Frame 0: 96 lights (3 bitmask words) at Camera A, compared against 64 lights to prove word 2 (>64 lights) contributes!
        var frame64A = RenderLights(renderer, cameraA, 64);
        var frame96A = RenderLights(renderer, cameraA, 96);
        int diff64Vs96 = CountDifferingPixels(frame64A.RgbaPixels, frame96A.RgbaPixels);
        Assert.True(diff64Vs96 > 1000, $"Expected >64 lights (word 2) to visibly illuminate scene, diff={diff64Vs96}px.");

        // Moving camera frames must update lighting reproducibly, and returning to Camera A must match Frame 0 identically.
        var frame96B = RenderLights(renderer, cameraB, 96);
        var frame96C = RenderLights(renderer, cameraC, 96);
        var frame96ReturnA = RenderLights(renderer, cameraA, 96);

        Assert.True(CountDifferingPixels(frame96A.RgbaPixels, frame96B.RgbaPixels) > 1000);
        Assert.True(CountDifferingPixels(frame96A.RgbaPixels, frame96C.RgbaPixels) > 1000);
        Assert.True(CountDifferingPixels(frame96B.RgbaPixels, frame96C.RgbaPixels) > 1000);
        Assert.Equal(0, CountDifferingPixels(frame96A.RgbaPixels, frame96ReturnA.RgbaPixels));

        // Dynamic StructuredShaderResource partial-slice shrink & grow on the SAME renderer: 96 -> 12 -> 80 -> 130 -> 96
        var frame12Shrunk = RenderLights(renderer, cameraA, 12);
        var frame80Regrown = RenderLights(renderer, cameraA, 80);
        var frame130Resized = RenderLights(renderer, cameraA, 130);
        var frame96Final = RenderLights(renderer, cameraA, 96);

        Assert.True(CountDifferingPixels(frame96A.RgbaPixels, frame12Shrunk.RgbaPixels) > 1000);
        Assert.True(CountDifferingPixels(frame12Shrunk.RgbaPixels, frame80Regrown.RgbaPixels) > 1000);
        Assert.True(CountDifferingPixels(frame80Regrown.RgbaPixels, frame130Resized.RgbaPixels) > 500);
        Assert.Equal(0, CountDifferingPixels(frame96A.RgbaPixels, frame96Final.RgbaPixels));

        var frame96Cached = RenderLights(renderer, cameraA, 96);
        var frameUnlit = RenderLights(renderer, cameraA, 0);
        var frame96Restored = RenderLights(renderer, cameraA, 96);

        int cachedDifference = CountDifferingPixels(frame96A.RgbaPixels, frame96Cached.RgbaPixels);
        int removedDifference = CountDifferingPixels(frame96A.RgbaPixels, frameUnlit.RgbaPixels);
        int restoredDifference = CountDifferingPixels(frame96A.RgbaPixels, frame96Restored.RgbaPixels);
        _output.WriteLine($"HDRP fixed-camera light pixels: cached 96 {cachedDifference}, 96 to 0 {removedDifference}, 96 to 0 to 96 {restoredDifference}.");
        Assert.Equal(0, cachedDifference);
        Assert.True(removedDifference > 0);
        Assert.Equal(0, restoredDifference);

        // Cross-check the shrunk (12) and regrown (80) dynamic-slice frames against a fresh SceneRenderer (0px corruption).
        using var referenceRenderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        referenceRenderer.AddMaterial(1, planeScene);
        AddUnitQuadMesh(referenceRenderer, meshKey: 1);
        var fresh12 = RenderLights(referenceRenderer, cameraA, 12);
        var fresh80 = RenderLights(referenceRenderer, cameraA, 80);

        Assert.Equal(0, CountDifferingPixels(fresh12.RgbaPixels, frame12Shrunk.RgbaPixels));
        Assert.Equal(0, CountDifferingPixels(fresh80.RgbaPixels, frame80Regrown.RgbaPixels));
    }

    // -------------------------------------------------------------------------
    // 4. TextureCubeArray (dimension = 6) & HDRP _SkyTexture / _EnvCubemapTextures Default Binding
    // -------------------------------------------------------------------------

    [Fact]
    public void TextureCubeArray_LiveD3D11UploadAndSampling_ReturnsDistinctColorsPerCubeSlice()
    {
        Assert.Equal(6, (int)ShaderPreviewTextureDimension.TextureCubeArray);

        if (!IsD3D11Available())
        {
            return;
        }

        const int texSize = 4;
        const int rtSize = 32;
        const int faceBytes = texSize * texSize * 4;
        var pixels = new byte[faceBytes * 12]; // 2 cubes * 6 faces = 12 array slices

        // Cube 0 (slices 0..5): +X face (0) = Orange-Red, other faces (incl. +Z = 4) = Pure Red
        FillFace(pixels, slice: 0, faceBytes, r: 250, g: 120, b: 10, a: 255);
        for (int f = 1; f < 6; f++)
        {
            FillFace(pixels, slice: f, faceBytes, r: 240, g: 20, b: 20, a: 255);
        }

        // Cube 1 (slices 6..11): +X face (6) = Cyan, other faces (incl. +Z = 10) = Pure Blue
        FillFace(pixels, slice: 6, faceBytes, r: 10, g: 220, b: 245, a: 255);
        for (int f = 7; f < 12; f++)
        {
            FillFace(pixels, slice: f, faceBytes, r: 20, g: 40, b: 240, a: 255);
        }

        var cubeArrayTexture = new ShaderPreviewTexture(
            Width: texSize,
            Height: texSize,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: pixels,
            Filter: 0,
            Wrap: 1,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 12,
            Dimension: ShaderPreviewTextureDimension.TextureCubeArray);

        using var device = CreateD3D11Device();
        using var scope = device.EnterContextScope();

        var uploaded = ShaderPreviewRenderer.UploadTexture(device, cubeArrayTexture, "_EnvCubemapTextures");
        var rt = device.CreateTexture(new PreviewTextureDesc(
            rtSize, rtSize, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        var (vb, ib) = CreateFullscreenQuad(device);
        var cb = device.CreateBuffer<NumericsVector4>([new NumericsVector4(0f, 0f, 1f, 0f)], PreviewBufferKind.Constant, mutable: true);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(HdrpDxbc.BuildFullscreenPassVs(), [], []),
            Fragment: new ShaderPreviewStage(HdrpDxbc.BuildSampleCubeArrayPs(), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 4)],
            VertexStride: 16,
            ColorTargetCount: 1));

        (byte R, byte G, byte B, byte A) SampleSlice(NumericsVector4 dirAndSlice)
        {
            device.UpdateBuffer<NumericsVector4>(cb, [dirAndSlice]);
            device.ClearColor(rt, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, rtSize, rtSize));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, uploaded.Image);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, uploaded.Sampler);
            device.DrawIndexed(6);
            byte[] readback = device.ReadPixels(rt, rtSize, rtSize, PreviewTextureFormat.Rgba8Unorm);
            return ReadPixel(readback, rtSize, rtSize / 2, rtSize / 2);
        }

        var cube0PosZ = SampleSlice(new NumericsVector4(0f, 0f, 1f, 0f));
        var cube1PosZ = SampleSlice(new NumericsVector4(0f, 0f, 1f, 1f));
        var cube0PosX = SampleSlice(new NumericsVector4(1f, 0f, 0f, 0f));
        var cube1PosX = SampleSlice(new NumericsVector4(1f, 0f, 0f, 1f));

        Assert.True(cube0PosZ.R > 220 && cube0PosZ.G < 40 && cube0PosZ.B < 40, $"Cube 0 +Z expected red, got {cube0PosZ}.");
        Assert.True(cube1PosZ.B > 220 && cube1PosZ.R < 40 && cube1PosZ.G < 60, $"Cube 1 +Z expected blue, got {cube1PosZ}.");
        Assert.True(cube0PosX.R > 230 && cube0PosX.G is >= 100 and <= 140 && cube0PosX.B < 30, $"Cube 0 +X expected orange-red, got {cube0PosX}.");
        Assert.True(cube1PosX.R < 30 && cube1PosX.G > 200 && cube1PosX.B > 225, $"Cube 1 +X expected cyan, got {cube1PosX}.");
    }

    [Fact]
    public void HdrpRenderPipelineProvider_ProvidesCubeArrayDefaultsForSkyAndEnvCubemap_WithoutSoftFallbacks()
    {
        var provider = HdrpRenderPipelineProvider.Instance;
        Assert.False(provider.AllowSoftUniformFallbacks);

        var skyDefault = provider.TryProvideDefaultTexture(
            "_SkyTexture", ShaderPreviewTextureDimension.TextureCubeArray, NumericsVector3.Zero, reversedZ: true);
        var envDefault = provider.TryProvideDefaultTexture(
            "_EnvCubemapTextures", ShaderPreviewTextureDimension.TextureCubeArray, NumericsVector3.Zero, reversedZ: true);
        var unknownDefault = provider.TryProvideDefaultTexture(
            "_UnrelatedCubeArray", ShaderPreviewTextureDimension.TextureCubeArray, NumericsVector3.Zero, reversedZ: true);

        Assert.NotNull(skyDefault);
        Assert.Equal(ShaderPreviewTextureDimension.TextureCubeArray, skyDefault!.Dimension);
        Assert.Equal(6, skyDefault.ArraySize);
        Assert.Equal(24, skyDefault.Pixels.Length);

        Assert.NotNull(envDefault);
        Assert.Equal(ShaderPreviewTextureDimension.TextureCubeArray, envDefault!.Dimension);
        Assert.Equal(6, envDefault.ArraySize);
        Assert.Equal(24, envDefault.Pixels.Length);

        Assert.Null(unknownDefault);

        // End-to-end preparation & live D3D11 render of an HDRP shader sampling both default TextureCubeArray bindings
        var vertex = HdrpDxbc.BuildCameraRelativeVsStage();
        var fragment = new ShaderPreviewStage(
            HdrpDxbc.BuildHdrpSkyAndEnvCubeArrayPs(),
            [],
            [
                new ShaderPreviewTextureBinding("_SkyTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.TextureCubeArray),
                new ShaderPreviewTextureBinding("_EnvCubemapTextures", Slot: 1, SamplerSlot: 0, ShaderPreviewTextureDimension.TextureCubeArray)
            ]);
        var pass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], vertex)], [([], fragment)]);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        var reader = new SyntheticShaderPreviewReader("HDRP/SyntheticCubeArrayBindings", [sub]);

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.Hdrp, scene.PipelineKind);
        Assert.True(scene.Textures.TryGetValue("_SkyTexture", out var preparedSky));
        Assert.True(scene.Textures.TryGetValue("_EnvCubemapTextures", out var preparedEnv));
        Assert.Equal(ShaderPreviewTextureDimension.TextureCubeArray, preparedSky.Dimension);
        Assert.Equal(6, preparedSky.ArraySize);
        Assert.Equal(ShaderPreviewTextureDimension.TextureCubeArray, preparedEnv.Dimension);
        Assert.Equal(6, preparedEnv.ArraySize);

        if (!IsD3D11Available())
        {
            return;
        }

        using var device = CreateD3D11Device();
        using var previewRenderer = new ShaderPreviewRenderer(scene, device);
        var frame = previewRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        int center = ((frame.Height / 2) * frame.Width + (frame.Width / 2)) * 4;
        // Shader adds green (0, 0.85, 0) to sampled black defaults so sphere renders green cleanly.
        Assert.True(frame.RgbaPixels[center + 1] > 100,
            $"Expected live HDRP TextureCubeArray default draw to render green sphere, got ({frame.RgbaPixels[center]},{frame.RgbaPixels[center + 1]},{frame.RgbaPixels[center + 2]}).");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(-6)]
    public void D3D11PreviewDevice_TextureCubeArray_RejectsInvalidArraySizes(int invalidArraySize)
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = CreateD3D11Device();
        using var scope = device.EnterContextScope();

        var desc = new PreviewTextureDesc(
            Width: 2,
            Height: 2,
            Format: PreviewTextureFormat.Rgba8Unorm,
            Usage: PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
            MipLevels: 1,
            ArraySize: invalidArraySize);

        Assert.Throws<ArgumentOutOfRangeException>(() => device.CreateTexture(desc));

        if (invalidArraySize > 0)
        {
            var tex = new ShaderPreviewTexture(
                1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false,
                new byte[4 * invalidArraySize], 0, 1, 1, 0f,
                ArraySize: invalidArraySize,
                Dimension: ShaderPreviewTextureDimension.TextureCubeArray);
            Assert.Throws<InvalidDataException>(() => ShaderPreviewRenderer.UploadTexture(device, tex, "_InvalidCubeArray"));
        }
    }

    // -------------------------------------------------------------------------
    // 5. Dynamic StructuredShaderResource Partial-Slice UpdateBuffer (live D3D11 GPU)
    // -------------------------------------------------------------------------

    [Fact]
    public void D3D11PreviewDevice_DynamicStructuredBuffer_SupportsPartialSliceShrinkGrowAndRejectsOversize()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int rtSize = 32;
        const int stride = 16; // sizeof(Vector4)

        using var device = CreateD3D11Device();
        using var scope = device.EnterContextScope();

        var initialElements = new NumericsVector4[64];
        initialElements[0] = new NumericsVector4(1f, 0f, 0f, 1f);
        initialElements[3] = new NumericsVector4(0f, 1f, 0f, 1f);
        initialElements[31] = new NumericsVector4(0f, 0f, 1f, 1f);
        initialElements[63] = new NumericsVector4(1f, 1f, 0f, 1f); // Yellow

        var dynamicSb = device.CreateBuffer(
            MemoryMarshal.AsBytes(initialElements.AsSpan()),
            PreviewBufferKind.StructuredShaderResource,
            mutable: true,
            structureStride: stride);
        var immutableSb = device.CreateBuffer(
            MemoryMarshal.AsBytes(initialElements.AsSpan(0, 4)),
            PreviewBufferKind.StructuredShaderResource,
            mutable: false,
            structureStride: stride);

        Assert.True(device.IsBufferDynamic(dynamicSb));
        Assert.False(device.IsBufferDynamic(immutableSb));

        var rt = device.CreateTexture(new PreviewTextureDesc(
            rtSize, rtSize, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var (vb, ib) = CreateFullscreenQuad(device);
        var indexCb = device.CreateBuffer<uint>([0u, 0u, 0u, 0u], PreviewBufferKind.Constant, mutable: true);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(HdrpDxbc.BuildFullscreenPassVs(), [], []),
            Fragment: new ShaderPreviewStage(HdrpDxbc.BuildStructuredBufferElementPs(stride), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 4)],
            VertexStride: 16,
            ColorTargetCount: 1));

        (byte R, byte G, byte B, byte A) DrawElement(uint elementIndex)
        {
            device.UpdateBuffer<uint>(indexCb, [elementIndex, 0u, 0u, 0u]);
            device.ClearColor(rt, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, rtSize, rtSize));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, indexCb);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, dynamicSb);
            device.DrawIndexed(6);
            byte[] readback = device.ReadPixels(rt, rtSize, rtSize, PreviewTextureFormat.Rgba8Unorm);
            return ReadPixel(readback, rtSize, rtSize / 2, rtSize / 2);
        }

        // Initial 64-element upload: element 63 is yellow
        var initial63 = DrawElement(63);
        Assert.True(initial63.R > 220 && initial63.G > 220 && initial63.B < 25, $"Expected yellow at [63], got {initial63}.");

        // Shrink active slice to 4 elements (64 bytes into 1024-byte dynamic buffer)
        NumericsVector4[] smallSlice =
        [
            new(0f, 1f, 1f, 1f), // Cyan
            new(0.5f, 0.5f, 0.5f, 1f),
            new(0.25f, 0.25f, 0.25f, 1f),
            new(1f, 0f, 1f, 1f)  // Magenta
        ];
        device.UpdateBuffer(dynamicSb, MemoryMarshal.AsBytes(smallSlice.AsSpan()));

        var shrunk0 = DrawElement(0);
        var shrunk3 = DrawElement(3);
        Assert.True(shrunk0.R < 25 && shrunk0.G > 220 && shrunk0.B > 220, $"Expected cyan at [0], got {shrunk0}.");
        Assert.True(shrunk3.R > 220 && shrunk3.G < 25 && shrunk3.B > 220, $"Expected magenta at [3], got {shrunk3}.");

        // Grow active slice back to 32 elements (512 bytes into 1024-byte dynamic buffer)
        var mediumSlice = new NumericsVector4[32];
        mediumSlice[0] = new NumericsVector4(0.1f, 0.9f, 0.2f, 1f);
        mediumSlice[31] = new NumericsVector4(1f, 0.5f, 0f, 1f); // Orange
        device.UpdateBuffer(dynamicSb, MemoryMarshal.AsBytes(mediumSlice.AsSpan()));

        var regrown31 = DrawElement(31);
        Assert.True(regrown31.R > 220 && regrown31.G is >= 110 and <= 145 && regrown31.B < 25,
            $"Expected orange at [31], got {regrown31}.");

        // Empty slice update must be a safe no-op for dynamic structured buffers
        device.UpdateBuffer(dynamicSb, ReadOnlySpan<byte>.Empty);

        // Oversize update (65 elements = 1040 bytes > 1024-byte buffer) must throw ArgumentException
        var oversizeBytes = new byte[65 * stride];
        Assert.Throws<ArgumentException>(() => device.UpdateBuffer(dynamicSb, oversizeBytes));
    }

    // -------------------------------------------------------------------------
    // 6. SerializedShaderPreviewState.Read & ReadPassState Reflection Compatibility
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedShaderPreviewState_ReadReflectionAndReadPassStateFourTargets_WorkCleanly()
    {
        // Unambiguous reflection lookup for the 2-argument Read(state, values) entrypoint
        var stateReaderType = typeof(ShaderPreviewState).Assembly.GetType("AssetStudio.SerializedShaderPreviewState", throwOnError: true)!;
        var readMethod = stateReaderType.GetMethod(
            "Read",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(readMethod);
        var parameters = readMethod!.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(SerializedShaderState), parameters[0].ParameterType);
        Assert.Equal(typeof(IReadOnlyDictionary<string, NumericsVector4>), parameters[1].ParameterType);

        var readPassStateMethod = stateReaderType.GetMethod(
            "ReadPassState",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(readPassStateMethod);
        var passStateParameters = readPassStateMethod!.GetParameters();
        Assert.Equal(3, passStateParameters.Length);
        Assert.Equal(typeof(SerializedShaderState), passStateParameters[0].ParameterType);
        Assert.Equal(typeof(IReadOnlyDictionary<string, NumericsVector4>), passStateParameters[1].ParameterType);
        Assert.Equal(typeof(int), passStateParameters[2].ParameterType);

        ShaderPreviewState InvokeReadPassState(SerializedShaderState s, IReadOnlyDictionary<string, NumericsVector4> v, int count) =>
            Assert.IsType<ShaderPreviewState>(readPassStateMethod.Invoke(null, [s, v, count]));

        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_DecalColorMask1"] = new(14f, 0f, 0f, 0f), // Unity ARGB bits 14 (R=8,G=4,B=2) -> RGBA mask 7 (R=1,G=2,B=4)
            ["_DecalDstBlend3"] = new(0f, 0f, 0f, 0f)    // Zero
        };

        var state = CreateSyntheticSerializedShaderState(
            rtSeparateBlend: true,
            targets:
            [
                // RT0: SrcAlpha (5) / OneMinusSrcAlpha (10), alpha Zero (0) / OneMinusSrcAlpha (10), ColorMask 15 (RGBA)
                CreateSerializedBlend(src: 5, dst: 10, srcAlpha: 0, dstAlpha: 10, op: 0, alphaOp: 0, colMask: 15),
                // RT1: SrcAlpha (5) / OneMinusSrcAlpha (10), property-driven ColorMask (_DecalColorMask1 -> RGB = 7)
                CreateSerializedBlend(src: 5, dst: 10, srcAlpha: 0, dstAlpha: 10, op: 0, alphaOp: 0, colMask: 15, colMaskProp: "_DecalColorMask1"),
                // RT2: One (1) / One (1) additive, ColorMask 12 (R=8, G=4 -> RGBA 3)
                CreateSerializedBlend(src: 1, dst: 1, srcAlpha: 1, dstAlpha: 0, op: 0, alphaOp: 0, colMask: 12),
                // RT3: DstColor (2) / property-driven Zero (0), BlendOp Min (3), ColorMask 8 (R only -> RGBA 1)
                CreateSerializedBlend(src: 2, dst: 1, srcAlpha: 1, dstAlpha: 0, op: 3, alphaOp: 0, colMask: 8, dstProp: "_DecalDstBlend3")
            ]);

        // Invoking Read(state, values) via reflection must parse the primary single-target state without per-target blends
        var reflected = Assert.IsType<ShaderPreviewState>(readMethod.Invoke(null, [state, values]));
        Assert.Null(reflected.ColorTargetBlends);
        Assert.Equal(ShaderPreviewCull.Off, reflected.Cull);
        Assert.Equal(ShaderPreviewDepth.LEqual, reflected.ZTest);
        Assert.False(reflected.ZWrite);
        Assert.True(reflected.ZClip);
        Assert.True(reflected.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, reflected.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, reflected.Destination);
        Assert.Equal((byte)15, reflected.ColorMask);

        // ReadPassState(..., colorTargetCount: 4) parses all four independent HDRP DBuffer blend targets
        var fourTargetState = InvokeReadPassState(state, values, 4);
        Assert.NotNull(fourTargetState.ColorTargetBlends);
        Assert.Equal(4, fourTargetState.ColorTargetBlends!.Count);

        var rt0 = fourTargetState.ColorTargetBlends[0];
        Assert.True(rt0.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, rt0.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, rt0.Destination);
        Assert.Equal(ShaderPreviewBlend.Zero, rt0.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, rt0.DestinationAlpha);
        Assert.Equal((byte)15, rt0.ColorMask);

        var rt1 = fourTargetState.ColorTargetBlends[1];
        Assert.True(rt1.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, rt1.Source);
        Assert.Equal((byte)7, rt1.ColorMask); // Property override RGB

        var rt2 = fourTargetState.ColorTargetBlends[2];
        Assert.True(rt2.Blend);
        Assert.Equal(ShaderPreviewBlend.One, rt2.Source);
        Assert.Equal(ShaderPreviewBlend.One, rt2.Destination);
        Assert.Equal((byte)3, rt2.ColorMask); // RG

        var rt3 = fourTargetState.ColorTargetBlends[3];
        Assert.True(rt3.Blend);
        Assert.Equal(ShaderPreviewBlend.DstColor, rt3.Source);
        Assert.Equal(ShaderPreviewBlend.Zero, rt3.Destination); // Property override Zero
        Assert.Equal(ShaderPreviewBlendOp.Min, rt3.Operation);
        Assert.Equal((byte)1, rt3.ColorMask); // R only

        // ReadPassState with 3 targets returns 3 independent DBuffer entries
        var threeTargetState = InvokeReadPassState(state, values, 3);
        Assert.NotNull(threeTargetState.ColorTargetBlends);
        Assert.Equal(3, threeTargetState.ColorTargetBlends!.Count);

        // When rtSeparateBlend is false, ColorTargetBlends remains null even for colorTargetCount == 4
        var unifiedState = CreateSyntheticSerializedShaderState(rtSeparateBlend: false, targets: state.rtBlend);
        var unifiedParsed = InvokeReadPassState(unifiedState, values, 4);
        Assert.Null(unifiedParsed.ColorTargetBlends);

        // Missing per-target entries when rtSeparateBlend is true must throw InvalidDataException
        var truncatedState = CreateSyntheticSerializedShaderState(rtSeparateBlend: true, targets: state.rtBlend[..2]);
        var tie = Assert.Throws<TargetInvocationException>(() => InvokeReadPassState(truncatedState, values, 4));
        Assert.IsType<InvalidDataException>(tie.InnerException);
    }

    // -------------------------------------------------------------------------
    // 7. HDRP Tessellation Globals & Volumetric Fog / Offscreen Globals
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpTessellationAndVolumetricGlobals_ResolveCameraRelativePlanesAndDefaults()
    {
        var provider = HdrpRenderPipelineProvider.Instance;
        Assert.False(provider.AllowSoftUniformFallbacks);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var scene = PrepareHdrpLitPlaneMaterial("Synthetic/HdrpTessellationGlobals", Scene3DShaderPrepareOptions.ForEnvironment(null, env));
        var draw = Assert.IsType<ShaderPreviewDraw>(scene.Operations[0]);

        const float near = 0.5f;
        const float far = 50f;
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(12f, -4f, 25f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 60f,
            NearPlane = near,
            FarPlane = far
        };
        var (view, forwardProj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var reversedProj = ShaderPreviewRenderer.ConvertProjectionToReversedZ(forwardProj, near, far);

        foreach (bool reversedZ in new[] { true, false })
        {
            var proj = reversedZ ? reversedProj : forwardProj;
            var ctx = new PipelineUniformContext(scene, draw, view, proj, eye, size: 128, time: 0f, deltaTime: 0.016f, null, null, null, height: 128);

            // _CameraViewProjMatrix must match camera-relative _ViewProjMatrix
            Assert.True(provider.TryResolveMatrix("_CameraViewProjMatrix", 1, 0, in ctx, out var camVp));
            Assert.True(provider.TryResolveMatrix("_ViewProjMatrix", 1, 0, in ctx, out var vp));
            AssertMatrixNearEqual(vp, camVp, tolerance: 1e-5f);
            AssertMatrixNearEqual(HdrpDeferredLighting.RelativeView(view) * proj, camVp, tolerance: 1e-5f);

            // _FrustumPlanes[6] and _ShadowFrustumPlanes[6]: 6 normalized inward-facing camera-relative planes
            var planes = new NumericsVector4[6];
            for (int i = 0; i < 6; i++)
            {
                Assert.True(provider.TryResolveVector("_FrustumPlanes", 6, i, in ctx, out planes[i]));
                Assert.True(provider.TryResolveVector("_ShadowFrustumPlanes", 6, i, in ctx, out var shadowPlane));
                AssertVector4NearEqual(planes[i], shadowPlane, tolerance: 1e-6f);

                float normalLen = new NumericsVector3(planes[i].X, planes[i].Y, planes[i].Z).Length();
                Assert.InRange(normalLen, 0.999f, 1.001f);
            }
            Assert.False(provider.TryResolveVector("_FrustumPlanes", 6, 6, in ctx, out _));
            Assert.False(provider.TryResolveVector("_FrustumPlanes", 4, 0, in ctx, out _));

            static float SignedDist(NumericsVector4 plane, NumericsVector3 p) =>
                plane.X * p.X + plane.Y * p.Y + plane.Z * p.Z + plane.W;

            // Point strictly inside the frustum in camera-relative space (looking along -Z): positive distance to all 6 planes
            var insideRws = new NumericsVector3(0f, 0f, -10f);
            for (int i = 0; i < 6; i++)
            {
                Assert.True(SignedDist(planes[i], insideRws) > 0f,
                    $"Expected inward-facing plane[{i}] (reversedZ={reversedZ}) to yield positive distance for inside point, got {SignedDist(planes[i], insideRws)}.");
            }

            // Points strictly outside each of the 6 planes (Left, Right, Bottom, Top, Near, Far) in Unity LH camera-relative space.
            // When looking along -Z in Unity LH space (X mirrored from RH), screen-left is +X and screen-right is -X.
            NumericsVector3[] outsidePoints =
            [
                new(20f, 0f, -10f),   // outside Left (0): clip.X < -clip.W
                new(-20f, 0f, -10f),  // outside Right (1): clip.X > clip.W
                new(0f, -20f, -10f),  // outside Bottom (2): clip.Y < -clip.W
                new(0f, 20f, -10f),   // outside Top (3): clip.Y > clip.W
                new(0f, 0f, -0.1f),   // closer than Near=0.5 (4)
                new(0f, 0f, -80f)     // farther than Far=50 (5)
            ];
            for (int i = 0; i < 6; i++)
            {
                var clip = NumericsVector4.Transform(new NumericsVector4(outsidePoints[i], 1f), camVp);
                bool outsideInClip = i switch
                {
                    0 => clip.X < -clip.W,
                    1 => clip.X > clip.W,
                    2 => clip.Y < -clip.W,
                    3 => clip.Y > clip.W,
                    4 => reversedZ ? clip.Z > clip.W : clip.Z < 0f,
                    _ => reversedZ ? clip.Z < 0f : clip.Z > clip.W
                };
                Assert.True(outsideInClip, $"Test point {outsidePoints[i]} did not violate clip plane {i}.");
                Assert.True(SignedDist(planes[i], outsidePoints[i]) < 0f,
                    $"Expected plane[{i}] (reversedZ={reversedZ}) to yield negative distance for outside point {outsidePoints[i]}, got {SignedDist(planes[i], outsidePoints[i])}.");
            }
        }

        // Tessellation & volumetric fog / offscreen scalar & vector defaults
        var reversedCtx = new PipelineUniformContext(scene, draw, view, reversedProj, eye, size: 128, time: 0f, deltaTime: 0.016f, null, null, null, height: 128);
        Assert.True(provider.TryResolveVector("_GlobalTessellationFactorMultiplier", 1, 0, in reversedCtx, out var tessMul));
        Assert.Equal(1f, tessMul.X);
        Assert.Equal(NumericsVector4.One, tessMul);

        Assert.True(provider.TryResolveVector("_DeExposureMultiplier", 1, 0, in reversedCtx, out var deExp));
        Assert.Equal(1f, deExp.X);
        Assert.True(provider.TryResolveVector("_OffScreenRendering", 1, 0, in reversedCtx, out var offScreen));
        Assert.Equal(0f, offScreen.X);
        Assert.True(provider.TryResolveVector("_OffScreenDownsampleFactor", 1, 0, in reversedCtx, out var downsample));
        Assert.Equal(1f, downsample.X);
        Assert.True(provider.TryResolveVector("_FogEnabled", 1, 0, in reversedCtx, out var fogEnabled));
        Assert.Equal(0f, fogEnabled.X);
        Assert.True(provider.TryResolveVector("_EnableVolumetricFog", 1, 0, in reversedCtx, out var volFog));
        Assert.Equal(0f, volFog.X);
        Assert.True(provider.TryResolveVector("_VBufferViewportSize", 1, 0, in reversedCtx, out var vbufViewport));
        Assert.Equal(NumericsVector4.One, vbufViewport);
        Assert.True(provider.TryResolveVector("_VBufferSliceCount", 1, 0, in reversedCtx, out var vbufSlices));
        Assert.Equal(NumericsVector4.One, vbufSlices);

        // _VBufferLighting default Texture3D
        var vbufferTex = provider.TryProvideDefaultTexture("_VBufferLighting", ShaderPreviewTextureDimension.Texture3D, NumericsVector3.Zero, reversedZ: true);
        Assert.NotNull(vbufferTex);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, vbufferTex!.Dimension);
        Assert.Equal(1, vbufferTex.VolumeDepth);
        Assert.Equal([0, 0, 0, 0], vbufferTex.Pixels);

        // Frame-dependence classification for moving-camera updates
        Assert.True(ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(
            new ShaderPreviewParameter("_FrustumPlanes", 0, 1, 4, false, 6, 0), scene, draw));
        Assert.True(ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(
            new ShaderPreviewParameter("_DirectionalLightCount", 1, 1, 1, false, 1, 0), scene, draw));
    }

    // -------------------------------------------------------------------------
    // 8. HDRP Forward 236-Byte _DirectionalLightDatas, Live _DirectionalLightCount & Lightlist Keywords
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpForwardDirectionalLightData_LayoutAndLightingKeywordSelection_FollowHdrp14Contracts()
    {
        Assert.Equal(236, HdrpRenderPipelineProvider.DirectionalLightDataStride);

        // 1. Verify exact 236-byte HDRP 14 DirectionalLightData packing via WriteDirectionalLightData
        var rawForward = new NumericsVector3(0.3f, -0.8f, 0.5f);
        var expectedForward = NumericsVector3.Normalize(rawForward);
        var expectedColor = new NumericsVector3(1.5f, 0.75f, 2.25f);
        var bytes = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStride];
        bytes.AsSpan().Fill(0xAA); // Sentinel fill to prove cleared padding/unused fields

        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            bytes,
            forwardLH: rawForward,
            linearColorIntensity: expectedColor,
            lightLayers: 0x15u,
            affectDiffuse: true,
            affectSpecular: false);

        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0)));
        Assert.Equal(0x15u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(16)));

        var writtenForward = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(24));
        var writtenRight = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(56));
        var writtenUp = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(72));
        Assert.True(NumericsVector3.Distance(expectedForward, writtenForward) < 1e-5f);
        Assert.InRange(writtenRight.Length(), 0.999f, 1.001f);
        Assert.InRange(writtenUp.Length(), 0.999f, 1.001f);
        Assert.True(MathF.Abs(NumericsVector3.Dot(writtenForward, writtenRight)) < 1e-5f);
        Assert.True(MathF.Abs(NumericsVector3.Dot(writtenForward, writtenUp)) < 1e-5f);
        Assert.True(MathF.Abs(NumericsVector3.Dot(writtenRight, writtenUp)) < 1e-5f);

        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(68)));   // shadowIndex
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(84)));   // contactShadowIndex
        var writtenColor = MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(88));
        Assert.Equal(expectedColor, writtenColor);
        Assert.Equal(0.002f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(128)), precision: 5); // minRoughness
        Assert.Equal(0xFF, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(132))); // screenSpaceShadowIndex
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(136))); // shadowMaskSelector.x
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(152)));  // diffuseDimmer
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(156)));  // specularDimmer
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(168))); // distanceFromCamera

        // Verify CreateStructuredBuffers populates _DirectionalLightDatas (236B) and Forward empty structured buffers
        var previewLights = new ShaderPreviewLight[]
        {
            new(NumericsVector3.Normalize(new NumericsVector3(0f, 1f, 0f)), new NumericsVector3(2f, 1f, 0.5f))
        };
        var structuredBuffers = HdrpRenderPipelineProvider.Instance.CreateStructuredBuffers(previewLights, renderSize: 256);
        Assert.True(structuredBuffers.TryGetValue("_DirectionalLightDatas", out var dirSb));
        Assert.Equal(236, dirSb.Stride);
        Assert.Equal(236, dirSb.Data.Length);
        Assert.Equal(new NumericsVector3(2f, 1f, 0.5f), MemoryMarshal.Read<NumericsVector3>(dirSb.Data.AsSpan(88)));
        Assert.True(structuredBuffers.ContainsKey("g_vLightListCluster"));
        Assert.True(structuredBuffers.ContainsKey("g_vLightListTile"));
        Assert.True(structuredBuffers.ContainsKey("_LightDatas"));
        Assert.True(structuredBuffers.ContainsKey("_EnvLightDatas"));
        Assert.True(structuredBuffers.ContainsKey("_DecalDatas"));
        Assert.True(structuredBuffers.ContainsKey("_HDShadowDatas"));
        Assert.True(structuredBuffers.ContainsKey("_HDDirectionalShadowData"));

        // 2. Verify Forward / ForwardOnly lighting keyword selection (USE_CLUSTERED_LIGHTLIST / USE_FPTL_LIGHTLIST)
        var vs = HdrpDxbc.BuildCameraRelativeVsStage();
        var ps = new ShaderPreviewStage(HdrpDxbc.BuildSolidForwardPs(NumericsVector4.One), [], []);

        var forwardOnlyBoth = new SyntheticPassDef(
            "ForwardOnly", "ForwardOnly",
            [([], vs)],
            [(["USE_FPTL_LIGHTLIST"], ps), (["USE_CLUSTERED_LIGHTLIST"], ps)]);
        var forwardBoth = new SyntheticPassDef(
            "Forward", "Forward",
            [([], vs)],
            [(["USE_FPTL_LIGHTLIST"], ps), (["USE_CLUSTERED_LIGHTLIST"], ps)]);
        var forwardOnlyClusteredOnly = new SyntheticPassDef(
            "ForwardOnlyClustered", "ForwardOnly",
            [([], vs)],
            [(["USE_CLUSTERED_LIGHTLIST"], ps)]);

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [forwardOnlyBoth, forwardBoth, forwardOnlyClusteredOnly]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpLightlistKeywords", [sub]);

        // Opaque ForwardOnly prefers USE_FPTL_LIGHTLIST
        var opaqueForwardOnly = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, forwardOnlyBoth, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_SurfaceType"] = NumericsVector4.Zero },
            compatible: null);
        Assert.Contains("USE_FPTL_LIGHTLIST", opaqueForwardOnly.Keywords);
        Assert.DoesNotContain("USE_CLUSTERED_LIGHTLIST", opaqueForwardOnly.Keywords);

        // Transparent ForwardOnly (_SurfaceType = 1) selects USE_CLUSTERED_LIGHTLIST
        var transparentForwardOnly = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, forwardOnlyBoth, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_SurfaceType"] = NumericsVector4.One },
            compatible: null);
        Assert.Contains("USE_CLUSTERED_LIGHTLIST", transparentForwardOnly.Keywords);
        Assert.DoesNotContain("USE_FPTL_LIGHTLIST", transparentForwardOnly.Keywords);

        // Forward pass (even opaque) selects USE_CLUSTERED_LIGHTLIST
        var opaqueForward = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, forwardBoth, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            compatible: null);
        Assert.Contains("USE_CLUSTERED_LIGHTLIST", opaqueForward.Keywords);
        Assert.DoesNotContain("USE_FPTL_LIGHTLIST", opaqueForward.Keywords);

        // Opaque ForwardOnly falls back cleanly to USE_CLUSTERED_LIGHTLIST when FPTL is not declared
        var fallbackClustered = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, forwardOnlyClusteredOnly, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            compatible: null);
        Assert.Contains("USE_CLUSTERED_LIGHTLIST", fallbackClustered.Keywords);
    }

    [Fact]
    public void HdrpForwardDirectionalLights_LiveGpuStructuredBufferAndDynamicCountPatching_TracksSceneLights()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var ps = HdrpDxbc.BuildForwardDirectionalLightsPsStage();
        var pass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpForwardDirLights", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepareOptions);

        using var countingDevice = new CountingPreviewDevice(CreateD3D11Device());
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(countingDevice);
        renderer.AddMaterial(1, scene);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var quadDraw = new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f), ViewDepth: 4f);

        var pointOnly = new Scene3DLightInfo("Point", LightType.Point, new NumericsVector3(0f, 0f, 1f), NumericsVector3.One, 2f, 5f, true);
        var greenSun = new Scene3DLightInfo("SunGreen", LightType.Directional, new NumericsVector3(0f, 0f, -1f), new NumericsVector3(0f, 1f, 0f), 1.5f, 0f, true);
        var blueSun = new Scene3DLightInfo("SunBlue", LightType.Directional, new NumericsVector3(0f, -1f, -1f), new NumericsVector3(0f, 0f, 1f), 1.5f, 0f, true);

        (Scene3DShaderFrame Frame, uint UploadedDirCount) RenderWithLights(params Scene3DLightInfo[] lights)
        {
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([.. lights], env), true, env, camera.Position);
            countingDevice.ResetCounts();
            var frame = renderer.Render([quadDraw], view, projection, eye, size, size, 0f,
                CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
            byte[] cb0 = Assert.Single(countingDevice.LastDrawPixelConstantBuffers, kv => kv.Key == 0).Value;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(cb0.AsSpan(0, 4));
            return (frame, count);
        }

        // Frame 0: 0 directional lights (point light only) -> _DirectionalLightCount == 0, black pixel
        var (frame0, count0) = RenderWithLights(pointOnly);
        Assert.Equal(0u, count0);
        var px0 = ReadPixel(frame0.RgbaPixels, size, size / 2, size / 2);
        Assert.True(px0.R < 5 && px0.G < 5 && px0.B < 5, $"Expected dark frame for 0 directional lights, got {px0}.");

        // Frame 1: 1 directional light (green) -> _DirectionalLightCount == 1, bright green from offset 88 of slot 0
        var (frame1, count1) = RenderWithLights(greenSun);
        Assert.Equal(1u, count1);
        var px1 = ReadPixel(frame1.RgbaPixels, size, size / 2, size / 2);
        Assert.True(px1.G > 140 && px1.R < 15 && px1.B < 15, $"Expected bright green for 1 directional light, got {px1}.");

        // Frame 2: 2 directional lights (green + blue) -> _DirectionalLightCount == 2, cyan from slot 0 + slot 1 (236B stride)
        var (frame2, count2) = RenderWithLights(greenSun, blueSun);
        Assert.Equal(2u, count2);
        var px2 = ReadPixel(frame2.RgbaPixels, size, size / 2, size / 2);
        Assert.True(px2.G > 140 && px2.B > 140 && px2.R < 15, $"Expected bright cyan for 2 directional lights, got {px2}.");

        // Frame 3: shrink back to 1 directional light -> _DirectionalLightCount == 1, byte-identical to Frame 1
        var (frame3, count3) = RenderWithLights(greenSun);
        Assert.Equal(1u, count3);
        Assert.Equal(0, CountDifferingPixels(frame1.RgbaPixels, frame3.RgbaPixels));
    }

    // -------------------------------------------------------------------------
    // 9. HDRP Lightmap / Shadowmask Keywords & HDRP/LayeredLit _LayerCount Rule
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpLightmapShadowmaskAndLayeredLitKeywords_SelectExactCompiledVariants()
    {
        var vs = HdrpDxbc.BuildCameraRelativeVsStage();
        var ps = new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(NumericsVector4.One), [], []);

        // 1. Lightmap & shadowmask keyword stepping
        var fullLmPass = new SyntheticPassDef(
            "GBuffer", "GBuffer",
            [([], vs)],
            [
                ([], ps),
                (["LIGHTMAP_ON"], ps),
                (["LIGHTMAP_ON", "SHADOWS_SHADOWMASK"], ps),
                (["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "SHADOWS_SHADOWMASK"], ps)
            ]);
        var lmOnlyPass = new SyntheticPassDef(
            "GBufferLmOnly", "GBuffer",
            [([], vs)],
            [
                ([], ps),
                (["LIGHTMAP_ON"], ps)
            ]);
        var shadowmaskStrippedBasePass = new SyntheticPassDef(
            "GBufferDistanceShadowmask", "GBuffer",
            [([], vs)],
            [
                (["SHADOWS_SHADOWMASK"], ps),
                (["LIGHTMAP_ON", "SHADOWS_SHADOWMASK"], ps)
            ]);

        var lightmapStrippedBasePass = new SyntheticPassDef(
            "GBufferLightmapOnly", "GBuffer",
            [([], vs)],
            [
                (["LIGHTMAP_ON"], ps)
            ]);

        var lmSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [fullLmPass, lmOnlyPass, shadowmaskStrippedBasePass, lightmapStrippedBasePass]);
        var lmReader = new SyntheticShaderPreviewReader("Synthetic/HdrpLitLightmaps", [lmSub]);
        var emptyValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var emptyKeywords = new HashSet<string>(StringComparer.Ordinal);

        // Full lightmap + directional + shadowmask
        var fullPrepared = HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, fullLmPass, emptyKeywords, emptyValues, compatible: null,
            sceneOptions: new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp, EnableLightmap = true, EnableDirLightmap = true, EnableShadowmask = true });
        Assert.Contains("LIGHTMAP_ON", fullPrepared.Keywords);
        Assert.Contains("DIRLIGHTMAP_COMBINED", fullPrepared.Keywords);
        Assert.Contains("SHADOWS_SHADOWMASK", fullPrepared.Keywords);

        // Lightmap enabled + HasSceneShadowmask (even with per-item EnableShadowmask = false) selects LIGHTMAP_ON + SHADOWS_SHADOWMASK
        var sceneSmPrepared = HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, fullLmPass, emptyKeywords, emptyValues, compatible: null,
            sceneOptions: new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp, EnableLightmap = true, EnableDirLightmap = false, EnableShadowmask = false, HasSceneShadowmask = true });
        Assert.Contains("LIGHTMAP_ON", sceneSmPrepared.Keywords);
        Assert.Contains("SHADOWS_SHADOWMASK", sceneSmPrepared.Keywords);
        Assert.DoesNotContain("DIRLIGHTMAP_COMBINED", sceneSmPrepared.Keywords);

        // Graceful step-down to LIGHTMAP_ON when shadowmask variant is stripped
        var stepDownPrepared = HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, lmOnlyPass, emptyKeywords, emptyValues, compatible: null,
            sceneOptions: new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp, EnableLightmap = true, EnableDirLightmap = true, EnableShadowmask = true });
        Assert.Contains("LIGHTMAP_ON", stepDownPrepared.Keywords);
        Assert.DoesNotContain("SHADOWS_SHADOWMASK", stepDownPrepared.Keywords);

        // Non-lightmapped renderer in Distance Shadowmask scene (HasSceneShadowmask = true) selects SHADOWS_SHADOWMASK when [] was stripped
        var distanceSmPrepared = HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, shadowmaskStrippedBasePass, emptyKeywords, emptyValues, compatible: null,
            sceneOptions: new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp, EnableLightmap = false, HasSceneShadowmask = true });
        Assert.Contains("SHADOWS_SHADOWMASK", distanceSmPrepared.Keywords);
        Assert.DoesNotContain("LIGHTMAP_ON", distanceSmPrepared.Keywords);

        // Additive sub-scene without local lightmaps (HasSceneShadowmask = false) also falls back cleanly to trailing SHADOWS_SHADOWMASK
        // when the player stripped non-shadowmask variants globally (unity_ShadowMask defaults to white).
        var additiveSmPrepared = HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, shadowmaskStrippedBasePass, emptyKeywords, emptyValues, compatible: null,
            sceneOptions: new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp, EnableLightmap = false, EnableShadowmask = false, HasSceneShadowmask = false });
        Assert.Contains("SHADOWS_SHADOWMASK", additiveSmPrepared.Keywords);
        Assert.DoesNotContain("LIGHTMAP_ON", additiveSmPrepared.Keywords);

        // Genuine missing base variant (e.g. only LIGHTMAP_ON compiled when lightmaps are disabled) must still fail strictly.
        Assert.Throws<NotSupportedException>(() => HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, lightmapStrippedBasePass, emptyKeywords, emptyValues, compatible: null,
            sceneOptions: new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp, EnableLightmap = false, EnableShadowmask = false, HasSceneShadowmask = false }));

        // 2. HDRP/LayeredLit _LayerCount rule (3 -> _LAYEREDLIT_3_LAYERS, 4 -> _LAYEREDLIT_4_LAYERS)
        var layeredPass = new SyntheticPassDef(
            "GBuffer", "GBuffer",
            [([], vs)],
            [
                ([], ps),
                (["_LAYEREDLIT_3_LAYERS"], ps),
                (["_LAYEREDLIT_4_LAYERS"], ps)
            ]);
        var layeredSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [layeredPass]);

        var layeredReader3 = new SyntheticShaderPreviewReader(
            "HDRP/LayeredLit", [layeredSub],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_LayerCount"] = new(3f, 0f, 0f, 0f) });
        var layeredScene3 = ShaderPreviewService.PrepareFromReader(layeredReader3);
        var draw3 = Assert.IsType<ShaderPreviewDraw>(layeredScene3.Operations[0]);
        Assert.Contains("_LAYEREDLIT_3_LAYERS", draw3.Pass.Keywords);
        Assert.DoesNotContain("_LAYEREDLIT_4_LAYERS", draw3.Pass.Keywords);

        var layeredReader4 = new SyntheticShaderPreviewReader(
            "HDRP/LayeredLit", [layeredSub],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_LayerCount"] = new(4f, 0f, 0f, 0f) });
        var layeredScene4 = ShaderPreviewService.PrepareFromReader(layeredReader4);
        var draw4 = Assert.IsType<ShaderPreviewDraw>(layeredScene4.Operations[0]);
        Assert.Contains("_LAYEREDLIT_4_LAYERS", draw4.Pass.Keywords);
        Assert.DoesNotContain("_LAYEREDLIT_3_LAYERS", draw4.Pass.Keywords);

        // Direct ConfigureKeywords checks: stale layer keywords cleared for count == 2, and non-LayeredLit shaders untouched
        var kwSet = new HashSet<string>(StringComparer.Ordinal) { "_LAYEREDLIT_3_LAYERS", "_LAYEREDLIT_4_LAYERS" };
        HdrpRenderPipelineProvider.Instance.ConfigureKeywords(
            layeredReader3, layeredSub, null, kwSet,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_LayerCount"] = new(2f, 0f, 0f, 0f) },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal));
        Assert.DoesNotContain("_LAYEREDLIT_3_LAYERS", kwSet);
        Assert.DoesNotContain("_LAYEREDLIT_4_LAYERS", kwSet);

        var regularLitReader = new SyntheticShaderPreviewReader("HDRP/Lit", [layeredSub]);
        var nonLayeredKw = new HashSet<string>(StringComparer.Ordinal);
        HdrpRenderPipelineProvider.Instance.ConfigureKeywords(
            regularLitReader, layeredSub, null, nonLayeredKw,
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_LayerCount"] = new(4f, 0f, 0f, 0f) },
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal));
        Assert.Empty(nonLayeredKw);
    }

    // -------------------------------------------------------------------------
    // 10. HDRP $Globals Custom Unset Global Rule vs Strict Engine Uniform Rejection
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpUnsetCustomGlobals_ZeroesNonEngineGlobalsOnlyWhileKeepingEngineUniformsStrict()
    {
        Assert.False(HdrpRenderPipelineProvider.Instance.AllowSoftUniformFallbacks);

        var vs = HdrpDxbc.BuildCameraRelativeVsStage();
        var ps = new ShaderPreviewStage(HdrpDxbc.BuildSolidForwardPs(NumericsVector4.One), [], []);
        var pass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], vs)], [([], ps)]);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpGlobalsContract", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(reader);
        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));
        var emptyCaptures = new HashSet<string>(StringComparer.Ordinal);

        byte[] Bind(ShaderPreviewBuffer buffer) => ShaderPreviewService.BindConstants(
            scene, draw, buffer,
            NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero,
            width: 64, height: 64, emptyCaptures,
            time: 0f, deltaTime: 0.016f, lighting: null, cameraTextures: null,
            motion: null, billboardTransform: null, unusedVertexParameter: null);

        // 1. Non-engine custom unset vector & matrix inside "$Globals" resolve cleanly to zero under HDRP
        var customGlobalsCb = new ShaderPreviewBuffer(
            "$Globals", Slot: 0, Size: 80,
            [
                new ShaderPreviewParameter("CustomEffectIntensity", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("CustomEffectMatrix", 0, 4, 4, true, 1, 16)
            ]);
        byte[] boundCustom = Bind(customGlobalsCb);
        Assert.Equal(80, boundCustom.Length);
        Assert.All(boundCustom, static b => Assert.Equal((byte)0, b));

        // 2. Missing uniform inside "ShaderVariablesGlobal" (engine CB) must STILL throw strictly
        var missingEngineCb = new ShaderPreviewBuffer(
            "ShaderVariablesGlobal", Slot: 0, Size: 16,
            [new ShaderPreviewParameter("_MissingHdrpEngineUniform", 0, 1, 4, false, 1, 0)]);
        Assert.Throws<NotSupportedException>(() => Bind(missingEngineCb));

        // Even a non-underscore name inside an engine CB ("ShaderVariablesGlobal") must NOT silently zero
        var nonGlobalsCustomCb = new ShaderPreviewBuffer(
            "ShaderVariablesGlobal", Slot: 0, Size: 16,
            [new ShaderPreviewParameter("CustomNameInEngineCb", 0, 1, 4, false, 1, 0)]);
        Assert.Throws<NotSupportedException>(() => Bind(nonGlobalsCustomCb));

        // 3. Engine-prefixed uniforms inside "$Globals" must STILL throw strictly
        string[] strictEngineNames =
        [
            "_UnknownHdrpParam",
            "unity_UnknownEngineParam",
            "UNITY_UnknownMacroParam",
            "g_UnknownClusterParam",
            "hlslcc_UnknownTemp",
            "glstate_UnknownMatrix"
        ];
        foreach (string engineName in strictEngineNames)
        {
            var cb = new ShaderPreviewBuffer(
                "$Globals", Slot: 0, Size: 16,
                [new ShaderPreviewParameter(engineName, 0, 1, 4, false, 1, 0)]);
            Assert.Throws<NotSupportedException>(() => Bind(cb));
        }

        // Engine-prefixed matrix inside "$Globals" must also throw strictly
        var strictEngineMatrixCb = new ShaderPreviewBuffer(
            "$Globals", Slot: 0, Size: 64,
            [new ShaderPreviewParameter("_UnknownHdrpMatrix", 0, 4, 4, true, 1, 0)]);
        Assert.Throws<NotSupportedException>(() => Bind(strictEngineMatrixCb));
    }

    // -------------------------------------------------------------------------
    // 11. ForwardOnly Over Dummy GBuffer, DepthOnly Fallback, Lightlist & Invariant VS
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpForwardOnlyOverDummyGBuffer_AndDepthOnlyFallback_RendersRealColorNotWhiteStub()
    {
        var gbufferStubDef = new ShaderPreviewPassDefinition(PassType.Normal, "GBuffer", "GBuffer", "", [0], [0]);
        var forwardOnlyDef = new ShaderPreviewPassDefinition(PassType.Normal, "ForwardLit", "ForwardOnly", "", [0], [0]);
        var forwardDef = new ShaderPreviewPassDefinition(PassType.Normal, "Forward", "Forward", "", [0], [0]);
        var emptyValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);

        // Opaque ForwardOnly shader with a dummy GBuffer pass must route to ForwardOnly (matching HDRP RenderForwardOnlyOpaque).
        Assert.Same(forwardOnlyDef, HdrpRenderPipelineProvider.SelectColorPass(
            "HDRP/SyntheticForwardOnly", [gbufferStubDef, forwardOnlyDef], emptyValues, renderQueue: 2000));
        // Genuine deferred shader (GBuffer + Forward, no ForwardOnly) continues routing opaque to GBuffer.
        Assert.Same(gbufferStubDef, HdrpRenderPipelineProvider.SelectColorPass(
            "HDRP/Lit", [gbufferStubDef, forwardDef], emptyValues, renderQueue: 2000));

        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        // Dummy GBuffer stub writing pure white emissive; real ForwardOnly writes green-tinted color with ZTest Equal.
        var gbufferStub = new SyntheticPassDef(
            "GBuffer", "GBuffer",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(NumericsVector4.One), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var forwardOnly = new SyntheticPassDef(
            "ForwardLit", "ForwardOnly",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildSolidForwardPs(new NumericsVector4(0.05f, 0.75f, 0.25f, 1f)), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Equal, ZWrite = false }
        };
        var depthOnly = new SyntheticPassDef(
            "DepthOnly", "DepthOnly",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [gbufferStub, depthOnly, forwardOnly]);
        var reader = new SyntheticShaderPreviewReader("HDRP/SyntheticToonForwardOnly", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepareOptions);

        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));
        Assert.Equal("ForwardOnly", draw.Pass.LightMode);
        Assert.NotNull(scene.HdrpDepthDraw);
        Assert.Equal("DepthOnly", scene.HdrpDepthDraw!.Pass.LightMode);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, scene);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
        var frame = renderer.Render(
            [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f), ViewDepth: 4f)],
            view, projection, eye, size, size, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false },
            lighting, camera.NearPlane, camera.FarPlane);

        var center = ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        Assert.True(center.G > 140 && center.R < 90,
            $"Expected real ForwardOnly green color instead of white GBuffer stub, got {center}.");
    }

    [Fact]
    public void HdrpForwardOnlyLightlistAndDepthOnlyDecalWrite_SelectExactCompiledVariants()
    {
        var vs = HdrpDxbc.BuildCameraRelativeVsStage();
        var ps = new ShaderPreviewStage(HdrpDxbc.BuildSolidForwardPs(NumericsVector4.One), [], []);
        var depthPs = new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []);

        // ForwardOnly with opaque FPTL variant and transparent-keyword CLUSTERED-only variant.
        var forwardOnlyPass = new SyntheticPassDef(
            "ForwardLit", "ForwardOnly",
            [([], vs), (["TRANS_FEAT"], vs)],
            [
                (["USE_FPTL_LIGHTLIST"], ps),
                (["USE_CLUSTERED_LIGHTLIST"], ps),
                (["TRANS_FEAT", "USE_CLUSTERED_LIGHTLIST"], ps)
            ]);
        // DepthOnly where the base [] variant only exists with WRITE_DECAL_BUFFER, while FEAT_A has a non-decal variant.
        var depthOnlyPass = new SyntheticPassDef(
            "DepthOnly", "DepthOnly",
            [(["WRITE_DECAL_BUFFER"], vs), (["FEAT_A"], vs)],
            [(["WRITE_DECAL_BUFFER"], depthPs), (["FEAT_A"], depthPs)]);

        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [forwardOnlyPass, depthOnlyPass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/HdrpForwardAndDepthVariants", [sub]);
        var emptyValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);

        // Transparent renderQueue (> 2500) without _SurfaceType prefers USE_CLUSTERED_LIGHTLIST immediately.
        var queueTransparent = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, forwardOnlyPass, new HashSet<string>(StringComparer.Ordinal), emptyValues, compatible: null, renderQueue: 3000);
        Assert.Contains("USE_CLUSTERED_LIGHTLIST", queueTransparent.Keywords);
        Assert.DoesNotContain("USE_FPTL_LIGHTLIST", queueTransparent.Keywords);

        // Even with opaque renderQueue, when the preferred lightlist has no compiled variant for TRANS_FEAT,
        // the alternate lightlist selects the exact compiled variant cleanly.
        var alternateLightlist = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, forwardOnlyPass, new HashSet<string>(StringComparer.Ordinal) { "TRANS_FEAT" }, emptyValues, compatible: null, renderQueue: 2000);
        Assert.Contains("TRANS_FEAT", alternateLightlist.Keywords);
        Assert.Contains("USE_CLUSTERED_LIGHTLIST", alternateLightlist.Keywords);

        // DepthOnly prefers the non-WRITE_DECAL_BUFFER variant when present...
        var depthNonDecal = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, depthOnlyPass, new HashSet<string>(StringComparer.Ordinal) { "FEAT_A" }, emptyValues, compatible: null);
        Assert.Contains("FEAT_A", depthNonDecal.Keywords);
        Assert.DoesNotContain("WRITE_DECAL_BUFFER", depthNonDecal.Keywords);

        // ...and falls back to WRITE_DECAL_BUFFER when the non-decal variant was stripped.
        var depthDecalFallback = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, depthOnlyPass, new HashSet<string>(StringComparer.Ordinal), emptyValues, compatible: null);
        Assert.Contains("WRITE_DECAL_BUFFER", depthDecalFallback.Keywords);
    }

    [Fact]
    public void SerializedShaderPreview_InvariantMinimalExtraVertexStage_AcceptsIdenticalAndRejectsDivergent()
    {
        byte[] vsCodeA = HdrpDxbc.BuildCameraRelativeVsStage().Bytecode;
        byte[] vsCodeB = HdrpDxbc.BuildWorldTransformVsStage().Bytecode;
        byte[] psCode = HdrpDxbc.BuildSolidForwardPs(NumericsVector4.One);
        Assert.False(vsCodeA.AsSpan().SequenceEqual(vsCodeB));

        // 1. Exact PS [] + two distinct single-keyword non-instanced VS variants with byte-identical DXBC -> accepted without leaking extra keywords.
        var identicalShader = BuildSyntheticSerializedShader(
            vsVariants: [(["FEAT_A"], vsCodeA), (["FEAT_B"], vsCodeA), (["FEAT_A", "INSTANCING_ON"], vsCodeB)],
            psVariants: [([], psCode)]);
        var identicalReader = ShaderPreviewReader.Read(identicalShader);
        var identicalSub = identicalReader.SubShaders[0];
        var identicalPass = identicalSub.Passes[0];
        var prepared = identicalReader.PreparePass(
            identicalSub, identicalPass, new HashSet<string>(StringComparer.Ordinal), identicalReader.Values);
        Assert.DoesNotContain("FEAT_A", prepared.Keywords);
        Assert.DoesNotContain("FEAT_B", prepared.Keywords);
        Assert.True(prepared.Vertex.Bytecode.AsSpan().SequenceEqual(vsCodeA));

        // 2. Divergent DXBC across tied minimal-extra VS candidates -> strictly rejected.
        var divergentShader = BuildSyntheticSerializedShader(
            vsVariants: [(["FEAT_A"], vsCodeA), (["FEAT_B"], vsCodeB)],
            psVariants: [([], psCode)]);
        var divergentReader = ShaderPreviewReader.Read(divergentShader);
        Assert.Throws<NotSupportedException>(() => divergentReader.PreparePass(
            divergentReader.SubShaders[0], divergentReader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal), divergentReader.Values));

        // 3. Single minimal-extra VS variant cannot prove invariance -> strictly rejected.
        var singleExtraShader = BuildSyntheticSerializedShader(
            vsVariants: [(["FEAT_A"], vsCodeA)],
            psVariants: [([], psCode)]);
        var singleReader = ShaderPreviewReader.Read(singleExtraShader);
        Assert.Throws<NotSupportedException>(() => singleReader.PreparePass(
            singleReader.SubShaders[0], singleReader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal), singleReader.Values));

        // 4. Instanced/stereo-only VS variants are excluded -> strictly rejected.
        var instancedOnlyShader = BuildSyntheticSerializedShader(
            vsVariants: [(["INSTANCING_ON"], vsCodeA), (["DOTS_INSTANCING_ON"], vsCodeA)],
            psVariants: [([], psCode)]);
        var instancedReader = ShaderPreviewReader.Read(instancedOnlyShader);
        Assert.Throws<NotSupportedException>(() => instancedReader.PreparePass(
            instancedReader.SubShaders[0], instancedReader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal), instancedReader.Values));

        // 5. Missing exact PS variant must still fail even when VS candidates are identical.
        var missingPsShader = BuildSyntheticSerializedShader(
            vsVariants: [(["FEAT_A"], vsCodeA), (["FEAT_B"], vsCodeA)],
            psVariants: [(["FEAT_A"], psCode)]);
        var missingPsReader = ShaderPreviewReader.Read(missingPsShader);
        Assert.Throws<NotSupportedException>(() => missingPsReader.PreparePass(
            missingPsReader.SubShaders[0], missingPsReader.SubShaders[0].Passes[0],
            new HashSet<string>(StringComparer.Ordinal), missingPsReader.Values));
    }

    [Fact]
    public void HdrpToolbarWiring_GatesHeightFogDrawsAndShadowsBadge()
    {
        var fogOwner = new Scene3DAssetRef("scene.assets", 4242L);
        var heightFog = new Scene3DHeightFog(fogOwner, RenderQueue: 3001, CameraRelativeBasis: null, Volumes: []);
        var hdrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HeightFog = heightFog
        };
        var urpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            HeightFog = heightFog
        };

        var fogItem = new Scene3DRenderItem
        {
            Index = 0,
            Name = "HeightFogSphere",
            SourceFileName = "scene.assets",
            GameObjectPathId = 4242L
        };
        var normalItem = new Scene3DRenderItem
        {
            Index = 1,
            Name = "Wall",
            SourceFileName = "scene.assets",
            GameObjectPathId = 9999L
        };

        Assert.True(MainWindow.ShouldSkipHeightFogItem(hdrpEnv, fogItem, enableFog: false, out var skippedFog));
        Assert.Same(heightFog, skippedFog);
        Assert.False(MainWindow.ShouldSkipHeightFogItem(hdrpEnv, fogItem, enableFog: true, out var activeFog));
        Assert.Same(heightFog, activeFog);
        Assert.False(MainWindow.ShouldSkipHeightFogItem(hdrpEnv, normalItem, enableFog: false, out var nonFog));
        Assert.Null(nonFog);

        Assert.True(MainWindow.AreShadowsSupportedForEnvironment(hdrpEnv));
        Assert.True(MainWindow.AreShadowsSupportedForEnvironment(urpEnv));
        Assert.True(MainWindow.AreShadowsSupportedForEnvironment(null));

        string hdrpStatus = MainWindow.FormatScene3DShaderStatusText(
            realReadyMaterialCount: 10,
            fallbackMaterialCount: 0,
            loadingMore: false,
            shadowsEnabled: MainWindow.AreShadowsSupportedForEnvironment(hdrpEnv),
            hasSkybox: false,
            skyboxEnabled: true,
            realReadyUniqueMaterialCount: 5,
            unavailableMaterialCount: 0);
        Assert.Contains("Shadows", hdrpStatus);
        Assert.Equal("10 real shaders (5 mats) · Shadows", hdrpStatus);
    }

    private static Shader BuildSyntheticSerializedShader(
        (string[] Keywords, byte[] Bytecode)[] vsVariants,
        (string[] Keywords, byte[] Bytecode)[] psVariants)
    {
        var keywordToIndex = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var keywordList = new List<string>();
        ushort IndexOfKeyword(string kw)
        {
            if (!keywordToIndex.TryGetValue(kw, out ushort idx))
            {
                idx = (ushort)keywordList.Count;
                keywordToIndex.Add(kw, idx);
                keywordList.Add(kw);
            }
            return idx;
        }

        // Build uncompressed D3D11 program segment: [int32 entryCount][entryCount * (offset, length, segment)][entry blobs...].
        var entryPayloads = new List<byte[]>();
        byte[] BuildSubProgramEntry(ShaderGpuProgramType gpuType, byte[] dxbc)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020); // m_Version
            bw.Write((int)gpuType);
            bw.Write(0); bw.Write(0); bw.Write(0); // 12B header
            bw.Write(0); // 4B extended header (>= 201608170)
            bw.Write(0); // m_KeywordsSize
            var programCode = new byte[6 + dxbc.Length];
            programCode[0] = 1; // standard DXBC prefix (6 bytes)
            dxbc.CopyTo(programCode.AsSpan(6));
            bw.Write(programCode.Length);
            bw.Write(programCode);
            while ((ms.Position & 3) != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        SerializedSubProgram MakeSubProgram(string[] keywords, ShaderGpuProgramType gpuType, byte[] dxbc)
        {
            uint blobIndex = (uint)entryPayloads.Count;
            entryPayloads.Add(BuildSubProgramEntry(gpuType, dxbc));
            var sp = (SerializedSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubProgram));
            sp.m_BlobIndex = blobIndex;
            sp.m_GpuProgramType = gpuType;
            sp.m_ShaderHardwareTier = 0;
            sp.m_KeywordIndices = keywords.Select(IndexOfKeyword).ToArray();
            sp.m_Parameters = null;
            sp.m_ConstantBuffers = [];
            sp.m_ConstantBufferBindings = [];
            sp.m_VectorParams = [];
            sp.m_MatrixParams = [];
            sp.m_TextureParams = [];
            sp.m_BufferParams = [];
            sp.m_UAVParams = [];
            sp.m_Samplers = [];
            return sp;
        }

        var vsSubs = vsVariants.Select(v => MakeSubProgram(v.Keywords, ShaderGpuProgramType.DX11VertexSM50, v.Bytecode)).ToArray();
        var psSubs = psVariants.Select(p => MakeSubProgram(p.Keywords, ShaderGpuProgramType.DX11PixelSM50, p.Bytecode)).ToArray();

        byte[] rawSegment;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(entryPayloads.Count);
            int headerBytes = 4 + entryPayloads.Count * 12;
            int offset = headerBytes;
            for (int i = 0; i < entryPayloads.Count; i++)
            {
                bw.Write(offset);
                bw.Write(entryPayloads[i].Length);
                bw.Write(0); // segment 0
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
        var passState = CreateSyntheticSerializedShaderState(false, [CreateSerializedBlend(1f, 0f, 1f, 0f, 0f, 0f, 15f)]);
        passState.m_Name = "ForwardLit";
        passState.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        passState.m_Tags.tags = [new KeyValuePair<string, string>("LightMode", "ForwardOnly")];

        var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        pass.m_Type = PassType.Normal;
        pass.m_State = passState;
        pass.m_Tags = passState.m_Tags;
        pass.m_NameIndices = [];
        pass.progVertex = MakeProgram(vsSubs);
        pass.progFragment = MakeProgram(psSubs);
        pass.progGeometry = emptyProg;
        pass.progHull = emptyProg;
        pass.progDomain = emptyProg;

        var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
        subShader.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        subShader.m_Tags.tags = [new KeyValuePair<string, string>("RenderPipeline", "HDRenderPipeline")];
        subShader.m_Passes = [pass];

        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = [];

        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "HDRP/SyntheticSerializedInvariantVs";
        form.m_FallbackName = "";
        form.m_PropInfo = propInfo;
        form.m_Dependencies = [];
        form.m_KeywordNames = keywordList.ToArray();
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

    // -------------------------------------------------------------------------
    // 8. HDRP Volume Exposure, Sky Backdrop, Prefiltered Probe IBL, Tonemapping & Fog Gate
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpDynamicExposure_ScalesDirectLightingAndExposureTextureWithoutDoubleExposingGBuffer3()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 64;

        Scene3DEnvironmentInfo MakeEnv(float fixedEv100) => new()
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        IsGlobal: true,
                        Priority: 0f,
                        Weight: 1f,
                        BlendDistance: 0f,
                        Layer: 0,
                        VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(SkyType: Scene3DHdrpSkyType.None),
                        Exposure: new Scene3DHdrpExposureOverride(
                            Mode: Scene3DHdrpExposureMode.Fixed,
                            FixedExposure: fixedEv100),
                        Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.None))
                ])
        };

        var envEv0 = MakeEnv(0.0f);
        var envEvMinus2 = MakeEnv(-2.0f);
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, envEv0);

        // Left quad: pure diffuse lit by directional sun (no emission -> GBuffer3 holds no-emission marker).
        var litDiffuseMat = PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpExposureLitDiffuse",
            diffuseAndAo: new NumericsVector4(0.55f, 0.55f, 0.55f, 1.0f),
            perceptualRoughness: 0.7f,
            specularF0: NumericsVector4.Zero,
            rawEmission: null,
            prepareOptions);

        // Right quad: zero diffuse + pre-exposed emission reading _ExposureTexture.x (matches real HDRP/Lit GBuffer PS).
        var preExposedEmissionMat = PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpExposurePreExposedEmission",
            diffuseAndAo: new NumericsVector4(0f, 0f, 0f, 1.0f),
            perceptualRoughness: 0.7f,
            specularF0: NumericsVector4.Zero,
            rawEmission: new NumericsVector3(0.18f, 0.08f, 0.04f),
            prepareOptions);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, litDiffuseMat);
        renderer.AddMaterial(2, preExposedEmissionMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix((float)width / height),
            camera.Position);

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 0.8f, 0f, true);
        var lightingEv0 = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], envEv0), true, envEv0, camera.Position);
        var lightingEvMinus2 = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], envEvMinus2), true, envEvMinus2, camera.Position);

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.8f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.1f, 0f, 0f), ViewDepth: 4f),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.8f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(1.1f, 0f, 0f), ViewDepth: 4f)
        ];
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var frameEv0 = renderer.Render(draws, view, projection, eye, width, height, 0f, CancellationToken.None, renderOptions, lightingEv0, camera.NearPlane, camera.FarPlane);
        var frameEvMinus2 = renderer.Render(draws, view, projection, eye, width, height, 0f, CancellationToken.None, renderOptions, lightingEvMinus2, camera.NearPlane, camera.FarPlane);

        var (leftX, leftY) = ProjectWorldToPixel(new NumericsVector3(-1.1f, 0f, 0f), view, projection, width, height);
        var (rightX, rightY) = ProjectWorldToPixel(new NumericsVector3(1.1f, 0f, 0f), view, projection, width, height);

        var lit0 = ReadPixel(frameEv0.RgbaPixels, width, leftX, leftY);
        var litM2 = ReadPixel(frameEvMinus2.RgbaPixels, width, leftX, leftY);
        var em0 = ReadPixel(frameEv0.RgbaPixels, width, rightX, rightY);
        var emM2 = ReadPixel(frameEvMinus2.RgbaPixels, width, rightX, rightY);

        static float SrgbByteToLinear(byte b)
        {
            float s = b / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }

        float litRatio = SrgbByteToLinear(litM2.R) / MathF.Max(SrgbByteToLinear(lit0.R), 1e-5f);
        float emRatio = SrgbByteToLinear(emM2.R) / MathF.Max(SrgbByteToLinear(em0.R), 1e-5f);
        float expectedEvM2Linear = 0.18f * HdrpVolumeSettings.Evaluate(envEvMinus2.HdrpVolumes, eye).Exposure.ExposureMultiplier;
        float actualEvM2Linear = SrgbByteToLinear(emM2.R);

        _output.WriteLine($"HDRP Exposure: lit EV0={lit0} EV-2={litM2} (ratio={litRatio:F2}), preExposedEmission EV0={em0} EV-2={emM2} (ratio={emRatio:F2}, actualLin={actualEvM2Linear:F3}, expectedLin={expectedEvM2Linear:F3})");

        // EV100=-2 is 4x brighter than EV100=0 in linear radiance for BOTH direct lighting and pre-exposed GBuffer3.
        Assert.InRange(litRatio, 3.3f, 4.7f);
        Assert.InRange(emRatio, 3.3f, 4.7f);
        // If GBuffer3 had been double-exposed (* E^2), linear R at EV-2 (E ~= 3.333) would clip to ~1.0 instead of ~0.60.
        Assert.InRange(actualEvM2Linear, expectedEvM2Linear - 0.06f, expectedEvM2Linear + 0.06f);
    }

    [Fact]
    public void HdrpSkyBackdrop_RendersGradientPhysicallyBasedHdriAndSolidColorAndHonorsEnableSkyboxToggle()
    {
        // Pure helper checks (also valid when D3D11 is unavailable).
        Assert.False(MainWindow.HasHdrpVolumeSky(null));
        Assert.False(MainWindow.HasHdrpVolumeSky(new Scene3DEnvironmentInfo { ActiveRenderPipeline = "HDRP" }));
        Assert.False(MainWindow.HasHdrpVolumeSky(new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpVolumes = new Scene3DHdrpVolumeStack(null, [new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0, VisualEnvironment: new(Scene3DHdrpSkyType.None))])
        }));
        Assert.True(MainWindow.HasHdrpVolumeSky(new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpVolumes = new Scene3DHdrpVolumeStack(null, [new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0, VisualEnvironment: new(Scene3DHdrpSkyType.Gradient))])
        }));
        Assert.True(MainWindow.HasHdrpVolumeSky(new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0, VisualEnvironment: new(Scene3DHdrpSkyType.None)),
                Volumes: [new Scene3DHdrpVolume(false, 1f, 1f, 0f, 0, VisualEnvironment: new(Scene3DHdrpSkyType.Hdri))])
        }));

        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 96;
        const int height = 96;

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 70f,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);

        var skyOnOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = true };
        var skyOffOpts = skyOnOpts with { EnableSkybox = false };

        Scene3DShaderFrame RenderSky(Scene3DHdrpVolume volume, Scene3DShaderRenderOptions opts,
            Scene3DCameraInfo? camInfo = null, Scene3DLightInfo? sun = null)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null, [volume])
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(sun == null ? [] : [sun], true, env, camera.Position) with { Camera = camInfo };
            return renderer.Render([], view, projection, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        }

        // 1. GradientSky: distinct Red top, Green middle, Blue bottom.
        var gradientVol = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Gradient),
            GradientSky: new(
                Sky: new(IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier, Multiplier: 1.5f),
                Top: new NumericsVector3(1.0f, 0.02f, 0.02f),
                Middle: new NumericsVector3(0.02f, 1.0f, 0.02f),
                Bottom: new NumericsVector3(0.02f, 0.02f, 1.0f),
                GradientDiffusion: 0.35f),
            Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
            Tonemapping: new(Scene3DHdrpTonemappingMode.None));

        // HDRP multiplies the vertical unit direction by diffusion. At 0.35 even the zenith
        // retains the middle color. Check the actual screen ray before testing saturated poles.
        var diffuseFrame = RenderSky(gradientVol, skyOnOpts);
        var diffuseTop = ReadPixel(diffuseFrame.RgbaPixels, width, width / 2, 4);
        var diffuseBottom = ReadPixel(diffuseFrame.RgbaPixels, width, width / 2, height - 5);
        float slope = (1f - 2f * 4.5f / height) * MathF.Tan(camera.FovDegrees * MathF.PI / 360f);
        float factor = slope / MathF.Sqrt(1f + slope * slope) * 0.35f;
        float radiance = float.Lerp(0.02f, 1f, factor) * 1.5f / 1.2f;
        float expectedChannel = (1.055f * MathF.Pow(radiance, 1f / 2.4f) - 0.055f) * 255f;
        Assert.InRange(MathF.Abs(diffuseTop.R - expectedChannel), 0f, 1f);
        Assert.InRange(MathF.Abs(diffuseBottom.B - expectedChannel), 0f, 1f);
        Assert.Equal(255, diffuseTop.G);
        Assert.Equal(255, diffuseBottom.G);
        var gradFrame = RenderSky(gradientVol with
        {
            GradientSky = gradientVol.GradientSky! with { GradientDiffusion = 2f }
        }, skyOnOpts);
        var gradTop = ReadPixel(gradFrame.RgbaPixels, width, width / 2, 4);
        var gradMid = ReadPixel(gradFrame.RgbaPixels, width, width / 2, height / 2);
        var gradBot = ReadPixel(gradFrame.RgbaPixels, width, width / 2, height - 5);
        _output.WriteLine($"GradientSky: top={gradTop}, mid={gradMid}, bot={gradBot}");
        Assert.True(gradTop.R > gradTop.G + 30 && gradTop.R > gradTop.B + 30, $"Expected red top, got {gradTop}.");
        Assert.True(gradMid.G > gradMid.R + 40 && gradMid.G > gradMid.B + 40, $"Expected green horizon, got {gradMid}.");
        Assert.True(gradBot.B > gradBot.R + 30 && gradBot.B > gradBot.G + 30, $"Expected blue bottom, got {gradBot}.");

        // EnableSkybox = false must suppress the sky backdrop cleanly.
        var gradOffFrame = RenderSky(gradientVol, skyOffOpts);
        var gradOffMid = ReadPixel(gradOffFrame.RgbaPixels, width, width / 2, height / 2);
        Assert.True(gradOffMid.R < 5 && gradOffMid.G < 5 && gradOffMid.B < 5, $"Expected dark background with EnableSkybox=false, got {gradOffMid}.");

        // 2. PhysicallyBasedSky: bright blue-tinted horizon vs dark zenithTint=(0,0,0).
        var pbsVol = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.PhysicallyBased),
            PhysicallyBasedSky: new(
                Sky: new(IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier, Multiplier: 2.0f),
                HorizonTint: new NumericsVector3(0.45f, 0.80f, 1.0f),
                ZenithTint: NumericsVector3.Zero,
                GroundTint: new NumericsVector3(0.05f, 0.05f, 0.05f)),
            Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: -1f),
            Tonemapping: new(Scene3DHdrpTonemappingMode.Neutral));

        var night = RenderSky(pbsVol, skyOnOpts);
        var unlitHorizon = ReadPixel(night.RgbaPixels, width, width / 2, height / 2);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, -NumericsVector3.UnitY, NumericsVector3.One, 1f, 0f, true);
        var excludedSun = RenderSky(pbsVol, skyOnOpts, sun: sun with { InteractsWithSky = false });
        Assert.Equal(unlitHorizon, ReadPixel(excludedSun.RgbaPixels, width, width / 2, height / 2));
        var pbsFrame = RenderSky(pbsVol, skyOnOpts, sun: sun);
        var pbsHorizon = ReadPixel(pbsFrame.RgbaPixels, width, width / 2, height / 2);
        var pbsUpper = ReadPixel(pbsFrame.RgbaPixels, width, width / 2, 4);
        _output.WriteLine($"PhysicallyBasedSky: horizon={pbsHorizon}, upper={pbsUpper}");
        Assert.True(pbsHorizon.B > unlitHorizon.B);
        Assert.True(pbsHorizon.B > 60 && pbsHorizon.B > pbsUpper.B + 15,
            $"Expected PhysicallyBasedSky horizon ({pbsHorizon}) brighter than dark-zenith upper sky ({pbsUpper}).");

        // 3. HDRISky: directional colored cubemap (-Z = red, +X = green, -X = blue) verifies sampling + rotation.
        var hdriRef = new Scene3DAssetRef("synthetic_hdri_file", 4242L);
        var hdriTex = CreateDirectionalRgba16FloatCubemap(
            size: 16,
            posX: new NumericsVector3(0.05f, 2.0f, 0.05f),
            negX: new NumericsVector3(0.05f, 0.05f, 2.0f),
            posY: new NumericsVector3(0.5f, 0.5f, 0.5f),
            negY: new NumericsVector3(0.1f, 0.1f, 0.1f),
            posZ: new NumericsVector3(2.0f, 2.0f, 0.05f),
            negZ: new NumericsVector3(2.0f, 0.05f, 0.05f));
        renderer.AddHdrpSkyCubemap(hdriRef.EffectiveUniqueId, hdriTex);

        var hdriRot0Vol = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Hdri),
            HdriSky: new(
                Sky: new(Rotation: 0f, IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier, Multiplier: 1.0f),
                Cubemap: hdriRef),
            Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
            Tonemapping: new(Scene3DHdrpTonemappingMode.None));
        var hdriRot90Vol = hdriRot0Vol with
        {
            HdriSky = new(
                Sky: new(Rotation: 90f, IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier, Multiplier: 1.0f),
                Cubemap: hdriRef)
        };

        var hdri0Px = ReadPixel(RenderSky(hdriRot0Vol, skyOnOpts).RgbaPixels, width, width / 2, height / 2);
        var hdri90Px = ReadPixel(RenderSky(hdriRot90Vol, skyOnOpts).RgbaPixels, width, width / 2, height / 2);
        _output.WriteLine($"HDRISky: rot0={hdri0Px}, rot90={hdri90Px}");
        Assert.True(hdri0Px.R > 180 && hdri0Px.R > hdri0Px.G + 80 && hdri0Px.R > hdri0Px.B + 80,
            $"Expected red -Z face at rot=0, got {hdri0Px}.");
        Assert.True(hdri90Px.R < 100 && (hdri90Px.G > 180 || hdri90Px.B > 180),
            $"Expected rotated +/-X face (green or blue) at rot=90, got {hdri90Px}.");

        // 4. Camera ClearColorMode.Color renders BackgroundColorHdr pre-exposed by E.
        var colorClearCam = new Scene3DCameraInfo(
            Source: new Scene3DAssetRef("synthetic_cam", 1L),
            Name: "ColorClearCam",
            PositionRH: camera.Position,
            ForwardRH: -NumericsVector3.UnitZ,
            UpRH: NumericsVector3.UnitY,
            NearClip: 0.2f,
            FarClip: 50f,
            FieldOfView: 70f,
            OrthographicSize: null,
            CullingMask: uint.MaxValue,
            IsActive: true,
            IsMain: true,
            IsOverlay: false,
            Lens: null,
            Grading: null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                ClearColorMode: Scene3DHdrpClearColorMode.Color,
                BackgroundColorHdr: new NumericsVector4(0.05f, 0.25f, 0.85f, 1.0f),
                VolumeLayerMask: uint.MaxValue)
        };
        var clearColorPx = ReadPixel(RenderSky(gradientVol, skyOnOpts, colorClearCam).RgbaPixels, width, width / 2, height / 2);
        _output.WriteLine($"ClearColorMode.Color: center={clearColorPx}");
        Assert.True(clearColorPx.B > 160 && clearColorPx.B > clearColorPx.R + 80,
            $"Expected blue solid background for ClearColorMode.Color, got {clearColorPx}.");
    }

    [Fact]
    public void HdrpSpecularIbl_SingleMipProbeGeneratesPrefilteredMipsAndRespectsIndirectLightingMultiplier()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 64;

        // Build a 1-mip Rgba16Float probe cubemap where +Z (face 4, specular reflection dir at quad center)
        // has a tight bright white center spot on a dark hemisphere so smooth mirror hits it sharply while
        // rough prefiltered mips blur it across the face.
        var probeCube = CreateSpotSingleMipCubemap(size: 32, spotHalfWidth: 3, spotIntensity: 2.2f, background: 0.02f);
        Assert.Equal(1, probeCube.MipCount);

        Scene3DEnvironmentInfo MakeEnv(float reflMult, float probeMult) => new()
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        IndirectLighting: new(
                            IndirectDiffuseMultiplier: 1.0f,
                            ReflectionLightingMultiplier: reflMult,
                            ReflectionProbeIntensityMultiplier: probeMult),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None))
                ])
        };

        var envBase = MakeEnv(reflMult: 1.0f, probeMult: 1.0f);
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, envBase);

        var smoothMetal = PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpIblSmooth",
            diffuseAndAo: new NumericsVector4(0f, 0f, 0f, 1.0f),
            perceptualRoughness: 0.02f,
            specularF0: new NumericsVector4(1f, 1f, 1f, 0f),
            rawEmission: null,
            prepareOptions);
        var roughMetal = PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpIblRough",
            diffuseAndAo: new NumericsVector4(0f, 0f, 0f, 1.0f),
            perceptualRoughness: 0.85f,
            specularF0: new NumericsVector4(1f, 1f, 1f, 0f),
            rawEmission: null,
            prepareOptions);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, smoothMetal);
        renderer.AddMaterial(2, roughMetal);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var probeInfo = new Scene3DReflectionProbeInfo(
            Name: "SyntheticHdrpProbe",
            WorldPositionRH: NumericsVector3.Zero,
            BoxSize: new NumericsVector3(40f, 40f, 40f),
            BoxOffsetRH: NumericsVector3.Zero,
            Intensity: 1.0f,
            BlendDistance: 1.0f,
            BoxProjection: false,
            Importance: 1,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("synthetic_probe", 1L),
            CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            ProbeWeight = 1.0f,
            LightLayerMask = uint.MaxValue
        };
        var gpuProbe = MainWindow.ConvertReflectionProbeToGpuEntry(probeInfo, probeCube, TextureFormat.RGBAHalf, out _);
        renderer.SetReflectionProbes([gpuProbe]);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix((float)width / height),
            camera.Position);

        var centerWorld = NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f);
        Scene3DShaderDraw[] smoothDraws = [new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: centerWorld, ViewDepth: 4f)];
        Scene3DShaderDraw[] roughDraws = [new(0, MaterialKey: 2, MeshKey: 1, WorldUnity: centerWorld, ViewDepth: 4f)];
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        (byte Smooth, byte Rough) RenderMultipliers(float reflMult, float probeMult)
        {
            var env = MakeEnv(reflMult, probeMult);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
            var smoothFrame = renderer.Render(smoothDraws, view, projection, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            var roughFrame = renderer.Render(roughDraws, view, projection, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            return (ReadPixel(smoothFrame.RgbaPixels, width, width / 2, height / 2).R,
                    ReadPixel(roughFrame.RgbaPixels, width, width / 2, height / 2).R);
        }

        var (smoothZero, roughZero) = RenderMultipliers(0f, 1f);
        var (smoothOne, roughOne) = RenderMultipliers(1f, 1f);
        var (smoothBoost, roughBoost) = RenderMultipliers(3f, 2f);

        _output.WriteLine($"HDRP Specular IBL: mult0=({smoothZero},{roughZero}), mult1=({smoothOne},{roughOne}), mult3x2=({smoothBoost},{roughBoost})");

        Assert.True(smoothZero < 4 && roughZero < 4, $"Expected dark surface when ReflectionLightingMultiplier=0, got ({smoothZero},{roughZero}).");
        // At center pixel, V = N = +Z so R = +Z hits the tight spot dead center on smooth mirror, while rough samples the blurred prefiltered mip.
        Assert.True(smoothOne > 200, $"Expected bright smooth specular IBL from center spot, got {smoothOne}.");
        Assert.True(roughOne > 25 && roughOne < smoothOne - 45,
            $"Expected rough specular IBL ({roughOne}) to be softened via generated prefiltered mips relative to smooth ({smoothOne}).");
        Assert.True(roughBoost > roughOne + 30,
            $"Expected ReflectionLightingMultiplier*ProbeMultiplier to brighten rough IBL: base={roughOne}, boosted={roughBoost}.");
    }

    [Fact]
    public void HdrpTonemappingAndColorAdjustments_NeutralAcesNoneFilterPostExposureSaturationHueShift_AndGlslTranslation()
    {
        // Verify all new HDRP SM 4.0/5.0 built-in pixel shaders translate cleanly to GLSL 4.50 core for OpenGL compatibility.
        foreach (var (vs, ps) in new[]
        {
            (SceneRendererBuiltinShaders.CubemapPrefilterVs, SceneRendererBuiltinShaders.HdrpSkyCopyPs),
            (SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpSkyStripPs),
            (SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpSkyBackdropPs),
            (SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpTonemapResolvePs),
            (SceneRendererBuiltinShaders.FullscreenVs, HdrpDeferredLighting.SceneFragment.Value.Bytecode)
        })
        {
            var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                vs,
                ps,
                GlslTargetProfile.OpenGl45Core));
            Assert.NotNull(translated.Fragment);
            Assert.Contains("void main()", translated.Fragment!.GlslSource, StringComparison.Ordinal);
        }

        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        var baseEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, baseEnv);

        // Mat 1: High-dynamic-range warm orange surface (2.6, 0.75, 0.15) to separate None / Neutral / ACES curves.
        renderer.AddMaterial(1, PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpTonemapHdrQuad",
            NumericsVector4.Zero, 0.5f, NumericsVector4.Zero,
            new NumericsVector3(2.6f, 0.75f, 0.15f), prepareOptions));
        // Mat 2: Mid-gray neutral surface (0.35, 0.35, 0.35) for PostExposure and ColorFilter.
        renderer.AddMaterial(2, PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpGradingGrayQuad",
            NumericsVector4.Zero, 0.5f, NumericsVector4.Zero,
            new NumericsVector3(0.35f, 0.35f, 0.35f), prepareOptions));
        // Mat 3: Vivid red surface (0.85, 0.06, 0.06) for Saturation and HueShift.
        renderer.AddMaterial(3, PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpGradingRedQuad",
            NumericsVector4.Zero, 0.5f, NumericsVector4.Zero,
            new NumericsVector3(0.85f, 0.06f, 0.06f), prepareOptions));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 3f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        (byte R, byte G, byte B, byte A) RenderCenter(int matKey, Scene3DHdrpTonemappingMode mode, Scene3DHdrpColorAdjustmentsOverride? colorAdj = null)
        {
            // Choose FixedExposure such that E == 1.0 (lensAttenuation = 1.2 -> EV100 = log2(1/1.2)).
            float evUnit = -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation);
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null,
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: evUnit),
                        Tonemapping: new(mode),
                        ColorAdjustments: colorAdj)
                ])
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
            Scene3DShaderDraw[] draws = [new(0, matKey, 1, NumericsMatrix4x4.CreateScale(3f, 3f, 1f), 3f)];
            var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            return ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        }

        // 1. None vs Neutral vs ACES tonemapping curves on HDR (2.6, 0.75, 0.15)
        var pxNone = RenderCenter(1, Scene3DHdrpTonemappingMode.None);
        var pxNeutral = RenderCenter(1, Scene3DHdrpTonemappingMode.Neutral);
        var pxAces = RenderCenter(1, Scene3DHdrpTonemappingMode.Aces);
        _output.WriteLine($"HDRP Tonemapping (2.6,0.75,0.15): None={pxNone}, Neutral={pxNeutral}, ACES={pxAces}");
        Assert.Equal(255, pxNone.R);
        Assert.True(pxNeutral.R < 252 && pxNeutral.R > 180, $"Expected Neutral smooth highlight roll-off, got {pxNeutral}.");
        Assert.True(pxAces.R < 252 && pxAces.R > 170, $"Expected ACES highlight roll-off, got {pxAces}.");
        Assert.NotEqual(pxNeutral, pxAces);
        Assert.True(Math.Abs(pxNeutral.B - pxAces.B) >= 6 || Math.Abs(pxNeutral.G - pxAces.G) >= 6,
            $"Expected distinct Neutral ({pxNeutral}) vs ACES ({pxAces}) curves.");

        // 2. PostExposure & ColorFilter on neutral gray
        var grayBase = RenderCenter(2, Scene3DHdrpTonemappingMode.Neutral);
        var grayBoost = RenderCenter(2, Scene3DHdrpTonemappingMode.Neutral, new(PostExposure: 1.5f));
        var grayRedFilter = RenderCenter(2, Scene3DHdrpTonemappingMode.Neutral, new(ColorFilter: new NumericsVector3(1.0f, 0.12f, 0.12f)));
        _output.WriteLine($"HDRP ColorAdjustments gray: base={grayBase}, postExp+1.5={grayBoost}, redFilter={grayRedFilter}");
        Assert.True(grayBoost.R > grayBase.R + 30, $"Expected PostExposure +1.5 to brighten gray: {grayBase} -> {grayBoost}.");
        Assert.True(grayRedFilter.R > grayRedFilter.G + 55 && grayRedFilter.R > grayRedFilter.B + 55,
            $"Expected red ColorFilter to tint neutral gray red, got {grayRedFilter}.");

        // 3. Saturation (-100) and HueShift (+120 deg) on vivid red
        var redBase = RenderCenter(3, Scene3DHdrpTonemappingMode.Neutral);
        var redDesat = RenderCenter(3, Scene3DHdrpTonemappingMode.Neutral, new(Saturation: -100f));
        var redHue120 = RenderCenter(3, Scene3DHdrpTonemappingMode.Neutral, new(HueShift: 120f));
        _output.WriteLine($"HDRP ColorAdjustments red: base={redBase}, sat-100={redDesat}, hue+120={redHue120}");
        Assert.True(redBase.R > redBase.G + 80, $"Expected vivid red baseline, got {redBase}.");
        Assert.True(Math.Abs(redDesat.R - redDesat.G) <= 3 && Math.Abs(redDesat.G - redDesat.B) <= 3,
            $"Expected Saturation=-100 to produce neutral gray, got {redDesat}.");
        Assert.True(redHue120.G > redHue120.R + 40 && redHue120.G > redHue120.B + 40,
            $"Expected HueShift=+120 to rotate red toward green, got {redHue120}.");
    }

    [Fact]
    public void HdrpHeightFog_EnableFogFalse_SkipsHeightFogDrawAndZeroesIntensityPatch()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        var globalVectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["AHF_FogColorStart"] = new(0.95f, 0.10f, 0.10f, 1.0f),
            ["AHF_FogIntensity"] = new(0.90f, 0f, 0f, 0f),
            ["AHF_FogHeightStart"] = new(0.0f, 0f, 0f, 0f),
            ["AHF_FogDistanceEnd"] = new(100.0f, 0f, 0f, 0f)
        };
        var heightFog = new Scene3DHeightFog(
            new Scene3DAssetRef("synthetic_fog_scene", 99),
            RenderQueue: 3001,
            CameraRelativeBasis: NumericsMatrix4x4.Identity,
            Volumes: []);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            ShaderVectors = globalVectors,
            HeightFog = heightFog
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var greenBackdrop = PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpFogBackdrop",
            NumericsVector4.Zero, 0.5f, NumericsVector4.Zero,
            new NumericsVector3(0.05f, 0.75f, 0.10f), prepareOptions);

        var fogVs = HdrpDxbc.BuildWorldTransformVsStage();
        var fogPs = HdrpDxbc.BuildHeightFogSamplePsStage();
        var fogPass = new SyntheticPassDef("HeightFog", "ForwardOnly", [([], fogVs)], [([], fogPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false }
        };
        var fogSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline", ["Queue"] = "Transparent" },
            "",
            [fogPass]);
        var fogScene = ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/AtmosphericHeightFog", [fogSub]), sceneOptions: prepareOptions);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, greenBackdrop);
        renderer.AddMaterial(2, fogScene);
        AddUnitQuadMesh(renderer, meshKey: 1);
        AddUnitCubeMesh(renderer, meshKey: 2);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 80f
        };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);

        var bgDraw = new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(4f, 4f, 1f), ViewDepth: 4f);
        var fogDraw = new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 2, WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 0f, HeightFog: heightFog);

        var fogOnOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = true };
        var fogOffOpts = fogOnOpts with { EnableFog = false };

        var noFogDrawFrame = renderer.Render([bgDraw], view, proj, eye, size, size, 0f, CancellationToken.None, fogOffOpts, lighting, camera.NearPlane, camera.FarPlane);
        var fogEnabledFrame = renderer.Render([bgDraw, fogDraw], view, proj, eye, size, size, 0f, CancellationToken.None, fogOnOpts, lighting, camera.NearPlane, camera.FarPlane);
        var fogDisabledFrame = renderer.Render([bgDraw, fogDraw], view, proj, eye, size, size, 0f, CancellationToken.None, fogOffOpts, lighting, camera.NearPlane, camera.FarPlane);

        var pxOn = ReadPixel(fogEnabledFrame.RgbaPixels, size, size / 2, size / 2);
        var pxOff = ReadPixel(fogDisabledFrame.RgbaPixels, size, size / 2, size / 2);
        int diffVsNoFog = CountDifferingPixels(noFogDrawFrame.RgbaPixels, fogDisabledFrame.RgbaPixels);
        _output.WriteLine($"HDRP EnableFog gate: on={pxOn}, off={pxOff}, diffVsNoFogDraw={diffVsNoFog}px");

        Assert.True(pxOn.R > 160 && pxOn.R > pxOn.G + 80, $"Expected red HeightFog when EnableFog=true, got {pxOn}.");
        Assert.True(pxOff.G > 140 && pxOff.G > pxOff.R + 60, $"Expected green backdrop when EnableFog=false, got {pxOff}.");
        Assert.Equal(0, diffVsNoFog);
    }

    [Fact]
    public void HdrpMaterialIds_AllSixMaterialFeaturesAndClearCoat_RenderDistinctResponsesOnHdrp14AndHdrp17()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        static float PackHdrp14MatIdCoat(int matId, float coatMask)
        {
            int coatInt = Math.Clamp((int)MathF.Round(coatMask * 31f), 0, 31);
            return ((matId & 7) * 32 + coatInt) / 255f;
        }
        static float PackHdrp17MatIdCoat(int matId, float coatMask, bool coloredTransmission = false)
        {
            if (matId == 2)
            {
                if (coloredTransmission)
                    return ((matId & 7) | 8 | (15 << 4)) / 255f;
                int coat4 = Math.Clamp((int)MathF.Round(coatMask * 15f), 0, 15);
                return ((matId & 7) | (coat4 << 4)) / 255f;
            }
            int coat5 = Math.Clamp((int)MathF.Round(coatMask * 31f), 0, 31);
            return ((matId & 7) | (coat5 << 3)) / 255f;
        }
        static float PackProfileAndMask(int profileIdx, float mask)
        {
            int m = Math.Clamp((int)MathF.Round(mask * 15f), 0, 15);
            return ((profileIdx & 15) * 16 + m) / 255f;
        }

        var redProfile = new Scene3DHdrpDiffusionProfile(
            Hash: 0x12345678u,
            ScatteringDistance: new NumericsVector3(3.0f, 0.25f, 0.15f),
            ScatteringDistanceMultiplier: 1.0f,
            TransmissionTintLinear: new NumericsVector3(3.5f, 0.2f, 0.1f),
            ThicknessRemap: new System.Numerics.Vector2(0.05f, 0.5f),
            WorldScale: 1.0f,
            Ior: 1.4f,
            TransmissionMode: 1u,
            TexturingMode: 0u);

        Scene3DEnvironmentInfo MakeEnv(int gen) => new()
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0, HdrpGeneration: gen),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None))
                ],
                DiffusionProfiles: [redProfile])
        };

        var env14 = MakeEnv(14);
        var env17 = MakeEnv(17);
        var opts14 = Scene3DShaderPrepareOptions.ForEnvironment(null, env14);
        var opts17 = Scene3DShaderPrepareOptions.ForEnvironment(null, env17);

        // 1. Standard (ID 0), SSS (ID 1), Translucent (ID 2, profile 1), SSS+Trans (ID 3, profile 1),
        //    Anisotropy (ID 4), Iridescence (ID 5), ClearCoat (ID 0 + coatMask=1), HDRP17 Translucent & ColoredTrans.
        var standardMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatStandard",
            new(0.8f, 0.8f, 0.8f, 1f), 0.7f, new(0.22f, 0.22f, 0.22f, PackHdrp14MatIdCoat(0, 0f)), null, opts14);
        var translucentMat14 = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatTranslucent14",
            new(0.9f, 0.9f, 0.9f, 1f), 0.5f, new(1f, 0.1f, PackProfileAndMask(1, 1f), PackHdrp14MatIdCoat(2, 0f)), null, opts14);
        var sssTransMat14 = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatSssTrans14",
            new(0.9f, 0.9f, 0.9f, 1f), 0.5f, new(1f, 0.1f, PackProfileAndMask(1, 1f), PackHdrp14MatIdCoat(3, 0f)), null, opts14);
        var anisoPosMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatAnisoPos",
            new(0.9f, 0.9f, 0.9f, 1f), 0.35f, new(0.95f, 0.0f, 0.95f, PackHdrp14MatIdCoat(4, 0f)), null, opts14);
        var anisoNegMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatAnisoNeg",
            new(0.9f, 0.9f, 0.9f, 1f), 0.35f, new(0.05f, 0.0f, 0.95f, PackHdrp14MatIdCoat(4, 0f)), null, opts14);
        var iridMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatIridescence",
            new(0.0f, 0.0f, 0.0f, 1f), 0.72f, new(1.0f, 0.42f, 0.0f, PackHdrp14MatIdCoat(5, 0f)), null, opts14);
        var roughNoCoat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatRoughNoCoat",
            new(0.02f, 0.02f, 0.02f, 1f), 0.90f, new(0.22f, 0.22f, 0.22f, PackHdrp14MatIdCoat(0, 0f)), null, opts14);
        var roughWithCoat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatRoughWithCoat",
            new(0.02f, 0.02f, 0.02f, 1f), 0.90f, new(0.22f, 0.22f, 0.22f, PackHdrp14MatIdCoat(0, 1f)), null, opts14);
        var translucentMat17 = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatTranslucent17",
            new(0.9f, 0.9f, 0.9f, 1f), 0.5f, new(1f, 0.1f, PackProfileAndMask(1, 1f), PackHdrp17MatIdCoat(2, 0f)), null, opts17);
        var coloredTrans17 = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMatColoredTrans17",
            new(0.9f, 0.9f, 0.9f, 1f), 0.5f, new(1f, 0.0f, 0.98f, PackHdrp17MatIdCoat(2, 0f, coloredTransmission: true)), null, opts17);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, standardMat);
        renderer.AddMaterial(2, translucentMat14);
        renderer.AddMaterial(3, sssTransMat14);
        renderer.AddMaterial(4, anisoPosMat);
        renderer.AddMaterial(5, anisoNegMat);
        renderer.AddMaterial(6, iridMat);
        renderer.AddMaterial(7, roughNoCoat);
        renderer.AddMaterial(8, roughWithCoat);
        renderer.AddMaterial(9, translucentMat17);
        renderer.AddMaterial(10, coloredTrans17);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var renderOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var quadWorld = NumericsMatrix4x4.CreateScale(3f, 3f, 1f);

        (byte R, byte G, byte B, byte A) RenderMat(int matKey, Scene3DEnvironmentInfo env, NumericsVector3 lightDirRh, NumericsVector3 camPosRh, float pitch = 0f, float yaw = MathF.PI)
        {
            var cam = new FreeFlyCameraState { Position = camPosRh, PitchRadians = pitch, YawRadians = yaw, NearPlane = 0.2f, FarPlane = 50f };
            var (v, p, e) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
            var sun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Normalize(lightDirRh), NumericsVector3.One, 3.0f, 0f, true,
                DirectionRH: NumericsVector3.Normalize(lightDirRh), IsSun: true);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, cam.Position);
            var frame = renderer.Render([new(0, matKey, 1, quadWorld, 4f)], v, p, e, size, size, 0f, CancellationToken.None, renderOpts, lighting, cam.NearPlane, cam.FarPlane);
            return ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        }

        // Back-lit (sun traveling along +Z, from behind the quad whose normal is +Z):
        var backLitDir = new NumericsVector3(0f, 0f, 1f);
        var frontCam = new NumericsVector3(0f, 0f, 4f);
        var stdBack = RenderMat(1, env14, backLitDir, frontCam);
        var trans14Back = RenderMat(2, env14, backLitDir, frontCam);
        var sssTrans14Back = RenderMat(3, env14, backLitDir, frontCam);
        var trans17Back = RenderMat(9, env17, backLitDir, frontCam);
        var colTrans17Back = RenderMat(10, env17, backLitDir, frontCam);

        // Front-lit for Iridescence & ClearCoat (sun traveling along -Z directly onto +Z face, hitting half-vector H = N):
        var frontLitDir = new NumericsVector3(0f, 0f, -1f);
        var iridFront = RenderMat(6, env14, frontLitDir, frontCam);
        var noCoatFront = RenderMat(7, env14, frontLitDir, frontCam);
        var withCoatFront = RenderMat(8, env14, frontLitDir, frontCam);

        // Oblique grazing illumination for Anisotropy (+0.9 vs -0.9 stretches specular along orthogonal axes):
        var obliqueDir = new NumericsVector3(0.55f, 0.0f, -0.835f);
        var obliqueCam = new NumericsVector3(-1.4f, 0f, 3.6f);
        var anisoPosPx = RenderMat(4, env14, obliqueDir, obliqueCam, yaw: MathF.PI - 0.36f);
        var anisoNegPx = RenderMat(5, env14, obliqueDir, obliqueCam, yaw: MathF.PI - 0.36f);

        _output.WriteLine(
            $"HDRP Materials: stdBack={stdBack}, trans14={trans14Back}, sssTrans14={sssTrans14Back}, " +
            $"trans17={trans17Back}, colTrans17={colTrans17Back}, irid={iridFront}, " +
            $"noCoat={noCoatFront}, withCoat={withCoatFront}, anisoPos={anisoPosPx}, anisoNeg={anisoNegPx}");

        Assert.True(stdBack.R < 5 && stdBack.G < 5 && stdBack.B < 5, $"Standard back-lit should be dark, got {stdBack}.");
        Assert.True(trans14Back.R > 60 && trans14Back.R > trans14Back.G + 30, $"HDRP14 Translucent DiffusionProfile should transmit warm red light, got {trans14Back}.");
        Assert.True(sssTrans14Back.R > 60 && sssTrans14Back.R > sssTrans14Back.G + 30, $"HDRP14 SSS+Transmission should transmit warm red light, got {sssTrans14Back}.");
        Assert.True(trans17Back.R > 60 && trans17Back.R > trans17Back.G + 30, $"HDRP17 Translucent bit-packing should decode and transmit warm red light, got {trans17Back}.");
        Assert.True(colTrans17Back.R > 40 || colTrans17Back.G > 40 || colTrans17Back.B > 40, $"HDRP17 colored transmission RGB20 should transmit light, got {colTrans17Back}.");
        Assert.True(Math.Abs(iridFront.R - iridFront.G) > 10 || Math.Abs(iridFront.G - iridFront.B) > 10,
            $"Iridescence thin-film interference should produce chromatic specular shift, got {iridFront}.");
        Assert.True(withCoatFront.R > noCoatFront.R + 60,
            $"ClearCoat should add bright mirror specular lobe on rough dielectric: noCoat={noCoatFront}, withCoat={withCoatFront}.");
        Assert.NotEqual(anisoPosPx.R, anisoNegPx.R);
    }

    [Fact]
    public void HdrpSpecialLights_AreaRectBarnDoorsTubePyramidBoxAndCookies_RenderLiveOnGpu()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        // 1. Verify bounding sphere covers large corridor Area Rect & Tube lights without premature culling.
        HdrpLightTiles.ComputeLightBoundingSphere(
            HdrpRenderPipelineProvider.HdrpLightTypeRectangle,
            NumericsVector3.Zero, NumericsVector3.UnitZ, range: 10f, shapeWidth: 120f, shapeHeight: 4f,
            out var rectBoundCenter, out float rectRadius);
        Assert.True(rectRadius >= MathF.Sqrt(70f * 70f + 12f * 12f + 5f * 5f) - 1e-3f,
            $"Rect bounding sphere radius {rectRadius} must enclose entire BoxDistanceAttenuation volume.");
        Assert.Equal(5f, rectBoundCenter.Z, 3);

        HdrpLightTiles.ComputeLightBoundingSphere(
            HdrpRenderPipelineProvider.HdrpLightTypeTube,
            NumericsVector3.Zero, NumericsVector3.UnitZ, range: 8f, shapeWidth: 50f, shapeHeight: 0f,
            out _, out float tubeRadius);
        Assert.Equal(33f, tubeRadius, 3);

        const int size = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None))
                ])
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var whiteMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpSpecialLightReceiver",
            new(0.85f, 0.85f, 0.85f, 1f), 0.6f, new(0.22f, 0.22f, 0.22f, 0f), null, prepareOptions);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, whiteMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Build a 16x16 split 2D cookie: left half red, right half green.
        byte[] splitCookiePixels = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                int o = (y * 16 + x) * 4;
                bool left = x < 8;
                splitCookiePixels[o + 0] = left ? (byte)255 : (byte)0;
                splitCookiePixels[o + 1] = left ? (byte)0 : (byte)255;
                splitCookiePixels[o + 2] = 0;
                splitCookiePixels[o + 3] = 255;
            }
        }
        var splitCookieRef = new Scene3DAssetRef("synthetic_cookies", 101L);
        var splitCookieTex = new ShaderPreviewTexture(16, 16, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, splitCookiePixels, 1, 1, 1, 0f);
        // Build a Cube cookie with -Z (face 5) blue and +Z (face 4) yellow for Point light cookie test.
        var cubeCookieRef = new Scene3DAssetRef("synthetic_cookies", 102L);
        var cubeCookieTex = CreateDirectionalRgba16FloatCubemap(8,
            posX: new(0f, 0f, 0f), negX: new(0f, 0f, 0f),
            posY: new(0f, 0f, 0f), negY: new(0f, 0f, 0f),
            posZ: new(1f, 1f, 0f), negZ: new(0f, 0f, 1f));
        renderer.SetHdrpLightCookies(new Dictionary<string, ShaderPreviewTexture>(StringComparer.OrdinalIgnoreCase)
        {
            [splitCookieRef.EffectiveUniqueId] = splitCookieTex,
            [cubeCookieRef.EffectiveUniqueId] = cubeCookieTex
        });

        var cam = new FreeFlyCameraState { Position = new(0f, 0f, 6f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
        var renderOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var wallDraw = new Scene3DShaderDraw(0, 1, 1, NumericsMatrix4x4.CreateScale(5f, 5f, 1f), 6f);

        byte[] RenderWithLights(List<Scene3DLightInfo> lights, Scene3DShaderDraw[]? draws = null)
        {
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights(lights, env), true, env, cam.Position);
            return renderer.Render(draws ?? [wallDraw], view, proj, eye, size, size, 0f, CancellationToken.None, renderOpts, lighting, cam.NearPlane, cam.FarPlane).RgbaPixels;
        }

        // A. Area Rectangle light + Barn Doors narrowing test
        var rectWide = new Scene3DLightInfo("RectWide", (LightType)3, new(0f, 0f, 2f), NumericsVector3.One, 8f, 12f, true,
            DirectionRH: new(0f, 0f, -1f))
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, 0, GpuLightType: 6,
                RightLH: -NumericsVector3.UnitX, UpLH: NumericsVector3.UnitY,
                ShapeWidth: 1.5f, ShapeHeight: 1.5f, BarnDoorAngle: 90f, BarnDoorLength: 0.05f)
        };
        var rectNarrow = rectWide with
        {
            Name = "RectNarrow",
            Hdrp = rectWide.Hdrp!.Value with { BarnDoorAngle = 15f, BarnDoorLength = 1.6f }
        };
        var rectWideImg = RenderWithLights([rectWide]);
        var rectNarrowImg = RenderWithLights([rectNarrow]);
        var rectCenter = ReadPixel(rectWideImg, size, size / 2, size / 2);
        var (offX, offY) = ProjectWorldToPixel(new(2.0f, 0f, 0f), view, proj, size, size);
        var rectWideOff = ReadPixel(rectWideImg, size, offX, offY);
        var rectNarrowOff = ReadPixel(rectNarrowImg, size, offX, offY);

        // B. Area Tube light
        var tubeLight = new Scene3DLightInfo("Tube", (LightType)7, new(0f, 0f, 1.5f), new(0.3f, 0.7f, 1f), 6f, 10f, true,
            DirectionRH: new(0f, 0f, -1f))
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, 0, GpuLightType: 5,
                RightLH: NumericsVector3.UnitX, UpLH: NumericsVector3.UnitY, ShapeWidth: 3.0f, ShapeHeight: 0.1f)
        };
        var tubePx = ReadPixel(RenderWithLights([tubeLight]), size, size / 2, size / 2);

        // C. Spot Pyramid Projector with 2D split Red/Green Cookie
        var pyramidLight = new Scene3DLightInfo("PyramidCookie", LightType.Spot, new(0f, 0f, 2f), NumericsVector3.One, 14f, 12f, true,
            DirectionRH: new(0f, 0f, -1f), SpotAngle: 60f)
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, SpotShape: 1, GpuLightType: 3,
                RightLH: -NumericsVector3.UnitX, UpLH: NumericsVector3.UnitY, AspectRatio: 1.5f,
                CookieTextureRef: splitCookieRef, CookieMode: 1)
        };
        var pyrImg = RenderWithLights([pyramidLight]);
        var (pLeftX, pLeftY) = ProjectWorldToPixel(new(0.7f, 0f, 0f), view, proj, size, size);
        var (pRightX, pRightY) = ProjectWorldToPixel(new(-0.7f, 0f, 0f), view, proj, size, size);
        var (pOutX, pOutY) = ProjectWorldToPixel(new(3.5f, 0f, 0f), view, proj, size, size);
        var pyrLeft = ReadPixel(pyrImg, size, pLeftX, pLeftY);
        var pyrRight = ReadPixel(pyrImg, size, pRightX, pRightY);
        var pyrOutside = ReadPixel(pyrImg, size, pOutX, pOutY);

        // D. Spot Box Projector (orthographic, NO 1/d^2 falloff! Compare z=+0.5 vs z=-2.0 planes)
        var boxLight = new Scene3DLightInfo("BoxProj", LightType.Spot, new(0f, 0f, 3f), NumericsVector3.One, 1.8f, 20f, true,
            DirectionRH: new(0f, 0f, -1f))
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, ApplyRangeAttenuation: false, true, true, SpotShape: 2, GpuLightType: 4,
                RightLH: NumericsVector3.UnitX, UpLH: NumericsVector3.UnitY, ShapeWidth: 2.0f, ShapeHeight: 2.0f)
        };
        var nearPlane = new Scene3DShaderDraw(0, 1, 1, NumericsMatrix4x4.CreateScale(0.6f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.4f, 0f, 1.5f), 4.5f);
        var farPlane = new Scene3DShaderDraw(1, 1, 1, NumericsMatrix4x4.CreateScale(0.6f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(0.4f, 0f, -2.5f), 8.5f);
        var outPlane = new Scene3DShaderDraw(2, 1, 1, NumericsMatrix4x4.CreateScale(0.6f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(2.4f, 0f, 0f), 6f);
        var boxImg = RenderWithLights([boxLight], [nearPlane, farPlane, outPlane]);
        var (bnX, bnY) = ProjectWorldToPixel(new(-0.4f, 0f, 1.5f), view, proj, size, size);
        var (bfX, bfY) = ProjectWorldToPixel(new(0.4f, 0f, -2.5f), view, proj, size, size);
        var (boX, boY) = ProjectWorldToPixel(new(2.4f, 0f, 0f), view, proj, size, size);
        var boxNearPx = ReadPixel(boxImg, size, bnX, bnY);
        var boxFarPx = ReadPixel(boxImg, size, bfX, bfY);
        var boxOutPx = ReadPixel(boxImg, size, boX, boY);

        // E. Point light with Cube Cookie (light at z=+2 shining onto z=0 => lightToSample = (0,0,-2) => -Z blue face!)
        var pointCookieLight = new Scene3DLightInfo("PointCubeCookie", LightType.Point, new(0f, 0f, 2f), NumericsVector3.One, 14f, 12f, true,
            DirectionRH: new(0f, 0f, 1f))
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, 0, GpuLightType: 1,
                RightLH: NumericsVector3.UnitX, UpLH: NumericsVector3.UnitY,
                CookieTextureRef: cubeCookieRef, CookieMode: 1)
        };
        var pointCubePx = ReadPixel(RenderWithLights([pointCookieLight]), size, size / 2, size / 2);

        _output.WriteLine(
            $"HDRP Special Lights: rectCenter={rectCenter}, rectWideOff={rectWideOff}, rectNarrowOff={rectNarrowOff}, " +
            $"tube={tubePx}, pyrLeft={pyrLeft}, pyrRight={pyrRight}, pyrOut={pyrOutside}, " +
            $"boxNear={boxNearPx}, boxFar={boxFarPx}, boxOut={boxOutPx}, pointCube={pointCubePx}");

        Assert.True(rectCenter.R > 90, $"Area Rect light should brightly illuminate plane center, got {rectCenter}.");
        Assert.True(rectWideOff.R > rectNarrowOff.R + 15, $"Barn Doors should narrow off-axis Area Rect spill: wide={rectWideOff}, narrow={rectNarrowOff}.");
        Assert.True(tubePx.B > 70 && tubePx.B > tubePx.R + 20, $"Area Tube light should illuminate plane with blue tint, got {tubePx}.");
        Assert.True(pyrLeft.R > 70 && pyrLeft.R > pyrLeft.G + 40, $"Pyramid cookie left side should be red, got {pyrLeft}.");
        Assert.True(pyrRight.G > 70 && pyrRight.G > pyrRight.R + 40, $"Pyramid cookie right side should be green, got {pyrRight}.");
        Assert.True(pyrOutside.R < 5 && pyrOutside.G < 5, $"Outside Pyramid frustum should be dark, got {pyrOutside}.");
        Assert.True(boxNearPx.R > 90 && boxFarPx.R > 90 && Math.Abs(boxNearPx.R - boxFarPx.R) <= 20,
            $"Box projector should have no 1/d^2 falloff across depth: near={boxNearPx}, far={boxFarPx}.");
        Assert.True(boxOutPx.R < 5, $"Outside Box projector width should be dark, got {boxOutPx}.");
        Assert.True(pointCubePx.B > 70 && pointCubePx.B > pointCubePx.R + 40, $"Point Cube cookie should project -Z blue face onto wall, got {pointCubePx}.");
    }

    [Fact]
    public void HdrpMultiProbeReflections_BoxProjectionBlendImportanceAndSkyFallback_RenderLiveOnGpu()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 64;

        var redCube = CreateDirectionalRgba16FloatCubemap(16,
            new(1.8f, 0.05f, 0.05f), new(1.8f, 0.05f, 0.05f),
            new(1.8f, 0.05f, 0.05f), new(1.8f, 0.05f, 0.05f),
            new(1.8f, 0.05f, 0.05f), new(1.8f, 0.05f, 0.05f));
        var blueCube = CreateDirectionalRgba16FloatCubemap(16,
            new(0.05f, 0.1f, 1.8f), new(0.05f, 0.1f, 1.8f),
            new(0.05f, 0.1f, 1.8f), new(0.05f, 0.1f, 1.8f),
            new(0.05f, 0.1f, 1.8f), new(0.05f, 0.1f, 1.8f));

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.Gradient),
                        GradientSky: new(
                            Top: new(0.05f, 1.4f, 0.08f),
                            Middle: new(0.05f, 1.4f, 0.08f),
                            Bottom: new(0.05f, 1.4f, 0.08f),
                            GradientDiffusion: 1f,
                            Sky: new(Multiplier: 1f)),
                        IndirectLighting: new(ReflectionLightingMultiplier: 1f, ReflectionProbeIntensityMultiplier: 1f),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None))
                ])
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var mirrorMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpMultiProbeMirror",
            new(0f, 0f, 0f, 1f), 0.04f, new(1f, 1f, 1f, 0f), null, prepareOptions);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, mirrorMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Probe A centered at LH X = -2.2 (RH X = +2.2), halfExt = 1.6 => covers LH X in [-3.8, -0.6]
        // Probe B centered at LH X = +0.8 (RH X = -0.8), halfExt = 1.6 => covers LH X in [-0.8, +2.4]
        // LH X = +3.5 is outside both probes => falls back to green GradientSky!
        var probeRed = new Scene3DReflectionProbeInfo(
            "ProbeRed", WorldPositionRH: new(2.2f, 0f, 0f), BoxSize: new(3.2f, 6f, 6f), BoxOffsetRH: NumericsVector3.Zero,
            Intensity: 1f, BlendDistance: 0.4f, BoxProjection: true, Importance: 2, IsHdr: true, Mode: 0, IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("synth_probe", 1L), CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true, ProbeWeight = 1f, LightLayerMask = uint.MaxValue,
            BlendDistancePositive = new(0.4f, 0.4f, 0.4f), BlendDistanceNegative = new(0.4f, 0.4f, 0.4f)
        };
        var probeBlue = new Scene3DReflectionProbeInfo(
            "ProbeBlue", WorldPositionRH: new(-0.8f, 0f, 0f), BoxSize: new(3.2f, 6f, 6f), BoxOffsetRH: NumericsVector3.Zero,
            Intensity: 1f, BlendDistance: 0.4f, BoxProjection: true, Importance: 1, IsHdr: true, Mode: 0, IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("synth_probe", 2L), CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true, ProbeWeight = 1f, LightLayerMask = uint.MaxValue,
            BlendDistancePositive = new(0.4f, 0.4f, 0.4f), BlendDistanceNegative = new(0.4f, 0.4f, 0.4f)
        };

        renderer.SetReflectionProbes(
        [
            MainWindow.ConvertReflectionProbeToGpuEntry(probeRed, redCube, TextureFormat.RGBAHalf, out _),
            MainWindow.ConvertReflectionProbeToGpuEntry(probeBlue, blueCube, TextureFormat.RGBAHalf, out _)
        ]);

        var cam = new FreeFlyCameraState { Position = new(0f, 0f, 7f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix((float)width / height), cam.Position);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, cam.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var stripDraw = new Scene3DShaderDraw(0, 1, 1, NumericsMatrix4x4.CreateScale(9f, 3f, 1f), 7f);

        var frame1 = renderer.Render([stripDraw], view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, cam.NearPlane, cam.FarPlane);
        // Second steady-camera frame exercises 100% LRU cache hit path.
        var frame2 = renderer.Render([stripDraw], view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, cam.NearPlane, cam.FarPlane);

        var (lx, ly) = ProjectWorldToPixel(new(-2.2f, 0f, 0f), view, proj, width, height);
        var (rx, ry) = ProjectWorldToPixel(new(0.8f, 0f, 0f), view, proj, width, height);
        var (sx, sy) = ProjectWorldToPixel(new(3.6f, 0f, 0f), view, proj, width, height);
        var leftPx = ReadPixel(frame1.RgbaPixels, width, lx, ly);
        var rightPx = ReadPixel(frame1.RgbaPixels, width, rx, ry);
        var skyFallbackPx = ReadPixel(frame1.RgbaPixels, width, sx, sy);

        _output.WriteLine($"HDRP Multi-Probe IBL: leftRed={leftPx}, midBlue={rightPx}, rightSkyGreen={skyFallbackPx}, lruDiff={CountDifferingPixels(frame1.RgbaPixels, frame2.RgbaPixels)}px");

        Assert.True(leftPx.R > 150 && leftPx.R > leftPx.B + 80, $"Left probe region should reflect red cubemap, got {leftPx}.");
        Assert.True(rightPx.B > 150 && rightPx.B > rightPx.R + 80, $"Middle probe region should reflect blue cubemap, got {rightPx}.");
        Assert.True(skyFallbackPx.G > 120 && skyFallbackPx.G > skyFallbackPx.R + 60 && skyFallbackPx.G > skyFallbackPx.B + 60,
            $"Outside all probes should fall back to green sky cubemap, got {skyFallbackPx}.");
        Assert.Equal(0, CountDifferingPixels(frame1.RgbaPixels, frame2.RgbaPixels));
    }

    [Fact]
    public void HdrpNativeFogAndContactShadows_FogGeometrySkyAndScreenSpaceOcclusion_RenderLiveOnGpu()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;

        // Part 1: Native HDRP Fog (ConstantColor + EnableFog toggle + baseHeight == maxHeight finite guard)
        var fogEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.Gradient),
                        GradientSky: new(Top: new(0.05f, 0.1f, 0.6f), Middle: new(0.05f, 0.1f, 0.6f), Bottom: new(0.05f, 0.1f, 0.6f), GradientDiffusion: 1f, Sky: new(1f)),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None),
                        Fog: new(Enabled: true, ColorMode: 0, ColorLinear: new(0.95f, 0.35f, 0.05f),
                            MaxFogDistance: 100f, BaseHeight: 10f, MaximumHeight: 10f, MeanFreePath: 12f))
                ])
        };
        var fogPrep = Scene3DShaderPrepareOptions.ForEnvironment(null, fogEnv);
        var darkWallMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpFogWall",
            new(0.05f, 0.05f, 0.05f, 1f), 0.7f, new(0.22f, 0.22f, 0.22f, 0f), null, fogPrep);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, darkWallMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var cam = new FreeFlyCameraState { Position = new(0f, 0f, 6f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 120f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
        var fogLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, fogEnv, cam.Position);

        var nearDraw = new Scene3DShaderDraw(0, 1, 1, NumericsMatrix4x4.CreateScale(1.2f, 1.5f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.2f, 0f, 3.5f), 2.5f);
        var farDraw = new Scene3DShaderDraw(1, 1, 1, NumericsMatrix4x4.CreateScale(8f, 8f, 1f) * NumericsMatrix4x4.CreateTranslation(5f, 0f, -18f), 24f);
        var fogOnOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = true, EnableFog = true };
        var fogOffOpts = fogOnOpts with { EnableFog = false };

        var fogOnImg = renderer.Render([nearDraw, farDraw], view, proj, eye, size, size, 0f, CancellationToken.None, fogOnOpts, fogLighting, cam.NearPlane, cam.FarPlane).RgbaPixels;
        var fogOffImg = renderer.Render([nearDraw, farDraw], view, proj, eye, size, size, 0f, CancellationToken.None, fogOffOpts, fogLighting, cam.NearPlane, cam.FarPlane).RgbaPixels;

        var (nx, ny) = ProjectWorldToPixel(new(-1.2f, 0f, 3.5f), view, proj, size, size);
        var (fx, fy) = ProjectWorldToPixel(new(5f, 0f, -18f), view, proj, size, size);
        var nearFogOn = ReadPixel(fogOnImg, size, nx, ny);
        var farFogOn = ReadPixel(fogOnImg, size, fx, fy);
        var skyFogOn = ReadPixel(fogOnImg, size, 4, 4);
        var skyFogOff = ReadPixel(fogOffImg, size, 4, 4);
        var farFogOff = ReadPixel(fogOffImg, size, fx, fy);

        _output.WriteLine($"HDRP Native Fog: nearOn={nearFogOn}, farOn={farFogOn}, farOff={farFogOff}, skyOn={skyFogOn}, skyOff={skyFogOff}");

        Assert.True(farFogOn.R > nearFogOn.R + 40, $"Far geometry should have stronger orange fog than near geometry: near={nearFogOn}, far={farFogOn}.");
        Assert.True(farFogOff.R < 20, $"Disabling EnableFog should remove native HDRP fog from geometry, got {farFogOff}.");
        Assert.True(skyFogOn.R > skyFogOff.R + 80 && skyFogOff.B > skyFogOff.R + 40,
            $"Sky pixels should blend with orange fog when EnableFog=true and return blue sky when disabled: on={skyFogOn}, off={skyFogOff}.");

        // Part 2: Screen-Space Contact Shadows (CSM disabled on sun, small occluder floating along sun direction)
        Scene3DEnvironmentInfo MakeContactEnv(bool enableCs) => new()
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None),
                        ContactShadows: new(Enable: enableCs, Length: 0.7f, Opacity: 1.0f, DistanceScaleFactor: 0.5f,
                            MaxDistance: 50f, MinDistance: 0f, FadeDistance: 5f, FadeInDistance: 0f,
                            RayBias: 0.05f, ThicknessScale: 0.5f, SampleCount: 10))
                ])
        };

        var whiteMat = PrepareHdrpPbrPlaneMaterial("Synthetic/HdrpCsWhite",
            new(0.85f, 0.85f, 0.85f, 1f), 0.7f, new(0.22f, 0.22f, 0.22f, 0f), null, fogPrep);
        renderer.AddMaterial(2, whiteMat);

        // Sun shines from upper-right-front onto z=0 receiver plane (ray toward sun goes +X, +Z).
        var sunDirRh = NumericsVector3.Normalize(new(0.6f, 0f, -0.8f)); // RH forward => LH forward (-0.6, 0, -0.8) => toSun (+0.6, 0, +0.8)
        var sunNoCsm = new Scene3DLightInfo("SunNoCsm", LightType.Directional, sunDirRh, NumericsVector3.One, 2.5f, 0f, true,
            DirectionRH: sunDirRh, IsSun: true)
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, 0, CastsShadows: false)
        };
        var receiverDraw = new Scene3DShaderDraw(0, 2, 1, NumericsMatrix4x4.CreateScale(5f, 5f, 1f), 6f);
        // Occluder placed at (+0.35, 0, +0.45) directly along the ray from (0,0,0) toward sun (+0.6, 0, +0.8)!
        var occluderDraw = new Scene3DShaderDraw(1, 2, 1,
            NumericsMatrix4x4.CreateScale(0.35f, 1.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0.35f, 0f, 0.45f), 5.55f);

        var csOnEnv = MakeContactEnv(true);
        var csOffEnv = MakeContactEnv(false);
        var csOnLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sunNoCsm], csOnEnv), true, csOnEnv, cam.Position);
        var csOffLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sunNoCsm], csOffEnv), true, csOffEnv, cam.Position);
        var csOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false, EnableFog = false };

        var csOnImg = renderer.Render([receiverDraw, occluderDraw], view, proj, eye, size, size, 0f, CancellationToken.None, csOpts, csOnLighting, cam.NearPlane, cam.FarPlane).RgbaPixels;
        var csOffImg = renderer.Render([receiverDraw, occluderDraw], view, proj, eye, size, size, 0f, CancellationToken.None, csOpts, csOffLighting, cam.NearPlane, cam.FarPlane).RgbaPixels;

        var (csX, csY) = ProjectWorldToPixel(new(0f, 0f, 0f), view, proj, size, size);
        var csOnPx = ReadPixel(csOnImg, size, csX, csY);
        var csOffPx = ReadPixel(csOffImg, size, csX, csY);
        _output.WriteLine($"HDRP ContactShadows: occludedOn={csOnPx}, occludedOff={csOffPx}");

        Assert.True(csOffPx.R > 120, $"Unoccluded receiver without ContactShadows should be bright, got {csOffPx}.");
        Assert.True(csOnPx.R < csOffPx.R - 50, $"ContactShadows raymarch should darken receiver behind occluder: on={csOnPx}, off={csOffPx}.");
    }

    [Fact]
    public void HdrpMultiVersionForwardStrides_Hdrp12_14_17_DispatchExactStructuredBuffersOnGpu()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 32;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0, HdrpGeneration: 17),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None))
                ])
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        // Include a ShadowCaster pass on the stride reader subshader so ExecuteHdrpShadowPass runs CSM.
        ShaderPreviewScene BuildStrideReaderMaterial(string name, string bufferName, int stride, int byteOffset)
        {
            var vs = HdrpDxbc.BuildWorldTransformVsStage();
            var ps = HdrpDxbc.BuildStructuredOffsetReadPsStage(bufferName, (uint)stride, (uint)byteOffset);
            var pass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], vs)], [([], ps)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            };
            var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
                [([], vs)],
                [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            };
            var sub = new ShaderPreviewSubShader(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
                "",
                [pass, shadowPass]);
            return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader(name, [sub]), sceneOptions: prepareOptions);
        }

        // HDRP 12/14 _DirectionalLightDatas (236B, color @88) vs HDRP 17 (176B, color @80)
        // HDRP 14/17 _HDDirectionalShadowData (104B, fadeScale @96)
        // HDRP 17 _HDShadowDatas (240B, shadowMapSize @96)
        // HDRP 12/14/17 _LightDatas (224B, color @96)
        var dir236Mat = BuildStrideReaderMaterial("Synthetic/Dir236", "_DirectionalLightDatas", 236, 88);
        var dir176Mat = BuildStrideReaderMaterial("Synthetic/Dir176", "_DirectionalLightDatas", 176, 80);
        var dirShadow104Mat = BuildStrideReaderMaterial("Synthetic/DirShadow104", "_HDDirectionalShadowData", 104, 96);
        var hdShadow240Mat = BuildStrideReaderMaterial("Synthetic/HdShadow240", "_HDShadowDatas", 240, 96);
        var punctual224Mat = BuildStrideReaderMaterial("Synthetic/Punctual224", "_LightDatas", 224, 96);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, dir236Mat);
        renderer.AddMaterial(2, dir176Mat);
        renderer.AddMaterial(3, dirShadow104Mat);
        renderer.AddMaterial(4, hdShadow240Mat);
        renderer.AddMaterial(5, punctual224Mat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Linear-ish bright magenta directional sun + bright cyan point light
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new(0f, -0.7f, -0.7f), new(1f, 0.1f, 0.9f), 1.0f, 0f, true,
            DirectionRH: new(0f, -0.7f, -0.7f), IsSun: true)
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, 0, CastsShadows: true, ShadowDimmer: 1f)
        };
        var pt = new Scene3DLightInfo("Point", LightType.Point, new(0f, 0f, 1f), new(0.1f, 1f, 0.9f), 1.0f, 15f, true)
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, true, true, true, 0, GpuLightType: 1)
        };

        var cam = new FreeFlyCameraState { Position = new(0f, 0f, 4f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sun, pt], env), true, env, cam.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false, EnableFog = false };
        var quad = NumericsMatrix4x4.CreateScale(3f, 3f, 1f);

        (byte R, byte G, byte B, byte A) EvalMat(int key, Scene3DEffectiveLighting frameLighting, bool shadows = true)
        {
            var frame = renderer.Render([new(0, key, 1, quad, 4f)], view, proj, eye, size, size, 0f, CancellationToken.None,
                opts with { EnableShadows = shadows }, frameLighting, cam.NearPlane, cam.FarPlane);
            return ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        }

        var px236 = EvalMat(1, lighting);
        var px176 = EvalMat(2, lighting);
        var pxShadow104 = EvalMat(3, lighting);
        var pxHdShadow240 = EvalMat(4, lighting);
        var pxLight224 = EvalMat(5, lighting);

        _output.WriteLine($"HDRP Strides: dir236={px236}, dir176={px176}, dirShadow104={pxShadow104}, hdShadow240={pxHdShadow240}, light224={pxLight224}");

        Assert.True(px236.R > 200 && px236.B > 180 && px236.G < 60, $"236B DirectionalLightDatas should output magenta sun color, got {px236}.");
        Assert.True(px176.R > 200 && px176.B > 180 && px176.G < 60, $"176B HDRP17 DirectionalLightDatas should output identical magenta sun color, got {px176}.");
        Assert.True(pxShadow104.R > 0, $"104B HDRP14/17 HDDirectionalShadowData should carry non-zero fadeScale at offset 96, got {pxShadow104}.");
        Assert.True(pxHdShadow240.R > 200 && pxHdShadow240.G > 200, $"240B HDRP17 HDShadowDatas should carry shadowMapSize at offset 96, got {pxHdShadow240}.");
        Assert.True(pxLight224.G > 200 && pxLight224.B > 180 && pxLight224.R < 60, $"224B Forward _LightDatas should carry cyan point light color at offset 96, got {pxLight224}.");

        var directionalOnly = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, cam.Position);
        var initial = EvalMat(5, lighting, shadows: false);
        var empty = EvalMat(5, directionalOnly, shadows: false);
        var restored = EvalMat(5, lighting, shadows: false);
        Assert.Equal(pxLight224, initial);
        Assert.Equal((0, 0, 0), ((int)empty.R, (int)empty.G, (int)empty.B));
        Assert.Equal(initial, restored);
    }

    // -------------------------------------------------------------------------
    // 14. HDRP DistortionVectors, SSAO, GPU Auto-Exposure, Bloom & Vignette
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpPostFxBuiltinShaders_HaveValidSm40ChecksumsAndTranspileToGlsl450AndGlsl410()
    {
        (string Name, byte[] Vs, byte[] Ps)[] shaders =
        [
            ("HdrpSkyBackdropPs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpSkyBackdropPs),
            ("HdrpApplyDistortionPs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpApplyDistortionPs),
            ("HdrpSsaoPs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpSsaoPs),
            ("HdrpSsaoBlurPs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpSsaoBlurPs),
            ("HdrpAutoExpDown128Ps", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpAutoExpDown128Ps),
            ("HdrpAutoExpReducePs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpAutoExpReducePs),
            ("HdrpAutoExpResolvePs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpAutoExpResolvePs),
            ("HdrpBloomPrefilterPs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpBloomPrefilterPs),
            ("HdrpBloomDownsamplePs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpBloomDownsamplePs),
            ("HdrpBloomUpsamplePs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpBloomUpsamplePs),
            ("HdrpTonemapResolvePs", SceneRendererBuiltinShaders.FullscreenVs, SceneRendererBuiltinShaders.HdrpTonemapResolvePs)
        ];

        Span<byte> expectedDigest = stackalloc byte[16];
        foreach (var (name, vs, ps) in shaders)
        {
            Assert.True(ps.Length >= 32, $"{name}: DXBC too small.");
            Assert.Equal((byte)'D', ps[0]);
            Assert.Equal((byte)'X', ps[1]);
            Assert.Equal((byte)'B', ps[2]);
            Assert.Equal((byte)'C', ps[3]);
            Assert.Equal((uint)ps.Length, BinaryPrimitives.ReadUInt32LittleEndian(ps.AsSpan(24, 4)));

            UrpRenderPipelineProvider.ComputeDxbcChecksum(ps, expectedDigest);
            Assert.True(ps.AsSpan(4, 16).SequenceEqual(expectedDigest), $"{name}: invalid DXBC MD5 checksum.");

            var parsed = DxbcParser.Parse(ps);
            Assert.Equal(DxbcShaderStage.Pixel, parsed.Stage);
            Assert.Equal(4, parsed.MajorVersion);
            Assert.Equal(0, parsed.MinorVersion);

            foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
            {
                var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, profile));
                Assert.NotNull(translated.Fragment);
                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Fragment!.GlslSource, StringComparison.Ordinal);
                Assert.Contains("void main()", translated.Fragment.GlslSource, StringComparison.Ordinal);
            }
            _output.WriteLine($"{name}: {ps.Length}B SM 4.0 -> GLSL 4.50 & 4.10 OK");
        }
    }

    [Fact]
    public void HdrpDistortionVectors_ShiftsBackgroundInsideMeshAndBleedGuardProtectsOutside()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        CheckHdrpDistortion(ShaderPreviewBackendKind.Direct3D11);
    }

    [Fact]
    public void VulkanHdrpDistortionRetainsBothSourceSlotsAfterDepthSortAndIncrementalMovement()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);
        CheckHdrpDistortion(ShaderPreviewBackendKind.Vulkan);
    }

    private void CheckHdrpDistortion(ShaderPreviewBackendKind backend)
    {
        const int size = 64;
        float evUnit = -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(
                    true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: evUnit),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.None))
            ])
        };
        var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(null, env);

        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        ShaderPreviewScene MakeSolidForward(string name, NumericsVector4 color)
        {
            var pass = new SyntheticPassDef("ForwardOnly", "ForwardOnly",
                [([], vs)],
                [([], new ShaderPreviewStage(HdrpDxbc.BuildSolidForwardPs(color), [], []))])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            };
            var sub = new ShaderPreviewSubShader(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
                "",
                [pass]);
            return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader(name, [sub]), sceneOptions: prepOpts);
        }

        // Single-pass DistortionVectors-only shader writing (+8px X offset, 0 Y, valid=1, blur=0) with One, One additive blend.
        var distortionPass = new SyntheticPassDef("DistortionVectors", "DistortionVectors",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildSolidForwardPs(new NumericsVector4(8f, 0f, 1f, 0f)), [], []))])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.One,
                Destination = ShaderPreviewBlend.One,
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.One
            }
        };
        var distortionSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [distortionPass]);
        var distortionScene = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpDistortionOnly", [distortionSub]),
            sceneOptions: prepOpts);
        Assert.True(distortionScene.IsHdrpDistortionOnly);
        Assert.NotNull(distortionScene.HdrpDistortionDraw);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(
            GraphicsTestProfile.CreateDevice(backend));
        renderer.AddMaterial(1, MakeSolidForward("Synthetic/BgRed", new(0.9f, 0.05f, 0.05f, 1f)));
        renderer.AddMaterial(2, MakeSolidForward("Synthetic/BgBlue", new(0.05f, 0.10f, 0.95f, 1f)));
        renderer.AddMaterial(3, MakeSolidForward("Synthetic/BgGreen", new(0.05f, 0.95f, 0.05f, 1f)));
        renderer.AddMaterial(4, distortionScene);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Orthographic camera looking from +Z toward 0: +X maps to left of screen (px = (2 - worldX) * 16).
        // worldX in [0, 2] -> px [0..32] (Red), [-1.25, 0] -> px [32..52] (Blue), [-2, -1.25] -> px [52..64] (Green).
        // Distortion quad in front at z=1 covers worldX in [-1, 1] -> px [16..48].
        var view = NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0f, 0f, 5f), NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreateOrthographic(4f, 4f, 0.5f, 20f);
        var (uView, uProj, uEye) = ShaderPreviewRenderer.ConvertSceneCamera(view, proj, new NumericsVector3(0f, 0f, 5f));
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, new NumericsVector3(0f, 0f, 5f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };

        var redWorld = NumericsMatrix4x4.CreateScale(1f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(1f, 0f, 0f);
        var blueWorld = NumericsMatrix4x4.CreateScale(0.625f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.625f, 0f, 0f);
        var greenWorld = NumericsMatrix4x4.CreateScale(0.375f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.625f, 0f, 0f);
        var distWorld = NumericsMatrix4x4.CreateScale(1f, 2f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 1f);

        Scene3DShaderDraw[] baseDraws =
        [
            new(0, 1, 1, redWorld, 5f),
            new(1, 2, 1, blueWorld, 5f),
            new(2, 3, 1, greenWorld, 5f)
        ];
        Scene3DShaderDraw[] distDraws =
        [
            .. baseDraws,
            new(3, 4, 1, distWorld, 4f)
        ];

        var baseFrame = renderer.Render(baseDraws, uView, uProj, uEye, size, size, 0f, CancellationToken.None, opts, lighting, 0.5f, 20f);
        var distFrame = renderer.Render(distDraws, uView, uProj, uEye, size, size, 0f, CancellationToken.None, opts, lighting, 0.5f, 20f);

        Assert.Contains(3, distFrame.RenderedItemIndices);
        var baseShiftSpot = ReadPixel(baseFrame.RgbaPixels, size, 28, 32);
        var distShiftSpot = ReadPixel(distFrame.RgbaPixels, size, 28, 32);
        var guardSpot = ReadPixel(distFrame.RgbaPixels, size, 45, 32);
        var outsideLeftBase = ReadPixel(baseFrame.RgbaPixels, size, 8, 32);
        var outsideLeftDist = ReadPixel(distFrame.RgbaPixels, size, 8, 32);
        var outsideRightDist = ReadPixel(distFrame.RgbaPixels, size, 58, 32);

        _output.WriteLine($"Distortion: x=28 base={baseShiftSpot} -> dist={distShiftSpot}; guard x=45={guardSpot}; outsideL={outsideLeftDist}; outsideR={outsideRightDist}");

        // Inside distortion mesh near red/blue seam (x=28, +8px -> x=36 inside mesh on Blue): shifted from Red to Blue!
        Assert.True(baseShiftSpot.R > 200 && baseShiftSpot.B < 80, $"Expected baseline x=28 red, got {baseShiftSpot}.");
        Assert.True(distShiftSpot.B > 200 && distShiftSpot.R < 90, $"Expected distorted x=28 to sample Blue (+8px), got {distShiftSpot}.");
        // Bleed-guard near right edge of distortion mesh (x=45, +8px -> x=53 is outside distortion mesh where Green lives): stays Blue!
        Assert.True(guardSpot.B > 200 && guardSpot.G < 100, $"Expected bleed-guard at x=45 to stay Blue and block outside Green bleed, got {guardSpot}.");
        // Pixels outside distortion mesh stay identical.
        Assert.Equal(outsideLeftBase, outsideLeftDist);
        Assert.True(outsideRightDist.G > 200 && outsideRightDist.B < 90, $"Expected outside right x=58 green untouched, got {outsideRightDist}.");

        var near = NumericsMatrix4x4.CreateScale(0.45f, 1f, 1f) * NumericsMatrix4x4.CreateTranslation(0.3f, 0f, 1.5f);
        var far = NumericsMatrix4x4.CreateScale(0.7f, 1f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.6f, 0f, 1f);
        Scene3DShaderDraw[] pair = [.. baseDraws, new(3, 4, 1, near, 3.5f), new(4, 4, 1, far, 4f)];
        var sorted = renderer.Render(pair, uView, uProj, uEye, size, size, 0f, CancellationToken.None, opts, lighting, 0.5f, 20f);
        Assert.Contains(3, sorted.RenderedItemIndices);
        Assert.Contains(4, sorted.RenderedItemIndices);
        near.M41 += 0.25f;
        pair[3] = new(3, 4, 1, near, 3.5f);
        var moved = renderer.Render(pair, uView, uProj, uEye, size, size, 0f, CancellationToken.None, opts, lighting, 0.5f, 20f);
        Assert.True(renderer.LastFrameUsedIncrementalSceneUpdate);
        Assert.Contains(3, moved.RenderedItemIndices);
        Assert.Contains(4, moved.RenderedItemIndices);
        var expected = moved.RgbaPixels.ToArray();
        renderer.Render(baseDraws, uView, uProj, uEye, size, size, 0f, CancellationToken.None, opts, lighting, 0.5f, 20f);
        var rebuilt = renderer.Render(pair, uView, uProj, uEye, size, size, 0f, CancellationToken.None, opts, lighting, 0.5f, 20f);
        Assert.False(renderer.LastFrameUsedIncrementalSceneUpdate);
        Assert.Equal(expected, rebuilt.RgbaPixels);
    }

    [Fact]
    public void HdrpSsao_DarkensConcaveCornerWhenEnabledAndNeutralWhenDisabled()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        float evUnit = -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation);
        var baseEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(null, baseEnv);

        // Deferred GBuffer wall emitting uniform 0.65 ambient diffuse in GBuffer3 (neutral gray), no direct lights needed.
        var wallMat = PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpSsaoWall",
            new NumericsVector4(0.75f, 0.75f, 0.75f, 1f),
            perceptualRoughness: 0.8f,
            new NumericsVector4(0.04f, 0.04f, 0.04f, 0f),
            rawEmission: new NumericsVector3(0.65f, 0.65f, 0.65f),
            prepOpts);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, wallMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Concave 90-degree corner:
        // Back wall at z = 0 spanning x in [-3, 3], y in [-3, 3]
        // Perpendicular left/center wall at x = 0 extending forward z in [0, 3] (rotated 90 deg around Y)
        var backWall = NumericsMatrix4x4.CreateScale(3f, 3f, 1f);
        var sideWall = NumericsMatrix4x4.CreateScale(1.5f, 3f, 1f)
            * NumericsMatrix4x4.CreateRotationY(MathF.PI * 0.5f)
            * NumericsMatrix4x4.CreateTranslation(0f, 0f, 1.5f);

        // Camera positioned at (+1.6, 0, +4.0) looking slightly left toward (0.3, 0, 0) so both the corner crease and flat open wall are clearly visible.
        var camPosRh = new NumericsVector3(1.6f, 0f, 4.0f);
        var viewRh = NumericsMatrix4x4.CreateLookAt(camPosRh, new NumericsVector3(0.4f, 0f, 0f), NumericsVector3.UnitY);
        var projRh = NumericsMatrix4x4.CreatePerspectiveFieldOfView(50f * MathF.PI / 180f, 1f, 0.2f, 50f);
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projRh, camPosRh);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, backWall, 4f),
            new(1, 1, 1, sideWall, 3f)
        ];

        byte[] RenderWithSsao(float intensity)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null,
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: evUnit),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None),
                        AmbientOcclusion: new Scene3DHdrpAoOverride(
                            Intensity: intensity,
                            DirectLightingStrength: 1.0f,
                            Radius: 1.2f,
                            MaximumRadiusInPixels: 40))
                ])
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camPosRh);
            return renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, 0.2f, 50f).RgbaPixels;
        }

        byte[] offPixels = RenderWithSsao(0f);
        byte[] onPixels = RenderWithSsao(2.5f);

        // Project a point right inside the concave corner (Unity LH: x = -0.15 -> near sideWall x=0, z = 0.0)
        // and a flat open wall point far from the crease (Unity LH: x = -2.2, z = 0.0).
        var cornerPt = ProjectWorldToPixel(new NumericsVector3(-0.15f, 0f, 0f), view, proj, size, size);
        var openPt = ProjectWorldToPixel(new NumericsVector3(-2.1f, 0f, 0f), view, proj, size, size);

        var cornerOff = ReadPixel(offPixels, size, cornerPt.X, cornerPt.Y);
        var cornerOn = ReadPixel(onPixels, size, cornerPt.X, cornerPt.Y);
        var openOff = ReadPixel(offPixels, size, openPt.X, openPt.Y);
        var openOn = ReadPixel(onPixels, size, openPt.X, openPt.Y);

        _output.WriteLine($"SSAO corner@{cornerPt}: off={cornerOff}, on={cornerOn}; open@{openPt}: off={openOff}, on={openOn}");

        Assert.True(cornerOff.R > 180, $"Expected bright baseline corner when SSAO is off, got {cornerOff}.");
        Assert.True(cornerOn.R < cornerOff.R - 35, $"Expected SSAO to darken concave corner significantly: off={cornerOff}, on={cornerOn}.");
        Assert.True(openOn.R > cornerOn.R + 25, $"Expected open flat wall ({openOn}) to stay noticeably brighter than occluded corner ({cornerOn}).");
        Assert.True(Math.Abs(openOff.R - openOn.R) <= 18, $"Expected minimal self-occlusion on open flat plane: off={openOff}, on={openOn}.");
    }

    [Fact]
    public void HdrpGpuAutoExposure_AutomaticAndHistogram_AdaptClampAndSnapOnCut()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        var baseEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(null, baseEnv);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        // Mat 1: Dark scene (0.04 linear); Mat 2: Bright scene (8.0 linear); Mat 3: Ultra-bright scene (200.0 linear)
        renderer.AddMaterial(1, PrepareHdrpPbrPlaneMaterial("Synthetic/AeDark", NumericsVector4.Zero, 0.5f, NumericsVector4.Zero, new(0.04f, 0.04f, 0.04f), prepOpts));
        renderer.AddMaterial(2, PrepareHdrpPbrPlaneMaterial("Synthetic/AeBright", NumericsVector4.Zero, 0.5f, NumericsVector4.Zero, new(8.0f, 8.0f, 8.0f), prepOpts));
        renderer.AddMaterial(3, PrepareHdrpPbrPlaneMaterial("Synthetic/AeUltra", NumericsVector4.Zero, 0.5f, NumericsVector4.Zero, new(200.0f, 200.0f, 200.0f), prepOpts));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        var quad = NumericsMatrix4x4.CreateScale(4f, 4f, 1f);

        (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye, NumericsVector3 CamPos) MakeCam(float zDist)
        {
            var cam = new FreeFlyCameraState { Position = new(0f, 0f, zDist), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
            var (v, p, e) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
            return (v, p, e, cam.Position);
        }

        byte[] RenderAutoExp(int matKey, Scene3DHdrpExposureMode mode, float limitMin, float limitMax, float zDist, float time, int adaptMode = 0)
        {
            var (v, p, e, camPos) = MakeCam(zDist);
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null,
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new Scene3DHdrpExposureOverride(
                            Mode: mode,
                            LimitMin: limitMin,
                            LimitMax: limitMax,
                            MeteringMode: 2,
                            AdaptationMode: adaptMode,
                            AdaptationSpeedDarkToLight: 1.5f,
                            AdaptationSpeedLightToDark: 1.5f,
                            HistogramLowPercent: 40f,
                            HistogramHighPercent: 90f,
                            TargetMidGray: 0),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None))
                ])
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camPos);
            return renderer.Render([new(0, matKey, 1, quad, zDist)], v, p, e, size, size, time, CancellationToken.None, opts, lighting, 0.2f, 50f).RgbaPixels;
        }

        // 1. Both Automatic and AutomaticHistogram normalize dark (0.04) and bright (8.0) scenes toward middle gray (~0.104 linear -> ~90 sRGB)!
        foreach (var mode in new[] { Scene3DHdrpExposureMode.Automatic, Scene3DHdrpExposureMode.AutomaticHistogram })
        {
            var darkPx = ReadPixel(RenderAutoExp(1, mode, -6f, 8f, 3f, 0f), size, 32, 32);
            var brightPx = ReadPixel(RenderAutoExp(2, mode, -6f, 8f, 3f, 0f), size, 32, 32);
            _output.WriteLine($"AutoExp {mode}: dark(0.04)={darkPx}, bright(8.0)={brightPx}");
            Assert.InRange(darkPx.R, 70, 125);
            Assert.InRange(brightPx.R, 70, 125);
            Assert.True(Math.Abs(darkPx.R - brightPx.R) <= 12,
                $"Expected {mode} to converge dark ({darkPx}) and bright ({brightPx}) scenes to matching mid-gray.");
        }

        // 2. Limit clamping: ultra-bright (200.0) clamped to LimitMax=+1 stays blown out vs wide LimitMax=+12 normalizes down!
        var clampedTight = ReadPixel(RenderAutoExp(3, Scene3DHdrpExposureMode.AutomaticHistogram, -1f, 1f, 3f, 0f), size, 32, 32);
        var clampedWide = ReadPixel(RenderAutoExp(3, Scene3DHdrpExposureMode.AutomaticHistogram, -1f, 12f, 3f, 0f), size, 32, 32);
        _output.WriteLine($"AutoExp LimitClamp ultra(200): tightMax+1={clampedTight}, wideMax+12={clampedWide}");
        Assert.Equal(255, clampedTight.R);
        Assert.InRange(clampedWide.R, 70, 125);

        // 3. Progressive adaptation vs immediate snap on camera cut (> 2m jump) & exact return frame determinism!
        byte[] f0Dark = RenderAutoExp(1, Scene3DHdrpExposureMode.Automatic, -6f, 8f, 3f, time: 1.0f, adaptMode: 1);
        byte[] f1BrightProg = RenderAutoExp(2, Scene3DHdrpExposureMode.Automatic, -6f, 8f, 3f, time: 1.016f, adaptMode: 1);
        byte[] f2BrightCut = RenderAutoExp(2, Scene3DHdrpExposureMode.Automatic, -6f, 8f, 6.5f, time: 1.032f, adaptMode: 1);
        byte[] f3ReturnDarkCut = RenderAutoExp(1, Scene3DHdrpExposureMode.Automatic, -6f, 8f, 3f, time: 1.048f, adaptMode: 1);

        var p0 = ReadPixel(f0Dark, size, 32, 32);
        var p1 = ReadPixel(f1BrightProg, size, 32, 32);
        var p2 = ReadPixel(f2BrightCut, size, 32, 32);
        var p3 = ReadPixel(f3ReturnDarkCut, size, 32, 32);
        _output.WriteLine($"AutoExp Adapt/Cut: f0Dark={p0}, f1BrightProg={p1}, f2BrightCut={p2}, f3ReturnDarkCut={p3}");

        // On f1 (16ms after dark -> bright), progressive adaptation has barely started so pixel is still much brighter than converged mid-gray.
        Assert.True(p1.R > p2.R + 60, $"Expected progressive adaptation on f1 ({p1}) to lag behind converged cut f2 ({p2}).");
        // On f2 (camera jumped 3.5m > 2.0m), snapImmediate snaps straight to converged mid-gray.
        Assert.InRange(p2.R, 70, 125);
        // On f3 (camera cut back to f0 pose), output is bit-for-bit identical to f0!
        Assert.Equal(0, CountDifferingPixels(f0Dark, f3ReturnDarkCut));
    }

    [Fact]
    public void HdrpBloom_EmissiveSpotSpreadsHaloWhenEnabledAndZeroHaloWhenDisabled()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        float evUnit = -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation);
        var baseEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(null, baseEnv);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        // Tiny bright warm HDR emissive spot (30, 14, 2) centered over pure black background.
        renderer.AddMaterial(1, PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpBloomSpot",
            NumericsVector4.Zero, 0.5f, NumericsVector4.Zero,
            new NumericsVector3(30f, 14f, 2f), prepOpts));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var cam = new FreeFlyCameraState { Position = new(0f, 0f, 4f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.18f, 0.18f, 1f), 4f)];

        byte[] RenderBloom(float intensity)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null,
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: evUnit),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.Neutral),
                        Bloom: new Scene3DHdrpBloomOverride(Threshold: 1.0f, Intensity: intensity, Scatter: 0.7f, TintLinear: NumericsVector3.One))
                ])
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, cam.Position);
            return renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, cam.NearPlane, cam.FarPlane).RgbaPixels;
        }

        byte[] offPixels = RenderBloom(0f);
        byte[] onPixels = RenderBloom(0.8f);

        // Neighboring pixel 7 pixels off-center is outside the tiny emissive quad (pure black when Bloom is off).
        var offCenter = ReadPixel(offPixels, size, 32, 32);
        var offHalo = ReadPixel(offPixels, size, 39, 32);
        var onHalo = ReadPixel(onPixels, size, 39, 32);
        _output.WriteLine($"Bloom: center={offCenter}, halo@(+7px) off={offHalo}, on={onHalo}");

        Assert.True(offCenter.R > 220, $"Expected bright emissive center, got {offCenter}.");
        Assert.Equal((byte)0, offHalo.R);
        Assert.Equal((byte)0, offHalo.G);
        Assert.Equal((byte)0, offHalo.B);
        Assert.True(onHalo.R > 25 && onHalo.G > 10 && onHalo.R > onHalo.B,
            $"Expected warm bloom halo around emissive spot when Bloom.Intensity=0.8, got {onHalo}.");
    }

    [Fact]
    public void HdrpVignette_DarkensCornersWhileLeavingCenterUntouched()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        float evUnit = -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation);
        var baseEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0)
        };
        var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(null, baseEnv);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, PrepareHdrpPbrPlaneMaterial(
            "Synthetic/HdrpVignetteUniform",
            NumericsVector4.Zero, 0.5f, NumericsVector4.Zero,
            new NumericsVector3(0.55f, 0.55f, 0.55f), prepOpts));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var cam = new FreeFlyCameraState { Position = new(0f, 0f, 3f), PitchRadians = 0f, YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 50f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(4f, 4f, 1f), 3f)];

        byte[] RenderVignette(float intensity)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null,
                [
                    new Scene3DHdrpVolume(
                        true, 0f, 1f, 0f, 0,
                        VisualEnvironment: new(Scene3DHdrpSkyType.None),
                        Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: evUnit),
                        Tonemapping: new(Scene3DHdrpTonemappingMode.None),
                        Vignette: new Scene3DHdrpVignetteOverride(
                            Mode: 0,
                            ColorLinear: NumericsVector3.Zero,
                            Center: new System.Numerics.Vector2(0.5f, 0.5f),
                            Intensity: intensity,
                            Smoothness: 0.5f,
                            Roundness: 0.8f,
                            Rounded: false))
                ])
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, cam.Position);
            return renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, cam.NearPlane, cam.FarPlane).RgbaPixels;
        }

        byte[] offPixels = RenderVignette(0f);
        byte[] onPixels = RenderVignette(0.75f);

        var centerOff = ReadPixel(offPixels, size, 32, 32);
        var centerOn = ReadPixel(onPixels, size, 32, 32);
        var cornerOff = ReadPixel(offPixels, size, 1, 1);
        var cornerOn = ReadPixel(onPixels, size, 1, 1);
        var cornerBrOn = ReadPixel(onPixels, size, 62, 62);
        _output.WriteLine($"Vignette: center off={centerOff} on={centerOn}; cornerTL off={cornerOff} on={cornerOn}; cornerBR on={cornerBrOn}");

        Assert.True(Math.Abs(centerOff.R - centerOn.R) <= 1, $"Expected center untouched by Vignette: off={centerOff}, on={centerOn}.");
        Assert.Equal(centerOff, cornerOff);
        Assert.True(cornerOn.R < centerOn.R - 70, $"Expected top-left corner darkened by Vignette: center={centerOn}, corner={cornerOn}.");
        Assert.True(cornerBrOn.R < centerOn.R - 70, $"Expected bottom-right corner darkened by Vignette: center={centerOn}, corner={cornerBrOn}.");
    }

    // -------------------------------------------------------------------------
    // Synthetic Scene, Geometry, Material & SerializedState Builders
    // -------------------------------------------------------------------------

    private static ShaderPreviewScene PrepareHdrpDecalReceivingSurface(
        string shaderName,
        NumericsVector4 baseColor,
        string decalKeyword,
        bool sampleFourthTarget,
        Scene3DShaderPrepareOptions? options)
    {
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var gbufferPs = HdrpDxbc.BuildHdrpDecalAwareGBufferPsStage(sampleFourthTarget);
        var depthPs = new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []);

        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer",
            [([], vs)],
            [([decalKeyword], gbufferPs)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            }
        };
        var depthPass = new SyntheticPassDef("DepthOnly", "DepthOnly",
            [([], vs)],
            [([], depthPs)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [gbufferPass, depthPass]);
        var reader = new SyntheticShaderPreviewReader(
            shaderName,
            [sub],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_BaseColor"] = baseColor });
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpDBufferDecal(
        string shaderName,
        int targetCount,
        NumericsVector4 decalAlbedo,
        NumericsVector4 rt3Output,
        Scene3DShaderPrepareOptions? options)
    {
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var ps = new ShaderPreviewStage(
            HdrpDxbc.BuildHdrpDBufferMeshPs(targetCount, decalAlbedo, rt3Output),
            [],
            []);
        var decalPass = new SyntheticPassDef("DBufferMesh", "DBufferMesh",
            [([], vs)],
            [([$"DECALS_{targetCount}RT"], ps)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                ZClip = true,
                OffsetFactor = 0f,
                OffsetUnits = 0
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [decalPass]);
        var reader = new SyntheticShaderPreviewReader(
            shaderName,
            [sub],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_DecalMeshDepthBias"] = NumericsVector4.Zero,
                ["_DecalMeshViewBias"] = NumericsVector4.Zero
            });
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpLitPlaneMaterial(string shaderName, Scene3DShaderPrepareOptions? options)
    {
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var ps = new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(new NumericsVector4(0.85f, 0.85f, 0.85f, 1.0f)), [], []);
        var pass = new SyntheticPassDef("GBuffer", "GBuffer", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        var reader = new SyntheticShaderPreviewReader(shaderName, [sub]);
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpPbrPlaneMaterial(
        string shaderName,
        NumericsVector4 diffuseAndAo,
        float perceptualRoughness,
        NumericsVector4 specularF0,
        NumericsVector3? rawEmission,
        Scene3DShaderPrepareOptions? options)
    {
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var ps = HdrpDxbc.BuildExposureAwareGBufferPsStage(diffuseAndAo, perceptualRoughness, specularF0, rawEmission);
        var pass = new SyntheticPassDef("GBuffer", "GBuffer", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        var reader = new SyntheticShaderPreviewReader(shaderName, [sub]);
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: options);
    }

    private static ShaderPreviewTexture CreateDirectionalRgba16FloatCubemap(
        int size,
        NumericsVector3 posX,
        NumericsVector3 negX,
        NumericsVector3 posY,
        NumericsVector3 negY,
        NumericsVector3 posZ,
        NumericsVector3 negZ)
    {
        NumericsVector3[] faces = [posX, negX, posY, negY, posZ, negZ];
        int faceFloats = size * size * 4;
        var halfs = new Half[6 * faceFloats];
        for (int f = 0; f < 6; f++)
        {
            Half r = (Half)faces[f].X;
            Half g = (Half)faces[f].Y;
            Half b = (Half)faces[f].Z;
            Half a = (Half)1f;
            int start = f * faceFloats;
            for (int i = 0; i < faceFloats; i += 4)
            {
                halfs[start + i + 0] = r;
                halfs[start + i + 1] = g;
                halfs[start + i + 2] = b;
                halfs[start + i + 3] = a;
            }
        }

        byte[] data = MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
        return new ShaderPreviewTexture(
            Width: size,
            Height: size,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba16Float,
            BytesPerBlock: 8,
            BlockCompressed: false,
            Pixels: data,
            Filter: 1,
            Wrap: 1,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 6,
            Dimension: ShaderPreviewTextureDimension.Cube,
            Srgb: false);
    }

    private static ShaderPreviewTexture CreateSpotSingleMipCubemap(int size, int spotHalfWidth, float spotIntensity, float background)
    {
        int faceFloats = size * size * 4;
        var halfs = new Half[6 * faceFloats];
        Half bg = (Half)background;
        Half sp = (Half)spotIntensity;
        Half one = (Half)1f;
        int center = size / 2;

        for (int f = 0; f < 6; f++)
        {
            int start = f * faceFloats;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool inSpot = f == 4 && Math.Abs(x - center) < spotHalfWidth && Math.Abs(y - center) < spotHalfWidth;
                    Half c = inSpot ? sp : bg;
                    int idx = start + (y * size + x) * 4;
                    halfs[idx + 0] = c;
                    halfs[idx + 1] = c;
                    halfs[idx + 2] = c;
                    halfs[idx + 3] = one;
                }
            }
        }

        byte[] data = MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
        return new ShaderPreviewTexture(
            Width: size,
            Height: size,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba16Float,
            BytesPerBlock: 8,
            BlockCompressed: false,
            Pixels: data,
            Filter: 1,
            Wrap: 1,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 6,
            Dimension: ShaderPreviewTextureDimension.Cube,
            Srgb: false);
    }

    private static void AddUnitQuadMesh(ShaderPreviewRenderer.SceneRenderer renderer, int meshKey, bool singleTriangle = false)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = singleTriangle ? [0, 1, 2] : [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static void AddUnitCubeMesh(ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        const float h = 0.5f;
        NumericsVector3[] corners =
        [
            new(-h, -h, -h), new( h, -h, -h), new( h,  h, -h), new(-h,  h, -h),
            new(-h, -h,  h), new( h, -h,  h), new( h,  h,  h), new(-h,  h,  h)
        ];
        var vertices = corners.Select(p => new ShaderPreviewRenderer.Vertex(
            new NumericsVector4(p, 1f),
            new NumericsVector4(NumericsVector3.Normalize(p), 0f),
            new NumericsVector4(1f, 0f, 0f, 1f),
            NumericsVector4.One,
            NumericsVector4.Zero,
            BlendWeights: NumericsVector4.UnitX)).ToArray();
        uint[] indices =
        [
            0, 1, 2, 0, 2, 3,
            4, 6, 5, 4, 7, 6,
            0, 4, 5, 0, 5, 1,
            3, 2, 6, 3, 6, 7,
            0, 3, 7, 0, 7, 4,
            1, 5, 6, 1, 6, 2
        ];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static (GpuBufferHandle Vb, GpuBufferHandle Ib) CreateFullscreenQuad(IShaderPreviewDevice device)
    {
        float[] quadVerts =
        [
            -1f, -1f, 0f, 1f,
             1f, -1f, 0f, 1f,
             1f,  1f, 0f, 1f,
            -1f,  1f, 0f, 1f
        ];
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];
        return (
            device.CreateBuffer<float>(quadVerts, PreviewBufferKind.Vertex),
            device.CreateBuffer<uint>(quadIndices, PreviewBufferKind.Index));
    }

    private static void FillFace(byte[] buffer, int slice, int faceBytes, byte r, byte g, byte b, byte a)
    {
        int start = slice * faceBytes;
        for (int i = 0; i < faceBytes; i += 4)
        {
            buffer[start + i] = r;
            buffer[start + i + 1] = g;
            buffer[start + i + 2] = b;
            buffer[start + i + 3] = a;
        }
    }

    private static (int X, int Y) ProjectWorldToPixel(
        NumericsVector3 worldUnity,
        NumericsMatrix4x4 view,
        NumericsMatrix4x4 proj,
        int width,
        int height)
    {
        var clip = NumericsVector4.Transform(new NumericsVector4(worldUnity, 1f), view * proj);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int px = Math.Clamp((int)((ndcX * 0.5f + 0.5f) * width), 0, width - 1);
        int py = Math.Clamp((int)((0.5f - ndcY * 0.5f) * height), 0, height - 1);
        return (px, py);
    }

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return (rgba[idx], rgba[idx + 1], rgba[idx + 2], rgba[idx + 3]);
    }

    private static int CountDifferingPixels(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        int diffs = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
            {
                diffs++;
            }
        }
        return diffs;
    }

    private static void AssertVector4NearEqual(NumericsVector4 expected, NumericsVector4 actual, float tolerance = 1e-4f)
    {
        Assert.True(MathF.Abs(expected.X - actual.X) <= tolerance, $"X mismatch: expected {expected}, actual {actual}");
        Assert.True(MathF.Abs(expected.Y - actual.Y) <= tolerance, $"Y mismatch: expected {expected}, actual {actual}");
        Assert.True(MathF.Abs(expected.Z - actual.Z) <= tolerance, $"Z mismatch: expected {expected}, actual {actual}");
        Assert.True(MathF.Abs(expected.W - actual.W) <= tolerance, $"W mismatch: expected {expected}, actual {actual}");
    }

    private static void AssertMatrixNearEqual(NumericsMatrix4x4 expected, NumericsMatrix4x4 actual, float tolerance = 1e-4f)
    {
        Span<float> exp = stackalloc float[16];
        Span<float> act = stackalloc float[16];
        MemoryMarshal.Write(MemoryMarshal.AsBytes(exp), in expected);
        MemoryMarshal.Write(MemoryMarshal.AsBytes(act), in actual);
        for (int i = 0; i < 16; i++)
        {
            Assert.True(MathF.Abs(exp[i] - act[i]) <= tolerance,
                $"Matrix element [{i}] mismatch: expected {exp[i]}, actual {act[i]}.");
        }
    }

    private static Hashtable CreateScriptFogFields(
        float fogIntensity,
        float fogDistanceStart,
        float fogDistanceEnd,
        float fogHeightStart,
        float fogHeightEnd,
        NumericsVector4 fogColorStart,
        NumericsVector4 fogColorEnd,
        int axisMode,
        int layersMode) => new()
        {
            ["fogMode"] = 10,
            ["fogIntensity"] = fogIntensity,
            ["fogColorDuo"] = 0.5f,
            ["fogDistanceStart"] = fogDistanceStart,
            ["fogDistanceEnd"] = fogDistanceEnd,
            ["fogDistanceFalloff"] = 1.5f,
            ["fogHeightStart"] = fogHeightStart,
            ["fogHeightEnd"] = fogHeightEnd,
            ["fogHeightFalloff"] = 2.0f,
            ["farDistanceHeight"] = 50f,
            ["farDistanceOffset"] = 0f,
            ["skyboxFogIntensity"] = 1f,
            ["skyboxFogHeight"] = 0.5f,
            ["skyboxFogFalloff"] = 1f,
            ["skyboxFogOffset"] = 0f,
            ["skyboxFogBottom"] = 0f,
            ["skyboxFogFill"] = 0f,
            ["directionalIntensity"] = 1f,
            ["directionalFalloff"] = 2f,
            ["noiseIntensity"] = 0.25f,
            ["noiseMin"] = 0f,
            ["noiseMax"] = 1f,
            ["noiseScale"] = 30f,
            ["noiseDistanceEnd"] = 50f,
            ["jitterIntensity"] = 0f,
            ["fogColorStart"] = ColorTable(fogColorStart),
            ["fogColorEnd"] = ColorTable(fogColorEnd),
            ["directionalColor"] = ColorTable(NumericsVector4.One),
            ["noiseSpeed"] = new Hashtable { ["x"] = 0.1f, ["y"] = 0.2f, ["z"] = 0.3f },
            ["fogAxisMode"] = axisMode,
            ["fogLayersMode"] = layersMode
        };

    private static Hashtable ColorTable(NumericsVector4 c) => new()
    {
        ["r"] = c.X,
        ["g"] = c.Y,
        ["b"] = c.Z,
        ["a"] = c.W
    };

    private static Material CreateFogPresetMaterial(
        string name,
        float isPreset,
        float intensity,
        float distStart,
        float distEnd,
        float heightStart,
        float heightEnd,
        Color colorStart)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_Name = name;
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_Floats =
            [
                new("_IsHeightFogPreset", isPreset),
                new("_FogIntensity", intensity),
                new("_FogDistanceStart", distStart),
                new("_FogDistanceEnd", distEnd),
                new("_FogHeightStart", heightStart),
                new("_FogHeightEnd", heightEnd)
            ],
            m_Colors =
            [
                new("_FogColorStart", colorStart),
                new("_FogColorEnd", colorStart)
            ]
        };
        return material;
    }

    private static SerializedShaderFloatValue MakeFloatValue(float val, string name = "<noninit>")
    {
        var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
        fv.val = val;
        fv.name = name;
        return fv;
    }

    private static SerializedShaderRTBlendState CreateSerializedBlend(
        float src, float dst, float srcAlpha, float dstAlpha, float op, float alphaOp, float colMask,
        string dstProp = "<noninit>", string colMaskProp = "<noninit>")
    {
        var rt = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
        rt.srcBlend = MakeFloatValue(src);
        rt.destBlend = MakeFloatValue(dst, dstProp);
        rt.srcBlendAlpha = MakeFloatValue(srcAlpha);
        rt.destBlendAlpha = MakeFloatValue(dstAlpha);
        rt.blendOp = MakeFloatValue(op);
        rt.blendOpAlpha = MakeFloatValue(alphaOp);
        rt.colMask = MakeFloatValue(colMask, colMaskProp);
        return rt;
    }

    private static SerializedStencilOp MakeDefaultStencilOp()
    {
        var op = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
        op.pass = MakeFloatValue(0f);
        op.fail = MakeFloatValue(0f);
        op.zFail = MakeFloatValue(0f);
        op.comp = MakeFloatValue(8f); // Always
        return op;
    }

    private static SerializedShaderState CreateSyntheticSerializedShaderState(
        bool rtSeparateBlend,
        SerializedShaderRTBlendState[] targets)
    {
        var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        state.m_Name = "DBufferMesh";
        state.rtBlend = targets;
        state.rtSeparateBlend = rtSeparateBlend;
        state.zClip = MakeFloatValue(1f);
        state.zTest = MakeFloatValue(4f); // LEqual
        state.zWrite = MakeFloatValue(0f);
        state.culling = MakeFloatValue(0f); // Off -> (ShaderPreviewCull)(1 + 0)
        state.offsetFactor = MakeFloatValue(0f);
        state.offsetUnits = MakeFloatValue(0f);
        state.alphaToMask = MakeFloatValue(0f);
        state.stencilOp = MakeDefaultStencilOp();
        state.stencilOpFront = MakeDefaultStencilOp();
        state.stencilOpBack = MakeDefaultStencilOp();
        state.stencilReadMask = MakeFloatValue(255f);
        state.stencilWriteMask = MakeFloatValue(255f);
        state.stencilRef = MakeFloatValue(0f);
        state.fogMode = FogMode.Disabled;
        return state;
    }

    [Fact]
    public void HdrpAuxiliaryPyramids_GatedOnActualConsumers_ShareSsrDepthAndAvoidDuplicateDepthPrepass()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);

        const int size = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                null,
                [new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces))])
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var vs = HdrpDxbc.BuildWorldTransformVsStage();

        var depthPass = new SyntheticPassDef("DepthOnly", "DepthOnly",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(new NumericsVector4(0.8f, 0.4f, 0.2f, 1f)), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Equal, ZWrite = false }
        };
        var deferredMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpNoAuxDeferred",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", [gbufferPass, depthPass])]),
            sceneOptions: prepareOptions);

        var simpleTransPs = D3D11SourceCompiler.Compile(
            "float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(0.2, 0.6, 0.9, 0.5); }",
            "ps_5_0");
        var simpleTransPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly",
            [([], vs)],
            [([], new ShaderPreviewStage(simpleTransPs, [], []))])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha
            }
        };
        var simpleTransMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpNoAuxTransparent",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["RenderPipeline"] = "HDRenderPipeline",
                    ["Queue"] = "Transparent"
                }, "", [simpleTransPass])]),
            sceneOptions: prepareOptions);

        var auxConsumerPs = D3D11SourceCompiler.Compile(
            """
            Texture2D<float4> _NormalBufferTexture : register(t0);
            Texture2D<float> _DepthTexture : register(t1);
            Texture2D<float4> _ColorPyramidTexture : register(t2);
            SamplerState sampler_linear : register(s0);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
            {
                float4 n = _NormalBufferTexture.SampleLevel(sampler_linear, uv, 0);
                float d = _DepthTexture.Load(int3(int2(pos.xy), 0));
                float4 c = _ColorPyramidTexture.SampleLevel(sampler_linear, uv, 1);
                return float4(saturate(c.rgb * 0.5 + n.rgb * 0.35 + d * 0.15), 1.0);
            }
            """,
            "ps_5_0");
        var auxConsumerStage = new ShaderPreviewStage(
            auxConsumerPs,
            [],
            [
                new ShaderPreviewTextureBinding("_NormalBufferTexture", Slot: 0, SamplerSlot: 0, Dimension: ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("_DepthTexture", Slot: 1, SamplerSlot: -1, Dimension: ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("_ColorPyramidTexture", Slot: 2, SamplerSlot: 0, Dimension: ShaderPreviewTextureDimension.Texture2D)
            ]);
        var auxConsumerPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly",
            [([], vs)],
            [([], auxConsumerStage)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha
            }
        };
        var auxConsumerMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpAuxConsumerTransparent",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["RenderPipeline"] = "HDRenderPipeline",
                    ["Queue"] = "Transparent"
                }, "", [auxConsumerPass])]),
            sceneCameraTextures: true,
            sceneOptions: prepareOptions);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 2.5f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, deferredMat);
        renderer.AddMaterial(2, simpleTransMat);
        renderer.AddMaterial(3, auxConsumerMat);
        renderer.SetFallbackMaterial(4, new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.8f, 0.8f, 0.8f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0.9f,
            Smoothness: 0.95f,
            IsDoubleSided: true)
        {
            HdrpLit = new HdrpLitMaterial { Feature = HdrpLitFeature.Standard }
        });
        AddUnitQuadMesh(renderer, meshKey: 1);

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

        // Zero auxiliary consumers: even with transparent draws, pyramids/normal buffer must NOT build,
        // and the opaque depth prepass must run only ONCE (never duplicated).
        Scene3DShaderDraw[] noConsumerDraws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f), ViewDepth: 5f),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.2f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.5f), ViewDepth: 4.5f),
            new(2, MaterialKey: 4, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.8f, 0.8f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.6f, 0f, 0.2f), ViewDepth: 4.8f, IsFallbackPbr: true)
        ];
        var noConsumerFrame = renderer.Render(noConsumerDraws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        Assert.False(renderer.LastFrameHdrpNormalBufferBuilt);
        Assert.False(renderer.LastFrameHdrpDepthPyramidBuilt);
        Assert.False(renderer.LastFrameHdrpColorPyramidBuilt);
        Assert.Equal(0, renderer.LastFrameHdrpAuxiliaryPassCount);
        Assert.Equal(1, renderer.LastFrameHdrpDepthPrepassCount);
        Assert.True(ReadPixel(noConsumerFrame.RgbaPixels, size, size / 2, size / 2).B > 30);

        // Active auxiliary consumer + Lit SSR on 128x128: all 3 auxiliary targets build and SSR shares its 4 depth reduction levels.
        renderer.SetAdvancedPostFxStack(new AdvancedPostFxVolumeStack(
            new AdvancedVolumeOverride(true, 0, 1, 0, 0,
                ScreenSpaceReflection: new(
                    Enabled: true, MaxRaySteps: 16, MinSmoothness: 0.2f,
                    SmoothnessFadeStart: 0.3f, ObjectThickness: 0.1f,
                    MaxRayDistance: 20f, Intensity: 1f)),
            []));
        Scene3DShaderDraw[] consumerDraws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f), ViewDepth: 5f),
            new(1, MaterialKey: 4, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.2f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.6f, 0f, 0.2f), ViewDepth: 4.8f, IsFallbackPbr: true),
            new(2, MaterialKey: 3, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(1.2f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(0.4f, 0f, 0.5f), ViewDepth: 4.5f)
        ];
        var consumerFrame = renderer.Render(consumerDraws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        Assert.True(renderer.LastFrameSsrActive);
        Assert.True(renderer.LastFrameHdrpNormalBufferBuilt);
        Assert.True(renderer.LastFrameHdrpDepthPyramidBuilt);
        Assert.True(renderer.LastFrameHdrpColorPyramidBuilt);
        Assert.Equal(4, renderer.LastFrameHdrpSsrSharedDepthLevels);
        Assert.Equal(1, renderer.LastFrameHdrpDepthPrepassCount);
        var centerPx = ReadPixel(consumerFrame.RgbaPixels, size, size / 2, size / 2);
        Assert.True(centerPx.R + centerPx.G + centerPx.B > 30, $"Expected visible aux-consumer output, got {centerPx}.");
    }

    [Fact]
    public void HdrpShadows_DynamicNonTimeAnimatedCaster_PreservesCacheAcrossTimeAdvance_AndSkipsUnusedBufferVariants()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);

        const int size = 128;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var vs = HdrpDxbc.BuildWorldTransformVsStage();
        var scPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildDepthOnlyPs(), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, ZClip = false }
        };
        var gbufferPass = new SyntheticPassDef("GBuffer", "GBuffer",
            [([], vs)],
            [([], new ShaderPreviewStage(HdrpDxbc.BuildConstantGBufferPs(new NumericsVector4(0.95f, 0.95f, 0.95f, 1f)), [], []))])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var deferredMat = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpShadowStability",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", [gbufferPass, scPass])]),
            sceneOptions: prepareOptions);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 6f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 3.0f, 0f, true, ShadowType: 1)
        {
            Hdrp = new Scene3DHdrpLight(0f, 1000f, false, true, true, 0, true, 0.9f, default, false, 0.4f, 0.5f, 0.1f, 10000f, 256)
        };
        var spot = new Scene3DLightInfo(
            "Spot",
            LightType.Spot,
            DirectionOrPositionRH: new NumericsVector3(0f, 0f, 4.5f),
            ColorRgb: NumericsVector3.One,
            Intensity: 30f,
            Range: 15f,
            IsEnabled: true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f),
            SpotAngle: 70f,
            ShadowType: 1,
            ShadowNearPlane: 0.2f)
        {
            Hdrp = new Scene3DHdrpLight(0.05f, 1000f, true, true, true, 0, true, 0.9f, default, false, 0.4f, 0.5f, 0.2f, 1000f, 256)
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun, spot], env), true, env, camera.Position);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateD3D11Device());
        renderer.AddMaterial(1, deferredMat);
        AddUnitQuadMesh(renderer, meshKey: 1);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

        Scene3DShaderDraw[] MakeDraws(float casterX) =>
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(3f, 3f, 1f), 6f, CastShadows: 0),
            new(1, 1, 1, NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1f) * NumericsMatrix4x4.CreateTranslation(casterX, 0f, 2f), 4f, CastShadows: Renderer.ShadowCastingModeShadowsOnly)
        ];

        // Frame 1: initial static render. Unused alternate shadow variants (Directional80, ShadowDatas240) must NOT be uploaded.
        var drawsA = MakeDraws(-0.8f);
        _ = renderer.Render(drawsA, view, projection, eye, size, size, 0.0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        Assert.Equal(
            ShaderPreviewRenderer.SceneRenderer.HdrpShadowBufferVariants.Directional104
            | ShaderPreviewRenderer.SceneRenderer.HdrpShadowBufferVariants.ShadowDatas208,
            renderer.LastFrameHdrpShadowBufferUploadMask);

        // Frame 2: move caster once so it is classified as dynamic in the shadow motion tracker.
        var drawsB = MakeDraws(0.5f);
        var movedFrame = renderer.Render(drawsB, view, projection, eye, size, size, 1.0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        Assert.True(renderer.LastFrameHdrpShadowCascadeRedraws > 0);

        // Frame 3: advance Time significantly with identical transforms -> both cascade & punctual caches MUST hit with 0 redraws!
        var timeAdvancedFrame = renderer.Render(drawsB, view, projection, eye, size, size, 4.5f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        Assert.Equal(0, renderer.LastFrameHdrpShadowCascadeRedraws);
        Assert.True(renderer.LastFrameHdrpShadowCascadeCacheHits > 0);
        Assert.Equal(0, renderer.LastFrameHdrpPunctualStaticRedraws);
        Assert.True(renderer.LastFrameHdrpPunctualTileCacheHits > 0);
        Assert.Equal(0, CountDifferingPixels(movedFrame.RgbaPixels, timeAdvancedFrame.RgbaPixels));

        // Frame 4: move caster again -> shadow MUST update cleanly.
        var drawsC = MakeDraws(-0.2f);
        var movedAgainFrame = renderer.Render(drawsC, view, projection, eye, size, size, 5.0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        Assert.True(renderer.LastFrameHdrpShadowCascadeRedraws > 0);
        Assert.True(CountDifferingPixels(timeAdvancedFrame.RgbaPixels, movedAgainFrame.RgbaPixels) > 0);
    }

    // -------------------------------------------------------------------------
    // Synthetic Pass/Reader & Live-Forwarding Counting Device Helpers
    // -------------------------------------------------------------------------

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public ShaderPreviewState State { get; init; } = new();
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SyntheticShaderPreviewReader : ShaderPreviewReader
    {
        private readonly Dictionary<string, NumericsVector4> _values;
        private readonly Dictionary<string, string> _texDefaults;

        internal SyntheticShaderPreviewReader(
            string name,
            IReadOnlyList<ShaderPreviewSubShader> subShaders,
            Dictionary<string, NumericsVector4>? values = null,
            Dictionary<string, string>? texDefaults = null)
        {
            Name = name;
            SubShaders = subShaders;
            _values = values ?? new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
            _texDefaults = texDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public override string Name { get; }
        public override IReadOnlyDictionary<string, NumericsVector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _texDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def)
            {
                return [];
            }
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(p => (IReadOnlyList<string>)p.Keywords),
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
            var vMatch = MatchVariants(def.VertexVariants, v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var mergedKeywords = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage);
        }
    }

    private sealed class CountingPreviewDevice(IShaderPreviewDevice inner) : IShaderPreviewDevice
    {
        private readonly IShaderPreviewDevice _inner = inner;
        private readonly HashSet<GpuGraphicsPipelineHandle> _depthOnlyPipelines = [];
        private readonly Dictionary<GpuBufferHandle, byte[]> _bufferSnapshots = [];
        private readonly Dictionary<int, GpuBufferHandle> _boundVsCbs = [];
        private readonly Dictionary<int, GpuBufferHandle> _boundPsCbs = [];
        private bool _currentPassIsDepthOnly;

        public int DepthOnlyDrawCount { get; private set; }
        public Dictionary<int, byte[]> LastDrawVertexConstantBuffers { get; } = [];
        public Dictionary<int, byte[]> LastDrawPixelConstantBuffers { get; } = [];

        public void ResetCounts()
        {
            DepthOnlyDrawCount = 0;
            LastDrawVertexConstantBuffers.Clear();
            LastDrawPixelConstantBuffers.Clear();
        }

        public string BackendName => _inner.BackendName;
        public ShaderPreviewBackendKind BackendKind => _inner.BackendKind;
        public PreviewDeviceCapabilities Capabilities => _inner.Capabilities;
        public IDisposable EnterContextScope() => _inner.EnterContextScope();

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            var handle = _inner.CreateBuffer(initialData, kind, mutable, structureStride);
            _bufferSnapshots[handle] = initialData.ToArray();
            return handle;
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
        {
            _inner.UpdateBuffer(buffer, data);
            _bufferSnapshots[buffer] = data.ToArray();
        }

        public void DestroyBuffer(GpuBufferHandle buffer)
        {
            _bufferSnapshots.Remove(buffer);
            _inner.DestroyBuffer(buffer);
        }

        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => _inner.CreateComputeBuffer(elementCount, elementStride);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => _inner.CreateAppendBuffer(capacity, elementStride);

        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
            ReadOnlySpan<PreviewTextureSubresource> subresources = default) => _inner.CreateTexture(desc, initialData, subresources);

        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) =>
            _inner.UpdateTexture2D(texture, pixels, rowPitch, arraySlice, mipLevel);

        public void DestroyTexture(GpuTextureHandle texture) => _inner.DestroyTexture(texture);
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => _inner.CreateSampler(desc);
        public void DestroySampler(GpuSamplerHandle sampler) => _inner.DestroySampler(sampler);

        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
        {
            var handle = _inner.CreateGraphicsPipeline(desc);
            if (desc.DepthOnly)
            {
                _depthOnlyPipelines.Add(handle);
            }
            return handle;
        }

        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => _inner.CreateComputePipeline(desc);

        public void ClearBindings()
        {
            _boundVsCbs.Clear();
            _boundPsCbs.Clear();
            _currentPassIsDepthOnly = false;
            _inner.ClearBindings();
        }

        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
            float background = 0.18f, float depthValue = 1f) => _inner.ClearFrame(colorTarget, depthTarget, size, showBackgroundPattern, background, depthValue);

        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) => _inner.ClearColor(colorTarget, color);
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
            _inner.ClearColor(colorTarget, color, arraySlice, mipLevel);
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) => _inner.ClearDepth(depthTarget, value, clearStencil);
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) => _inner.ClearComputeOutput(buffer);
        public void ClearComputeOutput(GpuTextureHandle texture) => _inner.ClearComputeOutput(texture);
        public nint GetTextureSharedHandle(GpuTextureHandle handle) => _inner.GetTextureSharedHandle(handle);
        public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100) => _inner.AcquireSharedTexture(handle, timeoutMs);
        public void ReleaseSharedTexture(GpuTextureHandle handle) => _inner.ReleaseSharedTexture(handle);
        public void Flush() => _inner.Flush();

        public void SetRenderPass(PreviewRenderPassDesc pass)
        {
            _currentPassIsDepthOnly = _depthOnlyPipelines.Contains(pass.Pipeline);
            _inner.SetRenderPass(pass);
        }

        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
            _inner.SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology);
        public void SetTopology(PreviewPrimitiveTopology topology) => _inner.SetTopology(topology);
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) => _inner.BindComputePipeline(pipeline);

        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
        {
            if (stage == ShaderPreviewProgramKind.Vertex) _boundVsCbs[slot] = buffer;
            else if (stage == ShaderPreviewProgramKind.Pixel) _boundPsCbs[slot] = buffer;
            _inner.SetConstantBuffer(stage, slot, buffer);
        }

        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) => _inner.SetTexture(stage, slot, texture);
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) => _inner.SetSampler(stage, slot, sampler);
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => _inner.SetStructuredBuffer(stage, slot, buffer);
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) => _inner.SetStructuredBuffer(stage, slot, buffer);
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) => _inner.SetStructuredBuffer(stage, slot, buffer);
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) => _inner.SetComputeOutput(slot, buffer);
        public void SetComputeOutput(int slot, GpuTextureHandle texture) => _inner.SetComputeOutput(slot, texture);

        public void DrawIndexed(int indexCount, int startIndex = 0)
        {
            if (_currentPassIsDepthOnly)
            {
                DepthOnlyDrawCount++;
            }
            SnapshotBoundConstantBuffers();
            _inner.DrawIndexed(indexCount, startIndex);
        }

        public void DrawVertices(int vertexCount) => _inner.DrawVertices(vertexCount);
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) => _inner.DrawAppendPoints(appendBuffer);
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => _inner.Dispatch(groupsX, groupsY, groupsZ);
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) =>
            _inner.CopyColor(source, destination, resolveMultisample);
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) =>
            _inner.CopySubresource(source, sourceMip, sourceSlice, destination, destinationMip, destinationSlice);
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) => _inner.RequireMultisampling(format, sampleCount);
        public void RequireVertexRenderTargetArrayIndex() => _inner.RequireVertexRenderTargetArrayIndex();
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
            _inner.ReadPixels(source, width, height, format);
        public void Dispose() => _inner.Dispose();

        private void SnapshotBoundConstantBuffers()
        {
            LastDrawVertexConstantBuffers.Clear();
            foreach (var (slot, handle) in _boundVsCbs)
            {
                if (_bufferSnapshots.TryGetValue(handle, out var bytes))
                {
                    LastDrawVertexConstantBuffers[slot] = (byte[])bytes.Clone();
                }
            }
            LastDrawPixelConstantBuffers.Clear();
            foreach (var (slot, handle) in _boundPsCbs)
            {
                if (_bufferSnapshots.TryGetValue(handle, out var bytes))
                {
                    LastDrawPixelConstantBuffers[slot] = (byte[])bytes.Clone();
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Minimal SM5 DXBC Assembler for Synthetic HDRP & GPU Feature Shaders
    // -------------------------------------------------------------------------

    private static class HdrpDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        /// <summary>
        /// HDRP camera-relative VS with unity_ObjectToWorld (cb1[0..3]) -> subtract _WorldSpaceCameraPos_Internal (cb0[4]) -> multiply _ViewProjMatrix (cb0[0..3]).
        /// </summary>
        public static ShaderPreviewStage BuildWorldTransformVsStage()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 5)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 4)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            // r1 = v0 * unity_ObjectToWorld (cb1[0..3])
            EmitMatrixTransformFromInput(body, srcInputReg: 0, cbSlot: 1, cbBaseVec: 0, dstTempReg: 1);
            // r1.xyz = r1.xyz - _WorldSpaceCameraPos_Internal.xyz (cb0[4]); r1.w = 1
            EmitInst(body, DxbcOpcode.Mad, 0,
                [OpReg(DxbcOperandType.Temp, 1, 0x7), OpCbSrc(0, 4), OpImm4(FloatBits(-1f), FloatBits(-1f), FloatBits(-1f), 0u), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 1, 0x8), OpImm1(FloatBits(1f))]);
            // r0 = r1 * _ViewProjMatrix (cb0[0..3])
            EmitMatrixTransformFromTemp(body, srcTempReg: 1, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            byte[] bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 80,
                    [
                        new("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                        new("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
                    ]),
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 64,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)
                    ])
                ],
                []);
        }

        /// <summary>
        /// HDRP camera-relative VS assuming identity object transform (used with ShaderPreviewRenderer standalone sphere).
        /// </summary>
        public static ShaderPreviewStage BuildCameraRelativeVsStage()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 5)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.Mad, 0,
                [OpReg(DxbcOperandType.Temp, 1, 0x7), OpCbSrc(0, 4), OpImm4(FloatBits(-1f), FloatBits(-1f), FloatBits(-1f), 0u), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 1, 0x8), OpImm1(FloatBits(1f))]);
            EmitMatrixTransformFromTemp(body, srcTempReg: 1, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body),
                [
                    new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 80,
                    [
                        new("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                        new("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
                    ])
                ],
                []);
        }

        public static byte[] BuildFullscreenPassVs()
        {
            var inputs = new List<SigSpec> { new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF) };
            var outputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildDepthOnlyPs()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0u, 0u, 0u, 0u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        /// <summary>
        /// HDRP 4-target Standard Lit GBuffer PS outputting constant diffuse color and +Z octahedral normal.
        /// </summary>
        public static byte[] BuildConstantGBufferPs(NumericsVector4 diffuse)
        {
            var outputs = new List<SigSpec>();
            var body = new List<uint>();
            for (uint slot = 0; slot < 4; slot++)
            {
                outputs.Add(new("SV_Target", slot, DxbcSystemValue.Target, DxbcComponentType.Float32, slot, 0xF));
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, slot, 0xF)]);
            }
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(diffuse.X), FloatBits(diffuse.Y), FloatBits(diffuse.Z), FloatBits(diffuse.W))]);
            // +Z octahedral normal (2048, 2048) packed in GBuffer1.rgb, perceptualRoughness = 0.6
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(0u, 0u, FloatBits(136f / 255f), FloatBits(0.6f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(0u, 0u, 0u, 0u)]);
            // HDRP no-emission marker
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpImm4(FloatBits(2048f), FloatBits(1f), FloatBits(1024f), 0u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                outputs,
                body);
        }

        public static ShaderPreviewStage BuildExposureAwareGBufferPsStage(
            NumericsVector4 diffuseAndAo,
            float perceptualRoughness,
            NumericsVector4 specularF0,
            NumericsVector3? rawEmission)
        {
            var outputs = new List<SigSpec>();
            var body = new List<uint>();
            var textures = new List<ShaderPreviewTextureBinding>();
            if (rawEmission.HasValue)
            {
                EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
                textures.Add(new ShaderPreviewTextureBinding("_ExposureTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D));
            }
            for (uint slot = 0; slot < 4; slot++)
            {
                outputs.Add(new("SV_Target", slot, DxbcSystemValue.Target, DxbcComponentType.Float32, slot, 0xF));
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, slot, 0xF)]);
            }
            if (rawEmission.HasValue)
            {
                EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            }

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(diffuseAndAo.X), FloatBits(diffuseAndAo.Y), FloatBits(diffuseAndAo.Z), FloatBits(diffuseAndAo.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(0u, 0u, FloatBits(136f / 255f), FloatBits(perceptualRoughness))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(FloatBits(specularF0.X), FloatBits(specularF0.Y), FloatBits(specularF0.Z), FloatBits(specularF0.W))]);
            if (rawEmission is { } em)
            {
                // r0 = _ExposureTexture.Load(int3(0, 0, 0)); o3.rgb = rawEmission * r0.x (pre-exposed like real HDRP/Lit)
                EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0u, 0u, 0u, 0u), OpSrc(DxbcOperandType.Resource, 0)]);
                EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 3, 0x7), OpImm4(FloatBits(em.X), FloatBits(em.Y), FloatBits(em.Z), 0u), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0x8), OpImm1(0u)]);
            }
            else
            {
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpImm4(FloatBits(2048f), FloatBits(1f), FloatBits(1024f), 0u)]);
            }
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                outputs,
                body);
            return new ShaderPreviewStage(bytecode, [], textures.ToArray());
        }

        public static byte[] BuildSolidForwardPs(NumericsVector4 color)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        /// <summary>
        /// HDRP Lit GBuffer PS that loads _DBufferTexture0 (and optionally _DBufferTexture3 in 4RT mode) at SV_Position.xy
        /// and blends diffuse = (_BaseColor.rgb * d0.a + d0.rgb) * d3.r.
        /// </summary>
        public static ShaderPreviewStage BuildHdrpDecalAwareGBufferPsStage(bool sampleFourthTarget)
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)
            };
            var outputs = new List<SigSpec>();
            var body = new List<uint>();

            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2DArray, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            if (sampleFourthTarget)
            {
                EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2DArray, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            }
            EmitInst(body, DxbcOpcode.DclInputPsSiv, (uint)DxbcInterpolationMode.LinearNoPerspective, [OpReg(DxbcOperandType.Input, 0, 0xF), (uint)DxbcSystemValue.Position]);
            for (uint slot = 0; slot < 4; slot++)
            {
                outputs.Add(new("SV_Target", slot, DxbcSystemValue.Target, DxbcComponentType.Float32, slot, 0xF));
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, slot, 0xF)]);
            }
            EmitInst(body, DxbcOpcode.DclTemps, 0, [4u]);

            // r1.xy = ftoi(v0.xy), r1.zw = (0, 0) -> int4(pixelX, pixelY, slice=0, mip=0)
            EmitInst(body, DxbcOpcode.FtoI, 0, [OpReg(DxbcOperandType.Temp, 1, 0x3), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 1, 0xC), OpImm4(0u, 0u, 0u, 0u)]);

            // r0 = _DBufferTexture0.Load(r1)
            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1), OpSrc(DxbcOperandType.Resource, 0)]);
            // r2.rgb = _BaseColor.rgb * r0.a + r0.rgb
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpCbSrc(0, 0), OpSrcSelect(DxbcOperandType.Temp, 0, 3), OpSrc(DxbcOperandType.Temp, 0)]);

            if (sampleFourthTarget)
            {
                // r3 = _DBufferTexture3.Load(r1); r2.rgb *= r3.r
                EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Temp, 1), OpSrc(DxbcOperandType.Resource, 1)]);
                EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 3, 0)]);
            }

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 2)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(0u, 0u, FloatBits(136f / 255f), FloatBits(0.6f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(0u, 0u, 0u, 0u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpImm4(FloatBits(2048f), FloatBits(1f), FloatBits(1024f), 0u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var textures = new List<ShaderPreviewTextureBinding>
            {
                new("_DBufferTexture0", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray)
            };
            if (sampleFourthTarget)
            {
                textures.Add(new("_DBufferTexture3", Slot: 1, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2DArray));
            }

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body),
                [new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16, [new("_BaseColor", 0, 1, 4, false, 1, 0)])],
                textures.ToArray());
        }

        /// <summary>
        /// HDRP DBufferMesh decal PS writing 3 or 4 DBuffer render targets.
        /// </summary>
        public static byte[] BuildHdrpDBufferMeshPs(int targetCount, NumericsVector4 albedoOutput, NumericsVector4 rt3Output)
        {
            var outputs = new List<SigSpec>();
            var body = new List<uint>();
            for (uint slot = 0; slot < (uint)targetCount; slot++)
            {
                outputs.Add(new("SV_Target", slot, DxbcSystemValue.Target, DxbcComponentType.Float32, slot, 0xF));
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, slot, 0xF)]);
            }
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(albedoOutput.X), FloatBits(albedoOutput.Y), FloatBits(albedoOutput.Z), FloatBits(albedoOutput.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF),
                OpImm4(FloatBits(0.5f), FloatBits(0.5f), FloatBits(0.5f), FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF),
                OpImm4(0u, 0u, 0u, FloatBits(1f))]);
            if (targetCount >= 4)
            {
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF),
                    OpImm4(FloatBits(rt3Output.X), FloatBits(rt3Output.Y), FloatBits(rt3Output.Z), FloatBits(rt3Output.W))]);
            }
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                outputs,
                body);
        }

        /// <summary>
        /// Height-fog PS reading AHF_FogColorStart, AHF_FogIntensity, AHF_FogHeightStart, AHF_FogDistanceEnd from cb0[0..3]
        /// and outputting AHF_FogColorStart.rgb * AHF_FogIntensity.x.
        /// </summary>
        public static ShaderPreviewStage BuildHeightFogSamplePsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 4)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpCbSrc(0, 0), OpCbSrcSelect(0, 1, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [
                    new ShaderPreviewBuffer("HeightFogGlobals", Slot: 0, Size: 64,
                    [
                        new("AHF_FogColorStart", 0, 1, 4, false, 1, 0),
                        new("AHF_FogIntensity", 0, 1, 4, false, 1, 16),
                        new("AHF_FogHeightStart", 0, 1, 4, false, 1, 32),
                        new("AHF_FogDistanceEnd", 0, 1, 4, false, 1, 48)
                    ])
                ],
                []);
        }

        /// <summary>
        /// Samples TextureCubeArray t0/s0 with (dir.xyz, slice) from cb0[0] at LOD 0.
        /// </summary>
        public static byte[] BuildSampleCubeArrayPs()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCubeArray, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.SampleL, 0,
                [OpReg(DxbcOperandType.Output, 0, 0xF), OpCbSrc(0, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        /// <summary>
        /// Samples both _SkyTexture (t0) and _EnvCubemapTextures (t1) as TextureCubeArray and adds a bright green tint.
        /// </summary>
        public static byte[] BuildHdrpSkyAndEnvCubeArrayPs()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCubeArray, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCubeArray, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            var coord = OpImm4(0u, 0u, FloatBits(1f), 0u);
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), coord, OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), coord, OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpImm4(0u, FloatBits(0.85f), 0u, 0u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        /// <summary>
        /// Reads float4 at index 0, byte offset <paramref name="byteOffset"/> from a StructuredBuffer of
        /// <paramref name="stride"/> bytes bound at t0, outputting rgb to SV_Target0.
        /// </summary>
        public static ShaderPreviewStage BuildStructuredOffsetReadPsStage(string bufferName, uint stride, uint byteOffset)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), stride]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.LdStructured, 0,
                [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(0u), OpImm1(byteOffset), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [],
                [])
            {
                StructuredBuffers = [new ShaderPreviewStructuredBufferBinding(bufferName, Slot: 0)]
            };
        }

        /// <summary>
        /// Reads float4 element at index cb0[0].x (uint) from StructuredBuffer t0 and outputs it to SV_Target0.
        /// </summary>
        public static byte[] BuildStructuredBufferElementPs(uint stride)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), stride]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0,
                [OpReg(DxbcOperandType.Output, 0, 0xF), OpCbSrcSelect(0, 0, 0), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        /// <summary>
        /// ForwardOnly PS reading uint _DirectionalLightCount from cb0[0].x and summing DirectionalLightData.color
        /// at byte offset 88 from 236-byte StructuredBuffer _DirectionalLightDatas (t0) for slots 0 and 1.
        /// </summary>
        public static ShaderPreviewStage BuildForwardDirectionalLightsPsStage()
        {
            const uint ifNonZeroControl = 1u << 7; // Bit 18 of opcode token (TestNonZero)
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), (uint)HdrpRenderPipelineProvider.DirectionalLightDataStride]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            // r0 = (0, 0, 0, 1)
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0u, 0u, 0u, FloatBits(1f))]);

            // if (_DirectionalLightCount != 0) r0.xyz += _DirectionalLightDatas[0].color (offset 88)
            EmitInst(body, DxbcOpcode.If, ifNonZeroControl, [OpCbSrcSelect(0, 0, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm1(0u), OpImm1(88u), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.EndIf, 0, []);

            // if (_DirectionalLightCount >= 2) r0.xyz += _DirectionalLightDatas[1].color (offset 88)
            EmitInst(body, DxbcOpcode.UGe, 0, [OpReg(DxbcOperandType.Temp, 2, 0x1), OpCbSrcSelect(0, 0, 0), OpImm1(2u)]);
            EmitInst(body, DxbcOpcode.If, ifNonZeroControl, [OpSrcSelect(DxbcOperandType.Temp, 2, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm1(1u), OpImm1(88u), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.EndIf, 0, []);

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [
                    new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 16,
                    [
                        new("_DirectionalLightCount", Type: 1, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 0)
                    ])
                ],
                [])
            {
                StructuredBuffers =
                [
                    new ShaderPreviewStructuredBufferBinding("_DirectionalLightDatas", Slot: 0)
                ]
            };
        }

        private static void EmitMatrixTransformFromInput(List<uint> body, uint srcInputReg, uint cbSlot, uint cbBaseVec, uint dstTempReg)
        {
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 0), OpCbSrc(cbSlot, cbBaseVec + 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 1), OpCbSrc(cbSlot, cbBaseVec + 1), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 2), OpCbSrc(cbSlot, cbBaseVec + 2), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 3), OpCbSrc(cbSlot, cbBaseVec + 3), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
        }

        private static void EmitMatrixTransformFromTemp(List<uint> body, uint srcTempReg, uint cbSlot, uint cbBaseVec, uint dstTempReg)
        {
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Temp, srcTempReg, 0), OpCbSrc(cbSlot, cbBaseVec + 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Temp, srcTempReg, 1), OpCbSrc(cbSlot, cbBaseVec + 1), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Temp, srcTempReg, 2), OpCbSrc(cbSlot, cbBaseVec + 2), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Temp, srcTempReg, 3), OpCbSrc(cbSlot, cbBaseVec + 3), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
            [0u | ((uint)type << 12) | (1u << 20), slot];

        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];

        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        private static uint[] OpCbSrcSelect(uint slot, uint index, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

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
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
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
