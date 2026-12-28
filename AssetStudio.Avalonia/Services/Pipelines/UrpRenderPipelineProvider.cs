using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Models;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct ForwardPlusClusterCamera(
    NumericsMatrix4x4 ViewLH,
    NumericsMatrix4x4 ProjectionLH,
    float NearClip,
    float FarClip,
    bool IsOrthographic = false,
    bool FlipScreenY = true,
    int TileCountX = 16,
    int TileCountY = 9,
    int MaxZBins = 64,
    float ViewportAspect = 16f / 9f);

internal readonly record struct ForwardPlusProbeBounds(
    NumericsVector3 MinLH,
    NumericsVector3 MaxLH);

internal readonly record struct PackedUrpDecalDrawUniforms(
    NumericsMatrix4x4 NormalToWorld,
    float DecalLayerMaskFloat,
    NumericsVector4 UnityLightData,
    float EffectiveFade);

internal readonly record struct PackedUrpDualReflectionProbes(
    NumericsVector4 SpecCube0Hdr,
    NumericsVector4 SpecCube0BoxMin,
    NumericsVector4 SpecCube0BoxMax,
    NumericsVector4 SpecCube0ProbePosition,
    NumericsVector4 SpecCube0Rotation,
    NumericsVector4 SpecCube1Hdr,
    NumericsVector4 SpecCube1BoxMin,
    NumericsVector4 SpecCube1BoxMax,
    NumericsVector4 SpecCube1ProbePosition,
    NumericsVector4 SpecCube1Rotation);

internal sealed record PackedUrpAdditionalLights(
    int Count,
    int DirectionalCount,
    NumericsVector4[] Positions,
    NumericsVector4[] Colors,
    NumericsVector4[] Attenuations,
    NumericsVector4[] SpotDirections,
    NumericsVector4[] OcclusionProbes,
    NumericsVector4[] LayerMasks,
    byte[] StructuredBufferBytes,
    int StructuredBufferStride,
    byte[] ZBinBufferBytes,
    byte[] TileBufferBytes,
    NumericsVector4 FpParams0,
    NumericsVector4 FpParams1,
    NumericsVector4 FpParams2)
{
    internal byte[] StructuredBufferBytes80 { get; init; } = Array.Empty<byte>();
    internal byte[] StructuredBufferBytes84 { get; init; } = Array.Empty<byte>();

    internal byte[] GetStructuredBufferBytesForStride(int declaredStride) => declaredStride switch
    {
        UrpRenderPipelineProvider.AdditionalLightStructBytesLegacy when StructuredBufferBytes80.Length > 0 => StructuredBufferBytes80,
        UrpRenderPipelineProvider.AdditionalLightStructBytesWithLayerMask when StructuredBufferBytes84.Length > 0 => StructuredBufferBytes84,
        >= UrpRenderPipelineProvider.AdditionalLightStructBytesLegacy when declaredStride != StructuredBufferStride =>
            UrpRenderPipelineProvider.PackAdditionalLightsStructuredBuffer(
                Count, Positions, Colors, Attenuations, SpotDirections, OcclusionProbes, LayerMasks, declaredStride),
        _ => StructuredBufferBytes
    };
}

internal readonly record struct PackedMainLightShadowUniforms(
    NumericsMatrix4x4 WorldToShadow0,
    NumericsMatrix4x4 WorldToShadow1,
    NumericsMatrix4x4 WorldToShadow2,
    NumericsMatrix4x4 WorldToShadow3,
    NumericsVector4 CascadeSplitSphere0,
    NumericsVector4 CascadeSplitSphere1,
    NumericsVector4 CascadeSplitSphere2,
    NumericsVector4 CascadeSplitSphere3,
    NumericsVector4 CascadeSplitSphereRadii,
    NumericsVector4 ShadowParams,
    NumericsVector4 ShadowmapSize,
    NumericsVector4 ShadowOffset0,
    NumericsVector4 ShadowOffset1,
    NumericsVector4 ShadowOffset2,
    NumericsVector4 ShadowOffset3)
{
    public NumericsMatrix4x4 WorldToShadow4 { get; init; }
    public NumericsVector4 ShadowFadeParams { get; init; }
    public int CascadeCount { get; init; } = 1;
    public NumericsVector4[] CascadeAtlasRects { get; init; } = Array.Empty<NumericsVector4>();
}

internal readonly record struct PackedAdditionalLightShadowUniforms(
    NumericsMatrix4x4[] WorldToShadow,
    NumericsVector4[] ShadowParams,
    NumericsVector4 ShadowOffset0,
    NumericsVector4 ShadowOffset1,
    NumericsVector4 ShadowmapSize,
    NumericsVector4 ShadowFadeParams);

/// <summary>
/// Modular Universal Render Pipeline (URP 7-17 / Unity 6 + Shader Graph) runtime emulator.
/// Provides SRP Batcher uniforms (<c>UnityPerMaterial</c>, <c>UnityPerDraw</c>, <c>UnityPerCamera</c>/<c>UnityPerFrame</c>),
/// URP main/additional lights + Forward+ cluster tables (<c>urp_ZBinBuffer</c>, <c>urp_TileBuffer</c>, <c>_FPParams0..2</c>),
/// URP global textures (<c>_ScreenSpaceOcclusionTexture</c> white 1.0, opaque/depth/normals/shadows),
/// and deferred <c>UniversalGBuffer</c> MRT capture + resolve fallback.
/// </summary>
internal sealed class UrpRenderPipelineProvider : IRenderPipelineProvider
{
    internal const int MaxAdditionalLights = 256; // URP desktop shader array capacity
    internal const int MaxPerObjectAdditionalLights = 8;
    internal const int AdditionalLightStructBytesLegacy = 80;       // Pre-URP-14: 5 * float4 (position, color, attenuation, spotDir, occlusionProbeChannels)
    internal const int AdditionalLightStructBytesWithLayerMask = 84; // URP-14+ / Unity 6: 5 * float4 + uint layerMask
    internal const int AdditionalLightBufferStride = AdditionalLightStructBytesLegacy;
    private const int ForwardPlusZBinEntries = 1024;   // 1024 * uint4 (16 bytes each)
    private const int ForwardPlusTileEntries = 256;    // 256 * uint4 (16 bytes each)
    internal static readonly NumericsVector4 DefaultOcclusionProbeChannel = new(-1f, 0f, 0f, 0f);
    // In URP UnityPerDraw, unity_RenderingLayer is float4 read via asuint(unity_RenderingLayer.x) (or uint4 in Unity 6),
    // while _MainLightLayerMask is uint (or float read via asuint). 0x3FFFFFFFu as IEEE-754 float (~1.99999988f) has
    // all lower 30 bits set (including bit 0) AND truncates to 1u if read as uint; PackConstantsInto also expands this
    // sentinel to 0xFFFFFFFFu for uint/int parameters so every uint/float combination overlaps on all layers.
    internal static readonly float AllRenderingLayerBitsFloat = BitConverter.UInt32BitsToSingle(0x3FFFFFFFu);
    internal static readonly float AllLightLayerMaskFloat = AllRenderingLayerBitsFloat;

    private static readonly HashSet<string> AuxiliaryPassModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DepthOnly",
        "DepthNormals",
        "DepthNormalsOnly",
        "ShadowCaster",
        "Meta",
        "MotionVectors",
        "XRMotionVectors",
        "SceneSelectionPass",
        "ScenePickingPass",
        "Picking",
        "Selection",
        "FullScreenDebug"
    };

    private static readonly HashSet<string> NonUrpPipelinePassModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ForwardBase",
        "ForwardAdd",
        "Deferred",
        "PrepassBase",
        "PrepassFinal",
        "Vertex",
        "VertexLMRGBM",
        "VertexLM",
        "GBuffer",
        "Forward",
        "ForwardOnly",
        "DistortionVectors",
        "TransparentDepthPrepass",
        "TransparentDepthPostpass",
        "TransparentBackface",
        "DepthForwardOnly",
        "RayTracingPrepass"
    };

    private static readonly string[] PreferredDecalModes =
    [
        "DecalMeshForwardEmissive",
        "DecalProjectorForwardEmissive",
        "UniversalDecalScreenSpaceMesh",
        "UniversalDecalScreenSpaceProjector",
        "UniversalDecalDBufferMesh",
        "UniversalDecalDBufferProjector",
        "UniversalDecalGBufferMesh",
        "UniversalDecalGBufferProjector",
        "DecalScreenSpaceMesh",
        "DecalScreenSpaceProjector",
        "DBufferMesh",
        "DBufferProjector",
        "DecalGBufferMesh",
        "DecalGBufferProjector"
    ];

    internal static UrpRenderPipelineProvider Instance { get; } = new();

    private UrpRenderPipelineProvider() { }

    public RenderPipelineKind Kind => RenderPipelineKind.Urp;
    public string DisplayName => "URP";
    public int Priority => 200;
    public bool AllowRelaxedKeywordMatching => true;
    public bool AllowSoftUniformFallbacks => true;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        RenderPipelineDetector.Detect(subShader, reader.Name) == RenderPipelineKind.Urp;

    internal static ShaderPreviewPassDefinition? Select2DPass(IEnumerable<ShaderPreviewPassDefinition> passes)
    {
        ShaderPreviewPassDefinition? unlit = null;
        foreach (var pass in passes)
        {
            if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram) continue;
            if (IsMode(pass, "Universal2D")) return pass;
            if (IsMode(pass, "SRPDefaultUnlit") || IsMode(pass, "Always") || pass.LightMode.Length == 0)
                unlit ??= pass;
        }
        return unlit;
    }

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter) =>
        reader.SubShaders.FirstOrDefault(sub =>
            CanHandle(reader, sub) &&
            sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasGraphicsProgram));

    internal ShaderPreviewSubShader? SelectSceneSubShader(ShaderPreviewReader reader) =>
        reader.SubShaders.FirstOrDefault(sub =>
        {
            if (sub.Tags.TryGetValue("RenderPipeline", out var tag) && !string.IsNullOrWhiteSpace(tag))
                return CanHandle(reader, sub) && sub.Passes.Any(p => p.HasGraphicsProgram || p.Type == PassType.Use);
            return sub.Passes.Any(p => p.Type == PassType.Use || IsColorPass(reader, p, sub.Passes, BuiltInLightingPass.None, 1));
        });

    public bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount)
    {
        if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
        {
            return false;
        }
        if (AuxiliaryPassModes.Contains(pass.LightMode))
        {
            return false;
        }

        bool hasForward = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsForwardPass(p.LightMode));
        if (hasForward)
        {
            // Render UniversalForward / UniversalForwardOnly / LightweightForward alongside explicit secondary SRPDefaultUnlit passes.
            return IsForwardPass(pass.LightMode)
                || (IsMode(pass, "SRPDefaultUnlit") && IsExplicitSecondaryPass(pass));
        }

        bool hasGBuffer = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "UniversalGBuffer"));
        bool hasPrimarySrpUnlit = allPasses.Any(p =>
            p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "SRPDefaultUnlit") && !IsExplicitSecondaryPass(p));
        if (hasGBuffer && !hasPrimarySrpUnlit)
        {
            // Deferred-only shader (no UniversalForward): select UniversalGBuffer plus explicit secondary SRPDefaultUnlit passes.
            return IsMode(pass, "UniversalGBuffer")
                || (IsMode(pass, "SRPDefaultUnlit") && IsExplicitSecondaryPass(pass));
        }

        bool hasSrpUnlit = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "SRPDefaultUnlit"));
        if (hasSrpUnlit)
        {
            return IsMode(pass, "SRPDefaultUnlit");
        }

        if (hasGBuffer)
        {
            return IsMode(pass, "UniversalGBuffer");
        }

        bool hasUniversal2D = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "Universal2D"));
        if (hasUniversal2D)
        {
            return IsMode(pass, "Universal2D");
        }

        bool hasAlways = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "Always") && !IsShadowOnly(reader, p));
        if (hasAlways)
        {
            return IsMode(pass, "Always") && !IsShadowOnly(reader, pass);
        }

        // Keep UniversalDecal* non-blocking: skip decals when standard color passes exist,
        // and select a single preferred decal pass only for decal-only shaders.
        bool hasAnyDecal = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsDecalPass(p.LightMode));
        if (hasAnyDecal)
        {
            if (!IsDecalPass(pass.LightMode))
            {
                return false;
            }
            foreach (string preferredMode in PreferredDecalModes)
            {
                if (allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, preferredMode)))
                {
                    return IsMode(pass, preferredMode);
                }
            }

            var firstDecal = allPasses.FirstOrDefault(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsDecalPass(p.LightMode));
            return ReferenceEquals(firstDecal, pass);
        }

        // Unity draws a pass without a LightMode tag as SRPDefaultUnlit.
        bool hasUntaggedPass = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && string.IsNullOrEmpty(p.LightMode));
        if (hasUntaggedPass)
        {
            return string.IsNullOrEmpty(pass.LightMode);
        }

        // Custom LightMode fallback (e.g. custom RendererFeature passes such as UseColorTexture)
        // when no standard URP color/unlit/GBuffer/2D/Always/decal/untagged pass exists,
        // while rejecting Built-in/Legacy/HDRP LightModes so URP subshaders keep priority.
        if (!string.IsNullOrEmpty(pass.LightMode) && NonUrpPipelinePassModes.Contains(pass.LightMode))
        {
            return false;
        }
        return !IsShadowOnly(reader, pass);
    }

    internal static bool IsDeferredRenderingMode(Scene3DUrpRendererSettings? settings) =>
        settings != null && UrpDeferredPipelineCoordinator.IsDeferredPath(settings.Value.RenderingMode);

    internal static bool IsDeferredPlusRenderingMode(Scene3DUrpRendererSettings? settings) =>
        settings != null && UrpDeferredPipelineCoordinator.IsDeferredPlusPath(settings.Value.RenderingMode);

    internal static UrpRenderingPathMode GetRenderingPathMode(Scene3DUrpRendererSettings? settings) =>
        UrpDeferredPipelineCoordinator.NormalizeRenderingMode(settings?.RenderingMode ?? 0);

    internal static UrpMaterialPassClassification ClassifyMaterialPasses(
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Material? material = null)
    {
        var descriptors = new UrpPassDescriptor[passes.Count];
        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            bool disabled = pass.Type != PassType.Normal || !pass.HasGraphicsProgram || IsPassDisabledByMaterial(material, pass);
            descriptors[i] = new UrpPassDescriptor(
                pass.Name,
                pass.HasLightModeTag ? pass.LightMode : string.Empty,
                pass.HasGraphicsProgram,
                disabled);
        }
        return UrpDeferredPipelineCoordinator.ClassifyPasses(descriptors);
    }

    internal static UrpDeferredRoutingDecision RouteMaterialPass(
        string materialName,
        string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Scene3DUrpRendererSettings? settings,
        bool isTransparent = false,
        Material? material = null,
        bool deferredResolveAvailable = true)
    {
        var descriptors = new UrpPassDescriptor[passes.Count];
        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            bool disabled = pass.Type != PassType.Normal || !pass.HasGraphicsProgram || IsPassDisabledByMaterial(material, pass);
            descriptors[i] = new UrpPassDescriptor(
                pass.Name,
                pass.HasLightModeTag ? pass.LightMode : string.Empty,
                pass.HasGraphicsProgram,
                disabled);
        }
        return UrpDeferredPipelineCoordinator.RouteMaterial(
            materialName,
            shaderName,
            descriptors,
            isTransparent,
            GetRenderingPathMode(settings),
            deferredResolveAvailable);
    }

    internal static bool IsDeferredGBufferPass(ShaderPreviewPassDefinition pass) =>
        pass.Type == PassType.Normal && pass.HasGraphicsProgram && IsMode(pass, "UniversalGBuffer");

    internal static bool IsDeferredGBufferPass(LegacyShaderPreviewPass pass) =>
        IsMode(pass.LightMode, "UniversalGBuffer");

    internal static bool IsTransparentSurface(
        ShaderPreviewSubShader subShader,
        Material? material = null,
        IReadOnlyDictionary<string, NumericsVector4>? values = null,
        int renderQueue = 2000)
    {
        if (renderQueue > 2500)
        {
            return true;
        }
        if (values != null && values.TryGetValue("_Surface", out var surface) && surface.X >= 0.5f)
        {
            return true;
        }
        if (material?.stringTagMap is { Length: > 0 } tagMap)
        {
            for (int i = 0; i < tagMap.Length; i++)
            {
                if (string.Equals(tagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(tagMap[i].Value?.Trim(), "Transparent", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return subShader.Tags.TryGetValue("RenderType", out string? renderType)
            && string.Equals(renderType.Trim(), "Transparent", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Selects URP color passes with explicit awareness of the active URP renderer mode (<c>RenderingMode == 1</c> Deferred)
    /// and surface transparency. In URP Deferred mode, opaque shaders exposing <c>UniversalGBuffer</c> (and not marked
    /// <c>UniversalForwardOnly</c>) route to the dedicated GBuffer MRT pass, while transparent and forward-only materials
    /// continue through the forward pass composited over the resolved deferred buffer.
    /// </summary>
    internal bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount,
        Scene3DUrpRendererSettings? urpSettings,
        bool isTransparent = false)
    {
        if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram || AuxiliaryPassModes.Contains(pass.LightMode))
        {
            return false;
        }

        if (IsDeferredRenderingMode(urpSettings) && !isTransparent)
        {
            bool hasForwardOnly = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "UniversalForwardOnly"));
            bool hasGBuffer = allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && IsMode(p, "UniversalGBuffer"));
            if (hasGBuffer && !hasForwardOnly)
            {
                return IsMode(pass, "UniversalGBuffer")
                    || (IsMode(pass, "SRPDefaultUnlit") && IsExplicitSecondaryPass(pass));
            }
        }

        return IsColorPass(reader, pass, allPasses, lightingPass, lightCount);
    }

    internal static ShaderPreviewPassDefinition? SelectDeferredOrForwardColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Scene3DUrpRendererSettings? urpSettings,
        bool isTransparent = false,
        Material? material = null)
    {
        if (IsDeferredRenderingMode(urpSettings) && !isTransparent)
        {
            bool hasForwardOnly = passes.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram
                && IsMode(p, "UniversalForwardOnly") && !IsPassDisabledByMaterial(material, p));
            if (!hasForwardOnly)
            {
                var gbuffer = passes.FirstOrDefault(p => IsDeferredGBufferPass(p) && !IsPassDisabledByMaterial(material, p));
                if (gbuffer != null)
                {
                    return gbuffer;
                }
            }
        }

        foreach (var pass in passes)
        {
            if (!IsPassDisabledByMaterial(material, pass)
                && Instance.IsColorPass(reader, pass, passes, BuiltInLightingPass.None, 1, urpSettings, isTransparent))
            {
                return pass;
            }
        }

        return null;
    }

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildDeferredGBufferPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> baseKeywords,
        Scene3DUrpRendererSettings? settings,
        bool preferOctahedralNormals = true,
        bool hasMainLightShadows = false,
        bool softShadows = false,
        bool hasLightmaps = false,
        bool isLwrp = false,
        int cascadeCount = 1)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        var keywords = new HashSet<string>(baseKeywords, StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        bool effectiveLwrp = isLwrp || (settings is { } s && LwrpPipelineRules.IsLwrpGeneration(s.UrpGeneration));
        bool useOct = !effectiveLwrp && (preferOctahedralNormals || (settings?.AccurateGbufferNormals == true));

        if (useOct && declared.Contains("_GBUFFER_NORMALS_OCT"))
        {
            keywords.Add("_GBUFFER_NORMALS_OCT");
            allowed.Add("_GBUFFER_NORMALS_OCT");
        }
        else
        {
            keywords.Remove("_GBUFFER_NORMALS_OCT");
        }

        keywords.Remove("_MAIN_LIGHT_SHADOWS");
        keywords.Remove("_MAIN_LIGHT_SHADOWS_CASCADE");
        keywords.Remove("_MAIN_LIGHT_SHADOWS_SCREEN");
        keywords.Remove("_SHADOWS_SOFT");
        keywords.Remove("_SHADOWS_SOFT_HIGH");
        keywords.Remove("_SHADOWS_SOFT_MEDIUM");
        keywords.Remove("_SHADOWS_SOFT_LOW");
        if (hasMainLightShadows)
        {
            if (!effectiveLwrp && settings is { ScreenSpaceShadowsEnabled: true } && declared.Contains("_MAIN_LIGHT_SHADOWS_SCREEN"))
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS_SCREEN");
                allowed.Add("_MAIN_LIGHT_SHADOWS_SCREEN");
            }
            else if (cascadeCount > 1 && declared.Contains("_MAIN_LIGHT_SHADOWS_CASCADE"))
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                allowed.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                if (declared.Contains("_MAIN_LIGHT_SHADOWS"))
                {
                    allowed.Add("_MAIN_LIGHT_SHADOWS");
                }
            }
            else if (declared.Contains("_MAIN_LIGHT_SHADOWS"))
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS");
                allowed.Add("_MAIN_LIGHT_SHADOWS");
            }
            else if (declared.Contains("_MAIN_LIGHT_SHADOWS_CASCADE"))
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                allowed.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
            }
            if (softShadows)
            {
                string[] softOrder = ["_SHADOWS_SOFT_HIGH", "_SHADOWS_SOFT", "_SHADOWS_SOFT_MEDIUM", "_SHADOWS_SOFT_LOW"];
                bool picked = false;
                foreach (string softKw in softOrder)
                {
                    if (declared.Contains(softKw))
                    {
                        allowed.Add(softKw);
                        if (!picked)
                        {
                            keywords.Add(softKw);
                            picked = true;
                        }
                    }
                }
            }
        }

        if (!hasLightmaps)
        {
            keywords.Remove("LIGHTMAP_ON");
            keywords.Remove("DIRLIGHTMAP_COMBINED");
            keywords.Remove("SHADOWS_SHADOWMASK");
        }
        else
        {
            if (declared.Contains("LIGHTMAP_ON")) allowed.Add("LIGHTMAP_ON");
            if (declared.Contains("DIRLIGHTMAP_COMBINED")) allowed.Add("DIRLIGHTMAP_COMBINED");
            if (declared.Contains("SHADOWS_SHADOWMASK")) allowed.Add("SHADOWS_SHADOWMASK");
        }

        keywords.Remove("_DBUFFER_MRT1");
        keywords.Remove("_DBUFFER_MRT2");
        keywords.Remove("_DBUFFER_MRT3");
        keywords.Remove("_DECAL_LAYERS");
        keywords.Remove("_WRITE_RENDERING_LAYERS");
        keywords.Remove("_LIGHT_LAYERS");
        if (!effectiveLwrp && settings is { DecalTechnique: 1 } decalSettings)
        {
            string mrtKw = decalSettings.DBufferSurfaceData switch
            {
                1 => "_DBUFFER_MRT2",
                2 => "_DBUFFER_MRT3",
                _ => "_DBUFFER_MRT1"
            };
            if (declared.Contains(mrtKw))
            {
                keywords.Add(mrtKw);
                allowed.Add(mrtKw);
            }
            if (decalSettings.DecalLayers && declared.Contains("_DECAL_LAYERS"))
            {
                keywords.Add("_DECAL_LAYERS");
                allowed.Add("_DECAL_LAYERS");
            }
        }
        if (!effectiveLwrp && settings is { } layerSettings)
        {
            if (layerSettings.LightLayers && declared.Contains("_LIGHT_LAYERS"))
            {
                keywords.Add("_LIGHT_LAYERS");
                allowed.Add("_LIGHT_LAYERS");
            }
            if ((layerSettings.DecalLayers || layerSettings.LightLayers) && declared.Contains("_WRITE_RENDERING_LAYERS"))
            {
                keywords.Add("_WRITE_RENDERING_LAYERS");
                allowed.Add("_WRITE_RENDERING_LAYERS");
            }
        }

        if (settings is { ReflectionProbeBlending: true } && declared.Contains("_REFLECTION_PROBE_BLENDING"))
        {
            keywords.Add("_REFLECTION_PROBE_BLENDING");
            allowed.Add("_REFLECTION_PROBE_BLENDING");
        }
        if (settings is { ReflectionProbeBoxProjection: true } && declared.Contains("_REFLECTION_PROBE_BOX_PROJECTION"))
        {
            keywords.Add("_REFLECTION_PROBE_BOX_PROJECTION");
            allowed.Add("_REFLECTION_PROBE_BOX_PROJECTION");
        }

        return (keywords, allowed);
    }

    internal static ShaderPreviewPassDefinition? FindDepthNormalsPass(
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Material? material = null)
    {
        foreach (var pass in passes)
        {
            if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
                continue;
            if (!IsMode(pass, "DepthNormals") && !IsMode(pass, "DepthNormalsOnly"))
                continue;
            if (IsPassDisabledByMaterial(material, pass))
                continue;
            return pass;
        }
        return null;
    }

    internal static ShaderPreviewPassDefinition SelectDecalProjectorPass(
        string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Scene3DUrpRendererSettings? settings,
        Material? material = null)
    {
        bool screenSpace = settings is { DecalTechnique: 2 };
        bool deferred = settings is { IsDeferred: true, DecalTechnique: not 1 and not 2 };
        string[] order = screenSpace
            ? [
                "DecalScreenSpaceProjector", "UniversalDecalScreenSpaceProjector",
                "DecalScreenSpaceMesh", "UniversalDecalScreenSpaceMesh",
                "DecalProjectorForwardEmissive", "DecalMeshForwardEmissive",
                "DBufferProjector", "UniversalDecalDBufferProjector",
                "DBufferMesh", "UniversalDecalDBufferMesh",
                "DecalGBufferProjector", "UniversalDecalGBufferProjector",
                "DecalGBufferMesh", "UniversalDecalGBufferMesh"
            ]
            : deferred
                ? [
                    "DecalGBufferProjector", "UniversalDecalGBufferProjector",
                    "DecalGBufferMesh", "UniversalDecalGBufferMesh",
                    "DBufferProjector", "UniversalDecalDBufferProjector",
                    "DBufferMesh", "UniversalDecalDBufferMesh",
                    "DecalProjectorForwardEmissive", "DecalMeshForwardEmissive",
                    "DecalScreenSpaceProjector", "UniversalDecalScreenSpaceProjector",
                    "DecalScreenSpaceMesh", "UniversalDecalScreenSpaceMesh"
                ]
                : [
                    "DBufferProjector", "UniversalDecalDBufferProjector",
                    "DBufferMesh", "UniversalDecalDBufferMesh",
                    "DecalGBufferProjector", "UniversalDecalGBufferProjector",
                    "DecalGBufferMesh", "UniversalDecalGBufferMesh",
                    "DecalProjectorForwardEmissive", "DecalMeshForwardEmissive",
                    "DecalScreenSpaceProjector", "UniversalDecalScreenSpaceProjector",
                    "DecalScreenSpaceMesh", "UniversalDecalScreenSpaceMesh"
                ];

        foreach (string mode in order)
        {
            foreach (var pass in passes)
            {
                if (pass.Type == PassType.Normal && pass.HasGraphicsProgram && IsMode(pass, mode) && !IsPassDisabledByMaterial(material, pass))
                {
                    return pass;
                }
            }
        }

        throw new NotSupportedException($"'{shaderName}' has no Direct3D 11 URP DecalProjector pass.");
    }

    internal static ShaderPreviewPassDefinition? FindDecalProjectorEmissivePass(
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Material? material = null)
    {
        foreach (var pass in passes)
        {
            if (pass.Type == PassType.Normal
                && pass.HasGraphicsProgram
                && (IsMode(pass, "DecalProjectorForwardEmissive") || IsMode(pass, "DecalMeshForwardEmissive"))
                && !IsPassDisabledByMaterial(material, pass))
            {
                return pass;
            }
        }
        return null;
    }

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildDecalProjectorPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> baseKeywords,
        Scene3DUrpRendererSettings? settings)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        var keywords = new HashSet<string>(baseKeywords, StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        bool isLwrp = settings is { } s && LwrpPipelineRules.IsLwrpGeneration(s.UrpGeneration);

        keywords.Remove("_DBUFFER_MRT1");
        keywords.Remove("_DBUFFER_MRT2");
        keywords.Remove("_DBUFFER_MRT3");
        keywords.Remove("_DECAL_NORMAL_BLEND_LOW");
        keywords.Remove("_DECAL_NORMAL_BLEND_MEDIUM");
        keywords.Remove("_DECAL_NORMAL_BLEND_HIGH");
        keywords.Remove("_DECAL_LAYERS");
        keywords.Remove("_WRITE_RENDERING_LAYERS");

        if (!isLwrp && (IsMode(pass, "DBufferProjector") || IsMode(pass, "UniversalDecalDBufferProjector")
            || IsMode(pass, "DBufferMesh") || IsMode(pass, "UniversalDecalDBufferMesh")))
        {
            string mrtKw = (settings?.DBufferSurfaceData ?? 0) switch
            {
                1 => "_DBUFFER_MRT2",
                2 => "_DBUFFER_MRT3",
                _ => "_DBUFFER_MRT1"
            };
            if (declared.Contains(mrtKw))
            {
                keywords.Add(mrtKw);
                allowed.Add(mrtKw);
            }
        }
        else if (!isLwrp && (IsMode(pass, "DecalScreenSpaceProjector") || IsMode(pass, "UniversalDecalScreenSpaceProjector")
            || IsMode(pass, "DecalScreenSpaceMesh") || IsMode(pass, "UniversalDecalScreenSpaceMesh")
            || IsMode(pass, "DecalGBufferProjector") || IsMode(pass, "UniversalDecalGBufferProjector")
            || IsMode(pass, "DecalGBufferMesh") || IsMode(pass, "UniversalDecalGBufferMesh")))
        {
            string normalBlendKw = (settings?.DecalNormalBlend ?? 0) switch
            {
                1 => "_DECAL_NORMAL_BLEND_MEDIUM",
                2 => "_DECAL_NORMAL_BLEND_HIGH",
                _ => "_DECAL_NORMAL_BLEND_LOW"
            };
            if (declared.Contains(normalBlendKw))
            {
                keywords.Add(normalBlendKw);
                allowed.Add(normalBlendKw);
            }
            foreach (string alt in new[] { "_DECAL_NORMAL_BLEND_LOW", "_DECAL_NORMAL_BLEND_MEDIUM", "_DECAL_NORMAL_BLEND_HIGH" })
            {
                if (declared.Contains(alt))
                    allowed.Add(alt);
            }
        }

        if (!isLwrp && settings is { DecalLayers: true } && declared.Contains("_DECAL_LAYERS"))
        {
            keywords.Add("_DECAL_LAYERS");
            allowed.Add("_DECAL_LAYERS");
        }
        if (!isLwrp && settings is { } ls && (ls.DecalLayers || ls.LightLayers) && declared.Contains("_WRITE_RENDERING_LAYERS"))
        {
            keywords.Add("_WRITE_RENDERING_LAYERS");
            allowed.Add("_WRITE_RENDERING_LAYERS");
        }

        return (keywords, allowed);
    }

    internal static bool ComputeDecalProjectorDrawParams(
        in Scene3DHdrpDecalProjectorInfo projector,
        NumericsVector3 eyeUnity,
        float globalMaxDrawDistance,
        float materialDecalBlend,
        out PackedUrpDecalDrawUniforms uniforms)
    {
        uniforms = default;
        if (projector is null)
            return false;

        float drawDist = float.IsFinite(projector.DrawDistance) ? MathF.Max(0f, projector.DrawDistance) : 0f;
        float globalDist = float.IsFinite(globalMaxDrawDistance) && globalMaxDrawDistance > 0f ? globalMaxDrawDistance : 1000f;
        float radius = float.IsFinite(projector.BoundingRadius) ? MathF.Max(0f, projector.BoundingRadius) : 0f;
        float cullDist = MathF.Min(drawDist, globalDist) + radius;

        float dist = NumericsVector3.Distance(eyeUnity, projector.BoundingCenterLH);
        if (!float.IsFinite(dist) || dist >= cullDist)
            return false;

        float fadeScale = float.IsFinite(projector.FadeScale) ? Math.Clamp(projector.FadeScale, 0f, 1f) : 0.9f;
        float denom = cullDist * (1f - fadeScale);
        float fadeDist = fadeScale >= 1f || denom <= 1e-6f
            ? 1f
            : Math.Clamp((cullDist - dist) / denom, 0f, 1f);

        float projectorFade = float.IsFinite(projector.FadeFactor) ? Math.Clamp(projector.FadeFactor, 0f, 1f) : 1f;
        float matBlend = float.IsFinite(materialDecalBlend) ? Math.Clamp(materialDecalBlend, 0f, 1f) : 1f;
        float effectiveFade = fadeDist * projectorFade * matBlend;
        if (!float.IsFinite(effectiveFade) || effectiveFade <= 0f)
            return false;

        // URP DecalEntityManager.cs squared angle-fade remap:
        // angleFadeX = 1 - (0.25 - angleStart) / range, angleFadeY = -0.25 / range.
        float startDeg = float.IsFinite(projector.StartAngleFade) ? Math.Clamp(projector.StartAngleFade, 0f, 180f) : 180f;
        float endDeg = float.IsFinite(projector.EndAngleFade) ? Math.Clamp(projector.EndAngleFade, 0f, 180f) : 180f;
        float angleFadeX = 0f;
        float angleFadeY = 0f;
        if (startDeg < 180f)
        {
            float angleStart = startDeg / 180f;
            float angleEnd = endDeg / 180f;
            float range = MathF.Max(0.0001f, angleEnd - angleStart);
            angleFadeX = 1f - (0.25f - angleStart) / range;
            angleFadeY = -0.25f / range;
        }

        var q = projector.ResolvedRotationLH;
        var rot = NumericsMatrix4x4.CreateFromQuaternion(q.LengthSquared() > 1e-8f ? System.Numerics.Quaternion.Normalize(q) : System.Numerics.Quaternion.Identity);
        float uvScaleX = float.IsFinite(projector.UVScale.X) ? projector.UVScale.X : 1f;
        float uvScaleY = float.IsFinite(projector.UVScale.Y) ? projector.UVScale.Y : 1f;
        float uvBiasX = float.IsFinite(projector.UVBias.X) ? projector.UVBias.X : 0f;
        float uvBiasY = float.IsFinite(projector.UVBias.Y) ? projector.UVBias.Y : 0f;

        var normalToWorld = new NumericsMatrix4x4(
            rot.M11, rot.M12, rot.M13, uvScaleX,
            rot.M31, rot.M32, rot.M33, uvScaleY,
            rot.M21, rot.M22, rot.M23, uvBiasX,
            effectiveFade, angleFadeX, angleFadeY, uvBiasY);

        uniforms = new PackedUrpDecalDrawUniforms(
            NormalToWorld: normalToWorld,
            DecalLayerMaskFloat: BitConverter.UInt32BitsToSingle(projector.DecalLayerMask),
            UnityLightData: new NumericsVector4(1f, 1f, 1f, 0f),
            EffectiveFade: effectiveFade);
        return true;
    }

    internal static PackedUrpDualReflectionProbes PackDualReflectionProbeUniforms(
        NumericsVector3 boxMin0LH,
        NumericsVector3 boxMax0LH,
        NumericsVector3 probePos0LH,
        System.Numerics.Quaternion rotation0,
        float blendDistance0,
        bool boxProjection0,
        int importance0,
        NumericsVector4 hdr0,
        bool hasSecondProbe,
        NumericsVector3 boxMin1LH,
        NumericsVector3 boxMax1LH,
        NumericsVector3 probePos1LH,
        System.Numerics.Quaternion rotation1,
        float blendDistance1,
        bool boxProjection1,
        int importance1,
        NumericsVector4 hdr1,
        float blendWeight0)
    {
        float w0 = float.IsFinite(blendWeight0) ? Math.Clamp(blendWeight0, 0f, 1f) : 1f;
        float safeBlend0 = float.IsFinite(blendDistance0) ? MathF.Max(blendDistance0, 1e-4f) : 1e-4f;
        var q0 = rotation0.LengthSquared() > 1e-8f ? System.Numerics.Quaternion.Normalize(rotation0) : System.Numerics.Quaternion.Identity;

        // URP 10-14 uses unity_SpecCube0_BoxMin.w = blendWeight0;
        // URP 17 GlobalIllumination.hlsl uses unity_SpecCube1_BoxMin.w = importanceSign (+1/0/-1) and BoxMax.w >= 1e-4f.
        var spec0BoxMin = new NumericsVector4(boxMin0LH, hasSecondProbe ? w0 : 1f);
        var spec0BoxMax = new NumericsVector4(boxMax0LH, safeBlend0);
        var spec0Pos = new NumericsVector4(probePos0LH, boxProjection0 ? 1f : 0f);
        var spec0Rot = new NumericsVector4(q0.X, q0.Y, q0.Z, q0.W);

        if (!hasSecondProbe)
        {
            return new PackedUrpDualReflectionProbes(
                hdr0, spec0BoxMin, spec0BoxMax, spec0Pos, spec0Rot,
                hdr0, new NumericsVector4(boxMin0LH, 0f), spec0BoxMax, spec0Pos, spec0Rot);
        }

        float safeBlend1 = float.IsFinite(blendDistance1) ? MathF.Max(blendDistance1, 1e-4f) : 1e-4f;
        var q1 = rotation1.LengthSquared() > 1e-8f ? System.Numerics.Quaternion.Normalize(rotation1) : System.Numerics.Quaternion.Identity;
        float importanceSign = importance0 > importance1 ? 1f : importance0 < importance1 ? -1f : 0f;

        return new PackedUrpDualReflectionProbes(
            SpecCube0Hdr: hdr0,
            SpecCube0BoxMin: spec0BoxMin,
            SpecCube0BoxMax: spec0BoxMax,
            SpecCube0ProbePosition: spec0Pos,
            SpecCube0Rotation: spec0Rot,
            SpecCube1Hdr: hdr1,
            SpecCube1BoxMin: new NumericsVector4(boxMin1LH, importanceSign),
            SpecCube1BoxMax: new NumericsVector4(boxMax1LH, safeBlend1),
            SpecCube1ProbePosition: new NumericsVector4(probePos1LH, boxProjection1 ? 1f : 0f),
            SpecCube1Rotation: new NumericsVector4(q1.X, q1.Y, q1.Z, q1.W));
    }

    private static bool IsPassDisabledByMaterial(Material? material, ShaderPreviewPassDefinition pass) =>
        ShaderPassFilter.IsPassDisabledByMaterial(material, pass);

    public void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values)
    {
        // URP Lit/Unlit/Shader Graph common base defaults when properties are omitted.
        values.TryAdd("_BaseColor", NumericsVector4.One);
        values.TryAdd("_Color", NumericsVector4.One);
        values.TryAdd("_SpecColor", new NumericsVector4(0.2f, 0.2f, 0.2f, 1f));
        values.TryAdd("_Cutoff", new NumericsVector4(0.5f, 0, 0, 0));
        values.TryAdd("_Smoothness", new NumericsVector4(0.5f, 0, 0, 0));
        values.TryAdd("_Metallic", NumericsVector4.Zero);
        values.TryAdd("_BumpScale", new NumericsVector4(1f, 0, 0, 0));
        values.TryAdd("_OcclusionStrength", new NumericsVector4(1f, 0, 0, 0));
        values.TryAdd("_EmissionColor", NumericsVector4.Zero);
        values.TryAdd("_BlitScaleBias", new NumericsVector4(1, 1, 0, 0));
        values.TryAdd("_BlitMipLevel", NumericsVector4.Zero);

        // Safe URP ShaderLab render-state property defaults (never overwriting serialized material values).
        values.TryAdd("_Cull", new NumericsVector4(2f, 0, 0, 0));          // Back
        values.TryAdd("_ZWrite", new NumericsVector4(1f, 0, 0, 0));        // On
        values.TryAdd("_ZTest", new NumericsVector4(4f, 0, 0, 0));         // LEqual
        values.TryAdd("_SrcBlend", new NumericsVector4(1f, 0, 0, 0));      // One
        values.TryAdd("_DstBlend", new NumericsVector4(0f, 0, 0, 0));      // Zero
        values.TryAdd("_SrcBlendAlpha", new NumericsVector4(1f, 0, 0, 0)); // One
        values.TryAdd("_DstBlendAlpha", new NumericsVector4(0f, 0, 0, 0)); // Zero
        values.TryAdd("_AlphaToMask", NumericsVector4.Zero);               // Off
    }

    public void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots) =>
        ConfigureKeywords(reader, subShader, material, enabledKeywords, values, textureSlots, linearColorSpace: true);

    public void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots,
        bool linearColorSpace)
    {
        if (linearColorSpace)
        {
            enabledKeywords.Remove("UNITY_COLORSPACE_GAMMA");
        }
        else
        {
            enabledKeywords.Add("UNITY_COLORSPACE_GAMMA");
        }
        // Strip runtime/scene-incompatible keywords (instancing, lightmaps, APV, shadows, Forward+ clusters,
        // light layers, DBuffer, debug modes) so URP never actively requests broken preview variants.
        enabledKeywords.ExceptWith(UrpPipelineRules.UnsupportedUniversalKeywordSet);
        enabledKeywords.Remove("LIGHTMAP_ON");
        enabledKeywords.Remove("DYNAMICLIGHTMAP_ON");
        enabledKeywords.Remove("DIRLIGHTMAP_COMBINED");

        if (LwrpPipelineRules.IsLwrpSubShader(subShader, reader.Name))
        {
            enabledKeywords.Remove("_FORWARD_PLUS");
            enabledKeywords.Remove("_CLUSTER_LIGHT_LOOP");
            enabledKeywords.Remove("_DBUFFER_MRT1");
            enabledKeywords.Remove("_DBUFFER_MRT2");
            enabledKeywords.Remove("_DBUFFER_MRT3");
            enabledKeywords.Remove("_DECAL_LAYERS");
            enabledKeywords.Remove("_WRITE_RENDERING_LAYERS");
            enabledKeywords.Remove("_GBUFFER_NORMALS_OCT");
            enabledKeywords.Remove("_LIGHT_LAYERS");
        }

        enabledKeywords.Add("_MAIN_LIGHT_SHADOWS_OFF");
        enabledKeywords.Add("SHADOWS_OFF");
        enabledKeywords.Add("LIGHTMAP_OFF");

        // Even when a serialized Material is present, infer structural surface keywords (_ALPHATEST_ON /
        // _SURFACE_TYPE_TRANSPARENT) from _AlphaClip / RenderType=TransparentCutout / _Surface when
        // declared by the SubShader so cutout foliage and transparent water never silently turn opaque.
        InferStructuralSurfaceKeywords(reader, subShader, material, enabledKeywords, values);

        // When a serialized Material is present, its m_ValidKeywords is Unity's authoritative optional feature set
        // (e.g. _EMISSION must not be inferred solely from a non-zero _EmissionColor).
        if (material != null)
        {
            return;
        }

        if (values.TryGetValue("_Surface", out var surface) && surface.X >= 0.5f)
        {
            enabledKeywords.Add("_SURFACE_TYPE_TRANSPARENT");
        }
        if (values.TryGetValue("_AlphaClip", out var alphaClip) && alphaClip.X >= 0.5f)
        {
            enabledKeywords.Add("_ALPHATEST_ON");
        }
        bool isSimpleLit = reader.Name.EndsWith("/Simple Lit", StringComparison.OrdinalIgnoreCase)
            || reader.Name.Contains("/Particles/Simple Lit", StringComparison.OrdinalIgnoreCase);
        bool isSpecularWorkflow = isSimpleLit || (values.TryGetValue("_WorkflowMode", out var workflow) && workflow.X < 0.5f);
        if (values.TryGetValue("_WorkflowMode", out var wfVal) && wfVal.X < 0.5f)
        {
            enabledKeywords.Add("_SPECULAR_SETUP");
        }
        if (values.TryGetValue("_ReceiveShadows", out var receiveShadows) && receiveShadows.X < 0.5f)
        {
            enabledKeywords.Add("_RECEIVE_SHADOWS_OFF");
        }
        if (HasBoundTexture(textureSlots, "_BumpMap"))
        {
            enabledKeywords.Add("_NORMALMAP");
        }
        if (HasBoundTexture(textureSlots, "_ParallaxMap") && SubShaderDeclaresAnyKeyword(reader, subShader, "_PARALLAXMAP"))
        {
            enabledKeywords.Add("_PARALLAXMAP");
        }
        if (HasBoundTexture(textureSlots, "_OcclusionMap") && SubShaderDeclaresAnyKeyword(reader, subShader, "_OCCLUSIONMAP"))
        {
            enabledKeywords.Add("_OCCLUSIONMAP");
        }
        if (HasBoundTexture(textureSlots, "_DetailAlbedoMap") || HasBoundTexture(textureSlots, "_DetailNormalMap"))
        {
            if (SubShaderDeclaresAnyKeyword(reader, subShader, "_DETAIL_MULX2"))
            {
                enabledKeywords.Add("_DETAIL_MULX2");
            }
            else if (SubShaderDeclaresAnyKeyword(reader, subShader, "_DETAIL_SCALED"))
            {
                enabledKeywords.Add("_DETAIL_SCALED");
            }
        }
        if (HasBoundTexture(textureSlots, "_ClearCoatMap") && SubShaderDeclaresAnyKeyword(reader, subShader, "_CLEARCOATMAP"))
        {
            enabledKeywords.Add("_CLEARCOATMAP");
        }
        else if (((values.TryGetValue("_ClearCoat", out var cc) && cc.X >= 0.5f)
                || (values.TryGetValue("_ClearCoatMask", out var ccMask) && ccMask.X > 0.001f))
            && SubShaderDeclaresAnyKeyword(reader, subShader, "_CLEARCOAT"))
        {
            enabledKeywords.Add("_CLEARCOAT");
        }
        if (HasBoundTexture(textureSlots, "_MetallicGlossMap"))
        {
            enabledKeywords.Add("_METALLICSPECGLOSSMAP");
        }
        if (HasBoundTexture(textureSlots, "_SpecGlossMap"))
        {
            if (isSpecularWorkflow && SubShaderDeclaresAnyKeyword(reader, subShader, "_SPECGLOSSMAP"))
            {
                enabledKeywords.Add("_SPECGLOSSMAP");
            }
            else if (isSimpleLit)
            {
                enabledKeywords.Add("_SPECGLOSSMAP");
            }
            else
            {
                enabledKeywords.Add("_METALLICSPECGLOSSMAP");
            }
        }
        if (HasBoundTexture(textureSlots, "_EmissionMap") ||
            (values.TryGetValue("_EmissionColor", out var emission) &&
             (emission.X > 0.0001f || emission.Y > 0.0001f || emission.Z > 0.0001f)))
        {
            enabledKeywords.Add("_EMISSION");
        }
    }

    private static bool SubShaderDeclaresAnyKeyword(ShaderPreviewReader reader, ShaderPreviewSubShader subShader, string keyword)
    {
        foreach (var pass in subShader.Passes)
        {
            if (pass.Type == PassType.Normal && pass.HasGraphicsProgram && reader.GetDeclaredKeywords(pass).Contains(keyword))
            {
                return true;
            }
        }
        return false;
    }

    internal static void InferStructuralSurfaceKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values) =>
        ShaderGraphRules.InferStructuralSurfaceKeywords(reader, subShader, material, enabledKeywords, values);

    internal static void InferStructuralSurfaceKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Shader? shader) =>
        ShaderGraphRules.InferStructuralSurfaceKeywords(reader, subShader, material, enabledKeywords, values, shader);

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ) =>
        TryProvideDefaultTexture(name, dimension, ambientLinear, reversedZ, linearColorSpace: true);

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ,
        bool linearColorSpace)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube &&
            name is "unity_SpecCube0" or "unity_SpecCube1" or "_GlossyEnvironmentCubeMap")
        {
            return SoftUniformDefaults.CreateReflectionProbe(ambientLinear, srgb: linearColorSpace);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            if (name == "unity_ProbeVolumeSH")
            {
                return SoftUniformDefaults.CreateProbeVolume(ambientLinear);
            }

            return name switch
            {
                // Neutral Adaptive Probe Volume (PROBE_VOLUMES_L1 / PROBE_VOLUMES_L2) fallback 3D textures.
                "_APVResL0_L1Rx" => CreateApvL0FallbackTexture(ambientLinear),
                "_APVResL1G_L1Ry" or "_APVResL1B_L1Rz"
                    or "_APVResL2_0" or "_APVResL2_1" or "_APVResL2_2" or "_APVResL2_3" =>
                    SoftUniformDefaults.CreateSolid3D([128, 128, 128, 128]),
                "_APVResValidity" or "_APVProbeOcclusion" or "_SkyOcclusionTexL0L1" =>
                    SoftUniformDefaults.CreateSolid3D([255, 255, 255, 255]),
                "_APVResIndex" or "_SkyShadingDirectionIndicesTex" =>
                    SoftUniformDefaults.CreateSolid3D([0, 0, 0, 0]),
                _ => null
            };
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2DArray)
        {
            // Use ArraySize >= 2 so D3D11/OpenGL/Vulkan always create a true Texture2DArray SRV (never Texture2D).
            return SoftUniformDefaults.CreateSolid2DArray(SoftUniformDefaults.SelectRgbaHintColor(name), arraySize: 2);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D)
        {
            return name switch
            {
                // Critical: URP SSAO and screen-space shadowmap default to white 1.0 (non-comparison sampler).
                "_ScreenSpaceOcclusionTexture" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_ScreenSpaceShadowmapTexture" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "unity_ShadowMask" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                // Baked/dynamic lightmaps default to linear ambient (never 1.0 white, which washes static geometry flat grey).
                "unity_Lightmap" or "unity_DynamicLightmap" => SoftUniformDefaults.CreateLinearSolid2D(ambientLinear),
                // Neutral directionality (xyz=0.5 -> zero bias, w=0.5 -> halfLambert/w == 1.0).
                "unity_LightmapInd" or "unity_DynamicDirectionality" => SoftUniformDefaults.CreateSolid2D([128, 128, 128, 128]),
                "_CameraOpaqueTexture" => SoftUniformDefaults.CreateSolid2D([115, 122, 132, 255]),
                "_CameraDepthTexture" or "_DepthTex" => SoftUniformDefaults.CreateDepthTexture(reversedZ ? 0f : 1f),
                "_CameraNormalsTexture" => SoftUniformDefaults.CreateSolid2D([128, 255, 128, 255]),
                "_RenderingLayersTexture" or "_CameraRenderingLayersTexture" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_MainLightShadowmapTexture" or "_AdditionalLightsShadowmapTexture" => SoftUniformDefaults.CreateShadowTexture(reversedZ),
                "_BlitTexture" => SoftUniformDefaults.CreateSolid2D([140, 148, 160, 255]),
                "_MainLightCookieTexture" or "_AdditionalLightsCookieAtlasTexture" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_DBufferTexture0" => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
                "_DBufferTexture1" => SoftUniformDefaults.CreateSolid2D([128, 128, 128, 255]),
                "_DBufferTexture2" => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
                "_BaseMap" or "_MainTex" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_BumpMap" => SoftUniformDefaults.CreateSolid2D([128, 128, 255, 255]),
                "_OcclusionMap" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_EmissionMap" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_MetallicGlossMap" or "_SpecGlossMap" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "urp_ReflProbes_Atlas" => SoftUniformDefaults.CreateOctahedralReflectionAtlas(ambientLinear, srgb: true),
                _ => null
            };
        }

        return null;
    }

    public IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights,
        int renderSize)
    {
        var buffers = new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);
        buffers["_AdditionalLightsBuffer"] = CreateAdditionalLightsBuffer(lights, AdditionalLightBufferStride);

        // Forward+ cluster tables: zeroed Z-bins (empty range headers) and zeroed tile masks cleanly terminate light loops.
        var zBinBytes = new byte[ForwardPlusZBinEntries * 16];
        BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan(0, 4), 0xFFFFu);
        BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan(4, 4), 0xFFFFu);
        buffers["urp_ZBinBuffer"] = new ShaderPreviewStructuredBufferData(16, zBinBytes);
        buffers["urp_TileBuffer"] = new ShaderPreviewStructuredBufferData(16, new byte[ForwardPlusTileEntries * 16]);

        // Neutral Adaptive Probe Volume (PROBE_VOLUMES_L1 / PROBE_VOLUMES_L2) fallback structured buffers.
        var apvCellIndices = new byte[16 * sizeof(uint)];
        for (int i = 0; i < 16; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(apvCellIndices.AsSpan(i * sizeof(uint), sizeof(uint)), uint.MaxValue);
        }
        buffers["_APVResCellIndices"] = new ShaderPreviewStructuredBufferData(sizeof(uint), apvCellIndices);

        var skyDirections = new byte[16 * 16];
        var skyFloats = MemoryMarshal.Cast<byte, float>(skyDirections.AsSpan());
        for (int i = 0; i < 16; i++)
        {
            skyFloats[i * 4 + 1] = 1f; // +Y default sky shading direction
        }
        buffers["_SkyPrecomputedDirections"] = new ShaderPreviewStructuredBufferData(16, skyDirections);

        return buffers;
    }

    internal static ShaderPreviewStructuredBufferData CreateAdditionalLightsBuffer(
        IReadOnlyList<ShaderPreviewLight> lights,
        int strideBytes = AdditionalLightBufferStride)
    {
        int safeStride = strideBytes >= AdditionalLightStructBytesLegacy && (strideBytes & 3) == 0
            ? strideBytes
            : AdditionalLightBufferStride;
        int extraLights = Math.Max(0, lights.Count - 1);
        int bufferLightCount = Math.Max(1, extraLights);
        var lightBytes = new byte[bufferLightCount * safeStride];
        var lightFloats = MemoryMarshal.Cast<byte, float>(lightBytes.AsSpan());
        int floatsPerEntry = safeStride / sizeof(float);

        for (int i = 0; i < extraLights; i++)
        {
            var extra = lights[i + 1];
            int baseFloat = i * floatsPerEntry;
            // position (directional: dir, w=0)
            lightFloats[baseFloat + 0] = extra.Direction.X;
            lightFloats[baseFloat + 1] = extra.Direction.Y;
            lightFloats[baseFloat + 2] = extra.Direction.Z;
            lightFloats[baseFloat + 3] = 0f;
            // color (w=0: non-subtractive realtime light)
            lightFloats[baseFloat + 4] = extra.Color.X;
            lightFloats[baseFloat + 5] = extra.Color.Y;
            lightFloats[baseFloat + 6] = extra.Color.Z;
            lightFloats[baseFloat + 7] = 0f;
            // attenuation
            lightFloats[baseFloat + 8] = 0f;
            lightFloats[baseFloat + 9] = 1f;
            lightFloats[baseFloat + 10] = 0f;
            lightFloats[baseFloat + 11] = 1f;
            // spotDirection
            lightFloats[baseFloat + 12] = 0f;
            lightFloats[baseFloat + 13] = 0f;
            lightFloats[baseFloat + 14] = 1f;
            lightFloats[baseFloat + 15] = 0f;
            // occlusionProbeChannels
            lightFloats[baseFloat + 16] = DefaultOcclusionProbeChannel.X;
            lightFloats[baseFloat + 17] = DefaultOcclusionProbeChannel.Y;
            lightFloats[baseFloat + 18] = DefaultOcclusionProbeChannel.Z;
            lightFloats[baseFloat + 19] = DefaultOcclusionProbeChannel.W;
            if (safeStride >= AdditionalLightStructBytesWithLayerMask)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(lightBytes.AsSpan(i * safeStride + AdditionalLightStructBytesLegacy, sizeof(uint)), uint.MaxValue);
            }
        }
        if (extraLights == 0)
        {
            // Entry 0: valid zero-intensity light with neutral attenuation/occlusion/layerMask.
            lightFloats[9] = 1f;
            lightFloats[11] = 1f;
            lightFloats[14] = 1f;
            lightFloats[16] = DefaultOcclusionProbeChannel.X;
            lightFloats[17] = DefaultOcclusionProbeChannel.Y;
            lightFloats[18] = DefaultOcclusionProbeChannel.Z;
            lightFloats[19] = DefaultOcclusionProbeChannel.W;
            if (safeStride >= AdditionalLightStructBytesWithLayerMask)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(lightBytes.AsSpan(AdditionalLightStructBytesLegacy, sizeof(uint)), uint.MaxValue);
            }
        }

        return new ShaderPreviewStructuredBufferData(safeStride, lightBytes);
    }

    public bool TryResolveMatrix(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsMatrix4x4 value)
    {
        if (arraySize > 1)
        {
            if (name is "_MainLightWorldToShadow" or "_AdditionalLightsWorldToShadow")
            {
                if (ctx.Draw.Matrices != null)
                {
                    if (ctx.Draw.Matrices.TryGetValue($"{name}[{element}]", out value))
                    {
                        return true;
                    }
                    if (element == 0 && ctx.Draw.Matrices.TryGetValue(name, out value))
                    {
                        return true;
                    }
                }
                // Zero shadow projection yields shadowCoord.z == 0 (BEYOND_SHADOW_FAR under reversed-Z -> unshadowed 1.0).
                value = default;
                return true;
            }
            if (name == "_AdditionalLightsWorldToLight")
            {
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue($"{name}[{element}]", out value))
                {
                    return true;
                }
                value = NumericsMatrix4x4.Identity;
                return true;
            }
            value = default;
            return false;
        }

        switch (name)
        {
            case "unity_ObjectToWorld":
            case "unity_WorldToObject":
            case "_MainLightWorldToLight":
            case "_MainLightCookieMatrix":
            case "_NormalToWorld":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsMatrix4x4.Identity;
                return true;
            case "unity_MatrixPreviousM":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value))
                {
                    return true;
                }
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out value))
                {
                    return true;
                }
                value = NumericsMatrix4x4.Identity;
                return true;
            case "unity_MatrixPreviousMI":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value))
                {
                    return true;
                }
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue("unity_WorldToObject", out value))
                {
                    return true;
                }
                value = NumericsMatrix4x4.Identity;
                return true;
            case "unity_MatrixPrevVP":
            case "_PrevViewProjMatrix":
                if (ctx.Draw.Matrices != null && (ctx.Draw.Matrices.TryGetValue(name, out value)
                    || ctx.Draw.Matrices.TryGetValue("unity_MatrixPrevVP", out value)
                    || ctx.Draw.Matrices.TryGetValue("_PrevViewProjMatrix", out value)))
                {
                    return true;
                }
                value = (ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad
                    ? NumericsMatrix4x4.Identity
                    : ctx.View * ctx.Projection;
                return true;
            case "_PrevInvViewProjMatrix":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value))
                {
                    return true;
                }
                if (ctx.Draw.Matrices != null && (ctx.Draw.Matrices.TryGetValue("unity_MatrixPrevVP", out var prevVpMat)
                    || ctx.Draw.Matrices.TryGetValue("_PrevViewProjMatrix", out prevVpMat)))
                {
                    value = PipelineUniformContext.SafeInverse(prevVpMat);
                    return true;
                }
                value = (ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad
                    ? NumericsMatrix4x4.Identity
                    : PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
                return true;
            case "unity_MatrixV":
            case "_ViewMatrix":
                value = ctx.View;
                return true;
            case "glstate_matrix_modelview0":
            case "unity_MatrixMV":
            {
                var model = ctx.Draw.Matrices != null
                    && (ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out var m)
                        || ctx.Draw.Matrices.TryGetValue("_Object2World", out m))
                    ? m
                    : NumericsMatrix4x4.Identity;
                value = model * ctx.View;
                return true;
            }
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
            case "glstate_matrix_invtrans_modelview0":
            case "unity_MatrixITMV":
            {
                var model = ctx.Draw.Matrices != null
                    && (ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out var m)
                        || ctx.Draw.Matrices.TryGetValue("_Object2World", out m))
                    ? m
                    : NumericsMatrix4x4.Identity;
                value = NumericsMatrix4x4.Transpose(PipelineUniformContext.SafeInverse(model * ctx.View));
                return true;
            }
            case "unity_WorldToCamera":
                // Unity's unity_WorldToCamera uses +Z forward (opposite of unity_MatrixV's -Z forward).
                value = ctx.View * NumericsMatrix4x4.CreateScale(1f, 1f, -1f);
                return true;
            case "unity_MatrixInvV":
            case "_InvViewMatrix":
                value = PipelineUniformContext.SafeInverse(ctx.View);
                return true;
            case "unity_CameraToWorld":
                value = NumericsMatrix4x4.CreateScale(1f, 1f, -1f) * PipelineUniformContext.SafeInverse(ctx.View);
                return true;
            case "glstate_matrix_projection":
            case "unity_MatrixP":
            case "unity_CameraProjection":
            case "_ProjMatrix":
                value = ctx.Projection;
                return true;
            case "unity_MatrixInvP":
            case "unity_CameraInvProjection":
            case "_InvProjMatrix":
                value = PipelineUniformContext.SafeInverse(ctx.Projection);
                return true;
            case "glstate_matrix_mvp":
            case "unity_MatrixMVP":
            {
                if ((ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad)
                {
                    value = NumericsMatrix4x4.Identity;
                    return true;
                }
                var model = ctx.Draw.Matrices != null
                    && (ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out var m)
                        || ctx.Draw.Matrices.TryGetValue("_Object2World", out m))
                    ? m
                    : NumericsMatrix4x4.Identity;
                value = model * ctx.View * ctx.Projection;
                return true;
            }
            case "unity_MatrixVP":
            case "_ViewProjMatrix":
            case "_NonJitteredViewProjMatrix":
                if (name == "_NonJitteredViewProjMatrix" && ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value))
                {
                    return true;
                }
                value = (ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad
                    ? NumericsMatrix4x4.Identity
                    : ctx.View * ctx.Projection;
                return true;
            case "unity_MatrixInvVP":
            case "_InvViewProjMatrix":
                value = (ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad
                    ? NumericsMatrix4x4.Identity
                    : PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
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
        if (name == "_AdditionalShadowParams")
        {
            if (ctx.Draw.TryGetVector(name, arraySize, element, out value) || ctx.Scene.Values.TryGetValue(name, out value))
            {
                return true;
            }
            // URP uses w = -1 for a light with no shadow atlas slice. Zero selects slice 0.
            value = new NumericsVector4(0f, 0f, 0f, -1f);
            return true;
        }

        // URP array uniforms (UnityPerDraw, AdditionalLights, Forward+ ZBin/Tile CBuffer arrays, reflection probes).
        if (arraySize > 1)
        {
            int extraLights = Math.Max(0, ctx.Scene.Lights.Count - 1);
            switch (name)
            {
                case "unity_LightIndices":
                    value = element == 0 ? new NumericsVector4(0, 1, 2, 3) : new NumericsVector4(4, 5, 6, 7);
                    return true;
                case "_AdditionalLightsPosition":
                    value = element < extraLights
                        ? new NumericsVector4(ctx.Scene.Lights[element + 1].Direction, 0)
                        : new NumericsVector4(0, 1, 0, 0);
                    return true;
                case "_AdditionalLightsColor":
                    value = element < extraLights
                        ? new NumericsVector4(ctx.Scene.Lights[element + 1].Color, 0f)
                        : NumericsVector4.Zero;
                    return true;
                case "_AdditionalLightsAttenuation":
                    value = new NumericsVector4(0, 1, 0, 1);
                    return true;
                case "_AdditionalLightsSpotDir":
                    value = new NumericsVector4(0, 0, 1, 0);
                    return true;
                case "_AdditionalLightsOcclusionProbes":
                case "_AdditionalLightsOcclusionProbeChannels":
                    value = DefaultOcclusionProbeChannel;
                    return true;
                case "_AdditionalLightsLayerMasks":
                    value = new NumericsVector4(AllLightLayerMaskFloat, 0, 0, 0);
                    return true;
                case "_AdditionalLightsShadowOffset0":
                case "_AdditionalLightsShadowOffset1":
                case "_AdditionalLightsShadowFadeParams":
                case "_AdditionalLightsShadowmapSize":
                case "_AdditionalShadowParams":
                    if (ctx.Draw.TryGetVector(name, arraySize, element, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                    {
                        return true;
                    }
                    value = name == "_AdditionalShadowParams"
                        ? new NumericsVector4(0f, 0f, 0f, -1f)
                        : NumericsVector4.Zero;
                    return true;
                case "urp_ZBins":
                case "URP_ZBins":
                case "urp_Tiles":
                    if (ctx.Draw.TryGetVector(name, arraySize, element, out value))
                    {
                        return true;
                    }
                    value = NumericsVector4.Zero;
                    return true;
                case "unity_CameraWorldClipPlanes":
                case "_UrpDeferredParams":
                    value = NumericsVector4.Zero;
                    return true;
                case "_CascadeShadowSplitSpheres0":
                case "_CascadeShadowSplitSpheres1":
                case "_CascadeShadowSplitSpheres2":
                case "_CascadeShadowSplitSpheres3":
                    if (ctx.Draw.TryGetVector(name, arraySize, element, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                    {
                        return true;
                    }
                    value = NumericsVector4.Zero;
                    return true;
                case "urp_ReflProbes_BoxMax":
                    value = new NumericsVector4(10, 10, 10, 1);
                    return true;
                case "urp_ReflProbes_BoxMin":
                    value = new NumericsVector4(-10, -10, -10, 1);
                    return true;
                case "urp_ReflProbes_ProbePosition":
                    value = NumericsVector4.Zero;
                    return true;
                case "urp_ReflProbes_MipScaleOffset":
                    value = new NumericsVector4(1, 1, 0, 0);
                    return true;
                case "urp_ReflProbes_Rotation":
                    value = NumericsVector4.UnitW;
                    return true;
                case "_SkyPrecomputedDirections":
                    value = new NumericsVector4(0f, 1f, 0f, 0f);
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        var mainLight = ctx.Draw.Light;
        int additionalCount = Math.Max(0, ctx.Scene.Lights.Count - 1);
        float size = ctx.Width;
        float height = ctx.Draw.Output?.Height ?? ctx.Height;

        switch (name)
        {
            // URP Main Light
            case "_MainLightPosition":
                value = new NumericsVector4(mainLight.Direction, 0);
                return true;
            case "_MainLightColor":
                value = new NumericsVector4(mainLight.Color, 1);
                return true;
            case "_SunColor":
            case "_SunColor1":
            {
                var sunColor = ctx.Draw.TryGetVector("_MainLightColor", 1, 0, out var liveMain)
                    ? new NumericsVector3(liveMain.X, liveMain.Y, liveMain.Z)
                    : mainLight.Color;
                if (sunColor.LengthSquared() <= 1e-6f)
                {
                    sunColor = NumericsVector3.One;
                }
                value = new NumericsVector4(sunColor, 1f);
                return true;
            }
            case "_SunDir":
            case "_SunDirection":
            {
                var sunDir = ctx.Draw.TryGetVector("_MainLightPosition", 1, 0, out var livePos)
                    ? new NumericsVector3(livePos.X, livePos.Y, livePos.Z)
                    : mainLight.Direction;
                value = new NumericsVector4(sunDir, 0f);
                return true;
            }
            case "_MainLightOcclusionProbes":
            case "_MainLightOcclusionProbesChannel":
                value = DefaultOcclusionProbeChannel;
                return true;
            case "_ShadowBias":
                value = new NumericsVector4(-0.005f, -0.05f, 0f, 0f);
                return true;
            case "_LightDirection":
            case "_LightPosition":
                value = new NumericsVector4(mainLight.Direction, 0f);
                return true;
            case "_MainLightLayerMask":
            case "_DecalLayerMaskFromDecal":
                value = new NumericsVector4(AllLightLayerMaskFloat, 0, 0, 0);
                return true;
            case "_MainLightShadowParams":
                // shadowStrength=0, softShadows=0, fadeScale=0, fadeBias=0 -> unshadowed 1.0 without forcing baked shadowmask.
                value = NumericsVector4.Zero;
                return true;
            case "_MainLightShadowmapSize":
                value = new NumericsVector4(1f / 1024f, 1f / 1024f, 1024f, 1024f);
                return true;
            case "_MainLightShadowOffset0":
            case "_MainLightShadowOffset1":
            case "_MainLightShadowOffset2":
            case "_MainLightShadowOffset3":
            case "_MainLightShadowFadeParams":
            case "_AdditionalShadowOffset0":
            case "_AdditionalShadowOffset1":
            case "_AdditionalShadowOffset2":
            case "_AdditionalShadowOffset3":
            case "_AdditionalShadowFadeParams":
            case "_AdditionalLightsShadowOffset0":
            case "_AdditionalLightsShadowOffset1":
            case "_AdditionalLightsShadowFadeParams":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsVector4.Zero;
                return true;
            case "_AdditionalShadowmapSize":
            case "_AdditionalLightsShadowmapSize":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new NumericsVector4(1f / 1024f, 1f / 1024f, 1024f, 1024f);
                return true;
            case "_RenderingLayerMaxInt":
                value = new NumericsVector4(255f, 0f, 0f, 0f);
                return true;
            case "_RenderingLayerRcpMaxInt":
                value = new NumericsVector4(1f / 255f, 0f, 0f, 0f);
                return true;
            case "_AlphaToMaskAvailable":
                value = NumericsVector4.Zero;
                return true;

            // Stylized URP toon/environment runtime globals whose C# render-feature defaults are identity tint
            // (zeroing these multiplies environment GI / lighting to pitch black when no runtime feature runs).
            case "_NiloToonGlobalEnviGITintColor":
            case "_NiloToonGlobalLightColorMultiplier":
            case "_NiloToonGlobalSurfaceColorMultiplier":
                value = NumericsVector4.One;
                return true;
            case "_NiloToonGlobalEnviShadowBorderTintColor":
                value = new NumericsVector4(1f, 1f, 1f, 0f);
                return true;

            // URP Additional Lights & Forward+ / Cluster Light Loop
            case "_AdditionalLightsCount":
                value = new NumericsVector4(additionalCount, 0, 0, 0);
                return true;
            case "_FPParams0":
                // URP reads counts via (uint)_FPParams0.z/w (plain floats). Standalone preview uses directional lights only.
                value = additionalCount > 0 ? new NumericsVector4(0f, 0f, 0f, additionalCount) : NumericsVector4.Zero;
                return true;
            case "_FPParams1":
                value = additionalCount > 0 ? new NumericsVector4(0f, 0f, 1f, 0f) : NumericsVector4.Zero;
                return true;
            case "_FPParams2":
                value = additionalCount > 0 ? new NumericsVector4(1f, 1f, 0f, 0f) : NumericsVector4.Zero;
                return true;
            case "urp_ZBins":
            case "URP_ZBins":
            case "urp_Tiles":
                if (ctx.Draw.TryGetVector(name, arraySize, element, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsVector4.Zero;
                return true;
            case "urp_ReflProbes_Count":
                value = NumericsVector4.Zero;
                return true;
            case "unity_SpecCube0_Rotation":
            case "unity_SpecCube0_ProbeRotation":
            case "unity_SpecCube1_Rotation":
            case "unity_SpecCube1_ProbeRotation":
            case "urp_ReflProbes_Rotation":
                value = NumericsVector4.UnitW;
                return true;
            case "urp_ReflProbes_BoxMax":
                value = new NumericsVector4(10, 10, 10, 1);
                return true;
            case "urp_ReflProbes_BoxMin":
                value = new NumericsVector4(-10, -10, -10, 1);
                return true;
            case "urp_ReflProbes_ProbePosition":
                value = NumericsVector4.Zero;
                return true;
            case "urp_ReflProbes_MipScaleOffset":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;

            // Adaptive Probe Volume (PROBE_VOLUMES_L1 / PROBE_VOLUMES_L2) uniforms:
            // resolve active APV cell/brick parameters when provided by scene/draw values; otherwise keep disabled (0) with safe denominators.
            case "_EnableProbeVolumes":
            case "_MinCellPos_Noise":
            case "_LeakReductionParams":
            case "_MaxLoadedCell_FrameIndex":
            case "_SkyOcclusionParams":
            case "_TaaFrameInfo":
            case "_TaaJitterStrength":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsVector4.Zero;
                return true;
            case "_PoolDim_CellInMeters":
            case "_IndicesDim_IndexChunkSize":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsVector4.One;
                return true;
            case "_Biases_CellInMinBrick_MinBrickSize":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new NumericsVector4(0f, 0f, 1f, 1f);
                return true;
            case "_Weight_MinLoadedCell":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new NumericsVector4(0f, 1f, 1f, 1f);
                return true;
            case "_NormalizationClamp_Padding12":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;

            // SRP Batcher: UnityPerDraw
            case "unity_LODFade":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_WorldTransformParams":
                value = new NumericsVector4(0f, 0f, 0f, ComputeWorldTransformSign(ctx.Draw.Matrices));
                return true;
            case "unity_RenderingLayer":
                value = new NumericsVector4(AllRenderingLayerBitsFloat, 0f, 0f, 0f);
                return true;
            case "unity_LightData":
                value = new NumericsVector4(0, additionalCount, 1, 0);
                return true;
            case "unity_ProbesOcclusion":
                value = NumericsVector4.One;
                return true;
            case "unity_SpecCube0_HDR":
            case "unity_SpecCube1_HDR":
            case "_GlossyEnvironmentCubeMap_HDR":
            case "unity_Lightmap_HDR":
            case "unity_DynamicLightmap_HDR":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_SpecCube0_BoxMin":
            case "unity_SpecCube1_BoxMin":
                value = new NumericsVector4(-10, -10, -10, 1);
                return true;
            case "unity_SpecCube0_BoxMax":
            case "unity_SpecCube1_BoxMax":
                value = new NumericsVector4(10, 10, 10, 1);
                return true;
            case "unity_SpecCube0_ProbePosition":
            case "unity_SpecCube1_ProbePosition":
                value = NumericsVector4.Zero;
                return true;
            case "unity_LightmapST":
            case "unity_DynamicLightmapST":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_SHAr":
                value = ComputeHemisphereSh(ctx.Scene.AmbientLinear, mainLight).ShAr;
                return true;
            case "unity_SHAg":
                value = ComputeHemisphereSh(ctx.Scene.AmbientLinear, mainLight).ShAg;
                return true;
            case "unity_SHAb":
                value = ComputeHemisphereSh(ctx.Scene.AmbientLinear, mainLight).ShAb;
                return true;
            case "unity_SHBr":
            case "unity_SHBg":
            case "unity_SHBb":
            case "unity_SHC":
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
            case "unity_RendererBounds_Min":
                value = new NumericsVector4(-1, -1, -1, 0);
                return true;
            case "unity_RendererBounds_Max":
                value = new NumericsVector4(1, 1, 1, 0);
                return true;
            case "unity_EntityId":
                value = NumericsVector4.Zero;
                return true;

            // Color Space & Ambient Globals
            case "unity_ColorSpaceDielectricSpec":
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(0.04f, 0.04f, 0.04f, 0.96f)
                    : new NumericsVector4(0.2209163f, 0.2209163f, 0.2209163f, 0.7790837f);
                return true;
            case "unity_ColorSpaceDouble":
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(4.5947938f, 4.5947938f, 4.5947938f, 2.0f)
                    : new NumericsVector4(2.0f);
                return true;
            case "unity_ColorSpaceGrey":
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(0.214041144f, 0.214041144f, 0.214041144f, 0.5f)
                    : new NumericsVector4(0.5f, 0.5f, 0.5f, 0.5f);
                return true;
            case "unity_ColorSpaceLuminance":
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(0.2126729f, 0.7151522f, 0.0721750f, 0f)
                    : new NumericsVector4(0.22f, 0.707f, 0.071f, 0f);
                return true;
            case "unity_AmbientSky":
            {
                var sky = ComputeAmbientSky(ctx.Scene.AmbientLinear);
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(sky, 1f)
                    : new NumericsVector4(SoftUniformDefaults.LinearToSrgb(sky.X), SoftUniformDefaults.LinearToSrgb(sky.Y), SoftUniformDefaults.LinearToSrgb(sky.Z), 1f);
                return true;
            }
            case "unity_AmbientEquator":
            {
                var eq = ComputeAmbientEquator(ctx.Scene.AmbientLinear);
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(eq, 1f)
                    : new NumericsVector4(SoftUniformDefaults.LinearToSrgb(eq.X), SoftUniformDefaults.LinearToSrgb(eq.Y), SoftUniformDefaults.LinearToSrgb(eq.Z), 1f);
                return true;
            }
            case "unity_AmbientGround":
            {
                var gnd = ComputeAmbientGround(ctx.Scene.AmbientLinear);
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(gnd, 1f)
                    : new NumericsVector4(SoftUniformDefaults.LinearToSrgb(gnd.X), SoftUniformDefaults.LinearToSrgb(gnd.Y), SoftUniformDefaults.LinearToSrgb(gnd.Z), 1f);
                return true;
            }
            case "glstate_lightmodel_ambient":
            case "UNITY_LIGHTMODEL_AMBIENT":
            {
                var amb = ctx.Scene.AmbientLinear;
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(amb, 1f)
                    : new NumericsVector4(SoftUniformDefaults.LinearToSrgb(amb.X), SoftUniformDefaults.LinearToSrgb(amb.Y), SoftUniformDefaults.LinearToSrgb(amb.Z), 1f);
                return true;
            }

            // UnityPerCamera / UnityPerFrame / UnityPerView
            case "_WorldSpaceCameraPos":
                value = new NumericsVector4(ctx.Eye, 1);
                return true;
            case "_CameraDirection":
                value = new NumericsVector4(-ctx.View.M13, -ctx.View.M23, -ctx.View.M33, 0f);
                return true;
            case "_ScaledScreenParams":
            case "_ScreenParams":
                value = new NumericsVector4(size, height, 1f + 1f / size, 1f + 1f / height);
                return true;
            case "_GlobalMipBias":
                // The preview renders at native resolution: mip bias zero, exp2(bias) one.
                value = NumericsVector4.UnitY;
                return true;
            case "_ScreenSize":
                value = new NumericsVector4(size, height, 1f / size, 1f / height);
                return true;
            case "_ProjectionParams":
            {
                var (near, far, _) = ResolveProjectionParameters(ctx.Projection);
                value = new NumericsVector4(-1f, near, far, 1f / far);
                return true;
            }
            case "_ZBufferParams":
            {
                var (near, far, reversedZ) = ResolveProjectionParameters(ctx.Projection);
                value = reversedZ
                    ? new NumericsVector4(far / near - 1f, 1f, (far / near - 1f) / far, 1f / far)
                    : ShaderPreviewService.DepthParameters(near, far);
                return true;
            }
            case "_ScreenCoordScaleBias":
            case "_ScaleBiasRt":
            case "_ScaleBias":
                value = new NumericsVector4(1f, 1f, 0f, 0f);
                return true;
            case "_TimeParameters":
            case "_LastTimeParameters":
                value = new NumericsVector4(ctx.Time, MathF.Sin(ctx.Time), MathF.Cos(ctx.Time), 0);
                return true;
            case "unity_OrthoParams":
                value = PipelineUniformContext.OrthographicParameters(ctx.Projection);
                return true;
            case "unity_FogParams":
                // Exact no-fog factor (1.0) across FOG_LINEAR, FOG_EXP, and FOG_EXP2.
                value = new NumericsVector4(0f, 0f, 0f, 1f);
                return true;
            case "unity_FogColor":
                value = new NumericsVector4(0.18f, 0.18f, 0.18f, 1f);
                return true;
            case "_AmbientOcclusionParam":
                value = NumericsVector4.Zero;
                return true;
            case "_SubtractiveShadowColor":
                value = new NumericsVector4(0.42f, 0.48f, 0.63f, 1f);
                return true;
            case "_GlossyEnvironmentColor":
            case "glossyEnvironmentColor":
            case "unity_IndirectSpecColor":
            {
                var amb = ctx.Scene.AmbientLinear;
                value = ctx.Scene.LinearColorSpace
                    ? new NumericsVector4(amb, 1f)
                    : new NumericsVector4(SoftUniformDefaults.LinearToSrgb(amb.X), SoftUniformDefaults.LinearToSrgb(amb.Y), SoftUniformDefaults.LinearToSrgb(amb.Z), 1f);
                return true;
            }
            case "_RTHandleScale":
                value = NumericsVector4.One;
                return true;
            case "_BlitScaleBias":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "_BlitMipLevel":
                value = NumericsVector4.Zero;
                return true;
            case "_UrpDeferredParams":
                value = NumericsVector4.Zero;
                return true;
            case "_CascadeShadowSplitSpheres0":
            case "_CascadeShadowSplitSpheres1":
            case "_CascadeShadowSplitSpheres2":
            case "_CascadeShadowSplitSpheres3":
            case "_CascadeShadowSplitSphereRadii":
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
        // Attach shader-declared-stride-aware _AdditionalLightsBuffer overrides (80B pre-URP-14 vs 84B URP-14+/Unity 6)
        // so standalone previews pack LightData without misalignment regardless of URP version.
        var strideAligned = AlignAdditionalLightBufferStrides(operations, lights);

        // When any URP draw uses UniversalGBuffer (deferred-only or mixed deferred + UniversalForwardOnly),
        // bind explicit MRT GBuffer targets RT0..RT3 to the GBuffer draws, resolve deferred lighting, and
        // composite any post-deferred UniversalForwardOnly/secondary draws afterward.
        var draws = strideAligned.OfType<ShaderPreviewDraw>().ToArray();
        var gbufferDraws = draws.Where(d => IsMode(d.Pass.LightMode, "UniversalGBuffer")).ToArray();
        if (gbufferDraws.Length == 0)
        {
            return strideAligned;
        }

        bool usesOctNormals = gbufferDraws.Any(d => UrpDeferredLighting.UsesOctahedralNormals(d.Pass));
        bool writesBakedGi = gbufferDraws.Any(d => UrpDeferredLighting.WritesBakedGiOrIbl(d.Pass));
        values["_UrpDeferredParams"] = new NumericsVector4(
            usesOctNormals ? UrpDeferredLighting.NormalEncodingOctahedral888 : UrpDeferredLighting.NormalEncodingRawSigned,
            writesBakedGi ? 0f : 1f,
            0f,
            0f);

        var clearNormal = usesOctNormals
            ? new NumericsVector4(UrpDeferredLighting.PackOctNormal888(NumericsVector3.UnitZ), 0f)
            : new NumericsVector4(0f, 0f, 1f, 0f);
        var gbuffer0 = new ShaderPreviewRenderTarget("_GBuffer0", renderSize) { Format = PreviewTextureFormat.Rgba8Unorm, ClearColor = new(0.18f, 0.18f, 0.18f, 0f) };
        var gbuffer1 = new ShaderPreviewRenderTarget("_GBuffer1", renderSize) { Format = PreviewTextureFormat.Rgba8Unorm, ClearColor = new(0.04f, 0.04f, 0.04f, 1f) };
        var gbuffer2 = new ShaderPreviewRenderTarget("_GBuffer2", renderSize) { Format = PreviewTextureFormat.Rgba16Float, ClearColor = clearNormal };
        var gbuffer3 = new ShaderPreviewRenderTarget("_GBuffer3", renderSize) { Format = PreviewTextureFormat.Rgba16Float, ClearColor = NumericsVector4.Zero };

        var updated = new List<ShaderPreviewOperation>(strideAligned.Count + 1);
        var postDeferred = new List<ShaderPreviewOperation>();
        foreach (var op in strideAligned)
        {
            if (op is ShaderPreviewDraw draw && IsMode(draw.Pass.LightMode, "UniversalGBuffer"))
            {
                updated.Add(draw with
                {
                    Output = gbuffer0,
                    AdditionalOutputs = [gbuffer1, gbuffer2, gbuffer3],
                    UseSceneDepthForOutput = true
                });
            }
            else if (op is ShaderPreviewDraw forwardDraw
                && (IsMode(forwardDraw.Pass.LightMode, "UniversalForwardOnly") || IsMode(forwardDraw.Pass.LightMode, "SRPDefaultUnlit")))
            {
                postDeferred.Add(forwardDraw);
            }
            else
            {
                updated.Add(op);
            }
        }

        updated.Add(UrpDeferredLighting.CreatePreviewResolveDraw(reader.Name, lights[0], gbuffer0, gbuffer1, gbuffer2, gbuffer3));
        updated.AddRange(postDeferred);
        return updated;
    }

    private static IReadOnlyList<ShaderPreviewOperation> AlignAdditionalLightBufferStrides(
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyList<ShaderPreviewLight> lights)
    {
        List<ShaderPreviewOperation>? rewritten = null;
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is ShaderPreviewDraw draw &&
                TryDetectAdditionalLightsStride(draw.Pass, out int declaredStride) &&
                declaredStride != AdditionalLightBufferStride)
            {
                if (rewritten == null)
                {
                    rewritten = new List<ShaderPreviewOperation>(operations.Count);
                    for (int j = 0; j < i; j++)
                    {
                        rewritten.Add(operations[j]);
                    }
                }

                var updatedBuffers = draw.StructuredBuffers != null
                    ? new Dictionary<string, ShaderPreviewStructuredBufferData>(draw.StructuredBuffers, StringComparer.Ordinal)
                    : new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);
                updatedBuffers["_AdditionalLightsBuffer"] = CreateAdditionalLightsBuffer(lights, declaredStride);
                rewritten.Add(draw with { StructuredBuffers = updatedBuffers });
            }
            else
            {
                rewritten?.Add(operations[i]);
            }
        }

        return rewritten ?? operations;
    }

    internal static bool TryDetectAdditionalLightsStride(LegacyShaderPreviewPass pass, out int declaredStride)
    {
        foreach (var stage in pass.Stages)
        {
            foreach (var binding in stage.StructuredBuffers)
            {
                if (binding.Name == "_AdditionalLightsBuffer" &&
                    TryReadDxbcStructuredStride(stage.Bytecode, binding.Slot, out declaredStride) &&
                    declaredStride >= AdditionalLightStructBytesLegacy)
                {
                    return true;
                }
            }
        }

        declaredStride = 0;
        return false;
    }

    private static bool TryReadDxbcStructuredStride(byte[] bytecode, int targetSlot, out int stride) =>
        DxbcBytecodeInspector.TryReadStructuredBufferStride(bytecode, targetSlot, out stride);

    private static ShaderPreviewTexture CreateApvL0FallbackTexture(NumericsVector3 ambientLinear)
    {
        float[] rgba = [ambientLinear.X, ambientLinear.Y, ambientLinear.Z, 0.5f];
        byte[] bytes = MemoryMarshal.AsBytes(rgba.AsSpan()).ToArray();
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba32Float, 16, false, bytes, 1, 1, 1, 0,
            ArraySize: 1, VolumeDepth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D);
    }

    private static readonly uint[] DxbcMd5K =
    [
        0xd76aa478u, 0xe8c7b756u, 0x242070dbu, 0xc1bdceeeu, 0xf57c0fafu, 0x4787c62au, 0xa8304613u, 0xfd469501u,
        0x698098d8u, 0x8b44f7afu, 0xffff5bb1u, 0x895cd7beu, 0x6b901122u, 0xfd987193u, 0xa679438eu, 0x49b40821u,
        0xf61e2562u, 0xc040b340u, 0x265e5a51u, 0xe9b6c7aau, 0xd62f105du, 0x02441453u, 0xd8a1e681u, 0xe7d3fbc8u,
        0x21e1cde6u, 0xc33707d6u, 0xf4d50d87u, 0x455a14edu, 0xa9e3e905u, 0xfcefa3f8u, 0x676f02d9u, 0x8d2a4c8au,
        0xfffa3942u, 0x8771f681u, 0x6d9d6122u, 0xfde5380cu, 0xa4beea44u, 0x4bdecfa9u, 0xf6bb4b60u, 0xbebfbc70u,
        0x289b7ec6u, 0xeaa127fau, 0xd4ef3085u, 0x04881d05u, 0xd9d4d039u, 0xe6db99e5u, 0x1fa27cf8u, 0xc4ac5665u,
        0xf4292244u, 0x432aff97u, 0xab9423a7u, 0xfc93a039u, 0x655b59c3u, 0x8f0ccc92u, 0xffeff47du, 0x85845dd1u,
        0x6fa87e4fu, 0xfe2ce6e0u, 0xa3014314u, 0x4e0811a1u, 0xf7537e82u, 0xbd3af235u, 0x2ad7d2bbu, 0xeb86d391u
    ];

    private static readonly int[] DxbcMd5Shifts =
    [
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5,  9, 14, 20, 5,  9, 14, 20, 5,  9, 14, 20, 5,  9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21
    ];

    /// <summary>
    /// Computes the 16-byte DXBC container MD5 checksum (hashed over bytes [20..end] with
    /// Microsoft's DXBC final-block padding) required by Direct3D 11 shader and input-layout creation.
    /// </summary>
    internal static void ComputeDxbcChecksum(ReadOnlySpan<byte> dxbc, Span<byte> digestOut)
    {
        if (dxbc.Length < 20)
        {
            throw new ArgumentException("DXBC container must be at least 20 bytes.", nameof(dxbc));
        }
        if (digestOut.Length < 16)
        {
            throw new ArgumentException("DXBC checksum output span must be at least 16 bytes.", nameof(digestOut));
        }

        ReadOnlySpan<byte> payload = dxbc[20..];
        int payloadLength = payload.Length;

        uint a = 0x67452301u;
        uint b = 0xEFCDAB89u;
        uint c = 0x98BADCFEu;
        uint d = 0x10325476u;

        Span<uint> block = stackalloc uint[16];
        int pos = 0;
        while (pos + 64 <= payloadLength)
        {
            for (int i = 0; i < 16; i++)
            {
                block[i] = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos + i * 4, 4));
            }
            DxbcMd5Transform(ref a, ref b, ref c, ref d, block);
            pos += 64;
        }

        int remainder = payloadLength - pos;
        Span<byte> tail = stackalloc byte[64];
        tail.Clear();

        uint bitLength = (uint)payloadLength << 3;
        uint tailWord = ((uint)payloadLength << 1) | 1u;

        if (remainder >= 56)
        {
            payload[pos..].CopyTo(tail);
            tail[remainder] = 0x80;
            for (int i = 0; i < 16; i++)
            {
                block[i] = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i * 4, 4));
            }
            DxbcMd5Transform(ref a, ref b, ref c, ref d, block);

            block.Clear();
            block[0] = bitLength;
            block[15] = tailWord;
            DxbcMd5Transform(ref a, ref b, ref c, ref d, block);
        }
        else
        {
            payload[pos..].CopyTo(tail[4..]);
            tail[4 + remainder] = 0x80;
            for (int i = 0; i < 16; i++)
            {
                block[i] = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i * 4, 4));
            }
            block[0] = bitLength;
            block[15] = tailWord;
            DxbcMd5Transform(ref a, ref b, ref c, ref d, block);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(digestOut.Slice(0, 4), a);
        BinaryPrimitives.WriteUInt32LittleEndian(digestOut.Slice(4, 4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(digestOut.Slice(8, 4), c);
        BinaryPrimitives.WriteUInt32LittleEndian(digestOut.Slice(12, 4), d);
    }

    private static void DxbcMd5Transform(ref uint a, ref uint b, ref uint c, ref uint d, ReadOnlySpan<uint> m)
    {
        uint aa = a, bb = b, cc = c, dd = d;
        for (int i = 0; i < 64; i++)
        {
            uint f;
            int g;
            if (i < 16)
            {
                f = (b & c) | (~b & d);
                g = i;
            }
            else if (i < 32)
            {
                f = (d & b) | (~d & c);
                g = (5 * i + 1) & 15;
            }
            else if (i < 48)
            {
                f = b ^ c ^ d;
                g = (3 * i + 5) & 15;
            }
            else
            {
                f = c ^ (b | ~d);
                g = (7 * i) & 15;
            }

            uint temp = d;
            d = c;
            c = b;
            b += System.Numerics.BitOperations.RotateLeft(a + f + DxbcMd5K[i] + m[g], DxbcMd5Shifts[i]);
            a = temp;
        }

        a += aa;
        b += bb;
        c += cc;
        d += dd;
    }

    private static bool IsForwardPass(string lightMode) =>
        lightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase) ||
        lightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase) ||
        lightMode.Equals("LightweightForward", StringComparison.OrdinalIgnoreCase);

    private static bool IsDecalPass(string lightMode) =>
        lightMode.StartsWith("UniversalDecal", StringComparison.OrdinalIgnoreCase) ||
        lightMode.StartsWith("Decal", StringComparison.OrdinalIgnoreCase) ||
        lightMode.StartsWith("DBuffer", StringComparison.OrdinalIgnoreCase);

    private static bool IsExplicitSecondaryPass(ShaderPreviewPassDefinition pass)
    {
        if (!string.IsNullOrEmpty(pass.Name) &&
            (pass.Name.Contains("Outline", StringComparison.OrdinalIgnoreCase) ||
             pass.Name.Contains("Additive", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(pass.RenderState) &&
            (pass.RenderState.Contains("Cull Front", StringComparison.OrdinalIgnoreCase) ||
             pass.RenderState.Contains("ZWrite Off", StringComparison.OrdinalIgnoreCase) ||
             pass.RenderState.Contains("Stencil", StringComparison.OrdinalIgnoreCase) ||
             HasNonOpaqueBlend(pass.RenderState)))
        {
            return true;
        }

        return false;
    }

    private static bool HasNonOpaqueBlend(string renderState)
    {
        int searchStart = 0;
        while (searchStart < renderState.Length)
        {
            int idx = renderState.IndexOf("Blend ", searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                break;
            }
            if (idx > 0 && char.IsLetterOrDigit(renderState[idx - 1]))
            {
                searchStart = idx + 6;
                continue;
            }

            int end = renderState.IndexOfAny(['\r', '\n', ';'], idx);
            string clause = (end >= 0 ? renderState.Substring(idx + 6, end - (idx + 6)) : renderState[(idx + 6)..]).Trim();
            if (clause.Length > 0 && char.IsDigit(clause[0]))
            {
                int spaceAfterRt = clause.IndexOf(' ');
                clause = spaceAfterRt >= 0 ? clause[(spaceAfterRt + 1)..].TrimStart() : string.Empty;
            }
            if (clause.Length > 0
                && !clause.Equals("Off", StringComparison.OrdinalIgnoreCase)
                && !clause.Equals("One Zero", StringComparison.OrdinalIgnoreCase)
                && !clause.Equals("One Zero, One Zero", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            searchStart = idx + 6;
        }
        return false;
    }

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        IsMode(pass.LightMode, mode);

    private static bool IsMode(string lightMode, string mode) =>
        lightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsShadowOnly(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass) =>
        IsMode(pass, "Always") && pass.HasGraphicsProgram &&
        reader.GetVariantKeywords(pass, vertex: true)
            .All(keywords => keywords.Contains("SHADOWS_DEPTH") || keywords.Contains("SHADOWS_CUBE"));

    internal static float ComputeWorldTransformSign(IReadOnlyDictionary<string, NumericsMatrix4x4>? matrices)
    {
        if (matrices != null &&
            (matrices.TryGetValue("unity_ObjectToWorld", out var world) ||
             matrices.TryGetValue("_Object2World", out world)))
        {
            return world.GetDeterminant() < 0f ? -1f : 1f;
        }
        return 1f;
    }

    internal static NumericsVector3 ComputeAmbientSky(NumericsVector3 ambientLinear) =>
        ambientLinear * new NumericsVector3(1.25f, 1.40f, 1.65f);

    internal static NumericsVector3 ComputeAmbientEquator(NumericsVector3 ambientLinear) =>
        ambientLinear * new NumericsVector3(1.05f, 1.05f, 1.05f);

    internal static NumericsVector3 ComputeAmbientGround(NumericsVector3 ambientLinear) =>
        ambientLinear * new NumericsVector3(0.45f, 0.42f, 0.38f);

    /// <summary>
    /// Computes Unity L0+L1 spherical harmonics (<c>unity_SHAr/g/b</c>) representing a cool-sky / darker-ground
    /// hemisphere gradient with a subtle directional light fill lobe. Strictly non-negative for all unit normals.
    /// </summary>
    internal static (NumericsVector4 ShAr, NumericsVector4 ShAg, NumericsVector4 ShAb) ComputeHemisphereSh(
        NumericsVector3 ambientLinear,
        ShaderPreviewLight mainLight)
    {
        if (ambientLinear.LengthSquared() <= 1e-10f)
        {
            return (NumericsVector4.Zero, NumericsVector4.Zero, NumericsVector4.Zero);
        }

        var sky = ComputeAmbientSky(ambientLinear);
        var ground = ComputeAmbientGround(ambientLinear);
        var dc = (sky + ground) * 0.5f;
        var verticalL1 = (sky - ground) * 0.5f;

        var lightDir = mainLight.Direction.LengthSquared() > 1e-6f
            ? NumericsVector3.Normalize(mainLight.Direction)
            : new NumericsVector3(0f, 1f, 0f);
        float lightStrength = Math.Clamp(
            0.2126f * mainLight.Color.X + 0.7152f * mainLight.Color.Y + 0.0722f * mainLight.Color.Z,
            0f, 2f);
        float bounceScale = 0.12f * lightStrength;

        return (
            BuildChannelSh(dc.X, verticalL1.X, lightDir, bounceScale * ambientLinear.X),
            BuildChannelSh(dc.Y, verticalL1.Y, lightDir, bounceScale * ambientLinear.Y),
            BuildChannelSh(dc.Z, verticalL1.Z, lightDir, bounceScale * ambientLinear.Z));

        static NumericsVector4 BuildChannelSh(float cDc, float cDy, NumericsVector3 lDir, float bounce)
        {
            var l1 = new NumericsVector3(lDir.X * bounce, cDy + MathF.Max(0f, lDir.Y) * bounce * 0.5f, lDir.Z * bounce);
            float maxL1 = cDc * 0.75f;
            float len = l1.Length();
            if (len > maxL1 && len > 1e-6f)
            {
                l1 *= maxL1 / len;
            }
            return new NumericsVector4(l1.X, l1.Y, l1.Z, cDc);
        }
    }

    internal static (float Near, float Far, bool ReversedZ) ResolveProjectionParameters(in NumericsMatrix4x4 projection)
    {
        bool reversedZ = D3D11ShaderPreviewRenderer.IsReversedZProjection(in projection);
        var (near, far) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in projection);
        return (near, far, reversedZ);
    }

    /// <summary>
    /// Packs up to <see cref="MaxAdditionalLights"/> (256) active scene lights (RH -> Unity LH) into both URP Forward
    /// uniform arrays and URP Forward+ structured buffers (<c>_AdditionalLightsBuffer</c> at both 80B pre-URP-14 and
    /// 84B URP-14+/Unity 6 strides, single-cluster <c>urp_ZBinBuffer</c>, <c>urp_TileBuffer</c>, and float <c>_FPParams0..2</c>).
    /// Additional directional lights are placed first so Forward+ directional and cluster loops match Unity URP.
    /// </summary>
    internal static PackedUrpAdditionalLights PackAdditionalLights(
        IReadOnlyList<Scene3DLightInfo>? lights,
        bool linearColorSpace = true,
        int reflectionProbeCount = 0,
        int additionalLightStride = AdditionalLightBufferStride) =>
        PackAdditionalLights(
            lights,
            linearColorSpace,
            reflectionProbeCount,
            additionalLightStride,
            clusterCamera: null,
            probeBounds: default);

    internal static PackedUrpAdditionalLights PackForwardPlusData(
        IReadOnlyList<Scene3DLightInfo>? lights,
        bool linearColorSpace = true,
        int reflectionProbeCount = 0,
        int additionalLightStride = AdditionalLightBufferStride,
        ForwardPlusClusterCamera? clusterCamera = null,
        ReadOnlySpan<ForwardPlusProbeBounds> probeBounds = default,
        float viewportAspect = 16f / 9f)
    {
        ForwardPlusClusterCamera? effectiveCamera = clusterCamera is { } cam
            ? cam with { ViewportAspect = float.IsFinite(viewportAspect) && viewportAspect > 0.01f ? viewportAspect : cam.ViewportAspect }
            : null;
        return PackAdditionalLights(lights, linearColorSpace, reflectionProbeCount, additionalLightStride, effectiveCamera, probeBounds);
    }

    internal static PackedUrpAdditionalLights PackAdditionalLights(
        IReadOnlyList<Scene3DLightInfo>? lights,
        bool linearColorSpace,
        int reflectionProbeCount,
        int additionalLightStride,
        ForwardPlusClusterCamera? clusterCamera,
        ReadOnlySpan<ForwardPlusProbeBounds> probeBounds = default)
    {
        var ordered = new List<Scene3DLightInfo>(lights?.Count ?? 0);
        int directionalCount = 0;
        if (lights is { Count: > 0 })
        {
            for (int i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                if (IsPackableAdditionalLight(light) && light.Kind == LightType.Directional)
                {
                    ordered.Add(light);
                    directionalCount++;
                }
            }
            for (int i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                if (IsPackableAdditionalLight(light) && light.Kind is LightType.Point or LightType.Spot)
                {
                    ordered.Add(light);
                }
            }
        }

        int count = ordered.Count;
        var positions = new NumericsVector4[count];
        var colors = new NumericsVector4[count];
        var attenuations = new NumericsVector4[count];
        var spotDirs = new NumericsVector4[count];
        var occlusionProbes = new NumericsVector4[count];
        var layerMasks = new NumericsVector4[count];

        for (int i = 0; i < count; i++)
        {
            var light = ordered[i];
            var rgb = linearColorSpace ? light.EffectiveColorLinear : light.EffectiveColorRgb;
            var color4 = new NumericsVector4(rgb * light.Intensity, 0f);

            NumericsVector4 pos4;
            NumericsVector4 atten4;
            NumericsVector4 spotDir4;

            if (light.Kind == LightType.Directional)
            {
                var forwardLH = ConvertDirectionRhToLh(light.EffectiveDirectionRH, new NumericsVector3(0f, -1f, 0f));
                pos4 = new NumericsVector4(-forwardLH, 0f);
                atten4 = new NumericsVector4(0f, 1f, 0f, 1f);
                spotDir4 = new NumericsVector4(0f, 0f, 1f, 0f);
            }
            else
            {
                var posLH = ConvertPointRhToLh(light.DirectionOrPositionRH);
                float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                float invRangeSq = 1f / MathF.Max(0.0001f, range * range);
                pos4 = new NumericsVector4(posLH, 1f);

                if (light.Kind == LightType.Spot)
                {
                    var forwardLH = ConvertDirectionRhToLh(light.EffectiveDirectionRH, NumericsVector3.UnitZ);
                    float outerDeg = float.IsFinite(light.SpotAngle) ? Math.Clamp(light.SpotAngle, 2.6f, 179f) : 30f;
                    float innerDeg = float.IsFinite(light.InnerSpotAngle) && light.InnerSpotAngle > 0f
                        ? Math.Clamp(light.InnerSpotAngle, 0.5f, MathF.Max(0.5f, outerDeg - 0.1f))
                        : outerDeg * 0.8f;
                    float cosOuter = MathF.Cos(outerDeg * 0.5f * (MathF.PI / 180f));
                    float cosInner = MathF.Cos(innerDeg * 0.5f * (MathF.PI / 180f));
                    float invAngleRange = 1f / MathF.Max(cosInner - cosOuter, 1e-3f);
                    float angleOffset = -cosOuter * invAngleRange;
                    atten4 = new NumericsVector4(invRangeSq, 1f / 0.36f, invAngleRange, angleOffset);
                    spotDir4 = new NumericsVector4(-forwardLH, 0f);
                }
                else
                {
                    atten4 = new NumericsVector4(invRangeSq, 1f / 0.36f, 0f, 1f);
                    spotDir4 = new NumericsVector4(0f, 0f, 1f, 0f);
                }
            }

            positions[i] = pos4;
            colors[i] = color4;
            attenuations[i] = atten4;
            spotDirs[i] = spotDir4;
            occlusionProbes[i] = light.OcclusionProbeChannels != NumericsVector4.Zero
                ? light.OcclusionProbeChannels
                : DefaultOcclusionProbeChannel;
            layerMasks[i] = new NumericsVector4(BitConverter.UInt32BitsToSingle(light.RenderingLayerMask), 0f, 0f, 0f);
        }

        byte[] sbBytes80 = PackAdditionalLightsStructuredBuffer(
            count, positions, colors, attenuations, spotDirs, occlusionProbes, layerMasks, AdditionalLightStructBytesLegacy);
        byte[] sbBytes84 = PackAdditionalLightsStructuredBuffer(
            count, positions, colors, attenuations, spotDirs, occlusionProbes, layerMasks, AdditionalLightStructBytesWithLayerMask);

        int effectiveStride = additionalLightStride >= AdditionalLightStructBytesLegacy && (additionalLightStride & 3) == 0
            ? additionalLightStride
            : AdditionalLightBufferStride;
        byte[] primarySbBytes = effectiveStride switch
        {
            AdditionalLightStructBytesLegacy => sbBytes80,
            AdditionalLightStructBytesWithLayerMask => sbBytes84,
            _ => PackAdditionalLightsStructuredBuffer(
                count, positions, colors, attenuations, spotDirs, occlusionProbes, layerMasks, effectiveStride)
        };

        int punctualCount = count - directionalCount;
        int safeProbeCount = Math.Max(0, reflectionProbeCount);
        int entities = punctualCount + safeProbeCount;
        int words = (entities + 31) / 32;

        byte[] zBinBytes;
        byte[] tileBytes;
        NumericsVector4 fpParams0;
        NumericsVector4 fpParams1;
        NumericsVector4 fpParams2;

        if (entities > MaxPerObjectAdditionalLights && clusterCamera is { } cam)
        {
            BuildForwardPlusClusters(
                directionalCount,
                punctualCount,
                safeProbeCount,
                words,
                positions,
                attenuations,
                probeBounds,
                in cam,
                out zBinBytes,
                out tileBytes,
                out fpParams0,
                out fpParams1,
                out fpParams2);
        }
        else
        {
            // One conservative Forward+ cluster for <= 8 entities or when no cluster camera is supplied.
            zBinBytes = new byte[((2 + words + 3) / 4) * 16];
            tileBytes = new byte[Math.Max(1, (words + 3) / 4) * 16];
            const uint emptyRange = 0xFFFFu;
            uint lightRange = punctualCount == 0 ? emptyRange : (uint)(punctualCount - 1) << 16;
            BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan(0, 4), lightRange);
            uint probeRange = safeProbeCount == 0 ? emptyRange : ((uint)(entities - 1) << 16) | (uint)punctualCount;
            BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan(4, 4), probeRange);
            for (int word = 0; word < words; word++)
            {
                int bits = Math.Min(32, entities - word * 32);
                uint mask = uint.MaxValue >> (32 - bits);
                BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan((2 + word) * 4, 4), mask);
                BinaryPrimitives.WriteUInt32LittleEndian(tileBytes.AsSpan(word * 4, 4), mask);
            }

            bool hasClusterContent = count > 0 || safeProbeCount > 0;
            fpParams0 = hasClusterContent
                ? new NumericsVector4(0f, 0f, punctualCount, directionalCount)
                : NumericsVector4.Zero;
            fpParams1 = hasClusterContent
                ? new NumericsVector4(0f, 0f, 1f, words)
                : NumericsVector4.Zero;
            fpParams2 = hasClusterContent
                ? new NumericsVector4(1f, 1f, 0f, 0f)
                : NumericsVector4.Zero;
        }

        return new PackedUrpAdditionalLights(
            Count: count,
            DirectionalCount: directionalCount,
            Positions: positions,
            Colors: colors,
            Attenuations: attenuations,
            SpotDirections: spotDirs,
            OcclusionProbes: occlusionProbes,
            LayerMasks: layerMasks,
            StructuredBufferBytes: primarySbBytes,
            StructuredBufferStride: effectiveStride,
            ZBinBufferBytes: zBinBytes,
            TileBufferBytes: tileBytes,
            FpParams0: fpParams0,
            FpParams1: fpParams1,
            FpParams2: fpParams2)
        {
            StructuredBufferBytes80 = sbBytes80,
            StructuredBufferBytes84 = sbBytes84
        };
    }

    private static void BuildForwardPlusClusters(
        int directionalCount,
        int punctualCount,
        int probeCount,
        int words,
        ReadOnlySpan<NumericsVector4> positions,
        ReadOnlySpan<NumericsVector4> attenuations,
        ReadOnlySpan<ForwardPlusProbeBounds> probeBounds,
        in ForwardPlusClusterCamera cam,
        out byte[] zBinBytes,
        out byte[] tileBytes,
        out NumericsVector4 fpParams0,
        out NumericsVector4 fpParams1,
        out NumericsVector4 fpParams2)
    {
        int entities = punctualCount + probeCount;
        int wordsPerZBin = 2 + words;
        int maxBinsForBuffer = Math.Max(1, (ForwardPlusZBinEntries * 4) / wordsPerZBin);
        int zBinCount = Math.Clamp(cam.MaxZBins, 1, maxBinsForBuffer);

        int tilesX = Math.Max(1, cam.TileCountX);
        int tilesY = Math.Max(1, cam.TileCountY);
        if (float.IsFinite(cam.ViewportAspect) && cam.ViewportAspect > 0.01f && cam.TileCountX == 16 && cam.TileCountY == 9)
        {
            int baseArea = tilesX * tilesY;
            tilesX = Math.Max(1, (int)MathF.Round(MathF.Sqrt(baseArea * cam.ViewportAspect)));
            tilesY = Math.Max(1, (int)MathF.Round(baseArea / (float)tilesX));
        }
        int maxTilesForBuffer = Math.Max(1, (ForwardPlusTileEntries * 4) / Math.Max(1, words));
        while ((long)tilesX * tilesY > maxTilesForBuffer && (tilesX > 1 || tilesY > 1))
        {
            if (tilesX >= tilesY && tilesX > 1) tilesX = Math.Max(1, tilesX / 2);
            else tilesY = Math.Max(1, tilesY / 2);
        }
        int tileCount = tilesX * tilesY;

        bool isOrtho = cam.IsOrthographic;
        var viewLH = cam.ViewLH;
        var projLH = cam.ProjectionLH;
        bool flipScreenY = cam.FlipScreenY;
        float near = float.IsFinite(cam.NearClip) ? MathF.Max(0.01f, cam.NearClip) : 0.1f;
        float far = float.IsFinite(cam.FarClip) ? MathF.Max(near + 0.01f, cam.FarClip) : MathF.Max(near + 100f, 1000f);
        float zBinScale;
        float zBinOffset;
        if (!isOrtho)
        {
            float logNear = MathF.Log2(near);
            float logFar = MathF.Log2(far);
            zBinScale = (zBinCount - 1e-3f) / MathF.Max(logFar - logNear, 1e-4f);
            zBinOffset = -logNear * zBinScale;
        }
        else
        {
            zBinScale = (zBinCount - 1e-3f) / MathF.Max(far - near, 1e-4f);
            zBinOffset = -near * zBinScale;
        }

        int ZToBin(float viewZ)
        {
            float mapped = isOrtho
                ? viewZ * zBinScale + zBinOffset
                : MathF.Log2(MathF.Max(viewZ, near)) * zBinScale + zBinOffset;
            return Math.Clamp((int)MathF.Floor(mapped), 0, zBinCount - 1);
        }

        var zBinMinLight = ArrayPool<int>.Shared.Rent(zBinCount);
        var zBinMaxLight = ArrayPool<int>.Shared.Rent(zBinCount);
        var zBinMinProbe = ArrayPool<int>.Shared.Rent(zBinCount);
        var zBinMaxProbe = ArrayPool<int>.Shared.Rent(zBinCount);
        var zBinMasks = ArrayPool<uint>.Shared.Rent(zBinCount * words);
        var tileMasks = ArrayPool<uint>.Shared.Rent(tileCount * words);
        try
        {
        Array.Fill(zBinMinLight, 0xFFFF, 0, zBinCount);
        Array.Fill(zBinMaxLight, -1, 0, zBinCount);
        Array.Fill(zBinMinProbe, 0xFFFF, 0, zBinCount);
        Array.Fill(zBinMaxProbe, -1, 0, zBinCount);
        Array.Clear(zBinMasks, 0, zBinCount * words);
        Array.Clear(tileMasks, 0, tileCount * words);
        Span<NumericsVector3> corners = stackalloc NumericsVector3[8];

        for (int e = 0; e < entities; e++)
        {
            bool isLight = e < punctualCount;
            int wordIdx = e >> 5;
            uint bit = 1u << (e & 31);

            bool hasBounds;
            float minZ;
            float maxZ;
            int minTileX = 0, maxTileX = tilesX - 1;
            int minTileY = 0, maxTileY = tilesY - 1;

            if (isLight)
            {
                int lightIndex = directionalCount + e;
                var p4 = positions[lightIndex];
                float invRangeSq = attenuations[lightIndex].X;
                float radius = invRangeSq > 1e-10f ? 1f / MathF.Sqrt(invRangeSq) : far;
                var centerView = NumericsVector3.Transform(new NumericsVector3(p4.X, p4.Y, p4.Z), viewLH);
                float centerZ = -centerView.Z;
                minZ = centerZ - radius;
                maxZ = centerZ + radius;
                hasBounds = true;

                if (maxZ <= near || minZ >= far)
                    continue;

                if (minZ > near)
                {
                    var bMin = centerView - new NumericsVector3(radius);
                    var bMax = centerView + new NumericsVector3(radius);
                    FillBoxCorners(bMin, bMax, corners);
                    if (!ProjectViewCornersToTiles(corners, in projLH, flipScreenY, tilesX, tilesY,
                        out minTileX, out maxTileX, out minTileY, out maxTileY))
                    {
                        continue;
                    }
                }
            }
            else
            {
                int probeIdx = e - punctualCount;
                if (probeIdx < probeBounds.Length)
                {
                    var pb = probeBounds[probeIdx];
                    FillBoxCorners(pb.MinLH, pb.MaxLH, corners);
                    minZ = float.PositiveInfinity;
                    maxZ = float.NegativeInfinity;
                    for (int c = 0; c < 8; c++)
                    {
                        var cv = NumericsVector3.Transform(corners[c], viewLH);
                        corners[c] = cv;
                        float vz = -cv.Z;
                        if (vz < minZ) minZ = vz;
                        if (vz > maxZ) maxZ = vz;
                    }
                    hasBounds = true;
                    if (maxZ <= near || minZ >= far)
                        continue;

                    if (minZ > near)
                    {
                        if (!ProjectViewCornersToTiles(corners, in projLH, flipScreenY, tilesX, tilesY,
                            out minTileX, out maxTileX, out minTileY, out maxTileY))
                        {
                            continue;
                        }
                    }
                }
                else
                {
                    hasBounds = false;
                    minZ = near;
                    maxZ = far;
                }
            }

            int minBin = hasBounds ? ZToBin(MathF.Max(near, minZ)) : 0;
            int maxBin = hasBounds ? ZToBin(MathF.Min(far, maxZ)) : zBinCount - 1;
            for (int b = minBin; b <= maxBin; b++)
            {
                zBinMasks[b * words + wordIdx] |= bit;
                if (isLight)
                {
                    if (e < zBinMinLight[b]) zBinMinLight[b] = e;
                    if (e > zBinMaxLight[b]) zBinMaxLight[b] = e;
                }
                else
                {
                    if (e < zBinMinProbe[b]) zBinMinProbe[b] = e;
                    if (e > zBinMaxProbe[b]) zBinMaxProbe[b] = e;
                }
            }

            for (int ty = minTileY; ty <= maxTileY; ty++)
            {
                int rowBase = ty * tilesX;
                for (int tx = minTileX; tx <= maxTileX; tx++)
                {
                    tileMasks[(rowBase + tx) * words + wordIdx] |= bit;
                }
            }
        }

        int totalZBinWords = zBinCount * wordsPerZBin;
        zBinBytes = new byte[((totalZBinWords + 3) / 4) * 16];
        const uint emptyRange = 0xFFFFu;
        for (int b = 0; b < zBinCount; b++)
        {
            int baseWord = b * wordsPerZBin;
            uint lightHeader = zBinMinLight[b] <= zBinMaxLight[b]
                ? (((uint)zBinMaxLight[b] << 16) | (uint)zBinMinLight[b])
                : emptyRange;
            uint probeHeader = zBinMinProbe[b] <= zBinMaxProbe[b]
                ? (((uint)zBinMaxProbe[b] << 16) | (uint)zBinMinProbe[b])
                : emptyRange;
            BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan((baseWord + 0) * 4, 4), lightHeader);
            BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan((baseWord + 1) * 4, 4), probeHeader);
            for (int w = 0; w < words; w++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(zBinBytes.AsSpan((baseWord + 2 + w) * 4, 4), zBinMasks[b * words + w]);
            }
        }

        int totalTileWords = tileCount * words;
        tileBytes = new byte[Math.Max(1, (totalTileWords + 3) / 4) * 16];
        for (int i = 0; i < totalTileWords; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tileBytes.AsSpan(i * 4, 4), tileMasks[i]);
        }

        fpParams0 = new NumericsVector4(zBinScale, zBinOffset, punctualCount, directionalCount);
        fpParams1 = new NumericsVector4(tilesX, tilesY, tilesX, words);
        fpParams2 = new NumericsVector4(zBinCount, tileCount, 0f, 0f);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(zBinMinLight);
            ArrayPool<int>.Shared.Return(zBinMaxLight);
            ArrayPool<int>.Shared.Return(zBinMinProbe);
            ArrayPool<int>.Shared.Return(zBinMaxProbe);
            ArrayPool<uint>.Shared.Return(zBinMasks);
            ArrayPool<uint>.Shared.Return(tileMasks);
        }

        static void FillBoxCorners(NumericsVector3 min, NumericsVector3 max, Span<NumericsVector3> dst)
        {
            dst[0] = new(min.X, min.Y, min.Z);
            dst[1] = new(max.X, min.Y, min.Z);
            dst[2] = new(min.X, max.Y, min.Z);
            dst[3] = new(max.X, max.Y, min.Z);
            dst[4] = new(min.X, min.Y, max.Z);
            dst[5] = new(max.X, min.Y, max.Z);
            dst[6] = new(min.X, max.Y, max.Z);
            dst[7] = new(max.X, max.Y, max.Z);
        }

        static bool ProjectViewCornersToTiles(
            ReadOnlySpan<NumericsVector3> viewCorners,
            in NumericsMatrix4x4 proj,
            bool flipScreenY,
            int tilesX,
            int tilesY,
            out int minTx,
            out int maxTx,
            out int minTy,
            out int maxTy)
        {
            float minU = float.PositiveInfinity;
            float maxU = float.NegativeInfinity;
            float minV = float.PositiveInfinity;
            float maxV = float.NegativeInfinity;
            for (int i = 0; i < viewCorners.Length; i++)
            {
                var c = viewCorners[i];
                var clip = NumericsVector4.Transform(new NumericsVector4(c, 1f), proj);
                if (MathF.Abs(clip.W) <= 1e-6f)
                {
                    minTx = 0; maxTx = tilesX - 1;
                    minTy = 0; maxTy = tilesY - 1;
                    return true;
                }
                float invW = 1f / clip.W;
                float ndcX = clip.X * invW;
                float ndcY = clip.Y * invW;
                float u = ndcX * 0.5f + 0.5f;
                float v = flipScreenY ? (0.5f - ndcY * 0.5f) : (ndcY * 0.5f + 0.5f);
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }

            if (maxU < 0f || minU > 1f || maxV < 0f || minV > 1f)
            {
                minTx = maxTx = minTy = maxTy = 0;
                return false;
            }

            minTx = Math.Clamp((int)MathF.Floor(minU * tilesX), 0, tilesX - 1);
            maxTx = Math.Clamp((int)MathF.Floor(maxU * tilesX), 0, tilesX - 1);
            minTy = Math.Clamp((int)MathF.Floor(minV * tilesY), 0, tilesY - 1);
            maxTy = Math.Clamp((int)MathF.Floor(maxV * tilesY), 0, tilesY - 1);
            return true;
        }
    }

    /// <summary>
    /// Simulates URP <c>Clustering.hlsl</c> Z-bin header + tile bitmask intersection at a screen UV and positive view depth.
    /// Returns punctual light indices (already offset by <c>DirectionalCount</c>) and reflection probe indices.
    /// </summary>
    internal static (List<int> PunctualLightIndices, List<int> ProbeIndices) EvaluateForwardPlusClusterAtPoint(
        PackedUrpAdditionalLights packed,
        float viewZ,
        float screenU,
        float screenV,
        bool isOrthographic = false)
    {
        ArgumentNullException.ThrowIfNull(packed);
        var lightIndices = new List<int>();
        var probeIndices = new List<int>();

        int zBinCount = (int)packed.FpParams2.X;
        int tileCount = (int)packed.FpParams2.Y;
        int words = (int)packed.FpParams1.W;
        if (zBinCount <= 0 || tileCount <= 0 || words <= 0)
            return (lightIndices, probeIndices);

        float zBinScale = packed.FpParams0.X;
        float zBinOffset = packed.FpParams0.Y;
        int probesBegin = (int)packed.FpParams0.Z;
        int dirCount = (int)packed.FpParams0.W;

        int zBinIndex = zBinScale == 0f
            ? 0
            : Math.Clamp((int)MathF.Floor((isOrthographic ? viewZ : MathF.Log2(MathF.Max(viewZ, 1e-4f))) * zBinScale + zBinOffset), 0, zBinCount - 1);
        int tilesX = Math.Max(1, (int)packed.FpParams1.Z);
        int tilesY = Math.Max(1, tileCount / tilesX);
        int tileX = Math.Clamp((int)MathF.Floor(screenU * packed.FpParams1.X), 0, tilesX - 1);
        int tileY = Math.Clamp((int)MathF.Floor(screenV * packed.FpParams1.Y), 0, tilesY - 1);
        int tileIndex = tileY * tilesX + tileX;

        int zBase = zBinIndex * (2 + words);
        int tBase = tileIndex * words;

        uint lightHeader = BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan((zBase + 0) * 4, 4));
        int minLight = (int)(lightHeader & 0xFFFFu);
        int maxLight = (int)(lightHeader >> 16);
        if (minLight <= maxLight)
        {
            for (int w = minLight >> 5; w <= (maxLight >> 5) && w < words; w++)
            {
                uint zMask = BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan((zBase + 2 + w) * 4, 4));
                uint tMask = BinaryPrimitives.ReadUInt32LittleEndian(packed.TileBufferBytes.AsSpan((tBase + w) * 4, 4));
                uint mask = zMask & tMask;
                while (mask != 0u)
                {
                    int bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
                    int entity = (w << 5) + bit;
                    if (entity >= minLight && entity <= maxLight && entity < probesBegin)
                        lightIndices.Add(dirCount + entity);
                    mask &= mask - 1u;
                }
            }
        }

        uint probeHeader = BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan((zBase + 1) * 4, 4));
        int minProbe = (int)(probeHeader & 0xFFFFu);
        int maxProbe = (int)(probeHeader >> 16);
        if (minProbe <= maxProbe)
        {
            for (int w = minProbe >> 5; w <= (maxProbe >> 5) && w < words; w++)
            {
                uint zMask = BinaryPrimitives.ReadUInt32LittleEndian(packed.ZBinBufferBytes.AsSpan((zBase + 2 + w) * 4, 4));
                uint tMask = BinaryPrimitives.ReadUInt32LittleEndian(packed.TileBufferBytes.AsSpan((tBase + w) * 4, 4));
                uint mask = zMask & tMask;
                while (mask != 0u)
                {
                    int bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
                    int entity = (w << 5) + bit;
                    if (entity >= minProbe && entity <= maxProbe && entity >= probesBegin)
                        probeIndices.Add(entity - probesBegin);
                    mask &= mask - 1u;
                }
            }
        }

        return (lightIndices, probeIndices);
    }

    internal static byte[] PackAdditionalLightsStructuredBuffer(
        int count,
        ReadOnlySpan<NumericsVector4> positions,
        ReadOnlySpan<NumericsVector4> colors,
        ReadOnlySpan<NumericsVector4> attenuations,
        ReadOnlySpan<NumericsVector4> spotDirections,
        ReadOnlySpan<NumericsVector4> occlusionProbes,
        ReadOnlySpan<NumericsVector4> layerMasks,
        int strideBytes)
    {
        int safeStride = strideBytes >= AdditionalLightStructBytesLegacy && (strideBytes & 3) == 0
            ? strideBytes
            : AdditionalLightStructBytesLegacy;
        int safeCount = Math.Clamp(count, 0, positions.Length);
        int bufferEntries = Math.Max(1, safeCount);
        var sbBytes = new byte[bufferEntries * safeStride];
        var sbFloats = MemoryMarshal.Cast<byte, float>(sbBytes.AsSpan());
        int floatsPerEntry = safeStride / sizeof(float);

        for (int i = 0; i < safeCount; i++)
        {
            int baseFloat = i * floatsPerEntry;
            var pos4 = positions[i];
            var color4 = colors[i];
            var atten4 = attenuations[i];
            var spotDir4 = spotDirections[i];
            var occ4 = i < occlusionProbes.Length ? occlusionProbes[i] : DefaultOcclusionProbeChannel;

            sbFloats[baseFloat + 0] = pos4.X;
            sbFloats[baseFloat + 1] = pos4.Y;
            sbFloats[baseFloat + 2] = pos4.Z;
            sbFloats[baseFloat + 3] = pos4.W;
            sbFloats[baseFloat + 4] = color4.X;
            sbFloats[baseFloat + 5] = color4.Y;
            sbFloats[baseFloat + 6] = color4.Z;
            sbFloats[baseFloat + 7] = color4.W;
            sbFloats[baseFloat + 8] = atten4.X;
            sbFloats[baseFloat + 9] = atten4.Y;
            sbFloats[baseFloat + 10] = atten4.Z;
            sbFloats[baseFloat + 11] = atten4.W;
            sbFloats[baseFloat + 12] = spotDir4.X;
            sbFloats[baseFloat + 13] = spotDir4.Y;
            sbFloats[baseFloat + 14] = spotDir4.Z;
            sbFloats[baseFloat + 15] = spotDir4.W;
            sbFloats[baseFloat + 16] = occ4.X;
            sbFloats[baseFloat + 17] = occ4.Y;
            sbFloats[baseFloat + 18] = occ4.Z;
            sbFloats[baseFloat + 19] = occ4.W;

            if (safeStride >= AdditionalLightStructBytesWithLayerMask)
            {
                uint maskBits = i < layerMasks.Length
                    ? BitConverter.SingleToUInt32Bits(layerMasks[i].X)
                    : uint.MaxValue;
                BinaryPrimitives.WriteUInt32LittleEndian(
                    sbBytes.AsSpan(i * safeStride + AdditionalLightStructBytesLegacy, sizeof(uint)),
                    maskBits);
            }
        }

        if (safeCount == 0)
        {
            sbFloats[9] = 1f;
            sbFloats[11] = 1f;
            sbFloats[14] = 1f;
            sbFloats[16] = DefaultOcclusionProbeChannel.X;
            sbFloats[17] = DefaultOcclusionProbeChannel.Y;
            sbFloats[18] = DefaultOcclusionProbeChannel.Z;
            sbFloats[19] = DefaultOcclusionProbeChannel.W;
            if (safeStride >= AdditionalLightStructBytesWithLayerMask)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(
                    sbBytes.AsSpan(AdditionalLightStructBytesLegacy, sizeof(uint)),
                    uint.MaxValue);
            }
        }

        return sbBytes;
    }

    /// <summary>
    /// Selects up to 8 highest-influence additional lights for a draw's Unity LH world center
    /// and packs <c>unity_LightData</c> + <c>unity_LightIndices[0..1]</c>.
    /// </summary>
    internal static void ComputePerObjectLightIndices(
        PackedUrpAdditionalLights packed,
        NumericsVector3 worldCenterLH,
        out NumericsVector4 lightData,
        out NumericsVector4 lightIndices0,
        out NumericsVector4 lightIndices1,
        bool isClustered = false)
    {
        ArgumentNullException.ThrowIfNull(packed);

        int count = packed.Count;
        if (count <= 0)
        {
            lightData = new NumericsVector4(0f, 0f, 1f, 0f);
            lightIndices0 = NumericsVector4.Zero;
            lightIndices1 = NumericsVector4.Zero;
            return;
        }

        int selectedCount = Math.Min(count, MaxPerObjectAdditionalLights);
        Span<int> indices = stackalloc int[MaxPerObjectAdditionalLights];
        Span<float> scores = stackalloc float[MaxPerObjectAdditionalLights];
        int filled = 0;

        for (int i = 0; i < count; i++)
        {
            var pos = packed.Positions[i];
            var col = packed.Colors[i];
            float lum = MathF.Max(0f, 0.2126f * col.X + 0.7152f * col.Y + 0.0722f * col.Z);
            float score;
            if (pos.W < 0.5f)
            {
                score = lum * 1000f + 1f;
            }
            else
            {
                var lightPos = new NumericsVector3(pos.X, pos.Y, pos.Z);
                float distSq = NumericsVector3.DistanceSquared(worldCenterLH, lightPos);
                float invRangeSq = packed.Attenuations[i].X;
                float rangeFactor = invRangeSq > 0f ? MathF.Max(0f, 1f - distSq * invRangeSq) : 1f;
                score = rangeFactor > 0f
                    ? (lum * rangeFactor * rangeFactor) / MathF.Max(distSq, 0.25f) + 1e-4f
                    : (lum * 1e-6f) / (1f + distSq);
            }

            if (filled < selectedCount)
            {
                int insertAt = filled++;
                while (insertAt > 0 && scores[insertAt - 1] < score)
                {
                    scores[insertAt] = scores[insertAt - 1];
                    indices[insertAt] = indices[insertAt - 1];
                    insertAt--;
                }
                scores[insertAt] = score;
                indices[insertAt] = i;
            }
            else if (score > scores[selectedCount - 1])
            {
                int insertAt = selectedCount - 1;
                while (insertAt > 0 && scores[insertAt - 1] < score)
                {
                    scores[insertAt] = scores[insertAt - 1];
                    indices[insertAt] = indices[insertAt - 1];
                    insertAt--;
                }
                scores[insertAt] = score;
                indices[insertAt] = i;
            }
        }

        lightData = new NumericsVector4(0f, isClustered ? count : filled, 1f, 0f);
        lightIndices0 = new NumericsVector4(
            filled > 0 ? indices[0] : 0f,
            filled > 1 ? indices[1] : 0f,
            filled > 2 ? indices[2] : 0f,
            filled > 3 ? indices[3] : 0f);
        lightIndices1 = new NumericsVector4(
            filled > 4 ? indices[4] : 0f,
            filled > 5 ? indices[5] : 0f,
            filled > 6 ? indices[6] : 0f,
            filled > 7 ? indices[7] : 0f);
    }

    internal static PackedMainLightShadowUniforms PackMainLightShadowUniforms(
        in NumericsMatrix4x4 worldToShadow0,
        NumericsVector3 splitSphereCenterLH,
        float splitSphereRadiusSq,
        float shadowStrength,
        bool softShadows,
        int shadowMapSize,
        float shadowFadeScale = 0f,
        float shadowFadeBias = 0f)
    {
        Span<NumericsMatrix4x4> matrices = [worldToShadow0];
        Span<NumericsVector4> spheres = [new NumericsVector4(splitSphereCenterLH, float.IsFinite(splitSphereRadiusSq) && splitSphereRadiusSq > 0f ? splitSphereRadiusSq : 0f)];
        return PackMainLightShadowUniforms(
            matrices,
            spheres,
            new NumericsVector4(spheres[0].W, 0f, 0f, 0f),
            shadowStrength,
            softShadows,
            shadowMapSize,
            shadowFadeScale,
            shadowFadeBias);
    }

    internal static PackedMainLightShadowUniforms PackMainLightShadowUniforms(
        in ShadowCascadeResult cascades,
        float shadowStrength,
        bool softShadows,
        int shadowMapSize)
    {
        Span<NumericsMatrix4x4> matrices =
        [
            cascades.WorldToShadow0,
            cascades.WorldToShadow1,
            cascades.WorldToShadow2,
            cascades.WorldToShadow3
        ];
        Span<NumericsVector4> spheres =
        [
            cascades.SplitSphere0,
            cascades.SplitSphere1,
            cascades.SplitSphere2,
            cascades.SplitSphere3
        ];
        int activeCount = Math.Clamp(cascades.CascadeCount, 1, 4);
        Span<NumericsVector4> atlasRects = stackalloc NumericsVector4[activeCount];
        for (int i = 0; i < activeCount && i < cascades.Cascades.Length; i++)
        {
            atlasRects[i] = cascades.Cascades[i].AtlasRectNormalized;
        }
        return PackMainLightShadowUniforms(
            matrices.Slice(0, activeCount),
            spheres.Slice(0, activeCount),
            cascades.SplitSqRadii,
            shadowStrength,
            softShadows,
            shadowMapSize,
            cascades.ShadowFadeScale,
            cascades.ShadowFadeBias,
            cascades.ShadowFadeParams,
            atlasRects);
    }

    internal static PackedMainLightShadowUniforms PackMainLightShadowUniforms(
        ReadOnlySpan<NumericsMatrix4x4> worldToShadow,
        ReadOnlySpan<NumericsVector4> cascadeSplitSpheres,
        NumericsVector4 splitSphereRadii,
        float shadowStrength,
        bool softShadows,
        int shadowMapSize,
        float shadowFadeScale = 0f,
        float shadowFadeBias = 0f,
        NumericsVector4 shadowFadeParams = default,
        ReadOnlySpan<NumericsVector4> atlasRects = default)
    {
        int safeSize = Math.Max(1, shadowMapSize);
        float invSize = 1f / safeSize;
        float halfTexel = 0.5f * invSize;
        float clampedStrength = float.IsFinite(shadowStrength) ? Math.Clamp(shadowStrength, 0f, 1f) : 0f;
        int cascadeCount = Math.Clamp(worldToShadow.Length, 1, 4);

        NumericsMatrix4x4 m0 = cascadeCount > 0 ? worldToShadow[0] : default;
        NumericsMatrix4x4 m1 = cascadeCount > 1 ? worldToShadow[1] : default;
        NumericsMatrix4x4 m2 = cascadeCount > 2 ? worldToShadow[2] : default;
        NumericsMatrix4x4 m3 = cascadeCount > 3 ? worldToShadow[3] : default;

        NumericsVector4 s0 = cascadeSplitSpheres.Length > 0 ? SanitizeSplitSphere(cascadeSplitSpheres[0]) : NumericsVector4.Zero;
        NumericsVector4 s1 = cascadeSplitSpheres.Length > 1 ? SanitizeSplitSphere(cascadeSplitSpheres[1]) : NumericsVector4.Zero;
        NumericsVector4 s2 = cascadeSplitSpheres.Length > 2 ? SanitizeSplitSphere(cascadeSplitSpheres[2]) : NumericsVector4.Zero;
        NumericsVector4 s3 = cascadeSplitSpheres.Length > 3 ? SanitizeSplitSphere(cascadeSplitSpheres[3]) : NumericsVector4.Zero;

        // Preserve URP's 4-vector texel offset layout; UV coordinates are already mapped into the atlas tile.
        NumericsVector4 off0 = new(-halfTexel, -halfTexel, halfTexel, -halfTexel);
        NumericsVector4 off1 = new(-halfTexel, halfTexel, halfTexel, halfTexel);
        NumericsVector4 off2 = new(halfTexel, -halfTexel, 0f, 0f);
        NumericsVector4 off3 = new(halfTexel, halfTexel, 0f, 0f);

        return new PackedMainLightShadowUniforms(
            WorldToShadow0: m0,
            WorldToShadow1: m1,
            WorldToShadow2: m2,
            WorldToShadow3: m3,
            CascadeSplitSphere0: s0,
            CascadeSplitSphere1: s1,
            CascadeSplitSphere2: s2,
            CascadeSplitSphere3: s3,
            CascadeSplitSphereRadii: new NumericsVector4(
                float.IsFinite(splitSphereRadii.X) && splitSphereRadii.X > 0f ? splitSphereRadii.X : 0f,
                float.IsFinite(splitSphereRadii.Y) && splitSphereRadii.Y > 0f ? splitSphereRadii.Y : 0f,
                float.IsFinite(splitSphereRadii.Z) && splitSphereRadii.Z > 0f ? splitSphereRadii.Z : 0f,
                float.IsFinite(splitSphereRadii.W) && splitSphereRadii.W > 0f ? splitSphereRadii.W : 0f),
            ShadowParams: clampedStrength > 0f
                ? new NumericsVector4(clampedStrength, softShadows ? 1f : 0f, shadowFadeScale, shadowFadeBias)
                : NumericsVector4.Zero,
            ShadowmapSize: new NumericsVector4(invSize, invSize, safeSize, safeSize),
            ShadowOffset0: off0,
            ShadowOffset1: off1,
            ShadowOffset2: off2,
            ShadowOffset3: off3)
        {
            WorldToShadow4 = ShadowCascadeMath.BuildOutOfBoundsShadowMatrix(),
            ShadowFadeParams = shadowFadeParams != default
                ? shadowFadeParams
                : new NumericsVector4(shadowFadeScale, shadowFadeBias, 0f, 0f),
            CascadeCount = cascadeCount,
            CascadeAtlasRects = atlasRects.Length > 0 ? atlasRects.ToArray() : Array.Empty<NumericsVector4>()
        };

        static NumericsVector4 SanitizeSplitSphere(NumericsVector4 sphere) =>
            new(sphere.X, sphere.Y, sphere.Z, float.IsFinite(sphere.W) && sphere.W > 0f ? sphere.W : 0f);
    }

    internal static PackedAdditionalLightShadowUniforms PackAdditionalLightShadowUniforms(
        int lightCount,
        ReadOnlySpan<NumericsMatrix4x4> worldToShadow,
        ReadOnlySpan<int> atlasSliceIndices,
        ReadOnlySpan<float> shadowStrengths,
        ReadOnlySpan<bool> softShadows,
        int atlasWidth,
        int atlasHeight,
        float shadowDistance = 0f,
        float cascadeBorder = 0.1f)
    {
        int count = Math.Max(0, lightCount);
        var matrices = new NumericsMatrix4x4[count];
        var paramsVec = new NumericsVector4[count];
        for (int i = 0; i < count; i++)
        {
            int slice = i < atlasSliceIndices.Length ? atlasSliceIndices[i] : -1;
            float strength = i < shadowStrengths.Length && float.IsFinite(shadowStrengths[i])
                ? Math.Clamp(shadowStrengths[i], 0f, 1f)
                : 0f;
            bool isSoft = i < softShadows.Length && softShadows[i];
            if (slice >= 0 && strength > 0f && i < worldToShadow.Length)
            {
                matrices[i] = worldToShadow[i];
                paramsVec[i] = new NumericsVector4(strength, isSoft ? 1f : 0f, 0f, slice);
            }
            else
            {
                matrices[i] = default;
                paramsVec[i] = new NumericsVector4(0f, 0f, 0f, -1f);
            }
        }

        int safeW = Math.Max(1, atlasWidth);
        int safeH = Math.Max(1, atlasHeight);
        float invW = 1f / safeW;
        float invH = 1f / safeH;
        float halfX = 0.5f * invW;
        float halfY = 0.5f * invH;
        NumericsVector4 fadeParams = NumericsVector4.Zero;
        if (shadowDistance > 0f)
        {
            ShadowCascadeMath.ComputeBorderAndDistanceFade(shadowDistance, cascadeBorder, out _, out _, out fadeParams);
        }

        return new PackedAdditionalLightShadowUniforms(
            WorldToShadow: matrices,
            ShadowParams: paramsVec,
            ShadowOffset0: new NumericsVector4(-halfX, -halfY, halfX, -halfY),
            ShadowOffset1: new NumericsVector4(-halfX, halfY, halfX, halfY),
            ShadowmapSize: new NumericsVector4(invW, invH, safeW, safeH),
            ShadowFadeParams: fadeParams);
    }

    internal static bool IsHdrTextureFormat(TextureFormat format) => format is
        TextureFormat.BC6H
        or TextureFormat.RGBAHalf
        or TextureFormat.RGBAFloat
        or TextureFormat.RGBFloat
        or TextureFormat.ARGBFloat
        or TextureFormat.RGB9e5Float
        or TextureFormat.ASTC_HDR_4x4
        or TextureFormat.ASTC_HDR_5x5
        or TextureFormat.ASTC_HDR_6x6
        or TextureFormat.ASTC_HDR_8x8
        or TextureFormat.ASTC_HDR_10x10
        or TextureFormat.ASTC_HDR_12x12;

    /// <summary>
    /// Computes Unity's <c>unity_Lightmap_HDR</c> decode vector from the real lightmap texture format:
    /// full HDR formats (<c>BC6H</c>, <c>RGBAHalf</c>, <c>RGBAFloat</c>, <c>RGB9e5Float</c>) use identity <c>(1, 1, 0, 0)</c>,
    /// while RGBM/dLDR formats use Unity's exact linear <c>(34.493242, 2.2, 0, 1)</c> or gamma <c>(5, 1, 0, 0)</c> constants.
    /// </summary>
    internal static NumericsVector4 ComputeLightmapHdrParams(TextureFormat format, bool linearColorSpace = true) =>
        ComputeLightmapHdrParams(format, lightmapFormat: 0, linearColorSpace);

    internal static NumericsVector4 ComputeLightmapHdrParams(TextureFormat format, int lightmapFormat, bool linearColorSpace = true)
    {
        // Unity TextureUsageMode values: 1 = BakedLightmapDoubleLDR, 2 = BakedLightmapRGBM,
        // 5 = RGBMEncoded, 8 = BakedLightmapFullHDR, 9 = RealtimeLightmapRGBM.
        if (lightmapFormat == 8 || IsHdrTextureFormat(format))
        {
            return new NumericsVector4(1f, 1f, 0f, 0f);
        }

        if (lightmapFormat == 1)
        {
            return linearColorSpace
                ? new NumericsVector4(4.5947938f, 1f, 0f, 0f)
                : new NumericsVector4(2f, 1f, 0f, 0f);
        }

        if (lightmapFormat is 2 or 5 or 9)
        {
            return linearColorSpace
                ? new NumericsVector4(34.493242f, 2.2f, 0f, 1f)
                : new NumericsVector4(5f, 1f, 0f, 0f);
        }

        return linearColorSpace
            ? new NumericsVector4(34.493242f, 2.2f, 0f, 1f)
            : new NumericsVector4(5f, 1f, 0f, 0f);
    }

    internal static NumericsVector4 ComputeSpecCubeHdrParams(
        TextureFormat format,
        float reflectionIntensity = 1f,
        bool isHdrProbe = false,
        bool linearColorSpace = true)
    {
        float intensity = float.IsFinite(reflectionIntensity) ? MathF.Max(0f, reflectionIntensity) : 1f;
        if (IsHdrTextureFormat(format) || !isHdrProbe)
        {
            return new NumericsVector4(intensity, 1f, 0f, 0f);
        }

        return linearColorSpace
            ? new NumericsVector4(34.493242f * intensity, 2.2f, 0f, 1f)
            : new NumericsVector4(5f * intensity, 1f, 0f, 0f);
    }

    /// <summary>
    /// Computes exact Unity <c>unity_FogParams</c> and <c>unity_FogColor</c> uniforms.
    /// When fog is disabled, returns <c>unity_FogParams = (0, 0, 0, 1)</c> (mathematical no-op across all 3 fog modes).
    /// </summary>
    internal static (NumericsVector4 FogParams, NumericsVector4 FogColor) ComputeUnityFogUniforms(
        Scene3DEnvironmentInfo? environment,
        bool fogEnabled,
        bool linearColorSpace = true)
    {
        if (environment == null)
        {
            return (new NumericsVector4(0f, 0f, 0f, 1f), new NumericsVector4(0.18f, 0.18f, 0.18f, 1f));
        }

        return ComputeUnityFogUniforms(
            fogEnabled && environment.FogEnabled,
            environment.FogMode,
            environment.FogDensity,
            environment.LinearFogStart,
            environment.LinearFogEnd,
            environment.FogColor,
            linearColorSpace);
    }

    internal static (NumericsVector4 FogParams, NumericsVector4 FogColor) ComputeUnityFogUniforms(
        bool fogEnabled,
        int fogMode,
        float fogDensity,
        float linearFogStart,
        float linearFogEnd,
        NumericsVector3 fogColorSrgb,
        bool linearColorSpace = true)
    {
        var colorRgb = new NumericsVector3(
            float.IsFinite(fogColorSrgb.X) ? Math.Clamp(fogColorSrgb.X, 0f, 4f) : 0.5f,
            float.IsFinite(fogColorSrgb.Y) ? Math.Clamp(fogColorSrgb.Y, 0f, 4f) : 0.5f,
            float.IsFinite(fogColorSrgb.Z) ? Math.Clamp(fogColorSrgb.Z, 0f, 4f) : 0.5f);

        var fogColor = linearColorSpace
            ? new NumericsVector4(
                SoftUniformDefaults.SrgbToLinear(colorRgb.X),
                SoftUniformDefaults.SrgbToLinear(colorRgb.Y),
                SoftUniformDefaults.SrgbToLinear(colorRgb.Z),
                1f)
            : new NumericsVector4(colorRgb, 1f);

        if (!fogEnabled || fogMode <= 0)
        {
            return (new NumericsVector4(0f, 0f, 0f, 1f), fogColor);
        }

        float d = float.IsFinite(fogDensity) ? MathF.Max(0f, fogDensity) : 0f;
        float start = float.IsFinite(linearFogStart) ? linearFogStart : 0f;
        float end = float.IsFinite(linearFogEnd) ? linearFogEnd : 300f;
        float span = MathF.Max(end - start, 1e-4f);

        var fogParams = new NumericsVector4(
            d * 1.2011224f,  // density / sqrt(ln(2)) for FOG_EXP2
            d * 1.4426950f,  // density / ln(2) for FOG_EXP
            -1f / span,      // -1 / (end - start) for FOG_LINEAR
            end / span);     // end / (end - start) for FOG_LINEAR

        return (fogParams, fogColor);
    }

    /// <summary>
    /// Packs Unity L0+L1+L2 Spherical Harmonics registers (<c>unity_SHAr/g/b</c>, <c>unity_SHBr/g/b</c>, <c>unity_SHC</c>)
    /// from <see cref="Scene3DEnvironmentInfo"/> (Skybox L2 <c>AmbientProbeSh</c>, Trilight, or Flat) or calibrated studio SH.
    /// Unity always binds linear SH coefficients in <c>unity_SH*</c> even in Gamma projects because shaders compiled with
    /// <c>UNITY_COLORSPACE_GAMMA</c> apply <c>LinearToGammaSpace</c> / <c>LinearToSRGB</c> after evaluating SH.
    /// </summary>
    internal static UnityShaderShVectors ComputeSceneEnvironmentSh(
        Scene3DEnvironmentInfo? environment,
        NumericsVector3 fallbackAmbientLinear,
        ShaderPreviewLight mainLight,
        bool useSceneEnvironment)
    {
        if (useSceneEnvironment && environment is { HasRenderSettings: true })
        {
            float intensity = float.IsFinite(environment.AmbientIntensity)
                ? MathF.Max(0f, environment.AmbientIntensity)
                : 1f;

            if (environment.AmbientMode == 4
                && environment.AmbientProbeSh is { Length: >= SphericalHarmonicsL2.CoefficientCount } customProbeSh)
            {
                return SphericalHarmonicsL2.ToUnityShaderVectors(customProbeSh);
            }

            if (environment.AmbientMode == 0
                && environment.AmbientProbeSh is { Length: >= SphericalHarmonicsL2.CoefficientCount } probeSh
                && HasNonZeroShEnergy(probeSh))
            {
                return SphericalHarmonicsL2.ToUnityShaderVectors(probeSh);
            }

            if (environment.AmbientMode == 1)
            {
                var sky = SrgbVectorToLinear(environment.AmbientSkyColor) * intensity;
                var equator = SrgbVectorToLinear(environment.AmbientEquatorColor) * intensity;
                var ground = SrgbVectorToLinear(environment.AmbientGroundColor) * intensity;

                // Project f(y) = poleAvg + l1Y * y + diff * (1 - y^2) onto Unity's SH L2 basis so
                // nz^2 + (nx^2 - ny^2) = 1 - 2 * ny^2 stays radially symmetric around Y while matching
                // sky (+Y), equator (Y = 0), and ground (-Y) exactly.
                var poleAvg = (sky + ground) * 0.5f;
                var diff = equator - poleAvg;
                var r0 = poleAvg + diff * (2f / 3f);
                var r1 = (sky - ground) * 0.5f;
                var r6 = diff * (1f / 6f);
                var r8 = diff * 0.5f;

                Span<float> shCoeffs = stackalloc float[SphericalHarmonicsL2.CoefficientCount];
                shCoeffs.Clear();
                shCoeffs[0] = r0.X; shCoeffs[1] = r1.X; shCoeffs[6] = r6.X; shCoeffs[8] = r8.X;
                shCoeffs[9] = r0.Y; shCoeffs[10] = r1.Y; shCoeffs[15] = r6.Y; shCoeffs[17] = r8.Y;
                shCoeffs[18] = r0.Z; shCoeffs[19] = r1.Z; shCoeffs[24] = r6.Z; shCoeffs[26] = r8.Z;
                return SphericalHarmonicsL2.ToUnityShaderVectors(shCoeffs);
            }

            var flat = SrgbVectorToLinear(environment.AmbientSkyColor) * intensity;
            return new UnityShaderShVectors(
                ShAr: new NumericsVector4(0f, 0f, 0f, flat.X),
                ShAg: new NumericsVector4(0f, 0f, 0f, flat.Y),
                ShAb: new NumericsVector4(0f, 0f, 0f, flat.Z),
                ShBr: NumericsVector4.Zero,
                ShBg: NumericsVector4.Zero,
                ShBb: NumericsVector4.Zero,
                ShC: new NumericsVector4(0f, 0f, 0f, 1f));
        }

        var (shAr, shAg, shAb) = ComputeHemisphereSh(fallbackAmbientLinear, mainLight);
        return new UnityShaderShVectors(
            ShAr: shAr,
            ShAg: shAg,
            ShAb: shAb,
            ShBr: NumericsVector4.Zero,
            ShBg: NumericsVector4.Zero,
            ShBb: NumericsVector4.Zero,
            ShC: new NumericsVector4(0f, 0f, 0f, 1f));

        static NumericsVector3 SrgbVectorToLinear(NumericsVector3 srgb) => new(
            SoftUniformDefaults.SrgbToLinear(float.IsFinite(srgb.X) ? MathF.Max(0f, srgb.X) : 0f),
            SoftUniformDefaults.SrgbToLinear(float.IsFinite(srgb.Y) ? MathF.Max(0f, srgb.Y) : 0f),
            SoftUniformDefaults.SrgbToLinear(float.IsFinite(srgb.Z) ? MathF.Max(0f, srgb.Z) : 0f));
    }

    internal static bool HasNonZeroShEnergy(float[] sh)
    {
        for (int i = 0; i < SphericalHarmonicsL2.CoefficientCount; i++)
        {
            if (float.IsFinite(sh[i]) && MathF.Abs(sh[i]) > 1e-6f)
            {
                return true;
            }
        }
        return false;
    }

    internal static NumericsVector3 ConvertPointRhToLh(NumericsVector3 rh) =>
        new(
            float.IsFinite(rh.X) ? -rh.X : 0f,
            float.IsFinite(rh.Y) ? rh.Y : 0f,
            float.IsFinite(rh.Z) ? rh.Z : 0f);

    internal static NumericsVector3 ConvertDirectionRhToLh(NumericsVector3 rh, NumericsVector3 fallbackLh)
    {
        var lh = new NumericsVector3(
            float.IsFinite(rh.X) ? -rh.X : 0f,
            float.IsFinite(rh.Y) ? rh.Y : 0f,
            float.IsFinite(rh.Z) ? rh.Z : 0f);
        float lenSq = lh.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-8f ? lh / MathF.Sqrt(lenSq) : fallbackLh;
    }

    private static bool IsPackableAdditionalLight(Scene3DLightInfo? light) =>
        light is { IsRealtimeContributor: true };

    private static bool HasBoundTexture(IReadOnlyDictionary<string, UnityTexEnv> slots, string name) =>
        slots.TryGetValue(name, out var slot) && !slot.m_Texture.IsNull;

    internal static bool TryDecodeLegacyLwrpPipeline(
        ReadOnlySpan<byte> body,
        string? typeHashHex,
        out LightweightPipelineAssetData result) =>
        LwrpPipelineRules.TryDecodeLegacyLwrpPipeline(body, typeHashHex, out result);

    internal static bool TryDecodeLegacyUrpPipeline(
        ReadOnlySpan<byte> body,
        out LegacyUrpPipelineAssetData result) =>
        LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(body, out result);

    internal static bool TryDecodeLegacyForwardRenderer(
        ReadOnlySpan<byte> body,
        out LegacyForwardRendererData result) =>
        LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(body, out result);

    internal static bool TryDecodeLegacyPostProcessVolume(
        ReadOnlySpan<byte> body,
        out LegacyPostProcessVolumeData result) =>
        LegacySrpStrippedDecoders.TryDecodeLegacyPostProcessVolume(body, out result);
}
