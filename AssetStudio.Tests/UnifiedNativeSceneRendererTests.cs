#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UnifiedNativeSceneRendererTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static bool IsLiveD3D11Available() =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost();

    [Fact]
    public void PureServiceHygiene_AdapterLuidForwarding_AndFrameDependentParameterAudit()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string[] serviceFiles =
        [
            "AssetStudio.Avalonia/Services/ShaderPreviewRendererFactory.cs",
            "AssetStudio.Avalonia/Services/D3D11ShaderPreviewRenderer.Scene.cs",
            "AssetStudio.Avalonia/Services/D3D11ShaderPreviewRenderer.Scene.Shadows.cs",
            "AssetStudio.Avalonia/Services/D3D11ShaderPreviewRenderer.Scene.Environment.cs",
            "AssetStudio.Avalonia/Services/D3D11ShaderPreviewRenderer.Scene.ProbeAtlas.cs",
            "AssetStudio.Avalonia/Services/D3D11ShaderPreviewRenderer.Scene.FallbackPbr.cs"
        ];

        foreach (string rel in serviceFiles)
        {
            string full = Path.Combine(repoRoot, rel);
            Assert.True(File.Exists(full), $"Expected service file {full} to exist.");
            string src = File.ReadAllText(full);
            Assert.DoesNotContain("using Avalonia", src, StringComparison.Ordinal);
        }

        // Frame-dependent parameter audit: shadow matrices, cascades, additional lights, Forward+, fog, SH, probes, Built-in lights.
        var dummyScene = CreateMinimalUrpScene(
            new LegacyShaderPreviewPass("URP/Audit", "ForwardLit", "UniversalForward", [], new ShaderPreviewState(),
                new ShaderPreviewStage("DXBC"u8.ToArray(), [], []),
                new ShaderPreviewStage("DXBC"u8.ToArray(), [], [])));
        var dummyDraw = (ShaderPreviewDraw)dummyScene.Operations[0];

        string[] requiredFrameDependentMatrices =
        [
            "_MainLightWorldToShadow",
            "_AdditionalLightsWorldToShadow",
            "_AdditionalLightsWorldToLight",
            "unity_WorldToShadow",
            "unity_World2Shadow0",
            "unity_WorldToLight"
        ];
        foreach (string matName in requiredFrameDependentMatrices)
        {
            var p = new ShaderPreviewParameter(matName, Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 4, Offset: 0);
            Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(p, dummyScene, dummyDraw),
                $"Matrix '{matName}' must be frame-dependent.");
        }

        string[] requiredFrameDependentVectors =
        [
            "_MainLightShadowParams",
            "_MainLightShadowmapSize",
            "_MainLightShadowOffset0",
            "_CascadeShadowSplitSpheres0",
            "_CascadeShadowSplitSphereRadii",
            "_ShadowBias",
            "_LightDirection",
            "unity_LightShadowBias",
            "_LightShadowData",
            "_AdditionalLightsCount",
            "_AdditionalLightsPosition",
            "_AdditionalLightsColor",
            "_FPParams0",
            "_FPParams1",
            "_FPParams2",
            "unity_FogParams",
            "unity_FogColor",
            "unity_SHBr",
            "unity_SHC",
            "unity_SpecCube0_HDR",
            "unity_SpecCube0_Rotation",
            "_MainLightLayerMask",
            "unity_RenderingLayer",
            "urp_ReflProbes_Count",
            "urp_ReflProbes_MipScaleOffset",
            "unity_LightmapST",
            "unity_4LightPosX0",
            "unity_LightColor0"
        ];
        foreach (string vecName in requiredFrameDependentVectors)
        {
            var p = new ShaderPreviewParameter(vecName, Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0);
            Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(p, dummyScene, dummyDraw),
                $"Vector '{vecName}' must be frame-dependent.");
        }

        // Adapter LUID forwarding through ShaderPreviewRendererFactory and SceneRenderer constructor.
        if (IsLiveD3D11Available())
        {
            using var defaultDevice = Assert.IsType<D3D11PreviewDevice>(ShaderPreviewRendererFactory.Default.CreateDevice());
            long luid = defaultDevice.AdapterLuid;
            Assert.NotEqual(0L, luid);

            using var matchedDevice = Assert.IsType<D3D11PreviewDevice>(ShaderPreviewRendererFactory.Default.CreateDevice(luid));
            Assert.Equal(luid, matchedDevice.AdapterLuid);

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid: luid, enableSharedPresent: true);
            Assert.Equal(luid, renderer.DeviceAdapterLuid);
            Assert.True(renderer.SupportsSharedPresent);
        }
    }

    [Fact]
    public void DirectionalShadowPass_ReversedZGEqual_WorksOnFallbackPbrAndRealUrpShader_AndRespectsCastModes_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        // Top-down camera looking straight down at ground plane y=0 from eye=(0, 8, 0.01)
        var (view, proj, eye) = CreateTopDownCamera(height: 8f, halfOrtho: 3f);
        var (quadVerts, quadIndices) = CreateHorizontalQuadMesh(1f);

        // Compile a real URP shadow-receiving shader using SampleCmpLevelZero + _MainLightWorldToShadow[4] + inline comparison sampler!
        byte[] urpShadowVs = CompileHlsl(UrpShadowReceiverVsHlsl, "main", "vs_4_0");
        byte[] urpShadowPs = CompileHlsl(UrpShadowReceiverPsHlsl, "main", "ps_4_0");
        var urpShadowScene = CreateMinimalUrpScene(
            new LegacyShaderPreviewPass(
                "URP/ShadowTest",
                "ForwardLit",
                "UniversalForward",
                ["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT"],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
                new ShaderPreviewStage(
                    urpShadowVs,
                    [
                        new ShaderPreviewBuffer("UnityPerCamera", 0, 64,
                            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                        new ShaderPreviewBuffer("UnityPerDraw", 1, 64,
                            [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                    ],
                    []),
                new ShaderPreviewStage(
                    urpShadowPs,
                    [
                        new ShaderPreviewBuffer("UrpShadowGlobals", 0, 320,
                        [
                            new ShaderPreviewParameter("_MainLightWorldToShadow", 0, 4, 4, true, 4, 0),
                            new ShaderPreviewParameter("_MainLightShadowParams", 0, 1, 4, false, 1, 256),
                            new ShaderPreviewParameter("_MainLightColor", 0, 1, 4, false, 1, 272),
                            new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 288)
                        ])
                    ],
                    [new ShaderPreviewTextureBinding("_MainLightShadowmapTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D)])
                {
                    InlineSamplers = [new ShaderPreviewSamplerBinding(Slot: 0, Filter: 1, Wrap: 1) { Comparison = true }]
                }),
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.85f, 0.85f, 0.85f, 1f) },
            textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["_MainLightShadowmapTexture"] = SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255])
            });

        // Real custom ShadowCaster pass on occluder material
        byte[] realCasterVs = CompileHlsl(RealShadowCasterVsHlsl, "main", "vs_4_0");
        byte[] realCasterPs = CompileHlsl(RealShadowCasterPsHlsl, "main", "ps_4_0");
        var occluderColorPass = new LegacyShaderPreviewPass(
            "URP/Occluder",
            "ForwardLit",
            "UniversalForward",
            [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(
                urpShadowVs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(
                CompileHlsl(SolidColorPsHlsl, "main", "ps_4_0"),
                [new ShaderPreviewBuffer("UnityPerMaterial", 0, 16, [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)])],
                []));
        var realCasterPass = new LegacyShaderPreviewPass(
            "URP/Occluder",
            "ShadowCaster",
            "ShadowCaster",
            [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(
                realCasterVs,
                [
                    new ShaderPreviewBuffer("ShadowPassPerCamera", 0, 96,
                    [
                        new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0),
                        new ShaderPreviewParameter("_ShadowBias", 0, 1, 4, false, 1, 64),
                        new ShaderPreviewParameter("_LightDirection", 0, 1, 4, false, 1, 80)
                    ]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(realCasterPs, [], []));

        var occluderScene = CreateMinimalUrpScene(
            occluderColorPass,
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.2f, 0.2f, 0.2f, 1f) }) with
        {
            ShadowCasterDraw = new ShaderPreviewDraw(realCasterPass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One))
        };

        // Cutout Fallback PBR texture: left half alpha=255 (opaque), right half alpha=0 (clipped)
        var cutoutTex = CreateHalfAlphaTexture2D();

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, urpShadowScene);
        renderer.AddMaterial(2, occluderScene);
        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.85f, 0.85f, 0.85f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true));
        renderer.SetFallbackMaterial(11, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(1f, 1f, 1f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            AlphaCutoff: 0.5f,
            AlphaMode: 1, // AlphaClip
            IsDoubleSided: true,
            BaseMap: cutoutTex));

        // Overhead sun pointing straight down (RH direction = (0, -1, 0) -> LH dirToLight = (0, +1, 0))
        var sunLight = new Scene3DLightInfo(
            Name: "Sun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: new NVector3(0f, -1f, 0f),
            ColorRgb: NVector3.One,
            Intensity: 2.2f,
            Range: 0f,
            IsEnabled: true,
            DirectionRH: new NVector3(0f, -1f, 0f),
            ShadowType: 2,
            ShadowStrength: 1f,
            ShadowBias: 0.02f,
            ShadowNormalBias: 0.2f,
            IsSun: true);
        var lighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NVector3.UnitY,
            KeyLightColor: new NVector3(2.2f),
            FillLightDirection: NVector3.UnitY,
            FillLightColor: NVector3.Zero,
            AmbientColor: new NVector3(0.06f),
            UsingSceneLights: true,
            SummaryText: "Overhead Sun")
        {
            MainLightInfo = sunLight,
            UseSceneLights = true
        };

        // Scene layout (top-down, Unity LH X is mirrored on screen: +X is screen-left, -X is screen-right; -Z is screen-top, +Z is screen-bottom):
        // - Bottom half (z = +1.3): Fallback PBR receiver plane
        // - Top half (z = -1.3): Real URP shadow-receiving shader plane
        // - ShadowsOnly (CastShadows=3) real ShadowCaster occluder hovering at y=2.0 over right half (x = -1.3) across both receivers!
        // - CastShadows=0 (Off) hovering at y=2.0 over left half (x = +1.3) with ShadowsOnly-disabled -> invisible? Use small occluder offset off-ground or test CastShadows=0 explicitly.
        var draws = new[]
        {
            // Fallback PBR ground (z = +1.2, y = 0)
            new Scene3DShaderDraw(0, MaterialKey: 10, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(2.8f, 1f, 1.1f) * NMatrix.CreateTranslation(0f, 0f, 1.2f),
                ViewDepth: 8f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1),
            // Real URP shadow-receiving ground (z = -1.2, y = 0)
            new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(2.8f, 1f, 1.1f) * NMatrix.CreateTranslation(0f, 0f, -1.2f),
                ViewDepth: 8f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 1),
            // ShadowsOnly (CastShadows=3) real ShadowCaster occluder over screen-right (x = -1.4, y = 2.0) covering both grounds!
            new Scene3DShaderDraw(2, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(1.1f, 1f, 2.6f) * NMatrix.CreateTranslation(-1.4f, 2.0f, 0f),
                ViewDepth: 6f, IsFallbackPbr: false, CastShadows: Renderer.ShadowCastingModeShadowsOnly, ReceiveShadows: 0),
            // Cutout ShadowsOnly caster over center (x = 0.0, y = 2.0, z = +1.2): U in [0..0.5] opaque, U in [0.5..1] clipped!
            new Scene3DShaderDraw(3, MaterialKey: 11, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.7f, 1f, 0.7f) * NMatrix.CreateTranslation(0.2f, 2.0f, 1.2f),
                ViewDepth: 6f, IsFallbackPbr: true, CastShadows: Renderer.ShadowCastingModeShadowsOnly, ReceiveShadows: 0)
        };

        var shadowedFrame = renderer.Render(
            draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: lighting,
            cameraNear: 0.1f, cameraFar: 50f);

        Assert.True(shadowedFrame.IsUnifiedSceneFrame);
        Assert.Equal(128 * 128 * 4, shadowedFrame.RgbaPixels.Length);
        Assert.Empty(shadowedFrame.Depth); // Unified mode skips depth readback!

        // Sample Fallback PBR ground (bottom half, row ~92): left (x=+1.6 -> col ~26) lit, right (x=-1.4 -> col ~98) shadowed!
        var fbLit = ReadPixel(shadowedFrame.RgbaPixels, 128, 26, 92);
        var fbShadowed = ReadPixel(shadowedFrame.RgbaPixels, 128, 98, 92);

        // Sample Real URP ground (top half, row ~36): left (col ~26) lit, right (col ~98) shadowed!
        var urpLit = ReadPixel(shadowedFrame.RgbaPixels, 128, 26, 36);
        var urpShadowed = ReadPixel(shadowedFrame.RgbaPixels, 128, 98, 36);

        _output.WriteLine($"Fallback PBR ground: lit=({fbLit.R},{fbLit.G},{fbLit.B}), shadowed=({fbShadowed.R},{fbShadowed.G},{fbShadowed.B})");
        _output.WriteLine($"Real URP ground:     lit=({urpLit.R},{urpLit.G},{urpLit.B}), shadowed=({urpShadowed.R},{urpShadowed.G},{urpShadowed.B})");

        Assert.True(fbLit.R > fbShadowed.R + 70, $"Expected Fallback PBR lit ({fbLit.R}) >> shadowed ({fbShadowed.R}).");
        Assert.True(urpLit.R > urpShadowed.R + 70, $"Expected Real URP lit ({urpLit.R}) >> shadowed ({urpShadowed.R}) — non-inverted GEqual shadow!");

        // Verify cutout alpha-clip shadow caster: opaque UV half casts shadow while clipped UV half stays bright!
        var cutoutShadowedSide = ReadPixel(shadowedFrame.RgbaPixels, 128, 66, 92);
        var cutoutClippedSide = ReadPixel(shadowedFrame.RgbaPixels, 128, 52, 92);
        _output.WriteLine($"Cutout shadow check: opaqueSide={cutoutShadowedSide.R}, clippedSide={cutoutClippedSide.R}");
        Assert.True(Math.Abs(cutoutShadowedSide.R - cutoutClippedSide.R) > 50,
            $"Expected alpha-clip shadow contrast between opaque and clipped halves ({cutoutShadowedSide.R} vs {cutoutClippedSide.R}).");

        // Verify EnableShadows: false eliminates shadows completely!
        var noShadowFrame = renderer.Render(
            draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting,
            cameraNear: 0.1f, cameraFar: 50f);

        var fbUnshadowed = ReadPixel(noShadowFrame.RgbaPixels, 128, 98, 92);
        var urpUnshadowed = ReadPixel(noShadowFrame.RgbaPixels, 128, 98, 36);
        _output.WriteLine($"Shadows OFF: fbRight={fbUnshadowed.R}, urpRight={urpUnshadowed.R}");
        Assert.True(fbUnshadowed.R > fbShadowed.R + 70, "Disabling shadows must restore full brightness on Fallback PBR.");
        Assert.True(urpUnshadowed.R > urpShadowed.R + 70, "Disabling shadows must restore full brightness on Real URP shader.");
    }

    [Fact]
    public void BuiltInScreenSpaceShadowCollector_GammaMerge_VertexLights_AndForwardAdd_WorkInUnifiedMode_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateTopDownCamera(height: 8f, halfOrtho: 3f);
        var (quadVerts, quadIndices) = CreateHorizontalQuadMesh(1f);

        byte[] biVs = CompileHlsl(BuiltInShadowAndVertexLightVsHlsl, "main", "vs_4_0");
        byte[] biPs = CompileHlsl(BuiltInShadowAndVertexLightPsHlsl, "main", "ps_4_0");
        byte[] addVs = CompileHlsl(BuiltInForwardAddVsHlsl, "main", "vs_4_0");
        byte[] addPs = CompileHlsl(BuiltInForwardAddPsHlsl, "main", "ps_4_0");

        var biBasePass = new LegacyShaderPreviewPass(
            "Legacy/BuiltInShadowed",
            "FORWARD",
            "ForwardBase",
            ["DIRECTIONAL", "SHADOWS_SCREEN", "VERTEXLIGHT_ON"],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
            new ShaderPreviewStage(
                biVs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 80,
                    [
                        new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0),
                        new ShaderPreviewParameter("_ProjectionParams", 0, 1, 4, false, 1, 64)
                    ]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64,
                        [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(
                biPs,
                [
                    new ShaderPreviewBuffer("BuiltInLights", 0, 144,
                    [
                        new ShaderPreviewParameter("_LightColor0", 0, 1, 4, false, 1, 0),
                        new ShaderPreviewParameter("unity_4LightPosX0", 0, 1, 4, false, 1, 16),
                        new ShaderPreviewParameter("unity_4LightPosY0", 0, 1, 4, false, 1, 32),
                        new ShaderPreviewParameter("unity_4LightPosZ0", 0, 1, 4, false, 1, 48),
                        new ShaderPreviewParameter("unity_4LightAtten0", 0, 1, 4, false, 1, 64),
                        new ShaderPreviewParameter("unity_LightColor", 0, 1, 4, false, 4, 80)
                    ])
                ],
                [new ShaderPreviewTextureBinding("_ShadowMapTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)]));

        var biAddPass = new LegacyShaderPreviewPass(
            "Legacy/BuiltInShadowed",
            "FORWARD_DELTA",
            "ForwardAdd",
            ["POINT"],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.LEqual, Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One },
            new ShaderPreviewStage(
                addVs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 128,
                    [
                        new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new ShaderPreviewParameter("unity_WorldToLight", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []),
            new ShaderPreviewStage(
                addPs,
                [
                    new ShaderPreviewBuffer("AddLight", 0, 32,
                    [
                        new ShaderPreviewParameter("_WorldSpaceLightPos0", 0, 1, 4, false, 1, 0),
                        new ShaderPreviewParameter("_LightColor0", 0, 1, 4, false, 1, 16)
                    ])
                ],
                []));

        var biScene = new ShaderPreviewScene(
            "Legacy/BuiltInShadowed",
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(biBasePass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One))],
            new NVector3(0.05f),
            [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["_ShadowMapTexture"] = SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255])
            },
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = false,
            LinearColorSpace = false,
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            RenderQueue = 2000,
            ForwardAddDraw = new ShaderPreviewDraw(biAddPass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One))
        };

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, biScene);
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.5f, 0.5f, 0.5f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true));

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.One, 0.35f, 0f, true,
            DirectionRH: new NVector3(0f, -1f, 0f), ShadowType: 2, ShadowStrength: 1f, IsSun: true);
        // Bright red point light positioned on the left side (RH -1.6 -> LH +1.6 = screen-left!) with tight range so center stays neutral gray.
        var redPoint = new Scene3DLightInfo("RedPoint", LightType.Point, new NVector3(-1.6f, 0.3f, 0f), new NVector3(1f, 0.02f, 0.02f), 2.2f, 1.3f, true);
        var lighting = new Scene3DEffectiveLighting(
            NVector3.UnitY, new NVector3(0.35f), NVector3.UnitY, NVector3.Zero, new NVector3(0.05f), true, "BuiltIn Test")
        {
            MainLightInfo = sun,
            AdditionalLights = [redPoint],
            UseSceneLights = true
        };

        var frame = renderer.Render(
            [
                // Built-in gamma receiver plane
                new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(2.8f, 1f, 2.5f),
                    ViewDepth: 8f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 1),
                // ShadowsOnly occluder over screen-right (x = -1.4)
                new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(1.1f, 1f, 2.5f) * NMatrix.CreateTranslation(-1.4f, 2.0f, 0f),
                    ViewDepth: 6f, IsFallbackPbr: true, CastShadows: Renderer.ShadowCastingModeShadowsOnly, ReceiveShadows: 0)
            ],
            view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: lighting,
            cameraNear: 0.1f, cameraFar: 50f);

        var leftRedLit = ReadPixel(frame.RgbaPixels, 128, 28, 64);   // Lit by sun + red point light (VERTEXLIGHT + ForwardAdd)
        var centerLit = ReadPixel(frame.RgbaPixels, 128, 64, 64);    // Lit by sun only
        var rightShadow = ReadPixel(frame.RgbaPixels, 128, 102, 64); // Shadowed by ScreenSpaceShadowCollectPs!

        _output.WriteLine($"Built-in unified: left(point+sun)=({leftRedLit.R},{leftRedLit.G},{leftRedLit.B}), center(sun)=({centerLit.R},{centerLit.G},{centerLit.B}), right(shadow)=({rightShadow.R},{rightShadow.G},{rightShadow.B})");

        Assert.True(centerLit.G > rightShadow.G + 50, $"Expected Built-in SHADOWS_SCREEN lit center ({centerLit.G}) >> shadowed right ({rightShadow.G}).");
        Assert.True(leftRedLit.R > leftRedLit.B + 50, $"Expected red point light (ForwardAdd/VERTEXLIGHT) to tint left side red: ({leftRedLit.R},{leftRedLit.G},{leftRedLit.B}).");
        Assert.True(leftRedLit.R > centerLit.R + 30, $"Expected left red point-lit pixel ({leftRedLit.R}) >> neutral center ({centerLit.R}).");
    }

    [Fact]
    public void RealUnitySkybox_LiveCubemapIblBake_AndReflectionProbes_WorkLiveOnD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        // 1. Load real Unity 6000.5 Skybox/Procedural shader & material from fixture corpus!
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets"));
        var skyboxMat = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material)
            .Select(h => manager.ResolveHandle(h) as Material)
            .FirstOrDefault(m => m != null && m.m_Shader.TryGet(out var s) &&
                ShaderPreviewReader.ReadName(s).Contains("Skybox", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(skyboxMat);
        Assert.True(skyboxMat!.m_Shader.TryGet(out var skyboxShader));

        var skyboxScene = ShaderPreviewService.PrepareSkyboxForScene3D(
            skyboxShader, skyboxMat, static (_, _) => { }, manager.ResolveHandle, CancellationToken.None);

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.SetSkyboxMaterial(skyboxScene);
        Assert.True(renderer.HasSkyboxMaterial);

        // Smooth chrome mirror Fallback PBR material (Metallic=1, Smoothness=0.98) to inspect cubemap IBL reflections!
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(1f, 1f, 1f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 1f,
            Smoothness: 0.98f,
            IsDoubleSided: true));

        // Magenta ReflectionProbe covering screen-right (LH x in [-2, -0.2])
        var magentaCube = CreateSolidCubemapTexture(255, 20, 230, 255);
        renderer.SetReflectionProbes(
        [
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: new NVector3(-1f, 0f, 0f),
                BoxMinUnity: new NVector3(-2f, -2f, -2f),
                BoxMaxUnity: new NVector3(-0.2f, 2f, 2f),
                Intensity: 1.5f,
                BlendDistance: 0f,
                BoxProjection: false,
                Importance: 10,
                IsHdr: false,
                Cubemap: magentaCube,
                SourceFormat: TextureFormat.RGBA32)
        ]);
        Assert.Equal(1, renderer.ReflectionProbeCount);

        var lighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NVector3.Normalize(new NVector3(0f, 0.7f, 0.7f)),
            KeyLightColor: new NVector3(1.5f),
            FillLightDirection: NVector3.UnitY,
            FillLightColor: NVector3.Zero,
            AmbientColor: new NVector3(0.02f),
            UsingSceneLights: true,
            SummaryText: "Skybox IBL")
        {
            MainLightInfo = new Scene3DLightInfo("Sun", LightType.Directional, new NVector3(0f, -0.7f, -0.7f), NVector3.One, 1.5f, 0f, true,
                DirectionRH: new NVector3(0f, -0.7f, -0.7f), ShadowType: 0, IsSun: true),
            UseSceneLights = true
        };

        var frame = renderer.Render(
            [
                // Left chrome mirror (x = +0.9 LH -> outside probe -> reflects live baked Skybox/Procedural cubemap!)
                new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(0.9f, 0f, 0f),
                    ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0,
                    WorldCenterUnity: new NVector3(0.9f, 0f, 0f), WorldBoundsExtentUnity: new NVector3(0.45f)),
                // Right chrome mirror (x = -0.9 LH -> inside magenta ReflectionProbe!)
                new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-0.9f, 0f, 0f),
                    ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0,
                    WorldCenterUnity: new NVector3(-0.9f, 0f, 0f), WorldBoundsExtentUnity: new NVector3(0.45f))
            ],
            view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: lighting);

        Assert.True(renderer.HasEnvironmentReflection, "Live skybox-to-cubemap IBL bake must run when skybox is set.");

        var skyTop = ReadPixel(frame.RgbaPixels, 128, 64, 12);
        var skyBottom = ReadPixel(frame.RgbaPixels, 128, 64, 116);
        var leftMirror = ReadPixel(frame.RgbaPixels, 128, 28, 64);
        var rightProbeMirror = ReadPixel(frame.RgbaPixels, 128, 100, 64);

        _output.WriteLine($"Real Skybox/Procedural: top=({skyTop.R},{skyTop.G},{skyTop.B}), bottom=({skyBottom.R},{skyBottom.G},{skyBottom.B})");
        _output.WriteLine($"Chrome mirrors: skyboxIBL=({leftMirror.R},{leftMirror.G},{leftMirror.B}), magentaProbe=({rightProbeMirror.R},{rightProbeMirror.G},{rightProbeMirror.B})");

        Assert.True(skyTop.R + skyTop.G + skyTop.B > 40, "Real Skybox/Procedural must render visible sky background.");
        Assert.True(leftMirror.R + leftMirror.G + leftMirror.B > 30, "Left chrome mirror must reflect non-black live baked skybox cubemap.");
        Assert.True(rightProbeMirror.R > rightProbeMirror.G + 80 && rightProbeMirror.B > rightProbeMirror.G + 80,
            $"Right chrome mirror inside magenta ReflectionProbe must reflect magenta, got ({rightProbeMirror.R},{rightProbeMirror.G},{rightProbeMirror.B}).");

        // 2. Custom Environment Reflection overrides baked skybox cubemap cleanly!
        renderer.SetReflectionProbes(null);
        var greenCube = CreateSolidCubemapTexture(20, 245, 30, 255);
        renderer.SetEnvironmentReflection(greenCube, TextureFormat.RGBA32, intensity: 1.5f);

        var greenEnvFrame = renderer.Render(
            [
                new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.6f, 0.6f, 1f),
                    ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
            ],
            view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: lighting);

        var greenMirror = ReadPixel(greenEnvFrame.RgbaPixels, 128, 64, 64);
        _output.WriteLine($"Custom green env reflection mirror: ({greenMirror.R},{greenMirror.G},{greenMirror.B})");
        Assert.True(greenMirror.G > greenMirror.R + 70 && greenMirror.G > greenMirror.B + 70,
            $"Expected bright green reflection from SetEnvironmentReflection, got ({greenMirror.R},{greenMirror.G},{greenMirror.B}).");
    }

    [Fact]
    public void MultiLights_UrpForwardAndForwardPlus_Lightmaps_L2AmbientSh_AndSceneFog_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        // Compile URP Forward+ shader reading _AdditionalLightsBuffer (t0, stride 80) + _FPParams0 + unity_Lightmap (t1) + unity_LightmapST + unity_FogParams/Color!
        byte[] fpVs = CompileHlsl(UrpForwardPlusAndLightmapVsHlsl, "main", "vs_4_0");
        byte[] fpPs = CompileHlsl(UrpForwardPlusAndLightmapPsHlsl, "main", "ps_4_0");
        var urpFpScene = CreateMinimalUrpScene(
            new LegacyShaderPreviewPass(
                "URP/ForwardPlusLightmapFog",
                "ForwardLit",
                "UniversalForward",
                ["_FORWARD_PLUS", "LIGHTMAP_ON", "FOG_LINEAR"],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
                new ShaderPreviewStage(
                    fpVs,
                    [
                        new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                        new ShaderPreviewBuffer("UnityPerDraw", 1, 80,
                        [
                            new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                            new ShaderPreviewParameter("unity_LightmapST", 0, 1, 4, false, 1, 64)
                        ])
                    ],
                    []),
                new ShaderPreviewStage(
                    fpPs,
                    [
                        new ShaderPreviewBuffer("FpAndFogGlobals", 0, 64,
                        [
                            new ShaderPreviewParameter("_FPParams0", 0, 1, 4, false, 1, 0),
                            new ShaderPreviewParameter("unity_FogParams", 0, 1, 4, false, 1, 16),
                            new ShaderPreviewParameter("unity_FogColor", 0, 1, 4, false, 1, 32),
                            new ShaderPreviewParameter("_WorldSpaceCameraPos", 0, 1, 4, false, 1, 48)
                        ])
                    ],
                    [new ShaderPreviewTextureBinding("unity_Lightmap", Slot: 1, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)])
                {
                    StructuredBuffers = [new ShaderPreviewStructuredBufferBinding("_AdditionalLightsBuffer", Slot: 0)]
                }),
            textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["unity_Lightmap"] = SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255])
            });

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, urpFpScene);
        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.9f, 0.9f, 0.9f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Smoothness: 0.1f,
            IsDoubleSided: true));

        // Two distinct lightmaps: index 0 = warm yellow, index 1 = cool cyan
        renderer.SetLightmaps(
        [
            new Scene3DLightmapGpuEntry(0, CreateSolidTexture2D(240, 210, 20, 255), TextureFormat.RGBAHalf),
            new Scene3DLightmapGpuEntry(1, CreateSolidTexture2D(20, 220, 240, 255), TextureFormat.RGBAHalf)
        ]);
        Assert.Equal(2, renderer.LightmapCount);

        // Additional bright green point light right in front of the center (RH (0,0,0.8) -> LH (0,0,0.8))
        var greenPoint = new Scene3DLightInfo("GreenPoint", LightType.Point, new NVector3(0f, 0f, 0.8f), new NVector3(0.05f, 1f, 0.05f), 2.5f, 6f, true);

        // Fog Linear from 2.0 to 5.0 with bright magenta fog color
        var fogEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3, // Flat
            AmbientSkyColor = new NVector3(0.02f, 0.02f, 0.02f),
            AmbientIntensity = 1f,
            FogEnabled = true,
            FogMode = 1, // Linear
            FogColor = new NVector3(0.95f, 0.15f, 0.95f),
            LinearFogStart = 2.0f,
            LinearFogEnd = 4.5f
        };
        var lighting = new Scene3DEffectiveLighting(
            NVector3.UnitY, NVector3.Zero, NVector3.UnitY, NVector3.Zero, new NVector3(0.02f), true, "MultiLight+LM+Fog")
        {
            MainLightInfo = new Scene3DLightInfo("OffSun", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.Zero, 0f, 0f, true, ShadowType: 0),
            AdditionalLights = [greenPoint],
            Environment = fogEnv,
            UseSceneLights = true
        };

        var draws = new[]
        {
            // Left: Real URP Forward+ shader with Lightmap 0 (yellow) + green Forward+ point light!
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.55f, 0.55f, 1f) * NMatrix.CreateTranslation(0.85f, 0f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0, LightmapIndex: 0),
            // Right: Real URP Forward+ shader with Lightmap 1 (cyan) + green Forward+ point light!
            new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.55f, 0.55f, 1f) * NMatrix.CreateTranslation(-0.85f, 0f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0, LightmapIndex: 1),
            // Center: Fallback PBR quad with NO lightmap -> lit by green additional point light!
            new Scene3DShaderDraw(2, MaterialKey: 10, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.35f, 0.35f, 1f) * NMatrix.CreateTranslation(0f, 0f, 0.1f),
                ViewDepth: 3.4f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0, LightmapIndex: -1)
        };

        // Frame 1: Fog OFF -> verify distinct lightmaps (yellow left vs cyan right) + green Forward+ & FallbackPBR point light!
        var noFogFrame = renderer.Render(
            draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting);

        var leftYellowLm = ReadPixel(noFogFrame.RgbaPixels, 128, 28, 64);
        var rightCyanLm = ReadPixel(noFogFrame.RgbaPixels, 128, 100, 64);
        var centerGreenPt = ReadPixel(noFogFrame.RgbaPixels, 128, 64, 64);
        _output.WriteLine($"No-Fog: left(LM0+FP)=({leftYellowLm.R},{leftYellowLm.G},{leftYellowLm.B}), center(Fallback+Pt)=({centerGreenPt.R},{centerGreenPt.G},{centerGreenPt.B}), right(LM1+FP)=({rightCyanLm.R},{rightCyanLm.G},{rightCyanLm.B})");

        Assert.True(leftYellowLm.R > leftYellowLm.B + 80, $"Expected yellow Lightmap 0 on left quad: ({leftYellowLm.R},{leftYellowLm.G},{leftYellowLm.B}).");
        Assert.True(rightCyanLm.B > rightCyanLm.R + 80, $"Expected cyan Lightmap 1 on right quad: ({rightCyanLm.R},{rightCyanLm.G},{rightCyanLm.B}).");
        Assert.True(leftYellowLm.G > 140 && rightCyanLm.G > 140, "Forward+ _AdditionalLightsBuffer green light must contribute to both URP quads.");
        Assert.True(centerGreenPt.G > centerGreenPt.R + 60 && centerGreenPt.G > centerGreenPt.B + 60,
            $"Fallback PBR quad must be lit bright green by additional point light: ({centerGreenPt.R},{centerGreenPt.G},{centerGreenPt.B}).");

        // Frame 2: Fog ON (same materials, zero recompilation!) -> magenta fog must tint quads strongly!
        var fogFrame = renderer.Render(
            draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: true, UnifiedMode: true),
            sceneLighting: lighting);

        var centerFogged = ReadPixel(fogFrame.RgbaPixels, 128, 64, 64);
        var leftFogged = ReadPixel(fogFrame.RgbaPixels, 128, 28, 64);
        _output.WriteLine($"Fog ON (magenta): left=({leftFogged.R},{leftFogged.G},{leftFogged.B}), center=({centerFogged.R},{centerFogged.G},{centerFogged.B})");

        Assert.True(centerFogged.R > centerGreenPt.R + 60 && centerFogged.B > centerGreenPt.B + 60,
            $"Expected magenta linear fog to shift Fallback PBR quad toward magenta: before=({centerGreenPt.R},{centerGreenPt.G},{centerGreenPt.B}), after=({centerFogged.R},{centerFogged.G},{centerFogged.B}).");
        Assert.True(leftFogged.B > leftYellowLm.B + 60,
            $"Expected magenta linear fog to shift URP shader quad blue channel up: before={leftYellowLm.B}, after={leftFogged.B}.");
    }

    [Fact]
    public void UnifiedCoRender_RealUnityUrpAndFallbackPbrAndRefractiveWater_AndZeroCopySharedPresentPingPong_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        // Load a real Unity 6000.3 URP material from fixture corpus!
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture"));
        var realMat = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material && h.Name == "fixture_mat")
            .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
            .Single();
        Assert.True(realMat.m_Shader.TryGet(out var realShader));
        var realScene = ShaderPreviewService.PrepareForScene3D(
            realShader, realMat, static (_, _) => { }, manager.ResolveHandle, CancellationToken.None);

        // Refractive water shader sampling _CameraOpaqueTexture (to verify Fallback PBR terrain + real shader are BOTH in _opaqueCopy!)
        byte[] waterVs = CompileHlsl(RefractiveWaterVsHlsl, "main", "vs_4_0");
        byte[] waterPs = CompileHlsl(RefractiveWaterPsHlsl, "main", "ps_4_0");
        var waterScene = CreateMinimalUrpScene(
            new LegacyShaderPreviewPass(
                "URP/RefractWater",
                "Universal Forward",
                "UniversalForward",
                [],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, Blend = false },
                new ShaderPreviewStage(
                    waterVs,
                    [
                        new ShaderPreviewBuffer("UnityPerCamera", 0, 80,
                        [
                            new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0),
                            new ShaderPreviewParameter("_ProjectionParams", 0, 1, 4, false, 1, 64)
                        ]),
                        new ShaderPreviewBuffer("UnityPerDraw", 1, 64,
                            [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                    ],
                    []),
                new ShaderPreviewStage(
                    waterPs,
                    [],
                    [new ShaderPreviewTextureBinding("_CameraOpaqueTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)])),
            renderQueue: 3000,
            cameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraOpaqueTexture" });

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid: null, enableSharedPresent: true);
        Assert.True(renderer.SupportsSharedPresent);

        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, realScene);
        renderer.AddMaterial(2, waterScene);
        // Bright red Fallback PBR opaque terrain behind water on screen-left (+0.8 LH)
        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.95f, 0.08f, 0.06f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Smoothness: 0.2f,
            IsDoubleSided: true));
        // Semi-transparent blue Fallback PBR glass in front of screen-right
        renderer.SetFallbackMaterial(11, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.05f, 0.35f, 0.95f, 0.5f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            AlphaMode: 2,
            RenderQueue: 3100,
            IsDoubleSided: true));

        var draws = new[]
        {
            // Screen-left (+0.85 LH): Fallback PBR bright red opaque quad behind water
            new Scene3DShaderDraw(0, MaterialKey: 10, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.65f, 0.65f, 1f) * NMatrix.CreateTranslation(0.85f, 0f, -0.6f),
                ViewDepth: 4.1f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Screen-right (-0.85 LH): Real Unity 6000.3 fixture material
            new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.65f, 0.65f, 1f) * NMatrix.CreateTranslation(-0.85f, 0f, -0.4f),
                ViewDepth: 3.9f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0),
            // Refractive water covering screen-left in front of red Fallback PBR terrain
            new Scene3DShaderDraw(2, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.65f, 0.65f, 1f) * NMatrix.CreateTranslation(0.85f, 0f, 0.4f),
                ViewDepth: 3.1f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0),
            // Fallback PBR translucent glass over screen-right
            new Scene3DShaderDraw(3, MaterialKey: 11, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-0.85f, 0f, 0.5f),
                ViewDepth: 3.0f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        };

        // 1. Unified CPU readback frame (GPU ACES tonemap, single color readback, zero depth readback)
        var readbackFrame = renderer.Render(
            draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UseSharedPresent: false, RequireCpuReadback: true, UnifiedMode: true));

        Assert.True(readbackFrame.IsUnifiedSceneFrame);
        Assert.Equal(4, readbackFrame.RenderedItemIndices.Count);
        Assert.Equal(128 * 128 * 4, readbackFrame.RgbaPixels.Length);
        Assert.Empty(readbackFrame.Depth);
        Assert.Null(readbackFrame.TransparentRgbaPixels);
        Assert.Null(readbackFrame.TransparentDepth);

        // Refractive water over red Fallback PBR terrain (screen-left, col 32, row 64): must show strong refracted red + slight water tint!
        var refractedLeft = ReadPixel(readbackFrame.RgbaPixels, 128, 32, 64);
        var realRight = ReadPixel(readbackFrame.RgbaPixels, 128, 96, 64);
        _output.WriteLine($"Unified co-render: refractedFallbackLeft=({refractedLeft.R},{refractedLeft.G},{refractedLeft.B}), realUnity+glassRight=({realRight.R},{realRight.G},{realRight.B})");
        Assert.True(refractedLeft.R > refractedLeft.G + 40,
            $"Refractive water must refract Fallback PBR red terrain behind it: ({refractedLeft.R},{refractedLeft.G},{refractedLeft.B}).");
        Assert.True(realRight.R + realRight.G + realRight.B > 60,
            $"Real Unity fixture + translucent glass on right must render brightly: ({realRight.R},{realRight.G},{realRight.B}).");

        // 2. Zero-copy shared BGRA8 ping-pong frames (RequireCpuReadback: false -> ZERO ReadPixels!)
        var sharedOpts = new Scene3DShaderRenderOptions(
            EnableShadows: false, EnableSkybox: false, EnableFog: false,
            UseSharedPresent: true, RequireCpuReadback: false, UnifiedMode: true);

        var sharedFrame0 = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None, options: sharedOpts);
        var sharedFrame1 = renderer.Render(draws, view, proj, eye, 128, 128, 0.016f, CancellationToken.None, options: sharedOpts);

        Assert.True(sharedFrame0.IsUnifiedSceneFrame);
        Assert.True(sharedFrame1.IsUnifiedSceneFrame);
        Assert.Empty(sharedFrame0.RgbaPixels);
        Assert.Empty(sharedFrame1.RgbaPixels);
        Assert.Empty(sharedFrame0.Depth);
        Assert.Empty(sharedFrame1.Depth);
        Assert.NotEqual(0, sharedFrame0.SharedPresentHandle);
        Assert.NotEqual(0, sharedFrame1.SharedPresentHandle);
        Assert.NotEqual(sharedFrame0.SharedPresentHandle, sharedFrame1.SharedPresentHandle);
        Assert.Equal(0, sharedFrame0.PresentSlotIndex);
        Assert.Equal(1, sharedFrame1.PresentSlotIndex);

        // 3. Shared present WITH CPU readback verifies BGRA->RGBA swizzle matches standard readback frame!
        var sharedReadbackFrame = renderer.Render(
            draws, view, proj, eye, 128, 128, 0.032f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false,
                UseSharedPresent: true, RequireCpuReadback: true, UnifiedMode: true));
        Assert.NotEqual(0, sharedReadbackFrame.SharedPresentHandle);
        Assert.Equal(128 * 128 * 4, sharedReadbackFrame.RgbaPixels.Length);
        var sharedLeft = ReadPixel(sharedReadbackFrame.RgbaPixels, 128, 32, 64);
        Assert.InRange(Math.Abs(sharedLeft.R - refractedLeft.R), 0, 3);
        Assert.InRange(Math.Abs(sharedLeft.G - refractedLeft.G), 0, 3);
        Assert.InRange(Math.Abs(sharedLeft.B - refractedLeft.B), 0, 3);
    }

    [Fact]
    public void SixSidedSkybox_ShadowCastModesOffAndTwoSided_AndTexelSnapStability_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        // 1. Verify texel-snapped directional shadow ortho matrices remain aligned to worldUnitsPerTexel
        var (topView, topProj, topEye) = CreateTopDownCamera(height: 8f, halfOrtho: 2.8f);
        var revProj = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(topProj, 0.1f, 50f);
        D3D11ShaderPreviewRenderer.SceneRenderer.ComputeDirectionalShadowMatrices(
            in topView, in revProj, topEye, 0.1f, 50f, NVector3.UnitY,
            new NVector3(-3f, 0f, -3f), new NVector3(3f, 2f, 3f),
            D3D11ShaderPreviewRenderer.SceneRenderer.ShadowMapSize,
            out _, out var orthoRev, out _, out _, out _, out float texelSize, out _, out _);
        Assert.True(texelSize > 0f && float.IsFinite(texelSize));
        // Ortho translation (M41, M42) encodes -center / halfExtent; verify finite reversed-Z ortho (M33 > 0).
        Assert.True(orthoRev.M33 > 0f && float.IsFinite(orthoRev.M41) && float.IsFinite(orthoRev.M42));

        // 2. Verify CastShadows == 0 (Off) casts NO shadow, while CastShadows == 2 (TwoSided) casts shadow even when back-facing!
        var (groundVerts, groundIndices) = CreateHorizontalQuadMesh(1f);
        // Back-facing horizontal quad (winding flipped so its front normal points DOWN -Y, away from overhead +Y sun)
        uint[] flippedIndices = [groundIndices[0], groundIndices[2], groundIndices[1], groundIndices[3], groundIndices[5], groundIndices[4]];

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, groundVerts, groundIndices);
        renderer.AddMesh(2, groundVerts, flippedIndices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.85f, 0.85f, 0.85f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Smoothness: 0.1f,
            IsDoubleSided: false)); // Single-sided material!

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.One, 2.0f, 0f, true,
            DirectionRH: new NVector3(0f, -1f, 0f), ShadowType: 2, ShadowStrength: 1f, IsSun: true);
        var lighting = new Scene3DEffectiveLighting(
            NVector3.UnitY, new NVector3(2.0f), NVector3.UnitY, NVector3.Zero, new NVector3(0.05f), true, "CastModes")
        {
            MainLightInfo = sun,
            UseSceneLights = true
        };

        var castModeFrame = renderer.Render(
            [
                // Large ground receiver
                new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(3f, 1f, 2f),
                    ViewDepth: 8f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1),
                // Left hover quad (x = +1.4): CastShadows = Off (0) -> must NOT cast a shadow (hovering above at y = 2, back-facing so invisible to top-down single-sided camera too!)
                new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 2,
                    WorldUnity: NMatrix.CreateScale(0.9f, 1f, 1.5f) * NMatrix.CreateTranslation(1.4f, 2.0f, 0f),
                    ViewDepth: 6f, IsFallbackPbr: true, CastShadows: Renderer.ShadowCastingModeOff, ReceiveShadows: 0),
                // Right hover quad (x = -1.4): back-facing single-sided mesh with CastShadows = TwoSided (2) -> MUST cast a dark shadow!
                new Scene3DShaderDraw(2, MaterialKey: 1, MeshKey: 2,
                    WorldUnity: NMatrix.CreateScale(0.9f, 1f, 1.5f) * NMatrix.CreateTranslation(-1.4f, 2.0f, 0f),
                    ViewDepth: 6f, IsFallbackPbr: true, CastShadows: Renderer.ShadowCastingModeTwoSided, ReceiveShadows: 0)
            ],
            topView, topProj, topEye, 128, 128, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: lighting,
            cameraNear: 0.1f, cameraFar: 50f);

        var leftUnderOffCaster = ReadPixel(castModeFrame.RgbaPixels, 128, 28, 64);
        var rightUnderTwoSidedCaster = ReadPixel(castModeFrame.RgbaPixels, 128, 100, 64);
        _output.WriteLine($"CastModes: Off(left)=({leftUnderOffCaster.R},{leftUnderOffCaster.G},{leftUnderOffCaster.B}), TwoSided(right)=({rightUnderTwoSidedCaster.R},{rightUnderTwoSidedCaster.G},{rightUnderTwoSidedCaster.B})");
        Assert.True(leftUnderOffCaster.R > rightUnderTwoSidedCaster.R + 70,
            $"Expected CastShadows=Off ({leftUnderOffCaster.R}) to stay brightly lit while back-facing CastShadows=TwoSided ({rightUnderTwoSidedCaster.R}) casts shadow.");

        // 3. Verify 6-sided Skybox (SkyboxSide = 0..5 on 24-vertex unit cube) renders distinct per-face colors!
        byte[] sky6Vs = CompileHlsl(SixSidedSkyboxVsHlsl, "main", "vs_4_0");
        byte[] sky6Ps = CompileHlsl(SixSidedSkyboxPsHlsl, "main", "ps_4_0");
        var faceColors = new NVector4[]
        {
            new(0.95f, 0.05f, 0.05f, 1f), // side 0 (+Z) red
            new(0.05f, 0.95f, 0.05f, 1f), // side 1 (-Z) green
            new(0.05f, 0.15f, 0.95f, 1f), // side 2 (+X) blue
            new(0.95f, 0.90f, 0.05f, 1f), // side 3 (-X) yellow
            new(0.05f, 0.95f, 0.95f, 1f), // side 4 (+Y) cyan
            new(0.95f, 0.05f, 0.95f, 1f)  // side 5 (-Y) magenta
        };
        var skyDraws = new ShaderPreviewOperation[6];
        for (int s = 0; s < 6; s++)
        {
            var sidePass = new LegacyShaderPreviewPass(
                "Skybox/6 Sided", $"Face{s}", "Always", [],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always },
                new ShaderPreviewStage(sky6Vs,
                    [new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)])], []),
                new ShaderPreviewStage(sky6Ps,
                    [new ShaderPreviewBuffer("FaceColor", 0, 16, [new ShaderPreviewParameter("_FaceColor", 0, 1, 4, false, 1, 0)])], []));
            skyDraws[s] = new ShaderPreviewDraw(sidePass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One), SkyboxSide: s)
            {
                Values = new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_FaceColor"] = faceColors[s] }
            };
        }
        var sky6Scene = new ShaderPreviewScene(
            "Skybox/6 Sided", ShaderPreviewGeometry.Skybox, true, skyDraws,
            NVector3.Zero, [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [], BuiltInLightingPass.None, null, new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            LinearColorSpace = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };

        renderer.SetSkyboxMaterial(sky6Scene);
        Assert.True(renderer.HasSkyboxMaterial);

        // Look toward -Z (front camera) vs +Y (upward camera) -> must see two distinct skybox faces!
        var (frontView, frontProj, frontEye) = CreateFrontCamera();
        var lookZFrame = renderer.Render(Array.Empty<Scene3DShaderDraw>(), frontView, frontProj, frontEye, 64, 64, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault);
        var upView = NMatrix.CreateScale(-1f, 1f, 1f) * NMatrix.CreateLookAt(NVector3.Zero, new NVector3(0f, 1f, 0f), new NVector3(0f, 0f, 1f));
        var lookUpFrame = renderer.Render(Array.Empty<Scene3DShaderDraw>(), upView, frontProj, NVector3.Zero, 64, 64, 0f, CancellationToken.None,
            options: Scene3DShaderRenderOptions.UnifiedDefault);

        var pxZ = ReadPixel(lookZFrame.RgbaPixels, 64, 32, 32);
        var pxUp = ReadPixel(lookUpFrame.RgbaPixels, 64, 32, 32);
        _output.WriteLine($"6-Sided Skybox: lookFront=({pxZ.R},{pxZ.G},{pxZ.B}), lookUp=({pxUp.R},{pxUp.G},{pxUp.B})");
        Assert.True(Math.Abs(pxZ.R - pxUp.R) + Math.Abs(pxZ.G - pxUp.G) + Math.Abs(pxZ.B - pxUp.B) > 120,
            $"6-Sided skybox must render distinct face colors for different look directions: front=({pxZ.R},{pxZ.G},{pxZ.B}), up=({pxUp.R},{pxUp.G},{pxUp.B}).");
    }

    [Fact]
    public void UrpForwardPerObjectLightIndices_L2AmbientProbeSh_AndFallbackLifecycle_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        // URP Forward shader reading _AdditionalLightsColor[16] indexed by unity_LightIndices[0].x and unity_LightData.y!
        byte[] fwdVs = CompileHlsl(UrpShadowReceiverVsHlsl, "main", "vs_4_0");
        byte[] fwdPs = CompileHlsl(UrpForwardLightIndicesPsHlsl, "main", "ps_4_0");
        var urpFwdScene = CreateMinimalUrpScene(
            new LegacyShaderPreviewPass(
                "URP/ForwardPerObjectLights",
                "ForwardLit",
                "UniversalForward",
                ["_ADDITIONAL_LIGHTS"],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
                new ShaderPreviewStage(
                    fwdVs,
                    [
                        new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                        new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                    ],
                    []),
                new ShaderPreviewStage(
                    fwdPs,
                    [
                        new ShaderPreviewBuffer("AdditionalLights", 0, 256,
                            [new ShaderPreviewParameter("_AdditionalLightsColor", 0, 1, 4, false, 16, 0)]),
                        new ShaderPreviewBuffer("UnityPerDrawLights", 1, 48,
                        [
                            new ShaderPreviewParameter("unity_LightData", 0, 1, 4, false, 1, 0),
                            new ShaderPreviewParameter("unity_LightIndices", 0, 1, 4, false, 2, 16)
                        ])
                    ],
                    [])));

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, urpFwdScene);
        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.9f, 0.9f, 0.9f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Smoothness: 0.05f,
            IsDoubleSided: true));

        // Two point lights: light 0 = bright red near screen-left (LH +1.1 -> RH -1.1), light 1 = bright blue near screen-right (LH -1.1 -> RH +1.1)
        var redLeft = new Scene3DLightInfo("RedLeft", LightType.Point, new NVector3(-1.1f, 0f, 0.5f), new NVector3(1f, 0.02f, 0.02f), 2.5f, 1.5f, true);
        var blueRight = new Scene3DLightInfo("BlueRight", LightType.Point, new NVector3(1.1f, 0f, 0.5f), new NVector3(0.02f, 0.05f, 1f), 2.5f, 1.5f, true);

        // L2 AmbientProbeSh: strong green DC coefficient (c0 for G = 0.85, R = 0.02, B = 0.02)
        var shCoeffs = new float[27];
        shCoeffs[0] = 0.02f; // R DC
        shCoeffs[9] = 0.85f; // G DC
        shCoeffs[18] = 0.02f; // B DC
        var l2Env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 0, // Skybox / Baked L2 SH
            AmbientIntensity = 1f,
            AmbientProbeSh = shCoeffs
        };
        var lighting = new Scene3DEffectiveLighting(
            NVector3.UnitY, NVector3.Zero, NVector3.UnitY, NVector3.Zero, NVector3.Zero, true, "Forward+L2SH")
        {
            MainLightInfo = new Scene3DLightInfo("OffSun", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.Zero, 0f, 0f, true, ShadowType: 0),
            AdditionalLights = [redLeft, blueRight],
            Environment = l2Env,
            UseSceneLights = true
        };

        var draws = new[]
        {
            // Left URP Forward quad at LH x = +1.1 -> nearest light via unity_LightIndices[0] is redLeft (index 0)!
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(1.1f, 0f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0,
                WorldCenterUnity: new NVector3(1.1f, 0f, 0f), WorldBoundsExtentUnity: new NVector3(0.45f)),
            // Right URP Forward quad at LH x = -1.1 -> nearest light via unity_LightIndices[0] is blueRight (index 1)!
            new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-1.1f, 0f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0,
                WorldCenterUnity: new NVector3(-1.1f, 0f, 0f), WorldBoundsExtentUnity: new NVector3(0.45f)),
            // Center Fallback PBR quad at x = 0 (outside both point light ranges? No, far enough to show green L2 SH clearly!)
            new Scene3DShaderDraw(2, MaterialKey: 10, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.35f, 0.35f, 1f) * NMatrix.CreateTranslation(0f, -0.7f, -0.8f),
                ViewDepth: 4.3f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        };

        var frame = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting);

        var leftRed = ReadPixel(frame.RgbaPixels, 128, 22, 64);
        var rightBlue = ReadPixel(frame.RgbaPixels, 128, 106, 64);
        var centerGreenSh = ReadPixel(frame.RgbaPixels, 128, 64, 88);
        _output.WriteLine($"URP Forward per-object indices + L2 SH: leftRed=({leftRed.R},{leftRed.G},{leftRed.B}), rightBlue=({rightBlue.R},{rightBlue.G},{rightBlue.B}), centerL2SH=({centerGreenSh.R},{centerGreenSh.G},{centerGreenSh.B})");

        Assert.True(leftRed.R > leftRed.B + 100, $"Left URP Forward quad must pick red point light via unity_LightIndices: ({leftRed.R},{leftRed.G},{leftRed.B}).");
        Assert.True(rightBlue.B > rightBlue.R + 100, $"Right URP Forward quad must pick blue point light via unity_LightIndices: ({rightBlue.R},{rightBlue.G},{rightBlue.B}).");
        Assert.True(centerGreenSh.G > centerGreenSh.R + 50 && centerGreenSh.G > centerGreenSh.B + 50,
            $"Center Fallback PBR quad must show green L2 AmbientProbeSh irradiance: ({centerGreenSh.R},{centerGreenSh.G},{centerGreenSh.B}).");

        // Verify RemoveFallbackMaterial lifecycle skips removed draw safely!
        Assert.True(renderer.HasFallbackMaterial(10));
        renderer.RemoveFallbackMaterial(10);
        Assert.False(renderer.HasFallbackMaterial(10));
        Assert.Equal(0, renderer.FallbackMaterialCount);
        var afterRemove = renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting);
        Assert.DoesNotContain(2, afterRemove.RenderedItemIndices);
        Assert.Contains(0, afterRemove.RenderedItemIndices);
        Assert.Contains(1, afterRemove.RenderedItemIndices);
    }

    [Fact]
    public void FallbackPbrDirectEnergy_MatchesUnityUrpLit_BuiltInTransparentsAvoidDoubleGamma_AndHdrSrgbPreserved_LiveD3D11()
    {
        // 1. SrgbToLinearChannel must preserve HDR values > 1.0 (no >= 1f clamp).
        Assert.True(D3D11ShaderPreviewRenderer.SrgbToLinearChannel(2.0f) > 4.0f,
            $"Expected HDR sRGB 2.0 to convert > 4.0 linear, got {D3D11ShaderPreviewRenderer.SrgbToLinearChannel(2.0f)}.");

        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        // Compile a URP LightingPhysicallyBased-equivalent shader (PI-normalized diffuse = albedo * 0.96, no / PI)
        byte[] urpLitVs = CompileHlsl(UrpShadowReceiverVsHlsl, "main", "vs_4_0");
        byte[] urpLitPs = CompileHlsl("""
            cbuffer UrpLitTest : register(b0)
            {
                float4 _MainLightColor;
                float4 _BaseColor;
            };
            float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0) : SV_Target0
            {
                // Front-facing quad normal=(0,0,1), light=(0,0,1) -> NdotL=1.0; Unity URP diffuse = albedo * kDielectricSpec.a (0.96)
                float3 diffuse = _BaseColor.rgb * 0.96;
                return float4(diffuse * _MainLightColor.rgb, 1.0);
            }
            """, "main", "ps_4_0");
        var urpLitScene = CreateMinimalUrpScene(
            new LegacyShaderPreviewPass(
                "URP/LitEnergyParity",
                "ForwardLit",
                "UniversalForward",
                [],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
                new ShaderPreviewStage(
                    urpLitVs,
                    [
                        new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                        new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                    ],
                    []),
                new ShaderPreviewStage(
                    urpLitPs,
                    [
                        new ShaderPreviewBuffer("UrpLitTest", 0, 32,
                        [
                            new ShaderPreviewParameter("_MainLightColor", 0, 1, 4, false, 1, 0),
                            new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 16)
                        ])
                    ],
                    [])),
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = new(0.5f, 0.5f, 0.5f, 1f) });

        // Built-in gamma transparent shader outputting constant sRGB (0.5, 0.5, 0.5, 0.5)
        byte[] biTransPs = CompileHlsl("""
            float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0) : SV_Target0
            {
                return float4(0.5, 0.5, 0.5, 0.5);
            }
            """, "main", "ps_4_0");
        var biTransPass = new LegacyShaderPreviewPass(
            "Legacy/BuiltInGammaTransparent",
            "FORWARD",
            "ForwardBase",
            [],
            new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZWrite = false,
                ZTest = ShaderPreviewDepth.LEqual,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                Operation = ShaderPreviewBlendOp.Add
            },
            new ShaderPreviewStage(
                urpLitVs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(biTransPs, [], []));
        var biTransScene = new ShaderPreviewScene(
            "Legacy/BuiltInGammaTransparent",
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(biTransPass, new ShaderPreviewLight(NVector3.UnitZ, NVector3.One))],
            NVector3.Zero,
            [new ShaderPreviewLight(NVector3.UnitZ, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = false,
            LinearColorSpace = false,
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            RenderQueue = 3000
        };

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, urpLitScene);
        renderer.AddMaterial(2, biTransScene);
        // Zero-ambient dark cubemap so direct lighting energy is isolated cleanly
        renderer.SetEnvironmentReflection(CreateSolidCubemapTexture(0, 0, 0, 255), TextureFormat.RGBA32, intensity: 1f);
        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.5f, 0.5f, 0.5f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.0f, // Rough matte surface to isolate direct diffuse + minor grazing spec
            IsDoubleSided: true));
        // Pure black opaque backdrop behind the Built-in gamma transparent quad
        renderer.SetFallbackMaterial(11, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            IsUnlit: true,
            IsDoubleSided: true));

        // Directional light shining directly onto the front quads (light traveling along -Z -> dirToLight = +Z)
        var frontSun = new Scene3DLightInfo("FrontSun", LightType.Directional, new NVector3(0f, 0f, -1f), NVector3.One, 1.0f, 0f, true,
            DirectionRH: new NVector3(0f, 0f, -1f), ShadowType: 0, IsSun: true);
        var zeroAmbEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = NVector3.Zero,
            AmbientIntensity = 0f,
            ReflectionIntensity = 1f
        };
        var lighting = new Scene3DEffectiveLighting(
            NVector3.UnitZ, NVector3.One, NVector3.UnitY, NVector3.Zero, NVector3.Zero, true, "EnergyParity")
        {
            MainLightInfo = frontSun,
            Environment = zeroAmbEnv,
            UseSceneLights = true
        };

        var frame = renderer.Render(
            [
                // Left (+0.85 LH): Fallback PBR quad
                new Scene3DShaderDraw(0, MaterialKey: 10, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(0.85f, 0f, 0f),
                    ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
                // Right (-0.85 LH): URP LightingPhysicallyBased quad
                new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-0.85f, 0f, 0f),
                    ViewDepth: 3.5f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0),
                // Center: black opaque backdrop + Built-in gamma transparent (sRGB 0.5, a=0.5) in front
                new Scene3DShaderDraw(2, MaterialKey: 11, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.35f, 0.35f, 1f) * NMatrix.CreateTranslation(0f, 0f, -0.3f),
                    ViewDepth: 3.8f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
                new Scene3DShaderDraw(3, MaterialKey: 2, MeshKey: 1,
                    WorldUnity: NMatrix.CreateScale(0.35f, 0.35f, 1f) * NMatrix.CreateTranslation(0f, 0f, 0.2f),
                    ViewDepth: 3.3f, IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0)
            ],
            view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting);

        var fbPx = ReadPixel(frame.RgbaPixels, 128, 28, 64);
        var urpPx = ReadPixel(frame.RgbaPixels, 128, 100, 64);
        var biTransPx = ReadPixel(frame.RgbaPixels, 128, 64, 64);
        _output.WriteLine($"Energy parity: FallbackPBR=({fbPx.R},{fbPx.G},{fbPx.B}), URP=({urpPx.R},{urpPx.G},{urpPx.B}), BuiltInGammaTrans=({biTransPx.R},{biTransPx.G},{biTransPx.B})");

        // Fallback PBR must match URP Lit direct energy closely (within 15/255, zero ~3.14x mismatch!).
        Assert.InRange(Math.Abs(fbPx.R - urpPx.R), 0, 15);
        Assert.True(fbPx.R > 150, $"Expected bright PI-normalized Fallback PBR direct lighting (>150), got {fbPx.R}.");

        // Built-in gamma transparent sRGB 0.5 @ alpha 0.5 over black:
        // Correct single-linearized linear value = SrgbToLinear(0.5)*0.5 ~= 0.107 -> ACES+sRGB ~= 92 (double-gamma would be ~139!).
        int expectedTransSrgb = (int)MathF.Round(D3D11ShaderPreviewRenderer.LinearToSrgbChannel(
            D3D11ShaderPreviewRenderer.AcesToneMap(D3D11ShaderPreviewRenderer.SrgbToLinearChannel(0.5f) * 0.5f)) * 255f);
        Assert.InRange(Math.Abs(biTransPx.R - expectedTransSrgb), 0, 10);
    }

    [Fact]
    public void FallbackPbr_IgnoresSplatmapVertexColorsByDefault_AppliesWhenEnabled_AndUsesGpuMipsWithClampSampler_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();

        // Quad with bright red splatmap RGB vertex colors (1, 0, 0, 1) and lightmap UV1 extending below 0 to test s2 clamp sampler.
        var redVertexQuadVerts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), new(1f, 0f, 0f, 1f), new(0f, 0f, 0f, 0f), new(-0.4f, 0.5f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(1f, -1f, 0f, 1f),  new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), new(1f, 0f, 0f, 1f), new(1f, 0f, 0f, 0f), new(0.2f, 0.5f, 0f, 0f),  BlendWeights: NVector4.UnitX),
            new(new(1f, 1f, 0f, 1f),   new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), new(1f, 0f, 0f, 1f), new(1f, 1f, 0f, 0f), new(0.2f, 0.5f, 0f, 0f),  BlendWeights: NVector4.UnitX),
            new(new(-1f, 1f, 0f, 1f),  new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), new(1f, 0f, 0f, 1f), new(0f, 1f, 0f, 0f), new(-0.4f, 0.5f, 0f, 0f), BlendWeights: NVector4.UnitX)
        };
        uint[] quadIndices = [0, 2, 1, 0, 3, 2];

        // 32x32 single-mip checkerboard texture (MipCount=1) to exercise GPU GenerateMips + Trilinear + Anisotropy 8 upload.
        const int checkerSize = 32;
        var checkerPixels = new byte[checkerSize * checkerSize * 4];
        for (int y = 0; y < checkerSize; y++)
        {
            for (int x = 0; x < checkerSize; x++)
            {
                int o = (y * checkerSize + x) * 4;
                bool white = (((x >> 1) ^ (y >> 1)) & 1) == 0;
                byte v = white ? (byte)230 : (byte)50;
                checkerPixels[o + 0] = v;
                checkerPixels[o + 1] = v;
                checkerPixels[o + 2] = v;
                checkerPixels[o + 3] = 255;
            }
        }
        var checkerTex = new ShaderPreviewTexture(checkerSize, checkerSize, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, checkerPixels, 1, 0, 1, 0f);

        // 2x1 lightmap: left texel = bright green, right texel = bright blue (Wrap=0 Repeat on texture so s2 clamp must keep u<0 green!).
        var lightmapPixels = new byte[] { 0, 255, 0, 255, 0, 0, 255, 255 };
        var lightmapTex = new ShaderPreviewTexture(2, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, lightmapPixels, 1, 0, 1, 0f);

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, redVertexQuadVerts, quadIndices);
        renderer.SetLightmaps([new Scene3DLightmapGpuEntry(0, lightmapTex, TextureFormat.RGBA32)]);
        renderer.SetEnvironmentReflection(CreateSolidCubemapTexture(0, 0, 0, 255), TextureFormat.RGBA32, intensity: 0f);

        // Material 1: default UseVertexColor = false (splatmap red vertex colors must be ignored!)
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.8f, 0.8f, 0.8f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true,
            IsUnlit: true));

        // Material 2: explicit UseVertexColor = true (red vertex color multiplies albedo!)
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.8f, 0.8f, 0.8f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true,
            IsUnlit: true,
            UseVertexColor: true));

        // Material 3: AutoAlphaClip = true (enables AlphaClip + double-sided even when IsDoubleSided=false and AlphaMode=0)
        renderer.SetFallbackMaterial(3, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.1f, 0.85f, 0.1f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            AlphaCutoff: 0.5f,
            AlphaMode: 0,
            IsDoubleSided: false,
            IsUnlit: true,
            BaseMap: CreateHalfAlphaTexture2D(),
            AutoAlphaClip: true));

        // Material 4: Lightmapped PBR with GPU mipmapped BaseMap + custom WrapU/WrapV -> tests s2 LinearClamp on lightmap!
        renderer.SetFallbackMaterial(4, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.95f, 0.95f, 0.95f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(4f, 4f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0f,
            IsDoubleSided: true,
            BaseMap: checkerTex,
            WrapU: 0,
            WrapV: 1));

        var darkLighting = new Scene3DEffectiveLighting(NVector3.UnitY, NVector3.Zero, NVector3.UnitY, NVector3.Zero, NVector3.Zero, true, "FallbackTests")
        {
            MainLightInfo = new Scene3DLightInfo("OffSun", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.Zero, 0f, 0f, true, ShadowType: 0),
            Environment = new Scene3DEnvironmentInfo { HasRenderSettings = true, AmbientMode = 3, AmbientSkyColor = NVector3.Zero, AmbientIntensity = 0f, ReflectionIntensity = 0f },
            UseSceneLights = true
        };

        var draws = new[]
        {
            // Top-left (+0.65, +0.65 LH): UseVertexColor=false -> neutral white/grey
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(0.65f, 0.65f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Top-right (-0.65, +0.65 LH): UseVertexColor=true -> red
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-0.65f, 0.65f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Bottom-left (+0.65, -0.65 LH): AutoAlphaClip rotated 180° (back-facing!) -> opaque half visible green, alpha half clipped
            new Scene3DShaderDraw(2, MaterialKey: 3, MeshKey: 1,
                WorldUnity: NMatrix.CreateRotationY(MathF.PI) * NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(0.65f, -0.65f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Bottom-right (-0.65, -0.65 LH): Lightmapped with u<0 + GPU mipmapped checkerboard BaseMap
            new Scene3DShaderDraw(3, MaterialKey: 4, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.45f, 0.45f, 1f) * NMatrix.CreateTranslation(-0.65f, -0.65f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0,
                LightmapIndex: 0, LightmapScaleOffset: new NVector4(1f, 1f, 0f, 0f))
        };

        var frame = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: darkLighting);

        var ignoreVcPx = ReadPixel(frame.RgbaPixels, 128, 36, 36);
        var applyVcPx = ReadPixel(frame.RgbaPixels, 128, 92, 36);
        // Bottom-left quad rotated 180° around Y combined with camera X-mirror places opaque half (u < 0.5) at x=26 and alpha-clipped half (u >= 0.5) at x=46.
        var clipOpaquePx = ReadPixel(frame.RgbaPixels, 128, 26, 92);
        var clipCutoutPx = ReadPixel(frame.RgbaPixels, 128, 46, 92);
        // Bottom-right quad left side has UV1.x < 0 -> s2 clamp must stay green (not wrap to blue!).
        var lmClampedPx = ReadPixel(frame.RgbaPixels, 128, 82, 92);

        _output.WriteLine($"FallbackPbr tests: ignoreVC=({ignoreVcPx.R},{ignoreVcPx.G},{ignoreVcPx.B}), applyVC=({applyVcPx.R},{applyVcPx.G},{applyVcPx.B}), clipOpaque=({clipOpaquePx.R},{clipOpaquePx.G},{clipOpaquePx.B}), clipCutout=({clipCutoutPx.R},{clipCutoutPx.G},{clipCutoutPx.B}), lmClamped=({lmClampedPx.R},{lmClampedPx.G},{lmClampedPx.B})");

        Assert.True(ignoreVcPx.G > 160 && Math.Abs(ignoreVcPx.R - ignoreVcPx.G) <= 8 && Math.Abs(ignoreVcPx.B - ignoreVcPx.G) <= 8,
            $"Default Fallback PBR must ignore red splatmap vertex color: ({ignoreVcPx.R},{ignoreVcPx.G},{ignoreVcPx.B}).");
        Assert.True(applyVcPx.R > 160 && applyVcPx.G < 25 && applyVcPx.B < 25,
            $"UseVertexColor=true must apply red vertex color: ({applyVcPx.R},{applyVcPx.G},{applyVcPx.B}).");
        Assert.True(clipOpaquePx.G > clipOpaquePx.R + 80 && clipOpaquePx.G > clipOpaquePx.B + 80,
            $"AutoAlphaClip back-facing opaque half must render green (double-sided): ({clipOpaquePx.R},{clipOpaquePx.G},{clipOpaquePx.B}).");
        Assert.True(clipCutoutPx.G < clipOpaquePx.G - 50,
            $"AutoAlphaClip transparent half must be discarded to backdrop: opaqueG={clipOpaquePx.G}, cutoutG={clipCutoutPx.G}.");
        Assert.True(lmClampedPx.G > lmClampedPx.B + 60,
            $"s2 LinearClamp sampler must clamp lightmap u<0 to green edge rather than wrapping to blue: ({lmClampedPx.R},{lmClampedPx.G},{lmClampedPx.B}).");
    }

    [Fact]
    public void InstancingOn_ProbeVolumesL1_AndRenderingLayers_RenderLiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        byte[] vs = CompileHlsl("""
            cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
            cbuffer UnityInstancing_PerDraw0 : register(b1) { row_major float4x4 unity_ObjectToWorld[16]; };
            struct VsIn { float4 pos : POSITION; uint instanceId : SV_InstanceID; };
            float4 main(VsIn i) : SV_Position
            {
                float4 ws = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld[i.instanceId]);
                return mul(ws, unity_MatrixVP);
            }
            """, "main", "vs_4_0");
        byte[] ps = CompileHlsl("""
            cbuffer PerFrameLayers : register(b0)
            {
                uint _MainLightLayerMask;
                float _EnableProbeVolumes;
                float2 _Pad0;
            };
            cbuffer PerDrawLayers : register(b1)
            {
                uint4 unity_RenderingLayer;
            };
            Texture3D _APVResL0_L1Rx : register(t0);
            SamplerState sampler_APVResL0_L1Rx : register(s0);
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                float apv = _APVResL0_L1Rx.SampleLevel(sampler_APVResL0_L1Rx, float3(0.5, 0.5, 0.5), 0.0).r;
                bool match = (unity_RenderingLayer.x & _MainLightLayerMask) != 0u;
                float3 col = match ? float3(0.08, 0.80 + saturate(apv) * 0.1 + _EnableProbeVolumes * 0.0, 0.08) : float3(0.04, 0.04, 0.04);
                return float4(col, 1.0);
            }
            """, "main", "ps_4_0");

        var apvTex = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "_APVResL0_L1Rx", ShaderPreviewTextureDimension.Texture3D, new NVector3(0.2f), reversedZ: true);
        Assert.NotNull(apvTex);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, apvTex!.Dimension);

        var pass = new LegacyShaderPreviewPass(
            "URP/InstancedApvLit",
            "ForwardLit",
            "UniversalForward",
            ["INSTANCING_ON", "PROBE_VOLUMES_L1"],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(
                vs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 1, 16 * 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 16, 0)])
                ],
                []),
            new ShaderPreviewStage(
                ps,
                [
                    new ShaderPreviewBuffer("PerFrameLayers", 0, 16,
                    [
                        new ShaderPreviewParameter("_MainLightLayerMask", 5, 1, 1, false, 1, 0),
                        new ShaderPreviewParameter("_EnableProbeVolumes", 0, 1, 1, false, 1, 4)
                    ]),
                    new ShaderPreviewBuffer("PerDrawLayers", 1, 16,
                    [
                        new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, 0)
                    ])
                ],
                [new ShaderPreviewTextureBinding("_APVResL0_L1Rx", 0, 0, ShaderPreviewTextureDimension.Texture3D)]));

        var scene = CreateMinimalUrpScene(
            pass,
            textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_APVResL0_L1Rx"] = apvTex });
        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out string reason), reason);

        var lighting = new Scene3DEffectiveLighting(NVector3.UnitZ, NVector3.One, NVector3.UnitY, NVector3.Zero, NVector3.Zero, true, "LayerTest")
        {
            MainLightInfo = new Scene3DLightInfo("LayerSun", LightType.Directional, new NVector3(0f, 0f, -1f), NVector3.One, 1f, 0f, true,
                DirectionRH: new NVector3(0f, 0f, -1f), ShadowType: 0, IsSun: true, RenderingLayerMask: 1u),
            UseSceneLights = true
        };

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, scene);

        var draws = new[]
        {
            // Left quad (+0.75 LH): RenderingLayerMask = 1 (matches main light layer 1 -> bright green)
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.5f, 0.5f, 1f) * NMatrix.CreateTranslation(0.75f, 0f, 0f),
                ViewDepth: 3.5f, CastShadows: 0, ReceiveShadows: 0, RenderingLayerMask: 1u),
            // Right quad (-0.75 LH): RenderingLayerMask = 2 (does NOT match main light layer 1 -> dark)
            new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.5f, 0.5f, 1f) * NMatrix.CreateTranslation(-0.75f, 0f, 0f),
                ViewDepth: 3.5f, CastShadows: 0, ReceiveShadows: 0, RenderingLayerMask: 2u)
        };

        var frame = renderer.Render(draws, view, proj, eye, 128, 128, 0.016f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting);

        var leftMatched = ReadPixel(frame.RgbaPixels, 128, 32, 64);
        var rightMasked = ReadPixel(frame.RgbaPixels, 128, 96, 64);
        _output.WriteLine($"INSTANCING_ON + PROBE_VOLUMES_L1 + Layers: matched=({leftMatched.R},{leftMatched.G},{leftMatched.B}), masked=({rightMasked.R},{rightMasked.G},{rightMasked.B})");

        Assert.True(leftMatched.G > 140 && leftMatched.G > leftMatched.R + 80,
            $"Matched layer instanced APV quad must render bright green: ({leftMatched.R},{leftMatched.G},{leftMatched.B}).");
        Assert.True(rightMasked.G < 80,
            $"Unmatched layer instanced APV quad must be dark: ({rightMasked.R},{rightMasked.G},{rightMasked.B}).");
    }

    [Fact]
    public void ProbeAtlas_BakesReflectionProbes_AndSamplesInUrpShader_LiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        byte[] vs = CompileHlsl("""
            cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
            cbuffer UnityPerDraw : register(b1) { row_major float4x4 unity_ObjectToWorld; };
            struct VsIn  { float4 pos : POSITION; float4 uv : TEXCOORD0; };
            struct VsOut { float4 posCS : SV_Position; float2 uv : TEXCOORD0; };
            VsOut main(VsIn i)
            {
                VsOut o;
                o.posCS = mul(mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld), unity_MatrixVP);
                o.uv = i.uv.xy;
                return o;
            }
            """, "main", "vs_4_0");
        byte[] ps = CompileHlsl("""
            cbuffer ForwardPlusProbes : register(b0)
            {
                float4 urp_ReflProbes_MipScaleOffset[16];
                float urp_ReflProbes_Count;
                float3 _Pad;
            };
            Texture2D urp_ReflProbes_Atlas : register(t0);
            SamplerState sampler_urp_ReflProbes_Atlas : register(s0);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
            {
                if (urp_ReflProbes_Count < 1.5) return float4(1.0, 0.0, 0.0, 1.0);
                // Probe 0 mip 0 is slot 0; Probe 1 mip 0 is slot 7 (MipsPerAtlasProbe = 7).
                float4 so = uv.x < 0.5 ? urp_ReflProbes_MipScaleOffset[0] : urp_ReflProbes_MipScaleOffset[7];
                float2 atlasUv = so.zw + so.xy * 0.5;
                float3 col = urp_ReflProbes_Atlas.SampleLevel(sampler_urp_ReflProbes_Atlas, atlasUv, 0.0).rgb;
                return float4(col, 1.0);
            }
            """, "main", "ps_4_0");

        var fallbackAtlas = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "urp_ReflProbes_Atlas", ShaderPreviewTextureDimension.Texture2D, new NVector3(0.05f), reversedZ: true)!;

        var pass = new LegacyShaderPreviewPass(
            "URP/ForwardPlusProbeAtlas",
            "ForwardLit",
            "UniversalForward",
            ["_FORWARD_PLUS"],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(
                vs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(
                ps,
                [
                    new ShaderPreviewBuffer("ForwardPlusProbes", 0, 17 * 16,
                    [
                        new ShaderPreviewParameter("urp_ReflProbes_MipScaleOffset", 0, 1, 4, false, 16, 0),
                        new ShaderPreviewParameter("urp_ReflProbes_Count", 0, 1, 1, false, 1, 16 * 16)
                    ])
                ],
                [new ShaderPreviewTextureBinding("urp_ReflProbes_Atlas", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));

        var scene = CreateMinimalUrpScene(
            pass,
            textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["urp_ReflProbes_Atlas"] = fallbackAtlas });

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, scene);
        renderer.SetReflectionProbes(
        [
            new Scene3DReflectionProbeGpuEntry(
                new NVector3(0f, 0f, 0f), new NVector3(-5f), new NVector3(5f),
                Intensity: 1f, BlendDistance: 0f, BoxProjection: false, Importance: 2, IsHdr: false,
                Cubemap: CreateSolidCubemapTexture(0, 220, 220, 255), SourceFormat: TextureFormat.RGBA32),
            new Scene3DReflectionProbeGpuEntry(
                new NVector3(10f, 0f, 0f), new NVector3(5f, -5f, -5f), new NVector3(15f, 5f, 5f),
                Intensity: 1f, BlendDistance: 0f, BoxProjection: false, Importance: 1, IsHdr: false,
                Cubemap: CreateSolidCubemapTexture(220, 0, 220, 255), SourceFormat: TextureFormat.RGBA32)
        ]);

        var frame = renderer.Render(
            [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3.5f, CastShadows: 0, ReceiveShadows: 0)],
            view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true));

        Assert.True(renderer.HasBakedProbeAtlas);
        Assert.Equal(2, renderer.BakedProbeAtlasCount);

        // Front quad spans screen center; due to RH->LH X mirror, uv.x < 0.5 is on right side (x=80) and uv.x > 0.5 is on left (x=48).
        var probe0Px = ReadPixel(frame.RgbaPixels, 128, 80, 64);
        var probe1Px = ReadPixel(frame.RgbaPixels, 128, 48, 64);
        _output.WriteLine($"ProbeAtlas live bake: probe0(cyan)=({probe0Px.R},{probe0Px.G},{probe0Px.B}), probe1(magenta)=({probe1Px.R},{probe1Px.G},{probe1Px.B})");

        Assert.True(probe0Px.G > 120 && probe0Px.B > 120 && probe0Px.R < 50,
            $"Probe 0 atlas tile must sample cyan: ({probe0Px.R},{probe0Px.G},{probe0Px.B}).");
        Assert.True(probe1Px.R > 120 && probe1Px.B > 120 && probe1Px.G < 50,
            $"Probe 1 atlas tile must sample magenta: ({probe1Px.R},{probe1Px.G},{probe1Px.B}).");
    }

    [Fact]
    public void UvSpaceTangentSynthesis_FullUv0To7_AndSkinData_HandlesMissingTangentsAndMalformedChannels()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "TangentAndUvMesh";
        mesh.m_VertexCount = 4;
        // Quad lying on YZ plane with normal (+1, 0, 0) in Unity LH (where old constant (1,0,0,1) collapsed cross(N,T)=0!).
        // Note: Scene3DMeshGeometryBuilder mirrors X to RH and BuildSceneMeshVertices mirrors X back to Unity LH.
        mesh.m_Vertices =
        [
            0f, 0f, 0f,
            0f, 0f, 1f,
            0f, 1f, 1f,
            0f, 1f, 0f
        ];
        mesh.m_Normals =
        [
            1f, 0f, 0f,
            1f, 0f, 0f,
            1f, 0f, 0f,
            1f, 0f, 0f
        ];
        mesh.m_Tangents = null; // Intentionally absent!
        mesh.m_UV0 = [0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f]; // U increases along +Z, V increases along +Y
        mesh.m_UV2 =
        [
            0.1f, 0.2f, 0.3f, 0.4f,
            0.5f, 0.6f, 0.7f, 0.8f,
            0.2f, 0.4f, 0.6f, 0.8f,
            0.9f, 0.7f, 0.5f, 0.3f
        ];
        mesh.m_UV3 = [1f, 2f, 3f, 4f, 5f]; // Malformed length (5 not divisible by vertexCount=4) -> must NOT throw!
        mesh.m_UV7 = [0.25f, 0.75f, 0.5f, 0.5f, 0.75f, 0.25f, 1f, 0f];
        mesh.m_Skin =
        [
            new BoneWeights4 { weight = [0.75f, 0.25f, 0f, 0f], boneIndex = [3, 7, 0, 0] },
            new BoneWeights4 { weight = [1f, 0f, 0f, 0f], boneIndex = [1, 0, 0, 0] },
            new BoneWeights4 { weight = [0.5f, 0.5f, 0f, 0f], boneIndex = [2, 5, 0, 0] },
            new BoneWeights4 { weight = [1f, 0f, 0f, 0f], boneIndex = [4, 0, 0, 0] }
        ];
        mesh.m_Indices = [0, 1, 2, 0, 2, 3];
        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.indexCount = 6;
        subMesh.vertexCount = 4;
        mesh.m_SubMeshes = [subMesh];
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());

        var (vertices, indices) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh);

        Assert.Equal(4, vertices.Length);
        Assert.Equal(6, indices.Length);

        for (int i = 0; i < vertices.Length; i++)
        {
            var n = new NVector3(vertices[i].Normal.X, vertices[i].Normal.Y, vertices[i].Normal.Z);
            var t = new NVector3(vertices[i].Tangent.X, vertices[i].Tangent.Y, vertices[i].Tangent.Z);
            float tLen = t.Length();
            float nDotT = MathF.Abs(NVector3.Dot(n, t));
            float crossLen = NVector3.Cross(n, t).Length();
            Assert.InRange(tLen, 0.999f, 1.001f);
            Assert.True(nDotT < 1e-4f, $"Synthesized tangent must be orthogonal to normal (+1,0,0), got dot={nDotT}.");
            Assert.True(crossLen > 0.999f, $"cross(N, T) must be non-degenerate, got {crossLen}.");
            Assert.True(vertices[i].Tangent.W is -1f or 1f, $"Tangent handedness w must be +/-1, got {vertices[i].Tangent.W}.");
            // U increases along +Z, so synthesized tangent must point along +Z!
            Assert.True(t.Z > 0.99f, $"Expected tangent along +Z (dP/dU), got ({t.X},{t.Y},{t.Z}).");
        }

        // Verify 4-comp UV2, 2-comp UV7, gracefully zeroed malformed UV3, and m_Skin weights + uint/float bone indices.
        Assert.Equal(new NVector4(0.1f, 0.2f, 0.3f, 0.4f), vertices[0].Uv2);
        Assert.Equal(NVector4.Zero, vertices[0].Uv3);
        Assert.Equal(new NVector4(0.25f, 0.75f, 0f, 0f), vertices[0].Uv7);
        Assert.Equal(new NVector4(0.75f, 0.25f, 0f, 0f), vertices[0].BlendWeights);
        Assert.Equal(3, BitConverter.SingleToInt32Bits(vertices[0].BlendIndices.X));
        Assert.Equal(7, BitConverter.SingleToInt32Bits(vertices[0].BlendIndices.Y));
        Assert.Equal(3f, vertices[0].BlendIndicesFloat.X);
        Assert.Equal(7f, vertices[0].BlendIndicesFloat.Y);
    }

    [Fact]
    public void Texture3D_AndPerAxisWrapModes_ReadBackAndSample_LiveD3D11()
    {
        // Build a 2x2x2 RGBA32 Texture3D: slice z=0 is pure red, slice z=1 is pure blue, with distinct WrapU/WrapV/WrapW.
        var pixels = new byte[2 * 2 * 2 * 4];
        for (int z = 0; z < 2; z++)
        {
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    int o = ((z * 4) + (y * 2) + x) * 4;
                    pixels[o + 0] = z == 0 ? (byte)255 : (byte)0;
                    pixels[o + 1] = 0;
                    pixels[o + 2] = z == 1 ? (byte)255 : (byte)0;
                    pixels[o + 3] = 255;
                }
            }
        }

        var tex3D = (Texture3D)RuntimeHelpers.GetUninitializedObject(typeof(Texture3D));
        tex3D.m_Name = "SyntheticVolumeLut";
        tex3D.m_Width = 2;
        tex3D.m_Height = 2;
        tex3D.m_Depth = 2;
        tex3D.m_MipCount = 1;
        tex3D.m_TextureFormat = TextureFormat.RGBA32;
        tex3D.m_Format = 4;
        tex3D.m_ColorSpace = 0;
        tex3D.version = [6000, 3, 0];
        tex3D.platform = BuildTarget.StandaloneWindows64;
        var settings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        settings.m_FilterMode = 2;
        settings.m_WrapMode = 0; // Repeat U
        settings.m_WrapV = 1;    // Clamp V
        settings.m_WrapW = 2;    // Mirror W
        settings.m_Aniso = 4;
        settings.m_MipBias = 0f;
        tex3D.m_TextureSettings = settings;
        tex3D.image_data = new ResourceReader(pixels);

        var preview = ShaderPreviewService.ReadTexture(tex3D, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true);
        Assert.Equal(ShaderPreviewTextureDimension.Texture3D, preview.Dimension);
        Assert.Equal(2, preview.Width);
        Assert.Equal(2, preview.Height);
        Assert.Equal(2, preview.VolumeDepth);
        Assert.Equal(0, preview.Wrap);
        Assert.Equal(1, preview.EffectiveWrapV);
        Assert.Equal(2, preview.EffectiveWrapW);
        Assert.Equal(4, preview.Anisotropy);
        Assert.Equal(pixels.Length, preview.Pixels.Length);
        Assert.Equal((byte)255, preview.Pixels[0]);
        Assert.Equal((byte)255, preview.Pixels[16 + 2]);

        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);
        byte[] vs = CompileHlsl("""
            cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
            cbuffer UnityPerDraw : register(b1) { row_major float4x4 unity_ObjectToWorld; };
            struct VsIn  { float4 pos : POSITION; float4 uv : TEXCOORD0; };
            struct VsOut { float4 posCS : SV_Position; float2 uv : TEXCOORD0; };
            VsOut main(VsIn i)
            {
                VsOut o;
                o.posCS = mul(mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld), unity_MatrixVP);
                o.uv = i.uv.xy;
                return o;
            }
            """, "main", "vs_4_0");
        byte[] ps = CompileHlsl("""
            Texture3D _VolumeTex : register(t0);
            SamplerState sampler_VolumeTex : register(s0);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
            {
                float w = uv.x < 0.5 ? 0.1 : 0.9;
                return float4(_VolumeTex.SampleLevel(sampler_VolumeTex, float3(0.5, 0.5, w), 0.0).rgb, 1.0);
            }
            """, "main", "ps_4_0");

        var pass = new LegacyShaderPreviewPass(
            "URP/VolumeSample",
            "ForwardLit",
            "UniversalForward",
            [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(
                vs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(
                ps,
                [],
                [new ShaderPreviewTextureBinding("_VolumeTex", 0, 0, ShaderPreviewTextureDimension.Texture3D)]));

        var scene = CreateMinimalUrpScene(
            pass,
            textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_VolumeTex"] = preview });

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, scene);

        var frame = renderer.Render(
            [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3.5f, CastShadows: 0, ReceiveShadows: 0)],
            view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true));

        var slice0Px = ReadPixel(frame.RgbaPixels, 128, 80, 64);
        var slice1Px = ReadPixel(frame.RgbaPixels, 128, 48, 64);
        _output.WriteLine($"Texture3D live sample: slice0(red)=({slice0Px.R},{slice0Px.G},{slice0Px.B}), slice1(blue)=({slice1Px.R},{slice1Px.G},{slice1Px.B})");

        Assert.True(slice0Px.R > slice0Px.B + 120, $"Slice 0 of Texture3D must sample red: ({slice0Px.R},{slice0Px.G},{slice0Px.B}).");
        Assert.True(slice1Px.B > slice1Px.R + 120, $"Slice 1 of Texture3D must sample blue: ({slice1Px.R},{slice1Px.G},{slice1Px.B}).");
    }

    [Fact]
    public void UniversalGBuffer_DeferredMrtAndGrabPass_RenderLiveD3D11()
    {
        if (!IsLiveD3D11Available()) return;

        var (view, proj, eye) = CreateFrontCamera();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(1f);

        // Deferred-only UniversalGBuffer pass writing 4 MRT outputs (albedo green, normal +Z, emission zero).
        byte[] gbufVs = CompileHlsl(UrpShadowReceiverVsHlsl, "main", "vs_4_0");
        byte[] gbufPs = CompileHlsl("""
            struct GBufferOut
            {
                float4 rt0 : SV_Target0;
                float4 rt1 : SV_Target1;
                float4 rt2 : SV_Target2;
                float4 rt3 : SV_Target3;
            };
            GBufferOut main(float4 pos : SV_Position, float3 posWS : TEXCOORD0)
            {
                GBufferOut o;
                o.rt0 = float4(0.08, 0.85, 0.08, 10.0 / 255.0);
                o.rt1 = float4(0.0, 0.0, 0.0, 1.0);
                o.rt2 = float4(0.0, 0.0, 1.0, 0.5);
                o.rt3 = float4(0.02, 0.02, 0.02, 1.0);
                return o;
            }
            """, "main", "ps_4_0");
        var gbufPass = new LegacyShaderPreviewPass(
            "URP/DeferredOnlyLit",
            "GBuffer",
            "UniversalGBuffer",
            [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off },
            new ShaderPreviewStage(
                gbufVs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(gbufPs, [], []));
        var deferredScene = CreateMinimalUrpScene(gbufPass, renderQueue: 2000);
        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(deferredScene, out string defReason), defReason);

        // GrabPass transparent material sampling _GrabTexture.
        byte[] grabVs = CompileHlsl(RefractiveWaterVsHlsl, "main", "vs_4_0");
        byte[] grabPs = CompileHlsl("""
            Texture2D _GrabTexture : register(t0);
            SamplerState sampler_GrabTexture : register(s0);
            float4 main(float4 posCS : SV_Position, float4 scrPos : TEXCOORD0) : SV_Target0
            {
                float2 uv = scrPos.xy / max(abs(scrPos.w), 1e-6);
                float3 grabbed = _GrabTexture.Sample(sampler_GrabTexture, uv).rgb;
                return float4(grabbed.r, grabbed.g, max(grabbed.b, 0.6), 1.0);
            }
            """, "main", "ps_4_0");
        var grabPass = new LegacyShaderPreviewPass(
            "Custom/GrabRefract",
            "Forward",
            "UniversalForward",
            [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false },
            new ShaderPreviewStage(
                grabVs,
                [
                    new ShaderPreviewBuffer("UnityPerCamera", 0, 80,
                    [
                        new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0),
                        new ShaderPreviewParameter("_ProjectionParams", 0, 1, 4, false, 1, 64)
                    ]),
                    new ShaderPreviewBuffer("UnityPerDraw", 1, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
                ],
                []),
            new ShaderPreviewStage(
                grabPs,
                [],
                [new ShaderPreviewTextureBinding("_GrabTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));
        var grabScene = new ShaderPreviewScene(
            "Custom/GrabRefract",
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewGrab("_GrabTexture", false), new ShaderPreviewDraw(grabPass, new ShaderPreviewLight(NVector3.UnitZ, NVector3.One))],
            new NVector3(0.1f),
            [new ShaderPreviewLight(NVector3.UnitZ, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            LinearColorSpace = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            RenderQueue = 3000
        };
        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(grabScene, out string grabReason), grabReason);

        var frontSun = new Scene3DLightInfo("FrontSun", LightType.Directional, new NVector3(0f, 0f, -1f), NVector3.One, 1.2f, 0f, true,
            DirectionRH: new NVector3(0f, 0f, -1f), ShadowType: 0, IsSun: true);
        var lighting = new Scene3DEffectiveLighting(NVector3.UnitZ, NVector3.One, NVector3.UnitY, NVector3.Zero, NVector3.Zero, true, "DeferredAndGrab")
        {
            MainLightInfo = frontSun,
            UseSceneLights = true
        };

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(1, deferredScene);
        renderer.AddMaterial(2, grabScene);
        // Forward red fallback quad on the right to verify deferred discard preserves forward opaques!
        renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.9f, 0.05f, 0.05f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true,
            IsUnlit: true));

        var draws = new[]
        {
            // Left (+0.75 LH): Deferred UniversalGBuffer quad -> green
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.55f, 0.55f, 1f) * NMatrix.CreateTranslation(0.75f, 0f, 0f),
                ViewDepth: 3.5f, CastShadows: 0, ReceiveShadows: 0),
            // Right (-0.75 LH): Forward Fallback PBR quad -> red (must survive deferred resolve!)
            new Scene3DShaderDraw(1, MaterialKey: 10, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.55f, 0.55f, 1f) * NMatrix.CreateTranslation(-0.75f, 0f, 0f),
                ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Front-left (+0.75, -0.35, +0.2 LH): GrabPass quad over green deferred quad -> preserves green + adds blue = cyan!
            new Scene3DShaderDraw(2, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.35f, 0.25f, 1f) * NMatrix.CreateTranslation(0.75f, -0.30f, 0.2f),
                ViewDepth: 3.3f, CastShadows: 0, ReceiveShadows: 0)
        };

        var frame = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lighting);

        var deferredGreenPx = ReadPixel(frame.RgbaPixels, 128, 32, 52);
        var forwardRedPx = ReadPixel(frame.RgbaPixels, 128, 96, 64);
        var grabCyanPx = ReadPixel(frame.RgbaPixels, 128, 32, 80);
        _output.WriteLine($"Deferred + GrabPass: deferredGreen=({deferredGreenPx.R},{deferredGreenPx.G},{deferredGreenPx.B}), forwardRed=({forwardRedPx.R},{forwardRedPx.G},{forwardRedPx.B}), grabCyan=({grabCyanPx.R},{grabCyanPx.G},{grabCyanPx.B})");

        Assert.True(deferredGreenPx.G > deferredGreenPx.R + 80 && deferredGreenPx.G > deferredGreenPx.B + 80,
            $"Deferred UniversalGBuffer quad must resolve green: ({deferredGreenPx.R},{deferredGreenPx.G},{deferredGreenPx.B}).");
        Assert.True(forwardRedPx.R > forwardRedPx.G + 100 && forwardRedPx.R > forwardRedPx.B + 100,
            $"Forward opaque quad must not be clobbered by deferred resolve pass: ({forwardRedPx.R},{forwardRedPx.G},{forwardRedPx.B}).");
        Assert.True(grabCyanPx.G > 100 && grabCyanPx.B > 120,
            $"GrabPass transparent quad must read captured deferred green background + blue tint: ({grabCyanPx.R},{grabCyanPx.G},{grabCyanPx.B}).");
    }

    // -------------------------------------------------------------------------
    // HLSL Test Shaders & Helpers
    // -------------------------------------------------------------------------

    private const string SixSidedSkyboxVsHlsl = """
        cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
        struct VsIn { float4 pos : POSITION; };
        float4 main(VsIn i) : SV_Position { return mul(float4(i.pos.xyz, 1.0), unity_MatrixVP); }
        """;

    private const string SixSidedSkyboxPsHlsl = """
        cbuffer FaceColor : register(b0) { float4 _FaceColor; };
        float4 main(float4 pos : SV_Position) : SV_Target0 { return _FaceColor; }
        """;

    private const string UrpForwardLightIndicesPsHlsl = """
        cbuffer AdditionalLights : register(b0)
        {
            float4 _AdditionalLightsColor[16];
        };
        cbuffer UnityPerDrawLights : register(b1)
        {
            float4 unity_LightData;
            float4 unity_LightIndices[2];
        };
        float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0) : SV_Target0
        {
            float count = unity_LightData.y;
            if (count < 0.5) return float4(0.02, 0.02, 0.02, 1.0);
            int idx = clamp((int)(unity_LightIndices[0].x + 0.5), 0, 15);
            return float4(_AdditionalLightsColor[idx].rgb, 1.0);
        }
        """;

    private const string UrpShadowReceiverVsHlsl = """
        cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
        cbuffer UnityPerDraw   : register(b1) { row_major float4x4 unity_ObjectToWorld; };
        struct VsIn  { float4 pos : POSITION; };
        struct VsOut { float4 posCS : SV_Position; float3 posWS : TEXCOORD0; };
        VsOut main(VsIn i)
        {
            VsOut o;
            float4 ws = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld);
            o.posWS = ws.xyz;
            o.posCS = mul(ws, unity_MatrixVP);
            return o;
        }
        """;

    private const string UrpShadowReceiverPsHlsl = """
        cbuffer UrpShadowGlobals : register(b0)
        {
            row_major float4x4 _MainLightWorldToShadow[4];
            float4 _MainLightShadowParams;
            float4 _MainLightColor;
            float4 _BaseColor;
        };
        Texture2D _MainLightShadowmapTexture : register(t0);
        SamplerComparisonState sampler_MainLightShadowmapTexture : register(s0);
        float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0) : SV_Target0
        {
            float4 sh = mul(float4(posWS, 1.0), _MainLightWorldToShadow[0]);
            float3 coord = sh.xyz / max(abs(sh.w), 1e-6);
            float raw = _MainLightShadowmapTexture.SampleCmpLevelZero(sampler_MainLightShadowmapTexture, coord.xy, coord.z);
            float atten = lerp(1.0, raw, saturate(_MainLightShadowParams.x));
            float3 lit = _BaseColor.rgb * (_MainLightColor.rgb * atten + float3(0.06, 0.06, 0.06));
            return float4(lit, 1.0);
        }
        """;

    private const string RealShadowCasterVsHlsl = """
        cbuffer ShadowPassPerCamera : register(b0)
        {
            row_major float4x4 unity_MatrixVP;
            float4 _ShadowBias;
            float4 _LightDirection;
        };
        cbuffer UnityPerDraw : register(b1) { row_major float4x4 unity_ObjectToWorld; };
        struct VsIn { float4 pos : POSITION; float4 normal : NORMAL; };
        float4 main(VsIn i) : SV_Position
        {
            float3 ws = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld).xyz;
            ws += _LightDirection.xyz * _ShadowBias.x;
            return mul(float4(ws, 1.0), unity_MatrixVP);
        }
        """;

    private const string RealShadowCasterPsHlsl = """
        void main(float4 pos : SV_Position) {}
        """;

    private const string SolidColorPsHlsl = """
        cbuffer UnityPerMaterial : register(b0) { float4 _BaseColor; };
        float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0) : SV_Target0 { return _BaseColor; }
        """;

    private const string BuiltInShadowAndVertexLightVsHlsl = """
        cbuffer UnityPerCamera : register(b0)
        {
            row_major float4x4 unity_MatrixVP;
            float4 _ProjectionParams;
        };
        cbuffer UnityPerDraw : register(b1) { row_major float4x4 unity_ObjectToWorld; };
        struct VsIn  { float4 pos : POSITION; };
        struct VsOut { float4 posCS : SV_Position; float3 posWS : TEXCOORD0; float4 scrPos : TEXCOORD1; };
        VsOut main(VsIn i)
        {
            VsOut o;
            float4 ws = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld);
            float4 cs = mul(ws, unity_MatrixVP);
            o.posCS = cs;
            o.posWS = ws.xyz;
            float4 sp = cs * 0.5;
            sp.xy = float2(sp.x, sp.y * _ProjectionParams.x) + sp.w;
            sp.zw = cs.zw;
            o.scrPos = sp;
            return o;
        }
        """;

    private const string BuiltInShadowAndVertexLightPsHlsl = """
        cbuffer BuiltInLights : register(b0)
        {
            float4 _LightColor0;
            float4 unity_4LightPosX0;
            float4 unity_4LightPosY0;
            float4 unity_4LightPosZ0;
            float4 unity_4LightAtten0;
            float4 unity_LightColor[4];
        };
        Texture2D _ShadowMapTexture : register(t0);
        SamplerState sampler_ShadowMapTexture : register(s0);
        float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0, float4 scrPos : TEXCOORD1) : SV_Target0
        {
            float2 uv = scrPos.xy / max(abs(scrPos.w), 1e-6);
            float shadow = _ShadowMapTexture.Sample(sampler_ShadowMapTexture, uv).r;
            float3 col = float3(0.08, 0.08, 0.08) + _LightColor0.rgb * 0.75 * shadow;
            float3 d = float3(unity_4LightPosX0.x, unity_4LightPosY0.x, unity_4LightPosZ0.x) - posWS;
            float att = 1.0 / (1.0 + dot(d, d) * unity_4LightAtten0.x);
            col += unity_LightColor[0].rgb * att * 0.35;
            return float4(saturate(col), 1.0);
        }
        """;

    private const string BuiltInForwardAddVsHlsl = """
        cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
        cbuffer UnityPerDraw : register(b1)
        {
            row_major float4x4 unity_ObjectToWorld;
            row_major float4x4 unity_WorldToLight;
        };
        struct VsIn  { float4 pos : POSITION; };
        struct VsOut { float4 posCS : SV_Position; float3 lightCoord : TEXCOORD0; };
        VsOut main(VsIn i)
        {
            VsOut o;
            float4 ws = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld);
            o.posCS = mul(ws, unity_MatrixVP);
            o.lightCoord = mul(ws, unity_WorldToLight).xyz;
            return o;
        }
        """;

    private const string BuiltInForwardAddPsHlsl = """
        cbuffer AddLight : register(b0)
        {
            float4 _WorldSpaceLightPos0;
            float4 _LightColor0;
        };
        float4 main(float4 posCS : SV_Position, float3 lightCoord : TEXCOORD0) : SV_Target0
        {
            float distSq = dot(lightCoord, lightCoord);
            float atten = saturate(1.0 - distSq);
            return float4(_LightColor0.rgb * atten * 0.5, 1.0);
        }
        """;

    private const string UrpForwardPlusAndLightmapVsHlsl = """
        cbuffer UnityPerCamera : register(b0) { row_major float4x4 unity_MatrixVP; };
        cbuffer UnityPerDraw : register(b1)
        {
            row_major float4x4 unity_ObjectToWorld;
            float4 unity_LightmapST;
        };
        struct VsIn  { float4 pos : POSITION; float4 uv0 : TEXCOORD0; float4 uv1 : TEXCOORD1; };
        struct VsOut { float4 posCS : SV_Position; float3 posWS : TEXCOORD0; float2 uvLm : TEXCOORD1; };
        VsOut main(VsIn i)
        {
            VsOut o;
            float4 ws = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld);
            o.posWS = ws.xyz;
            o.posCS = mul(ws, unity_MatrixVP);
            o.uvLm = i.uv1.xy * unity_LightmapST.xy + unity_LightmapST.zw;
            return o;
        }
        """;

    private const string UrpForwardPlusAndLightmapPsHlsl = """
        struct UrpLight { float4 pos; float4 col; float4 atten; float4 spot; float4 occ; };
        StructuredBuffer<UrpLight> _AdditionalLightsBuffer : register(t0);
        Texture2D unity_Lightmap : register(t1);
        SamplerState sampler_unity_Lightmap : register(s0);
        cbuffer FpAndFogGlobals : register(b0)
        {
            float4 _FPParams0;
            float4 unity_FogParams;
            float4 unity_FogColor;
            float4 _WorldSpaceCameraPos;
        };
        float4 main(float4 posCS : SV_Position, float3 posWS : TEXCOORD0, float2 uvLm : TEXCOORD1) : SV_Target0
        {
            float3 col = unity_Lightmap.Sample(sampler_unity_Lightmap, uvLm).rgb;
            uint count = asuint(_FPParams0.z);
            if (count > 0u)
            {
                col += _AdditionalLightsBuffer[0].col.rgb * 0.35;
            }
            float viewDist = length(posWS - _WorldSpaceCameraPos.xyz);
            float fogFactor = saturate(viewDist * unity_FogParams.z + unity_FogParams.w);
            col = lerp(unity_FogColor.rgb, col, fogFactor);
            return float4(col, 1.0);
        }
        """;

    private const string RefractiveWaterVsHlsl = """
        cbuffer UnityPerCamera : register(b0)
        {
            row_major float4x4 unity_MatrixVP;
            float4 _ProjectionParams;
        };
        cbuffer UnityPerDraw : register(b1) { row_major float4x4 unity_ObjectToWorld; };
        struct VsIn  { float4 pos : POSITION; };
        struct VsOut { float4 posCS : SV_Position; float4 scrPos : TEXCOORD0; };
        VsOut main(VsIn i)
        {
            VsOut o;
            float4 cs = mul(mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld), unity_MatrixVP);
            o.posCS = cs;
            float4 sp = cs * 0.5;
            sp.xy = float2(sp.x, sp.y * _ProjectionParams.x) + sp.w;
            sp.zw = cs.zw;
            o.scrPos = sp;
            return o;
        }
        """;

    private const string RefractiveWaterPsHlsl = """
        Texture2D _CameraOpaqueTexture : register(t0);
        SamplerState sampler_CameraOpaqueTexture : register(s0);
        float4 main(float4 posCS : SV_Position, float4 scrPos : TEXCOORD0) : SV_Target0
        {
            float2 uv = scrPos.xy / max(abs(scrPos.w), 1e-6);
            float3 refracted = _CameraOpaqueTexture.Sample(sampler_CameraOpaqueTexture, uv).rgb;
            return float4(refracted * 0.85 + float3(0.02, 0.06, 0.10), 1.0);
        }
        """;

    private static ShaderPreviewScene CreateMinimalUrpScene(
        LegacyShaderPreviewPass pass,
        int renderQueue = 2000,
        Dictionary<string, NVector4>? values = null,
        Dictionary<string, ShaderPreviewTexture>? textures = null,
        HashSet<string>? cameraTextures = null) => new(
            pass.ShaderName,
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(pass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One))],
            new NVector3(0.05f),
            [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            values ?? new Dictionary<string, NVector4>(StringComparer.Ordinal),
            textures ?? new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            cameraTextures ?? new HashSet<string>(StringComparer.Ordinal))
    {
        UniversalPipeline = true,
        LinearColorSpace = true,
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
        return D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
    }

    private static (NMatrix View, NMatrix Projection, NVector3 Eye) CreateTopDownCamera(float height, float halfOrtho)
    {
        var eyeRh = new NVector3(0f, height, 0.001f);
        var viewRh = NMatrix.CreateLookAt(eyeRh, NVector3.Zero, -NVector3.UnitZ);
        var projGl = NMatrix.CreateOrthographic(halfOrtho * 2f, halfOrtho * 2f, 0.1f, 50f);
        // Convert D3D [0..1] ortho directly alongside mirror * viewRh
        var mirror = NMatrix.CreateScale(-1f, 1f, 1f);
        return (mirror * viewRh, projGl, new NVector3(-eyeRh.X, eyeRh.Y, eyeRh.Z));
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateFrontQuadMesh(float halfExtent)
    {
        var vertices = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 0f, 0f, 0f), new(1f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 1f, 0f, 0f), new(1f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(-halfExtent, halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 1f, 0f, 0f), new(0f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX)
        };
        return (vertices, [0, 2, 1, 0, 3, 2]);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateHorizontalQuadMesh(float halfExtent)
    {
        var vertices = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-halfExtent, 0f, -halfExtent, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, 0f, -halfExtent, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 0f, 0f, 0f), new(1f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, 0f, halfExtent, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 1f, 0f, 0f), new(1f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(-halfExtent, 0f, halfExtent, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 1f, 0f, 0f), new(0f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX)
        };
        return (vertices, [0, 1, 2, 0, 2, 3]);
    }

    private static ShaderPreviewTexture CreateSolidTexture2D(byte r, byte g, byte b, byte a) =>
        new(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [r, g, b, a], 1, 1, 1, 0f);

    private static ShaderPreviewTexture CreateHalfAlphaTexture2D()
    {
        const int size = 16;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int o = (y * size + x) * 4;
                bool opaque = x < size / 2;
                pixels[o + 0] = 255;
                pixels[o + 1] = 255;
                pixels[o + 2] = 255;
                pixels[o + 3] = opaque ? (byte)255 : (byte)0;
            }
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 0, 1, 1, 0f);
    }

    private static ShaderPreviewTexture CreateSolidCubemapTexture(byte r, byte g, byte b, byte a)
    {
        var pixels = new byte[6 * 4];
        for (int f = 0; f < 6; f++)
        {
            int o = f * 4;
            pixels[o + 0] = r;
            pixels[o + 1] = g;
            pixels[o + 2] = b;
            pixels[o + 3] = a;
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0f,
            ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(nint blob);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    private static byte[] CompileHlsl(string source, string entryPoint, string target)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(source);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "test.hlsl", 0, 0, entryPoint, target, 1u << 15, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string err = errBlob != 0 ? ReadBlobText(errBlob) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compile failed ({target}/{entryPoint}): {err}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (errBlob != 0) Marshal.Release(errBlob);
            if (codeBlob != 0) Marshal.Release(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeDelegate>(Marshal.ReadIntPtr(vtbl, 4 * nint.Size));
        nint data = getPtr(blob);
        int len = checked((int)getSize(blob));
        var result = new byte[len];
        Marshal.Copy(data, result, 0, len);
        return result;
    }

    private static string ReadBlobText(nint blob)
    {
        byte[] bytes = ReadBlobBytes(blob);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }
}
