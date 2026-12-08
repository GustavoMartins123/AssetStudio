using System;
using System.Collections;
using System.IO;
using System.Linq;

namespace AssetStudio.Analysis;

internal static class PlayerRenderPipelineSettings
{
    internal const string UniversalNamespace = "UnityEngine.Rendering.Universal";
    internal const string Renderer2D = "2D Renderer";
    internal const string HighDefinition = "HDRP";

    internal static string PipelineName(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (UniversalNamespace, "UniversalRenderPipelineAsset") => "URP",
        ("UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline", "HDRenderPipelineAsset") => HighDefinition,
        ("UnityEngine.Rendering.LWRP", "LightweightRenderPipelineAsset") => "LWRP",
        _ => $"Custom SRP ({script.m_ClassName})"
    };

    internal static string RendererName(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (UniversalNamespace or "UnityEngine.Experimental.Rendering.Universal", "Renderer2DData") => Renderer2D,
        (UniversalNamespace, "UniversalRendererData" or "ForwardRendererData") => "Universal Renderer",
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

    private static PPtr<MonoBehaviour>? ReadSettings(SerializedFile file, ClassIDType kind, TypeTreeStore typeTrees)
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
        if (kind == ClassIDType.GraphicsSettings && hash is graphics2020 or graphics2021 or "B256A381CA4E71209D4957BC77A56694" or "3B625F7E2F02835439539045922904A4" or "53B5F22312B4845018C5A7FA4251DE6B")
        {
            int builtinShaderCount = hash is graphics2020 or graphics2021 ? 8 : 7;
            Skip(builtinShaderCount * 16 + sizeof(int)); // built-in shader settings and m_VideoShadersIncludeMode
            SkipArray(12); // m_AlwaysIncludedShaders
            SkipArray(12); // m_PreloadedShaders
            if (hash != graphics2020) Skip(sizeof(int)); // preloading time limit
            Skip(12); // default sprite material
            return ReadPointer();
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
