#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UrpDeferredAndLegacyStrippedTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<bool> D3D11Supported = new(static () =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());

    private static readonly Lazy<(bool Available, string? Reason)> VulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: false);
        return (available, reason);
    });

    private static readonly ShaderPreviewStage MinimalDxbcStage = new([0x44, 0x58, 0x42, 0x43], [], []);

    // =========================================================================
    // 1. URP Deferred Lighting Resolve DXBC + SPIR-V + GLSL Parity & Math
    // =========================================================================

    [Fact]
    public void UrpDeferredLighting_EmbeddedDxbcBlobs_HaveValidMd5AndTranslateCleanlyToSpirVAndGlsl()
    {
        VerifyEmbeddedDxbc("PreviewVertexBytecode", UrpDeferredLighting.PreviewVertexBytecode);
        VerifyEmbeddedDxbc("PreviewPixelBytecode", UrpDeferredLighting.PreviewPixelBytecode);
        VerifyEmbeddedDxbc("ScenePixelBytecode", UrpDeferredLighting.ScenePixelBytecode);

        var glslProfile = new GlslTargetProfile(430, true, true, true, true, true, true);
        var previewGlsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            UrpDeferredLighting.PreviewVertexBytecode,
            UrpDeferredLighting.PreviewPixelBytecode,
            glslProfile));
        Assert.NotNull(previewGlsl.Vertex);
        Assert.NotNull(previewGlsl.Fragment);
        Assert.Contains("gl_Position", previewGlsl.Vertex!.GlslSource, StringComparison.Ordinal);

        var sceneGlsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            SceneRendererBuiltinShaders.FullscreenVs,
            UrpDeferredLighting.ScenePixelBytecode,
            glslProfile));
        Assert.NotNull(sceneGlsl.Vertex);
        Assert.NotNull(sceneGlsl.Fragment);
        Assert.Contains("discard", sceneGlsl.Fragment!.GlslSource, StringComparison.Ordinal);

        static void VerifyEmbeddedDxbc(string name, byte[] dxbc)
        {
            Assert.True(dxbc.Length >= 36, $"{name}: bytecode too short");
            Span<byte> computed = stackalloc byte[16];
            UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, computed);
            Assert.True(dxbc.AsSpan(4, 16).SequenceEqual(computed), $"{name}: DXBC MD5 checksum mismatch");

            var parsed = DxbcParser.Parse(dxbc);
            byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(parsed, VulkanShaderTargetProfile.DefaultVulkan11);
            Assert.True(spirv.Length >= 20, $"{name}: SPIR-V output too small");
            Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(0, 4)));
        }
    }

    [Fact]
    public void UrpDeferredLighting_OctahedralNormal888_RoundTripsAccuratelyAcrossAllOctantsAndPoles()
    {
        NumericsVector3[] samples =
        [
            NumericsVector3.UnitX,
            -NumericsVector3.UnitX,
            NumericsVector3.UnitY,
            -NumericsVector3.UnitY,
            NumericsVector3.UnitZ,
            -NumericsVector3.UnitZ,
            NumericsVector3.Normalize(new(1f, 1f, 1f)),
            NumericsVector3.Normalize(new(-1f, 1f, 1f)),
            NumericsVector3.Normalize(new(1f, -1f, 1f)),
            NumericsVector3.Normalize(new(-1f, -1f, 1f)),
            NumericsVector3.Normalize(new(1f, 1f, -1f)),
            NumericsVector3.Normalize(new(-1f, 1f, -1f)),
            NumericsVector3.Normalize(new(1f, -1f, -1f)),
            NumericsVector3.Normalize(new(-1f, -1f, -1f)),
            NumericsVector3.Normalize(new(0.23f, 0.91f, -0.34f)),
            NumericsVector3.Normalize(new(-0.77f, -0.19f, -0.61f))
        ];

        foreach (var n in samples)
        {
            var packed = UrpDeferredLighting.PackOctNormal888(n);
            Assert.InRange(packed.X, 0f, 1f);
            Assert.InRange(packed.Y, 0f, 1f);
            Assert.InRange(packed.Z, 0f, 1f);

            var unpacked = UrpDeferredLighting.UnpackOctNormal888(packed);
            float dot = NumericsVector3.Dot(n, unpacked);
            Assert.True(dot > 0.9999f, $"Oct888 round-trip drifted for {n}: packed={packed}, unpacked={unpacked}, dot={dot}");
        }
    }

    [Fact]
    public void UrpDeferredLighting_UsesOctahedralNormals_DetectsKeywordAndStrippedPackFloat2To888Bytecode()
    {
        var rawPs = DeferredDxbc.BuildGBufferPsStage(
            new(0.8f, 0.2f, 0.2f, 0f),
            new(0.04f, 0f, 0f, 1f),
            new(0f, 0f, 1f, 0.5f),
            NumericsVector4.Zero,
            embedOctPack4095Constant: false,
            declareBakedGiSh: false);
        var vs = DeferredDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true };

        var rawPass = new LegacyShaderPreviewPass("Synthetic/Raw", "GBuffer", "UniversalGBuffer", [], state, vs, rawPs);
        Assert.False(UrpDeferredLighting.UsesOctahedralNormals(rawPass));
        Assert.False(UrpDeferredLighting.WritesBakedGiOrIbl(rawPass));

        var keywordOctPass = new LegacyShaderPreviewPass("Synthetic/KwOct", "GBuffer", "UniversalGBuffer", ["_GBUFFER_NORMALS_OCT"], state, vs, rawPs);
        Assert.True(UrpDeferredLighting.UsesOctahedralNormals(keywordOctPass));

        // Stripped-keyword Shader Graph deferred pass: empty Keywords[], yet SHDR/SHEX embeds PackFloat2To888 (4095.5f).
        var strippedOctPs = DeferredDxbc.BuildGBufferPsStage(
            new(0.8f, 0.2f, 0.2f, 0f),
            new(0.04f, 0f, 0f, 1f),
            new(UrpDeferredLighting.PackOctNormal888(NumericsVector3.UnitZ), 0.5f),
            NumericsVector4.Zero,
            embedOctPack4095Constant: true,
            declareBakedGiSh: true);
        var strippedOctPass = new LegacyShaderPreviewPass("Synthetic/StrippedOct", "GBuffer", "UniversalGBuffer", [], state, vs, strippedOctPs);
        Assert.True(UrpDeferredLighting.ContainsOctahedralPackBytecode(strippedOctPs.Bytecode));
        Assert.True(UrpDeferredLighting.UsesOctahedralNormals(strippedOctPass));
        Assert.True(UrpDeferredLighting.WritesBakedGiOrIbl(strippedOctPass));
    }

    // =========================================================================
    // 2. URP Deferred Pass Routing, Keywords, and Standalone MRT Post-Processing
    // =========================================================================

    [Fact]
    public void UrpProvider_DeferredPassSelectionAndKeywords_RouteOpaqueGBufferAndForwardTransparentCorrectly()
    {
        var forwardPass = new SyntheticPassDef("ForwardLit", "UniversalForward", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var gbufferPass = new SyntheticPassDef("GBuffer", "UniversalGBuffer",
            [([], MinimalDxbcStage)],
            [
                ([], MinimalDxbcStage),
                (["_GBUFFER_NORMALS_OCT", "_MAIN_LIGHT_SHADOWS_CASCADE", "_SHADOWS_SOFT", "_DBUFFER_MRT2", "_DECAL_LAYERS", "_REFLECTION_PROBE_BLENDING", "_REFLECTION_PROBE_BOX_PROJECTION"], MinimalDxbcStage)
            ]);
        var forwardOnlyPass = new SyntheticPassDef("ForwardOnly", "UniversalForwardOnly", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var depthOnlyPass = new SyntheticPassDef("DepthOnly", "DepthOnly", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var outlinePass = new SyntheticPassDef("Outline", "SRPDefaultUnlit", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Front, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };

        var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["RenderPipeline"] = "UniversalPipeline" };
        var litSub = new ShaderPreviewSubShader(tags, "", [forwardPass, gbufferPass, depthOnlyPass]);
        var litReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [litSub]);

        var deferredSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 1,
            DecalTechnique: 1,
            DBufferSurfaceData: 1,
            DecalLayers: true,
            ReflectionProbeBlending: true,
            ReflectionProbeBoxProjection: true);
        var forwardSettings = new Scene3DUrpRendererSettings(RenderingMode: 0);

        // Deferred mode + opaque -> selects UniversalGBuffer.
        Assert.Same(gbufferPass, UrpRenderPipelineProvider.SelectDeferredOrForwardColorPass(litReader, litSub, litSub.Passes, deferredSettings, isTransparent: false));
        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(litReader, gbufferPass, litSub.Passes, BuiltInLightingPass.None, 1, deferredSettings, isTransparent: false));
        Assert.False(UrpRenderPipelineProvider.Instance.IsColorPass(litReader, forwardPass, litSub.Passes, BuiltInLightingPass.None, 1, deferredSettings, isTransparent: false));

        // Deferred mode + transparent -> routes cleanly to UniversalForward over deferred color.
        Assert.Same(forwardPass, UrpRenderPipelineProvider.SelectDeferredOrForwardColorPass(litReader, litSub, litSub.Passes, deferredSettings, isTransparent: true));
        // Forward mode + opaque -> stays on UniversalForward.
        Assert.Same(forwardPass, UrpRenderPipelineProvider.SelectDeferredOrForwardColorPass(litReader, litSub, litSub.Passes, forwardSettings, isTransparent: false));

        // UniversalForwardOnly shader stays on forward even in Deferred mode.
        var fwdOnlySub = new ShaderPreviewSubShader(tags, "", [forwardOnlyPass, gbufferPass]);
        var fwdOnlyReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/ComplexForwardOnly", [fwdOnlySub]);
        Assert.Same(forwardOnlyPass, UrpRenderPipelineProvider.SelectDeferredOrForwardColorPass(fwdOnlyReader, fwdOnlySub, fwdOnlySub.Passes, deferredSettings, isTransparent: false));

        // Deferred-only shader (NO UniversalForward pass) selects UniversalGBuffer + explicit secondary outline even without Deferred renderer settings.
        var deferredOnlySub = new ShaderPreviewSubShader(tags, "", [gbufferPass, outlinePass, depthOnlyPass]);
        var deferredOnlyReader = new SyntheticShaderPreviewReader("Synthetic/UrpDeferredOnly", [deferredOnlySub]);
        Assert.Same(gbufferPass, UrpRenderPipelineProvider.SelectDeferredOrForwardColorPass(deferredOnlyReader, deferredOnlySub, deferredOnlySub.Passes, forwardSettings, isTransparent: false));
        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(deferredOnlyReader, gbufferPass, deferredOnlySub.Passes, BuiltInLightingPass.None, 1));
        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(deferredOnlyReader, outlinePass, deferredOnlySub.Passes, BuiltInLightingPass.None, 1));

        // BuildDeferredGBufferPassKeywords turns on declared oct normals, shadows, DBuffer, and reflection probe keywords.
        var (kws, allowed) = UrpRenderPipelineProvider.BuildDeferredGBufferPassKeywords(
            litReader, gbufferPass, new HashSet<string>(StringComparer.Ordinal), deferredSettings,
            preferOctahedralNormals: true, hasMainLightShadows: true, softShadows: true, hasLightmaps: false);
        Assert.Contains("_GBUFFER_NORMALS_OCT", kws);
        Assert.Contains("_MAIN_LIGHT_SHADOWS_CASCADE", kws);
        Assert.Contains("_SHADOWS_SOFT", kws);
        Assert.Contains("_DBUFFER_MRT2", kws);
        Assert.Contains("_DECAL_LAYERS", kws);
        Assert.Contains("_REFLECTION_PROBE_BLENDING", kws);
        Assert.Contains("_REFLECTION_PROBE_BOX_PROJECTION", kws);
        Assert.Contains("_GBUFFER_NORMALS_OCT", allowed);

        // PostProcessOperations wraps deferred-only draws in 4 MRT outputs and appends URP Deferred Resolve.
        var preparedPass = litReader.PreparePass(litSub, gbufferPass, kws, new Dictionary<string, NumericsVector4>());
        var light = new ShaderPreviewLight(new NumericsVector3(0.4f, 0.7f, 0.5f), NumericsVector3.One);
        var vals = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var postOps = UrpRenderPipelineProvider.Instance.PostProcessOperations(
            deferredOnlyReader, deferredOnlySub,
            [new ShaderPreviewDraw(preparedPass, light)],
            [light], vals, new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal), 256);
        Assert.Equal(2, postOps.Count);
        var mrtDraw = Assert.IsType<ShaderPreviewDraw>(postOps[0]);
        Assert.NotNull(mrtDraw.Output);
        Assert.Equal(3, mrtDraw.AdditionalOutputs?.Count);
        Assert.True(mrtDraw.UseSceneDepthForOutput);
        var resolveDraw = Assert.IsType<ShaderPreviewDraw>(postOps[1]);
        Assert.Equal(UrpDeferredLighting.PassName, resolveDraw.Pass.PassName);
        Assert.Equal(UrpDeferredLighting.NormalEncodingOctahedral888, vals["_UrpDeferredParams"].X);
    }

    // =========================================================================
    // 3. Live D3D11 + Vulkan GPU Tests: URP Deferred GBuffer Rendering & Parity
    // =========================================================================

    [Fact]
    public void UrpDeferredScene_DeferredOnlyMetallicSpecularEmissionAndOctNormals_MatchBetweenD3D11AndVulkan()
    {
        bool hasD3D11 = D3D11Supported.Value;
        bool hasVulkan = VulkanAvailability.Value.Available;
        if (!hasD3D11 && !hasVulkan)
        {
            _output.WriteLine($"Skipping live GPU test: D3D11={hasD3D11}, Vulkan={hasVulkan} ({VulkanAvailability.Value.Reason}).");
            return;
        }

        const int size = 160;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        // 4 deferred-only quads across X:
        // 1) Metallic gold (raw signed normal, metallic reflectivity 0.90, smooth 0.85, no baked GI -> uses fallback ambient)
        // 2) Specular cyan-tinted dielectric (MaterialFlagSpecularSetup = 8, specular RGB in GBuf1)
        // 3) Octahedral-encoded emerald (_GBUFFER_NORMALS_OCT packed via PackOctNormal888, stripped keyword bytecode!)
        // 4) Emissive / Baked GI purple (GBuf3 = (0.75, 0.12, 0.85), unity_SHAr declared -> NO fallback IBL double-count)
        var nFront = NumericsVector3.Normalize(new(0f, 0f, 1f));
        var nOct = UrpDeferredLighting.PackOctNormal888(NumericsVector3.Normalize(new(0.25f, 0.15f, 0.95f)));

        var matMetallic = BuildUrpDeferredOnlyMaterial(
            "Synthetic/DeferredMetallic",
            gb0: new(0.92f, 0.72f, 0.25f, 0f),
            gb1: new(0.90f, 0f, 0f, 1f),
            gb2: new(nFront, 0.85f),
            gb3: NumericsVector4.Zero,
            octNormals: false,
            strippedKeywordOct: false,
            writesBakedGi: false);

        var matSpecular = BuildUrpDeferredOnlyMaterial(
            "Synthetic/DeferredSpecular",
            gb0: new(0.75f, 0.18f, 0.14f, UrpDeferredLighting.MaterialFlagSpecularSetup / 255f),
            gb1: new(0.18f, 0.72f, 0.95f, 1f),
            gb2: new(nFront, 0.88f),
            gb3: NumericsVector4.Zero,
            octNormals: false,
            strippedKeywordOct: false,
            writesBakedGi: false);

        var matOct = BuildUrpDeferredOnlyMaterial(
            "Synthetic/DeferredOctStripped",
            gb0: new(0.10f, 0.78f, 0.10f, 0f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(nOct, 0.22f),
            gb3: NumericsVector4.Zero,
            octNormals: true,
            strippedKeywordOct: true,
            writesBakedGi: false);

        var matEmissiveBakedGi = BuildUrpDeferredOnlyMaterial(
            "Synthetic/DeferredBakedGi",
            gb0: new(0.05f, 0.05f, 0.05f, UrpDeferredLighting.MaterialFlagSpecularHighlightsOff / 255f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(nFront, 0.15f),
            gb3: new(0.75f, 0.12f, 0.85f, 1f),
            octNormals: false,
            strippedKeywordOct: false,
            writesBakedGi: true);

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.45f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.5f, 0f, 0f), 4.5f),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.45f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.5f, 0f, 0f), 4.5f),
            new(2, 3, 1, NumericsMatrix4x4.CreateScale(0.45f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation( 0.5f, 0f, 0f), 4.5f),
            new(3, 4, 1, NumericsMatrix4x4.CreateScale(0.45f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation( 1.5f, 0f, 0f), 4.5f),
        ];

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1)
        };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Normalize(new(0.2f, 0.15f, -1f)), NumericsVector3.One, 1.6f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);

        byte[] RenderWith(IShaderPreviewDevice device)
        {
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMaterial(1, matMetallic);
            renderer.AddMaterial(2, matSpecular);
            renderer.AddMaterial(3, matOct);
            renderer.AddMaterial(4, matEmissiveBakedGi);
            AddUnitQuadMesh(renderer, 1);
            var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);
            return frame.RgbaPixels.ToArray();
        }

        byte[]? d3dPixels = hasD3D11 ? RenderWith(new D3D11PreviewDevice()) : null;
        byte[]? vkPixels = hasVulkan ? RenderWith(new VulkanPreviewDevice(forceSoftware: false)) : null;

        byte[] primary = d3dPixels ?? vkPixels!;
        var (mx, my) = ProjectWorldToPixel(new(-1.5f, 0f, 0f), view, projection, size, size);
        var (sx, sy) = ProjectWorldToPixel(new(-0.5f, 0f, 0f), view, projection, size, size);
        var (ox, oy) = ProjectWorldToPixel(new( 0.5f, 0f, 0f), view, projection, size, size);
        var (ex, ey) = ProjectWorldToPixel(new( 1.5f, 0f, 0f), view, projection, size, size);

        var pxMetal = ReadPixel(primary, size, mx, my);
        var pxSpec = ReadPixel(primary, size, sx, sy);
        var pxOct = ReadPixel(primary, size, ox, oy);
        var pxEmissive = ReadPixel(primary, size, ex, ey);
        _output.WriteLine($"URP Deferred quads: metal={pxMetal}, spec={pxSpec}, oct={pxOct}, emissive={pxEmissive}");

        // Metallic gold: warm R > G > B and clearly lit
        Assert.True(pxMetal.R > 90 && pxMetal.R > pxMetal.B + 30, $"Expected lit metallic gold: {pxMetal}");
        // Specular setup: red diffuse + cool cyan specular highlight visible
        Assert.True(pxSpec.R > 80 && pxSpec.B > 50, $"Expected specular-workflow response: {pxSpec}");
        // Stripped-keyword Oct888 green quad: bright emerald G >> R, B
        Assert.True(pxOct.G > 110 && pxOct.G > pxOct.R + 40 && pxOct.G > pxOct.B + 35, $"Expected lit Oct888 emerald quad: {pxOct}");
        // Emissive / Baked GI purple quad: strong R & B, low G
        Assert.True(pxEmissive.R > 120 && pxEmissive.B > 130 && pxEmissive.G < pxEmissive.R - 45, $"Expected emissive/GI purple quad: {pxEmissive}");

        if (d3dPixels != null && vkPixels != null)
        {
            double mad = ComputeRgbMad(d3dPixels, vkPixels);
            _output.WriteLine($"URP Deferred D3D11 vs Vulkan MAD = {mad:F4}");
            Assert.True(mad <= 1.0, $"Expected tight D3D11 vs Vulkan parity for URP Deferred, got MAD={mad:F4}");
        }
    }

    [Fact]
    public void UrpDeferredScene_ShadowsReceiveShadowsOffAdditionalLightsFogAndTransparentComposite_WorkAcrossBackends()
    {
        bool hasD3D11 = D3D11Supported.Value;
        bool hasVulkan = VulkanAvailability.Value.Available;
        if (!hasD3D11 && !hasVulkan)
        {
            _output.WriteLine($"Skipping live GPU test: D3D11={hasD3D11}, Vulkan={hasVulkan} ({VulkanAvailability.Value.Reason}).");
            return;
        }

        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var nFront = new NumericsVector3(0f, 0f, 1f);

        // 1. Directional shadow + MaterialFlagReceiveShadowsOff bypass + transparent forward overlay + fog + punctual point light
        var matReceiver = BuildUrpDeferredOnlyMaterial(
            "Synthetic/DeferredShadowReceiver",
            gb0: new(0.8f, 0.8f, 0.8f, 0f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(nFront, 0.2f),
            gb3: NumericsVector4.Zero,
            octNormals: false, strippedKeywordOct: false, writesBakedGi: true);

        var matNoShadow = BuildUrpDeferredOnlyMaterial(
            "Synthetic/DeferredNoShadow",
            gb0: new(0.8f, 0.8f, 0.8f, UrpDeferredLighting.MaterialFlagReceiveShadowsOff / 255f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(nFront, 0.2f),
            gb3: NumericsVector4.Zero,
            octNormals: false, strippedKeywordOct: false, writesBakedGi: true);

        var matTransparentBlue = BuildUrpForwardTransparentMaterial("Synthetic/TransparentOverlay", new(0.08f, 0.28f, 0.95f, 0.85f));

        byte[] RenderScenario(IShaderPreviewDevice device, bool enableShadows, bool enableFog, bool usePointLightOnly, bool includeTransparent)
        {
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMaterial(1, matReceiver);
            renderer.AddMaterial(2, matNoShadow);
            renderer.AddMaterial(3, matTransparentBlue);
            AddUnitQuadMesh(renderer, 1);

            var drawList = new List<Scene3DShaderDraw>
            {
                // Left receiver (receives shadows), right receiver (ReceiveShadowsOff), plus occluder in front of both when shadows enabled
                new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.1f, 2.0f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.2f, 0f, 0f), 5.0f),
                new(1, 2, 1, NumericsMatrix4x4.CreateScale(1.1f, 2.0f, 1f) * NumericsMatrix4x4.CreateTranslation( 1.2f, 0f, 0f), 5.0f),
            };
            if (enableShadows)
            {
                // Small occluder positioned toward the sun (between light and receivers) without covering the camera view of the receivers
                drawList.Add(new(2, 1, 1, NumericsMatrix4x4.CreateScale(3.0f, 0.8f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 1.6f, 1.5f), 3.5f));
            }
            if (includeTransparent)
            {
                drawList.Add(new(3, 3, 1, NumericsMatrix4x4.CreateScale(0.75f, 0.75f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.2f, 0f, 0.3f), 4.7f));
            }

            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1),
                HasRenderSettings = true,
                FogEnabled = enableFog,
                FogMode = enableFog ? 1 : 0, // Linear fog
                LinearFogStart = 1.0f,
                LinearFogEnd = 6.0f,
                FogColor = new(0.1f, 0.85f, 0.9f)
            };

            List<Scene3DLightInfo> lights = [];
            if (usePointLightOnly)
            {
                // Dim directional light + bright orange point light right in front of left quad (RH +1.2 -> LH -1.2)
                lights.Add(new("DimSun", LightType.Directional, new(0f, 0f, -1f), new(0.01f, 0.01f, 0.01f), 0.01f, 0f, true));
                lights.Add(new("WarmPoint", LightType.Point, new(1.2f, 0f, 1.4f), new(1.0f, 0.45f, 0.12f), 8.0f, 6.0f, true));
            }
            else
            {
                lights.Add(new("Sun", LightType.Directional, NumericsVector3.Normalize(new(0f, -0.65f, -0.75f)), NumericsVector3.One, 1.8f, 0f, true,
                    ShadowType: 2, ShadowStrength: 1.0f));
            }

            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights(lights, env), true, env, eye);

            var opts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = enableShadows,
                EnableSkybox = false,
                EnableFog = enableFog,
                EnableGpuOcclusionCulling = false
            };
            return renderer.Render(drawList.ToArray(), view, projection, eye, size, size, 0f, CancellationToken.None, opts, lighting, near, far).RgbaPixels.ToArray();
        }

        var (lx, ly) = ProjectWorldToPixel(new(-1.2f, 0f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new( 1.2f, 0f, 0f), view, projection, size, size);

        void VerifyBackend(string label, Func<IShaderPreviewDevice> factory)
        {
            byte[] shadowed = RenderScenario(factory(), enableShadows: true, enableFog: false, usePointLightOnly: false, includeTransparent: false);
            byte[] pointLit = RenderScenario(factory(), enableShadows: false, enableFog: false, usePointLightOnly: true, includeTransparent: false);
            byte[] fogged = RenderScenario(factory(), enableShadows: false, enableFog: true, usePointLightOnly: false, includeTransparent: false);
            byte[] withTrans = RenderScenario(factory(), enableShadows: false, enableFog: false, usePointLightOnly: false, includeTransparent: true);

            var shLeft = ReadPixel(shadowed, size, lx, ly);
            var shRight = ReadPixel(shadowed, size, rx, ry);
            var ptLeft = ReadPixel(pointLit, size, lx, ly);
            var ptRight = ReadPixel(pointLit, size, rx, ry);
            var fogLeft = ReadPixel(fogged, size, lx, ly);
            var trLeft = ReadPixel(withTrans, size, lx, ly);

            _output.WriteLine($"[{label}] Shadow(L={shLeft}, R_noShadow={shRight}) Point(L={ptLeft}, R={ptRight}) Fog(L={fogLeft}) Trans(L={trLeft})");

            // Shadowed receiver is significantly darker than ReceiveShadowsOff twin under identical occluder!
            Assert.True(shRight.R > shLeft.R + 40, $"[{label}] Expected ReceiveShadowsOff quad to stay lit while shadow receiver is shadowed: L={shLeft}, R={shRight}");
            // Punctual point light illuminates nearby left quad strongly in warm orange vs far right quad!
            Assert.True(ptLeft.R > ptRight.R + 45 && ptLeft.R > ptLeft.B + 35, $"[{label}] Expected _AdditionalLightsBuffer point light to warm left quad: L={ptLeft}, R={ptRight}");
            // URP linear cyan fog shifts neutral gray receiver strongly toward cyan (G & B >> R)!
            Assert.True(fogLeft.B > fogLeft.R + 35 && fogLeft.G > fogLeft.R + 30, $"[{label}] Expected URP linear fog to tint deferred surface cyan: {fogLeft}");
            // Forward transparent blue quad composites cleanly over deferred surface (B > R)!
            Assert.True(trLeft.B > trLeft.R + 40, $"[{label}] Expected transparent forward quad composited over deferred surface: {trLeft}");
        }

        if (hasD3D11) VerifyBackend("D3D11", static () => new D3D11PreviewDevice());
        if (hasVulkan) VerifyBackend("Vulkan", static () => new VulkanPreviewDevice(forceSoftware: false));
    }

    [Fact]
    public void UrpDeferredScene_NonUnifiedMode_InitializesInvViewProjHemisphereAmbientAndResetsStaleState()
    {
        bool hasD3D11 = D3D11Supported.Value;
        bool hasVulkan = VulkanAvailability.Value.Available;
        if (!hasD3D11 && !hasVulkan)
        {
            _output.WriteLine("Skipping live non-unified URP deferred test: neither D3D11 nor Vulkan is available.");
            return;
        }

        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var (staleView, staleProj, staleEye, _, _) = CreateFrontCamera(distance: 9.0f);

        // Two diffuse quads facing +Y (sky hemisphere) and -Y (ground hemisphere) with no baked GI -> rely on AmbientSkyLinear/AmbientGroundLinear,
        // plus one glossy specular front-facing quad off-center at x=+1.1 -> relies on InvViewProj world position reconstruction for view vector V!
        var matSkyFace = BuildUrpDeferredOnlyMaterial("Synthetic/NonUnifiedSkyFace",
            gb0: new(0.82f, 0.82f, 0.82f, 0f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(0f, 1f, 0f, 0.2f),
            gb3: NumericsVector4.Zero,
            octNormals: false, strippedKeywordOct: false, writesBakedGi: false);
        var matGroundFace = BuildUrpDeferredOnlyMaterial("Synthetic/NonUnifiedGroundFace",
            gb0: new(0.82f, 0.82f, 0.82f, 0f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(0f, -1f, 0f, 0.2f),
            gb3: NumericsVector4.Zero,
            octNormals: false, strippedKeywordOct: false, writesBakedGi: false);
        // Glossy metallic front-facing quad at x=+1.1 with light angled so H=(0,0,+1)=N ONLY when posWS=(+1.1,0,0) via InvViewProj!
        var matGlossyMetal = BuildUrpDeferredOnlyMaterial("Synthetic/NonUnifiedGlossy",
            gb0: new(0.95f, 0.70f, 0.0f, 0f),
            gb1: new(1.0f, 0f, 0f, 1f),
            gb2: new(0f, 0f, 1f, 0.92f),
            gb3: NumericsVector4.Zero,
            octNormals: false, strippedKeywordOct: false, writesBakedGi: false);

        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.75f, 0.75f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.1f, 0f, 0f), ViewDepth: 4.5f, CastShadows: 0, ReceiveShadows: 0),
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.75f, 0.75f, 1f) * NumericsMatrix4x4.CreateTranslation( 0.0f, 0f, 0f), ViewDepth: 4.5f, CastShadows: 0, ReceiveShadows: 0),
            new Scene3DShaderDraw(2, MaterialKey: 3, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.75f, 0.75f, 1f) * NumericsMatrix4x4.CreateTranslation( 1.1f, 0f, 0f), ViewDepth: 4.5f, CastShadows: 0, ReceiveShadows: 0),
        };

        // Non-unified lighting: neutral ambient (0.55), directional light mirrored across N=(0,0,+1) for V from (+1.1,0,0) to eye(0,0,+4.5):
        // L_LH = normalize(+1.1, 0, +4.5) -> RH (-X) = normalize(-1.1, 0, +4.5).
        var keyDirRH = NumericsVector3.Normalize(new(-1.1f, 0f, 4.5f));
        var nonUnifiedLighting = new Scene3DEffectiveLighting(
            KeyLightDirection: keyDirRH,
            KeyLightColor: new NumericsVector3(0.15f, 0.14f, 0.13f),
            FillLightDirection: NumericsVector3.UnitY,
            FillLightColor: NumericsVector3.Zero,
            AmbientColor: new NumericsVector3(0.55f, 0.55f, 0.55f),
            UsingSceneLights: true,
            SummaryText: "NonUnifiedDeferred");

        // Prior unified frame with heavy cyan fog + different camera to prove no stale state leaks into subsequent non-unified Render().
        var staleFogEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1),
            HasRenderSettings = true,
            FogEnabled = true,
            FogMode = 1,
            LinearFogStart = 0.5f,
            LinearFogEnd = 10.0f,
            FogColor = new(0.02f, 0.95f, 0.98f)
        };
        var staleUnifiedLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([], staleFogEnv), true, staleFogEnv, staleEye);

        var nonUnifiedOpts = new Scene3DShaderRenderOptions(
            EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: false, EnableGpuOcclusionCulling: false);
        var unifiedOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = true, EnableGpuOcclusionCulling = false
        };

        var (sx, sy) = ProjectWorldToPixel(new(-1.1f, 0f, 0f), view, projection, size, size);
        var (gx, gy) = ProjectWorldToPixel(new( 0.0f, 0f, 0f), view, projection, size, size);
        var (mx, my) = ProjectWorldToPixel(new( 1.1f, 0f, 0f), view, projection, size, size);

        byte[]? d3dFresh = null;
        byte[]? vkFresh = null;

        void VerifyBackend(string label, Func<IShaderPreviewDevice> factory, out byte[] freshPixels)
        {
            // 1) Fresh renderer calling legacy non-unified Render() directly (InvViewProj/AmbientSky/AmbientGround never touched by UnifiedRender).
            using (var freshRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(factory()))
            {
                AddUnitQuadMesh(freshRenderer, 1);
                freshRenderer.AddMaterial(1, matSkyFace);
                freshRenderer.AddMaterial(2, matGroundFace);
                freshRenderer.AddMaterial(3, matGlossyMetal);
                freshPixels = freshRenderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, nonUnifiedOpts, nonUnifiedLighting, near, far).RgbaPixels.ToArray();
            }

            // 2) Reused renderer: render a unified frame with heavy cyan fog + different camera FIRST, then non-unified Render().
            byte[] afterUnifiedPixels;
            using (var reusedRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(factory()))
            {
                AddUnitQuadMesh(reusedRenderer, 1);
                reusedRenderer.AddMaterial(1, matSkyFace);
                reusedRenderer.AddMaterial(2, matGroundFace);
                reusedRenderer.AddMaterial(3, matGlossyMetal);
                _ = reusedRenderer.Render(draws, staleView, staleProj, staleEye, size, size, 0f, CancellationToken.None, unifiedOpts, staleUnifiedLighting, near, far);
                afterUnifiedPixels = reusedRenderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, nonUnifiedOpts, nonUnifiedLighting, near, far).RgbaPixels.ToArray();
            }

            var skyPx = ReadPixel(freshPixels, size, sx, sy);
            var groundPx = ReadPixel(freshPixels, size, gx, gy);
            var glossyPx = ReadPixel(freshPixels, size, mx, my);
            var skyAfter = ReadPixel(afterUnifiedPixels, size, sx, sy);
            var glossyAfter = ReadPixel(afterUnifiedPixels, size, mx, my);
            double freshVsReusedMad = ComputeRgbMad(freshPixels, afterUnifiedPixels);

            _output.WriteLine($"[{label} NonUnified] fresh(sky={skyPx}, ground={groundPx}, glossy={glossyPx}) postUnified(sky={skyAfter}, glossy={glossyAfter}) MAD={freshVsReusedMad:F3}");

            // Hemisphere ambient illuminates both N=+Y and N=-Y surfaces (must NOT be black!).
            Assert.True(skyPx.R > 70 && skyPx.G > 70 && skyPx.B > 70, $"[{label}] Non-unified +Y quad must receive AmbientSkyLinear: {skyPx}");
            Assert.True(groundPx.R > 70 && groundPx.G > 70 && groundPx.B > 70, $"[{label}] Non-unified -Y quad must receive AmbientGroundLinear: {groundPx}");
            // Off-center glossy metallic quad must catch the specular peak (proves InvViewProj reconstructed posWS=(+1.1,0,0), not (0,0,0)!).
            Assert.True(glossyPx.R > 180 && glossyPx.R > glossyPx.B + 40, $"[{label}] Non-unified glossy metallic quad must resolve golden specular via InvViewProj: {glossyPx}");
            // No stale cyan fog or stale InvViewProj leakage from prior unified frame!
            Assert.True(freshVsReusedMad <= 1.0, $"[{label}] Post-unified non-unified frame diverged from fresh non-unified frame (stale state leak!): MAD={freshVsReusedMad:F3}");
            Assert.True(Math.Abs(skyAfter.B - skyAfter.R) <= 15, $"[{label}] Stale cyan fog leaked into non-unified frame: {skyAfter}");
        }

        if (hasD3D11) VerifyBackend("D3D11", static () => new D3D11PreviewDevice(), out d3dFresh);
        if (hasVulkan) VerifyBackend("Vulkan", static () => new VulkanPreviewDevice(forceSoftware: false), out vkFresh);
        if (d3dFresh != null && vkFresh != null)
        {
            // Both backends independently verify InvViewProj specular peak, hemisphere ambient, and zero post-unified stale leakage (MAD=0.000).
            // In legacy non-unified mode (without the HDR->sRGB tonemap pass), D3D11 renders directly to R8G8B8A8_UNORM_SRGB while Vulkan
            // renders to linear R8G8B8A8_UNORM; verify both agree on the exact mirror-aligned golden specular peak pixel and quad coverage.
            var d3dGlossy = ReadPixel(d3dFresh, size, mx, my);
            var vkGlossy = ReadPixel(vkFresh, size, mx, my);
            Assert.Equal(d3dGlossy, vkGlossy);
        }
    }

    [Fact]
    public void UrpDeferredStandalonePreview_DeferredOnlyShader_RendersLitSphereViaPostProcessMrtResolve()
    {
        bool hasD3D11 = D3D11Supported.Value;
        bool hasVulkan = VulkanAvailability.Value.Available;
        if (!hasD3D11 && !hasVulkan)
        {
            _output.WriteLine("Skipping standalone URP deferred preview test: no GPU device available.");
            return;
        }

        var vs = DeferredDxbc.BuildWorldTransformVsStage();
        var ps = DeferredDxbc.BuildGBufferPsStage(
            gb0: new(0.85f, 0.32f, 0.18f, 0f),
            gb1: new(0.04f, 0f, 0f, 1f),
            gb2: new(UrpDeferredLighting.PackOctNormal888(NumericsVector3.Normalize(new(0.2f, 0.35f, 0.9f))), 0.65f),
            gb3: NumericsVector4.Zero,
            embedOctPack4095Constant: true,
            declareBakedGiSh: false);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true };
        var gbufferPass = new LegacyShaderPreviewPass("Synthetic/DeferredOnlyPreview", "GBuffer", "UniversalGBuffer", ["_GBUFFER_NORMALS_OCT"], state, vs, ps);
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new(0.3f, 0.5f, 0.8f)), new NumericsVector3(1.5f, 1.5f, 1.5f));
        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var subShader = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "UniversalPipeline" }, "", []);
        var reader = new SyntheticShaderPreviewReader("Synthetic/DeferredOnlyPreview", [subShader]);

        var ops = UrpRenderPipelineProvider.Instance.PostProcessOperations(
            reader, subShader, [new ShaderPreviewDraw(gbufferPass, light)], [light], values, textures, 128);
        var scene = new ShaderPreviewScene(
            "Synthetic/DeferredOnlyPreview",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            ops,
            AmbientLinear: new NumericsVector3(0.25f, 0.25f, 0.28f),
            Lights: [light],
            Values: values,
            Textures: textures,
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            OutputSizeOverride = 128
        };

        void VerifyStandalone(string label, IShaderPreviewDevice device)
        {
            using var renderer = new ShaderPreviewRenderer(scene, device);
            var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            // Sample slightly below the specular hotspot to verify diffuse albedo + shading clearly across D3D11 and Vulkan.
            var sample = ReadPixel(frame.RgbaPixels, frame.Width, frame.Width / 2, frame.Height / 2 + 16);
            _output.WriteLine($"[{label}] Standalone URP Deferred sphere sample={sample}");
            Assert.True(sample.R > 45 && sample.R > sample.B + 12, $"[{label}] Expected warm lit orange sphere sample, got {sample}");
        }

        if (hasD3D11) VerifyStandalone("D3D11", new D3D11PreviewDevice());
        if (hasVulkan) VerifyStandalone("Vulkan", new VulkanPreviewDevice(forceSoftware: false));
    }

    // =========================================================================
    // 4. Stripped Legacy Binary Decoders: GraphicsSettings / QualitySettings
    // =========================================================================

    [Theory]
    [InlineData(2018, 4, 36, "9CA22190B973098AAB17573E0886F7BE", false)] // Unity 2018.4 GraphicsSettings
    [InlineData(2019, 2, 9,  "44A256B912203A46FAD0C8BCBC94F868", false)] // Unity 2019.2 GraphicsSettings
    [InlineData(2019, 4, 41, "2753497A53792ED77A7DE83342D4CF97", false)] // Unity 2019.3/2019.4 GraphicsSettings
    [InlineData(2020, 3, 48, "F50A5068BE8DCA4282DC2A76F248E869", false)] // Unity 2020.3 GraphicsSettings
    [InlineData(6000, 5, 10, "5758447F0F469274D6F866AAF461133A", true)]  // Unity 6000.5 GraphicsSettings (+2x shader-tracing collections)
    public void PlayerRenderPipelineSettings_StrippedGraphicsSettings_ReadsCustomRenderPipelineAcross2018Through6000_5(
        int major, int minor, int build, string gsHash, bool is6000_5)
    {
        var (file, bw) = CreateSyntheticFile("globalgamemanagers", major, minor, build);
        const long pipelinePathId = 555;
        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, gsHash, w =>
        {
            if (is6000_5)
            {
                WriteGraphicsSettings6000_5(w, pipelinePathId);
            }
            else if (major is 2018 or 2019)
            {
                WriteGraphicsSettings2018Or2019(w, pipelinePathId);
            }
            else
            {
                WriteGraphicsSettings2020_3(w, pipelinePathId);
            }
        });
        FinalizeSyntheticFile(file, bw);

        var ptr = PlayerRenderPipelineSettings.ReadActivePipeline(file, new TypeTreeStore());
        Assert.NotNull(ptr);
        Assert.Equal(pipelinePathId, ptr!.m_PathID);
    }

    // =========================================================================
    // 5. Stripped Legacy Binary Decoders: LWRP (2018.4-2019.2)
    // =========================================================================

    [Theory]
    [InlineData(PlayerRenderPipelineSettings.LwrpNamespace, false)]
    [InlineData(PlayerRenderPipelineSettings.LegacyLwrpNamespace, true)]
    public void StrippedLwrp_2018_4And2019_2_DecodesPipelineCameraLightAndForwardRendererEndToEnd(
        string lwrpNamespace, bool useLwrp6RendererLayout)
    {
        var (file, bw) = CreateSyntheticFile("level0", 2019, 2, 9);
        const long pipeScriptId = 10, pipeId = 11;
        const long rendererScriptId = 12, rendererId = 13;
        const long camScriptId = 14, camCompId = 15, camGoId = 16, camTrId = 17, camObjId = 18;
        const long lightScriptId = 19, lightCompId = 20;

        AddMonoScript(file, pipeScriptId, "LightweightRenderPipelineAsset", lwrpNamespace);
        AddMonoScript(file, rendererScriptId, "ForwardRendererData", lwrpNamespace);
        AddMonoScript(file, camScriptId, "LWRPAdditionalCameraData", lwrpNamespace);
        AddMonoScript(file, lightScriptId, "LWRPAdditionalLightData", lwrpNamespace);

        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "44A256B912203A46FAD0C8BCBC94F868", w =>
            WriteGraphicsSettings2018Or2019(w, pipeId));

        AddMonoBehaviour(file, bw, rendererId, 0, 1, rendererScriptId, "LwrpForwardRenderer", "11111111111111111111111111111111", w =>
        {
            // Unmapped m_RendererFeatures (count=1, 12B PPtr) — LWRP 6.x / URP 7.0 layout
            w.Write(1);
            WritePPtr(w, 0, 999);
            w.Write(0); // extra padding
        });

        AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "LwrpAsset",
            useLwrp6RendererLayout ? "22222222222222222222222222222222" : PlayerRenderPipelineSettings.LwrpPipelineAssetTypeHash,
            w =>
            {
                if (useLwrp6RendererLayout)
                {
                    // Layout B (LWRP 6.x): version(4), rendererType(0), rendererPtr(12B), reqDepth(1), reqOpaque(0), downsampling(1), supportsHdr(1), msaa(4), renderScale(1.25f)
                    w.Write(4);
                    w.Write(0);
                    WritePPtr(w, 0, rendererId);
                    w.Write(1);
                    w.Write(0);
                    w.Write(1);
                    w.Write(1);
                    w.Write(4);
                    w.Write(1.25f);
                    w.Write(new byte[32]);
                }
                else
                {
                    // Layout A1 (LWRP 4.x/5.x hash 1B78A74E82D9BB702AAF61FEDD85544E):
                    // version(4), reqDepth(1), reqOpaque(1), downsampling(0), terrainHoles(1), supportsHdr(1), renderScale(1.0f), msaa(4)
                    w.Write(4);
                    w.Write(1);
                    w.Write(1);
                    w.Write(0);
                    w.Write(1);
                    w.Write(1);
                    w.Write(1.0f);
                    w.Write(4);
                    w.Write(new byte[32]);
                }
            });

        AddGameObjectWithCamera(file, camGoId, camTrId, camObjId, camCompId, "Main Camera");
        AddMonoBehaviour(file, bw, camCompId, camGoId, 1, camScriptId, "", PlayerRenderPipelineSettings.LwrpCameraDataTypeHash, w =>
        {
            w.Write(1); // m_RenderShadows = true
            w.Write(2); // m_RequiresDepthTextureOption = UsePipelineSettings
            w.Write(1); // m_RequiresOpaqueTextureOption = On
        });

        AddMonoBehaviour(file, bw, lightCompId, 0, 1, lightScriptId, "", "33333333333333333333333333333333", w =>
        {
            w.Write(1); // m_UsePipelineSettings = true
        });

        FinalizeSyntheticFile(file, bw);

        // Verify direct stripped decoders
        var pipeMb = ObjectAtMono(file, pipeId);
        var pipeScript = (MonoScript)file.ObjectsDic[pipeScriptId];
        Assert.Equal(PlayerRenderPipelineSettings.Lightweight, PlayerRenderPipelineSettings.PipelineName(pipeScript));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedLightweightPipeline(pipeMb, pipeScript, out var pipeData));
        Assert.True(pipeData.SupportsHdr);
        Assert.True(pipeData.RequireDepthTexture);
        Assert.Equal(4, pipeData.MsaaSampleCount);
        if (useLwrp6RendererLayout)
        {
            Assert.Single(pipeData.Renderers);
            Assert.Equal(rendererId, pipeData.Renderers[0].m_PathID);
        }

        var camMb = ObjectAtMono(file, camCompId);
        var camScript = (MonoScript)file.ObjectsDic[camScriptId];
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedLightweightCameraData(camMb, camScript, out var camData));
        Assert.True(camData.RenderShadows);
        Assert.Equal(2, camData.RequiresDepthTextureOption);
        Assert.Equal(1, camData.RequiresOpaqueTextureOption);

        var lightMb = ObjectAtMono(file, lightCompId);
        var lightScript = (MonoScript)file.ObjectsDic[lightScriptId];
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedLegacyLightData(lightMb, lightScript, out var lightData));
        Assert.True(lightData.UsePipelineSettings);

        var rendMb = ObjectAtMono(file, rendererId);
        var rendScript = (MonoScript)file.ObjectsDic[rendererScriptId];
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererData(rendMb, rendScript, out var rendData));
        Assert.Equal(0, rendData.RenderingMode);
        Assert.Single(rendData.RendererFeatures);

        // End-to-end SceneCameraReader.Read
        var camResult = SceneCameraReader.Read([file], null, new TypeTreeStore(), [], CancellationToken.None);
        Assert.Null(camResult.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Lightweight, camResult.ActiveRenderPipeline);
        Assert.Equal(0, camResult.UrpSettings?.RenderingMode);
    }

    // =========================================================================
    // 6. Stripped Legacy Binary Decoders: URP 7-9 (2019.3-2019.4) + All 7 Volume Overrides
    // =========================================================================

    [Theory]
    [InlineData(false)] // URP 7.0-7.1 single m_RendererData + pre-stacking camera
    [InlineData(true)]  // URP 7.2-9.x m_RendererDataList + stacking camera (no m_VolumeFrameworkUpdateModeOption)
    public void StrippedUrp7To9_2019_4_DecodesPipelineCameraLightAndAllSevenVolumeOverridesEndToEnd(bool useUrp72PlusLayout)
    {
        var (file, bw) = CreateSyntheticFile("level0", 2019, 4, 41);
        const long pipeScriptId = 10, pipeId = 11;
        const long rendScriptId = 12, rendId = 13;
        const long camScriptId = 14, camCompId = 15, camGoId = 16, camTrId = 17, camObjId = 18;
        const long lightScriptId = 19, lightCompId = 20;
        const long volScriptId = 21, volProfileScriptId = 22, volGoId = 23, volTrId = 24, volId = 25, volProfileId = 26;
        const long caScriptId = 30, caId = 31;
        const long tmScriptId = 32, tmId = 33;
        const long blScriptId = 34, blId = 35;
        const long vigScriptId = 36, vigId = 37;
        const long wbScriptId = 38, wbId = 39;
        const long lggScriptId = 40, lggId = 41;
        const long smhScriptId = 42, smhId = 43;

        const string coreNs = "UnityEngine.Rendering";
        const string urpNs = PlayerRenderPipelineSettings.UniversalNamespace;

        AddMonoScript(file, pipeScriptId, "UniversalRenderPipelineAsset", urpNs);
        AddMonoScript(file, rendScriptId, "ForwardRendererData", urpNs);
        AddMonoScript(file, camScriptId, "UniversalAdditionalCameraData", urpNs);
        AddMonoScript(file, lightScriptId, "UniversalAdditionalLightData", urpNs);
        AddMonoScript(file, volScriptId, "Volume", coreNs);
        AddMonoScript(file, volProfileScriptId, "VolumeProfile", coreNs);
        AddMonoScript(file, caScriptId, "ColorAdjustments", urpNs);
        AddMonoScript(file, tmScriptId, "Tonemapping", urpNs);
        AddMonoScript(file, blScriptId, "Bloom", urpNs);
        AddMonoScript(file, vigScriptId, "Vignette", urpNs);
        AddMonoScript(file, wbScriptId, "WhiteBalance", urpNs);
        AddMonoScript(file, lggScriptId, "LiftGammaGain", urpNs);
        AddMonoScript(file, smhScriptId, "ShadowsMidtonesHighlights", urpNs);

        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "2753497A53792ED77A7DE83342D4CF97", w =>
            WriteGraphicsSettings2018Or2019(w, pipeId));

        AddMonoBehaviour(file, bw, rendId, 0, 1, rendScriptId, "ForwardRenderer", "44444444444444444444444444444444", w =>
        {
            w.Write(0); // m_RendererFeatures count = 0
            w.Write(0); // m_RendererFeatureMap count = 0
        });

        AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "Urp7Asset", "55555555555555555555555555555555", w =>
        {
            if (useUrp72PlusLayout)
            {
                // URP 7.2-9.x: k_AssetVersion(5), m_RendererType(1), obsolete m_RendererData(12B),
                // m_RendererDataList[1] = rendId, m_DefaultRendererIndex(0), reqDepth(1), reqOpaque(0), downsampling(0), terrainHoles(1), supportsHdr(1)
                w.Write(5);
                w.Write(1);
                WritePPtr(w, 0, 0);
                w.Write(1);
                WritePPtr(w, 0, rendId);
                w.Write(0);
                w.Write(1);
                w.Write(0);
                w.Write(0);
                w.Write(1);
                w.Write(1);
                w.Write(new byte[32]);
            }
            else
            {
                // URP 7.0-7.1: k_AssetVersion(4), m_RendererType(1), m_RendererData(12B=rendId),
                // reqDepth(1), reqOpaque(1), downsampling(1), terrainHoles(1), supportsHdr(1), msaa(4), renderScale(1.0f)
                w.Write(4);
                w.Write(1);
                WritePPtr(w, 0, rendId);
                w.Write(1);
                w.Write(1);
                w.Write(1);
                w.Write(1);
                w.Write(1);
                w.Write(4);
                w.Write(1.0f);
                w.Write(new byte[24]);
            }
        });

        AddGameObjectWithCamera(file, camGoId, camTrId, camObjId, camCompId, "Main Camera");
        AddMonoBehaviour(file, bw, camCompId, camGoId, 1, camScriptId, "", "66666666666666666666666666666666", w =>
        {
            w.Write(1); // m_RenderShadows
            w.Write(2); // m_RequiresDepthTextureOption
            w.Write(2); // m_RequiresOpaqueTextureOption
            if (useUrp72PlusLayout)
            {
                w.Write(0); // m_CameraType = Base
                w.Write(0); // m_Cameras count = 0
            }
            w.Write(0);       // m_RendererIndex = 0
            w.Write(0xFFFFu); // m_VolumeLayerMask
            WritePPtr(w, 0, 0); // m_VolumeTrigger
            w.Write(1);       // m_RenderPostProcessing = true (NO m_VolumeFrameworkUpdateModeOption!)
            w.Write(1);       // m_Antialiasing = FXAA
            w.Write(1);       // m_AntialiasingQuality = Medium
        });

        AddMonoBehaviour(file, bw, lightCompId, 0, 1, lightScriptId, "", "77777777777777777777777777777777", w =>
        {
            w.Write(0); // m_UsePipelineSettings = false (URP 7-9 4B layout)
        });

        // Core RP 7-9 stripped Volume + VolumeProfile + all 7 URP Volume overrides (with displayName + 12B/16B/32B params!)
        AddGameObjectWithTransform(file, volGoId, volTrId, "Global Volume", volId);
        AddMonoBehaviour(file, bw, volId, volGoId, 1, volScriptId, "", "88888888888888888888888888888888", w =>
        {
            WriteAlignedBool(w, true); // isGlobal
            w.Write(1.0f);             // priority
            w.Write(0.0f);             // blendDistance
            w.Write(1.0f);             // weight
            WritePPtr(w, 0, volProfileId);
        });
        AddMonoBehaviour(file, bw, volProfileId, 0, 1, volProfileScriptId, "Urp7Profile", "88888888888888888888888888888889", w =>
        {
            long[] comps = [caId, tmId, blId, vigId, wbId, lggId, smhId];
            w.Write(comps.Length);
            foreach (long cid in comps) WritePPtr(w, 0, cid);
        });

        // 1) ColorAdjustments (URP 7-9): active(4), displayName, postExposure(8), contrast(16), colorFilter(32), hueShift(16), saturation(16)
        AddMonoBehaviour(file, bw, caId, 0, 1, caScriptId, "ColorAdjustments", "90000000000000000000000000000001", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Color Adjustments");
            WriteFloatParam(w, true, 0.75f);
            WriteClampedFloatParam16(w, true, 18f, -100f, 100f);
            WriteColorParam32(w, true, 1.0f, 0.9f, 0.8f, 1.0f);
            WriteClampedFloatParam16(w, true, 15f, -180f, 180f);
            WriteClampedFloatParam16(w, true, -12f, -100f, 100f);
        });
        // 2) Tonemapping (URP 7-9): active(4), displayName, mode(8)
        AddMonoBehaviour(file, bw, tmId, 0, 1, tmScriptId, "Tonemapping", "90000000000000000000000000000002", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Tonemapping");
            WriteIntParam(w, true, 2); // ACES
        });
        // 3) Bloom (URP 7-9): active(4), displayName, threshold(12), intensity(12), scatter(16), clamp(12), tint(32), highQualityFiltering(8), skipIterations(16), dirtTex(16), dirtIntensity(12)
        AddMonoBehaviour(file, bw, blId, 0, 1, blScriptId, "Bloom", "90000000000000000000000000000003", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Bloom");
            WriteMinFloatParam12(w, true, 0.85f, 0f);
            WriteMinFloatParam12(w, true, 1.4f, 0f);
            WriteClampedFloatParam16(w, true, 0.65f, 0f, 1f);
            WriteMinFloatParam12(w, true, 1000f, 0f);
            WriteColorParam32(w, true, 1.0f, 0.95f, 0.9f, 1.0f);
            WriteBoolParam(w, false, false);
            WriteClampedIntParam16(w, false, 1, 0, 16);
            WriteTextureParam16(w, false);
            WriteMinFloatParam12(w, false, 0f, 0f);
        });
        // 4) Vignette (URP 7-9): active(4), displayName, color(32), center(12), intensity(16), smoothness(16), rounded(8)
        AddMonoBehaviour(file, bw, vigId, 0, 1, vigScriptId, "Vignette", "90000000000000000000000000000004", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Vignette");
            WriteColorParam32(w, true, 0.05f, 0.02f, 0.08f, 1.0f);
            WriteVec2Param12(w, true, 0.5f, 0.5f);
            WriteClampedFloatParam16(w, true, 0.42f, 0f, 1f);
            WriteClampedFloatParam16(w, true, 0.35f, 0.01f, 1f);
            WriteBoolParam(w, true, true);
        });
        // 5) WhiteBalance (URP 7-9): active(4), displayName, temperature(16), tint(16)
        AddMonoBehaviour(file, bw, wbId, 0, 1, wbScriptId, "WhiteBalance", "90000000000000000000000000000005", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "White Balance");
            WriteClampedFloatParam16(w, true, 22f, -100f, 100f);
            WriteClampedFloatParam16(w, true, -8f, -100f, 100f);
        });
        // 6) LiftGammaGain (URP 7-9): active(4), displayName, lift(20), gamma(20), gain(20)
        AddMonoBehaviour(file, bw, lggId, 0, 1, lggScriptId, "LiftGammaGain", "90000000000000000000000000000006", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Lift Gamma Gain");
            WriteVec4Param20(w, true, 1.05f, 1f, 0.95f, 0.1f);
            WriteVec4Param20(w, true, 1f, 1.02f, 1f, 0f);
            WriteVec4Param20(w, true, 1.1f, 1.1f, 1.1f, 0.05f);
        });
        // 7) ShadowsMidtonesHighlights (URP 7-9): active(4), displayName, 3x vec4(20), 4x MinFloat(12)
        AddMonoBehaviour(file, bw, smhId, 0, 1, smhScriptId, "SMH", "90000000000000000000000000000007", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "SMH");
            WriteVec4Param20(w, true, 0.9f, 0.95f, 1.1f, 0f);
            WriteVec4Param20(w, true, 1f, 1f, 1f, 0f);
            WriteVec4Param20(w, true, 1.15f, 1.05f, 0.95f, 0f);
            WriteMinFloatParam12(w, true, 0f, 0f);
            WriteMinFloatParam12(w, true, 0.32f, 0f);
            WriteMinFloatParam12(w, true, 0.58f, 0f);
            WriteMinFloatParam12(w, true, 1.0f, 0f);
        });

        FinalizeSyntheticFile(file, bw);

        // Verify direct decoders
        var pipeMb = ObjectAtMono(file, pipeId);
        var pipeScript = (MonoScript)file.ObjectsDic[pipeScriptId];
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(pipeMb, pipeScript, out var pipeData));
        Assert.True(pipeData.SupportsHdr);
        Assert.True(pipeData.RequireDepthTexture);
        Assert.Single(pipeData.Renderers);
        Assert.Equal(rendId, pipeData.Renderers[0].m_PathID);

        var camMb = ObjectAtMono(file, camCompId);
        var camScript = (MonoScript)file.ObjectsDic[camScriptId];
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(camMb, camScript, out var camData));
        Assert.False(camData.IsOverlay);
        Assert.Equal(0, camData.RendererIndex);
        Assert.True(camData.RenderPostProcessing);

        var lightMb = ObjectAtMono(file, lightCompId);
        var lightScript = (MonoScript)file.ObjectsDic[lightScriptId];
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedLegacyLightData(lightMb, lightScript, out var lightData));
        Assert.False(lightData.UsePipelineSettings);

        // End-to-end SceneCameraReader.Read verifies all 7 Core RP 7-9 Volume overrides decoded cleanly!
        var result = SceneCameraReader.Read([file], null, new TypeTreeStore(), [], CancellationToken.None);
        Assert.Null(result.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Universal, result.ActiveRenderPipeline);
        Assert.NotNull(result.Volumes);
        var vol = Assert.Single(result.Volumes!.Volumes);
        Assert.Equal(0.75f, vol.PostExposure);
        Assert.Equal(18f, vol.Contrast);
        Assert.Equal(Scene3DTonemapping.Aces, vol.Tonemapping);
        Assert.NotNull(vol.Bloom);
        Assert.Equal(1.4f, vol.Bloom!.Intensity);
        Assert.NotNull(vol.Vignette);
        Assert.Equal(0.42f, vol.Vignette!.Intensity);
        Assert.NotNull(vol.WhiteBalance);
        Assert.Equal(22f, vol.WhiteBalance!.Temperature);
        Assert.NotNull(vol.LiftGammaGain);
        Assert.Equal(1.05f, vol.LiftGammaGain!.Lift!.Value.X);
        Assert.NotNull(vol.ShadowsMidtonesHighlights);
        Assert.Equal(0.32f, vol.ShadowsMidtonesHighlights!.ShadowsEnd);
    }

    // =========================================================================
    // 7. Stripped Legacy Binary Decoders: HDRP 7/9 (2019.x) + HDRP 10 (2020.3) + HDRP 17.3/17.5 (6000.3/6000.5)
    // =========================================================================

    [Theory]
    [InlineData(7, "UnityEngine.Rendering.HighDefinition", false)]
    [InlineData(7, "UnityEngine.Experimental.Rendering.HDPipeline", false)]
    [InlineData(9, "UnityEngine.Rendering.HighDefinition", true)]
    public void StrippedHdrp7And9_2019_x_DecodesPipelineCameraLightDiffusionProfileAndVolumesEndToEnd(
        int expectedGen, string hdrpNamespace, bool isHdrp9)
    {
        var (file, bw) = CreateSyntheticFile("level0", 2019, isHdrp9 ? 4 : 3, 15);
        const long pipeScriptId = 10, pipeId = 11;
        const long camScriptId = 12, camCompId = 13, camGoId = 14, camTrId = 15, camObjId = 16;
        const long lightScriptId = 17, lightCompId = 18, lightGoId = 19, lightTrId = 20, lightObjId = 21;
        const long volProfileScriptId = 22, volProfileId = 23;
        const long veScriptId = 24, veId = 25;
        const long ilcScriptId = 26, ilcId = 27;
        const long dplScriptId = 28, dplId = 29;
        const long dpScriptId = 30, dpId = 31;

        AddMonoScript(file, pipeScriptId, "HDRenderPipelineAsset", hdrpNamespace);
        AddMonoScript(file, camScriptId, "HDAdditionalCameraData", hdrpNamespace);
        AddMonoScript(file, lightScriptId, "HDAdditionalLightData", hdrpNamespace);
        AddMonoScript(file, volProfileScriptId, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, veScriptId, "VisualEnvironment", hdrpNamespace);
        AddMonoScript(file, ilcScriptId, "IndirectLightingController", hdrpNamespace);
        AddMonoScript(file, dplScriptId, "DiffusionProfileList", hdrpNamespace);
        AddMonoScript(file, dpScriptId, "DiffusionProfileSettings", hdrpNamespace);

        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "2753497A53792ED77A7DE83342D4CF97", w =>
            WriteGraphicsSettings2018Or2019(w, pipeId));

        ulong camFrameD1 = (1UL << 30) | (1UL << 12); // LightLayers + Decals enabled
        AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "HdrpLegacyAsset", "A1111111111111111111111111111111", w =>
        {
            if (isHdrp9)
            {
                // HDRP 9 Layout B (m_Version = 8, 60B 128-bit FrameSettings + m_LensAttenuation)
                w.Write(8);                       // m_Version = 8
                w.Write(new byte[3 * 172]);       // 3x obsolete frame settings
                WritePPtr(w, 0, 0);               // m_RenderPipelineResources
                WritePPtr(w, 0, 0);               // m_RenderPipelineRayTracingResources
                WritePPtr(w, 0, volProfileId);    // m_DefaultVolumeProfile
                w.Write(1);                       // m_LensAttenuation = ImperfectLens
                WritePPtr(w, 0, 0);               // m_DefaultLookDevProfile
                w.Write(camFrameD1);              // data1 (8B)
                w.Write(0UL);                     // data2 (8B)
                w.Write(new byte[44 + 2 * 60]);   // rest of 60B cam frame + 2x 60B reflection frames
                WriteHdrp10RenderPipelineSettings(
                    w,
                    layers: true,
                    decals: true,
                    decalLayers: false,
                    perChannelMask: true,
                    drawDist: 750,
                    sssSampleBudgetValues: [1, 2, 4],
                    sssSampleBudgetId: "Default",
                    colorBufferFormat: 90,
                    supportedLitShaderMode: 2);
            }
            else
            {
                // HDRP 7 Layout C (44B 96-bit FrameSettings, 8 lightLayerName strings)
                w.Write(6);                       // m_Version = 6
                w.Write(new byte[3 * 172]);       // 3x obsolete frame settings
                WritePPtr(w, 0, 0);
                WritePPtr(w, 0, 0);
                WritePPtr(w, 0, volProfileId);
                w.Write(camFrameD1);              // data1 (8B)
                w.Write(0u);                      // data2 (4B)
                w.Write(new byte[32 + 2 * 44 + 8 * 4]);
                for (int i = 0; i < 8; i++) WriteAlignedString(w, $"Layer {i}");
                WriteHdrp7Or8RenderPipelineSettings(w, layers: true, decals: true, decalLayers: false, perChannelMask: false, drawDist: 600);
            }
        });

        AddGameObjectWithCamera(file, camGoId, camTrId, camObjId, camCompId, "Main Camera");
        AddMonoBehaviour(file, bw, camCompId, camGoId, 1, camScriptId, "", "A2222222222222222222222222222222", w =>
        {
            // HDRP 7 (44B FrameSettings) vs HDRP 9 (60B FrameSettings) stripped HDAdditionalCameraData:
            // m_Version(4) + m_ObsoleteRenderingPath(4) + m_ObsoleteFrameSettings(172) + clearColorMode(4) + bgColor(16) + clearDepth(4) + volumeLayerMask(4) + volumeAnchor(12) + ...
            w.Write(isHdrp9 ? 8 : 7);          // m_Version
            w.Write(new byte[4 + 172]);        // m_ObsoleteRenderingPath + m_ObsoleteFrameSettings
            w.Write(0);                        // clearColorMode = Sky
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f); // backgroundColorHDR
            WriteAlignedBool(w, true);         // clearDepth
            w.Write(0xFFFFFFFFu);              // volumeLayerMask
            WritePPtr(w, 0, 0);                // volumeAnchorOverride
            w.Write(new byte[isHdrp9 ? 96 : 76]); // FrameSettings + mask before probeLayerMask
            w.Write(0xFFFFFFFFu);              // probeLayerMask
        });

        // Light + HDAdditionalLightData (HDRP 7/9)
        AddGameObjectWithLight(file, lightGoId, lightTrId, lightObjId, lightCompId, "Sun", LightType.Directional);
        AddMonoBehaviour(file, bw, lightCompId, lightGoId, 1, lightScriptId, "", "A3333333333333333333333333333333", w =>
        {
            if (isHdrp9)
            {
                WriteHdrp10LightBody(w, lightDimmer: 1.5f, affectDiffuse: true, affectSpecular: true, pointType: 0, spotShape: 0, areaShape: 0);
            }
            else
            {
                WriteHdrp7LightBody(w, lightDimmer: 1.25f, affectDiffuse: true, affectSpecular: false, pointType: 0, spotShape: 0, areaShape: 0);
            }
        });

        // DiffusionProfileSettings (60B HDRP 7.0 without m_Version vs 64B HDRP 7.1+/8/9 with leading m_Version)
        AddMonoBehaviour(file, bw, dpId, 0, 1, dpScriptId, "SkinProfile", "A4444444444444444444444444444444", w =>
        {
            if (isHdrp9) w.Write(1); // leading m_Version (present in HDRP 7.1+/8/9 -> 64B)
            w.Write(0.8f); w.Write(0.3f); w.Write(0.2f); w.Write(1f); // scatteringDistance
            w.Write(0.9f); w.Write(0.4f); w.Write(0.3f); w.Write(1f); // transmissionTint
            w.Write(0);                                                // texturingMode
            w.Write(1);                                                // transmissionMode
            w.Write(0f); w.Write(0.05f);                               // thicknessRemap
            w.Write(1.0f);                                             // worldScale
            w.Write(1.4f);                                             // ior
            w.Write(0x12345678u);                                      // hash
        });

        // Default VolumeProfile with VisualEnvironment + IndirectLightingController + DiffusionProfileList (Core RP 7-9 displayName!)
        AddMonoBehaviour(file, bw, volProfileId, 0, 1, volProfileScriptId, "DefaultHdrpProfile", "A5555555555555555555555555555555", w =>
        {
            w.Write(3);
            WritePPtr(w, 0, veId);
            WritePPtr(w, 0, ilcId);
            WritePPtr(w, 0, dplId);
        });
        AddMonoBehaviour(file, bw, veId, 0, 1, veScriptId, "VisualEnvironment", "A6666666666666666666666666666666", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Visual Environment");
            WriteIntParam(w, true, 1); // HDRISky
            WriteIntParam(w, true, 1); // Dynamic ambient
        });
        AddMonoBehaviour(file, bw, ilcId, 0, 1, ilcScriptId, "IndirectLightingController", "A7777777777777777777777777777777", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Indirect Lighting Controller");
            WriteMinFloatParam12(w, true, 1.35f, 0f);
            WriteMinFloatParam12(w, true, 0.85f, 0f);
        });
        AddMonoBehaviour(file, bw, dplId, 0, 1, dplScriptId, "DiffusionProfileList", "A8888888888888888888888888888888", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Diffusion Profile List");
            WriteAlignedBool(w, true); // overrideState
            w.Write(1);                // count = 1
            WritePPtr(w, 0, dpId);
        });

        FinalizeSyntheticFile(file, bw);

        var sceneLights = new List<Scene3DLightInfo>
        {
            new("Sun", LightType.Directional, new(0f, -1f, 0f), NumericsVector3.One, 3.14f, 0f, true)
            {
                SourceFileName = file.fileName,
                LightPathId = lightObjId
            }
        };

        var result = SceneCameraReader.Read([file], null, new TypeTreeStore(), sceneLights, CancellationToken.None);
        Assert.Null(result.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, result.ActiveRenderPipeline);
        Assert.NotNull(result.HdrpSettings);
        Assert.Equal(expectedGen, result.HdrpSettings!.Value.HdrpGeneration);
        Assert.True(result.HdrpSettings.Value.LightLayers);
        Assert.True(result.HdrpSettings.Value.Decals);
        Assert.Equal(isHdrp9 ? 4 : 3, result.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(isHdrp9 ? 750f : 600f, result.HdrpSettings.Value.DecalDrawDistance);
        Assert.NotNull(result.HdrpVolumes);
        Assert.NotNull(result.HdrpVolumes!.DefaultProfile);
        Assert.Equal(1.35f, result.HdrpVolumes.DefaultProfile!.IndirectLighting!.IndirectDiffuseMultiplier);
        Assert.Equal(0.85f, result.HdrpVolumes.DefaultProfile.IndirectLighting.ReflectionLightingMultiplier);
        Assert.NotNull(result.HdrpVolumes.DiffusionProfiles);
        Assert.NotEmpty(result.HdrpVolumes.DiffusionProfiles!);
        Assert.Equal(0x12345678u, result.HdrpVolumes.DiffusionProfiles![0].Hash);
        Assert.True(sceneLights[0].Hdrp.HasValue);
        Assert.Equal(isHdrp9, sceneLights[0].Hdrp!.Value.AffectSpecular);
        Assert.True(sceneLights[0].Intensity > 3.14f, $"Expected HDRP lightDimmer to scale directional light intensity: {sceneLights[0].Intensity}");
    }

    [Theory]
    [InlineData(new[] { 2019, 3, 10, 1 }, 7)]
    [InlineData(new[] { 2019, 4, 41, 2 }, 7)]
    [InlineData(new[] { 2020, 1, 17, 1 }, 8)]
    [InlineData(new[] { 2020, 3, 48, 1 }, 10)]
    [InlineData(new[] { 2021, 3, 45, 2 }, 12)]
    [InlineData(new[] { 2022, 3, 62, 3 }, 14)]
    [InlineData(new[] { 6000, 0, 30, 1 }, 17)]
    [InlineData(new[] { 6000, 3, 18, 1 }, 17)]
    [InlineData(new[] { 6000, 5, 10, 1 }, 17)]
    public void HdrpRenderPipelineProvider_DetectGenerationFromUnityVersion_CoversHdrp7Through17_5(int[] version, int expectedGen)
    {
        Assert.Equal(expectedGen, HdrpRenderPipelineProvider.DetectGenerationFromUnityVersion(version));
    }

    [Theory]
    [InlineData(2020, 3, 48, 10, false, false)] // HDRP 10 (2020.3)
    [InlineData(6000, 3, 18, 17, true,  false)] // HDRP 17.3 (6000.3)
    [InlineData(6000, 5, 10, 17, true,  true)]  // HDRP 17.5 (6000.5 with m_NumIterationsEnclosingSphere + waterCausticsMeshResolution)
    public void StrippedHdrp10And17_3And17_5_Regression_DecodesCapabilitiesAndFrameSettingsAccurately(
        int major, int minor, int build, int expectedGen, bool isHdrp17, bool is17Point5)
    {
        var (file, bw) = CreateSyntheticFile("level0", major, minor, build);
        EnsureType(file, ClassIDType.RenderSettings);
        const long pipeScriptId = 10, pipeId = 11;
        const long globScriptId = 12, globId = 13;

        AddMonoScript(file, pipeScriptId, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, globScriptId, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");

        if (isHdrp17)
        {
            string gsHash = is17Point5 ? "5758447F0F469274D6F866AAF461133A" : "B256A381CA4E71209D4957BC77A56694";
            AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, gsHash, w =>
            {
                if (is17Point5) WriteGraphicsSettings6000_5(w, pipeId, globId);
                else WriteGraphicsSettings6000_3(w, pipeId, globId);
            });

            ulong camFrameD1 = (1UL << 30) | (1UL << 12);
            ulong camFrameD2 = 1UL << (96 - 64);
            AddMonoBehaviour(file, bw, globId, 0, 1, globScriptId, "HdrpGlobalSettings", "B1111111111111111111111111111111", w =>
            {
                w.Write(1L);
                WriteAlignedString(w, "RenderingPathFrameSettings");
                WriteAlignedString(w, "UnityEngine.Rendering.HighDefinition");
                WriteAlignedString(w, "Unity.RenderPipelines.HighDefinition.Runtime");
                w.Write(1);          // m_Version
                w.Write(camFrameD1); // data1
                w.Write(camFrameD2); // data2
                w.Write(new byte[32]);
            });

            AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "Hdrp17Asset", "B2222222222222222222222222222222", w =>
            {
                w.Write(10);                        // m_Version
                w.Write(new byte[3 * 172]);         // 3x ObsoleteFrameSettings
                w.Write(new byte[2 * 12]);          // obsolete volume profiles
                w.Write(new byte[3 * 64]);          // 3x FrameSettings
                for (int i = 0; i < 4; i++) w.Write(0); // 4x string lists
                w.Write(0); w.Write(0);             // 2 ints
                w.Write(0);                         // obsolete diffusion profile list
                w.Write(0);                         // m_ShouldUseConservativeEnclosingSphere
                if (is17Point5) w.Write(64);        // m_NumIterationsEnclosingSphere (HDRP 17.5!)

                w.Write(new byte[7 * 4]);           // supportShadowMask..subsurfaceScatteringAttenuation
                WriteEmptyScalableSetting(w);       // sssSampleBudget
                WriteEmptyScalableSetting(w);       // sssDownsampleSteps
                w.Write(new byte[2 * 4]);           // volumetrics, volumetricClouds
                WriteAlignedBool(w, true);          // supportLightLayers
                w.Write(0);                         // renderingLayerMaskBuffer
                w.Write(new byte[(is17Point5 ? 23 : 22) * 4]); // supportWater..supportedLitShaderMode (+waterCausticsMeshResolution in 17.5)
                WriteEmptyScalableSetting(w);       // planarReflectionResolution
                WriteEmptyScalableSetting(w);       // cubeReflectionResolution
                WriteAlignedBool(w, true);          // supportDecals
                WriteAlignedBool(w, true);          // supportDecalLayers
                WriteAlignedBool(w, true);          // supportSurfaceGradient
                WriteAlignedBool(w, false);         // decalNormalBufferHP
                w.Write(new byte[21 * 4]);          // supportHighQualityLineRendering..supportedRayTracingMode
                w.Write(new byte[26 * 4]);          // GlobalLightLoopSettings
                w.Write(new byte[14 * 4]);          // hdShadowInitParams prefix
                WriteIntScalableSetting(w, 512, 1024, 2048, 4096); // dirRes
                WriteIntScalableSetting(w, 256, 512, 1024, 2048);  // punctualRes
                WriteEmptyScalableSetting(w);       // areaRes
                w.Write(new byte[6 * 4]);           // shadow limits
                w.Write(900);                       // decal drawDistance
                w.Write(4096); w.Write(4096);       // atlasWidth, atlasHeight
                WriteEmptyScalableSetting(w);       // transparentTextureResolution
                WriteAlignedBool(w, true);          // perChannelMask -> 4 decal RTs
            });
        }
        else
        {
            // HDRP 10 (2020.3): no GlobalSettings asset; FrameSettings live directly in HDRenderPipelineAsset
            AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "F50A5068BE8DCA4282DC2A76F248E869", w =>
                WriteGraphicsSettings2020_3(w, pipeId));

            ulong camFrameD1 = (1UL << 30) | (1UL << 12);
            AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "Hdrp10Asset", "B3333333333333333333333333333333", w =>
            {
                w.Write(new byte[56]);              // 3x PPtr + lensAttenuation + useRenderGraph + defaultLookDevProfile
                w.Write(camFrameD1);
                w.Write(0UL);
                w.Write(new byte[44 + 60 + 60]);
                WriteHdrp10RenderPipelineSettings(w, layers: true, decals: true, decalLayers: false, perChannelMask: true, drawDist: 850);
            });
        }

        FinalizeSyntheticFile(file, bw);

        var result = SceneCameraReader.Read([file], null, new TypeTreeStore(), [], CancellationToken.None);
        Assert.Null(result.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, result.ActiveRenderPipeline);
        Assert.NotNull(result.HdrpSettings);
        Assert.Equal(expectedGen, result.HdrpSettings!.Value.HdrpGeneration);
        Assert.True(result.HdrpSettings.Value.LightLayers);
        Assert.True(result.HdrpSettings.Value.Decals);
        Assert.Equal(4, result.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(isHdrp17 ? 900f : 850f, result.HdrpSettings.Value.DecalDrawDistance);
        if (isHdrp17)
        {
            Assert.True(result.HdrpSettings.Value.DecalLayers);
            Assert.True(result.HdrpSettings.Value.DecalSurfaceGradient);
            Assert.Equal(4096, result.HdrpSettings.Value.DirectionalShadowResolution3);
        }
    }

    // =========================================================================
    // 8. Fail-Closed Malformed Binary Payload Safety Tests
    // =========================================================================

    [Fact]
    public void StrippedLegacyDecoders_RejectMalformedBooleansTruncatedBodiesAndInvalidIndicesFailClosed()
    {
        var (file, bw) = CreateSyntheticFile("corrupt", 2019, 4, 41);
        const long lwrpPipeScriptId = 1, lwrpCamScriptId = 2, urpPipeScriptId = 3, urpCamScriptId = 4, legacyLightScriptId = 5;
        AddMonoScript(file, lwrpPipeScriptId, "LightweightRenderPipelineAsset", PlayerRenderPipelineSettings.LwrpNamespace);
        AddMonoScript(file, lwrpCamScriptId, "LWRPAdditionalCameraData", PlayerRenderPipelineSettings.LwrpNamespace);
        AddMonoScript(file, urpPipeScriptId, "UniversalRenderPipelineAsset", PlayerRenderPipelineSettings.UniversalNamespace);
        AddMonoScript(file, urpCamScriptId, "UniversalAdditionalCameraData", PlayerRenderPipelineSettings.UniversalNamespace);
        AddMonoScript(file, legacyLightScriptId, "LWRPAdditionalLightData", PlayerRenderPipelineSettings.LwrpNamespace);

        // 1) Truncated LWRP pipeline (< 32B)
        AddMonoBehaviour(file, bw, 100, 0, 1, lwrpPipeScriptId, "TruncLwrp", "C1111111111111111111111111111111", w => w.Write(new byte[12]));
        // 2) Corrupt LWRP camera data (renderShadows = 5, invalid bool!)
        AddMonoBehaviour(file, bw, 101, 0, 1, lwrpCamScriptId, "", "C2222222222222222222222222222222", w =>
        {
            w.Write(5); w.Write(0); w.Write(0);
        });
        // 3) Corrupt URP 7-9 pipeline (invalid bool value 99 for m_RequireDepthTexture)
        AddMonoBehaviour(file, bw, 102, 0, 1, urpPipeScriptId, "BadUrp7", "C3333333333333333333333333333333", w =>
        {
            w.Write(5); w.Write(1); WritePPtr(w, 0, 0);
            w.Write(1); WritePPtr(w, 0, 99);
            w.Write(0); w.Write(99); w.Write(0); w.Write(0); w.Write(1); w.Write(1);
            w.Write(new byte[24]);
        });
        // 4) Corrupt URP 7-9 camera data (invalid postProc = 7)
        AddMonoBehaviour(file, bw, 103, 0, 1, urpCamScriptId, "", "C4444444444444444444444444444444", w =>
        {
            w.Write(1); w.Write(0); w.Write(0);
            w.Write(0); w.Write(0);
            w.Write(0); w.Write(1u); WritePPtr(w, 0, 0);
            w.Write(7); w.Write(0); w.Write(0);
        });
        // 5) Corrupt legacy light data (w0 = 42, not 0/1 and body < 12B)
        AddMonoBehaviour(file, bw, 104, 0, 1, legacyLightScriptId, "", "C5555555555555555555555555555555", w => w.Write(42));
        // 6) Corrupt 12B URP 10-17 UniversalAdditionalLightData (m_Version = 1, usePipe = 99, tier = 99) -> must fail closed (never misread m_Version=1 as UsePipelineSettings=true!)
        const long urpLightScriptId = 6;
        AddMonoScript(file, urpLightScriptId, "UniversalAdditionalLightData", PlayerRenderPipelineSettings.UniversalNamespace);
        AddMonoBehaviour(file, bw, 105, 0, 1, urpLightScriptId, "", "C6666666666666666666666666666666", w =>
        {
            w.Write(1);  // m_Version = 1
            w.Write(99); // invalid m_UsePipelineSettings
            w.Write(99); // invalid m_AdditionalLightsShadowResolutionTier
        });
        // 7) Valid 12B URP 10-17 UniversalAdditionalLightData (m_Version = 1, usePipe = 0, tier = 1) -> succeeds cleanly
        AddMonoBehaviour(file, bw, 106, 0, 1, urpLightScriptId, "", "C7777777777777777777777777777777", w =>
        {
            w.Write(1); // m_Version = 1
            w.Write(0); // m_UsePipelineSettings = false
            w.Write(1); // m_AdditionalLightsShadowResolutionTier = 1
        });

        FinalizeSyntheticFile(file, bw);

        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedLightweightPipeline(ObjectAtMono(file, 100), (MonoScript)file.ObjectsDic[lwrpPipeScriptId], out _));
        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedLightweightCameraData(ObjectAtMono(file, 101), (MonoScript)file.ObjectsDic[lwrpCamScriptId], out _));
        // Corrupt URP 7-9 pipeline (invalid bool value 99) fails closed cleanly (either false or InvalidDataException, never silently succeeds).
        bool badUrp7Accepted;
        try
        {
            badUrp7Accepted = PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(ObjectAtMono(file, 102), (MonoScript)file.ObjectsDic[urpPipeScriptId], out _);
        }
        catch (InvalidDataException)
        {
            badUrp7Accepted = false;
        }
        Assert.False(badUrp7Accepted);
        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(ObjectAtMono(file, 103), (MonoScript)file.ObjectsDic[urpCamScriptId], out _));
        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedLegacyLightData(ObjectAtMono(file, 104), (MonoScript)file.ObjectsDic[legacyLightScriptId], out _));
        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedLegacyLightData(ObjectAtMono(file, 105), (MonoScript)file.ObjectsDic[urpLightScriptId], out _));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedLegacyLightData(ObjectAtMono(file, 106), (MonoScript)file.ObjectsDic[urpLightScriptId], out var validUrp10Light));
        Assert.False(validUrp10Light.UsePipelineSettings);
        Assert.Equal(1, validUrp10Light.AdditionalLightsShadowResolutionTier);
    }

    [Fact]
    public void StrippedHdrp9_LayoutA_FullSizedOver800Bytes_DecodesFrameSettingsVolumeAndLensAttenuation()
    {
        var (file, bw) = CreateSyntheticFile("level0", 2019, 4, 28);
        const long pipeScriptId = 10, pipeId = 11;
        const long camScriptId = 12, camCompId = 13, camGoId = 14, camTrId = 15, camObjId = 16;
        const long volProfileScriptId = 17, volProfileId = 18;
        const long veScriptId = 19, veId = 20;

        AddMonoScript(file, pipeScriptId, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, camScriptId, "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, volProfileScriptId, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, veScriptId, "VisualEnvironment", "UnityEngine.Rendering.HighDefinition");

        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "2753497A53792ED77A7DE83342D4CF97", w =>
            WriteGraphicsSettings2018Or2019(w, pipeId));

        ulong camFrameD1 = (1UL << 30) | (1UL << 12); // LightLayers + Decals
        AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "Hdrp9LayoutAAsset", "D1111111111111111111111111111111", w =>
        {
            long bodyStart = w.BaseStream.Position;
            // Realistic full-sized HDRP 9 Layout A (>= 850B, no obsolete 3x172B frames, m_RenderPipelineResources.m_FileID = 0):
            WritePPtr(w, 0, 0);              // +0:  m_RenderPipelineResources
            WritePPtr(w, 0, 0);              // +12: m_RenderPipelineRayTracingResources
            WritePPtr(w, 0, volProfileId);   // +24: m_DefaultVolumeProfile
            w.Write(1);                      // +36: m_LensAttenuation = ImperfectLens
            WriteAlignedBool(w, false);      // +40: m_UseRenderGraph = false
            WritePPtr(w, 0, 0);              // +44: m_DefaultLookDevProfile
            w.Write(camFrameD1);             // +56: camera FrameSettings bitDatas.data1
            w.Write(1UL << 32);              // +64: camera FrameSettings bitDatas.data2 (DecalLayerBitInData2 = 96 - 64)
            w.Write(new byte[44 + 2 * 60]);  // +72..235: remaining camera + 2 reflection FrameSettings
            WriteHdrp10RenderPipelineSettings(
                w,
                layers: true,
                decals: true,
                decalLayers: true,
                perChannelMask: true,
                drawDist: 825,
                sssSampleBudgetValues: [1, 2, 4],
                sssSampleBudgetId: "Default",
                colorBufferFormat: 90,
                supportedLitShaderMode: 2);
            // Append realistic post-processing / XR / virtual-texturing tail so total body exceeds 850B!
            w.Write(new byte[340]);
            Assert.True(w.BaseStream.Position - bodyStart >= 850);
        });

        AddGameObjectWithCamera(file, camGoId, camTrId, camObjId, camCompId, "Main Camera");
        AddMonoBehaviour(file, bw, camCompId, camGoId, 1, camScriptId, "", "D2222222222222222222222222222222", w =>
        {
            w.Write(8);
            w.Write(new byte[4 + 172]);
            w.Write(0);
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f);
            WriteAlignedBool(w, true);
            w.Write(0xFFFFFFFFu);
            WritePPtr(w, 0, 0);
            w.Write(new byte[96]);
            w.Write(0xFFFFFFFFu);
        });

        AddMonoBehaviour(file, bw, volProfileId, 0, 1, volProfileScriptId, "DefaultHdrp9Profile", "D3333333333333333333333333333333", w =>
        {
            w.Write(1);
            WritePPtr(w, 0, veId);
        });
        AddMonoBehaviour(file, bw, veId, 0, 1, veScriptId, "VisualEnvironment", "D4444444444444444444444444444444", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedString(w, "Visual Environment");
            WriteIntParam(w, true, 1);
            WriteIntParam(w, true, 1);
        });

        FinalizeSyntheticFile(file, bw);

        var result = SceneCameraReader.Read([file], null, new TypeTreeStore(), [], CancellationToken.None);
        Assert.NotNull(result.HdrpSettings);
        Assert.Equal(9, result.HdrpSettings.Value.HdrpGeneration);
        Assert.True(result.HdrpSettings.Value.LightLayers);
        Assert.True(result.HdrpSettings.Value.Decals);
        Assert.True(result.HdrpSettings.Value.DecalLayers);
        Assert.Equal(4, result.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(825f, result.HdrpSettings.Value.DecalDrawDistance);
        Assert.NotNull(result.HdrpVolumes);
        Assert.Equal(1, result.HdrpVolumes!.LensAttenuationMode);
        Assert.NotNull(result.HdrpVolumes.DefaultProfile);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(360)]
    public void StrippedHdrp7_TruncatedPayload_FailsClosedWithoutMisroutingToHdrp9LayoutA(int truncatedBodyBytes)
    {
        var (file, bw) = CreateSyntheticFile("level0", 2019, 3, 15);
        const long pipeScriptId = 10, pipeId = 11;
        const long camScriptId = 12, camCompId = 13, camGoId = 14, camTrId = 15, camObjId = 16;

        AddMonoScript(file, pipeScriptId, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, camScriptId, "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition");

        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "2753497A53792ED77A7DE83342D4CF97", w =>
            WriteGraphicsSettings2018Or2019(w, pipeId));

        AddMonoBehaviour(file, bw, pipeId, 0, 1, pipeScriptId, "TruncatedHdrp7Asset", "D5555555555555555555555555555555", w =>
        {
            // Truncated HDRP 7 body starting with m_Version = 6 + truncated obsolete frame bytes (< 720B).
            // Must NEVER misroute into HDRP 9 Layout A; must fail closed cleanly!
            w.Write(6);
            w.Write(new byte[truncatedBodyBytes - 4]);
        });

        AddGameObjectWithCamera(file, camGoId, camTrId, camObjId, camCompId, "Main Camera");
        AddMonoBehaviour(file, bw, camCompId, camGoId, 1, camScriptId, "", "D6666666666666666666666666666666", w =>
        {
            w.Write(7);
            w.Write(new byte[4 + 172]);
            w.Write(0);
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f);
            WriteAlignedBool(w, true);
            w.Write(0xFFFFFFFFu);
            WritePPtr(w, 0, 0);
            w.Write(new byte[76]);
            w.Write(0xFFFFFFFFu);
        });

        FinalizeSyntheticFile(file, bw);

        var result = SceneCameraReader.Read([file], null, new TypeTreeStore(), [], CancellationToken.None);
        Assert.Null(result.HdrpSettings);
        Assert.Null(result.HdrpVolumes);
        Assert.False(string.IsNullOrWhiteSpace(result.ShaderError));
    }

    // =========================================================================
    // Helpers: Material Builders, Geometry, Camera, Pixel Readback, DXBC Assembler, Synthetic SerializedFile
    // =========================================================================

    private readonly record struct Rgba8(byte R, byte G, byte B, byte A);

    private static ShaderPreviewScene BuildUrpDeferredOnlyMaterial(
        string name,
        NumericsVector4 gb0,
        NumericsVector4 gb1,
        NumericsVector4 gb2,
        NumericsVector4 gb3,
        bool octNormals,
        bool strippedKeywordOct,
        bool writesBakedGi)
    {
        var vs = DeferredDxbc.BuildWorldTransformVsStage();
        var ps = DeferredDxbc.BuildGBufferPsStage(gb0, gb1, gb2, gb3, embedOctPack4095Constant: octNormals, declareBakedGiSh: writesBakedGi);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        string[] keywords = octNormals && !strippedKeywordOct ? ["_GBUFFER_NORMALS_OCT"] : [];
        var pass = new LegacyShaderPreviewPass(name, "GBuffer", "UniversalGBuffer", keywords, state, vs, ps);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [draw],
            AmbientLinear: new NumericsVector3(0.22f, 0.22f, 0.25f),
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
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1)
        };
    }

    private static ShaderPreviewScene BuildUrpForwardTransparentMaterial(string name, NumericsVector4 color)
    {
        var vs = DeferredDxbc.BuildWorldTransformVsStage();
        var ps = new ShaderPreviewStage(DeferredDxbc.BuildSolidColorPs(color), [], []);
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha
        };
        var pass = new LegacyShaderPreviewPass(name, "ForwardLit", "UniversalForward", [], state, vs, ps);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [draw],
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
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 1),
            RenderQueue = 3000
        };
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
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        renderer.AddMesh(meshKey, vertices, [0u, 1u, 2u, 0u, 2u, 3u]);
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

    private static double ComputeRgbMad(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            count += 3;
        }
        return count > 0 ? (double)sum / count : 0.0;
    }

    private static (SerializedFile File, BinaryWriter Writer) CreateSyntheticFile(string name, int major, int minor, int build)
    {
        var manager = new AssetsManager();
        var file = CreateSerializedFileCore(manager, name, [major, minor, build, 1]);
        var ms = new MemoryStream();
        return (file, new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true));
    }

    private static SerializedFile CreateSerializedFileCore(AssetsManager manager, string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = Path.Combine(Path.GetTempPath(), "urp-legacy-synthetic", fileName);
        sf.unityVersion = $"{version[0]}.{version[1]}.{version[2]}f1";
        sf.version = version;
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader
        {
            m_Version = version[0] >= 6000 && version[1] >= 5
                ? SerializedFileFormatVersion.ExtractableTypeTree
                : SerializedFileFormatVersion.LargeFilesSupport
        };
        sf.m_Types = [];
        sf.m_Objects = [];
        sf.Objects = [];
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = [];
        typeof(SerializedFile)
            .GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static void FinalizeSyntheticFile(SerializedFile file, BinaryWriter bw)
    {
        bw.Flush();
        var bytes = ((MemoryStream)bw.BaseStream).ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        bw.Dispose();

        if (!string.Equals(file.fileName, "globalgamemanagers", StringComparison.OrdinalIgnoreCase))
        {
            var managers = CreateSerializedFileCore(file.assetsManager, "globalgamemanagers", file.version);
            managers.originalPath = file.originalPath;
            managers.m_Types = file.m_Types;
            managers.m_Objects = file.m_Objects;
            managers.Objects = file.Objects;
            managers.ObjectsDic = file.ObjectsDic;
            managers.ObjectInfoDic = file.ObjectInfoDic;
            managers.reader = file.reader.Clone();
        }
    }

    private static MonoBehaviour ObjectAtMono(SerializedFile file, long pathId)
    {
        var info = file.ObjectInfoDic[pathId];
        var objReader = new ObjectReader(file.reader, file, info);
        objReader.Reset();
        return new MonoBehaviour(objReader);
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Synthetic.Assembly.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
        var info = new ObjectInfo { m_PathID = pathId, classID = (int)ClassIDType.MonoScript };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
            file.m_Types.Add(new SerializedType { classID = (int)id });
    }

    private static void AddGameObjectWithTransform(SerializedFile file, long goId, long trId, string name, params long[] extraComponentIds)
    {
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;
        var comps = new List<PPtr<Component>> { new(0, trId, file) };
        foreach (long cid in extraComponentIds) comps.Add(new(0, cid, file));
        go.m_Components = comps.ToArray();
        file.Objects.Add(go);
        file.ObjectsDic[goId] = go;
        var goInfo = new ObjectInfo { m_PathID = goId, classID = (int)ClassIDType.GameObject };
        file.m_Objects.Add(goInfo);
        file.ObjectInfoDic[goId] = goInfo;

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = new(0f, 0f, 0f);
        tr.m_LocalRotation = new(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new(1f, 1f, 1f);
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];
        go.m_Transform = tr;
        file.Objects.Add(tr);
        file.ObjectsDic[trId] = tr;
        var trInfo = new ObjectInfo { m_PathID = trId, classID = (int)ClassIDType.Transform };
        file.m_Objects.Add(trInfo);
        file.ObjectInfoDic[trId] = trInfo;
    }

    private static void AddGameObjectWithCamera(SerializedFile file, long goId, long trId, long camId, long extraCompId, string name)
    {
        EnsureType(file, ClassIDType.Camera);
        AddGameObjectWithTransform(file, goId, trId, name, camId, extraCompId);
        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = file;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, file);
        cam.m_Enabled = 1;
        cam.m_ClearFlags = 1;
        cam.m_NearClipPlane = 0.3f;
        cam.m_FarClipPlane = 1000f;
        cam.m_FieldOfView = 60f;
        cam.m_Depth = 0f;
        cam.m_BackGroundColor = new(0.19f, 0.3f, 0.47f, 1f);
        cam.m_CullingMask = uint.MaxValue;
        file.Objects.Add(cam);
        file.ObjectsDic[camId] = cam;
        var info = new ObjectInfo { m_PathID = camId, classID = (int)ClassIDType.Camera };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[camId] = info;
    }

    private static void AddGameObjectWithLight(SerializedFile file, long goId, long trId, long lightId, long extraCompId, string name, LightType type)
    {
        EnsureType(file, ClassIDType.Light);
        AddGameObjectWithTransform(file, goId, trId, name, lightId, extraCompId);
        var light = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        light.assetsFile = file;
        light.m_PathID = lightId;
        light.type = ClassIDType.Light;
        light.m_GameObject = new PPtr<GameObject>(0, goId, file);
        light.m_Enabled = 1;
        light.m_Type = type;
        light.m_Color = new(1f, 1f, 1f, 1f);
        light.m_Intensity = 3.14f;
        light.m_Range = 10f;
        light.m_SpotAngle = 30f;
        light.m_Cookie = new PPtr<Texture>(0, 0, file);
        light.m_Shadows = new ShadowSettings { m_Type = 2 };
        light.m_BakingOutput = new LightBakingOutput();
        file.Objects.Add(light);
        file.ObjectsDic[lightId] = light;
        var info = new ObjectInfo { m_PathID = lightId, classID = (int)ClassIDType.Light };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[lightId] = info;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goPathId, byte enabled, long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_OldTypeHash = Convert.FromHexString(hashHex)
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)ClassIDType.MonoBehaviour, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void WriteGraphicsSettings2018Or2019(BinaryWriter w, long pipelinePathId)
    {
        // Unity 2018.4 / 2019.2 / 2019.3-2019.4 GraphicsSettings: 8*16B builtin shaders + AlwaysIncluded(0) + Preloaded(0) + SpritesDefaultMaterial(12B) + CustomRenderPipeline(12B).
        w.Write(new byte[8 * 16]);
        w.Write(0); // m_AlwaysIncludedShaders
        w.Write(0); // m_PreloadedShaders
        WritePPtr(w, 0, 0);              // m_SpritesDefaultMaterial
        WritePPtr(w, 0, pipelinePathId); // m_CustomRenderPipeline
        w.Write(new byte[64]);
    }

    private static void WriteGraphicsSettings2020_3(BinaryWriter w, long pipelinePathId)
    {
        // Unity 2020.3 GraphicsSettings: 8*16B builtin shaders + m_VideoShadersIncludeMode(4) + AlwaysIncluded(0) + Preloaded(0) + SpritesDefaultMaterial(12B) + CustomRenderPipeline(12B).
        w.Write(new byte[8 * 16 + 4]);
        w.Write(0); // m_AlwaysIncludedShaders
        w.Write(0); // m_PreloadedShaders
        WritePPtr(w, 0, 0);              // m_SpritesDefaultMaterial
        WritePPtr(w, 0, pipelinePathId); // m_CustomRenderPipeline
        w.Write(new byte[64]);
    }

    private static void WriteGraphicsSettings6000_3(BinaryWriter w, long pipelinePathId, long globalSettingsPathId = 0)
    {
        // Unity 6000.0/6000.3: 7*16B + m_VideoShadersIncludeMode(4) + AlwaysIncluded(0) + Preloaded(0) + PreloadTimeLimit(4) + SpritesDefaultMaterial(12) + CustomRenderPipeline(12)
        // + TransparencySort & TierGraphicsSettings(16+48) + platforms(0) + flags(8) + m_CurrentRenderPipelineGlobalSettings(12).
        w.Write(new byte[7 * 16 + 4]);
        w.Write(0); // m_AlwaysIncludedShaders
        w.Write(0); // m_PreloadedShaders
        w.Write(0); // m_PreloadShadersBatchTimeLimit
        WritePPtr(w, 0, 0);              // m_SpritesDefaultMaterial
        WritePPtr(w, 0, pipelinePathId); // m_CustomRenderPipeline
        w.Write(new byte[16 + 3 * 16]);  // transparency sorting + TierGraphicsSettings
        w.Write(0);                      // platforms count = 0
        w.Write(new byte[8]);            // aligned flags before m_CurrentRenderPipelineGlobalSettings
        WritePPtr(w, 0, globalSettingsPathId);
        w.Write(new byte[16]);
    }

    private static void WriteGraphicsSettings6000_5(BinaryWriter w, long pipelinePathId, long globalSettingsPathId = 0)
    {
        // Unity 6000.5: same as 6000.3 plus 2x (16B settings + aligned string) before m_SpritesDefaultMaterial.
        w.Write(new byte[7 * 16 + 4]);
        w.Write(0); // m_AlwaysIncludedShaders
        w.Write(0); // m_PreloadedShaders
        w.Write(0); // m_PreloadShadersBatchTimeLimit
        w.Write(new byte[16]); WriteAlignedString(w, ""); // shader-tracing collection #1
        w.Write(new byte[16]); WriteAlignedString(w, ""); // shader-tracing collection #2
        WritePPtr(w, 0, 0);              // m_SpritesDefaultMaterial
        WritePPtr(w, 0, pipelinePathId); // m_CustomRenderPipeline
        w.Write(new byte[16 + 3 * 16]);  // transparency sorting + TierGraphicsSettings
        w.Write(0);                      // platforms count = 0
        w.Write(new byte[8]);            // aligned flags before m_CurrentRenderPipelineGlobalSettings
        WritePPtr(w, 0, globalSettingsPathId);
        w.Write(new byte[16]);
    }

    private static void WriteHdrp7Or8RenderPipelineSettings(BinaryWriter w, bool layers, bool decals, bool decalLayers, bool perChannelMask, int drawDist)
    {
        w.Write(new byte[10 * 4]);
        WriteAlignedBool(w, layers);
        WriteAlignedBool(w, decals);
        WriteAlignedBool(w, decalLayers);
        w.Write(new byte[31 * 4]);
        WriteIntScalableSetting(w, 256, 512, 1024, 2048);
        WriteIntScalableSetting(w, 256, 512, 1024, 2048);
        WriteEmptyScalableSetting(w);
        w.Write(new byte[6 * 4]);
        w.Write(drawDist);
        w.Write(4096); w.Write(4096);
        WriteAlignedBool(w, perChannelMask);
    }

    private static void WriteHdrp10RenderPipelineSettings(
        BinaryWriter w,
        bool layers,
        bool decals,
        bool decalLayers,
        bool perChannelMask,
        int drawDist,
        int[]? sssSampleBudgetValues = null,
        string sssSampleBudgetId = "",
        int colorBufferFormat = 0,
        int supportedLitShaderMode = 0)
    {
        w.Write(new byte[6 * 4]);
        if (sssSampleBudgetValues is { Length: > 0 } || !string.IsNullOrEmpty(sssSampleBudgetId))
            WriteIntScalableSettingWithId(w, sssSampleBudgetId, sssSampleBudgetValues ?? []);
        else
            WriteEmptyScalableSetting(w);
        w.Write(1); // supportVolumetrics
        WriteAlignedBool(w, layers);
        w.Write(1); // supportDistortion
        w.Write(1); // supportTransparentBackface
        w.Write(0); // supportTransparentDepthPrepass
        w.Write(0); // supportTransparentDepthPostpass
        w.Write(colorBufferFormat);      // GraphicsFormat enum (e.g. R11G11B10 = 90, R16G16B16A16 = 48)
        w.Write(1);                      // supportCustomPass
        w.Write(supportedLitShaderMode); // 0=ForwardOnly, 1=DeferredOnly, 2=Both
        WriteAlignedBool(w, decals);
        WriteAlignedBool(w, decalLayers);
        w.Write(new byte[(8 + 20 + 11) * 4]);
        WriteIntScalableSetting(w, 256, 512, 1024, 2048);
        WriteIntScalableSetting(w, 256, 512, 1024, 2048);
        WriteEmptyScalableSetting(w);
        w.Write(new byte[6 * 4]);
        w.Write(drawDist);
        w.Write(4096); w.Write(4096);
        WriteAlignedBool(w, perChannelMask);
    }

    private static void WriteHdrp7LightBody(BinaryWriter w, float lightDimmer, bool affectDiffuse, bool affectSpecular, int pointType, int spotShape, int areaShape)
    {
        w.Write(10);                  // m_Version = 10 (HDRP 7 migration header)
        w.Write(new byte[28]);        // 28B obsolete/legacy header
        w.Write(new byte[12]);        // m_Intensity, m_EnableSpotReflector, m_LuxAtDistance
        w.Write(50f);                 // m_InnerSpotPercent
        w.Write(lightDimmer);         // m_LightDimmer
        w.Write(1.0f);                // m_VolumetricDimmer
        w.Write(0);                   // m_LightUnit
        w.Write(500f);                // m_FadeDistance
        WriteAlignedBool(w, affectDiffuse);
        WriteAlignedBool(w, affectSpecular);
        w.Write(0);                   // m_NonLightmappedOnly (4B)
        w.Write(1f); w.Write(1f);     // shapeWidth, shapeHeight
        w.Write(1f); w.Write(0.25f);  // aspectRatio, shapeRadius
        w.Write(1f);                  // m_SoftnessScale
        WriteAlignedBool(w, false);   // useCustomSpotCone
        w.Write(30f);                 // customSpotCone
        w.Write(1f);                  // maxSmoothness
        WriteAlignedBool(w, true);    // applyRangeAttenuation
        w.Write(0);                   // displayAreaLightEmissiveMesh
        WritePPtr(w, 0, 0);           // areaLightCookie
        w.Write(new byte[120]);       // areaLightShadowCone..evsm
        w.Write(1);                   // lightlayersMask
        WriteAlignedBool(w, true);    // linkShadowLayers
        w.Write(0.2f);                // shadowNearPlane
        w.Write(new byte[24]);        // blocker..maxDepthBias
        w.Write(512);                 // shadowResOverride
        WriteAlignedBool(w, false);   // shadowResUseOverride
        w.Write(1);                   // shadowResLevel
        w.Write(1f);                  // shadowDimmer
        w.Write(1f);                  // volumetricShadowDimmer
        w.Write(500f);                // shadowFadeDistance
        w.Write(new byte[16]);        // useContactShadow, rayTracedContactShadow
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); // shadowTint
        WriteAlignedBool(w, false);   // penumbraTint
        w.Write(0.5f); w.Write(0.5f); // normalBias, slopeBias
        w.Write(0);                   // shadowUpdateMode
        w.Write(90f); w.Write(0.05f); // barnDoorAngle, barnDoorLength
        w.Write(0);                   // cascade ratios count
        w.Write(0);                   // cascade borders count
        w.Write(new byte[28]);        // trailing obsolete block
        w.Write(pointType);
        w.Write(spotShape);
        w.Write(areaShape);
    }

    private static void WriteHdrp10LightBody(BinaryWriter w, float lightDimmer, bool affectDiffuse, bool affectSpecular, int pointType, int spotShape, int areaShape)
    {
        w.Write(11);                  // m_Version = 11 (HDRP 9 migration header)
        w.Write(new byte[28]);        // 28B obsolete/legacy header
        w.Write(new byte[12]);        // m_Intensity, m_EnableSpotReflector, m_LuxAtDistance
        w.Write(50f);                 // m_InnerSpotPercent
        w.Write(100f);                // m_SpotIESCutoffPercent (added in HDRP 9/10)
        w.Write(lightDimmer);         // m_LightDimmer
        w.Write(1.0f);                // m_VolumetricDimmer
        w.Write(0);                   // m_LightUnit
        w.Write(500f);                // m_FadeDistance
        w.Write(0);                   // m_VolumetricFadeDistance
        WriteAlignedBool(w, affectDiffuse);
        WriteAlignedBool(w, affectSpecular);
        w.Write(0);                   // m_NonLightmappedOnly (4B)
        w.Write(1f); w.Write(1f);
        w.Write(1f); w.Write(0.25f);
        w.Write(1f);
        WriteAlignedBool(w, false);
        w.Write(30f);
        w.Write(1f);
        WriteAlignedBool(w, true);
        w.Write(0);
        WritePPtr(w, 0, 0);           // areaLightCookie
        w.Write(new byte[24]);        // m_IESPoint, m_IESSpot
        w.Write(new byte[128]);       // raytracing..evsmBlurPasses
        w.Write(1);
        WriteAlignedBool(w, true);
        w.Write(0.2f);
        w.Write(new byte[24]);
        w.Write(512);
        WriteAlignedBool(w, false);
        w.Write(1);
        w.Write(1f);
        w.Write(1f);
        w.Write(500f);
        w.Write(new byte[16]);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
        WriteAlignedBool(w, false);
        w.Write(0.5f); w.Write(0.5f);
        w.Write(new byte[20]);        // m_ShadowUpdateMode..m_CachedShadowAngularThreshold
        w.Write(90f); w.Write(0.05f); // barnDoorAngle, barnDoorLength
        w.Write(0);                   // m_preserveCachedShadow
        w.Write(0);                   // ratioCount
        w.Write(0);                   // borderCount
        w.Write(new byte[60]);        // m_ShadowAlgorithm..m_ObsoleteContactShadows
        w.Write(pointType);
        w.Write(spotShape);
        w.Write(areaShape);
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId) { bw.Write(fileId); bw.Write(pathId); }
    private static void WriteAlignedBool(BinaryWriter bw, bool value) { bw.Write((byte)(value ? 1 : 0)); Align4(bw); }
    private static void WriteBoolParam(BinaryWriter bw, bool ov, bool value) { WriteAlignedBool(bw, ov); WriteAlignedBool(bw, value); }
    private static void WriteIntParam(BinaryWriter bw, bool ov, int value) { WriteAlignedBool(bw, ov); bw.Write(value); }
    private static void WriteFloatParam(BinaryWriter bw, bool ov, float value) { WriteAlignedBool(bw, ov); bw.Write(value); }
    private static void WriteMinFloatParam12(BinaryWriter bw, bool ov, float value, float min) { WriteAlignedBool(bw, ov); bw.Write(value); bw.Write(min); }
    private static void WriteClampedFloatParam16(BinaryWriter bw, bool ov, float value, float min, float max) { WriteAlignedBool(bw, ov); bw.Write(value); bw.Write(min); bw.Write(max); }
    private static void WriteClampedIntParam16(BinaryWriter bw, bool ov, int value, int min, int max) { WriteAlignedBool(bw, ov); bw.Write(value); bw.Write(min); bw.Write(max); }
    private static void WriteColorParam32(BinaryWriter bw, bool ov, float r, float g, float b, float a) { WriteAlignedBool(bw, ov); bw.Write(r); bw.Write(g); bw.Write(b); bw.Write(a); bw.Write(0); bw.Write(0); bw.Write(0); }
    private static void WriteVec2Param12(BinaryWriter bw, bool ov, float x, float y) { WriteAlignedBool(bw, ov); bw.Write(x); bw.Write(y); }
    private static void WriteVec4Param20(BinaryWriter bw, bool ov, float x, float y, float z, float w) { WriteAlignedBool(bw, ov); bw.Write(x); bw.Write(y); bw.Write(z); bw.Write(w); }
    private static void WriteTextureParam16(BinaryWriter bw, bool ov) { WriteAlignedBool(bw, ov); WritePPtr(bw, 0, 0); }
    private static void WriteEmptyScalableSetting(BinaryWriter bw) { bw.Write(0); bw.Write(0); }
    private static void WriteIntScalableSetting(BinaryWriter bw, params int[] values) =>
        WriteIntScalableSettingWithId(bw, "", values);
    private static void WriteIntScalableSettingWithId(BinaryWriter bw, string id, params int[] values)
    {
        bw.Write(values.Length);
        foreach (int v in values) bw.Write(v);
        WriteAlignedString(bw, id);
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
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0) for (long i = 0; i < 4 - mod; i++) bw.Write((byte)0);
    }

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
    {
        public override bool HasDirect3D11 => true;
        public ShaderPreviewState State { get; init; } = new()
        {
            Cull = ShaderPreviewCull.Back,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true
        };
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
        public override IReadOnlyList<string> DefaultKeywords { get; } = [];
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef synthetic) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => synthetic.VertexVariants.Select(v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => synthetic.PixelVariants.Select(p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is not SyntheticPassDef synthetic)
                throw new NotSupportedException($"Unsupported synthetic pass '{pass.DisplayName}'.");
            var vs = synthetic.VertexVariants[0];
            var psDeclared = new HashSet<string>(synthetic.PixelVariants.SelectMany(v => v.Keywords), StringComparer.Ordinal);
            var psExpected = new HashSet<string>(enabledKeywords.Where(psDeclared.Contains), StringComparer.Ordinal);
            var ps = synthetic.PixelVariants.FirstOrDefault(p => p.Keywords.Length == psExpected.Count && p.Keywords.All(psExpected.Contains));
            if (ps.Stage == null) ps = synthetic.PixelVariants[0];
            var combined = vs.Keywords.Concat(ps.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, combined, synthetic.State, vs.Stage, ps.Stage);
        }
    }

    private static class DeferredDxbc
    {
        private readonly record struct SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);
        private static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        public static ShaderPreviewStage BuildWorldTransformVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 8)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 0), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 1), OpCbSrc(0, 1), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 2), OpCbSrc(0, 2), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 3), OpCbSrc(0, 3), OpSrc(DxbcOperandType.Temp, 0)]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpCbSrc(0, 4)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpCbSrc(0, 5), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 2), OpCbSrc(0, 6), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 3), OpCbSrc(0, 7), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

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

        public static ShaderPreviewStage BuildGBufferPsStage(
            NumericsVector4 gb0,
            NumericsVector4 gb1,
            NumericsVector4 gb2,
            NumericsVector4 gb3,
            bool embedOctPack4095Constant,
            bool declareBakedGiSh)
        {
            var body = new List<uint>();
            if (declareBakedGiSh)
            {
                EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            }
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 2, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 3, 0xF)]);
            if (embedOctPack4095Constant)
            {
                EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
                // Benign pack-scale op embedding Unity's PackFloat2To888 4095.5f literal in SHEX so stripped-keyword detection exercises real instruction stream.
                EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpImm1(FloatBits(4095.5f)), OpImm1(FloatBits(0f))]);
            }

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(gb0.X), FloatBits(gb0.Y), FloatBits(gb0.Z), FloatBits(gb0.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(FloatBits(gb1.X), FloatBits(gb1.Y), FloatBits(gb1.Z), FloatBits(gb1.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(FloatBits(gb2.X), FloatBits(gb2.Y), FloatBits(gb2.Z), FloatBits(gb2.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 0xF), OpImm4(FloatBits(gb3.X), FloatBits(gb3.Y), FloatBits(gb3.Z), FloatBits(gb3.W))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                    new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF),
                    new("SV_Target", 2, DxbcSystemValue.Target, DxbcComponentType.Float32, 2, 0xF),
                    new("SV_Target", 3, DxbcSystemValue.Target, DxbcComponentType.Float32, 3, 0xF)
                ],
                body);

            ShaderPreviewBuffer[] buffers = declareBakedGiSh
                ? [new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 16, [new("unity_SHAr", 0, 1, 4, false, 1, 0)])]
                : [];
            return new ShaderPreviewStage(bytecode, buffers, []);
        }

        public static byte[] BuildSolidColorPs(NumericsVector4 color)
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
