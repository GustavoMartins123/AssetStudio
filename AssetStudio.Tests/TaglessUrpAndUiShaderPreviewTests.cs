#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class TaglessUrpAndUiShaderPreviewTests
{
    private static readonly NVector4 ExpectedUnclippedRect = new(-32767f, -32767f, 32767f, 32767f);
    private static readonly ShaderPreviewLight DefaultLight = new(NVector3.Normalize(new NVector3(-0.4f, 0.7f, 0.5f)), new NVector3(0.9f, 0.85f, 0.8f));

    [Fact]
    public void BuiltInProvider_ResolvesUiRectMask2DUniformsAndUnclippedRectDefaults()
    {
        var scene = CreateMinimalScene("UI/Default", RenderPipelineKind.BuiltIn, BuiltInRenderPipelineProvider.Instance);
        var draw = (ShaderPreviewDraw)scene.Operations[0];
        var ctx = new PipelineUniformContext(scene, draw, NMatrix.Identity, NMatrix.Identity, new NVector3(0, 0, -4), 256, 0f, 0f, null, null, null);

        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("_UIMaskSoftnessX", 1, 0, ctx, out var softnessX));
        Assert.Equal(NVector4.Zero, softnessX);

        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("_UIMaskSoftnessY", 1, 0, ctx, out var softnessY));
        Assert.Equal(NVector4.Zero, softnessY);

        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("_UIVertexColorAlwaysGammaSpace", 1, 0, ctx, out var gammaSpace));
        Assert.Equal(NVector4.Zero, gammaSpace);

        Assert.True(BuiltInRenderPipelineProvider.Instance.TryResolveVector("_ClipRect", 1, 0, ctx, out var clipRect));
        Assert.Equal(ExpectedUnclippedRect, clipRect);
    }

    [Fact]
    public void BuiltInConfigureInitialValues_AndTextMeshProSetDrawProperties_ProvideUiMaskDefaultsWithoutOverwritingMaterialValues()
    {
        var pass = CreateEmptyPass("UI", "Always");
        var subShader = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);
        var reader = new SyntheticReader("UI/Default", [subShader]);

        var builtInValues = new Dictionary<string, NVector4>(StringComparer.Ordinal);
        BuiltInRenderPipelineProvider.Instance.ConfigureInitialValues(reader, subShader, material: null, builtInValues);
        Assert.Equal(NVector4.Zero, builtInValues["_UIMaskSoftnessX"]);
        Assert.Equal(NVector4.Zero, builtInValues["_UIMaskSoftnessY"]);
        Assert.Equal(ExpectedUnclippedRect, builtInValues["_ClipRect"]);

        var customClip = new NVector4(-10f, -20f, 100f, 200f);
        var customSoftness = new NVector4(4f, 0f, 0f, 0f);
        var preservedBuiltInValues = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_UIMaskSoftnessX"] = customSoftness,
            ["_ClipRect"] = customClip
        };
        BuiltInRenderPipelineProvider.Instance.ConfigureInitialValues(reader, subShader, material: null, preservedBuiltInValues);
        Assert.Equal(customSoftness, preservedBuiltInValues["_UIMaskSoftnessX"]);
        Assert.Equal(NVector4.Zero, preservedBuiltInValues["_UIMaskSoftnessY"]);
        Assert.Equal(customClip, preservedBuiltInValues["_ClipRect"]);

        var tmpValues = new Dictionary<string, NVector4>(StringComparer.Ordinal);
        TextMeshProShaderPreview.SetDrawProperties(tmpValues);
        Assert.Equal(NVector4.Zero, tmpValues["_UIMaskSoftnessX"]);
        Assert.Equal(NVector4.Zero, tmpValues["_UIMaskSoftnessY"]);
        Assert.Equal(NVector4.Zero, tmpValues["_MaskSoftnessX"]);
        Assert.Equal(NVector4.Zero, tmpValues["_MaskSoftnessY"]);
        Assert.Equal(ExpectedUnclippedRect, tmpValues["_ClipRect"]);

        var preservedTmpValues = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_UIMaskSoftnessY"] = customSoftness,
            ["_ClipRect"] = customClip
        };
        TextMeshProShaderPreview.SetDrawProperties(preservedTmpValues);
        Assert.Equal(NVector4.Zero, preservedTmpValues["_UIMaskSoftnessX"]);
        Assert.Equal(customSoftness, preservedTmpValues["_UIMaskSoftnessY"]);
        Assert.Equal(customClip, preservedTmpValues["_ClipRect"]);
    }

    [Theory]
    [InlineData("UI/Default", false)]
    [InlineData("UI/AddWithTexture", false)]
    [InlineData("TextMeshPro/Distance Field", true)]
    public void BuiltInUiAndTextMeshProShaders_BindRectMask2DScalarAndVectorUniformsWithoutFailure(
        string shaderName,
        bool expectTextGeometry)
    {
        var expectedGeometry = expectTextGeometry ? ShaderPreviewGeometry.Text : ShaderPreviewGeometry.Plane;
        var uiGlobals = new ShaderPreviewBuffer("$Globals", Slot: 0, Size: 32,
        [
            new ShaderPreviewParameter("_UIMaskSoftnessX", Type: 0, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 0),
            new ShaderPreviewParameter("_UIMaskSoftnessY", Type: 0, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 4),
            new ShaderPreviewParameter("_UIVertexColorAlwaysGammaSpace", Type: 2, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 8),
            new ShaderPreviewParameter("_ClipRect", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16)
        ]);
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [uiGlobals], []);
        var pass = new SyntheticPass("Default", "Always", [([], stage)], [([], stage)]) { HasLightModeTag = false };
        var subShader = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);
        var reader = new SyntheticReader(shaderName, [subShader]);

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.BuiltIn, scene.PipelineKind);
        Assert.Equal(expectedGeometry, scene.Geometry);

        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        var bytes = ShaderPreviewService.BindConstants(
            scene, draw, uiGlobals, NMatrix.Identity, NMatrix.Identity, new NVector3(0, 0, -4),
            256, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, null);
        var floats = MemoryMarshal.Cast<byte, float>(bytes).ToArray();

        Assert.Equal(0f, floats[0]);
        Assert.Equal(0f, floats[1]);
        Assert.Equal(0f, floats[2]);
        Assert.Equal(-32767f, floats[4]);
        Assert.Equal(-32767f, floats[5]);
        Assert.Equal(32767f, floats[6]);
        Assert.Equal(32767f, floats[7]);
    }

    [Fact]
    public void RenderPipelineDetector_TaglessShaderWithUnityPerMaterialAndGlobalMipBias_DetectsAsUrpAndBindsCleanly()
    {
        var perCamera = new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 80,
        [
            new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0),
            new ShaderPreviewParameter("_GlobalMipBias", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64)
        ]);
        var perMaterial = new ShaderPreviewBuffer("UnityPerMaterial", Slot: 1, Size: 16,
        [
            new ShaderPreviewParameter("_BaseColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var vertexStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [perCamera], []);
        var pixelStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [perCamera, perMaterial], []);
        var pass = new SyntheticPass("ForwardLit", "Always", [([], vertexStage)], [([], pixelStage)]) { HasLightModeTag = false };
        var subShader = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);
        var reader = new SyntheticReader("Custom/TaglessCloud", [subShader]);

        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(reader));

        var scene = ShaderPreviewService.PrepareFromReader(reader);
        Assert.Equal(RenderPipelineKind.Urp, scene.PipelineKind);
        Assert.True(scene.UniversalPipeline);
        Assert.Same(UrpRenderPipelineProvider.Instance, scene.PipelineProvider);

        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        var bytes = ShaderPreviewService.BindConstants(
            scene, draw, perCamera, NMatrix.Identity, NMatrix.Identity, new NVector3(0, 0, -4),
            256, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, null);
        var floats = MemoryMarshal.Cast<byte, float>(bytes).ToArray();
        Assert.Equal(0f, floats[16]);
        Assert.Equal(1f, floats[17]);
    }

    [Theory]
    [InlineData("_MainLightPosition", "$Globals")]
    [InlineData("_AdditionalLightsCount", "$Globals")]
    [InlineData("_MainLightShadowParams", "LightShadows")]
    public void RenderPipelineDetector_TaglessShaderWithUrpGlobalOrShadowBuffer_DetectsAsUrp(string parameterName, string bufferName)
    {
        var perMaterial = new ShaderPreviewBuffer("UnityPerMaterial", Slot: 0, Size: 16,
        [
            new ShaderPreviewParameter("_Tint", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var urpBuffer = new ShaderPreviewBuffer(bufferName, Slot: 1, Size: 16,
        [
            new ShaderPreviewParameter(parameterName, Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [perMaterial, urpBuffer], []);
        var pass = new SyntheticPass("Main", "Always", [([], stage)], [([], stage)]) { HasLightModeTag = false };
        var subShader = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);
        var reader = new SyntheticReader("Custom/TaglessUrpSurface", [subShader]);

        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(reader));
    }

    [Fact]
    public void RenderPipelineDetector_NeverMisclassifiesHdrpOrPlainBuiltInShadersAsUrp()
    {
        // 1. Tagless HDRP shader declaring ShaderVariablesGlobal + UnityPerMaterial + _GlobalMipBias stays Hdrp.
        var hdrpGlobals = new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 16,
        [
            new ShaderPreviewParameter("_GlobalMipBias", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var perMaterial = new ShaderPreviewBuffer("UnityPerMaterial", Slot: 1, Size: 16,
        [
            new ShaderPreviewParameter("_BaseColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var hdrpStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [hdrpGlobals, perMaterial], []);
        var hdrpPass = new SyntheticPass("Unlit", "Always", [([], hdrpStage)], [([], hdrpStage)]) { HasLightModeTag = false };
        var taglessHdrpSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [hdrpPass]);
        var taglessHdrpReader = new SyntheticReader("Custom/TaglessHdSurface", [taglessHdrpSub]);

        Assert.Equal(RenderPipelineKind.Hdrp, RenderPipelineDetector.Detect(taglessHdrpReader));
        Assert.Equal(RenderPipelineKind.Hdrp, RenderPipelineDetector.Detect(taglessHdrpReader, fallbackPipelineHint: RenderPipelineKind.Urp));

        // 2. Explicitly tagged HDRP shader stays Hdrp even with URP fallback hint.
        var taggedHdrpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [hdrpPass]);
        var taggedHdrpReader = new SyntheticReader("Custom/ExplicitHdrp", [taggedHdrpSub]);

        Assert.Equal(RenderPipelineKind.Hdrp, RenderPipelineDetector.Detect(taggedHdrpReader));
        Assert.Equal(RenderPipelineKind.Hdrp, RenderPipelineDetector.Detect(taggedHdrpReader, fallbackPipelineHint: RenderPipelineKind.Urp));

        // 3. Plain Built-in shader stays BuiltIn without hint.
        var builtInGlobals = new ShaderPreviewBuffer("$Globals", Slot: 0, Size: 16,
        [
            new ShaderPreviewParameter("_Color", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var builtInStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [builtInGlobals], []);
        var builtInPass = new SyntheticPass("Unlit", "Always", [([], builtInStage)], [([], builtInStage)]) { HasLightModeTag = false };
        var builtInSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [builtInPass]);
        var builtInReader = new SyntheticReader("Unlit/Color", [builtInSub]);

        Assert.Equal(RenderPipelineKind.BuiltIn, RenderPipelineDetector.Detect(builtInReader));

        // 4. Built-in ForwardBase shader stays BuiltIn even with URP fallback hint.
        var forwardBasePass = new SyntheticPass("FORWARD", "ForwardBase", [([], builtInStage)], [([], builtInStage)]) { HasLightModeTag = true };
        var forwardBaseSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [forwardBasePass]);
        var forwardBaseReader = new SyntheticReader("Standard", [forwardBaseSub]);

        Assert.Equal(RenderPipelineKind.BuiltIn, RenderPipelineDetector.Detect(forwardBaseReader, fallbackPipelineHint: RenderPipelineKind.Urp));

        // 5. Explicit BuiltIn RenderPipeline tag is never overridden by URP fallback hint.
        var explicitBuiltInSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "BuiltIn" },
            "",
            [builtInPass]);
        var explicitBuiltInReader = new SyntheticReader("Custom/ExplicitBuiltIn", [explicitBuiltInSub]);

        Assert.Equal(RenderPipelineKind.BuiltIn, RenderPipelineDetector.Detect(explicitBuiltInReader, fallbackPipelineHint: RenderPipelineKind.Urp));
    }

    [Fact]
    public void ProjectUrpHint_EnablesUrpResolutionForTaglessCustomSkybox_WithoutOverridingExplicitHdrpTag()
    {
        var skyGlobals = new ShaderPreviewBuffer("$Globals", Slot: 0, Size: 16,
        [
            new ShaderPreviewParameter("_AtmosphereScatteringFogColorDirect", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
        ]);
        var skyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [skyGlobals], []);
        var skyPass = new SyntheticPass("Skybox", "Always", [([], skyStage)], [([], skyStage)]) { HasLightModeTag = false };
        var skySub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PreviewType"] = "Skybox",
                ["Queue"] = "Background",
                ["RenderType"] = "Background"
            },
            "",
            [skyPass]);
        var skyReader = new SyntheticReader("Custom/CustomSkybox", [skySub]);

        // Without project hint, tagless skybox without SRP CBuffers stays BuiltIn and rejects unknown scene globals.
        var builtInScene = ShaderPreviewService.PrepareFromReader(skyReader);
        Assert.Equal(RenderPipelineKind.BuiltIn, builtInScene.PipelineKind);
        Assert.False(builtInScene.UniversalPipeline);
        var builtInDraw = Assert.Single(builtInScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Throws<NotSupportedException>(() => ShaderPreviewService.BindConstants(
            builtInScene, builtInDraw, skyGlobals, NMatrix.Identity, NMatrix.Identity, new NVector3(0, 0, -4),
            256, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, null));

        // With URP project hint, tagless skybox resolves via URP and binds custom atmosphere globals cleanly.
        var urpScene = ShaderPreviewService.PrepareFromReader(skyReader, fallbackPipelineHint: RenderPipelineKind.Urp);
        Assert.Equal(RenderPipelineKind.Urp, urpScene.PipelineKind);
        Assert.True(urpScene.UniversalPipeline);
        Assert.Equal(ShaderPreviewGeometry.Skybox, urpScene.Geometry);
        Assert.Same(UrpRenderPipelineProvider.Instance, urpScene.PipelineProvider);
        var urpDraw = Assert.Single(urpScene.Operations.OfType<ShaderPreviewDraw>());
        var bound = ShaderPreviewService.BindConstants(
            urpScene, urpDraw, skyGlobals, NMatrix.Identity, NMatrix.Identity, new NVector3(0, 0, -4),
            256, new HashSet<string>(StringComparer.Ordinal), 0f, 0f, null, null, null, null, null);
        Assert.Equal(16, bound.Length);

        // Explicit HDRP tag must NOT be overridden even when URP project hint is passed.
        var hdrpStage = new ShaderPreviewStage("DXBC"u8.ToArray(),
        [
            new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 0, Size: 16,
            [
                new ShaderPreviewParameter("_ScreenSize", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)
            ])
        ], []);
        var hdrpPass = new SyntheticPass("ForwardOnly", "ForwardOnly", [([], hdrpStage)], [([], hdrpStage)]) { HasLightModeTag = true };
        var hdrpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [hdrpPass]);
        var hdrpReader = new SyntheticReader("Custom/ExplicitHdrpSkybox", [hdrpSub]);

        var hdrpScene = ShaderPreviewService.PrepareFromReader(hdrpReader, fallbackPipelineHint: RenderPipelineKind.Urp);
        Assert.Equal(RenderPipelineKind.Hdrp, hdrpScene.PipelineKind);
        Assert.False(hdrpScene.UniversalPipeline);
        Assert.Same(HdrpRenderPipelineProvider.Instance, hdrpScene.PipelineProvider);
    }

    [Theory]
    [InlineData("URP", true, RenderPipelineKind.Urp)]
    [InlineData("URP \u00B7 Universal Renderer", true, RenderPipelineKind.Urp)]
    [InlineData("URP \u00B7 2D Renderer", true, RenderPipelineKind.Urp)]
    [InlineData("LWRP", true, RenderPipelineKind.Urp)]
    [InlineData("HDRP", true, RenderPipelineKind.Hdrp)]
    [InlineData("Built-in", true, RenderPipelineKind.BuiltIn)]
    [InlineData("Custom SRP (MyPipeline)", true, RenderPipelineKind.CustomSrp)]
    [InlineData("Unknown", false, RenderPipelineKind.BuiltIn)]
    [InlineData("", false, RenderPipelineKind.BuiltIn)]
    [InlineData(null, false, RenderPipelineKind.BuiltIn)]
    public void TryParseProjectPipelineHint_ParsesDetectedProjectPipelineLabels(
        string? label,
        bool expectedParsed,
        RenderPipelineKind expectedKind)
    {
        bool parsed = RenderPipelineDetector.TryParseProjectPipelineHint(label, out var actualKind);
        Assert.Equal(expectedParsed, parsed);
        if (expectedParsed)
        {
            Assert.Equal(expectedKind, actualKind);
        }
    }

    [Fact]
    public void RenderPipelineDetector_RecognizesHiddenUrpAndHdrpShaderNames()
    {
        var pass = CreateEmptyPass("Pass", "Always");
        var subShader = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);

        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(subShader, "Hidden/Universal Render Pipeline/Terrain/Lit (Basemap Gen)"));
        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(subShader, "Hidden/Universal Render Pipeline/CameraMotionVectors"));
        Assert.Equal(RenderPipelineKind.Hdrp, RenderPipelineDetector.Detect(subShader, "Hidden/HDRP/Sky/PhysicallyBasedSky"));
    }

    private static ShaderPreviewScene CreateMinimalScene(string shaderName, RenderPipelineKind kind, IRenderPipelineProvider provider)
    {
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var pass = new LegacyShaderPreviewPass(shaderName, "Main", "Always", [], new ShaderPreviewState(), stage, stage);
        var draw = new ShaderPreviewDraw(pass, DefaultLight);
        return new ShaderPreviewScene(
            shaderName,
            ShaderPreviewGeometry.Plane,
            false,
            [draw],
            new NVector3(0.05f),
            [DefaultLight],
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            PipelineKind = kind,
            PipelineProvider = provider,
            UniversalPipeline = kind == RenderPipelineKind.Urp
        };
    }

    private static SyntheticPass CreateEmptyPass(string name, string lightMode)
    {
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        return new SyntheticPass(name, lightMode, [([], stage)], [([], stage)]) { HasLightModeTag = false };
    }

    private sealed record SyntheticPass(
        string PassName,
        string Mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public ShaderPreviewState State { get; init; } = new();
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SyntheticReader : ShaderPreviewReader
    {
        private readonly Dictionary<string, NVector4> _values;

        internal SyntheticReader(
            string name,
            IReadOnlyList<ShaderPreviewSubShader> subShaders,
            Dictionary<string, NVector4>? values = null)
        {
            Name = name;
            SubShaders = subShaders;
            _values = values ?? new Dictionary<string, NVector4>(StringComparer.Ordinal);
        }

        public override string Name { get; }
        public override IReadOnlyDictionary<string, NVector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPass def)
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
            IReadOnlyDictionary<string, NVector4> values)
        {
            if (pass is not SyntheticPass def)
            {
                throw new NotSupportedException("Expected SyntheticPass.");
            }
            var vMatch = MatchVariants(def.VertexVariants, v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var mergedKeywords = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage);
        }
    }
}
