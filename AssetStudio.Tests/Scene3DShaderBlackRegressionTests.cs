#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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

public sealed class Scene3DShaderBlackRegressionTests(ITestOutputHelper output)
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
    public void RealUnity6Fixtures_RenderNonBlackLitRgbInSceneRenderer()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 regression test: Direct3D 11 device unavailable.");
            return;
        }

        string[] fixturePaths =
        [
            "6000.3/fixture/StandaloneWindows64/lz4/fixture",
            "6000.5/fixture/StandaloneWindows64/lz4/fixture",
            "6000.5/player-mono/sharedassets0.assets"
        ];

        int verifiedMaterials = 0;
        var (sphereVerts, sphereIndices) = CreateLitSphereMesh();
        var (view, proj, eye) = CreateFrontCamera();

        foreach (string rel in fixturePaths)
        {
            string fullPath = UnityFixtureCorpus.File(rel);
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(fullPath);

            var materials = manager.ProjectIndex.GetHandles()
                .Where(static h => h.Type == ClassIDType.Material)
                .Select(h => manager.ResolveHandle(h) as Material)
                .Where(static m => m != null)
                .Cast<Material>()
                .ToArray();

            Assert.NotEmpty(materials);
            foreach (var material in materials)
            {
                if (!material.m_Shader.TryGet(out var shader))
                {
                    continue;
                }

                var scene = ShaderPreviewService.PrepareForScene3D(
                    shader,
                    material,
                    static (_, _) => { },
                    manager.ResolveHandle,
                    CancellationToken.None,
                    pipelineRegistry: RenderPipelineRegistry.Default);

                if (scene.Geometry == ShaderPreviewGeometry.Skybox)
                {
                    continue;
                }

                Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(scene, out string reason),
                    $"{rel}/{material.m_Name}: expected SupportsSceneRendering=true, got: {reason}");
                Assert.False(scene.IsAnimated, $"{rel}/{material.m_Name}: static fixture material must not be marked animated.");

                using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
                renderer.AddMaterial(1, scene);
                renderer.AddMesh(1, sphereVerts, sphereIndices);

                var frame = renderer.Render(
                    [new Scene3DShaderDraw(0, 1, 1, NMatrix.Identity, 3.5f)],
                    view, proj, eye, 128, 128, 0f, CancellationToken.None);

                Assert.Contains(0, frame.RenderedItemIndices);
                var stats = MeasureRenderedPixels(frame);
                _output.WriteLine($"{rel} / {material.m_Name}: covered={stats.Covered}, pureBlack={stats.PureBlack}, avgRGB=({stats.AvgR:F1},{stats.AvgG:F1},{stats.AvgB:F1}), maxRGB=({stats.MaxR},{stats.MaxG},{stats.MaxB})");

                Assert.True(stats.Covered > 500, $"{rel}/{material.m_Name}: expected >500 covered pixels, got {stats.Covered}.");
                Assert.True(stats.MaxR > 40 || stats.MaxG > 40 || stats.MaxB > 40,
                    $"{rel}/{material.m_Name}: rendered pitch black (maxRGB=({stats.MaxR},{stats.MaxG},{stats.MaxB})).");
                Assert.True(stats.AvgR + stats.AvgG + stats.AvgB > 60.0,
                    $"{rel}/{material.m_Name}: average RGB too dark ({stats.AvgR:F1},{stats.AvgG:F1},{stats.AvgB:F1}).");
                verifiedMaterials++;
            }
        }

        Assert.True(verifiedMaterials >= 4, $"Expected at least 4 verified Unity 6 fixture materials, got {verifiedMaterials}.");
    }

    [Fact]
    public void UrpLit6000_3_LightLayers_ClusterLoop_HalfParams_ScreenSpaceShadow_AndTexture2DArray_RendersLitNonBlackOnD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 URP regression test: Direct3D 11 device unavailable.");
            return;
        }

        byte[] vs = RegressionDxbc.BuildWorldAndVpTransformVs();
        byte[] ps = RegressionDxbc.BuildUrp6000_3RegressionPs(readTime: false);

        var passDef = new SyntheticPassDef(
            PassName: "ForwardLit",
            Mode: "UniversalForward",
            State: new ShaderPreviewState(),
            VertexVariants:
            [
                ([], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))
            ],
            PixelVariants:
            [
                ([], new ShaderPreviewStage(
                    ps,
                    RegressionDxbc.Urp6000_3PixelBuffers(),
                    RegressionDxbc.Urp6000_3PixelTextures())
                {
                    StructuredBuffers = [new ShaderPreviewStructuredBufferBinding("_AdditionalLightsBuffer", Slot: 2)]
                })
            ]);

        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);

        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [subShader],
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.18f, 0.72f, 0.96f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(
            reader,
            pipelineRegistry: RenderPipelineRegistry.Default,
            sceneCameraTextures: true);

        Assert.Equal(RenderPipelineKind.Urp, scene.PipelineKind);
        Assert.False(scene.IsAnimated, "Static URP shader declaring UnityPerFrame._TimeParameters must NOT be animated.");
        Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(scene, out string reason), reason);

        // Verify _ScreenSpaceShadowmapTexture defaulted to non-comparison white so regular SM5 sample() returns 1.0.
        Assert.True(scene.Textures.TryGetValue("_ScreenSpaceShadowmapTexture", out var screenSpaceShadow));
        Assert.False(screenSpaceShadow.Comparison);
        Assert.Equal([255, 255, 255, 255], screenSpaceShadow.Pixels[..4]);

        // Verify Texture2DArray default binds cleanly even if forced to ArraySize == 1.
        Assert.True(scene.Textures.TryGetValue("_LightCookieArray", out var cookieArray));
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, cookieArray.Dimension);
        var singleSliceTextures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures, StringComparer.Ordinal)
        {
            ["_LightCookieArray"] = new ShaderPreviewTexture(
                1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255],
                1, 0, 1, 0f, ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2DArray)
        };
        var singleSliceScene = scene with { Textures = singleSliceTextures };

        var (sphereVerts, sphereIndices) = CreateLitSphereMesh();
        var (view, proj, eye) = CreateFrontCamera();

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, singleSliceScene);
        renderer.AddMesh(1, sphereVerts, sphereIndices);

        var frame = renderer.Render(
            [new Scene3DShaderDraw(0, 1, 1, NMatrix.Identity, 3.5f)],
            view, proj, eye, 128, 128, 0f, CancellationToken.None);

        Assert.Contains(0, frame.RenderedItemIndices);
        var stats = MeasureRenderedPixels(frame);
        _output.WriteLine($"URP 6000.3 regression sphere: covered={stats.Covered}, pureBlack={stats.PureBlack}, avgRGB=({stats.AvgR:F1},{stats.AvgG:F1},{stats.AvgB:F1}), maxRGB=({stats.MaxR},{stats.MaxG},{stats.MaxB})");

        Assert.True(stats.Covered > 1500, $"Expected >1500 covered sphere pixels, got {stats.Covered}.");
        Assert.Equal(0, stats.PureBlack);
        Assert.True(stats.MaxB > 120, $"Expected bright lit blue channel (>120), got maxRGB=({stats.MaxR},{stats.MaxG},{stats.MaxB}).");
        Assert.True(stats.AvgB > stats.AvgR + 20.0, $"Expected cyan-blue albedo dominance, got avgRGB=({stats.AvgR:F1},{stats.AvgG:F1},{stats.AvgB:F1}).");
    }

    [Fact]
    public void UrpHybridSubShaderPriority_AndKeywordVariantSelection_AvoidsBrokenVariants()
    {
        byte[] vs = RegressionDxbc.BuildWorldAndVpTransformVs();
        byte[] ps = RegressionDxbc.BuildUrp6000_3RegressionPs(readTime: false);

        var urpPass = new SyntheticPassDef(
            PassName: "ForwardLit",
            Mode: "UniversalForward",
            State: new ShaderPreviewState(),
            VertexVariants:
            [
                (["_NORMALMAP"], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), [])),
                (["_NORMALMAP", "INSTANCING_ON"], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), [])),
                (["_NORMALMAP", "_CLUSTER_LIGHT_LOOP", "_LIGHT_LAYERS"], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), [])),
                (["_NORMALMAP", "LIGHTMAP_ON"], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))
            ],
            PixelVariants:
            [
                (["_NORMALMAP"], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures())),
                (["_NORMALMAP", "_EMISSION"], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures())),
                (["_NORMALMAP", "_CLUSTER_LIGHT_LOOP", "_LIGHT_LAYERS"], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures())),
                (["_NORMALMAP", "_MAIN_LIGHT_SHADOWS_CASCADE"], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures())),
                (["_NORMALMAP", "LIGHTMAP_ON"], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures()))
            ]);

        var builtInFallbackPass = new SyntheticPassDef(
            PassName: "FORWARD",
            Mode: "ForwardBase",
            State: new ShaderPreviewState(),
            VertexVariants: [([], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))],
            PixelVariants: [([], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures()))]);

        var urpSubShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [urpPass]);
        var builtInSubShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            "",
            [builtInFallbackPass]);

        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [urpSubShader, builtInSubShader],
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.8f, 0.6f, 0.2f, 1.0f),
                ["_EmissionColor"] = new(1.0f, 0.5f, 0.0f, 1.0f)
            });

        // Serialized Material has INSTANCING_ON and LIGHTMAP_ON in m_ValidKeywords, and non-zero _EmissionColor WITHOUT _EMISSION enabled.
        var material = CreateSyntheticMaterial(
            validKeywords: ["_NORMALMAP", "INSTANCING_ON", "LIGHTMAP_ON"],
            colors: new Dictionary<string, Color>
            {
                ["_BaseColor"] = new(0.8f, 0.6f, 0.2f, 1.0f),
                ["_EmissionColor"] = new(1.0f, 0.5f, 0.0f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(
            reader,
            material: material,
            pipelineRegistry: RenderPipelineRegistry.Default,
            sceneCameraTextures: true);

        Assert.Equal(RenderPipelineKind.Urp, scene.PipelineKind);
        Assert.Same(UrpRenderPipelineProvider.Instance, scene.PipelineProvider);
        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Equal("UniversalForward", draw.Pass.LightMode);
        Assert.Contains("_NORMALMAP", draw.Pass.Keywords);
        Assert.DoesNotContain("INSTANCING_ON", draw.Pass.Keywords);
        Assert.DoesNotContain("LIGHTMAP_ON", draw.Pass.Keywords);
        Assert.DoesNotContain("_CLUSTER_LIGHT_LOOP", draw.Pass.Keywords);
        Assert.DoesNotContain("_LIGHT_LAYERS", draw.Pass.Keywords);
        Assert.DoesNotContain("_MAIN_LIGHT_SHADOWS_CASCADE", draw.Pass.Keywords);
        Assert.DoesNotContain("_EMISSION", draw.Pass.Keywords);

        var hybrid = new SyntheticShaderPreviewReader("Hybrid", [builtInSubShader, urpSubShader]);
        var options = new Scene3DShaderPrepareOptions { UseUniversalPipeline = true };
        var activeUrp = ShaderPreviewService.PrepareFromReader(hybrid, material, sceneCameraTextures: true, sceneOptions: options);
        Assert.Equal("UniversalForward", Assert.Single(activeUrp.Operations.OfType<ShaderPreviewDraw>()).Pass.LightMode);
        Assert.Throws<NotSupportedException>(() => ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Built-in only", [builtInSubShader]), material, sceneOptions: options));
    }

    [Fact]
    public void UrpTransparentWater_WithCameraOpaqueAndDepthTextures_IsSupportedAndRendersCleanlyOnD3D11()
    {
        if (!IsLiveD3D11Available())
        {
            _output.WriteLine("Skipping live D3D11 URP water test: Direct3D 11 device unavailable.");
            return;
        }

        byte[] vs = RegressionDxbc.BuildWorldAndVpTransformVs();
        byte[] opaquePs = RegressionDxbc.BuildUrp6000_3RegressionPs(readTime: false);
        byte[] waterPs = RegressionDxbc.BuildUrpWaterPs();

        var opaqueScene = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader(
                "Universal Render Pipeline/Lit",
                [
                    new ShaderPreviewSubShader(
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["RenderPipeline"] = "UniversalPipeline",
                            ["Queue"] = "Geometry"
                        },
                        "",
                        [
                            new SyntheticPassDef(
                                "ForwardLit",
                                "UniversalForward",
                                new ShaderPreviewState(),
                                [([], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))],
                                [([], new ShaderPreviewStage(opaquePs, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures()))])
                        ])
                ],
                values: new Dictionary<string, NVector4>(StringComparer.Ordinal)
                {
                    ["_BaseColor"] = new(0.95f, 0.35f, 0.15f, 1.0f)
                }),
            pipelineRegistry: RenderPipelineRegistry.Default,
            sceneCameraTextures: true);

        var waterState = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.SrcAlpha,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
            ZWrite = false,
            Cull = ShaderPreviewCull.Off
        };

        var waterScene = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader(
                "Shader Graphs/URPWater",
                [
                    new ShaderPreviewSubShader(
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["RenderPipeline"] = "UniversalPipeline",
                            ["Queue"] = "Transparent"
                        },
                        "",
                        [
                            new SyntheticPassDef(
                                "Universal Forward",
                                "UniversalForward",
                                waterState,
                                [([], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))],
                                [([], new ShaderPreviewStage(waterPs, RegressionDxbc.UrpWaterPixelBuffers(), RegressionDxbc.UrpWaterPixelTextures()))])
                        ])
                ],
                values: new Dictionary<string, NVector4>(StringComparer.Ordinal)
                {
                    ["_WaterTint"] = new(0.05f, 0.60f, 0.90f, 0.75f)
                }),
            pipelineRegistry: RenderPipelineRegistry.Default,
            sceneCameraTextures: true);

        Assert.Equal(RenderPipelineKind.Urp, waterScene.PipelineKind);
        Assert.Equal(3000, waterScene.RenderQueue);
        Assert.Contains("_CameraOpaqueTexture", waterScene.CameraTextures);
        Assert.Contains("_CameraDepthTexture", waterScene.CameraTextures);
        Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(opaqueScene, out string opaqueReason), opaqueReason);
        Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(waterScene, out string waterReason), waterReason);

        var (sphereVerts, sphereIndices) = CreateLitSphereMesh();
        var (quadVerts, quadIndices) = CreateFrontQuadMesh(halfExtent: 1.2f);
        var (view, proj, eye) = CreateFrontCamera();

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        renderer.AddMaterial(1, opaqueScene);
        renderer.AddMaterial(2, waterScene);
        renderer.AddMesh(1, sphereVerts, sphereIndices);
        renderer.AddMesh(2, quadVerts, quadIndices);

        var frame = renderer.Render(
            [
                new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3.5f),
                new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.CreateTranslation(0f, 0f, 1.3f), ViewDepth: 2.2f)
            ],
            view, proj, eye, 128, 128, 0f, CancellationToken.None);

        Assert.Contains(0, frame.RenderedItemIndices);
        Assert.Contains(1, frame.RenderedItemIndices);
        Assert.NotNull(frame.TransparentRgbaPixels);
        Assert.NotNull(frame.TransparentDepth);

        var opaqueStats = MeasurePixelBuffer(frame.RgbaPixels, frame.Depth);
        var waterStats = MeasurePixelBuffer(frame.TransparentRgbaPixels!, frame.TransparentDepth!);
        _output.WriteLine($"URP opaque behind water: covered={opaqueStats.Covered}, avgRGB=({opaqueStats.AvgR:F1},{opaqueStats.AvgG:F1},{opaqueStats.AvgB:F1})");
        _output.WriteLine($"URP transparent water overlay: covered={waterStats.Covered}, avgRGB=({waterStats.AvgR:F1},{waterStats.AvgG:F1},{waterStats.AvgB:F1}), maxAlpha={waterStats.MaxA}");

        Assert.True(opaqueStats.Covered > 1500);
        Assert.True(opaqueStats.AvgR > opaqueStats.AvgB + 30.0, "Opaque backdrop sphere should remain warm orange-red.");
        Assert.True(waterStats.Covered > 2000, $"Expected >2000 water overlay pixels, got {waterStats.Covered}.");
        Assert.True(waterStats.MaxA >= 150, $"Expected visible water overlay alpha (>=150), got {waterStats.MaxA}.");
        Assert.True(waterStats.MaxB > 100 && waterStats.MaxG > 80,
            $"Water overlay rendered black/corrupt: maxRGB=({waterStats.MaxR},{waterStats.MaxG},{waterStats.MaxB}).");
    }

    [Fact]
    public void UrpTimeParameters_StaticDeclarationIsNotAnimated_ActiveDxbcReadIsAnimated()
    {
        byte[] vs = RegressionDxbc.BuildWorldAndVpTransformVs();
        byte[] staticPs = RegressionDxbc.BuildUrp6000_3RegressionPs(readTime: false);
        byte[] animatedPs = RegressionDxbc.BuildUrp6000_3RegressionPs(readTime: true);

        ShaderPreviewScene PrepareVariant(byte[] ps) => ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader(
                "Universal Render Pipeline/Lit",
                [
                    new ShaderPreviewSubShader(
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
                        "",
                        [
                            new SyntheticPassDef(
                                "ForwardLit",
                                "UniversalForward",
                                new ShaderPreviewState(),
                                [([], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))],
                                [([], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures()))])
                        ])
                ]),
            pipelineRegistry: RenderPipelineRegistry.Default,
            sceneCameraTextures: true);

        var staticScene = PrepareVariant(staticPs);
        var animatedScene = PrepareVariant(animatedPs);

        Assert.False(staticScene.IsAnimated, "Static URP material merely declaring UnityPerFrame._TimeParameters must NOT be animated.");
        Assert.True(animatedScene.IsAnimated, "URP material whose DXBC actively reads UnityPerFrame._TimeParameters MUST be animated.");
    }

    [Fact]
    public void SceneRenderer_744DrawsAcross50UrpMaterials_CachesStateAndSplitsConstantBuffers()
    {
        const int drawCount = 744;
        const int materialCount = 50;
        const int meshCount = 10;

        byte[] vs = RegressionDxbc.BuildWorldAndVpTransformVs();
        byte[] ps = RegressionDxbc.BuildUrp6000_3RegressionPs(readTime: false);
        var (sphereVerts, sphereIndices) = CreateLitSphereMesh(stacks: 8, slices: 8);
        var (view, proj, eye) = CreateFrontCamera();

        // Part A: Counting mock D3D11 device verifying exact bind/update counts for 744 draws across 50 materials.
        var countingDevice = new PerfCountingPreviewDevice();
        using (var renderer = new ShaderPreviewRenderer.SceneRenderer(countingDevice))
        {
            for (int m = 0; m < materialCount; m++)
            {
                var scene = CreateSyntheticUrpScene(vs, ps, materialIndex: m);
                renderer.AddMaterial(m + 1, scene);
            }

            for (int mesh = 0; mesh < meshCount; mesh++)
            {
                renderer.AddMesh(mesh + 1, sphereVerts, sphereIndices);
            }

            var draws = new Scene3DShaderDraw[drawCount];
            for (int i = 0; i < drawCount; i++)
            {
                // Deliberately interleave material/mesh keys to verify opaque batch sorting groups by (MaterialKey, MeshKey).
                int matKey = ((i * 17) % materialCount) + 1;
                int meshKey = ((i * 7) % meshCount) + 1;
                var world = NMatrix.CreateTranslation((i % 31) - 15f, (i / 31) - 12f, 0f);
                draws[i] = new Scene3DShaderDraw(i, matKey, meshKey, world, 10f + (i % 5));
            }

            countingDevice.ResetFrameCounters();
            var frame1 = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None);

            _output.WriteLine(
                $"744-draw perf counters (frame 1): draws={countingDevice.DrawIndexedCount}, " +
                $"clearBindings={countingDevice.ClearBindingsCount}, setRenderPass={countingDevice.SetRenderPassCount}, " +
                $"setTex={countingDevice.SetTextureCount}, setSampler={countingDevice.SetSamplerCount}, " +
                $"staticCbUpdates={countingDevice.StaticCbUpdateCount}, mutableCbUpdates={countingDevice.MutableCbUpdateCount}");

            Assert.Equal(drawCount, frame1.RenderedItemIndices.Count);
            Assert.Equal(drawCount, countingDevice.DrawIndexedCount);
            Assert.InRange(countingDevice.ClearBindingsCount, 1, 5);
            Assert.InRange(countingDevice.SetRenderPassCount, 1, materialCount);
            Assert.InRange(countingDevice.SetTextureCount, 1, materialCount * 2);
            Assert.InRange(countingDevice.SetSamplerCount, 1, materialCount * 2);
            Assert.Equal(0, countingDevice.StaticCbUpdateCount);

            // Each material has 2 PerFrame CBs (VS UnityPerCamera + PS UnityPerFrame) updated at most once per frame (<= 100),
            // plus 1 PerDraw CB (VS UnityPerDraw) updated per draw (744) => <= 844 total (vs 2976+ unsplit).
            Assert.InRange(countingDevice.MutableCbUpdateCount, drawCount, drawCount + materialCount * 2);

            // Frame 2: verify static CB updates stay 0 and per-frame CBs refresh at most once per material CB.
            countingDevice.ResetFrameCounters();
            var frame2 = renderer.Render(draws, view, proj, eye, 128, 128, 0.25f, CancellationToken.None);
            Assert.Equal(drawCount, frame2.RenderedItemIndices.Count);
            Assert.Equal(0, countingDevice.StaticCbUpdateCount);
            Assert.InRange(countingDevice.MutableCbUpdateCount, drawCount, drawCount + materialCount * 2);
        }

        // Part B: Live Windows D3D11 744-draw verification ensuring all 744 objects render visibly non-black at distinct transforms.
        if (!IsLiveD3D11Available())
        {
            return;
        }

        using var liveRenderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        for (int m = 0; m < materialCount; m++)
        {
            liveRenderer.AddMaterial(m + 1, CreateSyntheticUrpScene(vs, ps, materialIndex: m));
        }
        liveRenderer.AddMesh(1, sphereVerts, sphereIndices);

        var liveDraws = new Scene3DShaderDraw[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            int col = i % 31;
            int row = i / 31;
            float x = (col - 15f) * 0.22f;
            float y = (row - 11.5f) * 0.22f;
            var world = NMatrix.CreateScale(0.09f) * NMatrix.CreateTranslation(x, y, 0f);
            liveDraws[i] = new Scene3DShaderDraw(i, ((i * 13) % materialCount) + 1, 1, world, 10f);
        }

        var gridEyeRh = new NVector3(0f, 0f, 9f);
        var gridViewRh = NMatrix.CreateLookAt(gridEyeRh, NVector3.Zero, NVector3.UnitY);
        var gridProjGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 100f);
        var (gridView, gridProj, gridEye) = ShaderPreviewRenderer.ConvertSceneCamera(gridViewRh, gridProjGl, gridEyeRh);

        var liveFrame = liveRenderer.Render(liveDraws, gridView, gridProj, gridEye, 256, 256, 0f, CancellationToken.None);
        Assert.Equal(drawCount, liveFrame.RenderedItemIndices.Count);
        var liveStats = MeasureRenderedPixels(liveFrame);
        _output.WriteLine($"Live D3D11 744-object URP grid: covered={liveStats.Covered}, pureBlack={liveStats.PureBlack}, avgRGB=({liveStats.AvgR:F1},{liveStats.AvgG:F1},{liveStats.AvgB:F1}), maxRGB=({liveStats.MaxR},{liveStats.MaxG},{liveStats.MaxB})");

        Assert.True(liveStats.Covered > 8000, $"Expected >8000 covered pixels across 744-object grid, got {liveStats.Covered}.");
        Assert.Equal(0, liveStats.PureBlack);
        Assert.True(liveStats.MaxR > 100 || liveStats.MaxG > 100 || liveStats.MaxB > 100,
            $"Live 744-object URP grid rendered black: maxRGB=({liveStats.MaxR},{liveStats.MaxG},{liveStats.MaxB}).");
    }

    private static ShaderPreviewScene CreateSyntheticUrpScene(byte[] vs, byte[] ps, int materialIndex)
    {
        float r = 0.25f + 0.65f * ((materialIndex * 7) % 11) / 10f;
        float g = 0.25f + 0.65f * ((materialIndex * 5) % 11) / 10f;
        float b = 0.25f + 0.65f * ((materialIndex * 3) % 11) / 10f;

        var passDef = new SyntheticPassDef(
            PassName: "ForwardLit",
            Mode: "UniversalForward",
            State: new ShaderPreviewState(),
            VertexVariants: [([], new ShaderPreviewStage(vs, RegressionDxbc.UrpVertexBuffers(), []))],
            PixelVariants: [([], new ShaderPreviewStage(ps, RegressionDxbc.Urp6000_3PixelBuffers(), RegressionDxbc.Urp6000_3PixelTextures()))]);

        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [
                new ShaderPreviewSubShader(
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
                    "",
                    [passDef])
            ],
            values: new Dictionary<string, NVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(r, g, b, 1f)
            });

        return ShaderPreviewService.PrepareFromReader(
            reader,
            pipelineRegistry: RenderPipelineRegistry.Default,
            sceneCameraTextures: true);
    }

    private static Material CreateSyntheticMaterial(string[] validKeywords, Dictionary<string, Color> colors)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_Name = "SyntheticUrpMat";
        material.m_ValidKeywords = validKeywords;
        material.m_CustomRenderQueue = -1;
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = [],
            m_Ints = [],
            m_Floats = [],
            m_Colors = [.. colors]
        };
        return material;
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

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateFrontQuadMesh(float halfExtent)
    {
        var vertices = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(halfExtent, halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX),
            new(new(-halfExtent, halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX)
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        return (vertices, indices);
    }

    private static (NMatrix View, NMatrix Projection, NVector3 Eye) CreateFrontCamera()
    {
        var eyeRh = new NVector3(0f, 0f, 3.5f);
        var viewRh = NMatrix.CreateLookAt(eyeRh, NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 100f);
        return ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
    }

    private readonly record struct PixelStats(int Covered, int PureBlack, double AvgR, double AvgG, double AvgB, byte MaxR, byte MaxG, byte MaxB, byte MaxA);

    private static PixelStats MeasureRenderedPixels(Scene3DShaderFrame frame) =>
        MeasurePixelBuffer(frame.TransparentRgbaPixels ?? frame.RgbaPixels, frame.TransparentDepth ?? frame.Depth);

    private static PixelStats MeasurePixelBuffer(byte[] rgba, float[] depth)
    {
        int covered = 0, pureBlack = 0;
        long sumR = 0, sumG = 0, sumB = 0;
        byte maxR = 0, maxG = 0, maxB = 0, maxA = 0;
        for (int i = 0; i < depth.Length; i++)
        {
            if (depth[i] >= 0.9999f)
            {
                continue;
            }

            covered++;
            byte r = rgba[i * 4];
            byte g = rgba[i * 4 + 1];
            byte b = rgba[i * 4 + 2];
            byte a = rgba[i * 4 + 3];
            sumR += r;
            sumG += g;
            sumB += b;
            if (r > maxR) maxR = r;
            if (g > maxG) maxG = g;
            if (b > maxB) maxB = b;
            if (a > maxA) maxA = a;
            if (r == 0 && g == 0 && b == 0) pureBlack++;
        }

        double denom = Math.Max(1, covered);
        return new PixelStats(covered, pureBlack, sumR / denom, sumG / denom, sumB / denom, maxR, maxG, maxB, maxA);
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
        Dictionary<string, NVector4>? values = null,
        Dictionary<string, string>? texDefaults = null) : ShaderPreviewReader
    {
        private readonly Dictionary<string, NVector4> _values = values ?? new Dictionary<string, NVector4>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _texDefaults = texDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);

        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NVector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _texDefaults;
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
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage);
        }
    }

    private sealed class PerfCountingPreviewDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        private readonly Dictionary<int, (PreviewBufferKind Kind, bool Mutable)> _buffers = new();

        public string BackendName => "Perf Counting Direct3D 11";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);

        public int ClearBindingsCount { get; private set; }
        public int SetRenderPassCount { get; private set; }
        public int SetGeometryCount { get; private set; }
        public int SetConstantBufferCount { get; private set; }
        public int SetTextureCount { get; private set; }
        public int SetSamplerCount { get; private set; }
        public int SetStructuredBufferCount { get; private set; }
        public int DrawIndexedCount { get; private set; }
        public int StaticCbUpdateCount { get; private set; }
        public int MutableCbUpdateCount { get; private set; }

        public void ResetFrameCounters()
        {
            ClearBindingsCount = 0;
            SetRenderPassCount = 0;
            SetGeometryCount = 0;
            SetConstantBufferCount = 0;
            SetTextureCount = 0;
            SetSamplerCount = 0;
            SetStructuredBufferCount = 0;
            DrawIndexedCount = 0;
            StaticCbUpdateCount = 0;
            MutableCbUpdateCount = 0;
        }

        public IDisposable EnterContextScope() => NoOpScope.Instance;

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind bufferKind, bool mutable = false, int structureStride = 0)
        {
            int id = _nextId++;
            _buffers[id] = (bufferKind, mutable);
            return new GpuBufferHandle(id);
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
        {
            if (_buffers.TryGetValue(buffer.Id, out var info) && info.Kind == PreviewBufferKind.Constant)
            {
                if (info.Mutable) MutableCbUpdateCount++;
                else StaticCbUpdateCount++;
            }
        }

        public void DestroyBuffer(GpuBufferHandle buffer) => _buffers.Remove(buffer.Id);
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
            ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public void DestroySampler(GpuSamplerHandle sampler) { }
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() => ClearBindingsCount++;
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
            float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) => SetRenderPassCount++;
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) => SetGeometryCount++;
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => SetConstantBufferCount++;
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) => SetTextureCount++;
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) => SetSamplerCount++;
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => SetStructuredBufferCount++;
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) => SetStructuredBufferCount++;
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) => SetStructuredBufferCount++;
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) => DrawIndexedCount++;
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

        private sealed class NoOpScope : IDisposable
        {
            public static readonly NoOpScope Instance = new();
            public void Dispose() { }
        }
    }

    private static class RegressionDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        public static ShaderPreviewBuffer[] UrpVertexBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 64,
                [new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)]),
            new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 80,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0),
                new ShaderPreviewParameter("unity_WorldTransformParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64)
            ])
        ];

        public static ShaderPreviewBuffer[] Urp6000_3PixelBuffers() =>
        [
            // UnityPerMaterial with half4 (Type == 3) _BaseColor.
            new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16,
                [new ShaderPreviewParameter("_BaseColor", Type: 3, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)]),
            // UnityPerFrame with _MainLightPosition, half4 _MainLightColor (Type == 3), uint _MainLightLayerMask (Type == 2),
            // Forward+ _FPParams0..2, and boilerplate _TimeParameters.
            new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 112,
            [
                new ShaderPreviewParameter("_MainLightPosition", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),
                new ShaderPreviewParameter("_MainLightColor", Type: 3, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16),
                new ShaderPreviewParameter("_MainLightLayerMask", Type: 2, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 32),
                new ShaderPreviewParameter("_FPParams0", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 48),
                new ShaderPreviewParameter("_FPParams1", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64),
                new ShaderPreviewParameter("_FPParams2", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 80),
                new ShaderPreviewParameter("_TimeParameters", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 96)
            ]),
            // UnityPerDraw with unity_RenderingLayer.
            new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 16,
                [new ShaderPreviewParameter("unity_RenderingLayer", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)])
        ];

        public static ShaderPreviewTextureBinding[] Urp6000_3PixelTextures() =>
        [
            new ShaderPreviewTextureBinding("_ScreenSpaceShadowmapTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_LightCookieArray", Slot: 1, SamplerSlot: 1, ShaderPreviewTextureDimension.Texture2DArray)
        ];

        public static ShaderPreviewBuffer[] UrpWaterPixelBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16,
                [new ShaderPreviewParameter("_WaterTint", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)]),
            new ShaderPreviewBuffer("UnityPerCamera", Slot: 1, Size: 16,
                [new ShaderPreviewParameter("_ScreenParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)])
        ];

        public static ShaderPreviewTextureBinding[] UrpWaterPixelTextures() =>
        [
            new ShaderPreviewTextureBinding("_CameraOpaqueTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_CameraDepthTexture", Slot: 1, SamplerSlot: 1, ShaderPreviewTextureDimension.Texture2D)
        ];

        /// <summary>
        /// Transforms POSITION by unity_ObjectToWorld (cb1[0..3]) then unity_MatrixVP (cb0[0..3]).
        /// </summary>
        public static byte[] BuildWorldAndVpTransformVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 4)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 5)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            // r1 = v0 * unity_ObjectToWorld (cb1[0..3])
            EmitMatrixTransform(body, srcInputReg: 0, cbSlot: 1, cbBaseVec: 0, dstTempReg: 1);
            // r0 = r1 * unity_MatrixVP (cb0[0..3])
            EmitMatrixTransformFromTemp(body, srcTempReg: 1, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x3), OpSrc(DxbcOperandType.Input, 2)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// Unity 6000.3 URP Lit regression pixel shader asserting:
        /// 1) asuint(unity_RenderingLayer.x) &amp; _MainLightLayerMask != 0,
        /// 2) _FPParams0..2 bits are all zero,
        /// 3) half4 _BaseColor and _MainLightColor (Type == 3) are populated,
        /// 4) _ScreenSpaceShadowmapTexture samples 1.0 via regular (non-comparison) sample(),
        /// 5) Texture2DArray samples slice 0 cleanly even when ArraySize == 1,
        /// 6) StructuredBuffer stride 80 reads safely, and
        /// 7) _TimeParameters is only read when readTime == true.
        /// </summary>
        public static byte[] BuildUrp6000_3RegressionPs(bool readTime)
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };

            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 7)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(2, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2DArray, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 2), 80u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 1)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [6u]);

            // 1. Light layer bit check: r0.x = asuint(unity_RenderingLayer.x) & _MainLightLayerMask.x -> r0.x = (r0.x != 0) ? 1.0 : 0.0
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpCbSrcSelect(2, 0, 0), OpCbSrcSelect(1, 2, 0)]);
            EmitInst(body, DxbcOpcode.MovC, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(FloatBits(1f)), OpImm1(FloatBits(0f))]);

            // 2. Forward+ _FPParams0..2 zero check: if any bit is non-zero, r0.y = 0.0, else 1.0
            EmitInst(body, DxbcOpcode.Or, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpCbSrcSelect(1, 3, 0), OpCbSrcSelect(1, 4, 2)]);
            EmitInst(body, DxbcOpcode.Or, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpCbSrcSelect(1, 4, 3)]);
            EmitInst(body, DxbcOpcode.Or, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpCbSrcSelect(1, 5, 0)]);
            EmitInst(body, DxbcOpcode.MovC, 0, [OpReg(DxbcOperandType.Temp, 0, 0x2), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpImm1(FloatBits(0f)), OpImm1(FloatBits(1f))]);

            // 3. Regular non-comparison sample of _ScreenSpaceShadowmapTexture (t0/s0)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Input, 2), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);

            // 4. Sample Texture2DArray (t1/s1) at slice 0: r2.xy = v2.xy, r2.z = 0.0
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 2, 0x3), OpSrc(DxbcOperandType.Input, 2)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 2, 0x4), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 2), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1)]);

            // 5. Read element 0 offset 16 from _AdditionalLightsBuffer (t2, stride 80)
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 3, 0xF), OpImm1(0u), OpImm1(16u), OpSrc(DxbcOperandType.Resource, 2)]);

            // 6. Lambert N·L * layerGate * fpZeroGate * screenSpaceShadow.r
            EmitInst(body, DxbcOpcode.Dp3, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrc(DxbcOperandType.Input, 1), OpCbSrc(1, 0)]);
            EmitInst(body, DxbcOpcode.Max, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpImm1(FloatBits(0.35f))]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpSrcSelect(DxbcOperandType.Temp, 0, 1)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);

            // 7. Combine half4 _BaseColor * half4 _MainLightColor * cookieArray.rgb * lighting + additionalLights[0]
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 5, 0x7), OpCbSrc(0, 0), OpCbSrc(1, 1)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 5, 0x7), OpSrc(DxbcOperandType.Temp, 5), OpSrc(DxbcOperandType.Temp, 2)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 5, 0x7), OpSrc(DxbcOperandType.Temp, 5), OpSrcSelect(DxbcOperandType.Temp, 4, 0)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 5, 0x7), OpSrc(DxbcOperandType.Temp, 5), OpSrc(DxbcOperandType.Temp, 3)]);

            if (readTime)
            {
                // Actively read UnityPerFrame._TimeParameters (cb1[6].x) so animation detection returns true.
                EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0x8), OpCbSrcSelect(1, 6, 0), OpImm1(FloatBits(0.0001f))]);
                EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 5, 0x7), OpSrc(DxbcOperandType.Temp, 5), OpSrcSelect(DxbcOperandType.Temp, 0, 3)]);
            }

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 5)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// URP transparent water pixel shader sampling _CameraOpaqueTexture (t0/s0) and _CameraDepthTexture (t1/s1).
        /// </summary>
        public static byte[] BuildUrpWaterPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };

            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 1)]);
            EmitInst(body, DxbcOpcode.DclInputPsSiv, (uint)DxbcInterpolationMode.LinearNoPerspective, [OpReg(DxbcOperandType.Input, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            // r0.xy = SV_Position.xy / _ScreenParams.xy
            EmitInst(body, DxbcOpcode.Div, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 0), OpCbSrc(1, 0)]);
            // r1 = sample(_CameraOpaqueTexture, r0.xy)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            // r2 = sample(_CameraDepthTexture, r0.xy)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1)]);

            // o0.rgb = r1.rgb * 0.45 + _WaterTint.rgb * 0.55 + r2.xxx * 0.05; o0.a = _WaterTint.a
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0x7), OpSrc(DxbcOperandType.Temp, 1), OpImm4(FloatBits(0.45f), FloatBits(0.45f), FloatBits(0.45f), FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0x7), OpCbSrc(0, 0), OpImm4(FloatBits(0.55f), FloatBits(0.55f), FloatBits(0.55f), FloatBits(1f)), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrcSelect(DxbcOperandType.Temp, 2, 0), OpImm4(FloatBits(0.05f), FloatBits(0.05f), FloatBits(0.05f), FloatBits(0f)), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpCbSrcSelect(0, 0, 3)]);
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
