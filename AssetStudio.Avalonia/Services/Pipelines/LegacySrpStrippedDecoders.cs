#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct SerializedPPtrRef(int FileId, long PathId)
{
    internal bool IsNull => PathId == 0;
}

internal readonly record struct LightweightPipelineAssetData(
    int AssetVersion,
    bool SupportsHdr,
    int MsaaSampleCount,
    float RenderScale,
    int MainLightRenderingMode,
    bool MainLightShadowsSupported,
    int AdditionalLightsRenderingMode,
    int AdditionalLightsPerObjectLimit,
    float ShadowDistance,
    int CascadeCount,
    float Cascade2Split,
    NumericsVector3 Cascade4Split,
    bool SoftShadowsSupported,
    bool RequireDepthTexture,
    bool RequireOpaqueTexture,
    int OpaqueDownsampling,
    bool SupportsTerrainHoles,
    int RendererType,
    IReadOnlyList<SerializedPPtrRef> Renderers);

internal readonly record struct LegacyUrpPipelineAssetData(
    int AssetVersion,
    IReadOnlyList<SerializedPPtrRef> Renderers,
    int DefaultRendererIndex,
    bool RequireDepthTexture,
    bool RequireOpaqueTexture,
    int OpaqueDownsampling,
    bool SupportsTerrainHoles,
    bool SupportsHdr,
    int MsaaSampleCount,
    float RenderScale,
    int MainLightRenderingMode,
    bool MainLightShadowsSupported,
    int AdditionalLightsRenderingMode,
    int AdditionalLightsPerObjectLimit,
    float ShadowDistance,
    int CascadeCount,
    float Cascade2Split,
    NumericsVector3 Cascade4Split,
    bool SoftShadowsSupported,
    int ColorGradingMode);

internal readonly record struct LegacyForwardRendererData(
    uint OpaqueLayerMask,
    uint TransparentLayerMask,
    SerializedPPtrRef PostProcessData,
    IReadOnlyList<SerializedPPtrRef> RendererFeatures,
    bool StencilOverride,
    int StencilReference,
    int RenderingMode);

internal readonly record struct LegacyPostProcessVolumeData(
    bool IsGlobal,
    float BlendDistance,
    float Weight,
    float Priority,
    SerializedPPtrRef SharedProfile);

internal readonly record struct LegacyPostProcessProfileData(
    IReadOnlyList<SerializedPPtrRef> Settings);

internal readonly record struct LegacySrpVolumeComponentData(
    string ComponentType,
    bool Active,
    string DisplayName,
    IReadOnlyDictionary<string, float> FloatParams,
    IReadOnlyDictionary<string, int> IntParams,
    IReadOnlyDictionary<string, bool> BoolParams,
    IReadOnlyDictionary<string, NumericsVector4> VectorParams,
    IReadOnlyDictionary<string, SerializedPPtrRef> AssetPtrParams);

internal readonly record struct LegacyHdrpRenderPipelineSettings(
    int Generation,
    int MinorGeneration,
    bool SupportShadowMask,
    bool SupportSubsurfaceScattering,
    bool SupportVolumetrics,
    bool SupportLightLayers,
    bool SupportSsao,
    bool SupportSsr,
    bool SupportDecals,
    bool SupportDecalLayers,
    bool SupportSurfaceGradient,
    bool DecalNormalBufferHighPrecision,
    bool DecalPerChannelMask,
    float DecalDrawDistance,
    int ColorBufferFormat,
    int SupportedLitShaderMode,
    int MaxDirectionalLights,
    int MaxPunctualLights,
    int MaxAreaLights,
    int DirectionalShadowRes0,
    int DirectionalShadowRes1,
    int DirectionalShadowRes2,
    int DirectionalShadowRes3,
    int PunctualShadowRes0,
    int PunctualShadowRes1,
    int PunctualShadowRes2,
    int PunctualShadowRes3,
    int LensAttenuationMode = 0,
    SerializedPPtrRef DefaultVolumeProfile = default)
{
    internal Scene3DHdrpFrameSettings ToFrameSettings() => new(
        LightLayers: SupportLightLayers,
        Decals: SupportDecals,
        DecalBufferCount: SupportDecals ? (DecalPerChannelMask ? 4 : 3) : 0,
        DecalSurfaceGradient: SupportDecals && SupportSurfaceGradient,
        HighPrecisionDecalNormal: SupportDecals && SupportSurfaceGradient && DecalNormalBufferHighPrecision,
        DecalLayers: SupportDecals && SupportDecalLayers,
        DecalDrawDistance: DecalDrawDistance > 0f ? DecalDrawDistance : 1000f,
        DirectionalShadowResolution0: DirectionalShadowRes0,
        DirectionalShadowResolution1: DirectionalShadowRes1,
        DirectionalShadowResolution2: DirectionalShadowRes2,
        DirectionalShadowResolution3: DirectionalShadowRes3,
        PunctualShadowResolution0: PunctualShadowRes0,
        PunctualShadowResolution1: PunctualShadowRes1,
        PunctualShadowResolution2: PunctualShadowRes2,
        PunctualShadowResolution3: PunctualShadowRes3,
        HdrpGeneration: Generation);
}

internal readonly record struct LegacyHdrpFrameSettingsData(
    int Generation,
    int BitWidth,
    ulong Data1,
    ulong Data2,
    int LitShaderMode,
    bool ShadowMaps,
    bool Decals,
    bool Ssr,
    bool Ssao,
    bool SubsurfaceScattering,
    bool Volumetrics,
    bool LightLayers,
    bool OpaqueObjects,
    bool TransparentObjects,
    bool PostProcess,
    bool DecalLayers);

/// <summary>
/// Version-accurate, fail-closed binary and TypeTree decoders for LWRP (2018.4-2019.2),
/// URP 7-9 (2019.3-2019.4), HDRP 7-9 (2019.x), plus HDRP 10 (2020.3) and HDRP 17.3/17.5 (6000.3/6000.5).
/// </summary>
internal static class LegacySrpStrippedDecoders
{
    internal const string LwrpPipelineAssetTypeHash = "1B78A74E82D9BB702AAF61FEDD85544E";

    // HDRP FrameSettingsField bit indices (consistent across HDRP 7-17 for core fields).
    private const int BitShadowMaps = 0;
    private const int BitDecals = 12;
    private const int BitOpaqueObjects = 20;
    private const int BitTransparentObjects = 21;
    private const int BitSubsurfaceScattering = 23;
    private const int BitVolumetrics = 27;
    private const int BitLightLayers = 30;
    private const int BitPostProcess = 34;
    private const int BitSsr = 40;
    private const int BitSsao = 50;
    private const int BitDecalLayersInData2 = 96 - 64;

    internal static (int Major, int Minor) DetectDetailedHdrpGeneration(int[]? unityVersion)
    {
        if (unityVersion is not { Length: > 0 } || unityVersion[0] <= 0)
        {
            return (14, 0);
        }

        int major = unityVersion[0];
        int minor = unityVersion.Length > 1 ? unityVersion[1] : 0;
        if (major >= 7000) return (18, 0);
        if (major >= 6000)
        {
            if (minor >= 5) return (17, 5);
            if (minor >= 3) return (17, 3);
            if (minor >= 2) return (17, 2);
            if (minor >= 1) return (17, 1);
            return (17, 0);
        }
        if (major >= 2023) return (15, 0);
        if (major == 2022) return minor < 2 ? (13, 0) : (14, 0);
        if (major == 2021) return minor >= 3 ? (12, 1) : (12, 0);
        if (major == 2020) return minor >= 2 ? (10, 0) : (8, 0);
        if (major == 2019)
        {
            if (minor >= 4) return (7, 7);
            if (minor >= 3) return (7, 0);
            return (6, 9);
        }
        return (5, 0);
    }

    // -------------------------------------------------------------------------
    // LWRP (2018.4 - 2019.2)
    // -------------------------------------------------------------------------

    internal static bool TryDecodeLwrpPipelineAsset(
        ReadOnlySpan<byte> body,
        string? typeHashHex,
        out LightweightPipelineAssetData result)
    {
        result = default;
        if (body.Length < 32)
        {
            return false;
        }

        bool isLayoutAHash = string.Equals(typeHashHex, LwrpPipelineAssetTypeHash, StringComparison.OrdinalIgnoreCase);

        if (!isLayoutAHash && TryDecodeLwrpLayoutB(body, out result))
        {
            return true;
        }

        if (TryDecodeLwrpLayoutA(body, out result))
        {
            return true;
        }

        return isLayoutAHash && TryDecodeLwrpLayoutB(body, out result);
    }

    private static bool TryDecodeLwrpLayoutA(ReadOnlySpan<byte> body, out LightweightPipelineAssetData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 1 or > 8) return false;
        if (!r.TryReadAlignedBool(out bool reqDepth)) return false;
        if (!r.TryReadAlignedBool(out bool reqOpaque)) return false;
        if (!r.TryReadInt32(out int downsampling) || downsampling is < 0 or > 4) return false;
        if (!r.TryReadAlignedBool(out bool terrainHoles)) return false;
        if (!r.TryReadAlignedBool(out bool supportsHdr)) return false;
        if (!r.TryReadFloat(out float renderScale) || !IsValidRenderScale(renderScale)) return false;
        if (!r.TryReadInt32(out int msaa) || !IsValidMsaa(msaa)) return false;

        ReadOptionalShadowAndLightFields(ref r, out int mainLightMode, out bool mainLightShadows, out int addLightMode,
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows);

        result = new LightweightPipelineAssetData(
            version, supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows,
            reqDepth, reqOpaque, downsampling, terrainHoles,
            RendererType: 0, Renderers: Array.Empty<SerializedPPtrRef>());
        return true;
    }

    private static bool TryDecodeLwrpLayoutB(ReadOnlySpan<byte> body, out LightweightPipelineAssetData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 2 or > 8) return false;
        if (!r.TryReadInt32(out int rendererType) || rendererType is < 0 or > 4) return false;
        if (!r.TryReadPPtr(out var rendererPtr)) return false;
        if (!r.TryReadAlignedBool(out bool reqDepth)) return false;
        if (!r.TryReadAlignedBool(out bool reqOpaque)) return false;
        if (!r.TryReadInt32(out int downsampling) || downsampling is < 0 or > 4) return false;
        if (!r.TryReadAlignedBool(out bool supportsHdr)) return false;
        if (!r.TryReadInt32(out int msaa) || !IsValidMsaa(msaa)) return false;
        if (!r.TryReadFloat(out float renderScale) || !IsValidRenderScale(renderScale)) return false;

        ReadOptionalShadowAndLightFields(ref r, out int mainLightMode, out bool mainLightShadows, out int addLightMode,
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows);

        var renderers = rendererPtr.IsNull ? Array.Empty<SerializedPPtrRef>() : new[] { rendererPtr };
        result = new LightweightPipelineAssetData(
            version, supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows,
            reqDepth, reqOpaque, downsampling, SupportsTerrainHoles: true,
            rendererType, renderers);
        return true;
    }

    internal static bool TryDecodeLwrpPipelineAsset(IDictionary fields, out LightweightPipelineAssetData result)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var renderers = ReadPPtrList(fields, "m_RendererDataList");
        if (renderers.Count == 0 && TryReadPPtr(fields, "m_RendererData", out var single) && !single.IsNull)
        {
            renderers = [single];
        }

        int msaa = ReadInt(fields, "m_MSAA", 1);
        float renderScale = ReadFloat(fields, "m_RenderScale", 1f);
        if (!IsValidMsaa(msaa) || !IsValidRenderScale(renderScale))
        {
            result = default;
            return false;
        }

        int cascadeOpt = ReadInt(fields, "m_ShadowCascadeOption", 0);
        int cascadeCount = cascadeOpt switch { 1 => 2, 2 => 4, _ => 1 };
        var c4 = ReadVector3(fields, "m_Cascade4Split", new NumericsVector3(0.067f, 0.2f, 0.467f));

        result = new LightweightPipelineAssetData(
            AssetVersion: ReadInt(fields, "k_AssetVersion", 4),
            SupportsHdr: ReadBool(fields, "m_SupportsHDR", true),
            MsaaSampleCount: msaa,
            RenderScale: renderScale,
            MainLightRenderingMode: ReadInt(fields, "m_MainLightRenderingMode", 1),
            MainLightShadowsSupported: ReadBool(fields, "m_MainLightShadowsSupported", true),
            AdditionalLightsRenderingMode: ReadInt(fields, "m_AdditionalLightsRenderingMode", 2),
            AdditionalLightsPerObjectLimit: ReadInt(fields, "m_AdditionalLightsPerObjectLimit", 4),
            ShadowDistance: ReadFloat(fields, "m_ShadowDistance", 50f),
            CascadeCount: cascadeCount,
            Cascade2Split: ReadFloat(fields, "m_Cascade2Split", 0.25f),
            Cascade4Split: c4,
            SoftShadowsSupported: ReadBool(fields, "m_SoftShadowsSupported", false),
            RequireDepthTexture: ReadBool(fields, "m_RequireDepthTexture", false),
            RequireOpaqueTexture: ReadBool(fields, "m_RequireOpaqueTexture", false),
            OpaqueDownsampling: ReadInt(fields, "m_OpaqueDownsampling", 0),
            SupportsTerrainHoles: ReadBool(fields, "m_SupportsTerrainHoles", true),
            RendererType: ReadInt(fields, "m_RendererType", 0),
            Renderers: renderers);
        return true;
    }

    // -------------------------------------------------------------------------
    // URP 7 / 8 / 9 (2019.3 - 2019.4)
    // -------------------------------------------------------------------------

    internal static bool TryDecodeLegacyUrpPipelineAsset(ReadOnlySpan<byte> body, out LegacyUrpPipelineAssetData result)
    {
        if (TryDecodeUrpPipelineAssetWithMigrationHeader(body, out result))
        {
            return true;
        }

        return TryDecodeUrpPipelineAssetCompact(body, out result);
    }

    private static bool TryDecodeUrpPipelineAssetWithMigrationHeader(ReadOnlySpan<byte> body, out LegacyUrpPipelineAssetData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 4 or > 16) return false;
        if (!r.TryReadInt32(out int prevVersion) || prevVersion is < 0 or > 16) return false;
        if (!r.TryReadInt32(out int rendererType) || rendererType is < 0 or > 4) return false;
        if (!r.TryReadPPtr(out var obsoleteRenderer) || obsoleteRenderer.FileId < 0) return false;
        if (!r.TryReadInt32(out int rendererCount) || rendererCount < 0) return false;
        if ((long)rendererCount * 12 > r.Remaining) return false;

        var renderers = new List<SerializedPPtrRef>(rendererCount);
        for (int i = 0; i < rendererCount; i++)
        {
            if (!r.TryReadPPtr(out var ptr) || ptr.FileId < 0) return false;
            renderers.Add(ptr);
        }

        if (!r.TryReadInt32(out int defaultIdx) || (rendererCount > 0 && (defaultIdx < 0 || defaultIdx >= rendererCount)))
        {
            return false;
        }
        if (!r.TryReadAlignedBool(out bool reqDepth)) return false;
        if (!r.TryReadAlignedBool(out bool reqOpaque)) return false;
        if (!r.TryReadInt32(out int downsampling) || downsampling is < 0 or > 4) return false;
        if (!r.TryReadAlignedBool(out bool terrainHoles)) return false;

        int afterHoles = r.Position;
        bool supportsHdr = false;
        int msaa = 1;
        float renderScale = 1f;
        bool matchedCore = false;

        // Version-ordered probing for the HDR/MSAA/RenderScale block:
        // - URP 10/12 (version <= 9): storeActionsOptimization (int 0..3), supportsHdr (bool), msaa, renderScale
        // - URP 14/17 (version >= 10): supportsHdr (bool), hdrColorBufferPrecision (int 0..2), msaa, renderScale
        // - URP 17 variant with leading storeActionsOptimization: storeActionsOpt, supportsHdr, hdrPrecision, msaa, renderScale
        // - URP 7-9 with migration header: supportsHdr, msaa, renderScale
        int[] modes = version <= 9 ? [1, 2, 0, 3] : [2, 3, 1, 0];
        for (int m = 0; m < modes.Length; m++)
        {
            r.Position = afterHoles;
            if (TryReadUrpCoreQualityBlock(ref r, modes[m], out supportsHdr, out msaa, out renderScale))
            {
                matchedCore = true;
                break;
            }
        }

        if (!matchedCore)
        {
            return false;
        }

        ReadOptionalShadowAndLightFields(ref r, out int mainLightMode, out bool mainLightShadows, out int addLightMode,
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows);

        int colorGradingMode = 0;
        if (r.Remaining >= 4 && r.TryReadInt32(out int cg) && cg is >= 0 and <= 1)
        {
            colorGradingMode = cg;
        }

        result = new LegacyUrpPipelineAssetData(
            version, renderers, defaultIdx, reqDepth, reqOpaque, downsampling, terrainHoles,
            supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows, colorGradingMode);
        return true;
    }

    private static bool TryReadUrpCoreQualityBlock(
        ref SpanReader r,
        int mode,
        out bool supportsHdr,
        out int msaa,
        out float renderScale)
    {
        supportsHdr = false;
        msaa = 1;
        renderScale = 1f;

        switch (mode)
        {
            case 0: // Direct: supportsHdr, msaa, renderScale
                return r.TryReadAlignedBool(out supportsHdr)
                    && r.TryReadInt32(out msaa) && IsValidMsaa(msaa)
                    && r.TryReadFloat(out renderScale) && IsValidRenderScale(renderScale);
            case 1: // URP 10/12: storeActionsOpt, supportsHdr, msaa, renderScale
                return r.TryReadInt32(out int storeOpt1) && storeOpt1 is >= 0 and <= 3
                    && r.TryReadAlignedBool(out supportsHdr)
                    && r.TryReadInt32(out msaa) && IsValidMsaa(msaa)
                    && r.TryReadFloat(out renderScale) && IsValidRenderScale(renderScale);
            case 2: // URP 14/17: supportsHdr, hdrColorBufferPrecision, msaa, renderScale
                return r.TryReadAlignedBool(out supportsHdr)
                    && r.TryReadInt32(out int hdrPrec2) && hdrPrec2 is >= 0 and <= 2
                    && r.TryReadInt32(out msaa) && IsValidMsaa(msaa)
                    && r.TryReadFloat(out renderScale) && IsValidRenderScale(renderScale);
            case 3: // URP 17 variant: storeActionsOpt, supportsHdr, hdrColorBufferPrecision, msaa, renderScale
                return r.TryReadInt32(out int storeOpt3) && storeOpt3 is >= 0 and <= 3
                    && r.TryReadAlignedBool(out supportsHdr)
                    && r.TryReadInt32(out int hdrPrec3) && hdrPrec3 is >= 0 and <= 2
                    && r.TryReadInt32(out msaa) && IsValidMsaa(msaa)
                    && r.TryReadFloat(out renderScale) && IsValidRenderScale(renderScale);
            default:
                return false;
        }
    }

    private static bool TryDecodeUrpPipelineAssetCompact(ReadOnlySpan<byte> body, out LegacyUrpPipelineAssetData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 1 or > 12) return false;
        if (!r.TryReadInt32(out int rendererCount) || rendererCount < 0) return false;
        if ((long)rendererCount * 12 > r.Remaining) return false;

        var renderers = new List<SerializedPPtrRef>(rendererCount);
        for (int i = 0; i < rendererCount; i++)
        {
            if (!r.TryReadPPtr(out var ptr)) return false;
            renderers.Add(ptr);
        }

        if (!r.TryReadInt32(out int defaultIdx) || (rendererCount > 0 && (defaultIdx < 0 || defaultIdx >= rendererCount)))
        {
            return false;
        }
        if (!r.TryReadAlignedBool(out bool reqDepth)) return false;
        if (!r.TryReadAlignedBool(out bool reqOpaque)) return false;
        if (!r.TryReadInt32(out int downsampling) || downsampling is < 0 or > 4) return false;
        if (!r.TryReadAlignedBool(out bool terrainHoles)) return false;
        if (!r.TryReadAlignedBool(out bool supportsHdr)) return false;
        if (!r.TryReadInt32(out int msaa) || !IsValidMsaa(msaa)) return false;
        if (!r.TryReadFloat(out float renderScale) || !IsValidRenderScale(renderScale)) return false;

        ReadOptionalShadowAndLightFields(ref r, out int mainLightMode, out bool mainLightShadows, out int addLightMode,
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows);

        int colorGradingMode = 0;
        if (r.Remaining >= 4 && r.TryReadInt32(out int cg) && cg is >= 0 and <= 1)
        {
            colorGradingMode = cg;
        }

        result = new LegacyUrpPipelineAssetData(
            version, renderers, defaultIdx, reqDepth, reqOpaque, downsampling, terrainHoles,
            supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows, colorGradingMode);
        return true;
    }

    internal static bool TryDecodeLegacyUrpPipelineAsset(IDictionary fields, out LegacyUrpPipelineAssetData result)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var renderers = ReadPPtrList(fields, "m_RendererDataList");
        int msaa = ReadInt(fields, "m_MSAA", 1);
        float renderScale = ReadFloat(fields, "m_RenderScale", 1f);
        if (!IsValidMsaa(msaa) || !IsValidRenderScale(renderScale))
        {
            result = default;
            return false;
        }

        int cascadeOpt = ReadInt(fields, "m_ShadowCascadeOption", 0);
        int cascadeCount = fields.Contains("m_ShadowCascadeCount")
            ? Math.Clamp(ReadInt(fields, "m_ShadowCascadeCount", 1), 1, 4)
            : cascadeOpt switch { 1 => 2, 2 => 4, _ => 1 };

        result = new LegacyUrpPipelineAssetData(
            AssetVersion: ReadInt(fields, "k_AssetVersion", 5),
            Renderers: renderers,
            DefaultRendererIndex: ReadInt(fields, "m_DefaultRendererIndex", 0),
            RequireDepthTexture: ReadBool(fields, "m_RequireDepthTexture", false),
            RequireOpaqueTexture: ReadBool(fields, "m_RequireOpaqueTexture", false),
            OpaqueDownsampling: ReadInt(fields, "m_OpaqueDownsampling", 0),
            SupportsTerrainHoles: ReadBool(fields, "m_SupportsTerrainHoles", true),
            SupportsHdr: ReadBool(fields, "m_SupportsHDR", true),
            MsaaSampleCount: msaa,
            RenderScale: renderScale,
            MainLightRenderingMode: ReadInt(fields, "m_MainLightRenderingMode", 1),
            MainLightShadowsSupported: ReadBool(fields, "m_MainLightShadowsSupported", true),
            AdditionalLightsRenderingMode: ReadInt(fields, "m_AdditionalLightsRenderingMode", 2),
            AdditionalLightsPerObjectLimit: ReadInt(fields, "m_AdditionalLightsPerObjectLimit", 4),
            ShadowDistance: ReadFloat(fields, "m_ShadowDistance", 50f),
            CascadeCount: cascadeCount,
            Cascade2Split: ReadFloat(fields, "m_Cascade2Split", 0.25f),
            Cascade4Split: ReadVector3(fields, "m_Cascade4Split", new NumericsVector3(0.067f, 0.2f, 0.467f)),
            SoftShadowsSupported: ReadBool(fields, "m_SoftShadowsSupported", false),
            ColorGradingMode: ReadInt(fields, "m_ColorGradingMode", 0));
        return true;
    }

    internal static bool TryDecodeLegacyForwardRendererData(ReadOnlySpan<byte> body, out LegacyForwardRendererData result)
    {
        result = default;
        var r = new SpanReader(body);
        // ScriptableRendererData starts with m_RendererFeatures (PPtr array).
        // Some URP 7.2+ versions follow with m_RendererFeatureMap (long array), m_OpaqueLayerMask, m_TransparentLayerMask,
        // m_PostProcessData (PPtr), m_DefaultStencilState (overrideStencil bool, stencilReference int, ...), m_RenderingMode.
        if (!r.TryReadInt32(out int featureCount) || featureCount < 0) return false;
        if ((long)featureCount * 12 > r.Remaining) return false;

        var features = new List<SerializedPPtrRef>(featureCount);
        for (int i = 0; i < featureCount; i++)
        {
            if (!r.TryReadPPtr(out var ptr)) return false;
            features.Add(ptr);
        }

        // Optional m_RendererFeatureMap (int64[])
        if (r.Remaining >= 4)
        {
            int saved = r.Position;
            if (r.TryReadInt32(out int mapCount) && mapCount == featureCount && (long)mapCount * 8 <= r.Remaining)
            {
                r.Position += mapCount * 8;
            }
            else
            {
                r.Position = saved;
            }
        }

        uint opaqueMask = uint.MaxValue;
        uint transparentMask = uint.MaxValue;
        SerializedPPtrRef postProcessData = default;
        bool stencilOverride = false;
        int stencilRef = 0;
        int renderingMode = 0;

        if (r.Remaining >= 20)
        {
            if (r.TryReadUInt32(out uint opMask) && r.TryReadUInt32(out uint trMask) && r.TryReadPPtr(out var ppPtr))
            {
                opaqueMask = opMask;
                transparentMask = trMask;
                postProcessData = ppPtr;
            }
        }

        if (r.Remaining >= 8)
        {
            int saved = r.Position;
            if (r.TryReadAlignedBool(out bool ov) && r.TryReadInt32(out int sref) && sref is >= 0 and <= 255)
            {
                stencilOverride = ov;
                stencilRef = sref;
            }
            else
            {
                r.Position = saved;
            }
        }

        if (r.Remaining >= 4)
        {
            int saved = r.Position;
            if (r.TryReadInt32(out int mode) && mode is >= 0 and <= 3)
            {
                renderingMode = mode;
            }
            else
            {
                r.Position = saved;
            }
        }

        result = new LegacyForwardRendererData(opaqueMask, transparentMask, postProcessData, features, stencilOverride, stencilRef, renderingMode);
        return true;
    }

    internal static bool TryDecodeLegacyForwardRendererData(IDictionary fields, out LegacyForwardRendererData result)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var features = ReadPPtrList(fields, "m_RendererFeatures");
        uint opaqueMask = ReadLayerMask(fields, "m_OpaqueLayerMask", uint.MaxValue);
        uint transparentMask = ReadLayerMask(fields, "m_TransparentLayerMask", uint.MaxValue);
        TryReadPPtr(fields, "postProcessData", out var ppPtr);
        if (ppPtr.IsNull)
        {
            TryReadPPtr(fields, "m_PostProcessData", out ppPtr);
        }

        bool stencilOverride = false;
        int stencilRef = 0;
        if (fields.Contains("m_DefaultStencilState") && fields["m_DefaultStencilState"] is IDictionary stencil)
        {
            stencilOverride = ReadBool(stencil, "overrideStencilState", false);
            stencilRef = ReadInt(stencil, "stencilReference", 0);
        }

        int renderingMode = ReadInt(fields, "m_RenderingMode", 0);
        result = new LegacyForwardRendererData(opaqueMask, transparentMask, ppPtr, features, stencilOverride, stencilRef, renderingMode);
        return true;
    }

    internal static bool TryDecodeLegacyPostProcessVolume(ReadOnlySpan<byte> body, out LegacyPostProcessVolumeData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadPPtr(out var sharedProfile)) return false;
        if (!r.TryReadAlignedBool(out bool isGlobal)) return false;
        if (!r.TryReadFloat(out float blendDist) || !float.IsFinite(blendDist) || blendDist < 0f) return false;
        if (!r.TryReadFloat(out float weight) || !float.IsFinite(weight) || weight is < 0f or > 1f) return false;
        if (!r.TryReadFloat(out float priority) || !float.IsFinite(priority)) return false;

        result = new LegacyPostProcessVolumeData(isGlobal, blendDist, weight, priority, sharedProfile);
        return true;
    }

    internal static bool TryDecodeLegacyPostProcessVolume(IDictionary fields, out LegacyPostProcessVolumeData result)
    {
        ArgumentNullException.ThrowIfNull(fields);
        TryReadPPtr(fields, "sharedProfile", out var ptr);
        result = new LegacyPostProcessVolumeData(
            IsGlobal: ReadBool(fields, "isGlobal", false),
            BlendDistance: MathF.Max(0f, ReadFloat(fields, "blendDistance", 0f)),
            Weight: Math.Clamp(ReadFloat(fields, "weight", 1f), 0f, 1f),
            Priority: ReadFloat(fields, "priority", 0f),
            SharedProfile: ptr);
        return true;
    }

    internal static bool TryDecodeLegacyPostProcessProfile(ReadOnlySpan<byte> body, out LegacyPostProcessProfileData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int count) || count < 0 || (long)count * 12 > r.Remaining) return false;
        var settings = new List<SerializedPPtrRef>(count);
        for (int i = 0; i < count; i++)
        {
            if (!r.TryReadPPtr(out var ptr)) return false;
            settings.Add(ptr);
        }
        result = new LegacyPostProcessProfileData(settings);
        return true;
    }

    // -------------------------------------------------------------------------
    // HDRP 7 / 8 / 9 / 10 / 17.3 / 17.5 Stripped & TypeTree Decoders
    // -------------------------------------------------------------------------

    internal static LegacyHdrpFrameSettingsData DecodeFrameSettingsBits(ulong data1, ulong data2, int generation, int bitWidth = 128, int litShaderMode = 0)
    {
        bool decals = (data1 & (1UL << BitDecals)) != 0;
        return new LegacyHdrpFrameSettingsData(
            Generation: generation,
            BitWidth: bitWidth,
            Data1: data1,
            Data2: data2,
            LitShaderMode: litShaderMode,
            ShadowMaps: (data1 & (1UL << BitShadowMaps)) != 0,
            Decals: decals,
            Ssr: (data1 & (1UL << BitSsr)) != 0,
            Ssao: (data1 & (1UL << BitSsao)) != 0,
            SubsurfaceScattering: (data1 & (1UL << BitSubsurfaceScattering)) != 0,
            Volumetrics: (data1 & (1UL << BitVolumetrics)) != 0,
            LightLayers: (data1 & (1UL << BitLightLayers)) != 0,
            OpaqueObjects: (data1 & (1UL << BitOpaqueObjects)) != 0,
            TransparentObjects: (data1 & (1UL << BitTransparentObjects)) != 0,
            PostProcess: (data1 & (1UL << BitPostProcess)) != 0,
            DecalLayers: bitWidth >= 128 && decals && (data2 & (1UL << BitDecalLayersInData2)) != 0);
    }

    internal static bool TryDecodeHdrpPipelineAsset(
        ReadOnlySpan<byte> body,
        int[]? unityVersion,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData? cameraFrameSettings)
    {
        settings = default;
        cameraFrameSettings = null;
        if (body.Length < 64)
        {
            return false;
        }

        var (majorGen, minorGen) = DetectDetailedHdrpGeneration(unityVersion);
        if (majorGen >= 17)
        {
            int[] minorCandidates = minorGen >= 5
                ? [5, 3, 0]
                : minorGen >= 3
                    ? [3, 5, 0]
                    : [0, 3, 5];
            for (int i = 0; i < minorCandidates.Length; i++)
            {
                if (TryDecodeHdrp17Body(body, minorCandidates[i], out settings))
                {
                    return true;
                }
            }
            return false;
        }

        if (majorGen is >= 12 and <= 15)
        {
            int[] genCandidates = majorGen switch
            {
                12 => [12, 13, 14],
                13 => [13, 12, 14],
                _ => [14, 13, 12]
            };
            for (int i = 0; i < genCandidates.Length; i++)
            {
                if (TryDecodeHdrp12To14Body(body, genCandidates[i], out settings))
                {
                    return true;
                }
            }
            return false;
        }

        if (majorGen == 10 && TryDecodeHdrp10Body(body, out settings, out var fs10))
        {
            cameraFrameSettings = fs10;
            return true;
        }

        if (TryDecodeHdrp9Body(body, out settings, out var fs9))
        {
            cameraFrameSettings = fs9;
            return true;
        }

        if (TryDecodeHdrp7Or8Body(body, majorGen == 8 ? 8 : 7, out settings, out var fs7))
        {
            cameraFrameSettings = fs7;
            return true;
        }

        if (majorGen != 10 && TryDecodeHdrp10Body(body, out settings, out var fs10Fallback))
        {
            cameraFrameSettings = fs10Fallback;
            return true;
        }

        if (majorGen is < 12 or > 15)
        {
            foreach (int gen in new[] { 14, 13, 12 })
            {
                if (TryDecodeHdrp12To14Body(body, gen, out settings))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryDecodeHdrp7Or8Body(
        ReadOnlySpan<byte> body,
        int generation,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData frameSettings)
    {
        settings = default;
        frameSettings = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 4 or > 7) return false;
        if (!r.TrySkip(3 * 172)) return false; // 3x obsolete frame settings
        if (!r.TryReadPPtr(out var resPtr) || resPtr.FileId < 0) return false; // resources
        if (!r.TryReadPPtr(out var rtPtr) || rtPtr.FileId < 0) return false; // rayTracingResources
        if (!r.TryReadPPtr(out var defaultVol) || defaultVol.FileId < 0) return false;
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt32(out uint data2Low)) return false;
        if (!r.TrySkip(32 + 2 * 44 + 8 * 4)) return false;
        for (int i = 0; i < 8; i++)
        {
            if (!r.TrySkipAlignedString()) return false;
        }

        int settingsPos = r.Position;
        if (!TryReadHdrp7Or8FullSettings(ref r, generation, out settings))
        {
            r.Position = settingsPos;
            if (!TryReadHdrpRenderPipelineSettingsCore(ref r, generation, minorGen: 0, hasSssScalable: false, out settings))
            {
                return false;
            }
        }

        settings = settings with { DefaultVolumeProfile = defaultVol };
        frameSettings = DecodeFrameSettingsBits(data1, data2Low, generation, bitWidth: 96, litShaderMode: settings.SupportedLitShaderMode);
        return true;
    }

    private static bool TryDecodeHdrp9Body(
        ReadOnlySpan<byte> body,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData frameSettings)
    {
        settings = default;
        frameSettings = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version != 8) return false;
        if (!r.TrySkip(3 * 172)) return false;
        if (!r.TryReadPPtr(out var resPtr) || resPtr.FileId < 0) return false;
        if (!r.TryReadPPtr(out var rtPtr) || rtPtr.FileId < 0) return false;
        if (!r.TryReadPPtr(out var defaultVol) || defaultVol.FileId < 0) return false;
        if (!r.TryReadInt32(out int lensAtten) || lensAtten is < 0 or > 1) return false;
        if (!r.TryReadPPtr(out var lookDevPtr) || lookDevPtr.FileId < 0) return false; // defaultLookDevProfile
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt64(out ulong data2)) return false;
        if (!r.TrySkip(44 + 2 * 60)) return false;

        int settingsPos = r.Position;
        if (!TryReadHdrp10FullSettings(ref r, generation: 9, out settings))
        {
            r.Position = settingsPos;
            if (!TryReadHdrpRenderPipelineSettingsCore(ref r, generation: 9, minorGen: 0, hasSssScalable: true, out settings))
            {
                return false;
            }
        }

        settings = settings with { LensAttenuationMode = lensAtten, DefaultVolumeProfile = defaultVol };
        frameSettings = DecodeFrameSettingsBits(data1, data2, generation: 9, bitWidth: 128, litShaderMode: settings.SupportedLitShaderMode);
        return true;
    }

    private static bool TryDecodeHdrp10Body(
        ReadOnlySpan<byte> body,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData frameSettings)
    {
        if (TryDecodeHdrp10BodyWithMigrationHeader(body, out settings, out frameSettings))
        {
            return true;
        }

        return TryDecodeHdrp10BodyCompact(body, out settings, out frameSettings);
    }

    private static bool TryDecodeHdrp10BodyWithMigrationHeader(
        ReadOnlySpan<byte> body,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData frameSettings)
    {
        settings = default;
        frameSettings = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 8 or > 32) return false;
        if (!r.TrySkip(3 * 172)) return false; // 3x ObsoleteFrameSettings
        if (!r.TryReadPPtr(out var resPtr) || resPtr.FileId < 0) return false; // m_RenderPipelineResources
        if (!r.TryReadPPtr(out var rtPtr) || rtPtr.FileId < 0) return false; // m_RenderPipelineRayTracingResources
        if (!r.TryReadPPtr(out var defaultVol) || defaultVol.FileId < 0) return false; // m_DefaultVolumeProfile
        if (!r.TryReadInt32(out int lensAtten) || lensAtten is < 0 or > 1) return false; // m_LensAttenuation
        if (!r.TryReadAlignedBool(out _)) return false; // m_UseRenderGraph
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt64(out ulong data2)) return false;
        if (!r.TrySkip(40 + 56 + 56)) return false; // remainder of 56B camera FrameSettings + 2x 56B reflection FrameSettings

        if (!TryReadHdrp10SerializedSettings(ref r, out settings))
        {
            return false;
        }

        settings = settings with
        {
            LensAttenuationMode = lensAtten,
            DefaultVolumeProfile = defaultVol
        };
        frameSettings = DecodeFrameSettingsBits(data1, data2, generation: 10, bitWidth: 128, litShaderMode: settings.SupportedLitShaderMode);
        return true;
    }

    private static bool TryReadHdrp10SerializedSettings(
        ref SpanReader r,
        out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        if (!r.TryReadAlignedBool(out bool supportShadowMask)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsr)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportSSRTransparent
        if (!r.TryReadAlignedBool(out bool supportSsao)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportSSGI
        if (!r.TryReadAlignedBool(out bool supportSss)) return false;
        if (!r.TrySkipScalableSetting()) return false; // sssSampleBudget
        if (!r.TryReadAlignedBool(out bool supportVolumetrics)) return false;
        if (!r.TryReadAlignedBool(out bool supportLightLayers)) return false;
        for (int i = 0; i < 8; i++)
        {
            if (!r.TrySkipAlignedString()) return false; // lightLayerName0..7
        }
        for (int i = 0; i < 4; i++)
        {
            if (!r.TryReadAlignedBool(out _)) return false; // supportDistortion..supportTransparentDepthPostpass
        }
        if (!r.TryReadInt32(out int colorBufferFormat) || colorBufferFormat is < 0 or > 200) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportCustomPass
        if (!r.TryReadInt32(out int customBufferFormat) || customBufferFormat is < 0 or > 200) return false;
        if (!r.TryReadInt32(out int litShaderMode) || litShaderMode is < 0 or > 2) return false;
        if (!r.TrySkipScalableSetting()) return false; // planarReflectionResolution
        if (!r.TryReadAlignedBool(out bool decals)) return false;
        if (!r.TryReadAlignedBool(out bool rawDecalLayers)) return false;
        for (int i = 0; i < 8; i++)
        {
            if (!r.TrySkipAlignedString()) return false; // decalLayerName0..7
        }

        // 9 ints (msaaSampleCount..supportedRayTracingMode) + 2 ints (probeVolumeSettings) + 19 ints (GlobalLightLoopSettings on Unity 2020.1+)
        if (!r.TrySkip((9 + 2 + 12) * 4)) return false;
        if (!r.TryReadInt32(out int maxDir) || maxDir < 0) return false;
        if (!r.TryReadInt32(out int maxPunctual) || maxPunctual < 0) return false;
        if (!r.TryReadInt32(out int maxArea) || maxArea < 0) return false;
        if (!r.TrySkip(4 * 4)) return false; // maxEnv, maxDecals, maxPlanarReflection, maxLightsPerClusterCell
        if (!r.TrySkip(11 * 4)) return false; // hdShadowInitParams before shadowResolutionDirectional
        if (!r.TryReadScalableIntSetting(out var dirRes)) return false;
        if (!r.TryReadScalableIntSetting(out var punctualRes)) return false;
        if (!r.TrySkipScalableSetting()) return false; // shadowResolutionArea
        if (!r.TrySkip(6 * 4)) return false; // max*ShadowMapResolution + screenSpaceShadow*

        bool perChannelMask = false;
        float drawDist = 1000f;
        if (r.Remaining >= 4 * 4)
        {
            if (!r.TryReadInt32(out int rawDist) || rawDist < 0) return false;
            if (rawDist > 0) drawDist = rawDist;
            if (!r.TrySkip(2 * 4)) return false; // atlasWidth, atlasHeight
            if (!r.TryReadAlignedBool(out perChannelMask)) return false;
        }

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: 10,
            MinorGeneration: 0,
            SupportShadowMask: supportShadowMask,
            SupportSubsurfaceScattering: supportSss,
            SupportVolumetrics: supportVolumetrics,
            SupportLightLayers: supportLightLayers,
            SupportSsao: supportSsao,
            SupportSsr: supportSsr,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: false,
            DecalNormalBufferHighPrecision: false,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist,
            ColorBufferFormat: colorBufferFormat,
            SupportedLitShaderMode: litShaderMode,
            MaxDirectionalLights: maxDir,
            MaxPunctualLights: maxPunctual,
            MaxAreaLights: maxArea,
            DirectionalShadowRes0: dirRes.R0,
            DirectionalShadowRes1: dirRes.R1,
            DirectionalShadowRes2: dirRes.R2,
            DirectionalShadowRes3: dirRes.R3,
            PunctualShadowRes0: punctualRes.R0,
            PunctualShadowRes1: punctualRes.R1,
            PunctualShadowRes2: punctualRes.R2,
            PunctualShadowRes3: punctualRes.R3);
        return true;
    }

    private static bool TryDecodeHdrp10BodyCompact(
        ReadOnlySpan<byte> body,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData frameSettings)
    {
        settings = default;
        frameSettings = default;
        var r = new SpanReader(body);
        if (!r.TryReadPPtr(out var resPtr) || resPtr.FileId < 0) return false; // m_RenderPipelineResources
        if (!r.TryReadPPtr(out var rtPtr) || rtPtr.FileId < 0) return false; // m_RenderPipelineRayTracingResources
        if (!r.TryReadPPtr(out var defaultVol) || defaultVol.FileId < 0) return false; // m_DefaultVolumeProfile
        if (!r.TryReadInt32(out int lensAtten) || lensAtten is < 0 or > 1) return false; // m_LensAttenuation
        if (!r.TryReadAlignedBool(out _)) return false; // m_UseRenderGraph
        if (!r.TryReadPPtr(out var lookDevPtr) || lookDevPtr.FileId < 0) return false; // m_DefaultLookDevProfile
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt64(out ulong data2)) return false;
        if (!r.TrySkip(44 + 60 + 60)) return false;

        int settingsPos = r.Position;
        if (!TryReadHdrp10FullSettings(ref r, generation: 10, out settings))
        {
            r.Position = settingsPos;
            if (!TryReadHdrpRenderPipelineSettingsCore(ref r, generation: 10, minorGen: 0, hasSssScalable: true, out settings))
            {
                return false;
            }
        }

        settings = settings with
        {
            LensAttenuationMode = lensAtten,
            DefaultVolumeProfile = defaultVol
        };
        frameSettings = DecodeFrameSettingsBits(data1, data2, generation: 10, bitWidth: 128, litShaderMode: settings.SupportedLitShaderMode);
        return true;
    }

    private static bool TryReadHdrp7Or8FullSettings(
        ref SpanReader r,
        int generation,
        out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        if (r.Remaining < (10 + 3 + 31) * 4) return false;
        if (!r.TrySkip(10 * 4)) return false;
        if (!r.TryReadAlignedBool(out bool layers)) return false;
        if (!r.TryReadAlignedBool(out bool decals)) return false;
        if (!r.TryReadAlignedBool(out bool rawDecalLayers)) return false;

        bool perChannelMask = false;
        float drawDist = 1000f;
        if (!r.TrySkip(31 * 4)) return false;
        if (!r.TryReadScalableIntSetting(out var dirRes)) return false;
        if (!r.TryReadScalableIntSetting(out var punctualRes)) return false;
        if (!r.TrySkipScalableSetting()) return false;
        if (!r.TrySkip(6 * 4)) return false;
        if (r.Remaining >= 4 * 4)
        {
            if (!r.TryReadInt32(out int rawDist) || rawDist < 0) return false;
            if (rawDist > 0) drawDist = rawDist;
            if (!r.TrySkip(2 * 4)) return false;
            if (!r.TryReadAlignedBool(out perChannelMask)) return false;
        }

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: generation,
            MinorGeneration: 0,
            SupportShadowMask: true,
            SupportSubsurfaceScattering: true,
            SupportVolumetrics: true,
            SupportLightLayers: layers,
            SupportSsao: true,
            SupportSsr: true,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: false,
            DecalNormalBufferHighPrecision: false,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist,
            ColorBufferFormat: 90,
            SupportedLitShaderMode: 2,
            MaxDirectionalLights: 4,
            MaxPunctualLights: 512,
            MaxAreaLights: 64,
            DirectionalShadowRes0: dirRes.R0,
            DirectionalShadowRes1: dirRes.R1,
            DirectionalShadowRes2: dirRes.R2,
            DirectionalShadowRes3: dirRes.R3,
            PunctualShadowRes0: punctualRes.R0,
            PunctualShadowRes1: punctualRes.R1,
            PunctualShadowRes2: punctualRes.R2,
            PunctualShadowRes3: punctualRes.R3);
        return true;
    }

    private static bool TryReadHdrp10FullSettings(
        ref SpanReader r,
        int generation,
        out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        if (!r.TryReadAlignedBool(out bool supportShadowMask)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsr)) return false;
        if (!r.TryReadAlignedBool(out _)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsao)) return false;
        if (!r.TryReadAlignedBool(out _)) return false;
        if (!r.TryReadAlignedBool(out bool supportSss)) return false;
        if (!r.TrySkipScalableSetting()) return false; // sssSampleBudget
        if (!r.TryReadAlignedBool(out bool supportVolumetrics)) return false;
        if (!r.TryReadAlignedBool(out bool supportLightLayers)) return false;
        for (int i = 0; i < 4; i++)
        {
            if (!r.TryReadAlignedBool(out _)) return false; // supportDistortion..supportTransparentDepthPostpass
        }
        if (!r.TryReadInt32(out int colorBufferFormat) || colorBufferFormat is < 0 or > 200) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportCustomPass
        if (!r.TryReadInt32(out int litShaderMode) || litShaderMode is < 0 or > 2) return false;
        if (!r.TryReadAlignedBool(out bool decals)) return false;

        if (r.Remaining < 4 + (8 + 20 + 11) * 4) return false;
        if (!r.TryReadAlignedBool(out bool rawDecalLayers)) return false;

        bool perChannelMask = false;
        float drawDist = 1000f;
        if (!r.TrySkip((8 + 20 + 11) * 4)) return false;
        if (!r.TryReadScalableIntSetting(out var dirRes)) return false;
        if (!r.TryReadScalableIntSetting(out var punctualRes)) return false;
        if (!r.TrySkipScalableSetting()) return false; // areaRes
        if (!r.TrySkip(6 * 4)) return false;
        if (r.Remaining >= 4 * 4)
        {
            if (!r.TryReadInt32(out int rawDist) || rawDist < 0) return false;
            if (rawDist > 0) drawDist = rawDist;
            if (!r.TrySkip(2 * 4)) return false; // atlasWidth, atlasHeight
            if (!r.TryReadAlignedBool(out perChannelMask)) return false;
        }

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: generation,
            MinorGeneration: 0,
            SupportShadowMask: supportShadowMask,
            SupportSubsurfaceScattering: supportSss,
            SupportVolumetrics: supportVolumetrics,
            SupportLightLayers: supportLightLayers,
            SupportSsao: supportSsao,
            SupportSsr: supportSsr,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: false,
            DecalNormalBufferHighPrecision: false,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist,
            ColorBufferFormat: colorBufferFormat,
            SupportedLitShaderMode: litShaderMode,
            MaxDirectionalLights: 4,
            MaxPunctualLights: 512,
            MaxAreaLights: 64,
            DirectionalShadowRes0: dirRes.R0,
            DirectionalShadowRes1: dirRes.R1,
            DirectionalShadowRes2: dirRes.R2,
            DirectionalShadowRes3: dirRes.R3,
            PunctualShadowRes0: punctualRes.R0,
            PunctualShadowRes1: punctualRes.R1,
            PunctualShadowRes2: punctualRes.R2,
            PunctualShadowRes3: punctualRes.R3);
        return true;
    }

    private static bool TryDecodeHdrp12To14Body(
        ReadOnlySpan<byte> body,
        int generation,
        out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        var r = new SpanReader(body);
        if (!r.TryReadAlignedBool(out bool supportShadowMask)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsr)) return false;
        if (!r.TryReadAlignedBool(out _)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsao)) return false;
        if (!r.TryReadAlignedBool(out _)) return false;
        if (!r.TryReadAlignedBool(out bool supportSss)) return false;
        if (!r.TrySkipScalableSetting()) return false; // sssSampleBudget
        if (!r.TryReadAlignedBool(out bool supportVolumetrics)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportVolumetricClouds
        if (!r.TryReadAlignedBool(out bool layers)) return false;

        int preReflectionInts = generation >= 14 ? 11 : 8;
        if (!r.TrySkip((preReflectionInts - 1) * 4)) return false;
        if (!r.TryReadInt32(out int litShaderMode) || litShaderMode is < 0 or > 2) return false;
        const int colorBufferFormat = 90;

        if (!r.TrySkipScalableSetting()) return false; // planarReflectionResolution
        if (generation >= 14 && !r.TrySkipScalableSetting()) return false; // cubeReflectionResolution

        if (!r.TryReadAlignedBool(out bool decals)) return false;
        bool rawDecalLayers = false;
        bool rawGradient = false;
        bool rawHp = false;
        bool perChannelMask = false;
        float drawDist = 1000f;
        var dirRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        var punctualRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);

        if (r.Remaining > 0)
        {
            if (!r.TryReadAlignedBool(out rawDecalLayers)) return false;
            if (!r.TryReadAlignedBool(out rawGradient)) return false;
            if (!r.TryReadAlignedBool(out rawHp)) return false;

            int postDecalInts = generation >= 14 ? 13 : 10;
            int lightLoopInts = generation >= 14 ? 26 : 21;
            int shadowInitInts = generation == 12 ? 11 : 13;
            if (!r.TrySkip((postDecalInts + lightLoopInts + shadowInitInts) * 4)) return false;
            if (!r.TryReadScalableIntSetting(out dirRes)) return false;
            if (!r.TryReadScalableIntSetting(out punctualRes)) return false;
            if (!r.TrySkipScalableSetting()) return false; // areaRes
            if (!r.TrySkip(6 * 4)) return false; // shadow limits
            if (!r.TryReadInt32(out int rawDrawDist) || rawDrawDist < 0) return false;
            if (rawDrawDist > 0) drawDist = rawDrawDist;
            if (!r.TrySkip(2 * 4)) return false; // atlasWidth, atlasHeight
            if (!r.TryReadAlignedBool(out perChannelMask)) return false;
        }

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: generation,
            MinorGeneration: 0,
            SupportShadowMask: supportShadowMask,
            SupportSubsurfaceScattering: supportSss,
            SupportVolumetrics: supportVolumetrics,
            SupportLightLayers: layers,
            SupportSsao: supportSsao,
            SupportSsr: supportSsr,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: decals && rawGradient,
            DecalNormalBufferHighPrecision: decals && rawGradient && rawHp,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist,
            ColorBufferFormat: colorBufferFormat,
            SupportedLitShaderMode: litShaderMode,
            MaxDirectionalLights: 4,
            MaxPunctualLights: 512,
            MaxAreaLights: 64,
            DirectionalShadowRes0: dirRes.R0,
            DirectionalShadowRes1: dirRes.R1,
            DirectionalShadowRes2: dirRes.R2,
            DirectionalShadowRes3: dirRes.R3,
            PunctualShadowRes0: punctualRes.R0,
            PunctualShadowRes1: punctualRes.R1,
            PunctualShadowRes2: punctualRes.R2,
            PunctualShadowRes3: punctualRes.R3);
        return true;
    }

    private static bool TryReadHdrpRenderPipelineSettingsCore(
        ref SpanReader r,
        int generation,
        int minorGen,
        bool hasSssScalable,
        out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        if (!r.TryReadAlignedBool(out bool supportShadowMask)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsr)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsao)) return false;
        if (!r.TryReadAlignedBool(out bool supportSss)) return false;
        if (!r.TryReadAlignedBool(out bool supportVolumetrics)) return false;
        if (!r.TryReadAlignedBool(out bool supportLightLayers)) return false;
        if (hasSssScalable && !r.TrySkipScalableSetting()) return false;
        if (!r.TryReadInt32(out int colorBufferFormat)) return false;
        if (!r.TryReadInt32(out int litShaderMode) || litShaderMode is < 0 or > 2) return false;
        if (!r.TryReadAlignedBool(out bool decals)) return false;
        if (!r.TryReadAlignedBool(out bool rawDecalLayers)) return false;
        if (!r.TryReadAlignedBool(out bool rawGradient)) return false;
        if (!r.TryReadAlignedBool(out bool rawHp)) return false;
        if (!r.TryReadInt32(out int drawDist) || drawDist < 0) return false;
        if (!r.TryReadAlignedBool(out bool perChannelMask)) return false;
        if (!r.TryReadInt32(out int maxDir) || maxDir < 0) return false;
        if (!r.TryReadInt32(out int maxPunctual) || maxPunctual < 0) return false;
        if (!r.TryReadInt32(out int maxArea) || maxArea < 0) return false;

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: generation,
            MinorGeneration: minorGen,
            SupportShadowMask: supportShadowMask,
            SupportSubsurfaceScattering: supportSss,
            SupportVolumetrics: supportVolumetrics,
            SupportLightLayers: supportLightLayers,
            SupportSsao: supportSsao,
            SupportSsr: supportSsr,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: decals && rawGradient,
            DecalNormalBufferHighPrecision: decals && rawGradient && rawHp,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist > 0 ? drawDist : 1000f,
            ColorBufferFormat: colorBufferFormat,
            SupportedLitShaderMode: litShaderMode,
            MaxDirectionalLights: maxDir,
            MaxPunctualLights: maxPunctual,
            MaxAreaLights: maxArea,
            DirectionalShadowRes0: 256,
            DirectionalShadowRes1: 512,
            DirectionalShadowRes2: 1024,
            DirectionalShadowRes3: 2048,
            PunctualShadowRes0: 256,
            PunctualShadowRes1: 512,
            PunctualShadowRes2: 1024,
            PunctualShadowRes3: 2048);
        return true;
    }

    private static bool TryDecodeHdrp17Body(ReadOnlySpan<byte> body, int minorGen, out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version < 8) return false;
        if (!r.TrySkip(3 * 172)) return false;
        if (!r.TrySkip(2 * 12)) return false;
        if (!r.TrySkip(3 * 64)) return false;
        for (int i = 0; i < 4; i++)
        {
            if (!r.TrySkipStringList()) return false;
        }
        if (!r.TrySkip(2 * 4)) return false;
        if (!r.TrySkipPPtrList()) return false;
        if (minorGen >= 3 && !r.TrySkip(4)) return false; // m_ShouldUseConservativeEnclosingSphere (6000.3+)
        if (minorGen >= 5 && !r.TrySkip(4)) return false; // m_NumIterationsEnclosingSphere (6000.5+)

        if (!r.TryReadAlignedBool(out bool supportShadowMask)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsr)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportSSRTransparent
        if (!r.TryReadAlignedBool(out bool supportSsao)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportSSGI
        if (!r.TryReadAlignedBool(out bool supportSss)) return false;
        if (minorGen >= 3 && !r.TrySkip(4)) return false; // subsurfaceScatteringAttenuation (6000.3+)
        if (!r.TrySkipScalableSetting()) return false; // sssSampleBudget
        if (!r.TrySkipScalableSetting()) return false; // sssDownsampleSteps
        if (!r.TryReadAlignedBool(out bool volumetrics)) return false;
        if (!r.TrySkip(4)) return false; // volumetricClouds
        if (!r.TryReadAlignedBool(out bool layers)) return false;
        if (!r.TrySkip(4)) return false; // renderingLayerMaskBuffer
        int waterToLitInts = minorGen >= 5 ? 23 : minorGen >= 3 ? 22 : 19;
        if (!r.TrySkip((waterToLitInts - 1) * 4)) return false;
        if (!r.TryReadInt32(out int litShaderMode) || litShaderMode is < 0 or > 2) return false;
        if (!r.TrySkipScalableSetting()) return false; // planarReflectionResolution
        if (!r.TrySkipScalableSetting()) return false; // cubeReflectionResolution
        if (!r.TryReadAlignedBool(out bool decals)) return false;
        if (!r.TryReadAlignedBool(out bool rawDecalLayers)) return false;
        if (!r.TryReadAlignedBool(out bool rawGradient)) return false;
        if (!r.TryReadAlignedBool(out bool rawHp)) return false;
        if (!r.TrySkip(21 * 4)) return false;

        // HDRP 17.5 (Unity 6000.5) added HDShadowInitParameters.supportContactShadows (7 vs 6 ints after shadowResolutionArea).
        int postLinesPos = r.Position;
        (int LightLoopInts, int ShadowLimitInts)[] tailCandidates = minorGen >= 5
            ? [(26, 7), (26, 6)]
            : [(26, 6)];
        bool matchedTail = false;
        (int R0, int R1, int R2, int R3) dirRes = default;
        (int R0, int R1, int R2, int R3) punctualRes = default;
        int drawDist = 0;
        bool perChannelMask = false;

        for (int i = 0; i < tailCandidates.Length; i++)
        {
            r.Position = postLinesPos;
            if (TryReadHdrp17LightLoopAndDecalTail(ref r, tailCandidates[i].LightLoopInts, tailCandidates[i].ShadowLimitInts, out dirRes, out punctualRes, out drawDist, out perChannelMask))
            {
                matchedTail = true;
                break;
            }
        }

        if (!matchedTail) return false;

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: 17,
            MinorGeneration: minorGen,
            SupportShadowMask: supportShadowMask,
            SupportSubsurfaceScattering: supportSss,
            SupportVolumetrics: volumetrics,
            SupportLightLayers: layers,
            SupportSsao: supportSsao,
            SupportSsr: supportSsr,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: decals && rawGradient,
            DecalNormalBufferHighPrecision: decals && rawGradient && rawHp,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist > 0 ? drawDist : 1000f,
            ColorBufferFormat: 90,
            SupportedLitShaderMode: litShaderMode,
            MaxDirectionalLights: 4,
            MaxPunctualLights: 512,
            MaxAreaLights: 64,
            DirectionalShadowRes0: dirRes.R0,
            DirectionalShadowRes1: dirRes.R1,
            DirectionalShadowRes2: dirRes.R2,
            DirectionalShadowRes3: dirRes.R3,
            PunctualShadowRes0: punctualRes.R0,
            PunctualShadowRes1: punctualRes.R1,
            PunctualShadowRes2: punctualRes.R2,
            PunctualShadowRes3: punctualRes.R3);
        return true;
    }

    private static bool TryReadHdrp17LightLoopAndDecalTail(
        ref SpanReader r,
        int lightLoopInts,
        int shadowLimitInts,
        out (int R0, int R1, int R2, int R3) dirRes,
        out (int R0, int R1, int R2, int R3) punctualRes,
        out int drawDist,
        out bool perChannelMask)
    {
        dirRes = default;
        punctualRes = default;
        drawDist = 0;
        perChannelMask = false;

        if (!r.TrySkip((lightLoopInts + 14) * 4)) return false;
        if (!r.TryReadScalableIntSettingStrict(out dirRes)) return false;
        if (!r.TryReadScalableIntSettingStrict(out punctualRes)) return false;
        if (!r.TrySkipScalableSetting()) return false; // areaRes
        if (!r.TrySkip(shadowLimitInts * 4)) return false;
        if (!r.TryReadInt32(out drawDist) || drawDist < 0 || drawDist > 1_000_000) return false;
        if (!r.TryReadInt32(out int atlasW) || atlasW <= 0 || atlasW > 65536) return false;
        if (!r.TryReadInt32(out int atlasH) || atlasH <= 0 || atlasH > 65536) return false;
        if (!r.TrySkipScalableSetting()) return false; // transparentTextureResolution
        if (!r.TryReadAlignedBool(out perChannelMask)) return false;
        return true;
    }

    internal static bool TryDecodeHdrp17GlobalFrameSettings(ReadOnlySpan<byte> body, out ulong data1, out ulong data2)
    {
        data1 = 0;
        data2 = 0;
        byte[] pattern = Encoding.UTF8.GetBytes("RenderingPathFrameSettings");
        int idx = body.IndexOf(pattern);
        if (idx < 4) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(idx - 4, 4));
        if (len != pattern.Length) return false;

        var r = new SpanReader(body.Slice(idx + Align4(len)));
        if (!r.TrySkipAlignedString()) return false; // namespace
        if (!r.TrySkipAlignedString()) return false; // assembly
        if (!r.TryReadInt32(out int version) || version < 0) return false;
        if (!r.TryReadUInt64(out data1)) return false;
        if (!r.TryReadUInt64(out data2)) return false;
        return true;
    }

    internal static bool TryDecodeVolumeComponent(
        string componentType,
        ReadOnlySpan<byte> body,
        bool hasDisplayName,
        out LegacySrpVolumeComponentData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadAlignedBool(out bool active)) return false;
        string displayName = string.Empty;
        if (hasDisplayName && !r.TryReadAlignedString(out displayName)) return false;

        var floats = new Dictionary<string, float>(StringComparer.Ordinal);
        var ints = new Dictionary<string, int>(StringComparer.Ordinal);
        var bools = new Dictionary<string, bool>(StringComparer.Ordinal);
        var vectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var ptrs = new Dictionary<string, SerializedPPtrRef>(StringComparer.Ordinal);

        bool ok = componentType switch
        {
            "VisualEnvironment" => ReadIntParam(ref r, ints, "skyType") && ReadIntParam(ref r, ints, "skyAmbientMode"),
            "HDRISky" => ReadPPtrParam(ref r, ptrs, "hdriSky") && ReadFloatParam(ref r, floats, "rotation") && ReadFloatParam(ref r, floats, "exposure"),
            "GradientSky" => ReadColorParam(ref r, vectors, "top") && ReadColorParam(ref r, vectors, "middle") && ReadColorParam(ref r, vectors, "bottom") && ReadFloatParam(ref r, floats, "gradientDiffusion"),
            "Exposure" => ReadIntParam(ref r, ints, "mode") && ReadFloatParam(ref r, floats, "fixedExposure") && ReadFloatParam(ref r, floats, "compensation"),
            "Tonemapping" => ReadIntParam(ref r, ints, "mode"),
            "ExponentialFog" => ReadBoolParam(ref r, bools, "enabled") && ReadFloatParam(ref r, floats, "density") && ReadColorParam(ref r, vectors, "color"),
            "LinearFog" => ReadBoolParam(ref r, bools, "enabled") && ReadFloatParam(ref r, floats, "start") && ReadFloatParam(ref r, floats, "end") && ReadColorParam(ref r, vectors, "color"),
            "VolumetricFog" => ReadBoolParam(ref r, bools, "enabled") && ReadFloatParam(ref r, floats, "meanFreePath") && ReadFloatParam(ref r, floats, "baseHeight") && ReadFloatParam(ref r, floats, "maximumHeight"),
            "Bloom" => ReadFloatParam(ref r, floats, "threshold") && ReadFloatParam(ref r, floats, "intensity") && ReadFloatParam(ref r, floats, "scatter") && ReadColorParam(ref r, vectors, "tint"),
            "Vignette" => ReadColorParam(ref r, vectors, "color") && ReadFloatParam(ref r, floats, "intensity") && ReadFloatParam(ref r, floats, "smoothness") && ReadFloatParam(ref r, floats, "roundness") && ReadBoolParam(ref r, bools, "rounded"),
            "ColorAdjustments" => ReadFloatParam(ref r, floats, "postExposure") && ReadFloatParam(ref r, floats, "contrast") && ReadColorParam(ref r, vectors, "colorFilter") && ReadFloatParam(ref r, floats, "hueShift") && ReadFloatParam(ref r, floats, "saturation"),
            "WhiteBalance" => ReadFloatParam(ref r, floats, "temperature") && ReadFloatParam(ref r, floats, "tint"),
            "DepthOfField" => TryReadDepthOfFieldParams(ref r, hasDisplayName, floats, ints, bools),
            "MotionBlur" => TryReadMotionBlurParams(ref r, hasDisplayName, floats, ints, bools),
            "ChromaticAberration" => TryReadChromaticAberrationParams(ref r, hasDisplayName, floats, ints, ptrs),
            "FilmGrain" => TryReadFilmGrainParams(ref r, hasDisplayName, floats, ints, ptrs),
            "LensDistortion" => TryReadLensDistortionParams(ref r, hasDisplayName, floats, vectors),
            "SplitToning" => TryReadSplitToningParams(ref r, hasDisplayName, floats, vectors),
            "LiftGammaGain" => TryReadLiftGammaGainParams(ref r, hasDisplayName, vectors),
            "ShadowsMidtonesHighlights" => TryReadShadowsMidtonesHighlightsParams(ref r, hasDisplayName, floats, vectors),
            _ => false
        };

        if (!ok) return false;
        result = new LegacySrpVolumeComponentData(componentType, active, displayName, floats, ints, bools, vectors, ptrs);
        return true;
    }

    internal static LegacySrpVolumeComponentData DecodeVolumeComponent(string componentType, IDictionary fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        bool active = ReadBool(fields, "active", true);
        string displayName = fields["m_DisplayName"] as string ?? string.Empty;
        var floats = new Dictionary<string, float>(StringComparer.Ordinal);
        var ints = new Dictionary<string, int>(StringComparer.Ordinal);
        var bools = new Dictionary<string, bool>(StringComparer.Ordinal);
        var vectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var ptrs = new Dictionary<string, SerializedPPtrRef>(StringComparer.Ordinal);

        foreach (DictionaryEntry entry in fields)
        {
            if (entry.Key is not string key || entry.Value is not IDictionary param) continue;
            if (!param.Contains("m_OverrideState") || !ReadBool(param, "m_OverrideState", false)) continue;
            object? val = param["m_Value"];
            switch (val)
            {
                case float f when float.IsFinite(f): floats[key] = f; break;
                case int i: ints[key] = i; break;
                case bool b: bools[key] = b; break;
                case byte by when by <= 1: bools[key] = by != 0; break;
                case IDictionary sub when sub.Contains("m_PathID"):
                    if (TryReadPPtr(sub, out var ptr)) ptrs[key] = ptr;
                    break;
                case IDictionary sub when sub.Contains("r") || sub.Contains("x"):
                    vectors[key] = ReadVector4(sub);
                    break;
            }
        }

        return new LegacySrpVolumeComponentData(componentType, active, displayName, floats, ints, bools, vectors, ptrs);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void ReadOptionalShadowAndLightFields(
        ref SpanReader r,
        out int mainLightMode,
        out bool mainLightShadows,
        out int addLightMode,
        out int addLightLimit,
        out float shadowDist,
        out int cascadeCount,
        out float c2,
        out NumericsVector3 c4,
        out bool softShadows)
    {
        mainLightMode = 1;
        mainLightShadows = true;
        addLightMode = 2;
        addLightLimit = 4;
        shadowDist = 50f;
        cascadeCount = 1;
        c2 = 0.25f;
        c4 = new NumericsVector3(0.067f, 0.2f, 0.467f);
        softShadows = false;

        int saved = r.Position;
        if (r.Remaining >= 40
            && r.TryReadInt32(out int ml) && ml is 0 or 1 or 2
            && r.TryReadAlignedBool(out bool mls)
            && r.TryReadInt32(out int al) && al is 0 or 1 or 2
            && r.TryReadInt32(out int limit) && limit is >= 0 and <= 256
            && r.TryReadFloat(out float sd) && float.IsFinite(sd) && sd is >= 0f and <= 100000f
            && r.TryReadInt32(out int cc) && cc is 0 or 1 or 2 or 4
            && r.TryReadFloat(out float split2) && float.IsFinite(split2) && split2 is >= 0f and <= 1f
            && r.TryReadFloat(out float s4x) && r.TryReadFloat(out float s4y) && r.TryReadFloat(out float s4z)
            && float.IsFinite(s4x) && float.IsFinite(s4y) && float.IsFinite(s4z))
        {
            mainLightMode = ml;
            mainLightShadows = mls;
            addLightMode = al;
            addLightLimit = limit;
            shadowDist = sd;
            cascadeCount = cc switch { 0 => 1, 1 => 2, 2 => 4, _ => cc };
            c2 = split2;
            c4 = new NumericsVector3(s4x, s4y, s4z);
            if (r.Remaining >= 4 && r.TryReadAlignedBool(out bool ss))
            {
                softShadows = ss;
            }
        }
        else
        {
            r.Position = saved;
        }
    }

    private static bool TryReadDepthOfFieldParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, bool> bools)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + quality(8) + focusMode(8) + 5x MinFloat(12) + 4x ClampedInt/Float(16) + 3x 8B = 168B.
        if (!hasDisplayName && r.Remaining == 168)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "quality")
                && ReadIntParam(ref r, ints, "focusMode")
                && ReadMinFloatParam8(ref r, floats, "focusDistance")
                && ReadMinFloatParam8(ref r, floats, "nearFocusStart")
                && ReadMinFloatParam8(ref r, floats, "nearFocusEnd")
                && ReadMinFloatParam8(ref r, floats, "farFocusStart")
                && ReadMinFloatParam8(ref r, floats, "farFocusEnd")
                && ReadClampedIntParam8(ref r, ints, "m_NearSampleCount")
                && ReadClampedFloatParam8(ref r, floats, "m_NearMaxBlur")
                && ReadClampedIntParam8(ref r, ints, "m_FarSampleCount")
                && ReadClampedFloatParam8(ref r, floats, "m_FarMaxBlur")
                && ReadBoolParam(ref r, bools, "m_HighQualityFiltering")
                && ReadIntParam(ref r, ints, "m_Resolution")
                && ReadBoolParam(ref r, bools, "m_PhysicallyBased"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            bools.Clear();
        }

        // HDRP 12-17: quality(8) + focusMode(8) + focusDistance(8) + focusDistanceMode(8) + 4x focus ranges(8)
        // + near/far samples & blur(4*8) + resolution(8) + hqFiltering(8) + physicallyBased(8) + optional adaptive/limit/coC(3*8).
        if (r.Remaining >= 15 * 8)
        {
            if (ReadIntParam(ref r, ints, "quality")
                && ReadIntParam(ref r, ints, "focusMode")
                && ReadFloatParam(ref r, floats, "focusDistance")
                && ReadIntParam(ref r, ints, "focusDistanceMode")
                && ReadFloatParam(ref r, floats, "nearFocusStart")
                && ReadFloatParam(ref r, floats, "nearFocusEnd")
                && ReadFloatParam(ref r, floats, "farFocusStart")
                && ReadFloatParam(ref r, floats, "farFocusEnd")
                && ReadIntParam(ref r, ints, "m_NearSampleCount")
                && ReadFloatParam(ref r, floats, "m_NearMaxBlur")
                && ReadIntParam(ref r, ints, "m_FarSampleCount")
                && ReadFloatParam(ref r, floats, "m_FarMaxBlur")
                && ReadIntParam(ref r, ints, "m_Resolution")
                && ReadBoolParam(ref r, bools, "m_HighQualityFiltering")
                && ReadBoolParam(ref r, bools, "m_PhysicallyBased"))
            {
                if (r.Remaining >= 8 && !ReadFloatParam(ref r, floats, "m_AdaptiveSamplingWeight")) return false;
                if (r.Remaining >= 8 && !ReadBoolParam(ref r, bools, "m_LimitManualRangeNearBlur")) return false;
                if (r.Remaining >= 8 && !ReadBoolParam(ref r, bools, "coCStabilization")) return false;
                return r.Remaining == 0;
            }
        }
        return false;
    }

    private static bool TryReadMotionBlurParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, bool> bools)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + quality(8) + intensity(MinFloat 12) + 2x ClampedFloat(16) + bool(8) + enum(8) + 4x ClampedFloat(16) + MinInt(12) = 148B.
        if (!hasDisplayName && r.Remaining == 148)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "quality")
                && ReadMinFloatParam8(ref r, floats, "intensity")
                && ReadClampedFloatParam8(ref r, floats, "maximumVelocity")
                && ReadClampedFloatParam8(ref r, floats, "minimumVelocity")
                && ReadBoolParam(ref r, bools, "cameraMotionBlur")
                && ReadIntParam(ref r, ints, "specialCameraClampMode")
                && ReadClampedFloatParam8(ref r, floats, "cameraVelocityClamp")
                && ReadClampedFloatParam8(ref r, floats, "cameraTranslationVelocityClamp")
                && ReadClampedFloatParam8(ref r, floats, "cameraRotationVelocityClamp")
                && ReadClampedFloatParam8(ref r, floats, "depthComparisonExtent")
                && ReadMinIntParam8(ref r, ints, "m_SampleCount"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            bools.Clear();
        }

        // HDRP 12-17: 11x 8B params = 88B.
        if (r.Remaining == 11 * 8)
        {
            return ReadIntParam(ref r, ints, "quality")
                && ReadFloatParam(ref r, floats, "intensity")
                && ReadFloatParam(ref r, floats, "maximumVelocity")
                && ReadFloatParam(ref r, floats, "minimumVelocity")
                && ReadBoolParam(ref r, bools, "cameraMotionBlur")
                && ReadIntParam(ref r, ints, "specialCameraClampMode")
                && ReadFloatParam(ref r, floats, "cameraVelocityClamp")
                && ReadFloatParam(ref r, floats, "cameraTranslationVelocityClamp")
                && ReadFloatParam(ref r, floats, "cameraRotationVelocityClamp")
                && ReadFloatParam(ref r, floats, "depthComparisonExtent")
                && ReadIntParam(ref r, ints, "m_SampleCount");
        }
        return false;
    }

    private static bool TryReadChromaticAberrationParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, SerializedPPtrRef> ptrs)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + quality(8) + spectralLut(16) + intensity(ClampedFloat 16) + m_MaxSamples(ClampedInt 16) = 60B.
        if (!hasDisplayName && r.Remaining == 60)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "quality")
                && ReadPPtrParam(ref r, ptrs, "spectralLut")
                && ReadClampedFloatParam8(ref r, floats, "intensity")
                && ReadClampedIntParam8(ref r, ints, "m_MaxSamples"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            ptrs.Clear();
        }

        // HDRP 12-17: quality(8) + spectralLut(16) + intensity(8) + m_MaxSamples(8) = 40B.
        if (r.Remaining == 40)
        {
            return ReadIntParam(ref r, ints, "quality")
                && ReadPPtrParam(ref r, ptrs, "spectralLut")
                && ReadFloatParam(ref r, floats, "intensity")
                && ReadIntParam(ref r, ints, "m_MaxSamples");
        }
        return false;
    }

    private static bool TryReadFilmGrainParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, SerializedPPtrRef> ptrs)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + type(8) + intensity(ClampedFloat 16) + response(ClampedFloat 16) + texture(16) = 60B.
        if (!hasDisplayName && r.Remaining == 60)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "type")
                && ReadClampedFloatParam8(ref r, floats, "intensity")
                && ReadClampedFloatParam8(ref r, floats, "response")
                && ReadPPtrParam(ref r, ptrs, "texture"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            ptrs.Clear();
        }

        // HDRP 12-17: type(8) + intensity(8) + response(8) + texture(16) = 40B.
        if (r.Remaining == 40)
        {
            return ReadIntParam(ref r, ints, "type")
                && ReadFloatParam(ref r, floats, "intensity")
                && ReadFloatParam(ref r, floats, "response")
                && ReadPPtrParam(ref r, ptrs, "texture");
        }
        return false;
    }

    private static bool TryReadLensDistortionParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + 3x ClampedFloat(16) + center(Vec2 12) + scale(ClampedFloat 16) = 80B.
        if (!hasDisplayName && r.Remaining == 80)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadClampedFloatParam8(ref r, floats, "intensity")
                && ReadClampedFloatParam8(ref r, floats, "xMultiplier")
                && ReadClampedFloatParam8(ref r, floats, "yMultiplier")
                && ReadVector2Param(ref r, vectors, "center")
                && ReadClampedFloatParam8(ref r, floats, "scale"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            vectors.Clear();
        }

        // HDRP 12-17: 3x 8B + Vec2(12) + 8B = 44B.
        if (r.Remaining == 44)
        {
            return ReadFloatParam(ref r, floats, "intensity")
                && ReadFloatParam(ref r, floats, "xMultiplier")
                && ReadFloatParam(ref r, floats, "yMultiplier")
                && ReadVector2Param(ref r, vectors, "center")
                && ReadFloatParam(ref r, floats, "scale");
        }
        return false;
    }

    private static bool TryReadSplitToningParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + shadows(Color8 32) + highlights(Color8 32) + balance(ClampedFloat 16) = 84B.
        if (!hasDisplayName && r.Remaining == 84)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadColorParam8(ref r, vectors, "shadows")
                && ReadColorParam8(ref r, vectors, "highlights")
                && ReadClampedFloatParam8(ref r, floats, "balance"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            vectors.Clear();
        }

        // HDRP 12-17: shadows(20) + highlights(20) + balance(8) = 48B.
        if (r.Remaining == 48)
        {
            return ReadColorParam(ref r, vectors, "shadows")
                && ReadColorParam(ref r, vectors, "highlights")
                && ReadFloatParam(ref r, floats, "balance");
        }
        return false;
    }

    private static bool TryReadLiftGammaGainParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + 3x Vector4Parameter(20) = 64B.
        if (!hasDisplayName && r.Remaining == 64)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadColorParam(ref r, vectors, "lift")
                && ReadColorParam(ref r, vectors, "gamma")
                && ReadColorParam(ref r, vectors, "gain"))
            {
                return true;
            }
            r.Position = start;
            vectors.Clear();
        }

        return ReadColorParam(ref r, vectors, "lift")
            && ReadColorParam(ref r, vectors, "gamma")
            && ReadColorParam(ref r, vectors, "gain");
    }

    private static bool TryReadShadowsMidtonesHighlightsParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        // HDRP 10 (Unity 2020.3): m_AdvancedMode(4) + 3x Vector4Parameter(20) + 4x MinFloat(12) = 112B.
        if (!hasDisplayName && r.Remaining == 112)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadColorParam(ref r, vectors, "shadows")
                && ReadColorParam(ref r, vectors, "midtones")
                && ReadColorParam(ref r, vectors, "highlights")
                && ReadMinFloatParam8(ref r, floats, "shadowsStart")
                && ReadMinFloatParam8(ref r, floats, "shadowsEnd")
                && ReadMinFloatParam8(ref r, floats, "highlightsStart")
                && ReadMinFloatParam8(ref r, floats, "highlightsEnd"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            vectors.Clear();
        }

        return ReadColorParam(ref r, vectors, "shadows")
            && ReadColorParam(ref r, vectors, "midtones")
            && ReadColorParam(ref r, vectors, "highlights")
            && ReadFloatParam(ref r, floats, "shadowsStart")
            && ReadFloatParam(ref r, floats, "shadowsEnd")
            && ReadFloatParam(ref r, floats, "highlightsStart")
            && ReadFloatParam(ref r, floats, "highlightsEnd");
    }

    private static bool ReadFloatParam(ref SpanReader r, Dictionary<string, float> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadFloat(out float val) || !float.IsFinite(val)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadMinFloatParam8(ref SpanReader r, Dictionary<string, float> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadFloat(out float val) || !float.IsFinite(val)) return false;
        if (!r.TryReadFloat(out float minVal) || !float.IsFinite(minVal)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadClampedFloatParam8(ref SpanReader r, Dictionary<string, float> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadFloat(out float val) || !float.IsFinite(val)) return false;
        if (!r.TryReadFloat(out float minVal) || !r.TryReadFloat(out float maxVal) || !float.IsFinite(minVal) || !float.IsFinite(maxVal)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadIntParam(ref SpanReader r, Dictionary<string, int> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadInt32(out int val)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadMinIntParam8(ref SpanReader r, Dictionary<string, int> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadInt32(out int val) || !r.TryReadInt32(out _)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadClampedIntParam8(ref SpanReader r, Dictionary<string, int> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadInt32(out int val) || !r.TryReadInt32(out _) || !r.TryReadInt32(out _)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadBoolParam(ref SpanReader r, Dictionary<string, bool> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadAlignedBool(out bool val)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadVector2Param(ref SpanReader r, Dictionary<string, NumericsVector4> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadFloat(out float x) || !r.TryReadFloat(out float y)) return false;
        if (!float.IsFinite(x) || !float.IsFinite(y)) return false;
        if (ov) dst[name] = new NumericsVector4(x, y, 0f, 0f);
        return true;
    }

    private static bool ReadColorParam(ref SpanReader r, Dictionary<string, NumericsVector4> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov)) return false;
        if (!r.TryReadFloat(out float x) || !r.TryReadFloat(out float y) || !r.TryReadFloat(out float z) || !r.TryReadFloat(out float w)) return false;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w)) return false;
        if (ov) dst[name] = new NumericsVector4(x, y, z, w);
        return true;
    }

    private static bool ReadColorParam8(ref SpanReader r, Dictionary<string, NumericsVector4> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov)) return false;
        if (!r.TryReadFloat(out float x) || !r.TryReadFloat(out float y) || !r.TryReadFloat(out float z) || !r.TryReadFloat(out float w)) return false;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w)) return false;
        if (!r.TryReadAlignedBool(out _) || !r.TryReadAlignedBool(out _) || !r.TryReadAlignedBool(out _)) return false; // hdr, showAlpha, showEyeDropper
        if (ov) dst[name] = new NumericsVector4(x, y, z, w);
        return true;
    }

    private static bool ReadPPtrParam(ref SpanReader r, Dictionary<string, SerializedPPtrRef> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadPPtr(out var ptr)) return false;
        if (ov) dst[name] = ptr;
        return true;
    }

    private static bool IsValidMsaa(int msaa) => msaa is 1 or 2 or 4 or 8;
    private static bool IsValidRenderScale(float s) => float.IsFinite(s) && s is >= 0.05f and <= 4f;
    private static int Align4(int len) => (len + 3) & ~3;

    private static bool ReadBool(IDictionary d, string key, bool fallback) =>
        d.Contains(key) ? d[key] switch { bool b => b, byte by => by != 0, int i => i != 0, _ => fallback } : fallback;

    private static int ReadInt(IDictionary d, string key, int fallback) =>
        d.Contains(key) ? d[key] switch { int i => i, uint u => (int)u, byte b => b, _ => fallback } : fallback;

    private static float ReadFloat(IDictionary d, string key, float fallback) =>
        d.Contains(key) ? d[key] switch { float f => f, int i => i, double db => (float)db, _ => fallback } : fallback;

    private static uint ReadLayerMask(IDictionary d, string key, uint fallback)
    {
        if (!d.Contains(key)) return fallback;
        return d[key] switch
        {
            uint u => u,
            int i => unchecked((uint)i),
            IDictionary sub when sub.Contains("m_Bits") => sub["m_Bits"] switch { uint u => u, int i => unchecked((uint)i), _ => fallback },
            _ => fallback
        };
    }

    private static NumericsVector3 ReadVector3(IDictionary d, string key, NumericsVector3 fallback) =>
        d.Contains(key) && d[key] is IDictionary sub
            ? new NumericsVector3(ReadFloat(sub, "x", fallback.X), ReadFloat(sub, "y", fallback.Y), ReadFloat(sub, "z", fallback.Z))
            : fallback;

    private static NumericsVector4 ReadVector4(IDictionary sub) => new(
        sub.Contains("r") ? ReadFloat(sub, "r", 0f) : ReadFloat(sub, "x", 0f),
        sub.Contains("g") ? ReadFloat(sub, "g", 0f) : ReadFloat(sub, "y", 0f),
        sub.Contains("b") ? ReadFloat(sub, "b", 0f) : ReadFloat(sub, "z", 0f),
        sub.Contains("a") ? ReadFloat(sub, "a", 1f) : ReadFloat(sub, "w", 1f));

    private static bool TryReadPPtr(IDictionary d, string key, out SerializedPPtrRef ptr)
    {
        ptr = default;
        return d.Contains(key) && d[key] is IDictionary sub && TryReadPPtr(sub, out ptr);
    }

    private static bool TryReadPPtr(IDictionary sub, out SerializedPPtrRef ptr)
    {
        ptr = default;
        if (!sub.Contains("m_FileID") || !sub.Contains("m_PathID")) return false;
        int fid = ReadInt(sub, "m_FileID", 0);
        long pid = sub["m_PathID"] switch { long l => l, int i => i, ulong ul => unchecked((long)ul), _ => 0L };
        ptr = new SerializedPPtrRef(fid, pid);
        return true;
    }

    private static IReadOnlyList<SerializedPPtrRef> ReadPPtrList(IDictionary d, string key)
    {
        if (!d.Contains(key) || d[key] is not IList list || list.Count == 0)
        {
            return Array.Empty<SerializedPPtrRef>();
        }
        var result = new List<SerializedPPtrRef>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is IDictionary sub && TryReadPPtr(sub, out var ptr))
            {
                result.Add(ptr);
            }
        }
        return result;
    }

    private ref struct SpanReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position;
        public readonly int Remaining => _data.Length - Position;

        public bool TrySkip(int count)
        {
            if (count < 0 || count > Remaining) return false;
            Position += count;
            return true;
        }

        public bool TryReadInt32(out int value)
        {
            if (Remaining < 4) { value = 0; return false; }
            value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            if (Remaining < 4) { value = 0; return false; }
            value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return true;
        }

        public bool TryReadUInt64(out ulong value)
        {
            if (Remaining < 8) { value = 0; return false; }
            value = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(Position, 8));
            Position += 8;
            return true;
        }

        public bool TryReadFloat(out float value)
        {
            if (!TryReadInt32(out int bits)) { value = 0f; return false; }
            value = BitConverter.Int32BitsToSingle(bits);
            return true;
        }

        public bool TryReadAlignedBool(out bool value)
        {
            if (Remaining < 4) { value = false; return false; }
            byte b = _data[Position];
            Position += 4;
            if (b > 1) { value = false; return false; }
            value = b != 0;
            return true;
        }

        public bool TryReadPPtr(out SerializedPPtrRef ptr)
        {
            if (Remaining < 12) { ptr = default; return false; }
            int fid = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
            long pid = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(Position + 4, 8));
            Position += 12;
            ptr = new SerializedPPtrRef(fid, pid);
            return true;
        }

        public bool TrySkipAlignedString()
        {
            if (!TryReadInt32(out int len) || len < 0 || len > Remaining) return false;
            int aligned = Align4(len);
            if (aligned > Remaining) return false;
            Position += aligned;
            return true;
        }

        public bool TryReadAlignedString(out string value)
        {
            value = string.Empty;
            if (!TryReadInt32(out int len) || len < 0 || len > Remaining) return false;
            int aligned = Align4(len);
            if (aligned > Remaining) return false;
            value = len == 0 ? string.Empty : Encoding.UTF8.GetString(_data.Slice(Position, len));
            Position += aligned;
            return true;
        }

        public bool TrySkipStringList()
        {
            if (!TryReadInt32(out int count) || count < 0 || (long)count * 4 > Remaining) return false;
            for (int i = 0; i < count; i++)
            {
                if (!TrySkipAlignedString()) return false;
            }
            return true;
        }

        public bool TrySkipPPtrList()
        {
            if (!TryReadInt32(out int count) || count < 0 || (long)count * 12 > Remaining) return false;
            Position += count * 12;
            return true;
        }

        public bool TrySkipScalableSetting()
        {
            if (!TryReadInt32(out int count) || count < 0 || (long)count * 4 > Remaining) return false;
            Position += count * 4;
            return TrySkipAlignedString();
        }

        public bool TryReadScalableIntSettingStrict(out (int R0, int R1, int R2, int R3) res)
        {
            res = (256, 512, 1024, 2048);
            if (!TryReadInt32(out int count) || count is <= 0 or > 16 || (long)count * 4 > Remaining) return false;
            int r0 = 256, r1 = 512, r2 = 1024, r3 = 2048;
            for (int i = 0; i < count; i++)
            {
                int v = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
                Position += 4;
                if (v is <= 0 or > 65536) return false;
                switch (i)
                {
                    case 0: r0 = v; break;
                    case 1: r1 = v; break;
                    case 2: r2 = v; break;
                    case 3: r3 = v; break;
                }
            }
            if (!TryReadInt32(out int idLen) || idLen is < 0 or > 256) return false;
            int aligned = Align4(idLen);
            if (aligned > Remaining) return false;
            Position += aligned;
            res = (r0, r1, r2, r3);
            return true;
        }

        public bool TryReadScalableIntSetting(out (int R0, int R1, int R2, int R3) res)
        {
            res = (256, 512, 1024, 2048);
            if (!TryReadInt32(out int count) || count < 0 || (long)count * 4 > Remaining) return false;
            int r0 = 256, r1 = 512, r2 = 1024, r3 = 2048;
            for (int i = 0; i < count; i++)
            {
                int v = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
                Position += 4;
                if (v <= 0) continue;
                switch (i)
                {
                    case 0: r0 = v; break;
                    case 1: r1 = v; break;
                    case 2: r2 = v; break;
                    case 3: r3 = v; break;
                }
            }
            if (!TrySkipAlignedString()) return false;
            res = (r0, r1, r2, r3);
            return true;
        }
    }
}
