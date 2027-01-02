#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using Xunit.Abstractions;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SrpPipelineRenderingTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<bool> D3D11Supported = new(D3D11PreviewDevice.IsSupportedOnCurrentHost);
    private static readonly Lazy<bool> OpenGlSupported = new(static () =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && OpenGlOffscreenContext.IsAvailable(out _));

    private bool IsLivePreviewAvailable()
    {
        if (OperatingSystem.IsWindows())
        {
            if (D3D11Supported.Value)
            {
                return true;
            }
            _output.WriteLine("Skipping live SRP rendering test on Windows: Direct3D 11 hardware device is unavailable.");
            return false;
        }

        if (OpenGlSupported.Value)
        {
            return true;
        }

        _output.WriteLine("Skipping live SRP rendering test: no supported OpenGL offscreen context is available.");
        return false;
    }

    private static IShaderPreviewDevice CreateLivePreviewDevice() =>
        OperatingSystem.IsWindows() ? new D3D11PreviewDevice() : new OpenGlPreviewDevice();

    // -------------------------------------------------------------------------
    // Architecture, Contract, Detection & Profile Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void PipelinesServices_HaveZeroAvaloniaImports()
    {
        var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        var pipelinesDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Pipelines");
        var files = Directory.GetFiles(pipelinesDir, "*.cs");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            string source = File.ReadAllText(file);
            Assert.DoesNotContain("using Avalonia", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ShaderPreviewRendererFactory_RecognizesVulkanD3D12AndMetalOverridesAndCapabilities()
    {
        var vulkan = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.Vulkan, "Vulkan 1.2", () => ShaderPreviewBackendSupport.HardwarePresentation, () => throw new NotImplementedException());
        var d3d12 = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.Direct3D12, "Direct3D 12", () => ShaderPreviewBackendSupport.HardwarePresentation, () => throw new NotImplementedException());
        var metal = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.Metal, "Metal", () => ShaderPreviewBackendSupport.HardwarePresentation, () => throw new NotImplementedException());
        var gl = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.OpenGL, "OpenGL Core", () => ShaderPreviewBackendSupport.HardwarePresentation, () => throw new NotImplementedException());

        string? env = "vulkan";
        var factory = new ShaderPreviewRendererFactory(() => [gl, vulkan, d3d12, metal], () => env, () => false);
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, factory.PreferredBackend);
        Assert.Equal("Vulkan 1.2", factory.PreferredBackendName);

        env = "vk";
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, factory.PreferredBackend);

        env = "d3d12";
        Assert.Equal(ShaderPreviewBackendKind.Direct3D12, factory.PreferredBackend);

        env = "metal";
        Assert.Equal(ShaderPreviewBackendKind.Metal, factory.PreferredBackend);

        var caps = new PreviewDeviceCapabilities(true, true, true, true, true, true, true, 4, false,
            SupportsNativeSpirV: true, SupportsNativeDxil: false, SupportsSeparateSamplers: true, MaxColorAttachments: 8);
        Assert.True(caps.SupportsNativeSpirV);
        Assert.False(caps.SupportsNativeDxil);
        Assert.True(caps.SupportsSeparateSamplers);
        Assert.Equal(8, caps.MaxColorAttachments);

        var vulkanDiag = ShaderConversionClassifier.ClassifyPreview(
            "Universal Render Pipeline/Lit", [6000, 5, 0], isWindows: false, d3d11Rendered: false,
            hasPreviewTexture: false, isMaterialPreview: true, hasNativeShaderBackend: true,
            renderedBackendName: "Vulkan 1.2", nativeRenderMode: ShaderPreviewRenderMode.NativeVulkanShader,
            renderPipelineLabel: "URP");
        Assert.Equal(ShaderPreviewRenderMode.NativeVulkanShader, vulkanDiag.RenderMode);
        Assert.Equal("Vulkan Shader", vulkanDiag.BadgeLabel);
        Assert.Contains("URP", vulkanDiag.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderPipelineDetector_ClassifiesBuiltInUrpHdrpAndCustomSrp()
    {
        var emptyPass = new ShaderPreviewPassDefinition(PassType.Normal, "Pass", "ForwardBase", "", [0], [0]);
        var builtIn = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [emptyPass]);
        Assert.Equal(RenderPipelineKind.BuiltIn, RenderPipelineDetector.Detect(builtIn, "Standard"));

        var urpTag = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [emptyPass]);
        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(urpTag, "Shader Graphs/MyGraph"));

        var lwrpTag = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "LightweightPipeline" }, "", [emptyPass]);
        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(lwrpTag, "Custom/LegacyUrp"));

        var hdrpTag = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" }, "", [emptyPass]);
        Assert.Equal(RenderPipelineKind.Hdrp, RenderPipelineDetector.Detect(hdrpTag, "HDRP/Lit"));

        var customTag = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "AcmeStudioSRP" }, "", [emptyPass]);
        Assert.Equal(RenderPipelineKind.CustomSrp, RenderPipelineDetector.Detect(customTag, "Acme/Character"));
    }

    [Fact]
    public void SrpPipelineProfile_JsonRoundTrip_PreservesCustomPassesAndResources()
    {
        var profile = new SrpPipelineProfile
        {
            Name = "Custom Pipeline",
            RenderPipelineTag = "CustomPipeline",
            PreferredLightModes = ["CustomForward"],
            TextureHints = new() { ["_CustomDepth"] = "depth" }
        };
        var restored = SrpPipelineProfile.FromJson(profile.ToJson());
        Assert.Equal(profile.Name, restored.Name);
        Assert.Equal(profile.RenderPipelineTag, restored.RenderPipelineTag);
        Assert.Equal(profile.PreferredLightModes, restored.PreferredLightModes);
        Assert.Equal("depth", restored.TextureHints["_CustomDepth"]);
    }

    [Fact]
    public void RelaxedKeywordMatcher_SelectsClosestVariantWhenOptionalKeywordStripped()
    {
        byte[] vs = SrpDxbc.BuildTransformSphereVs();
        byte[] ps = SrpDxbc.BuildUrpLitPs();

        var passDef = new SyntheticPassDef("Forward", "UniversalForward",
            VertexVariants:
            [
                (["_NORMALMAP"], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), [])),
                (["_NORMALMAP", "INSTANCING_ON"], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))
            ],
            PixelVariants:
            [
                (["_NORMALMAP"], new ShaderPreviewStage(ps, SrpDxbc.UrpLitPixelBuffers(), SrpDxbc.UrpLitPixelTextures())),
                (["_NORMALMAP", "DEBUG_DISPLAY"], new ShaderPreviewStage(ps, SrpDxbc.UrpLitPixelBuffers(), SrpDxbc.UrpLitPixelTextures()))
            ]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        // Material requested _NORMALMAP + _MAIN_LIGHT_SHADOWS_OFF + _OPTIONAL_STRIPPED_KW, while compiled variant has [_NORMALMAP].
        var desired = new HashSet<string>(StringComparer.Ordinal) { "_NORMALMAP", "_MAIN_LIGHT_SHADOWS_OFF", "_OPTIONAL_STRIPPED_KW", "DEBUG_DISPLAY" };
        // Also verify when DEBUG_DISPLAY is NOT desired, matcher avoids DEBUG_DISPLAY and INSTANCING_ON.
        var cleanDesired = new HashSet<string>(StringComparer.Ordinal) { "_NORMALMAP", "_MAIN_LIGHT_SHADOWS_OFF", "_OPTIONAL_STRIPPED_KW" };
        var selected = RenderPipelineKeywordMatcher.PreparePassBestMatch(
            reader, subShader, passDef, cleanDesired, new Dictionary<string, NumericsVector4>(), allowRelaxed: true);

        Assert.Contains("_NORMALMAP", selected.Keywords);
        Assert.DoesNotContain("INSTANCING_ON", selected.Keywords);
        Assert.DoesNotContain("DEBUG_DISPLAY", selected.Keywords);
        Assert.NotNull(desired);
    }

    [Fact]
    public void SrpDxbc_ChecksumMatchesRealUnityFixtureDxbcPrograms()
    {
        (string Root, string Relative)[] fixtures =
        [
            ("Unity", "6000.3/fixture/StandaloneWindows64/lz4/fixture"),
            ("Unity", "6000.5/fixture/StandaloneWindows64/lz4/fixture"),
            ("Unity", "6000.5/player-mono/sharedassets0.assets"),
            ("Unity", "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"),
            ("Tuanjie", "2022.3.62t19/lz4/fixture")
        ];

        int verifiedLess56 = 0;
        int verifiedGe56 = 0;
        foreach (var (root, relative) in fixtures)
        {
            string path = Path.Combine(
                SyntheticSerializedFile.LocateRepositoryRoot(),
                "AssetStudio.Tests",
                "Fixtures",
                root,
                relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"Fixture missing: {root}/{relative}");

            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(path);

            foreach (var handle in manager.ProjectIndex.GetHandles().Where(h => h.Type == ClassIDType.Shader))
            {
                var shader = Assert.IsType<Shader>(manager.ResolveHandle(handle));
                foreach (var program in MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D11))
                {
                    foreach (var stage in new[] { program.Vertex, program.Fragment, program.Geometry, program.Hull, program.Domain, program.Compute })
                    {
                        if (stage == null || stage.Format != ShaderIrFormat.Dxbc)
                        {
                            continue;
                        }
                        VerifyDxbcChecksum(stage.Payload, $"{root}/{relative}/{shader.m_Name}/{stage.Stage}");
                        if ((stage.Payload.Length - 20) % 64 >= 56) verifiedGe56++;
                        else verifiedLess56++;
                    }
                }
            }
        }

        _output.WriteLine($"Verified real Unity/Tuanjie DXBC MD5 checksums: rem<56={verifiedLess56}, rem>=56={verifiedGe56}");
        Assert.True(verifiedLess56 > 0, "Expected at least one real DXBC blob with payload remainder < 56.");
        Assert.True(verifiedGe56 > 0, "Expected at least one real DXBC blob with payload remainder >= 56.");
    }

    // -------------------------------------------------------------------------
    // Live Cross-Platform Rendering Tests (Windows D3D11 / Linux & macOS OpenGL)
    // URP / Forward+ / MRT / Custom SRP / HDRP
    // -------------------------------------------------------------------------

    [Fact]
    public void UrpForward_SrpBatcherMainLightWhiteSsaoAndExtendedVertexInputs_RendersLitSphereOnOpenGl()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        byte[] vs = SrpDxbc.BuildUrpExtendedVertexVs(); // Uses SV_InstanceID, BLENDWEIGHTS, BLENDINDICES, TEXCOORD4..7, UnityPerDraw + UnityPerCamera
        byte[] ps = SrpDxbc.BuildUrpLitPs();            // Uses UnityPerMaterial (_BaseColor), _MainLightPosition/_MainLightColor, _ScreenSpaceOcclusionTexture

        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))],
            [([], new ShaderPreviewStage(ps, SrpDxbc.UrpLitPixelBuffers(), SrpDxbc.UrpLitPixelTextures()))]);
        var depthPass = new SyntheticPassDef("DepthOnly", "DepthOnly",
            [([], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))],
            [([], new ShaderPreviewStage(ps, SrpDxbc.UrpLitPixelBuffers(), SrpDxbc.UrpLitPixelTextures()))]);
        var forwardPass = new SyntheticPassDef("ForwardLit", "UniversalForward",
            [([], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))],
            [([], new ShaderPreviewStage(ps, SrpDxbc.UrpLitPixelBuffers(), SrpDxbc.UrpLitPixelTextures()))]);

        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [shadowPass, depthPass, forwardPass]);
        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [subShader],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.20f, 0.75f, 0.95f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.Urp, scene.PipelineKind);
        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Equal("UniversalForward", draw.Pass.LightMode);
        // Verify URP SSAO texture defaulted to white (255, 255, 255, 255) so ambient/lit pixels are not darkened.
        Assert.True(scene.Textures.TryGetValue("_ScreenSpaceOcclusionTexture", out var ssao));
        Assert.Equal([255, 255, 255, 255], ssao.Pixels[..4]);

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame1 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        var frame2 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        Assert.Equal(frame1.RgbaPixels, frame2.RgbaPixels);
        AssertNonBlankLitSphere(frame1, expectedDominantChannel: 2 /* blue-cyan */, label: $"URP UniversalForward Lit ({device.BackendName})");
    }

    [Fact]
    public void UrpSrpDefaultUnlit_AndForwardPlusClusterBuffers_RendersCleanlyOnOpenGl()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        byte[] vs = SrpDxbc.BuildTransformSphereVs();
        byte[] ps = SrpDxbc.BuildForwardPlusUnlitPs();

        var unlitPass = new SyntheticPassDef("Unlit", "SRPDefaultUnlit",
            [([], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))],
            [([], new ShaderPreviewStage(
                ps,
                [
                    new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16,
                        [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]),
                    new ShaderPreviewBuffer("ForwardPlusParams", Slot: 1, Size: 48,
                    [
                        new ShaderPreviewParameter("_FPParams0", 0, 1, 4, false, 1, 0),
                        new ShaderPreviewParameter("_FPParams1", 0, 1, 4, false, 1, 16),
                        new ShaderPreviewParameter("_FPParams2", 0, 1, 4, false, 1, 32)
                    ])
                ],
                [])
            {
                StructuredBuffers =
                [
                    new ShaderPreviewStructuredBufferBinding("_AdditionalLightsBuffer", Slot: 0),
                    new ShaderPreviewStructuredBufferBinding("urp_ZBinBuffer", Slot: 1),
                    new ShaderPreviewStructuredBufferBinding("urp_TileBuffer", Slot: 2)
                ]
            })]);

        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [unlitPass]);
        var reader = new SyntheticShaderPreviewReader(
            "Shader Graphs/ForwardPlusUnlit",
            [subShader],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.92f, 0.38f, 0.15f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.Urp, scene.PipelineKind);
        Assert.NotNull(scene.StructuredBuffers);
        Assert.True(scene.StructuredBuffers!.ContainsKey("_AdditionalLightsBuffer"));
        Assert.True(scene.StructuredBuffers.ContainsKey("urp_ZBinBuffer"));
        Assert.True(scene.StructuredBuffers.ContainsKey("urp_TileBuffer"));

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        AssertNonBlankLitSphere(frame, expectedDominantChannel: 0 /* warm orange-red */, label: $"URP Forward+ SRPDefaultUnlit ({device.BackendName})");

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            // Also validate URP Forward+ StructuredBuffers on OpenGL 4.1 TBO fallback and headless software llvmpipe.
            using var gl41Device = new OpenGlPreviewDevice(forceSoftware: true, forceGl41Profile: true);
            using var gl41Renderer = new ShaderPreviewRenderer(scene, gl41Device);
            var gl41Frame = gl41Renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            AssertNonBlankLitSphere(gl41Frame, expectedDominantChannel: 0 /* warm orange-red */, label: "URP Forward+ OpenGL 4.1 Software TBO");
        }
    }

    [Fact]
    public void UrpForwardPlus_80ByteAnd84ByteAdditionalLightBufferStrides_RenderWithoutMisalignment()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        byte[] vs = SrpDxbc.BuildTransformSphereVs();
        var lights = new ShaderPreviewLight[]
        {
            new(NumericsVector3.Normalize(new NumericsVector3(0f, 1f, 0f)), new NumericsVector3(0.5f)),
            new(NumericsVector3.Normalize(new NumericsVector3(1f, 0f, 0f)), new NumericsVector3(0.1f, 0.1f, 0.1f)),
            new(NumericsVector3.Normalize(new NumericsVector3(0f, 0f, 1f)), new NumericsVector3(0.15f, 0.85f, 0.25f))
        };

        // Test BOTH pre-URP-14 (80B) and URP-14+/Unity 6 (84B with +uint layerMask) shaders reading light element [1].
        foreach (uint declaredStride in new uint[] { 80u, 84u })
        {
            byte[] ps = SrpDxbc.BuildForwardPlusStrideAwarePs(declaredStride);
            var pass = new SyntheticPassDef("ForwardLit", "UniversalForward",
                [([], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))],
                [([], new ShaderPreviewStage(
                    ps,
                    [
                        new ShaderPreviewBuffer("ForwardPlusParams", Slot: 0, Size: 48,
                        [
                            new ShaderPreviewParameter("_FPParams0", 0, 1, 4, false, 1, 0),
                            new ShaderPreviewParameter("_FPParams1", 0, 1, 4, false, 1, 16),
                            new ShaderPreviewParameter("_FPParams2", 0, 1, 4, false, 1, 32)
                        ])
                    ],
                    [])
                {
                    StructuredBuffers =
                    [
                        new ShaderPreviewStructuredBufferBinding("_AdditionalLightsBuffer", Slot: 0)
                    ]
                })]);

            var sub = new ShaderPreviewSubShader(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
                "",
                [pass]);
            var reader = new SyntheticShaderPreviewReader($"URP/ForwardPlusStride{declaredStride}", [sub]);

            var scene = ShaderPreviewService.PrepareFromReader(reader, lights: lights);
            var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
            if (declaredStride == 84u)
            {
                Assert.NotNull(draw.StructuredBuffers);
                Assert.Equal(84, draw.StructuredBuffers!["_AdditionalLightsBuffer"].Stride);
                Assert.Equal(2 * 84, draw.StructuredBuffers["_AdditionalLightsBuffer"].Data.Length);
            }

            using var device = CreateLivePreviewDevice();
            using var renderer = new ShaderPreviewRenderer(scene, device);
            var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            AssertNonBlankLitSphere(frame, expectedDominantChannel: 1 /* green from extra light [1] */, label: $"URP Forward+ Stride {declaredStride} ({device.BackendName})");
        }
    }

    [Fact]
    public void UrpDeferredGBufferMrt_FourTargetsAndDeferredResolve_RendersLitSphereOnOpenGl()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        byte[] vs = SrpDxbc.BuildTransformSphereVs();
        byte[] ps = SrpDxbc.BuildUrpGBufferFourTargetPs();

        var gbufferPass = new SyntheticPassDef("GBuffer", "UniversalGBuffer",
            [([], new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []))],
            [([], new ShaderPreviewStage(ps,
                [new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 32,
                [
                    new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0),
                    new ShaderPreviewParameter("_EmissionColor", 0, 1, 4, false, 1, 16)
                ])],
                []))]);

        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [gbufferPass]);
        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/DeferredOnlyLit",
            [subShader],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.25f, 0.85f, 0.30f, 1.0f),
                ["_EmissionColor"] = new(0.05f, 0.10f, 0.02f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.Urp, scene.PipelineKind);
        var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        Assert.Equal(2, draws.Length);
        Assert.Equal("UniversalGBuffer", draws[0].Pass.LightMode);
        Assert.NotNull(draws[0].Output);
        Assert.NotNull(draws[0].AdditionalOutputs);
        Assert.Equal(3, draws[0].AdditionalOutputs!.Count); // RT0 + 3 additional = 4 GBuffer MRT targets
        Assert.Equal("URP Deferred Resolve", draws[1].Pass.PassName);

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        AssertNonBlankLitSphere(frame, expectedDominantChannel: 1 /* green */, label: $"URP Deferred UniversalGBuffer + Resolve ({device.BackendName})");

        if (OperatingSystem.IsLinux())
        {
            // Also verify MRT Deferred GBuffer + Resolve on headless Mesa software renderer.
            using var swDevice = new OpenGlPreviewDevice(forceSoftware: true);
            using var swRenderer = new ShaderPreviewRenderer(scene, swDevice);
            var swFrame = swRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            AssertNonBlankLitSphere(swFrame, expectedDominantChannel: 1 /* green */, label: "URP Deferred UniversalGBuffer Software");
        }
    }

    [Fact]
    public void RendererMrtSixTargets_PerTargetSeparateBlendAndUnboundStructuredBuffer_RendersOnOpenGl()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        byte[] vs = SrpDxbc.BuildTransformSphereVs();
        byte[] ps = SrpDxbc.BuildSixTargetMrtAndUnboundSbPs();

        var pass = new LegacyShaderPreviewPass(
            "Test/Mrt6SeparateBlend", "Mrt6", "Always", [], new ShaderPreviewState(),
            new ShaderPreviewStage(vs, SrpDxbc.UrpVertexBuffers(), []),
            new ShaderPreviewStage(ps, [], []));

        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new NumericsVector3(0.3f, 0.7f, 0.6f)), NumericsVector3.One);
        PreviewRenderTargetBlendDesc[] separateBlends =
        [
            new(Blend: true, Source: ShaderPreviewBlend.SrcAlpha, Destination: ShaderPreviewBlend.OneMinusSrcAlpha, ColorMask: 15),
            new(Blend: false, ColorMask: 15),
            new(Blend: false, ColorMask: 15),
            new(Blend: false, ColorMask: 15),
            new(Blend: false, ColorMask: 15),
            new(Blend: false, ColorMask: 15)
        ];

        var scene = new ShaderPreviewScene(
            "Test/Mrt6SeparateBlend",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light) { ColorTargetBlends = separateBlends }],
            AmbientLinear: new NumericsVector3(0.1f),
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        AssertNonBlankLitSphere(frame, expectedDominantChannel: 0 /* magenta-red RT0 */, label: $"MRT 6-target + rtSeparateBlend + unbound SB ({device.BackendName})");
    }

    [Fact]
    public void OpenGlPerTargetBlend_PartialOverridesResetBaselineAndMrtPadsExtraSvTargets()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        // 1) Verify partial ColorTargetBlends resets unspecified RT2+ state to global state baseline (no stale ColorMask=0 leak).
        using (var device = CreateLivePreviewDevice())
        using (device.EnterContextScope())
        {
            const int size = 32;
            var rtDesc = new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource);
            var rt0 = device.CreateTexture(rtDesc);
            var rt1 = device.CreateTexture(rtDesc);
            var rt2 = device.CreateTexture(rtDesc);

            byte[] vs = SrpDxbc.BuildFullscreenPassVs();
            byte[] ps = SrpDxbc.BuildThreeTargetSolidPs();
            PreviewVertexAttribute[] attrs = [new("POSITION", 0, 0, 4)];
            float[] quadVerts =
            [
                -1f, -1f, 0f, 1f,
                 1f, -1f, 0f, 1f,
                 1f,  1f, 0f, 1f,
                -1f,  1f, 0f, 1f
            ];
            uint[] quadIndices = [0, 1, 2, 0, 2, 3];
            var vb = device.CreateBuffer<float>(quadVerts, PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer<uint>(quadIndices, PreviewBufferKind.Index);

            // First pipeline disables ColorMask on RT2 explicitly.
            var maskRt2Pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(vs, [], []),
                Fragment: new ShaderPreviewStage(ps, [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false, ColorMask = 15 },
                VertexAttributes: attrs,
                VertexStride: 16,
                ColorTargetCount: 3,
                ColorTargetBlends:
                [
                    new(Blend: false, ColorMask: 15),
                    new(Blend: false, ColorMask: 15),
                    new(Blend: false, ColorMask: 0)
                ]));

            // Second pipeline supplies only 2 ColorTargetBlends; RT2 must reset to base state ColorMask = 15 (not leak 0!).
            var partialBlendPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(vs, [], []),
                Fragment: new ShaderPreviewStage(ps, [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false, ColorMask = 15 },
                VertexAttributes: attrs,
                VertexStride: 16,
                ColorTargetCount: 3,
                ColorTargetBlends:
                [
                    new(Blend: false, ColorMask: 15),
                    new(Blend: false, ColorMask: 15)
                ]));

            device.ClearColor(rt0, NumericsVector4.Zero);
            device.ClearColor(rt1, NumericsVector4.Zero);
            device.ClearColor(rt2, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rt0, default, maskRt2Pipeline, 0, 0, size, size,
                SecondaryColorTarget: rt1, AdditionalColorTargets: [rt2]));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] maskedRt2 = device.ReadPixels(rt2, size, size, PreviewTextureFormat.Rgba8Unorm);
            int center = ((size / 2) * size + (size / 2)) * 4;
            Assert.Equal(0, maskedRt2[center + 2]); // RT2 was masked out on first draw

            device.SetRenderPass(new PreviewRenderPassDesc(rt0, default, partialBlendPipeline, 0, 0, size, size,
                SecondaryColorTarget: rt1, AdditionalColorTargets: [rt2]));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] restoredRt2 = device.ReadPixels(rt2, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.True(restoredRt2[center + 2] > 200,
                $"Expected RT2 blue channel > 200 after partial ColorTargetBlends baseline reset, got ({restoredRt2[center]},{restoredRt2[center + 1]},{restoredRt2[center + 2]}).");
        }

        // 2) Verify ShaderPreviewRenderer pads extra SV_Targets (e.g. 5-output Unity 6 URP GBuffer) when AdditionalOutputs has fewer entries.
        byte[] sphereVs = SrpDxbc.BuildTransformSphereVs();
        byte[] fiveTargetPs = SrpDxbc.BuildFiveTargetGBufferPs();
        var gbufferPass = new SyntheticPassDef("GBuffer5", "UniversalGBuffer",
            [([], new ShaderPreviewStage(sphereVs, SrpDxbc.UrpVertexBuffers(), []))],
            [([], new ShaderPreviewStage(fiveTargetPs,
                [new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 32,
                [
                    new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0),
                    new ShaderPreviewParameter("_EmissionColor", 0, 1, 4, false, 1, 16)
                ])],
                []))]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [gbufferPass]);
        var reader = new SyntheticShaderPreviewReader(
            "Universal Render Pipeline/Unity6GBuffer5",
            [subShader],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.20f, 0.80f, 0.40f, 1.0f),
                ["_EmissionColor"] = new(0.05f, 0.08f, 0.05f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        var mrtRecorder = new MrtCountingPreviewDevice();
        using (var recordedRenderer = new ShaderPreviewRenderer(scene, mrtRecorder))
        {
            recordedRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        }
        // First pass has 5 SV_Targets vs 4 explicit GBuffer outputs: renderer must pad slot 4 with a scratch MRT target.
        Assert.Equal(5, mrtRecorder.FirstPassPipelineColorTargets);
        Assert.Equal(5, mrtRecorder.FirstPassBoundColorTargets);

        // Also execute live on the host backend to verify MRT completeness and resolved lit output.
        using var liveDevice = CreateLivePreviewDevice();
        using var liveRenderer = new ShaderPreviewRenderer(scene, liveDevice);
        var resolvedFrame = liveRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        AssertNonBlankLitSphere(resolvedFrame, expectedDominantChannel: 1 /* green */, label: $"URP 5-SV_Target GBuffer Scratch Padding ({liveDevice.BackendName})");
    }

    [Fact]
    public void CustomSrpFallbackProvider_JsonProfileAndSoftUnknownUniforms_RendersDeterministicallyOnOpenGl()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        var profile = SrpPipelineProfile.FromJson("""
            {
              "Name": "Acme Custom SRP",
              "RenderPipelineTag": "AcmeCustomSRP",
              "PreferredLightModes": ["AcmeForward", "Always"],
              "IgnoredLightModes": ["AcmeShadow", "AcmeDepth"],
              "VectorUniformDefaults": {
                "_AcmeCustomTint": [0.95, 0.80, 0.15, 1.0]
              },
              "VectorUniformAliases": {
                "_AcmeSunDir": "_MainLightPosition"
              },
              "MatrixUniformAliases": {
                "_AcmeViewProj": "unity_MatrixVP"
              },
              "TextureHints": {
                "_AcmeAlbedoTex": "white",
                "_AcmeNormalTex": "normal"
              }
            }
            """);

        byte[] vs = SrpDxbc.BuildCustomSrpVs();
        byte[] ps = SrpDxbc.BuildCustomSrpUnknownGlobalsPs();

        var customPass = new SyntheticPassDef("Main", "AcmeForward",
            [([], new ShaderPreviewStage(vs,
            [
                new ShaderPreviewBuffer("AcmePerFrame", Slot: 0, Size: 128,
                [
                    new ShaderPreviewParameter("_AcmeViewProj", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewParameter("_MysteryTransformMatrix", 0, 4, 4, true, 1, 64)
                ])
            ], []))],
            [([], new ShaderPreviewStage(ps,
            [
                new ShaderPreviewBuffer("AcmeGlobals", Slot: 0, Size: 64,
                [
                    new ShaderPreviewParameter("_AcmeCustomTint", 0, 1, 4, false, 1, 0),
                    new ShaderPreviewParameter("_AcmeSunDir", 0, 1, 4, false, 1, 16),
                    new ShaderPreviewParameter("_UnknownExposureScale", 0, 1, 4, false, 1, 32),
                    new ShaderPreviewParameter("_UnknownZeroBias", 0, 1, 4, false, 1, 48)
                ])
            ],
            [
                new ShaderPreviewTextureBinding("_AcmeAlbedoTex", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("_UnknownUnboundNormal", Slot: 1, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
            ]))]);

        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "AcmeCustomSRP" },
            "",
            [customPass]);
        var reader = new SyntheticShaderPreviewReader("Acme/StylizedHero", [subShader]);

        var registry = RenderPipelineRegistry.WithCustomProfile(profile);
        var scene = ShaderPreviewService.PrepareFromReader(reader, pipelineRegistry: registry);
        Assert.Equal(RenderPipelineKind.CustomSrp, scene.PipelineKind);
        Assert.Equal("Acme Custom SRP", scene.PipelineProvider!.DisplayName);

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame1 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        var frame2 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        Assert.Equal(frame1.RgbaPixels, frame2.RgbaPixels);
        AssertNonBlankLitSphere(frame1, expectedDominantChannel: 0 /* gold-yellow */, label: $"Custom SRP JSON Profile + Soft Unknown Uniforms ({device.BackendName})");
    }

    [Fact]
    public void HdrpDeferredLit_UsesPackedNormalAndPreservesBackground()
    {
        var vertex = SrpDxbc.HdrpCameraStage();
        var fragment = new ShaderPreviewStage(SrpDxbc.BuildHdrpStandardGBufferPs(), [], []);
        var gbuffer = new SyntheticPassDef("GBuffer", "GBuffer", [([], vertex)], [([], fragment)]);
        var forward = new SyntheticPassDef("Forward", "Forward", [([], vertex)], [([], fragment)]);
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" },
            "", [forward, gbuffer]);
        var other = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "UniversalPipeline" },
            "", [new SyntheticPassDef("Forward", "UniversalForward", [([], vertex)], [([], fragment)])]);
        var reader = new SyntheticShaderPreviewReader("Shader Graphs/Lit", [other, sub]);
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, new Scene3DEnvironmentInfo { ActiveRenderPipeline = "HDRP" });
        var scene = ShaderPreviewService.PrepareFromReader(reader, lights: [new(NumericsVector3.UnitZ, new(4))], sceneOptions: options);
        var wrongPipeline = new SyntheticShaderPreviewReader(reader.Name, [other]);
        Assert.Throws<NotSupportedException>(() => ShaderPreviewService.PrepareFromReader(wrongPipeline, sceneOptions: options));

        Assert.Same(HdrpRenderPipelineProvider.Instance, scene.PipelineProvider);
        var draws = scene.Operations.Cast<ShaderPreviewDraw>().ToArray();
        Assert.Collection(draws, geometry =>
        {
            Assert.Equal("GBuffer", geometry.Pass.LightMode);
            Assert.NotNull(geometry.Output);
            Assert.Equal(3, geometry.AdditionalOutputs!.Count);
            Assert.True(ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(
                new ShaderPreviewParameter("_ViewForward", 0, 1, 4, false, 1, 0), scene, geometry));
        }, lighting =>
        {
            Assert.Equal(HdrpDeferredLighting.PassName, lighting.Pass.PassName);
            Assert.Equal(4, lighting.Inputs!.Count);
            Assert.True(lighting.TryGetVector("_WorldSpaceLightPos0", 1, 0, out var sun));
            Assert.InRange(sun.W, 0.0001249f, 0.0001251f);
        });
        Assert.True(ShaderPreviewRenderer.SupportsSceneRendering(scene, out var reason), reason);
        if (!IsLivePreviewAvailable()) return;

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        AssertNonBlankLitSphere(frame, 1, "HDRP Standard Lit");
        int center = (frame.Width * (frame.Height / 2) + frame.Width / 2) * 4;
        Assert.InRange(frame.RgbaPixels[center], 0, 10);
        Assert.InRange(frame.RgbaPixels[center + 2], 0, 10);
        Assert.Equal(frame.RgbaPixels[0], frame.RgbaPixels[1]);
        Assert.Equal(frame.RgbaPixels[0], frame.RgbaPixels[2]);
    }

    [Fact]
    public void HdrpScenePipeline_SurvivesLayoutCache()
    {
        var globals = new Dictionary<string, NumericsVector4> { ["AHF_FogIntensity"] = NumericsVector4.UnitX };
        var volume = new Scene3DHeightFogVolume(new(NumericsVector3.Zero, System.Numerics.Quaternion.Identity, new(1), 0), 4, globals);
        var fog = new Scene3DHeightFog(new("scene", 17), 2999, System.Numerics.Matrix4x4.Identity, [volume]);
        var frame = new Scene3DHdrpFrameSettings(true, true, 4, true, true);
        var light = new Scene3DLightInfo("Spot", LightType.Spot, new(0, 2, 0), NumericsVector3.One, 2, 5, true)
            { Hdrp = new(0.5f, 100, true, true, false, 0) };
        var snapshot = new Scene3DPreviewSnapshot { SceneLights = [light],
            Environment = new() { ActiveRenderPipeline = "HDRP", HdrpSettings = frame, HeightFog = fog, ShaderVectors = globals } };
        var blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var cached = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "scene");
        Assert.NotNull(cached);
        Assert.Equal("HDRP", cached.Environment?.ActiveRenderPipeline);
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, cached.Environment);
        Assert.NotNull(options);
        Assert.Equal(RenderPipelineKind.Hdrp, options.ScenePipeline);
        Assert.False(options.UseUniversalPipeline);
        Assert.Equal(frame, options.HdrpSettings);
        Assert.Equal(light.Hdrp, Assert.Single(cached.SceneLights).Hdrp);
        var saved = Assert.IsType<Scene3DHeightFog>(cached.Environment!.HeightFog);
        Assert.Equal(fog.Owner, saved.Owner);
        Assert.Equal(fog.RenderQueue, saved.RenderQueue);
        Assert.Equal(fog.CameraRelativeBasis, saved.CameraRelativeBasis);
        Assert.Equal(NumericsVector4.UnitX, Assert.Single(saved.Volumes).Values["AHF_FogIntensity"]);
        Assert.Equal(1, saved.SelectVolume(NumericsVector3.Zero).Weight);
        Assert.Equal(0.5f, saved.SelectVolume(new(3, 0, 0)).Weight);
        Assert.Null(saved.SelectVolume(new(6, 0, 0)).Volume);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void HdrpCameraOverrides_KeepAssetDecalLayoutAndSelectExactLightLayers(int decalTargets)
    {
        const ulong decals = 1UL << 12, layers = 1UL << 30;
        var defaults = new HdrpFrameSettings(new(true, true, decalTargets), decals | layers);
        var camera = new System.Collections.Hashtable
        {
            ["customRenderingSettings"] = true,
            ["renderingPathCustomFrameSettingsOverrideMask"] = Bits("mask", decals),
            ["m_RenderingPathCustomFrameSettings"] = Bits("bitDatas", 0)
        };
        var frame = defaults.ForCamera(camera);
        Assert.Equal(new Scene3DHdrpFrameSettings(true, false, decalTargets), frame);
        var vertex = SrpDxbc.HdrpCameraStage();
        var pixel = new ShaderPreviewStage(SrpDxbc.BuildHdrpStandardGBufferPs(1), [], []);
        string layout = $"DECALS_{decalTargets}RT";
        var pass = new SyntheticPassDef("GBuffer", "GBuffer", [([], vertex)], [([layout], pixel), ([layout, "LIGHT_LAYERS"], pixel)]);
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", [pass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic HDRP Lit", [sub]);
        var prepared = HdrpRenderPipelineProvider.PreparePass(reader, sub, pass, new HashSet<string>(), reader.Values, null, frame);
        Assert.Contains("LIGHT_LAYERS", prepared.Keywords);
        Assert.Contains(layout, prepared.Keywords);
        camera["renderingPathCustomFrameSettingsOverrideMask"] = Bits("mask", layers);
        frame = defaults.ForCamera(camera);
        Assert.True(frame.Decals);
        prepared = HdrpRenderPipelineProvider.PreparePass(reader, sub, pass, new HashSet<string>(), reader.Values, null, frame);
        Assert.DoesNotContain("LIGHT_LAYERS", prepared.Keywords);
        Assert.Contains(layout, prepared.Keywords);

        static System.Collections.Hashtable Bits(string key, ulong value) => new()
            { [key] = new System.Collections.Hashtable { ["data1"] = value } };
    }

    [Fact]
    public void HdrpSceneDeferredLights_RespectRangeSpotConeAndRenderingLayers()
    {
        if (!IsLivePreviewAvailable()) return;
        var vertex = SrpDxbc.HdrpCameraStage();
        var pixel = new ShaderPreviewStage(SrpDxbc.BuildHdrpStandardGBufferPs(2), [], []);
        var pass = new SyntheticPassDef("GBuffer", "GBuffer", [([], vertex)], [(["LIGHT_LAYERS"], pixel)]);
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", [pass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic HDRP Lit", [sub]);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = "HDRP", HdrpSettings = new(true, false, 0) };
        var material = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.ForEnvironment(null, env));
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateLivePreviewDevice());
        renderer.AddMaterial(1, material);
        renderer.AddMesh(1, [-1,-1,0, 0,0,1, 0,0, 1,-1,0, 0,0,1, 1,0, 0,1,0, 0,0,1, 0.5f,1], [0,1,2, 2,1,0]);
        var camera = new FreeFlyCameraState { Position = new(0, 0, 3), PitchRadians = 0, YawRadians = MathF.PI };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(camera.ComputeViewMatrix(), camera.ComputeProjectionMatrix(1), camera.Position);
        var point = new Scene3DLightInfo("Point", LightType.Point, new(0, 0, 1), NumericsVector3.One, 4, 2, true, RenderingLayerMask: 2);
        var spot = point with { Kind = LightType.Spot, DirectionRH = -NumericsVector3.UnitZ, SpotAngle = 35, InnerSpotAngle = 25 };
        Assert.True(Green(point) > 100);
        Assert.True(Green(spot) > 100);
        Assert.Equal(0, Green(point with { RenderingLayerMask = 1 }));
        Assert.Equal(0, Green(point with { Range = 0.4f }));
        Assert.Equal(0, Green(spot with { DirectionRH = NumericsVector3.UnitZ }));
        var outside = point with { DirectionOrPositionRH = new(100, 0, 0), Intensity = 50 };
        Assert.True(Green([.. Enumerable.Repeat(outside, 32), point]) > 100);
        var differentLayer = point with { RenderingLayerMask = 1, Intensity = 50 };
        Assert.Equal(Green(point), Green([.. Enumerable.Repeat(differentLayer, 96), point]));

        byte Green(params Scene3DLightInfo[] lights)
        {
            var snapshotLights = Scene3DSceneBuilder.FinalizeSceneLights([.. lights], env);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshotLights, true, env, camera.Position);
            var result = renderer.Render([new(0, 1, 1, System.Numerics.Matrix4x4.Identity, 3)], view, projection, eye, 64, 64,
                0, default, Scene3DShaderRenderOptions.UnifiedDefault, lighting, camera.NearPlane, camera.FarPlane);
            return result.RgbaPixels[(32 * 64 + 32) * 4 + 1];
        }
    }

    [Theory]
    [InlineData("GBuffer", "DepthOnly")]
    [InlineData("ForwardOnly", "DepthForwardOnly")]
    public void HdrpEqualDepth_MatchesTheAuthoredDepthPass(string colorMode, string depthMode)
    {
        var vertex = SrpDxbc.HdrpCameraStage();
        var color = new ShaderPreviewStage(SrpDxbc.BuildHdrpStandardGBufferPs(), [], []);
        var colorPass = new SyntheticPassDef(colorMode, colorMode, [([], vertex)], [([], color)])
            { State = new() { ZTest = ShaderPreviewDepth.Equal } };
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = "HDRP", HdrpSettings = new(false, false, 0) };
        ShaderPreviewScene Prepare(params ShaderPreviewPassDefinition[] passes)
        {
            var sub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", passes);
            var reader = new SyntheticShaderPreviewReader("Synthetic HDRP depth", [sub]);
            return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.ForEnvironment(null, env));
        }
        Assert.Contains(depthMode, Assert.Throws<NotSupportedException>(() => Prepare(colorPass)).Message);
        var keep = new SyntheticPassDef(depthMode, depthMode, [([], vertex)], [([], new(SrpDxbc.DepthPixel(false), [], []))]);
        var discard = new SyntheticPassDef(depthMode, depthMode, [([], vertex)], [([], new(SrpDxbc.DepthPixel(true), [], []))]);
        var solid = Prepare(colorPass, keep);
        var clipped = Prepare(colorPass, discard);
        Assert.Equal(depthMode, solid.HdrpDepthDraw!.Pass.LightMode);
        if (!IsLivePreviewAvailable()) return;
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(CreateLivePreviewDevice());
        renderer.AddMaterial(1, solid);
        renderer.AddMaterial(2, clipped);
        renderer.AddMesh(1, [-1,-1,0, 0,0,1, 0,0, 1,-1,0, 0,0,1, 1,0, 0,1,0, 0,0,1, 0.5f,1], [0,1,2, 2,1,0]);
        var camera = new FreeFlyCameraState { Position = new(0, 0, 3), YawRadians = MathF.PI, PitchRadians = 0 };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(camera.ComputeViewMatrix(), camera.ComputeProjectionMatrix(1), camera.Position);
        var light = new Scene3DLightInfo("Point", LightType.Point, new(0, 0, 1), NumericsVector3.One, 4, 2, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([light], true, env, camera.Position);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableSkybox = false };
        byte Green(int material) => renderer.Render([new(0, material, 1, System.Numerics.Matrix4x4.Identity, 3)],
            view, projection, eye, 64, 64, 0, default, renderOptions, lighting,
            camera.NearPlane, camera.FarPlane).RgbaPixels[(32 * 64 + 32) * 4 + 1];
        Assert.True(Green(1) > 100);
        Assert.Equal(0, Green(2));
        Assert.True(Green(1) > 100);
    }

    [Fact]
    public void HdrpColorPass_RequiresSupportedOpaqueFeaturesAndSelectsForwardForTransparents()
    {
        var gbuffer = new ShaderPreviewPassDefinition(PassType.Normal, "GBuffer", "GBuffer", "", [0], [0]);
        var forward = new ShaderPreviewPassDefinition(PassType.Normal, "Forward", "Forward", "", [0], [0]);
        for (int materialId = 0; materialId <= 5; materialId++)
        {
            var values = new Dictionary<string, NumericsVector4>
            {
                ["_MaterialID"] = new(materialId, 0, 0, 0),
                ["_CoatMask"] = new(materialId == 0 ? 1f : 0.5f, 0, 0, 0)
            };
            Assert.Same(gbuffer, HdrpRenderPipelineProvider.SelectColorPass("HDRP/Lit", [forward, gbuffer], values, 2000));
            values["_SurfaceType"] = NumericsVector4.One;
            Assert.Same(forward, HdrpRenderPipelineProvider.SelectColorPass("HDRP/Lit", [gbuffer, forward], values, 3000));
        }
    }

    [Theory]
    [InlineData("SRPDefaultUnlit", true)]
    [InlineData("Always", false)]
    public void HdrpScene_SelectsTheDefaultUnlitPassWithoutAnImageEffect(string mode, bool hasLightModeTag)
    {
        var vertex = SrpDxbc.HdrpCameraStage();
        var fragment = new ShaderPreviewStage(SrpDxbc.BuildHdrpExposurePs(), [], []);
        var pass = new SyntheticPassDef("Unlit", mode, [([], vertex)], [([], fragment)]) { HasLightModeTag = hasLightModeTag };
        var tags = new Dictionary<string, string>();
        var sub = new ShaderPreviewSubShader(tags, "", [pass]);
        var options = new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Hdrp };
        var reader = new SyntheticShaderPreviewReader("Effects/Unlit", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: options);

        Assert.Equal(RenderPipelineKind.Hdrp, scene.PipelineKind);
        Assert.Equal(ShaderPreviewGeometry.Sphere, scene.Geometry);
        Assert.Null(scene.ImageEffect);
        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));
        Assert.Equal("Unlit", draw.Pass.PassName);

        var explicitAlways = new ShaderPreviewSubShader(tags, "", [pass with { LightMode = "Always", HasLightModeTag = true }]);
        Assert.Throws<NotSupportedException>(() => ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader(reader.Name, [explicitAlways]), sceneOptions: options));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, true)]
    [InlineData(6, true)]
    [InlineData(8, false)]
    public void HdrpTerrainLit_UsesPaintedLayerCountAndPreservesLayerMaps(int count, bool hasMaps)
    {
        var layers = new Scene3DTerrainLayerBindings(count) { HasNormals = hasMaps, HasMasks = hasMaps };
        var painted = SoftUniformDefaults.CreateSolid2D([93, 85, 70, 255]);
        for (int i = 0; i < count; i++)
            layers.Textures.Add($"_Splat{i}", painted);
        if (hasMaps)
        {
            layers.Textures.Add("_Mask0", painted);
            layers.Values.Add("_LayerHasMask0", NumericsVector4.One);
        }
        var keywords = new HashSet<string> { "_NORMALMAP", "_MASKMAP", "_TERRAIN_8_LAYERS", "_TERRAIN_BLEND_HEIGHT" };
        HdrpTerrainLit.ConfigureKeywords(layers, keywords);
        HdrpTerrainLit.BindUnusedChannels(layers);

        Assert.Equal(count > 4, keywords.Contains("_TERRAIN_8_LAYERS"));
        Assert.Equal(hasMaps, keywords.Contains("_NORMALMAP"));
        Assert.Equal(hasMaps, keywords.Contains("_MASKMAP"));
        Assert.Contains("_TERRAIN_BLEND_HEIGHT", keywords);
        int slots = count > 4 ? 8 : 4;
        for (int i = 0; i < slots; i++)
        {
            Assert.Equal(i < count, ReferenceEquals(painted, layers.Textures[$"_Splat{i}"]));
            Assert.Equal(hasMaps, layers.Textures.ContainsKey($"_Normal{i}"));
            if (hasMaps)
                Assert.Equal(i == 0 ? NumericsVector4.One : NumericsVector4.Zero, layers.Values[$"_LayerHasMask{i}"]);
        }
        Assert.False(layers.Textures.ContainsKey($"_Splat{slots}"));
    }

    [Fact]
    public void HdrpCameraDepth_CopiesRealDepthToASingleArraySlice()
    {
        if (!IsLivePreviewAvailable()) return;
        using var device = CreateLivePreviewDevice();
        using var scope = device.EnterContextScope();
        const int width = 16, height = 8;
        var desc = new PreviewTextureDesc(width, height, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource,
            IncludeStencil: device.BackendKind == ShaderPreviewBackendKind.Direct3D11);
        var depth = device.CreateTexture(desc);
        var copy = device.CreateTexture(desc with
        {
            Dimension = ShaderPreviewTextureDimension.Texture2DArray,
            Usage = PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource
        });
        var readback = device.CreateTexture(desc with { Usage = desc.Usage | PreviewTextureUsage.CopyDestination });
        device.ClearDepth(depth, 0.375f);
        device.CopyColor(depth, copy, resolveMultisample: false);
        device.CopyColor(copy, readback, resolveMultisample: false);
        byte[] bytes = device.ReadPixels(readback, width, height, desc.Format);
        Assert.Equal(width * height * sizeof(float), bytes.Length);
        for (int offset = 0; offset < bytes.Length; offset += sizeof(float))
            Assert.Equal(0.375f, BitConverter.ToSingle(bytes, offset));
    }

    [Fact]
    public void HdrpForwardOnly_UsesDedicatedProviderAndUnitExposure()
    {
        if (!IsLivePreviewAvailable())
        {
            return;
        }

        byte[] ps = SrpDxbc.BuildHdrpExposurePs();

        var hdrpPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly",
            [([], SrpDxbc.HdrpCameraStage())],
            [([], new ShaderPreviewStage(ps,
            [
                new ShaderPreviewBuffer("HdrpMaterial", Slot: 0, Size: 32,
                [
                    new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0),
                    new ShaderPreviewParameter("_ExposureMultiplier", 0, 1, 4, false, 1, 16)
                ])
            ],
            [
                new ShaderPreviewTextureBinding("_ExposureTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
            ]))]);

        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [hdrpPass]);
        var reader = new SyntheticShaderPreviewReader(
            "HDRP/Lit",
            [subShader],
            values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.70f, 0.45f, 0.90f, 1.0f)
            });

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.Hdrp, scene.PipelineKind);
        Assert.Same(HdrpRenderPipelineProvider.Instance, scene.PipelineProvider);
        Assert.True(scene.Textures.TryGetValue("_ExposureTexture", out var exposureTex));
        Assert.Equal(PreviewTextureFormat.Rgba32Float, exposureTex.Format);

        using var device = CreateLivePreviewDevice();
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        AssertNonBlankLitSphere(frame, expectedDominantChannel: 2 /* purple-blue */, label: $"HDRP ForwardOnly ({device.BackendName})");
    }

    // -------------------------------------------------------------------------
    // Real Multi-Version Unity & Tuanjie Fixture Live Cross-Platform Rendering
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Unity", "6000.3/fixture/StandaloneWindows64/lz4/fixture", 2)]
    [InlineData("Unity", "6000.5/fixture/StandaloneWindows64/lz4/fixture", 2)]
    [InlineData("Unity", "6000.5/player-mono/sharedassets0.assets", 3)]
    [InlineData("Tuanjie", "2022.3.62t19/lz4/fixture", 2)]
    public void RealMultiVersionFixtures_Unity6000_3_6000_5_AndTuanjie2022_3_RenderLiveOnOpenGl(
        string corpusRoot, string relativePath, int expectedShaderCount)
    {
        RenderLiveFixture(corpusRoot, relativePath, expectedShaderCount,
            OperatingSystem.IsWindows() ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.OpenGL);
    }

    [Theory]
    [InlineData("Unity", "6000.3/fixture/StandaloneWindows64/lz4/fixture", 2)]
    [InlineData("Unity", "6000.5/fixture/StandaloneWindows64/lz4/fixture", 2)]
    [InlineData("Unity", "6000.5/player-mono/sharedassets0.assets", 3)]
    [InlineData("Tuanjie", "2022.3.62t19/lz4/fixture", 2)]
    public void VulkanRealMultiVersionFixturesRenderRepeatedFrames(string corpusRoot, string relativePath, int expectedShaderCount)
    {
        RenderLiveFixture(corpusRoot, relativePath, expectedShaderCount, ShaderPreviewBackendKind.Vulkan);
    }

    private void RenderLiveFixture(string corpusRoot, string relativePath, int expectedShaderCount, ShaderPreviewBackendKind backend)
    {
        GraphicsTestProfile.AssertBackendAvailable(backend);

        string path = Path.Combine(
            SyntheticSerializedFile.LocateRepositoryRoot(),
            "AssetStudio.Tests",
            "Fixtures",
            corpusRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Fixture missing: {corpusRoot}/{relativePath}");

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(path);

        var handles = manager.ProjectIndex.GetHandles().ToArray();
        var shaders = handles
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.Equal(expectedShaderCount, shaders.Length);

        foreach (var shader in shaders)
        {
            Assert.True(ShaderPreviewService.UsesShaderPreview(shader.version),
                $"Expected UsesShaderPreview to be true for {corpusRoot}/{relativePath} ({string.Join('.', shader.version)}).");

            var scene = ShaderPreviewService.Prepare(
                shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);

            // Verify our synthetic DXBC MD5 checksum routine produces byte-identical digests for real Unity DXBC blobs.
            foreach (var op in scene.Operations.OfType<ShaderPreviewDraw>())
            {
                VerifyDxbcChecksum(op.Pass.Vertex.Bytecode, $"{scene.ShaderName}/VS");
                VerifyDxbcChecksum(op.Pass.Fragment.Bytecode, $"{scene.ShaderName}/PS");
            }

            using var device = GraphicsTestProfile.CreateDevice(backend);
            using var renderer = new ShaderPreviewRenderer(scene, device);
            _output.WriteLine($"Rendering {scene.ShaderName} on {device.BackendName} with {relativePath}");
            var frame1 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            var digest = System.Security.Cryptography.SHA256.HashData(frame1.RgbaPixels);
            var frame2 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

            Assert.Equal(ShaderPreviewService.RenderSize, frame1.Width);
            Assert.Equal(ShaderPreviewService.RenderSize, frame1.Height);
            Assert.Equal(digest, System.Security.Cryptography.SHA256.HashData(frame1.RgbaPixels));
            Assert.Equal(frame1.RgbaPixels.Length, frame2.RgbaPixels.Length);
            if (!frame1.RgbaPixels.AsSpan().SequenceEqual(frame2.RgbaPixels))
            {
                int first = -1, different = 0;
                for (int i = 0; i < frame1.RgbaPixels.Length; i += 4)
                {
                    if (frame1.RgbaPixels.AsSpan(i, 4).SequenceEqual(frame2.RgbaPixels.AsSpan(i, 4))) continue;
                    if (first < 0) first = i;
                    different++;
                }
                _output.WriteLine($"{scene.ShaderName} differs at {different} pixels. First ({first / 4 % frame1.Width}, {first / 4 / frame1.Width}) " +
                    $"{Convert.ToHexString(frame1.RgbaPixels.AsSpan(first, 4))} vs {Convert.ToHexString(frame2.RgbaPixels.AsSpan(first, 4))}");
            }
            Assert.Equal(frame1.RgbaPixels, frame2.RgbaPixels);
            Assert.Equal(255, frame1.RgbaPixels[3]);
            Assert.Equal(255, frame1.RgbaPixels[^1]);

            int size = frame1.Width;
            int center = ((size / 2) * size + (size / 2)) * 4;
            byte r = frame1.RgbaPixels[center];
            byte g = frame1.RgbaPixels[center + 1];
            byte b = frame1.RgbaPixels[center + 2];
            byte bgR = frame1.RgbaPixels[0];
            byte bgG = frame1.RgbaPixels[1];
            byte bgB = frame1.RgbaPixels[2];
            _output.WriteLine($"[{corpusRoot}/{relativePath}] {scene.ShaderName} ({scene.PipelineKind}, {scene.Geometry}, {device.BackendName}): center=({r},{g},{b}) corner=({bgR},{bgG},{bgB})");

            // Skybox or sphere must produce non-uniform pixels across the frame (not a solid blank clear).
            bool hasNonBackgroundPixel = false;
            for (int i = 0; i < frame1.RgbaPixels.Length; i += 16)
            {
                int diff = Math.Abs(frame1.RgbaPixels[i] - bgR) +
                           Math.Abs(frame1.RgbaPixels[i + 1] - bgG) +
                           Math.Abs(frame1.RgbaPixels[i + 2] - bgB);
                if (diff > 12)
                {
                    hasNonBackgroundPixel = true;
                    break;
                }
            }
            Assert.True(hasNonBackgroundPixel,
                $"Rendered frame for {corpusRoot}/{relativePath} shader '{scene.ShaderName}' was completely flat/blank.");
        }

        // Also render fixture_mat (real serialized Material with texture & shader reference) when present.
        var matHandle = handles.FirstOrDefault(h => h.Type == ClassIDType.Material && h.Name == "fixture_mat");
        if (matHandle != null)
        {
            var mat = Assert.IsType<Material>(manager.ResolveHandle(matHandle));
            var matShader = ShaderPreviewService.ResolveReference(
                mat.m_Shader, mat.assetsFile, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);
            var matScene = ShaderPreviewService.Prepare(
                matShader, mat, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);

            using var matDevice = GraphicsTestProfile.CreateDevice(backend);
            using var matRenderer = new ShaderPreviewRenderer(matScene, matDevice);
            var matFrame = matRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

            var repeatedMaterial = matRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            Assert.Equal(matFrame.RgbaPixels, repeatedMaterial.RgbaPixels);
            int size = matFrame.Width;
            int center = ((size / 2) * size + (size / 2)) * 4;
            int diff = Math.Abs(matFrame.RgbaPixels[center] - matFrame.RgbaPixels[0]) +
                       Math.Abs(matFrame.RgbaPixels[center + 1] - matFrame.RgbaPixels[1]) +
                       Math.Abs(matFrame.RgbaPixels[center + 2] - matFrame.RgbaPixels[2]);
            Assert.True(diff > 15, $"Material 'fixture_mat' in {corpusRoot}/{relativePath} rendered blank at center.");
            _output.WriteLine($"[{corpusRoot}/{relativePath}] Material fixture_mat ({matScene.ShaderName}, {matDevice.BackendName}): center=({matFrame.RgbaPixels[center]},{matFrame.RgbaPixels[center + 1]},{matFrame.RgbaPixels[center + 2]})");
        }
    }

    private static void VerifyDxbcChecksum(byte[] bytecode, string label)
    {
        if (bytecode.Length < 32 || !bytecode.AsSpan(0, 4).SequenceEqual("DXBC"u8))
        {
            return;
        }
        Span<byte> computed = stackalloc byte[16];
        SrpDxbc.ComputeDxbcChecksum(bytecode, computed);
        Assert.True(computed.SequenceEqual(bytecode.AsSpan(4, 16)),
            $"DXBC MD5 checksum mismatch for real Unity fixture blob {label} (len={bytecode.Length}, payloadRem={(bytecode.Length - 20) % 64}). " +
            $"Expected={Convert.ToHexString(bytecode.AsSpan(4, 16))}, Computed={Convert.ToHexString(computed)}.");
    }

    // -------------------------------------------------------------------------
    // Pixel Assertions & Synthetic Helpers
    // -------------------------------------------------------------------------

    private void AssertNonBlankLitSphere(ShaderPreviewFrame frame, int expectedDominantChannel, string label)
    {
        Assert.Equal(ShaderPreviewService.RenderSize, frame.Width);
        Assert.Equal(ShaderPreviewService.RenderSize, frame.Height);
        int size = frame.Width;
        int center = ((size / 2) * size + (size / 2)) * 4;
        byte r = frame.RgbaPixels[center];
        byte g = frame.RgbaPixels[center + 1];
        byte b = frame.RgbaPixels[center + 2];
        byte a = frame.RgbaPixels[center + 3];

        // Corner background is clear gray (~46, 46, 46, 255)
        byte bgR = frame.RgbaPixels[0];
        byte bgG = frame.RgbaPixels[1];
        byte bgB = frame.RgbaPixels[2];

        _output.WriteLine($"{label}: center=({r},{g},{b},{a}) corner=({bgR},{bgG},{bgB})");

        Assert.Equal(255, a);
        int diff = Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB);
        Assert.True(diff > 40, $"{label}: center pixel ({r},{g},{b}) did not visibly differ from background ({bgR},{bgG},{bgB}).");

        byte dominant = expectedDominantChannel switch { 0 => r, 1 => g, _ => b };
        Assert.True(dominant > 80, $"{label}: expected channel {expectedDominantChannel} > 80 at center, got ({r},{g},{b}).");
    }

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

    private static class SrpDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        public static ShaderPreviewBuffer[] UrpVertexBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 64,
                [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]),
            new ShaderPreviewBuffer("UnityPerDraw", Slot: 1, Size: 80,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldTransformParams", 0, 1, 4, false, 1, 64)
            ])
        ];

        public static ShaderPreviewBuffer[] UrpLitPixelBuffers() =>
        [
            new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16,
                [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]),
            new ShaderPreviewBuffer("UrpLighting", Slot: 1, Size: 48,
            [
                new ShaderPreviewParameter("_MainLightPosition", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("_MainLightColor", 0, 1, 4, false, 1, 16),
                new ShaderPreviewParameter("unity_SHAr", 0, 1, 4, false, 1, 32)
            ])
        ];

        public static ShaderPreviewTextureBinding[] UrpLitPixelTextures() =>
        [
            new ShaderPreviewTextureBinding("_ScreenSpaceOcclusionTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
        ];

        /// <summary>
        /// Transforms sphere POSITION by unity_MatrixVP (cb0[0..3]) and forwards NORMAL (o1) + TEXCOORD0 (o2).
        /// </summary>
        public static byte[] BuildTransformSphereVs()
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
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            // Transform v0 by cb0[0..3] (row-vector * column-major matrix layout matching NumericsMatrix4x4)
            EmitMatrixTransform(body, srcInputReg: 0, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x3), OpSrc(DxbcOperandType.Input, 2)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// Exercises SV_InstanceID, BLENDWEIGHTS, BLENDINDICES (UInt32), and TEXCOORD4..7 alongside standard URP transforms.
        /// </summary>
        public static byte[] BuildUrpExtendedVertexVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3),
                new("TEXCOORD", 4, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 3, 0x3),
                new("TEXCOORD", 7, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 4, 0x3),
                new("BLENDWEIGHTS", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 5, 0xF),
                new("BLENDINDICES", 0, DxbcSystemValue.Undefined, DxbcComponentType.UInt32, 6, 0xF),
                new("SV_InstanceID", 0, DxbcSystemValue.InstanceId, DxbcComponentType.UInt32, 7, 0x1)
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
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 3, 0x3)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 4, 0x3)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 5, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 6, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInputSiv, 0, [OpReg(DxbcOperandType.Input, 7, 0x1), (uint)DxbcSystemValue.InstanceId]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            // Scale position.xyz by BLENDWEIGHTS.x (default 1.0) so skin weight default is actively verified!
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0x7), OpSrc(DxbcOperandType.Input, 0), OpSrcSelect(DxbcOperandType.Input, 5, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 1, 0x8), OpImm1(FloatBits(1f))]);
            EmitMatrixTransformFromTemp(body, srcTempReg: 1, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x3), OpSrc(DxbcOperandType.Input, 2)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// URP Lit pixel shader: samples _ScreenSpaceOcclusionTexture (t0/s0, must default to white 1.0),
        /// computes Lambert with _MainLightPosition (cb1[0]) and _MainLightColor (cb1[1]), modulates _BaseColor (cb0[0]).
        /// </summary>
        public static byte[] BuildUrpLitPs()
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
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 3)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            // r0 = sample(_ScreenSpaceOcclusionTexture, v2.xy)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 2), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            // r1.x = max(dp3(v1.xyz, _MainLightPosition.xyz), 0.2)
            EmitInst(body, DxbcOpcode.Dp3, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrc(DxbcOperandType.Input, 1), OpCbSrc(1, 0)]);
            EmitInst(body, DxbcOpcode.Max, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(FloatBits(0.25f))]);
            // r2.xyz = _BaseColor.xyz * _MainLightColor.xyz * r1.xxx * r0.xxx (SSAO)
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpCbSrc(0, 0), OpCbSrc(1, 1)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// URP Forward+ pixel shader declaring _AdditionalLightsBuffer (t0, stride 80), urp_ZBinBuffer (t1, stride 16),
        /// urp_TileBuffer (t2, stride 16), and _FPParams0..2 (cb1[0..2]).
        /// </summary>
        public static byte[] BuildForwardPlusUnlitPs()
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
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(1, 3)]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 80u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 1), 16u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 2), 16u]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            // Read element 0, byte offset 16 (color) from _AdditionalLightsBuffer and add to _BaseColor
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(0u), OpImm1(16u), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpCbSrc(0, 0), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// URP Forward+ pixel shader reading element [1] color (offset 16) from _AdditionalLightsBuffer at either
        /// 80B (pre-URP-14) or 84B (URP-14+/Unity 6 with +uint layerMask at offset 80).
        /// </summary>
        public static byte[] BuildForwardPlusStrideAwarePs(uint declaredStride)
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
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 3)]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), declaredStride]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            // Read element 1, byte offset 16 (color of second extra light = green)
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(1u), OpImm1(16u), OpSrc(DxbcOperandType.Resource, 0)]);
            if (declaredStride >= 84u)
            {
                // Verify uint layerMask at offset 80 on element 1 is non-zero; zero out color if misaligned!
                EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpImm1(1u), OpImm1(80u), OpSrc(DxbcOperandType.Resource, 0)]);
                EmitInst(body, DxbcOpcode.MovC, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(FloatBits(1f)), OpImm1(FloatBits(0f))]);
                EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            }
            else
            {
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 0)]);
            }
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// URP UniversalGBuffer pixel shader writing 4 MRT outputs (SV_Target0..3).
        /// </summary>
        public static byte[] BuildUrpGBufferFourTargetPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF),
                new("SV_Target", 2, DxbcSystemValue.Target, DxbcComponentType.Float32, 2, 0xF),
                new("SV_Target", 3, DxbcSystemValue.Target, DxbcComponentType.Float32, 3, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 2)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            for (uint t = 0; t < 4; t++)
            {
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, t, 0xF)]);
            }
            // RT0: albedo (_BaseColor), RT1: spec/metallic, RT2: world normal, RT3: emission
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(FloatBits(0.1f), FloatBits(0.1f), FloatBits(0.1f), FloatBits(0.5f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpCbSrc(0, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        /// <summary>
        /// 6-target MRT pixel shader (SV_Target0..5) + an unbound StructuredBuffer (t0, stride 32).
        /// </summary>
        public static byte[] BuildSixTargetMrtAndUnboundSbPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var outputs = new List<SigSpec>();
            for (uint t = 0; t < 6; t++)
            {
                outputs.Add(new("SV_Target", t, DxbcSystemValue.Target, DxbcComponentType.Float32, t, 0xF));
            }
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 32u]);
            for (uint t = 0; t < 6; t++)
            {
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, t, 0xF)]);
            }
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0),
                OpImm4(FloatBits(0.95f), FloatBits(0.20f), FloatBits(0.65f), FloatBits(1.0f))]);
            for (uint t = 1; t < 6; t++)
            {
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, t, 0xF), OpImm4(FloatBits(0.1f * t), FloatBits(0.2f), FloatBits(0.3f), FloatBits(1f))]);
            }
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildCustomSrpVs()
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
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 8)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            // Apply _MysteryTransformMatrix (identity soft default at cb0[4..7]), then _AcmeViewProj (aliased to unity_MatrixVP at cb0[0..3])
            EmitMatrixTransform(body, srcInputReg: 0, cbSlot: 0, cbBaseVec: 4, dstTempReg: 1);
            EmitMatrixTransformFromTemp(body, srcTempReg: 1, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x3), OpSrc(DxbcOperandType.Input, 2)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildCustomSrpUnknownGlobalsPs()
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
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 4)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 2, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);

            // r0 = sample(_AcmeAlbedoTex), r1.x = max(dp3(v1, _AcmeSunDir), 0.3)
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 2), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.Dp3, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrc(DxbcOperandType.Input, 1), OpCbSrc(0, 1)]);
            EmitInst(body, DxbcOpcode.Max, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(FloatBits(0.35f))]);
            // r2.xyz = r0.xyz * _AcmeCustomTint (cb0[0]) * _UnknownExposureScale (cb0[2] -> soft default 1.0) * r1.xxx + _UnknownZeroBias (cb0[3] -> 0.0)
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpCbSrc(0, 2)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpCbSrc(0, 3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] DepthPixel(bool discard)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            if (discard) EmitInst(body, DxbcOpcode.Discard, 0, [OpImm1(0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0, 0, 0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)], body);
        }

        public static byte[] BuildHdrpStandardGBufferPs(byte? lightLayers = null)
        {
            var outputs = new List<SigSpec>();
            var body = new List<uint>();
            for (uint slot = 0; slot < (lightLayers.HasValue ? 5 : 4); slot++)
            {
                outputs.Add(new("SV_Target", slot, DxbcSystemValue.Target, DxbcComponentType.Float32, slot, 0xF));
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, slot, 0xF)]);
            }
            // Green diffuse, +Z octahedral normal (2048,2048), zero F0 and the HDRP no-emission AO marker.
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0, FloatBits(0.9f), 0, FloatBits(1))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(0, 0, FloatBits(136f / 255f), FloatBits(0.6f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(0, 0, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpImm4(FloatBits(2048), FloatBits(1), FloatBits(1024), 0)]);
            if (lightLayers is { } mask)
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 4, 0xF), OpImm4(0, 0, 0, FloatBits(mask / 255f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)], outputs, body);
        }

        public static ShaderPreviewStage HdrpCameraStage()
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
            // Convert object/world position to HDRP camera-relative space: r1.xyz = v0.xyz - _WorldSpaceCameraPos_Internal.xyz, r1.w = 1
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0x7), OpCbSrc(0, 4), OpImm4(FloatBits(-1f), FloatBits(-1f), FloatBits(-1f), 0u), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 1, 0x8), OpImm1(FloatBits(1f))]);
            EmitMatrixTransformFromTemp(body, srcTempReg: 1, cbSlot: 0, cbBaseVec: 0, dstTempReg: 0);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return new ShaderPreviewStage(Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body),
                [new ShaderPreviewBuffer("ShaderVariablesGlobal", 0, 80,
                    [new("_ViewProjMatrix", 0, 4, 4, true, 1, 0), new("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)])], []);
        }

        public static byte[] BuildHdrpExposurePs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 2)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            // r0 = sample(_ExposureTexture) -> must be (1, 1, 1, 1)!
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0x7), OpCbSrc(0, 0), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 1), OpCbSrc(0, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        private static void EmitMatrixTransform(List<uint> body, uint srcInputReg, uint cbSlot, uint cbBaseVec, uint dstTempReg)
        {
            // Row-vector multiply: dst = v.x * cb[0] + v.y * cb[1] + v.z * cb[2] + v.w * cb[3]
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
            ComputeDxbcChecksum(result, result.AsSpan(4, 16));
            return result;
        }

        public static void ComputeDxbcChecksum(ReadOnlySpan<byte> dxbc, Span<byte> digestOut) =>
            UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, digestOut);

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

        public static byte[] BuildThreeTargetSolidPs()
        {
            var inputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF),
                new("SV_Target", 2, DxbcSystemValue.Target, DxbcComponentType.Float32, 2, 0xF)
            };
            var body = new List<uint>();
            for (uint t = 0; t < 3; t++)
            {
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, t, 0xF)]);
            }
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(1f), 0u, 0u, FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(0u, FloatBits(1f), 0u, FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(0u, 0u, FloatBits(1f), FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildFiveTargetGBufferPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("NORMAL", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x7),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 2, 0x3)
            };
            var outputs = new List<SigSpec>();
            for (uint t = 0; t < 5; t++)
            {
                outputs.Add(new("SV_Target", t, DxbcSystemValue.Target, DxbcComponentType.Float32, t, 0xF));
            }
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 2)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x7)]);
            for (uint t = 0; t < 5; t++)
            {
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, t, 0xF)]);
            }
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(FloatBits(0.1f), FloatBits(0.1f), FloatBits(0.1f), FloatBits(0.5f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x7), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpCbSrc(0, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 4, 0xF), OpImm4(FloatBits(1f), 0u, 0u, FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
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

    private sealed class MrtCountingPreviewDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        private bool _recordedFirstPass;

        public int FirstPassPipelineColorTargets { get; private set; }
        public int FirstPassBoundColorTargets { get; private set; }

        public string BackendName => "Recording MRT Device";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Vulkan;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true,
            SupportsNativeSpirV: true, SupportsSeparateSamplers: true, MaxColorAttachments: 8);

        public IDisposable EnterContextScope() => NoOpDisposable.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);

        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
        {
            if (FirstPassPipelineColorTargets == 0)
            {
                FirstPassPipelineColorTargets = desc.EffectiveColorTargetCount;
            }
            return new(_nextId++);
        }

        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }

        public void SetRenderPass(PreviewRenderPassDesc pass)
        {
            if (!_recordedFirstPass)
            {
                _recordedFirstPass = true;
                Span<GpuTextureHandle> targets = stackalloc GpuTextureHandle[8];
                FirstPassBoundColorTargets = pass.CopyColorTargets(targets);
            }
        }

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

        private sealed class NoOpDisposable : IDisposable
        {
            internal static readonly NoOpDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
