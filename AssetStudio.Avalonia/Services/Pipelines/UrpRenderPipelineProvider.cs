using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

/// <summary>
/// Modular Universal Render Pipeline (URP 7-17 / Unity 6 + Shader Graph) runtime emulator.
/// Provides SRP Batcher uniforms (<c>UnityPerMaterial</c>, <c>UnityPerDraw</c>, <c>UnityPerCamera</c>/<c>UnityPerFrame</c>),
/// URP main/additional lights + Forward+ cluster tables (<c>urp_ZBinBuffer</c>, <c>urp_TileBuffer</c>, <c>_FPParams0..2</c>),
/// URP global textures (<c>_ScreenSpaceOcclusionTexture</c> white 1.0, opaque/depth/normals/shadows),
/// and deferred <c>UniversalGBuffer</c> MRT capture + resolve fallback.
/// </summary>
internal sealed class UrpRenderPipelineProvider : IRenderPipelineProvider
{
    private const int AdditionalLightStructBytes = 80; // 5 * float4: position, color, attenuation, spotDir, occlusionProbeChannels
    private const int ForwardPlusZBinEntries = 1024;   // 1024 * uint4 (16 bytes each)
    private const int ForwardPlusTileEntries = 256;    // 256 * uint4 (16 bytes each)
    // In URP UnityPerDraw, unity_RenderingLayer is float4 read via asuint(unity_RenderingLayer.x), while
    // _MainLightLayerMask is uint. 0x3FFFFFFFu as IEEE-754 float (~1.99999988f) has all lower 30 bits set
    // AND truncates to 1u if declared uint; 4294967296f packs to 0xFFFFFFFFu for uint and 0x4F800000 for float.
    internal static readonly float AllRenderingLayerBitsFloat = BitConverter.UInt32BitsToSingle(0x3FFFFFFFu);
    internal const float AllLightLayerMaskFloat = 4294967296f;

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
        "FullScreenDebug",
        "UniversalDecalGBufferMesh",
        "UniversalDecalGBufferProjector",
        "UniversalDecalScreenSpaceMesh",
        "UniversalDecalScreenSpaceProjector",
        "UniversalDecalDBufferMesh",
        "UniversalDecalDBufferProjector"
    };

    private static readonly Lazy<(byte[] Vertex, byte[] Pixel)> DeferredResolveBytecode = new(BuildDeferredResolveDxbc);

    internal static UrpRenderPipelineProvider Instance { get; } = new();

    private UrpRenderPipelineProvider() { }

    public RenderPipelineKind Kind => RenderPipelineKind.Urp;
    public string DisplayName => "URP";
    public int Priority => 200;
    public bool AllowRelaxedKeywordMatching => true;
    public bool AllowSoftUniformFallbacks => true;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        RenderPipelineDetector.Detect(subShader, reader.Name) == RenderPipelineKind.Urp;

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter) =>
        reader.SubShaders.FirstOrDefault(sub =>
            CanHandle(reader, sub) &&
            sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasDirect3D11));

    public bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount)
    {
        if (pass.Type != PassType.Normal || !pass.HasDirect3D11)
        {
            return false;
        }
        if (AuxiliaryPassModes.Contains(pass.LightMode))
        {
            return false;
        }

        bool hasForward = allPasses.Any(p => p.Type == PassType.Normal && p.HasDirect3D11 && IsForwardPass(p.LightMode));
        if (hasForward)
        {
            // Prefer UniversalForward / UniversalForwardOnly / LightweightForward; also keep SRPDefaultUnlit
            // when paired as an outline or secondary pass, while skipping UniversalGBuffer to avoid double-drawing.
            return IsForwardPass(pass.LightMode) || IsMode(pass, "SRPDefaultUnlit");
        }

        bool hasSrpUnlit = allPasses.Any(p => p.Type == PassType.Normal && p.HasDirect3D11 && IsMode(p, "SRPDefaultUnlit"));
        if (hasSrpUnlit)
        {
            return IsMode(pass, "SRPDefaultUnlit");
        }

        bool hasGBuffer = allPasses.Any(p => p.Type == PassType.Normal && p.HasDirect3D11 && IsMode(p, "UniversalGBuffer"));
        if (hasGBuffer)
        {
            return IsMode(pass, "UniversalGBuffer");
        }

        bool hasUniversal2D = allPasses.Any(p => p.Type == PassType.Normal && p.HasDirect3D11 && IsMode(p, "Universal2D"));
        if (hasUniversal2D)
        {
            return IsMode(pass, "Universal2D");
        }

        return IsMode(pass, "Always") && !IsShadowOnly(reader, pass);
    }

    public void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values)
    {
        // URP Lit/Unlit/Shader Graph common base defaults when properties are omitted.
        values.TryAdd("_BaseColor", NumericsVector4.One);
        values.TryAdd("_Color", NumericsVector4.One);
        values.TryAdd("_Cutoff", new NumericsVector4(0.5f, 0, 0, 0));
        values.TryAdd("_Smoothness", new NumericsVector4(0.5f, 0, 0, 0));
        values.TryAdd("_Metallic", NumericsVector4.Zero);
        values.TryAdd("_BumpScale", new NumericsVector4(1f, 0, 0, 0));
        values.TryAdd("_OcclusionStrength", new NumericsVector4(1f, 0, 0, 0));
        values.TryAdd("_EmissionColor", NumericsVector4.Zero);
        values.TryAdd("_BlitScaleBias", new NumericsVector4(1, 1, 0, 0));
        values.TryAdd("_BlitMipLevel", NumericsVector4.Zero);
    }

    public void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots)
    {
        // Strip runtime/scene-incompatible keywords (instancing, lightmaps, APV, shadows, Forward+ clusters,
        // light layers, DBuffer, debug modes) so URP never actively requests broken preview variants.
        enabledKeywords.ExceptWith(ShaderPreviewService.UnsupportedUniversalKeywordSet);
        enabledKeywords.Remove("LIGHTMAP_ON");
        enabledKeywords.Remove("DYNAMICLIGHTMAP_ON");
        enabledKeywords.Remove("DIRLIGHTMAP_COMBINED");

        enabledKeywords.Add("_MAIN_LIGHT_SHADOWS_OFF");
        enabledKeywords.Add("SHADOWS_OFF");
        enabledKeywords.Add("LIGHTMAP_OFF");

        // When a serialized Material is present, its m_ValidKeywords is Unity's authoritative feature set.
        // Only infer surface keywords from default shader properties when previewing a bare Shader without a Material.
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
        if (values.TryGetValue("_WorkflowMode", out var workflow) && workflow.X < 0.5f)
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
        if (HasBoundTexture(textureSlots, "_MetallicGlossMap") || HasBoundTexture(textureSlots, "_SpecGlossMap"))
        {
            enabledKeywords.Add("_METALLICSPECGLOSSMAP");
        }
        if (HasBoundTexture(textureSlots, "_EmissionMap") ||
            (values.TryGetValue("_EmissionColor", out var emission) &&
             (emission.X > 0.0001f || emission.Y > 0.0001f || emission.Z > 0.0001f)))
        {
            enabledKeywords.Add("_EMISSION");
        }
    }

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube &&
            name is "unity_SpecCube0" or "unity_SpecCube1" or "_GlossyEnvironmentCubeMap")
        {
            return SoftUniformDefaults.CreateReflectionProbe(ambientLinear);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture3D && name == "unity_ProbeVolumeSH")
        {
            return SoftUniformDefaults.CreateProbeVolume(ambientLinear);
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
                "unity_ShadowMask" or "unity_Lightmap" or "unity_LightmapInd" or "unity_DynamicLightmap" or "unity_DynamicDirectionality" =>
                    SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_CameraOpaqueTexture" => SoftUniformDefaults.CreateSolid2D([115, 122, 132, 255]),
                "_CameraDepthTexture" or "_DepthTex" => SoftUniformDefaults.CreateDepthTexture(reversedZ ? 0f : 1f),
                "_CameraNormalsTexture" => SoftUniformDefaults.CreateSolid2D([128, 255, 128, 255]),
                "_MainLightShadowmapTexture" or "_AdditionalLightsShadowmapTexture" => SoftUniformDefaults.CreateShadowTexture(),
                "_BlitTexture" => SoftUniformDefaults.CreateSolid2D([140, 148, 160, 255]),
                "_MainLightCookieTexture" or "_AdditionalLightsCookieAtlasTexture" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_DBufferTexture0" => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
                "_DBufferTexture1" => SoftUniformDefaults.CreateSolid2D([128, 128, 255, 255]),
                "_DBufferTexture2" => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
                "_BaseMap" or "_MainTex" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_BumpMap" => SoftUniformDefaults.CreateSolid2D([128, 128, 255, 128]),
                "_OcclusionMap" => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
                "_EmissionMap" => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
                "_MetallicGlossMap" or "_SpecGlossMap" => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 128]),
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

        // _AdditionalLightsBuffer: stride 80 bytes (5 * float4 per light).
        int extraLights = Math.Max(0, lights.Count - 1);
        int bufferLightCount = Math.Max(1, extraLights);
        var lightBytes = new byte[bufferLightCount * AdditionalLightStructBytes];
        var lightFloats = MemoryMarshal.Cast<byte, float>(lightBytes.AsSpan());
        for (int i = 0; i < extraLights; i++)
        {
            var extra = lights[i + 1];
            int baseFloat = i * 20;
            // position (directional: dir, w=0)
            lightFloats[baseFloat + 0] = extra.Direction.X;
            lightFloats[baseFloat + 1] = extra.Direction.Y;
            lightFloats[baseFloat + 2] = extra.Direction.Z;
            lightFloats[baseFloat + 3] = 0f;
            // color
            lightFloats[baseFloat + 4] = extra.Color.X;
            lightFloats[baseFloat + 5] = extra.Color.Y;
            lightFloats[baseFloat + 6] = extra.Color.Z;
            lightFloats[baseFloat + 7] = 1f;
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
            lightFloats[baseFloat + 16] = 1f;
            lightFloats[baseFloat + 17] = 1f;
            lightFloats[baseFloat + 18] = 1f;
            lightFloats[baseFloat + 19] = 1f;
        }
        if (extraLights == 0)
        {
            // Entry 0: valid zero-intensity light with neutral attenuation/occlusion.
            lightFloats[9] = 1f;
            lightFloats[11] = 1f;
            lightFloats[14] = 1f;
            lightFloats[16] = 1f;
            lightFloats[17] = 1f;
            lightFloats[18] = 1f;
            lightFloats[19] = 1f;
        }
        buffers["_AdditionalLightsBuffer"] = new ShaderPreviewStructuredBufferData(AdditionalLightStructBytes, lightBytes);

        // Forward+ cluster tables: zeroed Z-bins (min=0, max=0) and zeroed tile masks cleanly terminate light loops.
        buffers["urp_ZBinBuffer"] = new ShaderPreviewStructuredBufferData(16, new byte[ForwardPlusZBinEntries * 16]);
        buffers["urp_TileBuffer"] = new ShaderPreviewStructuredBufferData(16, new byte[ForwardPlusTileEntries * 16]);

        return buffers;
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
                // Zero shadow projection yields shadowCoord.z == 0 (BEYOND_SHADOW_FAR under reversed-Z -> unshadowed 1.0).
                value = default;
                return true;
            }
            if (name == "_AdditionalLightsWorldToLight")
            {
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
            case "unity_MatrixPreviousM":
            case "unity_MatrixPreviousMI":
            case "_MainLightWorldToLight":
            case "_MainLightCookieMatrix":
                value = NumericsMatrix4x4.Identity;
                return true;
            case "unity_MatrixV":
            case "glstate_matrix_modelview0":
            case "unity_WorldToCamera":
            case "_ViewMatrix":
                value = ctx.View;
                return true;
            case "unity_MatrixInvV":
            case "unity_CameraToWorld":
            case "_InvViewMatrix":
                value = PipelineUniformContext.SafeInverse(ctx.View);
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
            case "unity_MatrixVP":
            case "glstate_matrix_mvp":
            case "unity_MatrixMVP":
            case "_ViewProjMatrix":
            case "_NonJitteredViewProjMatrix":
            case "_PrevViewProjMatrix":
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
                        ? new NumericsVector4(ctx.Scene.Lights[element + 1].Color, 1)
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
                    value = NumericsVector4.One;
                    return true;
                case "_AdditionalLightsLayerMasks":
                    value = new NumericsVector4(AllLightLayerMaskFloat, 0, 0, 0);
                    return true;
                case "_AdditionalLightsShadowParams":
                case "_AdditionalLightsShadowOffset0":
                case "_AdditionalLightsShadowOffset1":
                case "_AdditionalLightsShadowFadeParams":
                case "_AdditionalLightsShadowmapSize":
                    value = NumericsVector4.Zero;
                    return true;
                case "urp_ZBins":
                case "urp_Tiles":
                case "unity_CameraWorldClipPlanes":
                case "_CascadeShadowSplitSpheres0":
                case "_CascadeShadowSplitSpheres1":
                case "_CascadeShadowSplitSpheres2":
                case "_CascadeShadowSplitSpheres3":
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
                default:
                    value = default;
                    return false;
            }
        }

        var mainLight = ctx.Draw.Light;
        int additionalCount = Math.Max(0, ctx.Scene.Lights.Count - 1);
        float size = ctx.Size;
        float height = ctx.Draw.Output?.Height ?? ctx.Size;

        switch (name)
        {
            // URP Main Light
            case "_MainLightPosition":
                value = new NumericsVector4(mainLight.Direction, 0);
                return true;
            case "_MainLightColor":
                value = new NumericsVector4(mainLight.Color, 1);
                return true;
            case "_MainLightOcclusionProbes":
            case "_MainLightOcclusionProbesChannel":
                value = NumericsVector4.One;
                return true;
            case "_MainLightLayerMask":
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
                value = NumericsVector4.Zero;
                return true;

            // URP Additional Lights & Forward+ / Cluster Light Loop
            case "_AdditionalLightsCount":
                value = new NumericsVector4(additionalCount, 0, 0, 0);
                return true;
            case "_FPParams0":
            case "_FPParams1":
            case "_FPParams2":
                // CRITICAL: URP unpacks tile/word/light/probe counts from _FPParams0..2 via asuint()!
                // Passing 1.0f here yields asuint(1.0f) = 0x3F800000 (~1 billion iterations). Zero cleanly terminates loops.
                value = NumericsVector4.Zero;
                return true;

            // SRP Batcher: UnityPerDraw
            case "unity_LODFade":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "unity_WorldTransformParams":
                value = new NumericsVector4(0, 0, 0, 1);
                return true;
            case "unity_RenderingLayer":
                value = new NumericsVector4(AllRenderingLayerBitsFloat, AllRenderingLayerBitsFloat, AllRenderingLayerBitsFloat, AllRenderingLayerBitsFloat);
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
                value = new NumericsVector4(0, 0, 0, ctx.Scene.AmbientLinear.X);
                return true;
            case "unity_SHAg":
                value = new NumericsVector4(0, 0, 0, ctx.Scene.AmbientLinear.Y);
                return true;
            case "unity_SHAb":
                value = new NumericsVector4(0, 0, 0, ctx.Scene.AmbientLinear.Z);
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

            // UnityPerCamera / UnityPerFrame / UnityPerView
            case "_WorldSpaceCameraPos":
                value = new NumericsVector4(ctx.Eye, 1);
                return true;
            case "_ScaledScreenParams":
            case "_ScreenParams":
                value = new NumericsVector4(size, height, 1f + 1f / size, 1f + 1f / height);
                return true;
            case "_ScreenSize":
                value = new NumericsVector4(size, height, 1f / size, 1f / height);
                return true;
            case "_TimeParameters":
            case "_LastTimeParameters":
                value = new NumericsVector4(ctx.Time, MathF.Sin(ctx.Time), MathF.Cos(ctx.Time), 0);
                return true;
            case "unity_OrthoParams":
                value = NumericsVector4.Zero;
                return true;
            case "unity_FogParams":
                value = NumericsVector4.Zero;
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
                value = new NumericsVector4(ctx.Scene.AmbientLinear, 1);
                return true;
            case "_RTHandleScale":
                value = NumericsVector4.One;
                return true;
            case "_BlitScaleBias":
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            case "_BlitMipLevel":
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
        // When a URP shader ONLY has a UniversalGBuffer pass (deferred-only), bind explicit MRT GBuffer targets
        // RT0..RT3 and append a clean fullscreen deferred resolve pass so the preview displays shaded color!
        var draws = operations.OfType<ShaderPreviewDraw>().ToArray();
        if (draws.Length == 0 || !draws.All(d => IsMode(d.Pass.LightMode, "UniversalGBuffer")))
        {
            return operations;
        }

        var gbuffer0 = new ShaderPreviewRenderTarget("_GBuffer0", renderSize) { Format = PreviewTextureFormat.Rgba8Unorm, ClearColor = new(0.18f, 0.18f, 0.18f, 0f) };
        var gbuffer1 = new ShaderPreviewRenderTarget("_GBuffer1", renderSize) { Format = PreviewTextureFormat.Rgba8Unorm, ClearColor = NumericsVector4.Zero };
        var gbuffer2 = new ShaderPreviewRenderTarget("_GBuffer2", renderSize) { Format = PreviewTextureFormat.Rgba16Float, ClearColor = new(0f, 0f, 1f, 0f) };
        var gbuffer3 = new ShaderPreviewRenderTarget("_GBuffer3", renderSize) { Format = PreviewTextureFormat.Rgba16Float, ClearColor = NumericsVector4.Zero };

        var updated = new List<ShaderPreviewOperation>(operations.Count + 1);
        foreach (var op in operations)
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
            else
            {
                updated.Add(op);
            }
        }

        updated.Add(CreateDeferredResolveDraw(reader.Name, lights[0], gbuffer0, gbuffer2, gbuffer3));
        return updated;
    }

    private static ShaderPreviewDraw CreateDeferredResolveDraw(
        string shaderName,
        ShaderPreviewLight light,
        ShaderPreviewRenderTarget gbuffer0,
        ShaderPreviewRenderTarget gbuffer2,
        ShaderPreviewRenderTarget gbuffer3)
    {
        var (vs, ps) = DeferredResolveBytecode.Value;
        var cb = new ShaderPreviewBuffer("DeferredResolveGlobals", Slot: 0, Size: 32,
        [
            new ShaderPreviewParameter("_MainLightPosition", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),
            new ShaderPreviewParameter("_MainLightColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16)
        ]);
        var vertexStage = new ShaderPreviewStage(vs, [], []);
        var pixelStage = new ShaderPreviewStage(ps, [cb],
        [
            new ShaderPreviewTextureBinding("_GBuffer0", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_GBuffer2", Slot: 1, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
            new ShaderPreviewTextureBinding("_GBuffer3", Slot: 2, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
        ]);
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = false
        };
        var pass = new LegacyShaderPreviewPass(shaderName, "URP Deferred Resolve", "Always", [], state, vertexStage, pixelStage);
        return new ShaderPreviewDraw(pass, light)
        {
            Geometry = ShaderPreviewGeometry.ScreenQuad,
            Inputs = new Dictionary<string, ShaderPreviewRenderTarget>(StringComparer.Ordinal)
            {
                ["_GBuffer0"] = gbuffer0,
                ["_GBuffer2"] = gbuffer2,
                ["_GBuffer3"] = gbuffer3
            }
        };
    }

    /// <summary>
    /// Synthesizes a minimal, valid SM 4.0 DXBC vertex + pixel pair that resolves URP GBuffer
    /// RT0 (albedo), RT2 (normal), and RT3 (GI/emission) with directional Lambert lighting.
    /// </summary>
    private static (byte[] Vertex, byte[] Pixel) BuildDeferredResolveDxbc()
    {
        // Vertex shader: o0 = v0 (POSITION -> SV_Position), o1 = v1 (TEXCOORD0 -> TEXCOORD0).
        byte[] vsIsgn = BuildSignatureChunk([("POSITION", 0, 0, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
        byte[] vsOsgn = BuildSignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
        uint[] vsWords =
        [
            ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
            // dcl_input v0.xyzw
            (3u << 24) | 95u, EncodeDst(1, 0xF), 0u,
            // dcl_input v1.xyzw
            (3u << 24) | 95u, EncodeDst(1, 0xF), 1u,
            // dcl_output_siv o0.xyzw, position (1)
            (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
            // dcl_output o1.xyzw
            (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
            // mov o0.xyzw, v0.xyzw
            (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(1, 0xE4), 0u,
            // mov o1.xyzw, v1.xyzw
            (5u << 24) | 54u, EncodeDst(2, 0xF), 1u, EncodeSrc(1, 0xE4), 1u,
            // ret
            (1u << 24) | 62u
        ];
        vsWords[1] = (uint)vsWords.Length;
        byte[] vs = PackDxbc([("ISGN", vsIsgn), ("OSGN", vsOsgn), ("SHDR", ToBytes(vsWords))]);

        // Pixel shader:
        //   r0 = sample(t0, s0, v1.xy)  (albedo)
        //   r1 = sample(t1, s0, v1.xy)  (normal)
        //   r2 = sample(t2, s0, v1.xy)  (emission/GI)
        //   r3.x = dp3(r1.xyz, cb0[0].xyz)
        //   r3.x = max(r3.x, 0.25)
        //   r3.xyz = mul(cb0[1].xyz, r3.xxx)
        //   r3.xyz = add(r3.xyz, l(0.25, 0.25, 0.25, 0.0))
        //   o0.xyz = mad(r0.xyz, r3.xyz, r2.xyz)
        //   o0.w = mov(l(1.0))
        byte[] psIsgn = BuildSignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
        byte[] psOsgn = BuildSignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
        uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
        uint quarterF = BitConverter.SingleToUInt32Bits(0.25f);
        uint zeroF = 0u;

        uint[] psWords =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
            // dcl_constantbuffer cb0[2], immediateIndexed
            (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 2u,
            // dcl_sampler s0, mode_default
            (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
            // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
            (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
            (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
            (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
            // dcl_input_ps linear v1.xy
            (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
            // dcl_output o0.xyzw
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            // dcl_temps 4
            (2u << 24) | 104u, 4u,
            // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
            (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
            // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
            (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
            // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
            (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
            // dp3 r3.x, r1.xyzx, cb0[0].xyzx
            (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
            // max r3.x, r3.x, l(0.25)
            (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), quarterF,
            // mul r3.xyz, cb0[1].xyzx, r3.xxxx
            (8u << 24) | 56u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u,
            // add r3.xyz, r3.xyzx, l(0.25, 0.25, 0.25, 0.0)
            (10u << 24) | 0u, EncodeDst(0, 0x7), 3u, EncodeSrc(0, 0x24), 3u, (2u << 0) | (4u << 12), quarterF, quarterF, quarterF, zeroF,
            // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
            (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
            // mov o0.w, l(1.0)
            (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
            // ret
            (1u << 24) | 62u
        ];
        psWords[1] = (uint)psWords.Length;
        byte[] ps = PackDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

        return (vs, ps);

        static uint EncodeDst(uint regType, uint writeMask) =>
            (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

        static uint EncodeSrc(uint regType, uint swizzle) =>
            (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

        static uint EncodeCbSrc(uint swizzle) =>
            (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

        static byte[] ToBytes(uint[] words)
        {
            var bytes = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
            }
            return bytes;
        }
    }

    private static byte[] BuildSignatureChunk((string Semantic, uint Index, uint SysVal, uint CompType, uint Reg, byte Mask)[] entries)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((uint)entries.Length);
        bw.Write(8u);
        int stringBase = 8 + entries.Length * 24;
        var strings = new List<byte>();
        var offsets = new uint[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            offsets[i] = (uint)(stringBase + strings.Count);
            strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
            strings.Add(0);
        }
        for (int i = 0; i < entries.Length; i++)
        {
            bw.Write(offsets[i]);
            bw.Write(entries[i].Index);
            bw.Write(entries[i].SysVal);
            bw.Write(entries[i].CompType);
            bw.Write(entries[i].Reg);
            bw.Write(entries[i].Mask);
            bw.Write(entries[i].Mask);
            bw.Write((ushort)0);
        }
        bw.Write(strings.ToArray());
        while (ms.Length % 4 != 0)
        {
            bw.Write((byte)0);
        }
        return ms.ToArray();
    }

    private static byte[] PackDxbc((string FourCc, byte[] Data)[] chunks)
    {
        int headerSize = 32 + chunks.Length * 4;
        int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
        var bytes = new byte[totalSize];
        Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
        int offset = headerSize;
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
            Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
            chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
            offset += 8 + chunks[i].Data.Length;
        }
        ComputeDxbcChecksum(bytes, bytes.AsSpan(4, 16));
        return bytes;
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

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        IsMode(pass.LightMode, mode);

    private static bool IsMode(string lightMode, string mode) =>
        lightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsShadowOnly(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass) =>
        IsMode(pass, "Always") && pass.HasDirect3D11 &&
        reader.GetVariantKeywords(pass, vertex: true)
            .All(keywords => keywords.Contains("SHADOWS_DEPTH") || keywords.Contains("SHADOWS_CUBE"));

    private static bool HasBoundTexture(IReadOnlyDictionary<string, UnityTexEnv> slots, string name) =>
        slots.TryGetValue(name, out var slot) && !slot.m_Texture.IsNull;
}
