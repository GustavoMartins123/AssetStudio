using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Analysis;

internal static class PlayerRenderPipelineSettings
{
    internal const string UniversalNamespace = "UnityEngine.Rendering.Universal";
    internal const string UniversalPipelineType = "UnityEngine.Rendering.Universal.UniversalRenderPipeline";
    internal const string LwrpNamespace = "UnityEngine.Rendering.LWRP";
    internal const string LegacyLwrpNamespace = "UnityEngine.Experimental.Rendering.LightweightPipeline";
    internal const string Universal = "URP";
    internal const string Lightweight = "LWRP";
    internal const string UniversalRenderer = "Universal Renderer";
    internal const string Renderer2D = "2D Renderer";
    internal const string HighDefinition = "HDRP";

    internal const string Urp14PipelineAssetTypeHash = "BF362E053D05D8A86558BC2BE3E03493";
    internal const string UniversalPipelineAssetScriptHash = "4569BF26ECCBF4E40C98378E038BA4D0";
    internal const string Urp14CameraDataTypeHashA = "A2154A786229879B389EE3FF120FDE58";
    internal const string Urp14CameraDataTypeHashB = "7A0BDE3AC6D739F92105CFE5613DF2E0";
    internal const string UniversalCameraDataScriptHash = "7F127FED55657DC181275154E610AC08";
    internal const string LwrpPipelineAssetTypeHash = "1B78A74E82D9BB702AAF61FEDD85544E";
    internal const string LwrpCameraDataTypeHash = "0D094F570B6FE056A725FFFE926BDD3C";
    internal const string Hdrp8PipelineHash = "151730E5936BA73E158096308F47B232";
    internal const string Hdrp10PipelineHash = "1EA064293DB102474898D653FB8A2933";
    internal const string Hdrp12PipelineHash = "C79ACEF3BF6214F505489EC57E3B64CA";
    internal const string Hdrp13PipelineHash = "0ABB9CB736C08B77CA97FA55C3407CE0";
    internal const string Hdrp14PipelineHash = "E04B3D7EFB7B6B41B6C1FF110D89E84C";
    internal const string Hdrp17PipelineHash = "E98D183460D7C861AD1006792A079F16";
    internal const string Hdrp17Point3PipelineHash = "382FA3B7EA833DC0D91DA310E16AB7D5";
    internal const string Hdrp17Point5PipelineHash = "7609AB7EA20BD1779ED3683351E665A2";

    private const string Quality2018_2Hash = "8AC989E507458DE47A751D7E49CF8288";
    private const string Quality2018_4Hash = "D8933C976EEF2701287D157AD04D9AB3";
    private const string Quality2019_2Hash = "E8E1B87CFB3896BFD1E98217A084508C";
    private const string Quality2020Hash = "6AF9DB8F2E101CAC5AD39A8981D8FBC6";
    private const string Quality2021Hash = "8241E914E4354F2B3A08F23C4E6B7C9B";
    private const string Quality2022Hash = "278DC3B90DDE2A3E54E7477B461107AA";
    private const string QualityAdaptiveVsyncHash = "5C2453EA881B32C0AE30DD8331C1009E";
    private const string QualityMeshLodThresholdHash = "0EC23EFA0E85E55443F83D05D29D5788";

    private const string Graphics2018Hash = "9CA22190B973098AAB17573E0886F7BE";
    private const string Graphics2019_2Hash = "44A256B912203A46FAD0C8BCBC94F868";
    private const string Graphics2019_3Hash = "2753497A53792ED77A7DE83342D4CF97";
    private const string Graphics2020_1Hash = "FF5CB04E346B563985D70F7745301B2D";
    private const string Graphics2020Hash = "C6012F70E1F99F05270B166223CC9230";
    private const string Graphics2020_3Hash = "F50A5068BE8DCA4282DC2A76F248E869";
    private const string Graphics2021Hash = "9B60E765E21D199E3EAEF5540018E8DA";
    private const string Graphics2022_1Hash = "05CF5BC9B953BFF55F4DC77A2E600449";
    private const string Graphics2022AltHash = "53B5F22312B4845018C5A7FA4251DE6B";
    private const string Graphics2022Hash = "3B625F7E2F02835439539045922904A4";
    private const string Graphics6000Hash = "B256A381CA4E71209D4957BC77A56694";
    private const string Graphics6000_5Hash = "5758447F0F469274D6F866AAF461133A";

    internal readonly record struct StrippedUniversalRendererDetails(
        int RenderingMode,
        PPtr<MonoBehaviour>[] RendererFeatures,
        bool AccurateGbufferNormals,
        bool IntermediateTextureMode,
        bool Is2D,
        long[]? RendererFeatureMap = null);

    internal readonly record struct StrippedHdrpAssetSummary(
        int SupportedLitShaderMode,
        string Generation,
        PPtr<MonoBehaviour>? DefaultVolumeProfile,
        SettingProvenance Provenance);

    internal sealed record CustomSrpSummary(
        string ClassName,
        string Namespace,
        string AssemblyName,
        RenderPathKind RenderingPath,
        IReadOnlyList<PPtr<MonoBehaviour>> RendererPointers,
        IReadOnlyList<string> RecoveredFeatures,
        SettingProvenance Provenance);

    internal sealed record GraphicsSettingsSnapshot(
        PPtr<MonoBehaviour>? CustomRenderPipeline,
        SettingProvenance CustomRenderPipelineProvenance,
        PPtr<MonoBehaviour>? CurrentGlobalSettings,
        IReadOnlyDictionary<string, PPtr<MonoBehaviour>> SrpDefaultSettings,
        SettingProvenance GlobalSettingsProvenance,
        IReadOnlyList<ResolvedGraphicsTierInfo> Tiers,
        bool HasBuiltInDeferredShader,
        SettingProvenance BuiltInDeferredProvenance,
        bool HasSerializedObject);

    internal sealed record QualitySettingsSnapshot(
        IReadOnlyList<ResolvedQualityLevelInfo> Levels,
        IReadOnlyList<PPtr<MonoBehaviour>> LevelPipelinePointers,
        int SerializedCurrentQuality,
        IReadOnlyDictionary<string, int> PerPlatformDefaultQuality,
        int ActiveQualityIndex,
        string ActiveQualityName,
        bool QualityOverrideActive,
        bool HasSerializedObject,
        SettingProvenance Provenance);

    internal sealed record PlayerSettingsSnapshot(
        string ActiveColorSpaceName,
        bool HasSerializedColorSpace,
        BuildTarget TargetPlatform,
        bool HasSerializedGraphicsJobs,
        bool GraphicsJobs,
        bool HasSerializedObject,
        SettingProvenance ColorSpaceProvenance,
        SettingProvenance GraphicsJobsProvenance);

    internal readonly record struct StrippedLightweightPipelineData(
        PPtr<MonoBehaviour>[] Renderers,
        int DefaultRendererIndex,
        bool RequireDepthTexture,
        bool RequireOpaqueTexture,
        bool SupportsHdr,
        float RenderScale = 1f,
        int MsaaSampleCount = 1,
        int AssetVersion = 4,
        int AdditionalLightsRenderingMode = 1);

    internal readonly record struct StrippedLightweightCameraData(
        bool RenderShadows,
        int RequiresDepthTextureOption,
        int RequiresOpaqueTextureOption,
        int RendererIndex = -1);

    internal readonly record struct StrippedLegacyLightData(
        bool UsePipelineSettings,
        int AdditionalLightsShadowResolutionTier = 2);

    internal static bool IsLwrpNamespace(string? ns) =>
        ns is LwrpNamespace or LegacyLwrpNamespace;

    internal readonly record struct StrippedUniversalPipelineData(
        PPtr<MonoBehaviour>[] Renderers,
        int DefaultRendererIndex,
        bool RequireDepthTexture,
        bool RequireOpaqueTexture,
        bool SupportsHdr,
        int ColorGradingMode,
        bool ReflectionProbeBlending = true,
        bool ReflectionProbeBoxProjection = true,
        bool ReflectionProbeAtlas = false,
        PPtr<MonoBehaviour>? DefaultVolumeProfile = null,
        int AdditionalLightsRenderingMode = 1,
        bool UseRenderingLayers = false,
        int AssetVersion = 0);

    internal readonly record struct StrippedUniversalCameraData(
        bool IsOverlay,
        int RendererIndex,
        uint VolumeLayerMask = 1u,
        PPtr<Transform>? VolumeTrigger = null,
        bool RenderPostProcessing = false,
        bool RenderShadows = true,
        int RequiresDepthTextureOption = 2,
        int RequiresOpaqueTextureOption = 2,
        bool StopNaN = false,
        int AntialiasingMode = 0,
        int AntialiasingQuality = 1,
        PPtr<MonoBehaviour>[]? OverlayCameras = null,
        bool ClearDepth = true);

    internal readonly record struct StrippedUniversalRendererData(
        int RenderingMode,
        PPtr<MonoBehaviour>[] RendererFeatures);

    internal readonly record struct StrippedUrpDecalRendererFeatureData(
        bool Active,
        int Technique,
        float MaxDrawDistance,
        bool DecalLayers,
        int DBufferSurfaceData,
        int ScreenSpaceNormalBlend);

    internal readonly record struct StrippedUrpSsaoFeatureData(
        bool Active,
        float Intensity,
        float Radius,
        float DirectLightingStrength,
        bool Downsample = true,
        bool AfterOpaque = false,
        int Source = 0,
        int NormalSamples = 0,
        int SampleCount = 0,
        int AOMethod = 0);

    internal static string PipelineName(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (UniversalNamespace, "UniversalRenderPipelineAsset") => Universal,
        ("UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline", "HDRenderPipelineAsset") => HighDefinition,
        (LwrpNamespace or LegacyLwrpNamespace, "LightweightRenderPipelineAsset") => Lightweight,
        _ => $"Custom SRP ({script.m_ClassName})"
    };

    internal static string RendererName(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (UniversalNamespace or "UnityEngine.Experimental.Rendering.Universal" or LwrpNamespace or LegacyLwrpNamespace, "Renderer2DData") => Renderer2D,
        (UniversalNamespace or LwrpNamespace or LegacyLwrpNamespace, "UniversalRendererData" or "ForwardRendererData" or "LightweightForwardRendererData") => UniversalRenderer,
        _ => script.m_ClassName
    };

    internal static (PPtr<MonoBehaviour>[] Renderers, int DefaultIndex) ReadRendererList(MonoBehaviour asset, IDictionary fields)
    {
        if (fields["m_RendererDataList"] is not IList list || fields["m_DefaultRendererIndex"] is not int index ||
            (uint)index >= (uint)list.Count)
            throw new InvalidDataException($"Invalid renderer list or default renderer index on '{asset.m_Name}'.");
        var pointers = new PPtr<MonoBehaviour>[list.Count];
        for (int i = 0; i < pointers.Length; i++)
            pointers[i] = Pointer(list[i], asset.assetsFile);
        return (pointers, index);
    }

    internal static bool TryReadStrippedUniversalPipeline(MonoBehaviour asset, out StrippedUniversalPipelineData data) =>
        TryReadStrippedUniversalPipeline(asset, script: null, out data);

    internal static bool TryReadStrippedUniversalPipeline(
        MonoBehaviour asset,
        MonoScript? script,
        out StrippedUniversalPipelineData data)
    {
        data = default;
        var serializedType = asset.serializedType;
        string oldHash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? []);
        bool matchedByScript = script is { m_Namespace: UniversalNamespace, m_ClassName: "UniversalRenderPipelineAsset" };
        bool matchedByUrp14Hash = oldHash == Urp14PipelineAssetTypeHash
            && (serializedType?.m_ScriptID is not { Length: > 0 } scriptId
                || Convert.ToHexString(scriptId) == UniversalPipelineAssetScriptHash);
        if (!matchedByScript && !matchedByUrp14Hash)
            return false;

        if (!TryGetObjectInfo(asset, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        SkipMonoBehaviourHeader(reader, end, "UniversalRenderPipelineAsset");

        // URP 7-9 (Unity 2019.3-2019.4 / 2020.1) omitted k_AssetPreviousVersion; URP 7.0-7.1 also used a single
        // m_RendererData PPtr before m_RendererDataList was introduced in URP 7.2.
        long bodyStart = reader.Position;
        int majorVersion = file.version is { Length: > 0 } fv ? fv[0] : 0;
        int minorVersion = file.version is { Length: > 1 } fv2 ? fv2[1] : 0;
        bool preferLegacyUrp7To9 = !matchedByUrp14Hash && majorVersion > 0
            && (majorVersion < 2020 || (majorVersion == 2020 && minorVersion < 2));

        if (preferLegacyUrp7To9 && TryReadStrippedUrp7To9PipelineBody(reader, file, bodyStart, end, out data))
            return true;

        // URP 10-17 common prefix:
        // +0: k_AssetVersion (4), +4: k_AssetPreviousVersion (4), +8: m_RendererType (4),
        // +12: obsolete m_RendererData PPtr (12), +24: m_RendererDataList count (4) + 12B * count,
        // followed by m_DefaultRendererIndex (4), m_RequireDepthTexture (4), m_RequireOpaqueTexture (4),
        // m_OpaqueDownsampling (4), m_SupportsTerrainHoles (4), m_SupportsHDR (4), ...
        reader.Position = bodyStart;
        const int headerBeforeRendererList = 3 * sizeof(int) + 12;
        const int urp14PostListFixedBytes = 284;
        const int urp14ColorGradingModeOffset = 212;
        if (end - reader.Position >= headerBeforeRendererList + sizeof(int))
        {
            int assetVersion = reader.ReadInt32();
            reader.Position += 2 * sizeof(int) + 12; // k_AssetPreviousVersion, m_RendererType, obsolete m_RendererData
            int rendererCount = reader.ReadInt32();
            long remainingAfterCount = end - reader.Position;
            bool validUrp10Count = rendererCount >= 0 && (long)rendererCount * 12 <= remainingAfterCount;
            if (!validUrp10Count)
            {
                if (matchedByUrp14Hash)
                    throw new InvalidDataException($"Invalid UniversalRenderPipelineAsset layout in '{file.fileName}'.");
                if (!preferLegacyUrp7To9 && TryReadStrippedUrp7To9PipelineBody(reader, file, bodyStart, end, out data))
                    return true;
                return false;
            }

            long postListBytes = remainingAfterCount - (long)rendererCount * 12;
            if (matchedByUrp14Hash && !matchedByScript && postListBytes != urp14PostListFixedBytes)
                throw new InvalidDataException($"Invalid UniversalRenderPipelineAsset layout in '{file.fileName}'.");
            if (postListBytes < 24)
            {
                if (!preferLegacyUrp7To9 && TryReadStrippedUrp7To9PipelineBody(reader, file, bodyStart, end, out data))
                    return true;
                return false;
            }

            var renderers = new PPtr<MonoBehaviour>[rendererCount];
            bool allFileIdsValid = true;
            for (int i = 0; i < rendererCount; i++)
            {
                renderers[i] = new PPtr<MonoBehaviour>(reader);
                if (!IsValidExternalFileId(file, renderers[i].m_FileID))
                    allFileIdsValid = false;
            }

            long postListStart = reader.Position;
            int defaultIndex = reader.ReadInt32();
            if (!allFileIdsValid || (uint)defaultIndex >= (uint)rendererCount)
            {
                if (!matchedByUrp14Hash && !preferLegacyUrp7To9 && TryReadStrippedUrp7To9PipelineBody(reader, file, bodyStart, end, out data))
                    return true;
                throw new InvalidDataException($"Invalid renderer list or default renderer index on '{asset.m_Name}'.");
            }

            bool requireDepthTexture = ReadAlignedBool(reader, end, "UniversalRenderPipelineAsset");
            bool requireOpaqueTexture = ReadAlignedBool(reader, end, "UniversalRenderPipelineAsset");
            reader.Position += 2 * sizeof(int); // m_OpaqueDownsampling, m_SupportsTerrainHoles
            bool supportsHdr = ReadAlignedBool(reader, end, "UniversalRenderPipelineAsset");

            int colorGradingMode = 0;
            if (postListBytes == urp14PostListFixedBytes)
            {
                reader.Position = postListStart + urp14ColorGradingModeOffset;
                colorGradingMode = reader.ReadInt32();
                if (colorGradingMode is not (0 or 1))
                    throw new InvalidDataException($"Invalid m_ColorGradingMode on '{asset.m_Name}'.");
            }
            else if (TryScanColorGradingMode(reader, postListStart, end, out int scannedMode))
            {
                colorGradingMode = scannedMode;
            }

            bool probeBlending = true;
            bool probeBoxProjection = true;
            bool probeAtlas = false;
            int additionalLightsMode = 1;
            TryScanReflectionProbeFlags(reader, postListStart, end, assetVersion, ref probeBlending, ref probeBoxProjection, ref probeAtlas, ref additionalLightsMode);
            bool useRenderingLayers = TryScanUseRenderingLayers(reader, postListStart, end, assetVersion);

            PPtr<MonoBehaviour>? defaultVolumeProfile = null;
            if (assetVersion >= 12)
            {
                defaultVolumeProfile = TryScanUrp17AssetVolumeProfile(reader, file, postListStart, end);
            }

            data = new StrippedUniversalPipelineData(
                renderers,
                defaultIndex,
                requireDepthTexture,
                requireOpaqueTexture,
                supportsHdr,
                colorGradingMode,
                probeBlending,
                probeBoxProjection,
                probeAtlas,
                defaultVolumeProfile,
                additionalLightsMode,
                useRenderingLayers,
                assetVersion);
            return true;
        }

        if (matchedByUrp14Hash)
            throw new InvalidDataException($"Invalid UniversalRenderPipelineAsset layout in '{file.fileName}'.");
        return !preferLegacyUrp7To9 && TryReadStrippedUrp7To9PipelineBody(reader, file, bodyStart, end, out data);
    }

    private static bool TryReadStrippedUrp7To9PipelineBody(
        ObjectReader reader,
        SerializedFile file,
        long bodyStart,
        long end,
        out StrippedUniversalPipelineData data)
    {
        data = default;
        long bodySize = end - bodyStart;
        if (bodySize < 44)
            return false;

        // URP 7.2-9.x (k_AssetVersion 4..7, without k_AssetPreviousVersion).
        reader.Position = bodyStart;
        int assetVersion = reader.ReadInt32();
        int rendererType = reader.ReadInt32();
        if (assetVersion is >= 1 and <= 9 && rendererType is >= 0 and <= 2)
        {
            var singlePtr = new PPtr<MonoBehaviour>(reader);
            if (IsValidExternalFileId(file, singlePtr.m_FileID))
            {
                long afterSingle = reader.Position; // bodyStart + 20
                int listCount = reader.ReadInt32();
                long remaining = end - reader.Position;
                if (listCount >= 1 && (long)listCount * 12 + 24 <= remaining)
                {
                    var renderers = new PPtr<MonoBehaviour>[listCount];
                    bool ptrsValid = true;
                    for (int i = 0; i < listCount; i++)
                    {
                        renderers[i] = new PPtr<MonoBehaviour>(reader);
                        if (!IsValidExternalFileId(file, renderers[i].m_FileID))
                        {
                            ptrsValid = false;
                            break;
                        }
                    }

                    if (ptrsValid)
                    {
                        long postListStart = reader.Position;
                        int defaultIdx = reader.ReadInt32();
                        int reqDepth = reader.ReadInt32();
                        int reqOpaque = reader.ReadInt32();
                        int downsampling = reader.ReadInt32();
                        int terrainHoles = reader.ReadInt32();
                        int hdr = reader.ReadInt32();
                        if ((uint)defaultIdx < (uint)listCount
                            && (reqDepth is 0 or 1)
                            && (reqOpaque is 0 or 1)
                            && (downsampling is >= 0 and <= 3)
                            && (terrainHoles is 0 or 1)
                            && (hdr is 0 or 1))
                        {
                            int colorGrading = 0;
                            if (TryScanColorGradingMode(reader, postListStart, end, out int scannedMode))
                                colorGrading = scannedMode;
                            int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, postListStart + 24, end);
                            data = new StrippedUniversalPipelineData(
                                renderers,
                                defaultIdx,
                                reqDepth != 0,
                                reqOpaque != 0,
                                hdr != 0,
                                colorGrading,
                                AdditionalLightsRenderingMode: addLightsMode,
                                AssetVersion: assetVersion);
                            return true;
                        }
                    }
                }

                // 2. URP 7.0-7.1 (single m_RendererData PPtr, NO m_RendererDataList):
                // +20: m_RequireDepthTexture(4), +24: m_RequireOpaqueTexture(4), +28: m_OpaqueDownsampling(4),
                // +32: m_SupportsTerrainHoles(4) or m_SupportsHDR(4), followed by m_MSAA (1/2/4/8) & m_RenderScale.
                reader.Position = afterSingle;
                if (end - reader.Position >= 28)
                {
                    int reqDepth = reader.ReadInt32();
                    int reqOpaque = reader.ReadInt32();
                    int downsampling = reader.ReadInt32();
                    int w3 = reader.ReadInt32();
                    int w4 = reader.ReadInt32();
                    int w5 = reader.ReadInt32();
                    float f6 = reader.ReadSingle();
                    if ((reqDepth is 0 or 1) && (reqOpaque is 0 or 1) && (downsampling is >= 0 and <= 3))
                    {
                        bool matchedSingle = false;
                        bool supportsHdr = false;
                        // Variant 7.1 (with m_SupportsTerrainHoles): w3=terrainHoles(0/1), w4=hdr(0/1), w5=msaa(1/2/4/8), f6=renderScale
                        if ((w3 is 0 or 1) && (w4 is 0 or 1) && (w5 is 1 or 2 or 4 or 8) && float.IsFinite(f6) && f6 is >= 0.05f and <= 4f)
                        {
                            supportsHdr = w4 != 0;
                            matchedSingle = true;
                        }
                        // Variant 7.0 (without m_SupportsTerrainHoles): w3=hdr(0/1), w4=msaa(1/2/4/8), w5=renderScale
                        else if (w3 is 0 or 1 && w4 is 1 or 2 or 4 or 8)
                        {
                            float rs = BitConverter.Int32BitsToSingle(w5);
                            if (float.IsFinite(rs) && rs is >= 0.05f and <= 4f)
                            {
                                supportsHdr = w3 != 0;
                                matchedSingle = true;
                            }
                        }

                        if (matchedSingle)
                        {
                            int colorGrading = 0;
                            if (TryScanColorGradingMode(reader, afterSingle, end, out int scannedMode))
                                colorGrading = scannedMode;
                            int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, afterSingle + 16, end);
                            var renderers = singlePtr.IsNull ? Array.Empty<PPtr<MonoBehaviour>>() : [singlePtr];
                            data = new StrippedUniversalPipelineData(
                                renderers,
                                0,
                                reqDepth != 0,
                                reqOpaque != 0,
                                supportsHdr,
                                colorGrading,
                                AdditionalLightsRenderingMode: addLightsMode,
                                AssetVersion: assetVersion);
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    internal static bool TryReadStrippedLightweightPipeline(MonoBehaviour asset, out StrippedLightweightPipelineData data) =>
        TryReadStrippedLightweightPipeline(asset, script: null, out data);

    internal static bool TryReadStrippedLightweightPipeline(
        MonoBehaviour asset,
        MonoScript? script,
        out StrippedLightweightPipelineData data)
    {
        data = default;
        var serializedType = asset.serializedType;
        string oldHash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? []);
        bool matchedByScript = script is { m_ClassName: "LightweightRenderPipelineAsset" } && IsLwrpNamespace(script.m_Namespace);
        bool matchedByHash = oldHash == LwrpPipelineAssetTypeHash;
        if (!matchedByScript && !matchedByHash)
            return false;

        if (!TryGetObjectInfo(asset, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, "LightweightRenderPipelineAsset");
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodyStart = reader.Position;
        long bodySize = end - bodyStart;
        if (bodySize < 32)
            return false;

        int assetVersion = reader.ReadInt32();
        if (assetVersion is < 1 or > 8)
            return false;

        // Layout A: LWRP 4.x/5.x (2018.4-2019.1, incl. hash 1B78A74E82D9BB702AAF61FEDD85544E):
        // +0: k_AssetVersion, +4: m_RequireDepthTexture, +8: m_RequireOpaqueTexture, +12: m_OpaqueDownsampling,
        // +16: [optional m_SupportsTerrainHoles], m_SupportsHDR, m_RenderScale, m_MSAA (or m_MSAA, m_RenderScale).
        reader.Position = bodyStart + 4;
        if (end - reader.Position >= 28)
        {
            int reqDepth = reader.ReadInt32();
            int reqOpaque = reader.ReadInt32();
            int downsampling = reader.ReadInt32();
            int w3 = reader.ReadInt32();
            int w4 = reader.ReadInt32();
            int w5 = reader.ReadInt32();
            int w6 = reader.ReadInt32();
            if ((reqDepth is 0 or 1) && (reqOpaque is 0 or 1) && (downsampling is >= 0 and <= 3))
            {
                // Variant A1 (with padding/terrainHoles at +16, HDR at +20, RenderScale at +24, MSAA at +28): matches 1B78A74E82D9BB702AAF61FEDD85544E.
                float rs5 = BitConverter.Int32BitsToSingle(w5);
                if ((w3 is 0 or 1) && (w4 is 0 or 1) && float.IsFinite(rs5) && rs5 is >= 0.05f and <= 4f && (w6 is 1 or 2 or 4 or 8))
                {
                    int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, reader.Position, end);
                    data = new StrippedLightweightPipelineData([], 0, reqDepth != 0, reqOpaque != 0, w4 != 0, rs5, w6, assetVersion, addLightsMode);
                    return true;
                }
                // Variant A2 (HDR at +16, RenderScale at +20, MSAA at +24):
                float rs4 = BitConverter.Int32BitsToSingle(w4);
                if ((w3 is 0 or 1) && float.IsFinite(rs4) && rs4 is >= 0.05f and <= 4f && (w5 is 1 or 2 or 4 or 8))
                {
                    int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, bodyStart + 28, end);
                    data = new StrippedLightweightPipelineData([], 0, reqDepth != 0, reqOpaque != 0, w3 != 0, rs4, w5, assetVersion, addLightsMode);
                    return true;
                }
                // Variant A3 (HDR at +16, MSAA at +20, RenderScale at +24):
                if ((w3 is 0 or 1) && (w4 is 1 or 2 or 4 or 8) && float.IsFinite(rs5) && rs5 is >= 0.05f and <= 4f)
                {
                    int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, bodyStart + 28, end);
                    data = new StrippedLightweightPipelineData([], 0, reqDepth != 0, reqOpaque != 0, w3 != 0, rs5, w4, assetVersion, addLightsMode);
                    return true;
                }
            }
        }

        // Layout B: LWRP 6.x (2019.1-2019.2) with m_RendererType + m_RendererData PPtr right after k_AssetVersion:
        reader.Position = bodyStart + 4;
        if (end - reader.Position >= 40)
        {
            int rendererType = reader.ReadInt32();
            var rendererPtr = new PPtr<MonoBehaviour>(reader);
            if (rendererType is >= 0 and <= 2 && IsValidExternalFileId(file, rendererPtr.m_FileID))
            {
                int reqDepth = reader.ReadInt32();
                int reqOpaque = reader.ReadInt32();
                int downsampling = reader.ReadInt32();
                int w3 = reader.ReadInt32();
                int w4 = reader.ReadInt32();
                int w5 = reader.ReadInt32();
                if ((reqDepth is 0 or 1) && (reqOpaque is 0 or 1) && (downsampling is >= 0 and <= 3))
                {
                    float rs4 = BitConverter.Int32BitsToSingle(w4);
                    float rs5 = BitConverter.Int32BitsToSingle(w5);
                    if ((w3 is 0 or 1) && (w4 is 1 or 2 or 4 or 8) && float.IsFinite(rs5) && rs5 is >= 0.05f and <= 4f)
                    {
                        int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, reader.Position, end);
                        var renderers = rendererPtr.IsNull ? Array.Empty<PPtr<MonoBehaviour>>() : [rendererPtr];
                        data = new StrippedLightweightPipelineData(renderers, 0, reqDepth != 0, reqOpaque != 0, w3 != 0, rs5, w4, assetVersion, addLightsMode);
                        return true;
                    }
                    if ((w3 is 0 or 1) && float.IsFinite(rs4) && rs4 is >= 0.05f and <= 4f && (w5 is 1 or 2 or 4 or 8))
                    {
                        int addLightsMode = TryScanLegacyAdditionalLightsMode(reader, reader.Position, end);
                        var renderers = rendererPtr.IsNull ? Array.Empty<PPtr<MonoBehaviour>>() : [rendererPtr];
                        data = new StrippedLightweightPipelineData(renderers, 0, reqDepth != 0, reqOpaque != 0, w3 != 0, rs4, w5, assetVersion, addLightsMode);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static bool TryReadStrippedLightweightCameraData(MonoBehaviour component, out StrippedLightweightCameraData data) =>
        TryReadStrippedLightweightCameraData(component, script: null, out data);

    internal static bool TryReadStrippedLightweightCameraData(
        MonoBehaviour component,
        MonoScript? script,
        out StrippedLightweightCameraData data)
    {
        data = default;
        var serializedType = component.serializedType;
        string oldHash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? []);
        bool matchedByScript = script is { m_ClassName: "LWRPAdditionalCameraData" or "LightweightAdditionalCameraData" }
            && IsLwrpNamespace(script.m_Namespace);
        bool matchedByHash = oldHash == LwrpCameraDataTypeHash;
        if (!matchedByScript && !matchedByHash)
            return false;

        if (!TryGetObjectInfo(component, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, "LWRPAdditionalCameraData");
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodyStart = reader.Position;
        long bodySize = end - bodyStart;
        if (bodySize < 12)
            return false;

        int renderShadows = reader.ReadInt32();
        int depthOpt = reader.ReadInt32();
        int opaqueOpt = reader.ReadInt32();
        if ((renderShadows is not (0 or 1)) || depthOpt is < 0 or > 2 || opaqueOpt is < 0 or > 2)
            return false;

        int rendererIndex = -1;
        if (bodySize >= 28 && !matchedByHash)
        {
            int candidateIdx = reader.ReadInt32();
            if (candidateIdx >= -1)
                rendererIndex = candidateIdx;
        }

        data = new StrippedLightweightCameraData(renderShadows != 0, depthOpt, opaqueOpt, rendererIndex);
        return true;
    }

    internal static bool TryReadStrippedLegacyLightData(
        MonoBehaviour component,
        MonoScript? script,
        out StrippedLegacyLightData data)
    {
        data = default;
        bool isLwrpLight = script is { m_ClassName: "LWRPAdditionalLightData" or "LightweightAdditionalLightData" }
            && IsLwrpNamespace(script.m_Namespace);
        bool isUrpLight = script is { m_Namespace: UniversalNamespace, m_ClassName: "UniversalAdditionalLightData" };
        if (!isLwrpLight && !isUrpLight)
            return false;

        if (!TryGetObjectInfo(component, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, script!.m_ClassName);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodySize = end - reader.Position;
        if (bodySize < 4)
            return false;

        int w0 = reader.ReadInt32();
        // LWRP 5-6 & URP 7-9: body is 4B (m_UsePipelineSettings: 0/1) or 8B (m_UsePipelineSettings + m_Version).
        if (bodySize <= 8)
        {
            if (w0 is 0 or 1)
            {
                if (bodySize == 8)
                {
                    int w1 = reader.ReadInt32();
                    if (w1 < 0)
                        return false;
                }
                data = new StrippedLegacyLightData(w0 != 0, AdditionalLightsShadowResolutionTier: 2);
                return true;
            }
            return false;
        }

        // URP 10-17: +0 m_Version (>= 1), +4 m_UsePipelineSettings (0/1), +8 m_AdditionalLightsShadowResolutionTier (0..2).
        // Fail closed if a >= 12B URP 10-17 light payload carries out-of-range fields rather than misreading m_Version as a bool.
        if (isUrpLight && bodySize >= 12 && w0 >= 1)
        {
            int usePipe = reader.ReadInt32();
            int tier = reader.ReadInt32();
            if ((usePipe is 0 or 1) && (tier is >= 0 and <= 2))
            {
                data = new StrippedLegacyLightData(usePipe != 0, tier);
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadStrippedUniversalCameraData(MonoBehaviour component, out StrippedUniversalCameraData data) =>
        TryReadStrippedUniversalCameraData(component, script: null, out data);

    internal static bool TryReadStrippedUniversalCameraData(
        MonoBehaviour component,
        MonoScript? script,
        out StrippedUniversalCameraData data)
    {
        data = default;
        var serializedType = component.serializedType;
        string oldHash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? []);
        bool matchedByScript = script is { m_Namespace: UniversalNamespace, m_ClassName: "UniversalAdditionalCameraData" };
        bool matchedByLegacyHash = oldHash is Urp14CameraDataTypeHashA or Urp14CameraDataTypeHashB
            && (serializedType?.m_ScriptID is not { Length: > 0 } scriptId
                || Convert.ToHexString(scriptId) == UniversalCameraDataScriptHash);
        if (!matchedByScript && !matchedByLegacyHash)
            return false;

        if (!TryGetObjectInfo(component, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        SkipMonoBehaviourHeader(reader, end, "UniversalAdditionalCameraData");

        long bodyStart = reader.Position;
        int majorVersion = file.version is { Length: > 0 } fv ? fv[0] : 0;
        int minorVersion = file.version is { Length: > 1 } fv2 ? fv2[1] : 0;
        bool preferLegacyUrp7To9 = !matchedByLegacyHash && majorVersion > 0
            && (majorVersion < 2020 || (majorVersion == 2020 && minorVersion < 2));

        if (preferLegacyUrp7To9 && TryReadStrippedUrp7To9CameraDataBody(reader, file, bodyStart, end, out data))
            return true;

        // URP 10-17 UniversalAdditionalCameraData layout:
        // +0: m_RenderShadows (4), +4: m_RequiresDepthTextureOption (4), +8: m_RequiresOpaqueTextureOption (4),
        // +12: m_CameraType (4), +16: m_Cameras count (4) + 12B * count,
        // immediately followed by:
        // +0: m_RendererIndex (4), +4: m_VolumeLayerMask (4U), +8: m_VolumeTrigger (12B PPtr),
        // +20: m_VolumeFrameworkUpdateModeOption (4), +24: m_RenderPostProcessing (4B).
        reader.Position = bodyStart;
        const int minPostCamerasBytes = 28;
        const int urp14PostCamerasBytes = 128;
        if (end - reader.Position < 5 * sizeof(int))
        {
            if (matchedByLegacyHash)
                throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");
            return !preferLegacyUrp7To9 && TryReadStrippedUrp7To9CameraDataBody(reader, file, bodyStart, end, out data);
        }
        int rawRenderShadows = reader.ReadInt32();
        int rawDepthOpt = reader.ReadInt32();
        int rawOpaqueOpt = reader.ReadInt32();
        bool renderShadows = rawRenderShadows is 0 or 1 ? rawRenderShadows != 0 : true;
        int depthOpt = rawDepthOpt is >= 0 and <= 2 ? rawDepthOpt : 2;
        int opaqueOpt = rawOpaqueOpt is >= 0 and <= 2 ? rawOpaqueOpt : 2;
        int cameraType = reader.ReadInt32();
        if (cameraType is not (0 or 1))
        {
            if (matchedByLegacyHash)
                throw new InvalidDataException($"Invalid m_CameraType in '{file.fileName}' #{component.m_PathID}.");
            return !preferLegacyUrp7To9 && TryReadStrippedUrp7To9CameraDataBody(reader, file, bodyStart, end, out data);
        }
        int cameraCount = reader.ReadInt32();
        long remaining = end - reader.Position;
        if (cameraCount < 0 || (long)cameraCount * 12 + minPostCamerasBytes > remaining)
        {
            if (matchedByLegacyHash)
                throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");
            return !preferLegacyUrp7To9 && TryReadStrippedUrp7To9CameraDataBody(reader, file, bodyStart, end, out data);
        }

        long postCamerasBytes = remaining - (long)cameraCount * 12;
        if (matchedByLegacyHash && !matchedByScript && postCamerasBytes != urp14PostCamerasBytes)
            throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");

        PPtr<MonoBehaviour>[]? overlayCameras = null;
        if (cameraCount > 0)
        {
            var list = new List<PPtr<MonoBehaviour>>(cameraCount);
            for (int i = 0; i < cameraCount; i++)
            {
                var camPtr = new PPtr<MonoBehaviour>(reader);
                if (!camPtr.IsNull && IsValidExternalFileId(file, camPtr.m_FileID))
                    list.Add(camPtr);
            }
            if (list.Count > 0)
                overlayCameras = list.ToArray();
        }
        int rendererIndex = reader.ReadInt32();
        uint volumeLayerMask = reader.ReadUInt32();
        var volumeTrigger = new PPtr<Transform>(reader);
        int volumeUpdateMode = reader.ReadInt32();
        if (volumeUpdateMode is < 0 or > 2)
            return !preferLegacyUrp7To9 && TryReadStrippedUrp7To9CameraDataBody(reader, file, bodyStart, end, out data);
        byte postByte = reader.ReadByte();
        if (postByte > 1)
            return !preferLegacyUrp7To9 && TryReadStrippedUrp7To9CameraDataBody(reader, file, bodyStart, end, out data);
        reader.AlignStream();

        int aaMode = 0;
        int aaQuality = 1;
        bool stopNaN = false;
        bool clearDepth = true;
        if (end - reader.Position >= 8)
        {
            int rawAa = reader.ReadInt32();
            int rawAaq = reader.ReadInt32();
            if (rawAa is >= 0 and <= 4 && rawAaq is >= 0 and <= 2)
            {
                aaMode = rawAa;
                aaQuality = rawAaq;
                if (end - reader.Position >= 4)
                {
                    int rawStop = reader.ReadInt32();
                    if (rawStop is 0 or 1)
                    {
                        stopNaN = rawStop != 0;
                        if (end - reader.Position >= 8)
                        {
                            int rawDithering = reader.ReadInt32();
                            int rawClearDepth = reader.ReadInt32();
                            if ((rawDithering is 0 or 1) && (rawClearDepth is 0 or 1))
                            {
                                clearDepth = rawClearDepth != 0;
                            }
                        }
                    }
                }
            }
        }

        data = new StrippedUniversalCameraData(
            cameraType == 1,
            rendererIndex,
            volumeLayerMask,
            volumeTrigger,
            postByte != 0,
            renderShadows,
            depthOpt,
            opaqueOpt,
            stopNaN,
            aaMode,
            aaQuality,
            overlayCameras,
            clearDepth);
        return true;
    }

    private static bool TryReadStrippedUrp7To9CameraDataBody(
        ObjectReader reader,
        SerializedFile file,
        long bodyStart,
        long end,
        out StrippedUniversalCameraData data)
    {
        data = default;
        long bodySize = end - bodyStart;
        if (bodySize < 36)
            return false;

        reader.Position = bodyStart;
        int renderShadows = reader.ReadInt32();
        int depthOpt = reader.ReadInt32();
        int opaqueOpt = reader.ReadInt32();
        if ((renderShadows is not (0 or 1)) || depthOpt is < 0 or > 2 || opaqueOpt is < 0 or > 2)
            return false;

        // URP 7.2-9.x (camera stacking present, without m_VolumeFrameworkUpdateModeOption).
        if (end - reader.Position >= 2 * sizeof(int))
        {
            int camType = reader.ReadInt32();
            int camCount = reader.ReadInt32();
            long remaining = end - reader.Position;
            if ((camType is 0 or 1) && camCount >= 0 && (long)camCount * 12 + 24 <= remaining)
            {
                long postBytes = remaining - (long)camCount * 12;
                if (postBytes >= 24)
                {
                    bool ptrsValid = true;
                    List<PPtr<MonoBehaviour>>? candidateCams = camCount > 0 ? new List<PPtr<MonoBehaviour>>(camCount) : null;
                    for (int i = 0; i < camCount; i++)
                    {
                        var camPtr = new PPtr<MonoBehaviour>(reader);
                        if (!IsValidExternalFileId(file, camPtr.m_FileID))
                        {
                            ptrsValid = false;
                            break;
                        }
                        if (!camPtr.IsNull)
                            candidateCams!.Add(camPtr);
                    }

                    if (ptrsValid)
                    {
                        int rendererIdx = reader.ReadInt32();
                        uint volMask = reader.ReadUInt32();
                        var volTrigger = new PPtr<Transform>(reader);
                        int postProc = reader.ReadInt32();
                        int aa = 0;
                        int aaQ = 1;
                        bool stopNaN = false;
                        bool clearDepth = true;
                        bool aaValid = true;
                        if (end - reader.Position >= 8)
                        {
                            int rawAa = reader.ReadInt32();
                            int rawAaQ = reader.ReadInt32();
                            aaValid = rawAa is >= 0 and <= 4 && rawAaQ is >= 0 and <= 2;
                            if (aaValid)
                            {
                                aa = rawAa;
                                aaQ = rawAaQ;
                                if (end - reader.Position >= 4)
                                {
                                    int rawStop = reader.ReadInt32();
                                    if (rawStop is 0 or 1)
                                    {
                                        stopNaN = rawStop != 0;
                                        if (end - reader.Position >= 8)
                                        {
                                            int rawDithering = reader.ReadInt32();
                                            int rawClearDepth = reader.ReadInt32();
                                            if ((rawDithering is 0 or 1) && (rawClearDepth is 0 or 1))
                                                clearDepth = rawClearDepth != 0;
                                        }
                                    }
                                }
                            }
                        }
                        if (rendererIdx >= -1
                            && IsValidExternalFileId(file, volTrigger.m_FileID)
                            && (postProc is 0 or 1)
                            && aaValid)
                        {
                            data = new StrippedUniversalCameraData(
                                camType == 1,
                                rendererIdx,
                                volMask,
                                volTrigger,
                                postProc != 0,
                                renderShadows != 0,
                                depthOpt,
                                opaqueOpt,
                                stopNaN,
                                aa,
                                aaQ,
                                candidateCams is { Count: > 0 } ? candidateCams.ToArray() : null,
                                clearDepth);
                            return true;
                        }
                    }
                }
            }
        }

        // URP 7.0-7.1 (pre-camera-stacking).
        reader.Position = bodyStart + 12;
        if (end - reader.Position >= 24)
        {
            int rendererIdx = reader.ReadInt32();
            uint volMask = reader.ReadUInt32();
            var volTrigger = new PPtr<Transform>(reader);
            int postProc = reader.ReadInt32();
            int aa = 0;
            int aaQ = 1;
            bool stopNaN = false;
            bool clearDepth = true;
            bool aaValid = true;
            if (end - reader.Position >= 8)
            {
                int rawAa = reader.ReadInt32();
                int rawAaQ = reader.ReadInt32();
                aaValid = rawAa is >= 0 and <= 4 && rawAaQ is >= 0 and <= 2;
                if (aaValid)
                {
                    aa = rawAa;
                    aaQ = rawAaQ;
                    if (end - reader.Position >= 4)
                    {
                        int rawStop = reader.ReadInt32();
                        if (rawStop is 0 or 1)
                        {
                            stopNaN = rawStop != 0;
                            if (end - reader.Position >= 8)
                            {
                                int rawDithering = reader.ReadInt32();
                                int rawClearDepth = reader.ReadInt32();
                                if ((rawDithering is 0 or 1) && (rawClearDepth is 0 or 1))
                                    clearDepth = rawClearDepth != 0;
                            }
                        }
                    }
                }
            }
            if (rendererIdx >= -1
                && IsValidExternalFileId(file, volTrigger.m_FileID)
                && (postProc is 0 or 1)
                && aaValid)
            {
                data = new StrippedUniversalCameraData(
                    false,
                    rendererIdx,
                    volMask,
                    volTrigger,
                    postProc != 0,
                    renderShadows != 0,
                    depthOpt,
                    opaqueOpt,
                    stopNaN,
                    aa,
                    aaQ,
                    OverlayCameras: null,
                    ClearDepth: clearDepth);
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadStrippedUniversalRendererData(
        MonoBehaviour rendererAsset,
        MonoScript? script,
        out StrippedUniversalRendererData data)
    {
        if (TryReadStrippedUniversalRendererDetails(rendererAsset, script, out var details))
        {
            data = new StrippedUniversalRendererData(details.RenderingMode, details.RendererFeatures);
            return true;
        }
        data = default;
        return false;
    }

    internal static bool TryReadStrippedUniversalRendererDetails(
        MonoBehaviour rendererAsset,
        MonoScript? script,
        out StrippedUniversalRendererDetails data)
    {
        data = default;
        bool is2D = script is { m_ClassName: "Renderer2DData" }
            && (script.m_Namespace is UniversalNamespace or "UnityEngine.Experimental.Rendering.Universal" or LwrpNamespace or LegacyLwrpNamespace);
        bool isUrpRenderer = script is { m_Namespace: UniversalNamespace, m_ClassName: "UniversalRendererData" or "ForwardRendererData" };
        bool isLwrpRenderer = script is { m_ClassName: "ForwardRendererData" or "LightweightForwardRendererData" }
            && IsLwrpNamespace(script.m_Namespace);
        if (!isUrpRenderer && !isLwrpRenderer && !is2D)
            return false;

        if (!TryGetObjectInfo(rendererAsset, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, script!.m_ClassName);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodyStart = reader.Position;
        long bodySize = end - bodyStart;
        if (bodySize < 4)
            return false;

        int majorVersion = file.version is { Length: > 0 } v ? v[0] : 0;
        int[] candidatePrefixes = isLwrpRenderer || is2D || script!.m_ClassName == "ForwardRendererData"
            ? [0, 12, 24]
            : majorVersion >= 6000
                ? [24, 12, 0]
                : majorVersion >= 2022
                    ? [12, 24, 0]
                    : [0, 12, 24];

        PPtr<MonoBehaviour>[]? features = null;
        long[]? featureMap = null;
        PPtr<MonoBehaviour>[]? emptyMappedFallback = null;
        foreach (int prefix in candidatePrefixes)
        {
            if (TryReadRendererFeaturesAt(reader, file, bodyStart + prefix, end, out var parsedFeatures, out var parsedMap))
            {
                if (parsedFeatures.Length > 0)
                {
                    features = parsedFeatures;
                    featureMap = parsedMap;
                    break;
                }
                emptyMappedFallback ??= parsedFeatures;
            }
        }
        if (features == null && (isLwrpRenderer || is2D || script!.m_ClassName == "ForwardRendererData")
            && TryReadUnmappedRendererFeaturesAt(reader, file, bodyStart, end, out var unmappedFeatures)
            && unmappedFeatures is { Length: > 0 })
        {
            features = unmappedFeatures;
        }
        features ??= emptyMappedFallback ?? [];

        int renderingMode = 0;
        bool accurateGbufferNormals = false;
        bool intermediateTextureMode = false;
        if (script!.m_ClassName == "UniversalRendererData")
        {
            int[] tailOffsets = majorVersion >= 6000 ? [28, 32, 20] : [20, 28, 32];
            foreach (int tailOffset in tailOffsets)
            {
                if (TryReadRenderingModeAtTail(reader, bodyStart, end, tailOffset, out int mode, out bool agn, out bool itm))
                {
                    renderingMode = mode;
                    accurateGbufferNormals = agn;
                    intermediateTextureMode = itm;
                    break;
                }
            }
        }

        data = new StrippedUniversalRendererDetails(renderingMode, features, accurateGbufferNormals, intermediateTextureMode, is2D, featureMap);
        return true;
    }

    private static bool TryReadUnmappedRendererFeaturesAt(
        ObjectReader reader,
        SerializedFile file,
        long listOffset,
        long end,
        out PPtr<MonoBehaviour>[]? features)
    {
        features = null;
        if (listOffset < reader.byteStart || listOffset + sizeof(int) > end)
            return false;

        reader.Position = listOffset;
        int featCount = reader.ReadInt32();
        if (featCount < 0 || (long)featCount * 12 > end - reader.Position)
            return false;

        var parsed = new PPtr<MonoBehaviour>[featCount];
        for (int i = 0; i < featCount; i++)
        {
            var ptr = new PPtr<MonoBehaviour>(reader);
            if (!IsValidExternalFileId(file, ptr.m_FileID))
                return false;
            parsed[i] = ptr;
        }

        features = parsed;
        return true;
    }

    internal static bool TryReadStrippedUrpDecalRendererFeature(
        MonoBehaviour feature,
        MonoScript? script,
        out StrippedUrpDecalRendererFeatureData data)
    {
        data = default;
        if (script is not { m_Namespace: UniversalNamespace, m_ClassName: "DecalRendererFeature" })
            return false;

        if (!TryGetObjectInfo(feature, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, "DecalRendererFeature");
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodySize = end - reader.Position;
        if (bodySize < 24)
            return false;

        // First 24B are identical across URP 14 (48B) and URP 17 (24B):
        // m_Active(4B), technique(4I), maxDrawDistance(4F), decalLayers(4B), dBuffer.surfaceData(4I), screenSpace.normalBlend(4I).
        byte activeByte = reader.ReadByte();
        if (activeByte > 1) return false;
        reader.AlignStream();
        int technique = reader.ReadInt32();
        float maxDrawDistance = reader.ReadSingle();
        byte decalLayersByte = reader.ReadByte();
        if (decalLayersByte > 1) return false;
        reader.AlignStream();
        int surfaceData = reader.ReadInt32();
        int normalBlend = reader.ReadInt32();
        if (technique is < 0 or > 2
            || !float.IsFinite(maxDrawDistance) || maxDrawDistance < 0f
            || surfaceData is < 0 or > 2
            || normalBlend is < 0 or > 2)
        {
            return false;
        }

        data = new StrippedUrpDecalRendererFeatureData(
            activeByte != 0,
            technique,
            maxDrawDistance,
            decalLayersByte != 0,
            surfaceData,
            normalBlend);
        return true;
    }

    internal static bool TryReadStrippedUrpSsaoFeature(
        MonoBehaviour feature,
        MonoScript? script,
        out StrippedUrpSsaoFeatureData data)
    {
        data = default;
        if (script is not { m_Namespace: UniversalNamespace, m_ClassName: "ScreenSpaceAmbientOcclusion" })
            return false;

        if (!TryGetObjectInfo(feature, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, "ScreenSpaceAmbientOcclusion");
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodyStart = reader.Position;
        long bodySize = end - bodyStart;
        if (bodySize < 32)
            return false;

        byte activeByte = reader.ReadByte();
        if (activeByte > 1) return false;
        reader.AlignStream();
        bool active = activeByte != 0;

        // URP 14-17 layout (48B URP 17 / 60B URP 14):
        // +4: AOMethod(0..1), +8: Downsample(0..1), +12: AfterOpaque(0..1), +16: Source(0..1),
        // +20: NormalSamples(0..2), +24: Intensity(F), +28: DirectLightingStrength(F), +32: Radius(F)
        if (bodySize >= 44)
        {
            reader.Position = bodyStart + 4;
            int aoMethod = reader.ReadInt32();
            int downsample = reader.ReadInt32();
            int afterOpaque = reader.ReadInt32();
            int source = reader.ReadInt32();
            int normalSamples = reader.ReadInt32();
            float intensity = reader.ReadSingle();
            float directStrength = reader.ReadSingle();
            float radius = reader.ReadSingle();
            if (aoMethod is 0 or 1
                && (downsample is 0 or 1)
                && (afterOpaque is 0 or 1)
                && (source is 0 or 1)
                && (normalSamples is >= 0 and <= 2)
                && float.IsFinite(intensity) && intensity is >= 0f and <= 10f
                && float.IsFinite(directStrength) && directStrength is >= 0f and <= 1f
                && float.IsFinite(radius) && radius is >= 0f and <= 10f)
            {
                int sampleCount = 0;
                if (end - reader.Position >= 12)
                {
                    int rawSamples = reader.ReadInt32();
                    int rawBlur = reader.ReadInt32();
                    float rawFalloff = reader.ReadSingle();
                    if (rawSamples is >= 0 and <= 2 && rawBlur is >= 0 and <= 2 && float.IsFinite(rawFalloff) && rawFalloff > 0f)
                    {
                        sampleCount = rawSamples switch { 0 => 12, 1 => 8, 2 => 4, _ => 0 };
                    }
                }
                data = new StrippedUrpSsaoFeatureData(
                    active,
                    intensity,
                    radius,
                    directStrength,
                    downsample != 0,
                    afterOpaque != 0,
                    source,
                    normalSamples,
                    sampleCount,
                    aoMethod);
                return true;
            }
        }

        // URP 10-12 layout (no AOMethod):
        // +4: Downsample(0..1), +8: AfterOpaque(0..1), +12: Source(0..1), +16: NormalSamples(0..2),
        // +20: Intensity(F), +24: DirectLightingStrength(F), +28: Radius(F)
        reader.Position = bodyStart + 4;
        int ds12 = reader.ReadInt32();
        int ao12 = reader.ReadInt32();
        int src12 = reader.ReadInt32();
        int ns12 = reader.ReadInt32();
        float int12 = reader.ReadSingle();
        float dir12 = reader.ReadSingle();
        float rad12 = reader.ReadSingle();
        if ((ds12 is 0 or 1)
            && (ao12 is 0 or 1)
            && (src12 is 0 or 1)
            && (ns12 is >= 0 and <= 2)
            && float.IsFinite(int12) && int12 is >= 0f and <= 10f
            && float.IsFinite(dir12) && dir12 is >= 0f and <= 1f
            && float.IsFinite(rad12) && rad12 is >= 0f and <= 10f)
        {
            int sampleCount12 = 0;
            if (end - reader.Position >= 4)
            {
                int rawCount = reader.ReadInt32();
                if (rawCount is >= 1 and <= 64)
                    sampleCount12 = rawCount;
            }
            data = new StrippedUrpSsaoFeatureData(
                active,
                int12,
                rad12,
                dir12,
                ds12 != 0,
                ao12 != 0,
                src12,
                ns12,
                sampleCount12,
                AOMethod: 0);
            return true;
        }

        return false;
    }

    internal static bool TryReadStrippedUrpGlobalSettingsDefaultProfile(
        MonoBehaviour globals,
        MonoScript? script,
        out PPtr<MonoBehaviour> defaultProfile)
    {
        defaultProfile = default!;
        if (script is not { m_Namespace: UniversalNamespace, m_ClassName: "UniversalRenderPipelineGlobalSettings" })
            return false;

        if (!TryGetObjectInfo(globals, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, "UniversalRenderPipelineGlobalSettings");
        }
        catch (InvalidDataException)
        {
            return false;
        }

        // URP 17 ManagedReferencesRegistry entry: URPDefaultVolumeProfileSettings in UnityEngine.Rendering.Universal
        // Layout inside entry data: int32 m_Version + 12B PPtr<VolumeProfile> m_VolumeProfile.
        if (TrySeekManagedReferenceData(reader, end, "URPDefaultVolumeProfileSettings", UniversalNamespace)
            && end - reader.Position >= sizeof(int) + 12)
        {
            reader.Position += sizeof(int); // m_Version
            var ptr = new PPtr<MonoBehaviour>(reader);
            if (!ptr.IsNull && IsValidExternalFileId(file, ptr.m_FileID))
            {
                defaultProfile = ptr;
                return true;
            }
        }

        return false;
    }

    private static bool TrySeekManagedReferenceData(ObjectReader reader, long end, string className, string ns)
    {
        long startPos = reader.Position;
        int remaining = checked((int)(end - startPos));
        if (remaining <= 0)
            return false;

        byte[] buffer = reader.ReadBytes(remaining);
        byte[] clsBytes = System.Text.Encoding.UTF8.GetBytes(className);
        byte[] nsBytes = System.Text.Encoding.UTF8.GetBytes(ns);
        int clsAligned = (clsBytes.Length + 3) & ~3;
        int nsAligned = (nsBytes.Length + 3) & ~3;
        var pattern = new byte[sizeof(int) + clsAligned + sizeof(int) + nsAligned];
        BitConverter.TryWriteBytes(pattern.AsSpan(0, 4), clsBytes.Length);
        clsBytes.CopyTo(pattern, 4);
        int nsOffset = 4 + clsAligned;
        BitConverter.TryWriteBytes(pattern.AsSpan(nsOffset, 4), nsBytes.Length);
        nsBytes.CopyTo(pattern, nsOffset + 4);

        int matchIndex = buffer.AsSpan().IndexOf(pattern);
        if (matchIndex < 0)
        {
            reader.Position = startPos;
            return false;
        }

        int afterNs = matchIndex + pattern.Length;
        if (afterNs + sizeof(int) > buffer.Length)
        {
            reader.Position = startPos;
            return false;
        }

        int asmLen = BitConverter.ToInt32(buffer, afterNs);
        if (asmLen < 0)
        {
            reader.Position = startPos;
            return false;
        }

        long alignedAsmLen = ((long)asmLen + 3L) & ~3L;
        long dataOffset = afterNs + sizeof(int) + alignedAsmLen;
        if (dataOffset > buffer.Length)
        {
            reader.Position = startPos;
            return false;
        }

        reader.Position = startPos + dataOffset;
        return true;
    }

    private static bool TryScanColorGradingMode(ObjectReader reader, long postListStart, long end, out int mode)
    {
        mode = 0;
        long scanStart = postListStart + 100;
        long scanEnd = end - 8;
        if (scanStart > scanEnd)
            return false;

        for (long pos = scanStart; pos <= scanEnd; pos += 4)
        {
            reader.Position = pos;
            int candidateMode = reader.ReadInt32();
            int lutSize = reader.ReadInt32();
            if (candidateMode is (0 or 1) && lutSize is (16 or 32 or 65))
            {
                mode = candidateMode;
                return true;
            }
        }
        return false;
    }

    private static void TryScanReflectionProbeFlags(
        ObjectReader reader,
        long postListStart,
        long end,
        int assetVersion,
        ref bool probeBlending,
        ref bool probeBoxProjection,
        ref bool probeAtlas,
        ref int additionalLightsRenderingMode)
    {
        // Locate AdditionalLightsShadowResolutionTierLow/Medium/High (3 ascending power-of-2 resolutions in [128..4096]),
        // immediately followed by m_ReflectionProbeBlending, m_ReflectionProbeBoxProjection, and (URP 17.2+) m_ReflectionProbeAtlas.
        long scanStart = postListStart + 40;
        long scanEnd = end - 20;
        for (long pos = scanStart; pos <= scanEnd; pos += 4)
        {
            reader.Position = pos;
            int tLow = reader.ReadInt32();
            int tMed = reader.ReadInt32();
            int tHigh = reader.ReadInt32();
            if (!IsShadowResolutionPowerOfTwo(tLow)
                || !IsShadowResolutionPowerOfTwo(tMed)
                || !IsShadowResolutionPowerOfTwo(tHigh)
                || tLow > tMed || tMed > tHigh)
            {
                continue;
            }

            int blendWord = reader.ReadInt32();
            int boxWord = reader.ReadInt32();
            if ((blendWord is 0 or 1) && (boxWord is 0 or 1))
            {
                probeBlending = blendWord != 0;
                probeBoxProjection = boxWord != 0;
                if (assetVersion >= 12 && end - reader.Position >= 4)
                {
                    int nextWord = reader.ReadInt32();
                    if (nextWord is 0 or 1)
                    {
                        probeAtlas = nextWord != 0;
                    }
                }

                // Read m_AdditionalLightsRenderingMode immediately preceding the additional light shadow fields.
                bool foundAdditionalLightsMode = false;
                if (pos - 16 >= postListStart)
                {
                    reader.Position = pos - 16;
                    int alMode = reader.ReadInt32();
                    int alLimit = reader.ReadInt32();
                    int alShadows = reader.ReadInt32();
                    int alRes = reader.ReadInt32();
                    if ((alMode is 0 or 1 or 2) && (alLimit is >= 0 and <= 256) && (alShadows is 0 or 1) && IsShadowResolutionPowerOfTwo(alRes))
                    {
                        additionalLightsRenderingMode = alMode;
                        foundAdditionalLightsMode = true;
                    }
                }
                if (!foundAdditionalLightsMode && pos - 20 >= postListStart)
                {
                    reader.Position = pos - 20;
                    int alMode = reader.ReadInt32();
                    int alLimit = reader.ReadInt32();
                    int alShadows = reader.ReadInt32();
                    int alRes = reader.ReadInt32();
                    int alDepthBits = reader.ReadInt32();
                    if ((alMode is 0 or 1 or 2) && (alLimit is >= 0 and <= 256) && (alShadows is 0 or 1) && IsShadowResolutionPowerOfTwo(alRes) && (alDepthBits is 0 or 16 or 24 or 32))
                    {
                        additionalLightsRenderingMode = alMode;
                    }
                }
                return;
            }
        }

        static bool IsShadowResolutionPowerOfTwo(int v) =>
            v is 128 or 256 or 512 or 1024 or 2048 or 4096;
    }

    private static int TryScanLegacyAdditionalLightsMode(ObjectReader reader, long startPos, long end)
    {
        if (startPos < 0 || startPos + 16 > end)
            return 1;

        reader.Position = startPos;
        int mainLightMode = reader.ReadInt32();
        int mainLightShadows = reader.ReadInt32();
        if ((mainLightMode is not (0 or 1 or 2)) || (mainLightShadows is not (0 or 1)))
            return 1;

        int nextWord = reader.ReadInt32();
        if (nextWord is 128 or 256 or 512 or 1024 or 2048 or 4096 or 8192)
        {
            if (end - reader.Position >= 4)
            {
                int alMode = reader.ReadInt32();
                if (alMode is 0 or 1 or 2)
                    return alMode;
            }
        }
        else if (nextWord is 0 or 1 or 2)
        {
            return nextWord;
        }

        return 1;
    }

    private static bool TryScanUseRenderingLayers(ObjectReader reader, long postListStart, long end, int assetVersion)
    {
        if (assetVersion < 8)
            return false;

        // URP 12-17 layout: cookieResolution(pow2 128..4096), cookieFormat(0..16), useSRPBatcher(0/1),
        // supportsDynamicBatching(0/1), mixedLightingSupported(0/1), supportsLightLayers/useRenderingLayers(0/1).
        long scanStart = postListStart + 100;
        long scanEnd = end - 24;
        for (long pos = scanStart; pos <= scanEnd; pos += 4)
        {
            reader.Position = pos;
            int cookieRes = reader.ReadInt32();
            if (cookieRes is not (128 or 256 or 512 or 1024 or 2048 or 4096))
                continue;
            int cookieFmt = reader.ReadInt32();
            if (cookieFmt is < 0 or > 16)
                continue;
            int srpBatcher = reader.ReadInt32();
            int dynBatch = reader.ReadInt32();
            int mixed = reader.ReadInt32();
            int lightLayers = reader.ReadInt32();
            if ((srpBatcher is 0 or 1) && (dynBatch is 0 or 1) && (mixed is 0 or 1) && (lightLayers is 0 or 1))
            {
                return lightLayers != 0;
            }
        }
        return false;
    }

    private static PPtr<MonoBehaviour>? TryScanUrp17AssetVolumeProfile(
        ObjectReader reader,
        SerializedFile file,
        long postListStart,
        long end)
    {
        // In URP 17 (k_AssetVersion >= 12), m_VolumeProfile (12B PPtr) sits right after m_VolumeFrameworkUpdateMode (0..2)
        // near the end of UniversalRenderPipelineAsset.
        if (end - postListStart < 16)
            return null;
        reader.Position = end - 16;
        int updateMode = reader.ReadInt32();
        if (updateMode is < 0 or > 2)
            return null;
        var ptr = new PPtr<MonoBehaviour>(reader);
        return !ptr.IsNull && IsValidExternalFileId(file, ptr.m_FileID) ? ptr : null;
    }

    private static bool TryReadRendererFeaturesAt(
        ObjectReader reader,
        SerializedFile file,
        long listOffset,
        long end,
        out PPtr<MonoBehaviour>[] features,
        out long[] featureMap)
    {
        features = [];
        featureMap = [];
        if (listOffset < reader.byteStart || listOffset + 2 * sizeof(int) > end)
            return false;

        reader.Position = listOffset;
        int featCount = reader.ReadInt32();
        if (featCount < 0)
            return false;
        long bytesNeeded = (long)featCount * 12 + sizeof(int) + (long)featCount * 8;
        if (bytesNeeded > end - reader.Position)
            return false;

        var parsed = new PPtr<MonoBehaviour>[featCount];
        for (int i = 0; i < featCount; i++)
        {
            var ptr = new PPtr<MonoBehaviour>(reader);
            if (!IsValidExternalFileId(file, ptr.m_FileID))
                return false;
            parsed[i] = ptr;
        }

        int mapCount = reader.ReadInt32();
        if (mapCount != featCount)
            return false;

        var parsedMap = new long[mapCount];
        for (int i = 0; i < mapCount; i++)
        {
            parsedMap[i] = reader.ReadInt64();
        }

        features = parsed;
        featureMap = parsedMap;
        return true;
    }

    private static bool TryReadRenderingModeAtTail(
        ObjectReader reader,
        long bodyStart,
        long end,
        int bytesFromEnd,
        out int renderingMode,
        out bool accurateGbufferNormals,
        out bool intermediateTextureMode)
    {
        renderingMode = 0;
        accurateGbufferNormals = false;
        intermediateTextureMode = false;
        long modePos = end - bytesFromEnd;
        // Require m_DefaultStencilState (24B) + m_ShadowTransparentReceive (4B) before m_RenderingMode,
        // and m_RenderingMode + m_DepthPrimingMode + m_CopyDepthMode + m_AccurateGbufferNormals + m_IntermediateTextureMode (20B).
        if (modePos < bodyStart + 28 || modePos + 20 > end)
            return false;

        reader.Position = modePos - 28;
        int overrideStencil = reader.ReadInt32();
        int stencilRef = reader.ReadInt32();
        int stencilComp = reader.ReadInt32();
        int passOp = reader.ReadInt32();
        int failOp = reader.ReadInt32();
        int zFailOp = reader.ReadInt32();
        int shadowTransparentReceive = reader.ReadInt32();

        int mode = reader.ReadInt32();
        int depthPriming = reader.ReadInt32();
        int copyDepth = reader.ReadInt32();
        int accurateNormals = reader.ReadInt32();
        int intermediateTexMode = reader.ReadInt32();

        if ((overrideStencil is not (0 or 1))
            || (stencilRef is < 0 or > 255)
            || (stencilComp is < 0 or > 8)
            || (passOp is < 0 or > 7)
            || (failOp is < 0 or > 7)
            || (zFailOp is < 0 or > 7)
            || (shadowTransparentReceive is not (0 or 1))
            || (mode is < 0 or > 3)
            || (depthPriming is < 0 or > 2)
            || (copyDepth is < 0 or > 2)
            || (accurateNormals is not (0 or 1))
            || (intermediateTexMode is not (0 or 1)))
        {
            return false;
        }

        renderingMode = mode;
        accurateGbufferNormals = accurateNormals != 0;
        intermediateTextureMode = intermediateTexMode != 0;
        return true;
    }

    private static bool IsValidExternalFileId(SerializedFile file, int fileId) =>
        fileId >= 0 && fileId <= (file.m_Externals?.Count ?? 0);

    private static bool TryGetObjectInfo(AssetStudio.Object obj, out SerializedFile file, out ObjectInfo info)
    {
        file = obj.assetsFile;
        if (file?.reader == null)
        {
            info = null!;
            return false;
        }
        if (file.ObjectInfoDic != null && file.ObjectInfoDic.TryGetValue(obj.m_PathID, out var found))
        {
            info = found;
            return true;
        }
        if (obj.reader == null)
        {
            info = null!;
            return false;
        }
        info = new ObjectInfo
        {
            byteStart = obj.reader.byteStart,
            byteSize = obj.byteSize,
            classID = (int)obj.type,
            m_PathID = obj.m_PathID,
            serializedType = obj.serializedType
        };
        return true;
    }

    private static void SkipMonoBehaviourHeader(ObjectReader reader, long end, string typeName)
    {
        if (reader.platform == BuildTarget.NoTarget)
        {
            RequireBytes(reader, end, sizeof(uint), typeName);
            reader.Position += sizeof(uint);
        }
        // m_GameObject PPtr (12B), m_Enabled (1B + 3B align = 4B), m_Script PPtr (12B), m_Name length (4B).
        RequireBytes(reader, end, 12 + 4 + 12 + sizeof(int), typeName);
        reader.Position += 12 + 4 + 12;
        int nameLength = reader.ReadInt32();
        RequireBytes(reader, end, nameLength, typeName);
        reader.Position += nameLength;
        reader.AlignStream();
        if (reader.Position > end)
            throw new InvalidDataException($"Invalid {typeName} layout in '{reader.assetsFile.fileName}'.");
    }

    private static bool ReadAlignedBool(ObjectReader reader, long end, string typeName)
    {
        RequireBytes(reader, end, 1, typeName);
        byte value = reader.ReadByte();
        if (value > 1)
            throw new InvalidDataException($"Invalid boolean value in {typeName} in '{reader.assetsFile.fileName}'.");
        reader.AlignStream();
        if (reader.Position > end)
            throw new InvalidDataException($"Invalid {typeName} layout in '{reader.assetsFile.fileName}'.");
        return value != 0;
    }

    private static void RequireBytes(ObjectReader reader, long end, long bytes, string typeName)
    {
        if (bytes < 0 || bytes > end - reader.Position)
            throw new InvalidDataException($"Invalid {typeName} layout in '{reader.assetsFile.fileName}'.");
    }

    private static PPtr<MonoBehaviour> Pointer(object? value, SerializedFile file) =>
        value is IDictionary ptr && ptr["m_FileID"] is int id && ptr["m_PathID"] is long pathId
            ? new(id, pathId, file) : throw new InvalidDataException($"Invalid pipeline object reference in '{file.fileName}'.");

    // A null PPtr is Unity's built-in pipeline. A missing schema cannot identify a pipeline.
    internal static PPtr<MonoBehaviour>? ReadActivePipeline(
        SerializedFile file,
        TypeTreeStore typeTrees,
        BuildTarget? targetOverride = null,
        int? qualityLevelOverride = null)
    {
        if (file.version[0] == 0) return null;
        if (file.version[0] < 2017 || (file.version[0] == 2017 && file.version[1] < 1))
            return new(0, 0, file);
        if (!file.m_Objects.Any(i => i.classID == (int)ClassIDType.QualitySettings))
            return ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees);

        var qualitySnapshot = ReadQualitySettingsSnapshot(file, typeTrees, targetOverride, qualityLevelOverride);
        if (!qualitySnapshot.HasSerializedObject)
            return ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees);
        if (qualitySnapshot.Provenance == SettingProvenance.Default)
            return null;

        if (qualitySnapshot.LevelPipelinePointers.Count == 0)
        {
            var qInfo = file.m_Objects.SingleOrDefault(static i => i.classID == (int)ClassIDType.QualitySettings);
            string qHash = Convert.ToHexString(qInfo?.serializedType?.m_OldTypeHash ?? []);
            if (qHash is Quality2018_2Hash or Quality2018_4Hash or Quality2019_2Hash)
                return ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees);
            throw new InvalidDataException("Invalid current quality level in the player settings.");
        }

        BuildTarget effectiveTarget = targetOverride ?? file.m_TargetPlatform;
        bool hasExplicitOverride = qualityLevelOverride.HasValue
            && (uint)qualityLevelOverride.Value < (uint)qualitySnapshot.LevelPipelinePointers.Count;
        bool hasPlatformDefault = qualitySnapshot.PerPlatformDefaultQuality.Count > 0
            && TryResolvePlatformQualityIndex(qualitySnapshot.PerPlatformDefaultQuality, effectiveTarget, out int platformIdx)
            && (uint)platformIdx < (uint)qualitySnapshot.LevelPipelinePointers.Count;
        if (!hasExplicitOverride && !hasPlatformDefault
            && (uint)qualitySnapshot.SerializedCurrentQuality >= (uint)qualitySnapshot.LevelPipelinePointers.Count)
        {
            throw new InvalidDataException("Invalid current quality level in the player settings.");
        }

        var activeQualityPtr = qualitySnapshot.LevelPipelinePointers[qualitySnapshot.ActiveQualityIndex];
        // A null quality override selects GraphicsSettings.defaultRenderPipeline in Unity.
        return activeQualityPtr.IsNull ? ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees) : activeQualityPtr;
    }

    internal static PPtr<MonoBehaviour>? ReadGlobalSettings(SerializedFile file, TypeTreeStore typeTrees, string pipelineType) =>
        ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees, pipelineType);

    private static PPtr<MonoBehaviour>? ReadSettings(SerializedFile file, ClassIDType kind, TypeTreeStore typeTrees, string? pipelineType = null)
    {
        var info = file.m_Objects.SingleOrDefault(i => i.classID == (int)kind);
        if (info == null) return null;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        if (typeTrees.GetExactTypeTree(info.serializedType, reader.version, reader.buildType) is { m_Nodes.Count: > 0 } tree)
        {
            var fields = TypeTreeHelper.ReadType(tree, reader);
            if (reader.Position != reader.byteStart + reader.byteSize)
                throw new InvalidDataException($"The {kind} schema does not match the object in '{file.fileName}'.");
            if (pipelineType != null)
            {
                if (fields.Contains("m_CurrentRenderPipelineGlobalSettings"))
                {
                    var current = Pointer(fields["m_CurrentRenderPipelineGlobalSettings"], file);
                    if (!current.IsNull) return current;
                }
                if (fields.Contains("m_SRPDefaultSettings") && fields["m_SRPDefaultSettings"] is List<KeyValuePair<object, object>> settings)
                {
                    foreach (var pair in settings)
                        if (Equals(pair.Key, pipelineType)) return Pointer(pair.Value, file);
                }
                return fields.Contains("m_CurrentRenderPipelineGlobalSettings")
                    ? Pointer(fields["m_CurrentRenderPipelineGlobalSettings"], file)
                    : null;
            }
            if (kind == ClassIDType.GraphicsSettings)
                return fields.Contains("m_CustomRenderPipeline") ? Pointer(fields["m_CustomRenderPipeline"], file) : null;
            if (fields["m_CurrentQuality"] is int index && fields["m_QualitySettings"] is IList levels &&
                (uint)index < (uint)levels.Count && levels[index] is IDictionary level)
                return level.Contains("customRenderPipeline") ? Pointer(level["customRenderPipeline"], file) : new(0, 0, file);
            throw new InvalidDataException("Invalid current quality level in the player settings.");
        }

        // Release type hashes identify these stripped native layouts, including alignment.
        // Reject other layouts before seeking to any field.
        string hash = Convert.ToHexString(info.serializedType?.m_OldTypeHash ?? []);
        const string quality2018_2 = "8AC989E507458DE47A751D7E49CF8288";
        const string quality2018_4 = "D8933C976EEF2701287D157AD04D9AB3";
        const string quality2019_2 = "E8E1B87CFB3896BFD1E98217A084508C";
        const string quality2020 = "6AF9DB8F2E101CAC5AD39A8981D8FBC6";
        const string graphics2018 = "9CA22190B973098AAB17573E0886F7BE";
        const string graphics2019_2 = "44A256B912203A46FAD0C8BCBC94F868";
        const string graphics2019_3 = "2753497A53792ED77A7DE83342D4CF97";
        const string graphics2020_1 = "FF5CB04E346B563985D70F7745301B2D";
        const string graphics2020 = "C6012F70E1F99F05270B166223CC9230";
        const string graphics2020_3 = "F50A5068BE8DCA4282DC2A76F248E869";
        const string quality2021 = "8241E914E4354F2B3A08F23C4E6B7C9B";
        const string graphics2021 = "9B60E765E21D199E3EAEF5540018E8DA";
        // Unity 2018.2-2019.2 QualitySettings do not have per-quality customRenderPipeline (added in 2019.3).
        if (kind == ClassIDType.QualitySettings && hash is quality2018_2 or quality2018_4 or quality2019_2)
            return new PPtr<MonoBehaviour>(0, 0, file);
        bool hasMeshLodThreshold = hash == "0EC23EFA0E85E55443F83D05D29D5788";
        bool hasAdaptiveVsync = hasMeshLodThreshold || hash == "5C2453EA881B32C0AE30DD8331C1009E";
        if (kind == ClassIDType.QualitySettings && (hasAdaptiveVsync || hash is quality2020 or quality2021 or "278DC3B90DDE2A3E54E7477B461107AA"))
        {
            Require(2 * sizeof(int));
            int selected = reader.ReadInt32();
            int count = reader.ReadInt32();
            if ((uint)selected >= (uint)count || count < 0)
                throw new InvalidDataException("Invalid current quality level in the player settings.");
            for (int i = 0; i <= selected; i++)
            {
                SkipArray(1); // name
                reader.AlignStream();
                if (hash is quality2020 or quality2021)
                {
                    Skip(16 * sizeof(int) + 4); // pixelLightCount through billboardsFaceCameraPosition
                    if (hash == quality2021) Skip(sizeof(int)); // realtimeGICPUUsage
                    Skip(3 * sizeof(int) + 2); // vSyncCount through streamingMipmapsAddAllCameras
                    reader.AlignStream();
                    Skip(7 * sizeof(int) + 1); // streamingMipmapsMemoryBudget through asyncUploadPersistentBuffer
                    reader.AlignStream();
                    Skip(sizeof(float)); // resolutionScalingFixedDPIFactor
                    var pointer = ReadPointer(); // last field of each quality level
                    if (i == selected) return pointer;
                    continue;
                }
                Skip(14 * sizeof(int)); // pixelLightCount through globalTextureMipmapLimit
                SkipArray(2 * sizeof(int)); // textureMipmapLimitSettings
                Skip(2 * sizeof(int) + 5); // anisotropicTextures through useLegacyDetailDistribution
                if (hasAdaptiveVsync)
                    Skip(1); // adaptiveVsync
                reader.AlignStream();
                Skip(2 * sizeof(int)); // vSyncCount and realtimeGICPUUsage
                if (hasAdaptiveVsync)
                    Skip(2 * sizeof(int)); // adaptiveVsyncExtraA and adaptiveVsyncExtraB
                Skip(sizeof(float)); // lodBias
                if (hasMeshLodThreshold)
                    Skip(sizeof(float)); // meshLodThreshold
                Skip(sizeof(int) + 3); // maximumLODLevel through streamingMipmapsAddAllCameras
                reader.AlignStream();
                Skip(7 * sizeof(int) + 1); // streamingMipmapsMemoryBudget through asyncUploadPersistentBuffer
                reader.AlignStream();
                Skip(sizeof(float)); // resolutionScalingFixedDPIFactor
                if (i == selected)
                    return ReadPointer();
                Skip(12 + 9 * sizeof(int)); // customRenderPipeline and terrain fields
            }
        }
        const string graphics2022_1 = "05CF5BC9B953BFF55F4DC77A2E600449";
        const string graphics2022 = "3B625F7E2F02835439539045922904A4";
        const string graphics6000 = "B256A381CA4E71209D4957BC77A56694";
        const string graphics6000_5 = "5758447F0F469274D6F866AAF461133A";
        if (kind == ClassIDType.GraphicsSettings
            && hash is graphics2018 or graphics2019_2 or graphics2019_3 or graphics2020_1 or graphics2020 or graphics2020_3
                or graphics2021 or graphics2022_1 or graphics6000 or graphics6000_5 or graphics2022 or "53B5F22312B4845018C5A7FA4251DE6B")
        {
            if (pipelineType != null && hash is not (graphics2021 or graphics2022_1 or graphics2022 or graphics6000 or graphics6000_5)) return null;
            bool isPreVideoMode = hash is graphics2018 or graphics2019_2 or graphics2019_3;
            int builtinShaderCount = isPreVideoMode || hash is graphics2020_1 or graphics2020 or graphics2020_3 or graphics2021 or graphics2022_1 ? 8 : 7;
            Skip(builtinShaderCount * 16 + (isPreVideoMode ? 0 : sizeof(int))); // built-in shader settings (+ m_VideoShadersIncludeMode in 2020.1+)
            SkipArray(12); // m_AlwaysIncludedShaders
            SkipArray(12); // m_PreloadedShaders
            if (!isPreVideoMode && hash is not (graphics2020_1 or graphics2020 or graphics2020_3)) Skip(sizeof(int)); // preloading time limit
            if (hash == graphics6000_5)
            {
                // Unity 6000.5 added shader variant tracing settings + 2 collection name strings before m_SpritesDefaultMaterial.
                Skip(16);
                SkipArray(1);
                reader.AlignStream();
                Skip(16);
                SkipArray(1);
                reader.AlignStream();
            }
            Skip(12); // default sprite material
            var pipeline = ReadPointer();
            if (pipelineType == null) return pipeline;
            Skip(16 + 3 * 16); // transparency sorting and TierGraphicsSettings
            int platforms = ReadCount(4 * sizeof(int));
            for (int i = 0; i < platforms; i++)
            {
                Skip(sizeof(int));
                for (int tier = 0; tier < 3; tier++) SkipArray(sizeof(uint));
            }
            if (hash is graphics6000 or graphics6000_5)
            {
                // Unity 6000.0+ replaced the m_SRPDefaultSettings map with a direct PPtr
                // (m_CurrentRenderPipelineGlobalSettings) preceded by 8B of aligned flags;
                // m_DefaultRenderingLayerMask moved immediately after the PPtr.
                Skip(8);
                return ReadPointer();
            }
            Skip(12); // aligned lighting flags, rendering layer mask and shader logging
            int count = ReadCount(sizeof(int) + 12);
            for (int i = 0; i < count; i++)
            {
                int byteCount = ReadCount(1);
                string name = System.Text.Encoding.UTF8.GetString(reader.ReadBytes(byteCount));
                reader.AlignStream();
                var value = ReadPointer();
                if (name == pipelineType) return value;
            }
        }
        return null;

        PPtr<MonoBehaviour> ReadPointer()
        {
            Require(12);
            return new PPtr<MonoBehaviour>(reader);
        }

        void SkipArray(int stride)
        {
            Require(sizeof(int));
            int length = reader.ReadInt32();
            Skip((long)length * stride);
        }

        int ReadCount(int minimumStride)
        {
            Require(sizeof(int));
            int count = reader.ReadInt32();
            Require((long)count * minimumStride);
            return count;
        }

        void Skip(long bytes)
        {
            Require(bytes);
            reader.Position += bytes;
        }

        void Require(long bytes)
        {
            if (bytes < 0 || bytes > reader.byteStart + reader.byteSize - reader.Position)
                throw new InvalidDataException($"Invalid {kind} layout in '{file.fileName}'.");
        }
    }

    internal static PlayerSettingsSnapshot ReadPlayerSettingsSnapshot(SerializedFile player)
    {
        var fallbackPlatform = player.m_TargetPlatform;
        var info = player.m_Objects.FirstOrDefault(static i => i.classID == (int)ClassIDType.PlayerSettings);
        if (info == null || player.reader == null)
        {
            return new PlayerSettingsSnapshot(
                ActiveColorSpaceName: "Unknown",
                HasSerializedColorSpace: false,
                TargetPlatform: fallbackPlatform,
                HasSerializedGraphicsJobs: false,
                GraphicsJobs: false,
                HasSerializedObject: false,
                ColorSpaceProvenance: SettingProvenance.Default,
                GraphicsJobsProvenance: SettingProvenance.Default);
        }

        using var stream = player.reader.Clone();
        var reader = new ObjectReader(stream, player, info);
        if (AssetsManager.CreateObjectFromReader(reader) is not PlayerSettings settings)
        {
            return new PlayerSettingsSnapshot(
                ActiveColorSpaceName: "Unknown",
                HasSerializedColorSpace: false,
                TargetPlatform: fallbackPlatform,
                HasSerializedGraphicsJobs: false,
                GraphicsJobs: false,
                HasSerializedObject: false,
                ColorSpaceProvenance: SettingProvenance.Default,
                GraphicsJobsProvenance: SettingProvenance.Default);
        }

        return new PlayerSettingsSnapshot(
            ActiveColorSpaceName: settings.ActiveColorSpaceName,
            HasSerializedColorSpace: settings.HasSerializedColorSpace,
            TargetPlatform: settings.TargetPlatform != BuildTarget.NoTarget && settings.TargetPlatform != BuildTarget.UnknownPlatform
                ? settings.TargetPlatform
                : fallbackPlatform,
            HasSerializedGraphicsJobs: settings.HasSerializedGraphicsJobs,
            GraphicsJobs: settings.m_GraphicsJobs,
            HasSerializedObject: true,
            ColorSpaceProvenance: settings.HasSerializedColorSpace ? SettingProvenance.SerializedProven : SettingProvenance.Default,
            GraphicsJobsProvenance: settings.HasSerializedGraphicsJobs ? SettingProvenance.SerializedProven : SettingProvenance.Default);
    }

    internal static GraphicsSettingsSnapshot ReadGraphicsSettingsSnapshot(
        SerializedFile player,
        TypeTreeStore? store,
        BuildTarget? targetOverride = null)
    {
        var emptySrp = new Dictionary<string, PPtr<MonoBehaviour>>(StringComparer.Ordinal);
        var info = player.m_Objects.SingleOrDefault(static i => i.classID == (int)ClassIDType.GraphicsSettings);
        if (info == null || player.reader == null)
        {
            return new GraphicsSettingsSnapshot(
                CustomRenderPipeline: null,
                CustomRenderPipelineProvenance: SettingProvenance.Default,
                CurrentGlobalSettings: null,
                SrpDefaultSettings: emptySrp,
                GlobalSettingsProvenance: SettingProvenance.Default,
                Tiers: Array.Empty<ResolvedGraphicsTierInfo>(),
                HasBuiltInDeferredShader: false,
                BuiltInDeferredProvenance: SettingProvenance.Default,
                HasSerializedObject: false);
        }

        using var stream = player.reader.Clone();
        var reader = new ObjectReader(stream, player, info);
        reader.Reset();
        var tree = store != null
            ? store.GetExactTypeTree(info.serializedType, reader.version, reader.buildType)
            : info.serializedType?.m_Type;

        if (tree is { m_Nodes.Count: > 0 })
        {
            var fields = TypeTreeHelper.ReadType(tree, reader);
            if (reader.Position != reader.byteStart + reader.byteSize)
                throw new InvalidDataException($"The GraphicsSettings schema does not match the object in '{player.fileName}'.");

            PPtr<MonoBehaviour>? customPipeline = null;
            SettingProvenance customProvenance = SettingProvenance.Default;
            if (fields.Contains("m_CustomRenderPipeline"))
            {
                customPipeline = Pointer(fields["m_CustomRenderPipeline"], player);
                customProvenance = SettingProvenance.SerializedProven;
            }

            PPtr<MonoBehaviour>? currentGlobal = null;
            SettingProvenance globalProvenance = SettingProvenance.Default;
            if (fields.Contains("m_CurrentRenderPipelineGlobalSettings"))
            {
                currentGlobal = Pointer(fields["m_CurrentRenderPipelineGlobalSettings"], player);
                globalProvenance = SettingProvenance.SerializedProven;
            }

            var srpDefaults = new Dictionary<string, PPtr<MonoBehaviour>>(StringComparer.Ordinal);
            if (fields.Contains("m_SRPDefaultSettings") && fields["m_SRPDefaultSettings"] is IList srpList)
            {
                globalProvenance = SettingProvenance.SerializedProven;
                for (int i = 0; i < srpList.Count; i++)
                {
                    if (srpList[i] is KeyValuePair<object, object> kv && kv.Key is string keyStr)
                    {
                        srpDefaults[keyStr] = Pointer(kv.Value, player);
                    }
                    else if (srpList[i] is IDictionary pairDict
                        && pairDict.Contains("first") && pairDict["first"] is string firstStr
                        && pairDict.Contains("second"))
                    {
                        srpDefaults[firstStr] = Pointer(pairDict["second"], player);
                    }
                }
            }

            bool hasDeferred = false;
            SettingProvenance deferredProvenance = SettingProvenance.Default;
            if (TryReadBuiltinShaderEnabled(fields, "m_Deferred", player, out bool defEnabled))
            {
                hasDeferred |= defEnabled;
                deferredProvenance = SettingProvenance.SerializedProven;
            }
            if (TryReadBuiltinShaderEnabled(fields, "m_DeferredReflections", player, out bool defRefEnabled))
            {
                hasDeferred |= defRefEnabled;
                deferredProvenance = SettingProvenance.SerializedProven;
            }

            var tiers = ReadGraphicsTiersFromFields(fields, targetOverride ?? player.m_TargetPlatform);

            return new GraphicsSettingsSnapshot(
                CustomRenderPipeline: customPipeline,
                CustomRenderPipelineProvenance: customProvenance,
                CurrentGlobalSettings: currentGlobal,
                SrpDefaultSettings: srpDefaults,
                GlobalSettingsProvenance: globalProvenance,
                Tiers: tiers,
                HasBuiltInDeferredShader: hasDeferred,
                BuiltInDeferredProvenance: deferredProvenance,
                HasSerializedObject: true);
        }

        string hash = Convert.ToHexString(info.serializedType?.m_OldTypeHash ?? []);
        if (hash is not (Graphics2018Hash or Graphics2019_2Hash or Graphics2019_3Hash or Graphics2020_1Hash or Graphics2020Hash
            or Graphics2020_3Hash or Graphics2021Hash or Graphics2022_1Hash or Graphics2022Hash or Graphics2022AltHash
            or Graphics6000Hash or Graphics6000_5Hash))
        {
            return new GraphicsSettingsSnapshot(
                CustomRenderPipeline: null,
                CustomRenderPipelineProvenance: SettingProvenance.Default,
                CurrentGlobalSettings: null,
                SrpDefaultSettings: emptySrp,
                GlobalSettingsProvenance: SettingProvenance.Default,
                Tiers: Array.Empty<ResolvedGraphicsTierInfo>(),
                HasBuiltInDeferredShader: false,
                BuiltInDeferredProvenance: SettingProvenance.Default,
                HasSerializedObject: true);
        }

        long end = reader.byteStart + reader.byteSize;
        bool isPreVideoMode = hash is Graphics2018Hash or Graphics2019_2Hash or Graphics2019_3Hash;
        int builtinShaderCount = isPreVideoMode || hash is Graphics2020_1Hash or Graphics2020Hash or Graphics2020_3Hash or Graphics2021Hash or Graphics2022_1Hash ? 8 : 7;

        bool hasBuiltInDeferred = false;
        SettingProvenance builtInDeferredProvenance = SettingProvenance.Default;
        if (end - reader.Position >= 32)
        {
            int defMode = reader.ReadInt32();
            var defPtr = new PPtr<MonoBehaviour>(reader);
            int defRefMode = reader.ReadInt32();
            var defRefPtr = new PPtr<MonoBehaviour>(reader);
            if ((defMode is >= 0 and <= 2) && (defRefMode is >= 0 and <= 2)
                && IsValidExternalFileId(player, defPtr.m_FileID) && IsValidExternalFileId(player, defRefPtr.m_FileID))
            {
                hasBuiltInDeferred = (defMode == 1 || (defMode == 2 && !defPtr.IsNull))
                    || (defRefMode == 1 || (defRefMode == 2 && !defRefPtr.IsNull));
                builtInDeferredProvenance = SettingProvenance.SerializedProven;
            }
            SkipGraphicsBytes(reader, end, (long)(builtinShaderCount - 2) * 16 + (isPreVideoMode ? 0 : sizeof(int)), player.fileName);
        }
        else
        {
            SkipGraphicsBytes(reader, end, (long)builtinShaderCount * 16 + (isPreVideoMode ? 0 : sizeof(int)), player.fileName);
        }

        SkipGraphicsArray(reader, end, 12, player.fileName);
        SkipGraphicsArray(reader, end, 12, player.fileName);
        if (!isPreVideoMode && hash is not (Graphics2020_1Hash or Graphics2020Hash or Graphics2020_3Hash))
            SkipGraphicsBytes(reader, end, sizeof(int), player.fileName);
        if (hash == Graphics6000_5Hash)
        {
            SkipGraphicsBytes(reader, end, 16, player.fileName);
            SkipGraphicsArray(reader, end, 1, player.fileName);
            reader.AlignStream();
            SkipGraphicsBytes(reader, end, 16, player.fileName);
            SkipGraphicsArray(reader, end, 1, player.fileName);
            reader.AlignStream();
        }
        SkipGraphicsBytes(reader, end, 12, player.fileName);
        var pipelinePtr = ReadGraphicsPointer(reader, end, player.fileName);
        if (!IsValidExternalFileId(player, pipelinePtr.m_FileID))
            throw new InvalidDataException($"Invalid GraphicsSettings pipeline reference in '{player.fileName}'.");

        PPtr<MonoBehaviour>? globalPtr = null;
        var srpMap = new Dictionary<string, PPtr<MonoBehaviour>>(StringComparer.Ordinal);
        SettingProvenance globalProv = SettingProvenance.Default;

        if (hash is Graphics2021Hash or Graphics2022_1Hash or Graphics2022Hash or Graphics6000Hash or Graphics6000_5Hash)
        {
            SkipGraphicsBytes(reader, end, 16 + 3 * 16, player.fileName);
            int platforms = ReadGraphicsCount(reader, end, 4 * sizeof(int), player.fileName);
            for (int i = 0; i < platforms; i++)
            {
                SkipGraphicsBytes(reader, end, sizeof(int), player.fileName);
                for (int tier = 0; tier < 3; tier++)
                    SkipGraphicsArray(reader, end, sizeof(uint), player.fileName);
            }

            if (hash is Graphics6000Hash or Graphics6000_5Hash)
            {
                SkipGraphicsBytes(reader, end, 8, player.fileName);
                var current = ReadGraphicsPointer(reader, end, player.fileName);
                if (IsValidExternalFileId(player, current.m_FileID))
                {
                    globalPtr = current;
                    globalProv = SettingProvenance.SerializedProven;
                }
            }
            else
            {
                SkipGraphicsBytes(reader, end, 12, player.fileName);
                int count = ReadGraphicsCount(reader, end, sizeof(int) + 12, player.fileName);
                globalProv = SettingProvenance.SerializedProven;
                for (int i = 0; i < count; i++)
                {
                    int byteCount = ReadGraphicsCount(reader, end, 1, player.fileName);
                    string name = System.Text.Encoding.UTF8.GetString(reader.ReadBytes(byteCount));
                    reader.AlignStream();
                    var value = ReadGraphicsPointer(reader, end, player.fileName);
                    if (IsValidExternalFileId(player, value.m_FileID))
                        srpMap[name] = value;
                }
            }
        }

        return new GraphicsSettingsSnapshot(
            CustomRenderPipeline: pipelinePtr,
            CustomRenderPipelineProvenance: SettingProvenance.SerializedProven,
            CurrentGlobalSettings: globalPtr,
            SrpDefaultSettings: srpMap,
            GlobalSettingsProvenance: globalProv,
            Tiers: Array.Empty<ResolvedGraphicsTierInfo>(),
            HasBuiltInDeferredShader: hasBuiltInDeferred,
            BuiltInDeferredProvenance: builtInDeferredProvenance,
            HasSerializedObject: true);
    }

    internal static QualitySettingsSnapshot ReadQualitySettingsSnapshot(
        SerializedFile player,
        TypeTreeStore? store,
        BuildTarget? targetOverride = null,
        int? qualityLevelOverride = null)
    {
        var emptyPlatformMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var info = player.m_Objects.SingleOrDefault(static i => i.classID == (int)ClassIDType.QualitySettings);
        if (info == null || player.reader == null)
        {
            return new QualitySettingsSnapshot(
                Levels: Array.Empty<ResolvedQualityLevelInfo>(),
                LevelPipelinePointers: Array.Empty<PPtr<MonoBehaviour>>(),
                SerializedCurrentQuality: 0,
                PerPlatformDefaultQuality: emptyPlatformMap,
                ActiveQualityIndex: 0,
                ActiveQualityName: string.Empty,
                QualityOverrideActive: false,
                HasSerializedObject: false,
                Provenance: SettingProvenance.Default);
        }

        BuildTarget effectiveTarget = targetOverride ?? player.m_TargetPlatform;
        using var stream = player.reader.Clone();
        var reader = new ObjectReader(stream, player, info);
        reader.Reset();
        var tree = store != null
            ? store.GetExactTypeTree(info.serializedType, reader.version, reader.buildType)
            : info.serializedType?.m_Type;

        if (tree is { m_Nodes.Count: > 0 })
        {
            var fields = TypeTreeHelper.ReadType(tree, reader);
            if (reader.Position != reader.byteStart + reader.byteSize)
                throw new InvalidDataException($"The QualitySettings schema does not match the object in '{player.fileName}'.");

            int serializedCurrent = fields.Contains("m_CurrentQuality") && fields["m_CurrentQuality"] is int cq ? cq : 0;
            var levels = new List<ResolvedQualityLevelInfo>();
            var pointers = new List<PPtr<MonoBehaviour>>();

            if (fields.Contains("m_QualitySettings") && fields["m_QualitySettings"] is IList rawLevels)
            {
                for (int i = 0; i < rawLevels.Count; i++)
                {
                    if (rawLevels[i] is not IDictionary level) continue;
                    string name = level.Contains("name") && level["name"] is string n ? n : string.Empty;
                    var pipelinePtr = level.Contains("customRenderPipeline")
                        ? Pointer(level["customRenderPipeline"], player)
                        : new PPtr<MonoBehaviour>(0, 0, player);
                    pointers.Add(pipelinePtr);
                    levels.Add(new ResolvedQualityLevelInfo(
                        Index: levels.Count,
                        Name: name,
                        HasCustomRenderPipeline: !pipelinePtr.IsNull,
                        CustomRenderPipelineName: null,
                        PixelLightCount: ReadDictInt(level, "pixelLightCount"),
                        Shadows: ReadDictInt(level, "shadows"),
                        ShadowResolution: ReadDictInt(level, "shadowResolution"),
                        ShadowCascades: ReadDictInt(level, "shadowCascades"),
                        ShadowDistance: ReadDictFloat(level, "shadowDistance"),
                        AntiAliasing: ReadDictInt(level, "antiAliasing"),
                        LodBias: ReadDictFloat(level, "lodBias"),
                        MaximumLodLevel: ReadDictInt(level, "maximumLODLevel"),
                        Provenance: SettingProvenance.SerializedProven));
                }
            }

            var perPlatform = ReadPerPlatformDefaultQualityFromFields(fields);
            int activeIdx = ResolveActiveQualityIndex(levels.Count, serializedCurrent, perPlatform, effectiveTarget, qualityLevelOverride);
            string activeName = activeIdx >= 0 && activeIdx < levels.Count ? levels[activeIdx].Name : string.Empty;
            bool overrideActive = activeIdx >= 0 && activeIdx < pointers.Count && !pointers[activeIdx].IsNull;

            return new QualitySettingsSnapshot(
                Levels: levels,
                LevelPipelinePointers: pointers,
                SerializedCurrentQuality: serializedCurrent,
                PerPlatformDefaultQuality: perPlatform,
                ActiveQualityIndex: activeIdx,
                ActiveQualityName: activeName,
                QualityOverrideActive: overrideActive,
                HasSerializedObject: true,
                Provenance: SettingProvenance.SerializedProven);
        }

        string hash = Convert.ToHexString(info.serializedType?.m_OldTypeHash ?? []);
        if (hash is Quality2018_2Hash or Quality2018_4Hash or Quality2019_2Hash)
        {
            return new QualitySettingsSnapshot(
                Levels: Array.Empty<ResolvedQualityLevelInfo>(),
                LevelPipelinePointers: Array.Empty<PPtr<MonoBehaviour>>(),
                SerializedCurrentQuality: 0,
                PerPlatformDefaultQuality: emptyPlatformMap,
                ActiveQualityIndex: 0,
                ActiveQualityName: string.Empty,
                QualityOverrideActive: false,
                HasSerializedObject: true,
                Provenance: SettingProvenance.SerializedProven);
        }

        bool hasMeshLodThreshold = hash == QualityMeshLodThresholdHash;
        bool hasAdaptiveVsync = hasMeshLodThreshold || hash == QualityAdaptiveVsyncHash;
        if (!hasAdaptiveVsync && hash is not (Quality2020Hash or Quality2021Hash or Quality2022Hash))
        {
            return new QualitySettingsSnapshot(
                Levels: Array.Empty<ResolvedQualityLevelInfo>(),
                LevelPipelinePointers: Array.Empty<PPtr<MonoBehaviour>>(),
                SerializedCurrentQuality: 0,
                PerPlatformDefaultQuality: emptyPlatformMap,
                ActiveQualityIndex: 0,
                ActiveQualityName: string.Empty,
                QualityOverrideActive: false,
                HasSerializedObject: true,
                Provenance: SettingProvenance.Default);
        }

        long qEnd = reader.byteStart + reader.byteSize;
        SkipGraphicsBytes(reader, qEnd, 0, player.fileName);
        if (qEnd - reader.Position < 2 * sizeof(int))
            throw new InvalidDataException($"Invalid QualitySettings layout in '{player.fileName}'.");

        int selected = reader.ReadInt32();
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException($"Invalid quality level count in '{player.fileName}'.");

        var strippedLevels = new List<ResolvedQualityLevelInfo>(count);
        var strippedPointers = new List<PPtr<MonoBehaviour>>(count);

        for (int i = 0; i < count; i++)
        {
            int nameLen = ReadGraphicsCount(reader, qEnd, 1, player.fileName);
            string name = System.Text.Encoding.UTF8.GetString(reader.ReadBytes(nameLen));
            reader.AlignStream();

            int pixelLightCount;
            int shadows;
            int shadowResolution;
            int shadowCascades;
            float shadowDistance;
            int antiAliasing;
            float lodBias;
            int maxLodLevel;
            PPtr<MonoBehaviour> ptr;

            if (hash is Quality2020Hash or Quality2021Hash)
            {
                if (qEnd - reader.Position < 16 * sizeof(int) + 4)
                    throw new InvalidDataException($"Invalid QualitySettings layout in '{player.fileName}'.");
                pixelLightCount = reader.ReadInt32();
                shadows = reader.ReadInt32();
                shadowResolution = reader.ReadInt32();
                _ = reader.ReadInt32(); // shadowProjection
                shadowCascades = reader.ReadInt32();
                shadowDistance = reader.ReadSingle();
                SkipGraphicsBytes(reader, qEnd, 8 * sizeof(int), player.fileName); // nearPlane..textureQuality
                _ = reader.ReadInt32(); // anisotropicTextures
                antiAliasing = reader.ReadInt32();
                SkipGraphicsBytes(reader, qEnd, 4, player.fileName);
                if (hash == Quality2021Hash)
                    SkipGraphicsBytes(reader, qEnd, sizeof(int), player.fileName);
                if (qEnd - reader.Position < 3 * sizeof(int) + 2)
                    throw new InvalidDataException($"Invalid QualitySettings layout in '{player.fileName}'.");
                _ = reader.ReadInt32(); // vSyncCount
                lodBias = reader.ReadSingle();
                maxLodLevel = reader.ReadInt32();
                SkipGraphicsBytes(reader, qEnd, 2, player.fileName);
                reader.AlignStream();
                SkipGraphicsBytes(reader, qEnd, 7 * sizeof(int) + 1, player.fileName);
                reader.AlignStream();
                SkipGraphicsBytes(reader, qEnd, sizeof(float), player.fileName);
                ptr = ReadGraphicsPointer(reader, qEnd, player.fileName);
            }
            else
            {
                if (qEnd - reader.Position < 14 * sizeof(int))
                    throw new InvalidDataException($"Invalid QualitySettings layout in '{player.fileName}'.");
                pixelLightCount = reader.ReadInt32();
                shadows = reader.ReadInt32();
                shadowResolution = reader.ReadInt32();
                _ = reader.ReadInt32(); // shadowProjection
                shadowCascades = reader.ReadInt32();
                shadowDistance = reader.ReadSingle();
                SkipGraphicsBytes(reader, qEnd, 8 * sizeof(int), player.fileName); // nearPlane..globalTextureMipmapLimit
                SkipGraphicsArray(reader, qEnd, 2 * sizeof(int), player.fileName); // textureMipmapLimitSettings
                if (qEnd - reader.Position < 2 * sizeof(int) + 5 + (hasAdaptiveVsync ? 1 : 0))
                    throw new InvalidDataException($"Invalid QualitySettings layout in '{player.fileName}'.");
                _ = reader.ReadInt32(); // anisotropicTextures
                antiAliasing = reader.ReadInt32();
                SkipGraphicsBytes(reader, qEnd, 5 + (hasAdaptiveVsync ? 1 : 0), player.fileName);
                reader.AlignStream();
                SkipGraphicsBytes(reader, qEnd, (2 + (hasAdaptiveVsync ? 2 : 0)) * sizeof(int), player.fileName);
                if (qEnd - reader.Position < sizeof(float) + (hasMeshLodThreshold ? sizeof(float) : 0) + sizeof(int) + 3)
                    throw new InvalidDataException($"Invalid QualitySettings layout in '{player.fileName}'.");
                lodBias = reader.ReadSingle();
                if (hasMeshLodThreshold)
                    SkipGraphicsBytes(reader, qEnd, sizeof(float), player.fileName);
                maxLodLevel = reader.ReadInt32();
                SkipGraphicsBytes(reader, qEnd, 3, player.fileName);
                reader.AlignStream();
                SkipGraphicsBytes(reader, qEnd, 7 * sizeof(int) + 1, player.fileName);
                reader.AlignStream();
                SkipGraphicsBytes(reader, qEnd, sizeof(float), player.fileName);
                ptr = ReadGraphicsPointer(reader, qEnd, player.fileName);
                SkipGraphicsBytes(reader, qEnd, 9 * sizeof(int), player.fileName); // terrain fields
            }

            if (ptr.m_FileID < 0 || (player.m_Externals is { Count: > 0 } && ptr.m_FileID > player.m_Externals.Count))
                throw new InvalidDataException($"Invalid QualitySettings pipeline reference in '{player.fileName}'.");

            strippedPointers.Add(ptr);
            strippedLevels.Add(new ResolvedQualityLevelInfo(
                Index: i,
                Name: name,
                HasCustomRenderPipeline: !ptr.IsNull,
                CustomRenderPipelineName: null,
                PixelLightCount: pixelLightCount,
                Shadows: shadows,
                ShadowResolution: shadowResolution,
                ShadowCascades: shadowCascades,
                ShadowDistance: shadowDistance,
                AntiAliasing: antiAliasing,
                LodBias: lodBias,
                MaximumLodLevel: maxLodLevel,
                Provenance: SettingProvenance.SerializedProven));
        }

        var strippedPlatformMap = TryReadStrippedPerPlatformDefaultQuality(reader, qEnd, strippedLevels.Count);
        int resolvedIndex = ResolveActiveQualityIndex(strippedLevels.Count, selected, strippedPlatformMap, effectiveTarget, qualityLevelOverride);
        string resolvedName = resolvedIndex >= 0 && resolvedIndex < strippedLevels.Count ? strippedLevels[resolvedIndex].Name : string.Empty;
        bool strippedOverrideActive = resolvedIndex >= 0 && resolvedIndex < strippedPointers.Count && !strippedPointers[resolvedIndex].IsNull;

        return new QualitySettingsSnapshot(
            Levels: strippedLevels,
            LevelPipelinePointers: strippedPointers,
            SerializedCurrentQuality: selected,
            PerPlatformDefaultQuality: strippedPlatformMap,
            ActiveQualityIndex: resolvedIndex,
            ActiveQualityName: resolvedName,
            QualityOverrideActive: strippedOverrideActive,
            HasSerializedObject: true,
            Provenance: SettingProvenance.SerializedProven);
    }

    internal static bool TryReadStrippedHdrpAssetSummary(MonoBehaviour asset, out StrippedHdrpAssetSummary summary) =>
        TryReadStrippedHdrpAssetSummary(asset, script: null, fields: null, out summary);

    internal static bool TryReadStrippedHdrpAssetSummary(
        MonoBehaviour asset,
        MonoScript? script,
        IDictionary? fields,
        out StrippedHdrpAssetSummary summary)
    {
        summary = default;
        string oldHash = Convert.ToHexString(asset.serializedType?.m_OldTypeHash ?? []);
        bool isKnownHdrpHash = oldHash is Hdrp8PipelineHash or Hdrp10PipelineHash
            or Hdrp12PipelineHash or Hdrp13PipelineHash or Hdrp14PipelineHash
            or Hdrp17PipelineHash or Hdrp17Point3PipelineHash or Hdrp17Point5PipelineHash;
        bool isHdrpScript = script is
        {
            m_Namespace: "UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline",
            m_ClassName: "HDRenderPipelineAsset"
        };
        if (!isKnownHdrpHash && !isHdrpScript && script != null)
            return false;

        int[] version = asset.assetsFile?.version ?? [];
        string generation = DetectHdrpGeneration(oldHash, version);

        if (fields != null)
        {
            if (fields.Contains("m_RenderPipelineSettings") && fields["m_RenderPipelineSettings"] is IDictionary rps
                && rps.Contains("supportedLitShaderMode") && rps["supportedLitShaderMode"] is int mode
                && mode is >= 0 and <= 2)
            {
                PPtr<MonoBehaviour>? vp = null;
                if (asset.assetsFile != null
                    && fields.Contains("m_DefaultVolumeProfile") && fields["m_DefaultVolumeProfile"] is IDictionary vpDict
                    && vpDict["m_FileID"] is int vf && vpDict["m_PathID"] is long vpId)
                {
                    var candidate = new PPtr<MonoBehaviour>(vf, vpId, asset.assetsFile);
                    if (!candidate.IsNull) vp = candidate;
                }
                else if (asset.assetsFile != null
                    && fields.Contains("m_ObsoleteDefaultVolumeProfile") && fields["m_ObsoleteDefaultVolumeProfile"] is IDictionary ovpDict
                    && ovpDict["m_FileID"] is int ovf && ovpDict["m_PathID"] is long ovpId)
                {
                    var candidate = new PPtr<MonoBehaviour>(ovf, ovpId, asset.assetsFile);
                    if (!candidate.IsNull) vp = candidate;
                }
                if (fields.Contains("m_LensAttenuation") && generation == "7")
                    generation = "9";
                summary = new StrippedHdrpAssetSummary(mode, generation, vp, SettingProvenance.SerializedProven);
                return true;
            }
        }

        if (!TryGetObjectInfo(asset, out var file, out var info))
            return false;

        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, "HDRenderPipelineAsset");
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodyStart = reader.Position;

        if (oldHash is Hdrp12PipelineHash or Hdrp13PipelineHash)
        {
            if (TryReadHdrp12To14LitMode(reader, bodyStart, end, intsBeforeLitMode: 7, out int mode))
            {
                summary = new StrippedHdrpAssetSummary(mode, generation, null, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        if (oldHash == Hdrp14PipelineHash)
        {
            if (TryReadHdrp12To14LitMode(reader, bodyStart, end, intsBeforeLitMode: 10, out int mode))
            {
                summary = new StrippedHdrpAssetSummary(mode, generation, null, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        if (oldHash == Hdrp17Point5PipelineHash)
        {
            if (TryReadHdrp17LitMode(reader, file, bodyStart, end, hasMigrationExtraInts: true, is17Point5: true, out int mode, out var vp))
            {
                summary = new StrippedHdrpAssetSummary(mode, "17.5", vp, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        if (oldHash == Hdrp17Point3PipelineHash)
        {
            if (TryReadHdrp17LitMode(reader, file, bodyStart, end, hasMigrationExtraInts: true, is17Point5: false, out int mode, out var vp))
            {
                summary = new StrippedHdrpAssetSummary(mode, "17.3", vp, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        if (oldHash == Hdrp17PipelineHash)
        {
            if (TryReadHdrp17LitMode(reader, file, bodyStart, end, hasMigrationExtraInts: false, is17Point5: false, out int mode, out var vp))
            {
                summary = new StrippedHdrpAssetSummary(mode, "17", vp, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        if (oldHash == Hdrp10PipelineHash)
        {
            if (TryReadHdrp10LitMode(reader, file, bodyStart, end, out int mode, out var vp))
            {
                summary = new StrippedHdrpAssetSummary(mode, "10", vp, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        if (oldHash == Hdrp8PipelineHash)
        {
            if (TryReadHdrp8LitMode(reader, file, bodyStart, end, out int mode, out var vp))
            {
                summary = new StrippedHdrpAssetSummary(mode, "8", vp, SettingProvenance.SerializedProven);
                return true;
            }
            return false;
        }

        int major = version.Length > 0 ? version[0] : 0;
        int minor = version.Length > 1 ? version[1] : 0;

        if (major >= 6000)
        {
            bool is17_5 = major > 6000 || minor >= 5;
            if (major > 6000 || minor >= 3)
            {
                if (is17_5 && TryReadHdrp17LitMode(reader, file, bodyStart, end, hasMigrationExtraInts: true, is17Point5: true, out int mode175, out var vp175))
                {
                    summary = new StrippedHdrpAssetSummary(mode175, "17.5", vp175, SettingProvenance.SerializedProven);
                    return true;
                }
                if (TryReadHdrp17LitMode(reader, file, bodyStart, end, hasMigrationExtraInts: true, is17Point5: false, out int mode173, out var vp173))
                {
                    summary = new StrippedHdrpAssetSummary(mode173, "17.3", vp173, SettingProvenance.SerializedProven);
                    return true;
                }
            }
            if (TryReadHdrp17LitMode(reader, file, bodyStart, end, hasMigrationExtraInts: false, is17Point5: false, out int mode17, out var vp17))
            {
                string gen17 = minor switch
                {
                    >= 5 => "17.5",
                    >= 3 => "17.3",
                    2 => "17.2",
                    1 => "17.1",
                    _ => "17"
                };
                summary = new StrippedHdrpAssetSummary(mode17, gen17, vp17, SettingProvenance.SerializedProven);
                return true;
            }
        }

        if (major == 2022 && minor >= 2 && TryReadHdrp12To14LitMode(reader, bodyStart, end, intsBeforeLitMode: 10, out int mode14))
        {
            summary = new StrippedHdrpAssetSummary(mode14, "14", null, SettingProvenance.SerializedProven);
            return true;
        }

        if (major is 2021 or 2022 && TryReadHdrp12To14LitMode(reader, bodyStart, end, intsBeforeLitMode: 7, out int mode12))
        {
            summary = new StrippedHdrpAssetSummary(mode12, major == 2021 ? "12" : "13", null, SettingProvenance.SerializedProven);
            return true;
        }

        if (TryReadHdrp10LitMode(reader, file, bodyStart, end, out int mode10, out var vp10))
        {
            summary = new StrippedHdrpAssetSummary(mode10, string.IsNullOrEmpty(generation) ? "10" : generation, vp10, SettingProvenance.SerializedProven);
            return true;
        }

        if (TryReadHdrp8LitMode(reader, file, bodyStart, end, out int mode8, out var vp8))
        {
            summary = new StrippedHdrpAssetSummary(mode8, major < 2020 && major > 0 ? "7" : "8", vp8, SettingProvenance.SerializedProven);
            return true;
        }

        if (TryReadHdrp7Or9LitMode(reader, file, bodyStart, end, out int mode79, out string gen79, out var vp79))
        {
            summary = new StrippedHdrpAssetSummary(mode79, gen79, vp79, SettingProvenance.SerializedProven);
            return true;
        }

        return false;
    }

    internal static bool TryRecoverCustomSrpSummary(
        MonoBehaviour asset,
        PlayerBehaviourFields? fields,
        MonoScript script,
        out CustomSrpSummary summary)
    {
        string className = script.m_ClassName ?? string.Empty;
        string ns = script.m_Namespace ?? string.Empty;
        string assemblyName = script.m_AssemblyName ?? string.Empty;

        var rendererPointers = new List<PPtr<MonoBehaviour>>();
        var recoveredFeatures = new List<string>();
        var seenFeatures = new HashSet<string>(StringComparer.Ordinal);
        RenderPathKind renderingPath = RenderPathKind.Custom;
        SettingProvenance provenance = SettingProvenance.Inferred;

        IDictionary? dict = null;
        if (fields != null)
        {
            try
            {
                dict = fields.Read(asset, script);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or Mono.Cecil.AssemblyResolutionException)
            {
                dict = null;
            }
        }

        if (dict == null && asset.serializedType?.m_Type is { m_Nodes.Count: > 0 } tree
            && TryGetObjectInfo(asset, out var file, out var info))
        {
            try
            {
                using var stream = file.reader.Clone();
                var reader = new ObjectReader(stream, file, info);
                reader.Reset();
                dict = TypeTreeHelper.ReadType(tree, reader);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
            {
                dict = null;
            }
        }

        if (dict != null && asset.assetsFile != null)
        {
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            bool pathFromSerialized = false;
            ScanCustomSrpGraph(dict, asset.assetsFile, string.Empty, visited, rendererPointers, recoveredFeatures, seenFeatures, ref renderingPath, ref pathFromSerialized);
            provenance = pathFromSerialized ? SettingProvenance.SerializedProven : SettingProvenance.Inferred;
        }

        if (renderingPath == RenderPathKind.Custom)
        {
            renderingPath = InferPathFromName(className);
            if (renderingPath == RenderPathKind.Unknown)
                renderingPath = RenderPathKind.Custom;
        }

        summary = new CustomSrpSummary(
            ClassName: className,
            Namespace: ns,
            AssemblyName: assemblyName,
            RenderingPath: renderingPath,
            RendererPointers: rendererPointers,
            RecoveredFeatures: recoveredFeatures,
            Provenance: provenance);
        return true;
    }

    private static void ScanCustomSrpGraph(
        object? node,
        SerializedFile ownerFile,
        string keyHint,
        HashSet<object> visited,
        List<PPtr<MonoBehaviour>> rendererPointers,
        List<string> recoveredFeatures,
        HashSet<string> seenFeatures,
        ref RenderPathKind renderingPath,
        ref bool pathFromSerialized)
    {
        if (node == null) return;

        if (node is IDictionary dict)
        {
            if (!visited.Add(dict)) return;

            if (dict.Contains("m_FileID") && dict.Contains("m_PathID")
                && dict["m_FileID"] is int fileId && dict["m_PathID"] is long pathId)
            {
                var ptr = new PPtr<MonoBehaviour>(fileId, pathId, ownerFile);
                if (!ptr.IsNull && IsValidExternalFileId(ownerFile, fileId)
                    && (keyHint.Contains("renderer", StringComparison.OrdinalIgnoreCase)
                        || keyHint.Contains("feature", StringComparison.OrdinalIgnoreCase)))
                {
                    rendererPointers.Add(ptr);
                    if (!string.IsNullOrWhiteSpace(keyHint) && seenFeatures.Add(keyHint))
                        recoveredFeatures.Add(keyHint);
                }
                return;
            }

            foreach (DictionaryEntry entry in dict)
            {
                string key = entry.Key as string ?? keyHint;
                object? val = entry.Value;
                if (val == null) continue;

                bool isPathKey = key.Contains("renderingpath", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("renderingmode", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("litshadermode", StringComparison.OrdinalIgnoreCase);

                if (isPathKey && !pathFromSerialized)
                {
                    if (val is int intMode)
                    {
                        var mapped = key.Contains("litshadermode", StringComparison.OrdinalIgnoreCase)
                            ? RenderPathKindMapping.FromHdrpSupportedLitShaderMode(intMode)
                            : key.Contains("renderingmode", StringComparison.OrdinalIgnoreCase)
                                ? RenderPathKindMapping.FromUrpRenderingMode(intMode)
                                : RenderPathKindMapping.FromBuiltInCameraRenderingPath(intMode);
                        if (mapped != RenderPathKind.Unknown)
                        {
                            renderingPath = mapped;
                            pathFromSerialized = true;
                        }
                    }
                    else if (val is string strMode)
                    {
                        var inferred = InferPathFromName(strMode);
                        if (inferred != RenderPathKind.Unknown)
                        {
                            renderingPath = inferred;
                            pathFromSerialized = true;
                        }
                    }
                }
                else if (val is string featureStr
                    && !string.IsNullOrWhiteSpace(featureStr)
                    && (key.Contains("feature", StringComparison.OrdinalIgnoreCase)
                        || key.Contains("renderer", StringComparison.OrdinalIgnoreCase)))
                {
                    if (seenFeatures.Add(featureStr))
                        recoveredFeatures.Add(featureStr);
                }
                else
                {
                    ScanCustomSrpGraph(val, ownerFile, key, visited, rendererPointers, recoveredFeatures, seenFeatures, ref renderingPath, ref pathFromSerialized);
                }
            }
        }
        else if (node is IList list)
        {
            if (!visited.Add(list)) return;
            for (int i = 0; i < list.Count; i++)
            {
                ScanCustomSrpGraph(list[i], ownerFile, keyHint, visited, rendererPointers, recoveredFeatures, seenFeatures, ref renderingPath, ref pathFromSerialized);
            }
        }
    }

    private static RenderPathKind InferPathFromName(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return RenderPathKind.Unknown;
        if (text.Contains("DeferredPlus", StringComparison.OrdinalIgnoreCase) || text.Contains("Deferred+", StringComparison.OrdinalIgnoreCase))
            return RenderPathKind.DeferredPlus;
        if (text.Contains("ForwardPlus", StringComparison.OrdinalIgnoreCase) || text.Contains("Forward+", StringComparison.OrdinalIgnoreCase))
            return RenderPathKind.ForwardPlus;
        if (text.Contains("Deferred", StringComparison.OrdinalIgnoreCase))
            return RenderPathKind.Deferred;
        if (text.Contains("Forward", StringComparison.OrdinalIgnoreCase))
            return RenderPathKind.Forward;
        return RenderPathKind.Unknown;
    }

    private static string DetectHdrpGeneration(string oldHash, int[] version) => oldHash switch
    {
        Hdrp17Point5PipelineHash => "17.5",
        Hdrp17Point3PipelineHash => "17.3",
        Hdrp17PipelineHash => "17",
        Hdrp14PipelineHash => "14",
        Hdrp13PipelineHash => "13",
        Hdrp12PipelineHash => "12",
        Hdrp10PipelineHash => "10",
        Hdrp8PipelineHash => "8",
        _ => version switch
        {
            [>= 6000, >= 5, ..] => "17.5",
            [>= 6000, >= 3, ..] => "17.3",
            [>= 6000, 2, ..] => "17.2",
            [>= 6000, 1, ..] => "17.1",
            [>= 6000, ..] => "17",
            [2022, >= 2, ..] => "14",
            [2022, ..] => "13",
            [2021, ..] => "12",
            [2020, >= 2, ..] => "10",
            [2020, ..] => "8",
            [> 0 and < 2020, ..] => "7",
            _ => string.Empty
        }
    };

    private static bool TryReadHdrp12To14LitMode(ObjectReader reader, long bodyStart, long end, int intsBeforeLitMode, out int mode)
    {
        mode = 0;
        reader.Position = bodyStart;
        try
        {
            if (end - reader.Position < 6 * sizeof(int)) return false;
            reader.Position += 6 * sizeof(int); // supportShadowMask..supportSubsurfaceScattering
            if (!TrySkipHdrpScalableSetting(reader, end)) return false; // sssSampleBudget
            if (end - reader.Position < 3 * sizeof(int) + (long)(intsBeforeLitMode + 1) * sizeof(int)) return false;
            reader.Position += 3 * sizeof(int); // volumetrics, clouds, supportLightLayers
            reader.Position += (long)intsBeforeLitMode * sizeof(int);
            int candidate = reader.ReadInt32();
            if (candidate is < 0 or > 2) return false;
            mode = candidate;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool TryReadHdrp17LitMode(
        ObjectReader reader,
        SerializedFile file,
        long bodyStart,
        long end,
        bool hasMigrationExtraInts,
        bool is17Point5,
        out int mode,
        out PPtr<MonoBehaviour>? defaultVolumeProfile)
    {
        mode = 0;
        defaultVolumeProfile = null;
        reader.Position = bodyStart;
        long headerPrefix = sizeof(int) + 3 * 172;
        if (end - reader.Position < headerPrefix + 2 * 12 + 3 * 64) return false;
        reader.Position += headerPrefix;
        var vpPtr = new PPtr<MonoBehaviour>(reader);
        if (!IsValidExternalFileId(file, vpPtr.m_FileID)) return false;
        reader.Position += 12 + 3 * 64;
        for (int i = 0; i < 4; i++)
        {
            if (!TrySkipHdrpStringList(reader, end)) return false;
        }
        if (end - reader.Position < 2 * sizeof(int)) return false;
        reader.Position += 2 * sizeof(int);
        if (!TrySkipHdrpPPtrList(reader, end)) return false;

        if (hasMigrationExtraInts)
        {
            int extraInts = is17Point5 ? 2 : 1;
            if (end - reader.Position < extraInts * sizeof(int)) return false;
            reader.Position += extraInts * sizeof(int);
        }

        int leadingBools = hasMigrationExtraInts ? 7 : 6;
        if (end - reader.Position < leadingBools * sizeof(int)) return false;
        reader.Position += leadingBools * sizeof(int);
        if (!TrySkipHdrpScalableSetting(reader, end)) return false; // sssSampleBudget
        if (!TrySkipHdrpScalableSetting(reader, end)) return false; // sssDownsampleSteps

        int intsBeforeLit = hasMigrationExtraInts ? (is17Point5 ? 22 : 21) : 18;
        if (end - reader.Position < (4 + intsBeforeLit + 1) * sizeof(int)) return false;
        reader.Position += (4 + intsBeforeLit) * sizeof(int); // volumetrics, clouds, layers, renderingLayerMaskBuffer, features..customBuffer
        int candidate = reader.ReadInt32();
        if (candidate is < 0 or > 2) return false;
        mode = candidate;
        defaultVolumeProfile = vpPtr.IsNull ? null : vpPtr;
        return true;
    }

    private static bool TryReadHdrp10LitMode(
        ObjectReader reader,
        SerializedFile file,
        long bodyStart,
        long end,
        out int mode,
        out PPtr<MonoBehaviour>? defaultVolumeProfile)
    {
        mode = 0;
        defaultVolumeProfile = null;
        long bodySize = end - bodyStart;
        if (bodySize < 236 + 64) return false;

        reader.Position = bodyStart;
        int firstWord = reader.ReadInt32();

        // Real Unity 2020.3 HDRP 10 layout.
        if (firstWord is >= 8 and <= 32 && bodySize >= 732 + 64)
        {
            reader.Position = bodyStart + 4 + 3 * 172 + 2 * 12;
            var vp = new PPtr<MonoBehaviour>(reader);
            if (IsValidExternalFileId(file, vp.m_FileID) && end - reader.Position >= 4 + 4 + 3 * 56 + 6 * 4)
            {
                reader.Position += 4 + 4 + 3 * 56 + 6 * 4;
                if (TrySkipHdrpScalableSetting(reader, end) && end - reader.Position >= 2 * 4)
                {
                    reader.Position += 2 * 4; // volumetrics, lightLayers
                    bool stringsOk = true;
                    for (int i = 0; i < 8; i++)
                    {
                        if (!TrySkipHdrpAlignedString(reader, end)) { stringsOk = false; break; }
                    }
                    if (stringsOk && end - reader.Position >= 8 * 4)
                    {
                        reader.Position += 7 * 4;
                        int candidate = reader.ReadInt32();
                        if (candidate is >= 0 and <= 2)
                        {
                            mode = candidate;
                            defaultVolumeProfile = vp.IsNull ? null : vp;
                            return true;
                        }
                    }
                }
            }
        }

        // Compact HDRP 10 layout.
        reader.Position = bodyStart + 24;
        var compactVp = new PPtr<MonoBehaviour>(reader);
        if (IsValidExternalFileId(file, compactVp.m_FileID) && end - reader.Position >= 4 + 4 + 12 + 3 * 60 + 6 * 4)
        {
            reader.Position += 4 + 4 + 12 + 3 * 60 + 6 * 4;
            if (TrySkipHdrpScalableSetting(reader, end) && end - reader.Position >= 9 * 4)
            {
                reader.Position += 8 * 4; // volumetrics, lightLayers, 6 ints
                int candidate = reader.ReadInt32();
                if (candidate is >= 0 and <= 2)
                {
                    mode = candidate;
                    defaultVolumeProfile = compactVp.IsNull ? null : compactVp;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryReadHdrp8LitMode(
        ObjectReader reader,
        SerializedFile file,
        long bodyStart,
        long end,
        out int mode,
        out PPtr<MonoBehaviour>? defaultVolumeProfile)
    {
        mode = 0;
        defaultVolumeProfile = null;
        if (end - bodyStart < 720) return false;

        reader.Position = bodyStart + 4 + 3 * 172 + 2 * 12;
        var vp = new PPtr<MonoBehaviour>(reader);
        if (!IsValidExternalFileId(file, vp.m_FileID)) return false;
        reader.Position += 3 * 44 + 8 * 4;
        for (int i = 0; i < 8; i++)
        {
            if (!TrySkipHdrpAlignedString(reader, end)) return false;
        }
        if (end - reader.Position < 8 * 4) return false;
        reader.Position += 8 * 4;
        for (int i = 0; i < 8; i++)
        {
            if (!TrySkipHdrpAlignedString(reader, end)) return false;
        }
        if (end - reader.Position < 8 * 4) return false;
        reader.Position += 7 * 4;
        int candidate = reader.ReadInt32();
        if (candidate is < 0 or > 2) return false;
        mode = candidate;
        defaultVolumeProfile = vp.IsNull ? null : vp;
        return true;
    }

    private static bool TryReadHdrp7Or9LitMode(
        ObjectReader reader,
        SerializedFile file,
        long bodyStart,
        long end,
        out int mode,
        out string generation,
        out PPtr<MonoBehaviour>? defaultVolumeProfile)
    {
        mode = 0;
        generation = "7";
        defaultVolumeProfile = null;

        // HDRP 9 with obsolete frame settings.
        if (end - bodyStart >= 4 + 3 * 172 + 2 * 12 + 4 + 12 + 3 * 60 + 6 * 4)
        {
            reader.Position = bodyStart + 4 + 3 * 172 + 2 * 12;
            var vp = new PPtr<MonoBehaviour>(reader);
            if (IsValidExternalFileId(file, vp.m_FileID))
            {
                reader.Position += 4 + 12 + 3 * 60 + 6 * 4;
                if (TrySkipHdrpScalableSetting(reader, end) && end - reader.Position >= 9 * 4)
                {
                    reader.Position += 8 * 4;
                    int candidate = reader.ReadInt32();
                    if (candidate is >= 0 and <= 2)
                    {
                        mode = candidate;
                        generation = "9";
                        defaultVolumeProfile = vp.IsNull ? null : vp;
                        return true;
                    }
                }
            }
        }

        // HDRP 7 serialized layout (lightLayerName strings inside RenderPipelineSettings).
        if (end - bodyStart >= 4 + 3 * 172 + 3 * 12 + 3 * 44 + 8 * 4)
        {
            reader.Position = bodyStart + 4 + 3 * 172 + 2 * 12;
            var vp = new PPtr<MonoBehaviour>(reader);
            if (IsValidExternalFileId(file, vp.m_FileID))
            {
                reader.Position += 3 * 44 + 8 * 4;
                bool stringsOk = true;
                for (int i = 0; i < 8; i++)
                {
                    if (!TrySkipHdrpAlignedString(reader, end)) { stringsOk = false; break; }
                }
                if (stringsOk && end - reader.Position >= 8 * 4)
                {
                    reader.Position += 7 * 4;
                    int candidate = reader.ReadInt32();
                    if (candidate is >= 0 and <= 2)
                    {
                        mode = candidate;
                        generation = "7";
                        defaultVolumeProfile = vp.IsNull ? null : vp;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TrySkipHdrpAlignedString(ObjectReader reader, long end)
    {
        if (end - reader.Position < sizeof(int)) return false;
        int len = reader.ReadInt32();
        if (len < 0) return false;
        long aligned = ((long)len + 3L) & ~3L;
        if (aligned > end - reader.Position) return false;
        reader.Position += aligned;
        return true;
    }

    private static bool TrySkipHdrpStringList(ObjectReader reader, long end)
    {
        if (end - reader.Position < sizeof(int)) return false;
        int count = reader.ReadInt32();
        if (count < 0) return false;
        for (int i = 0; i < count; i++)
        {
            if (!TrySkipHdrpAlignedString(reader, end)) return false;
        }
        return true;
    }

    private static bool TrySkipHdrpPPtrList(ObjectReader reader, long end)
    {
        if (end - reader.Position < sizeof(int)) return false;
        int count = reader.ReadInt32();
        if (count < 0 || (long)count * 12 > end - reader.Position) return false;
        reader.Position += (long)count * 12;
        return true;
    }

    private static bool TrySkipHdrpScalableSetting(ObjectReader reader, long end)
    {
        if (end - reader.Position < sizeof(int)) return false;
        int count = reader.ReadInt32();
        if (count < 0 || (long)count * sizeof(int) > end - reader.Position) return false;
        reader.Position += (long)count * sizeof(int);
        return TrySkipHdrpAlignedString(reader, end);
    }

    private static bool TryReadBuiltinShaderEnabled(IDictionary fields, string key, SerializedFile file, out bool enabled)
    {
        enabled = false;
        if (!fields.Contains(key) || fields[key] is not IDictionary entry)
            return false;
        int mode = ReadDictInt(entry, "m_Mode");
        if (mode == 0)
        {
            enabled = false;
            return true;
        }
        if (mode == 1)
        {
            enabled = true;
            return true;
        }
        if (mode == 2 && entry.Contains("m_Shader") && entry["m_Shader"] is IDictionary shaderDict
            && shaderDict["m_FileID"] is int fid && shaderDict["m_PathID"] is long pid)
        {
            enabled = pid != 0 && IsValidExternalFileId(file, fid);
            return true;
        }
        return false;
    }

    private static IReadOnlyList<ResolvedGraphicsTierInfo> ReadGraphicsTiersFromFields(IDictionary fields, BuildTarget fallbackTarget)
    {
        if (!fields.Contains("m_TierSettings") || fields["m_TierSettings"] is not IList rawTiers || rawTiers.Count == 0)
            return Array.Empty<ResolvedGraphicsTierInfo>();

        var result = new List<ResolvedGraphicsTierInfo>(rawTiers.Count);
        for (int i = 0; i < rawTiers.Count; i++)
        {
            if (rawTiers[i] is not IDictionary tierEntry) continue;
            int rawTarget = ReadDictInt(tierEntry, "m_BuildTarget");
            var platform = MapBuildTargetGroupToBuildTarget(rawTarget, fallbackTarget);
            int rawTier = ReadDictInt(tierEntry, "m_Tier", 2);
            var tierLevel = rawTier switch
            {
                0 => GraphicsTierLevel.Tier1,
                1 => GraphicsTierLevel.Tier2,
                _ => GraphicsTierLevel.Tier3
            };

            var settings = tierEntry.Contains("m_Settings") && tierEntry["m_Settings"] is IDictionary s ? s : tierEntry;
            var path = RenderPathKindMapping.FromTierSettingsRenderingPath(ReadDictInt(settings, "renderingPath", 1));
            bool useHdr = ReadDictBool(settings, "useHDR");
            bool useCascadedShadows = ReadDictBool(settings, "useCascadedShadowMaps");
            bool useProbeBlending = ReadDictBool(settings, "useReflectionProbeBlending");
            bool useProbeBoxProjection = ReadDictBool(settings, "useReflectionProbeBoxProjection");

            result.Add(new ResolvedGraphicsTierInfo(
                Platform: platform,
                Tier: tierLevel,
                RenderingPath: path,
                UseHdr: useHdr,
                UseCascadedShadowMaps: useCascadedShadows,
                UseReflectionProbeBlending: useProbeBlending,
                UseReflectionProbeBoxProjection: useProbeBoxProjection,
                Provenance: SettingProvenance.SerializedProven));
        }
        return result;
    }

    internal static BuildTarget MapBuildTargetGroupToBuildTarget(int buildTargetGroup, BuildTarget fallback) => buildTargetGroup switch
    {
        1 => BuildTarget.StandaloneWindows64,
        4 => BuildTarget.iOS,
        7 => BuildTarget.Android,
        13 => BuildTarget.WebGL,
        14 => BuildTarget.WSAPlayer,
        19 => BuildTarget.PS4,
        21 => BuildTarget.XboxOne,
        25 => BuildTarget.tvOS,
        27 => BuildTarget.Switch,
        _ => fallback
    };

    internal static bool PlatformsMatch(BuildTarget tierPlatform, BuildTarget targetPlatform)
    {
        if (tierPlatform == targetPlatform) return true;
        bool tierIsStandalone = tierPlatform is BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64
            or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64;
        bool targetIsStandalone = targetPlatform is BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64
            or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64;
        return tierIsStandalone && targetIsStandalone;
    }

    internal static ResolvedGraphicsTierInfo? SelectEffectiveTier(IReadOnlyList<ResolvedGraphicsTierInfo> tiers, BuildTarget platform)
    {
        if (tiers.Count == 0) return null;
        ResolvedGraphicsTierInfo? bestMatch = null;
        ResolvedGraphicsTierInfo? bestAny = null;
        for (int i = 0; i < tiers.Count; i++)
        {
            var tier = tiers[i];
            if (bestAny == null || tier.Tier > bestAny.Tier)
            {
                bestAny = tier;
            }
            if (PlatformsMatch(tier.Platform, platform) && (bestMatch == null || tier.Tier > bestMatch.Tier))
            {
                bestMatch = tier;
            }
        }
        return bestMatch ?? bestAny;
    }

    private static Dictionary<string, int> ReadPerPlatformDefaultQualityFromFields(IDictionary fields)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!fields.Contains("m_PerPlatformDefaultQuality") || fields["m_PerPlatformDefaultQuality"] is not IList rawMap)
            return map;

        for (int i = 0; i < rawMap.Count; i++)
        {
            if (rawMap[i] is KeyValuePair<object, object> kv && kv.Key is string keyStr && kv.Value is int intVal)
            {
                map[keyStr] = intVal;
            }
            else if (rawMap[i] is IDictionary pairDict
                && pairDict.Contains("first") && pairDict["first"] is string firstStr
                && pairDict.Contains("second") && pairDict["second"] is int secondInt)
            {
                map[firstStr] = secondInt;
            }
        }
        return map;
    }

    private static Dictionary<string, int> TryReadStrippedPerPlatformDefaultQuality(ObjectReader reader, long end, int levelCount)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (levelCount <= 0 || end - reader.Position < sizeof(int))
            return map;

        long saved = reader.Position;
        int count = reader.ReadInt32();
        if (count < 0 || (long)count * (2 * sizeof(int)) > end - reader.Position)
        {
            reader.Position = saved;
            return map;
        }

        for (int i = 0; i < count; i++)
        {
            if (end - reader.Position < sizeof(int))
            {
                reader.Position = saved;
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
            int len = reader.ReadInt32();
            long aligned = ((long)len + 3L) & ~3L;
            if (len < 0 || aligned + sizeof(int) > end - reader.Position)
            {
                reader.Position = saved;
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
            string key = System.Text.Encoding.UTF8.GetString(reader.ReadBytes(len));
            reader.AlignStream();
            int value = reader.ReadInt32();
            if (value < 0 || value >= levelCount)
            {
                reader.Position = saved;
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
            map[key] = value;
        }
        return map;
    }

    private static int ResolveActiveQualityIndex(
        int levelCount,
        int serializedCurrentQuality,
        IReadOnlyDictionary<string, int> perPlatformDefaultQuality,
        BuildTarget effectiveTarget,
        int? qualityLevelOverride)
    {
        if (levelCount <= 0)
            return 0;

        if (qualityLevelOverride.HasValue && (uint)qualityLevelOverride.Value < (uint)levelCount)
            return qualityLevelOverride.Value;

        if (perPlatformDefaultQuality.Count > 0 && TryResolvePlatformQualityIndex(perPlatformDefaultQuality, effectiveTarget, out int platformIdx)
            && (uint)platformIdx < (uint)levelCount)
        {
            return platformIdx;
        }

        if ((uint)serializedCurrentQuality < (uint)levelCount)
            return serializedCurrentQuality;

        return 0;
    }

    private static bool TryResolvePlatformQualityIndex(
        IReadOnlyDictionary<string, int> perPlatformDefaultQuality,
        BuildTarget target,
        out int index)
    {
        string[] keys = target switch
        {
            BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => [target.ToString(), "Windows", "Win64", "Standalone"],
            BuildTarget.StandaloneOSX => [target.ToString(), "OSX", "Standalone"],
            BuildTarget.StandaloneLinux64 => [target.ToString(), "Linux", "Standalone"],
            BuildTarget.iOS => ["iPhone", "iOS"],
            BuildTarget.WSAPlayer => ["Windows Store Apps", "WSA", target.ToString()],
            BuildTarget.Switch => ["Nintendo Switch", "Switch"],
            _ => [target.ToString()]
        };

        for (int i = 0; i < keys.Length; i++)
        {
            if (perPlatformDefaultQuality.TryGetValue(keys[i], out index))
                return true;
        }

        index = 0;
        return false;
    }

    private static int ReadDictInt(IDictionary dict, string key, int defaultValue = 0)
    {
        if (!dict.Contains(key) || dict[key] == null) return defaultValue;
        return dict[key] switch
        {
            int i => i,
            long l => checked((int)l),
            byte b => b,
            _ => defaultValue
        };
    }

    private static float ReadDictFloat(IDictionary dict, string key, float defaultValue = 0f)
    {
        if (!dict.Contains(key) || dict[key] == null) return defaultValue;
        return dict[key] switch
        {
            float f => f,
            double d => (float)d,
            int i => i,
            _ => defaultValue
        };
    }

    private static bool ReadDictBool(IDictionary dict, string key, bool defaultValue = false)
    {
        if (!dict.Contains(key) || dict[key] == null) return defaultValue;
        return dict[key] switch
        {
            bool b => b,
            byte bt => bt != 0,
            int i => i != 0,
            _ => defaultValue
        };
    }

    private static PPtr<MonoBehaviour> ReadGraphicsPointer(ObjectReader reader, long end, string fileName)
    {
        if (end - reader.Position < 12)
            throw new InvalidDataException($"Invalid GraphicsSettings/QualitySettings layout in '{fileName}'.");
        return new PPtr<MonoBehaviour>(reader);
    }

    private static void SkipGraphicsArray(ObjectReader reader, long end, int stride, string fileName)
    {
        if (end - reader.Position < sizeof(int))
            throw new InvalidDataException($"Invalid GraphicsSettings/QualitySettings layout in '{fileName}'.");
        int length = reader.ReadInt32();
        SkipGraphicsBytes(reader, end, (long)length * stride, fileName);
    }

    private static int ReadGraphicsCount(ObjectReader reader, long end, int minimumStride, string fileName)
    {
        if (end - reader.Position < sizeof(int))
            throw new InvalidDataException($"Invalid GraphicsSettings/QualitySettings layout in '{fileName}'.");
        int count = reader.ReadInt32();
        if (count < 0 || (long)count * minimumStride > end - reader.Position)
            throw new InvalidDataException($"Invalid GraphicsSettings/QualitySettings layout in '{fileName}'.");
        return count;
    }

    private static void SkipGraphicsBytes(ObjectReader reader, long end, long bytes, string fileName)
    {
        if (bytes < 0 || bytes > end - reader.Position)
            throw new InvalidDataException($"Invalid GraphicsSettings/QualitySettings layout in '{fileName}'.");
        reader.Position += bytes;
    }
}
