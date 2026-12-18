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
        if (major >= 2022) return (14, 0);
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
            if (minorGen >= 5 && TryDecodeHdrp17Body(body, is17Point5: true, out settings))
            {
                return true;
            }
            if (TryDecodeHdrp17Body(body, is17Point5: false, out settings))
            {
                return true;
            }
            return TryDecodeHdrp17Body(body, is17Point5: true, out settings);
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
        if (!r.TryReadPPtr(out _)) return false; // resources
        if (!r.TryReadPPtr(out _)) return false; // rayTracingResources
        if (!r.TryReadPPtr(out var defaultVol)) return false;
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt32(out uint data2Low)) return false;
        if (!r.TrySkip(32 + 2 * 44 + 8 * 4)) return false;
        for (int i = 0; i < 8; i++)
        {
            if (!r.TrySkipAlignedString()) return false;
        }

        if (!TryReadHdrpRenderPipelineSettingsCore(ref r, generation, minorGen: 0, hasSssScalable: false, out settings))
        {
            return false;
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
        if (!r.TryReadPPtr(out _)) return false;
        if (!r.TryReadPPtr(out _)) return false;
        if (!r.TryReadPPtr(out var defaultVol)) return false;
        if (!r.TryReadInt32(out int lensAtten) || lensAtten is < 0 or > 1) return false;
        if (!r.TryReadPPtr(out _)) return false; // defaultLookDevProfile
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt64(out ulong data2)) return false;
        if (!r.TrySkip(44 + 2 * 60)) return false;

        if (!TryReadHdrpRenderPipelineSettingsCore(ref r, generation: 9, minorGen: 0, hasSssScalable: true, out settings))
        {
            return false;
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
        settings = default;
        frameSettings = default;
        var r = new SpanReader(body);
        if (!r.TrySkip(56)) return false;
        if (!r.TryReadUInt64(out ulong data1)) return false;
        if (!r.TryReadUInt64(out ulong data2)) return false;
        if (!r.TrySkip(44 + 60 + 60)) return false;

        if (!TryReadHdrpRenderPipelineSettingsCore(ref r, generation: 10, minorGen: 0, hasSssScalable: true, out settings))
        {
            return false;
        }

        frameSettings = DecodeFrameSettingsBits(data1, data2, generation: 10, bitWidth: 128, litShaderMode: settings.SupportedLitShaderMode);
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

    private static bool TryDecodeHdrp17Body(ReadOnlySpan<byte> body, bool is17Point5, out LegacyHdrpRenderPipelineSettings settings)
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
        if (!r.TrySkip(4)) return false; // m_ShouldUseConservativeEnclosingSphere
        if (is17Point5 && !r.TrySkip(4)) return false; // m_NumIterationsEnclosingSphere

        if (!r.TrySkip(7 * 4)) return false;
        if (!r.TrySkipScalableSetting()) return false; // sssSampleBudget
        if (!r.TrySkipScalableSetting()) return false; // sssDownsampleSteps
        if (!r.TryReadAlignedBool(out bool volumetrics)) return false;
        if (!r.TrySkip(4)) return false; // volumetricClouds
        if (!r.TryReadAlignedBool(out bool layers)) return false;
        if (!r.TrySkip(4)) return false; // renderingLayerMaskBuffer
        if (!r.TrySkip((is17Point5 ? 23 : 22) * 4)) return false;
        if (!r.TrySkipScalableSetting()) return false; // planarReflectionResolution
        if (!r.TrySkipScalableSetting()) return false; // cubeReflectionResolution
        if (!r.TryReadAlignedBool(out bool decals)) return false;
        if (!r.TryReadAlignedBool(out bool rawDecalLayers)) return false;
        if (!r.TryReadAlignedBool(out bool rawGradient)) return false;
        if (!r.TryReadAlignedBool(out bool rawHp)) return false;
        if (!r.TrySkip(21 * 4)) return false;
        if (!r.TrySkip(26 * 4)) return false;
        if (!r.TrySkip(14 * 4)) return false;
        if (!r.TryReadScalableIntSetting(out var dirRes)) return false;
        if (!r.TryReadScalableIntSetting(out var punctualRes)) return false;
        if (!r.TrySkipScalableSetting()) return false; // areaRes
        if (!r.TrySkip(6 * 4)) return false;
        if (!r.TryReadInt32(out int drawDist) || drawDist < 0) return false;
        if (!r.TrySkip(2 * 4)) return false;
        if (!r.TrySkipScalableSetting()) return false; // transparentTextureResolution
        if (!r.TryReadAlignedBool(out bool perChannelMask)) return false;

        settings = new LegacyHdrpRenderPipelineSettings(
            Generation: 17,
            MinorGeneration: is17Point5 ? 5 : 3,
            SupportShadowMask: true,
            SupportSubsurfaceScattering: true,
            SupportVolumetrics: volumetrics,
            SupportLightLayers: layers,
            SupportSsao: true,
            SupportSsr: true,
            SupportDecals: decals,
            SupportDecalLayers: decals && rawDecalLayers,
            SupportSurfaceGradient: decals && rawGradient,
            DecalNormalBufferHighPrecision: decals && rawGradient && rawHp,
            DecalPerChannelMask: perChannelMask,
            DecalDrawDistance: drawDist > 0 ? drawDist : 1000f,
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
            "LiftGammaGain" => ReadColorParam(ref r, vectors, "lift") && ReadColorParam(ref r, vectors, "gamma") && ReadColorParam(ref r, vectors, "gain"),
            "ShadowsMidtonesHighlights" => ReadColorParam(ref r, vectors, "shadows") && ReadColorParam(ref r, vectors, "midtones") && ReadColorParam(ref r, vectors, "highlights") && ReadFloatParam(ref r, floats, "shadowsStart") && ReadFloatParam(ref r, floats, "shadowsEnd") && ReadFloatParam(ref r, floats, "highlightsStart") && ReadFloatParam(ref r, floats, "highlightsEnd"),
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

    private static bool ReadFloatParam(ref SpanReader r, Dictionary<string, float> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadFloat(out float val) || !float.IsFinite(val)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadIntParam(ref SpanReader r, Dictionary<string, int> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadInt32(out int val)) return false;
        if (ov) dst[name] = val;
        return true;
    }

    private static bool ReadBoolParam(ref SpanReader r, Dictionary<string, bool> dst, string name)
    {
        if (!r.TryReadAlignedBool(out bool ov) || !r.TryReadAlignedBool(out bool val)) return false;
        if (ov) dst[name] = val;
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
