using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record TerrainPreviewMesh(NumericsVector3[] Positions, NumericsVector3[] Normals, NumericsVector2[] Uvs, uint[] Indices);

internal enum TerrainPreviewPass { Surface, Basemap, Normalmap, HeightCopy, AdditionalLayers, LayerChannel }

internal static class TerrainShaderPreview
{
    private const float MaxHeight = 32766f;
    private const int LayersPerPass = 4;
    private const string MainTexture = ImageEffectPreview.MainTexture;

    internal static TerrainPreviewPass? Find(string name) => name switch
    {
        "Nature/Terrain/Diffuse" or "Nature/Terrain/Standard" or "Nature/Terrain/Specular" => TerrainPreviewPass.Surface,
        "Hidden/TerrainEngine/Splatmap/Diffuse-BaseGen" or "Hidden/TerrainEngine/Splatmap/Standard-BaseGen" or "Hidden/TerrainEngine/Splatmap/Specular-BaseGen" => TerrainPreviewPass.Basemap,
        "Hidden/TerrainEngine/Splatmap/Diffuse-AddPass" or "Hidden/TerrainEngine/Splatmap/Standard-AddPass" or "Hidden/TerrainEngine/Splatmap/Specular-AddPass" => TerrainPreviewPass.AdditionalLayers,
        "Hidden/TerrainEngine/GenerateNormalmap" => TerrainPreviewPass.Normalmap,
        "Hidden/TerrainEngine/HeightBlitCopy" => TerrainPreviewPass.HeightCopy,
        "Hidden/TerrainEngine/TerrainLayerUtils" => TerrainPreviewPass.LayerChannel,
        _ => null
    };

    internal static TerrainPreviewMesh? Prepare(Shader shader, TerrainPreviewPass pass,
        IDictionary<string, NumericsVector4> values, IDictionary<string, ShaderPreviewTexture> textures,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset, Func<SerializedFile, PPtr<AssetStudio.Object>, AssetStudio.Object> resolveObject,
        Func<SerializedFile, PPtr<Texture>, Texture> resolveTexture, CancellationToken token,
        out IReadOnlyDictionary<string, NumericsVector4[]>? vectorArrays)
    {
        vectorArrays = null;
        var arena = shader.assetsFile.assetsManager.ProjectIndex.Arena;
        AssetHandle? handle = null;
        for (int i = 0; i < arena.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (arena.GetType(i) != ClassIDType.TerrainData)
            {
                continue;
            }
            if (handle != null)
            {
                throw new NotSupportedException("The terrain shader preview requires one TerrainData asset in the current project.");
            }
            handle = arena.MaterializeHandle(i);
        }
        if (handle == null || resolveAsset(handle) is not { type: ClassIDType.TerrainData, version: [> 5, ..] or [5, >= 5, ..] } asset)
        {
            throw new NotSupportedException("The terrain shader preview requires a readable Unity 5.5+ TerrainData asset.");
        }
        var file = asset.assetsFile;
        var info = file.ObjectInfoDic[asset.m_PathID];
        var nodes = ReadNodes(info, ClassIDType.TerrainData);
        var next = TypeTreeHelper.GetNextSiblingTable(nodes);
        using var source = file.reader.Clone();
        var reader = new ObjectReader(source, file, info);
        reader.Reset();

        int splats = SeekField(reader, nodes, next, 0, 1, "m_SplatDatabase");
        PPtr<AssetStudio.Object>[] layers = [];
        bool useLegacySplats = false;
        int alphaSearchStart;
        if (TrySeekField(reader, nodes, next, splats, splats + 1, "m_TerrainLayers", out int layersField))
        {
            layers = ReadReferences<AssetStudio.Object>(reader);
            alphaSearchStart = next[layersField];
        }
        else if (TrySeekField(reader, nodes, next, splats, splats + 1, "m_Splats", out int splatsArrayField))
        {
            useLegacySplats = true;
            alphaSearchStart = splatsArrayField;
        }
        else
        {
            throw new InvalidDataException("The terrain data has no 'm_TerrainLayers' or 'm_Splats' field.");
        }
        _ = SeekField(reader, nodes, next, splats, alphaSearchStart, "m_AlphaTextures");
        var maps = ReadReferences<Texture>(reader);

        int legacySplatCount = 0;
        if (useLegacySplats)
        {
            reader.Reset();
            int splatDbNode = SeekField(reader, nodes, next, 0, 1, "m_SplatDatabase");
            _ = SeekField(reader, nodes, next, splatDbNode, splatDbNode + 1, "m_Splats");
            legacySplatCount = reader.ReadInt32();
            if (legacySplatCount < 0)
            {
                throw new InvalidDataException("The terrain splat array has an invalid length.");
            }
        }

        int totalLayerCount = useLegacySplats ? legacySplatCount : layers.Length;
        int layerStart = pass == TerrainPreviewPass.AdditionalLayers ? LayersPerPass : 0;
        int layerCount = Math.Min(LayersPerPass, totalLayerCount - layerStart);
        bool heightBlit = pass is TerrainPreviewPass.Normalmap or TerrainPreviewPass.HeightCopy;
        if (!heightBlit && (layerCount <= 0 || maps.Length <= layerStart / LayersPerPass))
        {
            throw new NotSupportedException($"The terrain has no layer group for its {pass} pass.");
        }
        if (pass == TerrainPreviewPass.LayerChannel)
        {
            // TerrainPaintUtility selects the first serialized layer from channel R of the first weight map.
            values["_LayerMask"] = new(1, 0, 0, 0);
            textures.Add(MainTexture, ShaderPreviewService.ReadTexture(resolveTexture(file, maps[0]),
                ShaderPreviewTextureDimension.Texture2D));
            return null;
        }

        // Seek from the root because the remainder of the splat database may contain version-specific fields.
        reader.Reset();
        int heightmap = SeekField(reader, nodes, next, 0, 1, "m_Heightmap");
        int heightsField = SeekField(reader, nodes, next, heightmap, heightmap + 1, "m_Heights");
        int sampleCount = reader.ReadInt32();
        long remainingAfterSamples = reader.byteStart + reader.byteSize - reader.Position;
        if (sampleCount < 4 || (long)sampleCount * sizeof(short) > remainingAfterSamples)
        {
            throw new InvalidDataException("The terrain has an invalid height array.");
        }
        bool mesh = pass is TerrainPreviewPass.Surface or TerrainPreviewPass.AdditionalLayers;
        short[]? heights = mesh || heightBlit ? reader.ReadInt16Array(sampleCount) : null;
        if (heights == null)
        {
            reader.Position += sampleCount * sizeof(short);
        }
        reader.AlignStream();
        byte[]? holesMask = null;
        int nextSearchStart = next[heightsField];
        if (TrySeekField(reader, nodes, next, heightmap, nextSearchStart, "m_Holes", out int holesField))
        {
            int holesCount = reader.ReadInt32();
            long remainingHoles = reader.byteStart + reader.byteSize - reader.Position;
            if (holesCount < 0 || holesCount > remainingHoles)
            {
                throw new InvalidDataException("The terrain has an invalid hole mask array.");
            }
            if (holesCount > 0)
            {
                holesMask = mesh ? reader.ReadBytes(holesCount) : null;
                if (holesMask == null)
                {
                    reader.Position += holesCount;
                }
            }
            reader.AlignStream();
            nextSearchStart = next[holesField];
        }
        int resolutionField = SeekField(reader, nodes, next, heightmap, nextSearchStart, "m_Resolution");
        int resolution = reader.ReadInt32();
        _ = SeekField(reader, nodes, next, heightmap, next[resolutionField], "m_Scale");
        var scale = new NumericsVector3(ReadFinite(reader), ReadFinite(reader), ReadFinite(reader));
        if (resolution < 2 || (long)resolution * resolution != sampleCount ||
            scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0)
        {
            throw new InvalidDataException("The terrain heightmap resolution or scale is invalid.");
        }

        if (heightBlit)
        {
            if (pass == TerrainPreviewPass.Normalmap)
            {
                var offsets = new NumericsVector4[9];
                // The preview uses one tile. Edge taps sample the nearest texel in that tile.
                Array.Fill(offsets, new NumericsVector4((65535f / MaxHeight) * scale.Y, 0, 0, 0));
                vectorArrays = new Dictionary<string, NumericsVector4[]> { ["_TerrainTilesScaleOffsets"] = offsets };
                values["_TerrainNormalmapGenSize"] = new(1f / resolution, 1f / resolution, 1f / scale.X, 1f / scale.Z);
            }
            else
            {
                // The paint context and the source tile share the same elevation range.
                values["_Height_Scale"] = NumericsVector4.One;
                values["_Height_Offset"] = NumericsVector4.Zero;
            }
            textures.Add(MainTexture, new ShaderPreviewTexture(resolution, resolution, 1, PreviewTextureFormat.R16Unorm, sizeof(short),
                false, MemoryMarshal.AsBytes(heights!.AsSpan()).ToArray(), 0, 1, 1, 0));
            return null;
        }

        float width = (resolution - 1) * scale.X, length = (resolution - 1) * scale.Z;
        textures.Add("_Control", ShaderPreviewService.ReadTexture(resolveTexture(file, maps[layerStart / LayersPerPass]),
            ShaderPreviewTextureDimension.Texture2D));
        values["_Control_ST"] = new(1, 1, 0, 0);
        int normalMaps = 0;
        var hasNormalBySlot = new bool[layerCount];
        if (useLegacySplats)
        {
            reader.Reset();
            int splatDbNode = SeekField(reader, nodes, next, 0, 1, "m_SplatDatabase");
            int splatsNode = SeekField(reader, nodes, next, splatDbNode, splatDbNode + 1, "m_Splats");
            int arrayNode = splatsNode + 1;
            int dataNode = arrayNode + 2;
            int count = reader.ReadInt32();
            for (int idx = 0; idx < count && idx < layerStart + layerCount; idx++)
            {
                token.ThrowIfCancellationRequested();
                if (idx < layerStart)
                {
                    int skip = dataNode;
                    TypeTreeHelper.SkipNode(nodes, next, reader, ref skip);
                    continue;
                }
                int slot = idx - layerStart;
                int childEnd = next[dataNode];
                PPtr<Texture> diffuse = new(0, 0, file);
                PPtr<Texture> normal = new(0, 0, file);
                float tileWidth = 1f, tileLength = 1f, offsetX = 0f, offsetY = 0f;
                float metallic = 0f, smoothness = 0f;
                for (int j = dataNode + 1; j < childEnd; j++)
                {
                    switch (nodes[j].m_Name)
                    {
                        case "texture":
                            diffuse = new PPtr<Texture>(reader);
                            j = next[j] - 1;
                            break;
                        case "normalMap":
                            normal = new PPtr<Texture>(reader);
                            j = next[j] - 1;
                            break;
                        case "tileSize":
                            tileWidth = ReadFinite(reader);
                            tileLength = ReadFinite(reader);
                            j = next[j] - 1;
                            break;
                        case "tileOffset":
                            offsetX = ReadFinite(reader);
                            offsetY = ReadFinite(reader);
                            j = next[j] - 1;
                            break;
                        case "specularMetallic":
                            _ = ReadFinite(reader);
                            _ = ReadFinite(reader);
                            _ = ReadFinite(reader);
                            metallic = ReadFinite(reader);
                            j = next[j] - 1;
                            break;
                        case "smoothness":
                            smoothness = ReadFinite(reader);
                            j = next[j] - 1;
                            break;
                        default:
                            TypeTreeHelper.SkipNode(nodes, next, reader, ref j);
                            break;
                    }
                }
                if ((nodes[dataNode].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                if (tileWidth <= 0 || tileLength <= 0)
                {
                    throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                }
                values[$"_Metallic{slot}"] = new(metallic);
                values[$"_Smoothness{slot}"] = new(smoothness);
                values[$"_Splat{slot}_ST"] = new(width / tileWidth, length / tileLength, offsetX / tileWidth, offsetY / tileLength);
                textures.Add($"_Splat{slot}", ShaderPreviewService.ReadTexture(resolveTexture(file, diffuse),
                    ShaderPreviewTextureDimension.Texture2D));
                if (mesh && !normal.IsNull)
                {
                    values[$"_NormalScale{slot}"] = new(1f);
                    textures.Add($"_Normal{slot}", ShaderPreviewService.ReadTexture(resolveTexture(file, normal),
                        ShaderPreviewTextureDimension.Texture2D));
                    hasNormalBySlot[slot] = true;
                    normalMaps++;
                }
            }
        }
        else
        {
            for (int i = 0; i < layerCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var layer = resolveObject(file, layers[layerStart + i]);
                var layerFile = layer.assetsFile;
                var layerInfo = layerFile.ObjectInfoDic[layer.m_PathID];
                var layerNodes = ReadNodes(layerInfo, ClassIDType.TerrainLayer);
                var layerNext = TypeTreeHelper.GetNextSiblingTable(layerNodes);
                using var layerStream = layerFile.reader.Clone();
                var layerReader = new ObjectReader(layerStream, layerFile, layerInfo);
                layerReader.Reset();
                int diffuseField = SeekField(layerReader, layerNodes, layerNext, 0, 1, "m_DiffuseTexture");
                var diffuse = new PPtr<Texture>(layerReader);
                int normalField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[diffuseField], "m_NormalMapTexture");
                var normal = new PPtr<Texture>(layerReader);
                int tileSizeField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[normalField], "m_TileSize");
                float tileWidth = ReadFinite(layerReader), tileLength = ReadFinite(layerReader);
                int tileOffsetField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[tileSizeField], "m_TileOffset");
                float offsetX = ReadFinite(layerReader), offsetY = ReadFinite(layerReader);
                if (tileWidth <= 0 || tileLength <= 0)
                {
                    throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                }
                int metallicField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[tileOffsetField], "m_Metallic");
                values[$"_Metallic{i}"] = new(ReadFinite(layerReader));
                int smoothnessField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[metallicField], "m_Smoothness");
                values[$"_Smoothness{i}"] = new(ReadFinite(layerReader));
                values[$"_Splat{i}_ST"] = new(width / tileWidth, length / tileLength, offsetX / tileWidth, offsetY / tileLength);
                textures.Add($"_Splat{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, diffuse),
                    ShaderPreviewTextureDimension.Texture2D));
                if (mesh && !normal.IsNull)
                {
                    _ = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[smoothnessField], "m_NormalScale");
                    values[$"_NormalScale{i}"] = new(ReadFinite(layerReader));
                    textures.Add($"_Normal{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, normal),
                        ShaderPreviewTextureDimension.Texture2D));
                    hasNormalBySlot[i] = true;
                    normalMaps++;
                }
            }
        }
        var flatNormal = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [128, 128, 255, 255], 1, 0, 1, 0);
        if (normalMaps > 0 && normalMaps != layerCount)
        {
            for (int i = 0; i < layerCount; i++)
            {
                if (!hasNormalBySlot[i])
                {
                    values[$"_NormalScale{i}"] = NumericsVector4.Zero;
                    textures[$"_Normal{i}"] = flatNormal;
                }
            }
        }
        // Shader variants always bind a group of four slots. Absent layers have zero control-map weight.
        var inactiveLayer = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[4], 1, 0, 1, 0);
        for (int i = layerCount; i < LayersPerPass; i++)
        {
            values[$"_Metallic{i}"] = NumericsVector4.Zero;
            values[$"_Smoothness{i}"] = NumericsVector4.Zero;
            values[$"_Splat{i}_ST"] = new(1, 1, 0, 0);
            textures.Add($"_Splat{i}", inactiveLayer);
            if (normalMaps > 0)
            {
                values[$"_NormalScale{i}"] = NumericsVector4.Zero;
                textures.Add($"_Normal{i}", flatNormal);
            }
        }
        return mesh ? CreateMesh(heights!, resolution, scale, holesMask, token) : null;
    }

    private static TerrainPreviewMesh CreateMesh(short[] heights, int resolution, NumericsVector3 scale, byte[]? holesMask, CancellationToken token)
    {
        const int previewSegments = 128;
        int cells = Math.Min(resolution - 1, previewSegments);
        int stride = cells + 1;
        var positions = new NumericsVector3[stride * stride];
        var normals = new NumericsVector3[positions.Length];
        var uvs = new NumericsVector2[positions.Length];
        var indicesList = new List<uint>(cells * cells * 6);
        int holeRes = resolution - 1;
        bool hasHoles = holesMask != null && holeRes > 0 && holesMask.Length >= holeRes * holeRes;
        if (holesMask != null && !hasHoles)
        {
            Logger.Warning($"Terrain hole mask length ({holesMask.Length}) does not match expected cell grid ({holeRes}x{holeRes}); rendering terrain without holes.");
        }
        float width = (resolution - 1) * scale.X, depth = (resolution - 1) * scale.Z;
        float normalize = 2f / MathF.Max(width, depth);
        float heightScale = scale.Y / MaxHeight;
        ushort min = ushort.MaxValue, max = 0;
        foreach (short value in heights)
        {
            ushort sample = (ushort)value;
            min = Math.Min(min, sample);
            max = Math.Max(max, sample);
        }
        float center = (min + max) * 0.5f * heightScale;
        for (int y = 0; y <= cells; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * (resolution - 1) / cells;
            float v = (float)row / (resolution - 1);
            for (int x = 0; x <= cells; x++)
            {
                int column = x * (resolution - 1) / cells;
                float u = (float)column / (resolution - 1);
                int vertex = y * stride + x;
                positions[vertex] = new NumericsVector3((u - 0.5f) * width, Height(column, row) - center, (v - 0.5f) * depth) * normalize;
                uvs[vertex] = new NumericsVector2(u, v);
                int left = Math.Max(0, column - 1), right = Math.Min(resolution - 1, column + 1);
                int down = Math.Max(0, row - 1), up = Math.Min(resolution - 1, row + 1);
                normals[vertex] = NumericsVector3.Normalize(new NumericsVector3(
                    (Height(left, row) - Height(right, row)) / ((right - left) * scale.X),
                    1, (Height(column, down) - Height(column, up)) / ((up - down) * scale.Z)));
                if (x < cells && y < cells)
                {
                    if (hasHoles)
                    {
                        int hx = Math.Min((int)(((x + 0.5f) / cells) * holeRes), holeRes - 1);
                        int hy = Math.Min((int)(((y + 0.5f) / cells) * holeRes), holeRes - 1);
                        if (holesMask![hy * holeRes + hx] == 0)
                        {
                            continue;
                        }
                    }

                    indicesList.Add((uint)vertex);
                    indicesList.Add((uint)(vertex + stride));
                    indicesList.Add((uint)(vertex + 1));
                    indicesList.Add((uint)(vertex + 1));
                    indicesList.Add((uint)(vertex + stride));
                    indicesList.Add((uint)(vertex + stride + 1));
                }
            }
        }
        return new TerrainPreviewMesh(positions, normals, uvs, indicesList.ToArray());

        float Height(int x, int y) => (ushort)heights[y * resolution + x] * heightScale;
    }

    private static List<TypeTreeNode> ReadNodes(ObjectInfo info, ClassIDType type) =>
        info.classID == (int)type && info.serializedType?.m_Type?.m_Nodes is { Count: > 1 } nodes ? nodes :
            throw new NotSupportedException($"The {type} asset has no serialized field layout.");

    private static int SeekField(ObjectReader reader, List<TypeTreeNode> nodes, int[] next, int parent, int start, string name)
    {
        for (int i = start; i < next[parent]; i++)
        {
            if (nodes[i].m_Name == name)
            {
                return i;
            }
            TypeTreeHelper.SkipNode(nodes, next, reader, ref i);
        }
        throw new InvalidDataException($"The terrain data has no field '{name}'.");
    }

    private static bool TrySeekField(ObjectReader reader, List<TypeTreeNode> nodes, int[] next, int parent, int start, string name, out int fieldIndex)
    {
        long savedPos = reader.Position;
        for (int i = start; i < next[parent]; i++)
        {
            if (nodes[i].m_Name == name)
            {
                fieldIndex = i;
                return true;
            }
            TypeTreeHelper.SkipNode(nodes, next, reader, ref i);
        }
        reader.Position = savedPos;
        fieldIndex = -1;
        return false;
    }

    private static PPtr<T>[] ReadReferences<T>(ObjectReader reader) where T : AssetStudio.Object
    {
        int count = reader.ReadInt32();
        if (count < 0 || count * 12L > reader.byteStart + reader.byteSize - reader.Position)
        {
            throw new InvalidDataException("A terrain reference array has an invalid length.");
        }
        var pointers = new PPtr<T>[count];
        for (int i = 0; i < count; i++)
        {
            pointers[i] = new PPtr<T>(reader);
        }
        reader.AlignStream();
        return pointers;
    }

    private static float ReadFinite(ObjectReader reader)
    {
        float value = reader.ReadSingle();
        return float.IsFinite(value) ? value : throw new InvalidDataException("The terrain has a non-finite setting.");
    }
}
