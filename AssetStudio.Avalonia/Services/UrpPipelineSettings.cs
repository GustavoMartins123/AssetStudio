using System;
using System.Collections;
using System.IO;
using System.Linq;

namespace AssetStudio.Avalonia.Services;

internal static class UrpPipelineSettings
{
    // A null PPtr is Unity's built-in pipeline. A missing schema cannot identify a pipeline.
    internal static PPtr<MonoBehaviour>? ReadActivePipeline(SerializedFile file, TypeTreeStore typeTrees)
    {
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
                return PipelineField(fields, "m_CustomRenderPipeline");
            if (fields["m_CurrentQuality"] is int index && fields["m_QualitySettings"] is IList levels &&
                (uint)index < (uint)levels.Count && levels[index] is IDictionary level)
                return PipelineField(level, "customRenderPipeline");
            throw new InvalidDataException("Invalid current quality level in the player settings.");
        }

        // Release type hashes identify these stripped native layouts, including alignment.
        // Reject other layouts before seeking to any field.
        string hash = Convert.ToHexString(info.serializedType?.m_OldTypeHash ?? []);
        const string quality2020 = "6AF9DB8F2E101CAC5AD39A8981D8FBC6";
        const string graphics2020 = "C6012F70E1F99F05270B166223CC9230";
        bool hasMeshLodThreshold = hash == "0EC23EFA0E85E55443F83D05D29D5788";
        bool hasAdaptiveVsync = hasMeshLodThreshold || hash == "5C2453EA881B32C0AE30DD8331C1009E";
        if (kind == ClassIDType.QualitySettings && (hasAdaptiveVsync || hash is quality2020 or "278DC3B90DDE2A3E54E7477B461107AA"))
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
                if (hash == quality2020)
                {
                    Skip(16 * sizeof(int) + 4); // pixelLightCount through billboardsFaceCameraPosition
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
        if (kind == ClassIDType.GraphicsSettings && hash is graphics2020 or "B256A381CA4E71209D4957BC77A56694" or "3B625F7E2F02835439539045922904A4" or "53B5F22312B4845018C5A7FA4251DE6B")
        {
            int builtinShaderCount = hash == graphics2020 ? 8 : 7;
            Skip(builtinShaderCount * 16 + sizeof(int)); // built-in shader settings and m_VideoShadersIncludeMode
            SkipArray(12); // m_AlwaysIncludedShaders
            SkipArray(12); // m_PreloadedShaders
            if (hash != graphics2020) Skip(sizeof(int)); // preloading time limit
            Skip(12); // default sprite material
            return ReadPointer();
        }
        return null;

        PPtr<MonoBehaviour> PipelineField(IDictionary fields, string name) =>
            fields.Contains(name) ? UrpCameraColorReader.Pointer<MonoBehaviour>(fields[name], file) : new(0, 0, file);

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
