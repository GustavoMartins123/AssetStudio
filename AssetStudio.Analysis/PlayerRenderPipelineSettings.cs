using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Analysis;

internal static class PlayerRenderPipelineSettings
{
    internal const string UniversalNamespace = "UnityEngine.Rendering.Universal";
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
        int ColorGradingMode);

    internal readonly record struct StrippedUniversalCameraData(
        bool IsOverlay,
        int RendererIndex);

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

    internal static bool TryReadStrippedUniversalPipeline(MonoBehaviour asset, out StrippedUniversalPipelineData data)
    {
        data = default;
        var serializedType = asset.serializedType;
        string oldHash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? []);
        if (oldHash != Urp14PipelineAssetTypeHash)
            return false;
        if (serializedType?.m_ScriptID is { Length: > 0 } scriptId &&
            Convert.ToHexString(scriptId) != UniversalPipelineAssetScriptHash)
            return false;

        var file = asset.assetsFile;
        var info = GetObjectInfo(asset);
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        SkipMonoBehaviourHeader(reader, end, "UniversalRenderPipelineAsset");

        // URP 14 (k_AssetVersion 11) layout verified by release type hash BF362E053D05D8A86558BC2BE3E03493:
        // +0: k_AssetVersion (4), +4: k_AssetPreviousVersion (4), +8: m_RendererType (4),
        // +12: obsolete m_RendererData PPtr (12), +24: m_RendererDataList count (4) + 12B * count,
        // followed by 284 bytes of fixed-size aligned settings starting at m_DefaultRendererIndex.
        const int headerBeforeRendererList = 3 * sizeof(int) + 12;
        const int postListFixedBytes = 284;
        const int colorGradingModeOffset = 212;
        RequireBytes(reader, end, headerBeforeRendererList + sizeof(int), "UniversalRenderPipelineAsset");
        reader.Position += headerBeforeRendererList;
        int rendererCount = reader.ReadInt32();
        if (rendererCount < 0 || end - reader.Position != (long)rendererCount * 12 + postListFixedBytes)
            throw new InvalidDataException($"Invalid UniversalRenderPipelineAsset layout in '{file.fileName}'.");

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

        reader.Position = postListStart + colorGradingModeOffset;
        int colorGradingMode = reader.ReadInt32();
        if (colorGradingMode is not (0 or 1))
            throw new InvalidDataException($"Invalid m_ColorGradingMode on '{asset.m_Name}'.");

        data = new StrippedUniversalPipelineData(
            renderers,
            defaultIndex,
            requireDepthTexture,
            requireOpaqueTexture,
            supportsHdr,
            colorGradingMode);
        return true;
    }

    internal static bool TryReadStrippedUniversalCameraData(MonoBehaviour component, out StrippedUniversalCameraData data)
    {
        data = default;
        var serializedType = component.serializedType;
        string oldHash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? []);
        if (oldHash is not (Urp14CameraDataTypeHashA or Urp14CameraDataTypeHashB))
            return false;
        if (serializedType?.m_ScriptID is { Length: > 0 } scriptId &&
            Convert.ToHexString(scriptId) != UniversalCameraDataScriptHash)
            return false;

        var file = component.assetsFile;
        var info = GetObjectInfo(component);
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        long end = reader.byteStart + reader.byteSize;
        SkipMonoBehaviourHeader(reader, end, "UniversalAdditionalCameraData");

        // URP 14 UniversalAdditionalCameraData layout:
        // +0: m_RenderShadows (4), +4: m_RequiresDepthTextureOption (4), +8: m_RequiresOpaqueTextureOption (4),
        // +12: m_CameraType (4), +16: m_Cameras count (4) + 12B * count,
        // followed by 128 bytes of fixed-size fields starting at m_RendererIndex (4).
        const int postCamerasFixedBytes = 128;
        RequireBytes(reader, end, 5 * sizeof(int), "UniversalAdditionalCameraData");
        reader.Position += 3 * sizeof(int);
        int cameraType = reader.ReadInt32();
        if (cameraType is not (0 or 1))
            throw new InvalidDataException($"Invalid m_CameraType in '{file.fileName}' #{component.m_PathID}.");
        int cameraCount = reader.ReadInt32();
        if (cameraCount < 0 || end - reader.Position != (long)cameraCount * 12 + postCamerasFixedBytes)
            throw new InvalidDataException($"Invalid UniversalAdditionalCameraData layout in '{file.fileName}' #{component.m_PathID}.");

        reader.Position += (long)cameraCount * 12;
        int rendererIndex = reader.ReadInt32();
        data = new StrippedUniversalCameraData(cameraType == 1, rendererIndex);
        return true;
    }

    private static ObjectInfo GetObjectInfo(AssetStudio.Object obj) =>
        obj.assetsFile.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info)
            ? info
            : new ObjectInfo
            {
                byteStart = obj.reader.byteStart,
                byteSize = obj.byteSize,
                classID = (int)obj.type,
                m_PathID = obj.m_PathID,
                serializedType = obj.serializedType
            };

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
        const string graphics2022 = "3B625F7E2F02835439539045922904A4";
        const string graphics6000 = "B256A381CA4E71209D4957BC77A56694";
        if (kind == ClassIDType.GraphicsSettings && hash is graphics2020 or graphics2021 or graphics6000 or graphics2022 or "53B5F22312B4845018C5A7FA4251DE6B")
        {
            if (pipelineType != null && hash is not (graphics2021 or graphics2022 or graphics6000)) return null;
            int builtinShaderCount = hash is graphics2020 or graphics2021 ? 8 : 7;
            Skip(builtinShaderCount * 16 + sizeof(int)); // built-in shader settings and m_VideoShadersIncludeMode
            SkipArray(12); // m_AlwaysIncludedShaders
            SkipArray(12); // m_PreloadedShaders
            if (hash != graphics2020) Skip(sizeof(int)); // preloading time limit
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
