using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AssetStudio.Models;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Rules;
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
    internal const string DeferredResolvePassName = "Built-in Deferred Resolve";

    private static readonly Lazy<(byte[] Vertex, byte[] Pixel)> DeferredResolveBytecode = new(BuildDeferredResolveDxbc);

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
            else if (!hasStandardColorPass &&
                lightingPass == BuiltInLightingPass.None &&
                !allPasses.Any(p => IsMode(p, "PrepassFinal") || IsMode(p, "VertexLMRGBM") || IsMode(p, "VertexLM")) &&
                IsMode(pass, "Deferred"))
            {
                // Unity 5.x-2022.x Built-in deferred-only shaders (GBuffer RT0..RT3, no ForwardBase/Always/Vertex pass).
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
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots) =>
        ConfigureKeywords(reader, subShader, material, enabledKeywords, values, textureSlots, linearColorSpace: false);

    public void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots,
        bool linearColorSpace)
    {
        enabledKeywords.UnionWith(BuiltInPipelineRules.DefaultPreviewKeywords);
        if (reader is not LegacyShaderPreview && !linearColorSpace)
        {
            enabledKeywords.Add("UNITY_COLORSPACE_GAMMA");
        }
        else if (linearColorSpace)
        {
            enabledKeywords.Remove("UNITY_COLORSPACE_GAMMA");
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
        // Deferred-only Built-in shaders write linear emission/GI directly to RT3 when UNITY_HDR_ON is enabled
        // instead of exp2(-emission) LDR log encoding.
        if (BuiltInPipelineRules.IsDeferredOnlySubShader(subShader))
        {
            enabledKeywords.Add("UNITY_HDR_ON");
        }

        InferMaterialKeywords(reader, subShader, material, enabledKeywords, values, textureSlots);
    }

    private static void InferMaterialKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots)
    {
        if (material == null)
        {
            return;
        }

        // Preserve author intent when a material explicitly records m_ValidKeywords.
        if (material.m_ValidKeywords is { Length: > 0 })
        {
            return;
        }

        HashSet<string>? declared = null;
        HashSet<string>? invalid = material.m_InvalidKeywords is { Length: > 0 } inv
            ? new HashSet<string>(inv, StringComparer.Ordinal)
            : null;

        bool IsDeclaredAndAllowed(string keyword)
        {
            if (invalid != null && invalid.Contains(keyword))
            {
                return false;
            }

            declared ??= CollectSubShaderDeclaredKeywords(reader, subShader);
            return declared.Contains(keyword);
        }

        if (!enabledKeywords.Overlaps(BuiltInPipelineRules.SurfaceModeKeywords)
            && values.TryGetValue("_Mode", out var modeVal)
            && float.IsFinite(modeVal.X))
        {
            string? modeKeyword = (int)MathF.Round(modeVal.X) switch
            {
                1 => "_ALPHATEST_ON",
                2 => "_ALPHABLEND_ON",
                3 => "_ALPHAPREMULTIPLY_ON",
                4 => "_ALPHABLEND_ON",
                5 => "_ALPHABLEND_ON",
                6 => "_ALPHAMODULATE_ON",
                _ => null
            };
            if (modeKeyword != null && IsDeclaredAndAllowed(modeKeyword))
            {
                enabledKeywords.Add(modeKeyword);
            }
        }

        bool HasBoundTexture(string slot) =>
            textureSlots.TryGetValue(slot, out var env) && env?.m_Texture != null && !env.m_Texture.IsNull;

        if (HasBoundTexture("_BumpMap") || HasBoundTexture("_Normal0"))
        {
            AddIfAllowed("_NORMALMAP");
        }
        if (HasBoundTexture("_MetallicGlossMap"))
        {
            AddIfAllowed("_METALLICGLOSSMAP");
        }
        if (HasBoundTexture("_SpecGlossMap"))
        {
            AddIfAllowed("_SPECGLOSSMAP");
        }
        if (HasBoundTexture("_ParallaxMap"))
        {
            AddIfAllowed("_PARALLAXMAP");
        }
        bool emissionDisabledByGi = (material.m_LightmapFlags & 4u) != 0;
        bool hasEmissiveGiFlag = (material.m_LightmapFlags & 3u) != 0;
        if (!emissionDisabledByGi
            && (HasBoundTexture("_EmissionMap")
                || (hasEmissiveGiFlag
                    && values.TryGetValue("_EmissionColor", out var em)
                    && (em.X > 1e-4f || em.Y > 1e-4f || em.Z > 1e-4f))))
        {
            AddIfAllowed("_EMISSION");
        }
        if (HasBoundTexture("_DetailAlbedoMap") || HasBoundTexture("_DetailNormalMap"))
        {
            AddIfAllowed("_DETAIL_MULX2");
        }
        if (values.TryGetValue("_SmoothnessTextureChannel", out var smoothChannel) && smoothChannel.X >= 0.5f)
        {
            AddIfAllowed("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
        }
        bool softParticlesEnabled = (values.TryGetValue("_SoftParticlesEnabled", out var softParticles) && softParticles.X >= 0.5f)
            || enabledKeywords.Contains("SOFTPARTICLES_ON");
        if (softParticlesEnabled
            || (values.TryGetValue("_CameraFadingEnabled", out var camFading) && camFading.X >= 0.5f))
        {
            AddIfAllowed("_FADING_ON");
        }
        if (softParticlesEnabled)
        {
            declared ??= CollectSubShaderDeclaredKeywords(reader, subShader);
            bool depthTextureAvailable = HasBoundTexture("_CameraDepthTexture");
            var softAllowed = new HashSet<string>(StringComparer.Ordinal);
            var softKeywords = new HashSet<string>(enabledKeywords, StringComparer.Ordinal);
            BuiltInPipelineRules.ApplySoftParticleKeywords(
                declared,
                softParticlesEnabled: true,
                depthTextureAvailable: depthTextureAvailable,
                softKeywords,
                softAllowed);
            if (!depthTextureAvailable)
            {
                enabledKeywords.Remove("SOFTPARTICLES_ON");
                if (softKeywords.Contains("SOFTPARTICLES_OFF") && (invalid == null || !invalid.Contains("SOFTPARTICLES_OFF")))
                {
                    enabledKeywords.Add("SOFTPARTICLES_OFF");
                }
            }
            else if (softAllowed.Contains("SOFTPARTICLES_ON") && (invalid == null || !invalid.Contains("SOFTPARTICLES_ON")))
            {
                enabledKeywords.Remove("SOFTPARTICLES_OFF");
                enabledKeywords.Add("SOFTPARTICLES_ON");
            }
        }
        if (values.TryGetValue("_ColorMode", out var colorMode) && float.IsFinite(colorMode.X))
        {
            switch ((int)MathF.Round(colorMode.X))
            {
                case 1:
                case 2:
                case 5:
                    AddIfAllowed("_COLORADDSUBDIFF_ON");
                    break;
                case 3:
                    AddIfAllowed("_COLOROVERLAY_ON");
                    break;
                case 4:
                    AddIfAllowed("_COLORCOLOR_ON");
                    break;
            }
        }
        if (HasBoundTexture("_Normal0") || HasBoundTexture("_Normal1") || HasBoundTexture("_Normal2") || HasBoundTexture("_Normal3"))
        {
            AddIfAllowed("_TERRAIN_NORMAL_MAP");
        }
        if (HasBoundTexture("_Mask0") || HasBoundTexture("_MaskMap"))
        {
            AddIfAllowed("_MASKMAP");
        }

        void AddIfAllowed(string keyword)
        {
            if (IsDeclaredAndAllowed(keyword))
            {
                enabledKeywords.Add(keyword);
            }
        }
    }

    private static HashSet<string> CollectSubShaderDeclaredKeywords(ShaderPreviewReader reader, ShaderPreviewSubShader subShader)
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < subShader.Passes.Count; i++)
        {
            var pass = subShader.Passes[i];
            if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
            {
                continue;
            }

            declared.UnionWith(ShaderPassFilter.WithReaderLock(reader, () => reader.GetDeclaredKeywords(pass)));
        }
        return declared;
    }

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ) =>
        TryProvideDefaultTexture(name, dimension, ambientLinear, reversedZ, linearColorSpace: false);

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ,
        bool linearColorSpace)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube &&
            name is "unity_SpecCube0" or "unity_SpecCube1")
        {
            return SoftUniformDefaults.CreateReflectionProbe(ambientLinear, srgb: linearColorSpace);
        }
        if (dimension == ShaderPreviewTextureDimension.Texture3D && name == "_DitherMaskLOD")
        {
            return SoftUniformDefaults.DitherMaskLod.Value;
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
            if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue($"unity_World2Shadow{element}", out value))
            {
                return true;
            }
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
            case "unity_MatrixT_MV":
            {
                var model = ctx.Draw.Matrices != null
                    && (ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out var m)
                        || ctx.Draw.Matrices.TryGetValue("_Object2World", out m))
                    ? m
                    : NumericsMatrix4x4.Identity;
                value = NumericsMatrix4x4.Transpose(model * ctx.View);
                return true;
            }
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
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value))
                {
                    return true;
                }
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
            if (ctx.Draw.TryGetVector(name, arraySize, element, out value)
                || ctx.Scene.Values.TryGetValue($"unity_ShadowSplitSpheres{element}", out value)
                || ctx.Scene.Values.TryGetValue($"_CascadeShadowSplitSpheres{element}", out value))
            {
                return true;
            }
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
            case "unity_AmbientSky":
            {
                var sky = UrpRenderPipelineProvider.ComputeAmbientSky(ctx.Scene.AmbientLinear);
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(sky, 1f)
                    : new NumericsVector4(
                        SoftUniformDefaults.LinearToSrgb(sky.X),
                        SoftUniformDefaults.LinearToSrgb(sky.Y),
                        SoftUniformDefaults.LinearToSrgb(sky.Z),
                        1f);
                return true;
            }
            case "unity_AmbientEquator":
            {
                var eq = UrpRenderPipelineProvider.ComputeAmbientEquator(ctx.Scene.AmbientLinear);
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(eq, 1f)
                    : new NumericsVector4(
                        SoftUniformDefaults.LinearToSrgb(eq.X),
                        SoftUniformDefaults.LinearToSrgb(eq.Y),
                        SoftUniformDefaults.LinearToSrgb(eq.Z),
                        1f);
                return true;
            }
            case "unity_AmbientGround":
            {
                var gnd = UrpRenderPipelineProvider.ComputeAmbientGround(ctx.Scene.AmbientLinear);
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(gnd, 1f)
                    : new NumericsVector4(
                        SoftUniformDefaults.LinearToSrgb(gnd.X),
                        SoftUniformDefaults.LinearToSrgb(gnd.Y),
                        SoftUniformDefaults.LinearToSrgb(gnd.Z),
                        1f);
                return true;
            }
            case "_WorldSpaceCameraPos":
                value = new NumericsVector4(ctx.Eye, 1f);
                return true;
            case "unity_IndirectSpecColor":
            {
                var amb = ctx.Scene.AmbientLinear;
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(amb, 1f)
                    : new NumericsVector4(SoftUniformDefaults.LinearToSrgb(amb.X), SoftUniformDefaults.LinearToSrgb(amb.Y), SoftUniformDefaults.LinearToSrgb(amb.Z), 1f);
                return true;
            }
            case "unity_LightShadowBias":
                value = new NumericsVector4(0.005f, 1f, 0.01f, 0f);
                return true;
            case "_LightShadowData":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                // Unshadowed fallback when lighting == null in Scene 3D (x = 1 - shadowStrength).
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;
            case "unity_ShadowFadeCenterAndType":
            case "unity_ShadowSplitSqRadii":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsVector4.Zero;
                return true;
            case "unity_LightmapFade":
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
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                // Unity's default RenderSettings.subtractiveShadowColor (5.6-2019.4 mixed lighting).
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(
                        SoftUniformDefaults.SrgbToLinear(0.42f),
                        SoftUniformDefaults.SrgbToLinear(0.478f),
                        SoftUniformDefaults.SrgbToLinear(0.627f),
                        1f)
                    : new NumericsVector4(0.42f, 0.478f, 0.627f, 1f);
                return true;
            case "_LightPositionRange":
                value = new NumericsVector4(0f, 0f, 0f, 0.1f);
                return true;
            case "unity_StereoScaleOffset":
                value = new NumericsVector4(1f, 1f, 0f, 0f);
                return true;
            case "_LightSplitsNear":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new NumericsVector4(ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, ShaderPreviewCamera.Far, ShaderPreviewCamera.Far);
                return true;
            case "_LightSplitsFar":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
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
            case "_DirLightColor":
                value = new NumericsVector4(ctx.Draw.Light.Color, 1f);
                return true;
            case "_DirLightDir":
            case "_DirLightDirection":
                value = new NumericsVector4(ctx.Draw.Light.Direction, 0f);
                return true;
            case "_DirLightParams":
                value = NumericsVector4.Zero;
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
        int renderSize)
    {
        var draws = operations.OfType<ShaderPreviewDraw>().ToArray();
        if (draws.Length == 0 || !draws.All(d => d.Pass.LightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase)))
        {
            return operations;
        }

        // Built-in Deferred GBuffer layout: RT0=DiffuseRGB+Occ, RT1=SpecRGB+Smooth, RT2=Normal*0.5+0.5, RT3=Emission/GI.
        var gbuffer0 = new ShaderPreviewRenderTarget("_GBuffer0", renderSize) { Format = PreviewTextureFormat.Rgba8Unorm, ClearColor = new(0.18f, 0.18f, 0.18f, 1f) };
        var gbuffer1 = new ShaderPreviewRenderTarget("_GBuffer1", renderSize) { Format = PreviewTextureFormat.Rgba8Unorm, ClearColor = NumericsVector4.Zero };
        var gbuffer2 = new ShaderPreviewRenderTarget("_GBuffer2", renderSize) { Format = PreviewTextureFormat.Rgba16Float, ClearColor = new(0.5f, 0.5f, 1f, 1f) };
        var gbuffer3 = new ShaderPreviewRenderTarget("_GBuffer3", renderSize) { Format = PreviewTextureFormat.Rgba16Float, ClearColor = NumericsVector4.Zero };

        var updated = new List<ShaderPreviewOperation>(operations.Count + 1);
        foreach (var op in operations)
        {
            if (op is ShaderPreviewDraw draw && draw.Pass.LightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase))
            {
                updated.Add(draw with
                {
                    Output = gbuffer0,
                    AdditionalOutputs = [gbuffer1, gbuffer2, gbuffer3],
                    UseSceneDepthForOutput = true
                });
            }
            else
            {
                updated.Add(op);
            }
        }

        updated.Add(CreateDeferredResolveDraw(reader.Name, lights[0], gbuffer0, gbuffer1, gbuffer2, gbuffer3));
        return updated;
    }

    private static ShaderPreviewDraw CreateDeferredResolveDraw(
        string shaderName,
        ShaderPreviewLight light,
        ShaderPreviewRenderTarget gbuffer0,
        ShaderPreviewRenderTarget gbuffer1,
        ShaderPreviewRenderTarget gbuffer2,
        ShaderPreviewRenderTarget gbuffer3)
    {
        var (vs, ps) = DeferredResolveBytecode.Value;
        var cb = new ShaderPreviewBuffer("BuiltInDeferredResolveGlobals", Slot: 0, Size: 96,
        [
            new ShaderPreviewParameter("_WorldSpaceLightPos0", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),
            new ShaderPreviewParameter("_LightColor0", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16),
            new ShaderPreviewParameter("_WorldSpaceCameraPos", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 32),
            new ShaderPreviewParameter("unity_AmbientSky", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 48),
            new ShaderPreviewParameter("unity_AmbientEquator", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64),
            new ShaderPreviewParameter("unity_AmbientGround", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 80)
        ]);
        var vertexStage = new ShaderPreviewStage(vs, [], []);
        var pixelStage = new ShaderPreviewStage(ps, [cb],
        [
            new ShaderPreviewTextureBinding("_GBuffer0", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_GBuffer1", Slot: 1, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_GBuffer2", Slot: 2, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_GBuffer3", Slot: 3, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
        ]);
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = false
        };
        var pass = new LegacyShaderPreviewPass(shaderName, DeferredResolvePassName, "Always", [], state, vertexStage, pixelStage);
        return new ShaderPreviewDraw(pass, light)
        {
            Geometry = ShaderPreviewGeometry.ScreenQuad,
            Inputs = new Dictionary<string, ShaderPreviewRenderTarget>(StringComparer.Ordinal)
            {
                ["_GBuffer0"] = gbuffer0,
                ["_GBuffer1"] = gbuffer1,
                ["_GBuffer2"] = gbuffer2,
                ["_GBuffer3"] = gbuffer3
            }
        };
    }

    private const string DeferredResolvePixelDxbcBase64 =
        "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";

    private static (byte[] Vertex, byte[] Pixel) BuildDeferredResolveDxbc()
    {
        byte[] vsIsgn = BuildSignatureChunk([("POSITION", 0, 0, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)], output: false);
        byte[] vsOsgn = BuildSignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)], output: true);
        uint[] vsWords =
        [
            ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
            (3u << 24) | 95u, EncodeDst(1, 0xF), 0u,
            (3u << 24) | 95u, EncodeDst(1, 0xF), 1u,
            (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
            (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(1, 0xE4), 0u,
            (5u << 24) | 54u, EncodeDst(2, 0xF), 1u, EncodeSrc(1, 0xE4), 1u,
            (1u << 24) | 62u
        ];
        vsWords[1] = (uint)vsWords.Length;
        byte[] vs = PackDxbc([("ISGN", vsIsgn), ("OSGN", vsOsgn), ("SHDR", ToBytes(vsWords))]);
        byte[] ps = Convert.FromBase64String(DeferredResolvePixelDxbcBase64);
        return (vs, ps);

        static uint EncodeDst(uint regType, uint writeMask) =>
            (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;
        static uint EncodeSrc(uint regType, uint swizzle) =>
            (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;
        static byte[] ToBytes(uint[] words)
        {
            var bytes = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
            return bytes;
        }
        static byte[] BuildSignatureChunk((string Name, uint Index, uint SysVal, uint CompType, uint Register, byte Mask)[] elements, bool output)
        {
            int headerBytes = 8 + elements.Length * 24;
            var strings = new List<byte>();
            var nameOffsets = new int[elements.Length];
            for (int i = 0; i < elements.Length; i++)
            {
                nameOffsets[i] = headerBytes + strings.Count;
                strings.AddRange(Encoding.ASCII.GetBytes(elements[i].Name));
                strings.Add(0);
            }
            while ((strings.Count & 3) != 0) strings.Add(0);
            var chunk = new byte[headerBytes + strings.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(0), (uint)elements.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), 8u);
            for (int i = 0; i < elements.Length; i++)
            {
                int off = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 0), (uint)nameOffsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 4), elements[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 8), elements[i].SysVal);
                BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 12), elements[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 16), elements[i].Register);
                chunk[off + 20] = elements[i].Mask;
                chunk[off + 21] = output ? (byte)(~elements[i].Mask & 0xF) : elements[i].Mask;
            }
            strings.CopyTo(chunk, headerBytes);
            return chunk;
        }
        static byte[] PackDxbc((string Tag, byte[] Payload)[] chunks)
        {
            int offset = 32 + chunks.Length * 4;
            int total = offset;
            foreach (var (_, payload) in chunks) total += 8 + payload.Length;
            var dxbc = new byte[total];
            Encoding.ASCII.GetBytes("DXBC").CopyTo(dxbc, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24), (uint)total);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28), (uint)chunks.Length);
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32 + i * 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].Tag).CopyTo(dxbc, offset);
                BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(offset + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(dxbc, offset + 8);
                offset += 8 + chunks[i].Payload.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, dxbc.AsSpan(4, 16));
            return dxbc;
        }
    }

    /// <summary>
    /// Packs up to 4 highest-influence active Point/Spot lights (RH -> Unity LH) into Built-in
    /// <c>ForwardBase</c> (<c>VERTEXLIGHT_ON</c>) registers: <c>unity_4LightPosX0/Y0/Z0</c>,
    /// <c>unity_4LightAtten0</c> (<c>25 / range^2</c>), and <c>unity_LightColor[0..3]</c>.
    /// </summary>
    internal static PackedBuiltInVertexLights PackVertexLights(
        IReadOnlyList<Scene3DLightInfo>? additionalLights,
        NumericsVector3 worldCenterLH,
        bool linearColorSpace = false,
        int drawLayer = 0,
        uint drawRenderingLayerMask = uint.MaxValue)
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
                || !light.IsRealtimeContributor
                || light.Kind is not (LightType.Point or LightType.Spot))
            {
                continue;
            }
            if ((uint)drawLayer < 32u && (light.CullingMask & (1u << drawLayer)) == 0u)
            {
                continue;
            }

            var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
            float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
            float distSq = NumericsVector3.DistanceSquared(worldCenterLH, posLH);
            float atten = 1f / (1f + distSq * (25f / (range * range)));
            var rgb = light.EffectiveColorLinear;
            float lum = MathF.Max(0f, 0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z) * MathF.Max(0f, light.Intensity);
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
            float intensity = MathF.Max(0f, light.Intensity);
            var rgb = linearColorSpace ? light.EffectiveColorLinear : light.EffectiveColorRgb;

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
        if (light.Kind == LightType.Spot)
        {
            return BuildSpotWorldToLightMatrix(light.DirectionOrPositionRH, light.EffectiveDirectionRH, light.Range, light.SpotAngle);
        }

        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
        float invRange = 1f / range;
        return NumericsMatrix4x4.CreateTranslation(-posLH) * NumericsMatrix4x4.CreateScale(invRange);
    }

    internal static NumericsMatrix4x4 BuildSpotWorldToLightMatrix(
        NumericsVector3 lightPosRH,
        NumericsVector3 lightDirRH,
        float range,
        float spotAngleDegrees)
    {
        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(lightPosRH);
        var forward = UrpRenderPipelineProvider.ConvertDirectionRhToLh(lightDirRH, new NumericsVector3(0f, -1f, 0f));
        var refUp = MathF.Abs(forward.Y) > 0.99f ? NumericsVector3.UnitZ : NumericsVector3.UnitY;
        var right = NumericsVector3.Normalize(NumericsVector3.Cross(refUp, forward));
        var up = NumericsVector3.Cross(forward, right);

        float safeRange = float.IsFinite(range) && range > 1e-3f ? range : 10f;
        float invRange = 1f / safeRange;
        float clampedAngle = float.IsFinite(spotAngleDegrees) && spotAngleDegrees > 0f
            ? Math.Clamp(spotAngleDegrees, 1f, 179f)
            : 45f;
        float halfAngleRad = clampedAngle * (0.5f * MathF.PI / 180f);
        float tanHalf = MathF.Max(MathF.Tan(halfAngleRad), 1e-4f);
        float xyScale = 0.5f * invRange / tanHalf;

        var lightRot = new NumericsMatrix4x4(
            right.X, up.X, forward.X, 0f,
            right.Y, up.Y, forward.Y, 0f,
            right.Z, up.Z, forward.Z, 0f,
            0f, 0f, 0f, 1f);
        var proj = new NumericsMatrix4x4(
            xyScale, 0f, 0f, 0f,
            0f, xyScale, 0f, 0f,
            0f, 0f, invRange, invRange,
            0f, 0f, 0f, 0f);
        return NumericsMatrix4x4.CreateTranslation(-posLH) * lightRot * proj;
    }

    internal static ShaderPreviewTexture CreateDefaultSpotCookieTexture()
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        float inv = 1f / (size - 1);
        for (int y = 0; y < size; y++)
        {
            float v = y * inv * 2f - 1f;
            for (int x = 0; x < size; x++)
            {
                float u = x * inv * 2f - 1f;
                float dist = MathF.Sqrt(u * u + v * v);
                float t = Math.Clamp((1f - dist) / 0.45f, 0f, 1f);
                float cookie = t * t * (3f - 2f * t);
                byte val = (byte)Math.Clamp(MathF.Round(cookie * 255f), 0f, 255f);
                int offset = (y * size + x) * 4;
                pixels[offset + 0] = val;
                pixels[offset + 1] = val;
                pixels[offset + 2] = val;
                pixels[offset + 3] = val;
            }
        }

        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D)
        {
            AssetCacheKey = "__builtin_spot_cookie_64"
        };
    }

    /// <summary>
    /// Computes Unity's Built-in <c>unity_Lightmap_HDR</c> decode instructions matching
    /// <c>DecodeLightmapRGBM</c> / <c>DecodeLightmapDoubleLDR</c> across Unity 5.6-2019.4+
    /// (RGBM Linear: 5^2.2 = 34.493242, exp 2.2, alphaScale 1.0; RGBM Gamma: 5.0, exp 1.0;
    /// dLDR Linear: 2^2.2 = 4.5947938, exp 1.0; dLDR Gamma: 2.0, exp 1.0).
    /// </summary>
    internal static NumericsVector4 ComputeLightmapDecodeInstructions(bool isRgbM, bool linearColorSpace)
    {
        if (isRgbM)
        {
            return linearColorSpace
                ? new NumericsVector4(34.493242f, 2.2f, 0f, 1f)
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
