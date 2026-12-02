using System;
using System.Collections.Generic;
using System.Linq;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal sealed class BuiltInRenderPipelineProvider : IRenderPipelineProvider
{
    private static readonly string[] BuiltInPreviewKeywords =
    [
        "DIRECTIONAL", "SHADOWS_OFF", "LIGHTMAP_OFF", "DIRLIGHTMAP_OFF", "DYNAMICLIGHTMAP_OFF", "SOFTPARTICLES_OFF"
    ];

    internal static BuiltInRenderPipelineProvider Instance { get; } = new();

    private BuiltInRenderPipelineProvider() { }

    public RenderPipelineKind Kind => RenderPipelineKind.BuiltIn;
    public string DisplayName => "Built-in";
    public int Priority => 100;
    public bool AllowRelaxedKeywordMatching => true;
    public bool AllowSoftUniformFallbacks => false;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        RenderPipelineDetector.Detect(subShader, reader.Name) == RenderPipelineKind.BuiltIn;

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter) =>
        reader.SubShaders.FirstOrDefault(sub =>
            CanHandle(reader, sub) &&
            (shadowFilter == null || sub.Tags.GetValueOrDefault("ShadowmapFilter") == shadowFilter) &&
            sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasDirect3D11));

    public bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount)
    {
        if (pass.Type != PassType.Normal)
        {
            return false;
        }

        bool hasForwardBase = allPasses.Any(p => IsMode(p, "ForwardBase"));
        bool isAdditive = IsMode(pass, "ForwardAdd");
        bool isColorMode = IsMode(pass, "Always") || IsMode(pass, "ForwardBase") || isAdditive || IsMode(pass, "Vertex");
        if (!isColorMode)
        {
            return false;
        }
        if (hasForwardBase && IsMode(pass, "Vertex"))
        {
            return false;
        }
        if (isAdditive && lightCount == 1)
        {
            return false;
        }
        if (IsShadowOnly(reader, pass))
        {
            return false;
        }
        if (lightingPass == BuiltInLightingPass.DeferredLighting &&
            !reader.GetKeywords(pass).Contains("UNITY_HDR_ON", StringComparer.Ordinal))
        {
            return false;
        }
        return true;
    }

    public void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values)
    {
        // Screen-space preview geometry is independent from the game's depth ordering.
        values.TryAdd("unity_GUIZTestMode", new NumericsVector4(8, 0, 0, 0));
    }

    public void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots)
    {
        enabledKeywords.UnionWith(BuiltInPreviewKeywords);
        if (reader is not LegacyShaderPreview)
        {
            enabledKeywords.Add("UNITY_COLORSPACE_GAMMA");
        }
        if (subShader.Tags.TryGetValue("WaterMode", out string? waterMode) &&
            !enabledKeywords.Overlaps(["WATER_REFRACTIVE", "WATER_REFLECTIVE", "WATER_SIMPLE"]))
        {
            enabledKeywords.Add("WATER_" + waterMode.ToUpperInvariant());
        }
        if (!enabledKeywords.Contains("FOG_VOLUME_INSCATTERING_ON"))
        {
            enabledKeywords.Add("FOG_VOLUME_INSCATTERING_OFF");
        }
    }

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube &&
            name is "unity_SpecCube0" or "unity_SpecCube1")
        {
            return SoftUniformDefaults.CreateReflectionProbe(ambientLinear, srgb: false);
        }
        if (dimension == ShaderPreviewTextureDimension.Texture3D && name == "unity_ProbeVolumeSH")
        {
            return SoftUniformDefaults.CreateProbeVolume(ambientLinear);
        }
        if (dimension == ShaderPreviewTextureDimension.Texture2D && name is "_CameraDepthTexture" or "_DepthTex")
        {
            return SoftUniformDefaults.CreateDepthTexture(reversedZ ? 0f : 1f);
        }
        if (dimension == ShaderPreviewTextureDimension.Texture2D && name is "_ClipTex" or "_GUIClipTexture")
        {
            return ShaderPreviewService.CreateClipMask();
        }
        return null;
    }

    public IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights,
        int renderSize) =>
        new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);

    public bool TryResolveMatrix(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsMatrix4x4 value)
    {
        if (arraySize != 1)
        {
            value = default;
            return false;
        }

        // Common modern Built-in matrices (Unity 2021-7000.x) that complement ShaderPreviewService's built-in switch.
        switch (name)
        {
            case "unity_MatrixInvVP":
                value = PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
                return true;
            case "unity_MatrixInvP":
                value = PipelineUniformContext.SafeInverse(ctx.Projection);
                return true;
            case "unity_MatrixPreviousM":
            case "unity_MatrixPreviousMI":
                value = NumericsMatrix4x4.Identity;
                return true;
            default:
                value = default;
                return false;
        }
    }

    public bool TryResolveVector(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsVector4 value)
    {
        if (name == "unity_LightIndices" && arraySize == 2)
        {
            value = element == 0 ? new NumericsVector4(0, 1, 2, 3) : new NumericsVector4(4, 5, 6, 7);
            return true;
        }
        if (name == "unity_CameraWorldClipPlanes" && arraySize == 6)
        {
            value = NumericsVector4.Zero;
            return true;
        }
        if (arraySize != 1)
        {
            value = default;
            return false;
        }

        switch (name)
        {
            case "unity_LODFade":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_RenderingLayer":
                value = new NumericsVector4(1, 0, 0, 0);
                return true;
            case "unity_LightData":
                value = new NumericsVector4(0, Math.Max(0, ctx.Scene.Lights.Count - 1), 1, 0);
                return true;
            case "unity_LightmapST":
            case "unity_DynamicLightmapST":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_FogParams":
                // Exact no-fog factor (1.0) across FOG_LINEAR, FOG_EXP, and FOG_EXP2.
                value = new NumericsVector4(0f, 0f, 0f, 1f);
                return true;
            case "unity_FogColor":
                value = new NumericsVector4(0.18f, 0.18f, 0.18f, 1f);
                return true;
            case "unity_OrthoParams":
                value = NumericsVector4.Zero;
                return true;
            case "unity_MotionVectorsParams":
                value = NumericsVector4.Zero;
                return true;
            case "unity_SpriteColor":
                value = NumericsVector4.One;
                return true;
            case "unity_SpriteFlip":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_StereoEyeIndex":
                value = NumericsVector4.Zero;
                return true;
            case "unity_RendererBounds_Min":
                value = new NumericsVector4(-1, -1, -1, 0);
                return true;
            case "unity_RendererBounds_Max":
                value = new NumericsVector4(1, 1, 1, 0);
                return true;
            case "unity_IndirectSpecColor":
                value = new NumericsVector4(ctx.Scene.AmbientLinear, 1);
                return true;
            default:
                value = default;
                return false;
        }
    }

    public IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values,
        Dictionary<string, ShaderPreviewTexture> textures,
        int renderSize) => operations;

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsShadowOnly(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass) =>
        IsMode(pass, "Always") && pass.HasDirect3D11 &&
        reader.GetVariantKeywords(pass, vertex: true)
            .All(keywords => keywords.Contains("SHADOWS_DEPTH") || keywords.Contains("SHADOWS_CUBE"));
}
