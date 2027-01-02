#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SceneRendererEngineFixesTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static bool IsLiveD3D11Available()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        return true;
    }

    [Fact]
    public void ReversedDepthHelpers_ColorBlendingClassification_AndAcesTonemap_AreExact()
    {
        // Huge far/near ratio (1e6) where float32 M33+1 cancels out without explicit (near, far).
        const float near = 0.05f;
        const float far = 50000f;
        var glProj = new FreeFlyCameraState { NearPlane = near, FarPlane = far }.ComputeProjectionMatrix(16f / 9f);
        var (_, fwdProj, _) = ShaderPreviewRenderer.ConvertSceneCamera(NMatrix.Identity, glProj, NVector3.Zero);

        var (resolvedNear, resolvedFar) = ShaderPreviewRenderer.ResolveProjectionNearFar(in fwdProj, near, far);
        Assert.Equal(near, resolvedNear, 5);
        Assert.Equal(far, resolvedFar, 2);

        var revProj = ShaderPreviewRenderer.ConvertProjectionToReversedZ(fwdProj, near, far);
        Assert.True(ShaderPreviewRenderer.IsReversedZProjection(in revProj));
        Assert.Equal(revProj, ShaderPreviewRenderer.ConvertProjectionToReversedZ(revProj, near, far));

        // Near point maps to z/w = 1.0; far point maps to z/w = 0.0; mid point maps accurately via _ZBufferParams.
        var pNear = NVector4.Transform(new NVector4(0f, 0f, -near, 1f), revProj);
        var pFar = NVector4.Transform(new NVector4(0f, 0f, -far, 1f), revProj);
        var pMid = NVector4.Transform(new NVector4(0f, 0f, -12.5f, 1f), revProj);
        Assert.Equal(1f, pNear.Z / pNear.W, 4);
        Assert.Equal(0f, pFar.Z / pFar.W, 4);

        var zParams = ShaderPreviewRenderer.ReversedDepthParameters(near, far);
        float rawMid = pMid.Z / pMid.W;
        float eyeMid = 1f / (zParams.Z * rawMid + zParams.W);
        float lin01Mid = 1f / (zParams.X * rawMid + zParams.Y);
        Assert.InRange(eyeMid, 12.4f, 12.6f);
        Assert.InRange(lin01Mid, 12.4f / far, 12.6f / far);

        // ZTest inversion for Reversed-Z.
        Assert.Equal(ShaderPreviewDepth.Greater, ShaderPreviewRenderer.InvertDepthTestForReversedZ(ShaderPreviewDepth.Less));
        Assert.Equal(ShaderPreviewDepth.GEqual, ShaderPreviewRenderer.InvertDepthTestForReversedZ(ShaderPreviewDepth.LEqual));
        Assert.Equal(ShaderPreviewDepth.Less, ShaderPreviewRenderer.InvertDepthTestForReversedZ(ShaderPreviewDepth.Greater));
        Assert.Equal(ShaderPreviewDepth.LEqual, ShaderPreviewRenderer.InvertDepthTestForReversedZ(ShaderPreviewDepth.GEqual));
        Assert.Equal(ShaderPreviewDepth.Equal, ShaderPreviewRenderer.InvertDepthTestForReversedZ(ShaderPreviewDepth.Equal));
        Assert.Equal(ShaderPreviewDepth.Always, ShaderPreviewRenderer.InvertDepthTestForReversedZ(ShaderPreviewDepth.Always));

        // Separate-alpha blend with RGB One/Zero is NOT color blending (opaque!).
        var opaqueSeparateAlpha = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.Zero,
            SourceAlpha = ShaderPreviewBlend.Zero,
            DestinationAlpha = ShaderPreviewBlend.One
        };
        Assert.False(ShaderPreviewRenderer.HasColorBlending(opaqueSeparateAlpha));
        Assert.False(ShaderPreviewRenderer.HasColorBlending(new ShaderPreviewState { Blend = false }));
        Assert.True(ShaderPreviewRenderer.HasColorBlending(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha
        }));
        Assert.True(ShaderPreviewRenderer.HasColorBlending(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One
        }));

        // ACES filmic tonemap compresses HDR smoothly without hard clipping mid-high radiance.
        Assert.Equal(0f, ShaderPreviewRenderer.AcesToneMap(0f));
        float mid = ShaderPreviewRenderer.AcesToneMap(0.5f);
        float high = ShaderPreviewRenderer.AcesToneMap(2.0f);
        float veryHigh = ShaderPreviewRenderer.AcesToneMap(8.0f);
        Assert.InRange(mid, 0.58f, 0.65f);
        Assert.True(high > mid && high < 0.95f);
        Assert.True(veryHigh > high && veryHigh <= 1.0f);
    }

    [Fact]
    public void SupportsSceneRendering_RejectsUnbindableInstancingAndProbeVolumeVariants()
    {
        byte[] vs = EngineTestDxbc.BuildTransformVs();
        byte[] ps = EngineTestDxbc.BuildSolidColorPs();

        string[] rejectedKeywords =
        [
            "DOTS_INSTANCING_ON",
            "PROCEDURAL_INSTANCING_ON",
            "STEREO_INSTANCING_ON",
            "STEREO_MULTIVIEW_ON",
            "UNITY_SINGLE_PASS_STEREO"
        ];

        foreach (string kw in rejectedKeywords)
        {
            var pass = new LegacyShaderPreviewPass(
                "URP/Test",
                "ForwardLit",
                "UniversalForward",
                [kw],
                new ShaderPreviewState(),
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), []));
            var scene = CreateUrpScene(pass, renderQueue: 2000);

            Assert.False(ShaderPreviewRenderer.SupportsSceneRendering(scene, out string reason));
            Assert.Contains(kw, reason, StringComparison.Ordinal);

            using var renderer = new ShaderPreviewRenderer.SceneRenderer(new DummyDevice());
            Assert.Throws<NotSupportedException>(() => renderer.AddMaterial(1, scene));
        }

        // Single-instance INSTANCING_ON, PROBE_VOLUMES_L1/L2, and unity_ObjectToWorld[64] are supported in SceneRenderer.
        string[] supportedKeywords =
        [
            "INSTANCING_ON",
            "PROBE_VOLUMES_L1",
            "PROBE_VOLUMES_L2"
        ];
        foreach (string kw in supportedKeywords)
        {
            var pass = new LegacyShaderPreviewPass(
                "URP/SupportedVariant",
                "ForwardLit",
                "UniversalForward",
                [kw],
                new ShaderPreviewState(),
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), []));
            var scene = CreateUrpScene(pass, renderQueue: 2000);

            Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(scene, out string reason), reason);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(new DummyDevice());
            renderer.AddMaterial(1, scene);
            Assert.True(renderer.HasMaterial(1));
        }

        var instancedCb = new ShaderPreviewBuffer("UnityInstancingPerDraw", Slot: 1, Size: 64 * 64,
            [new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 64, Offset: 0)]);
        var arrayPass = new LegacyShaderPreviewPass(
            "URP/InstancedArray",
            "ForwardLit",
            "UniversalForward",
            ["INSTANCING_ON"],
            new ShaderPreviewState(),
            new ShaderPreviewStage(vs, [EngineTestDxbc.StandardVertexBuffers()[0], instancedCb], []),
            new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), []));
        var arrayScene = CreateUrpScene(arrayPass, renderQueue: 2000);
        Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(arrayScene, out string arrayReason), arrayReason);
        using (var renderer = new ShaderPreviewRenderer.SceneRenderer(new DummyDevice()))
        {
            renderer.AddMaterial(1, arrayScene);
            Assert.True(renderer.HasMaterial(1));
        }
    }

    [Fact]
    public void ReversedZ_ComputeScreenPos_LinearEyeDepth_AndSkyBackdrop_LiveD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 test: Direct3D 11 device unavailable.");
            return;
        }

        const float near = 0.1f;
        const float far = 10000f;
        var eyeRh = new NVector3(0f, 0f, 3.5f);
        var viewRh = NMatrix.CreateLookAt(eyeRh, NVector3.Zero, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { FovDegrees = 45f, NearPlane = near, FarPlane = far }.ComputeProjectionMatrix(1f);
        var (view, fwdProj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);

        byte[] solidVs = EngineTestDxbc.BuildTransformVs();
        byte[] solidPs = EngineTestDxbc.BuildSolidColorPs();
        var redScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/Red", "ForwardLit", "UniversalForward", [], new ShaderPreviewState(),
                new ShaderPreviewStage(solidVs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(solidPs, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 2000,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(1.0f, 0.05f, 0.05f, 1.0f) });
        var greenScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/Green", "ForwardLit", "UniversalForward", [], new ShaderPreviewState(),
                new ShaderPreviewStage(solidVs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(solidPs, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 2000,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.05f, 1.0f, 0.05f, 1.0f) });

        // Water shader uses exact Unity ComputeScreenPos (with _ProjectionParams.x) + LinearEyeDepth (with _ZBufferParams),
        // Blend Off, and outputs alpha = 0.0 to exercise reversed-Z, Y-orientation, and unblended alpha promotion together.
        byte[] waterVs = EngineTestDxbc.BuildComputeScreenPosVs();
        byte[] waterPs = EngineTestDxbc.BuildWaterComputeScreenPosAndEyeDepthPs();
        var waterScene = CreateUrpScene(
            new LegacyShaderPreviewPass("Shader Graphs/URPWater", "Universal Forward", "UniversalForward", [],
                new ShaderPreviewState { Blend = false, ZWrite = false, Cull = ShaderPreviewCull.Off },
                new ShaderPreviewStage(waterVs, EngineTestDxbc.ComputeScreenPosVertexBuffers(), []),
                new ShaderPreviewStage(waterPs, EngineTestDxbc.WaterEyeDepthPixelBuffers(), EngineTestDxbc.CameraOpaqueAndDepthBindings())),
            renderQueue: 3000,
            cameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraOpaqueTexture", "_CameraDepthTexture" });

        // Sky-refracting shader: directly outputs _CameraOpaqueTexture sampled via ComputeScreenPos (no opaque geometry).
        byte[] skySamplePs = EngineTestDxbc.BuildDirectOpaqueSamplePs();
        var skyWaterScene = CreateUrpScene(
            new LegacyShaderPreviewPass("Shader Graphs/SkyRefract", "Universal Forward", "UniversalForward", [],
                new ShaderPreviewState { Blend = false, ZWrite = false, Cull = ShaderPreviewCull.Off },
                new ShaderPreviewStage(waterVs, EngineTestDxbc.ComputeScreenPosVertexBuffers(), []),
                new ShaderPreviewStage(skySamplePs, [], [new ShaderPreviewTextureBinding("_CameraOpaqueTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)])),
            renderQueue: 3000,
            cameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraOpaqueTexture" });

        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, redScene);
        renderer.AddMaterial(2, greenScene);
        renderer.AddMaterial(3, waterScene);
        renderer.AddMaterial(4, skyWaterScene);
        renderer.AddMesh(1, quadVerts, quadIndices);

        // Top red quad at z = -1.0 (eye dist = 4.5), bottom green quad at z = -2.0 (eye dist = 5.5),
        // water quad in front at z = +0.5 (eye dist = 3.0) => waterDepth = 1.5m over red, 2.5m over green.
        var frame = renderer.Render(
            [
                new Scene3DShaderDraw(0, 1, 1, NMatrix.CreateScale(1.8f, 0.8f, 1f) * NMatrix.CreateTranslation(0f, 0.9f, -1.0f), 4.5f),
                new Scene3DShaderDraw(1, 2, 1, NMatrix.CreateScale(1.8f, 0.8f, 1f) * NMatrix.CreateTranslation(0f, -0.9f, -2.0f), 5.5f),
                new Scene3DShaderDraw(2, 3, 1, NMatrix.CreateScale(2.5f, 2.5f, 1f) * NMatrix.CreateTranslation(0f, 0f, 0.5f), 3.0f)
            ],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None,
            cameraNear: near, cameraFar: far);

        Assert.NotNull(frame.TransparentRgbaPixels);
        Assert.NotNull(frame.TransparentDepth);

        // Sample top-center pixel (row 36, col 64 -> over RED quad) and bottom-center pixel (row 92, col 64 -> over GREEN quad).
        var topWater = ReadPixel(frame.TransparentRgbaPixels!, 128, 64, 36);
        var botWater = ReadPixel(frame.TransparentRgbaPixels!, 128, 64, 92);
        float topOpaqueDepth = frame.Depth[36 * 128 + 64];
        float botOpaqueDepth = frame.Depth[92 * 128 + 64];
        float topWaterDepth = frame.TransparentDepth![36 * 128 + 64];

        _output.WriteLine($"Top water over RED (1.5m delta): RGBA=({topWater.R},{topWater.G},{topWater.B},{topWater.A}), opaqueDepth={topOpaqueDepth:F5}, waterDepth={topWaterDepth:F5}");
        _output.WriteLine($"Bot water over GREEN (2.5m delta): RGBA=({botWater.R},{botWater.G},{botWater.B},{botWater.A}), opaqueDepth={botOpaqueDepth:F5}");

        // 1. Right-side-up _CameraOpaqueTexture via ComputeScreenPos with _ProjectionParams.x = -1.
        Assert.True(topWater.R > topWater.G + 80, $"Expected top water to sample RED quad (right-side-up), got ({topWater.R},{topWater.G},{topWater.B}).");
        Assert.True(botWater.G > botWater.R + 80, $"Expected bottom water to sample GREEN quad (right-side-up), got ({botWater.R},{botWater.G},{botWater.B}).");

        // 2. True Reversed-Z LinearEyeDepth: 1.5m water depth over red (B ~ 160), 2.5m over green (B ~ 200), NOT 0 foam white-out!
        Assert.InRange(topWater.B, 90, 210);
        Assert.True(botWater.B > topWater.B + 15, $"Expected deeper bottom water (2.5m) to produce higher eye-depth blue than top (1.5m): topB={topWater.B}, botB={botWater.B}.");

        // 3. Blend Off water outputting a=0 is promoted to 255.
        Assert.Equal(255, topWater.A);
        Assert.Equal(255, botWater.A);

        // 4. Readback depths are converted back to standard OpenGL [0..1] ordering (water < red < green < 1.0).
        Assert.True(topWaterDepth > 0f && topWaterDepth < topOpaqueDepth, $"Expected water closer than red opaque: {topWaterDepth} vs {topOpaqueDepth}");
        Assert.True(topOpaqueDepth < botOpaqueDepth && botOpaqueDepth < 1f, $"Expected red closer than green opaque: {topOpaqueDepth} vs {botOpaqueDepth}");

        // 5. Sky-horizon backdrop in _CameraOpaqueTexture when looking over open sky/horizon/ground.
        var skyFrame = renderer.Render(
            [new Scene3DShaderDraw(0, 4, 1, NMatrix.CreateScale(3f, 3f, 1f) * NMatrix.CreateTranslation(0f, 0f, 0.5f), 3.0f)],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None,
            cameraNear: near, cameraFar: far);

        var skyTop = ReadPixel(skyFrame.TransparentRgbaPixels!, 128, 64, 10);
        var skyHorizon = ReadPixel(skyFrame.TransparentRgbaPixels!, 128, 64, 64);
        var skyGround = ReadPixel(skyFrame.TransparentRgbaPixels!, 128, 64, 118);
        _output.WriteLine($"Sky backdrop via _CameraOpaqueTexture: top=({skyTop.R},{skyTop.G},{skyTop.B}), horizon=({skyHorizon.R},{skyHorizon.G},{skyHorizon.B}), ground=({skyGround.R},{skyGround.G},{skyGround.B})");

        Assert.True(skyTop.B > skyTop.R + 25, $"Expected blue sky zenith at top of _CameraOpaqueTexture, got ({skyTop.R},{skyTop.G},{skyTop.B}).");
        int horizonLum = skyHorizon.R + skyHorizon.G + skyHorizon.B;
        int groundLum = skyGround.R + skyGround.G + skyGround.B;
        Assert.True(horizonLum > groundLum + 40, $"Expected brighter horizon ({horizonLum}) than ground ({groundLum}) in sky backdrop.");
    }

    [Fact]
    public void OpaqueSeparateAlphaBlendStaysOpaque_AndUnblendedWaterCoexistsWithAdditiveAndOccludedDepth_LiveD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 test: Direct3D 11 device unavailable.");
            return;
        }

        var (view, fwdProj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);
        byte[] vs = EngineTestDxbc.BuildTransformVs();
        byte[] ps = EngineTestDxbc.BuildSolidColorPs();

        // 1. Opaque URP material with separate-alpha blend (Blend One Zero, Zero One) AND unused _CameraDepthTexture.
        var opaqueSeparateAlphaState = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.Zero,
            SourceAlpha = ShaderPreviewBlend.Zero,
            DestinationAlpha = ShaderPreviewBlend.One
        };
        var opaqueWallScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/OpaqueSeparateAlpha", "ForwardLit", "UniversalForward", [],
                opaqueSeparateAlphaState,
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 2000,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.8f, 0.25f, 0.15f, 1.0f) },
            cameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraDepthTexture" });

        using (var opaqueOnlyRenderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11)))
        {
            opaqueOnlyRenderer.AddMaterial(1, opaqueWallScene);
            opaqueOnlyRenderer.AddMesh(1, quadVerts, quadIndices);
            var opaqueFrame = opaqueOnlyRenderer.Render(
                [new Scene3DShaderDraw(0, 1, 1, NMatrix.Identity, 3.5f)],
                view, fwdProj, eye, 64, 64, 0f, CancellationToken.None);
            Assert.Null(opaqueFrame.TransparentRgbaPixels);
            Assert.Null(opaqueFrame.TransparentDepth);
            Assert.True(opaqueFrame.Depth[32 * 64 + 32] < 1f, "Opaque separate-alpha material must write opaque depth.");
            var center = ReadPixel(opaqueFrame.RgbaPixels, 64, 32, 32);
            Assert.True(center.R > 150, $"Opaque separate-alpha material rendered dark: ({center.R},{center.G},{center.B}).");
        }

        // 2. Same frame with: opaque wall (left), occluded transparent behind wall (left),
        //    Blend Off water with partial alpha=0.25 (center), and additive glow (right).
        var unblendedWaterScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/WaterUnblended", "Universal Forward", "UniversalForward", [],
                new ShaderPreviewState { Blend = false, ZWrite = false, Cull = ShaderPreviewCull.Off },
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 3000,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.1f, 0.55f, 0.85f, 0.25f) });

        var additiveGlowScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/AdditiveGlow", "Universal Forward", "UniversalForward", [],
                new ShaderPreviewState
                {
                    Blend = true,
                    Source = ShaderPreviewBlend.One,
                    Destination = ShaderPreviewBlend.One,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.One,
                    ZWrite = false,
                    Cull = ShaderPreviewCull.Off
                },
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 3001,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.85f, 0.45f, 0.10f, 0.0f) });

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, opaqueWallScene);
        renderer.AddMaterial(2, unblendedWaterScene);
        renderer.AddMaterial(3, additiveGlowScene);
        renderer.AddMesh(1, quadVerts, quadIndices);

        // Screen X in Unity LH: negative X is screen right, positive X is screen left (eyeRh at +Z, mirror flips X).
        var frame = renderer.Render(
            [
                // Opaque wall at screen left (+0.9 LH) in front (z = +0.4)
                new Scene3DShaderDraw(0, 1, 1, NMatrix.CreateScale(0.45f, 0.8f, 1f) * NMatrix.CreateTranslation(0.9f, 0f, 0.4f), 3.1f),
                // Occluded unblended transparent BEHIND the opaque wall (z = -0.8)
                new Scene3DShaderDraw(1, 2, 1, NMatrix.CreateScale(0.35f, 0.6f, 1f) * NMatrix.CreateTranslation(0.9f, 0f, -0.8f), 4.3f),
                // Visible Blend Off water with partial alpha=0.25 at center (x = 0)
                new Scene3DShaderDraw(2, 2, 1, NMatrix.CreateScale(0.35f, 0.6f, 1f) * NMatrix.CreateTranslation(0f, 0f, 0.4f), 3.1f),
                // Additive glow at screen right (-0.9 LH)
                new Scene3DShaderDraw(3, 3, 1, NMatrix.CreateScale(0.40f, 0.6f, 1f) * NMatrix.CreateTranslation(-0.9f, 0f, 0.5f), 3.0f)
            ],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None);

        Assert.NotNull(frame.TransparentRgbaPixels);
        Assert.NotNull(frame.TransparentDepth);

        // Center unblended water (col 64, row 64): partial alpha 0.25 MUST be promoted to 255 even with additive in same frame!
        var waterPx = ReadPixel(frame.TransparentRgbaPixels!, 128, 64, 64);
        _output.WriteLine($"Center unblended water (partial a=0.25 + additive present): RGBA=({waterPx.R},{waterPx.G},{waterPx.B},{waterPx.A})");
        Assert.Equal(255, waterPx.A);
        Assert.True(waterPx.B > 150, $"Expected bright blue water, got ({waterPx.R},{waterPx.G},{waterPx.B}).");

        // Screen right additive glow (col 104, row 64): MUST keep alpha == 0 with bright warm RGB!
        var additivePx = ReadPixel(frame.TransparentRgbaPixels!, 128, 104, 64);
        _output.WriteLine($"Right additive glow: RGBA=({additivePx.R},{additivePx.G},{additivePx.B},{additivePx.A})");
        Assert.Equal(0, additivePx.A);
        Assert.True(additivePx.R > 150, $"Expected bright additive orange-red, got ({additivePx.R},{additivePx.G},{additivePx.B}).");

        // Screen left occluded transparent behind opaque wall (col 24, row 64): TransparentDepth MUST be culled to 1.0!
        float occludedOpaqueDepth = frame.Depth[64 * 128 + 24];
        float occludedTransDepth = frame.TransparentDepth![64 * 128 + 24];
        _output.WriteLine($"Left occluded spot: opaqueDepth={occludedOpaqueDepth:F5}, transparentDepth={occludedTransDepth:F5}");
        Assert.True(occludedOpaqueDepth < 1f, "Opaque wall must cover screen left.");
        Assert.Equal(1f, occludedTransDepth);
    }

    [Fact]
    public void MirroredTransform_FlipsWindingAndSetsWorldTransformParamsSign_LiveD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 test: Direct3D 11 device unavailable.");
            return;
        }

        var (view, fwdProj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        // Shader with Cull Back: outputs RED when unity_WorldTransformParams.w >= 0, GREEN when < 0.
        byte[] vs = EngineTestDxbc.BuildWorldTransformParamsVs();
        byte[] ps = EngineTestDxbc.BuildPassThroughColorPs();
        var pass = new LegacyShaderPreviewPass(
            "URP/MirroredCheck",
            "ForwardLit",
            "UniversalForward",
            [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
            new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
            new ShaderPreviewStage(ps, [], []));
        var scene = CreateUrpScene(pass, renderQueue: 2000);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, scene);
        renderer.AddMesh(1, quadVerts, quadIndices);

        var frame = renderer.Render(
            [
                // Normal positive-scale quad on screen left (+0.75 LH)
                new Scene3DShaderDraw(0, 1, 1, NMatrix.CreateScale(0.45f, 0.45f, 0.45f) * NMatrix.CreateTranslation(0.75f, 0f, 0f), 3.5f),
                // Mirrored negative-X-scale quad on screen right (-0.75 LH)
                new Scene3DShaderDraw(1, 1, 1, NMatrix.CreateScale(-0.45f, 0.45f, 0.45f) * NMatrix.CreateTranslation(-0.75f, 0f, 0f), 3.5f)
            ],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None);

        var normalPx = ReadPixel(frame.RgbaPixels, 128, 32, 64);
        var mirroredPx = ReadPixel(frame.RgbaPixels, 128, 96, 64);
        float normalDepth = frame.Depth[64 * 128 + 32];
        float mirroredDepth = frame.Depth[64 * 128 + 96];

        _output.WriteLine($"Normal det>0 quad: RGBA=({normalPx.R},{normalPx.G},{normalPx.B}), depth={normalDepth:F4}");
        _output.WriteLine($"Mirrored det<0 quad: RGBA=({mirroredPx.R},{mirroredPx.G},{mirroredPx.B}), depth={mirroredDepth:F4}");

        Assert.True(normalDepth < 1f, "Normal quad was unexpectedly culled.");
        Assert.True(mirroredDepth < 1f, "Mirrored det<0 quad was culled inside-out! FrontCounterClockwise flip failed.");
        Assert.True(normalPx.R > 180 && normalPx.G < 30, $"Expected RED for det>0 (unity_WorldTransformParams.w=+1), got ({normalPx.R},{normalPx.G},{normalPx.B}).");
        Assert.True(mirroredPx.G > 180 && mirroredPx.R < 30, $"Expected GREEN for det<0 (unity_WorldTransformParams.w=-1), got ({mirroredPx.R},{mirroredPx.G},{mirroredPx.B}).");
    }

    [Fact]
    public void StencilDepthBuffer_MasksDrawCleanlyUnderReversedZ_LiveD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 test: Direct3D 11 device unavailable.");
            return;
        }

        var (view, fwdProj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);
        byte[] vs = EngineTestDxbc.BuildTransformVs();
        byte[] ps = EngineTestDxbc.BuildSolidColorPs();

        var writeStencilState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZWrite = false,
            ZTest = ShaderPreviewDepth.Always,
            ColorMask = 0,
            Stencil = new ShaderPreviewStencil(
                Reference: 1,
                ReadMask: 255,
                WriteMask: 255,
                Front: new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep),
                Back: new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep))
        };
        var readStencilState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZWrite = true,
            ZTest = ShaderPreviewDepth.LEqual,
            Stencil = new ShaderPreviewStencil(
                Reference: 1,
                ReadMask: 255,
                WriteMask: 0,
                Front: new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep),
                Back: new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep))
        };

        var writerScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/StencilWriter", "Mask", "UniversalForward", [], writeStencilState,
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 2000);
        var readerScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/StencilReader", "Masked", "UniversalForward", [], readStencilState,
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(ps, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 2000,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.1f, 0.9f, 0.95f, 1.0f) });

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, writerScene); // MaterialKey 1 sorts before MaterialKey 2 in opaque pass.
        renderer.AddMaterial(2, readerScene);
        renderer.AddMesh(1, quadVerts, quadIndices);

        var frame = renderer.Render(
            [
                new Scene3DShaderDraw(0, 1, 1, NMatrix.CreateScale(0.35f, 0.35f, 1f), 3.5f),
                new Scene3DShaderDraw(1, 2, 1, NMatrix.CreateScale(1.8f, 1.8f, 1f), 3.5f)
            ],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None);

        var center = ReadPixel(frame.RgbaPixels, 128, 64, 64);
        float centerDepth = frame.Depth[64 * 128 + 64];
        float cornerDepth = frame.Depth[10 * 128 + 10];
        _output.WriteLine($"Stencil masked center: RGBA=({center.R},{center.G},{center.B}), centerDepth={centerDepth:F4}, cornerDepth={cornerDepth:F4}");

        Assert.True(centerDepth < 1f && center.G > 160 && center.B > 160,
            $"Expected bright cyan inside stencil mask, got RGBA=({center.R},{center.G},{center.B}), depth={centerDepth}.");
        Assert.Equal(1f, cornerDepth);
    }

    [Fact]
    public void DynamicSceneLighting_HemisphereSH_HdrAces_AndMixedBuiltInGammaGuard_LiveD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 test: Direct3D 11 device unavailable.");
            return;
        }

        var (view, fwdProj, eye) = CreateFrontCamera();
        var (sphereVerts, sphereIndices) = CreateLitSphereMesh();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        byte[] vs = EngineTestDxbc.BuildTransformVs();
        byte[] litPs = EngineTestDxbc.BuildDynamicLightAndShPs();
        var litScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/DynamicLit", "ForwardLit", "UniversalForward", [], new ShaderPreviewState(),
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(litPs, EngineTestDxbc.DynamicLightPixelBuffers(), [])),
            renderQueue: 2000);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, litScene);
        renderer.AddMesh(1, sphereVerts, sphereIndices);

        // Lighting A: Warm RED key light from RH +X (screen right) -> must mirror to LH -X so screen RIGHT is bright red!
        var redRightLight = new Scene3DEffectiveLighting(
            KeyLightDirection: NVector3.UnitX,
            KeyLightColor: new NVector3(2.5f, 0.35f, 0.15f),
            FillLightDirection: -NVector3.UnitX,
            FillLightColor: NVector3.Zero,
            AmbientColor: new NVector3(0.05f, 0.05f, 0.05f),
            UsingSceneLights: true,
            SummaryText: "Red Right");

        var frameA = renderer.Render(
            [new Scene3DShaderDraw(0, 1, 1, NMatrix.Identity, 3.5f)],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None,
            sceneLighting: redRightLight);

        var leftSideA = ReadPixel(frameA.RgbaPixels, 128, 42, 64);
        var rightSideA = ReadPixel(frameA.RgbaPixels, 128, 86, 64);
        _output.WriteLine($"Lighting A (RH +X red): left=({leftSideA.R},{leftSideA.G},{leftSideA.B}), right=({rightSideA.R},{rightSideA.G},{rightSideA.B})");
        Assert.True(rightSideA.R > leftSideA.R + 80, $"Expected screen right brighter red than left under RH +X key light.");
        Assert.True(rightSideA.R > rightSideA.G + 40 && rightSideA.G > rightSideA.B,
            $"ACES tonemapping should preserve HDR warm hue R > G > B without flat-clipping: ({rightSideA.R},{rightSideA.G},{rightSideA.B}).");

        // Lighting B: Cool BLUE key light from RH -X (screen left) -> screen LEFT must now be bright blue!
        var blueLeftLight = new Scene3DEffectiveLighting(
            KeyLightDirection: -NVector3.UnitX,
            KeyLightColor: new NVector3(0.15f, 0.55f, 2.2f),
            FillLightDirection: NVector3.UnitX,
            FillLightColor: NVector3.Zero,
            AmbientColor: new NVector3(0.05f, 0.05f, 0.05f),
            UsingSceneLights: true,
            SummaryText: "Blue Left");

        var frameB = renderer.Render(
            [new Scene3DShaderDraw(0, 1, 1, NMatrix.Identity, 3.5f)],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None,
            sceneLighting: blueLeftLight);

        var leftSideB = ReadPixel(frameB.RgbaPixels, 128, 42, 64);
        var rightSideB = ReadPixel(frameB.RgbaPixels, 128, 86, 64);
        _output.WriteLine($"Lighting B (RH -X blue): left=({leftSideB.R},{leftSideB.G},{leftSideB.B}), right=({rightSideB.R},{rightSideB.G},{rightSideB.B})");
        Assert.True(leftSideB.B > rightSideB.B + 80, $"Expected screen left brighter blue than right under RH -X key light.");

        // Lighting C: Hemisphere L1 SH only (key=0, fill=0, ambient=0.45) -> top of sphere must be brighter & bluer than bottom!
        var shOnlyLight = new Scene3DEffectiveLighting(
            KeyLightDirection: NVector3.UnitY,
            KeyLightColor: NVector3.Zero,
            FillLightDirection: -NVector3.UnitY,
            FillLightColor: NVector3.Zero,
            AmbientColor: new NVector3(0.45f, 0.45f, 0.45f),
            UsingSceneLights: true,
            SummaryText: "SH Only");

        var frameC = renderer.Render(
            [new Scene3DShaderDraw(0, 1, 1, NMatrix.Identity, 3.5f)],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None,
            sceneLighting: shOnlyLight);

        var topSh = ReadPixel(frameC.RgbaPixels, 128, 64, 38);
        var botSh = ReadPixel(frameC.RgbaPixels, 128, 64, 90);
        _output.WriteLine($"Lighting C (Hemisphere L1 SH): top=({topSh.R},{topSh.G},{topSh.B}), bot=({botSh.R},{botSh.G},{botSh.B})");
        Assert.True(topSh.B > botSh.B + 30, $"Expected hemisphere L1 SH sky top brighter/bluer than ground bottom: top={topSh.B}, bot={botSh.B}.");

        // Mixed Built-in (UNITY_COLORSPACE_GAMMA) + URP Linear in the same frame: Built-in must NOT get double-gamma'd!
        byte[] solidPs = EngineTestDxbc.BuildSolidColorPs();
        var builtInScene = new ShaderPreviewScene(
            "Legacy/Unlit",
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(
                new LegacyShaderPreviewPass("Legacy/Unlit", "FORWARD", "ForwardBase", [], new ShaderPreviewState(),
                    new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                    new ShaderPreviewStage(solidPs, EngineTestDxbc.SolidColorPixelBuffers(), [])),
                new ShaderPreviewLight(NVector3.UnitY, NVector3.One))],
            new NVector3(0.05f, 0.05f, 0.05f),
            [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.5f, 0.5f, 0.5f, 1.0f) },
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = false,
            PipelineKind = RenderPipelineKind.BuiltIn,
            RenderQueue = 2000
        };

        var urpHalfScene = CreateUrpScene(
            new LegacyShaderPreviewPass("URP/UnlitHalf", "ForwardLit", "UniversalForward", [], new ShaderPreviewState(),
                new ShaderPreviewStage(vs, EngineTestDxbc.StandardVertexBuffers(), []),
                new ShaderPreviewStage(solidPs, EngineTestDxbc.SolidColorPixelBuffers(), [])),
            renderQueue: 2000,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.5f, 0.5f, 0.5f, 1.0f) });

        using var mixedRenderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        mixedRenderer.AddMaterial(1, builtInScene);
        mixedRenderer.AddMaterial(2, urpHalfScene);
        mixedRenderer.AddMesh(1, quadVerts, quadIndices);

        var mixedFrame = mixedRenderer.Render(
            [
                // Left: Built-in gamma 0.5 -> must stay ~128 (NOT double-gamma ~187!)
                new Scene3DShaderDraw(0, 1, 1, NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(0.75f, 0f, 0f), 3.5f),
                // Right: URP linear 0.5 -> ACES + sRGB ~ 184
                new Scene3DShaderDraw(1, 2, 1, NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-0.75f, 0f, 0f), 3.5f)
            ],
            view, fwdProj, eye, 128, 128, 0f, CancellationToken.None);

        var builtInPx = ReadPixel(mixedFrame.RgbaPixels, 128, 32, 64);
        var urpPx = ReadPixel(mixedFrame.RgbaPixels, 128, 96, 64);
        _output.WriteLine($"Mixed Built-in 0.5 vs URP 0.5: BuiltIn=({builtInPx.R},{builtInPx.G},{builtInPx.B}), URP=({urpPx.R},{urpPx.G},{urpPx.B})");

        Assert.InRange(builtInPx.R, 122, 134);
        Assert.InRange(urpPx.R, 198, 214);
    }

    [Fact]
    public void UrpCameraPosition_SelectsTheMatchingLightsAndBlendsLocalExposure()
    {
        var west = new NVector3(-10, 0, 0);
        var east = new NVector3(10, 0, 0);
        var box = new Scene3DVolumeCollider(east, System.Numerics.Quaternion.Identity, NVector3.One, 0f);
        var environment = new Scene3DEnvironmentInfo
        {
            GroupSelectors = [new(west, [west, east])],
            CameraVolumes = new(false, new(uint.MaxValue, null),
                [new(1f, 0f, null, 1f, null, null, null) { Groups = [new(0, 0)] },
                 new(1f, 2f, [box], 2f, null, null, null) { Layer = 1, Groups = [new(0, 1)] }])
        };
        var westLight = new Scene3DLightInfo("West", LightType.Directional, NVector3.UnitY, NVector3.One,
            3f, 0f, true) { Groups = [new(0, 0)] };
        var eastLight = westLight with { Name = "East", Intensity = 0.4f, Groups = [new(0, 1)] };
        foreach (var (position, expected, exposure) in new[] {
            (west, westLight, 1f), (east, eastLight, 2f),
            (east + 1.5f * NVector3.UnitX, eastLight, 1.875f),
            (east + 2f * NVector3.UnitX, eastLight, 1.5f),
            (east + 2.5f * NVector3.UnitX, eastLight, 0.875f),
            (east + 4f * NVector3.UnitX, eastLight, 0f) })
        {
            var eyeRh = new NVector3(-position.X, position.Y, position.Z);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([westLight, eastLight], true, environment, eyeRh);
            Assert.Same(expected, lighting.MainLightInfo);
            Assert.Empty(lighting.AdditionalLights);
            Assert.Equal(exposure, environment.EvaluateCameraColor(position)!.Value.PostExposure);
        }
        var camera = new Scene3DCameraInfo(new("scene", 1), "Base", east, NVector3.UnitZ, NVector3.UnitY,
            0.3f, 1000f, 60f, null, uint.MaxValue, true, false, false, null, new(1u << 1, null));
        Assert.Equal(2f, environment.EvaluateCameraColor(east, camera)!.Value.PostExposure);
        Assert.Equal(0f, environment.EvaluateCameraColor(east, camera with { Grading = new(1, null) })!.Value.PostExposure);
        Assert.Equal(0f, environment.EvaluateCameraColor(east, camera with { Grading = new(1u << 1, west) })!.Value.PostExposure);
        Assert.Equal(0f, environment.EvaluateCameraColor(east, camera with { Grading = null })!.Value.PostExposure);
    }

    [Fact]
    public void CameraColor_UsesTheVolumeGradingOrderAndResetsBetweenPreviews()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, projection, eye) = CreateFrontCamera();
        var (vertices, indices) = CreateFrontQuadMesh(1f);
        var pass = new LegacyShaderPreviewPass("URP/Unlit", "Forward", "UniversalForward", [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(EngineTestDxbc.BuildTransformVs(), EngineTestDxbc.StandardVertexBuffers(), []),
            new ShaderPreviewStage(EngineTestDxbc.BuildSolidColorPs(), EngineTestDxbc.SolidColorPixelBuffers(), []));
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, CreateUrpScene(pass, 2000, new() { ["_BaseColor"] = new(0.125f, 0.5f, 2f, 1f) }));
        renderer.AddMesh(1, vertices, indices);

        var isolated = Render(null);
        var ldr = new Scene3DCameraColor(1f, 50f, -50f, Scene3DTonemapping.Neutral, false);
        AssertColor(Render(ldr), 204, 255, 255);
        AssertColor(Render(ldr with { HdrGrading = true }), 226, 242, 255);
        AssertColor(Render(default(Scene3DCameraColor)), 99, 188, 255);
        Assert.Equal(isolated, Render(null));

        (byte R, byte G, byte B, byte A) Render(Scene3DCameraColor? color)
        {
            var environment = color is { } grade ? new Scene3DEnvironmentInfo
            {
                CameraVolumes = new(grade.HdrGrading, new(uint.MaxValue, null),
                    [new(1f, 0f, null, grade.PostExposure, grade.Contrast, grade.Saturation, grade.Tonemapping)])
            } : null;
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(null, false, environment);
            var frame = renderer.Render([new(0, 1, 1, NMatrix.Identity, 3.5f)], view, projection,
                eye, 32, 32, 0, default, Scene3DShaderRenderOptions.UnifiedDefault, lighting);
            return ReadPixel(frame.RgbaPixels, 32, 16, 16);
        }

        static void AssertColor((byte R, byte G, byte B, byte A) pixel, int r, int g, int b)
        {
            Assert.InRange((int)pixel.R, r - 1, r + 1);
            Assert.InRange((int)pixel.G, g - 1, g + 1);
            Assert.InRange((int)pixel.B, b - 1, b + 1);
            Assert.Equal((byte)255, pixel.A);
        }
    }

    private static ShaderPreviewScene CreateUrpScene(
        LegacyShaderPreviewPass pass,
        int renderQueue,
        Dictionary<string, NVector4>? values = null,
        HashSet<string>? cameraTextures = null) => new(
            pass.ShaderName,
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(pass, new ShaderPreviewLight(NVector3.Normalize(new NVector3(-0.45f, 0.7f, 0.65f)), new NVector3(0.82f)))],
            new NVector3(0.05f, 0.05f, 0.06f),
            [new ShaderPreviewLight(NVector3.Normalize(new NVector3(-0.45f, 0.7f, 0.65f)), new NVector3(0.82f))],
            values ?? new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            cameraTextures ?? new HashSet<string>(StringComparer.Ordinal))
    {
        UniversalPipeline = true,
        PipelineKind = RenderPipelineKind.Urp,
        PipelineProvider = UrpRenderPipelineProvider.Instance,
        RenderQueue = renderQueue
    };

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int o = (y * width + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
    }

    private static (NMatrix View, NMatrix Projection, NVector3 Eye) CreateFrontCamera()
    {
        var eyeRh = new NVector3(0f, 0f, 3.5f);
        var viewRh = NMatrix.CreateLookAt(eyeRh, NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 100f);
        return ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateFrontQuadMesh(float halfExtent)
    {
        var vertices = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(-halfExtent, halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX)
        };
        // Unity LH front-facing winding (projects CCW in D3D11 after X-mirror so FrontCounterClockwise=1 keeps front faces).
        uint[] indices = [0, 2, 1, 0, 3, 2];
        return (vertices, indices);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateLitSphereMesh(int stacks = 24, int slices = 24)
    {
        var (positions, uvs, triangles) = MaterialPreviewGeometry.CreateSphere(stacks, slices);
        var vertices = new ShaderPreviewRenderer.Vertex[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            float phi = uvs[i].X * MathF.Tau;
            vertices[i] = new ShaderPreviewRenderer.Vertex(
                new NVector4(positions[i], 1f),
                new NVector4(positions[i], 0f),
                new NVector4(-MathF.Sin(phi), 0f, MathF.Cos(phi), 1f),
                NVector4.One,
                new NVector4(uvs[i], 0f, 0f),
                BlendWeights: NVector4.UnitX);
        }

        var indices = new uint[triangles.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            indices[i] = (uint)triangles[i];
            indices[i + 1] = (uint)triangles[i + 2];
            indices[i + 2] = (uint)triangles[i + 1];
        }
        return (vertices, indices);
    }

    private sealed class DummyDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        public string BackendName => "Dummy";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);
        public IDisposable EnterContextScope() => NoOpScope.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
            new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
        public void Dispose() { }
        private sealed class NoOpScope : IDisposable { public static readonly NoOpScope Instance = new(); public void Dispose() { } }
    }

    private static class EngineTestDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);
        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        public static ShaderPreviewBuffer[] StandardVertexBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 64,
                [new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)]),
            new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 80,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0),
                new ShaderPreviewParameter("unity_WorldTransformParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64)
            ])
        ];

        public static ShaderPreviewBuffer[] ComputeScreenPosVertexBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 80,
            [
                new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0),
                new ShaderPreviewParameter("_ProjectionParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64)
            ]),
            new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 64,
                [new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)])
        ];

        public static ShaderPreviewBuffer[] SolidColorPixelBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16,
                [new ShaderPreviewParameter("_BaseColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)])
        ];

        public static ShaderPreviewBuffer[] WaterEyeDepthPixelBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 16,
                [new ShaderPreviewParameter("_ZBufferParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)])
        ];

        public static ShaderPreviewTextureBinding[] CameraOpaqueAndDepthBindings() =>
        [
            new ShaderPreviewTextureBinding("_CameraOpaqueTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_CameraDepthTexture", Slot: 1, SamplerSlot: 1, ShaderPreviewTextureDimension.Texture2D)
        ];

        public static ShaderPreviewBuffer[] DynamicLightPixelBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerFrame", Slot: 0, Size: 80,
            [
                new ShaderPreviewParameter("_MainLightPosition", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),
                new ShaderPreviewParameter("_MainLightColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16),
                new ShaderPreviewParameter("unity_SHAr", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 32),
                new ShaderPreviewParameter("unity_SHAg", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 48),
                new ShaderPreviewParameter("unity_SHAb", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64)
            ])
        ];

        public static byte[] BuildTransformVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 4)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 5)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitMatrixTransform(body, 0, 1, 0, 1);
            EmitMatrixTransformFromTemp(body, 1, 0, 0, 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildSolidColorPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// VS implementing exact Unity ComputeScreenPos(clipPos) with _ProjectionParams.x (cb0[4].x).
        /// Outputs SV_Position in o0 and screenPos in o1 (TEXCOORD0).
        /// </summary>
        public static byte[] BuildComputeScreenPosVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 5)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 4)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            EmitMatrixTransform(body, 0, 1, 0, 1);
            EmitMatrixTransformFromTemp(body, 1, 0, 0, 0); // r0 = clipPos
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);

            // r2 = r0 * 0.5
            uint halfF = FloatBits(0.5f);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpImm4(halfF, halfF, halfF, halfF)]);
            // o1.x = r2.x + r2.w
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Output, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 2, 0), OpSrcSelect(DxbcOperandType.Temp, 2, 3)]);
            // o1.y = r2.y * _ProjectionParams.x + r2.w
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Output, 1, 0x2), OpSrcSelect(DxbcOperandType.Temp, 2, 1), OpCbSrcSelect(0, 4, 0), OpSrcSelect(DxbcOperandType.Temp, 2, 3)]);
            // o1.zw = clipPos.zw
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xC), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// PS sampling _CameraOpaqueTexture (t0/s0) and _CameraDepthTexture (t1/s1) at screenPos.xy / screenPos.w,
        /// computing exact Unity LinearEyeDepth(rawDepth, _ZBufferParams) - screenPos.w, and outputting
        /// (opaque.r, opaque.g, saturate(waterDepth / 4.0), 0.0).
        /// </summary>
        public static byte[] BuildWaterComputeScreenPosAndEyeDepthPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 1)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [4u]);

            // r0.xy = v1.xy / v1.ww
            EmitInst(body, DxbcOpcode.Div, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 1), OpSrcSelect(DxbcOperandType.Input, 1, 3)]);
            // r1 = sample(_CameraOpaqueTexture, r0.xy)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            // r2 = sample(_CameraDepthTexture, r0.xy)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1)]);
            // r3.x = _ZBufferParams.z * r2.x + _ZBufferParams.w
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpCbSrcSelect(0, 0, 2), OpSrcSelect(DxbcOperandType.Temp, 2, 0), OpCbSrcSelect(0, 0, 3)]);
            // r3.x = 1.0 / r3.x (sceneEyeDepth)
            EmitInst(body, DxbcOpcode.Div, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpImm1(FloatBits(1f)), OpSrcSelect(DxbcOperandType.Temp, 3, 0)]);
            // r3.y = -v1.w; r3.x = r3.x + r3.y (waterDepth = sceneEyeDepth - surfaceEyeDepth)
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 3, 0x2), OpSrcSelect(DxbcOperandType.Input, 1, 3), OpImm1(FloatBits(-1f))]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrcSelect(DxbcOperandType.Temp, 3, 0), OpSrcSelect(DxbcOperandType.Temp, 3, 1)]);
            // r3.x = saturate(r3.x * 0.25)
            EmitInst(body, DxbcOpcode.Mul, 4u /* sat bit 2 of controls -> bit 13 */, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrcSelect(DxbcOperandType.Temp, 3, 0), OpImm1(FloatBits(0.25f))]);
            // o0.xy = opaque.xy, o0.z = r3.x, o0.w = 0.0
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x3), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x4), OpSrcSelect(DxbcOperandType.Temp, 3, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildDirectOpaqueSamplePs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.Div, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 1), OpSrcSelect(DxbcOperandType.Input, 1, 3)]);
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// VS outputting RED (1, 0, 0.15, 1) when unity_WorldTransformParams.w >= 0,
        /// and GREEN (0, 1, 0.15, 1) when unity_WorldTransformParams.w < 0.
        /// </summary>
        public static byte[] BuildWorldTransformParamsVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("COLOR", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 4)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 5)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            EmitMatrixTransform(body, 0, 1, 0, 1);
            EmitMatrixTransformFromTemp(body, 1, 0, 0, 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);

            // r2.x = (cb1[4].w >= 0.0)
            EmitInst(body, DxbcOpcode.Ge, 0, [OpReg(DxbcOperandType.Temp, 2, 0x1), OpCbSrcSelect(1, 4, 3), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.MovC, 0, [
                OpReg(DxbcOperandType.Output, 1, 0xF),
                OpSrcSelect(DxbcOperandType.Temp, 2, 0),
                OpImm4(FloatBits(1f), FloatBits(0f), FloatBits(0.15f), FloatBits(1f)),
                OpImm4(FloatBits(0f), FloatBits(1f), FloatBits(0.15f), FloatBits(1f))
            ]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildPassThroughColorPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("COLOR", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// PS evaluating max(dot(N, _MainLightPosition.xyz), 0) * _MainLightColor.rgb + dot(unity_SHAr/g/b, float4(N, 1)).
        /// </summary>
        public static byte[] BuildDynamicLightAndShPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 5)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            // r0.xyz = normalize(v1.xyz), r0.w = 1.0
            EmitInst(body, DxbcOpcode.Dp3, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Rsq, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0x7), OpSrc(DxbcOperandType.Input, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0x8), OpImm1(FloatBits(1f))]);

            // r1.x = max(dp3(r0.xyz, cb0[0].xyz), 0.0)
            EmitInst(body, DxbcOpcode.Dp3, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrc(DxbcOperandType.Temp, 0), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Max, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(FloatBits(0f))]);

            // r2.x = dp4(cb0[2], r0), r2.y = dp4(cb0[3], r0), r2.z = dp4(cb0[4], r0) (SH L0+L1)
            EmitInst(body, DxbcOpcode.Dp4, 0, [OpReg(DxbcOperandType.Temp, 2, 0x1), OpCbSrc(0, 2), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Dp4, 0, [OpReg(DxbcOperandType.Temp, 2, 0x2), OpCbSrc(0, 3), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Dp4, 0, [OpReg(DxbcOperandType.Temp, 2, 0x4), OpCbSrc(0, 4), OpSrc(DxbcOperandType.Temp, 0)]);

            // o0.xyz = mad(r1.xxx, cb0[1].xyz, r2.xyz); o0.w = 1.0
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpCbSrc(0, 1), OpSrc(DxbcOperandType.Temp, 2)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        private static void EmitMatrixTransform(List<uint> body, uint srcInputReg, uint cbSlot, uint cbBaseVec, uint dstTempReg)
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
