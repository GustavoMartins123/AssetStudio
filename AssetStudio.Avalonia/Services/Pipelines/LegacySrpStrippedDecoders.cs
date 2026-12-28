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
    IReadOnlyList<SerializedPPtrRef> Renderers)
{
    internal float CascadeBorder { get; init; } = 0.1f;
    internal int MainLightShadowmapResolution { get; init; } = 2048;
    internal int AdditionalLightsShadowmapResolution { get; init; } = 2048;
    internal bool SupportsSoftShadows => SoftShadowsSupported;
    internal int SoftShadowQuality { get; init; }
}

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
    int ColorGradingMode,
    bool UseRenderingLayers = false)
{
    internal float CascadeBorder { get; init; } = 0.1f;
    internal int MainLightShadowmapResolution { get; init; } = 2048;
    internal int AdditionalLightsShadowmapResolution { get; init; } = 2048;
    internal bool SupportsSoftShadows => SoftShadowsSupported;
    internal int SoftShadowQuality { get; init; }
}

internal readonly record struct LegacyForwardRendererData(
    uint OpaqueLayerMask,
    uint TransparentLayerMask,
    SerializedPPtrRef PostProcessData,
    IReadOnlyList<SerializedPPtrRef> RendererFeatures,
    bool StencilOverride,
    int StencilReference,
    int RenderingMode,
    long[]? RendererFeatureMap = null,
    bool AccurateGbufferNormals = false,
    bool IntermediateTextureMode = false);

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
        HdrpGeneration: Generation,
        SupportedLitShaderMode: SupportedLitShaderMode is >= 0 and <= 2 ? SupportedLitShaderMode : 2,
        Provenance: SupportedLitShaderMode is >= 0 and <= 2 ? SettingProvenance.SerializedProven : SettingProvenance.Inferred);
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
    internal const string Lwrp4PipelineAssetTypeHash = "3E345838D555E3F0F0A651F8C577CD84";
    internal const string Urp7PipelineAssetTypeHash = "FB93800B272EE6696831D5369FB47136";
    internal const string Urp7ForwardRendererDataTypeHash = "EB229C6D50B852C329BEE0DF4153EF20";
    internal const string Urp12PipelineAssetTypeHash = "EEB534477C9209613DF8DA546E26A589";
    internal const string Urp12UniversalRendererDataTypeHash = "2206289EAE319146878EA3BF89F1912F";
    internal const string Urp12DecalRendererFeatureTypeHash = "8F9A278C3710899BD5D8C5A557B2A926";
    internal const string Urp12SsaoFeatureTypeHash = "5633B0BF7433CACD0DFFCDA42B1D4A3F";
    internal const string Urp17PipelineAssetTypeHash = "F9A8895200533849355F694993C06657";
    internal const string Urp17UniversalRendererDataTypeHash = "11BFD8E114B0CEE733BD68200B989B01";
    internal const string Urp17_7PipelineAssetTypeHash = "F849990D85DA377173FF608C40887018";
    internal const string Urp17_7UniversalLightDataTypeHash = "4A026ECAE3ABE6CF1BED72E39F38B01D";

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
            if (minor >= 7) return (17, 7);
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

    // LWRP (2018.4 - 2019.2)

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

        bool isLayoutAHash = string.Equals(typeHashHex, LwrpPipelineAssetTypeHash, StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeHashHex, Lwrp4PipelineAssetTypeHash, StringComparison.OrdinalIgnoreCase);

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

        int afterDownsampling = r.Position;
        bool terrainHoles = true;
        bool supportsHdr = false;
        int msaa = 1;
        float renderScale = 1f;
        bool matchedCore = false;

        // Variant A1 (LWRP 5.x with m_SupportsTerrainHoles): terrainHoles, supportsHdr, renderScale, msaa.
        if (r.TryReadAlignedBool(out bool th1)
            && r.TryReadAlignedBool(out bool hdr1)
            && r.TryReadFloat(out float rs1) && IsValidRenderScale(rs1)
            && r.TryReadInt32(out int msaa1) && IsValidMsaa(msaa1))
        {
            terrainHoles = th1;
            supportsHdr = hdr1;
            renderScale = rs1;
            msaa = msaa1;
            matchedCore = true;
        }

        // Variant A2 (real LWRP 4.x / Unity 2018.4, hash 3E345838D555E3F0F0A651F8C577CD84): supportsHdr, msaa, renderScale.
        if (!matchedCore)
        {
            r.Position = afterDownsampling;
            if (r.TryReadAlignedBool(out bool hdr2)
                && r.TryReadInt32(out int msaa2) && IsValidMsaa(msaa2)
                && r.TryReadFloat(out float rs2) && IsValidRenderScale(rs2))
            {
                supportsHdr = hdr2;
                msaa = msaa2;
                renderScale = rs2;
                matchedCore = true;
            }
        }

        // Variant A3 (LWRP 4.x/5.x without m_SupportsTerrainHoles): supportsHdr, renderScale, msaa.
        if (!matchedCore)
        {
            r.Position = afterDownsampling;
            if (r.TryReadAlignedBool(out bool hdr3)
                && r.TryReadFloat(out float rs3) && IsValidRenderScale(rs3)
                && r.TryReadInt32(out int msaa3) && IsValidMsaa(msaa3))
            {
                supportsHdr = hdr3;
                renderScale = rs3;
                msaa = msaa3;
                matchedCore = true;
            }
        }

        if (!matchedCore) return false;

        ReadOptionalShadowAndLightFields(ref r, out int mainLightMode, out bool mainLightShadows, out int addLightMode,
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows,
            out float cascadeBorder, out int mainLightShadowRes, out int addLightShadowRes, out int softShadowQuality);

        result = new LightweightPipelineAssetData(
            version, supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows,
            reqDepth, reqOpaque, downsampling, terrainHoles,
            RendererType: 0, Renderers: Array.Empty<SerializedPPtrRef>())
        {
            CascadeBorder = cascadeBorder,
            MainLightShadowmapResolution = mainLightShadowRes,
            AdditionalLightsShadowmapResolution = addLightShadowRes,
            SoftShadowQuality = softShadowQuality
        };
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
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows,
            out float cascadeBorder, out int mainLightShadowRes, out int addLightShadowRes, out int softShadowQuality);

        var renderers = rendererPtr.IsNull ? Array.Empty<SerializedPPtrRef>() : new[] { rendererPtr };
        result = new LightweightPipelineAssetData(
            version, supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows,
            reqDepth, reqOpaque, downsampling, SupportsTerrainHoles: true,
            rendererType, renderers)
        {
            CascadeBorder = cascadeBorder,
            MainLightShadowmapResolution = mainLightShadowRes,
            AdditionalLightsShadowmapResolution = addLightShadowRes,
            SoftShadowQuality = softShadowQuality
        };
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
            AdditionalLightsRenderingMode: ReadInt(fields, "m_AdditionalLightsRenderingMode", 1),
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
            Renderers: renderers)
        {
            CascadeBorder = ReadFloat(fields, "m_CascadeBorder", 0.1f),
            MainLightShadowmapResolution = ReadInt(fields, "m_MainLightShadowmapResolution", 2048),
            AdditionalLightsShadowmapResolution = ReadInt(fields, "m_AdditionalLightsShadowmapResolution", 2048),
            SoftShadowQuality = ReadInt(fields, "m_SoftShadowQuality", 0)
        };
        return true;
    }

    // URP 7 / 8 / 9 (2019.3 - 2019.4)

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
        if (TryDecodeUrpPipelineAssetWithMigrationHeaderCore(body, hasShadowMigrationPendingFlag: false, out result))
        {
            return true;
        }

        // Real Unity 7000.0 URP 17.7 inserts aligned bool m_ShadowSettingsMigrationPending between k_AssetPreviousVersion and m_RendererType.
        return TryDecodeUrpPipelineAssetWithMigrationHeaderCore(body, hasShadowMigrationPendingFlag: true, out result);
    }

    private static bool TryDecodeUrpPipelineAssetWithMigrationHeaderCore(
        ReadOnlySpan<byte> body,
        bool hasShadowMigrationPendingFlag,
        out LegacyUrpPipelineAssetData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int version) || version is < 4 or > 20) return false;
        if (!r.TryReadInt32(out int prevVersion) || prevVersion is < 0 or > 20) return false;
        if (hasShadowMigrationPendingFlag && !r.TryReadAlignedBool(out _)) return false;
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
        int postListStart = r.Position;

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
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows,
            out float cascadeBorder, out int mainLightShadowRes, out int addLightShadowRes, out int softShadowQuality);

        int colorGradingMode = ReadOptionalUrpColorGradingMode(ref r);
        bool useRenderingLayers = ReadOptionalUrpUseRenderingLayers(body, version, postListStart + 100);

        result = new LegacyUrpPipelineAssetData(
            version, renderers, defaultIdx, reqDepth, reqOpaque, downsampling, terrainHoles,
            supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows, colorGradingMode, useRenderingLayers)
        {
            CascadeBorder = cascadeBorder,
            MainLightShadowmapResolution = mainLightShadowRes,
            AdditionalLightsShadowmapResolution = addLightShadowRes,
            SoftShadowQuality = softShadowQuality
        };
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
        int postListStart = r.Position;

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
            out int addLightLimit, out float shadowDist, out int cascadeCount, out float c2, out var c4, out bool softShadows,
            out float cascadeBorder, out int mainLightShadowRes, out int addLightShadowRes, out int softShadowQuality);

        int colorGradingMode = ReadOptionalUrpColorGradingMode(ref r);
        bool useRenderingLayers = ReadOptionalUrpUseRenderingLayers(body, version, postListStart + 100);

        result = new LegacyUrpPipelineAssetData(
            version, renderers, defaultIdx, reqDepth, reqOpaque, downsampling, terrainHoles,
            supportsHdr, msaa, renderScale,
            mainLightMode, mainLightShadows, addLightMode, addLightLimit,
            shadowDist, cascadeCount, c2, c4, softShadows, colorGradingMode, useRenderingLayers)
        {
            CascadeBorder = cascadeBorder,
            MainLightShadowmapResolution = mainLightShadowRes,
            AdditionalLightsShadowmapResolution = addLightShadowRes,
            SoftShadowQuality = softShadowQuality
        };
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

        var activeSplits = cascadeCount == 3
            ? ReadVector3(fields, "m_Cascade3Split", new NumericsVector3(float.NaN, float.NaN, 0f))
            : ReadVector3(fields, "m_Cascade4Split", new NumericsVector3(0.067f, 0.2f, 0.467f));
        if (cascadeCount == 3 && !(activeSplits.X > 0f && activeSplits.X < activeSplits.Y && activeSplits.Y < 1f))
        {
            result = default;
            return false;
        }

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
            AdditionalLightsRenderingMode: ReadInt(fields, "m_AdditionalLightsRenderingMode", 1),
            AdditionalLightsPerObjectLimit: ReadInt(fields, "m_AdditionalLightsPerObjectLimit", 4),
            ShadowDistance: ReadFloat(fields, "m_ShadowDistance", 50f),
            CascadeCount: cascadeCount,
            Cascade2Split: ReadFloat(fields, "m_Cascade2Split", 0.25f),
            Cascade4Split: activeSplits,
            SoftShadowsSupported: ReadBool(fields, "m_SoftShadowsSupported", false),
            ColorGradingMode: ReadInt(fields, "m_ColorGradingMode", 0),
            UseRenderingLayers: ReadBool(fields, "m_UseRenderingLayers", ReadBool(fields, "m_SupportsLightLayers", false)))
        {
            CascadeBorder = ReadFloat(fields, "m_CascadeBorder", 0.1f),
            MainLightShadowmapResolution = ReadInt(fields, "m_MainLightShadowmapResolution", 2048),
            AdditionalLightsShadowmapResolution = ReadInt(fields, "m_AdditionalLightsShadowmapResolution", 2048),
            SoftShadowQuality = ReadInt(fields, "m_SoftShadowQuality", 0)
        };
        return true;
    }

    internal static bool TryDecodeLegacyForwardRendererData(ReadOnlySpan<byte> body, out LegacyForwardRendererData result)
    {
        result = default;

        // 1. Real URP 12-17 UniversalRendererData:
        //    - URP 12 (12B: debugShaders 1 PPtr)
        //    - URP 14 (24B: debugShaders 2 PPtrs)
        //    - URP 17.0+ (108B: debugShaders 2 PPtrs + probeVolumeResources 7 PPtrs, or 96B/120B variants)
        foreach (int prefixBytes in new[] { 108, 12, 24, 96, 120 })
        {
            if (TryDecodeSerializedUniversalRendererData(body, prefixBytes, out result))
            {
                return true;
            }
        }

        // 2. Real URP 7-10 ForwardRendererData (m_RendererFeatures + m_RendererFeatureMap + postProcessData + ShaderResources + masks + StencilStateData + shadowTransparentReceive).
        if (TryDecodeSerializedForwardRendererData(body, out result))
        {
            return true;
        }

        // 3. Compact ForwardRendererData / ScriptableRendererData layout.
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int featureCount) || featureCount < 0) return false;
        if ((long)featureCount * 12 > r.Remaining) return false;

        var features = new List<SerializedPPtrRef>(featureCount);
        for (int i = 0; i < featureCount; i++)
        {
            if (!r.TryReadPPtr(out var ptr)) return false;
            features.Add(ptr);
        }

        // Optional m_RendererFeatureMap (int64[])
        long[]? featureMap = null;
        if (r.Remaining >= 4)
        {
            int saved = r.Position;
            if (r.TryReadInt32(out int mapCount) && mapCount == featureCount && (long)mapCount * 8 <= r.Remaining)
            {
                featureMap = new long[mapCount];
                for (int i = 0; i < mapCount; i++)
                {
                    if (!r.TryReadInt64(out featureMap[i]))
                    {
                        featureMap = null;
                        r.Position = saved;
                        break;
                    }
                }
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

        result = new LegacyForwardRendererData(opaqueMask, transparentMask, postProcessData, features, stencilOverride, stencilRef, renderingMode, featureMap);
        return true;
    }

    private static bool TryDecodeSerializedForwardRendererData(ReadOnlySpan<byte> body, out LegacyForwardRendererData result)
    {
        result = default;
        var r = new SpanReader(body);
        if (!r.TryReadInt32(out int featureCount) || featureCount < 0) return false;
        if ((long)featureCount * 12 + 4 > r.Remaining) return false;

        var features = new List<SerializedPPtrRef>(featureCount);
        for (int i = 0; i < featureCount; i++)
        {
            if (!r.TryReadPPtr(out var ptr) || ptr.FileId < 0) return false;
            features.Add(ptr);
        }

        if (!r.TryReadInt32(out int mapCount) || mapCount != featureCount || (long)mapCount * 8 > r.Remaining) return false;
        var featureMap = new long[mapCount];
        for (int i = 0; i < mapCount; i++)
        {
            if (!r.TryReadInt64(out featureMap[i])) return false;
        }

        // Real URP 7.x ForwardRendererData after m_RendererFeatureMap:
        // postProcessData(12B) + ShaderResources (5..11 PPtrs = 60..132B) + optional m_AssetVersion(4B)
        // + m_OpaqueLayerMask(4B) + m_TransparentLayerMask(4B) + m_DefaultStencilState(24B) + m_ShadowTransparentReceive(4B).
        if (r.Remaining < 12 + 5 * 12 + 36) return false;
        if (!r.TryReadPPtr(out var postProcessData) || postProcessData.FileId < 0) return false;

        int tailLen = r.Remaining;
        int shaderPtrBlock = tailLen - 36;
        if (shaderPtrBlock < 5 * 12 || shaderPtrBlock % 12 != 0)
        {
            return false;
        }

        int shaderCount = shaderPtrBlock / 12;
        for (int i = 0; i < shaderCount; i++)
        {
            if (!r.TryReadPPtr(out var sp) || sp.FileId < 0) return false;
        }

        if (!r.TryReadUInt32(out uint opaqueMask)) return false;
        if (!r.TryReadUInt32(out uint transparentMask)) return false;
        if (!TryReadValidatedStencilStateData(ref r, out bool stencilOverride, out int stencilRef)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // m_ShadowTransparentReceive
        if (r.Remaining != 0) return false;

        result = new LegacyForwardRendererData(opaqueMask, transparentMask, postProcessData, features, stencilOverride, stencilRef, RenderingMode: 0, featureMap);
        return true;
    }

    private static bool TryDecodeSerializedUniversalRendererData(
        ReadOnlySpan<byte> body,
        int prefixBytes,
        out LegacyForwardRendererData result)
    {
        result = default;
        if (body.Length < prefixBytes + 64) return false;

        var r = new SpanReader(body);
        for (int i = 0; i < prefixBytes / 12; i++)
        {
            if (!r.TryReadPPtr(out var hdrPtr) || hdrPtr.FileId < 0) return false;
        }

        if (!r.TryReadInt32(out int featureCount) || featureCount < 0) return false;
        if ((long)featureCount * 12 + 4 > r.Remaining) return false;

        var features = new List<SerializedPPtrRef>(featureCount);
        for (int i = 0; i < featureCount; i++)
        {
            if (!r.TryReadPPtr(out var ptr) || ptr.FileId < 0) return false;
            features.Add(ptr);
        }

        if (!r.TryReadInt32(out int mapCount) || mapCount != featureCount || (long)mapCount * 8 > r.Remaining) return false;
        var featureMap = new long[mapCount];
        for (int i = 0; i < mapCount; i++)
        {
            if (!r.TryReadInt64(out featureMap[i])) return false;
        }

        if (!r.TryReadAlignedBool(out _)) return false; // m_UseNativeRenderPass
        // URP 12-14: postProcessData(12), xrSystemData(12), ShaderResources...
        // URP 17.0+: xrSystemData(12), postProcessData(12), m_AssetVersion...
        if (!r.TryReadPPtr(out var ptrA) || ptrA.FileId < 0) return false;
        SerializedPPtrRef postProcessData = ptrA;
        if (prefixBytes >= 96 && r.Remaining >= 12 && r.TryReadPPtr(out var ptrB) && ptrB.FileId >= 0)
        {
            postProcessData = ptrB;
        }

        // Tail sizes after m_ShadowTransparentReceive:
        // - URP 12 (28B): m_RenderingMode, m_DepthPrimingMode, m_CopyDepthMode, m_AccurateGbufferNormals, m_ClusteredRendering, m_TileSize, m_IntermediateTextureMode
        // - URP 14 (20B): m_RenderingMode, m_DepthPrimingMode, m_CopyDepthMode, m_AccurateGbufferNormals, m_IntermediateTextureMode
        // - URP 17 (28B): m_RenderingMode, m_DepthPrimingMode, m_CopyDepthMode, m_DepthAttachmentFormat, m_DepthTextureFormat, m_AccurateGbufferNormals, m_IntermediateTextureMode
        // - URP 17.7 (36B + 4B m_PrepassLayerMask): adds m_PrepassLayerMask before m_OpaqueLayerMask, m_ShadowmapStencil before m_AccurateGbufferNormals, m_TileOnlyMode at end.
        int afterPostProcess = r.Position;
        foreach (int prepassExtra in new[] { 0, 4 })
        {
            foreach (int modeTailBytes in new[] { 28, 36, 20, 32, 24, 40 })
            {
                int assetVerPos = body.Length - (modeTailBytes + 40 + prepassExtra);
                if (assetVerPos < afterPostProcess) continue;
                if ((assetVerPos - afterPostProcess) % 4 != 0) continue;

                r.Position = assetVerPos;
                if (!r.TryReadInt32(out int assetVer) || assetVer is < 1 or > 20) continue;
                if (prepassExtra == 4 && !r.TryReadUInt32(out _)) continue; // m_PrepassLayerMask
                if (!r.TryReadUInt32(out uint opaqueMask)) continue;
                if (!r.TryReadUInt32(out uint transparentMask)) continue;
                if (!TryReadValidatedStencilStateData(ref r, out bool stencilOverride, out int stencilRef)) continue;
                if (!r.TryReadAlignedBool(out _)) continue; // m_ShadowTransparentReceive
                if (!r.TryReadInt32(out int renderingMode) || renderingMode is < 0 or > 3) continue;
                if (!r.TryReadInt32(out int depthPriming) || depthPriming is < 0 or > 2) continue;
                if (!r.TryReadInt32(out int copyDepth) || copyDepth is < 0 or > 2) continue;
                // URP 12/14: m_AccurateGbufferNormals immediately; URP 17.0: +8B depth formats; URP 17.7: +8B depth formats +4B m_ShadowmapStencil.
                int afterCopyDepth = r.Position;
                bool accurateGbufferNormals = false;
                bool intermediateTextureMode = false;
                bool validTail = r.TryReadAlignedBool(out accurateGbufferNormals);
                if (!validTail)
                {
                    r.Position = afterCopyDepth;
                    validTail = r.TrySkip(8) && r.TryReadAlignedBool(out accurateGbufferNormals);
                }
                if (!validTail)
                {
                    r.Position = afterCopyDepth;
                    validTail = r.TrySkip(8) && r.TryReadAlignedBool(out _) && r.TryReadAlignedBool(out accurateGbufferNormals);
                }
                if (!validTail) continue;
                if (r.Remaining >= 4)
                {
                    int savedBeforeInt = r.Position;
                    if (r.TryReadInt32(out int rawInt) && rawInt is 0 or 1)
                        intermediateTextureMode = rawInt != 0;
                    else
                        r.Position = savedBeforeInt;
                }

                result = new LegacyForwardRendererData(
                    opaqueMask, transparentMask, postProcessData, features, stencilOverride, stencilRef, renderingMode,
                    featureMap, accurateGbufferNormals, intermediateTextureMode);
                return true;
            }
        }

        return false;
    }

    private static bool TryReadValidatedStencilStateData(ref SpanReader r, out bool overrideStencil, out int stencilRef)
    {
        overrideStencil = false;
        stencilRef = 0;
        if (!r.TryReadAlignedBool(out overrideStencil)) return false;
        if (!r.TryReadInt32(out stencilRef) || stencilRef is < 0 or > 255) return false;
        if (!r.TryReadInt32(out int comp) || comp is < 0 or > 8) return false;
        if (!r.TryReadInt32(out int passOp) || passOp is < 0 or > 7) return false;
        if (!r.TryReadInt32(out int failOp) || failOp is < 0 or > 7) return false;
        if (!r.TryReadInt32(out int zFailOp) || zFailOp is < 0 or > 7) return false;
        return true;
    }

    internal static bool TryDecodeUrpDecalRendererFeature(
        ReadOnlySpan<byte> body,
        out bool active,
        out int technique,
        out float maxDrawDistance,
        out bool decalLayers,
        out int dBufferSurfaceData,
        out int screenSpaceNormalBlend)
    {
        active = false;
        technique = 0;
        maxDrawDistance = 1000f;
        decalLayers = false;
        dBufferSurfaceData = 0;
        screenSpaceNormalBlend = 0;
        if (body.Length is < 24 or > 128) return false;

        var r = new SpanReader(body);
        if (!r.TryReadAlignedBool(out active)) return false;
        if (!r.TryReadInt32(out technique) || technique is < 0 or > 2) return false;
        if (!r.TryReadFloat(out maxDrawDistance) || !float.IsFinite(maxDrawDistance) || maxDrawDistance < 0f) return false;

        int afterDist = r.Position;
        // Real URP 12.x (48B, hash 8F9A278C3710899BD5D8C5A557B2A926): NO decalLayers bool ->
        // dBuffer.surfaceData(4), screenSpace.normalBlend(4), screenSpace.useGBuffer(4), m_CopyDepthPS(12), m_DBufferClear(12).
        if (body.Length == 48)
        {
            if (r.TryReadInt32(out int sd12) && sd12 is >= 0 and <= 2
                && r.TryReadInt32(out int nb12) && nb12 is >= 0 and <= 2
                && r.TryReadAlignedBool(out _) // useGBuffer
                && r.TryReadPPtr(out var copyDepthPtr) && copyDepthPtr.FileId >= 0
                && r.TryReadPPtr(out var clearPtr) && clearPtr.FileId >= 0
                && r.Remaining == 0)
            {
                dBufferSurfaceData = sd12;
                screenSpaceNormalBlend = nb12;
                decalLayers = false;
                return true;
            }
            r.Position = afterDist;
        }

        // URP 14-17 (24B..48B): decalLayers(4B aligned bool), dBuffer.surfaceData(4), screenSpace.normalBlend(4).
        if (r.TryReadAlignedBool(out decalLayers)
            && r.TryReadInt32(out dBufferSurfaceData) && dBufferSurfaceData is >= 0 and <= 2
            && r.TryReadInt32(out screenSpaceNormalBlend) && screenSpaceNormalBlend is >= 0 and <= 2)
        {
            return true;
        }

        return false;
    }

    internal static bool TryDecodeUrpSsaoFeature(
        ReadOnlySpan<byte> body,
        out bool active,
        out float intensity,
        out float radius,
        out float directLightingStrength) =>
        TryDecodeUrpSsaoFeature(
            body,
            out active,
            out intensity,
            out radius,
            out directLightingStrength,
            out _,
            out _,
            out _,
            out _,
            out _,
            out _);

    internal static bool TryDecodeUrpSsaoFeature(
        ReadOnlySpan<byte> body,
        out bool active,
        out float intensity,
        out float radius,
        out float directLightingStrength,
        out bool downsample,
        out bool afterOpaque,
        out int source,
        out int normalSamples,
        out int sampleCount,
        out int aoMethod)
    {
        active = false;
        intensity = 0f;
        radius = 0.35f;
        directLightingStrength = 0.25f;
        downsample = true;
        afterOpaque = false;
        source = 0;
        normalSamples = 0;
        sampleCount = 0;
        aoMethod = 0;
        if (body.Length is < 32 or > 128) return false;

        var r = new SpanReader(body);
        if (!r.TryReadAlignedBool(out active)) return false;

        int afterActive = r.Position;
        // Real URP 12.x (48B, hash 5633B0BF7433CACD0DFFCDA42B1D4A3F): m_Shader PPtr(12B) precedes m_Settings!
        // m_Settings: Downsample(4), AfterOpaque(4), Source(4), NormalSamples(4), Intensity(4F), DirectLightingStrength(4F), Radius(4F), SampleCount(4I).
        if (body.Length == 48)
        {
            if (r.TryReadPPtr(out var shaderPtr) && shaderPtr.FileId >= 0
                && r.TryReadAlignedBool(out bool ds12)
                && r.TryReadAlignedBool(out bool ao12)
                && r.TryReadInt32(out int src12) && src12 is 0 or 1
                && r.TryReadInt32(out int ns12) && ns12 is >= 0 and <= 2
                && r.TryReadFloat(out float int12) && float.IsFinite(int12) && int12 is >= 0f and <= 10f
                && r.TryReadFloat(out float dir12) && float.IsFinite(dir12) && dir12 is >= 0f and <= 1f
                && r.TryReadFloat(out float rad12) && float.IsFinite(rad12) && rad12 is >= 0f and <= 10f
                && r.TryReadInt32(out int sc12) && sc12 is >= 1 and <= 64
                && r.Remaining == 0)
            {
                intensity = int12;
                directLightingStrength = dir12;
                radius = rad12;
                downsample = ds12;
                afterOpaque = ao12;
                source = src12;
                normalSamples = ns12;
                sampleCount = sc12;
                aoMethod = 0;
                return true;
            }
            r.Position = afterActive;
        }

        // URP 14-17 (AOMethod + Downsample + AfterOpaque + Source + NormalSamples + Intensity + DirectLightingStrength + Radius).
        if (body.Length >= 44
            && r.TryReadInt32(out int aoMethod14) && aoMethod14 is 0 or 1
            && r.TryReadAlignedBool(out bool ds14)
            && r.TryReadAlignedBool(out bool ao14)
            && r.TryReadInt32(out int src14) && src14 is 0 or 1
            && r.TryReadInt32(out int ns14) && ns14 is >= 0 and <= 2
            && r.TryReadFloat(out float int14) && float.IsFinite(int14) && int14 is >= 0f and <= 10f
            && r.TryReadFloat(out float dir14) && float.IsFinite(dir14) && dir14 is >= 0f and <= 1f
            && r.TryReadFloat(out float rad14) && float.IsFinite(rad14) && rad14 is >= 0f and <= 10f)
        {
            intensity = int14;
            directLightingStrength = dir14;
            radius = rad14;
            downsample = ds14;
            afterOpaque = ao14;
            source = src14;
            normalSamples = ns14;
            aoMethod = aoMethod14;
            if (r.Remaining >= 12
                && r.TryReadInt32(out int rawSamples) && rawSamples is >= 0 and <= 2
                && r.TryReadInt32(out int rawBlur) && rawBlur is >= 0 and <= 2
                && r.TryReadFloat(out float rawFalloff) && float.IsFinite(rawFalloff) && rawFalloff > 0f)
            {
                sampleCount = rawSamples switch { 0 => 12, 1 => 8, 2 => 4, _ => 0 };
            }
            return true;
        }

        return false;
    }

    internal static bool TryDecodeUrpAdditionalLightData(
        ReadOnlySpan<byte> body,
        out bool usePipelineSettings,
        out int shadowResolutionTier,
        out bool customShadowLayers,
        out int softShadowQuality,
        out uint renderingLayerMask)
    {
        usePipelineSettings = true;
        shadowResolutionTier = 2;
        customShadowLayers = false;
        softShadowQuality = 0;
        renderingLayerMask = 1u;
        if (body.Length is < 24 or > 160) return false;

        var r = new SpanReader(body);
        if (!r.TryReadAlignedBool(out usePipelineSettings)) return false;
        if (!r.TryReadInt32(out shadowResolutionTier) || shadowResolutionTier is < 0 or > 4) return false;
        if (!r.TryReadAlignedBool(out customShadowLayers)) return false;
        if (!r.TryReadFloat(out float cookieW) || !r.TryReadFloat(out float cookieH)
            || !float.IsFinite(cookieW) || !float.IsFinite(cookieH)) return false;
        if (!r.TryReadFloat(out float cookieOffX) || !r.TryReadFloat(out float cookieOffY)
            || !float.IsFinite(cookieOffX) || !float.IsFinite(cookieOffY)) return false;

        if (r.Remaining >= 4 && r.TryReadInt32(out int sq) && sq is >= 0 and <= 4)
        {
            softShadowQuality = sq;
        }

        // Real Unity 7000.0 URP 17.7 (108B, hash 4A026ECAE3ABE6CF1BED72E39F38B01D) appends 12 PCSS soft-shadow
        // float/int fields (48B) between m_SoftShadowQuality and m_RenderingLayersMask (28B tail: 2 masks + version + 4 legacy masks).
        if (r.Remaining == 48 + 28)
        {
            if (!r.TrySkip(48)) return false;
            if (!r.TryReadUInt32(out renderingLayerMask)) return false;
            return true;
        }

        // URP 14-17.5 (60B): m_RenderingLayersMask(4) + m_ShadowRenderingLayersMask(4) + m_Version(4) + 4 legacy masks(16) = 28B remaining.
        if (r.Remaining is 28 or 24 or 20 or 16)
        {
            if (r.TryReadUInt32(out uint rlm)) renderingLayerMask = rlm;
            return true;
        }

        return r.Remaining <= 16;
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

    // HDRP 7 / 8 / 9 / 10 / 17.3 / 17.5 Stripped & TypeTree Decoders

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
            int[] minorCandidates = majorGen >= 18 || minorGen >= 7
                ? [7, 5, 3, 0]
                : minorGen >= 5
                    ? [5, 7, 3, 0]
                    : minorGen >= 3
                        ? [3, 5, 0]
                        : [0, 3, 5];
            int reportedGen = majorGen >= 18 ? 18 : 17;
            for (int i = 0; i < minorCandidates.Length; i++)
            {
                if (TryDecodeHdrp17Body(body, minorCandidates[i], out settings, reportedGen))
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
                12 => [12, 13, 14, 15],
                13 => [13, 12, 14, 15],
                15 => [15, 14, 13, 12],
                _ => [14, 15, 13, 12]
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

        if (majorGen <= 8 && TryDecodeHdrp7Or8Body(body, majorGen == 8 ? 8 : 7, out settings, out var fs7Early))
        {
            cameraFrameSettings = fs7Early;
            return true;
        }

        if (TryDecodeHdrp9Body(body, out settings, out var fs9))
        {
            cameraFrameSettings = fs9;
            return true;
        }

        if (majorGen > 8 && TryDecodeHdrp7Or8Body(body, 7, out settings, out var fs7))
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
            foreach (int gen in new[] { 15, 14, 13, 12 })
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
        if (!r.TryReadInt32(out int version) || version is < 4 or > 16) return false;
        // 1. Real Unity 2019.4 HDRP 7.7.1 (hash 151730E5936BA73E158096308F47B232, m_Version=14):
        // m_Version (4B) + 3x172B ObsoleteFrameSettings (516B) + 3 PPtrs (36B) + 3x44B FrameSettings (BitArray128 = 132B)
        // followed by RenderPipelineSettings at offset 688 (also probe 3x168B = offset 676).
        foreach (int obsoleteFrameBytes in new[] { 172, 168 })
        {
            r.Position = 4;
            if (r.TrySkip(3 * obsoleteFrameBytes)
                && r.TryReadPPtr(out var rRes) && rRes.FileId >= 0
                && r.TryReadPPtr(out var rRt) && rRt.FileId >= 0
                && r.TryReadPPtr(out var rVol) && rVol.FileId >= 0
                && r.TryReadUInt64(out ulong d1Full)
                && r.TryReadUInt64(out ulong d2Full)
                && r.TrySkip(28 + 2 * 44)
                && TryReadHdrp7SerializedSettings(ref r, generation, out settings))
            {
                settings = settings with { DefaultVolumeProfile = rVol };
                frameSettings = DecodeFrameSettingsBits(d1Full, d2Full, generation, bitWidth: 128, litShaderMode: settings.SupportedLitShaderMode);
                return true;
            }
        }

        // 2. Compact 96-bit FrameSettings HDRP 7/8 layout (m_Version 4..7, 3x172B obsolete frames).
        r.Position = 4;
        if (version > 7) return false;
        if (!r.TrySkip(3 * 172)) return false;
        if (!r.TryReadPPtr(out var resPtr) || resPtr.FileId < 0) return false;
        if (!r.TryReadPPtr(out var rtPtr) || rtPtr.FileId < 0) return false;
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

    private static bool TryReadHdrp7SerializedSettings(
        ref SpanReader r,
        int generation,
        out LegacyHdrpRenderPipelineSettings settings)
    {
        settings = default;
        if (!r.TryReadAlignedBool(out bool supportShadowMask)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsr)) return false;
        if (!r.TryReadAlignedBool(out bool supportSsao)) return false;
        if (!r.TryReadAlignedBool(out bool supportSss)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // increaseSssSampleCount
        if (!r.TryReadAlignedBool(out bool supportVolumetrics)) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // increaseResolutionOfVolumetrics
        if (!r.TryReadAlignedBool(out bool supportLightLayers)) return false;
        for (int i = 0; i < 8; i++)
        {
            if (!r.TrySkipAlignedString()) return false; // lightLayerName0..7
        }
        for (int i = 0; i < 4; i++)
        {
            if (!r.TryReadAlignedBool(out _)) return false; // supportDistortion..supportTransparentDepthPostpass
        }
        if (!r.TryReadInt32(out int colorBufferFormat) || colorBufferFormat is <= 0 or > 1000) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportCustomPass
        if (!r.TryReadInt32(out int customBufferFormat) || customBufferFormat is <= 0 or > 1000) return false;
        if (!r.TryReadInt32(out int litShaderMode) || litShaderMode is < 0 or > 2) return false;
        if (!r.TryReadAlignedBool(out bool decals)) return false;

        // 6*4B (msaaSampleCount..supportRayTracing) + 14*4B GlobalLightLoopSettings prefix (cookieAtlasSize..supportFabricConvolution)
        if (!r.TrySkip((6 + 14) * 4)) return false;
        if (!r.TryReadInt32(out int maxDir) || maxDir < 0) return false;
        if (!r.TryReadInt32(out int maxPunctual) || maxPunctual < 0) return false;
        if (!r.TryReadInt32(out int maxArea) || maxArea < 0) return false;
        if (!r.TrySkip(3 * 4)) return false; // maxEnv, maxDecals, maxPlanarReflection
        if (!r.TrySkip(9 * 4)) return false; // HDShadowInitParameters header before shadowResolutionDirectional
        if (!r.TryReadScalableIntSettingStrict(out var dirRes)) return false;
        if (!r.TryReadScalableIntSettingStrict(out var punctualRes)) return false;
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
            Generation: generation,
            MinorGeneration: 0,
            SupportShadowMask: supportShadowMask,
            SupportSubsurfaceScattering: supportSss,
            SupportVolumetrics: supportVolumetrics,
            SupportLightLayers: supportLightLayers,
            SupportSsao: supportSsao,
            SupportSsr: supportSsr,
            SupportDecals: decals,
            SupportDecalLayers: false,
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
        if (!r.TryReadInt32(out int colorBufferFormat) || colorBufferFormat is < 0 or > 1000) return false;
        if (!r.TryReadAlignedBool(out _)) return false; // supportCustomPass
        if (!r.TryReadInt32(out int customBufferFormat) || customBufferFormat is < 0 or > 1000) return false;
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
            int[] shadowInitCandidates = generation >= 15
                ? [13, 14, 12]
                : generation == 12
                    ? [11]
                    : [13];
            int afterFlagsPos = r.Position;
            bool matchedTail = false;
            for (int s = 0; s < shadowInitCandidates.Length; s++)
            {
                r.Position = afterFlagsPos;
                if (!r.TrySkip((postDecalInts + lightLoopInts + shadowInitCandidates[s]) * 4)) continue;
                if (!r.TryReadScalableIntSettingStrict(out var candDirRes)) continue;
                if (!r.TryReadScalableIntSettingStrict(out var candPunctualRes)) continue;
                if (!r.TrySkipScalableSetting()) continue; // areaRes
                if (!r.TrySkip(6 * 4)) continue; // shadow limits
                if (!r.TryReadInt32(out int rawDrawDist) || rawDrawDist < 0) continue;
                if (!r.TryReadInt32(out int atlasW) || atlasW <= 0) continue;
                if (!r.TryReadInt32(out int atlasH) || atlasH <= 0) continue;
                if (!r.TryReadAlignedBool(out bool candPerChannelMask)) continue;
                dirRes = candDirRes;
                punctualRes = candPunctualRes;
                if (rawDrawDist > 0) drawDist = rawDrawDist;
                perChannelMask = candPerChannelMask;
                matchedTail = true;
                break;
            }
            if (!matchedTail)
            {
                r.Position = afterFlagsPos;
                if (!r.TrySkip((postDecalInts + lightLoopInts + shadowInitCandidates[0]) * 4)) return false;
                if (!r.TryReadScalableIntSetting(out dirRes)) return false;
                if (!r.TryReadScalableIntSetting(out punctualRes)) return false;
                if (!r.TrySkipScalableSetting()) return false; // areaRes
                if (!r.TrySkip(6 * 4)) return false; // shadow limits
                if (!r.TryReadInt32(out int rawDrawDist) || rawDrawDist < 0) return false;
                if (rawDrawDist > 0) drawDist = rawDrawDist;
                if (!r.TrySkip(2 * 4)) return false; // atlasWidth, atlasHeight
                if (!r.TryReadAlignedBool(out perChannelMask)) return false;
            }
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

    private static bool TryDecodeHdrp17Body(ReadOnlySpan<byte> body, int minorGen, out LegacyHdrpRenderPipelineSettings settings, int generation = 17)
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

        int[] waterToLitCandidates = minorGen >= 7
            ? [23, 24, 22, 19]
            : minorGen >= 5
                ? [23]
                : minorGen >= 3
                    ? [22]
                    : [19];
        int afterLayerBufPos = r.Position;
        (int LightLoopInts, int ShadowLimitInts)[] tailCandidates = minorGen >= 7
            ? [(26, 7), (26, 6), (27, 7), (27, 6)]
            : minorGen >= 5
                ? [(26, 7), (26, 6)]
                : [(26, 6)];

        int litShaderMode = 0;
        bool decals = false;
        bool rawDecalLayers = false;
        bool rawGradient = false;
        bool rawHp = false;
        bool matchedTail = false;
        (int R0, int R1, int R2, int R3) dirRes = default;
        (int R0, int R1, int R2, int R3) punctualRes = default;
        int drawDist = 0;
        bool perChannelMask = false;

        for (int w = 0; w < waterToLitCandidates.Length && !matchedTail; w++)
        {
            r.Position = afterLayerBufPos;
            if (!r.TrySkip((waterToLitCandidates[w] - 1) * 4)) continue;
            if (!r.TryReadInt32(out litShaderMode) || litShaderMode is < 0 or > 2) continue;
            if (!r.TrySkipScalableSetting()) continue; // planarReflectionResolution
            if (!r.TrySkipScalableSetting()) continue; // cubeReflectionResolution
            if (!r.TryReadAlignedBool(out decals)) continue;
            if (!r.TryReadAlignedBool(out rawDecalLayers)) continue;
            if (!r.TryReadAlignedBool(out rawGradient)) continue;
            if (!r.TryReadAlignedBool(out rawHp)) continue;
            if (!r.TrySkip(21 * 4)) continue;

            // HDRP 17.5+ (Unity 6000.5+) added HDShadowInitParameters.supportContactShadows (7 vs 6 ints after shadowResolutionArea).
            int postLinesPos = r.Position;
            for (int i = 0; i < tailCandidates.Length; i++)
            {
                r.Position = postLinesPos;
                if (TryReadHdrp17LightLoopAndDecalTail(ref r, tailCandidates[i].LightLoopInts, tailCandidates[i].ShadowLimitInts, out dirRes, out punctualRes, out drawDist, out perChannelMask))
                {
                    matchedTail = true;
                    break;
                }
            }
        }

        if (!matchedTail) return false;

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: generation,
            MinorGeneration: generation >= 18 ? 0 : minorGen,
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
        if (!r.TryReadInt32(out drawDist) || drawDist < 0) return false;
        if (!r.TryReadInt32(out int atlasW) || atlasW <= 0) return false;
        if (!r.TryReadInt32(out int atlasH) || atlasH <= 0) return false;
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
            "VisualEnvironment" => TryReadVisualEnvironmentParams(ref r, hasDisplayName, ints),
            "HDRISky" => TryReadHdriSkyParams(ref r, hasDisplayName, floats, ints, ptrs),
            "GradientSky" => TryReadGradientSkyParams(ref r, hasDisplayName, floats, ints, vectors),
            "Exposure" => TryReadExposureParams(ref r, hasDisplayName, floats, ints),
            "Tonemapping" => TryReadTonemappingParams(ref r, hasDisplayName, ints),
            "ExponentialFog" => ReadBoolParam(ref r, bools, "enabled") && ReadFloatParam(ref r, floats, "density") && ReadColorParam(ref r, vectors, "color"),
            "LinearFog" => ReadBoolParam(ref r, bools, "enabled") && ReadFloatParam(ref r, floats, "start") && ReadFloatParam(ref r, floats, "end") && ReadColorParam(ref r, vectors, "color"),
            "VolumetricFog" => TryReadVolumetricFogParams(ref r, hasDisplayName, floats, bools),
            "Bloom" => TryReadBloomParams(ref r, hasDisplayName, floats, ints, vectors),
            "Vignette" => TryReadVignetteParams(ref r, hasDisplayName, floats, ints, bools, vectors),
            "ColorAdjustments" => TryReadColorAdjustmentsParams(ref r, hasDisplayName, floats, vectors),
            "WhiteBalance" => TryReadWhiteBalanceParams(ref r, hasDisplayName, floats),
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

    // Helpers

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
        out bool softShadows,
        out float cascadeBorder,
        out int mainLightShadowRes,
        out int addLightShadowRes,
        out int softShadowQuality)
    {
        mainLightMode = 1;
        mainLightShadows = true;
        addLightMode = 1;
        addLightLimit = 4;
        shadowDist = 50f;
        cascadeCount = 1;
        c2 = 0.25f;
        c4 = new NumericsVector3(0.067f, 0.2f, 0.467f);
        softShadows = false;
        cascadeBorder = 0.1f;
        mainLightShadowRes = 2048;
        addLightShadowRes = 2048;
        softShadowQuality = 0;

        int saved = r.Position;

        // Real URP 12-17.7 layout (variable upscaling/LOD/APV prefix + shadowmap resolutions [+ optional DepthBits in 17.7]
        // + 3 shadow resolution tiers + reflection probe flags [+ optional m_ReflectionProbeAtlas] + cascade3Split/border + biases).
        int totalRem = r.Remaining;
        for (int prefixSkip = 0; prefixSkip + 88 <= totalRem; prefixSkip += 4)
        {
            foreach (int depthBitsExtra in new[] { 0, 4 })
            {
                r.Position = saved + prefixSkip;
                if (r.TryReadInt32(out int ml12) && ml12 is 0 or 1 or 2
                    && r.TryReadAlignedBool(out bool mls12)
                    && r.TryReadInt32(out int mlRes12) && IsShadowResolutionPow2(mlRes12)
                    && (depthBitsExtra == 0 || (r.TryReadInt32(out int mlDb) && mlDb is 0 or 16 or 24 or 32))
                    && r.TryReadInt32(out int al12) && al12 is 0 or 1 or 2
                    && r.TryReadInt32(out int lim12) && lim12 >= 0
                    && r.TryReadAlignedBool(out _) // m_AdditionalLightShadowsSupported
                    && r.TryReadInt32(out int alRes12) && IsShadowResolutionPow2(alRes12)
                    && (depthBitsExtra == 0 || (r.TryReadInt32(out int alDb) && alDb is 0 or 16 or 24 or 32))
                    && r.TryReadInt32(out int tLow) && IsShadowResolutionPow2(tLow)
                    && r.TryReadInt32(out int tMed) && IsShadowResolutionPow2(tMed)
                    && r.TryReadInt32(out int tHigh) && IsShadowResolutionPow2(tHigh)
                    && r.TryReadAlignedBool(out _) // m_ReflectionProbeBlending
                    && r.TryReadAlignedBool(out _)) // m_ReflectionProbeBoxProjection
                {
                    int afterProbes = r.Position;
                    // URP 17.2+ may add m_ReflectionProbeAtlas (4B bool) right before m_ShadowDistance.
                    foreach (int probeExtra in new[] { 0, 4 })
                    {
                        r.Position = afterProbes;
                        if (probeExtra == 4 && !r.TryReadAlignedBool(out _)) continue;
                        if (r.TryReadFloat(out float sd12) && float.IsFinite(sd12) && sd12 >= 0f
                            && r.TryReadInt32(out int cc12) && cc12 is >= 1 and <= 4
                            && r.TryReadFloat(out float split212) && float.IsFinite(split212) && split212 is >= 0f and <= 1f
                            && r.TryReadFloat(out float c3x) && r.TryReadFloat(out float c3y) && float.IsFinite(c3x) && float.IsFinite(c3y)
                            && r.TryReadFloat(out float s4x12) && r.TryReadFloat(out float s4y12) && r.TryReadFloat(out float s4z12)
                            && float.IsFinite(s4x12) && float.IsFinite(s4y12) && float.IsFinite(s4z12)
                            && r.TryReadFloat(out float border12) && float.IsFinite(border12)
                            && r.TryReadFloat(out float db12) && float.IsFinite(db12)
                            && r.TryReadFloat(out float nb12) && float.IsFinite(nb12)
                            && r.TryReadAlignedBool(out bool ss12))
                        {
                            mainLightMode = ml12;
                            mainLightShadows = mls12;
                            mainLightShadowRes = mlRes12;
                            addLightMode = al12;
                            addLightLimit = lim12;
                            addLightShadowRes = alRes12;
                            shadowDist = sd12;
                            cascadeCount = cc12;
                            c2 = split212;
                            c4 = cc12 == 3
                                ? new NumericsVector3(c3x, c3y, 0f)
                                : new NumericsVector3(s4x12, s4y12, s4z12);
                            cascadeBorder = border12;
                            softShadows = ss12;
                            int afterSoft = r.Position;
                            if (r.Remaining >= 12
                                && r.TryReadAlignedBool(out _)
                                && r.TryReadInt32(out int enclosingIters) && enclosingIters >= 1
                                && r.TryReadInt32(out int sq12) && sq12 is >= 1 and <= 3)
                            {
                                softShadowQuality = sq12;
                            }
                            r.Position = afterSoft;
                            return;
                        }
                    }
                }
            }
        }

        // Real LWRP 4.x & URP 7-9 layout (includes mainLightShadowmapResolution, additionalLightShadowsSupported, additionalLightsShadowmapResolution, depthBias, normalBias).
        r.Position = saved;
        if (r.Remaining >= 64
            && r.TryReadInt32(out int ml7) && ml7 is 0 or 1 or 2
            && r.TryReadAlignedBool(out bool mls7)
            && r.TryReadInt32(out int mlRes7) && IsShadowResolutionPow2(mlRes7)
            && r.TryReadInt32(out int al7) && al7 is 0 or 1 or 2
            && r.TryReadInt32(out int lim7) && lim7 >= 0
            && r.TryReadAlignedBool(out _) // m_AdditionalLightShadowsSupported
            && r.TryReadInt32(out int alRes7) && IsShadowResolutionPow2(alRes7)
            && r.TryReadFloat(out float sd7) && float.IsFinite(sd7) && sd7 >= 0f
            && r.TryReadInt32(out int cc7) && cc7 is 0 or 1 or 2 or 4
            && r.TryReadFloat(out float split27) && float.IsFinite(split27) && split27 is >= 0f and <= 1f
            && r.TryReadFloat(out float s4x7) && r.TryReadFloat(out float s4y7) && r.TryReadFloat(out float s4z7)
            && float.IsFinite(s4x7) && float.IsFinite(s4y7) && float.IsFinite(s4z7)
            && r.TryReadFloat(out float db7) && float.IsFinite(db7)
            && r.TryReadFloat(out float nb7) && float.IsFinite(nb7)
            && r.TryReadAlignedBool(out bool ss7))
        {
            mainLightMode = ml7;
            mainLightShadows = mls7;
            mainLightShadowRes = mlRes7;
            addLightMode = al7;
            addLightLimit = lim7;
            addLightShadowRes = alRes7;
            shadowDist = sd7;
            cascadeCount = cc7 switch { 0 => 1, 1 => 2, 2 => 4, _ => cc7 };
            c2 = split27;
            c4 = new NumericsVector3(s4x7, s4y7, s4z7);
            softShadows = ss7;
            return;
        }

        // Compact legacy layout (without shadowmap resolutions or biases).
        r.Position = saved;
        if (r.Remaining >= 40
            && r.TryReadInt32(out int ml) && ml is 0 or 1 or 2
            && r.TryReadAlignedBool(out bool mls)
            && r.TryReadInt32(out int al) && al is 0 or 1 or 2
            && r.TryReadInt32(out int limit) && limit >= 0
            && r.TryReadFloat(out float sd) && float.IsFinite(sd) && sd >= 0f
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
            return;
        }

        r.Position = saved;
    }

    private static bool ReadOptionalUrpUseRenderingLayers(ReadOnlySpan<byte> body, int assetVersion, int startOffset)
    {
        if (assetVersion < 8 || startOffset < 0 || startOffset > body.Length - 24)
        {
            return false;
        }

        // URP 12-17 layout: cookieResolution(pow2 128..4096), cookieFormat(0..16), useSRPBatcher(0/1),
        // supportsDynamicBatching(0/1), mixedLightingSupported(0/1), supportsLightLayers/useRenderingLayers(0/1).
        for (int pos = startOffset; pos + 24 <= body.Length; pos += 4)
        {
            int cookieRes = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
            if (cookieRes is not (128 or 256 or 512 or 1024 or 2048 or 4096))
                continue;
            int cookieFmt = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos + 4, 4));
            if (cookieFmt is < 0 or > 16)
                continue;
            int srpBatcher = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos + 8, 4));
            int dynBatch = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos + 12, 4));
            int mixed = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos + 16, 4));
            int lightLayers = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos + 20, 4));
            if ((srpBatcher is 0 or 1) && (dynBatch is 0 or 1) && (mixed is 0 or 1) && (lightLayers is 0 or 1))
            {
                return lightLayers != 0;
            }
        }
        return false;
    }

    private static int ReadOptionalUrpColorGradingMode(ref SpanReader r)
    {
        int saved = r.Position;
        int end = saved + r.Remaining;
        // Real URP 7-17 serializes m_ColorGradingMode (0=LDR, 1=HDR) immediately followed by m_ColorGradingLutSize (16/32/65).
        for (int pos = saved; pos + 8 <= end; pos += 4)
        {
            r.Position = pos;
            if (r.TryReadInt32(out int mode) && mode is 0 or 1
                && r.TryReadInt32(out int lutSize) && lutSize is 16 or 32 or 65)
            {
                return mode;
            }
        }

        r.Position = saved;
        if (r.Remaining >= 4 && r.TryReadInt32(out int cg) && cg is >= 0 and <= 1)
        {
            return cg;
        }
        r.Position = saved;
        return 0;
    }

    private static bool IsShadowResolutionPow2(int v) => v is >= 128 and <= 8192 && (v & (v - 1)) == 0;

    private static bool TryReadVisualEnvironmentParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, int> ints)
    {
        int start = r.Position;
        if (r.Remaining == 16 && ReadIntParam(ref r, ints, "skyType") && ReadIntParam(ref r, ints, "skyAmbientMode"))
            return true;

        r.Position = start;
        ints.Clear();
        // HDRP 12-18 (with cloudType between skyType and skyAmbientMode, optional leading m_Version).
        if (!hasDisplayName && r.Remaining >= 24)
        {
            if (ReadIntParam(ref r, ints, "skyType")
                && r.TryReadAlignedBool(out _) && r.TryReadInt32(out int cloudVal) && cloudVal is >= 0 and <= 4
                && ReadIntParam(ref r, ints, "skyAmbientMode")
                && (!ints.TryGetValue("skyType", out int st12) || st12 is >= 0 and <= 5)
                && (!ints.TryGetValue("skyAmbientMode", out int am12) || am12 is >= 0 and <= 2))
            {
                return true;
            }
            r.Position = start;
            ints.Clear();
            if (r.Remaining >= 28 && r.TryReadInt32(out int ver) && ver is >= 0 and <= 16
                && ReadIntParam(ref r, ints, "skyType")
                && r.TryReadAlignedBool(out _) && r.TryReadInt32(out int cloudVer) && cloudVer is >= 0 and <= 4
                && ReadIntParam(ref r, ints, "skyAmbientMode")
                && (!ints.TryGetValue("skyType", out int stV) || stV is >= 0 and <= 5)
                && (!ints.TryGetValue("skyAmbientMode", out int amV) || amV is >= 0 and <= 2))
            {
                return true;
            }
            r.Position = start;
            ints.Clear();
        }

        if (!hasDisplayName && r.Remaining >= 20 && r.TryReadAlignedBool(out _)) // m_AdvancedMode (HDRP 7-10)
        {
            if (ReadIntParam(ref r, ints, "skyType") && ReadIntParam(ref r, ints, "skyAmbientMode")
                && (!ints.TryGetValue("skyType", out int stAdv) || stAdv is >= 0 and <= 5)
                && (!ints.TryGetValue("skyAmbientMode", out int amAdv) || amAdv is >= 0 and <= 2))
            {
                return true;
            }
            r.Position = start;
            ints.Clear();
        }

        return ReadIntParam(ref r, ints, "skyType") && ReadIntParam(ref r, ints, "skyAmbientMode");
    }

    private static bool TryReadHdriSkyParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, SerializedPPtrRef> ptrs)
    {
        int start = r.Position;
        if (r.Remaining == 32
            && ReadPPtrParam(ref r, ptrs, "hdriSky")
            && ReadFloatParam(ref r, floats, "rotation")
            && ReadFloatParam(ref r, floats, "exposure"))
        {
            return true;
        }

        // HDRP 7-10 full SkyBase8 + hdriSky (optional m_AdvancedMode).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        ptrs.Clear();
        if (r.Remaining >= (hasDisplayName ? 124 : 128))
        {
            if (!hasDisplayName) _ = r.TryReadAlignedBool(out _); // m_AdvancedMode
            if (TryReadSkyBase8(ref r, floats, ints) && ReadPPtrParam(ref r, ptrs, "hdriSky"))
                return true;
        }

        // HDRP 12-18 full SkyBase + optional m_SkyVersion/scroll + hdriSky.
        r.Position = start;
        floats.Clear();
        ints.Clear();
        ptrs.Clear();
        if (r.Remaining >= 104 && TryReadSkyBase(ref r, floats, ints))
        {
            int postBase = r.Position;
            if (ReadPPtrParam(ref r, ptrs, "hdriSky"))
                return true;
            r.Position = postBase;
            ptrs.Clear();
            if (r.TrySkip(4 + 4 * 8) && ReadPPtrParam(ref r, ptrs, "hdriSky"))
                return true;
        }

        // Compact fallback prefix (hdriSky, rotation, exposure).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        ptrs.Clear();
        if (!hasDisplayName && r.Remaining >= 36 && r.TryReadAlignedBool(out _)
            && ReadPPtrParam(ref r, ptrs, "hdriSky")
            && ReadFloatParam(ref r, floats, "rotation")
            && ReadFloatParam(ref r, floats, "exposure"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        ptrs.Clear();
        return ReadPPtrParam(ref r, ptrs, "hdriSky")
            && ReadFloatParam(ref r, floats, "rotation")
            && ReadFloatParam(ref r, floats, "exposure");
    }

    private static bool TryReadGradientSkyParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        if (r.Remaining == 68
            && ReadColorParam(ref r, vectors, "top")
            && ReadColorParam(ref r, vectors, "middle")
            && ReadColorParam(ref r, vectors, "bottom")
            && ReadFloatParam(ref r, floats, "gradientDiffusion"))
        {
            return true;
        }

        // HDRP 7-10 full SkyBase8 + 3x Color8 + gradientDiffusion (with m_AdvancedMode or displayName).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (r.Remaining >= (hasDisplayName ? 212 : 216))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (TryReadSkyBase8(ref r, floats, ints)
                    && ReadColorParam8(ref r, vectors, "top")
                    && ReadColorParam8(ref r, vectors, "middle")
                    && ReadColorParam8(ref r, vectors, "bottom")
                    && ReadFloatParam(ref r, floats, "gradientDiffusion"))
                {
                    return true;
                }
            }
        }

        // HDRP 12-18 full SkyBase + 3x Color + gradientDiffusion.
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (r.Remaining >= 156
            && TryReadSkyBase(ref r, floats, ints)
            && ReadColorParam(ref r, vectors, "top")
            && ReadColorParam(ref r, vectors, "middle")
            && ReadColorParam(ref r, vectors, "bottom")
            && ReadFloatParam(ref r, floats, "gradientDiffusion"))
        {
            return true;
        }

        // Compact + m_AdvancedMode.
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (!hasDisplayName && r.Remaining >= 72 && r.TryReadAlignedBool(out _)
            && ReadColorParam(ref r, vectors, "top")
            && ReadColorParam(ref r, vectors, "middle")
            && ReadColorParam(ref r, vectors, "bottom")
            && ReadFloatParam(ref r, floats, "gradientDiffusion"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        return ReadColorParam(ref r, vectors, "top")
            && ReadColorParam(ref r, vectors, "middle")
            && ReadColorParam(ref r, vectors, "bottom")
            && ReadFloatParam(ref r, floats, "gradientDiffusion");
    }

    private static bool TryReadExposureParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints)
    {
        int start = r.Position;
        if (r.Remaining == 24
            && ReadIntParam(ref r, ints, "mode")
            && ReadFloatParam(ref r, floats, "fixedExposure")
            && ReadFloatParam(ref r, floats, "compensation"))
        {
            return true;
        }

        // HDRP 7-18 full layout: [m_AdvancedMode] + mode + meteringMode + luminanceSource + fixedExposure + compensation + limitMin + limitMax.
        r.Position = start;
        floats.Clear();
        ints.Clear();
        if (!hasDisplayName && r.Remaining >= 60 && r.TryReadAlignedBool(out _)
            && ReadIntParam(ref r, ints, "mode")
            && ReadIntParam(ref r, ints, "meteringMode")
            && ReadIntParam(ref r, ints, "luminanceSource")
            && ReadFloatParam(ref r, floats, "fixedExposure")
            && ReadFloatParam(ref r, floats, "compensation")
            && ReadFloatParam(ref r, floats, "limitMin")
            && ReadFloatParam(ref r, floats, "limitMax"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        if (r.Remaining >= 56
            && ReadIntParam(ref r, ints, "mode")
            && ReadIntParam(ref r, ints, "meteringMode")
            && ReadIntParam(ref r, ints, "luminanceSource")
            && ReadFloatParam(ref r, floats, "fixedExposure")
            && ReadFloatParam(ref r, floats, "compensation")
            && ReadFloatParam(ref r, floats, "limitMin")
            && ReadFloatParam(ref r, floats, "limitMax"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        if (!hasDisplayName && r.Remaining >= 28 && r.TryReadAlignedBool(out _)
            && ReadIntParam(ref r, ints, "mode")
            && ReadFloatParam(ref r, floats, "fixedExposure")
            && ReadFloatParam(ref r, floats, "compensation"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        return ReadIntParam(ref r, ints, "mode")
            && ReadFloatParam(ref r, floats, "fixedExposure")
            && ReadFloatParam(ref r, floats, "compensation");
    }

    private static bool TryReadTonemappingParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, int> ints)
    {
        int start = r.Position;
        if (ReadIntParam(ref r, ints, "mode"))
        {
            if (ints.Count > 0 || hasDisplayName || r.Remaining < 4)
                return true;
        }

        r.Position = start;
        ints.Clear();
        if (!hasDisplayName && r.Remaining >= 12 && r.TryReadAlignedBool(out _)
            && ReadIntParam(ref r, ints, "mode"))
        {
            return true;
        }

        r.Position = start;
        ints.Clear();
        return ReadIntParam(ref r, ints, "mode");
    }

    private static bool TryReadVolumetricFogParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, bool> bools)
    {
        int start = r.Position;
        if (r.Remaining == 32
            && ReadBoolParam(ref r, bools, "enabled")
            && ReadFloatParam(ref r, floats, "meanFreePath")
            && ReadFloatParam(ref r, floats, "baseHeight")
            && ReadFloatParam(ref r, floats, "maximumHeight"))
        {
            return true;
        }

        // HDRP/URP 7-10 m_AdvancedMode + MinFloatParam8(meanFreePath).
        r.Position = start;
        floats.Clear();
        bools.Clear();
        if (!hasDisplayName && r.Remaining >= 40 && r.TryReadAlignedBool(out _)
            && ReadBoolParam(ref r, bools, "enabled")
            && ReadMinFloatParam8(ref r, floats, "meanFreePath")
            && ReadFloatParam(ref r, floats, "baseHeight")
            && ReadFloatParam(ref r, floats, "maximumHeight"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        bools.Clear();
        if (hasDisplayName && r.Remaining >= 36
            && ReadBoolParam(ref r, bools, "enabled")
            && ReadMinFloatParam8(ref r, floats, "meanFreePath")
            && ReadFloatParam(ref r, floats, "baseHeight")
            && ReadFloatParam(ref r, floats, "maximumHeight"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        bools.Clear();
        if (!hasDisplayName && r.Remaining >= 36 && r.TryReadAlignedBool(out _)
            && ReadBoolParam(ref r, bools, "enabled")
            && ReadFloatParam(ref r, floats, "meanFreePath")
            && ReadFloatParam(ref r, floats, "baseHeight")
            && ReadFloatParam(ref r, floats, "maximumHeight"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        bools.Clear();
        return ReadBoolParam(ref r, bools, "enabled")
            && ReadFloatParam(ref r, floats, "meanFreePath")
            && ReadFloatParam(ref r, floats, "baseHeight")
            && ReadFloatParam(ref r, floats, "maximumHeight");
    }

    private static bool TryReadBloomParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        if (r.Remaining == 44
            && ReadFloatParam(ref r, floats, "threshold")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "scatter")
            && ReadColorParam(ref r, vectors, "tint"))
        {
            return true;
        }

        // HDRP 7-10: [m_AdvancedMode] + quality(8) + threshold(12) + intensity(16) + scatter(16) + tint(32).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (r.Remaining >= (hasDisplayName ? 84 : 88))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (ReadIntParam(ref r, ints, "quality")
                    && ReadMinFloatParam8(ref r, floats, "threshold")
                    && ReadClampedFloatParam8(ref r, floats, "intensity")
                    && ReadClampedFloatParam8(ref r, floats, "scatter")
                    && ReadColorParam8(ref r, vectors, "tint"))
                {
                    return true;
                }
            }
        }

        // URP 7-9: [m_AdvancedMode] + threshold(12) + intensity(12) + scatter(16) + clamp(12) + tint(32).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (r.Remaining >= (hasDisplayName ? 84 : 88))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (ReadMinFloatParam8(ref r, floats, "threshold")
                    && ReadMinFloatParam8(ref r, floats, "intensity")
                    && ReadClampedFloatParam8(ref r, floats, "scatter")
                    && ReadMinFloatParam8(ref r, floats, "clamp")
                    && ReadColorParam8(ref r, vectors, "tint"))
                {
                    return true;
                }
            }
        }

        // URP 14-18: skipIterations(8) + threshold(8) + intensity(8) + scatter(8) + clamp(8) + tint(20).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (r.Remaining >= 112
            && ReadIntParam(ref r, ints, "skipIterations")
            && ReadFloatParam(ref r, floats, "threshold")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "scatter")
            && ReadFloatParam(ref r, floats, "clamp")
            && ReadColorParam(ref r, vectors, "tint"))
        {
            return true;
        }

        // HDRP 12-18: quality(8) + threshold(8) + intensity(8) + scatter(8) + tint(20).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (r.Remaining >= 76 && r.Remaining != 96
            && ReadIntParam(ref r, ints, "quality")
            && ReadFloatParam(ref r, floats, "threshold")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "scatter")
            && ReadColorParam(ref r, vectors, "tint"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        if (!hasDisplayName && r.Remaining >= 48 && r.TryReadAlignedBool(out _)
            && ReadFloatParam(ref r, floats, "threshold")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "scatter")
            && ReadColorParam(ref r, vectors, "tint"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        vectors.Clear();
        return ReadFloatParam(ref r, floats, "threshold")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "scatter")
            && ReadColorParam(ref r, vectors, "tint");
    }

    private static bool TryReadVignetteParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, bool> bools,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        if (r.Remaining == 52
            && ReadColorParam(ref r, vectors, "color")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "smoothness")
            && ReadFloatParam(ref r, floats, "roundness")
            && ReadBoolParam(ref r, bools, "rounded"))
        {
            return true;
        }

        // URP 10-18: color(20) + center(12) + intensity(8) + smoothness(8) + rounded(8).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        if (r.Remaining == 56
            && ReadColorParam(ref r, vectors, "color")
            && ReadVector2Param(ref r, vectors, "center")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "smoothness")
            && ReadBoolParam(ref r, bools, "rounded"))
        {
            return true;
        }

        // HDRP 7-10: [m_AdvancedMode] + mode(8) + color(32) + center(12) + 3x ClampedFloat(16) + rounded(8).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        if (r.Remaining >= (hasDisplayName ? 108 : 112))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (ReadIntParam(ref r, ints, "mode")
                    && ReadColorParam8(ref r, vectors, "color")
                    && ReadVector2Param(ref r, vectors, "center")
                    && ReadClampedFloatParam8(ref r, floats, "intensity")
                    && ReadClampedFloatParam8(ref r, floats, "smoothness")
                    && ReadClampedFloatParam8(ref r, floats, "roundness")
                    && ReadBoolParam(ref r, bools, "rounded"))
                {
                    return true;
                }
            }
        }

        // URP 7-9: [m_AdvancedMode] + color(32) + center(12) + 2x ClampedFloat(16) + rounded(8).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        if (r.Remaining >= (hasDisplayName ? 84 : 88))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (ReadColorParam8(ref r, vectors, "color")
                    && ReadVector2Param(ref r, vectors, "center")
                    && ReadClampedFloatParam8(ref r, floats, "intensity")
                    && ReadClampedFloatParam8(ref r, floats, "smoothness")
                    && ReadBoolParam(ref r, bools, "rounded"))
                {
                    return true;
                }
            }
        }

        // HDRP 12-18: mode(8) + color(20) + center(12) + 3x Float(8) + rounded(8).
        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        if (r.Remaining >= 96
            && ReadIntParam(ref r, ints, "mode")
            && ReadColorParam(ref r, vectors, "color")
            && ReadVector2Param(ref r, vectors, "center")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "smoothness")
            && ReadFloatParam(ref r, floats, "roundness")
            && ReadBoolParam(ref r, bools, "rounded"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        if (!hasDisplayName && r.Remaining >= 56 && r.TryReadAlignedBool(out _)
            && ReadColorParam(ref r, vectors, "color")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "smoothness")
            && ReadFloatParam(ref r, floats, "roundness")
            && ReadBoolParam(ref r, bools, "rounded"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        if (r.Remaining >= 56
            && ReadColorParam(ref r, vectors, "color")
            && ReadVector2Param(ref r, vectors, "center")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "smoothness")
            && ReadBoolParam(ref r, bools, "rounded"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        ints.Clear();
        bools.Clear();
        vectors.Clear();
        return ReadColorParam(ref r, vectors, "color")
            && ReadFloatParam(ref r, floats, "intensity")
            && ReadFloatParam(ref r, floats, "smoothness")
            && ReadFloatParam(ref r, floats, "roundness")
            && ReadBoolParam(ref r, bools, "rounded");
    }

    private static bool TryReadColorAdjustmentsParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, NumericsVector4> vectors)
    {
        int start = r.Position;
        if (r.Remaining == 52
            && ReadFloatParam(ref r, floats, "postExposure")
            && ReadFloatParam(ref r, floats, "contrast")
            && ReadColorParam(ref r, vectors, "colorFilter")
            && ReadFloatParam(ref r, floats, "hueShift")
            && ReadFloatParam(ref r, floats, "saturation"))
        {
            return true;
        }

        // HDRP 7-10 / URP 7-9: [m_AdvancedMode] + postExposure(8) + contrast(16) + colorFilter(32) + hueShift(16) + saturation(16).
        r.Position = start;
        floats.Clear();
        vectors.Clear();
        if (r.Remaining >= (hasDisplayName ? 88 : 92))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (ReadFloatParam(ref r, floats, "postExposure")
                    && ReadClampedFloatParam8(ref r, floats, "contrast")
                    && ReadColorParam8(ref r, vectors, "colorFilter")
                    && ReadClampedFloatParam8(ref r, floats, "hueShift")
                    && ReadClampedFloatParam8(ref r, floats, "saturation"))
                {
                    return true;
                }
            }
        }

        r.Position = start;
        floats.Clear();
        vectors.Clear();
        if (!hasDisplayName && r.Remaining >= 56 && r.TryReadAlignedBool(out _)
            && ReadFloatParam(ref r, floats, "postExposure")
            && ReadFloatParam(ref r, floats, "contrast")
            && ReadColorParam(ref r, vectors, "colorFilter")
            && ReadFloatParam(ref r, floats, "hueShift")
            && ReadFloatParam(ref r, floats, "saturation"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        vectors.Clear();
        return ReadFloatParam(ref r, floats, "postExposure")
            && ReadFloatParam(ref r, floats, "contrast")
            && ReadColorParam(ref r, vectors, "colorFilter")
            && ReadFloatParam(ref r, floats, "hueShift")
            && ReadFloatParam(ref r, floats, "saturation");
    }

    private static bool TryReadWhiteBalanceParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats)
    {
        int start = r.Position;
        if (r.Remaining == 16 && ReadFloatParam(ref r, floats, "temperature") && ReadFloatParam(ref r, floats, "tint"))
            return true;

        // HDRP 7-10 / URP 7-9: [m_AdvancedMode] + 2x ClampedFloat(16).
        r.Position = start;
        floats.Clear();
        if (r.Remaining >= (hasDisplayName ? 32 : 36))
        {
            if (hasDisplayName || r.TryReadAlignedBool(out _))
            {
                if (ReadClampedFloatParam8(ref r, floats, "temperature")
                    && ReadClampedFloatParam8(ref r, floats, "tint"))
                {
                    return true;
                }
            }
        }

        r.Position = start;
        floats.Clear();
        if (!hasDisplayName && r.Remaining >= 20 && r.TryReadAlignedBool(out _)
            && ReadFloatParam(ref r, floats, "temperature")
            && ReadFloatParam(ref r, floats, "tint"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        return ReadFloatParam(ref r, floats, "temperature") && ReadFloatParam(ref r, floats, "tint");
    }

    private static bool TryReadSkyBase8(ref SpanReader r, Dictionary<string, float> floats, Dictionary<string, int> ints) =>
        ReadClampedFloatParam8(ref r, floats, "rotation")
        && ReadIntParam(ref r, ints, "skyIntensityMode")
        && ReadFloatParam(ref r, floats, "exposure")
        && ReadMinFloatParam8(ref r, floats, "multiplier")
        && ReadMinFloatParam8(ref r, floats, "upperHemisphereLuxValue")
        && r.TrySkip(16) // upperHemisphereLuxColor
        && ReadFloatParam(ref r, floats, "desiredLuxValue")
        && r.TrySkip(8 + 12 + 8); // updateMode, updatePeriod(MinFloat), includeSunInBaking

    private static bool TryReadSkyBase(ref SpanReader r, Dictionary<string, float> floats, Dictionary<string, int> ints) =>
        ReadFloatParam(ref r, floats, "rotation")
        && ReadIntParam(ref r, ints, "skyIntensityMode")
        && ReadFloatParam(ref r, floats, "exposure")
        && ReadFloatParam(ref r, floats, "multiplier")
        && ReadFloatParam(ref r, floats, "upperHemisphereLuxValue")
        && r.TrySkip(16) // upperHemisphereLuxColor
        && ReadFloatParam(ref r, floats, "desiredLuxValue")
        && r.TrySkip(8 + 8 + 8); // updateMode, updatePeriod, includeSunInBaking

    private static bool TryReadDepthOfFieldParams(
        ref SpanReader r,
        bool hasDisplayName,
        Dictionary<string, float> floats,
        Dictionary<string, int> ints,
        Dictionary<string, bool> bools)
    {
        int start = r.Position;
        // HDRP 7.x (Unity 2019.4, 160B after active) & HDRP 10 (Unity 2020.3, 168B after active):
        // m_AdvancedMode(4) + quality(8) + focusMode(8) + 5x MinFloat(12) + 4x ClampedInt/Float(16) + hqFiltering(8) + resolution(8) [+ m_PhysicallyBased(8)].
        if (!hasDisplayName && (r.Remaining == 168 || r.Remaining == 160))
        {
            bool hasPhysicallyBased = r.Remaining == 168;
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
                && (!hasPhysicallyBased || ReadBoolParam(ref r, bools, "m_PhysicallyBased")))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            bools.Clear();
        }

        // URP 7-9 (Unity 2019.4, 152B after active):
        // m_AdvancedMode(4) + mode(8) + gaussianStart/End(2x12) + gaussianMaxRadius(16) + hqSampling(8) + focusDistance(12)
        // + aperture(16) + focalLength(16) + bladeCount(16) + bladeCurvature(16) + bladeRotation(16) = 152B.
        if (!hasDisplayName && r.Remaining == 152)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "mode")
                && ReadMinFloatParam8(ref r, floats, "gaussianStart")
                && ReadMinFloatParam8(ref r, floats, "gaussianEnd")
                && ReadClampedFloatParam8(ref r, floats, "gaussianMaxRadius")
                && ReadBoolParam(ref r, bools, "highQualitySampling")
                && ReadMinFloatParam8(ref r, floats, "focusDistance")
                && ReadClampedFloatParam8(ref r, floats, "aperture")
                && ReadClampedFloatParam8(ref r, floats, "focalLength")
                && ReadClampedIntParam8(ref r, ints, "bladeCount")
                && ReadClampedFloatParam8(ref r, floats, "bladeCurvature")
                && ReadClampedFloatParam8(ref r, floats, "bladeRotation"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            bools.Clear();
        }

        // URP 12-17 (88B after active): 11x 8B params (mode, gaussianStart, gaussianEnd, gaussianMaxRadius, highQualitySampling,
        // focusDistance, aperture, focalLength, bladeCount, bladeCurvature, bladeRotation).
        if (r.Remaining == 11 * 8)
        {
            if (ReadIntParam(ref r, ints, "mode")
                && ReadFloatParam(ref r, floats, "gaussianStart")
                && ReadFloatParam(ref r, floats, "gaussianEnd")
                && ReadFloatParam(ref r, floats, "gaussianMaxRadius")
                && ReadBoolParam(ref r, bools, "highQualitySampling")
                && ReadFloatParam(ref r, floats, "focusDistance")
                && ReadFloatParam(ref r, floats, "aperture")
                && ReadFloatParam(ref r, floats, "focalLength")
                && ReadIntParam(ref r, ints, "bladeCount")
                && ReadFloatParam(ref r, floats, "bladeCurvature")
                && ReadFloatParam(ref r, floats, "bladeRotation"))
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
        // HDRP 7.x (Unity 2019.4, 108B after active):
        // m_AdvancedMode(4) + quality(8) + intensity(MinFloat 12) + 4x ClampedFloat(16) + cameraMotionBlur(8) + m_SampleCount(MinInt 12) = 108B.
        if (!hasDisplayName && r.Remaining == 108)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "quality")
                && ReadMinFloatParam8(ref r, floats, "intensity")
                && ReadClampedFloatParam8(ref r, floats, "maximumVelocity")
                && ReadClampedFloatParam8(ref r, floats, "minimumVelocity")
                && ReadClampedFloatParam8(ref r, floats, "cameraRotationVelocityClamp")
                && ReadClampedFloatParam8(ref r, floats, "depthComparisonExtent")
                && ReadBoolParam(ref r, bools, "cameraMotionBlur")
                && ReadMinIntParam8(ref r, ints, "m_SampleCount"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            bools.Clear();
        }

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

        // URP 7-9 (Unity 2019.4, 52B after active): m_AdvancedMode(4) + mode(8) + quality(8) + intensity(16) + clamp(16) = 52B.
        if (!hasDisplayName && r.Remaining == 52)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadIntParam(ref r, ints, "mode")
                && ReadIntParam(ref r, ints, "quality")
                && ReadClampedFloatParam8(ref r, floats, "intensity")
                && ReadClampedFloatParam8(ref r, floats, "clamp"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
            ints.Clear();
            bools.Clear();
        }

        // URP 12-17 (32B after active): mode(8) + quality(8) + intensity(8) + clamp(8) = 32B.
        if (r.Remaining == 4 * 8)
        {
            return ReadIntParam(ref r, ints, "mode")
                && ReadIntParam(ref r, ints, "quality")
                && ReadFloatParam(ref r, floats, "intensity")
                && ReadFloatParam(ref r, floats, "clamp");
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
        // URP 7-9 (Unity 2019.4, 20B after active): m_AdvancedMode(4) + intensity(ClampedFloat 16) = 20B.
        if (!hasDisplayName && r.Remaining == 20)
        {
            if (r.TryReadAlignedBool(out _) // m_AdvancedMode
                && ReadClampedFloatParam8(ref r, floats, "intensity"))
            {
                return true;
            }
            r.Position = start;
            floats.Clear();
        }

        // URP 12-17 (8B after active): intensity(8).
        if (r.Remaining == 8)
        {
            return ReadFloatParam(ref r, floats, "intensity");
        }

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
        // HDRP/URP 7-10: [m_AdvancedMode(4)] + type(8) + intensity(ClampedFloat 16) + response(ClampedFloat 16) + texture(16).
        if (!hasDisplayName && r.Remaining >= 60)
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
        if (hasDisplayName && r.Remaining >= 56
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
        // HDRP/URP 12-18: type(8) + intensity(8) + response(8) + texture(16) = 40B+.
        if (r.Remaining >= 40)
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
        // HDRP/URP 7-10: [m_AdvancedMode(4)] + 3x ClampedFloat(16) + center(Vec2 12) + scale(ClampedFloat 16).
        if (!hasDisplayName && r.Remaining >= 80)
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
        if (hasDisplayName && r.Remaining >= 76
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
        // HDRP/URP 12-18: 3x 8B + Vec2(12) + 8B = 44B+.
        if (r.Remaining >= 44)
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
        // HDRP/URP 7-10: [m_AdvancedMode(4)] + shadows(Color8 32) + highlights(Color8 32) + balance(ClampedFloat 16).
        if (!hasDisplayName && r.Remaining >= 84)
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
        if (hasDisplayName && r.Remaining >= 80
            && ReadColorParam8(ref r, vectors, "shadows")
            && ReadColorParam8(ref r, vectors, "highlights")
            && ReadClampedFloatParam8(ref r, floats, "balance"))
        {
            return true;
        }

        r.Position = start;
        floats.Clear();
        vectors.Clear();
        // HDRP/URP 12-18: shadows(20) + highlights(20) + balance(8) = 48B+.
        if (r.Remaining >= 48)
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
        // HDRP/URP 7-10: m_AdvancedMode(4) + 3x Vector4Parameter(20) = 64B+.
        if (!hasDisplayName && r.Remaining >= 64)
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
        // HDRP/URP 7-10: [m_AdvancedMode(4)] + 3x Vector4Parameter(20) + 4x MinFloat(12).
        if (!hasDisplayName && r.Remaining >= 112)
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
        if (hasDisplayName && r.Remaining >= 108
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

        public bool TryReadInt64(out long value)
        {
            if (Remaining < 8) { value = 0; return false; }
            value = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(Position, 8));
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
            if (!TryReadInt32(out int count) || count <= 0 || (long)count * 4 > Remaining) return false;
            int r0 = 256, r1 = 512, r2 = 1024, r3 = 2048;
            for (int i = 0; i < count; i++)
            {
                int v = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
                Position += 4;
                if (v <= 0) return false;
                switch (i)
                {
                    case 0: r0 = v; break;
                    case 1: r1 = v; break;
                    case 2: r2 = v; break;
                    case 3: r3 = v; break;
                }
            }
            if (!TryReadInt32(out int idLen) || idLen < 0) return false;
            int aligned = Align4(idLen);
            if (aligned > Remaining) return false;
            for (int i = 0; i < idLen; i++)
            {
                if (_data[Position + i] < 0x20) return false;
            }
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
