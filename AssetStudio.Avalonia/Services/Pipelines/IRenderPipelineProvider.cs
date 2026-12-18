using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

public enum RenderPipelineKind
{
    BuiltIn,
    Urp,
    Hdrp,
    CustomSrp
}

internal sealed record ShaderPreviewStructuredBufferData(int Stride, byte[] Data);

internal readonly struct PipelineUniformContext
{
    internal PipelineUniformContext(
        ShaderPreviewScene scene,
        ShaderPreviewDraw draw,
        NumericsMatrix4x4 view,
        NumericsMatrix4x4 projection,
        NumericsVector3 eye,
        int size,
        float time,
        float deltaTime,
        BuiltInLightingPreview? lighting,
        MotionPreviewFrame? motion,
        NumericsMatrix4x4? billboardTransform,
        int height = 0)
    {
        Scene = scene;
        Draw = draw;
        View = view;
        Projection = projection;
        Eye = eye;
        Size = Math.Max(1, size);
        Height = height > 0 ? height : Size;
        Time = time;
        DeltaTime = deltaTime;
        Lighting = lighting;
        Motion = motion;
        BillboardTransform = billboardTransform;
    }

    internal ShaderPreviewScene Scene { get; }
    internal ShaderPreviewDraw Draw { get; }
    internal NumericsMatrix4x4 View { get; }
    internal NumericsMatrix4x4 Projection { get; }
    internal NumericsVector3 Eye { get; }
    internal int Size { get; }
    internal int Width => Size;
    internal int Height { get; }
    internal float Time { get; }
    internal float DeltaTime { get; }
    internal BuiltInLightingPreview? Lighting { get; }
    internal MotionPreviewFrame? Motion { get; }
    internal NumericsMatrix4x4? BillboardTransform { get; }
    internal bool ReversedZ => Scene.SerializedShader;

    internal static bool IsOrthographic(in NumericsMatrix4x4 projection) =>
        projection.M34 == 0f && projection.M44 == 1f && projection.M33 != 0f && projection != NumericsMatrix4x4.Identity;

    internal static NumericsVector4 OrthographicParameters(in NumericsMatrix4x4 projection) =>
        IsOrthographic(projection) ? new(1f / projection.M11, 1f / projection.M22, 0f, 1f) : NumericsVector4.Zero;

    internal static NumericsMatrix4x4 SafeInverse(NumericsMatrix4x4 matrix) =>
        NumericsMatrix4x4.Invert(matrix, out var inverted) ? inverted : NumericsMatrix4x4.Identity;
}

internal interface IRenderPipelineProvider
{
    RenderPipelineKind Kind { get; }
    string DisplayName { get; }
    int Priority { get; }
    bool AllowRelaxedKeywordMatching { get; }
    bool AllowSoftUniformFallbacks { get; }

    bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader);
    ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter);

    bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount);

    void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values);

    void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots);

    ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ);

    IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights,
        int renderSize);

    bool TryResolveMatrix(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsMatrix4x4 value);

    bool TryResolveVector(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsVector4 value);

    IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values,
        Dictionary<string, ShaderPreviewTexture> textures,
        int renderSize);
}

internal static class RenderPipelineDetector
{
    private static readonly ConditionalWeakTable<ShaderPreviewReader, ConcurrentDictionary<ShaderPreviewSubShader, RenderPipelineKind>> BufferDetectionCache = new();

    private static readonly HashSet<string> AuxiliaryProbeLightModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShadowCaster",
        "DepthOnly",
        "DepthNormals",
        "DepthNormalsOnly",
        "Meta",
        "MotionVectors",
        "XRMotionVectors",
        "SceneSelectionPass",
        "ScenePickingPass",
        "Picking",
        "Selection",
        "FullScreenDebug"
    };

    internal static bool HasExplicitRenderPipelineTag(ShaderPreviewSubShader subShader) =>
        subShader != null &&
        subShader.Tags.TryGetValue("RenderPipeline", out string? tag) &&
        !string.IsNullOrWhiteSpace(tag);

    internal static bool TryParseProjectPipelineHint(string? pipelineLabel, out RenderPipelineKind kind)
    {
        if (string.IsNullOrWhiteSpace(pipelineLabel))
        {
            kind = default;
            return false;
        }

        string trimmed = pipelineLabel.Trim();
        if (trimmed.Equals("URP", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("URP ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("URP\u00B7", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Universal", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("UniversalPipeline", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("LWRP", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("LWRP ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("LWRP\u00B7", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("LightweightPipeline", StringComparison.OrdinalIgnoreCase))
        {
            kind = RenderPipelineKind.Urp;
            return true;
        }

        if (trimmed.Equals("HDRP", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("HDRP ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("HDRP\u00B7", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("HDRenderPipeline", StringComparison.OrdinalIgnoreCase))
        {
            kind = RenderPipelineKind.Hdrp;
            return true;
        }

        if (trimmed.Equals("Built-in", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("BuiltInPipeline", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("BuiltInRenderPipeline", StringComparison.OrdinalIgnoreCase))
        {
            kind = RenderPipelineKind.BuiltIn;
            return true;
        }

        if (trimmed.StartsWith("Custom SRP", StringComparison.OrdinalIgnoreCase))
        {
            kind = RenderPipelineKind.CustomSrp;
            return true;
        }

        kind = default;
        return false;
    }

    internal static RenderPipelineKind Detect(ShaderPreviewSubShader subShader, string? shaderName = null)
    {
        ArgumentNullException.ThrowIfNull(subShader);

        if (subShader.Tags.TryGetValue("RenderPipeline", out string? tag) && !string.IsNullOrWhiteSpace(tag))
        {
            string trimmed = tag.Trim();
            if (trimmed.Equals("UniversalPipeline", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("LightweightPipeline", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Urp;
            }
            if (trimmed.Equals("HDRenderPipeline", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Hdrp;
            }
            if (trimmed.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("BuiltInPipeline", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("BuiltInRenderPipeline", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.BuiltIn;
            }
            return RenderPipelineKind.CustomSrp;
        }

        // SubShaders without an explicit RenderPipeline tag can still identify URP/HDRP by LightMode or shader name.
        foreach (var pass in subShader.Passes)
        {
            if (pass.Type != PassType.Normal)
            {
                continue;
            }
            if (pass.LightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("UniversalGBuffer", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("LightweightForward", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("Universal2D", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Urp;
            }
            if (pass.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("DepthForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("TransparentBackface", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Hdrp;
            }
        }

        if (!string.IsNullOrWhiteSpace(shaderName))
        {
            if (ShaderConversionClassifier.IsUrpShader(shaderName) ||
                shaderName.StartsWith("Hidden/Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase) ||
                shaderName.StartsWith("Hidden/Lightweight Render Pipeline/", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Urp;
            }
            if (ShaderConversionClassifier.IsHdrpShader(shaderName) ||
                shaderName.StartsWith("Hidden/HDRP/", StringComparison.OrdinalIgnoreCase) ||
                shaderName.StartsWith("Hidden/High Definition Render Pipeline/", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Hdrp;
            }
        }

        return RenderPipelineKind.BuiltIn;
    }

    internal static RenderPipelineKind DetectFromBuffers(IEnumerable<ShaderPreviewBuffer> buffers)
    {
        ArgumentNullException.ThrowIfNull(buffers);

        bool hasUnityPerMaterial = false;
        bool hasGlobalMipBias = false;
        bool hasExclusiveUrpSignature = false;
        bool hasHdrpSignature = false;

        foreach (var buffer in buffers)
        {
            if (buffer == null)
            {
                continue;
            }

            if (IsHdrpBufferName(buffer.Name))
            {
                hasHdrpSignature = true;
                break;
            }

            if (buffer.Name.Equals("UnityPerMaterial", StringComparison.Ordinal))
            {
                hasUnityPerMaterial = true;
            }
            else if (IsExclusiveUrpBufferName(buffer.Name))
            {
                hasExclusiveUrpSignature = true;
            }

            foreach (var parameter in buffer.Parameters)
            {
                if (IsHdrpParameterName(parameter.Name))
                {
                    hasHdrpSignature = true;
                    break;
                }

                if (parameter.Name.Equals("_GlobalMipBias", StringComparison.Ordinal))
                {
                    hasGlobalMipBias = true;
                }
                else if (IsExclusiveUrpParameterName(parameter.Name))
                {
                    hasExclusiveUrpSignature = true;
                }
            }

            if (hasHdrpSignature)
            {
                break;
            }
        }

        if (hasHdrpSignature)
        {
            return RenderPipelineKind.Hdrp;
        }

        if (hasExclusiveUrpSignature || (hasUnityPerMaterial && hasGlobalMipBias))
        {
            return RenderPipelineKind.Urp;
        }

        return RenderPipelineKind.BuiltIn;
    }

    internal static RenderPipelineKind Detect(ShaderPreviewReader reader, RenderPipelineKind? fallbackPipelineHint = null)
    {
        ArgumentNullException.ThrowIfNull(reader);

        ShaderPreviewSubShader? subShader = null;
        foreach (var sub in reader.SubShaders)
        {
            if (sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasGraphicsProgram))
            {
                subShader = sub;
                break;
            }
        }
        subShader ??= reader.SubShaders.Count > 0 ? reader.SubShaders[0] : null;
        if (subShader == null)
        {
            return RenderPipelineKind.BuiltIn;
        }

        var direct = Detect(subShader, reader.Name);
        if (direct != RenderPipelineKind.BuiltIn)
        {
            return direct;
        }

        if (HasExplicitRenderPipelineTag(subShader) || reader is LegacyShaderPreview || HasBuiltInLightingLightMode(subShader))
        {
            return RenderPipelineKind.BuiltIn;
        }

        var fromBuffers = DetectFromReaderBuffers(reader, subShader);
        if (fromBuffers != RenderPipelineKind.BuiltIn)
        {
            return fromBuffers;
        }

        return fallbackPipelineHint == RenderPipelineKind.Urp
            ? RenderPipelineKind.Urp
            : RenderPipelineKind.BuiltIn;
    }

    private static RenderPipelineKind DetectFromReaderBuffers(ShaderPreviewReader reader, ShaderPreviewSubShader subShader)
    {
        var perReader = BufferDetectionCache.GetValue(reader, static _ =>
            new ConcurrentDictionary<ShaderPreviewSubShader, RenderPipelineKind>(ReferenceEqualityComparer.Instance));
        return perReader.GetOrAdd(subShader, sub => ProbeSubShaderBuffers(reader, sub));
    }

    private static RenderPipelineKind ProbeSubShaderBuffers(ShaderPreviewReader reader, ShaderPreviewSubShader subShader)
    {
        var probeKeywords = new HashSet<string>(reader.DefaultKeywords, StringComparer.Ordinal);
        var probeValues = new Dictionary<string, NumericsVector4>(reader.Values, StringComparer.Ordinal);
        probeValues.TryAdd("unity_GUIZTestMode", new NumericsVector4(8f, 0f, 0f, 0f));
        probeValues.TryAdd("_Cull", new NumericsVector4(2f, 0f, 0f, 0f));
        probeValues.TryAdd("_CullMode", NumericsVector4.Zero);
        probeValues.TryAdd("_ZWrite", new NumericsVector4(1f, 0f, 0f, 0f));
        probeValues.TryAdd("_ZTest", new NumericsVector4(4f, 0f, 0f, 0f));
        probeValues.TryAdd("_SrcBlend", new NumericsVector4(1f, 0f, 0f, 0f));
        probeValues.TryAdd("_DstBlend", NumericsVector4.Zero);
        probeValues.TryAdd("_SrcBlendAlpha", new NumericsVector4(1f, 0f, 0f, 0f));
        probeValues.TryAdd("_DstBlendAlpha", NumericsVector4.Zero);
        probeValues.TryAdd("_AlphaToMask", NumericsVector4.Zero);
        probeValues.TryAdd("_Stencil", NumericsVector4.Zero);
        probeValues.TryAdd("_StencilComp", new NumericsVector4(8f, 0f, 0f, 0f));
        probeValues.TryAdd("_StencilOp", NumericsVector4.Zero);
        probeValues.TryAdd("_StencilReadMask", new NumericsVector4(255f, 0f, 0f, 0f));
        probeValues.TryAdd("_StencilWriteMask", new NumericsVector4(255f, 0f, 0f, 0f));
        probeValues.TryAdd("_ColorMask", new NumericsVector4(15f, 0f, 0f, 0f));

        int probed = 0;
        foreach (var pass in OrderProbePasses(subShader.Passes))
        {
            if (probed >= 2)
            {
                break;
            }
            probed++;
            try
            {
                var prepared = RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    reader, subShader, pass, probeKeywords, probeValues, allowRelaxed: true);
                var kind = DetectFromBuffers(prepared.Stages.SelectMany(stage => stage.Buffers));
                if (kind != RenderPipelineKind.BuiltIn)
                {
                    return kind;
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or IOException)
            {
            }
        }

        return RenderPipelineKind.BuiltIn;
    }

    private static IEnumerable<ShaderPreviewPassDefinition> OrderProbePasses(IReadOnlyList<ShaderPreviewPassDefinition> passes)
    {
        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            if (pass.Type == PassType.Normal && pass.HasGraphicsProgram && !AuxiliaryProbeLightModes.Contains(pass.LightMode))
            {
                yield return pass;
            }
        }

        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            if (pass.Type == PassType.Normal && pass.HasGraphicsProgram && AuxiliaryProbeLightModes.Contains(pass.LightMode))
            {
                yield return pass;
            }
        }
    }

    private static bool HasBuiltInLightingLightMode(ShaderPreviewSubShader subShader)
    {
        foreach (var pass in subShader.Passes)
        {
            if (pass.Type != PassType.Normal || !pass.HasLightModeTag)
            {
                continue;
            }
            if (pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("ForwardAdd", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("PrepassBase", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("PrepassFinal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsHdrpBufferName(string name) => name is
        "ShaderVariablesGlobal" or
        "ShaderVariablesXR" or
        "ShaderVariablesLightList" or
        "ShaderVariablesDebugDisplay" or
        "ShaderVariablesMatrixDefsHDCamera" or
        "ShaderVariablesAtmosphericScattering";

    private static bool IsHdrpParameterName(string name) => name is
        "_WorldSpaceCameraPos_Internal" or
        "_DeExposureMultiplier" or
        "_IndirectDiffuseMode" or
        "_EnableRecursiveRayTracing" or
        "_DirectionalLightCount" or
        "_PunctualLightCount" or
        "_EnvLightCount";

    private static bool IsExclusiveUrpBufferName(string name) => name is
        "MainLightShadows" or
        "LightShadows" or
        "AdditionalLights" or
        "ForwardPlus";

    private static bool IsExclusiveUrpParameterName(string name) => name is
        "_MainLightPosition" or
        "_MainLightColor" or
        "_MainLightShadowParams" or
        "_MainLightShadowmapSize" or
        "_MainLightWorldToShadow" or
        "_MainLightOcclusionProbes" or
        "_MainLightOcclusionProbesChannel" or
        "_MainLightLayerMask" or
        "_AdditionalLightsCount" or
        "_AdditionalLightsPosition" or
        "_AdditionalLightsColor" or
        "_AdditionalLightsAttenuation" or
        "_AdditionalLightsSpotDir" or
        "_AdditionalLightsOcclusionProbes" or
        "_AdditionalLightsLayerMasks" or
        "_AdditionalShadowParams" or
        "_ScaledScreenParams" or
        "_FPParams0" or
        "_FPParams1" or
        "_FPParams2" or
        "urp_ZBins" or
        "URP_ZBins" or
        "urp_Tiles" or
        "LightShadows";
}

internal sealed class RenderPipelineRegistry
{
    private readonly IReadOnlyList<IRenderPipelineProvider> _providers;

    internal static RenderPipelineRegistry Default { get; } = new([
        HdrpRenderPipelineProvider.Instance,
        BuiltInRenderPipelineProvider.Instance,
        UrpRenderPipelineProvider.Instance,
        CustomSrpFallbackProvider.Default
    ]);

    internal RenderPipelineRegistry(IEnumerable<IRenderPipelineProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.OrderBy(provider => provider.Priority).ToArray();
    }

    internal static RenderPipelineRegistry WithCustomProfile(SrpPipelineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var custom = new CustomSrpFallbackProvider(profile, priority: 50);
        return new RenderPipelineRegistry([
            HdrpRenderPipelineProvider.Instance,
            custom,
            BuiltInRenderPipelineProvider.Instance,
            UrpRenderPipelineProvider.Instance,
            CustomSrpFallbackProvider.Default
        ]);
    }

    internal IRenderPipelineProvider Resolve(
        ShaderPreviewReader reader,
        string? shadowFilter,
        out ShaderPreviewSubShader subShader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        foreach (var provider in _providers)
        {
            var candidate = provider.SelectSubShader(reader, shadowFilter);
            if (candidate != null)
            {
                subShader = candidate;
                return provider;
            }
        }

        throw new NotSupportedException($"'{reader.Name}' has no executable D3D11 SubShader for any registered render pipeline.");
    }
}

internal static class RenderPipelineKeywordMatcher
{
    internal static readonly HashSet<string> StructuralSurfaceKeywords = new(StringComparer.Ordinal)
    {
        "_ALPHATEST_ON",
        "_SURFACE_TYPE_TRANSPARENT",
        "_ALPHAPREMULTIPLY_ON",
        "_ALPHAMODULATE_ON",
        "_ALPHABLEND_ON"
    };

    // Genuinely unsupported scene keywords that cannot be bound safely; penalized strictly above StructuralSurfaceKeywords (50,000 vs 10,000).
    internal static readonly HashSet<string> SevereIncompatibleKeywords = new(StringComparer.Ordinal)
    {
        "PROCEDURAL_INSTANCING_ON",
        "DOTS_INSTANCING_ON",
        "STEREO_INSTANCING_ON",
        "STEREO_MULTIVIEW_ON",
        "UNITY_SINGLE_PASS_STEREO",
        "DEBUG_DISPLAY",
        "EDITOR_VISUALIZATION"
    };

    // Instancing / Adaptive Probe Volume keywords: slightly disfavored (prefer non-instanced/non-APV when available)
    // yet scored strictly below StructuralSurfaceKeywords so foliage shaders shipping only _ALPHATEST_ON + INSTANCING_ON
    // or _ALPHATEST_ON + PROBE_VOLUMES_L1 still preserve cutout alpha clipping.
    internal static readonly HashSet<string> SoftInstancingOrProbeKeywords = new(StringComparer.Ordinal)
    {
        "INSTANCING_ON",
        "PROBE_VOLUMES_L1",
        "PROBE_VOLUMES_L2"
    };

    internal static readonly HashSet<string> LightmapKeywords = new(StringComparer.Ordinal)
    {
        "LIGHTMAP_ON",
        "DYNAMICLIGHTMAP_ON",
        "DIRLIGHTMAP_COMBINED"
    };

    internal static readonly HashSet<string> EmulatedRuntimeKeywords = new(StringComparer.Ordinal)
    {
        "FOG_LINEAR",
        "FOG_EXP",
        "FOG_EXP2",
        "_MAIN_LIGHT_SHADOWS",
        "_MAIN_LIGHT_SHADOWS_CASCADE",
        "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHTS_VERTEX",
        "_ADDITIONAL_LIGHT_SHADOWS",
        "_SHADOWS_SOFT",
        "_SHADOWS_SOFT_LOW",
        "_SHADOWS_SOFT_MEDIUM",
        "_SHADOWS_SOFT_HIGH",
        "_CLUSTER_LIGHT_LOOP",
        "_FORWARD_PLUS",
        "_LIGHT_LAYERS",
        "_LIGHT_COOKIES",
        "_WRITE_RENDERING_LAYERS",
        "EVALUATE_SH_MIXED",
        "EVALUATE_SH_VERTEX",
        "_DBUFFER_MRT1",
        "_DBUFFER_MRT2",
        "_DBUFFER_MRT3",
        "LIGHTMAP_SHADOW_MIXING",
        "SHADOWS_SHADOWMASK",
        "USE_LEGACY_LIGHTMAPS",
        "LOD_FADE_CROSSFADE",
        "_RENDER_PASS_ENABLED",
        "_SPOT",
        "_POINT",
        "SHADOWS_DEPTH",
        "SHADOWS_CUBE",
        "SHADOWS_SCREEN",
        "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "_GBUFFER_NORMALS_OCT",
        "VERTEXLIGHT_ON",
        "REFLECTION_PROBE_ROTATION",
        "REFLECTION_PROBE_BLENDING",
        "REFLECTION_PROBE_BOX_PROJECTION",
        "_REFLECTION_PROBE_BLENDING",
        "_REFLECTION_PROBE_BOX_PROJECTION",
        "_REFLECTION_PROBE_ATLAS"
    };

    internal static bool IsDisfavoredRuntimeKeyword(string keyword) =>
        SevereIncompatibleKeywords.Contains(keyword)
        || SoftInstancingOrProbeKeywords.Contains(keyword)
        || LightmapKeywords.Contains(keyword)
        || EmulatedRuntimeKeywords.Contains(keyword);

    internal static LegacyShaderPreviewPass PreparePassBestMatch(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> desiredKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        bool allowRelaxed,
        IReadOnlySet<string>? allowedRuntimeKeywords = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        LegacyShaderPreviewPass? exactFallback = null;
        try
        {
            var exact = reader.PreparePass(subShader, pass, desiredKeywords, values);
            if (isPassCompatible == null || isPassCompatible(exact))
            {
                return exact;
            }
            if (!allowRelaxed)
            {
                return exact;
            }
            exactFallback = exact;
        }
        catch (NotSupportedException) when (allowRelaxed)
        {
        }
        catch (InvalidDataException ex) when (allowRelaxed && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
        {
        }

        try
        {
            return PrepareRelaxed(reader, subShader, pass, desiredKeywords, values, allowedRuntimeKeywords, isPassCompatible, exactFallback);
        }
        catch (Exception) when (exactFallback != null)
        {
            return exactFallback;
        }
    }

    private static LegacyShaderPreviewPass PrepareRelaxed(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> desiredKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        LegacyShaderPreviewPass? initialFallback)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        var vertexVariants = index.VertexVariants;
        var pixelVariants = index.PixelVariants;

        if (vertexVariants.Length == 0 || pixelVariants.Length == 0)
        {
            return initialFallback ?? reader.PreparePass(subShader, pass, desiredKeywords, values);
        }

        int k = index.Keywords.Length;
        Span<bool> isDesired = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<bool> isAllowed = k <= 256 ? stackalloc bool[k] : new bool[k];
        foreach (string kw in desiredKeywords)
        {
            if (index.KeywordToId.TryGetValue(kw, out int id))
            {
                isDesired[id] = true;
            }
        }
        if (allowedRuntimeKeywords != null)
        {
            foreach (string kw in allowedRuntimeKeywords)
            {
                if (index.KeywordToId.TryGetValue(kw, out int id))
                {
                    isAllowed[id] = true;
                }
            }
        }

        Span<int> vertexPresentAdd = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> pixelPresentAdd = k <= 256 ? stackalloc int[k] : new int[k];
        int baseVertexScore = 0;
        int basePixelScore = 0;

        for (int id = 0; id < k; id++)
        {
            bool wanted = isDesired[id];
            bool allowed = isAllowed[id];

            int presentDelta;
            if (index.IsSevereIncompatible[id])
            {
                presentDelta = -50000;
            }
            else if (index.IsSoftInstancingOrProbe[id])
            {
                presentDelta = allowed ? -2 : -750;
            }
            else if (wanted && allowed)
            {
                presentDelta = 30;
            }
            else if (index.IsLightmap[id])
            {
                presentDelta = allowed ? -2 : -500;
            }
            else if (index.IsEmulatedRuntime[id])
            {
                presentDelta = allowed ? -2 : -20;
            }
            else if (wanted)
            {
                presentDelta = 25;
            }
            else if (index.IsStructural[id])
            {
                presentDelta = -200;
            }
            else
            {
                presentDelta = -3;
            }

            int missingPen = 0;
            if (wanted && (allowed || !index.IsDisfavoredRuntime[id]))
            {
                missingPen = index.IsStructural[id] ? 10000 : (allowed ? 60 : 100);
            }

            if (missingPen != 0 && index.InVertex[id])
            {
                baseVertexScore -= missingPen;
                vertexPresentAdd[id] = presentDelta + missingPen;
            }
            else
            {
                vertexPresentAdd[id] = presentDelta;
            }

            if (missingPen != 0 && index.InPixel[id])
            {
                basePixelScore -= missingPen;
                pixelPresentAdd[id] = presentDelta + missingPen;
            }
            else
            {
                pixelPresentAdd[id] = presentDelta;
            }
        }

        int bucketCount = index.BucketCount;
        var bestVertexIdx = new int[bucketCount];
        var bestVertexScore = new int[bucketCount];
        Array.Fill(bestVertexIdx, -1);

        for (int v = 0; v < vertexVariants.Length; v++)
        {
            var variant = vertexVariants[v];
            int score = baseVertexScore;
            var ids = variant.KeywordIds;
            for (int i = 0; i < ids.Length; i++)
            {
                score += vertexPresentAdd[ids[i]];
            }
            int b = variant.SharedBucketId;
            if (bestVertexIdx[b] < 0 || score > bestVertexScore[b])
            {
                bestVertexIdx[b] = v;
                bestVertexScore[b] = score;
            }
        }

        bool foundBest = false;
        int globalBestScore = int.MinValue;
        int globalBestP = -1;
        int globalBestV = -1;

        for (int p = 0; p < pixelVariants.Length; p++)
        {
            var variant = pixelVariants[p];
            int b = variant.SharedBucketId;
            if ((uint)b >= (uint)bucketCount)
            {
                continue;
            }
            int v = bestVertexIdx[b];
            if (v < 0)
            {
                continue;
            }

            int score = basePixelScore;
            var ids = variant.KeywordIds;
            for (int i = 0; i < ids.Length; i++)
            {
                score += pixelPresentAdd[ids[i]];
            }
            int total = score + bestVertexScore[b];
            if (!foundBest || total > globalBestScore)
            {
                foundBest = true;
                globalBestScore = total;
                globalBestP = p;
                globalBestV = v;
            }
        }

        Exception? lastError = null;
        LegacyShaderPreviewPass? compiledFallback = initialFallback;

        // Fast path: try the globally highest-scoring compatible (pixel, vertex) pair first.
        if (foundBest)
        {
            try
            {
                var bestSet = index.MaterializeUnion(globalBestP, globalBestV);
                var prepared = reader.PreparePass(subShader, pass, bestSet, values);
                if (isPassCompatible == null || isPassCompatible(prepared))
                {
                    return prepared;
                }
                compiledFallback ??= prepared;
            }
            catch (InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                // Fatal program-blob / segment corruption is keyword-independent: abort immediately
                // instead of spinning through thousands of relaxed keyword pairs.
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its D3D11 program blob. {ex.Message}",
                    ex);
            }
            catch (NotSupportedException ex)
            {
                lastError = ex;
            }
            catch (InvalidDataException ex)
            {
                lastError = ex;
            }
        }

        // Slow fallback: rank top-4 vertices per shared bucket x all compatible pixels by descending score.
        const int maxVertexPerBucket = 4;
        var topVIdx = new int[bucketCount * maxVertexPerBucket];
        var topVScore = new int[bucketCount * maxVertexPerBucket];
        var topVCount = new int[bucketCount];

        for (int v = 0; v < vertexVariants.Length; v++)
        {
            var variant = vertexVariants[v];
            int score = baseVertexScore;
            var ids = variant.KeywordIds;
            for (int i = 0; i < ids.Length; i++)
            {
                score += vertexPresentAdd[ids[i]];
            }

            int b = variant.SharedBucketId;
            int baseSlot = b * maxVertexPerBucket;
            int curCount = topVCount[b];
            int insertPos = curCount;
            while (insertPos > 0 && score > topVScore[baseSlot + insertPos - 1])
            {
                if (insertPos < maxVertexPerBucket)
                {
                    topVIdx[baseSlot + insertPos] = topVIdx[baseSlot + insertPos - 1];
                    topVScore[baseSlot + insertPos] = topVScore[baseSlot + insertPos - 1];
                }
                insertPos--;
            }
            if (insertPos < maxVertexPerBucket)
            {
                topVIdx[baseSlot + insertPos] = v;
                topVScore[baseSlot + insertPos] = score;
                if (curCount < maxVertexPerBucket)
                {
                    topVCount[b] = curCount + 1;
                }
            }
        }

        var ranked = new List<(int Score, int PixelIdx, int VertexIdx)>(Math.Min(pixelVariants.Length * 2, 1024));
        for (int p = 0; p < pixelVariants.Length; p++)
        {
            var variant = pixelVariants[p];
            int b = variant.SharedBucketId;
            if ((uint)b >= (uint)bucketCount)
            {
                continue;
            }
            int vCount = topVCount[b];
            if (vCount == 0)
            {
                continue;
            }

            int pScore = basePixelScore;
            var ids = variant.KeywordIds;
            for (int i = 0; i < ids.Length; i++)
            {
                pScore += pixelPresentAdd[ids[i]];
            }

            int baseSlot = b * maxVertexPerBucket;
            for (int j = 0; j < vCount; j++)
            {
                int vIdx = topVIdx[baseSlot + j];
                if (p == globalBestP && vIdx == globalBestV)
                {
                    continue;
                }
                ranked.Add((pScore + topVScore[baseSlot + j], p, vIdx));
            }
        }

        ranked.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        for (int i = 0; i < ranked.Count; i++)
        {
            var candidate = ranked[i];
            try
            {
                var candidateSet = index.MaterializeUnion(candidate.PixelIdx, candidate.VertexIdx);
                var prepared = reader.PreparePass(subShader, pass, candidateSet, values);
                if (isPassCompatible == null || isPassCompatible(prepared))
                {
                    return prepared;
                }
                compiledFallback ??= prepared;
            }
            catch (InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                // Fatal program-blob / segment corruption is keyword-independent: abort immediately
                // instead of spinning through thousands of relaxed keyword pairs.
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its D3D11 program blob. {ex.Message}",
                    ex);
            }
            catch (NotSupportedException ex)
            {
                lastError = ex;
            }
            catch (InvalidDataException ex)
            {
                lastError = ex;
            }
        }

        if (compiledFallback != null)
        {
            return compiledFallback;
        }

        if (lastError != null)
        {
            throw new NotSupportedException(
                $"Pass '{pass.DisplayName}' has no compatible D3D11 variant after relaxed keyword matching. {lastError.Message}",
                lastError);
        }

        return reader.PreparePass(subShader, pass, desiredKeywords, values);
    }

    internal static int ScoreVariant(
        IReadOnlySet<string> variant,
        IReadOnlySet<string> desired,
        IReadOnlySet<string>? stageKnown = null,
        IReadOnlySet<string>? allowedRuntimeKeywords = null)
    {
        int score = 0;

        // Tiered penalties for missing desired material keywords:
        // Structural surface keywords (_ALPHATEST_ON, _SURFACE_TYPE_TRANSPARENT, etc.) must NEVER
        // be dropped to dodge safely-emulated runtime keywords (FOG_*, shadows, Forward+, etc.).
        foreach (string kw in desired)
        {
            bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(kw);
            if (!isAllowedRuntime && IsDisfavoredRuntimeKeyword(kw))
            {
                continue;
            }
            if (stageKnown != null && !stageKnown.Contains(kw))
            {
                continue;
            }
            if (!variant.Contains(kw))
            {
                score -= StructuralSurfaceKeywords.Contains(kw) ? 10000 : (isAllowedRuntime ? 60 : 100);
            }
        }

        foreach (string kw in variant)
        {
            bool isWanted = desired.Contains(kw);
            bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(kw);
            if (SevereIncompatibleKeywords.Contains(kw))
            {
                score -= 50000;
            }
            else if (SoftInstancingOrProbeKeywords.Contains(kw))
            {
                score -= isAllowedRuntime ? 2 : 750;
            }
            else if (isWanted && isAllowedRuntime)
            {
                score += 30;
            }
            else if (LightmapKeywords.Contains(kw))
            {
                score -= isAllowedRuntime ? 2 : 500;
            }
            else if (EmulatedRuntimeKeywords.Contains(kw))
            {
                score -= isAllowedRuntime ? 2 : 20;
            }
            else if (isWanted)
            {
                score += 25;
            }
            else if (StructuralSurfaceKeywords.Contains(kw))
            {
                score -= 200;
            }
            else
            {
                score -= 3;
            }
        }

        return score;
    }
}

internal static class SoftUniformDefaults
{
    internal static readonly Lazy<ShaderPreviewTexture> DitherMaskLod = new(BuildDitherMaskLod);

    private static ShaderPreviewTexture BuildDitherMaskLod()
    {
        // Unity 4x4x16 ordered Bayer dither 3D LUT (_DitherMaskLOD).
        // Slice 0 is 0 everywhere (full clip); slice 15 is 255 everywhere so opaque shadows never dither-clip.
        const int size = 4;
        const int depth = 16;
        ReadOnlySpan<byte> bayer =
        [
             0,  8,  2, 10,
            12,  4, 14,  6,
             3, 11,  1,  9,
            15,  7, 13,  5
        ];
        var pixels = new byte[size * size * depth * 4];
        for (int z = 0; z < depth; z++)
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    byte a = (z == depth - 1 || bayer[y * size + x] < z) ? (byte)255 : (byte)0;
                    int o = ((z * size + y) * size + x) * 4;
                    pixels[o] = a;
                    pixels[o + 1] = a;
                    pixels[o + 2] = a;
                    pixels[o + 3] = a;
                }
            }
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 0, Wrap: 0, Anisotropy: 1, MipBias: 0, ArraySize: 1, Comparison: false,
            VolumeDepth: depth, Dimension: ShaderPreviewTextureDimension.Texture3D);
    }

    internal static NumericsMatrix4x4 ResolveMatrix(string name, in PipelineUniformContext ctx)
    {
        if (ContainsIgnoreCase(name, "MVP") || ContainsIgnoreCase(name, "ModelViewProj"))
        {
            return ctx.View * ctx.Projection;
        }
        if (ContainsIgnoreCase(name, "InvVP") || ContainsIgnoreCase(name, "InverseViewProj") || ContainsIgnoreCase(name, "InvViewProj"))
        {
            return PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
        }
        if (ContainsIgnoreCase(name, "MatrixVP") || ContainsIgnoreCase(name, "ViewProj") || name.EndsWith("VP", StringComparison.OrdinalIgnoreCase))
        {
            return ctx.View * ctx.Projection;
        }
        if (ContainsIgnoreCase(name, "InvV") || ContainsIgnoreCase(name, "CameraToWorld") || ContainsIgnoreCase(name, "InverseView"))
        {
            return PipelineUniformContext.SafeInverse(ctx.View);
        }
        if (ContainsIgnoreCase(name, "InvP") || ContainsIgnoreCase(name, "InvProj") || ContainsIgnoreCase(name, "InverseProj"))
        {
            return PipelineUniformContext.SafeInverse(ctx.Projection);
        }
        if (ContainsIgnoreCase(name, "MatrixV") || ContainsIgnoreCase(name, "ViewMatrix") || ContainsIgnoreCase(name, "WorldToCamera") || ContainsIgnoreCase(name, "ModelView"))
        {
            return ctx.View;
        }
        if (ContainsIgnoreCase(name, "MatrixP") || ContainsIgnoreCase(name, "ProjMatrix") || ContainsIgnoreCase(name, "Projection"))
        {
            return ctx.Projection;
        }
        return NumericsMatrix4x4.Identity;
    }

    internal static NumericsVector4 ResolveVector(string name, in PipelineUniformContext ctx)
    {
        if (name.EndsWith("_ST", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1, 1, 0, 0);
        }
        if (name.EndsWith("_TexelSize", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1f / ctx.Width, 1f / ctx.Height, ctx.Width, ctx.Height);
        }
        if (name.EndsWith("_HDR", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1, 1, 0, 0);
        }
        if (ContainsIgnoreCase(name, "LightDir") || ContainsIgnoreCase(name, "MainLightPos") || ContainsIgnoreCase(name, "SunDir"))
        {
            return new NumericsVector4(ctx.Draw.Light.Direction, 0);
        }
        if (ContainsIgnoreCase(name, "LightColor") || ContainsIgnoreCase(name, "SunColor"))
        {
            return new NumericsVector4(ctx.Draw.Light.Color, 1);
        }
        if (ContainsIgnoreCase(name, "CameraPos") || ContainsIgnoreCase(name, "EyePos") || ContainsIgnoreCase(name, "ViewPos"))
        {
            return new NumericsVector4(ctx.Eye, 1);
        }
        if (ContainsIgnoreCase(name, "Ambient") || ContainsIgnoreCase(name, "SkyColor"))
        {
            return new NumericsVector4(ctx.Scene.AmbientLinear, 1);
        }
        if (ContainsIgnoreCase(name, "ScreenParams") || ContainsIgnoreCase(name, "ScreenSize") || ContainsIgnoreCase(name, "Resolution"))
        {
            return new NumericsVector4(ctx.Width, ctx.Height, 1f / ctx.Width, 1f / ctx.Height);
        }
        if (ContainsIgnoreCase(name, "SinTime"))
        {
            return new NumericsVector4(MathF.Sin(ctx.Time / 8f), MathF.Sin(ctx.Time / 4f), MathF.Sin(ctx.Time / 2f), MathF.Sin(ctx.Time));
        }
        if (ContainsIgnoreCase(name, "CosTime"))
        {
            return new NumericsVector4(MathF.Cos(ctx.Time / 8f), MathF.Cos(ctx.Time / 4f), MathF.Cos(ctx.Time / 2f), MathF.Cos(ctx.Time));
        }
        if (ContainsIgnoreCase(name, "Time"))
        {
            return new NumericsVector4(ctx.Time / 20f, ctx.Time, ctx.Time * 2f, ctx.Time * 3f);
        }
        if (name.Equals("unity_FogParams", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(0f, 0f, 0f, 1f);
        }
        if (name.Equals("_ScaleBias", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_ScaleBiasRt", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_ScreenCoordScaleBias", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_BlitScaleBias", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1f, 1f, 0f, 0f);
        }
        if (name.Equals("_RTHandleScale", StringComparison.OrdinalIgnoreCase) ||
            ContainsIgnoreCase(name, "Exposure"))
        {
            return NumericsVector4.One;
        }
        if (name.Equals("_Color", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_BaseColor", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_MainColor", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_Albedo", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_AlbedoColor", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_Diffuse", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_DiffuseColor", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("unity_SpriteColor", StringComparison.OrdinalIgnoreCase))
        {
            return NumericsVector4.One;
        }
        // Unknown fog/foam/caustics/emission/mask/intensity/factor/color/tint uniforms default to zero
        // rather than (1,1,1,1) so unserialized effect terms never blow surfaces out to solid white.
        return NumericsVector4.Zero;
    }

    internal static ShaderPreviewTexture CreateDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ,
        string? explicitHint = null)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube)
        {
            return CreateReflectionProbe(ambientLinear);
        }

        if (dimension == ShaderPreviewTextureDimension.TextureCubeArray)
        {
            return CreateReflectionProbeCubeArray(ambientLinear);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            return ContainsIgnoreCase(name, "ProbeVolume")
                ? CreateProbeVolume(ambientLinear)
                : CreateSolid3D([128, 128, 128, 255]);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2DArray)
        {
            byte[] arrayColor = SelectRgbaHintColor(name, explicitHint);
            return CreateSolid2DArray(arrayColor, arraySize: 1);
        }

        string hint = explicitHint ?? string.Empty;
        if (hint.Equals("exposure", StringComparison.OrdinalIgnoreCase) || ContainsIgnoreCase(name, "Exposure"))
        {
            return CreateExposureTexture();
        }
        if (hint.Equals("depth", StringComparison.OrdinalIgnoreCase) || ContainsIgnoreCase(name, "Depth"))
        {
            return CreateDepthTexture(reversedZ ? 0f : 1f);
        }
        if (hint.Equals("shadow", StringComparison.OrdinalIgnoreCase) || ContainsIgnoreCase(name, "Shadowmap"))
        {
            return CreateShadowTexture(reversedZ);
        }

        byte[] color = SelectRgbaHintColor(name, explicitHint);
        return CreateSolid2D(color);
    }

    internal static byte[] SelectRgbaHintColor(string name, string? explicitHint = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitHint))
        {
            return explicitHint.Trim().ToLowerInvariant() switch
            {
                "white" => [255, 255, 255, 255],
                "black" => [0, 0, 0, 255],
                "gray" or "grey" or "lineargray" or "lineargrey" or "mask" => [128, 128, 128, 255],
                "red" => [255, 0, 0, 255],
                "green" => [0, 255, 0, 255],
                "blue" => [0, 0, 255, 255],
                "normal" or "bump" => [128, 128, 255, 255],
                "worldnormal" => [128, 255, 128, 255],
                "opaque" or "backdrop" => [115, 122, 132, 255],
                _ => [128, 128, 128, 255]
            };
        }

        if (ContainsIgnoreCase(name, "Normal") || ContainsIgnoreCase(name, "Bump"))
        {
            return ContainsIgnoreCase(name, "CameraNormal")
                ? [128, 255, 128, 255]
                : [128, 128, 255, 255];
        }
        if (ContainsIgnoreCase(name, "Occlusion") || ContainsIgnoreCase(name, "SSAO") || ContainsIgnoreCase(name, "_AO"))
        {
            return [255, 255, 255, 255];
        }
        if (ContainsIgnoreCase(name, "Emission") || ContainsIgnoreCase(name, "Emissive") || ContainsIgnoreCase(name, "Glow"))
        {
            return [0, 0, 0, 255];
        }
        if (ContainsIgnoreCase(name, "Opaque") || ContainsIgnoreCase(name, "CameraColor") || ContainsIgnoreCase(name, "Blit"))
        {
            return [115, 122, 132, 255];
        }
        if (ContainsIgnoreCase(name, "Mask") ||
            ContainsIgnoreCase(name, "Metallic") ||
            ContainsIgnoreCase(name, "Roughness") ||
            ContainsIgnoreCase(name, "Smoothness") ||
            ContainsIgnoreCase(name, "Spec") ||
            ContainsIgnoreCase(name, "Noise") ||
            ContainsIgnoreCase(name, "Ramp") ||
            ContainsIgnoreCase(name, "Lut") ||
            ContainsIgnoreCase(name, "FGD"))
        {
            return [128, 128, 128, 255];
        }
        return [255, 255, 255, 255];
    }

    internal static ShaderPreviewTexture CreateSolid2D(byte[] rgba) =>
        new(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])rgba.Clone(), 1, 1, 1, 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D);

    internal static ShaderPreviewTexture CreateSolid2DArray(byte[] rgba, int arraySize)
    {
        var pixels = new byte[4 * arraySize];
        for (int i = 0; i < arraySize; i++)
        {
            rgba.CopyTo(pixels, i * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0,
            ArraySize: arraySize, Dimension: ShaderPreviewTextureDimension.Texture2DArray);
    }

    internal static ShaderPreviewTexture CreateSolidCube(byte[] rgba)
    {
        var pixels = new byte[4 * 6];
        for (int face = 0; face < 6; face++)
        {
            rgba.CopyTo(pixels, face * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0,
            ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube);
    }

    internal static ShaderPreviewTexture CreateSolidCubeArray(byte[] rgba, int cubeCount = 1)
    {
        int faces = checked(Math.Max(1, cubeCount) * 6);
        var pixels = new byte[checked(4 * faces)];
        for (int face = 0; face < faces; face++)
        {
            rgba.CopyTo(pixels, face * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0,
            ArraySize: faces, Dimension: ShaderPreviewTextureDimension.TextureCubeArray);
    }

    internal static ShaderPreviewTexture CreateSolid3D(byte[] rgba) =>
        new(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])rgba.Clone(), 1, 1, 1, 0,
            ArraySize: 1, VolumeDepth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D);

    internal static ShaderPreviewTexture CreateDepthTexture(float depthValue)
    {
        var bytes = new byte[sizeof(float)];
        BinaryPrimitives.WriteSingleLittleEndian(bytes, depthValue);
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, bytes, 0, 1, 1, 0);
    }

    internal static ShaderPreviewTexture CreateShadowTexture(bool reversedZ = true)
    {
        var bytes = new byte[sizeof(float)];
        BinaryPrimitives.WriteSingleLittleEndian(bytes, reversedZ ? 0f : 1f);
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, bytes, 1, 1, 1, 0,
            ArraySize: 1, Comparison: true, Dimension: ShaderPreviewTextureDimension.Texture2D);
    }

    internal static ShaderPreviewTexture CreateExposureTexture()
    {
        // HDRP _ExposureTexture expects (exposureMultiplier, inverseExposureMultiplier, ...) = (1, 1, 1, 1).
        float[] floats = [1f, 1f, 1f, 1f];
        byte[] bytes = MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba32Float, 16, false, bytes, 0, 1, 1, 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D);
    }

    internal static float SrgbToLinear(float srgb)
    {
        if (srgb <= 0f)
        {
            return 0f;
        }
        return srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    internal static float LinearToSrgb(float linear)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    internal static byte LinearToSrgbByte(float linear) =>
        (byte)Math.Clamp(MathF.Round(LinearToSrgb(linear) * 255f), 0f, 255f);

    internal static byte LinearToUnormByte(float linear) =>
        (byte)Math.Clamp(MathF.Round(Math.Clamp(linear, 0f, 1f) * 255f), 0f, 255f);

    internal static ShaderPreviewTexture CreateLinearSolid2D(NumericsVector3 linearColor) =>
        CreateSolid2D([LinearToUnormByte(linearColor.X), LinearToUnormByte(linearColor.Y), LinearToUnormByte(linearColor.Z), 255]);

    internal static ShaderPreviewTexture CreateReflectionProbe(NumericsVector3 ambient, bool srgb = true)
    {
        // Procedural sky/horizon/ground radiance cubemap with roughness prefiltering across 6 mips (32..1).
        // Encodes linear radiance via exact sRGB transfer with Srgb=true when linearColorSpace is active
        // (eliminating the 5.4x double-gamma glare from reading sRGB bytes through an unorm non-sRGB SRV).
        const int baseSize = 32;
        const int mipCount = 6; // 32, 16, 8, 4, 2, 1

        int pixelsPerFace = 0;
        for (int mip = 0; mip < mipCount; mip++)
        {
            int dim = baseSize >> mip;
            pixelsPerFace += dim * dim;
        }

        var pixels = new byte[pixelsPerFace * 6 * 4];
        float lum = MathF.Max(0f, 0.2126f * ambient.X + 0.7152f * ambient.Y + 0.0722f * ambient.Z);
        float scale = lum < 1e-4f ? 0f : Math.Clamp(lum / 0.05f, 0.25f, 3.0f);

        // Preserve any chromatic tint in the requested ambient while building a realistic outdoor studio dome.
        NumericsVector3 ambientTint = lum > 1e-4f
            ? new NumericsVector3(
                Math.Clamp(ambient.X / lum, 0.65f, 1.35f),
                Math.Clamp(ambient.Y / lum, 0.65f, 1.35f),
                Math.Clamp(ambient.Z / lum, 0.65f, 1.35f))
            : NumericsVector3.One;

        var skyZenith = new NumericsVector3(0.11f, 0.21f, 0.42f) * ambientTint * scale;
        var horizonColor = new NumericsVector3(0.24f, 0.28f, 0.35f) * ambientTint * scale;
        var groundNadir = new NumericsVector3(0.032f, 0.030f, 0.028f) * ambientTint * scale;
        var averageRadiance = (skyZenith * 0.35f) + (horizonColor * 0.35f) + (groundNadir * 0.30f);
        var sunDir = NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.70f, 0.65f));
        var sunGlowColor = new NumericsVector3(0.55f, 0.50f, 0.42f) * scale;

        int offset = 0;
        for (int face = 0; face < 6; face++)
        {
            for (int mip = 0; mip < mipCount; mip++)
            {
                int dim = baseSize >> mip;
                float roughness = mip / (float)(mipCount - 1);
                float horizonPower = 3.0f - 2.2f * roughness;
                float sunPower = 24.0f * (1f - roughness) + 2.0f;
                float sunWeight = (1f - roughness) * (1f - roughness) * 0.45f;

                for (int y = 0; y < dim; y++)
                {
                    float v = ((y + 0.5f) / dim) * 2f - 1f;
                    for (int x = 0; x < dim; x++)
                    {
                        float u = ((x + 0.5f) / dim) * 2f - 1f;
                        var dir = CubeFaceDirection(face, u, v);

                        NumericsVector3 sharp;
                        if (dir.Y >= 0f)
                        {
                            float horizonBlend = MathF.Pow(1f - dir.Y, horizonPower);
                            sharp = NumericsVector3.Lerp(skyZenith, horizonColor, horizonBlend);
                        }
                        else
                        {
                            float groundBlend = MathF.Pow(Math.Clamp(-dir.Y, 0f, 1f), 0.75f);
                            sharp = NumericsVector3.Lerp(horizonColor * 0.55f, groundNadir, groundBlend);
                        }

                        if (sunWeight > 0.001f)
                        {
                            float sunDot = MathF.Max(0f, NumericsVector3.Dot(dir, sunDir));
                            sharp += sunGlowColor * (MathF.Pow(sunDot, sunPower) * sunWeight);
                        }

                        // Prefilter toward hemisphere average as roughness increases.
                        float blur = roughness * roughness * 0.85f;
                        NumericsVector3 linear = NumericsVector3.Lerp(sharp, averageRadiance, blur);

                        pixels[offset++] = LinearToSrgbByte(linear.X);
                        pixels[offset++] = LinearToSrgbByte(linear.Y);
                        pixels[offset++] = LinearToSrgbByte(linear.Z);
                        pixels[offset++] = 255;
                    }
                }
            }
        }

        return new ShaderPreviewTexture(baseSize, baseSize, mipCount, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 2, Wrap: 1, Anisotropy: 1, MipBias: 0,
            ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube, Srgb: srgb)
        {
            AssetCacheKey = $"__procedural_spec_cube_{srgb}_{ambient.X:F4}_{ambient.Y:F4}_{ambient.Z:F4}"
        };

        static NumericsVector3 CubeFaceDirection(int face, float u, float v) => NumericsVector3.Normalize(face switch
        {
            0 => new NumericsVector3(1f, -v, -u),   // +X
            1 => new NumericsVector3(-1f, -v, u),   // -X
            2 => new NumericsVector3(u, 1f, v),     // +Y (sky)
            3 => new NumericsVector3(u, -1f, -v),   // -Y (ground)
            4 => new NumericsVector3(u, -v, 1f),    // +Z
            _ => new NumericsVector3(-u, -v, -1f)   // -Z
        });
    }

    internal static ShaderPreviewTexture CreateReflectionProbeCubeArray(NumericsVector3 ambient, bool srgb = true)
    {
        var cube = CreateReflectionProbe(ambient, srgb);
        return cube with
        {
            Dimension = ShaderPreviewTextureDimension.TextureCubeArray,
            AssetCacheKey = $"__procedural_spec_cubearray_{srgb}_{ambient.X:F4}_{ambient.Y:F4}_{ambient.Z:F4}"
        };
    }

    internal static ShaderPreviewTexture CreateOctahedralReflectionAtlas(NumericsVector3 ambient, bool srgb = true)
    {
        // Procedural octahedral 2D reflection probe atlas (URP Forward+ urp_ReflProbes_Atlas) with 6 prefiltered mips (32..1).
        const int baseSize = 32;
        const int mipCount = 6;

        int totalPixels = 0;
        for (int mip = 0; mip < mipCount; mip++)
        {
            int dim = baseSize >> mip;
            totalPixels += dim * dim;
        }

        var pixels = new byte[totalPixels * 4];
        float lum = MathF.Max(0f, 0.2126f * ambient.X + 0.7152f * ambient.Y + 0.0722f * ambient.Z);
        float scale = lum < 1e-4f ? 0f : Math.Clamp(lum / 0.05f, 0.25f, 3.0f);
        NumericsVector3 ambientTint = lum > 1e-4f
            ? new NumericsVector3(
                Math.Clamp(ambient.X / lum, 0.65f, 1.35f),
                Math.Clamp(ambient.Y / lum, 0.65f, 1.35f),
                Math.Clamp(ambient.Z / lum, 0.65f, 1.35f))
            : NumericsVector3.One;

        var skyZenith = new NumericsVector3(0.11f, 0.21f, 0.42f) * ambientTint * scale;
        var horizonColor = new NumericsVector3(0.24f, 0.28f, 0.35f) * ambientTint * scale;
        var groundNadir = new NumericsVector3(0.032f, 0.030f, 0.028f) * ambientTint * scale;
        var averageRadiance = (skyZenith * 0.35f) + (horizonColor * 0.35f) + (groundNadir * 0.30f);
        var sunDir = NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.70f, 0.65f));
        var sunGlowColor = new NumericsVector3(0.55f, 0.50f, 0.42f) * scale;

        int offset = 0;
        for (int mip = 0; mip < mipCount; mip++)
        {
            int dim = baseSize >> mip;
            float roughness = mip / (float)(mipCount - 1);
            float horizonPower = 3.0f - 2.2f * roughness;
            float sunPower = 24.0f * (1f - roughness) + 2.0f;
            float sunWeight = (1f - roughness) * (1f - roughness) * 0.45f;
            float blur = roughness * roughness * 0.85f;

            for (int y = 0; y < dim; y++)
            {
                float oy = ((y + 0.5f) / dim) * 2f - 1f;
                for (int x = 0; x < dim; x++)
                {
                    float ox = ((x + 0.5f) / dim) * 2f - 1f;
                    var dir = UnpackOctahedralDirection(ox, oy);

                    NumericsVector3 sharp;
                    if (dir.Y >= 0f)
                    {
                        float horizonBlend = MathF.Pow(1f - dir.Y, horizonPower);
                        sharp = NumericsVector3.Lerp(skyZenith, horizonColor, horizonBlend);
                    }
                    else
                    {
                        float groundBlend = MathF.Pow(Math.Clamp(-dir.Y, 0f, 1f), 0.75f);
                        sharp = NumericsVector3.Lerp(horizonColor * 0.55f, groundNadir, groundBlend);
                    }

                    if (sunWeight > 0.001f)
                    {
                        float sunDot = MathF.Max(0f, NumericsVector3.Dot(dir, sunDir));
                        sharp += sunGlowColor * (MathF.Pow(sunDot, sunPower) * sunWeight);
                    }

                    NumericsVector3 linear = NumericsVector3.Lerp(sharp, averageRadiance, blur);
                    pixels[offset++] = LinearToSrgbByte(linear.X);
                    pixels[offset++] = LinearToSrgbByte(linear.Y);
                    pixels[offset++] = LinearToSrgbByte(linear.Z);
                    pixels[offset++] = 255;
                }
            }
        }

        return new ShaderPreviewTexture(baseSize, baseSize, mipCount, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 2, Wrap: 1, Anisotropy: 1, MipBias: 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: srgb)
        {
            AssetCacheKey = $"__procedural_oct_refl_atlas_{srgb}_{ambient.X:F4}_{ambient.Y:F4}_{ambient.Z:F4}"
        };

        static NumericsVector3 UnpackOctahedralDirection(float x, float y)
        {
            float z = 1f - MathF.Abs(x) - MathF.Abs(y);
            if (z < 0f)
            {
                float nx = (1f - MathF.Abs(y)) * (x >= 0f ? 1f : -1f);
                float ny = (1f - MathF.Abs(x)) * (y >= 0f ? 1f : -1f);
                x = nx;
                y = ny;
            }
            return NumericsVector3.Normalize(new NumericsVector3(x, y, z));
        }
    }

    internal static ShaderPreviewTexture CreateProbeVolume(NumericsVector3 ambient)
    {
        float[] coefficients = [0, 0, 0, ambient.X, 0, 0, 0, ambient.Y, 0, 0, 0, ambient.Z, 1, 1, 1, 1];
        return new ShaderPreviewTexture(4, 1, 1, PreviewTextureFormat.Rgba32Float, 16, false,
            MemoryMarshal.AsBytes(coefficients.AsSpan()).ToArray(), 1, 1, 1, 0, VolumeDepth: 1,
            Dimension: ShaderPreviewTextureDimension.Texture3D);
    }

    internal static bool ContainsIgnoreCase(string text, string value) =>
        text.Contains(value, StringComparison.OrdinalIgnoreCase);
}
