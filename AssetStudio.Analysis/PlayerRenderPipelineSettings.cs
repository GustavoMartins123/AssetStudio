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
    internal const string Universal = "URP";
    internal const string UniversalRenderer = "Universal Renderer";
    internal const string Renderer2D = "2D Renderer";
    internal const string HighDefinition = "HDRP";

    internal const string Urp14PipelineAssetTypeHash = "BF362E053D05D8A86558BC2BE3E03493";
    internal const string UniversalPipelineAssetScriptHash = "4569BF26ECCBF4E40C98378E038BA4D0";
    internal const string Urp14CameraDataTypeHashA = "A2154A786229879B389EE3FF120FDE58";
    internal const string Urp14CameraDataTypeHashB = "7A0BDE3AC6D739F92105CFE5613DF2E0";
    internal const string UniversalCameraDataScriptHash = "7F127FED55657DC181275154E610AC08";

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
        PPtr<MonoBehaviour>? DefaultVolumeProfile = null);

    internal readonly record struct StrippedUniversalCameraData(
        bool IsOverlay,
        int RendererIndex,
        uint VolumeLayerMask = 1u,
        PPtr<Transform>? VolumeTrigger = null,
        bool RenderPostProcessing = false);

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
        float DirectLightingStrength);

    internal static string PipelineName(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (UniversalNamespace, "UniversalRenderPipelineAsset") => Universal,
        ("UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline", "HDRenderPipelineAsset") => HighDefinition,
        ("UnityEngine.Rendering.LWRP", "LightweightRenderPipelineAsset") => "LWRP",
        _ => $"Custom SRP ({script.m_ClassName})"
    };

    internal static string RendererName(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (UniversalNamespace or "UnityEngine.Experimental.Rendering.Universal", "Renderer2DData") => Renderer2D,
        (UniversalNamespace, "UniversalRendererData" or "ForwardRendererData") => UniversalRenderer,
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

        // URP 10-17 common prefix:
        // +0: k_AssetVersion (4), +4: k_AssetPreviousVersion (4), +8: m_RendererType (4),
        // +12: obsolete m_RendererData PPtr (12), +24: m_RendererDataList count (4) + 12B * count,
        // followed by m_DefaultRendererIndex (4), m_RequireDepthTexture (4), m_RequireOpaqueTexture (4),
        // m_OpaqueDownsampling (4), m_SupportsTerrainHoles (4), m_SupportsHDR (4), ...
        const int headerBeforeRendererList = 3 * sizeof(int) + 12;
        const int urp14PostListFixedBytes = 284;
        const int urp14ColorGradingModeOffset = 212;
        RequireBytes(reader, end, headerBeforeRendererList + sizeof(int), "UniversalRenderPipelineAsset");
        int assetVersion = reader.ReadInt32();
        reader.Position += 2 * sizeof(int) + 12; // k_AssetPreviousVersion, m_RendererType, obsolete m_RendererData
        int rendererCount = reader.ReadInt32();
        long remainingAfterCount = end - reader.Position;
        if (rendererCount < 0 || rendererCount > 64 || (long)rendererCount * 12 > remainingAfterCount)
        {
            if (matchedByUrp14Hash)
                throw new InvalidDataException($"Invalid UniversalRenderPipelineAsset layout in '{file.fileName}'.");
            return false;
        }

        long postListBytes = remainingAfterCount - (long)rendererCount * 12;
        if (matchedByUrp14Hash && !matchedByScript && postListBytes != urp14PostListFixedBytes)
            throw new InvalidDataException($"Invalid UniversalRenderPipelineAsset layout in '{file.fileName}'.");
        if (postListBytes < 24 || postListBytes > 1024)
            return false;

        var renderers = new PPtr<MonoBehaviour>[rendererCount];
        for (int i = 0; i < rendererCount; i++)
            renderers[i] = new PPtr<MonoBehaviour>(reader);

        long postListStart = reader.Position;
        int defaultIndex = reader.ReadInt32();
        if ((uint)defaultIndex >= (uint)rendererCount)
            throw new InvalidDataException($"Invalid renderer list or default renderer index on '{asset.m_Name}'.");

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
        TryScanReflectionProbeFlags(reader, postListStart, end, assetVersion, ref probeBlending, ref probeBoxProjection, ref probeAtlas);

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
            defaultVolumeProfile);
        return true;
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

        // URP 10-17 UniversalAdditionalCameraData layout:
        // +0: m_RenderShadows (4), +4: m_RequiresDepthTextureOption (4), +8: m_RequiresOpaqueTextureOption (4),
        // +12: m_CameraType (4), +16: m_Cameras count (4) + 12B * count,
        // immediately followed by:
        // +0: m_RendererIndex (4), +4: m_VolumeLayerMask (4U), +8: m_VolumeTrigger (12B PPtr),
        // +20: m_VolumeFrameworkUpdateModeOption (4), +24: m_RenderPostProcessing (4B).
        const int minPostCamerasBytes = 28;
        const int urp14PostCamerasBytes = 128;
        if (end - reader.Position < 5 * sizeof(int))
        {
            if (matchedByLegacyHash)
                throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");
            return false;
        }
        reader.Position += 3 * sizeof(int);
        int cameraType = reader.ReadInt32();
        if (cameraType is not (0 or 1))
        {
            if (matchedByLegacyHash)
                throw new InvalidDataException($"Invalid m_CameraType in '{file.fileName}' #{component.m_PathID}.");
            return false;
        }
        int cameraCount = reader.ReadInt32();
        long remaining = end - reader.Position;
        if (cameraCount < 0 || cameraCount > 256 || (long)cameraCount * 12 + minPostCamerasBytes > remaining)
        {
            if (matchedByLegacyHash)
                throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");
            return false;
        }

        long postCamerasBytes = remaining - (long)cameraCount * 12;
        if (matchedByLegacyHash && !matchedByScript && postCamerasBytes != urp14PostCamerasBytes)
            throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");
        if (postCamerasBytes > 512)
            return false;

        reader.Position += (long)cameraCount * 12;
        int rendererIndex = reader.ReadInt32();
        uint volumeLayerMask = reader.ReadUInt32();
        var volumeTrigger = new PPtr<Transform>(reader);
        int volumeUpdateMode = reader.ReadInt32();
        if (volumeUpdateMode is < 0 or > 2)
            return false;
        byte postByte = reader.ReadByte();
        if (postByte > 1)
            return false;
        reader.AlignStream();

        data = new StrippedUniversalCameraData(
            cameraType == 1,
            rendererIndex,
            volumeLayerMask,
            volumeTrigger,
            postByte != 0);
        return true;
    }

    internal static bool TryReadStrippedUniversalRendererData(
        MonoBehaviour rendererAsset,
        MonoScript? script,
        out StrippedUniversalRendererData data)
    {
        data = default;
        if (script is not { m_Namespace: UniversalNamespace, m_ClassName: "UniversalRendererData" or "ForwardRendererData" })
            return false;

        if (!TryGetObjectInfo(rendererAsset, out var file, out var info))
            return false;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        try
        {
            SkipMonoBehaviourHeader(reader, end, script.m_ClassName);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        long bodyStart = reader.Position;
        long bodySize = end - bodyStart;
        if (bodySize < 12)
            return false;

        // m_RendererFeatures (count + count*12B PPtr) is immediately followed by m_RendererFeatureMap (same count + count*8B int64).
        // Prefix before m_RendererFeatures: 0B (URP 10/12), 12B (URP 14 debugShaders), or 24B (URP 17 debugShaders + probeVolumeResources).
        int majorVersion = file.version is { Length: > 0 } v ? v[0] : 0;
        int[] candidatePrefixes = majorVersion >= 6000
            ? [24, 12, 0]
            : majorVersion >= 2022
                ? [12, 24, 0]
                : [0, 12, 24];

        PPtr<MonoBehaviour>[]? features = null;
        foreach (int prefix in candidatePrefixes)
        {
            if (TryReadRendererFeaturesAt(reader, file, bodyStart + prefix, end, out var parsedFeatures))
            {
                features = parsedFeatures;
                break;
            }
        }
        features ??= [];

        int renderingMode = 0;
        if (script.m_ClassName == "UniversalRendererData")
        {
            // m_RenderingMode sits in the fixed tail: 20B from end in v2 (URP 14), 28B or 32B from end in v3 (URP 17).
            int[] tailOffsets = majorVersion >= 6000 ? [28, 32, 20] : [20, 28, 32];
            foreach (int tailOffset in tailOffsets)
            {
                if (TryReadRenderingModeAtTail(reader, bodyStart, end, tailOffset, out int mode))
                {
                    renderingMode = mode;
                    break;
                }
            }
        }

        data = new StrippedUniversalRendererData(renderingMode, features);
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
        if (bodySize < 24 || bodySize > 128)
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
        if (bodySize < 32 || bodySize > 128)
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
                data = new StrippedUrpSsaoFeatureData(active, intensity, radius, directStrength);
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
            data = new StrippedUrpSsaoFeatureData(active, int12, rad12, dir12);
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
        if (asmLen < 0 || asmLen > 256)
        {
            reader.Position = startPos;
            return false;
        }

        int dataOffset = afterNs + sizeof(int) + ((asmLen + 3) & ~3);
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
        ref bool probeAtlas)
    {
        // Locate AdditionalLightsShadowResolutionTierLow/Medium/High (3 ascending power-of-2 resolutions in [128..4096]),
        // immediately followed by m_ReflectionProbeBlending, m_ReflectionProbeBoxProjection, and (URP 17.2+) m_ReflectionProbeAtlas.
        long scanStart = postListStart + 40;
        long scanEnd = Math.Min(end - 20, postListStart + 160);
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
                return;
            }
        }

        static bool IsShadowResolutionPowerOfTwo(int v) =>
            v is 128 or 256 or 512 or 1024 or 2048 or 4096;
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
        out PPtr<MonoBehaviour>[] features)
    {
        features = [];
        if (listOffset < reader.byteStart || listOffset + 2 * sizeof(int) > end)
            return false;

        reader.Position = listOffset;
        int featCount = reader.ReadInt32();
        if (featCount < 0 || featCount > 128)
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

        features = parsed;
        return true;
    }

    private static bool TryReadRenderingModeAtTail(
        ObjectReader reader,
        long bodyStart,
        long end,
        int bytesFromEnd,
        out int renderingMode)
    {
        renderingMode = 0;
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
        int accurateGbufferNormals = reader.ReadInt32();
        int intermediateTexMode = reader.ReadInt32();

        if ((overrideStencil is not (0 or 1))
            || (stencilRef is < 0 or > 255)
            || (stencilComp is < 0 or > 8)
            || (passOp is < 0 or > 7)
            || (failOp is < 0 or > 7)
            || (zFailOp is < 0 or > 7)
            || (shadowTransparentReceive is not (0 or 1))
            || (mode is < 0 or > 2)
            || (depthPriming is < 0 or > 2)
            || (copyDepth is < 0 or > 2)
            || (accurateGbufferNormals is not (0 or 1))
            || (intermediateTexMode is not (0 or 1)))
        {
            return false;
        }

        renderingMode = mode;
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
    internal static PPtr<MonoBehaviour>? ReadActivePipeline(SerializedFile file, TypeTreeStore typeTrees)
    {
        if (file.version[0] == 0) return null;
        if (file.version[0] < 2017 || (file.version[0] == 2017 && file.version[1] < 1))
            return new(0, 0, file);
        if (!file.m_Objects.Any(i => i.classID == (int)ClassIDType.QualitySettings))
            return ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees);
        var quality = ReadSettings(file, ClassIDType.QualitySettings, typeTrees);
        // A null quality override selects GraphicsSettings.defaultRenderPipeline in Unity.
        return quality is { IsNull: true } ? ReadSettings(file, ClassIDType.GraphicsSettings, typeTrees) : quality;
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
        const string quality2020 = "6AF9DB8F2E101CAC5AD39A8981D8FBC6";
        const string graphics2020_1 = "FF5CB04E346B563985D70F7745301B2D";
        const string graphics2020 = "C6012F70E1F99F05270B166223CC9230";
        const string quality2021 = "8241E914E4354F2B3A08F23C4E6B7C9B";
        const string graphics2021 = "9B60E765E21D199E3EAEF5540018E8DA";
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
        if (kind == ClassIDType.GraphicsSettings && hash is graphics2020_1 or graphics2020 or graphics2021 or graphics2022_1 or graphics6000 or graphics2022 or "53B5F22312B4845018C5A7FA4251DE6B")
        {
            if (pipelineType != null && hash is not (graphics2021 or graphics2022_1 or graphics2022 or graphics6000)) return null;
            int builtinShaderCount = hash is graphics2020_1 or graphics2020 or graphics2021 or graphics2022_1 ? 8 : 7;
            Skip(builtinShaderCount * 16 + sizeof(int)); // built-in shader settings and m_VideoShadersIncludeMode
            SkipArray(12); // m_AlwaysIncludedShaders
            SkipArray(12); // m_PreloadedShaders
            if (hash is not (graphics2020_1 or graphics2020)) Skip(sizeof(int)); // preloading time limit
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
            if (hash == graphics6000)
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
}
