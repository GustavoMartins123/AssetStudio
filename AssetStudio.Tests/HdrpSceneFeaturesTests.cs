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
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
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

    private static readonly Lazy<bool> D3D11Supported = new(D3D11PreviewDevice.IsSupportedOnCurrentHost);

    private bool IsD3D11Available()
    {
        if (D3D11Supported.Value)
        {
            return true;
        }
        _output.WriteLine("Skipping live Direct3D 11 GPU test: hardware D3D11 device is unavailable.");
        return false;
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

        using var countingDevice = new CountingPreviewDevice(new D3D11PreviewDevice());
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(countingDevice);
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
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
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
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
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

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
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

        using var countingDevice = new CountingPreviewDevice(new D3D11PreviewDevice());
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(countingDevice);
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
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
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

        using var countingDevice = new CountingPreviewDevice(new D3D11PreviewDevice());
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(countingDevice);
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
            var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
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
        var (view, reversedProj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCameraReversedZ(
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

        Scene3DShaderFrame RenderLights(D3D11ShaderPreviewRenderer.SceneRenderer r, FreeFlyCameraState cam, int lightCount)
        {
            var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
                cam.ComputeViewMatrix(),
                cam.ComputeProjectionMatrix(1f),
                cam.Position);
            var subset = new List<Scene3DLightInfo>(allLights[..lightCount]);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights(subset, env), true, env, cam.Position);
            return r.Render([planeDraw], view, proj, eye, size, size, 0f,
                CancellationToken.None, renderOptions, lighting, cam.NearPlane, cam.FarPlane);
        }

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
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

        // Cross-check the shrunk (12) and regrown (80) dynamic-slice frames against a fresh SceneRenderer (0px corruption).
        using var referenceRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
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

        using var device = new D3D11PreviewDevice();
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

        using var device = new D3D11PreviewDevice();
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

        using var device = new D3D11PreviewDevice();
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

        using var device = new D3D11PreviewDevice();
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
        var (view, forwardProj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var reversedProj = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(forwardProj, near, far);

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
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(
            new ShaderPreviewParameter("_FrustumPlanes", 0, 1, 4, false, 6, 0), scene, draw));
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(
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

        using var countingDevice = new CountingPreviewDevice(new D3D11PreviewDevice());
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(countingDevice);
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
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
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

        var lmSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [fullLmPass, lmOnlyPass, shadowmaskStrippedBasePass]);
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

        // Without HasSceneShadowmask or EnableShadowmask, stripped base variant must still fail strictly
        Assert.Throws<NotSupportedException>(() => HdrpRenderPipelineProvider.PreparePass(
            lmReader, lmSub, shadowmaskStrippedBasePass, emptyKeywords, emptyValues, compatible: null,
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

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static void AddUnitCubeMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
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
