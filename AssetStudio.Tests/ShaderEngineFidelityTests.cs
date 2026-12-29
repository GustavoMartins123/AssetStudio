#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ShaderEngineFidelityTests
{
    // -------------------------------------------------------------------------
    // 1. SerializedShaderPreviewState: rtSeparateBlend, missing props, near-int
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedShaderPreviewState_AllowsRtSeparateBlend_AndPreservesPrimaryBlendFields()
    {
        var state = CreateMinimalShaderState(rtSeparateBlend: true);
        state.rtBlend[0].srcBlend = MakeFloatVal(5f, "<noninit>");      // SrcAlpha
        state.rtBlend[0].destBlend = MakeFloatVal(10f, "<noninit>");    // OneMinusSrcAlpha
        state.rtBlend[0].srcBlendAlpha = MakeFloatVal(1f, "<noninit>"); // One
        state.rtBlend[0].destBlendAlpha = MakeFloatVal(10f, "<noninit>");
        state.rtBlend[0].colMask = MakeFloatVal(14f, "<noninit>");      // RGB only (Unity bits 3..1 -> D3D bits 0..2 = 7)

        var parsed = ReadSerializedState(state, new Dictionary<string, NVector4>(StringComparer.Ordinal));

        Assert.True(parsed.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, parsed.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, parsed.Destination);
        Assert.Equal(ShaderPreviewBlend.One, parsed.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, parsed.DestinationAlpha);
        Assert.Equal(7, parsed.ColorMask);
        Assert.Equal(ShaderPreviewCull.Back, parsed.Cull);
        Assert.Equal(ShaderPreviewDepth.LEqual, parsed.ZTest);
        Assert.True(parsed.ZWrite);
    }

    [Fact]
    public void SerializedShaderPreviewState_FallsBackToFieldValWhenDynamicPropertyMissing_AndRespectsProvidedValues()
    {
        var state = CreateMinimalShaderState(rtSeparateBlend: false);
        state.culling = MakeFloatVal(2f, "_Cull");
        state.zWrite = MakeFloatVal(1f, "_ZWrite");
        state.zTest = MakeFloatVal(4f, "_ZTest");
        state.alphaToMask = MakeFloatVal(0f, "_AlphaToMask");
        state.rtBlend[0].srcBlend = MakeFloatVal(1f, "_SrcBlend");
        state.rtBlend[0].destBlend = MakeFloatVal(0f, "_DstBlend");
        state.rtBlend[0].srcBlendAlpha = MakeFloatVal(1f, "_SrcBlendAlpha");
        state.rtBlend[0].destBlendAlpha = MakeFloatVal(0f, "_DstBlendAlpha");

        // All 8 dynamic properties omitted -> must fall back to serialized field.val without throwing.
        var fallback = ReadSerializedState(state, new Dictionary<string, NVector4>(StringComparer.Ordinal));
        Assert.Equal(ShaderPreviewCull.Back, fallback.Cull);
        Assert.True(fallback.ZWrite);
        Assert.Equal(ShaderPreviewDepth.LEqual, fallback.ZTest);
        Assert.False(fallback.AlphaToMask);
        Assert.False(fallback.Blend);

        // When values ARE present (including near-integer floats within 1e-4), they override field.val.
        var provided = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_Cull"] = new(0.00004f, 0, 0, 0),          // Off (0)
            ["_ZWrite"] = new(-0.00003f, 0, 0, 0),       // Off (0)
            ["_ZTest"] = new(6.99995f, 0, 0, 0),         // GEqual (7)
            ["_SrcBlend"] = new(5.00005f, 0, 0, 0),      // SrcAlpha (5)
            ["_DstBlend"] = new(9.99994f, 0, 0, 0),      // OneMinusSrcAlpha (10)
            ["_SrcBlendAlpha"] = new(1.00002f, 0, 0, 0), // One (1)
            ["_DstBlendAlpha"] = new(9.99996f, 0, 0, 0), // OneMinusSrcAlpha (10)
            ["_AlphaToMask"] = new(0.99996f, 0, 0, 0)    // On (1)
        };

        var resolved = ReadSerializedState(state, provided);
        Assert.Equal(ShaderPreviewCull.Off, resolved.Cull);
        Assert.False(resolved.ZWrite);
        Assert.Equal(ShaderPreviewDepth.GEqual, resolved.ZTest);
        Assert.True(resolved.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, resolved.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, resolved.Destination);
        Assert.Equal(ShaderPreviewBlend.One, resolved.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, resolved.DestinationAlpha);
        Assert.True(resolved.AlphaToMask);

        // Non-integer values outside 1e-4 tolerance must still be rejected.
        var bad = new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_Cull"] = new(1.25f, 0, 0, 0) };
        Assert.Throws<InvalidDataException>(() => ReadSerializedState(state, bad));
    }

    [Fact]
    public void SerializedShaderPreviewState_Pre2017_2MissingZClip_DefaultsToEnabled()
    {
        var state = CreateMinimalShaderState(rtSeparateBlend: false);
        state.zClip = null;

        var parsed = ReadSerializedState(state, new Dictionary<string, NVector4>(StringComparer.Ordinal));
        Assert.True(parsed.ZClip);
    }

    // -------------------------------------------------------------------------
    // 2. Tiered Keyword Scoring & Structural Surface Preservation
    // -------------------------------------------------------------------------

    [Fact]
    public void TieredKeywordScoring_NeverDropsStructuralSurfaceKeywordsToAvoidEmulatedRuntimeKeywords()
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "_NORMALMAP" };
        var opaqueNoFog = new HashSet<string>(StringComparer.Ordinal);
        var cutoutWithRuntime = new HashSet<string>(StringComparer.Ordinal)
        {
            "_ALPHATEST_ON",
            "_NORMALMAP",
            "FOG_LINEAR",
            "_MAIN_LIGHT_SHADOWS_CASCADE",
            "_SHADOWS_SOFT_HIGH",
            "_CLUSTER_LIGHT_LOOP",
            "_FORWARD_PLUS",
            "_LIGHT_LAYERS",
            "_LIGHT_COOKIES",
            "EVALUATE_SH_MIXED"
        };

        // Higher score wins in RenderPipelineKeywordMatcher.ScoreVariant.
        int matcherOpaqueScore = RenderPipelineKeywordMatcher.ScoreVariant(opaqueNoFog, wanted);
        int matcherCutoutScore = RenderPipelineKeywordMatcher.ScoreVariant(cutoutWithRuntime, wanted);
        Assert.True(matcherCutoutScore > matcherOpaqueScore,
            $"Expected cutout+runtime ({matcherCutoutScore}) to beat opaque ({matcherOpaqueScore}).");

        // Lower cost wins in ShaderPreviewService.ScoreUniversalVariant.
        int universalOpaqueCost = ShaderPreviewService.ScoreUniversalVariant(opaqueNoFog, wanted);
        int universalCutoutCost = ShaderPreviewService.ScoreUniversalVariant(cutoutWithRuntime, wanted);
        Assert.True(universalCutoutCost < universalOpaqueCost,
            $"Expected cutout+runtime cost ({universalCutoutCost}) < opaque cost ({universalOpaqueCost}).");

        // Verify tier ordering: emulated runtime (-20/+20) < optional miss (-100/+100) < lightmap (-500/+500) < severe (-5000/+5000) < structural miss (-10000/+10000).
        var normalOnlyWant = new HashSet<string>(StringComparer.Ordinal) { "_NORMALMAP" };
        var withFog = new HashSet<string>(StringComparer.Ordinal) { "_NORMALMAP", "FOG_LINEAR" };
        var withoutNormal = new HashSet<string>(StringComparer.Ordinal);
        var withLightmap = new HashSet<string>(StringComparer.Ordinal) { "_NORMALMAP", "LIGHTMAP_ON" };
        var withInstancing = new HashSet<string>(StringComparer.Ordinal) { "_NORMALMAP", "INSTANCING_ON" };

        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(withFog, normalOnlyWant) > RenderPipelineKeywordMatcher.ScoreVariant(withoutNormal, normalOnlyWant));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(withoutNormal, normalOnlyWant) > RenderPipelineKeywordMatcher.ScoreVariant(withLightmap, normalOnlyWant));
        Assert.True(RenderPipelineKeywordMatcher.ScoreVariant(withLightmap, normalOnlyWant) > RenderPipelineKeywordMatcher.ScoreVariant(withInstancing, normalOnlyWant));

        Assert.True(ShaderPreviewService.ScoreUniversalVariant(withFog, normalOnlyWant) < ShaderPreviewService.ScoreUniversalVariant(withoutNormal, normalOnlyWant));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(withoutNormal, normalOnlyWant) < ShaderPreviewService.ScoreUniversalVariant(withLightmap, normalOnlyWant));
        Assert.True(ShaderPreviewService.ScoreUniversalVariant(withLightmap, normalOnlyWant) < ShaderPreviewService.ScoreUniversalVariant(withInstancing, normalOnlyWant));

        // End-to-end ChooseUniversalKeywords check on a foliage pass where _ALPHATEST_ON only exists alongside FOG_LINEAR + shadows.
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants:
            [
                ([], emptyStage),
                (["FOG_LINEAR"], emptyStage)
            ],
            PixelVariants:
            [
                ([], emptyStage),
                (["_ALPHATEST_ON", "FOG_LINEAR", "_MAIN_LIGHT_SHADOWS_CASCADE", "_CLUSTER_LIGHT_LOOP"], emptyStage)
            ]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        var chosen = ShaderPreviewService.ChooseUniversalKeywords(
            reader,
            passDef,
            new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON" });
        Assert.Contains("_ALPHATEST_ON", chosen);
    }

    // -------------------------------------------------------------------------
    // 3. URP ConfigureKeywords (even with material != null) & State Defaults
    // -------------------------------------------------------------------------

    [Fact]
    public void UrpConfigureKeywords_InfersAlphaTestAndTransparentEvenWhenMaterialIsPresent()
    {
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SyntheticPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants: [([], emptyStage)],
            PixelVariants:
            [
                ([], emptyStage),
                (["_ALPHATEST_ON"], emptyStage),
                (["_SURFACE_TYPE_TRANSPARENT"], emptyStage)
            ]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        // Material omits _ALPHATEST_ON and _SURFACE_TYPE_TRANSPARENT from m_ValidKeywords,
        // but sets _AlphaClip=1 and _Surface=1.
        var material = CreateSyntheticMaterial(validKeywords: []);
        var values = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_AlphaClip"] = new(1f, 0, 0, 0),
            ["_Surface"] = new(1f, 0, 0, 0)
        };
        var keywords = new HashSet<string>(StringComparer.Ordinal);

        UrpRenderPipelineProvider.Instance.ConfigureKeywords(
            reader, subShader, material, keywords, values, new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal));

        Assert.Contains("_ALPHATEST_ON", keywords);
        Assert.Contains("_SURFACE_TYPE_TRANSPARENT", keywords);

        // Also infer _ALPHATEST_ON from material stringTagMap RenderType=TransparentCutout.
        var cutoutMaterial = CreateSyntheticMaterial(
            validKeywords: [],
            stringTags: [new KeyValuePair<string, string>("RenderType", "TransparentCutout")]);
        var cutoutKeywords = new HashSet<string>(StringComparer.Ordinal);
        UrpRenderPipelineProvider.Instance.ConfigureKeywords(
            reader, subShader, cutoutMaterial, cutoutKeywords, new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal));

        Assert.Contains("_ALPHATEST_ON", cutoutKeywords);
        Assert.DoesNotContain("_SURFACE_TYPE_TRANSPARENT", cutoutKeywords);
    }

    [Fact]
    public void UrpConfigureInitialValues_SuppliesSafeStateDefaultsWithoutOverwritingMaterialValues()
    {
        var emptyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SyntheticPassDef("Forward", "UniversalForward", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        var values = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_Cull"] = new(0f, 0, 0, 0),      // serialized Off must be preserved
            ["_SrcBlend"] = new(5f, 0, 0, 0)   // serialized SrcAlpha must be preserved
        };

        UrpRenderPipelineProvider.Instance.ConfigureInitialValues(reader, subShader, material: null, values);

        Assert.Equal(0f, values["_Cull"].X);
        Assert.Equal(5f, values["_SrcBlend"].X);
        Assert.Equal(1f, values["_ZWrite"].X);
        Assert.Equal(4f, values["_ZTest"].X);
        Assert.Equal(0f, values["_DstBlend"].X);
        Assert.Equal(1f, values["_SrcBlendAlpha"].X);
        Assert.Equal(0f, values["_DstBlendAlpha"].X);
    }

    // -------------------------------------------------------------------------
    // 4. Fog Params, Reflection Probe, Lightmap Ambient & SoftUniformDefaults
    // -------------------------------------------------------------------------

    [Fact]
    public void FogParams_EvaluateExactNoFogFactorOneAcrossUrpBuiltInAndUniversal()
    {
        var light = new ShaderPreviewLight(NVector3.Normalize(new NVector3(-0.45f, 0.7f, 0.65f)), new NVector3(0.82f));
        var ctx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_FogParams", 1, 0, ctx, out var urpFog));
        Assert.Equal(new NVector4(0f, 0f, 0f, 1f), urpFog);

        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("unity_FogParams", 1, 0, ctx, out var builtInFog));
        Assert.Equal(new NVector4(0f, 0f, 0f, 1f), builtInFog);

        var softFog = SoftUniformDefaults.ResolveVector("unity_FogParams", ctx);
        Assert.Equal(new NVector4(0f, 0f, 0f, 1f), softFog);

        // Verify all 3 Unity fog equations evaluate to exact 1.0 (zero fog) at any clipZ:
        float clipZ = 42.5f;
        float fogLinear = Math.Clamp(clipZ * urpFog.Z + urpFog.W, 0f, 1f);
        float fogExp = MathF.Pow(2f, -urpFog.Y * clipZ);
        float fogExp2 = MathF.Pow(2f, -(urpFog.X * clipZ) * (urpFog.X * clipZ));
        Assert.Equal(1f, fogLinear, 5);
        Assert.Equal(1f, fogExp, 5);
        Assert.Equal(1f, fogExp2, 5);

        // Also check Universal fallback path (provider == null, UniversalPipeline == true).
        var universalScene = CreateScene(RenderPipelineKind.Urp, provider: null, light);
        var buf = new ShaderPreviewBuffer("UnityPerFrame", 0, 16,
            [new ShaderPreviewParameter("unity_FogParams", 0, 1, 4, false, 1, 0)]);
        var packed = ShaderPreviewService.BindConstants(
            universalScene, (ShaderPreviewDraw)universalScene.Operations[0], buf,
            NMatrix.Identity, NMatrix.Identity, NVector3.Zero, 256, new HashSet<string>(), 0f, 0f, null, null, null, null, null);
        var floats = MemoryMarshal.Cast<byte, float>(packed);
        Assert.Equal(0f, floats[0]);
        Assert.Equal(0f, floats[1]);
        Assert.Equal(0f, floats[2]);
        Assert.Equal(1f, floats[3]);
    }

    [Fact]
    public void ReflectionProbe_FixesDoubleGammaWithSrgbFlag_AndProvidesProceduralSkyHorizonGroundGradient()
    {
        var ambient = new NVector3(0.045f, 0.05f, 0.06f);
        var urpCube = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "unity_SpecCube0", ShaderPreviewTextureDimension.Cube, ambient, reversedZ: true);
        Assert.NotNull(urpCube);
        Assert.Equal(ShaderPreviewTextureDimension.Cube, urpCube!.Dimension);
        Assert.Equal(6, urpCube.ArraySize);
        Assert.True(urpCube.Srgb, "Linear URP reflection probe must use Srgb=true to avoid 5.4x double-gamma glare.");
        Assert.True(urpCube.Width >= 16 && urpCube.MipCount >= 4,
            $"Expected procedural multi-mip cubemap, got {urpCube.Width}x{urpCube.Height} with {urpCube.MipCount} mips.");

        // Compute per-face mip-0 byte offset: faces are sequential, each face stores all mips.
        int perFaceBytes = urpCube.Pixels.Length / 6;
        int face2Offset = 2 * perFaceBytes; // +Y sky zenith
        int face3Offset = 3 * perFaceBytes; // -Y ground nadir
        int centerPixel = ((urpCube.Height / 2) * urpCube.Width + (urpCube.Width / 2)) * 4;

        byte skyR = urpCube.Pixels[face2Offset + centerPixel];
        byte skyG = urpCube.Pixels[face2Offset + centerPixel + 1];
        byte skyB = urpCube.Pixels[face2Offset + centerPixel + 2];

        byte gndR = urpCube.Pixels[face3Offset + centerPixel];
        byte gndG = urpCube.Pixels[face3Offset + centerPixel + 1];
        byte gndB = urpCube.Pixels[face3Offset + centerPixel + 2];

        // Sky zenith must be distinctly brighter AND bluer than dark ground.
        Assert.True(skyB > skyR + 20, $"Expected blue-tinted sky zenith, got RGB=({skyR},{skyG},{skyB}).");
        Assert.True(skyB > gndB + 60, $"Expected sky zenith much brighter than ground nadir, got sky=({skyR},{skyG},{skyB}) vs ground=({gndR},{gndG},{gndB}).");

        // Built-in gamma provider must keep Srgb=false so gamma shaders do not double-darken.
        var builtInCube = BuiltInRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "unity_SpecCube0", ShaderPreviewTextureDimension.Cube, ambient, reversedZ: false);
        Assert.NotNull(builtInCube);
        Assert.False(builtInCube!.Srgb);
    }

    [Fact]
    public void UrpDefaultTextures_LightmapUsesAmbientLinearNotWhite_WhileShadowMaskRemainsWhite()
    {
        var ambient = new NVector3(0.045f, 0.05f, 0.06f);
        var lightmap = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "unity_Lightmap", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        var dynLightmap = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "unity_DynamicLightmap", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        var shadowMask = UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            "unity_ShadowMask", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);

        Assert.NotNull(lightmap);
        Assert.NotNull(dynLightmap);
        Assert.NotNull(shadowMask);

        Assert.Equal([255, 255, 255, 255], shadowMask!.Pixels[..4]);
        // Linear bytes for (0.045, 0.05, 0.06) are ~(11, 13, 15), NOT 255 white!
        Assert.InRange(lightmap!.Pixels[0], 8, 20);
        Assert.InRange(lightmap.Pixels[1], 10, 22);
        Assert.InRange(lightmap.Pixels[2], 12, 24);
        Assert.Equal(lightmap.Pixels[..4], dynLightmap!.Pixels[..4]);
    }

    [Fact]
    public void SoftUniformDefaults_ReturnsZeroForUnknownEffectFactorsAndColors_AndOneOnlyForNeutralBaseDefaults()
    {
        var light = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
        var ctx = CreateUniformContext(RenderPipelineKind.CustomSrp, CustomSrpFallbackProvider.Default, light);

        // Unknown foam/fog/caustics/emission/mask/intensity/factor uniforms must default to Zero (never blowing water/fog to white).
        string[] zeroNames =
        [
            "_FoamColor", "_FoamTint", "_FoamFactor", "_FoamIntensity", "_FoamStrength", "_FoamScale", "_FoamOpacity",
            "_FogColor", "_FogFactor", "_FogIntensity", "_CausticsColor", "_CausticsStrength", "_CausticsAlpha",
            "_EmissionTint", "_MaskFactor", "_OverlayOpacity", "_DistortionScale"
        ];
        foreach (string name in zeroNames)
        {
            Assert.Equal(NVector4.Zero, SoftUniformDefaults.ResolveVector(name, ctx));
        }

        // Genuine neutral base colors, exposure, and UV scales keep their safe neutral defaults.
        Assert.Equal(NVector4.One, SoftUniformDefaults.ResolveVector("_Color", ctx));
        Assert.Equal(NVector4.One, SoftUniformDefaults.ResolveVector("_BaseColor", ctx));
        Assert.Equal(NVector4.One, SoftUniformDefaults.ResolveVector("_UnknownExposureScale", ctx));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), SoftUniformDefaults.ResolveVector("_MainTex_ST", ctx));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), SoftUniformDefaults.ResolveVector("_ScreenCoordScaleBias", ctx));
    }

    // -------------------------------------------------------------------------
    // 5. URP Matrices, Unity 6 Linear Globals, Hemisphere L1 SH, Layer Masks, Det<0
    // -------------------------------------------------------------------------

    [Fact]
    public void UrpCameraMatrices_ApplyUnityPlusZFlipAndInvertCleanly()
    {
        var eye = new NVector3(2f, 3f, 5f);
        var view = NMatrix.CreateLookAt(eye, new NVector3(0f, 1f, 0f), NVector3.UnitY);
        var light = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
        var ctx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light, view: view, eye: eye);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveMatrix("unity_WorldToCamera", 1, 0, ctx, out var w2c));
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveMatrix("unity_CameraToWorld", 1, 0, ctx, out var c2w));

        var expectedW2C = view * NMatrix.CreateScale(1f, 1f, -1f);
        AssertMatricesClose(expectedW2C, w2c);
        AssertMatricesClose(NMatrix.Identity, w2c * c2w);

        // Point directly in front of camera has positive Z in unity_WorldToCamera space.
        var frontPoint = NVector4.Transform(new NVector4(0f, 1f, 0f, 1f), w2c);
        Assert.True(frontPoint.Z > 0f, $"Expected positive +Z in unity_WorldToCamera space, got {frontPoint.Z}.");
    }

    [Fact]
    public void UrpLinearGlobals_HemisphereSh_LayerMaskBitPacking_AndNegativeDetTransformParams()
    {
        var light = new ShaderPreviewLight(NVector3.Normalize(new NVector3(-0.45f, 0.7f, 0.65f)), new NVector3(0.82f));
        var mirroredMatrices = new Dictionary<string, NMatrix>(StringComparer.Ordinal)
        {
            ["unity_ObjectToWorld"] = NMatrix.CreateScale(-1f, 1f, 1f)
        };
        var mirroredCtx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light, drawMatrices: mirroredMatrices);
        var normalCtx = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light);

        // Unity 6 URP 17 linear color-space globals.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_ColorSpaceDielectricSpec", 1, 0, normalCtx, out var dielectric));
        Assert.Equal(new NVector4(0.04f, 0.04f, 0.04f, 0.96f), dielectric);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_ColorSpaceDouble", 1, 0, normalCtx, out var colorDouble));
        Assert.Equal(4.5947938f, colorDouble.X, 5);
        Assert.Equal(2.0f, colorDouble.W, 5);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_ScreenCoordScaleBias", 1, 0, normalCtx, out var screenScaleBias));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), screenScaleBias);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_ScaleBiasRt", 1, 0, normalCtx, out var scaleBiasRt));
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), scaleBiasRt);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_ColorSpaceGrey", 1, 0, normalCtx, out var grey));
        Assert.Equal(0.214041144f, grey.X, 5);
        Assert.Equal(0.5f, grey.W, 5);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_AmbientSky", 1, 0, normalCtx, out var sky));
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_AmbientEquator", 1, 0, normalCtx, out var equator));
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_AmbientGround", 1, 0, normalCtx, out var ground));
        Assert.True(sky.Z > equator.Z && equator.Z > ground.Z);
        Assert.True(sky.X < 0.25f, "Linear ambient sky must stay in linear range (not gamma-encoded ~0.25+).");

        // Hemisphere L1 SH: sky (+Y) > ground (-Y), strictly positive everywhere.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_SHAr", 1, 0, normalCtx, out var shAr));
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_SHAg", 1, 0, normalCtx, out var shAg));
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_SHAb", 1, 0, normalCtx, out var shAb));
        var topIrr = EvalSh(shAr, shAg, shAb, NVector3.UnitY);
        var bottomIrr = EvalSh(shAr, shAg, shAb, -NVector3.UnitY);
        Assert.True(topIrr.Z > bottomIrr.Z * 1.5f, $"Expected strong sky-vs-ground L1 SH contrast: top={topIrr}, bottom={bottomIrr}.");
        foreach (var n in new[] { NVector3.UnitX, -NVector3.UnitX, NVector3.UnitY, -NVector3.UnitY, NVector3.UnitZ, -NVector3.UnitZ })
        {
            var irr = EvalSh(shAr, shAg, shAb, n);
            Assert.True(irr.X > 0f && irr.Y > 0f && irr.Z > 0f, $"SH irradiance must stay strictly positive for normal {n}, got {irr}.");
        }

        // Negative-determinant world matrix flips unity_WorldTransformParams.w to -1f.
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_WorldTransformParams", 1, 0, normalCtx, out var posParams));
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_WorldTransformParams", 1, 0, mirroredCtx, out var negParams));
        Assert.Equal(1f, posParams.W);
        Assert.Equal(-1f, negParams.W);

        // uint vs float _MainLightLayerMask / unity_RenderingLayer bit-packing in BindConstants.
        var scene = CreateScene(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, light);
        var layerBuf = new ShaderPreviewBuffer("LayerTest", 0, 64,
        [
            new ShaderPreviewParameter("unity_RenderingLayer", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),  // float4
            new ShaderPreviewParameter("_MainLightLayerMask", Type: 0, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 16),  // float
            new ShaderPreviewParameter("unity_RenderingLayer", Type: 5, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 32), // uint4
            new ShaderPreviewParameter("_MainLightLayerMask", Type: 5, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 48)   // uint
        ]);
        var bytes = ShaderPreviewService.BindConstants(
            scene, (ShaderPreviewDraw)scene.Operations[0], layerBuf,
            NMatrix.Identity, NMatrix.Identity, NVector3.Zero, 256, new HashSet<string>(), 0f, 0f, null, null, null, null, null);
        uint renderLayerAsFloatBits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        uint mainMaskAsFloatBits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4));
        uint renderLayerAsUint = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(32, 4));
        uint mainMaskAsUint = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(48, 4));

        Assert.NotEqual(0u, renderLayerAsFloatBits & mainMaskAsFloatBits);
        Assert.NotEqual(0u, renderLayerAsFloatBits & mainMaskAsUint);
        Assert.NotEqual(0u, renderLayerAsUint & mainMaskAsFloatBits);
        Assert.NotEqual(0u, renderLayerAsUint & mainMaskAsUint);
        Assert.Equal(uint.MaxValue, renderLayerAsUint);
        Assert.Equal(uint.MaxValue, mainMaskAsUint);
    }

    // -------------------------------------------------------------------------
    // 6. Double-Gamma Color Conversion, UV _ST Zero Guard, & Expanded Texture Decoding
    // -------------------------------------------------------------------------

    [Fact]
    public void ConvertMaterialColorsToLinear_ConvertsOnlyStandardColorProperties_SkippingHdrGammaAndVector()
    {
        var shader = CreateSyntheticShaderWithProperties(
        [
            MakeProp("_BaseColor", SerializedPropertyType.Color, SerializedPropertyFlag.None),
            MakeProp("_EmissionColor", SerializedPropertyType.Color, SerializedPropertyFlag.HDR),
            MakeProp("_GammaColor", SerializedPropertyType.Color, SerializedPropertyFlag.Gamma),
            MakeProp("_VectorParam", SerializedPropertyType.Vector, SerializedPropertyFlag.None)
        ]);

        var values = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_BaseColor"] = new(0.5f, 0.25f, 1.0f, 0.6f),
            ["_EmissionColor"] = new(2.0f, 0.5f, 0.25f, 1.0f),
            ["_GammaColor"] = new(0.5f, 0.5f, 0.5f, 1.0f),
            ["_VectorParam"] = new(0.5f, 0.25f, 0.75f, 1.0f)
        };

        ShaderPreviewService.ConvertMaterialColorsToLinear(shader, values);

        // Standard Color converted sRGB -> Linear with alpha preserved.
        Assert.Equal(0.21404114f, values["_BaseColor"].X, 4);
        Assert.Equal(0.05087609f, values["_BaseColor"].Y, 4);
        Assert.Equal(1.0f, values["_BaseColor"].Z, 4);
        Assert.Equal(0.6f, values["_BaseColor"].W, 4);

        // HDR, Gamma, and Vector properties must remain untouched.
        Assert.Equal(new NVector4(2.0f, 0.5f, 0.25f, 1.0f), values["_EmissionColor"]);
        Assert.Equal(new NVector4(0.5f, 0.5f, 0.5f, 1.0f), values["_GammaColor"]);
        Assert.Equal(new NVector4(0.5f, 0.25f, 0.75f, 1.0f), values["_VectorParam"]);
    }

    [Theory]
    [InlineData(2017, 0.21404114f)]
    [InlineData(2022, 0.5f)]
    [InlineData(6000, 0.5f)]
    public void SerializedReader_LinearMaterialTransferSurvivesReleaseOfSourceShader(int year, float expectedHdr)
    {
        var gammaScale = MakeProp("_Strength", SerializedPropertyType.Range, SerializedPropertyFlag.None);
        gammaScale.m_Attributes = ["Gamma"];
        var shader = CreateSyntheticShaderWithProperties(
        [
            MakeProp("_Tint", SerializedPropertyType.Color, SerializedPropertyFlag.None),
            MakeProp("_EmissionColor", SerializedPropertyType.Color, SerializedPropertyFlag.HDR),
            MakeProp("_GammaColor", SerializedPropertyType.Color, SerializedPropertyFlag.Gamma),
            MakeProp("_Vector", SerializedPropertyType.Vector, SerializedPropertyFlag.None),
            gammaScale
        ]);
        shader.version = [year, 1, 0];
        shader.platforms = [ShaderCompilerPlatform.D3D11];
        Assert.NotNull(shader.m_ParsedForm);
        shader.m_ParsedForm.m_SubShaders = [];
        shader.m_ParsedForm.m_Dependencies = [];
        var reader = new SerializedShaderPreview(shader);
        var value = new NVector4(0.5f, 0.25f, 0.75f, 0.4f);
        var colors = reader.Values.Keys.ToDictionary(name => name, _ => value, StringComparer.Ordinal);
        shader.m_ParsedForm.m_PropInfo.m_Props = [];

        Avalonia.Services.Shaders.Preparation.PropertyResolutionStage.ConvertMaterialColorsToLinear(null, colors, reader);

        Assert.Equal(0.21404114f, colors["_Tint"].X, 5);
        Assert.Equal(0.05087609f, colors["_Tint"].Y, 5);
        Assert.Equal(0.52252155f, colors["_Tint"].Z, 5);
        Assert.Equal(value.W, colors["_Tint"].W);
        Assert.Equal(expectedHdr, colors["_EmissionColor"].X, 5);
        Assert.Equal(value, colors["_GammaColor"]);
        Assert.Equal(value, colors["_Vector"]);
        Assert.Equal(0.21404114f, colors["_Strength"].X, 5);
        Assert.Equal(value.Y, colors["_Strength"].Y);
        Assert.Equal(NVector4.One, reader.Values["_Tint"]);
    }

    [Fact]
    public void BuildTextureScaleOffset_GuardsZeroScaleAndPreservesNonZeroScaleAndOffsets()
    {
        var zeroScale = new UnityTexEnv(default!, new Vector2(0f, 0f), new Vector2(0.25f, -0.5f));
        Assert.Equal(new NVector4(1f, 1f, 0.25f, -0.5f), ShaderPreviewService.BuildTextureScaleOffset(zeroScale));

        var partialZero = new UnityTexEnv(default!, new Vector2(0f, -2f), new Vector2(0.1f, 0.2f));
        Assert.Equal(new NVector4(1f, -2f, 0.1f, 0.2f), ShaderPreviewService.BuildTextureScaleOffset(partialZero));

        var normal = new UnityTexEnv(default!, new Vector2(4f, 8f), new Vector2(0.5f, 0.75f));
        Assert.Equal(new NVector4(4f, 8f, 0.5f, 0.75f), ShaderPreviewService.BuildTextureScaleOffset(normal));
    }

    [Fact]
    public void ReadTextureUncached_DecodesExpandedFormatsWithoutFallingBackToWhite()
    {
        // R8 (2x2)
        byte[] r8Bytes = [32, 64, 128, 200];
        var r8Tex = CreateSyntheticTexture2D("mask_r8", 2, 2, TextureFormat.R8, r8Bytes, colorSpace: 0);
        var r8Preview = ShaderPreviewService.ReadTextureUncached(r8Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(PreviewTextureFormat.R8Unorm, r8Preview.Format);
        Assert.Equal(r8Bytes, r8Preview.Pixels);
        Assert.False(r8Preview.Srgb);

        // R16 (2x2)
        byte[] r16Bytes = new byte[2 * 2 * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(r16Bytes.AsSpan(0, 2), 16384);
        var r16Tex = CreateSyntheticTexture2D("height_r16", 2, 2, TextureFormat.R16, r16Bytes, colorSpace: 0);
        var r16Preview = ShaderPreviewService.ReadTextureUncached(r16Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(PreviewTextureFormat.R16Unorm, r16Preview.Format);
        Assert.Equal(r16Bytes, r16Preview.Pixels);

        // RG16 (2x2)
        byte[] rg16Bytes = [10, 20, 30, 40, 50, 60, 70, 80];
        var rg16Tex = CreateSyntheticTexture2D("flow_rg16", 2, 2, TextureFormat.RG16, rg16Bytes, colorSpace: 0);
        var rg16Preview = ShaderPreviewService.ReadTextureUncached(rg16Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(PreviewTextureFormat.Rg8Unorm, rg16Preview.Format);
        Assert.Equal(rg16Bytes, rg16Preview.Pixels);

        // RHalf, RGHalf, RGBAHalf, RFloat, RGBAFloat
        var rHalfTex = CreateSyntheticTexture2D("r_half", 2, 2, TextureFormat.RHalf, new byte[2 * 2 * 2], colorSpace: 0);
        Assert.Equal(PreviewTextureFormat.R16Float,
            ShaderPreviewService.ReadTextureUncached(rHalfTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null).Format);

        var rgHalfTex = CreateSyntheticTexture2D("rg_half", 2, 2, TextureFormat.RGHalf, new byte[2 * 2 * 4], colorSpace: 0);
        Assert.Equal(PreviewTextureFormat.Rg16Float,
            ShaderPreviewService.ReadTextureUncached(rgHalfTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null).Format);

        var rgbaHalfTex = CreateSyntheticTexture2D("rgba_half", 2, 2, TextureFormat.RGBAHalf, new byte[2 * 2 * 8], colorSpace: 0);
        Assert.Equal(PreviewTextureFormat.Rgba16Float,
            ShaderPreviewService.ReadTextureUncached(rgbaHalfTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null).Format);

        var rFloatTex = CreateSyntheticTexture2D("r_float", 2, 2, TextureFormat.RFloat, new byte[2 * 2 * 4], colorSpace: 0);
        Assert.Equal(PreviewTextureFormat.R32Float,
            ShaderPreviewService.ReadTextureUncached(rFloatTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null).Format);

        var rgbaFloatTex = CreateSyntheticTexture2D("rgba_float", 2, 2, TextureFormat.RGBAFloat, new byte[2 * 2 * 16], colorSpace: 0);
        Assert.Equal(PreviewTextureFormat.Rgba32Float,
            ShaderPreviewService.ReadTextureUncached(rgbaFloatTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null).Format);

        // RGFloat -> preserves linear float precision as RGBA32Float (verifying R and G channel placement, NOT BGRA swapped!).
        byte[] rgFloatBytes = new byte[2 * 2 * 8];
        BinaryPrimitives.WriteSingleLittleEndian(rgFloatBytes.AsSpan(0, 4), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(rgFloatBytes.AsSpan(4, 4), 0.75f);
        var rgFloatTex = CreateSyntheticTexture2D("flow_rgfloat", 2, 2, TextureFormat.RGFloat, rgFloatBytes, colorSpace: 0);
        var rgFloatPreview = ShaderPreviewService.ReadTextureUncached(rgFloatTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, rgFloatPreview.Format);
        Assert.Equal(16, rgFloatPreview.BytesPerBlock);
        Assert.False(rgFloatPreview.Srgb);
        Assert.Equal(0.25f, BinaryPrimitives.ReadSingleLittleEndian(rgFloatPreview.Pixels.AsSpan(0, 4)), precision: 5);
        Assert.Equal(0.75f, BinaryPrimitives.ReadSingleLittleEndian(rgFloatPreview.Pixels.AsSpan(4, 4)), precision: 5);
        Assert.Equal(0.00f, BinaryPrimitives.ReadSingleLittleEndian(rgFloatPreview.Pixels.AsSpan(8, 4)), precision: 5);
        Assert.Equal(1.00f, BinaryPrimitives.ReadSingleLittleEndian(rgFloatPreview.Pixels.AsSpan(12, 4)), precision: 5);

        // RGBFloat -> preserves linear HDR float precision as RGBA32Float (verifying R, G, B, A values and WrapV).
        byte[] rgbFloatBytes = new byte[2 * 2 * 12];
        BinaryPrimitives.WriteSingleLittleEndian(rgbFloatBytes.AsSpan(0, 4), 0.20f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbFloatBytes.AsSpan(4, 4), 0.60f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbFloatBytes.AsSpan(8, 4), 1.90f);
        var rgbFloatTex = CreateSyntheticTexture2D("hdr_rgbfloat", 2, 2, TextureFormat.RGBFloat, rgbFloatBytes, colorSpace: 0);
        rgbFloatTex.m_TextureSettings.m_WrapMode = 1;
        rgbFloatTex.m_TextureSettings.m_WrapV = 2;
        var rgbFloatPreview = ShaderPreviewService.ReadTextureUncached(rgbFloatTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(PreviewTextureFormat.Rgba32Float, rgbFloatPreview.Format);
        Assert.Equal(16, rgbFloatPreview.BytesPerBlock);
        Assert.False(rgbFloatPreview.Srgb);
        Assert.Equal(1, rgbFloatPreview.Wrap);
        Assert.Equal(2, rgbFloatPreview.WrapV);
        Assert.Equal(0.20f, BinaryPrimitives.ReadSingleLittleEndian(rgbFloatPreview.Pixels.AsSpan(0, 4)), precision: 5);
        Assert.Equal(0.60f, BinaryPrimitives.ReadSingleLittleEndian(rgbFloatPreview.Pixels.AsSpan(4, 4)), precision: 5);
        Assert.Equal(1.90f, BinaryPrimitives.ReadSingleLittleEndian(rgbFloatPreview.Pixels.AsSpan(8, 4)), precision: 5);
        Assert.Equal(1.00f, BinaryPrimitives.ReadSingleLittleEndian(rgbFloatPreview.Pixels.AsSpan(12, 4)), precision: 5);

        // BGR24 (sRGB color) -> decoded via Texture2DConverter to RGBA8 with Srgb=true when colorSpace==1.
        byte[] bgr24Bytes = [200, 120, 40, 200, 120, 40, 200, 120, 40, 200, 120, 40]; // B=200, G=120, R=40
        var bgr24Tex = CreateSyntheticTexture2D("albedo_bgr24", 2, 2, TextureFormat.BGR24, bgr24Bytes, colorSpace: 1);
        var bgr24Preview = ShaderPreviewService.ReadTextureUncached(bgr24Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
        Assert.Equal(PreviewTextureFormat.Rgba8Unorm, bgr24Preview.Format);
        Assert.True(bgr24Preview.Srgb);
        Assert.Equal(40, bgr24Preview.Pixels[0]);  // R
        Assert.Equal(120, bgr24Preview.Pixels[1]); // G
        Assert.Equal(200, bgr24Preview.Pixels[2]); // B
        Assert.Equal(255, bgr24Preview.Pixels[3]); // A

        // Native compressed formats (ETC2_RGB, ASTC_RGBA_4x4) require Texture2DDecoderNative.
        byte[] etc2Block = [0x20, 0x00, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00];
        var etc2Tex = CreateSyntheticTexture2D("albedo_etc2", 4, 4, TextureFormat.ETC2_RGB, etc2Block, colorSpace: 1);
        byte[] astcBlock =
        [
            0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0x00, 0x20, // R ~ 32
            0x00, 0x80, // G ~ 128
            0x00, 0xE0, // B ~ 224
            0xFF, 0xFF  // A = 255
        ];
        var astcTex = CreateSyntheticTexture2D("albedo_astc", 4, 4, TextureFormat.ASTC_RGBA_4x4, astcBlock, colorSpace: 1);

        if (IsNativeTextureDecoderAvailable())
        {
            var etc2Preview = ShaderPreviewService.ReadTextureUncached(etc2Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
            Assert.Equal(PreviewTextureFormat.Rgba8Unorm, etc2Preview.Format);
            Assert.Equal(4 * 4 * 4, etc2Preview.Pixels.Length);
            Assert.True(etc2Preview.Srgb);
            Assert.True(etc2Preview.Pixels.Any(b => b != 255), "ETC2 texture must decode actual pixel data, not solid white.");

            var astcPreview = ShaderPreviewService.ReadTextureUncached(astcTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null);
            Assert.Equal(PreviewTextureFormat.Rgba8Unorm, astcPreview.Format);
            Assert.Equal(4 * 4 * 4, astcPreview.Pixels.Length);
            Assert.True(astcPreview.Srgb);
            Assert.InRange(astcPreview.Pixels[0], 28, 36);   // R (verifies BGRA->RGBA swizzle)
            Assert.InRange(astcPreview.Pixels[1], 124, 132); // G
            Assert.InRange(astcPreview.Pixels[2], 220, 228); // B
            Assert.Equal(255, astcPreview.Pixels[3]);        // A
        }
        else
        {
            // When the native DLL is absent, ReadTextureUncached must report NotSupportedException cleanly (never unhandled TypeInitializationException).
            Assert.Throws<NotSupportedException>(() =>
                ShaderPreviewService.ReadTextureUncached(etc2Tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, null));
        }
    }

    private static bool IsNativeTextureDecoderAvailable()
    {
        string baseDir = AppContext.BaseDirectory;
        string archDir = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string fileName = OperatingSystem.IsWindows()
            ? "Texture2DDecoderNative.dll"
            : OperatingSystem.IsLinux()
                ? "libTexture2DDecoderNative.so"
                : "libTexture2DDecoderNative.dylib";
        return File.Exists(Path.Combine(baseDir, archDir, fileName));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ShaderPreviewState ReadSerializedState(SerializedShaderState state, IReadOnlyDictionary<string, NVector4> values)
    {
        var type = typeof(ShaderPreviewReader).Assembly.GetType("AssetStudio.SerializedShaderPreviewState", throwOnError: true)!;
        var method = type.GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        try
        {
            return (ShaderPreviewState)method.Invoke(null, [state, values])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static NVector3 EvalSh(NVector4 shAr, NVector4 shAg, NVector4 shAb, NVector3 normal)
    {
        var n4 = new NVector4(normal, 1f);
        return new NVector3(NVector4.Dot(shAr, n4), NVector4.Dot(shAg, n4), NVector4.Dot(shAb, n4));
    }

    private static void AssertMatricesClose(NMatrix expected, NMatrix actual, float tolerance = 1e-4f)
    {
        Assert.True(MathF.Abs(expected.M11 - actual.M11) <= tolerance);
        Assert.True(MathF.Abs(expected.M12 - actual.M12) <= tolerance);
        Assert.True(MathF.Abs(expected.M13 - actual.M13) <= tolerance);
        Assert.True(MathF.Abs(expected.M14 - actual.M14) <= tolerance);
        Assert.True(MathF.Abs(expected.M21 - actual.M21) <= tolerance);
        Assert.True(MathF.Abs(expected.M22 - actual.M22) <= tolerance);
        Assert.True(MathF.Abs(expected.M23 - actual.M23) <= tolerance);
        Assert.True(MathF.Abs(expected.M24 - actual.M24) <= tolerance);
        Assert.True(MathF.Abs(expected.M31 - actual.M31) <= tolerance);
        Assert.True(MathF.Abs(expected.M32 - actual.M32) <= tolerance);
        Assert.True(MathF.Abs(expected.M33 - actual.M33) <= tolerance);
        Assert.True(MathF.Abs(expected.M34 - actual.M34) <= tolerance);
        Assert.True(MathF.Abs(expected.M41 - actual.M41) <= tolerance);
        Assert.True(MathF.Abs(expected.M42 - actual.M42) <= tolerance);
        Assert.True(MathF.Abs(expected.M43 - actual.M43) <= tolerance);
        Assert.True(MathF.Abs(expected.M44 - actual.M44) <= tolerance);
    }

    private static PipelineUniformContext CreateUniformContext(
        RenderPipelineKind kind,
        IRenderPipelineProvider? provider,
        ShaderPreviewLight light,
        NMatrix? view = null,
        NVector3? eye = null,
        IReadOnlyDictionary<string, NMatrix>? drawMatrices = null)
    {
        var scene = CreateScene(kind, provider, light, drawMatrices);
        var draw = (ShaderPreviewDraw)scene.Operations[0];
        return new PipelineUniformContext(
            scene,
            draw,
            view ?? NMatrix.Identity,
            NMatrix.Identity,
            eye ?? new NVector3(0f, 0f, 4f),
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
        IReadOnlyDictionary<string, NMatrix>? drawMatrices = null)
    {
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var pass = new LegacyShaderPreviewPass("Test/Shader", "Forward", "UniversalForward", [], new ShaderPreviewState(), stage, stage);
        var draw = new ShaderPreviewDraw(pass, light) { Matrices = drawMatrices };
        return new ShaderPreviewScene(
            "Test/Shader",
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
            PipelineKind = kind,
            PipelineProvider = provider
        };
    }

    private static SerializedShaderFloatValue MakeFloatVal(float val, string name)
    {
        var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
        fv.val = val;
        fv.name = name;
        return fv;
    }

    private static SerializedShaderState CreateMinimalShaderState(bool rtSeparateBlend)
    {
        static SerializedStencilOp MakeStencil()
        {
            var s = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
            s.pass = MakeFloatVal(0f, "<noninit>");
            s.fail = MakeFloatVal(0f, "<noninit>");
            s.zFail = MakeFloatVal(0f, "<noninit>");
            s.comp = MakeFloatVal(8f, "<noninit>");
            return s;
        }

        var rtBlend = new SerializedShaderRTBlendState[8];
        for (int i = 0; i < 8; i++)
        {
            var rt = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
            rt.srcBlend = MakeFloatVal(1f, "<noninit>");
            rt.destBlend = MakeFloatVal(0f, "<noninit>");
            rt.srcBlendAlpha = MakeFloatVal(1f, "<noninit>");
            rt.destBlendAlpha = MakeFloatVal(0f, "<noninit>");
            rt.blendOp = MakeFloatVal(0f, "<noninit>");
            rt.blendOpAlpha = MakeFloatVal(0f, "<noninit>");
            rt.colMask = MakeFloatVal(15f, "<noninit>");
            rtBlend[i] = rt;
        }

        var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        state.m_Name = "ForwardLit";
        state.rtBlend = rtBlend;
        state.rtSeparateBlend = rtSeparateBlend;
        state.alphaToMask = MakeFloatVal(0f, "<noninit>");
        state.zClip = MakeFloatVal(1f, "<noninit>");
        state.zTest = MakeFloatVal(4f, "<noninit>");
        state.zWrite = MakeFloatVal(1f, "<noninit>");
        state.culling = MakeFloatVal(2f, "<noninit>");
        state.offsetFactor = MakeFloatVal(0f, "<noninit>");
        state.offsetUnits = MakeFloatVal(0f, "<noninit>");
        state.stencilRef = MakeFloatVal(0f, "<noninit>");
        state.stencilReadMask = MakeFloatVal(255f, "<noninit>");
        state.stencilWriteMask = MakeFloatVal(255f, "<noninit>");
        state.stencilOp = MakeStencil();
        state.stencilOpFront = MakeStencil();
        state.stencilOpBack = MakeStencil();
        state.fogMode = FogMode.Unknown;
        return state;
    }

    private static Material CreateSyntheticMaterial(string[] validKeywords, KeyValuePair<string, string>[]? stringTags = null)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_Name = "SyntheticMat";
        material.m_ValidKeywords = validKeywords;
        material.stringTagMap = stringTags ?? [];
        material.m_CustomRenderQueue = -1;
        material.m_SavedProperties = new UnityPropertySheet();
        return material;
    }

    private static SerializedProperty MakeProp(string name, SerializedPropertyType type, SerializedPropertyFlag flags)
    {
        var prop = (SerializedProperty)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperty));
        prop.m_Name = name;
        prop.m_Description = name;
        prop.m_Attributes = [];
        prop.m_Type = type;
        prop.m_Flags = (uint)flags;
        prop.m_DefValue = [1f, 1f, 1f, 1f];
        return prop;
    }

    private static Shader CreateSyntheticShaderWithProperties(SerializedProperty[] props)
    {
        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = props;
        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Universal Render Pipeline/Lit";
        form.m_PropInfo = propInfo;
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.m_ParsedForm = form;
        shader.version = [6000, 3, 0];
        return shader;
    }

    private static Texture2D CreateSyntheticTexture2D(
        string name,
        int width,
        int height,
        TextureFormat format,
        byte[] data,
        int colorSpace)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_TextureFormat = format;
        tex.m_ColorSpace = colorSpace;
        tex.version = [6000, 3, 0];
        tex.platform = BuildTarget.StandaloneWindows64;
        var settings = (GLTextureSettings)RuntimeHelpers.GetUninitializedObject(typeof(GLTextureSettings));
        settings.m_FilterMode = 1;
        settings.m_WrapMode = 0;
        settings.m_Aniso = 1;
        settings.m_MipBias = 0f;
        tex.m_TextureSettings = settings;
        tex.image_data = new ResourceReader(data);
        return tex;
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
        IReadOnlyList<ShaderPreviewSubShader> subShaders) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NVector4> Values { get; } = new Dictionary<string, NVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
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
}
