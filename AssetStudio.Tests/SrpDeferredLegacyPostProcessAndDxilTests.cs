#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class SrpDeferredLegacyPostProcessAndDxilTests
{
    // =========================================================================
    // 1. URP Deferred Routing & 4-MRT Composition
    // =========================================================================

    [Fact]
    public void UrpDeferredCoordinator_DeferredOnlyMaterial_NeverSilentlyFallsBackToForward()
    {
        var passes = new[]
        {
            new UrpPassDescriptor("GBuffer", "UniversalGBuffer"),
            new UrpPassDescriptor("ShadowCaster", "ShadowCaster"),
            new UrpPassDescriptor("DepthOnly", "DepthOnly"),
            new UrpPassDescriptor("DepthNormals", "DepthNormalsOnly")
        };

        var classification = UrpDeferredPipelineCoordinator.ClassifyPasses(passes);
        Assert.True(classification.IsDeferredOnly);
        Assert.Single(classification.GBufferPassIndices);
        Assert.Single(classification.ShadowCasterPassIndices);
        Assert.Single(classification.DepthOnlyPassIndices);
        Assert.Single(classification.DepthNormalsOnlyPassIndices);

        // When deferred resolve is available, route to DeferredGBuffer even if renderer mode is Forward.
        var okDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "DeferredOnlyMat", "Custom/DeferredOnly", passes, isTransparent: false,
            UrpRenderingPathMode.Deferred, deferredResolveAvailable: true);
        Assert.Equal(UrpDeferredRouteKind.DeferredGBuffer, okDecision.Route);
        Assert.Equal(0, okDecision.PrimaryPassIndex);
        Assert.Null(okDecision.Diagnostic);

        // When deferred resolve is unavailable, emit structured UrpDeferredPassRequired instead of Forward!
        var diagDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "DeferredOnlyMat", "Custom/DeferredOnly", passes, isTransparent: false,
            UrpRenderingPathMode.Forward, deferredResolveAvailable: false);
        Assert.Equal(UrpDeferredRouteKind.DeferredPassRequiredDiagnostic, diagDecision.Route);
        Assert.NotNull(diagDecision.Diagnostic);
        Assert.Equal(UrpDeferredPipelineCoordinator.DiagnosticDeferredPassRequired, diagDecision.Diagnostic!.Code);
        Assert.Equal("DeferredOnlyMat", diagDecision.Diagnostic.MaterialName);
    }

    [Fact]
    public void UrpDeferredCoordinator_MixedDeferredPlusFramePlan_OrdersGBufferForwardOnlyAndTransparent()
    {
        var deferredPlus = UrpDeferredPipelineCoordinator.NormalizeRenderingMode(3);
        Assert.Equal(UrpRenderingPathMode.DeferredPlus, deferredPlus);
        Assert.True(UrpRenderPipelineProvider.IsDeferredRenderingMode(new Scene3DUrpRendererSettings(RenderingMode: 1)));
        Assert.True(UrpRenderPipelineProvider.IsDeferredRenderingMode(new Scene3DUrpRendererSettings(RenderingMode: 3)));
        Assert.True(UrpRenderPipelineProvider.IsDeferredPlusRenderingMode(new Scene3DUrpRendererSettings(RenderingMode: 3)));
        Assert.False(UrpRenderPipelineProvider.IsDeferredRenderingMode(new Scene3DUrpRendererSettings(RenderingMode: 2)));

        var materials = new[]
        {
            new UrpDeferredMaterialInput("TransparentGlass", "URP/Lit", [new("Forward", "UniversalForward")], IsTransparent: true, RenderQueue: 3000),
            new UrpDeferredMaterialInput("ComplexHair", "URP/ComplexLit", [new("ForwardOnly", "UniversalForwardOnly"), new("GBuffer", "UniversalGBuffer")], IsTransparent: false, RenderQueue: 2000),
            new UrpDeferredMaterialInput("OpaqueStone", "URP/Lit", [new("Forward", "UniversalForward"), new("GBuffer", "UniversalGBuffer")], IsTransparent: false, RenderQueue: 2000),
            new UrpDeferredMaterialInput("OpaqueMetal", "URP/Lit", [new("GBuffer", "UniversalGBuffer")], IsTransparent: false, RenderQueue: 2450)
        };

        var plan = UrpDeferredPipelineCoordinator.BuildFramePlan(materials, deferredPlus, deferredResolveAvailable: true);
        Assert.True(plan.RequiresDeferredResolve);
        Assert.Equal(2, plan.GBufferEntries.Count);
        Assert.Equal("OpaqueStone", plan.GBufferEntries[0].MaterialName);
        Assert.Equal("OpaqueMetal", plan.GBufferEntries[1].MaterialName);
        Assert.Single(plan.PostDeferredForwardOnlyEntries);
        Assert.Equal("ComplexHair", plan.PostDeferredForwardOnlyEntries[0].MaterialName);
        Assert.Single(plan.ForwardEntries);
        Assert.Equal("TransparentGlass", plan.ForwardEntries[0].MaterialName);
        Assert.Empty(plan.Diagnostics);

        var disabledPlan = UrpDeferredPipelineCoordinator.BuildFramePlan(materials, deferredPlus, deferredResolveAvailable: false);
        Assert.False(disabledPlan.RequiresDeferredResolve);
        Assert.Single(disabledPlan.Diagnostics);
        Assert.Equal("OpaqueMetal", disabledPlan.Diagnostics[0].MaterialName);
        Assert.Equal(UrpDeferredPipelineCoordinator.DiagnosticDeferredPassRequired, disabledPlan.Diagnostics[0].Code);
    }

    [Theory]
    [InlineData(UrpDeferredLighting.NormalEncodingRawSigned, 1e-4f)]
    [InlineData(UrpDeferredLighting.NormalEncodingOctahedral888, 2e-2f)]
    [InlineData(UrpDeferredLighting.NormalEncodingUnorm01, 1e-4f)]
    public void UrpDeferredLighting_PackUnpackAndCpuResolve_MatchesMetallicSpecularFlagsAndFog(int normalMode, float normalTol)
    {
        var normal = Vector3.Normalize(new Vector3(0.35f, 0.82f, -0.45f));
        var metallicSurface = new UrpGBufferSurface(
            Albedo: new Vector3(0.8f, 0.4f, 0.2f),
            MaterialFlags: UrpDeferredLighting.MaterialFlagReceiveShadowsOff,
            Metallic: 0.75f,
            SpecularColor: Vector3.Zero,
            Occlusion: 0.9f,
            Normal: normal,
            Smoothness: 0.65f,
            BakedGiOrEmission: new Vector3(0.05f, 0.02f, 0.01f),
            IsSpecularSetup: false);

        var targets = UrpDeferredLighting.PackGBuffer(in metallicSurface, normalMode);
        var unpacked = UrpDeferredLighting.UnpackGBuffer(in targets, normalMode);

        Assert.InRange(Vector3.Distance(metallicSurface.Albedo, unpacked.Albedo), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(metallicSurface.Metallic - unpacked.Metallic), 0f, 1e-3f);
        Assert.InRange(Vector3.Distance(normal, unpacked.Normal), 0f, normalTol);
        Assert.Equal(metallicSurface.MaterialFlags, unpacked.MaterialFlags);
        Assert.False(unpacked.IsSpecularSetup);

        var specSurface = metallicSurface with
        {
            IsSpecularSetup = true,
            SpecularColor = new Vector3(0.2f, 0.5f, 0.9f),
            MaterialFlags = UrpDeferredLighting.MaterialFlagSpecularHighlightsOff
        };
        var specTargets = UrpDeferredLighting.PackGBuffer(in specSurface, normalMode);
        var specUnpacked = UrpDeferredLighting.UnpackGBuffer(in specTargets, normalMode);
        Assert.True(specUnpacked.IsSpecularSetup);
        Assert.InRange(Vector3.Distance(specSurface.SpecularColor, specUnpacked.SpecularColor), 0f, 1e-3f);

        // Lighting + fog verification.
        var resolve = new UrpDeferredResolveParams(
            CameraPosition: new Vector3(0f, 1.5f, -3f),
            MainLightDirection: Vector3.Normalize(new Vector3(0.4f, 0.8f, -0.3f)),
            MainLightColorLinear: new Vector3(2f, 1.8f, 1.6f),
            MainLightShadowAttenuation: 0f, // ignored because MaterialFlagReceiveShadowsOff is set
            AmbientSkyLinear: new Vector3(0.2f, 0.3f, 0.5f),
            AmbientEquatorLinear: new Vector3(0.15f, 0.15f, 0.15f),
            AmbientGroundLinear: new Vector3(0.05f, 0.05f, 0.05f),
            FallbackIblWeight: 1f,
            SsaoActive: true,
            SsaoFactor: 0.5f,
            SsaoDirectLightingStrength: 0.5f,
            NormalEncodingMode: normalMode,
            FogColorLinear: new Vector3(0.5f, 0.6f, 0.7f),
            FogParamsLinear: new Vector4(0.05f, 0.02f, -0.02f, 1.2f),
            FogMode: 0,
            ViewDistance: 25f,
            PunctualLights: [new UrpDeferredPunctualLight(new Vector3(0f, 2f, 0f), 10f, new Vector3(1.5f, 0.5f, 0.2f))]);

        var litNoFog = UrpDeferredLighting.EvaluateCpuReferencePixel(in targets, Vector3.Zero, in resolve);
        Assert.True(litNoFog.X > 0.1f && litNoFog.Y > 0.05f);

        var resolveLinearFog = resolve with { FogMode = 1 };
        var litLinearFog = UrpDeferredLighting.EvaluateCpuReferencePixel(in targets, Vector3.Zero, in resolveLinearFog);
        Assert.NotEqual(litNoFog, litLinearFog);

        var resolveExpFog = resolve with { FogMode = 2 };
        var litExpFog = UrpDeferredLighting.EvaluateCpuReferencePixel(in targets, Vector3.Zero, in resolveExpFog);
        Assert.NotEqual(litNoFog, litExpFog);

        var resolveExp2Fog = resolve with { FogMode = 3 };
        var litExp2Fog = UrpDeferredLighting.EvaluateCpuReferencePixel(in targets, Vector3.Zero, in resolveExp2Fog);
        Assert.NotEqual(litNoFog, litExp2Fog);
    }

    // =========================================================================
    // 2. Legacy Stripped Binary Decoders (LWRP, URP 7-9, HDRP 7-9, 10, 17.3/17.5)
    // =========================================================================

    [Fact]
    public void LegacyDecoders_LwrpAndUrp7To9_DecodeStrippedAndFailClosedOnMalformed()
    {
        // LWRP Layout A (4.x/5.x)
        byte[] lwrpA = BuildBytes(w =>
        {
            w.Write(4); // version
            w.Write(1); // reqDepth
            w.Write(1); // reqOpaque
            w.Write(1); // downsampling
            w.Write(1); // terrainHoles
            w.Write(1); // supportsHdr
            w.Write(0.75f); // renderScale
            w.Write(4); // msaa
            // optional shadow/light fields
            w.Write(1); // mainLightMode = PerPixel
            w.Write(1); // mainLightShadows
            w.Write(2); // addLightMode = PerPixel
            w.Write(8); // perObjectLimit
            w.Write(75f); // shadowDistance
            w.Write(2); // cascadeOption = FourCascades
            w.Write(0.25f); // cascade2Split
            w.Write(0.067f); w.Write(0.2f); w.Write(0.467f); // cascade4Split
            w.Write(1); // softShadows
        });

        Assert.True(UrpRenderPipelineProvider.TryDecodeLegacyLwrpPipeline(lwrpA, LegacySrpStrippedDecoders.LwrpPipelineAssetTypeHash, out var lwrpDataA));
        Assert.True(lwrpDataA.SupportsHdr);
        Assert.Equal(4, lwrpDataA.MsaaSampleCount);
        Assert.Equal(0.75f, lwrpDataA.RenderScale);
        Assert.Equal(75f, lwrpDataA.ShadowDistance);
        Assert.Equal(4, lwrpDataA.CascadeCount);
        Assert.True(lwrpDataA.SoftShadowsSupported);

        // LWRP Layout B (6.x)
        byte[] lwrpB = BuildBytes(w =>
        {
            w.Write(4);
            w.Write(0); // rendererType
            WritePPtr(w, 0, 42);
            w.Write(1); w.Write(0); w.Write(1);
            w.Write(1); // hdr
            w.Write(2); // msaa
            w.Write(1.25f); // renderScale
        });
        Assert.True(UrpRenderPipelineProvider.TryDecodeLegacyLwrpPipeline(lwrpB, null, out var lwrpDataB));
        Assert.Equal(2, lwrpDataB.MsaaSampleCount);
        Assert.Equal(1.25f, lwrpDataB.RenderScale);
        Assert.Single(lwrpDataB.Renderers);
        Assert.Equal(42L, lwrpDataB.Renderers[0].PathId);

        // URP 7-9 stripped pipeline
        byte[] urp = BuildBytes(w =>
        {
            w.Write(5); // version
            w.Write(1); // rendererCount
            WritePPtr(w, 0, 100);
            w.Write(0); // defaultIdx
            w.Write(1); w.Write(1); w.Write(2); w.Write(1); w.Write(1);
            w.Write(4); // msaa
            w.Write(1.0f); // renderScale
            w.Write(1); w.Write(1); w.Write(2); w.Write(4);
            w.Write(120f); // shadowDist
            w.Write(1); // 2 cascades
            w.Write(0.3f);
            w.Write(0.067f); w.Write(0.2f); w.Write(0.467f);
            w.Write(1); // softShadows
            w.Write(1); // colorGradingMode = HDR
        });
        Assert.True(UrpRenderPipelineProvider.TryDecodeLegacyUrpPipeline(urp, out var urpData));
        Assert.Equal(120f, urpData.ShadowDistance);
        Assert.Equal(2, urpData.CascadeCount);
        Assert.Equal(1, urpData.ColorGradingMode);

        // ForwardRendererData with feature map, masks, postProcessData, stencil
        byte[] fwdRenderer = BuildBytes(w =>
        {
            w.Write(2); // features
            WritePPtr(w, 0, 201);
            WritePPtr(w, 0, 202);
            w.Write(2); // featureMap
            w.Write(10L); w.Write(20L);
            w.Write(0x00FF00FFu); // opaqueMask
            w.Write(0x0000000Fu); // transparentMask
            WritePPtr(w, 0, 300); // postProcessData
            w.Write(1); // stencilOverride
            w.Write(7); // stencilRef
            w.Write(1); // renderingMode = Deferred
        });
        Assert.True(UrpRenderPipelineProvider.TryDecodeLegacyForwardRenderer(fwdRenderer, out var fwdData));
        Assert.Equal(2, fwdData.RendererFeatures.Count);
        Assert.Equal(0x00FF00FFu, fwdData.OpaqueLayerMask);
        Assert.Equal(300L, fwdData.PostProcessData.PathId);
        Assert.True(fwdData.StencilOverride);
        Assert.Equal(7, fwdData.StencilReference);
        Assert.Equal(1, fwdData.RenderingMode);

        // Legacy PostProcessVolume
        byte[] ppVol = BuildBytes(w =>
        {
            WritePPtr(w, 0, 500);
            w.Write(1); // isGlobal
            w.Write(2.5f); // blendDistance
            w.Write(0.8f); // weight
            w.Write(3f); // priority
        });
        Assert.True(UrpRenderPipelineProvider.TryDecodeLegacyPostProcessVolume(ppVol, out var ppVolData));
        Assert.True(ppVolData.IsGlobal);
        Assert.Equal(500L, ppVolData.SharedProfile.PathId);
        Assert.Equal(0.8f, ppVolData.Weight);

        // Malformed boolean (0x02) must fail closed
        byte[] bad = (byte[])lwrpA.Clone();
        bad[4] = 2;
        Assert.False(UrpRenderPipelineProvider.TryDecodeLegacyLwrpPipeline(bad, LegacySrpStrippedDecoders.LwrpPipelineAssetTypeHash, out _));
        Assert.False(UrpRenderPipelineProvider.TryDecodeLegacyLwrpPipeline(lwrpA.AsSpan(0, 12), null, out _));
    }

    [Fact]
    public void LegacyDecoders_Hdrp7_9_10_17_3_And_17_5_AndVolumeComponents_DecodeAccurately()
    {
        ulong frameD1 = (1UL << 30) | (1UL << 12) | (1UL << 40) | (1UL << 50); // LightLayers, Decals, SSR, SSAO
        ulong frameD2 = 1UL << (96 - 64); // DecalLayers

        // HDRP 7 (96-bit FrameSettings)
        byte[] hdrp7 = BuildBytes(w =>
        {
            w.Write(6);
            w.Write(new byte[3 * 172]);
            WritePPtr(w, 0, 0); WritePPtr(w, 0, 0); WritePPtr(w, 0, 77);
            w.Write(frameD1);
            w.Write(0u);
            w.Write(new byte[32 + 2 * 44 + 8 * 4]);
            for (int i = 0; i < 8; i++) WriteAlignedString(w, $"L{i}");
            WriteHdrpCoreSettings(w, hasSssScalable: false, decals: true, decalLayers: false, perChannel: false, drawDist: 600, ssao: true, ssr: true);
        });
        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(hdrp7, [2019, 3, 15], out var s7, out var fs7));
        Assert.Equal(7, s7.Generation);
        Assert.True(s7.SupportDecals);
        Assert.Equal(3, s7.ToFrameSettings().DecalBufferCount);
        Assert.Equal(600f, s7.DecalDrawDistance);
        Assert.True(fs7!.Value.BitWidth == 96 && fs7.Value.LightLayers && fs7.Value.Ssao && fs7.Value.Ssr);

        // HDRP 9 (128-bit FrameSettings + lensAttenuation)
        byte[] hdrp9 = BuildBytes(w =>
        {
            w.Write(8);
            w.Write(new byte[3 * 172]);
            WritePPtr(w, 0, 0); WritePPtr(w, 0, 0); WritePPtr(w, 0, 99);
            w.Write(1); // ImperfectLens
            WritePPtr(w, 0, 0);
            w.Write(frameD1);
            w.Write(frameD2);
            w.Write(new byte[44 + 2 * 60]);
            WriteHdrpCoreSettings(w, hasSssScalable: true, decals: true, decalLayers: true, perChannel: true, drawDist: 750, ssao: true, ssr: false);
        });
        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(hdrp9, [2019, 4, 20], out var s9, out var fs9));
        Assert.Equal(9, s9.Generation);
        Assert.Equal(4, s9.ToFrameSettings().DecalBufferCount);
        Assert.Equal(1, s9.LensAttenuationMode);
        Assert.True(fs9!.Value.DecalLayers);

        // HDRP 10 (2020.3)
        byte[] hdrp10 = BuildBytes(w =>
        {
            w.Write(new byte[56]);
            w.Write(frameD1);
            w.Write(frameD2);
            w.Write(new byte[44 + 60 + 60]);
            WriteHdrpCoreSettings(w, hasSssScalable: true, decals: true, decalLayers: false, perChannel: true, drawDist: 850, ssao: true, ssr: true);
        });
        Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(hdrp10, [2020, 3, 48], out var s10, out var fs10));
        Assert.Equal(10, s10.Generation);
        Assert.Equal(850f, s10.DecalDrawDistance);
        Assert.NotNull(fs10);

        // HDRP 17.3 & 17.5 (6000.3 & 6000.5)
        foreach (bool is175 in new[] { false, true })
        {
            byte[] hdrp17 = BuildHdrp17Body(is175);
            int[] ver = is175 ? [6000, 5, 1] : [6000, 3, 18];
            Assert.True(HdrpRenderPipelineProvider.TryDecodeStrippedCapabilities(hdrp17, ver, out var s17, out _));
            Assert.Equal(17, s17.Generation);
            Assert.Equal(is175 ? 5 : 3, s17.MinorGeneration);
            Assert.Equal(900f, s17.DecalDrawDistance);
            Assert.Equal(4096, s17.DirectionalShadowRes3);
            Assert.Equal(4, s17.ToFrameSettings().DecalBufferCount);
        }

        // Detailed generation helper
        Assert.Equal((17, 5), HdrpRenderPipelineProvider.DetectDetailedGenerationFromUnityVersion([6000, 5, 0]));
        Assert.Equal((17, 3), HdrpRenderPipelineProvider.DetectDetailedGenerationFromUnityVersion([6000, 3, 0]));
        Assert.Equal((18, 0), HdrpRenderPipelineProvider.DetectDetailedGenerationFromUnityVersion([7000, 0, 0]));

        // HDRP 17 global frame settings
        byte[] glob = BuildBytes(w =>
        {
            w.Write(1L);
            WriteAlignedString(w, "RenderingPathFrameSettings");
            WriteAlignedString(w, "UnityEngine.Rendering.HighDefinition");
            WriteAlignedString(w, "Unity.RenderPipelines.HighDefinition.Runtime");
            w.Write(1);
            w.Write(frameD1);
            w.Write(frameD2);
        });
        Assert.True(LegacySrpStrippedDecoders.TryDecodeHdrp17GlobalFrameSettings(glob, out ulong gd1, out ulong gd2));
        Assert.Equal(frameD1, gd1);
        Assert.Equal(frameD2, gd2);

        // Volume components (VisualEnvironment, HDRISky, Exposure, VolumetricFog, Bloom)
        byte[] expBytes = BuildBytes(w =>
        {
            w.Write(1); // active
            WriteAlignedString(w, "Exposure");
            w.Write(1); w.Write(2); // mode = 2
            w.Write(1); w.Write(11.5f); // fixedExposure
            w.Write(1); w.Write(-0.5f); // compensation
        });
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("Exposure", expBytes, hasDisplayName: true, out var exp));
        Assert.True(exp.Active);
        Assert.Equal(2, exp.IntParams["mode"]);
        Assert.Equal(11.5f, exp.FloatParams["fixedExposure"]);
        Assert.Equal(-0.5f, exp.FloatParams["compensation"]);

        byte[] skyBytes = BuildBytes(w =>
        {
            w.Write(1);
            w.Write(1); WritePPtr(w, 0, 1234);
            w.Write(1); w.Write(90f);
            w.Write(1); w.Write(1.25f);
        });
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("HDRISky", skyBytes, hasDisplayName: false, out var sky));
        Assert.Equal(1234L, sky.AssetPtrParams["hdriSky"].PathId);
        Assert.Equal(90f, sky.FloatParams["rotation"]);
    }

    // =========================================================================
    // 3. Extended Volume Post-Processing & Custom Passes
    // =========================================================================

    [Fact]
    public void ExtendedPostProcess_BlendingOrderPackingAndCpuEvaluation_WorksForAllSixPasses()
    {
        var globalVol = new SrpExtendedPostProcessVolume(
            "Global", IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0, Colliders: [],
            DepthOfField: new(AdvancedDofMode.Gaussian, NearFocusStart: 0f, NearFocusEnd: 2f, FarFocusStart: 10f, FarFocusEnd: 20f, MaxRadius: 2f, BladeCount: 6, HighQualitySampling: true),
            MotionBlur: new(Intensity: 0.4f, Clamp: 0.08f, Quality: 1, MinimumVelocity: 1f, MaximumVelocity: 100f, ShutterAngle: 180f),
            ChromaticAberration: new(Intensity: 0.2f, SpectralLut: new Scene3DAssetRef("shared.assets", 77), MaxSamples: 12),
            FilmGrain: new(AdvancedFilmGrainType.Medium3, Intensity: 0.3f, Response: 0.7f, CustomTexture: new Scene3DAssetRef("shared.assets", 88)),
            LensDistortion: new(Intensity: -0.25f, XMultiplier: 1f, YMultiplier: 0.9f, Center: new Vector2(0.5f, 0.5f), Scale: 1.05f),
            ColorGrading: new(
                SplitToning: new(Shadows: new Vector3(0.3f, 0.4f, 0.7f), Highlights: new Vector3(0.8f, 0.6f, 0.4f), Balance: 20f),
                ShadowsMidtonesHighlights: new(Shadows: new Vector4(0.9f, 0.95f, 1.05f, 0f), Midtones: new Vector4(1f, 1f, 1f, 0f), Highlights: new Vector4(1.1f, 1.0f, 0.9f, 0f)),
                LiftGammaGain: new(Lift: new Vector4(1.02f, 1.0f, 0.98f, 0f), Gamma: new Vector4(1.0f, 1.05f, 1.0f, 0f), Gain: new Vector4(1.1f, 1.1f, 1.1f, 0f))));

        var localVol = new SrpExtendedPostProcessVolume(
            "Local", IsGlobal: false, Priority: 5f, Weight: 1f, BlendDistance: 4f, Layer: 0,
            Colliders: [new Scene3DVolumeCollider(new Vector3(10f, 0f, 0f), Quaternion.Identity, Vector3.One, 0f)],
            ChromaticAberration: new(Intensity: 0.8f));

        // Anchor at distance 2 from box edge (x=11 -> x=13) => blend factor 0.75 => CA = lerp(0.2, 0.8, 0.75) = 0.65
        var (state, hdrpOrder) = HdrpVolumeSettings.EvaluateExtendedPostProcessWithOrder([globalVol, localVol], new Vector3(13f, 0f, 0f), null, 6000, 3);
        Assert.Equal(0.65f, state.ChromaticAberration.Intensity, 5);
        Assert.Equal(6, state.DepthOfField.BladeCount);
        Assert.True(state.DepthOfField.HighQualitySampling);
        Assert.Equal(77L, state.ChromaticAberration.SpectralLut.PathId);
        Assert.Equal(88L, state.FilmGrain.CustomTexture.PathId);

        // Exact version-aware pass order
        Assert.Equal(
            [
                SrpPostProcessPassId.DepthOfField,
                SrpPostProcessPassId.MotionBlur,
                SrpPostProcessPassId.LensDistortion,
                SrpPostProcessPassId.ChromaticAberration,
                SrpPostProcessPassId.ColorGrading,
                SrpPostProcessPassId.FilmGrain
            ],
            hdrpOrder);

        var urp12Order = ScenePostProcessingPreview.GetSrpPostProcessPassOrder(RenderPipelineKind.Urp, 2021, 3, in state);
        // URP 12 UberPost samples each color channel with DistortUV, including the displaced green and blue UVs.
        Assert.Equal(
            [
                SrpPostProcessPassId.DepthOfField,
                SrpPostProcessPassId.MotionBlur,
                SrpPostProcessPassId.LensDistortion,
                SrpPostProcessPassId.ChromaticAberration,
                SrpPostProcessPassId.ColorGrading,
                SrpPostProcessPassId.FilmGrain
            ],
            urp12Order);

        // Uniform packing
        var packed = ScenePostProcessingPreview.PackSrpExtendedPostProcessUniforms(in state, 1280, 720, seed: 3f);
        Assert.Equal(180f / 360f, packed.MotionBlurCb.Params0.W, 4);
        Assert.True(packed.NamedVectors.ContainsKey("_SplitShadows"));
        Assert.True(packed.NamedVectors.ContainsKey("_ShaHiLimits"));
        Assert.True(packed.NamedVectors.ContainsKey("_Lift"));

        // Deterministic CPU pixel evaluation (both Gaussian and Bokeh)
        const int w = 16, h = 16;
        var input = new Vector4[w * h];
        var depth = new float[w * h];
        var vel = new Vector2[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * w + x;
                input[idx] = new Vector4(x / (float)w, y / (float)h, 0.5f, 1f);
                depth[idx] = x < w / 2 ? 15f : 5f;
                vel[idx] = new Vector2(0.05f, 0.01f);
            }
        }

        var outA = new Vector4[w * h];
        var outB = new Vector4[w * h];
        ScenePostProcessingPreview.EvaluateSrpExtendedPostProcessCpu(input, outA, w, h, RenderPipelineKind.Hdrp, 6000, 3, in state, depth, vel, grainSeed: 42u);
        ScenePostProcessingPreview.EvaluateSrpExtendedPostProcessCpu(input, outB, w, h, RenderPipelineKind.Hdrp, 6000, 3, in state, depth, vel, grainSeed: 42u);
        Assert.Equal(outA, outB);
        Assert.NotEqual(input[0], outA[0]);

        var bokehState = state with { DepthOfField = state.DepthOfField with { Mode = AdvancedDofMode.Bokeh, FocusDistance = 5f, FocalLength = 85f, Aperture = 1.8f } };
        var outBokeh = new Vector4[w * h];
        ScenePostProcessingPreview.EvaluateSrpExtendedPostProcessCpu(input, outBokeh, w, h, RenderPipelineKind.Hdrp, 6000, 3, in bokehState, depth, vel, grainSeed: 42u);
        Assert.NotEqual(input[0], outBokeh[0]);
    }

    [Fact]
    public void CustomPassReader_UrpAndHdrp_SortsDeterministicallyAndReportsMissingRuntimeInputs()
    {
        var urpFieldsA = new Dictionary<string, object>
        {
            ["m_Name"] = "OutlineFeature",
            ["m_Active"] = true,
            ["settings"] = new Dictionary<string, object>
            {
                ["Event"] = (int)UrpRenderPassEvent.AfterRenderingTransparents,
                ["clearFlags"] = (int)SrpCustomPassClearFlags.Stencil,
                ["filterSettings"] = new Dictionary<string, object>
                {
                    ["LayerMask"] = 0x10u,
                    ["renderingLayerMask"] = 0x2u
                },
                ["overrideMaterial"] = new Dictionary<string, object> { ["m_FileID"] = 0, ["m_PathID"] = 900L },
                ["requiredInputs"] = new List<object> { "_CameraNormalsTexture", "_CustomCSharpRTHandle", "_SerializedLut" }
            }
        };

        var urpFieldsB = new Dictionary<string, object>
        {
            ["m_Name"] = "PrepassFeature",
            ["m_Active"] = true,
            ["settings"] = new Dictionary<string, object>
            {
                ["Event"] = (int)UrpRenderPassEvent.BeforeRenderingOpaques
            }
        };

        var available = new HashSet<string>(StringComparer.Ordinal) { "_SerializedLut" };
        var passA = SrpCustomPassReader.ReadUrpRendererFeature("RenderObjects", urpFieldsA, 0, available);
        var passB = SrpCustomPassReader.ReadUrpRendererFeature("Prepass", urpFieldsB, 1, available);

        var sortedUrp = SrpCustomPassReader.SortDeterministic([passA, passB]);
        Assert.Equal("PrepassFeature", sortedUrp[0].Name);
        Assert.Equal("OutlineFeature", sortedUrp[1].Name);
        Assert.Equal(900L, passA.OverrideMaterial.PathId);
        Assert.Equal(0x10u, passA.LayerMask);
        Assert.Equal(2, passA.MissingInputDiagnostics.Count);
        Assert.Contains(passA.MissingInputDiagnostics, d => d.InputName == "_CameraNormalsTexture" && d.InputKind == "CameraRuntimeBuffer");
        Assert.Contains(passA.MissingInputDiagnostics, d => d.InputName == "_CustomCSharpRTHandle" && d.InputKind == "CustomRuntimeInput");

        var hdrpVol = new Dictionary<string, object>
        {
            ["m_Enabled"] = true,
            ["injectionPoint"] = (int)HdrpCustomPassInjectionPoint.AfterOpaqueDepthAndNormal,
            ["customPasses"] = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["name"] = "CustomFogPass",
                    ["typeName"] = "FullScreenCustomPass",
                    ["enabled"] = true,
                    ["targetColorBuffer"] = 1,
                    ["targetDepthBuffer"] = 0,
                    ["clearFlags"] = (int)(SrpCustomPassClearFlags.Color | SrpCustomPassClearFlags.Depth),
                    ["fullscreenPassMaterial"] = new Dictionary<string, object> { ["m_FileID"] = 0, ["m_PathID"] = 701L },
                    ["globalTextureInputs"] = new List<object> { "_MyRuntimeBuffer" }
                }
            }
        };

        var hdrpPasses = SrpCustomPassReader.ReadHdrpCustomPassVolume(hdrpVol, 0);
        Assert.Single(hdrpPasses);
        Assert.Equal("AfterOpaqueDepthAndNormal", hdrpPasses[0].InjectionPointName);
        Assert.Equal("Custom", hdrpPasses[0].TargetBinding.ColorTarget);
        Assert.Equal(701L, hdrpPasses[0].OverrideMaterial.PathId);
        Assert.Single(hdrpPasses[0].MissingInputDiagnostics);
    }

    // =========================================================================
    // 4. Unity 7000 DXIL / SM 6.x Extensions & macOS Backend Diagnostics
    // =========================================================================

    [Fact]
    public void Dxil_SubgroupIntrinsics_TranslateToValidSpirV13WithRequiredCapabilities()
    {
        var program = BuildSyntheticSubgroupComputeProgram();
        byte[] spirv = DxilToSpirVTranslator.Translate(program, VulkanShaderTargetProfile.DefaultVulkan11);
        var summary = DxilToSpirVTranslator.ValidateSpirVWords(spirv);

        Assert.Equal(0x00010300u, summary.Version);
        Assert.True(summary.Bound > 1);
        Assert.True(summary.InstructionCount > 10);
        Assert.Contains(61u, summary.Capabilities); // GroupNonUniform
        Assert.Contains(62u, summary.Capabilities); // GroupNonUniformVote
        Assert.Contains(63u, summary.Capabilities); // GroupNonUniformArithmetic
        Assert.Contains(64u, summary.Capabilities); // GroupNonUniformBallot
        Assert.Contains(65u, summary.Capabilities); // GroupNonUniformShuffle

        // SPIR-V 1.0 target profile must fail closed.
        var vk10 = VulkanShaderTargetProfile.DefaultVulkan11 with { MaxSpirVVersion = 0x00010000u };
        Assert.Throws<NotSupportedException>(() => DxilToSpirVTranslator.Translate(program, vk10));
    }

    [Fact]
    public void Dxil_DynamicDescriptorHeapAndUnity7000Stages_ReflectAndFailClosed()
    {
        // Dynamic descriptor heap (SM 6.6 CreateHandleFromHeap = 218)
        var heapProgram = BuildSyntheticDynamicHeapProgram();
        var accesses = new List<DxilDynamicHeapAccess>();
        bool usesSg = false, uses16 = false, usesHeap = false;
        DxilProgramParser.ScanModuleCapabilities(heapProgram.Module, accesses, ref usesSg, ref uses16, ref usesHeap);
        Assert.True(usesHeap);
        Assert.Single(accesses);
        Assert.False(accesses[0].IsSamplerHeap);
        Assert.Equal(3, accesses[0].ConstantIndex);
        Assert.True(uses16);

        var ex = Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(heapProgram, VulkanShaderTargetProfile.DefaultVulkan11));
        Assert.Contains("CreateHandleFromHeap", ex.Message, StringComparison.Ordinal);
        Assert.Contains("UsesDynamicDescriptorHeaps", ex.Message, StringComparison.Ordinal);

        // Unity 7000 stage diagnostics (Mesh, Amplification, Library, RayGeneration)
        foreach (var kind in new[] { DxilShaderKind.Mesh, DxilShaderKind.Amplification, DxilShaderKind.Library, DxilShaderKind.RayGeneration, DxilShaderKind.Node })
        {
            var header = new DxilProgramHeader(kind, 6, 8, 16, 1, 8, 16, 4);
            Assert.False(header.IsRasterSpirVSupportedStage);
            var diag = header.GetRasterSpirVDiagnostic();
            Assert.False(diag.IsSupportedByRasterSpirVEmitter);
            Assert.NotEqual("Supported", diag.Code);
        }

        // SPIR-V validator rejects truncated or bad-magic streams
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(new byte[12], out _, out _));
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(new byte[20], out _, out _));
    }

    [Fact]
    public void MacOsDiagnostics_EvaluatesMoltenVkOpenGl41AndHeadlessFallback()
    {
        var glCaps = new OpenGlContextCapabilities(
            4, 1, "Apple", "Apple M2", "4.1 Metal - 88", "CGL",
            false, false, false, false, false, false, true, false, false,
            true, true, false, true, true, 4, 16f, 0);

        var vkCaps = new VulkanContextCapabilities(
            1, 2, 0, "Apple M2", 0x106Bu, 0u, 1u, false,
            true, false, false, true, true, 16f, true,
            false, false, false, false, false, true, true, true,
            8, 4, false, true, true, false, false, false);

        // MoltenVK preferred
        var mvkReport = MacOsGraphicsBackendDiagnostics.Diagnose(
            openGlCaps: glCaps, vulkanCaps: vkCaps, isMacOsOverride: true, architectureOverride: "Arm64",
            preferMoltenVk: true, fileExistsProbe: static p => p.EndsWith("libMoltenVK.dylib", StringComparison.Ordinal));
        Assert.Equal(MacOsGraphicsBackendKind.VulkanMoltenVk, mvkReport.SelectedBackend);
        Assert.Equal(MacOsComputeFallbackMode.NativeGpuCompute, mvkReport.ComputeFallback);
        Assert.True(mvkReport.MoltenVkProfile!.Value.PortabilitySubsetRequired);
        Assert.True(mvkReport.MoltenVkProfile.Value.Depth24Mapping.RequiresFallbackFromD24);
        Assert.True(mvkReport.CanRender3DPreview);

        // OpenGL 4.1 fallback when MoltenVK is absent
        var glReport = MacOsGraphicsBackendDiagnostics.Diagnose(
            openGlCaps: glCaps, vulkanCaps: null, isMacOsOverride: true, architectureOverride: "X64",
            preferMoltenVk: true, fileExistsProbe: static _ => false);
        Assert.Equal(MacOsGraphicsBackendKind.OpenGl41Core, glReport.SelectedBackend);
        Assert.Equal("#version 410 core", glReport.OpenGlProfile.GlslVersionDirective);
        Assert.False(glReport.OpenGlProfile.SupportsComputeShaders);
        Assert.Equal(MacOsComputeFallbackMode.CpuReferenceFallback, glReport.ComputeFallback);

        // Headless fallback when neither context exists
        var headless = MacOsGraphicsBackendDiagnostics.Diagnose(
            openGlCaps: null, vulkanCaps: null, isMacOsOverride: true, architectureOverride: "Arm64",
            fileExistsProbe: static _ => false);
        Assert.Equal(MacOsGraphicsBackendKind.HeadlessInspectionFallback, headless.SelectedBackend);
        Assert.False(headless.CanRender3DPreview);
        Assert.True(headless.CanInspectAndExportAssets);
    }

    // =========================================================================
    // 5. Real Benchmarks -> scratch/benchmarks/srp-fidelity/benchmarks.json
    // =========================================================================

    [Fact]
    public void Benchmarks_RecordSrpFidelityMetricsToScratchJson()
    {
        // 1. URP Deferred 4-MRT resolve throughput (128x128 = 16,384 pixels x 10 iterations)
        const int deferredCount = 128 * 128;
        var gbuffers = new UrpGBufferTargets[deferredCount];
        var positions = new Vector3[deferredCount];
        var deferredOut = new Vector4[deferredCount];
        var surf = new UrpGBufferSurface(
            new Vector3(0.7f, 0.5f, 0.3f), 0, 0.5f, Vector3.Zero, 1f,
            Vector3.Normalize(new Vector3(0.2f, 0.9f, -0.3f)), 0.7f, Vector3.Zero);
        var packedGb = UrpDeferredLighting.PackGBuffer(in surf, UrpDeferredLighting.NormalEncodingOctahedral888);
        Array.Fill(gbuffers, packedGb);
        var resolve = new UrpDeferredResolveParams(
            new Vector3(0f, 1f, -3f), Vector3.Normalize(new Vector3(0.3f, 0.8f, -0.4f)),
            new Vector3(2f, 2f, 2f), NormalEncodingMode: UrpDeferredLighting.NormalEncodingOctahedral888, FogMode: 3,
            FogParamsLinear: new Vector4(0.02f, 0.01f, 0f, 1f), ViewDistance: 15f);

        UrpDeferredLighting.EvaluateCpuReferenceBuffer(gbuffers, positions, deferredOut, in resolve);
        var sw = Stopwatch.StartNew();
        const int deferredIters = 10;
        for (int i = 0; i < deferredIters; i++)
        {
            UrpDeferredLighting.EvaluateCpuReferenceBuffer(gbuffers, positions, deferredOut, in resolve);
        }
        sw.Stop();
        double deferredMs = sw.Elapsed.TotalMilliseconds;
        double deferredPixelsPerSec = (deferredCount * deferredIters) / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);

        // 2. Legacy stripped decoder throughput (20,000 decodes)
        byte[] hdrp17 = BuildHdrp17Body(is17Point5: true);
        int[] ver175 = [6000, 5, 0];
        LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(hdrp17, ver175, out _, out _);
        sw.Restart();
        const int decodeIters = 20000;
        for (int i = 0; i < decodeIters; i++)
        {
            LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(hdrp17, ver175, out _, out _);
        }
        sw.Stop();
        double decodeMs = sw.Elapsed.TotalMilliseconds;
        double decodesPerSec = decodeIters / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);

        // 3. Extended 6-pass post-FX evaluation latency & heap delta (64x64)
        const int pw = 64, ph = 64;
        var pIn = new Vector4[pw * ph];
        var pOut = new Vector4[pw * ph];
        var pDepth = new float[pw * ph];
        var pVel = new Vector2[pw * ph];
        Array.Fill(pIn, new Vector4(0.5f, 0.4f, 0.3f, 1f));
        Array.Fill(pDepth, 15f);
        Array.Fill(pVel, new Vector2(0.02f, 0.01f));
        var fxState = new EvaluatedSrpExtendedPostProcess(
            new(AdvancedDofMode.Gaussian, 0f, 2f, 10f, 20f, 2f, 10f, 50f, 5.6f, 5, false),
            new(0.5f, 0.05f, 1, 1f, 100f, 180f),
            new(0.4f, Scene3DAssetRef.Empty, 8),
            new(AdvancedFilmGrainType.Thin1, 0.25f, 0.8f, Scene3DAssetRef.Empty),
            new(-0.2f, 1f, 1f, new Vector2(0.5f, 0.5f), 1f),
            new(
                new(new Vector3(0.4f, 0.45f, 0.6f), new Vector3(0.6f, 0.55f, 0.4f), 10f),
                Scene3DUrpShadowsMidtonesHighlightsState.Default,
                Scene3DUrpLiftGammaGainState.Default));

        SrpExtendedPostProcessEvaluator.EvaluateCpuReferenceBuffer(pIn, pOut, pw, ph, RenderPipelineKind.Hdrp, 6000, 5, in fxState, pDepth, pVel, 1u);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        const int fxIters = 20;
        for (int i = 0; i < fxIters; i++)
        {
            SrpExtendedPostProcessEvaluator.EvaluateCpuReferenceBuffer(pIn, pOut, pw, ph, RenderPipelineKind.Hdrp, 6000, 5, in fxState, pDepth, pVel, (uint)i);
        }
        sw.Stop();
        long fxAllocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        double fxMsPerFrame = sw.Elapsed.TotalMilliseconds / fxIters;

        // 4. DXIL subgroup-op SPIR-V translation throughput (2,000 translations)
        var sgProg = BuildSyntheticSubgroupComputeProgram();
        DxilToSpirVTranslator.Translate(sgProg, VulkanShaderTargetProfile.DefaultVulkan11);
        sw.Restart();
        const int dxilIters = 2000;
        for (int i = 0; i < dxilIters; i++)
        {
            _ = DxilToSpirVTranslator.Translate(sgProg, VulkanShaderTargetProfile.DefaultVulkan11);
        }
        sw.Stop();
        double dxilMs = sw.Elapsed.TotalMilliseconds;
        double dxilPerSec = dxilIters / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);

        string? repoRoot = FindRepoRoot();
        if (repoRoot != null)
        {
            string outDir = Path.Combine(repoRoot, "scratch", "benchmarks", "srp-fidelity");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, "benchmarks.json");
            var payload = new
            {
                timestampUtc = DateTime.UtcNow.ToString("O"),
                urpDeferredResolve = new
                {
                    pixelsPerIteration = deferredCount,
                    iterations = deferredIters,
                    totalMs = Math.Round(deferredMs, 3),
                    pixelsPerSecond = Math.Round(deferredPixelsPerSec, 1)
                },
                legacyStrippedDecoder = new
                {
                    iterations = decodeIters,
                    totalMs = Math.Round(decodeMs, 3),
                    decodesPerSecond = Math.Round(decodesPerSec, 1)
                },
                extendedSixPassPostFx = new
                {
                    width = pw,
                    height = ph,
                    iterations = fxIters,
                    msPerFrame = Math.Round(fxMsPerFrame, 4),
                    allocatedBytesTotal = fxAllocDelta
                },
                dxilSubgroupSpirVTranslation = new
                {
                    iterations = dxilIters,
                    totalMs = Math.Round(dxilMs, 3),
                    translationsPerSecond = Math.Round(dxilPerSec, 1)
                }
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            Assert.True(File.Exists(outPath));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static byte[] BuildBytes(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            write(bw);
        }
        return ms.ToArray();
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter w, string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WriteEmptyScalable(BinaryWriter w)
    {
        w.Write(0);
        WriteAlignedString(w, string.Empty);
    }

    private static void WriteHdrpCoreSettings(BinaryWriter w, bool hasSssScalable, bool decals, bool decalLayers, bool perChannel, int drawDist, bool ssao, bool ssr)
    {
        w.Write(1); // shadowMask
        w.Write(ssr ? 1 : 0);
        w.Write(ssao ? 1 : 0);
        w.Write(1); // sss
        w.Write(1); // volumetrics
        w.Write(1); // lightLayers
        if (hasSssScalable) WriteEmptyScalable(w);
        w.Write(90); // colorBufferFormat
        w.Write(2); // supportedLitShaderMode
        w.Write(decals ? 1 : 0);
        w.Write(decalLayers ? 1 : 0);
        w.Write(1); // surfaceGradient
        w.Write(0); // normalBufferHP
        w.Write(drawDist);
        w.Write(perChannel ? 1 : 0);
        w.Write(4); w.Write(256); w.Write(32);
    }

    private static byte[] BuildHdrp17Body(bool is17Point5) => BuildBytes(w =>
    {
        w.Write(10);
        w.Write(new byte[3 * 172]);
        w.Write(new byte[2 * 12]);
        w.Write(new byte[3 * 64]);
        for (int i = 0; i < 4; i++) w.Write(0);
        w.Write(0); w.Write(0);
        w.Write(0);
        w.Write(0);
        if (is17Point5) w.Write(64);
        w.Write(new byte[7 * 4]);
        WriteEmptyScalable(w);
        WriteEmptyScalable(w);
        w.Write(1); w.Write(0); // volumetrics, clouds
        w.Write(1); // lightLayers
        w.Write(0); // renderingLayerMaskBuffer
        w.Write(new byte[(is17Point5 ? 23 : 22) * 4]);
        WriteEmptyScalable(w);
        WriteEmptyScalable(w);
        w.Write(1); w.Write(1); w.Write(1); w.Write(0);
        w.Write(new byte[21 * 4]);
        w.Write(new byte[26 * 4]);
        w.Write(new byte[14 * 4]);
        w.Write(4); w.Write(512); w.Write(1024); w.Write(2048); w.Write(4096); WriteAlignedString(w, "Default");
        w.Write(4); w.Write(256); w.Write(512); w.Write(1024); w.Write(2048); WriteAlignedString(w, "Default");
        WriteEmptyScalable(w);
        w.Write(new byte[6 * 4]);
        w.Write(900);
        w.Write(4096); w.Write(4096);
        WriteEmptyScalable(w);
        w.Write(1);
    });

    private static DxilProgram BuildSyntheticSubgroupComputeProgram()
    {
        var mod = new LlvmModule();
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });                    // 0
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });   // 1
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });  // 2
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Float });                   // 3
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Function, ReturnTypeId = 0 }); // 4

        var fn = new LlvmFunction { Id = 0, TypeId = 4, FunctionTypeId = 4, Name = "CSMain", IsDeclaration = false };
        int AddVal(LlvmValue v) { v.Id = fn.LocalValues.Count; fn.LocalValues.Add(v); return v.Id; }

        int fFirst = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveIsFirstLane" });
        int fLaneIdx = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveGetLaneIndex" });
        int fLaneCnt = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveGetLaneCount" });
        int fAny = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveActiveAnyTrue" });
        int fAll = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveActiveAllTrue" });
        int fReadAt = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveReadLaneAt" });
        int fReadFirst = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveReadLaneFirst" });
        int fActiveOp = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveActiveOp" });
        int fActiveBit = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.waveActiveBit" });
        int fPrefixOp = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.wavePrefixOp" });

        int c0 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 0 });
        int c1 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 1 });
        int c2 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 2 });
        int c110 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 110 });
        int c111 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 111 });
        int c112 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 112 });
        int c113 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 113 });
        int c114 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 114 });
        int c117 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 117 });
        int c118 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 118 });
        int c119 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 119 });
        int c120 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 120 });
        int c121 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 2, SignedValue = 121 });

        var bb = new LlvmBasicBlock { Index = 0, Name = "entry" };
        int EmitCall(int callee, int retTy, params int[] ops)
        {
            var inst = new LlvmInstruction { Kind = LlvmValueKind.Instruction, InstKind = LlvmInstKind.Call, TypeId = retTy, CalleeValueId = callee, OperandValueIds = ops };
            int id = AddVal(inst);
            bb.Instructions.Add(inst);
            return id;
        }

        int isFirst = EmitCall(fFirst, 1, c110);
        int lane = EmitCall(fLaneIdx, 2, c111);
        _ = EmitCall(fLaneCnt, 2, c112);
        _ = EmitCall(fAny, 1, c113, isFirst);
        _ = EmitCall(fAll, 1, c114, isFirst);
        _ = EmitCall(fReadAt, 2, c117, lane, c0);
        _ = EmitCall(fReadFirst, 2, c118, lane);
        _ = EmitCall(fActiveOp, 2, c119, lane, c0, c1); // Sum unsigned
        _ = EmitCall(fActiveOp, 2, c119, lane, c2, c0); // Min signed
        _ = EmitCall(fActiveBit, 2, c120, lane, c0);    // And
        _ = EmitCall(fPrefixOp, 2, c121, lane, c0, c1); // Prefix sum
        var ret = new LlvmInstruction { Kind = LlvmValueKind.Instruction, InstKind = LlvmInstKind.Ret, TypeId = 0 };
        AddVal(ret);
        bb.Instructions.Add(ret);

        fn.BasicBlocks.Add(bb);
        mod.Functions.Add(fn);

        var header = new DxilProgramHeader(DxilShaderKind.Compute, 6, 0, 16, 1, 0, 16, 4);
        var container = new DxilContainer(header, [], [], [], [], null, null, null, DxilShaderFeatureFlags.SubgroupOps, null);
        var refl = new DxilReflectionInfo(
            DxilShaderKind.Compute, DxbcShaderStage.Compute, 6, 0, 1, 0, "CSMain", 64, 1, 1,
            DxilShaderFeatureFlags.SubgroupOps, [], [], [], [], [], [], [])
        {
            UsesSubgroupOps = true
        };
        return new DxilProgram(container, mod, fn, refl);
    }

    private static DxilProgram BuildSyntheticDynamicHeapProgram()
    {
        var mod = new LlvmModule();
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Half });
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Function, ReturnTypeId = 0 });

        var fn = new LlvmFunction { Id = 0, TypeId = 3, FunctionTypeId = 3, Name = "CSHeap", IsDeclaration = false };
        int AddVal(LlvmValue v) { v.Id = fn.LocalValues.Count; fn.LocalValues.Add(v); return v.Id; }

        int fHeap = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = "dx.op.createHandleFromHeap" });
        int c218 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 1, SignedValue = 218 });
        int cIdx = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 1, SignedValue = 3 });
        int c0 = AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = 1, SignedValue = 0 });

        var bb = new LlvmBasicBlock { Index = 0, Name = "entry" };
        var call = new LlvmInstruction { Kind = LlvmValueKind.Instruction, InstKind = LlvmInstKind.Call, TypeId = 1, CalleeValueId = fHeap, OperandValueIds = [c218, cIdx, c0, c0] };
        AddVal(call);
        bb.Instructions.Add(call);
        var ret = new LlvmInstruction { Kind = LlvmValueKind.Instruction, InstKind = LlvmInstKind.Ret, TypeId = 0 };
        AddVal(ret);
        bb.Instructions.Add(ret);

        fn.BasicBlocks.Add(bb);
        mod.Functions.Add(fn);

        var header = new DxilProgramHeader(DxilShaderKind.Compute, 6, 6, 16, 1, 6, 16, 4);
        var container = new DxilContainer(header, [], [], [], [], null, null, null, DxilShaderFeatureFlags.ResourceDescriptorHeapIndexing, null);
        var refl = new DxilReflectionInfo(
            DxilShaderKind.Compute, DxbcShaderStage.Compute, 6, 6, 1, 6, "CSHeap", 1, 1, 1,
            DxilShaderFeatureFlags.ResourceDescriptorHeapIndexing, [], [], [], [], [], [], [])
        {
            UsesDynamicDescriptorHeaps = true,
            UsesMinPrecision16 = true
        };
        return new DxilProgram(container, mod, fn, refl);
    }
}
