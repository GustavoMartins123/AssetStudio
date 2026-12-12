using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Models;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct PackedBuiltInVertexLights(
    NumericsVector4 LightPosX0,
    NumericsVector4 LightPosY0,
    NumericsVector4 LightPosZ0,
    NumericsVector4 LightAtten0,
    NumericsVector4 LightColor0,
    NumericsVector4 LightColor1,
    NumericsVector4 LightColor2,
    NumericsVector4 LightColor3,
    int Count)
{
    internal NumericsVector4[] LightColors => [LightColor0, LightColor1, LightColor2, LightColor3];
}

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
            sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasGraphicsProgram));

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
            // Unity 5.x-2019.4 legacy deferred light-prepass (PrepassFinal) and lightmapped VertexLit
            // (VertexLMRGBM / VertexLM) shaders without a ForwardBase/Always/Vertex color pass.
            bool hasStandardColorPass = hasForwardBase || allPasses.Any(p => IsMode(p, "Always") || IsMode(p, "Vertex"));
            if (!hasStandardColorPass &&
                (IsMode(pass, "PrepassFinal") || IsMode(pass, "VertexLMRGBM") || IsMode(pass, "VertexLM")))
            {
                isColorMode = true;
            }
            else
            {
                return false;
            }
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
        // Unity 2020+ UI/TMP RectMask2D and CanvasRenderer unclipped defaults when absent.
        values.TryAdd("_UIMaskSoftnessX", NumericsVector4.Zero);
        values.TryAdd("_UIMaskSoftnessY", NumericsVector4.Zero);
        values.TryAdd("_UIVertexColorAlwaysGammaSpace", NumericsVector4.Zero);
        values.TryAdd("_ClipRect", TextMeshProShaderPreview.DefaultUnclippedRect);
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
        if (dimension == ShaderPreviewTextureDimension.Texture2D)
        {
            return name switch
            {
                "_ShadowMapTexture" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "unity_Lightmap" or "unity_DynamicLightmap" => SoftUniformDefaults.CreateLinearSolid2D(ambientLinear),
                "unity_LightmapInd" or "unity_DynamicDirectionality" => SoftUniformDefaults.CreateSolid2D([128, 128, 128, 128]),
                "unity_ShadowMask" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_LightTexture0" or "_LightTextureB0" => CreatePointLightAttenuationLut(),
                "_LightBuffer" => SoftUniformDefaults.CreateSolid2D([128, 128, 128, 128]),
                "_CameraDepthNormalsTexture" or "_CameraNormalsTexture" => SoftUniformDefaults.CreateSolid2D([128, 128, 255, 255]),
                "_CameraOpaqueTexture" or "_GrabTexture" => SoftUniformDefaults.CreateLinearSolid2D(ambientLinear),
                _ => null
            };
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
        if (arraySize == 4 && name == "unity_WorldToShadow")
        {
            value = default;
            return true;
        }
        if (arraySize == 2 && (uint)element < 2u)
        {
            switch (name)
            {
                case "unity_StereoMatrixP":
                    value = ctx.Projection;
                    return true;
                case "unity_StereoMatrixV":
                    value = ctx.View;
                    return true;
                case "unity_StereoMatrixInvV":
                    value = PipelineUniformContext.SafeInverse(ctx.View);
                    return true;
                case "unity_StereoMatrixVP":
                    value = ctx.View * ctx.Projection;
                    return true;
                case "unity_StereoCameraProjection":
                    value = BuiltInLightingPreview.DepthProjection(ctx.Projection, ctx.Scene.SerializedShader);
                    return true;
                case "unity_StereoCameraInvProjection":
                    value = PipelineUniformContext.SafeInverse(BuiltInLightingPreview.DepthProjection(ctx.Projection, ctx.Scene.SerializedShader));
                    return true;
                case "unity_StereoWorldToCamera":
                    value = ctx.View * NumericsMatrix4x4.CreateScale(1f, 1f, -1f);
                    return true;
                case "unity_StereoCameraToWorld":
                    value = NumericsMatrix4x4.CreateScale(1f, 1f, -1f) * PipelineUniformContext.SafeInverse(ctx.View);
                    return true;
            }
        }
        if (arraySize != 1)
        {
            value = default;
            return false;
        }

        // Built-in matrices across Unity 5.6-7000.x complementing ShaderPreviewService's built-in switch.
        switch (name)
        {
            case "glstate_matrix_transpose_modelview0":
                value = NumericsMatrix4x4.Transpose(ctx.View);
                return true;
            case "unity_CameraProjection":
                value = BuiltInLightingPreview.DepthProjection(ctx.Projection, ctx.Scene.SerializedShader);
                return true;
            case "unity_CameraInvProjection":
                value = PipelineUniformContext.SafeInverse(BuiltInLightingPreview.DepthProjection(ctx.Projection, ctx.Scene.SerializedShader));
                return true;
            case "unity_WorldToCamera":
            case "_WorldToCamera":
                value = ctx.View * NumericsMatrix4x4.CreateScale(1f, 1f, -1f);
                return true;
            case "unity_CameraToWorld":
            case "_CameraToWorld":
                value = NumericsMatrix4x4.CreateScale(1f, 1f, -1f) * PipelineUniformContext.SafeInverse(ctx.View);
                return true;
            case "unity_MatrixInvVP":
                value = PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
                return true;
            case "unity_MatrixInvP":
                value = PipelineUniformContext.SafeInverse(ctx.Projection);
                return true;
            case "unity_World2Shadow0":
            case "unity_World2Shadow1":
            case "unity_World2Shadow2":
            case "unity_World2Shadow3":
            case "_World2Shadow":
            case "unity_World2Shadow":
                value = default;
                return true;
            case "unity_MatrixPreviousM":
            case "unity_MatrixPreviousMI":
            case "unity_WorldToLight":
            case "unity_ShadowToWorld":
            case "_LightMatrix0":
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
        if (name == "unity_ShadowSplitSpheres" && arraySize == 4 && (uint)element < 4u)
        {
            value = NumericsVector4.Zero;
            return true;
        }
        if (name == "unity_CameraWorldClipPlanes" && arraySize == 6)
        {
            value = NumericsVector4.Zero;
            return true;
        }
        if (name == "unity_SpotDirection" && arraySize == 8 && (uint)element < 8u)
        {
            // Unity's documented default for non-spot vertex lights in UnityShaderVariables.cginc.
            value = new NumericsVector4(0f, 0f, 1f, 0f);
            return true;
        }
        if (arraySize == 2 && (uint)element < 2u)
        {
            switch (name)
            {
                case "unity_StereoWorldSpaceCameraPos":
                    value = new NumericsVector4(ctx.Eye, 1f);
                    return true;
                case "unity_StereoScaleOffset":
                    value = new NumericsVector4(1f, 1f, 0f, 0f);
                    return true;
                case "unity_StereoEyeIndices":
                    value = element == 0 ? NumericsVector4.Zero : NumericsVector4.UnitX;
                    return true;
            }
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
                value = PipelineUniformContext.OrthographicParameters(ctx.Projection);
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
            case "unity_LightShadowBias":
                value = new NumericsVector4(0.005f, 1f, 0.01f, 0f);
                return true;
            case "_LightShadowData":
                // Unshadowed fallback when lighting == null in Scene 3D (x = 1 - shadowStrength).
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;
            case "unity_ShadowFadeCenterAndType":
            case "unity_LightmapFade":
            case "unity_ShadowSplitSqRadii":
            case "unity_HalfStereoSeparation":
            case "_LightProjectionParams":
            case "unity_4LightPosX0":
            case "unity_4LightPosY0":
            case "unity_4LightPosZ0":
            case "unity_4LightAtten0":
            case "unity_LightColor0":
            case "unity_LightColor1":
            case "unity_LightColor2":
            case "unity_LightColor3":
                value = NumericsVector4.Zero;
                return true;
            case "unity_ShadowColor":
                // Unity's default RenderSettings.subtractiveShadowColor (5.6-2019.4 mixed lighting).
                value = new NumericsVector4(0.42f, 0.478f, 0.627f, 1f);
                return true;
            case "_LightPositionRange":
                value = new NumericsVector4(0f, 0f, 0f, 0.1f);
                return true;
            case "unity_StereoScaleOffset":
                value = new NumericsVector4(1f, 1f, 0f, 0f);
                return true;
            case "_LightSplitsNear":
                value = new NumericsVector4(ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, ShaderPreviewCamera.Far, ShaderPreviewCamera.Far);
                return true;
            case "_LightSplitsFar":
                value = new NumericsVector4(ShaderPreviewCamera.Far, 0f, 0f, 0f);
                return true;
            case "unity_Lightmap_HDR":
            case "unity_DynamicLightmap_HDR":
                value = new NumericsVector4(1f, 1f, 0f, 0f);
                return true;
            case "_UIMaskSoftnessX":
            case "_UIMaskSoftnessY":
            case "_UIVertexColorAlwaysGammaSpace":
                value = NumericsVector4.Zero;
                return true;
            case "_ClipRect":
                value = TextMeshProShaderPreview.DefaultUnclippedRect;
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

    /// <summary>
    /// Packs up to 4 highest-influence active Point/Spot lights (RH -> Unity LH) into Built-in
    /// <c>ForwardBase</c> (<c>VERTEXLIGHT_ON</c>) registers: <c>unity_4LightPosX0/Y0/Z0</c>,
    /// <c>unity_4LightAtten0</c> (<c>25 / range^2</c>), and <c>unity_LightColor[0..3]</c>.
    /// </summary>
    internal static PackedBuiltInVertexLights PackVertexLights(
        IReadOnlyList<Scene3DLightInfo>? additionalLights,
        NumericsVector3 worldCenterLH,
        bool linearColorSpace = false)
    {
        if (additionalLights is null or { Count: 0 })
        {
            return new PackedBuiltInVertexLights(
                NumericsVector4.Zero, NumericsVector4.Zero, NumericsVector4.Zero, NumericsVector4.Zero,
                NumericsVector4.Zero, NumericsVector4.Zero, NumericsVector4.Zero, NumericsVector4.Zero,
                Count: 0);
        }

        const int maxLights = 4;
        Span<int> selected = stackalloc int[maxLights];
        Span<float> scores = stackalloc float[maxLights];
        int filled = 0;

        for (int i = 0; i < additionalLights.Count; i++)
        {
            var light = additionalLights[i];
            if (light == null
                || !light.IsEnabled
                || light.Kind is not (LightType.Point or LightType.Spot)
                || !float.IsFinite(light.Intensity)
                || light.Intensity <= 1e-5f)
            {
                continue;
            }

            var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
            float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
            float distSq = NumericsVector3.DistanceSquared(worldCenterLH, posLH);
            float atten = 1f / (1f + distSq * (25f / (range * range)));
            var rgb = light.EffectiveColorRgb;
            float lum = MathF.Max(0f, 0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z) * Math.Clamp(light.Intensity, 0f, 64f);
            float score = lum * atten;

            if (filled < maxLights)
            {
                int insertAt = filled++;
                while (insertAt > 0 && scores[insertAt - 1] < score)
                {
                    scores[insertAt] = scores[insertAt - 1];
                    selected[insertAt] = selected[insertAt - 1];
                    insertAt--;
                }
                scores[insertAt] = score;
                selected[insertAt] = i;
            }
            else if (score > scores[maxLights - 1])
            {
                int insertAt = maxLights - 1;
                while (insertAt > 0 && scores[insertAt - 1] < score)
                {
                    scores[insertAt] = scores[insertAt - 1];
                    selected[insertAt] = selected[insertAt - 1];
                    insertAt--;
                }
                scores[insertAt] = score;
                selected[insertAt] = i;
            }
        }

        Span<float> posX = stackalloc float[maxLights];
        Span<float> posY = stackalloc float[maxLights];
        Span<float> posZ = stackalloc float[maxLights];
        Span<float> atten0 = stackalloc float[maxLights];
        Span<NumericsVector4> colors = stackalloc NumericsVector4[maxLights];

        for (int slot = 0; slot < filled; slot++)
        {
            var light = additionalLights[selected[slot]];
            var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
            float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
            float intensity = Math.Clamp(light.Intensity, 0f, 64f);
            var rawRgb = light.EffectiveColorRgb;
            var rgb = linearColorSpace
                ? new NumericsVector3(
                    SoftUniformDefaults.SrgbToLinear(rawRgb.X),
                    SoftUniformDefaults.SrgbToLinear(rawRgb.Y),
                    SoftUniformDefaults.SrgbToLinear(rawRgb.Z))
                : rawRgb;

            posX[slot] = posLH.X;
            posY[slot] = posLH.Y;
            posZ[slot] = posLH.Z;
            atten0[slot] = 25f / (range * range);
            colors[slot] = new NumericsVector4(rgb * intensity, 1f);
        }

        return new PackedBuiltInVertexLights(
            LightPosX0: new NumericsVector4(posX[0], posX[1], posX[2], posX[3]),
            LightPosY0: new NumericsVector4(posY[0], posY[1], posY[2], posY[3]),
            LightPosZ0: new NumericsVector4(posZ[0], posZ[1], posZ[2], posZ[3]),
            LightAtten0: new NumericsVector4(atten0[0], atten0[1], atten0[2], atten0[3]),
            LightColor0: colors[0],
            LightColor1: colors[1],
            LightColor2: colors[2],
            LightColor3: colors[3],
            Count: filled);
    }

    /// <summary>
    /// Builds Unity's <c>unity_WorldToLight</c> transform for a Built-in <c>ForwardAdd</c> punctual light pass.
    /// </summary>
    internal static NumericsMatrix4x4 BuildWorldToLightMatrix(Scene3DLightInfo light)
    {
        ArgumentNullException.ThrowIfNull(light);
        if (light.Kind == LightType.Directional)
        {
            return NumericsMatrix4x4.Identity;
        }

        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
        float invRange = 1f / range;
        return NumericsMatrix4x4.CreateTranslation(-posLH) * NumericsMatrix4x4.CreateScale(invRange);
    }

    /// <summary>
    /// Computes Unity's Built-in <c>unity_Lightmap_HDR</c> decode instructions matching
    /// <c>DecodeLightmapRGBM</c> / <c>DecodeLightmapDoubleLDR</c> across Unity 5.6-2019.4+
    /// (RGBM Linear: 5^2.2 = 34.493242, exp 2.2; RGBM Gamma: 5.0, exp 1.0;
    /// dLDR Linear: 2^2.2 = 4.5947938, exp 1.0; dLDR Gamma: 2.0, exp 1.0).
    /// </summary>
    internal static NumericsVector4 ComputeLightmapDecodeInstructions(bool isRgbM, bool linearColorSpace)
    {
        if (isRgbM)
        {
            return linearColorSpace
                ? new NumericsVector4(34.493242f, 2.2f, 0f, 0f)
                : new NumericsVector4(5.0f, 1.0f, 0f, 0f);
        }
        return linearColorSpace
            ? new NumericsVector4(4.5947938f, 1.0f, 0f, 0f)
            : new NumericsVector4(2.0f, 1.0f, 0f, 0f);
    }

    private static ShaderPreviewTexture CreatePointLightAttenuationLut()
    {
        const int width = 64;
        var pixels = new byte[width * 4];
        for (int i = 0; i < width; i++)
        {
            float distSqNorm = i / (float)(width - 1);
            float atten = i == width - 1
                ? 0f
                : Math.Clamp((1f / (1f + 25f * distSqNorm)) * (1f - distSqNorm * distSqNorm), 0f, 1f);
            byte value = (byte)Math.Clamp(MathF.Round(atten * 255f), 0f, 255f);
            int offset = i * 4;
            pixels[offset + 0] = value;
            pixels[offset + 1] = value;
            pixels[offset + 2] = value;
            pixels[offset + 3] = value;
        }

        return new ShaderPreviewTexture(width, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D)
        {
            AssetCacheKey = "__builtin_point_atten_lut_64"
        };
    }

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsShadowOnly(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass) =>
        IsMode(pass, "Always") && pass.HasGraphicsProgram &&
        reader.GetVariantKeywords(pass, vertex: true)
            .All(keywords => keywords.Contains("SHADOWS_DEPTH") || keywords.Contains("SHADOWS_CUBE"));
}
