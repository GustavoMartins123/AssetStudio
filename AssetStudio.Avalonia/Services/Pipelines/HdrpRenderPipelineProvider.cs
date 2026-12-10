using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Matrix = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal sealed class HdrpRenderPipelineProvider : IRenderPipelineProvider
{
    internal static HdrpRenderPipelineProvider Instance { get; } = new();

    public RenderPipelineKind Kind => RenderPipelineKind.Hdrp;
    public string DisplayName => "High Definition Render Pipeline";
    public int Priority => 0;
    public bool AllowRelaxedKeywordMatching => false;
    public bool AllowSoftUniformFallbacks => false;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        RenderPipelineDetector.Detect(subShader, reader.Name) == Kind;

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter)
    {
        var first = reader.SubShaders.FirstOrDefault(HasExecutablePass);
        return first != null && CanHandle(reader, first) ? first : null;
    }

    internal ShaderPreviewSubShader? SelectSceneSubShader(ShaderPreviewReader reader) =>
        reader.SubShaders.FirstOrDefault(sub => RenderPipelineDetector.Detect(sub, reader.Name) switch
        {
            RenderPipelineKind.Hdrp => HasExecutablePass(sub),
            RenderPipelineKind.BuiltIn => sub.Passes.Any(IsDefaultUnlit),
            _ => false
        });

    private static bool HasExecutablePass(ShaderPreviewSubShader sub) =>
        sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasDirect3D11);

    internal static ShaderPreviewPassDefinition SelectColorPass(string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes, IReadOnlyDictionary<string, NumericsVector4> values, int renderQueue,
        Scene3DHdrpFrameSettings? frame = null)
    {
        if (passes.FirstOrDefault(pass => IsMode(pass, "DBufferMesh")) is { } decal)
        {
            if (frame is not { Decals: true }) throw new NotSupportedException($"'{shaderName}' requires an active HDRP decal buffer.");
            if (values.TryGetValue("_AffectEmission", out var emission) && emission.X != 0)
                throw new NotSupportedException($"'{shaderName}' requires the HDRP emissive decal pass.");
            return decal;
        }
        if (passes.FirstOrDefault(pass => IsMode(pass, "ForwardOnly")) is { } forwardOnly)
        {
            return forwardOnly;
        }
        bool opaque = values.TryGetValue("_SurfaceType", out var surface) ? surface.X == 0 : renderQueue <= 2500;
        if (opaque && passes.FirstOrDefault(pass => IsMode(pass, "GBuffer")) is { } gbuffer)
        {
            // HDRP 14 Lit material IDs 1 and 4 use the Standard and Specular Color GBuffer layout.
            if (values.TryGetValue("_MaterialID", out var id) && id.X is not (1 or 4))
                throw new NotSupportedException($"'{shaderName}' uses unsupported HDRP Lit material type {id.X}.");
            if (values.TryGetValue("_CoatMask", out var coat) && coat.X > 0)
                throw new NotSupportedException($"'{shaderName}' uses HDRP clear coat lighting.");
            return gbuffer;
        }
        return passes.FirstOrDefault(pass => IsMode(pass, "Forward"))
            ?? passes.FirstOrDefault(IsDefaultUnlit)
            ?? throw new NotSupportedException($"'{shaderName}' has no executable HDRP forward color pass.");
    }

    internal static ShaderPreviewPassDefinition SelectDecalProjectorPass(
        string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Scene3DHdrpFrameSettings? frame = null)
    {
        if (frame is { Decals: false } or { DecalBufferCount: 0 })
            throw new NotSupportedException($"'{shaderName}' requires an active HDRP decal buffer.");
        return passes.FirstOrDefault(pass => IsMode(pass, "DBufferProjector"))
            ?? throw new NotSupportedException($"'{shaderName}' has no executable HDRP DBufferProjector pass.");
    }

    internal static ShaderPreviewPassDefinition? FindDecalProjectorEmissivePass(IReadOnlyList<ShaderPreviewPassDefinition> passes) =>
        passes.FirstOrDefault(pass => IsMode(pass, "DecalProjectorForwardEmissive"));

    internal static ShaderPreviewPassDefinition? FindShadowCasterPass(IReadOnlyList<ShaderPreviewPassDefinition> passes) =>
        passes.FirstOrDefault(pass => IsMode(pass, "ShadowCaster"));

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.Type == PassType.Normal && pass.HasDirect3D11 && pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsDefaultUnlit(ShaderPreviewPassDefinition pass) =>
        pass.Type == PassType.Normal && pass.HasDirect3D11 &&
        (!pass.HasLightModeTag || pass.LightMode.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase));

    public bool IsColorPass(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses, BuiltInLightingPass lightingPass, int lightCount) =>
        IsMode(pass, "GBuffer") || IsMode(pass, "Forward") || IsMode(pass, "ForwardOnly") || IsDefaultUnlit(pass);

    internal const int DirectionalLightDataStride = 236;
    internal const int PunctualLightDataStride = 224;
    internal const int DirectionalShadowDataStride = 96;
    internal const int HdShadowDataStride = 208;
    internal const int HdrpLightTypePoint = 1;
    internal const int HdrpLightTypeSpot = 2;
    internal const int HdrpLightTypePyramidSpot = 3;
    internal const int HdrpLightTypeBoxSpot = 4;

    internal const string CascadeShadowAtlasSizeUniform = "_CascadeShadowAtlasSize";
    internal const string ShadowAtlasSizeUniform = "_ShadowAtlasSize";
    internal const string CascadeShadowCountUniform = "_CascadeShadowCount";
    internal const string DirectionalShadowIndexUniform = "_DirectionalShadowIndex";
    internal const string EnableDecalLayersUniform = "_EnableDecalLayers";
    internal const string NormalToWorldUniform = "_NormalToWorld";
    internal const string DecalLayerMaskFromDecalUniform = "_DecalLayerMaskFromDecal";
    internal const string DecalPrepassTextureName = "_DecalPrepassTexture";

    private const int InvalidScreenSpaceShadowIndex = 0xFF;
    // Finite sentinel matching PackConstantsInto's rendering/decal layer mask expansion to 0xFFFFFFFF for int/uint params.
    private static readonly float AllDecalLayersMaskFloat = BitConverter.UInt32BitsToSingle(0x3FFFFFFFu);
    private static readonly Lazy<ShaderPreviewTexture> DitherMaskLod = new(BuildDitherMaskLod);

    private static readonly string[] HdrpShadowQualityKeywords = ["SHADOW_MEDIUM", "SHADOW_LOW", "SHADOW_HIGH", "SHADOW_VERY_HIGH"];
    private static readonly string[] HdrpAreaShadowQualityKeywords = ["AREA_SHADOW_MEDIUM", "AREA_SHADOW_HIGH"];
    private static readonly string[] HdrpMaskMapKeywords = ["_MASKMAP", "_MASKMAP0", "_MASKMAP1", "_MASKMAP2", "_MASKMAP3"];
    private static readonly string[] HdrpDetailMapKeywords = ["_DETAIL_MAP", "_DETAIL_MAP0", "_DETAIL_MAP1", "_DETAIL_MAP2", "_DETAIL_MAP3"];
    private static readonly string[] HdrpNormalMapTangentSpaceKeywords =
        ["_NORMALMAP_TANGENT_SPACE", "_NORMALMAP_TANGENT_SPACE0", "_NORMALMAP_TANGENT_SPACE1", "_NORMALMAP_TANGENT_SPACE2", "_NORMALMAP_TANGENT_SPACE3"];
    private static readonly string[][] HdrpShadingOnlyStripGroups =
    [
        HdrpMaskMapKeywords,
        HdrpDetailMapKeywords,
        HdrpNormalMapTangentSpaceKeywords,
        [.. HdrpMaskMapKeywords, .. HdrpDetailMapKeywords],
        [.. HdrpMaskMapKeywords, .. HdrpNormalMapTangentSpaceKeywords],
        [.. HdrpDetailMapKeywords, .. HdrpNormalMapTangentSpaceKeywords],
        [.. HdrpMaskMapKeywords, .. HdrpDetailMapKeywords, .. HdrpNormalMapTangentSpaceKeywords]
    ];
    private static readonly string[] HdrpInstancingStripKeywords =
        ["INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON"];
    private static readonly string[] HdrpShadowCasterStripKeywords =
    [
        "INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "LIGHT_LAYERS", "DECALS_OFF", "DECALS_3RT", "DECALS_4RT", "DECAL_SURFACE_GRADIENT",
        "WRITE_DECAL_BUFFER", "WRITE_NORMAL_BUFFER",
        "PROBE_VOLUMES_OFF", "PROBE_VOLUMES_L1", "PROBE_VOLUMES_L2",
        "SHADOW_LOW", "SHADOW_MEDIUM", "SHADOW_HIGH", "SHADOW_VERY_HIGH",
        "AREA_SHADOW_MEDIUM", "AREA_SHADOW_HIGH",
        "SCREEN_SPACE_SHADOWS_OFF", "SCREEN_SPACE_SHADOWS_ON",
        "USE_CLUSTERED_LIGHTLIST", "USE_FPTL_LIGHTLIST",
        "SHADOWS_OFF", "SHADOWS_DEPTH", "SHADOWS_CUBE", "SHADOWS_SCREEN",
        "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        "DIRECTIONAL", "POINT", "SPOT",
        "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHTS",
        "LIGHTMAP_OFF", "DIRLIGHTMAP_OFF", "DYNAMICLIGHTMAP_OFF"
    ];
    private static readonly Dictionary<string, ShaderPreviewStructuredBufferData> EmptyForwardStructuredBuffers = new(StringComparer.Ordinal)
    {
        ["g_vLightListCluster"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["g_vLayeredOffsetsBuffer"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["g_logBaseBuffer"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["g_vLightListTile"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["_LightDatas"] = new(PunctualLightDataStride, new byte[PunctualLightDataStride]),
        ["_EnvLightDatas"] = new(288, new byte[288]),
        ["_DecalDatas"] = new(240, new byte[240]),
        ["_HDShadowDatas"] = new(HdShadowDataStride, new byte[HdShadowDataStride]),
        ["_HDDirectionalShadowData"] = new(DirectionalShadowDataStride, new byte[DirectionalShadowDataStride])
    };

    internal static LegacyShaderPreviewPass PreparePass(ShaderPreviewReader reader, ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass, IReadOnlySet<string> materialKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, Scene3DHdrpFrameSettings? frame = null,
        Scene3DShaderPrepareOptions? sceneOptions = null, int renderQueue = 2000)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        bool isForward = pass.LightMode.Equals("Forward", StringComparison.OrdinalIgnoreCase);
        bool isForwardOnly = pass.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase);
        bool isDepthOnly = pass.LightMode.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase)
            || pass.LightMode.Equals("DepthForwardOnly", StringComparison.OrdinalIgnoreCase);
        bool isDecalMesh = pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase);
        bool isDecalProjector = pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase);
        bool isDecalEmissive = pass.LightMode.Equals("DecalProjectorForwardEmissive", StringComparison.OrdinalIgnoreCase)
            || pass.LightMode.Equals("DecalMeshForwardEmissive", StringComparison.OrdinalIgnoreCase);
        bool isDecalPass = isDecalMesh || isDecalProjector || isDecalEmissive;

        if (declared.Contains("PROBE_VOLUMES_OFF")) active.Add("PROBE_VOLUMES_OFF");
        if (!isDecalEmissive)
        {
            if (frame is { } settings)
            {
                if (settings.LightLayers) active.Add("LIGHT_LAYERS");
                if (settings.DecalSurfaceGradient) active.Add("DECAL_SURFACE_GRADIENT");
                active.Add(settings.DecalBufferCount switch
                {
                    0 => "DECALS_OFF", 3 => "DECALS_3RT", 4 => "DECALS_4RT",
                    _ => throw new NotSupportedException($"Invalid HDRP DBuffer layout ({settings.DecalBufferCount} targets).")
                });
            }
            else
            {
                bool threeTargets = declared.Contains("DECALS_3RT");
                bool fourTargets = declared.Contains("DECALS_4RT");
                if (declared.Contains("DECALS_OFF")) active.Add("DECALS_OFF");
                else if (threeTargets && fourTargets)
                    throw new NotSupportedException($"HDRP pass '{pass.DisplayName}' requires the active DBuffer layout.");
                else if (threeTargets || fourTargets)
                    active.Add(threeTargets ? "DECALS_3RT" : "DECALS_4RT");
            }
        }

        bool transparent = active.Contains("_SURFACE_TYPE_TRANSPARENT")
            || (values.TryGetValue("_SurfaceType", out var surface) && surface.X != 0)
            || renderQueue > 2500;
        if (isForward || isForwardOnly)
        {
            AddFirstDeclared(active, declared, HdrpShadowQualityKeywords);
            AddFirstDeclared(active, declared, HdrpAreaShadowQualityKeywords);
            active.Remove("SCREEN_SPACE_SHADOWS_ON");
            active.Remove("SCREEN_SPACE_SHADOWS_OFF");
        }

        string?[] lightListCandidates = BuildLightListCandidates(declared, isForward, isForwardOnly, transparent);
        string?[] screenSpaceShadowCandidates = BuildScreenSpaceShadowCandidates(declared, isForward || isForwardOnly);
        string?[] depthWriteCandidates = BuildDepthWriteCandidates(declared, isDepthOnly, active);
        string[][] lightmapCandidates = BuildLightmapCandidates(declared, sceneOptions, isDepthOnly || isDecalPass);

        Exception? firstError = null;
        foreach (string? lightList in lightListCandidates)
        {
            foreach (string? ssShadow in screenSpaceShadowCandidates)
            {
                foreach (string? depthWrite in depthWriteCandidates)
                {
                    foreach (string[] lmCombo in lightmapCandidates)
                    {
                        var candidate = new HashSet<string>(active, StringComparer.Ordinal);
                        if (lightList != null) candidate.Add(lightList);
                        if (ssShadow != null) candidate.Add(ssShadow);
                        if (depthWrite != null) candidate.Add(depthWrite);
                        for (int i = 0; i < lmCombo.Length; i++) candidate.Add(lmCombo[i]);

                        if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out var prepared, out var error))
                        {
                            return prepared!;
                        }
                        firstError ??= error;
                    }
                }
            }
        }

        // DepthOnly/DepthForwardOnly without WRITE_NORMAL_BUFFER does not sample smoothness mask, detail, or tangent normal maps;
        // Unity player builds strip those shading-only keywords from depth-only variants even when GBuffer enables them.
        if (isDepthOnly && !active.Contains("WRITE_NORMAL_BUFFER"))
        {
            for (int i = 0; i < HdrpShadingOnlyStripGroups.Length; i++)
            {
                if (TryPrepareWithoutKeywords(reader, sub, pass, active, depthWriteCandidates, values, compatible, HdrpShadingOnlyStripGroups[i], out var stripped))
                {
                    return stripped!;
                }
            }
        }

        throw firstError ?? new NotSupportedException($"HDRP pass '{pass.DisplayName}' has no matching D3D11 variant.");
    }

    internal static LegacyShaderPreviewPass PrepareShadowCasterPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);
        active.ExceptWith(HdrpShadowCasterStripKeywords);

        string?[] trailingCandidates = declared.Contains("SHADOWS_SHADOWMASK")
            ? [null, "SHADOWS_SHADOWMASK"]
            : [null];

        Exception? firstError = null;
        foreach (string? trailing in trailingCandidates)
        {
            var candidate = trailing == null ? active : new HashSet<string>(active, StringComparer.Ordinal) { trailing };
            if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out var prepared, out var error))
            {
                return prepared!;
            }
            firstError ??= error;
        }

        // Unity player builds strip shading-only keywords (_MASKMAP*, _DETAIL_MAP*, _NORMALMAP_TANGENT_SPACE*)
        // from ShadowCaster passes even when GBuffer/Forward enables them.
        for (int i = 0; i < HdrpShadingOnlyStripGroups.Length; i++)
        {
            if (TryPrepareWithoutKeywords(reader, sub, pass, active, trailingCandidates, values, compatible, HdrpShadingOnlyStripGroups[i], out var stripped))
            {
                return stripped!;
            }
        }

        throw firstError ?? new NotSupportedException($"HDRP ShadowCaster pass '{pass.DisplayName}' has no matching D3D11 variant.");
    }

    internal static LegacyShaderPreviewPass PrepareDecalProjectorPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame = null)
    {
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);

        try
        {
            return PreparePass(reader, sub, pass, active, values, compatible, frame);
        }
        catch (Exception firstError) when (firstError is NotSupportedException or InvalidDataException)
        {
            var declared = reader.GetDeclaredKeywords(pass);
            if (declared.Contains("LOD_FADE_CROSSFADE") && !active.Contains("LOD_FADE_CROSSFADE"))
            {
                active.Add("LOD_FADE_CROSSFADE");
                return PreparePass(reader, sub, pass, active, values, compatible, frame);
            }
            throw;
        }
    }

    internal static LegacyShaderPreviewPass PrepareDecalProjectorEmissivePass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame = null)
    {
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);

        try
        {
            return PreparePass(reader, sub, pass, active, values, compatible, frame);
        }
        catch (Exception firstError) when (firstError is NotSupportedException or InvalidDataException)
        {
            var declared = reader.GetDeclaredKeywords(pass);
            if (declared.Contains("LOD_FADE_CROSSFADE") && !active.Contains("LOD_FADE_CROSSFADE"))
            {
                active.Add("LOD_FADE_CROSSFADE");
                return PreparePass(reader, sub, pass, active, values, compatible, frame);
            }
            throw;
        }
    }

    internal static LegacyShaderPreviewPass? TryPrepareDecalBufferDepthPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        int renderQueue = 2000)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        if (!declared.Contains("WRITE_DECAL_BUFFER"))
        {
            return null;
        }

        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);
        active.Add("WRITE_DECAL_BUFFER");

        try
        {
            var prepared = PreparePass(reader, sub, pass, active, values, compatible, frame, sceneOptions, renderQueue);
            if (prepared.Keywords.Contains("WRITE_DECAL_BUFFER"))
            {
                return prepared;
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            // Fall through to optional LOD_FADE_CROSSFADE variant retry below.
        }

        if (declared.Contains("LOD_FADE_CROSSFADE") && !active.Contains("LOD_FADE_CROSSFADE"))
        {
            active.Add("LOD_FADE_CROSSFADE");
            try
            {
                var prepared = PreparePass(reader, sub, pass, active, values, compatible, frame, sceneOptions, renderQueue);
                if (prepared.Keywords.Contains("WRITE_DECAL_BUFFER"))
                {
                    return prepared;
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                return null;
            }
        }

        return null;
    }

    private static bool TryPrepareWithoutKeywords(ShaderPreviewReader reader, ShaderPreviewSubShader sub, ShaderPreviewPassDefinition pass,
        HashSet<string> active, string?[] depthWriteCandidates, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, string[] stripKeywords, out LegacyShaderPreviewPass? result)
    {
        var stripped = new HashSet<string>(active, StringComparer.Ordinal);
        bool removedAny = false;
        foreach (string kw in stripKeywords)
        {
            removedAny |= stripped.Remove(kw);
        }
        if (removedAny)
        {
            foreach (string? depthWrite in depthWriteCandidates)
            {
                var candidate = depthWrite == null ? stripped : new HashSet<string>(stripped, StringComparer.Ordinal) { depthWrite };
                if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out result, out _))
                {
                    return true;
                }
            }
        }
        result = null;
        return false;
    }

    private static bool TryPrepareExact(ShaderPreviewReader reader, ShaderPreviewSubShader sub, ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> keywords, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, out LegacyShaderPreviewPass? result, out Exception? error)
    {
        try
        {
            var prepared = reader.PreparePass(sub, pass, keywords, values);
            if (compatible != null && !compatible(prepared))
            {
                result = null;
                error = new NotSupportedException($"HDRP pass '{pass.DisplayName}' requires unsupported GPU features.");
                return false;
            }
            result = prepared;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            result = null;
            error = ex;
            return false;
        }
    }

    private static void AddFirstDeclared(HashSet<string> active, IReadOnlySet<string> declared, string[] candidates)
    {
        foreach (string kw in candidates)
        {
            if (declared.Contains(kw))
            {
                active.Add(kw);
                return;
            }
        }
    }

    private static string?[] BuildLightListCandidates(IReadOnlySet<string> declared, bool isForward, bool isForwardOnly, bool transparent)
    {
        if (!(isForward || isForwardOnly)) return [null];
        bool hasClustered = declared.Contains("USE_CLUSTERED_LIGHTLIST");
        bool hasFptl = declared.Contains("USE_FPTL_LIGHTLIST");
        if (isForward || transparent)
        {
            if (hasClustered && hasFptl) return ["USE_CLUSTERED_LIGHTLIST", "USE_FPTL_LIGHTLIST"];
            if (hasClustered) return ["USE_CLUSTERED_LIGHTLIST"];
            if (hasFptl) return ["USE_FPTL_LIGHTLIST"];
            return [null];
        }
        if (hasFptl && hasClustered) return ["USE_FPTL_LIGHTLIST", "USE_CLUSTERED_LIGHTLIST"];
        if (hasFptl) return ["USE_FPTL_LIGHTLIST"];
        if (hasClustered) return ["USE_CLUSTERED_LIGHTLIST"];
        return [null];
    }

    private static string?[] BuildDepthWriteCandidates(IReadOnlySet<string> declared, bool isDepthOnly, IReadOnlySet<string> active)
    {
        if (isDepthOnly && declared.Contains("WRITE_DECAL_BUFFER") && !active.Contains("WRITE_DECAL_BUFFER"))
        {
            return [null, "WRITE_DECAL_BUFFER"];
        }
        return [null];
    }

    private static string?[] BuildScreenSpaceShadowCandidates(IReadOnlySet<string> declared, bool isForwardPass)
    {
        if (!isForwardPass) return [null];
        bool hasOff = declared.Contains("SCREEN_SPACE_SHADOWS_OFF");
        bool hasOn = declared.Contains("SCREEN_SPACE_SHADOWS_ON");
        if (hasOff && hasOn) return ["SCREEN_SPACE_SHADOWS_OFF", "SCREEN_SPACE_SHADOWS_ON"];
        if (hasOff) return ["SCREEN_SPACE_SHADOWS_OFF"];
        if (hasOn) return ["SCREEN_SPACE_SHADOWS_ON"];
        return [null];
    }

    private static string[][] BuildLightmapCandidates(IReadOnlySet<string> declared, Scene3DShaderPrepareOptions? options, bool skipLightmaps)
    {
        if (skipLightmaps) return [[]];

        bool hasSm = declared.Contains("SHADOWS_SHADOWMASK");
        if (options == null)
        {
            return hasSm ? [[], ["SHADOWS_SHADOWMASK"]] : [[]];
        }

        bool allowLm = options.EnableLightmap && declared.Contains("LIGHTMAP_ON");
        bool allowDir = allowLm && options.EnableDirLightmap && declared.Contains("DIRLIGHTMAP_COMBINED");
        bool allowSm = (options.EnableShadowmask || options.HasSceneShadowmask) && hasSm;

        var combos = new List<string[]>(7);
        if (allowLm)
        {
            if (allowDir && allowSm) combos.Add(["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "SHADOWS_SHADOWMASK"]);
            if (allowSm) combos.Add(["LIGHTMAP_ON", "SHADOWS_SHADOWMASK"]);
            if (allowDir) combos.Add(["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED"]);
            combos.Add(["LIGHTMAP_ON"]);
            if (allowSm) combos.Add(["SHADOWS_SHADOWMASK"]);
            combos.Add([]);
            // Distance Shadowmask builds strip non-shadowmask variants globally; unity_ShadowMask defaults to white.
            if (hasSm && !allowSm) combos.Add(["SHADOWS_SHADOWMASK"]);
        }
        else if (hasSm)
        {
            // Additive sub-scenes without local lightmaps may still use player builds that stripped non-shadowmask variants.
            combos.Add([]);
            combos.Add(["SHADOWS_SHADOWMASK"]);
        }
        else
        {
            combos.Add([]);
        }

        return combos.ToArray();
    }

    public void ConfigureInitialValues(ShaderPreviewReader reader, ShaderPreviewSubShader subShader,
        Material? material, Dictionary<string, NumericsVector4> values)
    {
        values.TryAdd("_ProbeExposureScale", NumericsVector4.One);
        values.TryAdd("_ExposureMultiplier", NumericsVector4.One);
        values.TryAdd("_IndirectDiffuseLightingMultiplier", NumericsVector4.One);
    }

    public void ConfigureKeywords(ShaderPreviewReader reader, ShaderPreviewSubShader subShader, Material? material,
        HashSet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots)
    {
        if (reader.Name.Equals("HDRP/LayeredLit", StringComparison.Ordinal) && values.TryGetValue("_LayerCount", out var layerCount))
        {
            int count = (int)MathF.Round(layerCount.X);
            enabledKeywords.Remove("_LAYEREDLIT_3_LAYERS");
            enabledKeywords.Remove("_LAYEREDLIT_4_LAYERS");
            if (count == 3) enabledKeywords.Add("_LAYEREDLIT_3_LAYERS");
            else if (count == 4) enabledKeywords.Add("_LAYEREDLIT_4_LAYERS");
        }
    }

    public ShaderPreviewTexture? TryProvideDefaultTexture(string name, ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear, bool reversedZ) => (name, dimension) switch
    {
        ("_ExposureTexture" or "_PrevExposureTexture", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateExposureTexture(),
        ("_PreIntegratedFGD_GGXDisneyDiffuse", ShaderPreviewTextureDimension.Texture2D) => HdrpDeferredLighting.PreintegratedFgd,
        ("unity_ProbeVolumeSH" or "_VBufferLighting", ShaderPreviewTextureDimension.Texture3D) => SoftUniformDefaults.CreateSolid3D([0, 0, 0, 0]),
        ("_DitherMaskLOD", ShaderPreviewTextureDimension.Texture3D) => DitherMaskLod.Value,
        ("_DBufferTexture0" or "_DBufferTexture2" or "_ReflectionAtlas", ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([0, 0, 0, 255], 1),
        ("_DBufferTexture3" or "_ScreenSpaceShadowsTexture" or "_AmbientOcclusionTexture", ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([255, 255, 255, 255], 1),
        ("_DBufferTexture1", ShaderPreviewTextureDimension.Texture2DArray) => SoftUniformDefaults.CreateSolid2DArray([128, 128, 128, 255], 1),
        ("_ContactShadowTexture" or "_IndirectDiffuseTexture" or "_SsrLightingTexture" or DecalPrepassTextureName, ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([0, 0, 0, 0], 1),
        ("_LtcData", ShaderPreviewTextureDimension.Texture2DArray) => SoftUniformDefaults.CreateSolid2DArray([255, 0, 0, 255], 3),
        ("_CookieAtlas" or "unity_ShadowMask", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
        ("_DecalAtlas2D", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 0]),
        ("unity_Lightmap", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
        ("unity_LightmapInd", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([128, 128, 255, 128]),
        ("_ShadowmapAtlas" or "_CachedShadowmapAtlas" or "_ShadowmapCascadeAtlas" or "_ShadowmapAreaAtlas" or "_CachedAreaLightShadowmapAtlas",
            ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateShadowTexture(reversedZ),
        ("_SkyTexture" or "_EnvCubemapTextures", ShaderPreviewTextureDimension.TextureCubeArray)
            => SoftUniformDefaults.CreateSolidCubeArray([0, 0, 0, 255], 1),
        ("_SkyTexture", ShaderPreviewTextureDimension.Cube) => SoftUniformDefaults.CreateSolidCube([0, 0, 0, 255]),
        _ => null
    };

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

    internal static void WriteDirectionalLightData(
        Span<byte> dest,
        NumericsVector3 forwardLH,
        NumericsVector3 linearColorIntensity,
        uint lightLayers,
        bool affectDiffuse,
        bool affectSpecular,
        int shadowIndex = -1,
        NumericsVector3 shadowTintLinear = default,
        float shadowDimmer = 0f,
        float penumbraTint = 0f,
        int shadowMaskChannel = -1)
    {
        dest[..DirectionalLightDataStride].Clear();
        ComputeLightBasis(forwardLH, out var forward, out var right, out var up);

        // Exact HDRP 14 DirectionalLightData layout (236 bytes, PackingRules.Exact):
        //   0: positionRWS (12), 12: lightLayers (4), 16: lightDimmer (4), 20: volumetricLightDimmer (4),
        //  24: forward (12), 36: cookieMode (4), 40: cookieScaleOffset (16), 56: right (12), 68: shadowIndex (4),
        //  72: up (12), 84: contactShadowIndex (4), 88: color (12), 100: contactShadowMask (4),
        // 104: shadowTint (12), 116: shadowDimmer (4), 120: volumetricShadowDimmer (4), 124: nonLightMappedOnly (4),
        // 128: minRoughness (4), 132: screenSpaceShadowIndex (4), 136: shadowMaskSelector (16),
        // 152: diffuseDimmer (4), 156: specularDimmer (4), 160: penumbraTint (4), 164: isRayTracedContactShadow (4),
        // 168: distanceFromCamera (4).
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], lightLayers);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..], 1f);
        MemoryMarshal.Write(dest[24..], in forward);
        MemoryMarshal.Write(dest[56..], in right);
        BinaryPrimitives.WriteInt32LittleEndian(dest[68..], shadowIndex);
        MemoryMarshal.Write(dest[72..], in up);
        BinaryPrimitives.WriteInt32LittleEndian(dest[84..], -1);
        MemoryMarshal.Write(dest[88..], in linearColorIntensity);
        MemoryMarshal.Write(dest[104..], in shadowTintLinear);
        BinaryPrimitives.WriteSingleLittleEndian(dest[116..], shadowDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[128..], 0.002f);
        BinaryPrimitives.WriteInt32LittleEndian(dest[132..], InvalidScreenSpaceShadowIndex);
        WriteShadowMaskSelector(dest[136..], shadowMaskChannel);
        BinaryPrimitives.WriteSingleLittleEndian(dest[152..], affectDiffuse ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[156..], affectSpecular ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[160..], penumbraTint);
        BinaryPrimitives.WriteSingleLittleEndian(dest[168..], -1f);
    }

    internal static void WritePunctualLightData(
        Span<byte> dest,
        int lightType,
        NumericsVector3 positionRWS,
        NumericsVector3 forwardLH,
        NumericsVector3 linearColorIntensity,
        float range,
        uint lightLayers = 255u,
        float angleScale = 0f,
        float angleOffset = 1f,
        float rangeAttenuationScale = 0f,
        float rangeAttenuationBias = 1f,
        float radiusSq = 0f,
        bool affectDiffuse = true,
        bool affectSpecular = true,
        int shadowIndex = -1,
        NumericsVector3 shadowTintLinear = default,
        float shadowDimmer = 0f,
        float penumbraTint = 0f,
        int shadowMaskChannel = -1,
        float lightDimmer = 1f)
    {
        dest[..PunctualLightDataStride].Clear();
        ComputeLightBasis(forwardLH, out var forward, out var right, out var up);
        float effectiveScale = rangeAttenuationScale > 0f
            ? rangeAttenuationScale
            : (range > 1e-6f ? MathF.Sqrt(MathF.Max(0f, rangeAttenuationBias)) / (range * range) : 0f);

        // Exact HDRP 14 LightData layout (224 bytes, PackingRules.Exact):
        //   0: positionRWS (12), 12: lightLayers (4), 16: lightDimmer (4), 20: volumetricLightDimmer (4),
        //  24: angleScale (4), 28: angleOffset (4), 32: forward (12), 44: iesIndex (4), 48: lightType (4),
        //  52: right (12), 64: penumbraTint (4), 68: range (4), 72: cookieMode (4), 76: shadowIndex (4),
        //  80: up (12), 92: rangeAttenuationScale (4), 96: color (12), 108: rangeAttenuationBias (4),
        // 112: cookieScaleOffset (16), 128: shadowTint (12), 140: shadowDimmer (4),
        // 144: volumetricShadowDimmer (4), 148: nonLightMappedOnly (4), 152: minRoughness (4),
        // 156: contactShadowMask (4), 160: shadowMaskSelector (16), 176: size (8; x = radiusSq),
        // 196: diffuseDimmer (4), 200: specularDimmer (4).
        MemoryMarshal.Write(dest[0..], in positionRWS);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], lightLayers);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..], lightDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[24..], angleScale);
        BinaryPrimitives.WriteSingleLittleEndian(dest[28..], angleOffset);
        MemoryMarshal.Write(dest[32..], in forward);
        BinaryPrimitives.WriteInt32LittleEndian(dest[48..], lightType);
        MemoryMarshal.Write(dest[52..], in right);
        BinaryPrimitives.WriteSingleLittleEndian(dest[64..], penumbraTint);
        BinaryPrimitives.WriteSingleLittleEndian(dest[68..], range);
        BinaryPrimitives.WriteInt32LittleEndian(dest[76..], shadowIndex);
        MemoryMarshal.Write(dest[80..], in up);
        BinaryPrimitives.WriteSingleLittleEndian(dest[92..], effectiveScale);
        MemoryMarshal.Write(dest[96..], in linearColorIntensity);
        BinaryPrimitives.WriteSingleLittleEndian(dest[108..], rangeAttenuationBias);
        MemoryMarshal.Write(dest[128..], in shadowTintLinear);
        BinaryPrimitives.WriteSingleLittleEndian(dest[140..], shadowDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[152..], 0.002f);
        WriteShadowMaskSelector(dest[160..], shadowMaskChannel);
        BinaryPrimitives.WriteSingleLittleEndian(dest[176..], radiusSq);
        BinaryPrimitives.WriteSingleLittleEndian(dest[196..], affectDiffuse ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[200..], affectSpecular ? 1f : 0f);
    }

    internal static void WriteDirectionalShadowData(
        Span<byte> dest,
        ReadOnlySpan<NumericsVector4> sphereCascades,
        NumericsVector3 cascadeDirection,
        int cascadeCount,
        NumericsVector4 cascadeBorders)
    {
        dest[..DirectionalShadowDataStride].Clear();

        // Exact HDRP 14 HDDirectionalShadowData layout (96 bytes):
        //   0..63: sphereCascades[4] (centerRWS.xyz, radiusSq)
        //  64..75: cascadeDirection (light forward)
        //  76..79: cascadeCount (stored as float, ftoi'd in shader)
        //  80..95: cascadeBorders (cascadeShadowBorder0..3)
        int count = Math.Min(4, sphereCascades.Length);
        for (int i = 0; i < count; i++)
        {
            var sphere = sphereCascades[i];
            MemoryMarshal.Write(dest[(i * 16)..], in sphere);
        }
        MemoryMarshal.Write(dest[64..], in cascadeDirection);
        BinaryPrimitives.WriteSingleLittleEndian(dest[76..], Math.Clamp(cascadeCount, 0, 4));
        MemoryMarshal.Write(dest[80..], in cascadeBorders);
    }

    internal static void WriteHdShadowData(
        Span<byte> dest,
        NumericsVector3 rotRow0,
        NumericsVector3 rotRow1,
        NumericsVector3 rotRow2,
        NumericsVector3 pos,
        NumericsVector4 proj,
        NumericsVector2 atlasOffset,
        float worldTexelSize,
        float normalBias,
        NumericsVector2 shadowMapSize,
        NumericsVector3 cacheTranslationDelta = default,
        float isInCachedAtlas = 0f,
        NumericsVector4 zBufferParam = default,
        Matrix shadowToWorld = default)
    {
        dest[..HdShadowDataStride].Clear();

        // Exact HDRP 14 HDShadowData layout (208 bytes):
        //    0..35: row-major float3x3 rot (row0 @0, row1 @12, row2 @24)
        //   36..47: float3 pos (ortho: view translation; perspective: camera-relative light world pos)
        //   48..63: float4 proj (P00, P11, P22, P23; proj.y opposite D3D11 RT M22 sign)
        //   64..71: float2 atlasOffset (normalized UV tile origin)
        //   72..75: float worldTexelSize
        //   76..79: float normalBias
        //   80..95: float4 zBufferParam
        //  96..103: float2 shadowMapSize (tile size in texels)
        // 128..139: float3 cacheTranslationDelta
        // 140..143: float isInCachedAtlas (0 = _ShadowmapAtlas, >0 = _CachedShadowmapAtlas)
        // 144..207: float4x4 shadowToWorld
        MemoryMarshal.Write(dest[0..], in rotRow0);
        MemoryMarshal.Write(dest[12..], in rotRow1);
        MemoryMarshal.Write(dest[24..], in rotRow2);
        MemoryMarshal.Write(dest[36..], in pos);
        MemoryMarshal.Write(dest[48..], in proj);
        MemoryMarshal.Write(dest[64..], in atlasOffset);
        BinaryPrimitives.WriteSingleLittleEndian(dest[72..], worldTexelSize);
        BinaryPrimitives.WriteSingleLittleEndian(dest[76..], normalBias);
        MemoryMarshal.Write(dest[80..], in zBufferParam);
        MemoryMarshal.Write(dest[96..], in shadowMapSize);
        MemoryMarshal.Write(dest[128..], in cacheTranslationDelta);
        BinaryPrimitives.WriteSingleLittleEndian(dest[140..], isInCachedAtlas);
        MemoryMarshal.Write(dest[144..], in shadowToWorld);
    }

    private static void ComputeLightBasis(NumericsVector3 forwardLH, out NumericsVector3 forward, out NumericsVector3 right, out NumericsVector3 up)
    {
        float lenSq = forwardLH.LengthSquared();
        forward = lenSq > 1e-12f ? forwardLH / MathF.Sqrt(lenSq) : new NumericsVector3(0f, -1f, 0f);
        var refUp = MathF.Abs(forward.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitZ;
        right = NumericsVector3.Normalize(NumericsVector3.Cross(refUp, forward));
        up = NumericsVector3.Normalize(NumericsVector3.Cross(forward, right));
    }

    private static void WriteShadowMaskSelector(Span<byte> dest, int shadowMaskChannel)
    {
        if ((uint)shadowMaskChannel < 4u)
        {
            BinaryPrimitives.WriteSingleLittleEndian(dest[(shadowMaskChannel * 4)..], 1f);
        }
        else
        {
            BinaryPrimitives.WriteSingleLittleEndian(dest, -1f);
        }
    }

    public IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights, int renderSize)
    {
        var buffers = new Dictionary<string, ShaderPreviewStructuredBufferData>(EmptyForwardStructuredBuffers, StringComparer.Ordinal);
        int count = Math.Max(1, lights.Count);
        var dirBytes = new byte[count * DirectionalLightDataStride];
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            WriteDirectionalLightData(
                dirBytes.AsSpan(i * DirectionalLightDataStride, DirectionalLightDataStride),
                forwardLH: -l.Direction,
                linearColorIntensity: l.Color,
                lightLayers: 255u,
                affectDiffuse: true,
                affectSpecular: true);
        }
        buffers["_DirectionalLightDatas"] = new(DirectionalLightDataStride, dirBytes);
        return new ReadOnlyDictionary<string, ShaderPreviewStructuredBufferData>(buffers);
    }

    public bool TryResolveMatrix(string name, int arraySize, int element, in PipelineUniformContext ctx, out Matrix value)
    {
        value = default;
        if (arraySize != 1)
        {
            if (name == "_PlanarCaptureVP" && arraySize == 16 && (uint)element < 16u)
            {
                value = Matrix.Identity;
                return true;
            }
            return false;
        }
        // HDRP's vertex shader subtracts the absolute camera position from unity_ObjectToWorld itself.
        var view = HdrpDeferredLighting.RelativeView(ctx.View);
        switch (name)
        {
            case "_ViewMatrix":
            case "_CameraViewMatrix": value = view; return true;
            case "_InvViewMatrix": return Matrix.Invert(view, out value);
            case "_ProjMatrix": value = ctx.Projection; return true;
            case "_InvProjMatrix": return Matrix.Invert(ctx.Projection, out value);
            case "_ViewProjMatrix":
            case "_CameraViewProjMatrix":
            case "_NonJitteredViewProjMatrix":
            case "_PrevViewProjMatrix": value = view * ctx.Projection; return true;
            case "_InvViewProjMatrix":
            case "_PrevInvViewProjMatrix": return Matrix.Invert(view * ctx.Projection, out value);
            case "unity_MatrixPreviousM":
            case "unity_MatrixPreviousMI":
            case NormalToWorldUniform: value = Matrix.Identity; return true;
            default: return false;
        }
    }

    public bool TryResolveVector(string name, int arraySize, int element, in PipelineUniformContext ctx, out NumericsVector4 value)
    {
        value = default;
        if (arraySize != 1)
        {
            if (name is "_FrustumPlanes" or "_ShadowFrustumPlanes" && arraySize == 6 && (uint)element < 6u)
            {
                var vp = HdrpDeferredLighting.RelativeView(ctx.View) * ctx.Projection;
                value = ExtractFrustumPlane(in vp, element, ctx.Projection.M33 >= 0f && ctx.Projection.M43 > 0f);
                return true;
            }
            if ((name == "_PlanarScaleOffset" && arraySize == 16 && (uint)element < 16u) ||
                (name == "_CubeScaleOffset" && arraySize == 128 && (uint)element < 128u) ||
                (name is "_ShapeParamsAndMaxScatterDists" or "_TransmissionTintsAndFresnel0"
                    or "_WorldScalesAndFilterRadiiAndThicknessRemaps" or "_DiffusionProfileHashTable"
                    && arraySize == 16 && (uint)element < 16u))
            {
                return true;
            }
            return false;
        }
        switch (name)
        {
            // A standalone material is on the default layer. Scene draws overwrite this with their renderer mask.
            case "unity_RenderingLayer": value = new(BitConverter.UInt32BitsToSingle(1), 0, 0, 0); return true;
            case DecalLayerMaskFromDecalUniform: value = new(AllDecalLayersMaskFloat, 0, 0, 0); return true;
            case "unity_LODFade": value = NumericsVector4.One; return true;
            case "_ShadowBias": return true;
            case "_LightDirection": value = new(ctx.Draw.Light.Direction, 0); return true;
            case "_ProjectionParams": value = new(-1f, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, 1f / ShaderPreviewCamera.Far); return true;
            case "_ProbeExposureScale": value = NumericsVector4.One; return true;
            case "unity_LightmapST":
            case "unity_DynamicLightmapST":
            case "unity_Lightmap_HDR":
            case "_ScreenCoordScaleBias":
            case "_CookieAtlasData":
            case "_ReflectionAtlasCubeData":
            case "_ReflectionAtlasPlanarData": value = new(1, 1, 0, 0); return true;
            case "unity_MotionVectorsParams": return true;
            case "_WorldSpaceCameraPos_Internal": value = new(ctx.Eye, 1); return true;
            case "_ViewForward": value = HdrpDeferredLighting.ViewForward(ctx.View, ctx.Projection); return true;
            case "unity_OrthoParams": value = PipelineUniformContext.OrthographicParameters(ctx.Projection); return true;
            case "_ScreenSize":
            case "_PostProcessScreenSize":
            case "_CoarseStencilBufferSize": value = new(ctx.Width, ctx.Height, 1f / ctx.Width, 1f / ctx.Height); return true;
            case "_RTHandleScale":
            case "_RTHandleScaleHistory":
            case "_RTHandlePostProcessScale":
            case "_RTHandlePostProcessScaleHistory":
            case "_DynamicResolutionFullscreenScale":
            case "_ScreenSizeOverride":
            case "_ColorPyramidUvScaleAndLimitPrevFrame":
            case "_GlobalMipBiasPow2":
            case "_DeExposureMultiplier":
            case "_OffScreenDownsampleFactor":
            case "_GlobalTessellationFactorMultiplier":
            case "_IndirectDiffuseLightingMultiplier":
            case "_ReflectionLightingMultiplier":
            case "_DirectionalTransmissionMultiplier":
            case "_SpecularOcclusionBlend":
            case "_VBufferViewportSize":
            case "_VBufferLightingViewportScale":
            case "_VBufferLightingViewportLimit":
            case "_VBufferSliceCount":
            case "_VBufferRcpSliceCount":
            case "_VBufferRcpInstancedViewCount":
            case "_VBufferLastSliceDist":
            case "_ShadowAtlasSize":
            case "_CascadeShadowAtlasSize":
            case "_AreaShadowAtlasSize":
            case "_CachedShadowAtlasSize":
            case "_CachedAreaShadowAtlasSize":
            case "_CookieAtlasSize":
            case "g_fClustScale":
            case "_XRViewCount":
            case "_HorizonTint":
            case "_ZenithTint":
            case "_IntensityMultiplier":
            case "_ColorSaturation":
            case "_AlphaSaturation":
            case "_AlphaMultiplier": value = NumericsVector4.One; return true;
            case "_DecalAtlasResolution": value = new(1, 1, 0, 0); return true;
            case "_TimeParameters":
            case "_LastTimeParameters": value = new(ctx.Time, MathF.Sin(ctx.Time), MathF.Cos(ctx.Time), 0); return true;
            case "_IndirectDiffuseLightingLayers":
            case "_ReflectionLightingLayers":
            case "_DirectionalLightLayerMask": value = new(255, 0, 0, 0); return true;
            case "_DirectionalLightCount": value = new(ctx.Scene.Lights.Count, 0, 0, 0); return true;
            case "_DirectionalShadowIndex": value = new(-1, 0, 0, 0); return true;
            case "_EnableLightLayers": value = ctx.Scene.HdrpSettings is { LightLayers: true } ? new(1, 0, 0, 0) : default; return true;
            case "_NumTileFtplX": value = new((ctx.Width + 15) / 16, 0, 0, 0); return true;
            case "_NumTileFtplY": value = new((ctx.Height + 15) / 16, 0, 0, 0); return true;
            case "_NumTileClusteredX": value = new((ctx.Width + 31) / 32, 0, 0, 0); return true;
            case "_NumTileClusteredY": value = new((ctx.Height + 31) / 32, 0, 0, 0); return true;
            case "g_fClustBase": value = new(2f, 0, 0, 0); return true;
            case "g_fNearPlane": value = new(0.1f, 0, 0, 0); return true;
            case "g_fFarPlane": value = new(1000f, 0, 0, 0); return true;
            case "g_iLog2NumClusters": value = new(5, 0, 0, 0); return true;
            case "_PlanetaryRadius": value = new(6378100f, 0, 0, 0); return true;
            case "_RcpPlanetaryRadius": value = new(1f / 6378100f, 0, 0, 0); return true;
            case "_AtmosphericDepth": value = new(100000f, 0, 0, 0); return true;
            case "_RcpAtmosphericDepth": value = new(1f / 100000f, 0, 0, 0); return true;
            case "_AtmosphericRadius": value = new(6478100f, 0, 0, 0); return true;
            case "_AerosolAnisotropy": value = new(0.8f, 0, 0, 0); return true;
            case "_AirDensityFalloff": value = new(1f / 8000f, 0, 0, 0); return true;
            case "_AirScaleHeight": value = new(8000f, 0, 0, 0); return true;
            case "_AerosolDensityFalloff": value = new(1f / 1200f, 0, 0, 0); return true;
            case "_AerosolScaleHeight": value = new(1200f, 0, 0, 0); return true;
            case "_PlanetCenterPosition": value = new(0, -6378100f, 0, 0); return true;
            case "_EnableRecursiveRayTracing":
            case "_IndirectDiffuseMode":
            case "_GlobalMipBias":
            case "_OffScreenRendering":
            case "_ReflectionsMode":
            case "_ReplaceDiffuseForIndirect":
            case "_EnableDecals":
            case "_EnableDecalLayers":
            case "_DecalCount":
            case "_FogEnabled":
            case "_PBRFogEnabled":
            case "_EnableVolumetricFog":
            case "_MaxFogDistance":
            case "_FogColor":
            case "_FogColorMode":
            case "_MipFogParameters":
            case "_HeightFogBaseScattering":
            case "_HeightFogBaseExtinction":
            case "_HeightFogBaseHeight":
            case "_GlobalFogAnisotropy":
            case "_VolumetricFilteringEnabled":
            case "_HeightFogExponents":
            case "_FogDirectionalOnly":
            case "_FogGIDimmer":
            case "_VBufferDistanceEncodingParams":
            case "_VBufferDistanceDecodingParams":
            case "_PunctualLightCount":
            case "_AreaLightCount":
            case "_EnvLightCount":
            case "_EnvLightSkyEnabled":
            case "_CascadeShadowCount":
            case "_EnableSkyReflection":
            case "_EnableSSRefraction":
            case "_SSRefractionInvScreenWeightDistance":
            case "_ColorPyramidLodCount":
            case "_ContactShadowOpacity":
            case "_AmbientOcclusionParam":
            case "_MicroShadowOpacity":
            case "_EnableProbeVolumes":
            case "_ProbeVolumeCount":
            case "_SlopeScaleDepthBias":
            case "g_isLogBaseBufferEnabled":
            case "_EnvSliceSize":
            case "_EnableSubsurfaceScattering":
            case "_TexturingModeFlags":
            case "_TransmissionFlags":
            case "_DiffusionProfileCount":
            case "_FrameCount":
            case "_EnableRayTracedReflections":
            case "_RaytracingFrameIndex":
            case "_TransparentCameraOnlyMotionVectors":
            case "_TaaFrameInfo":
            case "_TaaJitterStrength":
            case "_PrevCamPosRWS_Internal":
            case "_AerosolPhasePartConstant":
            case "_AirSeaLevelExtinction":
            case "_AirSeaLevelScattering":
            case "_AerosolSeaLevelScattering":
            case "_GroundAlbedo":
            case "_AerosolSeaLevelExtinction":
            case "_HorizonZenithShiftPower":
            case "_HorizonZenithShiftScale": return true;
            default: return false;
        }
    }

    private static NumericsVector4 ExtractFrustumPlane(in Matrix vp, int index, bool reversedZ)
    {
        var col0 = new NumericsVector4(vp.M11, vp.M21, vp.M31, vp.M41);
        var col1 = new NumericsVector4(vp.M12, vp.M22, vp.M32, vp.M42);
        var col2 = new NumericsVector4(vp.M13, vp.M23, vp.M33, vp.M43);
        var col3 = new NumericsVector4(vp.M14, vp.M24, vp.M34, vp.M44);

        var plane = index switch
        {
            0 => col3 + col0,                    // Left
            1 => col3 - col0,                    // Right
            2 => col3 + col1,                    // Bottom
            3 => col3 - col1,                    // Top
            4 => reversedZ ? col3 - col2 : col2, // Near
            5 => reversedZ ? col2 : col3 - col2, // Far
            _ => default
        };
        float len = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return len > 1e-8f ? plane / len : default;
    }

    public IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader, IReadOnlyList<ShaderPreviewOperation> operations, IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values, Dictionary<string, ShaderPreviewTexture> textures, int renderSize) =>
        HdrpDeferredLighting.AddResolve(operations, lights[0], renderSize);
}
